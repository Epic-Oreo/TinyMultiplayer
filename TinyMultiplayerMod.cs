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
  /// The design and build steps are in ../multiplayer-plan.md. Step 0: connections only
  /// (host/join by IP and port, player list, ping); nothing in the game is synced yet.
  /// </summary>
  public class TinyMultiplayerMod : MelonMod
  {
    public static Session Session { get; private set; }

    private static MelonPreferences_Entry<string> _name, _address;
    private static MelonPreferences_Entry<int> _port;
    private static string _portText, _lastProblem, _lanIp;
    private static bool _compatWritten, _wasOnCopy;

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
      TinyUI.AddMenuSection("Multiplayer", DrawMenu);
      VersionDisplay.Add("TinyMultiplayer", $"{Info.Version} (protocol {Protocol.Version})");
      MpCommands.RegisterAll();
      Presence.Init();
    }

    public override void OnUpdate()
    {
      if (!_compatWritten && Content.IsBuilt) WriteCompat();
      if (Session.State != SessionState.Offline) Presence.SendLocal(Session);
      Session.Update();
      if (Session.State == SessionState.Hosting) WorldSync.HostTick(Session);
      else if (Session.State == SessionState.Connected)
      {
        WorldSync.ClientTick(Session);
        ActionSync.Flush(Session);
      }
      LeaveCopyWithSession();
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

    public override void OnApplicationQuit() => Session.Stop("quit");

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

    /// <summary>Returns an error message, or null when hosting started.</summary>
    public static string Host(int port)
    {
      if (port < 1 || port > 65535) return "Port must be 1-65535.";
      Session.ContentIds = FarmTransfer.ContentIds();
      WorldSync.Reset();
      ActionSync.Reset();
      try { Session.Host(port, Name); }
      catch (SocketException e) { return $"Can't host on port {port}: {e.Message}"; }
      catch (InvalidOperationException e) { return e.Message; }
      _port.Value = port;
      _lanIp = LanIp();
      _lastProblem = null;
      return null;
    }

    /// <summary>Returns an error message, or null when connecting started.</summary>
    public static string Join(string address)
    {
      if (!Protocol.TryParseAddress(address, out string host, out int port)) return $"Not an address: \"{address}\" (use ip or ip:port).";
      string cant = FarmTransfer.CantJoinReason();
      if (cant != null) return cant;
      Session.ContentIds = FarmTransfer.ContentIds();
      WorldSync.Reset();
      ActionSync.Reset();
      try { Session.Join(host, port, Name); }
      catch (InvalidOperationException e) { return e.Message; }
      _address.Value = address.Trim();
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

    public static string HostAddressText => _lanIp != null ? $"{_lanIp}:{Session.Port}" : $"port {Session.Port}";

    // ---------------- menu ----------------

    private static void DrawMenu()
    {
      switch (Session.State)
      {
        case SessionState.Offline:
          // Sized from the text with the current skin: the game skin's font is much wider than the dark one.
          var labelWidth = GUILayout.Width(GUI.skin.label.CalcSize(new GUIContent("Address")).x + 4);
          var portWidth = GUILayout.Width(GUI.skin.textField.CalcSize(new GUIContent("77777")).x);
          var fit = GUILayout.ExpandWidth(false);
          GUILayout.BeginHorizontal();
          GUILayout.Label("Name", labelWidth);
          string name = GUILayout.TextField(_name.Value, Protocol.MaxNameLength);
          if (name != _name.Value) _name.Value = name;
          GUILayout.EndHorizontal();

          // Hosting shares the loaded save; joining loads the host's farm, so it starts from the main menu.
          if (FarmTransfer.InFarm && !FarmTransfer.PlayingCopy)
          {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Port", labelWidth);
            _portText = GUILayout.TextField(_portText, 5, portWidth);
            if (GUILayout.Button("Host"))
              Report(int.TryParse(_portText, out int port) ? Host(port) : "Port must be a number.");
            GUILayout.EndHorizontal();
          }
          else if (!FarmTransfer.InFarm)
          {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Address", labelWidth);
            _address.Value = GUILayout.TextField(_address.Value, 100);
            if (GUILayout.Button("Join", fit))
              Report(Join(_address.Value));
            GUILayout.EndHorizontal();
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
            GUILayout.Label("Watching the host's farm: land, soil, floors, buildings, crops, weeds, workers, gold and inventory follow the host. Items, what's inside buildings, game speed, milestones, weather and time of day too. You can plant, harvest, build, demolish, buy land and use the shop (the host carries it out). Building menus (recipes, counts) and buying animals aren't possible yet. Nothing here is saved.", TinyUI.SmallLabel);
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
