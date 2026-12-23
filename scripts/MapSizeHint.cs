namespace RustBuild;

// Size hint for maps whose size field is unset (0xFFFFFFFF, e.g. NZNaval.2.6): without it the loader guesses the smallest
// power of two around the prefabs (8192), but the server runs such a map at its server.worldsize (8000 for the NZNaval demos),
// which scales every position by 2.4 %. The Demo Player sets it from the demo header while it opens the map.
public partial class Main
{
    int _mapSizeHint;

    // The same for a map that is open already (at the guessed size): the terrain is laid out again at the size the demo was
    // recorded at. No edit: the map's size field stays unset. The guess is the power of two around the prefabs, so a size
    // that belongs to this map lies between half of it and it.
    void MapSizeHintApply(int size)
    {
        if (_world == null || _heightRaw == null || size < 512 || size == _heightSize || size > _heightSize || size * 2 <= _heightSize) return;
        if (_world.size != 0xFFFFFFFF || !MapSizeFits(_world, size)) return;
        Godot.GD.Print($"[mapsize] {_heightSize} -> {size} m: the map has no size of its own, the demo was recorded at {size} m");
        ApplyTerrainExtent(size, 0xFFFFFFFF);
    }

    // Can the map have this size? Offshore monuments stand 100–500 m past the edge (further on a map that was scaled up) and a
    // stray prefab may lie anywhere, so only many prefabs far outside mean that the size is wrong.
    static bool MapSizeFits(RustBuild.MapIO.WorldData w, float size)
    {
        if (w?.prefabs == null) return true;
        float far = System.Math.Max(size / 1.8f, size * 0.5f + 600f); int n = 0;
        foreach (var p in w.prefabs)
            if (p?.position != null && System.Math.Max(System.Math.Abs(p.position.x), System.Math.Abs(p.position.z)) > far) n++;
        return n <= System.Math.Max(5, w.prefabs.Count / 20);
    }
}
