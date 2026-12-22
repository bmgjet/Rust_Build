using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab templates (batch 15 place15). Placing a prefab that was already built once more (paste / duplicate of thousands,
// the Prefab Brush, custom prefabs = preview + ghost + placement, library arm = preview + ghost + click, monuments,
// co-op / MCP / CopyPaste / procedural placements) used to walk the bundle data again and create every node one by one
// (Recurse: ~30 µs per node, 150–400 ms per monument). The second build of a prefab is packed
// into a PackedScene; later builds instantiate it (~3 µs per node, meshes / materials shared as before) and repeat the
// build's registrations (colliders, particle / sound markers, IO / sim / environment tags, volume / water nodes) for the
// copy. A template is only used where a fresh build would come out the same: same build settings, same biome under the
// instance (and under every BiomeVisuals object of it), no building-block skin, no gizmo-only prefab. Cleared with the
// asset caches, on graphics changes and memory-cap evictions; LRU-capped by node count.
public partial class Main
{
    sealed class PtTpl
    {
        public PackedScene Scene; public int Nodes; public long Use; public int Hits;
        public Vector3[] BioPos; public int[] BioVal;
        public readonly List<(int[] p, VolSpec s, bool noMesh, bool tagged, int tag)> Vol = new();
        public readonly List<(int[] p, FxMarker m)> Fx = new();
        public readonly List<(int[] p, FxSoundMarker m)> Snd = new();
        public readonly List<(int[] p, FxExtraMarker m)> FxX = new();   // FxShot.cs: lights, decals, shakes, timers
        public readonly List<(int[] p, GameObject go)> Anim = new();
        public readonly List<(int[] p, AssetStudio.MonoBehaviour mb)> Io = new();
        public readonly List<(int[] p, EnvVol v)> Env = new();
        public readonly List<(int[] p, SimTagged t)> Sim = new();
        public readonly List<int[]> EnvHosts = new(), SafeHosts = new(), VolNodes = new(), Water = new();
    }
    sealed class PtRec
    {
        public int[] C0; public GTransform RootInv;
        public readonly List<(Vector3 local, int biome)> Bio = new();
    }
    readonly record struct PtKey(SerializedFile File, long Pid, string Path, int Grade, int Biome, long Sig);

    readonly Dictionary<PtKey, List<PtTpl>> _ptCache = new();
    readonly Dictionary<PtKey, int> _ptBuilds = new();
    readonly Dictionary<PtKey, HashSet<long>> _ptSigSeen = new();
    PtRec _ptRec;
    bool _ptOff;
    long _ptUse; int _ptNodes, _ptHits, _ptMade, _ptBioMiss;
    readonly Dictionary<string, int> _ptWhy = new();
    void PtNo(string why) => _ptWhy[why] = _ptWhy.TryGetValue(why, out int n) ? n + 1 : 1;
    const int PtMaxNodes = 120000, PtMaxVariants = 4;
    static readonly int PtMainThread = System.Environment.CurrentManagedThreadId;


    int PlaceTplClear()
    {
        int n = _ptCache.Count;
        _ptCache.Clear(); _ptBuilds.Clear(); _ptSigSeen.Clear(); _ptNodes = 0; _ptRec = null; _pwDone.Clear();
        return n;
    }

    bool PtUsable => !_ptOff && System.Environment.CurrentManagedThreadId == PtMainThread && !_mapBuilding && _nestedProxyDepth == 0 && !_blockSkinBuild;

    // build settings a template depends on (besides the key's prefab, grade and biome)
    long PtSig()
    {
        long h = (_perf.LodOn ? 1 : 0) | (_skipLowerLODs ? 2 : 0) | (_volumesVisible ? 4 : 0) | (_leafPruneOff ? 8 : 0) | (_lodHlodParentOff ? 16 : 0) | (_gfx.NormalMaps ? 32 : 0) | (_gizmoLabels ? 64 : 0);
        h = h * 31 + BitConverter.SingleToInt32Bits(_perf.LodBias);
        h = h * 31 + BitConverter.SingleToInt32Bits(PerfMinDist);
        h = h * 31 + (_spawnerMap?.Count ?? -1);
        h = h * 31 + _debugForceBiome;
        return h;
    }

    int[] PtCounts() => new[] { _volSpecs.Count, _fxMarkers.Count, _fxSounds.Count, _animHosts.Count, _ioEmb.Count, _envVols.Count, _envHosts.Count,
        _safeZoneHosts.Count, _volumeNodes.Count, _noMeshCols.Count, _waterBodies.Count, _simTagged.Count, _specTags.Count, _fxExtras.Count };

    // Visuals.cs BiomeVisualsBiome hook: the biome under a BiomeVisuals object, remembered relative to the instance root.
    int PtBiome(Vector3 world)
    {
        int b = BiomeAt(world.X, world.Z);
        _ptRec?.Bio.Add((_ptRec.RootInv * world, b));
        return b;
    }

    // Builder hook (BuildInstance / PlacePrefab / PlacePrefabXf), after the root's transform is set: a copy of the template
    // when one fits (the fresh root is freed), else null and the build is recorded.
    Node3D PlaceTplBegin(GameObject rootGo, string path, Node3D root)
    {
        _ptRec = null;
        if (rootGo == null || root == null) return null;
        if (_mapBuilding) { _pwDone.Add((rootGo.assetsFile, rootGo.m_PathID)); return null; }   // map loads warm their prefabs themselves (LoadWarm.cs)
        if (PtUsable && !IsTriggerVolume(path))
        {
            var xf = root.Transform;
            BeginInstanceBiome(xf.Origin.X, xf.Origin.Z);
            var key = new PtKey(rootGo.assetsFile, rootGo.m_PathID, path, _blockBuildGrade, _curBiome, PtSig());
            if (_ptCache.TryGetValue(key, out var list))
                foreach (var t in list)
                {
                    bool ok = true;
                    for (int i = 0; i < t.BioPos.Length && ok; i++) { var w = xf * t.BioPos[i]; ok = BiomeAt(w.X, w.Z) == t.BioVal[i]; }
                    if (!ok) { _ptBioMiss++; continue; }
                    var copy = PtInstantiate(t, root.Name, xf);
                    if (copy == null) break;
                    root.Free();
                    t.Use = ++_ptUse; t.Hits++; _ptHits++;
                    return copy;
                }
            _ptRec = new PtRec { C0 = PtCounts(), RootInv = xf.AffineInverse() };
        }
        PlaceWarmRoot(rootGo);   // PlaceWarm.cs: first build of this prefab: assets on all cores
        return null;
    }

    Node3D PtInstantiate(PtTpl t, StringName name, GTransform xf)
    {
        long q = PlacementProfile.Now();
        var n = t.Scene.Instantiate<Node3D>();
        if (n == null) return null;
        PlacementProfile.Add(0, ref q);
        // owners back to none, as a built tree has them
        var st = new Stack<Node>(); st.Push(n);
        while (st.Count > 0) { var x = st.Pop(); int c = x.GetChildCount(); for (int i = 0; i < c; i++) { var ch = x.GetChild(i); ch.Owner = null; st.Push(ch); } }
        n.Name = name; n.Transform = xf;
        PlacementProfile.Add(0, ref q);
        Node3D At(int[] p) { Node x = n; foreach (int i in p) x = x.GetChild(i); return (Node3D)x; }
        foreach (var e in t.Vol)
        {
            if (_volSpecs.Count >= MaxVolSpecs) break;
            var s = e.s.Clone(); s.Host = At(e.p);
            _volSpecs.Add(s);
            if (e.noMesh) _noMeshCols.Add(s);
            if (e.tagged) _specTags[s] = e.tag;
        }
        foreach (var e in t.Fx) _fxMarkers.Add(new FxMarker { Node = At(e.p), IsRoot = e.m.IsRoot, Ps = e.m.Ps, Psr = e.m.Psr, FBlob = e.m.FBlob, FPSIdx = e.m.FPSIdx, FPSRIdx = e.m.FPSRIdx });
        foreach (var e in t.Snd) _fxSounds.Add(new FxSoundMarker { Node = At(e.p), Mb = e.m.Mb, Kind = e.m.Kind, FBlob = e.m.FBlob, FMbIdx = e.m.FMbIdx });
        foreach (var e in t.FxX) _fxExtras.Add(new FxExtraMarker { Node = At(e.p), Comp = e.m.Comp, Kind = e.m.Kind, Cls = e.m.Cls });
        foreach (var e in t.Anim) _animHosts.Add((At(e.p), e.go));
        foreach (var e in t.Io) _ioEmb.Add((At(e.p), e.mb));
        foreach (var e in t.Env) _envVols.Add(new EnvVol { Host = At(e.p), G = e.v.G, Local = e.v.Local });
        foreach (var p in t.EnvHosts) _envHosts.Add(At(p));
        foreach (var p in t.SafeHosts) _safeZoneHosts.Add(At(p));
        foreach (var p in t.VolNodes) _volumeNodes.Add(At(p));
        foreach (var p in t.Water) _waterBodies.Add((MeshInstance3D)At(p));
        foreach (var e in t.Sim) _simTagged.Add(new SimTagged { Host = At(e.p), Go = e.t.Go, Mb = e.t.Mb, Kind = e.t.Kind });
        PlacementProfile.Add(1, ref q);
        return n;
    }

    // Builder hook before returning: keep the recorded build as a template (second build of a prefab).
    void PlaceTplEnd(GameObject rootGo, string path, Node3D root)
    {
        var rec = _ptRec; _ptRec = null;
        if (rec == null || root == null || !PtUsable || !GodotObject.IsInstanceValid(root)) return;
        long q = PlacementProfile.Now();
        var c1 = PtCounts();
        for (int i = 0; i < c1.Length; i++) if (c1[i] < rec.C0[i]) { PtNo("registry " + i + " shrank"); return; }   // not a plain build
        if (root.GetChildCount() == 0) return;
        if (PtEditorOnly(root) is string why) { PtNo(why); return; }
        var key = new PtKey(rootGo.assetsFile, rootGo.m_PathID, path, _blockBuildGrade, _curBiome, PtSig());
        if (_ptCache.TryGetValue(key, out var have) && have.Count >= PtMaxVariants) { PtNo("variants full"); return; }
        // every node with its child-index path; owner = root for packing
        var paths = new Dictionary<Node, int[]>();
        var all = new List<Node>();
        var st = new Stack<(Node n, int[] p)>(); st.Push((root, Array.Empty<int>()));
        bool meshes = false;
        while (st.Count > 0)
        {
            var (x, p) = st.Pop();
            paths[x] = p;
            int c = x.GetChildCount();
            for (int i = 0; i < c; i++)
            {
                var ch = x.GetChild(i);
                if (!meshes && ch is MeshInstance3D) meshes = true;
                var cp = new int[p.Length + 1]; Array.Copy(p, cp, p.Length); cp[p.Length] = i;
                all.Add(ch); st.Push((ch, cp));
            }
        }
        if (!meshes) { PtNo("no meshes"); return; }
        _ptBuilds.TryGetValue(key, out int built);
        _ptBuilds[key] = ++built;
        if (built < 2) return;   // kept from the second build of a prefab (library arm: preview, then ghost)
        // a template exists but the biome under one of its BiomeVisuals objects differs here: keep a variant only for a
        // biome layout seen twice (placing a big monument at ever new spots must not pay a pack each time)
        long sig = 17; foreach (var b in rec.Bio) sig = sig * 31 + b.biome;
        if (have != null && have.Count > 0)
        {
            if (!_ptSigSeen.TryGetValue(key, out var seen)) _ptSigSeen[key] = seen = new HashSet<long>();
            if (seen.Add(sig)) { PtNo("new biome layout"); return; }
        }
        var t = new PtTpl { Nodes = all.Count + 1, BioPos = rec.Bio.Select(b => b.local).ToArray(), BioVal = rec.Bio.Select(b => b.biome).ToArray() };
        bool bad = false;
        int[] P(Node n) { if (n != null && GodotObject.IsInstanceValid(n) && paths.TryGetValue(n, out var p)) return p; bad = true; return null; }
        static bool Dead(Node n) => n == null || !GodotObject.IsInstanceValid(n);
        int noMesh = 0, tagged = 0;
        var safe = new HashSet<Node3D>();
        for (int i = rec.C0[0]; i < c1[0]; i++)
        {
            var s = _volSpecs[i];
            if (Dead(s.Host)) continue;
            bool nm = _noMeshCols.Contains(s), tg = _specTags.TryGetValue(s, out int tag);
            if (nm) noMesh++; if (tg) tagged++;
            t.Vol.Add((P(s.Host), s, nm, tg, tag));
            if (_safeZoneHosts.Contains(s.Host)) safe.Add(s.Host);
        }
        for (int i = rec.C0[1]; i < c1[1]; i++) { var m = _fxMarkers[i]; if (!Dead(m.Node)) t.Fx.Add((P(m.Node), m)); }
        for (int i = rec.C0[2]; i < c1[2]; i++) { var m = _fxSounds[i]; if (!Dead(m.Node)) t.Snd.Add((P(m.Node), m)); }
        for (int i = rec.C0[13]; i < c1[13]; i++) { var m = _fxExtras[i]; if (!Dead(m.Node)) t.FxX.Add((P(m.Node), m)); }
        for (int i = rec.C0[3]; i < c1[3]; i++) { var a = _animHosts[i]; if (!Dead(a.host)) t.Anim.Add((P(a.host), a.go)); }
        for (int i = rec.C0[4]; i < c1[4]; i++) { var a = _ioEmb[i]; if (!Dead(a.host)) t.Io.Add((P(a.host), a.mb)); }
        var envHosts = new HashSet<Node3D>();
        for (int i = rec.C0[5]; i < c1[5]; i++) { var v = _envVols[i]; if (Dead(v.Host)) continue; t.Env.Add((P(v.Host), v)); if (_envHosts.Contains(v.Host)) envHosts.Add(v.Host); }
        foreach (var h in envHosts) t.EnvHosts.Add(P(h));
        foreach (var h in safe) t.SafeHosts.Add(P(h));
        for (int i = rec.C0[8]; i < c1[8]; i++) { var v = _volumeNodes[i]; if (!Dead(v)) t.VolNodes.Add(P(v)); }
        for (int i = rec.C0[10]; i < c1[10]; i++) { var v = _waterBodies[i]; if (!Dead(v)) t.Water.Add(P(v)); }
        for (int i = rec.C0[11]; i < c1[11]; i++) { var v = _simTagged[i]; if (!Dead(v.Host)) t.Sim.Add((P(v.Host), v)); }
        // every registration of this build must be one we repeat for copies
        if (bad || envHosts.Count != c1[6] - rec.C0[6] || safe.Count != c1[7] - rec.C0[7] || noMesh != c1[9] - rec.C0[9] || tagged != c1[12] - rec.C0[12]) { PtNo(bad ? "node outside" : $"sets {envHosts.Count}/{c1[6] - rec.C0[6]} {safe.Count}/{c1[7] - rec.C0[7]} {noMesh}/{c1[9] - rec.C0[9]} {tagged}/{c1[12] - rec.C0[12]}"); return; }
        foreach (var n in all) n.Owner = root;
        var ps = new PackedScene();
        var err = ps.Pack(root);
        foreach (var n in all) n.Owner = null;
        if (err != Error.Ok) { PtNo("pack " + err); return; }
        t.Scene = ps; t.Use = ++_ptUse;
        if (have == null) _ptCache[key] = have = new List<PtTpl>();
        have.Add(t);
        _ptNodes += t.Nodes; _ptMade++;
        while (_ptNodes > PtMaxNodes && _ptCache.Count > 0) PtDropOldest();
        PlacementProfile.Add(2, ref q);
    }

    // building-block skins (grade swaps rebuild them) and the gizmos / markers PlacePrefabXf gives mesh-less prefabs
    // (FX handles register elsewhere) are not templated; matched by what made them, not by name alone
    string PtEditorOnly(Node3D root)
    {
        if (root.GetNodeOrNull("BlockSkin") is Node bs && bs.HasMeta("rb_block_path")) return "building block";
        if (root.GetNodeOrNull("Gizmo") is MeshInstance3D g && (g.Mesh == _gizmoMesh || g.Mesh == _neutralMarkerMesh)) return "gizmo";
        if (root.GetNodeOrNull("VolumeGizmo") is MeshInstance3D v && v.MaterialOverride == _volGizmoMat) return "volume gizmo";
        if (root.GetNodeOrNull("RadiationSphere") is MeshInstance3D r && r.MaterialOverride == _radSphereMat) return "radiation sphere";
        return null;
    }

    void PtDropOldest()
    {
        PtKey bk = default; PtTpl bt = null;
        foreach (var kv in _ptCache) foreach (var t in kv.Value) if (bt == null || t.Use < bt.Use) { bt = t; bk = kv.Key; }
        if (bt == null) return;
        var l = _ptCache[bk]; l.Remove(bt); if (l.Count == 0) _ptCache.Remove(bk);
        _ptNodes -= bt.Nodes;
    }

    string PtStats() => $"templates={_ptCache.Sum(k => k.Value.Count)} nodes={_ptNodes} made={_ptMade} hits={_ptHits} biomeMisses={_ptBioMiss} warm-ups={_pwRuns} ({_pwMs:0} ms){(_ptWhy.Count > 0 ? " not kept: " + string.Join(", ", _ptWhy.Select(k => $"{k.Key} ×{k.Value}")) : "")}";
}
