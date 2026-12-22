using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GameObject = AssetStudio.GameObject;
using ASMMat = AssetStudio.Material;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Rendering fixes, second pass (branch visuals2):
//  • Unity "Transparent" (_Mode 3) glass only for real Standard-style transparency: Rust's foliage / nature shaders keep a
//    stale _Mode 3 (+ _SrcBlend 1/_DstBlend 10) without the _ALPHAPREMULTIPLY_ON keyword, and ApplyGlass turned every
//    spicebush, mushroom … into a see-through, mirror-smooth surface that showed the blue sky;
//  • foliage cut-out threshold from _OpacityMaskClip (the foliage shader ignores _Cutoff);
//  • prefab WaterBody surfaces take their colour, depth fade and absorption from their own Unity water material (oasis /
//    lake / swamp water is murky olive in the game, not ocean teal);
//  • NPCs in monument spawn layouts wear their loadout: ScientistNPC/HumanNPC.loadouts → PlayerInventoryProperties.wear →
//    ItemDefinition → ItemModWearable.entityPrefab, built from the client bundles in their bind pose (label = fallback).
public partial class Main
{
    // ------------------------------------------------------------------ materials
    static bool MatHasFloat(ASMMat um, string key) { var f = um.m_SavedProperties?.m_Floats; if (f != null) foreach (var kv in f) if (kv.Key.Equals(key, System.StringComparison.OrdinalIgnoreCase)) return true; return false; }
    static bool MatHasTex(ASMMat um, string key) { var t = um.m_SavedProperties?.m_TexEnvs; if (t != null) foreach (var kv in t) if (kv.Key.Equals(key, System.StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0) return true; return false; }

    // Rust foliage shader (leaves, bushes, billboards): wind / SHDO / translucency properties.
    static bool IsRustFoliageMat(ASMMat um)
    {
        var kw = um.m_ValidKeywords;
        if (kw != null && System.Array.Exists(kw, k => k.StartsWith("_FOLIAGE", System.StringComparison.OrdinalIgnoreCase) || k.Equals("_WINDENABLED_ON", System.StringComparison.OrdinalIgnoreCase))) return true;
        return MatHasFloat(um, "_WindEnabled") || MatHasFloat(um, "_Foliage_SHDO") || MatHasTex(um, "_TranslucencyMap");
    }

    // ApplyGlass gate. Unity's Standard GUI always sets _ALPHAPREMULTIPLY_ON / _ALPHABLEND_ON with _Mode 3 / 2; a bare
    // _Mode is a leftover of a shader switch. Without the keyword only untextured or metallic/glossy surfaces are glass.
    static bool StandardTransparentReal(StandardMaterial3D m, ASMMat um)
    {
        if (IsRustFoliageMat(um)) return false;
        string n = um.m_Name ?? "";   // premultiplied decals / markings / grates are not panes (they turned into sky mirrors)
        if (n.Contains("decal", System.StringComparison.OrdinalIgnoreCase) || n.Contains("marking", System.StringComparison.OrdinalIgnoreCase) || n.Contains("grate", System.StringComparison.OrdinalIgnoreCase)) return false;
        if (MatKw(um, "_ALPHAPREMULTIPLY_ON") || MatKw(um, "_ALPHABLEND_ON")) return true;
        return m.AlbedoTexture == null || MatFloat(um, "_Metallic", 0f) >= 0.5f || MatFloat(um, "_Glossiness", 0f) >= 0.8f;
    }

    static void ApplyFoliageCutout(StandardMaterial3D m, ASMMat um)
    {
        if (m.AlbedoTexture == null || !IsRustFoliageMat(um)) return;
        // the foliage shader is rough and barely specular (_Roughness 1, _Specular 0.05); Godot's default 0.5 / 0.5 put a
        // blue sky reflection over the dark leaf albedo (the "bluish" bushes even once they were opaque)
        m.Roughness = System.Math.Clamp(MatFloat(um, "_Roughness", 1f), 0.3f, 1f);
        m.MetallicSpecular = System.Math.Clamp(MatFloat(um, "_Specular", 0.05f) * 2f, 0f, 0.5f);
        m.Metallic = 0f; m.MetallicTexture = null;
        if (m.Transparency == BaseMaterial3D.TransparencyEnum.Disabled) m.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;   // billboards without the wind keyword
        if (m.Transparency != BaseMaterial3D.TransparencyEnum.AlphaScissor) return;
        float clip = MatFloat(um, "_OpacityMaskClip", -1f);
        if (clip > 0f) m.AlphaScissorThreshold = System.Math.Clamp(clip, 0.05f, 0.9f);
        m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;   // FoliageNormals uses a back-culled copy where the mesh carries both windings
        m.SetMeta("foliage", true);
    }

    // Leaf cards have near-horizontal normals: under a high sun Godot lit them only by the blue sky ambient (dark teal
    // bushes), and a double-sided material flips the normal on the back face. Rust's foliage shader lights leaves
    // through translucency / SH directional occlusion instead. The editor bends foliage normals toward the mesh's up axis
    // and adds the reversed triangles, so both sides of a card share the bent normal (back-culled material copy).
    static readonly Dictionary<(ulong, int), ArrayMesh> _foliageMeshCache = new();
    static readonly Dictionary<StandardMaterial3D, StandardMaterial3D> _foliageBackMats = new();
    const float FoliageNormalBend = 0.6f;

    // Big prefabs build on worker threads while the main thread places others: the shared caches need the lock, and one odd mesh
    // must not abort the whole map load (0.2 crash report: ArgumentOutOfRangeException here ended ReloadMapAsync).
    static readonly object _foliageLock = new();
    static void FoliageNormals(MeshInstance3D mi)
    {
        lock (_foliageLock)
        {
            try { FoliageNormalsLocked(mi); }
            catch (System.Exception e) { GD.Print($"[foliage] {mi.Name}: kept the original normals ({e.GetType().Name}: {e.Message})"); }
        }
    }

    static void FoliageNormalsLocked(MeshInstance3D mi)
    {
        if (mi.Mesh is not ArrayMesh am || am.HasMeta("foliage_bent")) return;
        int n = am.GetSurfaceCount(), mask = 0;
        var mats = new Godot.Material[n];
        for (int s = 0; s < n; s++)
        {
            mats[s] = mi.GetSurfaceOverrideMaterial(s) ?? am.SurfaceGetMaterial(s);
            if (s < 30 && mats[s] is StandardMaterial3D sm && sm.HasMeta("foliage") && am.SurfaceGetPrimitiveType(s) == Mesh.PrimitiveType.Triangles) mask |= 1 << s;
        }
        if (mask == 0) return;
        var key = (am.GetInstanceId(), mask);
        if (!_foliageMeshCache.TryGetValue(key, out var bent))
        {
            bent = new ArrayMesh { ResourceName = am.ResourceName };
            var cpu = MeshCpuTake(am);   // PlaceWarm.cs: the arrays it was just made from (a GPU read-back stalled ~10 ms per surface)
            for (int s = 0; s < n; s++)
            {
                var arr = cpu != null && s < cpu.Count ? cpu[s] : MeshArrays(am, s);
                if (arr.Count < (int)Mesh.ArrayType.Max) return;   // no GPU buffer to read back (out of video memory): keep the mesh
                if ((mask & (1 << s)) != 0 && arr[(int)Mesh.ArrayType.Normal].VariantType == Variant.Type.PackedVector3Array)
                {
                    var nr = arr[(int)Mesh.ArrayType.Normal].AsVector3Array();
                    for (int i = 0; i < nr.Length; i++)
                    {
                        var b = nr[i].Lerp(Vector3.Up, FoliageNormalBend);
                        nr[i] = b.LengthSquared() > 1e-6f ? b.Normalized() : Vector3.Up;
                    }
                    arr[(int)Mesh.ArrayType.Normal] = nr;
                    int vc = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array().Length;
                    int[] idx = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array ? arr[(int)Mesh.ArrayType.Index].AsInt32Array() : Enumerable.Range(0, vc).ToArray();
                    var both = new int[idx.Length * 2];
                    System.Array.Copy(idx, both, idx.Length);
                    for (int t = 0; t + 2 < idx.Length; t += 3) { both[idx.Length + t] = idx[t]; both[idx.Length + t + 1] = idx[t + 2]; both[idx.Length + t + 2] = idx[t + 1]; }
                    arr[(int)Mesh.ArrayType.Index] = both;
                    arr[(int)Mesh.ArrayType.Tangent] = default;   // tangents of the reversed copy would be wrong; no normal maps on foliage cards
                }
                bent.AddSurfaceFromArrays(am.SurfaceGetPrimitiveType(s), arr);
                bent.SurfaceSetMaterial(s, am.SurfaceGetMaterial(s));
            }
            bent.SetMeta("foliage_bent", true);
            _foliageMeshCache[key] = bent;
        }
        mi.Mesh = bent;
        for (int s = 0; s < n; s++)
        {
            var m = mats[s];
            if (m is StandardMaterial3D sm && (mask & (1 << s)) != 0 && !_foliageBackMats.TryGetValue(sm, out var bm))
            {
                bm = (StandardMaterial3D)sm.Duplicate();
                bm.CullMode = BaseMaterial3D.CullModeEnum.Back; bm.NormalEnabled = false;
                _foliageBackMats[sm] = bm;
            }
            mi.SetSurfaceOverrideMaterial(s, (mask & (1 << s)) != 0 && m is StandardMaterial3D sm2 ? _foliageBackMats[sm2] : m);
        }
    }

    // ------------------------------------------------------------------ WaterBody colours
    readonly Dictionary<(SerializedFile, long), ShaderMaterial> _bodyMatByUnity = new();
    readonly Dictionary<ShaderMaterial, ASMMat> _bodyMatSrc = new();   // NativeWater.cs: the game material behind a body's editor water
    int _bodyMatsFromUnity;

    ShaderMaterial BodyWaterMatFor(GameObject go)
    {
        var mats = go?.m_MeshRenderer?.m_Materials;
        if (mats == null || mats.Length == 0 || !mats[0].TryGet(out ASMMat um) || um == null) return null;
        return BodyWaterMatFrom(um);
    }

    // A body's editor water from its game material (Unity renderer material, or a Ferrite .mat bridged as one).
    ShaderMaterial BodyWaterMatFrom(ASMMat um)
    {
        var key = (um.assetsFile, um.m_PathID);
        if (_bodyMatByUnity.TryGetValue(key, out var cached)) return cached;
        ShaderMaterial m = null;
        if (MatColor(um, "_Color", out var c) && MatColor(um, "_WaterColor", out var wc))
        {
            m = (ShaderMaterial)BodyWaterMat().Duplicate();
            m.ResourceName = "body_" + um.m_Name;
            float vis = System.Math.Clamp(MatFloat(um, "_Visibility", 4f), 0.5f, 40f);
            m.SetShaderParameter("shallow_color", new Color((c.R + wc.R) * 0.5f, (c.G + wc.G) * 0.5f, (c.B + wc.B) * 0.5f, System.Math.Clamp(c.A, 0.5f, 0.9f)));
            m.SetShaderParameter("deep_color", new Color(c.R * 0.45f, c.G * 0.5f, c.B * 0.45f, 0.93f));
            m.SetShaderParameter("depth_fade", System.Math.Clamp(vis * 1.5f, 2f, 30f));
            // what shows through takes the water's hue (murky olive) instead of the ocean's blue absorption; the raw
            // _Extinction ratios (R 0.5 / G 4 / B 6) turned sand under the lake purple-brown
            float mx = Mathf.Max(wc.R, Mathf.Max(wc.G, wc.B));
            if (mx > 0.01f)
            {
                var h = new Vector3(wc.R / mx, wc.G / mx, wc.B / mx);
                m.SetShaderParameter("absorb_shallow", Vector3.One.Lerp(h, 0.3f));
                m.SetShaderParameter("absorb_deep", h * Mathf.Clamp(2.4f / vis, 0.3f, 0.8f));
            }
            m.SetShaderParameter("fresnel_gain", 0.18f);
            _bodyMatSrc[m] = um;
            _bodyMatsFromUnity++;
        }
        _bodyMatByUnity[key] = m;
        return m;
    }

    // ------------------------------------------------------------------ NPC loadouts
    readonly Dictionary<string, List<List<string>>> _npcWear = new(System.StringComparer.OrdinalIgnoreCase);

    static System.Collections.IDictionary AsDict(object o) => o as System.Collections.IDictionary;
    static PPtr<T> PPtrOf<T>(object field, SerializedFile sf) where T : AssetStudio.Object
        => AsDict(field) is { } d && d.Contains("m_PathID") && System.Convert.ToInt64(d["m_PathID"]) != 0 ? new PPtr<T>(System.Convert.ToInt32(d["m_FileID"]), System.Convert.ToInt64(d["m_PathID"]), sf) : null;

    // Wearable prefab paths of every loadout of an NPC prefab (empty when it has none / they don't resolve).
    List<List<string>> NpcLoadouts(string path)
    {
        if (_npcWear.TryGetValue(path, out var res)) return res;
        res = new List<List<string>>();
        _npcWear[path] = res;
        var go = ResolveDataGo(path);
        if (go == null || bundles.GuidToPath == null) return res;
        go.EnsureLinks();
        try
        {
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb) continue;
                var d = mb.ToType();
                if (d == null || !d.Contains("loadouts") || d["loadouts"] is not System.Collections.IList los) continue;
                foreach (var e in los)
                {
                    if (PPtrOf<MonoBehaviour>(e, mb.assetsFile) is not { } lp || !lp.TryGet(out var lo)) continue;
                    var ld = lo.ToType();
                    var wear = new List<string>();
                    if (ld != null && ld.Contains("wear") && ld["wear"] is System.Collections.IList wl)
                        foreach (var it in wl)
                        {
                            if (AsDict(it) is not { } itd || PPtrOf<MonoBehaviour>(itd["itemDef"], lo.assetsFile) is not { } ip || !ip.TryGet(out var idf) || !idf.m_GameObject.TryGet(out var ig)) continue;
                            ig.EnsureLinks();
                            foreach (var c2 in ig.m_Components)
                                if (c2.TryGet(out var cc) && cc is MonoBehaviour m2 && m2.m_Script.TryGet(out var ms2) && ms2.m_ClassName == "ItemModWearable"
                                    && AsDict(AsDict(m2.ToType())?["entityPrefab"])?["guid"] is string g && bundles.GuidToPath.TryGetValue(g, out var wp))
                                    wear.Add(wp);
                        }
                    if (wear.Count > 0) res.Add(wear);
                }
                if (res.Count > 0) break;
            }
        }
        catch (System.Exception ex) { GD.Print($"[npc] loadouts of {path}: {ex.Message}"); }
        return res;
    }

    int _npcModels;
    // Hook (MonumentSpawns.BuildSpawnLayout): an NPC spawn shows its clothes; the loadout is picked by the spawn position.
    bool AddNpcModel(Node3D node, string path)
    {
        var los = NpcLoadouts(path);
        if (los.Count == 0) return false;
        var p = node.Position;
        var wear = los[(int)((uint)(Mathf.RoundToInt(p.X * 7f) * 73856093 ^ Mathf.RoundToInt(p.Z * 7f) * 19349663) % (uint)los.Count)];
        var holder = new Node3D { Name = "NpcModel" };
        node.AddChild(holder);
        foreach (var wp in wear)
        {
            var wgo = ResolveDataGo(wp);
            if (wgo == null) continue;
            int budget = MaxPrefabGameObjects;
            Recurse(wgo, holder, true, ref budget, new HashSet<long>());
        }
        if (CountMeshes(holder) == 0) { node.RemoveChild(holder); holder.QueueFree(); return false; }
        _npcModels++;
        return true;
    }



    // ------------------------------------------------------------------ verifier (called from DebugVisuals, before its undo)
    void Visuals2Checks(List<string> fails, List<string> info)
    {
        Inst Place(string p, float x, float z) { DebugFxPlace(p, x, z, 1f, false); return instances[^1]; }
        IEnumerable<StandardMaterial3D> Mats(Node n) => n.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Where(mi => mi.Mesh != null)
            .SelectMany(mi => Enumerable.Range(0, mi.Mesh.GetSurfaceCount()).Select(s => mi.GetSurfaceOverrideMaterial(s) ?? mi.Mesh.SurfaceGetMaterial(s))).OfType<StandardMaterial3D>();

        // spicebush (+ resources' bluish bushes / mushrooms): foliage is cut-out, rough, not glass, normals bent
        foreach (var bp in new[] { "assets/bundled/prefabs/autospawn/resource/v3_bushes_temp/bush_spicebush_a.prefab", "assets/bundled/prefabs/autospawn/resource/v3_bushes_temp/bush_willow_a.prefab", "assets/bundled/prefabs/autospawn/collectable/mushrooms/mushroom-cluster-5.prefab" })
        {
            var b = Place(bp, 300f, -300f + info.Count);
            var ms = Mats(b.Node).ToList();
            var leaves = ms.Where(m => m.HasMeta("foliage")).ToList();
            int glass = ms.Count(m => m.HasMeta("glass")), see = ms.Count(m => m.Transparency == BaseMaterial3D.TransparencyEnum.Alpha), shiny = leaves.Count(m => m.Roughness < 0.6f || m.MetallicSpecular > 0.3f);
            int bent = b.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Count(mi => mi.Mesh?.HasMeta("foliage_bent") == true);
            string nm = System.IO.Path.GetFileNameWithoutExtension(bp);
            if (ms.Count == 0 || glass > 0 || see > 0 || shiny > 0 || (nm.StartsWith("bush") && (leaves.Count == 0 || bent == 0))) fails.Add($"{nm} mats={ms.Count} foliage={leaves.Count} glass={glass} alpha={see} shiny={shiny} bent={bent}");
            info.Add($"{nm}:mats={ms.Count},foliage={leaves.Count},bent={bent}");
        }

        // oasis: the lake WaterBody uses its own Lake material colours (olive, not the ocean teal)
        var oasis = instances.LastOrDefault(i => InstAlive(i) && (InstPath(i) ?? "").Contains("ue_oasis"));
        var lake = oasis?.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().FirstOrDefault(mi => mi.HasMeta("water_body"));
        var lm = lake?.MaterialOverride as ShaderMaterial;
        var sc = lm != null ? (Color)lm.GetShaderParameter("shallow_color") : default;
        if (lm == null || !lm.ResourceName.StartsWith("body_") || sc.B >= sc.G || sc.B >= sc.R) fails.Add($"oasis lake material={lm?.ResourceName} shallow={sc}");
        info.Add($"oasisLake={lm?.ResourceName}");

        // spawn layouts: NPCs wear their loadout (scientists at the desert base, divers at the underwater lab)
        foreach (var (mp, x, z) in new[] { ("assets/bundled/prefabs/autospawn/monument/military_bases/desert_military_base_b.prefab", 250f, -250f), ("assets/bundled/prefabs/autospawn/monument/underwater_lab/underwater_lab_a.prefab", -250f, -250f) })
        {
            if (!HasSpawnLayout(mp)) { fails.Add("no spawn layout " + mp); continue; }
            var ins = Place(mp, x, z);
            int k = Enumerable.Range(1, SpawnLayoutCount).FirstOrDefault(l => PlanSpawnLayout(mp, l).Any(e => e.path.Contains("/rust.ai/agents/")));
            if (k == 0) { fails.Add("no layout with NPCs for " + mp); continue; }
            _spawnLayoutOf[ins] = k; BuildSpawnLayout(ins, k);
            var r = DebugNpcModels(System.IO.Path.GetFileNameWithoutExtension(mp));
            var mm = System.Text.RegularExpressions.Regex.Match(r, @"models=(\d+) labels=(\d+)");
            if (!mm.Success || int.Parse(mm.Groups[1].Value) == 0 || int.Parse(mm.Groups[2].Value) > 0) fails.Add($"{System.IO.Path.GetFileNameWithoutExtension(mp)} layout {k}: {r}");
            info.Add($"{System.IO.Path.GetFileNameWithoutExtension(mp)}:layout{k}:{r.Split(" at ")[0]}");
        }
        foreach (var npc in new[] { "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_roamtethered.prefab", "assets/rust.ai/agents/npcplayer/humannpc/underwaterdweller/npc_underwaterdweller.prefab" })
        {
            var lo = NpcLoadouts(npc);
            if (lo.Count == 0) fails.Add("no loadouts " + npc);
            info.Add($"{System.IO.Path.GetFileNameWithoutExtension(npc)}:{lo.Count}x[{string.Join(",", lo.FirstOrDefault()?.Select(System.IO.Path.GetFileNameWithoutExtension) ?? Enumerable.Empty<string>())}]");
        }
    }

    // Test helper: NPC spawns of the last instance whose path contains `filter` (models vs label fallbacks, positions).
    public string DebugNpcModels(string filter)
    {
        var ins = instances.LastOrDefault(i => InstAlive(i) && (InstPath(i) ?? "").Contains(filter, System.StringComparison.OrdinalIgnoreCase));
        var h = ins?.Node.GetNodeOrNull<Node3D>("SpawnLayout");
        if (h == null) return "no layout";
        int models = 0, labels = 0; var pos = new List<string>();
        foreach (var c in h.GetChildren().OfType<Node3D>())
        {
            if (!((string)c.GetMeta("spawn_path", "")).Contains("/rust.ai/agents/")) continue;
            if (c.GetNodeOrNull("NpcModel") != null) { models++; if (pos.Count < 3) pos.Add($"{c.GlobalPosition.X:0.#},{c.GlobalPosition.Y:0.#},{c.GlobalPosition.Z:0.#}"); }
            else labels++;
        }
        return $"npc models={models} labels={labels} at {string.Join(" ", pos)}";
    }

}
