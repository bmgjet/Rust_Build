using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Hidden prefabs can be selected from the lists: Prefabs Near Camera and Scene Hierarchy select a hidden prefab — with the rest of its group — and it stays
// hidden; a see-through green copy of its meshes shows where it is while it is selected (its own meshes are not drawn,
// so the selection outline has nothing to draw on). Inspector ▸ 👁 unhides it, or select something else to leave it hidden.
// Clicking in the 3D view still ignores hidden prefabs.
public partial class Main
{
    readonly HashSet<Inst> _selHiddenSel = new();                       // hidden, chosen from a list: selectable, stays hidden
    readonly Dictionary<Inst, Node3D> _hiddenGhosts = new();
    static StandardMaterial3D _hidGhostMat;

    // The prefab and, when it is in a group, every other member.
    List<Inst> WithGroup(Inst ins)
    {
        if (ins == null) return new List<Inst>();
        if (ins.GroupId == 0) return new List<Inst> { ins };
        return instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.GroupId == ins.GroupId).ToList();
    }

    /// <summary>Select a prefab from a list: its whole group; hidden ones stay hidden (see-through copy), locked ones unlock.</summary>
    void SelectFromList(Inst ins, bool focus)
    {
        if (!InstAlive(ins)) return;
        var list = WithGroup(ins);
        foreach (var i in list) if (_selHidden.Contains(i)) _selHiddenSel.Add(i);
        var locked = list.Where(i => _selLocked.Contains(i)).ToList();
        if (locked.Count > 0) SetLocked(locked, false);
        _selection.Clear(); foreach (var i in list) _selection.Add(i);
        SetPrimaryBox(ins);
        if (focus) FocusSelected();
        int hid = list.Count(i => _selHidden.Contains(i));
        GD.Print($"[select] {InstName(ins)}{(list.Count > 1 ? $" + {list.Count - 1} in its group" : "")}{(hid > 0 ? $" ({hid} hidden: left hidden, Inspector ▸ 👁 shows)" : "")}");
    }

    // Per frame (InspectorModernTick): forget picks that left the selection, keep the see-through copies on the hidden selected.
    void HiddenSelectTick()
    {
        if (_selHiddenSel.Count == 0 && _hiddenGhosts.Count == 0) return;
        _selHiddenSel.RemoveWhere(i => !InstAlive(i) || !_selection.Contains(i) || !_selHidden.Contains(i));
        foreach (var i in _hiddenGhosts.Keys.ToList())
            if (!_selHiddenSel.Contains(i)) { if (IsInstanceValid(_hiddenGhosts[i])) _hiddenGhosts[i].QueueFree(); _hiddenGhosts.Remove(i); }
        foreach (var i in _selHiddenSel)
        {
            if (!_hiddenGhosts.TryGetValue(i, out var g) || !IsInstanceValid(g)) _hiddenGhosts[i] = g = HiddenGhostBuild(i);
            if (g == null) continue;
            // follow moves of the hidden prefab (gizmo, nudge, undo)
            foreach (var mi in g.GetChildren().OfType<MeshInstance3D>())
                if (mi.HasMeta("src") && InstanceFromId((ulong)mi.GetMeta("src")) is MeshInstance3D src) mi.GlobalTransform = src.GlobalTransform;
        }
    }

    Node3D HiddenGhostBuild(Inst ins)
    {
        if (world == null) return null;
        _hidGhostMat ??= new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled, AlbedoColor = new Color(0.35f, 1f, 0.45f, 0.22f), RenderPriority = 110,
        };
        var root = new Node3D { Name = "HiddenSelGhost" };
        world.AddChild(root);
        int n = 0;
        foreach (var mi in ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(ins.Node as MeshInstance3D))
        {
            if (mi?.Mesh == null || (mi.Layers & 1u) == 0 || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || mi.HasMeta("lodmin")) continue;
            if (mi.HasMeta("lods")) continue;   // the near LOD is enough
            var c = new MeshInstance3D { Mesh = mi.Mesh, MaterialOverride = _hidGhostMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Skeleton = new NodePath() };
            c.SetMeta("src", (long)mi.GetInstanceId());
            root.AddChild(c);
            c.GlobalTransform = mi.GlobalTransform;
            if (++n >= 400) break;
        }
        return root;
    }
}
