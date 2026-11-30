using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TinyMultiplayer.Net;
using UnityEngine;
using CaughtFish = FishingMinigame.CaughtFish;
using FishingUpgrades = FishingMinigame.FishingUpgrades;

namespace TinyMultiplayer
{
  /// <summary>
  /// The fishing minigame, shared like gold and inventory: one set of upgrades, one fishing level and one
  /// bag of caught fish, the host's (saved with its farm; selling turns fish into gold). Each
  /// player still fishes in their own minigame window. A joiner's catch, sale or upgrade goes to the host
  /// as an action; the host prices catches itself, and its state comes back whole when it changes.
  /// </summary>
  internal static class FishingSync
  {
    private static readonly AccessTools.FieldRef<FishingMinigame, FishData> FishOnLine = AccessTools.FieldRefAccess<FishingMinigame, FishData>("fishOnLine");
    private static readonly AccessTools.FieldRef<FishingMinigame, float> FishSize = AccessTools.FieldRefAccess<FishingMinigame, float>("fishSize");
    private static readonly AccessTools.FieldRef<FishingMinigame, FishRating> FishRatingOnLine = AccessTools.FieldRefAccess<FishingMinigame, FishRating>("fishRating");
    private static readonly AccessTools.FieldRef<FishingMinigame, float> ReelSpeed = AccessTools.FieldRefAccess<FishingMinigame, float>("reelSpeed");
    private static readonly AccessTools.FieldRef<FishingMinigame, int> ReelPower = AccessTools.FieldRefAccess<FishingMinigame, int>("reelPower");
    private static readonly AccessTools.FieldRef<FishingMinigame, int> BoostPower = AccessTools.FieldRefAccess<FishingMinigame, int>("boostPower");
    private static readonly AccessTools.FieldRef<FishingMinigame, int> InventorySpace = AccessTools.FieldRefAccess<FishingMinigame, int>("inventorySpace");
    private static readonly AccessTools.FieldRef<FishingMinigame, int> BaitStrength = AccessTools.FieldRefAccess<FishingMinigame, int>("baitStrength");
    private static readonly Action<FishingMinigame> CheckCosts = AccessTools.MethodDelegate<Action<FishingMinigame>>(AccessTools.Method(typeof(FishingMinigame), "CheckCosts"));
    private static readonly Action<FishingMinigame> SortInventory = AccessTools.MethodDelegate<Action<FishingMinigame>>(AccessTools.Method(typeof(FishingMinigame), "SortInventory"));
    private static readonly Action<FishingMinigame, bool> CaughtNotification =
      AccessTools.MethodDelegate<Action<FishingMinigame, bool>>(AccessTools.Method(typeof(FishingMinigame), "EnableNotificationForCaughtFish"));

    // The upgrades, by the action's number: the cost and level-cap fields CheckCosts and the Upgrade methods use.
    public const int ReelSpeedUp = 0, ReelPowerUp = 1, BoostPowerUp = 2, BaitUp = 3, AutoFishingUp = 4, InventoryUp = 5;
    private static readonly AccessTools.FieldRef<FishingMinigame, int>[] Costs =
    {
      AccessTools.FieldRefAccess<FishingMinigame, int>("reelSpeedCost"), AccessTools.FieldRefAccess<FishingMinigame, int>("reelPowerCost"),
      AccessTools.FieldRefAccess<FishingMinigame, int>("boostPowerCost"), AccessTools.FieldRefAccess<FishingMinigame, int>("baitStrengthCost"),
      AccessTools.FieldRefAccess<FishingMinigame, int>("autoFishCost"), AccessTools.FieldRefAccess<FishingMinigame, int>("inventorySpaceCost"),
    };
    private static readonly AccessTools.FieldRef<FishingMinigame, int>[] Caps =
    {
      AccessTools.FieldRefAccess<FishingMinigame, int>("reelSpeedLevelMax"), AccessTools.FieldRefAccess<FishingMinigame, int>("reelPowerLevelMax"),
      AccessTools.FieldRefAccess<FishingMinigame, int>("boostPowerLevelMax"), AccessTools.FieldRefAccess<FishingMinigame, int>("baitLevelMax"),
      null, AccessTools.FieldRefAccess<FishingMinigame, int>("inventoryLevelMax"),
    };

    /// <summary>A real catch takes half a minute or more (catch timer, then reeling): more often than this is refused.</summary>
    private const float MinSecondsBetweenCatches = 5f;

    private static byte[] _sent;                // host: the state last broadcast
    private static FishingUpdate _pending;      // client: arrived before the minigame had its upgrades
    private static readonly Dictionary<byte, float> LastCatch = new Dictionary<byte, float>();
    private static readonly Dictionary<CaughtFish, float> Selling = new Dictionary<CaughtFish, float>(); // client: sale sent, waiting for the host

    public static void Reset()
    {
      _sent = null;
      _pending = null;
      LastCatch.Clear();
      Selling.Clear();
    }

    /// <summary>Host: the next tick sends the whole state again (a client loaded, or a full resync).</summary>
    public static void Forget() => _sent = null;

    private static int Level(FishingUpgrades u, int upgrade)
    {
      switch (upgrade)
      {
        case ReelSpeedUp: return u.reelSpeed;
        case ReelPowerUp: return u.reelPower;
        case BoostPowerUp: return u.boostPower;
        case BaitUp: return u.baitLevel;
        case AutoFishingUp: return u.autoFishing ? 1 : 0;
        case InventoryUp: return u.inventorySpace;
        default: return -1;
      }
    }

    /// <summary>The Upgrade method's own test, after its CheckCosts: enough gold, not maxed.</summary>
    private static bool WouldBuy(Manager m, FishingMinigame f, int upgrade)
    {
      if (upgrade < 0 || upgrade >= Costs.Length) return false;
      CheckCosts(f);
      if (m.GoldCurrency < Costs[upgrade](f)) return false;
      return upgrade == AutoFishingUp ? !f.activeUpgrades.autoFishing : Level(f.activeUpgrades, upgrade) + 1 <= Caps[upgrade](f);
    }

    private static FishState StateOf(CaughtFish c) =>
      new FishState { Name = c.fishName, Size10 = Mathf.RoundToInt(c.fishSize * 10f), Rating = (int)c.rating, Value = c.sellValue };

    private static FishingMinigame Ready(FishingMinigame f) =>
      f != null && f.activeUpgrades != null && f.currentHeldInventory != null && f.caughtFishList != null ? f : null;

    // ================================ host ================================

    /// <summary>5 times a second: the state, if it changed since it was last sent.</summary>
    public static void HostTick(Session session)
    {
      var f = Ready(FishingMinigame.instance);
      if (f == null) return;
      var a = f.activeUpgrades;
      var u = new FishingUpdate
      {
        ReelSpeed = a.reelSpeed, ReelPower = a.reelPower, InventorySpace = a.inventorySpace, BoostPower = a.boostPower, BaitLevel = a.baitLevel,
        FishingLevel = a.fishingLevel, FishingExp = a.fishingEXP, FirstStarted = a.fishingFirstStarted, AutoFishing = a.autoFishing,
        ReelSpeedStat = ReelSpeed(f), ReelPowerStat = ReelPower(f), BoostPowerStat = BoostPower(f), InventorySpaceStat = InventorySpace(f), BaitStrengthStat = BaitStrength(f),
      };
      foreach (var fish in f.currentHeldInventory)
        if (fish != null && u.Fish.Count < FishingUpdate.MaxFish) u.Fish.Add(StateOf(fish));
      byte[] bytes = u.Encode();
      if (_sent != null && bytes.SequenceEqual(_sent)) return;
      _sent = bytes;
      session.BroadcastWorld(bytes);
    }

    /// <summary>A joiner's catch, priced by the host: a fish of this game, a size it can have, at the shared fishing level, with room in the bag.</summary>
    public static void Catch(Manager m, byte player, PlayerAction a)
    {
      var f = Ready(FishingMinigame.instance);
      if (f == null) return;
      FishData fish = f.allCatchableFish.FirstOrDefault(x => x != null && x.fishName == a.Item);
      if (fish == null || fish.maxSize <= fish.minSize) return;
      if (a.X < Mathf.FloorToInt(fish.minSize * 10f) || a.X > Mathf.CeilToInt(fish.maxSize * 10f)) return;
      if (fish.fellaLevelRequiredToCatch > f.activeUpgrades.fishingLevel || f.currentHeldInventory.Count >= InventorySpace(f)) return;
      if (!FishRules.RatingPossible(a.Y, a.X, fish.minSize, fish.maxSize)) return;
      float now = Time.unscaledTime;
      if (LastCatch.TryGetValue(player, out float last) && now - last < MinSecondsBetweenCatches) return;
      LastCatch[player] = now;

      float size = a.X / 10f;
      int baseValue = fish.linkedItem != null ? fish.linkedItem.value : 5;
      var caught = new CaughtFish
      {
        fishName = fish.fishName,
        fishSize = size,
        rating = (FishRating)a.Y,
        sellValue = FishRules.SellValue(baseValue, size, fish.minSize, fish.maxSize, fish.averageSize),
      };
      // What AddCaughtFish does for the host's own catch...
      f.caughtFishList.Add(caught);
      f.currentHeldInventory.Add(caught);
      int count = f.currentHeldInventory.Count;
      if (f.inventoryScrollbar != null) f.inventoryScrollbar.maxHeight = count > 4 ? 90f + (count - 4) * 90f : 90f;
      var up = f.activeUpgrades;
      up.fishingEXP += 4;
      // ...and the level-up its Update would do next frame, which only runs while the host itself is fishing.
      int target = FishRules.ExpForNextLevel(up.fishingLevel);
      if (up.fishingEXP >= target) { up.fishingEXP -= target; up.fishingLevel++; }
      if (f.inventoryMenu != null && !f.inventoryMenu.gameObject.activeSelf) CaughtNotification(f, true);
    }

    /// <summary>A joiner sold a fish in the bag: through SellFish when the host's inventory list shows it, else its gold and removal.</summary>
    public static void Sell(Manager m, PlayerAction a)
    {
      var f = Ready(FishingMinigame.instance);
      if (f == null) return;
      CaughtFish fish = f.currentHeldInventory.FirstOrDefault(c => c != null && c.fishName == a.Item && Mathf.RoundToInt(c.fishSize * 10f) == a.X && c.sellValue == a.Y);
      if (fish == null) return;
      if (f.inventorySlots != null && f.inventorySlots.ContainsKey(fish)) f.SellFish(fish);
      else
      {
        f.currentHeldInventory.Remove(fish);
        m.GoldCurrency += fish.sellValue;
      }
    }

    /// <summary>A joiner's upgrade, if it is still the level they saw and the host's Upgrade method would buy it (so no deny sound plays here).</summary>
    public static void Upgrade(Manager m, PlayerAction a)
    {
      var f = Ready(FishingMinigame.instance);
      if (f == null || Level(f.activeUpgrades, a.X) != a.Y || !WouldBuy(m, f, a.X)) return;
      // The Upgrade methods also point the host's hover description at the upgrade; that's the joiner's hover, not the host's.
      string description = m.dp_currentDescription;
      bool descriptionSet = m.dp_set;
      try
      {
        switch (a.X)
        {
          case ReelSpeedUp: f.UpgradeReelSpeed(); break;
          case ReelPowerUp: f.UpgradeReelPower(); break;
          case BoostPowerUp: f.UpgradeBoostPower(); break;
          case BaitUp: f.UpgradeBaitStrength(); break;
          case AutoFishingUp: f.UpgradeAutoFishing(); break;
          case InventoryUp: f.UpgradeInventorySpace(); break;
        }
      }
      finally
      {
        m.dp_currentDescription = description;
        m.dp_set = descriptionSet;
      }
    }

    // ================================ client ================================

    public static void Apply(FishingUpdate u)
    {
      _pending = u;
      ClientTick();
    }

    /// <summary>Every frame on a copy: puts in a state that arrived before the minigame made its upgrades (its Update does, once the farm has started).</summary>
    public static void ClientTick()
    {
      if (_pending == null) return;
      var f = Ready(FishingMinigame.instance);
      if (f == null) return;
      var u = _pending;
      _pending = null;

      var a = f.activeUpgrades;
      a.reelSpeed = u.ReelSpeed; a.reelPower = u.ReelPower; a.inventorySpace = u.InventorySpace; a.boostPower = u.BoostPower; a.baitLevel = u.BaitLevel;
      a.fishingLevel = u.FishingLevel; a.fishingEXP = u.FishingExp; a.fishingFirstStarted = u.FirstStarted; a.autoFishing = u.AutoFishing;
      ReelSpeed(f) = u.ReelSpeedStat;
      ReelPower(f) = u.ReelPowerStat;
      BoostPower(f) = u.BoostPowerStat;
      InventorySpace(f) = u.InventorySpaceStat;
      BaitStrength(f) = u.BaitStrengthStat;
      CheckCosts(f);

      // The bag: keep the fish (and their inventory rows) that are still there, add new ones, remove sold ones as SellFish does.
      var pool = new List<CaughtFish>(f.currentHeldInventory);
      var bag = new List<CaughtFish>(u.Fish.Count);
      foreach (var want in u.Fish)
      {
        int i = pool.FindIndex(c => c != null && StateOf(c).Equals(want));
        if (i >= 0) { bag.Add(pool[i]); pool.RemoveAt(i); continue; }
        bag.Add(new CaughtFish { fishName = want.Name, fishSize = want.Size10 / 10f, rating = (FishRating)Mathf.Clamp(want.Rating, 0, 5), sellValue = want.Value });
      }
      bool removedRows = false;
      foreach (var gone in pool)
      {
        if (gone == null) continue;
        Selling.Remove(gone);
        if (f.inventorySlots == null || !f.inventorySlots.TryGetValue(gone, out var slot)) continue;
        f.allInventorySlotRefs.Remove(slot.slotRef);
        f.inventorySlots.Remove(gone);
        UnityEngine.Object.Destroy(slot.slotRef);
        removedRows = true;
      }
      f.currentHeldInventory.Clear();
      f.currentHeldInventory.AddRange(bag);
      if (removedRows) SortInventory(f);
      int count = bag.Count;
      if (f.inventoryScrollbar != null) f.inventoryScrollbar.maxHeight = count > 4 ? 90f + (count - 4) * 90f : 90f;
    }

    /// <summary>On a copy: the catch goes to the host (it shows up in the bag with the next update). The catch display still plays here.</summary>
    internal static bool CatchOnCopy(FishingMinigame f)
    {
      FishData fish = FishOnLine(f);
      if (fish != null)
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.FishCatch, Item = fish.fishName, X = Mathf.RoundToInt(FishSize(f) * 10f), Y = (int)FishRatingOnLine(f) });
      return false;
    }

    /// <summary>On a copy: the sale goes to the host; a second click on the same row before the host answers isn't sent again.</summary>
    internal static bool SellOnCopy(CaughtFish fish)
    {
      if (fish == null) return false;
      float now = Time.unscaledTime;
      if (Selling.TryGetValue(fish, out float sent) && now - sent < 3f) return false;
      Selling[fish] = now;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.FishSell, Item = fish.fishName, X = Mathf.RoundToInt(fish.fishSize * 10f), Y = fish.sellValue });
      return false;
    }

    /// <summary>On a copy: an upgrade the game would buy goes to the host; one it would refuse runs here (its deny sound).</summary>
    internal static bool UpgradeOnCopy(FishingMinigame f, int upgrade)
    {
      var m = Manager.instance;
      if (m == null || Ready(f) == null || !WouldBuy(m, f, upgrade)) return true;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.FishUpgrade, X = upgrade, Y = Level(f.activeUpgrades, upgrade) });
      return false;
    }
  }

  /// <summary>On a copy, the fishing minigame's catches, sales and upgrades go to the host.</summary>
  [HarmonyPatch(typeof(FishingMinigame))]
  internal static class FishingHooks
  {
    private static readonly AccessTools.FieldRef<FishingMinigame, bool> Casted = AccessTools.FieldRefAccess<FishingMinigame, bool>("casted");
    private static readonly AccessTools.FieldRef<FishingMinigame, bool> Manually = AccessTools.FieldRefAccess<FishingMinigame, bool>("fishingManually");
    private static readonly AccessTools.FieldRef<FishingMinigame, bool> Playing = AccessTools.FieldRefAccess<FishingMinigame, bool>("minigameActive");

    /// <summary>
    /// Auto fishing is the host's alone (else every player's fella fills the shared bag): on a copy the minigame
    /// runs as if it weren't bought, so the joiner casts by hand. The shared upgrade stays as the host sent it.
    /// </summary>
    [HarmonyPrefix, HarmonyPatch("Update")]
    private static void NoAutoCast(FishingMinigame __instance, out bool __state)
    {
      var u = __instance.activeUpgrades;
      __state = FarmTransfer.PlayingCopy && u != null && u.autoFishing;
      if (__state) u.autoFishing = false;
    }

    [HarmonyPostfix, HarmonyPatch("Update")]
    private static void RestoreAutoCast(FishingMinigame __instance, bool __state)
    {
      if (!__state) return;
      __instance.activeUpgrades.autoFishing = true;
      // The game hides the cast button once auto fishing is bought; a joiner needs it.
      var button = __instance.fishingManualCastButton;
      bool idle = !Casted(__instance) && !Manually(__instance) && !Playing(__instance);
      if (button != null && button.activeSelf != idle) button.SetActive(idle);
    }

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.AddCaughtFish))]
    private static bool AddCaughtFish(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.CatchOnCopy(__instance);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.SellFish))]
    private static bool SellFish(CaughtFish fishToSell) => !FarmTransfer.PlayingCopy || FishingSync.SellOnCopy(fishToSell);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeReelSpeed))]
    private static bool ReelSpeed(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.ReelSpeedUp);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeReelPower))]
    private static bool ReelPower(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.ReelPowerUp);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeBoostPower))]
    private static bool BoostPower(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.BoostPowerUp);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeBaitStrength))]
    private static bool Bait(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.BaitUp);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeAutoFishing))]
    private static bool AutoFishing(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.AutoFishingUp);

    [HarmonyPrefix, HarmonyPatch(nameof(FishingMinigame.UpgradeInventorySpace))]
    private static bool Inventory(FishingMinigame __instance) => !FarmTransfer.PlayingCopy || FishingSync.UpgradeOnCopy(__instance, FishingSync.InventoryUp);
  }
}
