
> [!CAUTION]
> **This project uses AI! You can read more about it [HERE](https://github.com/Epic-Oreo/TinyLib/blob/main/AI_DISCLOSURE.md)**

# TinyMultiplayer

Co-op multiplayer for **Tiny Terraces**. One player hosts their farm and up to three friends join it. Everyone shares the same farm, gold and inventory, and anyone can plant, harvest, build, fish, look after animals and use the shop.

Work in progress: it works well over IP, but Steam joining hasn't been tested yet.

## Installing
1. Install [MelonLoader](https://melonwiki.xyz/) for Tiny Terraces.
2. Put [TinyLib](https://github.com/Epic-Oreo/TinyLib)'s `TinyLib.dll` and `TinyMultiplayer.dll` in the game's `Mods` folder.
3. Everyone who plays together needs the same game version and the same content mods. If something doesn't match, joining tells you what.

## Playing
Open TinyLib's menu and go to the **Multiplayer** section.

- **Host:** load your farm, then press **Host**. Your friends need your address (shown in the menu) and the port (7777 by default).
- **Join:** from the main menu, enter the host's address and press **Join**. You play on a copy of the host's farm. It's never saved on your side, so your own saves are safe.
- **Leave:** quit to the main menu. If your connection drops, the game tries to rejoin by itself for a minute.
- **Chat:** open the console and type. Any line that doesn't start with `/` is sent as chat.
- You can see the other players' cursors on the farm, in their own colour and with their name.

Playing over the internet: the host forwards the TCP port on their router, or everyone uses a VPN such as [Tailscale](https://tailscale.com/).

### Commands
| Command | What it does |
|---|---|
| `/host [port] [password]` | Host your farm |
| `/join <address[:port]> [password]` | Join a farm |
| `/host steam` / `/join steam <steamid64>` | The same through Steam (untested) |
| `/say <text>` | Chat |
| `/mp` | Show who's connected |
| `/mp stop` | Stop hosting or leave |
| `/mp name <name>` | Set your name |

## Good to know
- The host's game runs the farm. Your actions take effect once the host's game confirms them, so there can be a short delay.
- You can't change the workers' jobs, names or hats while you're a joiner. The host does that.
- Joiners don't see the person creator's claw animation. The new worker still appears.

## For mod makers
Other mods can send their own messages between players through TinyLib's `ModNet`. See the [multiplayer API docs](https://github.com/Epic-Oreo/TinyLib/blob/main/docs/multiplayer.md).
