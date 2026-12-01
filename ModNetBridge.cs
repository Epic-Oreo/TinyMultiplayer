using System.Collections.Generic;
using System.Linq;
using TinyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>Lets other mods talk to their copies in the other players' games (TinyLib.ModNet), over ModData messages.</summary>
  internal sealed class ModNetBridge : ModNet.IProvider
  {
    private readonly Session _session;

    private ModNetBridge(Session session) => _session = session;

    public static void Install(Session session)
    {
      ModNet.Provider = new ModNetBridge(session);
      session.ModDataReceived = ModNet.Deliver;
    }

    public bool InSession => _session.State == SessionState.Hosting || _session.State == SessionState.Connected;
    public byte LocalId => _session.LocalId;
    public IEnumerable<byte> OtherPlayers => _session.Players.Where(p => p.Id != _session.LocalId).Select(p => p.Id).ToList();
    public string NameOf(byte id) => Presence.NameOf(_session, id);
    public Color ColorOf(byte id) => Presence.ColorOf(id);
    public void Send(string channel, byte[] data) => _session.SendModData(channel, data);
  }
}
