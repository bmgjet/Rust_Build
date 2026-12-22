using Godot;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Rust grass shader biome tint: _TintBiome = the terrain splat layer whose per-biome colour multiplies the albedo
// (-1 = none). The grass / moss atlases (ground_plants, ground_plants_moss: _TintBiome 4 = grass) are pale cream textures
// that the game tints with the grass colour of the biome under them; untinted they were the white / pale tall-grass
// patches in jungle ruins, supermarkets and other monuments. Only that shader (world-space tint noise, _TintWorldScale):
// the leaf / bush foliage shader carries the same _TintBiome on already coloured atlases (strangler fig, spicebush) and
// tinting those made them near black. Same per-biome copy as _BIOMELAYER_ON (BiomeMaterial).
public partial class Main
{
    static void MarkFoliageBiomeTint(StandardMaterial3D m, ASMMat um)
    {
        if (!MatHasFloat(um, "_TintBiome") || !MatHasFloat(um, "_TintWorldScale") || !IsRustFoliageMat(um)) return;
        float v = MatFloat(um, "_TintBiome", -1f);
        int idx = (int)v;
        if (v != idx || idx < 0 || idx >= 8) return;
        m.SetMeta("biome_splat", idx);
        m.SetMeta("foliage_tint", true);
    }

}
