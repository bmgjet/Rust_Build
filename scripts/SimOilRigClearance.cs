using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using Node = Godot.Node;
using NV = System.Numerics.Vector3;

namespace RustBuild;

// CH47 clearance for the oil rig assault: is the approach / landing / departure clear enough for the server's CH47?
//   • Collision world = every placed prefab's real Rust colliders (box / sphere / capsule / MeshCollider with its own
//     collision mesh) plus the terrain height map; triangles are built lazily per collider.
//   • Server avoidance, as the server does it (CH47AIBrain thinks every FixedUpdate): CalculateOverrideAltitude's
//     altitude protection (r 20 m sphere cast 75 m forward-down from 20 m behind; on a hit a second cast from 200 m above
//     sets the desired altitude to that surface + hover height) and LandState's landing detour (15–100 m out, a 15 m
//     sphere cast towards the zone; on a hit the move target becomes hit point + 50 m sideways). Casts use mask
//     1218511105 and also hit triggers (the server's PhysicsManager has queriesHitTriggers on); a collider the sphere
//     already overlaps at the start is not reported (PhysX).
//   • The approach is map-relative (CH47ReinforcementListener.TryCall: from the map-centre side of the landing zone) and
//     procgen rigs get a random yaw (DecorRotate ±180°), so the result depends on placement; "also test 8 approach
//     directions" flies it in from N, NE, E … as well.
//   • Contacts: the server CH47's physical colliders (Server ▸ ch47_collider_world, layer Vehicle_World, server-only)
//     against colliders whose layer collides with Vehicle_World in the server's layer matrix. Real contact at ≥ 7 m/s is
//     a crash (BaseHelicopter.ProcessCollision impact damage) = blocked; slower is a bump, the rotor blades (no collider)
//     only clip visually and contact only inside the safety margin is a near miss — all warnings. The oil rig's own
//     landing deck (≤ 0.5 m above the landing zone, within 14 m) is ignored. Terrain: any part below the height map.
public partial class Main
{
    const int Ch47CastMask = 1218511105;
    const float SimOilRigClearancePadR = 14f, ChinookPadH = 0.5f, ChinookProbe = 8f, ChinookPhaseLand = 40f;
    static readonly string[] SimOilRigClearancePhaseNames = { "approach", "landing", "departure" };
    static readonly string[] SimOilRigClearanceSevNames = { "crash", "bump", "rotor clip", "near miss" };
    // The server's layer collision matrix (RustDedicated_Data/globalgamemanagers PhysicsManager.m_LayerCollisionMatrix):
    // row = layer, bit = collides with that layer. A hull contact only counts when the two layers really collide.
    static readonly uint[] SimOilRigClearanceLayerMatrix =
    {
        0xC9F193C9, 0xC8, 0xC8, 0xFFFFFFFF, 0xC8, 0xC8, 0xFFFFFFFF, 0xFFFFFFFF, 0x885492C9, 0xD9B52BC9, 0xC8, 0x000412C8, 0x5BA529C9, 0x801012C8, 0xC8, 0x49A581C9,
        0x881092C9, 0x000400C8, 0xC8729BC8, 0xC8, 0x49A523C9, 0x885492C9, 0x002401C9, 0x881092C9, 0x881092C9, 0x000010C8, 0xC8, 0xC9B593C9, 0x800012C8, 0xC8, 0x881492C9, 0xD9A523C9,
    };
    static bool SimOilRigClearanceCollides(int a, int b) => a >= 0 && a < 32 && b >= 0 && b < 32 && ((SimOilRigClearanceLayerMatrix[a] >> b) & 1) != 0;
    const float SimOilRigClearanceDamageSpeed = 7f;   // BaseHelicopter.ProcessCollision: impact damage = InverseLerp(7, 30, relative speed)
    uint SimOilRigClearanceHullMask() { uint m = 0; foreach (var p in _simOilRigClearanceParts ?? new List<ChinookPart>()) if (!p.Disc && p.Layer >= 0) m |= SimOilRigClearanceLayerMatrix[p.Layer]; return m; }

    sealed class ChinookClearance
    {
        public Inst Ins; public Node3D Host; public VolSpec Spec; public int Kind, Layer; public bool RigOwn, Trig;
        public Aabb Box; public Transform3D Gt; public Basis Ax; public Vector3 C, Half, A, B; public float R;
        public int T0 = -1, TN; public Dictionary<long, List<int>> Cells; public List<int> LargeTris;
    }
    struct ChinookTri { public Vector3 A, B, C, S; public float R; }
    sealed class ChinookWorld
    {
        public readonly List<ChinookClearance> Cols = new(); public readonly Dictionary<long, List<int>> Grid = new(); public readonly List<int> Big = new();
        public readonly List<ChinookTri> Tris = new(); public int[] ColStamp = Array.Empty<int>(), TriStamp = Array.Empty<int>(); public int Stamp, TStamp;
        public Inst Rig; public Vector3 Lz; public float Half, MaxTerrain;
    }
    sealed class ChinookPart { public string Name; public bool Disc, Cap; public Basis B; public Vector3 O, Half; public float R, H, Rad; public int Layer = -1; }   // Cap: capsule along local Z (half length Half.Z - R)   // Layer: the hull collider's layer (rotor discs have no collider)
    sealed class ChinookHit
    {
        public Inst Ins; public string Name, Part; public bool Terrain; public Vector3 Point; public float Along, Time, Speed; public int Phase, PhaseMask, Samples, LastStep, Sev = 9;   // Sev 0 crash, 1 bump, 2 rotor clip, 3 inside the safety margin only
        public Transform3D Pose; public readonly List<string> Bits = new(); public readonly List<Aabb> Boxes = new();
    }
    sealed class ChinookSample { public Vector3 P, Right; public float Clear; public int Phase, Hit = 9; }
    sealed class Ch47ColRun
    {
        public ChinookWorld W; public bool Check = true, StopFirst, Halt, Headless, PastMap, Finished, Clear, Complete, Dirty; public float Margin;
        public readonly List<ChinookHit> Hits = new(); public readonly Dictionary<object, ChinookHit> ByKey = new();
        public readonly List<ChinookSample> Path = new(); public float Along, NextSample; public Vector3 Last; public bool HasLast;
        public float MinClear = float.MaxValue; public string MinWhat = ""; public int MinPhase; public Vector3 MinAt;
        public readonly Dictionary<string, (int n, Vector3 at, int phase)> Avoid = new();
        public readonly Dictionary<int, (int n, Vector3 at, Transform3D pose, float along, float time)> Detours = new();   // collider (-2 terrain) → landing detours it caused
        public string Verdict = "", Rig = "", DirSummary = ""; public int Steps; public double Ms; public float LandedAt = -1f, EndTime, LandYawErr = -1f, DirDeg; public bool Aux;
        public readonly List<(float deg, bool clear, string why)> Dirs = new();
        public int Crashes => Hits.Count(x => x.Sev == 0);
    }

    List<ChinookPart> _simOilRigClearanceParts; float _simOilRigClearanceReach;
    readonly List<int> _simOilRigClearanceCand = new(), _chinookCastCand = new(), _chinookTriBuf = new();
    readonly List<(float lb, float ub, int ti, int ci)> _simOilRigClearanceSweep = new();
    readonly Dictionary<Mesh, Vector3[]> _simOilRigClearanceFaces = new();
    Ch47ColRun _simOilRigClearanceLast; Ch47Sim _simOilRigClearanceCheck; Node3D _simOilRigClearanceViz; double _simOilRigClearanceVizT;
    bool _simOilRigClearanceOptCol = true, _chinookOptStopFirst, _chinookOptDirs; float _simOilRigClearanceOptMargin = 0.5f;
    // approach-direction sweep: the server always comes from the map centre side (CH47ReinforcementListener.TryCall),
    // so other directions are extra runs with the spawn direction forced
    NV? _chinookDirOverride; bool _simOilRigClearanceAuxNext; readonly Queue<float> _simOilRigClearanceDirQueue = new(); RigCrate _simOilRigClearanceDirCrate; Ch47ColRun _simOilRigClearanceDirMain; CheckBox _simOilRigClearanceUiDirs;
    static readonly string[] SimOilRigClearanceCompass = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
    static string SimOilRigClearanceCompassOf(float deg) => SimOilRigClearanceCompass[(int)Mathf.PosMod(Mathf.Round(deg / 45f), 8f)];
    CheckBox _simOilRigClearanceUiCol, _chinookUiStop; SpinBox _simOilRigClearanceUiMargin; Label _simOilRigClearanceUiVerdict; ItemList _simOilRigClearanceUiList; Button _simOilRigClearanceUiSel;
    readonly List<ChinookHit> _simOilRigClearanceUiRows = new();

    // ---------------------------------------------------------------- collision world
    ChinookWorld Ch47ColWorld(Inst rig, Vector3 lzG)
    {
        var w = new ChinookWorld { Rig = rig, Lz = lzG, Half = _heightSize * 0.5f, MaxTerrain = -1000f };
        if (_terrH != null) foreach (var t in _terrH) if (t > w.MaxTerrain) w.MaxTerrain = t;
        var instOf = new Dictionary<ulong, Inst>();
        foreach (var ins in instances) if (InstAlive(ins)) instOf[ins.Node.GetInstanceId()] = ins;
        var hostOf = new Dictionary<ulong, Inst>();
        Ch47ColParts();
        uint want = (uint)Ch47CastMask | SimOilRigClearanceHullMask();   // triggers only for the casts (queriesHitTriggers is on in the server's PhysicsManager)
        foreach (var s in _volSpecs)
        {
            if (!s.Enabled || s.Host == null || ((want >> s.Layer) & 1) == 0 || (s.Trigger && ((Ch47CastMask >> s.Layer) & 1) == 0) || !GodotObject.IsInstanceValid(s.Host) || _noMeshCols.Contains(s)) continue;
            if (!s.Host.IsInsideTree() || !s.Host.IsVisibleInTree() || (_simRoot != null && GodotObject.IsInstanceValid(_simRoot) && _simRoot.IsAncestorOf(s.Host))) continue;
            var ins = SimOilRigClearanceInstOf(s.Host, instOf, hostOf);
            var c = new ChinookClearance { Ins = ins, Host = s.Host, Spec = s, Kind = s.Kind, Layer = s.Layer, Trig = s.Trigger, RigOwn = ins != null && ins == rig, Gt = s.Host.GlobalTransform };
            if (!SimOilRigClearanceShape(c)) continue;
            int ci = w.Cols.Count;
            w.Cols.Add(c);
            SimOilRigClearanceGridAdd(w, ci);
        }
        w.ColStamp = new int[w.Cols.Count];
        return w;
    }

    static Inst SimOilRigClearanceInstOf(Node n, Dictionary<ulong, Inst> instOf, Dictionary<ulong, Inst> cache)
    {
        var chain = new List<ulong>(8); Inst found = null;
        for (var cur = n; cur != null; cur = cur.GetParent())
        {
            ulong id = cur.GetInstanceId();
            if (cache.TryGetValue(id, out found)) break;
            chain.Add(id);
            if (instOf.TryGetValue(id, out found)) break;
        }
        foreach (var id in chain) cache[id] = found;
        return found;
    }

    bool SimOilRigClearanceShape(ChinookClearance c)
    {
        var s = c.Spec; var gt = c.Gt;
        Vector3 bx = gt.Basis.X, by = gt.Basis.Y, bz = gt.Basis.Z;
        float lx = bx.Length(), ly = by.Length(), lz = bz.Length();
        if (lx < 1e-6f || ly < 1e-6f || lz < 1e-6f) return false;
        c.Ax = new Basis(bx / lx, by / ly, bz / lz);
        switch (s.Kind)
        {
            case 0:
                c.C = gt * s.Center; c.Half = new Vector3(Mathf.Abs(s.Size.X) * lx, Mathf.Abs(s.Size.Y) * ly, Mathf.Abs(s.Size.Z) * lz) * 0.5f;
                c.Box = SimOilRigClearanceObbAabb(c.C, c.Ax, c.Half);
                return true;
            case 1:
                c.C = gt * s.Center; c.R = Mathf.Max(0.01f, s.Radius * Mathf.Max(lx, Mathf.Max(ly, lz)));
                c.Box = new Aabb(c.C - Vector3.One * c.R, Vector3.One * 2f * c.R);
                return true;
            case 2:
            {
                c.C = gt * s.Center;
                float sAxis = s.Dir == 0 ? lx : s.Dir == 2 ? lz : ly;
                float sRad = s.Dir == 0 ? Mathf.Max(ly, lz) : s.Dir == 2 ? Mathf.Max(lx, ly) : Mathf.Max(lx, lz);
                var axis = s.Dir == 0 ? c.Ax.X : s.Dir == 2 ? c.Ax.Z : c.Ax.Y;
                c.R = Mathf.Max(0.01f, s.Radius * sRad);
                float hh = Mathf.Max(0f, s.Height * sAxis * 0.5f - c.R);
                c.A = c.C - axis * hh; c.B = c.C + axis * hh;
                var lo = new Vector3(Mathf.Min(c.A.X, c.B.X), Mathf.Min(c.A.Y, c.B.Y), Mathf.Min(c.A.Z, c.B.Z)) - Vector3.One * c.R;
                var hi = new Vector3(Mathf.Max(c.A.X, c.B.X), Mathf.Max(c.A.Y, c.B.Y), Mathf.Max(c.A.Z, c.B.Z)) + Vector3.One * c.R;
                c.Box = new Aabb(lo, hi - lo);
                return true;
            }
            default:
            {
                Mesh m = s.Mesh;
                if (m == null && s.ColMesh != null && ColMeshOf(s.ColMesh) is { } cm) { m = cm; s.Mesh = m; s.ColMesh = null; }
                if (m == null) return false;
                var b = gt * new Aabb(m.GetAabb().Position + s.Center, m.GetAabb().Size);
                if (s.ColMesh != null) b = b.Grow(b.Size.Length() * 0.25f + 2f);   // collision mesh not decoded yet: render bounds + slack
                c.Box = b;
                return true;
            }
        }
    }

    static Aabb SimOilRigClearanceObbAabb(Vector3 c, Basis ax, Vector3 h)
    {
        var e = new Vector3(
            Mathf.Abs(ax.X.X) * h.X + Mathf.Abs(ax.Y.X) * h.Y + Mathf.Abs(ax.Z.X) * h.Z,
            Mathf.Abs(ax.X.Y) * h.X + Mathf.Abs(ax.Y.Y) * h.Y + Mathf.Abs(ax.Z.Y) * h.Z,
            Mathf.Abs(ax.X.Z) * h.X + Mathf.Abs(ax.Y.Z) * h.Y + Mathf.Abs(ax.Z.Z) * h.Z);
        return new Aabb(c - e, e * 2f);
    }

    const float SimOilRigClearanceCell = 32f;
    static long SimOilRigClearanceKey(int x, int z) => ((long)x << 32) ^ (uint)z;
    static void SimOilRigClearanceGridAdd(ChinookWorld w, int ci)
    {
        var b = w.Cols[ci].Box;
        int x0 = Mathf.FloorToInt(b.Position.X / SimOilRigClearanceCell), x1 = Mathf.FloorToInt(b.End.X / SimOilRigClearanceCell);
        int z0 = Mathf.FloorToInt(b.Position.Z / SimOilRigClearanceCell), z1 = Mathf.FloorToInt(b.End.Z / SimOilRigClearanceCell);
        if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > 400) { w.Big.Add(ci); return; }
        for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            {
                long k = SimOilRigClearanceKey(x, z);
                if (!w.Grid.TryGetValue(k, out var l)) w.Grid[k] = l = new List<int>();
                l.Add(ci);
            }
    }

    static void SimOilRigClearanceCands(ChinookWorld w, Aabb q, List<int> outl)
    {
        outl.Clear();
        w.Stamp++;
        int x0 = Mathf.FloorToInt(q.Position.X / SimOilRigClearanceCell), x1 = Mathf.FloorToInt(q.End.X / SimOilRigClearanceCell);
        int z0 = Mathf.FloorToInt(q.Position.Z / SimOilRigClearanceCell), z1 = Mathf.FloorToInt(q.End.Z / SimOilRigClearanceCell);
        for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
                if (w.Grid.TryGetValue(SimOilRigClearanceKey(x, z), out var l))
                    foreach (int ci in l)
                    {
                        if (w.ColStamp[ci] == w.Stamp) continue;
                        w.ColStamp[ci] = w.Stamp;
                        if (w.Cols[ci].Box.Intersects(q)) outl.Add(ci);
                    }
        foreach (int ci in w.Big) if (w.Cols[ci].Box.Intersects(q)) outl.Add(ci);
    }

    // World-space triangles of a collider (primitives tessellated, MeshCollider = its collision mesh).
    void SimOilRigClearanceTris(ChinookWorld w, ChinookClearance c)
    {
        if (c.T0 >= 0) return;
        c.T0 = w.Tris.Count;
        switch (c.Kind)
        {
            case 0:
            {
                Span<Vector3> v = stackalloc Vector3[8];
                for (int i = 0; i < 8; i++) v[i] = c.C + c.Ax.X * (c.Half.X * ((i & 1) != 0 ? 1 : -1)) + c.Ax.Y * (c.Half.Y * ((i & 2) != 0 ? 1 : -1)) + c.Ax.Z * (c.Half.Z * ((i & 4) != 0 ? 1 : -1));
                ReadOnlySpan<int> f = stackalloc int[] { 0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3 };
                for (int i = 0; i < f.Length; i += 3) SimOilRigClearanceAddTri(w, v[f[i]], v[f[i + 1]], v[f[i + 2]]);
                break;
            }
            case 1: SimOilRigClearanceCapsuleTris(w, c.C, c.C, c.R); break;
            case 2: SimOilRigClearanceCapsuleTris(w, c.A, c.B, c.R); break;
            default:
            {
                var s = c.Spec;
                if (s.ColMesh != null && ColMeshOf(s.ColMesh) is { } cm) { s.Mesh = cm; s.ColMesh = null; }
                var m = s.Mesh;
                if (m == null || m.GetSurfaceCount() == 0) break;
                if (!_simOilRigClearanceFaces.TryGetValue(m, out var faces)) _simOilRigClearanceFaces[m] = faces = m.GetFaces();
                var gt = c.Gt; var ctr = s.Center;
                for (int i = 0; i + 2 < faces.Length; i += 3) SimOilRigClearanceAddTri(w, gt * (ctr + faces[i]), gt * (ctr + faces[i + 1]), gt * (ctr + faces[i + 2]));
                break;
            }
        }
        c.TN = w.Tris.Count - c.T0;
        if (c.Kind == 3 && c.TN > 0)
        {
            var t0 = w.Tris[c.T0]; var lo = t0.A; var hi = t0.A;
            for (int i = c.T0; i < c.T0 + c.TN; i++) { var t = w.Tris[i]; foreach (var p in new[] { t.A, t.B, t.C }) { lo = lo.Min(p); hi = hi.Max(p); } }
            c.Box = new Aabb(lo, hi - lo);
        }
        if (c.TN > 96)
        {
            c.Cells = new Dictionary<long, List<int>>(); c.LargeTris = new List<int>();
            for (int i = c.T0; i < c.T0 + c.TN; i++)
            {
                var t = w.Tris[i];
                var lo = t.A.Min(t.B).Min(t.C); var hi = t.A.Max(t.B).Max(t.C);
                int x0 = Mathf.FloorToInt(lo.X / SimOilRigClearanceTCell), x1 = Mathf.FloorToInt(hi.X / SimOilRigClearanceTCell), y0 = Mathf.FloorToInt(lo.Y / SimOilRigClearanceTCell), y1 = Mathf.FloorToInt(hi.Y / SimOilRigClearanceTCell), z0 = Mathf.FloorToInt(lo.Z / SimOilRigClearanceTCell), z1 = Mathf.FloorToInt(hi.Z / SimOilRigClearanceTCell);
                if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 2048) { c.LargeTris.Add(i); continue; }
                for (int x = x0; x <= x1; x++) for (int y = y0; y <= y1; y++) for (int z = z0; z <= z1; z++)
                {
                    long k = SimOilRigClearanceKey3(x, y, z);
                    if (!c.Cells.TryGetValue(k, out var l)) c.Cells[k] = l = new List<int>();
                    l.Add(i);
                }
            }
        }
        if (w.TriStamp.Length < w.Tris.Count) Array.Resize(ref w.TriStamp, Math.Max(w.Tris.Count, w.TriStamp.Length * 2));
    }

    const float SimOilRigClearanceTCell = 6f;
    static long SimOilRigClearanceKey3(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

    static void SimOilRigClearanceAddTri(ChinookWorld w, Vector3 a, Vector3 b, Vector3 c)
    {
        if ((b - a).Cross(c - a).LengthSquared() < 1e-10f) return;
        var s = (a + b + c) / 3f;
        float r = Mathf.Sqrt(Mathf.Max((a - s).LengthSquared(), Mathf.Max((b - s).LengthSquared(), (c - s).LengthSquared())));
        w.Tris.Add(new ChinookTri { A = a, B = b, C = c, S = s, R = r });
    }

    static void SimOilRigClearanceCapsuleTris(ChinookWorld w, Vector3 a, Vector3 b, float r)
    {
        var axis = (b - a).LengthSquared() > 1e-8f ? (b - a).Normalized() : Vector3.Up;
        var u = axis.Cross(Mathf.Abs(axis.Y) < 0.9f ? Vector3.Up : Vector3.Right).Normalized(); var v = axis.Cross(u);
        const int Seg = 12, Half = 4;
        var rings = new List<Vector3[]>();
        for (int k = 0; k <= 2 * Half + 1; k++)
        {
            bool top = k > Half;
            float th = Mathf.Pi * 0.5f * ((top ? k - 1 : k) - Half) / Half;   // -90..0 at a, 0..90 at b
            var ctr = (top ? b : a) + axis * (r * Mathf.Sin(th));
            float rr = r * Mathf.Cos(th) / Mathf.Cos(Mathf.Pi / Seg);
            var ring = new Vector3[Seg];
            for (int i = 0; i < Seg; i++) { float ang = Mathf.Tau * i / Seg; ring[i] = ctr + (u * Mathf.Cos(ang) + v * Mathf.Sin(ang)) * rr; }
            rings.Add(ring);
        }
        for (int k = 0; k + 1 < rings.Count; k++)
            for (int i = 0; i < Seg; i++)
            {
                var p0 = rings[k][i]; var p1 = rings[k][(i + 1) % Seg]; var q0 = rings[k + 1][i]; var q1 = rings[k + 1][(i + 1) % Seg];
                SimOilRigClearanceAddTri(w, p0, p1, q1); SimOilRigClearanceAddTri(w, p0, q1, q0);
            }
    }

    // Triangle indices of a collider whose cells touch q.
    static void SimOilRigClearanceTriRange(ChinookWorld w, ChinookClearance c, Aabb q, List<int> outl)
    {
        outl.Clear();
        if (c.Cells == null) { for (int i = c.T0; i < c.T0 + c.TN; i++) outl.Add(i); return; }
        w.TStamp++;
        var lo = q.Position.Max(c.Box.Position); var hi = q.End.Min(c.Box.End);
        if (lo.X > hi.X || lo.Y > hi.Y || lo.Z > hi.Z) { outl.AddRange(c.LargeTris); return; }
        int x0 = Mathf.FloorToInt(lo.X / SimOilRigClearanceTCell), x1 = Mathf.FloorToInt(hi.X / SimOilRigClearanceTCell), y0 = Mathf.FloorToInt(lo.Y / SimOilRigClearanceTCell), y1 = Mathf.FloorToInt(hi.Y / SimOilRigClearanceTCell), z0 = Mathf.FloorToInt(lo.Z / SimOilRigClearanceTCell), z1 = Mathf.FloorToInt(hi.Z / SimOilRigClearanceTCell);
        for (int x = x0; x <= x1; x++) for (int y = y0; y <= y1; y++) for (int z = z0; z <= z1; z++)
            if (c.Cells.TryGetValue(SimOilRigClearanceKey3(x, y, z), out var l))
                foreach (int i in l) { if (w.TriStamp[i] == w.TStamp) continue; w.TriStamp[i] = w.TStamp; outl.Add(i); }
        outl.AddRange(c.LargeTris);
    }

    // The nearest named node between a collider's host and its placed prefab ("comms_tower" of an oil rig).
    static string SimOilRigClearanceHostName(Node3D host, Inst ins)
    {
        if (ins == null || host == null || !GodotObject.IsInstanceValid(host)) return null;
        for (Node n = host; n != null && n != ins.Node; n = n.GetParent()) { string s = n.Name.ToString(); if (!s.StartsWith("@")) return s; }
        return null;
    }

    string SimOilRigClearanceColName(ChinookClearance c) => c.Ins != null ? System.IO.Path.GetFileNameWithoutExtension(InstPath(c.Ins)) : c.Host != null && GodotObject.IsInstanceValid(c.Host) ? c.Host.Name.ToString() : "object";
    static bool SimOilRigClearanceInPad(ChinookWorld w, Vector3 p) => p.Y <= w.Lz.Y + ChinookPadH && new Vector2(p.X - w.Lz.X, p.Z - w.Lz.Z).Length() <= SimOilRigClearancePadR;

    // ---------------------------------------------------------------- geometry
    static Vector3 SimOilRigClearanceClosest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = ab.Dot(ap), d2 = ac.Dot(ap);
        if (d1 <= 0f && d2 <= 0f) return a;
        Vector3 bp = p - b; float d3 = ab.Dot(bp), d4 = ac.Dot(bp);
        if (d3 >= 0f && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
        Vector3 cp = p - c; float d5 = ab.Dot(cp), d6 = ac.Dot(cp);
        if (d6 >= 0f && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
        float sum = va + vb + vc;
        if (Mathf.Abs(sum) < 1e-20f) return a;
        float den = 1f / sum;
        return a + ab * (vb * den) + ac * (vc * den);
    }

    // Segment pq to segment ab (Ericson, ClosestPtSegmentSegment).
    static float SimOilRigClearanceSegSeg(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
    {
        Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
        float a = d1.Dot(d1), e = d2.Dot(d2), f = d2.Dot(r), s, t;
        if (a <= 1e-10f && e <= 1e-10f) return r.Length();
        if (a <= 1e-10f) { s = 0f; t = Mathf.Clamp(f / e, 0f, 1f); }
        else
        {
            float c = d1.Dot(r);
            if (e <= 1e-10f) { t = 0f; s = Mathf.Clamp(-c / a, 0f, 1f); }
            else
            {
                float b = d1.Dot(d2), den = a * e - b * b;
                s = den > 1e-10f ? Mathf.Clamp((b * f - c * e) / den, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f) { t = 0f; s = Mathf.Clamp(-c / a, 0f, 1f); }
                else if (t > 1f) { t = 1f; s = Mathf.Clamp((b - c) / a, 0f, 1f); }
            }
        }
        return (p1 + d1 * s).DistanceTo(p2 + d2 * t);
    }

    // Segment pq to triangle abc.
    static float SimOilRigClearanceSegTriDist(Vector3 p, Vector3 q, Vector3 a, Vector3 b, Vector3 c)
    {
        var n = (b - a).Cross(c - a);
        float dp = (p - a).Dot(n), dq = (q - a).Dot(n);
        if (dp * dq <= 0f && dp != dq)
        {
            var x = p + (q - p) * (dp / (dp - dq));
            if (SimOilRigClearanceClosest(x, a, b, c).DistanceSquaredTo(x) < 1e-8f) return 0f;
        }
        float d = Mathf.Min(SimOilRigClearanceClosest(p, a, b, c).DistanceTo(p), SimOilRigClearanceClosest(q, a, b, c).DistanceTo(q));
        return Mathf.Min(d, Mathf.Min(SimOilRigClearanceSegSeg(p, q, a, b), Mathf.Min(SimOilRigClearanceSegSeg(p, q, b, c), SimOilRigClearanceSegSeg(p, q, c, a))));
    }

    static float SimOilRigClearanceSegDist(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; float l2 = ab.LengthSquared();
        float t = l2 < 1e-10f ? 0f : Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f);
        return (a + ab * t).DistanceTo(p);
    }

    // Triangle (in box-local coordinates) vs box of half extents e at the origin: separating axis test.
    static bool SimOilRigClearanceTriBox(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 e)
    {
        if (Mathf.Max(v0.X, Mathf.Max(v1.X, v2.X)) < -e.X || Mathf.Min(v0.X, Mathf.Min(v1.X, v2.X)) > e.X) return false;
        if (Mathf.Max(v0.Y, Mathf.Max(v1.Y, v2.Y)) < -e.Y || Mathf.Min(v0.Y, Mathf.Min(v1.Y, v2.Y)) > e.Y) return false;
        if (Mathf.Max(v0.Z, Mathf.Max(v1.Z, v2.Z)) < -e.Z || Mathf.Min(v0.Z, Mathf.Min(v1.Z, v2.Z)) > e.Z) return false;
        Vector3 f0 = v1 - v0, f1 = v2 - v1, f2 = v0 - v2;
        var n = f0.Cross(f1);
        if (Mathf.Abs(n.Dot(v0)) > e.X * Mathf.Abs(n.X) + e.Y * Mathf.Abs(n.Y) + e.Z * Mathf.Abs(n.Z)) return false;
        bool Sep(Vector3 a)
        {
            float p0 = a.Dot(v0), p1 = a.Dot(v1), p2 = a.Dot(v2), r = e.X * Mathf.Abs(a.X) + e.Y * Mathf.Abs(a.Y) + e.Z * Mathf.Abs(a.Z);
            return Mathf.Min(p0, Mathf.Min(p1, p2)) > r || Mathf.Max(p0, Mathf.Max(p1, p2)) < -r;
        }
        bool SepF(Vector3 f) => Sep(new Vector3(0f, -f.Z, f.Y)) || Sep(new Vector3(f.Z, 0f, -f.X)) || Sep(new Vector3(-f.Y, f.X, 0f));
        return !SepF(f0) && !SepF(f1) && !SepF(f2);
    }

    static readonly Vector3[] _simOilRigClearancePolyA = new Vector3[10], _chinookPolyB = new Vector3[10];
    static int SimOilRigClearanceClip(Vector3[] src, int n, Vector3[] dst, Vector3 nrm, float h)
    {
        int m = 0;
        for (int i = 0; i < n; i++)
        {
            var p = src[i]; var q = src[(i + 1) % n];
            float dp = p.Dot(nrm) - h, dq = q.Dot(nrm) - h;
            if (dp <= 0f) dst[m++] = p;
            if ((dp <= 0f) != (dq <= 0f)) dst[m++] = p + (q - p) * (dp / (dp - dq));
        }
        return m;
    }

    // Triangle vs rotor disc (centre o, axis n, in-plane u/v, radius R, half thickness H): clip to the slab, then
    // polygon-vs-circle in the disc plane.
    static bool SimOilRigClearanceTriDisc(Vector3 a, Vector3 b, Vector3 c, Vector3 o, Vector3 n, Vector3 u, Vector3 v, float R, float H)
    {
        a -= o; b -= o; c -= o;
        float da = a.Dot(n), db = b.Dot(n), dc = c.Dot(n);
        if ((da > H && db > H && dc > H) || (da < -H && db < -H && dc < -H)) return false;
        var P = _simOilRigClearancePolyA; var Q = _chinookPolyB;
        P[0] = a; P[1] = b; P[2] = c;
        int np = SimOilRigClearanceClip(P, 3, Q, n, H);
        if (np == 0) return false;
        np = SimOilRigClearanceClip(Q, np, P, -n, H);
        if (np == 0) return false;
        float R2 = R * R;
        Span<float> xs = stackalloc float[10], ys = stackalloc float[10];
        for (int i = 0; i < np; i++) { xs[i] = P[i].Dot(u); ys[i] = P[i].Dot(v); if (xs[i] * xs[i] + ys[i] * ys[i] <= R2) return true; }
        int pos = 0, neg = 0;
        for (int i = 0; i < np; i++)
        {
            int j = (i + 1) % np;
            float ex = xs[j] - xs[i], ey = ys[j] - ys[i], l2 = ex * ex + ey * ey;
            float t = l2 < 1e-12f ? 0f : Math.Clamp(-(xs[i] * ex + ys[i] * ey) / l2, 0f, 1f);
            float cx = xs[i] + ex * t, cy = ys[i] + ey * t;
            if (cx * cx + cy * cy <= R2) return true;
            float cr = ex * -ys[i] - ey * -xs[i];
            if (cr > 1e-9f) pos++; else if (cr < -1e-9f) neg++;
        }
        return np >= 3 && (pos == 0 || neg == 0) && pos + neg > 0;
    }

    // ---------------------------------------------------------------- CH47 volume
    // The server CH47's physical colliders: ch47scientists.entity.prefab ▸ Server ▸ ch47_collider_world (layer 15
    // Vehicle_World; server-only, stripped from the client bundles). Unity space, prefab root: capsules (wheels, main
    // fuselage) and the convex MeshColliders' mesh bounds. The client prefab only has Vehicle_Detailed hit boxes (layer 13),
    // which collide with nothing in the world, and the blades have no collider at all.
    static readonly (string name, bool cap, NV c, System.Numerics.Quaternion q, NV half, float r)[] Ch47ServerHull =
    {
        ("main fuselage", true, new(0f, 2.390f, 0.870f), System.Numerics.Quaternion.Identity, new(1.35f, 1.35f, 6.5f), 1.35f),
        ("front left wheel", true, new(-1.609f, 0.819f, 2.240f), System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitX, -MathF.PI / 2f), new(0.3f, 0.3f, 0.75f), 0.3f),
        ("front right wheel", true, new(1.609f, 0.819f, 2.240f), System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitX, -MathF.PI / 2f), new(0.3f, 0.3f, 0.75f), 0.3f),
        ("rear wheel", true, new(1.610f, 1.170f, -4.590f), new System.Numerics.Quaternion(0.3504f, 0f, 0f, 0.9366f) * System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitX, -MathF.PI / 2f), new(0.3f, 0.3f, 0.75f), 0.3f),
        ("rear wheel", true, new(-1.610f, 1.170f, -4.590f), new System.Numerics.Quaternion(0.3504f, 0f, 0f, 0.9366f) * System.Numerics.Quaternion.CreateFromAxisAngle(NV.UnitX, -MathF.PI / 2f), new(0.3f, 0.3f, 0.75f), 0.3f),
        ("front engine", false, new(0.007f, 3.841f, 5.874f), System.Numerics.Quaternion.Identity, new(0.746f, 0.703f, 1.281f), 0f),
        ("rear engine", false, new(-0.002f, 4.468f, -5.201f), System.Numerics.Quaternion.Identity, new(0.741f, 1.440f, 2.502f), 0f),
        ("fuel pod", false, new(1.430f, 1.657f, -0.665f), System.Numerics.Quaternion.Identity, new(0.548f, 0.569f, 5.155f), 0f),
        ("fuel pod", false, new(-1.426f, 1.657f, -0.665f), System.Numerics.Quaternion.Identity, new(0.548f, 0.569f, 5.155f), 0f),
        ("turbine", false, new(-1.303f, 3.820f, -4.541f), System.Numerics.Quaternion.Identity, new(0.543f, 0.517f, 1.398f), 0f),
        ("turbine", false, new(1.305f, 3.820f, -4.541f), System.Numerics.Quaternion.Identity, new(0.541f, 0.515f, 1.398f), 0f),
        ("nose", false, new(0.005f, 2.319f, 6.497f), System.Numerics.Quaternion.Identity, new(1.349f, 1.218f, 0.989f), 0f),
        ("nose", false, new(0.005f, 1.843f, 7.837f), System.Numerics.Quaternion.Identity, new(0.969f, 0.619f, 0.351f), 0f),
    };

    // The server Rigidbody has m_ImplicitCom / m_ImplicitTensor: PhysX derives the centre of mass and inertia from the
    // colliders at uniform density (mass 500). The detailed hit meshes repeat the same shapes, so the world set gives
    // the distribution: centre of mass ≈ (0, 2.66, 0.23), roll inertia ≈ 1/3 of the entity-bounds box.
    void Ch47ServerMass()
    {
        double vt = 0; var cs = NV.Zero;
        var parts = Ch47ServerHull.Select(e => (e.c, e.cap, e.half, e.r, v: e.cap ? MathF.PI * e.r * e.r * (2f * e.half.Z - 2f * e.r) + 4f / 3f * MathF.PI * e.r * e.r * e.r : 8f * e.half.X * e.half.Y * e.half.Z)).ToList();
        foreach (var p in parts) { vt += p.v; cs += p.c * p.v; }
        var com = cs / (float)vt; var I = NV.Zero;
        foreach (var p in parts)
        {
            float m = Ch47Mass * p.v / (float)vt;
            var own = p.cap && p.r > 1f
                ? new NV(m * (3f * p.r * p.r + 4f * p.half.Z * p.half.Z) / 12f, m * (3f * p.r * p.r + 4f * p.half.Z * p.half.Z) / 12f, m * p.r * p.r / 2f)   // the fuselage capsule along Z
                : new NV(m / 3f * (p.half.Y * p.half.Y + p.half.Z * p.half.Z), m / 3f * (p.half.X * p.half.X + p.half.Z * p.half.Z), m / 3f * (p.half.X * p.half.X + p.half.Y * p.half.Y));
            var d = p.c - com;
            I += own + m * new NV(d.Y * d.Y + d.Z * d.Z, d.X * d.X + d.Z * d.Z, d.X * d.X + d.Y * d.Y);
        }
        Ch47Com = com; _chinookInertia = I;
        GD.Print($"[ch47col] server rigidbody: centre of mass {com.X:F2},{com.Y:F2},{com.Z:F2}, inertia {I.X:F0},{I.Y:F0},{I.Z:F0}");
    }

    void Ch47ColParts()
    {
        if (_simOilRigClearanceParts != null) return;
        _simOilRigClearanceParts = new List<ChinookPart>();
        var root = ResolveDataGo(Ch47Prefab);
        foreach (var (name, cap, c, q, half, r) in Ch47ServerHull)
            _simOilRigClearanceParts.Add(new ChinookPart { Name = name, Cap = cap, B = new Basis(G(q)), O = G(c), Half = new Vector3(half.X, half.Y, half.Z), R = r, Layer = 15 });
        // rotor discs: blade pivots of ch47Animator, radius / thickness from the blade meshes
        var anim = root != null ? FindMb(root, "ch47Animator") : null;
        var af = anim != null ? SimFields(anim) : null;
        Transform3D? Piv(string k) => af != null && PPtrOf<AssetStudio.Transform>(af[k], anim.assetsFile) is { } pp && pp.TryGet(out var t) ? SimXfOf(t) : null;
        var piv = new[] { Piv("frontRotorBlade"), Piv("rearRotorBlade") };
        var verts = new[] { new List<Vector3>(), new List<Vector3>() };
        if (anim != null && anim.m_GameObject.TryGet<GameObject>(out var ag))
            foreach (var bg in GoChildren(ag))
            {
                bg.EnsureLinks();
                // the real blades (LOD0); the *_blurred motion-blur discs are drawn ~45 % wider than the blades
                if (!bg.m_Name.StartsWith("propellor_") || bg.m_Name.Contains("blur") || (bg.m_Name.Contains("_LOD") && !bg.m_Name.EndsWith("LOD0"))) continue;
                if (bg.m_SkinnedMeshRenderer is not { } smr || !smr.m_Mesh.TryGet(out var bm)) continue;
                var am = GetSkinnedPose(bm, smr, bg.m_Transform);
                if (am == null) continue;
                var bx = SimRootXf(bg);
                int k = bg.m_Name.Contains("front") ? 0 : 1;
                foreach (var v in am.GetFaces()) verts[k].Add(bx * v);
            }
        var hull = _simOilRigClearanceParts.Aggregate(new Aabb(), (acc, p) => acc.Size == Vector3.Zero ? SimOilRigClearanceObbAabb(p.O, p.B, p.Half) : acc.Merge(SimOilRigClearanceObbAabb(p.O, p.B, p.Half)));
        for (int k = 0; k < 2; k++)
        {
            var px = piv[k] ?? new Transform3D(Basis.Identity, new Vector3(0f, hull.End.Y, k == 0 ? hull.Position.Z + 3f : hull.End.Z - 3f));
            var n = px.Basis.Y.Normalized(); var o = px.Origin;
            float R = 9.15f, H = 0.4f;
            if (verts[k].Count > 0)
            {
                float rr = 0f, amin = float.MaxValue, amax = float.MinValue;
                foreach (var v in verts[k]) { var d = v - o; float ax = d.Dot(n); rr = Mathf.Max(rr, (d - n * ax).Length()); amin = Mathf.Min(amin, ax); amax = Mathf.Max(amax, ax); }
                R = rr; o += n * ((amin + amax) * 0.5f); H = Mathf.Clamp((amax - amin) * 0.5f, 0.25f, 1.2f);
            }
            var u = n.Cross(Mathf.Abs(n.X) < 0.9f ? Vector3.Right : Vector3.Forward).Normalized();
            _simOilRigClearanceParts.Add(new ChinookPart { Name = k == 0 ? "front rotor" : "rear rotor", Disc = true, B = new Basis(u, n, u.Cross(n)), O = o, R = R, H = H });
        }
        _simOilRigClearanceReach = 0f;
        foreach (var p in _simOilRigClearanceParts) { p.Rad = p.Disc ? Mathf.Sqrt(p.R * p.R + p.H * p.H) : p.Half.Length(); _simOilRigClearanceReach = Mathf.Max(_simOilRigClearanceReach, p.O.Length() + p.Rad); }
        GD.Print($"[ch47col] CH47 volume: {string.Join(", ", _simOilRigClearanceParts.Select(p => p.Disc ? $"{p.Name} r={p.R:F2} h={p.H:F2} at {p.O.X:F1},{p.O.Y:F1},{-p.O.Z:F1}" : $"{p.Name} {(p.Cap ? $"capsule r{p.R:F2} l{p.Half.Z * 2:F1}" : $"{p.Half.X * 2:F1}x{p.Half.Y * 2:F1}x{p.Half.Z * 2:F1}")} at {p.O.X:F1},{p.O.Y:F1},{-p.O.Z:F1} layer {p.Layer}"))} reach={_simOilRigClearanceReach:F1}");
    }

    // One part of the CH47 (world basis pb, centre po, inflated by infl) against one collider.
    bool SimOilRigClearancePartHitsCol(ChinookWorld w, ChinookClearance c, ChinookPart p, Basis pb, Vector3 po, float infl, out Vector3 cp)
    {
        cp = po;
        bool inside = c.Kind switch
        {
            0 => Mathf.Abs((po - c.C).Dot(c.Ax.X)) <= c.Half.X && Mathf.Abs((po - c.C).Dot(c.Ax.Y)) <= c.Half.Y && Mathf.Abs((po - c.C).Dot(c.Ax.Z)) <= c.Half.Z,
            1 => po.DistanceTo(c.C) <= c.R,
            2 => SimOilRigClearanceSegDist(po, c.A, c.B) <= c.R,
            _ => false,
        };
        if (inside && !(c.RigOwn && SimOilRigClearanceInPad(w, po))) return true;
        SimOilRigClearanceTris(w, c);
        float pr = p.Rad + infl * 1.7321f;
        var q = new Aabb(po - Vector3.One * pr, Vector3.One * 2f * pr);
        if (!q.Intersects(c.Box)) return false;
        SimOilRigClearanceTriRange(w, c, q, _chinookTriBuf);
        var e = p.Half + Vector3.One * infl;
        foreach (int ti in _chinookTriBuf)
        {
            var t = w.Tris[ti];
            float rr = pr + t.R;
            if ((t.S - po).LengthSquared() > rr * rr) continue;
            bool hit;
            if (p.Disc) hit = SimOilRigClearanceTriDisc(t.A, t.B, t.C, po, pb.Y, pb.X, pb.Z, p.R + infl, p.H + infl);
            else if (p.Cap) { var ax = pb.Z * (p.Half.Z - p.R); hit = SimOilRigClearanceSegTriDist(po - ax, po + ax, t.A, t.B, t.C) <= p.R + infl; }
            else
            {
                Vector3 L(Vector3 x) { var d = x - po; return new Vector3(d.Dot(pb.X), d.Dot(pb.Y), d.Dot(pb.Z)); }
                hit = SimOilRigClearanceTriBox(L(t.A), L(t.B), L(t.C), e);
            }
            if (!hit) continue;
            var k = SimOilRigClearanceClosest(po, t.A, t.B, t.C);
            if (c.RigOwn && SimOilRigClearanceInPad(w, k)) continue;
            cp = k;
            return true;
        }
        return false;
    }

    static readonly Vector2[] SimOilRigClearanceRing16 = Enumerable.Range(0, 16).Select(i => new Vector2(Mathf.Cos(Mathf.Tau * i / 16), Mathf.Sin(Mathf.Tau * i / 16))).ToArray();

    // Any point of the part below the height map (beyond the map is open ocean).
    bool SimOilRigClearancePartTerrain(ChinookWorld w, ChinookPart p, Basis pb, Vector3 po, float infl, out Vector3 cp)
    {
        cp = default;
        if (po.Y - p.Rad - infl * 1.7321f > w.MaxTerrain) return false;
        bool Test(Vector3 x, out Vector3 at)
        {
            at = default;
            if (Mathf.Abs(x.X) > w.Half || Mathf.Abs(x.Z) > w.Half) return false;
            float th = SampleTerrain(x.X, x.Z);
            if (x.Y >= th) return false;
            at = new Vector3(x.X, th, x.Z);
            return true;
        }
        if (p.Disc)
        {
            float R = p.R + infl, H = p.H + infl;
            for (int s = -1; s <= 1; s += 2)
            {
                var c0 = po + pb.Y * (H * s);
                if (Test(c0, out cp)) return true;
                foreach (var d in SimOilRigClearanceRing16) { var dir = pb.X * d.X + pb.Z * d.Y; if (Test(c0 + dir * R, out cp) || Test(c0 + dir * (R * 0.55f), out cp)) return true; }
            }
            return false;
        }
        if (p.Cap)
        {
            var ax = pb.Z * (p.Half.Z - p.R);
            for (int i = 0; i <= 8; i++) { var c = po - ax + ax * (i / 4f); if (Test(c + Vector3.Down * (p.R + infl), out cp)) return true; }
            return false;
        }
        var e = p.Half + Vector3.One * infl;
        for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) for (int k = -1; k <= 1; k++)
            if (Test(po + pb.X * (e.X * i) + pb.Y * (e.Y * j) + pb.Z * (e.Z * k), out cp)) return true;
        return false;
    }

    // Hull boxes meet colliders on layers their own layer collides with; rotor discs (no collider, visual only) meet every solid collider.
    static bool SimOilRigClearanceMeets(ChinookPart p, ChinookClearance c) => !c.Trig && (p.Disc || SimOilRigClearanceCollides(p.Layer, c.Layer));

    bool SimOilRigClearanceAnyHit(ChinookWorld w, Transform3D xf, List<int> cands, float infl, out string what)
    {
        what = null;
        foreach (var p in _simOilRigClearanceParts)
        {
            var pb = xf.Basis * p.B; var po = xf * p.O;
            foreach (int ci in cands) if (SimOilRigClearanceMeets(p, w.Cols[ci]) && SimOilRigClearancePartHitsCol(w, w.Cols[ci], p, pb, po, infl, out _)) { what = SimOilRigClearanceColName(w.Cols[ci]); return true; }
            if (SimOilRigClearancePartTerrain(w, p, pb, po, infl, out _)) { what = "terrain"; return true; }
        }
        return false;
    }

    // ---------------------------------------------------------------- server sphere casts (Physics.SphereCast on the cast mask)
    bool SimOilRigClearanceSphereTouches(ChinookWorld w, ChinookClearance c, Vector3 o, float r)
    {
        if (!c.Box.Grow(r).HasPoint(o)) return false;
        switch (c.Kind)
        {
            case 0:
            {
                var d = o - c.C;
                var q = c.C + c.Ax.X * Mathf.Clamp(d.Dot(c.Ax.X), -c.Half.X, c.Half.X) + c.Ax.Y * Mathf.Clamp(d.Dot(c.Ax.Y), -c.Half.Y, c.Half.Y) + c.Ax.Z * Mathf.Clamp(d.Dot(c.Ax.Z), -c.Half.Z, c.Half.Z);
                return q.DistanceTo(o) <= r;
            }
            case 1: return o.DistanceTo(c.C) <= r + c.R;
            case 2: return SimOilRigClearanceSegDist(o, c.A, c.B) <= r + c.R;
        }
        SimOilRigClearanceTris(w, c);
        SimOilRigClearanceTriRange(w, c, new Aabb(o - Vector3.One * r, Vector3.One * 2f * r), _chinookTriBuf);
        foreach (int ti in _chinookTriBuf)
        {
            var t = w.Tris[ti];
            if ((t.S - o).Length() > r + t.R) continue;
            if (SimOilRigClearanceClosest(o, t.A, t.B, t.C).DistanceTo(o) <= r) return true;
        }
        return false;
    }

    static readonly (float f, Vector2 d)[] SimOilRigClearanceSphereFoot = new[] { (0f, Vector2.Zero) }
        .Concat(Enumerable.Range(0, 6).Select(i => (0.5f, new Vector2(Mathf.Cos(Mathf.Tau * i / 6), Mathf.Sin(Mathf.Tau * i / 6)))))
        .Concat(Enumerable.Range(0, 10).Select(i => (0.8f, new Vector2(Mathf.Cos(Mathf.Tau * (i + 0.5f) / 10), Mathf.Sin(Mathf.Tau * (i + 0.5f) / 10)))))
        .Concat(Enumerable.Range(0, 14).Select(i => (0.97f, new Vector2(Mathf.Cos(Mathf.Tau * i / 14), Mathf.Sin(Mathf.Tau * i / 14))))).ToArray();

    bool SimOilRigClearanceSphereTerrain(ChinookWorld w, Vector3 p, float r, out Vector3 hp)
    {
        hp = default;
        if (p.Y - r > w.MaxTerrain) return false;
        foreach (var (f, d) in SimOilRigClearanceSphereFoot)
        {
            float x = p.X + d.X * f * r, z = p.Z + d.Y * f * r;
            if (Mathf.Abs(x) > w.Half || Mathf.Abs(z) > w.Half) continue;
            float th = SampleTerrain(x, z);
            if (th >= p.Y - r * Mathf.Sqrt(1f - f * f)) { hp = new Vector3(x, th, z); return true; }
        }
        return false;
    }

    // First hit of a sphere (centre o, radius r) moved along unit d up to maxD; colliders / terrain the sphere already
    // overlaps at the start are not reported (PhysX). Returns the contact point.
    bool SimOilRigClearanceSphereCast(ChinookWorld w, Vector3 o, Vector3 d, float r, float maxD, out Vector3 hitP, out string what) => SimOilRigClearanceSphereCast(w, o, d, r, maxD, out hitP, out what, out _);
    bool SimOilRigClearanceSphereCast(ChinookWorld w, Vector3 o, Vector3 d, float r, float maxD, out Vector3 hitP, out string what, out int hitCol)
    {
        hitP = default; what = null;
        d = d.Normalized();
        var e = o + d * maxD;
        var q = new Aabb(o.Min(e) - Vector3.One * r, (o.Max(e) - o.Min(e)) + Vector3.One * 2f * r);
        SimOilRigClearanceCands(w, q, _chinookCastCand);
        _simOilRigClearanceSweep.Clear();
        foreach (int ci in _chinookCastCand)
        {
            var c = w.Cols[ci];
            if (((Ch47CastMask >> c.Layer) & 1) == 0 || SimOilRigClearanceSphereTouches(w, c, o, r)) continue;
            SimOilRigClearanceTris(w, c);
            SimOilRigClearanceTriRange(w, c, q, _chinookTriBuf);
            foreach (int ti in _chinookTriBuf)
            {
                var t = w.Tris[ti];
                var v = t.S - o; float s = v.Dot(d), rr = r + t.R, perp = v.LengthSquared() - s * s;
                if (perp > rr * rr) continue;
                float hw = Mathf.Sqrt(rr * rr - Mathf.Max(0f, perp));
                float lb = s - hw, ub = s + hw;
                if (ub < 0f || lb > maxD) continue;
                _simOilRigClearanceSweep.Add((Mathf.Max(lb, 0f), Mathf.Min(ub, maxD), ti, ci));
            }
        }
        _simOilRigClearanceSweep.Sort((x, y) => x.lb.CompareTo(y.lb));
        float best = maxD + 1e-3f; int bestCi = -1;
        foreach (var (lb, ub, ti, ci) in _simOilRigClearanceSweep)
        {
            if (lb >= best) break;
            var t = w.Tris[ti];
            if (SimOilRigClearanceSweepTri(t, o, d, r, lb, Mathf.Min(ub, best), out float toi, out var cp) && toi < best) { best = toi; hitP = cp; bestCi = ci; }
        }
        if (bestCi >= 0) what = SimOilRigClearanceColName(w.Cols[bestCi]);
        if (!SimOilRigClearanceSphereTerrain(w, o, r, out _))
        {
            float step = Mathf.Clamp(r * 0.2f, 0.5f, 2f), prev = 0f;
            for (float s = step; prev < Mathf.Min(best, maxD); s += step)
            {
                float ss = Mathf.Min(s, Mathf.Min(best, maxD));
                if (SimOilRigClearanceSphereTerrain(w, o + d * ss, r, out _))
                {
                    float lo = prev, hi = ss;
                    for (int i = 0; i < 10; i++) { float m = (lo + hi) * 0.5f; if (SimOilRigClearanceSphereTerrain(w, o + d * m, r, out _)) hi = m; else lo = m; }
                    if (hi < best && SimOilRigClearanceSphereTerrain(w, o + d * hi, r, out var tp)) { best = hi; hitP = tp; what = "terrain"; bestCi = -2; }
                    break;
                }
                prev = ss;
            }
        }
        hitCol = bestCi;
        return bestCi != -1;
    }

    // Time of impact of a moving sphere on one triangle in [s0, s1]: the distance is convex along the sweep, so a
    // golden-section search for its minimum and a bisection for the first contact.
    static bool SimOilRigClearanceSweepTri(ChinookTri t, Vector3 o, Vector3 d, float r, float s0, float s1, out float toi, out Vector3 cp)
    {
        toi = 0f; cp = default;
        float F(float s) { var p = o + d * s; return SimOilRigClearanceClosest(p, t.A, t.B, t.C).DistanceTo(p) - r; }
        if (F(s0) <= 0f) { toi = s0; cp = SimOilRigClearanceClosest(o + d * s0, t.A, t.B, t.C); return true; }
        const float G = 0.618034f;
        float a = s0, b = s1, x1 = b - G * (b - a), x2 = a + G * (b - a), f1 = F(x1), f2 = F(x2);
        for (int i = 0; i < 18 && b - a > 0.02f; i++)
        {
            if (f1 < f2) { b = x2; x2 = x1; f2 = f1; x1 = b - G * (b - a); f1 = F(x1); }
            else { a = x1; x1 = x2; f1 = f2; x2 = a + G * (b - a); f2 = F(x2); }
            if (f1 <= 0f || f2 <= 0f) break;
        }
        float sm = f1 <= f2 ? x1 : x2;
        if (Mathf.Min(f1, f2) > 0f) { float fe = F(s1); if (fe > 0f) return false; sm = s1; }
        float lo = s0, hi = sm;
        for (int i = 0; i < 14 && hi - lo > 0.01f; i++) { float m = (lo + hi) * 0.5f; if (F(m) <= 0f) hi = m; else lo = m; }
        toi = hi; cp = SimOilRigClearanceClosest(o + d * hi, t.A, t.B, t.C);
        return true;
    }

    static void SimOilRigClearanceAvoid(Ch47ColRun run, string what, Vector3 at, int phase)
    {
        if (run == null) return;
        if (run.Avoid.TryGetValue(what, out var a)) run.Avoid[what] = (a.n + 1, a.at, a.phase);
        else { run.Avoid[what] = (1, at, phase); run.Dirty = true; }
    }

    // ---------------------------------------------------------------- SimCh47 hooks
    // Ch47Start: a fresh run with the collision world around the landing zone's rig.
    void Ch47ColBegin(Ch47Sim h, RigCrate lzc)
    {
        Ch47ColParts();
        var t0 = Time.GetTicksUsec();
        var run = new Ch47ColRun { W = _simOilRigClearanceAuxNext && _simOilRigClearanceDirMain != null ? _simOilRigClearanceDirMain.W : Ch47ColWorld(lzc?.Ins, lzc != null ? lzc.LzG : G(h.Lz)), Check = _simOilRigClearanceOptCol, StopFirst = _chinookOptStopFirst, Margin = _simOilRigClearanceOptMargin,
            Rig = lzc?.Ins != null ? System.IO.Path.GetFileNameWithoutExtension(InstPath(lzc.Ins)) : "oil rig" };
        run.Ms = (Time.GetTicksUsec() - t0) / 1000.0;
        run.DirDeg = Mathf.PosMod(Mathf.RadToDeg(MathF.Atan2(h.MoveTarget.X - h.Lz.X, h.MoveTarget.Z - h.Lz.Z)), 360f);   // spawn side seen from the zone
        h.Col = run;
        if (_simOilRigClearanceAuxNext) { run.Aux = true; return; }
        _simOilRigClearanceLast = run;
        Ch47ColVizFree();
        Ch47ColUiRefresh();
        GD.Print($"[ch47col] world: {run.W.Cols.Count} colliders near the map, built in {run.Ms:F0} ms; check={run.Check} stopFirst={run.StopFirst} margin={run.Margin:F1}");
    }

    // CalculateOverrideAltitude's altitude protection on the collision world; false = no world (height-map fallback).
    bool Ch47AltProtect(Ch47Sim h, NV root, NV fwd, NV up, ref float alt)
    {
        var w = h.Col?.W;
        if (w == null) return false;
        var vd = h.V.Length() < 0.1f ? fwd : SimNorm(h.V);
        var nd = SimNorm(NV.Cross(NV.Cross(up, vd), NV.UnitY) + new NV(0f, -0.3f, 0f));
        if (SimOilRigClearanceSphereCast(w, G(root - nd * 20f), G(nd), 20f, 75f, out var p1, out _) && SimOilRigClearanceSphereCast(w, p1 + Vector3.Up * 200f, Vector3.Down, 20f, 200f, out var p2, out var what2))
        {
            float na = p2.Y + h.HoverHeight;
            if (na > alt + 0.5f) SimOilRigClearanceAvoid(h.Col, $"altitude protection climbs over {what2}", p2, SimOilRigClearancePhaseOf(h));
            alt = na;
        }
        return true;
    }

    // LandState: 15–100 m out, a 15 m sphere cast towards the zone; on a hit the move target goes 50 m sideways.
    void Ch47LandDetour(Ch47Sim h, NV root, float num)
    {
        var w = h.Col?.W;
        if (w == null || !(num < 100f && num > 15f)) return;
        var dir = SimDir2D(h.Lz, root);
        if (!SimOilRigClearanceSphereCast(w, G(root), G(dir), 15f, num, out var hp, out var what, out int hc)) return;
        h.MoveTarget = U(hp) + NV.Cross(dir, NV.UnitY) * 50f;
        SimOilRigClearanceAvoid(h.Col, $"landing detour around {what}", hp, 1);
        var dt = h.Col.Detours;
        dt[hc] = dt.TryGetValue(hc, out var e) ? (e.n + 1, e.at, e.pose, e.along, e.time) : (1, hp, Ch47Xf(h), h.Col.Along, h.Time);
    }

    static int SimOilRigClearancePhaseOf(Ch47Sim h) => h.State >= 1 ? 2 : h.FirstLanded >= 0f || SimDist2D(h.Root, h.Lz) <= ChinookPhaseLand ? 1 : 0;

    // After each server step: hull + rotor discs against the world and the terrain.
    void Ch47ColStep(Ch47Sim h)
    {
        var run = h.Col;
        if (run == null || run.W == null || h.State >= 2 || run.Finished) return;
        var xf = Ch47Xf(h); var com = xf * G(Ch47Com);
        if (run.HasLast) run.Along += com.DistanceTo(run.Last);
        run.Last = com; run.HasLast = true;
        int ph = SimOilRigClearancePhaseOf(h);
        if (h.FirstLanded >= 0f && run.LandedAt < 0f) run.LandedAt = run.Along;
        if (ph == 2 && (Mathf.Abs(com.X) > run.W.Half + 150f || Mathf.Abs(com.Z) > run.W.Half + 150f) && !run.PastMap)
        {
            run.PastMap = true;
            if (!run.Headless) Ch47ColFinish(h, true);
            return;
        }
        if (!run.Check || run.Halt) return;
        var t0 = Time.GetTicksUsec();
        run.Steps++;
        float reach = _simOilRigClearanceReach + Mathf.Max(run.Margin, ChinookProbe) * 1.7321f + 1f;
        SimOilRigClearanceCands(run.W, new Aabb(com - Vector3.One * reach, Vector3.One * 2f * reach), _simOilRigClearanceCand);
        string hitName = null; int hitSev = 9; float speed = h.V.Length();
        if (h.FirstLanded >= 0f && run.LandYawErr < 0f) { var hf = Rot(h.Q, NV.UnitZ); hf.Y = 0f; run.LandYawErr = SimAngle(hf, h.LzFwd); }
        foreach (var p in _simOilRigClearanceParts)
        {
            var pb = xf.Basis * p.B; var po = xf * p.O;
            // real contact (no margin) is what the server's physics has: hull ≥ 7 m/s crash, slower bump; blades only clip.
            // Inside the safety margin without contact is a near miss.
            int sev = p.Disc ? 2 : speed >= SimOilRigClearanceDamageSpeed ? 0 : 1;
            bool near = !p.Disc && run.Margin > 0f;
            foreach (int ci in _simOilRigClearanceCand)
            {
                var c = run.W.Cols[ci];
                if (!SimOilRigClearanceMeets(p, c)) continue;
                int sv = SimOilRigClearancePartHitsCol(run.W, c, p, pb, po, 0f, out var cp) ? sev : near && SimOilRigClearancePartHitsCol(run.W, c, p, pb, po, run.Margin, out cp) ? 3 : -1;
                if (sv >= 0) { hitName = SimOilRigClearanceColName(c); hitSev = Math.Min(hitSev, sv); SimOilRigClearanceRecord(run, h, c.Ins, hitName, c.Host, false, cp, ph, p.Name, xf, c.Box, sv, speed); }
            }
            int tv = SimOilRigClearancePartTerrain(run.W, p, pb, po, 0f, out var tp) ? sev : near && SimOilRigClearancePartTerrain(run.W, p, pb, po, run.Margin, out tp) ? 3 : -1;
            if (tv >= 0) { hitName = "terrain"; hitSev = Math.Min(hitSev, tv); SimOilRigClearanceRecord(run, h, null, "Terrain", null, true, tp, ph, p.Name, xf, null, tv, speed); }
        }
        if (h.Time >= run.NextSample || hitName != null)
        {
            run.NextSample = h.Time + 0.25f;
            float clr; string what = hitName;
            if (hitName != null) clr = 0f;
            else if (!SimOilRigClearanceAnyHit(run.W, xf, _simOilRigClearanceCand, ChinookProbe, out what)) clr = ChinookProbe;
            else
            {
                float lo = run.Margin, hi = ChinookProbe;
                for (int i = 0; i < 4; i++) { float m = (lo + hi) * 0.5f; if (SimOilRigClearanceAnyHit(run.W, xf, _simOilRigClearanceCand, m, out var wm)) { hi = m; what = wm; } else lo = m; }
                clr = hi;
            }
            run.Path.Add(new ChinookSample { P = com, Right = xf.Basis.X, Clear = clr, Phase = ph, Hit = hitSev });
            if (clr < run.MinClear || (clr == run.MinClear && hitName != null)) { run.MinClear = clr; run.MinWhat = what ?? ""; run.MinPhase = ph; run.MinAt = com; }
        }
        run.Ms += (Time.GetTicksUsec() - t0) / 1000.0;
    }

    void SimOilRigClearanceRecord(Ch47ColRun run, Ch47Sim h, Inst ins, string name, Node3D host, bool terrain, Vector3 cp, int ph, string part, Transform3D pose, Aabb? box, int sev, float speed)
    {
        object key = ins != null ? ins : terrain ? "terrain" : host != null ? host : name;
        if (!run.ByKey.TryGetValue(key, out var r)) { r = new ChinookHit { Ins = ins, Name = name, Terrain = terrain, Part = part, LastStep = -1 }; run.ByKey[key] = r; run.Hits.Add(r); }
        if (sev < r.Sev)
        {   // the most severe contact with this obstacle is the one shown
            r.Sev = sev; r.Point = cp; r.Along = run.Along; r.Time = h.Time; r.Phase = ph; r.Pose = pose; r.Speed = speed; run.Dirty = true;
            if (run.StopFirst && sev == 0) run.Halt = true;
            if (!run.Aux) GD.Print($"[ch47col] {SimOilRigClearanceSevNames[sev].ToUpperInvariant()} {name} ({part}, {SimOilRigClearancePhaseNames[ph]}, {speed:F1} m/s) at {cp.X:F1},{cp.Y:F1},{-cp.Z:F1}, {run.Along:F0} m along the path, t={h.Time:F1}s");
        }
        r.PhaseMask |= 1 << ph;
        if (r.LastStep != run.Steps) { r.Samples++; r.LastStep = run.Steps; }
        string bit = SimOilRigClearanceHostName(host, ins);
        if (box is Aabb bb && r.Boxes.Count < 12 && !r.Boxes.Contains(bb)) r.Boxes.Add(bb);
        if (bit != null && r.Bits.Count < 4 && !r.Bits.Contains(bit)) r.Bits.Add(bit);
        if (!r.Part.Contains(part) && r.Part.Length < 40) r.Part += ", " + part;
    }

    // Ch47Tick loop guard: halted at the first hit → stop the live simulation there.
    bool Ch47ColHalt(Ch47Sim h) => h.Col != null && h.Col.Halt;

    void Ch47ColEnd(Ch47Sim h, string why)
    {
        if (h?.Col == null || h.Col.Finished) return;
        Ch47ColFinish(h, h.Col.Halt || h.Col.PastMap || why.StartsWith("finished"));
    }

    void Ch47ColFinish(Ch47Sim h, bool complete)
    {
        var run = h.Col;
        if (run == null || run.Finished) return;
        run.Finished = true; run.Complete = complete; run.EndTime = h.Time;
        bool landed = h.FirstLanded >= 0f;
        bool neverLanded = complete && !landed && run.Check && !run.Halt;
        if (neverLanded)
            // never reached the pad: what the landing detour kept steering around blocks the pad (listed / selectable)
            foreach (var (ci, d) in run.Detours.OrderByDescending(x => x.Value.n).Take(3))
            {
                if (d.n < run.Detours.Values.Max(x => x.n) / 4) continue;   // the rig's own detours on the way in are normal
                var col = ci >= 0 ? run.W.Cols[ci] : null;
                object key = col?.Ins != null ? col.Ins : col != null ? col.Host : "terrain";
                if (run.ByKey.TryGetValue(key, out var old) && old.Sev == 0) continue;
                var r = old ?? new ChinookHit { Ins = col?.Ins, Name = col != null ? SimOilRigClearanceColName(col) : "Terrain", Terrain = col == null };
                r.Point = d.at; r.Along = d.along; r.Time = d.time; r.Phase = 1; r.PhaseMask |= 2; r.Part = $"landing detour ×{d.n}"; r.Pose = d.pose; r.Samples = d.n; r.Sev = 0;
                if (SimOilRigClearanceHostName(col?.Host, col?.Ins) is string hn && !r.Bits.Contains(hn)) r.Bits.Add(hn);
                if (col != null) r.Boxes.Add(col.Box);
                if (old == null) { run.ByKey[key] = r; run.Hits.Add(r); }
            }
        var crashes = run.Hits.Where(x => x.Sev == 0).OrderBy(x => x.Along).ToList();
        var warns = run.Hits.Where(x => x.Sev > 0).OrderBy(x => x.Sev).ThenBy(x => x.Along).ToList();
        string wtxt = warns.Count > 0 ? $" — ⚠ {warns.Count} warning{(warns.Count == 1 ? "" : "s")}: " + string.Join("; ", warns.Take(3).Select(SimOilRigClearanceWarnText)) : "";
        if (neverLanded)
        {
            run.Clear = false;
            var first = crashes.Where(x => x.Part.StartsWith("landing detour")).OrderByDescending(x => x.Samples).FirstOrDefault();
            run.Verdict = "✗ Blocked: the CH47 never reached the landing pad" + (first != null ? $" — the server's landing detour keeps steering around {first.Name}{(first.Bits.Count > 0 ? $" ({first.Bits[0]})" : "")}" : "")
                + (crashes.Count(x => !x.Part.StartsWith("landing detour")) is int n && n > 0 ? $"; {n} crash(es) on the way" : "");
        }
        else if (crashes.Count > 0)
        {
            run.Clear = false;
            var f = crashes[0];
            run.Verdict = $"✗ Blocked: the CH47 crashes into {f.Name}{(f.Bits.Count > 0 ? $" ({f.Bits[0]})" : "")} ({SimOilRigClearancePhaseNames[f.Phase]}, {f.Along:0} m along the path, {f.Part} at {f.Speed:0} m/s)" + (crashes.Count > 1 ? $" and {crashes.Count - 1} more" : "") + wtxt;
        }
        else if (!run.Check) { run.Clear = landed; run.Verdict = landed ? "Collision check off: the CH47 landed (collisions not checked)" : "Collision check off: the CH47 did not land"; }
        else if (complete)
        {
            run.Clear = true;
            run.Verdict = "✓ Clear: no crash on the approach, landing or departure" + (warns.Count > 0 ? wtxt : run.MinClear < ChinookProbe ? $" (tightest {run.MinClear:0.0} m from {run.MinWhat}, {SimOilRigClearancePhaseNames[run.MinPhase]})" : "");
        }
        else { run.Clear = false; run.Verdict = $"Check incomplete (stopped at {SimClock(h.Time)}): no crash so far" + wtxt; }
        if (run.Aux) return;
        GD.Print($"[ch47col] {run.Verdict} | from {SimOilRigClearanceCompassOf(run.DirDeg)}, landing heading error {run.LandYawErr:F1}°, steps {run.Steps}, {run.Ms:F0} ms, {run.Path.Count} samples, avoid: {string.Join("; ", run.Avoid.Select(a => $"{a.Key} ×{a.Value.n}"))}");
        if (complete || run.Hits.Count > 0)
            Notify($"CH47 clearance ({run.Rig}): {run.Verdict}", run.Clear ? LogNotice : LogWarn, run.Clear ? warns.Count > 0 ? new Color(1f, 0.7f, 0.25f) : new Color(0.45f, 0.85f, 0.5f) : new Color(0.95f, 0.38f, 0.32f));
        Ch47ColViz(run);
        Ch47ColUiRefresh();
    }

    string SimOilRigClearanceWarnText(ChinookHit x) => x.Sev == 3
        ? $"passes within {_simOilRigClearanceLast?.Margin ?? _simOilRigClearanceOptMargin:0.#} m of {x.Name}{(x.Bits.Count > 0 ? $" ({x.Bits[0]})" : "")} ({SimOilRigClearancePhaseNames[x.Phase]}; inside the safety margin, no contact)"
        : x.Sev == 1
        ? $"hull touches {x.Name}{(x.Bits.Count > 0 ? $" ({x.Bits[0]})" : "")} at {x.Speed:0.0} m/s ({SimOilRigClearancePhaseNames[x.Phase]}; no damage below 7 m/s, the CH47 is pushed off)"
        : $"rotor blades pass through {x.Name}{(x.Bits.Count > 0 ? $" ({x.Bits[0]})" : "")} ({SimOilRigClearancePhaseNames[x.Phase]}; the blades have no collider, it only looks wrong)";

    // ---------------------------------------------------------------- check only (headless, time-sliced)
    string Ch47ColCheckNearest()
    {
        _rigCratesOn = true; _rigScanT = 0; RigCratesTick(0f);
        var c = _rigCrates.Values.OrderBy(k => _cam != null ? k.Xf.Origin.DistanceTo(_cam.GlobalPosition) : 0f).FirstOrDefault();
        if (c == null) { Ch47ColSay("No oil rig on this map.", false); return "no oil rig"; }
        return Ch47ColCheckStart(c, false);
    }

    string Ch47ColCheckStart(RigCrate crate, bool sync)
    {
        if (_ch47 != null) Ch47Stop("replaced by a clearance check");
        _simOilRigClearanceCheck = null; _simOilRigClearanceDirQueue.Clear(); _simOilRigClearanceDirMain = null;
        Ch47Start(crate, false);
        var h = _ch47; _ch47 = null;
        Ch47UiRefresh();
        if (h?.Col == null) return "FAIL no run";
        h.Col.Headless = true;
        h.Col.Check = true;
        _simOilRigClearanceCheck = h;
        if (_chinookOptDirs) { _simOilRigClearanceDirCrate = crate; _simOilRigClearanceDirMain = h.Col; for (int i = 0; i < 8; i++) _simOilRigClearanceDirQueue.Enqueue(i * 45f); }
        if (sync) { while (_simOilRigClearanceCheck != null) Ch47ColCheckRun(_simOilRigClearanceCheck, 1e9); return h.Col.Verdict; }
        Ch47ColSay("Checking clearance…", false);
        return "ok checking";
    }

    // Steps a headless check for up to budgetMs; true when it (and any direction sweep) is done.
    bool Ch47ColCheckRun(Ch47Sim h, double budgetMs)
    {
        var run = h.Col;
        var t0 = Time.GetTicksUsec();
        while ((Time.GetTicksUsec() - t0) / 1000.0 < budgetMs)
        {
            Ch47Step(h, SimStep, false);
            bool landFail = h.FirstLanded < 0f && h.Time > 420f;
            if (run.Halt || run.PastMap || h.State >= 2 || h.Bad || landFail || h.Time > 1200f)
            {
                _simOilRigClearanceCheck = null;
                Ch47ColFinish(h, true);
                if (run.Aux && _simOilRigClearanceDirMain != null) _simOilRigClearanceDirMain.Dirs.Add((run.DirDeg, run.Clear, run.Verdict));
                if (_simOilRigClearanceDirQueue.Count > 0 && _simOilRigClearanceDirMain != null) { SimOilRigClearanceStartAux(); return false; }
                if (_simOilRigClearanceDirMain != null) SimOilRigClearanceDirsDone(_simOilRigClearanceDirMain);
                return true;
            }
        }
        if (run.Aux) Ch47ColSay($"Testing other approach directions… {(_simOilRigClearanceDirMain?.Dirs.Count ?? 0) + 1}/8 (from {SimOilRigClearanceCompassOf(run.DirDeg)})", false);
        else Ch47ColSay($"Checking clearance… {SimOilRigClearancePhaseNames[SimOilRigClearancePhaseOf(h)]}, {run.Along:0} m along the path, {run.Hits.Count} contact(s)", false);
        return false;
    }

    void SimOilRigClearanceStartAux()
    {
        float deg = _simOilRigClearanceDirQueue.Dequeue(), rad = Mathf.DegToRad(deg);
        _chinookDirOverride = new NV(MathF.Sin(rad), 0f, MathF.Cos(rad)); _simOilRigClearanceAuxNext = true;
        try { Ch47Start(_simOilRigClearanceDirCrate, false); }
        finally { _chinookDirOverride = null; _simOilRigClearanceAuxNext = false; }
        var h = _ch47; _ch47 = null;
        Ch47UiRefresh();
        if (h?.Col == null) { _simOilRigClearanceDirQueue.Clear(); return; }
        h.Col.Headless = true; h.Col.Check = true;
        _simOilRigClearanceCheck = h;
    }

    void SimOilRigClearanceDirsDone(Ch47ColRun m)
    {
        _simOilRigClearanceDirMain = null;
        int ok = m.Dirs.Count(d => d.clear);
        var bad = m.Dirs.Where(d => !d.clear).Select(d => SimOilRigClearanceCompassOf(d.deg)).ToList();
        m.DirSummary = $"Approach from any direction: clear from {ok} of {m.Dirs.Count}" + (bad.Count > 0 ? $", blocked from {string.Join(", ", bad)}" : "") + $" (this map: from {SimOilRigClearanceCompassOf(m.DirDeg)}, {(m.Clear ? "clear" : "blocked")})";
        GD.Print($"[ch47col] {m.DirSummary}");
        if (m == _simOilRigClearanceLast) { Notify($"CH47 clearance ({m.Rig}): {m.DirSummary}", ok == m.Dirs.Count ? LogNotice : LogWarn); Ch47ColUiRefresh(); }
    }

    // SimTick hook: time-sliced checks; live results / path refresh.
    void Ch47ColTick(float dt)
    {
        if (_simOilRigClearanceCheck != null) Ch47ColCheckRun(_simOilRigClearanceCheck, 50.0);
        Ch47CheckButton16();   // CancelButtons.cs
        var run = _ch47?.Col;
        if (run != null && !run.Finished && (run.Dirty || Time.GetTicksMsec() / 1000.0 > _simOilRigClearanceVizT))
        {
            _simOilRigClearanceVizT = Time.GetTicksMsec() / 1000.0 + 0.5;
            if (run.Dirty) { run.Dirty = false; Ch47ColUiRefresh(); }
            Ch47ColViz(run);
        }
    }

    void Ch47ColClear()
    {
        _simOilRigClearanceCheck = null; _simOilRigClearanceLast = null; _simOilRigClearanceDirQueue.Clear(); _simOilRigClearanceDirMain = null;
        Ch47ColVizFree();
        Ch47ColUiRefresh();
    }

    // ---------------------------------------------------------------- UI (in the CH47 window)
    void Ch47ColUi(VBoxContainer box)
    {
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 8);
        _simOilRigClearanceUiCol = new CheckBox { Text = "Check collisions", ButtonPressed = _simOilRigClearanceOptCol, FocusMode = Control.FocusModeEnum.None, TooltipText = "Test the CH47's hull and rotor discs against the terrain and every placed prefab's colliders along its whole flight" };
        _simOilRigClearanceUiCol.Toggled += on => _simOilRigClearanceOptCol = on;
        _chinookUiStop = new CheckBox { Text = "Stop at first hit", ButtonPressed = _chinookOptStopFirst, FocusMode = Control.FocusModeEnum.None, TooltipText = "Stop the fly-through where the CH47 first touches something (off: fly the whole path and list every obstacle)" };
        _chinookUiStop.Toggled += on => _chinookOptStopFirst = on;
        row.AddChild(_simOilRigClearanceUiCol); row.AddChild(_chinookUiStop);
        box.AddChild(row);
        _simOilRigClearanceUiDirs = new CheckBox { Text = "Check clearance only: also test 8 approach directions", ButtonPressed = _chinookOptDirs, FocusMode = Control.FocusModeEnum.None,
            TooltipText = "The server's CH47 always comes in from the map-centre side of the rig. Also fly it in from N, NE, E … to see which placements / rotations of the rig work" };
        _simOilRigClearanceUiDirs.Toggled += on => _chinookOptDirs = on;
        box.AddChild(_simOilRigClearanceUiDirs);
        var row2 = new HBoxContainer(); row2.AddThemeConstantOverride("separation", 8);
        row2.AddChild(new Label { Text = "Safety margin" });
        _simOilRigClearanceUiMargin = new SpinBox { MinValue = 0, MaxValue = 10, Step = 0.5, Value = _simOilRigClearanceOptMargin, Suffix = "m", CustomMinimumSize = new Vector2(96, 0), TooltipText = "Extra space the CH47 must keep from anything (0 = only real contact counts)" };
        _simOilRigClearanceUiMargin.ValueChanged += v => _simOilRigClearanceOptMargin = (float)v;
        row2.AddChild(_simOilRigClearanceUiMargin);
        box.AddChild(row2);
        var row3 = new HBoxContainer(); row3.AddThemeConstantOverride("separation", 8);
        var chk = new Button { Text = "Check clearance only", FocusMode = Control.FocusModeEnum.None, TooltipText = "Run the whole assault instantly without the animation and show what is in the way" };
        chk.Pressed += () => { if (_simOilRigClearanceCheck != null || _simOilRigClearanceDirQueue.Count > 0) Ch47CheckCancel16(); else Ch47ColCheckNearest(); };   // CancelButtons.cs
        _chinookUiChk = chk;
        _simOilRigClearanceUiSel = new Button { Text = "Select blockers", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Select every prefab the CH47 hits, to move or delete them" };
        _simOilRigClearanceUiSel.Pressed += () => Ch47ColSelect();
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Remove the flight path and the markers" };
        clr.Pressed += Ch47ColClear;
        row3.AddChild(chk); row3.AddChild(_simOilRigClearanceUiSel); row3.AddChild(clr);
        box.AddChild(row3);
        _simOilRigClearanceUiVerdict = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _simOilRigClearanceUiVerdict.AddThemeFontSizeOverride("font_size", 15);
        box.AddChild(_simOilRigClearanceUiVerdict);
        _simOilRigClearanceUiList = new ItemList { AutoHeight = true, CustomMinimumSize = new Vector2(360, 0), FocusMode = Control.FocusModeEnum.None, Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _simOilRigClearanceUiList.ItemSelected += i => Ch47ColPick((int)i);
        box.AddChild(_simOilRigClearanceUiList);
        Ch47ColUiRefresh();
    }

    void Ch47ColSay(string s, bool? ok)
    {
        if (_simOilRigClearanceUiVerdict == null || !GodotObject.IsInstanceValid(_simOilRigClearanceUiVerdict)) return;
        _simOilRigClearanceUiVerdict.Text = s;
        _simOilRigClearanceUiVerdict.AddThemeColorOverride("font_color", ok == true ? new Color(0.5f, 0.9f, 0.55f) : ok == false && s.StartsWith("✗") ? new Color(1f, 0.45f, 0.4f) : new Color(0.9f, 0.92f, 0.95f));
    }

    void Ch47ColUiRefresh()
    {
        if (_simOilRigClearanceUiList == null || !GodotObject.IsInstanceValid(_simOilRigClearanceUiList)) return;
        var run = _simOilRigClearanceLast;
        _simOilRigClearanceUiList.Clear(); _simOilRigClearanceUiRows.Clear();
        if (run == null) { Ch47ColSay("", null); _simOilRigClearanceUiList.Visible = false; _simOilRigClearanceUiSel.Disabled = true; return; }
        Ch47ColSay(run.Finished ? run.Verdict : run.Crashes > 0 ? $"✗ {run.Crashes} crash(es) so far" : run.Hits.Count > 0 ? $"⚠ {run.Hits.Count} warning(s) so far" : run.Check ? "Checking collisions while the CH47 flies…" : "", run.Finished ? run.Clear : null);
        if (run.DirSummary.Length > 0)
        {
            int i = _simOilRigClearanceUiList.AddItem(run.DirSummary);
            _simOilRigClearanceUiList.SetItemTooltip(i, string.Join("\n", run.Dirs.Select(d => $"from {SimOilRigClearanceCompassOf(d.deg)}: {d.why}")));
            _simOilRigClearanceUiList.SetItemCustomFgColor(i, run.Dirs.All(d => d.clear) ? new Color(0.5f, 0.9f, 0.55f) : new Color(1f, 0.7f, 0.3f));
            _simOilRigClearanceUiRows.Add(new ChinookHit { Name = run.Rig, Point = run.W.Lz + Vector3.Up * 20f, Terrain = true });
        }
        foreach (var r in run.Hits.OrderBy(x => x.Sev).ThenBy(x => x.Along))
        {
            string ph = string.Join("+", Enumerable.Range(0, 3).Where(i => (r.PhaseMask >> i & 1) != 0).Select(i => SimOilRigClearancePhaseNames[i]));
            string bits = r.Bits.Count > 0 ? $" ({string.Join(", ", r.Bits)})" : "";
            string tag = r.Sev == 0 ? "✗" : r.Sev == 1 ? "⚠ bump:" : r.Sev == 2 ? "⚠ rotor:" : "⚠ near:";
            int i = _simOilRigClearanceUiList.AddItem($"{tag} {r.Name}{bits} · {ph} · {r.Along:0} m · {r.Part}");
            _simOilRigClearanceUiList.SetItemTooltip(i, $"{r.Name}{bits}\n{(r.Sev == 0 ? r.Part.StartsWith("landing detour") ? "Keeps the server's landing detour from reaching the pad" : $"The CH47's {r.Part} crashes into it at {r.Speed:0.0} m/s (impact damage above 7 m/s)" : SimOilRigClearanceWarnText(r))}\nduring the {ph} ({r.Along:0} m along the flight path, {SimClock(r.Time)} after the call)\nat {r.Point.X:0}, {r.Point.Y:0}, {-r.Point.Z:0}{(r.Ins != null ? "\nClick to select it and look at it" : "")}");
            _simOilRigClearanceUiList.SetItemCustomFgColor(i, SimOilRigClearanceSevColor(r.Sev).Lightened(0.25f));
            _simOilRigClearanceUiRows.Add(r);
        }
        foreach (var a in run.Avoid.OrderBy(x => x.Value.phase))
        {
            int i = _simOilRigClearanceUiList.AddItem($"↻ server {a.Key} ({SimOilRigClearancePhaseNames[a.Value.phase]})");
            _simOilRigClearanceUiList.SetItemTooltip(i, $"The server CH47 avoids this by itself: {a.Key}\nat {a.Value.at.X:0}, {a.Value.at.Y:0}, {-a.Value.at.Z:0}");
            _simOilRigClearanceUiList.SetItemCustomFgColor(i, new Color(0.65f, 0.8f, 1f));
            _simOilRigClearanceUiRows.Add(new ChinookHit { Name = a.Key, Point = a.Value.at, Terrain = true });
        }
        if (run.Finished && run.Hits.Count == 0 && run.MinClear < ChinookProbe)
        {
            int i = _simOilRigClearanceUiList.AddItem($"Tightest spot: {run.MinClear:0.0} m from {run.MinWhat} ({SimOilRigClearancePhaseNames[run.MinPhase]})");
            _simOilRigClearanceUiList.SetItemCustomFgColor(i, new Color(1f, 0.85f, 0.45f));
            _simOilRigClearanceUiRows.Add(new ChinookHit { Name = run.MinWhat, Point = run.MinAt, Terrain = true });
        }
        _simOilRigClearanceUiList.Visible = _simOilRigClearanceUiList.ItemCount > 0;
        _simOilRigClearanceUiSel.Disabled = !run.Hits.Any(r => InstAlive(r.Ins));
    }

    void Ch47ColPick(int i)
    {
        if (i < 0 || i >= _simOilRigClearanceUiRows.Count) return;
        var r = _simOilRigClearanceUiRows[i];
        if (InstAlive(r.Ins) && !SelBlocked(r.Ins)) Select(r.Ins);
        FocusEntity(r.Point, 45f);
    }

    int Ch47ColSelect()
    {
        var list = _simOilRigClearanceLast?.Hits.Where(r => InstAlive(r.Ins) && r.Ins.Node.IsInsideTree() && !SelBlocked(r.Ins) && !EntProxySet.Contains(r.Ins)).Select(r => r.Ins).Distinct().ToList() ?? new List<Inst>();
        if (list.Count == 0) return 0;
        _selection.Clear();
        _selection.AddRange(list);
        SetPrimaryBox(list[0]);
        GD.Print($"[ch47col] selected {list.Count} blocker(s): {string.Join(", ", list.Select(x => System.IO.Path.GetFileNameWithoutExtension(InstPath(x))))}");
        return list.Count;
    }

    // ---------------------------------------------------------------- visuals
    void Ch47ColVizFree() { SimFree(_simOilRigClearanceViz); _simOilRigClearanceViz = null; }

    static StandardMaterial3D SimOilRigClearanceMat(bool noDepth, float alpha = 1f) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, NoDepthTest = noDepth,
        Transparency = alpha < 1f ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled, AlbedoColor = new Color(1, 1, 1, alpha),
    };

    static Color SimOilRigClearanceSevColor(int sev) => sev == 0 ? new Color(1f, 0.15f, 0.12f) : sev == 1 ? new Color(1f, 0.55f, 0.1f) : sev == 2 ? new Color(0.75f, 0.4f, 1f) : new Color(1f, 0.85f, 0.2f);
    static Color SimOilRigClearanceBand(ChinookSample a, float margin) => a.Hit < 9 ? SimOilRigClearanceSevColor(a.Hit) : a.Clear < margin + 2f ? new Color(1f, 0.9f, 0.2f) : a.Clear < margin + 5f ? new Color(0.75f, 0.95f, 0.3f) : new Color(0.25f, 0.95f, 0.4f);

    void Ch47ColViz(Ch47ColRun run)
    {
        Ch47ColVizFree();
        if (run == null) return;
        _simOilRigClearanceViz = new Node3D { Name = "Ch47Clearance" };
        SimRoot().AddChild(_simOilRigClearanceViz);
        // flight path ribbon (COM height, coloured by clearance) + the rotor-swept corridor edges
        if (run.Path.Count > 1)
        {
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.Triangles, SimOilRigClearanceMat(false, 0.9f));
            for (int i = 0; i + 1 < run.Path.Count; i++)
            {
                var a = run.Path[i]; var b = run.Path[i + 1];
                var dir = b.P - a.P; dir.Y = 0;
                if (dir.Length() > 40f) continue;
                var side = dir.LengthSquared() > 1e-4f ? new Vector3(-dir.Z, 0, dir.X).Normalized() * 1.1f : a.Right * 1.1f;
                var ca = SimOilRigClearanceBand(a, run.Margin); var cb = SimOilRigClearanceBand(b, run.Margin);
                im.SurfaceSetColor(ca); im.SurfaceAddVertex(a.P - side); im.SurfaceSetColor(ca); im.SurfaceAddVertex(a.P + side); im.SurfaceSetColor(cb); im.SurfaceAddVertex(b.P + side);
                im.SurfaceSetColor(ca); im.SurfaceAddVertex(a.P - side); im.SurfaceSetColor(cb); im.SurfaceAddVertex(b.P + side); im.SurfaceSetColor(cb); im.SurfaceAddVertex(b.P - side);
            }
            im.SurfaceEnd();
            float rr = _simOilRigClearanceParts?.Where(p => p.Disc).Select(p => p.R).DefaultIfEmpty(9f).Max() ?? 9f;
            im.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(false, 0.55f));
            for (int i = 0; i + 1 < run.Path.Count; i++)
            {
                var a = run.Path[i]; var b = run.Path[i + 1];
                if (a.P.DistanceTo(b.P) > 40f) continue;
                var ra = new Vector3(a.Right.X, 0, a.Right.Z).Normalized() * rr; var rb = new Vector3(b.Right.X, 0, b.Right.Z).Normalized() * rr;
                var col = new Color(0.85f, 0.9f, 1f);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(a.P + ra); im.SurfaceSetColor(col); im.SurfaceAddVertex(b.P + rb);
                im.SurfaceSetColor(col); im.SurfaceAddVertex(a.P - ra); im.SurfaceSetColor(col); im.SurfaceAddVertex(b.P - rb);
            }
            im.SurfaceEnd();
            _simOilRigClearanceViz.AddChild(new MeshInstance3D { Name = "Path", Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
        // hits: marker at the contact, the CH47 outline where it touches, the blocker boxed in red
        foreach (var r in run.Hits)
        {
            var red = SimOilRigClearanceSevColor(r.Sev);
            var mk = new MeshInstance3D { Name = "HitMarker", Mesh = new SphereMesh { Radius = 0.9f, Height = 1.8f, RadialSegments = 12, Rings = 6 }, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = red, NoDepthTest = true, RenderPriority = 10 } };
            _simOilRigClearanceViz.AddChild(mk); mk.GlobalPosition = r.Point;
            var lb = new Label3D { Text = $"{(r.Sev == 0 ? "✗" : "⚠")} {r.Name}\n{SimOilRigClearancePhaseNames[r.Phase]} · {(r.Sev == 0 ? r.Part : SimOilRigClearanceSevNames[r.Sev])}", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0012f, FontSize = 24, OutlineSize = 7,
                Modulate = red.Lightened(0.3f), NoDepthTest = true, RenderPriority = 11, Position = new Vector3(0, 2.2f, 0) };
            mk.AddChild(lb);
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(true));
            var ghost = new Color(1f, 0.6f, 0.15f);
            foreach (var p in _simOilRigClearanceParts ?? new List<ChinookPart>())
            {
                var pb = r.Pose.Basis * p.B; var po = r.Pose * p.O;
                if (p.Disc) for (int s = 0; s < 32; s++)
                {
                    float a0 = Mathf.Tau * s / 32, a1 = Mathf.Tau * (s + 1) / 32;
                    im.SurfaceSetColor(ghost); im.SurfaceAddVertex(po + (pb.X * Mathf.Cos(a0) + pb.Z * Mathf.Sin(a0)) * p.R);
                    im.SurfaceSetColor(ghost); im.SurfaceAddVertex(po + (pb.X * Mathf.Cos(a1) + pb.Z * Mathf.Sin(a1)) * p.R);
                }
                else SimOilRigClearanceBoxLines(im, po, pb, p.Half, ghost);
            }
            var boxes = r.Boxes.Count > 0 ? r.Boxes : InstAlive(r.Ins) && InstanceAabb(r.Ins, out var ib) ? new List<Aabb> { ib } : new List<Aabb>();
            foreach (var ab in boxes)
            {
                SimOilRigClearanceBoxLines(im, ab.Position + ab.Size * 0.5f, Basis.Identity, ab.Size * 0.5f, red);
                var tint = new MeshInstance3D { Name = "BlockerTint", Mesh = new BoxMesh { Size = ab.Size + Vector3.One * 0.2f }, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.1f, 0.05f, 0.1f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled } };
                _simOilRigClearanceViz.AddChild(tint); tint.GlobalPosition = ab.Position + ab.Size * 0.5f;
            }
            im.SurfaceEnd();
            _simOilRigClearanceViz.AddChild(new MeshInstance3D { Name = "HitOutline", Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
    }

    static void SimOilRigClearanceBoxLines(ImmediateMesh im, Vector3 c, Basis b, Vector3 h, Color col)
    {
        Vector3 P(int i) => c + b.X * (h.X * ((i & 1) != 0 ? 1 : -1)) + b.Y * (h.Y * ((i & 2) != 0 ? 1 : -1)) + b.Z * (h.Z * ((i & 4) != 0 ? 1 : -1));
        for (int i = 0; i < 8; i++)
            for (int bit = 1; bit < 8; bit <<= 1)
                if ((i & bit) == 0) { im.SurfaceSetColor(col); im.SurfaceAddVertex(P(i)); im.SurfaceSetColor(col); im.SurfaceAddVertex(P(i | bit)); }
    }



    Inst SimOilRigClearancePlace(string path, Transform3D xf)
    {
        var go = ResolveDataGo(path);
        if (go == null || world == null) return null;
        var node = PlacePrefabXf(go, path, xf);
        if (node == null) return null;
        world.AddChild(node);
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        return ins;
    }

    void SimOilRigClearanceRemove(Inst ins)
    {
        if (ins == null) return;
        ins.Deleted = true; instances.Remove(ins);
        if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); }
    }

    // Cosine hill on the height map (raised only); returns the old samples for SimOilRigClearanceHillRestore.
    Dictionary<int, short> SimOilRigClearanceHill(Vector3 c, float radius, float peak)
    {
        var old = new Dictionary<int, short>();
        float mps = _heightSize / (float)(_heightRes - 1), half = _heightSize * 0.5f;
        int cj = Mathf.RoundToInt((c.X + half) / mps), ci = Mathf.RoundToInt((c.Z + half) / mps), r = Mathf.CeilToInt(radius / mps);
        for (int i = ci - r; i <= ci + r; i++)
            for (int j = cj - r; j <= cj + r; j++)
            {
                if (i < 0 || j < 0 || i >= _heightRes || j >= _heightRes) continue;
                float d = new Vector2((j - cj) * mps, (i - ci) * mps).Length();
                if (d > radius) continue;
                int idx = i * _heightRes + j;
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                float hy = cur + (peak - cur) * (0.5f + 0.5f * Mathf.Cos(Mathf.Pi * d / radius));
                if (hy <= cur) continue;
                old[idx] = _heightRaw[idx];
                _heightRaw[idx] = (short)Mathf.Clamp(Mathf.RoundToInt((hy - YOff) / MaxH * 32766f), 0, 32766);
            }
        SimOilRigClearanceTerrainRefresh();
        return old;
    }

    void SimOilRigClearanceHillRestore(Dictionary<int, short> old)
    {
        foreach (var kv in old) _heightRaw[kv.Key] = kv.Value;
        SimOilRigClearanceTerrainRefresh();
    }

    void SimOilRigClearanceTerrainRefresh()
    {
        RecomputeDecimated();
        for (int cz = 0; cz < _chunksX; cz++) for (int cx = 0; cx < _chunksX; cx++) RebuildChunk(cx, cz);
    }
}
