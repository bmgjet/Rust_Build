using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Text;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Ferrite LOD port (Lod.cs parity, perf-only): Rust's RendererLOD / MeshLOD / TreeLOD components and
// their States lists are cooked Unity-shaped, so the distance-range system is re-implemented on the
// cooked graph. Unity keys renderers by PathID; ferrite keys them by the GameObject index resolved
// from States[].renderer (fileId -> CookedAsset.TryFindObject -> Owner). The descriptors are scanned
// once per prefab (cached by path — like FerriteFxFor) and applied per instance: kind 2 (renderer
// states) fills the per-build range map before children are built; kind 1 (mesh states) adds the
// _LOD{i} sibling nodes with their ranges when the renderer node is built; lower-LOD children kept
// by a state (LodKeepChild parity) survive the LOD0-only rule. A Ferrite client has no monument
// far models (its LODMasterMesh components carry no mesh, the *_hlod prefabs are empty): see FerriteLodFar.
public partial class Main
{
    sealed class LodDescF
    {
        public int Kind;            // 1 mesh states, 2 renderer states
        public float[] Dist;
        public (AssetGuid guid, long fileId)[] Meshes;   // kind 1
        public int[] Renderers;     // kind 2: owning GameObject index (0 = none)
        public bool[] NoShadow;
        public (AssetGuid guid, long fileId)[] StMesh; public AssetGuid[][] StMats;   // kind 2, renderer -2: the state's own mesh / materials
        public bool[] Imp;          // kind 2: the state's renderer is a tree's Impostor card
        public bool Tree;
        public int Comp;            // the component's object index
        public bool Hlod;           // listed by a monument's LODMasterMesh
    }

    readonly Dictionary<string, Dictionary<int, LodDescF[]>> _ferriteLodCache = new(System.StringComparer.OrdinalIgnoreCase);
    Dictionary<int, LodDescF[]> _ferriteLodDescs;          // current build: GameObject index -> descriptors
    readonly Dictionary<long, Vector2> _lodByRendererF = new();
    readonly HashSet<long> _lodCullRendererF = new();
    readonly Dictionary<long, float> _lodTreeF = new();
    readonly HashSet<long> _lodHlodF = new();   // GameObjects drawn by an Hlod descriptor

    // On a Unity client a monument's baked far model takes over from its pieces. Without one, a piece that would vanish at its
    // own distance stays (as its lowest level) as long as it is large enough to be seen: cranes, chimneys, halls, containers.
    const float LodFarPerMetre = 60f;
    static void FerriteLodFar(MeshInstance3D mi)
    {
        if (!mi.HasMeta("lodc") || !mi.HasMeta("lodr") || mi.Mesh == null) return;
        var r = (Vector2)mi.GetMeta("lodr");
        float scale = 1f;
        for (Node n = mi; n is Node3D n3; n = n.GetParent()) { var s = n3.Transform.Basis.Scale.Abs(); scale *= System.Math.Max(s.X, System.Math.Max(s.Y, s.Z)); }
        float far = mi.Mesh.GetAabb().GetLongestAxisSize() * scale * LodFarPerMetre;
        if (r.Y <= 0f || far <= r.Y) return;
        mi.SetMeta("lodr", new Vector2(r.X, far)); mi.SetMeta("lodfar", far);   // lodfar: HideTriggers.cs, Game View Distances
    }

    // ---- scan (once per prefab path) ----

    unsafe Dictionary<int, LodDescF[]> FerriteLodScan(string path, PinnedBlob blob)
    {
        if (_ferriteLodCache.TryGetValue(path, out var cached)) return cached;
        var map = new Dictionary<int, LodDescF[]>();
        try
        {
            if (_ferriteSi != null && CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca))
            {
                var si = FerriteSiView();
                if (si.IsValid)
                {
                    HashSet<int> hlod = null;
                    for (int o = 0; o < ca.ObjectCount; o++)
                    {
                        if ((ca.Object(o).Flags & CookedObjectFlags.GameObject) == 0) continue;
                        var comps = ca.ComponentsOf(o);
                        List<LodDescF> list = null;
                        for (int c = 0; c < comps.Length; c++)
                        {
                            int co = comps[c];
                            if (ca.Object(co).ClassId != ClMonoBehaviour) continue;
                            string cls = FerriteClassAt(ca, co, si, true);
                            if (cls == null) continue;
                            if (cls == "LODMasterMesh" && ca.FieldsOf(co).TryGet("ChildComponents"u8, out var hv) && hv.TryGetBlock(out var hl))
                                for (int k = 0; k < hl.Count; k++) if (FerriteRefObject(ca, hl[k]) is int hc && hc >= 0) (hlod ??= new()).Add(hc);
                            if (cls is not ("MeshLOD" or "MeshTreeLOD" or "RendererLOD" or "TreeLOD")) continue;
                            var d = FerriteLodParse(ca, co, cls);
                            if (d != null) { d.Comp = co; (list ??= new List<LodDescF>()).Add(d); }
                        }
                        if (list != null) map[o] = list.ToArray();
                    }
                    if (hlod != null) foreach (var ds in map.Values) foreach (var d in ds) d.Hlod = hlod.Contains(d.Comp);
                }
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[ferrite] LOD scan '{path}' failed: {ex.Message}"); }
        _ferriteLodCache[path] = map;
        return map;
    }

    // LodParse parity: States[].distance / disableShadows / mesh (kind 1) / renderer (kind 2, resolved
    // to the owning GameObject index; billboard/impostor renderers keep the previous state's range).
    unsafe LodDescF FerriteLodParse(CookedAsset ca, int mbIdx, string cls)
    {
        int kind = cls is "MeshLOD" or "MeshTreeLOD" ? 1 : 2;
        var gf = ca.FieldsOf(mbIdx);
        if (!gf.TryGet("States"u8, out var stV) || stV.Kind != CookedValueKind.List || !stV.TryGetBlock(out var st) || st.Count == 0) return null;
        int n = st.Count;
        var d = new LodDescF { Kind = kind, Dist = new float[n], NoShadow = new bool[n], Tree = cls == "TreeLOD" };
        if (kind == 1) d.Meshes = new (AssetGuid, long)[n]; else { d.Renderers = new int[n]; d.Imp = new bool[n]; d.StMesh = new (AssetGuid, long)[n]; d.StMats = new AssetGuid[n][]; }
        for (int i = 0; i < n; i++)
        {
            if (!st[i].TryGetBlock(out var s)) return null;
            if (s.TryGet("distance"u8, out var dv) && FerriteSingle(dv, out float dist)) d.Dist[i] = dist;
            if (FerriteFieldBool(ca, s, "disableShadows"u8, false)) d.NoShadow[i] = true;
            if (kind == 1)
            {
                if (s.TryGet("mesh"u8, out var mv) && FerriteTryRef(mv, out var mg, out var mf) && !mg.IsEmpty) d.Meshes[i] = (mg, mf);
            }
            else
            {
                // no renderer at all: nothing is drawn from here on (0, the cull distance); one that can't be found: -1, the state before reaches on
                bool named = s.TryGet("renderer"u8, out var rv) && (rv.Kind == CookedValueKind.LocalRef || (rv.Kind == CookedValueKind.Ref && rv.TryGetReference(out long rfid, out var rg, out _) && (rfid != 0 || !rg.IsEmpty)));
                d.Renderers[i] = named ? -1 : 0;
                if (named && FerriteRefObject(ca, rv) is int ridx && ridx >= 0)   // FerriteSkinPose.cs: a renderer of this prefab
                {
                    int owner = ca.Object(ridx).Owner;
                    string rn = owner > 0 ? FerriteText(ca, ca.FieldsOf(owner), "m_Name"u8) : null;
                    d.Renderers[i] = LodIsBillboard(rn) ? -1 : owner;
                    d.Imp[i] = owner > 0 && FerriteIsImpostor(ca, ca.ComponentsOf(owner));
                }
                // The cooker strips most lower-LOD GameObjects from the prefab (rocks, cliffs, buildings) and keeps the state's mesh
                // and materials instead: drawn from those. Without them the full mesh reached to any distance.
                else if (s.TryGet("stateMesh"u8, out var smv) && FerriteTryRef(smv, out var smg, out var smf) && !smg.IsEmpty && !FerriteLodCardAsset(smg))
                {
                    d.Renderers[i] = -2; d.StMesh[i] = (smg, smf);
                    if ((s.TryGet("stateMaterials"u8, out var mlv) || s.TryGet("defaultMaterials"u8, out mlv)) && mlv.TryGetBlock(out var ml))
                    {
                        d.StMats[i] = new AssetGuid[ml.Count];
                        for (int m = 0; m < ml.Count; m++) if (FerriteTryRef(ml[m], out var mg2, out _)) d.StMats[i][m] = mg2;
                    }
                }
            }
        }
        if (kind == 2)
        {
            if (d.Renderers[0] < 0)   // state 0's own renderer not named: the one beside the component, if there is one
            {
                int go = ca.Object(mbIdx).Owner; bool own = false;
                if (go > 0) foreach (int co in ca.ComponentsOf(go)) own |= ca.Object(co).ClassId == ClMeshRenderer;
                d.Renderers[0] = own ? go : 0;
            }
            for (int i = 1; i < n; i++) if (d.Renderers[i] == -1) { d.Renderers[i] = d.Renderers[i - 1]; d.StMesh[i] = d.StMesh[i - 1]; d.StMats[i] = d.StMats[i - 1]; }
        }
        return d;
    }

    // A billboard / impostor picture's mesh, by its asset path.
    bool FerriteLodCardAsset(AssetGuid g) => _ferrite.TryFindByGuidOnly(g, out var p, out int e) && _ferrite.PathOf(p, e) is string path
        && (path.Contains("billboard", System.StringComparison.OrdinalIgnoreCase) || path.Contains("impostor", System.StringComparison.OrdinalIgnoreCase));

    // Rust's Impostor component: a tree's (or hemp's) last LOD state, a flat card turned toward the camera by its shader.
    unsafe bool FerriteIsImpostor(CookedAsset ca, System.ReadOnlySpan<int> comps)
    {
        if (_ferriteSi == null) return false;
        var si = FerriteSiView();
        for (int c = 0; c < comps.Length; c++)
            if (ca.Object(comps[c]).ClassId == ClMonoBehaviour && FerriteClassAt(ca, comps[c], si, si.IsValid) == "Impostor") return true;
        return false;
    }

    // ---- per-build application ----
    readonly Dictionary<long, List<(LodDescF d, int state, Vector2 range, bool cull)>> _lodStatesF = new();

    // LodScanGo parity (kind 2): the state ranges of this GameObject's RendererLOD/TreeLOD descriptors.
    void FerriteLodRanges(LodDescF d)
    {
        int n = d.Dist.Length;
        // an Impostor card is not built (Rust turns it toward the camera in its shader; drawn fixed it is a flat picture):
        // the mesh state before it reaches on
        var rens = d.Renderers;
        if (d.Imp != null && System.Array.IndexOf(d.Imp, true) >= 0)
        {
            rens = (int[])d.Renderers.Clone();
            for (int i = 1; i < n; i++) if (d.Imp[i]) rens[i] = rens[i - 1];
        }
        // states drawn from their own mesh hang on the first renderer that exists (same place: LOD siblings)
        int anchor = System.Array.Find(rens, r => r > 0);
        for (int i = 1; anchor > 0 && i < n; i++)
        {
            if (rens[i] != -2) continue;
            int j = i + 1;
            while (j < n && rens[j] == -2 && d.StMesh[j].guid == d.StMesh[i].guid && d.StMesh[j].fileId == d.StMesh[i].fileId) j++;
            if (!_lodStatesF.TryGetValue(anchor, out var l)) _lodStatesF[anchor] = l = new();
            l.Add((d, i, new Vector2(d.Dist[i], j < n ? d.Dist[j] : 0f), j < n && rens[j] == 0));
            i = j - 1;
        }
        for (int i = 0; i < n; i++)
        {
            long rid = rens[i];
            if (rid == 0 || rid == -2) continue;
            var r0 = new Vector2(i == 0 ? 0f : d.Dist[i], i + 1 < n ? d.Dist[i + 1] : 0f);
            var r = r0;
            if (_lodByRendererF.TryGetValue(rid, out var old))   // same renderer in consecutive states
                r = new Vector2(System.Math.Min(old.X, r.X), old.Y <= 0f || r.Y <= 0f ? 0f : System.Math.Max(old.Y, r.Y));
            _lodByRendererF[rid] = r;
            if (d.Hlod) _lodHlodF.Add(rid);
            if (d.Tree) _lodTreeF[rid] = d.Dist[n - 1];   // GameDist28.cs
            if (i + 1 < n && rens[i + 1] == 0 && r.Y == r0.Y) _lodCullRendererF.Add(rid); else _lodCullRendererF.Remove(rid);
        }
    }

    // LodAttach parity: kind-1 mesh states (the _LOD{i} siblings with their ranges) + the kind-2 range
    // from the parent's descriptors. Called right after the renderer's MeshInstance3D was added.
    unsafe void FerriteLodAttach(CookedAsset ca, int goIndex, int rendererObj, MeshInstance3D mi, Node3D parent)
    {
        if (!_lodBuildActive) return;
        Vector2? range = null; bool far = _lodHlodF.Contains(goIndex);
        // (a renderer without a LOD component of its own still takes the range its parent's RendererLOD / TreeLOD gave it,
        // below: returning here dropped every tree's lower levels, so each drew its LOD0 at any distance)
        var descs = _ferriteLodDescs != null && _ferriteLodDescs.TryGetValue(goIndex, out var own) ? own : System.Array.Empty<LodDescF>();
        foreach (var d in descs)
        {
            if (d.Kind != 1) continue;
            far |= d.Hlod;
            int n = d.Dist.Length;
            var meshes = new ArrayMesh[n];
            for (int k = 0; k < n; k++)
            {
                var (mg, mf) = d.Meshes[k];
                if (mg.IsEmpty) continue;
                meshes[k] = GetFerriteMesh(mg, mf);
            }
            for (int k = 1; k < n; k++) if (meshes[k] == null) meshes[k] = meshes[k - 1];
            float end0 = n > 1 ? d.Dist[1] : 0f;
            var mesh0 = d.Meshes[0];
            int i = 1;
            // repeated mesh = same node (Unity compares m_PathID; ferrite compares (guid, fileId))
            while (i < n && !d.Meshes[i].guid.IsEmpty && d.Meshes[i].guid == mesh0.guid && d.Meshes[i].fileId == mesh0.fileId)
            { end0 = i + 1 < n ? d.Dist[i + 1] : 0f; i++; }
            if (i < n && d.Meshes[i].guid.IsEmpty) end0 = d.Dist[i];
            range = new Vector2(0f, end0);
            if (i < n && d.Meshes[i].guid.IsEmpty && range.Value.Y == end0) mi.SetMeta("lodc", true);
            while (i < n && !d.Meshes[i].guid.IsEmpty)
            {
                var ptr = d.Meshes[i];
                int j = i + 1;
                while (j < n && !d.Meshes[j].guid.IsEmpty && d.Meshes[j].guid == ptr.guid && d.Meshes[j].fileId == ptr.fileId) j++;
                var r = new Vector2(d.Dist[i], j < n ? d.Dist[j] : 0f);
                var lm = meshes[i];
                if ((r.Y <= 0f || r.X < r.Y) && lm != null)
                {
                    var sib = new MeshInstance3D { Name = mi.Name.ToString() + "_LOD" + i, Mesh = lm, Transform = mi.Transform, CastShadow = d.NoShadow[i] ? GeometryInstance3D.ShadowCastingSetting.Off : mi.CastShadow };
                    ApplyFerriteMaterials(sib, ca, rendererObj);
                    sib.SetMeta("lodr", r); sib.SetMeta("lods", true);
                    if (j < n && d.Meshes[j].guid.IsEmpty && r.Y == d.Dist[j]) sib.SetMeta("lodc", true);
                    parent.AddChild(sib);
                    if (d.Hlod) FerriteLodFar(sib);
                    LodApplyNow(sib);
                }
                i = j;
            }
            break;
        }
        if (range == null && _lodByRendererF.TryGetValue(goIndex, out var rr)) { range = rr; if (_lodCullRendererF.Contains(goIndex)) mi.SetMeta("lodc", true); }
        if (range == null) return;
        mi.SetMeta("lodr", range.Value);
        if (far) FerriteLodFar(mi);
        if (_lodTreeF.TryGetValue(goIndex, out float treeLast)) mi.SetMeta("lodt", treeLast);   // GameDist28.cs
        LodApplyNow(mi);
        if (!_lodStatesF.TryGetValue(goIndex, out var states)) return;
        foreach (var (d, i, r, cull) in states)
        {
            if (r.Y > 0f && r.X >= r.Y || GetFerriteMesh(d.StMesh[i].guid, d.StMesh[i].fileId) is not { } sm || sm.GetSurfaceCount() == 0) continue;
            var sib = new MeshInstance3D { Name = mi.Name.ToString() + "_LOD" + i, Mesh = sm, Transform = mi.Transform, CastShadow = d.NoShadow[i] ? GeometryInstance3D.ShadowCastingSetting.Off : mi.CastShadow };
            var mats = d.StMats[i];
            for (int s = 0; s < sm.GetSurfaceCount(); s++)
                sib.SetSurfaceOverrideMaterial(s, mats is { Length: > 0 } && s >= mats.Length ? NoDrawMat : (mats is { Length: > 0 } ? BiomeMaterial(GetFerriteMaterial(mats[System.Math.Min(s, mats.Length - 1)])) : null) ?? mi.GetSurfaceOverrideMaterial(System.Math.Min(s, mi.Mesh?.GetSurfaceCount() - 1 ?? 0)) ?? debugMat);
            FixMaterialOrder(sib);
            sib.SetMeta("lodr", r); sib.SetMeta("lods", true);
            if (cull) sib.SetMeta("lodc", true);
            if (d.Tree) sib.SetMeta("lodt", d.Dist[^1]);
            parent.AddChild(sib);
            if (d.Hlod) FerriteLodFar(sib);
            LodApplyNow(sib);
        }
    }
}