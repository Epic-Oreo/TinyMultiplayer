using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TinyMultiplayer.Net
{
  /// <summary>An auto seeder's tiles as text, "x,y;x,y;…". Unity-free so the self-test can use it.</summary>
  public static class SeederCodec
  {
    /// <summary>Most tiles in one list (each past the first four costs 100 gold in the game).</summary>
    public const int MaxTiles = 2000;
    /// <summary>Longest list in an action: MaxTiles tiles of up to 12 characters each.</summary>
    public const int MaxText = MaxTiles * 12;

    public static string Encode(IEnumerable<KeyValuePair<int, int>> tiles) =>
      string.Join(";", tiles.Select(t => t.Key.ToString(CultureInfo.InvariantCulture) + "," + t.Value.ToString(CultureInfo.InvariantCulture)));

    /// <summary>False for anything malformed, too long, or with a tile twice.</summary>
    public static bool TryDecode(string text, out List<KeyValuePair<int, int>> tiles)
    {
      tiles = new List<KeyValuePair<int, int>>();
      if (string.IsNullOrEmpty(text)) return text != null;
      string[] parts = text.Split(';');
      if (parts.Length > MaxTiles) return false;
      var seen = new HashSet<KeyValuePair<int, int>>();
      foreach (string part in parts)
      {
        string[] xy = part.Split(',');
        if (xy.Length != 2 || !int.TryParse(xy[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            || !int.TryParse(xy[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)) return false;
        var tile = new KeyValuePair<int, int>(x, y);
        if (!seen.Add(tile)) return false;
        tiles.Add(tile);
      }
      return true;
    }

    /// <summary>
    /// Whether the host adds a tile for a joiner: free while there's room, else as a paid upgrade, but only one the
    /// joiner saw itself paying for (<paramref name="seen"/> = its tile count then, null if it saw room), so nothing is bought by surprise or twice.
    /// </summary>
    public static bool MayAdd(int tilesInUse, int unlocked, int? seen, int gold, int cost) =>
      tilesInUse < unlocked + 1 || (seen == unlocked && gold >= cost); // + 1: the seeder's own tile is in the list
  }
}
