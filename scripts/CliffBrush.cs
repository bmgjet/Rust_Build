extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Terrain Painter ▸ Splat ▸ Cliff tool: paints rock and cliff topology under the brush the way the world generator does
// (GenerateCliffSplat + GenerateCliffTopology), then, when the stroke ends, runs the generator's cliff steps (Coastal Cliffs,
// Coastal Cliffs Small, Cliffs Hills, Cliffs Hills Small, Cliffs Jutting, Cliffs Jutting Arctic: the ticked ones) only on
// the painted cells (RustWorldGen.BrushArea), so they place their cliff prefabs there the way they do on a new map.
// Paint and prefabs are one undo step. Needs the Rust client folder (the steps load the game's prefabs).
//   • Rock weight follows the slope: none below 30°, full at 50° (InverseLerp(30, 50, slope)); it only ever adds rock.
//   • Cliff topology where the slope is over 30° or the rock weight over 0.4, Cliffside on the cells around it.
//   • Monument and Mountain topology are left alone, as in the generator.
//   • Steepen the ground first with the Terrain Tool: flat ground gets no rock.
public partial class Main
{
    const int CliffToolId = 6;
    const int CliffSkipTopo = 0x800400;            // Monument | Mountain
    const int CliffBit = 2, CliffsideBit = 4194304;
    static readonly string[] CliffStepNames = { "Coastal Cliffs", "Coastal Cliffs Small", "Cliffs Hills", "Cliffs Hills Small", "Cliffs Jutting", "Cliffs Jutting Arctic" };
    readonly HashSet<string> _cliffStepsOn = new(CliffStepNames);
    bool[] _cliffMask;   // painted topology cells this stroke (editor rows: Godot z ascending)
    bool _cliffRunning;
    VBoxContainer _cliffBox;
    Label _cliffStatus;

    List<int> CliffSteps()
    {
        var res = new List<int>();
        try { var pipe = SbsPipe; for (int i = 0; i < pipe.Count; i++) if (_cliffStepsOn.Contains(pipe[i].Description)) res.Add(i); }
        catch (System.Exception ex) { GD.PrintErr("[cliffbrush] " + ex.Message); }
        return res;
    }

    Control CliffBrushOptions()
    {
        _cliffBox = new VBoxContainer { Visible = false };
        _cliffBox.AddChild(Header("CLIFF PREFABS (WHEN THE STROKE ENDS)"));
        var g = new GridContainer { Columns = 2 };
        foreach (var n in CliffStepNames)
        {
            string k = n;
            var cb = new CheckBox { Text = n, ButtonPressed = _cliffStepsOn.Contains(n), TooltipText = "Run the generator's '" + n + "' step on the painted area" };
            cb.Toggled += on => { if (on) _cliffStepsOn.Add(k); else _cliffStepsOn.Remove(k); };
            g.AddChild(cb);
        }
        _cliffBox.AddChild(g);
        _cliffStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(0.8f, 0.9f, 1f) };
        _cliffBox.AddChild(_cliffStatus);
        return _cliffBox;
    }

    void CliffStatus(string s) { GD.Print("[cliffbrush] " + s); if (_cliffStatus != null && IsInstanceValid(_cliffStatus)) _cliffStatus.Text = s; }

    float CliffSlopeDeg(float wx, float wz)
    {
        if (_heightRaw == null || _heightRes < 3) return 0f;
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), h0 = _heightSize * 0.5f;
        int j = Math.Clamp((int)Math.Round((wx + h0) / mps), 1, res - 2), i = Math.Clamp((int)Math.Round((wz + h0) / mps), 1, res - 2);
        float k = MaxH / 32766f / (2f * mps);
        float dx = (_heightRaw[i * res + j + 1] - _heightRaw[i * res + j - 1]) * k;
        float dz = (_heightRaw[(i + 1) * res + j] - _heightRaw[(i - 1) * res + j]) * k;
        return Mathf.RadToDeg(Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)));
    }

    int CliffTopoAt(float wx, float wz)
    {
        if (_topo == null || _topoRes < 2) return 0;
        float mps = _heightSize / (float)_topoRes, h0 = _heightSize * 0.5f;
        int c = Math.Clamp((int)Math.Floor((wx + h0) / mps), 0, _topoRes - 1), r = Math.Clamp((int)Math.Floor((wz + h0) / mps), 0, _topoRes - 1);
        return _topo[r * _topoRes + c];
    }

    float CliffRockAt(float wx, float wz)
    {
        if (_splat == null) return 0f;
        int sr = _splatRes; float mps = _splatSize / (float)sr, h0 = _splatSize * 0.5f;
        int c = Math.Clamp((int)Math.Floor((wx + h0) / mps), 0, sr - 1), r = Math.Clamp((int)Math.Floor((wz + h0) / mps), 0, sr - 1);
        return _splat[3 * sr * sr + r * sr + c] / 255f;
    }

    void PaintCliffAt(float wx, float wz)
    {
        if (_splat == null) return;
        // rock splat (layer 3), toward the generator's slope weight
        int sr = _splatRes, plane = sr * sr;
        float mps = _splatSize / (float)sr, h0 = _splatSize * 0.5f, rTex = _paintRadius / mps;
        int cc = (int)Math.Floor((wx + h0) / mps), cr = (int)Math.Floor((wz + h0) / mps), r = (int)Math.Ceiling(rTex);
        if (_paintTouched != null) StkCaptureSplat(cr - r, cr + r, cc - r, cc + r);
        System.Threading.Tasks.Parallel.For(Math.Max(0, cr - r), Math.Min(sr - 1, cr + r) + 1, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = _condActive ? 1 : -1 }, row =>
        {
            Span<float> w = stackalloc float[8];
            for (int col = Math.Max(0, cc - r); col <= Math.Min(sr - 1, cc + r); col++)
            {
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity * _strokeK * CondMask(0, col, row, sr);
                if (fall <= 1e-5f) continue;
                float px = -h0 + (col + 0.5f) * mps, pz = -h0 + (row + 0.5f) * mps;
                if ((CliffTopoAt(px, pz) & CliffSkipTopo) != 0) continue;
                float slope = CliffSlopeDeg(px, pz);
                if (slope <= 30f) continue;
                float goal = Mathf.InverseLerp(30f, 50f, slope);
                int b = row * sr + col; float sum = 0f;
                for (int j = 0; j < 8; j++) { w[j] = _splat[j * plane + b] / 255f; sum += w[j]; }
                float cur = w[3], nt = Math.Min(goal, cur + fall), d = nt - cur;
                if (d <= 1e-5f) continue;
                float other = sum - cur;
                for (int j = 0; j < 8; j++)
                {
                    if (j == 3) { w[j] = nt; continue; }
                    if (other > 1e-5f) w[j] -= d * (w[j] / other);
                    if (w[j] < 0f) w[j] = 0f;
                }
                for (int j = 0; j < 8; j++) _splat[j * plane + b] = (byte)Math.Clamp(w[j] * 255f, 0f, 255f);
            }
        });
        PaintCliffTopo(wx, wz);
    }

    // Cliff where slope > 30° or rock > 0.4 (adds only, like KeepExisting), then a one-cell Cliffside ring.
    void PaintCliffTopo(float wx, float wz)
    {
        if (_topo == null || _topoRes < 2) return;
        int tr = _topoRes; float mps = _heightSize / (float)tr, h0 = _heightSize * 0.5f, rTex = _paintRadius / mps;
        int cc = (int)Math.Floor((wx + h0) / mps), cr = (int)Math.Floor((wz + h0) / mps), r = (int)Math.Ceiling(rTex);
        if (_topoTouched != null) StkCaptureTopo(cr - r - 1, cr + r + 1, cc - r - 1, cc + r + 1);
        var cliffs = new List<int>();
        for (int row = Math.Max(0, cr - r); row <= Math.Min(tr - 1, cr + r); row++)
            for (int col = Math.Max(0, cc - r); col <= Math.Min(tr - 1, cc + r); col++)
            {
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                if (BrushFalloff(dx, dz, rTex) * CondMask(3, col, row, tr) < 0.5f) continue;
                int idx = row * tr + col, cur = _topo[idx];
                if (_cliffMask != null && _cliffMask.Length == tr * tr) _cliffMask[idx] = true;
                if ((cur & CliffSkipTopo) != 0) continue;
                float px = -h0 + (col + 0.5f) * mps, pz = -h0 + (row + 0.5f) * mps;
                if (CliffSlopeDeg(px, pz) > 30f || CliffRockAt(px, pz) > 0.4f) { _topo[idx] = cur | CliffBit; cliffs.Add(idx); }
            }
        foreach (int idx in cliffs)
        {
            int row = idx / tr, col = idx % tr;
            for (int a = -1; a <= 1; a++) for (int b = -1; b <= 1; b++)
            {
                int rr = row + a, c2 = col + b;
                if (rr < 0 || c2 < 0 || rr >= tr || c2 >= tr) continue;
                int k = rr * tr + c2;
                if ((_topo[k] & (CliffBit | CliffSkipTopo)) == 0) _topo[k] |= CliffsideBit;
            }
        }
        if (_topoMap?.data != null)
        {
            int r0 = Math.Max(0, cr - r - 1), r1 = Math.Min(tr - 1, cr + r + 1), c0 = Math.Max(0, cc - r - 1), c1 = Math.Min(tr - 1, cc + r + 1);
            OverlayTouched(r0, r1, c0, c1);   // LayerOverlay.cs
            for (int row = r0; row <= r1; row++) Buffer.BlockCopy(_topo, (row * tr + c0) * 4, _topoMap.data, (row * tr + c0) * 4, (c1 - c0 + 1) * 4);
        }
    }

    // One undo step for the stroke's rock and cliff topology (and the cliff prefabs the steps then place).
    void CommitCliffPaint()
    {
        int top = _undoTop;
        var mask = _cliffMask; _cliffMask = null;
        CommitSplatPaint();
        CommitTopoPaint();
        int n = _undoTop - top;
        if (n == 2 && _undoStack.Count == _undoTop)
        {
            var ops = new List<IUndoable> { _undoStack[top], _undoStack[top + 1] };
            _undoStack.RemoveRange(top, 2); _undoTop = top;
            Push(new CompositeOp("cliff paint", ops));
        }
        var steps = CliffSteps();
        if (mask == null || steps.Count == 0) return;
        if (!GenSourceValid) { CliffStatus("rock and Cliff topology painted; set the Rust client folder (Edit ▸ Preferences ▸ Folders) to place cliff prefabs"); return; }
        _ = CliffRunAsync(mask, _topoRes, steps, top);
    }

    async System.Threading.Tasks.Task CliffRunAsync(bool[] mask, int res, List<int> steps, int mark)
    {
        // editor rows run with Godot z; the generator's mask is south first (Unity z = -Godot z)
        var m = new bool[res * res]; bool any = false;
        for (int r = 0; r < res; r++) for (int c = 0; c < res; c++) if (mask[r * res + c]) { m[(res - 1 - r) * res + c] = true; any = true; }
        if (!any) return;
        _cliffRunning = true;
        CliffStatus("placing cliffs (" + string.Join(", ", steps.Select(i => SbsPipe[i].Description)) + ")…");
        int afterPaint = _undoTop; string msg;
        bool rules = _rerunStepsRules; _rerunStepsRules = false;
        _pmNoExtras = true;
        WGen.BrushArea.Set(m, res);
        try { msg = await RunProcManagerAsync(steps, (uint)GD.RandRange(1, int.MaxValue)); }
        finally { WGen.BrushArea.Clear(); _pmNoExtras = false; _rerunStepsRules = rules; _cliffRunning = false; }
        if (_undoTop > afterPaint) UndoFold(mark, "cliff brush");
        int placed = 0; var mm = System.Text.RegularExpressions.Regex.Match(msg ?? "", @"(\d+) prefab\(s\) placed"); if (mm.Success) placed = int.Parse(mm.Groups[1].Value);
        CliffStatus(_undoTop > mark ? placed + " cliff prefab(s) placed; paint and prefabs are one undo step" : "nothing changed: " + msg);
    }
}
