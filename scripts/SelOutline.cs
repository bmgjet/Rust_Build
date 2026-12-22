using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;

namespace RustBuild;

// View ▸ Selection Outlines. The selection used to be a filled green box drawn through everything: on a monument
// (gas_station_1: 69 × 30 × 58 m — pavements, debris, the trailer, the HLOD and the cellar cave all count) it hid the
// whole prefab behind a green block. Now (map editors draw a highlight outline around the selected renderers):
//  - every solid mesh of the primary selection gets a thin green silhouette (inverted-hull MaterialOverlay, constant
//    pixel width, depth tested; leaves, decals and glass are skipped);
//  - the box is only its 12 edges, faint, from the meshes drawn up close (no shadow proxies, HLODs or far LODs).
// Driven by _selBox: SetPrimaryBox sizes it (SelOutlineAabb), PlayOverlays / the menu toggle hide it, and the ticker
// below follows its visibility and the selected instance.
// ui9: the silhouette was the back faces of a depth-tested
// inverted hull, which z-fought wherever they lay on other surfaces (the bottom of anything standing on the ground,
// touching monument pieces), and the box edges were 1.2 px fwidth bands that broke up between pixels as the view moved.
// Now the selected meshes mark the stencil buffer (invisible overlay) and the grown hull is drawn only outside that mark,
// without depth test: a steady outline of the whole silhouette, also through whatever hides it; the box is drawn as real
// line primitives by a child of _selBox (the BoxMesh itself draws nothing). The other selected prefabs: SelMulti.cs.
public partial class Main
{
    const string SelHideShader = @"
shader_type spatial;
render_mode unshaded, depth_draw_never, shadows_disabled, fog_disabled;
void vertex() { POSITION = vec4(2.0, 2.0, 2.0, 1.0); }
void fragment() { ALBEDO = vec3(0.0); }";
    const string SelMarkShader = @"
shader_type spatial;
render_mode unshaded, blend_add, cull_disabled, depth_test_disabled, depth_draw_never, shadows_disabled, fog_disabled;
stencil_mode write, compare_always, 64;
void fragment() { ALBEDO = vec3(0.0); ALPHA = 0.0; }";
    const string SelRingShader = @"
shader_type spatial;
render_mode unshaded, cull_disabled, depth_test_disabled, depth_draw_never, shadows_disabled, fog_disabled;
stencil_mode read, compare_not_equal, 64;
uniform vec4 color : source_color = vec4(0.25, 1.0, 0.45, 1.0);
uniform float width_px = 2.0;
void vertex() {
    vec4 clip = PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(VERTEX, 1.0));
    vec3 n = (MODELVIEW_MATRIX * vec4(NORMAL, 0.0)).xyz;
    vec2 pn = (PROJECTION_MATRIX * vec4(n, 0.0)).xy;
    float l = length(pn);
    if (l > 1e-6) clip.xy += pn / l * width_px * 2.0 / VIEWPORT_SIZE * clip.w;
    POSITION = clip;
}
void fragment() { ALBEDO = color.rgb; ALPHA = color.a; }";
    const int SelOutlineMaxMeshes = 4000;

    ShaderMaterial _selEdgeMat, _selHullMat;
    MeshInstance3D _selBoxLines;
    ServerSpawnsTicker _selOutlineTicker;
    Inst _selOutlineFor;
    readonly List<MeshInstance3D> _selOutlined = new();

    // SetPrimaryBox hook (in place of InstanceAabb): the box of what is drawn up close; also sets up the edge look.
    bool SelOutlineAabb(Inst ins, out GAABB aabb)
    {
        SelOutlineInit();
        bool ok = SelNearAabb(ins, out aabb) || InstanceAabb(ins, out aabb);
        if (ok && _selBoxLines != null) { _selBoxLines.Scale = aabb.Size.Max(Vector3.One * 0.02f); _selBoxLines.Layers = _selBox.Layers; }
        return ok;
    }

    void SelOutlineInit()
    {
        if (_selEdgeMat != null || _selBox == null) return;
        _selEdgeMat = new ShaderMaterial { Shader = new Shader { Code = SelHideShader } };
        _selHullMat = new ShaderMaterial { Shader = new Shader { Code = SelMarkShader }, RenderPriority = 120,
            NextPass = new ShaderMaterial { Shader = new Shader { Code = SelRingShader }, RenderPriority = 121 } };
        _selBox.MaterialOverride = _selEdgeMat;
        _selBoxLines = new MeshInstance3D { Name = "SelBoxLines", Mesh = SelLineBoxMesh(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = SelLineMat(new Color(0.2f, 1f, 0.4f, 0.75f)), Layers = _selBox.Layers };
        _selBox.AddChild(_selBoxLines);
        SelMultiInit();   // SelMulti.cs
        _selOutlineTicker = new ServerSpawnsTicker { Name = "SelOutlineTicker", OnTick = _ => SelOutlineTick(), OnExit = SelOutlineClear };
        AddChild(_selOutlineTicker);
    }

    // Meshes drawn near the camera: visible, not shadow-only, not editor overlays, no far-only LOD / HLOD.
    static bool SelNearMesh(MeshInstance3D mi) =>
        GodotObject.IsInstanceValid(mi) && mi.Mesh != null && mi.IsVisibleInTree() && mi.VisibilityRangeBegin <= 0f
        && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly && !IsOverlayMesh(mi);

    bool SelNearAabb(Inst ins, out GAABB aabb)
    {
        aabb = default;
        if (ins?.Node == null || !GodotObject.IsInstanceValid(ins.Node)) return false;
        var g = InstGeoOf(ins, true);
        if (g == null) return false;
        bool any = false;
        for (int i = 0; i < g.Meshes.Length; i++)
        {
            if (g.NoPick[i] || !g.Box[i].HasVolume() || !SelNearMesh(g.Meshes[i])) continue;
            aabb = any ? aabb.Merge(g.Box[i]) : g.Box[i]; any = true;
        }
        return any;
    }

    void SelOutlineTick()
    {
        var want = _selBox != null && _selBox.Visible && InstAlive(_selected) ? _selected : null;
        if (want == _selOutlineFor && (want == null || _selOutlined.Count == 0 || GodotObject.IsInstanceValid(_selOutlined[0]))) return;
        SelOutlineClear();
        _selOutlineFor = want;
        if (want == null) return;
        var g = InstGeoOf(want, true);
        if (g == null) return;
        foreach (var mi in g.Meshes)
        {
            if (_selOutlined.Count >= SelOutlineMaxMeshes) break;
            if (!GodotObject.IsInstanceValid(mi) || mi.Mesh == null || mi.MaterialOverlay != null || !mi.IsVisibleInTree()
                || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || IsOverlayMesh(mi) || PickIgnoreMesh(mi) || !SelHullOk(mi)) continue;
            mi.MaterialOverlay = _selHullMat;
            _selOutlined.Add(mi);
        }
    }

    // Leaf cards, decals and glass (alpha-cut / transparent / double-sided) would be filled green by a hull: skip them.
    static bool SelHullOk(MeshInstance3D mi)
    {
        for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
            if (mi.GetActiveMaterial(s) is BaseMaterial3D m && (m.Transparency != BaseMaterial3D.TransparencyEnum.Disabled || m.CullMode == BaseMaterial3D.CullModeEnum.Disabled)) return false;
        return true;
    }

    void SelOutlineClear()
    {
        foreach (var mi in _selOutlined) if (GodotObject.IsInstanceValid(mi) && mi.MaterialOverlay == _selHullMat) mi.MaterialOverlay = null;
        _selOutlined.Clear();
        _selOutlineFor = null;
    }
}
