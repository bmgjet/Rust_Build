using Godot;
using System;
using System.Collections.Generic;

namespace RustBuild;

// Far shadow culling (Graphics ▸ Level of detail & culling ▸ "Far shadows: large objects only"). The sun's shadow pass draws
// every prefab mesh within the shadow distance, in all directions, with no occlusion culling: on a 2.5 km map that was five
// times the triangles of the picture itself (13 M against 2.5 M), most of them props whose shadow is smaller than one texel
// of the shadow map at that distance. Here a mesh casts a shadow only while it is near enough for the shadow to show:
// reach = its longest side × ScReachPerMetre (250 m per metre: beyond that the shadow is a few pixels; less with a small shadow map). The meshes are grouped per prefab in 48 m
// cells, each group sorted by reach; a few hundred groups are checked per frame against the camera distance and only the
// meshes whose state changes are touched. Meshes that never need it (reach beyond the shadow distance, or not drawn that
// far) are not tracked. Any settings pass (GfxApplyDetail) puts every mesh back first and the groups are built again.
//
// The game's shadow-only proxy meshes (ShadowCastingMode.ShadowsOnly, "shadow_proxy") were the bigger part: 13,600 of them
// with 19 M triangles on that map, none with a draw distance or a lower level of detail, so two thirds of the shadow pass
// was proxies at full detail up to 2 km away. They get a draw distance by the same rule (GraphicsSettings.cs
// GfxApplyDetailMesh) and Godot / meshoptimizer LOD levels (PerfMeshLod.cs MeshLods), made in the background after a map
// loads: a mesh a frame is read back, simplified on a worker and swapped in. Nobody sees a proxy, only its shadow, so
// they use a lower level sooner (ScProxyLodBias).
public partial class Main
{
    const float ScReachPerMetre = 250f, ScCell = 48f;
    sealed class ScGroup { public Node3D Owner; public Vector3 OwnerAt, C; public float R; public MeshInstance3D[] M; public float[] Reach; public int On; }
    readonly List<ScGroup> _scGroups = new();
    int _scBuilt, _scCursor, _scOff; bool _scActive; float _scK, _scMax;
    long _scChecks, _scToggles;
    const float ScProxyLodBias = 0.4f;
    readonly HashSet<ulong> _scpSeen = new(); readonly Queue<ArrayMesh> _scpQueue = new();
    System.Threading.Tasks.Task<List<(ArrayMesh am, List<(Godot.Collections.Array arr, Godot.Collections.Dictionary lods, Mesh.ArrayFormat fmt, Material mat, string name)> surf)>> _scpTask;
    int _scpDone, _scpWithLod; long _scpTrisBefore, _scpTrisFar;

    bool ScWanted => _perf.FarShadowCull && _sun != null && _sun.ShadowEnabled && _sun.Visible && !_gameDist && _shotGameDist == 0;

    // Every mesh casts again and the groups are dropped (before a settings pass, when switched off, on a new map).
    void ScReset()
    {
        foreach (var g in _scGroups)
            for (int i = g.On; i < g.M.Length; i++)
                if (GodotObject.IsInstanceValid(g.M[i]) && g.M[i].CastShadow == GeometryInstance3D.ShadowCastingSetting.Off) g.M[i].CastShadow = GeometryInstance3D.ShadowCastingSetting.On;
        _scGroups.Clear(); _scBuilt = 0; _scCursor = 0; _scOff = 0; _scActive = false;
    }

    void ScAddInstance(Inst ins)
    {
        if (ins == null || ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) return;
        Dictionary<(int, int, int), (List<MeshInstance3D> m, List<float> r, Aabb box)> cells = null;
        void Walk(Node n)
        {
            if (n is MeshInstance3D pm && pm.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && pm.Mesh is ArrayMesh pam && pm.Skin == null)
            {
                pm.LodBias = ScProxyLodBias;
                if (_scpSeen.Add(pam.GetInstanceId())) _scpQueue.Enqueue(pam);
            }
            if (n is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.On && (mi.Layers & 1u) != 0)
            {
                var box = mi.GlobalTransform * mi.Mesh.GetAabb();
                float reach = Math.Max(box.GetLongestAxisSize() * _scK, 60f);
                float end = mi.VisibilityRangeEnd;
                if (reach < _scMax && (end <= 0f || end > reach * 1.1f))   // else: always casts while it is drawn
                {
                    var c = box.GetCenter();
                    var key = ((int)MathF.Floor(c.X / ScCell), (int)MathF.Floor(c.Y / ScCell), (int)MathF.Floor(c.Z / ScCell));
                    cells ??= new();
                    if (!cells.TryGetValue(key, out var e)) e = (new List<MeshInstance3D>(), new List<float>(), box); else e.box = e.box.Merge(box);
                    e.m.Add(mi); e.r.Add(reach); cells[key] = e;
                }
            }
            int cc = n.GetChildCount();
            for (int i = 0; i < cc; i++) Walk(n.GetChild(i));
        }
        Walk(ins.Node);
        if (cells == null) return;
        foreach (var e in cells.Values)
        {
            var m = e.m.ToArray(); var r = e.r.ToArray();
            Array.Sort(r, m);                      // ascending
            Array.Reverse(r); Array.Reverse(m);    // farthest reach first: the casting ones are a prefix
            _scGroups.Add(new ScGroup { Owner = ins.Node, OwnerAt = ins.Node.GlobalPosition, C = e.box.GetCenter(), R = e.box.Size.Length() * 0.5f, M = m, Reach = r, On = m.Length });
        }
    }

    static int ScCount(float[] reachDesc, float d)
    {
        int lo = 0, hi = reachDesc.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (reachDesc[mid] >= d) lo = mid + 1; else hi = mid; }
        return lo;
    }

    // Per frame (PerfTick): new prefabs join a few at a time, then a slice of the groups is checked against the camera.
    void ScTick()
    {
        if (!ScWanted || _cam == null) { if (_scGroups.Count > 0 || _scBuilt > 0) ScReset(); return; }
        if (!_scActive)
        {
            int atlas = new[] { 512, 1024, 2048, 4096, 8192 }[Math.Clamp(_gfx.Shadows, 0, 4)];
            _scK = Math.Clamp(atlas / 12f, 60f, ScReachPerMetre);   // on screen a shadow that far is a few pixels; a small shadow map loses it sooner
            _scMax = Math.Max(100f, _sun.DirectionalShadowMaxDistance);
            _scActive = true;
        }
        if (_scBuilt > instances.Count) ScReset();   // a new map
        int scUpTo = Math.Min(instances.Count, _perfInstApplied);   // PerfModes.cs: the settings pass for new prefabs comes first
        if (_scBuilt < scUpTo)
        {
            long until = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 500;   // 2 ms a frame
            while (_scBuilt < scUpTo && System.Diagnostics.Stopwatch.GetTimestamp() < until) ScAddInstance(instances[_scBuilt++]);
        }
        ScProxyTick();
        int n = _scGroups.Count;
        if (n == 0) return;
        var cam = _cam.GlobalPosition;
        // A pass over all the groups starts (again) when prefabs joined or the groups were dropped (_scBuilt), the undo state
        // changed, a mouse button is held (a drag moves prefabs), the camera is 2 m from where the last pass started, or 3 s
        // passed (anything else that moves). Between passes nothing is checked: it was n/20 groups every frame, camera still or not.
        ulong pf2Now = Time.GetTicksMsec();
        if (_scBuilt != _pf2ScBuilt || n != _pf2ScGroups || _undoTop != _pf2ScUndo || _undoStack.Count != _pf2ScUndoN || Input.GetMouseButtonMask() != 0
            || (_pf2ScLeft <= 0 && (cam.DistanceSquaredTo(_pf2ScCam) >= 4f || pf2Now - _pf2ScMs >= 3000)))
        {
            _pf2ScLeft = n; _pf2ScCam = cam; _pf2ScMs = pf2Now;
            _pf2ScBuilt = _scBuilt; _pf2ScUndo = _undoTop; _pf2ScUndoN = _undoStack.Count;
        }
        if (_pf2ScLeft <= 0) return;   // _pf2ScGroups == n here
        int slice = Math.Min(n, Math.Max(200, n / 20));
        for (int k = 0; k < slice && _pf2ScLeft > 0; k++)
        {
            if (_scCursor >= _scGroups.Count) _scCursor = 0;
            var g = _scGroups[_scCursor];
            if (!GodotObject.IsInstanceValid(g.Owner))
            {
                _scOff -= g.M.Length - g.On;
                _scGroups[_scCursor] = _scGroups[^1]; _scGroups.RemoveAt(_scGroups.Count - 1);
                if (_pf2ScLeft > _scGroups.Count) _pf2ScLeft = _scGroups.Count;
                if (_scGroups.Count == 0) break;
                continue;
            }
            _scCursor++; _scChecks++; _pf2ScLeft--;
            if (!g.Owner.IsInsideTree()) continue;   // deleted, kept for undo
            float d = Math.Max(0f, (g.C + (g.Owner.GlobalPosition - g.OwnerAt)).DistanceTo(cam) - g.R);
            int more = ScCount(g.Reach, d * 1.05f), fewer = ScCount(g.Reach, d * 0.95f);   // a little slack: no flicker at the edge
            int want = g.On < more ? more : g.On > fewer ? fewer : g.On;
            if (want == g.On) continue;
            var to = want > g.On ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
            for (int i = Math.Min(want, g.On); i < Math.Max(want, g.On); i++)
                if (GodotObject.IsInstanceValid(g.M[i])) { g.M[i].CastShadow = to; _scToggles++; }
            _scOff += g.On - want;
            g.On = want;
        }
        _pf2ScGroups = _scGroups.Count;
    }
    int _pf2ScLeft, _pf2ScBuilt = -1, _pf2ScGroups = -1, _pf2ScUndo, _pf2ScUndoN; Vector3 _pf2ScCam; ulong _pf2ScMs;

    // Shadow proxies: LOD levels in the background. One step a frame: swap in what the worker finished, or hand it the next
    // meshes. The worker reads their geometry from the client's files again: read back from the graphics card, each mesh
    // stopped the editor until the card had finished its frames (130 to 370 ms a frame for half a minute after a big map).
    // Meshes made by the editor itself have no such source and stay as they are.
    readonly HashSet<ulong> _scpMade = new();   // has its levels already (a mesh lives on into the next map)
    void ScProxyTick()
    {
        if (_scpTask != null)
        {
            if (!_scpTask.IsCompleted) return;
            var t = _scpTask; _scpTask = null;
            if (!t.IsCompletedSuccessfully) return;
            foreach (var (am, surf) in t.Result)
            {
                _scpDone++;
                if (!GodotObject.IsInstanceValid(am) || am.GetSurfaceCount() != surf.Count || !surf.Exists(x => x.lods != null)) continue;
                _scpMade.Add(am.GetInstanceId());
                am.ClearSurfaces();
                foreach (var (arr, lods, fmt, mat, name) in surf)
                {
                    am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr, null, lods, fmt & Mesh.ArrayFormat.FlagCompressAttributes);
                    int si = am.GetSurfaceCount() - 1;
                    if (mat != null) am.SurfaceSetMaterial(si, mat);
                    if (!string.IsNullOrEmpty(name)) am.SurfaceSetName(si, name);
                    _scpTrisBefore += arr[(int)Mesh.ArrayType.Index].AsInt32Array().Length / 3;
                    int far = int.MaxValue;
                    if (lods != null) foreach (var kv in lods) far = Math.Min(far, kv.Value.AsInt32Array().Length / 3);
                    _scpTrisFar += far == int.MaxValue ? arr[(int)Mesh.ArrayType.Index].AsInt32Array().Length / 3 : far;
                }
                _scpWithLod++;
            }
            return;
        }
        if (_scpQueue.Count == 0) return;
        var work = new List<(ArrayMesh am, AssetStudio.Mesh src, string fkey, Mesh.ArrayFormat fmt, Material mat, string name)>();
        while (_scpQueue.Count > 0 && work.Count < 8)
        {
            var am = _scpQueue.Dequeue();
            // One surface only: swapping the surfaces makes every node that draws this mesh drop its material overrides past
            // the first (a proxy is often also a lower LOD of the model, which then drew white: Bandit Town's dredge).
            if (!GodotObject.IsInstanceValid(am) || am.GetBlendShapeCount() > 0 || am.GetSurfaceCount() != 1 || am.SurfaceGetPrimitiveType(0) != Mesh.PrimitiveType.Triangles
                || am.SurfaceGetArrayIndexLen(0) / 3 < MeshLodMinTris || _scpMade.Contains(am.GetInstanceId())) { _scpDone++; continue; }
            var src = SelTriSource(am); var fkey = src == null ? SelTriFerrite(am) : null;   // SelCache.cs
            if (src == null && fkey == null) { _scpDone++; continue; }
            work.Add((am, src, fkey, am.SurfaceGetFormat(0), am.SurfaceGetMaterial(0), am.SurfaceGetName(0)));
        }
        if (work.Count == 0) return;
        var sizes = work.ConvertAll(w => (w.am.SurfaceGetArrayLen(0), w.am.SurfaceGetArrayIndexLen(0)));
        _scpTask = System.Threading.Tasks.Task.Run(() =>
        {
            var res = new List<(ArrayMesh, List<(Godot.Collections.Array, Godot.Collections.Dictionary, Mesh.ArrayFormat, Material, string)>)>();
            for (int i = 0; i < work.Count; i++)
            {
                var (am, src, fkey, fmt, mat, name) = work[i];
                Godot.Collections.Array arr = null;
                try { arr = ScProxyArrays(src, fkey); } catch { }
                // the same mesh as the uploaded one, or it is left alone
                bool same = arr != null && arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array
                    && arr[(int)Mesh.ArrayType.Vertex].AsVector3Array().Length == sizes[i].Item1 && arr[(int)Mesh.ArrayType.Index].AsInt32Array().Length == sizes[i].Item2;
                res.Add((am, new() { (arr, same ? MeshLods(arr) : null, fmt, mat, name) }));
            }
            return res;
        });
    }

    Godot.Collections.Array ScProxyArrays(AssetStudio.Mesh src, string fkey)
    {
        if (src != null)
        {
            bool released = src.GeometryReleased;
            var pm = PerfMeshConvert(src);
            if (released) src.ReleaseGeometry();
            if (pm == null || pm.Surfaces.Count != 1) return null;
            var s = pm.Surfaces[0];
            return MeshSurfaceArrays(s.v, s.n, s.t, s.uv, s.idx, s.col, s.uv2);
        }
        var raw = SelFerriteRaw(fkey);
        return raw == null || raw.Subs.Count != 1 ? null : MeshSurfaceArrays(raw.Pos, raw.Nrm ?? FlatNormals(raw.Pos.Length), raw.Tan, raw.Uv, raw.Subs[0], raw.Col, raw.Uv2);
    }
}
