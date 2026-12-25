using Godot;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tool (Mcp.cs): raycast, rays in any direction against the placed prefabs and the terrain. A top-down
// picture or a height sample can't tell an assistant whether there is a wall between two points, how much headroom a
// floor has, or whether a ring of cliffs is closed; a few thousand short rays can. Solids are BuildingRay.cs's grid
// (BpGridEnsure / _bpGrid, the building planner's aim solids) restricted to the layers players walk on (PlayMoveMask),
// hit on their drawn triangles (InstGeoOf + PickTriMesh, as the planner's aim refines), skipping hidden prefabs,
// trigger volumes and InvisiblePrefabs.cs's see-through collider shapes, so answers don't depend on View toggles.
// back: TriangleMesh.IntersectRay turns its normal toward the ray, so which side of the triangle was hit comes from the
// face's winding (face_index into GetFaces, cached per mesh); hitting a back face means the ray started inside that shape.
// Godot space inside (z = -north); replies in map coordinates like every other tool.
public partial class Main
{
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<TriangleMesh, Vector3[]> _mcpRayFaces = new();

    void McpToolsRays()
    {
        McpRegSync("raycast", "prefabs", "Ray casts",
            "Cast rays in any direction and return the first solid each one hits (up to 5000 rays per call). Solids are the drawn triangles of placed prefabs " +
            "that have colliders on the layers players walk on (hidden prefabs, trigger volumes and invisible collider shapes are skipped), plus the terrain unless " +
            "terrain is false. Per ray: origin x, y, z, direction dx, dy, dz (any length) and max (m, default 1000). Use it for what a top-down view can't show: " +
            "a wall between two points (cast sideways at knee and chest height), the headroom over a floor (cast up), gaps in a ring of cliffs or a fence (cast " +
            "outward along it), what is under a roof (cast down with ignore_ids). Returns per ray t (distance, null = nothing within max) and, unless compact is " +
            "true, the hit point, normal (facing back along the ray) and hit (\"prefab\" with id and path, or \"terrain\"). back (compact: 1) means the ray hit " +
            "the back of a face, so it started inside that prefab's shape (inside a rock or a foundation). " +
            "Example: {\"rays\": [{\"x\": 100, \"y\": 61, \"z\": 100, \"dx\": 1, \"dy\": 0, \"dz\": 0, \"max\": 3}], \"compact\": true}.",
            McpS.Obj(new[] { "rays" }, ("rays", McpS.Arr(McpS.Obj(new[] { "x", "y", "z", "dx", "dy", "dz" }, ("x", McpS.Num("origin x (m)")), ("y", McpS.Num("origin y (m)")),
                    ("z", McpS.Num("origin z (m)")), ("dx", McpS.Num("direction x")), ("dy", McpS.Num("direction y")), ("dz", McpS.Num("direction z")),
                    ("max", McpS.Num("Longest distance (m, default 1000)."))), "Rays to cast.", 1, 5000)),
                ("ignore_ids", McpS.Arr(McpS.Str(null), "Prefab ids to ignore.", null, 5000)),
                ("only_ids", McpS.Arr(McpS.Str(null), "Hit only these prefabs, also the ones without a collider (to measure a model that is only drawn); add terrain false to leave the ground out.", null, 200)), ("terrain", McpS.Bool("Hit the terrain too (default true).", true)),
                ("compact", McpS.Bool("Only distances and back flags: {t: [..], back: [0/1..]} (default false).", false))), "map", a =>
            {
                var rays = a.Arr("rays");
                if (rays.Count > 5000) throw new McpArgException("at most 5000 rays per call");
                HashSet<Inst> ign = null; var errs = new JsonArray();
                if (a.Has("ignore_ids"))
                {
                    var byId = McpInstById(); ign = new HashSet<Inst>();
                    foreach (var n in a.Arr("ignore_ids")) { string id = (string)n; if (byId.TryGetValue(id, out var ins)) ign.Add(ins); else errs.Add((JsonNode)$"{id}: no such prefab"); }
                }
                List<Inst> only = null;
                if (a.Has("only_ids"))
                {
                    var byId = McpInstById(); only = new List<Inst>();
                    foreach (var n in a.Arr("only_ids")) { string id = (string)n; if (byId.TryGetValue(id, out var ins)) only.Add(ins); else errs.Add((JsonNode)$"{id}: no such prefab"); }
                }
                bool terrain = a.Bool("terrain", true), compact = a.Bool("compact", false);
                var ts = new JsonArray(); var bs = new JsonArray(); var outp = new JsonArray();
                int k = 0;
                foreach (var rn in rays)
                {
                    var r = a.Sub(rn);
                    var o = new Vector3(r.F("x"), r.F("y"), -r.F("z"));
                    var d = new Vector3(r.F("dx"), r.F("dy"), -r.F("dz"));
                    if (d.LengthSquared() < 1e-12f) throw new McpArgException($"ray {k}: direction is zero");
                    d = d.Normalized();
                    float max = Mathf.Clamp(r.F("max", 1000f), 0f, 10000f);
                    float t; Vector3 nrm; Inst hit; bool back;
                    bool got = only != null ? McpRayOnly(o, d, max, only, terrain, out t, out nrm, out hit, out back) : McpRayAt(o, d, max, ign, terrain, out t, out nrm, out hit, out back);
                    k++;
                    if (compact) { ts.Add(got ? (JsonNode)Math.Round(t, 3) : null); bs.Add((JsonNode)(got && back ? 1 : 0)); continue; }
                    var j = new JsonObject { ["t"] = got ? Math.Round(t, 3) : null };
                    if (got)
                    {
                        var p = o + d * t;
                        j["x"] = R2(p.X); j["y"] = R2(p.Y); j["z"] = R2(-p.Z);
                        j["normal"] = new JsonObject { ["x"] = Math.Round(nrm.X, 3), ["y"] = Math.Round(nrm.Y, 3), ["z"] = Math.Round(-nrm.Z, 3) };
                        if (hit != null) { j["hit"] = "prefab"; j["id"] = NetIdOf(hit); j["path"] = InstPath(hit); } else j["hit"] = "terrain";
                        if (back) j["back"] = true;
                    }
                    outp.Add(j);
                }
                var res = compact ? new JsonObject { ["t"] = ts, ["back"] = bs } : new JsonObject { ["rays"] = outp };
                if (errs.Count > 0) res["errors"] = errs;
                return McpResult.Of(res);
            });
    }

    // As McpRayAt, but only against the given prefabs, whether they have colliders or not.
    bool McpRayOnly(Vector3 o, Vector3 d, float maxT, List<Inst> only, bool terrain, out float t, out Vector3 normal, out Inst hit, out bool back)
    {
        t = maxT; normal = Vector3.Up; hit = null; back = false;
        bool any = false;
        if (terrain && RayTerrain(o, d, out var th) && o.DistanceTo(th) <= t) { t = o.DistanceTo(th); normal = TerrainNormal(th); any = true; }
        foreach (var ins in only)
        {
            if (!InstAlive(ins) || !McpRayMesh(ins, o, d, t, out float tr, out var nn, out bool bk)) continue;
            if (tr < t) { t = tr; normal = nn; hit = ins; back = bk; any = true; }
        }
        return any;
    }

    // The nearest solid along o + d·t, 0 <= t <= maxT (Godot space, d unit).
    bool McpRayAt(Vector3 o, Vector3 d, float maxT, ICollection<Inst> ignore, bool terrain, out float t, out Vector3 normal, out Inst hit, out bool back)
    {
        t = maxT; normal = Vector3.Up; hit = null; back = false;
        bool any = false;
        if (terrain && RayTerrain(o, d, out var th) && o.DistanceTo(th) <= t) { t = o.DistanceTo(th); normal = TerrainNormal(th); any = true; }
        BpGridEnsure();
        var seen = new HashSet<BpSolid>();
        float hl = new Vector2(d.X, d.Z).Length();
        int n = hl < 1e-4f ? 1 : (int)(maxT * hl / 8f) + 2;
        for (int k = 0; k < n; k++)
        {
            float s = hl < 1e-4f ? 0f : k * 8f / hl;
            if (s > t + BpCell * 1.5f) break;
            var p = o + d * s;
            int cx = (int)Mathf.Floor(p.X / BpCell), cz = (int)Mathf.Floor(p.Z / BpCell);
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!_bpGrid.TryGetValue((cx + dx, cz + dz), out var l)) continue;
                    foreach (var so in l)
                    {
                        if ((so.Mask & PlayMoveMask) == 0 || !seen.Add(so)) continue;
                        var ins = so.Ins;
                        if (!InstAlive(ins) || (ignore != null && ignore.Contains(ins)) || _selHidden.Contains(ins) || _hiddenByFilter.Contains(ins) || IsTriggerVolume(InstPath(ins))) continue;
                        if (!RayAabb(o, d, so.Box.Grow(0.01f), out float tb) || tb > t) continue;
                        if (!McpRayMesh(ins, o, d, t, out float tr, out var nn, out bool bk)) continue;
                        if (tr < t) { t = tr; normal = nn; hit = ins; back = bk; any = true; }
                    }
                }
        }
        return any;
    }

    // Nearest drawn triangle of one prefab along o + d·t, 0 <= t < maxT; normal faces back along the ray, back = the
    // triangle's back side was hit (from its winding).
    bool McpRayMesh(Inst ins, Vector3 o, Vector3 d, float maxT, out float t, out Vector3 normal, out bool back)
    {
        t = 0f; normal = -d; back = false;
        var g = InstGeoOf(ins, true);
        if (g == null) { float tf = 0f; if (!PickRefineFast(ins, o, d, ref tf) || tf < 0f || tf >= maxT) return false; t = tf; return true; }
        float best = maxT; bool any = false;
        for (int i = 0; i < g.Meshes.Length; i++)
        {
            if (g.Overlay[i] || g.NoPick[i]) continue;
            if (!RayAabb(o, d, g.Box[i].Grow(0.01f), out float tb) || tb >= best) continue;
            var mi = g.Meshes[i];
            if (mi.Mesh == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || InvisiblePrefabsNode(mi)) continue;
            string nm = mi.Name.ToString();
            if (nm == "Gizmo" || nm == "VolumeGizmo" || nm.StartsWith("VolView") || nm.StartsWith("RadiationSphere")) continue;
            var tm = PickTriMesh(mi.Mesh);
            if (tm == null) continue;
            var xf = g.Xf * g.Local[i];
            var inv = xf.AffineInverse();
            var ld = inv.Basis * d;
            float ll = ld.Length();
            var r = tm.IntersectRay(inv * o, ll > 1e-6f ? ld / ll : ld);
            if (r.Count == 0) continue;
            var wp = xf * r["position"].AsVector3();
            float th = (wp - o).Dot(d);
            if (th < 0f || th >= best) continue;
            best = th; any = true;
            var ln = r.ContainsKey("normal") ? r["normal"].AsVector3() : -d;
            var wn = (inv.Basis.Transposed() * ln).Normalized();
            normal = wn.Dot(d) > 0f ? -wn : wn;
            back = false;
            if (r.ContainsKey("face_index"))
            {
                int fi = r["face_index"].AsInt32();
                var faces = _mcpRayFaces.GetValue(tm, m => m.GetFaces());
                if (fi >= 0 && fi * 3 + 2 < faces.Length)
                {
                    var fa = faces[fi * 3];
                    var gn = (inv.Basis.Transposed() * (faces[fi * 3 + 1] - fa).Cross(faces[fi * 3 + 2] - fa)).Normalized();
                    back = gn.Dot(d) < 0f;
                }
            }
        }
        if (!any) return false;
        t = best;
        return true;
    }
}
