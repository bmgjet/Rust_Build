using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;
using Mesh = Godot.Mesh;
using Shader = Godot.Shader;
using Color = Godot.Color;
using Texture2D = Godot.Texture2D;

namespace RustBuild;

// RustBuild map data ("RustBuild data"): extras the game itself does not store in a map, kept in the map file the way compatible editors
// keeps its entity data — one MapData blob named AES("rustbuilddata", prefabs.Count) (BlobCrypto, so the save path's blob
// rename keeps it attached), payload = gzip(UTF-8 XML). Other editors only look up the blob names they know, so it opens such maps
// unchanged; but their save builds a new WorldSerialization from their own data only, so re-saving there drops
// this blob (entity scale survives: it is the prefab's own scale). Per entity (a world prefab that spawns as a BaseEntity):
//   - sign images: one image or an animated GIF (PNG frames + delays) per paint slot, sized to the game's own texture
//     (MeshPaintableSource texWidth/texHeight), shown on the sign in the editor;
//   - skin ID (workshop skin);
//   - scale: entities ignore their map scale in the game (the client draws them at 1), so a scaled entity is recorded for the
//     server plugin, which parents it to a scaled SphereEntity.
// Records are keyed by prefab identity: prefab id + index in world.prefabs + Unity position (+ a short hash of id/position);
// on load the index is tried first, then the nearest same-id prefab, so reordering prefabs does not lose them.
// The Oxide plugin plugins/RustBuildHelper.cs reads the same blob on the server and applies everything (MapExtUi.cs exports it).
public partial class Main
{
    const string ExtBlobId = "rustbuilddata";
    const int ExtSchema = 1;
    const float ExtMatchTol = 1.0f;     // load: nearest same-id prefab within this distance (m)
    const int ExtMaxFrames = 200;

    sealed class ExtFrame { public byte[] Png; public int DelayCs; public ImageTexture Tex; }
    sealed class ExtTexture
    {
        public int Slot; public string Source = ""; public string Fit = "crop"; public int W, H; public List<ExtFrame> Frames = new();
        public float Rot;   // SignRotation.cs: degrees clockwise, baked into the frames
        public string Url = ""; public bool Pending;   // SignImageUrl.cs: image URL; Pending = not downloaded yet (placeholder frame, not saved)
        public int Bytes => Frames.Sum(f => f.Png?.Length ?? 0);
        public ExtTexture Clone() => new() { Slot = Slot, Source = Source, Fit = Fit, W = W, H = H, Frames = Frames.ToList(), Rot = Rot, Url = Url, Pending = Pending };
    }
    sealed class ExtRec
    {
        public ulong Skin; public List<ExtTexture> Textures = new(); public string Code = "";   // Code: code lock code (DoorLocks.cs)
        public int RespMin, RespMax;   // LootRespawn.cs: respawn minutes (0 = the game's / profile's)
        public bool Empty => Skin == 0 && Textures.Count == 0 && string.IsNullOrEmpty(Code) && RespMin <= 0 && RespMax <= 0;
        public ExtRec Clone() => new() { Skin = Skin, Code = Code, RespMin = RespMin, RespMax = RespMax, Textures = Textures.Select(t => t.Clone()).ToList() };
        public ExtTexture Tex(int slot) => Textures.FirstOrDefault(t => t.Slot == slot);
    }
    readonly Dictionary<Inst, ExtRec> _ext = new();
    readonly List<XElement> _extUnmatched = new();   // records whose prefab is not placed in the editor (kept verbatim while it exists)
    readonly Dictionary<string, bool> _entPathCache = new();
    string _extLoadInfo = "";

    // ---------------------------------------------------------------- classification
    bool IsEntityPath(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return false;
        if (_entPathCache.TryGetValue(path, out var e)) return e;
        try { e = RootScriptClasses(ResolveDataGo(path), out _).Any(EntityClassNames.Contains); } catch { e = false; }
        _entPathCache[path] = e;
        return e;
    }
    bool IsExtInst(Inst ins) => InstAlive(ins) && !IsBlockInst(ins) && !SavProxySet.Contains(ins) && IsEntityPath(InstPath(ins));

    static Vector3 UnityPos(Node3D n) { var p = n.GlobalPosition; return new Vector3(p.X, p.Y, -p.Z); }
    static string ExtHash(uint id, float x, float y, float z)
    {
        uint h = 2166136261;
        foreach (char c in $"{id}:{Mathf.RoundToInt(x * 10)}:{Mathf.RoundToInt(y * 10)}:{Mathf.RoundToInt(z * 10)}") { h ^= c; h *= 16777619; }
        return h.ToString("x8");
    }
    static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
    static float PF(XAttribute a, float def = 0f) => a != null && float.TryParse(a.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;

    // ---------------------------------------------------------------- blob payload
    static byte[] ExtCompress(string xml)
    {
        using var ms = new System.IO.MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
        { var b = new System.Text.UTF8Encoding(false).GetBytes(xml); gz.Write(b, 0, b.Length); }
        return ms.ToArray();
    }
    static string ExtDecompress(byte[] data)
    {
        if (data == null || data.Length < 2 || data[0] != 0x1F || data[1] != 0x8B) return null;
        try
        {
            using var gz = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
            using var outp = new System.IO.MemoryStream(); gz.CopyTo(outp);
            return System.Text.Encoding.UTF8.GetString(outp.ToArray());
        }
        catch { return null; }
    }
    static bool IsExtBlob(MapData m, int count) => m?.data != null && !string.IsNullOrEmpty(m.name) && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, count) == ExtBlobId;
    // the blob of a world: by its encrypted name, else (prefab count changed by another tool) any gzip blob with our root element
    static MapData FindExtBlob(WorldData w, int count)
    {
        if (w?.maps == null) return null;
        var m = w.maps.FirstOrDefault(x => IsExtBlob(x, count));
        if (m != null) return m;
        foreach (var x in w.maps)
            if (x.data != null && x.data.Length > 20 && x.data[0] == 0x1F && x.data[1] == 0x8B && (ExtDecompress(x.data)?.Contains("<RustBuildData") ?? false)) return x;
        return null;
    }

    static XElement ExtTextureXml(ExtTexture t)
    {
        var e = new XElement("texture", new XAttribute("slot", t.Slot), new XAttribute("source", t.Source ?? ""), new XAttribute("fit", t.Fit ?? "crop"), new XAttribute("width", t.W), new XAttribute("height", t.H));
        if (t.Rot != 0f) e.Add(new XAttribute("rot", F(t.Rot)));   // SignRotation.cs
        if (!string.IsNullOrEmpty(t.Url)) e.Add(new XAttribute("url", t.Url));   // SignImageUrl.cs
        if (!t.Pending) foreach (var f in t.Frames) e.Add(new XElement("frame", new XAttribute("delay", f.DelayCs), System.Convert.ToBase64String(f.Png)));
        return e;
    }
    static ExtTexture ExtTextureFrom(XElement e)
    {
        var t = new ExtTexture { Slot = (int)PF(e.Attribute("slot")), Source = (string)e.Attribute("source") ?? "", Fit = (string)e.Attribute("fit") ?? "crop", W = (int)PF(e.Attribute("width")), H = (int)PF(e.Attribute("height")), Rot = (float)PF(e.Attribute("rot")) };
        foreach (var f in e.Elements("frame"))
        {
            try { t.Frames.Add(new ExtFrame { Png = System.Convert.FromBase64String(f.Value.Trim()), DelayCs = (int)PF(f.Attribute("delay"), 10) }); } catch { }
        }
        SignImageUrlFromXml(e, t);   // SignImageUrl.cs: image URL (placeholder until downloaded)
        return t.Frames.Count > 0 ? t : null;
    }
    static string ExtKind(PaintInfo pi) => pi == null ? "" : pi.Neon ? "neon" : pi.Frame ? "photoframe" : pi.Cls == "CarvablePumpkin" ? "pumpkin" : "signage";

    // ---------------------------------------------------------------- load (BuildWorldAsync, after prefabs + IO are placed)
    void LoadMapExt(WorldData w)
    {
        foreach (var r in _ext.Keys.ToList()) ExtClearPreview(r);
        _ext.Clear(); _extUnmatched.Clear(); _extAnims.Clear(); _extNoOverlay.Clear(); _extLoadInfo = "";
        BuildingSkinsReset();   // BuildingSkins.cs
        CustomImagesReset();   // CustomImages.cs
        UnderwaterLabsBuildReset();   // UnderwaterLabsBuild.cs
        NpxLoadBlock();   // NpcPatrolsExtension.cs: NPC paths of the prefab / entity data → NPC patrols
        AzLoadBlock();   // AiZones.cs: the other AI zone records → AI zones
        var blob = FindExtBlob(w, w.prefabs.Count);
        TropicLoadXml(null);   // TropicalMap.cs: tropical map (protected data value)
        LoLoadXml(null); SpLoadXml(null);   // SpawnLoadout.cs / SpawnPopulations.cs: spawn loadout, spawn populations (reset)
        LootItemDetailsLoadXml(null);   // LootItemDetails.cs: item audio / pictures (reset)
        if (blob == null) CargoAdvLoadXml(null);   // CargoAdvanced.cs: maps without RustBuild data can still have stop markers
        if (blob == null) return;
        string xml = ExtDecompress(blob.data);
        XDocument doc;
        try { doc = XDocument.Parse(xml ?? ""); } catch (System.Exception ex) { _extLoadInfo = "unreadable: " + ex.Message; GD.PrintErr($"[mapext] RustBuild data blob unreadable: {ex.Message}"); return; }
        int ver = (int)PF(doc.Root?.Attribute("version"), 1);
        CinemaLoadXml(doc.Root);   // Cinema.cs: camera paths
        CustopLoadXml(doc.Root);   // CustomTopoNames.cs: custom topology colours
        CoopZonesLoadXml(doc.Root);   // CoopZones.cs: co-op zones saved with the map
        BoatsLoadXml(doc.Root);   // BoatPlanner.cs: player boats built in the editor
        Ch47LoadXml(doc.Root);   // Ch47Route.cs: CH47 route + drop points
        NpLoadXml(doc.Root);   // NpcPatrols.cs: NPC patrols
        DigLoadXml(doc.Root);   // DigLoot.cs: dig loot areas
        BuildingSkinsLoadXml(doc.Root);   // BuildingSkins.cs: building skins + wallpapers
        UnderwaterLabsBuildLoadXml(doc.Root);   // UnderwaterLabsBuild.cs: underwater lab records
        CargoAdvLoadXml(doc.Root);   // CargoAdvanced.cs: advanced cargo ship settings
        TropicLoadXml(doc.Root);   // TropicalMap.cs: tropical map
        LoLoadXml(doc.Root); SpLoadXml(doc.Root);   // SpawnLoadout.cs / SpawnPopulations.cs
        LootItemDetailsLoadXml(doc.Root);   // LootItemDetails.cs: item audio / pictures
        var byIndex = new Dictionary<int, Inst>();
        var byId = new Dictionary<uint, List<Inst>>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            if (ins.MapIndex >= 0) byIndex[ins.MapIndex] = ins;
            if (!byId.TryGetValue(ins.Id, out var l)) byId[ins.Id] = l = new List<Inst>();
            l.Add(ins);
        }
        CustomPrefabCopiesGroupsLoadXml(doc.Root, byIndex);   // CustomPrefabCopies.cs: prefab groups
        CevLoadXml(doc.Root, byIndex);   // CrateEvent.cs: crate events
        TpDoorLoadXml(doc.Root, byIndex);   // TeleportDoors.cs: teleport door links
        BoomboxLoadXml(doc.Root, byIndex);   // BoomboxStations.cs: boombox stations
        MonumentServerSettingsLoadXml(doc.Root, byIndex);   // MonumentServerSettings.cs: monument server settings
        SpawnMonumentsMonLoadXml(doc.Root, byIndex);   // SpawnMonuments.cs: monument spawn points
        CustomImagesLoadXml(doc.Root, byIndex);   // CustomImages.cs: custom pictures + spray links
        MarkersLoadXml(doc.Root, byIndex);   // Markers.cs: prefab names + markers
        int matched = 0, byPos = 0, signs = 0, skins = 0;
        foreach (var e in doc.Root?.Elements("entity") ?? Enumerable.Empty<XElement>())
        {
            uint id = uint.TryParse((string)e.Attribute("id"), out var u) ? u : 0;
            int index = (int)PF(e.Attribute("index"), -1);
            var pos = new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), PF(e.Attribute("z")));
            Inst hit = null; bool viaPos = false;
            if (byIndex.TryGetValue(index, out var hi) && hi.Id == id && UnityPos(hi.Node).DistanceTo(pos) < 0.05f) hit = hi;
            if (hit == null && byId.TryGetValue(id, out var cands))
            {
                float best = ExtMatchTol;
                foreach (var c in cands) { if (_ext.ContainsKey(c)) continue; float d = UnityPos(c.Node).DistanceTo(pos); if (d < best) { best = d; hit = c; } }
                viaPos = hit != null;
            }
            if (hit == null || _ext.ContainsKey(hit)) { _extUnmatched.Add(new XElement(e)); continue; }
            var rec = new ExtRec { Skin = ulong.TryParse((string)e.Element("skin"), out var sk) ? sk : 0, Code = LockCodeOk((string)e.Element("code")) ? (string)e.Element("code") : "" };
            foreach (var t in e.Element("sign")?.Elements("texture") ?? Enumerable.Empty<XElement>()) { var tx = ExtTextureFrom(t); if (tx != null) rec.Textures.Add(tx); }
            LootRespawnRespRead(e, rec);   // LootRespawn.cs: respawn timer
            if (rec.Empty) continue;
            _ext[hit] = rec; matched++;
            if (viaPos) byPos++;
            if (rec.Textures.Count > 0) { signs++; ExtApplyPreview(hit); }
            if (rec.Skin != 0) skins++;
        }
        _extLoadInfo = $"v{ver}: {matched} entity record(s) ({signs} painted, {skins} skinned, {byPos} matched by position), {_extUnmatched.Count} kept for prefabs not shown";
        GD.Print($"[mapext] RustBuild data {_extLoadInfo} ({blob.data.Length / 1024} KB compressed)");
    }

    // ---------------------------------------------------------------- save (SaveTo, after blob names are re-encrypted)
    // The PrefabData SaveTo writes for an instance (same formula), so the record carries the saved index + position.
    PrefabData ExtSavedPd(Inst ins)
    {
        if (!ins.Modified && ins.Orig != null) return ins.Orig;
        var gt = ins.Node.GlobalTransform; var gp = gt.Origin; var b = gt.Basis;
        UnityRotScale(b, out var e, out var s);   // same as SaveTo (CustomPrefabCopies.cs)
        return new PrefabData { id = LiveServerBlocksExtId(ins), position = new VectorData(gp.X, gp.Y, -gp.Z), rotation = new VectorData(e.X, e.Y, e.Z), scale = new VectorData(s.X, s.Y, s.Z) };
    }

    List<MapData> WriteMapExtBlob(List<MapData> maps, int count, List<PrefabData> newPrefabs)
    {
        maps = maps.Where(m => !IsExtBlob(m, count) && !IsExtBlob(m, _loadedPrefabCount)).ToList();
        var refIdx = new Dictionary<PrefabData, int>(ReferenceEqualityComparer.Instance);
        var byId = new Dictionary<uint, List<int>>();
        for (int i = 0; i < newPrefabs.Count; i++) { refIdx[newPrefabs[i]] = i; if (!byId.TryGetValue(newPrefabs[i].id, out var l)) byId[newPrefabs[i].id] = l = new(); l.Add(i); }
        int IndexOf(PrefabData pd)
        {
            if (refIdx.TryGetValue(pd, out int i)) return i;
            if (!byId.TryGetValue(pd.id, out var l)) return -1;
            foreach (int k in l) { var q = newPrefabs[k].position; if (Mathf.Abs(q.x - pd.position.x) < 1e-3f && Mathf.Abs(q.y - pd.position.y) < 1e-3f && Mathf.Abs(q.z - pd.position.z) < 1e-3f && BigMapDoubleCheckSameRot(newPrefabs[k], pd)) return k; }   // big53: sewer bends share a spot, turned
            return -1;
        }
        var root = new XElement("RustBuildData", new XAttribute("version", ExtSchema), new XAttribute("generator", "RustBuild"), new XAttribute("prefabCount", count));
        int n = 0, signs = 0, skins = 0, scaled = 0;
        var done = new HashSet<Inst>();
        IEnumerable<Inst> cands = _ext.Keys.Concat(instances.Where(i => InstAlive(i) && !_ext.ContainsKey(i) && ExtIsScaled(i)));
        foreach (var ins in cands)
        {
            if (!done.Add(ins) || !InstAlive(ins) || !ins.Node.IsInsideTree() || !IsExtInst(ins)) continue;   // removed / undone ones stay in _ext for redo
            _ext.TryGetValue(ins, out var rec);
            var pd = ExtSavedPd(ins);
            int idx = IndexOf(pd);
            if (idx < 0) continue;
            var sc = ins.Node.GlobalTransform.Basis;
            var s = new Vector3(sc.X.Length(), sc.Y.Length(), sc.Z.Length());
            bool isScaled = ExtIsScaled(ins);
            if ((rec == null || rec.Empty) && !isScaled) continue;
            string path = InstPath(ins);
            var e = new XElement("entity", new XAttribute("id", pd.id), new XAttribute("index", idx),
                new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)),
                new XAttribute("hash", ExtHash(pd.id, pd.position.x, pd.position.y, pd.position.z)), new XAttribute("prefab", path ?? ""));
            if (rec != null && rec.Skin != 0) { e.Add(new XElement("skin", rec.Skin)); skins++; }
            if (rec != null && LockCodeOk(rec.Code)) e.Add(new XElement("code", rec.Code));   // DoorLocks.cs: code lock code
            if (rec != null) e.Add(LootRespawnRespXml(rec));   // LootRespawn.cs: respawn timer (null = none)
            if (isScaled) { e.Add(new XElement("scale", new XAttribute("x", F(s.X)), new XAttribute("y", F(s.Y)), new XAttribute("z", F(s.Z)))); scaled++; }
            if (rec != null && rec.Textures.Count > 0)
            {
                var pi = PaintableInfo(path);
                var sg = new XElement("sign", new XAttribute("kind", ExtKind(pi)), new XAttribute("width", pi?.W ?? rec.Textures[0].W), new XAttribute("height", pi?.H ?? rec.Textures[0].H), new XAttribute("slots", pi?.Sources.Count ?? 1));
                foreach (var t in rec.Textures.OrderBy(t => t.Slot)) sg.Add(ExtTextureXml(t));
                e.Add(sg); signs++;
            }
            root.Add(e); n++;
        }
        // records of prefabs the editor did not place (unresolved bundles): kept while their prefab is still in the file
        foreach (var u in _extUnmatched)
        {
            uint id = uint.TryParse((string)u.Attribute("id"), out var uid) ? uid : 0;
            var pd = new PrefabData { id = id, position = new VectorData(PF(u.Attribute("x")), PF(u.Attribute("y")), PF(u.Attribute("z"))) };
            int idx = IndexOf(pd);
            if (idx < 0) continue;
            var c = new XElement(u); c.SetAttributeValue("index", idx); root.Add(c); n++;
        }
        int cinPaths = CinemaWriteXml(root) + CustopWriteXml(root) + CoopZonesWriteXml(root) + BoatsWriteXml(root) + CustomPrefabCopiesGroupsWriteXml(root, IndexOf) + Ch47WriteXml(root) + CevWriteXml(root, IndexOf);   // BoatPlanner.cs: player boats   // Cinema.cs: camera paths; CustomTopoNames.cs: custom topology colours
        cinPaths += CargoAdvWriteXml(root);   // CargoAdvanced.cs
        cinPaths += TpDoorWriteXml(root, IndexOf);   // TeleportDoors.cs: teleport door links
        cinPaths += DigWriteXml(root);   // DigLoot.cs: dig loot areas
        cinPaths += BuildingSkinsWriteXml(root);   // BuildingSkins.cs: building skins + wallpapers
        cinPaths += UnderwaterLabsBuildWriteXml(root);   // UnderwaterLabsBuild.cs: underwater lab records
        cinPaths += BoomboxWriteXml(root, IndexOf);   // BoomboxStations.cs: boombox stations
        cinPaths += MonumentServerSettingsWriteXml(root, IndexOf);   // MonumentServerSettings.cs: monument server settings
        cinPaths += SpawnMonumentsMonWriteXml(root, IndexOf);   // SpawnMonuments.cs: monument spawn points
        cinPaths += CustomImagesWriteXml(root, IndexOf);   // CustomImages.cs: custom pictures + spray links
        cinPaths += TropicWriteXml(root);   // TropicalMap.cs: tropical map (no protected data block)
        cinPaths += LoWriteXml(root) + SpWriteXml(root);   // SpawnLoadout.cs / SpawnPopulations.cs: spawn loadout, spawn populations
        cinPaths += LootItemDetailsWriteXml(root);   // LootItemDetails.cs: item audio / pictures
        cinPaths += MarkersWriteXml(root, IndexOf);   // Markers.cs: prefab names + markers
        if (n == 0 && cinPaths == 0) return maps;
        string xml = new XDeclaration("1.0", "utf-8", null) + "\n" + root.ToString(SaveOptions.DisableFormatting);
        var blob = new MapData { name = BlobCrypto.EncryptName(ExtBlobId, count), data = ExtCompress(xml) };
        maps.Add(blob);
        GD.Print($"[mapext] wrote RustBuild data: {n} entity record(s) ({signs} painted, {skins} skinned, {scaled} scaled) {xml.Length / 1024} KB xml -> {blob.data.Length / 1024} KB gzip");
        return maps;
    }
    bool ExtIsScaled(Inst ins)
    {
        if (!InstAlive(ins) || !ins.Node.IsInsideTree()) return false;
        var b = ins.Node.GlobalTransform.Basis;
        return Mathf.Abs(b.X.Length() - 1f) > 1e-3f || Mathf.Abs(b.Y.Length() - 1f) > 1e-3f || Mathf.Abs(b.Z.Length() - 1f) > 1e-3f;
    }

    // ---------------------------------------------------------------- editing (undoable)
    sealed class ExtOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly ExtRec before, after; readonly string label;
        public string Label => label;
        public ExtOp(Main m, Inst ins, ExtRec b, ExtRec a, string label) { this.m = m; this.ins = ins; before = b; after = a; this.label = label; }
        public void DoUndo() => m.ExtSet(ins, before?.Clone());
        public void DoRedo() => m.ExtSet(ins, after?.Clone());
    }
    void ExtSet(Inst ins, ExtRec rec)
    {
        if (rec == null || rec.Empty) _ext.Remove(ins); else _ext[ins] = rec;
        ExtApplyPreview(ins);
        ExtWinRefresh();
    }
    void ExtEdit(Inst ins, string label, System.Action<ExtRec> change)
    {
        if (!IsExtInst(ins)) return;
        _ext.TryGetValue(ins, out var cur);
        var before = cur?.Clone(); var after = cur?.Clone() ?? new ExtRec();
        change(after);
        ExtSet(ins, after.Clone());
        Push(new ExtOp(this, ins, before, after, label));
    }

    // ---------------------------------------------------------------- image import
    // One picture or GIF → frames at the sign's texture size. fit: crop (fill, centre crop) | fit (letterbox, transparent) | stretch.
    static ExtTexture ExtImportImage(byte[] file, string name, int w, int h, string fit, out string err, float rot = 0f)
    {
        err = null;
        var t = new ExtTexture { Source = System.IO.Path.GetFileName(name ?? ""), Fit = fit, W = w, H = h, Rot = ExtRotNorm(rot) };
        var srcFrames = new List<(Image img, int delay)>();
        if (GifDecoder.IsGif(file))
        {
            var fr = GifDecoder.Decode(file, out int gw, out int gh, 2000);
            foreach (var f in fr) srcFrames.Add((Image.CreateFromData(gw, gh, false, Image.Format.Rgba8, f.Rgba), f.DelayCs <= 1 ? 10 : f.DelayCs));
            // too many frames: keep every k-th, delays summed so the speed stays the same
            if (srcFrames.Count > ExtMaxFrames)
            {
                int k = (srcFrames.Count + ExtMaxFrames - 1) / ExtMaxFrames;
                var kept = new List<(Image, int)>();
                for (int i = 0; i < srcFrames.Count; i += k) kept.Add((srcFrames[i].img, srcFrames.Skip(i).Take(k).Sum(x => x.delay)));
                srcFrames = kept;
            }
        }
        else
        {
            var img = new Image();
            Error e = file.Length > 3 && file[0] == 0x89 && file[1] == 'P' ? img.LoadPngFromBuffer(file)
                    : file.Length > 2 && file[0] == 0xFF && file[1] == 0xD8 ? img.LoadJpgFromBuffer(file)
                    : file.Length > 12 && file[8] == 'W' && file[9] == 'E' ? img.LoadWebpFromBuffer(file)
                    : file.Length > 2 && file[0] == 'B' && file[1] == 'M' ? img.LoadBmpFromBuffer(file)
                    : img.LoadPngFromBuffer(file);
            if (e != Error.Ok || img.IsEmpty()) { err = "not a PNG, JPG, GIF, WebP or BMP image"; return null; }
            srcFrames.Add((img, 0));
        }
        if (srcFrames.Count == 0) { err = "no frames in the GIF"; return null; }
        foreach (var (src, delay) in srcFrames)
        {
            var dst = ExtFitImage(ExtRotate(src, rot), w, h, fit);   // SignRotation.cs: rotation first
            t.Frames.Add(new ExtFrame { Png = dst.SavePngToBuffer(), DelayCs = srcFrames.Count > 1 ? delay : 0 });
        }
        return t;
    }
    static Image ExtFitImage(Image src, int w, int h, string fit)
    {
        var img = (Image)src.Duplicate();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        int sw = img.GetWidth(), sh = img.GetHeight();
        if (fit == "stretch" || sw == 0 || sh == 0) { img.Resize(w, h, Image.Interpolation.Cubic); return img; }
        float s = fit == "fit" ? Mathf.Min(w / (float)sw, h / (float)sh) : Mathf.Max(w / (float)sw, h / (float)sh);
        int rw = Mathf.Max(1, Mathf.RoundToInt(sw * s)), rh = Mathf.Max(1, Mathf.RoundToInt(sh * s));
        img.Resize(rw, rh, Image.Interpolation.Cubic);
        var dst = Image.CreateEmpty(w, h, false, Image.Format.Rgba8);
        dst.Fill(new Color(0, 0, 0, 0));
        int ox = (w - rw) / 2, oy = (h - rh) / 2;   // fit: centred bars; crop: negative offsets = centre crop
        var srcRect = new Rect2I(Mathf.Max(0, -ox), Mathf.Max(0, -oy), Mathf.Min(rw, w), Mathf.Min(rh, h));
        dst.BlitRect(img, srcRect, new Vector2I(Mathf.Max(0, ox), Mathf.Max(0, oy)));
        return dst;
    }
    static ImageTexture ExtFrameTex(ExtFrame f)
    {
        if (f.Tex != null) return f.Tex;
        var img = new Image();
        if (img.LoadPngFromBuffer(f.Png) != Error.Ok) return null;
        img.GenerateMipmaps();
        return f.Tex = ImageTexture.CreateFromImage(img);
    }

    // ---------------------------------------------------------------- editor preview: the image on the sign
    // The paint slot's renderers (all renderers of the entity, or the source's own + extraRenderers) get an overlay copy of
    // every submesh whose material has the slot's texture property (_DecalTexture / _Decal2Texture …), drawn with the image.
    // UV channel per submesh (ExtOverlayMesh); outside 0..1 nothing is drawn (the game clamps a transparent border).
    sealed class ExtAnim { public Inst Ins; public List<(ShaderMaterial mat, List<ExtFrame> frames)> Slots = new(); public float T; public int Frame; public bool Neon; }
    readonly List<ExtAnim> _extAnims = new();
    readonly HashSet<Inst> _extNoOverlay = new();
    static Shader _extShader;
    const string ExtDecalShader = @"shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back;
uniform sampler2D img : source_color, filter_linear_mipmap, repeat_disable;
uniform float emission = 0.0;
void fragment() {
	vec2 uv = UV;
	if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) discard;
	vec4 c = texture(img, vec2(uv.x, 1.0 - uv.y));
	if (c.a < 0.01) discard;
	ALBEDO = c.rgb; ALPHA = c.a; ROUGHNESS = 0.85; SPECULAR = 0.2;
	EMISSION = c.rgb * emission;
}";

    void ExtClearPreview(Inst ins)
    {
        _extAnims.RemoveAll(a => a.Ins == ins);
        if (!InstAlive(ins)) return;
        foreach (var n in ins.Node.FindChildren("RBDecal*", "", true, false)) { n.GetParent()?.RemoveChild(n); n.QueueFree(); }
    }

    void ExtApplyPreview(Inst ins)
    {
        ExtClearPreview(ins);
        if (!InstAlive(ins) || !_ext.TryGetValue(ins, out var rec) || rec.Textures.Count == 0) return;
        string path = InstPath(ins);
        var pi = PaintableInfo(path);
        var root = ResolveDataGo(path);
        if (pi == null || root == null) return;
        _extShader ??= new Shader { Code = ExtDecalShader };
        // every renderer GameObject of the prefab with its chain of names from the root
        var rends = new List<(GameObject go, List<GameObject> chain)>();
        var seen = new HashSet<long>();
        void Walk(GameObject g, List<GameObject> chain)
        {
            if (g == null || chain.Count > 24) return;
            g.EnsureLinks();
            var t = g.m_Transform; if (t == null || !seen.Add(t.m_PathID)) return;
            var ch = new List<GameObject>(chain) { g };
            if ((g.m_MeshRenderer != null || g.m_SkinnedMeshRenderer != null) && g.m_IsActive) rends.Add((g, ch));
            foreach (var cr in t.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, ch);
        }
        Walk(root, new List<GameObject>());
        var anim = new ExtAnim { Ins = ins, Neon = pi.Neon };
        int slots = pi.Neon ? 1 : pi.Sources.Count;   // neon: the game flips through the slots on the first source's renderers
        for (int si = 0; si < slots; si++)
        {
            var src = pi.Sources[si];
            var tex = pi.Neon ? rec.Textures.OrderBy(t => t.Slot).FirstOrDefault() : rec.Tex(si);
            if (tex == null || tex.Frames.Count == 0) continue;
            var mat = new ShaderMaterial { Shader = _extShader };
            mat.SetShaderParameter("emission", pi.Neon ? 0.6f : 0f);
            mat.SetShaderParameter("img", ExtFrameTex(tex.Frames[0]));
            List<ExtFrame> frames = tex.Frames;
            if (pi.Neon && rec.Textures.Count > 1)   // neon: the filled frames in slot order, about one a second like the game
                frames = rec.Textures.OrderBy(t => t.Slot).Select(t => { ExtFrameTex(t.Frames[0]); return new ExtFrame { Png = t.Frames[0].Png, Tex = t.Frames[0].Tex, DelayCs = 100 }; }).ToList();
            anim.Slots.Add((mat, frames));
            int made = 0;
            foreach (var (go, chain) in rends)
            {
                Renderer mr = (Renderer)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
                bool inSrc = src.All ? true : chain.Contains(src.Go) || src.Extra.Contains(mr.m_PathID);
                if (!inSrc || src.Ignore.Contains(mr.m_PathID)) continue;
                ASM mesh = null;
                if (go.m_MeshFilter != null) go.m_MeshFilter.m_Mesh.TryGet(out mesh); else go.m_SkinnedMeshRenderer?.m_Mesh.TryGet(out mesh);
                if (mesh == null || mr.m_Materials == null) continue;
                var subs = new List<int>();
                for (int k = 0; k < mesh.m_SubMeshes.Length; k++)
                {
                    var mp = mr.m_Materials[System.Math.Min(k, mr.m_Materials.Length - 1)];
                    if (mp.TryGet(out ASMMat um) && um?.m_SavedProperties?.m_TexEnvs != null && um.m_SavedProperties.m_TexEnvs.Any(kv => kv.Key == src.Prop)) subs.Add(k);
                }
                if (subs.Count == 0) continue;
                var target = ExtFindNode(ins.Node, chain, mesh);
                if (target == null) continue;
                var am = ExtOverlayMesh(mesh, subs);
                if (am == null) continue;
                var ov = new MeshInstance3D { Name = "RBDecal" + si, Mesh = am, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
                if (target is GeometryInstance3D gi) { ov.VisibilityRangeBegin = gi.VisibilityRangeBegin; ov.VisibilityRangeEnd = gi.VisibilityRangeEnd; ov.VisibilityRangeFadeMode = gi.VisibilityRangeFadeMode; }
                target.AddChild(ov);
                made++;
            }
            if (made == 0) GD.Print($"[mapext] preview: no renderer with {src.Prop} for slot {si} of {System.IO.Path.GetFileName(path)}");
        }
        if (anim.Slots.Any(s => s.frames.Count > 1)) _extAnims.Add(anim);
    }

    // The Godot node built for a Unity renderer GameObject (Recurse names nodes after their GameObject; the root's own mesh is a
    // child of the instance node). Falls back to any MeshInstance3D drawing the same mesh.
    Node3D ExtFindNode(Node3D instNode, List<GameObject> chain, ASM mesh)
    {
        var all = instNode.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Where(m => m.Mesh is ArrayMesh a && a.ResourceName == (mesh.m_Name ?? "")).ToList();
        if (all.Count == 1) return all[0];
        string want = chain[^1].m_Name?.ValidateNodeName() ?? "";
        var byName = all.Where(m => m.Name == want).ToList();
        if (byName.Count >= 1) return byName[0];
        return all.FirstOrDefault();
    }

    static int _extUvForce = -1;   // inspection: DebugExtUvForce
    // Per submesh: the uv channel that maps the decal is the one spanning 0..1 (max near 1, min at or below 0 — wood signs and
    // picture frames put the face at 0..1 and the edges / back at negative uv1); uv1 wins a tie. A submesh where neither
    // channel does (a photo frame's wooden border shares the material slot) is not painted.
    static ArrayMesh ExtOverlayMesh(ASM m, List<int> subs)
    {
        int n = m.m_VertexCount;
        if (m.m_Vertices == null || n == 0 || m.m_Vertices.Length < n * 3) return null;
        var srcN = m.m_Normals; int nst = srcN != null && srcN.Length >= n * 3 ? srcN.Length / n : 0;
        var verts = new List<Vector3>(); var norms = new List<Vector3>(); var uvOut = new List<Vector2>(); var idx = new List<int>();
        var remap = new Dictionary<(int, int), int>();
        int cursor = 0;
        for (int k = 0; k < m.m_SubMeshes.Length; k++)
        {
            var sm = m.m_SubMeshes[k];
            int count = (int)sm.indexCount, at = cursor;
            cursor += count;
            if (!subs.Contains(k) || at + count > m.m_Indices.Count) continue;
            var tri = new List<int>(count);
            for (int i = 0; i + 2 < count; i += 3)
            {
                int a = (int)m.m_Indices[at + i] + (int)sm.baseVertex, b = (int)m.m_Indices[at + i + 1] + (int)sm.baseVertex, c = (int)m.m_Indices[at + i + 2] + (int)sm.baseVertex;
                if ((uint)a < n && (uint)b < n && (uint)c < n) { tri.Add(a); tri.Add(b); tri.Add(c); }
            }
            bool Valid(float[] uv)
            {
                if (uv == null || uv.Length < n * 2 || tri.Count == 0) return false;
                float a = 1e9f, b = 1e9f, c = -1e9f, d = -1e9f;
                foreach (int v in tri) { a = Mathf.Min(a, uv[v * 2]); b = Mathf.Min(b, uv[v * 2 + 1]); c = Mathf.Max(c, uv[v * 2]); d = Mathf.Max(d, uv[v * 2 + 1]); }
                return a <= 0.1f && b <= 0.1f && c >= 0.9f && c <= 1.06f && d >= 0.9f && d <= 1.06f;
            }
            int ch = _extUvForce >= 0 ? _extUvForce : Valid(m.m_UV1) ? 1 : Valid(m.m_UV0) ? 0 : -1;
            var uvs = ch == 1 ? m.m_UV1 : ch == 0 ? m.m_UV0 : null;
            if (uvs == null || uvs.Length < n * 2) continue;
            foreach (int v in tri)
            {
                if (!remap.TryGetValue((v, ch), out int nv))
                {
                    nv = verts.Count; remap[(v, ch)] = nv;
                    var nrm = nst > 0 ? new Vector3(srcN[v * nst], srcN[v * nst + 1], -srcN[v * nst + 2]).Normalized() : Vector3.Zero;
                    verts.Add(new Vector3(m.m_Vertices[v * 3], m.m_Vertices[v * 3 + 1], -m.m_Vertices[v * 3 + 2]) + nrm * 0.0025f);   // lift off the surface: no z-fight
                    norms.Add(nrm == Vector3.Zero ? Vector3.Up : nrm);
                    uvOut.Add(new Vector2(uvs[v * 2], uvs[v * 2 + 1]));
                }
                idx.Add(nv);
            }
        }
        if (idx.Count == 0) return null;
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arr[(int)Mesh.ArrayType.TexUV] = uvOut.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh { ResourceName = "RBDecal_" + m.m_Name };
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    // ---------------------------------------------------------------- tick (Main._Process): GIF frames, lost overlays, window
    float _extCheckT;
    void MapExtTick(float dt)
    {
        BoatFloatTick(dt);   // BoatPlanner.cs: floating preview
        foreach (var a in _extAnims)
        {
            if (!InstAlive(a.Ins)) continue;
            a.T += dt;
            foreach (var (mat, frames) in a.Slots)
            {
                if (frames.Count < 2) continue;
                int fi = a.Frame % frames.Count;
                float d = Mathf.Max(frames[fi].DelayCs, 2) / 100f;
                if (a.T < d) continue;
                a.T -= d; if (a.T > 1f) a.T = 0f;
                a.Frame = (a.Frame + 1) % frames.Count;
                mat.SetShaderParameter("img", ExtFrameTex(frames[a.Frame]));
            }
        }
        _extCheckT += dt;
        if (_extCheckT > 1.5f)
        {
            _extCheckT = 0f;
            foreach (var (ins, rec) in _ext)   // a rebuilt instance (biome / LOD refresh) lost its overlay
                if (rec.Textures.Count > 0 && InstAlive(ins) && !_extNoOverlay.Contains(ins) && ins.Node.FindChild("RBDecal*", true, false) == null && PaintableInfo(InstPath(ins)) != null)
                {
                    ExtApplyPreview(ins);
                    if (ins.Node.FindChild("RBDecal*", true, false) == null) _extNoOverlay.Add(ins);
                    break;
                }
        }
        ExtWinTick();
    }
}
