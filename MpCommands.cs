using System.Linq;
using TinyLib;
using TinyMultiplayer.Net;

namespace TinyMultiplayer
{
  /// <summary>Console commands: /host, /join, /say, /mp.</summary>
  public static class MpCommands
  {
    public static void RegisterAll()
    {
      Commands.Register(new Commands.Command
      {
        Name = "host", Usage = "[<port> | steam] [<password>]",
        Description = $"Hosts a multiplayer game (port {Protocol.DefaultPort} unless given; steam: over Steam, friends join from their menu). With a password, joiners must give it.",
        Run = ctx =>
        {
          if (ctx.Arg(0) == "steam")
          {
            string steamError = TinyMultiplayerMod.HostSteam(ctx.Arg(1));
            if (steamError != null) ctx.Error(steamError); else ctx.Reply($"Hosting on {TinyMultiplayerMod.HostAddressText}");
            return;
          }
          int port = Protocol.DefaultPort;
          if (ctx.Arg(0) != null && !int.TryParse(ctx.Arg(0), out port)) { ctx.Error("Usage: /host [<port> | steam] [<password>]"); return; }
          string error = TinyMultiplayerMod.Host(port, ctx.Arg(1));
          if (error != null) ctx.Error(error);
          else ctx.Reply($"Hosting. Friends join with /join {TinyMultiplayerMod.HostAddressText}");
        }
      });

      Commands.Register(new Commands.Command
      {
        Name = "join", Usage = "<ip[:port]> [<password>] | steam <steamid64> [<password>]",
        Description = "Joins a multiplayer game, by address or over Steam.",
        Run = ctx =>
        {
          if (ctx.Arg(0) == null) { ctx.Error("Usage: /join <ip[:port]> [<password>] | steam <steamid64> [<password>]"); return; }
          if (ctx.Arg(0) == "steam")
          {
            if (!ulong.TryParse(ctx.Arg(1), out ulong steamId)) { ctx.Error("Usage: /join steam <steamid64> [<password>]"); return; }
            string steamError = TinyMultiplayerMod.JoinSteam(steamId, ctx.Arg(2));
            if (steamError != null) ctx.Error(steamError);
            return;
          }
          string error = TinyMultiplayerMod.Join(ctx.Arg(0), ctx.Arg(1));
          if (error != null) ctx.Error(error);
        }
      });

      Commands.Register(new Commands.Command
      {
        Name = "say", Aliases = new[] { "chat" }, Usage = "<text>",
        Description = "Says something to everyone in the multiplayer game.",
        Run = ctx =>
        {
          var s = TinyMultiplayerMod.Session;
          if (s.State != SessionState.Hosting && s.State != SessionState.Connected) { ctx.Error("Not in a game."); return; }
          if (string.IsNullOrWhiteSpace(ctx.Rest)) { ctx.Error("Usage: /say <text>"); return; }
          s.SendChat(ctx.Rest);
        }
      });

      Commands.Register(new Commands.Command
      {
        Name = "mp", Usage = "[stop | name <name> | trace]",
        Description = "Multiplayer status. stop: leave or stop hosting. name: set your name. trace: log every message.",
        Run = ctx =>
        {
          var s = TinyMultiplayerMod.Session;
          switch (ctx.Arg(0))
          {
            case null:
              ctx.Reply(s.State == SessionState.Offline ? $"Offline. Name: {TinyMultiplayerMod.Name}"
                : s.State == SessionState.Hosting ? $"Hosting on {TinyMultiplayerMod.HostAddressText}"
                : $"{s.State} to {s.Target}");
              foreach (var p in s.Players) ctx.Reply("  " + TinyMultiplayerMod.PlayerLine(p));
              break;
            case "stop":
              if (s.State == SessionState.Offline) ctx.Error("Not in a game.");
              else s.Stop();
              break;
            case "name":
              if (ctx.Args.Length < 2) { ctx.Error("Usage: /mp name <name>"); return; }
              if (s.State != SessionState.Offline) { ctx.Error("Change your name before hosting or joining."); return; }
              TinyMultiplayerMod.Name = string.Join(" ", ctx.Args.Skip(1));
              ctx.Reply($"Name: {TinyMultiplayerMod.Name}");
              break;
            case "trace":
              s.Trace = !s.Trace;
              ctx.Reply($"Message trace {(s.Trace ? "on" : "off")}.");
              break;
            default:
              ctx.Error("Usage: /mp [stop | name <name> | trace]");
              break;
          }
        }
      });
    }
  }
}
