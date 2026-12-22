using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// misc23:
//  • Windows built from an unnamed PanelContainer kept Godot's auto name (@PanelContainer@345221): Preferences ▸ General
//    ▸ Windows listed it as "@Container@345221" and its remembered position was keyed by a name that changes every run.
//    Such windows are named after their title when they become floating windows; stale auto names are dropped from the list.
//  • View ▸ Show Water hides every water surface: ocean + inland (as before), river path meshes, prefab WaterBody pools and
//    any other mesh drawn with the water shader, also ones built while the water is hidden (rivers rebuilt, prefabs loaded).
public partial class Main
{
    // ---------------------------------------------------------------- window names
    static bool IsAutoName(string n) => n.StartsWith("@");

    void WindowNamesNamePanel(PanelContainer p)
    {
        if (!IsAutoName(p.Name)) return;
        var parent = p.GetParent();
        string t = WindowNamesTitle(p) ?? "Window";
        // a window rebuilt in place (the old one only queued for deletion) takes over the old one's name: a second name
        // each rebuild swapped the remembered size / position / roll-up back and forth on every click
        if (parent != null)
            foreach (var c in parent.GetChildren())
                if (c != p && c is PanelContainer o && o.IsQueuedForDeletion() && !IsAutoName(o.Name) && WindowNamesTitle(o) == t)
                { string keep = o.Name; o.Name = keep + "Freed" + o.GetInstanceId(); p.Name = keep; return; }
        int dash = t.IndexOf(" — ", StringComparison.Ordinal); if (dash > 0) t = t[..dash];
        var sb = new System.Text.StringBuilder();
        bool up = true;
        foreach (char ch in t)
        {
            if (char.IsLetterOrDigit(ch)) { sb.Append(up ? char.ToUpperInvariant(ch) : ch); up = false; }
            else up = true;
            if (sb.Length >= 40) break;
        }
        string n = sb.Length > 0 ? sb + "Window" : "Window";
        if (parent != null && parent.GetNodeOrNull(n) is Node other && other != p && other.IsQueuedForDeletion()) other.Name = n + "Freed" + other.GetInstanceId();
        if (parent != null && parent.GetNodeOrNull(n) is Node other2 && other2 != p) { int k = 2; while (parent.GetNodeOrNull(n + k) != null) k++; n += k; }
        p.Name = n;
    }

    // A window about to be rebuilt: its name is freed now (QueueFree keeps it in the tree until the frame ends), so the new
    // one gets the same name and with it the remembered size / position.
    static void FreeFloating(PanelContainer p)
    {
        if (p == null || !GodotObject.IsInstanceValid(p)) return;
        p.Name = p.Name + "Freed" + p.GetInstanceId();
        p.QueueFree();
    }

    static string WindowNamesTitle(PanelContainer p) =>
        p.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Label", true, false).OfType<Label>().FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Text))?.Text;

    // WinKnownNames hook: remembered entries saved under an auto name by older versions mean nothing any more.
    void WindowNamesDropAutoNames(HashSet<string> set)
    {
        foreach (var n in set.Where(IsAutoName).ToList())
        {
            set.Remove(n); _winPos?.Remove(n); _winSize?.Remove(n); _rollPrefs?.Remove(n); _tornPrefs?.Remove(n);
        }
    }

    // ---------------------------------------------------------------- hide all water
    bool _windowNamesFlag;
    bool _waterHidden => _windowNamesFlag && GodotObject.IsInstanceValid(_waterNode) && !_waterNode.Visible;   // a new map's water starts shown
    readonly HashSet<GeometryInstance3D> _waterHid = new();
    bool _waterHook;

    bool IsWaterGeom(GeometryInstance3D g)
    {
        if (g == _waterNode || g == _inlandWaterNode) return false;
        static bool W(Godot.Material m) => m is ShaderMaterial sm && sm.Shader != null && (sm.Shader.ResourcePath == "res://shaders/water.gdshader" || sm.Shader.ResourcePath == "res://shaders/water_native.gdshader");
        if (W(g.MaterialOverride)) return true;
        if (g is MeshInstance3D mi && mi.Mesh != null)
        {
            int n = mi.Mesh.GetSurfaceCount();
            if (n == 0) return false;
            for (int i = 0; i < n; i++) { var m = mi.GetSurfaceOverrideMaterial(i) ?? mi.Mesh.SurfaceGetMaterial(i); if (!W(m)) return false; }
            return true;
        }
        return false;
    }

    void SetWaterShown(bool on)
    {
        _windowNamesFlag = !on;
        if (_waterNode != null) _waterNode.Visible = on;
        if (_inlandWaterNode != null) _inlandWaterNode.Visible = on;
        if (!_waterHook) { _waterHook = true; GetTree().NodeAdded += WaterNodeAdded; }
        if (on)
        {
            foreach (var g in _waterHid) if (GodotObject.IsInstanceValid(g)) g.Visible = !(bool)g.GetMeta("ocean_covered", false);
            _waterHid.Clear();
        }
        else if (world != null)
            foreach (var g in world.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) WaterHideOne(g);
        SyncWaterBodyVisibility();
        GD.Print($"[water] all water {(on ? "shown" : $"hidden ({_waterHid.Count} extra surfaces)")}");
    }

    void WaterHideOne(GeometryInstance3D g)
    {
        if (!g.Visible || !IsWaterGeom(g)) return;
        g.Visible = false; _waterHid.Add(g);
    }

    void WaterNodeAdded(Node n)
    {
        if (!_waterHidden || n is not GeometryInstance3D g) return;
        // materials are often set right after AddChild: look once the frame's building is done
        Callable.From(() => { if (_waterHidden && GodotObject.IsInstanceValid(g) && g.IsInsideTree() && world != null && world.IsAncestorOf(g)) WaterHideOne(g); }).CallDeferred();
    }

    // visible water surfaces (verifier)
    List<string> VisibleWater()
    {
        var l = new List<string>();
        if (_waterNode != null && _waterNode.IsVisibleInTree()) l.Add("ocean");
        if (_inlandWaterNode != null && _inlandWaterNode.IsVisibleInTree()) l.Add("inland");
        if (world != null)
            foreach (var g in world.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>())
                if (g.IsVisibleInTree() && IsWaterGeom(g) && g != _waterNode && !(_waterNode?.IsAncestorOf(g) ?? false)) l.Add(g.Name);
        return l;
    }

    // ---------------------------------------------------------------- auto names anywhere in the UI
    static readonly System.Text.RegularExpressions.Regex AutoNameRx = new(@"@[A-Za-z0-9_]+@\d+", System.Text.RegularExpressions.RegexOptions.Compiled);
    List<string> ScanAutoNames()
    {
        var hits = new List<string>();
        void Chk(Node n, string what, string s) { if (!string.IsNullOrEmpty(s) && AutoNameRx.IsMatch(s)) hits.Add($"{what} '{s}' at {GetPathTo(n)}"); }
        void Walk(Node n)
        {
            if (n is TabContainer tc) for (int i = 0; i < tc.GetTabCount(); i++) Chk(n, "tab", tc.GetTabTitle(i));
            if (n is TabBar tb) for (int i = 0; i < tb.TabCount; i++) Chk(n, "tab", tb.GetTabTitle(i));
            if (n is Label l) Chk(n, "label", l.Text);
            if (n is Button b) Chk(n, "button", b.Text);
            if (n is OptionButton ob) for (int i = 0; i < ob.ItemCount; i++) Chk(n, "option", ob.GetItemText(i));
            if (n is PopupMenu pm) for (int i = 0; i < pm.ItemCount; i++) Chk(n, "menu", pm.GetItemText(i));
            if (n is ItemList il) for (int i = 0; i < il.ItemCount; i++) Chk(n, "list", il.GetItemText(i));
            if (n is Tree tr && tr.GetRoot() is TreeItem root)
            {
                var st = new Stack<TreeItem>(); st.Push(root);
                while (st.Count > 0) { var it = st.Pop(); for (int c = 0; c < tr.Columns; c++) Chk(n, "tree", it.GetText(c)); for (var ch = it.GetFirstChild(); ch != null; ch = ch.GetNext()) st.Push(ch); }
            }
            if (n is Control c2) Chk(n, "tooltip", c2.TooltipText);
            if (n is Window w) Chk(n, "window title", w.Title);
            if (n is LineEdit le) Chk(n, "placeholder", le.PlaceholderText);
            foreach (var ch in n.GetChildren()) Walk(ch);
        }
        Walk(GetTree().Root);
        return hits;
    }

    string _windowNames;

    // ---------------------------------------------------------------- Preferences pages: padding right / bottom
    const int PrefsPadR = 18, PrefsPadB = 16;
    static MarginContainer WindowNamesPagePad(Control content)
    {
        var m = new MarginContainer { Name = "Pad", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        m.AddThemeConstantOverride("margin_right", PrefsPadR); m.AddThemeConstantOverride("margin_bottom", PrefsPadB);
        m.AddThemeConstantOverride("margin_left", 2); m.AddThemeConstantOverride("margin_top", 2);
        m.AddChild(content);
        return m;
    }

    // ---------------------------------------------------------------- verifier
    // DebugWindowNames(x0, z0): PNG cubes, Tools menu, no toolbar Find, blocked passages break in 4 hits, all water hides
    // (then DebugMiscWater2() one frame later: a water mesh built while hidden is hidden too, Show restores everything).
    MeshInstance3D _windowNamesProbe;
}
