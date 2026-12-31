// A stand-in player for testing the protocol without a second game, run with mono: see cli.sh.
// Uses the mod's own Net/ code. Not part of TinyMultiplayer.csproj, so it never ships in the mod.
//   host [port] [name]    host a game (port 0 picks a free one)
//   join <ip[:port]> [name]  (host and join: this player's cursor circles the first other cursor it sees)
//   selftest              host + clients in one process, checks the protocol
// Options: --trace logs every received message.
//          --compat <file>  game version + content ids to send/expect (the mod writes UserData/TinyMultiplayer/compat.txt; cli.sh passes it)
//          --farm <file>    host: send this save file (e.g. a copy of your slot's ...saveEn.dat) to joiners
//          --password <pw>  host: joiners must give it; join: give it
// Chat lines are printed; type a line and Enter to say it.
// Ctrl+C quits.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using TinyMultiplayer.Net;

public static class MpCli
{
  public static int Main(string[] args)
  {
    bool trace = args.Contains("--trace");
    string compat = Option(ref args, "--compat"), farm = Option(ref args, "--farm"), password = Option(ref args, "--password");
    args = args.Where(a => a != "--trace").ToArray();
    string mode = args.FirstOrDefault();
    if (mode == "selftest") return SelfTest();

    var s = new Session("cli") { Trace = trace, Log = (t, problem) => Console.WriteLine((problem ? "! " : "  ") + t), Password = password ?? "" };
    s.ChatReceived = (id, text) => Console.WriteLine($"  [{s.Players.FirstOrDefault(p => p.Id == id)?.Name ?? "Player " + id}] {text}");
    var typed = new System.Collections.Concurrent.ConcurrentQueue<string>();
    new Thread(() => { string l; while ((l = Console.ReadLine()) != null) typed.Enqueue(l); }) { IsBackground = true }.Start();
    if (compat != null && File.Exists(compat))
    {
      var lines = File.ReadAllLines(compat);
      s.GameVersion = lines.FirstOrDefault() ?? "";
      s.ContentIds = lines.Skip(1).Where(l => l.Length > 0).ToList();
      Console.WriteLine($"  as game {s.GameVersion} with {s.ContentIds.Count} content ids (from {compat})");
    }
    if (farm != null)
    {
      byte[] bytes = File.ReadAllBytes(farm);
      s.MakeSnapshot = () => bytes;
      Console.WriteLine($"  sending {farm} ({bytes.Length / 1024} KB) to joiners");
    }
    s.SnapshotReceived = bytes => Console.WriteLine($"  got the host's farm: {bytes.Length} bytes");
    if (mode == "host")
      s.Host(args.Length > 1 ? int.Parse(args[1]) : Protocol.DefaultPort, args.Length > 2 ? args[2] : "CLI host");
    else if (mode == "join" && args.Length > 1 && Protocol.TryParseAddress(args[1], out string host, out int port))
      s.Join(host, port, args.Length > 2 ? args[2] : "CLI player");
    else
    {
      Console.WriteLine("usage: cli.sh host [port] [name] | join <ip[:port]> [name] | selftest   [--trace] [--password <pw>]");
      return 2;
    }

    bool quit = false; // set on the signal thread, acted on here: Session is single-threaded
    Console.CancelKeyPress += (o, e) => { e.Cancel = true; quit = true; };
    string shown = null;
    var nextPing = DateTime.Now;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    while (s.State != SessionState.Offline)
    {
      // A fake mouse: circle the first other visible cursor, so you can see it next to yours in the game.
      var other = s.Cursors.Where(kv => kv.Key != s.LocalId).Select(kv => (CursorPos?)kv.Value).FirstOrDefault();
      double angle = clock.Elapsed.TotalSeconds * 2;
      if (other.HasValue) s.SetLocalCursor(true, other.Value.X + 1.5f * (float)Math.Cos(angle), other.Value.Y + 1.5f * (float)Math.Sin(angle));
      else s.SetLocalCursor(false, 0, 0);
      while (typed.TryDequeue(out string line)) s.SendChat(line);
      s.Update();
      string names = string.Join(", ", s.Players.Select(p => $"{p.Id}:{p.Name}"));
      if (names != shown) { Console.WriteLine($"  players: {names}"); shown = names; }
      if (DateTime.Now >= nextPing && s.Players.Count > 1)
      {
        Console.WriteLine("  pings: " + string.Join(", ", s.Players.Where(p => p.Id != 0).Select(p => $"{p.Name} {p.PingMs} ms")));
        nextPing = DateTime.Now.AddSeconds(5);
      }
      if (quit) s.Stop("quit");
      Thread.Sleep(20);
    }
    s.Update(); // the last Leave/Stop logs
    return 0;
  }

  // "--name value" taken out of args; null if absent.
  private static string Option(ref string[] args, string name)
  {
    int i = Array.IndexOf(args, name);
    if (i < 0 || i + 1 >= args.Length) return null;
    string value = args[i + 1];
    args = args.Take(i).Concat(args.Skip(i + 2)).ToArray();
    return value;
  }

  // ---------------- self-test ----------------

  private static int _failures;

  private static int SelfTest()
  {
    // Parsing
    Check(Protocol.TryParseAddress("1.2.3.4", out var h, out var p) && h == "1.2.3.4" && p == Protocol.DefaultPort, "address without port");
    Check(Protocol.TryParseAddress(" example.com:9000 ", out h, out p) && h == "example.com" && p == 9000, "address with port");
    Check(!Protocol.TryParseAddress("1.2.3.4:99999", out h, out p) && !Protocol.TryParseAddress("", out h, out p) && !Protocol.TryParseAddress(":7777", out h, out p), "bad addresses refused");
    Check(Protocol.TryParseAddress("[::1]:9000", out h, out p) && h == "::1" && p == 9000, "IPv6 with port");
    Check(Protocol.TryParseAddress("fe80::1", out h, out p) && h == "fe80::1" && p == Protocol.DefaultPort
          && Protocol.TryParseAddress("[::1]", out h, out p) && h == "::1" && p == Protocol.DefaultPort, "IPv6 without port");
    Check(!Protocol.TryParseAddress("[::1]x", out h, out p) && !Protocol.TryParseAddress("[]:7", out h, out p) && !Protocol.TryParseAddress("[::1]:0", out h, out p), "bad IPv6 refused");
    Check(Protocol.CleanName(" <b>Al\nex</b> ") == "bAlex/b" && Protocol.CleanName("") == "Player" && Protocol.CleanName(new string('x', 99)).Length == Protocol.MaxNameLength, "CleanName");
    var frame = Protocol.Frame(Msg.Reject, w => w.Write("hi"));
    Check(Protocol.ReadInt(frame) == frame.Length - 4 && frame[4] == (byte)Msg.Reject, "frame length prefix");

    WorldChecks();

    var log = new System.Text.StringBuilder();
    Func<string, Session> Make = who => new Session("test") { Log = (t, problem) => log.AppendLine($"{who}: {(problem ? "! " : "")}{t}") };

    var host = Make("host");
    host.Host(0, "Hosty");
    int port = host.Port;
    var clients = new Session[0];
    // Wrong protocol version and garbage are refused, and the host keeps running.
    Check(WhilePumping(() => RawHello(port, 999), host, clients).Contains("Version mismatch"), "wrong protocol version refused");
    Check(WhilePumping(() => RawGarbage(port), host, clients), "garbage frame closes the connection");
    Check(host.State == SessionState.Hosting && host.Players.Count == 1, "host fine after bad clients");

    // A host that can't make a snapshot refuses with its reason.
    host.MakeSnapshot = () => { throw new InvalidOperationException("the host isn't on a farm."); };
    var early = Make("early");
    early.Join("127.0.0.1", port, "Early");
    Pump(() => early.State == SessionState.Offline, host, new[] { early });
    Check(log.ToString().Contains("early: ! 127.0.0.1:" + port + ": The host can't share the farm right now: the host isn't on a farm."), "no snapshot: refused with the reason");

    // The farm: 600 KB, so several chunks; every joiner gets it byte for byte.
    var farm = new byte[600 * 1024 + 7];
    new Random(1).NextBytes(farm);
    host.MakeSnapshot = () => farm;
    int farmsOk = 0;

    clients = Enumerable.Range(1, 3).Select(i => Make("c" + i)).ToArray();
    foreach (var c in clients) c.SnapshotReceived = got => { if (got.SequenceEqual(farm)) farmsOk++; };
    for (int i = 0; i < 3; i++) clients[i].Join("127.0.0.1", port, "Player <" + (i + 1) + ">");
    Pump(() => clients.All(c => c.State == SessionState.Connected && c.Players.Count == 4) && farmsOk == 3, host, clients);
    Check(farmsOk == 3, $"every joiner got the farm intact ({farmsOk}/3)");
    Check(clients.All(c => c.State == SessionState.Connected), "3 clients connected");
    Check(clients.Select(c => c.LocalId).Distinct().Count() == 3 && clients.All(c => c.LocalId >= 1), "distinct ids");
    Check(host.Players.Select(x => x.Name).OrderBy(x => x).SequenceEqual(new[] { "Hosty", "Player 1", "Player 2", "Player 3" }), "host player list: " + string.Join(",", host.Players.Select(x => x.Name)));
    Check(clients[2].Players.Count == 4 && clients[2].Players.Any(x => x.Id == 0 && x.Name == "Hosty"), "client sees the list");

    // Different game version or content: refused with what differs (checked before "full").
    var oldGame = Make("old");
    oldGame.GameVersion = "0.1";
    oldGame.Join("127.0.0.1", port, "Old");
    var modded = Make("modded");
    modded.ContentIds = new List<string> { "item:Extra" };
    modded.Join("127.0.0.1", port, "Modded");
    Pump(() => oldGame.State == SessionState.Offline && modded.State == SessionState.Offline, host, clients.Concat(new[] { oldGame, modded }).ToArray());
    Check(log.ToString().Contains("old: ! 127.0.0.1:" + port + ": Different game versions"), "different game version refused");
    Check(log.ToString().Contains("Only you have: item:Extra."), "different content refused, naming it");
    Check(Protocol.ContentDifference(new[] { "a", "b" }, new[] { "b", "c" }).Contains("Only the host has: a. Only you have: c.") && Protocol.ContentDifference(new[] { "x" }, new[] { "x" }) == null, "ContentDifference");

    // A 4th client is refused: the game is full.
    var extra = Make("c4");
    extra.Join("127.0.0.1", port, "Late");
    Pump(() => extra.State == SessionState.Offline, host, clients.Append(extra).ToArray());
    Check(extra.State == SessionState.Offline && log.ToString().Contains("full"), "4th client refused as full");

    // Password: none or a wrong one is refused before anything else; the right one gets as far as "full".
    host.Password = "secret";
    var noPw = Make("nopw"); noPw.Join("127.0.0.1", port, "NoPw");
    var badPw = Make("badpw"); badPw.Password = "guess"; badPw.Join("127.0.0.1", port, "BadPw");
    var goodPw = Make("goodpw"); goodPw.Password = "secret"; goodPw.GameVersion = "0.1"; goodPw.Join("127.0.0.1", port, "GoodPw");
    var pwTries = new[] { noPw, badPw, goodPw };
    Pump(() => pwTries.All(c => c.State == SessionState.Offline), host, clients.Concat(pwTries).ToArray());
    Check(log.ToString().Contains("nopw: ! 127.0.0.1:" + port + ": This game needs a password."), "no password refused");
    Check(log.ToString().Contains("badpw: ! 127.0.0.1:" + port + ": Wrong password."), "wrong password refused");
    Check(log.ToString().Contains("goodpw: ! 127.0.0.1:" + port + ": Different game versions"), "right password passes (then the game version check refuses)");
    host.Password = "";

    // Chat: a client's line reaches everyone, itself included, tagged with its id; the host's too; junk and floods are dropped.
    var heard = new List<string>[4];
    for (int i = 0; i < 4; i++) heard[i] = new List<string>();
    host.ChatReceived = (id, t) => heard[0].Add(id + ":" + t);
    for (int i = 0; i < 3; i++) { int k = i + 1; clients[i].ChatReceived = (id, t) => heard[k].Add(id + ":" + t); }
    byte chatter = clients[0].LocalId;
    clients[0].SendChat(" hi <b>all</b>\n ");
    clients[0].SendChat("too fast"); // inside ChatInterval: dropped by the host
    clients[1].SendChat(" \n<>");     // nothing left after cleaning: not sent
    host.SendChat("from host");
    Pump(() => heard.All(e => e.Count >= 2), host, clients);
    Pump(() => false, host, clients, 0.3);
    string want = chatter + ":hi ball/b";
    Check(heard.All(e => e.Contains(want) && e.Contains("0:from host")), "chat reaches everyone: " + string.Join(" | ", heard.Select(e => string.Join(",", e))));
    Check(heard.All(e => e.Count == 2), "chat flood and empty lines dropped");

    // Pings go out every second and come back as Pongs.
    host.Trace = true;
    Pump(() => log.ToString().Contains("Pong"), host, clients, 3);
    host.Trace = false;
    Check(log.ToString().Contains("Pong") && clients[0].Players.Count == 4, "ping/pong");

    // ModData: relayed unread to every other player with the sender's id, never back to the sender;
    // over-size data isn't sent; more than MaxModDataPerSecond from one client in a second is dropped.
    var modGot = new List<string>[4];
    for (int i = 0; i < 4; i++) modGot[i] = new List<string>();
    host.ModDataReceived = (id, ch, d) => modGot[0].Add(id + ":" + ch + ":" + d.Length);
    for (int i = 0; i < 3; i++) { int k = i + 1; clients[i].ModDataReceived = (id, ch, d) => modGot[k].Add(id + ":" + ch + ":" + d.Length); }
    byte sender = clients[0].LocalId;
    clients[0].SendModData("Test/pos", new byte[10]);
    host.SendModData("Test/pos", new byte[3]);
    clients[1].SendModData("Test/big", new byte[Protocol.MaxModData + 1]); // over the limit: not sent
    clients[1].SendModData(new string('x', Protocol.MaxModChannel + 1), new byte[1]); // channel too long: not sent
    Pump(() => modGot[0].Count >= 1 && modGot[2].Count >= 2 && modGot[3].Count >= 2 && modGot[1].Count >= 1, host, clients);
    Pump(() => false, host, clients, 0.2);
    string fromClient = sender + ":Test/pos:10", fromHost = "0:Test/pos:3";
    Check(modGot[0].SequenceEqual(new[] { fromClient }), "host gets a client's mod data: " + string.Join(",", modGot[0]));
    Check(modGot[1].SequenceEqual(new[] { fromHost }), "the sender doesn't get its own back: " + string.Join(",", modGot[1]));
    Check(modGot[2].Contains(fromClient) && modGot[2].Contains(fromHost) && modGot[3].Count == 2, "other clients get both: " + string.Join(",", modGot[2]));
    for (int i = 0; i < 4; i++) modGot[i].Clear();
    Pump(() => false, host, clients, 1.05); // a fresh rate-limit window: the messages above count in the last one
    for (int i = 0; i < Protocol.MaxModDataPerSecond + 10; i++) clients[0].SendModData("Test/flood", new byte[1]);
    Pump(() => false, host, clients, 0.3);
    Check(modGot[0].Count == Protocol.MaxModDataPerSecond && modGot[2].Count == Protocol.MaxModDataPerSecond, $"mod data flood capped at {Protocol.MaxModDataPerSecond}/s: host modGot {modGot[0].Count}");
    host.ModDataReceived = null;
    foreach (var c in clients) c.ModDataReceived = null;


    // Cursors: a client's goes to the host and the others; the host's to everyone; hiding removes it; junk is dropped.
    byte c1 = clients[0].LocalId;
    clients[0].SetLocalCursor(true, 1.5f, -2f);
    host.SetLocalCursor(true, 10f, 20f);
    Pump(() => clients[2].Cursors.ContainsKey(c1) && clients[2].Cursors.ContainsKey(0), host, clients);
    Check(host.Cursors.ContainsKey(c1) && host.Cursors[c1].X == 1.5f && host.Cursors[c1].Y == -2f, "host sees a client's cursor");
    Check(clients[2].Cursors.ContainsKey(c1) && clients[2].Cursors[c1].X == 1.5f, "other clients see it");
    Check(clients[1].Cursors.ContainsKey(0) && clients[1].Cursors[0].Y == 20f, "clients see the host's cursor");
    clients[0].SetLocalCursor(true, float.NaN, 0f);
    Pump(() => !host.Cursors.ContainsKey(c1), host, clients);
    Check(!host.Cursors.ContainsKey(c1), "NaN cursor dropped");
    clients[0].SetLocalCursor(true, 3f, 4f);
    Pump(() => clients[2].Cursors.ContainsKey(c1) && clients[2].Cursors[c1].X == 3f, host, clients);
    clients[0].SetLocalCursor(false, 0f, 0f);
    Pump(() => !clients[2].Cursors.ContainsKey(c1), host, clients);
    Check(!clients[2].Cursors.ContainsKey(c1) && !host.Cursors.ContainsKey(c1), "hidden cursor removed everywhere");
    byte c2 = clients[1].LocalId;
    clients[1].SetLocalCursor(true, 5f, 5f);
    Pump(() => clients[0].Cursors.ContainsKey(c2), host, clients);
    Check(clients[0].Cursors.ContainsKey(c2), "second client's cursor seen");

    // World updates: Ready reaches the host once; only ready clients get World messages, intact.
    var readyIds = new List<byte>();
    host.ClientReady = id => readyIds.Add(id);
    var worldGot = new int[3];
    for (int i = 0; i < 3; i++) { int k = i; clients[i].WorldReceived = d => { if (d.Length == 3 && d[2] == 42) worldGot[k]++; }; }
    clients[0].MarkReady();
    clients[0].MarkReady(); // twice: still one Ready
    Pump(() => readyIds.Count > 0, host, clients);
    Check(readyIds.Count == 1 && readyIds[0] == clients[0].LocalId && host.AnyReady, "Ready reaches the host once");
    host.BroadcastWorld(new byte[] { 1, 2, 42 });
    host.SendWorld(clients[0].LocalId, new byte[] { 1, 2, 42 });
    Pump(() => worldGot[0] == 2, host, clients);
    Pump(() => false, host, clients, 0.3);
    Check(worldGot[0] == 2 && worldGot[1] == 0 && worldGot[2] == 0, $"World only to the ready client ({worldGot[0]}/{worldGot[1]}/{worldGot[2]})");

    // Actions: only from a ready client, tagged with its id (clients[0] is ready, clients[1] isn't).
    var gotActions = new List<byte>();
    host.ActionReceived = (id, d) => { if (ActionCodec.Decode(d).Count == 1) gotActions.Add(id); };
    var one = ActionCodec.Encode(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.Plant, X = 1, Y = 2, Item = "seed" } });
    clients[0].SendAction(one);
    clients[1].SendAction(one); // not ready: not even sent
    Pump(() => gotActions.Count > 0, host, clients);
    Pump(() => false, host, clients, 0.3);
    Check(gotActions.Count == 1 && gotActions[0] == clients[0].LocalId, $"actions only from the ready client ({gotActions.Count})");

    // A client leaves; the host and the others see it (and its cursor goes).
    clients[1].Stop();
    Pump(() => host.Players.Count == 3 && clients[0].Players.Count == 3, host, clients);
    Check(host.Players.Count == 3 && clients[0].Players.Count == 3, "leave seen by host and others");
    Pump(() => !clients[0].Cursors.ContainsKey(c2), host, clients);
    Check(!clients[0].Cursors.ContainsKey(c2), "leaver's cursor removed");
    Check(clients[1].LastEnd == SessionEnd.Stopped && extra.LastEnd == SessionEnd.Refused, "leaving counts as stopped, a refusal as refused");

    // IPv6: the host listens on both, so a joiner on ::1 gets in.
    var six = Make("six");
    six.Join("::1", port, "Six");
    Pump(() => six.State == SessionState.Connected || six.State == SessionState.Offline, host, clients.Append(six).ToArray());
    Check(six.State == SessionState.Connected && six.Target == "[::1]:" + port, "joined over IPv6 (" + six.State + ")");
    six.Stop();

    // The host stops; the clients drop back to offline.
    host.Stop();
    Pump(() => clients.All(c => c.State == SessionState.Offline), host, clients);
    Check(clients.All(c => c.State == SessionState.Offline) && log.ToString().Contains("c1: ! 127.0.0.1:" + port + ": The host stopped the game."), "clients offline after host stops, with the reason");

    // Joining nothing fails cleanly.
    var nobody = Make("c5");
    nobody.Join("127.0.0.1", port, "Lonely");
    Pump(() => nobody.State == SessionState.Offline, null, new[] { nobody });
    Check(nobody.State == SessionState.Offline && log.ToString().Contains("Couldn't connect"), "connect failure reported");
    Check(nobody.LastEnd == SessionEnd.Lost && clients[0].LastEnd == SessionEnd.Refused, "no connection counts as lost, the host stopping as refused");

    // Steam framing: a frame bigger than Steam's message limit goes in pieces and comes back whole.
    var bigFrame = Protocol.Frame(Msg.World, w => w.Write(new byte[SteamFraming.MaxPiece * 2 + 5]));
    var pieces = SteamFraming.Split(bigFrame);
    var framing = new SteamFraming();
    byte[] joined = null;
    foreach (var piece in pieces) joined = framing.Add(piece) ?? joined;
    Check(pieces.Count == 3 && pieces.All(x => x.Length <= SteamFraming.MaxPiece + 1) && joined != null && joined.SequenceEqual(bigFrame.Skip(4))
          && SteamFraming.Split(Protocol.Frame(Msg.Ready)).Count == 1, "Steam framing: split under the limit, joined back whole");
    bool junkRefused; try { new SteamFraming().Add(new byte[] { 7, 1 }); junkRefused = false; } catch (InvalidDataException) { junkRefused = true; }
    Check(junkRefused, "Steam framing: a bad piece is refused");

    // Any transport: a host and a joiner over an in-memory pair, through Host(IListener) and Join(IConnection) as Steam uses them.
    var memListener = new MemListener();
    var memHost = Make("memhost");
    memHost.MakeSnapshot = () => new byte[] { 1, 2, 3 };
    memHost.Host(memListener, "MemHost", "memory");
    var memJoiner = Make("memjoin");
    bool memFarm = false;
    memJoiner.SnapshotReceived = f => memFarm = f.Length == 3;
    memJoiner.Join(memListener.Connect(), "memory", "MemJoin");
    Pump(() => memJoiner.State == SessionState.Connected && memFarm && memHost.Players.Count == 2, memHost, new[] { memJoiner });
    Check(memJoiner.State == SessionState.Connected && memFarm && memHost.Players.Count == 2, "a session over another transport (as Steam): joined, got the farm");
    memJoiner.Stop();
    Pump(() => memHost.Players.Count == 1, memHost, new Session[0]);
    Check(memHost.Players.Count == 1, "leaving over another transport is seen");
    var memLast = Make("memlast");
    memHost.ContentIds = memLast.ContentIds = Enumerable.Range(0, 1000).Select(n => $"recipe:Pack{n}: Oven: " + new string('x', 450)).ToList(); // a big modpack still fits in Hello
    memLast.Join(memListener.Connect(), "memory", "MemLast");
    Pump(() => memLast.State == SessionState.Connected, memHost, new[] { memLast });
    Check(memLast.State == SessionState.Connected, "1000 long recipe ids fit in the handshake");
    Check(Protocol.ContentDifference(memHost.ContentIds, new string[0]).Length < 600, "long ids are cut in the content difference message");
    memHost.Stop();
    Pump(() => memLast.State == SessionState.Offline, null, new[] { memLast });
    Check(memLast.LastEnd == SessionEnd.Refused && log.ToString().Contains("memlast: ! memory: The host stopped the game."), "the reason arrives when stopping the listener cuts off open connections (as Steam)");

    if (_failures > 0) Console.WriteLine(log);
    Console.WriteLine(_failures == 0 ? "All checks passed." : $"{_failures} check(s) failed.");
    return _failures == 0 ? 0 : 1;
  }

  // The host's change tracking and the World message format.
  private static void WorldChecks()
  {
    var crop = new TileState { Farm = "Dirt", Crop = "p_Carrot", Planted = true, CropStage = 1, Growth = 10f, Weed = "" };
    var state = new WorldState { Gold = 100 };
    state.Inventory["wheat"] = 3;
    state.Tiles[TileKey.Of(4, -7)] = crop;
    Check(TileKey.X(TileKey.Of(-3, -7)) == -3 && TileKey.Y(TileKey.Of(-3, -7)) == -7 && TileKey.Y(TileKey.Of(5, 300)) == 300, "TileKey round trip with negatives");

    var b = new WorldBaseline();
    var full = b.Full(state);
    Check(full.Count == 1 && full[0].Kind == WorldUpdate.FullLast && full[0].Gold == 100 && full[0].Tiles.Count == 1, "full state of a small farm is one part");
    Check(b.Diff(state) == null, "no change: nothing to send");

    var grown = crop; grown.Growth = 11f; // same stage: not worth sending
    state.Tiles[TileKey.Of(4, -7)] = grown;
    Check(b.Diff(state) == null, "growth inside one stage isn't sent");

    var next = grown; next.CropStage = 2; next.Growth = 20f;
    state.Tiles[TileKey.Of(4, -7)] = next;
    state.Gold = 90;
    var d = b.Diff(state);
    Check(d != null && d.Gold == 90 && d.Inventory == null && d.Tiles.Count == 1 && d.Tiles[0].Value.Growth == 20f, "stage + gold change sent, inventory not");

    state.Tiles.Remove(TileKey.Of(4, -7));
    state.Inventory["wheat"] = 2;
    d = b.Diff(state);
    Check(d != null && d.Tiles.Count == 1 && d.Tiles[0].Value.IsEmpty && d.Inventory != null && d.Inventory["wheat"] == 2, "removed tile sent as empty, inventory change sent");

    var round = WorldUpdate.Decode(new WorldUpdate { Kind = WorldUpdate.FullPart, Gold = 5, Inventory = new Dictionary<string, int> { ["x"] = 1 },
      Tiles = { new KeyValuePair<int, TileState>(TileKey.Of(1, 2), next) } }.Encode());
    Check(round.Kind == WorldUpdate.FullPart && round.Gold == 5 && round.Inventory["x"] == 1 && round.Tiles[0].Value.Equals(next) && round.Tiles[0].Value.Growth == 20f, "World encode/decode round trip");

    var big = new WorldState();
    for (int i = 0; i < WorldBaseline.TilesPerPart + 5; i++) big.Tiles[TileKey.Of(i % 300, i / 300)] = crop;
    var parts = new WorldBaseline().Full(big);
    Check(parts.Count == 2 && parts[0].Kind == WorldUpdate.FullPart && parts[1].Kind == WorldUpdate.FullLast && parts[1].Gold == null
          && parts.Sum(p => p.Tiles.Count) == big.Tiles.Count && parts[0].Encode().Length < Protocol.MaxFrame, "big full state split into parts under the frame limit");
    Check(new WorldBaseline().Full(new WorldState()).Count == 1, "empty farm: one (last) part");

    // Land, floors, buildings.
    var lb = new WorldBaseline();
    var land = new WorldState();
    land.Unlocked.UnionWith(new[] { TileKey.Of(0, 0), TileKey.Of(1, 0) });
    var lf = lb.Full(land);
    Check(lf[0].Unlocked.Count == 2, "full state lists all bought land");
    Check(lb.Diff(land) == null, "no new land: nothing sent");
    land.Unlocked.Add(TileKey.Of(2, 0));
    var ld = lb.Diff(land);
    Check(ld != null && ld.Unlocked.Count == 1 && ld.Unlocked[0] == TileKey.Of(2, 0), "only newly bought land in a diff");
    land.Tiles[TileKey.Of(2, 0)] = new TileState { Farm = "", Floor = "Path", Building = "", Crop = "", Weed = "" };
    ld = lb.Diff(land);
    Check(ld != null && ld.Tiles.Count == 1 && ld.Unlocked.Count == 0, "a new floor is sent");
    var built = land.Tiles[TileKey.Of(2, 0)]; built.Building = "Keg";
    land.Tiles[TileKey.Of(2, 0)] = built;
    ld = lb.Diff(land);
    Check(ld != null && ld.Tiles.Count == 1 && ld.Tiles[0].Value.Building == "Keg" && ld.Tiles[0].Value.Floor == "Path", "a building on the floor is sent");
    Check(!new TileState { Floor = "Path" }.IsEmpty && new TileState { Floor = "Path" }.Equals(new TileState { Floor = "Path" }) && !new TileState { Building = "Keg" }.Equals(new TileState()), "floor/building count in IsEmpty and Equals");
    var lr = WorldUpdate.Decode(new WorldUpdate { Kind = WorldUpdate.Diff, Unlocked = { TileKey.Of(-5, 9) }, Tiles = { new KeyValuePair<int, TileState>(1, built) } }.Encode());
    Check(lr.Unlocked.Count == 1 && lr.Unlocked[0] == TileKey.Of(-5, 9) && lr.Tiles[0].Value.Building == "Keg" && lr.Tiles[0].Value.Floor == "Path", "land/floor/building round trip");

    // Workers: all sent first; tiny moves held back until they add up; anim/total changes sent; Forget resends all.
    var gb = new GuyBaseline();
    var guys = new List<GuyState> { new GuyState { X = 1, Y = 1, Type = 2 }, new GuyState { X = 5, Y = 5 } };
    var gu = gb.Diff(guys);
    Check(gu != null && gu.Total == 2 && gu.Guys.Count == 2, "first worker diff sends all");
    Check(gb.Diff(guys) == null, "workers unchanged: nothing sent");
    guys[0] = new GuyState { X = 1.006f, Y = 1, Type = 2 };
    Check(gb.Diff(guys) == null, "a tiny move isn't sent");
    guys[0] = new GuyState { X = 1.012f, Y = 1, Type = 2 };
    gu = gb.Diff(guys);
    Check(gu != null && gu.Guys.Count == 1 && gu.Guys[0].Key == 0, "tiny moves that add up are sent");
    guys[1] = new GuyState { X = 5, Y = 5, Anim = 4 };
    guys.Add(new GuyState { X = 9, Y = 9, Type = 3 });
    gu = gb.Diff(guys);
    Check(gu != null && gu.Total == 3 && gu.Guys.Count == 2, "anim change and a new worker sent");
    guys.RemoveAt(2);
    gu = gb.Diff(guys);
    Check(gu != null && gu.Total == 2 && gu.Guys.Count == 0, "fewer workers: the total is sent");
    gb.Forget();
    Check(gb.Diff(guys)?.Guys.Count == 2, "after Forget every worker is sent");
    var gr = GuyUpdate.Decode(new GuyUpdate { Total = 4, Guys = { new KeyValuePair<int, GuyState>(3, new GuyState { X = -2.5f, Y = 7, Flipped = true, Anim = 0x80001, Type = 5 }) } }.Encode());
    Check(gr.Total == 4 && gr.Guys[0].Key == 3 && gr.Guys[0].Value.Flipped && gr.Guys[0].Value.Anim == 0x80001 && gr.Guys[0].Value.Type == 5 && gr.Guys[0].Value.X == -2.5f, "worker update round trip");
    bool badIndex = false;
    try { GuyUpdate.Decode(new GuyUpdate { Total = 1, Guys = { new KeyValuePair<int, GuyState>(5, new GuyState()) } }.Encode()); }
    catch (InvalidDataException) { badIndex = true; }
    Check(badIndex, "worker index past the total refused");

    // Actions: round trip; anything a well-behaved client wouldn't send is refused.
    var acts = new List<PlayerAction> { new PlayerAction { Kind = ActionKind.AreaPlant, X = -3, Y = 4, X2 = 10, Y2 = 20, Item = "seed", Flag = true } };
    var ad = ActionCodec.Decode(ActionCodec.Encode(acts));
    Check(ad.Count == 1 && ad[0].Kind == ActionKind.AreaPlant && ad[0].X == -3 && ad[0].Y2 == 20 && ad[0].Item == "seed" && ad[0].Flag, "action round trip");
    Func<List<PlayerAction>, bool> refused = l => { try { ActionCodec.Decode(ActionCodec.Encode(l)); return false; } catch (InvalidDataException) { return true; } };
    Check(refused(new List<PlayerAction> { new PlayerAction { Kind = (ActionKind)99 } }), "unknown action refused");
    var b4 = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> {
      new PlayerAction { Kind = ActionKind.Place, X = 1, Y = 1, Item = "Keg" },
      new PlayerAction { Kind = ActionKind.Demolish, X = 2, Y = 2, X2 = 3 },
      new PlayerAction { Kind = ActionKind.BuyLand, X = -9, Y = 4 } }));
    Check(b4.Count == 3 && b4[0].Item == "Keg" && b4[1].X2 == 3 && b4[2].Kind == ActionKind.BuyLand && b4[2].X == -9, "place/demolish/buy-land round trip");
    Check(refused(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.GuyAutoLevel + 1 } }), "the next unused action kind is refused");
    var life = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> {
      new PlayerAction { Kind = ActionKind.FishCatch, Item = "Carp", X = 83, Y = 4 },
      new PlayerAction { Kind = ActionKind.DropAnimal, X = 2, X2 = -12345, Y2 = 67890 },
      new PlayerAction { Kind = ActionKind.PlaceEgg, X = -4242, X2 = 150, Y2 = -150 } }));
    Check(life[0].Item == "Carp" && life[0].X == 83 && life[0].Y == 4 && life[1].X2 == -12345 && life[2].Kind == ActionKind.PlaceEgg && life[2].X == -4242,
      "fish catch, animal drop and egg placing round trip (far positions aren't refused as areas)");
    var order = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> {
      new PlayerAction { Kind = ActionKind.TaskOrder, Item = "3,0,2,1" },
      new PlayerAction { Kind = ActionKind.HiveUpgrade, X = 4, Y = 7, X2 = 1, Y2 = 0 } }));
    Check(order[0].Kind == ActionKind.TaskOrder && order[0].Item == "3,0,2,1" && order[1].Kind == ActionKind.HiveUpgrade && order[1].X2 == 1 && order[1].Y == 7, "task order and hive upgrade round trip");
    var menu = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.BuildingMenu, X = 5, Y = -2, Y2 = 99 * 2 + 1, Item = "CookingPot", Flag = true, Recipe = "Pack.soup" }, new PlayerAction { Kind = ActionKind.BuyLand, X = 6 } }));
    Check(menu[0].Kind == ActionKind.BuildingMenu && menu[0].Y2 == 199 && menu[0].Item == "CookingPot" && menu[0].Flag && menu[0].Recipe == "Pack.soup"
          && menu[1].X == 6 && menu[1].Recipe == "", "building menu round trip, recipe by id");
    Check(refused(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.BuildingMenu, Item = "Oven", Recipe = new string('x', 201) } }), "over-long recipe id refused");
    var drop = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.DropGuy, X = 3, X2 = 4550, Y2 = -1220 } }));
    Check(drop[0].X == 3 && drop[0].X2 == 4550 && drop[0].Y2 == -1220, "a worker drop far away isn't refused as a too-big area");
    Check(refused(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.Mark, X = 0, X2 = ActionCodec.MaxRectSide } }), "oversized area refused");
    Check(refused(Enumerable.Repeat(new PlayerAction { Kind = ActionKind.Plant }, ActionCodec.MaxPerMessage + 1).ToList()), "too many actions in one message refused");

    // Auto seeders and workers.
    var tiles = new List<KeyValuePair<int, int>> { new KeyValuePair<int, int>(0, 0), new KeyValuePair<int, int>(-12, 7) };
    Check(SeederCodec.Encode(tiles) == "0,0;-12,7" && SeederCodec.TryDecode("0,0;-12,7", out var tilesBack) && tilesBack.SequenceEqual(tiles)
          && SeederCodec.TryDecode("", out var noTiles) && noTiles.Count == 0, "seeder tiles round trip");
    Check(new[] { null, "1", "1,2;", "1,2,3", "a,b", "1,2;1,2", "99999999999,0" }.All(t => !SeederCodec.TryDecode(t, out _)), "broken or doubled seeder tiles refused");
    var seedTiles = Enumerable.Range(0, SeederCodec.MaxTiles + 1).Select(i => new KeyValuePair<int, int>(i, -1000)).ToList();
    Check(!SeederCodec.TryDecode(SeederCodec.Encode(seedTiles), out _) && SeederCodec.TryDecode(SeederCodec.Encode(seedTiles.Skip(1)), out _), "seeder tile limit");
    var paste = new PlayerAction { Kind = ActionKind.SeederPaste, X = 3, Y = 4, Item = SeederCodec.Encode(seedTiles.Skip(1)) };
    Check(ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> { paste }))[0].Item == paste.Item, "a full-size seeder paste round trip");
    Check(refused(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.SeederPaste, Item = new string('1', SeederCodec.MaxText + 1) } })
          && refused(new List<PlayerAction> { new PlayerAction { Kind = ActionKind.GuyName, Item = new string('x', 201) } }), "over-long paste and name refused");
    Check(SeederCodec.MayAdd(4, 4, null, 0, 100) && !SeederCodec.MayAdd(5, 4, null, 500, 100) && SeederCodec.MayAdd(5, 4, 4, 100, 100)
          && !SeederCodec.MayAdd(5, 4, 4, 99, 100) && !SeederCodec.MayAdd(6, 5, 4, 500, 100), "seeder tile: free with room, else paid once and only as the joiner saw it");
    Check(Protocol.CleanGuyName("  Bob <b>\n") == "Bob b" && Protocol.CleanGuyName(null) == "" && Protocol.CleanGuyName(new string('x', 99)).Length == AnimalUpdate.MaxName, "worker names cleaned");
    var guys3 = ActionCodec.Decode(ActionCodec.Encode(new List<PlayerAction> {
      new PlayerAction { Kind = ActionKind.GuyJob, X = -1, X2 = 2, Item = "W", Flag = true },
      new PlayerAction { Kind = ActionKind.GuyHat, X = 1, X2 = -1 },
      new PlayerAction { Kind = ActionKind.GuyRetire, X = 2, X2 = 3, Item = "Bob" },
      new PlayerAction { Kind = ActionKind.GuyLevel, X = 2, X2 = 5, Flag = true },
      new PlayerAction { Kind = ActionKind.GuyAutoLevel, X = 2, Flag = true } }));
    Check(guys3[2].Kind == ActionKind.GuyRetire && guys3[2].X2 == 3 && guys3[2].Item == "Bob" && guys3[3].X2 == 5 && guys3[3].Flag && guys3[4].Kind == ActionKind.GuyAutoLevel, "worker retire and level round trip");
    Check(guys3[0].X == -1 && guys3[0].X2 == 2 && guys3[0].Item == "W" && guys3[0].Flag && guys3[1].Kind == ActionKind.GuyHat && guys3[1].X2 == -1, "worker job and hat round trip");

    // Rate limit: a burst, then refused, then refilled with time; players don't share a budget.
    var rl = new ActionRateLimit(30, 60);
    int allowed = Enumerable.Range(0, 100).Count(_ => rl.Allow(1, 10.0));
    Check(allowed == 60 && !rl.Allow(1, 10.0) && rl.Allow(2, 10.0), $"burst of 60, then refused, other players unaffected ({allowed})");
    int refilled = Enumerable.Range(0, 50).Count(_ => rl.Allow(1, 11.0));
    Check(refilled == 30, $"refills at 30 a second ({refilled})");

    // Harvest marks are part of a tile.
    var marked = new TileState { Crop = "p_Carrot", Marked = true };
    Check(!marked.Equals(new TileState { Crop = "p_Carrot" }) && WorldUpdate.Decode(new WorldUpdate { Tiles = { new KeyValuePair<int, TileState>(0, marked) } }.Encode()).Tiles[0].Value.Marked, "harvest mark compared and round trips");

    // Building contents: everything first, then only the fields that changed; Forget resends all.
    var bb = new BuildingBaseline();
    var keg = new Dictionary<int, Dictionary<string, string>> { [TileKey.Of(3, 3)] = new Dictionary<string, string> { ["JuiceBarrel.timer"] = "1", ["JuiceBarrel.recipe"] = "grape" } };
    var bu = bb.Diff(keg);
    Check(bu != null && bu.Buildings.Count == 1 && bu.Buildings[0].Value.Count == 2, "first building diff sends all fields");
    Check(bb.Diff(keg) == null, "building unchanged: nothing sent");
    keg[TileKey.Of(3, 3)]["JuiceBarrel.timer"] = "2";
    bu = bb.Diff(keg);
    Check(bu != null && bu.Buildings[0].Value.Count == 1 && bu.Buildings[0].Value["JuiceBarrel.timer"] == "2", "only the changed field sent");
    bb.Forget();
    Check(bb.Diff(keg)?.Buildings[0].Value.Count == 2, "after Forget every field is sent");
    var br = BuildingUpdate.Decode(new BuildingUpdate { Buildings = { new KeyValuePair<int, Dictionary<string, string>>(TileKey.Of(-1, 2), new Dictionary<string, string> { ["Oven.Filled"] = "1" }) } }.Encode());
    Check(br.Buildings[0].Key == TileKey.Of(-1, 2) && br.Buildings[0].Value["Oven.Filled"] == "1", "building update round trip");

    // Game speed travels with the world state.
    var sb = new WorldBaseline();
    var speed = new WorldState { TimeScale = 1f };
    Check(sb.Full(speed)[0].TimeScale == 1f && sb.Diff(speed) == null, "speed in the full state; unchanged speed not resent");
    speed.TimeScale = 4f;
    var sd = sb.Diff(speed);
    Check(sd != null && sd.TimeScale == 4f && WorldUpdate.Decode(sd.Encode()).TimeScale == 4f, "speed change sent and round trips");

    // Milestones, weather, time of day.
    var eb = new WorldBaseline();
    var env = new WorldState { Weather = 0, DayTime = 0.5f };
    env.Milestones.Add("m1");
    var ef = eb.Full(env)[0];
    Check(ef.Milestones.Count == 1 && ef.Weather == 0 && ef.DayTime == 0.5f && ef.Night == false, "full state carries milestones, weather, time of day");
    Check(eb.Diff(env) == null, "nothing changed: nothing sent");
    env.Milestones.Add("m2");
    env.Weather = 4;
    var ed = eb.Diff(env);
    Check(ed != null && ed.Milestones.Count == 2 && ed.Weather == 4 && !ed.DayTime.HasValue, "new milestone (whole list) and weather sent");
    env.DayTime = 0.503f;
    Check(eb.Diff(env) == null, "a small time-of-day drift isn't sent");
    env.DayTime = 0.506f;
    ed = eb.Diff(env);
    Check(ed != null && ed.DayTime == 0.506f, "time-of-day drift that adds up is sent");
    Check(Math.Abs(WorldBaseline.DayDistance(0.999f, 0.001f) - 0.002f) < 1e-5f && Math.Abs(WorldBaseline.DayDistance(0.2f, 0.7f) - 0.5f) < 1e-5f, "day distance wraps around midnight");
    env.Night = true;
    var er = WorldUpdate.Decode(eb.Diff(env).Encode());
    Check(er.Night == true && er.Milestones == null && er.Weather == null, "night change round trips alone");

    // Task order: in the full state, resent whole only when it changes.
    var tb = new WorldBaseline();
    var ts = new WorldState();
    ts.TaskOrder.AddRange(new[] { 0, 1, 2, 3 });
    var tf = WorldUpdate.Decode(tb.Full(ts)[0].Encode());
    Check(tf.TaskOrder != null && tf.TaskOrder.SequenceEqual(new[] { 0, 1, 2, 3 }) && tb.Diff(ts) == null, "task order in the full state, not resent unchanged");
    ts.TaskOrder.Reverse();
    var td = WorldUpdate.Decode(tb.Diff(ts).Encode());
    Check(td.TaskOrder.SequenceEqual(new[] { 3, 2, 1, 0 }) && td.Gold == null && td.Inventory == null, "reordered tasks sent alone");
    var bigOrder = new WorldUpdate { Kind = WorldUpdate.Diff, TaskOrder = Enumerable.Range(0, WorldUpdate.MaxTaskOrder + 1).ToList() };
    bool bigRefused; try { WorldUpdate.Decode(bigOrder.Encode()); bigRefused = false; } catch (InvalidDataException) { bigRefused = true; }
    Check(bigRefused, "oversized task order refused");
    ts.Creatures.Add(7);
    var cd = WorldUpdate.Decode(tb.Diff(ts).Encode());
    Check(cd.Creatures != null && cd.Creatures.SequenceEqual(new[] { 7 }) && cd.TaskOrder == null && tb.Diff(ts) == null
          && WorldUpdate.Decode(tb.Full(ts)[0].Encode()).Creatures.SequenceEqual(new[] { 7 }), "found creatures: sent when they change and in the full state");

    // Fishing: the whole state round trips; the host prices catches as the game does.
    var fu = new FishingUpdate { ReelSpeed = 2, ReelPower = 1, InventorySpace = 3, BoostPower = 1, BaitLevel = 4, FishingLevel = 5, FishingExp = 17, FirstStarted = true, AutoFishing = true,
      ReelSpeedStat = 1.3f, ReelPowerStat = 2, BoostPowerStat = 2, InventorySpaceStat = 16, BaitStrengthStat = 180 };
    fu.Fish.Add(new FishState { Name = "Carp", Size10 = 83, Rating = 3, Value = 45 });
    fu.Fish.Add(new FishState { Name = "Carp", Size10 = 83, Rating = 3, Value = 45 });
    var fd2 = FishingUpdate.Decode(fu.Encode());
    Check(fd2.FishingLevel == 5 && fd2.AutoFishing && fd2.ReelSpeedStat == 1.3f && fd2.BaitStrengthStat == 180 && fd2.Fish.Count == 2 && fd2.Fish[1].Equals(fu.Fish[0]),
      "fishing state round trips (duplicate fish kept)");
    Check(FishRules.SellValue(10, 8f, 5f, 10f, 6f) == 45 && FishRules.SellValue(10, 5.5f, 5f, 10f, 6f) == 6, "fish sale value as FishingMinigame computes it");
    Check(FishRules.ExpForNextLevel(0) == 56 && FishRules.ExpForNextLevel(1) == 75, "fishing level-up EXP as FishingMinigame computes it");
    Check(FishRules.RatingPossible(3, 80, 5f, 10f) && !FishRules.RatingPossible(4, 80, 5f, 10f) && FishRules.RatingPossible(3, 83, 5f, 10f) && FishRules.RatingPossible(4, 83, 5f, 10f),
      "a fish's rating is checked against its rounded size (both sides of a boundary allowed)");
    Check(FishRules.Rating(4f, 5f, 10f) == 0 && FishRules.Rating(11f, 5f, 10f) == 5, "rating clamped to F..S");

    // Animals: the worker pattern (index, total, diff), names included.
    var ab = new AnimalBaseline();
    var herd = new List<AnimalState> { new AnimalState { Type = 0, X = 1, Y = 2, Growth = 0.5f, Hunger = 1f, Name = "Clucky" }, new AnimalState { Type = -1 } };
    var au = AnimalUpdate.Decode(ab.Diff(herd).Encode());
    Check(au.Total == 2 && au.Animals.Count == 2 && au.Animals[0].Value.Name == "Clucky" && au.Animals[0].Value.Growth == 0.5f && au.Animals[1].Value.Type == -1, "first animal list is everything");
    Check(ab.Diff(herd) == null, "unchanged animals not resent");
    herd[0] = new AnimalState { Type = 0, X = 1, Y = 2, Growth = 0.5f, Hunger = 0.99f, Name = "Clucky" };
    Check(ab.Diff(herd) == null, "a small hunger change isn't sent");
    herd[0] = new AnimalState { Type = 0, X = 1.5f, Y = 2, Flipped = true, Moving = true, Growth = 0.5f, Hunger = 0.99f, Name = "Cluck" };
    var am = AnimalUpdate.Decode(ab.Diff(herd).Encode());
    Check(am.Animals.Count == 1 && am.Animals[0].Key == 0 && am.Animals[0].Value.Flipped && am.Animals[0].Value.Moving && !am.Animals[0].Value.Eating && am.Animals[0].Value.Name == "Cluck",
      "moved and renamed animal sent alone, flags round trip");
    var longName = new AnimalUpdate { Total = 1 };
    longName.Animals.Add(new KeyValuePair<int, AnimalState>(0, new AnimalState { Name = new string('x', AnimalUpdate.MaxName + 1) }));
    bool nameRefused; try { AnimalUpdate.Decode(longName.Encode()); nameRefused = false; } catch (InvalidDataException) { nameRefused = true; }
    Check(nameRefused, "an over-long animal name refused");

    // Deliveries and eggs: sent whole.
    var du = new DeliveryUpdate();
    du.Deliveries.Add(new DeliveryState { Key = 7, Purchase = 1, StartX = -20, StartY = 3, TargetX = 2, TargetY = 1, X = -5, Y = 2, TimeToArrival = 300, Timer = 120.5f, Arrived = false, GoAway = true });
    du.Eggs.Add(new EggState { Key = 9, Purchase = 1, X = 4.5f, Y = -1 });
    var dd = DeliveryUpdate.Decode(du.Encode());
    Check(dd.Deliveries.Count == 1 && dd.Deliveries[0].Key == 7 && dd.Deliveries[0].Timer == 120.5f && dd.Deliveries[0].GoAway && dd.Deliveries[0].StartX == -20
      && dd.Eggs.Count == 1 && dd.Eggs[0].X == 4.5f, "deliveries and eggs round trip");

    // Notices: a host popup for the joiner who caused it; only error keys.
    Check(Notice.Decode(new Notice { Key = "error.nomoney1" }.Encode()).Key == "error.nomoney1", "notice round trip");
    bool noticeRefused; try { Notice.Decode(new Notice { Key = "<b>hi</b>" }.Encode()); noticeRefused = false; } catch (InvalidDataException) { noticeRefused = true; }
    Check(noticeRefused, "a notice that isn't an error key refused");

    // Items: the first list is full; then only changes; removals; a big full list comes in parts.
    var ib = new ItemBaseline();
    var items = new Dictionary<int, ItemState> { [11] = new ItemState { Id = "wheat", Carrier = -1, X = 3, Y = 4 }, [12] = new ItemState { Id = "log", Carrier = 0, X = 0, Y = 0.5f } };
    var iu = ib.Diff(items);
    Check(iu.Count == 1 && iu[0].Full && iu[0].Last && iu[0].Items.Count == 2, "first item list is full");
    Check(ib.Diff(items).Count == 0, "items unchanged: nothing sent");
    items[11] = new ItemState { Id = "wheat", Carrier = -1, X = 3.005f, Y = 4 };
    Check(ib.Diff(items).Count == 0, "a tiny item move isn't sent");
    items[11] = new ItemState { Id = "wheat", Carrier = 2, X = 0, Y = 0.5f }; // picked up
    items.Remove(12);                                                         // delivered
    iu = ib.Diff(items);
    Check(iu.Count == 1 && !iu[0].Full && iu[0].Items.Count == 1 && iu[0].Items[0].Value.Carrier == 2 && iu[0].Removed.Count == 1 && iu[0].Removed[0] == 12, "pickup and removal sent");
    ib.Forget();
    var many = new Dictionary<int, ItemState>();
    for (int i = 0; i < ItemUpdate.ItemsPerPart + 3; i++) many[i] = new ItemState { Id = "x", Carrier = -1, X = i };
    iu = ib.Diff(many);
    Check(iu.Count == 2 && iu.All(p => p.Full) && !iu[0].Last && iu[1].Last && iu.Sum(p => p.Items.Count) == many.Count
          && iu[0].Encode().Length < Protocol.MaxFrame, "big full item list in parts (the client drops anything unlisted, so no removals needed)");
    var ir = ItemUpdate.Decode(new ItemUpdate { Full = true, Last = false, Items = { new KeyValuePair<int, ItemState>(-7, new ItemState { Id = "egg", Carrier = 4, X = -0.25f, Y = 0.75f }) }, Removed = { 9 } }.Encode());
    Check(ir.Full && !ir.Last && ir.Items[0].Key == -7 && ir.Items[0].Value.Id == "egg" && ir.Items[0].Value.Carrier == 4 && ir.Items[0].Value.X == -0.25f && ir.Removed[0] == 9, "item update round trip");
    var gdb = new BuildingBaseline(BuildingUpdate.GuyDetailsKind);
    var gdNow = new Dictionary<int, Dictionary<string, string>> { [2] = new Dictionary<string, string> { ["name"] = "Bo", ["jobs"] = "CH" } };
    var gd = BuildingUpdate.Decode(gdb.Diff(gdNow).Encode());
    gdNow[2]["jobs"] = "C";
    var gd2 = gdb.Diff(gdNow);
    Check(gd.Type == BuildingUpdate.GuyDetailsKind && gd.Buildings[0].Key == 2 && gd.Buildings[0].Value["name"] == "Bo"
          && gd2.Buildings[0].Value.Count == 1 && gd2.Buildings[0].Value["jobs"] == "C"
          && BuildingUpdate.Decode(new BuildingBaseline().Diff(gdNow).Encode()).Type == BuildingUpdate.Kind, "worker details: own kind, only changes sent");
  }

  private static void Pump(Func<bool> done, Session host, Session[] clients, double seconds = 5)
  {
    var end = DateTime.Now.AddSeconds(seconds);
    while (!done() && DateTime.Now < end)
    {
      host?.Update();
      foreach (var c in clients) c.Update();
      Thread.Sleep(10);
    }
  }

  // Sends a hand-made Hello and returns the Reject reason (or "" if none came).
  private static string RawHello(int port, ushort version)
  {
    using (var tcp = new TcpClient("127.0.0.1", port))
    {
      var stream = tcp.GetStream();
      var hello = Protocol.Frame(Msg.Hello, w => { w.Write(version); w.Write("raw"); w.Write("Raw"); });
      stream.Write(hello, 0, hello.Length);
      stream.ReadTimeout = 3000;
      var r = new BinaryReader(stream);
      try { r.ReadInt32(); return r.ReadByte() == (byte)Msg.Reject ? r.ReadString() : ""; }
      catch (IOException) { return ""; }
    }
  }

  private static bool RawGarbage(int port)
  {
    using (var tcp = new TcpClient("127.0.0.1", port))
    {
      var stream = tcp.GetStream();
      stream.Write(new byte[] { 0xff, 0xff, 0xff, 0x7f }, 0, 4); // claims a 2 GB frame
      stream.ReadTimeout = 3000;
      try { return stream.Read(new byte[1], 0, 1) <= 0; }
      catch (IOException) { return true; }
    }
  }

  // Runs a blocking raw-socket check on another thread while the sessions keep running here.
  private static T WhilePumping<T>(Func<T> check, Session host, Session[] clients)
  {
    var task = System.Threading.Tasks.Task.Run(check);
    Pump(() => task.IsCompleted, host, clients);
    return task.Result;
  }

  // An in-memory connection pair, standing in for Steam.
  private sealed class MemConnection : IConnection
  {
    public MemConnection Other;
    private readonly Queue<byte[]> _inbox = new Queue<byte[]>();
    private string _reason;
    public string Remote => "memory";
    public bool IsClosed => _reason != null && _inbox.Count == 0;
    public string CloseReason => _reason;
    public bool Dropped { get; private set; }
    public void Send(byte[] frame) { if (_reason == null && Other._reason == null) Other._inbox.Enqueue(frame.Skip(4).ToArray()); }
    public bool TryReceive(out byte[] payload) { payload = _inbox.Count > 0 ? _inbox.Dequeue() : null; return payload != null; }
    public void Close(string reason) { Dropped = true; End(reason); }
    public void Abort(string reason) { Dropped = true; End(reason); }
    private void End(string reason) { if (_reason == null) _reason = reason; if (Other._reason == null) Other._reason = "connection closed"; }
  }

  private sealed class MemListener : IListener
  {
    private readonly Queue<IConnection> _waiting = new Queue<IConnection>();
    private readonly List<IConnection> _all = new List<IConnection>();
    public IConnection Connect()
    {
      var a = new MemConnection(); var b = new MemConnection { Other = a }; a.Other = b;
      _waiting.Enqueue(b);
      _all.Add(b);
      return a;
    }
    public bool TryAccept(out IConnection c) { c = _waiting.Count > 0 ? _waiting.Dequeue() : null; return c != null; }
    public void Stop() { foreach (var c in _all) c.Abort("listen socket closed"); }
  }

  private static void Check(bool ok, string what)
  {
    Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
    if (!ok) _failures++;
  }
}
