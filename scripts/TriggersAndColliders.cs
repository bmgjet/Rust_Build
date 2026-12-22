using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Live trigger / collider probe. Tools > Triggers And Colliders. Read-only: every 0.25 s it tests the camera
// point against the prefab and monument collider specs collected while the map was built, plus newly placed
// trigger volumes. Rows say whether the camera is inside the shape or how close it is to the surface.
public partial class Main
{
    const float TcTouchM = 0.35f;
    const int TcMaxRows = 300;

    sealed class TcRow
    {
        public VolSpec Spec;
        public Inst Ins;
        public string Type = "", Shape = "", Owner = "", Path = "", Monument = "";
        public float Signed;
        public Vector3 WorldCenter, WorldSize;
        public bool Bounds, Trigger;
    }

    PanelContainer _tcWin;
    Label _tcState, _tcCam;
    Tree _tcTree;
    Button _tcCopy;
    ServerSpawnsTicker _tcTicker;
    double _tcNext;
    long _tcRootSig = long.MinValue;
    readonly Dictionary<Node3D, Inst> _tcRoots = new();
    readonly List<TcRow> _tcRows = new();

    void ToggleTriggersAndColliders()
    {
        if (_tcWin != null && GodotObject.IsInstanceValid(_tcWin))
        {
            _tcWin.Visible = !_tcWin.Visible;
            if (_tcWin.Visible) { _tcWin.MoveToFront(); _tcNext = 0; TcRefresh(true); }
            return;
        }
        TcBuildWindow();
        _tcWin.Visible = true;
        _tcWin.MoveToFront();
        _tcNext = 0;
        TcRefresh(true);
    }

    void TcBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _tcWin = new PanelContainer
        {
            Name = "TriggersAndCollidersWindow",
            Position = new Vector2(Mathf.Max(80f, vs.X - 1280f), 64),
            CustomMinimumSize = new Vector2(760, 0),
            Visible = false,
        };
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        _tcWin.AddChild(vb);

        var hint = new Label
        {
            Text = "Live list of the trigger volumes and colliders at the camera. A row is listed while the camera is inside the shape or within 0.35 m of it; mesh colliders use their bounds. Fly the camera and the list follows.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(720, 0),
            Modulate = new Color(0.88f, 0.94f, 1f),
        };
        vb.AddChild(hint);

        _tcState = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(720, 0) };
        _tcState.AddThemeFontSizeOverride("font_size", 13);
        vb.AddChild(_tcState);

        _tcCam = new Label { Modulate = new Color(0.75f, 0.8f, 0.88f), CustomMinimumSize = new Vector2(720, 0) };
        _tcCam.AddThemeFontSizeOverride("font_size", 12);
        vb.AddChild(_tcCam);

        _tcTree = new Tree
        {
            HideRoot = true,
            Columns = 5,
            ColumnTitlesVisible = true,
            SelectMode = Tree.SelectModeEnum.Row,
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(720, 300),
            TooltipText = "Trigger volumes and colliders the camera is inside or touching.",
        };
        _tcTree.AddThemeFontSizeOverride("font_size", 13);
        int[] widths = { 85, 80, 300, 60, 130 };
        string[] titles = { "Kind", "Shape", "Prefab / Monument", "Layer", "Camera" };
        for (int c = 0; c < titles.Length; c++)
        {
            _tcTree.SetColumnTitle(c, titles[c]);
            _tcTree.SetColumnTitleAlignment(c, HorizontalAlignment.Left);
            _tcTree.SetColumnCustomMinimumWidth(c, widths[c]);
            _tcTree.SetColumnExpand(c, c == 2);
            _tcTree.SetColumnExpandRatio(c, c == 2 ? 3 : 1);
            _tcTree.SetColumnClipContent(c, true);
        }
        vb.AddChild(_tcTree);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        _tcCopy = new Button { Text = "Copy list", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copy the camera position and every listed trigger / collider as text." };
        _tcCopy.Pressed += TcCopy;
        row.AddChild(_tcCopy);
        var close = new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => _tcWin.Visible = false;
        row.AddChild(close);
        vb.AddChild(row);

        _uiLayer.AddChild(_tcWin);
        MakeFloating(_tcWin, "Triggers And Colliders", 760, 0);
        _tcTicker = new ServerSpawnsTicker { Name = "TriggersCollidersTicker", OnTick = _ => TcTick() };
        AddChild(_tcTicker);
    }

    void TcTick()
    {
        if (_tcWin == null || !GodotObject.IsInstanceValid(_tcWin) || !_tcWin.Visible) return;
        ulong now = Time.GetTicksMsec();
        if (now < _tcNext) return;
        _tcNext = now + 250;
        TcRefresh(false);
    }

    void TcEnsureRoots()
    {
        long sig = ((long)instances.Count << 32) ^ (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_world);
        if (sig == _tcRootSig) return;
        _tcRootSig = sig;
        _tcRoots.Clear();
        foreach (var ins in instances) if (InstAlive(ins)) _tcRoots[ins.Node] = ins;
    }

    Inst TcOwnerOf(Node3D host)
    {
        Node n = host;
        for (int guard = 0; n != null && guard < 256; guard++)
        {
            if (n is Node3D n3 && _tcRoots.TryGetValue(n3, out var ins)) return ins;
            if (n == world) break;
            n = n.GetParent();
        }
        return null;
    }

    void TcRefresh(bool force)
    {
        if (_tcWin == null || !GodotObject.IsInstanceValid(_tcWin)) return;
        if (_cam == null || !GodotObject.IsInstanceValid(_cam))
        {
            _tcState.Text = "No editor camera.";
            _tcCam.Text = "";
            TcFillTree();
            return;
        }
        _tcCam.Text = $"Camera  X {_cam.GlobalPosition.X:0.##}   Y {_cam.GlobalPosition.Y:0.##}   Z {0f - _cam.GlobalPosition.Z:0.##}";
        if (_world == null || _volSpecs.Count == 0 && !instances.Any(i => InstAlive(i) && IsTriggerVolume(PathOf(i))))
        {
            _tcState.Text = _world == null ? "No map open. Open a Rust map first." : "No trigger or collider data on this map.";
            _tcRows.Clear();
            TcFillTree();
            return;
        }

        TcEnsureRoots();
        var cam = _cam.GlobalPosition;
        var rows = new List<TcRow>();
        var specHosts = new HashSet<Node3D>();
        foreach (var s in _volSpecs)
        {
            if (s == null || !s.Enabled || s.Host == null || !GodotObject.IsInstanceValid(s.Host) || !s.Host.IsInsideTree()) continue;
            specHosts.Add(s.Host);
            if (!TcProbe(s, cam, out float signed, out Vector3 wc, out Vector3 ws, out bool bounds)) continue;
            var ins = TcOwnerOf(s.Host);
            string path = ins != null ? InstPath(ins) : null;
            string mon = path != null ? MonumentMapName(path) : null;
            string owner = mon != null ? "Monument: " + mon
                         : !string.IsNullOrEmpty(path) ? PrettyPrefabName(path)
                         : s.Host.Name.ToString();
            bool trig = s.Trigger || IsTriggerVolume(path);
            rows.Add(new TcRow
            {
                Spec = s, Ins = ins, Type = trig ? "Trigger" : "Collider", Trigger = trig,
                Shape = TcShapeName(s.Kind, bounds), Owner = owner, Path = path ?? "", Monument = mon ?? "",
                Signed = signed, WorldCenter = wc, WorldSize = ws, Bounds = bounds,
            });
        }

        // Trigger volumes placed in this session are a unit cube scaled by the instance node and have no
        // VolSpec yet. Include them until the map is saved and rebuilt from its collider templates.
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !IsTriggerVolume(PathOf(ins)) || specHosts.Contains(ins.Node)) continue;
            if (ins.Node == null || !GodotObject.IsInstanceValid(ins.Node) || !ins.Node.IsInsideTree()) continue;
            var bb = new Aabb(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
            float signed;
            Vector3 absSc;
            try
            {
                var gt = ins.Node.GlobalTransform;
                absSc = new Vector3(Math.Abs(gt.Basis.Scale.X), Math.Abs(gt.Basis.Scale.Y), Math.Abs(gt.Basis.Scale.Z));
                signed = TcAabbSigned(gt.AffineInverse() * cam, bb, absSc);
            }
            catch { continue; }
            if (signed > TcTouchM) continue;
            var sc = ins.Node.GlobalTransform.Basis.Scale;
            string path = PathOf(ins);
            string mon = MonumentMapName(path);
            string owner = mon != null ? "Monument: " + mon : PrettyPrefabName(path ?? "volume");
            rows.Add(new TcRow
            {
                Ins = ins, Type = "Trigger", Trigger = true, Shape = "Box",
                Owner = owner, Path = path ?? "", Monument = mon ?? "", Signed = signed,
                WorldCenter = ins.Node.GlobalPosition,
                WorldSize = new Vector3(Math.Abs(sc.X), Math.Abs(sc.Y), Math.Abs(sc.Z)),
            });
        }

        rows.Sort((a, b) =>
        {
            int c = b.Trigger.CompareTo(a.Trigger);
            if (c == 0) c = a.Signed.CompareTo(b.Signed);
            if (c == 0) c = string.Compare(a.Owner, b.Owner, StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = string.Compare(a.Path, b.Path, StringComparison.Ordinal);
            return c;
        });
        _tcRows.Clear();
        _tcRows.AddRange(rows.Take(TcMaxRows));
        int trigN = rows.Count(r => r.Trigger), colN = rows.Count - trigN;
        int inside = rows.Count(r => r.Signed <= 0f);
        _tcState.Text = rows.Count == 0
            ? "The camera is not inside or touching any trigger or collider."
            : $"{trigN} trigger(s), {colN} collider(s); {inside} contain the camera" +
              (rows.Count > TcMaxRows ? $" (showing the first {TcMaxRows})" : "") + ".";
        TcFillTree();
    }

    static string TcShapeName(int kind, bool bounds) => kind switch
    {
        0 => "Box",
        1 => "Sphere",
        2 => "Capsule",
        _ => bounds ? "Mesh (bounds)" : "Mesh",
    };

    bool TcProbe(VolSpec s, Vector3 cam, out float signed, out Vector3 wc, out Vector3 ws, out bool bounds)
    {
        signed = float.PositiveInfinity;
        wc = Vector3.Zero;
        ws = Vector3.Zero;
        bounds = false;
        Transform3D xf;
        Vector3 lp;
        try
        {
            xf = s.Host.GlobalTransform;
            lp = xf.AffineInverse() * cam;
        }
        catch { return false; }
        var sc = xf.Basis.Scale;
        var absSc = new Vector3(Math.Abs(sc.X), Math.Abs(sc.Y), Math.Abs(sc.Z));
        float maxSc = Math.Max(absSc.X, Math.Max(absSc.Y, absSc.Z));
        if (s.Kind == 3)
        {
            var mesh = s.Mesh;
            if (mesh == null) return false;
            var bb = mesh.GetAabb();
            if (bb.Size.X <= 1e-5f || bb.Size.Y <= 1e-5f || bb.Size.Z <= 1e-5f) return false;
            signed = TcAabbSigned(lp, bb, absSc);
            wc = xf * bb.GetCenter();
            ws = new Vector3(bb.Size.X * absSc.X, bb.Size.Y * absSc.Y, bb.Size.Z * absSc.Z);
            bounds = true;
        }
        else if (s.Kind == 0)
        {
            var bb = new Aabb(s.Center - s.Size * 0.5f, s.Size);
            signed = TcAabbSigned(lp, bb, absSc);
            wc = xf * s.Center;
            ws = new Vector3(s.Size.X * absSc.X, s.Size.Y * absSc.Y, s.Size.Z * absSc.Z);
        }
        else if (s.Kind == 1)
        {
            signed = ((lp - s.Center).Length() - s.Radius) * maxSc;
            wc = xf * s.Center;
            float r = s.Radius * 2f;
            ws = new Vector3(r * absSc.X, r * absSc.Y, r * absSc.Z);
        }
        else if (s.Kind == 2)
        {
            var axis = s.Dir == 0 ? Vector3.Right : s.Dir == 2 ? Vector3.Back : Vector3.Up;
            float sAxis = s.Dir == 0 ? absSc.X : s.Dir == 2 ? absSc.Z : absSc.Y;
            float sRad = s.Dir == 0 ? Math.Max(absSc.Y, absSc.Z) : s.Dir == 2 ? Math.Max(absSc.X, absSc.Y) : Math.Max(absSc.X, absSc.Z);
            float r = s.Radius * sRad;
            float half = Math.Max(0f, s.Height * sAxis * 0.5f - r);
            var axisW = (xf.Basis * axis).Normalized();
            var ctrW = xf * s.Center;
            var a = ctrW - axisW * half;
            var b = ctrW + axisW * half;
            float t = Mathf.Clamp((cam - a).Dot(b - a) / Math.Max(1e-8f, (b - a).LengthSquared()), 0f, 1f);
            var closest = a + (b - a) * t;
            signed = (cam - closest).Length() - r;
            wc = ctrW;
            ws = new Vector3(s.Radius * 2f * absSc.X, s.Height * absSc.Y, s.Radius * 2f * absSc.Z);
        }
        else return false;
        return signed <= TcTouchM;
    }

    static float TcAabbSigned(Vector3 p, Aabb bb, Vector3 scale)
    {
        var d = p - bb.GetCenter();
        var half = bb.Size * 0.5f;
        float dx = Math.Abs(d.X) - half.X;
        float dy = Math.Abs(d.Y) - half.Y;
        float dz = Math.Abs(d.Z) - half.Z;
        float sx = Math.Abs(scale.X), sy = Math.Abs(scale.Y), sz = Math.Abs(scale.Z);
        float ox = Math.Max(dx, 0f) * sx, oy = Math.Max(dy, 0f) * sy, oz = Math.Max(dz, 0f) * sz;
        float outside = MathF.Sqrt(ox * ox + oy * oy + oz * oz);
        if (outside > 0f) return outside;
        float inside = Math.Min((half.X - Math.Abs(d.X)) * sx,
                      Math.Min((half.Y - Math.Abs(d.Y)) * sy, (half.Z - Math.Abs(d.Z)) * sz));
        return -Math.Max(0f, inside);
    }

    void TcFillTree()
    {
        if (_tcTree == null || !GodotObject.IsInstanceValid(_tcTree)) return;
        _tcTree.Clear();
        var root = _tcTree.CreateItem();
        foreach (var r in _tcRows)
        {
            var it = _tcTree.CreateItem(root);
            it.SetText(0, r.Type);
            it.SetText(1, r.Shape);
            it.SetText(2, r.Owner);
            it.SetText(3, (r.Spec?.Layer ?? 0).ToString());
            it.SetText(4, r.Signed <= 0f ? $"inside {-r.Signed:0.##} m" : $"{r.Signed:0.##} m away");
            var tip = TcTooltip(r);
            for (int c = 0; c < 5; c++) it.SetTooltipText(c, tip);
            Color col = r.Trigger ? new Color(0.45f, 0.78f, 1f) : new Color(0.7f, 0.9f, 0.65f);
            for (int c = 0; c < 5; c++) it.SetCustomColor(c, col);
        }
        _tcCopy.Disabled = _tcRows.Count == 0;
    }

    string TcTooltip(TcRow r)
    {
        var sb = new StringBuilder();
        sb.Append(r.Type).Append("  ").Append(r.Shape).Append('\n').Append(r.Owner);
        if (!string.IsNullOrEmpty(r.Monument)) sb.Append("\nMonument: ").Append(r.Monument);
        if (!string.IsNullOrEmpty(r.Path)) sb.Append("\nPath: ").Append(r.Path);
        sb.Append("\nLayer: ").Append(r.Spec?.Layer ?? 0);
        sb.Append("\nSize: ").Append(r.WorldSize.X.ToString("0.##")).Append(" × ")
          .Append(r.WorldSize.Y.ToString("0.##")).Append(" × ")
          .Append(r.WorldSize.Z.ToString("0.##")).Append(" m");
        sb.Append("\nCamera: ").Append(r.Signed <= 0f ? $"inside by {-r.Signed:0.##} m" : $"{r.Signed:0.##} m away");
        if (r.Bounds) sb.Append(" (mesh collider: bounds test)");
        return sb.ToString();
    }

    void TcCopy()
    {
        var sb = new StringBuilder("Triggers And Colliders\n");
        sb.Append(_tcCam.Text).Append('\n');
        foreach (var r in _tcRows)
            sb.Append(r.Type).Append("  ").Append(r.Shape).Append("  ").Append(r.Owner).Append("  layer ").Append(r.Spec?.Layer ?? 0)
              .Append("  ").Append(r.Signed <= 0f ? $"inside {-r.Signed:0.##} m" : $"{r.Signed:0.##} m away").Append('\n');
        DisplayServer.ClipboardSet(sb.ToString());
        if (_status != null) _status.Text = "Trigger / collider list copied.";
    }
}
