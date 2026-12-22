using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Crate event (like the oil rig): a placed hackable locked crate (codelockedhackablecrate*, incl. the oil rig one) can carry
// a CH47 reinforcement event. Inspector ▸ Crate event: enable, respawn timer (minutes after it was looted / destroyed),
// number of heavy scientists, hack time, flight height; a CH47 flight path + one landing point.
//   • The flight path is a PathViz with BlobKind 4 (open, nodes at their own absolute height like the CH47 route), so the
//     normal path tool edits it (drag, Ctrl+click, insert, delete, smooth, resample, Snap = Set Height); the landing point
//     is its one interest node (picked + dragged over the terrain, InterestOp undo, can't be deleted). Deleting the path
//     (Delete / Hierarchy) removes the event (DeletePathOp kind 4 brings it back).
//   • Drawn whenever paths show: purple ribbon at the node heights + posts, the last node → landing descent, a landing pad
//     (green = fine, orange = warnings) and a yellow line to the crate; brighter while the crate or the path is selected.
//   • Warnings: landing under water, not flat (> 2.5 m height difference within 8 m), prefabs within 12 m, more than 150 m
//     or less than 12 m from the crate, path end far from the landing point; Check Clearance flies the CH47 hull + rotors
//     (SimOilRigClearance.cs) along the path and parks it on the landing point (terrain left to the flatness check).
// Saved in the RustBuild data blob as <crateEvent index id x y z rx ry rz enabled respawn npcs hack height><node/>…<land/>
// (Unity coordinates, index = the crate's saved prefab index, position for servers / other tools); co-op kind "crate"
// (the crate is found by its co-op id, then by position). The RustBuildHelper plugin runs it: hacking starts → a CH47
// spawns at node 0, flies the path, lands at the landing point, the heavy scientists run to the crate and guard it; the
// crate respawns `respawn` minutes after it was looted or destroyed.
public partial class Main
{
    sealed class CevCfg
    {
        public bool Enabled = true; public float Respawn = 30f, Hack = 0f, Height = 60f; public int Npcs = 6;
        public CevCfg Clone() => (CevCfg)MemberwiseClone();
        public bool Same(CevCfg o) => o != null && Enabled == o.Enabled && Respawn == o.Respawn && Hack == o.Hack && Height == o.Height && Npcs == o.Npcs;
    }
    sealed class CrateEv
    {
        public PathViz Pv; public Inst Crate; public string CrateNet; public uint CrateId;
        public VD CratePos = new(0, 0, 0), CrateRot = new(0, 0, 0);
        public CevCfg Cfg = new();
        public CevRes Res; public string Sig;
    }
    sealed class CevRes { public string Sig; public readonly List<(Vector3 at, string text, bool land)> Hits = new(); public int Samples; public string Summary = ""; }

    readonly Dictionary<PathViz, CrateEv> _cev = new();
    const float CevMaxDist = 150f, CevMinDist = 12f, CevFlat = 2.5f, CevClearR = 12f, CevMaxNpcs = 11;
    static readonly Color CevCol = new(0.8f, 0.45f, 1f), CevColLow = new(1f, 0.85f, 0.2f), CevColBad = new(1f, 0.2f, 0.15f);

    static bool IsHackCrate(string path) => path != null && path.Contains("codelockedhackablecrate", System.StringComparison.OrdinalIgnoreCase);
    IEnumerable<CrateEv> CevLive => _cev.Values.Where(e => _pathVizes.Contains(e.Pv));
    CrateEv CevOf(Inst ins) => ins == null ? null : CevLive.FirstOrDefault(e => e.Crate == ins);
    CrateEv CevOfPath(PathViz pv) => pv != null && pv.BlobKind == 4 && _cev.TryGetValue(pv, out var e) ? e : null;
    float CevHeight(PathViz pv) => CevOfPath(pv)?.Cfg.Height ?? 60f;
    VD CevLand(CrateEv e) { var l = PedInterest(e.Pv); return l.Count > 0 ? l[0] : null; }

    void CevMapReset() { _cev.Clear(); _cevUiFor = null; _cevUiSig = null; }

    // the crate's saved position / rotation / ids (kept for co-op and for an event whose crate is deleted)
    void CevSyncCrate(CrateEv e)
    {
        if (!InstAlive(e.Crate)) return;
        var pd = ExtSavedPd(e.Crate);
        e.CratePos = new VD(pd.position.x + 0f, pd.position.y + 0f, pd.position.z + 0f); e.CrateRot = new VD(pd.rotation.x + 0f, pd.rotation.y + 0f, pd.rotation.z + 0f);   // + 0: no "-0" in the saved data
        e.CrateId = e.Crate.Id; e.CrateNet = NetIdOf(e.Crate);
    }

    // ---------------------------------------------------------------- viz
    PathViz CevMakeViz(CrateEv e, VD[] nodes, VD land)
    {
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var mi = new MeshInstance3D { Name = "CrateEventPath", MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = new PD { name = "Crate event", spline = false, width = 5f, nodes = nodes }, Mesh = mi, Index = -2, BlobKind = 4, InterestNodesRaw = new XElement("interestNodes", VdEl(land)), ApcIndex = -1 };
        e.Pv = pv; _cev[pv] = e;
        _pathVizes.Add(pv);
        CevName(e);
        RebuildPathViz(pv);
        return pv;
    }

    void CevName(CrateEv e) { if (e.Pv != null) e.Pv.Data.name = $"Crate event {(InstAlive(e.Crate) ? System.IO.Path.GetFileNameWithoutExtension(InstPath(e.Crate)) : "crate")} ({e.CratePos.x:0}, {e.CratePos.z:0})"; }

    static Vector3 CevG(VD n) => new(n.x, n.y, -n.z);

    // Hook (RebuildPathViz)
    ArrayMesh CevMesh(PathViz pv, out Aabb bounds)
    {
        bounds = new Aabb();
        var e = CevOfPath(pv); var n = pv.Data.nodes;
        if (e == null || n == null || n.Length < 1) return null;
        var v = new List<Vector3>(); var c = new List<Color>(); var idx = new List<int>();
        void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color ca, Color cb)
        {
            int k = v.Count; v.Add(a); v.Add(b); v.Add(cc); v.Add(d); c.Add(ca); c.Add(ca); c.Add(cb); c.Add(cb);
            idx.Add(k); idx.Add(k + 1); idx.Add(k + 2); idx.Add(k); idx.Add(k + 2); idx.Add(k + 3);
        }
        bool hot = CevSelected(e);
        Color Dim(Color col) => hot ? col : col.Darkened(0.45f);
        var hits = e.Res != null && e.Res.Sig == CevSig(e) ? e.Res.Hits.Where(h => !h.land).Select(h => h.at).ToList() : new List<Vector3>();
        void Strip(Vector3 a, Vector3 b, float half, System.Func<Vector3, Color> col)
        {
            float len = a.DistanceTo(b); int k = Mathf.Max(1, Mathf.CeilToInt(len / 10f));
            var dir = new Vector3(b.X - a.X, 0f, b.Z - a.Z); var perp = (dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Right).Cross(Vector3.Up) * half;
            var p0 = a; var c0 = col(a);
            for (int i = 1; i <= k; i++)
            {
                var p1 = a.Lerp(b, i / (float)k); var c1 = col(p1);
                Quad(p0 - perp, p0 + perp, p1 + perp, p1 - perp, c0, c1);
                Quad(p0 + Vector3.Down * half * 0.6f, p0 + Vector3.Up * half * 0.6f, p1 + Vector3.Up * half * 0.6f, p1 + Vector3.Down * half * 0.6f, c0, c1);
                p0 = p1; c0 = c1;
            }
        }
        Color RouteCol(Vector3 p)
        {
            float g = Ch47Ground(p.X, p.Z);
            var col = p.Y < g ? CevColBad : p.Y < g + Ch47Hover ? CevColLow : CevCol;
            foreach (var h in hits) if (new Vector2(h.X - p.X, h.Z - p.Z).Length() < 25f) { col = CevColBad; break; }
            return Dim(col);
        }
        for (int s = 0; s + 1 < n.Length; s++) Strip(CevG(n[s]), CevG(n[s + 1]), 2.5f, RouteCol);
        var post = Dim(new Color(0.7f, 0.6f, 0.85f));
        foreach (var nd in n)
        {
            var p = CevG(nd); float g = Mathf.Min(Ch47Ground(p.X, p.Z), p.Y);
            Quad(new Vector3(p.X - 0.4f, g, p.Z), new Vector3(p.X + 0.4f, g, p.Z), new Vector3(p.X + 0.4f, p.Y, p.Z), new Vector3(p.X - 0.4f, p.Y, p.Z), post, post);
            Quad(new Vector3(p.X, g, p.Z - 0.4f), new Vector3(p.X, g, p.Z + 0.4f), new Vector3(p.X, p.Y, p.Z + 0.4f), new Vector3(p.X, p.Y, p.Z - 0.4f), post, post);
        }
        // start marker: a ring of posts at node 0 (where the CH47 spawns)
        var s0 = CevG(n[0]); var sc = Dim(new Color(0.4f, 1f, 0.5f));
        Quad(s0 + new Vector3(-5f, 0f, -5f), s0 + new Vector3(5f, 0f, -5f), s0 + new Vector3(5f, 0f, 5f), s0 + new Vector3(-5f, 0f, 5f), sc, sc);
        var land = CevLand(e);
        if (land != null)
        {
            var lg = CevG(land); var warn = CevWarnings(e).Count > 0 || (e.Res != null && e.Res.Sig == CevSig(e) && e.Res.Hits.Count > 0);
            // descent: last node → 15 m over the pad (the game's landing height), then a post down
            var top = lg + Vector3.Up * 15f;
            Strip(CevG(n[^1]), top, 1.2f, _ => Dim(new Color(0.9f, 0.6f, 1f)));
            var pc = Dim(warn ? new Color(1f, 0.55f, 0.1f) : new Color(0.3f, 1f, 0.45f));
            Quad(new Vector3(lg.X - 0.5f, lg.Y, lg.Z), new Vector3(lg.X + 0.5f, lg.Y, lg.Z), new Vector3(top.X + 0.5f, top.Y, top.Z), new Vector3(top.X - 0.5f, top.Y, top.Z), pc, pc);
            // pad: a 14 m square frame (a CH47 needs about that) just above the ground
            float r = 7f, w = 1.2f, y = lg.Y + 0.35f;
            Quad(new Vector3(lg.X - r, y, lg.Z - r), new Vector3(lg.X + r, y, lg.Z - r), new Vector3(lg.X + r, y, lg.Z - r + w), new Vector3(lg.X - r, y, lg.Z - r + w), pc, pc);
            Quad(new Vector3(lg.X - r, y, lg.Z + r - w), new Vector3(lg.X + r, y, lg.Z + r - w), new Vector3(lg.X + r, y, lg.Z + r), new Vector3(lg.X - r, y, lg.Z + r), pc, pc);
            Quad(new Vector3(lg.X - r, y, lg.Z - r), new Vector3(lg.X - r + w, y, lg.Z - r), new Vector3(lg.X - r + w, y, lg.Z + r), new Vector3(lg.X - r, y, lg.Z + r), pc, pc);
            Quad(new Vector3(lg.X + r - w, y, lg.Z - r), new Vector3(lg.X + r, y, lg.Z - r), new Vector3(lg.X + r, y, lg.Z + r), new Vector3(lg.X + r - w, y, lg.Z + r), pc, pc);
            // H
            Quad(new Vector3(lg.X - 3f, y, lg.Z - 3.5f), new Vector3(lg.X - 2f, y, lg.Z - 3.5f), new Vector3(lg.X - 2f, y, lg.Z + 3.5f), new Vector3(lg.X - 3f, y, lg.Z + 3.5f), pc, pc);
            Quad(new Vector3(lg.X + 2f, y, lg.Z - 3.5f), new Vector3(lg.X + 3f, y, lg.Z - 3.5f), new Vector3(lg.X + 3f, y, lg.Z + 3.5f), new Vector3(lg.X + 2f, y, lg.Z + 3.5f), pc, pc);
            Quad(new Vector3(lg.X - 2f, y, lg.Z - 0.5f), new Vector3(lg.X + 2f, y, lg.Z - 0.5f), new Vector3(lg.X + 2f, y, lg.Z + 0.5f), new Vector3(lg.X - 2f, y, lg.Z + 0.5f), pc, pc);
            // line to the crate over the ground
            if (InstAlive(e.Crate))
            {
                var cg = e.Crate.Node.GlobalPosition; var lc = Dim(new Color(1f, 0.9f, 0.25f));
                float len = new Vector2(cg.X - lg.X, cg.Z - lg.Z).Length(); int k = Mathf.Max(1, Mathf.CeilToInt(len / 4f));
                var dir = new Vector3(cg.X - lg.X, 0f, cg.Z - lg.Z); var perp = (dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Right).Cross(Vector3.Up) * 0.7f;
                for (int i = 0; i < k; i += 2)   // dashed, 1.5 m over the ground (the far terrain mesh is coarser than the height map)
                {
                    var a = lg.Lerp(cg, i / (float)k); var b = lg.Lerp(cg, Mathf.Min(1f, (i + 1) / (float)k));
                    a.Y = HeightAt(a.X, a.Z) + 1.5f; b.Y = HeightAt(b.X, b.Z) + 1.5f;
                    if (i + 1 >= k) b.Y = Mathf.Max(b.Y, cg.Y + 1.5f);
                    Quad(a - perp, a + perp, b + perp, b - perp, lc, lc);
                    Quad(a + Vector3.Down * 0.5f, a + Vector3.Up * 0.5f, b + Vector3.Up * 0.5f, b + Vector3.Down * 0.5f, lc, lc);
                }
                // a post over the crate
                Quad(cg + new Vector3(-0.35f, 1f, 0f), cg + new Vector3(0.35f, 1f, 0f), cg + new Vector3(0.35f, 12f, 0f), cg + new Vector3(-0.35f, 12f, 0f), lc, lc);
                Quad(cg + new Vector3(0f, 1f, -0.35f), cg + new Vector3(0f, 1f, 0.35f), cg + new Vector3(0f, 12f, 0.35f), cg + new Vector3(0f, 12f, -0.35f), lc, lc);
            }
        }
        if (v.Count == 0) return null;
        var lo = v[0]; var hi = v[0]; foreach (var q in v) { lo = lo.Min(q); hi = hi.Max(q); }
        bounds = new Aabb(lo, hi - lo);
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = v.ToArray(); arr[(int)Mesh.ArrayType.Color] = c.ToArray(); arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    bool CevSelected(CrateEv e) => _selPath == e.Pv || (e.Crate != null && (_selected == e.Crate || _selection.Contains(e.Crate)));

    // Hook (PedPickLine): the path at its heights + the descent to the pad
    List<Vector3> CevPickLine(PathViz pv)
    {
        var l = pv.Data.nodes.Select(CevG).ToList();
        if (CevOfPath(pv) is CrateEv e && CevLand(e) is VD land) l.Add(CevG(land) + Vector3.Up * 15f);
        return l;
    }

    // Interest sphere colour of the landing point (PedRefreshInterest hook)
    Color CevLandColor(PathViz pv) => CevOfPath(pv) is CrateEv e && CevWarnings(e).Count == 0 ? new Color(0.3f, 1f, 0.45f) : new Color(1f, 0.55f, 0.1f);

    float CevLength(PathViz pv)
    {
        var n = pv?.Data?.nodes; if (n == null) return 0f;
        float len = 0f; for (int i = 0; i + 1 < n.Length; i++) len += new Vector2(n[i + 1].x - n[i].x, n[i + 1].z - n[i].z).Length();
        return len;
    }

    // ---------------------------------------------------------------- landing checks
    List<string> CevWarnings(CrateEv e)
    {
        var w = new List<string>();
        var land = CevLand(e); var n = e.Pv.Data.nodes;
        if (!InstAlive(e.Crate)) w.Add("the crate is gone (deleted): the event is not saved");
        if (n == null || n.Length < 2) w.Add("the flight path needs at least 2 nodes");
        if (land == null) { w.Add("no landing point"); return w; }
        var lg = CevG(land);
        if (HeightAt(lg.X, lg.Z) < 0.5f) w.Add($"the landing point is under water ({-HeightAt(lg.X, lg.Z):0.0} m deep) — the heavy scientists drown");
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < 17; i++)
        {
            float a = Mathf.Tau * i / 16f, r = i == 16 ? 0f : (i % 2 == 0 ? 8f : 4f);
            float h = HeightAt(lg.X + Mathf.Cos(a) * r, lg.Z + Mathf.Sin(a) * r); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h);
        }
        if (hi - lo > CevFlat) w.Add($"not flat: {hi - lo:0.0} m height difference within 8 m — pick flatter ground");
        if (InstAlive(e.Crate))
        {
            var cg = e.Crate.Node.GlobalPosition; float d = new Vector2(cg.X - lg.X, cg.Z - lg.Z).Length();
            if (d > CevMaxDist) w.Add($"{d:0} m from the crate (more than {CevMaxDist:0} m): the heavy scientists have a long way to run");
            else if (d < CevMinDist) w.Add($"only {d:0} m from the crate: the CH47 lands on top of it");
        }
        var near = instances.Where(i => InstAlive(i) && i != e.Crate && i.Node.IsInsideTree() && new Vector2(i.Node.GlobalPosition.X - lg.X, i.Node.GlobalPosition.Z - lg.Z).Length() < CevClearR && Mathf.Abs(i.Node.GlobalPosition.Y - lg.Y) < 30f).Take(50).ToList();
        if (near.Count > 0) w.Add($"{near.Count} prefab(s) within {CevClearR:0} m of the landing point ({string.Join(", ", near.Take(3).Select(i => System.IO.Path.GetFileNameWithoutExtension(InstPath(i) ?? "?")))}) — Check Clearance");
        if (n != null && n.Length > 0) { float de = new Vector2(n[^1].x - land.x, n[^1].z - land.z).Length(); if (de > 400f) w.Add($"the path ends {de:0} m from the landing point: the CH47 flies the rest straight"); }
        return w;
    }

    // A flat, open spot 35–120 m (about 50 m) from the crate on land, with no prefab within 14 m; the best few are then
    // tested with the parked CH47 (hull + rotors vs the real colliders, so monument walls and buildings count too).
    Vector3 CevFindLanding(Vector3 cg)
    {
        Vector3 best = cg + new Vector3(40f, 0f, 0f); float bestScore = float.MaxValue;
        var cands = new List<(float score, Vector3 p)>();
        var others = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && new Vector2(i.Node.GlobalPosition.X - cg.X, i.Node.GlobalPosition.Z - cg.Z).Length() < 140f).Select(i => i.Node.GlobalPosition).ToList();
        float half = _heightSize * 0.5f - 20f;
        for (float r = 35f; r <= 120f; r += 10f)
            for (int k = 0; k < 24; k++)
            {
                float a = Mathf.Tau * k / 24f, x = cg.X + Mathf.Cos(a) * r, z = cg.Z + Mathf.Sin(a) * r;
                if (Mathf.Abs(x) > half || Mathf.Abs(z) > half) continue;
                float h0 = HeightAt(x, z); if (h0 < 1f) continue;
                float lo = h0, hi = h0;
                for (int i = 0; i < 8; i++) { float b = Mathf.Tau * i / 8f, h = HeightAt(x + Mathf.Cos(b) * 8f, z + Mathf.Sin(b) * 8f); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); }
                int crowd = others.Count(p => new Vector2(p.X - x, p.Z - z).Length() < 14f);
                float score = (hi - lo) * 4f + crowd * 50f + Mathf.Abs(r - 50f) * 0.05f + (hi - lo > CevFlat ? 100f : 0f);   // about 50 m: room for the rotors, a short run
                if (score < bestScore) { bestScore = score; best = new Vector3(x, h0, z); }
                if (hi - lo <= CevFlat) cands.Add((score, new Vector3(x, h0, z)));
            }
        if (cands.Count == 0) return best;
        try
        {
            var w = Ch47ColWorld(null, new Vector3(1e6f, -1e6f, 1e6f));
            foreach (var c in cands.OrderBy(q => q.score).Take(40)) if (CevParkedHits(w, c.p, cg).Count == 0) return c.p;
        }
        catch (System.Exception ex) { GD.PrintErr($"[crateev] landing search clearance: {ex.Message}"); }
        return best;
    }

    // The CH47 parked on the pad (nose away from the crate, ramp towards it): names of the colliders its hull / rotors touch.
    // Terrain is left to the flatness check.
    List<string> CevParkedHits(ChinookWorld w, Vector3 lg, Vector3 cg)
    {
        var fwd = new Vector3(lg.X - cg.X, 0f, lg.Z - cg.Z); if (fwd.LengthSquared() < 1e-4f) fwd = Vector3.Forward;
        var xf = new GTransform(new Basis(Vector3.Up, -Mathf.Atan2(fwd.X, -fwd.Z)), lg + Vector3.Up * 1.5f);
        float reach = _simOilRigClearanceReach + Ch47Margin * 1.7321f + 1f;
        SimOilRigClearanceCands(w, new Aabb(xf.Origin - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
        var names = new List<string>();
        foreach (var p in _simOilRigClearanceParts)
        {
            var pb = xf.Basis * p.B; var po = xf * p.O;
            foreach (int ci in _simOilRigClearanceCand)
                if (SimOilRigClearanceMeets(p, w.Cols[ci]) && SimOilRigClearancePartHitsCol(w, w.Cols[ci], p, pb, po, 0.3f, out _)) { string n = (p.Disc ? "rotor: " : "hull: ") + SimOilRigClearanceColName(w.Cols[ci]); if (!names.Contains(n)) names.Add(n); }
        }
        return names;
    }

    // ---------------------------------------------------------------- create / remove (undo)
    sealed class CevExistOp : IUndoable
    {
        readonly Main m; readonly CrateEv e; readonly bool add;
        public string Label => add ? "add crate event" : "remove crate event";
        public CevExistOp(Main m, CrateEv e, bool add) { this.m = m; this.e = e; this.add = add; }
        void On()
        {
            if (!e.Pv.Mesh.IsInsideTree()) m._pathsRoot.AddChild(e.Pv.Mesh);
            if (!m._pathVizes.Contains(e.Pv)) m._pathVizes.Add(e.Pv);
            m._cev[e.Pv] = e; e.Pv.Mesh.Visible = true; m.RebuildPathViz(e.Pv); m._cevUiSig = null;
        }
        void Off()
        {
            if (m._selPath == e.Pv) m.DeselectPath();
            m._pathVizes.Remove(e.Pv);
            if (e.Pv.Mesh.IsInsideTree()) e.Pv.Mesh.GetParent()?.RemoveChild(e.Pv.Mesh);   // kept alive for redo
            m._cevUiSig = null;
        }
        public void DoUndo() { if (add) Off(); else On(); }
        public void DoRedo() { if (add) On(); else Off(); }
    }

    string CevCreate(Inst crate)
    {
        if (!InstAlive(crate) || !IsHackCrate(InstPath(crate))) return "fail: select a hackable locked crate";
        if (CevOf(crate) != null) return "fail: this crate already has an event";
        if (_pathsRoot == null) return "fail: no map";
        var e = new CrateEv { Crate = crate };
        CevSyncCrate(e);
        var cg = crate.Node.GlobalPosition;
        var lz = CevFindLanding(cg);
        // the CH47 comes in from the nearer map edge: 600 m out from the landing point, away from the map centre
        var dir = new Vector3(lz.X, 0f, lz.Z); if (dir.LengthSquared() < 100f) dir = new Vector3(lz.X - cg.X, 0f, lz.Z - cg.Z); if (dir.LengthSquared() < 1f) dir = Vector3.Right; dir = dir.Normalized();
        float half = _heightSize * 0.5f - 60f, dist = 600f;
        var start = lz + dir * dist; start.X = Mathf.Clamp(start.X, -half, half); start.Z = Mathf.Clamp(start.Z, -half, half);
        if (new Vector2(start.X - lz.X, start.Z - lz.Z).Length() < 200f) { start = lz - dir * dist; start.X = Mathf.Clamp(start.X, -half, half); start.Z = Mathf.Clamp(start.Z, -half, half); }
        var nodes = new VD[4];
        for (int i = 0; i < 4; i++)
        {
            float t = i / 3f; var p = start.Lerp(lz, t);
            if (i == 3) p = lz + (start - lz).Normalized() * 40f;   // last node 40 m short of the pad: the CH47 slows and lands from there
            nodes[i] = new VD(p.X, Ch47Ground(p.X, p.Z) + e.Cfg.Height, -p.Z);
        }
        CevMakeViz(e, nodes, new VD(lz.X, HeightAt(lz.X, lz.Z), -lz.Z));
        _pedInterestNodes.Remove(e.Pv);
        Push(new CevExistOp(this, e, true));
        _cevUiSig = null;
        GD.Print($"[crateev] created the event of {InstPath(crate)} at {cg}: landing {lz} ({new Vector2(lz.X - cg.X, lz.Z - cg.Z).Length():0} m), path {CevLength(e.Pv):0} m");
        return "ok";
    }

    string CevRemove(CrateEv e)
    {
        if (e == null || !_pathVizes.Contains(e.Pv)) return "fail: no event";
        var op = new CevExistOp(this, e, false); op.DoRedo(); Push(op);
        return "ok";
    }

    // ---------------------------------------------------------------- settings (undo, spin ticks merged)
    sealed class CevCfgOp : IUndoable
    {
        readonly Main m; readonly CrateEv e; public CevCfg Before, After; readonly string label;
        public string Label => label;
        public CevCfgOp(Main m, CrateEv e, CevCfg b, CevCfg a, string label) { this.m = m; this.e = e; Before = b.Clone(); After = a.Clone(); this.label = label; }
        public void DoUndo() { e.Cfg = Before.Clone(); m._cevUiSig = null; }
        public void DoRedo() { e.Cfg = After.Clone(); m._cevUiSig = null; }
    }
    CevCfgOp _cevLastOp; ulong _cevLastMs; string _cevLastLabel;

    string CevCfgEdit(CrateEv e, string label, System.Action<CevCfg> change)
    {
        if (_cevUiSync || e == null) return "sync";
        var after = e.Cfg.Clone(); change(after);
        if (after.Same(e.Cfg)) return "same";
        ulong now = Time.GetTicksMsec();
        if (_cevLastOp != null && _cevLastLabel == label && now - _cevLastMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == _cevLastOp)
        { _cevLastOp.After = after.Clone(); _cevLastOp.DoRedo(); CoopMarkDirty(); }
        else { var op = new CevCfgOp(this, e, e.Cfg, after, label); op.DoRedo(); Push(op); _cevLastOp = op; }
        _cevLastMs = now; _cevLastLabel = label;
        return "ok";
    }

    // Snap to Terrain on a crate event path / "Set Height": selected nodes (all when ≤ 1 is selected) to the flight height.
    string CevSetHeight(PathViz pv)
    {
        var e = CevOfPath(pv); if (e == null) return PedFail("no crate event path");
        var t = _selPath == pv ? PedTargets() : new List<int>(); if (t.Count <= 1) t = Enumerable.Range(0, pv.Data.nodes.Length).ToList();
        var arr = CloneNodes(pv.Data.nodes);
        foreach (int i in t) arr[i].y = Ch47Ground(arr[i].x, -arr[i].z) + e.Cfg.Height;
        PushPathNodes(pv, "crate event path to flight height", arr, pv.Data.start, pv.Data.end, _selPath == pv ? _selNode : -1);
        PedMsg($"set {t.Count} node(s) of the crate event path to {e.Cfg.Height:0} m above the ground / sea");
        return "ok";
    }

    // Landing point to a spot (undoable, the InterestOp of the path tool)
    string CevSetLanding(CrateEv e, Vector3 g)
    {
        var before = PedInterest(e.Pv).Select(q => new VD(q.x, q.y, q.z)).ToList();
        var after = new List<VD> { new VD(g.X, HeightAt(g.X, g.Z), -g.Z) };
        var op = new InterestOp(this, e.Pv, before, after); op.DoRedo(); Push(op);
        return "ok";
    }

    // ---------------------------------------------------------------- clearance (CH47 hull + rotors, SimOilRigClearance.cs)
    string CevSig(CrateEv e)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var n in e.Pv.Data.nodes) sb.Append(n.x).Append(',').Append(n.y).Append(',').Append(n.z).Append(';');
        if (CevLand(e) is VD l) sb.Append('|').Append(l.x).Append(',').Append(l.y).Append(',').Append(l.z);
        if (InstAlive(e.Crate)) sb.Append('|').Append(e.Crate.Node.GlobalPosition);
        return sb.ToString();
    }

    string CevCheck(CrateEv e)
    {
        if (e == null) return "fail: no event";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = new CevRes { Sig = CevSig(e) };
        var w = Ch47ColWorld(null, new Vector3(1e6f, -1e6f, 1e6f));
        var n = e.Pv.Data.nodes; float reach = _simOilRigClearanceReach + Ch47Margin * 1.7321f + 1f;
        var lastAt = new Dictionary<string, Vector3>();
        var land = CevLand(e);
        var pts = n.Select(CevG).ToList();
        if (land != null) pts.Add(CevG(land) + Vector3.Up * 15f);
        for (int s = 0; s + 1 < pts.Count; s++)
        {
            var a = pts[s]; var b = pts[s + 1];
            var d = new Vector3(b.X - a.X, 0f, b.Z - a.Z); if (d.LengthSquared() < 1e-4f) continue;
            var basis = new Basis(Vector3.Up, -Mathf.Atan2(d.X, -d.Z));
            bool descent = s == pts.Count - 2 && land != null;
            int k = Mathf.Max(1, Mathf.CeilToInt(a.DistanceTo(b) / Ch47RtStep));
            for (int i = 0; i < k; i++)
            {
                var p = a.Lerp(b, i / (float)k);
                float g = Ch47Ground(p.X, p.Z);
                if (descent && new Vector2(p.X - b.X, p.Z - b.Z).Length() < 40f) continue;   // the landing itself is checked below
                if (p.Y < g + Ch47Hover && !descent) p.Y = g + Ch47Hover;
                res.Samples++;
                SimOilRigClearanceCands(w, new Aabb(p - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
                if (!SimOilRigClearanceAnyHit(w, new GTransform(basis, p), _simOilRigClearanceCand, Ch47Margin, out var what)) continue;
                if (lastAt.TryGetValue(what, out var la) && la.DistanceTo(p) < 40f) { lastAt[what] = p; continue; }
                lastAt[what] = p;
                res.Hits.Add((p, $"{(descent ? "descent" : $"leg {s}→{s + 1}")}: the CH47 hits {what} at {p.Y - g:0} m above the ground", false));
            }
        }
        if (land != null)
        {
            var lg = CevG(land); var cg = InstAlive(e.Crate) ? e.Crate.Node.GlobalPosition : lg + Vector3.Back;
            foreach (var hn in CevParkedHits(w, lg, cg)) res.Hits.Add((lg + Vector3.Up * 4f, $"landing: the parked CH47's {hn.Replace(": ", " hits ")}", true));
        }
        res.Summary = res.Hits.Count == 0 ? $"Clear: nothing in the way along {CevLength(e.Pv):0} m ({res.Samples} positions), landing spot open." : $"{res.Hits.Count(h => !h.land)} obstacle(s) on the path, {res.Hits.Count(h => h.land)} at the landing point.";
        e.Res = res;
        RebuildPathViz(e.Pv); _cevUiSig = null;
        GD.Print($"[crateev] clearance: {res.Summary} {sw.Elapsed.TotalMilliseconds:0} ms; {string.Join(" | ", res.Hits.Take(6).Select(h => h.text))}");
        return $"ok samples={res.Samples} hits={res.Hits.Count(h => !h.land)} land={res.Hits.Count(h => h.land)}";
    }

    // ---------------------------------------------------------------- map data
    XElement CevEl(CrateEv e, int index, bool coop)
    {
        var c = e.Cfg;
        var el = new XElement("crateEvent");
        if (index >= 0) el.Add(new XAttribute("index", index));
        // co-op: the crate by its co-op id only; its position / rotation are worked out from each editor's own transform and can
        // differ in the last digit, which would make both editors resend the item to each other forever
        if (coop) el.Add(new XAttribute("net", e.CrateNet ?? ""));
        else el.Add(new XAttribute("id", e.CrateId), new XAttribute("x", F(e.CratePos.x)), new XAttribute("y", F(e.CratePos.y)), new XAttribute("z", F(e.CratePos.z)),
            new XAttribute("rx", F(e.CrateRot.x)), new XAttribute("ry", F(e.CrateRot.y)), new XAttribute("rz", F(e.CrateRot.z)));
        el.Add(new XAttribute("enabled", c.Enabled ? 1 : 0), new XAttribute("respawn", F(c.Respawn)), new XAttribute("npcs", c.Npcs), new XAttribute("hack", F(c.Hack)), new XAttribute("height", F(c.Height)));
        foreach (var n in e.Pv.Data.nodes) el.Add(new XElement("node", new XAttribute("x", F(n.x)), new XAttribute("y", F(n.y)), new XAttribute("z", F(n.z))));
        if (CevLand(e) is VD l) el.Add(new XElement("land", new XAttribute("x", F(l.x)), new XAttribute("y", F(l.y)), new XAttribute("z", F(l.z))));
        return el;
    }

    static CevCfg CevCfgFrom(XElement e) => new()
    {
        Enabled = PF(e.Attribute("enabled"), 1f) != 0f, Respawn = PF(e.Attribute("respawn"), 30f), Npcs = (int)PF(e.Attribute("npcs"), 6f), Hack = PF(e.Attribute("hack"), 0f), Height = PF(e.Attribute("height"), 60f),
    };

    Inst CevFindCrate(XElement e, Dictionary<int, Inst> byIndex)
    {
        uint id = CevU(e.Attribute("id"));
        int index = (int)PF(e.Attribute("index"), -1);
        if (byIndex != null && index >= 0 && byIndex.TryGetValue(index, out var bi) && (id == 0 || bi.Id == id) && IsHackCrate(InstPath(bi))) return bi;
        string net = (string)e.Attribute("net");
        if (!string.IsNullOrEmpty(net)) { var bn = instances.FirstOrDefault(i => i.NetId == net && InstAlive(i)); if (bn != null && IsHackCrate(InstPath(bn))) return bn; }
        if (e.Attribute("x") == null) return null;
        var g = new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), -PF(e.Attribute("z")));
        Inst best = null; float bd = 1.5f;
        foreach (var i in instances)
        {
            if (!InstAlive(i) || !IsHackCrate(InstPath(i)) || CevOf(i) != null) continue;
            float d = i.Node.GlobalPosition.DistanceTo(g);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    static uint CevU(XAttribute a) => a != null && uint.TryParse(a.Value, out var u) ? u : 0u;
    static VD[] CevNodesFrom(XElement e) => e.Elements("node").Select(q => new VD(PF(q.Attribute("x")), PF(q.Attribute("y")), PF(q.Attribute("z")))).ToArray();
    static VD CevLandFrom(XElement e) { var l = e.Element("land"); return l == null ? null : new VD(PF(l.Attribute("x")), PF(l.Attribute("y")), PF(l.Attribute("z"))); }

    // Hook (WriteMapExtBlob)
    int CevWriteXml(XElement root, System.Func<RustBuild.MapIO.PrefabData, int> indexOf)
    {
        int n = 0;
        foreach (var e in CevLive.ToList())
        {
            if (!InstAlive(e.Crate) || e.Pv.Data.nodes == null || e.Pv.Data.nodes.Length < 1) continue;
            CevSyncCrate(e);
            root.Add(CevEl(e, indexOf(ExtSavedPd(e.Crate)), false)); n++;
        }
        if (n > 0) GD.Print($"[crateev] wrote {n} crate event(s)");
        return n;
    }

    // Hook (LoadMapExt, byIndex = map index → placed instance)
    void CevLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        if (root == null || _pathsRoot == null) return;
        int ok = 0, lost = 0;
        foreach (var x in root.Elements("crateEvent"))
        {
            var nodes = CevNodesFrom(x); var land = CevLandFrom(x);
            var crate = CevFindCrate(x, byIndex);
            if (crate == null || nodes.Length < 1 || land == null) { lost++; continue; }
            var e = new CrateEv { Crate = crate, Cfg = CevCfgFrom(x) };
            CevSyncCrate(e);
            CevMakeViz(e, nodes, land);
            ok++;
        }
        if (ok + lost > 0) GD.Print($"[crateev] loaded {ok} crate event(s){(lost > 0 ? $", {lost} without their crate (dropped)" : "")}");
    }

    // ---------------------------------------------------------------- co-op (item kind "crate", one item per event)
    List<(object o, byte[] d)> CoopCrateItems()
    {
        var l = new List<(object, byte[])>();
        foreach (var e in CevLive) { if (InstAlive(e.Crate)) e.CrateNet = NetIdOf(e.Crate); l.Add((e, Utf8(CevEl(e, -1, true).ToString(SaveOptions.DisableFormatting)))); }
        return l;
    }

    void CoopRebuildCrate(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed) if (m.O is CrateEv re) CoopDetachPath(re.Pv);
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            var x = XElement.Parse(Utf8s(m.D));
            var nodes = CevNodesFrom(x); var land = CevLandFrom(x);
            if (nodes.Length < 1 || land == null) continue;
            if (m.O is CrateEv e)
            {
                e.Cfg = CevCfgFrom(x);
                e.Pv.Data.nodes = nodes; e.Pv.InterestNodesRaw = new XElement("interestNodes", VdEl(land)); _pedInterestNodes.Remove(e.Pv);
                if (!InstAlive(e.Crate)) e.Crate = CevFindCrate(x, null) ?? e.Crate;
                e.CrateNet = (string)x.Attribute("net");
                _cev[e.Pv] = e;
                CoopRefreshPathViz(e.Pv);
                if (_selPath == e.Pv) PedRefreshInterest(true);
            }
            else
            {
                e = new CrateEv { Crate = CevFindCrate(x, null), Cfg = CevCfgFrom(x), CrateNet = (string)x.Attribute("net"), CrateId = CevU(x.Attribute("id")) };
                if (InstAlive(e.Crate)) CevSyncCrate(e);
                CevMakeViz(e, nodes, land);
                m.O = e; _coopItemIds.AddOrUpdate(e, m.Id);
            }
        }
        _cevUiSig = null;
    }

    // ---------------------------------------------------------------- inspector ▸ Crate event
    VBoxContainer _cevBox, _cevOn; Button _cevAdd; Label _cevInfo, _cevCheckLbl; CheckBox _cevEnabled; bool _cevUiSync; Inst _cevUiFor; string _cevUiSig;
    SpinBox _cevRespawn, _cevNpcs, _cevHack, _cevHeight;

    // Hook (BuildInspector)
    void BuildCrateEventRow(VBoxContainer vb)
    {
        _cevBox = new VBoxContainer { Name = "CrateEventBox", Visible = false };
        _cevBox.AddThemeConstantOverride("separation", 4);
        _cevBox.AddChild(new HSeparator());
        var head = PPLabel("Crate event (CH47 reinforcements)", 13f, new Color(0.85f, 0.7f, 1f));
        head.TooltipText = "Like the oil rig: when a player starts hacking this crate, the RustBuildHelper server plugin sends a CH47 along the flight path; it lands at the landing point and heavy scientists run to the crate and guard it. The crate comes back (locked) after the respawn time.";
        head.MouseFilter = Control.MouseFilterEnum.Pass; head.CustomMinimumSize = new Vector2(InspW - 30, 0);
        _cevBox.AddChild(head);
        _cevAdd = new Button { Text = "Add Crate Event", FocusMode = Control.FocusModeEnum.None, TooltipText = "Give this crate a CH47 event: a flight path from the map edge and a landing point on flat open ground near the crate (move both afterwards). Ctrl+Z undoes." };
        _cevAdd.Pressed += () => { var r = CevCreate(_selected); if (r != "ok") Notify(r.Replace("fail: ", "")); };
        _cevBox.AddChild(_cevAdd);
        _cevOn = new VBoxContainer(); _cevOn.AddThemeConstantOverride("separation", 4);
        _cevBox.AddChild(_cevOn);
        _cevEnabled = new CheckBox { Text = "Event enabled", FocusMode = Control.FocusModeEnum.None, TooltipText = "Off: the crate stays a normal crate (no CH47, no respawn); the path and settings are kept." };
        _cevEnabled.Toggled += on => CevCfgEdit(CevOf(_selected), "crate event enabled", c => c.Enabled = on);
        _cevOn.AddChild(_cevEnabled);
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 6);
        _cevOn.AddChild(g);
        SpinBox Spin(string label, double min, double max, double step, string tip, System.Action<CevCfg, float> set)
        {
            var l = PPSmall(label); l.TooltipText = tip; l.MouseFilter = Control.MouseFilterEnum.Pass; g.AddChild(l);
            var sb = new SpinBox { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            var le = sb.GetLineEdit(); le.TextSubmitted += _ => le.ReleaseFocus();
            sb.ValueChanged += val => CevCfgEdit(CevOf(_selected), "crate event " + label.ToLowerInvariant(), c => set(c, (float)val));
            g.AddChild(sb); return sb;
        }
        _cevRespawn = Spin("Respawn (min)", 1, 1440, 1, "Minutes after the crate was looted (emptied) or destroyed before a new locked crate appears at the same spot (default 30).", (c, x) => c.Respawn = x);
        _cevNpcs = Spin("Heavy scientists", 1, CevMaxNpcs, 1, "How many heavy scientists the CH47 brings (1–11, default 6; the oil rigs bring 6–11). They get out at the landing point, run to the crate and guard it.", (c, x) => c.Npcs = (int)x);
        _cevHack = Spin("Hack time (min)", 0, 60, 0.5, "Minutes the crate takes to unlock (0 = the server's setting, normally 15 min).", (c, x) => c.Hack = x);
        _cevHeight = Spin("Flight height (m)", 30, 400, 5, "Height above the ground (or the sea) for new path nodes and Set Height (default 60 m). The CH47 never flies lower than 30 m above the ground on the way.", (c, x) => c.Height = x);
        var r1 = new HBoxContainer(); r1.AddThemeConstantOverride("separation", 4); _cevOn.AddChild(r1);
        Button B(HBoxContainer row, string t, string tip, System.Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; b.AddThemeFontSizeOverride("font_size", 13); b.Pressed += a; row.AddChild(b); return b; }
        B(r1, "Edit Flight Path", "Select the flight path in the path tool: drag nodes, Ctrl+click to add, drag the landing point (the sphere at the pad). Click the crate again for these settings.", () =>
        {
            var e = CevOf(_selected); if (e == null) return;
            if (_pathPanel == null) BuildPathPanel();
            if (_pathPanel?.Visible != true) TogglePathPanel();
            SelectPath(e.Pv); PedRefreshInterest(true);
            FocusEntity(CevG(e.Pv.Data.nodes[e.Pv.Data.nodes.Length / 2]), Mathf.Clamp(CevLength(e.Pv) * 0.6f, 120f, 600f));
            PedMsg("crate event flight path: drag nodes / the landing point, Ctrl+click adds nodes, Snap to Terrain = flight height. Click the crate for its settings.");
        });
        B(r1, "Set Height", "Put every node of the flight path at the flight height above the ground / sea", () => { if (CevOf(_selected) is CrateEv e) CevSetHeight(e.Pv); });
        var r2 = new HBoxContainer(); r2.AddThemeConstantOverride("separation", 4); _cevOn.AddChild(r2);
        B(r2, "Find Landing Spot", "Move the landing point to the flattest open spot 35–120 m from the crate (no prefabs within 14 m, not in water)", () =>
        {
            if (CevOf(_selected) is not CrateEv e) return;
            CevSetLanding(e, CevFindLanding(e.Crate.Node.GlobalPosition));
        });
        B(r2, "Landing at View", "Move the landing point to the ground at the screen centre", () =>
        {
            if (CevOf(_selected) is not CrateEv e || _cam == null) return;
            var vs = GetViewport().GetVisibleRect().Size;
            if (RayTerrain(_cam.ProjectRayOrigin(vs * 0.5f), _cam.ProjectRayNormal(vs * 0.5f), out var hit)) CevSetLanding(e, hit); else Notify("Look at the ground to place the landing point");
        });
        var r3 = new HBoxContainer(); r3.AddThemeConstantOverride("separation", 4); _cevOn.AddChild(r3);
        B(r3, "Check Clearance", "Fly the CH47's real hull and rotors along the path and park it on the landing point; lists every placed prefab in the way", () => { if (CevOf(_selected) is CrateEv e) CevCheck(e); });
        B(r3, "Remove Event", "Remove this crate's event (Ctrl+Z brings it back)", () => CevRemove(CevOf(_selected)));
        _cevInfo = PPLabel("", 12f); _cevInfo.CustomMinimumSize = new Vector2(InspW - 30, 0);
        _cevOn.AddChild(_cevInfo);
        _cevCheckLbl = PPLabel("", 11f); _cevCheckLbl.CustomMinimumSize = new Vector2(InspW - 30, 0);
        _cevOn.AddChild(_cevCheckLbl);
        var tips = PPLabel("Good spots: flat open ground 30–100 m from the crate, no trees, rocks or roofs within 15 m, not in water. Bring the path in from the map edge over low ground; the CH47 slows down and lands from the last node.", 11f, new Color(0.7f, 0.75f, 0.82f));
        tips.CustomMinimumSize = new Vector2(InspW - 30, 0);
        _cevOn.AddChild(tips);
        vb.AddChild(_cevBox);
    }

    void CevUiTick()
    {
        if (_cevBox == null || !IsInstanceValid(_cevBox)) return;
        var ins = InstAlive(_selected) && _selection.Count <= 1 && IsHackCrate(InstPath(_selected)) ? _selected : null;
        _cevBox.Visible = ins != null;
        if (ins == null) { _cevUiFor = null; return; }
        var e = CevOf(ins);
        string sig = e == null ? $"{ins.GetHashCode()}|none" : $"{ins.GetHashCode()}|{e.GetHashCode()}|{e.Cfg.Enabled}|{e.Cfg.Respawn}|{e.Cfg.Npcs}|{e.Cfg.Hack}|{e.Cfg.Height}|{e.Sig}|{e.Res?.GetHashCode()}";
        if (sig == _cevUiSig && ins == _cevUiFor) return;
        _cevUiSig = sig; _cevUiFor = ins;
        _cevAdd.Visible = e == null; _cevOn.Visible = e != null;
        if (e == null) return;
        _cevUiSync = true;
        _cevEnabled.ButtonPressed = e.Cfg.Enabled; _cevRespawn.Value = e.Cfg.Respawn; _cevNpcs.Value = e.Cfg.Npcs; _cevHack.Value = e.Cfg.Hack; _cevHeight.Value = e.Cfg.Height;
        _cevUiSync = false;
        var w = CevWarnings(e); var land = CevLand(e);
        float d = land != null ? new Vector2(CevG(land).X - ins.Node.GlobalPosition.X, CevG(land).Z - ins.Node.GlobalPosition.Z).Length() : 0f;
        _cevInfo.Text = $"Flight path {e.Pv.Data.nodes.Length} nodes, {CevLength(e.Pv):0} m (~{CevLength(e.Pv) / 30f:0} s); landing {d:0} m from the crate" + (!e.Cfg.Enabled ? "\nEvent switched off." : "") + (w.Count > 0 ? "\n⚠ " + string.Join("\n⚠ ", w) : " — OK");
        _cevInfo.Modulate = w.Count > 0 ? new Color(1f, 0.6f, 0.45f) : new Color(0.85f, 1f, 0.85f);
        if (e.Res == null) { _cevCheckLbl.Text = "Clearance not checked yet."; _cevCheckLbl.Modulate = new Color(0.8f, 0.8f, 0.8f); }
        else
        {
            bool stale = e.Res.Sig != CevSig(e);
            _cevCheckLbl.Text = (stale ? "(changed since the check — check again) " : "") + e.Res.Summary + string.Concat(e.Res.Hits.Take(4).Select(h => "\n• " + h.text)) + (e.Res.Hits.Count > 4 ? $"\n… {e.Res.Hits.Count - 4} more" : "");
            _cevCheckLbl.Modulate = stale ? new Color(0.8f, 0.8f, 0.8f) : e.Res.Hits.Count == 0 ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.55f, 0.45f);
        }
    }

    // ---------------------------------------------------------------- per tick (PathEdTick)
    double _cevNextScan; int _cevLastInt = -2; PathViz _cevLastSel;
    void CevTick()
    {
        if (_cev.Count > 0 && Time.GetTicksMsec() / 1000.0 >= _cevNextScan)
        {
            _cevNextScan = Time.GetTicksMsec() / 1000.0 + 0.2;
            foreach (var e in CevLive.ToList())
            {
                if (!InstAlive(e.Crate) && e.CrateNet != null)   // co-op: the crate may arrive after its event
                {
                    var c = instances.FirstOrDefault(i => i.NetId == e.CrateNet && InstAlive(i));
                    if (c != null && IsHackCrate(InstPath(c))) e.Crate = c;
                }
                bool alive = InstAlive(e.Crate);
                string sig = $"{alive}|{(alive ? e.Crate.Node.GlobalTransform.ToString() : "")}|{CevSig(e)}|{CevSelected(e)}|{e.Res?.GetHashCode()}|{e.Cfg.Enabled}";
                if (e.Pv.Mesh != null && IsInstanceValid(e.Pv.Mesh)) e.Pv.Mesh.Visible = alive;
                if (sig == e.Sig) continue;
                e.Sig = sig;
                if (alive) { CevSyncCrate(e); CevName(e); }
                RebuildPathViz(e.Pv);
            }
        }
        if (_selPath != null && _selPath.BlobKind == 4 && (_pedInterest != _cevLastInt || _selPath != _cevLastSel)) { _cevLastInt = _pedInterest; _cevLastSel = _selPath; PedRefreshInterest(true); }
        CevUiTick();
    }
}
