namespace RustBuild;

// Size hint for maps whose size field is unset (0xFFFFFFFF, e.g. NZNaval.2.6): without it the loader guesses the smallest
// power of two around the prefabs (8192), but the server runs such a map at its server.worldsize (8000 for the NZNaval demos),
// which scales every position by 2.4 %. The Demo Player sets it from the demo header while it opens the map.
public partial class Main
{
    int _mapSizeHint;
}
