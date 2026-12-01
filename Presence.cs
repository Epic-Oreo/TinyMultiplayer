using System;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using TinyLib;
using TinyMultiplayer.Net;
using UnityEngine;

namespace TinyMultiplayer
{
  /// <summary>
  /// Step 1 of the plan: everyone sees the other players' mouse on the farm, as the game's own arrow
  /// in the player's color with their name. Positions travel in farm world coordinates
  /// (Manager.mousePos), so they line up whatever each player's camera is doing.
  /// </summary>
  internal static class Presence
  {
    /// <summary>By player id: host, then joiners.</summary>
    private static readonly Color[] Colors =
    {
      new Color(1f, 0.62f, 0.2f),   // orange
      new Color(0.35f, 0.75f, 1f),  // blue
      new Color(0.55f, 0.95f, 0.4f), // green
      new Color(1f, 0.45f, 0.75f),  // pink
    };

    /// <summary>Where each cursor is drawn (world), easing towards the last update so 15 Hz looks smooth.</summary>
    private static readonly Dictionary<byte, Vector2> Shown = new Dictionary<byte, Vector2>();
    private static GUIStyle _nameStyle;

    // The game's arrow copied out of its sprite sheet. Drawn as a GUIStyle background, because
    // GUI.DrawTexture* needs a type Unity stripped from the game (Internal_DrawTextureArguments).
    private static Sprite _arrowFrom;
    private static GUIStyle _arrow, _dot;
    private static bool _broken;

    public static Color ColorOf(byte id) => Colors[id % Colors.Length];

    public static void Init()
    {
      MelonEvents.OnGUI.Subscribe(Draw, 50); // under TinyLib's menus (100)
    }

    /// <summary>Every frame: hands the local mouse to the session (hidden when there's no farm or the window isn't focused).</summary>
    public static void SendLocal(Session session)
    {
      var manager = Manager.instance;
      Vector3 mouse = Input.mousePosition;
      bool visible = manager != null && FarmTransfer.InFarm && Manager.mainCamera != null && Application.isFocused
                     && mouse.x >= 0 && mouse.y >= 0 && mouse.x <= Screen.width && mouse.y <= Screen.height;
      session.SetLocalCursor(visible, visible ? manager.mousePos.x : 0f, visible ? manager.mousePos.y : 0f);
    }

    private static void Draw()
    {
      if (_broken || Event.current.type != EventType.Repaint) return;
      try { DrawAll(); }
      catch (Exception e)
      {
        // Once, not every frame. Type + message only: see notes/notes.md on formatting exceptions.
        _broken = true;
        MelonLogger.Warning($"Can't draw other players' cursors, turned off until restart: {Commands.Describe(e)}");
      }
    }

    private struct ChatLine { public string Text; public Color Color; public float At; }
    private static readonly List<ChatLine> ChatLines = new List<ChatLine>();
    private static GUIStyle _chatStyle;
    private const int ChatShown = 6;
    private const float ChatSeconds = 12f;

    public static void AddChat(byte id, string name, string text) => AddLine(id, $"{name}: {text}");

    /// <summary>A line in the chat box without a "name:" prefix, e.g. "Alex joined.", in the player's colour.</summary>
    public static void AddLine(byte id, string text)
    {
      ChatLines.Add(new ChatLine { Text = text, Color = ColorOf(id), At = Time.unscaledTime });
      if (ChatLines.Count > ChatShown) ChatLines.RemoveAt(0);
    }

    /// <summary>Recent chat, bottom left, fading out (unscaled time: the game speed goes up to 8x).</summary>
    private static void DrawChat()
    {
      if (ChatLines.Count == 0) return;
      if (_chatStyle == null) _chatStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, wordWrap = true, richText = false };
      float width = Mathf.Min(520f, Screen.width * 0.4f), y = Screen.height * 0.75f;
      Color old = GUI.color;
      for (int i = ChatLines.Count - 1; i >= 0; i--)
      {
        var line = ChatLines[i];
        float alpha = Mathf.Clamp01(ChatSeconds - (Time.unscaledTime - line.At));
        if (alpha <= 0f) continue;
        var content = new GUIContent(line.Text);
        float h = _chatStyle.CalcHeight(content, width);
        y -= h;
        var rect = new Rect(16f, y, width, h);
        _chatStyle.normal.textColor = Color.white;
        GUI.color = new Color(0f, 0f, 0f, 0.7f * alpha);
        GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), content, _chatStyle); // shadow
        GUI.color = new Color(line.Color.r, line.Color.g, line.Color.b, alpha);
        GUI.Label(rect, content, _chatStyle);
      }
      GUI.color = old;
    }

    private static void DrawAll()
    {
      var session = TinyMultiplayerMod.Session;
      if (session.State == SessionState.Offline) ChatLines.Clear(); else DrawChat();
      Camera cam = Manager.mainCamera;
      if (session.State == SessionState.Offline || cam == null || Manager.instance == null || !FarmTransfer.InFarm) { Shown.Clear(); return; }

      float ease = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 20f);
      foreach (var kv in session.Cursors)
      {
        byte id = kv.Key;
        if (id == session.LocalId) continue;
        var target = new Vector2(kv.Value.X, kv.Value.Y);
        // Ease towards the target; jump if it's far (a teleport, or the first sighting).
        Vector2 at = Shown.TryGetValue(id, out var was) && (was - target).sqrMagnitude < 100f ? Vector2.Lerp(was, target, ease) : target;
        Shown[id] = at;
        Vector3 screen = cam.WorldToScreenPoint(new Vector3(at.x, at.y, 0f));
        DrawCursor(new Vector2(screen.x, Screen.height - screen.y), ColorOf(id), NameOf(session, id));
      }
      foreach (byte gone in Shown.Keys.Where(id => !session.Cursors.ContainsKey(id)).ToList()) Shown.Remove(gone);
    }

    public static string NameOf(Session session, byte id)
    {
      foreach (var p in session.Players) if (p.Id == id) return p.Name;
      return "Player " + id;
    }

    /// <summary>The game's arrow (CursorHandler.baseCursor) tinted, at the size the game draws its own; a dot if it's not there.</summary>
    private static void DrawCursor(Vector2 at, Color color, string name)
    {
      Color old = GUI.color;
      GUI.color = color;
      float height;
      Sprite sprite = CursorHandler.instance != null ? CursorHandler.instance.baseCursor : null;
      GUIStyle arrow = sprite != null ? ArrowStyle(sprite) : null;
      if (arrow != null)
      {
        height = GameCursorHeight(sprite);
        float width = height * sprite.rect.width / sprite.rect.height;
        // The game puts the sprite's pivot on the mouse.
        Vector2 pivot = sprite.pivot / new Vector2(sprite.rect.width, sprite.rect.height);
        arrow.Draw(new Rect(at.x - pivot.x * width, at.y - (1f - pivot.y) * height, width, height), false, false, false, false);
      }
      else
      {
        height = 10f;
        if (_dot == null) _dot = new GUIStyle { normal = { background = Texture2D.whiteTexture } };
        _dot.Draw(new Rect(at.x - 5f, at.y - 5f, 10f, 10f), false, false, false, false);
      }

      if (_nameStyle == null) _nameStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, wordWrap = false, richText = false };
      var content = new GUIContent(name);
      Vector2 size = _nameStyle.CalcSize(content);
      var label = new Rect(at.x + height * 0.5f, at.y + height * 0.6f, size.x, size.y);
      GUI.color = new Color(0f, 0f, 0f, 0.7f);
      _nameStyle.normal.textColor = Color.white;
      GUI.Label(new Rect(label.x + 1f, label.y + 1f, label.width, label.height), content, _nameStyle); // shadow
      GUI.color = color;
      GUI.Label(label, content, _nameStyle);
      GUI.color = old;
    }

    /// <summary>A style whose background is the sprite's pixels (copied once; point-filtered, so it scales crisply).</summary>
    private static GUIStyle ArrowStyle(Sprite sprite)
    {
      if (_arrow != null && _arrowFrom == sprite) return _arrow;
      Rect r = sprite.textureRect;
      int w = Mathf.RoundToInt(r.width), h = Mathf.RoundToInt(r.height), x0 = Mathf.RoundToInt(r.x), y0 = Mathf.RoundToInt(r.y);
      Color32[] all = TextureSources.ReadPixels(sprite.texture);
      int tw = sprite.texture.width;
      var pixels = new Color32[w * h];
      for (int y = 0; y < h; y++)
      for (int x = 0; x < w; x++)
        pixels[y * w + x] = all[(y0 + y) * tw + x0 + x];
      var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
      {
        name = "TinyMultiplayer_Cursor", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave,
      };
      tex.SetPixels32(pixels);
      tex.Apply();
      _arrow = new GUIStyle { normal = { background = tex } };
      _arrowFrom = sprite;
      return _arrow;
    }

    /// <summary>On-screen height of the game's own cursor image, in pixels (its canvas is screen space).</summary>
    private static float GameCursorHeight(Sprite sprite)
    {
      var image = CursorHandler.instance.cursorUISpr;
      if (image != null)
      {
        var corners = new Vector3[4];
        image.rectTransform.GetWorldCorners(corners);
        float h = Mathf.Abs(corners[1].y - corners[0].y);
        if (h > 1f) return h;
      }
      return sprite.rect.height * 2f;
    }
  }
}
