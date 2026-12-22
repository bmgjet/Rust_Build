using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using GameObject = AssetStudio.GameObject;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Custom prefabs (.prefab groups): the standard format stores building blocks in member 10 (SerializedBlockList, block + grade),
// not in the prefab list, so bases saved as custom prefabs loaded with no members and placed nothing. Blocks are
// now merged into the group with their grade (skin drawn like map blocks) and written back to member 10 on save.
// Selecting a custom prefab also shows all of its parts in the library preview.
public partial class Main
{
    readonly Dictionary<PrefabData, int> _customGrades = new(ReferenceEqualityComparer.Instance);

    List<PrefabData> CustomGroupMembers(PrefabBrushFile file)
    {
        _customGrades.Clear();
        var all = new List<PrefabData>(file.prefabs);
        foreach (var b in file.serializedBlocks?.list ?? new List<PBBlockData>())
        {
            if (b?.prefabData == null || b.prefabData.id == 0) continue;
            all.Add(b.prefabData);
            _customGrades[b.prefabData] = System.Math.Clamp(b.grade, 0, GradeNames.Length - 1);
            BuildingSkinsCopyFromBlockData(b);   // BuildingSkinsCopy.cs: skin + wallpaper
        }
        return all;
    }

    Node3D PlaceCustomMember(GameObject go, string path, GTransform xf, PrefabData e)
    {
        _blockBuildGrade = _customGrades.TryGetValue(e, out int g) ? g : 0;
        try { return PlacePrefabXf(go, path, xf); } finally { _blockBuildGrade = 0; }
    }

    void NoteCustomMemberGrade(Inst ins, PrefabData e)
    {
        if (_customGrades.TryGetValue(e, out int g)) _blockGrade[ins] = g;
        BuildingSkinsCopyCustomPlaced(ins, e);   // BuildingSkinsCopy.cs
    }

    void AddCustomMember(PrefabBrushFile file, Inst ins, PrefabData pd)
    {
        if (IsBlockInst(ins)) file.serializedBlocks.list.Add(BuildingSkinsCopyToBlockData(ins, new PBBlockData { prefabData = pd, grade = BlockGrade(ins) }));   // BuildingSkinsCopy.cs: + skin / wallpaper
        else file.prefabs.Add(pd);
    }

    // Library preview of the armed custom prefab: every member (mesh-less ones as gizmos), framed like UpdatePreview.
    void UpdateCustomPreview()
    {
        if (_previewVp == null || _previewRoot == null || _customGroup == null || bundles == null) return;
        _previewPath = "custom:" + _customGroupFile;
        _previewRoot.RotationDegrees = new Vector3(0f, LibRotOf(_previewPath) * 90f, 0f);   // LibraryIcons.cs: remembered preview rotation
        foreach (var c in _previewRoot.GetChildren()) { _previewRoot.RemoveChild(c); c.Free(); }
        var holder = new Node3D { Name = "CustomPreview" };
        _previewRoot.AddChild(holder);
        int n = 0;
        PlaceWarmPaths(_customGroup.Select(e => pool.TryGet(e.id)));   // PlaceWarm.cs
        foreach (var e in _customGroup)
        {
            n++;
            string p = pool.TryGet(e.id);
            var go = p == null ? null : bundles.ResolveGameObject(p);
            if (go == null) continue;
            var node = PlaceCustomMember(go, p, CustomMemberLocal(e), e);
            if (node != null) holder.AddChild(node);
        }
        var extras = CustomExtrasNode(_customBrushFile, false);   // CustomPreview.cs: terrain patch + paths
        if (extras != null) holder.AddChild(extras);
        HideGizmoBits(holder);
        GAABB bounds = default; bool any = false;
        void Collect(Node nd)
        {
            if (IsGizmoNode(nd)) return;
            if (nd is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
            { var wb = mi.GlobalTransform * mi.Mesh.GetAabb(); bounds = any ? bounds.Merge(wb) : wb; any = true; }
            foreach (var ch in nd.GetChildren()) Collect(ch);
        }
        Collect(holder);
        if (!any) { GD.Print($"[preview] custom '{System.IO.Path.GetFileName(_customGroupFile)}' no meshes"); LibPreviewRotSync(); return; }
        var center = bounds.GetCenter();
        float dist = Mathf.Max(bounds.Size.Length(), 0.5f) * 1.5f;
        _previewCam.Position = center + new Vector3(dist * 0.5f, dist * 0.75f, dist * 0.5f);
        _previewCam.LookAt(center, Vector3.Up);
        LibPreviewRotSync();
        GD.Print($"[preview] custom '{System.IO.Path.GetFileName(_customGroupFile)}' parts={holder.GetChildCount()} size={bounds.Size} rot={LibRotOf(_previewPath) * 90}°");
    }

}
