using System;
using System.Collections.Generic;
using System.IO;

namespace TinyMultiplayer.Net
{
  /// <summary>What a joiner asked the host to do (step 4). Unity-free so the self-test can use it.</summary>
  public enum ActionKind : byte
  {
    /// <summary>Plant one seed: tile (X, Y), seed Item.Id.</summary>
    Plant = 1,
    /// <summary>Area planting confirmed: rectangle (X, Y)-(X2, Y2), seed Item.Id, Flag = buy seeds when out.</summary>
    AreaPlant = 2,
    /// <summary>Mark (or unmark) the plants in a rectangle for harvest.</summary>
    Mark = 3,
    /// <summary>Sickle harvest of one plant: tile (X, Y), Flag = force (the game marks it first).</summary>
    Harvest = 4,
    /// <summary>Place a building, floor or soil: tile (X, Y), Item = BuildingData name.</summary>
    Place = 5,
    /// <summary>Demolish one layer of a tile: tile (X, Y), X2 = Manager.LayerToDestroy (1 farm, 2 floor, 3 building).</summary>
    Demolish = 6,
    /// <summary>Buy a tile of land: tile (X, Y).</summary>
    BuyLand = 7,
    /// <summary>Buy from the shop: Item.Id, X = amount.</summary>
    Buy = 8,
    /// <summary>Sell from the inventory: Item.Id, X = amount.</summary>
    Sell = 9,
    /// <summary>Put down a picked-up worker: X = index in Manager.littleGuys, (X2, Y2) = position in 1/100 tiles.</summary>
    DropGuy = 10,
    /// <summary>A building menu's state: tile (X, Y), Item = component type name. Production buildings: Recipe = the selected recipe's id
    /// (BuildingMenus.RecipeId; "" for none), Y2 = amount * 2 + 1 if infinite, Flag = producing. AutoSeeder: Recipe = the seed's Item.Id, Flag = paused.</summary>
    BuildingMenu = 11,
    /// <summary>The workers' task priority: Item = the drag-list ids in order, comma separated.</summary>
    TaskOrder = 12,
    /// <summary>A beehive's paid button: tile (X, Y), X2 = 0 add a frame / 1 level up, Y2 = the frame count / level the joiner saw.</summary>
    HiveUpgrade = 13,
    /// <summary>The joiner's fishing minigame caught a fish: Item = FishData.fishName, X = size in tenths of a cm, Y = its rating (0 F … 5 S).</summary>
    FishCatch = 14,
    /// <summary>Sell a caught fish: Item = name, X = size in tenths of a cm, Y = the sale value shown.</summary>
    FishSell = 15,
    /// <summary>A fishing upgrade: X = 0 reel speed, 1 reel power, 2 boost power, 3 bait, 4 auto fishing, 5 inventory space; Y = the level (auto: 0/1) the joiner saw.</summary>
    FishUpgrade = 16,
    /// <summary>Buy an animal: X = index in SaveManager.animalPurchaseDatas.</summary>
    BuyAnimal = 17,
    /// <summary>Put down a picked-up animal: X = index in Manager.animalSlots, (X2, Y2) = where, in 1/100 tiles.</summary>
    DropAnimal = 18,
    /// <summary>Put an animal in a coop: tile (X, Y) of the home, X2 = index in Manager.animalSlots.</summary>
    AnimalHome = 19,
    /// <summary>Rename an animal: X = index in Manager.animalSlots, Item = the name.</summary>
    RenameAnimal = 20,
    /// <summary>Place an egg taken from a delivery: X = the host's delivery id, (X2, Y2) = where, in 1/100 tiles.</summary>
    PlaceEgg = 21,
    /// <summary>The joiner caught a creature new to the journal: X = FoundCreatureData.ID.</summary>
    CreatureFound = 22,
    /// <summary>Add (Flag) or remove one of an auto seeder's tiles: seeder (X, Y), tile (X2, Y2), Item = the tile count the joiner saw if it meant to pay for one more, else "".</summary>
    SeederTile = 23,
    /// <summary>An auto seeder's upgrade button: seeder (X, Y), X2 = the tile count the joiner saw.</summary>
    SeederUpgrade = 24,
    /// <summary>Paste copied tiles on an auto seeder: seeder (X, Y), Item = the tiles relative to the seeder (SeederCodec).</summary>
    SeederPaste = 25,
    /// <summary>Turn a job on or off (Flag), Item = its letter (WorkerMenu.Jobs): X = index in Manager.littleGuys, or -1 for every worker of GuyType X2 (0 = all).</summary>
    GuyJob = 26,
    /// <summary>Rename a worker: X = index in Manager.littleGuys, Item = the name.</summary>
    GuyName = 27,
    /// <summary>A worker's hat: X = index in Manager.littleGuys, X2 = CosmeticData.idNum, or -1 for none.</summary>
    GuyHat = 28,
    /// <summary>Retire a worker: X = index in Manager.littleGuys, X2 = its GuyType and Item = its name, so a list that just changed can't hit another one.</summary>
    GuyRetire = 29,
    /// <summary>Spend a worker's levels: X = index in Manager.littleGuys, X2 = how many, Flag = on speed, else on carrying.</summary>
    GuyLevel = 30,
    /// <summary>A worker's automatic levelling: X = index in Manager.littleGuys, Flag = on.</summary>
    GuyAutoLevel = 31,
  }

  public struct PlayerAction
  {
    public ActionKind Kind;
    public int X, Y, X2, Y2;
    public string Item;
    public bool Flag;
    public string Recipe;
  }

  public static class ActionCodec
  {
    /// <summary>Most actions in one message (a frame's worth is a handful).</summary>
    public const int MaxPerMessage = 64;
    /// <summary>Largest side of an area action, so one message can't make the host loop over the whole map.</summary>
    public const int MaxRectSide = 128;

    public static byte[] Encode(List<PlayerAction> actions)
    {
      var ms = new MemoryStream();
      var w = new BinaryWriter(ms);
      w.Write((byte)actions.Count);
      foreach (var a in actions)
      {
        w.Write((byte)a.Kind); w.Write(a.X); w.Write(a.Y); w.Write(a.X2); w.Write(a.Y2); w.Write(a.Item ?? ""); w.Write(a.Flag); w.Write(a.Recipe ?? "");
      }
      w.Flush();
      return ms.ToArray();
    }

    /// <summary>Throws InvalidDataException on anything a well-behaved client wouldn't send.</summary>
    public static List<PlayerAction> Decode(byte[] data)
    {
      var r = new BinaryReader(new MemoryStream(data));
      int count = r.ReadByte();
      if (count > MaxPerMessage) throw new InvalidDataException("too many actions");
      var list = new List<PlayerAction>(count);
      for (int i = 0; i < count; i++)
      {
        var a = new PlayerAction { Kind = (ActionKind)r.ReadByte(), X = r.ReadInt32(), Y = r.ReadInt32(), X2 = r.ReadInt32(), Y2 = r.ReadInt32(), Item = r.ReadString(), Flag = r.ReadBoolean(), Recipe = r.ReadString() };
        if (a.Kind < ActionKind.Plant || a.Kind > ActionKind.GuyAutoLevel) throw new InvalidDataException("unknown action " + (byte)a.Kind);
        bool area = a.Kind == ActionKind.AreaPlant || a.Kind == ActionKind.Mark;
        if (area && (Math.Abs((long)a.X2 - a.X) >= MaxRectSide || Math.Abs((long)a.Y2 - a.Y) >= MaxRectSide)) throw new InvalidDataException("area too big");
        if (a.Item.Length > (a.Kind == ActionKind.SeederPaste ? SeederCodec.MaxText : 200) || a.Recipe.Length > 200) throw new InvalidDataException("item id too long");
        list.Add(a);
      }
      return list;
    }
  }

  /// <summary>Per-player token bucket: on average <c>perSecond</c> actions, bursts up to <c>burst</c>.</summary>
  public sealed class ActionRateLimit
  {
    private readonly double _perSecond, _burst;
    private readonly Dictionary<byte, double> _tokens = new Dictionary<byte, double>();
    private readonly Dictionary<byte, double> _last = new Dictionary<byte, double>();

    public ActionRateLimit(double perSecond, double burst) { _perSecond = perSecond; _burst = burst; }

    /// <summary>True if player <paramref name="id"/> may act now (<paramref name="now"/> in seconds).</summary>
    public bool Allow(byte id, double now)
    {
      _tokens.TryGetValue(id, out double tokens);
      if (!_last.TryGetValue(id, out double last)) tokens = _burst;
      tokens = Math.Min(_burst, tokens + (now - last) * _perSecond);
      _last[id] = now;
      if (tokens < 1) { _tokens[id] = tokens; return false; }
      _tokens[id] = tokens - 1;
      return true;
    }
  }
}
