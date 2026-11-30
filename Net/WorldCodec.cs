using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TinyMultiplayer.Net
{
  /// <summary>
  /// One farm tile as the host shares it (step 3: soil, floor, building, water, crop, weed). Unity-free so the
  /// self-test can use it; WorldSync.cs reads it from and applies it to the game's FarmTileData.
  /// </summary>
  public struct TileState : IEquatable<TileState>
  {
    /// <summary>The soil layer's BuildingData name (tilled dirt), "" for none.</summary>
    public string Farm;
    /// <summary>The floor layer's and the building layer's BuildingData names, "" for none.</summary>
    public string Floor, Building;
    public bool Watered;
    /// <summary>The crop's PlantData name, "" for none.</summary>
    public string Crop;
    public bool Planted, Harvestable, Marked;
    /// <summary>The growth sprite shown (FarmTileData.lastCropSpriteIndex): a change here is what's worth sending.</summary>
    public sbyte CropStage;
    public byte Produced, Regrowths;
    public float Growth;
    public string Weed;
    public sbyte WeedStage;
    public float WeedGrowth;

    public static readonly TileState Empty = new TileState { Farm = "", Floor = "", Building = "", Crop = "", Weed = "" };

    public bool IsEmpty => string.IsNullOrEmpty(Farm) && string.IsNullOrEmpty(Floor) && string.IsNullOrEmpty(Building)
                           && string.IsNullOrEmpty(Crop) && string.IsNullOrEmpty(Weed) && !Watered;

    /// <summary>Equal when it looks the same: exact growth values aren't compared, only the stage shown.</summary>
    public bool Equals(TileState o) =>
      (Farm ?? "") == (o.Farm ?? "") && (Floor ?? "") == (o.Floor ?? "") && (Building ?? "") == (o.Building ?? "") && Watered == o.Watered && (Crop ?? "") == (o.Crop ?? "") && Planted == o.Planted
      && Harvestable == o.Harvestable && Marked == o.Marked && CropStage == o.CropStage && Produced == o.Produced && Regrowths == o.Regrowths
      && (Weed ?? "") == (o.Weed ?? "") && WeedStage == o.WeedStage;

    public override bool Equals(object obj) => obj is TileState t && Equals(t);
    public override int GetHashCode() => (Farm ?? "").GetHashCode() ^ (Crop ?? "").GetHashCode() * 31 ^ CropStage;

    internal void Write(BinaryWriter w)
    {
      w.Write(Farm ?? ""); w.Write(Floor ?? ""); w.Write(Building ?? ""); w.Write(Watered);
      w.Write(Crop ?? ""); w.Write(Planted); w.Write(Harvestable); w.Write(Marked); w.Write(CropStage); w.Write(Produced); w.Write(Regrowths); w.Write(Growth);
      w.Write(Weed ?? ""); w.Write(WeedStage); w.Write(WeedGrowth);
    }

    internal static TileState Read(BinaryReader r) => new TileState
    {
      Farm = r.ReadString(), Floor = r.ReadString(), Building = r.ReadString(), Watered = r.ReadBoolean(),
      Crop = r.ReadString(), Planted = r.ReadBoolean(), Harvestable = r.ReadBoolean(), Marked = r.ReadBoolean(), CropStage = r.ReadSByte(),
      Produced = r.ReadByte(), Regrowths = r.ReadByte(), Growth = r.ReadSingle(),
      Weed = r.ReadString(), WeedStage = r.ReadSByte(), WeedGrowth = r.ReadSingle(),
    };
  }

  /// <summary>Tile positions as one int key (farm coordinates fit in 16 bits each).</summary>
  public static class TileKey
  {
    public static int Of(int x, int y) => (x << 16) | (y & 0xffff);
    public static int X(int key) => key >> 16;
    public static int Y(int key) => (short)(key & 0xffff);
  }

  /// <summary>The farm state the host shares, read from the game in one go.</summary>
  public sealed class WorldState
  {
    public int Gold;
    /// <summary>Game speed (Time.timeScale, 1-8 from the game's speed button).</summary>
    public float TimeScale = 1f;
    /// <summary>Finished milestones (Manager.progressDatasFinished), in the order they were finished.</summary>
    public List<string> Milestones = new List<string>();
    /// <summary>Manager.WeatherType as an int.</summary>
    public int Weather;
    /// <summary>Time of day: where the day/night animation is, 0..1.</summary>
    public float DayTime;
    public bool Night;
    /// <summary>The workers' task priority (TaskDragListHolder.idList): drag-list ids, first is done first.</summary>
    public List<int> TaskOrder = new List<int>();
    /// <summary>Creatures caught for the journal (FoundCreatureData.ID), in the order they were found.</summary>
    public List<int> Creatures = new List<int>();
    /// <summary>Item id → amount.</summary>
    public Dictionary<string, int> Inventory = new Dictionary<string, int>();
    /// <summary>Non-empty tiles only, by <see cref="TileKey"/>.</summary>
    public Dictionary<int, TileState> Tiles = new Dictionary<int, TileState>();
    /// <summary>Every unlocked (bought) tile, by <see cref="TileKey"/>. Land is only ever bought, never locked again.</summary>
    public HashSet<int> Unlocked = new HashSet<int>();
  }

  /// <summary>One World message: a change list, or one part of a full state.</summary>
  public sealed class WorldUpdate
  {
    public const byte Diff = 0, FullPart = 1, FullLast = 2;

    public byte Kind;
    public int? Gold;
    public float? TimeScale;
    /// <summary>The whole finished-milestone list, when it changed.</summary>
    public List<string> Milestones;
    public int? Weather;
    public float? DayTime;
    public bool? Night;
    /// <summary>The whole task priority, when it changed.</summary>
    public List<int> TaskOrder;
    /// <summary>The whole found-creature list, when it changed.</summary>
    public List<int> Creatures;
    public Dictionary<string, int> Inventory;
    /// <summary>Changed tiles (an empty TileState clears the tile).</summary>
    public List<KeyValuePair<int, TileState>> Tiles = new List<KeyValuePair<int, TileState>>();
    /// <summary>Tiles to unlock (bought land): new ones in a Diff, all of them in a full state's first part.</summary>
    public List<int> Unlocked = new List<int>();

    public bool IsFull => Kind != Diff;
    /// <summary>Most entries in a task order (the game has about ten).</summary>
    public const int MaxTaskOrder = 64;

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(Gold.HasValue);
      if (Gold.HasValue) w.Write(Gold.Value);
      w.Write(TimeScale.HasValue);
      if (TimeScale.HasValue) w.Write(TimeScale.Value);
      w.Write(Milestones != null);
      if (Milestones != null) { w.Write(Milestones.Count); foreach (string id in Milestones) w.Write(id ?? ""); }
      w.Write(Weather.HasValue);
      if (Weather.HasValue) w.Write(Weather.Value);
      w.Write(DayTime.HasValue);
      if (DayTime.HasValue) w.Write(DayTime.Value);
      w.Write(Night.HasValue);
      if (Night.HasValue) w.Write(Night.Value);
      w.Write(TaskOrder != null);
      if (TaskOrder != null) { w.Write(TaskOrder.Count); foreach (int id in TaskOrder) w.Write(id); }
      w.Write(Creatures != null);
      if (Creatures != null) { w.Write(Creatures.Count); foreach (int id in Creatures) w.Write(id); }
      w.Write(Inventory != null);
      if (Inventory != null)
      {
        w.Write(Inventory.Count);
        foreach (var kv in Inventory) { w.Write(kv.Key); w.Write(kv.Value); }
      }
      w.Write(Unlocked.Count);
      foreach (int key in Unlocked) w.Write(key);
      w.Write(Tiles.Count);
      foreach (var kv in Tiles) { w.Write(kv.Key); kv.Value.Write(w); }
      w.Flush();
      return ms.ToArray();
    }

    public static WorldUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      var u = new WorldUpdate { Kind = r.ReadByte() };
      if (u.Kind > FullLast) throw new InvalidDataException("unknown world update kind " + u.Kind);
      if (r.ReadBoolean()) u.Gold = r.ReadInt32();
      if (r.ReadBoolean()) u.TimeScale = r.ReadSingle();
      if (r.ReadBoolean())
      {
        int n = r.ReadInt32();
        if (n < 0 || n > 10000) throw new InvalidDataException("bad milestone count");
        u.Milestones = new List<string>(n);
        for (int i = 0; i < n; i++) u.Milestones.Add(r.ReadString());
      }
      if (r.ReadBoolean()) u.Weather = r.ReadInt32();
      if (r.ReadBoolean()) u.DayTime = r.ReadSingle();
      if (r.ReadBoolean()) u.Night = r.ReadBoolean();
      if (r.ReadBoolean())
      {
        int n = r.ReadInt32();
        if (n < 0 || n > MaxTaskOrder) throw new InvalidDataException("bad task order size");
        u.TaskOrder = new List<int>(n);
        for (int i = 0; i < n; i++) u.TaskOrder.Add(r.ReadInt32());
      }
      if (r.ReadBoolean())
      {
        int n = r.ReadInt32();
        if (n < 0 || n > 10000) throw new InvalidDataException("bad creature count");
        u.Creatures = new List<int>(n);
        for (int i = 0; i < n; i++) u.Creatures.Add(r.ReadInt32());
      }
      if (r.ReadBoolean())
      {
        int n = r.ReadInt32();
        if (n < 0 || n > 100000) throw new InvalidDataException("bad inventory size");
        u.Inventory = new Dictionary<string, int>(n);
        for (int i = 0; i < n; i++) u.Inventory[r.ReadString()] = r.ReadInt32();
      }
      int unlocked = r.ReadInt32();
      if (unlocked < 0 || unlocked > 1000000) throw new InvalidDataException("bad unlocked count");
      for (int i = 0; i < unlocked; i++) u.Unlocked.Add(r.ReadInt32());
      int count = r.ReadInt32();
      if (count < 0 || count > 1000000) throw new InvalidDataException("bad tile count");
      for (int i = 0; i < count; i++)
      {
        int key = r.ReadInt32();
        u.Tiles.Add(new KeyValuePair<int, TileState>(key, TileState.Read(r)));
      }
      return u;
    }
  }

  /// <summary>
  /// Host side: what the clients were last sent, so each tick only sends changes. A full state
  /// (to a client that just loaded, and every so often to everyone, to repair any drift) resets it.
  /// </summary>
  public sealed class WorldBaseline
  {
    /// <summary>Tiles per message, so a big farm's full state stays well under Protocol.MaxFrame.</summary>
    public const int TilesPerPart = 8000;

    private readonly Dictionary<int, TileState> _tiles = new Dictionary<int, TileState>();
    private int? _gold;
    private float? _timeScale;
    private Dictionary<string, int> _inventory;
    private List<string> _milestones;
    private int? _weather;
    private float? _dayTime;
    private bool? _night;
    private List<int> _taskOrder;
    private List<int> _creatures;

    /// <summary>How far (fraction of a day) time of day may drift before it's sent again.</summary>
    public const float DayTimeStep = 0.005f;
    private readonly HashSet<int> _unlocked = new HashSet<int>();

    /// <summary>What changed since the last call (or Full), or null if nothing did.</summary>
    public WorldUpdate Diff(WorldState now)
    {
      var u = new WorldUpdate { Kind = WorldUpdate.Diff };
      if (_gold != now.Gold) u.Gold = now.Gold;
      if (_timeScale != now.TimeScale) u.TimeScale = now.TimeScale;
      if (_milestones == null || !_milestones.SequenceEqual(now.Milestones)) u.Milestones = new List<string>(now.Milestones);
      if (_weather != now.Weather) u.Weather = now.Weather;
      if (_night != now.Night) u.Night = now.Night;
      if (_taskOrder == null || !_taskOrder.SequenceEqual(now.TaskOrder)) u.TaskOrder = new List<int>(now.TaskOrder);
      if (_creatures == null || !_creatures.SequenceEqual(now.Creatures)) u.Creatures = new List<int>(now.Creatures);
      if (!_dayTime.HasValue || DayDistance(_dayTime.Value, now.DayTime) >= DayTimeStep) u.DayTime = now.DayTime;
      if (_inventory == null || !SameInventory(_inventory, now.Inventory)) u.Inventory = new Dictionary<string, int>(now.Inventory);
      foreach (var kv in now.Tiles)
        if (!_tiles.TryGetValue(kv.Key, out var was) || !was.Equals(kv.Value)) u.Tiles.Add(kv);
      foreach (int gone in _tiles.Keys.Where(k => !now.Tiles.ContainsKey(k)).ToList())
        u.Tiles.Add(new KeyValuePair<int, TileState>(gone, TileState.Empty));
      u.Unlocked.AddRange(now.Unlocked.Where(k => !_unlocked.Contains(k)));
      Remember(now);
      // Remember only what went out, so a slowly moving time of day still gets sent once it adds up.
      if (u.DayTime.HasValue) _dayTime = now.DayTime;
      return u.Gold.HasValue || u.TimeScale.HasValue || u.Milestones != null || u.Weather.HasValue || u.DayTime.HasValue || u.Night.HasValue || u.TaskOrder != null || u.Creatures != null || u.Inventory != null || u.Tiles.Count > 0 || u.Unlocked.Count > 0 ? u : null;
    }

    /// <summary>Everything, in parts: the client clears every tile the parts don't list when the last part arrives.</summary>
    public List<WorldUpdate> Full(WorldState now)
    {
      var parts = new List<WorldUpdate>();
      var tiles = now.Tiles.ToList();
      for (int i = 0; i == 0 || i < tiles.Count; i += TilesPerPart)
      {
        var part = new WorldUpdate { Kind = WorldUpdate.FullPart };
        if (i == 0) { part.Gold = now.Gold; part.TimeScale = now.TimeScale; part.Milestones = new List<string>(now.Milestones); part.Weather = now.Weather; part.DayTime = now.DayTime; part.Night = now.Night; part.TaskOrder = new List<int>(now.TaskOrder); part.Creatures = new List<int>(now.Creatures); part.Inventory = new Dictionary<string, int>(now.Inventory); part.Unlocked.AddRange(now.Unlocked); }
        part.Tiles.AddRange(tiles.Skip(i).Take(TilesPerPart));
        parts.Add(part);
      }
      parts[parts.Count - 1].Kind = WorldUpdate.FullLast;
      _dayTime = now.DayTime;
      Remember(now);
      return parts;
    }

    private void Remember(WorldState now)
    {
      _gold = now.Gold;
      _timeScale = now.TimeScale;
      _milestones = new List<string>(now.Milestones);
      _weather = now.Weather;
      _night = now.Night;
      _taskOrder = new List<int>(now.TaskOrder);
      _creatures = new List<int>(now.Creatures);
      _inventory = new Dictionary<string, int>(now.Inventory);
      _tiles.Clear();
      foreach (var kv in now.Tiles) _tiles[kv.Key] = kv.Value;
      _unlocked.UnionWith(now.Unlocked);
    }

    /// <summary>Distance between two times of day on the 0..1 circle (0.99 and 0.01 are 0.02 apart).</summary>
    public static float DayDistance(float a, float b)
    {
      float d = Math.Abs(a - b) % 1f;
      return Math.Min(d, 1f - d);
    }

    private static bool SameInventory(Dictionary<string, int> a, Dictionary<string, int> b) =>
      a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out int n) && n == kv.Value);
  }
}

namespace TinyMultiplayer.Net
{
  /// <summary>How one worker (LittleGuy) looks: where, which way, which animation, which kind.</summary>
  public struct GuyState : IEquatable<GuyState>
  {
    public float X, Y;
    public bool Flipped;
    /// <summary>The Animator's bool parameters, one bit each, in the controller's parameter order.</summary>
    public uint Anim;
    /// <summary>GuyType as an int (for spawning workers the client doesn't have yet).</summary>
    public int Type;

    /// <summary>Equal when it looks the same: moves under 1/100 tile don't count.</summary>
    public bool Equals(GuyState o) =>
      Math.Abs(X - o.X) < 0.01f && Math.Abs(Y - o.Y) < 0.01f && Flipped == o.Flipped && Anim == o.Anim && Type == o.Type;

    public override bool Equals(object obj) => obj is GuyState g && Equals(g);
    public override int GetHashCode() => (int)Anim ^ Type;
  }

  /// <summary>One worker update: how many workers the host has, and the ones that changed (by index in Manager.littleGuys).</summary>
  public sealed class GuyUpdate
  {
    /// <summary>First byte of the message, telling it apart from a WorldUpdate (0-2).</summary>
    public const byte Kind = 3;

    public int Total;
    public List<KeyValuePair<int, GuyState>> Guys = new List<KeyValuePair<int, GuyState>>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(Total);
      w.Write(Guys.Count);
      foreach (var kv in Guys)
      {
        w.Write(kv.Key); w.Write(kv.Value.X); w.Write(kv.Value.Y); w.Write(kv.Value.Flipped); w.Write(kv.Value.Anim); w.Write(kv.Value.Type);
      }
      w.Flush();
      return ms.ToArray();
    }

    public static GuyUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not a worker update");
      var u = new GuyUpdate { Total = r.ReadInt32() };
      int count = r.ReadInt32();
      if (u.Total < 0 || u.Total > 10000 || count < 0 || count > u.Total) throw new InvalidDataException("bad worker count");
      for (int i = 0; i < count; i++)
      {
        int index = r.ReadInt32();
        if (index < 0 || index >= u.Total) throw new InvalidDataException("bad worker index");
        var g = new GuyState { X = r.ReadSingle(), Y = r.ReadSingle(), Flipped = r.ReadBoolean(), Anim = r.ReadUInt32(), Type = r.ReadInt32() };
        u.Guys.Add(new KeyValuePair<int, GuyState>(index, g));
      }
      return u;
    }
  }

  /// <summary>Host side: the workers as last sent, so each tick only sends the ones that changed.</summary>
  public sealed class GuyBaseline
  {
    private readonly List<GuyState> _sent = new List<GuyState>();
    private int _sentTotal = -1;

    /// <summary>The next Diff sends every worker (a client just loaded, or a full resync).</summary>
    public void Forget()
    {
      _sent.Clear();
      _sentTotal = -1;
    }

    /// <summary>Workers that look different from what was last sent, or null if none do.</summary>
    public GuyUpdate Diff(IReadOnlyList<GuyState> now)
    {
      var u = new GuyUpdate { Total = now.Count };
      for (int i = 0; i < now.Count; i++)
      {
        if (i < _sent.Count && _sent[i].Equals(now[i])) continue; // compared with what was sent, so slow drift still gets out
        u.Guys.Add(new KeyValuePair<int, GuyState>(i, now[i]));
        if (i < _sent.Count) _sent[i] = now[i]; else _sent.Add(now[i]);
      }
      if (_sent.Count > now.Count) _sent.RemoveRange(now.Count, _sent.Count - now.Count);
      bool totalChanged = _sentTotal != now.Count;
      _sentTotal = now.Count;
      return u.Guys.Count > 0 || totalChanged ? u : null;
    }
  }
}

namespace TinyMultiplayer.Net
{
  /// <summary>An item in the world: on the ground (world position) or carried by a worker (position relative to it).</summary>
  public struct ItemState : IEquatable<ItemState>
  {
    /// <summary>Item.Id.</summary>
    public string Id;
    /// <summary>Index of the carrying worker in Manager.littleGuys, or -1 on the ground.</summary>
    public int Carrier;
    public float X, Y;

    /// <summary>Equal when it looks the same: moves under 1/100 tile don't count.</summary>
    public bool Equals(ItemState o) =>
      Id == o.Id && Carrier == o.Carrier && Math.Abs(X - o.X) < 0.01f && Math.Abs(Y - o.Y) < 0.01f;

    public override bool Equals(object obj) => obj is ItemState i && Equals(i);
    public override int GetHashCode() => (Id ?? "").GetHashCode() ^ Carrier;
  }

  /// <summary>
  /// One item message: new and changed items by the host's key, removed keys, and for a full list
  /// (sent in parts) the flags that tell the client to drop every item the parts didn't list.
  /// </summary>
  public sealed class ItemUpdate
  {
    /// <summary>First byte of the message (WorldUpdate uses 0-2, GuyUpdate 3).</summary>
    public const byte Kind = 4;
    public const int ItemsPerPart = 5000;

    public bool Full, Last = true;
    public List<KeyValuePair<int, ItemState>> Items = new List<KeyValuePair<int, ItemState>>();
    public List<int> Removed = new List<int>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write((byte)((Full ? 1 : 0) | (Last ? 2 : 0)));
      w.Write(Items.Count);
      foreach (var kv in Items) { w.Write(kv.Key); w.Write(kv.Value.Id ?? ""); w.Write(kv.Value.Carrier); w.Write(kv.Value.X); w.Write(kv.Value.Y); }
      w.Write(Removed.Count);
      foreach (int key in Removed) w.Write(key);
      w.Flush();
      return ms.ToArray();
    }

    public static ItemUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not an item update");
      byte flags = r.ReadByte();
      var u = new ItemUpdate { Full = (flags & 1) != 0, Last = (flags & 2) != 0 };
      int count = r.ReadInt32();
      if (count < 0 || count > ItemsPerPart) throw new InvalidDataException("bad item count");
      for (int i = 0; i < count; i++)
      {
        int key = r.ReadInt32();
        u.Items.Add(new KeyValuePair<int, ItemState>(key, new ItemState { Id = r.ReadString(), Carrier = r.ReadInt32(), X = r.ReadSingle(), Y = r.ReadSingle() }));
      }
      int removed = r.ReadInt32();
      if (removed < 0 || removed > 1000000) throw new InvalidDataException("bad removed count");
      for (int i = 0; i < removed; i++) u.Removed.Add(r.ReadInt32());
      return u;
    }
  }

  /// <summary>Host side: the items as last sent, so each tick only sends what appeared, moved or went.</summary>
  public sealed class ItemBaseline
  {
    private readonly Dictionary<int, ItemState> _sent = new Dictionary<int, ItemState>();
    private bool _full = true;

    /// <summary>The next Diff is a full list (a client just loaded, or a full resync).</summary>
    public void Forget()
    {
      _sent.Clear();
      _full = true;
    }

    /// <summary>The messages to send (none if nothing changed). A full list comes in parts of <see cref="ItemUpdate.ItemsPerPart"/>.</summary>
    public List<ItemUpdate> Diff(Dictionary<int, ItemState> now)
    {
      var changed = new List<KeyValuePair<int, ItemState>>();
      foreach (var kv in now)
      {
        if (_sent.TryGetValue(kv.Key, out var was) && was.Equals(kv.Value)) continue; // compared with what was sent, so drift still gets out
        changed.Add(kv);
        _sent[kv.Key] = kv.Value;
      }
      var removed = _sent.Keys.Where(k => !now.ContainsKey(k)).ToList();
      foreach (int k in removed) _sent.Remove(k);

      var parts = new List<ItemUpdate>();
      if (!_full && changed.Count == 0 && removed.Count == 0) return parts;
      for (int i = 0; i == 0 || i < changed.Count; i += ItemUpdate.ItemsPerPart)
        parts.Add(new ItemUpdate { Full = _full, Last = false, Items = changed.Skip(i).Take(ItemUpdate.ItemsPerPart).ToList() });
      parts[parts.Count - 1].Last = true;
      parts[parts.Count - 1].Removed = removed;
      _full = false;
      return parts;
    }
  }
}

namespace TinyMultiplayer.Net
{
  /// <summary>
  /// What's inside buildings (production timers, filled, recipes, counts…): per building (by its tile),
  /// the changed fields as "Component.field" → text value. WorldSync/BuildingFields decides which fields.
  /// </summary>
  public sealed class BuildingUpdate
  {
    /// <summary>First byte of the message (WorldUpdate 0-2, GuyUpdate 3, ItemUpdate 4).</summary>
    public const byte Kind = 5;
    /// <summary>The same format for the workers' details (name, jobs, levels, hat), keyed by index in Manager.littleGuys.</summary>
    public const byte GuyDetailsKind = 10;
    /// <summary>Kind or GuyDetailsKind.</summary>
    public byte Type = Kind;

    public List<KeyValuePair<int, Dictionary<string, string>>> Buildings = new List<KeyValuePair<int, Dictionary<string, string>>>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Type);
      w.Write(Buildings.Count);
      foreach (var b in Buildings)
      {
        w.Write(b.Key);
        w.Write(b.Value.Count);
        foreach (var f in b.Value) { w.Write(f.Key); w.Write(f.Value ?? ""); }
      }
      w.Flush();
      return ms.ToArray();
    }

    public static BuildingUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      byte type = r.ReadByte();
      if (type != Kind && type != GuyDetailsKind) throw new InvalidDataException("not a building update");
      var u = new BuildingUpdate { Type = type };
      int count = r.ReadInt32();
      if (count < 0 || count > 100000) throw new InvalidDataException("bad building count");
      for (int i = 0; i < count; i++)
      {
        int key = r.ReadInt32();
        int fields = r.ReadInt32();
        if (fields < 0 || fields > 1000) throw new InvalidDataException("bad field count");
        var values = new Dictionary<string, string>(fields);
        for (int j = 0; j < fields; j++) values[r.ReadString()] = r.ReadString();
        u.Buildings.Add(new KeyValuePair<int, Dictionary<string, string>>(key, values));
      }
      return u;
    }
  }

  /// <summary>Host side: building fields as last sent, so each tick only sends the fields that changed.</summary>
  public sealed class BuildingBaseline
  {
    private readonly Dictionary<int, Dictionary<string, string>> _sent = new Dictionary<int, Dictionary<string, string>>();
    private readonly byte _type;

    public BuildingBaseline(byte type = BuildingUpdate.Kind) { _type = type; }

    /// <summary>The next Diff sends every field of every building.</summary>
    public void Forget() => _sent.Clear();

    public BuildingUpdate Diff(Dictionary<int, Dictionary<string, string>> now)
    {
      var u = new BuildingUpdate { Type = _type };
      foreach (var b in now)
      {
        if (!_sent.TryGetValue(b.Key, out var was)) _sent[b.Key] = was = new Dictionary<string, string>();
        Dictionary<string, string> changed = null;
        foreach (var f in b.Value)
        {
          if (was.TryGetValue(f.Key, out string old) && old == f.Value) continue;
          (changed = changed ?? new Dictionary<string, string>())[f.Key] = f.Value;
          was[f.Key] = f.Value;
        }
        if (changed != null) u.Buildings.Add(new KeyValuePair<int, Dictionary<string, string>>(b.Key, changed));
      }
      foreach (int gone in _sent.Keys.Where(k => !now.ContainsKey(k)).ToList()) _sent.Remove(gone);
      return u.Buildings.Count > 0 ? u : null;
    }
  }

  /// <summary>Host → one joiner: a game error popup their action caused on the host (a translation key such as "error.nomoney0").</summary>
  public sealed class Notice
  {
    public const byte Kind = 9;
    public const int MaxKey = 64;
    public string Key;

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(Key ?? "");
      return ms.ToArray();
    }

    /// <summary>Only "error." keys of letters, digits and dots: the joiner shows whatever key it gets.</summary>
    public static Notice Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not a notice");
      string key = r.ReadString();
      if (key.Length > MaxKey || !key.StartsWith("error.") || key.Any(c => !(char.IsLetterOrDigit(c) || c == '.')))
        throw new InvalidDataException("bad notice key");
      return new Notice { Key = key };
    }
  }
}
