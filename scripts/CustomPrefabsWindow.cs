using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// cp25: Custom Prefabs (procedural placement) window.
// 1. Spot rings after undo: "Place on the open map now" left its spots marked as placed after Undo, so marking a fixed spot again
//    kept the old ring (CpFixMarkers skipped any rule that already had a spot). Undo / redo now flips the run's spots between
//    placed and preview (CpPushSpotsUndo), a fixed spot's ring follows the rule whenever it is marked, and spots of another map are
//    dropped (CustomPrefabsFixedPosition.cs CpFixMarkers; ShowCustomPrefabsWindow re-marks on reopen).
// 2. "Blend edge" (cp.blend, 0–50 m, saved with the generator settings): the terrain a custom prefab brings fades out over that
//    distance outside its edge (smoothstep), instead of a step where the copied terrain meets the map. Height, splat and biome
//    fade; alpha and topology stay hard. Flatten under it uses it as its fade. Same undo step as the placement; an outer ring at
//    the blend distance shows it with the spot rings.
public partial class Main
{
    const float CpBlendDef = 12f, CpBlendMax = 50f;
    float CpBlendM => Mathf.Clamp(GenF("cp.blend", CpBlendDef), 0f, CpBlendMax);

    Control CpBlendRow()
    {
        var row = new HBoxContainer { Name = "CpBlendRow" }; row.AddThemeConstantOverride("separation", 8);
        const string tip = "Where the custom prefab's terrain (flatten or its own copied ground) meets the map, fade it out over this distance so the edge becomes a smooth slope instead of a step. Height, textures and biome fade; holes and topology stay sharp. 0 = hard edge.";
        row.AddChild(new Label { Text = "Blend edge", TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
        var val = new Label { Text = $"{CpBlendM:0} m", CustomMinimumSize = new Vector2(44, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
        var s = new HSlider { Name = "CpBlend", MinValue = 0, MaxValue = CpBlendMax, Step = 1, Value = CpBlendM, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0), TooltipText = tip, FocusMode = Control.FocusModeEnum.None };
        s.ValueChanged += v =>
        {
            _genValues["cp.blend"] = ((int)v).ToString(GenInv); SaveGenSettings();
            val.Text = $"{v:0} m"; CpMarkersBuild();
        };
        row.AddChild(s); row.AddChild(val);
        return row;
    }

    // CpMarkersBuild hook: a thin outer ring at the blend distance for entries that change the terrain
    void CpBlendRing(ImmediateMesh im, CpPlaced p, Color col, List<CpRule> rules)
    {
        float b = CpBlendM;
        if (b <= 0f || p.Rule < 0 || p.Rule >= rules.Count || rules[p.Rule].Terrain < 1) return;
        float r = p.Radius + b, w = Mathf.Clamp(r * 0.012f, 0.2f, 1.2f);
        var c = col; c.A *= 0.45f;
        const int N = 64;
        Vector3 P(float a, float rr) { float x = p.X + Mathf.Cos(a) * rr, z = p.Z + Mathf.Sin(a) * rr; return new Vector3(x, SampleTerrain(x, z) + 0.6f, z); }
        for (int i = 0; i < N; i++)
        {
            if ((i & 1) == 1) continue;   // dashed
            float a0 = i * Mathf.Tau / N, a1 = (i + 1) * Mathf.Tau / N;
            var o0 = P(a0, r + w); var o1 = P(a1, r + w); var i0 = P(a0, r - w); var i1 = P(a1, r - w);
            im.SurfaceSetColor(c); im.SurfaceAddVertex(o0); im.SurfaceAddVertex(o1); im.SurfaceAddVertex(i1);
            im.SurfaceAddVertex(o0); im.SurfaceAddVertex(i1); im.SurfaceAddVertex(i0);
        }
    }

    // ShowCustomPrefabsWindow hook: rings of the fixed spots now, and again whenever another map is opened while the window is open
    void CpWinOnShow()
    {
        CpFixMarkers();
        if (_cpWin.GetNodeOrNull("Cp25Watch") != null) return;
        var t = new Godot.Timer { Name = "Cp25Watch", WaitTime = 0.5, Autostart = true };
        t.Timeout += () => { if (CpWinShown && _heightRaw != null && !ReferenceEquals(_heightRaw, _cpLastMap)) { CpFixMarkers(); CpWinFillChosen(); CpAreaQueue(); } };
        _cpWin.AddChild(t);
    }

    // ---------------------------------------------------------------- spots vs undo
    void CpPushSpotsUndo()
    {
        var mine = _cpLast.Where(p => !p.Dry).ToList();
        if (mine.Count == 0) return;
        void Set(bool dry) { foreach (var p in mine) p.Dry = dry; if (CpWinShown) { CpWinFillChosen(); CpMarkersBuild(); } }
        Push(new DelegateOp("custom prefab spots", () => Set(true), () => Set(false)));
    }

    // a placed copy of a fixed rule is still at the rule's spot
    static bool CpFixAt(CpPlaced p, CpRule r) => new Vector2(p.X - r.FixX, p.Z + r.FixZ).Length() < 0.5f && Mathf.Abs(Mathf.Wrap(p.Yaw - r.FixYaw, -180f, 180f)) < 0.5f;

    // ---------------------------------------------------------------- edge blend
    sealed class CpBlendLayer { public int Kind, Res, R0, C0, W, H, Planes; public float M, Half; public short[] Hs; public byte[] Bs; }
    sealed class CpBlendState { public float Blend; public List<CpBlendLayer> Layers = new(); }

    float CpTerrainExtent(PrefabBrushFile file, float rad)
    {
        float e = rad;
        if (file.terrLayers != null)
            foreach (var L in file.terrLayers)
            {
                float x1 = L.x0 + (L.w - 1) * L.spacing, z1 = L.z0 + (L.h - 1) * L.spacing;
                foreach (var (ux, uz) in new[] { (L.x0, L.z0), (x1, L.z0), (L.x0, z1), (x1, z1) }) e = Mathf.Max(e, new Vector2(ux, uz).Length());
            }
        if (file.terrMeters > 0f) e = Mathf.Max(e, file.terrMeters * 0.5f * 1.4143f);
        return e;
    }

    // before a captured-terrain stamp: copy height / splat / biome around (x, z)
    CpBlendState CpBlendSnap(PrefabBrushFile file, float x, float z, float rad)
    {
        float b = CpBlendM;
        if (b <= 0f || file == null || _heightRaw == null) return null;
        float ext = CpTerrainExtent(file, rad) + b;
        var st = new CpBlendState { Blend = b };
        for (int kind = 0; kind <= 2; kind++)
        {
            if (!CustomPrefabCreateGrid(kind, out int res, out float m, out float half)) continue;
            int pad = 3;
            int c0 = Math.Max(0, (int)Mathf.Floor((x - ext + half) / m) - pad), c1 = Math.Min(res - 1, (int)Mathf.Ceil((x + ext + half) / m) + pad);
            int r0 = Math.Max(0, (int)Mathf.Floor((z - ext + half) / m) - pad), r1 = Math.Min(res - 1, (int)Mathf.Ceil((z + ext + half) / m) + pad);
            if (c0 > c1 || r0 > r1) continue;
            var L = new CpBlendLayer { Kind = kind, Res = res, R0 = r0, C0 = c0, W = c1 - c0 + 1, H = r1 - r0 + 1, M = m, Half = half, Planes = kind switch { 0 => 1, 1 => 8, _ => _biomeChannels } };
            int n = L.W * L.H, plane = res * res;
            if (kind == 0) { L.Hs = new short[n]; for (int r = 0; r < L.H; r++) Array.Copy(_heightRaw, (r0 + r) * res + c0, L.Hs, r * L.W, L.W); }
            else
            {
                var src = kind == 1 ? _splat : _biomeMap.data;
                if (src == null || src.Length < plane * L.Planes) continue;
                L.Bs = new byte[n * L.Planes];
                for (int k = 0; k < L.Planes; k++) for (int r = 0; r < L.H; r++) Array.Copy(src, k * plane + (r0 + r) * res + c0, L.Bs, k * n + r * L.W, L.W);
            }
            st.Layers.Add(L);
        }
        return st.Layers.Count == 0 ? null : st;
    }

    // after the stamp: texels outside what it changed, within Blend of it, take the change of the nearest changed texel (averaged
    // along the edge) times 1 - smoothstep(distance / Blend). Ops are applied and added to the stamp's undo ops.
    void CpBlendApply(CpBlendState st, ref List<IUndoable> tops)
    {
        if (st == null) return;
        int hres = _heightRes; float mH = _heightSize / (float)(hres - 1), hHalf = _heightSize * 0.5f; int chunkSpan = Step * Chunk;
        foreach (var L in st.Layers)
        {
            int W = L.W, H = L.H, n = W * H, res = L.Res, plane = res * res, P = L.Planes;
            byte[] map = L.Kind == 1 ? _splat : L.Kind == 2 ? _biomeMap?.data : null;
            if (L.Kind != 0 && map == null) continue;
            float Cur(int k, int t) { int mi = (L.R0 + t / W) * res + L.C0 + t % W; return L.Kind == 0 ? _heightRaw[mi] : map[k * plane + mi]; }
            float Old(int k, int t) => L.Kind == 0 ? L.Hs[t] : L.Bs[k * n + t];
            var ch = new bool[n]; bool any = false;
            for (int t = 0; t < n; t++) for (int k = 0; k < P; k++) if (Cur(k, t) != Old(k, t)) { ch[t] = true; any = true; break; }
            if (!any) continue;
            // outside = reachable from the window border without crossing a changed texel (holes inside the stamp stay untouched)
            var outside = new bool[n]; var q = new Queue<int>();
            void Seed(int t) { if (!ch[t] && !outside[t]) { outside[t] = true; q.Enqueue(t); } }
            for (int c = 0; c < W; c++) { Seed(c); Seed((H - 1) * W + c); }
            for (int r = 0; r < H; r++) { Seed(r * W); Seed(r * W + W - 1); }
            while (q.Count > 0)
            {
                int t = q.Dequeue(), r = t / W, c = t % W;
                if (c > 0) Seed(t - 1); if (c < W - 1) Seed(t + 1); if (r > 0) Seed(t - W); if (r < H - 1) Seed(t + W);
            }
            // nearest changed texel: two-pass 8-neighbour propagation of source positions (twice)
            var src = new int[n]; var d2 = new float[n];
            for (int t = 0; t < n; t++) { src[t] = ch[t] ? t : -1; d2[t] = ch[t] ? 0f : float.MaxValue; }
            void Try(int t, int nb) { int s = src[nb]; if (s < 0) return; int dr = t / W - s / W, dc = t % W - s % W; float dd = dr * dr + dc * dc; if (dd < d2[t]) { d2[t] = dd; src[t] = s; } }
            for (int pass = 0; pass < 2; pass++)
            {
                for (int r = 0; r < H; r++) for (int c = 0; c < W; c++)
                {
                    int t = r * W + c; if (ch[t]) continue;
                    if (r > 0) { Try(t, t - W); if (c > 0) Try(t, t - W - 1); if (c < W - 1) Try(t, t - W + 1); }
                    if (c > 0) Try(t, t - 1);
                }
                for (int r = H - 1; r >= 0; r--) for (int c = W - 1; c >= 0; c--)
                {
                    int t = r * W + c; if (ch[t]) continue;
                    if (r < H - 1) { Try(t, t + W); if (c > 0) Try(t, t + W - 1); if (c < W - 1) Try(t, t + W + 1); }
                    if (c < W - 1) Try(t, t + 1);
                }
            }
            // edge change at a source, averaged over the changed texels within 2 texels (no streaks from texel noise)
            var cache = new Dictionary<int, float[]>();
            float[] Delta(int s)
            {
                if (cache.TryGetValue(s, out var dv)) return dv;
                dv = new float[P]; int cnt = 0, sr = s / W, sc = s % W;
                for (int r = Math.Max(0, sr - 2); r <= Math.Min(H - 1, sr + 2); r++)
                    for (int c = Math.Max(0, sc - 2); c <= Math.Min(W - 1, sc + 2); c++)
                    {
                        int t = r * W + c; if (!ch[t]) continue;
                        for (int k = 0; k < P; k++) dv[k] += Cur(k, t) - Old(k, t);
                        cnt++;
                    }
                for (int k = 0; k < P; k++) dv[k] /= Math.Max(1, cnt);
                return cache[s] = dv;
            }
            var idx = new List<int>(); var hOld = new List<short>(); var hNew = new List<short>(); var bOld = new List<byte>(); var bNew = new List<byte>();
            int rMin = int.MaxValue, rMax = int.MinValue, cMin = int.MaxValue, cMax = int.MinValue;
            var nv = new float[8];
            for (int t = 0; t < n; t++)
            {
                if (!outside[t] || src[t] < 0) continue;
                float d = Mathf.Sqrt(d2[t]) * L.M;
                if (d >= st.Blend) continue;
                float u = d / st.Blend, wgt = 1f - u * u * (3f - 2f * u);
                if (wgt <= 1e-3f) continue;
                var dv = Delta(src[t]);
                int mi = (L.R0 + t / W) * res + L.C0 + t % W; bool changed = false;
                if (L.Kind == 0)
                {
                    short o = _heightRaw[mi], v = (short)Math.Clamp(Mathf.Round(o + dv[0] * wgt), 0, short.MaxValue);
                    if (v != o) { idx.Add(mi); hOld.Add(o); hNew.Add(v); changed = true; }
                }
                else
                {
                    float sum0 = 0f, sum1 = 0f;
                    for (int k = 0; k < P && k < 8; k++) { float o = map[k * plane + mi]; sum0 += o; nv[k] = Mathf.Max(0f, o + dv[k] * wgt); sum1 += nv[k]; }
                    float sc = L.Kind == 1 && sum1 > 0f ? sum0 / sum1 : 1f;   // splat keeps the texel's total weight
                    for (int k = 0; k < P && k < 8; k++)
                    {
                        int a = k * plane + mi, ob = map[a], nb = Math.Clamp((int)Mathf.Round(nv[k] * sc), 0, 255);
                        if (nb != ob) { idx.Add(a); bOld.Add((byte)ob); bNew.Add((byte)nb); changed = true; }
                    }
                }
                if (changed) { int rr = L.R0 + t / W, cc = L.C0 + t % W; rMin = Math.Min(rMin, rr); rMax = Math.Max(rMax, rr); cMin = Math.Min(cMin, cc); cMax = Math.Max(cMax, cc); }
            }
            if (idx.Count == 0) continue;
            int Ch(int tt) => Math.Clamp((int)((-L.Half + tt * L.M + hHalf) / mH) / chunkSpan, 0, _chunksX - 1);
            IUndoable op = L.Kind switch
            {
                0 => new SculptOp(this, idx.ToArray(), hOld.ToArray(), hNew.ToArray(), Ch(rMin), Ch(rMax), Ch(cMin), Ch(cMax)),
                1 => new PaintOp(this, idx.ToArray(), bOld.ToArray(), bNew.ToArray(), Ch(rMin), Ch(rMax), Ch(cMin), Ch(cMax)),
                _ => new PlanePaintOp(this, _biomeMap, "custom prefab biome blend", idx.ToArray(), bOld.ToArray(), bNew.ToArray(), res),
            };
            op.DoRedo();
            if (L.Kind == 0) BuildMinimap();
            (tops ??= new List<IUndoable>()).Add(op);
        }
    }


    void CustomPrefabsWindowRestore(Dictionary<string, string> keep) { foreach (var k in new[] { "cp.list", "cp.blend", "cp.enabled" }) { if (keep.TryGetValue(k, out var v)) _genValues[k] = v; else _genValues.Remove(k); } SaveGenSettings(); }

    // ring centre (from the ring mesh) of the fixed rule 0, or null
    Vector2? CustomPrefabsWindowRingAt()
    {
        if (_cpMarkMesh == null || !IsInstanceValid(_cpMarkMesh) || _cpMarkMesh.Mesh == null) return null;
        var a = _cpMarkMesh.Mesh.GetAabb(); var c = a.GetCenter();
        return new Vector2(c.X, c.Z);
    }

    bool CustomPrefabsWindowCheck(string what, float x, float z, List<string> fails, List<string> notes)
    {
        var spot = _cpLast.FirstOrDefault(p => p.Rule == 0);
        var ring = CustomPrefabsWindowRingAt();
        bool ok = spot != null && new Vector2(spot.X - x, spot.Z - z).Length() < 0.6f && ring is Vector2 rc && rc.DistanceTo(new Vector2(x, z)) < 2f;
        notes.Add($"{what}: spot {(spot == null ? "none" : $"({spot.X:F1},{spot.Z:F1}){(spot.Dry ? "" : " placed")}")} ring {(ring is Vector2 r2 ? $"({r2.X:F1},{r2.Y:F1})" : "none")} want ({x:F1},{z:F1})");
        if (!ok) fails.Add(what + ": ring not at the marked spot");
        return ok;
    }

    void CustomPrefabsWindowRing(string file, List<string> fails, List<string> notes)
    {
        float half = _heightSize * 0.5f, ax = -half * 0.3f, az = half * 0.2f, bx = half * 0.25f, bz = -half * 0.3f, cx = half * 0.1f, cz = half * 0.35f;
        CpSaveRules(new List<CpRule> { new CpRule { File = file, Fixed = true, FixOnTerrain = true, Terrain = 1 } });
        _genValues["cp.blend"] = "12";
        ShowCustomPrefabsWindow();
        int u0 = _undoTop, n0 = instances.Count(InstAlive);
        _cpFixPick = 0; CpFixPicked(ax, az, null);                 // 1. mark → ring
        CustomPrefabsWindowCheck("marked A", ax, az, fails, notes);
        int mark = _undoTop; CpPlaceAll(out int t); UndoFold(mark, "custom prefabs");   // 2. Place on the open map now (same as the button)
        int placed = instances.Count(InstAlive) - n0;
        if (t != 1 || placed <= 0 || _undoTop != mark + 1) fails.Add($"place now: total {t}, +{placed} prefabs, {_undoTop - mark} undo steps");
        CustomPrefabsWindowCheck("placed A", ax, az, fails, notes);
        Undo();                                                     // 3. undo
        if (instances.Count(InstAlive) != n0) fails.Add("undo left prefabs");
        if (_cpLast.Any(p => !p.Dry)) fails.Add("spots still marked placed after undo");
        _cpFixPick = 0; CpFixPicked(bx, bz, null);                 // 4. mark again → ring moves (the bug)
        CustomPrefabsWindowCheck("undo, marked B", bx, bz, fails, notes);
        Redo();                                                     // redo re-places at A; the marked spot B keeps its ring
        if (instances.Count(InstAlive) - n0 != placed) fails.Add("redo did not re-place");
        CustomPrefabsWindowCheck("redo", bx, bz, fails, notes);
        _cpFixPick = 0; CpFixPicked(cx, cz, null);                 // mark while a copy is placed elsewhere
        CustomPrefabsWindowCheck("placed, marked C", cx, cz, fails, notes);
        Undo();
        _cpWin.Visible = false;                                     // close / reopen
        if (_cpMarkRoot != null) fails.Add("rings left after closing");
        ShowCustomPrefabsWindow();
        CustomPrefabsWindowCheck("reopen", cx, cz, fails, notes);
        mark = _undoTop; CpPlaceAll(out t); UndoFold(mark, "custom prefabs"); Undo();   // place at C, undo, mark A again
        _cpFixPick = 0; CpFixPicked(ax, az, null);
        CustomPrefabsWindowCheck("place C, undo, marked A", ax, az, fails, notes);
        while (_undoTop > u0) Undo();
        if (instances.Count(InstAlive) != n0) fails.Add("undo all left prefabs");
    }

    void CustomPrefabsWindowReload(string file, List<string> fails, List<string> notes)
    {
        float half = _heightSize * 0.5f, x = half * 0.15f, z = -half * 0.1f;
        CpSaveRules(new List<CpRule> { new CpRule { File = file, Fixed = true, FixOnTerrain = true, Terrain = 0 } });
        ShowCustomPrefabsWindow();
        CustomPrefabsWindowCheck("after reload, reopen (old spot)", CpRules()[0].FixX, -CpRules()[0].FixZ, fails, notes);
        _cpFixPick = 0; CpFixPicked(x, z, null);
        CustomPrefabsWindowCheck("after reload, marked", x, z, fails, notes);
        if (_cpLast.Count != 1) fails.Add($"{_cpLast.Count} spots shown (old map's spots kept?)");
    }

    // heights (m) along +X from (x, z), 0.5 m steps out to len
    List<float> CustomPrefabsWindowLine(float x, float z, float len) { var l = new List<float>(); for (float d = 0f; d <= len; d += 0.5f) l.Add(HeightAt(x + d, z)); return l; }
    static float CustomPrefabsWindowMaxStep(List<float> l, int from, int to) { float m = 0f; for (int i = Math.Max(1, from); i <= Math.Min(l.Count - 1, to); i++) m = Mathf.Max(m, Mathf.Abs(l[i] - l[i - 1])); return m; }

    void CustomPrefabsWindowBlend(string file, PrefabBrushFile bf, List<PrefabData> members, List<string> fails, List<string> notes, bool show)
    {
        float half = _heightSize * 0.5f, x = -half * 0.2f, z = half * 0.15f;
        int res = _heightRes; float mps = _heightSize / (float)(res - 1);
        var h0 = (short[])_heightRaw.Clone();
        // flat ground around the spot, so only the prefab makes an edge
        int i0 = Math.Max(0, (int)((z + half - 120) / mps)), i1 = Math.Min(res - 1, (int)((z + half + 120) / mps)), j0 = Math.Max(0, (int)((x + half - 120) / mps)), j1 = Math.Min(res - 1, (int)((x + half + 120) / mps));
        void Ground(Func<float, float> hx)
        {
            for (int i = i0; i <= i1; i++) for (int j = j0; j <= j1; j++) _heightRaw[i * res + j] = (short)Math.Clamp(Mathf.RoundToInt((hx(j * mps - half) - YOff) / MaxH * 32766f), 0, 32766);
            int sc = Step * Chunk; RebuildHeightRegion(Math.Clamp(i0 / sc, 0, _chunksX - 1), Math.Clamp(i1 / sc, 0, _chunksX - 1), Math.Clamp(j0 / sc, 0, _chunksX - 1), Math.Clamp(j1 / sc, 0, _chunksX - 1));
        }
        try
        {
            Ground(_ => 20f);
            // synthetic captured terrain: 41×41 height layer, +5 m everywhere inside (raw relative to the centre texel)
            const int N = 41; short rel = (short)Mathf.RoundToInt(5f / MaxH * 32766f);
            var data = new byte[N * N * 2]; for (int k = 0; k < N * N; k++) { data[k * 2] = (byte)(rel & 0xff); data[k * 2 + 1] = (byte)(rel >> 8); }
            var tf = LoadCustomFile(file);
            tf.terrLayers = new List<PBTerrLayer> { new PBTerrLayer { kind = 0, w = N, h = N, channels = 1, x0 = -(N - 1) / 2 * mps, z0 = -(N - 1) / 2 * mps, spacing = mps, data = data } };
            tf.region = Array.Empty<float>(); tf.regionFade = 0f; tf.terrSide = 0; tf.terrHeight = null;
            var mm = CustomGroupMembers(tf);
            float edge = (N - 1) / 2 * mps;   // plateau half width
            var rule = new CpRule { File = file, Terrain = 2, MapHeight = true, MapSplat = false, MapBiome = false, MapAlpha = false, MapTopo = false, Falloff = 0f };
            var lines = new Dictionary<int, List<float>>();
            if (show)
            {
                foreach (int blend in new[] { 0, 20 })
                {
                    _genValues["cp.blend"] = blend.ToString();
                    float px = x + (blend == 0 ? -45f : 45f), pz = z; int mark = _undoTop;
                    CpPlaceOne(tf, mm, rule, ref px, ref pz, 0f, 10f, null, true); UndoFold(mark, "custom prefabs");
                }
                _genValues["cp.blend"] = "20";
                CpSaveRules(new List<CpRule> { new CpRule { File = file, Fixed = true, FixX = x + 45f, FixZ = -z, Terrain = 2 } });
                ShowCustomPrefabsWindow(); CpFixMarkers();
                FocusEntity(new Vector3(x, 25f, z), 70f);
                h0 = null; return;
            }
            foreach (int blend in new[] { 0, 20 })
            {
                _genValues["cp.blend"] = blend.ToString();
                var before = (short[])_heightRaw.Clone();
                float px = x, pz = z; int mark = _undoTop;
                int m = CpPlaceOne(tf, mm, rule, ref px, ref pz, 0f, 10f, null, true);
                UndoFold(mark, "custom prefabs");
                if (m == 0 || _undoTop != mark + 1) fails.Add($"blend {blend}: placed {m}, {_undoTop - mark} undo steps");
                var l = CustomPrefabsWindowLine(px, pz, edge + 35f); lines[blend] = l;
                int e = (int)(edge / 0.5f);
                float inner = l[0] - 20f, step = CustomPrefabsWindowMaxStep(l, e - 2, l.Count - 1), far = l[^1] - 20f;
                notes.Add($"captured blend {blend}: plateau +{inner:F2} m, max step past the edge {step:F2} m/0.5 m, at edge+5 {l[Math.Min(l.Count - 1, e + 10)] - 20f:F2}, edge+15 {l[Math.Min(l.Count - 1, e + 30)] - 20f:F2}, far {far:F2}");
                if (Mathf.Abs(inner - 5f) > 0.15f) fails.Add($"blend {blend}: plateau {inner:F2} m (want 5)");
                if (blend == 0 && step < 2f) fails.Add("blend 0: no hard edge?");
                if (blend == 20 && step > 0.35f) fails.Add($"blend 20: edge still steep ({step:F2} m per 0.5 m)");
                if (Mathf.Abs(far) > 0.05f) fails.Add($"blend {blend}: ground beyond the blend changed ({far:F2})");
                if (blend == 20) for (int i = (int)(edge / 0.5f) + 1; i < l.Count; i++) if (l[i] > l[i - 1] + 0.02f) { fails.Add($"blend 20: slope not falling at {i * 0.5f:F1} m"); break; }
                Undo();
                if (!before.SequenceEqual(_heightRaw)) fails.Add($"blend {blend}: undo did not restore the heights");
            }
            // flatten on a ramp (10 % slope along X): blend 0 = step at the footprint edge, 20 = smooth
            Ground(wx => 20f + (wx - x) * 0.1f);
            var fr = new CpRule { File = file, Terrain = 1 };
            foreach (int blend in new[] { 0, 20 })
            {
                _genValues["cp.blend"] = blend.ToString();
                float px = x, pz = z; int mark = _undoTop;
                CpPlaceOne(bf, members, fr, ref px, ref pz, 0f, 15f);
                UndoFold(mark, "custom prefabs");
                var l = CustomPrefabsWindowLine(px, pz, 50f);
                float step = CustomPrefabsWindowMaxStep(l, 1, l.Count - 1);
                notes.Add($"flatten blend {blend}: max step {step:F2} m/0.5 m");
                if (blend == 0 && step < 0.4f) fails.Add("flatten blend 0: no edge?");
                if (blend == 20 && step > 0.2f) fails.Add($"flatten blend 20: steep ({step:F2})");
                Undo();
            }
            notes.Add("line20 " + string.Join(" ", lines[20].Where((_, i) => i % 6 == 0).Select(v => (v - 20f).ToString("F1"))));
        }
        finally
        {
            if (h0 != null) Array.Copy(h0, _heightRaw, h0.Length);
            int sc = Step * Chunk; RebuildHeightRegion(Math.Clamp(i0 / sc, 0, _chunksX - 1), Math.Clamp(i1 / sc, 0, _chunksX - 1), Math.Clamp(j0 / sc, 0, _chunksX - 1), Math.Clamp(j1 / sc, 0, _chunksX - 1));
        }
    }
}
