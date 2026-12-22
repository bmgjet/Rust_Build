using Godot;
using System;
using System.Linq;

namespace RustBuild;

// Map size limit.
// New Map, the start screen, Load Height Map, blank maps for demos / saves and the size hints of opened files stop at
// MapSizeMax: 8000 m normally, 100,000 m when the editor was started with --no-map-limit (before or after "--").
// Tools ▸ Map Size… goes to 65536 normally, so only the switch raises it (to 100,000). Opening a map always accepts a size
// field up to 100,000 m (Main.BuildTerrain, MapLoadingView, merge), so a big map made with the switch opens without it.
// Above 8192 m a new map keeps the 4097² heightmap and 2048² layers, so the terrain gets coarser (100 km ≈ 24 m per
// height sample); Rust servers only accept 1000–6000 m maps, so such a map is for other uses (the warning says so).
public partial class Main
{
    public const int MapSizeDefaultMax = 8000, MapSizeUnlockedMax = 100000;
    public const string MapSizeUnlockArg = "--no-map-limit";

    static bool? _mapSizeUnlocked;
    public static bool MapSizeUnlocked => _mapSizeUnlocked ??=
        OS.GetCmdlineArgs().Concat(OS.GetCmdlineUserArgs()).Concat(System.Environment.GetCommandLineArgs())
          .Any(a => string.Equals(a, MapSizeUnlockArg, StringComparison.OrdinalIgnoreCase));

    public static int MapSizeMax => MapSizeUnlocked ? MapSizeUnlockedMax : MapSizeDefaultMax;
    public static int MapSizeToolMax => MapSizeUnlocked ? MapSizeUnlockedMax : 65536;

    public static int ClampMapSize(int size) => Math.Clamp(size, 300, MapSizeMax);
    public static bool MapSizeOk(double size) => size >= 300 && size <= MapSizeMax;

}
