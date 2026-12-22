using Godot;

namespace RustBuild;

// View ▸ Overlays ▸ DeepSea Zone: the server's DeepSea bounds as one blue cube. Unity server code:
//   DeepSeaBounds = new Bounds(new Vector3(-5900f, 0f, 0f), new Vector3(4000f, 4000f, 4000f))
//   SeaFloorDepth = -50f
// and CreateRadVolumes puts its edges at DeepSeaBounds.size.x / ±2 and .z / ±2 around a 250 m wide radiation strip.
// The editor keeps Unity's x (east) / y (up) / -z (north) mirror, so the cube centre is (-5900, 0, 0) in Godot too:
// x -7900..-3900 is west of the map, z -2000..2000, y -2000..2000. The blue fill is translucent; the bright edges
// make it easy to find the far-off deep sea islands (and the radiation band there) without leaving the map view.
public partial class Main
{
    static readonly Vector3 DeepSeaBoundsCentre = new(-5900f, 0f, 0f);
    static readonly Vector3 DeepSeaBoundsSize = new(4000f, 4000f, 4000f);

    bool _deepSeaOn = false;
    Node3D _deepSeaRoot;
    MeshInstance3D _deepSeaFill;

    void DeepSeaLoadPrefs(ConfigFile cf) => _deepSeaOn = (bool)cf.GetValue("view", "deepSeaZone", false);

    void DeepSeaSavePrefs(ConfigFile cf) => cf.SetValue("view", "deepSeaZone", _deepSeaOn);

    public void SetDeepSeaZone(bool on)
    {
        _deepSeaOn = on;
        UpdateDeepSeaZone();
        GD.Print($"[view] deep sea zone={on}");
        SavePrefs();
    }

    void DeepSeaZoneTick() => UpdateDeepSeaZone();

    void UpdateDeepSeaZone()
    {
        bool want = _deepSeaOn && _world != null;
        if (want && (_deepSeaRoot == null || !GodotObject.IsInstanceValid(_deepSeaRoot))) BuildDeepSeaZone();
        if (_deepSeaRoot != null && GodotObject.IsInstanceValid(_deepSeaRoot) && _deepSeaRoot.Visible != want) _deepSeaRoot.Visible = want;
    }

    void BuildDeepSeaZone()
    {
        _deepSeaRoot = new Node3D { Name = "DeepSeaZoneOverlay", Visible = false, Position = DeepSeaBoundsCentre };
        AddChild(_deepSeaRoot);   // not under the world / an instance: never picked, saved or box-selected

        var fillMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.18f, 0.55f, 1f, 0.12f),
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            DisableReceiveShadows = true,
            RenderPriority = 90,
        };
        _deepSeaFill = new MeshInstance3D
        {
            Name = "VolViewDeepSeaFill", Mesh = new BoxMesh { Size = DeepSeaBoundsSize },
            MaterialOverride = fillMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _deepSeaRoot.AddChild(_deepSeaFill);

        var edgeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.2f, 0.75f, 1f, 0.95f),
            NoDepthTest = true, DisableReceiveShadows = true, RenderPriority = 120,
        };
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Lines);
        Vector3 Half = DeepSeaBoundsSize * 0.5f;
        Vector3 C(int i) => new((i & 1) != 0 ? Half.X : -Half.X, (i & 2) != 0 ? Half.Y : -Half.Y, (i & 4) != 0 ? Half.Z : -Half.Z);
        foreach (var (a, b) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) })
        {
            im.SurfaceSetColor(edgeMat.AlbedoColor);
            im.SurfaceAddVertex(C(a));
            im.SurfaceSetColor(edgeMat.AlbedoColor);
            im.SurfaceAddVertex(C(b));
        }
        im.SurfaceEnd();
        var edges = new MeshInstance3D
        {
            Name = "VolViewDeepSeaEdges", Mesh = im, MaterialOverride = edgeMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, GIMode = GeometryInstance3D.GIModeEnum.Disabled,
        };
        _deepSeaRoot.AddChild(edges);

        // A label at the cube's west edge, so the far-off bounds read as "DeepSea Zone" even from above.
        var label = new Label3D
        {
            Text = "DeepSea Zone", FontSize = 128, PixelSize = 0.025f, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            OutlineSize = 18, Modulate = new Color(0.55f, 0.85f, 1f, 0.95f), Position = new Vector3(-Half.X, 0f, -Half.Z),
        };
        _deepSeaRoot.AddChild(label);
    }
}
