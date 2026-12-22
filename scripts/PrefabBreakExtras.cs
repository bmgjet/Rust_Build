using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using ASM = AssetStudio.Mesh;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Break, part 2:
//  * Custom prefabs (standard break: children unparented, category → "Decor"), PNG cube results and
//    other prefab groups break back into their members. A placed custom prefab is one group (clicking a member selects
//    all of it); custom prefab members in maps from other editors (category ":dir\name:uid:") are grouped the same way on load.
//  * Mesh scan: GameObjects of the broken prefab whose name is no pooled prefab are matched by the mesh they really
//    render: pooled prefabs with a similar name are opened and their meshes compared. A prefab drawing exactly the same
//    mesh set is used automatically (aligned on the mesh); otherwise the user picks from the candidates (with
//    previews) or skips; choices are remembered for the session.
public partial class Main
{
    sealed class BreakItem { public GameObject Go; public GTransform Xf; public string Mesh; }
    sealed class BreakCand { public string Path; public float Score; public bool HasMesh, Exact; public int MeshCount; public GTransform MeshLocal; }
    sealed class BreakQuestion { public string Key, Mesh, GoName; public readonly List<BreakItem> Items = new(); public List<BreakCand> Cands = new(); }
    sealed class BreakJob
    {
        public Inst Ins; public string Path; public List<(string path, GTransform xf)> Parts;
        public int Unmatched, Dropped, MeshMatched, Chosen, Skipped, Placed;
        public readonly List<BreakQuestion> Questions = new();
    }
    bool _breakScan = true, _breakAsk = true;
    BreakJob _breakLast;
    readonly Dictionary<string, string> _breakChoices = new();          // structure key → chosen prefab path ("" = skip), this session
    readonly Dictionary<int, string> _customGroupNames = new();         // group id → custom prefab / PNG name (breakable groups)

    // ---------------------------------------------------------------- groups (custom prefabs, PNG results)
    // Main.cs PlaceCustomGroup hook: the members of one placed custom prefab become one group.
    void TagCustomGroup(List<Inst> placed, string file)
    {
        if (placed == null || placed.Count < 2) return;
        int gid = ++_groupCounter;
        foreach (var p in placed) p.GroupId = gid;
        _customGroupNames[gid] = string.IsNullOrEmpty(file) ? "custom prefab" : System.IO.Path.GetFileNameWithoutExtension(file);
    }

    static readonly System.Text.RegularExpressions.Regex CustomCatRx = new(@"^:([^:]*):(\d+):", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Main.cs ReloadMapAsync hook: compatible editors write every member of a placed custom prefab with category ":dir\name:uid:"
    // (+ loot/vending contents) — those members form one breakable group again.
    void GroupCustomPrefabsOnLoad()
    {
        var byKey = new Dictionary<string, List<Inst>>();
        foreach (var ins in instances)
        {
            if ((ins.MapIndex < 0 && !_blockSrcXml.ContainsKey(ins)) || ins.GroupId != 0 || string.IsNullOrEmpty(ins.Orig?.category) || ins.Orig.category[0] != ':') continue;
            var m = CustomCatRx.Match(ins.Orig.category);
            if (!m.Success) continue;
            if (!byKey.TryGetValue(m.Value, out var l)) byKey[m.Value] = l = new List<Inst>();
            l.Add(ins);
        }
        int groups = 0;
        foreach (var (key, list) in byKey)
        {
            if (list.Count < 2) continue;
            int gid = ++_groupCounter; groups++;
            foreach (var i in list) i.GroupId = gid;
            var m = CustomCatRx.Match(key);
            _customGroupNames[gid] = System.IO.Path.GetFileName(m.Groups[1].Value.Replace('\\', '/')) is { Length: > 0 } n ? n : key;
        }
        if (groups > 0) GD.Print($"[break] {groups} custom prefab(s) grouped from member categories");
    }

    static bool IsCustomCategory(string c) => !string.IsNullOrEmpty(c) && c[0] == ':' && CustomCatRx.IsMatch(c);

    public string BreakGroup(int gid)
    {
        var members = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.GroupId == gid).ToList();
        if (members.Count == 0) return "group is empty";
        _customGroupNames.TryGetValue(gid, out var name);
        var op = new BreakGroupOp(this, gid, name, members);
        op.DoRedo();
        Push(op);
        Select(members[0]);
        string r = $"ok broke {(name != null ? $"'{name}'" : $"group #{gid}")} into {members.Count} prefabs";
        if (_status != null) _status.Text = r.Substring(3);
        GD.Print("[break] " + r);
        return r;
    }

    sealed class BreakGroupOp : IUndoable
    {
        readonly Main m; readonly int gid; readonly string name; readonly List<(Inst ins, string cat)> members;
        public string Label => "break group";
        public BreakGroupOp(Main m, int gid, string name, List<Inst> list) { this.m = m; this.gid = gid; this.name = name; members = list.Select(i => (i, i.Orig?.category)).ToList(); }
        void SetCat(Inst i, string c)
        {
            if (i.Orig != null) i.Orig.category = c;
            if (i.MapIndex >= 0 && m._world != null && i.MapIndex < m._world.prefabs.Count && m._world.prefabs[i.MapIndex] != i.Orig && m._world.prefabs[i.MapIndex].id == i.Id) m._world.prefabs[i.MapIndex].category = c;
        }
        public void DoRedo()
        {
            foreach (var (i, c) in members) { i.GroupId = 0; if (IsCustomCategory(c)) SetCat(i, "Decor"); }
            m._customGroupNames.Remove(gid);
            if (m._selected != null) m.Select(m._selected);
        }
        public void DoUndo()
        {
            foreach (var (i, c) in members) { i.GroupId = gid; if (IsCustomCategory(c)) SetCat(i, c); }
            if (name != null) m._customGroupNames[gid] = name;
            if (m._selected != null) m.Select(m._selected);
        }
    }

    // ---------------------------------------------------------------- mesh scan
    // Mesh a GameObject really draws (null: none / disabled / shadow-only / LOD proxy / static-batch combined mesh).
    string BreakMeshName(GameObject go)
    {
        if (BreakShimMesh(go) is { } sm)
            return (go.m_Name ?? "").Replace("_", "").Contains("shadowproxy", System.StringComparison.OrdinalIgnoreCase) || IsMotionBlurProxy(go) ? null : sm.name;
        var mf = go.m_MeshFilter; var mr = go.m_MeshRenderer;
        if (mf == null || mr == null || !mr.m_Enabled || mr.m_CastShadows == 3) return null;
        if (go.m_Name != null && go.m_Name.Replace("_", "").Contains("shadowproxy", System.StringComparison.OrdinalIgnoreCase)) return null;
        if (IsLodProxy(go) || IsMotionBlurProxy(go)) return null;
        if (mf.m_Mesh == null || !mf.m_Mesh.TryGet(out ASM mesh) || string.IsNullOrEmpty(mesh.m_Name)) return null;
        if (mesh.m_Name.StartsWith("Combined Mesh", System.StringComparison.OrdinalIgnoreCase)) return null;
        return mesh.m_Name;
    }

    // which mesh it is: two different ones can have the same name (concrete_debris_a)
    string BreakMeshId(GameObject go)
    {
        if (BreakShimMesh(go) is { } sm) return $"{sm.guid}:{sm.fid}";
        return go.m_MeshFilter?.m_Mesh != null && go.m_MeshFilter.m_Mesh.TryGet(out ASM m) ? $"{m.assetsFile.fileName}:{m.m_PathID}" : null;
    }

    // Ferrite: the shim's objects carry their mesh filter and renderer as plain components (FerriteShim.cs)
    sealed class BreakShimM { public string name; public Ferrite.Content.AssetGuid guid; public long fid; public System.Collections.IList mats; }
    readonly Dictionary<long, BreakShimM> _breakShimMesh = new();
    readonly Dictionary<(Ferrite.Content.AssetGuid, long), string> _breakShimName = new();
    BreakShimM BreakShimMesh(GameObject go)
    {
        if (go == null || _fShimFile == null || go.assetsFile != _fShimFile || go.m_Components == null) return null;
        lock (_breakShimMesh) if (_breakShimMesh.TryGetValue(go.m_PathID, out var have)) return have;
        BreakShimM r = null;
        System.Collections.IDictionary mf = null, mr = null;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c)) continue;
            if (c.type == ClassIDType.MeshFilter) mf ??= c.ToType();
            else if (c.type == ClassIDType.MeshRenderer) mr ??= c.ToType();
        }
        if (mf?["m_Mesh"] is System.Collections.IDictionary mp && mr != null
            && (mr["m_Enabled"] == null || System.Convert.ToInt32(mr["m_Enabled"]) != 0) && (mr["m_CastShadows"] == null || System.Convert.ToInt32(mr["m_CastShadows"]) != 3))
        {
            (Ferrite.Content.AssetGuid guid, long fid) key; bool ok;
            lock (_fShimLock) ok = _fShimKeys.TryGetValue(System.Convert.ToInt64(mp["m_PathID"]), out key);
            if (ok && !key.guid.IsEmpty)
            {
                string nm; bool known;
                lock (_breakShimMesh) known = _breakShimName.TryGetValue(key, out nm);
                if (!known)
                {
                    nm = System.Environment.CurrentManagedThreadId == PtMainThread ? GetFerriteMesh(key.guid, key.fid)?.ResourceName : DecodeFerriteMeshFor(key.guid, key.fid)?.Name;
                    if (string.IsNullOrEmpty(nm) && FerritePathByGuid(key.guid) is string fp) nm = System.IO.Path.GetFileNameWithoutExtension(fp) + "_" + key.fid;
                    lock (_breakShimMesh) _breakShimName[key] = nm;
                }
                if (!string.IsNullOrEmpty(nm)) r = new BreakShimM { name = nm, guid = key.guid, fid = key.fid, mats = mr["m_Materials"] as System.Collections.IList };
            }
        }
        lock (_breakShimMesh) _breakShimMesh[go.m_PathID] = r;
        return r;
    }

    // the object in the question window's left preview
    Node3D BreakShimPreview(BreakShimM m)
    {
        var am = GetFerriteMesh(m.guid, m.fid);
        if (am == null) return null;
        var mi = new MeshInstance3D { Mesh = am };
        for (int s = 0; s < am.GetSurfaceCount() && m.mats is { Count: > 0 }; s++)
        {
            if (m.mats[System.Math.Min(s, m.mats.Count - 1)] is not System.Collections.IDictionary p) continue;
            (Ferrite.Content.AssetGuid guid, long fid) key; bool ok;
            lock (_fShimLock) ok = _fShimKeys.TryGetValue(System.Convert.ToInt64(p["m_PathID"]), out key);
            if (ok && GetFerriteMaterial(key.guid) is { } mat) mi.SetSurfaceOverrideMaterial(s, mat);
        }
        return mi;
    }

    // Meshes of a GameObject subtree with their transforms relative to it (same visibility rules as BreakWalk).
    void BreakMeshWalk(GameObject go, GTransform xf, bool isRoot, List<(string mesh, GTransform local, string id)> list, HashSet<long> visited, ref int budget)
    {
        if (go == null || budget-- <= 0) return;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        if (!isRoot && !go.m_IsActive) return;
        var here = isRoot ? GTransform.Identity : xf * LocalTransform(ut);
        string mn = BreakMeshName(go);
        if (mn != null) list.Add((mn, here, BreakMeshId(go)));
        var kids = new List<GameObject>(ut.m_Children.Length);
        foreach (var cr in ut.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) kids.Add(cgo);
        var biomeSkip = kids.Count > 1 ? BiomeVariantSkips(kids) : null;
        foreach (var k in kids)
        {
            if (biomeSkip != null && biomeSkip.Contains(k)) continue;
            if (_skipLowerLODs && IsLowerLOD(k.m_Name)) continue;
            BreakMeshWalk(k, here, false, list, visited, ref budget);
        }
    }

    readonly Dictionary<string, List<(string mesh, GTransform local, string id)>> _breakMeshCache = new();
    List<(string mesh, GTransform local, string id)> BreakPrefabMeshes(string path)
    {
        if (_breakMeshCache.TryGetValue(path, out var l)) return l;
        l = null;
        try
        {
            var go = ResolveDataGo(path);
            if (go != null) { l = new List<(string, GTransform, string)>(); int budget = 600; BreakMeshWalk(go, GTransform.Identity, true, l, new HashSet<long>(), ref budget); }
        }
        catch (System.Exception ex) { GD.Print($"[break] mesh scan {path}: {ex.Message}"); l = null; }
        _breakMeshCache[path] = l;
        return l;
    }

    static readonly HashSet<string> BreakStopTokens = new() { "prefab", "mesh", "static", "clone", "lod", "lod0", "model", "geo", "go" };
    static string[] BreakTokens(string s)
    {
        if (string.IsNullOrEmpty(s)) return System.Array.Empty<string>();
        s = DupCounterRx.Replace(s.ToLowerInvariant(), "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[_\-. ]?lod\d+$", "");
        return System.Text.RegularExpressions.Regex.Split(s, @"[^a-z0-9]+").Where(t => t.Length > 0 && !BreakStopTokens.Contains(t)).Distinct().ToArray();
    }
    static string BreakStem(string s) => string.Join("_", BreakTokens(s));
    static float TokW(string t) => t.Length <= 1 || t.All(char.IsDigit) ? 0.25f : 1f;

    List<(string path, string[] toks, string stem)> _breakTokIndex;
    List<(string path, string[] toks, string stem)> BreakTokIndex()
    {
        if (_breakTokIndex != null) return _breakTokIndex;
        _breakTokIndex = new();
        foreach (var p in pool.Paths)
        {
            if (!p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Contains("/autospawn/monument/") || p.Contains("/autospawn/mountain") || p.Contains("/ui/") || p.Contains("/fx/") || p.Contains("/effects/")) continue;
            uint? id = pool.TryGetId(p);
            if (id != null && BreakBadPrefabs.Contains(id.Value)) continue;
            string fn = System.IO.Path.GetFileNameWithoutExtension(p);
            _breakTokIndex.Add((p, BreakTokens(fn), BreakStem(fn)));
        }
        return _breakTokIndex;
    }

    // Candidates for one unmatched mesh: name-similar pooled prefabs, opened and compared mesh by mesh.
    List<BreakCand> BreakFindCands(string mesh, string goName, List<(string mesh, GTransform local, string id)> sub, string rootPath)
    {
        var q = BreakTokens(mesh).Union(BreakTokens(goName)).ToArray();
        string ms = BreakStem(mesh), gs = BreakStem(goName);
        var scored = new List<(string path, float score)>();
        if (q.Length > 0)
            foreach (var (p, toks, stem) in BreakTokIndex())
            {
                if (p == rootPath || toks.Length == 0) continue;
                // variant letters / numbers ("_a", "_2") weigh little: they alone must not make a candidate
                float inter = 0f, uni = 0f;
                foreach (var t in toks) { float w = TokW(t); uni += w; if (System.Array.IndexOf(q, t) >= 0) inter += w; }
                if (inter <= 0f) continue;
                foreach (var t in q) if (System.Array.IndexOf(toks, t) < 0) uni += TokW(t);
                float sc = (stem == ms || stem == gs) ? 1f : inter / uni;
                scored.Add((p, sc));
            }
        var subNames = sub.Select(s => s.mesh).OrderBy(x => x, System.StringComparer.Ordinal).ToList();
        var res = new List<BreakCand>();
        int opened = 0;
        foreach (var (p, sc) in scored.OrderByDescending(s => s.score).ThenBy(s => s.path.Length))
        {
            if (opened >= 24 || sc < 0.2f) break;
            if (!Resolvable(p)) continue;
            opened++;
            var ms2 = BreakPrefabMeshes(p);
            if (ms2 == null || ms2.Count == 0 || ms2.Count > 64) continue;
            int k = ms2.FindIndex(x => x.mesh == mesh);
            var names = ms2.Select(x => x.mesh).OrderBy(x => x, System.StringComparer.Ordinal).ToList();
            res.Add(new BreakCand { Path = p, Score = sc, HasMesh = k >= 0, Exact = k >= 0 && names.SequenceEqual(subNames), MeshCount = ms2.Count, MeshLocal = k >= 0 ? ms2[k].local : GTransform.Identity });
        }
        int Prefix(string c) { int s = 0; while (s < c.Length && s < rootPath.Length && c[s] == rootPath[s]) s++; return s; }
        return res.OrderByDescending(c => c.Exact).ThenByDescending(c => c.HasMesh).ThenByDescending(c => c.Score).ThenByDescending(c => Prefix(c.Path)).ToList();
    }

    static GTransform BreakPlaceXf(BreakItem it, BreakCand c) => c != null && c.HasMesh ? it.Xf * c.MeshLocal.AffineInverse() : it.Xf;

    void BreakScanMeshes(BreakJob job, List<BreakItem> items, Vector3 at)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var subs = new List<(BreakItem it, List<(string mesh, GTransform local, string id)> sub, HashSet<long> ids)>();
        foreach (var it in items)
        {
            var sub = new List<(string, GTransform, string)>(); var ids = new HashSet<long>(); int budget = 300;
            BreakMeshWalk(it.Go, GTransform.Identity, true, sub, ids, ref budget);
            subs.Add((it, sub, ids));
        }
        var consumed = new HashSet<long>();
        var resolved = new Dictionary<string, (BreakCand exact, BreakQuestion q)>();
        var candCache = new Dictionary<string, List<BreakCand>>();
        BeginInstanceBiome(at.X, at.Z);
        foreach (var (it, sub, ids) in subs)
        {
            long tid = it.Go.m_Transform?.m_PathID ?? 0;
            if (consumed.Contains(tid)) continue;
            string key = it.Mesh + "|" + string.Join(",", sub.Select(s => s.mesh).OrderBy(x => x, System.StringComparer.Ordinal));
            if (!candCache.TryGetValue(key, out var cands)) candCache[key] = cands = BreakFindCands(it.Mesh, it.Go.m_Name, sub, job.Path);
            if (_breakChoices.TryGetValue(key, out var pre))
            {
                if (string.IsNullOrEmpty(pre)) { job.Skipped++; continue; }
                job.Parts.Add((pre, BreakPlaceXf(it, cands.FirstOrDefault(c => c.Path == pre) ?? new BreakCand { Path = pre }))); job.Chosen++;
                continue;
            }
            if (!resolved.TryGetValue(key, out var r))
            {
                var ex = cands.FirstOrDefault(c => c.Exact);
                BreakQuestion q = null;
                if (ex == null && cands.Count > 0 && (cands[0].HasMesh || cands[0].Score >= 0.5f))
                    q = new BreakQuestion { Key = key, Mesh = it.Mesh, GoName = it.Go.m_Name, Cands = cands.Take(12).ToList() };
                resolved[key] = r = (ex, q);
                if (q != null) job.Questions.Add(q);
            }
            if (r.exact != null)
            {
                job.Parts.Add((r.exact.Path, BreakPlaceXf(it, r.exact))); job.MeshMatched++;
                foreach (var id in ids) if (id != tid) consumed.Add(id);   // the matched prefab brings the whole subtree
            }
            else if (r.q != null) r.q.Items.Add(it);
        }
        GD.Print($"[break] mesh scan: {items.Count} unmatched mesh object(s), {job.MeshMatched} matched exactly, {job.Questions.Count} uncertain type(s) ({job.Questions.Sum(q => q.Items.Count)} objects), {job.Chosen} from remembered choices, {sw.ElapsedMilliseconds} ms");
    }

    void BreakApplyAnswer(BreakJob job, BreakQuestion q, string path)
    {
        if (string.IsNullOrEmpty(path)) { job.Skipped += q.Items.Count; return; }
        var c = q.Cands.FirstOrDefault(x => x.Path == path) ?? new BreakCand { Path = path };
        foreach (var it in q.Items) job.Parts.Add((path, BreakPlaceXf(it, c)));
        job.Chosen += q.Items.Count;
    }

    // ---------------------------------------------------------------- ask dialog
    PanelContainer _breakDlg; Label _breakDlgInfo; ItemList _breakDlgList; CheckBox _breakDlgRemember;
    SubViewport _breakVpA, _breakVpB; Node3D _breakRootA, _breakRootB; Camera3D _breakCamA, _breakCamB;
    TaskCompletionSource<string> _breakTcs; BreakQuestion _breakDlgQ;
    const string BreakAnsSkipAll = "\u0001skipall", BreakAnsCancel = "\u0001cancel";

    async void BreakAskThenCommit(BreakJob job)
    {
        bool cancel = false;
        for (int i = 0; i < job.Questions.Count; i++)
        {
            var q = job.Questions[i];
            if (_breakChoices.TryGetValue(q.Key, out var pre)) { BreakApplyAnswer(job, q, pre); continue; }
            string ans = await BreakAsk(job, q, i);
            if (ans == BreakAnsCancel) { cancel = true; break; }
            if (ans == BreakAnsSkipAll) { for (int k = i; k < job.Questions.Count; k++) job.Skipped += job.Questions[k].Items.Count; break; }
            if (_breakDlgRemember.ButtonPressed) _breakChoices[q.Key] = ans;
            BreakApplyAnswer(job, q, ans);
        }
        if (_breakDlg != null) _breakDlg.Visible = false;
        _breakDlgQ = null;
        if (cancel) { if (_status != null) _status.Text = "break cancelled"; GD.Print("[break] cancelled"); return; }
        await BreakCommitUi(job);   // PrefabBreakUi.cs: progress window for big breaks
    }

    Task<string> BreakAsk(BreakJob job, BreakQuestion q, int index)
    {
        if (_breakDlg == null) BuildBreakDialog();
        _breakDlgQ = q;
        _breakDlgInfo.Text = $"Question {index + 1} of {job.Questions.Count} — breaking '{System.IO.Path.GetFileNameWithoutExtension(job.Path)}'.\n"
            + $"Object '{q.GoName}' (mesh '{q.Mesh}', {q.Items.Count} cop{(q.Items.Count == 1 ? "y" : "ies")}) has no pooled prefab with exactly the same meshes. "
            + "Pick the prefab to put there, or skip it.";
        _breakDlgList.Clear();
        foreach (var c in q.Cands)
        {
            string why = c.HasMesh ? $"uses this mesh ({c.MeshCount} mesh{(c.MeshCount == 1 ? "" : "es")})" : $"name {c.Score * 100f:F0}% alike";
            _breakDlgList.AddItem($"{System.IO.Path.GetFileNameWithoutExtension(c.Path)}   —   {why}");
            _breakDlgList.SetItemTooltip(_breakDlgList.ItemCount - 1, c.Path);
        }
        if (q.Cands.Count > 0) { _breakDlgList.Select(0); BreakPreviewCand(0); }
        BreakPreviewFill(_breakVpA, _breakRootA, _breakCamA, () => q.Items.Count > 0 && BreakShimMesh(q.Items[0].Go) is { } shm ? BreakShimPreview(shm) : q.Items.Count > 0 ? PlacePrefabXf(q.Items[0].Go, q.Items[0].Go.m_Name ?? "part", GTransform.Identity) : null);
        _breakDlg.Visible = true; _breakDlg.MoveToFront();
        _breakTcs = new TaskCompletionSource<string>();
        GD.Print($"[break] asking about '{q.GoName}' mesh '{q.Mesh}' ×{q.Items.Count}: {string.Join(", ", q.Cands.Take(5).Select(c => System.IO.Path.GetFileNameWithoutExtension(c.Path) + (c.HasMesh ? "*" : "")))}");
        return _breakTcs.Task;
    }

    void BreakAnswer(string a) { var t = _breakTcs; _breakTcs = null; t?.TrySetResult(a); }

    void BreakPreviewCand(long ix)
    {
        var q = _breakDlgQ;
        if (q == null || ix < 0 || ix >= q.Cands.Count) return;
        string p = q.Cands[(int)ix].Path;
        BreakPreviewFill(_breakVpB, _breakRootB, _breakCamB, () => { var go = ResolveDataGo(p); return go == null ? null : PlacePrefab(go, p, Vector3.Zero, 0f); });
    }

    void BreakPreviewFill(SubViewport vp, Node3D root, Camera3D cam, System.Func<Node3D> make)
    {
        foreach (var c in root.GetChildren()) { root.RemoveChild(c); c.QueueFree(); }
        Node3D node = null;
        try { node = make(); } catch (System.Exception ex) { GD.Print($"[break] preview: {ex.Message}"); }
        if (node == null) return;
        root.AddChild(node);
        // frame the model, not light cones / flares / volumes that dwarf it: drop boxes far larger than the median
        var boxes = node.FindChildren("*", "MeshInstance3D", true, false).Append(node)
            .Where(n => n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
            .Select(n => WorldAabb((MeshInstance3D)n)).ToList();
        if (boxes.Count == 0) return;
        var sizes = boxes.Select(x => x.Size.Length()).OrderBy(x => x).ToList();
        float med = sizes[sizes.Count / 2];
        GAABB b = default; bool any = false;
        foreach (var wb in boxes) if (boxes.Count < 3 || wb.Size.Length() <= med * 4f + 0.5f) { b = any ? b.Merge(wb) : wb; any = true; }
        if (!any) return;
        var ctr = b.GetCenter(); float dist = Mathf.Max(b.Size.Length(), 0.3f) * 1.3f;
        cam.Position = ctr + new Vector3(dist * 0.55f, dist * 0.6f, dist * 0.55f);
        cam.LookAt(ctr, Vector3.Up);
    }

    (SubViewport, Node3D, Camera3D) BreakMakeVp()
    {
        var vp = new SubViewport { Size = new Vector2I(320, 220), OwnWorld3D = true, TransparentBg = false };
        vp.Set("update_mode", 4);
        var env = new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.12f, 0.14f, 0.17f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.7f, 0.72f, 0.75f), AmbientLightEnergy = 0.8f } };
        vp.AddChild(env);
        vp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55f, 30f, 0f), LightEnergy = 1f });
        vp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-20f, -140f, 0f), LightEnergy = 0.4f });
        var root = new Node3D(); vp.AddChild(root);
        var cam = new Camera3D { Current = true, Near = 0.02f, Far = 5000f, Fov = 45f }; vp.AddChild(cam);
        return (vp, root, cam);
    }

    void BuildBreakDialog()
    {
        _breakDlg = new PanelContainer { Name = "BreakAsk", Position = new Vector2(380, 120) };
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        _breakDlgInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(660, 0) };
        v.AddChild(_breakDlgInfo);
        var pv = new HBoxContainer(); pv.AddThemeConstantOverride("separation", 10);
        TextureRect Pane(string title, SubViewport vp)
        {
            var box = new VBoxContainer();
            box.AddChild(new Label { Text = title });
            var tr = new TextureRect { CustomMinimumSize = new Vector2(320, 220), StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, Texture = vp.GetTexture() };
            box.AddChild(tr); pv.AddChild(box);
            return tr;
        }
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        (_breakVpA, _breakRootA, _breakCamA) = BreakMakeVp(); _uiLayer.AddChild(_breakVpA);
        (_breakVpB, _breakRootB, _breakCamB) = BreakMakeVp(); _uiLayer.AddChild(_breakVpB);
        Pane("In the prefab being broken", _breakVpA);
        Pane("Selected candidate", _breakVpB);
        v.AddChild(pv);
        _breakDlgList = new ItemList { CustomMinimumSize = new Vector2(660, 170), SelectMode = ItemList.SelectModeEnum.Single };
        _breakDlgList.ItemSelected += ix => BreakPreviewCand(ix);
        _breakDlgList.ItemActivated += ix => BreakUseSelected();
        v.AddChild(_breakDlgList);
        _breakDlgRemember = new CheckBox { Text = "Remember this choice for the session", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        v.AddChild(_breakDlgRemember);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 8);
        Button B(string t, string tip, System.Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; row.AddChild(b); return b; }
        B("Use selected", "Place the selected prefab at every copy of this object", BreakUseSelected);
        B("Skip", "Leave this object out", () => BreakAnswer(""));
        B("Skip all remaining", "Leave out this and every remaining uncertain object", () => BreakAnswer(BreakAnsSkipAll));
        B("Cancel break", "Keep the prefab as it is", () => BreakAnswer(BreakAnsCancel));
        v.AddChild(row);
        _breakDlg.AddChild(v);
        MakeFloating(_breakDlg, "Break prefab — choose a match", 680, 0);
        _breakDlg.Visible = false;
    }

    void BreakUseSelected()
    {
        var q = _breakDlgQ;
        var sel = _breakDlgList.GetSelectedItems();
        if (q == null || sel.Length == 0 || sel[0] >= q.Cands.Count) { BreakAnswer(""); return; }
        BreakAnswer(q.Cands[sel[0]].Path);
    }


    Inst BreakDbgPlace(string path, GTransform xf, int grade = -1)
    {
        var go = ResolveDataGo(path);
        if (go == null) return null;
        if (grade >= 0) _blockBuildGrade = grade;
        Node3D node;
        try { node = PlacePrefabXf(go, path, xf); } finally { _blockBuildGrade = 0; }
        if (node == null) return null;
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        if (grade >= 0) _blockGrade[ins] = grade;
        Push(new PlaceOp(this, ins, world));
        return ins;
    }


}
