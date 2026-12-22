using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// View ▸ Prevent Building Volumes / Safe Zones / Other Trigger Volumes: coloured translucent volumes, independent of
// View ▸ Volumes. Sources: the modding volume prefabs (volumes_and_triggers/*, shape = the prefab's own collider)
// and, inside monuments, colliders on Rust's Prevent_Building layer (29) and TriggerSafeZone objects. Nodes are
// children of the prefab instance so they follow moves; rebuilt when instances are added/removed.
public partial class Main
{
    const int VvMenuBase = 40;
    static readonly string[] VvNames = { "Prevent Building Volumes", "Safe Zones", "Other Trigger Volumes" };
    static readonly Color[] VvColors = { new(1f, 0.16f, 0.10f, 0.24f), new(0.15f, 1f, 0.35f, 0.22f), new(0.35f, 0.55f, 1f, 0.18f) };
    readonly bool[] _vvOn = new bool[3];
    readonly List<MeshInstance3D>[] _vvNodes = { new(), new(), new() };
    StandardMaterial3D[] _vvMats;
    int _vvInstCount = -1, _vvSpecCount = -1;
    double _vvNextCheck;
    readonly Dictionary<string, List<(Godot.Mesh mesh, Transform3D xf)>> _vvPrefabShapes = new();
    readonly Dictionary<(SerializedFile, long), bool> _safeZoneGo = new();
    readonly HashSet<Node3D> _safeZoneHosts = new();

    public void SetVolumeView(int k, bool on)
    {
        _vvOn[k] = on;
        if (on) RebuildVolumeViews();
        foreach (var n in _vvNodes[k]) if (GodotObject.IsInstanceValid(n)) n.Visible = on;
        GD.Print($"[volview] {VvNames[k]} {(on ? "ON" : "OFF")} nodes={_vvNodes[k].Count}");
    }

    void VolumeViewsTick()
    {
        if (!_vvOn[0] && !_vvOn[1] && !_vvOn[2]) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _vvNextCheck) return;
        _vvNextCheck = now + 1.0;
        if (instances.Count != _vvInstCount || _volSpecs.Count != _vvSpecCount) RebuildVolumeViews();
    }

    static int VolumePrefabCategory(string path)
    {
        if (path.Contains("prevent_building")) return 0;
        if (path.Contains("safezone")) return 1;
        return 2;
    }

    // Hook point for safezone detection on monument colliders (called lazily from the spec's host GameObject name).
    bool IsSafeZoneGo(GameObject go)
    {
        var key = (go.assetsFile, go.m_PathID);
        if (_safeZoneGo.TryGetValue(key, out bool yes)) return yes;
        yes = false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "TriggerSafeZone") { yes = true; break; }
        return _safeZoneGo[key] = yes;
    }

    void RebuildVolumeViews()
    {
        foreach (var l in _vvNodes) { foreach (var n in l) if (GodotObject.IsInstanceValid(n)) n.QueueFree(); l.Clear(); }
        _vvInstCount = instances.Count; _vvSpecCount = _volSpecs.Count;
        _vvMats ??= VvColors.Select(c => new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = c, CullMode = BaseMaterial3D.CullModeEnum.Disabled, RenderPriority = 90, NoDepthTest = false,
        }).ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 1) modding volume prefabs
        var volRoots = new HashSet<Node>();
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
            string path = PathOf(ins);
            if (!IsTriggerVolume(path)) continue;
            int cat = VolumePrefabCategory(path);
            volRoots.Add(ins.Node);
            foreach (var s in VolumePrefabShapes(path)) AddVolView(cat, ins.Node, s);
        }
        // 2) monument colliders: Prevent_Building layer + TriggerSafeZone objects
        foreach (var s in _volSpecs)
        {
            if (!s.Enabled || s.Host == null || !GodotObject.IsInstanceValid(s.Host)) continue;
            int cat = s.Layer == 29 ? 0 : (s.Trigger && _safeZoneHosts.Contains(s.Host) ? 1 : -1);
            if (cat < 0 || UnderAny(s.Host, volRoots)) continue;   // volume prefabs are drawn from their own shapes above
            AddVolView(cat, s.Host, SpecShape(s, Transform3D.Identity));
        }
        GD.Print($"[volview] rebuilt pb={_vvNodes[0].Count} safezone={_vvNodes[1].Count} other={_vvNodes[2].Count} in {sw.ElapsedMilliseconds} ms");
    }

    static bool UnderAny(Node n, HashSet<Node> roots)
    {
        for (int d = 0; n != null && d < 40; d++, n = n.GetParent()) if (roots.Contains(n)) return true;
        return false;
    }

    // Shape of a modding volume prefab = its colliders (root + children, with their local transforms); unit cube fallback
    // (the instance scale is the size).
    List<(Godot.Mesh mesh, Transform3D xf)> VolumePrefabShapes(string path)
    {
        if (_vvPrefabShapes.TryGetValue(path, out var l)) return l;
        l = new List<(Godot.Mesh, Transform3D)>();
        try
        {
            var root = ResolveDataGo(path);
            void Walk(GameObject g, Transform3D acc, int depth)
            {
                foreach (var s in ReadColliderTemplates(g))
                {
                    if (s.Kind == 3)
                    {
                        ArrayMesh am = null;
                        if (s.ColMesh != null) am = ColMeshOf(s.ColMesh, g);
                        if (am != null) l.Add((am, acc));
                    }
                    else l.Add(SpecShape(s, acc));
                }
                if (depth > 6 || g.m_Transform?.m_Children == null) return;
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg) && cg.m_IsActive)
                        Walk(cg, acc * LocalTransform(ct), depth + 1);
            }
            if (root != null) Walk(root, Transform3D.Identity, 0);
        }
        catch (System.Exception e) { GD.Print($"[volview] {path}: {e.Message}"); }
        // unresolvable collider: prevent_building_cylinder's child "default" (MeshCollider, local y=1) = Unity-style
        // cylinder r 0.5 h 2 standing on the origin
        if (l.Count == 0) l.Add(path.Contains("cylinder") ? (_vvCylinder, new Transform3D(Basis.Identity.Scaled(new Vector3(1, 2, 1)), new Vector3(0, 1, 0)))
                                                          : (path.Contains("sphere") ? _vvSphere : _vvBox, Transform3D.Identity));
        return _vvPrefabShapes[path] = l;
    }

    (Godot.Mesh, Transform3D) SpecShape(VolSpec s, Transform3D acc)
    {
        if (s.Kind == 3 && s.Mesh != null) return (s.Mesh, acc);
        return (s.Kind == 1 ? _vvSphere : _vvBox, acc * new Transform3D(Basis.Identity.Scaled(s.Size), s.Center));
    }

    static readonly BoxMesh _vvBox = new() { Size = Vector3.One };
    static readonly SphereMesh _vvSphere = new() { Radius = 0.5f, Height = 1f, RadialSegments = 24, Rings = 12 };
    static readonly CylinderMesh _vvCylinder = new() { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1f, RadialSegments = 24 };

    void AddVolView(int cat, Node3D host, (Godot.Mesh mesh, Transform3D xf) shape)
    {
        var mi = new MeshInstance3D
        {
            Name = "VolView" + cat, Mesh = shape.mesh, Transform = shape.xf, MaterialOverride = _vvMats[cat],
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = _vvOn[cat],
        };
        host.AddChild(mi);
        _vvNodes[cat].Add(mi);
    }

    // Hook (CollectColliders): remember hosts of TriggerSafeZone colliders.
    void NoteSafeZoneHost(GameObject go, Node3D host)
    {
        if (host != null && IsSafeZoneGo(go)) _safeZoneHosts.Add(host);
    }

}
