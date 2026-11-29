using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MelonLoader;
using MessagePack;
using TinyLib;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 2 of the plan: a joiner gets the host's farm. The host makes its save file in memory (the
  /// game's own NewSave → MessagePack → Brotli → encryption, as SaveSystem.SaveInChunks writes it);
  /// the joiner writes it to a spare slot and starts that slot like the save-slot button does. The
  /// copy is never saved (see <see cref="NoSaveOnCopies"/>), so the player's own slots are never touched.
  /// </summary>
  internal static class FarmTransfer
  {
    /// <summary>The spare save slot. The menu and cloud save only use slots 0-2.</summary>
    public const int Slot = 90;

    private static readonly MethodInfo NewSave = AccessTools.Method(typeof(SaveManager), "NewSave");
    private static readonly MethodInfo Compress = AccessTools.Method(typeof(SaveSystem), "Compress");
    private static readonly FieldInfo TimeSinceLastSave = AccessTools.Field(typeof(SaveManager), "timeSinceLastSave");
    private static readonly FieldInfo SetNewProgressVersion = AccessTools.Field(typeof(SaveManager), "setNewProgressVersion");

    /// <summary>What SaveManager.currentSaveSlotSelected is until a slot is picked (each scene load starts there).</summary>
    private const int NoSlot = 999;

    /// <summary>
    /// A save slot was picked: the farm is being played or loading. Not Manager.mainLoaded: the main
    /// menu is drawn over a farm in the same scene, and that's true behind the menu too.
    /// </summary>
    public static bool InFarm => SaveManager.instance != null && SaveManager.instance.CurrentSaveSlot != NoSlot;

    /// <summary>True when the copy of a host's farm is what's loaded.</summary>
    public static bool PlayingCopy => SaveManager.instance != null && SaveManager.instance.CurrentSaveSlot == Slot;

    /// <summary>Why this game can't load a host's farm right now, or null when it can (on the main menu).</summary>
    public static string CantJoinReason()
    {
      if (InFarm) return "Go back to the main menu first: joining loads the host's farm.";
      if (SaveManager.instance == null || Manager.instance == null) return "Wait for the main menu to load.";
      if (CloudTransitions.transitionInProgress) return "Wait for the menu to finish its transition.";
      return null;
    }

    /// <summary>What a joiner's mod content must match: TinyLib's custom items and plants (saves refer to them by these names).</summary>
    public static List<string> ContentIds() =>
      Content.CustomItems.Select(i => "item:" + i.Id).Concat(Content.CustomPlants.Select(p => "plant:" + p.name))
        .Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();

    /// <summary>Host: the current farm as the bytes of a save file. Throws InvalidOperationException with a reason for the joiner.</summary>
    public static byte[] Make()
    {
      var save = SaveManager.instance;
      if (save == null || !InFarm || Manager.instance == null || !Manager.instance.mainLoaded) throw new InvalidOperationException("the host isn't on a farm.");
      if (save.CurrentSaveSlot == Slot) throw new InvalidOperationException("the host is playing someone else's farm.");

      // NewSave sets these as if a save were starting; put them back so the host's own saving carries on unchanged.
      bool saving = SaveManager.saving, succeeded = save.successfullySaved;
      object since = TimeSinceLastSave.GetValue(save), progressVersion = SetNewProgressVersion.GetValue(save);
      object[] args = { false, false, false };
      SaveManager.SaveObject[] saves;
      try { saves = (SaveManager.SaveObject[])NewSave.Invoke(save, args); }
      catch (TargetInvocationException e) { throw new InvalidOperationException("saving the farm failed: " + e.InnerException?.Message); }
      finally
      {
        SaveManager.saving = saving;
        save.successfullySaved = succeeded;
        TimeSinceLastSave.SetValue(save, since);
        SetNewProgressVersion.SetValue(save, progressVersion);
      }
      if (saves == null || !(bool)args[0] || saves[0] == null) throw new InvalidOperationException("the host's farm couldn't be saved.");

      byte[] packed = MessagePackSerializer.Serialize(saves[0], MessagePackInitializer.serializerOptions);
      byte[] compressed = (byte[])Compress.Invoke(null, new object[] { packed });
      byte[] encrypted = SaveEncryption.Encrypt(compressed, SaveSystem.GetEncryptionKey(), out byte[] iv, out byte[] hmac);
      if (iv.Length != 16 || hmac.Length != 32) throw new InvalidOperationException("the game's save format changed (TinyMultiplayer needs an update).");
      // File layout read by SaveSystem.Load: 16-byte IV, 32-byte HMAC, then the encrypted data.
      var file = new byte[48 + encrypted.Length];
      Buffer.BlockCopy(iv, 0, file, 0, 16);
      Buffer.BlockCopy(hmac, 0, file, 16, 32);
      Buffer.BlockCopy(encrypted, 0, file, 48, encrypted.Length);
      return file;
    }

    /// <summary>Joiner: writes the host's save into the spare slot, checks it reads, and starts it. Throws InvalidOperationException.</summary>
    public static void Load(byte[] file)
    {
      string reason = CantJoinReason();
      if (reason != null) throw new InvalidOperationException(reason);
      var save = SaveManager.instance;
      string path = (Application.persistentDataPath + "/" + Slot + "_" + save.currentSaveTxt).Replace(".txt", "En.dat");
      File.WriteAllBytes(path, file);
      try
      {
        if (SaveSystem.Load(path) == null) throw new InvalidDataException("empty");
      }
      catch (Exception e)
      {
        throw new InvalidOperationException("the host's farm couldn't be read (" + e.Message + ").");
      }
      save.SetSaveFileNumber(Slot);
    }
  }

  /// <summary>A copy of a host's farm is never saved: not by autosave, not on quit, not on going back to the menu.</summary>
  [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.DoSave))]
  internal static class NoSaveOnCopies
  {
    private static bool _told;

    private static bool Prefix(ref Task __result)
    {
      if (SaveManager.instance == null || SaveManager.instance.CurrentSaveSlot != FarmTransfer.Slot) return true;
      if (!_told)
      {
        MelonLogger.Msg("Not saving: this is a multiplayer copy of the host's farm.");
        _told = true;
      }
      __result = Task.CompletedTask;
      return false;
    }
  }
}
