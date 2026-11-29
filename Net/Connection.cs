using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace TinyMultiplayer.Net
{
  /// <summary>
  /// One TCP connection. A reader thread splits incoming frames into a queue, and a writer thread
  /// sends queued frames, so the game's main thread never waits on the network. Not thread-safe
  /// beyond that: call it from one thread (the main thread in the game).
  /// </summary>
  public sealed class Connection
  {
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly ConcurrentQueue<byte[]> _inbox = new ConcurrentQueue<byte[]>();
    private readonly BlockingCollection<byte[]> _outbox = new BlockingCollection<byte[]>();
    private string _closeReason;

    public string Remote { get; }
    public bool IsClosed => Volatile.Read(ref _closeReason) != null;
    public string CloseReason => Volatile.Read(ref _closeReason);
    /// <summary>We called Close or Abort: stop reading. (Until then, messages that arrived before the peer closed are still read.)</summary>
    public bool Dropped { get; private set; }

    public Connection(TcpClient tcp)
    {
      _tcp = tcp;
      _tcp.NoDelay = true;
      _tcp.SendTimeout = 10000; // a peer that stops reading fails the writer instead of hanging it forever
      _stream = tcp.GetStream();
      Remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
      new Thread(ReadLoop) { IsBackground = true, Name = "TinyMultiplayer read" }.Start();
      new Thread(WriteLoop) { IsBackground = true, Name = "TinyMultiplayer write" }.Start();
    }

    public void Send(byte[] frame)
    {
      try { _outbox.Add(frame); }
      catch (InvalidOperationException) { } // already closing
    }

    /// <summary>Next received payload (type byte + fields, without the length).</summary>
    public bool TryReceive(out byte[] payload) => _inbox.TryDequeue(out payload);

    /// <summary>Closes after the frames already queued have been sent (so a Reject still arrives).</summary>
    public void Close(string reason)
    {
      Dropped = true;
      Interlocked.CompareExchange(ref _closeReason, reason, null);
      _outbox.CompleteAdding();
    }

    /// <summary>Closes now, dropping anything not yet sent.</summary>
    public void Abort(string reason)
    {
      Dropped = true;
      Lost(reason);
    }

    // The network side ended (reader thread): keep what was already received.
    private void Lost(string reason)
    {
      Interlocked.CompareExchange(ref _closeReason, reason, null);
      _outbox.CompleteAdding();
      _tcp.Close();
    }

    private void ReadLoop()
    {
      var header = new byte[4];
      try
      {
        while (true)
        {
          ReadExactly(header);
          int length = Protocol.ReadInt(header);
          if (length < 1 || length > Protocol.MaxFrame) { Lost($"bad frame length {length}"); return; }
          var payload = new byte[length];
          ReadExactly(payload);
          _inbox.Enqueue(payload);
        }
      }
      catch (EndOfStreamException) { Lost("connection closed"); }
      catch (Exception e) { Lost(e.Message); }
    }

    private void ReadExactly(byte[] buffer)
    {
      int read = 0;
      while (read < buffer.Length)
      {
        int n = _stream.Read(buffer, read, buffer.Length - read);
        if (n <= 0) throw new EndOfStreamException();
        read += n;
      }
    }

    private void WriteLoop()
    {
      try
      {
        foreach (var frame in _outbox.GetConsumingEnumerable())
          _stream.Write(frame, 0, frame.Length);
        try { _tcp.Client.Shutdown(SocketShutdown.Send); } catch { } // graceful close: the peer reads the end of the stream
        Thread.Sleep(200); // let the peer read before the socket goes
      }
      catch (Exception e) { Interlocked.CompareExchange(ref _closeReason, e.Message, null); }
      _tcp.Close();
    }
  }
}
