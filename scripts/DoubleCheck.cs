extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// "Double check work" (Tools ▸ Generation ▸ Double Check Work…, and optionally after New Procedural Map / Rerun Generation Steps):
//  (a) flying prefabs: monuments by their TerrainAnchors (TerrainFit.cs), rocks / cliffs / other prefabs by their mesh
//      bounds against the terrain under the middle of the footprint: floating = the whole object above the highest
//      ground sample by more than the tolerance (and not resting on another prefab), buried = the whole object below the
//      lowest ground sample. Fix: snap the prefab (move by the gap) or, for monuments, fit the terrain to it.
//  (b) alpha (terrain holes): the game loads "alpha" into a map of the SPLAT resolution (World.GetCachedSplatMapResolution
//      → TerrainAlphaMap; FromByteArray copies raw bytes), so an alpha blob of another resolution comes out sheared or
//      throws — fix: resample to the splat resolution. Then the holes the monuments' own alpha stamps cut (computed with
//      the prefab terrain stamper on a clean map) are compared with the map: missing holes are cut, misplaced holes inside
//      a stamped footprint are filled; holes elsewhere are user holes (kept, listed).
// Results go to a window with click-to-focus; fixes are one undo step.
public partial class Main
{
    static readonly GenField[] DcFields =
    {
        new GenField("dc.enabled", "Double check work after generation", GenKind.Bool, "false", Tip: "After Generate New Map (and Rerun Generation Steps when ticked): flying / buried prefabs and the alpha (terrain hole) map. Also Tools ▸ Generation ▸ Double Check Work… on any map."),
        new GenField("dc.autofix", "Fix automatically (else list for review)", GenKind.Bool, "true"),
        new GenField("dc.tolabove", "Floating tolerance (m)", GenKind.Float, "1.5", 0, 100, 0.1, Unbounded: true),
        new GenField("dc.tolbelow", "Buried tolerance (m)", GenKind.Float, "2", 0, 100, 0.1, Unbounded: true),
        new GenField("dc.monuments", "Check monuments (terrain anchors)", GenKind.Bool, "true"),
        new GenField("dc.rocks", "Check rocks and cliffs", GenKind.Bool, "true"),
        new GenField("dc.other", "Check other generated prefabs (autospawn)", GenKind.Bool, "true"),
        new GenField("dc.all", "Check every other prefab (user placed, building parts…)", GenKind.Bool, "false"),
        new GenField("dc.fitterrain", "Fix monuments by fitting the terrain (else move the monument)", GenKind.Bool, "true", Tip: "Prefabs the terrain fit then leaves floating or buried are snapped as well."),
        new GenField("dc.paths", "Check rail lines, roads and bridge ends", GenKind.Bool, "true", Tip: "Lists rail lines and roads in the air with nothing under them, ones that run below the deck of their own bridge (after Snap to Terrain), very steep rail and steps between a road bridge and the ground. They are listed, not fixed."),
        new GenField("dc.pathabove", "Flying path tolerance (m)", GenKind.Float, "1", 0.2, 100, 0.1, Unbounded: true),
        new GenField("dc.railgrade", "Steepest rail line (%)", GenKind.Float, "25", 1, 100, 1, Unbounded: true),
        new GenField("dc.bridgestep", "Step at a bridge end (m)", GenKind.Float, "0.5", 0.1, 10, 0.1, Unbounded: true),
        new GenField("dc.openrocks", "Check rocks for a visible hollow inside", GenKind.Bool, "true", Tip: "Rocks and cliffs are open at the back and the bottom. Lists the ones whose inside shows from the ground around them, for example after the ground at their foot was lowered for a rail line. Cliffs only near rail lines and roads. They are listed, not fixed."),
        new GenField("dc.flicker", "Check for z-fighting", GenKind.Bool, "true", Tip: "Lists cubes whose faces lie in one plane and look the same way (closer than 0.01 m): they flicker as the camera moves. Also prefabs placed twice in the same spot. They are listed, not fixed."),
        new GenField("dc.rivers", "Check rivers", GenKind.Bool, "true", Tip: "Lists rivers whose water hangs in the air over their bed or banks, and rivers without a water map (nobody can swim in them or drink from them). They are listed, not fixed."),
        new GenField("dc.riverabove", "Flying river tolerance (m)", GenKind.Float, "0.5", 0.1, 20, 0.1, Unbounded: true),
        new GenField("dc.ocean", "Check the ocean", GenKind.Bool, "true", Tip: "Lists places where the water map holds water above the sea: the sea stands up there in the game."),
        new GenField("dc.oceanabove", "Raised sea tolerance (m)", GenKind.Float, "0.3", 0.05, 20, 0.05, Unbounded: true),
        new GenField("dc.alpha", "Check the alpha (terrain hole) map", GenKind.Bool, "true"),
        new GenField("dc.filluser", "Fill holes no prefab stamp explains (else keep them as user holes)", GenKind.Bool, "false"),
        new GenField("dc.ignore", "Ignore prefabs whose path contains (comma separated)", GenKind.Text, "bridge,tunnel,/cave,underwater,oilrig,dungeon,bunker,iceberg,ice_sheet,shore_ice,unique_environment,buoy,ladder,wire,cable,zipline,water_treatment_pipe,powerline,/sound/,/effect"),
    };

    sealed class DcIssue
    {
        public string Kind;          // floating / buried / alpha-res / alpha-missing / alpha-misplaced / alpha-user
        public Inst Ins; public float Amount; public Vector3 At; public string Name; public bool Fixed;
        public int Texels;
        public int[] Cells;   // raised sea: water map cells
        public override string ToString() => Kind.StartsWith("alpha") || Kind == "spawn" ? $"[{Kind}] {Name}{(Fixed ? "  ✓ fixed" : "")}" : $"[{Kind} {Amount:F1} m] {Name}  ({At.X:F0}, {-At.Z:F0}){(Fixed ? "  ✓ fixed" : "")}";
    }
    readonly List<DcIssue> _dcIssues = new();
    string _dcLast = "";
    bool _dcBusy;
    byte[] _dcExpectedAlpha;   // editor layout, current alpha res (null = alignment not checked)
    int _dcStamped;

    // ---------------------------------------------------------------- (a) prefabs
    readonly Dictionary<string, GAABB> _dcLocalAabb = new(System.StringComparer.OrdinalIgnoreCase);
    bool DcWorldAabb(Inst ins, out GAABB box)
    {
        string p = InstPath(ins) ?? "";
        var xf = ins.Node.GlobalTransform;
        if (!_dcLocalAabb.TryGetValue(p, out var loc))
        {
            var inv = xf.AffineInverse(); bool any = false; loc = default;
            void Walk(Node n)
            {
                if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !IsOverlayMesh(mi))
                { var b = inv * mi.GlobalTransform * mi.Mesh.GetAabb(); loc = any ? loc.Merge(b) : b; any = true; }
                foreach (var ch in n.GetChildren()) Walk(ch);
            }
            Walk(ins.Node);
            if (!any) loc = new GAABB(Vector3.Zero, Vector3.Zero);
            _dcLocalAabb[p] = loc;
        }
        box = xf * loc;
        return loc.Size.LengthSquared() > 1e-6f;
    }

    static bool DcIsRock(string p) => p.Contains("/rock", System.StringComparison.OrdinalIgnoreCase) || p.Contains("cliff", System.StringComparison.OrdinalIgnoreCase) || p.Contains("formation", System.StringComparison.OrdinalIgnoreCase) || p.Contains("/boulder", System.StringComparison.OrdinalIgnoreCase);

    List<DcIssue> DcCheckPrefabs()
    {
        var res = new List<DcIssue>();
        float tolA = GenF("dc.tolabove", 1.5f), tolB = GenF("dc.tolbelow", 1f);
        bool mon = GenBool("dc.monuments"), rocks = GenBool("dc.rocks"), other = GenBool("dc.other"), all = GenBool("dc.all");
        var ignore = GenS("dc.ignore").Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);
        float half = _heightSize * 0.5f;
        // world AABBs of everything (for "resting on another prefab")
        var boxes = new List<(Inst ins, GAABB b)>();
        foreach (var ins in instances) if (InstAlive(ins) && ins.Node.IsInsideTree() && DcWorldAabb(ins, out var b)) boxes.Add((ins, b));
        const float G = 32f;
        var grid = new Dictionary<long, List<int>>();
        long K(int a, int c) => ((long)a << 32) ^ (uint)c;
        for (int k = 0; k < boxes.Count; k++)
        {
            var b = boxes[k].b; if (b.Size.X > 400f || b.Size.Z > 400f) continue;
            for (int a = (int)Mathf.Floor(b.Position.X / G); a <= (int)Mathf.Floor(b.End.X / G); a++)
                for (int c = (int)Mathf.Floor(b.Position.Z / G); c <= (int)Mathf.Floor(b.End.Z / G); c++) { if (!grid.TryGetValue(K(a, c), out var l)) grid[K(a, c)] = l = new(); l.Add(k); }
        }
        bool Supported(Inst self, GAABB b)
        {
            var c = b.GetCenter(); float y = b.Position.Y;
            if (!grid.TryGetValue(K((int)Mathf.Floor(c.X / G), (int)Mathf.Floor(c.Z / G)), out var l)) return false;
            foreach (int k in l)
            {
                var (o, ob) = boxes[k];
                if (o == self || ob.Position.Y > y + 0.5f || ob.End.Y < y - tolA) continue;
                if (b.Position.X < ob.End.X && b.End.X > ob.Position.X && b.Position.Z < ob.End.Z && b.End.Z > ob.Position.Z) return true;
            }
            return false;
        }
        foreach (var (ins, box) in boxes)
        {
            string p = InstPath(ins) ?? "";
            if (DcMovedOrigin(ins, ins.Node.GlobalPosition, System.IO.Path.GetFileNameWithoutExtension(p), res)) continue;   // MovedOrigins.cs (before the ignore list: tunnel / cave)
            if (p.Length == 0 || ignore.Any(s => p.Contains(s, System.StringComparison.OrdinalIgnoreCase))) continue;
            var o = ins.Node.GlobalPosition;
            if (Mathf.Abs(o.X) > half || Mathf.Abs(o.Z) > half) continue;
            bool auto = p.StartsWith("assets/bundled/prefabs/autospawn/", System.StringComparison.OrdinalIgnoreCase);
            bool isMon = p.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase);
            bool isRock = DcIsRock(p);
            string name = System.IO.Path.GetFileNameWithoutExtension(p);
            if (isMon)
            {
                if (!mon) continue;
                var (worst, mean, n) = AnchorFit(ins);
                if (n > 0)
                {
                    if (FitIsStamped(ins)) continue;   // TerrainFit.cs
                    if (BigMapDoubleCheckLocal(ins, tolA, tolB)) continue;   // big53: a few anchors over the monument's own pit / mound
                    if (mean > 0 && worst > tolB) res.Add(new DcIssue { Kind = "buried", Ins = ins, Amount = worst, At = o, Name = name });
                    else if (mean <= 0 && worst > tolA) res.Add(new DcIssue { Kind = "floating", Ins = ins, Amount = worst, At = o, Name = name });
                    continue;
                }
            }
            else if (isRock) { if (!rocks) continue; }
            else if (auto) { if (!other) continue; }
            else { if (!all || ins.GroupId != 0) continue; }
            // ground under the middle half of the footprint
            float cx = box.GetCenter().X, cz = box.GetCenter().Z, hx = box.Size.X * 0.25f, hz = box.Size.Z * 0.25f;
            float tMin = float.MaxValue, tMax = float.MinValue;
            for (int a = -1; a <= 1; a++) for (int c = -1; c <= 1; c++) { float t = HeightAt(cx + a * hx, cz + c * hz); tMin = Mathf.Min(tMin, t); tMax = Mathf.Max(tMax, t); }
            if ((!isRock || p.Contains("rock_splash", System.StringComparison.OrdinalIgnoreCase)) && tMax < -0.5f && box.Position.Y > -3f) continue;   // floating on the water surface (buoys, boats …)
            float gap = box.Position.Y - tMax, depth = tMin - box.End.Y;
            if (gap > tolA && !Supported(ins, box)) res.Add(new DcIssue { Kind = "floating", Ins = ins, Amount = gap, At = o, Name = name });
            else if (depth > tolB) res.Add(new DcIssue { Kind = "buried", Ins = ins, Amount = depth, At = o, Name = name });
        }
        res.Sort((a, b) => b.Amount.CompareTo(a.Amount));
        return res;
    }

    int DcFixPrefab(DcIssue i, bool allowFit = true)
    {
        if (!InstAlive(i.Ins)) return 0;
        if (i.Kind == "moved origin") return DcFixMovedOrigin(i);   // MovedOrigins.cs
        if (System.Array.IndexOf(DcOpenKinds, i.Kind) >= 0) return 0;   // DoubleCheckOpen.cs: listed only
        bool isMon = (InstPath(i.Ins) ?? "").Contains("/monument/", System.StringComparison.OrdinalIgnoreCase) && AnchorFit(i.Ins).n > 0;
        if (isMon && allowFit && GenBool("dc.fitterrain")) { int c = BigMapDoubleCheckBand(i.Ins); i.Fixed = c > 0; return i.Fixed ? 1 : 0; }   // big53: only the anchors out of their band
        float dy;
        if (isMon)   // as the game places one: the origin on the ground, then into the anchors' band
        {
            float lo = float.MinValue, hi = float.MaxValue;   // shifts that keep every anchor in its band
            foreach (var a in WorldAnchors(i.Ins)) { float now = HeightAt(a.x, a.z), t = Mathf.Max(0f, a.tol - 0.1f); lo = Mathf.Max(lo, now - a.h - t); hi = Mathf.Min(hi, now - a.h + t); }
            var org = i.Ins.Node.GlobalPosition;
            dy = lo <= hi ? Mathf.Clamp(HeightAt(org.X, org.Z) - org.Y, lo, hi) : (lo + hi) * 0.5f;
        }
        else if (!DcWorldAabb(i.Ins, out var box)) return 0;
        else dy = i.Kind == "floating" ? -i.Amount : i.Amount + box.Size.Y * 0.5f;
        var before = i.Ins.Node.GlobalTransform;
        var after = before; after.Origin += new Vector3(0, dy, 0);
        i.Ins.Node.GlobalTransform = after; i.Ins.Modified = true;
        Push(new TransformOp(this, i.Ins, before, after));
        i.Fixed = true;
        return 1;
    }

    // ---------------------------------------------------------------- (b) alpha
    static int DcExpectedSplatRes(float size) => System.Math.Min(2048, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)System.Math.Max(1, (int)(size * 0.5f))));

    List<DcIssue> DcCheckAlphaRes()
    {
        var res = new List<DcIssue>();
        if (_alphaMap?.data == null || _alphaRes < 2) return res;
        int want = _splatRes >= 2 ? _splatRes : DcExpectedSplatRes(_heightSize);
        if (_alphaRes != want)
            res.Add(new DcIssue { Kind = "alpha-res", Name = $"alpha map is {_alphaRes}² but the game reads it as {want}² (splat resolution) — holes come out sheared / the map fails to load", At = Vector3.Zero });
        if (_splatRes >= 2 && _splatRes != DcExpectedSplatRes(_heightSize))
            res.Add(new DcIssue { Kind = "alpha-info", Name = $"splat/alpha resolution {_splatRes}² differs from the {DcExpectedSplatRes(_heightSize)}² a procedural map of size {_heightSize:0} uses (allowed, the game follows the file)", Fixed = true });
        return res;
    }

    void DcFixAlphaRes()
    {
        int want = _splatRes >= 2 ? _splatRes : DcExpectedSplatRes(_heightSize);
        if (_alphaMap?.data == null || _alphaRes == want) return;
        int or = _alphaRes; var od = _alphaMap.data;
        var nd = new byte[want * want];
        for (int r = 0; r < want; r++)
            for (int c = 0; c < want; c++)
            {
                int sr = System.Math.Min(or - 1, (int)((r + 0.5f) * or / want)), sc = System.Math.Min(or - 1, (int)((c + 0.5f) * or / want));
                nd[r * want + c] = od[sr * or + sc];
            }
        var md = _alphaMap;
        void Set(byte[] d, int r) { md.data = d; _alphaRes = r; _alphaTex = null; UpdateShaderTerrainTextures(); float h = _heightSize * 0.5f; if (_realTerrainTex) RebakeAlbedoRect(-h, h, -h, h); }
        Set(nd, want);
        Push(new DelegateOp($"alpha resolution {or}→{want}", () => Set(od, or), () => Set(nd, want)));
    }

    // expected holes: every monument / tunnel / cave stamp on a clean (all solid) alpha map, at the current alpha res
    async Task<string> DcComputeExpectedAlpha()
    {
        _dcExpectedAlpha = null; _dcStamped = 0;
        if (_alphaMap?.data == null || _alphaRes < 2) return "no alpha map";
        if (!GenSourceValid) return "client folder not set (alpha stamps need the bundles)";
        var targets = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && ((InstPath(i) ?? "").Contains("/monument/", System.StringComparison.OrdinalIgnoreCase)
            || (InstPath(i) ?? "").Contains("tunnel-entrance", System.StringComparison.OrdinalIgnoreCase) || (InstPath(i) ?? "").Contains("/cave", System.StringComparison.OrdinalIgnoreCase))).ToList();
        if (targets.Count == 0) { _dcExpectedAlpha = new byte[_alphaRes * _alphaRes]; System.Array.Fill(_dcExpectedAlpha, (byte)255); return "no monuments"; }
        var job = PftPrepare(targets, out string err);
        if (job == null) return err;
        DoubleCheckMemoryMem("alpha prepared");
        job.FilterStamped = true;
        int ares = _alphaRes;
        job.Lib.Alpha = new byte[ares * ares]; System.Array.Fill(job.Lib.Alpha, (byte)255); job.Lib.AlphaRes = ares; job.Lib.AlphaOnly = true;   // dc44: alpha stamps only
        var sa = PftSourceArgs();
        var r = await Task.Run(() => { var src = PftSource(sa); return src == null ? null : DoubleCheckMemoryStamp(job, src); });   // DoubleCheckMemory.cs: PftStamp with the heap kept small
        DoubleCheckMemoryMem("alpha pass 1", _genSource);
        if (r == null) return "prefab data unavailable";
        _dcStamped = job.Items.Count - job.Skipped;
        _dcExpectedAlpha = PftRev(job.Lib.Alpha, ares, 1);
        // second pass: holes no monument stamp explains — stamp every other prefab near them too (any prefab may carry an alpha stamp)
        var cur = _alphaMap.data; float mps = _heightSize / (float)ares, half = _heightSize * 0.5f;
        var pts = new List<Vector2>();
        for (int k = 0; k < cur.Length; k++)
        {
            if (cur[k] >= 128 || _dcExpectedAlpha[k] < 128) continue;
            int r0 = k / ares, c0 = k % ares; bool near = false;
            for (int dr = -4; dr <= 4 && !near; dr++) for (int dc = -4; dc <= 4 && !near; dc++) { int rr = r0 + dr, cc = c0 + dc; if (rr >= 0 && rr < ares && cc >= 0 && cc < ares && _dcExpectedAlpha[rr * ares + cc] < 128) near = true; }
            if (!near) pts.Add(new Vector2(-half + (c0 + 0.5f) * mps, -half + (r0 + 0.5f) * mps));
        }
        if (pts.Count == 0) return null;
        var done = new HashSet<Inst>(targets);
        var extra = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && !done.Contains(i) && pts.Any(p => new Vector2(i.Node.GlobalPosition.X - p.X, i.Node.GlobalPosition.Z - p.Y).Length() < 120f)).ToList();
        if (extra.Count == 0) return null;
        var alpha1 = job.Lib.Alpha; job.Lib = null;   // dc44: only its alpha goes on (pass 2 stamps on a fresh copy of the maps, as before)
        var job2 = PftPrepare(extra, out err);
        if (job2 == null) return null;
        job2.FilterStamped = true;
        job2.Lib.Alpha = alpha1; job2.Lib.AlphaRes = ares; job2.Lib.AlphaOnly = true;
        var r2 = await Task.Run(() => { var src = PftSource(sa); return src == null ? null : DoubleCheckMemoryStamp(job2, src); });
        DoubleCheckMemoryMem($"alpha pass 2 ({extra.Count})", _genSource);
        if (r2 != null) { _dcStamped += job2.Items.Count - job2.Skipped; _dcExpectedAlpha = PftRev(job2.Lib.Alpha, ares, 1); }
        return null;
    }

    List<DcIssue> DcCompareAlpha(out int[] missing, out int[] misplaced)
    {
        var res = new List<DcIssue>(); missing = misplaced = System.Array.Empty<int>();
        var exp = _dcExpectedAlpha; var cur = _alphaMap?.data;
        if (exp == null || cur == null || exp.Length != cur.Length) return res;
        int n = _alphaRes; float mps = _heightSize / (float)n, half = _heightSize * 0.5f;
        // stamped footprint = expected holes dilated by 4 texels (misplaced holes next to them are an alignment error)
        var near = new bool[exp.Length];
        const int D = 4;
        for (int r = 0; r < n; r++) for (int c = 0; c < n; c++)
                if (exp[r * n + c] < 128)
                    for (int dr = -D; dr <= D; dr++) for (int dc = -D; dc <= D; dc++) { int rr = r + dr, cc = c + dc; if (rr >= 0 && rr < n && cc >= 0 && cc < n) near[rr * n + cc] = true; }
        var miss = new List<int>(); var mis = new List<int>(); var user = new List<int>();
        for (int k = 0; k < exp.Length; k++)
        {
            bool eh = exp[k] < 128, ch = cur[k] < 128;
            if (eh && !ch) miss.Add(k);
            else if (!eh && ch) (near[k] ? mis : user).Add(k);
        }
        missing = miss.ToArray(); misplaced = mis.ToArray(); _dcUserHoles = user.ToArray();
        Vector3 W(int k) { float x = -half + (k % n + 0.5f) * mps, z = -half + (k / n + 0.5f) * mps; return new Vector3(x, HeightAt(x, z), z); }
        // one row per cluster (64 m cells) so the list stays readable
        void Rows(List<int> ks, string kind, string what)
        {
            foreach (var g in ks.GroupBy(k => ((int)((k % n) * mps / 64f), (int)((k / n) * mps / 64f))).OrderByDescending(g => g.Count()))
            {
                var at = W(g.First());
                var mon = instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").Contains("/monument/", System.StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.Node.GlobalPosition.DistanceTo(at)).FirstOrDefault();
                string by = mon != null && mon.Node.GlobalPosition.DistanceTo(at) < 200f ? " near " + System.IO.Path.GetFileNameWithoutExtension(InstPath(mon)) : "";
                res.Add(new DcIssue { Kind = kind, At = at, Texels = g.Count(), Name = $"{g.Count()} {what}{by} ({at.X:F0}, {-at.Z:F0})", Fixed = kind == "alpha-user" && !GenBool("dc.filluser") });
            }
        }
        Rows(miss, "alpha-missing", "hole texel(s) the monument stamp cuts are solid");
        Rows(mis, "alpha-misplaced", "hole texel(s) beside the stamped holes (offset)");
        Rows(user, "alpha-user", "hole texel(s) away from any stamp (user holes, kept)");
        return res;
    }

    int[] _dcUserHoles = System.Array.Empty<int>();
    int DcFixAlpha(int[] missing, int[] misplaced)
    {
        if (GenBool("dc.filluser")) misplaced = misplaced.Concat(_dcUserHoles).ToArray();
        if (missing.Length + misplaced.Length == 0) return 0;
        var idx = missing.Concat(misplaced).ToArray();
        var olds = idx.Select(k => _alphaMap.data[k]).ToArray();
        var news = idx.Select(k => _dcExpectedAlpha[k]).ToArray();
        var op = new PlanePaintOp(this, _alphaMap, "alpha alignment", idx, olds, news, _alphaRes);
        op.DoRedo(); Push(op);
        return idx.Length;
    }

    // ---------------------------------------------------------------- run
    async Task<string> DcRunAsync(bool fix, bool show)
    {
        if (_dcBusy) return "double check: already running";
        if (_heightRaw == null || _world == null) return "double check: no map";
        if (_genValues.Count == 0) LoadGenSettings();
        _dcBusy = true;
        var busy = BusyBegin("Double Check Work", cancellable: true);   // ProgressUI.cs
        int mark = _undoTop;
        DoubleCheckMemoryBegin();   // DoubleCheckMemory.cs: memory log
        try
        {
            BusyReport(busy, 0.05f, "checking flying / buried prefabs…");
            await BusyFrames(2);
            if (busy.Cancelled) return _dcLast = "double check: cancelled";   // CancelButtons.cs: nothing changed yet
            _dcIssues.Clear();
            int fixedN = 0;
            _dcIssues.AddRange(DcCheckPrefabs());
            DoubleCheckMemoryMem("prefabs");
            int floating = _dcIssues.Count(i => i.Kind == "floating"), buried = _dcIssues.Count(i => i.Kind == "buried");
            if (fix)
            {
                int before = _undoTop;
                foreach (var i in _dcIssues.ToList()) fixedN += DcFixPrefab(i);
                // a terrain fit under a monument moves the ground for what stands around it: re-check and snap those too
                if (_dcIssues.Any(i => i.Fixed && i.Ins != null && (InstPath(i.Ins) ?? "").Contains("/monument/") && GenBool("dc.fitterrain")))
                {
                    var again = DcCheckPrefabs().Where(n => !_dcIssues.Any(o => o.Ins == n.Ins)).ToList();
                    // snapped, not fitted: fitting their terrain would undo the fit that moved them (two neighbouring monuments
                    // ping-ponging the shared ground, leaving the first one floating again)
                    foreach (var n in again) { n.Name += " (after terrain fit)"; fixedN += DcFixPrefab(n, false); }
                    _dcIssues.AddRange(again);
                }
            }
            string alphaMsg = "";
            if (GenBool("dc.alpha") && _alphaMap?.data != null)
            {
                BusyReport(busy, 0.4f, "comparing terrain holes with the monument stamps…");
                await BusyFrames(1);
                if (busy.Cancelled) { UndoRollbackTo(mark); _dcIssues.Clear(); return _dcLast = "double check: cancelled (fixes undone)"; }   // CancelButtons.cs
                var resIssues = DcCheckAlphaRes();
                _dcIssues.AddRange(resIssues);
                bool resBad = resIssues.Any(i => i.Kind == "alpha-res");
                if (resBad && fix) { DcFixAlphaRes(); resIssues.First(i => i.Kind == "alpha-res").Fixed = true; fixedN++; resBad = false; }
                if (!resBad)
                {
                    string err = await DcComputeExpectedAlpha();
                    if (busy.Cancelled) { UndoRollbackTo(mark); _dcIssues.Clear(); return _dcLast = "double check: cancelled (fixes undone)"; }   // CancelButtons.cs
                    if (err != null && _dcExpectedAlpha == null) alphaMsg = $"alpha alignment not checked: {err}";
                    else
                    {
                        var rows = DcCompareAlpha(out var miss, out var mis);
                        _dcIssues.AddRange(rows);
                        if (fix && DcFixAlpha(miss, mis) > 0) { foreach (var r in rows.Where(r => r.Kind is "alpha-missing" or "alpha-misplaced" || (r.Kind == "alpha-user" && GenBool("dc.filluser")))) r.Fixed = true; fixedN += rows.Count(r => r.Fixed && r.Kind != "alpha-user"); }
                        alphaMsg = $"alpha: {_dcStamped} stamp(s), {miss.Length} missing + {mis.Length} misplaced hole texel(s), {rows.Where(r => r.Kind == "alpha-user").Sum(r => r.Texels)} user hole texel(s)";
                    }
                }
                else alphaMsg = "alpha resolution wrong (fix it to check the holes)";
            }
            DoubleCheckMemoryMem("alpha");
            SpawnBeachesDoubleCheck(fix, ref fixedN);   // SpawnBeaches.cs: too little beach spawn area
            DoubleCheckMemoryMem("spawn");
            CargoObstaclesDoubleCheck(fix, ref fixedN);   // CargoObstacles.cs: cargo path through icebergs / rigs / rocks
            DoubleCheckMemoryMem("cargo");
            DoubleCheckPaths();   // DoubleCheckPaths.cs: flying rails / roads, paths under their bridge, steps at bridge ends
            DoubleCheckOpen();   // DoubleCheckOpen.cs: hollow rocks, flying and dry rivers
            OceanDoubleCheck(fix, ref fixedN);   // WaterMapEditor.cs: water map above the sea
            RoadEndsDoubleCheck(fix, ref fixedN);   // RoadEnds.cs: road ends not joined, poles / roads in river water
            UndoFold(mark, "double check fixes");
            _dcLast = $"double check: {floating} floating, {buried} buried prefab(s){DcPathsSummary()}{DcOpenSummary()}{DcOceanSummary()}{(alphaMsg.Length > 0 ? "; " + alphaMsg : "")}{(fix ? $"; {fixedN} fixed (one undo step)" : "")}";
            GD.Print("[doublecheck] " + _dcLast);
            await DoubleCheckMemoryFree();   // DoubleCheckMemory.cs: prefab data loaded for the check freed, heap compacted
            if (show) DcShowWindow();
            return _dcLast;
        }
        finally { _dcBusy = false; BusyEnd(busy); DoubleCheckMemoryEnd(); }
    }

    // ---------------------------------------------------------------- window
    PanelContainer _dcPanel; ItemList _dcList; Label _dcStatus;
    void DcShowWindow()
    {
        if (_dcPanel == null)
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _dcPanel = new PanelContainer { Name = "DoubleCheckPanel", Position = new Vector2(Mathf.Max(300f, vs.X - 820f), 110), Size = new Vector2(520, 460) };
            var box = new VBoxContainer();
            box.AddChild(new Label { Text = "Flying / buried prefabs, the alpha (terrain hole) map, paths, rivers and the ocean. Click a row to go there.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(500, 0) });
            _dcList = new ItemList { CustomMinimumSize = new Vector2(500, 300), SizeFlagsVertical = Control.SizeFlags.ExpandFill, SelectMode = ItemList.SelectModeEnum.Multi };
            _dcList.ItemSelected += i => DcFocus((int)i);
            _dcList.MultiSelected += (i, sel) => { if (sel) DcFocus((int)i); };
            box.AddChild(_dcList);
            _dcStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(500, 0) };
            box.AddChild(_dcStatus);
            var row = new HBoxContainer();
            var check = new Button { Text = "Check" }; check.Pressed += () => _ = DcRunAsync(false, true); row.AddChild(check);
            var fixAll = new Button { Text = "Check + fix all" }; fixAll.Pressed += () => _ = DcRunAsync(true, true); row.AddChild(fixAll);
            var fixSel = new Button { Text = "Fix selected" }; fixSel.Pressed += DcFixSelected; row.AddChild(fixSel);
            var opts = new Button { Text = "Settings…", Flat = true }; opts.Pressed += () => GenShowTab("Double Check"); row.AddChild(opts);
            box.AddChild(row);
            box.AddChild(DcRocksRow());   // DoubleCheckRocks.cs
            _dcPanel.AddChild(box);
            _uiLayer.AddChild(_dcPanel);
            MakeFloating(_dcPanel, "Double Check Work", 520, 460);
        }
        _dcList.Clear();
        foreach (var i in _dcIssues)
        {
            int k = _dcList.AddItem(i.ToString());
            var col = i.Fixed ? new Color(0.6f, 0.9f, 0.6f) : i.Kind.StartsWith("alpha") ? new Color(0.6f, 0.8f, 1f) : i.Kind == "floating" ? new Color(1f, 0.85f, 0.5f) : new Color(1f, 0.6f, 0.5f);
            _dcList.SetItemCustomFgColor(k, col);
        }
        _dcStatus.Text = _dcIssues.Count == 0 ? _dcLast + " — nothing to fix." : _dcLast;
        _dcPanel.Visible = true; _dcPanel.MoveToFront();
    }

    void DcFocus(int i)
    {
        if (i < 0 || i >= _dcIssues.Count) return;
        var d = _dcIssues[i];
        if (d.Ins != null && InstAlive(d.Ins)) { Select(d.Ins); FocusEntity(d.Ins.Node.GlobalPosition, 40f); }
        else if (d.At != Vector3.Zero) FocusEntity(d.At, 60f);
    }

    void DcFixSelected()
    {
        int mark = _undoTop, n = 0;
        foreach (int k in _dcList.GetSelectedItems()) if (k < _dcIssues.Count && _dcIssues[k].Ins != null && !_dcIssues[k].Fixed) n += DcFixPrefab(_dcIssues[k]);
        n += DcFixOcean(_dcList.GetSelectedItems().Where(k => k < _dcIssues.Count).Select(k => _dcIssues[k]).ToList());   // WaterMapEditor.cs
        UndoFold(mark, "double check fixes");
        _dcLast = $"fixed {n} (one undo step)";
        DcShowWindow();
    }

    Control DcTabButtons()
    {
        var row = new HBoxContainer();
        var b = new Button { Text = "Double check the open map now" };
        b.Pressed += () => _ = DcRunAsync(GenBool("dc.autofix"), true);
        row.AddChild(b);
        return row;
    }

    void ShowDoubleCheck() { DcShowWindow(); if (_dcIssues.Count == 0 && _dcLast.Length == 0) _ = DcRunAsync(false, true); }

    // ---------------------------------------------------------------- verification (eval)
    // Breaks the map on purpose (lifts a rock 8 m, sinks one prop 15 m, lifts a monument 6 m, shears the alpha map to
    // another resolution and clears one monument's holes), runs check + fix and verifies every planted fault was found
    // and repaired, then undoes everything (one undo step for the fixes).
    string _dcDebug = "";
    async Task DebugDoubleCheckAsync(bool plant)
    {
        string R(string s) { _dcDebug = s; GD.Print("[doublecheck] DEBUG " + s); return s; }
        if (_heightRaw == null) { R("FAIL no map"); return; }
        if (_genValues.Count == 0) LoadGenSettings();
        var saved = new Dictionary<string, string>(_genValues);
        _genValues["dc.monuments"] = _genValues["dc.rocks"] = _genValues["dc.other"] = _genValues["dc.alpha"] = "true"; _genValues["dc.fitterrain"] = "true";
        try
        {
            // baseline: a fresh map should be (nearly) clean
            string baseline = await DcRunAsync(false, false);
            int base0 = _dcIssues.Count(i => !i.Kind.StartsWith("alpha")), alphaBase = _dcIssues.Count(i => i.Kind is "alpha-missing" or "alpha-misplaced" or "alpha-res");
            if (!plant) { R($"ok baseline: {baseline}"); DcShowWindow(); return; }
            int depth0 = _undoTop;
            var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).ToList();
            Inst rock = live.FirstOrDefault(i => DcIsRock(InstPath(i) ?? "") && !_dcIssues.Any(d => d.Ins == i) && DcWorldAabb(i, out _));
            Inst prop = live.FirstOrDefault(i => (InstPath(i) ?? "").Contains("/autospawn/", System.StringComparison.OrdinalIgnoreCase) && !DcIsRock(InstPath(i)) && !(InstPath(i)).Contains("/monument/") && !_dcIssues.Any(d => d.Ins == i) && DcWorldAabb(i, out var b) && b.Size.Y < 6f && !GenS("dc.ignore").Split(',').Any(s => s.Length > 0 && InstPath(i).Contains(s.Trim())));
            Inst mon = live.FirstOrDefault(i => (InstPath(i) ?? "").Contains("/monument/") && AnchorFit(i).n > 0 && !_dcIssues.Any(d => d.Ins == i));
            var planted = new List<(Inst ins, string kind, GTransform orig)>();
            void Move(Inst i, float dy, string kind) { if (i == null) return; var t0 = i.Node.GlobalTransform; var t1 = t0; t1.Origin += new Vector3(0, dy, 0); i.Node.GlobalTransform = t1; Push(new TransformOp(this, i, t0, t1)); planted.Add((i, kind, t0)); }
            Move(rock, 8f + (DcWorldAabb(rock, out var rb) ? rb.Size.Y : 0f), "floating");
            Move(prop, -15f, "buried");
            Move(mon, 15f, "floating");
            // alpha: clear the stamped holes (expected from the baseline run) → missing; then shear by changing the resolution
            int holesCleared = 0;
            if (_dcExpectedAlpha != null && _alphaMap?.data != null)
            {
                var idx = new List<int>();
                for (int k = 0; k < _dcExpectedAlpha.Length; k++) if (_dcExpectedAlpha[k] < 128 && _alphaMap.data[k] < 128) idx.Add(k);
                if (idx.Count > 0)
                {
                    var op = new PlanePaintOp(this, _alphaMap, "plant alpha", idx.ToArray(), idx.Select(k => _alphaMap.data[k]).ToArray(), idx.Select(_ => (byte)255).ToArray(), _alphaRes);
                    op.DoRedo(); Push(op); holesCleared = idx.Count;
                }
            }
            int ar0 = _alphaRes; byte[] ad0 = _alphaMap?.data;
            if (_alphaMap?.data != null)
            {
                int bad = ar0 / 2; var nd = new byte[bad * bad]; for (int r = 0; r < bad; r++) for (int c = 0; c < bad; c++) nd[r * bad + c] = ad0[(r * 2) * ar0 + c * 2];
                var md = _alphaMap;
                void Set(byte[] d, int rr) { md.data = d; _alphaRes = rr; UpdateShaderTerrainTextures(); }
                Set(nd, bad); Push(new DelegateOp("plant alpha res", () => Set(ad0, ar0), () => Set(nd, bad)));
            }
            int depthPlanted = _undoTop;
            string run = await DcRunAsync(true, true);
            var found = planted.Select(p => (p.kind, hit: _dcIssues.Any(d => d.Ins == p.ins && d.Kind == p.kind && d.Fixed))).ToList();
            bool resFixed = _alphaRes == ar0;
            bool oneStep = _undoTop == depthPlanted + 1;
            // after the fix, a re-check finds nothing planted any more
            string after = await DcRunAsync(false, false);
            int remain = planted.Count(p => _dcIssues.Any(d => d.Ins == p.ins && d.Kind == p.kind));
            int alphaRemain = _dcIssues.Where(i => i.Kind is "alpha-missing" or "alpha-misplaced" or "alpha-res").Sum(i => System.Math.Max(1, i.Texels));
            // undo the fixes and the planted faults
            while (_undoTop > depth0) Undo();
            bool restored = _alphaRes == ar0 && planted.All(p => p.ins.Node.GlobalTransform.Origin.DistanceTo(p.orig.Origin) < 0.01f);
            bool ok = found.All(f => f.hit) && planted.Count >= 2 && resFixed && oneStep && remain == 0 && alphaRemain <= alphaBase && restored;
            R($"{(ok ? "ok" : "FAIL")} baselineIssues={base0} alphaBaseline={alphaBase} planted=[{string.Join(",", planted.Select(p => p.kind + ":" + System.IO.Path.GetFileNameWithoutExtension(InstPath(p.ins))))}] found+fixed=[{string.Join(",", found.Select(f => f.hit))}] holesCleared={holesCleared} alphaResFixed={resFixed} oneUndoStep={oneStep} remainAfterFix={remain} alphaRemain={alphaRemain} undoRestored={restored} | fix: {run} | recheck: {after}");
        }
        catch (System.Exception ex) { R("FAIL " + ex); }
        finally { _genValues.Clear(); foreach (var kv in saved) _genValues[kv.Key] = kv.Value; }
    }
}
