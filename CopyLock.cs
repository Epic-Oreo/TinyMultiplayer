using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 3: on a copy of a host's farm the host decides everything, so the copy's own simulation and
  /// farm input are off (WorldSync shows the host's farm instead). Off: plant growth, water drying and
  /// new weeds (Update_PlantGrowthHandler), the workers and animals (WorldSync/AnimalSync move them
  /// instead), egg hatching, the auto seeder, the game speed and milestones.
  /// Menus (shop, crafting) still open; their changes are undone by the next update from the host.
  /// </summary>
  [HarmonyPatch]
  internal static class CopyLock
  {
    private static readonly (System.Type type, string name)[] Targets =
    {
      (typeof(Manager), "Update_PlantGrowthHandler"),
      (typeof(Manager), "Update_LittleGuyTaskAssigner"),
      // The farm input handlers and destruction mode run (step 4): ActionHooks turns what they'd
      // change (planting, placing, demolishing, buying land) into actions for the host.
      (typeof(LittleGuy), "Update"),
      (typeof(LittleGuy), "FixedUpdate"), // walks the path: WorldSync moves them instead
      // AutoSeeder.Update: SeederSync keeps only its edit mode on copies.
      (typeof(Manager), "SpeedChange"), // the host sets the speed
      (typeof(Animal), "Update"),        // walking, eating: AnimalSync shows the host's
      // Animal.FixedUpdate (hunger, producing, sounds): AnimalHooks.FixedUpdate keeps only the sounds on copies.
      (typeof(HatchingScript), "Update"), // eggs hatch on the host; the animal comes with the animal sync
      (typeof(Manager), "CompleteProgressReward"), // the host completes milestones (shared inventory); WorldSync mirrors them
      (typeof(Beehive), "CheckForHoneyProduction"), // honey starts on the host; SpecialBuildings shows its frames
      (typeof(Honey), nameof(Honey.StartHoney)),     // the frames' fill (and the finished honey) come from the host
    };

    private static IEnumerable<MethodBase> TargetMethods()
    {
      // Rain and fog water tiles (setByRain); the host's watering arrives with its tiles. (Overloaded: by signature.)
      var water = AccessTools.Method(typeof(Manager), "WaterTile", new[] { typeof(Manager.FarmTileData), typeof(bool) });
      if (water != null) yield return water;
      else MelonLogger.Warning("CopyLock: Manager.WaterTile(FarmTileData, bool) not found (game update?); rain waters copies too.");
      foreach (var (type, name) in Targets)
      {
        var method = AccessTools.Method(type, name);
        if (method != null) yield return method;
        else MelonLogger.Warning($"CopyLock: {type.Name}.{name} not found (game update?); it stays on for copies.");
      }
    }

    /// <summary>Skips the original on a copy of a host's farm.</summary>
    private static bool Prefix() => !FarmTransfer.PlayingCopy;
  }
}
