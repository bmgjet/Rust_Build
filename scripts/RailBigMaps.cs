extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using RC = wg::RustWorldGen.RailCurve;
using SN = System.Numerics;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// rail54: rail issues left on 6000 m maps.
//   • Train Test at dead ends: the engine stops at the last metre of a track, the wagons behind it were clamped onto that end
//     too (both bogies on one point: the body pointed anywhere, into the bank beside the track) and tested there. A car that
//     doesn't fit on the track (past a dead end) is now left out, as no train can stand there.
//   • Train Test at tunnel entrances: a car on a game tunnel piece's own track that runs under the ground (the paired
//     entrance rails of a rail tunnel intersection) was tested for ground over it whenever the engine was still on the map
//     rail (only the engine's own track was checked for a dive into the hill).
//   • Rail bridge ends with the ground above the deck end (a river at the foot of a valley wall): the eased ramp only ran
//     down from a deck, so there the rail took the ground's own slope straight off the deck (+1.9 m step, 41 %: a dip of
//     radius 13 m). Now that end gets the same eased S curve up (vertical radius >= 125 m, the rail generator's slope
//     limit), cut into the ground; the rail bed pass lowers the ground over it.
public partial class Main
{
    public static bool RailBigMapsClimbOn = false;   // off until checked on a 6000 m map (DebugRailBigMaps "opt:1:1:1")

    // the rail beyond a deck end rises above the deck: an eased climb of height -D over L metres (D < 0), like rail46's ramps down
    void RailBigMapsClimb(BrPlan p, float y, float room, Func<float, float> G, ref float L, ref float D)
    {
        if (!RailBigMapsClimbOn) return;
        float rise = 0f;
        for (float e = 0f; e <= Mathf.Min(30f, room); e += 2f) rise = Mathf.Max(rise, G(e) - y);
        if (rise <= 0.3f) return;
        float d = rise, l = 0f;
        for (int it = 0; it < 6; it++) { l = Mathf.Min(RailRampsLen(d, p.Steep), Mathf.Max(4f, room)); d = Mathf.Max(rise, G(l) - y); }
        if (l < 4f) return;
        L = l; D = -(G(l) - y);
        if (-D <= 0.3f) { L = 0f; D = 0f; }
    }

    // rail height on a ramp node: a climbing ramp (pd < 0) runs on its own line (in a cutting), a ramp down never under the ground
    static float RailBigMapsOver(float pd, float ground, float line) => pd < 0f && RailBigMapsClimbOn ? (line > -1e3f ? line : ground) : Mathf.Max(ground, line);

    // ---------------------------------------------------------------- Bridges over existing bridges (Rerun Generation Steps)
    List<Aabb> _railBigMapsOldDecks = new(); int _railBigMapsKept;
    void RailBigMapsBridgesBegin() { _railBigMapsOldDecks = RailTrackBedDecks(); _railBigMapsKept = 0; }
    bool RailBigMapsBridged(BrCross x)
    {
        var g = new Vector3(x.P.X, 0f, -x.P.Y);
        foreach (var b in _railBigMapsOldDecks)
            if (g.X >= b.Position.X - 2f && g.X <= b.End.X + 2f && g.Z >= b.Position.Z - 2f && g.Z <= b.End.Z + 2f)
            {
                _railBigMapsKept++; GD.Print($"[bridges] {x.Way.name} over {x.River.name} at ({x.P.X:0}, {x.P.Y:0}): a bridge is already there, kept");
                return true;
            }
        return false;
    }
    string RailBigMapsKeptNote() => _railBigMapsKept > 0 ? $", {_railBigMapsKept} kept (already bridged)" : "";

    readonly List<(bool fit, int f, int m, int r)> _railBigMapsCars = new();
    TrRun _railBigMapsPoseRun;

    void RailBigMapsPose(TrRun run, int ci, bool fit, int f, int m, int r)
    {
        if (ci == 0 || run != _railBigMapsPoseRun) { _railBigMapsCars.Clear(); _railBigMapsPoseRun = run; }
        while (_railBigMapsCars.Count < ci) _railBigMapsCars.Add((true, f, m, r));
        _railBigMapsCars.Add((fit, f, m, r));
    }

    bool RailBigMapsFits(TrRun run, int ci) => run != _railBigMapsPoseRun || ci >= _railBigMapsCars.Count || _railBigMapsCars[ci].fit;

    // the car is on a game prefab's track that dives under the ground (a tunnel piece): its own ground is the prefab's business
    bool RailBigMapsDive(TrRun run, int ci)
    {
        if (run != _railBigMapsPoseRun || ci >= _railBigMapsCars.Count) return false;
        var c = _railBigMapsCars[ci];
        foreach (int pi in new[] { c.f, c.m, c.r })
        {
            if (pi < 0 || pi >= run.Sp.Count || run.Sp[pi].MapRail) continue;
            var g = run.Sp[pi].Group;
            if (g < 0 || g >= run.Groups.Count || run.Groups[g].Ins is not Inst gi || !TrainTestInstantGamePrefab(InstPath(gi))) continue;
            if (!_trainTestInstantDive.TryGetValue(pi, out bool dive))
            {
                var s = run.Sp[pi]; dive = false;
                for (int i = 0; i < s.S.Length && !dive; i += 4) if (s.S[i].Y < TrTerrainBilinear(s.S[i].X, s.S[i].Z) - 1.5f && !TrHole(s.S[i].X, s.S[i].Z)) dive = true;
                _trainTestInstantDive[pi] = dive;
            }
            if (dive) return true;
        }
        return false;
    }
}
