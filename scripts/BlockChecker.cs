using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Building blocks must draw only their grade skin: the block entity's own layer-21 renderer is a grey dev-grid placeholder
// ("foundation.collision", material dev.world.Grey) that the game never shows (AddBlockSkin blanks it).
public partial class Main
{

    // Builds foundation / floor / wall in twig and stone (and the planner ghost) and fails on any visible mesh outside the
    // block's skin or any dev.* material. Built blocks are normal undo steps (the caller undoes them).
    string BpCheckerScan(float x, float z, System.Action<string> F)
    {
        var sb = new System.Text.StringBuilder(" checker:");
        int k = 0;
        foreach (var file in new[] { "foundation.prefab", "floor.prefab", "wall.prefab" })
            foreach (int grade in new[] { 0, 2 })
            {
                var def = BpDefNamed(file);
                if (def == null) { F("checker: no def " + file); continue; }
                float gx = x + (k % 2) * 5f, gz = z + (k / 2) * 5f; k++;
                var ins = BpCreate(def, BpMirror(new Vector3(gx, SampleTerrain(gx, gz) + (file == "foundation.prefab" ? 0f : 1f), gz)), Quaternion.Identity, grade);
                if (ins == null) { F($"checker: build {file}"); continue; }
                var bad = BpPlaceholderMeshes(ins.Node);
                int skin = ins.Node.GetNodeOrNull("BlockSkin")?.FindChildren("*", "MeshInstance3D", true, false).Count(n => n is MeshInstance3D m && m.Mesh != null) ?? 0;
                sb.Append($" {System.IO.Path.GetFileNameWithoutExtension(file)}[{GradeNames[grade]}]:skin{skin}/bad{bad.Count}");
                if (skin == 0) F($"checker: {file} {GradeNames[grade]} has no skin meshes");
                foreach (var b in bad) F($"checker: {file} {GradeNames[grade]} draws {b}");
            }
        if (_bpGhost != null && GodotObject.IsInstanceValid(_bpGhost))
        {
            var gb = BpPlaceholderMeshes(_bpGhost);
            sb.Append($" ghost:bad{gb.Count}");
            foreach (var b in gb) F("checker: ghost draws " + b);
        }
        return sb.ToString();
    }

    List<string> BpPlaceholderMeshes(Node root)
    {
        var bad = new List<string>();
        var skin = root.GetNodeOrNull("BlockSkin");
        foreach (var n in root.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || mi.Mesh == null || !mi.Visible) continue;
            bool inSkin = skin != null && skin.IsAncestorOf(mi);
            string mats = string.Join(",", Enumerable.Range(0, mi.Mesh.GetSurfaceCount()).Select(s => (mi.GetSurfaceOverrideMaterial(s) ?? mi.Mesh.SurfaceGetMaterial(s))?.ResourceName ?? ""));
            if (!inSkin || mats.Contains("dev.") || mi.Mesh.ResourceName.EndsWith(".collision")) bad.Add($"{mi.Mesh.ResourceName}({mats})");
        }
        return bad;
    }
}
