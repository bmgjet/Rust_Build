extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// hmsize38: Set Up the Terrain gets the generator's two axis angles (terrain.biomeangle / terrain.lootangle, -1 = from the seed
// like the game): the direction of the cold → arid biome gradient and of the tier 0 → tier 2 monument gradient. Set for the
// wizard's run only (the user's generator settings are restored after), arrows over the preview show both directions.
public partial class Main
{
    readonly Dictionary<string, (CheckBox seed, HSlider slider, SpinBox spin, Label note)> _terrainSetupAxesRows = new();
    Control _terrainSetupAxesArrows;

    static readonly string[] TerrainSetupAxesKeys = { "terrain.biomeangle", "terrain.lootangle" };

    void TerrainSetupAxesAngleRow(VBoxContainer list, string key)
    {
        bool biome = key == "terrain.biomeangle";
        string tip = biome ? "Compass direction of the cold side of the map (0° = north, 90° = east): snow and tundra lie that way, desert the opposite way. The arrow on the Biomes preview points from cold to arid. From seed = the direction the game picks from the seed."
            : "Compass direction of the hardest monument tier (0° = north, 90° = east): tier 2 lies that way, tier 0 the opposite way. The arrow on the Topology preview points from tier 0 to tier 2. From seed = the direction the game picks from the seed.";
        double v = TerrainSetupWizGen(key, -1);
        var r = new VBoxContainer { TooltipText = tip };
        var top = new HBoxContainer { TooltipText = tip };
        top.AddChild(new Label { Text = "      " + (biome ? "Biome angle" : "Loot (tier) angle"), CustomMinimumSize = new Vector2(190, 0) });
        var seed = new CheckBox { Text = "From seed", ButtonPressed = v < 0, TooltipText = tip };
        top.AddChild(seed);
        var note = new Label { Modulate = new Color(1, 1, 1, 0.6f), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        top.AddChild(note);
        r.AddChild(top);
        var row = new HBoxContainer { TooltipText = tip };
        row.AddChild(new Control { CustomMinimumSize = new Vector2(190, 0) });
        var slider = new HSlider { MinValue = 0, MaxValue = 360, Step = 1, Value = v < 0 ? 0 : v, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, TooltipText = tip };
        var spin = new SpinBox { MinValue = 0, MaxValue = 360, Step = 1, Value = slider.Value, Suffix = "°", CustomMinimumSize = new Vector2(90, 0), TooltipText = tip };
        slider.ValueChanged += x => { spin.SetValueNoSignal(x); spin.GetLineEdit().Text = $"{x:0} °"; TerrainSetupAxesChanged(); };
        spin.ValueChanged += x => { slider.SetValueNoSignal(x); TerrainSetupAxesChanged(); };
        seed.Toggled += _ => TerrainSetupAxesChanged();
        row.AddChild(slider); row.AddChild(spin);
        r.AddChild(row);
        list.AddChild(r);
        _terrainSetupAxesRows[key] = (seed, slider, spin, note);
        TerrainSetupAxesChanged();
    }

    // -1 = from seed (the generator's own value)
    double TerrainSetupAxesValue(string key) => !_terrainSetupAxesRows.TryGetValue(key, out var r) ? -1 : r.seed.ButtonPressed ? -1 : Math.Round(r.spin.Value) % 360;

    // the angles the generator derives from the seed (TerrainMeta.Init)
    static (float loot, float biome) TerrainSetupAxesSeedAngles(uint seed)
    {
        if (seed == 0) seed = 123456u;
        int a = wg::SeedRandom.Range(ref seed, 0, 4) * 90, b = wg::SeedRandom.Range(ref seed, -45, 46), c = wg::SeedRandom.Sign(ref seed);
        return (a, a + b + c * 90);
    }

    float TerrainSetupAxesEffective(string key)
    {
        double v = TerrainSetupAxesValue(key);
        if (v >= 0) return (float)v;
        var s = TerrainSetupAxesSeedAngles((uint)Math.Max(1, _terrainSetupWizVal.GetValueOrDefault("seed", 1)));
        return Mathf.PosMod(key == "terrain.biomeangle" ? s.biome : s.loot, 360f);
    }

    void TerrainSetupAxesChanged()
    {
        foreach (var (key, r) in _terrainSetupAxesRows)
        {
            bool fromSeed = r.seed.ButtonPressed;
            r.slider.Editable = !fromSeed; r.spin.Editable = !fromSeed;
            r.slider.Modulate = r.spin.Modulate = new Color(1, 1, 1, fromSeed ? 0.45f : 1f);
            r.note.Text = fromSeed ? $"  ({TerrainSetupAxesEffective(key):0}° for this seed)" : "";
        }
        _terrainSetupAxesArrows?.QueueRedraw();
    }

    // before the run: the wizard's angles into the generator settings (TerrainSetupWizRun restores the saved values afterwards)
    void TerrainSetupAxesApply()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var k in TerrainSetupAxesKeys) _genValues[k] = TerrainSetupAxesValue(k).ToString(inv);
    }

    void TerrainSetupAxesOverlay(TextureRect img)
    {
        _terrainSetupAxesArrows = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        _terrainSetupAxesArrows.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        img.AddChild(_terrainSetupAxesArrows);
        img.Resized += () => _terrainSetupAxesArrows.QueueRedraw();
        _terrainSetupAxesArrows.Draw += TerrainSetupAxesDrawArrows;
    }

    // measured on generated maps: both angles are compass bearings (0° = north = up in the preview, 90° = east); the loot angle
    // points at tier 2, the biome angle at the cold side (desert the opposite way)
    static Vector2 TerrainSetupAxesDir(float deg) { float a = Mathf.DegToRad(deg); return new Vector2(Mathf.Sin(a), -Mathf.Cos(a)); }

    void TerrainSetupAxesDrawArrows()
    {
        if (_terrainSetupAxesArrows == null || _terrainSetupWizView == null) return;
        int view = _terrainSetupWizView.Selected;
        if (view != 1 && view != 2) return;   // tiers on the topology preview, biomes on the biome preview
        var sz = _terrainSetupAxesArrows.Size; float side = Mathf.Min(sz.X, sz.Y);
        var c = sz * 0.5f; float len = side * 0.3f; var o0 = c - new Vector2(side, side) * 0.5f;   // the picture (kept square, centred)
        bool biome = view == 2;
        float deg = TerrainSetupAxesEffective(biome ? "terrain.biomeangle" : "terrain.lootangle");
        var d = TerrainSetupAxesDir(biome ? deg + 180f : deg);   // arrow cold → arid / tier 0 → tier 2
        Color c0 = biome ? new Color(0.75f, 0.9f, 1f) : new Color(0.4f, 0.85f, 0.4f), c1 = biome ? new Color(1f, 0.7f, 0.25f) : new Color(1f, 0.35f, 0.3f);
        var a = c - d * len; var b = c + d * len;
        var shadow = new Color(0, 0, 0, 0.6f);
        _terrainSetupAxesArrows.DrawLine(a, b, shadow, 7f, true);
        const int segs = 12;
        for (int i = 0; i < segs; i++) _terrainSetupAxesArrows.DrawLine(a.Lerp(b, i / (float)segs), a.Lerp(b, (i + 1) / (float)segs), c0.Lerp(c1, (i + 0.5f) / segs), 4f, true);
        var n = new Vector2(-d.Y, d.X);
        var head = new[] { b + d * 6f, b - d * 12f + n * 8f, b - d * 12f - n * 8f };
        _terrainSetupAxesArrows.DrawColoredPolygon(head, c1);
        _terrainSetupAxesArrows.DrawCircle(a, 4.5f, c0);
        var font = _terrainSetupAxesArrows.GetThemeDefaultFont(); int fs = 13;
        string t0 = biome ? "cold" : "tier 0", t1 = biome ? "arid" : "tier 2";
        void Txt(string s, Vector2 at, Color col)
        {
            var w = font.GetStringSize(s, HorizontalAlignment.Left, -1, fs);
            var p = (at - w * 0.5f + new Vector2(0, fs * 0.35f)).Clamp(o0 + new Vector2(2, fs), o0 + new Vector2(side - 2, side - 3) - new Vector2(w.X, 0));
            _terrainSetupAxesArrows.DrawString(font, p + new Vector2(1, 1), s, HorizontalAlignment.Left, -1, fs, shadow);
            _terrainSetupAxesArrows.DrawString(font, p, s, HorizontalAlignment.Left, -1, fs, col);
        }
        Txt(t0, a - d * 16f, c0); Txt(t1, b + d * 20f, c1);
        Txt($"{deg:0}°", o0 + new Vector2(side - 20, 10), new Color(1, 1, 1, 0.9f));
    }
}
