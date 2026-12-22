using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.MapIO;

namespace RustBuild;

// Opens the other editor's project files (picked with the "All files" filter of File > Open; never offered anywhere).
// File = LZ4 chunks (Lz4NetFraming, no header) of the same container a map carries as its protected data block, plus:
//   terrainScene   protobuf { repeated layer = 1 }, layer { 1 name, 2 ?, 3 ?, 4 float, 5 height, 6 splat, 7 biome,
//                  8 topology, 9 alpha } with the map blobs' encodings (first layer holding a map wins; water: field 10 when
//                  its size fits, else flat 0 like an empty map).
//   prefabrecords  prefab dictionary for that editor only: dropped.
//   entities       scene tree; Prefab records become the map's prefab list in file order (world TRS, scale 0 = 1), records with
//                  Data become worldPrefabs records (Index / PrefabID / Position / Data); empty folders are dropped; every
//                  other record (spawners, splines, vendors…) stays in the entities block.
// Every other block goes into the map's protected data block as it is (ServerPaths, profiles, custom topology, tropical).
// A locked file asks for its password with the map password prompt; the block stays protected with it on save.
// MapFile keeps the file's path: Save asks for a .map name, nothing ever writes back to the file.
public partial class Main
{
    const string SceneTerrainBlock = "terrainScene", ScenePrefabDict = "prefabrecords";
    static bool IsScenePath(string p) => !string.IsNullOrEmpty(p) && p.EndsWith(".scene", System.StringComparison.OrdinalIgnoreCase);
    // File > Save style path (<name>_edited.map) that never points at the opened project file.
    string EditedMapPath() => IsScenePath(MapFile) ? System.IO.Path.ChangeExtension(MapFile, null) + "_edited.map" : MapFile.Replace(".map", "_edited.map");

    static ProtectedContainer SceneRead(string path)
    {
        byte[] raw;
        using (var fs = System.IO.File.OpenRead(path)) raw = Lz4NetFraming.DecompressAll(fs);
        var c = ProtectedData.Parse(raw);
        if (!ProtectedData.HasValidator(c)) throw new System.IO.InvalidDataException("no validator block");
        return c;
    }

    // Plain blocks; a locked file needs its password. Blocks are tried with the expected cipher, then the other one, then as
    // plain bytes (the other editor's rule for its own extra blocks is unknown).
    static List<ProtectedEntry> SceneDecrypt(ProtectedContainer c, string pw)
    {
        if (!ProtectedData.IsLocked(c)) return ProtectedData.Decrypt(c, null);
        if (!ProtectedData.CheckPassword(c, pw)) throw new System.Security.Cryptography.CryptographicException("wrong password");
        var r = new List<ProtectedEntry>(c.entries.Count);
        foreach (var e in c.entries)
        {
            byte[] d = null;
            bool json = ProtectedData.IsJsonBlock(e.name) || e.name == ScenePrefabDict;
            System.Func<byte[], string, byte[]>[] tries = json ? new[] { (System.Func<byte[], string, byte[]>)ProtectedData.DecryptJson, ProtectedData.DecryptBytes }
                                                               : new[] { (System.Func<byte[], string, byte[]>)ProtectedData.DecryptBytes, ProtectedData.DecryptJson };
            foreach (var t in tries) { try { d = t(e.data, pw); break; } catch { } }
            if (e.name == ProtectedData.Validator) d = System.Text.Encoding.ASCII.GetBytes(ProtectedData.Validator);
            r.Add(new ProtectedEntry { name = e.name, data = d ?? e.data });
        }
        return r;
    }

    // ---------------------------------------------------------------- protobuf walk (terrain layers)
    static IEnumerable<(int field, int wire, ulong v, int off, int len)> ScenePbFields(byte[] b, int start, int end)
    {
        int p = start;
        ulong Var() { ulong x = 0; int s = 0; while (p < end) { byte k = b[p++]; x |= (ulong)(k & 0x7f) << s; if ((k & 0x80) == 0) return x; s += 7; if (s > 63) break; } throw new System.IO.InvalidDataException("bad varint"); }
        while (p < end)
        {
            ulong key = Var(); int f = (int)(key >> 3), wt = (int)(key & 7);
            switch (wt)
            {
                case 0: yield return (f, 0, Var(), 0, 0); break;
                case 1: p += 8; yield return (f, 1, 0, p - 8, 8); break;
                case 5: p += 4; yield return (f, 5, 0, p - 4, 4); break;
                case 2: { int n = (int)Var(); if (n < 0 || p + n > end) throw new System.IO.InvalidDataException("bad length"); p += n; yield return (f, 2, 0, p - n, n); break; }
                default: throw new System.IO.InvalidDataException($"wire type {wt}");
            }
        }
    }

    sealed class SceneConversion { public WorldData World; public List<ProtectedEntry> Block; public int Layers, Records, Folders, Kept, WpRecords; public string Note = ""; }

    static SceneConversion SceneToWorld(ProtectedContainer c, List<ProtectedEntry> plain)
    {
        var cv = new SceneConversion();
        byte[] Get(string n) => plain.LastOrDefault(e => e.name == n)?.data;
        // terrain
        var tb = Get(SceneTerrainBlock) ?? throw new System.IO.InvalidDataException("no terrain");
        var got = new byte[11][];
        foreach (var L in ScenePbFields(tb, 0, tb.Length))
        {
            if (L.field != 1 || L.wire != 2) continue;
            cv.Layers++;
            foreach (var f in ScenePbFields(tb, L.off, L.off + L.len))
                if (f.wire == 2 && f.field >= 5 && f.field <= 10 && f.len > 0 && got[f.field] == null) got[f.field] = tb.AsSpan(f.off, f.len).ToArray();
        }
        byte[] height = got[5] ?? throw new System.IO.InvalidDataException("no height map");
        int hres = c.terrainRes > 0 ? (int)c.terrainRes : (int)System.Math.Round(System.Math.Sqrt(height.Length / 2.0));
        if (hres * hres * 2 != height.Length) throw new System.IO.InvalidDataException($"height map size {height.Length} for {hres}");
        int sr = c.textureRes > 0 ? (int)c.textureRes : got[9] != null ? (int)System.Math.Round(System.Math.Sqrt(got[9].Length)) : 0;
        int plane = sr * sr;
        byte[] water = got[10] != null && got[10].Length == height.Length ? got[10] : new byte[height.Length];
        byte[] splat = got[6], biome = got[7], topo = got[8], alpha = got[9];
        if (splat == null || plane == 0 || splat.Length != 8 * plane) { splat = new byte[8 * System.Math.Max(plane, 1)]; for (int i = 0; i < plane; i++) splat[4 * plane + i] = 255; cv.Note += " splat:default"; }
        if (biome == null || biome.Length % System.Math.Max(plane, 1) != 0) { biome = new byte[5 * plane]; for (int i = 0; i < plane; i++) biome[plane + i] = 255; cv.Note += " biome:default"; }
        if (topo == null || topo.Length != 4 * plane) { topo = new byte[4 * plane]; cv.Note += " topology:default"; }
        if (alpha == null || alpha.Length != plane) { alpha = FilledBytes(plane, 255); cv.Note += " alpha:default"; }
        var maps = new List<MapData>
        {
            new MapData { name = "terrain", data = height },
            new MapData { name = "height", data = height },
            new MapData { name = "splat", data = splat },
            new MapData { name = "biome", data = biome },
            new MapData { name = "topology", data = topo },
            new MapData { name = "alpha", data = alpha },
            new MapData { name = "water", data = water },
        };
        // prefabs out of the scene tree
        var prefabs = new List<PrefabData>();
        var wp = new JsonArray();
        static VectorData V(JsonNode n, float def)
        {
            if (n is not JsonObject o) return new VectorData(def, def, def);
            return new VectorData((float)PdNum(PdProp(o, "x")), (float)PdNum(PdProp(o, "y")), (float)PdNum(PdProp(o, "z")));
        }
        static bool EmptyData(JsonObject o) => PdProp(o, "Data") is not JsonObject d || d.Count == 0;
        JsonArray Strip(JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var n in arr)
            {
                if (n is not JsonObject o) continue;
                string type = PdStr(o, "Type") ?? "Entity";
                var kids = PdProp(o, "Children") as JsonArray;
                JsonArray keptKids = kids != null ? Strip(kids) : null;
                if (type == "Prefab")
                {
                    var sc = V(PdProp(o, "Scale"), 1f);
                    if (sc.x == 0 && sc.y == 0 && sc.z == 0) sc = new VectorData(1, 1, 1);
                    var pd = new PrefabData { category = PdStr(o, "Category") ?? "Decor", id = (uint)PdNum(PdProp(o, "PrefabID")), position = V(PdProp(o, "Position"), 0f), rotation = V(PdProp(o, "Rotation"), 0f), scale = sc };
                    if (!EmptyData(o))
                    {
                        wp.Add(new JsonObject { ["Index"] = prefabs.Count, ["PrefabID"] = pd.id, ["Position"] = new JsonObject { ["x"] = pd.position.x, ["y"] = pd.position.y, ["z"] = pd.position.z }, ["Data"] = PdProp(o, "Data").DeepClone() });
                        cv.WpRecords++;
                    }
                    prefabs.Add(pd); cv.Records++;
                    if (keptKids != null) foreach (var k in keptKids.ToList()) { keptKids.Remove(k); outArr.Add(k); }   // entities under a prefab move up
                    continue;
                }
                if (type == "Entity" && (keptKids == null || keptKids.Count == 0) && EmptyData(o)) { cv.Folders++; continue; }   // empty folder
                var copy = (JsonObject)o.DeepClone();
                if (kids != null) PdSetProp(copy, "Children", keptKids);
                outArr.Add(copy); cv.Kept++;
            }
            return outArr;
        }
        var ents = Get(ProtectedData.Entities);
        JsonArray rest = new JsonArray();
        if (ents != null) rest = Strip(PdJsonArray(ents, out _) ?? new JsonArray());
        // the map's protected data block
        var block = new List<ProtectedEntry>();
        bool wpDone = false;
        foreach (var e in plain)
        {
            if (e.name == SceneTerrainBlock || e.name == ScenePrefabDict) continue;
            if (e.name == ProtectedData.Entities) { block.Add(new ProtectedEntry { name = e.name, data = System.Text.Encoding.UTF8.GetBytes(rest.ToJsonString(PdJsonOpts)) }); continue; }
            if (e.name == ProtectedData.WorldPrefabs && wp.Count > 0)
            {
                var old = PdJsonArray(e.data, out _) ?? new JsonArray();
                foreach (var n in wp.ToList()) { wp.Remove(n); old.Add(n); }
                block.Add(new ProtectedEntry { name = e.name, data = System.Text.Encoding.UTF8.GetBytes(old.ToJsonString(PdJsonOpts)) });
                wpDone = true; continue;
            }
            block.Add(new ProtectedEntry { name = e.name, data = e.data });
        }
        if (ents == null) block.Insert(0, new ProtectedEntry { name = ProtectedData.Entities, data = System.Text.Encoding.UTF8.GetBytes("[]") });
        if (!wpDone && wp.Count > 0) block.Insert(1, new ProtectedEntry { name = ProtectedData.WorldPrefabs, data = System.Text.Encoding.UTF8.GetBytes(wp.ToJsonString(PdJsonOpts)) });
        cv.Block = block;
        cv.World = new WorldData { size = c.size, maps = maps, prefabs = prefabs, paths = new List<PathData>() };
        return cv;
    }

    // Container → world with its protected data block (protected again with the file's password).
    WorldData SceneBuildWorld(ProtectedContainer c, string pw, out PdState st, out SceneConversion cv)
    {
        var plain = SceneDecrypt(c, pw);
        cv = SceneToWorld(c, plain);
        var cont = ProtectedData.Build(cv.Block, pw, cv.World.size, c.terrainRes, c.textureRes);
        cv.World.maps.Add(new MapData { name = ProtectedBlockName, data = ProtectedData.Serialize(cont) });
        st = PdRead(ProtectedData.Serialize(cont));
        if (st.Protected) PdUnlock(st, pw);
        GD.Print($"[scene] size={c.size} res={c.terrainRes}/{c.textureRes} layers={cv.Layers} prefabs={cv.Records} records={cv.WpRecords} entities={cv.Kept} folders={cv.Folders} blocks: {string.Join(", ", cv.Block.Select(e => e.name))}{(pw != null ? " (protected)" : "")}{cv.Note}");
        return cv.World;
    }

    // Hook (MapPasswordGateAsync, first line for these files): read, ask for the password when locked, build the world.
    async Task<bool> SceneGateAsync(string path)
    {
        string file = System.IO.Path.GetFileName(path);
        bool loadingShown = _loadLayer != null && _loadLayer.Visible;
        if (!loadingShown) ShowLoading("Reading map file…", file);
        ProtectedContainer c;
        try { c = await Task.Run(() => SceneRead(path)); }
        catch (System.Exception ex) { GD.Print($"[scene] '{file}' unreadable: {ex.Message}"); if (!loadingShown) HideLoading(); return true; }   // the normal load path reports it
        string pw = null;
        if (ProtectedData.IsLocked(c))
        {
            pw = SamePath(path, MapFile) || CoopTrustedLoad(path) ? PdKnownFor(c) : null;   // like maps: only reopening the same file skips the prompt
            if (pw == null)
            {
                HideLoading();
                bool ok = await AskPasswordCheckedAsync($"\"{file}\" is protected with a map password.\nEnter the password to open it.",
                    t => { if (!ProtectedData.CheckPassword(c, t)) return false; pw = t; return true; });
                if (!ok)
                {
                    GD.Print($"[password] '{file}' not opened (password not entered)");
                    if (_coopClient && _coopLoading) CoopStop("map password not entered");
                    return false;
                }
                ShowLoading("Loading map…", file);
            }
        }
        WorldData w; PdState st;
        try { (w, st) = await Task.Run(() => { var ww = SceneBuildWorld(c, pw, out var s1, out _); return (ww, s1); }); }
        catch (System.Exception ex) { GD.PrintErr($"[scene] '{file}' could not be converted: {ex.Message}"); if (!loadingShown) HideLoading(); return true; }
        _pdGate = st; _pdGateWorld = w;
        _pwGateWorld = w; _pwGatePath = path; _pwGatePw = null; _pwGateVer = WorldFile.CurrentVersion;
        _pwGateTs = new System.DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
        if (!loadingShown) HideLoading();
        return true;
    }

    // Hook (LoadMapFileChecked, reads without the gate: cancel-restore, internal reloads).
    WorldData SceneLoadSync(string path, out uint ver, out long ts)
    {
        var c = SceneRead(path);
        string pw = ProtectedData.IsLocked(c) ? PdKnownFor(c) ?? throw new System.IO.InvalidDataException("the map is password protected (open it from File > Open Map to enter the password)") : null;
        var w = SceneBuildWorld(c, pw, out var st, out _);
        _pdGate = st; _pdGateWorld = w;
        ver = WorldFile.CurrentVersion; ts = new System.DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
        return w;
    }
}
