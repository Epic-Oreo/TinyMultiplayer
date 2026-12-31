using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MelonLoader;
using TinyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Animals, their deliveries and their eggs. The host's animals (Manager.animalSlots, the list the save
  /// keeps) are mirrored like the workers: position, facing, walking/eating, growth, hunger and name, new
  /// ones made as the save's load makes them; the copy's own animal simulation is off (CopyLock).
  /// Deliveries (a delivery man walking in with an egg) are replayed on joiners from the host's start,
  /// target and timer, so they walk in locally; a joiner can take the egg and place it, and the host does
  /// that with its own egg. Placed eggs are shown until they hatch on the host. Joiners can also buy,
  /// pick up and put down, house and rename animals.
  /// </summary>
  internal static class AnimalSync
  {
    private static readonly int MoveParam = Animator.StringToHash("move"), EatParam = Animator.StringToHash("eat"); // Animal.AnimParams
    private static readonly AccessTools.FieldRef<Animal, bool> HasEatParam = AccessTools.FieldRefAccess<Animal, bool>("hasEatParam");
    private static readonly Action<Manager, Animal, Vector2> CheckIfInPasture =
      AccessTools.MethodDelegate<Action<Manager, Animal, Vector2>>(AccessTools.Method(typeof(Manager), "CheckIfInPasture"));
    private static readonly Action<Manager, RectTransform, int> SortAnimalSlots =
      AccessTools.MethodDelegate<Action<Manager, RectTransform, int>>(AccessTools.Method(typeof(Manager), "SortAnimalSlots"));
    private static readonly AccessTools.FieldRef<Manager, List<AnimalData>> UnlockedAnimals = AccessTools.FieldRefAccess<Manager, List<AnimalData>>("unlockedAnimals");
    internal static readonly AccessTools.FieldRef<DeliveryMan, float> ManTimer = AccessTools.FieldRefAccess<DeliveryMan, float>("timer");
    private static readonly AccessTools.FieldRef<DeliveryMan, DeliverUI> ManSlot = AccessTools.FieldRefAccess<DeliveryMan, DeliverUI>("uiRef");
    private static readonly AccessTools.FieldRef<HatchingScript, GameObject> EggAnimal = AccessTools.FieldRefAccess<HatchingScript, GameObject>("obToSpawn");

    private const float AnimalLift = 1.25f; // a held animal sits this far above the mouse (Manager / Animal.GrabAnimalMove)
    private const float DeliverySeconds = 1f;

    // Host
    private static readonly AnimalBaseline Animals = new AnimalBaseline();
    private static float _nextDeliveryTick;
    private static bool _sentNoDeliveries;

    // Client
    private static readonly Dictionary<int, Vector2> Targets = new Dictionary<int, Vector2>();
    private static readonly Dictionary<int, DeliveryMan> Men = new Dictionary<int, DeliveryMan>();          // host delivery id → our replay of it
    private static readonly Dictionary<HatchingScript, int> DeliveryEggs = new Dictionary<HatchingScript, int>(); // the egg each replay carries
    private static readonly Dictionary<int, float> EggPlacedAt = new Dictionary<int, float>();                 // delivery id → when we sent PlaceEgg
    private static readonly Dictionary<int, GameObject> LooseEggs = new Dictionary<int, GameObject>();       // host egg id → our copy of it
    private static bool _clearedOwnDeliveries;
    /// <summary>Set while this code sends a replayed delivery man away (the copy's own calls are skipped: AnimalHooks).</summary>
    internal static bool ApplyingDelivery;

    private static readonly HashSet<string> Warned = new HashSet<string>();

    public static void Reset()
    {
      Animals.Forget();
      _nextDeliveryTick = 0f;
      _sentNoDeliveries = false;
      Targets.Clear();
      Men.Clear(); // the objects belong to the scene, which a new session reloads
      DeliveryEggs.Clear();
      EggPlacedAt.Clear();
      LooseEggs.Clear();
      _clearedOwnDeliveries = false;
      ApplyingDelivery = false;
      Warned.Clear();
    }

    /// <summary>Host: the next ticks send every animal and the deliveries (a client loaded, or a full resync).</summary>
    public static void Forget()
    {
      Animals.Forget();
      _nextDeliveryTick = 0f;
      _sentNoDeliveries = false;
    }

    private static List<AnimalData> AnimalTypes => SaveManager.instance != null ? SaveManager.instance.allAnimals : null;
    private static List<AnimalPurchaseData> Purchases => SaveManager.instance != null ? SaveManager.instance.animalPurchaseDatas : null;
    private static DeliveryHolder Deliveries =>
      DeliveryHolder.instance != null ? DeliveryHolder.instance : SaveManager.instance != null ? SaveManager.instance.deliveryRef : null;

    private static bool AnimatorReady(Animator anim) => anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null;

    internal static Animal AnimalAt(Manager m, int index) =>
      index >= 0 && index < m.animalSlots.Count && m.animalSlots[index] != null ? m.animalSlots[index].animalRef : null;

    internal static int IndexOf(Manager m, Animal animal) => animal == null ? -1 : m.animalSlots.FindIndex(s => s != null && s.animalRef == animal);

    private static string Clip(string name) => string.IsNullOrEmpty(name) ? "" : name.Length > AnimalUpdate.MaxName ? name.Substring(0, AnimalUpdate.MaxName) : name;

    // ================================ host ================================

    /// <summary>With the workers (10 a second): animals that changed.</summary>
    public static void HostAnimalTick(Session session, Manager m)
    {
      var types = AnimalTypes;
      if (types == null) return;
      var now = new List<AnimalState>(m.animalSlots.Count);
      foreach (var slot in m.animalSlots)
      {
        Animal a = slot != null ? slot.animalRef : null;
        int type = a != null ? types.IndexOf(a.data) : -1;
        if (type < 0) { now.Add(new AnimalState { Type = -1 }); continue; }
        Vector3 p = a.transform.position;
        bool animOk = AnimatorReady(a.anim);
        now.Add(new AnimalState
        {
          Type = type, X = p.x, Y = p.y,
          Flipped = a.spriteRenderer != null && a.spriteRenderer.flipX,
          Moving = animOk && a.anim.GetBool(MoveParam),
          Eating = animOk && HasEatParam(a) && a.anim.GetBool(EatParam),
          Growth = a.Growth, Hunger = a.HungerBar, Name = Clip(a.playerSetName),
        });
      }
      var u = Animals.Diff(now);
      if (u != null) session.BroadcastWorld(u.Encode());
    }

    /// <summary>Once a second: every delivery and loose egg (or, once, that there are none).</summary>
    public static void HostDeliveryTick(Session session, float now)
    {
      if (now < _nextDeliveryTick) return;
      _nextDeliveryTick = now + DeliverySeconds;
      var purchases = Purchases;
      if (purchases == null) return;
      var u = new DeliveryUpdate();
      foreach (var man in UnityEngine.Object.FindObjectsByType<DeliveryMan>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
      {
        DeliverUI slot = man != null ? ManSlot(man) : null;
        int purchase = slot != null ? purchases.IndexOf(slot.purchaseDataSave) : -1;
        if (purchase < 0 || u.Deliveries.Count >= DeliveryUpdate.MaxEntries) continue;
        Vector3 p = man.transform.position;
        u.Deliveries.Add(new DeliveryState
        {
          Key = man.GetInstanceID(), Purchase = purchase, StartX = man.startPos.x, StartY = man.startPos.y, TargetX = man.targetPos.x, TargetY = man.targetPos.y,
          X = p.x, Y = p.y, TimeToArrival = man.TimeToArrival, Timer = ManTimer(man), Arrived = man.arrived, GoAway = man.goAway,
        });
      }
      foreach (var egg in UnityEngine.Object.FindObjectsByType<HatchingScript>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
      {
        if (egg == null || egg.GetComponentInParent<DeliveryMan>() != null || u.Eggs.Count >= DeliveryUpdate.MaxEntries) continue; // still carried: part of its delivery
        GameObject animal = EggAnimal(egg);
        int purchase = animal != null ? purchases.FindIndex(d => d != null && d.prefabAnimal == animal) : -1;
        if (purchase < 0) continue;
        Vector3 p = egg.transform.position;
        u.Eggs.Add(new EggState { Key = egg.GetInstanceID(), Purchase = purchase, X = p.x, Y = p.y });
      }
      bool none = u.Deliveries.Count == 0 && u.Eggs.Count == 0;
      if (none && _sentNoDeliveries) return;
      _sentNoDeliveries = none;
      session.BroadcastWorld(u.Encode());
    }

    /// <summary>Manager.PurchaseAnimal for a joiner: only an animal a milestone unlocked, with the gold and a free delivery slot (so no popup opens here).</summary>
    public static void Buy(Manager m, PlayerAction a)
    {
      var purchases = Purchases;
      AnimalPurchaseData data = purchases != null && a.X >= 0 && a.X < purchases.Count ? purchases[a.X] : null;
      if (data == null || data.prefabAnimal == null || m.GoldCurrency < data.basePurchasePrice || m.markets == null || m.markets.Count == 0) return;
      var unlocked = UnlockedAnimals(m);
      if (unlocked == null || !unlocked.Any(t => t != null && t.prefabAnimal == data.prefabAnimal)) return;
      var holder = Deliveries;
      if (holder == null || !holder.deliverySlots.Any(s => s != null && !s.filled)) return;
      m.PurchaseAnimal(data);
    }

    /// <summary>
    /// A joiner put an animal down: it's lifted where they let go and dropped, the way the host's own pick
    /// up and drop go (Animal.Pickup twice: its path and task end, then it settles), then the pasture check.
    /// </summary>
    public static void Drop(Manager m, PlayerAction a)
    {
      Animal animal = AnimalAt(m, a.X);
      if (animal == null || animal.held || m.heldAnimal == animal) return; // the host is holding it itself
      var to = new Vector2(a.X2 / 100f, a.Y2 / 100f);
      if (m.GetFarmTileAt(Mathf.FloorToInt(to.x), Mathf.FloorToInt(to.y)) == null) return;
      Vector3 p = animal.transform.position;
      animal.transform.position = new Vector3(to.x, to.y + AnimalLift, p.z);
      animal.Pickup();
      animal.Pickup();
      CheckIfInPasture(m, animal, to);
    }

    public static void House(Manager m, Manager.FarmTileData tile, PlayerAction a)
    {
      Animal animal = AnimalAt(m, a.X2);
      AnimalHome home = tile.buildRef != null ? tile.buildRef.GetComponentInChildren<AnimalHome>() : null;
      if (animal != null && home != null) home.InteractWithHome(animal);
    }

    public static void Rename(Manager m, PlayerAction a)
    {
      Animal animal = AnimalAt(m, a.X);
      if (animal == null || a.Item == null || a.Item.Length > AnimalUpdate.MaxName) return;
      animal.playerSetName = a.Item;
      var field = m.animalSlots[a.X].nameField;
      if (field != null) field.SetTextWithoutNotify(a.Item);
    }

    /// <summary>A joiner took the egg from an arrived delivery and placed it: what Manager does when the host takes and places one.</summary>
    public static void PlaceEgg(Manager m, PlayerAction a)
    {
      DeliveryMan man = UnityEngine.Object.FindObjectsByType<DeliveryMan>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault(d => d != null && d.GetInstanceID() == a.X);
      if (man == null || !man.arrived || man.goAway) return; // someone already took it
      HatchingScript egg = man.GetComponentInChildren<HatchingScript>(true);
      var to = new Vector2(a.X2 / 100f, a.Y2 / 100f);
      if (egg == null || m.GetFarmTileAt(Mathf.FloorToInt(to.x), Mathf.FloorToInt(to.y)) == null) return;
      // Manager.GrabAnimalOrFella's taking...
      m.alreadyInteractedWithEgg = true;
      if (m.eggPopup != null && m.eggPopup.activeSelf) m.eggPopup.SetActive(false);
      man.SendAwayDeliveryMan();
      Transform t = egg.transform;
      t.parent = null;
      // ...and SelectNGrab's placing.
      t.position = new Vector3(to.x, to.y, t.position.z);
      egg.PlaceEgg();
      egg.gameObject.layer = LayerMask.NameToLayer("Default");
    }

    // ================================ client ================================

    public static void ApplyAnimals(Manager m, AnimalUpdate u)
    {
      var types = AnimalTypes;
      if (types == null) return;
      foreach (var kv in u.Animals)
      {
        AnimalState s = kv.Value;
        if (s.Type < 0 || s.Type >= types.Count || types[s.Type] == null) continue; // an empty slot on the host, or an animal this game lacks
        if (kv.Key > m.animalSlots.Count)
        {
          WarnOnce("animal gap", "The host has animal slots this copy can't fill in order; some of the host's animals aren't shown.");
          continue;
        }
        if (kv.Key == m.animalSlots.Count && !Spawn(m, types[s.Type], s)) continue;
        Animal animal = AnimalAt(m, kv.Key);
        if (animal == null || animal.data != types[s.Type])
        {
          // TinyLib's custom animals aren't in the save a joiner loads, so later animals sit in the wrong slots.
          if (animal != null && (animal.held || m.heldAnimal == animal)) continue; // in this player's hand: once it's put down
          if (!Replace(m, kv.Key, types[s.Type], s)) continue;
          animal = AnimalAt(m, kv.Key);
        }

        if (animal.spriteRenderer != null && animal.spriteRenderer.flipX != s.Flipped) animal.spriteRenderer.flipX = s.Flipped;
        if (AnimatorReady(animal.anim))
        {
          if (animal.anim.GetBool(MoveParam) != s.Moving) animal.anim.SetBool(MoveParam, s.Moving);
          if (HasEatParam(animal) && animal.anim.GetBool(EatParam) != s.Eating) animal.anim.SetBool(EatParam, s.Eating);
        }
        if (Math.Abs(animal.Growth - s.Growth) > 0.0005f)
        {
          animal.Growth = s.Growth;
          animal.CheckGrowth(); // the growth stage's look, the menu row and the grown-up puff, as EatFood does
        }
        animal.HungerBar = s.Hunger;
        if (animal.hungerSlider != null) animal.hungerSlider.value = s.Hunger; // HungerTracker is off on a copy
        var field = m.animalSlots[kv.Key].nameField;
        if ((animal.playerSetName ?? "") != (s.Name ?? "") && (field == null || !field.isFocused)) // not while this player is typing a name
        {
          animal.playerSetName = s.Name;
          if (field != null) field.SetTextWithoutNotify(s.Name);
        }

        var to = new Vector2(s.X, s.Y);
        if (!Targets.ContainsKey(kv.Key) && !animal.held) Place(animal, to); // first sighting: jump there
        Targets[kv.Key] = to;
      }
      if (u.Total < m.animalSlots.Count)
        WarnOnce("fewer animals", $"The host has {u.Total} animals and this copy {m.animalSlots.Count}; the extra ones stand still.");
    }

    /// <summary>An animal the host has and this copy doesn't: made as SaveManager.Load makes saved ones.</summary>
    private static bool Spawn(Manager m, AnimalData type, AnimalState s)
    {
      if (type.prefabAnimal == null) { WarnOnce("animal prefab " + type.name, $"Can't show the host's {type.name}: it has no prefab."); return false; }
      var go = UnityEngine.Object.Instantiate(type.prefabAnimal, new Vector3(s.X, s.Y, 0f), Quaternion.identity);
      Animal animal = go.GetComponent<Animal>();
      if (animal == null) { UnityEngine.Object.Destroy(go); WarnOnce("animal script " + type.name, $"Can't show the host's {type.name}: its prefab has no Animal."); return false; }
      animal.Growth = s.Growth;
      animal.HungerBar = s.Hunger;
      m.AddAnimalSlot(animal, s.Name);
      return m.animalSlots.Count > 0 && m.animalSlots[m.animalSlots.Count - 1].animalRef == animal;
    }

    /// <summary>
    /// The slot's animal made again as the host's species, with its menu row. AddAnimalSlot only adds at the end,
    /// so the later slots step aside meanwhile. (Animal homes and the workers' job lists don't hold a copy's animals.)
    /// </summary>
    private static bool Replace(Manager m, int index, AnimalData type, AnimalState s)
    {
      var old = m.animalSlots[index];
      var later = m.animalSlots.GetRange(index + 1, m.animalSlots.Count - index - 1);
      m.animalSlots.RemoveRange(index, later.Count + 1);
      bool made = false;
      try { made = Spawn(m, type, s); }
      finally
      {
        if (m.animalSlots.Count == index) m.animalSlots.Add(old); // no new one: keep what was there
        m.animalSlots.AddRange(later);
        SortAnimalSlots(m, null, m.animalSlots.Count - 1); // the menu's scroll length, which AddAnimalSlot set for a shorter list
      }
      if (!made || old == null) return made;
      if (old.animalRef != null)
      {
        if (old.animalRef.pastureRef != null) old.animalRef.pastureRef.currentAnimals.Remove(old.animalRef.transform);
        UnityEngine.Object.Destroy(old.animalRef.gameObject);
      }
      if (old.slotRef != null) UnityEngine.Object.Destroy(old.slotRef);
      return true;
    }

    /// <summary>Every frame on a copy: glide the animals to where the host has them, as the workers are.</summary>
    public static void ClientTick(Manager m)
    {
      if (Targets.Count == 0) return;
      float ease = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 15f);
      foreach (var kv in Targets)
      {
        Animal animal = AnimalAt(m, kv.Key);
        if (animal == null || animal.held) continue; // this player is carrying it: the drop goes to the host
        Vector3 p = animal.transform.position;
        Vector2 to = (p.x - kv.Value.x) * (p.x - kv.Value.x) + (p.y - kv.Value.y) * (p.y - kv.Value.y) > 9f ? kv.Value : Vector2.Lerp(p, kv.Value, ease);
        Place(animal, to);
      }
    }

    private static void Place(Animal animal, Vector2 to)
    {
      Vector3 p = animal.transform.position;
      animal.transform.position = new Vector3(to.x, to.y, p.z);
    }

    /// <summary>Client: an animal this player just put down stays where it was put until the host's update for it arrives.</summary>
    internal static void SetTarget(int index, Vector2 position) => Targets[index] = position;

    public static void ApplyDeliveries(Manager m, DeliveryUpdate u)
    {
      var purchases = Purchases;
      var holder = Deliveries;
      if (purchases == null || holder == null || m.prefabDeliveryMan == null) return;
      if (!_clearedOwnDeliveries)
      {
        // The copy's own deliveries (loaded from the save, at random spots): from now on the host's are what's shown.
        _clearedOwnDeliveries = true;
        foreach (var own in UnityEngine.Object.FindObjectsByType<DeliveryMan>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
          if (own == null) continue;
          ManSlot(own)?.ItemWasRecieved(); // frees its row in the deliveries list
          UnityEngine.Object.Destroy(own.gameObject); // and its egg with it
        }
        foreach (var egg in UnityEngine.Object.FindObjectsByType<HatchingScript>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
          if (egg != null && egg.GetComponentInParent<DeliveryMan>() == null) UnityEngine.Object.Destroy(egg.gameObject); // loose ones; carried ones went with their man
        holder.NotificationCheck();
        holder.SortSlots();
      }

      float now = Time.unscaledTime;
      var seen = new HashSet<int>();
      foreach (var d in u.Deliveries)
      {
        seen.Add(d.Key);
        AnimalPurchaseData data = d.Purchase >= 0 && d.Purchase < purchases.Count ? purchases[d.Purchase] : null;
        if (data == null) continue;
        if (!Men.TryGetValue(d.Key, out DeliveryMan man) || man == null)
        {
          if (d.GoAway) continue; // already on its way out: nothing to show
          man = SpawnDelivery(m, holder, data, d);
          if (man != null) Men[d.Key] = man;
          continue;
        }
        if (man.goAway) continue;
        if (d.GoAway)
        {
          SendAway(man);
          continue;
        }
        if (Math.Abs(ManTimer(man) - d.Timer) > 0.5f)
        {
          ManTimer(man) = d.Timer;
          man.transform.position = new Vector3(d.X, d.Y, man.transform.position.z);
        }
        // We placed its egg but the host didn't take it (someone else was quicker, or it hadn't arrived there yet): give it back.
        if (EggPlacedAt.TryGetValue(d.Key, out float placed) && now - placed > 3f)
        {
          EggPlacedAt.Remove(d.Key);
          if (data.hatchable && man.GetComponentInChildren<HatchingScript>(true) == null) GiveEgg(man, data, d.Key);
        }
      }
      foreach (int gone in Men.Keys.Where(k => !seen.Contains(k)).ToList())
      {
        if (Men[gone] != null && !Men[gone].goAway) SendAway(Men[gone]); // it walks off and removes itself
        Men.Remove(gone);
        EggPlacedAt.Remove(gone);
      }
      foreach (var stale in DeliveryEggs.Keys.Where(e => e == null).ToList()) DeliveryEggs.Remove(stale);

      var eggsSeen = new HashSet<int>();
      foreach (var e in u.Eggs)
      {
        AnimalPurchaseData data = e.Purchase >= 0 && e.Purchase < purchases.Count ? purchases[e.Purchase] : null;
        if (data == null || data.prefabToSpawn == null) continue;
        eggsSeen.Add(e.Key);
        if (!LooseEggs.TryGetValue(e.Key, out GameObject egg) || egg == null)
        {
          egg = UnityEngine.Object.Instantiate(data.prefabToSpawn, new Vector3(e.X, e.Y, 0f), Quaternion.identity);
          egg.GetComponent<HatchingScript>()?.SetStart(data.hatchTimeInSeconds, data.prefabAnimal); // its look; it hatches on the host only (CopyLock)
          egg.layer = LayerMask.NameToLayer("Default"); // as placed eggs are: not picked up again
          LooseEggs[e.Key] = egg;
          continue;
        }
        Vector3 p = egg.transform.position;
        egg.transform.position = new Vector3(e.X, e.Y, p.z);
      }
      foreach (int gone in LooseEggs.Keys.Where(k => !eggsSeen.Contains(k)).ToList())
      {
        if (LooseEggs[gone] != null) UnityEngine.Object.Destroy(LooseEggs[gone]); // hatched (the animal comes once the host names it)
        LooseEggs.Remove(gone);
      }
    }

    /// <summary>Manager.LoadAnimal, with the host's start, target and timer in place of random ones.</summary>
    private static DeliveryMan SpawnDelivery(Manager m, DeliveryHolder holder, AnimalPurchaseData data, DeliveryState d)
    {
      DeliverUI slot = holder.DeliveryAvailable();
      if (slot == null) { WarnOnce("delivery slots", "The host has more animal deliveries than this game can list; some aren't shown."); return null; }
      var go = UnityEngine.Object.Instantiate(m.prefabDeliveryMan, new Vector3(d.StartX, d.StartY, 0f), Quaternion.identity);
      DeliveryMan man = go.GetComponent<DeliveryMan>();
      if (man == null) { UnityEngine.Object.Destroy(go); slot.ItemWasRecieved(); return null; }
      var target = new Vector2(d.TargetX, d.TargetY);
      man.addTargetPos = target;
      var passback = man.SetupDeliveryMan(d.TimeToArrival, target, data.hatchable, data, slot);
      ManTimer(man) = d.Timer;
      man.transform.position = new Vector3(d.X, d.Y, 0f);
      if (data.hatchable && data.prefabToSpawn != null) PutEgg(passback.parentOb, passback.localPlacePos, data, d.Key);
      return man;
    }

    /// <summary>The egg back in a delivery man's hands, where SetupDeliveryMan puts it.</summary>
    private static void GiveEgg(DeliveryMan man, AnimalPurchaseData data, int key)
    {
      if (man.transform.childCount == 0 || data.prefabToSpawn == null) return;
      Transform parent = man.transform.GetChild(0);
      if (parent.childCount == 0) return;
      PutEgg(parent, parent.GetChild(0).localPosition, data, key);
    }

    private static void PutEgg(Transform parent, Vector3 localPos, AnimalPurchaseData data, int key)
    {
      var egg = UnityEngine.Object.Instantiate(data.prefabToSpawn, parent);
      egg.transform.localPosition = localPos;
      var hatch = egg.GetComponent<HatchingScript>();
      if (hatch == null) return;
      hatch.SetStart(data.hatchTimeInSeconds, data.prefabAnimal);
      DeliveryEggs[hatch] = key;
    }

    private static void SendAway(DeliveryMan man)
    {
      ApplyingDelivery = true;
      try { man.SendAwayDeliveryMan(); }
      finally { ApplyingDelivery = false; }
    }

    /// <summary>On a copy, placing an egg taken from a replayed delivery: the host places its own egg there.</summary>
    internal static void PlaceEggOnCopy(HatchingScript egg)
    {
      if (DeliveryEggs.TryGetValue(egg, out int key))
      {
        DeliveryEggs.Remove(egg);
        EggPlacedAt[key] = Time.unscaledTime;
        Vector3 p = egg.transform.position;
        ActionSync.Queue(new PlayerAction { Kind = ActionKind.PlaceEgg, X = key, X2 = Mathf.RoundToInt(p.x * 100f), Y2 = Mathf.RoundToInt(p.y * 100f) });
      }
      // The host's egg, placed, comes back as a loose egg. (Destroy waits for the end of the frame: SelectNGrab still touches this one.)
      UnityEngine.Object.Destroy(egg.gameObject);
    }

    private static void WarnOnce(string key, string message)
    {
      if (Warned.Add(key)) MelonLogger.Warning(message);
    }
  }

  /// <summary>On a copy: buying, putting down, housing and renaming animals, and placing delivered eggs, go to the host.</summary>
  [HarmonyPatch]
  internal static class AnimalHooks
  {
    private static bool Copy => FarmTransfer.PlayingCopy;

    private static readonly AccessTools.FieldRef<Manager, string> TypedName = AccessTools.FieldRefAccess<Manager, string>("animalName");
    private static readonly AccessTools.FieldRef<Manager, Animal> NamingAnimal = AccessTools.FieldRefAccess<Manager, Animal>("currentAnimal");

    /// <summary>
    /// Host: a hatched animal joins the animal list (what the sync sends) at once, under its species for now,
    /// instead of when the host has typed its name.
    /// </summary>
    [HarmonyPostfix, HarmonyPatch(typeof(Manager), nameof(Manager.RequestAnimalNamePopup))]
    private static void HatchedNamePopup(Manager __instance, Animal data)
    {
      if (TinyMultiplayerMod.Session.State != SessionState.Hosting || data == null || data.animalSlotRef != null || data.data == null) return;
      string species = data.data.name.Replace("a_", "");
      __instance.AddAnimalSlot(data, species.Length > 0 ? char.ToUpperInvariant(species[0]) + species.Substring(1) : "Baby");
    }

    /// <summary>Host: the name typed in the popup goes on the row added above (AddAnimalSlot skips an animal that has one).</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "internalNameConfirm")]
    private static void NameConfirmed(Manager __instance)
    {
      Animal animal = NamingAnimal(__instance);
      string name = TypedName(__instance);
      if (animal == null || animal.animalSlotRef == null || string.IsNullOrEmpty(name)) return;
      animal.playerSetName = name;
      if (animal.animalSlotRef.nameField != null) animal.animalSlotRef.nameField.SetTextWithoutNotify(name);
    }

    /// <summary>One the game would buy goes to the host; one it would refuse runs here (its popup).</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), nameof(Manager.PurchaseAnimal))]
    private static bool PurchaseAnimal(Manager __instance, AnimalPurchaseData data)
    {
      if (!Copy) return true;
      if (data == null) return false;
      if (__instance.GoldCurrency < data.basePurchasePrice) return true;
      var purchases = SaveManager.instance != null ? SaveManager.instance.animalPurchaseDatas : null;
      int index = purchases != null ? purchases.IndexOf(data) : -1;
      if (index >= 0) ActionSync.Queue(new PlayerAction { Kind = ActionKind.BuyAnimal, X = index });
      return false;
    }

    /// <summary>Letting go of a picked-up animal: the host puts it there; the drop still runs here to end the hold.</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Manager), "DropAnimal")]
    private static void DropAnimal(Manager __instance)
    {
      if (!Copy) return;
      int index = AnimalSync.IndexOf(__instance, __instance.heldAnimal);
      if (index < 0) return;
      Vector2 to = __instance.mousePos; // where DropAnimal settles it (and checks the pasture)
      ActionSync.Queue(new PlayerAction { Kind = ActionKind.DropAnimal, X = index, X2 = Mathf.RoundToInt(to.x * 100f), Y2 = Mathf.RoundToInt(to.y * 100f) });
      AnimalSync.SetTarget(index, to);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AnimalHome), nameof(AnimalHome.InteractWithHome))]
    private static bool InteractWithHome(AnimalHome __instance, Animal creature)
    {
      if (!Copy) return true;
      var m = Manager.instance;
      int index = m != null ? AnimalSync.IndexOf(m, creature) : -1;
      Manager.FarmTileData tile = index >= 0 ? HomeTile(m, __instance) : null;
      if (tile != null) ActionSync.Queue(new PlayerAction { Kind = ActionKind.AnimalHome, X = tile.tilePos.x, Y = tile.tilePos.y, X2 = index });
      return false;
    }

    /// <summary>The building tile an animal home sits on (the home is on the building object or under it).</summary>
    private static Manager.FarmTileData HomeTile(Manager m, AnimalHome home)
    {
      Vector3 p = home.transform.position;
      var t = m.GetFarmTileAt(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.y));
      if (t != null && t.buildRef != null && home.transform.IsChildOf(t.buildRef)) return t;
      foreach (var tile in m.tileData)
        if (tile != null && tile.buildRef != null && home.transform.IsChildOf(tile.buildRef)) return tile;
      return null;
    }

    /// <summary>The name box's every change (the game's onValueChanged); the host's names come in with SetTextWithoutNotify, so they don't echo back.</summary>
    [HarmonyPostfix, HarmonyPatch(typeof(Animal), nameof(Animal.ChangeName))]
    private static void ChangeName(Animal __instance)
    {
      if (!Copy) return;
      var m = Manager.instance;
      int index = m != null ? AnimalSync.IndexOf(m, __instance) : -1;
      string name = __instance.playerSetName ?? "";
      if (index >= 0 && name.Length <= AnimalUpdate.MaxName) ActionSync.Queue(new PlayerAction { Kind = ActionKind.RenameAnimal, X = index, Item = name });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(HatchingScript), nameof(HatchingScript.PlaceEgg))]
    private static bool PlaceEgg(HatchingScript __instance)
    {
      if (!Copy) return true;
      AnimalSync.PlaceEggOnCopy(__instance);
      return false;
    }

    private static readonly AccessTools.FieldRef<Animal, Manager> AnimalManager = AccessTools.FieldRefAccess<Animal, Manager>("manager");
    private static readonly AccessTools.FieldRef<Animal, int> FixedCount = AccessTools.FieldRefAccess<Animal, int>("fixedInt");
    private static readonly AccessTools.FieldRef<Animal, int> FrameRate = AccessTools.FieldRefAccess<Animal, int>("frameRate");
    private static readonly AccessTools.FieldRef<Animal, float> NoiseTimer = AccessTools.FieldRefAccess<Animal, float>("animalNoiseTimer");
    private static readonly Action<Animal> NewSoundTimer = AccessTools.MethodDelegate<Action<Animal>>(AccessTools.Method(typeof(Animal), "GetSoundTimer"));

    /// <summary>
    /// On a copy, Animal.FixedUpdate with only its sound part: the same every-frameRate-steps timing, noise
    /// timer and AnimalSoundPlay, without HungerTracker (the host's hunger comes with the animal sync) and
    /// AnimalItemProduction (the host's animals make the items, which come with the item sync).
    /// </summary>
    [HarmonyPrefix, HarmonyPatch(typeof(Animal), "FixedUpdate")]
    private static bool FixedUpdate(Animal __instance)
    {
      if (!Copy) return true;
      Manager m = AnimalManager(__instance);
      if (m == null || !m.Started) return false;
      int every = FrameRate(__instance);
      if (++FixedCount(__instance) < every) return false;
      FixedCount(__instance) = 0;
      NoiseTimer(__instance) -= Time.deltaTime * every;
      if (NoiseTimer(__instance) <= 0f)
      {
        __instance.AnimalSoundPlay();
        NewSoundTimer(__instance);
      }
      return false;
    }

    /// <summary>On a copy a delivery man leaves only when the host's does (taking the egg here doesn't send him off).</summary>
    [HarmonyPrefix, HarmonyPatch(typeof(DeliveryMan), nameof(DeliveryMan.SendAwayDeliveryMan))]
    private static bool SendAway() => !Copy || AnimalSync.ApplyingDelivery;
  }
}
