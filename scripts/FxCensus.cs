using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// Verifier: what the game's effect prefabs are made of (particle systems and why one cannot be drawn, sound components,
// lights, trails, line renderers, decals, MonoBehaviour classes). Written to user://fx_census.txt.
public partial class Main
{

    // Effect prefabs: the game's fx folders (impacts, explosions, muzzle flashes, fire, weather…) and effects content.
    static bool FxIsEffectPath(string p) => p.Contains("/fx/") || p.Contains("/effects/") || p.Contains("/effect/") || p.StartsWith("assets/bundled/prefabs/fx");
}
public partial class Main
{
}
public partial class Main
{
}
