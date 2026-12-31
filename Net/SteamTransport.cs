using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TinyMultiplayer.Net
{
  /// <summary>
  /// Steam's reliable messages stop at 512 KB, frames go to 1 MB: each frame's payload (without the length
  /// prefix) goes as pieces of at most <see cref="MaxPiece"/>, each starting with 1 (more follow) or 0 (last).
  /// Reliable messages arrive in order, so the pieces just add up.
  /// </summary>
  public sealed class SteamFraming
  {
    public const int MaxPiece = 256 * 1024;
    private MemoryStream _partial;

    public static List<byte[]> Split(byte[] frame)
    {
      var pieces = new List<byte[]>();
      int at = 4, left = frame.Length - 4;
      do
      {
        int n = Math.Min(MaxPiece, left);
        var piece = new byte[n + 1];
        piece[0] = (byte)(left > n ? 1 : 0);
        Buffer.BlockCopy(frame, at, piece, 1, n);
        pieces.Add(piece);
        at += n; left -= n;
      } while (left > 0);
      return pieces;
    }

    /// <summary>A received piece; returns the whole payload once its last piece is in, else null. Throws InvalidDataException on junk.</summary>
    public byte[] Add(byte[] piece)
    {
      if (piece.Length < 1 || piece[0] > 1) throw new InvalidDataException("bad Steam piece");
      if (_partial == null) _partial = new MemoryStream();
      _partial.Write(piece, 1, piece.Length - 1);
      if (_partial.Length > Protocol.MaxFrame) throw new InvalidDataException("Steam message over the frame limit");
      if (piece[0] == 1) return null;
      byte[] payload = _partial.ToArray();
      _partial = null;
      if (payload.Length < 1) throw new InvalidDataException("empty Steam message");
      return payload;
    }
  }

  /// <summary>
  /// Steam P2P (ISteamNetworkingSockets through steam_api64's flat API: the game's Steamworks.NET is stripped of
  /// networking). No port forwarding; peers are Steam IDs. Call <see cref="Tick"/> every frame from the main thread
  /// while anything Steam is open: it runs Steam's networking callbacks, accepts, sends and receives.
  /// Only fields at certain offsets are read: the handle at the start of the status callback, the state at 176 in
  /// SteamNetConnectionInfo_t (every field before it is naturally aligned, so packing doesn't move it), the Steam ID
  /// at 8 in SteamNetworkingIdentity, the game id at 0 in FriendGameInfo_t, a message's data and size at 0 and 8.
  /// </summary>
  public static class SteamTransport
  {
    public const uint AppId = 3136330;

    private const string Dll = "steam_api64";
    private const int SendReliable = 8, ResultOK = 1, ResultLimitExceeded = 25;
    private const int StateConnecting = 1, StateFindingRoute = 2, StateConnected = 3;
    private const int ConfigSendBufferSize = 9, ConfigStatusCallback = 201, TypeInt32 = 1, TypePtr = 5;
    private const int FriendFlagImmediate = 4, IdentitySteamID = 16;

    [DllImport(Dll)] private static extern IntPtr SteamAPI_SteamNetworkingSockets_SteamAPI_v012();
    [DllImport(Dll)] private static extern IntPtr SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
    [DllImport(Dll)] private static extern IntPtr SteamAPI_SteamFriends_v017();
    [DllImport(Dll)] private static extern IntPtr SteamAPI_SteamUser_v021();
    [DllImport(Dll)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SteamAPI_IsSteamRunning();
    [DllImport(Dll)] private static extern void SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(IntPtr self);
    [DllImport(Dll)] private static extern uint SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P(IntPtr self, int localVirtualPort, int nOptions, IntPtr options);
    [DllImport(Dll)] private static extern uint SteamAPI_ISteamNetworkingSockets_ConnectP2P(IntPtr self, byte[] identity, int remoteVirtualPort, int nOptions, IntPtr options);
    [DllImport(Dll)] private static extern int SteamAPI_ISteamNetworkingSockets_AcceptConnection(IntPtr self, uint conn);
    [DllImport(Dll)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SteamAPI_ISteamNetworkingSockets_CloseConnection(IntPtr self, uint conn, int reason, [MarshalAs(UnmanagedType.LPStr)] string debug, [MarshalAs(UnmanagedType.I1)] bool linger);
    [DllImport(Dll)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SteamAPI_ISteamNetworkingSockets_CloseListenSocket(IntPtr self, uint socket);
    [DllImport(Dll)] private static extern int SteamAPI_ISteamNetworkingSockets_SendMessageToConnection(IntPtr self, uint conn, byte[] data, uint size, int flags, out long messageNumber);
    [DllImport(Dll)] private static extern int SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnConnection(IntPtr self, uint conn, IntPtr[] messages, int max);
    [DllImport(Dll)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SteamAPI_ISteamNetworkingSockets_GetConnectionInfo(IntPtr self, uint conn, IntPtr info);
    [DllImport(Dll)] private static extern void SteamAPI_ISteamNetworkingSockets_RunCallbacks(IntPtr self);
    [DllImport(Dll)] private static extern void SteamAPI_SteamNetworkingMessage_t_Release(IntPtr message);
    [DllImport(Dll)] private static extern int SteamAPI_ISteamFriends_GetFriendCount(IntPtr self, int flags);
    [DllImport(Dll)] private static extern ulong SteamAPI_ISteamFriends_GetFriendByIndex(IntPtr self, int index, int flags);
    [DllImport(Dll)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool SteamAPI_ISteamFriends_GetFriendGamePlayed(IntPtr self, ulong friend, IntPtr info);
    [DllImport(Dll)] private static extern IntPtr SteamAPI_ISteamFriends_GetFriendPersonaName(IntPtr self, ulong friend);
    [DllImport(Dll)] private static extern IntPtr SteamAPI_ISteamFriends_GetPersonaName(IntPtr self);
    [DllImport(Dll)] private static extern ulong SteamAPI_ISteamUser_GetSteamID(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StatusChanged(IntPtr info);
    private static readonly StatusChanged Callback = OnStatusChanged; // kept alive: Steam holds its pointer
    private static IntPtr _sockets, _friends, _user;
    private static IntPtr _options, _info, _gameInfo; // native buffers, allocated once
    private static readonly List<uint> Changed = new List<uint>();
    private static readonly Dictionary<uint, SteamConnection> Open = new Dictionary<uint, SteamConnection>();
    private static SteamListener _listener;
    // Closing a listen socket closes its connections ungracefully, so a stopped one stays open while they send what's left.
    private const int LingerMs = 3000;
    private static uint _stoppedSocket; // 0: none
    private static readonly System.Diagnostics.Stopwatch SinceStopped = new System.Diagnostics.Stopwatch();

    /// <summary>Null when Steam networking is ready, else why not.</summary>
    public static string Init()
    {
      if (_sockets != IntPtr.Zero) return null;
      try
      {
        if (!SteamAPI_IsSteamRunning()) return "Steam isn't running.";
        IntPtr sockets = SteamAPI_SteamNetworkingSockets_SteamAPI_v012(), utils = SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
        _friends = SteamAPI_SteamFriends_v017();
        _user = SteamAPI_SteamUser_v021();
        if (sockets == IntPtr.Zero || utils == IntPtr.Zero || _friends == IntPtr.Zero || _user == IntPtr.Zero) return "Steam isn't set up in this game (started without Steam?).";
        SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(utils);
        // Two SteamNetworkingConfigValue_t (16 bytes each: value id, data type, then the 8-byte union).
        _options = Marshal.AllocHGlobal(32);
        Marshal.WriteInt32(_options, 0, ConfigStatusCallback);
        Marshal.WriteInt32(_options, 4, TypePtr);
        Marshal.WriteIntPtr(_options, 8, Marshal.GetFunctionPointerForDelegate(Callback));
        Marshal.WriteInt32(_options, 16, ConfigSendBufferSize);
        Marshal.WriteInt32(_options, 20, TypeInt32);
        Marshal.WriteInt64(_options, 24, 4L * 1024 * 1024); // the save snapshot goes out in one go
        _info = Marshal.AllocHGlobal(1024);                 // SteamNetConnectionInfo_t is about 700 bytes
        _gameInfo = Marshal.AllocHGlobal(64);               // FriendGameInfo_t is 24
        _sockets = sockets;
        return null;
      }
      catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
      {
        return "This game's Steam library doesn't have Steam networking (" + e.GetType().Name + ").";
      }
    }

    public static ulong MySteamId => _user != IntPtr.Zero ? SteamAPI_ISteamUser_GetSteamID(_user) : 0;
    public static string MyName => _friends != IntPtr.Zero ? Utf8(SteamAPI_ISteamFriends_GetPersonaName(_friends)) : "";

    /// <summary>Steam friends playing Tiny Terraces now (Steam ID, name).</summary>
    public static List<KeyValuePair<ulong, string>> FriendsInGame()
    {
      var list = new List<KeyValuePair<ulong, string>>();
      if (_friends == IntPtr.Zero) return list;
      int count = SteamAPI_ISteamFriends_GetFriendCount(_friends, FriendFlagImmediate);
      for (int i = 0; i < count; i++)
      {
        ulong id = SteamAPI_ISteamFriends_GetFriendByIndex(_friends, i, FriendFlagImmediate);
        if (!SteamAPI_ISteamFriends_GetFriendGamePlayed(_friends, id, _gameInfo)) continue;
        uint app = (uint)(Marshal.ReadInt64(_gameInfo, 0) & 0xFFFFFF); // CGameID: the app id is the low 24 bits
        if (app == AppId) list.Add(new KeyValuePair<ulong, string>(id, Utf8(SteamAPI_ISteamFriends_GetFriendPersonaName(_friends, id))));
      }
      return list;
    }

    /// <summary>Listens for Steam P2P joiners (call Init first).</summary>
    public static IListener Listen()
    {
      CloseStoppedSocket(); // Steam allows one per virtual port
      uint socket = SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P(_sockets, 0, 2, _options);
      if (socket == 0) throw new InvalidOperationException("Steam wouldn't open a listen socket.");
      return _listener = new SteamListener(socket);
    }

    /// <summary>Starts connecting to a host by Steam ID (call Init first).</summary>
    public static IConnection Connect(ulong steamId)
    {
      var identity = new byte[136]; // SteamNetworkingIdentity: type, size of the value, then the value
      BitConverter.GetBytes(IdentitySteamID).CopyTo(identity, 0);
      BitConverter.GetBytes(8).CopyTo(identity, 4);
      BitConverter.GetBytes(steamId).CopyTo(identity, 8);
      uint conn = SteamAPI_ISteamNetworkingSockets_ConnectP2P(_sockets, identity, 0, 2, _options);
      if (conn == 0) throw new InvalidOperationException("Steam wouldn't start the connection.");
      return Open[conn] = new SteamConnection(conn, "Steam " + steamId);
    }

    /// <summary>True while a Steam listener or connection is open (then call Tick every frame).</summary>
    public static bool Active => _listener != null || _stoppedSocket != 0 || Open.Count > 0;

    public static void Tick()
    {
      if (_sockets == IntPtr.Zero) return;
      SteamAPI_ISteamNetworkingSockets_RunCallbacks(_sockets); // calls OnStatusChanged
      foreach (uint h in Changed)
      {
        if (Open.ContainsKey(h) || _listener == null) continue;
        // A new handle while hosting: someone connecting to our listen socket.
        if (State(h, out ulong peer) != StateConnecting || SteamAPI_ISteamNetworkingSockets_AcceptConnection(_sockets, h) != ResultOK)
        {
          SteamAPI_ISteamNetworkingSockets_CloseConnection(_sockets, h, 0, "not accepted", false);
          continue;
        }
        var c = Open[h] = new SteamConnection(h, "Steam " + peer);
        _listener.Incoming.Enqueue(c);
      }
      Changed.Clear();
      var gone = new List<uint>();
      foreach (var kv in Open)
      {
        kv.Value.Pump();
        if (kv.Value.Finished) gone.Add(kv.Key);
      }
      foreach (uint h in gone) Open.Remove(h);
      if (SinceStopped.ElapsedMilliseconds > LingerMs) CloseStoppedSocket();
    }

    private static void CloseStoppedSocket()
    {
      if (_stoppedSocket != 0) SteamAPI_ISteamNetworkingSockets_CloseListenSocket(_sockets, _stoppedSocket);
      _stoppedSocket = 0;
      SinceStopped.Reset();
    }

    private static void OnStatusChanged(IntPtr info)
    {
      try { Changed.Add((uint)Marshal.ReadInt32(info, 0)); } // m_hConn
      catch { } // never throw into Steam
    }

    /// <summary>The connection's state (0 when the handle is gone), and the peer's Steam ID if it is one.</summary>
    private static int State(uint conn, out ulong peer)
    {
      peer = 0;
      if (!SteamAPI_ISteamNetworkingSockets_GetConnectionInfo(_sockets, conn, _info)) return 0;
      if (Marshal.ReadInt32(_info, 0) == IdentitySteamID) peer = (ulong)Marshal.ReadInt64(_info, 8);
      return Marshal.ReadInt32(_info, 176);
    }

    private static string Utf8(IntPtr p)
    {
      if (p == IntPtr.Zero) return "";
      var bytes = new List<byte>();
      for (int i = 0; i < 256; i++) { byte b = Marshal.ReadByte(p, i); if (b == 0) break; bytes.Add(b); }
      return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private sealed class SteamListener : IListener
    {
      private readonly uint _socket;
      public readonly Queue<IConnection> Incoming = new Queue<IConnection>();
      public SteamListener(uint socket) { _socket = socket; }
      public bool TryAccept(out IConnection connection)
      {
        connection = Incoming.Count > 0 ? Incoming.Dequeue() : null;
        return connection != null;
      }
      public void Stop()
      {
        if (_listener != this) return; // already stopped
        _listener = null;
        _stoppedSocket = _socket;
        SinceStopped.Restart();
      }
    }

    private sealed class SteamConnection : IConnection
    {
      private readonly uint _conn;
      private readonly Queue<byte[]> _outbox = new Queue<byte[]>(); // Steam pieces not yet taken (its send buffer was full)
      private readonly Queue<byte[]> _inbox = new Queue<byte[]>();
      private readonly SteamFraming _framing = new SteamFraming();
      private readonly IntPtr[] _received = new IntPtr[32];
      private bool _closing, _closedNative;
      private string _closeReason;

      public SteamConnection(uint conn, string remote) { _conn = conn; Remote = remote; }

      public string Remote { get; }
      public bool IsClosed => _closeReason != null && _inbox.Count == 0;
      public string CloseReason => _closeReason;
      public bool Dropped { get; private set; }
      /// <summary>Closed on Steam's side too: Tick forgets it.</summary>
      public bool Finished => _closedNative;

      public void Send(byte[] frame)
      {
        if (_closing || _closeReason != null) return;
        foreach (var piece in SteamFraming.Split(frame)) _outbox.Enqueue(piece);
      }

      public bool TryReceive(out byte[] payload)
      {
        payload = _inbox.Count > 0 ? _inbox.Dequeue() : null;
        return payload != null;
      }

      public void Close(string reason)
      {
        Dropped = true;
        _closing = true;
        if (_closeReason == null) _closeReason = reason;
      }

      public void Abort(string reason)
      {
        Dropped = true;
        _outbox.Clear();
        Lost(reason);
      }

      private void Lost(string reason)
      {
        if (_closeReason == null) _closeReason = reason;
        if (_closedNative) return;
        _closedNative = true;
        SteamAPI_ISteamNetworkingSockets_CloseConnection(_sockets, _conn, 0, reason, _closing); // linger: what's queued still goes
      }

      /// <summary>Every frame: send what Steam will take, read what came, notice the end.</summary>
      public void Pump()
      {
        if (_closedNative) return;
        while (_outbox.Count > 0)
        {
          byte[] piece = _outbox.Peek();
          int r = SteamAPI_ISteamNetworkingSockets_SendMessageToConnection(_sockets, _conn, piece, (uint)piece.Length, SendReliable, out _);
          if (r == ResultLimitExceeded) break; // Steam's buffer is full: the rest next frame
          if (r != ResultOK) { Lost($"Steam send failed (result {r})"); return; }
          _outbox.Dequeue();
        }
        if (_closing && _outbox.Count == 0) { Lost(_closeReason ?? "closed"); return; }
        if (!Dropped)
        {
          int n;
          while ((n = SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnConnection(_sockets, _conn, _received, _received.Length)) > 0)
            for (int i = 0; i < n; i++)
            {
              IntPtr msg = _received[i];
              try
              {
                int size = Marshal.ReadInt32(msg, 8); // m_cbSize, after the m_pData pointer
                var piece = new byte[size];
                Marshal.Copy(Marshal.ReadIntPtr(msg, 0), piece, 0, size);
                byte[] payload = _framing.Add(piece);
                if (payload != null) _inbox.Enqueue(payload);
              }
              catch (InvalidDataException e) { Lost(e.Message); }
              finally { SteamAPI_SteamNetworkingMessage_t_Release(msg); }
            }
        }
        int state = State(_conn, out _);
        if (state != StateConnecting && state != StateFindingRoute && state != StateConnected)
          Lost(state == 4 ? "the other side closed the connection" : state == 0 ? "connection gone" : "Steam lost the connection");
      }
    }
  }
}
