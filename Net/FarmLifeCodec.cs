using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TinyMultiplayer.Net
{
  /// <summary>One caught fish waiting to be sold (FishingMinigame.CaughtFish). Size travels in tenths of a cm, as the game rounds it.</summary>
  public struct FishState : IEquatable<FishState>
  {
    public string Name;
    public int Size10;
    public int Rating;
    public int Value;

    public bool Equals(FishState o) => Name == o.Name && Size10 == o.Size10 && Rating == o.Rating && Value == o.Value;
    public override bool Equals(object obj) => obj is FishState f && Equals(f);
    public override int GetHashCode() => (Name ?? "").GetHashCode() ^ Size10 ^ (Value << 8);
  }

  /// <summary>
  /// The shared fishing minigame (FishingMinigame.activeUpgrades and the caught fish waiting to be sold).
  /// Sent whole when it changes: it is small.
  /// </summary>
  public sealed class FishingUpdate
  {
    /// <summary>First byte of the message (WorldUpdate 0-2, GuyUpdate 3, ItemUpdate 4, BuildingUpdate 5).</summary>
    public const byte Kind = 6;
    public const int MaxFish = 1000;

    public int ReelSpeed, ReelPower, InventorySpace, BoostPower, BaitLevel, FishingLevel, FishingExp;
    public bool FirstStarted, AutoFishing;
    /// <summary>The stats the minigame plays with (its private reelSpeed, reelPower, boostPower, inventorySpace, baitStrength). Sent as they
    /// are, not worked out from the levels: the game's load doesn't redo them either, so this keeps everyone fishing like the host.</summary>
    public float ReelSpeedStat;
    public int ReelPowerStat, BoostPowerStat, InventorySpaceStat, BaitStrengthStat;
    public List<FishState> Fish = new List<FishState>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(ReelSpeed); w.Write(ReelPower); w.Write(InventorySpace); w.Write(BoostPower); w.Write(BaitLevel);
      w.Write(FishingLevel); w.Write(FishingExp); w.Write(FirstStarted); w.Write(AutoFishing);
      w.Write(ReelSpeedStat); w.Write(ReelPowerStat); w.Write(BoostPowerStat); w.Write(InventorySpaceStat); w.Write(BaitStrengthStat);
      w.Write(Fish.Count);
      foreach (var f in Fish) { w.Write(f.Name ?? ""); w.Write(f.Size10); w.Write(f.Rating); w.Write(f.Value); }
      w.Flush();
      return ms.ToArray();
    }

    public static FishingUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not a fishing update");
      var u = new FishingUpdate
      {
        ReelSpeed = r.ReadInt32(), ReelPower = r.ReadInt32(), InventorySpace = r.ReadInt32(), BoostPower = r.ReadInt32(), BaitLevel = r.ReadInt32(),
        FishingLevel = r.ReadInt32(), FishingExp = r.ReadInt32(), FirstStarted = r.ReadBoolean(), AutoFishing = r.ReadBoolean(),
        ReelSpeedStat = r.ReadSingle(), ReelPowerStat = r.ReadInt32(), BoostPowerStat = r.ReadInt32(), InventorySpaceStat = r.ReadInt32(), BaitStrengthStat = r.ReadInt32(),
      };
      int n = r.ReadInt32();
      if (n < 0 || n > MaxFish) throw new InvalidDataException("bad fish count");
      for (int i = 0; i < n; i++) u.Fish.Add(new FishState { Name = r.ReadString(), Size10 = r.ReadInt32(), Rating = r.ReadInt32(), Value = r.ReadInt32() });
      return u;
    }
  }

  /// <summary>How one animal looks (by index in Manager.animalSlots): where, which way, moving/eating, growth, hunger, name, kind.</summary>
  public struct AnimalState : IEquatable<AnimalState>
  {
    /// <summary>Index in SaveManager.allAnimals (the save's animal id), -1 for an empty slot.</summary>
    public int Type;
    public float X, Y;
    public bool Flipped, Moving, Eating;
    public float Growth, Hunger;
    public string Name;

    /// <summary>Equal when it looks the same: moves under 1/100 tile and hunger changes under 2% don't count.</summary>
    public bool Equals(AnimalState o) =>
      Type == o.Type && Math.Abs(X - o.X) < 0.01f && Math.Abs(Y - o.Y) < 0.01f && Flipped == o.Flipped && Moving == o.Moving && Eating == o.Eating
      && Math.Abs(Growth - o.Growth) < 0.001f && Math.Abs(Hunger - o.Hunger) < 0.02f && (Name ?? "") == (o.Name ?? "");

    public override bool Equals(object obj) => obj is AnimalState a && Equals(a);
    public override int GetHashCode() => Type ^ (Name ?? "").GetHashCode();
  }

  /// <summary>How many animals the host has, and the ones that changed.</summary>
  public sealed class AnimalUpdate
  {
    public const byte Kind = 7;
    public const int MaxAnimals = 10000, MaxName = 64;

    public int Total;
    public List<KeyValuePair<int, AnimalState>> Animals = new List<KeyValuePair<int, AnimalState>>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(Total);
      w.Write(Animals.Count);
      foreach (var kv in Animals)
      {
        var a = kv.Value;
        w.Write(kv.Key); w.Write(a.Type); w.Write(a.X); w.Write(a.Y);
        w.Write((byte)((a.Flipped ? 1 : 0) | (a.Moving ? 2 : 0) | (a.Eating ? 4 : 0)));
        w.Write(a.Growth); w.Write(a.Hunger); w.Write(a.Name ?? "");
      }
      w.Flush();
      return ms.ToArray();
    }

    public static AnimalUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not an animal update");
      var u = new AnimalUpdate { Total = r.ReadInt32() };
      int count = r.ReadInt32();
      if (u.Total < 0 || u.Total > MaxAnimals || count < 0 || count > u.Total) throw new InvalidDataException("bad animal count");
      for (int i = 0; i < count; i++)
      {
        int index = r.ReadInt32();
        if (index < 0 || index >= u.Total) throw new InvalidDataException("bad animal index");
        var a = new AnimalState { Type = r.ReadInt32(), X = r.ReadSingle(), Y = r.ReadSingle() };
        byte flags = r.ReadByte();
        a.Flipped = (flags & 1) != 0; a.Moving = (flags & 2) != 0; a.Eating = (flags & 4) != 0;
        a.Growth = r.ReadSingle(); a.Hunger = r.ReadSingle(); a.Name = r.ReadString();
        if (a.Name.Length > MaxName) throw new InvalidDataException("animal name too long");
        u.Animals.Add(new KeyValuePair<int, AnimalState>(index, a));
      }
      return u;
    }
  }

  /// <summary>Host side: the animals as last sent (the GuyBaseline pattern).</summary>
  public sealed class AnimalBaseline
  {
    private readonly List<AnimalState> _sent = new List<AnimalState>();
    private int _sentTotal = -1;

    public void Forget()
    {
      _sent.Clear();
      _sentTotal = -1;
    }

    public AnimalUpdate Diff(IReadOnlyList<AnimalState> now)
    {
      var u = new AnimalUpdate { Total = now.Count };
      for (int i = 0; i < now.Count; i++)
      {
        if (i < _sent.Count && _sent[i].Equals(now[i])) continue;
        u.Animals.Add(new KeyValuePair<int, AnimalState>(i, now[i]));
        if (i < _sent.Count) _sent[i] = now[i]; else _sent.Add(now[i]);
      }
      if (_sent.Count > now.Count) _sent.RemoveRange(now.Count, _sent.Count - now.Count);
      bool totalChanged = _sentTotal != now.Count;
      _sentTotal = now.Count;
      return u.Animals.Count > 0 || totalChanged ? u : null;
    }
  }

  /// <summary>An animal on its way (DeliveryMan): what LoadAnimal needs to make the same one, plus where it is now.</summary>
  public struct DeliveryState
  {
    /// <summary>The host's object id, the key for actions on it.</summary>
    public int Key;
    /// <summary>Index in SaveManager.animalPurchaseDatas.</summary>
    public int Purchase;
    public float StartX, StartY, TargetX, TargetY, X, Y;
    /// <summary>DeliveryMan.TimeToArrival and its countdown timer.</summary>
    public float TimeToArrival, Timer;
    public bool Arrived, GoAway;
  }

  /// <summary>An egg out of its delivery (placed, or held by the host): its object id, which purchase it came from, where it is.</summary>
  public struct EggState
  {
    public int Key, Purchase;
    public float X, Y;
  }

  /// <summary>Every delivery and loose egg the host has, sent whole (there are a few at most).</summary>
  public sealed class DeliveryUpdate
  {
    public const byte Kind = 8;
    public const int MaxEntries = 1000;

    public List<DeliveryState> Deliveries = new List<DeliveryState>();
    public List<EggState> Eggs = new List<EggState>();

    public byte[] Encode()
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write(Kind);
      w.Write(Deliveries.Count);
      foreach (var d in Deliveries)
      {
        w.Write(d.Key); w.Write(d.Purchase); w.Write(d.StartX); w.Write(d.StartY); w.Write(d.TargetX); w.Write(d.TargetY);
        w.Write(d.X); w.Write(d.Y); w.Write(d.TimeToArrival); w.Write(d.Timer); w.Write(d.Arrived); w.Write(d.GoAway);
      }
      w.Write(Eggs.Count);
      foreach (var e in Eggs) { w.Write(e.Key); w.Write(e.Purchase); w.Write(e.X); w.Write(e.Y); }
      w.Flush();
      return ms.ToArray();
    }

    public static DeliveryUpdate Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      if (r.ReadByte() != Kind) throw new InvalidDataException("not a delivery update");
      var u = new DeliveryUpdate();
      int n = r.ReadInt32();
      if (n < 0 || n > MaxEntries) throw new InvalidDataException("bad delivery count");
      for (int i = 0; i < n; i++)
        u.Deliveries.Add(new DeliveryState
        {
          Key = r.ReadInt32(), Purchase = r.ReadInt32(), StartX = r.ReadSingle(), StartY = r.ReadSingle(), TargetX = r.ReadSingle(), TargetY = r.ReadSingle(),
          X = r.ReadSingle(), Y = r.ReadSingle(), TimeToArrival = r.ReadSingle(), Timer = r.ReadSingle(), Arrived = r.ReadBoolean(), GoAway = r.ReadBoolean(),
        });
      int e = r.ReadInt32();
      if (e < 0 || e > MaxEntries) throw new InvalidDataException("bad egg count");
      for (int i = 0; i < e; i++) u.Eggs.Add(new EggState { Key = r.ReadInt32(), Purchase = r.ReadInt32(), X = r.ReadSingle(), Y = r.ReadSingle() });
      return u;
    }
  }

  /// <summary>
  /// The fish sale value, rating and the fishing level-up rule, as FishingMinigame computes them, so the
  /// host prices a joiner's catch itself (the joiner only says which fish and how big).
  /// </summary>
  public static class FishRules
  {
    /// <summary>FishingMinigame.GetMappedValue.</summary>
    public static float MappedValue(float size, float min, float max, float avg)
    {
      if (size < avg) return Lerp(-0.8f, 0f, InverseLerp(min, avg, size));
      return InverseLerp(avg, max, size);
    }

    /// <summary>FishingMinigame.Update's sell value for a fish of this size.</summary>
    public static int SellValue(int baseValue, float size, float min, float max, float avg) =>
      (int)Math.Floor(baseValue * (1f + MappedValue(size, min, max, avg)) * (size > avg ? 3f : 1f));

    /// <summary>FishData.GetSize's rating (0 F … 5 S). The game rates the size before rounding it to 0.1 cm; this rates the rounded one.</summary>
    public static int Rating(float size, float min, float max) =>
      Math.Max(0, Math.Min(5, (int)Math.Floor((size - min) / (max - min) * 6f)));

    /// <summary>FishingMinigame.Update: EXP needed for the next fishing level.</summary>
    public static int ExpForNextLevel(int level)
    {
      int next = level + 1;
      float target = (float)(40 + next * 12) * (float)Math.Pow(1.08f, next); // in float, as Mathf.Pow and the game's product are
      return (int)Math.Round(target); // Mathf.RoundToInt: to even
    }

    /// <summary>
    /// The ratings a fish of this rounded size can have: GetSize rated the size before rounding, which was
    /// within 0.05 cm of it. A joiner's rating in this range is the game's own; anything else is refused.
    /// </summary>
    public static bool RatingPossible(int rating, int size10, float min, float max) =>
      rating >= Rating(size10 / 10f - 0.05f, min, max) && rating <= Rating(size10 / 10f + 0.05f, min, max);

    // Unity's Mathf versions (clamped), so this stays Unity-free for the self-test.
    private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Max(0f, Math.Min(1f, t));
    private static float InverseLerp(float a, float b, float v) => a != b ? Math.Max(0f, Math.Min(1f, (v - a) / (b - a))) : 0f;
  }
}
