using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 4: a joiner's building menus. The six production buildings (keg, pot, oven, windmill,
  /// fermentation rock, useful barrel) share one menu: recipe, amount, infinite, start/stop. On the copy
  /// the menu runs as normal (so it answers at once); any of its buttons marks the building, and at the
  /// end of the frame the building's resulting menu state goes to the host as one BuildingMenu action.
  /// The host applies it with the same methods the buttons call. Sending the state, not the clicks, covers
  /// the game's "select all of type" (its buttons set the other buildings' fields directly) and nested calls.
  /// The auto seeder's pause button and seed go the same way (its tiles: SeederSync).
  /// </summary>
  internal static class BuildingMenus
  {
    private static readonly string[] Producers = { "JuiceBarrel", "CookingPot", "Oven", "Windmill", "FermentationRock", "UsefulBarrel" };
    private static readonly string[] Buttons = { "SwapRecipe", "SelectRecipe", "changeProduceAmount", "ProduceInfinitely", "StartProductionOfItemViaButton", "SetSliderDetails" };
    private const int MaxCount = 10000; // the useful barrel's slider goes past the others' 99

    private sealed class Menu
    {
      public Type Type;
      public FieldInfo Recipe, Count, Infinite, Producing, Receiving, Recipes;
      public MethodInfo CheckRecipes, Select, ChangeAmount, StartStop;
    }

    private static readonly Dictionary<string, Menu> Menus = new Dictionary<string, Menu>();
    private static readonly HashSet<MonoBehaviour> Dirty = new HashSet<MonoBehaviour>();

    static BuildingMenus()
    {
      foreach (string name in Producers)
      {
        Type t = AccessTools.TypeByName(name);
        if (t == null) continue;
        Menus[name] = new Menu
        {
          Type = t,
          Recipe = AccessTools.Field(t, "currentlySelectedRecipe"),
          Count = AccessTools.Field(t, "playerSetItemProductionCount"),
          Infinite = AccessTools.Field(t, "produceInfinite"),
          Producing = AccessTools.Field(t, "producing"),
          Receiving = AccessTools.Field(t, "recievingInfoFromBuilding"),
          Recipes = AccessTools.Field(t, "availableRecipes"), // static
          CheckRecipes = AccessTools.Method(t, "CheckRecipes"),
          Select = AccessTools.Method(t, "SelectRecipe", new[] { typeof(int) }),
          ChangeAmount = AccessTools.Method(t, "changeProduceAmount", new[] { typeof(int) }),
          StartStop = AccessTools.Method(t, "StartProductionOfItemViaButton"),
        };
      }
    }

    internal static IEnumerable<MethodBase> HookedMethods()
    {
      foreach (string name in Producers)
      {
        Type t = AccessTools.TypeByName(name);
        if (t == null) continue;
        foreach (string button in Buttons)
        {
          MethodInfo mi = AccessTools.DeclaredMethod(t, button);
          if (mi != null) yield return mi;
        }
      }
      yield return AccessTools.Method(typeof(AutoSeeder), nameof(AutoSeeder.PauseAutoSeeder));
      foreach (var mi in SpecialBuildings.MenuButtons()) if (mi != null) yield return mi;
    }

    // ================================ client ================================

    public static void MarkDirty(MonoBehaviour building) => Dirty.Add(building);

    /// <summary>Every frame, before ActionSync.Flush: one action per building whose menu was used.</summary>
    public static void QueueDirty()
    {
      if (Dirty.Count == 0) return;
      foreach (MonoBehaviour b in Dirty)
      {
        if (b == null) continue;
        Vector3 p = b.transform.position;
        var a = new PlayerAction { Kind = ActionKind.BuildingMenu, X = Mathf.FloorToInt(p.x), Y = Mathf.FloorToInt(p.y), Item = b.GetType().Name };
        if (b is AutoSeeder seeder) { a.Flag = seeder.paused; a.Recipe = seeder.seedToPlant != null ? seeder.seedToPlant.Id : ""; }
        else if (SpecialBuildings.Describe(b, ref a)) { }
        else if (Menus.TryGetValue(a.Item, out Menu menu))
        {
          using (TinyLib.Content.MachineRecipeScope(b)) // a custom machine's own recipe list
          {
            var recipes = menu.Recipes?.GetValue(null) as IList;
            int i = (int)menu.Recipe.GetValue(b);
            a.Recipe = recipes != null && i >= 0 && i < recipes.Count ? RecipeId(recipes[i]) : "";
          }
          a.Y2 = (int)menu.Count.GetValue(b) * 2 + ((bool)menu.Infinite.GetValue(b) ? 1 : 0);
          a.Flag = (bool)menu.Producing.GetValue(b);
        }
        else continue;
        if (!TileOf(Manager.instance, b, a.X, a.Y, out a.X, out a.Y)) continue;
        ActionSync.Queue(a);
      }
      Dirty.Clear();
    }

    public static void Reset() => Dirty.Clear();

    /// <summary>
    /// What names an entry of a building's availableRecipes on both sides (their order differs between games):
    /// its output item, one recipe per item and building; for the useful barrel, whose output is always vinegar, the item that goes in.
    /// </summary>
    private static string RecipeId(object entry)
    {
      Item item = entry is StoredRecipe r ? r.itemHoldingRecipe : entry as Item;
      return item != null ? item.Id ?? "" : "";
    }

    /// <summary>The tile whose building is <paramref name="b"/> (its position's tile, or searched for if the sprite sits off it).</summary>
    internal static bool TileOf(Manager m, MonoBehaviour b, int x, int y, out int tx, out int ty)
    {
      tx = x; ty = y;
      if (m == null) return false;
      var t = m.GetFarmTileAt(x, y);
      if (t != null && t.buildRef == b.transform) return true;
      foreach (var tile in m.tileData)
        if (tile != null && tile.buildRef == b.transform) { tx = tile.tilePos.x; ty = tile.tilePos.y; return true; }
      return false;
    }

    // ================================ host ================================

    /// <summary>Puts the building's menu in the joiner's state, through the buttons' own methods.</summary>
    public static void Apply(Manager.FarmTileData tile, PlayerAction a)
    {
      Transform building = tile.buildRef;
      if (building == null) return;
      if (a.Item == nameof(AutoSeeder))
      {
        var seeder = building.GetComponent<AutoSeeder>();
        if (seeder != null) SeederSync.ApplyMenu(seeder, a);
        return;
      }
      if (SpecialBuildings.Apply(building, a)) return;
      if (!Menus.TryGetValue(a.Item, out Menu menu)) return;
      var b = building.GetComponent(menu.Type) as MonoBehaviour;
      if (b == null) return;

      int recipe = -1; // stays -1 for one this game doesn't have: the selection is left alone
      using (TinyLib.Content.MachineRecipeScope(b)) // a custom machine's own recipe list
      {
        menu.CheckRecipes?.Invoke(b, null); // the game adds newly discovered recipes only when this building's menu is used
        var recipes = menu.Recipes?.GetValue(null) as IList;
        if (recipes != null && !string.IsNullOrEmpty(a.Recipe))
          for (int i = 0; i < recipes.Count && recipe < 0; i++)
            if (RecipeId(recipes[i]) == a.Recipe) recipe = i;
        if (recipe >= 0 && (int)menu.Recipe.GetValue(b) != recipe) menu.Select.Invoke(b, new object[] { recipe });
      }

      int count = Mathf.Clamp(a.Y2 >> 1, 1, MaxCount);
      menu.Infinite.SetValue(b, (a.Y2 & 1) != 0);
      if ((int)menu.Count.GetValue(b) != count)
      {
        menu.Count.SetValue(b, count);
        if (count <= 99) menu.ChangeAmount.Invoke(b, new object[] { 0 }); // refreshes the amount text (it wraps above 99)
      }

      if ((bool)menu.Producing.GetValue(b) != a.Flag && (recipe >= 0 || !a.Flag)) // never start another recipe than the one asked for
      {
        // "Receiving" is how the game updates the other buildings of a group: no menu opens on the host.
        menu.Receiving.SetValue(b, true);
        try { menu.StartStop.Invoke(b, null); }
        finally { menu.Receiving.SetValue(b, false); }
      }
    }
  }

  /// <summary>
  /// The beehive's two paid buttons, add a frame and level up. They spend the shared gold, so only the host
  /// runs them; the new level and frame count come back with the building contents (BuildingFields).
  /// Each action names the count or level the joiner saw, so a double click before the update arrives buys once.
  /// </summary>
  [HarmonyPatch(typeof(Beehive))]
  internal static class BeehiveButtons
  {
    private static readonly AccessTools.FieldRef<Beehive, int> FrameCost = AccessTools.FieldRefAccess<Beehive, int>("frameAddCost");
    private static readonly AccessTools.FieldRef<Beehive, int> LevelCost = AccessTools.FieldRefAccess<Beehive, int>("levelUpCost");
    private static readonly Action<Beehive, bool> CheckLevelDetails =
      AccessTools.MethodDelegate<Action<Beehive, bool>>(AccessTools.Method(typeof(Beehive), "CheckLevelDetails"));
    public const int AddFrame = 0, LevelUp = 1;

    /// <summary>What the game's buttons would do now: the frame button shows until the level's frames are all active.</summary>
    private static bool CanAddFrame(Beehive hive) =>
      hive.Lvl >= 0 && hive.Lvl < hive.honeyFrames.Count && (hive.Lvl == 0 || hive.honeyFramesActive < hive.honeyFrames[hive.Lvl].frames.Count);

    /// <summary>LevelUP's own condition for actually levelling (below the top level, the unlocking building bought in the shop).</summary>
    private static bool CanLevelUp(Manager m, Beehive hive)
    {
      int lvl = hive.Lvl;
      return lvl < 2 && hive.unlocksRequired != null && hive.unlocksRequired.Count > lvl && hive.unlocksRequired[lvl] != null
        && m.availableBuildingsForShop.Contains(hive.unlocksRequired[lvl]);
    }

    [HarmonyPrefix, HarmonyPatch(nameof(Beehive.AddFrame))]
    private static bool AddFramePrefix(Beehive __instance) => Catch(__instance, AddFrame);

    [HarmonyPrefix, HarmonyPatch(nameof(Beehive.LevelUP))]
    private static bool LevelUpPrefix(Beehive __instance) => Catch(__instance, LevelUp);

    /// <summary>On a copy, a press the host would pay for goes to the host; one it would refuse runs here (its popup, or LevelUP hiding the slide-out).</summary>
    private static bool Catch(Beehive hive, int button)
    {
      var m = Manager.instance;
      if (!FarmTransfer.PlayingCopy || m == null) return true;
      bool paid = button == AddFrame ? CanAddFrame(hive) && m.GoldCurrency >= FrameCost(hive) : CanLevelUp(m, hive) && m.GoldCurrency >= LevelCost(hive);
      if (!paid) return true;
      Vector3 p = hive.transform.position;
      if (BuildingMenus.TileOf(m, hive, Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.y), out int x, out int y))
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.HiveUpgrade, X = x, Y = y, X2 = button, Y2 = button == AddFrame ? hive.honeyFramesActive : hive.Lvl });
      return false;
    }

    /// <summary>Host: the press, if the hive is still as the joiner saw it and the gold is there (so no popup opens on the host).</summary>
    public static void Apply(Manager m, Manager.FarmTileData tile, PlayerAction a)
    {
      var hive = tile.buildRef != null ? tile.buildRef.GetComponent<Beehive>() : null;
      if (hive == null) return;
      if (a.X2 == AddFrame && hive.honeyFramesActive == a.Y2 && CanAddFrame(hive) && m.GoldCurrency >= FrameCost(hive)) hive.AddFrame();
      else if (a.X2 == LevelUp && hive.Lvl == a.Y2 && CanLevelUp(m, hive) && m.GoldCurrency >= LevelCost(hive)) hive.LevelUP();
    }

    /// <summary>Client: the host's level or frame count was just written in; redraw the hive as LevelUP/AddFrame do.</summary>
    public static void Redraw(Beehive hive, int lvlBefore, int framesBefore)
    {
      if (hive.Lvl == lvlBefore && hive.honeyFramesActive == framesBefore) return;
      if (hive.Lvl < 0 || hive.Lvl >= hive.honeyFrames.Count) return; // CheckHiveStuff indexes by level
      CheckLevelDetails(hive, hive.Lvl > lvlBefore);
    }
  }

  /// <summary>
  /// The workers' task priority (the drag list in the worker menu; Manager.Checks tries tasks in its order).
  /// The host's order goes out with the world state; a joiner's drag goes to the host as a TaskOrder action.
  /// Neither side reorders the list while its own player is dragging in it: that waits for the drop.
  /// </summary>
  internal static class TaskOrderSync
  {
    private static List<int> _pending; // an order to put in once nobody here is dragging
    private static List<int> _known;   // client: the host's order as last heard (or sent)

    public static void Reset() { _pending = null; _known = null; }

    private static TaskDragListHolder Holder(Manager m) => m != null && m.taskListHolder != null && m.taskListHolder.idList != null ? m.taskListHolder : null;

    /// <summary>Client: the host's order arrived.</summary>
    public static void FromHost(Manager m, List<int> order)
    {
      var h = Holder(m);
      if (h == null || !SameIds(order, h.idList)) return; // not this game's list: leave ours
      _known = new List<int>(order);
      _pending = new List<int>(order);
      TryApply(h);
    }

    /// <summary>Host: a joiner's order ("3,0,1,…"), if it is a reordering of ours.</summary>
    public static void FromJoiner(Manager m, string text)
    {
      var h = Holder(m);
      if (h == null || string.IsNullOrEmpty(text)) return;
      var order = new List<int>();
      foreach (string part in text.Split(','))
      {
        if (!int.TryParse(part, out int id) || order.Count >= WorldUpdate.MaxTaskOrder) return;
        order.Add(id);
      }
      if (!SameIds(order, h.idList)) return;
      _pending = order;
      TryApply(h);
    }

    /// <summary>Every frame, host and client: a waiting order goes in after a drag; on a client, its own finished drag goes to the host.</summary>
    public static void Tick(Manager m, bool client)
    {
      var h = Holder(m);
      if (h == null) return;
      if (_pending != null) TryApply(h);
      if (!client || _pending != null || _known == null || h.holdingAnItem || h.idList.SequenceEqual(_known)) return;
      _known = new List<int>(h.idList);
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.TaskOrder, Item = string.Join(",", h.idList) });
    }

    private static void TryApply(TaskDragListHolder h)
    {
      if (h.holdingAnItem) return;
      if (SameIds(_pending, h.idList) && !_pending.SequenceEqual(h.idList)) h.SetStartTaskList(new List<int>(_pending));
      _pending = null;
    }

    /// <summary>The same ids in any order (what SetStartTaskList needs: it gives up half-way on an id it can't find).</summary>
    internal static bool SameIds(List<int> a, List<int> b) =>
      a != null && b != null && a.Count == b.Count && a.OrderBy(i => i).SequenceEqual(b.OrderBy(i => i));
  }

  /// <summary>On a copy: any building menu button marks its building for BuildingMenus.QueueDirty.</summary>
  [HarmonyPatch]
  internal static class BuildingMenuHooks
  {
    private static IEnumerable<MethodBase> TargetMethods() => BuildingMenus.HookedMethods();

    private static readonly AccessTools.FieldRef<Manager, MonoBehaviour> OpenBuilding = AccessTools.FieldRefAccess<Manager, MonoBehaviour>("productionBuildingOpen");

    private static void Postfix(MonoBehaviour __instance)
    {
      // The game calls these itself too (a building's Start, loading a save): only a press counts, with the
      // mouse or while this building's menu is open (keyboard and controller go through the open menu).
      if (!FarmTransfer.PlayingCopy || BuildingFields.Refreshing) return;
      var m = Manager.instance;
      bool menuOpen = m != null && m.productionBuildingMenuOpen && OpenBuilding(m) == __instance;
      if (menuOpen || Input.GetMouseButton(0) || Input.GetMouseButtonUp(0)) BuildingMenus.MarkDirty(__instance);
    }
  }
}
