using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Oxide CopyPaste plugin files (oxide/data/copypaste/*.json). Layout written by CopyPaste.cs CopyLoop/EntityData:
//   default  {position{x,y,z} (copy origin, Unity world), rotationy, rotationdiff (radians, player yaw at copy)}
//   entities [{prefabname, skinid, flags{}, pos{x,y,z} (origin-relative, un-rotated by rotationdiff), rot{x,y,z} (Unity
//             euler RADIANS minus rotationdiff on y), scale?, grade? (BuildingGrade int), children[] (pos/rot LOCAL, euler
//             DEGREES), IOEntity{oldID, inputs[{connectedID,connectedToSlot,type…}], outputs[{…linePoints,slackLevels}], …}}]
//   protocol {items:2, version{Major,Minor,Patch}}
// Paste (PreLoadData/TryPaste): world = Ry(rotCor)·pos + start(+height); rot = Euler((0,rotCor,0)+rot)·Rad2Deg; autoHeight
// moves origin y to max ground under foundations +1 (+height). Pasteback = default.position + rotationdiff, no autoHeight.
public partial class Main
{
    sealed class CpEntity
    {
        public string Prefab; public Vector3 Pos, Rot; public Vector3? Scale; public int Grade = -1; public ulong Skin;
        public ulong IoId; public List<(ulong id, int slot, int type)> Outs = new();
        public float? Timer; public int? Freq, Branch, Target; public string Rc;
        public List<CpEntity> Children = new();
        public string Raw;   // the entity's JSON as read (CopyPasteEditor.cs keeps every field it does not edit)
    }
    sealed class CpFile { public Vector3 Origin; public float RotDiff, RotY; public int VMajor, VMinor, VPatch; public List<CpEntity> Entities = new(); public string Path; }
    sealed class CpOpts { public bool AutoHeight = true, Deployables = true, Children = true, Group = true, CheckPlaced = true; public float Height, BlockCollision; }

    static readonly Dictionary<string, string> CpReplacePrefab = new()
    {
        { "assets/rust.ai/nextai/testridablehorse.prefab", "assets/content/vehicles/horse/ridablehorse.prefab" },
        { "assets/content/vehicles/horse/ridablehorse2.prefab", "assets/content/vehicles/horse/ridablehorse.prefab" },
        { "assets/prefabs/deployable/windmill/windmillsmall/electric.windmill.small.prefab", "assets/prefabs/deployable/windmill/electric.windmill.small.prefab" },
    };

    // ---------------------------------------------------------------- parse
    static float CpF(JsonElement o, string k, float d = 0f)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(k, out var v)) return d;
        return CpNum(v, d);
    }
    static float CpNum(JsonElement v, float d = 0f)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetDouble(out var x) ? (float)x : d;
        if (v.ValueKind == JsonValueKind.True) return 1f;
        if (v.ValueKind != JsonValueKind.String) return d;
        string s = v.GetString() ?? "";
        if (s.Contains(',') && !s.Contains('.')) s = s.Replace(',', '.');   // plugin writes ToString() in the server's culture
        return float.TryParse(s, System.Globalization.NumberStyles.Float, ci, out var f) ? f : d;
    }
    static ulong CpU(JsonElement o, string k)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(k, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetUInt64(out var u) ? u : (v.TryGetDouble(out var dd) && dd > 0 ? (ulong)dd : 0);
        return v.ValueKind == JsonValueKind.String && ulong.TryParse(v.GetString(), out var s) ? s : 0;
    }
    static Vector3 CpV(JsonElement o, string k) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object ? new Vector3(CpF(v, "x"), CpF(v, "y"), CpF(v, "z")) : Vector3.Zero;
    static bool CpHas(JsonElement o, string k, out JsonElement v) { v = default; return o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out v) && v.ValueKind != JsonValueKind.Null; }

    static CpEntity CpParseEntity(JsonElement e)
    {
        var c = new CpEntity
        {
            Prefab = CpHas(e, "prefabname", out var pn) ? pn.GetString() : null,
            Pos = CpV(e, "pos"), Rot = CpV(e, "rot"), Skin = CpU(e, "skinid"), Raw = e.GetRawText(),
        };
        if (CpHas(e, "scale", out var sc) && sc.ValueKind == JsonValueKind.Object) c.Scale = CpV(e, "scale");
        if (CpHas(e, "grade", out var g))
        {
            if (g.ValueKind == JsonValueKind.String && System.Array.FindIndex(GradeNames, n => n.Equals(g.GetString(), System.StringComparison.OrdinalIgnoreCase)) is int gi && gi >= 0) c.Grade = gi;
            else c.Grade = System.Math.Clamp((int)CpNum(g), 0, GradeNames.Length - 1);
        }
        if (CpHas(e, "cctv", out var cc) && CpHas(cc, "rcIdentifier", out var rc) && rc.ValueKind == JsonValueKind.String) c.Rc = rc.GetString();
        if (CpHas(e, "IOEntity", out var io) && io.ValueKind == JsonValueKind.Object)
        {
            c.IoId = CpU(io, "oldID");
            if (CpHas(io, "outputs", out var outs) && outs.ValueKind == JsonValueKind.Array)
                foreach (var o in outs.EnumerateArray()) c.Outs.Add((CpU(o, "connectedID"), (int)CpF(o, "connectedToSlot"), (int)CpF(o, "type")));
            if (CpHas(io, "timerLength", out var t)) c.Timer = CpNum(t);
            if (CpHas(io, "frequency", out var f)) c.Freq = (int)CpNum(f);
            if (CpHas(io, "branchAmount", out var b)) c.Branch = (int)CpNum(b);
            if (CpHas(io, "targetNumber", out var tn)) c.Target = (int)CpNum(tn);
        }
        if (CpHas(e, "children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var x in ch.EnumerateArray()) if (x.ValueKind == JsonValueKind.Object) c.Children.Add(CpParseEntity(x));
        return c;
    }

    static CpFile ParseCopyPaste(string path)
    {
        using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (!CpHas(root, "entities", out var ents) || ents.ValueKind != JsonValueKind.Array) throw new System.Exception("no \"entities\" array — not a CopyPaste file");
        var f = new CpFile { Path = path };
        if (CpHas(root, "default", out var d)) { f.Origin = CpV(d, "position"); f.RotDiff = CpF(d, "rotationdiff"); f.RotY = CpF(d, "rotationy"); }
        if (CpHas(root, "protocol", out var p) && CpHas(p, "version", out var v))
        {
            if (v.ValueKind == JsonValueKind.Object) { f.VMajor = (int)CpF(v, "Major"); f.VMinor = (int)CpF(v, "Minor"); f.VPatch = (int)CpF(v, "Patch"); }
            else if (v.ValueKind == JsonValueKind.String) { var parts = (v.GetString() ?? "").Split('.'); int.TryParse(parts.ElementAtOrDefault(0), out f.VMajor); int.TryParse(parts.ElementAtOrDefault(1), out f.VMinor); int.TryParse(parts.ElementAtOrDefault(2), out f.VPatch); }
        }
        foreach (var e in ents.EnumerateArray()) if (e.ValueKind == JsonValueKind.Object) f.Entities.Add(CpParseEntity(e));
        return f;
    }

    static bool CpVersionBelow(CpFile f, int a, int b, int c) => (f.VMajor, f.VMinor, f.VPatch).CompareTo((a, b, c)) < 0;
    static bool CpIsFoundation(string p) => p != null && (p.Contains("/foundation/") || p.Contains("/foundation.triangle/"));

    // ---------------------------------------------------------------- import
    // Unity Quaternion.Euler(0,deg,0) * v
    static Vector3 CpYaw(Vector3 v, float deg)
    {
        float r = Mathf.DegToRad(deg), c = Mathf.Cos(r), s = Mathf.Sin(r);
        return new Vector3(v.X * c + v.Z * s, v.Y, -v.X * s + v.Z * c);
    }
    static Transform3D CpXf(Vector3 unityPos, Vector3 eulerDeg, Vector3? scale)
    {
        var b = new Basis(UnityEulerToGodot(eulerDeg.X, eulerDeg.Y, eulerDeg.Z));
        if (scale is Vector3 s && s != Vector3.One && s != Vector3.Zero) b = b.ScaledLocal(s);
        return new Transform3D(b, new Vector3(unityPos.X, unityPos.Y, -unityPos.Z));
    }

    // Place every entity of a CopyPaste file as editor prefabs. start = paste origin (Unity world), rotDeg = rotation
    // correction (degrees). One undo step (places + IO wiring); result selected (and grouped). Returns a summary line.
    string ImportCopyPaste(CpFile f, Vector3 start, float rotDeg, CpOpts o, List<Inst> placedOut = null)
        => ImportCopyPasteCore(f, start, rotDeg, o, placedOut, null).GetAwaiter().GetResult();   // no progress window: runs synchronously

    // busy != null: progress window (CopyPasteProgress.cs) — reports per prefab, yields frames, Cancel removes what was placed.
    async System.Threading.Tasks.Task<string> ImportCopyPasteCore(CpFile f, Vector3 start, float rotDeg, CpOpts o, List<Inst> placedOut, Busy busy)
    {
        if (world == null || bundles == null) return "[copypaste] no map open";
        start.Y += o.Height;
        var flat = new List<(CpEntity e, Transform3D xf, bool child)>();
        int skipPillar = 0, skipLock = 0, skipDeploy = 0, skipChild = 0;
        bool oldLocks = CpVersionBelow(f, 4, 2, 0);
        void AddKids(CpEntity p, Transform3D pxf)
        {
            foreach (var c in p.Children)
            {
                if (!o.Children) { skipChild++; continue; }
                var lxf = CpXf(c.Pos, c.Rot, c.Scale);
                var wxf = pxf * lxf;
                flat.Add((c, wxf, true));
                AddKids(c, wxf);
            }
        }
        foreach (var e in f.Entities)
        {
            string pn = e.Prefab ?? "";
            if (pn.Contains("pillar")) { skipPillar++; continue; }
            if (oldLocks && pn.Contains("locks")) { skipLock++; continue; }
            if (!o.Deployables && e.Grade < 0) { skipDeploy++; continue; }
            var up = start + CpYaw(e.Pos, rotDeg);
            var xf = CpXf(up, new Vector3(Mathf.RadToDeg(e.Rot.X), Mathf.RadToDeg(e.Rot.Y) + rotDeg, Mathf.RadToDeg(e.Rot.Z)), e.Scale);
            flat.Add((e, xf, false));
        }
        // auto height: origin y -> highest terrain under the foundations + 1 (plugin FindBestHeight); no foundations -> terrain at origin
        float dy = 0f;
        if (o.AutoHeight)
        {
            float best = float.MinValue;
            foreach (var (e, xf, child) in flat) if (!child && CpIsFoundation(e.Prefab)) best = Mathf.Max(best, SampleTerrain(xf.Origin.X, xf.Origin.Z));
            best = best == float.MinValue ? SampleTerrain(start.X, -start.Z) : best + 1f;
            dy = best + o.Height - start.Y;
        }
        foreach (var (e, xf, _) in flat.ToList()) AddKids(e, xf);   // children follow their parent (dy applied below to all)
        // plugin "blockcollision r": refuse the whole paste if any root entity has an existing prefab within r m
        if (o.BlockCollision > 0f)
        {
            float r2 = o.BlockCollision * o.BlockCollision;
            var roots = flat.Where(x => !x.child).Select(x => x.xf.Origin + new Vector3(0, dy, 0)).ToList();
            foreach (var ins in instances)
            {
                if (!InstAlive(ins) || ins.Node.Visible == false) continue;
                var p = ins.Node.GlobalPosition;
                foreach (var q in roots) if (p.DistanceSquaredTo(q) <= r2)
                {
                    string m = $"[copypaste] paste blocked: {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))} within {o.BlockCollision:0.##} m (blockcollision)";
                    GD.Print(m); return m;
                }
            }
        }
        // plugin "checkplaced" (default on): skip an entity when the same prefab already sits at that spot (≤1 cm)
        var existing = new Dictionary<(int, int, int), List<(string path, Vector3 p)>>();
        static (int, int, int) Cell(Vector3 p) => ((int)Mathf.Floor(p.X), (int)Mathf.Floor(p.Y), (int)Mathf.Floor(p.Z));
        if (o.CheckPlaced)
            foreach (var ins in instances)
            {
                if (!InstAlive(ins)) continue;
                var p = ins.Node.GlobalPosition; var c = Cell(p);
                if (!existing.TryGetValue(c, out var l)) existing[c] = l = new();
                l.Add((InstPath(ins), p));
            }
        bool AlreadyPlaced(string path, Vector3 p)
        {
            if (!o.CheckPlaced) return false;
            var c = Cell(p);
            for (int dx = -1; dx <= 1; dx++) for (int dy2 = -1; dy2 <= 1; dy2++) for (int dz = -1; dz <= 1; dz++)
                if (existing.TryGetValue((c.Item1 + dx, c.Item2 + dy2, c.Item3 + dz), out var l) && l.Any(x => x.path == path && x.p.DistanceTo(p) <= 0.01f)) return true;
            return false;
        }
        int skipPlaced = 0;

        var ops = new List<IUndoable>();
        var placed = new List<Inst>();
        var byIo = new Dictionary<ulong, Inst>();
        var unknown = new Dictionary<string, int>();
        int blocks = 0, failed = 0;
        int gid = o.Group ? ++_groupCounter : 0;
        int fi = 0;
        PlaceWarmPaths(flat.Select(f => CpReplacePrefab.TryGetValue(f.e.Prefab ?? "", out var r) ? r : f.e.Prefab));   // PlaceWarm.cs
        foreach (var (e, xf0, child) in flat)
        {
            if (busy != null)
            {
                BusyReport(busy, fi / (float)System.Math.Max(1, flat.Count), $"{fi} / {flat.Count} entities  ({placed.Count} placed)");
                await BusyYield(busy);
                if (busy.Cancelled) return CpCancelImport(placed, f);
            }
            fi++;
            string path = e.Prefab ?? "";
            if (CpReplacePrefab.TryGetValue(path, out var rp)) path = rp;
            var go = path != "" ? bundles.ResolveGameObject(path) : null;
            if (go == null && path != path.ToLowerInvariant()) { path = path.ToLowerInvariant(); go = bundles.ResolveGameObject(path); }
            if (go == null || pool.TryGetId(path) == null) { string uk = path == "" ? "(no prefabname)" : path; unknown[uk] = unknown.TryGetValue(uk, out int n) ? n + 1 : 1; continue; }
            var xf = xf0; xf.Origin += new Vector3(0, dy, 0);
            if (AlreadyPlaced(path, xf.Origin)) { skipPlaced++; continue; }
            if (e.Scale == null && PrefabRootScale(go) is var rs && rs != Vector3.One) xf.Basis = xf.Basis.ScaledLocal(rs);   // game keeps the root's own scale
            bool block = e.Grade >= 0 && BlockInfoFor(go, path) != null;
            Node3D node;
            _blockBuildGrade = block ? e.Grade : 0;
            try { node = PlacePrefabXf(go, path, xf); } finally { _blockBuildGrade = 0; }
            if (node == null) { failed++; continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true, GroupId = gid };
            instances.Add(ins);
            _newPlacements.Add(path);
            if (block) { _blockGrade[ins] = e.Grade; blocks++; }
            ops.Add(new PlaceOp(this, ins, world));
            placed.Add(ins);
            if (e.IoId != 0) byIo.TryAdd(e.IoId, ins);
            _cpEntityOf[ins] = e;
            if (e.Skin != 0 && _cbeCapture == null)   // the CopyPaste Editor sets them itself
            {
                if (block) { var br = new BsRec { Skin = e.Skin }; BsSetRaw(ins, br); } else ExtSet(ins, new ExtRec { Skin = e.Skin });
            }
            _cbeCapture?.Add((ins, e));   // CopyPasteEditor.cs: which placed prefab is which entity
        }
        // IO: outputs reference the other entity's old net id + its input slot
        int wires = 0, wireSkip = 0;
        var ioBefore = _io.Select(x => x.Clone()).ToList();
        foreach (var ins in placed)
        {
            var e = _cpEntityOf[ins];
            if (e.IoId == 0 && e.Rc == null) continue;
            int a = EnsureRec(ins);
            if (a < 0) { wireSkip += e.Outs.Count(x => x.id != 0); continue; }
            var ar = _io[a];
            if (e.Timer is float t) ar.timerLength = t;
            if (e.Freq is int fq) ar.frequency = fq;
            if (e.Branch is int br) ar.branchAmount = br;
            if (e.Target is int tg) ar.targetCounterNumber = tg;
            if (e.Rc != null) ar.rcIdentifier = e.Rc;
            for (int s = 0; s < e.Outs.Count; s++)
            {
                var (tid, slot, type) = e.Outs[s];
                if (tid == 0) continue;
                if (!byIo.TryGetValue(tid, out var tins)) { wireSkip++; continue; }
                int b = EnsureRec(tins);
                if (b < 0 || b == a) { wireSkip++; continue; }
                var brc = _io[b];
                if (s >= ar.outputs.Count || slot < 0 || slot >= brc.inputs.Count) { wireSkip++; continue; }
                ar.outputs[s] = new IOConn { fullPath = brc.fullPath, x = brc.ux, y = brc.uy, z = brc.uz, input = false, connectedTo = slot, type = type };
                brc.inputs[slot] = new IOConn { fullPath = ar.fullPath, x = ar.ux, y = ar.uy, z = ar.uz, input = true, connectedTo = s, type = type };
                wires++;
            }
        }
        foreach (var ins in placed) _cpEntityOf.Remove(ins);
        if (_io.Count != ioBefore.Count || wires > 0)
        {
            _ioDirty = true;
            ops.Add(new EntityOp<IOEntityRec>("copypaste io", _io, ioBefore, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
            RebuildIOVisuals(); RefreshIOPanel();
        }
        if (ops.Count > 0)
        {
            Push(new CompositeOp("import copypaste", ops));
            if (placed.Count > 0)
            {
                Select(placed[0]);
                _selection.Clear();
                foreach (var p in placed) _selection.Add(p);
            }
        }
        placedOut?.AddRange(placed);
        var sb = new System.Text.StringBuilder();
        sb.Append($"[copypaste] {System.IO.Path.GetFileName(f.Path)}: placed {placed.Count}/{flat.Count} ({blocks} building block(s), {wires} IO wire(s))");
        sb.Append($" at Unity ({start.X:F1},{start.Y + dy:F1},{start.Z:F1}) rot {rotDeg:F1}°");
        if (unknown.Count > 0) sb.Append($" | {unknown.Values.Sum()} unknown prefab(s): " + string.Join(", ", unknown.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key} x{k.Value}")) + (unknown.Count > 12 ? ", …" : ""));
        if (failed > 0) sb.Append($" | {failed} failed to build");
        if (skipPillar + skipLock + skipDeploy + skipChild + skipPlaced > 0) sb.Append($" | skipped: {skipPillar} pillar, {skipLock} legacy lock, {skipDeploy} deployable, {skipChild} child, {skipPlaced} already placed");
        if (wireSkip > 0) sb.Append($" | {wireSkip} wire(s) not restored");
        _cpLastUnknown = unknown;
        GD.Print(sb.ToString());
        return sb.ToString();
    }
    readonly Dictionary<Inst, CpEntity> _cpEntityOf = new();
    List<(Inst ins, CpEntity e)> _cbeCapture;
    Dictionary<string, int> _cpLastUnknown = new();

    // ---------------------------------------------------------------- export
    // Selection -> CopyPaste file (protocol 4.3.0). Origin = selection centre (XZ) at the lowest foundation (or prefab) y,
    // rotationdiff 0, so "/paste" lands it like the copy and "/pasteback" puts it back at these exact map coordinates.
    string ExportCopyPaste(List<Inst> targets, string path)
    {
        targets = targets.Where(InstAlive).ToList();
        if (targets.Count == 0) return "[copypaste] export: nothing selected";
        SyncIOPositions();
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        string S(float v) => v.ToString("R", ci);
        var ups = targets.Select(i => { var p = i.Node.GlobalTransform.Origin; return new Vector3(p.X, p.Y, -p.Z); }).ToList();
        var found = targets.Select((t, k) => (t, k)).Where(x => CpIsFoundation(InstPath(x.t))).Select(x => ups[x.k].Y).ToList();
        var origin = new Vector3(ups.Average(u => u.X), found.Count > 0 ? found.Min() : ups.Min(u => u.Y), ups.Average(u => u.Z));
        var ioId = new Dictionary<Inst, ulong>();
        var recOf = new Dictionary<Inst, IOEntityRec>();
        foreach (var t in targets) { var r = _io.FirstOrDefault(x => x.Inst == t && RecLive(x)); if (r != null) { recOf[t] = r; ioId[t] = 1000001UL + (ulong)ioId.Count; } }
        Inst InstOf(IOConn c) { if (c == null) return null; int k = FindRecAt(c.fullPath, c.x, c.y, c.z); return k >= 0 ? _io[k].Inst : null; }
        object Vec(float x, float y, float z) => new Dictionary<string, object> { ["x"] = S(x), ["y"] = S(y), ["z"] = S(z) };
        object Num3(Vector3 v) => new Dictionary<string, object> { ["x"] = v.X, ["y"] = v.Y, ["z"] = v.Z };
        // locks go back on their door / box as children in slot Lock (the plugin parents them; flattened on import)
        var parentOf = new Dictionary<int, int>();
        for (int k = 0; k < targets.Count; k++)
        {
            if (!(InstPath(targets[k]) ?? "").StartsWith("assets/prefabs/locks/")) continue;
            int best = -1; float bd = 2.2f;
            for (int j = 0; j < targets.Count; j++)
            {
                string pj = InstPath(targets[j]) ?? "";
                if (j == k || pj.StartsWith("assets/prefabs/locks/") || IsBlockInst(targets[j])) continue;
                float dd = ups[j].DistanceTo(ups[k]); if (dd < bd) { bd = dd; best = j; }
            }
            if (best >= 0) parentOf[k] = best;
        }
        var ents = new List<object>();
        var dicts = new Dictionary<string, object>[targets.Count];
        int wires = 0, nested = 0;
        for (int k = 0; k < targets.Count; k++)
        {
            var t = targets[k]; var gt = t.Node.GlobalTransform;
            var rel = ups[k] - origin;
            var eu = GodotQuatToUnityEuler(gt.Basis.GetRotationQuaternion());
            var d = new Dictionary<string, object>
            {
                ["prefabname"] = InstPath(t), ["skinid"] = IsBlockInst(t) ? (_bs.TryGetValue(t, out var bskin) ? bskin.Skin : 0UL) : SkSkinOf(t), ["flags"] = new Dictionary<string, object>(),
                ["pos"] = Vec(rel.X, rel.Y, rel.Z),
                ["rot"] = Vec(Mathf.DegToRad(eu.X), Mathf.DegToRad(eu.Y), Mathf.DegToRad(eu.Z)),
                ["ownerid"] = 0,
            };
            if (parentOf.TryGetValue(k, out int pk))
            {
                var lx = targets[pk].Node.GlobalTransform.AffineInverse() * gt;   // child pos/rot are LOCAL, euler degrees
                var le = GodotQuatToUnityEuler(lx.Basis.GetRotationQuaternion());
                d["pos"] = Vec(lx.Origin.X, lx.Origin.Y, -lx.Origin.Z);
                d["rot"] = Vec(le.X, le.Y, le.Z);
                d["slot"] = 0;
            }
            var sc = new Vector3(gt.Basis.X.Length(), gt.Basis.Y.Length(), gt.Basis.Z.Length());
            if ((sc - Vector3.One).Length() > 1e-3f) d["scale"] = Vec(sc.X, sc.Y, sc.Z);
            if (IsBlockInst(t)) d["grade"] = BlockGrade(t);
            if (recOf.TryGetValue(t, out var r))
            {
                var def = GetIODef(r.fullPath);
                var inputs = new List<object>();
                for (int s = 0; s < r.inputs.Count; s++)
                {
                    var c = r.inputs[s]; var src = InstOf(c);
                    int st = def != null && s < def.Inputs.Count ? def.Inputs[s].Type : (c?.type ?? 0);
                    inputs.Add(new Dictionary<string, object> { ["connectedID"] = src != null && ioId.TryGetValue(src, out var sid) ? sid : 0UL, ["connectedToSlot"] = c != null && src != null && ioId.ContainsKey(src) ? c.connectedTo : 0,
                        ["niceName"] = def != null && s < def.Inputs.Count ? def.Inputs[s].Name : "", ["wireColour"] = 0, ["type"] = st });
                }
                var outputs = new List<object>();
                var inv = gt.AffineInverse();
                for (int s = 0; s < r.outputs.Count; s++)
                {
                    var c = r.outputs[s]; var dst = InstOf(c);
                    bool on = c != null && dst != null && ioId.ContainsKey(dst);
                    int st = def != null && s < def.Outputs.Count ? def.Outputs[s].Type : (c?.type ?? 0);
                    var pts = new List<object>(); var slack = new List<object>();
                    if (on)
                    {
                        int ti = FindRecAt(c.fullPath, c.x, c.y, c.z);
                        var a = inv * SlotWorld(r, false, s); var b = inv * SlotWorld(_io[ti], true, c.connectedTo);   // linePoints are local to the output entity
                        pts.Add(Num3(new Vector3(a.X, a.Y, -a.Z))); pts.Add(Num3(new Vector3(b.X, b.Y, -b.Z)));
                        slack.Add(0f); slack.Add(0f);
                        wires++;
                    }
                    outputs.Add(new Dictionary<string, object> { ["connectedID"] = on ? ioId[dst] : 0UL, ["connectedToSlot"] = on ? c.connectedTo : 0,
                        ["niceName"] = def != null && s < def.Outputs.Count ? def.Outputs[s].Name : "", ["wireColour"] = 0, ["type"] = on ? c.type : st,
                        ["linePoints"] = pts, ["lineAnchors"] = new List<object>(), ["slackLevels"] = slack });
                }
                var io = new Dictionary<string, object> { ["inputs"] = inputs, ["outputs"] = outputs, ["oldID"] = ioId[t] };
                if (r.timerLength > 0) io["timerLength"] = r.timerLength;
                if (r.frequency != 0) io["frequency"] = r.frequency;
                if (r.branchAmount != 0) io["branchAmount"] = r.branchAmount;
                if (r.targetCounterNumber != 0) io["targetNumber"] = r.targetCounterNumber;
                d["IOEntity"] = io;
                if (!string.IsNullOrEmpty(r.rcIdentifier)) d["cctv"] = new Dictionary<string, object> { ["yaw"] = 0, ["pitch"] = 0, ["rcIdentifier"] = r.rcIdentifier };
            }
            dicts[k] = d;
        }
        for (int k = 0; k < targets.Count; k++)
        {
            if (!parentOf.TryGetValue(k, out int pk)) { ents.Add(dicts[k]); continue; }
            if (!dicts[pk].TryGetValue("children", out var cl)) dicts[pk]["children"] = cl = new List<object>();
            ((List<object>)cl).Add(dicts[k]); nested++;
        }
        var file = new Dictionary<string, object>
        {
            ["default"] = new Dictionary<string, object> { ["position"] = Vec(origin.X, origin.Y, origin.Z), ["rotationy"] = "0", ["rotationdiff"] = "0" },
            ["entities"] = ents,
            ["protocol"] = new Dictionary<string, object> { ["items"] = 2, ["version"] = new Dictionary<string, object> { ["Major"] = 4, ["Minor"] = 3, ["Patch"] = 0 } },
        };
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (System.Exception ex) { return $"[copypaste] export failed: {ex.Message}"; }
        string res = $"[copypaste] exported {ents.Count} entity(ies) ({targets.Count(IsBlockInst)} block(s), {recOf.Count} IO, {wires} wire(s), {nested} lock(s) as children) to {path}";
        GD.Print(res);
        return res;
    }

    // ---------------------------------------------------------------- UI
    PanelContainer _cpPanel; LineEdit _cpPathEdit, _cpRotEdit, _cpHeightEdit, _cpCollEdit; OptionButton _cpModeOpt; Label _cpInfo;
    CheckBox _cpAutoChk, _cpDeployChk, _cpChildChk, _cpGroupChk, _cpPlacedChk;
    FileDialog _cpOpenDlg, _cpSaveDlg;
    CpFile _cpFile;
    bool _cpArmed;   // "at cursor": next LMB on terrain pastes
    static readonly string[] CpModes = { "At cursor (click terrain)", "At screen centre", "Below camera", "Original coordinates (pasteback)" };

    // Menus (Menus.cs): File ▸ Import ▸ CopyPaste Building / File ▸ Export ▸ Selection to CopyPaste.
    void OpenCopyPastePanel()
    {
        if (_cpPanel == null) BuildCopyPastePanel();
        _cpPanel.Visible = true;
        _cpPanel.MoveToFront();
        if (_cpFile == null) PickCopyPasteFile();
    }

    void PickCopyPasteFile()
    {
        if (_cpOpenDlg == null)
        {
            _cpOpenDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Import CopyPaste file (oxide/data/copypaste/*.json)", OkButtonText = "Open" };
            _cpOpenDlg.AddFilter("*.json", "CopyPaste file");
            _cpOpenDlg.FileSelected += f => { _cpOpenDlg.Hide(); SlowOp("Importing CopyPaste building", () => LoadCopyPasteFile(f), System.IO.Path.GetFileName(f)); };   // SlowOps.cs
            AddChild(_cpOpenDlg);
        }
        _cpOpenDlg.PopupCenteredRatio(0.7f);
    }

    void LoadCopyPasteFile(string path)
    {
        if (_cpPanel == null) BuildCopyPastePanel();
        try { _cpFile = ParseCopyPaste(path); }
        catch (System.Exception ex) { _cpFile = null; _cpInfo.Text = "Could not read file: " + ex.Message; GD.Print($"[copypaste] {path}: {ex.Message}"); return; }
        _cpPathEdit.Text = path;
        int n = 0, bl = 0, io = 0;
        void Count(List<CpEntity> l) { foreach (var e in l) { n++; if (e.Grade >= 0) bl++; if (e.IoId != 0) io++; Count(e.Children); } }
        Count(_cpFile.Entities);
        _cpRotEdit.Text = Mathf.RadToDeg(_cpFile.RotDiff).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _cpInfo.Text = $"{System.IO.Path.GetFileName(path)} — {n} entities ({bl} building blocks, {io} IO), protocol {_cpFile.VMajor}.{_cpFile.VMinor}.{_cpFile.VPatch}\n" +
                       $"copied at ({_cpFile.Origin.X:F0}, {_cpFile.Origin.Y:F0}, {_cpFile.Origin.Z:F0}), yaw {Mathf.RadToDeg(_cpFile.RotDiff):F0}°";
    }

    void BuildCopyPastePanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _cpPanel = new PanelContainer { Name = "CopyPaste", Position = new Vector2(vs.X * 0.5f - 210, 90), CustomMinimumSize = new Vector2(420, 0), Visible = false };
        var v = new VBoxContainer();
        var hf = new HBoxContainer();
        _cpPathEdit = new LineEdit { PlaceholderText = "CopyPaste .json file", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Editable = false };
        var browse = new Button { Text = "Browse…" }; browse.Pressed += PickCopyPasteFile;
        hf.AddChild(_cpPathEdit); hf.AddChild(browse); v.AddChild(hf);
        _cpInfo = new Label { Text = "No file loaded", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        v.AddChild(_cpInfo);
        var hm = new HBoxContainer(); hm.AddChild(new Label { Text = "Placement", CustomMinimumSize = new Vector2(90, 0) });
        _cpModeOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var m in CpModes) _cpModeOpt.AddItem(m);
        _cpModeOpt.ItemSelected += idx => { _cpAutoChk.ButtonPressed = idx != 3; if (idx == 3 && _cpFile != null) _cpRotEdit.Text = Mathf.RadToDeg(_cpFile.RotDiff).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); };
        hm.AddChild(_cpModeOpt); v.AddChild(hm);
        var hr = new HBoxContainer(); hr.AddChild(new Label { Text = "Rotation °", CustomMinimumSize = new Vector2(90, 0) });
        _cpRotEdit = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(80, 0), TooltipText = "Rotation correction (yaw, degrees). The file's original yaw reproduces the copied orientation." };
        var bOrig = new Button { Text = "Original", TooltipText = "Yaw the base had when it was copied (rotationdiff)" };
        bOrig.Pressed += () => _cpRotEdit.Text = Mathf.RadToDeg(_cpFile?.RotDiff ?? 0f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        var bCam = new Button { Text = "Camera yaw", TooltipText = "Face the way the camera looks, like /paste uses the player's yaw" };
        bCam.Pressed += () => _cpRotEdit.Text = CpCameraYaw().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        hr.AddChild(_cpRotEdit); hr.AddChild(bOrig); hr.AddChild(bCam); v.AddChild(hr);
        var hh = new HBoxContainer(); hh.AddChild(new Label { Text = "Height adj m", CustomMinimumSize = new Vector2(90, 0) });
        _cpHeightEdit = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(80, 0) };
        _cpAutoChk = new CheckBox { Text = "Auto height", ButtonPressed = true, TooltipText = "Like the plugin: origin goes 1 m above the highest terrain under the foundations" };
        hh.AddChild(_cpHeightEdit); hh.AddChild(_cpAutoChk); v.AddChild(hh);
        var hc = new HBoxContainer(); hc.AddChild(new Label { Text = "Block coll. m", CustomMinimumSize = new Vector2(90, 0) });
        _cpCollEdit = new LineEdit { Text = "0", CustomMinimumSize = new Vector2(80, 0), TooltipText = "Plugin 'blockcollision': refuse the paste if an existing prefab is this close to a pasted entity (0 = off)" };
        _cpPlacedChk = new CheckBox { Text = "Check placed", ButtonPressed = true, TooltipText = "Plugin 'checkplaced': skip entities whose prefab already sits at the same spot (pasting twice)" };
        hc.AddChild(_cpCollEdit); hc.AddChild(_cpPlacedChk); v.AddChild(hc);
        var ho = new HBoxContainer();
        _cpDeployChk = new CheckBox { Text = "Deployables", ButtonPressed = true, TooltipText = "Off = building blocks only (plugin 'deployables false')" };
        _cpChildChk = new CheckBox { Text = "Children", ButtonPressed = true, TooltipText = "Child entities (locks, attachments) as separate prefabs at their parent's transform" };
        _cpGroupChk = new CheckBox { Text = "Group", ButtonPressed = true, TooltipText = "Group the pasted prefabs so a click selects / moves the whole base" };
        ho.AddChild(_cpDeployChk); ho.AddChild(_cpChildChk); ho.AddChild(_cpGroupChk); v.AddChild(ho);
        var hb = new HBoxContainer();
        var go = new Button { Text = "Import", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        go.Pressed += CopyPasteImportPressed;
        var cancel = new Button { Text = "Close" }; cancel.Pressed += () => { _cpPanel.Visible = false; _cpArmed = false; };
        hb.AddChild(go); hb.AddChild(cancel); v.AddChild(hb);
        _cpPanel.AddChild(v);
        MakeFloating(_cpPanel, "Import CopyPaste (Oxide)", 420, 0);
    }

    CpOpts CpReadOpts() => new CpOpts
    {
        AutoHeight = _cpAutoChk?.ButtonPressed ?? true, Deployables = _cpDeployChk?.ButtonPressed ?? true,
        Children = _cpChildChk?.ButtonPressed ?? true, Group = _cpGroupChk?.ButtonPressed ?? true, Height = ParseF(_cpHeightEdit?.Text ?? "0"),
        CheckPlaced = _cpPlacedChk?.ButtonPressed ?? true, BlockCollision = Mathf.Max(0f, ParseF(_cpCollEdit?.Text ?? "0")),
    };

    // Unity yaw (degrees) of the camera's view direction.
    float CpCameraYaw()
    {
        if (_cam == null) return 0f;
        var fwd = -_cam.GlobalTransform.Basis.Z;
        return Mathf.RadToDeg(Mathf.Atan2(fwd.X, -fwd.Z));
    }

    void CopyPasteImportPressed()
    {
        if (_cpFile == null) { _cpInfo.Text = "Choose a file first"; return; }
        int mode = _cpModeOpt.Selected;
        if (mode == 0) { _cpArmed = true; _cpInfo.Text = "Click the terrain where the paste origin goes (Close cancels)."; return; }
        Vector3? start = CpStartFor(mode, null);
        if (start == null) { _cpInfo.Text = "No terrain at the placement point"; return; }
        _ = CopyPasteImportWithProgress(start.Value);   // CopyPasteProgress.cs
    }

    // Paste origin (Unity world) for a placement mode; null = no terrain hit.
    Vector3? CpStartFor(int mode, Vector2? mouse)
    {
        if (mode == 3) return _cpFile?.Origin ?? Vector3.Zero;
        if (_cam == null) return null;
        if (mode == 2) { var c = _cam.GlobalPosition; return new Vector3(c.X, SampleTerrain(c.X, c.Z), -c.Z); }
        var pos = mouse ?? GetViewport().GetVisibleRect().Size * 0.5f;
        if (!RayTerrain(_cam.ProjectRayOrigin(pos), _cam.ProjectRayNormal(pos), out var hit)) return null;
        return new Vector3(hit.X, hit.Y, -hit.Z);
    }

    // Hook (_UnhandledInput LMB): armed "at cursor" paste.
    void CopyPasteClick(Vector2 mouse)
    {
        _cpArmed = false;
        var start = CpStartFor(0, mouse);
        if (start == null || _cpFile == null) { GD.Print("[copypaste] no terrain under cursor — paste cancelled"); return; }
        if (_cpPanel != null) _cpPanel.Visible = true;
        _ = CopyPasteImportWithProgress(start.Value);   // CopyPasteProgress.cs
    }

    void OpenCopyPasteExportDialog()
    {
        if (ActiveSelection().Count == 0) { GD.Print("[copypaste] export: select the prefabs to export first"); if (_status != null) _status.Text = "Select the prefabs to export first."; return; }
        if (_cpSaveDlg == null)
        {
            _cpSaveDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export selection as CopyPaste file", OkButtonText = "Export", CurrentFile = "rustbuild_export.json" };
            _cpSaveDlg.AddFilter("*.json", "CopyPaste file");
            _cpSaveDlg.FileSelected += f => { _cpSaveDlg.Hide(); SlowOp("Exporting CopyPaste building", () => ExportCopyPaste(ActiveSelection(), f.EndsWith(".json", System.StringComparison.OrdinalIgnoreCase) ? f : f + ".json")); };   // SlowOps.cs
            AddChild(_cpSaveDlg);
        }
        _cpSaveDlg.PopupCenteredRatio(0.7f);
    }


}
