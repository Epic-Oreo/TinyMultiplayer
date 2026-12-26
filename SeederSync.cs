using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// The auto seeder's seed, tiles and drone. The host's go out as text fields of its building contents. On a copy
  /// the seeder never plants or spends: its Update only runs for edit mode's clicks, and what those change goes to
  /// the host. Tile edits also show here at once; the host's own list waits until the player stops for a moment.
  /// </summary>
  internal static class SeederSync
  {
    private const float EditQuietSeconds = 1.5f; // longer than a building tick, so the host's answer includes the last edit

    private sealed class State
    {
      public string Waiting;           // the host's tiles, held back while this player edits
      public float EditedAt = -100f;
      public string DroneText = "";
      public bool DroneOut, DroneHome;
      public Vector3 From, To, Now;    // x, y, height above the ground (part of y)
      public float Glide;
    }

    private static readonly ConditionalWeakTable<AutoSeeder, State> States = new ConditionalWeakTable<AutoSeeder, State>();
    private static State Of(AutoSeeder s) => States.GetOrCreateValue(s);

    private static readonly AccessTools.FieldRef<AutoSeeder, List<Manager.FarmTileData>> TileDatas = AccessTools.FieldRefAccess<AutoSeeder, List<Manager.FarmTileData>>("tilePositions");
    private static readonly AccessTools.FieldRef<AutoSeeder, bool> EditMode = AccessTools.FieldRefAccess<AutoSeeder, bool>("editMode");
    private static readonly AccessTools.FieldRef<AutoSeeder, bool> EditStarted = AccessTools.FieldRefAccess<AutoSeeder, bool>("checkedAllSeederTiles");
    private static readonly AccessTools.FieldRef<AutoSeeder, bool> DragStarted = AccessTools.FieldRefAccess<AutoSeeder, bool>("firstTileAutoSeederCheck");
    private static readonly AccessTools.FieldRef<AutoSeeder, bool> DragAdds = AccessTools.FieldRefAccess<AutoSeeder, bool>("forceBuy");
    private static readonly AccessTools.FieldRef<AutoSeeder, bool> InBox = AccessTools.FieldRefAccess<AutoSeeder, bool>("backInBox");
    private static readonly AccessTools.FieldRef<AutoSeeder, float> Height = AccessTools.FieldRefAccess<AutoSeeder, float>("springHeight");
    private static readonly AccessTools.FieldRef<AutoSeeder, Transform> Drone = AccessTools.FieldRefAccess<AutoSeeder, Transform>("droneTransform");
    private static readonly AccessTools.FieldRef<AutoSeeder, UnityEngine.Rendering.SortingGroup> DroneGroup = AccessTools.FieldRefAccess<AutoSeeder, UnityEngine.Rendering.SortingGroup>("droneGroup");
    private static readonly Action<AutoSeeder> StopEditMode = AccessTools.MethodDelegate<Action<AutoSeeder>>(AccessTools.Method(typeof(AutoSeeder), "StopEditMode"));
    private static readonly Action<AutoSeeder> CheckPause = AccessTools.MethodDelegate<Action<AutoSeeder>>(AccessTools.Method(typeof(AutoSeeder), "CheckPause"));
    private static readonly Action<AutoSeeder, Vector2Int> EditTile = AccessTools.MethodDelegate<Action<AutoSeeder, Vector2Int>>(AccessTools.Method(typeof(AutoSeeder), "InternalEditTileCheck"));
    private static readonly Action<AutoSeeder, Vector2Int, Manager.FarmTileData> AddTile = AccessTools.MethodDelegate<Action<AutoSeeder, Vector2Int, Manager.FarmTileData>>(AccessTools.Method(typeof(AutoSeeder), "AddTile"));

    // ================================ building contents (BuildingFields) ================================

    public static IEnumerable<SpecialBuildings.TextField> TextFields()
    {
      yield return new SpecialBuildings.TextField { Name = "seed", Get = b => ((AutoSeeder)b).seedToPlant != null ? ((AutoSeeder)b).seedToPlant.Id : "", Set = SetSeed };
      yield return new SpecialBuildings.TextField { Name = "tiles", Get = b => TilesText((AutoSeeder)b), Set = SetTiles };
      yield return new SpecialBuildings.TextField { Name = "drone", Get = b => DroneText((AutoSeeder)b), Set = SetDrone };
    }

    /// <summary>The seed, if it's one this game's seeders can pick.</summary>
    private static bool ChooseSeed(AutoSeeder s, string id)
    {
      int i = Manager.instance.AvailableSeeds.FindIndex(x => x != null && x.itemRef != null && x.itemRef.Id == id);
      if (i < 0) return false;
      s.currentIndex = i; // as the seed grid does; the list's order differs between games, so seeds travel by id
      s.SelectAnotherSeed(0);
      return true;
    }

    private static bool _fromHost; // a seed being put in from the host isn't this player's choice

    private static bool SetSeed(MonoBehaviour b, string id, Func<string, Item> itemById)
    {
      if (id.Length == 0) return true;
      _fromHost = true;
      try { return ChooseSeed((AutoSeeder)b, id); }
      finally { _fromHost = false; }
    }

    private static string TilesText(AutoSeeder s)
    {
      if (FarmTransfer.PlayingCopy && Of(s).Waiting != null) return Of(s).Waiting; // so a newer list from the host replaces the waiting one
      return s.tilesUnlocked.ToString(CultureInfo.InvariantCulture) + "|" + SeederCodec.Encode((s.CurrentlySelectedTiles ?? new List<Vector2Int>()).Select(t => new KeyValuePair<int, int>(t.x, t.y)));
    }

    private static bool SetTiles(MonoBehaviour b, string text, Func<string, Item> itemById)
    {
      Of((AutoSeeder)b).Waiting = text;
      ShowWaitingTiles((AutoSeeder)b);
      return true;
    }

    private static void ShowWaitingTiles(AutoSeeder s)
    {
      State st = Of(s);
      if (st.Waiting == null || Time.unscaledTime - st.EditedAt < EditQuietSeconds) return;
      string[] parts = st.Waiting.Split('|');
      st.Waiting = null;
      var m = Manager.instance;
      if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int unlocked)
          || !SeederCodec.TryDecode(parts[1], out var tiles)) return;
      s.tilesUnlocked = unlocked;
      s.tileNumberText.SetText(unlocked.ToString(CultureInfo.InvariantCulture));
      s.homePos = (Vector2Int)m.farmTilemap.WorldToCell(s.transform.position);
      s.SetAutoSeederSelectedArea(new List<Vector2Int>()); // also marks them loaded, so a new seeder's Start keeps them. A new list: the old one may be this player's copied tiles
      TileDatas(s).Clear();
      s.selectedTileTilemap.ClearAllTiles();
      foreach (var t in tiles)
      {
        var data = m.GetFarmTileAt(t.Key, t.Value);
        if (data != null) AddTile(s, new Vector2Int(t.Key, t.Value), data);
      }
    }

    /// <summary>The pause box, after the host's values were written.</summary>
    public static void Refresh(AutoSeeder s)
    {
      if (s.manager != null) CheckPause(s); // else its Start does it
    }

    // ---------------- drone: "x,y,height" in 1/100 tiles, "" in its box ----------------

    private static string DroneText(AutoSeeder s)
    {
      if (FarmTransfer.PlayingCopy) return Of(s).DroneText;
      Transform d = Drone(s);
      if (InBox(s) || d == null || !d.gameObject.activeSelf) return "";
      return string.Join(",", new[] { d.position.x, d.position.y, Height(s) }.Select(v => Mathf.RoundToInt(v * 100f).ToString(CultureInfo.InvariantCulture)));
    }

    private static bool SetDrone(MonoBehaviour b, string text, Func<string, Item> itemById)
    {
      var s = (AutoSeeder)b;
      State st = Of(s);
      Vector3 home = s.transform.position;
      home.z = 0f;
      st.DroneText = text;
      st.DroneHome = text.Length == 0;
      if (st.DroneHome)
      {
        if (!st.DroneOut) return true;
        st.To = home;
      }
      else
      {
        int[] v = text.Split(',').Select(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0).ToArray();
        if (v.Length != 3) return true;
        st.To = new Vector3(v[0], v[1], v[2]) / 100f;
        if (!st.DroneOut) st.Now = home;
        st.DroneOut = true;
        ShowDrone(s, true); // each time: a new seeder's Start puts the drone's pictures back in the box
      }
      st.From = st.Now;
      st.Glide = 0f;
      return true;
    }

    /// <summary>The pictures ExitTheBox / ReturnedToBox and MoveDrone switch. No drone sound on copies.</summary>
    private static void ShowDrone(AutoSeeder s, bool isOut)
    {
      s.thisRend.sprite = isOut ? s.autoSeederOutside : s.autoSeederInside;
      s.coverObject.SetActive(!isOut);
      Drone(s).gameObject.SetActive(isOut);
      DroneGroup(s).sortingLayerName = isOut ? "Hovering" : "Default";
      foreach (var part in s.droneParts) part.maskInteraction = isOut ? SpriteMaskInteraction.None : SpriteMaskInteraction.VisibleInsideMask;
    }

    /// <summary>Glides to the host's last position in the second until the next one.</summary>
    private static void MoveDrone(AutoSeeder s)
    {
      State st = Of(s);
      if (!st.DroneOut) return;
      st.Glide += Time.unscaledDeltaTime;
      st.Now = Vector3.Lerp(st.From, st.To, st.Glide);
      Drone(s).position = new Vector3(st.Now.x, st.Now.y, 0f);
      if (Drone(s).childCount > 0) Drone(s).GetChild(0).position = new Vector3(st.Now.x, st.Now.y - st.Now.z, 0f); // its shadow
      if (!st.DroneHome || st.Glide < 1f) return;
      st.DroneOut = false;
      ShowDrone(s, false);
    }

    // ================================ client ================================

    private static AutoSeeder _editing;

    /// <summary>Every frame on a copy: if the host sold the seeder this player was editing, the edit mode ends with it (it blocks the farm's clicks).</summary>
    public static void ClientTick(Manager m)
    {
      if (m == null || !m.editingAnAutoSeeder || ReferenceEquals(_editing, null) || _editing != null) return;
      _editing = null;
      m.editingAnAutoSeeder = false;
      m.autoSeederEditActive = false;
      m.multiSelectedProductionBuildingTilemap.ClearAllTiles();
      m.EnableAutoSeederEditTopUI(null, false);
    }

    private static void Queue(AutoSeeder s, PlayerAction a)
    {
      Vector3 p = s.transform.position;
      if (BuildingMenus.TileOf(Manager.instance, s, Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.y), out a.X, out a.Y)) ActionSync.Queue(a);
    }

    private static void QueueEdit(AutoSeeder s, PlayerAction a)
    {
      Of(s).EditedAt = Time.unscaledTime;
      Queue(s, a);
    }

    [HarmonyPatch(typeof(AutoSeeder))]
    private static class Hooks
    {
      private static bool Copy => FarmTransfer.PlayingCopy;
      private static bool _inSelectTile;

      /// <summary>On a copy the original only runs in edit mode, where it does nothing but read the clicks.</summary>
      [HarmonyPrefix, HarmonyPatch("Update")]
      private static bool Update(AutoSeeder __instance)
      {
        if (!Copy) return true;
        MoveDrone(__instance);
        ShowWaitingTiles(__instance);
        if (EditMode(__instance)) { _editing = __instance; return true; }
        if (EditStarted(__instance))
        {
          EditStarted(__instance) = false;
          StopEditMode(__instance);
        }
        return false;
      }

      [HarmonyPostfix, HarmonyPatch(nameof(AutoSeeder.SelectAnotherSeed))]
      private static void SelectAnotherSeed(AutoSeeder __instance)
      {
        // The game calls this itself when a seeder is placed or loaded: only a choice in its open menu counts.
        if (Copy && !_fromHost && __instance.UICanvas.activeSelf) BuildingMenus.MarkDirty(__instance);
      }

      /// <summary>Edit mode adds a tile: here at once (with its price, if there's no room left), and on the host.</summary>
      [HarmonyPrefix, HarmonyPatch("SelectTile")]
      private static void SelectTile(AutoSeeder __instance, Vector2Int tileSelected, Manager.FarmTileData tile, bool shouldBuyAdditional)
      {
        if (!Copy) return;
        _inSelectTile = true;
        if (tile.locked) return; // the original refuses it with its popup
        QueueEdit(__instance, new PlayerAction { Kind = ActionKind.SeederTile, X2 = tileSelected.x, Y2 = tileSelected.y, Flag = true,
          Item = shouldBuyAdditional ? __instance.tilesUnlocked.ToString(CultureInfo.InvariantCulture) : "" });
      }

      [HarmonyFinalizer, HarmonyPatch("SelectTile")]
      private static void SelectTileDone() => _inSelectTile = false;

      [HarmonyPrefix, HarmonyPatch("InternalEditTileCheck")]
      private static void EditTileBefore(AutoSeeder __instance, Vector2Int tileSelected, out bool __state) =>
        __state = Copy && __instance.CurrentlySelectedTiles.Contains(tileSelected);

      [HarmonyPostfix, HarmonyPatch("InternalEditTileCheck")]
      private static void EditTileAfter(AutoSeeder __instance, Vector2Int tileSelected, bool __state)
      {
        if (__state && !__instance.CurrentlySelectedTiles.Contains(tileSelected))
          QueueEdit(__instance, new PlayerAction { Kind = ActionKind.SeederTile, X2 = tileSelected.x, Y2 = tileSelected.y });
      }

      /// <summary>The upgrade button: only the host pays and counts, so a double click names the same count twice and buys once.</summary>
      [HarmonyPrefix, HarmonyPatch(nameof(AutoSeeder.UpgradeSeeder))]
      private static bool UpgradeSeeder(AutoSeeder __instance)
      {
        if (!Copy || _inSelectTile || Manager.instance.GoldCurrency < AutoSeeder.upgradeCost) return true; // too little gold: the original's popup
        Queue(__instance, new PlayerAction { Kind = ActionKind.SeederUpgrade, X2 = __instance.tilesUnlocked });
        return false;
      }

      [HarmonyPrefix, HarmonyPatch(nameof(AutoSeeder.PasteTargetedTiles))]
      private static bool Paste(AutoSeeder __instance)
      {
        var copied = AutoSeeder.copiedSelectedTiles;
        if (!Copy || copied == null || copied.Count == 0) return true;
        if (copied.Count > SeederCodec.MaxTiles) return false;
        if (Manager.instance.GoldCurrency < PasteCost(__instance, copied.Count)) return true; // the original's popup
        QueueEdit(__instance, new PlayerAction { Kind = ActionKind.SeederPaste,
          Item = SeederCodec.Encode(copied.Select(t => new KeyValuePair<int, int>(t.x - AutoSeeder.copiedHomePos.x, t.y - AutoSeeder.copiedHomePos.y))) });
        return true;
      }
    }

    private static int PasteCost(AutoSeeder s, int tiles) => Mathf.Max(0, tiles - s.tilesUnlocked) * AutoSeeder.upgradeCost;

    // ================================ host ================================

    private static AutoSeeder SeederOn(Manager.FarmTileData tile) => tile.buildRef != null ? tile.buildRef.GetComponent<AutoSeeder>() : null;

    /// <summary>A joiner's menu: pause and seed.</summary>
    public static void ApplyMenu(AutoSeeder s, PlayerAction a)
    {
      if (s.paused != a.Flag) s.PauseAutoSeeder();
      if (a.Recipe.Length > 0 && (s.seedToPlant == null || s.seedToPlant.Id != a.Recipe) && !ChooseSeed(s, a.Recipe)) WorldSync.ResendBuildings();
    }

    /// <summary>
    /// A joiner's tile edit, upgrade or paste, done with the game's own methods once it's allowed. The joiner's copy
    /// already shows its edits, so a refused one gets the host's state again.
    /// </summary>
    public static void Apply(Manager m, Manager.FarmTileData seederTile, PlayerAction a)
    {
      var s = SeederOn(seederTile);
      if (s == null) return;
      bool done = a.Kind == ActionKind.SeederTile ? EditOne(m, s, a) : a.Kind == ActionKind.SeederPaste ? Paste(m, s, a.Item) : Upgrade(m, s, a.X2);
      if (!done) WorldSync.ResendBuildings();
    }

    private static bool Upgrade(Manager m, AutoSeeder s, int seen)
    {
      if (s.tilesUnlocked != seen || m.GoldCurrency < AutoSeeder.upgradeCost) return false;
      s.UpgradeSeeder();
      return true;
    }

    private static bool EditOne(Manager m, AutoSeeder s, PlayerAction a)
    {
      var pos = new Vector2Int(a.X2, a.Y2);
      var tile = m.GetFarmTileAt(pos.x, pos.y);
      if (tile == null || pos == s.homePos) return false;
      if (s.CurrentlySelectedTiles.Contains(pos) == a.Flag) return true; // already so
      if (a.Flag)
      {
        int? seen = int.TryParse(a.Item, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : (int?)null;
        if (tile.locked || !SeederCodec.MayAdd(TileDatas(s).Count, s.tilesUnlocked, seen, m.GoldCurrency, AutoSeeder.upgradeCost)) return false;
      }
      bool started = DragStarted(s), adds = DragAdds(s); // the host may be dragging in this seeder itself
      DragStarted(s) = true;
      DragAdds(s) = a.Flag;
      try { EditTile(s, pos); }
      finally { DragStarted(s) = started; DragAdds(s) = adds; }
      return s.CurrentlySelectedTiles.Contains(pos) == a.Flag;
    }

    /// <summary>Tiles that aren't bought land here are left out (and not paid for): the game's paste doesn't check, its edit mode does.</summary>
    private static bool Paste(Manager m, AutoSeeder s, string text)
    {
      if (!SeederCodec.TryDecode(text, out var offsets) || !offsets.Contains(new KeyValuePair<int, int>(0, 0))) return false; // the seeder's own tile is always in its list
      var tiles = new List<Vector2Int>();
      foreach (var o in offsets)
      {
        long x = (long)s.homePos.x + o.Key, y = (long)s.homePos.y + o.Value;
        if (x != (int)x || y != (int)y) return false;
        var tile = m.GetFarmTileAt((int)x, (int)y);
        if (tile != null && !tile.locked) tiles.Add(new Vector2Int((int)x, (int)y));
      }
      if (tiles.Count == 0 || m.GoldCurrency < PasteCost(s, tiles.Count)) return false;
      var copied = AutoSeeder.copiedSelectedTiles;
      var copiedHome = AutoSeeder.copiedHomePos;
      AutoSeeder.copiedSelectedTiles = tiles;
      AutoSeeder.copiedHomePos = s.homePos;
      try { s.PasteTargetedTiles(); }
      finally { AutoSeeder.copiedSelectedTiles = copied; AutoSeeder.copiedHomePos = copiedHome; } // the host's own copy
      return tiles.Count == offsets.Count;
    }
  }
}
