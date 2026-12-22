using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// hmsize38: the procedural window is rebuilt when Cargo path / Double check (and seed, presets, defaults…) change: it came back
// at its default 620 × 680, at its last dragged position and scrolled to the top. Size, position and scroll positions are kept now.
public partial class Main
{
    (Vector2 size, Vector2 pos, Dictionary<string, (int v, int h)> scroll) GeneratorWindowSizeKeep()
    {
        var sc = new Dictionary<string, (int, int)>();
        foreach (var n in _genPanel.FindChildren("*", "ScrollContainer", true, false))
            if (n is ScrollContainer s) sc[_genPanel.GetPathTo(s).ToString()] = (s.ScrollVertical, s.ScrollHorizontal);
        return (_genPanel.Size, _genPanel.Position, sc);
    }

    void GeneratorWindowSizeRestore((Vector2 size, Vector2 pos, Dictionary<string, (int v, int h)> scroll) k)
    {
        if (_generatorWindowSizeOff) return;
        var p = _genPanel;
        p.Size = k.size;
        void Apply()
        {
            if (!IsInstanceValid(p)) return;
            p.Position = k.pos;   // after OnFloatingMade's deferred remembered position (only updated by dragging)
            p.Size = k.size;   // never smaller than the content needs (Godot keeps the minimum)
            foreach (var (path, v) in k.scroll)
                if (p.GetNodeOrNull<ScrollContainer>(path) is ScrollContainer s) { s.ScrollVertical = v.v; s.ScrollHorizontal = v.h; }
        }
        Callable.From(Apply).CallDeferred();
        // the scroll range is known after the first layout pass
        GetTree().ProcessFrame += Once;
        void Once() { GetTree().ProcessFrame -= Once; Apply(); }
    }

    // DebugProcSize(rerun, maxPerTab): the procedural window in one mode at 700 × 600 at a moved position, every checkbox on every
    // tab clicked (real mouse clicks) and clicked back; the window must keep its size. The settings file is restored at the end.
    // Poll HeightMapSizeResult().
    // old = without the fix (shows the bug)
    bool _generatorWindowSizeOff;

    async Task GeneratorWindowSizeRun(bool rerun, int maxPerTab)
    {
        string R(string s) { _heightMapSizeRes = s; GD.Print("[genwindow] " + s); return s; }
        string backup = System.IO.File.Exists(GenSettingsPath) ? System.IO.File.ReadAllText(GenSettingsPath) : null;
        try
        {
            GenSetMode(rerun);
            await BlobPathDrawingFrames(3);
            var want = new Vector2(700, 600); _genPanel.Size = want; _genPanel.Position = new Vector2(120, 70);
            await BlobPathDrawingFrames(3);
            want = _genPanel.Size;   // not below the content's minimum
            int clicks = 0, bad = 0; var fails = new List<string>();
            var tabs = _genPanel.FindChild("GenTabs", true, false) as TabContainer;
            int nTabs = tabs.GetTabCount();
            for (int t = 0; t < nTabs; t++)
            {
                string title = tabs.GetTabTitle(t);
                for (int i = 0; ; i++)
                {
                    tabs = _genPanel.FindChild("GenTabs", true, false) as TabContainer; tabs.CurrentTab = t;
                    await BlobPathDrawingFrames(2);
                    var page = tabs.GetChild<Control>(t);
                    var boxes = page.FindChildren("*", "CheckBox", true, false).OfType<CheckBox>().Where(c => c.IsVisibleInTree() && !c.Disabled).ToList();
                    // the extras row (Cargo path / Double check) sits above the tabs: once, with the first tab
                    if (t == 0) boxes.InsertRange(0, _genPanel.FindChildren("*", "CheckBox", true, false).OfType<CheckBox>().Where(c => c.IsVisibleInTree() && !c.Disabled && !tabs.IsAncestorOf(c)));
                    if (i >= boxes.Count || i >= maxPerTab) break;
                    var cb = boxes[i]; string name = cb.Text.Length > 0 ? cb.Text : cb.GetParent()?.GetChild(Math.Max(0, cb.GetIndex() - 1)) is Label l ? l.Text : cb.Name;
                    for (var a = cb.GetParent(); a != null; a = a.GetParent()) if (a is ScrollContainer sc) { sc.EnsureControlVisible(cb); break; }
                    await BlobPathDrawingFrames(2);
                    for (int k = 0; k < 2; k++)   // tick, then back
                    {
                        if (!IsInstanceValid(cb))   // the panel was rebuilt: same box again
                        {
                            tabs = _genPanel.FindChild("GenTabs", true, false) as TabContainer; tabs.CurrentTab = t; await BlobPathDrawingFrames(2);
                            page = tabs.GetChild<Control>(t);
                            boxes = page.FindChildren("*", "CheckBox", true, false).OfType<CheckBox>().Where(c => c.IsVisibleInTree() && !c.Disabled).ToList();
                            if (t == 0) boxes.InsertRange(0, _genPanel.FindChildren("*", "CheckBox", true, false).OfType<CheckBox>().Where(c => c.IsVisibleInTree() && !c.Disabled && !tabs.IsAncestorOf(c)));
                            if (i >= boxes.Count) break;
                            cb = boxes[i];
                            for (var a = cb.GetParent(); a != null; a = a.GetParent()) if (a is ScrollContainer sc) { sc.EnsureControlVisible(cb); break; }
                            await BlobPathDrawingFrames(2);
                        }
                        bool before = cb.ButtonPressed;
                        await HeightMapSizeClick(cb, 0.12f, 0.5f);
                        await BlobPathDrawingFrames(3);
                        clicks++;
                        bool dlg = false;   // a few ticks ask for a file first (PNG height map …): close it again
                        foreach (var w in GetTree().Root.FindChildren("*", "AcceptDialog", true, false).OfType<AcceptDialog>()) if (w.Visible) { w.Hide(); dlg = true; }
                        if (dlg) await BlobPathDrawingFrames(3);
                        bool toggled = dlg || !IsInstanceValid(cb) || cb.ButtonPressed != before;
                        var sz = _genPanel.Size;
                        if (!toggled || (sz - want).Length() > 1.5f || (_genPanel.Position - new Vector2(120, 70)).Length() > 1.5f)
                        { bad++; if (fails.Count < 8) fails.Add($"{title}/{name}: toggled={toggled} size={sz.X:0}x{sz.Y:0} pos={_genPanel.Position.X:0},{_genPanel.Position.Y:0}"); _genPanel.Size = want; _genPanel.Position = new Vector2(120, 70); await BlobPathDrawingFrames(2); }
                    }
                }
            }
            R($"{(bad == 0 && clicks > 0 ? "ok" : "FAIL")} {(rerun ? "rerun" : "new")} size={want.X:0}x{want.Y:0} tabs={nTabs} clicks={clicks} bad={bad} {string.Join(" | ", fails)}");
        }
        catch (Exception e) { R("FAIL " + e); }
        finally
        {
            _generatorWindowSizeOff = false;
            if (backup != null) { System.IO.File.WriteAllText(GenSettingsPath, backup); LoadGenSettings(); RebuildGenPanel(); }
        }
    }

    async Task HeightMapSizeClick(Control c, float fx = 0.5f, float fy = 0.5f)
    {
        var r = c.GetGlobalRect(); var p = HeightMapSizeWin(r.Position + r.Size * new Vector2(fx, fy));
        Input.ParseInputEvent(new InputEventMouseMotion { Position = p, GlobalPosition = p });
        Input.ParseInputEvent(new InputEventMouseButton { Position = p, GlobalPosition = p, ButtonIndex = MouseButton.Left, Pressed = true, ButtonMask = MouseButtonMask.Left });
        await BlobPathDrawingFrames(1);
        Input.ParseInputEvent(new InputEventMouseButton { Position = p, GlobalPosition = p, ButtonIndex = MouseButton.Left, Pressed = false });
        await BlobPathDrawingFrames(2);
    }

    string _heightMapSizeRes = "";

    Vector2 HeightMapSizeWin(Vector2 canvas)
    {
        var vs = GetViewport().GetVisibleRect().Size; var ws = (Vector2)DisplayServer.WindowGetSize();
        return canvas * new Vector2(ws.X / vs.X, ws.Y / vs.Y);
    }
}
