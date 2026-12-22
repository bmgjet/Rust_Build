using Godot;
using AssetStudio;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// vol25: every placed prefab that draws nothing (trigger volumes, prevent-building / -movement shapes, zones, blockers,
// spawn points, environment volumes …) gets a dummy shape at its real collider size so it can be seen, clicked, box-selected,
// moved and resized. Shape = the prefab's colliders (root + active children with their local transforms): box, sphere,
// capsule; mesh colliders as the mesh for modding volumes, else its bounds box; modding volumes without a readable collider
// fall back to the unit shape (the instance scale is the size). Prefabs without any collider keep the small grey marker +
// handle. Colour by kind (red prevent building, yellow triggers / zones, blue blockers / nav, green spawn / markers);
// translucent, unshaded, no shadows, on the gizmo render layer; shown while View ▸ Show Gizmos or Show Volumes is on, never
// in play mode. Only top-level instances (monument children keep Show Volumes). Shared meshes and materials; distant small
// shapes fade out by visibility range. The nodes are children of the instance: undo / redo / duplicate carry them, saves
// write only PrefabData.
public partial class Main
{
    static readonly Color[] InvisiblePrefabsColors = { new(1f, 0.16f, 0.1f, 0.26f), new(1f, 0.85f, 0.1f, 0.22f), new(0.25f, 0.5f, 1f, 0.26f), new(0.25f, 1f, 0.35f, 0.24f) };
    static readonly string[] InvisiblePrefabsKindNames = { "prevent building", "trigger", "blocker", "spawn/marker" };
    const string InvisiblePrefabsLegend = "Prefabs with nothing to draw show see-through shapes of their real collider size: red = prevent building, yellow = triggers and zones, blue = invisible colliders, blockers and nav, green = spawn points and markers. Prefabs without a collider show a small grey marker with a handle.";
    StandardMaterial3D[] _invisiblePrefabsMats;

    sealed class InvisibleInfo { public readonly List<(Godot.Mesh mesh, Transform3D xf, int shape)> Shapes = new(); public int Kind; public bool Fallback; }   // shape 0 box 1 sphere 2 capsule 3 mesh 4 mesh bounds 5 fallback
    readonly Dictionary<string, InvisibleInfo> _invisiblePrefabsInfo = new(System.StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<Node3D, (Inst ins, List<MeshInstance3D> nodes)> _triggerViews = new();
    readonly HashSet<Node3D> _invisiblePrefabsSeen = new();
    readonly Dictionary<(int, int), CapsuleMesh> _invisiblePrefabsCaps = new();

    static bool InvisiblePrefabsNode(Node n) => n.Name.ToString().StartsWith("Vol25");
    bool InvisiblePrefabsShown => (_gizmosShown || _volumesVisible) && !_playMode;

    StandardMaterial3D InvisiblePrefabsMat(int kind)
    {
        _invisiblePrefabsMats ??= System.Array.ConvertAll(InvisiblePrefabsColors, c => new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = c,
            CullMode = BaseMaterial3D.CullModeEnum.Back, DisableReceiveShadows = true, RenderPriority = 80,   // outer faces only: the view is not tinted from inside a big volume
        });
        return _invisiblePrefabsMats[kind];
    }

    static int InvisiblePrefabsKindOf(string path, bool invisiblePrefabsLayer, bool anyTrigger, bool anySolid)
    {
        string p = path.ToLowerInvariant(), f = System.IO.Path.GetFileNameWithoutExtension(p);
        if (p.Contains("prevent_building") || invisiblePrefabsLayer) return 0;
        if (f.Contains("spawn") || f.Contains("marker") || f.EndsWith("point") || f.Contains("_point")) return 3;
        if (f.Contains("prevent_mov") || f.Contains("invisible_collider") || f.Contains("nav") || f.Contains("blocker") || f.Contains("obstacle") || (anySolid && !anyTrigger)) return 2;
        return 1;
    }

    CapsuleMesh InvisiblePrefabsCapsule(float r, float h)
    {
        var k = ((int)System.MathF.Round(r * 100f), (int)System.MathF.Round(System.MathF.Max(h, 2f * r) * 100f));
        if (!_invisiblePrefabsCaps.TryGetValue(k, out var m)) _invisiblePrefabsCaps[k] = m = new CapsuleMesh { Radius = k.Item1 / 100f, Height = k.Item2 / 100f, RadialSegments = 20, Rings = 6 };
        return m;
    }

    // Collider shapes of a prefab (cached per path).
    InvisibleInfo InvisiblePrefabsInfoFor(string path)
    {
        if (_invisiblePrefabsInfo.TryGetValue(path, out var info)) return info;
        info = new InvisibleInfo();
        bool vol = IsTriggerVolume(path), l29 = false, trig = false, solid = false;
        try
        {
            var root = ResolveDataGo(path);
            var all = new List<(VolSpec s, GameObject g, Transform3D acc)>();
            void Walk(GameObject g, Transform3D acc, int depth)
            {
                foreach (var s in ReadColliderTemplates(g)) all.Add((s, g, acc));
                if (depth > 8 || g.m_Transform?.m_Children == null) return;
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive)
                        Walk(cg, acc * LocalTransform(ct), depth + 1);
            }
            if (root != null) { root.EnsureLinks(); Walk(root, Transform3D.Identity, 0); }
            bool anyEnabled = all.Exists(a => a.s.Enabled);
            foreach (var (s, g, acc) in all)
            {
                if (anyEnabled && !s.Enabled) continue;
                if (s.Layer == 29) l29 = true;
                if (s.Trigger) trig = true; else solid = true;
                switch (s.Kind)
                {
                    case 0: info.Shapes.Add((_vvBox, acc * new Transform3D(Basis.Identity.Scaled(s.Size), s.Center), 0)); break;
                    case 1: info.Shapes.Add((_vvSphere, acc * new Transform3D(Basis.Identity.Scaled(s.Size), s.Center), 1)); break;
                    case 2:
                        var rot = s.Dir == 0 ? new Basis(Vector3.Back, Mathf.Pi / 2f) : s.Dir == 2 ? new Basis(Vector3.Right, Mathf.Pi / 2f) : Basis.Identity;
                        info.Shapes.Add((InvisiblePrefabsCapsule(s.Radius, s.Height), acc * new Transform3D(rot, s.Center), 2));
                        break;
                    default:
                        ArrayMesh am = null;
                        if (s.ColMesh != null) am = ColMeshOf(s.ColMesh, g);
                        if (am == null) break;
                        if (vol) info.Shapes.Add((am, acc, 3));
                        else { var bb = am.GetAabb(); if (bb.HasVolume()) info.Shapes.Add((_vvBox, acc * new Transform3D(Basis.Identity.Scaled(bb.Size), bb.GetCenter()), 4)); }
                        break;
                }
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[volumes] {path}: {ex.Message}"); }
        if (vol && info.Shapes.Count == 0)
        {   // as VolumePrefabShapes: prevent_building_cylinder's MeshCollider child = cylinder r 0.5 h 2 standing on the origin
            info.Fallback = true;
            info.Shapes.Add(path.Contains("cylinder") ? (_vvCylinder, new Transform3D(Basis.Identity.Scaled(new Vector3(1, 2, 1)), new Vector3(0, 1, 0)), 5)
                                                     : (path.Contains("sphere") ? _vvSphere : _vvBox, Transform3D.Identity, 5));
        }
        info.Kind = InvisiblePrefabsKindOf(path, l29, trig, solid);
        return _invisiblePrefabsInfo[path] = info;
    }

    static int InvisiblePrefabsRealMeshes(Node n)
    {
        int c = 0;
        foreach (var ch in n.GetChildren())
        {
            string nm = ch.Name.ToString();
            if (nm == "Gizmo" || nm == "VolumeGizmo" || nm.StartsWith("Vol25") || nm.StartsWith("VolView") || nm.StartsWith("RadiationSphere")) continue;
            if (ch is MeshInstance3D mi && mi.Mesh != null) c++;
            c += InvisiblePrefabsRealMeshes(ch);
        }
        return c;
    }

    // Called once per instance root by the misc24 volume tick (placed, pasted, loaded, generated, undone / redone).
    void InvisiblePrefabsApply(Inst ins)
    {
        if (!InstAlive(ins)) return;
        var root = ins.Node;
        if (_triggerViews.TryGetValue(root, out var e)) { InvisiblePrefabsSetVis(e.nodes); return; }
        if (!_invisiblePrefabsSeen.Add(root)) return;
        string p = PathOf(ins);
        if (p == null || p.EndsWith("/radiationsphere.prefab", System.StringComparison.OrdinalIgnoreCase)) return;
        bool vol = IsTriggerVolume(p);
        if (!vol && root.GetNodeOrNull("Gizmo") == null && root.GetNodeOrNull("VolumeGizmo") == null) return;
        if (root is MeshInstance3D rm && rm.Mesh is BoxMesh && rm.MaterialOverride == _volGizmoMat)
        {   // library-placed volume (PlaceVolume): the instance node itself was the box (hidden unless Show Volumes, never pickable)
            rm.Mesh = null; rm.MaterialOverride = null; _volumeNodes.Remove(rm);
            if (!_selHidden.Contains(ins) && !_hiddenByFilter.Contains(ins)) rm.Visible = true;
        }
        if (InvisiblePrefabsRealMeshes(root) > 0) return;
        var info = InvisiblePrefabsInfoFor(p);
        if (info.Shapes.Count == 0) return;   // no collider: the grey marker + handle stay
        foreach (var ch in root.GetChildren())
        {   // copies from a duplicated node, and the plain unit box the volume had before
            if (!InvisiblePrefabsNode(ch) && ch.Name.ToString() != "VolumeGizmo") continue;
            if (ch is Node3D n3) _volumeNodes.Remove(n3);
            root.RemoveChild(ch); ch.QueueFree();
        }
        var mat = InvisiblePrefabsMat(info.Kind);
        var sc = root.GlobalTransform.Basis.Scale.Abs();
        float maxSc = Mathf.Max(sc.X, Mathf.Max(sc.Y, sc.Z));
        var list = new List<MeshInstance3D>(info.Shapes.Count);
        int i = 0;
        foreach (var (mesh, xf, _) in info.Shapes)
        {
            float size = (xf.Basis.Scale.Abs() * mesh.GetAabb().Size).Length() * maxSc;
            var mi = new MeshInstance3D
            {
                Name = "Vol25_" + i++, Mesh = mesh, Transform = xf, MaterialOverride = mat, Layers = GizmoLayer,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                VisibilityRangeEnd = Mathf.Clamp(size * 60f, 800f, 8000f), Visible = InvisiblePrefabsShown && !(_hideTrig && HideTriggersIsTrigger(info.Kind, p)),
            };
            if (HideTriggersIsTrigger(info.Kind, p)) mi.SetMeta("v25trig", true);   // HideTriggers.cs: Hide Trigger Prefabs
            root.AddChild(mi);
            list.Add(mi);
        }
        _triggerViews[root] = (ins, list);
        InstGeoDirty(ins);
    }

    void InvisiblePrefabsSetVis(List<MeshInstance3D> nodes)
    {
        bool show = InvisiblePrefabsShown;
        foreach (var n in nodes) if (GodotObject.IsInstanceValid(n) && n.Visible != (show && !(_hideTrig && n.HasMeta("v25trig")))) n.Visible = show && !(_hideTrig && n.HasMeta("v25trig"));
    }

    // Toggle change (Show Gizmos / Show Volumes / play mode).
    void InvisiblePrefabsSync()
    {
        List<Node3D> dead = null;
        foreach (var (root, e) in _triggerViews)
        {
            if (!GodotObject.IsInstanceValid(root)) { (dead ??= new()).Add(root); continue; }
            InvisiblePrefabsSetVis(e.nodes);
        }
        if (dead != null) foreach (var r in dead) _triggerViews.Remove(r);
    }

    // Instance list reset (map load / new map): forget freed roots.
    void InvisiblePrefabsPrune()
    {
        _invisiblePrefabsSeen.RemoveWhere(r => !GodotObject.IsInstanceValid(r));
        InvisiblePrefabsSync();
    }

    // RefreshProxyVisuals hook: a prefab that now draws its proxy model loses the dummy.
    void InvisiblePrefabsDrop(Inst ins)
    {
        if (ins?.Node == null || !_triggerViews.Remove(ins.Node, out var e)) return;
        foreach (var n in e.nodes) if (GodotObject.IsInstanceValid(n)) { n.GetParent()?.RemoveChild(n); n.QueueFree(); }
        InstGeoDirty(ins);
    }

    // PickRefineFast hook: a dummy volume the camera is inside is not hit from the inside (clicks reach what is in it).
    static bool InvisiblePrefabsRayInside(MeshInstance3D mi, Vector3 localOrigin) => InvisiblePrefabsNode(mi) && mi.Mesh != null && mi.Mesh.GetAabb().Grow(0.01f).HasPoint(localOrigin);
}
