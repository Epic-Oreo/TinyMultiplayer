#!/bin/sh
# Builds Tools/MpCli.cs with the mod's Net/ code and runs it with mono. Examples:
#   ./cli.sh selftest
#   ./cli.sh host 7777
#   ./cli.sh join 127.0.0.1:7777 Bob --trace
set -e
here="$(cd "$(dirname "$0")" && pwd)"
out="$here/../obj/MpCli"
mkdir -p "$out"
mcs -nologo -out:"$out/MpCli.exe" "$here/MpCli.cs" "$here"/../Net/*.cs
# Match the game's version and mod content (written by the mod), unless --compat was given.
game="${GAME_DIR:-$HOME/Library/Application Support/CrossOver/Bottles/Steam/drive_c/Program Files (x86)/Steam/steamapps/common/Tiny Terraces/TinyTerraces}"
compat="$game/UserData/TinyMultiplayer/compat.txt"
case " $* " in *" --compat "*) ;; *) [ -f "$compat" ] && set -- "$@" --compat "$compat" ;; esac
exec mono "$out/MpCli.exe" "$@"
