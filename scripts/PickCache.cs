using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GAABB = Godot.Aabb;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Fast picking / instance bounds. InstanceAabb and PickAll walked every MeshInstance3D of every placed prefab through the
// scene tree on each click (FindChildren + 2 interop calls per mesh: ~70k meshes on a 1500 procedural map = 0.3–0.6 s), and
// PickRefine built a TriangleMesh (GPU read-back, 2–70 ms each) for every mesh box the ray crossed, clearing all of them at
// 600 → 1–20 s per click. Now:
//  - each instance keeps its mesh list, each mesh's transform relative to the root and its local AABB (InstGeo); world
//    boxes are recomputed by math when the root moves, rebuilt when the root's children change or a mesh was freed;
//  - refinement tests meshes nearest box first and stops once a hit is nearer than the next box; a click (PickNearest)
//    also skips prefabs whose box starts behind the nearest hit (selected prefabs are always tested: GzClickHit keeps them);
//  - triangle meshes are evicted oldest-first instead of all at once.
public partial class Main
{
    sealed class InstGeo
    {
        public Node3D Node; public GTransform Xf; public int Kids;
        public MeshInstance3D[] Meshes; public GTransform[] Local; public GAABB[] LocalBox; public bool[] Overlay; public bool[] NoPick;
        public GAABB[] Box; public GAABB All; public bool Any;
    }
    readonly Dictionary<Inst, InstGeo> _instGeo = new();
    int _igBuilds, _triGens; double _triMs;   // counters for DebugSelProf

    void InstGeoDirty(Inst ins) { if (ins != null) _instGeo.Remove(ins); }
    void InstGeoClear() { _instGeo.Clear(); _igPathBox.Clear(); _igWarmIx = 0; }

    // Box round the models of each prefab path, in the prefab's own space. A click soon after a map has loaded needed the mesh
    // list of every prefab on the map before it could test one (2.6 s with 86,000 prefabs): those not listed yet are now left
    // out by this box, taken generously, and only the ones the ray comes near are listed.
    readonly Dictionary<string, GAABB> _igPathBox = new();
    bool InstGeoFar(Inst ins, Vector3 from, Vector3 dir)
    {
        if (_instGeo.ContainsKey(ins) || PathOf(ins) is not { } p || !_igPathBox.TryGetValue(p, out var b)) return false;
        return !RayAabb(from, dir, XfAabb(ins.Node.GlobalTransform, b.Grow(1f + b.Size.Length() * 0.25f)), out _);
    }

    InstGeo InstGeoOf(Inst ins, bool checkMeshes = false)
    {
        var n = ins.Node;
        if (_instGeo.TryGetValue(ins, out var g) && g.Node == n && InstGeoKidsOk(g, n) && (!checkMeshes || InstGeoMeshesValid(g)))
        {
            var xf = n.GlobalTransform;
            if (xf != g.Xf) InstGeoRebox(g, xf);
            return g;
        }
        g = InstGeoBuild(ins); _igBuilds++;
        if (g != null) _instGeo[ins] = g; else _instGeo.Remove(ins);
        return g;
    }

    // Effects and sounds come and go as direct children of prefab roots while the camera moves: a changed child count only
    // rebuilds when an added child holds meshes or a cached mesh was freed.
    static bool InstGeoKidsOk(InstGeo g, Node3D n)
    {
        int k = n.GetChildCount();
        if (k == g.Kids) return true;
        if (k > g.Kids)
        {
            for (int i = g.Kids; i < k; i++)
            {
                var c = n.GetChild(i);
                if (c is MeshInstance3D || (c.GetChildCount() > 0 && c.FindChildren("*", "MeshInstance3D", true, false).Count > 0)) return false;
            }
        }
        else if (!InstGeoMeshesValid(g)) return false;
        g.Kids = k;
        return true;
    }

    static bool InstGeoMeshesValid(InstGeo g)
    {
        foreach (var m in g.Meshes) if (!GodotObject.IsInstanceValid(m)) return false;
        return true;
    }

    InstGeo InstGeoBuild(Inst ins)
    {
        var n = ins.Node;
        var xf = n.GlobalTransform;
        if (Mathf.Abs(xf.Basis.Determinant()) < 1e-12f) return null;   // degenerate scale: no cache (slow path)
        var inv = xf.AffineInverse();
        var ms = new List<MeshInstance3D>(); var loc = new List<GTransform>(); var lb = new List<GAABB>(); var ov = new List<bool>(); var np = new List<bool>();
        foreach (var c in n.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (c is not MeshInstance3D mi) continue;
            var nm = mi.Name.ToString();
            if (nm.Contains("Terrain") || nm.Contains("Socket")) continue;
            ms.Add(mi); loc.Add(inv * mi.GlobalTransform); lb.Add(mi.GetAabb()); ov.Add(nm.StartsWith("VolView")); np.Add(PickIgnoreMesh(mi));
        }
        var g = new InstGeo { Node = n, Kids = n.GetChildCount(), Meshes = ms.ToArray(), Local = loc.ToArray(), LocalBox = lb.ToArray(), Overlay = ov.ToArray(), NoPick = np.ToArray(), Box = new GAABB[ms.Count] };
        InstGeoRebox(g, xf);
        if (PathOf(ins) is { } p)
        {
            bool any = _igPathBox.TryGetValue(p, out var pb); if (!any) pb = default;
            for (int i = 0; i < g.Meshes.Length; i++) { var b = XfAabb(g.Local[i], g.LocalBox[i]); pb = any ? pb.Merge(b) : b; any = true; }
            _igPathBox[p] = pb;
        }
        return g;
    }

    static void InstGeoRebox(InstGeo g, GTransform xf)
    {
        g.Xf = xf; g.Any = false;
        Vector3 lo = default, hi = default;
        for (int i = 0; i < g.Meshes.Length; i++)
        {
            var b = g.Box[i] = XfAabb(xf * g.Local[i], g.LocalBox[i]);
            if (g.Overlay[i] || g.NoPick[i] || !b.HasVolume()) continue;
            if (!g.Any) { lo = b.Position; hi = b.End; g.Any = true; }
            else { lo = VMin(lo, b.Position); hi = VMax(hi, b.End); }
        }
        g.All = g.Any ? new GAABB(lo, hi - lo) : default;
    }

    // Same corner transform as WorldAabb.
    static GAABB XfAabb(GTransform x, GAABB a)
    {
        Vector3 p = a.Position, s = a.Size;
        Vector3 lo = x * p, hi = lo;
        for (int i = 1; i < 8; i++)
        {
            var w = x * new Vector3((i & 1) == 0 ? p.X : p.X + s.X, (i & 2) == 0 ? p.Y : p.Y + s.Y, (i & 4) == 0 ? p.Z : p.Z + s.Z);
            lo = VMin(lo, w); hi = VMax(hi, w);
        }
        return new GAABB(lo, hi - lo);
    }

    bool InstanceAabbFast(Inst ins, out GAABB aabb)
    {
        aabb = default;
        if (ins?.Node == null || !GodotObject.IsInstanceValid(ins.Node)) return false;
        var g = InstGeoOf(ins);
        if (g == null) return InstanceAabbSlow(ins, out aabb);
        aabb = g.All;
        return g.Any;
    }

    bool InstanceAabbSlow(Inst ins, out GAABB aabb)
    {
        aabb = default; bool any = false;
        Vector3 lo = default, hi = default;
        foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
            if (n is MeshInstance3D mi && !mi.Name.ToString().Contains("Terrain") && !mi.Name.ToString().Contains("Socket") && !IsOverlayMesh(mi) && !PickIgnoreMesh(mi))
            {
                var g = WorldAabb(mi);
                if (!g.HasVolume()) continue;
                if (!any) { lo = g.Position; hi = g.End; any = true; }
                else { lo = VMin(lo, g.Position); hi = VMax(hi, g.End); }
            }
        aabb = any ? new GAABB(lo, hi - lo) : default;
        return any;
    }

    // All prefabs under the cursor, nearest first. nearest = a click: prefabs whose box starts behind the nearest
    // confirmed hit are not refined (except selected ones), so the list is complete only up to the first hit.
    List<(Inst ins, float t)> PickAllFast(Vector2 mouse, bool nearest)
    {
        var hits = new List<(Inst ins, float t)>();
        if (_cam == null) return hits;
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        var cands = new List<(Inst ins, float tb)>();
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            if (_hiddenByFilter.Contains(ins) || SelBlocked(ins)) continue;
            if (ins.Node == null || !ins.Node.IsInsideTree() || InstGeoFar(ins, from, dir)) continue;
            var g = InstGeoOf(ins);
            if (g == null) { if (InstanceAabbSlow(ins, out var sb) && RayAabb(from, dir, sb, out float ts)) cands.Add((ins, ts)); continue; }
            if (g.Any && RayAabb(from, dir, g.All, out float t)) cands.Add((ins, t));
        }
        cands.Sort((a, b) => a.tb.CompareTo(b.tb));
        float best = float.MaxValue;
        foreach (var (ins, tb) in cands)
        {
            if (nearest && tb > best && !_selection.Contains(ins)) continue;
            float t = tb;
            if (!PickRefineFast(ins, from, dir, ref t)) continue;
            hits.Add((ins, t));
            if (t < best) best = t;
        }
        EntAddPickHits(from, dir, hits);   // NPC spawner / vehicle proxies (EntityProxies.cs)
        SavAddPickHits(from, dir, hits);   // server save entities (SaveEdit.cs)
        FxHandlePickHits(mouse, from, dir, hits);   // FxHandles.cs: grab handles of prefabs without a model
        hits.Sort((a, b) => a.t.CompareTo(b.t));
        return hits;
    }

    // PickRefine on the cached meshes: nearest mesh box first, stop when the best triangle hit is nearer than the next box.
    bool PickRefineFast(Inst ins, Vector3 o, Vector3 d, ref float t)
    {
        var g = InstGeoOf(ins, true);
        if (g == null) return PickRefine(ins, o, d, ref t);
        var order = new List<(int i, float ta)>();
        for (int i = 0; i < g.Meshes.Length; i++)
            if (!g.NoPick[i] && g.Box[i].HasVolume() && RayAabb(o, d, g.Box[i], out float ta)) order.Add((i, ta));
        if (order.Count == 0) return false;
        order.Sort((a, b) => a.ta.CompareTo(b.ta));
        float best = float.MaxValue;
        var first = new List<Mesh>();   // SelCache.cs: read side by side
        for (int k = 0; k < order.Count && first.Count < 48; k++) { var q = g.Meshes[order[k].i]; if (q.Mesh != null && q.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && q.IsVisibleInTree()) first.Add(q.Mesh); }
        SelTriPrepare(first);
        foreach (var (i, ta) in order)
        {
            if (Mathf.Max(ta, 0f) > best) break;
            var mi = g.Meshes[i];
            var mesh = mi.Mesh;
            if (mesh == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
            var tm = PickTriMesh(mesh);
            if (tm == null) { float tb = Mathf.Max(ta, 0f); if (tb < best) best = tb; continue; }   // lines / points: box hit is enough
            var xf = g.Xf * g.Local[i];
            var inv = xf.AffineInverse();
            if (InvisiblePrefabsRayInside(mi, inv * o)) continue;   // InvisiblePrefabs.cs: not hit from the inside
            var ld = inv.Basis * d;
            float ll = ld.Length();
            var r = tm.IntersectRay(inv * o, ll > 1e-6f ? ld / ll : ld);
            if (r.Count == 0) continue;
            var wp = xf * r["position"].AsVector3();
            float th = (wp - o).Dot(d);
            if (th > 0f && th < best) best = th;
        }
        if (best == float.MaxValue) return false;
        t = best;
        return true;
    }

    // ---- triangle meshes for picking: least recently used evicted in batches ----
    readonly Dictionary<Mesh, long> _pickTriUse = new();
    long _pickTriClock;
    const int PickTriMax = 3000;

    void PickTriTouch(Mesh m)
    {
        _pickTriUse[m] = ++_pickTriClock;
        if (_pickTri.Count <= PickTriMax) return;
        var all = new List<KeyValuePair<Mesh, long>>(_pickTriUse);
        all.Sort((a, b) => a.Value.CompareTo(b.Value));
        for (int k = 0; k < all.Count / 3; k++) { if (SelPinned(all[k].Key)) continue; _pickTri.Remove(all[k].Key); _pickTriUse.Remove(all[k].Key); }   // SelCache.cs: recent selections stay
    }
}
