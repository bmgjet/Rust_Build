using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using RustBuild.Core;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Entities nested in monuments that the client no longer ships (Rust update of 2026-11-06): the client copy of
// nuclear_missile_silo used to carry its 96 nested entities (silo hatch door.hinged.NMS_hatch, blast doors, elevators,
// CCTV, phone booth, toilets…); now it carries none, and the game draws each from its own prefab once the server spawns
// it. The editor built only the client copy, so they were gone. Each /autospawn/ prefab's outermost nested entities
// (prefab path from the entity's prefabID, transform relative to the prefab root) are read from the server's asset
// scenes in the same pass as the spawner table (MonumentSpawns.cs; cached per server build) or, without a server folder,
// from the copy shipped in data/. A prefab build adds every entity the client copy lacks (an older client still has
// them: same name within 0.25 m = already drawn), each built from its own prefab with its own LOD (EntLodOwn).
public partial class Main
{
    sealed record SrvEnt(string Name, string Path, uint Pid, Transform3D Xf);

    Dictionary<string, List<SrvEnt>> _srvEnts;
    string _srvEntSource = "";
    readonly object _srvEntLock = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(SerializedFile, long), List<(string name, Vector3 pos)>> _srvEntClient = new();
    bool _srvEntOff;   // A/B: build the client copy only
    int _srvEntBuilt;
    const string SrvEntFile = "monument_entities.txt";
    static string SrvEntCachePath => Path.Combine(UserDataDir, "server_" + SrvEntFile);


    // ------------------------------------------------------------------ table
    void SetServerEntities(Dictionary<string, List<SrvEnt>> map, string source)
    {
        lock (_srvEntLock) { _srvEnts = map; _srvEntSource = source; }
        PlaceTplClear();   // PlaceTpl.cs: templates built without them
        GD.Print($"[srvent] {map.Count} prefabs with {map.Values.Sum(l => l.Count)} nested server entities ({source})");
    }

    // The server cache when it belongs to `sig`, else null.
    static Dictionary<string, List<SrvEnt>> ReadServerEntityCache(string sig)
    {
        try
        {
            if (!File.Exists(SrvEntCachePath)) return null;
            var lines = File.ReadAllLines(SrvEntCachePath);
            return lines.Length > 0 && lines[0] == "sig " + sig ? ParseServerEntities(lines) : null;
        }
        catch (System.Exception ex) { GD.Print($"[srvent] cache unreadable: {ex.Message}"); return null; }
    }

    Dictionary<string, List<SrvEnt>> ServerEntityTable()
    {
        if (_srvEnts != null) return _srvEnts;
        lock (_srvEntLock)
        {
            if (_srvEnts != null) return _srvEnts;
            string emb = EmbeddedFile(SrvEntFile);
            var map = emb != null && File.Exists(emb) ? ParseServerEntities(File.ReadAllLines(emb)) : new Dictionary<string, List<SrvEnt>>();
            _srvEnts = map; _srvEntSource = "embedded";
            GD.Print($"[srvent] {map.Count} prefabs with {map.Values.Sum(l => l.Count)} nested server entities (embedded)");
            return map;
        }
    }

    static List<string> SerializeServerEntities(Dictionary<string, List<SrvEnt>> map, string header)
    {
        var o = new List<string> { header };
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var kv in map.OrderBy(k => k.Key, System.StringComparer.Ordinal))
        {
            o.Add("P\t" + kv.Key);
            foreach (var e in kv.Value)
            {
                var q = e.Xf.Basis.GetRotationQuaternion(); var s = e.Xf.Basis.Scale; var p = e.Xf.Origin;
                o.Add(string.Format(ic, "E\t{0}\t{1}\t{2}\t{3:0.####}\t{4:0.####}\t{5:0.####}\t{6:0.######}\t{7:0.######}\t{8:0.######}\t{9:0.######}\t{10:0.####}\t{11:0.####}\t{12:0.####}",
                    e.Name, e.Path ?? "", e.Pid, p.X, p.Y, p.Z, q.X, q.Y, q.Z, q.W, s.X, s.Y, s.Z));
            }
        }
        return o;
    }

    static Dictionary<string, List<SrvEnt>> ParseServerEntities(string[] lines)
    {
        var map = new Dictionary<string, List<SrvEnt>>(System.StringComparer.OrdinalIgnoreCase);
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        List<SrvEnt> cur = null;
        foreach (var line in lines)
        {
            var f = line.Split('\t');
            if (f[0] == "P" && f.Length > 1) map[f[1]] = cur = new List<SrvEnt>();
            else if (f[0] == "E" && cur != null && f.Length >= 14)
            {
                float F(int i) => float.Parse(f[i], ic);
                var basis = new Basis(new Godot.Quaternion(F(7), F(8), F(9), F(10)).Normalized()).Scaled(new Vector3(F(11), F(12), F(13)));
                cur.Add(new SrvEnt(f[1], f[2].Length > 0 ? f[2] : null, uint.TryParse(f[3], out var pid) ? pid : 0u, new Transform3D(basis, new Vector3(F(4), F(5), F(6)))));
            }
        }
        return map;
    }

    // Server asset-scene prefab root → its outermost active nested entities (ScanMonumentSpawns hook). Only /autospawn/
    // prefabs (monuments, tunnels, caves…): what the editor places as static content.
    static List<SrvEnt> ScanServerEntities(GameObject root, StringPool spool)
    {
        var l = new List<SrvEnt>();
        var seen = new HashSet<long>();
        void W(GameObject g, Transform3D acc, int d)
        {
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || d > 64 || !seen.Add(t.m_PathID) || (d > 0 && !g.m_IsActive)) return;
            var xf = d == 0 ? Transform3D.Identity : acc * LocalTransform(t);
            if (d > 0)
            {
                bool ent = false; uint pid = 0;
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || !EntityClassNames.Contains(ms.m_ClassName)) continue;
                    ent = true;
                    try { var f = mb.ToType(); if (f.Contains("prefabID")) pid = System.Convert.ToUInt32(f["prefabID"]); } catch { }
                    if (pid != 0) break;
                }
                if (ent)
                {
                    string path = pid != 0 ? spool?.TryGet(pid) : null;
                    if (path != null || pid != 0) l.Add(new SrvEnt(DmgCounterRx.Replace(g.m_Name ?? "", "").Trim(), path, pid, xf));
                    return;
                }
            }
            foreach (var cr in t.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) W(cg, xf, d + 1);
        }
        W(root, Transform3D.Identity, 0);
        return l;
    }

    // ------------------------------------------------------------------ build
    // Outermost entity GameObjects of the client copy (name, position relative to the root).
    List<(string name, Vector3 pos)> ClientEntities(GameObject root)
    {
        var key = (root.assetsFile, root.m_PathID);
        if (_srvEntClient.TryGetValue(key, out var hit)) return hit;
        var l = new List<(string, Vector3)>();
        var seen = new HashSet<long>();
        void W(GameObject g, Transform3D acc, int d)
        {
            g.EnsureLinks();
            var t = g.m_Transform;
            if (t == null || d > 64 || !seen.Add(t.m_PathID)) return;
            var xf = d == 0 ? Transform3D.Identity : acc * LocalTransform(t);
            if (d > 0 && IsEntityGo(g)) { l.Add((DmgCounterRx.Replace(g.m_Name ?? "", "").Trim(), xf.Origin)); return; }
            foreach (var cr in t.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) W(cg, xf, d + 1);
        }
        W(root, Transform3D.Identity, 0);
        _srvEntClient[key] = l;
        return l;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<(string name, Vector3 pos)>> _srvEntClientF = new(System.StringComparer.OrdinalIgnoreCase);
    unsafe List<(string name, Vector3 pos)> ClientEntitiesFerrite(string path)
    {
        if (_srvEntClientF.TryGetValue(path, out var hit)) return hit;
        var l = new List<(string, Vector3)>();
        if (_ferriteSi != null && FerriteBlobByPath(path) is { } blob && Ferrite.Content.CookedAsset.TryOpen(blob.Pointer, blob.Length, out var ca) && ca.Roots.Length > 0)
        {
            var si = FerriteSiView();
            var inv = FerriteGodotWorld(ca, ca.Roots[0]).AffineInverse();
            void W(Ferrite.Content.CookedAsset a, Ferrite.Content.ScriptIndexView s, int g, int d)
            {
                if (d > 64 || (a.Object(g).Flags & Ferrite.Content.Format.CookedObjectFlags.GameObject) == 0) return;
                if (d > 0)
                    foreach (int co in a.ComponentsOf(g))
                        if (FerriteClassAt(a, co, s, s.IsValid) is string cls && EntityClassNames.Contains(cls))
                        { l.Add((DmgCounterRx.Replace(FerriteText(a, a.FieldsOf(g), "m_Name"u8) ?? "", "").Trim(), (inv * FerriteGodotWorld(a, g)).Origin)); return; }
                foreach (int k in a.ChildrenOf(g)) W(a, s, k, d + 1);
            }
            W(ca, si, ca.Roots[0], 0);
        }
        _srvEntClientF[path] = l;
        return l;
    }

    // Builder hook (BuildInstance / PlacePrefab / PlacePrefabXf), right after Recurse of the root.
    void ServerEntitiesAdd(GameObject rootGo, string path, Node3D root)
    {
        if (_srvEntOff || rootGo == null || root == null || string.IsNullOrEmpty(path) || _entOwnBuild > 0) return;
        if (!ServerEntityTable().TryGetValue(path, out var list) || list.Count == 0) return;
        var have = FerriteReady && FerriteHasPrefab(path) ? ClientEntitiesFerrite(path) : ClientEntities(rootGo);
        Node3D holder = null;
        foreach (var e in list)
        {
            // the client still has it (Ferrite): only the car of a static elevator is missing, the server makes it when it starts
            bool has = have.Any(h => h.name.Equals(e.Name, System.StringComparison.OrdinalIgnoreCase) && h.pos.DistanceTo(e.Xf.Origin) < 0.25f);
            if (has && !e.Name.StartsWith("elevator", System.StringComparison.OrdinalIgnoreCase)) continue;
            string p = e.Path ?? (e.Pid != 0 ? pool?.TryGet(e.Pid) : null);
            var go = p != null ? ResolveDataGo(p) : null;
            if (go == null) continue;
            bool own = GoDrawsModel(go, 0, false);
            // trees, bushes, ore and human NPCs (vendors) draw through their model reference, as Visuals.cs NestedEntityProxy
            // did while the client still shipped them nested (it skips prefab roots, which these builds are)
            bool proxy = !own && IsNestedProxyEntity(go) && VisualProxyPath(go, p) != null;
            var lift = ElevatorLift(go);
            if (has && lift == null || !own && !proxy && lift == null) continue;   // invisible helpers (door manipulators, hidden generators, timers, listeners)
            if (holder == null) { holder = new Node3D { Name = "ServerEntities" }; root.AddChild(holder); }
            var n = new Node3D { Name = e.Name, Transform = e.Xf };
            holder.AddChild(n, true);   // readable names for repeats (door.hinged.elevator_door2…), not @Node3D@1234
            _entDepth++; _entOwnBuild++;
            try
            {
                LodStateKeep(() =>
                {
                    int budget = MaxPrefabGameObjects; if (!has) Recurse(go, n, true, ref budget, new HashSet<long>());
                    if (!has && proxy && p.Contains("npc", System.StringComparison.OrdinalIgnoreCase)) { n.AddToGroup("npc_standin", true); n.Visible = !SavShowsNpcs; }   // SaveEdit.cs
                    if (!has && proxy && CountMeshes(n) == 0) { _nestedProxyDepth++; try { AddVisualProxy(n, go, p); } finally { _nestedProxyDepth--; } }
                    if (lift is var (lgo, lxf))
                    {
                        var car = new Node3D { Name = "Lift", Transform = lxf };
                        n.AddChild(car);
                        int b2 = MaxPrefabGameObjects; Recurse(lgo, car, true, ref b2, new HashSet<long>());
                    }
                });
            }
            finally { _entOwnBuild--; _entDepth--; }
            _srvEntBuilt++;
        }
    }

    // Static elevators (silo, office buildings, labs…) are a stack of floor entities; the top one (ElevatorStatic.StaticTop)
    // spawns the lift car (LiftEntityPrefab) at its LiftRoot when the server starts. The car's prefab and where it waits.
    readonly System.Collections.Concurrent.ConcurrentDictionary<(SerializedFile, long), (GameObject go, Transform3D xf)?> _liftCache = new();
    (GameObject go, Transform3D xf)? ElevatorLift(GameObject go)
    {
        var key = (go.assetsFile, go.m_PathID);
        if (_liftCache.TryGetValue(key, out var hit)) return hit;
        (GameObject, Transform3D)? r = null;
        try
        {
            go.EnsureLinks();
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "ElevatorStatic") continue;
                var t = mb.ToType();
                if (!t.Contains("StaticTop") || System.Convert.ToInt32(t["StaticTop"]) == 0 || RefPath(t["LiftEntityPrefab"]) is not string lp) break;
                var lgo = ResolveDataGo(lp);
                if (lgo == null || !GoDrawsModel(lgo, 0, false)) break;
                long rootId = t["LiftRoot"] is System.Collections.IDictionary lr ? System.Convert.ToInt64(lr["m_PathID"]) : 0;
                Transform3D? at = null;
                var seen = new HashSet<long>();
                void W(GameObject g, Transform3D acc, int d)
                {
                    g.EnsureLinks();
                    var tr = g.m_Transform;
                    if (at != null || tr == null || d > 16 || !seen.Add(tr.m_PathID)) return;
                    var xf = d == 0 ? Transform3D.Identity : acc * LocalTransform(tr);
                    if (tr.m_PathID == rootId || (rootId == 0 && g.m_Name == "liftSpawnPoint")) { at = xf; return; }
                    foreach (var cr in tr.m_Children)
                        if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) W(cg, xf, d + 1);
                }
                W(go, Transform3D.Identity, 0);
                r = (lgo, at ?? Transform3D.Identity);
                break;
            }
        }
        catch (System.Exception ex) { GD.Print($"[srvent] elevator {go.m_Name}: {ex.Message}"); }
        _liftCache[key] = r;
        return r;
    }

    static bool IsNestedProxyEntity(GameObject go)
    {
        go.EnsureLinks();
        if (go.m_Components != null)
            foreach (var cp in go.m_Components)
                if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && NestedEntityClasses.Contains(ms.m_ClassName)) return true;
        return false;
    }

}
