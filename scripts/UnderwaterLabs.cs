extern alias wg;
using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;
using GAABB = Godot.Aabb;
using UV3 = wg::UnityEngine.Vector3;
using UQ = wg::UnityEngine.Quaternion;
using UBounds = wg::UnityEngine.Bounds;
using WOBB = wg::OBB;
using WRand = wg::SeedRandom;
using WArr = wg::ArrayEx;
using WQx = wg::UnityEngine.QuaternionEx;
using System.Xml.Linq;
using UV2 = wg::UnityEngine.Vector2;

namespace RustBuild;

// Underwater Lab Generator (Tools ▸ Generation ▸ Underwater Lab Generator). The game builds a lab in two steps: a lab
// monument (autospawn/monument/underwater_lab/underwater_lab_a..d, its child moonpool carries DungeonBaseInfo +
// DungeonBaseLink) is placed in deep water, then GenerateDungeonBase grows modules from that moonpool:
// segments (underwater-lab-segment), then 1-2 extra entrances (underwater-lab-base, at the far ends), then ends
// (underwater-lab-end: horizontal/vertical caps, pillar legs) on every free socket, then hatch transitions
// (underwater-lab-transition) where a room meets a corridor. This file is that algorithm, ported line by line (same
// socket rules: a module's socket −forward meets the target socket's forward at the same point; horizontal kept
// upright, vertical 8 turns of 45°, pillar 4 of 90°; DungeonVolume blocking; cost budget per branch; MaxFloor /
// MaxCountLocal / MaxCountGlobal / MaxCountIdentifier; the EnvironmentVolume "outside terrain" check with 1 m padding),
// with the game's lib RNG and Unity maths (RustWorldGen shims). What the window adds: which module types and how
// often (weight = the game's PrefabParameters count), their maximum counts, a module limit, branching, entrance counts
// by kind, legs / hatches on or off, the budgets the game hard-codes. All maths in Unity space (x east, y up, z north).
public partial class Main
{
    const string UwAuto = "assets/bundled/prefabs/autospawn/";
    const string UwMonFolder = UwAuto + "monument/underwater_lab/";
    static readonly string[] UwFolders = { "underwater-lab-base/", "underwater-lab-segment/", "underwater-lab-end/", "underwater-lab-transition/" };
    const int UwEnvLab = 0x40;   // EnvironmentType.UnderwaterLab

    sealed class UwSocket { public int Type; public bool Male = true, Female = true; public UV3 Pos; public UQ Rot = UQ.identity; public UV3 Fwd; }
    sealed class UwVol { public UV3 LPos; public UQ LRot = UQ.identity; public UV3 Center, Size = UV3.one; }
    sealed class UwEnv { public UV3 Pos; public UQ Rot = UQ.identity; public UV3 Center, Size = UV3.one; }
    sealed class UwLink
    {
        public string Path, Name; public int Folder;   // 0 base, 1 segment, 2 end, 3 transition, 4 monument
        public int Type, Cost = 1, MaxFloor = -1, MaxLocal = -1, MaxGlobal = -1, MaxId = -1, Weight = 1;
        public int TrType, TrN1, TrN2;                 // DungeonBaseTransition
        public UV3 LinkPos; public UQ LinkRot = UQ.identity;   // the link node inside the prefab (monuments: the start moonpool)
        public readonly List<UwSocket> Sockets = new(); public readonly List<UwVol> Vols = new(); public readonly List<UwEnv> Env = new();
        public bool Ladder => Name.Contains("ladder", StringComparison.OrdinalIgnoreCase);
        float _r = -1;   // reach of volumes + sockets from the link origin (+ margin): far segments can't touch (speed only)
        public float R
        {
            get
            {
                if (_r >= 0) return _r;
                float r = 0;
                foreach (var k in Sockets) r = Math.Max(r, k.Pos.magnitude);
                foreach (var v in Vols) r = Math.Max(r, (v.LRot * v.Center + v.LPos).magnitude + v.Size.magnitude * 0.5f);
                return _r = r + 0.25f;
            }
        }
    }
    sealed class UwSeg
    {
        public UV3 Pos; public UQ Rot = UQ.identity; public UwLink Link, Tr; public string Path; public int Score, Cost, Floor, Lab;
        public bool Start, Entrance; public string Problem;
    }
    sealed class UwSettings
    {
        public int Monument = -1, Seed = 12345, Iterations = 25, StartBudget = 3, Floors = 2, MidBudget = 4, EndBudget = 5, MinSegments = 5, LargeSegments = 25;
        public int MaxModules, MinModules, Moonpools = -1, Ladders = -1, AutoCount = 3;
        public float Yaw = -1f, Branching = 1f, MinDepth = 20f, MaxDepth = 0f, X, Z, AutoSpacing = 300f, AutoLand = 350f, AutoEdge = 100f;
        public bool Legs = true, Hatches = true, AllowSeabed, Loot = true, Npcs = true, Group = true;
        public Dictionary<string, (bool on, int weight, int max)> Types = new(StringComparer.OrdinalIgnoreCase);   // by prefab name
        public UwSettings Clone() { var c = (UwSettings)MemberwiseClone(); c.Types = new(Types, StringComparer.OrdinalIgnoreCase); return c; }
    }
    sealed class UwLab
    {
        public UwLink Mon; public UV3 RootPos; public UQ RootRot = UQ.identity; public float Yaw;
        public readonly List<UwSeg> Segs = new(); public readonly List<string> Problems = new(); public float Depth;
        public int Modules => Segs.Count(s => !s.Start && s.Link != null && s.Link.Folder == 1);
    }

    readonly Dictionary<string, UwLink> _uwLinks = new(StringComparer.OrdinalIgnoreCase);
    List<UwLink> _uwBase, _uwSegs, _uwEnds, _uwTrans, _uwMons;

    // ---------------------------------------------------------------- catalogue from the game files
    static UV3 UwV(AssetStudio.Vector3 v) => new UV3(v.X, v.Y, v.Z);
    static UQ UwQ(AssetStudio.Quaternion q) => new UQ(q.X, q.Y, q.Z, q.W);
    static UV3 UwV3(object o) => o is System.Collections.IDictionary d ? new UV3(GetF(d, "x", 0), GetF(d, "y", 0), GetF(d, "z", 0)) : UV3.zero;

    bool UwCatalog()
    {
        if (_uwSegs != null) return _uwSegs.Count > 0;
        _uwBase = new(); _uwSegs = new(); _uwEnds = new(); _uwTrans = new(); _uwMons = new();
        if (bundles == null || pool == null) { _uwSegs = null; return false; }
        IEnumerable<string> In(string folder) => pool.Paths.Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && p.IndexOf('/', folder.Length) < 0)
                                                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.ToLowerInvariant(), StringComparer.Ordinal);
        foreach (var p in In(UwMonFolder)) { var l = UwRead(p, 4); if (l != null) _uwMons.Add(l); }
        for (int f = 0; f < 4; f++)
            foreach (var p in In(UwAuto + UwFolders[f]))
            {
                var l = UwRead(p, f);
                if (l == null) continue;
                (f == 0 ? _uwBase : f == 1 ? _uwSegs : f == 2 ? _uwEnds : _uwTrans).Add(l);
            }
        GD.Print($"[uwlab] catalogue: {_uwMons.Count} lab monuments, {_uwBase.Count} entrances, {_uwSegs.Count} modules, {_uwEnds.Count} ends, {_uwTrans.Count} transitions");
        return _uwSegs.Count > 0 && _uwMons.Count > 0;
    }

    UwLink UwRead(string path, int folder)
    {
        if (_uwLinks.TryGetValue(path, out var have)) return have;
        var root = ResolveDataGo(path);
        if (root == null) return null;
        root.EnsureLinks();
        var link = new UwLink { Path = path, Name = System.IO.Path.GetFileNameWithoutExtension(path), Folder = folder };
        // PrefabParameters on the root (the game's weight in Prefab.Load with useProbabilities)
        foreach (var cp in root.m_Components)
            if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "PrefabParameters")
                link.Weight = Math.Max(0, (int)Math.Ceiling(GetF(SimFields(mb), "Count", 1f)));
        // the link: GetComponentInChildren<DungeonBaseLink / DungeonBaseTransition> (pre-order, self first)
        GameObject linkGo = null; UV3 lp = UV3.zero; UQ lr = UQ.identity;
        string want = folder == 3 ? "DungeonBaseTransition" : "DungeonBaseLink";
        void FindLink(GameObject g, UV3 pp, UQ pr, bool isRoot)
        {
            if (g == null || linkGo != null) return;
            g.EnsureLinks();
            UV3 wp = pp; UQ wr = pr;
            if (!isRoot && g.m_Transform != null) { wp = pp + pr * UwV(g.m_Transform.m_LocalPosition); wr = pr * UwQ(g.m_Transform.m_LocalRotation); }
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != want) continue;
                var f = SimFields(mb);
                if (folder == 3) { link.TrType = (int)GetF(f, "Type", 0); link.TrN1 = (int)GetF(f, "Neighbour1", 0); link.TrN2 = (int)GetF(f, "Neighbour2", 0); }
                else
                {
                    link.Type = (int)GetF(f, "Type", 0); link.Cost = (int)GetF(f, "Cost", 1); link.MaxFloor = (int)GetF(f, "MaxFloor", -1);
                    link.MaxLocal = (int)GetF(f, "MaxCountLocal", -1); link.MaxGlobal = (int)GetF(f, "MaxCountGlobal", -1); link.MaxId = (int)GetF(f, "MaxCountIdentifier", -1);
                }
                linkGo = g; lp = wp; lr = wr; return;
            }
            foreach (var ch in GoChildren(g)) { FindLink(ch, wp, wr, false); if (linkGo != null) return; }
        }
        FindLink(root, UV3.zero, UQ.identity, true);
        if (linkGo == null) return null;
        link.LinkPos = lp; link.LinkRot = lr;
        // Sockets / Volumes: GetComponentsInChildren(includeInactive: true) under the link; the game uses each one's
        // transform.localPosition / localRotation (local to its parent) as if it were the link's space.
        void Walk(GameObject g)
        {
            if (g == null) return;
            g.EnsureLinks();
            var t = g.m_Transform;
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                if (ms.m_ClassName == "DungeonBaseSocket" && t != null)
                {
                    var f = SimFields(mb);
                    var s = new UwSocket { Type = (int)GetF(f, "Type", 0), Male = GetF(f, "Male", 1f) > 0.5f, Female = GetF(f, "Female", 1f) > 0.5f, Pos = UwV(t.m_LocalPosition), Rot = UwQ(t.m_LocalRotation) };
                    s.Fwd = s.Rot * UV3.forward;
                    link.Sockets.Add(s);
                }
                else if (ms.m_ClassName == "DungeonVolume" && t != null)
                {
                    var f = SimFields(mb);
                    var b = f != null && f.Contains("bounds") ? f["bounds"] as System.Collections.IDictionary : null;
                    link.Vols.Add(new UwVol { LPos = UwV(t.m_LocalPosition), LRot = UwQ(t.m_LocalRotation), Center = UwV3(b?["m_Center"]), Size = UwV3(b?["m_Extent"]) * 2f });
                }
            }
            foreach (var ch in GoChildren(g)) Walk(ch);
        }
        Walk(linkGo);
        // EnvironmentVolumes of the whole prefab (template space = chain to the root), type UnderwaterLab only
        void Env(GameObject g, UV3 pp, UQ pr, bool isRoot)
        {
            if (g == null) return;
            g.EnsureLinks();
            UV3 wp = pp; UQ wr = pr;
            if (!isRoot && g.m_Transform != null) { wp = pp + pr * UwV(g.m_Transform.m_LocalPosition); wr = pr * UwQ(g.m_Transform.m_LocalRotation); }
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "EnvironmentVolume") continue;
                var f = SimFields(mb);
                if (((int)GetF(f, "Type", 1) & UwEnvLab) == 0) continue;
                link.Env.Add(new UwEnv { Pos = wp, Rot = wr, Center = UwV3(f?["Center"]), Size = f != null && f.Contains("Size") ? UwV3(f["Size"]) : UV3.one });
            }
            foreach (var ch in GoChildren(g)) Env(ch, wp, wr, false);
        }
        if (folder != 4) Env(root, UV3.zero, UQ.identity, true);
        _uwLinks[path] = link;
        return link;
    }

    // ---------------------------------------------------------------- the game's GenerateDungeonBase, per lab
    sealed class UwRun
    {
        public readonly List<UwSeg> Total = new();   // segmentsTotal (all labs of this run: MaxCountGlobal)
        public UQ[] Hor = { UQ.Euler(0, 0, 0) };
        public UQ[] Pil = { UQ.Euler(0, 0, 0), UQ.Euler(0, 90, 0), UQ.Euler(0, 180, 0), UQ.Euler(0, 270, 0) };
        public UQ[] Ver = { UQ.Euler(0, 0, 0), UQ.Euler(0, 45, 0), UQ.Euler(0, 90, 0), UQ.Euler(0, 135, 0), UQ.Euler(0, 180, 0), UQ.Euler(0, 225, 0), UQ.Euler(0, 270, 0), UQ.Euler(0, 315, 0) };
        public UwSettings S;
        public Dictionary<UwLink, int> MaxOverride = new();
    }

    static UV3 UwSockPos(UwSeg s, UwSocket k) => s.Pos + s.Rot * k.Pos;

    UQ[] UwRots(UwRun r, int type) => type switch { 0 => r.Hor, 1 => r.Ver, 2 => r.Pil, _ => null };

    // your max per lab replaces the game's MaxCountLocal; it then counts that module only (not its MaxCountIdentifier group)
    static int UwMaxLocal(UwRun r, UwLink l) => r.MaxOverride.TryGetValue(l, out var m) && m >= 0 ? m : l.MaxLocal;
    static int UwLocalCount(UwRun r, List<UwSeg> segs, UwLink l) => r.MaxOverride.ContainsKey(l) ? segs.Count(x => x.Link == l) : UwCount(segs, l);

    static bool UwFullyOccupied(List<UwSeg> segs, UwSeg s) => UwSocketMatches(segs, s.Link, s.Pos, s.Rot) == s.Link.Sockets.Count;

    static int UwSocketMatches(List<UwSeg> segs, UwLink link, UV3 pos, UQ rot)
    {
        int n = 0;
        foreach (var s in segs)
        {
            if (s.Link == null || UwFar(s, link, pos)) continue;
            foreach (var k in s.Link.Sockets)
            {
                var a = UwSockPos(s, k);
                foreach (var k2 in link.Sockets)
                    if (k != k2 && (a - (pos + rot * k2.Pos)).sqrMagnitude < 0.01f) n++;
            }
        }
        return n;
    }

    static bool UwOccupied(List<UwSeg> segs, UwSocket socket, UV3 p)
    {
        foreach (var s in segs)
        {
            if (s.Link == null) continue;
            foreach (var k in s.Link.Sockets) if (k != socket && (UwSockPos(s, k) - p).sqrMagnitude < 0.01f) return true;
        }
        return false;
    }

    static int UwCount(IEnumerable<UwSeg> segs, UwLink link)
    {
        int n = 0;
        foreach (var s in segs)
        {
            if (s.Link == null) continue;
            if (s.Link == link) n++;
            else if (s.Link.MaxId >= 0 && s.Link.MaxId == link.MaxId) n++;
        }
        return n;
    }

    static WOBB UwVolObb(UwVol v, UV3 pos, UQ rot, UV3 extrude) => new WOBB(pos + rot * (v.LRot * v.Center + v.LPos), v.Size + extrude, rot * v.LRot);

    static bool UwFar(UwSeg s, UwLink link, UV3 pos) { float d = s.Link.R + link.R; return (s.Pos - pos).sqrMagnitude > d * d; }

    static bool UwBlocked(List<UwSeg> segs0, UwLink link, UV3 pos, UQ rot)
    {
        var segs = segs0.Where(s => s.Link != null && !UwFar(s, link, pos)).ToList();
        var neg = UV3.one * -0.01f; var posx = UV3.one * 0.01f;
        foreach (var v in link.Vols)
        {
            var b = UwVolObb(v, pos, rot, neg); var b2 = UwVolObb(v, pos, rot, posx);
            foreach (var s in segs)
            {
                if (s.Link == null) continue;
                foreach (var v2 in s.Link.Vols) if (b.Intersects(UwVolObb(v2, s.Pos, s.Rot, neg))) return true;
                foreach (var k in s.Link.Sockets)
                {
                    var p = UwSockPos(s, k);
                    if (!b2.Contains(p)) continue;
                    bool hit = false;
                    foreach (var k2 in link.Sockets) if ((p - (pos + rot * k2.Pos)).sqrMagnitude < 0.01f) { hit = true; break; }
                    if (!hit) return true;
                }
            }
        }
        foreach (var s in segs)
        {
            if (s.Link == null) continue;
            foreach (var v in s.Link.Vols)
            {
                var b = UwVolObb(v, s.Pos, s.Rot, posx);
                foreach (var k in link.Sockets)
                {
                    var p = pos + rot * k.Pos;
                    if (!b.Contains(p)) continue;
                    bool hit = false;
                    foreach (var k2 in s.Link.Sockets) if ((UwSockPos(s, k2) - p).sqrMagnitude < 0.01f) { hit = true; break; }
                    if (!hit) return true;
                }
            }
        }
        return false;
    }

    // EnvironmentVolumeEx.CheckEnvironmentVolumesOutsideTerrain(prefab, pos, rot, one, UnderwaterLab, 0, padding 1):
    // the terrain under each lab volume's bottom face must stay below the volume's lowest point − 1 m. The game's
    // OBB.Transform keeps the template axes for GetPoint (kept as is: same footprint as the game).
    bool UwOutsideTerrain(UwLink link, UV3 pos, UQ rot, out float worst)
    {
        worst = float.MinValue;
        bool ok = true;
        foreach (var v in link.Env)
        {
            var o = new WOBB(v.Pos, UV3.one, v.Rot, new UBounds(v.Center, v.Size));
            o.Transform(pos, UV3.one, rot);
            UV3 p0 = o.GetPoint(-1, 0, -1), p1 = o.GetPoint(1, 0, -1), p2 = o.GetPoint(-1, 0, 1);
            float min = o.ToBounds().min.y - 1f;
            float step = Mathf.Max(1f, _heightSize / (float)Mathf.Max(1, _heightRes - 1));
            var e1 = p1 - p0; var e2 = p2 - p0;
            int n1 = Math.Max(1, (int)Mathf.Ceil(e1.magnitude / step)), n2 = Math.Max(1, (int)Mathf.Ceil(e2.magnitude / step));
            for (int i = 0; i <= n1; i++)
                for (int j = 0; j <= n2; j++)
                {
                    var p = p0 + e1 * (i / (float)n1) + e2 * (j / (float)n2);
                    float h = UwGround(p.x, p.z);
                    if (h - min > worst) worst = h - min;
                    if (h >= min) ok = false;
                }
        }
        return ok;
    }

    float UwGround(float ux, float uz) => _heightRaw != null ? HeightAt(ux, -uz) : SampleTerrain(ux, -uz);

    bool UwPlace(UwRun r, ref uint seed, List<UwSeg> segs, UwSocket target, UV3 tPos, UQ tRot, UwLink link, UQ[] rots, out UV3 lPos, out UQ lRot, out int score)
    {
        lPos = UV3.one; lRot = UQ.identity; score = 0;
        int n = WRand.Range(ref seed, 0, link.Sockets.Count);
        for (int i = 0; i < link.Sockets.Count; i++)
        {
            var k = link.Sockets[(i + n) % link.Sockets.Count];
            if (k.Type != target.Type || ((!k.Male || !target.Female) && (!k.Female || !target.Male))) continue;
            WArr.Shuffle(rots, ref seed);
            foreach (var q in rots)
            {
                var q2 = UQ.FromToRotation(-k.Fwd, tRot * UV3.forward);
                if (k.Type != 1) q2 = WQx.LookRotationForcedUp(q2 * UV3.forward, UV3.up);
                var q3 = q * q2;
                var p = tPos - q3 * k.Pos;
                if (UwBlocked(segs, link, p, q3)) continue;
                int m = UwSocketMatches(segs, link, p, q3);
                if (m > score && (r.S.AllowSeabed || UwOutsideTerrain(link, p, q3, out _))) { lPos = p; lRot = q3; score = m; }
            }
        }
        return score > 0;
    }

    // PlaceSegments; branching < 1: after a segment's first new neighbour in this pass, its other free sockets are only
    // tried with that chance (fewer side branches, longer runs). maxNew: module limit for this pass.
    int UwPlaceSegments(UwRun r, ref uint seed, int count, int budget, int floors, bool female, bool male, List<UwSeg> segs, UwLink[] prefabs, float branching = 1f)
    {
        int placed = 0;
        if (prefabs.Length == 0 || count <= 0) return 0;
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            if (s.Link == null || s.Cost >= budget) continue;
            int start = WRand.Range(ref seed, 0, s.Link.Sockets.Count);
            int here = 0;
            for (int j = 0; j < s.Link.Sockets.Count; j++)
            {
                var k = s.Link.Sockets[(j + start) % s.Link.Sockets.Count];
                if (!(k.Female & female) && !(k.Male & male)) continue;
                var p = UwSockPos(s, k); var q = s.Rot * k.Rot;
                if (UwOccupied(segs, k, p)) continue;
                if (branching < 1f && here > 0 && WRand.Value(ref seed) >= branching) continue;
                WArr.Shuffle(prefabs, ref seed);
                UwSeg best = null;
                var rots = UwRots(r, k.Type);
                if (rots == null) continue;
                foreach (var l in prefabs)
                {
                    int maxLocal = UwMaxLocal(r, l);
                    if (maxLocal == 0 || l.MaxGlobal == 0 || (l.MaxFloor >= 0 && s.Floor > l.MaxFloor)) continue;
                    int cost = s.Cost + l.Cost;
                    if (cost > budget) continue;
                    int floor = s.Floor + (k.Type == 1 ? 1 : 0);
                    if (floor > floors) continue;
                    if (UwPlace(r, ref seed, segs, k, p, q, l, rots, out var lp, out var lq, out int sc)
                        && (maxLocal <= 0 || UwLocalCount(r, segs, l) < maxLocal) && (l.MaxGlobal <= 0 || UwCount(segs, l) + UwCount(r.Total, l) < l.MaxGlobal))
                    {
                        var ns = new UwSeg { Pos = lp, Rot = lq, Path = l.Path, Link = l, Score = sc, Cost = cost, Floor = floor };
                        if (best == null || best.Score < ns.Score) best = ns;
                    }
                }
                if (best != null)
                {
                    segs.Add(best); placed++; here++;
                    if (placed >= count) return placed;
                }
            }
        }
        return placed;
    }

    static bool UwNeighbourMatches(List<UwSeg> segs, UwLink tr, UV3 p)
    {
        bool f1 = false, f2 = false;
        foreach (var s in segs)
        {
            if (s.Link == null) { if ((s.Pos - p).sqrMagnitude < 0.01f) { f1 = false; f2 = false; } continue; }
            foreach (var k in s.Link.Sockets)
                if ((UwSockPos(s, k) - p).sqrMagnitude < 0.01f)
                {
                    if (!f1 && s.Link.Type == tr.TrN1) f1 = true;
                    else if (!f2 && s.Link.Type == tr.TrN2) f2 = true;
                }
        }
        return f1 & f2;
    }

    void UwPlaceTransitions(ref uint seed, List<UwSeg> segs, UwLink[] prefabs)
    {
        int count = segs.Count;
        for (int i = 0; i < count; i++)
        {
            var s = segs[i];
            if (s.Link == null) continue;
            int n = WRand.Range(ref seed, 0, s.Link.Sockets.Count);
            for (int j = 0; j < s.Link.Sockets.Count; j++)
            {
                var k = s.Link.Sockets[(j + n) % s.Link.Sockets.Count];
                var p = UwSockPos(s, k); var q = s.Rot * k.Rot;
                WArr.Shuffle(prefabs, ref seed);
                foreach (var t in prefabs)
                    if (k.Type == t.TrType && UwNeighbourMatches(segs, t, p))
                    {
                        segs.Add(new UwSeg { Pos = p, Rot = q, Path = t.Path, Tr = t });
                        break;
                    }
            }
        }
    }

    static UwLink[] UwWeighted(IEnumerable<UwLink> links, UwSettings s)
    {
        var l = new List<UwLink>();
        foreach (var x in links)
        {
            int w = x.Weight;
            if (s.Types.TryGetValue(x.Name, out var t)) { if (!t.on) continue; w = t.weight; }
            for (int i = 0; i < w; i++) l.Add(x);
        }
        return l.OrderBy(x => x.Path.ToLowerInvariant(), StringComparer.Ordinal).ToArray();   // Prefab.NameComparer sort
    }

    // One lab grown from its monument (root pose given). Returns the segments (start first) — game order.
    List<UwSeg> UwGrow(UwRun r, UwLab lab, ref uint seed)
    {
        var s = r.S;
        r.MaxOverride.Clear();
        foreach (var l in _uwSegs.Concat(_uwBase)) if (s.Types.TryGetValue(l.Name, out var t) && t.max >= 0) r.MaxOverride[l] = t.max;
        var segPf = UwWeighted(_uwSegs, s);
        var start = new UwSeg { Pos = lab.RootPos + lab.RootRot * lab.Mon.LinkPos, Rot = lab.RootRot * lab.Mon.LinkRot, Link = lab.Mon, Start = true };
        uint seed2 = seed++;
        List<UwSeg> best = new() { start }; int bestScore = 0;
        int limit = s.MaxModules > 0 ? s.MaxModules : int.MaxValue;
        for (int it = 0; it < Math.Max(1, s.Iterations); it++)
        {
            var l2 = new List<UwSeg> { start };
            UwPlaceSegments(r, ref seed2, limit, s.StartBudget, s.Floors, true, false, l2, segPf, s.Branching);
            int sc = l2.Count(x => x.Link.MaxLocal != -1);
            int n = l2.Count - 1;
            // module window: layouts that reach the minimum win over ones that don't, then the game's score
            bool okMin = n >= s.MinModules, bestMin = best.Count - 1 >= s.MinModules;
            if ((okMin && !bestMin) || (okMin == bestMin && (sc > bestScore || (sc == bestScore && l2.Count > best.Count)))) { best = l2; bestScore = sc; }
        }
        var list = best;
        // entrances (underwater-lab-base): game = 1 at the far end when > minsegments, a 2nd when > largesegments
        var entAll = UwWeighted(_uwBase, s);
        var entMoon = entAll.Where(l => !l.Ladder).ToArray(); var entLad = entAll.Where(l => l.Ladder).ToArray();
        void FarEntrance(UwLink[] pf, int budget, bool male)
        {
            if (pf.Length == 0) return;
            var ends = list.Where(x => x.Start || x.Entrance).Select(x => x.Pos).ToList();
            var order = list.OrderByDescending(x => ends.Min(e => { var d = x.Pos - e; return d.x * d.x + d.z * d.z; })).ToList();
            int before = order.Count;
            UwPlaceSegments(r, ref seed2, 1, Math.Max(budget, s.StartBudget + 1), Math.Max(2, s.Floors), true, male, order, pf);   // a bigger reach / more floors than the game's: the entrance budget follows
            if (order.Count > before) order[^1].Entrance = true;
            list = order;
        }
        if (s.Moonpools < 0 && s.Ladders < 0)
        {
            if (list.Count > s.MinSegments) FarEntrance(entAll, s.MidBudget, false);
            if (list.Count > s.LargeSegments) FarEntrance(entAll, s.EndBudget, false);
        }
        else
        {
            int nm = Math.Max(0, s.Moonpools), nl = Math.Max(0, s.Ladders);
            // own counts: every entrance kind may be used (the game's MaxCountLocal 0 keeps all but one out), the count
            // decides; a ladder entrance hangs under a ladder module's male bottom socket, so that pass joins male sockets
            foreach (var l in _uwBase) if (!r.MaxOverride.ContainsKey(l)) r.MaxOverride[l] = 1000;
            for (int i = 0; i < Math.Max(nm, nl); i++)
            {
                int b = i == 0 ? s.MidBudget : s.EndBudget;
                if (i < nm) FarEntrance(entMoon, b, false);
                if (i < nl) FarEntrance(entLad, b, true);
            }
        }
        // drop dangling free-cost segments (tubes leading nowhere)
        bool again = true;
        while (again)
        {
            again = false;
            for (int i = 0; i < list.Count; i++)
            {
                var x = list[i];
                if (!x.Start && x.Link.Cost <= 0 && !UwFullyOccupied(list, x)) { list.RemoveAt(i--); again = true; }
            }
        }
        var ends2 = _uwEnds.Where(l => s.Legs || l.Sockets.All(k => k.Type != 2)).ToList();
        UwPlaceSegments(r, ref seed2, int.MaxValue, int.MaxValue, Math.Max(3, s.Floors + 1), true, true, list, UwWeighted(ends2, new UwSettings()));
        if (s.Hatches) UwPlaceTransitions(ref seed2, list, UwWeighted(_uwTrans, new UwSettings()));
        foreach (var x in list) x.Lab = lab.GetHashCode();
        r.Total.AddRange(list);
        lab.Segs.Clear(); lab.Segs.AddRange(list);
        return list;
    }

    // Lab root pose at a map point: monument root on the ground under its TerrainAnchors (the game's ApplyTerrainAnchors
    // averages the ground at the anchors), turned by the yaw.
    UwLab UwStartAt(UwSettings s, float ux, float uz, ref uint seed)
    {
        int mi = s.Monument >= 0 && s.Monument < _uwMons.Count ? s.Monument : WRand.Range(ref seed, 0, _uwMons.Count);
        float yaw = s.Yaw >= 0 ? s.Yaw : WRand.Range(ref seed, 0f, 360f);
        var lab = new UwLab { Mon = _uwMons[mi], Yaw = yaw, RootRot = UQ.Euler(0, yaw, 0) };
        float y = UwGround(ux, uz);
        var an = AnchorsFor(lab.Mon.Path);
        if (an != null && an.Count > 0)
        {
            var gb = new Basis(new GQuat(-lab.RootRot.x, -lab.RootRot.y, lab.RootRot.z, lab.RootRot.w));
            y = an.Average(a => { var w = gb * a.Local; return UwGround(ux + w.X, uz - w.Z) - a.Offset; });
        }
        lab.RootPos = new UV3(ux, y, uz);
        lab.Depth = -UwGround(ux, uz);
        return lab;
    }

    // ---------------------------------------------------------------- planning: one lab at the centre, or N in deep water
    // Grows a lab at every spot (Unity x, z). Thread-safe once the catalogue and the monuments' anchors are loaded
    // (UwPrepare on the main thread); validation (UwValidate) reads the scene and runs on the main thread.
    List<UwLab> UwGrowAll(UwSettings s, List<wg::UnityEngine.Vector2> spots)
    {
        var labs = new List<UwLab>();
        var r = new UwRun { S = s };
        uint seed = (uint)Math.Max(1, s.Seed);
        foreach (var p in spots)
        {
            var lab = UwStartAt(s, p.x, p.y, ref seed);
            UwGrow(r, lab, ref seed);
            labs.Add(lab);
        }
        return labs;
    }

    bool UwPrepare()
    {
        if (!UwCatalog()) return false;
        foreach (var m in _uwMons) AnchorsFor(m.Path);
        return true;
    }

    // Deep-water spots like the extra-labs generator rule: inside the edge buffer, depth in range, no land within the
    // land distance (8 directions), away from other labs / oil rigs (500 m), other prefabs (100 m), each other (spacing).
    List<wg::UnityEngine.Vector2> UwOceanSpots(UwSettings s, int n, out string why)
    {
        var res = new List<wg::UnityEngine.Vector2>();
        var rng = new System.Random(s.Seed);
        float half = _heightSize * 0.5f, edge = half - s.AutoEdge;
        int fDepth = 0, fLand = 0, fPrefab = 0;
        var near = new List<(float x, float z, float r)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins) ?? "";
            bool big = p.Contains("oilrig", StringComparison.OrdinalIgnoreCase) || p.Contains("underwater_lab", StringComparison.OrdinalIgnoreCase);
            if (!big && p.Contains("/underwater-lab-", StringComparison.OrdinalIgnoreCase)) continue;   // lab modules: their monument counts
            var g = ins.Node.GlobalPosition;
            near.Add((g.X, -g.Z, big ? 500f : 100f));
        }
        for (int i = 0; i < 4000 && res.Count < n; i++)
        {
            float x = (float)(rng.NextDouble() * 2 - 1) * edge, z = (float)(rng.NextDouble() * 2 - 1) * edge;
            float d = -UwGround(x, z);
            if (d < s.MinDepth || (s.MaxDepth > 0 && d > s.MaxDepth)) { fDepth++; continue; }
            bool land = false;
            for (int k = 0; k < 8 && !land; k++) { float a = k * Mathf.Pi / 4; if (UwGround(x + Mathf.Cos(a) * s.AutoLand, z + Mathf.Sin(a) * s.AutoLand) > -1f) land = true; }
            if (land) { fLand++; continue; }
            if (near.Any(q => (q.x - x) * (q.x - x) + (q.z - z) * (q.z - z) < q.r * q.r) || res.Any(q => (q.x - x) * (q.x - x) + (q.y - z) * (q.y - z) < s.AutoSpacing * s.AutoSpacing)) { fPrefab++; continue; }
            res.Add(new wg::UnityEngine.Vector2(x, z));
        }
        why = $"rejected: {fDepth} depth, {fLand} near land, {fPrefab} near prefabs / labs";
        return res;
    }

    // ---------------------------------------------------------------- validation
    readonly Dictionary<string, GAABB> _uwPathBox = new(StringComparer.OrdinalIgnoreCase);
    GAABB UwInstLocalBox(Inst ins)
    {
        string p = InstPath(ins) ?? "";
        if (_uwPathBox.TryGetValue(p, out var b)) return b;
        b = LocalBounds(ins.Node);
        _uwPathBox[p] = b;
        return b;
    }

    // Unity-space AABB of a placed piece (its DungeonVolumes; transitions: a 1 m box)
    static (UV3 min, UV3 max) UwSegBox(UwSeg s)
    {
        if (s.Link == null || s.Link.Vols.Count == 0) return (s.Pos - UV3.one * 0.75f, s.Pos + UV3.one * 0.75f);
        UV3 mn = UV3.positiveInfinity, mx = UV3.negativeInfinity;
        foreach (var v in s.Link.Vols) { var b = UwVolObb(v, s.Pos, s.Rot, UV3.zero).ToBounds(); mn = UV3.Min(mn, b.min); mx = UV3.Max(mx, b.max); }
        return (mn, mx);
    }

    // Marks problems on the segments + lab: shallow / deep water, pieces into the seabed, above the water, overlapping
    // other prefabs. skip = instances of this lab (validating a built lab).
    void UwValidate(UwSettings s, UwLab lab, HashSet<Inst> skip)
    {
        lab.Problems.Clear();
        lab.Depth = -UwGround(lab.RootPos.x, lab.RootPos.z);
        if (lab.Depth < s.MinDepth) lab.Problems.Add($"water too shallow: {lab.Depth:0.#} m deep at the lab (needs {s.MinDepth:0} m)");
        if (s.MaxDepth > 0 && lab.Depth > s.MaxDepth) lab.Problems.Add($"water too deep: {lab.Depth:0.#} m at the lab (limit {s.MaxDepth:0} m)");
        int cut = 0, above = 0, over = 0;
        // candidates for overlap: prefabs near the lab
        UV3 lmn = UV3.positiveInfinity, lmx = UV3.negativeInfinity;
        foreach (var sg in lab.Segs) { var (a, b) = UwSegBox(sg); lmn = UV3.Min(lmn, a); lmx = UV3.Max(lmx, b); }
        var cands = new List<(Inst ins, GAABB box)>();
        if (lab.Segs.Count > 0)
            foreach (var ins in instances)
            {
                if (!InstAlive(ins) || (skip != null && skip.Contains(ins))) continue;
                var g = ins.Node.GlobalPosition;
                if (g.X < lmn.x - 200 || g.X > lmx.x + 200 || -g.Z < lmn.z - 200 || -g.Z > lmx.z + 200) continue;
                var box = ins.Node.GlobalTransform * UwInstLocalBox(ins);
                if (box.Size.X > 400 || box.Size.Z > 400) continue;   // terrain-sized helpers
                cands.Add((ins, box));
            }
        foreach (var sg in lab.Segs)
        {
            sg.Problem = null;
            var l = sg.Link;
            if (l != null && !sg.Start && l.Env.Count > 0 && !UwOutsideTerrain(l, sg.Pos, sg.Rot, out float worst)) { sg.Problem = $"cuts into the seabed ({worst:0.#} m)"; cut++; }
            var (mn, mx) = UwSegBox(sg);
            if (l != null && mx.y > -1f) { sg.Problem ??= $"sticks above the water (top {mx.y:0.#} m)"; above++; }
            var gb = new GAABB(new Vector3(mn.x, mn.y, -mx.z), new Vector3(mx.x - mn.x, mx.y - mn.y, mx.z - mn.z)).Grow(-0.05f);
            foreach (var (ins, box) in cands)
                if (box.Intersects(gb)) { sg.Problem ??= "overlaps " + System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? "a prefab"); over++; break; }
        }
        if (cut > 0) lab.Problems.Add($"{cut} piece(s) cut into the seabed");
        if (above > 0) lab.Problems.Add($"{above} piece(s) stick above the water");
        if (over > 0) lab.Problems.Add($"{over} piece(s) overlap other prefabs");
    }

    List<UwLab> UwPlanNow(UwSettings s, bool auto)
    {
        UwPrepare();
        var labs = UwGrowAll(s, UwSpotsFor(s, auto, out _));
        foreach (var lab in labs) UwValidate(s, lab, null);
        return labs;
    }
}
