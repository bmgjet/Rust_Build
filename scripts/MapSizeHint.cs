namespace RustBuild;

// Size hint for maps whose size field is unset (0xFFFFFFFF, e.g. NZNaval.2.6): without it the loader guesses the smallest
// power of two around the prefabs (8192), but the server runs such a map at its server.worldsize (8000 for the NZNaval demos),
// which scales every position by 2.4 %. The Demo Player sets it from the demo header while it opens the map.
public partial class Main
{
    int _mapSizeHint;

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
