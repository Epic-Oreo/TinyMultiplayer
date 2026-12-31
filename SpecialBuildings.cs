using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// The buildings BuildingFields' generic fields don't cover: compost heap, fish trap, person creator
  /// and the beehive's honey frames. On a copy their own simulation is held back (it would fill, finish
  /// or spawn things on its own clock) and the host's state is shown instead: extra fields for
  /// BuildingFields (some as text built here), a redraw after they change, and their menu buttons as
  /// BuildingMenu actions for the host.
  /// </summary>
  internal static class SpecialBuildings
  {
    /// <summary>Plain fields, "Type.field", synced like BuildingFields' generic ones.</summary>
    public static readonly string[] Fields =
    {
      "CompostHeap.waitingForItems", "CompostHeap.compostType", "CompostHeap.totalItemNumberNeeded",
      "CompostHeap.produceTimer", "CompostHeap.typeStarted", "CompostHeap.progressMax",
      "FishTrap.filled", "FishTrap.pickedFishIndex",
      "PersonCreator.lockedIn", "PersonCreator.currentGuyIndex", "PersonCreator.requiredResourceAmount",
      "PersonCreator.leftSideNeeded", "PersonCreator.rightSideNeeded",
    };

    /// <summary>A value that isn't one field: read as text, written back from text (false = an item this game doesn't know).</summary>
    public sealed class TextField
    {
      public string Name;
      public Func<MonoBehaviour, string> Get;
      public Func<MonoBehaviour, string, Func<string, Item>, bool> Set;
    }

    public static IEnumerable<TextField> TextFieldsFor(Type type)
    {
      if (type == typeof(CompostHeap))
        yield return new TextField
        {
          Name = "itemsAdded",
          Get = b => Stacks(((CompostHeap)b).itemsAdded),
          Set = (b, text, itemById) => SetStacks(((CompostHeap)b).itemsAdded, text, itemById),
        };
      else if (type == typeof(PersonCreator))
      {
        yield return new TextField
        {
          Name = "left",
          Get = b => Stacks(new[] { ((PersonCreator)b).leftSideRequirement }),
          Set = (b, text, itemById) => SetStack(((PersonCreator)b).leftSideRequirement, text, itemById),
        };
        yield return new TextField
        {
          Name = "right",
          Get = b => Stacks(new[] { ((PersonCreator)b).rightSideRequirement }),
          Set = (b, text, itemById) => SetStack(((PersonCreator)b).rightSideRequirement, text, itemById),
        };
        yield return new TextField { Name = "stage", Get = b => CreatorStage((PersonCreator)b), Set = (b, text, _) => SetCreatorStage((PersonCreator)b, text) };
      }
      else if (type == typeof(AutoSeeder))
        foreach (var f in SeederSync.TextFields()) yield return f;
      else if (type == typeof(Beehive))
      {
        yield return new TextField { Name = "frames", Get = b => Frames((Beehive)b), Set = (b, text, _) => SetFrames((Beehive)b, text) };
        yield return new TextField
        {
          Name = "ready",
          Get = b => string.Join(",", ((Beehive)b).honeyItemsReadyForHarvest.Where(i => i != null).Select(i => i.Id)),
          Set = (b, text, itemById) => SetReady((Beehive)b, text, itemById),
        };
      }
    }

    // ---------------- stacks: "id*amount,id*amount" ----------------

    private static string Stacks(IEnumerable<Manager.InventoryItem> stacks) =>
      string.Join(",", stacks.Where(s => s != null && s.itemRef != null && s.amountInStack > 0)
        .Select(s => s.itemRef.Id + "*" + s.amountInStack.ToString(CultureInfo.InvariantCulture)));

    private static bool TryStacks(string text, Func<string, Item> itemById, out List<Manager.InventoryItem> stacks)
    {
      stacks = new List<Manager.InventoryItem>();
      if (text.Length == 0) return true;
      foreach (string part in text.Split(','))
      {
        int star = part.LastIndexOf('*');
        if (star <= 0 || !int.TryParse(part.Substring(star + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n <= 0) return false;
        Item item = itemById(part.Substring(0, star));
        if (item == null) return false;
        stacks.Add(new Manager.InventoryItem { itemRef = item, amountInStack = n });
      }
      return true;
    }

    private static bool SetStacks(List<Manager.InventoryItem> list, string text, Func<string, Item> itemById)
    {
      if (list == null || !TryStacks(text, itemById, out var stacks)) return false;
      list.Clear();
      list.AddRange(stacks);
      return true;
    }

    /// <summary>In place: the person creator keeps these objects (its requests point at them).</summary>
    private static bool SetStack(Manager.InventoryItem stack, string text, Func<string, Item> itemById)
    {
      if (stack == null || !TryStacks(text, itemById, out var stacks) || stacks.Count > 1) return false;
      if (stacks.Count == 0) stack.amountInStack = 0; // the game keeps the item type of an empty side
      else { stack.itemRef = stacks[0].itemRef; stack.amountInStack = stacks[0].amountInStack; }
      return true;
    }

    // ---------------- beehive: "inUse|progress|pollenType;…" for the frames of its level ----------------

    private static List<Beehive.HoneyFrame> FramesOf(Beehive hive) =>
      hive.honeyFrames != null && hive.Lvl >= 0 && hive.Lvl < hive.honeyFrames.Count && hive.honeyFrames[hive.Lvl] != null
        ? hive.honeyFrames[hive.Lvl].frames : null;

    private static string Frames(Beehive hive)
    {
      var frames = FramesOf(hive);
      if (frames == null) return "";
      return string.Join(";", frames.Select(f => f == null ? "0|0|-1" :
        // As the save keeps them: a frame sliding back after its honey is done counts as free.
        $"{((!f.slidebackInProgress && f.currentlyInUse) ? 1 : 0)}|{f.honeyProgress.ToString("R", CultureInfo.InvariantCulture)}|{(f.honeyToProduce != null ? (int)f.honeyToProduce.type : -1)}"));
    }

    private static bool SetFrames(Beehive hive, string text)
    {
      var frames = FramesOf(hive);
      if (frames == null) return true;
      string[] parts = text.Length == 0 ? new string[0] : text.Split(';');
      for (int i = 0; i < parts.Length && i < frames.Count; i++)
      {
        var f = frames[i];
        string[] v = parts[i].Split('|');
        if (f == null || v.Length != 3 || !float.TryParse(v[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float progress)
            || !int.TryParse(v[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int type)) continue;
        f.currentlyInUse = v[0] == "1";
        f.honeyProgress = Mathf.Clamp01(progress);
        var prefab = type < 0 ? null : hive.honeyPrefabs.FirstOrDefault(p => p != null && (int)p.type == type);
        if (prefab != null) f.honeyToProduce = prefab;
        if (f.honeyImage != null)
        {
          if (prefab != null && prefab.honeyFrameSprite != null) f.honeyImage.sprite = prefab.honeyFrameSprite;
          f.honeyImage.fillAmount = f.currentlyInUse ? f.honeyProgress : 0f;
        }
      }
      return true;
    }

    private static readonly AccessTools.FieldRef<Beehive, bool> HiveFilled = AccessTools.FieldRefAccess<Beehive, bool>("filled");
    private static readonly AccessTools.FieldRef<Beehive, UnityEngine.UI.Image> HivePopup = AccessTools.FieldRefAccess<Beehive, UnityEngine.UI.Image>("popupDisplay");
    private static readonly Action<Beehive> HiveCheckFilled = AccessTools.MethodDelegate<Action<Beehive>>(AccessTools.Method(typeof(Beehive), "CheckFilled"));

    private static bool SetReady(Beehive hive, string text, Func<string, Item> itemById)
    {
      var items = new List<Item>();
      if (text.Length > 0)
        foreach (string id in text.Split(','))
        {
          Item item = itemById(id);
          if (item == null) return false;
          items.Add(item);
        }
      hive.honeyItemsReadyForHarvest.Clear();
      hive.honeyItemsReadyForHarvest.AddRange(items);
      HiveFilled(hive) = items.Count > 0;
      if (items.Count > 0 && HivePopup(hive) != null)
      {
        Item last = items[items.Count - 1];
        HivePopup(hive).sprite = last.displaySpriteUI != null ? last.displaySpriteUI : last.displaySprite;
      }
      HiveCheckFilled(hive); // the popup above the hive
      return true;
    }

    // ---------------- redraw after the host's values were written ----------------

    private static readonly AccessTools.FieldRef<CompostHeap, int> CompostIndex = AccessTools.FieldRefAccess<CompostHeap, int>("currentIndex");
    private static readonly AccessTools.FieldRef<CompostHeap, bool> CompostSetFill = AccessTools.FieldRefAccess<CompostHeap, bool>("setfill");
    private static readonly AccessTools.FieldRef<CompostHeap, bool> CompostAdded = AccessTools.FieldRefAccess<CompostHeap, bool>("addedAnItem");
    private static readonly AccessTools.FieldRef<FishTrap, int> TrapFish = AccessTools.FieldRefAccess<FishTrap, int>("pickedFishIndex");
    private static readonly AccessTools.FieldRef<FishTrap, float> TrapTimer = AccessTools.FieldRefAccess<FishTrap, float>("catchTimer");
    private static readonly AccessTools.FieldRef<FishTrap, UnityEngine.UI.Image> TrapIcon = AccessTools.FieldRefAccess<FishTrap, UnityEngine.UI.Image>("popupIcon");
    private static readonly AccessTools.FieldRef<PersonCreator, int> CreatorIndex = AccessTools.FieldRefAccess<PersonCreator, int>("currentGuyIndex");
    private static readonly Action<PersonCreator> CreatorCheckLockedIn = AccessTools.MethodDelegate<Action<PersonCreator>>(AccessTools.Method(typeof(PersonCreator), "CheckLockedIn"));

    /// <summary>True when the component is one of these (then BuildingFields doesn't redraw it its generic way).</summary>
    public static bool Refresh(MonoBehaviour comp)
    {
      switch (comp)
      {
        case CompostHeap c: RefreshCompost(c); return true;
        case FishTrap t:
          int i = TrapFish(t);
          if (i >= 0 && i < t.fishItemsToProduce.Count && TrapIcon(t) != null)
          {
            Item fish = t.fishItemsToProduce[i]?.GetComponent<ItemRef>()?.itemRef;
            if (fish != null) TrapIcon(t).sprite = fish.displaySpriteUI != null ? fish.displaySpriteUI : fish.displaySprite;
          }
          return true; // its Update shows or hides the popup from "filled"
        case PersonCreator p: RefreshCreator(p); return true;
        case AutoSeeder s: SeederSync.Refresh(s); return true;
        case Beehive _: return true; // drawn in SetFrames/SetReady; level changes by BeehiveButtons.Redraw
        default: return false;
      }
    }

    private static void RefreshCompost(CompostHeap c)
    {
      if (c.compostType >= 0 && c.compostType < c.neededItemsPerCompostBag.Count) CompostIndex(c) = c.compostType;
      c.SelectNextOutput(0); // the recipe shown
      bool producing = c.myRef != null && c.myRef.isProducing, busy = c.waitingForItems || producing;
      if (c.progressHolder != null) c.progressHolder.SetActive(busy);
      if (busy && c.normalUI != null) c.normalUI.SetActive(false);
      if (c.lockinButton != null) c.lockinButton.SetActive(!busy);
      CompostSetFill(c) = false; // its Update sets the progress picture up again
      // The heap's picture, as its Update picks it from how full it is.
      var sprites = c.compostHeapSprites;
      if (c.spriteRenderer == null || sprites == null || sprites.Count < 2) return;
      int total = c.itemsAdded.Sum(s => s != null ? s.amountInStack : 0);
      if (!busy || total == 0) c.spriteRenderer.sprite = sprites[0];
      else if (producing || total >= c.totalItemNumberNeeded) c.spriteRenderer.sprite = sprites[sprites.Count - 1];
      else if (total == 1) c.spriteRenderer.sprite = sprites[1];
      else c.spriteRenderer.sprite = sprites[(int)Mathf.Lerp(1f, sprites.Count - 2, (float)total / Mathf.Max(1, c.totalItemNumberNeeded))];
    }

    private static void RefreshCreator(PersonCreator p)
    {
      int i = CreatorIndex(p);
      if (i >= 0 && i < p.allTypesOfGuys.Count) p.currentGuyType = p.allTypesOfGuys[i];
      p.SelectedGuyType = p.lockedIn ? p.currentGuyType : null;
      p.DisplayGuyInfo();
      CreatorCheckLockedIn(p);
      if (p.lockedIn) return;
      // What LockIn hides when unlocking.
      foreach (var o in new[] { p.leftProgressText?.gameObject, p.leftCheckMark, p.rightProgressText?.gameObject, p.rightProgressShadowText?.gameObject, p.rightCheckMark })
        if (o != null && o.activeSelf) o.SetActive(false);
    }

    // ---------------- person creator: "0" idle, "1" making a fella, "2,x" the claw carries it out (x in 1/100) ----------------

    private sealed class ClawState
    {
      public string Text = "0"; // as last heard from the host
      public Manager.SpringValue Swing;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PersonCreator, ClawState> Claws = new System.Runtime.CompilerServices.ConditionalWeakTable<PersonCreator, ClawState>();
    private const float ClawY = 1.1875f, ClawEndX = -1.0625f, ClawSpeed = 0.75f; // PersonCreator.ProductionHandler's

    private static string CreatorStage(PersonCreator p)
    {
      if (FarmTransfer.PlayingCopy) return Claws.GetOrCreateValue(p).Text;
      if (!p.producingLittleGuy) return "0";
      return p.guyCreated ? "2," + Mathf.RoundToInt(p.guyClaw.localPosition.x * 100f).ToString(CultureInfo.InvariantCulture) : "1";
    }

    private static bool SetCreatorStage(PersonCreator p, string text)
    {
      var claw = Claws.GetOrCreateValue(p);
      char was = claw.Text[0], now = text.Length > 0 ? text[0] : '0';
      claw.Text = text.Length > 0 ? text : "0";
      if (now == was) return true; // the claw slides by itself from where it was first seen
      p.spriteRenderer.sprite = now == '1' ? p.filledSprite : now == '2' ? p.outputSprite : p.baseSprite;
      p.steamParticles.SetActive(now == '2');
      p.guyClaw.localPosition = new Vector3(now == '2' && int.TryParse(text.Substring(Math.Min(2, text.Length)), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ? x / 100f : 0f, ClawY, 0f);
      p.clawHead.localRotation = Quaternion.identity;
      claw.Swing = new Manager.SpringValue { stiffness = 85f, damping = 4.75f };
      p.lockInButton.gameObject.SetActive(now == '0');
      p.lockInBackground.gameObject.SetActive(now == '0');
      if (now != '0') foreach (var o in new[] { p.nonLockedParent, p.ejectButton, p.requirementParent }) o.SetActive(false);
      if (now == '2' && Manager.audioManagerSet)
      {
        Manager.audioManager.PlayAudio_SoundEffect(Manager.audioManager.personCreator_Finish, 0.5f, "creator_Finish");
        Manager.audioManager.PlayAudio_SoundEffect(Manager.audioManager.personCreator_Steam, 1.65f, "creator_Steam");
      }
      return true;
    }

    /// <summary>A copy's claw, as ProductionHandler slides and swings it. The fella in it is the host's, moved by the worker sync.</summary>
    private static void SlideClaw(PersonCreator p, ClawState claw)
    {
      Vector3 from = p.guyClaw.localPosition, to = Vector3.MoveTowards(from, new Vector3(ClawEndX, ClawY, 0f), ClawSpeed * Time.deltaTime);
      p.guyClaw.localPosition = to;
      Manager.SpringCalculation(claw.Swing, (from.x - to.x) * 5250f * 1.15f);
      p.clawHead.localRotation = Quaternion.AngleAxis(claw.Swing.currentValue, Vector3.forward);
    }

    // ---------------- menus: joiner → host ----------------

    public static IEnumerable<System.Reflection.MethodBase> MenuButtons()
    {
      yield return AccessTools.Method(typeof(CompostHeap), nameof(CompostHeap.SelectNextOutput));
      yield return AccessTools.Method(typeof(PersonCreator), nameof(PersonCreator.SelectNextGuy));
    }

    /// <summary>Joiner: the building's menu state as a BuildingMenu action (X2 = recipe or fella type, Flag = locked in). False: not one of these.</summary>
    public static bool Describe(MonoBehaviour b, ref PlayerAction a, bool? lockIn = null)
    {
      switch (b)
      {
        case CompostHeap c: a.X2 = c.compostType; a.Flag = lockIn ?? false; return true;
        case PersonCreator p: a.X2 = CreatorIndex(p); a.Flag = lockIn ?? p.lockedIn; return true;
        default: return false;
      }
    }

    /// <summary>Host: puts the joiner's choice in with the buttons' own methods. False: not one of these.</summary>
    public static bool Apply(Transform building, PlayerAction a)
    {
      if (a.Item == nameof(CompostHeap))
      {
        var c = building.GetComponent<CompostHeap>();
        if (c == null || c.waitingForItems || (c.myRef != null && c.myRef.isProducing)) return true; // already started: nothing to choose
        if (a.X2 >= 0 && a.X2 < c.neededItemsPerCompostBag.Count && c.compostType != a.X2) { CompostIndex(c) = a.X2; c.SelectNextOutput(0); }
        if (a.Flag) c.LockIn();
        return true;
      }
      if (a.Item == nameof(PersonCreator))
      {
        var p = building.GetComponent<PersonCreator>();
        if (p == null || p.producingLittleGuy) return true;
        if (!p.lockedIn && a.X2 >= 0 && a.X2 < p.allTypesOfGuys.Count && CreatorIndex(p) != a.X2)
        {
          p.CheckAvailableRecipes();
          CreatorIndex(p) = a.X2;
          p.currentGuyType = p.allTypesOfGuys[a.X2];
          p.DisplayGuyInfo();
        }
        if (a.Flag != p.lockedIn) p.LockIn();
        return true;
      }
      return false;
    }

    /// <summary>Joiner: a lock-in press goes to the host (here it would ask for items, eject them or start things).</summary>
    internal static void QueueLockIn(MonoBehaviour b, bool lockIn)
    {
      var m = Manager.instance;
      Vector3 pos = b.transform.position;
      var a = new PlayerAction { Kind = ActionKind.BuildingMenu, Item = b.GetType().Name };
      Describe(b, ref a, lockIn);
      if (BuildingMenus.TileOf(m, b, Mathf.FloorToInt(pos.x), Mathf.FloorToInt(pos.y), out a.X, out a.Y)) ActionSync.Queue(a);
    }

    // ---------------- holding back the copy's own simulation ----------------

    [HarmonyPatch]
    private static class CopyHooks
    {
      [HarmonyPrefix, HarmonyPatch(typeof(CompostHeap), nameof(CompostHeap.LockIn))]
      private static bool CompostLockIn(CompostHeap __instance)
      {
        if (!FarmTransfer.PlayingCopy) return true;
        QueueLockIn(__instance, true);
        return false;
      }

      [HarmonyPrefix, HarmonyPatch(typeof(PersonCreator), nameof(PersonCreator.LockIn))]
      private static bool CreatorLockIn(PersonCreator __instance)
      {
        if (!FarmTransfer.PlayingCopy) return true;
        QueueLockIn(__instance, !__instance.lockedIn);
        return false;
      }

      /// <summary>The heap counts down with the host's timer but never finishes (spawning compost) or starts by itself.</summary>
      [HarmonyPrefix, HarmonyPatch(typeof(CompostHeap), "Update")]
      private static void CompostUpdate(CompostHeap __instance)
      {
        if (!FarmTransfer.PlayingCopy) return;
        if (__instance.produceTimer < 0.1f) __instance.produceTimer = 0.1f;
        CompostAdded(__instance) = false;
      }

      /// <summary>A joiner's catch goes in the shared journal on the host (the copy isn't saved). Each game spawns its own critters.</summary>
      [HarmonyPostfix, HarmonyPatch(typeof(CreatureSearchManager), nameof(CreatureSearchManager.CatchCreature))]
      private static void CreatureCaught(GameObject creatureOb)
      {
        var data = creatureOb != null ? creatureOb.GetComponent<CreatureLink>()?.CreatureData : null;
        if (FarmTransfer.PlayingCopy && data != null) ActionSync.Queue(new PlayerAction { Kind = ActionKind.CreatureFound, X = data.ID });
      }

      /// <summary>The trap fills when the host's does.</summary>
      [HarmonyPrefix, HarmonyPatch(typeof(FishTrap), "Update")]
      private static void TrapUpdate(FishTrap __instance)
      {
        if (FarmTransfer.PlayingCopy) TrapTimer(__instance) = 0f;
      }

      /// <summary>
      /// No fella is made here: the host's comes with the worker sync, and the machine shows the host's stage meanwhile.
      /// shortcut: the fella is drawn in front of the machine from the start, not coming out of it; send which worker hangs in the claw if that matters.
      /// </summary>
      [HarmonyPrefix, HarmonyPatch(typeof(PersonCreator), "Update")]
      private static bool CreatorUpdate(PersonCreator __instance)
      {
        if (!FarmTransfer.PlayingCopy) return true;
        __instance.producingLittleGuy = false;
        var claw = Claws.GetOrCreateValue(__instance);
        if (claw.Text[0] == '2') SlideClaw(__instance, claw);
        return claw.Text[0] == '0'; // the original's idle part would show the lock-in menu again
      }
    }
  }
}
