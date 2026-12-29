using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Color = Godot.Color;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Scene Creator (SceneCreator.cs): the shot as rows over time: the camera, everybody (path, face, looks, moves, shooting, what they say), machines, and what happens.
// Click selects, dragging moves something in time, the ruler sets the second that is shown, the wheel scrolls when there are more rows than fit.
public partial class SceneTimeline : Control
{
    public Main Own; readonly List<(Rect2 r, JsonNode n, string kind)> _hits = new(); float _scroll; JsonNode _drag; string _dragKind; float _dragOff; bool _seek; const float Left = 118, Top = 20, Row = 19;
    public override void _Ready() { MouseFilter = MouseFilterEnum.Stop; Resized += QueueRedraw; }
    float X(double t) => Left + (float)(t / Own.SceTlLen) * (Size.X - Left - 12f); float T(float x) => Mathf.Clamp((x - Left) / Mathf.Max(1f, Size.X - Left - 12f), 0f, 1f) * Own.SceTlLen;

    public override void _Draw()
    {
        if (Own == null) return; _hits.Clear(); var font = GetThemeDefaultFont(); var dim = new Color(1, 1, 1, 0.55f); DrawRect(new Rect2(0, 0, Size.X, Size.Y), new Color(0, 0, 0, 0.28f)); float len = Own.SceTlLen; float step = new[] { 0.5f, 1f, 2f, 5f, 10f, 20f, 30f, 60f, 120f }.FirstOrDefault(s => len / s < 16, 300f); for (float t = 0; t <= len + 0.001f; t += step) { DrawLine(new Vector2(X(t), 12), new Vector2(X(t), Size.Y), new Color(1, 1, 1, 0.09f)); DrawString(font, new Vector2(X(t) + 3, 13), t.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), HorizontalAlignment.Left, -1, 11, dim); }
        var rows = Own.SceTlRows(); float most = Mathf.Max(0, rows.Count * Row - (Size.Y - Top)); _scroll = Mathf.Clamp(_scroll, 0, most); float y = Top - _scroll;
        foreach (var (name, items) in rows)
        {
            if (y + Row > Top - 2 && y < Size.Y)
            {
                DrawLine(new Vector2(0, y + Row - 0.5f), new Vector2(Size.X, y + Row - 0.5f), new Color(1, 1, 1, 0.05f)); DrawString(font, new Vector2(6, y + 14), name, HorizontalAlignment.Left, Left - 12, 12, new Color(1, 1, 1, 0.85f));
                foreach (var (n, kind, from, to, text, col) in items)
                {
                    bool sel = Own.SceTlSel(n); var c = sel ? col.Lightened(0.35f) : col; float a = X(from), b = X(Math.Min(to, len)); if (to > from) { var r = new Rect2(a, y + 2.5f, Mathf.Max(6, b - a), Row - 5); DrawRect(r, c with { A = sel ? 0.95f : 0.62f }); if (sel) DrawRect(r, Colors.White, false, 1); if (r.Size.X > 26) DrawString(font, new Vector2(a + 4, y + 14), text, HorizontalAlignment.Left, r.Size.X - 6, 11, new Color(0, 0, 0, 0.9f)); _hits.Add((r, n, kind)); }
                    else { float m = y + Row / 2f - 0.5f, q = sel ? 6.5f : 5f; DrawColoredPolygon(new[] { new Vector2(a, m - q), new Vector2(a + q, m), new Vector2(a, m + q), new Vector2(a - q, m) }, c); if (sel) DrawPolyline(new[] { new Vector2(a, m - q), new Vector2(a + q, m), new Vector2(a, m + q), new Vector2(a - q, m), new Vector2(a, m - q) }, Colors.White, 1); if (text.Length > 0) DrawString(font, new Vector2(a + 8, y + 14), text, HorizontalAlignment.Left, -1, 11, c); _hits.Add((new Rect2(a - 7, y, 14, Row), n, kind)); }
                }
            }
            y += Row;
        }
        if (most > 0) DrawRect(new Rect2(Size.X - 4, Top + (Size.Y - Top) * (_scroll / (rows.Count * Row)), 3, (Size.Y - Top) * (Size.Y - Top) / (rows.Count * Row)), new Color(1, 1, 1, 0.35f)); float now = X(Own.SceTlNow); DrawLine(new Vector2(now, 0), new Vector2(now, Size.Y), new Color(1f, 0.45f, 0.3f), 1.5f); DrawColoredPolygon(new[] { new Vector2(now - 6, 0), new Vector2(now + 6, 0), new Vector2(now, 9) }, new Color(1f, 0.45f, 0.3f));
    }

    public override void _GuiInput(InputEvent e)
    {
        if (Own == null) return;
        if (e is InputEventMouseButton b)
        {
            if (b.Pressed && b.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown) { _scroll += b.ButtonIndex == MouseButton.WheelUp ? -Row * 2 : Row * 2; QueueRedraw(); AcceptEvent(); return; } if (b.ButtonIndex != MouseButton.Left) return; if (!b.Pressed) { if (_drag != null) Own.SceTlDropped(); _drag = null; _seek = false; AcceptEvent(); return; }
            if (b.Position.Y > Top) for (int i = _hits.Count - 1; i >= 0; i--) if (_hits[i].r.HasPoint(b.Position)) { _drag = _hits[i].n; _dragKind = _hits[i].kind; _dragOff = b.Position.X - X(Own.SceTlTime(_drag, _dragKind)); Own.SceTlPick(_drag, _dragKind); AcceptEvent(); return; } _seek = true; Own.SceTlSeek(T(b.Position.X)); AcceptEvent();
        }
        else if (e is InputEventMouseMotion m) { if (_seek) { Own.SceTlSeek(T(m.Position.X)); AcceptEvent(); } else if (_drag != null && Mathf.Abs(m.Relative.X) > 0) { Own.SceTlMove(_drag, _dragKind, T(m.Position.X - _dragOff), m.ShiftPressed); AcceptEvent(); } }
    }
}

public partial class Main
{
    public float SceTlLen => (float)Math.Max(0.5, SceN(SceShot, "seconds", 10)); public float SceTlNow => _sceT; public void SceTlSeek(float t) => SceSeek(t); public bool SceTlSel(JsonNode n) => ReferenceEquals(n, _sceSel);
    static bool SceSceneClock(string kind) => kind is "path3" or "turns";   // (these run on the scene's clock, which "speed" makes faster; the rest on the camera's)
    float SceTlPace => (float)Math.Max(0.05, SceN(SceShot, "speed", 1)); public float SceTlTime(JsonNode n, string kind) => (float)Math.Max(0, SceTimeOf(n, kind)) / (SceSceneClock(kind) ? SceTlPace : 1f);
    public void SceTlPick(JsonNode n, string kind) { float was = _sceT; SceSelect(n, kind); if (_scePlaying) _sceT = was; }
    public void SceTlMove(JsonNode n, string kind, float t, bool fine)
    {
        double v = MisR(t * (SceSceneClock(kind) ? SceTlPace : 1f), 2); if (!fine) v = MisR(Math.Round(v * 10) / 10, 2); if (n is JsonArray) ScePut(n, "#0", v); else { double was = SceN(n, "at"); if (SceGet(n, "until") is { } u && MisNum(u) is < 1e5 and var end) ScePut(n, "until", MisR((double)end + v - was, 2)); ScePut(n, "at", v, kind == "act" ? null : 0.0); } _sceDragging = true; SceSeek(t); SceChanged();
    }
    public void SceTlDropped() { _sceDragging = false; if (_sceSel != null) SceResort(_sceSel); SceForm(); _sceCompileAt = 1; }

    static readonly Color TlCam = new(0.4f, 0.95f, 0.9f), TlPath = new(0.75f, 0.8f, 0.85f), TlFace = new(1f, 0.8f, 0.35f), TlLook = new(0.6f, 0.75f, 1f), TlMove = new(0.6f, 0.95f, 0.55f), TlShoot = new(1f, 0.45f, 0.35f), TlSay = new(1f, 0.6f, 0.9f), TlAct = new(0.95f, 0.7f, 0.5f);
    public List<(string name, List<(JsonNode n, string kind, double from, double to, string text, Color c)> items)> SceTlRows()
    {
        var rows = new List<(string, List<(JsonNode, string, double, double, string, Color)>)>(); if (SceShot is not { } s) return rows; float pace = SceTlPace, len = SceTlLen; List<(JsonNode, string, double, double, string, Color)> Row(string name) { var l = new List<(JsonNode, string, double, double, string, Color)>(); rows.Add((name, l)); return l; } static string NameOf(JsonNode n, string kind) { var l = SceLabel(n, kind); int i = l.IndexOf("  ", StringComparison.Ordinal); return i > 0 ? l[(i + 2)..] : l; }
        void Keys(List<(JsonNode, string, double, double, string, Color)> to, JsonNode list, string kind, Color c) { foreach (var k in list as JsonArray ?? new()) if (k != null) to.Add((k, kind, SceTimeOf(k, kind) / (SceSceneClock(kind) ? pace : 1), 0, "", c)); }
        void Lasts(List<(JsonNode, string, double, double, string, Color)> to, JsonNode list, string kind, Color c) { var l = (list as JsonArray ?? new()).Where(x => x != null).OrderBy(x => SceN(x, "at")).ToList(); for (int i = 0; i < l.Count; i++) { double a = SceN(l[i], "at"), e = SceGet(l[i], "until") is { } u ? MisNum(u) ?? len : kind == "move" && SceN(l[i], "secs") > 0 ? a + SceN(l[i], "secs") : i + 1 < l.Count ? SceN(l[i + 1], "at") : len; to.Add((l[i], kind, a, Math.Max(a + 0.05, e), NameOf(l[i], kind), c)); } }
        Keys(Row("Camera"), s["camera"], "camkey", TlCam); var acts = (s["do"] as JsonArray ?? new()).Where(a => a != null).ToList();
        foreach (var p in s["people"] as JsonArray ?? new())
        {
            string who = SceS(p, "who"); var r = Row(who); Keys(r, p["path"], "path3", TlPath); Keys(r, p["turns"], "turns", TlLook); var say = acts.Where(a => SceS(a, "what") == "say" && SceS(a, "who") == who && SceS(a, "when").Length == 0).ToList(); if (say.Count > 0) { var v = Row("   voice"); foreach (var a in say) { double at = SceN(a, "at"); v.Add((a, "act", at, at + Math.Max(0.3, SceVoiceSeconds(SceS(a, "item"), SceS(a, "text"), (float)SceN(a, "secs", 3))), (SceS(a, "item").Length > 0 ? "♪ " : "") + (SceS(a, "text") is { Length: > 0 } t ? t : SceS(a, "item")), TlSay)); } }
            foreach (var (key, kind, title, c) in new[] { ("feel", "feel", "   face", TlFace), ("look", "look", "   looks at", TlLook), ("body", "move", "   moves", TlMove), ("shoot", "shoot", "   shoots", TlShoot), ("hands", "hand", "   hands", TlMove), ("bones", "bone", "   bones", TlMove), ("mouth", "mouth", "   mouth", TlSay) }) if (p[key] is JsonArray { Count: > 0 } l) Lasts(Row(title), l, kind, c);
        }
        foreach (var m in s["machines"] as JsonArray ?? new()) Keys(Row(SceLabel(m, "machine")), m["path"], "path3", TlPath); foreach (var m in s["animals"] as JsonArray ?? new()) Keys(Row(SceS(m, "type")), m["path"], "path3", TlPath); foreach (var m in s["props"] as JsonArray ?? new()) if (m["path"] is JsonArray { Count: > 0 } pp) Keys(Row(SceLabel(m, "prop")), pp, "path3", TlPath);
        // what happens: as few rows as keep the words apart
        var ends = new List<(double end, List<(JsonNode, string, double, double, string, Color)> l)>(); foreach (var a in acts.Where(a => SceS(a, "what") != "say" || SceS(a, "when").Length > 0 || (s["people"] as JsonArray ?? new()).All(p => SceS(p, "who") != SceS(a, "who"))).OrderBy(a => SceN(a, "at"))) { string t = (SceS(a, "when") is { Length: > 0 } w ? "⚡" + w + ": " : "") + SceS(a, "what") + (SceS(a, "who") is { Length: > 0 } who ? " " + who : ""); double at = SceN(a, "at"), end = at + (t.Length * 6.5 + 16) / Math.Max(100, _sceLine.Size.X - 130) * len; int i = ends.FindIndex(x => x.end <= at); if (i < 0) { ends.Add((0, Row(ends.Count == 0 ? "What happens" : ""))); i = ends.Count - 1; } ends[i].l.Add((a, "act", at, 0, t, TlAct)); ends[i] = (end, ends[i].l); }
        return rows;
    }
}
