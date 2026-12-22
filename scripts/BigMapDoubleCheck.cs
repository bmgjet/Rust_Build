using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using System;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// big53: the Double Check that ends New Procedural Map / Rerun fits the terrain under monuments it finds floating or buried
// (6000 m seed 101: launch_site_1, 186,000 height points over ~400 m) after the rail bed and the rocks had their last passes,
// so ~400 rocks / cliffs were left up to 10 m in the air and the ground rose 11 m over a rail beside the monument. After the
// check's fixes the rail bed is cleared again (Track52) and everything over the changed ground is settled (TerrainSettle41 /
// Rocks51), folded into the check's undo step.
// The check's fit itself now only moves the ground at the anchors that are out of their band (BigMapDoubleCheckBand):
// the old fit moved every anchor to its band centre, re-levelling the whole monument (up to 12 m at in-band anchors 300 m from
// the one anchor that was out). Tools ▸ Fit Terrain to Selected Prefab keeps the full fit.
public partial class Main
{
    short[] BigMapDoubleCheckBefore() => _heightRaw != null && GenBool("dc.autofix") && GenBool("dc.fitterrain") ? (short[])_heightRaw.Clone() : null;

    // Hook (GenRunExtras, after the double check)
    string BigMapDoubleCheckSettle(short[] before, int mark)
    {
        if (before == null || _heightRaw == null || before.Length != _heightRaw.Length) return "";
        bool any = false; var h = _heightRaw;
        for (int i = 0; i < h.Length && !any; i++) any = h[i] != before[i];
        if (!any) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string rail = RailTrackBedFinal("after the double check");   // ground the terrain fit raised over a rail bed
        var idx = new List<int>(); var olds = new List<short>();
        for (int i = 0; i < h.Length; i++) if (h[i] != before[i]) { idx.Add(i); olds.Add(before[i]); }
        var ops = new List<IUndoable>();
        var (del, mov) = TsSettle(TsSnapFromChange(idx, olds), null, ops);
        if (ops.Count > 0) Push(new CompositeOp("ground settled after the double check", ops));
        UndoFold(mark, "double check");
        string s = $"double check terrain fit: {idx.Count} height points changed; {del} rocks / prefabs left in the air or buried removed, {mov} moved with the ground{(rail.Length > 0 ? "; " + rail : "")}";
        GD.Print($"[bigmap] {s} ({sw.ElapsedMilliseconds} ms) | {TsLast}");
        return s;
    }

    // Hook (DcFixPrefab): the ground at the anchors that are out of their band moved to the anchor height, as the full fit
    // does; in-band anchors stay where they are (their zero change takes part in the same inverse-distance blend, so the
    // change stays round the out anchors); 4 passes bring the out anchors to within 0.1 m. One undo step. When half the
    // anchors or more are out, the monument moved as a whole: the full fit.
    int BigMapDoubleCheckBand(Inst ins)
    {
        if (_heightRaw == null || !InstAlive(ins)) return 0;
        var an = WorldAnchors(ins);
        if (an == null || an.Count == 0) return 0;
        float spacing = 8f;
        if (an.Count > 1)
        {
            var nn = new List<float>();
            for (int i = 0; i < an.Count; i++)
            {
                float best = float.MaxValue;
                for (int j = 0; j < an.Count; j++) if (i != j) best = Mathf.Min(best, new Vector2(an[i].x - an[j].x, an[i].z - an[j].z).Length());
                nn.Add(best);
            }
            nn.Sort(); spacing = Mathf.Clamp(nn[nn.Count / 2], 2f, 64f);
        }
        float inner = spacing * 0.75f, reach = inner + FitMargin;
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        bool savedAuto = _autoAdjustPrefab; _autoAdjustPrefab = false;
        _sculptTouched = new();
        int changed = 0, passes = 0, i0a = res, i1a = -1, j0a = res, j1a = -1;
        var outs = Enumerable.Range(0, an.Count).Where(k => Mathf.Abs(HeightAt(an[k].x, an[k].z) - an[k].h) > an[k].tol).ToList();
        if (outs.Count * 2 >= an.Count)    // the monument as a whole moved: its own height stamp, or the full fit
        {
            _sculptTouched = null; _autoAdjustPrefab = savedAuto;
            if (GenSourceValid && !_pftBusy && ApplyPrefabTerrainSync(ins, PftHeight).r?.Applied == true) { FitNoteStamped(ins); return 1; }
            return FitTerrainToPrefab(ins);
        }
        for (; passes < 4 && outs.Count > 0; passes++)
        {
            var dl = new float[an.Count]; float worstD = 0f;
            foreach (int k in outs) { float now = HeightAt(an[k].x, an[k].z); dl[k] = AnchorGround(an[k], now) - now; worstD = Mathf.Max(worstD, Mathf.Abs(dl[k])); }
            if (worstD < 0.1f) break;
            float minX = outs.Min(k => an[k].x) - reach, maxX = outs.Max(k => an[k].x) + reach, minZ = outs.Min(k => an[k].z) - reach, maxZ = outs.Max(k => an[k].z) + reach;
            int j0 = Mathf.Clamp(Mathf.FloorToInt((minX + half) / mps), 0, res - 1), j1 = Mathf.Clamp(Mathf.CeilToInt((maxX + half) / mps), 0, res - 1);
            int i0 = Mathf.Clamp(Mathf.FloorToInt((minZ + half) / mps), 0, res - 1), i1 = Mathf.Clamp(Mathf.CeilToInt((maxZ + half) / mps), 0, res - 1);
            var near = an.Select((a, k) => k).Where(k => a2(k)).ToArray();
            bool a2(int k) => an[k].x >= minX - 64f && an[k].x <= maxX + 64f && an[k].z >= minZ - 64f && an[k].z <= maxZ + 64f;
            var delta = new float[(i1 - i0 + 1) * (j1 - j0 + 1)];
            System.Threading.Tasks.Parallel.For(i0, i1 + 1, i =>
            {
                for (int j = j0; j <= j1; j++)
                {
                    float wx = j * mps - half, wz = i * mps - half, nearest = float.MaxValue;
                    foreach (int k in outs) { float dx = wx - an[k].x, dz = wz - an[k].z; nearest = Mathf.Min(nearest, dx * dx + dz * dz); }
                    nearest = Mathf.Sqrt(nearest);
                    if (nearest > reach) continue;
                    float fade = nearest <= inner ? 1f : 1f - Mathf.SmoothStep(0f, FitMargin, nearest - inner);
                    float wsum = 0f, dsum = 0f;
                    foreach (int k in near) { float dx = wx - an[k].x, dz = wz - an[k].z; float w = 1f / (dx * dx + dz * dz + 1f); wsum += w; dsum += w * dl[k]; }
                    delta[(i - i0) * (j1 - j0 + 1) + j - j0] = dsum / wsum * fade;
                }
            });
            for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    float dv = delta[(i - i0) * (j1 - j0 + 1) + j - j0];
                    if (Mathf.Abs(dv) < 0.01f) continue;
                    int idx = i * res + j;
                    if (!_sculptTouched.ContainsKey(idx)) { _sculptTouched[idx] = _heightRaw[idx]; changed++; }
                    float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                    _heightRaw[idx] = (short)Mathf.Clamp(Mathf.RoundToInt((cur + dv - YOff) / MaxH * 32766f), 0, 32766);
                }
            i0a = System.Math.Min(i0a, i0); i1a = System.Math.Max(i1a, i1); j0a = System.Math.Min(j0a, j0); j1a = System.Math.Max(j1a, j1);
        }
        if (i1a >= 0) { int sc = Step * Chunk; RebuildHeightRegion(Mathf.Clamp(i0a / sc, 0, _chunksX - 1), Mathf.Clamp(i1a / sc, 0, _chunksX - 1), Mathf.Clamp(j0a / sc, 0, _chunksX - 1), Mathf.Clamp(j1a / sc, 0, _chunksX - 1)); }
        CommitSculpt();
        _autoAdjustPrefab = savedAuto;
        var (worst, mean, n) = AnchorFit(ins);
        GD.Print($"[fit] {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))}: band fit, {n} anchors, {changed} height texels changed in {passes} pass(es), now worst={worst:F2} m mean={mean:F2} m");
        return changed;
    }

    // Hook (DcCheckPrefabs): a big monument with only a few anchors out of band (under 2 %) is not floating or buried as a
    // whole: the generator's own stamp of that monument leaves them so (launch_site_1, 6000 m seed 101: 3 of 390 anchors
    // over a 48 m deep cut the stamp makes); the old check filled it in and re-levelled the whole monument.
    bool BigMapDoubleCheckLocal(Inst ins, float tolA, float tolB)
    {
        var an = WorldAnchors(ins);
        if (an == null || an.Count < 50) return false;
        int outN = 0;
        foreach (var a in an) { float d = HeightAt(a.x, a.z) - a.h; if (Mathf.Abs(d) - a.tol > (d > 0 ? tolB : tolA)) outN++; }
        return outN > 0 && outN * 50 < an.Count;
    }

    // MapExt IndexOf: two prefabs of one kind on the same spot (a sewer's corner bends, turned differently) are told apart by
    // their rotation, so the second one's group / record is not written onto the first one's index (15 of 523 sewer pieces
    // lost their group on every save)
    static bool BigMapDoubleCheckSameRot(PrefabData a, PrefabData b)
    {
        if (a.rotation == null || b.rotation == null) return true;
        static float D(float x, float y) { float d = Mathf.Abs(x - y) % 360f; return Mathf.Min(d, 360f - d); }
        return D(a.rotation.x, b.rotation.x) < 0.05f && D(a.rotation.y, b.rotation.y) < 0.05f && D(a.rotation.z, b.rotation.z) < 0.05f;
    }

    void BigMapPostBridges()
    {
        if (!_bigMapArm || _b46s == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string r = RoadBridgesReport(); _bigMapBridgeFull = r;
            var parts = r.Split(" | ");
            string ck = parts.FirstOrDefault(x => x.StartsWith("CHECK ")) ?? "";
            _bigMapBridge = $"{(ck.StartsWith("CHECK ok") ? "ok" : "FAIL")} {parts[0]}; {parts.FirstOrDefault(x => x.StartsWith("ROAD END WORST"))}; {(ck.Length > 0 ? ck.Substring(6, Math.Min(ck.Length - 6, 260)) : "no check")}; rail ends: {string.Join(", ", parts.Where(x => x.StartsWith("#") && x.Contains(" rail ")).Select(x => x.Length > 90 ? x[..90] : x))}";
        }
        catch (Exception ex) { _bigMapBridge = "check failed " + ex.Message; }
        _b46s = null;
        _bigMapHookMs += sw.Elapsed.TotalMilliseconds;
    }

    // Hook (GeneratorStepsRunGenerators, around the Bridges step): snapshot as DebugBridgeGround "build" does, then its check and DebugRoadBridges's report
    void BigMapPreBridges()
    {
        if (!_bigMapArm || _heightRaw == null || _world == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var s = new BridgeGroundSnap { H = (short[])_heightRaw.Clone(), Splat = (byte[])_splat?.Clone(), Alpha = (byte[])_alphaMap?.data?.Clone(), Topo = (int[])_topo?.Clone() };
            foreach (var ins in instances) if (InstAlive(ins) && ins.Node.IsInsideTree()) s.Pos[ins] = ins.Node.GlobalPosition;
            float half = _heightSize * 0.5f;
            s.BadBefore = TsCheckArea(TsBegin(-half, -half, half, half), 0f, null).Keys.ToHashSet();
            foreach (var w in _world.paths.Where(q => q?.nodes != null && q.nodes.Length >= 2 && (q.name ?? "").StartsWith("Rail")))
                s.RailEnds[w] = (BridgeGroundJoined(w, new Vector2(w.nodes[0].x, w.nodes[0].z)), BridgeGroundJoined(w, new Vector2(w.nodes[^1].x, w.nodes[^1].z)));
            foreach (var ins in instances)
            {
                if (!InstAlive(ins)) continue; string pth = InstPath(ins);
                if (pth == null || !pth.Contains("/monument/") || BsMonBounds(pth) is not { } bb) continue;
                s.Mons.Add((ins.Node.GlobalTransform.AffineInverse(), bb.c, bb.e, ins.Node.GlobalPosition.Y, System.IO.Path.GetFileNameWithoutExtension(pth)));
            }
            _b46s = s; RailRampsSnapRails();
        }
        catch (Exception ex) { _bigMapBridge = "snapshot failed " + ex.Message; }
        _bigMapHookMs += sw.Elapsed.TotalMilliseconds;
    }

    bool _bigMapArm; double _bigMapHookMs;

    string _b53 = "", _bigMapBridge = "", _bigMapBridgeFull = "";
}
