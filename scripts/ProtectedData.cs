using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Protected prefab / entity data (one extra map blob, format in libs/mapio/ProtectedData.cs). Opening: a password-protected
// block asks for its password with the normal map password prompt (wrong = keep asking, Cancel = not loaded; a map can also
// have a map password, asked first). Every block is decrypted and kept; what the editor can use is read:
//   worldPrefabs  records attached to world.prefabs by Index + PrefabID (Inspector section, values editable, undo); on save
//                 the Index / Position follow the saved prefab list, records of deleted prefabs are dropped.
//   entities      listed in the Map Data window (go to), drawn as markers.
//   profiles      loot / vending / loadout profiles listed in the Map Data window.
//   ServerPaths   ocean / APC / cargo / spline paths drawn as lines, listed in the Map Data window; NPC paths are NPC Patrol
//                 paths (NpcPatrolsExtension.cs writes them and their spawner records back on save).
//   CustomTopologyLayer  layers join the custom topology layers (paint, save back into this block).
//   tropical      shown in the Map Data window.
// Saving writes the block in the same format, protected again (fresh salt / IV) with its password unless File > Map Password…
// changed it. "Also protect prefab and entity data" there protects it with the map password (and creates the block on a map
// without one: custom topology layers move into it). Like the map password, the editor can set, change or remove it.
// A block never unlocked in this session (co-op copies) is written back exactly as read.
public partial class Main
{
    static readonly string ProtectedBlockName = ProtectedData.BlockName;

    sealed class PdState
    {
        public ProtectedContainer Raw;
        public bool Protected, Broken, LockedTold;
        public List<ProtectedEntry> Plain;    // decrypted blocks as read (null = not unlocked: written back as read)
        public List<ProtectedEntry> Saved;    // plain blocks of the last save
        public string Password;               // password it was unlocked with
        public byte[] Get(string n) => Plain?.LastOrDefault(e => e.name == n)?.data;
        public List<ProtectedEntry> View => Saved ?? Plain;
    }
    sealed class PdWp { public JsonObject Node; public int Index; public uint PrefabId; public bool Matched; }

    PdState _pd;
    string _pdPassword; bool _pdFollowMap;      // written on save: own password, or the map password when following it
    bool _pdCreate;                              // a new block is written on save (map had none)
    PdState _pdGate; WorldData _pdGateWorld;
    readonly Dictionary<int, PdWp> _pdWp = new();   // matched worldPrefabs records by load-time prefab index
    readonly List<PdWp> _pdWpAll = new();
    byte[] _pdWpOrig; bool _pdWpParsed, _pdWpWrapped, _pdWpDirty;
    readonly List<JsonObject> _pdEnts = new();
    readonly HashSet<string> _pdTopoPlain = new(System.StringComparer.OrdinalIgnoreCase);   // custom topology layers from the standard blobs
    HashSet<string> _pdTopoPlainBefore;
    readonly List<PdTopoLayer> _pdTopoExtra = new();   // block layers whose name clashed with a standard one: kept as read
    bool? _pdTropical;
    bool _pdTickOn, _pdOverlayDirty;
    MeshInstance3D _pdOverlay;

    string PdSavePassword => _pdFollowMap ? _mapPassword : _pdPassword;
    bool PdHasBlock => _pd?.Plain != null || _pdCreate;
    static readonly System.Text.Json.JsonSerializerOptions PdJsonOpts = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---------------------------------------------------------------- read
    static PdState PdRead(byte[] blob)
    {
        var st = new PdState();
        try { st.Raw = ProtectedData.Parse(blob); }
        catch { st.Broken = true; st.Raw = null; return st; }
        if (!ProtectedData.HasValidator(st.Raw)) { st.Broken = true; return st; }
        st.Protected = ProtectedData.IsLocked(st.Raw);
        if (!st.Protected) st.Plain = ProtectedData.Decrypt(st.Raw, null);
        return st;
    }
    readonly HashSet<string> _pdKnownPw = new();   // passwords that unlocked protected data this session (trusted copies: restore, co-op)
    string PdKnownFor(ProtectedContainer c) => _pdKnownPw.FirstOrDefault(p => ProtectedData.CheckPassword(c, p));
    void PdUnlock(PdState st, string pw)
    {
        try { st.Plain = ProtectedData.Decrypt(st.Raw, pw); st.Password = pw; lock (_pdKnownPw) _pdKnownPw.Add(pw); }
        catch (System.Exception ex) { st.Broken = true; st.Plain = null; GD.Print($"[protect] the protected data could not be decrypted ({ex.Message}): kept as it is"); }
    }

    // Hook (MapPasswordGateAsync, after the map password): ask for the protected data's password. false = do not load.
    async Task<bool> PdGateAsync(WorldData w, string path, bool loadingShown, string mapPw)
    {
        _pdGate = null; _pdGateWorld = null;
        var blob = ProtectedData.FindBlob(w);
        if (blob == null) return true;
        var st = PdRead(blob.data);
        string file = System.IO.Path.GetFileName(path);
        if (st.Protected && st.Plain == null && !st.Broken)
        {
            string known = (SamePath(path, MapFile) || CoopTrustedLoad(path)) ? PdKnownFor(st.Raw) : null;
            if (known == null && mapPw != null && ProtectedData.CheckPassword(st.Raw, mapPw)) known = mapPw;   // protected with the map password just entered: one prompt
            if (known != null) PdUnlock(st, known);
            else if (CoopTrustedLoad(path)) GD.Print("[protect] co-op copy: protected data kept as it is");
            else
            {
                bool hid = _loadLayer != null && _loadLayer.Visible;
                if (hid) HideLoading();
                string typed = null;
                bool ok = await AskPasswordCheckedAsync($"\"{file}\" is protected with a map password.\nEnter the password to open it.",
                    t => { if (!ProtectedData.CheckPassword(st.Raw, t)) return false; typed = t; return true; });
                if (!ok)
                {
                    GD.Print($"[password] '{file}' not opened (password not entered)");
                    if (_coopClient && _coopLoading) CoopStop("map password not entered");
                    return false;
                }
                if (hid) ShowLoading("Loading map…", file);
                await Task.Run(() => PdUnlock(st, typed));
            }
        }
        _pdGate = st; _pdGateWorld = w;
        return true;
    }

    // Hook (MapPasswordOnBuild): protected data of the world being built.
    void PdOnBuild(WorldData w)
    {
        PdState st = null;
        var blob = ProtectedData.FindBlob(w);
        if (blob != null)
        {
            if (ReferenceEquals(w, _pdGateWorld) && _pdGate != null) st = _pdGate;
            else
            {
                st = PdRead(blob.data);   // internal reloads carry the open map's block
                if (st.Protected && st.Plain == null && !st.Broken && PdKnownFor(st.Raw) is string kp) PdUnlock(st, kp);
            }
        }
        _pdGate = null; _pdGateWorld = null;
        ExtensionDataRestore(st, w);   // ExtensionData.cs: server extension data added on save goes back out
        ExtensionDataRecover(st, w);   // ExtensionDataRecover.cs: entity records the editor did not write → prefabs + map data
        _pd = st; _pdCreate = false; _pdTopoPlainBefore = null;
        _pdPassword = st != null && st.Protected ? st.Password : null;
        _pdFollowMap = _pdPassword != null && _pdPassword == _mapPassword;
        PdParse();
        _pdOverlayDirty = true;
        if (!_pdTickOn) { _pdTickOn = true; GetTree().ProcessFrame += PdTick; }
        if (st != null) GD.Print($"[protect] protected data: {(st.Broken ? "unreadable (kept as it is)" : st.Plain == null ? "locked (kept as it is)" : st.Protected ? "unlocked" : "not protected")}, blocks: {string.Join(", ", st.Raw?.entries.Select(e => e.name) ?? new string[0])}; {_pdWp.Count} prefab record(s), {_pdEnts.Count} entit(ies)");
    }

    static string PdText(byte[] d)
    {
        var s = System.Text.Encoding.UTF8.GetString(d ?? new byte[0]);
        return s.Length > 0 && s[0] == '﻿' ? s.Substring(1) : s;
    }
    static JsonArray PdJsonArray(byte[] d, out bool wrapped)
    {
        string t = PdText(d).TrimStart();
        wrapped = t.StartsWith("\"");
        if (wrapped) t = JsonNode.Parse(t)?.GetValue<string>() ?? "[]";
        return JsonNode.Parse(t) as JsonArray;
    }
    static JsonNode PdProp(JsonObject o, string name) { foreach (var kv in o) if (string.Equals(kv.Key, name, System.StringComparison.OrdinalIgnoreCase)) return kv.Value; return null; }
    static void PdSetProp(JsonObject o, string name, JsonNode v)
    {
        string key = o.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, name, System.StringComparison.OrdinalIgnoreCase)) ?? name;
        o[key] = v;
    }
    static double PdNum(JsonNode n, double def = 0) => n != null && double.TryParse(n.ToJsonString().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;
    static string PdStr(JsonObject o, string name) { var n = PdProp(o, name); if (n == null) return null; try { return n.GetValue<string>(); } catch { return n.ToJsonString(); } }
    static Vector3 PdVec(JsonNode n) => n is JsonObject o ? new Vector3((float)PdNum(PdProp(o, "x")), (float)PdNum(PdProp(o, "y")), (float)PdNum(PdProp(o, "z"))) : Vector3.Zero;
    static Vector3 PdV(VectorData v) => v == null ? Vector3.Zero : new Vector3(v.x, v.y, v.z);

    void PdParse()
    {
        _pdWp.Clear(); _pdWpAll.Clear(); _pdEnts.Clear(); _pdWpDirty = false; _pdWpParsed = false; _pdWpWrapped = false; _pdTropical = null;
        _pdWpOrig = _pd?.Get(ProtectedData.WorldPrefabs);
        if (_pd?.Plain == null) return;
        if (_pdWpOrig != null)
            try
            {
                var arr = PdJsonArray(_pdWpOrig, out _pdWpWrapped);
                foreach (var n in arr)
                {
                    if (n is not JsonObject o) continue;
                    var r = new PdWp { Node = o, Index = (int)PdNum(PdProp(o, "Index"), -1), PrefabId = (uint)PdNum(PdProp(o, "PrefabID")) };
                    r.Matched = r.Index >= 0 && r.Index < (_world?.prefabs?.Count ?? 0) && _world.prefabs[r.Index].id == r.PrefabId && !_pdWp.ContainsKey(r.Index);
                    if (r.Matched) _pdWp[r.Index] = r;
                    _pdWpAll.Add(r);
                }
                _pdWpParsed = true;
            }
            catch (System.Exception ex) { GD.Print($"[protect] prefab records could not be read ({ex.Message}): kept as they are"); }
        var eb = _pd.Get(ProtectedData.Entities);
        if (eb != null)
            try
            {
                void Add(JsonNode n) { if (n is not JsonObject o) return; _pdEnts.Add(o); if (PdProp(o, "Children") is JsonArray ch) foreach (var c in ch) Add(c); }
                foreach (var n in PdJsonArray(eb, out _)) Add(n);
            }
            catch (System.Exception ex) { GD.Print($"[protect] entity list could not be read ({ex.Message}): kept as it is"); }
        var tb = _pd.Get(ProtectedData.Tropical);
        if (tb != null && tb.Length > 0) _pdTropical = tb[0] != 0;
    }

    // Hook (BuildTerrain, after LoadCustomTopology): custom topology layers stored in the block join the editable layers.
    void PdLoadTopology()
    {
        _pdTopoPlain.Clear(); _pdTopoExtra.Clear();
        foreach (var c in _customTopo) _pdTopoPlain.Add(c.name);
        var col = PdProto.Read<PdTopoCollection>(_pd?.Get(ProtectedData.CustomTopology));
        if (col?.Layers == null) return;
        int n = 0;
        foreach (var L in col.Layers)
        {
            if (L == null || string.IsNullOrEmpty(L.Name) || L.Data == null || L.Data.Length < 16 || L.Data.Length % 4 != 0) { if (L != null) _pdTopoExtra.Add(L); continue; }
            int gr = (int)System.Math.Round(System.Math.Sqrt(L.Data.Length / 4.0));
            if (gr * gr * 4 != L.Data.Length || _customTopo.Any(c => string.Equals(c.name, L.Name, System.StringComparison.OrdinalIgnoreCase))) { _pdTopoExtra.Add(L); continue; }
            var g = new int[gr * gr];
            System.Buffer.BlockCopy(L.Data, 0, g, 0, L.Data.Length);
            ReverseRowsInPlace(g, gr, 1);   // Unity orientation → runtime
            var names = DefaultTopoLayerNames();
            if (L.Layers != null) for (int i = 0; i < System.Math.Min(31, L.Layers.Length); i++) if (!string.IsNullOrEmpty(L.Layers[i])) names[i] = L.Layers[i];
            _customTopo.Add(new CustomTopoLayer { name = L.Name, layers = names, grid = g, res = gr });
            n++;
        }
        if (_activeCustomTopo < 0 && _customTopo.Count > 0) _activeCustomTopo = 0;
        if (n > 0) GD.Print($"[protect] {n} custom topology layer(s) from the protected data");
    }

    // Hook (RebuildCustomTopoBlobs): layers saved into the block instead of custom_topology_* blobs.
    bool PdTopoInBlock(CustomTopoLayer c) => PdHasBlock && c?.name != null && !_pdTopoPlain.Contains(c.name);

    // ---------------------------------------------------------------- save
    byte[] PdWorldPrefabsBytes(List<PrefabData> newPrefabs, out int moved, out int dropped)
    {
        moved = dropped = 0;
        if (_pdWpOrig == null || !_pdWpParsed) return _pdWpOrig;
        var refIdx = new Dictionary<PrefabData, int>(ReferenceEqualityComparer.Instance);
        var byId = new Dictionary<uint, List<int>>();
        for (int i = 0; i < newPrefabs.Count; i++) { refIdx.TryAdd(newPrefabs[i], i); if (!byId.TryGetValue(newPrefabs[i].id, out var l)) byId[newPrefabs[i].id] = l = new(); l.Add(i); }
        int IndexOf(PrefabData pd)
        {
            if (refIdx.TryGetValue(pd, out int i)) return i;
            if (!byId.TryGetValue(pd.id, out var l)) return -1;
            foreach (int k in l) { var q = newPrefabs[k].position; if (Mathf.Abs(q.x - pd.position.x) < 1e-3f && Mathf.Abs(q.y - pd.position.y) < 1e-3f && Mathf.Abs(q.z - pd.position.z) < 1e-3f) return k; }
            return -1;
        }
        var live = new Dictionary<int, Inst>(); var had = new HashSet<int>();
        foreach (var ins in instances) { if (ins.MapIndex < 0) continue; had.Add(ins.MapIndex); if (InstAlive(ins)) live[ins.MapIndex] = ins; }
        var outArr = new JsonArray();
        bool changed = _pdWpDirty;
        foreach (var r in _pdWpAll)
        {
            if (!r.Matched) { outArr.Add(r.Node.DeepClone()); continue; }
            int j = live.TryGetValue(r.Index, out var li) ? IndexOf(ExtSavedPd(li))
                  : deletedMapIndices.Contains(r.Index) || had.Contains(r.Index) ? -1
                  : refIdx.TryGetValue(_world.prefabs[r.Index], out var k) ? k : -1;
            if (j < 0) { dropped++; changed = true; continue; }
            var o = (JsonObject)r.Node.DeepClone();
            if (j != r.Index) { PdSetProp(o, "Index", JsonValue.Create(j)); changed = true; }
            var np = newPrefabs[j].position;
            if (PdProp(o, "Position") is JsonObject op)
            {
                var cur = PdVec(op);
                if (Mathf.Abs(cur.X - np.x) > 1e-4f || Mathf.Abs(cur.Y - np.y) > 1e-4f || Mathf.Abs(cur.Z - np.z) > 1e-4f)
                {
                    PdSetProp(op, "x", JsonValue.Create(np.x)); PdSetProp(op, "y", JsonValue.Create(np.y)); PdSetProp(op, "z", JsonValue.Create(np.z));
                    moved++; changed = true;
                }
            }
            outArr.Add(o);
        }
        if (!changed) return _pdWpOrig;
        string json = outArr.ToJsonString(PdJsonOpts);
        if (_pdWpWrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        return System.Text.Encoding.UTF8.GetBytes(json);
    }

    static void PdSetBlock(List<ProtectedEntry> l, string name, byte[] data)
    {
        int i = l.FindLastIndex(e => e.name == name);
        if (i >= 0) l[i] = new ProtectedEntry { name = name, data = data }; else l.Add(new ProtectedEntry { name = name, data = data });
    }

    // Hook (SaveTo, after the other extra blobs): write the block again (or a new one), protected with its password.
    List<MapData> PdWriteBlob(List<MapData> maps, List<PrefabData> newPrefabs)
    {
        NpxBeforeWrite();   // NpcPatrolsExtension.cs: NPC patrols need the block
        AzBeforeWrite();   // AiZones.cs: so do AI zones
        NpcSettingsBeforeWrite();   // ExtensionData.cs: and NPC spawn points with NPC settings
        ExtensionRunsBeforeWrite();   // ExtensionRuns.cs: and maps the server extension runs as far as it can
        if (_pd == null && !_pdCreate) return maps;
        if (_pd != null && _pd.Plain == null && !_pd.LockedTold)
        {
            _pd.LockedTold = true;
            Notify("This map's protected data is locked or damaged, so it is kept as it is. Rust Build settings of the prefabs inside it (crate events, names, groups) are not in this copy: keep the original map file.", LogNotice);
        }
        if (_pd != null && _pd.Plain == null) { if (NpLive.Any()) GD.PrintErr("[npcpatrol] the map's protected data is locked here: NPC patrols not saved"); return maps; }   // never unlocked here: the file's block stays as it was
        var plain = _pd?.Plain?.Select(e => new ProtectedEntry { name = e.name, data = e.data }).ToList() ?? new List<ProtectedEntry>();
        var wp = PdWorldPrefabsBytes(newPrefabs, out int moved, out int dropped);
        if (wp != null) PdSetBlock(plain, ProtectedData.WorldPrefabs, wp);
        var inBlock = _customTopo.Where(PdTopoInBlock).ToList();
        bool hadTopo = plain.Any(e => e.name == ProtectedData.CustomTopology);
        if (_customTopoDirty && (hadTopo || inBlock.Count > 0) || (!hadTopo && inBlock.Count > 0))
        {
            var col = new PdTopoCollection();
            foreach (var c in inBlock)
            {
                var gb = new byte[c.grid.Length * 4];
                System.Buffer.BlockCopy(c.grid, 0, gb, 0, gb.Length);
                ReverseRowsInPlace4(gb, c.res);   // runtime → Unity orientation
                col.Layers.Add(new PdTopoLayer { Name = c.name, Layers = c.layers, Data = gb });
            }
            col.Layers.AddRange(_pdTopoExtra);
            PdSetBlock(plain, ProtectedData.CustomTopology, PdProto.Write(col));
        }
        if (inBlock.Count > 0 && !maps.Any(m => m?.name != null && m.name.StartsWith(CustomTopologyIO.DataPrefix)))
            maps = maps.Where(m => m?.name != CustomTopologyIO.LookupName).ToList();   // every layer is in the block: no empty name list
        NpxWrite(plain);   // NpcPatrolsExtension.cs: NPC patrols → NPC paths + spawner records
        AzWrite(plain);   // AiZones.cs: AI zones → AIZone records
        TropicWriteBlock(plain);   // TropicalMap.cs: tropical map
        string pw = PdSavePassword;
        var raw = _pd?.Raw;
        var cont = ProtectedData.Build(ExtensionDataFill(plain, maps, newPrefabs), pw, raw?.size ?? _world.size, raw?.terrainRes ?? (uint)System.Math.Max(0, _heightRes), raw?.textureRes ?? (uint)System.Math.Max(0, _splatRes));
        var data = ProtectedData.Serialize(cont);
        var outMaps = new List<MapData>(maps.Count + 1); bool put = false;
        foreach (var m in maps)
        {
            if (m?.name == ProtectedBlockName) { if (!put) { outMaps.Add(new MapData { name = m.name, data = data }); put = true; } continue; }
            outMaps.Add(m);
        }
        if (!put) outMaps.Add(new MapData { name = ProtectedBlockName, data = data });
        if (_pd == null) { _pd = new PdState { Plain = new List<ProtectedEntry>(), Raw = cont }; _pdWpOrig = null; }
        _pd.Saved = ProtectedData.Decrypt(ProtectedData.Build(plain, null, cont.size, cont.terrainRes, cont.textureRes), null);
        _pd.Protected = pw != null; _pd.Password = pw ?? _pd.Password;
        if (pw != null) _pdKnownPw.Add(pw); _pd.Raw = _pd.Raw ?? cont;
        if (_pdCreate) { _pdCreate = false; _pd.Plain = _pd.Saved; }
        GD.Print($"[protect] wrote protected data ({(pw != null ? "password protected" : "not protected")}): {string.Join(", ", plain.Select(e => e.name))}; prefab records moved={moved} dropped={dropped}");
        return outMaps;
    }

    // ---------------------------------------------------------------- File > Map Password… section
    CheckBox _pdCheck; Label _pdStatus; bool _pdUiSetting;

    void PdBuildPasswordSection(VBoxContainer v)
    {
        v.AddChild(new HSeparator());
        _pdCheck = new CheckBox { Text = "Also protect prefab and entity data", TooltipText = "Locks the map's protected prefab, entity and custom topology data with the map password (saved with the map on the next save)" };
        _pdCheck.Toggled += PdCheckToggled;
        v.AddChild(_pdCheck);
        _pdStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(1, 1, 1, 0.75f) };
        v.AddChild(_pdStatus);
    }

    void PdRefreshPasswordSection()
    {
        if (_pdCheck == null) return;
        bool map = _world != null, locked = _pd != null && _pd.Plain == null;
        bool editable = MapPasswordEditable && map && !_mapPasswordLocked && !_coopClient && !locked;
        string pw = PdSavePassword;
        _pdUiSetting = true; _pdCheck.ButtonPressed = pw != null; _pdUiSetting = false;
        _pdCheck.Disabled = !editable || (pw == null && _mapPassword == null);
        _pdStatus.Text = !map ? ""
            : locked ? "This map's protected data was not unlocked in this session. It is saved as it was."
            : pw == null ? (_mapPassword == null ? "Set a map password to also protect the prefab and entity data." : "Prefab and entity data: not protected.")
            : _pdFollowMap ? "Prefab and entity data: protected with the map password."
            : $"Prefab and entity data: protected with its own password: {pw}";
    }

    void PdCheckToggled(bool on)
    {
        if (_pdUiSetting || _world == null) return;
        if (on)
        {
            if (_mapPassword == null) { _pwMsg.Text = "Set a map password first."; PdRefreshPasswordSection(); return; }
            _pdFollowMap = true;
            if (_pd == null && !_pdCreate)
            {
                _pdCreate = true; _pdTopoPlainBefore = new HashSet<string>(_pdTopoPlain, System.StringComparer.OrdinalIgnoreCase);
                if (_pdTopoPlain.Count > 0) { _pdTopoPlain.Clear(); _customTopoDirty = true; }   // custom topology moves into the protected data
            }
            _pwMsg.Text = "Prefab and entity data will be protected with the map password. Save the map to keep it.";
        }
        else
        {
            _pdFollowMap = false; _pdPassword = null;
            if (_pdCreate) { _pdCreate = false; if (_pdTopoPlainBefore != null) { foreach (var n in _pdTopoPlainBefore) _pdTopoPlain.Add(n); _customTopoDirty = true; } _pdTopoPlainBefore = null; }
            _pwMsg.Text = "Prefab and entity data will be saved without protection. Save the map to keep the change.";
        }
        GD.Print($"[protect] protection {(on ? "on (map password)" : "off")} (on the next save)");
        PdRefreshPasswordSection();
    }

    // ---------------------------------------------------------------- Inspector: prefab record of the selected prefab
    VBoxContainer _pdInsp; string _pdInspSig;

    PdWp PdRecordOf(Inst ins) => ins != null && ins.MapIndex >= 0 && _pdWp.TryGetValue(ins.MapIndex, out var r) ? r : null;
    JsonObject PdData(PdWp r, bool create)
    {
        if (PdProp(r.Node, "Data") is JsonObject d) return d;
        if (!create) return null;
        d = new JsonObject(); PdSetProp(r.Node, "Data", d); return d;
    }

    void PdInspTick()
    {
        if (_pdInsp == null || !IsInstanceValid(_pdInsp))
        {
            var vb = _insp?.GetNodeOrNull("FloatRoot/Pad")?.GetChild(0) as VBoxContainer;
            if (vb == null) return;
            _pdInsp = new VBoxContainer { Name = "ProtectedDataSection", Visible = false };
            _pdInsp.AddThemeConstantOverride("separation", 3);
            vb.AddChild(_pdInsp);
        }
        var sel = !_playMode && InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        var r = PdRecordOf(sel);
        string sig = r == null ? "" : r.Index + "|" + r.Node.ToJsonString();
        if (sig == _pdInspSig) return;
        _pdInspSig = sig;
        foreach (var c in _pdInsp.GetChildren()) { _pdInsp.RemoveChild(c); c.QueueFree(); }
        _pdInsp.Visible = r != null;
        if (r == null) return;
        var head = new Label { Text = "Prefab data" };
        head.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        _pdInsp.AddChild(head);
        var d = PdData(r, false);
        if (d == null || d.Count == 0) { _pdInsp.AddChild(new Label { Text = "(no settings)" }); return; }
        foreach (var kv in d.ToList())
        {
            var row = new HBoxContainer();
            row.AddChild(new Label { Text = kv.Key, CustomMinimumSize = new Vector2(120, 0), ClipText = true, TooltipText = kv.Key });
            string key = kv.Key, txt = kv.Value?.ToJsonString(PdJsonOpts) ?? "null";
            var le = new LineEdit { Text = txt, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = kv.Value?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "null" };
            le.TextSubmitted += t => PdInspSet(r, key, t, le);
            row.AddChild(le);
            _pdInsp.AddChild(row);
        }
    }

    void PdInspSet(PdWp r, string key, string text, LineEdit le)
    {
        string res = PdSetRecordValue(r, key, text);
        if (res != "ok") { le.TooltipText = res; le.Modulate = new Color(1f, 0.6f, 0.55f); return; }
        le.Modulate = Colors.White;
    }

    sealed class PdValueOp : IUndoable
    {
        readonly Main m; readonly PdWp r; readonly string key; readonly JsonNode before, after;
        public string Label => "prefab data " + key;
        public PdValueOp(Main m, PdWp r, string key, JsonNode before, JsonNode after) { this.m = m; this.r = r; this.key = key; this.before = before; this.after = after; }
        void Set(JsonNode v) { var d = m.PdData(r, true); d[key] = v?.DeepClone(); m._pdWpDirty = true; m._pdInspSig = null; }
        public void DoUndo() => Set(before);
        public void DoRedo() => Set(after);
    }

    // Set one Data value of a prefab record from JSON text (undoable). Returns "ok" or why not.
    string PdSetRecordValue(PdWp r, string key, string text)
    {
        JsonNode v;
        try { v = JsonNode.Parse(text); }
        catch (System.Exception ex) { return "not valid JSON: " + ex.Message; }
        var d = PdData(r, true);
        var before = d[key]?.DeepClone();
        if ((before?.ToJsonString() ?? "null") == (v?.ToJsonString() ?? "null")) return "ok";
        var op = new PdValueOp(this, r, key, before, v);
        op.DoRedo();
        Push(op);
        GD.Print($"[protect] prefab {r.Index} data '{key}' changed (saved with the map)");
        return "ok";
    }

    // ---------------------------------------------------------------- overlay (paths + entity markers)
    void PdTick()
    {
        if (!IsInsideTree()) return;
        if (_pdOverlayDirty && _pathsRoot != null && IsInstanceValid(_pathsRoot)) { _pdOverlayDirty = false; PdBuildOverlay(); }
        PdInspTick();
    }

    void PdBuildOverlay()
    {
        if (_pdOverlay != null && IsInstanceValid(_pdOverlay)) _pdOverlay.QueueFree();
        _pdOverlay = null;
        if (_pd?.View == null) return;
        var v = new List<Vector3>(); var col = new List<Color>();
        void Line(IList<Vector3> pts, bool closed, Color c)
        {
            for (int i = 1; i < pts.Count; i++) { v.Add(MdGodot(pts[i - 1]) + Vector3.Up * 0.5f); v.Add(MdGodot(pts[i]) + Vector3.Up * 0.5f); col.Add(c); col.Add(c); }
            if (closed && pts.Count > 2) { v.Add(MdGodot(pts[^1]) + Vector3.Up * 0.5f); v.Add(MdGodot(pts[0]) + Vector3.Up * 0.5f); col.Add(c); col.Add(c); }
        }
        var sp = PdProto.Read<PdServerPaths>(_pd.View.LastOrDefault(e => e.name == ProtectedData.ServerPaths)?.data);
        if (sp != null)
        {
            foreach (var p in sp.Ocean) Line(p.Points.Select(PdV).ToList(), true, new Color(0.3f, 0.6f, 1f));
            foreach (var net in sp.Apc)
                for (int i = 0; i < net.Nodes.Count; i++)
                    foreach (int l in net.Nodes[i].Links) if (l > i && l < net.Nodes.Count) Line(new[] { PdV(net.Nodes[i].Position), PdV(net.Nodes[l].Position) }, false, new Color(1f, 0.85f, 0.2f));
            foreach (var c in sp.Cargo) Line(c.Nodes.Select(n => PdV(n.Position)).ToList(), false, new Color(0.3f, 0.95f, 0.9f));
            foreach (var s in sp.Splines) Line(s.Knots.Select(k => PdV(k.Position)).ToList(), s.Closed, new Color(0.9f, 0.9f, 0.9f));
        }
        foreach (var e in _pdEnts)
        {
            var p = MdGodot(PdVec(PdProp(e, "Position")));
            var c = new Color(1f, 0.35f, 0.9f);
            v.Add(p); v.Add(p + Vector3.Up * 3f); v.Add(p + new Vector3(-0.6f, 3f, 0)); v.Add(p + new Vector3(0.6f, 3f, 0)); v.Add(p + new Vector3(0, 3f, -0.6f)); v.Add(p + new Vector3(0, 3f, 0.6f));
            for (int i = 0; i < 6; i++) col.Add(c);
        }
        if (v.Count == 0) return;
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = v.ToArray(); arr[(int)Mesh.ArrayType.Color] = col.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Lines, arr);
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = false };
        _pdOverlay = new MeshInstance3D { Name = "ProtectedDataOverlay", Mesh = am, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(_pdOverlay);
    }

    // ---------------------------------------------------------------- Map Data window
    static string PdTitle(string n) => n switch
    {
        ProtectedData.Entities => "Entities", ProtectedData.WorldPrefabs => "Prefab settings", ProtectedData.LootProfiles => "Loot profiles",
        ProtectedData.VendingProfiles => "Vending profiles", ProtectedData.LoadoutProfiles => "Loadouts", ProtectedData.ServerPaths => "Server paths",
        ProtectedData.CustomTopology => "Custom topology", ProtectedData.Tropical => "Tropical look", ProtectedData.Validator => "Password check", _ => n,
    };

    // Hook (MdScan)
    void PdMdBlob(MdBlob b) { b.Group = MdGrpOther; b.Kind = "protected"; b.Title = "Protected map data"; b.Key = "protected"; }
    void PdMdSubs(MdBlob pb)
    {
        var view = _pd?.View;
        if (view == null) return;
        foreach (var e in view)
        {
            if (e.name == ProtectedData.Validator) continue;
            pb.Subs.Add(new MdBlob { Key = "protected/" + e.name, Title = PdTitle(e.name), Group = pb.Group, Kind = "pd_block", Parent = pb, Map = pb.Map, Cache = e.name, Size = e.data?.LongLength ?? 0, SizeText = MdSize(e.data?.LongLength ?? 0), Desc = PdDesc(e.name) });
        }
    }
    static string PdDesc(string n) => n switch
    {
        ProtectedData.Entities => "Entities the server spawns (prefabs, NPC spawners, vendors, splines, custom entities). Click one to go there.",
        ProtectedData.WorldPrefabs => "Settings stored for placed prefabs. Click one to select the prefab; edit its values in the Inspector.",
        ProtectedData.LootProfiles => "Loot profiles and their items.",
        ProtectedData.VendingProfiles => "Vending profiles: what each shop sells and for what.",
        ProtectedData.LoadoutProfiles => "NPC loadouts: clothing, belt and inventory.",
        ProtectedData.ServerPaths => "NPC, APC, ocean, cargo stop and spline paths, drawn on the map as lines. Click a path to go there.",
        ProtectedData.CustomTopology => "Custom topology layers. They are listed with the other custom topology layers and can be painted.",
        ProtectedData.Tropical => "Whether the map uses the tropical look.",
        _ => "Stored as it is.",
    };

    MdView PdMdView(MdBlob b)
    {
        var v = new MdView { Cols = new[] { "Name", "Details", "Position" } };
        if (_pd == null) { v.Summary = "Not loaded."; return v; }
        if (b.Kind == "protected")
        {
            v.Summary = _pd.Broken ? "This data could not be read; it is kept as it is."
                : _pd.Plain == null ? "Locked: it was not unlocked in this session and is kept as it is."
                : PdSavePassword != null ? "Password protected." : "Not password protected.";
            foreach (var e in _pd.View ?? new List<ProtectedEntry>())
            {
                if (e.name == ProtectedData.Validator) continue;
                string key = "protected/" + e.name;
                v.Rows.Add(new MdRow { Cells = new[] { PdTitle(e.name), MdSize(e.data?.LongLength ?? 0), "" }, Tip = PdDesc(e.name), Go = () => MdSelectBlob(key) });
            }
            return v;
        }
        string name = b.Cache as string;
        var data = _pd.View?.LastOrDefault(e => e.name == name)?.data;
        switch (name)
        {
            case ProtectedData.Entities:
                foreach (var e in _pdEnts)
                {
                    string type = PdStr(e, "Type") ?? "Entity";
                    uint pid = (uint)PdNum(PdProp(e, "PrefabID"));
                    string what = PdStr(e, "NameOverride") ?? PdStr(e, "Name") ?? (pid != 0 ? MdName(pool?.TryGet(pid) ?? $"id {pid}") : PdStr(e, "Prefab") is string pf ? MdName(pf) : type);
                    var u = PdVec(PdProp(e, "Position"));
                    var row = new MdRow { Cells = new[] { what, type, $"{u.X:F1}, {u.Y:F1}, {u.Z:F1}" }, Tip = e.ToJsonString(PdJsonOpts), Go = () => MdGoOne(pid, u, what) };
                    if (PdProp(e, "Data") is JsonObject d && d.Count > 0) { row.Kids = new(); foreach (var kv in d) row.Kids.Add(new MdRow { Cells = new[] { kv.Key, kv.Value?.ToJsonString(PdJsonOpts) ?? "", "" } }); }
                    v.Rows.Add(row);
                }
                v.Summary = $"{_pdEnts.Count:N0} entities.";
                break;
            case ProtectedData.WorldPrefabs:
                foreach (var r in _pdWpAll)
                {
                    string nm = MdName(pool?.TryGet(r.PrefabId) ?? $"id {r.PrefabId}");
                    var u = PdVec(PdProp(r.Node, "Position"));
                    var d = PdData(r, false);
                    var rr = r;
                    var row = new MdRow { Cells = new[] { nm, r.Matched ? string.Join(", ", d?.Select(kv => kv.Key) ?? new string[0]) : "not in the prefab list", $"{u.X:F1}, {u.Y:F1}, {u.Z:F1}" }, Tip = r.Node.ToJsonString(PdJsonOpts),
                        Go = () => { var ins = instances.FirstOrDefault(x => x.MapIndex == rr.Index && InstAlive(x)); MdGo(ins != null ? new List<Inst> { ins } : new List<Inst>(), u, nm); } };
                    if (d != null && d.Count > 0) { row.Kids = new(); foreach (var kv in d) row.Kids.Add(new MdRow { Cells = new[] { kv.Key, kv.Value?.ToJsonString(PdJsonOpts) ?? "", "" } }); }
                    v.Rows.Add(row);
                }
                v.Summary = $"{_pdWpAll.Count:N0} prefab records, {_pdWp.Count:N0} on placed prefabs.";
                break;
            case ProtectedData.LootProfiles:
                foreach (var p in PdProto.Read<PdLootCollection>(data)?.Profiles ?? new())
                    v.Rows.Add(new MdRow { Cells = new[] { p.Filename, $"{p.Items.Count} items, amount {p.AmountMin}-{p.AmountMax}", $"respawn {p.RespawnMin}-{p.RespawnMax}" },
                        Kids = p.Items.Select(i => new MdRow { Cells = new[] { i.Shortname ?? "", $"{i.Minimum}-{i.Maximum}{(i.Blueprint ? " blueprint" : "")}", $"weight {i.Weight}" + (i.SkinId != 0 ? $", skin {i.SkinId}" : "") } }).ToList() });
                break;
            case ProtectedData.VendingProfiles:
                foreach (var p in PdProto.Read<PdVendCollection>(data)?.Profiles ?? new())
                    v.Rows.Add(new MdRow { Cells = new[] { p.Filename, $"{p.Items.Count} offers", "" },
                        Kids = p.Items.Select(i => new MdRow { Cells = new[] { $"{i.SellAmount} × {i.Sell}", $"for {i.CurrencyAmount} × {i.Currency}", $"stock {i.MaxStock}" } }).ToList() });
                break;
            case ProtectedData.LoadoutProfiles:
                foreach (var p in PdProto.Read<PdKitCollection>(data)?.Profiles ?? new())
                    v.Rows.Add(new MdRow { Cells = new[] { p.Filename, $"{p.Wear.Count} wear, {p.Belt.Count} belt, {p.Main.Count} main", "" },
                        Kids = p.Wear.Select(i => ("wear", i)).Concat(p.Belt.Select(i => ("belt", i))).Concat(p.Main.Select(i => ("main", i))).Select(t => new MdRow { Cells = new[] { $"{t.i.Amount} × {t.i.Shortname}", t.Item1, t.i.SkinId != 0 ? $"skin {t.i.SkinId}" : "" } }).ToList() });
                break;
            case ProtectedData.ServerPaths:
                var sp = PdProto.Read<PdServerPaths>(data);
                if (sp == null) break;
                MdRow PathRow(string title, string kind, List<Vector3> pts, string extra)
                {
                    var c0 = pts.Count > 0 ? pts[0] : Vector3.Zero;
                    var a = new Aabb(MdGodot(c0), Vector3.Zero); foreach (var q in pts) a = a.Expand(MdGodot(q));
                    return new MdRow { Cells = new[] { title, kind + extra, $"{c0.X:F1}, {c0.Y:F1}, {c0.Z:F1}" }, Go = () => { FocusEntity(a.GetCenter(), Mathf.Clamp(a.Size.Length() * 0.5f, 20f, 900f)); MdStatus($"Flew to {title}."); } };
                }
                foreach (var p in sp.Npc)
                {
                    var pts = p.Nodes.Select(n => PdV(n.Position)).ToList();
                    var row = PathRow(string.IsNullOrEmpty(p.Name) ? "NPC path" : p.Name, "NPC path", pts, $", {pts.Count} nodes{(p.Closed ? ", loop" : "")}");
                    var go = row.Go; uint pid = p.EntityId; int pix = p.Index;
                    row.Go = () => { if (NpxSelectPath(pid, pix)) MdStatus($"Selected the NPC patrol \"{p.Name}\" (settings in Path Tools ▸ NPC)."); else go(); };
                    v.Rows.Add(row);
                }
                foreach (var p in sp.Ocean) v.Rows.Add(PathRow("Ocean patrol", "ocean path", p.Points.Select(PdV).ToList(), $", {p.Points.Count} points"));
                foreach (var n in sp.Apc) v.Rows.Add(PathRow("APC network", "APC path", n.Nodes.Select(x => PdV(x.Position)).ToList(), $", {n.Nodes.Count} nodes"));
                foreach (var c in sp.Cargo) v.Rows.Add(PathRow("Cargo stop", "cargo path", c.Nodes.Select(x => PdV(x.Position)).ToList(), $", {c.Nodes.Count} nodes"));
                foreach (var s in sp.Splines) v.Rows.Add(PathRow(string.IsNullOrEmpty(s.Name) ? "Spline" : s.Name, "spline", s.Knots.Select(k => PdV(k.Position)).ToList(), $", {s.Knots.Count} knots"));
                break;
            case ProtectedData.CustomTopology:
                foreach (var L in PdProto.Read<PdTopoCollection>(data)?.Layers ?? new())
                    v.Rows.Add(new MdRow { Cells = new[] { L.Name ?? "", $"{(int)System.Math.Round(System.Math.Sqrt((L.Data?.Length ?? 0) / 4.0))} × same", "" } });
                break;
            case ProtectedData.Tropical:
                v.Rows.Add(new MdRow { Cells = new[] { "Tropical look", _pdTropical == true ? "yes" : "no", "" } });
                break;
            default:
                v.Rows.Add(new MdRow { Cells = new[] { name ?? "", MdSize(data?.LongLength ?? 0), "" } });
                break;
        }
        return v;
    }
}
