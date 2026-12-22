using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// clear50: sewer manholes on clear ground, underground parts kept apart.
//   • Manholes (sewer_tunnel_300_high_ladder, in the grid or at the end of an entrance route): the ground the manhole
//     levels (its patch + the hole padding + DgFlatFall, ~12 m) plus a margin must be free of paths (road / rail / river
//     half width + 6 / 8 / 12 m for verges and embankments, power lines 4 m), road / rail surface, water, monument, Building and
//     cliff topology, water (water layer, ground under 1 m), monuments (bounds + 20 m), every prefab (footprint; trees, bushes
//     and pickups only by their trunk inside the manhole's own patch + 3.5 m, they move with the ground further out), no
//     underground part within ManholeClearanceGap of the shaft, and no steeper than ManholeClearanceSteep on average. A spot that fails moves
//     along the entrance route (another ramp level count) or to another cell / edge; with none left the entrance is left
//     out and the build says why.
//   • Underground parts (caves, sewers, dungeons, road tunnels, rail tunnels, underwater labs, monuments): a cave or
//     sewer part may not come within ManholeClearanceGap (20 m) of another one in 3-D. Measured box to box (each part's oriented
//     mesh bounds; a lower bound of the true distance, so the real gap is at least that). 20 m: the road tunnel cover and
//     its ground fit reach up to 12 m above / around the tube, a sinkhole's ground fit 10+ m round its rim, a manhole's
//     levelled ground 12 m; 20 m keeps one generator's ground work and rock shell off the other's pieces with room to
//     spare, and stays small enough for the generators to find room on 2500 m maps. Whichever generator runs later checks
//     the parts already on the map (caves ↔ sewers ↔ road tunnels), so the order (procedural step, Rerun, single run on
//     an open map) does not matter.
public partial class Main
{
    const float ManholeClearanceGap = 20f, ManholeClearanceSteep = 18f, ManholeClearanceCell = 64f;
    public static bool ManholeClearanceOff;   // DebugClear "before" runs: the old rules

    sealed class ClearanceBox { public Vector3 C, A0 = new(1, 0, 0), A1 = new(0, 1, 0), A2 = new(0, 0, 1), H, Mn, Mx; public string Kind, Name; public Inst Ins; }   // Unity space
    sealed class ClearanceBoxSet { public readonly List<ClearanceBox> L = new(); public readonly Dictionary<(int, int), List<int>> G = new(); }
    sealed class ClearancePrefab { public Inst Ins; public Vector3 Mn, Mx; public bool Veg, Hard; public string Path; }   // Unity box
    sealed class ClearancePrefabSet { public readonly List<ClearancePrefab> L = new(); public readonly Dictionary<(int, int), List<int>> G = new(); }

    // ---------------------------------------------------------------- kinds
    static string ManholeClearanceKind(string p)
    {
        if (p == null) return null;
        string l = p.ToLowerInvariant();
        if (l.Contains("/structures/road_tunnels/")) return "road tunnel";
        if (l.StartsWith("assets/bundled/prefabs/autospawn/tunnel")) return "rail tunnel";   // tunnel, -station, -upwards, -transition, -link, -entrance
        if (l.StartsWith(CvRoot)) return "cave";
        if (l.StartsWith(DgSewerRoot)) return "sewer";
        if (l.StartsWith(DgRoot)) return "dungeon";
        if (l.Contains("underwater-lab") || l.Contains("/monument/underwater_lab/")) return "underwater lab";
        if (l.Contains("/monument/") && !l.Contains("/maintainables/")) return "monument";
        return null;
    }
    static bool ManholeClearanceVeg(string l) => l.Contains("/trees/") || l.Contains("/foliage/") || l.Contains("bush") || l.Contains("clutter") || l.Contains("/content/nature/plants")
        || l.Contains("/autospawn/collectable/") || l.Contains("/autospawn/resource/") || l.Contains("grass") || l.Contains("/vegetation/");

    long ManholeClearanceStamp()
    {
        long st = instances.Count * 1000003L + _undoTop * 7919L + (_heightRaw == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_heightRaw));
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>()) st = st * 31 + (pd?.nodes?.Length ?? 0) * 7 + (pd?.name?.Length ?? 0);
        return st;
    }

    static void ManholeClearanceIndex(Dictionary<(int, int), List<int>> g, int k, Vector3 mn, Vector3 mx)
    {
        for (int cx = (int)Mathf.Floor(mn.X / ManholeClearanceCell); cx <= (int)Mathf.Floor(mx.X / ManholeClearanceCell); cx++)
            for (int cz = (int)Mathf.Floor(mn.Z / ManholeClearanceCell); cz <= (int)Mathf.Floor(mx.Z / ManholeClearanceCell); cz++)
            { if (!g.TryGetValue((cx, cz), out var l)) g[(cx, cz)] = l = new List<int>(); l.Add(k); }
    }
    static IEnumerable<int> ManholeClearanceNear(Dictionary<(int, int), List<int>> g, float x0, float z0, float x1, float z1)
    {
        var seen = new HashSet<int>();
        for (int cx = (int)Mathf.Floor(x0 / ManholeClearanceCell); cx <= (int)Mathf.Floor(x1 / ManholeClearanceCell); cx++)
            for (int cz = (int)Mathf.Floor(z0 / ManholeClearanceCell); cz <= (int)Mathf.Floor(z1 / ManholeClearanceCell); cz++)
                if (g.TryGetValue((cx, cz), out var l)) foreach (int k in l) if (seen.Add(k)) yield return k;
    }

    // ---------------------------------------------------------------- oriented boxes
    static ClearanceBox ManholeClearanceBox(Vector3 mn, Vector3 mx) => new() { C = (mn + mx) * 0.5f, H = (mx - mn) * 0.5f, Mn = mn, Mx = mx };
    static Vector3 ManholeClearanceAx(ClearanceBox o, int i) => i == 0 ? o.A0 : i == 1 ? o.A1 : o.A2;
    // distance between a and b's bounding box in a's frame: a lower bound of the true distance
    static float ManholeClearanceGapIn(ClearanceBox a, ClearanceBox b)
    {
        float s = 0; var d = b.C - a.C;
        for (int i = 0; i < 3; i++)
        {
            var ax = ManholeClearanceAx(a, i);
            float r = b.H.X * Mathf.Abs(b.A0.Dot(ax)) + b.H.Y * Mathf.Abs(b.A1.Dot(ax)) + b.H.Z * Mathf.Abs(b.A2.Dot(ax));
            float g = Mathf.Abs(d.Dot(ax)) - a.H[i] - r;
            if (g > 0) s += g * g;
        }
        return Mathf.Sqrt(s);
    }
    static float ManholeClearanceGapOf(ClearanceBox a, ClearanceBox b) => Mathf.Max(ManholeClearanceGapIn(a, b), ManholeClearanceGapIn(b, a));

    ClearanceBox ManholeClearanceFromInst(Inst ins, string kind)
    {
        string p = InstPath(ins) ?? "";
        if (!DcWorldAabb(ins, out var wb) || !_dcLocalAabb.TryGetValue(p, out var loc)) return null;
        var xf = ins.Node.GlobalTransform; var b = xf.Basis;
        static Vector3 U(Vector3 g) => new(g.X, g.Y, -g.Z);
        var o = new ClearanceBox { C = U(xf * loc.GetCenter()), Kind = kind, Name = System.IO.Path.GetFileNameWithoutExtension(p), Ins = ins,
                              Mn = new Vector3(wb.Position.X, wb.Position.Y, -wb.End.Z), Mx = new Vector3(wb.End.X, wb.End.Y, -wb.Position.Z) };
        var cols = new[] { b.Column0, b.Column1, b.Column2 }; var h = Vector3.Zero; var ax = new Vector3[3];
        for (int i = 0; i < 3; i++) { float len = cols[i].Length(); ax[i] = len < 1e-6f ? (i == 0 ? Vector3.Right : i == 1 ? Vector3.Up : Vector3.Back) : U(cols[i] / len); h[i] = loc.Size[i] * 0.5f * len; }
        o.A0 = ax[0]; o.A1 = ax[1]; o.A2 = ax[2]; o.H = h;
        return o;
    }

    // every underground part on the map (cached until the map changes)
    ClearanceBoxSet _manholeClearanceUnder; long _manholeClearanceUnderStamp = -1;
    ClearanceBoxSet ManholeClearanceUnder()
    {
        long st = ManholeClearanceStamp();
        if (_manholeClearanceUnder != null && st == _manholeClearanceUnderStamp) return _manholeClearanceUnder;
        var set = new ClearanceBoxSet();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string kind = ManholeClearanceKind(InstPath(ins));
            if (kind == null) continue;
            var o = ManholeClearanceFromInst(ins, kind);
            if (o == null || o.Mx.X - o.Mn.X > 1500f || o.Mx.Z - o.Mn.Z > 1500f) continue;
            ManholeClearanceIndex(set.G, set.L.Count, o.Mn, o.Mx); set.L.Add(o);
        }
        _manholeClearanceUnderStamp = st;
        return _manholeClearanceUnder = set;
    }

    // nearest underground part to a box (gap lower bound), within upTo; skip = parts not to count
    static float ManholeClearanceMinGap(ClearanceBoxSet set, ClearanceBox b, float upTo, out ClearanceBox near, System.Func<ClearanceBox, bool> skip = null)
    {
        near = null; float best = float.MaxValue;
        if (set == null) return best;
        foreach (int k in ManholeClearanceNear(set.G, b.Mn.X - upTo, b.Mn.Z - upTo, b.Mx.X + upTo, b.Mx.Z + upTo))
        {
            var o = set.L[k];
            if (o.Mx.X < b.Mn.X - upTo || o.Mn.X > b.Mx.X + upTo || o.Mx.Z < b.Mn.Z - upTo || o.Mn.Z > b.Mx.Z + upTo || o.Mx.Y < b.Mn.Y - upTo || o.Mn.Y > b.Mx.Y + upTo) continue;
            if (skip != null && skip(o)) continue;
            float g = ManholeClearanceGapOf(b, o);
            if (g < best) { best = g; near = o; }
        }
        return best;
    }
    static string ManholeClearanceA(string kind) => (kind.Length > 0 && "aeiou".IndexOf(kind[0]) >= 0 ? "an " : "a ") + kind;

    // ---------------------------------------------------------------- sewers / dungeons (DungeonUnderground.cs hooks)
    ClearanceBoxSet _manholeClearanceDg;
    void ManholeClearanceDgGather()   // Hook (DgGatherObs)
    {
        _manholeClearanceDg = ManholeClearanceOff ? null : ManholeClearanceUnder();
        ManholeClearanceWhyCount.Clear();
    }
    // Hook (DgHitObs): a planned piece within ManholeClearanceGap of another underground part
    DgObs ManholeClearanceDgHit(Vector3 mn, Vector3 mx)
    {
        if (_manholeClearanceDg == null) return null;
        float g = ManholeClearanceMinGap(_manholeClearanceDg, ManholeClearanceBox(mn, mx), ManholeClearanceGap, out var o);
        if (o == null || g >= ManholeClearanceGap) return null;
        return new DgObs { Min = o.Mn, Max = o.Mx, Name = $"{ManholeClearanceA(o.Kind)} ({o.Name}) closer than {ManholeClearanceGap:0} m", Ins = o.Ins };
    }

    // ---- manhole spots ----
    readonly Dictionary<(int, int), string> _manholeClearanceSite = new(); long _manholeClearanceSiteStamp = -1;
    public readonly Dictionary<string, int> ManholeClearanceWhyCount = new();

    float ManholeClearancePadR(Vector3 shaft) { var mh = DgManholeShape(); DgHoleTexels(shaft, out float reach); return Mathf.Max(mh.ROut, reach + 0.5f) + DgFlatFall; }
    float ManholeClearanceCore => DgManholeShape().ROut + 3.5f;

    // why a manhole whose shaft is at Unity x / z can't be there (null = clear); cached per spot until the map changes
    string ManholeClearanceManholeWhy(Vector3 shaft)
    {
        if (ManholeClearanceOff || _heightRaw == null) return null;
        long st = ManholeClearanceStamp();
        if (st != _manholeClearanceSiteStamp) { _manholeClearanceSite.Clear(); _manholeClearanceSiteStamp = st; }
        var key = ((int)Mathf.Round(shaft.X * 2f), (int)Mathf.Round(shaft.Z * 2f));
        if (_manholeClearanceSite.TryGetValue(key, out var w)) return w;
        w = ManholeClearanceSiteWhy(shaft, ManholeClearancePadR(shaft), ManholeClearanceCore, 1 | 2 | 4 | 8 | 16, null);
        _manholeClearanceSite[key] = w;
        if (w != null) ManholeClearanceWhyCount[w] = (ManholeClearanceWhyCount.TryGetValue(w, out int n) ? n : 0) + 1;
        return w;
    }
    bool ManholeClearanceLadderBad(DgLadder l) => ManholeClearanceManholeWhy(l.Shaft) != null;   // Hook (DgSafePlan)
    float ManholeClearanceStubPen(DgLadder l) => l.D >= 0 && ManholeClearanceManholeWhy(l.Shaft) != null ? 1000f : 0f;   // Hook (DgStubPenalty)
    bool ManholeClearanceStubAnyOk(Vector3 o, (int, int) c, int d)   // Hook (DgStubCandidates): some ramp level count gives this edge a clear manhole
    {
        if (ManholeClearanceOff) return true;
        for (int n = 1; n <= 20; n++) if (ManholeClearanceManholeWhy(DgStubAt(o, c, d, n).Shaft) == null) return true;
        return false;
    }
    void ManholeClearanceDgNote(DgLayout L)   // Hook (DgSafePlan): why entrance spots were passed over
    {
        if (ManholeClearanceOff || ManholeClearanceWhyCount.Count == 0) return;
        L.Warnings.Add("entrance spots passed over: " + string.Join(", ", ManholeClearanceWhyCount.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Value} {kv.Key}")));
    }

    // ---- path segments (road 0, rail 1, river 2, power line 3, other 4) ----
    List<(Vector2 a, Vector2 b, float hw, int kind, string name)> _manholeClearancePaths; long _manholeClearancePathsStamp = -1;
    List<(Vector2 a, Vector2 b, float hw, int kind, string name)> ManholeClearancePathSegs()
    {
        long st = 17;
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>()) st = st * 31 + (pd?.nodes?.Length ?? 0) * 7 + (pd?.name?.Length ?? 0) + (long)((pd?.width ?? 0) * 10);
        if (_manholeClearancePaths != null && st == _manholeClearancePathsStamp) return _manholeClearancePaths;
        var r = new List<(Vector2, Vector2, float, int, string)>();
        foreach (var pd in _world?.paths ?? new List<RustBuild.MapIO.PathData>())
        {
            if (pd?.nodes == null) continue;
            string nm = pd.name ?? "";
            int kind = nm.StartsWith("Road", System.StringComparison.OrdinalIgnoreCase) ? 0 : nm.StartsWith("Rail", System.StringComparison.OrdinalIgnoreCase) ? 1
                     : nm.StartsWith("River", System.StringComparison.OrdinalIgnoreCase) ? 2 : nm.StartsWith("Powerline", System.StringComparison.OrdinalIgnoreCase) ? 3 : 4;
            for (int k = 0; k + 1 < pd.nodes.Length; k++) r.Add((new Vector2(pd.nodes[k].x, pd.nodes[k].z), new Vector2(pd.nodes[k + 1].x, pd.nodes[k + 1].z), Mathf.Max(kind == 3 ? 0f : 1f, pd.width * 0.5f), kind, nm));
        }
        _manholeClearancePathsStamp = st;
        return _manholeClearancePaths = r;
    }
    static readonly float[] ManholeClearancePathMargin = { 6f, 8f, 12f, 4f, 6f };
    static readonly string[] ManholeClearancePathWhy = { "on or next to a road", "on or next to a rail line", "next to a river", "under or next to a power line", "on or next to a path" };

    // ---- surface prefabs ----
    ClearancePrefabSet _manholeClearancePfs; long _manholeClearancePfsStamp = -1;
    ClearancePrefabSet ManholeClearancePrefabs()
    {
        long st = ManholeClearanceStamp();
        if (_manholeClearancePfs != null && st == _manholeClearancePfsStamp) return _manholeClearancePfs;
        var set = new ClearancePrefabSet();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (p == null || !InstanceAabb(ins, out var g) || g.Size.X > 1500f || g.Size.Z > 1500f || g.Size.LengthSquared() < 1e-6f) continue;
            string l = p.ToLowerInvariant();
            var f = new ClearancePrefab { Ins = ins, Path = p, Mn = new Vector3(g.Position.X, g.Position.Y, -g.End.Z), Mx = new Vector3(g.End.X, g.End.Y, -g.Position.Z), Veg = ManholeClearanceVeg(l), Hard = !TsTouchable(p) };
            ManholeClearanceIndex(set.G, set.L.Count, f.Mn, f.Mx); set.L.Add(f);
        }
        _manholeClearancePfsStamp = st;
        return _manholeClearancePfs = set;
    }

    // horizontal distance from Unity point u (at height y) to a prefab's oriented bounds
    float ManholeClearanceFoot(ClearancePrefab f, Vector3 u, float y)
    {
        var ins = f.Ins; string p = f.Path ?? "";
        if (!DcWorldAabb(ins, out _) || !_dcLocalAabb.TryGetValue(p, out var loc))   // no visible mesh (volumes): its world box
            return new Vector2(Mathf.Max(0, Mathf.Max(f.Mn.X - u.X, u.X - f.Mx.X)), Mathf.Max(0, Mathf.Max(f.Mn.Z - u.Z, u.Z - f.Mx.Z))).Length();
        var xf = ins.Node.GlobalTransform;
        var q = xf.AffineInverse() * new Vector3(u.X, y, -u.Z);
        var c = new Vector3(Mathf.Clamp(q.X, loc.Position.X, loc.End.X), Mathf.Clamp(q.Y, loc.Position.Y, loc.End.Y), Mathf.Clamp(q.Z, loc.Position.Z, loc.End.Z));
        var w = xf * c;
        return new Vector2(w.X - u.X, -w.Z - u.Z).Length();
    }

    /// <summary>Why ground at Unity u (levelled radius R, core radius) is no place for an entrance; null = clear.
    /// flags: 1 water / topology / steep, 2 paths, 4 monuments, 8 prefabs (all; vegetation only by its trunk inside core),
    /// 16 underground parts near the shaft, 32 hard prefabs only (caves: rocks and plants are cleared / settled), 64 no Building topology (verifier).
    /// keep = prefabs that do not count (the entrance's own build).</summary>
    string ManholeClearanceSiteWhy(Vector3 u, float R, float core, int flags, ICollection<Inst> keep)
    {
        if (_heightRaw == null) return null;
        float gy = HeightAt(u.X, -u.Z);
        if ((flags & 1) != 0)
        {
            float D = R + 8f, lo = float.MaxValue, hi = float.MinValue;
            for (float dx = -D; dx <= D; dx += 2f)
                for (float dz = -D; dz <= D; dz += 2f)
                {
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d > D) continue;
                    float x = u.X + dx, z = u.Z + dz;
                    int t = DgTopoAt(new Vector3(x, 0, z));
                    if (t >= 0 && (t & 1024) != 0) return "on or next to monument ground";
                    if (d > R + 4f) continue;
                    float h = HeightAt(x, -z);
                    if (d <= R) { lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); }
                    if (h < 1f) return "at or under sea level";
                    if (((int)(dx + D) / 2 + (int)(dz + D) / 2) % 2 == 0) { WaterSurfaceAt(x, -z, out bool wet); if (wet) return "in or next to water"; }
                    if (t < 0) continue;
                    if ((t & (128 | 262144)) != 0) return "on the coast";
                    if ((t & 16) != 0) return "on a beach";
                    if ((t & 8192) != 0) return "in a swamp";
                    if ((t & 16384) != 0 || (t & 32768) != 0 && d <= R) return "in or next to a river";
                    if ((t & 65536) != 0 || (t & 131072) != 0 && d <= R) return "in or next to a lake";
                    if ((t & 2048) != 0) return "on or next to a road";   // road / rail surface; their verges (Roadside / Railside reach ~65 m) count by the path distance
                    if ((t & 524288) != 0) return "on or next to a rail line";
                    if ((flags & 64) == 0 && (t & 2097152) != 0) return "on building ground";
                    if ((t & 2) != 0 && d <= R) return "on a cliff";
                }
            if (hi - lo > 2f * R * Mathf.Tan(Mathf.DegToRad(ManholeClearanceSteep))) return "on steep ground";
        }
        if ((flags & 2) != 0)
        {
            var c = new Vector2(u.X, u.Z);
            foreach (var (a, b, hw, kind, _) in ManholeClearancePathSegs())
                if ((kind == 3 || (flags & 1) != 0) && RcSegDist(c, a, b) < hw + (kind == 3 ? core : R) + ManholeClearancePathMargin[kind]) return ManholeClearancePathWhy[kind];
        }
        if ((flags & 4) != 0)
        {
            var g = new Vector3(u.X, gy, -u.Z);
            foreach (var (mc, me, inv) in CaveEntranceGroundMonuments())
            {
                var l = inv * (g - mc);
                float ox = Mathf.Max(0, Mathf.Abs(l.X) - me.X), oz = Mathf.Max(0, Mathf.Abs(l.Z) - me.Z);
                if (Mathf.Sqrt(ox * ox + oz * oz) < R + 20f) return "next to a monument";
            }
        }
        if ((flags & (8 | 32)) != 0)
        {
            var pf = ManholeClearancePrefabs();
            foreach (int k in ManholeClearanceNear(pf.G, u.X - R, u.Z - R, u.X + R, u.Z + R))
            {
                var f = pf.L[k];
                if (!InstAlive(f.Ins) || (keep != null && keep.Contains(f.Ins))) continue;
                if (f.Mx.X < u.X - R || f.Mn.X > u.X + R || f.Mx.Z < u.Z - R || f.Mn.Z > u.Z + R) continue;
                if (f.Mx.Y < gy - 3f || f.Mn.Y > gy + 40f) continue;   // underground parts: the 3-D check; high above: not on the ground
                if (ManholeClearanceKind(f.Path) is string uk && uk != "monument" && f.Mx.Y < gy + 1f) continue;   // a tunnel / cave / sewer piece just under the ground: the 3-D check
                if ((flags & 32) != 0 && !f.Hard) continue;
                if (f.Veg)
                {
                    var o = f.Ins.Node.GlobalPosition;
                    if ((flags & 8) != 0 && new Vector2(o.X - u.X, -o.Z - u.Z).Length() < core) return "a tree or plant on the spot";
                    continue;
                }
                if (ManholeClearanceFoot(f, u, gy) < R) return "too close to " + System.IO.Path.GetFileNameWithoutExtension(f.Path);
            }
        }
        if ((flags & 16) != 0)
        {
            var col = ManholeClearanceBox(new Vector3(u.X - 2.5f, gy - 12f, u.Z - 2.5f), new Vector3(u.X + 2.5f, gy + 1f, u.Z + 2.5f));
            float g = ManholeClearanceMinGap(ManholeClearanceUnder(), col, ManholeClearanceGap, out var o, x => keep != null && keep.Contains(x.Ins));
            if (o != null && g < ManholeClearanceGap) return $"over or next to {ManholeClearanceA(o.Kind)}";
        }
        return null;
    }

    // ---------------------------------------------------------------- caves (CaveGenerator.cs / CaveEntranceGround.cs hooks)
    // Hook (CvEntranceSiteBad): no hard prefab (structures, bridges, poles, props…) round the sinkhole, no power line over it
    string ManholeClearanceCaveSiteWhy(Vector3 mouth, float r) => ManholeClearanceOff ? null : ManholeClearanceSiteWhy(mouth, r + 4f, r, 2 | 32, null);

    // Hook (CvMakePlan): an entrance route (lead tunnels, slopes, the sinkhole piece) within ManholeClearanceGap of another underground part
    string ManholeClearanceCaveUnderWhy(List<CvPlaced> items)
    {
        if (ManholeClearanceOff) return null;
        var set = ManholeClearanceUnder();
        foreach (var it in items)
        {
            var bb = CvRotBox(it.P.Bb, it.K, it.It.Pos);
            float g = ManholeClearanceMinGap(set, ManholeClearanceBox(bb.Position, bb.End), ManholeClearanceGap, out var o);
            if (o != null && g < ManholeClearanceGap) return $"within {ManholeClearanceGap:0} m of {ManholeClearanceA(o.Kind)}";
        }
        return null;
    }

    // Hook (CvMakePlan): the cave's tunnels, pockets and connectors within ManholeClearanceGap of another underground part → another layout / spot
    void ManholeClearanceCaveGrid(CvPlan plan)
    {
        if (ManholeClearanceOff) return;
        var set = ManholeClearanceUnder();
        foreach (var it in plan.Items)
        {
            if (it.Kind == "entrance") continue;
            var bb = CvRotBox(it.P.Bb, it.K, it.It.Pos);
            float g = ManholeClearanceMinGap(set, ManholeClearanceBox(bb.Position, bb.End), ManholeClearanceGap, out var o);
            if (o == null || g >= ManholeClearanceGap) continue;
            plan.BadSites.Add($"the cave would come within {ManholeClearanceGap:0} m of {ManholeClearanceA(o.Kind)}");
            GD.Print($"[manhole] cave {it.P.Name} at ({bb.GetCenter().X:0},{bb.GetCenter().Y:0},{bb.GetCenter().Z:0}) {g:0.0} m from {o.Kind} {o.Name}");
            return;
        }
    }

    // ---------------------------------------------------------------- road tunnels (RoadTunnelPortals.cs hook)
    ClearanceBoxSet _manholeClearanceRtl;
    void ManholeClearanceRtlPrep() => _manholeClearanceRtl = ManholeClearanceOff ? null : ManholeClearanceUnder();   // Hook (RtlPrepObstacles, main thread)
    // Hook (RtlClipWhy, may run on a worker): a tunnel piece or portal zone within ManholeClearanceGap of a cave, sewer, dungeon or lab
    string ManholeClearanceRtlWhy(RtlPlaced it, Vector3 lmin, Vector3 lmax)
    {
        var set = _manholeClearanceRtl;
        if (set == null) return null;
        var b = ManholeClearanceRtlObb(it, lmin, lmax);
        float g = ManholeClearanceMinGap(set, b, ManholeClearanceGap, out var o, x => x.Kind == "road tunnel" || x.Kind == "rail tunnel" || x.Kind == "monument");
        return o != null && g < ManholeClearanceGap ? $"it would come within {ManholeClearanceGap:0} m of {ManholeClearanceA(o.Kind)} ({o.Name})" : null;
    }
    static ClearanceBox ManholeClearanceRtlObb(RtlPlaced it, Vector3 lmin, Vector3 lmax)
    {
        var b = new ClearanceBox { C = RtlWorld(it, (lmin + lmax) * 0.5f), A0 = RtlRot(new Vector3(1, 0, 0), it.Yaw), A2 = RtlRot(new Vector3(0, 0, 1), it.Yaw), H = (lmax - lmin) * 0.5f };
        float rx = Mathf.Abs(b.A0.X) * b.H.X + Mathf.Abs(b.A2.X) * b.H.Z, rz = Mathf.Abs(b.A0.Z) * b.H.X + Mathf.Abs(b.A2.Z) * b.H.Z;
        b.Mn = b.C - new Vector3(rx, b.H.Y, rz); b.Mx = b.C + new Vector3(rx, b.H.Y, rz);
        return b;
    }

    // ---------------------------------------------------------------- procedural steps
    int ManholeClearanceExtraSpots(int count) => ManholeClearanceOff ? 0 : count + 2;   // Hook (GeneratorStepsCavesAsync / GeneratorStepsDungeonsAsync): spare spots when one is refused
    bool _manholeClearanceProc;
    async System.Threading.Tasks.Task<string> ManholeClearanceProcDg(DgSettings s)   // Hook (GeneratorStepsDungeonsAsync)
    {
        _manholeClearanceProc = true;
        try { return await DgBuild(s, true); }
        finally { _manholeClearanceProc = false; }
    }
    // Hook (DgBuild): in the procedural step a sewer with ladders asked but no clear spot for any of them is not built (the next spot is tried)
    string ManholeClearanceProcNoEntrance(DgSettings s, DgLayout L)
    {
        if (ManholeClearanceOff || !_manholeClearanceProc || s.Set != 2 || s.Ladders <= 0 || L.Ladders.Count > 0 || L.Mask.Count == 0) return null;
        return "not built: no clear spot for a ladder entrance here" + (ManholeClearanceWhyCount.Count > 0 ? " (" + string.Join(", ", ManholeClearanceWhyCount.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key)) + ")" : "");
    }
}
