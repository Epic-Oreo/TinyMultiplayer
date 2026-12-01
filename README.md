# TinyMultiplayer

Co-op multiplayer for **Tiny Terraces**: one player hosts their farm, others join by IP and port (Steam comes later). Built on [TinyLib](https://github.com/Epic-Oreo/TinyLib)'s in-game menu and console. Needs `TinyLib.dll` in the game's `Mods` folder.

Work in progress: players can connect, see each other in a list with their ping, and see each other's mouse on the farm (the game's arrow in the player's colour, with their name). Joining loads a copy of the host's farm (into spare save slot 90, never saved), after checking you have the same game version and mod content. From then on the joiner watches the host's farm live: bought land, tilled soil, floors, buildings, watering, crops, weeds, workers (position, facing, animation), gold and inventory follow the host, while the joiner's own simulation is off. Joiners can plant (click, drag, area planting), mark for harvest, sickle-harvest, place buildings/floors/soil, demolish (destruction mode), buy land (axe) and buy and sell in the shop: those become actions the host carries out with the shared gold and inventory (30 a second per player at most). Production building menus, beehives, fishing and animals (buying, housing, eggs) are synced too. Leaving (or losing the connection) takes the joiner back to the main menu; after a lost connection it rejoins by itself for a minute. Items on the ground and carried by workers follow too, and so do building contents (production timers, filled, recipes, counts for kegs, ovens, pots, fermenters, windmills, useful barrels, tree taps, beehive frames/level and honey, auto seeder, compost heap, fish trap, person creator), workers' names, jobs, levels and hats, the creatures found for the journal, the game speed, finished milestones (and what they unlock), weather and time of day. Not shown on joiners: the person creator's claw animation. The design and build steps are in `multiplayer-plan.md` in the TinyT workspace.

- **Menu**: a "Multiplayer" section in TinyLib's menu: your name, Host (port), Join (address), the player list.
- **Commands**: `/host [port] [password]` (default 7777) or `/host steam [password]`, `/join <ip[:port] | [ipv6]:port> [password]` or `/join steam <steamid64> [password]` (the menu also lists Steam friends in the game, with Join; Steam is untested), `/say <text>` (chat, also `/chat`; in a game, any console line without `/` is chat too), `/mp` (status), `/mp stop`, `/mp name <name>`, `/mp trace` (log every message).
- Join from the main menu (joining loads the host's farm); the host must be on their farm.
- To play over the internet the host forwards the TCP port, or both use a VPN such as Tailscale.

## Testing without a second game
`Tools/cli.sh` builds a command-line player from the mod's own `Net/` code and runs it with mono:
- `Tools/cli.sh selftest`: host and clients in one process; checks join, full game, version mismatch, bad data, ping, leaving.
- `Tools/cli.sh host [port] [name]` or `Tools/cli.sh join <ip[:port]> [name]`, with `--trace` to print every message. Use one as the other player for the game: its cursor circles yours on the farm. `cli.sh` passes the game's `UserData/TinyMultiplayer/compat.txt` so it matches your game version and mods. `--farm <file>` makes a CLI host send that save file, so the game can be tested as the joiner.
- `Tools/check-stripped.sh [dll...]`: finds calls into .NET or Unity methods the game's build stripped.

## Building
Clone next to TinyLib (`../TinyLib`) to build both together; otherwise it references `TinyLib.dll` from the game's `Mods` folder. Game paths are in `TinyT.Shared.props`.
