using Godot;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Verifier / A-B helpers for the "too white" prefab materials (LayerBlend.cs, TerrainLayerMat.cs, TerrainOverride.cs).
public partial class Main
{
    IEnumerable<(Inst ins, MeshInstance3D mi, int s, StandardMaterial3D m)> WhiteSurfaces(string filter)
    {
        foreach (var ins in instances.Where(i => InstAlive(i) && (filter == "" || (InstPath(i) ?? "").Contains(filter, System.StringComparison.OrdinalIgnoreCase))).ToList())
            foreach (var mi in ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null || !mi.IsVisibleInTree()) continue;
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                    if (mi.GetActiveMaterial(s) is StandardMaterial3D m) yield return (ins, mi, s, m);
            }
    }

    static bool IsLayerPass(Material p) => p is ShaderMaterial sm && (sm.Shader == _layerShaderBack || sm.Shader == _layerShaderTwo) && sm.Shader != null;
    static bool HasCoverPass(StandardMaterial3D m) { for (var p = m.NextPass; p != null; p = p.NextPass) if (p is ShaderMaterial) return true; return false; }




}
