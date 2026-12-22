extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// rocks51: rocks and cliffs left floating / hanging after generation (rock formations over a rail cutting
// next to a rail bridge, a cliff_hills_mid_d beside a rail, small rocks on a river beach).
//   • Cause: the settle after a terrain change (TerrainSettle41) judged rocks by their box: the box bottom is the lowest point
//     of the whole rock, so a rock on a slope whose downhill side the step had dug away kept its uphill corner "in the
//     ground" and stayed; open-bottomed rocks (no underside) were judged by the inside of their top. Some steps changed the
//     ground with no settle at all (Train Test auto fix, the game's late steps after the rock steps: offshore monuments,
//     lighthouses, terrain mods, edge fade), and the last "Ground floating rocks" step only caught rocks whose whole mesh hung.
//   • Mesh test (closed rocks: the lowest vertex per 0.75 m column, tunnel46; open rocks: the rim, tunnel50) against the
//     ground now and the ground before the change: a rock that floats (lowest column / whole rim > 0.3 m up) or hangs (> 30 %
//     of the columns 0.4 m up, or ≥ 3 rim points over the ground with the third highest > 0.3 m) and got worse than before
//     is lowered onto the ground (≤ 2 m, still 30 % of its height showing), else removed.
//   • TerrainSettle41 uses it for rocks, so every step that settles its area (caves, sewers, Island Link, bridges, rail
//     ramps, siding channels, tunnel roads, custom prefab blend) and the Train Test auto fix (now settled) use it.
//   • Last pass of New Procedural Map / Rerun Generation Steps / Set Up the Terrain: rocks over every texel whose height
//     changed since the rocks were placed (the generator keeps the heights right before its first rock step; a Rerun /
//     Set Up the Terrain also the heights it started from). Tools ▸ Prefabs ▸ Ground Floating Rocks runs it over the whole
//     map (with those heights when this session made the map, else only rocks floating / hanging clearly).
public partial class Main
{
    public string FloatingRocksLast = "";
    public bool FloatingRocksOn = true, FloatingRocksTraceOn;
    short[] _floatingRocksStart, _floatingRocksRef; long _floatingRocksSerial0 = -1; short[] _floatingRocksRefMap; int _floatingRocksRefRes;   // _floatingRocksRefMap: refs of the last generated map (Tools action)
    readonly List<(string label, short[] h)> _floatingRocksTrace = new();

    // Hook (GeneratorStepsRunStart / Set Up the Terrain): rerun = the map's own heights before the run count as "before"
    void FloatingRocksBegin(bool rerun)
    {
        _floatingRocksSerial0 = WGen.GennyMods.RockRefSerial; _floatingRocksRef = null;
        _floatingRocksStart = rerun && _heightRaw != null ? (short[])_heightRaw.Clone() : null;
        _floatingRocksTrace.Clear();
        if (FloatingRocksTraceOn && _floatingRocksStart != null) _floatingRocksTrace.Add(("start", _floatingRocksStart));
    }

    // Hook (LogGeneratorMemory, after every part of a run): the generator's heights before its rock steps are taken as soon as its run
    // returns (a later run of the generator's steps, e.g. by a cave / sewer build, would replace them); the heights after each
    // step of the run are kept for the verifier (attribution)
    void FloatingRocksTraceMark(string label)
    {
        if (_floatingRocksRef == null && _heightRaw != null && WGen.GennyMods.RockRefHeights is { } g && WGen.GennyMods.RockRefSerial > _floatingRocksSerial0 && WGen.GennyMods.RockRefRes == _heightRes && g.Length == _heightRaw.Length)
            _floatingRocksRef = PftRev(g, _heightRes, 1);
        if (!FloatingRocksTraceOn || _heightRaw == null || (_floatingRocksRef == null && _floatingRocksStart == null) || label.Length == 0 || label.StartsWith("start") || label == "world generator") return;
        if (_floatingRocksTrace.Count > 0 && _floatingRocksTrace[^1].h.Length == _heightRaw.Length && _floatingRocksTrace[^1].h.AsSpan().SequenceEqual(_heightRaw)) return;
        _floatingRocksTrace.Add((label, (short[])_heightRaw.Clone()));
    }

    // heights the rocks stood on: right before the run's first rock step (editor layout), and the run's start (Rerun)
    List<short[]> FloatingRocksRefs()
    {
        var l = new List<short[]>();
        if (_heightRaw == null) return l;
        FloatingRocksTraceMark("");
        if (_floatingRocksRef != null && _floatingRocksRef.Length == _heightRaw.Length) l.Add(_floatingRocksRef);
        if (_floatingRocksStart != null && _floatingRocksStart.Length == _heightRaw.Length) l.Add(_floatingRocksStart);
        return l;
    }

    float FloatingRocksH(short[] h, float x, float z)
    {
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((z + half) / mps, 0f, res - 1.001f);
        int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
        float H(int ii, int jj) => YOff + h[ii * res + jj] / 32766f * MaxH;
        return Mathf.Lerp(Mathf.Lerp(H(i, j), H(i, j + 1), u), Mathf.Lerp(H(i + 1, j), H(i + 1, j + 1), u), v);
    }

    // ---------------------------------------------------------------- the mesh test
    sealed class RockCandidate { public Inst Ins; public Transform3D Xf; public Vector3[] V, Rim; public string Path; }
    sealed class RockMeasure { public bool Open, Floats, Hangs; public float Min, Frac, Worst, Drop, Vis, Top, H; public int N, Over; public bool Bad => Floats || Hangs; }

    RockCandidate FloatingRocksOf(Inst ins)
    {
        var sh = FloatingRocksShapeOf(ins);
        if (sh?.V == null || sh.V.Length < 8) return null;
        return new RockCandidate { Ins = ins, Xf = ins.Node.GlobalTransform, V = sh.V, Rim = sh.Rim, Path = InstPath(ins) };
    }

    // a rock prefab's vertices (thinned to ~4000) and open rim (tunnel50's boundary edges, sampled every 0.4 m; null = closed)
    // in its node frame, from the rendered meshes: the most detailed LOD only, each mesh once (the per-biome copies and the
    // lower LODs made the rim 5–10 × slower to find), boundary edges by sorting (tens of ms per prefab)
    sealed class RockShape { public Vector3[] V, Rim; }
    readonly Dictionary<string, RockShape> _floatingRocksShapes = new();
    static int FloatingRocksLod(string n) { int i = n.LastIndexOf("LOD", System.StringComparison.OrdinalIgnoreCase); return i >= 0 && i + 3 < n.Length && char.IsDigit(n[i + 3]) ? n[i + 3] - '0' : -1; }
    RockShape FloatingRocksShapeOf(Inst ins)
    {
        string path = InstPath(ins) ?? "";
        if (_floatingRocksShapes.TryGetValue(path, out var have)) return have;
        var inv = ins.Node.GlobalTransform.AffineInverse(); var mis = new List<MeshInstance3D>();
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !IsOverlayMesh(mi) && !mi.Name.ToString().Contains("shadow", System.StringComparison.OrdinalIgnoreCase)) mis.Add(mi);
            foreach (var ch in n.GetChildren()) Walk(ch);
        }
        Walk(ins.Node);
        int best = mis.Count == 0 ? -1 : mis.Min(m => { int l = FloatingRocksLod(m.Name.ToString()); if (l < 0) l = FloatingRocksLod(m.Mesh.ResourceName ?? ""); return l < 0 ? 0 : l; });
        var verts = new List<Vector3>(); var rim = new List<Vector3>(); var seen = new HashSet<(Rid, Vector3)>();
        foreach (var mi in mis)
        {
            int l = FloatingRocksLod(mi.Name.ToString()); if (l < 0) l = FloatingRocksLod(mi.Mesh.ResourceName ?? ""); if (l < 0) l = 0;
            if (l != best) continue;
            var xf = inv * mi.GlobalTransform;
            if (!seen.Add((mi.Mesh.GetRid(), xf.Origin.Snapped(Vector3.One * 0.01f)))) continue;
            for (int si = 0; si < mi.Mesh.GetSurfaceCount(); si++)
            {
                if ((mi.Mesh as ArrayMesh)?.SurfaceGetPrimitiveType(si) is { } pt && pt != Mesh.PrimitiveType.Triangles) continue;
                var arr = MeshArrays(mi.Mesh, si);
                if (arr == null || arr.Count <= (int)Mesh.ArrayType.Index) continue;
                var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array(); var ix = arr[(int)Mesh.ArrayType.Index].AsInt32Array();
                if (vs.Length == 0) continue;
                if (ix.Length == 0) ix = Enumerable.Range(0, vs.Length).ToArray();
                var key = new Dictionary<(int, int, int), int>(vs.Length); var wid = new int[vs.Length]; var wpos = new List<Vector3>(vs.Length);
                for (int i = 0; i < vs.Length; i++)
                {
                    var q = xf * vs[i]; verts.Add(q);
                    var k = ((int)Mathf.Round(q.X * 200), (int)Mathf.Round(q.Y * 200), (int)Mathf.Round(q.Z * 200));
                    if (!key.TryGetValue(k, out int w)) { w = wpos.Count; key[k] = w; wpos.Add(q); }
                    wid[i] = w;
                }
                var ek = new long[ix.Length]; int ne = 0;
                for (int i = 0; i + 2 < ix.Length; i += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = ix[i + e], b = ix[i + (e + 1) % 3];
                        if ((uint)a >= (uint)vs.Length || (uint)b >= (uint)vs.Length) continue;
                        int wa = wid[a], wb = wid[b]; if (wa == wb) continue;
                        ek[ne++] = wa < wb ? ((long)wa << 32) | (uint)wb : ((long)wb << 32) | (uint)wa;
                    }
                System.Array.Sort(ek, 0, ne);
                for (int i = 0; i < ne; )
                {
                    int j = i + 1; while (j < ne && ek[j] == ek[i]) j++;
                    if (j - i == 1)
                    {
                        var a = wpos[(int)(ek[i] >> 32)]; var b = wpos[(int)(ek[i] & 0xffffffff)];
                        int steps = System.Math.Clamp((int)Mathf.Ceil(a.DistanceTo(b) / 0.4f), 1, 20);
                        for (int st = 0; st < steps; st++) rim.Add(a.Lerp(b, st / (float)steps));
                    }
                    i = j;
                }
            }
        }
        int step = System.Math.Max(1, verts.Count / 4000);
        have = new RockShape { V = verts.Where((_, i) => i % step == 0).ToArray(), Rim = rim.Count < 12 ? null : rim.ToArray() };   // a few stray seam edges are no opening
        _floatingRocksShapes[path] = have;
        return have;
    }

    // against the ground g (Godot x, z): closed rocks by their underside columns, open ones by their rim; Drop = how far to
    // lower it so it no longer counts, Vis = how much of it shows above the ground after that drop
    RockMeasure FloatingRocksMeasure(RockCandidate r, System.Func<float, float, float> g)
    {
        var m = new RockMeasure { Open = r.Rim != null };
        float ymin = float.MaxValue, ymax = float.MinValue;
        var col = new Dictionary<(int, int), Vector3>();
        var ws = new Vector3[r.V.Length];
        for (int i = 0; i < r.V.Length; i++)
        {
            var w = r.Xf * r.V[i]; ws[i] = w; ymin = Mathf.Min(ymin, w.Y); ymax = Mathf.Max(ymax, w.Y);
            var k = ((int)Mathf.Floor(w.X / 0.75f), (int)Mathf.Floor(w.Z / 0.75f));
            if (!col.TryGetValue(k, out var hv) || w.Y < hv.Y) col[k] = w;
        }
        m.H = ymax - ymin;
        List<float> dl = null;
        if (m.Open)
        {   // only the bottom rim: rim points that are the lowest geometry of their column (seams / edges higher up on the
            // rock have the rock under them); no bottom rim = a closed rock
            dl = new List<float>(r.Rim.Length);
            foreach (var q in r.Rim)
            {
                var w = r.Xf * q; var k = ((int)Mathf.Floor(w.X / 0.75f), (int)Mathf.Floor(w.Z / 0.75f));
                if (col.TryGetValue(k, out var hv) && w.Y > hv.Y + 0.3f) continue;
                dl.Add(w.Y - g(w.X, w.Z));
            }
            m.Open = dl.Count >= 3;
        }
        if (m.Open)
        {
            var d = dl.ToArray();
            System.Array.Sort(d); m.N = d.Length;
            m.Min = d[0]; m.Worst = d[System.Math.Max(0, d.Length - 3)]; m.Over = d.Count(x => x > PortalRocksOpenBottomTol);
            m.Floats = m.Min > 0.3f; m.Hangs = m.Over >= 3 && m.Worst > FloatingRocksOpenGap;
            m.Drop = Mathf.Max(0f, m.Worst - 0.05f);
        }
        else
        {
            if (col.Count < 4) return null;
            var d = col.Values.Select(w => w.Y - g(w.X, w.Z)).OrderBy(x => x).ToArray(); m.N = d.Length;
            m.Min = d[0]; m.Frac = d.Count(x => x > 0.4f) / (float)d.Length; m.Worst = d[^1];
            m.Floats = m.Min > 0.3f; m.Hangs = m.Frac > 0.3f;
            int k20 = System.Math.Clamp(d.Length - (int)(0.2f * d.Length) - 1, 0, d.Length - 1);
            m.Drop = Mathf.Max(0f, Mathf.Max(m.Min - 0.1f, d[k20] - 0.35f));
        }
        // how much shows above the ground: before (Top) and after the drop; T = its height over the ground without a floating gap
        m.Top = float.MinValue;
        int st = System.Math.Max(1, ws.Length / 600);
        for (int i = 0; i < ws.Length; i += st) m.Top = Mathf.Max(m.Top, ws[i].Y - g(ws[i].X, ws[i].Z));
        m.Vis = m.Top - m.Drop;
        return m;
    }

    // worse than on the ground before (a rock the game placed half over a slope keeps its overhang)
    static bool FloatingRocksWorse(RockMeasure now, RockMeasure before)
    {
        if (before == null) return true;
        if (now.Floats && now.Min > before.Min + 0.2f) return true;
        if (!now.Hangs) return false;
        bool was = before.Hangs || before.Floats;   // a rock that was fine needs a real change (texel rounding flips borderline ones)
        return now.Open ? now.Worst > before.Worst + (was ? 0.25f : 0.1f) : now.Frac > before.Frac + (was ? 0.12f : 0.05f);
    }

    // no "before" known (Tools action on a map from elsewhere): only rocks clearly in the air
    // final56: an open-bottomed rock (no underside) shows its hollow inside through a gap this high under its rim
    static float FloatingRocksOpenGap = 0.15f;
    bool _floatingRocksAnyBad;   // final56: the whole-map pass fixes every floating / hanging rock, not only the clear cases
    bool FloatingRocksClear(RockMeasure m) => _floatingRocksAnyBad ? m.Bad : m.Floats || (m.Open ? m.Over >= 8 && m.Worst > 1.0f : m.Frac > 0.5f && m.Min > 0.1f);

    // 0 nothing, 1 lowered, 2 removed; ops applied and appended
    int FloatingRocksFix(RockCandidate r, RockMeasure m, List<IUndoable> ops, out string why)
    {
        string how = m.Floats ? $"floating {m.Min:0.0} m" : m.Open ? $"rim {m.Over}/{m.N} over the ground, {m.Worst:0.0} m" : $"hanging {m.Frac * 100:0} %";
        if (m.Drop <= 2f && m.Vis >= Mathf.Max(0.25f, 0.35f * (m.Top - Mathf.Max(0f, m.Min))))   // still a third of what showed over the ground
        {
            var before = r.Ins.Node.GlobalTransform; var after = before; after.Origin -= new Vector3(0, m.Drop, 0);
            var op = new TransformOp(this, r.Ins, before, after); op.DoRedo(); ops.Add(op);
            why = $"lowered {m.Drop:0.0} m ({how})";
            return 1;
        }
        var dop = new DeleteOp(this, r.Ins, r.Ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop);
        why = $"removed ({how}{(m.Drop > 2f ? $", needs {m.Drop:0.0} m" : ", would be buried")})";
        return 2;
    }

    // TerrainSettle41 hook: a rock over the snapshot's changed ground. null = mesh unknown (box rule), 0 = fine, 1/2 = fixed
    int? FloatingRocksSettleRock(Inst ins, System.Func<float, float, float> old, List<IUndoable> ops, out string why)
    {
        why = null;
        if (!FloatingRocksOn) return null;
        var r = FloatingRocksOf(ins);
        if (r == null) return null;
        var now = FloatingRocksMeasure(r, HeightAt);
        if (now == null) return null;
        if (!now.Bad || !FloatingRocksWorse(now, FloatingRocksMeasure(r, old))) return 0;
        return FloatingRocksFix(r, now, ops, out why);
    }

    static bool FloatingRocksCandidate(Inst ins, string p) => ins.GroupId == 0 && TsTouchable(p) && DcIsRock(p.ToLowerInvariant()) && !p.Contains("/cubes/", System.StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- whole-map pass
    // refs = heights before (null / empty: only rocks clearly in the air); changedOnly: only rocks over texels that changed
    (int low, int del, int seen, List<string> notes) FloatingRocksPass(List<short[]> refs, bool changedOnly, List<IUndoable> ops)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        const int Cell = 4; int cr = (res + Cell - 1) / Cell; int[] sum = null;
        if (changedOnly && refs.Count > 0)
        {   // changed texels (≥ 6 cm against any ref) per 4 × 4 cell as a prefix sum
            var ch = new byte[cr * cr]; var hr = _heightRaw;
            foreach (var rf in refs)
                Parallel.For(0, cr, r0 =>
                {
                    for (int r = r0 * Cell; r < System.Math.Min(res, r0 * Cell + Cell); r++)
                        for (int c = 0; c < res; c++)
                            if (System.Math.Abs(hr[r * res + c] - rf[r * res + c]) >= 2) ch[r0 * cr + c / Cell] = 1;
                });
            sum = new int[(cr + 1) * (cr + 1)];
            for (int r = 0; r < cr; r++) for (int c = 0; c < cr; c++) sum[(r + 1) * (cr + 1) + c + 1] = sum[r * (cr + 1) + c + 1] + sum[(r + 1) * (cr + 1) + c] - sum[r * (cr + 1) + c] + ch[r * cr + c];
        }
        bool Touches(GAABB b)
        {
            if (sum == null) return true;
            int c0 = System.Math.Clamp((int)((b.Position.X - 2f + half) / mps) / Cell, 0, cr), c1 = System.Math.Clamp((int)((b.End.X + 2f + half) / mps) / Cell + 1, 0, cr);
            int r0 = System.Math.Clamp((int)((b.Position.Z - 2f + half) / mps) / Cell, 0, cr), r1 = System.Math.Clamp((int)((b.End.Z + 2f + half) / mps) / Cell + 1, 0, cr);
            return c1 > c0 && r1 > r0 && sum[r1 * (cr + 1) + c1] - sum[r0 * (cr + 1) + c1] - sum[r1 * (cr + 1) + c0] + sum[r0 * (cr + 1) + c0] > 0;
        }
        var cand = new List<RockCandidate>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (p == null || !FloatingRocksCandidate(ins, p) || !DcWorldAabb(ins, out var box) || !Touches(box)) continue;
            var rk = FloatingRocksOf(ins); if (rk != null) cand.Add(rk);
        }
        var act = new RockMeasure[cand.Count];
        Parallel.For(0, cand.Count, i =>
        {
            var r = cand[i]; var now = FloatingRocksMeasure(r, HeightAt);
            if (now == null || !now.Bad) return;
            if (refs.Count == 0)
            {   // the game's own coastal cliffs stand in the sea with their open bottoms over the sea bed: the sea counts as ground here
                var nw = FloatingRocksMeasure(r, (x, z) => Mathf.Max(HeightAt(x, z), 0f));
                if (nw != null && nw.Bad && FloatingRocksClear(nw)) act[i] = nw;
                return;
            }
            foreach (var rf in refs) if (FloatingRocksWorse(now, FloatingRocksMeasure(r, (x, z) => FloatingRocksH(rf, x, z)))) { act[i] = now; return; }
        });
        int low = 0, del = 0; var notes = new List<string>();
        for (int i = 0; i < cand.Count; i++)
        {
            if (act[i] == null || !InstAlive(cand[i].Ins)) continue;
            var o = cand[i].Xf.Origin;
            int k = FloatingRocksFix(cand[i], act[i], ops, out string why);
            if (k == 1) low++; else del++;
            if (notes.Count < 20) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(cand[i].Path)} at ({o.X:0}, {-o.Z:0}) {why}");
        }
        return (low, del, cand.Count, notes);
    }

    // Hook (GeneratorStepsRunGenerators, last; Set Up the Terrain): one undo step (folded into the run's)
    string FloatingRocksFinal(string tag)
    {
        if (!FloatingRocksOn || _world == null || _heightRaw == null) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var refs = FloatingRocksRefs();
        if (refs.Count > 0) { _floatingRocksRefMap = refs[0]; _floatingRocksRefRes = _heightRes; }
        if (refs.Count == 0) { FloatingRocksLast = "floating rocks (mesh): no earlier heights"; return ""; }
        var ops = new List<IUndoable>();
        var (low, del, seen, notes) = FloatingRocksPass(refs, true, ops);
        if (ops.Count > 0) Push(new CompositeOp("rocks grounded", ops));
        FloatingRocksLast = $"{tag}: {seen} rocks over changed ground, {low} lowered, {del} removed in {sw.ElapsedMilliseconds} ms" + (notes.Count > 0 ? ": " + string.Join("; ", notes) : "");
        GD.Print("[rocks] " + FloatingRocksLast);
        return low + del > 0 ? $"rocks left in the air: {low} lowered, {del} removed" : "";
    }

    // Tools ▸ Prefabs ▸ Ground Floating Rocks
    void FloatingRocksMenuGround()
    {
        if (_world == null || _heightRaw == null) { Notify("Open a map first.", LogWarn); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var refs = new List<short[]>();
        if (_floatingRocksRefMap != null && _floatingRocksRefRes == _heightRes && _floatingRocksRefMap.Length == _heightRaw.Length) refs.Add(_floatingRocksRefMap);
        var ops = new List<IUndoable>();
        var (low, del, seen, notes) = FloatingRocksPass(refs, false, ops);
        if (ops.Count > 0) Push(new CompositeOp($"ground floating rocks ({low + del})", ops));
        FloatingRocksLast = $"ground floating rocks: {seen} rocks checked, {low} lowered, {del} removed in {sw.ElapsedMilliseconds} ms" + (notes.Count > 0 ? ": " + string.Join("; ", notes) : "");
        GD.Print("[rocks] " + FloatingRocksLast);
        Notify(low + del > 0 ? $"Ground floating rocks: {low} lowered onto the ground, {del} removed ({seen} rocks checked). Ctrl+Z undoes it." : $"Ground floating rocks: none found ({seen} rocks checked).");
    }
}
