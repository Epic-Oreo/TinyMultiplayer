using System.Linq;
using TinyLib;
using TinyMultiplayer.Net;

namespace TinyMultiplayer
{
  /// <summary>Console commands: /host, /join, /mp.</summary>
  public static class MpCommands
  {
    public static void RegisterAll()
    {
      Commands.Register(new Commands.Command
      {
        Name = "host", Usage = "[port]",
        Description = $"Hosts a multiplayer game (port {Protocol.DefaultPort} unless given).",
        Run = ctx =>
        {
          int port = Protocol.DefaultPort;
          if (ctx.Arg(0) != null && !int.TryParse(ctx.Arg(0), out port)) { ctx.Error("Usage: /host [port]"); return; }
          string error = TinyMultiplayerMod.Host(port);
          if (error != null) ctx.Error(error);
          else ctx.Reply($"Hosting. Friends join with /join {TinyMultiplayerMod.HostAddressText}");
        }
      });

      Commands.Register(new Commands.Command
      {
        Name = "join", Usage = "<ip[:port]>",
        Description = "Joins a multiplayer game.",
        Run = ctx =>
        {
          if (ctx.Arg(0) == null) { ctx.Error("Usage: /join <ip[:port]>"); return; }
          string error = TinyMultiplayerMod.Join(ctx.Arg(0));
          if (error != null) ctx.Error(error);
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
