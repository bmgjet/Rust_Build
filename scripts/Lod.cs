using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio;
using GameObject = AssetStudio.GameObject;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;

namespace RustBuild;

// Level of detail from the bundles: Rust's RendererLOD / MeshLOD components and Unity LODGroups.
public partial class Main
{
    // Rust LOD components (client Assembly-CSharp): MeshLOD / MeshTreeLOD swap the mesh of their own renderer per distance
    // state, RendererLOD / TreeLOD enable one renderer per state (the *_LOD1/_LOD2 children), a null mesh / renderer in
    // the last state culls the object beyond that distance. LODMasterMesh (monument "_hlod") replaces its ChildComponents
    // with one baked low-res mesh beyond Distance. State i is shown from States[i].distance to States[i+1].distance.
    // Godot: one MeshInstance3D per state with visibility_range_begin/end (meta "lodr" = unscaled range, end 0 = none;
    // meta "lods" = extra LOD / HLOD node, hidden while game LOD is off). Distances x Graphics > LOD distance.
    sealed class LodDesc
    {
        public int Kind;            // 1 mesh states, 2 renderer states, 3 HLOD master
        public long CompId;
        public float[] Dist;
        public PPtr<AssetStudio.Mesh>[] Meshes;
        public long[] Renderers;
        public bool[] NoShadow;
        public float MasterDist;
        public HashSet<long> Children;
        public PPtr<AssetStudio.Mesh> Replacement;
        public bool Tree;   // TreeLOD: the last state starts at its own distance (GameDist28.cs)
    }
    static readonly LodDesc[] NoLod = Array.Empty<LodDesc>();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(SerializedFile, long), LodDesc[]> _lodGoCache = new();
    readonly Dictionary<long, Vector2> _lodByRenderer = new();
    readonly HashSet<long> _lodCullRenderer = new();   // renderers whose range end culls the object (no lower state follows)
    HashSet<long> _lodCut;
    float _lodCutDist;
    bool _lodBuildActive;
    int _lodNodes, _lodHlods, _lodUnresolved;
    string _lodUnresolvedEx;

    bool PerfLodBuild => _perf.LodOn;

    LodDesc[] LodDescsFor(GameObject g)
    {
        var key = (g.assetsFile, g.m_PathID);
        if (_lodGoCache.TryGetValue(key, out var r)) return r;
        List<LodDesc> list = null;
        foreach (var cp in g.m_Components)
        {
            if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
            int kind = ms.m_ClassName switch { "MeshLOD" or "MeshTreeLOD" => 1, "RendererLOD" or "TreeLOD" => 2, "LODMasterMesh" => 3, _ => 0 };
            if (kind == 0) continue;
            LodDesc d = null;
            try { d = LodParse(mb, kind); } catch { }
            if (d != null) { d.Tree = ms.m_ClassName == "TreeLOD"; (list ??= new()).Add(d); }
        }
        r = list?.ToArray() ?? NoLod;
        _lodGoCache[key] = r;
        return r;
    }

    static LodDesc LodParse(MonoBehaviour mb, int kind)
    {
        if (mb.ToType() is not System.Collections.IDictionary f) return null;
        var d = new LodDesc { Kind = kind, CompId = mb.m_PathID };
        if (kind == 3)
        {
            d.MasterDist = f.Contains("Distance") ? Convert.ToSingle(f["Distance"]) : 0f;
            if (f["ReplacementMesh"] is System.Collections.IDictionary rm && Convert.ToInt64(rm["m_PathID"]) != 0)
                d.Replacement = new PPtr<AssetStudio.Mesh>(Convert.ToInt32(rm["m_FileID"]), Convert.ToInt64(rm["m_PathID"]), mb.assetsFile);
            d.Children = new HashSet<long>();
            if (f["ChildComponents"] is System.Collections.IList cl)
                foreach (var c in cl) if (c is System.Collections.IDictionary pp) d.Children.Add(Convert.ToInt64(pp["m_PathID"]));
            return d.MasterDist > 0f && d.Children.Count > 0 ? d : null;
        }
        if (f["States"] is not System.Collections.IList st || st.Count == 0) return null;
        int n = st.Count;
        d.Dist = new float[n]; d.NoShadow = new bool[n];
        if (kind == 1) d.Meshes = new PPtr<AssetStudio.Mesh>[n]; else d.Renderers = new long[n];
        for (int i = 0; i < n; i++)
        {
            if (st[i] is not System.Collections.IDictionary s) return null;
            d.Dist[i] = s.Contains("distance") ? Convert.ToSingle(s["distance"]) : 0f;
            d.NoShadow[i] = s.Contains("disableShadows") && Convert.ToInt32(s["disableShadows"]) != 0;
            if (kind == 1 && s["mesh"] is System.Collections.IDictionary mp && Convert.ToInt64(mp["m_PathID"]) != 0)
                d.Meshes[i] = new PPtr<AssetStudio.Mesh>(Convert.ToInt32(mp["m_FileID"]), Convert.ToInt64(mp["m_PathID"]), mb.assetsFile);
            else if (kind == 2 && s["renderer"] is System.Collections.IDictionary rp)
            {
                d.Renderers[i] = Convert.ToInt64(rp["m_PathID"]);
                // tree billboards / impostors need the game's camera-facing shader (drawn as big flat slabs here): the
                // state before keeps showing instead
                if (d.Renderers[i] != 0 && new PPtr<Renderer>(Convert.ToInt32(rp["m_FileID"]), d.Renderers[i], mb.assetsFile).TryGet(out var rr)
                    && rr.m_GameObject.TryGet(out var rg) && (LodIsBillboard(rg.m_Name) || GoIsImpostorCard(rg))) d.Renderers[i] = -1;
            }
        }
        if (kind == 2)   // drop billboard states: their range goes to the state before
            for (int i = 1; i < n; i++) if (d.Renderers[i] == -1) d.Renderers[i] = d.Renderers[i - 1];
        if (kind == 2 && d.Renderers[0] == -1) d.Renderers[0] = 0;
        return d;
    }

    // Rust's Impostor component: a tree's (or hemp's) last LOD state, a flat card its shader turns toward the camera. Drawn
    // fixed it was a flat picture: not built, the mesh state before it reaches on (Recurse, FerriteLod.cs).
    static bool GoIsImpostorCard(AssetStudio.GameObject go)
    {
        if (go?.m_Components == null) return false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet<AssetStudio.Object>(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "Impostor") return true;
        return false;
    }

    static bool LodIsBillboard(string n) => n != null && (n.Contains("billboard", StringComparison.OrdinalIgnoreCase) || n.Contains("impostor", StringComparison.OrdinalIgnoreCase));

    // HLOD children are not cut at the HLOD distance any more (each was measured from its own centre: near pieces stayed
    // while the HLOD already drew -> z-fighting, far ones vanished first): the HLOD is their visibility parent (MonumentHlod.cs).
    Vector2 LodCut(long comp, Vector2 r)
    {
        if (_lodCut == null || EntLodOwn || !_lodCut.Contains(comp) || _lodHlodOf.ContainsKey(comp)) return r;
        return new Vector2(r.X, r.Y <= 0f ? _lodCutDist : Math.Min(r.Y, _lodCutDist));
    }

    // Recurse hook (every GameObject, before its renderer is built). At the prefab root: the monument HLOD mesh is built
    // here (its GameObject is inactive / its renderer off in the prefab: the game enables it at runtime) and its
    // ChildComponents are cut at its distance — only when the HLOD mesh exists. Then renderer-state ranges.
    void LodScanGo(GameObject go, bool isRoot, Node rootNode)
    {
        if (isRoot)
        {
            _lodByRenderer.Clear(); _lodCullRenderer.Clear(); _lodCut = null; _lodCutDist = 0f; _lodHlodOf.Clear(); _lodHlodRenderer.Clear(); _lodTree.Clear();
            _lodBuildActive = PerfLodBuild;
            if (!_lodBuildActive) return;
            void Master(GameObject g, Transform3D local)
            {
                foreach (var d in LodDescsFor(g))
                {
                    if (d.Kind != 3) continue;
                    Renderer mr = (Renderer)g.m_MeshRenderer ?? g.m_SkinnedMeshRenderer;
                    AssetStudio.Mesh m = null;
                    if (!(d.Replacement != null && d.Replacement.TryGet(out m)) && g.m_MeshFilter != null) g.m_MeshFilter.m_Mesh.TryGet(out m);
                    if (m == null || mr == null || rootNode == null) continue;
                    var am = GetArrayMesh(m);
                    if (am == null || am.GetSurfaceCount() == 0) continue;
                    var mi = new MeshInstance3D { Name = (g.m_Name ?? "hlod") + "_HLOD", Mesh = am, Transform = local };
                    ApplyMaterials(mi, mr, m.assetsFile, m.m_PathID);
                    FixMaterialOrder(mi);
                    mi.SetMeta("lodr", new Vector2(d.MasterDist, 0f)); mi.SetMeta("lods", true);
                    LodHlodMade(mi, d);   // MonumentHlod.cs
                    rootNode.AddChild(mi);
                    LodApplyNow(mi);
                    _lodHlods++;
                    (_lodCut ??= new()).UnionWith(d.Children);
                    _lodCutDist = _lodCutDist > 0 ? Math.Min(_lodCutDist, d.MasterDist) : d.MasterDist;
                }
            }
            Master(go, Transform3D.Identity);
            foreach (var cr in go.m_Transform.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) { cg.EnsureLinks(); Master(cg, LocalTransform(ct)); }
        }
        if (!_lodBuildActive) return;
        foreach (var d in LodDescsFor(go))
        {
            if (d.Kind != 2) continue;
            int n = d.Dist.Length;
            for (int i = 0; i < n; i++)
            {
                long rid = d.Renderers[i];
                if (rid == 0) continue;
                if (_lodHlodOf.TryGetValue(d.CompId, out var hlr)) _lodHlodRenderer[rid] = hlr;   // MonumentHlod.cs
                var r0 = new Vector2(i == 0 ? 0f : d.Dist[i], i + 1 < n ? d.Dist[i + 1] : 0f);
                var r = LodCut(d.CompId, r0);
                if (_lodByRenderer.TryGetValue(rid, out var old))   // same renderer in consecutive states
                    r = new Vector2(Math.Min(old.X, r.X), old.Y <= 0f || r.Y <= 0f ? 0f : Math.Max(old.Y, r.Y));
                _lodByRenderer[rid] = r;
                if (d.Tree) _lodTree[rid] = d.Dist[n - 1];   // GameDist28.cs
                if (i + 1 < n && d.Renderers[i + 1] == 0 && r.Y == r0.Y) _lodCullRenderer.Add(rid); else _lodCullRenderer.Remove(rid);
            }
        }
    }

    // Recurse hook: lower LOD children (*_LOD1 ...) are kept when a RendererLOD state uses them.
    bool LodKeepChild(GameObject cgo)
    {
        if (!_lodBuildActive || _lodByRenderer.Count == 0) return false;
        cgo.EnsureLinks();
        Renderer r = (Renderer)cgo.m_MeshRenderer ?? cgo.m_SkinnedMeshRenderer;
        return r != null && _lodByRenderer.ContainsKey(r.m_PathID);
    }

    // Recurse hook right after a renderer's MeshInstance3D was added under `parent`.
    void LodAttach(GameObject go, Renderer mr, MeshInstance3D mi, Node parent)
    {
        if (!_lodBuildActive || mr == null) return;
        var hl = LodHlodFor(go, mr);   // MonumentHlod.cs: monument HLOD replacing this piece
        Vector2? range = null;
        foreach (var d in LodDescsFor(go))
        {
            if (d.Kind != 1) continue;
            int n = d.Dist.Length;
            // a state whose mesh does not resolve keeps showing the previous state's mesh (only an empty state culls)
            var meshes = new AssetStudio.Mesh[n];
            for (int k = 0; k < n; k++)
            {
                if (d.Meshes[k] == null) continue;
                if (d.Meshes[k].TryGet(out AssetStudio.Mesh km)) { if (k == 0 || !LodIsBillboard(km.m_Name)) meshes[k] = km; continue; }
                _lodUnresolved++;
                if (_lodUnresolvedEx == null) _lodUnresolvedEx = $"{go.m_Name} state {k} fileID={d.Meshes[k].m_FileID} pathID={d.Meshes[k].m_PathID} in {go.assetsFile?.fileName}";
            }
            for (int k = 1; k < n; k++) if (d.Meshes[k] != null && meshes[k] == null) { meshes[k] = meshes[k - 1]; d.Meshes[k] = d.Meshes[k - 1]; }
            float end0 = n > 1 ? d.Dist[1] : 0f;
            long prevId = d.Meshes[0]?.m_PathID ?? 0;
            int i = 1;
            for (; i < n && d.Meshes[i] != null && d.Meshes[i].m_PathID == prevId; i++) end0 = i + 1 < n ? d.Dist[i + 1] : 0f;   // repeated mesh = same node
            if (i < n && d.Meshes[i] == null) end0 = d.Dist[i];
            range = LodCut(d.CompId, new Vector2(0f, end0));
            if (i < n && d.Meshes[i] == null && range.Value.Y == end0) mi.SetMeta("lodc", true);
            while (i < n && d.Meshes[i] != null)
            {
                var ptr = d.Meshes[i];
                int j = i + 1;
                while (j < n && d.Meshes[j] != null && d.Meshes[j].m_PathID == ptr.m_PathID) j++;
                var r = LodCut(d.CompId, new Vector2(d.Dist[i], j < n ? d.Dist[j] : 0f));
                var lm = meshes[i];
                if ((r.Y <= 0f || r.X < r.Y) && lm != null)
                {
                    var am = GetArrayMesh(lm);
                    if (am != null && am.GetSurfaceCount() > 0)
                    {
                        var sib = new MeshInstance3D { Name = mi.Name + "_LOD" + i, Mesh = am, Transform = mi.Transform, CastShadow = d.NoShadow[i] ? GeometryInstance3D.ShadowCastingSetting.Off : mi.CastShadow };
                        ApplyMaterials(sib, mr, lm.assetsFile, lm.m_PathID);
                        FixMaterialOrder(sib);
                        sib.SetMeta("lodr", r); sib.SetMeta("lods", true);
                        if (j < n && d.Meshes[j] == null && r.Y == d.Dist[j]) sib.SetMeta("lodc", true);
                        parent.AddChild(sib);
                        LodHlodChild(sib, hl);
                        LodApplyNow(sib);
                        _lodNodes++;
                    }
                }
                i = j;
            }
            break;
        }
        LodHlodChild(mi, hl);
        if (range == null && _lodByRenderer.TryGetValue(mr.m_PathID, out var rr)) { range = rr; if (_lodCullRenderer.Contains(mr.m_PathID)) mi.SetMeta("lodc", true); }
        if (range == null) return;
        mi.SetMeta("lodr", range.Value);
        if (_lodTree.TryGetValue(mr.m_PathID, out float treeLast)) mi.SetMeta("lodt", treeLast);   // GameDist28.cs
        LodApplyNow(mi);
    }

    void LodApplyNow(MeshInstance3D mi) => PerfApplyRange(mi, 0f, 0f, 0f, PerfMinDist);

}

public partial class Main
{
    static string LodDumpDict(object o, int depth)
    {
        if (depth > 4) return "…";
        switch (o)
        {
            case System.Collections.IDictionary d:
                var parts = new List<string>();
                foreach (System.Collections.DictionaryEntry e in d)
                {
                    string k = e.Key.ToString();
                    if (depth == 0 && (k == "m_GameObject" || k == "m_Enabled" || k == "m_Script" || k == "m_Name" || k == "m_ObjectHideFlags")) continue;
                    parts.Add(k + "=" + LodDumpDict(e.Value, depth + 1));
                }
                return "{" + string.Join(" ", parts) + "}";
            case System.Collections.IList l when o is not string:
                var items = new List<string>();
                for (int i = 0; i < Math.Min(l.Count, 4); i++) items.Add(LodDumpDict(l[i], depth + 1));
                return $"[{l.Count}: " + string.Join(", ", items) + "]";
            default: return o?.ToString() ?? "null";
        }
    }
}

public partial class Main
{
}
