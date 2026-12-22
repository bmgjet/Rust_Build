using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;
using GTransform = Godot.Transform3D;
using ASM = AssetStudio.Mesh;

namespace RustBuild;

// Building planner, part 1: the game's construction rules. Everything is read from the block prefabs (Construction,
// Socket_* / ConstructionSocket / NeighbourSocket…, SocketMod_*, DeployVolume*, BuildingProximity) and the placement
// code is a port of the server's Construction.UpdatePlacement / Socket_*.DoPlacement / CanConnect / DeployVolume /
// BuildingProximity. All maths here runs in UNITY space (left-handed, root-relative like PrefabAttribute.worldPosition);
// Godot Vector3/Quaternion are only used as number containers (Hamilton product + q*v are identical in both engines).
// Instances convert at the boundary with the editor's z-mirror (BpU / BpXf).
public partial class Main
{
    const string BpRoot = "assets/prefabs/building core/";
    const int BpConstructionLayer = 1 << 21;

    sealed class BpMod
    {
        public string Cls; public Vector3 Pos; public BpMod Group; public readonly List<BpMod> Children = new();
        public bool WantsInTerrain = true, UsePlacementNormal; public Vector3 WorldNormal = Vector3.Up; public float Within = 45f;
    }

    sealed class BpSock
    {
        public string Cls, Name; public Vector3 Pos; public Quaternion Rot = Quaternion.Identity;
        public bool Male, MaleDummy, Female, FemaleDummy, Mono;
        public Vector3 SelSize = new(2f, 0.1f, 2f), SelCenter = new(0f, 0f, 1f);
        public int Type, Block, RotDeg, RotOff; public bool RestrictRot, RestrictAngle, WantsInside; public float FaceAngle, AngleAllowed = 150f;
        public string TargetName; public string[] Allowed = System.Array.Empty<string>(); public bool UseFemaleRotation = true, CanRotate, AlignToNormal;
        public Vector3 IdealNormal = Vector3.Up; public bool UseTargetNormal = true;
        public readonly List<BpMod> Mods = new();
        public bool IsConstruction => Cls == "ConstructionSocket" || Cls == "ConstructionSocket_Elevator";
    }

    // Listed: how many entries the volume's entityList has, resolved or not (Ids holds the ones that resolved).
    sealed class BpVol { public int Kind; public Vector3 Pos, Center, Size; public Quaternion Rot = Quaternion.Identity; public float Radius, Height; public int Layers, Mode; public HashSet<uint> Ids = new(); public bool Groups; public int Listed; }

    sealed class BpDef
    {
        public string Path, Name, Token = ""; public int Order; public uint Id;
        public readonly List<BpSock> Socks = new(); public readonly List<BpVol> Vols = new(); public readonly List<Vector3> Prox = new();
        public Vector3 RotAmount, BoundsC, BoundsE = Vector3.One; public bool CanRotate; public float MaxPlace = 4f;
    }

    struct BpObb
    {
        public Vector3 C, E; public Quaternion R;
        public BpObb(Vector3 c, Vector3 e, Quaternion r) { C = c; E = new Vector3(Mathf.Abs(e.X), Mathf.Abs(e.Y), Mathf.Abs(e.Z)); R = r; }
        public bool Trace(Vector3 o, Vector3 d, out float t)
        {
            var inv = R.Inverse(); var lo = inv * (o - C); var ld = inv * d;
            float t0 = 0f, t1 = float.MaxValue; t = 0f;
            for (int a = 0; a < 3; a++)
            {
                float oo = lo[a], dd = ld[a], e = E[a];
                if (Mathf.Abs(dd) < 1e-9f) { if (oo < -e || oo > e) return false; continue; }
                float ta = (-e - oo) / dd, tb = (e - oo) / dd;
                if (ta > tb) (ta, tb) = (tb, ta);
                t0 = Mathf.Max(t0, ta); t1 = Mathf.Min(t1, tb);
                if (t0 > t1) return false;
            }
            t = t0; return true;
        }
        public bool Intersects(BpObb b)
        {
            var A = new[] { R * Vector3.Right, R * Vector3.Up, R * new Vector3(0, 0, 1) };
            var B = new[] { b.R * Vector3.Right, b.R * Vector3.Up, b.R * new Vector3(0, 0, 1) };
            var T = b.C - C; var E0 = E;
            bool Sep(Vector3 L)
            {
                if (L.LengthSquared() < 1e-10f) return false;
                float ra = E0.X * Mathf.Abs(A[0].Dot(L)) + E0.Y * Mathf.Abs(A[1].Dot(L)) + E0.Z * Mathf.Abs(A[2].Dot(L));
                float rb = b.E.X * Mathf.Abs(B[0].Dot(L)) + b.E.Y * Mathf.Abs(B[1].Dot(L)) + b.E.Z * Mathf.Abs(B[2].Dot(L));
                return Mathf.Abs(T.Dot(L)) > ra + rb;
            }
            for (int i = 0; i < 3; i++) { if (Sep(A[i]) || Sep(B[i])) return false; }
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) if (Sep(A[i].Cross(B[j]))) return false;
            return true;
        }
        public Vector3 Closest(Vector3 p)
        {
            var l = R.Inverse() * (p - C);
            l = new Vector3(Mathf.Clamp(l.X, -E.X, E.X), Mathf.Clamp(l.Y, -E.Y, E.Y), Mathf.Clamp(l.Z, -E.Z, E.Z));
            return C + R * l;
        }
    }

    sealed class BpTarget
    {
        public bool Valid; public Vector3 RayO, RayD = Vector3.Down; public Inst Ent; public BpDef EntDef; public Vector3 EntPos; public Quaternion EntRot = Quaternion.Identity;
        public BpSock Sock; public bool OnTerrain, Air; public Vector3 Pos, Normal = Vector3.Up, Rot;
        public float Reach; public string AirWhy;   // reach sphere (BuildingReach.cs): 0 = no distance check; AirWhy = floating target, not grounded
        public float Raise;   // editor: m the terrain target was raised above the ground (BuildingRaise.cs)
        public Quaternion WorldRot(bool female) => EntRot * (Sock.Male && Sock.Female && female ? Sock.Rot * BpEuler(new Vector3(180f, 0f, 180f)) : Sock.Rot);
        public Vector3 WorldPos() => EntPos + EntRot * Sock.Pos;
    }

    struct BpPlace { public bool Ok; public Vector3 Pos; public Quaternion Rot; }

    // ---------------------------------------------------------------- Unity maths
    static readonly Vector3 BpFwd = new(0f, 0f, 1f);
    static Quaternion BpEuler(Vector3 e)   // Unity Quaternion.Euler (degrees, Z then X then Y)
    {
        const float d = Mathf.Pi / 180f;
        return new Quaternion(Vector3.Up, e.Y * d) * new Quaternion(Vector3.Right, e.X * d) * new Quaternion(BpFwd, e.Z * d);
    }
    static Quaternion BpLook(Vector3 f, Vector3 up)   // Unity Quaternion.LookRotation
    {
        if (f.LengthSquared() < 1e-12f) return Quaternion.Identity;
        f = f.Normalized();
        var x = up.Cross(f);
        if (x.LengthSquared() < 1e-10f) x = (Mathf.Abs(f.Y) < 0.99f ? Vector3.Up : Vector3.Right).Cross(f);
        x = x.Normalized();
        return new Basis(x, f.Cross(x), f).GetRotationQuaternion();
    }
    static float BpAngle(Vector3 a, Vector3 b) => a.LengthSquared() < 1e-12f || b.LengthSquared() < 1e-12f ? 0f : Mathf.RadToDeg(a.AngleTo(b));
    static Vector3 BpEulerOf(Quaternion u) => GodotQuatToUnityEuler(new Quaternion(-u.X, -u.Y, u.Z, u.W));
    static Vector3 BpMirror(Vector3 v) => new(v.X, v.Y, -v.Z);
    static Quaternion BpMirror(Quaternion q) => new(-q.X, -q.Y, q.Z, q.W);
    static GTransform BpXf(Vector3 p, Quaternion q) => new(new Basis(BpMirror(q).Normalized()), BpMirror(p));
    static (Vector3 p, Quaternion q) BpU(GTransform g) => (BpMirror(g.Origin), BpMirror(g.Basis.Orthonormalized().GetRotationQuaternion()).Normalized());
    static BpObb BpSelectBounds(BpSock s, Vector3 pos, Quaternion rot)
    {
        var r = rot * s.Rot;
        return new BpObb(pos + rot * s.Pos + r * s.SelCenter, s.SelSize * 0.5f, r);
    }

    // ---------------------------------------------------------------- prefab data
    readonly Dictionary<string, BpDef> _bpDefs = new(System.StringComparer.OrdinalIgnoreCase);
    static bool BpIsSocketCls(string c) => c != null && !c.StartsWith("SocketMod") && c != "SocketHandle" && (c.StartsWith("Socket_") || c.EndsWith("Socket") || c.StartsWith("ConstructionSocket"));

    BpDef BpDefFor(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return null;
        if (_bpDefs.TryGetValue(path, out var def)) return def;
        var go = ResolveDataGo(path);
        if (go == null) return null;   // not cached: bundles may load later
        def = BpBuildDef(go, path);
        _bpDefs[path] = def;
        return def;
    }

    BpDef BpBuildDef(GameObject root, string path, bool deployable = false)   // deployable: boat parts (sail, wheel…: Construction* without BuildingBlock)
    {
        var def = new BpDef { Path = path, Name = System.IO.Path.GetFileNameWithoutExtension(path), Order = 9999, Id = pool.TryGetId(path) ?? 0u };
        bool hasCons = false, hasBlock = false;
        void Walk(GameObject g, Vector3 pos, Quaternion rot, List<BpSock> openSocks, BpMod parentGroup, int depth)
        {
            if (g == null || depth > 24) return;
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null) return;
            if (depth > 0)
            {
                var lp = t.m_LocalPosition; var lr = t.m_LocalRotation;
                pos += rot * new Vector3(lp.X, lp.Y, lp.Z);
                rot = (rot * new Quaternion(lr.X, lr.Y, lr.Z, lr.W)).Normalized();
            }
            var socks = openSocks; BpMod myGroup = null;
            foreach (var cp in g.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                string cls = ms.m_ClassName ?? "";
                System.Collections.IDictionary d;
                try { d = mb.ToType(); } catch { continue; }
                if (d == null) continue;
                if ((cls == "Construction" || deployable && cls.StartsWith("Construction_")) && depth == 0)
                {
                    hasCons = true;
                    def.RotAmount = GetVec3(d, "rotationAmount", Vector3.Zero);
                    def.CanRotate = GetF(d, "canRotateBeforePlacement", 0f) > 0.5f;
                    def.MaxPlace = Mathf.Clamp(GetF(d, "maxplaceDistance", 4f), 1f, 50f);
                    if (d["info"] is System.Collections.IDictionary info)
                    {
                        if (info["name"] is System.Collections.IDictionary nm && nm["legacyEnglish"] is string en && en != "") def.Name = en;
                        if (info["name"] is System.Collections.IDictionary nt && nt["token"] is string tk) def.Token = tk;
                        def.Order = (int)GetF(info, "order", 9999f);
                    }
                }
                else if ((cls == "BuildingBlock" || cls == "BoatBuildingBlock") && depth == 0)
                {
                    hasBlock = true;
                    if (d["bounds"] is System.Collections.IDictionary b) { def.BoundsC = GetVec3(b, "m_Center", Vector3.Zero); def.BoundsE = GetVec3(b, "m_Extent", Vector3.One).Abs(); }
                }
                else if (BpIsSocketCls(cls))
                {
                    var s = new BpSock
                    {
                        Cls = cls, Name = d["socketName"] as string ?? g.m_Name, Pos = pos, Rot = rot,
                        Male = GetF(d, "male", 1f) > 0.5f, MaleDummy = GetF(d, "maleDummy", 0f) > 0.5f, Female = GetF(d, "female", 0f) > 0.5f,
                        FemaleDummy = GetF(d, "femaleDummy", 0f) > 0.5f, Mono = GetF(d, "monogamous", 0f) > 0.5f,
                        SelSize = GetVec3(d, "selectSize", new Vector3(2f, 0.1f, 2f)), SelCenter = GetVec3(d, "selectCenter", new Vector3(0f, 0f, 1f)),
                        Type = (int)GetF(d, "socketType", 0f), Block = (int)GetF(d, "blockType", 0f), RotDeg = (int)GetF(d, "rotationDegrees", 0f), RotOff = (int)GetF(d, "rotationOffset", 0f),
                        RestrictRot = GetF(d, "restrictPlacementRotation", 0f) > 0.5f, RestrictAngle = GetF(d, "restrictPlacementAngle", 0f) > 0.5f,
                        FaceAngle = GetF(d, "faceAngle", 0f), AngleAllowed = GetF(d, "angleAllowed", 150f), WantsInside = GetF(d, "wantsInside", 0f) > 0.5f,
                        TargetName = d["targetSocketName"] as string, UseFemaleRotation = GetF(d, "useFemaleRotation", 1f) > 0.5f, CanRotate = GetF(d, "canRotate", 0f) > 0.5f,
                        AlignToNormal = GetF(d, "alignToNormal", 0f) > 0.5f, IdealNormal = GetVec3(d, "idealPlacementNormal", Vector3.Up), UseTargetNormal = GetF(d, "useTargetNormal", 1f) > 0.5f,
                    };
                    if (d["allowedMaleSockets"] is System.Collections.IList al) s.Allowed = al.Cast<object>().Select(o => o as string).Where(o => o != null).ToArray();
                    def.Socks.Add(s);
                    socks = new List<BpSock>(openSocks) { s };
                }
                else if (cls.StartsWith("SocketMod", System.StringComparison.Ordinal))
                {
                    var m = new BpMod { Cls = cls, Pos = pos, Group = parentGroup, WantsInTerrain = GetF(d, "wantsInTerrain", 1f) > 0.5f, WorldNormal = GetVec3(d, "worldNormal", Vector3.Up),
                        Within = GetF(d, "withinDegrees", 45f), UsePlacementNormal = GetF(d, "usePlacementNormal", 0f) > 0.5f };
                    parentGroup?.Children.Add(m);
                    if (cls == "SocketMod_Grouping") myGroup = m;
                    foreach (var s in socks) s.Mods.Add(m);
                }
                else if (cls == "DeployVolumeOBB" || cls == "DeployVolumeSphere" || cls == "DeployVolumeCapsule")
                {
                    var v = new BpVol { Kind = cls == "DeployVolumeOBB" ? 0 : cls == "DeployVolumeSphere" ? 1 : 2, Pos = pos, Rot = rot, Layers = d["layers"] is System.Collections.IDictionary lm ? (int)GetF(lm, "m_Bits", 0f) : 0, Mode = (int)GetF(d, "entityMode", 0f) };
                    if (v.Kind == 0 && d["bounds"] is System.Collections.IDictionary bb) { v.Center = GetVec3(bb, "m_Center", Vector3.Zero); v.Size = GetVec3(bb, "m_Extent", Vector3.One * 0.5f).Abs() * 2f; }
                    else { v.Center = GetVec3(d, "center", Vector3.Zero); v.Radius = GetF(d, "radius", 0.5f); v.Height = GetF(d, "height", 1f); }
                    if (d["entityList"] is System.Collections.IList el)
                    {
                        v.Listed = el.Count;
                        foreach (var e in el)
                            if (e is System.Collections.IDictionary pp && BpRefPrefabId(pp, mb.assetsFile) is uint id && id != 0) v.Ids.Add(id);
                    }
                    v.Groups = d["entityGroups"] is System.Collections.IList eg && eg.Count > 0;
                    def.Vols.Add(v);
                }
                else if (cls == "BuildingProximity") def.Prox.Add(pos);
            }
            foreach (var ch in t.m_Children)
                if (ch.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo, pos, rot, socks, myGroup, depth + 1);
        }
        Walk(root, Vector3.Zero, Quaternion.Identity, new List<BpSock>(), null, 0);
        return hasCons && (hasBlock || deployable) && def.Socks.Count > 0 ? def : null;
    }

    // DeployVolume.entityList entry (PPtr to a BaseEntity component) -> that entity's prefabID.
    // Why the second lookup: prefabID is not a serialized field (the game fills it in at run time from the prefab's path), so
    // reading it from the component never worked and every entityList came back empty. The referenced component sits on
    // the root GameObject of the listed prefab, so the id now comes from that object's asset path (BundleIndex.PathOfObject).
    uint? BpRefPrefabId(System.Collections.IDictionary pp, SerializedFile file)
    {
        try
        {
            long pid = System.Convert.ToInt64(pp["m_PathID"]); int fid = System.Convert.ToInt32(pp["m_FileID"]);
            if (pid == 0 || !new PPtr<AssetStudio.Object>(fid, pid, file).TryGet(out var o) || o is not MonoBehaviour emb) return null;
            var t = emb.ToType();
            if (t != null && t.Contains("prefabID") && System.Convert.ToUInt32(t["prefabID"]) is uint serialized && serialized != 0) return serialized;
            if (!emb.m_GameObject.TryGet(out var go)) return null;
            string path = bundles.PathOfObject(go.assetsFile, go.m_PathID) ?? (go.m_Name != null && go.m_Name.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase) ? go.m_Name : BpBlockPathByName(go.m_Name));
            if (path == null) return null;
            return pool.TryGetId(path) ?? (pathToId.TryGetValue(path, out var known) ? known : null);
        }
        catch { return null; }
    }

    // A building block prefab under BpRoot whose file name is this name, when exactly one has it. Used for entityList
    // entries that point into another bundle file, whose root object is named "floor" or "roof" and is not listed in
    // m_Container. Only building blocks are matched (the lists name the blocks a volume blocks), and an ambiguous name is
    // left unresolved rather than guessed.
    Dictionary<string, string> _bpBlockByName;
    string BpBlockPathByName(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_bpBlockByName == null || _bpBlockByName.Count == 0)
        {
            _bpBlockByName = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var p in _allPaths)
            {
                if (!p.StartsWith(BpRoot, System.StringComparison.OrdinalIgnoreCase) || !p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)) continue;
                string n = System.IO.Path.GetFileNameWithoutExtension(p);
                _bpBlockByName[n] = _bpBlockByName.ContainsKey(n) ? "" : p;
            }
        }
        return _bpBlockByName.TryGetValue(name, out var path) && path != "" ? path : null;
    }

    // ---------------------------------------------------------------- sockets (Socket_Base & subclasses)
    static bool BpCompatible(BpSock a, BpSock b)
    {
        if (b == null || (!b.Male && !a.Male) || (!b.Female && !a.Female) || b.Cls != a.Cls) return false;
        if (!a.IsConstruction) return true;
        return a.Type != 0 && b.Type != 0 && a.Type == b.Type && a.Block == b.Block;
    }

    static bool BpCanConnect(BpSock a, Vector3 pa, Quaternion ra, BpSock b, Vector3 pb, Quaternion rb)
    {
        if (!BpCompatible(a, b)) return false;
        if (a.IsConstruction)
        {
            if ((pa + ra * a.Pos).DistanceTo(pb + rb * b.Pos) > 0.02f) return false;
            var v1 = ra * a.Rot * BpFwd; var v2 = rb * b.Rot * BpFwd;
            float n = BpAngle(v1, v2);
            if (a.Male && a.Female) n = Mathf.Min(n, BpAngle(-v1, v2));
            if (b.Male && b.Female) n = Mathf.Min(n, BpAngle(v1, -v2));
            return n <= 2f;
        }
        if (a.Cls == "CornerSocket" && BpAngle(ra * a.Rot * BpFwd, rb * b.Rot * BpFwd) > 2f) return false;
        if (a.Cls == "NeighbourSocket" || a.Cls == "StabilitySocket" || a.Cls == "CornerSocket") return BpSelectBounds(a, pa, ra).Intersects(BpSelectBounds(b, pb, rb));
        return true;
    }

    static bool BpTestTarget(BpSock m, BpTarget t)
    {
        switch (m.Cls)
        {
            case "Socket_Terrain": case "Socket_Free": case "Socket_Free_Snappable": return t.OnTerrain;
            case "NeighbourSocket": case "StabilitySocket": case "CornerSocket": return false;
            case "Socket_BoatBuildingNetting": return false;   // the boat planner places first hulls on the sea itself (BoatPlanner.cs)
            case "Socket_Specific": return t.Sock != null && t.Sock.Cls == "Socket_Specific_Female" && t.Sock.Allowed.Contains(m.TargetName);
        }
        if (t.Sock == null) return false;
        return !m.IsConstruction || BpCompatible(m, t.Sock);
    }

    BpPlace BpDoPlacement(BpSock m, BpTarget t)
    {
        var res = new BpPlace();
        switch (m.Cls)
        {
            case "Socket_Terrain":
            {
                float ey = BpEulerOf(m.Rot).Y;
                var dir = new Vector3(t.RayD.X, 0f, t.RayD.Z).Normalized();
                var q = BpLook(dir, m.AlignToNormal ? t.Normal : Vector3.Up) * BpEuler(new Vector3(0f, ey, 0f)) * BpEuler(t.Rot);
                return new BpPlace { Ok = true, Rot = q, Pos = t.Pos - q * m.Pos };
            }
            case "Socket_Free": case "Socket_Free_Snappable":
            {
                Quaternion q;
                if (m.UseTargetNormal)
                {
                    var nrm = t.Normal; var upw = m.IdealNormal;
                    var nd = (t.Pos - t.RayO).Normalized();
                    upw = nd.Lerp(m.IdealNormal, Mathf.Abs(nd.Dot(nrm)));
                    q = BpLook(nrm, upw) * m.Rot.Inverse() * BpEuler(t.Rot);
                }
                else { var nd = t.Pos - t.RayO; nd.Y = 0f; q = BpLook(nd.Normalized(), m.IdealNormal) * BpEuler(t.Rot); }
                return new BpPlace { Ok = true, Rot = q, Pos = t.Pos - q * m.Pos };
            }
            case "Socket_Specific":
            {
                var fq = t.Sock.Male && t.Sock.Female ? t.Sock.Rot * BpEuler(new Vector3(180f, 0f, 180f)) : t.Sock.Rot;
                var v = t.EntPos + t.EntRot * t.Sock.Pos;
                Quaternion q2;
                if (m.UseFemaleRotation) q2 = t.EntRot * fq;
                else { var a = new Vector3(v.X, 0f, v.Z); var b = new Vector3(t.RayO.X, 0f, t.RayO.Z); q2 = BpLook((a - b).Normalized(), Vector3.Up) * fq; }
                var q3 = q2 * m.Rot.Inverse();
                if (m.CanRotate) q3 *= BpEuler(t.Rot);
                return new BpPlace { Ok = true, Rot = q3, Pos = v - q3 * m.Pos };
            }
        }
        if (!m.IsConstruction)
        {
            var q = BpLook(t.Normal, Vector3.Up) * BpEuler(t.Rot);
            return new BpPlace { Ok = true, Rot = q, Pos = t.Pos - q * m.Pos };
        }
        // ConstructionSocket.DoPlacement
        if (t.Ent == null || t.Sock == null) return res;
        if (t.Sock.IsConstruction && !BpCompatible(m, t.Sock)) return res;
        var vec = t.WorldPos(); var quat = t.WorldRot(true);
        if (m.RotDeg > 0 && (!t.Sock.IsConstruction || !t.Sock.RestrictRot))
        {
            float best = float.MaxValue, bestI = 0f;
            for (int i = 0; i < 360; i += m.RotDeg)
            {
                float a = BpAngle(t.RayD, BpEuler(new Vector3(0f, m.RotOff + i, 0f)) * quat * Vector3.Up);
                if (a < best) { best = a; bestI = i; }
            }
            for (int j = 0; j < 360; j += m.RotDeg)
            {
                var q6 = BpEuler(t.Rot) * BpEuler(new Vector3(0f, m.RotOff + j + bestI, 0f)) * (quat * m.Rot.Inverse());
                var pl = new BpPlace { Ok = true, Rot = q6, Pos = vec - q6 * m.Pos };
                if (BpCheckMods(m, pl, out _)) return pl;
            }
        }
        var q7 = quat * m.Rot.Inverse();
        if (m.Type is 13 or 4 or 10 or 14 or 11 or 12) q7 *= BpEuler(t.Rot);   // ShouldInheritFemaleSocketRotation: WallFrame Doorway FloorFrameTriangle FloorFrame Window Shutters
        if (m.RestrictAngle)
        {
            var qa = BpEuler(new Vector3(0f, m.FaceAngle, 0f)) * quat;
            float n = BpAngle(new Vector3(t.RayD.X, 0f, t.RayD.Z), qa * BpFwd);
            if (n > m.AngleAllowed * 0.5f || n < m.AngleAllowed * -0.5f) return res;
        }
        return new BpPlace { Ok = true, Rot = q7, Pos = vec - q7 * m.Pos };
    }

    // SocketMod_TerrainCheck.IsInTerrain without World-layer colliders (rocks/monuments): below the terrain surface.
    bool BpInTerrain(Vector3 u)
    {
        if (Mathf.Abs(u.X) > _terrHalf || Mathf.Abs(u.Z) > _terrHalf) return false;
        return SampleTerrain(u.X, -u.Z) > u.Y || BpWorldBelow(BpMirror(u));   // + World-layer colliders (BuildingRay.cs)
    }

    bool BpModPasses(BpMod m, BpPlace pl)
    {
        switch (m.Cls)
        {
            case "SocketMod_TerrainCheck": return BpInTerrain(pl.Pos + pl.Rot * m.Pos) == m.WantsInTerrain;
            case "SocketMod_AngleCheck":
            {
                float n = BpAngle(m.WorldNormal, pl.Rot * (m.UsePlacementNormal ? BpFwd : Vector3.Up));
                return m.UsePlacementNormal ? n >= m.Within : n < m.Within;
            }
            case "SocketMod_Grouping": return m.Children.Count == 0 || m.Children.Any(c => BpModPasses(c, pl));
            default: return true;   // boat netting, water, area/sphere checks of deployables: not modelled
        }
    }

    bool BpCheckMods(BpSock s, BpPlace pl, out string err)
    {
        err = null;
        foreach (var m in s.Mods)
            if (m.Group == null && !BpModPasses(m, pl))
            {
                err = m.Cls switch
                {
                    "SocketMod_TerrainCheck" => m.WantsInTerrain ? "Not in terrain" : "Too deep in terrain",
                    "SocketMod_Grouping" => "Too deep in terrain",
                    "SocketMod_AngleCheck" => "Invalid angle",
                    _ => m.Cls,
                };
                return false;
            }
        return true;
    }

    // ---------------------------------------------------------------- live blocks
    readonly List<Inst> _bpBlocks = new();
    int _bpBlocksStamp = -1;

    List<Inst> BpBlocks()
    {
        int stamp = instances.Count * 7919 + _undoTop;
        if (stamp == _bpBlocksStamp) return _bpBlocks;
        _bpBlocksStamp = stamp;
        _bpBlocks.Clear();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (p != null && p.StartsWith(_bpBoatMode ? BoatRoot : BpRoot, System.StringComparison.OrdinalIgnoreCase) && BpDefFor(p) != null) _bpBlocks.Add(ins);   // boat planner: boat blocks (BoatPlanner.cs)
        }
        return _bpBlocks;
    }

    // Construction-layer colliders (layer 21, not triggers) of a block skin in skin-root Unity space: primitive colliders as
    // boxes, mesh colliders as triangle soups (PhysX overlaps non-convex meshes by their surface, so do we).
    sealed class BpCols { public readonly List<BpObb> Boxes = new(); public readonly List<Vector3[]> Meshes = new(); public readonly List<BpObb> MeshBounds = new(); }
    readonly Dictionary<string, BpCols> _bpSkinCols = new(System.StringComparer.OrdinalIgnoreCase);

    BpCols BpSkinColliders(string skinPath)
    {
        if (_bpSkinCols.TryGetValue(skinPath, out var cols)) return cols;
        cols = new BpCols();
        var renderTris = new List<Vector3[]>(); var renderBounds = new List<BpObb>();
        void Walk(GameObject g, Vector3 pos, Quaternion rot, Vector3 scl, int depth)
        {
            if (g == null || depth > 24) return;
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || (depth > 0 && !g.m_IsActive)) return;
            if (depth > 0)
            {
                var lp = t.m_LocalPosition; var lr = t.m_LocalRotation; var ls = t.m_LocalScale;
                pos += rot * (scl * new Vector3(lp.X, lp.Y, lp.Z));
                rot = (rot * new Quaternion(lr.X, lr.Y, lr.Z, lr.W)).Normalized();
                scl *= new Vector3(ls.X, ls.Y, ls.Z);
            }
            void AddMesh(ArrayMesh am, List<Vector3[]> into, List<BpObb> bounds)
            {
                if (am == null) return;
                var f = am.GetFaces();
                if (f.Length < 3) return;
                var arr = new Vector3[f.Length]; var mn = Vector3.One * float.MaxValue; var mx = -mn;
                for (int i = 0; i < f.Length; i++) { var w = pos + rot * (scl * BpMirror(f[i])); arr[i] = w; mn = mn.Min(w); mx = mx.Max(w); }
                into.Add(arr); bounds.Add(new BpObb((mn + mx) * 0.5f, (mx - mn) * 0.5f + Vector3.One * 0.01f, Quaternion.Identity));
            }
            if (g.m_Layer == 21 || g.m_Layer == 27 && IsBoatBlockPath(skinPath))   // boat skins are on layer 27 (BoatBlocks.cs)
            {
                foreach (var c in ReadColliderTemplates(g))
                {
                    if (c.Trigger || !c.Enabled) continue;
                    if (c.Kind != 3) { cols.Boxes.Add(new BpObb(pos + rot * (scl * BpMirror(c.Center)), scl * c.Size * 0.5f, rot)); continue; }
                    ASM m = null; ArrayMesh cm = null;
                    if (ColMeshInShim(c.ColMesh)) cm = ColMeshOf(c.ColMesh);   // FerritePlay.cs
                    else if (c.ColMesh != null) c.ColMesh.TryGet(out m);
                    if (cm == null && m == null) GoMesh(g, out m);   // GoMesh.cs
                    AddMesh(cm ?? (m != null ? GetArrayMesh(m) : null), cols.Meshes, cols.MeshBounds);
                }
                // client bundles ship building skins without colliders: the LOD0 render mesh stands in for them
                string nm = g.m_Name ?? "";
                if (!System.Text.RegularExpressions.Regex.IsMatch(nm, "LOD[1-9]$|shadow", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    && GoMesh(g, out ASM rm)) AddMesh(GetArrayMesh(rm), renderTris, renderBounds);
            }
            foreach (var ch in t.m_Children)
                if (ch.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo, pos, rot, scl, depth + 1);
        }
        var go = ResolveDataGo(skinPath);
        if (go != null) Walk(go, Vector3.Zero, Quaternion.Identity, Vector3.One, 0);
        if (cols.Boxes.Count == 0 && cols.Meshes.Count == 0) { cols.Meshes.AddRange(renderTris); cols.MeshBounds.AddRange(renderBounds); }
        _bpSkinCols[skinPath] = cols;
        return cols;
    }

    // The skin root and its drawn conditional models (the actual wall/floor meshes + colliders live in those).
    IEnumerable<(Vector3 p, Quaternion q, BpCols cols)> BpSkinParts(Node3D skin)
    {
        string sp = skin.GetMeta("rb_block_path", "").AsString();
        if (sp != "") yield return (Vector3.Zero, Quaternion.Identity, BpSkinColliders(sp));
        foreach (var ch in skin.GetChildren())
            if (ch is Node3D cn && cn.GetMeta("rb_block_path", "").AsString() is string cp && cp != "")
            {
                var (p, q) = BpU(cn.Transform);
                yield return (p, q, BpSkinColliders(cp));
            }
    }

    static Vector3 BpClosestOnTri(Vector3 p, Vector3 a, Vector3 b, Vector3 c)   // Ericson, Real-Time Collision Detection 5.1.5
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
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
        float den = 1f / (va + vb + vc);
        return a + ab * (vb * den) + ac * (vc * den);
    }

    static bool BpTriBox(BpObb box, Vector3 a, Vector3 b, Vector3 c)   // triangle/box separating-axis test in the box frame
    {
        var inv = box.R.Inverse(); var e = box.E;
        Vector3 v0 = inv * (a - box.C), v1 = inv * (b - box.C), v2 = inv * (c - box.C);
        Vector3 f0 = v1 - v0, f1 = v2 - v1, f2 = v0 - v2;
        bool Sep(Vector3 ax)
        {
            if (ax.LengthSquared() < 1e-12f) return false;
            float p0 = v0.Dot(ax), p1 = v1.Dot(ax), p2 = v2.Dot(ax);
            float r = e.X * Mathf.Abs(ax.X) + e.Y * Mathf.Abs(ax.Y) + e.Z * Mathf.Abs(ax.Z);
            return Mathf.Max(p0, Mathf.Max(p1, p2)) < -r || Mathf.Min(p0, Mathf.Min(p1, p2)) > r;
        }
        foreach (var u in new[] { Vector3.Right, Vector3.Up, BpFwd })
        {
            if (Sep(u)) return false;
            if (Sep(u.Cross(f0)) || Sep(u.Cross(f1)) || Sep(u.Cross(f2))) return false;
        }
        return !Sep(f0.Cross(f1));
    }

    // DeployVolume.Check against the Construction-layer colliders of nearby blocks (other layers: terrain/world colliders, not modelled).
    // Volumes are shrunk by 1 cm so flush neighbours (touching faces) do not count.
    Inst BpVolumeHit(BpDef def, BpPlace pl, IEnumerable<Inst> near)
    {
        foreach (var v in def.Vols)
        {
            if ((v.Layers & BpConstructionLayer) == 0) continue;
            var c = pl.Pos + pl.Rot * (v.Rot * v.Center + v.Pos);
            var r = pl.Rot * v.Rot;
            foreach (var ins in near)
            {
                uint id = ins.Id != 0 ? ins.Id : (pool.TryGetId(InstPath(ins)) ?? 0u);
                bool listed = v.Ids.Contains(id);
                // Why Listed and not Ids.Count: a volume with a list whose entries didn't resolve used to count as a volume with
                // no list, which the game applies to every block. "volume_floorframes" on a foundation is an include list (it
                // only blocks floor frames), so with its two entries unresolved it blocked everything, including the foundation
                // corner to corner with a new one. That refused the foundation that finishes an L of three with "Not enough
                // space (foundation)", which the game allows. Only a volume with no list at all applies to every block now.
                bool apply = v.Listed == 0 && !v.Groups ? true : v.Mode == 1 ? listed : !listed;
                if (!apply) continue;
                var skin = ins.Node.GetNodeOrNull<Node3D>("BlockSkin");
                if (skin == null) continue;
                var (ip, iq) = BpU(ins.Node.GlobalTransform * skin.Transform);
                var iinv = iq.Inverse();
                Vector3 lc = iinv * (c - ip); Quaternion lr = iinv * r;   // volume in the skin's frame
                foreach (var part in BpSkinParts(skin))
                {
                    var pinv = part.q.Inverse();
                    if (BpShapeHits(v, pinv * (lc - part.p), pinv * lr, part.cols)) return ins;
                }
            }
        }
        return null;
    }

    static bool BpShapeHits(BpVol v, Vector3 c, Quaternion r, BpCols cols)
    {
        const float inset = 0.01f;
        var spheres = new List<(Vector3 p, float rad)>();
        BpObb vb = default;
        if (v.Kind == 0) vb = new BpObb(c, (v.Size * 0.5f - Vector3.One * inset).Max(Vector3.One * 0.001f), r);
        else if (v.Kind == 1) spheres.Add((c, Mathf.Max(0.001f, v.Radius - inset)));
        else for (int k = 0; k <= 8; k++) spheres.Add((c + r * Vector3.Up * (Mathf.Max(0f, v.Height - 2f * v.Radius) * (k / 8f - 0.5f)), Mathf.Max(0.001f, v.Radius - inset)));
        foreach (var b in cols.Boxes)
            if (v.Kind == 0 ? b.Intersects(vb) : spheres.Any(s => b.Closest(s.p).DistanceTo(s.p) < s.rad)) return true;
        for (int m = 0; m < cols.Meshes.Count; m++)
        {
            var mb = cols.MeshBounds[m];
            if (v.Kind == 0 ? !mb.Intersects(vb) : !spheres.Any(s => mb.Closest(s.p).DistanceTo(s.p) < s.rad)) continue;
            var tri = cols.Meshes[m];
            for (int i = 0; i + 2 < tri.Length; i += 3)
            {
                if (v.Kind == 0) { if (BpTriBox(vb, tri[i], tri[i + 1], tri[i + 2])) return true; }
                else foreach (var s in spheres) if (BpClosestOnTri(s.p, tri[i], tri[i + 1], tri[i + 2]).DistanceTo(s.p) < s.rad) return true;
            }
        }
        return false;
    }


    // BuildingProximity.Check (the CanBuild / two-building parts need players and privileges: not modelled).
    BpDef BpProximityHit(BpDef def, BpPlace pl, IEnumerable<Inst> near)
    {
        foreach (var ins in near)
        {
            var od = BpDefFor(InstPath(ins));
            if (od == null) continue;
            var (op, oq) = BpU(ins.Node.GlobalTransform);
            var a = BpProximity(def, pl.Pos, pl.Rot, od, op, oq); var b = BpProximity(od, op, oq, def, pl.Pos, pl.Rot);
            if (!(a.hit || b.hit)) continue;
            var line = a.d2 <= b.d2 ? a.line : b.line;
            var v = line.b - line.a;
            if (!(Mathf.Abs(v.Y) > 1.49f) && !(Mathf.Sqrt(v.X * v.X + v.Z * v.Z) > 1.49f)) return od;
        }
        return null;
    }

    static (bool hit, bool conn, (Vector3 a, Vector3 b) line, float d2) BpProximity(BpDef c1, Vector3 p1, Quaternion r1, BpDef c2, Vector3 p2, Quaternion r2)
    {
        foreach (var s in c1.Socks)
            if (s.IsConstruction) foreach (var o in c2.Socks) if (BpCanConnect(s, p1, r1, o, p2, r2)) return (false, true, default, float.MaxValue);
        foreach (var s in c1.Socks)
            if (s.Cls == "NeighbourSocket" || s.Cls == "StabilitySocket") foreach (var o in c2.Socks) if (BpCanConnect(s, p1, r1, o, p2, r2)) return (false, true, default, float.MaxValue);
        bool hit = false; (Vector3, Vector3) line = default; float best = float.MaxValue;
        if (c1.Prox.Count != 0)
            foreach (var s in c1.Socks)
            {
                if (!s.IsConstruction || s.Type != 5) continue;
                var pa = p1 + r1 * s.Pos;
                foreach (var pr in c2.Prox)
                {
                    var pb = p2 + r2 * pr; float d2 = (pb - pa).LengthSquared();
                    if (d2 < best) { hit = true; line = (pa, pb); best = d2; }
                }
            }
        return (hit, false, line, best);
    }

    // EntityLink occupancy: a monogamous female socket is taken once any neighbour socket CanConnect to it.
    bool BpOccupied(BpTarget t, IEnumerable<Inst> near)
    {
        if (t.Ent == null || t.Sock == null || !t.Sock.Mono) return false;
        foreach (var ins in near)
        {
            if (ins == t.Ent) continue;
            var od = BpDefFor(InstPath(ins));
            if (od == null) continue;
            var (op, oq) = BpU(ins.Node.GlobalTransform);
            foreach (var s in od.Socks)
                if (BpCanConnect(t.Sock, t.EntPos, t.EntRot, s, op, oq) || BpCanConnect(s, op, oq, t.Sock, t.EntPos, t.EntRot)) return true;
        }
        return false;
    }

    List<Inst> BpNear(Vector3 u, float radius)
    {
        var g = BpMirror(u); float r2 = radius * radius;
        return BpBlocks().Where(i => i.Node.GlobalPosition.DistanceSquaredTo(g) <= r2).ToList();
    }

    // Construction.UpdatePlacement: first male socket whose placement passes every modelled check. `fail` = last tried placement.
    bool BpUpdatePlacement(BpDef def, BpTarget t, bool free, out BpPlace pl, out BpPlace fail, out string err)
    {
        pl = default; fail = default; err = t.Valid ? "No socket fits here" : "Nothing to attach to";
        if (!t.Valid) return false;
        var near = BpNear(t.Ent != null ? t.WorldPos() : t.Pos, 14f);
        foreach (var m in def.Socks)
        {
            if (!m.Male || m.MaleDummy || !BpTestTarget(m, t)) continue;
            if (!free && BpOccupied(t, near)) { err = "Socket occupied"; continue; }
            var p = BpDoPlacement(m, t);
            if (!p.Ok) continue;
            fail = p;
            if (free) { pl = p; err = null; return true; }
            if (t.AirWhy != null) { err = t.AirWhy; continue; }   // floating on the reach sphere / not grounded (BuildingReach.cs)
            if (t.Reach > 0f && p.Pos.DistanceTo(t.RayO) > t.Reach + 1f) { err = "Too far away"; continue; }
            if (!BpCheckMods(m, p, out var me)) { err = me; continue; }
            var vh = BpVolumeHit(def, p, near);
            if (vh != null) { err = "Not enough space (" + System.IO.Path.GetFileNameWithoutExtension(InstPath(vh)) + ")"; continue; }
            var ph = BpProximityHit(def, p, near);
            if (ph != null) { err = "Too close to " + ph.Name; continue; }
            pl = p; err = null; return true;
        }
        return false;
    }

    // Client-side target: nearest free female socket box under the ray that this block has a male socket for, else the terrain.
    BpTarget BpAcquire(BpDef def, Vector3 gO, Vector3 gD, Vector3 rot)
    {
        var t = new BpTarget { RayO = BpMirror(gO), RayD = BpMirror(gD).Normalized(), Rot = rot };
        bool floating = BpFloating; Vector3 gAir = default;   // free placement off the ground (BuildingFloat.cs)
        float reach = floating ? 2000f : BpReach(def);   // the game's reach sphere around the eye (BuildingReach.cs)
        if (!floating) t.Reach = reach;
        bool solid = BpRaySolid(gO, gD, reach, out float tSolid, out var gHit, out var gNrm, out bool ground, out _);   // first solid surface (BuildingRay.cs)
        float tTerr = solid ? tSolid : float.MaxValue;
        bool air = floating && BpRayAir(gO, gD, out gAir);
        var cands = new List<(float d, Inst ins, BpDef od, Vector3 p, Quaternion q, BpSock s, Vector3 hit)>();
        float maxT = floating ? Mathf.Min(Mathf.Min(tTerr, air ? gO.DistanceTo(gAir) : float.MaxValue) + 2f, reach) : solid ? Mathf.Min(tSolid + 0.25f, reach) : reach;
        foreach (var ins in BpBlocks())
        {
            var gp = ins.Node.GlobalPosition;
            float along = (gp - gO).Dot(gD);
            if (along < -8f || along > maxT + 8f) continue;
            if ((gO + gD * along).DistanceTo(gp) > 9f) continue;
            var od = BpDefFor(InstPath(ins));
            var (op, oq) = BpU(ins.Node.GlobalTransform);
            foreach (var s in od.Socks)
            {
                if (!s.Female || s.FemaleDummy) continue;
                var probe = new BpTarget { Sock = s, Valid = true };
                if (!def.Socks.Any(m => m.Male && !m.MaleDummy && BpTestTarget(m, probe))) continue;
                if (BpSelectBounds(s, op, oq).Trace(t.RayO, t.RayD, out float d) && d <= maxT) cands.Add((d, ins, od, op, oq, s, t.RayO + t.RayD * d));
            }
        }
        foreach (var c in cands.OrderBy(c => c.d))
        {
            var st = new BpTarget { Valid = true, RayO = t.RayO, RayD = t.RayD, Rot = rot, Ent = c.ins, EntDef = c.od, EntPos = c.p, EntRot = c.q, Sock = c.s, Pos = c.hit };
            if (BpOccupied(st, BpNear(st.WorldPos(), 14f))) continue;
            return st;
        }
        if (air) { t.Valid = true; t.OnTerrain = true; t.Air = true; t.Pos = BpMirror(gAir); t.Normal = Vector3.Up; }
        else if (!floating && solid && ground)
        {
            t.Valid = true; t.OnTerrain = true; t.Pos = BpMirror(gHit); t.Normal = BpMirror(gNrm);
            BpApplyRaise(t);   // BuildingRaise.cs
        }
        else if (!floating) BpReachPoint(t, solid ? gHit : gO + gD * reach, solid);
        return t;
    }
}

public partial class Main
{
    // ModelConditionTest_True / _False reference another ConditionalModel of the skin (RunTests on it, negated for False):
    // e.g. roof.full = !roof.left && !roof.right, so an isolated roof draws its full slab. Other tests: CondTestPasses.
    bool CondTestPassesRef(string cls, System.Collections.IDictionary t, MonoBehaviour mb, int depth = 0)
    {
        if (_bpCondCtx != null && BpCondTest(cls, t, mb) is bool linked) return linked;   // neighbour-aware (BuildingJoins.cs)
        if (cls == "ModelConditionTest_Wallpaper" && BuildingSkinsWallTest(t) is bool wp) return wp;   // BuildingSkins.cs: the block's wallpapers
        bool isTrue = cls == "ModelConditionTest_True";
        if ((isTrue || cls == "ModelConditionTest_False") && depth < 6 && t?["reference"] is System.Collections.IDictionary pp)
        {
            try
            {
                long pid = System.Convert.ToInt64(pp["m_PathID"]); int fid = System.Convert.ToInt32(pp["m_FileID"]);
                if (pid != 0 && new PPtr<AssetStudio.Object>(fid, pid, mb.assetsFile).TryGet(out var o) && o is MonoBehaviour cm && cm.m_GameObject.TryGet(out var go))
                {
                    go.EnsureLinks();
                    bool all = true;
                    foreach (var cp in go.m_Components)
                    {
                        if (!cp.TryGet(out var c) || c is not MonoBehaviour tm || !tm.m_Script.TryGet(out var ms)) continue;
                        string tc = ms.m_ClassName ?? "";
                        if (!tc.StartsWith("ModelConditionTest_", System.StringComparison.Ordinal)) continue;
                        System.Collections.IDictionary tt = null;
                        try { tt = tm.ToType(); } catch { }
                        if (!CondTestPassesRef(tc, tt, tm, depth + 1)) { all = false; break; }
                    }
                    return isTrue ? all : !all;
                }
            }
            catch { }
        }
        return CondTestPasses(cls, t);
    }
}

public partial class Main
{
}
