using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using MelonLoader;
using MelonLoader.Utils;
using TinyLib;
using TinyLib.UI;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Co-op on one shared farm: one player hosts their save, the others join it.
  /// The design and build steps are in notes/multiplayer-plan.md (TinyT workspace). Step 0: connections only
  /// (host/join by IP and port, player list, ping); nothing in the game is synced yet.
  /// </summary>
  public class TinyMultiplayerMod : MelonMod
  {
    public static Session Session { get; private set; }

    private static MelonPreferences_Entry<string> _name, _address;
    private static MelonPreferences_Entry<int> _port;
    private static string _portText, _lastProblem, _lanIp;
    private static string _password = ""; // kept for this run only, not in the preferences file
    private static string _joinedAddress, _joinedPassword; // what the last join used, for reconnecting
    private static ulong _joinedSteamId;                   // non-zero when the last join was over Steam
    private static bool _hostingSteam;
    private static System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<ulong, string>> _steamFriends;
    private static float _nextFriendPoll;
    private static bool _wasPlaying;
    private static float _reconnectUntil, _nextReconnect; // realtime; 0 = not reconnecting
    private const float ReconnectSeconds = 60f, ReconnectEvery = 5f;
    private static bool _compatWritten, _wasOnCopy;
    /// <summary>Who was in the game last frame (id → name), to show joins and leaves; null until the first player list.</summary>
    private static System.Collections.Generic.Dictionary<byte, string> _knownPlayers;
    private static System.Collections.Generic.List<Player> _playersSeen;

    public override void OnInitializeMelon()
    {
      var prefs = MelonPreferences.CreateCategory("TinyMultiplayer");
      _name = prefs.CreateEntry("Name", "Player");
      _address = prefs.CreateEntry("LastAddress", "127.0.0.1");
      _port = prefs.CreateEntry("HostPort", Protocol.DefaultPort);
      _portText = _port.Value.ToString();

      Session = new Session(Info.Version)
      {
        Log = Log,
        GameVersion = Application.version,
        MakeSnapshot = FarmTransfer.Make,
        SnapshotReceived = OnFarmArrived,
        WorldReceived = WorldSync.Apply,
      };
      Session.ClientReady = id => WorldSync.OnClientReady(Session, id);
      Session.ActionReceived = ActionSync.Execute;
      Session.ChatReceived = OnChat;
      // In a game, console lines without "/" are chat.
      Commands.PlainTextHandler = text =>
      {
        if (Session.State != SessionState.Hosting && Session.State != SessionState.Connected) return false;
        Session.SendChat(text);
        return true;
      };
      TinyUI.AddMenuSection("Multiplayer", DrawMenu);
      VersionDisplay.Add("TinyMultiplayer", $"{Info.Version} (protocol {Protocol.Version})");
      MpCommands.RegisterAll();
      Guide.Register();
      Presence.Init();
      ModNetBridge.Install(Session);
    }

    public override void OnUpdate()
    {
      if (!_compatWritten && Content.IsBuilt) WriteCompat();
      if (Session.State != SessionState.Offline) Presence.SendLocal(Session);
      if (SteamTransport.Active) SteamTransport.Tick(); // Steam's callbacks, sends and receives
      Session.Update();
      if (Session.State == SessionState.Hosting) WorldSync.HostTick(Session);
      else if (Session.State == SessionState.Connected)
      {
        WorldSync.ClientTick(Session);
        ActionSync.Flush(Session);
      }
      LeaveCopyWithSession();
      AnnounceJoinsAndLeaves();
      Reconnect();
    }

    /// <summary>
    /// A joiner who was playing and lost the connection (not refused, not leaving on purpose) goes back to
    /// the main menu as usual, then joins again every few seconds for a minute, loading the host's farm afresh.
    /// </summary>
    private static void Reconnect()
    {
      float now = Time.realtimeSinceStartup;
      bool playing = Session.State == SessionState.Connected && FarmTransfer.PlayingCopy;
      if (playing) _reconnectUntil = 0f;
      else if (_wasPlaying && Session.State == SessionState.Offline && Session.LastEnd == SessionEnd.Lost)
      {
        _reconnectUntil = now + ReconnectSeconds;
        _nextReconnect = now + 2f;
        Log($"Lost the connection: trying to rejoin {_joinedAddress} for a minute.", true);
      }
      _wasPlaying = playing;

      if (_reconnectUntil == 0f || Session.State != SessionState.Offline) return;
      if (Session.LastEnd != SessionEnd.Lost) { _reconnectUntil = 0f; return; } // cancelled, or the host refused or stopped
      if (now > _reconnectUntil) { _reconnectUntil = 0f; Log($"Gave up rejoining {_joinedAddress}.", true); return; }
      if (now < _nextReconnect || FarmTransfer.CantJoinReason() != null) return; // still on the way back to the main menu
      _nextReconnect = now + ReconnectEvery;
      Report(_joinedSteamId != 0 ? JoinSteam(_joinedSteamId, _joinedPassword) : Join(_joinedAddress, _joinedPassword));
    }

    public static bool Reconnecting => _reconnectUntil != 0f;

    /// <summary>"Alex joined." / "Alex left." in the chat box (a reused id with a new name counts as both). The first list after hosting or joining is who was already there: not announced.</summary>
    private static void AnnounceJoinsAndLeaves()
    {
      // Session replaces the list whenever it changes (the host at least once a second), so the same list means no news.
      if (ReferenceEquals(Session.Players, _playersSeen)) return;
      _playersSeen = Session.Players;
      var now = Session.Players.ToDictionary(p => p.Id, p => p.Name);
      if (Session.State == SessionState.Offline || now.Count == 0) { _knownPlayers = null; return; }
      if (_knownPlayers != null)
      {
        foreach (var p in _knownPlayers) if (!now.TryGetValue(p.Key, out var n) || n != p.Value) Presence.AddLine(p.Key, $"{p.Value} left.");
        foreach (var p in now) if (!_knownPlayers.TryGetValue(p.Key, out var n) || n != p.Value) Presence.AddLine(p.Key, $"{p.Value} joined.");
      }
      _knownPlayers = now;
    }

    /// <summary>
    /// A copy of the host's farm and the session go together: when the session ends (Leave, a
    /// disconnect, the host stopping), go back to the main menu; when the player leaves the copy
    /// (pause menu → main menu reloads the scene), leave the session.
    /// </summary>
    private static void LeaveCopyWithSession()
    {
      bool onCopy = FarmTransfer.PlayingCopy;
      bool joined = Session.State == SessionState.Connecting || Session.State == SessionState.Connected;
      if (_wasOnCopy && !onCopy && joined) Session.Stop("left the farm");
      else if (onCopy && Session.State == SessionState.Offline && !CloudTransitions.transitionInProgress && Manager.instance != null)
      {
        Log("Back to the main menu: you left the host's farm.", false);
        Time.timeScale = 1f; // the host's speed was held on the copy, and it outlives the scene
        Manager.instance.QuitToMainMenu(); // starts a transition, so this runs once; the copy isn't saved (NoSaveOnCopies)
      }
      _wasOnCopy = onCopy;
    }

    public override void OnApplicationQuit()
    {
      if (Session.State == SessionState.Offline) return;
      Session.Stop("quit");
      if (SteamTransport.Active) SteamTransport.Tick(); // no update comes after this: hand Steam the goodbye now
      System.Threading.Thread.Sleep(200); // the network threads end with the game: let them send it
    }

    private static void OnChat(byte id, string text)
    {
      string name = Presence.NameOf(Session, id);
      MelonLogger.Msg($"{name}: {text}");
      ConsoleWindow.Add($"[MP] {name}: {text}", Commands.LogKind.Info);
      Presence.AddChat(id, name, text);
    }

    private static void OnFarmArrived(byte[] file)
    {
      try
      {
        FarmTransfer.Load(file);
        Log("Loading the host's farm (a copy: it follows the host and isn't saved).", false);
      }
      catch (InvalidOperationException e)
      {
        Log("Couldn't load the host's farm: " + e.Message, true);
        Session.Stop("couldn't load the farm");
      }
    }

    /// <summary>
    /// UserData/TinyMultiplayer/compat.txt: the game version, then one content id per line. Tools/cli.sh
    /// reads it so the command-line player passes the version/content check against this game.
    /// </summary>
    private static void WriteCompat()
    {
      _compatWritten = true;
      try
      {
        string dir = Path.Combine(MelonEnvironment.UserDataDirectory, "TinyMultiplayer");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "compat.txt"), new[] { Application.version }.Concat(FarmTransfer.ContentIds()).ToArray());
      }
      catch (Exception e) { MelonLogger.Warning("Couldn't write compat.txt: " + e.Message); }
    }

    private static void Log(string text, bool problem)
    {
      if (problem) { MelonLogger.Warning(text); _lastProblem = text; }
      else MelonLogger.Msg(text);
      ConsoleWindow.Add("[MP] " + text, problem ? Commands.LogKind.Warning : Commands.LogKind.Info);
    }

    // ---------------- actions shared by the menu and the commands ----------------

    public static string Name
    {
      get => _name.Value;
      set => _name.Value = Protocol.CleanName(value);
    }

    // Checked before anything is set up: starting again must not touch the running game's password, sync state or Steam sockets.
    private const string InSession = "Already in a session: stop it first.";

    /// <summary>Returns an error message, or null when hosting started.</summary>
    public static string Host(int port, string password)
    {
      if (Session.State != SessionState.Offline) return InSession;
      if (port < 1 || port > 65535) return "Port must be 1-65535.";
      Session.ContentIds = FarmTransfer.ContentIds();
      Session.Password = password ?? "";
      WorldSync.Reset();
      ActionSync.Reset();
      try { Session.Host(port, Name); }
      catch (SocketException e) { return $"Can't host on port {port}: {e.Message}"; }
      catch (InvalidOperationException e) { return e.Message; }
      _hostingSteam = false;
      _port.Value = port;
      _lanIp = LanIp();
      _lastProblem = null;
      return null;
    }

    /// <summary>Returns an error message, or null when connecting started.</summary>
    public static string Join(string address, string password)
    {
      if (Session.State != SessionState.Offline) return InSession;
      if (!Protocol.TryParseAddress(address, out string host, out int port)) return $"Not an address: \"{address}\" (use ip or ip:port).";
      string cant = FarmTransfer.CantJoinReason();
      if (cant != null) return cant;
      Session.ContentIds = FarmTransfer.ContentIds();
      Session.Password = password ?? "";
      WorldSync.Reset();
      ActionSync.Reset();
      try { Session.Join(host, port, Name); }
      catch (InvalidOperationException e) { return e.Message; }
      _address.Value = address.Trim();
      _joinedAddress = address.Trim();
      _joinedPassword = password;
      _joinedSteamId = 0;
      _lastProblem = null;
      return null;
    }

    /// <summary>Hosts over Steam P2P: Steam friends see you in their Multiplayer menu. Returns an error message or null.</summary>
    public static string HostSteam(string password)
    {
      if (Session.State != SessionState.Offline) return InSession;
      string error = SteamTransport.Init();
      if (error != null) return error;
      Session.ContentIds = FarmTransfer.ContentIds();
      Session.Password = password ?? "";
      WorldSync.Reset();
      ActionSync.Reset();
      try { Session.Host(SteamTransport.Listen(), Name, "Steam"); }
      catch (InvalidOperationException e) { return e.Message; }
      _hostingSteam = true;
      _lastProblem = null;
      return null;
    }

    /// <summary>Joins a host over Steam P2P by Steam ID. Returns an error message or null.</summary>
    public static string JoinSteam(ulong steamId, string password)
    {
      if (Session.State != SessionState.Offline) return InSession;
      string cant = FarmTransfer.CantJoinReason() ?? SteamTransport.Init();
      if (cant != null) return cant;
      Session.ContentIds = FarmTransfer.ContentIds();
      Session.Password = password ?? "";
      WorldSync.Reset();
      ActionSync.Reset();
      string who = _steamFriends?.FirstOrDefault(f => f.Key == steamId).Value;
      try { Session.Join(SteamTransport.Connect(steamId), string.IsNullOrEmpty(who) ? $"Steam {steamId}" : who, Name); }
      catch (InvalidOperationException e) { return e.Message; }
      _joinedAddress = string.IsNullOrEmpty(who) ? $"Steam {steamId}" : who;
      _joinedPassword = password;
      _joinedSteamId = steamId;
      _lastProblem = null;
      return null;
    }

    /// <summary>This machine's LAN address, to tell friends. Connecting a UDP socket sends nothing.</summary>
    public static string LanIp()
    {
      try
      {
        using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
          s.Connect("8.8.8.8", 53);
          return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
        }
      }
      catch { return null; }
    }

    public static string HostAddressText => _hostingSteam ? $"Steam (friends join from their Multiplayer menu; Steam ID {SteamTransport.MySteamId})"
      : _lanIp != null ? $"{_lanIp}:{Session.Port}" : $"port {Session.Port}";

    // ---------------- menu ----------------

    private static void DrawMenu()
    {
      switch (Session.State)
      {
        case SessionState.Offline:
          if (Reconnecting)
          {
            GUILayout.Label($"Lost the connection: rejoining {_joinedAddress}...");
            if (GUILayout.Button("Cancel")) _reconnectUntil = 0f;
            break;
          }
          // Sized from the text with the current skin: the game skin's font is much wider than the dark one.
          var labelWidth = GUILayout.Width(GUI.skin.label.CalcSize(new GUIContent("Password")).x + 4);
          var portWidth = GUILayout.Width(GUI.skin.textField.CalcSize(new GUIContent("77777")).x);
          var fit = GUILayout.ExpandWidth(false);
          GUILayout.BeginHorizontal();
          GUILayout.Label("Name", labelWidth);
          string name = GUILayout.TextField(_name.Value, Protocol.MaxNameLength);
          if (name != _name.Value) _name.Value = name;
          GUILayout.EndHorizontal();
          GUILayout.BeginHorizontal();
          GUILayout.Label("Password", labelWidth);
          _password = GUILayout.PasswordField(_password, '*', 64);
          GUILayout.EndHorizontal();

          // Hosting shares the loaded save; joining loads the host's farm, so it starts from the main menu.
          if (FarmTransfer.InFarm && !FarmTransfer.PlayingCopy)
          {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Port", labelWidth);
            _portText = GUILayout.TextField(_portText, 5, portWidth);
            if (GUILayout.Button("Host"))
              Report(int.TryParse(_portText, out int port) ? Host(port, _password) : "Port must be a number.");
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Host on Steam")) Report(HostSteam(_password));
          }
          else if (!FarmTransfer.InFarm)
          {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Address", labelWidth);
            _address.Value = GUILayout.TextField(_address.Value, 100);
            if (GUILayout.Button("Join", fit))
              Report(Join(_address.Value, _password));
            GUILayout.EndHorizontal();
            DrawSteamFriends();
          }

          if (_lastProblem != null) GUILayout.Label(_lastProblem, TinyUI.SmallLabel);
          break;

        case SessionState.Connecting:
          GUILayout.Label($"Connecting to {Session.Target}...");
          if (GUILayout.Button("Cancel")) Session.Stop("cancelled");
          break;

        case SessionState.Hosting:
        case SessionState.Connected:
          GUILayout.Label(Session.State == SessionState.Hosting
            ? $"Hosting on {HostAddressText}"
            : $"Connected to {Session.Target}");
          if (Session.SnapshotProgress >= 0)
            GUILayout.Label($"Downloading the host's farm... {Session.SnapshotProgress * 100:0}%", TinyUI.SmallLabel);
          else if (Session.State == SessionState.Connected && FarmTransfer.PlayingCopy)
            GUILayout.Label("Playing on the host's farm: everything follows the host, and what you do is carried out by the host. Nothing here is saved.", TinyUI.SmallLabel);
          GUILayout.Label("Chat: open the console with ` and type.", TinyUI.SmallLabel);
          foreach (var p in Session.Players)
          {
            Color old = GUI.color;
            GUI.color = Presence.ColorOf(p.Id);
            GUILayout.Label(PlayerLine(p), TinyUI.SmallLabel);
            GUI.color = old;
          }
          if (GUILayout.Button(Session.State == SessionState.Hosting ? "Stop Hosting" : "Leave"))
            Session.Stop();
          break;
      }
    }

    /// <summary>Steam friends in Tiny Terraces, each with a Join button (polled every 5 s while the menu shows).</summary>
    private static void DrawSteamFriends()
    {
      if (Time.realtimeSinceStartup >= _nextFriendPoll)
      {
        _nextFriendPoll = Time.realtimeSinceStartup + 5f;
        _steamFriends = SteamTransport.Init() == null ? SteamTransport.FriendsInGame() : null;
      }
      if (_steamFriends == null) return;
      GUILayout.Label(_steamFriends.Count == 0 ? "No Steam friends in Tiny Terraces right now." : "Steam friends in Tiny Terraces:", TinyUI.SmallLabel);
      foreach (var f in _steamFriends)
      {
        GUILayout.BeginHorizontal();
        GUILayout.Label(Protocol.CleanName(f.Value));
        if (GUILayout.Button("Join", GUILayout.ExpandWidth(false))) Report(JoinSteam(f.Key, _password));
        GUILayout.EndHorizontal();
      }
    }

    public static string PlayerLine(Player p)
    {
      string you = p.Id == Session.LocalId ? " (you)" : "";
      string host = p.Id == 0 ? " [host]" : "";
      string ping = p.Id == 0 ? "" : $"  {p.PingMs} ms";
      return $"{p.Id}. {p.Name}{host}{you}{ping}";
    }

    private static void Report(string error)
    {
      if (error != null) Log(error, true);
    }
  }
}
