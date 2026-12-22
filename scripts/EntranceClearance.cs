using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// gen45: nothing covers a cave or sewer entrance.
//   • Cave entrances (cave_entrance_a / _b): the opening (the mouth loop + 3 m, from 2 m under the mouth to 30 m over the
//     rim) and the sinkhole hollow with its approach (the rim + 8 m, up to 25 m over the rim) are kept clear.
//   • Sewer ladders (sewer_tunnel_300_high_ladder): the manhole's ground patch + 2.5 m, from 1.5 m under it to 5 m over it.
//   • Every rock, cliff, tree, bush, decor or prop whose oriented bounds overlap such a zone is deleted (monuments, paths,
//     IO, the cave / sewer pieces and their own group are never touched). The cave's own rim rocks (the game's cave
//     monument rock sets) stay round the hollow; only the hole itself (mouth loop − 1.5 m) is cleared of them (a set laid
//     round a sunk sinkhole could put a cliff right over the opening).
//   • Runs right after each cave / dungeon build (its own undo step) and again as a generator step after everything that
//     can place rocks (procedural runs, Rerun), over every entrance on the map.
public partial class Main
{
    sealed class EntranceZone { public GAABB Box; public GAABB? Core; public bool Opening; public string Kind; public Vector3 At; public Inst Owner; public List<(string path, Vector2 xz)> Own; }
    public string EntranceClearanceLast = ""; int _dgCleared;
    const float EntranceClearanceCaveMargin = 3f, EntranceClearanceApproach = 8f, EntranceClearanceCaveHead = 30f, EntranceClearanceApproachHead = 25f, EntranceClearanceManholeMargin = 2.5f, EntranceClearanceManholeHead = 5f;

    static bool EntranceClearanceIsCaveEntrance(string p) => p != null && p.StartsWith(CvRoot, System.StringComparison.OrdinalIgnoreCase) && CvEntrancePieces.Any(n => p.EndsWith("/" + n + ".prefab", System.StringComparison.OrdinalIgnoreCase));
    static bool EntranceClearanceIsManhole(string p) => p != null && p.Equals(DgLadderPath, System.StringComparison.OrdinalIgnoreCase);

    // Unity-local point of a placed prefab → Godot world (the node transform is the z-flipped Unity one)
    static Vector3 EntranceClearanceW(Transform3D xf, Vector3 unityLocal) => xf * new Vector3(unityLocal.X, unityLocal.Y, -unityLocal.Z);

    List<EntranceZone> EntranceClearanceZones(IEnumerable<Inst> from)
    {
        var res = new List<EntranceZone>();
        foreach (var ins in from)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            var xf = ins.Node.GlobalTransform;
            if (EntranceClearanceIsCaveEntrance(p))
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(p);
                var pc = CvGet(name);
                if (pc?.Mouth == null) continue;
                var loop = (pc.Mouth.Loop ?? pc.Mouth.Pts).Select(q => EntranceClearanceW(xf, q)).ToList();
                var rim = pc.Mouth.Pts.Select(q => EntranceClearanceW(xf, q)).ToList();
                if (loop.Count < 3) continue;
                var mouth = EntranceClearanceW(xf, pc.Mouth.C);
                float rimTop = rim.Max(v => v.Y), rimLow = rim.Min(v => v.Y);
                GAABB Flat(IEnumerable<Vector3> pts, float grow, float y0, float y1)
                {
                    float x0 = pts.Min(v => v.X) - grow, x1 = pts.Max(v => v.X) + grow, z0 = pts.Min(v => v.Z) - grow, z1 = pts.Max(v => v.Z) + grow;
                    return new GAABB(new Vector3(x0, y0, z0), new Vector3(x1 - x0, y1 - y0, z1 - z0));
                }
                // the cave's own rim rocks: where the game's rock sets for this piece would put them (any set)
                var own = new List<(string, Vector2)>();
                foreach (var tpl in CvRockTemplates(name))
                    foreach (var r in tpl) { var w = EntranceClearanceW(xf, r.Rel.Origin); own.Add((r.Path, new Vector2(w.X, w.Z))); }
                res.Add(new EntranceZone { Kind = "cave entrance", Opening = true, At = mouth, Owner = ins, Own = own, Box = Flat(loop, EntranceClearanceCaveMargin, mouth.Y - 2f, rimTop + EntranceClearanceCaveHead), Core = Flat(loop, -1.5f, mouth.Y - 2f, rimTop + EntranceClearanceCaveHead) });
                res.Add(new EntranceZone { Kind = "cave entrance", Opening = false, At = mouth, Owner = ins, Own = own, Box = Flat(rim, EntranceClearanceApproach, rimLow - 1f, rimTop + EntranceClearanceApproachHead) });
            }
            else if (EntranceClearanceIsManhole(p))
            {
                var top = EntranceClearanceW(xf, new Vector3(-1.5f, DgDiscY, 0f));
                float r = DgDiscR + EntranceClearanceManholeMargin;
                res.Add(new EntranceZone { Kind = "manhole", Opening = true, At = top, Owner = ins, Box = new GAABB(new Vector3(top.X - r, top.Y - 1.5f, top.Z - r), new Vector3(2 * r, 1.5f + EntranceClearanceManholeHead, 2 * r)) });
            }
        }
        return res;
    }

    // oriented box (local box under xf) against a world box: separating axes of both boxes' faces
    static bool EntranceClearanceObbHits(Transform3D xf, GAABB loc, GAABB z)
    {
        var c = xf * loc.GetCenter() - z.GetCenter(); var zh = z.Size * 0.5f;
        var u = new[] { xf.Basis.Column0 * (loc.Size.X * 0.5f), xf.Basis.Column1 * (loc.Size.Y * 0.5f), xf.Basis.Column2 * (loc.Size.Z * 0.5f) };
        for (int k = 0; k < 3; k++)
        {
            float r = Mathf.Abs(u[0][k]) + Mathf.Abs(u[1][k]) + Mathf.Abs(u[2][k]);
            if (Mathf.Abs(c[k]) > r + zh[k]) return false;
        }
        for (int i = 0; i < 3; i++)
        {
            float len = u[i].Length(); if (len < 1e-5f) continue;
            var n = u[i] / len;
            float rz = zh.X * Mathf.Abs(n.X) + zh.Y * Mathf.Abs(n.Y) + zh.Z * Mathf.Abs(n.Z);
            if (Mathf.Abs(c.Dot(n)) > len + rz) return false;
        }
        return true;
    }

    // which zone (if any) a prefab blocks; own = never (the builder's own prefabs), group = the entrance's group
    EntranceZone EntranceClearanceBlocks(Inst ins, List<EntranceZone> zones, ICollection<Inst> keep, bool touchableOnly = true)
    {
        if (!InstAlive(ins) || !ins.Node.IsInsideTree() || (keep != null && keep.Contains(ins))) return null;
        var o = ins.Node.GlobalPosition;
        if (!zones.Any(z => o.X > z.Box.Position.X - 150 && o.X < z.Box.End.X + 150 && o.Z > z.Box.Position.Z - 150 && o.Z < z.Box.End.Z + 150)) return null;
        string p = InstPath(ins);
        if (touchableOnly && !TsTouchable(p)) return null;
        if (!DcWorldAabb(ins, out var wb) || !_dcLocalAabb.TryGetValue(p ?? "", out var loc)) return null;
        var xf = ins.Node.GlobalTransform;
        foreach (var z in zones)
        {
            if (z.Owner == ins) continue;
            bool sameGroup = z.Owner != null && z.Owner.GroupId != 0 && ins.GroupId == z.Owner.GroupId;
            if (sameGroup && (z.Core == null || !DcIsRock(p ?? ""))) continue;   // the builder's own pieces
            if (!wb.Intersects(z.Box) || !EntranceClearanceObbHits(xf, loc, z.Box)) continue;
            // the cave's own rim rocks (its group, or where the game's rock sets put them) stay; only the hole itself is cleared of them
            // (the monuments' rock sets were laid round a rim on the ground; round a sunk sinkhole one can end up right over the opening)
            if ((sameGroup || (z.Own != null && z.Own.Any(t => t.path == p && t.xz.DistanceTo(new Vector2(o.X, o.Z)) < 0.75f)))
                && (z.Core is not GAABB core || core.Size.X <= 0 || core.Size.Z <= 0 || !EntranceClearanceObbHits(xf, loc, core))) continue;
            return z;
        }
        return null;
    }

    /// <summary>Deletes what covers / blocks the entrances among <paramref name="entrances"/> (ops appended). keep = the builder's prefabs.</summary>
    int EntranceClearanceClear(IEnumerable<Inst> entrances, ICollection<Inst> keep, List<IUndoable> ops)
    {
        var zones = EntranceClearanceZones(entrances);
        EntranceClearanceLast = "";
        if (zones.Count == 0) return 0;
        var keepSet = keep as HashSet<Inst> ?? (keep == null ? null : new HashSet<Inst>(keep));
        int n = 0; var notes = new List<string>();
        foreach (var ins in instances.ToList())
        {
            var z = EntranceClearanceBlocks(ins, zones, keepSet);
            if (z == null) continue;
            string p = InstPath(ins);
            var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); n++;
            if (notes.Count < 6) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} over the {z.Kind} at ({z.At.X:0}, {-z.At.Z:0})");
        }
        int caves = zones.Count(z => z.Kind == "cave entrance" && z.Opening), holes = zones.Count(z => z.Kind == "manhole");
        EntranceClearanceLast = $"{n} prefab{(n == 1 ? "" : "s")} cleared from {caves} cave entrance{(caves == 1 ? "" : "s")} and {holes} manhole{(holes == 1 ? "" : "s")}" + (notes.Count > 0 ? ": " + string.Join(", ", notes) : "");
        if (n > 0) GD.Print("[entrances] " + EntranceClearanceLast);
        return n;
    }

    // generator step (after everything that can place rocks): every entrance on the map
    async Task<string> EntranceClearanceStepAsync()   // Hook (GeneratorStepsRunGenerators)
    {
        await BusyFrames(1);
        var ent = instances.Where(i => InstAlive(i) && (EntranceClearanceIsCaveEntrance(InstPath(i)) || EntranceClearanceIsManhole(InstPath(i)))).ToList();
        if (ent.Count == 0) return "";
        var ops = new List<IUndoable>();
        int n = EntranceClearanceClear(ent, null, ops);
        if (ops.Count > 0) Push(new CompositeOp($"entrances cleared ({n})", ops));
        return "entrances: " + EntranceClearanceLast;
    }

    // every prefab (any kind, not only rocks / decor) still over an entrance zone, for the verifier
    List<string> EntranceClearanceCovering()
    {
        var res = new List<string>();
        var ent = instances.Where(i => InstAlive(i) && (EntranceClearanceIsCaveEntrance(InstPath(i)) || EntranceClearanceIsManhole(InstPath(i)))).ToList();
        var zones = EntranceClearanceZones(ent);
        if (zones.Count == 0) return res;
        foreach (var ins in instances)
        {
            string p = InstPath(ins) ?? "";
            string l = p.ToLowerInvariant();
            if (l.Contains("/caves/") || l.Contains("/sewers/") || l.Contains("/modding/") || l.Contains("/sound/") || l.Contains("/effect") || l.Contains("/monument/") || IsTriggerVolume(p)) continue;
            var z = EntranceClearanceBlocks(ins, zones, null, false);
            if (z != null) res.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} over the {z.Kind}{(z.Opening ? " opening" : " approach")} at ({z.At.X:0}, {-z.At.Z:0})");
        }
        return res;
    }

    // the whole rail path (Train Test instant check, locomotive + 3 wagons); hits within `near` of any (a, b, r) segment
    (int hits, int near, string list) EntranceClearanceTrain(PD path, List<(Vector2 a, Vector2 b, float r)> zones)
    {
        TrTracks();
        int gi = _trGroups.FindIndex(g => g.Path?.Data == path);
        if (gi < 0) return (-1, 0, "not a track");
        int e0 = _trOptEngine, w0 = _trOptWagon, n0 = _trOptWagons; bool a0 = _trOptAnim; float m0 = _trOptMargin;
        try
        {
            _trOptEngine = 1; _trOptWagon = 0; _trOptWagons = 3; _trOptAnim = false; _trOptMargin = 0.3f;
            if (TrStart(gi) != "ok") return (-1, 0, "train did not start");
            _tr.Instant = true;
            while (_tr != null && !TrAdvance(_tr, float.MaxValue, 0)) { }
            if (_tr != null) { TrFinish(_tr, "finished"); TrStop("finished"); }
            bool In(Vector3 pt) { var u = new Vector2(pt.X, -pt.Z); return zones.Any(z => { var ab = z.b - z.a; float t = Mathf.Clamp((u - z.a).Dot(ab) / Mathf.Max(1e-4f, ab.LengthSquared()), 0, 1); return (z.a + ab * t).DistanceTo(u) <= z.r; }); }
            var hs = _trLast.Hits.Where(h => In(h.Point)).ToList();
            return (hs.Count(h => h.Sev == 0), hs.Count(h => h.Sev == 3), string.Join(" ; ", hs.OrderBy(h => h.Sev).Take(6).Select(h => $"{(h.Sev == 0 ? "HIT" : "near")} {h.Name} ({h.Bit}) {h.Car} at {h.Point.X:0},{h.Point.Y:0.0},{-h.Point.Z:0}")));
        }
        finally { _trOptEngine = e0; _trOptWagon = w0; _trOptWagons = n0; _trOptAnim = a0; _trOptMargin = m0; }
    }
}
