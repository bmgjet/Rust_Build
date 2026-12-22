using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Grab handles for prefabs without a model (sound emitters like river-sound-emitter, effects, spawn points, logic
// markers): a round billboard of constant screen size (cyan = sound, orange = effect, grey = other) on the grey marker,
// clickable within ~14 px at any distance up to 160 m (the 0.3 m cube and the name text were hard to hit).
// View ▸ Show Gizmos off hides markers, handles, name tags, the radiation sphere gizmo, the transform gizmo, the
// selection box, path node handles and IO / NPC markers, so effects can be watched on their own. Handles, tags and
// those editor overlays sit on render layer 19 (camera cull mask); marker meshes are hidden directly.
public partial class Main
{
    const uint GizmoLayer = 1u << 18;
    const float FxHandleRange = 160f, FxHandlePickPx = 14f, FxHandlePixel = 0.00045f;
    readonly Dictionary<Node3D, Sprite3D> _fxHandles = new();
    static ImageTexture _fxHandleTex;
    bool _gizmosShown = true, _gzPlayWas;
    double _gzLayerNext;

    static ImageTexture FxHandleTex()
    {
        if (_fxHandleTex != null) return _fxHandleTex;
        const int n = 64;
        var img = Image.CreateEmpty(n, n, false, Image.Format.Rgba8);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float d = new Vector2(x + 0.5f - n * 0.5f, y + 0.5f - n * 0.5f).Length() / (n * 0.5f);
                Color c = d > 1f ? new Color(0, 0, 0, 0) : d > 0.78f ? new Color(0.05f, 0.05f, 0.05f, 0.9f) : d > 0.3f ? new Color(1, 1, 1, 0.78f) : new Color(1, 1, 1, 1);
                img.SetPixel(x, y, c);
            }
        return _fxHandleTex = ImageTexture.CreateFromImage(img);
    }

    static Color FxHandleColor(string path)
    {
        string p = (path ?? "").ToLowerInvariant();
        if (p.Contains("sound") || p.Contains("ambience") || p.Contains("audio") || p.Contains("music")) return new Color(0.3f, 0.85f, 1f);
        if (p.Contains("/fx/") || p.Contains("effect") || p.Contains("particle") || p.Contains("fire") || p.Contains("smoke") || p.Contains("steam")) return new Color(1f, 0.6f, 0.15f);
        if (p.Contains("spawn")) return new Color(0.55f, 1f, 0.45f);
        return new Color(0.82f, 0.82f, 0.85f);
    }

    // AddPrefabGizmo hook (after the grey marker / magenta gizmo was added to a prefab without a model).
    void FxHandleAdd(Node3D root, string path)
    {
        var gz = root.GetNodeOrNull<Node3D>("Gizmo");
        if (gz == null || root.GetNodeOrNull("FxHandle") != null) return;
        if (!_gizmosShown) gz.Visible = false;
        if (root.GetNodeOrNull<Label3D>("GizmoLabel") is Label3D l) l.Layers = GizmoLayer;
        float sc = Mathf.Max(0.01f, root.Transform.Basis.Scale.X);
        var s = new Sprite3D
        {
            Name = "FxHandle", Texture = FxHandleTex(), PixelSize = FxHandlePixel, FixedSize = true,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Shaded = false, AlphaCut = SpriteBase3D.AlphaCutMode.Discard,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.Linear, Modulate = FxHandleColor(path), Position = gz.Position + new Vector3(0, 0.45f, 0),   // above the grass
            Scale = Vector3.One / sc, Layers = GizmoLayer, VisibilityRangeEnd = FxHandleRange, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        root.AddChild(s);
        _fxHandles[root] = s;
    }

    // PickAllFast hook: handles within FxHandlePickPx of the cursor count as hits (distance along the ray).
    void FxHandlePickHits(Vector2 mouse, Vector3 from, Vector3 dir, List<(Inst ins, float t)> hits)
    {
        if (!_gizmosShown || _playMode || _fxHandles.Count == 0 || _cam == null) return;
        float r = FxHandlePickRadius();
        var cp = _cam.GlobalPosition;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !_fxHandles.TryGetValue(ins.Node, out var s)) continue;
            if (_hiddenByFilter.Contains(ins) || SelBlocked(ins) || !GodotObject.IsInstanceValid(s) || !s.IsVisibleInTree()) continue;
            var wp = s.GlobalPosition;
            if (wp.DistanceTo(cp) > FxHandleRange || _cam.IsPositionBehind(wp)) continue;
            if (_cam.UnprojectPosition(wp).DistanceTo(mouse) > r) continue;
            if (hits.Exists(h => h.ins == ins)) continue;
            hits.Add((ins, Mathf.Max((wp - from).Dot(dir), 0f)));
        }
    }

    float FxHandlePickRadius()
    {
        float vpH = GetViewport().GetVisibleRect().Size.Y;
        float px = 32f * FxHandlePixel * vpH / (2f * Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f));   // drawn radius
        return Mathf.Max(FxHandlePickPx, px + 4f);
    }

    public void SetGizmosShown(bool on)
    {
        _gizmosShown = on;
        if (!_playMode) FxGizmoApplyVisible();
        FxGizmoLayers();
        FxGizmoTick();
        SavePrefs();
        GD.Print($"[gizmos] show={on} handles={_fxHandles.Count}");
    }

    void FxGizmoApplyVisible()
    {
        foreach (var kv in _fxHandles)
            if (GodotObject.IsInstanceValid(kv.Key) && kv.Key.GetNodeOrNull<Node3D>("Gizmo") is Node3D g) g.Visible = _gizmosShown;
        foreach (var ins in instances)
        {
            if (ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
            string p = PathOf(ins);
            if (p == null || !p.EndsWith("/radiationsphere.prefab", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var nm in new[] { "RadiationSphere", "RadiationSphereRim" }) if (ins.Node.GetNodeOrNull<Node3D>(nm) is Node3D g) g.Visible = _gizmosShown;
            if (ins.Node.GetNodeOrNull<Label3D>("GizmoLabel") is Label3D l) l.Layers = GizmoLayer;
        }
    }

    IEnumerable<Node3D> FxGizmoOverlays()
    {
        foreach (var n in new Node3D[] { _selBox, _gzRoot, _gzRotMi, _handleMM, _pedLabelRoot, _pedSelMM, _pedGizmo, _ioHandleRoot, _ioTgtRoot, _ioMarkerRoot, _npcMarkerRoot })
            if (n != null && GodotObject.IsInstanceValid(n)) yield return n;
    }

    void FxGizmoLayers()
    {
        foreach (var n in FxGizmoOverlays()) SetLayersRec(n);
        static void SetLayersRec(Node n)
        {
            if (n is VisualInstance3D vi) vi.Layers = GizmoLayer;
            foreach (var c in n.GetChildren()) SetLayersRec(c);
        }
    }

    // EnvFxTick: camera cull mask follows Show Gizmos (and play mode); overlays created later are moved onto the layer.
    void FxGizmoTick()
    {
        if (_cam == null) return;
        bool show = _gizmosShown && !_playMode;
        uint m = _cam.CullMask, want = show ? m | GizmoLayer : m & ~GizmoLayer;
        if (m != want) _cam.CullMask = want;
        if (_gzPlayWas && !_playMode && !_gizmosShown) FxGizmoApplyVisible();   // PlayOverlaysExit showed the markers again
        _gzPlayWas = _playMode;
        if (!_gizmosShown)
        {
            double now = Time.GetTicksMsec() / 1000.0;
            if (now >= _gzLayerNext) { _gzLayerNext = now + 1.0; FxGizmoLayers(); }
        }
    }



}
