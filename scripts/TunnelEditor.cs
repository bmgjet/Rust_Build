using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GQuat = Godot.Quaternion;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Train tunnel layout editor.
// Rust lays train tunnels on a 216 m grid (GenerateDungeonGrid): each cell is one prefab from autospawn/tunnel,
// tunnel-station or tunnel-upwards, every connection side carries a track variant (0/1), and where two
// neighbours disagree a tunnel-transition prefab sits on the shared edge. Entrances (tunnel-entrance, at the
// surface) are joined to an upwards cell by a chain of tunnel-link prefabs found with Rust's own socket-matching
// search (the game's socket-matching link generator).
//
// The editor never keeps its own copy of the layout: it re-reads the cells from the placed prefabs (TunScan), so
// undo/redo, save and load all stay in sync. An edit builds a new layout, picks pieces (keeping existing ones and
// avoiding variant mismatches where it can) and replaces only the prefabs that changed, as one undo step.
// All tunnel maths below is in Unity space (x, y, z with +z = north); UnityToGodotXf converts for placement.
public partial class Main
{
    const string TunRoot = "assets/bundled/prefabs/autospawn/";
    const float TunCell = 216f, TunLinkHeight = 1.5f, TunLinkRadius = 3f;
    static readonly (int di, int dj)[] TunDirs = { (0, 1), (1, 0), (0, -1), (-1, 0) };   // N E S W
    static readonly string[] TunDirName = { "n", "e", "s", "w" };
    static readonly string[] TunUpStyles = { "b1", "b2", "b3", "b4", "b5", "b6", "bb1", "bb2", "bb3", "bb4", "bb5", "bb6" };
    static readonly string[] TunEntranceNames = { "entrance_bunker_a", "entrance_bunker_b", "entrance_bunker_c", "entrance_bunker_d" };

    sealed class TunPiece { public string Path, Folder, Name; public int Mask; public int[] Var = new int[4]; }
    sealed class TunLinkDef { public string Path; public Vector3 UpPos, DownPos; public GQuat UpRot = GQuat.Identity, DownRot = GQuat.Identity; public int UpType, DownType, Priority, Rotation; }
    sealed class TunSpec { public int Mask; public int Kind; public string Up; public TunSpec Clone() => new TunSpec { Mask = Mask, Kind = Kind, Up = Up }; }   // Kind 0 tunnel, 1 station, 2 upwards
    sealed class TunSeg { public Vector3 Pos; public GQuat Rot = GQuat.Identity; public TunLinkDef Link; }

    List<TunPiece> _tunPieces; Dictionary<string, TunPiece> _tunPieceByPath;
    readonly Dictionary<string, TunLinkDef> _tunLinkDefs = new();
    List<TunLinkDef> _tunLinkPrefabs;

    bool _tunnelMode; int _tunTool;                     // 0 draw, 1 erase, 2 select, 3 entrance
    float _tunDepth = 63f, _tunPhase; bool _tunPhaseKnown;
    readonly Dictionary<(int, int), Inst> _tunCellInst = new();
    readonly Dictionary<(int, int), TunSpec> _tunModel = new();
    readonly Dictionary<(int, int), Inst> _tunTransInst = new();   // keyed by doubled cell coords of the edge midpoint
    readonly List<Inst> _tunEntrances = new(), _tunLinks = new();
    readonly HashSet<(int, int)> _tunInvalid = new();
    readonly Dictionary<(int, int), TunSpec> _tunPending = new();   // drawn cells with no valid piece yet (dead ends) — kept until finished or undone
    (int, int)? _tunHover, _tunSel, _tunStrokeLast; bool _tunStroking, _tunStrokeChanged;
    int _tunEntranceType; float _tunEntranceYaw; int _tunUpStyle;

    PanelContainer _tunPanel; Label _tunStatus, _tunSelInfo; SpinBox _tunDepthSpin; VBoxContainer _tunSelBox;
    OptionButton _tunUpOpt; Button[] _tunToolBtns; CheckBox _tunXray;
    MeshInstance3D _tunOverlay; ImmediateMesh _tunMesh;

    // ---- piece / link catalogue (read from the bundles once) ----
    bool EnsureTunnelCatalogue()
    {
        if (_tunPieces != null) return _tunPieces.Count > 0;
        _tunPieces = new List<TunPiece>(); _tunPieceByPath = new Dictionary<string, TunPiece>(System.StringComparer.OrdinalIgnoreCase);
        if (bundles == null) return false;
        foreach (var path in pool.Paths.Where(p => p.StartsWith(TunRoot + "tunnel", System.StringComparison.OrdinalIgnoreCase)).OrderBy(p => p))
        {
            string rest = path.Substring(TunRoot.Length);
            int slash = rest.IndexOf('/'); if (slash < 0) continue;
            string folder = rest.Substring(0, slash);
            if (folder != "tunnel" && folder != "tunnel-station" && folder != "tunnel-upwards" && folder != "tunnel-transition") continue;
            var go = ResolveDataGo(path);
            var d = go == null ? null : FindMBFields(go, "DungeonGridCell");
            if (d == null) continue;
            var p = new TunPiece { Path = path, Folder = folder, Name = System.IO.Path.GetFileNameWithoutExtension(path) };
            string[] keys = { "North", "East", "South", "West" };
            for (int k = 0; k < 4; k++)
            {
                if (ToInt(d, keys[k]) != 0) p.Mask |= 1 << k;
                p.Var[k] = ToInt(d, keys[k] + "Variant");
            }
            _tunPieces.Add(p); _tunPieceByPath[path] = p;
        }
        _tunLinkPrefabs = new List<TunLinkDef>();
        foreach (var path in pool.Paths.Where(p => p.StartsWith(TunRoot + "tunnel-link/", System.StringComparison.OrdinalIgnoreCase)).OrderBy(p => p))
        {
            var ld = TunLinkDefFor(path);
            if (ld != null) _tunLinkPrefabs.Add(ld);
        }
        // Rust: OrderByDescending(Priority) — a stable sort, so equal priorities keep folder order
        _tunLinkPrefabs = _tunLinkPrefabs.OrderByDescending(l => l.Priority).ToList();
        GD.Print($"[tunnel] catalogue: {_tunPieces.Count} cell pieces, {_tunLinkPrefabs.Count} link pieces");
        return _tunPieces.Count > 0;
    }

    static int ToInt(System.Collections.IDictionary d, string k)
    {
        try { return d != null && d.Contains(k) ? System.Convert.ToInt32(d[k]) : 0; } catch { return 0; }
    }

    // First MonoBehaviour of script class `cls` in the hierarchy (self first, then children depth-first, like
    // Unity's GetComponentInChildren). Returns its serialized fields.
    System.Collections.IDictionary FindMBFields(GameObject go, string cls) => FindMB(go, cls, 0)?.fields;

    (MonoBehaviour mb, System.Collections.IDictionary fields)? FindMB(GameObject go, string cls, int depth)
    {
        if (go == null || depth > 24) return null;
        go.EnsureLinks();
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
            if (!mb.m_Script.TryGet(out var ms) || ms.m_ClassName != cls) continue;
            try { if (mb.ToType() is System.Collections.IDictionary t) return (mb, t); } catch { }
        }
        var ut = go.m_Transform;
        if (ut != null)
            foreach (var cr in ut.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo))
                {
                    var r = FindMB(cgo, cls, depth + 1);
                    if (r != null) return r;
                }
        return null;
    }

    // DungeonGridLink of a prefab (GetComponentInChildren). Socket poses are the socket transforms' LOCAL
    // position/rotation, exactly as Rust's link generator reads them.
    TunLinkDef TunLinkDefFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_tunLinkDefs.TryGetValue(path, out var cached)) return cached;
        TunLinkDef def = null;
        var go = ResolveDataGo(path);
        var found = go == null ? null : FindMB(go, "DungeonGridLink", 0);
        if (found != null)
        {
            var (mb, f) = found.Value;
            def = new TunLinkDef { Path = path, UpType = ToInt(f, "UpType"), DownType = ToInt(f, "DownType"), Priority = ToInt(f, "Priority"), Rotation = ToInt(f, "Rotation") };
            bool ReadSocket(string key, out Vector3 pos, out GQuat rot)
            {
                pos = Vector3.Zero; rot = GQuat.Identity;
                if (!f.Contains(key) || f[key] is not System.Collections.IDictionary pp) return false;
                long pid = System.Convert.ToInt64(pp["m_PathID"]); int fid = System.Convert.ToInt32(pp["m_FileID"]);
                if (pid == 0) return false;
                var ptr = new PPtr<AssetStudio.Transform>(fid, pid, mb.assetsFile);
                if (!ptr.TryGet(out var t)) return false;
                pos = new Vector3(t.m_LocalPosition.X, t.m_LocalPosition.Y, t.m_LocalPosition.Z);
                rot = new GQuat(t.m_LocalRotation.X, t.m_LocalRotation.Y, t.m_LocalRotation.Z, t.m_LocalRotation.W).Normalized();
                return true;
            }
            ReadSocket("UpSocket", out def.UpPos, out def.UpRot);
            ReadSocket("DownSocket", out def.DownPos, out def.DownRot);
        }
        _tunLinkDefs[path] = def;
        return def;
    }

    // ---- Unity <-> Godot helpers (z negated; quaternion x,y negated) ----
    static GTransform UnityToGodotXf(Vector3 up, GQuat uq) => new GTransform(new Basis(new GQuat(-uq.X, -uq.Y, uq.Z, uq.W).Normalized()), new Vector3(up.X, up.Y, -up.Z));
    static GQuat InstUnityRot(Inst ins)
    {
        var q = ins.Node.GlobalTransform.Basis.Orthonormalized().GetRotationQuaternion();
        return new GQuat(-q.X, -q.Y, q.Z, q.W).Normalized();
    }
    static float QAngle(GQuat a, GQuat b)
    {
        float d = Mathf.Min(Mathf.Abs(a.Dot(b)), 1f);
        return d > 0.999999f ? 0f : Mathf.RadToDeg(Mathf.Acos(d) * 2f);
    }
    static bool VZero(Vector3 v) => v.LengthSquared() < 1e-10f;   // Unity Vector3 == operator tolerance

    // ---- grid ----
    void TunComputePhase()
    {
        if (_tunPhaseKnown) return;
        // Rust: WorldSpaceGrid(TerrainMeta.Size.x * 2, CellSize) — odd cell count => centres on multiples of 216
        int count = Mathf.CeilToInt(Mathf.Max(_heightSize * 2f, 1000f) / TunCell);
        float offset = count * 0.5f - 0.5f;
        _tunPhase = Mathf.PosMod(-offset * TunCell, TunCell);
    }
    Vector3 TunCellCentre((int i, int j) c) => new Vector3(c.i * TunCell + _tunPhase, -_tunDepth, c.j * TunCell + _tunPhase);   // Unity space
    (int, int) TunCellAt(float ux, float uz) => (Mathf.RoundToInt((ux - _tunPhase) / TunCell), Mathf.RoundToInt((uz - _tunPhase) / TunCell));

    static string TunFolderOf(string path)
    {
        if (path == null || !path.StartsWith(TunRoot, System.StringComparison.OrdinalIgnoreCase)) return null;
        string rest = path.Substring(TunRoot.Length);
        int s = rest.IndexOf('/');
        return s < 0 ? null : rest.Substring(0, s).ToLowerInvariant();
    }

    // Re-read the layout from the placed prefabs.
    void TunScan()
    {
        EnsureTunnelCatalogue();
        _tunCellInst.Clear(); _tunTransInst.Clear(); _tunEntrances.Clear(); _tunLinks.Clear(); _tunModel.Clear();
        var cells = new List<(Inst ins, Vector3 p, TunPiece pc)>();
        var trans = new List<(Inst ins, Vector3 p)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string path = InstPath(ins);
            string folder = TunFolderOf(path);
            if (folder == null) continue;
            var up = InstUnityPos(ins);
            switch (folder)
            {
                case "tunnel": case "tunnel-station": case "tunnel-upwards":
                    if (_tunPieceByPath.TryGetValue(path, out var pc)) cells.Add((ins, up, pc));
                    break;
                case "tunnel-transition": trans.Add((ins, up)); break;
                case "tunnel-entrance": _tunEntrances.Add(ins); break;
                case "tunnel-link": _tunLinks.Add(ins); break;
            }
        }
        if (cells.Count > 0)
        {
            _tunPhase = Mathf.PosMod(cells[0].p.X, TunCell); _tunPhaseKnown = true;
            _tunDepth = Mathf.Round(-cells[0].p.Y);
        }
        TunComputePhase();
        foreach (var (ins, p, pc) in cells)
        {
            var key = TunCellAt(p.X, p.Z);
            _tunCellInst[key] = ins;
            int kind = pc.Folder == "tunnel-station" ? 1 : pc.Folder == "tunnel-upwards" ? 2 : 0;
            _tunModel[key] = new TunSpec { Mask = pc.Mask, Kind = kind, Up = kind == 2 ? pc.Name.Substring("intersection-".Length) : null };
        }
        foreach (var kv in _tunPending) if (!_tunModel.ContainsKey(kv.Key)) _tunModel[kv.Key] = kv.Value.Clone();
        foreach (var (ins, p) in trans)
            _tunTransInst[(Mathf.RoundToInt((p.X - _tunPhase) / (TunCell * 0.5f)), Mathf.RoundToInt((p.Z - _tunPhase) / (TunCell * 0.5f)))] = ins;
        TunValidate(_tunModel);
        TunRedraw(); TunUpdateStatus();
    }

    // ---- piece choice ----
    IEnumerable<TunPiece> TunCandidates(TunSpec s)
    {
        if (s.Kind == 2 && s.Up != null)
            return _tunPieces.Where(p => p.Folder == "tunnel-upwards" && p.Name == "intersection-" + s.Up && p.Mask == s.Mask);
        string folder = s.Kind == 1 ? "tunnel-station" : "tunnel";
        return _tunPieces.Where(p => p.Folder == folder && p.Mask == s.Mask);
    }

    void TunValidate(Dictionary<(int, int), TunSpec> model)
    {
        _tunInvalid.Clear();
        foreach (var kv in model)
            if (!TunCandidates(kv.Value).Any()) _tunInvalid.Add(kv.Key);
    }

    // Greedy BFS: each cell takes the candidate that agrees with the most already-chosen neighbour variants
    // (fewest transitions), preferring the piece already placed there; ties are spread by a cell hash.
    Dictionary<(int, int), TunPiece> TunSolve(Dictionary<(int, int), TunSpec> model)
    {
        var chosen = new Dictionary<(int, int), TunPiece>();
        var seen = new HashSet<(int, int)>();
        foreach (var start in model.Keys.OrderBy(k => k.Item1).ThenBy(k => k.Item2))
        {
            if (!seen.Add(start)) continue;
            var q = new Queue<(int, int)>(); q.Enqueue(start);
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                var spec = model[c];
                string cur = _tunCellInst.TryGetValue(c, out var ci) ? InstPath(ci) : null;
                TunPiece best = null; int bestScore = int.MinValue;
                int h = (int)((uint)(c.Item1 * 73856093 ^ c.Item2 * 19349663) % 1000u);
                int n = 0;
                foreach (var pc in TunCandidates(spec))
                {
                    int score = string.Equals(pc.Path, cur, System.StringComparison.OrdinalIgnoreCase) ? 100 : 0;   // untouched cells keep their piece (edits stay local)
                    for (int d = 0; d < 4; d++)
                    {
                        if ((spec.Mask & (1 << d)) == 0) continue;
                        var nb = (c.Item1 + TunDirs[d].di, c.Item2 + TunDirs[d].dj);
                        if (chosen.TryGetValue(nb, out var np) && (np.Mask & (1 << ((d + 2) & 3))) != 0)
                            score += np.Var[(d + 2) & 3] == pc.Var[d] ? 10 : 0;
                    }
                    score = score * 1000 + (h + n * 337) % 1000; n++;
                    if (score > bestScore) { bestScore = score; best = pc; }
                }
                if (best != null) chosen[c] = best;
                for (int d = 0; d < 4; d++)
                {
                    if ((spec.Mask & (1 << d)) == 0) continue;
                    var nb = (c.Item1 + TunDirs[d].di, c.Item2 + TunDirs[d].dj);
                    if (model.ContainsKey(nb) && seen.Add(nb)) q.Enqueue(nb);
                }
            }
        }
        return chosen;
    }

    // Edge transitions: where two connected neighbours disagree on the variant, Rust places
    // transition-sn/we at the edge midpoint (verified on NZNaval: t.S = south cell's N variant, t.N = north
    // cell's S variant; t.W = west cell's E variant, t.E = east cell's W variant).
    Dictionary<(int, int), TunPiece> TunTransitions(Dictionary<(int, int), TunPiece> chosen)
    {
        var res = new Dictionary<(int, int), TunPiece>();
        foreach (var kv in chosen)
        {
            var (i, j) = kv.Key; var a = kv.Value;
            // north edge
            if ((a.Mask & 1) != 0 && chosen.TryGetValue((i, j + 1), out var b) && (b.Mask & 4) != 0 && a.Var[0] != b.Var[2])
            {
                var t = _tunPieces.FirstOrDefault(p => p.Folder == "tunnel-transition" && p.Mask == 5 && p.Var[2] == a.Var[0] && p.Var[0] == b.Var[2]);
                if (t != null) res[(i * 2, j * 2 + 1)] = t;
            }
            // east edge
            if ((a.Mask & 2) != 0 && chosen.TryGetValue((i + 1, j), out var e) && (e.Mask & 8) != 0 && a.Var[1] != e.Var[3])
            {
                var t = _tunPieces.FirstOrDefault(p => p.Folder == "tunnel-transition" && p.Mask == 10 && p.Var[3] == a.Var[1] && p.Var[1] == e.Var[3]);
                if (t != null) res[(i * 2 + 1, j * 2)] = t;
            }
        }
        return res;
    }

    Inst TunPlace(string path, Vector3 upos, GQuat urot, List<IUndoable> ops)
    {
        var go = ResolveDataGo(path);
        if (go == null) { GD.Print($"[tunnel] cannot resolve {path}"); return null; }
        var node = PlacePrefabXf(go, path, UnityToGodotXf(upos, urot));
        if (node == null) return null;
        world.AddChild(node);
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        ops.Add(new PlaceOp(this, ins, world));
        return ins;
    }

    void TunRemove(Inst ins, List<IUndoable> ops)
    {
        if (!InstAlive(ins)) return;
        var parent = ins.Node.GetParent() as Node3D;
        ins.Deleted = true;
        deletedMapIndices.Add(ins.MapIndex);
        if (parent != null && ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
        if (parent != null) ops.Add(new DeleteOp(this, ins, parent));
        if (_selected == ins) Select(null);
    }

    // Make the placed prefabs match `model` (cells + transitions) as one undo step.
    int TunApply(Dictionary<(int, int), TunSpec> model, string label)
    {
        if (!EnsureTunnelCatalogue()) return 0;
        TunValidate(model);
        var chosen = TunSolve(model);
        var trans = TunTransitions(chosen);
        var ops = new List<IUndoable>();
        int placed = 0, removed = 0;
        foreach (var kv in _tunCellInst.ToList())
        {
            bool keep = chosen.TryGetValue(kv.Key, out var pc) && string.Equals(InstPath(kv.Value), pc.Path, System.StringComparison.OrdinalIgnoreCase)
                        && (InstUnityPos(kv.Value) - TunCellCentre(kv.Key)).Length() < 0.05f;
            if (keep) continue;
            TunRemove(kv.Value, ops); _tunCellInst.Remove(kv.Key); removed++;
        }
        foreach (var kv in chosen)
        {
            if (_tunCellInst.ContainsKey(kv.Key)) continue;
            var ins = TunPlace(kv.Value.Path, TunCellCentre(kv.Key), GQuat.Identity, ops);
            if (ins != null) { _tunCellInst[kv.Key] = ins; placed++; }
        }
        Vector3 EdgePos((int, int) k) => new Vector3(k.Item1 * TunCell * 0.5f + _tunPhase, -_tunDepth, k.Item2 * TunCell * 0.5f + _tunPhase);
        foreach (var kv in _tunTransInst.ToList())
        {
            bool keep = trans.TryGetValue(kv.Key, out var tp) && string.Equals(InstPath(kv.Value), tp.Path, System.StringComparison.OrdinalIgnoreCase)
                        && (InstUnityPos(kv.Value) - EdgePos(kv.Key)).Length() < 0.05f;
            if (keep) continue;
            TunRemove(kv.Value, ops); _tunTransInst.Remove(kv.Key); removed++;
        }
        foreach (var kv in trans)
        {
            if (_tunTransInst.ContainsKey(kv.Key)) continue;
            var ins = TunPlace(kv.Value.Path, EdgePos(kv.Key), GQuat.Identity, ops);
            if (ins != null) { _tunTransInst[kv.Key] = ins; placed++; }
        }
        _tunPending.Clear();
        foreach (var k in _tunInvalid) _tunPending[k] = model[k].Clone();
        if (ops.Count > 0) Push(new CompositeOp(label, ops));
        GD.Print($"[tunnel] {label}: cells={chosen.Count} transitions={trans.Count} placed={placed} removed={removed} invalid={_tunInvalid.Count}");
        TunScan();
        return placed + removed;
    }

    Dictionary<(int, int), TunSpec> TunModelCopy() => _tunModel.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());

    static bool TunIsStraight(int mask) => mask == 5 || mask == 10;

    // ---- editing ----
    void TunConnect(Dictionary<(int, int), TunSpec> m, (int, int) a, (int, int) b)
    {
        int d = -1;
        for (int k = 0; k < 4; k++) if (a.Item1 + TunDirs[k].di == b.Item1 && a.Item2 + TunDirs[k].dj == b.Item2) d = k;
        if (d < 0) return;
        if (!m.TryGetValue(a, out var sa)) m[a] = sa = new TunSpec();
        if (!m.TryGetValue(b, out var sb)) m[b] = sb = new TunSpec();
        sa.Mask |= 1 << d; sb.Mask |= 1 << ((d + 2) & 3);
        foreach (var s in new[] { sa, sb }) if (s.Kind != 0 && !TunIsStraight(s.Mask)) { s.Kind = 0; s.Up = null; }
    }

    void TunErase(Dictionary<(int, int), TunSpec> m, (int, int) c)
    {
        if (!m.Remove(c)) return;
        for (int d = 0; d < 4; d++)
        {
            var nb = (c.Item1 + TunDirs[d].di, c.Item2 + TunDirs[d].dj);
            if (!m.TryGetValue(nb, out var s)) continue;
            s.Mask &= ~(1 << ((d + 2) & 3));
            if (s.Kind != 0 && !TunIsStraight(s.Mask)) { s.Kind = 0; s.Up = null; }
            if (s.Mask == 0) m.Remove(nb);
        }
    }

    Dictionary<(int, int), TunSpec> _tunDraft;   // model being edited during a stroke (applied on release)

    bool TunPickCell(Vector2 mouse, out (int, int) cell)
    {
        cell = default;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        float py = -_tunDepth;
        if (Mathf.Abs(d.Y) < 1e-4f) return false;
        float t = (py - o.Y) / d.Y;
        if (t < 0f) return false;
        var hit = o + d * t;
        cell = TunCellAt(hit.X, -hit.Z);
        return true;
    }

    void TunMouseButton(InputEventMouseButton lb)
    {
        if (lb.Pressed)
        {
            if (_tunTool == 3) { TunPlaceEntranceAtScreen(lb.Position); return; }
            if (!TunPickCell(lb.Position, out var c)) return;
            if (_tunTool == 2) { _tunSel = _tunModel.ContainsKey(c) ? c : null; TunRefreshSel(); TunRedraw(); return; }
            _tunDraft = TunModelCopy(); _tunStroking = true; _tunStrokeChanged = false; _tunStrokeLast = c;
            if (_tunTool == 1 && _tunDraft.ContainsKey(c)) { TunErase(_tunDraft, c); _tunStrokeChanged = true; }
            TunRedraw();
        }
        else if (_tunStroking)
        {
            _tunStroking = false; _tunStrokeLast = null;
            var draft = _tunDraft; _tunDraft = null;
            if (_tunStrokeChanged && draft != null) TunApply(draft, _tunTool == 1 ? "tunnel erase" : "tunnel draw");
            else TunRedraw();
        }
    }

    void TunMouseMove(Vector2 pos)
    {
        if (!TunPickCell(pos, out var c)) return;
        bool changed = _tunHover != c; _tunHover = c;
        if (_tunStroking && _tunDraft != null && _tunStrokeLast is (int, int) last && last != c)
        {
            // walk cell by cell (x first, then z) so fast drags still make a continuous tunnel
            var cur = last;
            while (cur != c)
            {
                var next = cur.Item1 != c.Item1 ? (cur.Item1 + System.Math.Sign(c.Item1 - cur.Item1), cur.Item2) : (cur.Item1, cur.Item2 + System.Math.Sign(c.Item2 - cur.Item2));
                if (_tunTool == 0) TunConnect(_tunDraft, cur, next);
                else if (_tunTool == 1 && _tunDraft.ContainsKey(next)) TunErase(_tunDraft, next);
                cur = next; _tunStrokeChanged = true;
            }
            _tunStrokeLast = c; changed = true;
        }
        if (changed) TunRedraw();
    }

    // ---- entrances & links ----
    void TunPlaceEntranceAtScreen(Vector2 mouse)
    {
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[tunnel] entrance: click the terrain"); return; }
        TunPlaceEntrance(hit.X, -hit.Z, _tunEntranceType, _tunEntranceYaw);
    }

    Inst TunPlaceEntrance(float ux, float uz, int type, float yawDeg)
    {
        string path = TunRoot + "tunnel-entrance/" + TunEntranceNames[Mathf.Clamp(type, 0, 3)] + ".prefab";
        // DungeonGridInfo.SnapPosition: x/z to LinkRadius, y up to the next LinkHeight step above the ground
        ux = Mathf.Round(ux / TunLinkRadius) * TunLinkRadius; uz = Mathf.Round(uz / TunLinkRadius) * TunLinkRadius;
        float h = SampleTerrain(ux, -uz);
        float uy = Mathf.Ceil(h / TunLinkHeight) * TunLinkHeight;
        var ops = new List<IUndoable>();
        var ins = TunPlace(path, new Vector3(ux, uy, uz), new GQuat(Vector3.Up, Mathf.DegToRad(yawDeg)), ops);
        if (ops.Count > 0) Push(ops.Count == 1 ? ops[0] : new CompositeOp("tunnel entrance", ops));
        GD.Print($"[tunnel] entrance {System.IO.Path.GetFileNameWithoutExtension(path)} at Unity ({ux:F0},{uy:F1},{uz:F0}) yaw={yawDeg:F0}");
        TunScan();
        return ins;
    }

    // World (Unity) socket positions of a placed link-bearing prefab.
    (Vector3 up, Vector3 down)? TunSockets(Inst ins)
    {
        var def = TunLinkDefFor(InstPath(ins));
        if (def == null) return null;
        var p = InstUnityPos(ins); var r = InstUnityRot(ins);
        return (p + r * def.UpPos, p + r * def.DownPos);
    }

    // DungeonGridLink.HasDungeonLinks: another link's socket within 0.15 m of one of ours.
    bool TunHasLinks(Inst ins, List<(Vector3 up, Vector3 down)> linkSockets)
    {
        var s = TunSockets(ins);
        if (s == null) return false;
        foreach (var o in linkSockets)
            if (Mathf.Min(Mathf.Min((s.Value.up - o.down).Length(), (s.Value.up - o.up).Length()), Mathf.Min((s.Value.down - o.down).Length(), (s.Value.down - o.up).Length())) < 0.15f) return true;
        return false;
    }

    List<(Vector3 up, Vector3 down)> TunLinkSockets() => _tunLinks.Select(TunSockets).Where(s => s != null).Select(s => s.Value).ToList();

    // Rust's link search (GenerateDungeonGrid path links): grow a chain down
    // from the entrance and up from the tunnel cell until the two socket ends meet — first vertically, then in
    // all axes — always taking the highest-priority piece that brings the ends closer without overshooting.
    bool TunGenerateLink(TunSeg downOrigin, TunSeg upOrigin, ref uint seed, List<TunSeg> downList, List<TunSeg> upList, out float residual)
    {
        TunSeg DownLast() => downList.Count > 0 ? downList[^1] : downOrigin;
        TunSeg UpLast() => upList.Count > 0 ? upList[^1] : upOrigin;
        var val = upOrigin.Pos + upOrigin.Rot * upOrigin.Link.UpPos;
        var val2 = downOrigin.Pos + downOrigin.Rot * downOrigin.Link.DownPos - val;
        var axes = new[] { new Vector3(0, 1, 0), new Vector3(1, 1, 1) };
        foreach (var val3 in axes)
        {
            int num = 0, num2 = 0;
            while (val2.Length() > 1f && (num < 8 || num2 < 8))
            {
                bool flag = num > 2 && num2 > 2;
                bool flag2 = num > 4 && num2 > 4;
                // ---- extend downwards (from the entrance side) ----
                TunLinkDef pick = null; Vector3 val4 = Vector3.Zero; int num3 = int.MinValue; Vector3 pickPos = Vector3.Zero; GQuat pickRot = GQuat.Identity;
                var seg = DownLast();
                var val5 = seg.Pos + seg.Rot * seg.Link.DownPos;
                var val6 = (seg.Rot * seg.Link.DownRot).Normalized();
                foreach (var cand in _tunLinkPrefabs)
                {
                    float num4 = TunRand(ref seed);
                    if (seg.Link.DownType != cand.UpType) continue;
                    if (cand.DownType == 1 && (flag || val3.X != 0f || val3.Z != 0f)) continue;   // Elevator
                    if (cand.DownType == 2 && (val3.X != 0f || val3.Z != 0f)) continue;           // Transition
                    int num5 = !flag ? cand.Priority : 0;
                    if (num3 > num5) continue;
                    var val7 = (val6 * cand.UpRot.Inverse()).Normalized();
                    var val8 = (val7 * cand.DownRot).Normalized();
                    var seg2 = UpLast();
                    var val9 = (seg2.Rot * seg2.Link.UpRot).Normalized();
                    if (cand.Rotation > 0)
                    {
                        if (QAngle(val9, val8) > cand.Rotation) continue;
                        var val10 = (val9 * val8.Inverse()).Normalized();
                        val7 = (val7 * val10).Normalized(); val8 = (val8 * val10).Normalized();
                    }
                    var val11 = val5 - val7 * cand.UpPos;
                    var val12 = val7 * (cand.DownPos - cand.UpPos);
                    var val13 = val2 + val4; var val14 = val2 + val12;
                    float m1 = val13.Length(), m2 = val14.Length();
                    var val15 = val13 * val3; var val16 = val14 * val3;
                    float m3 = val15.Length(), m4 = val16.Length();
                    if (!VZero(val4)) { if (m3 < m4 || (m3 == m4 && m1 < m2) || (m3 == m4 && m1 == m2 && num4 < 0.5f)) continue; }
                    else if (m3 <= m4) continue;
                    if (Mathf.Abs(val16.X) - Mathf.Abs(val15.X) > 0.01f || (Mathf.Abs(val16.X) > 0.01f && val13.X * val14.X < 0f)
                        || Mathf.Abs(val16.Y) - Mathf.Abs(val15.Y) > 0.01f || (Mathf.Abs(val16.Y) > 0.01f && val13.Y * val14.Y < 0f)
                        || Mathf.Abs(val16.Z) - Mathf.Abs(val15.Z) > 0.01f || (Mathf.Abs(val16.Z) > 0.01f && val13.Z * val14.Z < 0f)
                        || (flag && val3.X == 0f && val3.Z == 0f && cand.DownType == 0 && ((Mathf.Abs(val14.X) > 0.01f && Mathf.Abs(val14.X) < 5.9f) || (Mathf.Abs(val14.Z) > 0.01f && Mathf.Abs(val14.Z) < 5.9f))))
                        continue;
                    num3 = num5;
                    if (val3.X == 0f && val3.Z == 0f) { if (!flag && Mathf.Abs(val14.Y) < 8.9f) continue; }
                    else if ((!flag && m4 > 0.01f && (Mathf.Abs(val14.X) < 5.9f || Mathf.Abs(val14.Z) < 5.9f)) || (!flag2 && m4 > 0.01f && (Mathf.Abs(val14.X) < 2.9f || Mathf.Abs(val14.Z) < 2.9f))) continue;
                    if (!flag || !(m4 < 0.01f) || !(m2 < 0.01f) || !(QAngle(val9, val8) > 10f))
                    { pick = cand; val4 = val12; num3 = num5; pickPos = val11; pickRot = val7; }
                }
                if (!VZero(val4)) { downList.Add(new TunSeg { Pos = pickPos, Rot = pickRot, Link = pick }); val2 += val4; }
                else num2++;
                // ---- extend upwards (from the tunnel cell side) ----
                if (val3.X > 0f || val3.Z > 0f)
                {
                    TunLinkDef pick2 = null; Vector3 val17 = Vector3.Zero; int num6 = int.MinValue; Vector3 pos2 = Vector3.Zero; GQuat rot2 = GQuat.Identity;
                    var seg4 = UpLast();
                    var val18 = seg4.Pos + seg4.Rot * seg4.Link.UpPos;
                    var val19 = (seg4.Rot * seg4.Link.UpRot).Normalized();
                    foreach (var cand in _tunLinkPrefabs)
                    {
                        float num7 = TunRand(ref seed);
                        if (seg4.Link.UpType != cand.DownType) continue;
                        if (cand.DownType == 1 && (flag || val3.X != 0f || val3.Z != 0f)) continue;
                        if (cand.DownType == 2 && (val3.X != 0f || val3.Z != 0f)) continue;
                        int num8 = !flag ? cand.Priority : 0;
                        if (num6 > num8) continue;
                        var val20 = (val19 * cand.DownRot.Inverse()).Normalized();
                        var val21 = (val20 * cand.UpRot).Normalized();
                        var seg5 = DownLast();
                        var val22 = (seg5.Rot * seg5.Link.DownRot).Normalized();
                        if (cand.Rotation > 0)
                        {
                            if (QAngle(val22, val21) > cand.Rotation) continue;
                            var val23 = (val22 * val21.Inverse()).Normalized();
                            val20 = (val20 * val23).Normalized(); val21 = (val21 * val23).Normalized();
                        }
                        var val24 = val18 - val20 * cand.DownPos;
                        var val25 = val20 * (cand.UpPos - cand.DownPos);
                        var val26 = val2 - val17; var val27 = val2 - val25;
                        float m5 = val26.Length(), m6 = val27.Length();
                        var val28 = val26 * val3; var val29 = val27 * val3;
                        float m7 = val28.Length(), m8 = val29.Length();
                        if (!VZero(val17)) { if (m7 < m8 || (m7 == m8 && m5 < m6) || (m7 == m8 && m5 == m6 && num7 < 0.5f)) continue; }
                        else if (m7 <= m8) continue;
                        if (Mathf.Abs(val29.X) - Mathf.Abs(val28.X) > 0.01f || (Mathf.Abs(val29.X) > 0.01f && val26.X * val27.X < 0f)
                            || Mathf.Abs(val29.Y) - Mathf.Abs(val28.Y) > 0.01f || (Mathf.Abs(val29.Y) > 0.01f && val26.Y * val27.Y < 0f)
                            || Mathf.Abs(val29.Z) - Mathf.Abs(val28.Z) > 0.01f || (Mathf.Abs(val29.Z) > 0.01f && val26.Z * val27.Z < 0f)
                            || (flag && val3.X == 0f && val3.Z == 0f && cand.UpType == 0 && ((Mathf.Abs(val27.X) > 0.01f && Mathf.Abs(val27.X) < 5.9f) || (Mathf.Abs(val27.Z) > 0.01f && Mathf.Abs(val27.Z) < 5.9f))))
                            continue;
                        num6 = num8;
                        if (val3.X == 0f && val3.Z == 0f) { if (!flag && Mathf.Abs(val27.Y) < 8.9f) continue; }
                        else if ((!flag && m8 > 0.01f && (Mathf.Abs(val27.X) < 5.9f || Mathf.Abs(val27.Z) < 5.9f)) || (!flag2 && m8 > 0.01f && (Mathf.Abs(val27.X) < 2.9f || Mathf.Abs(val27.Z) < 2.9f))) continue;
                        if (!flag || !(m8 < 0.01f) || !(m6 < 0.01f) || !(QAngle(val22, val21) > 10f))
                        { pick2 = cand; val17 = val25; num6 = num8; pos2 = val24; rot2 = val20; }
                    }
                    if (!VZero(val17)) { upList.Add(new TunSeg { Pos = pos2, Rot = rot2, Link = pick2 }); val2 -= val17; }
                    else num++;
                }
                else num++;
            }
        }
        residual = val2.Length();
        return residual <= 1f;
    }

    static float TunRand(ref uint seed)
    {
        // SeedRandom.Value: Wang hash step (only used to break exact ties)
        uint x = seed; x = (x ^ 61u) ^ (x >> 16); x *= 9u; x ^= x >> 4; x *= 0x27d4eb2du; x ^= x >> 15; seed = x;
        return (x & 0xFFFFFF) / 16777216f;
    }

    // DungeonGridInfo.FindClosestUnoccupiedInDirection
    Inst TunClosestEntrance(Vector3 cellPos, Vector3 forward, List<(Vector3, Vector3)> sockets, HashSet<Inst> taken)
    {
        Inst best = null; float bd = float.MaxValue;
        foreach (var e in _tunEntrances)
        {
            if (taken.Contains(e) || TunHasLinks(e, sockets)) continue;
            var p = InstUnityPos(e);
            var dir = new Vector3(p.X - cellPos.X, 0, p.Z - cellPos.Z);
            if (dir.LengthSquared() > 1e-6f && dir.Normalized().Dot(forward) > 0f) continue;
            float dist = new Vector2(p.X - cellPos.X, p.Z - cellPos.Z).Length();
            if (dist < bd) { bd = dist; best = e; }
        }
        return best;
    }

    bool TunPlanLink(Inst cellIns, Inst entrance, ref uint seed, out List<TunSeg> segs, out float residual)
    {
        segs = new List<TunSeg>(); residual = float.MaxValue;
        var cellDef = TunLinkDefFor(InstPath(cellIns));
        var entDef = TunLinkDefFor(InstPath(entrance));
        if (cellDef == null || entDef == null || _tunLinkPrefabs.Count == 0) return false;
        var down = new TunSeg { Pos = InstUnityPos(entrance), Rot = InstUnityRot(entrance), Link = entDef };
        var up = new TunSeg { Pos = InstUnityPos(cellIns), Rot = GQuat.Identity, Link = cellDef };
        var dl = new List<TunSeg>(); var ul = new List<TunSeg>();
        bool ok = TunGenerateLink(down, up, ref seed, dl, ul, out residual);
        segs.AddRange(dl); segs.AddRange(ul);
        return ok;
    }

    // "Build Links": every upwards cell without a link is joined to the closest free entrance behind it.
    int TunBuildLinks(Inst onlyCell = null)
    {
        if (!EnsureTunnelCatalogue()) return 0;
        TunScan();
        var sockets = TunLinkSockets();
        var taken = new HashSet<Inst>();
        var ops = new List<IUndoable>();
        uint seed = (uint)System.Environment.TickCount;
        int built = 0, failed = 0;
        foreach (var kv in _tunCellInst)
        {
            var cellIns = kv.Value;
            if (onlyCell != null && cellIns != onlyCell) continue;
            var cdef = TunLinkDefFor(InstPath(cellIns));
            if (cdef == null || TunHasLinks(cellIns, sockets)) continue;
            var fwd = cdef.DownRot * new Vector3(0, 0, 1);
            var ent = TunClosestEntrance(InstUnityPos(cellIns), fwd, sockets, taken);
            if (ent == null) { GD.Print($"[tunnel] no free entrance for {System.IO.Path.GetFileNameWithoutExtension(InstPath(cellIns))} at {kv.Key}"); failed++; continue; }
            if (!TunPlanLink(cellIns, ent, ref seed, out var segs, out float res))
            { GD.Print($"[tunnel] link search failed {kv.Key} -> {System.IO.Path.GetFileNameWithoutExtension(InstPath(ent))} (gap {res:F1} m)"); failed++; continue; }
            foreach (var s in segs) TunPlace(s.Link.Path, s.Pos, s.Rot, ops);
            taken.Add(ent); built++;
        }
        if (ops.Count > 0) Push(new CompositeOp("tunnel links", ops));
        GD.Print($"[tunnel] links built={built} failed={failed} pieces={ops.Count}");
        if (failed > 0) Notify($"{built} link(s) built, {failed} station(s) not linked: put a free entrance behind the station, 40–140 m away.", LogWarn);
        TunScan();
        return built;
    }

    int TunClearLinks()
    {
        TunScan();
        var ops = new List<IUndoable>();
        foreach (var l in _tunLinks.ToList()) TunRemove(l, ops);
        if (ops.Count > 0) Push(new CompositeOp("clear tunnel links", ops));
        GD.Print($"[tunnel] cleared {ops.Count} link pieces");
        TunScan();
        return ops.Count;
    }

    // ---- overlay ----
    void TunRedraw()
    {
        if (!_tunnelMode) { if (_tunOverlay != null) _tunOverlay.Visible = false; return; }
        if (_tunOverlay == null)
        {
            _tunMesh = new ImmediateMesh();
            _tunOverlay = new MeshInstance3D
            {
                Name = "TunnelOverlay", Mesh = _tunMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true,
                    Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 10, DisableFog = true,
                },
            };
            AddChild(_tunOverlay);
        }
        _tunOverlay.Visible = true;
        var model = _tunDraft ?? _tunModel;
        _tunMesh.ClearSurfaces();
        float y = -_tunDepth + 0.5f;
        Vector3 G(float ux, float uz) => new Vector3(ux, y, -uz);
        // grid
        _tunMesh.SurfaceBegin(Godot.Mesh.PrimitiveType.Lines);
        float half = Mathf.Max(_heightSize, 1000f) * 0.5f;
        int lo = Mathf.FloorToInt((-half - _tunPhase) / TunCell), hi = Mathf.CeilToInt((half - _tunPhase) / TunCell);
        var gc = new Color(0.55f, 0.75f, 1f, 0.22f);
        for (int k = lo; k <= hi; k++)
        {
            float e = (k + 0.5f) * TunCell + _tunPhase;
            _tunMesh.SurfaceSetColor(gc); _tunMesh.SurfaceAddVertex(G(e, -half)); _tunMesh.SurfaceSetColor(gc); _tunMesh.SurfaceAddVertex(G(e, half));
            _tunMesh.SurfaceSetColor(gc); _tunMesh.SurfaceAddVertex(G(-half, e)); _tunMesh.SurfaceSetColor(gc); _tunMesh.SurfaceAddVertex(G(half, e));
        }
        void Box((int, int) c, float inset, Color col)
        {
            var p = TunCellCentre(c); float r = TunCell * 0.5f - inset;
            var a = G(p.X - r, p.Z - r); var b = G(p.X + r, p.Z - r); var cc = G(p.X + r, p.Z + r); var d = G(p.X - r, p.Z + r);
            foreach (var (u, v) in new[] { (a, b), (b, cc), (cc, d), (d, a) }) { _tunMesh.SurfaceSetColor(col); _tunMesh.SurfaceAddVertex(u); _tunMesh.SurfaceSetColor(col); _tunMesh.SurfaceAddVertex(v); }
        }
        if (_tunHover is (int, int) hv) Box(hv, 4f, new Color(1f, 1f, 1f, 0.8f));
        if (_tunSel is (int, int) sv) Box(sv, 10f, new Color(1f, 0.9f, 0.2f, 1f));
        _tunMesh.SurfaceEnd();
        // cells: a thick bar from the centre to each connected side
        bool any = model.Count > 0 || _tunEntrances.Count > 0;
        if (!any) return;
        _tunMesh.SurfaceBegin(Godot.Mesh.PrimitiveType.Triangles);
        void Quad(Vector3 a, Vector3 b, float w, Color col)
        {
            var dir = (b - a); dir.Y = 0; if (dir.LengthSquared() < 1e-6f) return; dir = dir.Normalized();
            var side = new Vector3(-dir.Z, 0, dir.X) * (w * 0.5f);
            var p0 = a - side; var p1 = a + side; var p2 = b + side; var p3 = b - side;
            foreach (var v in new[] { p0, p1, p2, p0, p2, p3 }) { _tunMesh.SurfaceSetColor(col); _tunMesh.SurfaceAddVertex(v); }
        }
        foreach (var kv in model)
        {
            var c = kv.Key; var s = kv.Value;
            var p = TunCellCentre(c); var gp = G(p.X, p.Z);
            bool bad = !TunCandidates(s).Any();
            var col = bad ? new Color(1f, 0.2f, 0.15f, 0.9f) : s.Kind == 1 ? new Color(0.3f, 0.6f, 1f, 0.9f) : s.Kind == 2 ? new Color(0.35f, 0.9f, 0.4f, 0.9f) : new Color(1f, 0.6f, 0.15f, 0.9f);
            for (int d = 0; d < 4; d++)
                if ((s.Mask & (1 << d)) != 0)
                    Quad(gp, G(p.X + TunDirs[d].di * TunCell * 0.5f, p.Z + TunDirs[d].dj * TunCell * 0.5f), s.Kind == 1 ? 34f : 18f, col);
            Quad(gp + new Vector3(-12, 0, 0), gp + new Vector3(12, 0, 0), 24f, col);
            if (s.Kind == 2 && s.Up != null)
            {
                int ed = System.Array.IndexOf(TunDirName, s.Up.Substring(s.Up.Length - 1));
                if (ed >= 0) Quad(gp, G(p.X + TunDirs[ed].di * 60f, p.Z + TunDirs[ed].dj * 60f), 10f, new Color(0.7f, 1f, 0.7f, 1f));
            }
        }
        foreach (var e in _tunEntrances)
        {
            if (!InstAlive(e)) continue;
            var p = InstUnityPos(e); var gp = new Vector3(p.X, -_tunDepth + 0.5f, -p.Z);
            var col = new Color(1f, 0.95f, 0.2f, 0.95f);
            Quad(gp + new Vector3(-14, 0, 0), gp + new Vector3(14, 0, 0), 28f, col);
            Quad(gp, new Vector3(p.X, p.Y, -p.Z), 3f, new Color(1f, 0.95f, 0.2f, 0.5f));   // vertical marker up to the surface
        }
        _tunMesh.SurfaceEnd();
    }

    // ---- panel ----
    void ToggleTunnelMode()
    {
        if (bundles == null) { GD.Print("[tunnel] bundles not loaded"); return; }
        _tunnelMode = !_tunnelMode;
        if (_tunnelMode)
        {
            if (!EnsureTunnelCatalogue()) { GD.Print("[tunnel] no tunnel prefabs found in the bundles"); _tunnelMode = false; return; }
            if (_tunPanel == null) BuildTunnelPanel();
            _tunPanel.Visible = true;
            _tunPhaseKnown = false;
            _tunPending.Clear();
            TunScan();
            if (_tunDepthSpin != null) _tunDepthSpin.SetValueNoSignal(_tunDepth);
        }
        else
        {
            if (_tunPanel != null) _tunPanel.Visible = false;
            _tunStroking = false; _tunDraft = null; _tunSel = null; _tunHover = null;
            if (_tunXray != null && _tunXray.ButtonPressed) { _tunXray.ButtonPressed = false; }
            TunRedraw();
        }
        GD.Print($"[tunnel] editor {(_tunnelMode ? "on" : "off")} cells={_tunModel.Count} entrances={_tunEntrances.Count} links={_tunLinks.Count}");
    }

    void TunSetTool(int t)
    {
        _tunTool = t;
        if (_tunToolBtns != null) for (int i = 0; i < _tunToolBtns.Length; i++) _tunToolBtns[i].ButtonPressed = i == t;
        if (t != 2) { _tunSel = null; TunRefreshSel(); }
        TunRedraw();
    }

    void BuildTunnelPanel()
    {
        var vsz = GetViewport().GetVisibleRect().Size;
        _tunPanel = new PanelContainer { Name = "TunnelPanel", Position = new Vector2(Mathf.Max(260f, vsz.X - 740f), 64), Size = new Vector2(330, 420) };
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "TRAIN TUNNEL EDITOR  [Tools ▸ Train Tunnels]" });
        box.AddChild(new Label { Text = "Draw: drag across grid cells to lay track.\nErase: drag over cells.\nSelect: click a cell (station, shaft, delete).\nEntrance: click the terrain, then Build Links\nto join stations to the nearest entrances.\nRed cells are dead ends (need 2+ connections).", Modulate = new Color(0.8f, 0.85f, 0.9f) });
        var tools = new HBoxContainer();
        string[] names = { "Draw", "Erase", "Select", "Entrance" };
        _tunToolBtns = new Button[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            int k = i;
            var b = new Button { Text = names[i], ToggleMode = true, ButtonPressed = i == 0 };
            b.Pressed += () => TunSetTool(k);
            tools.AddChild(b); _tunToolBtns[i] = b;
        }
        box.AddChild(tools);
        var depthRow = new HBoxContainer();
        depthRow.AddChild(new Label { Text = "Depth (m)" });
        _tunDepthSpin = new SpinBox { MinValue = 18, MaxValue = 450, Step = 9, Value = _tunDepth, CustomMinimumSize = new Vector2(90, 0) };
        depthRow.AddChild(_tunDepthSpin);
        var setDepth = new Button { Text = "Apply depth" };
        setDepth.Pressed += () =>
        {
            float nd = Mathf.Round((float)_tunDepthSpin.Value / 9f) * 9f;
            if (Mathf.IsEqualApprox(nd, _tunDepth)) return;
            _tunDepth = nd; TunApply(TunModelCopy(), "tunnel depth");
        };
        depthRow.AddChild(setDepth);
        box.AddChild(depthRow);

        box.AddChild(new HSeparator());
        _tunSelInfo = new Label { Text = "No cell selected." };
        box.AddChild(_tunSelInfo);
        _tunSelBox = new VBoxContainer();
        var stationBtn = new Button { Text = "Toggle station (straight cells)" };
        stationBtn.Pressed += () => TunEditSel(s => { if (TunIsStraight(s.Mask)) { s.Kind = s.Kind == 1 ? 0 : 1; s.Up = null; } }, "tunnel station");
        _tunSelBox.AddChild(stationBtn);
        var upRow = new HBoxContainer();
        _tunUpOpt = new OptionButton();
        foreach (var st in TunUpStyles) _tunUpOpt.AddItem(st);
        _tunUpOpt.ItemSelected += i => _tunUpStyle = (int)i;
        upRow.AddChild(new Label { Text = "Shaft" }); upRow.AddChild(_tunUpOpt);
        var exitA = new Button { Text = "Side A" }; var exitB = new Button { Text = "Side B" }; var exitNone = new Button { Text = "None" };
        exitA.Pressed += () => TunSetExit(0); exitB.Pressed += () => TunSetExit(1); exitNone.Pressed += () => TunSetExit(-1);
        upRow.AddChild(exitA); upRow.AddChild(exitB); upRow.AddChild(exitNone);
        _tunSelBox.AddChild(upRow);
        var selRow = new HBoxContainer();
        var conn = new Button { Text = "Link station to entrance" };
        conn.Pressed += () => { if (_tunSel is (int, int) c && _tunCellInst.TryGetValue(c, out var ci)) TunBuildLinks(ci); };
        var del = new Button { Text = "Delete cell" };
        del.Pressed += () => { if (_tunSel is (int, int) c) { var m = TunModelCopy(); TunErase(m, c); _tunSel = null; TunApply(m, "tunnel delete"); TunRefreshSel(); } };
        selRow.AddChild(conn); selRow.AddChild(del);
        _tunSelBox.AddChild(selRow);
        _tunSelBox.Visible = false;
        box.AddChild(_tunSelBox);

        box.AddChild(new HSeparator());
        var entRow = new HBoxContainer();
        var entOpt = new OptionButton();
        foreach (var n in TunEntranceNames) entOpt.AddItem(n.Replace("entrance_bunker_", "Bunker "));
        entOpt.ItemSelected += i => _tunEntranceType = (int)i;
        var yaw = new SpinBox { MinValue = 0, MaxValue = 345, Step = 15, Value = 0, Suffix = "°" };
        yaw.ValueChanged += v => _tunEntranceYaw = (float)v;
        entRow.AddChild(new Label { Text = "Entrance" }); entRow.AddChild(entOpt); entRow.AddChild(yaw);
        box.AddChild(entRow);
        var linkRow = new HBoxContainer();
        var build = new Button { Text = "Build Links" }; build.Pressed += () => TunBuildLinks();
        var clear = new Button { Text = "Clear Links" }; clear.Pressed += () => TunClearLinks();
        linkRow.AddChild(build); linkRow.AddChild(clear);
        box.AddChild(linkRow);
        _tunXray = new CheckBox { Text = "Hide terrain (see tunnels)" };
        _tunXray.Toggled += on => { if (_terrainRoot != null) _terrainRoot.Visible = !on; };
        box.AddChild(_tunXray);
        _tunStatus = new Label();
        box.AddChild(_tunStatus);
        var close = new Button { Text = "Close" }; close.Pressed += ToggleTunnelMode;
        box.AddChild(close);
        _tunPanel.AddChild(box);
        _uiLayer.AddChild(_tunPanel);
        MakeFloating(_tunPanel, "Train Tunnels", 330, 420);
        _tunPanel.VisibilityChanged += () => { if (!_tunPanel.Visible && _tunnelMode) ToggleTunnelMode(); };
    }

    void TunEditSel(System.Action<TunSpec> edit, string label)
    {
        if (_tunSel is not (int, int) c) return;
        var m = TunModelCopy();
        if (!m.TryGetValue(c, out var s)) return;
        edit(s);
        TunApply(m, label);
        TunRefreshSel();
    }

    // Upwards cells are straights with a stair exit on one side: SN straights exit e/w, WE straights exit n/s.
    void TunSetExit(int side)
    {
        TunEditSel(s =>
        {
            if (side < 0) { if (s.Kind == 2) { s.Kind = 0; s.Up = null; } return; }
            if (!TunIsStraight(s.Mask)) { GD.Print("[tunnel] shafts go on straight cells"); return; }
            string dir = s.Mask == 5 ? (side == 0 ? "e" : "w") : (side == 0 ? "n" : "s");
            s.Kind = 2; s.Up = TunUpStyles[Mathf.Clamp(_tunUpStyle, 0, TunUpStyles.Length - 1)] + "-" + dir;
        }, "tunnel shaft");
    }

    void TunRefreshSel()
    {
        if (_tunSelInfo == null) return;
        if (_tunSel is (int, int) c && _tunModel.TryGetValue(c, out var s))
        {
            string piece = _tunCellInst.TryGetValue(c, out var ci) ? System.IO.Path.GetFileNameWithoutExtension(InstPath(ci)) : "(no valid piece)";
            var p = TunCellCentre(c);
            _tunSelInfo.Text = $"Cell {c.Item1},{c.Item2}  ({p.X:F0}, {p.Z:F0})  {GridCell(p.X, -p.Z)}\n{piece}  {(s.Kind == 1 ? "station" : s.Kind == 2 ? "shaft " + s.Up : "tunnel")}";
            _tunSelBox.Visible = true;
        }
        else { _tunSelInfo.Text = _tunTool == 2 ? "Click a tunnel cell." : "No cell selected."; _tunSelBox.Visible = false; }
    }

    void TunUpdateStatus()
    {
        if (_tunStatus == null) return;
        int st = _tunModel.Values.Count(s => s.Kind == 1), up = _tunModel.Values.Count(s => s.Kind == 2);
        _tunStatus.Text = $"Cells {_tunModel.Count}  stations {st}  shafts {up}\nTransitions {_tunTransInst.Count}  entrances {_tunEntrances.Count}  link pieces {_tunLinks.Count}"
            + (_tunInvalid.Count > 0 ? $"\n{_tunInvalid.Count} cell(s) red: dead ends need a second connection" : "");
    }




}
