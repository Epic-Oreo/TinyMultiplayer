using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TinyMultiplayer.Net
{
  /// <summary>Message types. Every frame is a 4-byte little-endian length, then this type byte, then its fields.</summary>
  public enum Msg : byte
  {
    /// <summary>client → host: ushort protocol version, then string mod version, string name, string game version,
    /// ushort count + that many content ids (sorted), string password ("" for none)</summary>
    Hello = 1,
    /// <summary>host → client: byte your player id</summary>
    Welcome = 2,
    /// <summary>host → client: string reason. The host closes the connection after it.</summary>
    Reject = 3,
    /// <summary>host → all: byte count, then per player: byte id, string name, ushort ping ms</summary>
    Players = 4,
    /// <summary>host → client: double host time. The client sends the same bytes back as Pong.</summary>
    Ping = 5,
    Pong = 6,
    /// <summary>client → host: bool visible, float x, float y (world position of the mouse on the farm)</summary>
    Cursor = 7,
    /// <summary>host → all: byte count, then per visible cursor: byte id, float x, float y</summary>
    Cursors = 8,
    /// <summary>host → client, after Welcome: int total bytes, int offset, then the bytes of one chunk of the host's save file</summary>
    Snapshot = 9,
    /// <summary>client → host: my copy of the farm has finished loading; send world updates from now on</summary>
    Ready = 10,
    /// <summary>host → ready clients: farm state (format owned by the mod, WorldSync.cs; the network layer only carries it)</summary>
    World = 11,
    /// <summary>client → host: a batch of player actions (ActionCodec), sent only by a client that is Ready</summary>
    Action = 12,
    /// <summary>client → host: string text. host → all: byte player id, string text (the sender gets its own back).</summary>
    Chat = 13,
    /// <summary>client → host: string channel, int length, bytes. host → all others: byte from id, string channel, int length, bytes.
    /// Other mods' data (TinyLib.Api.ModNet), relayed unread.</summary>
    ModData = 14,
  }

  /// <summary>Wire format and limits. No Unity or MelonLoader here, so Tools/MpCli.cs can use it under plain mono.</summary>
  public static class Protocol
  {
    /// <summary>Bump on any change to the messages. Host and client must match.</summary>
    public const ushort Version = 20;
    public const int DefaultPort = 7777;
    /// <summary>Largest frame either side accepts (the step 2 save snapshot is sent in 256 KB chunks).</summary>
    public const int MaxFrame = 1 << 20;
    public const int MaxClients = 3;
    public const int MaxNameLength = 24;
    public const int MaxChatLength = 200;
    /// <summary>Seconds a client must wait between chat lines (the host drops faster ones).</summary>
    public const double ChatInterval = 0.25;
    /// <summary>ModData limits: channel name length, bytes per message, messages per second per player (more are dropped).</summary>
    public const int MaxModChannel = 32, MaxModData = 1024, MaxModDataPerSecond = 30;
    /// <summary>Seconds a new connection gets to send Hello.</summary>
    public const double HandshakeTimeout = 10;
    /// <summary>Seconds without any message before a peer counts as gone.</summary>
    public const double SilenceTimeout = 15;
    /// <summary>The save snapshot is sent in pieces of this size.</summary>
    public const int SnapshotChunk = 256 * 1024;
    /// <summary>Largest save snapshot a client accepts.</summary>
    public const int MaxSnapshot = 64 * 1024 * 1024;
    public const int MaxContentIds = 20000;

    /// <summary>Seconds between cursor updates (15 Hz), sent only when something moved.</summary>
    public const double CursorInterval = 1.0 / 15;

    /// <summary>Builds one length-prefixed frame.</summary>
    public static byte[] Frame(Msg type, Action<BinaryWriter> write = null)
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms, Encoding.UTF8);
      w.Write(0); // length, filled in below
      w.Write((byte)type);
      write?.Invoke(w);
      w.Flush();
      var frame = ms.ToArray();
      int length = frame.Length - 4;
      if (length > MaxFrame) throw new InvalidOperationException($"{type} message is {length} bytes, over the {MaxFrame} limit");
      WriteInt(frame, length);
      return frame;
    }

    internal static void WriteInt(byte[] b, int v)
    {
      b[0] = (byte)v; b[1] = (byte)(v >> 8); b[2] = (byte)(v >> 16); b[3] = (byte)(v >> 24);
    }

    internal static int ReadInt(byte[] b) => b[0] | b[1] << 8 | b[2] << 16 | b[3] << 24;

    /// <summary>"1.2.3.4", "1.2.3.4:7777", "host.name:7777", IPv6 as "::1" (no port) or "[::1]:7777".</summary>
    public static bool TryParseAddress(string text, out string host, out int port)
    {
      host = text?.Trim();
      port = DefaultPort;
      if (string.IsNullOrEmpty(host)) return false;
      if (host.StartsWith("["))
      {
        int close = host.IndexOf(']');
        if (close < 2) return false;
        string rest = host.Substring(close + 1);
        host = host.Substring(1, close - 1);
        if (rest.Length == 0) return true;
        return rest[0] == ':' && int.TryParse(rest.Substring(1), out port) && port >= 1 && port <= 65535;
      }
      int colon = host.LastIndexOf(':');
      if (colon < 0) return true;
      if (host.IndexOf(':') != colon) return true; // several colons: a bare IPv6 address, no port
      if (!int.TryParse(host.Substring(colon + 1), out port) || port < 1 || port > 65535) return false;
      host = host.Substring(0, colon);
      return host.Length > 0;
    }

    /// <summary>
    /// Null when both sides have the same content, else a message for the joiner, e.g.
    /// "Mod content differs. Only the host has: item:A, item:B. Only you have: plant:C."
    /// </summary>
    public static string ContentDifference(IEnumerable<string> host, IEnumerable<string> joiner)
    {
      var h = new HashSet<string>(host);
      var j = new HashSet<string>(joiner);
      var hostOnly = h.Where(x => !j.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();
      var joinerOnly = j.Where(x => !h.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();
      if (hostOnly.Count == 0 && joinerOnly.Count == 0) return null;
      var sb = new StringBuilder("Mod content differs (install the same mods and packs as the host).");
      if (hostOnly.Count > 0) sb.Append(" Only the host has: ").Append(Few(hostOnly)).Append('.');
      if (joinerOnly.Count > 0) sb.Append(" Only you have: ").Append(Few(joinerOnly)).Append('.');
      return sb.ToString();
    }

    private static string Few(List<string> items) =>
      string.Join(", ", items.Take(5).Select(x => x.Length > 80 ? x.Substring(0, 80) + "..." : x)) // a recipe's id lists its ingredients
      + (items.Count > 5 ? $" and {items.Count - 5} more" : "");

    /// <summary>Names come from other players: no control characters or rich-text tags, and a length cap.</summary>
    public static string CleanName(string name)
    {
      string s = Clean(name, MaxNameLength);
      return s.Length == 0 ? "Player" : s;
    }

    /// <summary>Whether a ModData channel and payload are within the limits.</summary>
    public static bool ValidModData(string channel, byte[] data) =>
      !string.IsNullOrEmpty(channel) && channel.Length <= MaxModChannel && data != null && data.Length <= MaxModData;

    internal static void WriteModData(BinaryWriter w, string channel, byte[] data) { w.Write(channel); w.Write(data.Length); w.Write(data); }

    /// <summary>Reads what WriteModData wrote; false when it breaks the limits.</summary>
    internal static bool ReadModData(BinaryReader r, out string channel, out byte[] data)
    {
      channel = r.ReadString();
      int length = r.ReadInt32();
      data = null;
      if (length < 0 || length > MaxModData) return false;
      data = r.ReadBytes(length);
      return data.Length == length && ValidModData(channel, data);
    }

    /// <summary>Chat lines get the same treatment as names, with a longer cap. "" means don't send it.</summary>
    public static string CleanChat(string text) => Clean(text, MaxChatLength);

    /// <summary>A worker's name typed by a joiner; "" is allowed, as in the game.</summary>
    public static string CleanGuyName(string name) => Clean(name, AnimalUpdate.MaxName);

    private static string Clean(string text, int max)
    {
      var sb = new StringBuilder();
      foreach (char c in text ?? "")
        if (!char.IsControl(c) && c != '<' && c != '>' && sb.Length < max) sb.Append(c);
      return sb.ToString().Trim();
    }
  }
}
