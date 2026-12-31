using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TinyMultiplayer.Net
{
  public enum SessionState { Offline, Hosting, Connecting, Connected }

  /// <summary>How the last session ended: we stopped it, the host refused us (or stopped the game), or the connection was lost or never made.</summary>
  public enum SessionEnd { None, Stopped, Refused, Lost }

  /// <summary>A player's mouse, in farm world coordinates.</summary>
  public struct CursorPos
  {
    public float X, Y;
    public CursorPos(float x, float y) { X = x; Y = y; }
  }

  public sealed class Player
  {
    public byte Id;
    public string Name;
    public int PingMs;
    internal IConnection Conn;     // host side only
    internal bool Welcomed;
    /// <summary>Host side: the client has loaded the farm and gets World messages.</summary>
    public bool Ready;
    internal double OpenedAt, LastHeard, NextChatAt;
    internal double ModDataWindowEnd; // host side: ModData rate limit, per second
    internal int ModDataInWindow;
  }

  /// <summary>
  /// Hosting or joining one game over TCP. Call <see cref="Update"/> every frame from one thread;
  /// all logging and state changes happen inside the calls you make, never on network threads.
  /// The host is player 0.
  /// </summary>
  public sealed class Session
  {
    private readonly string _modVersion;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double Now => _clock.Elapsed.TotalSeconds;

    // Host
    private IListener _listener;
    private readonly List<Player> _clients = new List<Player>();
    private double _nextTick;
    private bool _cursorsChanged;

    // Client
    private IConnection _host;
    private bool _helloSent;
    private double _hostLastHeard;
    private object _joinAttempt; // identifies the current connect thread, so a cancelled one's result is dropped
    private TcpClient _joined;
    private string _joinError;

    public SessionState State { get; private set; }
    public SessionEnd LastEnd { get; private set; }
    public string LocalName { get; private set; } = "Player";
    public byte LocalId { get; private set; }
    /// <summary>Port being hosted on (the real one when hosting on port 0).</summary>
    public int Port { get; private set; }
    /// <summary>Where we're joining, as typed.</summary>
    public string Target { get; private set; }
    /// <summary>Everyone in the game, the local player included. Clients get it from the host every second.</summary>
    public List<Player> Players { get; private set; } = new List<Player>();

    /// <summary>(text, isProblem). Called on the thread that calls Update/Host/Join/Stop.</summary>
    public Action<string, bool> Log = (text, problem) => { };
    /// <summary>Visible cursors by player id, the local player's included. Clients get it from the host at up to 15 Hz.</summary>
    public Dictionary<byte, CursorPos> Cursors { get; private set; } = new Dictionary<byte, CursorPos>();

    // The local cursor, sent when it changes, at most every CursorInterval.
    private bool _cursorVisible, _cursorDirty;
    private CursorPos _cursor;
    private double _nextCursorSend;

    /// <summary>Call every frame with where the local mouse is on the farm (or visible=false when it isn't).</summary>
    public void SetLocalCursor(bool visible, float x, float y)
    {
      if (visible == _cursorVisible && (!visible || (x == _cursor.X && y == _cursor.Y))) return;
      _cursorVisible = visible;
      _cursor = new CursorPos(x, y);
      _cursorDirty = true;
    }

    /// <summary>Sent in Hello and compared by the host: joiners need the same game version and mod content.</summary>
    public string GameVersion = "";
    /// <summary>Content ids (e.g. "item:Pack_Id", "plant:Pack_Name", "recipe:Pack: Oven: a + b -> c"); order doesn't matter.</summary>
    public List<string> ContentIds = new List<string>();
    /// <summary>Host: joiners must send this ("" lets anyone in). Client: sent in Hello. Plain text on the wire: it keeps strangers out, it isn't encryption.</summary>
    public string Password = "";

    /// <summary>A chat line from a player (the host is 0), the local player's own included, already cleaned.</summary>
    public Action<byte, string> ChatReceived;

    /// <summary>Sends a chat line to everyone. The host shows it at once; a client sees it when the host echoes it.</summary>
    public void SendChat(string text)
    {
      text = Protocol.CleanChat(text);
      if (text.Length == 0) return;
      if (State == SessionState.Hosting) BroadcastChat(0, text);
      else if (State == SessionState.Connected) _host.Send(Protocol.Frame(Msg.Chat, w => w.Write(text)));
    }

    private void BroadcastChat(byte id, string text)
    {
      var frame = Protocol.Frame(Msg.Chat, w => { w.Write(id); w.Write(text); });
      foreach (var c in _clients) if (c.Welcomed) c.Conn.Send(frame);
      ChatReceived?.Invoke(id, text);
    }

    /// <summary>Other mods' data from another player (never the local one's own): from id, channel, bytes.</summary>
    public Action<byte, string, byte[]> ModDataReceived;

    /// <summary>Sends other mods' data to every other player (TinyLib.Api.ModNet). Dropped if over the limits.</summary>
    public void SendModData(string channel, byte[] data)
    {
      if (!Protocol.ValidModData(channel, data)) return;
      if (State == SessionState.Hosting) BroadcastModData(0, channel, data);
      else if (State == SessionState.Connected) _host.Send(Protocol.Frame(Msg.ModData, w => Protocol.WriteModData(w, channel, data)));
    }

    private void BroadcastModData(byte from, string channel, byte[] data)
    {
      var frame = Protocol.Frame(Msg.ModData, w => { w.Write(from); Protocol.WriteModData(w, channel, data); });
      foreach (var c in _clients) if (c.Welcomed && c.Id != from) c.Conn.Send(frame);
      if (from != 0) ModDataReceived?.Invoke(from, channel, data);
    }

    /// <summary>Host: the save file to send a joiner. Throw InvalidOperationException with a reason the joiner can read to refuse. Null: send nothing.</summary>
    public Func<byte[]> MakeSnapshot;
    /// <summary>Client: the host's whole save file has arrived.</summary>
    public Action<byte[]> SnapshotReceived;
    /// <summary>Client: 0..1 while the host's farm is downloading, else -1.</summary>
    public float SnapshotProgress => _snapshot == null ? -1f : (float)_snapshotGot / Math.Max(1, _snapshot.Length);
    private byte[] _snapshot;
    private int _snapshotGot;

    /// <summary>Host: a client finished loading the farm (send it the full world with <see cref="SendWorld"/>).</summary>
    public Action<byte> ClientReady;
    /// <summary>Host: a batch of actions from a ready client (player id, ActionCodec bytes).</summary>
    public Action<byte, byte[]> ActionReceived;
    /// <summary>Client: a World message from the host.</summary>
    public Action<byte[]> WorldReceived;
    private bool _sentReady;

    /// <summary>Host: true when some client gets world updates.</summary>
    public bool AnyReady => _clients.Any(c => c.Welcomed && c.Ready);

    /// <summary>Host: sends world data to one ready client.</summary>
    public void SendWorld(byte id, byte[] data)
    {
      var frame = Protocol.Frame(Msg.World, w => w.Write(data));
      foreach (var c in _clients) if (c.Welcomed && c.Ready && c.Id == id) c.Conn.Send(frame);
    }

    /// <summary>Host: sends world data to every ready client.</summary>
    public void BroadcastWorld(byte[] data)
    {
      var frame = Protocol.Frame(Msg.World, w => w.Write(data));
      foreach (var c in _clients) if (c.Welcomed && c.Ready) c.Conn.Send(frame);
    }

    /// <summary>Client: sends a batch of actions to the host (only once Ready: the host ignores them before).</summary>
    public void SendAction(byte[] data)
    {
      if (State != SessionState.Connected || !_sentReady) return;
      _host.Send(Protocol.Frame(Msg.Action, w => w.Write(data)));
    }

    /// <summary>Client: call once the host's farm has loaded. Sent once per session.</summary>
    public void MarkReady()
    {
      if (State != SessionState.Connected || _sentReady) return;
      _sentReady = true;
      _host.Send(Protocol.Frame(Msg.Ready));
    }

    /// <summary>Also log every received message, for protocol debugging.</summary>
    public bool Trace;

    public Session(string modVersion) { _modVersion = modVersion ?? "?"; }

    /// <summary>Starts listening on a TCP port. Throws SocketException if the port can't be used.</summary>
    public void Host(int port, string name)
    {
      if (State != SessionState.Offline) throw new InvalidOperationException("Already in a session: stop it first.");
      var tcp = new TcpListenerTransport(port);
      Port = tcp.Port;
      Host(tcp, name, $"port {Port}");
    }

    /// <summary>Starts hosting on any transport (Steam: SteamTransport.Listen).</summary>
    public void Host(IListener listener, string name, string where)
    {
      if (State != SessionState.Offline) throw new InvalidOperationException("Already in a session: stop it first.");
      LocalName = Protocol.CleanName(name);
      _listener = listener;
      LocalId = 0;
      Players = new List<Player> { new Player { Id = 0, Name = LocalName } };
      State = SessionState.Hosting;
      _nextTick = Now;
      _cursorDirty = true;
      Log($"Hosting on {where}.", false);
    }

    /// <summary>Starts connecting in the background; Update finishes the join.</summary>
    public void Join(string host, int port, string name)
    {
      if (State != SessionState.Offline) throw new InvalidOperationException("Already in a session: stop it first.");
      LocalName = Protocol.CleanName(name);
      Target = host.Contains(":") ? $"[{host}]:{port}" : $"{host}:{port}";
      State = SessionState.Connecting;
      _cursorDirty = true;
      _snapshot = null;
      _snapshotGot = 0;
      _sentReady = false;
      _helloSent = false;
      _host = null;
      var attempt = new object();
      _joinAttempt = attempt;
      _joined = null;
      _joinError = null;
      new Thread(() =>
      {
        TcpClient tcp = null;
        string error = null;
        try
        {
          // Each address with a socket of its family (a plain TcpClient is IPv4 only).
          foreach (var address in Dns.GetHostAddresses(host))
          {
            var attemptTcp = new TcpClient(address.AddressFamily);
            try { attemptTcp.Connect(address, port); tcp = attemptTcp; error = null; break; }
            catch (Exception e) { error = e.Message; attemptTcp.Close(); }
          }
          if (tcp == null && error == null) error = "no address for " + host;
        }
        catch (Exception e) { error = e.Message; }
        lock (attempt)
        {
          if (!ReferenceEquals(Volatile.Read(ref _joinAttempt), attempt)) { tcp?.Close(); return; } // cancelled
          if (tcp == null) _joinError = error; else _joined = tcp;
        }
      }) { IsBackground = true, Name = "TinyMultiplayer connect" }.Start();
      Log($"Connecting to {Target}...", false);
    }

    /// <summary>Joins over a connection that is already opening (Steam: SteamTransport.Connect); <paramref name="target"/> names it in logs.</summary>
    public void Join(IConnection connection, string target, string name)
    {
      if (State != SessionState.Offline) throw new InvalidOperationException("Already in a session: stop it first.");
      LocalName = Protocol.CleanName(name);
      Target = target;
      State = SessionState.Connecting;
      _cursorDirty = true;
      _snapshot = null;
      _snapshotGot = 0;
      _sentReady = false;
      _helloSent = false;
      _joinAttempt = null;
      _host = connection;
      _hostLastHeard = Now;
      Log($"Connecting to {Target}...", false);
    }

    public void Stop(string reason = "stopped")
    {
      if (State != SessionState.Offline) LastEnd = SessionEnd.Stopped;
      switch (State)
      {
        case SessionState.Hosting:
          foreach (var c in _clients) { c.Conn.Send(Protocol.Frame(Msg.Reject, w => w.Write("The host stopped the game."))); c.Conn.Close(reason); }
          _clients.Clear();
          _listener.Stop(); // last: closing Steam's listen socket cuts its connections off
          Log("Stopped hosting.", false);
          break;
        case SessionState.Connecting:
        case SessionState.Connected:
          var attempt = _joinAttempt;
          if (attempt != null) lock (attempt) { _joinAttempt = null; _joined?.Close(); }
          _host?.Close(reason);
          _host = null;
          Log($"Left {Target}.", false);
          break;
      }
      State = SessionState.Offline;
      Players = new List<Player>();
      Cursors = new Dictionary<byte, CursorPos>();
      _snapshot = null;
    }

    public void Update()
    {
      if (State == SessionState.Hosting) UpdateHost();
      else if (State != SessionState.Offline) UpdateClient();
    }

    // ---------------- host ----------------

    private void UpdateHost()
    {
      double now = Now;
      while (_listener.TryAccept(out var conn))
      {
        if (_clients.Count >= Protocol.MaxClients + 4) { conn.Abort("too many connections"); continue; } // flood guard; the real "full" check is at Hello
        _clients.Add(new Player { Conn = conn, OpenedAt = now, LastHeard = now, Name = conn.Remote });
      }

      bool changed = false;
      for (int i = _clients.Count - 1; i >= 0; i--)
      {
        var c = _clients[i];
        while (!c.Conn.Dropped && c.Conn.TryReceive(out var payload))
        {
          c.LastHeard = now;
          try { HandleFromClient(c, payload, ref changed); }
          catch (Exception e) when (e is EndOfStreamException || e is IOException || e is ArgumentException) { c.Conn.Abort("sent a broken message"); }
        }
        if (!c.Welcomed && now - c.OpenedAt > Protocol.HandshakeTimeout) c.Conn.Abort("no handshake");
        if (now - c.LastHeard > Protocol.SilenceTimeout) c.Conn.Abort("timed out");
        if (c.Conn.IsClosed)
        {
          _clients.RemoveAt(i);
          if (c.Welcomed) { Log($"{c.Name} left ({c.Conn.CloseReason}).", false); changed = true; _cursorsChanged |= Cursors.Remove(c.Id); }
          else Log($"Connection from {c.Conn.Remote} closed before joining ({c.Conn.CloseReason}).", true);
        }
      }

      // The host's own cursor goes straight into the shared table.
      if (_cursorDirty)
      {
        _cursorDirty = false;
        if (_cursorVisible) Cursors[0] = _cursor; else Cursors.Remove(0);
        _cursorsChanged = true;
      }
      if (_cursorsChanged && now >= _nextCursorSend)
      {
        _cursorsChanged = false;
        _nextCursorSend = now + Protocol.CursorInterval;
        var cursors = Protocol.Frame(Msg.Cursors, w =>
        {
          w.Write((byte)Cursors.Count);
          foreach (var kv in Cursors) { w.Write(kv.Key); w.Write(kv.Value.X); w.Write(kv.Value.Y); }
        });
        foreach (var c in _clients) if (c.Welcomed) c.Conn.Send(cursors);
      }

      if (changed || now >= _nextTick)
      {
        if (now >= _nextTick)
        {
          _nextTick = now + 1;
          var ping = Protocol.Frame(Msg.Ping, w => w.Write(now));
          foreach (var c in _clients) if (c.Welcomed) c.Conn.Send(ping);
        }
        Players = new List<Player> { new Player { Id = 0, Name = LocalName } };
        Players.AddRange(_clients.Where(c => c.Welcomed));
        var list = Protocol.Frame(Msg.Players, w =>
        {
          w.Write((byte)Players.Count);
          foreach (var p in Players) { w.Write(p.Id); w.Write(p.Name); w.Write((ushort)Math.Min(p.PingMs, ushort.MaxValue)); }
        });
        foreach (var c in _clients) if (c.Welcomed) c.Conn.Send(list);
      }
    }

    private void HandleFromClient(Player c, byte[] payload, ref bool changed)
    {
      var r = new BinaryReader(new MemoryStream(payload));
      var type = (Msg)r.ReadByte();
      if (Trace) Log($"<- {c.Name}: {type} ({payload.Length} bytes)", false);

      if (!c.Welcomed)
      {
        if (type != Msg.Hello) { c.Conn.Abort($"sent {type} before Hello"); return; }
        ushort version = r.ReadUInt16();
        string modVersion = r.ReadString();
        if (version != Protocol.Version)
        {
          // Checked before reading further: other protocol versions may send other fields.
          Refuse(c.Conn, $"Version mismatch: the host has TinyMultiplayer {_modVersion} (protocol {Protocol.Version}), you have {modVersion} (protocol {version}).");
          return;
        }
        string name = Protocol.CleanName(r.ReadString());
        string gameVersion = r.ReadString();
        int idCount = r.ReadUInt16();
        if (idCount > Protocol.MaxContentIds) { c.Conn.Abort("too many content ids"); return; }
        var ids = new List<string>(idCount);
        for (int i = 0; i < idCount; i++) ids.Add(r.ReadString());
        string password = r.ReadString();
        // Before anything that tells a stranger about this game.
        if (password != (Password ?? ""))
        {
          Refuse(c.Conn, password.Length == 0 ? "This game needs a password." : "Wrong password.");
          return;
        }
        if (gameVersion != GameVersion)
        {
          Refuse(c.Conn, $"Different game versions: the host has Tiny Terraces {GameVersion}, you have {gameVersion}.");
          return;
        }
        string difference = Protocol.ContentDifference(ContentIds, ids);
        if (difference != null) { Refuse(c.Conn, difference); return; }
        if (_clients.Count(o => o.Welcomed) >= Protocol.MaxClients)
        {
          Refuse(c.Conn, $"The game is full ({Protocol.MaxClients + 1} players).");
          return;
        }
        byte[] snapshot = null;
        try { snapshot = MakeSnapshot?.Invoke(); }
        catch (Exception e) { Refuse(c.Conn, "The host can't share the farm right now: " + e.Message); return; }
        if (snapshot != null && snapshot.Length > Protocol.MaxSnapshot) { Refuse(c.Conn, "The host's farm is too big to send."); return; }

        byte id = 1;
        while (_clients.Any(o => o.Welcomed && o.Id == id)) id++;
        c.Id = id;
        c.Name = name;
        c.Welcomed = true;
        c.Conn.Send(Protocol.Frame(Msg.Welcome, w => w.Write(id)));
        if (snapshot != null) SendSnapshot(c.Conn, snapshot);
        Log($"{name} joined from {c.Conn.Remote} (TinyMultiplayer {modVersion}).", false);
        changed = true;
        _cursorsChanged = true; // the newcomer needs everyone's cursor now
        return;
      }

      switch (type)
      {
        case Msg.Pong:
          c.PingMs = (int)Math.Max(0, (Now - r.ReadDouble()) * 1000);
          break;
        case Msg.Ready:
          if (!c.Ready)
          {
            c.Ready = true;
            ClientReady?.Invoke(c.Id);
          }
          break;
        case Msg.Action:
          if (c.Ready && ActionReceived != null)
          {
            var data = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, data, 0, data.Length);
            ActionReceived(c.Id, data);
          }
          break;
        case Msg.Chat:
          string text = Protocol.CleanChat(r.ReadString());
          if (text.Length > 0 && Now >= c.NextChatAt) { c.NextChatAt = Now + Protocol.ChatInterval; BroadcastChat(c.Id, text); }
          break;
        case Msg.ModData:
          if (!Protocol.ReadModData(r, out string channel, out byte[] modData)) { c.Conn.Abort("broken mod data"); break; }
          if (Now >= c.ModDataWindowEnd) { c.ModDataWindowEnd = Now + 1; c.ModDataInWindow = 0; }
          if (++c.ModDataInWindow <= Protocol.MaxModDataPerSecond) BroadcastModData(c.Id, channel, modData);
          break;
        case Msg.Cursor:
          bool visible = r.ReadBoolean();
          float x = r.ReadSingle(), y = r.ReadSingle();
          if (visible && IsFinite(x) && IsFinite(y)) Cursors[c.Id] = new CursorPos(x, y);
          else Cursors.Remove(c.Id);
          _cursorsChanged = true;
          break;
        default:
          c.Conn.Abort($"unexpected {type}");
          break;
      }
    }

    private static void SendSnapshot(IConnection conn, byte[] snapshot)
    {
      for (int offset = 0; offset < snapshot.Length; offset += Protocol.SnapshotChunk)
      {
        int at = offset, count = Math.Min(Protocol.SnapshotChunk, snapshot.Length - offset);
        conn.Send(Protocol.Frame(Msg.Snapshot, w => { w.Write(snapshot.Length); w.Write(at); w.Write(snapshot, at, count); }));
      }
    }

    private void Refuse(IConnection conn, string reason)
    {
      conn.Send(Protocol.Frame(Msg.Reject, w => w.Write(reason)));
      conn.Close("refused");
      Log($"Refused {conn.Remote}: {reason}", true);
    }

    // ---------------- client ----------------

    private void UpdateClient()
    {
      double now = Now;
      if (_host == null)
      {
        TcpClient tcp; string error;
        lock (_joinAttempt) { tcp = _joined; error = _joinError; }
        if (error != null) { Fail($"Couldn't connect to {Target}: {error}", SessionEnd.Lost); return; }
        if (tcp == null) return; // still connecting
        _host = new Connection(tcp);
        _hostLastHeard = now;
      }
      if (!_helloSent)
      {
        _helloSent = true;
        var ids = ContentIds.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        _host.Send(Protocol.Frame(Msg.Hello, w =>
        {
          w.Write(Protocol.Version); w.Write(_modVersion); w.Write(LocalName); w.Write(GameVersion ?? "");
          w.Write((ushort)ids.Count);
          foreach (string cid in ids) w.Write(cid);
          w.Write(Password ?? "");
        }));
      }

      while (_host != null && !_host.Dropped && _host.TryReceive(out var payload))
      {
        _hostLastHeard = now;
        try { HandleFromHost(payload); }
        catch (Exception e) when (e is EndOfStreamException || e is IOException || e is ArgumentException) { _host.Abort("the host sent a broken message"); }
      }
      if (_host == null) return; // rejected
      if (State == SessionState.Connected && _cursorDirty && now >= _nextCursorSend)
      {
        _cursorDirty = false;
        _nextCursorSend = now + Protocol.CursorInterval;
        var c = _cursor;
        bool visible = _cursorVisible;
        _host.Send(Protocol.Frame(Msg.Cursor, w => { w.Write(visible); w.Write(c.X); w.Write(c.Y); }));
      }
      if (now - _hostLastHeard > Protocol.SilenceTimeout) _host.Abort("timed out");
      if (_host.IsClosed) Fail($"Disconnected from {Target} ({_host.CloseReason}).", SessionEnd.Lost);
    }

    private void HandleFromHost(byte[] payload)
    {
      var r = new BinaryReader(new MemoryStream(payload));
      var type = (Msg)r.ReadByte();
      if (Trace) Log($"<- host: {type} ({payload.Length} bytes)", false);
      switch (type)
      {
        case Msg.Welcome:
          LocalId = r.ReadByte();
          State = SessionState.Connected;
          Log($"Joined {Target} as player {LocalId}.", false);
          break;
        case Msg.Reject:
          Fail($"{Target}: {r.ReadString()}", SessionEnd.Refused);
          break;
        case Msg.Players:
          int count = r.ReadByte();
          var players = new List<Player>(count);
          for (int i = 0; i < count; i++)
            players.Add(new Player { Id = r.ReadByte(), Name = Protocol.CleanName(r.ReadString()), PingMs = r.ReadUInt16() });
          Players = players;
          break;
        case Msg.Cursors:
          int n = r.ReadByte();
          var cursors = new Dictionary<byte, CursorPos>(n);
          for (int i = 0; i < n; i++)
          {
            byte id = r.ReadByte();
            float x = r.ReadSingle(), y = r.ReadSingle();
            if (IsFinite(x) && IsFinite(y)) cursors[id] = new CursorPos(x, y);
          }
          Cursors = cursors;
          break;
        case Msg.Snapshot:
          int total = r.ReadInt32(), offset = r.ReadInt32();
          int chunk = payload.Length - (int)r.BaseStream.Position;
          if (offset == 0 && _snapshotGot == 0 && total > 0 && total <= Protocol.MaxSnapshot) _snapshot = new byte[total];
          if (_snapshot == null || total != _snapshot.Length || offset != _snapshotGot || chunk <= 0 || offset + chunk > total)
          {
            _host.Abort("the host sent a broken farm");
            break;
          }
          Buffer.BlockCopy(payload, (int)r.BaseStream.Position, _snapshot, offset, chunk);
          _snapshotGot += chunk;
          if (_snapshotGot == total)
          {
            var done = _snapshot;
            _snapshot = null;
            _snapshotGot = 0;
            Log($"Got the host's farm ({done.Length / 1024} KB).", false);
            SnapshotReceived?.Invoke(done);
          }
          break;
        case Msg.World:
          if (WorldReceived != null)
          {
            var data = new byte[payload.Length - 1];
            Buffer.BlockCopy(payload, 1, data, 0, data.Length);
            WorldReceived(data);
          }
          break;
        case Msg.Chat:
          byte from = r.ReadByte();
          string line = Protocol.CleanChat(r.ReadString());
          if (line.Length > 0) ChatReceived?.Invoke(from, line);
          break;
        case Msg.ModData:
          byte modFrom = r.ReadByte();
          if (!Protocol.ReadModData(r, out string modChannel, out byte[] modBytes)) { _host.Abort("the host sent broken mod data"); break; }
          if (modFrom != LocalId) ModDataReceived?.Invoke(modFrom, modChannel, modBytes);
          break;
        case Msg.Ping:
          var pong = (byte[])payload.Clone();
          pong[0] = (byte)Msg.Pong;
          var frame = new byte[pong.Length + 4];
          Protocol.WriteInt(frame, pong.Length);
          Buffer.BlockCopy(pong, 0, frame, 4, pong.Length);
          _host.Send(frame);
          break;
        default:
          _host.Abort($"unexpected {type}");
          break;
      }
    }

    private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

    private void Fail(string message, SessionEnd end)
    {
      LastEnd = end;
      Log(message, true);
      _host?.Close("left");
      _host = null;
      _joinAttempt = null;
      State = SessionState.Offline;
      Players = new List<Player>();
      Cursors = new Dictionary<byte, CursorPos>();
      _snapshot = null;
      _snapshotGot = 0;
    }
  }
}
