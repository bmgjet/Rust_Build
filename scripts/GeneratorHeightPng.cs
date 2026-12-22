using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RustBuild;

// procstep23: "Use a PNG heightmap" for the Height Map step — on the generator window's Heightmap tab (before a run) and as a
// tab of the step-by-step Regen window of the height step. Same options and conversion as File ▸ Import ▸ Heightmap (PNG)
// (HeightmapImport.cs HmiConvert: island (MapGenny) or raw, levels, invert / flip, ocean cuts, coast blur, edge fade,
// smoothing) with a preview. The settings are the generator's hm.* keys, so a normal generation, Rerun Generation Steps and
// Step by Step all use it (GenApplyExtras → cfg.CustomHeight, applied right after the Height Map step; later steps build on it).
public partial class Main
{
    static readonly GenField[] HpFields =
    {
        new GenField("hm.mode", "Image conversion (0 = island, 1 = raw)", GenKind.Int, "0", 0, 1, 1),
        new GenField("hm.coastthreshold", "Coast threshold (pixel brightness)", GenKind.Int, "15", 0, 128, 1),
        new GenField("hm.coastradius", "Coast blur radius (px)", GenKind.Int, "4", 1, 16, 1),
        new GenField("hm.edge", "Edge fade (px, 0 = off)", GenKind.Int, "0", 0, 400, 1),
        new GenField("hm.lastpath", "Last heightmap image", GenKind.Text, ""),
    };

    /// <summary>The Import Heightmap window's settings from the generator's hm.* keys.</summary>
    HmSettings HpGenSettings() => new HmSettings
    {
        Mode = System.Math.Clamp((int)GenF("hm.mode", 0), 0, 1), MinH = GenF("hm.min", -2f), MaxH = GenF("hm.max", 200f), Smooth = (int)GenF("hm.smooth", 20), Cuts = (int)GenF("hm.cuts", 40),
        Offshore = GenF("hm.offshore", -30f), SeaBed = GenF("hm.floor", -35f), Water = GenF("hm.water", 0f), CoastBlur = GenBool("hm.coastblur"),
        CoastThreshold = (int)GenF("hm.coastthreshold", 15), CoastRadius = (int)GenF("hm.coastradius", 4), EdgePixels = (int)GenF("hm.edge", 0),
        Invert = GenBool("hm.invert"), FlipV = GenBool("hm.flipv"), Normalize = GenBool("hm.normalize"),
    };

    string HpPath => GenS("hm.path").Trim().Trim('"');

    void HpSet(string key, string v) { _genValues[key] = v; SaveGenSettings(); }

    // ---------------------------------------------------------------- the section (generator Heightmap tab / Regen tab)
    int _hpPrevGen;
    Control HpPngSection()
    {
        var inv = GenInv;
        var box = new VBoxContainer { Name = "HpPng", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 4);
        var use = new CheckBox { Name = "HpUse", Text = "Use a PNG heightmap instead of the generated height map", ButtonPressed = HpPath.Length > 0,
            TooltipText = "The Height Map step makes the terrain from your image (like File ▸ Import ▸ Heightmap); biomes, rivers, roads, monuments … are generated on it. Works for Generate New Map, Rerun Generation Steps and Step by Step." };
        box.AddChild(use);
        var fileRow = new HBoxContainer();
        var path = new LineEdit { Name = "HpPath", Text = HpPath.Length > 0 ? HpPath : GenS("hm.lastpath"), PlaceholderText = "PNG / JPG heightmap image", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(300, 0) };
        fileRow.AddChild(path);
        var browse = new Button { Text = "Browse…", TooltipText = "Choose the heightmap image" };
        fileRow.AddChild(browse);
        box.AddChild(fileRow);
        var info = new Label { Name = "HpInfo", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(480, 0), Modulate = new Color(0.75f, 0.85f, 0.95f) };
        box.AddChild(info);

        var tex = new TextureRect { Name = "HpPreview", CustomMinimumSize = new Vector2(200, 200), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        var stats = new Label { Name = "HpStats", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(260, 0) };
        var opts = new VBoxContainer();
        box.AddChild(opts);
        var islandOnly = new List<Control>();
        var mode = new OptionButton { Name = "HpMode", TooltipText = "Island: island conversion (levels, ocean cuts, coast, smoothing). Raw: the image's grey straight to height (a packed 16-bit export comes back exact)." };
        mode.AddItem("Island"); mode.AddItem("Raw (direct)");
        mode.Selected = System.Math.Clamp((int)GenF("hm.mode", 0), 0, 1);
        opts.AddChild(Row("Mode", mode, false));
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 10);
        void Spin(string key, string label, double min, double max, double step, string suffix, string tip, bool island = true)
        {
            var l = new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass, CustomMinimumSize = new Vector2(160, 0) };
            var sb = new SpinBox { Name = "Hp_" + key, MinValue = min, MaxValue = max, Step = step, Suffix = suffix, TooltipText = tip, CustomMinimumSize = new Vector2(150, 0), SelectAllOnFocus = true };
            sb.Value = GenF(key, 0f);
            sb.ValueChanged += v => { HpSet(key, step >= 1 ? ((long)v).ToString(inv) : v.ToString("0.###", inv)); Preview(0.35); };
            grid.AddChild(l); grid.AddChild(sb);
            if (island) { islandOnly.Add(l); islandOnly.Add(sb); }
        }
        void Check(string key, string label, string tip, bool island = true)
        {
            var cb = new CheckBox { Name = "Hp_" + key, Text = label, ButtonPressed = GenBool(key), TooltipText = tip };
            cb.Toggled += on => { HpSet(key, on ? "true" : "false"); Preview(0); };
            grid.AddChild(cb); grid.AddChild(new Control());
            if (island) { islandOnly.Add(cb); islandOnly.Add((Control)grid.GetChild(grid.GetChildCount() - 1)); }
        }
        Spin("hm.min", "Min height", -200, 100, 0.5, " m", "Height of black pixels");
        Spin("hm.max", "Max height", 1, 500, 1, " m", "Height of white pixels above sea level. 500 m is the top: Rust's terrain is 1000 m tall with the sea in the middle");
        Check("hm.normalize", "Normalize levels", "Stretch the darkest…brightest pixel of the image to the full min…max range");
        Check("hm.invert", "Invert", "Swap black and white", false);
        Check("hm.flipv", "Flip vertically", "Image top = north by default", false);
        Spin("hm.water", "Water level", -50, 50, 0.5, " m", "Sea level the coast cuts and beach smoothing work from");
        Spin("hm.cuts", "Ocean cuts", 0, 120, 1, "", "Rings of sea floor cut down away from the shore");
        Spin("hm.offshore", "Offshore depth", -200, 0, 0.5, " m", "Depth of the open sea beyond the cuts");
        Spin("hm.floor", "Sea bed", -300, 0, 0.5, " m", "Lowest sea floor; the map edge fades to it");
        Check("hm.coastblur", "Soften coastline", "Blur the dark pixels along the coast before conversion");
        Spin("hm.coastthreshold", "Coast threshold", 0, 128, 1, "", "Pixels at or below this brightness are blurred");
        Spin("hm.coastradius", "Coast blur radius", 1, 16, 1, " px", "Box blur radius of the coastline");
        Spin("hm.edge", "Edge fade", 0, 400, 1, " px", "Fade the outer pixels of the map into the sea bed (0 = off)");
        Spin("hm.smooth", "Smooth passes", 0, 100, 1, "", "Whole-map smoothing passes, with extra beach passes");
        opts.AddChild(grid);
        var prevRow = new HBoxContainer();
        prevRow.AddThemeConstantOverride("separation", 8);
        prevRow.AddChild(tex);
        var pv = new VBoxContainer();
        pv.AddChild(stats);
        var defs = new Button { Text = "Defaults", TooltipText = "The import window's default conversion settings (the image stays)" };
        defs.Pressed += () =>
        {
            foreach (var f in GenTabs.SelectMany(t => t.fields).Where(f => f.Key.StartsWith("hm.") && f.Key != "hm.path" && f.Key != "hm.lastpath")) _genValues[f.Key] = f.Def;
            SaveGenSettings(); HpRebuild(box);
        };
        pv.AddChild(defs);
        prevRow.AddChild(pv);
        opts.AddChild(prevRow);

        void Sync()
        {
            bool on = HpPath.Length > 0;
            use.SetPressedNoSignal(on);
            opts.Visible = on;
            foreach (var c in islandOnly) c.Visible = mode.Selected == 0;
            string p = on ? HpPath : path.Text.Trim().Trim('"');
            info.Text = !on ? "Off: the Height Map step makes the terrain from the seed." : !System.IO.File.Exists(p) ? "Image not found: " + p : $"{System.IO.Path.GetFileName(p)} → the terrain of the Height Map step";
        }
        void Preview(double delay)
        {
            Sync();
            int gen = ++_hpPrevGen;
            string p = HpPath;
            if (p.Length == 0 || !System.IO.File.Exists(p)) { tex.Texture = null; stats.Text = ""; return; }
            var s = HpGenSettings();
            GetTree().CreateTimer(delay).Timeout += async () =>
            {
                if (gen != _hpPrevGen || !IsInstanceValid(tex)) return;
                stats.Text = "computing…";
                var src = GenLoadHeightImage(p, out int w, out int h);
                if (src == null) { stats.Text = "image unreadable"; return; }
                int res = _heightRaw != null && _genRerun ? _heightRes : 513;
                string st = ""; Image img = null;
                try
                {
                    var hm = await Task.Run(() => HmiConvert(src, w, h, res, s, () => gen != _hpPrevGen));
                    if (hm != null) img = await Task.Run(() => HmiPreviewImage(hm, res, out st));
                }
                catch (System.Exception ex) { GD.PrintErr("[hmpng] " + ex.Message); }
                if (img == null || gen != _hpPrevGen || !IsInstanceValid(tex)) return;
                tex.Texture = ImageTexture.CreateFromImage(img);
                stats.Text = $"Preview ({w}×{h} image): {st}";
            };
        }
        void SetPath(string p)
        {
            p = (p ?? "").Trim().Trim('"');
            path.Text = p;
            if (p.Length > 0) { _genValues["hm.lastpath"] = p; HpSet("hm.path", p); }
            Preview(0);
        }
        use.Toggled += on =>
        {
            if (!on) { if (HpPath.Length > 0) _genValues["hm.lastpath"] = HpPath; HpSet("hm.path", ""); Preview(0); return; }
            string p = path.Text.Trim().Trim('"');
            if (p.Length > 0 && System.IO.File.Exists(p)) SetPath(p);
            else { use.SetPressedNoSignal(false); HpBrowse(SetPath); }
        };
        path.TextSubmitted += t => SetPath(t);
        path.FocusExited += () => { if (use.ButtonPressed && path.Text.Trim().Trim('"') != HpPath) SetPath(path.Text); };
        browse.Pressed += () => HpBrowse(SetPath);
        mode.ItemSelected += i => { HpSet("hm.mode", i.ToString(inv)); Preview(0); };
        Sync();
        Preview(0.1);
        return box;

        HBoxContainer Row(string label, Control c, bool island)
        {
            var r = new HBoxContainer();
            r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(160, 0) });
            c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; r.AddChild(c);
            if (island) islandOnly.Add(r);
            return r;
        }
    }

    void HpRebuild(Control box)
    {
        var parent = box.GetParent();
        if (parent == null) return;
        int at = box.GetIndex();
        parent.RemoveChild(box); box.QueueFree();
        var nb = HpPngSection(); parent.AddChild(nb); parent.MoveChild(nb, at);
    }

    void HpBrowse(System.Action<string> picked)
    {
        var dlg = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, Filters = new[] { "*.png, *.jpg, *.jpeg ; Heightmap image" }, UseNativeDialog = true, Title = "Heightmap image for the Height Map step" };
        string last = GenS("hm.lastpath");
        try { if (last.Length > 0 && System.IO.Directory.Exists(System.IO.Path.GetDirectoryName(last))) dlg.CurrentDir = System.IO.Path.GetDirectoryName(last); } catch { }
        dlg.FileSelected += f => { picked(f); dlg.QueueFree(); };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg); dlg.PopupCentered(new Vector2I(900, 600));
    }

    /// <summary>Regen window tab of the Height Map step.</summary>
    Control HpPngTab()
    {
        var scroll = new ScrollContainer { Name = "PNG Heightmap", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        scroll.AddChild(HpPngSection());
        return scroll;
    }
}
