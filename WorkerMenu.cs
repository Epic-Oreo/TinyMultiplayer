using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// The workers' jobs, names and hats from a joiner's worker menu. Jobs and names change on the copy at once and go
  /// to the host as the wanted state, not as a toggle. Hats are items in the shared inventory, so only the host swaps
  /// them. Everything comes back with the worker details (WorldSync), which redraw the menu.
  /// </summary>
  internal static class WorkerMenu
  {
    /// <summary>The jobs' letters, in worker details and GuyJob actions.</summary>
    public const string Jobs = "CHPWF";

    private static readonly Action<Manager> CheckSlotButtons = AccessTools.MethodDelegate<Action<Manager>>(AccessTools.Method(typeof(Manager), "CheckLittleGuySlotButtons"));
    private static readonly AccessTools.FieldRef<Manager, LittleGuy> WardrobeGuy = AccessTools.FieldRefAccess<Manager, LittleGuy>("lastGuyWhoOpenedCosmeticsMenu");

    public static bool Has(LittleGuy g, char job)
    {
      switch (job)
      {
        case 'C': return g.focus_Carry;
        case 'H': return g.focus_Harvest;
        case 'P': return g.focus_Plant;
        case 'W': return g.focus_Water;
        default: return g.enable_Fishing;
      }
    }

    public static void Set(LittleGuy g, char job, bool on)
    {
      switch (job)
      {
        case 'C': g.focus_Carry = on; break;
        case 'H': g.focus_Harvest = on; break;
        case 'P': g.focus_Plant = on; break;
        case 'W': g.focus_Water = on; break;
        case 'F': g.enable_Fishing = on; break;
      }
    }

    /// <summary>The jobs a worker's row has a box for (everyone can fish).</summary>
    private static bool Able(LittleGuy g, char job) =>
      job == 'C' ? g.able_Carry : job == 'H' ? g.able_Harvest : job == 'P' ? g.able_Plant : job == 'W' ? g.able_Water : job == 'F';

    /// <summary>Every worker's job boxes and the "all" boxes above them.</summary>
    public static void RedrawJobs(Manager m)
    {
      CheckSlotButtons(m);
      m.LGH_CheckButtonStuff(m.lgh_currentSortGuyType);
    }

    /// <summary>A name from another player, unless this one is typing in the same box.</summary>
    public static void ShowName(LittleGuy g, string name)
    {
      if (g.nameTextRef != null && g.nameTextRef.isFocused) return;
      g.playerSetName = name;
      if (g.nameTextRef != null) g.nameTextRef.SetTextWithoutNotify(name);
      if (g.buthover != null) g.buthover.hoverText = "Follow " + name;
    }

    /// <summary>The open hat list, after a worker's hat or the hats in storage changed.</summary>
    public static void RedrawWardrobe(Manager m)
    {
      var list = m.littleGuyCosmetic_PopulatedMenu != null ? m.littleGuyCosmetic_PopulatedMenu.gameObject : null;
      if (list == null || !list.activeInHierarchy || WardrobeGuy(m) == null) return;
      m.LittleGuy_OpenCosmeticsSelectionMenu(0, WardrobeGuy(m)); // closes an open list, as the game's own equip expects
      list.SetActive(true);
    }

    // ================================ host ================================

    private static LittleGuy At(Manager m, int index) => index >= 0 && index < m.littleGuys.Count ? m.littleGuys[index] : null;

    public static void SetJob(Manager m, PlayerAction a)
    {
      if (a.Item.Length != 1 || Jobs.IndexOf(a.Item[0]) < 0) return;
      char job = a.Item[0];
      if (a.X >= 0)
      {
        var g = At(m, a.X);
        if (g == null || !Able(g, job)) return;
        Set(g, job, a.Flag);
      }
      else // the box above the list: every worker of the type shown, as LGH_FocusCarry and the others do
        foreach (var g in m.littleGuys)
          if (g != null && ((GuyType)a.X2 == GuyType.Undefined || g.type == (GuyType)a.X2)) Set(g, job, a.Flag);
      RedrawJobs(m);
    }

    public static void Rename(Manager m, PlayerAction a)
    {
      var g = At(m, a.X);
      if (g != null) ShowName(g, Protocol.CleanGuyName(a.Item));
    }

    /// <summary>The inventory and hat part of Manager.LittleGuy_EquipCosmetic; the rest of it opens the wardrobe on this screen.</summary>
    public static void SetHat(Manager m, PlayerAction a)
    {
      var g = At(m, a.X);
      if (g == null) return;
      CosmeticData old = g.CosmeticHat, hat = null;
      if (old != null ? old.idNum == a.X2 : a.X2 < 0) return; // already so
      if (a.X2 >= 0)
      {
        var slot = m.inventory.Find(s => s != null && s.itemRef != null && s.amountInStack > 0 && s.itemRef.linkedCosmetic != null
          && s.itemRef.linkedCosmetic.cosmeticType == Manager.CosmeticType.Hat && s.itemRef.linkedCosmetic.idNum == a.X2);
        if (slot == null) return; // not in storage, or someone else just put it on
        hat = slot.itemRef.linkedCosmetic;
        slot.amountInStack--;
        m.UpdateItemDisplayInInventory(slot);
      }
      if (old != null)
      {
        var item = m.inventory.Find(s => s != null && s.itemRef != null && s.itemRef.linkedCosmetic == old)?.itemRef;
        if (item == null) item = m.availableItemsForShop.Find(i => i != null && i.linkedCosmetic == old);
        if (item == null) item = old.linkedItem; // a mod's hat isn't in the shop
        if (item != null) m.AddItems(new List<LittleGuy.ItemHeld> { new LittleGuy.ItemHeld { item = item } });
      }
      g.CosmeticHat = hat;
      RedrawWardrobe(m);
    }

    // ================================ client ================================

    [HarmonyPatch]
    private static class Hooks
    {
      private static bool Copy => FarmTransfer.PlayingCopy;

      [HarmonyPostfix, HarmonyPatch(typeof(LittleGuy), nameof(LittleGuy.SetFocus))]
      private static void SetFocus(LittleGuy __instance, string buttonType)
      {
        if (!Copy || string.IsNullOrEmpty(buttonType)) return;
        char job = char.ToUpperInvariant(buttonType[0]); // carry, harvest, plant, water, fishing
        int index = Manager.instance.littleGuys.IndexOf(__instance);
        if (index >= 0 && Jobs.IndexOf(job) >= 0)
          ActionSync.Queue(new PlayerAction { Kind = ActionKind.GuyJob, X = index, Item = job.ToString(), Flag = Has(__instance, job) });
      }

      [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.LGH_FocusCarry))]
      private static void AllCarry(Manager __instance, bool ___lgh_focusCarry) => All(__instance, 'C', ___lgh_focusCarry);

      [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.LGH_FocusHarvest))]
      private static void AllHarvest(Manager __instance, bool ___lgh_focusHarvest) => All(__instance, 'H', ___lgh_focusHarvest);

      [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.LGH_FocusPlant))]
      private static void AllPlant(Manager __instance, bool ___lgh_focusPlant) => All(__instance, 'P', ___lgh_focusPlant);

      [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.LGH_FocusWater))]
      private static void AllWater(Manager __instance, bool ___lgh_focusWater) => All(__instance, 'W', ___lgh_focusWater);

      [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.LGH_EnableFishing))]
      private static void AllFish(Manager __instance, bool ___lgh_enableFishing) => All(__instance, 'F', ___lgh_enableFishing);

      private static void All(Manager m, char job, bool on)
      {
        if (Copy) ActionSync.Queue(new PlayerAction { Kind = ActionKind.GuyJob, X = -1, X2 = (int)m.lgh_currentSortGuyType, Item = job.ToString(), Flag = on });
      }

      /// <summary>The name box's every change; other players' names come in without notifying, so they don't echo back.</summary>
      [HarmonyPostfix, HarmonyPatch(typeof(LittleGuy), nameof(LittleGuy.SetName))]
      private static void SetName(LittleGuy __instance)
      {
        if (!Copy) return;
        int index = Manager.instance.littleGuys.IndexOf(__instance);
        if (index >= 0) ActionSync.Queue(new PlayerAction { Kind = ActionKind.GuyName, X = index, Item = Protocol.CleanGuyName(__instance.playerSetName) });
      }

      [HarmonyPrefix, HarmonyPatch(typeof(Manager), nameof(Manager.LittleGuy_EquipCosmetic))]
      private static bool Equip(Manager __instance, Manager.CosmeticTile tile, LittleGuy guy, Manager.InventoryItem item)
      {
        if (!Copy) return true;
        int index = guy != null ? __instance.littleGuys.IndexOf(guy) : -1;
        if (index < 0) return false;
        CosmeticData want = tile != null && item != null && tile.unlockDataLink != null ? tile.unlockDataLink.dataRef : null;
        if (want != null && want == guy.CosmeticHat) want = null; // a press on the hat it wears takes it off
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.GuyHat, X = index, X2 = want != null ? want.idNum : -1 });
        return false;
      }
    }
  }
}
