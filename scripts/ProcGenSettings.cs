extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Procedural settings beyond the game's WorldConfig (both modes of the generator window: New Procedural Map and Rerun Generation Steps):
// every hard-coded generator constant RustWorldGen exposes (TuneRegistry: road/rail/river costs and sizes, monument
// spacing/counts, tiers, axis angles, underground, Multi Island, Don't double up monuments), per-step parameter
// overrides ("step.<index>.<path>" keys, e.g. step.21.MinDistanceSameType), and named presets. Values live in
// _genValues (saved to procgen_settings.json); BuildGenConfig hands them to the generator.
public partial class Main
{
    static string GenPresetDir => System.IO.Path.Combine(UserDataDir, "procgen_presets");
    static readonly System.Globalization.CultureInfo GenInv = System.Globalization.CultureInfo.InvariantCulture;

    static readonly string[] GenTuneGroupOrder = { WGen.TuneRegistry.Islands, WGen.TuneRegistry.Terrain, WGen.TuneRegistry.Roads, WGen.TuneRegistry.Rails, WGen.TuneRegistry.Rivers, WGen.TuneRegistry.Monuments, WGen.TuneRegistry.Underground, WGen.TuneRegistry.Power };

    static IEnumerable<(string tab, GenField[] fields)> GenTuneTabs()
    {
        var groups = WGen.TuneRegistry.All.GroupBy(d => d.Group).OrderBy(g => System.Array.IndexOf(GenTuneGroupOrder, g.Key) is int i && i >= 0 ? i : 99);
        foreach (var g in groups)
            yield return (g.Key == WGen.TuneRegistry.Islands ? "Multi Island" : g.Key, g.Select(d => new GenField(d.Key, d.Label,
                d.Kind == WGen.TuneKind.Bool ? GenKind.Bool : d.Kind == WGen.TuneKind.Int ? GenKind.Int : GenKind.Float,
                d.Kind == WGen.TuneKind.Bool ? (d.Default >= 0.5 ? "true" : "false") : d.Default.ToString("0.#####", GenInv),
                d.UiMin, d.UiMax, d.Step, d.Tooltip, Unbounded: !GenTuneIsChoice(d))).ToArray());
    }

    // whole numbers with a small fixed range (e.g. Multi Island "Rails on the N largest islands" 1–4) are a drop-down
    static bool GenTuneIsChoice(WGen.TuneDef d) => d.Kind == WGen.TuneKind.Int && d.HardMax > d.HardMin && d.HardMax - d.HardMin <= 7;

    /// <summary>Tunables and step parameter overrides from the settings into a generator config.</summary>
    void GenApplyTuning(WGen.WorldGenConfig cfg)
    {
        foreach (var d in WGen.TuneRegistry.All)
        {
            if (!_genValues.TryGetValue(d.Key, out var s)) continue;
            if (d.Kind == WGen.TuneKind.Bool) cfg.Tuning[d.Key] = s == "true" ? 1 : 0;
            else if (double.TryParse(s, System.Globalization.NumberStyles.Float, GenInv, out double v)) cfg.Tuning[d.Key] = v;
        }
        foreach (var kv in _genValues)
        {
            if (!kv.Key.StartsWith("step.")) continue;
            int dot = kv.Key.IndexOf('.', 5);
            if (dot < 0 || !int.TryParse(kv.Key.AsSpan(5, dot - 5), out int idx)) continue;
            if (!cfg.StepOverrides.TryGetValue(idx, out var o)) cfg.StepOverrides[idx] = o = new Dictionary<string, string>();
            o[kv.Key.Substring(dot + 1)] = kv.Value;
        }
    }

    bool GenBool(string key) => _genValues.TryGetValue(key, out var v) && v == "true";

    // ---------------------------------------------------------------- presets
    static string GenPresetFile(string name) => System.IO.Path.Combine(GenPresetDir, string.Concat(name.Split(System.IO.Path.GetInvalidFileNameChars())).Trim() + ".json");

    static List<string> GenPresetNames()
    {
        try { return Directory.Exists(GenPresetDir) ? Directory.GetFiles(GenPresetDir, "*.json").Select(f => System.IO.Path.GetFileNameWithoutExtension(f)).OrderBy(n => n, System.StringComparer.OrdinalIgnoreCase).ToList() : new List<string>(); }
        catch { return new List<string>(); }
    }

    string GenSavePreset(string name)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0) return "type a preset name first";
        try
        {
            Directory.CreateDirectory(GenPresetDir);
            File.WriteAllText(GenPresetFile(name), System.Text.Json.JsonSerializer.Serialize(GenCurrentValues(), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return $"preset '{name}' saved";
        }
        catch (System.Exception ex) { return "save failed: " + ex.Message; }
    }

    string GenLoadPreset(string name)
    {
        try
        {
            string f = GenPresetFile(name ?? "");
            if (!File.Exists(f)) return $"no preset '{name}'";
            GenSetValues(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)));
            SaveGenSettings();
            return $"preset '{name}' loaded";
        }
        catch (System.Exception ex) { return "load failed: " + ex.Message; }
    }

    string GenDeletePreset(string name)
    {
        try { File.Delete(GenPresetFile(name ?? "")); return $"preset '{name}' deleted"; }
        catch (System.Exception ex) { return "delete failed: " + ex.Message; }
    }

    Control GenPresetRow()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "Preset" });
        var list = new OptionButton { CustomMinimumSize = new Vector2(170, 0), TooltipText = "Saved setting presets (procgen_presets folder)" };
        void Fill(string select)
        {
            list.Clear();
            var names = GenPresetNames();
            if (names.Count == 0) { list.AddItem("(none saved)"); list.Disabled = true; return; }
            list.Disabled = false;
            foreach (var n in names) list.AddItem(n);
            int at = names.FindIndex(n => n.Equals(select, System.StringComparison.OrdinalIgnoreCase));
            if (at >= 0) list.Select(at);
        }
        Fill(_genLastPreset);
        row.AddChild(list);
        string Sel() => list.Disabled || list.Selected < 0 ? null : list.GetItemText(list.Selected);
        var load = new Button { Text = "Load", TooltipText = "Replace every setting with the selected preset" };
        load.Pressed += () => { var n = Sel(); if (n == null) return; _genLastPreset = n; GenStatus(GenLoadPreset(n)); RebuildGenPanel(); };
        row.AddChild(load);
        var del = new Button { Text = "Delete", Flat = true, TooltipText = "Delete the selected preset file" };
        del.Pressed += () => { var n = Sel(); if (n == null) return; GenStatus(GenDeletePreset(n)); Fill(null); };
        row.AddChild(del);
        var name = new LineEdit { PlaceholderText = "new preset name", CustomMinimumSize = new Vector2(150, 0), Text = _genLastPreset ?? "", TooltipText = "Name for Save As" };
        row.AddChild(name);
        var save = new Button { Text = "Save As", TooltipText = "Save all current settings (incl. step switches and step parameters) as a preset" };
        save.Pressed += () => { GenStatus(GenSavePreset(name.Text)); _genLastPreset = name.Text.Trim(); Fill(_genLastPreset); };
        row.AddChild(save);
        return row;
    }
    string _genLastPreset = "";

    // ---------------------------------------------------------------- step parameters
    int _genParamStep = 21;

    Control GenStepParamsTab()
    {
        var root = new VBoxContainer { Name = "Step Parameters" };
        List<WGen.PipelineEntry> pipeline = null;
        try { pipeline = WGen.WorldSetupPipeline.LoadEmbedded(); } catch { }
        if (pipeline == null) { root.AddChild(new Label { Text = "pipeline unavailable" }); return root; }
        root.AddChild(new Label { Text = "Every serialized parameter of a generator step (the game's world setup values). Changed values are saved with the settings and presets; any value is allowed.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0) });
        var top = new HBoxContainer();
        var pick = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Generator step whose parameters are shown (number of parameters, how many changed)" };
        for (int i = 0; i < pipeline.Count; i++)
        {
            int n = WGen.StepParams.Flatten(pipeline[i].Parameters).Count;
            int changed = _genValues.Keys.Count(k => k.StartsWith($"step.{i}."));
            pick.AddItem($"{i,2}. {pipeline[i].Description} ({n}{(changed > 0 ? $", {changed} changed" : "")})", i);
            if (n == 0) pick.SetItemDisabled(i, true);
        }
        _genParamStep = System.Math.Clamp(_genParamStep, 0, pipeline.Count - 1);
        pick.Select(_genParamStep);
        top.AddChild(pick);
        var resetStep = new Button { Text = "Reset step", Flat = true, TooltipText = "This step's parameters back to the game's values" };
        top.AddChild(resetStep);
        root.AddChild(top);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, CustomMinimumSize = new Vector2(580, 300) };
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 10);
        scroll.AddChild(grid);
        root.AddChild(scroll);
        void Fill()
        {
            foreach (var c in grid.GetChildren()) { grid.RemoveChild(c); c.QueueFree(); }
            int step = _genParamStep;
            foreach (var (path, def) in WGen.StepParams.Flatten(pipeline[step].Parameters))
            {
                string key = $"step.{step}.{path}";
                string defS = def switch { bool b => b ? "true" : "false", double d => d.ToString("0.######", GenInv), long l => l.ToString(GenInv), _ => def.ToString() };
                string cur = _genValues.TryGetValue(key, out var v) ? v : defS;
                var lbl = new Label { Text = path, CustomMinimumSize = new Vector2(330, 0), TooltipText = $"default {defS}", MouseFilter = Control.MouseFilterEnum.Pass };
                if (cur != defS) lbl.Modulate = new Color(1f, 0.85f, 0.5f);
                grid.AddChild(lbl);
                void Set(string s) { if (s == defS) _genValues.Remove(key); else _genValues[key] = s; lbl.Modulate = s == defS ? Colors.White : new Color(1f, 0.85f, 0.5f); SaveGenSettings(); }
                Control c;
                switch (def)
                {
                    case bool:
                    {
                        var cb = new CheckBox { ButtonPressed = cur == "true" };
                        cb.Toggled += on => Set(on ? "true" : "false");
                        c = cb; break;
                    }
                    case long or double:
                    {
                        bool isInt = def is long;
                        var sb = new SpinBox { MinValue = -1e9, MaxValue = 1e9, Step = isInt ? 1 : 0.001, AllowGreater = true, AllowLesser = true, CustomMinimumSize = new Vector2(150, 0) };
                        if (double.TryParse(cur, System.Globalization.NumberStyles.Float, GenInv, out var d)) sb.Value = d;
                        sb.ValueChanged += x => Set(isInt ? ((long)System.Math.Round(x)).ToString(GenInv) : x.ToString("0.######", GenInv));
                        c = sb; break;
                    }
                    default:
                    {
                        var le = new LineEdit { Text = cur, CustomMinimumSize = new Vector2(220, 0) };
                        le.TextChanged += t => Set(t);
                        c = le; break;
                    }
                }
                c.TooltipText = $"default {defS}";
                grid.AddChild(c);
            }
        }
        pick.ItemSelected += i => { _genParamStep = (int)i; Fill(); };
        resetStep.Pressed += () => { foreach (var k in _genValues.Keys.Where(k => k.StartsWith($"step.{_genParamStep}.")).ToList()) _genValues.Remove(k); SaveGenSettings(); Fill(); };
        Fill();
        return root;
    }

    string GenLoadAndRebuild(string name) { string r = GenLoadPreset(name); RebuildGenPanel(); return r; }
    string GenResetAll() { GenSetValues(null); SaveGenSettings(); RebuildGenPanel(); return "reset"; }
}
