using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;
using Vector3 = Godot.Vector3;
using Material = Godot.Material;
using Color = Godot.Color;

namespace RustBuild;

// Outfit.cs on Ferrite content: the same player model (skin set body parts, hair, skin materials, worn items) read from the
// cooked packs instead of Unity bundles. The cooked prefabs keep Unity's layout (bone transforms under the part root,
// SkinnedMeshRenderer.m_Bones as local refs, Wearable / PlayerModelSkin / ItemDefinition fields by name); render meshes carry
// BlendIndices / BlendWeight streams and one bind matrix per bone. Object FileIds stand in for Unity PathIDs
// (OfWear.Lod0 / Hidden). Item skins (material swaps) and the humanoid animation are Unity-only for now: avatars stand in
// their bind pose.
public partial class Main
{
    unsafe PinnedBlob OfFPin(string path)
    {
        if (!FerriteReady || string.IsNullOrEmpty(path) || !_ferrite.TryFindPath(path, out var p, out int e)) return null;
        var b = _ferrite.ReadBlob(p, e);
        return b == null ? null : _ferrite.Pin(b);
    }

    // The item's icon (ItemDefinition.iconSprite): Ferrite installs have no Bundles\items folder with PNGs.
    Dictionary<string, string> _ofFItemPaths; object _ofFItemPathsPool;
    unsafe Image OfIconImageF(string shortname)
    {
        if (pool == null) return null;
        if (_ofFItemPaths == null || _ofFItemPathsPool != pool)
        {
            _ofFItemPaths = new(StringComparer.OrdinalIgnoreCase); _ofFItemPathsPool = pool;
            const string ext = ".item.prefab";
            foreach (var p in pool.Paths)
                if (p.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { int i = p.LastIndexOf('/') + 1; _ofFItemPaths.TryAdd(p.Substring(i, p.Length - i - ext.Length), p); }
        }
        if (!_ofFItemPaths.TryGetValue(shortname, out var path))   // the file is named otherwise: the catalog knows the short name
        {
            ItemCatalog();
            if (_itemByShort == null || !_itemByShort.TryGetValue(shortname, out var def)) return null;
            path = def.Path;
        }
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
        int root = OfFRootGo(ca);
        if (root < 0) return null;
        var si = FerriteSiView(); bool siOk = _ferriteSi != null && si.IsValid;
        foreach (int co in ca.ComponentsOf(root))
        {
            if (FerriteClassAt(ca, co, si, siOk) != "ItemDefinition") continue;
            var g = OfFGuid(ca.FieldsOf(co), "iconSprite"u8);
            if (g.IsEmpty) return null;
            var img = FerriteSmallImage(g, 64);
            img?.FlipY();   // bottom-up rows
            if (img != null && (img.GetWidth() != 40 || img.GetHeight() != 40)) img.Resize(40, 40, Image.Interpolation.Bilinear);
            return img;
        }
        return null;
    }

    // The MonoBehaviour of a ScriptableObject .asset (first one; the only object in practice).
    static int OfFMain(CookedAsset ca)
    {
        for (int o = 0; o < ca.ObjectCount; o++) if (ca.Object(o).ClassId == ClMonoBehaviour) return o;
        return 0;
    }

    // A sprite field of a ScriptableObject .asset, upright, size x size.
    unsafe Image FerriteAssetSprite(string path, ReadOnlySpan<byte> key, int size)
    {
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
        var g = OfFGuid(ca.FieldsOf(OfFMain(ca)), key);
        if (g.IsEmpty) return null;
        var img = FerriteSmallImage(g, size);
        img?.FlipY();   // bottom-up rows
        if (img != null && (img.GetWidth() != size || img.GetHeight() != size)) img.Resize(size, size, Image.Interpolation.Bilinear);
        return img;
    }

    static int OfFRootGo(CookedAsset ca)
    {
        foreach (int r in ca.Roots) if ((ca.Object(r).Flags & CookedObjectFlags.GameObject) != 0) return r;
        return -1;
    }

    unsafe string OfFRef(CookedAsset ca, CookedBlock f, ReadOnlySpan<byte> key) => f.TryGet(key, out var v) ? FerriteRefPathValue(ca, v) : null;

    static AssetGuid OfFGuid(CookedBlock f, ReadOnlySpan<byte> key) => f.TryGet(key, out var v) && FerriteTryRef(v, out var g, out _) ? g : default;

    static long OfFLocal(CookedValueRef v) => (v.Kind == CookedValueKind.Ref || v.Kind == CookedValueKind.LocalRef) && v.TryGetReference(out long fid, out _, out _) ? fid : 0;

    // A list field of refs -> asset paths (cached: the collections repeat their subsets as weights)
    readonly Dictionary<string, List<string>> _ofFRefLists = new(StringComparer.OrdinalIgnoreCase);
    unsafe List<string> OfFRefList(string path, string key)
    {
        string ck = path + "|" + key;
        if (_ofFRefLists.TryGetValue(ck, out var c)) return c;
        var res = new List<string>();
        _ofFRefLists[ck] = res;
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return res;
        var f = ca.FieldsOf(OfFMain(ca));
        if (f.TryGet(System.Text.Encoding.UTF8.GetBytes(key), out var lv) && lv.TryGetBlock(out var list))
            for (int i = 0; i < list.Count; i++) if (FerriteRefPathValue(ca, list[i]) is string p) res.Add(p);
        return res;
    }

    // ---------------------------------------------------------------- skin sets
    void OfCollectionF(bool female, List<List<OfSkinSet>> res)
    {
        string path = female ? "assets/content/player/clothing/skin/player.skinset.female.asset" : "assets/content/player/clothing/skin/player.skinset.male.asset";
        foreach (var subPath in OfFRefList(path, "Skins"))
        {
            var sub = new List<OfSkinSet>();
            foreach (var setPath in OfFRefList(subPath, "SubSkins")) if (OfReadSkinSetF(setPath, female) is { } s) sub.Add(s);
            if (sub.Count > 0) res.Add(sub);
        }
        if (res.Count == 0) GD.PrintErr("[outfit] ferrite: no skin set collection at " + path);
    }

    unsafe OfSkinSet OfReadSkinSetF(string path, bool female)
    {
        var key = (path, 0L);
        if (_ofSets.TryGetValue(key, out var c)) return c;
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
        var f = ca.FieldsOf(OfFMain(ca));
        string name = FerriteText(ca, f, "m_Name"u8) ?? System.IO.Path.GetFileNameWithoutExtension(path);
        var s = new OfSkinSet
        {
            Name = name, Label = (FerriteText(ca, f, "Label"u8) ?? name).Replace('_', ' '), Female = female, Head = OfFRef(ca, f, "Head"u8),
            Torso = OfFRef(ca, f, "CensoredTorso"u8) ?? OfFRef(ca, f, "Torso"u8), Legs = OfFRef(ca, f, "CensoredLegs"u8) ?? OfFRef(ca, f, "Legs"u8),
            Feet = OfFRef(ca, f, "Feet"u8), Hands = OfFRef(ca, f, "Hands"u8),
            HeadMatF = OfFGuid(f, "HeadMaterial"u8), BodyMatF = OfFGuid(f, "BodyMaterial"u8), EyeMatF = OfFGuid(f, "EyeMaterial"u8),
        };
        if (OfFRef(ca, f, "HairCollection"u8) is string hc) OfReadHairF(hc, s);
        _ofSets[key] = s;
        return s;
    }

    unsafe void OfReadHairF(string path, OfSkinSet s)
    {
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return;
        var f = ca.FieldsOf(OfFMain(ca));
        for (int k = 0; k < 3; k++)
        {
            ReadOnlySpan<byte> lk = k == 0 ? "Head"u8 : k == 1 ? "Eyebrow"u8 : "Facial"u8;
            if (!f.TryGet(lk, out var lv) || !lv.TryGetBlock(out var list)) continue;
            for (int i = 0; i < list.Count; i++)
            {
                if (!list[i].TryGetBlock(out var eb)) continue;
                var h = new OfHair { Prefab = OfFRef(ca, eb, "HairPrefab"u8) };
                if (OfFRef(ca, eb, "HairDyeCollection"u8) is string dp) h.Dyes.AddRange(OfDyesF(dp));
                s.Hair[k].Add(h);
            }
        }
    }

    readonly Dictionary<string, List<Color>> _ofFDyes = new(StringComparer.OrdinalIgnoreCase);
    unsafe List<Color> OfDyesF(string path)
    {
        if (_ofFDyes.TryGetValue(path, out var c)) return c;
        var res = new List<Color>();
        _ofFDyes[path] = res;
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return res;
        var f = ca.FieldsOf(OfFMain(ca));
        if (f.TryGet("Variations"u8, out var lv) && lv.TryGetBlock(out var list))
            for (int i = 0; i < list.Count; i++)
                if (list[i].TryGetBlock(out var vb) && OfFGuid(vb, "sourceMaterial"u8) is var g && !g.IsEmpty && OfMatColor(GetFerriteMatRaw(g), "_Color") is Color col)
                    res.Add(col);
        return res;
    }

    // ---------------------------------------------------------------- wearables catalog
    unsafe Dictionary<int, OfItem> OfCatalogF()
    {
        if (_ofItemsTried || pool == null || pool.Count == 0) return null;
        _ofItemsTried = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = new Dictionary<int, OfItem>(); var held = new Dictionary<int, string>();
        var si = FerriteSiView(); bool siOk = _ferriteSi != null && si.IsValid;
        foreach (var p in pool.Paths.Where(p => p.EndsWith(".item.prefab", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var pin = OfFPin(p);
                if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) continue;
                int root = OfFRootGo(ca);
                if (root < 0) continue;
                int def = -1, wear = -1, ent = -1;
                foreach (int co in ca.ComponentsOf(root))
                    switch (FerriteClassAt(ca, co, si, siOk))
                    {
                        case "ItemDefinition": def = co; break;
                        case "ItemModWearable": wear = co; break;
                        case "ItemModEntity": ent = co; break;
                    }
                if (def < 0) continue;
                var d = ca.FieldsOf(def);
                if (!FerriteFieldInt(d, "itemid"u8, out int id)) continue;
                if (ent >= 0 && OfFRef(ca, ca.FieldsOf(ent), "entityPrefab"u8) is string hp) held.TryAdd(id, hp);
                if (wear < 0) continue;
                var wf = ca.FieldsOf(wear);
                if (OfFRef(ca, wf, "entityPrefab"u8) is not string ep) continue;
                var it = new OfItem { Id = id, Short = FerriteText(ca, d, "shortname"u8) ?? "", Prefab = ep, PrefabF = OfFRef(ca, wf, "entityPrefabFemale"u8) };
                if (FerriteItemSkins().TryGetValue(it.Short, out var fsk))   // FerriteSkins.cs: approved skins (ItemSkin assets)
                    foreach (var o in fsk)
                        if (o is System.Collections.IDictionary sd && sd["name"] is string an)
                            it.Skins.Add(((ulong)Convert.ToInt64(sd["id"]), System.IO.Path.GetFileNameWithoutExtension(an).Replace(".itemskin", ""), an));
                it.Name = d.TryGet("displayName"u8, out var dn) && dn.TryGetBlock(out var db) && FerriteText(ca, db, "english"u8) is string en && en.Length > 0 ? en : it.Short;
                items.TryAdd(id, it);
            }
            catch (Exception ex) { GD.PrintErr($"[outfit] {p}: {ex.Message}"); }
        }
        foreach (var it in items.Values) { OfWearOf(it); it.Slot = OfSlotOf(it.W); }
        _ofItems = items; _ofHeld = held;
        _ofWhy = $"{items.Count} wearables, {held.Count} held items in {sw.ElapsedMilliseconds} ms (ferrite)";
        GD.Print("[outfit] " + _ofWhy);
        return items;
    }

    unsafe OfWear OfFWearOf(string path)
    {
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
        int root = OfFRootGo(ca);
        if (root < 0) return null;
        var si = FerriteSiView(); bool siOk = _ferriteSi != null && si.IsValid;
        return OfReadWearF(ca, root, si, siOk);
    }

    unsafe OfWear OfReadWearF(CookedAsset ca, int go, ScriptIndexView si, bool siOk)
    {
        foreach (int co in ca.ComponentsOf(go))
        {
            if (FerriteClassAt(ca, co, si, siOk) != "Wearable") continue;
            var d = ca.FieldsOf(co);
            var w = new OfWear();
            FerriteFieldInt(d, "removeSkin"u8, out w.RemoveSkin); FerriteFieldInt(d, "removeHair"u8, out w.RemoveHair);
            FerriteFieldInt(d, "occupationOver"u8, out w.Over); FerriteFieldInt(d, "occupationUnder"u8, out w.Under);
            w.Backpack = FerriteFieldBool(ca, d, "IsBackpack"u8, false);
            w.Follow = FerriteText(ca, d, "followBone"u8) ?? "";
            if (d.TryGet("RenderersLod0"u8, out var l0) && l0.TryGetBlock(out var lb))
                for (int i = 0; i < lb.Count; i++) { long fid = OfFLocal(lb[i]); if (fid != 0) w.Lod0.Add(fid); }
            // random parts: the game turns on one part per group; the first one here
            if (d.TryGet("randomParts"u8, out var rp) && rp.TryGetBlock(out var rb))
                for (int g = 0; g < rb.Count; g++)
                    if (rb[g].TryGetBlock(out var gb) && gb.TryGet("groups"u8, out var gl) && gl.TryGetBlock(out var groups))
                        for (int j = 0; j < groups.Count; j++)
                            if (groups[j].TryGetBlock(out var grp) && grp.TryGet("parts"u8, out var pl) && pl.TryGetBlock(out var parts))
                                for (int i = 1; i < parts.Count; i++) { long fid = OfFLocal(parts[i]); if (fid != 0) w.Hidden.Add(fid); }
            return w;
        }
        return new OfWear();
    }

    // ---------------------------------------------------------------- part templates
    sealed class OfFWalk
    {
        public OfPart Part; public readonly Dictionary<long, string> PathOf = new();
        public readonly List<(int go, int smr, string path)> Smrs = new();
        public readonly List<(int go, int mf, int mr, string path)> Statics = new();
    }

    unsafe OfPart OfBuildPartF(string path)
    {
        using var pin = OfFPin(path);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
        int root = OfFRootGo(ca);
        if (root < 0) return null;
        var si = FerriteSiView(); bool siOk = _ferriteSi != null && si.IsValid;
        var part = new OfPart { Path = path, W = OfReadWearF(ca, root, si, siOk) ?? new OfWear() };
        var st = new OfFWalk { Part = part };
        OfFWalkGo(ca, root, null, true, st);
        OfAddAvatarBones(part);
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in part.Bones) if (!byName.ContainsKey(b.Name)) byName[b.Name] = b.Path;

        foreach (var (go, smrObj, mePath) in st.Smrs)
        {
            string goName = mePath[(mePath.LastIndexOf('/') + 1)..];
            int skinType = -1; bool hasSkin = false;
            foreach (int co in ca.ComponentsOf(go))
                if (FerriteClassAt(ca, co, si, siOk) == "PlayerModelSkin") { hasSkin = true; if (FerriteFieldInt(ca.FieldsOf(co), "MaterialType"u8, out int mt)) skinType = mt; }
            bool skinPart = hasSkin && !IsLowerLOD(goName);
            var rf = ca.FieldsOf(smrObj);
            long smrFid = ca.Object(smrObj).FileId;
            if (!FerriteFieldBool(ca, rf, "m_Enabled"u8, true) || (part.W.Lod0.Count > 0 ? !part.W.Lod0.Contains(smrFid) && !skinPart : IsLowerLOD(goName))) continue;
            if (!rf.TryGet("m_Mesh"u8, out var mv) || !FerriteTryRef(mv, out var mg, out long mfid)) continue;
            var am = OfFSkinnedMesh(mg, mfid, out var binds);
            if (am == null || am.GetSurfaceCount() == 0) continue;
            int nb = rf.TryGet("m_Bones"u8, out var bl) && bl.TryGetBlock(out var blk) ? blk.Count : 0;
            int slots = Math.Max(nb, binds.Length);
            if (slots == 0) continue;
            var m = new OfMesh { Mesh = am, BonePaths = new string[slots], BoneNames = new string[slots], Binds = new Transform3D[slots], Shadow = goName.IndexOf("noshadow", StringComparison.OrdinalIgnoreCase) < 0 };
            if (nb > 0 && rf.TryGet("m_Bones"u8, out bl) && bl.TryGetBlock(out blk))
                for (int b = 0; b < nb; b++)
                    if (st.PathOf.TryGetValue(OfFLocal(blk[b]), out var bp)) { m.BonePaths[b] = bp; m.BoneNames[b] = bp[(bp.LastIndexOf('/') + 1)..]; }
            for (int b = 0; b < slots; b++) m.Binds[b] = b < binds.Length ? binds[b] : Transform3D.Identity;
            OfMatsF(m, am, ca, smrObj);
            m.SkinType = skinType;
            part.Meshes.Add(m);
        }
        foreach (var (go, mfObj, mrObj, mePath) in st.Statics)
        {
            string goName = mePath[(mePath.LastIndexOf('/') + 1)..];
            var rf = ca.FieldsOf(mrObj);
            if (!FerriteFieldBool(ca, rf, "m_Enabled"u8, true) || IsLowerLOD(goName)) continue;
            if (!ca.FieldsOf(mfObj).TryGet("m_Mesh"u8, out var mv) || !FerriteTryRef(mv, out var mg, out long mfid)) continue;
            var am = GetFerriteMesh(mg, mfid);
            if (am == null || am.GetSurfaceCount() == 0) continue;
            bool shadow = !FerriteFieldInt(rf, "m_CastShadows"u8, out int cs) || cs != 0;
            var m = new OfMesh { Mesh = am, Static = true, Bone = mePath, Shadow = shadow };
            OfMatsF(m, am, ca, mrObj);
            part.Meshes.Add(m);
        }
        _ofPartBuilds++;
        return part;
    }

    void OfFWalkGo(CookedAsset ca, int go, string parent, bool root, OfFWalk st)
    {
        var f = ca.FieldsOf(go);
        int tObj = -1, smr = -1, mf = -1, mr = -1;
        foreach (int co in ca.ComponentsOf(go))
        {
            var ob = ca.Object(co);
            if ((ob.Flags & CookedObjectFlags.Transform) != 0 && ob.ClassId is ClTransform or ClRectTransform) { if (tObj < 0) tObj = co; }
            else if (ob.ClassId == ClSkinnedMeshRenderer && smr < 0) smr = co;
            else if (ob.ClassId == ClMeshFilter && mf < 0) mf = co;
            else if (ob.ClassId == ClMeshRenderer && mr < 0) mr = co;
        }
        string me = null;
        if (!root)
        {
            if (!FerriteFieldBool(ca, f, "m_IsActive"u8, true) || st.Part.W.Hidden.Contains(ca.Object(go).FileId)) return;
            string nm = FerriteText(ca, f, "m_Name"u8) ?? "";
            me = parent == null ? nm : parent + "/" + nm;
            st.Part.Bones.Add(new OfBone { Path = me, Parent = parent, Name = nm, Rest = FerriteLocalTransform(ca, go) });
            if (tObj >= 0) st.PathOf[ca.Object(tObj).FileId] = me;
            if (smr >= 0) st.Smrs.Add((go, smr, me));
            else if (mf >= 0 && mr >= 0) st.Statics.Add((go, mf, mr, me));
        }
        foreach (int k in ca.ChildrenOf(go)) OfFWalkGo(ca, k, me, false, st);
    }

    unsafe void OfMatsF(OfMesh m, ArrayMesh am, CookedAsset ca, int rendererObj)
    {
        var mi = new MeshInstance3D { Mesh = am };
        ApplyFerriteMaterials(mi, ca, rendererObj);
        int sc = am.GetSurfaceCount();
        m.Mats = new Material[sc]; m.UMats = new ASMMat[sc];
        var rf = ca.FieldsOf(rendererObj);
        bool haveList = rf.TryGet("m_Materials"u8, out var lv) && lv.TryGetBlock(out var list) && list.Count > 0;
        for (int s = 0; s < sc; s++)
        {
            m.Mats[s] = mi.GetSurfaceOverrideMaterial(s) ?? mi.MaterialOverride ?? debugMat;
            if (m.Mats[s] == NoDrawMat) continue;
            if (haveList && rf.TryGet("m_Materials"u8, out lv) && lv.TryGetBlock(out list) && FerriteTryRef(list[Math.Min(s, list.Count - 1)], out var g, out _))
                m.UMats[s] = GetFerriteMatRaw(g);
            m.Mats[s] = OfClothMat(m.Mats[s], m.UMats[s]);
        }
        mi.Free();
    }

    // Skinned render mesh: the decoded client geometry plus its bone streams, one surface per submesh (its own vertices,
    // as SkinnedArrayMesh does), and the bind matrices (3 rows each, Unity space) mirrored like the Unity bind poses.
    unsafe ArrayMesh OfFSkinnedMesh(AssetGuid guid, long fileId, out Transform3D[] binds)
    {
        binds = Array.Empty<Transform3D>();
        if (!_ferrite.TryFindById(RenderMeshFormat.Id(new AssetId(guid, fileId)), out var rp, out int re)) return null;
        byte[] rb = _ferrite.ReadBlob(rp, re);
        if (rb == null) return null;
        using var pin = _ferrite.Pin(rb);
        var raw = DecodeFerriteRenderMeshRaw(pin);
        if (raw == null || !CookedRenderMesh.TryOpen(pin.Pointer, pin.Length, out CookedRenderMesh m)) return null;
        int n = raw.Pos.Length;
        var bones = new int[n * 4]; var weights = new float[n * 4];
        var bf = new float[n * 4]; var wf = new float[n * 4];
        bool hasIdx = m.TryGetStream(MeshAttribute.BlendIndices, out var bis) && ReadRenderStream(m, in bis, bf, Math.Min(4, (int)bis.Dimension)) ;
        bool hasW = m.TryGetStream(MeshAttribute.BlendWeight, out var bws) && ReadRenderStream(m, in bws, wf, Math.Min(4, (int)bws.Dimension));
        if (!hasIdx) return null;
        int di = Math.Min(4, (int)bis.Dimension), dw = hasW ? Math.Min(4, (int)bws.Dimension) : 0;
        for (int i = 0; i < n; i++)
        {
            float sum = 0f;
            for (int k = 0; k < dw; k++) sum += wf[i * dw + k];
            bool rigid = sum <= 0f;
            for (int k = 0; k < 4; k++)
            {
                bones[i * 4 + k] = k < di ? Math.Max(0, (int)bf[i * di + k]) : 0;
                weights[i * 4 + k] = rigid ? (k == 0 ? 1f : 0f) : k < dw ? wf[i * dw + k] / sum : 0f;
            }
        }
        var rbones = m.Bones;
        binds = new Transform3D[rbones.Length];
        for (int b = 0; b < rbones.Length; b++)
        {
            var r0 = rbones[b].BindRow0; var r1 = rbones[b].BindRow1; var r2 = rbones[b].BindRow2;
            binds[b] = ZFlip(new Transform3D(new Basis(new Vector3(r0.X, r1.X, r2.X), new Vector3(r0.Y, r1.Y, r2.Y), new Vector3(r0.Z, r1.Z, r2.Z)), new Vector3(r0.W, r1.W, r2.W)));
        }
        var am = new ArrayMesh { ResourceName = raw.Name + "_skinned" };
        foreach (var src in raw.Subs)
        {
            var idx = (int[])src.Clone();
            var remap = new int[n]; Array.Fill(remap, -1); int c = 0;
            foreach (int v in idx) if (remap[v] < 0) remap[v] = c++;
            var v2 = new Vector3[c]; var n2 = new Vector3[c]; var u2 = new Vector2[c]; var u21 = raw.Uv2 != null ? new Vector2[c] : null;
            var t2 = raw.Tan != null ? new float[c * 4] : null; var b2 = new int[c * 4]; var w2 = new float[c * 4];
            for (int i = 0; i < n; i++)
            {
                int r = remap[i]; if (r < 0) continue;
                v2[r] = raw.Pos[i]; n2[r] = raw.Nrm[i]; u2[r] = raw.Uv[i];
                if (u21 != null) u21[r] = raw.Uv2[i];
                if (t2 != null) Array.Copy(raw.Tan, i * 4, t2, r * 4, 4);
                Array.Copy(bones, i * 4, b2, r * 4, 4); Array.Copy(weights, i * 4, w2, r * 4, 4);
            }
            for (int i = 0; i < idx.Length; i++) idx[i] = remap[idx[i]];
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = v2;
            arrays[(int)Mesh.ArrayType.Normal] = n2;
            if (t2 != null) arrays[(int)Mesh.ArrayType.Tangent] = t2;
            arrays[(int)Mesh.ArrayType.TexUV] = u2;
            if (u21 != null) arrays[(int)Mesh.ArrayType.TexUV2] = u21;
            arrays[(int)Mesh.ArrayType.Bones] = b2;
            arrays[(int)Mesh.ArrayType.Weights] = w2;
            arrays[(int)Mesh.ArrayType.Index] = idx;
            am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        }
        am.SetMeta("tattoo_uv2", raw.Uv2 != null);
        return am;
    }

    // Skin material of a part mesh (PlayerModelSkin.MaterialType: 0 head, 1 eyes, else body).
    Material OfSkinMat(OfSkinSet s, int type)
    {
        var fg = type == 0 ? s.HeadMatF : type == 1 ? s.EyeMatF : s.BodyMatF;
        if (!fg.IsEmpty) return FerriteReady ? GetFerriteMaterial(fg) : null;
        var sp = type == 0 ? s.HeadMat : type == 1 ? s.EyeMat : s.BodyMat;
        return sp != null ? GetMaterial(sp) : null;
    }
}
