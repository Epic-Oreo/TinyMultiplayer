#!/bin/sh
# Checks mod DLLs for calls into .NET methods the game stripped (see StripCheck.cs).
#   ./check-stripped.sh                         checks bin/Debug/TinyMultiplayer.dll
#   ./check-stripped.sh path/to/A.dll B.dll     checks those
# GAME_DIR defaults to the CrossOver install, like TinyT.Shared.props.
set -e
here="$(cd "$(dirname "$0")" && pwd)"
game="${GAME_DIR:-$HOME/Library/Application Support/CrossOver/Bottles/Steam/drive_c/Program Files (x86)/Steam/steamapps/common/Tiny Terraces/TinyTerraces}"
out="$here/../obj/StripCheck"
mkdir -p "$out"
cp "$game/MelonLoader/net472/Mono.Cecil.dll" "$out/"
mcs -nologo -out:"$out/StripCheck.exe" -r:"$out/Mono.Cecil.dll" "$here/StripCheck.cs"
[ $# -eq 0 ] && set -- "$here/../bin/Debug/TinyMultiplayer.dll"
# MelonLoader swaps in its own patched mscorlib/System at runtime, so those come first.
exec mono "$out/StripCheck.exe" "$game/MelonLoader/Dependencies/MonoBleedingEdgePatches|$game/Tiny Terraces_Data/Managed" "$@"
