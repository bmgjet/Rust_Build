using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Play mode starts on the floor straight below the camera (it used to start on the terrain under the screen centre, so
// inside buildings / rocks or far away): a ray down from the camera against the colliders play mode streams (PlayerMovement
// layers; trees are not floors) and the height map. The first surface with room for the player (1.8 m headroom) wins —
// a roof, a room's floor, a rock top or the terrain; under the terrain (tunnels) only colliders count. Deep water: the
// nearest dry shore within 150 m, else floating at the surface. Runs synchronously (no physics frame needed).
public partial class Main
{
    const int PsTreeLayer = 30;
    string _playStartWhy = "";

    static float RayBoxT(Vector3 o, Vector3 d, Vector3 half, float maxT, bool insideHit)
    {
        float t0 = 0f, t1 = maxT; bool inside = true;
        for (int a = 0; a < 3; a++)
        {
            float oa = o[a], da = d[a], h = half[a];
            if (oa < -h || oa > h) inside = false;
            if (Mathf.Abs(da) < 1e-9f) { if (oa < -h || oa > h) return float.MaxValue; continue; }
            float ta = (-h - oa) / da, tb = (h - oa) / da; if (ta > tb) (ta, tb) = (tb, ta);
            t0 = Mathf.Max(t0, ta); t1 = Mathf.Min(t1, tb); if (t0 > t1) return float.MaxValue;
        }
        if (inside) return insideHit ? 0f : float.MaxValue;
        return t0;
    }

    // Ray (unit d) vs one collider spec, the same shapes MakeSpecBody builds; distance or float.MaxValue. insideHit: a start
    // point inside a box / sphere counts as a hit at 0 (headroom tests); otherwise such solids are skipped (floor search).
    float PlaySpecRay(VolSpec s, Vector3 o, Vector3 d, float maxT, bool insideHit)
    {
        if (!GodotObject.IsInstanceValid(s.Host) || !s.Host.IsInsideTree()) return float.MaxValue;
        var gt = s.Host.GlobalTransform;
        var abs = gt.Basis.Scale.Abs();
        var xf = new GTransform(gt.Basis.Orthonormalized(), gt * s.Center);
        var inv = xf.AffineInverse(); var lo = inv * o; var ld = inv.Basis * d;
        switch (s.Kind)
        {
            case 0: return RayBoxT(lo, ld, (s.Size * abs).Abs() * 0.5f, maxT, insideHit);
            case 1:
            {
                float r = s.Radius * Mathf.Max(abs.X, Mathf.Max(abs.Y, abs.Z));
                float b = lo.Dot(ld), c = lo.LengthSquared() - r * r;
                if (c <= 0f) return insideHit ? 0f : float.MaxValue;
                float disc = b * b - c; if (disc < 0f) return float.MaxValue;
                float t = -b - Mathf.Sqrt(disc);
                return t >= 0f && t <= maxT ? t : float.MaxValue;
            }
            case 2:
            {
                float sAxis = s.Dir == 0 ? abs.X : s.Dir == 2 ? abs.Z : abs.Y;
                float sRad = s.Dir == 0 ? Mathf.Max(abs.Y, abs.Z) : s.Dir == 2 ? Mathf.Max(abs.X, abs.Y) : Mathf.Max(abs.X, abs.Z);
                float r = s.Radius * sRad, h = Mathf.Max(r, s.Height * sAxis * 0.5f);
                var half = s.Dir == 0 ? new Vector3(h, r, r) : s.Dir == 2 ? new Vector3(r, r, h) : new Vector3(r, h, r);
                return RayBoxT(lo, ld, half, maxT, insideHit);
            }
            default:
            {
                Mesh m = s.Mesh;
                if (s.ColMesh != null && ColMeshOf(s.ColMesh) is { } cm) { m = cm; s.Mesh = m; s.ColMesh = null; }
                if (m == null || m.GetSurfaceCount() == 0) return float.MaxValue;
                var bb = m.GetAabb(); bb = new Aabb(bb.Position * abs, bb.Size * abs);
                if (RayBoxT(lo - bb.GetCenter(), ld, bb.Size * 0.5f + Vector3.One * 0.05f, maxT, true) == float.MaxValue) return float.MaxValue;
                var tm = PickTriMesh(m);
                if (tm == null) return float.MaxValue;
                var sc = new Vector3(Mathf.Max(abs.X, 1e-4f), Mathf.Max(abs.Y, 1e-4f), Mathf.Max(abs.Z, 1e-4f));
                var r = tm.IntersectRay(lo / sc, (ld / sc).Normalized());
                if (r.Count == 0) return float.MaxValue;
                var wp = xf * (r["position"].AsVector3() * sc);
                float t = (wp - o).Dot(d);
                return t >= -0.001f && t <= maxT ? Mathf.Max(t, 0f) : float.MaxValue;
            }
        }
    }

    List<VolSpec> PlayFloorSpecs(Vector3 p)
    {
        var list = new List<VolSpec>();
        int cx = (int)Mathf.Floor(p.X / PlayCell), cz = (int)Mathf.Floor(p.Z / PlayCell);
        for (int dz = -3; dz <= 3; dz++)
            for (int dx = -3; dx <= 3; dx++)
                if (_specGrid.TryGetValue((cx + dx, cz + dz), out var l))
                    foreach (var s in l) if (s.Layer != PsTreeLayer && !s.Trigger) list.Add(s);
        return list;
    }

    bool PlayHeadroom(List<VolSpec> specs, Vector3 feet, bool underground)
    {
        const float need = 1.75f;
        if (!underground && SampleTerrain(feet.X, feet.Z) > feet.Y + 0.3f) return false;
        foreach (var off in new[] { Vector3.Zero, new Vector3(0.3f, 0, 0), new Vector3(-0.3f, 0, 0), new Vector3(0, 0, 0.3f), new Vector3(0, 0, -0.3f) })
        {
            var o = feet + off + Vector3.Up * 0.08f;
            foreach (var s in specs) if (PlaySpecRay(s, o, Vector3.Up, need, true) < need) return false;
        }
        return true;
    }

    // Depth of water at p (ocean below sea level 0, lakes / rivers / water bodies through EnvWaterDepth).
    float PlayWaterDepth(Vector3 p)
    {
        float d = PlayInWaterTrig(p) ? 0f : EnvWaterDepth(p, out _);   // PlayInWaterTrig: IslandLinkUi.cs (dry sea tunnels)
        if (d <= 0f && p.Y < 0f && SampleTerrain(p.X, p.Z) < 0f && !PlayUnderground(p) && !PlayInWaterTrig(p)) d = -p.Y;
        return d;
    }

    // Floor below `from` (feet position). what = terrain / collider host name / fallback.
    Vector3 PlayFloorBelow(Vector3 from, out string what)
    {
        var specs = PlayFloorSpecs(from);
        float terr = SampleTerrain(from.X, from.Z);
        bool underground = from.Y < terr - 0.5f;
        float bottom = Mathf.Min(terr, from.Y) - 80f, len = from.Y - bottom;
        var hits = new List<(float y, string what)>();
        foreach (var s in specs)
        {
            float t = PlaySpecRay(s, from, Vector3.Down, len, false);
            if (t < float.MaxValue) hits.Add((from.Y - t, s.Host.Name));
        }
        if (!underground) hits.Add((terr, "terrain"));
        hits.Sort((a, b) => b.y.CompareTo(a.y));
        foreach (var h in hits)
        {
            var feet = new Vector3(from.X, h.y, from.Z);
            if (PlayHeadroom(specs, feet, underground)) { what = h.what; return feet; }
        }
        if (hits.Count > 0) { what = hits[0].what + " (cramped)"; return new Vector3(from.X, hits[0].y, from.Z); }
        what = "terrain (fallback)";
        return new Vector3(from.X, terr, from.Z);
    }

    Vector3 PlayStartSpot(Vector3 cam, out string why)
    {
        var feet = PlayFloorBelow(cam, out why);
        float depth = PlayWaterDepth(feet + Vector3.Up * 0.05f);
        if (depth <= 1.3f) return feet;
        // deep water: nearest dry shore (ring search on the height map), else at the surface
        float half = _terrHalf > 0 ? _terrHalf : _heightSize * 0.5f;
        for (float r = 4f; r <= 150f; r += 4f)
        {
            int n = Mathf.Max(8, (int)(Mathf.Tau * r / 4f));
            float best = float.MaxValue; Vector3 bestP = default;
            for (int i = 0; i < n; i++)
            {
                float a = Mathf.Tau * i / n;
                float x = cam.X + Mathf.Cos(a) * r, z = cam.Z + Mathf.Sin(a) * r;
                if (Mathf.Abs(x) > half - 2f || Mathf.Abs(z) > half - 2f) continue;
                float h = SampleTerrain(x, z);
                if (PlayWaterDepth(new Vector3(x, h + 0.05f, z)) > 0.2f) continue;
                if (-h < best) { best = -h; bestP = new Vector3(x, h, z); }   // lowest dry ground of the ring: the beach, not a cliff top
            }
            if (best < float.MaxValue)
            {
                var f = PlayFloorBelow(new Vector3(bestP.X, Mathf.Max(cam.Y, bestP.Y + 3f), bestP.Z), out var w2);
                why = $"shore {r:F0} m away ({w2}; {depth:F1} m of water under the camera)";
                return f;
            }
        }
        why = $"water surface ({depth:F1} m deep)";
        return feet + Vector3.Up * (depth - 1.3f);
    }

    // EnterPlayMode hook (after the spec grid / first bodies exist): put the player on the floor under the camera.
    void PlayStartPlace()
    {
        var p0 = _player.GlobalPosition; _playTerrainOff = false;
        var spot = PlayStartSpot(_playCamPos, out _playStartWhy);
        _player.GlobalPosition = spot + Vector3.Up * 0.02f; _player.Velocity = Vector3.Zero;
        if (new Vector2(spot.X - p0.X, spot.Z - p0.Z).Length() > 1f) { UpdateTerrainPatch(true); RefreshPlayBodies(true); }
        GD.Print($"[play] start on {_playStartWhy} at {spot} (camera {_playCamPos})");
    }
}
