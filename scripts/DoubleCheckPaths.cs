using Godot;
using System.Linq;
using System.Collections.Generic;
using PD = RustBuild.MapIO.PathData;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Double Check Work: rail lines and roads against the ground and the bridges. The prefab check can't see these faults, a
// path is no prefab:
//   • flying path: a rail line or road in the air with no bridge, tunnel or other prefab under it
//   • under bridge: a rail line or road that runs along below the deck of its own bridge (Snap to Terrain pulls it off the
//     deck); one that crosses under a bridge is fine
//   • steep rail: steeper than a train line should be (a snapped line drops down a river bank and up the other side)
//   • bridge step: a kerb or drop between the end of a road bridge and the ground
// Listed only: which side has to move (ground, path or bridge) is the map maker's choice.
public partial class Main
{
    const float DcPathsStep = 2f;

    void DoubleCheckPaths()   // Hook (DoubleCheck.DcRunAsync)
    {
        if (_world?.paths == null || _heightRaw == null || !GenBool("dc.paths")) return;
        var rows = new List<DcIssue>();
        try
        {
            var decks = BridgePropsFind();
            foreach (var w in _world.paths)
            {
                string nm = w?.name ?? "";
                bool rail = nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase);
                if (w?.nodes == null || w.nodes.Length < 2 || !(rail || nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase))) continue;
                var pts = BrPts(w); var cum = BrCum(pts);
                if (cum[^1] < 1f) continue;
                DcPathsFlying(w, rail, pts, cum, rows);
                DcPathsUnderDeck(w, rail, pts, cum, decks, rows);
                if (rail) DcPathsSteep(w, pts, cum, rows);
                else { DcPathsRoadEnd(w, pts, cum, 0f, rows); DcPathsRoadEnd(w, pts, cum, cum[^1], rows); }
            }
        }
        catch (System.Exception ex) { GD.PrintErr("[doublecheck] paths: " + ex.Message); }
        rows = rows.GroupBy(r => r.Kind).SelectMany(g => g.OrderByDescending(r => r.Amount).Take(60)).ToList();
        int at = _dcIssues.FindLastIndex(i => i.Kind is "floating" or "buried" or "moved origin") + 1;   // next to the flying prefabs, before the long hole lists
        _dcIssues.InsertRange(at, rows);
    }

    // "; 3 path problem(s)" for the summary line, "" when there are none
    string DcPathsSummary()
    {
        int n = _dcIssues.Count(i => DcPathsKinds.Contains(i.Kind));
        return n > 0 ? $"; {n} rail / road problem(s)" : "";
    }
    static readonly string[] DcPathsKinds = { "flying path", "under bridge", "steep rail", "bridge step" };

    static Vector3 DcPathsGd(Vector3 u) => new(u.X, u.Y, -u.Z);   // path (Unity) → Godot

    // Top of the solid prefab under a point, looking down from up m above it to down m below it (deck: no rocks, no monuments)
    bool DcPathsPrefabTop(Vector3 g, float up, float down, out float y, bool deck = false)
    {
        y = 0f;
        if (!McpRayAt(g + Vector3.Up * up, Vector3.Down, up + down, null, false, out float t, out _, out var hit, out _)) return false;
        if (deck && InstPath(hit) is string p && (DcIsRock(p) || p.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase))) return false;
        y = g.Y + up - t; return true;
    }

    // Stretches of the path more than the tolerance over the ground: with nothing under them they fly, on a road bridge the
    // two ends are looked at for a step
    void DcPathsFlying(PD w, bool rail, List<Vector3> pts, float[] cum, List<DcIssue> rows)
    {
        float tol = GenF("dc.pathabove", 1f), half = _heightSize * 0.5f, len = cum[^1];
        int n = System.Math.Max(2, (int)(len / DcPathsStep) + 1);
        float S(int i) => len * i / (n - 1);
        float airA = -1f, airB = 0f, worst = 0f; Vector3 worstAt = default;
        float deckA = -1f, deckB = 0f, deckH = 0f;
        void EndAir() { if (airA >= 0f) rows.Add(new DcIssue { Kind = "flying path", Amount = worst, At = worstAt, Name = $"{w.name}: {airB - airA + DcPathsStep:0} m in the air with nothing under it" }); airA = -1f; worst = 0f; }
        void EndDeck()
        {
            if (deckA >= 0f && !rail && deckH > 1.5f && deckB - deckA >= 6f) { float m = (deckA + deckB) * 0.5f, reach = (deckB - deckA) * 0.5f + 40f; DcPathsBridgeEnd(w, pts, cum, m, -1f, reach, rows); DcPathsBridgeEnd(w, pts, cum, m, 1f, reach, rows); }
            deckA = -1f; deckH = 0f;
        }
        for (int i = 0; i < n; i++)
        {
            float s = S(i); var g = DcPathsGd(BrAt(pts, cum, s));
            float gap = Mathf.Abs(g.X) < half && Mathf.Abs(g.Z) < half ? g.Y - HeightAt(g.X, g.Z) : 0f;
            bool up = gap > tol, held = up && DcPathsPrefabTop(g, 1.5f, Mathf.Min(gap, 3f), out _);
            if (up && !held) { if (airA < 0f) airA = s; airB = s; if (gap > worst) { worst = gap; worstAt = g; } }
            else EndAir();
            if (held) { if (deckA < 0f) deckA = s; deckB = s; deckH = Mathf.Max(deckH, gap); }
            else if (s - deckB > 6f) EndDeck();
        }
        EndAir(); EndDeck();
    }

    // Walks from the middle of a road bridge off its end (dir -1 / 1 along the road; near the end the road may already lie
    // well under the deck) and compares the deck's last half metre with the ground after it
    void DcPathsBridgeEnd(PD w, List<Vector3> pts, float[] cum, float s0, float dir, float reach, List<DcIssue> rows)
    {
        float tol = GenF("dc.bridgestep", 0.5f), deck = float.NaN;
        for (float d = 0f; d <= reach; d += 0.5f)
        {
            float s = s0 + dir * d; if (s < 0f || s > cum[^1]) return;
            var g = DcPathsGd(BrAt(pts, cum, s)); float ground = HeightAt(g.X, g.Z);
            if (!float.IsNaN(deck)) g.Y = deck;   // stay on the deck, the path itself may already be down on the ground
            if (DcPathsPrefabTop(g, float.IsNaN(deck) ? 1.5f : 1f, float.IsNaN(deck) ? 3f : 1f, out float top, true) && top > ground - 0.05f) { deck = top; continue; }
            if (float.IsNaN(deck)) return;
            if (ground >= deck - 0.05f && ground - deck < tol) return;   // the ground has come up over the deck
            float step = deck - ground;
            if (Mathf.Abs(step) > tol)
                rows.Add(new DcIssue { Kind = "bridge step", Amount = Mathf.Abs(step), At = new Vector3(g.X, ground, g.Z), Name = $"{w.name}: the ground at the end of the bridge is {Mathf.Abs(step):0.0} m {(step > 0f ? "below" : "above")} the deck" });
            return;
        }
    }

    // A road that stops at a bridge (hand-made bridges often have a road up to each end and none over the deck): straight on
    // from the road's end, a flat surface at most 3 m up (not a roof) that carries on with air under it over ground at least 1.5 m lower is a deck, its first edge is the step.
    // Jetties and floors of monuments don't count: the game puts the road there itself
    void DcPathsRoadEnd(PD w, List<Vector3> pts, float[] cum, float s0, List<DcIssue> rows)
    {
        float tol = GenF("dc.bridgestep", 0.5f), back = Mathf.Min(6f, cum[^1] * 0.5f);
        var e = BrAt(pts, cum, s0); var a = BrAt(pts, cum, s0 <= 0f ? back : s0 - back);
        var dir = new Vector2(e.X - a.X, e.Z - a.Z);
        if (dir.LengthSquared() < 1e-4f) return;
        dir = dir.Normalized();
        float deck = float.NaN, edge = 0f, low = float.MaxValue, before = 0f, len = 0f, air = 0f; Vector3 at = default;
        for (float d = -back; d <= 60f; d += 0.5f)
        {
            float x = e.X + dir.X * d, z = -(e.Z + dir.Y * d), ground = HeightAt(x, z);
            bool on = !float.IsNaN(deck);
            if (!on && d > 8f) return;
            var g = new Vector3(x, on ? deck : ground, z);
            bool hit = DcPathsPrefabTop(g, on ? 1f : 3f, 1f, out float top, true) && (on ? Mathf.Abs(top - deck) < 0.5f : top > ground - 1f);
            if (hit)
            {
                if (!on) { edge = top; at = new Vector3(x, ground, z); if (d <= -back) before = ground; }
                deck = top; low = Mathf.Min(low, ground); air = Mathf.Max(air, top - ground); len += 0.5f;
                if (len >= 8f && before - low > 1.5f && air > 1.5f) break;
            }
            else if (on) { if (len >= 8f) return; deck = float.NaN; len = air = 0f; low = float.MaxValue; before = ground; }   // a sign or a wreck on the road
            else before = ground;
        }
        float step = edge - before;
        if (len >= 8f && before - low > 1.5f && air > 1.5f && Mathf.Abs(step) > tol)
            rows.Add(new DcIssue { Kind = "bridge step", Amount = Mathf.Abs(step), At = at, Name = $"{w.name} ends at a bridge: the ground there is {Mathf.Abs(step):0.0} m {(step > 0f ? "below" : "above")} the deck" });
    }

    // A path that runs along under a bridge's deck for most of its length
    void DcPathsUnderDeck(PD w, bool rail, List<Vector3> pts, float[] cum, List<BridgeFound> decks, List<DcIssue> rows)
    {
        foreach (var b in decks)
        {
            if (b.Rail != rail || b.A1 - b.A0 < 6f) continue;
            float reach = b.A1 - b.A0 + 60f, under = 0f, worst = 0f; Vector3 at = default;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                float L = cum[i + 1] - cum[i];
                if (L < 0.01f || new Vector2(pts[i].X - b.O.X, -pts[i].Z - b.O.Y).Length() > reach + L) continue;
                int k = System.Math.Max(1, (int)(L / 1f));
                for (int j = 0; j < k; j++)
                {
                    var g = DcPathsGd(pts[i].Lerp(pts[i + 1], (j + 0.5f) / k)); var d = new Vector2(g.X, g.Z) - b.O;
                    float al = d.Dot(b.Dir);
                    if (al < b.A0 || al > b.A1 || Mathf.Abs(d.Dot(b.Right)) > b.Hw) continue;
                    float drop = Mathf.Lerp(b.TopA, b.TopB, (al - b.A0) / (b.A1 - b.A0)) - g.Y;
                    if (drop < 1f) continue;
                    under += L / k; if (drop > worst) { worst = drop; at = g; }
                }
            }
            if (under >= 6f && under >= (b.A1 - b.A0) * 0.4f)
                rows.Add(new DcIssue { Kind = "under bridge", Amount = worst, At = at, Name = $"{w.name} runs {under:0} m along below the deck of its bridge instead of over it" });
        }
    }

    // Steepest 10 m of each stretch over the limit
    void DcPathsSteep(PD w, List<Vector3> pts, float[] cum, List<DcIssue> rows)
    {
        const float win = 10f;
        float lim = GenF("dc.railgrade", 25f) / 100f, len = cum[^1], worst = 0f, last = -100f; Vector3 at = default;
        void End() { if (worst > 0f) rows.Add(new DcIssue { Kind = "steep rail", Amount = worst * win, At = at, Name = $"{w.name}: {worst * 100f:0} % steep" }); worst = 0f; }
        for (float s = 0f; s + win <= len; s += DcPathsStep)
        {
            var a = BrAt(pts, cum, s); var b = BrAt(pts, cum, s + win);
            float gr = Mathf.Abs(b.Y - a.Y) / win;
            if (gr <= lim) { if (s - last > 30f) End(); continue; }
            last = s; if (gr > worst) { worst = gr; at = DcPathsGd((a + b) * 0.5f); }
        }
        End();
    }
}
