using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// What's inside a building, read and written by field name on its components (JuiceBarrel, Oven,
  /// CookingPot, Windmill, Beehive, BuildingRef…). The names are the ones SaveManager.Load restores for
  /// buildings, so this is the state the game itself thinks worth keeping; whichever component has a
  /// field of that name gets it synced, so no per-building code. Values travel as text:
  /// numbers invariant, items by Id, recipes by their item's Id.
  /// </summary>
  internal static class BuildingFields
  {
    private static readonly string[] Names =
    {
      "timer", "juiceTime", "Filled", "producing", "wasProducing", "supplied",
      "playerSetItemProductionCount", "amountOfItemsToProduce", "currentlySelectedRecipe", "currentlyLockedRecipe", "produceInfinite",
      "internalProduce", "produceItemRef", "recipe", "lockedRecipe",
      "selectedItem",                                                          // UsefulBarrel's recipe: the item that goes in
      "isProducing", "productionStartTime", "isHung",                           // BuildingRef
      "honeyFramesActive", "Lvl", "boostNearbyPlants", "paused", "tilesUnlocked", "currentCapacity",
    };

    private sealed class Accessor
    {
      public string Key;
      public Type Type;
      public Func<object, object> Get;
      public Action<object, object> Set;
      /// <summary>Set for SpecialBuildings' text values instead of Set.</summary>
      public Func<MonoBehaviour, string, Func<string, Item>, bool> SetText;
    }

    private static readonly Dictionary<Type, List<Accessor>> Cache = new Dictionary<Type, List<Accessor>>();

    /// <summary>The building's synced fields, "Component.field" → value.</summary>
    public static Dictionary<string, string> Read(Transform building)
    {
      var values = new Dictionary<string, string>();
      foreach (var comp in building.GetComponents<MonoBehaviour>())
      {
        if (comp == null) continue;
        foreach (var a in AccessorsFor(comp.GetType()))
          values[a.Key] = Format(a.Get(comp));
      }
      return values;
    }

    /// <summary>Writes the fields that differ, then redraws the components it changed. Returns how many it couldn't (unknown item/recipe).</summary>
    public static int Write(Transform building, Dictionary<string, string> values, Func<string, Item> itemById)
    {
      int failed = 0;
      var changed = new List<MonoBehaviour>();
      foreach (var comp in building.GetComponents<MonoBehaviour>())
      {
        if (comp == null) continue;
        bool any = false;
        using (TinyLib.Content.MachineRecipeScope(comp)) // a custom machine's own recipe lists, not its kind's shared ones
        {
          foreach (var a in AccessorsFor(comp.GetType()))
          {
            if (!values.TryGetValue(a.Key, out string text) || Format(a.Get(comp)) == text) continue;
            if (a.SetText != null) { if (a.SetText(comp, text, itemById)) any = true; else failed++; }
            else if (TryParse(a.Type, comp.GetType(), text, itemById, out object value)) { a.Set(comp, value); any = true; }
            else failed++;
          }
        }
        if (any) changed.Add(comp);
      }
      foreach (var comp in changed)
        using (TinyLib.Content.MachineRecipeScope(comp))
          Refresh(comp); // after every component: a redraw may read another's fields (BuildingRef.isProducing)
      return failed;
    }

    /// <summary>True while Refresh runs the menu methods, so BuildingMenuHooks doesn't send them back as the joiner's.</summary>
    public static bool Refreshing { get; private set; }

    private static readonly HashSet<Type> RefreshFailed = new HashSet<Type>();
    private static readonly string[] RefreshMethods = { "CheckUIStuff", "CheckFilled" };

    /// <summary>
    /// A production building's menu after its fields were set: the UI part of its ExternalStart (which
    /// also starts production, so it isn't called). The selected index follows the recipe as Load sets it.
    /// </summary>
    private static void Refresh(MonoBehaviour comp)
    {
      Type t = comp.GetType();
      const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
      Refreshing = true;
      try { if (SpecialBuildings.Refresh(comp)) return; }
      catch (Exception e) { if (RefreshFailed.Add(t)) MelonLoader.MelonLogger.Warning($"[MP] Redrawing {t.Name} failed: {e.InnerException?.Message ?? e.Message}"); return; }
      finally { Refreshing = false; }
      MethodInfo swap = t.GetMethod("SwapRecipe", flags, null, new[] { typeof(int) }, null);
      if (swap == null) return; // not a production building
      Refreshing = true;
      try
      {
        object recipe = t.GetField("recipe", flags)?.GetValue(comp);
        if (comp is UsefulBarrel barrel) recipe = barrel.selectedItem; // its recipes are plain items
        t.GetMethod("CheckRecipes", flags, null, Type.EmptyTypes, null)?.Invoke(comp, null); // the list may lack one just discovered
        var recipes = t.GetField("availableRecipes", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as IList;
        FieldInfo index = t.GetField("currentlySelectedRecipe", flags);
        int i = recipe != null && recipes != null ? recipes.IndexOf(recipe) : -1;
        if (i >= 0 && index != null) index.SetValue(comp, i);
        swap.Invoke(comp, new object[] { 0 });
        foreach (string name in RefreshMethods) t.GetMethod(name, flags, null, Type.EmptyTypes, null)?.Invoke(comp, null);
      }
      catch (Exception e) { if (RefreshFailed.Add(t)) MelonLoader.MelonLogger.Warning($"[MP] Redrawing {t.Name}'s menu failed: {e.InnerException?.Message ?? e.Message}"); }
      finally { Refreshing = false; }
    }

    private static List<Accessor> AccessorsFor(Type type)
    {
      if (Cache.TryGetValue(type, out var list)) return list;
      list = new List<Accessor>();
      const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
      string prefix = type.Name + ".";
      foreach (string name in Names.Concat(SpecialBuildings.Fields.Where(n => n.StartsWith(prefix)).Select(n => n.Substring(prefix.Length))))
      {
        FieldInfo f = type.GetField(name, flags);
        if (f != null && Supported(f.FieldType) && !f.IsInitOnly)
        {
          list.Add(new Accessor { Key = type.Name + "." + name, Type = f.FieldType, Get = f.GetValue, Set = f.SetValue });
          continue;
        }
        PropertyInfo p = type.GetProperty(name, flags);
        if (p != null && Supported(p.PropertyType) && p.GetGetMethod(true) != null && p.GetSetMethod(true) != null)
          list.Add(new Accessor { Key = type.Name + "." + name, Type = p.PropertyType, Get = o => p.GetValue(o), Set = (o, v) => p.SetValue(o, v) });
      }
      if (typeof(TinyLib.CustomMachineClass).IsAssignableFrom(type)) // a TinyLib machine class: its whole state as one text
        list.Add(new Accessor
        {
          Key = "CustomMachine.state", Type = typeof(string), Get = o => ((TinyLib.CustomMachineClass)o).ReadSyncState(),
          SetText = (c, text, _) => { ((TinyLib.CustomMachineClass)c).ApplySyncState(text); return true; },
        });
      foreach (var tf in SpecialBuildings.TextFieldsFor(type))
      {
        var get = tf.Get;
        list.Add(new Accessor { Key = prefix + tf.Name, Type = typeof(string), Get = o => get((MonoBehaviour)o), SetText = tf.Set });
      }
      Cache[type] = list;
      return list;
    }

    private static bool Supported(Type t) =>
      t == typeof(float) || t == typeof(int) || t == typeof(bool) || t == typeof(Item) || t == typeof(StoredRecipe);

    private static string Format(object v)
    {
      switch (v)
      {
        case null: return "";
        case float f: return f.ToString("R", CultureInfo.InvariantCulture);
        case int i: return i.ToString(CultureInfo.InvariantCulture);
        case bool b: return b ? "1" : "0";
        case Item item: return item != null ? item.Id : ""; // Unity's == null for destroyed assets
        case StoredRecipe r: return r.itemHoldingRecipe != null ? r.itemHoldingRecipe.Id : "";
        default: return v.ToString();
      }
    }

    private static bool TryParse(Type t, Type owner, string text, Func<string, Item> itemById, out object value)
    {
      value = null;
      if (t == typeof(float)) { bool ok = float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float f); value = f; return ok; }
      if (t == typeof(int)) { bool ok = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i); value = i; return ok; }
      if (t == typeof(bool)) { value = text == "1"; return true; }
      if (text.Length == 0) return true; // null item/recipe
      if (t == typeof(Item)) { value = itemById(text); return value != null; }
      value = RecipeFor(owner, text);
      return value != null;
    }

    /// <summary>A recipe building's StoredRecipe for the item that holds it (its static recipe lists, as Load looks them up).</summary>
    private static StoredRecipe RecipeFor(Type owner, string itemId)
    {
      foreach (string list in new[] { "availableRecipes", "allItemsWithRecipesOfThisType" })
      {
        var recipes = owner.GetField(list, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as List<StoredRecipe>;
        var found = recipes?.FirstOrDefault(r => r != null && r.itemHoldingRecipe != null && r.itemHoldingRecipe.Id == itemId);
        if (found != null) return found;
      }
      return null;
    }
  }
}
