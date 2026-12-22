extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// bridge50: the props round road / rail bridges after the user's picture (bridgebug2: power poles, a STOP sign spawner and
// an electrical box standing on the lowered ground under a road deck, rock formations hanging over the river banks).
//   • Causes: bridge46 moved signs / poles 1.5 m outside the deck edge, but under most of the deck that is the lowered
//     valley floor (the road's fill and the channel are taken away up to ~14 m beside the deck), so they went down with
//     the ground and stood under / beside the deck; electrical boxes (decor/roadside) were not moved at all and followed
//     the lowered ground; poles are never settled by TerrainSettle41 (power lines are left out of it), so a pole beside
//     the deck floated or sank; rocks were measured by their box (a corner in the bank kept a hanging formation), and
//     later steps (Rerun of the rock / decor steps) could put new rocks there again.
//   • Final clean-up after every step that changes the bridge area (end of the Bridges step and again after all the
//     editor's generators, New Procedural Map / Fast / Rerun): the bridges are found from their deck pieces on the map.
//     Road sign spawners and power poles under a deck, or down on the lowered ground beside it (within 16 m of its edge, 2.5 m or more under the road), move to just
//     outside the deck edge (1.2 m) at the nearer end where the ground reaches the road (within 2 m of the deck top / the
//     ramp's road), never in the water, 3 m from other poles; nothing found: just past the deck end (abutment top). Their
//     place in the map's prefab order is kept, so the wires join the same poles. Poles / signs left off the ground round a
//     bridge are put on it.
//   • Electrical boxes and bus stops under a deck (or down on the lowered ground beside it) are removed.
//   • Rocks / cliffs round a bridge measured by their mesh (lowest vertex per 0.75 m column against the ground): floating
//     or hanging (> 30 % of the underside 0.4 m over the ground, more than before the bridge when it stood there before) →
//     lowered onto the ground when that takes ≤ 2 m, otherwise removed; rocks reaching into a deck piece are removed.
//   • Rerun Generation Steps: every bridge on the map is a keep-out area for the steps (deck + 6 m past its ends, 10 m
//     margin), so new rocks, cliffs and decor stay out of it.
public partial class Main
{
    public bool BridgePropsOn = true;
    const float BridgePropsLow = 16f;   // the lowered ground beside a deck (the road's fill and the channel go ~14 m out, more where the road bent off the deck)
    public string BridgePropsLast = "";
    readonly List<TsSnap> _bridgePropsSnaps = new(); short[] _bridgePropsHRef; HashSet<Inst> _bridgePropsRocks0 = new();

    sealed class BridgeFoundPiece { public Transform3D Xf, Inv; public GAABB Box; public float Sx, Sz; }
    sealed class BridgeFound
    {
        public readonly List<BridgeFoundPiece> P = new(); public Vector2 O, Dir, Right; public float A0, A1, Hw, TopA, TopB; public bool Rail;   // Godot x / z
        public float Top(float al) => A1 - A0 < 0.1f ? TopA : Mathf.Lerp(TopA, TopB, Mathf.Clamp((al - A0) / (A1 - A0), 0f, 1f));
        public Vector2 At(float al, float sc) => O + Dir * al + Right * sc;
    }

    // ---------------------------------------------------------------- hooks (Bridges.cs)
    void BridgePropsBegin()
    {
        _bridgePropsSnaps.Clear(); _bridgePropsHRef = _heightRaw; _roadBigMapsMoved.Clear();
        _bridgePropsRocks0 = instances.Where(i => InstAlive(i) && DcIsRock((InstPath(i) ?? "").ToLowerInvariant())).ToHashSet();
    }
    void BridgePropsSnap(TsSnap s) { if (s != null && ReferenceEquals(_heightRaw, _bridgePropsHRef)) _bridgePropsSnaps.Add(s); }

    // Hook (GeneratorStepsRunGenerators, after every step): its own undo step (folded into the run's)
    string BridgePropsStep()
    {
        if (!BridgePropsOn || _world == null || _heightRaw == null) return "";
        var ops = new List<IUndoable>();
        string r = BridgePropsFinal(ops);
        if (ops.Count > 0) Push(new CompositeOp("bridge clean-up", ops));
        return r;
    }

    // ---------------------------------------------------------------- bridges from their deck pieces
    static bool BridgePropsIsDeck(string p) => p != null && (string.Equals(p, BrDeckGirder, System.StringComparison.OrdinalIgnoreCase) || BrDeckViaduct.Any(v => string.Equals(p, v, System.StringComparison.OrdinalIgnoreCase)));

    List<BridgeFound> BridgePropsFind()
    {
        var pcs = new List<(BridgeFoundPiece p, GAABB w)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string path = InstPath(ins);
            if (!BridgePropsIsDeck(path) || GeneratorRampsRocksPrefabBox(path) is not { } lb) continue;
            var xf = ins.Node.GlobalTransform;
            pcs.Add((new BridgeFoundPiece { Xf = xf, Inv = xf.AffineInverse(), Box = lb, Sx = Mathf.Max(0.01f, xf.Basis.X.Length()), Sz = Mathf.Max(0.01f, xf.Basis.Z.Length()) }, xf * lb));
        }
        int n = pcs.Count; var root = Enumerable.Range(0, n).ToArray();
        int F(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
        for (int i = 0; i < n; i++) for (int j = i + 1; j < n; j++) if (pcs[i].w.Grow(0.6f).Intersects(pcs[j].w)) root[F(i)] = F(j);
        var res = new List<BridgeFound>();
        foreach (var g in Enumerable.Range(0, n).GroupBy(F))
        {
            var b = new BridgeFound(); var dir = Vector2.Zero; var o = Vector2.Zero;
            foreach (int i in g)
            {
                var p = pcs[i].p; b.P.Add(p);
                var z = new Vector2(p.Xf.Basis.Z.X, p.Xf.Basis.Z.Z); if (z.LengthSquared() < 1e-8f) continue;
                z = z.Normalized(); if (dir != Vector2.Zero && z.Dot(dir) < 0) z = -z; dir += z;
                var c = pcs[i].w.GetCenter(); o += new Vector2(c.X, c.Z);
            }
            if (dir == Vector2.Zero) continue;
            b.Dir = dir.Normalized(); b.Right = new Vector2(-b.Dir.Y, b.Dir.X); b.O = o / b.P.Count;
            float a0 = float.MaxValue, a1 = float.MinValue, hw = 0f; var tops = new List<(float al, float y)>();
            foreach (var p in b.P)
                foreach (float lx in new[] { p.Box.Position.X, p.Box.End.X })
                    foreach (float lz in new[] { p.Box.Position.Z, p.Box.End.Z })
                    {
                        var w = p.Xf * new Vector3(lx, p.Box.End.Y, lz); var d = new Vector2(w.X, w.Z) - b.O;
                        float al = d.Dot(b.Dir); a0 = Mathf.Min(a0, al); a1 = Mathf.Max(a1, al); hw = Mathf.Max(hw, Mathf.Abs(d.Dot(b.Right))); tops.Add((al, w.Y));
                    }
            b.A0 = a0; b.A1 = a1; b.Hw = hw; b.Rail = hw * 2f < 8.5f;
            b.TopA = tops.Where(t => t.al < a0 + 1.5f).Average(t => t.y); b.TopB = tops.Where(t => t.al > a1 - 1.5f).Average(t => t.y);
            res.Add(b);
        }
        return res;
    }

    // a Godot point inside a deck piece's footprint (grown by grow m) and under its top; top = the deck top there
    static bool BridgePropsUnder(BridgeFound b, Vector3 gp, float grow, out float top)
    {
        top = float.MinValue;
        foreach (var p in b.P)
        {
            var l = p.Inv * gp; float gx = grow / p.Sx, gz = grow / p.Sz;
            if (l.X < p.Box.Position.X - gx || l.X > p.Box.End.X + gx || l.Z < p.Box.Position.Z - gz || l.Z > p.Box.End.Z + gz) continue;
            float t = (p.Xf * new Vector3(l.X, p.Box.End.Y, l.Z)).Y;
            if (gp.Y < t + 0.3f) { top = t; return true; }
        }
        return false;
    }

    // the height the road has here: the deck top along the deck, the road on the ramp beyond its ends
    float BridgePropsRef(BridgeFound b, float al) { if (al >= b.A0 && al <= b.A1) return b.Top(al); var c = b.At(al, 0f); return HeightAt(c.X, c.Y); }

    // the bridges' own pieces (deck, piers, railings)
    static bool BridgePropsOwn(string p) => BridgePropsIsDeck(p) || string.Equals(p, BrPier, System.StringComparison.OrdinalIgnoreCase) || string.Equals(p, BrRail, System.StringComparison.OrdinalIgnoreCase);

    static bool BridgePropsIsJunk(string p)
    {
        if (p == null) return false;
        string l = p.ToLowerInvariant();
        return l.Contains("electrical_box") || l.Contains("/busstop/") || l.Contains("junkpile");
    }

    // ---------------------------------------------------------------- the clean-up
    string BridgePropsFinal(List<IUndoable> ops)
    {
        BridgePropsLast = "";
        if (!BridgePropsOn || _heightRaw == null || instances == null) return "";
        var brs = BridgePropsFind();
        if (brs.Count == 0) return "";
        int moved = 0, toEnd = 0, grounded = 0, junk = 0, rkDel = 0, rkLow = 0, decor = 0; var notes = new List<string>();
        bool Near(BridgeFound b, Vector2 g, float lat, float along, out float al, out float sc)
        {
            var d = g - b.O; al = d.Dot(b.Dir); sc = d.Dot(b.Right);
            return al >= b.A0 - along && al <= b.A1 + along && Mathf.Abs(sc) <= b.Hw + lat;
        }
        void MoveTo(Inst ins, Vector3 to) { var before = ins.Node.GlobalTransform; var after = before; after.Origin = to; var op = new TransformOp(this, ins, before, after); op.DoRedo(); ops.Add(op); _roadBigMapsMoved.Add(ins); }
        void Delete(Inst ins) { var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); }
        // 1. road sign spawners / power poles
        var edge = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.GroupId == 0 && BridgeGroundIsEdgeProp(InstPath(i))).ToList();
        var spot = edge.ToDictionary(i => i, i => new Vector2(i.Node.GlobalPosition.X, i.Node.GlobalPosition.Z));
        foreach (var b in brs)
            foreach (var e in edge)
            {
                if (!InstAlive(e)) continue;
                var gp = e.Node.GlobalPosition; var g2 = new Vector2(gp.X, gp.Z);
                if (!Near(b, g2, 16f, 12f, out float al, out float sc)) continue;
                if (!DcWorldAabb(e, out var box) || Mathf.Max(box.Size.X, box.Size.Z) > 9f) continue;   // transmission towers stay
                float g = HeightAt(gp.X, gp.Z);
                bool under = BridgePropsUnder(b, gp, 0.5f, out _);
                bool low = !under && al >= b.A0 - 1f && al <= b.A1 + 1f && Mathf.Abs(sc) <= b.Hw + BridgePropsLow && BridgePropsRef(b, al) - g > 2.5f;
                if (!under && !low) continue;
                int sg = sc >= 0f ? 1 : -1; float L = b.Hw + 1.2f;
                int st0 = al < (b.A0 + b.A1) * 0.5f ? -1 : 1;
                Vector2? to = null;
                foreach (int st in new[] { st0, -st0 })
                {
                    float end = st < 0 ? b.A0 - 45f : b.A1 + 45f;
                    for (float a = Mathf.Clamp(al, b.A0 - 1f, b.A1 + 1f); st < 0 ? a >= end : a <= end; a += st)
                    {
                        var q = b.At(a, sg * L); float h = HeightAt(q.X, q.Y);
                        if (h < BridgePropsRef(b, a) - 2f || BridgePropsUnder(b, new Vector3(q.X, h, q.Y), 0.8f, out _)) continue;
                        WaterSurfaceAt(q.X, q.Y, out bool wet); if (wet) continue;
                        if (spot.Any(kv => kv.Key != e && InstAlive(kv.Key) && kv.Value.DistanceTo(q) < 3f)) continue;
                        to = q; break;
                    }
                    if (to != null) break;
                }
                if (to == null) { to = b.At(st0 < 0 ? b.A0 - 3f : b.A1 + 3f, sg * L); toEnd++; }   // the abutment top
                var t2 = to.Value;
                MoveTo(e, new Vector3(t2.X, HeightAt(t2.X, t2.Y), t2.Y)); spot[e] = t2; moved++;
                if (notes.Count < 6) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(e))} {(under ? "under the deck" : "beside it down on the low ground")} → {t2.DistanceTo(g2):0} m");
            }
        // signs / poles left off the ground round a bridge or on ground this run's bridges changed (ramps bury them: TerrainSettle41 leaves poles alone)
        foreach (var e in edge)
        {
            if (!InstAlive(e)) continue;
            var gp = e.Node.GlobalPosition; float g = HeightAt(gp.X, gp.Z);
            if (Mathf.Abs(gp.Y - g) <= 0.3f || DgAlphaBilinear(gp.X, -gp.Z) < 0.5f || !DcWorldAabb(e, out var box) || Mathf.Max(box.Size.X, box.Size.Z) > 9f) continue;
            var sn = ReferenceEquals(_heightRaw, _bridgePropsHRef) ? _bridgePropsSnaps.FirstOrDefault(q => BridgePropsInSnap(q, gp)) : null;
            bool changed = sn != null && Mathf.Abs(RoadTunnelEntrancesOld(sn, gp.X, gp.Z) - g) > 0.3f;
            if (!changed && !brs.Any(b => Near(b, new Vector2(gp.X, gp.Z), 20f, 50f, out _, out _) && !BridgePropsUnder(b, gp, 0f, out _))) continue;
            MoveTo(e, new Vector3(gp.X, g, gp.Z)); grounded++;
        }
        // 2. electrical boxes / bus stops under the deck or down on the low ground beside it; 3. rocks; 4. small decor off the ground
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || ins.GroupId != 0) continue;
            string p = InstPath(ins); if (p == null) continue;
            string l = p.ToLowerInvariant();
            bool isJunk = BridgePropsIsJunk(p), isRock = !isJunk && TsTouchable(p) && DcIsRock(l), isDecor = !isJunk && !isRock && TsTouchable(p) && !BridgeGroundIsEdgeProp(p) && !BridgePropsOwn(p);
            if (!isJunk && !isRock && !isDecor) continue;
            var gp = ins.Node.GlobalPosition;
            foreach (var b in brs)
            {
                if (!Near(b, new Vector2(gp.X, gp.Z), isRock ? 70f : 20f, isRock ? 70f : 20f, out float al, out float sc)) continue;   // coarse
                if (!DcWorldAabb(ins, out var box)) break;
                var c = box.GetCenter(); float rad = new Vector2(box.Size.X, box.Size.Z).Length() * 0.5f;
                if (isJunk)
                {
                    float g = HeightAt(gp.X, gp.Z);
                    bool under = BridgePropsUnder(b, gp, 1f, out _), low = al >= b.A0 - 1f && al <= b.A1 + 1f && Mathf.Abs(sc) <= b.Hw + BridgePropsLow && BridgePropsRef(b, al) - g > 2.5f;
                    if (!under && !low) continue;
                    Delete(ins); junk++;
                    if (notes.Count < 10) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} removed");
                    break;
                }
                if (isDecor)
                {
                    if (rad > 8f || !Near(b, new Vector2(gp.X, gp.Z), 16f, 16f, out _, out _)) continue;
                    // only where this run's bridges changed the ground under it (TerrainSettle41 missed it), never in the water
                    float g = HeightAt(gp.X, gp.Z);
                    if ((gp.Y <= g + 0.6f && gp.Y >= g - 2.5f) || BridgePropsUnder(b, new Vector3(gp.X, g, gp.Z), 0.5f, out _)) break;
                    var sn = ReferenceEquals(_heightRaw, _bridgePropsHRef) ? _bridgePropsSnaps.FirstOrDefault(q => BridgePropsInSnap(q, gp)) : null;
                    if (sn == null || Mathf.Abs(RoadTunnelEntrancesOld(sn, gp.X, gp.Z) - g) < 0.15f || l.Contains("sound") || DgAlphaBilinear(gp.X, -gp.Z) < 0.5f) break;
                    WaterSurfaceAt(gp.X, gp.Z, out bool wet); if (wet) break;
                    MoveTo(ins, new Vector3(gp.X, g, gp.Z)); decor++;
                    if (notes.Count < 16) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} {gp.Y - g:+0.0;-0.0} m → on the ground");
                    break;
                }
                if (!Near(b, new Vector2(c.X, c.Z), 22f + rad, 20f + rad, out _, out _)) continue;
                var r = BridgePropsRock(b, ins, out string why);
                if (r == 0) continue;
                if (r == 2) rkDel++; else rkLow++;
                if (notes.Count < 14) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} {why}");
                break;
            }
        }
        // a rock: 0 left, 1 lowered onto the ground, 2 removed
        int BridgePropsRock(BridgeFound b, Inst ins, out string why)
        {
            why = null;
            var m = BridgePropsMeasure(b, ins);
            if (m == null) return 0;
            if (m.InDeck) { why = "reached into the deck"; Delete(ins); return 2; }
            if (!m.Bad) return 0;
            string how = m.Floats ? $"floating {m.Min:0.0} m" : $"hanging {m.Frac * 100:0} %";
            if (m.Q75 <= 2f && m.VisAfter >= 0.3f * m.Height)
            {
                MoveTo(ins, ins.Node.GlobalTransform.Origin - new Vector3(0, m.Q75 + 0.1f, 0));
                why = $"lowered {m.Q75 + 0.1f:0.0} m onto the ground ({how})";
                return 1;
            }
            Delete(ins); why = $"removed ({how})";
            return 2;
        }
        BridgePropsLast = $"{brs.Count} bridges: {moved} signs / poles moved beside the decks ({toEnd} to a deck end), {grounded} put on the ground, {junk} electrical boxes / bus stops removed, rocks {rkLow} lowered / {rkDel} removed, {decor} decor on the ground" + (notes.Count > 0 ? ": " + string.Join(", ", notes) : "");
        if (moved + grounded + junk + rkDel + rkLow + decor > 0) GD.Print("[bridgeprops] " + BridgePropsLast);
        return moved + grounded + junk + rkDel + rkLow + decor > 0 ? $"bridge clean-up: {moved} signs / poles beside the decks, {junk} boxes removed, {rkLow + rkDel} rocks fixed" : "";
    }

    // a rock / cliff over a bridge's ground, measured by its mesh: the lowest vertex per 0.75 m column (only the columns
    // within the bridge area: deck + 22 m beside it, 20 m past its ends) against the ground; floating = the lowest column
    // 0.3 m over the ground, hanging = over 30 % of the columns 0.4 m over it; a rock that stood there before the bridge
    // (heights of this run's Bridges step) only counts when that got worse (TerrainSettle41 / tunnel46 rule)
    sealed class BridgeRock { public bool InDeck, Floats, Hangs, Before; public float Min, Frac, Q75, Height, VisAfter; public bool Bad => (Floats || Hangs) && !Before; }
    BridgeRock BridgePropsMeasure(BridgeFound b, Inst ins)
    {
        var xf = ins.Node.GlobalTransform; var vs = RoadTunnelEntrancesTVerts(ins);
        if (vs == null || vs.Length < 8) return null;
        var col = new Dictionary<(int, int), Vector3>(); float ymin = float.MaxValue, ymax = float.MinValue; var r = new BridgeRock();
        foreach (var v in vs)
        {
            var w = xf * v; ymin = Mathf.Min(ymin, w.Y); ymax = Mathf.Max(ymax, w.Y);
            foreach (var pc in b.P) { var lp = pc.Inv * w; if (lp.X > pc.Box.Position.X && lp.X < pc.Box.End.X && lp.Z > pc.Box.Position.Z && lp.Z < pc.Box.End.Z && lp.Y > pc.Box.End.Y - 2.5f && lp.Y < pc.Box.End.Y + 0.5f) { r.InDeck = true; return r; } }
            var d = new Vector2(w.X, w.Z) - b.O; float al = d.Dot(b.Dir), sc = Mathf.Abs(d.Dot(b.Right));
            if (al < b.A0 - 20f || al > b.A1 + 20f || sc > b.Hw + 22f) continue;
            var k = ((int)Mathf.Floor(w.X / 0.75f), (int)Mathf.Floor(w.Z / 0.75f));
            if (!col.TryGetValue(k, out var hv) || w.Y < hv.Y) col[k] = w;
        }
        if (col.Count < 6) return null;
        var d1 = col.Values.Select(w => w.Y - HeightAt(w.X, w.Z)).OrderBy(x => x).ToList();
        r.Min = d1[0]; r.Frac = d1.Count(x => x > 0.4f) / (float)d1.Count; r.Q75 = d1[(int)(0.75f * (d1.Count - 1))]; r.Height = ymax - ymin;
        r.Floats = r.Min > 0.3f; r.Hangs = r.Frac > 0.3f;
        if (!r.Floats && !r.Hangs) return r;
        var c3 = new Vector3(b.O.X, 0f, b.O.Y);
        var snap = _bridgePropsRocks0.Contains(ins) && ReferenceEquals(_heightRaw, _bridgePropsHRef) ? _bridgePropsSnaps.FirstOrDefault(s => BridgePropsInSnap(s, c3)) : null;
        if (snap != null)
        {
            var d0 = col.Values.Select(w => w.Y - RoadTunnelEntrancesOld(snap, w.X, w.Z)).OrderBy(x => x).ToList();
            float a0 = d0.Count(x => x > 0.4f) / (float)d0.Count;
            r.Before = !(r.Floats && r.Min > d0[0] + 0.2f) && !(r.Hangs && r.Frac > a0 + 0.12f);
        }
        float drop = r.Q75 + 0.1f; r.VisAfter = float.MinValue;
        foreach (var v in vs) { var w = xf * v; r.VisAfter = Mathf.Max(r.VisAfter, w.Y - drop - HeightAt(w.X, w.Z)); }
        return r;
    }

    bool BridgePropsInSnap(TsSnap s, Vector3 gp)
    {
        float half = _heightSize * 0.5f, mps = _heightSize / (float)(_heightRes - 1);
        float c = (gp.X + half) / mps, r = (gp.Z + half) / mps;
        return c >= s.C0 && c <= s.C1 && r >= s.R0 && r <= s.R1;
    }

    // ---------------------------------------------------------------- Rerun Generation Steps: bridges are keep-out areas
    void BridgePropsKeepOuts(WGen.WorldGenConfig cfg)   // Hook (GenApplyP)
    {
        if (!_rerunStepsRules || !BridgePropsOn || _world == null || _heightRaw == null) return;
        int n = 0;
        foreach (var b in BridgePropsFind())
        {
            var cs = new[] { b.At(b.A0 - 6f, -b.Hw), b.At(b.A1 + 6f, -b.Hw), b.At(b.A1 + 6f, b.Hw), b.At(b.A0 - 6f, b.Hw) };
            cfg.KeepOuts.Add(new WGen.KeepOutArea { Name = $"bridge {++n}", Margin = 10f, X = cs.Select(q => q.X).ToArray(), Z = cs.Select(q => -q.Y).ToArray() });
        }
        if (n > 0) GD.Print($"[bridgeprops] {n} bridges kept clear by the steps");
    }
}
