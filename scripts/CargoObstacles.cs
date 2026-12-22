using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// link42: cargo ship path vs icebergs and other ocean obstacles.
// Cause: the path generation (PathCargo.cs, the game's BaseBoat.GenerateOceanPatrolPath) skipped every collider on the
// Terrain layer, taking it for the height map. The game's sphere casts stop at ANY Terrain-layer hit (only non-terrain
// colliders of oil rigs are let through): icebergs, rocks and cliffs carry Terrain-layer colliders, so the editor's path
// ran straight through icebergs. Now those colliders block like the height map. Oil rigs block too (their whole footprint):
// a path through a rig is never wanted, and a map's saved path is what the server uses.
// Order: the procedural extras generate the cargo path after the custom prefabs and every generator step (island link,
// iceberg rooms, bridges…), so nothing placed by the run lands on it afterwards.
// Double Check row "cargo": path segments that pass within 15 m of an obstacle (a collider reaching the water line or land).
public partial class Main
{
    const float CargoObstaclesClear = 15f;   // cargo ship half beam (~11 m) + margin, from the blocked cells (which already add the 3 m cast radius)

    sealed class CargoObstacleHit { public Vector2 At; public float Dist; public int Seg; public string Name; public Inst Ins; }

    // segments of the map's cargo path closer than CargoObstaclesClear to an obstacle (Unity xz); one row per obstacle stretch
    List<CargoObstacleHit> CargoObstaclesScan(out int segs)
    {
        segs = 0;
        var res = new List<CargoObstacleHit>();
        var nodes = _oceanViz?.Data?.nodes;
        if (nodes == null || nodes.Length < 2 || _heightRaw == null) return res;
        var g = BuildCargoGrid(out _);
        int n = nodes.Length; segs = n;
        CargoObstacleHit cur = null;
        for (int k = 0; k < n; k++)
        {
            var a = new Vector2(nodes[k].x, nodes[k].z); var b = new Vector2(nodes[(k + 1) % n].x, nodes[(k + 1) % n].z);
            float len = a.DistanceTo(b); int m = System.Math.Max(1, Mathf.CeilToInt(len / 2f));
            for (int q = 0; q <= m; q++)
            {
                var p = a.Lerp(b, q / (float)m);
                float lim = g.Origin + g.N * g.Cell - 2f * g.Cell;
                float d = Mathf.Abs(p.X) < lim && Mathf.Abs(p.Y) < lim ? g.Near(p.X, -p.Y) : float.MaxValue;   // beyond the grid: open sea (Near there is the distance to the grid)
                if (d >= CargoObstaclesClear) { if (cur != null && p.DistanceTo(cur.At) > 60f) cur = null; continue; }
                if (d < CargoObstaclesClear && g.At(p.X, -p.Y)) d = 0f;
                if (cur != null && p.DistanceTo(cur.At) <= 60f) { if (d < cur.Dist) { cur.Dist = d; cur.At = p; } continue; }
                cur = new CargoObstacleHit { At = p, Dist = d, Seg = k };
                res.Add(cur);
            }
        }
        foreach (var h in res) CargoObstaclesName(h);
        return res;
    }

    // what the path hits: the nearest prefab reaching the water line, else land / shallow ground
    void CargoObstaclesName(CargoObstacleHit h)
    {
        var gp = new Vector3(h.At.X, 0f, -h.At.Y);
        Inst best = null; float bd = 80f;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || ins.Node == null || !ins.Node.IsInsideTree()) continue;
            var o = ins.Node.GlobalPosition;
            if (Mathf.Abs(o.X - gp.X) > 400f || Mathf.Abs(o.Z - gp.Z) > 400f) continue;
            string path = InstPath(ins) ?? "";
            if (path.Contains("/modding/volumes", System.StringComparison.OrdinalIgnoreCase) || path.Contains("/modding/", System.StringComparison.OrdinalIgnoreCase) && path.Contains("trigger")) continue;
            if (!DcWorldAabb(ins, out var box) || box.Position.Y > 3f || box.End.Y < -3f) continue;
            float dx = Mathf.Max(0f, Mathf.Max(box.Position.X - gp.X, gp.X - box.End.X)), dz = Mathf.Max(0f, Mathf.Max(box.Position.Z - gp.Z, gp.Z - box.End.Z));
            float d = Mathf.Sqrt(dx * dx + dz * dz);
            if (d < bd) { bd = d; best = ins; }
        }
        h.Ins = best;
        h.Name = best != null ? System.IO.Path.GetFileNameWithoutExtension(InstPath(best)) : HeightAt(gp.X, gp.Z) > -3f ? "land / shallow ground" : "an obstacle";
    }

    // Icebergs whose colliders never made it into the collider list (the 250 000 spec cap of very big maps fills before the
    // decor steps' icebergs load): their visible meshes reaching the water line block instead.
    void CargoObstaclesMissingCols(List<CargoCol> cols)
    {
        var bergs = instances.Where(i => InstAlive(i) && i.Node != null && i.Node.IsInsideTree() && IceIsIcebergPath(InstPath(i))).ToList();
        if (bergs.Count == 0) return;
        var hosts = new HashSet<Node>();
        foreach (var s in _volSpecs) if (!s.Trigger && s.Host != null) hosts.Add(s.Host);
        bool HasSpec(Node n) { if (hosts.Contains(n)) return true; foreach (var c in n.GetChildren()) if (HasSpec(c)) return true; return false; }
        int added = 0;
        foreach (var b in bergs)
        {
            if (HasSpec(b.Node)) continue;
            foreach (var mi in b.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null || !mi.IsVisibleInTree() || mi.VisibilityRangeBegin > 0f || IsOverlayMesh(mi)) continue;
                var fc = CargoFacesOf(mi.Mesh);
                if (fc.faces == null) continue;
                var wb = mi.GlobalTransform * fc.box;
                if (wb.Position.Y > 3f || wb.End.Y < -3f) continue;
                cols.Add(new CargoCol { Xf = mi.GlobalTransform, IsMesh = true, Faces = fc.faces }); added++;
            }
        }
        if (added > 0) GD.Print($"[cargo] {added} iceberg mesh(es) without colliders block the path");
    }

    void CargoObstaclesDoubleCheck(bool fix, ref int fixedN)   // Hook (DoubleCheck.DcRunAsync)
    {
        if (_oceanViz?.Data?.nodes == null || _oceanViz.Data.nodes.Length < 2) return;
        var hits = CargoObstaclesScan(out _);
        foreach (var h in hits.Take(40))
            _dcIssues.Add(new DcIssue { Kind = "cargo", Amount = h.Dist, Ins = h.Ins, At = new Vector3(h.At.X, 0f, -h.At.Y), Name = $"cargo ship path passes {(h.Dist <= 0f ? "through" : "next to")} {h.Name} (node {h.Seg}–{(h.Seg + 1) % _oceanViz.Data.nodes.Length}): generate the cargo path again (Path Tools ▸ Cargo) or move the nodes" });
        if (hits.Count > 40) _dcIssues.Add(new DcIssue { Kind = "cargo", Amount = 0f, At = Vector3.Zero, Name = $"{hits.Count - 40} more cargo path obstacle(s)" });
        _ = fix; _ = fixedN;
    }
}
