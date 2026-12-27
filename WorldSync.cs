using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using TinyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 3, slice a: the host's soil, water, crops, weeds, gold and inventory, mirrored on every
  /// client that has loaded the farm. The host reads the farm 5 times a second and sends what changed
  /// (WorldBaseline); every 30 s, and to a client that has just loaded, it sends everything. A client
  /// compares each tile with its own and fixes only the differences, with the game's own calls (the
  /// ones SaveManager.Load uses). Slice b: the workers (LittleGuy) at 10 Hz: position, facing, the
  /// Animator's bools. Slice c: bought land, floors and buildings (which ones, not what's in them).
  /// Slice d: items on the ground and carried by workers (10 Hz with the workers).
  /// Slice e: what's inside buildings (BuildingFields, 1 Hz) and the game speed (Time.timeScale).
  /// Then: finished milestones, weather, time of day.
  /// </summary>
  internal static class WorldSync
  {
    private const float TickSeconds = 0.2f, GuyTickSeconds = 0.1f, BuildingTickSeconds = 1f, FullEverySeconds = 30f;

    private static readonly MethodInfo RemoveFarmTile = AccessTools.Method(typeof(Manager), "RemoveFarmTile");
    private static readonly MethodInfo RemoveFloorBuilding = AccessTools.Method(typeof(Manager), "RemoveFloorBuilding");
    private static readonly MethodInfo RemoveTileBuilding = AccessTools.Method(typeof(Manager), "RemoveTileBuilding");
    private static readonly MethodInfo RemoveBuildingObj = AccessTools.Method(typeof(Manager), "RemoveBuildingObj");
    internal static readonly MethodInfo CheckTile = AccessTools.Method(typeof(Manager), "CheckTile");
    internal static readonly MethodInfo CheckPurchasableLand = AccessTools.Method(typeof(Manager), "CheckPurchasableLand");
    private static readonly MethodInfo ReturnTrunkOrShadow = AccessTools.Method(typeof(Manager), "ReturnTrunkOrShadow");
    private static readonly FieldInfo TrunkPool = AccessTools.Field(typeof(Manager), "findTrunkOb");
    internal static readonly FieldInfo DirtyFarmBounds = AccessTools.Field(typeof(Manager), "dirtyFarmBounds");
    internal static readonly FieldInfo ChangedFarm = AccessTools.Field(typeof(Manager), "changedFarm");
    private static readonly FieldInfo SaveLoaded = AccessTools.Field(typeof(SaveManager), "loaded");
    private static readonly Action<Manager, BuildingData, Item, int> AddToShop =
      AccessTools.MethodDelegate<Action<Manager, BuildingData, Item, int>>(AccessTools.Method(typeof(Manager), "AddBuildingToShop"));
    private static readonly Action<Manager> SetupProgressData =
      AccessTools.MethodDelegate<Action<Manager>>(AccessTools.Method(typeof(Manager), "SetupProgressData"));
    private static readonly AccessTools.FieldRef<Manager, List<AnimalData>> UnlockedAnimals = AccessTools.FieldRefAccess<Manager, List<AnimalData>>("unlockedAnimals");

    private static WorldBaseline _baseline = new WorldBaseline();
    private static readonly GuyBaseline Guys = new GuyBaseline();
    private static readonly ItemBaseline Items = new ItemBaseline();
    private static readonly BuildingBaseline Buildings = new BuildingBaseline();
    private static readonly BuildingBaseline GuyDetails = new BuildingBaseline(BuildingUpdate.GuyDetailsKind);
    private static float _nextBuildingTick;
    /// <summary>Client: the host's game speed, held every frame (the copy's own speed button is locked).</summary>
    private static float? _hostTimeScale;
    private static float _nextTick, _nextFull, _nextGuyTick;

    private static readonly AccessTools.FieldRef<LittleGuy, bool> GuyFlipped = AccessTools.FieldRefAccess<LittleGuy, bool>("flipped");
    private static readonly PropertyInfo GuyFlippedSetter = AccessTools.Property(typeof(LittleGuy), "Flipped");
    private static readonly AccessTools.FieldRef<LittleGuy, Rigidbody2D> GuyBody = AccessTools.FieldRefAccess<LittleGuy, Rigidbody2D>("rb2D");
    /// <summary>
    /// The worker Animator's bools, as LittleGuy.AnimParams names them (the game's stripped Unity has no
    /// AnimatorControllerParameter.type to list them). Order = bit order on the wire: append only.
    /// </summary>
    private static readonly int[] AnimBools = new[]
    {
      "move", "pickup", "harvest", "watering", "carry", "fishin", "casting", "pulloutRod", "reeling", "fillCan",
      "activelySitting", "sitting", "satDown", "talking", "highfive", "waving", "showEmotion", "grabbed", "shrug", "inWater",
    }.Select(Animator.StringToHash).ToArray();
    /// <summary>Client: where each worker (by index) is heading; ClientTick glides them there.</summary>
    private static int _guyCount = -1;
    private static readonly Dictionary<int, Vector2> GuyTargets = new Dictionary<int, Vector2>();

    // Client
    private static int? _hostGold;
    private static readonly HashSet<int> FullListed = new HashSet<int>();
    private static readonly HashSet<string> Warned = new HashSet<string>();
    private static Dictionary<string, PlantData> _plants;
    private static Dictionary<string, BuildingData> _buildings;
    private static Dictionary<string, Item> _items;
    /// <summary>Client: the host's items (by its key) shown as pooled item objects from this game's ItemTracker.</summary>
    private static readonly Dictionary<int, ItemTracker.ItemTracked> Ghosts = new Dictionary<int, ItemTracker.ItemTracked>();
    private static readonly HashSet<int> FullItemsListed = new HashSet<int>();
    private static bool _clearedOwnItems;

    /// <summary>Back to a clean slate when a session starts or ends.</summary>
    public static void Reset()
    {
      _baseline = new WorldBaseline();
      _nextTick = _nextFull = _nextGuyTick = 0f;
      Guys.Forget();
      Items.Forget();
      Buildings.Forget();
      GuyDetails.Forget();
      _nextBuildingTick = 0f;
      _hostTimeScale = null;
      GuyTargets.Clear();
      Ghosts.Clear(); // their objects belong to the scene, which a new session reloads
      FullItemsListed.Clear();
      _clearedOwnItems = false;
      _hostGold = null;
      TaskOrderSync.Reset();
      FishingSync.Reset();
      AnimalSync.Reset();
      FullListed.Clear();
      Warned.Clear();
    }

    // ================================ host ================================

    /// <summary>Every frame while hosting.</summary>
    public static void HostTick(Session session)
    {
      if (HostFarmReady()) TaskOrderSync.Tick(Manager.instance, client: false); // a joiner's order waiting for the host's own drag to end
      if (!session.AnyReady || !HostFarmReady()) return;
      float now = Time.unscaledTime;
      if (now >= _nextGuyTick)
      {
        _nextGuyTick = now + GuyTickSeconds;
        if (Manager.instance.littleGuys.Count != _guyCount) // hired or retired: the numbers after it now mean other workers, so send them all
        {
          _guyCount = Manager.instance.littleGuys.Count;
          Guys.Forget();
          GuyDetails.Forget();
          _nextBuildingTick = 0f;
        }
        var guys = Guys.Diff(ReadGuys(Manager.instance));
        if (guys != null) session.BroadcastWorld(guys.Encode());
        foreach (var part in Items.Diff(ReadItems(Manager.instance))) session.BroadcastWorld(part.Encode()); // after the workers: carried items need them
        AnimalSync.HostAnimalTick(session, Manager.instance);
      }
      AnimalSync.HostDeliveryTick(session, now);
      if (now >= _nextBuildingTick)
      {
        _nextBuildingTick = now + BuildingTickSeconds;
        var contents = Buildings.Diff(ReadBuildings(Manager.instance));
        if (contents != null) session.BroadcastWorld(contents.Encode());
        var details = GuyDetails.Diff(ReadGuyDetails(Manager.instance)); // after the worker tick that made them: TCP keeps the order
        if (details != null) session.BroadcastWorld(details.Encode());
      }
      if (now < _nextTick) return;
      _nextTick = now + TickSeconds;
      FishingSync.HostTick(session);
      if (now >= _nextFull)
      {
        _nextFull = now + FullEverySeconds;
        Guys.Forget();
        Items.Forget();
        Buildings.Forget();
        GuyDetails.Forget();
        FishingSync.Forget();
        AnimalSync.Forget();
        foreach (var part in _baseline.Full(Read())) session.BroadcastWorld(part.Encode());
        return;
      }
      var diff = _baseline.Diff(Read());
      if (diff != null) session.BroadcastWorld(diff.Encode());
    }

    /// <summary>The next building tick sends every building in full: a joiner's copy may show something this host refused.</summary>
    internal static void ResendBuildings() => Buildings.Forget();

    /// <summary>A client finished loading: bring everyone up to date, then send it everything.</summary>
    public static void OnClientReady(Session session, byte id)
    {
      if (!HostFarmReady()) return; // it gets the next full state once the host is back on the farm
      var diff = _baseline.Diff(Read()); // the others first, so the baseline reset below doesn't skip a change for them
      if (diff != null) session.BroadcastWorld(diff.Encode());
      foreach (var part in _baseline.Full(Read())) session.SendWorld(id, part.Encode());
      Guys.Forget(); // the next worker tick sends them all, and every item; the next building tick every building
      Items.Forget();
      Buildings.Forget();
      GuyDetails.Forget();
      FishingSync.Forget(); // and the next ticks the fishing state, every animal and the deliveries
      AnimalSync.Forget();
      _nextBuildingTick = 0f;
    }

    private static bool HostFarmReady() =>
      FarmTransfer.InFarm && !FarmTransfer.PlayingCopy && Manager.instance != null && Manager.instance.tileData != null;

    /// <summary>The farm as the host shares it. Locked (forest) tiles are left out: they don't change in this slice.</summary>
    private static WorldState Read()
    {
      var m = Manager.instance;
      var state = new WorldState { Gold = m.GoldCurrency, TimeScale = Time.timeScale, Weather = (int)Manager.currentWeather };
      state.Milestones.AddRange(m.progressDatasFinished);
      var creatures = CreatureSearchManager.instance;
      if (creatures != null) state.Creatures.AddRange(creatures.allFoundCreatures.Where(c => c != null).Select(c => c.ID));
      if (m.taskListHolder != null && m.taskListHolder.idList != null) state.TaskOrder.AddRange(m.taskListHolder.idList);
      var dayNight = DayNightHandler.instance;
      if (dayNight != null)
      {
        state.Night = dayNight.nightTime;
        if (dayNight.anim != null && dayNight.anim.isActiveAndEnabled) state.DayTime = Mathf.Repeat(dayNight.anim.GetCurrentAnimatorStateInfo(0).normalizedTime, 1f);
      }
      foreach (var slot in m.inventory)
      {
        if (slot == null || slot.itemRef == null || slot.amountInStack <= 0) continue;
        state.Inventory.TryGetValue(slot.itemRef.Id, out int n);
        state.Inventory[slot.itemRef.Id] = n + slot.amountInStack;
      }
      foreach (var tile in m.tileData)
      {
        if (tile == null || tile.locked) continue;
        int key = TileKey.Of(tile.tilePos.x, tile.tilePos.y);
        state.Unlocked.Add(key);
        var s = Of(tile);
        if (!s.IsEmpty) state.Tiles[key] = s;
      }
      return state;
    }

    private static List<GuyState> ReadGuys(Manager m)
    {
      var list = new List<GuyState>(m.littleGuys.Count);
      foreach (var guy in m.littleGuys)
      {
        if (guy == null) { list.Add(new GuyState { Type = -1 }); continue; }
        Vector3 p = guy.transform.position;
        list.Add(new GuyState { X = p.x, Y = p.y, Flipped = GuyFlipped(guy), Anim = AnimBits(guy.anim), Type = (int)guy.type });
      }
      return list;
    }

    /// <summary>
    /// Every item in the world, found the way the game's save does (active ItemRefs). Carried ones are
    /// stored relative to their worker, so on the client they follow it (and flip with it) for free.
    /// </summary>
    private static Dictionary<int, ItemState> ReadItems(Manager m)
    {
      var guyIndex = new Dictionary<LittleGuy, int>();
      for (int i = 0; i < m.littleGuys.Count; i++) if (m.littleGuys[i] != null) guyIndex[m.littleGuys[i]] = i;
      Transform holder = ItemTracker.Instance != null ? ItemTracker.Instance.itemHolder : null;
      var now = new Dictionary<int, ItemState>();
      foreach (var item in UnityEngine.Object.FindObjectsByType<ItemRef>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
      {
        if (item == null || item.itemRef == null) continue;
        Transform tr = item.transform;
        var state = new ItemState { Id = item.itemRef.Id, Carrier = -1 };
        LittleGuy guy = tr.parent != null && tr.parent != holder ? tr.GetComponentInParent<LittleGuy>() : null;
        if (guy != null && guyIndex.TryGetValue(guy, out int index))
        {
          Vector3 local = guy.transform.InverseTransformPoint(tr.position);
          state.Carrier = index;
          state.X = local.x;
          state.Y = local.y;
        }
        else
        {
          Vector3 p = tr.position;
          state.X = p.x;
          state.Y = p.y;
        }
        now[item.GetInstanceID()] = state;
      }
      return now;
    }

    /// <summary>Every building object's synced fields, by its tile (buildings are one tile: Manager.CreateBuilding).</summary>
    private static Dictionary<int, Dictionary<string, string>> ReadBuildings(Manager m)
    {
      var now = new Dictionary<int, Dictionary<string, string>>();
      foreach (var tile in m.tileData)
        if (tile != null && !tile.locked && tile.buildRef != null)
          now[TileKey.Of(tile.tilePos.x, tile.tilePos.y)] = BuildingFields.Read(tile.buildRef);
      return now;
    }

    private static uint AnimBits(Animator anim)
    {
      if (anim == null || !anim.isActiveAndEnabled) return 0;
      uint bits = 0;
      for (int i = 0; i < AnimBools.Length; i++)
        if (anim.GetBool(AnimBools[i])) bits |= 1u << i;
      return bits;
    }

    // Unity's .name is a native call that makes a new string each time; Read asks up to four per tile, 5 times a second.
    // The names are of game/TinyLib assets, which don't change once loaded.
    private static readonly Dictionary<UnityEngine.Object, string> Names = new Dictionary<UnityEngine.Object, string>();

    private static string NameOf(UnityEngine.Object o)
    {
      if (!Names.TryGetValue(o, out string name)) Names[o] = name = o.name;
      return name;
    }

    public static TileState Of(Manager.FarmTileData t)
    {
      var s = TileState.Empty;
      if (t.farmData != null && t.farmData.data != null) s.Farm = NameOf(t.farmData.data);
      if (t.floorData != null && t.floorData.data != null) s.Floor = NameOf(t.floorData.data);
      if (t.buildingData != null && t.buildingData.data != null) s.Building = NameOf(t.buildingData.data);
      s.Watered = t.isDirt && t.isWatered;
      if (t.cropData != null)
      {
        s.Crop = NameOf(t.cropData);
        s.Planted = t.isPlanted;
        s.Harvestable = t.isHarvestable;
        s.Marked = t.isMarkedForHarvest;
        s.CropStage = (sbyte)Mathf.Clamp(t.lastCropSpriteIndex, -1, 127);
        s.Produced = (byte)Mathf.Clamp(t.producedXTimes, 0, 255);
        s.Regrowths = (byte)Mathf.Clamp(t.regrowthsLeft, 0, 255);
        s.Growth = t.growthAmount;
      }
      if (t.weedData != null)
      {
        s.Weed = NameOf(t.weedData);
        s.WeedStage = (sbyte)Mathf.Clamp(Mathf.FloorToInt(t.weedGrowth / Mathf.Max(1f, t.weedData.growthTimeInSeconds) * 8f), 0, 8);
        s.WeedGrowth = t.weedGrowth;
      }
      return s;
    }

    // ================================ client ================================

    /// <summary>Every frame while joined: tells the host once our copy of its farm has finished loading.</summary>
    public static void ClientTick(Session session)
    {
      if (session.State == SessionState.Connected && FarmTransfer.PlayingCopy && !CloudTransitions.transitionInProgress
          && SaveManager.instance != null && (bool)SaveLoaded.GetValue(SaveManager.instance))
        session.MarkReady();
      // The host rolls the weather: keep this copy's own roll (Update_WeatherHandler's timer) from ever firing.
      if (FarmTransfer.PlayingCopy && Manager.instance != null) Manager.instance.weatherChangeTimer = 0f;
      if (FarmTransfer.PlayingCopy) TaskOrderSync.Tick(Manager.instance, client: true);
      if (FarmTransfer.PlayingCopy && Manager.instance != null)
      {
        FishingSync.ClientTick();
        AnimalSync.ClientTick(Manager.instance);
      }
      if (_hostTimeScale.HasValue && FarmTransfer.PlayingCopy && Time.timeScale != _hostTimeScale.Value) Time.timeScale = _hostTimeScale.Value;

      // Glide workers to where the host has them (updates come 10 times a second).
      var m = Manager.instance;
      if (m == null || GuyTargets.Count == 0 || !FarmTransfer.PlayingCopy) return;
      float ease = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 15f);
      foreach (var kv in GuyTargets)
      {
        if (kv.Key >= m.littleGuys.Count || m.littleGuys[kv.Key] == null) continue;
        LittleGuy guy = m.littleGuys[kv.Key];
        if (guy.currentlyHeld) continue; // this player is carrying it around: the drop goes to the host
        Vector3 p = guy.transform.position;
        Vector2 to = (p.x - kv.Value.x) * (p.x - kv.Value.x) + (p.y - kv.Value.y) * (p.y - kv.Value.y) > 9f ? kv.Value : Vector2.Lerp(p, kv.Value, ease);
        MoveGuy(guy, to);
      }
    }

    private static void MoveGuy(LittleGuy guy, Vector2 to)
    {
      Rigidbody2D body = GuyBody(guy);
      if (body != null) body.position = to;
      Vector3 p = guy.transform.position;
      guy.transform.position = new Vector3(to.x, to.y, p.z);
    }

    public static void Apply(byte[] data)
    {
      var m = Manager.instance;
      if (m == null || m.tileData == null || !FarmTransfer.PlayingCopy) return;
      if (data.Length > 0 && data[0] == GuyUpdate.Kind)
      {
        try { ApplyGuys(m, GuyUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("guys" + e.GetType().Name, "Couldn't apply a worker update: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == BuildingUpdate.GuyDetailsKind)
      {
        try { ApplyGuyDetails(m, BuildingUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("guy details" + e.GetType().Name, "Couldn't apply workers' details: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == BuildingUpdate.Kind)
      {
        try { ApplyBuildings(m, BuildingUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("buildings" + e.GetType().Name, "Couldn't apply a building update: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == FishingUpdate.Kind)
      {
        try { FishingSync.Apply(FishingUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("fishing" + e.GetType().Name, "Couldn't apply a fishing update: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == AnimalUpdate.Kind)
      {
        try { AnimalSync.ApplyAnimals(m, AnimalUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("animals" + e.GetType().Name, "Couldn't apply an animal update: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == DeliveryUpdate.Kind)
      {
        try { AnimalSync.ApplyDeliveries(m, DeliveryUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("deliveries" + e.GetType().Name, "Couldn't apply an animal delivery update: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == Notice.Kind)
      {
        try { JoinerPopups.Show(data); }
        catch (Exception e) { WarnOnce("notice" + e.GetType().Name, "Couldn't show a message from the host: " + Commands.Describe(e)); }
        return;
      }
      if (data.Length > 0 && data[0] == ItemUpdate.Kind)
      {
        try { ApplyItems(m, ItemUpdate.Decode(data)); }
        catch (Exception e) { WarnOnce("items" + e.GetType().Name, "Couldn't apply an item update: " + Commands.Describe(e)); }
        return;
      }
      WorldUpdate u;
      try { u = WorldUpdate.Decode(data); }
      catch (Exception e) { WarnOnce("decode", "Got a broken farm update from the host: " + e.Message); return; }

      if (u.Gold.HasValue) _hostGold = u.Gold;
      if (u.TimeScale.HasValue) _hostTimeScale = Mathf.Clamp(u.TimeScale.Value, 0f, 100f);
      if (u.Milestones != null) Guard("milestones", () => ApplyMilestones(m, u.Milestones));
      if (u.Creatures != null) Guard("creatures", () => AddCreatures(u.Creatures));
      if (u.TaskOrder != null) Guard("task order", () => TaskOrderSync.FromHost(m, u.TaskOrder));
      if (u.Weather.HasValue && (int)Manager.currentWeather != u.Weather.Value) Guard("weather", () =>
      {
        Manager.currentWeather = (Manager.WeatherType)u.Weather.Value;
        m.SetWeather(Manager.currentWeather);
      });
      if (u.DayTime.HasValue || u.Night.HasValue) Guard("time of day", () => ApplyTimeOfDay(u.DayTime, u.Night));
      if (u.Unlocked.Count > 0) Guard("land", () => UnlockLand(m, u.Unlocked));
      if (u.Inventory != null) Guard("inventory", () => ApplyInventory(m, u.Inventory));
      foreach (var kv in u.Tiles)
      {
        if (u.IsFull) FullListed.Add(kv.Key);
        var tile = m.GetFarmTileAt(TileKey.X(kv.Key), TileKey.Y(kv.Key));
        if (tile != null && !tile.locked) Guard("tile", () => ApplyTile(m, tile, kv.Value));
      }
      if (u.Kind == WorldUpdate.FullLast)
      {
        // Anything the full state didn't list is empty on the host.
        foreach (var tile in m.tileData)
          if (tile != null && !tile.locked && !FullListed.Contains(TileKey.Of(tile.tilePos.x, tile.tilePos.y)) && !Of(tile).IsEmpty)
            Guard("tile", () => ApplyTile(m, tile, TileState.Empty));
        FullListed.Clear();
      }
      // Last: removing soil refunds its cost, so put the host's gold back.
      if (_hostGold.HasValue && m.GoldCurrency != _hostGold.Value) m.GoldCurrency = _hostGold.Value;
    }

    /// <summary>
    /// Milestones the host finished and this copy hasn't: what Manager.CompleteProgressReward unlocks
    /// (shop items and buildings, cosmetics, animals), as TinyUtility's UnlockMilestones does, minus
    /// handing in the items and the rewards (the inventory sync brings both).
    /// </summary>
    private static List<FoundCreatureData> _allCreatures;

    /// <summary>
    /// Creatures for the journal: ones the host (or a joiner, through the host) has caught are added here.
    /// Host and joiner: never removed, so a joiner's own catch on its way to the host stays.
    /// </summary>
    internal static void AddCreatures(IEnumerable<int> ids)
    {
      var creatures = CreatureSearchManager.instance;
      if (creatures == null) return;
      if (_allCreatures == null) _allCreatures = Resources.LoadAll<FoundCreatureData>("Creatures").ToList(); // as SaveManager.Load finds them
      foreach (int id in ids)
      {
        if (creatures.allFoundCreatures.Any(c => c != null && c.ID == id)) continue;
        var found = _allCreatures.FirstOrDefault(c => c != null && c.ID == id);
        if (found != null) creatures.allFoundCreatures.Add(found);
      }
    }

    private static void ApplyMilestones(Manager m, List<string> finished)
    {
      var done = new HashSet<string>(m.progressDatasFinished);
      var byId = new Dictionary<string, ProgressLevelData>();
      foreach (var p in m.allProgressDatasNew) if (p != null) byId[p.progressId] = p;
      int added = 0;
      foreach (string id in finished)
      {
        if (done.Contains(id) || !byId.TryGetValue(id, out var milestone)) continue;
        foreach (var item in milestone.itemsToUnlock ?? new List<Item>())
          if (item != null) AddToShop(m, null, item, m.shopSlots.Count);
        foreach (var building in milestone.buildingsToUnlock ?? new List<BuildingData>())
          if (building != null) AddToShop(m, building, null, m.shopSlots.Count);
        foreach (var cosmetic in milestone.cosmeticsToUnlock ?? new List<CosmeticData>())
          if (cosmetic != null) m.UnlockCosmetic(cosmetic.cosmeticType, cosmetic.idNum);
        var animals = UnlockedAnimals(m);
        foreach (var animal in milestone.animalsToUnlock ?? new List<AnimalData>())
          if (animal != null && !animals.Contains(animal)) animals.Add(animal);
        m.progressDatasFinished.Add(id);
        done.Add(id);
        added++;
      }
      if (added == 0) return;
      SetupProgressData(m); // next goal, or hide the panel when all are done
      m.CheckStuffInUnlockThing();
      if (m.recipeGrid != null) m.recipeGrid.CheckForNewRecipes();
      if (m.animalButton != null && !m.animalButton.gameObject.activeSelf && UnlockedAnimals(m).Count > 0) m.animalButton.gameObject.SetActive(true);
    }

    /// <summary>
    /// The day/night animation to the host's point when it has drifted (not every update: no jitter),
    /// and night on or off with the lights, which a jump in the animation can skip.
    /// </summary>
    private static void ApplyTimeOfDay(float? dayTime, bool? night)
    {
      var dayNight = DayNightHandler.instance;
      if (dayNight == null) return;
      if (dayTime.HasValue && dayNight.anim != null && dayNight.anim.isActiveAndEnabled)
      {
        var state = dayNight.anim.GetCurrentAnimatorStateInfo(0);
        if (WorldBaseline.DayDistance(Mathf.Repeat(state.normalizedTime, 1f), dayTime.Value) > WorldBaseline.DayTimeStep * 0.6f)
          dayNight.anim.Play(0, 0, dayTime.Value); // hash 0 = the current state (the game's stripped Unity has no fullPathHash)
      }
      if (night.HasValue && dayNight.nightTime != night.Value)
      {
        dayNight.nightTime = night.Value;
        dayNight.CheckLights();
      }
    }

    private static void ApplyBuildings(Manager m, BuildingUpdate u)
    {
      foreach (var b in u.Buildings)
      {
        var tile = m.GetFarmTileAt(TileKey.X(b.Key), TileKey.Y(b.Key));
        if (tile == null || tile.buildRef == null) continue; // the building itself arrives with the tile update
        var hive = tile.buildRef.GetComponent<Beehive>();
        int lvl = hive != null ? hive.Lvl : 0, frames = hive != null ? hive.honeyFramesActive : 0;
        int failed = BuildingFields.Write(tile.buildRef, b.Value, ItemById);
        if (hive != null) BeehiveButtons.Redraw(hive, lvl, frames);
        if (failed > 0) WarnOnce("building fields", "Some building contents from the host name items or recipes this game doesn't know; those stay as they were.");
      }
    }

    private static void ApplyItems(Manager m, ItemUpdate u)
    {
      ItemTracker tracker = ItemTracker.Instance;
      if (tracker == null) return;
      if (!_clearedOwnItems)
      {
        // The copy's own items (loaded from the save) go: from now on the host's are what's shown.
        _clearedOwnItems = true;
        foreach (var own in UnityEngine.Object.FindObjectsByType<ItemRef>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
          if (own != null && own.trackedItemForRelease != null) ItemTracker.ReleaseItem(own.trackedItemForRelease);
      }
      foreach (var kv in u.Items)
      {
        if (u.Full) FullItemsListed.Add(kv.Key);
        ShowItem(m, tracker, kv.Key, kv.Value);
      }
      foreach (int key in u.Removed) HideItem(key);
      if (u.Full && u.Last)
      {
        foreach (int key in Ghosts.Keys.Where(k => !FullItemsListed.Contains(k)).ToList()) HideItem(key);
        FullItemsListed.Clear();
      }
    }

    /// <summary>Set up as Manager.SpawnItem does (pool object, item, sprite), minus its unlock check, sound and job lists.</summary>
    private static void ShowItem(Manager m, ItemTracker tracker, int key, ItemState state)
    {
      Item item = ItemById(state.Id);
      if (item == null)
      {
        WarnOnce("item " + state.Id, $"The host has item '{state.Id}', which this game doesn't know.");
        HideItem(key);
        return;
      }
      if (!Ghosts.TryGetValue(key, out var ghost))
      {
        ghost = tracker.GetItemForUse();
        Ghosts[key] = ghost;
      }
      if (ghost.itemRef.itemRef != item)
      {
        ghost.itemRef.itemRef = item;
        ghost.renderer.sprite = item.displaySprite;
      }
      LittleGuy carrier = state.Carrier >= 0 && state.Carrier < m.littleGuys.Count ? m.littleGuys[state.Carrier] : null;
      if (carrier != null)
      {
        if (ghost.transRef.parent != carrier.transform) ghost.transRef.SetParent(carrier.transform, false);
        ghost.transRef.localPosition = new Vector3(state.X, state.Y, 0f);
      }
      else
      {
        if (ghost.transRef.parent != tracker.itemHolder) ghost.transRef.SetParent(tracker.itemHolder, true);
        ghost.transRef.position = new Vector3(state.X, state.Y, 0f);
      }
    }

    private static void HideItem(int key)
    {
      if (!Ghosts.TryGetValue(key, out var ghost)) return;
      Ghosts.Remove(key);
      if (ghost.ob != null) ItemTracker.ReleaseItem(ghost);
    }

    /// <summary>
    /// Takes off the workers the host no longer has: from the first one that isn't the host's kind any more, or the
    /// extra ones at the end. ApplyGuys makes the missing ones again. False while this player holds one of them.
    /// </summary>
    private static bool DropRetired(Manager m, GuyUpdate u)
    {
      int keep = Mathf.Min(u.Total, m.littleGuys.Count);
      foreach (var kv in u.Guys)
        if (kv.Key < keep && kv.Value.Type >= 0 && m.littleGuys[kv.Key] != null && (int)m.littleGuys[kv.Key].type != kv.Value.Type) keep = kv.Key;
      if (keep == m.littleGuys.Count) return true;
      var gone = m.littleGuys.GetRange(keep, m.littleGuys.Count - keep);
      if (gone.Any(g => g != null && g.currentlyHeld)) return false;
      foreach (var ghost in Ghosts.Values) // what it carries is from the shared pool and mustn't go with it
        if (ghost.ob != null && gone.Any(g => g != null && ghost.transRef.parent == g.transform)) ghost.transRef.SetParent(null, true); // the item update after this puts it in its place
      foreach (var g in gone)
        if (g != null) WorkerMenu.Remove(m, g);
      if (m.littleGuys.Count > keep) m.littleGuys.RemoveRange(keep, m.littleGuys.Count - keep); // empty places
      foreach (int key in GuyTargets.Keys.Where(k => k >= keep).ToList()) GuyTargets.Remove(key);
      return true;
    }

    private static void ApplyGuys(Manager m, GuyUpdate u)
    {
      if (!DropRetired(m, u)) return;
      foreach (var kv in u.Guys)
      {
        if (kv.Value.Type < 0) continue; // a null slot on the host
        while (m.littleGuys.Count <= kv.Key)
          if (!SpawnGuy(m, (GuyType)kv.Value.Type)) return;
        LittleGuy guy = m.littleGuys[kv.Key];
        if (guy == null || guy.currentlyHeld) continue;
        if (GuyFlipped(guy) != kv.Value.Flipped) GuyFlippedSetter.SetValue(guy, kv.Value.Flipped);
        SetAnimBits(guy.anim, kv.Value.Anim);
        var to = new Vector2(kv.Value.X, kv.Value.Y);
        if (!GuyTargets.ContainsKey(kv.Key)) MoveGuy(guy, to); // first sighting: jump there
        GuyTargets[kv.Key] = to;
      }
    }

    /// <summary>Client: a worker this player just dropped stays where it was put until the host's update for it arrives.</summary>
    internal static void SetGuyTarget(int index, Vector2 position) => GuyTargets[index] = position;

    private static void SetAnimBits(Animator anim, uint bits)
    {
      if (anim == null || !anim.isActiveAndEnabled) return;
      for (int i = 0; i < AnimBools.Length; i++)
      {
        bool on = (bits & (1u << i)) != 0;
        if (anim.GetBool(AnimBools[i]) != on) anim.SetBool(AnimBools[i], on);
      }
    }

    /// <summary>
    /// A worker the host has and this copy doesn't (bought after joining): made as the person creator
    /// does (TinyUtility's SpawnLittleGuys). Its name, jobs, levels and hat follow with the worker details.
    /// </summary>
    private static bool SpawnGuy(Manager m, GuyType type)
    {
      GameObject prefab = Resources.FindObjectsOfTypeAll<PersonCreator>().Select(p => p != null ? p.littleGuyPrefab : null).FirstOrDefault(p => p != null);
      if (prefab == null) { WarnOnce("guy prefab", "Can't show the host's new workers: couldn't find the little guy prefab."); return false; }
      GameObject go = UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
      go.SetActive(true);
      var guy = go.GetComponent<LittleGuy>();
      m.littleGuys.Add(guy);
      guy.SetLittleGuyType(type, SaveManager.instance?.allLittleGuyTypes?.FirstOrDefault(t => t != null && t.littleGuyType == type));
      m.AddLittleGuySlot(guy, m.littleGuys.Count - 1);
      return true;
    }

    // ---------------- workers' details: what the worker menu shows and the save keeps ----------------

    private static Dictionary<int, Dictionary<string, string>> ReadGuyDetails(Manager m)
    {
      var now = new Dictionary<int, Dictionary<string, string>>();
      for (int i = 0; i < m.littleGuys.Count; i++)
      {
        var g = m.littleGuys[i];
        if (g == null) continue;
        now[i] = new Dictionary<string, string>
        {
          ["name"] = g.playerSetName ?? "",
          ["jobs"] = new string(WorkerMenu.Jobs.Where(j => WorkerMenu.Has(g, j)).ToArray()),
          ["hat"] = g.equippedHat && g.CosmeticHat != null ? g.CosmeticHat.idNum.ToString(CultureInfo.InvariantCulture) : "-1",
          ["levels"] = string.Join(",", new[] { g.levelup_CurrentLevel, g.levelup_UsedLevels, g.levelup_SpeedUpgradeLevel, g.levelup_CarryUpgradeLevel, g.currentFishingLevel }
            .Select(n => n.ToString(CultureInfo.InvariantCulture))),
          ["auto"] = g.autoLevelEnabled ? "1" : "0",
        };
      }
      return now;
    }

    private static List<CosmeticData> _cosmetics;

    private static void ApplyGuyDetails(Manager m, BuildingUpdate u)
    {
      bool jobsChanged = false, hatsChanged = false;
      foreach (var entry in u.Buildings)
      {
        if (entry.Key < 0 || entry.Key >= m.littleGuys.Count || m.littleGuys[entry.Key] == null) continue; // spawned by the worker update before this
        var g = m.littleGuys[entry.Key];
        var d = entry.Value;
        if (d.TryGetValue("name", out string name)) WorkerMenu.ShowName(g, name);
        if (d.TryGetValue("jobs", out string jobs))
        {
          foreach (char job in WorkerMenu.Jobs) WorkerMenu.Set(g, job, jobs.IndexOf(job) >= 0);
          jobsChanged = true;
        }
        if (d.TryGetValue("hat", out string hat) && int.TryParse(hat, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hatId))
        {
          if (_cosmetics == null) _cosmetics = Resources.LoadAll<CosmeticData>("Cosmetics").ToList(); // as SaveManager.Load finds hats
          CosmeticData want = hatId < 0 ? null : _cosmetics.FirstOrDefault(c => c != null && c.idNum == hatId);
          if (g.CosmeticHat != want) { g.CosmeticHat = want; hatsChanged = true; } // its setter shows or hides the hat
        }
        if (d.TryGetValue("auto", out string auto)) g.autoLevelEnabled = auto == "1";
        if (d.TryGetValue("levels", out string levels))
        {
          int[] n = levels.Split(',').Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1).ToArray();
          if (n.Length == 5 && n.All(v => v >= 0))
          {
            g.levelup_CurrentLevel = n[0]; g.levelup_UsedLevels = n[1]; g.levelup_SpeedUpgradeLevel = n[2]; g.levelup_CarryUpgradeLevel = n[3]; g.currentFishingLevel = n[4];
            g.WalkSpeedBaseCheck();
          }
        }
      }
      if (jobsChanged) WorkerMenu.RedrawJobs(m);
      if (hatsChanged) WorkerMenu.RedrawWardrobe(m);
    }

    private static void ApplyInventory(Manager m, Dictionary<string, int> want)
    {
      var have = new Dictionary<string, int>();
      foreach (var slot in m.inventory)
      {
        if (slot == null || slot.itemRef == null) continue;
        have.TryGetValue(slot.itemRef.Id, out int n);
        have[slot.itemRef.Id] = n + slot.amountInStack;
      }
      // Lower or empty stacks (Manager.LateUpdate drops empty ones, as TinyUtility's ClearInventory relies on).
      foreach (var slot in m.inventory)
      {
        if (slot == null || slot.itemRef == null) continue;
        want.TryGetValue(slot.itemRef.Id, out int target);
        if (slot.amountInStack > target)
        {
          slot.amountInStack = target;
          if (target > 0 && slot.slotRef != null) m.UpdateItemDisplayInInventory(slot);
        }
      }
      foreach (var kv in want)
      {
        have.TryGetValue(kv.Key, out int n);
        if (kv.Value <= n) continue;
        Item item = ItemById(kv.Key);
        if (item == null) { WarnOnce("item " + kv.Key, $"The host has item '{kv.Key}', which this game doesn't know."); continue; }
        var held = new List<LittleGuy.ItemHeld> { new LittleGuy.ItemHeld { item = item, itemRefComp = new ItemRef { itemRef = item } } };
        m.AddItems(held, true, kv.Value - n);
      }
      WorkerMenu.RedrawWardrobe(m); // it lists the hats in storage
    }

    private static void ApplyTile(Manager m, Manager.FarmTileData t, TileState want)
    {
      var have = Of(t);
      if (have.Equals(want)) return;

      // The three layers: take off what differs top-down (building, floor, soil), then put on bottom-up.
      // Removing refunds the cost and fromSave placing is free; Apply puts the host's gold back after.
      bool farmDiffers = (have.Farm ?? "") != (want.Farm ?? "");
      bool floorDiffers = (have.Floor ?? "") != (want.Floor ?? "");
      bool buildingDiffers = (have.Building ?? "") != (want.Building ?? "");
      if (buildingDiffers && !string.IsNullOrEmpty(have.Building)) RemoveBuilding(m, t, scan: false);
      if (floorDiffers && !string.IsNullOrEmpty(have.Floor)) RemoveFloor(m, t, scan: false);
      if (farmDiffers)
      {
        // Soil going or changing takes what grows on it along.
        ClearCrop(m, t);
        ClearWeed(m, t);
        if (!string.IsNullOrEmpty(have.Farm)) RemoveFarm(m, t, scan: false);
        Place(m, t, want.Farm);
      }
      if (floorDiffers) Place(m, t, want.Floor);
      if (buildingDiffers) Place(m, t, want.Building);
      if (farmDiffers || floorDiffers || buildingDiffers) have = Of(t);

      if (t.isDirt && t.isWatered != want.Watered)
      {
        t.isWatered = want.Watered;
        t.waterEvaporationTime = 0f;
        m.farmTilemap.SetTile((Vector3Int)t.tilePos, want.Watered ? m.farm_Watered : m.farm_Unwatered);
      }

      if (have.Crop != want.Crop || have.Planted != want.Planted)
      {
        ClearCrop(m, t);
        if (!string.IsNullOrEmpty(want.Crop)) CreateCrop(m, t, want);
      }
      else if (!string.IsNullOrEmpty(want.Crop) && t.objectRef != null)
      {
        SetCropFields(t, want);
        t.objectRef.sprite = m.SetGrowthSprite(t, weed: false, producer: t.cropData.producer, out _);
      }

      if (have.Weed != want.Weed)
      {
        ClearWeed(m, t);
        if (!string.IsNullOrEmpty(want.Weed)) CreateWeed(m, t, want);
      }
      else if (!string.IsNullOrEmpty(want.Weed) && t.weedObjectRef != null)
      {
        t.weedGrowth = want.WeedGrowth;
        t.weedObjectRef.sprite = m.SetGrowthSprite(t, weed: true, producer: false, out _);
      }
    }

    private static void Place(Manager m, Manager.FarmTileData t, string name)
    {
      if (string.IsNullOrEmpty(name)) return;
      BuildingData build = BuildingByName(name);
      if (build != null) m.FullBuildingPlacement(t, build, placeable: true, mouseDown: false, mouseHeld: false, fromSave: true);
      else WarnOnce("building " + name, $"The host has '{name}' (soil, floor or building), which this game doesn't know.");
    }

    /// <summary>What DestroyBuildingInDestructionList does for the building layer, without its checks and popups.</summary>
    /// <summary>The game's per-layer removals (each refunds the cost). scan: re-scan paths for the workers (the host's do, a copy's are frozen).</summary>
    internal static void RemoveFarm(Manager m, Manager.FarmTileData t, bool scan) => RemoveFarmTile.Invoke(m, new object[] { t, t.farmData.data, scan });

    internal static void RemoveFloor(Manager m, Manager.FarmTileData t, bool scan) => RemoveFloorBuilding.Invoke(m, new object[] { t, t.floorData.data, scan });

    internal static void RemoveBuilding(Manager m, Manager.FarmTileData t, bool scan)
    {
      BuildingData build = t.buildingData.data;
      if (t.buildRef != null)
      {
        if (build.buildingName == "Storage") m.markets.Remove(t.buildRef.gameObject);
        RemoveBuildingObj.Invoke(m, new object[] { t, build, t.buildRef.GetComponent<BuildingRef>(), scan });
      }
      else
      {
        RemoveTileBuilding.Invoke(m, new object[] { t, build, scan });
      }
      t.buildingData = null; // RemoveTileBuilding leaves it set
    }

    /// <summary>
    /// What PurchaseLand does for each bought tile, minus the cost and the achievement; the forest
    /// plant on it goes without drops (they'd lie on a copy forever). The refreshes run once.
    /// </summary>
    private static void UnlockLand(Manager m, List<int> keys)
    {
      int unlocked = 0;
      foreach (int key in keys)
      {
        var t = m.GetFarmTileAt(TileKey.X(key), TileKey.Y(key));
        if (t == null || !t.locked) continue;
        ClearCrop(m, t);
        ClearWeed(m, t);
        t.locked = false;
        t.purchasable = false;
        var pos3 = (Vector3Int)t.tilePos;
        m.farmTilemap.SetTile(pos3, m.farm_Empty);
        m.flooringTilemap.SetTile(pos3, null);
        m.CheckRiverObjectsInTile(t.tilePos);
        unlocked++;
      }
      if (unlocked == 0) return;
      m.purchasedTileAmount += unlocked;
      DirtyFarmBounds.SetValue(m, true);
      ChangedFarm.SetValue(m, true);
      m.CalculateFarmArea();
      m.CheckForOldForestEnoughCleared();
      CheckTile.Invoke(m, null);
      CheckPurchasableLand.Invoke(m, null);
    }

    /// <summary>As SaveManager.Load restores a crop.</summary>
    private static void CreateCrop(Manager m, Manager.FarmTileData t, TileState want)
    {
      PlantData plant = PlantByName(want.Crop);
      if (plant == null) { WarnOnce("plant " + want.Crop, $"The host has plant '{want.Crop}', which this game doesn't know."); return; }
      var pos = new Vector3(t.tilePos.x + 0.5f, t.tilePos.y + 0.5f, 0f);
      t.isPlanted = want.Planted;
      t.cropData = plant;
      m.CreateSeedObject(ref t, plant, pos, isPlant: true, Time.deltaTime, isForest: false, null, placedByDrone: false, fromSave: true);
      SetCropFields(t, want);
      if (want.Planted) m.PlantSeed(t.tilePos, t, fromSave: true);
      if (t.objectRef != null) t.objectRef.sprite = m.SetGrowthSprite(t, weed: false, producer: plant.producer, out _);
    }

    private static void SetCropFields(Manager.FarmTileData t, TileState want)
    {
      if (t.hasHarvestMark != want.Marked)
      {
        // The host draws marks from isMarkedForHarvest in its own Update (ap_wasMarked); a copy draws them here.
        Manager.instance.markedPlantTilemap.SetTile((Vector3Int)t.tilePos, want.Marked ? Manager.instance.markedForHarvestTile : null);
        t.hasHarvestMark = want.Marked;
      }
      t.isMarkedForHarvest = want.Marked;
      t.growthAmount = want.Growth;
      t.producedXTimes = want.Produced;
      t.regrowthsLeft = want.Regrowths;
      t.isHarvestable = want.Harvestable;
      t.wasFullGrown = t.cropData != null && t.growthAmount / Mathf.Max(0.0001f, t.cropData.growthTimeInSeconds) >= 1f;
    }

    /// <summary>What HarvestPlant does to empty the tile, without the drops.</summary>
    private static void ClearCrop(Manager m, Manager.FarmTileData t)
    {
      if (t.objectRef != null)
      {
        RemoveFromPlantLists(m, t.objectRef.GetComponent<PlantDataHolder>());
        UnityEngine.Object.Destroy(t.objectRef.gameObject);
      }
      ReleaseTreePart(m, t.treeTrunk);
      ReleaseTreePart(m, t.treeShadow);
      if (t.hasHarvestMark)
      {
        m.markedPlantTilemap.SetTile((Vector3Int)t.tilePos, null);
        t.hasHarvestMark = false;
      }
      t.isPlanted = t.isHarvestable = t.isMarkedForHarvest = t.isProducable = t.wasFullGrown = false;
      t.hasTreeTrunk = t.hasTreeShadow = false;
      t.growthAmount = t.produceTime = 0f;
      t.producedXTimes = t.regrowthsLeft = 0;
      t.lastCropSpriteIndex = -1;
      t.objectRef = null;
      t.objectTrans = null;
      t.treeTrunk = t.treeShadow = null;
      t.trunkTrans = t.shadowTrans = null;
      t.cropData = null;
    }

    /// <summary>As SaveManager.Load restores a weed.</summary>
    private static void CreateWeed(Manager m, Manager.FarmTileData t, TileState want)
    {
      PlantData weed = PlantByName(want.Weed);
      if (weed == null) { WarnOnce("weed " + want.Weed, $"The host has weed '{want.Weed}', which this game doesn't know."); return; }
      t.isWeed = true;
      t.weedData = weed;
      m.CreateSeedObject(ref t, weed, new Vector3(t.tilePos.x + 0.5f, t.tilePos.y + 0.5f, 0f), isPlant: false, Time.deltaTime, isForest: false, null, placedByDrone: false, fromSave: true);
      t.weedGrowth = want.WeedGrowth;
      if (t.weedObjectRef != null) t.weedObjectRef.sprite = m.SetGrowthSprite(t, weed: true, producer: false, out _);
    }

    /// <summary>What HarvestWeed does to empty the tile, without the drops.</summary>
    private static void ClearWeed(Manager m, Manager.FarmTileData t)
    {
      if (t.weedObjectRef != null)
      {
        RemoveFromPlantLists(m, t.weedObjectRef.GetComponent<PlantDataHolder>());
        UnityEngine.Object.Destroy(t.weedObjectRef.gameObject);
      }
      t.weedObjectRef = null;
      t.weedData = null;
      t.isWeed = false;
      t.weedGrowth = 0f;
    }

    /// <summary>
    /// Trunks and shadows are pooled (Manager.findTrunkOb): hand them back as the game does, unparented
    /// first because they can be children of the tree (as TinyUtility's ForestClearer does).
    /// </summary>
    private static void ReleaseTreePart(Manager m, SpriteRenderer part)
    {
      if (part == null) return;
      GameObject go = part.gameObject;
      var pool = TrunkPool?.GetValue(m) as System.Collections.IDictionary;
      if (pool != null && ReturnTrunkOrShadow != null && pool.Contains(go))
      {
        go.transform.SetParent(null);
        ReturnTrunkOrShadow.Invoke(m, new[] { pool[go] });
      }
      else
      {
        UnityEngine.Object.Destroy(go);
      }
    }

    /// <summary>Takes a plant out of the game's parallel plant lists (forest plants live in their own).</summary>
    private static void RemoveFromPlantLists(Manager m, PlantDataHolder holder)
    {
      if (holder == null) return;
      if (!RemoveAt(m.allPlants, m.tran_allPlants, m.pos_allPlants, holder))
        RemoveAt(m.plantsInForest, m.tran_plantsInForest, m.pos_plantsInForest, holder);
    }

    private static bool RemoveAt(List<PlantDataHolder> holders, List<Transform> transforms, List<Vector3> positions, PlantDataHolder holder)
    {
      int i = holders.IndexOf(holder);
      if (i < 0) return false;
      holders.RemoveAt(i);
      if (i < transforms.Count) transforms.RemoveAt(i);
      if (i < positions.Count) positions.RemoveAt(i);
      return true;
    }

    // ---------------- lookups (built once, after TinyLib has added its content) ----------------

    private static PlantData PlantByName(string name)
    {
      if (_plants == null)
      {
        _plants = new Dictionary<string, PlantData>();
        foreach (var p in Resources.LoadAll<PlantData>("Plants").Concat(Resources.LoadAll<PlantData>("Weeds")))
          if (p != null) _plants[p.name] = p;
      }
      _plants.TryGetValue(name, out var plant);
      return plant;
    }

    internal static BuildingData BuildingByName(string name)
    {
      if (_buildings == null)
      {
        _buildings = new Dictionary<string, BuildingData>();
        foreach (var b in SaveManager.allLoadedBuildingsFromResources ?? new List<BuildingData>())
          if (b != null) _buildings[b.name] = b;
      }
      _buildings.TryGetValue(name, out var build);
      return build;
    }

    private static Item ItemById(string id)
    {
      if (_items == null)
      {
        _items = new Dictionary<string, Item>();
        foreach (var i in SaveManager.allLoadedItemsFromResources ?? new List<Item>())
          if (i != null) _items[i.Id] = i;
      }
      _items.TryGetValue(id, out var item);
      return item;
    }

    // ---------------- errors: logged once per kind, never stopping the rest ----------------

    private static void Guard(string what, Action action)
    {
      try { action(); }
      catch (Exception e)
      {
        Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
        WarnOnce(what + inner.GetType().Name, $"Couldn't apply a farm update ({what}): {Commands.Describe(inner)}");
      }
    }

    private static void WarnOnce(string key, string message)
    {
      if (Warned.Add(key)) MelonLogger.Warning(message);
    }
  }
}
