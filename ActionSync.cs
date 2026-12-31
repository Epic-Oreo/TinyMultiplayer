using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using TinyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 4: a joiner plants, area-plants, marks for harvest, sickle-harvests (slice a), places buildings,
  /// floors and soil, demolishes and buys land (slice b), buys and sells in the shop (slice c). On the copy
  /// the game's own input runs (drag rectangle, confirm popup, sickle hold bar), but the methods that
  /// would change the farm are caught (ActionHooks) and sent to the host instead. The host does them on
  /// the real farm with the game's own code, paid from the shared gold and inventory, and the result
  /// comes back to everyone through WorldSync. Actions only exist on clicks and drags: nothing per frame.
  /// </summary>
  internal static class ActionSync
  {
    private static readonly List<PlayerAction> Pending = new List<PlayerAction>();
    private static readonly ActionRateLimit Limit = new ActionRateLimit(30, 60);
    private static readonly HashSet<string> Warned = new HashSet<string>();

    // The game's state these actions read, cached once (reflection per call would cost on every click).
    internal static readonly AccessTools.FieldRef<Manager, Vector3Int> ApStart = AccessTools.FieldRefAccess<Manager, Vector3Int>("ap_startPos");
    internal static readonly AccessTools.FieldRef<Manager, Vector3Int> ApEnd = AccessTools.FieldRefAccess<Manager, Vector3Int>("ap_endPos");
    internal static readonly AccessTools.FieldRef<Manager, Vector3Int> LastChecked = AccessTools.FieldRefAccess<Manager, Vector3Int>("lastCheckedPos");
    private static readonly Func<Manager, Manager.FarmTileData, Manager.InventoryItem, bool> IsPlantable =
      AccessTools.MethodDelegate<Func<Manager, Manager.FarmTileData, Manager.InventoryItem, bool>>(AccessTools.Method(typeof(Manager), "IsPlantable"));
    private static readonly Action<Manager> MarkPlantsForHarvest =
      AccessTools.MethodDelegate<Action<Manager>>(AccessTools.Method(typeof(Manager), "AP_MarkPlantsForHarvest"));
    private static readonly Func<Manager, Manager.FarmTileData, BuildingData, bool> CanPlaceBuilding =
      AccessTools.MethodDelegate<Func<Manager, Manager.FarmTileData, BuildingData, bool>>(AccessTools.Method(typeof(Manager), "CanPlaceBuilding"));

    // ================================ client ================================

    public static void Queue(PlayerAction action) => Pending.Add(action);

    /// <summary>Every frame: one message for the frame's actions (a drag can plant several tiles a frame).</summary>
    public static void Flush(Session session)
    {
      BuildingMenus.QueueDirty();
      SeederSync.ClientTick(Manager.instance);
      if (Pending.Count == 0) return;
      for (int i = 0; i < Pending.Count; i += ActionCodec.MaxPerMessage)
        session.SendAction(ActionCodec.Encode(Pending.GetRange(i, Math.Min(ActionCodec.MaxPerMessage, Pending.Count - i))));
      Pending.Clear();
    }

    public static void Reset()
    {
      Pending.Clear();
      Warned.Clear();
      BuildingMenus.Reset();
    }

    // ================================ host ================================

    public static void Execute(byte player, byte[] data)
    {
      var m = Manager.instance;
      if (m == null || !FarmTransfer.InFarm || FarmTransfer.PlayingCopy) return;
      List<PlayerAction> actions;
      try { actions = ActionCodec.Decode(data); }
      catch (Exception e) { WarnOnce("decode", $"Ignored broken actions from player {player}: {e.Message}"); return; }

      double now = Time.unscaledTime;
      foreach (var a in actions)
      {
        if (!Limit.Allow(player, now)) { WarnOnce("rate" + player, $"Player {player} is acting faster than allowed; extra actions are dropped."); continue; }
        ActingFor = player;
        try { Run(m, a, player); }
        catch (Exception e)
        {
          Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
          WarnOnce("run" + a.Kind + inner.GetType().Name, $"A joiner's {a.Kind} failed on the host: {Commands.Describe(inner)}");
        }
        finally { ActingFor = 0; }
      }
    }

    /// <summary>The player whose action the host is running (0: none, the host's own play). Player ids start at 1.</summary>
    internal static byte ActingFor;

    private static void Run(Manager m, PlayerAction a, byte player)
    {
      switch (a.Kind)
      {
        case ActionKind.Plant: Plant(m, a); break;
        case ActionKind.AreaPlant: WithArea(m, a, () => m.AP_ConfirmPlant(), a.Item, a.Flag); break;
        case ActionKind.Mark: WithArea(m, a, () => MarkPlantsForHarvest(m), null, false); break;
        case ActionKind.Place: Place(m, a); break;
        case ActionKind.Demolish: Demolish(m, a); break;
        case ActionKind.BuyLand: BuyLand(m, a); break;
        case ActionKind.Buy: Buy(m, a); break;
        case ActionKind.Sell: Sell(m, a); break;
        case ActionKind.DropGuy: DropGuy(m, a); break;
        case ActionKind.BuildingMenu:
          var bt = OwnedTile(m, a.X, a.Y);
          if (bt != null) BuildingMenus.Apply(bt, a);
          break;
        case ActionKind.TaskOrder: TaskOrderSync.FromJoiner(m, a.Item); break;
        case ActionKind.HiveUpgrade:
          var ht = OwnedTile(m, a.X, a.Y);
          if (ht != null) BeehiveButtons.Apply(m, ht, a);
          break;
        case ActionKind.FishCatch: FishingSync.Catch(m, player, a); break;
        case ActionKind.CreatureFound: WorldSync.AddCreatures(new[] { a.X }); break; // silently: the catch popup played on the joiner's screen
        case ActionKind.FishSell: FishingSync.Sell(m, a); break;
        case ActionKind.FishUpgrade: FishingSync.Upgrade(m, a); break;
        case ActionKind.BuyAnimal: AnimalSync.Buy(m, a); break;
        case ActionKind.DropAnimal: AnimalSync.Drop(m, a); break;
        case ActionKind.AnimalHome:
          var home = OwnedTile(m, a.X, a.Y);
          if (home != null) AnimalSync.House(m, home, a);
          break;
        case ActionKind.RenameAnimal: AnimalSync.Rename(m, a); break;
        case ActionKind.PlaceEgg: AnimalSync.PlaceEgg(m, a); break;
        case ActionKind.SeederTile:
        case ActionKind.SeederUpgrade:
        case ActionKind.SeederPaste:
          var st = OwnedTile(m, a.X, a.Y);
          if (st != null) SeederSync.Apply(m, st, a);
          break;
        case ActionKind.GuyJob: WorkerMenu.SetJob(m, a); break;
        case ActionKind.GuyName: WorkerMenu.Rename(m, a); break;
        case ActionKind.GuyHat: WorkerMenu.SetHat(m, a); break;
        case ActionKind.GuyRetire: WorkerMenu.Retire(m, a); break;
        case ActionKind.GuyLevel: WorkerMenu.SpendLevels(m, a); break;
        case ActionKind.GuyAutoLevel: WorkerMenu.SetAutoLevel(m, a); break;
        case ActionKind.Harvest:
          var t = OwnedTile(m, a.X, a.Y);
          if (t == null || !t.isPlanted || t.objectRef == null) return;
          if (a.Flag) t.isMarkedForHarvest = true; // as the sickle does for a plant it can't normally harvest
          m.HarvestPlant(t.tilePos, null, t);
          break;
      }
    }

    /// <summary>The seed branch of Manager.PlacePlantOrBuilding, for the joiner's tile and seed.</summary>
    private static void Plant(Manager m, PlayerAction a)
    {
      var t = OwnedTile(m, a.X, a.Y);
      var seed = InventorySlot(m, a.Item);
      if (t == null || seed == null || seed.itemRef.linkedPlant == null || seed.itemRef.linkedPlant.Length == 0) return;
      bool buy = seed.amountInStack <= 0 && m.GoldCurrency >= seed.itemRef.cost;
      if (seed.amountInStack <= 0 && !buy) return;
      if (!IsPlantable(m, t, seed)) return;
      PlantData plant = seed.itemRef.linkedPlant[UnityEngine.Random.Range(0, seed.itemRef.linkedPlant.Length)];
      m.CreateSeedObject(ref t, plant, new Vector3(t.tilePos.x + 0.5f, t.tilePos.y + 0.5f, 0f), isPlant: true, Time.deltaTime);
      if (buy) m.GoldCurrency -= seed.itemRef.cost;
      else seed.amountInStack--;
      m.UpdateItemDisplayInInventory(seed);
    }

    /// <summary>The building branch of Manager.PlacePlantOrBuilding (reached only when CheckTile found the tile placable).</summary>
    private static void Place(Manager m, PlayerAction a)
    {
      var t = OwnedTile(m, a.X, a.Y);
      BuildingData build = WorldSync.BuildingByName(a.Item);
      if (t == null || build == null) return;
      if (!(build.notPurchasable || build.specialBuildingType == SpecialBuildingType.TreeTap || t.objectRef == null)) return;
      if (m.GoldCurrency < build.cost || !CanPlaceBuilding(m, t, build)) return;
      // Buildings placed from an inventory item: FullBuildingPlacement clears the host's own selected
      // building (buildingToPlace) when the item is missing, so make sure it's there first.
      if (build.notPurchasable || build.specialBuildingType != SpecialBuildingType.None)
      {
        bool inStock = false;
        foreach (var slot in m.inventory)
          if (slot != null && slot.itemRef != null && slot.itemRef.forBuilding && slot.itemRef.linkedBuilding == build && slot.amountInStack > 0) { inStock = true; break; }
        if (!inStock && build.notPurchasable) return;
      }
      m.FullBuildingPlacement(t, build, placeable: true, mouseDown: true, mouseHeld: true); // objects go on mouseDown, tiles on mouseHeld
    }

    /// <summary>What Manager.DestroyBuildingInDestructionList does for one layer, with the game's refusals; the refund goes to the shared gold.</summary>
    private static void Demolish(Manager m, PlayerAction a)
    {
      var t = OwnedTile(m, a.X, a.Y);
      if (t == null) return;
      switch ((Manager.LayerToDestroy)a.X2)
      {
        case Manager.LayerToDestroy.farm:
          if (t.cropData == null && t.farmData != null && t.farmData.data != null) WorldSync.RemoveFarm(m, t, scan: true); // not under a plant
          break;
        case Manager.LayerToDestroy.floor:
          if (t.floorData != null && t.floorData.data != null) WorldSync.RemoveFloor(m, t, scan: true);
          break;
        case Manager.LayerToDestroy.building:
          if (t.buildingData == null || t.buildingData.data == null) return;
          if (t.buildRef != null && t.buildingData.data.buildingName == "Storage" && m.markets.Count <= 1) return; // the last market stays
          WorldSync.RemoveBuilding(m, t, scan: true);
          break;
      }
    }

    /// <summary>Manager.PurchaseLand for the joiner's tile (it reads the host's hovered tile and sidebar, so it can't be called).</summary>
    private static void BuyLand(Manager m, PlayerAction a)
    {
      var t = m.GetFarmTileAt(a.X, a.Y);
      if (t == null || !t.locked || !t.purchasable) return;
      int cost = m.GetLandPurchasePrice();
      if (m.GoldCurrency < cost) return;
      WorldSync.DirtyFarmBounds.SetValue(m, true);
      WorldSync.ChangedFarm.SetValue(m, true);
      m.purchasedTileAmount++;
      m.GoldCurrency -= cost;
      if (t.objectRef != null && t.objectRef.TryGetComponent<PlantDataHolder>(out var plant))
        m.HarvestPlant(t.tilePos, null, plant.dataRef, wasPurchasedTile: true); // the forest plant's drops, as when the host buys
      t.locked = false;
      t.purchasable = false;
      var pos3 = (Vector3Int)t.tilePos;
      m.farmTilemap.SetTile(pos3, m.farm_Empty);
      m.flooringTilemap.SetTile(pos3, null);
      m.CheckRiverObjectsInTile(t.tilePos);
      Journal.UpAchievementStat(AchievementStat.tilesExpanded, 1);
      m.CalculateFarmArea();
      m.CheckForOldForestEnoughCleared();
      WorldSync.CheckTile.Invoke(m, null);
      WorldSync.CheckPurchasableLand.Invoke(m, null);
    }

    internal static readonly AccessTools.FieldRef<Manager, LittleGuy> HeldGuy = AccessTools.FieldRefAccess<Manager, LittleGuy>("currentGuy");
    private static readonly FieldInfo GuyPath = AccessTools.Field(typeof(LittleGuy), "path"); // an A* Path: set by reflection, no pathfinding reference needed
    private static readonly AccessTools.FieldRef<LittleGuy, Rigidbody2D> GuyBody = AccessTools.FieldRefAccess<LittleGuy, Rigidbody2D>("rb2D");

    /// <summary>A joiner put a worker down: it's now there, and starts pathing from there (what Manager.DropGuy does).</summary>
    private static void DropGuy(Manager m, PlayerAction a)
    {
      if (a.X < 0 || a.X >= m.littleGuys.Count) return;
      LittleGuy guy = m.littleGuys[a.X];
      if (guy == null || guy.currentlyHeld || HeldGuy(m) == guy) return; // the host is holding it itself
      var to = new Vector2(a.X2 / 100f, a.Y2 / 100f);
      if (OwnedTile(m, Mathf.FloorToInt(to.x), Mathf.FloorToInt(to.y)) == null) return; // on the farm only
      Rigidbody2D body = GuyBody(guy);
      if (body != null) body.position = to;
      Vector3 p = guy.transform.position;
      guy.transform.position = new Vector3(to.x, to.y, p.z);
      GuyPath.SetValue(guy, null); // the old path goes, as in DropGuy, until the new one comes back
      guy.StartPathExternal();
    }

    private const int MaxTradeAmount = 10000;

    /// <summary>
    /// The gold and items part of Manager.PurchaseItem (all it can afford if not the whole amount);
    /// its UI part (selecting a bought seed, the shop highlight) is the buyer's own. Only what the
    /// host's shop offers can be bought.
    /// </summary>
    private static void Buy(Manager m, PlayerAction a)
    {
      int amount = Mathf.Clamp(a.X, 1, MaxTradeAmount);
      Item item = null;
      foreach (var s in m.shopItems)
        if (s != null && s.itemRef != null && s.itemRef.Id == a.Item) { item = s.itemRef; break; }
      if (item == null || item.cost <= 0) return;
      int affordable = Mathf.Min(amount, m.GoldCurrency / item.cost);
      if (affordable < 1) return;
      m.GoldCurrency -= affordable * item.cost;
      m.AddItems(new List<LittleGuy.ItemHeld> { new LittleGuy.ItemHeld { item = item } }, affordable > 1, affordable);
    }

    /// <summary>Manager.SellItem with the seller's amount (the whole stack if there's less).</summary>
    private static void Sell(Manager m, PlayerAction a)
    {
      var slot = InventorySlot(m, a.Item);
      if (slot == null || slot.amountInStack <= 0) return;
      int sold = Mathf.Min(Mathf.Clamp(a.X, 1, MaxTradeAmount), slot.amountInStack);
      int value = slot.itemRef.setValueViaItem ? slot.itemRef.itemSetValue : slot.itemRef.value;
      m.GoldCurrency += sold * value;
      slot.amountInStack -= sold;
      Journal.UpAchievementStat(AchievementStat.itemsSold, sold);
      Journal.UpAchievementStat(AchievementStat.moneyMade, sold * value);
      m.UpdateItemDisplayInInventory(slot);
    }

    /// <summary>
    /// Runs one of the game's area methods (which read the drag rectangle and seed from Manager fields)
    /// with the joiner's rectangle and seed, then puts the host's own drag and seed back.
    /// </summary>
    private static void WithArea(Manager m, PlayerAction a, Action run, string seedId, bool buySeeds)
    {
      Manager.InventoryItem seed = null;
      if (seedId != null && (seed = InventorySlot(m, seedId)) == null) return;
      if (OwnedTile(m, a.X, a.Y) == null && OwnedTile(m, a.X2, a.Y2) == null) return;

      Vector3Int start = ApStart(m), end = ApEnd(m);
      bool waiting = m.ap_waitingForConfirm, dragging = m.ap_startedDrag, buy = m.ap_buySeeds;
      var hostSeed = m.plantToPlant;
      try
      {
        ApStart(m) = new Vector3Int(a.X, a.Y, 0);
        ApEnd(m) = new Vector3Int(a.X2, a.Y2, 0);
        if (seed != null) { m.plantToPlant = seed; m.ap_buySeeds = buySeeds; }
        run();
      }
      finally
      {
        ApStart(m) = start;
        ApEnd(m) = end;
        m.ap_waitingForConfirm = waiting;
        m.ap_startedDrag = dragging;
        m.ap_buySeeds = buy;
        m.plantToPlant = hostSeed;
      }
    }

    /// <summary>A farm tile that exists and is bought: joiners can't act on the forest or outside the map.</summary>
    private static Manager.FarmTileData OwnedTile(Manager m, int x, int y)
    {
      var t = m.GetFarmTileAt(x, y);
      return t != null && !t.locked ? t : null;
    }

    private static Manager.InventoryItem InventorySlot(Manager m, string itemId)
    {
      foreach (var slot in m.inventory)
        if (slot != null && slot.itemRef != null && slot.itemRef.Id == itemId) return slot;
      return null;
    }

    private static void WarnOnce(string key, string message)
    {
      if (Warned.Add(key)) MelonLogger.Warning(message);
    }
  }

  /// <summary>On a copy: the farm-changing methods the joiner's input reaches become actions for the host.</summary>
  [HarmonyPatch]
  internal static class ActionHooks
  {
    private static bool Catch => FarmTransfer.PlayingCopy; // the host never plays a copy, so its own calls pass

    /// <summary>Click or drag with a seed selected: one Plant per new tile (the game's own lastCheckedPos rule). Building placement: not yet.</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "PlacePlantOrBuilding")]
    private static bool PlacePlantOrBuilding(Manager __instance, Vector3Int cellPos, bool mouseDown, bool mouseHeld)
    {
      if (!Catch) return true;
      var m = __instance;
      if (m.buildingToPlace != null)
      {
        // Objects go down on a click, tiles (soil, floors) as the mouse drags, as FullBuildingPlacement does.
        bool go = m.buildingToPlace.isObject ? mouseDown : (mouseDown | mouseHeld);
        if (go && ActionSync.LastChecked(m) != cellPos)
        {
          ActionSync.LastChecked(m) = cellPos;
          ActionSync.Queue(new PlayerAction { Kind = ActionKind.Place, X = cellPos.x, Y = cellPos.y, Item = m.buildingToPlace.name });
        }
        return false;
      }
      if (m.areaPlant || m.plantToPlant == null || m.plantToPlant.itemRef == null || !(mouseDown | mouseHeld) || ActionSync.LastChecked(m) == cellPos) return false;
      ActionSync.LastChecked(m) = cellPos;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.Plant, X = cellPos.x, Y = cellPos.y, Item = m.plantToPlant.itemRef.Id });
      return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Manager), nameof(Manager.AP_ConfirmPlant))]
    private static bool ConfirmPlant(Manager __instance)
    {
      if (!Catch) return true;
      var m = __instance;
      m.ap_waitingForConfirm = false;
      if (m.plantToPlant == null || m.plantToPlant.itemRef == null) return false;
      Vector3Int s = ActionSync.ApStart(m), e = ActionSync.ApEnd(m);
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.AreaPlant, X = s.x, Y = s.y, X2 = e.x, Y2 = e.y, Item = m.plantToPlant.itemRef.Id, Flag = m.ap_buySeeds });
      return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "AP_MarkPlantsForHarvest")]
    private static bool MarkForHarvest(Manager __instance)
    {
      if (!Catch) return true;
      var m = __instance;
      m.ap_waitingForConfirm = false;
      m.ap_startedDrag = false;
      Vector3Int s = ActionSync.ApStart(m), e = ActionSync.ApEnd(m);
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.Mark, X = s.x, Y = s.y, X2 = e.x, Y2 = e.y });
      return false;
    }

    private static readonly AccessTools.FieldRef<Manager, bool> SidebarLocked = AccessTools.FieldRefAccess<Manager, bool>("sb_locked");
    private static int _lastBoughtKey = int.MinValue;
    private static float _lastBoughtAt;

    /// <summary>The axe over buyable land. Called every frame the mouse is held, and the tile stays buyable here until the host's update arrives: one action per tile per second.</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "PurchaseLand")]
    private static bool PurchaseLand(Manager __instance)
    {
      if (!Catch) return true;
      var m = __instance;
      if (m.sideBarOpen && !SidebarLocked(m)) return true; // the original only closes menus then
      var t = m.hoveredData;
      if (t == null || !t.purchasable) return false;
      int key = TileKey.Of(t.tilePos.x, t.tilePos.y);
      if (key == _lastBoughtKey && Time.unscaledTime - _lastBoughtAt < 1f) return false;
      _lastBoughtKey = key;
      _lastBoughtAt = Time.unscaledTime;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.BuyLand, X = t.tilePos.x, Y = t.tilePos.y });
      return false;
    }

    /// <summary>Destruction mode's list (confirm all, or one row): each row becomes a Demolish; the row leaves this list as the original does.</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), nameof(Manager.DestroyBuildingInDestructionList))]
    private static bool Demolish(Manager __instance, Manager.FarmTileData data, Manager.DestructionListItem destruct, Manager.LayerToDestroy layerOfDestruction, bool clicked, bool avoidRemove)
    {
      if (!Catch) return true;
      if (data != null && layerOfDestruction != Manager.LayerToDestroy.empty)
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.Demolish, X = data.tilePos.x, Y = data.tilePos.y, X2 = (int)layerOfDestruction });
      __instance.RemoveBuildingFromDestructionList(destruct, clicked, avoidRemove);
      return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "PurchaseItem")]
    private static bool Buy(Manager __instance, Item itemRef, Transform slot)
    {
      if (!Catch) return true;
      if (itemRef != null) ActionSync.Queue(new PlayerAction { Kind = ActionKind.Buy, Item = itemRef.Id, X = __instance.amountOfItemsToBuy });
      __instance.ShopNotificationRemove(slot, building: false, itemRef); // the shop's own "new" badge, as the original does
      return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "SellItem")]
    private static bool Sell(Manager __instance, Manager.InventoryItem item)
    {
      if (!Catch) return true;
      if (item != null && item.itemRef != null)
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.Sell, Item = item.itemRef.Id, X = Mathf.Max(1, __instance.amountOfItemsToSell) });
      return false;
    }

    /// <summary>Putting down a picked-up worker: the host moves it; the original still runs here to end the hold.</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "DropGuy")]
    private static void DropGuy(Manager __instance)
    {
      if (!Catch) return;
      LittleGuy guy = ActionSync.HeldGuy(__instance);
      int index = guy != null ? __instance.littleGuys.IndexOf(guy) : -1;
      if (index < 0) return;
      Vector3 p = guy.transform.position;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.DropGuy, X = index, X2 = Mathf.RoundToInt(p.x * 100f), Y2 = Mathf.RoundToInt(p.y * 100f) });
      WorldSync.SetGuyTarget(index, p);
    }

    /// <summary>On a copy only the sickle reaches HarvestPlant (workers are frozen, buying land is locked).</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), nameof(Manager.HarvestPlant))]
    private static bool HarvestPlant(Vector2Int tilePos, Manager.FarmTileData tile, ref bool __result)
    {
      if (!Catch) return true;
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.Harvest, X = tilePos.x, Y = tilePos.y, Flag = tile != null && tile.isMarkedForHarvest });
      __result = false;
      return false;
    }
  }

  /// <summary>
  /// Host: an error popup (not enough money, can't place…) raised while running a joiner's action goes
  /// to that joiner instead of the host's screen. Item popups (item == null is the game's error form) stay.
  /// </summary>
  [HarmonyPatch(typeof(PopupController), nameof(PopupController.RecieveItem))]
  internal static class JoinerPopups
  {
    private static bool Prefix(Item item, string messageText)
    {
      if (ActionSync.ActingFor == 0 || item != null || string.IsNullOrEmpty(messageText)) return true;
      var session = TinyMultiplayerMod.Session;
      if (session != null && session.State == SessionState.Hosting) session.SendWorld(ActionSync.ActingFor, new Notice { Key = messageText }.Encode());
      return false;
    }

    /// <summary>Joiner: shows a notice from the host as the game's own popup.</summary>
    public static void Show(byte[] data)
    {
      var popups = PopupController.instance;
      if (popups != null) popups.RecieveItem(null, 0, Notice.Decode(data).Key);
    }
  }
}
