using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Building blocks (foundations, walls, roofs…). A block ENTITY prefab (assets/prefabs/building core/…) only carries a
// grey layer-21 placeholder; the visible model is the per-grade skin prefab its ConstructionGrade components reference
// (skinObject), plus ConditionalModel children of that skin (trims, roof caps) whose ModelConditionTests pass.
// Maps store blocks in a PLAIN-named "buildingblocks" blob (XmlSerializer SerializedBlockList, grade per entry); for
// vanilla servers compatible editors also write the skin + active conditionals into world.prefabs under the marker category
// "¿¿¡¡" — those copies are skipped on load (the block draws them) and regenerated on save.
public partial class Main
{
    const string BlockGenCat = "¿¿¡¡";
    const string BlocksBlobName = "buildingblocks";
    static readonly string[] GradeNames = { "Twigs", "Wood", "Stone", "Metal", "TopTier" };
    static readonly string[] GradeSuffix = { "twig", "wood", "stone", "metal", "toptier" };

    readonly Dictionary<Inst, int> _blockGrade = new();     // grade per block instance (missing = 0 Twigs)
    readonly List<XElement> _blockUnresolved = new();       // blob entries whose prefab did not resolve: re-emitted verbatim
    MapData _blocksBlobUnparsed;                            // blob that failed to parse: kept untouched on save
    readonly List<XElement> _saveBlocks = new();            // BlockData collected by the current SaveTo
    readonly Dictionary<Inst, XElement> _blockSrcXml = new(); // blob entry a loaded block came from: re-emitted verbatim while unmodified
    int _blockBuildGrade;                                   // grade used by the next BuildInstance/PlacePrefab
    bool _blockSkinBuild;                                   // Recurse is building a skin: its layer-21 meshes are NOT volumes

    sealed class BlockInfo { public List<(int type, ulong skin, string path)> Grades = new(); }
    sealed class SkinScan { public HashSet<long> Skip = new(); public HashSet<string> SkipNames = new(); public List<(string path, Transform3D xf)> Conds = new(); }
    readonly Dictionary<string, BlockInfo> _blockInfo = new(System.StringComparer.OrdinalIgnoreCase);   // null = not a block
    readonly Dictionary<(string, int), string> _blockSkinPath = new();
    readonly Dictionary<string, SkinScan> _skinScan = new(System.StringComparer.OrdinalIgnoreCase);

    static bool IsBlockGenerated(PrefabData p) => p?.category == BlockGenCat;
    int BlockGrade(Inst ins) => ins != null && _blockGrade.TryGetValue(ins, out int g) ? g : 0;
    bool IsBlockInst(Inst ins) => ins != null && BlockInfoFor(null, InstPath(ins)) != null;

    // ConstructionGrade list of a block entity (gradeBase → BuildingGrade{type, skin}, skinObject → skin prefab); null if no BuildingBlock MB.
    BlockInfo BlockInfoFor(GameObject go, string path)
    {
        if (path == null) return null;
        if (_blockInfo.TryGetValue(path, out var bi)) return bi;
        // FerriteAssets.cs: the ferrite stand-in carries no components — read the cooked graph by path instead.
        if (FerriteReady && FerriteHasPrefab(path)) { bi = BlockInfoForFerrite(path); _blockInfo[path] = bi; return bi; }
        go ??= ResolveDataGo(path);
        if (go == null) return null;   // not cached: bundles may load later
        go.EnsureLinks();
        bool isBlock = false; var grades = new List<(int, ulong, string)>();
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
            if (ms.m_ClassName is "BuildingBlock" or "BoatBuildingBlock") { isBlock = true; continue; }   // boat blocks: BoatBuildingBlock (layer 27, building boat/)
            if (ms.m_ClassName != "ConstructionGrade") continue;
            System.Collections.Specialized.OrderedDictionary t;
            try { t = mb.ToType(); } catch { continue; }
            int type = -1; ulong skin = 0;
            try
            {
                if (t["gradeBase"] is System.Collections.IDictionary pp && System.Convert.ToInt64(pp["m_PathID"]) is long pid && pid != 0
                    && new PPtr<AssetStudio.Object>(System.Convert.ToInt32(pp["m_FileID"]), pid, mb.assetsFile).TryGet(out var o) && o is MonoBehaviour gb
                    && gb.ToType() is System.Collections.IDictionary gt)
                {
                    if (gt["type"] != null) type = System.Convert.ToInt32(gt["type"]);
                    if (gt["skin"] != null) skin = System.Convert.ToUInt64(gt["skin"]);
                }
            }
            catch { }
            grades.Add((type, skin, RefPath(t["skinObject"])));
        }
        if (isBlock) bi = new BlockInfo { Grades = grades };
        _blockInfo[path] = bi;
        return bi;
    }

    // Skin for a grade: vanilla (skin 0) entry of that type; else the <base>.<grade>.prefab naming convention; else any vanilla skin.
    string BlockSkinPath(BlockInfo bi, string path, int grade)
    {
        if (_blockSkinPath.TryGetValue((path, grade), out var sp)) return sp;
        sp = bi.Grades.FirstOrDefault(g => g.type == grade && g.skin == 0 && g.path != null).path;
        if (sp == null && grade >= 0 && grade < GradeSuffix.Length && path.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase))
        {
            string conv = path[..^7] + "." + GradeSuffix[grade] + ".prefab";
            if (FerriteResolveGo(conv) != null) sp = conv;
        }
        sp ??= bi.Grades.FirstOrDefault(g => g.skin == 0 && g.path != null).path ?? bi.Grades.FirstOrDefault(g => g.path != null).path;
        return _blockSkinPath[(path, grade)] = sp;
    }

    // Isolated-block answers of Rust's ModelConditionTest_* (no neighbours: plain walls/roofs/foundation sides, no corners).
    static bool CondTestPasses(string cls, System.Collections.IDictionary t)
    {
        double F(string f, double d) { try { return t != null && t.Contains(f) && t[f] != null ? System.Convert.ToDouble(t[f]) : d; } catch { return d; } }
        switch (cls.Substring("ModelConditionTest_".Length))
        {
            case "False": case "WallTriangleLeft": case "WallTriangleRight": case "WallCornerLeft": case "WallCornerRight": case "RampLow": case "Inside": return false;
            case "RoofLeft": case "RoofRight": return F("angle", -1) == -1;
            case "Wallpaper": return F("wantsWallpaper", 0) == 0;
            case "Variant": return F("VariantIndex", 0) == 0;
            default: return true;   // True, Wall, RoofTop/Bottom/Triangle, FoundationSide/Corner*, RampHigh, SpiralStairs, Outside, unknown
        }
    }

    // Walk a skin once: wallpaper children to skip, and active ConditionalModel prefabs with their transform relative to the skin root.
    SkinScan ScanSkin(GameObject sgo, string skinPath)
    {
        if (_skinScan.TryGetValue(skinPath, out var s)) return s;
        s = new SkinScan();
        void Walk(GameObject go, Transform3D xf, int depth)
        {
            go.EnsureLinks();
            var ut = go.m_Transform;
            if (ut == null || depth > 24) return;
            foreach (var cr in ut.m_Children)
            {
                if (!cr.TryGet(out Transform ct) || !ct.m_GameObject.TryGet<GameObject>(out var cgo)) continue;
                cgo.EnsureLinks();
                var cxf = xf * LocalTransform(ct);
                bool wallpaper = false, pass = true; string model = null;
                foreach (var cp in cgo.m_Components)
                {
                    if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                    string cls = ms.m_ClassName ?? "";
                    if (cls == "ConditionalModelWallpaper") wallpaper = true;
                    else if (cls == "ConditionalModel") { try { model = RefPath(mb.ToType()["prefab"]); } catch { } }
                    else if (cls.StartsWith("ModelConditionTest_", System.StringComparison.Ordinal))
                    {
                        System.Collections.IDictionary t = null;
                        try { t = mb.ToType(); } catch { }
                        if (!CondTestPassesRef(cls, t, mb)) pass = false;
                    }
                }
                if (wallpaper && (cgo.m_Name ?? "").EndsWith("wallpaper", System.StringComparison.OrdinalIgnoreCase)) { s.Skip.Add(cgo.m_PathID); s.SkipNames.Add(cgo.m_Name); continue; }
                if (model != null && pass) s.Conds.Add((model, cxf));
                Walk(cgo, cxf, depth + 1);
            }
        }
        Walk(sgo, Transform3D.Identity, 0);
        return _skinScan[skinPath] = s;
    }

    // Hook (BuildInstance / PlacePrefab*): draw the grade's skin + active conditionals under a block instance root and
    // blank the entity's placeholder. No-op for non-block prefabs. Returns true when a skin was drawn.
    bool AddBlockSkin(Node3D root, GameObject rootGo, string path, int grade)
    {
        var bi = BlockInfoFor(rootGo, path);
        if (bi == null) return false;
        string sp = BuildingSkinsSkinPath(root, bi, path, grade) ?? BlockSkinPath(bi, path, grade);   // BuildingSkins.cs: building skin
        var sgo = sp != null ? FerriteResolveGo(sp) : null;   // FerriteAssets.cs: stand-in under ferrite (the Virtual hook may not be installed yet)
        if (sgo == null) return false;
        bool ferriteSkin = FerriteReady && sp != null && FerriteHasPrefab(sp);   // FerriteAssets.cs: cooked-graph scan + build
        var scan = ferriteSkin ? ScanSkinFerrite(sp) : ScanSkin(sgo, sp);
        var holder = new Node3D { Name = "BlockSkin" };
        holder.SetMeta("rb_block_path", sp);
        root.AddChild(holder);
        _blockSkinBuild = true;
        var added = new List<long>();
        if (!ferriteSkin) foreach (var pid in scan.Skip) if (_biomeVisSkip.Add(pid)) added.Add(pid);   // Recurse skips these (wallpaper)
        foreach (var n in scan.SkipNames) _ferriteSkinSkip.Add(n);
        try
        {
            int budget = MaxPrefabGameObjects;
            if (ferriteSkin) FerriteRecurseAt(sp, holder, true, ref budget);
            else Recurse(sgo, holder, true, ref budget, new HashSet<long>());
            foreach (var (cp, cxf) in scan.Conds)
            {
                var cgo = FerriteResolveGo(cp);
                if (cgo == null) continue;
                var cn = new Node3D { Name = "BlockCond_" + System.IO.Path.GetFileNameWithoutExtension(cp), Transform = cxf };
                cn.SetMeta("rb_block_path", cp);
                holder.AddChild(cn);
                int b2 = MaxPrefabGameObjects;
                if (FerriteReady && FerriteHasPrefab(cp)) FerriteRecurseAt(cp, cn, true, ref b2);
                else Recurse(cgo, cn, true, ref b2, new HashSet<long>());
            }
        }
        finally { _blockSkinBuild = false; foreach (var pid in added) _biomeVisSkip.Remove(pid); foreach (var n in scan.SkipNames) _ferriteSkinSkip.Remove(n); }
        // the entity's own layer-21 nodes were registered last (tail of _volumeNodes): drop the grey placeholder mesh
        // (Recurse frees empty leaf nodes it registered: skip those instead of stopping — stopping there left the grey
        // dev-grid "foundation.collision" placeholder drawn inside twig foundations/floors and on top of other grades)
        for (int i = _volumeNodes.Count - 1; i >= 0; i--)
        {
            if (!GodotObject.IsInstanceValid(_volumeNodes[i])) { _volumeNodes.RemoveAt(i); continue; }
            if (!root.IsAncestorOf(_volumeNodes[i])) break;
            if (_volumeNodes[i] is MeshInstance3D pm && !holder.IsAncestorOf(pm)) pm.Mesh = null;
            _volumeNodes.RemoveAt(i);
        }
        BlankBoatPlaceholder(root, rootGo, holder);   // BoatBlocks.cs: boat blocks' placeholder is on layer 27, not 21
        BuildingSkinsAfterSkin(root, holder, sgo, sp, path);   // BuildingSkins.cs: container colour + wallpapers
        return true;
    }

    // Swap a block's skin to another grade (used by the inspector op + undo/redo).
    void ApplyBlockGrade(Inst ins, int grade)
    {
        _blockGrade[ins] = grade;
        if (!InstAlive(ins)) return;
        InstGeoDirty(ins);   // PickCache.cs: children change
        var old = ins.Node.GetNodeOrNull("BlockSkin");
        if (old != null) { ins.Node.RemoveChild(old); old.QueueFree(); }
        string path = InstPath(ins);
        var go = path != null ? ResolveDataGo(path) : null;
        var gp = ins.Node.IsInsideTree() ? ins.Node.GlobalPosition : ins.Node.Position;
        BeginInstanceBiome(gp.X, gp.Z);
        if (AddBlockSkin(ins.Node, go, path, grade) && old == null)   // first skin of a block built without one: blank its placeholder too
        {
            var vol = new HashSet<Node3D>(_volumeNodes);
            foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
                if (n is MeshInstance3D pm && vol.Contains(pm)) { pm.Mesh = null; _volumeNodes.Remove(pm); }
        }
        if (_selected == ins) { SelectNoRebuild(ins); SyncBlockGradeRow(); }
    }

    void SetBlockGrade(Inst ins, int grade)
    {
        if (!InstAlive(ins) || !IsBlockInst(ins)) return;
        int before = BlockGrade(ins);
        if (before == grade) return;
        ApplyBlockGrade(ins, grade);
        ins.Modified = true;
        Push(new BlockGradeOp(this, ins, before, grade));
        GD.Print($"[blocks] grade {GradeNames[System.Math.Clamp(before, 0, 4)]} -> {GradeNames[System.Math.Clamp(grade, 0, 4)]} ({System.IO.Path.GetFileName(InstPath(ins))})");
    }

    sealed class BlockGradeOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly int before, after;
        public string Label => "block grade";
        public BlockGradeOp(Main m, Inst ins, int b, int a) { this.m = m; this.ins = ins; before = b; after = a; }
        public void DoUndo() { m.ApplyBlockGrade(ins, before); ins.Modified = true; }
        public void DoRedo() { m.ApplyBlockGrade(ins, after); ins.Modified = true; }
    }

    // ---------------------------------------------------------------- load
    static PrefabData ParseBlockPd(XElement pd)
    {
        VectorData V(string n) { var e = pd?.Element(n); return e == null ? null : new VectorData(ParseF(e.Element("x")?.Value), ParseF(e.Element("y")?.Value), ParseF(e.Element("z")?.Value)); }
        return new PrefabData { category = pd?.Element("category")?.Value ?? "Decor", id = ParseUint(pd?.Element("id")?.Value), position = V("position"), rotation = V("rotation"), scale = V("scale") };
    }

    // <SerializedBlockList><list><BlockData><prefabData/><grade/></BlockData>…; extra elements (ShouldPool…) ignored.
    static List<(XElement el, PrefabData pd, int grade)> ParseBlocksXml(byte[] data)
    {
        var doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(data).TrimStart('﻿'));
        var list = new List<(XElement, PrefabData, int)>();
        foreach (var b in doc.Root?.Element("list")?.Elements("BlockData") ?? Enumerable.Empty<XElement>())
        {
            int.TryParse(b.Element("grade")?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int g);
            list.Add((b, ParseBlockPd(b.Element("prefabData")), g));
        }
        return list;
    }

    MapData FindBlocksBlob(List<MapData> maps) =>
        maps?.FirstOrDefault(m => m.data != null && (m.name == BlocksBlobName || BlobCrypto.DecryptName(m.name, _loadedPrefabCount) == BlocksBlobName));

    // Spawn one block as a normal editable instance (MapTransform conversion) at a grade.
    Inst SpawnBlock(GameObject go, PrefabData pd, string path, int grade, bool modified)
    {
        Node3D node;
        _blockBuildGrade = grade;
        try { node = BuildInstance(go, pd, path); } finally { _blockBuildGrade = 0; }
        if (node == null) return null;
        if (CountMeshes(node) == 0) AddPrefabGizmo(node, path);
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = pd.id, MapIndex = -1, IsNew = true, NewPath = path, Orig = modified ? null : pd, Modified = modified };
        instances.Add(ins);
        _blockGrade[ins] = grade;
        _mapPaths.Add(path); pathToId[path] = pd.id;
        placed++;
        return ins;
    }

    // Hook (BuildWorldAsync, after world.prefabs): blocks from the buildingblocks blob.
    void LoadBuildingBlocks(WorldData w)
    {
        _blockGrade.Clear(); _blockUnresolved.Clear(); _blocksBlobUnparsed = null; _blockSrcXml.Clear();
        var m = FindBlocksBlob(w.maps);
        if (m == null) return;
        List<(XElement el, PrefabData pd, int grade)> list;
        try { list = ParseBlocksXml(m.data); }
        catch (System.Exception ex) { _blocksBlobUnparsed = m; GD.Print($"[blocks] buildingblocks blob unreadable ({ex.Message}) — kept as is"); return; }
        int ok = 0;
        foreach (var (el, pd, grade) in list)
        {
            if (_idRemap.TryGetValue(pd.id, out var nid)) pd.id = nid;
            string path = pool.TryGet(pd.id);
            var go = path != null ? ResolveDataGo(path) : null;
            var bi = go == null ? null : SpawnBlock(go, pd, path, grade, false);
            if (bi == null) { _blockUnresolved.Add(new XElement(el)); NoteMissing(path ?? "block id:" + pd.id); continue; }
            _blockSrcXml[bi] = new XElement(el);
            ok++;
        }
        GD.Print($"[blocks] buildingblocks: {ok} block(s) placed, {_blockUnresolved.Count} unresolved (kept)");
    }

    // ---------------------------------------------------------------- save
    static PrefabData UnityPd(Transform3D gt, uint id, string cat)
    {
        var b = gt.Basis;
        var e = GodotQuatToUnityEuler(b.GetRotationQuaternion());
        return new PrefabData
        {
            category = cat, id = id,
            position = new VectorData(gt.Origin.X, gt.Origin.Y, -gt.Origin.Z),
            rotation = new VectorData(e.X, e.Y, e.Z),
            scale = new VectorData(b.X.Length(), b.Y.Length(), b.Z.Length()),
        };
    }

    // Compatible editors write this XML with Mono's XmlSerializer: floats as float.ToString("R") (G7 when it round-trips, else G9),
    // INF/-INF/NaN like XmlConvert.
    static string MonoFloat(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return System.Xml.XmlConvert.ToString(v);
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        string s = v.ToString("G7", ci);
        return float.Parse(s, ci) == v ? s : v.ToString("G9", ci);
    }

    static XElement PdXml(PrefabData p)
    {
        XElement V(string n, VectorData v, float d) => new XElement(n, new XElement("x", MonoFloat(v?.x ?? d)), new XElement("y", MonoFloat(v?.y ?? d)), new XElement("z", MonoFloat(v?.z ?? d)));
        return new XElement("prefabData", new XElement("category", p.category ?? "Decor"), new XElement("id", p.id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            V("position", p.position, 0f), V("rotation", p.rotation, 0f), V("scale", p.scale, 1f));
    }

    // SerializedBlockList exactly as Mono's XmlSerializer writes it: '<?xml version="1.0"?>', xsd then xsi namespaces,
    // two-space indent, CRLF, empty list as '<list />', no BOM, no trailing newline.
    static byte[] BlocksXmlBytes(IEnumerable<XElement> entries)
    {
        var root = new XElement("SerializedBlockList",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"), new XElement("list", entries));
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", NewLineChars = "\r\n", NewLineHandling = System.Xml.NewLineHandling.Replace, OmitXmlDeclaration = true, CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        var decl = System.Text.Encoding.ASCII.GetBytes("<?xml version=\"1.0\"?>\r\n");
        ms.Write(decl, 0, decl.Length);
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) root.Save(xw);
        return ms.ToArray();
    }

    // Hook (SaveTo instance loop): a block goes to the buildingblocks blob; its drawn skin + conditionals become
    // "¿¿¡¡" world.prefabs entries so vanilla (blob-unaware) servers still show the model. Returns true when handled.
    bool SaveBlockInst(Inst ins, List<PrefabData> newPrefabs)
    {
        if (!IsBlockInst(ins) || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) return false;
        string path = InstPath(ins);
        var rootXf = ins.Node.IsInsideTree() ? ins.Node.GlobalTransform : ins.Node.Transform;
        uint id = ins.Id != 0 ? ins.Id : (pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u));
        var pd = !ins.Modified && ins.Orig != null ? ins.Orig : UnityPd(rootXf, id, ins.Orig?.category ?? "Decor");
        if (!ins.Modified && _blockSrcXml.TryGetValue(ins, out var src) && src.Element("prefabData")?.Element("category")?.Value == pd.category)
            _saveBlocks.Add(new XElement(src));   // byte-exact for untouched blocks (not after Break changed the category)
        else _saveBlocks.Add(new XElement("BlockData", PdXml(pd), new XElement("grade", BlockGrade(ins))));
        if (LiveServerBlocksEntityBlock(ins, pd, newPrefabs)) return true;   // LiveServerBlocks.cs: blocks with skins / wallpaper are real entities
        if (ins.Node.GetNodeOrNull<Node3D>("BlockSkin") is Node3D skin)
        {
            var sxf = rootXf * skin.Transform;
            void Emit(Node3D n, Transform3D xf) { if (n.GetMeta("rb_block_path", "").AsString() is string p && p != "" && pool.TryGetId(p) is uint gid) newPrefabs.Add(UnityPd(xf, gid, BlockGenCat)); }
            Emit(skin, sxf);
            foreach (var c in skin.GetChildren()) if (c is Node3D cn && cn.HasMeta("rb_block_path")) Emit(cn, sxf * cn.Transform);
        }
        return true;
    }

    // Hook (SaveTo, after blob names are re-encrypted for `count`): the buildingblocks blob, written on every save like
    // Standard map data (blob 9 = XmlSerializer(SerializedBlockList)) — plain name,
    // an empty map gets '<list />'). An encrypted-name copy some files carry is replaced by the plain one.
    List<MapData> WriteBlocksBlob(List<MapData> maps, int count = -1)
    {
        if (_blocksBlobUnparsed != null && _saveBlocks.Count == 0) { _saveBlocks.Clear(); return maps; }   // unreadable blob, no blocks to replace it: keep
        var outMaps = maps.Where(m => m.name != BlocksBlobName && m != _blocksBlobUnparsed
            && !(count >= 0 && m.data != null && m.name != null && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, count) == BlocksBlobName)).ToList();
        outMaps.Add(new MapData { name = BlocksBlobName, data = BlocksXmlBytes(_saveBlocks.Concat(_blockUnresolved.Select(e => new XElement(e)))) });
        if (_saveBlocks.Count + _blockUnresolved.Count > 0)
            GD.Print($"[blocks] wrote buildingblocks blob ({_saveBlocks.Count} block(s){(_blockUnresolved.Count > 0 ? $" + {_blockUnresolved.Count} unresolved" : "")})");
        _blocksBlobUnparsed = null;
        _saveBlocks.Clear();
        return outMaps;
    }

    // ---------------------------------------------------------------- inspector
    HBoxContainer _gradeRow; OptionButton _gradeOpt;

    void BuildBlockGradeRow(VBoxContainer vb)
    {
        _gradeRow = new HBoxContainer { Visible = false };
        _gradeRow.AddChild(new Label { Text = "Grade" });
        _gradeOpt = new OptionButton { TooltipText = "Building block grade — swaps the skin model (Ctrl+Z to undo)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var g in GradeNames) _gradeOpt.AddItem(g);
        _gradeOpt.ItemSelected += (long idx) => SetGradeOnSelection((int)idx);
        _gradeRow.AddChild(_gradeOpt);
        vb.AddChild(_gradeRow);
        BuildingSkinsInspRow(vb);   // BuildingSkins.cs: skin + wallpaper rows
    }

    // v0.14: grade row for every selected block (other prefabs in the selection are skipped), shown with the clicked block or the
    // first selected one; one undo step
    bool GradeRowBlock(Inst i) => InstAlive(i) && IsBlockInst(i) && !IsBoatBlockPath(InstPath(i));   // boat blocks: one grade
    Inst GradeRowSrc() => GradeRowBlock(_selected) ? _selected : ActiveSelection().FirstOrDefault(GradeRowBlock);
    void SetGradeOnSelection(int grade)
    {
        var list = ActiveSelection().Where(GradeRowBlock).ToList();
        if (GradeRowSrc() is { } src && !list.Contains(src)) list.Add(src);
        var ops = new List<IUndoable>();
        foreach (var b in list.Where(b => BlockGrade(b) != grade))
        {
            int before = BlockGrade(b);
            ApplyBlockGrade(b, grade); b.Modified = true;
            ops.Add(new BlockGradeOp(this, b, before, grade));
        }
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp($"grade x{ops.Count}", ops));
        GD.Print($"[blocks] grade {GradeNames[System.Math.Clamp(grade, 0, 4)]} on {ops.Count} block(s)");
    }

    void SyncBlockGradeRow()
    {
        if (_gradeRow == null) return;
        var src = GradeRowSrc();
        bool on = src != null;
        _gradeRow.Visible = on;
        if (on) _gradeOpt.Selected = System.Math.Clamp(BlockGrade(src), 0, GradeNames.Length - 1);
        BuildingSkinsSyncInsp();   // BuildingSkins.cs
    }

}
