using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Map Data window, the reading side. Every data blob
// in the open map — terrain maps, prefabs, paths, other map editors' blobs (building blocks, IO, vending / loot profiles,
// NPC / vehicle spawns, ocean / APC / anchor paths, password, custom topology, custom monuments) and the editor's own
// "rustbuilddata" (sign images, skins, entity scale, camera paths) — is listed with its size and turned into rows.
// Source = the WorldData last opened or saved (MapDataSaved hook in SaveTo): what the file holds, read independently of the
// editors that use the blobs (nothing here writes map data). Rows link back to live instances by prefab id + position.
public partial class Main
{
    sealed class MdBlob
    {
        public string Key, Title, Group, Kind, Desc; public MapData Map; public long Size; public string SizeText;
        public MdBlob Parent; public List<MdBlob> Subs = new(); public object Cache; public List<MapData> Maps = new();
        public byte[] Data => Map?.data;
    }
    sealed class MdRow
    {
        public string[] Cells; public List<MdRow> Kids; public System.Action Go; public string Tip;
        public List<string> ImgB64; public List<int> Delays; public string ImgName; public Texture2D Thumb;
        public int Remove;            // 1 = sign image (Slot), 2 = skin: removable from the editor's entity
        public uint Id; public Vector3 UPos; public int Slot;
        string _lc;
        public string Lower => _lc ??= string.Join(" ", Cells).ToLowerInvariant();
    }
    sealed class MdView { public string[] Cols; public List<MdRow> Rows = new(); public string Summary = ""; public int RemoveKinds; public bool Images; public int Total => Rows.Count; }

    static readonly string[] MdTerrainNames = { "terrain", "height", "splat", "biome", "alpha", "topology", "water" };
    static readonly Dictionary<string, string> MdEntityIds = new()
    {
        ["ioentitydata"] = "IO entities and wires", ["vendingdata"] = "Vending profiles", ["lootcontainerdata"] = "Loot profiles",
        ["npcspawnpoints"] = "NPC spawners", ["vehiclespawnpoints"] = "Vehicle spawns", ["oceanpathpoints"] = "Ocean path",
        ["bradleypathpoints"] = "APC paths", ["anchorpaths"] = "Path anchors",
        ["buildingblocks"] = "Building blocks",
    };
    const string MdGrpRust = "Rust map", MdGrpOther = "Other map editors' data", MdGrpOwn = "Rust Build data", MdGrpUnknown = "Unknown data";

    WorldData _mdSaved, _mdSavedFor; string _mdSavedPath; System.DateTime _mdSavedAt;
    Dictionary<(int, int, int), List<Inst>> _mdGrid;

    // Hook (SaveTo, after WorldFile.Save): the saved world becomes the window's source.
    void MapDataSaved(WorldData saved, string path)
    {
        _mdSaved = saved; _mdSavedFor = _world; _mdSavedPath = path; _mdSavedAt = System.DateTime.Now;
        if (_mdWin != null && _mdWin.Visible) Callable.From(() => MdRefresh(true)).CallDeferred();
    }
    WorldData MdSource => _mdSaved != null && ReferenceEquals(_mdSavedFor, _world) ? _mdSaved : _world;

    static string MdSize(long b) => b < 1024 ? $"{b} B" : b < 1024 * 1024 ? $"{b / 1024.0:0.#} KB" : $"{b / (1024.0 * 1024.0):0.##} MB";
    static string MdName(string path) => string.IsNullOrEmpty(path) ? "?" : System.IO.Path.GetFileNameWithoutExtension(path);
    static string MdPos(float x, float y, float z) => $"{x:0.#}, {y:0.#}, {z:0.#}";
    static bool MdGzip(byte[] d) => d != null && d.Length > 2 && d[0] == 0x1F && d[1] == 0x8B;
    static string MdText(byte[] d)
    {
        if (d == null || d.Length == 0) return null;
        int n = System.Math.Min(d.Length, 4096), bad = 0;
        for (int i = 0; i < n; i++) { byte b = d[i]; if (b < 9 || (b > 13 && b < 32)) bad++; }
        if (bad > n / 50) return null;
        return System.Text.Encoding.UTF8.GetString(d).TrimStart('﻿');
    }
    static XDocument MdXml(byte[] d) { var t = MdText(d); if (t == null || !t.TrimStart().StartsWith("<")) return null; try { return XDocument.Parse(t); } catch { return null; } }
    static XElement El(XElement e, params string[] path) { foreach (var p in path) { e = e?.Element(p); if (e == null) return null; } return e; }
    static Vector3 MdVec(XElement e) => e == null ? Vector3.Zero : new Vector3(ParseF(e.Element("x")?.Value), ParseF(e.Element("y")?.Value), ParseF(e.Element("z")?.Value));

    // ---------------------------------------------------------------- blob list
    List<MdBlob> MdScan(WorldData w, int count)
    {
        var list = new List<MdBlob>();
        if (w == null) return list;
        list.Add(new MdBlob { Key = "#prefabs", Title = "Prefabs", Group = MdGrpRust, Kind = "prefabs", SizeText = $"{w.prefabs?.Count ?? 0:N0}", Desc = "Everything placed on the map (monuments, rocks, entities…), counted by prefab. Click a prefab to select all of it, or one of its rows to go there." });
        list.Add(new MdBlob { Key = "#paths", Title = "Paths", Group = MdGrpRust, Kind = "paths", SizeText = $"{w.paths?.Count ?? 0:N0}", Desc = "Roads, rivers, rails and power lines stored in the map. Click a path to select it." });
        foreach (var m in w.maps ?? new List<MapData>())
        {
            if (m == null || MdIsPasswordBlob(m, w, count)) continue;   // ViewOptions.cs: the password is only for File ▸ Map Password
            var b = new MdBlob { Map = m, Size = m.data?.LongLength ?? 0 };
            b.SizeText = MdSize(b.Size);
            string nm = m.name ?? "";
            string id = nm.Length >= 24 ? BlobCrypto.DecryptName(nm, count) : null;
            if (nm == CmBlobName || (nm != null && nm.StartsWith(CmPartPrefix, System.StringComparison.OrdinalIgnoreCase)))
            {
                var existing = list.FirstOrDefault(x => x.Kind == "cmodels");
                if (existing != null)
                {
                    existing.Maps.Add(m);
                    existing.Size += m.data?.LongLength ?? 0;
                    existing.SizeText = MdSize(existing.Size);
                    continue;
                }
                b.Maps.Add(m);
                b.Group = MdGrpOwn; b.Kind = "cmodels"; b.Title = "3D models"; b.Key = CmBlobName;
            }
            else if (System.Array.IndexOf(MdTerrainNames, nm) >= 0) { b.Group = MdGrpRust; b.Kind = "terrain"; b.Title = MdTerrainTitle(nm); b.Key = nm; }
            else if (nm == BlocksBlobName || id == BlocksBlobName) { b.Group = MdGrpOther; b.Kind = "buildingblocks"; b.Title = "Building blocks"; b.Key = "buildingblocks"; }
            else if (id == ExtBlobId || (id == null && MdGzip(m.data) && (ExtDecompress(m.data)?.Contains("<RustBuildData") ?? false))) { b.Group = MdGrpOwn; b.Kind = "rustbuilddata"; b.Title = "Rust Build data"; b.Key = "rustbuilddata"; }
            else if (id != null && MdEntityIds.TryGetValue(id, out var t)) { b.Group = MdGrpOther; b.Kind = id; b.Title = t; b.Key = id; }
            else if (id != null) { b.Group = MdGrpOther; b.Kind = "xml"; b.Title = id; b.Key = id; }
            else if (nm.StartsWith(CustomTopologyIO.DataPrefix)) { b.Group = MdGrpOther; b.Kind = "customtopo"; b.Title = "Custom topology: " + nm.Substring(CustomTopologyIO.DataPrefix.Length); b.Key = nm; }
            else if (nm == CustomTopologyIO.LookupName) { b.Group = MdGrpOther; b.Kind = "topolookup"; b.Title = "Custom topology names"; b.Key = nm; }
            else if (IsCustomMonumentBlob(m)) { b.Group = MdGrpOther; b.Kind = "xml"; b.Title = "Custom monument " + MdMonumentName(nm); b.Key = nm; }
            else if (nm == CmBlobName) { b.Group = MdGrpOwn; b.Kind = "cmodels"; b.Title = "3D models"; b.Key = nm; }   // CustomModels.cs
            else if (nm == ProtectedData.BlockName) PdMdBlob(b);   // ProtectedData.cs: protected prefab / entity data
            else { b.Group = MdGrpUnknown; b.Kind = "unknown"; b.Title = nm.Length > 40 ? nm.Substring(0, 37) + "…" : (nm.Length == 0 ? "(no name)" : nm); b.Key = "?" + nm; }
            int dup = list.Count(x => x.Key == b.Key || (x.Key != null && x.Key.StartsWith(b.Key + "#")));
            if (dup > 0) { b.Key += "#" + dup; b.Title += $" ({dup + 1})"; }
            list.Add(b);
        }
        foreach (var b in list) b.Desc ??= MdDesc(b);
        string[] order = { MdGrpRust, MdGrpOther, MdGrpOwn, MdGrpUnknown };
        list = list.Select((b, i) => (b, i)).OrderBy(t => System.Array.IndexOf(order, t.b.Group)).ThenBy(t => t.i).Select(t => t.b).ToList();
        var own = list.FirstOrDefault(x => x.Kind == "rustbuilddata");
        if (own != null) MdOwnSubs(own);
        foreach (var pb in list.Where(x => x.Kind == "protected")) PdMdSubs(pb);   // ProtectedData.cs
        return list;
    }
    static string MdMonumentName(string n) { var a = n.Split(new[] { ':', '\\', '/' }, System.StringSplitOptions.RemoveEmptyEntries); return a.Length >= 2 ? a[^2] : n; }
    static string MdTerrainTitle(string n) => n switch
    {
        "terrain" => "Terrain height (game copy)", "height" => "Height map", "splat" => "Ground textures (splat)", "biome" => "Biomes",
        "alpha" => "Terrain holes (alpha)", "topology" => "Topology", "water" => "Water height", _ => n,
    };
    string MdDesc(MdBlob b) => b.Kind switch
    {
        "terrain" => "Terrain data the game builds the island from.",
        "buildingblocks" => "Foundations, walls, roofs and other building blocks with their grade. Click a type to select all of them, or a block to go there.",
        "ioentitydata" => "Electrical / IO entities with their settings, and the wires between them. Click to select.",
        "vendingdata" => "Vending machine profiles: what each shop sells and for what, and which vending machines use the profile.",
        "lootcontainerdata" => "Loot profiles: respawn, refresh and amount settings, the items, and which containers use the profile.",
        "npcspawnpoints" => "NPC spawn points. Click to go there.",
        "vehiclespawnpoints" => "Vehicle spawn points. Click to go there.",
        "oceanpathpoints" => "The ocean path (cargo ship route). Click to select it.",
        "bradleypathpoints" => "APC (Bradley) patrol routes. Click to select one.",
        "anchorpaths" => "The anchor nodes of roads, rivers and rails drawn in a map editor (the saved paths are filled in between them).",
        "customtopo" => "A custom topology layer (31 flags per cell).",
        "topolookup" => "Names of the custom topology layers and their flags.",
        "xml" => "Data from another map editor, shown as it is stored.",
        "cmodels" => "Imported 3D models (glTF binary) and where they are placed, as a ZIP: manifest.json and models/<id>.glb. Rust ignores it; other programs can read it.",
        "rustbuilddata" => "Rust Build's own data: sign images, skins, entity scale and camera paths. Other map editors keep this data out of the maps they save.",
        _ => "Data this editor does not know. Shown as raw bytes.",
    };

    void MdOwnSubs(MdBlob own)
    {
        var doc = MdOwnDoc(own);
        if (doc?.Root == null) return;
        var ents = doc.Root.Elements("entity").ToList();
        int signs = ents.Sum(e => e.Element("sign")?.Elements("texture").Count() ?? 0);
        int skins = ents.Count(e => e.Element("skin") != null), scales = ents.Count(e => e.Element("scale") != null);
        int cams = doc.Root.Element("cinema")?.Elements("path").Count() ?? 0;
        void Sub(string kind, string title, int n, string desc) { if (n > 0) own.Subs.Add(new MdBlob { Key = "rustbuilddata/" + kind, Title = title, Group = MdGrpOwn, Kind = "own_" + kind, SizeText = n.ToString("N0"), Parent = own, Map = own.Map, Desc = desc }); }
        Sub("images", "Sign images", signs, "Pictures and animated GIFs on signs, neon signs, photo frames and pumpkins. Click to go to the sign; Save Image keeps a copy.");
        Sub("skins", "Skins", skins, "Workshop skin of each entity.");
        Sub("scale", "Entity scale", scales, "Entities placed at another size. The game draws entities at size 1, so the server plugin applies this scale. It is the prefab's own scale: change it in the Inspector.");
        Sub("camera", "Camera paths", cams, "Cinematic Mode camera paths. Edit them in View ▸ Cinematic Mode.");
        var other = doc.Root.Elements().Where(e => e.Name.LocalName != "entity" && e.Name.LocalName != "cinema").ToList();
        if (other.Count > 0) Sub("other", "Other", other.Count, "Other parts of this data, shown as stored.");
    }
    static XDocument MdOwnDoc(MdBlob own)
    {
        if (own.Cache is XDocument d) return d;
        try { d = XDocument.Parse(ExtDecompress(own.Data) ?? ""); } catch { d = null; }
        own.Cache = d;
        return d;
    }

    // ---------------------------------------------------------------- live instance lookup (prefab id + Unity position)
    void MdGridReset() => _mdGrid = null;
    Inst MdFindInst(uint id, Vector3 u, float tol = 0.6f)
    {
        if (_mdGrid == null)
        {
            _mdGrid = new();
            IEnumerable<Inst> all = instances.Concat(_npcProx.Select(p => p.Ins)).Concat(_vehProx.Select(p => p.Ins));
            foreach (var ins in all)
            {
                if (!InstAlive(ins)) continue;
                var q = UnityPos(ins.Node);
                var k = (Mathf.FloorToInt(q.X), Mathf.FloorToInt(q.Y), Mathf.FloorToInt(q.Z));
                if (!_mdGrid.TryGetValue(k, out var l)) _mdGrid[k] = l = new List<Inst>();
                l.Add(ins);
            }
        }
        Inst best = null; float bd = tol;
        int cx = Mathf.FloorToInt(u.X), cy = Mathf.FloorToInt(u.Y), cz = Mathf.FloorToInt(u.Z);
        for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
        {
            if (!_mdGrid.TryGetValue((cx + dx, cy + dy, cz + dz), out var l)) continue;
            foreach (var ins in l)
            {
                if (!InstAlive(ins)) continue;
                if (id != 0 && ins.Id != id && !(_idRemap.TryGetValue(id, out var nid) && nid == ins.Id)) continue;
                float d = UnityPos(ins.Node).DistanceTo(u);
                if (d < bd) { bd = d; best = ins; }
            }
        }
        return best;
    }
    static Vector3 MdGodot(Vector3 u) => new(u.X, u.Y, -u.Z);

    // select the instances (first = primary) and fly there; nothing found → fly to the stored position
    void MdGo(List<Inst> found, Vector3 fallbackU, string what)
    {
        found = found.Where(InstAlive).Distinct().ToList();
        if (found.Count == 0)
        {
            FocusEntity(MdGodot(fallbackU), 20f);
            MdStatus($"{what}: not placed in the editor (deleted, or its prefab did not load). Flew to the stored position.");
            return;
        }
        DeselectPath();
        Select(found[0]);
        for (int i = 1; i < found.Count; i++) _selection.Add(found[i]);
        var aabb = new Aabb(found[0].Node.GlobalPosition, Vector3.Zero);
        foreach (var f in found) aabb = aabb.Expand(f.Node.GlobalPosition);
        FocusEntity(aabb.GetCenter(), Mathf.Clamp(aabb.Size.Length() * 0.5f, 8f, 600f));
        MdStatus(found.Count == 1 ? $"Selected {what}." : $"Selected {found.Count:N0} × {what}.");
    }
    void MdGoOne(uint id, Vector3 u, string what) { var i = MdFindInst(id, u); MdGo(i != null ? new List<Inst> { i } : new List<Inst>(), u, what); }
    void MdGoPath(PathViz pv, string what)
    {
        if (pv == null || pv.Data?.nodes == null || pv.Data.nodes.Length == 0) { MdStatus($"{what}: not shown in the editor."); return; }
        SelectPath(pv);
        var a = new Aabb(NodeWorldPos(pv, pv.Data.nodes[0]), Vector3.Zero);
        foreach (var n in pv.Data.nodes) a = a.Expand(NodeWorldPos(pv, n));
        FocusEntity(a.GetCenter(), Mathf.Clamp(a.Size.Length() * 0.35f, 20f, 900f));
        MdStatus($"Selected {what}.");
    }

    // ---------------------------------------------------------------- views
    MdView MdBuildView(MdBlob b, WorldData w)
    {
        try
        {
            return b.Kind switch
            {
                "prefabs" => MdPrefabsView(w),
                "paths" => MdPathsView(w),
                "terrain" => MdTerrainView(b, w),
                "buildingblocks" => MdBlocksView(b),
                "ioentitydata" => MdIOView(b),
                "vendingdata" => MdVendingView(b, w),
                "lootcontainerdata" => MdLootView(b, w),
                "npcspawnpoints" => MdNpcView(b),
                "vehiclespawnpoints" => MdVehicleView(b),
                "oceanpathpoints" => MdOceanView(b),
                "bradleypathpoints" => MdApcView(b),
                "anchorpaths" => MdAnchorView(b),
                "customtopo" => MdCustomTopoView(b),
                "topolookup" => MdTopoLookupView(b),
                "rustbuilddata" => MdOwnView(b),
                "own_images" => MdOwnImagesView(b),
                "own_skins" => MdOwnSkinsView(b),
                "own_scale" => MdOwnScaleView(b),
                "own_camera" => MdOwnCameraView(b),
                "own_other" => MdOwnOtherView(b),
                "protected" or "pd_block" => PdMdView(b),   // ProtectedData.cs
                "cmodels" => CmMdView(b),   // CustomModels.cs
                _ => MdRawView(b),
            };
        }
        catch (System.Exception ex) { var v = MdRawView(b); v.Summary = "Could not read this data (" + ex.Message + "). " + v.Summary; return v; }
    }

    MdView MdPrefabsView(WorldData w)
    {
        var v = new MdView { Cols = new[] { "Prefab", "Count", "Position / category" } };
        var groups = (w.prefabs ?? new List<PrefabData>()).Where(p => p != null).GroupBy(p => p.id).OrderByDescending(g => g.Count()).ToList();
        foreach (var g in groups)
        {
            uint id = g.Key; string path = pool?.TryGet(id); string nm = path != null ? MdName(path) : $"id {id}";
            var cats = g.Select(p => p.category ?? "").Distinct().Take(3).ToList();
            var row = new MdRow { Cells = new[] { nm, g.Count().ToString("N0"), string.Join(", ", cats.Where(c => c.Length > 0)) }, Tip = path ?? $"prefab id {id} (not in the game files)", Kids = new() };
            var first = g.First();
            row.Go = () =>
            {
                var live = instances.Where(i => InstAlive(i) && i.Id == id).ToList();
                MdGo(live, MdVec3(first.position), nm);
            };
            foreach (var p in g.Take(500))
            {
                var u = MdVec3(p.position);
                row.Kids.Add(new MdRow { Cells = new[] { nm, "", MdPos(u.X, u.Y, u.Z) + (string.IsNullOrEmpty(p.category) || p.category == "Decor" ? "" : "  (" + p.category + ")") }, Go = () => MdGoOne(id, u, nm) });
            }
            if (g.Count() > 500) row.Kids.Add(new MdRow { Cells = new[] { $"… {g.Count() - 500:N0} more", "", "" } });
            v.Rows.Add(row);
        }
        int n = w.prefabs?.Count ?? 0;
        v.Summary = $"{n:N0} prefabs, {groups.Count:N0} different. Building block skins written for the game are counted too.";
        return v;
    }
    static Vector3 MdVec3(VectorData d) => d == null ? Vector3.Zero : new Vector3(d.x, d.y, d.z);

    static string MdPathType(string name)
    {
        string n = (name ?? "").ToLowerInvariant();
        return n.StartsWith("road") ? "Road" : n.StartsWith("river") ? "River" : n.StartsWith("rail") ? "Rail" : n.StartsWith("powerline") ? "Power line" : n.StartsWith("trail") ? "Trail" : "Other";
    }
    static float MdLen(IEnumerable<Vector3> pts) { float l = 0; Vector3? prev = null; foreach (var p in pts) { if (prev.HasValue) l += prev.Value.DistanceTo(p); prev = p; } return l; }

    MdView MdPathsView(WorldData w)
    {
        var v = new MdView { Cols = new[] { "Path", "Type", "Nodes", "Length", "Width" } };
        foreach (var p in w.paths ?? new List<PathData>())
        {
            if (p == null) continue;
            var pts = (p.nodes ?? new VectorData[0]).Select(MdVec3).ToList();
            string name = p.name ?? "";
            v.Rows.Add(new MdRow
            {
                Cells = new[] { name, MdPathType(name), pts.Count.ToString("N0"), $"{MdLen(pts):N0} m", $"{p.width:0.#} m" },
                Tip = $"spline={p.spline} start={p.start} end={p.end} splat={p.splat} topology={p.topology}",
                Go = () => MdGoPath(_pathVizes.FirstOrDefault(x => x.BlobKind == 0 && x.Data?.name == name), name),
            });
        }
        v.Summary = string.Join(", ", v.Rows.GroupBy(r => r.Cells[1]).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}{(g.Count() == 1 ? "" : "s")}"));
        if (v.Rows.Count == 0) v.Summary = "No paths.";
        return v;
    }

    MdView MdTerrainView(MdBlob b, WorldData w)
    {
        var v = new MdView { Cols = new[] { "Layer", "Value" } };
        var d = b.Data ?? new byte[0];
        string nm = b.Map.name;
        int ch = nm switch { "terrain" or "height" or "water" => 2, "splat" => 8, "alpha" => 1, "topology" => 4, "biome" => 0, _ => 1 };
        int res = 0;
        if (nm == "biome") { foreach (int c in new[] { 5, 4, 1 }) { int r = (int)System.Math.Round(System.Math.Sqrt(d.Length / (double)c)); if (r > 0 && r * r * c == d.Length) { res = r; ch = c; break; } } }
        else { int r = (int)System.Math.Round(System.Math.Sqrt(d.Length / (double)System.Math.Max(1, ch))); if (r > 0 && r * r * ch == d.Length) res = r; }
        if (res == 0) { v.Summary = $"{MdSize(d.Length)}, unexpected size for this layer."; return v; }
        long cells = (long)res * res;
        float cellM = w.size / (float)res;
        if (nm is "terrain" or "height" or "water")
        {
            short mn = short.MaxValue, mx = short.MinValue; double sum = 0;
            for (long i = 0; i < cells; i++) { short s = System.BitConverter.ToInt16(d, (int)(i * 2)); if (s < mn) mn = s; if (s > mx) mx = s; sum += s; }
            float H(double s) => YOff + (float)(s / 32766.0) * MaxH;
            v.Rows.Add(new MdRow { Cells = new[] { "Lowest", $"{H(mn):0.0} m" } });
            v.Rows.Add(new MdRow { Cells = new[] { "Highest", $"{H(mx):0.0} m" } });
            v.Rows.Add(new MdRow { Cells = new[] { "Average", $"{H(sum / cells):0.0} m" } });
        }
        else if (nm == "splat" || nm == "biome")
        {
            var names = nm == "splat" ? SplatLayerNames : BiomeLayerNames;
            for (int c = 0; c < ch; c++)
            {
                long s = 0; long o = c * cells;
                for (long i = 0; i < cells; i++) s += d[o + i];
                v.Rows.Add(new MdRow { Cells = new[] { c < names.Length ? names[c] : $"Layer {c}", $"{100.0 * s / (cells * 255.0):0.0} %" } });
            }
        }
        else if (nm == "alpha")
        {
            long holes = 0; for (long i = 0; i < cells; i++) if (d[i] < 128) holes++;
            v.Rows.Add(new MdRow { Cells = new[] { "Holes", $"{holes:N0} cells ({100.0 * holes / cells:0.###} %)" } });
        }
        else if (nm == "topology") MdTopoRows(v, d, cells, TopologyLayerNames);
        v.Summary = $"{res:N0} × {res:N0} cells ({cellM:0.##} m each), {(ch == 1 ? "1 value" : ch + (nm is "terrain" or "height" or "water" ? " bytes" : " layers"))} per cell, {MdSize(d.Length)}.";
        return v;
    }
    static void MdTopoRows(MdView v, byte[] d, long cells, string[] names)
    {
        var cnt = new long[32];
        for (long i = 0; i < cells; i++) { int t = System.BitConverter.ToInt32(d, (int)(i * 4)); while (t != 0) { int bit = System.Numerics.BitOperations.TrailingZeroCount(t); cnt[bit]++; t &= t - 1; } }
        for (int k = 0; k < 32; k++)
            if (cnt[k] > 0) v.Rows.Add(new MdRow { Cells = new[] { k < names.Length && !string.IsNullOrEmpty(names[k]) ? names[k] : $"Flag {k}", $"{100.0 * cnt[k] / cells:0.##} %" } });
        if (v.Rows.Count == 0) v.Rows.Add(new MdRow { Cells = new[] { "(empty)", "no flags set" } });
    }

    MdView MdBlocksView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Block", "Grade", "Position" } };
        var list = ParseBlocksXml(b.Data);
        var byGrade = new int[GradeNames.Length + 1];
        foreach (var g in list.GroupBy(x => x.pd.id).OrderByDescending(g => g.Count()))
        {
            uint id = g.Key; string path = pool?.TryGet(_idRemap.TryGetValue(id, out var nid) ? nid : id); string nm = path != null ? MdName(path) : $"id {id}";
            var grades = g.GroupBy(x => x.grade).OrderBy(x => x.Key).Select(x => $"{MdGradeName(x.Key)} {x.Count()}");
            var row = new MdRow { Cells = new[] { nm, string.Join(", ", grades), $"{g.Count():N0} block{(g.Count() == 1 ? "" : "s")}" }, Tip = path, Kids = new() };
            var items = g.ToList();
            row.Go = () => MdGo(items.Select(x => MdFindInst(id, MdVec3(x.pd.position))).Where(x => x != null).ToList(), MdVec3(items[0].pd.position), nm);
            foreach (var x in items.Take(2000))
            {
                var u = MdVec3(x.pd.position); string cat = x.pd.category;
                row.Kids.Add(new MdRow { Cells = new[] { nm, MdGradeName(x.grade), MdPos(u.X, u.Y, u.Z) + (string.IsNullOrEmpty(cat) || cat == "Decor" ? "" : "  (" + cat + ")") }, Go = () => MdGoOne(id, u, nm) });
            }
            if (items.Count > 2000) row.Kids.Add(new MdRow { Cells = new[] { $"… {items.Count - 2000:N0} more", "", "" } });
            v.Rows.Add(row);
        }
        foreach (var x in list) byGrade[System.Math.Clamp(x.grade, 0, GradeNames.Length)]++;
        v.Summary = $"{list.Count:N0} building blocks: " + string.Join(", ", Enumerable.Range(0, GradeNames.Length).Where(i => byGrade[i] > 0).Select(i => $"{byGrade[i]:N0} {GradeNames[i]}")) + (byGrade[GradeNames.Length] > 0 ? $", {byGrade[GradeNames.Length]} other" : "") + ".";
        if (list.Count == 0) v.Summary = "No building blocks (the map editor wrote an empty list).";
        return v;
    }
    static string MdGradeName(int g) => g >= 0 && g < GradeNames.Length ? GradeNames[g] : $"grade {g}";

    MdView MdIOView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Entity", "Wires / setting", "Position" } };
        var doc = MdXml(b.Data);
        var ents = doc?.Root?.Element("entities")?.Elements("SerializedIOEntity").ToList() ?? new List<XElement>();
        int wires = 0;
        string[] skip = { "fullPath", "position", "inputs", "outputs" };
        foreach (var e in ents)
        {
            string path = e.Element("fullPath")?.Value ?? ""; string nm = MdName(path); var u = MdVec(e.Element("position"));
            var outs = e.Element("outputs")?.Elements("SerializedConnectionData").Select((c, i) => (c, i)).Where(t => !string.IsNullOrEmpty(t.c.Element("fullPath")?.Value)).ToList() ?? new();
            int ins = e.Element("inputs")?.Elements("SerializedConnectionData").Count(c => !string.IsNullOrEmpty(c.Element("fullPath")?.Value)) ?? 0;
            uint id = pool?.TryGetId(path) ?? 0;
            var row = new MdRow { Cells = new[] { nm, $"{ins} in, {outs.Count} out", MdPos(u.X, u.Y, u.Z) }, Tip = path, Kids = new(), Go = () => MdGoOne(id, u, nm) };
            foreach (var (c, i) in outs)
            {
                string tp = c.Element("fullPath").Value; var tu = MdVec(c.Element("position")); int slot = ParseInt(c.Element("connectedTo")?.Value);
                uint tid = pool?.TryGetId(tp) ?? 0; string tn = MdName(tp);
                row.Kids.Add(new MdRow { Cells = new[] { $"output {i} → {tn}", $"input {slot}{MdWireType(ParseInt(c.Element("type")?.Value))}", MdPos(tu.X, tu.Y, tu.Z) }, Go = () => MdGoOne(tid, tu, tn) });
                wires++;
            }
            foreach (var s in e.Elements().Where(x => System.Array.IndexOf(skip, x.Name.LocalName) < 0 && !x.HasElements && x.Value != "" && x.Value != "0" && x.Value != "false"))
                row.Kids.Add(new MdRow { Cells = new[] { "setting", $"{s.Name.LocalName} = {s.Value}", "" } });
            v.Rows.Add(row);
        }
        v.Summary = $"{ents.Count:N0} IO entities, {wires:N0} wires.";
        return v;
    }
    static string MdWireType(int t) => t switch { 1 => " (water)", 2 => " (power)", 3 => " (generic)", 4 => " (industrial)", _ => "" };

    // profile name → placed prefabs whose category names it (":::name")
    static Dictionary<string, List<PrefabData>> MdProfileUsers(WorldData w)
    {
        var d = new Dictionary<string, List<PrefabData>>();
        foreach (var p in w.prefabs ?? new List<PrefabData>())
        {
            if (p?.category == null || !p.category.Contains(':')) continue;
            string prof = CategoryProfile(p.category);
            if (prof.Length == 0) continue;
            if (!d.TryGetValue(prof, out var l)) d[prof] = l = new List<PrefabData>();
            l.Add(p);
        }
        return d;
    }
    void MdUserRows(MdRow row, List<PrefabData> users)
    {
        if (users == null) return;
        var all = users.ToList();
        foreach (var p in all.Take(500))
        {
            var u = MdVec3(p.position); uint id = p.id; string nm = MdName(pool?.TryGet(id));
            row.Kids.Add(new MdRow { Cells = new[] { "used by " + nm, "", MdPos(u.X, u.Y, u.Z) }, Go = () => MdGoOne(id, u, nm) });
        }
        var prevGo = row.Go;
        row.Go = () =>
        {
            var live = all.Select(p => MdFindInst(p.id, MdVec3(p.position))).Where(x => x != null).ToList();
            if (live.Count > 0) MdGo(live, MdVec3(all[0].position), "what uses " + row.Cells[0]); else prevGo?.Invoke();
        };
    }

    MdView MdVendingView(MdBlob b, WorldData w)
    {
        var v = new MdView { Cols = new[] { "Shop / item", "For", "Used by / weight" } };
        var doc = MdXml(b.Data); var users = MdProfileUsers(w);
        int items = 0;
        foreach (var c in doc?.Root?.Element("entities")?.Elements("VendingContainerData") ?? Enumerable.Empty<XElement>())
        {
            string fn = c.Element("filename")?.Value ?? "";
            var its = c.Element("items")?.Elements("VendingItemData").ToList() ?? new();
            users.TryGetValue(fn, out var us);
            var row = new MdRow { Cells = new[] { fn, $"{its.Count} item{(its.Count == 1 ? "" : "s")}", $"{us?.Count ?? 0} vending machine{(us?.Count == 1 ? "" : "s")}" }, Kids = new() };
            foreach (var it in its)
            {
                string Sell() => $"{ParseInt(it.Element("sellItemAmount")?.Value)} × {ItemName(it.Element("sellItemShortname")?.Value)}{(ParseBool(it.Element("sellItemBlueprint")?.Value) ? " (blueprint)" : "")}";
                string Cost() => $"{ParseInt(it.Element("currencyItemAmount")?.Value)} × {ItemName(it.Element("currencyItemShortname")?.Value)}{(ParseBool(it.Element("currencyItemBlueprint")?.Value) ? " (blueprint)" : "")}";
                row.Kids.Add(new MdRow { Cells = new[] { "sells " + Sell(), Cost(), "weight " + ParseInt(it.Element("weight")?.Value) }, Tip = it.Element("sellItemShortname")?.Value });
                items++;
            }
            MdUserRows(row, us);
            if (us == null) row.Go = () => MdStatus($"No vending machine on the map uses '{fn}'.");
            v.Rows.Add(row);
        }
        v.Summary = $"{v.Rows.Count} vending profile{(v.Rows.Count == 1 ? "" : "s")}, {items} item{(items == 1 ? "" : "s")} for sale. Click a profile to select the vending machines that use it.";
        return v;
    }

    MdView MdLootView(MdBlob b, WorldData w)
    {
        var v = new MdView { Cols = new[] { "Profile / item", "Amount", "Used by / settings" } };
        var doc = MdXml(b.Data); var users = MdProfileUsers(w);
        foreach (var c in doc?.Root?.Element("entities")?.Elements("LootableContainerData") ?? Enumerable.Empty<XElement>())
        {
            string fn = c.Element("filename")?.Value ?? "";
            string R(string a) => $"{ParseInt(c.Element(a + "Min")?.Value, 1)}–{ParseInt(c.Element(a + "Max")?.Value, 1)}";
            var its = c.Element("items")?.Elements("LootableItemData").ToList() ?? new();
            users.TryGetValue(fn, out var us);
            var row = new MdRow { Cells = new[] { fn, $"{its.Count} item{(its.Count == 1 ? "" : "s")}, spawns {R("spawnAmount")}", $"{us?.Count ?? 0} container{(us?.Count == 1 ? "" : "s")}; respawn {R("respawnRate")}, refresh {R("refreshRate")}" }, Kids = new() };
            foreach (var it in its)
                row.Kids.Add(new MdRow { Cells = new[] { ItemName(it.Element("shortname")?.Value) + (ParseBool(it.Element("blueprint")?.Value) ? " (blueprint)" : ""), $"{ParseInt(it.Element("minimum")?.Value, 1)}–{ParseInt(it.Element("maximum")?.Value, 1)}", "" }, Tip = it.Element("shortname")?.Value });
            MdUserRows(row, us);
            if (us == null) row.Go = () => MdStatus($"No container on the map uses '{fn}'.");
            v.Rows.Add(row);
        }
        v.Summary = $"{v.Rows.Count} loot profile{(v.Rows.Count == 1 ? "" : "s")}. Click a profile to select the containers that use it.";
        return v;
    }

    MdView MdNpcView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "NPC", "Respawn", "Position" } };
        foreach (var s in MdXml(b.Data)?.Root?.Element("npcSpawners")?.Elements("SerializedNPCSpawner") ?? Enumerable.Empty<XElement>())
        {
            int t = ParseInt(s.Element("npcType")?.Value); var u = MdVec(s.Element("position"));
            string nm = t >= 0 && t < NpcTypeNames.Length ? NpcTypeNames[t] : $"type {t}";
            v.Rows.Add(new MdRow { Cells = new[] { nm, $"{ParseInt(s.Element("respawnMin")?.Value)}–{ParseInt(s.Element("respawnMax")?.Value)} s", MdPos(u.X, u.Y, u.Z) }, Go = () => MdGoOne(0, u, "NPC spawner") });
        }
        v.Summary = $"{v.Rows.Count} NPC spawner{(v.Rows.Count == 1 ? "" : "s")}.";
        return v;
    }

    MdView MdVehicleView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Vehicle", "Rotation", "Position" } };
        foreach (var p in MdXml(b.Data)?.Root?.Element("vehicles")?.Elements("PrefabData") ?? Enumerable.Empty<XElement>())
        {
            uint id = ParseUint(p.Element("id")?.Value); var u = MdVec(p.Element("position")); var r = MdVec(p.Element("rotation"));
            string nm = MdName(pool?.TryGet(id));
            v.Rows.Add(new MdRow { Cells = new[] { nm, MdPos(r.X, r.Y, r.Z), MdPos(u.X, u.Y, u.Z) }, Go = () => MdGoOne(0, u, nm) });
        }
        v.Summary = $"{v.Rows.Count} vehicle spawn{(v.Rows.Count == 1 ? "" : "s")}.";
        return v;
    }

    MdView MdOceanView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Path", "Nodes", "Length" } };
        var pts = MdXml(b.Data)?.Root?.Element("vectorData")?.Elements("VectorData").Select(MdVec).ToList() ?? new();
        v.Rows.Add(new MdRow { Cells = new[] { "Ocean path", pts.Count.ToString("N0"), $"{MdLen(pts):N0} m" }, Go = () => MdGoPath(_oceanViz, "the ocean path") });
        v.Summary = "The cargo ship sails along this path.";
        return v;
    }

    MdView MdApcView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Path", "Nodes", "Length / interest nodes" } };
        int ix = 0;
        foreach (var p in MdXml(b.Data)?.Root?.Element("paths")?.Elements("SerializedAPCPath") ?? Enumerable.Empty<XElement>())
        {
            var pts = p.Element("nodes")?.Elements("VectorData").Select(MdVec).ToList() ?? new();
            int interest = p.Element("interestNodes")?.Elements().Count() ?? 0;
            int k = ix++;
            v.Rows.Add(new MdRow { Cells = new[] { $"APC path {k}", pts.Count.ToString("N0"), $"{MdLen(pts):N0} m, {interest} interest node{(interest == 1 ? "" : "s")}" }, Go = () => MdGoPath(_apcVizes.FirstOrDefault(x => x.ApcIndex == k), $"APC path {k}") });
        }
        v.Summary = $"{v.Rows.Count} APC path{(v.Rows.Count == 1 ? "" : "s")}.";
        return v;
    }

    MdView MdAnchorView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Path", "Anchors", "Length" } };
        foreach (var p in MdXml(b.Data)?.Root?.Element("paths")?.Elements("AnchoredPath") ?? Enumerable.Empty<XElement>())
        {
            string name = p.Element("name")?.Value ?? "";
            var an = p.Element("nodes")?.Elements("AnchoredNode").ToList() ?? new();
            var nodes = an.Select(n => MdVec(n.Element("anchorPosition"))).ToList();
            int curved = an.Count(n => n.Element("mode")?.Value is string md && md != "0");
            v.Rows.Add(new MdRow { Cells = new[] { name, nodes.Count.ToString("N0") + (curved > 0 ? $" ({curved} curved)" : ""), $"{MdLen(nodes):N0} m" }, Go = () => MdGoPath(_pathVizes.FirstOrDefault(x => x.BlobKind == 0 && x.Data?.name == name), name) });
        }
        v.Summary = $"Anchors of {v.Rows.Count} path{(v.Rows.Count == 1 ? "" : "s")}.";
        return v;
    }

    MdView MdCustomTopoView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Flag", "Coverage" } };
        var d = b.Data ?? new byte[0];
        int res = (int)System.Math.Round(System.Math.Sqrt(d.Length / 4.0));
        if (res <= 0 || res * res * 4 != d.Length) { v.Summary = $"{MdSize(d.Length)}, unexpected size."; return v; }
        string name = b.Map.name.Substring(CustomTopologyIO.DataPrefix.Length);
        var lookup = CustomTopologyIO.DeserializeLookup(MdSource?.maps?.FirstOrDefault(m => m.name == CustomTopologyIO.LookupName)?.data);
        var names = lookup?.FirstOrDefault(l => l.name == name)?.layers ?? TopologyLayerNames;
        MdTopoRows(v, d, (long)res * res, names);
        v.Summary = $"{res:N0} × {res:N0} cells, {MdSize(d.Length)}.";
        return v;
    }
    MdView MdTopoLookupView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Layer", "Flag names" } };
        foreach (var l in CustomTopologyIO.DeserializeLookup(b.Data) ?? new List<LayerLookup>())
        {
            var row = new MdRow { Cells = new[] { l.name ?? "", $"{l.layers?.Length ?? 0} names" }, Kids = new() };
            for (int i = 0; i < (l.layers?.Length ?? 0); i++) row.Kids.Add(new MdRow { Cells = new[] { $"flag {i}", l.layers[i] ?? "" } });
            v.Rows.Add(row);
        }
        v.Summary = $"{v.Rows.Count} custom topology layer name set{(v.Rows.Count == 1 ? "" : "s")}.";
        return v;
    }

    // ---------------------------------------------------------------- Rust Build data
    MdView MdOwnView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Part", "Count" }, RemoveKinds = 3 };
        var doc = MdOwnDoc(b);
        if (doc?.Root == null) { var r = MdRawView(b); r.Summary = "This data could not be read. " + r.Summary; return r; }
        foreach (var s in b.Subs) { var sub = s; v.Rows.Add(new MdRow { Cells = new[] { s.Title, s.SizeText }, Go = () => MdSelectBlob(sub.Key) }); }
        long xml = System.Text.Encoding.UTF8.GetByteCount(ExtDecompress(b.Data) ?? "");
        v.Summary = $"Version {doc.Root.Attribute("version")?.Value ?? "?"}, {doc.Root.Elements("entity").Count():N0} entity records, saved for {doc.Root.Attribute("prefabCount")?.Value ?? "?"} prefabs. {MdSize(b.Size)} compressed, {MdSize(xml)} unpacked.";
        return v;
    }
    IEnumerable<(XElement e, uint id, Vector3 u, string path)> MdOwnEntities(MdBlob b)
    {
        var doc = MdOwnDoc(b.Parent ?? b);
        foreach (var e in doc?.Root?.Elements("entity") ?? Enumerable.Empty<XElement>())
            yield return (e, uint.TryParse((string)e.Attribute("id"), out var id) ? id : 0, new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), PF(e.Attribute("z"))), (string)e.Attribute("prefab") ?? pool?.TryGet(id) ?? "");
    }
    // what the editor holds now for the record's entity (the file shows the last save)
    string MdEditorState(uint id, Vector3 u, System.Func<ExtRec, Inst, bool> same)
    {
        var ins = MdFindInst(id, u);
        if (ins == null) return "not placed";
        _ext.TryGetValue(ins, out var rec);
        return same(rec, ins) ? "as saved" : "changed / removed";
    }

    MdView MdOwnImagesView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Entity", "Image", "Size", "Editor", "Position" }, Images = true, RemoveKinds = 1 };
        long bytes = 0;
        foreach (var (e, id, u, path) in MdOwnEntities(b))
        {
            var sign = e.Element("sign");
            if (sign == null) continue;
            string nm = MdName(path);
            foreach (var t in sign.Elements("texture"))
            {
                int slot = (int)PF(t.Attribute("slot"));
                var frames = t.Elements("frame").ToList();
                long sz = frames.Sum(f => (long)(f.Value.Trim().Length * 3 / 4));
                bytes += sz;
                string src = (string)t.Attribute("source") ?? "";
                int nf = frames.Count;
                string st = MdEditorState(id, u, (r, _) => r?.Tex(slot) is ExtTexture x && x.Frames.Count == nf && System.Math.Abs(x.Bytes - sz) <= 3 * nf);
                v.Rows.Add(new MdRow
                {
                    Cells = new[] { nm + (sign.Attribute("slots")?.Value is string sl && sl != "1" ? $" #{slot + 1}" : ""), (src.Length > 0 ? src : "image") + (nf > 1 ? $" ({nf} frames)" : ""), $"{t.Attribute("width")?.Value}×{t.Attribute("height")?.Value}, {MdSize(sz)}", st, MdPos(u.X, u.Y, u.Z) },
                    Tip = $"{path}\nfit: {(string)t.Attribute("fit")}", ImgB64 = frames.Select(f => f.Value.Trim()).ToList(), Delays = frames.Select(f => (int)PF(f.Attribute("delay"), 10)).ToList(),
                    ImgName = $"{nm}_{slot}" + (src.Length > 0 ? "_" + System.IO.Path.GetFileNameWithoutExtension(src) : ""),
                    Remove = 1, Id = id, UPos = u, Slot = slot, Go = () => MdGoOne(id, u, nm),
                });
            }
        }
        v.Summary = $"{v.Rows.Count:N0} image{(v.Rows.Count == 1 ? "" : "s")} on {v.Rows.Select(r => (r.Id, r.UPos)).Distinct().Count():N0} entities, {MdSize(bytes)}. \"Editor\" compares with the open map: save to update this list.";
        return v;
    }
    MdView MdOwnSkinsView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Entity", "Skin ID", "Editor", "Position" }, RemoveKinds = 2 };
        foreach (var (e, id, u, path) in MdOwnEntities(b))
        {
            var sk = e.Element("skin"); if (sk == null) continue;
            ulong skin = ulong.TryParse(sk.Value, out var s) ? s : 0; string nm = MdName(path);
            v.Rows.Add(new MdRow { Cells = new[] { nm, skin.ToString(), MdEditorState(id, u, (r, _) => r != null && r.Skin == skin), MdPos(u.X, u.Y, u.Z) }, Tip = path, Remove = 2, Id = id, UPos = u, Go = () => MdGoOne(id, u, nm) });
        }
        v.Summary = $"{v.Rows.Count:N0} skinned entit{(v.Rows.Count == 1 ? "y" : "ies")}.";
        return v;
    }
    MdView MdOwnScaleView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Entity", "Scale", "Editor", "Position" } };
        foreach (var (e, id, u, path) in MdOwnEntities(b))
        {
            var sc = e.Element("scale"); if (sc == null) continue;
            var s = new Vector3(PF(sc.Attribute("x"), 1), PF(sc.Attribute("y"), 1), PF(sc.Attribute("z"), 1)); string nm = MdName(path);
            string st = MdEditorState(id, u, (_, ins) => { var b2 = ins.Node.GlobalTransform.Basis; return new Vector3(b2.X.Length(), b2.Y.Length(), b2.Z.Length()).DistanceTo(s) < 1e-3f; });
            v.Rows.Add(new MdRow { Cells = new[] { nm, s.X == s.Y && s.Y == s.Z ? $"{s.X:0.###}" : $"{s.X:0.###}, {s.Y:0.###}, {s.Z:0.###}", st, MdPos(u.X, u.Y, u.Z) }, Tip = path, Go = () => MdGoOne(id, u, nm) });
        }
        v.Summary = $"{v.Rows.Count:N0} scaled entit{(v.Rows.Count == 1 ? "y" : "ies")}.";
        return v;
    }
    MdView MdOwnCameraView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Camera path", "Nodes", "Settings" } };
        foreach (var p in MdOwnDoc(b.Parent)?.Root?.Element("cinema")?.Elements("path") ?? Enumerable.Empty<XElement>())
            v.Rows.Add(new MdRow { Cells = new[] { (string)p.Attribute("name") ?? "", p.Elements("node").Count().ToString(), $"speed {(string)p.Attribute("speed")}, fov {(string)p.Attribute("fov")}{((string)p.Attribute("loop") == "1" ? ", loops" : "")}" }, Go = () => { if (_cinWin?.Visible != true) ToggleCinemaWindow(); } });
        v.Summary = $"{v.Rows.Count} camera path{(v.Rows.Count == 1 ? "" : "s")}. Click to open Cinematic Mode.";
        return v;
    }
    MdView MdOwnOtherView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Element", "Value" } };
        int budget = 20000;
        foreach (var e in MdOwnDoc(b.Parent)?.Root?.Elements().Where(e => e.Name.LocalName != "entity" && e.Name.LocalName != "cinema") ?? Enumerable.Empty<XElement>())
            v.Rows.Add(MdXmlRow(e, ref budget));
        return v;
    }

    // ---------------------------------------------------------------- generic: XML tree / text / hex
    static MdRow MdXmlRow(XElement e, ref int budget)
    {
        budget--;
        string attrs = string.Join(" ", e.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => $"{a.Name.LocalName}={a.Value}"));
        if (attrs.Length > 200) attrs = attrs.Substring(0, 200) + "…";
        string val = e.HasElements ? $"{e.Elements().Count()} item{(e.Elements().Count() == 1 ? "" : "s")}" : e.Value.Length > 200 ? e.Value.Substring(0, 200) + $"… ({e.Value.Length:N0} characters)" : e.Value;
        var row = new MdRow { Cells = new[] { e.Name.LocalName, (attrs.Length > 0 ? attrs + "  " : "") + val } };
        if (e.HasElements)
        {
            row.Kids = new();
            foreach (var c in e.Elements())
            {
                if (budget <= 0) { row.Kids.Add(new MdRow { Cells = new[] { "…", "more not shown (use Export to see everything)" } }); break; }
                row.Kids.Add(MdXmlRow(c, ref budget));
            }
        }
        return row;
    }
    MdView MdRawView(MdBlob b)
    {
        var d = b.Data ?? new byte[0];
        byte[] body = d; string pre = "";
        if (MdGzip(d)) { try { using var gz = new System.IO.Compression.GZipStream(new System.IO.MemoryStream(d), System.IO.Compression.CompressionMode.Decompress); using var o = new System.IO.MemoryStream(); gz.CopyTo(o); body = o.ToArray(); pre = $"gzip-compressed, {MdSize(body.Length)} unpacked. "; } catch { } }
        var doc = MdXml(body);
        if (doc?.Root != null)
        {
            var v = new MdView { Cols = new[] { "Element", "Value" } };
            int budget = 20000;
            v.Rows.Add(MdXmlRow(doc.Root, ref budget));
            v.Summary = pre + $"XML data ({doc.Root.Name.LocalName}), {MdSize(d.Length)}." + (budget <= 0 ? " Large: only the first 20,000 entries are shown." : "");
            return v;
        }
        string text = MdText(body);
        if (text != null)
        {
            var v = new MdView { Cols = new[] { "Line", "Text" } };
            int i = 0;
            foreach (var line in text.Split('\n')) { if (++i > 20000) break; v.Rows.Add(new MdRow { Cells = new[] { i.ToString(), line.TrimEnd('\r') } }); }
            v.Summary = pre + $"Text, {MdSize(d.Length)}.";
            return v;
        }
        var h = new MdView { Cols = new[] { "Offset", "Bytes", "Text" } };
        int max = System.Math.Min(body.Length, 64 * 1024);
        var sb = new System.Text.StringBuilder(); var tb = new System.Text.StringBuilder();
        for (int o = 0; o < max; o += 16)
        {
            sb.Clear(); tb.Clear();
            for (int k = 0; k < 16 && o + k < body.Length; k++) { byte x = body[o + k]; sb.Append(x.ToString("X2")).Append(k == 7 ? "  " : " "); tb.Append(x >= 32 && x < 127 ? (char)x : '.'); }
            h.Rows.Add(new MdRow { Cells = new[] { o.ToString("X8"), sb.ToString(), tb.ToString() } });
        }
        h.Summary = pre + $"{MdSize(d.Length)} of binary data." + (body.Length > max ? $" The first {MdSize(max)} are shown; use Export to save all of it." : "");
        return h;
    }
}
