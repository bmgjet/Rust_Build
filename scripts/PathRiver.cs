extern alias wg;
using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;
using WGen = wg::RustWorldGen;
using NVec3 = System.Numerics.Vector3;

namespace RustBuild;

// Path Tools ▸ River tab: a river drawn or edited with the path tool gets the procedural generator's river settings and
// is applied to the terrain by the generator's own code (libs/RustWorldGen PathTerrainApplier: GenerateRiverLayout
// smoothing + resample, GenerateRiverTerrain carve, GenerateRiverTexture, GenerateRiverTopology + MarkRiverside), with
// scaleWidthWithLength like generated rivers (wider and deeper downstream, wide mouth — the river mesh already widens
// that way). Width / depth / fades / padding / width noise / water level are the path's own properties (saved with the
// map); "Generator settings" copies the procedural generator's current river settings onto the path. Flow downhill
// gives the nodes the generator's trace rule (a node is never higher than the one before it). One undo step for
// nodes + height + splat + topology.
public partial class Main
{
    bool _rvWiden = true, _rvSmoothXZ = true, _rvSmoothY = true, _rvResample = true, _rvDownhill = true, _rvCarve = true, _rvPaint = true, _rvTopo = true, _rvRiverside = true;
    Label _rvInfo; SpinBox[] _rvSpins; OptionButton _rvSplat; Button _rvApply, _rvDefaults; string _rvSig; bool _rvSync;
    static readonly string[] RvSpinNames = { "Width", "Depth", "Inner fade", "Outer fade", "Inner pad", "Outer pad", "Width noise", "Water level" };

    static bool IsRiverPath(PathViz pv) => pv != null && pv.BlobKind == 0 && PathTypeOf(pv) == "River";

    float RvGen(string key)
    {
        var d = WGen.TuneRegistry.Get(key);
        if (_genValues.TryGetValue(key, out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)) return (float)v;
        return d != null ? (float)d.Default : 0f;
    }

    static float RvGet(PD p, int f) => f switch { 0 => p.width, 1 => -p.terrainOffset, 2 => p.innerFade, 3 => p.outerFade, 4 => p.innerPadding, 5 => p.outerPadding, 6 => p.randomScale, _ => p.meshOffset };
    static void RvSet(PD p, int f, float v)
    {
        switch (f) { case 0: p.width = v; break; case 1: p.terrainOffset = -v; break; case 2: p.innerFade = v; break; case 3: p.outerFade = v; break; case 4: p.innerPadding = v; break; case 5: p.outerPadding = v; break; case 6: p.randomScale = v; break; default: p.meshOffset = v; break; }
    }

    void BuildPPRiver(VBoxContainer v)
    {
        v.AddChild(PPLabel("Rivers like the procedural generator makes them: select a river (or set Type to River and Draw New), set it up, then Apply River. The generator's own river code carves the bed, paints and marks the topology — wider and deeper downstream, so draw from the source to the mouth (Reverse in the Nodes tab flips it).", 11f, new Color(0.75f, 0.8f, 0.88f)));
        _rvInfo = PPLabel("", 12f);
        v.AddChild(_rvInfo);
        var ar = PPRow(v);
        var g = new GridContainer { Columns = 4 };
        g.AddThemeConstantOverride("h_separation", 4);
        v.AddChild(g);
        double[] min = { 0.5, -50, 0, 0, 0, 0, 0, -10 }, max = { 200, 100, 500, 1000, 100, 100, 2, 10 }, step = { 0.5, 0.1, 0.5, 1, 0.25, 0.25, 0.05, 0.05 };
        string[] tips = { "River width (generator: river.width 8). Downstream it grows up to 8× (and 3× at the mouth) like generated rivers",
            "How deep the bed is carved below the nodes (terrain offset; generator: river.depth 1.5, ×3 after 1 km)",
            "Fade from the bed edge towards the centre depth (generator: river.innerfade 16)", "Fade of the banks out to the natural terrain (generator: river.outerfade 64)",
            "Inner padding (generator 1)", "Outer padding (generator 1)", "Width noise: the width varies between this fraction and 1 along the river (generator 0.75)",
            "Water surface relative to the nodes (mesh offset; generator −0.5)" };
        _rvSpins = new SpinBox[RvSpinNames.Length];
        for (int f = 0; f < RvSpinNames.Length; f++)
        {
            int ff = f;
            var l = new Label { Text = RvSpinNames[f], TooltipText = tips[f] }; l.AddThemeFontSizeOverride("font_size", 12); g.AddChild(l);
            var sb = PP("River" + RvSpinNames[f].Replace(" ", ""), new SpinBox { MinValue = min[f], MaxValue = max[f], Step = step[f], CustomMinimumSize = new Vector2(88, 0), TooltipText = tips[f], Suffix = f == 6 ? "" : "m" });
            sb.ValueChanged += val => { if (!_rvSync) PedEdit("river " + RvSpinNames[ff].ToLowerInvariant(), p => RvSet(p, ff, (float)val)); };
            g.AddChild(sb); _rvSpins[f] = sb;
        }
        var sr = PPRow(v);
        sr.AddChild(new Label { Text = "Bed splat" });
        _rvSplat = PP("RiverSplat", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Splat painted along the river (generated rivers: Gravel)" });
        foreach (var s in SplatLayerNames) _rvSplat.AddItem(s);
        _rvSplat.ItemSelected += i => { if (!_rvSync) PedEdit("river splat", p => p.splat = 1 << (int)i); };
        sr.AddChild(_rvSplat);
        _rvDefaults = PPBtn(ar, "RiverDefaults", "Generator settings", "Copy the procedural generator's river settings (New Procedural Map ▸ Rivers) onto the selected river: width, depth, fades, padding 1/1, width noise 0.75, water level −0.5, Gravel, River topology", () => RiverGeneratorSettings());
        var c = new GridContainer { Columns = 2 };
        v.AddChild(c);
        CheckBox Chk(string name, string text, bool on, string tip, System.Action<bool> set)
        {
            var b = PP(name, new CheckBox { Text = text, ButtonPressed = on, TooltipText = tip });
            b.Toggled += x => set(x); c.AddChild(b); return b;
        }
        Chk("RiverWiden", "Widen downstream", _rvWiden, "Wider and deeper further from the source, 3× wide at the mouth (scaleWidthWithLength, as generated rivers)", x => _rvWiden = x);
        Chk("RiverDownhill", "Flow downhill", _rvDownhill, "Node heights follow the terrain but never rise (the generator's river trace rule)", x => _rvDownhill = x);
        Chk("RiverSmoothXZ", "Smooth course", _rvSmoothXZ, "Smoothen the course 4× like the generator (the nodes move)", x => _rvSmoothXZ = x);
        Chk("RiverSmoothY", "Smooth heights", _rvSmoothY, "Smoothen the node heights 8× + 8× like the generator", x => _rvSmoothY = x);
        Chk("RiverResample", "Resample 7.5 m", _rvResample, "Nodes every 7.5 m like generated rivers", x => _rvResample = x);
        Chk("RiverCarve", "Carve terrain", _rvCarve, "Carve the river bed and banks into the height map", x => _rvCarve = x);
        Chk("RiverPaint", "Paint splat", _rvPaint, "Paint the bed splat", x => _rvPaint = x);
        Chk("RiverTopo", "River topology", _rvTopo, "Mark the River topology (the editor draws water there)", x => _rvTopo = x);
        Chk("RiverRiverside", "Riverside + cliffs", _rvRiverside, "Mark Riverside on field / beach / forest within 6 cells, Cliff where steeper than 40° (MarkRiverside)", x => _rvRiverside = x);
        _rvApply = PPBtn(ar, "RiverApply", "Apply River", "Run the generator's river steps on the selected river (one undo step)", () => PedMsg(ApplyRiver(_selPath)));
        var t = new Godot.Timer { WaitTime = 0.15, Autostart = true };
        t.Timeout += () => RiverPanelRefresh(false);
        v.AddChild(t);
        RiverPanelRefresh(true);
    }

    void RiverPanelRefresh(bool force)
    {
        if (_rvInfo == null || !IsInstanceValid(_rvInfo) || (!force && !_rvInfo.IsVisibleInTree())) return;
        var pv = _selPath; bool ok = IsRiverPath(pv); var pd = ok ? pv.Data : null;
        string sig = ok ? $"{pv.GetHashCode()}|{pd.nodes.Length}|{pd.width}|{pd.terrainOffset}|{pd.innerFade}|{pd.outerFade}|{pd.innerPadding}|{pd.outerPadding}|{pd.randomScale}|{pd.meshOffset}|{pd.splat}" : "-" + _newPathMode;
        if (!force && sig == _rvSig) return;
        _rvSig = sig;
        _rvSync = true;
        for (int f = 0; f < _rvSpins.Length; f++) { _rvSpins[f].Editable = ok; if (ok) _rvSpins[f].Value = RvGet(pd, f); }
        _rvSplat.Disabled = !ok; _rvSplat.Selected = ok && pd.splat != 0 ? System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(pd.splat), 0, 7) : 7;
        _rvSync = false;
        _rvApply.Disabled = _rvDefaults.Disabled = !ok;
        if (!ok) _rvInfo.Text = _newPathMode && _newPathType == "River" ? "Drawing a river: click the terrain from the source down to the mouth, Enter to finish." : "Select a river to set it up.";
        else
        {
            float len = 0f; for (int i = 1; i < pd.nodes.Length; i++) len += new Vector2(pd.nodes[i].x - pd.nodes[i - 1].x, pd.nodes[i].z - pd.nodes[i - 1].z).Length();
            float y0 = pd.nodes[0].y, y1 = pd.nodes[^1].y;
            _rvInfo.Text = $"'{pd.name}': {pd.nodes.Length} nodes, {len:0} m, source {y0:0.0} m → mouth {y1:0.0} m{(y1 > y0 + 0.5f ? " (runs uphill — Reverse it?)" : "")}";
        }
    }

    public string RiverGeneratorSettings()
    {
        var pv = _selPath; if (!IsRiverPath(pv)) return PedFail("select a river first");
        var before = PedProps(pv.Data); var after = PedProps(pv.Data);
        after.width = RvGen("river.width"); after.terrainOffset = -RvGen("river.depth"); after.innerFade = RvGen("river.innerfade"); after.outerFade = RvGen("river.outerfade");
        after.innerPadding = 1f; after.outerPadding = 1f; after.randomScale = 0.75f; after.meshOffset = -0.5f; after.splat = 128; after.topology = 16384; after.spline = true; after.start = after.end = true;
        var op = new PathPropsOp(this, pv, before, after, "river generator settings"); op.DoRedo(); Push(op);
        RiverPanelRefresh(true);
        PedMsg($"'{pv.Data.name}': generator river settings (width {after.width:0.#} m, depth {-after.terrainOffset:0.#} m, fades {after.innerFade:0.#}/{after.outerFade:0.#})");
        return "ok";
    }

    // Node heights as the generator traces a river: walking the course in 4 m steps, the height follows the terrain but never
    // rises (y = Lerp(y, min(height, previous), Lerp(0.15, 0.95, InverseLerp(10, 0, height))) per step, as GenerateRiverLayout).
    VD[] RiverDownhill(VD[] src)
    {
        var a = CloneNodes(src);
        if (a.Length == 0) return a;
        float prev = HeightAt(a[0].x, -a[0].z), y = prev;
        a[0].y = y;
        for (int i = 1; i < a.Length; i++)
        {
            float x0 = src[i - 1].x, z0 = src[i - 1].z, dx = src[i].x - x0, dz = src[i].z - z0;
            int steps = System.Math.Max(1, Mathf.CeilToInt(Mathf.Sqrt(dx * dx + dz * dz) / 4f));
            for (int k = 1; k <= steps; k++)
            {
                float f = k / (float)steps, h = HeightAt(x0 + dx * f, -(z0 + dz * f)), m = System.Math.Min(h, prev);
                y = Mathf.Lerp(y, m, Mathf.Lerp(0.15f, 0.95f, Mathf.Clamp((10f - m) / 10f, 0f, 1f)));
                prev = m;
            }
            a[i].y = y;
        }
        return a;
    }

    string ApplyRiver(PathViz pv) => ApplyRiver(pv, _rvWiden, _rvDownhill, _rvSmoothXZ, _rvSmoothY, _rvResample, _rvCarve, _rvPaint, _rvTopo, _rvRiverside);
    string ApplyRiver(PathViz pv, bool widen, bool downhill, bool smoothXZ, bool smoothY, bool resample, bool carve, bool paint, bool topo, bool riverside)
    {
        if (!IsRiverPath(pv)) return "fail: select a river first";
        if (pv.Data.nodes.Length < 2) return "fail: a river needs at least 2 nodes";
        if (_heightRaw == null) return "fail: no terrain";
        string native = GenNativeDll(_serverRoot, ClientRoot);   // the generator's noise (river width variation) is the game's native library
        if (native == null) return "fail: " + RustNativeHint;
        WGen.RustNativeLoader.DllPath = native;
        if (_sculptTouched != null) CommitSculpt();
        if (_paintTouched != null && _paintTouchedType != 3) CommitPaint();
        if (_topoTouched != null) CommitTopoPaint();
        _paintTouched = null;
        var pd = pv.Data;
        var nodes0 = CloneNodes(pd.nodes);
        var nodesIn = downhill ? RiverDownhill(nodes0) : CloneNodes(nodes0);
        var s = new WGen.RiverApplySettings
        {
            Width = pd.width > 0.01f ? pd.width : RvGen("river.width"), InnerPadding = pd.innerPadding, OuterPadding = pd.outerPadding, InnerFade = pd.innerFade, OuterFade = pd.outerFade,
            RandomScale = pd.randomScale, TerrainOffset = pd.terrainOffset, Splat = pd.splat != 0 ? pd.splat : 128, Topology = pd.topology != 0 ? pd.topology : 16384, Spline = pd.spline,
            ScaleWithLength = widen, SmoothXZ = smoothXZ, SmoothY = smoothY, Resample = resample, Carve = carve, Paint = paint, Topo = topo, Riverside = riverside,
        };
        var lib = new WGen.TerrainStampMaps { WorldSize = _heightSize, BaseY = YOff, HeightRange = MaxH, HeightRes = _heightRes, Height = PftRev(_heightRaw, _heightRes, 1) };
        if (_splat != null && _splatRes >= 2) { lib.SplatRes = _splatRes; lib.Splat = PftRev(_splat, _splatRes, 8); }
        if (_topo != null && _topoRes >= 2 && _topoMap?.data != null) { lib.TopologyRes = _topoRes; lib.Topology = PftRev(_topo, _topoRes, 1); }
        WGen.PathApplyResult r;
        try { r = WGen.PathTerrainApplier.ApplyRiver(lib, nodesIn.Select(n => new NVec3(n.x, n.y, n.z)).ToArray(), s, pd.name ?? "River"); }
        catch (System.Exception ex) { GD.PrintErr("[river] " + ex); return "fail: " + ex.Message; }
        if (!r.Applied) return "fail: " + r.Message;
        var nodesOut = r.Points.Select(p => new VD(p.X, p.Y, p.Z)).ToArray();
        if (_undoTop < _undoStack.Count) _undoStack.RemoveRange(_undoTop, _undoStack.Count - _undoTop);
        var ops = new List<IUndoable>();
        bool nodesChanged = nodesOut.Length != nodes0.Length || nodesOut.Where((n, i) => System.Math.Abs(n.x - nodes0[i].x) > 1e-4f || System.Math.Abs(n.y - nodes0[i].y) > 1e-4f || System.Math.Abs(n.z - nodes0[i].z) > 1e-4f).Any();
        if (nodesChanged)
        {
            var nop = new PathNodesOp(this, pv, "river nodes", nodes0, nodesOut, pd.start, pd.end, pd.start, pd.end, _selPath == pv ? _selNode : -1, -1);
            nop.DoRedo(); ops.Add(nop);
        }
        int sc = Step * Chunk, hres = _heightRes, hN = 0, sN = 0, tN = 0;
        // height → SculptOp
        if (carve && !r.Height.IsEmpty)
        {
            var idx = new List<int>(); var o = new List<short>(); var n = new List<short>();
            int mi = int.MaxValue, ma = int.MinValue, mj = int.MaxValue, mb = int.MinValue;
            for (int z = r.Height.Z0; z <= r.Height.Z1; z++)
            {
                int lrow = z * hres, erow = (hres - 1 - z) * hres;
                for (int x = r.Height.X0; x <= r.Height.X1; x++)
                {
                    short nv = lib.Height[lrow + x], ov = _heightRaw[erow + x];
                    if (nv == ov) continue;
                    idx.Add(erow + x); o.Add(ov); n.Add(nv); _heightRaw[erow + x] = nv;
                    int i = hres - 1 - z; mi = System.Math.Min(mi, i); ma = System.Math.Max(ma, i); mj = System.Math.Min(mj, x); mb = System.Math.Max(mb, x);
                }
            }
            hN = idx.Count;
            if (hN > 0)
            {
                int m = 2 * Step;
                int imin = System.Math.Clamp((mi - m) / sc, 0, _chunksX - 1), imax = System.Math.Clamp((ma + m) / sc, 0, _chunksX - 1);
                int jmin = System.Math.Clamp((mj - m) / sc, 0, _chunksX - 1), jmax = System.Math.Clamp((mb + m) / sc, 0, _chunksX - 1);
                ops.Add(new SculptOp(this, idx.ToArray(), o.ToArray(), n.ToArray(), imin, imax, jmin, jmax));
                RebuildHeightRegion(imin, imax, jmin, jmax);
                float mpsH = _heightSize / (float)(hres - 1), half = _heightSize * 0.5f;
                UpdateMinimapWorldRect(-half + mj * mpsH, -half + mb * mpsH, -half + mi * mpsH, -half + ma * mpsH);
            }
        }
        // splat → PaintOp
        if (paint && !r.Splat.IsEmpty && lib.Splat != null)
        {
            int sr = _splatRes, plane = sr * sr, num = hres - 1;
            var idx = new List<int>(); var o = new List<byte>(); var n = new List<byte>();
            int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue;
            for (int p = 0; p < 8; p++)
                for (int z = r.Splat.Z0; z <= r.Splat.Z1; z++)
                {
                    int lrow = (p * sr + z) * sr, erow = (p * sr + sr - 1 - z) * sr;
                    for (int x = r.Splat.X0; x <= r.Splat.X1; x++)
                    {
                        byte nv = lib.Splat[lrow + x], ov = _splat[erow + x];
                        if (nv == ov) continue;
                        idx.Add(erow + x); o.Add(ov); n.Add(nv); _splat[erow + x] = nv;
                        int row = sr - 1 - z; minc = System.Math.Min(minc, x); maxc = System.Math.Max(maxc, x); minr = System.Math.Min(minr, row); maxr = System.Math.Max(maxr, row);
                    }
                }
            sN = idx.Count;
            if (sN > 0)
            {
                int jmin = System.Math.Clamp(minc * num / sr / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxc * num / sr / sc, 0, _chunksX - 1);
                int imin = System.Math.Clamp(minr * num / sr / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxr * num / sr / sc, 0, _chunksX - 1);
                ops.Add(new PaintOp(this, idx.ToArray(), o.ToArray(), n.ToArray(), imin, imax, jmin, jmax));
                RebuildChunkRect(imin, imax, jmin, jmax);
            }
        }
        // topology → TopoPaintOp (+ save blob)
        if (topo && !r.Topology.IsEmpty && lib.Topology != null)
        {
            int tr = _topoRes;
            var idx = new List<int>(); var o = new List<int>(); var n = new List<int>();
            for (int z = r.Topology.Z0; z <= r.Topology.Z1; z++)
            {
                int lrow = z * tr, erow = (tr - 1 - z) * tr;
                for (int x = r.Topology.X0; x <= r.Topology.X1; x++)
                {
                    int nv = lib.Topology[lrow + x], ov = _topo[erow + x];
                    if (nv == ov) continue;
                    idx.Add(erow + x); o.Add(ov); n.Add(nv); _topo[erow + x] = nv;
                }
            }
            tN = idx.Count;
            if (tN > 0)
            {
                var na = n.ToArray();
                for (int k = 0; k < tN; k++) System.Buffer.BlockCopy(na, k * 4, _topoMap.data, idx[k] * 4, 4);
                ops.Add(new TopoPaintOp(this, idx.ToArray(), o.ToArray(), na));
            }
        }
        if (ops.Count == 0) return $"'{pd.name}': nothing changed (terrain already matches)";
        // Godot world rect of the footprint for the texture / ribbon refresh
        float e = r.MaxRadius + s.OuterPadding + s.OuterFade + 4f;
        float x0 = nodesOut.Min(q => q.x) - e, x1 = nodesOut.Max(q => q.x) + e, z0 = nodesOut.Min(q => -q.z) - e, z1 = nodesOut.Max(q => -q.z) + e;
        bool water = tN > 0;
        void Refresh()
        {
            RebakeAlbedoRect(x0, x1, z0, z1);
            if (water) BuildWaterMesh();
            PathTerrainRefresh(pv, x0, x1, z0, z1);
            RiverPanelRefresh(true);
        }
        Refresh();
        ops.Insert(0, new DelegateOp("refresh", Refresh, () => { }));
        ops.Add(new DelegateOp("refresh", () => { }, Refresh));
        Push(new CompositeOp($"apply river '{pd.name}'", ops));
        string res = $"applied river '{pd.name}': {nodesOut.Length} nodes{(nodesChanged ? $" (was {nodes0.Length})" : "")}, {r.Length:0} m, widest {r.MaxRadius * 2f:0.#} m — height {hN}, splat {sN}, topology {tN} texels — one undo step";
        GD.Print("[river] " + res);
        return res;
    }
}
