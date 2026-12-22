using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// misc23: Create Prefabs from PNG window — merge options, and every warning / error in red. What stops Place / Save is
// shown in red right above those buttons (they are greyed out meanwhile), e.g. too many prefabs or fewer than 2 colours.
public partial class Main
{
    static readonly Color PngRed = new(1f, 0.38f, 0.33f);
    CheckBox _pngOptCb, _pngAngCb; SpinBox _pngTol; Label _pngWarn;
    readonly List<Button> _pngBtns = new();

    void PngOptRows(VBoxContainer left)
    {
        _pngOptCb = new CheckBox { Text = "Merge into fewer, bigger cubes", ButtonPressed = _pngOpts.Optimise, FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Covers each colour with as few big cubes as possible (they may overlap). Off = one cube per row strip, as before." };
        _pngAngCb = new CheckBox { Text = "Turned cubes for slanted edges", ButtonPressed = _pngOpts.Angled, FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Slanted edges and diagonal lines become a few turned cubes instead of many small steps. Needs the same Scale X and Z." };
        _pngTol = new SpinBox { MinValue = 0, MaxValue = 30, Step = 1, Value = _pngOpts.AngleTol, Suffix = "%", CustomMinimumSize = new Vector2(80, 0),
            TooltipText = "How much of a turned cube may lie over another colour at its edges. Higher = fewer cubes, rougher edges." };
        _pngOptCb.Toggled += on => { _pngAngCb.Disabled = !on; _pngTol.Editable = on && _pngAngCb.ButtonPressed; PngChanged(); };
        _pngAngCb.Toggled += on => { _pngTol.Editable = on && _pngOptCb.ButtonPressed; PngChanged(); };
        _pngTol.ValueChanged += _ => PngChanged();
        left.AddChild(_pngOptCb);
        left.AddChild(_pngAngCb);
        var hb = new HBoxContainer();
        hb.AddChild(new Label { Text = "Edge tolerance", TooltipText = _pngTol.TooltipText, MouseFilter = Control.MouseFilterEnum.Pass });
        hb.AddChild(_pngTol);
        left.AddChild(hb);
    }

    void PngPrefabsPngSyncOpts()
    {
        if (_pngOptCb == null) return;
        _pngOpts.Optimise = _pngOptCb.ButtonPressed; _pngOpts.Angled = _pngAngCb.ButtonPressed; _pngOpts.AngleTol = (int)_pngTol.Value;
    }

    Label PngWarnLabel()
    {
        _pngWarn = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Visible = false };
        _pngWarn.AddThemeColorOverride("font_color", PngRed);
        return _pngWarn;
    }

    // status line: red for errors / warnings
    void PngSay(string text, bool bad)
    {
        if (_pngStatus == null) return;
        _pngStatus.Text = text;
        if (bad) _pngStatus.AddThemeColorOverride("font_color", PngRed); else _pngStatus.RemoveThemeColorOverride("font_color");
    }

    // why Place / Save can't be used now (null = they can)
    string PngBlock()
    {
        if (_pngSrc == null) return "Select an image first (Select PNG…).";
        if (_pngLast == null) return _pngBusy ? null : "No result yet: fix the settings above.";
        int n = _pngLast.cubes.Count;
        if (n == 0) return "Nothing to place: every pixel is the background colour or transparent.";
        if (n > PngMaxCubes)
            return $"Too many prefabs: {n:N0} (the most is {PngMaxCubes:N0}). Lower Width / Height, raise Likeness or Smoothing" +
                   (_pngOpts.Optimise ? (_pngOpts.Angled ? "" : ", or tick Turned cubes") : ", or tick Merge into fewer, bigger cubes") + ".";
        return null;
    }

    void PngWarnSync()
    {
        if (_pngWarn == null) return;
        var lines = new List<string>();
        if (PngBlock() is string why) lines.Add(why);
        if (_pngLast?.warn != null && _pngOpts.Optimise && _pngOpts.Angled) lines.Add(_pngLast.warn);
        if (_pngLast != null && _pngLast.cubes.Count > 5000 && _pngLast.cubes.Count <= PngMaxCubes) lines.Add($"{_pngLast.cubes.Count:N0} prefabs is a lot: the map gets slow to load and play.");
        _pngWarn.Text = string.Join("\n", lines);
        _pngWarn.Visible = lines.Count > 0;
        bool blocked = PngBlock() != null;
        foreach (var b in _pngBtns) b.Disabled = blocked;
    }

    string PngSummary(PngResult r, PngOpts o, long ms)
    {
        var sc = o.Scale;
        int bgN = r.cubes.Count(c => c.bg), n = r.cubes.Count;
        string count = r.before + bgN != n ? $"{r.before + bgN:N0} → {n:N0} prefabs" : $"{n:N0} prefabs";
        string turned = r.angled > 0 ? $", {r.angled:N0} turned" : "";
        string diff = r.differs >= 0.0005 ? $", {r.differs * 100:F1} % differs from the image" : "";
        return $"{System.IO.Path.GetFileName(_pngPath)}: {count} ({bgN} background{turned}), {r.h * sc.X:F2} × {r.w * sc.Z:F2} m{diff}  ({ms} ms)";
    }

}
