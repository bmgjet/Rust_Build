using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using RustBuild.MapIO;

namespace RustBuild;

// Batch 11 terrain: brush size limit + [ / ] keys, and the DebugTerrain verifier / timing harness.
public partial class Main
{
    const int MaxBrushTex = 5000;   // Terrain Tool / Painter brush size limit

    HSlider _scatterRadiusSl;   // Brush Options ▸ Scatter radius

    // [ / ] keys: brush size ×0.8 / ×1.25 (at least one step), the panel control follows. The tool in use decides which brush:
    // Scatter brush → its radius (2…300 m), Prefab Brush → its radius (0…500 m), otherwise the Terrain Painter / Terrain Tool (texels).
    void BrushResizeKey(float f)
    {
        if (_scatterMode)
        {
            float r = Mathf.Clamp(Mathf.Round(_scatterRadius * f), 2f, 300f);
            if (r == _scatterRadius) r = Mathf.Clamp(_scatterRadius + (f > 1f ? 1f : -1f), 2f, 300f);
            _scatterRadius = r;
            if (_scatterRadiusSl != null && IsInstanceValid(_scatterRadiusSl)) _scatterRadiusSl.SetValueNoSignal(r);
            Notify($"Scatter radius {r:0} m", LogNotice, null, true);
            return;
        }
        if (_brushMode)
        {
            float r = Mathf.Clamp(Mathf.Round(_brushRadius * f * 2f) / 2f, 0f, 500f);
            if (r == _brushRadius) r = Mathf.Clamp(_brushRadius + (f > 1f ? 0.5f : -0.5f), 0f, 500f);
            _brushRadius = r;
            if (_brushRadiusSpin != null && IsInstanceValid(_brushRadiusSpin)) _brushRadiusSpin.SetValueNoSignal(r);
            Notify($"Prefab Brush radius {r:0.#} m", LogNotice, null, true);
            return;
        }
        bool paint = _paintMode;
        int cur = paint ? _paintSizeTex : _sculptSizeTex;
        int nv = System.Math.Clamp((int)System.Math.Round(cur * f), 1, MaxBrushTex);
        if (nv == cur) nv = System.Math.Clamp(cur + (f > 1f ? 1 : -1), 1, MaxBrushTex);
        var sl = paint ? _tpSize : _ttSize;
        if (sl != null) sl.Value = nv;   // → SliderRow: spin box + ApplySculptSize / ApplyPaintSize
        if (paint) { _paintSizeTex = nv; ApplyPaintSize(); } else { _sculptSizeTex = nv; ApplySculptSize(); }
        GD.Print($"[brush] size={nv} radius={(paint ? _paintRadius : _sculptRadius):F0}m");
    }

    // ; / ' keys: brush opacity down / up in steps of 5 % (1…100 %), the panel's Opacity slider follows. The Terrain Painter
    // while it is on, otherwise the Terrain Tool; the Scatter brush and the Prefab Brush have no opacity.
    void BrushOpacityKey(int dir)
    {
        if (_scatterMode || _brushMode) { Notify($"The {(_scatterMode ? "Scatter brush" : "Prefab Brush")} has no opacity", LogNotice, null, true); return; }
        bool paint = _paintMode;
        int cur = paint ? Mathf.RoundToInt(_paintOpacity * 100f) : Mathf.RoundToInt(Mathf.Clamp(_sculptStrength, 1f, 100f));
        // onto the next multiple of 5 in that direction
        int nv = System.Math.Clamp(dir > 0 ? (cur / 5 + 1) * 5 : ((cur + 4) / 5 - 1) * 5, 1, 100);
        var sl = paint ? _tpOpacity : _ttOpacity;
        if (sl != null && IsInstanceValid(sl)) sl.Value = nv;   // → SliderRow: spin box + the field
        if (paint) _paintOpacity = nv / 100f; else _sculptStrength = nv;
        Notify($"{(paint ? "Terrain Painter" : "Terrain Tool")} opacity {nv} %", LogNotice, null, true);
    }

}
