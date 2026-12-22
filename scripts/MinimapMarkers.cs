using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Minimap overlay: monument icons / names (like the in-game map), blue monument_marker markers, and free marks other
// features can add (co-op players). Drawn by a Control laid over the minimap TextureRect (below the camera arrow).
// Marker API for other features — positions are Godot world space, keys are caller-chosen:
//   MinimapSetMark("coop:7", pos, color, "Bob", yawRad)   add or move a mark (yaw = NaN → dot, else arrow)
//   MinimapRemoveMark("coop:7");  MinimapClearMarks("coop:")   remove one / all with a key prefix
// Clicking a monument or marker selects it and focuses the camera; anywhere else keeps the click-to-jump.
public partial class Main
{
    public sealed class MinimapMark { public string Key, Label; public Vector3 World; public Color Color; public float Yaw = float.NaN; }
    readonly Dictionary<string, MinimapMark> _mmMarks = new();
    Control _mmOverlay;
    readonly List<(Vector2 p, float r, Inst ins, string tip)> _mmHits = new();   // last drawn clickable spots

    public void MinimapSetMark(string key, Vector3 world, Color color, string label, float yaw)
    {
        if (!_mmMarks.TryGetValue(key, out var m)) _mmMarks[key] = m = new MinimapMark { Key = key };
        m.World = world; m.Color = color; m.Label = label; m.Yaw = yaw;
        _mmOverlay?.QueueRedraw();
    }
    public void MinimapRemoveMark(string key) { if (_mmMarks.Remove(key)) _mmOverlay?.QueueRedraw(); }
    public void MinimapClearMarks(string prefix)
    {
        var dead = new List<string>();
        foreach (var k in _mmMarks.Keys) if (k.StartsWith(prefix)) dead.Add(k);
        foreach (var k in dead) _mmMarks.Remove(k);
        _mmOverlay?.QueueRedraw();
    }

    Vector2 MmPx(Vector3 w)
    {
        float half = _heightSize * 0.5f;
        return new Vector2((w.X + half) / _heightSize * MinimapSize, (w.Z + half) / _heightSize * MinimapSize);
    }

    void EnsureMinimapOverlay()
    {
        if (_mmOverlay != null || _minimapRect == null) return;
        _mmOverlay = new Control { Name = "MinimapOverlay", MouseFilter = Control.MouseFilterEnum.Pass, ClipContents = true };
        _mmOverlay.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _minimapRect.AddChild(_mmOverlay);
        _minimapRect.MoveChild(_mmOverlay, 0);   // under the camera arrow
        _mmOverlay.Draw += DrawMinimapOverlay;
        _mmOverlay.GuiInput += MinimapOverlayInput;
        // Title row gets the 3D monument label toggle (View ▸ Overlays ▸ Monument Labels).
        if (_minimapRect.GetParent() is VBoxContainer vb && vb.GetChildCount() > 0 && vb.GetChild(0) is Label title)
        {
            var hb = new HBoxContainer();
            vb.AddChild(hb); vb.MoveChild(hb, 0);
            vb.RemoveChild(title); hb.AddChild(title);
            title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _monLabelBtn = new Button { Text = "Labels", ToggleMode = true, ButtonPressed = _monLabelsOn, Flat = false, FocusMode = Control.FocusModeEnum.None,
                TooltipText = "Monument labels in the 3D view (click a label to select and focus it). Also View ▸ Overlays ▸ Monument Labels." };
            _monLabelBtn.AddThemeFontSizeOverride("font_size", 11);
            _monLabelBtn.AddThemeColorOverride("font_pressed_color", new Color(1f, 0.85f, 0.3f));
            _monLabelBtn.AddThemeColorOverride("font_hover_pressed_color", new Color(1f, 0.9f, 0.45f));
            _monLabelBtn.Toggled += on => SetMonumentLabels(on);
            hb.AddChild(_monLabelBtn);
        }
    }

    void MinimapOverlayInput(InputEvent e)
    {
        if (_captured) return;
        if (e is InputEventMouseMotion mm)
        {
            var h = MmHitAt(mm.Position);
            string tip = h?.tip ?? "";
            if (_mmOverlay.TooltipText != tip) _mmOverlay.TooltipText = tip;
        }
        else if (e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            var h = MmHitAt(mb.Position);
            if (h?.ins == null) return;   // falls through to the minimap's click-to-jump
            _mmOverlay.AcceptEvent();
            SelectAndFocus(h.Value.ins);
        }
    }

    (Vector2 p, float r, Inst ins, string tip)? MmHitAt(Vector2 p)
    {
        (Vector2 p, float r, Inst ins, string tip)? best = null; float bd = float.MaxValue;
        foreach (var h in _mmHits)
        {
            float d = h.p.DistanceTo(p);
            if (d <= h.r + 3f && d < bd) { bd = d; best = h; }
        }
        return best;
    }

    void SelectAndFocus(Inst ins)
    {
        if (!InstAlive(ins)) return;
        Select(ins);
        FocusSelected();
        GD.Print($"[monmap] select+focus {MonEntryName(ins)}");
    }

    void DrawMinimapOverlay()
    {
        _mmHits.Clear();
        if (_heightSize <= 0 || _mmOverlay == null) return;
        var font = ThemeDB.FallbackFont;
        var placed = new List<Rect2>();
        var dark = new Color(0.08f, 0.09f, 0.1f, 0.88f);
        var light = new Color(0.93f, 0.92f, 0.86f);
        var markBlue = new Color(0.15f, 0.55f, 1f);
        bool TextFits(Rect2 r)
        {
            if (r.Position.X < 0 || r.End.X > MinimapSize || r.Position.Y < 0 || r.End.Y > MinimapSize) return false;
            foreach (var q in placed) if (q.Grow(1f).Intersects(r)) return false;
            placed.Add(r); return true;
        }
        void Text(string s, Vector2 p, float off, Color c, bool rich = false)   // below the spot, else above, right, left
        {
            const int fs = 9;
            var sz = rich ? RtMeasure2D(s, font, fs) : font.GetStringSize(s, HorizontalAlignment.Left, -1, fs);   // RichTextNames.cs
            Rect2 r = default; bool ok = false;
            foreach (var at in new[] { new Vector2(p.X - sz.X * 0.5f, p.Y + off), new Vector2(p.X - sz.X * 0.5f, p.Y - off - sz.Y),
                                       new Vector2(p.X + off + 1, p.Y - sz.Y * 0.5f), new Vector2(p.X - off - 1 - sz.X, p.Y - sz.Y * 0.5f) })
                if (TextFits(r = new Rect2(at, sz))) { ok = true; break; }
            if (!ok) return;
            if (rich) { RtDraw2D(_mmOverlay, s, font, fs, r.Position, c, 3, new Color(0, 0, 0, 0.9f)); return; }
            var bl = new Vector2(r.Position.X, r.Position.Y + font.GetAscent(fs));
            _mmOverlay.DrawStringOutline(font, bl, s, HorizontalAlignment.Left, -1, fs, 3, new Color(0, 0, 0, 0.9f));
            _mmOverlay.DrawString(font, bl, s, HorizontalAlignment.Left, -1, fs, c);
        }
        // icons first reserve their spots so names never cover them
        foreach (var en in _monEntries)
        {
            if (!MonEntryLive(en)) continue;
            var p = MmPx(en.Ins.Node.GlobalPosition);
            float r = en.Marker ? 5f : (en.Icon != null ? 7f : 3f);
            placed.Add(new Rect2(p - Vector2.One * r, Vector2.One * r * 2f));
        }
        foreach (var en in System.Linq.Enumerable.OrderBy(_monEntries, e => !e.Marker))   // marker names win label space
        {
            if (!MonEntryLive(en)) continue;
            var p = MmPx(en.Ins.Node.GlobalPosition);
            if (p.X < -8 || p.Y < -8 || p.X > MinimapSize + 8 || p.Y > MinimapSize + 8) continue;
            bool sel = _selection.Contains(en.Ins);
            string name = MonEntryName(en.Ins);
            if (en.Marker)
            {
                var d = new[] { p + new Vector2(0, -6), p + new Vector2(5, 0), p + new Vector2(0, 6), p + new Vector2(-5, 0) };
                _mmOverlay.DrawColoredPolygon(d, markBlue);
                _mmOverlay.DrawPolyline(new[] { d[0], d[1], d[2], d[3], d[0] }, sel ? new Color(1f, 0.9f, 0.2f) : Colors.White, sel ? 2f : 1f);
                string rawMk = MarkerName(en.Ins);
                Text(RtHasMarkup(rawMk) ? rawMk : name, p, 6f, new Color(0.6f, 0.82f, 1f), RtHasMarkup(rawMk));   // RichTextNames.cs
                _mmHits.Add((p, 6f, en.Ins, $"Marker: {name}\nclick: select + focus"));
            }
            else if (en.Icon != null)
            {
                _mmOverlay.DrawCircle(p, 7f, dark);
                _mmOverlay.DrawArc(p, 7f, 0, Mathf.Tau, 20, sel ? new Color(1f, 0.9f, 0.2f) : new Color(light, 0.7f), sel ? 2f : 1f);
                _mmOverlay.DrawTextureRect(en.Icon, new Rect2(p - new Vector2(5, 5), new Vector2(10, 10)), false, light);
                _mmHits.Add((p, 7f, en.Ins, $"{name}\nclick: select + focus"));
            }
            else
            {
                _mmOverlay.DrawCircle(p, 3f, dark);
                _mmOverlay.DrawCircle(p, 2f, sel ? new Color(1f, 0.9f, 0.2f) : light);
                Text(name, p, 4f, light);
                _mmHits.Add((p, 5f, en.Ins, $"{name}\nclick: select + focus"));
            }
        }
        foreach (var m in _mmMarks.Values)
        {
            var p = MmPx(m.World);
            if (p.X < 0 || p.Y < 0 || p.X > MinimapSize || p.Y > MinimapSize) continue;
            if (float.IsNaN(m.Yaw)) { _mmOverlay.DrawCircle(p, 4f, Colors.Black); _mmOverlay.DrawCircle(p, 3f, m.Color); }
            else
            {
                var rot = Transform2D.Identity.Rotated(-m.Yaw);
                var tri = new[] { p + rot.BasisXform(new Vector2(0, -6)), p + rot.BasisXform(new Vector2(4, 5)), p + rot.BasisXform(new Vector2(-4, 5)) };
                _mmOverlay.DrawColoredPolygon(tri, m.Color);
                _mmOverlay.DrawPolyline(new[] { tri[0], tri[1], tri[2], tri[0] }, Colors.Black, 1f);
            }
            if (!string.IsNullOrEmpty(m.Label)) Text(m.Label, p, 5f, m.Color.Lightened(0.3f));
        }
    }
}
