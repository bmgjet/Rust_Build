using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;
using ASM = AssetStudio.Mesh;

namespace RustBuild;

// Prefab sockets: the points where modular prefabs join each other (rail pieces, sewer tunnels, underwater lab modules,
// train tunnel cells and their stair links). Definitions live in an editable JSON file (prefab_sockets.json in the user
// data folder); entries come from the game data:
//   • TrainTrackSpline ends that no other spline of the same prefab continues (rail pieces, train stations, trainyard);
//     the server links two splines whose ends are < 0.1 m / 10° apart, so a joined end sits exactly on the other end,
//     tangent reversed;
//   • DungeonBaseSocket (underwater labs): type Horizontal/Vertical/Pillar, Male/Female; GenerateDungeonBase places a
//     module so its socket's −forward meets the target's forward at the same point (horizontal: kept upright; vertical:
//     8 turns of 45°, pillar: 4 of 90°);
//   • DungeonGridLink UpSocket/DownSocket (train tunnel stairs/entrances): the next link's up socket takes the previous
//     one's down socket pose exactly (same orientation);
//   • DungeonGridCell (train tunnel cells, 216 m grid): North/East/South/West connections on the cell edges;
//   • sewer_tunnel pieces have no socket components: the open ends are found in the LOD0 mesh (bounding-box faces whose
//     centre a ray passes through), socket on the floor at the middle of the opening.
// Coordinates in the file are the prefab's own space in game axes (x right, y up, z forward), rotation as euler degrees.
// File entries win over anything scanned; placed prefabs that are not in the file yet are scanned when Show Sockets
// needs them and added (source "game"). "Rebuild" replaces only "game" entries.
public partial class Main
{
    sealed class PfsDef
    {
        public string Name = "", Type = "default";
        public Vector3 Pos;                 // Godot prefab space
        public Basis Rot = Basis.Identity;  // Godot, orthonormal; forward = −Z
        public bool Male = true, Female = true, Same;
        public float Spin;                  // allowed turn step around the joining axis (0 = fixed)
        public Vector3 Fwd => -Rot.Z;
        public Vector3 Up => Rot.Y;
    }
    sealed class PfsEntry { public string Source = "game"; public List<PfsDef> Sockets = new(); }

    const string PfsFileName = "prefab_sockets.json";
    static string PfsPath => UserFile(PfsFileName);
    readonly Dictionary<string, PfsEntry> _pfsFile = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<PfsDef>> _pfsAuto = new(StringComparer.OrdinalIgnoreCase);   // scanned this session, nothing found → null
    readonly Queue<string> _pfsQueue = new(); readonly HashSet<string> _pfsQueued = new(StringComparer.OrdinalIgnoreCase);
    bool _pfsFileMissing, _pfsNeedFamilies, _pfsDirty; double _pfsDirtyAt; DateTime _pfsFileTime; string _pfsLoadError;

    static readonly string[] PfsFamilyPrefixes =
    {
        "assets/content/structures/train_tracks/", "assets/bundled/prefabs/autospawn/tunnel", "assets/bundled/prefabs/autospawn/underwater-lab",
        "assets/content/structures/sewers/sewer_tunnel", "assets/bundled/prefabs/autospawn/monument/large/trainyard",
    };
    static bool PfsScannable(string p) =>
        (p.StartsWith("assets/bundled/prefabs/autospawn/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("assets/content/structures/", StringComparison.OrdinalIgnoreCase))
        && !p.Contains("/tunnel-transition/", StringComparison.OrdinalIgnoreCase) && !RailScanSkip.Any(s => p.Contains(s, StringComparison.OrdinalIgnoreCase));

    List<PfsDef> PfsLookup(string path, bool queue)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_pfsFile.TryGetValue(path, out var e)) return e.Sockets.Count > 0 ? e.Sockets : null;
        if (_pfsAuto.TryGetValue(path, out var l)) return l;
        if (!PfsScannable(path)) { _pfsAuto[path] = null; return null; }
        if (queue && _pfsQueued.Add(path)) _pfsQueue.Enqueue(path);
        return null;
    }

    // Scan queued prefabs within a time budget; found sockets go into the file (saved a little later).
    void PfsPumpQueue(double budgetMs)
    {
        if (_pfsQueue.Count == 0 || bundles == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_pfsQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < budgetMs)
        {
            var p = _pfsQueue.Dequeue(); _pfsQueued.Remove(p);
            if (_pfsFile.ContainsKey(p)) continue;
            List<PfsDef> l = null;
            try { l = PfsScan(p); } catch (Exception ex) { GD.PrintErr($"[sockets] scan {p}: {ex.Message}"); }
            if (l != null && l.Count > 0) { _pfsFile[p] = new PfsEntry { Source = "game", Sockets = l }; PfsMarkDirty(); }
            else _pfsAuto[p] = null;
        }
        if (_pfsQueue.Count == 0 && _pfsNeedFamilies) { _pfsNeedFamilies = false; PfsMarkDirty(); GD.Print($"[sockets] socket file built from game data: {_pfsFile.Count} prefabs"); }
    }

    void PfsMarkDirty() { _pfsDirty = true; _pfsDirtyAt = Time.GetTicksMsec() / 1000.0; }

    IEnumerable<string> PfsFamilyPaths() => pool == null ? Enumerable.Empty<string>() :
        pool.Paths.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && PfsFamilyPrefixes.Any(f => p.StartsWith(f, StringComparison.OrdinalIgnoreCase))
                              && !p.Contains("/tunnel-transition/", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    void PfsQueueFamilies()
    {
        foreach (var p in PfsFamilyPaths())
            if (!_pfsFile.ContainsKey(p) && _pfsQueued.Add(p)) { _pfsAuto.Remove(p); _pfsQueue.Enqueue(p); }
    }

    // Rebuild: every "game" entry and every family prefab scanned again; "user" entries kept. Returns a summary.
    string PfsRebuild()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var keepUser = _pfsFile.Where(kv => kv.Value.Source != "game").ToList();
        var paths = new HashSet<string>(_pfsFile.Where(kv => kv.Value.Source == "game").Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var p in PfsFamilyPaths()) paths.Add(p);
        foreach (var kv in keepUser) paths.Remove(kv.Key);
        _pfsFile.Clear(); _pfsAuto.Clear(); _pfsQueue.Clear(); _pfsQueued.Clear(); _pfsNeedFamilies = false;
        int found = 0;
        foreach (var p in paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            List<PfsDef> l = null;
            try { l = PfsScan(p); } catch (Exception ex) { GD.PrintErr($"[sockets] scan {p}: {ex.Message}"); }
            if (l != null && l.Count > 0) { _pfsFile[p] = new PfsEntry { Source = "game", Sockets = l }; found++; }
        }
        foreach (var kv in keepUser) _pfsFile[kv.Key] = kv.Value;
        PfsSave();
        string s = $"{found} prefabs from game data + {keepUser.Count} of yours ({sw.ElapsedMilliseconds} ms)";
        GD.Print("[sockets] rebuilt: " + s);
        return s;
    }

    // ---------------- scanning the game data ----------------
    List<PfsDef> PfsScan(string path)
    {
        var res = new List<PfsDef>();
        if (path.Contains("/structures/sewers/sewer_tunnel", StringComparison.OrdinalIgnoreCase)) { PfsScanOpenEnds(path, "sewer", res); return res; }
        var root = ResolveDataGo(path);
        if (root == null) return res;
        var splines = new List<(Vector3[] pts, Vector3 t0, Vector3 t1)>();
        System.Collections.IDictionary cell = null;
        var labs = new List<PfsDef>();
        var stack = new Stack<(GameObject g, bool active)>(); stack.Push((root, true));
        var seen = new HashSet<long>();
        while (stack.Count > 0)
        {
            var (g, active) = stack.Pop();
            if (g == null || !seen.Add(g.m_PathID)) continue;
            g.EnsureLinks();
            bool act = active && (g == root || g.m_IsActive);
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                string cls = ms.m_ClassName;
                if (cls != "DungeonBaseSocket" && cls != "DungeonGridLink" && cls != "DungeonGridCell" && cls != "TrainTrackSpline") continue;
                var f = SimFields(mb);
                if (f == null) continue;
                if (cls == "DungeonBaseSocket")   // GetComponentsInChildren(includeInactive: true)
                {
                    int t = (int)GetF(f, "Type", 0);
                    string tn = t == 1 ? "vertical" : t == 2 ? "pillar" : "horizontal";
                    var x = SimRootXf(g);
                    labs.Add(new PfsDef { Name = g.m_Name ?? "socket", Type = "lab-" + tn, Pos = x.Origin, Rot = x.Basis.Orthonormalized(),
                        Male = GetF(f, "Male", 1f) > 0.5f, Female = GetF(f, "Female", 1f) > 0.5f, Spin = t == 1 ? 45f : t == 2 ? 90f : 0f });
                }
                else if (cls == "DungeonGridLink")
                {
                    foreach (var (key, typeKey, up) in new[] { ("UpSocket", "UpType", true), ("DownSocket", "DownType", false) })
                    {
                        if (!f.Contains(key) || f[key] is not System.Collections.IDictionary pp) continue;
                        long pid = Convert.ToInt64(pp["m_PathID"]); int fid = Convert.ToInt32(pp["m_FileID"]);
                        if (pid == 0) continue;
                        var ptr = new PPtr<AssetStudio.Transform>(fid, pid, mb.assetsFile);
                        if (!ptr.TryGet(out var tr)) continue;
                        var x = SimXfOf(tr);
                        int lt = (int)GetF(f, typeKey, 0);
                        string tname = tr.m_GameObject.TryGet<GameObject>(out var sg) ? sg.m_Name : (up ? "socket-up" : "socket-down");
                        res.Add(new PfsDef { Name = tname, Type = "tunnel-link" + (lt == 1 ? "-elevator" : lt == 2 ? "-transition" : ""), Pos = x.Origin, Rot = x.Basis.Orthonormalized(),
                            Male = up, Female = !up, Same = true });
                    }
                }
                else if (cls == "DungeonGridCell") cell ??= f;
                else if (act && f["points"] is System.Collections.IList pts && pts.Count >= 2)
                {
                    var gx = SimRootXf(g);
                    var tg = f["tangents"] as System.Collections.IList;
                    var arr = new Vector3[pts.Count];
                    for (int i = 0; i < pts.Count; i++) { var u = VolVec3(pts[i]); arr[i] = gx * new Vector3(u.X, u.Y, -u.Z); }
                    Vector3 T(int i) { if (tg == null || i >= tg.Count) return Vector3.Zero; var u = VolVec3(tg[i]); return gx.Basis * new Vector3(u.X, u.Y, -u.Z); }
                    int last = arr.Length - 1;
                    var t0 = T(0); if (t0.LengthSquared() < 1e-8f) t0 = arr[1] - arr[0];
                    var t1 = T(last); if (t1.LengthSquared() < 1e-8f) t1 = arr[last] - arr[last - 1];
                    splines.Add((arr, (-t0).Normalized(), t1.Normalized()));
                }
            }
            foreach (var ch in GoChildren(g)) stack.Push((ch, act));
        }
        // lab sockets that sit on another socket of the same prefab are already joined inside it
        for (int i = 0; i < labs.Count; i++)
        {
            bool joined = false;
            for (int j = 0; j < labs.Count && !joined; j++) if (i != j && labs[i].Pos.DistanceTo(labs[j].Pos) < 0.1f && labs[i].Type == labs[j].Type) joined = true;
            if (!joined) res.Add(labs[i]);
        }
        if (cell != null)
        {
            string[] keys = { "North", "East", "South", "West" };
            Vector3[] dirs = { new(0, 0, -1), new(1, 0, 0), new(0, 0, 1), new(-1, 0, 0) };   // Unity +z north = Godot −z
            for (int k = 0; k < 4; k++)
            {
                if ((int)GetF(cell, keys[k], 0) == 0) continue;
                var p = dirs[k] * (TunCell * 0.5f);
                // track height at that edge (the cell's spline ends there), else the cell origin height
                float y = 0f; int n = 0;
                foreach (var s in splines) foreach (var e in new[] { s.pts[0], s.pts[^1] }) if (new Vector2(e.X - p.X, e.Z - p.Z).Length() < 12f) { y += e.Y; n++; }
                p.Y = n > 0 ? y / n : 0f;
                res.Add(new PfsDef { Name = keys[k].ToLowerInvariant(), Type = "train-tunnel", Pos = p, Rot = Basis.LookingAt(dirs[k], Vector3.Up) });
            }
            return res;   // the cell's own track ends are on these edges
        }
        // rail ends no other spline of this prefab continues
        int ri = 0;
        for (int si = 0; si < splines.Count; si++)
            for (int end = 0; end < 2; end++)
            {
                var s = splines[si];
                var p = end == 0 ? s.pts[0] : s.pts[^1];
                var d = end == 0 ? s.t0 : s.t1;
                if (d.LengthSquared() < 1e-8f) continue;
                bool cont = false;
                for (int sj = 0; sj < splines.Count && !cont; sj++)
                {
                    if (sj == si) continue;
                    var q = splines[sj].pts;
                    for (int k = 0; k + 1 < q.Length && !cont; k++) if (PfsSegDist(p, q[k], q[k + 1]) < 0.2f) cont = true;
                }
                if (cont) continue;
                var up = Mathf.Abs(d.Dot(Vector3.Up)) > 0.98f ? Vector3.Back : Vector3.Up;
                res.Add(new PfsDef { Name = $"rail end {++ri}", Type = "rail", Pos = p, Rot = Basis.LookingAt(d, up) });
            }
        return res;
    }

    static float PfsSegDist(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; float l = ab.LengthSquared();
        float t = l < 1e-10f ? 0f : Mathf.Clamp((p - a).Dot(ab) / l, 0f, 1f);
        return p.DistanceTo(a + ab * t);
    }

    // Open ends of a tube-like piece from its LOD0 mesh: on each horizontal bounding-box face, the vertices lying on the
    // face give the opening's extent; a ray through its middle that hits nothing within 1.5 m means the face is open.
    void PfsScanOpenEnds(string path, string type, List<PfsDef> res)
    {
        var root = ResolveDataGo(path);
        if (root == null) return;
        var verts = new List<Vector3>(); var tris = new List<int>();
        var stack = new Stack<GameObject>(); stack.Push(root);
        var seen = new HashSet<long>();
        while (stack.Count > 0)
        {
            var g = stack.Pop();
            if (g == null || !seen.Add(g.m_PathID)) continue;
            g.EnsureLinks();
            if (g != root && !g.m_IsActive) continue;
            string gn = g.m_Name ?? "";
            if (g.m_MeshFilter != null && !IsLowerLOD(gn) && !gn.Contains("shadow", StringComparison.OrdinalIgnoreCase)
                && g.m_MeshFilter.m_Mesh.TryGet(out ASM m) && !IsLowerLOD(m.m_Name) && m.m_Vertices != null && m.m_VertexCount > 0 && m.m_Vertices.Length >= m.m_VertexCount * 3)
            {
                var xf = SimRootXf(g); int b0 = verts.Count, n = m.m_VertexCount;
                for (int i = 0; i < n; i++) verts.Add(xf * new Vector3(m.m_Vertices[i * 3], m.m_Vertices[i * 3 + 1], -m.m_Vertices[i * 3 + 2]));
                int cursor = 0;
                foreach (var sm in m.m_SubMeshes)
                {
                    int count = (int)sm.indexCount, bv = (int)sm.baseVertex;
                    if (sm.topology == GfxPrimitiveType.Triangles && cursor + count <= m.m_Indices.Count)
                        for (int i = 0; i + 2 < count; i += 3)
                        {
                            int a = (int)m.m_Indices[cursor + i] + bv, b = (int)m.m_Indices[cursor + i + 1] + bv, c = (int)m.m_Indices[cursor + i + 2] + bv;
                            if ((uint)a < (uint)n && (uint)b < (uint)n && (uint)c < (uint)n) { tris.Add(b0 + a); tris.Add(b0 + b); tris.Add(b0 + c); }
                        }
                    cursor += count;
                }
            }
            foreach (var ch in GoChildren(g)) stack.Push(ch);
        }
        _pfsDiag?.Append($"verts {verts.Count} tris {tris.Count / 3}; ");
        if (verts.Count == 0 || tris.Count == 0) return;
        Vector3 mn = verts[0], mx = verts[0];
        foreach (var v in verts) { mn = mn.Min(v); mx = mx.Max(v); }
        Vector3[] dirs = { Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward };   // +x, −x, +z, −z (Godot)
        string[] names = { "end +x", "end -x", "end -z", "end +z" };   // game axes (z flipped)
        for (int k = 0; k < 4; k++)
        {
            var d = dirs[k]; bool xAxis = k < 2;
            float plane = xAxis ? (d.X > 0 ? mx.X : mn.X) : (d.Z > 0 ? mx.Z : mn.Z);
            float tmin = float.MaxValue, tmax = float.MinValue, ymin = float.MaxValue, ymax = float.MinValue; int cnt = 0;
            foreach (var v in verts)
            {
                if (Mathf.Abs((xAxis ? v.X : v.Z) - plane) > 0.03f) continue;
                float t = xAxis ? v.Z : v.X;
                tmin = Mathf.Min(tmin, t); tmax = Mathf.Max(tmax, t); ymin = Mathf.Min(ymin, v.Y); ymax = Mathf.Max(ymax, v.Y); cnt++;
            }
            if (cnt < 4 || tmax - tmin < 1.5f || ymax - ymin < 1.5f) continue;
            float tm = (tmin + tmax) * 0.5f, ym = (ymin + ymax) * 0.5f;
            var centre = xAxis ? new Vector3(plane, ym, tm) : new Vector3(tm, ym, plane);
            if (PfsRayHits(verts, tris, centre + d * 0.25f, -d, 1.75f)) continue;
            var pos = xAxis ? new Vector3(plane, ymin, tm) : new Vector3(tm, ymin, plane);
            res.Add(new PfsDef { Name = names[k], Type = type, Pos = pos, Rot = Basis.LookingAt(d, Vector3.Up) });
        }
        if (res.Count == 0) PfsScanInnerEnds(verts, tris, type, res);
    }

    // Openings that are not on the bounding box (a ladder shaft sticks out past the tunnel ends): any axis plane holding a
    // tunnel-sized ring of vertices with nothing of the piece in front of the ring and a clear ray through its middle.
    static StringBuilder _pfsDiag = null;   // DebugSockets "diag": why a plane was or wasn't taken
    static void PfsScanInnerEnds(List<Vector3> verts, List<int> tris, string type, List<PfsDef> res)
    {
        for (int ax = 0; ax < 2; ax++)
        {
            var hist = new Dictionary<int, int>();
            foreach (var v in verts) { int key = Mathf.RoundToInt((ax == 0 ? v.X : v.Z) * 100f); hist[key] = hist.GetValueOrDefault(key) + 1; }
            foreach (var kv in hist.Where(h => h.Value >= 6).OrderBy(h => h.Key))
            {
                float c = kv.Key / 100f;
                float tmin = float.MaxValue, tmax = float.MinValue, ymin = float.MaxValue, ymax = float.MinValue;
                foreach (var v in verts)
                {
                    if (Mathf.Abs((ax == 0 ? v.X : v.Z) - c) > 0.03f) continue;
                    float t = ax == 0 ? v.Z : v.X;
                    tmin = Mathf.Min(tmin, t); tmax = Mathf.Max(tmax, t); ymin = Mathf.Min(ymin, v.Y); ymax = Mathf.Max(ymax, v.Y);
                }
                _pfsDiag?.Append($"ax{ax} c={c:0.##} n={kv.Value} t={tmin:0.##}..{tmax:0.##} y={ymin:0.##}..{ymax:0.##}; ");
                if (tmax - tmin < 3.5f || ymax - ymin < 3.5f || tmax - tmin > 10f || ymax - ymin > 10f) continue;
                for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    bool front = false;
                    foreach (var v in verts)
                    {
                        float a = ((ax == 0 ? v.X : v.Z) - c) * sgn, t = ax == 0 ? v.Z : v.X;
                        if (a > 0.05f && t > tmin + 0.2f && t < tmax - 0.2f && v.Y > ymin + 0.2f && v.Y < ymax - 0.2f) { front = true; _pfsDiag?.Append($"(front {v.X:0.##},{v.Y:0.##},{v.Z:0.##}) "); break; }
                    }
                    _pfsDiag?.Append($"[s{sgn} front={front}] ");
                    if (front) continue;
                    var d = ax == 0 ? new Vector3(sgn, 0, 0) : new Vector3(0, 0, sgn);
                    float tm = (tmin + tmax) * 0.5f, ym = ymin + Mathf.Min(ymax - ymin, 4.5f) * 0.5f;   // a shaft above the end makes the ring taller than the tunnel
                    var centre = ax == 0 ? new Vector3(c, ym, tm) : new Vector3(tm, ym, c);
                    if (PfsRayHits(verts, tris, centre + d * 0.25f, -d, 1.75f)) { _pfsDiag?.Append("(ray hit) "); continue; }
                    var pos = ax == 0 ? new Vector3(c, ymin, tm) : new Vector3(tm, ymin, c);
                    if (res.Any(r => r.Pos.DistanceTo(pos) < 0.5f)) continue;
                    string nm = ax == 0 ? (sgn > 0 ? "end +x" : "end -x") : (sgn > 0 ? "end -z" : "end +z");
                    res.Add(new PfsDef { Name = nm, Type = type, Pos = pos, Rot = Basis.LookingAt(d, Vector3.Up) });
                }
            }
        }
    }

    static bool PfsRayHits(List<Vector3> v, List<int> t, Vector3 o, Vector3 dir, float maxT)
    {
        for (int i = 0; i + 2 < t.Count; i += 3)
        {
            Vector3 a = v[t[i]], e1 = v[t[i + 1]] - a, e2 = v[t[i + 2]] - a;
            var p = dir.Cross(e2); float det = e1.Dot(p);
            if (Mathf.Abs(det) < 1e-9f) continue;
            float inv = 1f / det; var s = o - a;
            float u = s.Dot(p) * inv; if (u < 0f || u > 1f) continue;
            var q = s.Cross(e1); float w = dir.Dot(q) * inv; if (w < 0f || u + w > 1f) continue;
            float tt = e2.Dot(q) * inv;
            if (tt >= 0f && tt <= maxT) return true;
        }
        return false;
    }

    // ---------------- file ----------------
    static string PfsF(float v, string fmt) { var s = v.ToString(fmt, CultureInfo.InvariantCulture); return s == "-0" ? "0" : s; }

    static string PfsSerialize(Dictionary<string, PfsEntry> file)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"format\": \"rustbuild-prefab-sockets\",\n  \"version\": 1,\n  \"help\": [\n");
        string[] help =
        {
            "Socket nodes shown by View > Show Sockets. One entry per prefab path; edit, save, then use View > Socket Options > Reload Socket File (the editor also reloads it when the file changes).",
            "position: the socket in the prefab's own space in metres (x right, y up, z forward, like the game). rotation: euler degrees (x, y, z); the socket faces along its z axis (out of the prefab).",
            "Instead of rotation you can give forward: [x, y, z] (the direction the socket faces).",
            "type: only sockets with the same type join. male / female: a male socket joins a female one (both true = joins either).",
            "join: \"opposite\" = the two sockets face each other (pieces end to end), \"same\" = the moved socket takes the other socket's exact pose.",
            "spin: allowed turn in degrees around the joining axis (0 = none; 45 or 90 = the turn nearest to how the piece is turned now).",
            "source: \"game\" entries are replaced by View > Socket Options > Rebuild From Game Data; set it to \"user\" to keep your changes. An empty sockets list hides a prefab's sockets.",
        };
        for (int i = 0; i < help.Length; i++) sb.Append("    ").Append(PfsQ(help[i])).Append(i + 1 < help.Length ? ",\n" : "\n");
        sb.Append("  ],\n  \"prefabs\": {");
        bool first = true;
        foreach (var kv in file.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(first ? "\n" : ",\n"); first = false;
            sb.Append("    ").Append(PfsQ(kv.Key)).Append(": {\n      \"source\": ").Append(PfsQ(kv.Value.Source)).Append(",\n      \"sockets\": [");
            for (int i = 0; i < kv.Value.Sockets.Count; i++)
            {
                var s = kv.Value.Sockets[i];
                var e = GodotQuatToUnityEuler(s.Rot.GetRotationQuaternion());
                sb.Append(i == 0 ? "\n" : ",\n").Append("        { \"name\": ").Append(PfsQ(s.Name)).Append(", \"type\": ").Append(PfsQ(s.Type))
                  .Append(", \"position\": [").Append(PfsF(s.Pos.X, "0.####")).Append(", ").Append(PfsF(s.Pos.Y, "0.####")).Append(", ").Append(PfsF(-s.Pos.Z, "0.####"))
                  .Append("], \"rotation\": [").Append(PfsF(PfsEulerClean(e.X), "0.###")).Append(", ").Append(PfsF(PfsEulerClean(e.Y), "0.###")).Append(", ").Append(PfsF(PfsEulerClean(e.Z), "0.###"))
                  .Append("], \"male\": ").Append(s.Male ? "true" : "false").Append(", \"female\": ").Append(s.Female ? "true" : "false")
                  .Append(", \"join\": \"").Append(s.Same ? "same" : "opposite").Append("\", \"spin\": ").Append(PfsF(s.Spin, "0.###")).Append(" }");
            }
            sb.Append(kv.Value.Sockets.Count > 0 ? "\n      ]\n    }" : "]\n    }");
        }
        sb.Append(first ? "}\n}\n" : "\n  }\n}\n");
        return sb.ToString();
    }
    static float PfsEulerClean(float d) { d = Mathf.PosMod(d, 360f); return d > 359.9995f ? 0f : d; }
    static string PfsQ(string s) => System.Text.Json.JsonSerializer.Serialize(s ?? "");

    static Dictionary<string, PfsEntry> PfsParse(string text, List<string> warnings)
    {
        var res = new Dictionary<string, PfsEntry>(StringComparer.OrdinalIgnoreCase);
        using var doc = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
        if (!doc.RootElement.TryGetProperty("prefabs", out var prefabs) || prefabs.ValueKind != System.Text.Json.JsonValueKind.Object) throw new FormatException("no \"prefabs\" object");
        foreach (var pe in prefabs.EnumerateObject())
        {
            var entry = new PfsEntry();
            var o = pe.Value;
            if (o.ValueKind == System.Text.Json.JsonValueKind.Array) { entry.Source = "user"; PfsParseSockets(o, entry, pe.Name, warnings); }
            else if (o.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (o.TryGetProperty("source", out var src) && src.ValueKind == System.Text.Json.JsonValueKind.String) entry.Source = src.GetString() == "game" ? "game" : "user";
                else entry.Source = "user";
                if (o.TryGetProperty("sockets", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array) PfsParseSockets(arr, entry, pe.Name, warnings);
            }
            else { warnings.Add($"{pe.Name}: not an object"); continue; }
            res[pe.Name.Replace('\\', '/').Trim().ToLowerInvariant()] = entry;
        }
        return res;
    }

    static void PfsParseSockets(System.Text.Json.JsonElement arr, PfsEntry entry, string prefab, List<string> warnings)
    {
        int idx = 0;
        foreach (var s in arr.EnumerateArray())
        {
            idx++;
            if (s.ValueKind != System.Text.Json.JsonValueKind.Object) { warnings.Add($"{prefab} socket {idx}: not an object"); continue; }
            if (!PfsVec(s, "position", out var up)) { warnings.Add($"{prefab} socket {idx}: position [x, y, z] missing"); continue; }
            var d = new PfsDef { Pos = new Vector3(up.X, up.Y, -up.Z) };
            if (s.TryGetProperty("name", out var nm) && nm.ValueKind == System.Text.Json.JsonValueKind.String) d.Name = nm.GetString();
            if (s.TryGetProperty("type", out var ty) && ty.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(ty.GetString())) d.Type = ty.GetString().Trim();
            if (PfsVec(s, "rotation", out var e)) d.Rot = new Basis(UnityEulerToGodot(e.X, e.Y, e.Z)).Orthonormalized();
            else if (PfsVec(s, "forward", out var f) && f.LengthSquared() > 1e-8f)
            {
                var g = new Vector3(f.X, f.Y, -f.Z).Normalized();
                d.Rot = Basis.LookingAt(g, Mathf.Abs(g.Dot(Vector3.Up)) > 0.98f ? Vector3.Back : Vector3.Up);
            }
            if (s.TryGetProperty("male", out var ma) && (ma.ValueKind == System.Text.Json.JsonValueKind.True || ma.ValueKind == System.Text.Json.JsonValueKind.False)) d.Male = ma.GetBoolean();
            if (s.TryGetProperty("female", out var fe) && (fe.ValueKind == System.Text.Json.JsonValueKind.True || fe.ValueKind == System.Text.Json.JsonValueKind.False)) d.Female = fe.GetBoolean();
            if (s.TryGetProperty("join", out var jn) && jn.ValueKind == System.Text.Json.JsonValueKind.String) d.Same = string.Equals(jn.GetString(), "same", StringComparison.OrdinalIgnoreCase);
            if (s.TryGetProperty("spin", out var sp) && sp.ValueKind == System.Text.Json.JsonValueKind.Number) d.Spin = Mathf.Clamp((float)sp.GetDouble(), 0f, 360f);
            entry.Sockets.Add(d);
        }
    }

    static bool PfsVec(System.Text.Json.JsonElement o, string key, out Vector3 v)
    {
        v = Vector3.Zero;
        if (!o.TryGetProperty(key, out var a) || a.ValueKind != System.Text.Json.JsonValueKind.Array || a.GetArrayLength() != 3) return false;
        var c = new float[3]; int i = 0;
        foreach (var x in a.EnumerateArray()) { if (x.ValueKind != System.Text.Json.JsonValueKind.Number) return false; c[i++] = (float)x.GetDouble(); }
        v = new Vector3(c[0], c[1], c[2]);
        return true;
    }

    // Load the file (start, Reload button, file changed on disk). Returns a status line.
    string PfsLoad()
    {
        _pfsLoadError = null;
        var path = PfsPath;
        if (!System.IO.File.Exists(path)) { _pfsFileMissing = true; _pfsFile.Clear(); return "no socket file yet (built from game data the first time sockets are shown)"; }
        _pfsFileMissing = false;
        try
        {
            var warnings = new List<string>();
            var parsed = PfsParse(System.IO.File.ReadAllText(path), warnings);
            _pfsFile.Clear(); foreach (var kv in parsed) _pfsFile[kv.Key] = kv.Value;
            _pfsAuto.Clear(); _pfsFileTime = System.IO.File.GetLastWriteTimeUtc(path); _pfsDirty = false;
            int n = _pfsFile.Values.Sum(e => e.Sockets.Count);
            string w = warnings.Count > 0 ? $"; {warnings.Count} skipped: {string.Join("; ", warnings.Take(3))}" : "";
            GD.Print($"[sockets] loaded {path}: {_pfsFile.Count} prefabs, {n} sockets{w}");
            return $"{_pfsFile.Count} prefabs, {n} sockets{w}";
        }
        catch (Exception ex)
        {
            _pfsLoadError = ex.Message; _pfsFileTime = System.IO.File.GetLastWriteTimeUtc(path);
            GD.PrintErr($"[sockets] {path}: {ex.Message}");
            return "could not read the socket file: " + ex.Message;
        }
    }

    void PfsSave()
    {
        var path = PfsPath;
        try
        {
            // changed on disk since we read it (edited in a text editor): take those edits first, keep what we found since
            if (System.IO.File.Exists(path) && System.IO.File.GetLastWriteTimeUtc(path) != _pfsFileTime && _pfsLoadError == null)
            {
                var mine = new Dictionary<string, PfsEntry>(_pfsFile, StringComparer.OrdinalIgnoreCase);
                PfsLoad();
                if (_pfsLoadError != null) { _pfsDirty = false; return; }   // never overwrite a file the user is half-way through editing
                foreach (var kv in mine) if (!_pfsFile.ContainsKey(kv.Key)) _pfsFile[kv.Key] = kv.Value;
            }
            if (_pfsLoadError != null && System.IO.File.Exists(path)) { _pfsDirty = false; return; }
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, PfsSerialize(_pfsFile));
            _pfsFileTime = System.IO.File.GetLastWriteTimeUtc(path); _pfsFileMissing = false; _pfsDirty = false;
        }
        catch (Exception ex) { GD.PrintErr($"[sockets] save {path}: {ex.Message}"); _pfsDirty = false; }
    }

    // Reload when the file was changed outside the editor.
    void PfsWatchFile()
    {
        var path = PfsPath;
        bool exists = System.IO.File.Exists(path);
        if (!exists) return;
        var t = System.IO.File.GetLastWriteTimeUtc(path);
        if (t == _pfsFileTime) return;
        string r = PfsLoad();
        Notify(_pfsLoadError == null ? "Socket file reloaded: " + r : "Socket file not loaded: " + _pfsLoadError, _pfsLoadError == null ? LogNotice : LogWarn);
    }
}
