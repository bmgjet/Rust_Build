using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// NPC Patrol paths are saved in the protected prefab / entity data block (ProtectedData.cs) in the server extension's own
// format, so its NPC path walker runs them (the RustBuildHelper plugin has no patrol walker any more):
//   ServerPaths.NPCPaths   one NPC path per patrol: EntityId (unique id) + Index 0, Name, Closed (loop), AtEnd (0 walk back,
//                          2 stop), Nodes (Unity world space, Speed = the patrol's walking speed, Distance along), one Segment,
//                          Stops (one per node with WaitTime when "Wait at nodes" > 0), Curve (a straight-line spline).
//   entities               a "Spline" entity with UniqueId = EntityId (the path's owner) and one "NPCSpawner" entity per scientist
//                          (Prefab, RespawnDelayMin/Max, InitialSpawn, SenseRange = aggro, ListenRange = aggro / 3,
//                          TargetLostRange = 2.5 × aggro, WalkPathEntity / WalkPathSpline = the path; the extension's 2.0.11:
//                          Health, DamageScale, AimConeScale, CorpseLoot when the patrol sets them, else none). Scientist k of n stands
//                          k/n of the way along; the extension walks it to the nearest node, then forwards.
//                          An "AIZone" entity per patrol (the extension's 2.0.10): from that version the extension makes an AI
//                          zone 40 m round every scientist spawner that names none and puts its NPC to sleep while no player
//                          is within 100 m of that zone — a scientist on a long route would freeze far from where it spawned.
//                          The patrol's own zone is a box over the whole route (+20 m, LinkedOnly: only the patrol's spawners
//                          use it, by "AIZone" = its id) with a move point every 8 m of the route, SleepWhenEmpty with the
//                          extension's own 100 m wake distance: the scientists sleep only while nobody is near the route.
//                          Spawners that name another zone of the map (another editor's) keep it.
// The block is created on save (unprotected, or protected when File ▸ Map Password… protects prefab and entity data) when a
// map without one has patrols. Opening: every NPC path with 2+ nodes becomes an NPC Patrol path, its linked spawners give
// the scientist count / type / respawn / aggro; spawner and spline records are owned by the patrol from then on (dropped from
// the entity list, written again on save). A patrol nobody changed is written back exactly as read (spawner loadouts,
// per-node stops / speeds, curve). Old maps' <npcPatrol> elements in the RustBuild data are converted on load (not written
// any more). Editor-only: the play-mode fight simulation (detection cone, chase, return) — the server uses the game's AI.
public partial class Main
{
    readonly HashSet<uint> _npxOwned = new();          // entity UniqueIds owned by patrols (removed from the entity list on save)
    const string NpxZoneName = "Rust Build patrol zone";   // NameOverride of a patrol's own AI zone record
    const float NpxZoneMargin = 20f, NpxZoneStep = 8f, NpxZoneWake = 100f, NpxZoneDelay = 30f;
    readonly List<PdNpcPath> _npxKeep = new();         // NPC paths with < 2 nodes: kept as read
    bool _npxHadPaths;                                  // the block's ServerPaths had NPC paths when read

    static readonly string[] NpSpeedNames = { "Game default", "Sneak", "Walk", "Jog", "Run", "Sprint", "Full sprint" };
    static readonly float[] NpSpeedMs = { 1.6f, 1.0f, 1.6f, 3.0f, 4.0f, 5.5f, 6.5f };   // play mode only (rough game speeds)

    static bool NpxSameNodes(VD[] a, VD[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (Mathf.Abs(a[i].x - b[i].x) > 1e-3f || Mathf.Abs(a[i].y - b[i].y) > 1e-3f || Mathf.Abs(a[i].z - b[i].z) > 1e-3f) return false;
        return true;
    }
    static VD NpxV(VD v) => v == null ? new VD(0, 0, 0) : new VD(v.x, v.y, v.z);
    static T NpxClone<T>(T v) where T : class => v == null ? null : PdProto.Read<T>(PdProto.Write(v));
    static int NpxMost(IEnumerable<int> l, int def) => l.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => (int?)g.Key).FirstOrDefault() ?? def;
    static float NpxMostF(IEnumerable<float> l, float def) => l.GroupBy(x => Mathf.Round(x * 100f) / 100f).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).Select(g => (float?)g.Key).FirstOrDefault() ?? def;

    // the path's stops / speeds as read are used (play mode, save) while nodes, route, wait and speed are unchanged
    bool NpxSrcPath(NpPatrol p) => p.Src != null && p.SrcCfg != null && NpxSameNodes(p.SrcNodes, p.Pv.Data.nodes) && p.Cfg.Route == p.SrcCfg.Route && p.Cfg.Wait == p.SrcCfg.Wait && p.Cfg.Speed == p.SrcCfg.Speed;
    float NpWaitAt(NpPatrol p, int node)
    {
        if (!NpxSrcPath(p)) return p.Cfg.Wait;
        foreach (var s in p.Src.Stops) if (s.Node == node) return Mathf.Clamp(s.WaitTime, 0f, 3600f);
        return 0f;
    }
    float NpSpeedAt(NpPatrol p, int node)
    {
        int sp = NpxSrcPath(p) && node >= 0 && node < p.Src.Nodes.Count ? p.Src.Nodes[node].Speed : p.Cfg.Speed;
        return NpSpeedMs[Mathf.Clamp(sp, 0, NpSpeedMs.Length - 1)];
    }

    // ---------------------------------------------------------------- load (LoadMapExt, before the RustBuild data)
    void NpxLoadBlock()
    {
        _npxOwned.Clear(); _npxKeep.Clear(); _npxHadPaths = false;
        if (_pd?.Plain == null || _pathsRoot == null) return;
        var sp = PdProto.Read<PdServerPaths>(_pd.Get(ProtectedData.ServerPaths));
        if (sp?.Npc == null || sp.Npc.Count == 0) return;
        _npxHadPaths = true;
        var spawners = _pdEnts.Where(e => PdStr(e, "Type") == "NPCSpawner" && PdNum(PdProp(e, "WalkPathEntity")) != 0).ToList();
        int k = 0;
        foreach (var path in sp.Npc)
        {
            if (path?.Nodes == null || path.Nodes.Count < 2) { if (path != null) _npxKeep.Add(path); continue; }
            var nodes = path.Nodes.Select(n => NpxV(n.Position)).ToArray();
            var mine = path.EntityId == 0 ? new List<JsonObject>() : spawners.Where(e => (uint)PdNum(PdProp(e, "WalkPathEntity")) == path.EntityId && (int)PdNum(PdProp(e, "WalkPathSpline")) == path.Index).ToList();
            var cfg = new NpCfg
            {
                Route = path.Closed ? 0 : path.AtEnd == 2 ? 2 : path.AtEnd == 1 ? 0 : 1,
                Speed = Mathf.Clamp(NpxMost(path.Nodes.Select(n => n.Speed), 0), 0, NpSpeedNames.Length - 1),
                Wait = path.Stops.Count == 0 ? 0f : NpxMostF(path.Stops.Select(s => Mathf.Max(0f, s.WaitTime)), 0f),
                Count = Mathf.Min(mine.Count, NpMaxCount),
            };
            if (mine.Count > 0)
            {
                var f = mine[0];
                cfg.Type = PdStr(f, "Prefab") ?? cfg.Type;
                double rmin = PdNum(PdProp(f, "RespawnDelayMin")), rmax = PdNum(PdProp(f, "RespawnDelayMax"));
                cfg.Respawn = (float)System.Math.Max(rmin, rmax) > 0f ? (float)System.Math.Max(rmin, rmax) : cfg.Respawn;
                double sense = PdNum(PdProp(f, "SenseRange"));
                if (sense > 0) cfg.Aggro = (float)sense;
                cfg.Health = Mathf.Max(0f, (float)PdNum(PdProp(f, "Health")));
                float dmg = (float)PdNum(PdProp(f, "DamageScale")); cfg.Damage = dmg > 0f && dmg != 1f ? dmg : 0f;
                cfg.Aim = Mathf.Max(0f, (float)PdNum(PdProp(f, "AimConeScale")));
                cfg.Corpse = PdStr(f, "CorpseLoot")?.Trim() ?? "";
            }
            var pv = NpMakeViz(nodes, cfg, string.IsNullOrEmpty(path.Name) ? NpNextName() : path.Name);
            var p = _np[pv];
            p.PathId = path.EntityId; p.PathIx = path.Index; p.Src = path; p.SrcNodes = nodes.Select(NpxV).ToArray(); p.SrcCfg = p.Cfg.Clone(); p.SrcName = pv.Data.name;
            p.SrcSpawners = mine.Select(e => (JsonObject)e.DeepClone()).ToList();
            p.SpawnerIds = mine.Select(e => (uint)PdNum(PdProp(e, "UniqueId"))).ToList();
            foreach (uint id in p.SpawnerIds) _npxOwned.Add(id);
            var spl = path.EntityId == 0 ? null : _pdEnts.FirstOrDefault(e => PdStr(e, "Type") == "Spline" && (uint)PdNum(PdProp(e, "UniqueId")) == path.EntityId);
            if (spl != null) { p.SrcSpline = (JsonObject)spl.DeepClone(); _npxOwned.Add(path.EntityId); }
            // the patrol's own AI zone: every spawner of the path names it, nobody else does, and this editor wrote it
            uint zid = mine.Count > 0 ? (uint)PdNum(PdProp(mine[0], "AIZone")) : 0u;
            if (zid != 0 && mine.All(e => (uint)PdNum(PdProp(e, "AIZone")) == zid)
                && _pdEnts.FirstOrDefault(e => PdStr(e, "Type") == "AIZone" && (uint)PdNum(PdProp(e, "UniqueId")) == zid) is JsonObject zr && PdStr(zr, "NameOverride") == NpxZoneName
                && !_pdEnts.Any(e => PdStr(e, "Type") == "NPCSpawner" && (uint)PdNum(PdProp(e, "AIZone")) == zid && !mine.Contains(e)))
            { p.ZoneId = zid; _npxOwned.Add(zid); }
            k++;
        }
        if (_npxOwned.Count > 0) { _pdEnts.RemoveAll(e => _npxOwned.Contains((uint)PdNum(PdProp(e, "UniqueId")))); _pdOverlayDirty = true; }
        if (k > 0) GD.Print($"[npcpatrol] {k} NPC path(s) of the protected data → NPC Patrol paths ({_npxOwned.Count} spawner / spline record(s))");
    }

    // an old <npcPatrol> that is already an NPC path of the block (a copy made before) is not loaded twice
    bool NpxIsDuplicate(VD[] nodes) => NpLive.Any(p => NpxSameNodes(p.Pv.Data.nodes, nodes));

    // ---------------------------------------------------------------- save (PdWriteBlob)
    // Hook (PdWriteBlob, first): a map with patrols and no block gets one.
    void NpxBeforeWrite()
    {
        if (_pd != null || _pdCreate || !NpLive.Any(p => p.Pv.Data.nodes?.Length >= 2)) return;
        _pdCreate = true;
        foreach (var c in _customTopo) if (c?.name != null) _pdTopoPlain.Add(c.name);   // custom topology stays where it is
        GD.Print("[npcpatrol] the map gets a prefab / entity data block for its NPC patrols");
    }

    // Hook (PdWriteBlob, before Build): NPC paths into ServerPaths, spline + spawner records into entities.
    void NpxWrite(List<ProtectedEntry> plain)
    {
        var live = NpLive.Where(p => p.Pv.Data.nodes?.Length >= 2).ToList();
        byte[] entsOld = plain.LastOrDefault(e => e.name == ProtectedData.Entities)?.data;
        byte[] spOld = plain.LastOrDefault(e => e.name == ProtectedData.ServerPaths)?.data;
        if (live.Count == 0 && _npxOwned.Count == 0 && !_npxHadPaths) return;
        // entity list without the records patrols own
        JsonArray ents; bool wrapped = false;
        try { ents = entsOld != null ? PdJsonArray(entsOld, out wrapped) ?? new JsonArray() : new JsonArray(); }
        catch (System.Exception ex) { GD.PrintErr($"[npcpatrol] entity list unreadable ({ex.Message}): NPC patrols not saved"); return; }
        int removed = NpxRemoveOwned(ents);
        var used = new HashSet<uint>(); NpxCollectIds(ents, used);
        foreach (var p in live) { if (p.PathId != 0) used.Add(p.PathId); if (p.ZoneId != 0) used.Add(p.ZoneId); foreach (uint id in p.SpawnerIds) used.Add(id); }
        uint nextId = System.Math.Max(1000u, used.Count == 0 ? 0u : used.Max() + 1u);
        uint NewId() { while (used.Contains(nextId) || nextId == 0) nextId++; used.Add(nextId); return nextId; }
        var paths = new List<byte[]>();
        foreach (var keep in _npxKeep) paths.Add(PdProto.Write(keep));
        var taken = new HashSet<(uint, int)>(); var takenZones = new HashSet<uint>();
        int spawned = 0, zones = 0;
        foreach (var p in live)
        {
            if (p.PathId == 0 || !taken.Add((p.PathId, p.PathIx))) { p.PathId = NewId(); p.PathIx = 0; taken.Add((p.PathId, p.PathIx)); p.SrcSpline = null; }
            var rec = NpxPathRecord(p);
            paths.Add(PdProto.Write(rec));
            ents.Add(NpxSplineEntity(p, rec));
            _npxOwned.Add(p.PathId);
            var sps = NpxSpawners(p, NewId);
            // the patrol's AI zone, unless its spawners name another zone of the map
            bool foreign = sps.Any(s => (uint)PdNum(PdProp(s, "AIZone")) is uint z && z != 0 && z != p.ZoneId);
            if (!foreign && sps.Count > 0)
            {
                if (p.ZoneId == 0 || !takenZones.Add(p.ZoneId)) { p.ZoneId = NewId(); takenZones.Add(p.ZoneId); }
                ents.Add(NpxZoneEntity(p)); _npxOwned.Add(p.ZoneId); zones++;
                foreach (var s in sps) PdSetProp(s, "AIZone", JsonValue.Create(p.ZoneId));
            }
            else if (!foreign) p.ZoneId = 0;
            foreach (var s in sps) { ents.Add(s); _npxOwned.Add((uint)PdNum(PdProp(s, "UniqueId"))); spawned++; }
        }
        string json = ents.ToJsonString(PdJsonOpts);
        if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        PdSetBlock(plain, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));
        PdSetBlock(plain, ProtectedData.ServerPaths, PdProto.ReplaceField(spOld, 6, paths, new byte[] { 0x08, 0x03 }));
        GD.Print($"[npcpatrol] wrote {live.Count} NPC patrol(s) as NPC paths with {spawned} NPC spawner(s) and {zones} AI zone(s) ({removed} old record(s) replaced, {_npxKeep.Count} short path(s) kept)");
    }

    int NpxRemoveOwned(JsonArray arr)
    {
        int n = 0;
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is not JsonObject o) continue;
            if (_npxOwned.Contains((uint)PdNum(PdProp(o, "UniqueId")))) { arr.RemoveAt(i); n++; continue; }
            if (PdProp(o, "Children") is JsonArray ch) n += NpxRemoveOwned(ch);
        }
        return n;
    }
    static void NpxCollectIds(JsonArray arr, HashSet<uint> ids)
    {
        foreach (var n in arr)
        {
            if (n is not JsonObject o) continue;
            uint id = (uint)PdNum(PdProp(o, "UniqueId")); if (id != 0) ids.Add(id);
            if (PdProp(o, "Children") is JsonArray ch) NpxCollectIds(ch, ids);
        }
    }

    static float NpxLen(VD a, VD b) => Mathf.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y) + (a.z - b.z) * (a.z - b.z));

    PdNpcPath NpxPathRecord(NpPatrol p)
    {
        var c = p.Cfg; var nodes = p.Pv.Data.nodes; string name = p.Pv.Data.name ?? "NPC patrol";
        if (NpxSrcPath(p))
        {
            var same = NpxClone(p.Src);
            same.Name = name; same.EntityId = p.PathId; same.Index = p.PathIx;
            if (same.Curve != null) { same.Curve.EntityId = p.PathId; same.Curve.Index = p.PathIx; if (name != p.SrcName) same.Curve.Name = name; }
            return same;
        }
        var r = NpxClone(p.Src) ?? new PdNpcPath();   // fields this editor does not know stay
        bool closed = c.Route == 0;
        r.EntityId = p.PathId; r.Index = p.PathIx; r.Name = name; r.Closed = closed; r.AtEnd = c.Route == 2 ? 2 : 0;
        r.Nodes = new(); r.Segments = new(); r.Stops = new();
        float dist = 0f;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (i > 0) dist += NpxLen(nodes[i - 1], nodes[i]);
            r.Nodes.Add(new PdNpcNode { Position = NpxV(nodes[i]), Segment = 0, Distance = dist, Speed = c.Speed });
            if (c.Wait > 0f) r.Stops.Add(new PdNpcStop { Position = NpxV(nodes[i]), StopPosition = NpxV(nodes[i]), Node = i, Distance = dist, WaitTime = c.Wait });
        }
        float total = dist + (closed && nodes.Length >= 2 ? NpxLen(nodes[^1], nodes[0]) : 0f);
        r.Length = total; r.Spacing = total / System.Math.Max(1, closed ? nodes.Length : nodes.Length - 1);
        r.Segments.Add(new PdNpcSegment { Segment = 0, Speed = c.Speed, Start = 0f, Length = total, Nodes = Enumerable.Range(0, nodes.Length).ToList() });
        if (p.Src?.Curve != null && NpxSameNodes(p.SrcNodes, nodes)) { r.Curve = NpxClone(p.Src.Curve); r.Curve.Closed = closed; }
        else r.Curve = new PdSpline { Knots = nodes.Select(n => new PdKnot { Position = NpxV(n), TangentIn = new VD(0, 0, 0), TangentOut = new VD(0, 0, 0) }).ToList() };
        r.Curve.Name = name; r.Curve.EntityId = p.PathId; r.Curve.Index = p.PathIx; r.Curve.Closed = closed; r.Curve.Length = total;
        return r;
    }

    static JsonObject NpxVec(float x, float y, float z) => new() { ["x"] = x, ["y"] = y, ["z"] = z };

    JsonObject NpxSplineEntity(NpPatrol p, PdNpcPath rec)
    {
        var first = rec.Nodes[0].Position;
        if (p.SrcSpline != null)
        {
            var o = (JsonObject)p.SrcSpline.DeepClone();
            PdSetProp(o, "UniqueId", JsonValue.Create(p.PathId));
            if (p.Pv.Data.name != p.SrcName) PdSetProp(o, "NameOverride", JsonValue.Create(p.Pv.Data.name));
            return o;
        }
        p.SrcSpline = new JsonObject
        {
            ["Type"] = "Spline", ["UniqueId"] = p.PathId, ["NameOverride"] = p.Pv.Data.name ?? "NPC patrol",
            ["Position"] = NpxVec(first.x, first.y, first.z), ["Rotation"] = NpxVec(0, 0, 0), ["Scale"] = NpxVec(1, 1, 1), ["Data"] = new JsonObject(),
        };
        p.SrcName = p.Pv.Data.name;
        return (JsonObject)p.SrcSpline.DeepClone();
    }

    // The patrol's AI zone record (see the header): a box over the route, move points along it.
    JsonObject NpxZoneEntity(NpPatrol p)
    {
        var nodes = p.Pv.Data.nodes; bool closed = p.Cfg.Route == 0 && nodes.Length >= 3;
        float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue, len = 0f;
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            x0 = Mathf.Min(x0, n.x); y0 = Mathf.Min(y0, n.y); z0 = Mathf.Min(z0, n.z); x1 = Mathf.Max(x1, n.x); y1 = Mathf.Max(y1, n.y); z1 = Mathf.Max(z1, n.z);
            if (i > 0) len += NpxLen(nodes[i - 1], n);
        }
        if (closed) len += NpxLen(nodes[^1], nodes[0]);
        // a point every NpxZoneStep metres (further apart on very long routes: the extension uses 4000 points of a zone at most)
        float step = Mathf.Max(NpxZoneStep, len / 1500f);
        var pts = new JsonArray();
        void Seg(VD a, VD b)
        {
            int n = Mathf.Max(1, Mathf.CeilToInt(NpxLen(a, b) / step));
            for (int k = 0; k < n; k++) { float t = k / (float)n; pts.Add(new JsonObject { ["Position"] = NpxVec(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t), ["Radius"] = 1, ["WaitTime"] = 0 }); }
        }
        for (int i = 1; i < nodes.Length; i++) Seg(nodes[i - 1], nodes[i]);
        if (closed) Seg(nodes[^1], nodes[0]);
        else { var e = nodes[^1]; pts.Add(new JsonObject { ["Position"] = NpxVec(e.x, e.y, e.z), ["Radius"] = 1, ["WaitTime"] = 0 }); }
        return new JsonObject
        {
            ["Type"] = "AIZone", ["UniqueId"] = p.ZoneId, ["NameOverride"] = NpxZoneName,
            ["Position"] = NpxVec((x0 + x1) * 0.5f, (y0 + y1) * 0.5f, (z0 + z1) * 0.5f), ["Rotation"] = NpxVec(0, 0, 0), ["Scale"] = NpxVec(1, 1, 1),
            ["Size"] = NpxVec(x1 - x0 + NpxZoneMargin * 2f, y1 - y0 + 30f, z1 - z0 + NpxZoneMargin * 2f),
            ["SleepWhenEmpty"] = true, ["WakeDistance"] = NpxZoneWake, ["SleepDelay"] = NpxZoneDelay, ["LinkedOnly"] = true,
            ["MovePoints"] = pts, ["CoverPoints"] = new JsonArray(), ["Data"] = new JsonObject(),
        };
    }

    bool NpxSrcSpawners(NpPatrol p) => p.SrcSpawners != null && p.SrcCfg != null && NpxSameNodes(p.SrcNodes, p.Pv.Data.nodes) && p.Cfg.Count == p.SrcCfg.Count && p.Cfg.Type == p.SrcCfg.Type
                    && p.Cfg.Respawn == p.SrcCfg.Respawn && p.Cfg.Aggro == p.SrcCfg.Aggro && p.Cfg.Route == p.SrcCfg.Route && p.SrcSpawners.Count == p.Cfg.Count
                    && p.Cfg.Health == p.SrcCfg.Health && p.Cfg.Damage == p.SrcCfg.Damage && p.Cfg.Aim == p.SrcCfg.Aim && (p.Cfg.Corpse ?? "") == (p.SrcCfg.Corpse ?? "");

    // one NPCSpawner per scientist; unchanged patrols give back the spawners as read
    List<JsonObject> NpxSpawners(NpPatrol p, System.Func<uint> newId)
    {
        var c = p.Cfg; var nodes = p.Pv.Data.nodes;
        var r = new List<JsonObject>();
        if (NpxSrcSpawners(p))
        {
            foreach (var s in p.SrcSpawners) { var o = (JsonObject)s.DeepClone(); PdSetProp(o, "WalkPathEntity", JsonValue.Create(p.PathId)); PdSetProp(o, "WalkPathSpline", JsonValue.Create(p.PathIx)); r.Add(o); }
            return r;
        }
        var g = nodes.Select(NpG).ToList();
        while (p.SpawnerIds.Count < c.Count) p.SpawnerIds.Add(newId());
        for (int k = 0; k < c.Count; k++)
        {
            var at = NpStartAt(g, c.Loop && g.Count >= 3, k, c.Count, out int next, out _);
            float gy = HeightAt(at.X, at.Z); if (Mathf.Abs(at.Y - gy) < 1.5f) at.Y = gy;
            var to = g[NpxNearest(g, at)] - at; if (to.LengthSquared() < 1e-4f) to = g[next] - at;
            float yaw = to.LengthSquared() > 1e-4f ? Mathf.RadToDeg(Mathf.Atan2(to.X, -to.Z)) : 0f;   // Unity yaw (z is negated)
            var o = k < (p.SrcSpawners?.Count ?? 0) ? (JsonObject)p.SrcSpawners[k].DeepClone() : new JsonObject { ["Type"] = "NPCSpawner", ["InitialSpawn"] = true, ["OneTimeSpawn"] = false, ["MaxRoamDistance"] = 0, ["Loadouts"] = new JsonArray(), ["Data"] = new JsonObject() };
            PdSetProp(o, "Type", JsonValue.Create("NPCSpawner"));
            PdSetProp(o, "UniqueId", JsonValue.Create(p.SpawnerIds[k]));
            PdSetProp(o, "Position", NpxVec(at.X, at.Y, -at.Z));
            PdSetProp(o, "Rotation", NpxVec(0f, (yaw + 360f) % 360f, 0f));
            PdSetProp(o, "Scale", NpxVec(1, 1, 1));
            PdSetProp(o, "Prefab", JsonValue.Create(c.Type));
            PdSetProp(o, "RespawnDelayMin", JsonValue.Create(c.Respawn)); PdSetProp(o, "RespawnDelayMax", JsonValue.Create(c.Respawn));
            PdSetProp(o, "SenseRange", JsonValue.Create(c.Aggro)); PdSetProp(o, "ListenRange", JsonValue.Create(Mathf.Round(c.Aggro / 3f * 10f) / 10f)); PdSetProp(o, "TargetLostRange", JsonValue.Create(c.Aggro * 2.5f));
            PdSetProp(o, "WalkPathEntity", JsonValue.Create(p.PathId)); PdSetProp(o, "WalkPathSpline", JsonValue.Create(p.PathIx));
            // NPC settings (the extension's 2.0.11): set ones written, the game's ones left out
            void Opt(string key, JsonNode v) { foreach (var kk in o.Select(kv => kv.Key).Where(kk => string.Equals(kk, key, System.StringComparison.OrdinalIgnoreCase)).ToList()) o.Remove(kk); if (v != null) o[key] = v; }
            Opt("Health", c.Health > 0f ? JsonValue.Create(c.Health) : null);
            Opt("DamageScale", c.Damage > 0f && c.Damage != 1f ? JsonValue.Create(c.Damage) : null);
            Opt("AimConeScale", c.Aim > 0f ? JsonValue.Create(c.Aim) : null);
            Opt("CorpseLoot", !string.IsNullOrEmpty(c.Corpse) ? JsonValue.Create(c.Corpse) : null);
            r.Add(o);
        }
        return r;
    }
    static int NpxNearest(List<Vector3> g, Vector3 at)
    {
        int best = 0; float bd = float.MaxValue;
        for (int i = 0; i < g.Count; i++) { float d = new Vector2(g[i].X - at.X, g[i].Z - at.Z).LengthSquared(); if (d < bd) { bd = d; best = i; } }
        return best;
    }

    // Map Data ▸ Server paths: an NPC path row goes to its patrol
    bool NpxSelectPath(uint entityId, int index)
    {
        var p = NpLive.FirstOrDefault(x => x.PathId == entityId && x.PathIx == index && entityId != 0);
        if (p == null) return false;
        SelectPath(p.Pv);
        var ns = p.Pv.Data.nodes; var c = Vector3.Zero; foreach (var n in ns) c += NpG(n); c /= ns.Length;
        FocusEntity(c, 40f);
        return true;
    }
}
