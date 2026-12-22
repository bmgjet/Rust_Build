using Godot;
using AssetStudio;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Building planner, part 5: the aim is a real raycast, like the game's planner. The ray stops at the first solid surface —
// terrain, a building block, or a prefab with colliders on the placement layers (Deployed, World, Construction, Terrain,
// Transparent; render triangles stand in for the colliders) — and sockets only count when their select box lies in front of
// that hit (before, any socket box within 9 m of the ray up to the terrain snapped, through walls and floors). Foundations
// only get a ground target on terrain or on World-layer prefabs (rocks, cliffs), never on top of buildings or deployables, and
// SocketMod_TerrainCheck also counts World-layer colliders within 3 m above the point (SocketMod_TerrainCheck.IsInTerrain).
public partial class Main
{
    const int BpAimMask = (1 << 8) | (1 << 16) | (1 << 21) | (1 << 23) | (1 << 24);
    const int BpWorldMask = 1 << 16;
    const float BpCell = 32f;
    sealed class BpSolid { public Inst Ins; public GAABB Box; public int Mask; }
    readonly Dictionary<string, int> _bpColMask = new(System.StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(int, int), List<BpSolid>> _bpGrid = new();
    int _bpGridStamp = -1;
    Vector3? _bpEyeU;   // play mode: the player's eyes (Unity space); null in the editor (reach: BuildingReach.cs)

    // Layers of the GameObjects in a prefab that carry a collider (active objects only); building blocks are Construction.
    int BpPrefabColMask(string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        if (_bpColMask.TryGetValue(path, out int m)) return m;
        m = 0;
        var go = ResolveDataGo(path);
        void Walk(GameObject g, int depth)
        {
            if (g == null || depth > 40) return;
            g.EnsureLinks();
            if (depth > 0 && !g.m_IsActive) return;
            foreach (var cp in g.m_Components)
                if (cp.TryGet<AssetStudio.Object>(out var c) && c.type is ClassIDType.MeshCollider or ClassIDType.BoxCollider or ClassIDType.CapsuleCollider or ClassIDType.SphereCollider) { m |= 1 << (g.m_Layer & 31); break; }
            if (g.m_Transform != null)
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, depth + 1);
        }
        if (go != null) Walk(go, 0);
        if ((path.StartsWith(BpRoot, System.StringComparison.OrdinalIgnoreCase) || IsBoatBlockPath(path)) && BlockInfoFor(null, path) != null) m |= 1 << 21;
        _bpColMask[path] = m;
        return m;
    }

    void BpGridEnsure()
    {
        int stamp = instances.Count * 7919 + _undoTop;
        if (stamp == _bpGridStamp) return;
        _bpGridStamp = stamp;
        _bpGrid.Clear();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.Visible) continue;
            int mask = BpPrefabColMask(InstPath(ins));   // every layer with colliders: callers choose by mask (AiZones.cs asks for all)
            if (mask == 0) continue;
            var g = InstGeoOf(ins);
            if (g == null || !g.Any) continue;
            var s = new BpSolid { Ins = ins, Box = g.All, Mask = mask };
            int x0 = (int)Mathf.Floor(g.All.Position.X / BpCell), x1 = (int)Mathf.Floor(g.All.End.X / BpCell);
            int z0 = (int)Mathf.Floor(g.All.Position.Z / BpCell), z1 = (int)Mathf.Floor(g.All.End.Z / BpCell);
            if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > 4096) continue;   // degenerate bounds
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    if (!_bpGrid.TryGetValue((x, z), out var l)) _bpGrid[(x, z)] = l = new List<BpSolid>();
                    l.Add(s);
                }
        }
    }

    // Nearest solid surface along the ray (Godot space, unit d) within maxT. ground = terrain or a World-layer prefab.
    bool BpRaySolid(Vector3 o, Vector3 d, float maxT, out float t, out Vector3 hit, out Vector3 normal, out bool ground, out Inst ins, int mask = BpAimMask)
    {
        t = maxT; hit = default; normal = Vector3.Up; ground = false; ins = null;
        bool any = false;
        if ((mask & (1 << 23)) != 0 && RayTerrain(o, d, out var th) && o.DistanceTo(th) <= t) { t = o.DistanceTo(th); hit = th; normal = TerrainNormal(th); ground = true; any = true; }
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
                        if ((so.Mask & mask) == 0 || !seen.Add(so) || !InstAlive(so.Ins)) continue;
                        if (!RayAabb(o, d, so.Box, out float tb) || tb > t) continue;
                        float tr = Mathf.Max(tb, 0f);
                        if (!PickRefineFast(so.Ins, o, d, ref tr) || tr > t || tr < 0f) continue;
                        t = tr; hit = o + d * tr; normal = Vector3.Up; ins = so.Ins; any = true;
                        ground = (so.Mask & BpWorldMask) != 0;
                    }
                }
        }
        return any;
    }

    // SocketMod_TerrainCheck's World-layer part: a World collider within 3 m above the point (ray from +3 m down).
    bool BpWorldBelow(Vector3 g) => BpRaySolid(g + Vector3.Up * 3f, Vector3.Down, 3f, out _, out _, out _, out _, out _, BpWorldMask);
}
