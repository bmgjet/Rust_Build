using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// View ▸ Show Sockets: socket nodes on every placed prefab that has sockets (PrefabSockets.cs) within the socket distance,
// nearest first up to the node limit; constant size on screen, coloured by type, a cone shows which way the socket faces.
// Click a node and drag: a rope follows the mouse; release on a compatible socket of another prefab and the first prefab
// (with the rest of the selection / its group when it is part of one) moves and turns so the two sockets join — one undo
// step. Compatible sockets light up while dragging, the rope snaps to the one under the mouse; Esc or right-click cancels.
public partial class Main
{
    float _pfsDist = 300f, _pfsPx = 14f; int _pfsMax = 300;
    UiInputRelay _pfsRelay; ServerSpawnsTicker _pfsTicker;
    Node3D _pfsRoot; MultiMeshInstance3D _pfsBall, _pfsRing, _pfsCone; Line2D _pfsRope; Label _pfsTip;
    sealed class PfsNode { public Main.Inst Ins; public PfsDef Def; public Vector3 Pos; public Basis Frame; public float Dist; public Vector2 Screen; public bool OnScreen; }
    readonly List<PfsNode> _pfsNodes = new();
    readonly List<(Inst ins, List<PfsDef> defs)> _pfsInsts = new();
    double _pfsRescanT = 99, _pfsWatchT; bool _pfsWasOn;
    PfsNode _pfsHover, _pfsDrag, _pfsSnap; HashSet<Inst> _pfsMoving; Vector2 _pfsMouse; bool _pfsMouseKnown;
    public string PfsLastJoin = "";

    void SockInit()
    {
        PfsLoad();
        _pfsNeedFamilies = _pfsFileMissing;
        _pfsRelay = new UiInputRelay { Name = "PrefabSocketInput", OnInput = PfsInput };
        AddChild(_pfsRelay);
        _pfsTicker = new ServerSpawnsTicker { Name = "PrefabSocketTicker", OnTick = PfsTick };
        AddChild(_pfsTicker);
    }

    void SockLoadPrefs(ConfigFile cf)
    {
        _pfsDist = Mathf.Clamp((float)(double)cf.GetValue("sockets", "distance", (double)_pfsDist), 10f, 5000f);
        _pfsMax = Math.Clamp((int)(long)cf.GetValue("sockets", "maxNodes", (long)_pfsMax), 10, 3000);
        _pfsPx = Mathf.Clamp((float)(double)cf.GetValue("sockets", "nodeSize", (double)_pfsPx), 4f, 40f);
    }
    void SockSavePrefs(ConfigFile cf)
    {
        cf.SetValue("sockets", "distance", (double)_pfsDist);
        cf.SetValue("sockets", "maxNodes", (long)_pfsMax);
        cf.SetValue("sockets", "nodeSize", (double)_pfsPx);
    }

    // Editing tab rows (Settings.cs).
    void SockSettingsRows(VBoxContainer e)
    {
        SHead(e, "Prefab sockets (View ▸ Show Sockets)");
        SSpin(e, "Show sockets within", 10, 5000, 10, " m", () => _pfsDist, v => { _pfsDist = (float)v; _pfsRescanT = 99; }, "Socket nodes are drawn on prefabs this close to the camera.");
        SSpin(e, "Most socket nodes", 10, 3000, 10, "", () => _pfsMax, v => _pfsMax = (int)v, "The nearest ones are drawn when there are more.");
        SSpin(e, "Socket node size", 4, 40, 1, " px", () => _pfsPx, v => _pfsPx = (float)v, "Radius on screen; nodes keep this size at any distance.");
        var hb = new HBoxContainer();
        hb.AddChild(new Button { Text = "Open Socket File", FocusMode = Control.FocusModeEnum.None, TooltipText = "Open prefab_sockets.json in your text editor." });
        hb.AddChild(new Button { Text = "Reload", FocusMode = Control.FocusModeEnum.None, TooltipText = "Read the socket file again (also happens by itself when the file changes)." });
        hb.AddChild(new Button { Text = "Rebuild From Game Data", FocusMode = Control.FocusModeEnum.None, TooltipText = "Read every socket from the game again; entries with \"source\": \"user\" are kept." });
        ((Button)hb.GetChild(0)).Pressed += PfsOpenFile;
        ((Button)hb.GetChild(1)).Pressed += PfsReloadMenu;
        ((Button)hb.GetChild(2)).Pressed += PfsRebuildMenu;
        e.AddChild(hb);
        SNote(e, "Click a socket node and drag the rope to a socket on another prefab: the first prefab moves onto it. Socket positions are kept in prefab_sockets.json in the settings folder; you can edit it.");
    }

    void PfsOpenFile()
    {
        if (!System.IO.File.Exists(PfsPath) || _pfsNeedFamilies) { _pfsNeedFamilies = false; string r = PfsRebuild(); Notify("Socket file built from game data: " + r); }
        else if (_pfsDirty) PfsSave();
        var err = OS.ShellOpen(PfsPath);
        if (err != Error.Ok) Notify("Could not open " + PfsPath, LogWarn);
    }
    void PfsReloadMenu()
    {
        string r = PfsLoad();
        Notify(_pfsLoadError == null ? "Socket file reloaded: " + r : "Socket file not loaded: " + _pfsLoadError, _pfsLoadError == null ? LogNotice : LogWarn);
        _pfsRescanT = 99;
    }
    void PfsRebuildMenu() { string r = PfsRebuild(); Notify("Sockets rebuilt from game data: " + r); _pfsRescanT = 99; }

    bool PfsToolFree => !_playMode && !StartMenuVisible && !_sculptMode && !_paintMode && !_scatterMode && !_fillMode && !_brushMode && !_autoTexMode
        && !_wireMode && !_tunnelMode && !_bpMode && !_npcMode && !_vehicleMode && !_ioMode && !_newPathMode && !_customMode && !_cpArmed && _placePath == null && !CoopViewOnly;

    // ---------------- per frame ----------------
    void PfsTick(double dt)
    {
        bool on = _socketsVisible && !StartMenuVisible && !_playMode && _cam != null;
        if (_pfsDirty && Time.GetTicksMsec() / 1000.0 - _pfsDirtyAt > 2.0 && _pfsQueue.Count == 0) PfsSave();
        if (!on)
        {
            if (_pfsWasOn) { PfsCancelDrag(); PfsHide(); }
            _pfsWasOn = false;
            return;
        }
        if (!_pfsWasOn) { _pfsRescanT = 99; if (_pfsNeedFamilies) PfsQueueFamilies(); }
        _pfsWasOn = true;
        if ((_pfsWatchT += dt) > 1.0) { _pfsWatchT = 0; if (!_pfsDirty) PfsWatchFile(); }
        PfsPumpQueue(_pfsNeedFamilies ? 8.0 : 3.0);
        if ((_pfsRescanT += dt) > 0.5)
        {
            _pfsRescanT = 0;
            _pfsInsts.Clear();
            foreach (var ins in instances)
            {
                if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
                var defs = PfsLookup(InstPath(ins), true);
                if (defs != null) _pfsInsts.Add((ins, defs));
            }
        }
        PfsBuildNodes();
        var mouse = _pfsMouseKnown ? _pfsMouse : GetViewport().GetMousePosition();
        _pfsHover = _pfsDrag == null && GetViewport().GuiGetHoveredControl() == null && PfsToolFree ? PfsPick(mouse, null) : null;
        if (_pfsDrag != null)
        {
            if (!InstAlive(_pfsDrag.Ins)) { PfsCancelDrag(); }
            else
            {
                var src = _pfsNodes.FirstOrDefault(n => n.Ins == _pfsDrag.Ins && n.Def == _pfsDrag.Def);
                if (src != null) _pfsDrag = src;
                _pfsSnap = PfsPick(mouse, _pfsDrag);
            }
        }
        PfsDraw(mouse);
    }

    void PfsBuildNodes()
    {
        _pfsNodes.Clear();
        var cp = _cam.GlobalPosition;
        foreach (var (ins, defs) in _pfsInsts)
        {
            if (!InstAlive(ins)) continue;
            var xf = ins.Node.GlobalTransform;
            if (xf.Origin.DistanceTo(cp) > _pfsDist + 300f) continue;   // cells and big monuments reach far from their origin
            var rb = xf.Basis.Orthonormalized();
            foreach (var d in defs)
            {
                var p = xf * d.Pos; float dist = p.DistanceTo(cp);
                if (dist > _pfsDist) continue;
                _pfsNodes.Add(new PfsNode { Ins = ins, Def = d, Pos = p, Frame = (rb * d.Rot).Orthonormalized(), Dist = dist });
            }
        }
        _pfsNodes.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        if (_pfsNodes.Count > _pfsMax)
        {
            // the dragged socket stays even when it falls out of the nearest set
            var keep = _pfsDrag != null ? _pfsNodes.FirstOrDefault(n => n.Ins == _pfsDrag.Ins && n.Def == _pfsDrag.Def) : null;
            _pfsNodes.RemoveRange(_pfsMax, _pfsNodes.Count - _pfsMax);
            if (keep != null && !_pfsNodes.Contains(keep)) _pfsNodes.Add(keep);
        }
        foreach (var n in _pfsNodes)
        {
            n.OnScreen = !_cam.IsPositionBehind(n.Pos);
            n.Screen = n.OnScreen ? _cam.UnprojectPosition(n.Pos) : new Vector2(-1e6f, -1e6f);
        }
    }

    static bool PfsCompatible(PfsDef a, PfsDef b) =>
        string.Equals(a.Type, b.Type, StringComparison.OrdinalIgnoreCase) && a.Same == b.Same && ((a.Male && b.Female) || (a.Female && b.Male));

    // Nearest node under the mouse; while dragging only compatible sockets of prefabs that are not being moved.
    PfsNode PfsPick(Vector2 mouse, PfsNode from)
    {
        PfsNode best = null; float bestD = float.MaxValue;
        float r = _pfsPx * (from != null ? 2.2f : 1.4f) + 4f;
        foreach (var n in _pfsNodes)
        {
            if (!n.OnScreen) continue;
            if (from != null && (_pfsMoving.Contains(n.Ins) || !PfsCompatible(from.Def, n.Def))) continue;
            float d = n.Screen.DistanceTo(mouse);
            if (d <= r && (d < bestD - 0.5f || (Mathf.Abs(d - bestD) <= 0.5f && n.Dist < best.Dist))) { best = n; bestD = d; }
        }
        return best;
    }

    static Color PfsColor(string type)
    {
        switch ((type ?? "").ToLowerInvariant())
        {
            case "rail": return new Color(1f, 0.58f, 0.12f);
            case "sewer": return new Color(0.55f, 0.9f, 0.3f);
            case "lab-horizontal": return new Color(0.2f, 0.85f, 1f);
            case "lab-vertical": return new Color(0.45f, 0.5f, 1f);
            case "lab-pillar": return new Color(0.8f, 0.45f, 1f);
            case "train-tunnel": return new Color(1f, 0.9f, 0.2f);
            case "tunnel-link": case "tunnel-link-elevator": case "tunnel-link-transition": return new Color(1f, 0.4f, 0.65f);
        }
        uint h = 2166136261; foreach (char c in type ?? "") h = (h ^ c) * 16777619;
        return Color.FromHsv((h % 360) / 360f, 0.65f, 1f);
    }

    void PfsEnsureVisuals()
    {
        if (_pfsRoot != null && IsInstanceValid(_pfsRoot)) return;
        _pfsRoot = new Node3D { Name = "PrefabSocketNodes" };
        AddChild(_pfsRoot);
        StandardMaterial3D Mat(int prio) => new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true, NoDepthTest = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha, RenderPriority = prio, CullMode = BaseMaterial3D.CullModeEnum.Back,
        };
        MultiMeshInstance3D Mm(string name, Godot.Mesh mesh, int prio)
        {
            mesh.SurfaceSetMaterial(0, Mat(prio));
            var mmi = new MultiMeshInstance3D { Name = name, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 16384f,
                Multimesh = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = mesh } };
            _pfsRoot.AddChild(mmi);
            return mmi;
        }
        Godot.Mesh Bake(PrimitiveMesh pm) { var am = new ArrayMesh(); am.AddSurfaceFromArrays(Godot.Mesh.PrimitiveType.Triangles, pm.GetMeshArrays()); return am; }
        _pfsRing = Mm("Outline", Bake(new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 20, Rings = 10 }), 8);
        _pfsBall = Mm("Nodes", Bake(new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 20, Rings = 10 }), 10);
        _pfsCone = Mm("Facing", Bake(new CylinderMesh { TopRadius = 0f, BottomRadius = 0.55f, Height = 1.4f, RadialSegments = 12, Rings = 1 }), 9);
        _pfsRope = new Line2D { Name = "SocketRope", Width = 5f, JointMode = Line2D.LineJointMode.Round, BeginCapMode = Line2D.LineCapMode.Round, EndCapMode = Line2D.LineCapMode.Round, Antialiased = true, Visible = false };
        _uiLayer?.AddChild(_pfsRope);
        _pfsTip = new Label { Name = "SocketTip", Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _pfsTip.AddThemeFontSizeOverride("font_size", 13);
        _pfsTip.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.9f));
        _pfsTip.AddThemeConstantOverride("outline_size", 5);
        _uiLayer?.AddChild(_pfsTip);
    }

    void PfsHide()
    {
        if (_pfsRoot != null && IsInstanceValid(_pfsRoot)) _pfsRoot.Visible = false;
        if (_pfsRope != null && IsInstanceValid(_pfsRope)) _pfsRope.Visible = false;
        if (_pfsTip != null && IsInstanceValid(_pfsTip)) _pfsTip.Visible = false;
        _pfsHover = null;
    }

    void PfsDraw(Vector2 mouse)
    {
        PfsEnsureVisuals();
        _pfsRoot.Visible = true;
        float vh = Mathf.Max(1f, GetViewport().GetVisibleRect().Size.Y);
        float k = 2f * Mathf.Tan(Mathf.DegToRad(_cam.Fov * 0.5f)) / vh;
        int n = _pfsNodes.Count;
        var mb = _pfsBall.Multimesh; var mr = _pfsRing.Multimesh; var mc = _pfsCone.Multimesh;
        if (mb.InstanceCount < n || mb.InstanceCount > n * 2 + 64)
        {
            int cap = Math.Max(64, n + n / 2);
            mb.InstanceCount = cap; mr.InstanceCount = cap; mc.InstanceCount = cap;
        }
        mb.VisibleInstanceCount = n; mr.VisibleInstanceCount = n; mc.VisibleInstanceCount = n;
        var camB = _cam.GlobalTransform.Basis; var camP = _cam.GlobalPosition; var camF = -camB.Z.Normalized();
        for (int i = 0; i < n; i++)
        {
            var nd = _pfsNodes[i];
            float px = _pfsPx, alpha = 1f;
            var col = PfsColor(nd.Def.Type);
            if (_pfsDrag != null)
            {
                bool self = nd.Ins == _pfsDrag.Ins && nd.Def == _pfsDrag.Def;
                bool ok = !self && !_pfsMoving.Contains(nd.Ins) && PfsCompatible(_pfsDrag.Def, nd.Def);
                if (self) { px *= 1.3f; col = col.Lerp(Colors.White, 0.5f); }
                else if (nd == _pfsSnap) { px *= 1.8f; col = col.Lerp(Colors.White, 0.35f); }
                else if (ok) px *= 1.25f;
                else alpha = 0.22f;
            }
            else if (nd == _pfsHover) { px *= 1.4f; col = col.Lerp(Colors.White, 0.3f); }
            float r = Mathf.Max(0.05f, Mathf.Max(0.1f, (nd.Pos - camP).Dot(camF)) * k * px);   // view depth, not distance: wide-angle edges would blow the balls up
            mb.SetInstanceTransform(i, new GTransform(camB.Scaled(Vector3.One * r), nd.Pos));
            mb.SetInstanceColor(i, new Color(col, alpha));
            mr.SetInstanceTransform(i, new GTransform(camB.Scaled(Vector3.One * (r * 1.28f)), nd.Pos));
            mr.SetInstanceColor(i, new Color(0.05f, 0.05f, 0.07f, 0.85f * alpha));
            // cone along the socket's facing, just outside the ball (cylinder axis is +Y: turn it onto −Z)
            var cb = nd.Frame * new Basis(Vector3.Right, -Mathf.Pi * 0.5f);
            mc.SetInstanceTransform(i, new GTransform(cb.Scaled(Vector3.One * r), nd.Pos + nd.Frame * new Vector3(0, 0, -r * 1.75f)));
            mc.SetInstanceColor(i, new Color(col.Lerp(Colors.White, 0.15f), alpha));
        }
        // rope
        if (_pfsDrag != null && _pfsDrag.OnScreen)
        {
            var a = _pfsDrag.Screen; var b = _pfsSnap != null ? _pfsSnap.Screen : mouse;
            float len = a.DistanceTo(b), sag = Mathf.Clamp(len * 0.22f, 8f, 140f);
            var c = (a + b) * 0.5f + new Vector2(0, sag);
            var pts = new Vector2[25];
            for (int i = 0; i < pts.Length; i++) { float t = i / (pts.Length - 1f); pts[i] = (1 - t) * (1 - t) * a + 2 * (1 - t) * t * c + t * t * b; }
            _pfsRope.Points = pts;
            var rc = PfsColor(_pfsDrag.Def.Type);
            _pfsRope.DefaultColor = _pfsSnap != null ? rc.Lerp(Colors.White, 0.35f) : new Color(rc, 0.85f);
            _pfsRope.Width = _pfsSnap != null ? 6f : 4.5f;
            _pfsRope.Visible = true;
        }
        else _pfsRope.Visible = false;
        // tip
        var tipNode = _pfsDrag != null ? _pfsSnap : _pfsHover;
        if (tipNode != null || _pfsDrag != null)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(InstPath((tipNode ?? _pfsDrag).Ins) ?? "");
            _pfsTip.Text = _pfsDrag == null ? $"{tipNode.Def.Type} · {tipNode.Def.Name} · {name}\nDrag to another {tipNode.Def.Type} socket to join"
                : _pfsSnap != null ? $"Release to join onto {name} ({_pfsSnap.Def.Name})" : $"Drag to a lit {_pfsDrag.Def.Type} socket · Esc cancels";
            _pfsTip.Position = mouse + new Vector2(18, 14);
            _pfsTip.Visible = true;
        }
        else _pfsTip.Visible = false;
    }

    // ---------------- input (before the GUI and the editor's own click handling) ----------------
    bool PfsInput(InputEvent e)
    {
        if (e is InputEventMouse me) { _pfsMouse = me.Position; _pfsMouseKnown = true; }
        if (_pfsDrag != null)
        {
            if (e is InputEventKey k && k.Pressed && k.Keycode == Key.Escape) { PfsCancelDrag(); Notify("Socket join cancelled", LogNotice, null, true); return true; }
            if (e is InputEventMouseButton rb && rb.ButtonIndex == MouseButton.Right && rb.Pressed) { PfsCancelDrag(); return true; }
            if (e is InputEventMouseButton lb && lb.ButtonIndex == MouseButton.Left && !lb.Pressed)
            {
                var target = PfsPick(lb.Position, _pfsDrag);
                var src = _pfsDrag;
                PfsCancelDrag();
                if (target != null) { string r = PfsJoin(src.Ins, src.Def, target.Ins, target.Def); Notify(r, r.StartsWith("Joined") ? LogNotice : LogWarn, null, true); }
                return true;
            }
            return e is InputEventMouseButton;   // wheel / other buttons are not used while the rope is out
        }
        if (!_socketsVisible || _cam == null || _captured || !PfsToolFree) return false;
        if (e is InputEventMouseButton b && b.ButtonIndex == MouseButton.Left && b.Pressed && !b.AltPressed && !b.CtrlPressed && !b.ShiftPressed)
        {
            if (GetViewport().GuiGetHoveredControl() != null) return false;
            var n = PfsPick(b.Position, null);
            if (n == null) return false;
            if (SelBlocked(n.Ins)) { Notify("That prefab is locked (Edit ▸ Hide / Lock ▸ Unlock All)", LogWarn, null, true); return true; }
            _pfsMoving = PfsMovingSet(n.Ins);
            _pfsDrag = n; _pfsSnap = null;
            return true;
        }
        return false;
    }

    void PfsCancelDrag() { _pfsDrag = null; _pfsSnap = null; _pfsMoving = null; if (_pfsRope != null && IsInstanceValid(_pfsRope)) _pfsRope.Visible = false; }

    // What moves with the clicked prefab: the whole selection when it is part of it, else its group, else itself.
    HashSet<Inst> PfsMovingSet(Inst ins)
    {
        var set = new HashSet<Inst> { ins };
        var sel = ActiveSelection();
        if (sel.Contains(ins)) foreach (var i in sel) set.Add(i);
        else if (ins.GroupId != 0) foreach (var i in instances) if (i.GroupId == ins.GroupId && InstAlive(i) && i.Node.IsInsideTree() && !SelBlocked(i)) set.Add(i);
        return set;
    }

    // World pose a moved socket must take to join `target` (position, forward, up).
    static (Vector3 pos, Basis frame) PfsJoinPose(PfsDef moving, Basis movingNow, Vector3 tPos, Basis tFrame)
    {
        var fT = -tFrame.Z; var uT = tFrame.Y;
        var fD = moving.Same ? fT : -fT;
        var uD = uT;
        if (moving.Spin > 0.01f)
        {
            var cur = movingNow.Y; float best = float.MinValue;
            int steps = Mathf.Max(1, Mathf.RoundToInt(360f / moving.Spin));
            for (int s = 0; s < steps; s++)
            {
                var u = uT.Rotated(fD.Normalized(), Mathf.DegToRad(s * moving.Spin));
                float d = u.Dot(cur);
                if (d > best + 1e-5f) { best = d; uD = u; }
            }
        }
        return (tPos, Basis.LookingAt(fD, uD));
    }

    // Move `ins` (and what moves with it) so socket `sd` joins socket `td` of `tIns`. One undo step.
    string PfsJoin(Inst ins, PfsDef sd, Inst tIns, PfsDef td, HashSet<Inst> moving = null)
    {
        if (!InstAlive(ins) || !InstAlive(tIns)) return "Socket join: prefab gone";
        if (!PfsCompatible(sd, td)) return $"Socket join: {sd.Type} does not fit {td.Type}";
        moving ??= PfsMovingSet(ins);
        if (moving.Contains(tIns)) return "Socket join: the target moves with the prefab — pick a socket on another prefab";
        var tx = tIns.Node.GlobalTransform;
        var tPos = tx * td.Pos; var tFrame = (tx.Basis.Orthonormalized() * td.Rot).Orthonormalized();
        var xf = ins.Node.GlobalTransform;
        var R = xf.Basis.Orthonormalized(); var scale = xf.Basis.Scale;
        var (pos, D) = PfsJoinPose(sd, (R * sd.Rot).Orthonormalized(), tPos, tFrame);
        var Rn = (D * sd.Rot.Inverse()).Orthonormalized();
        var Bn = Rn.ScaledLocal(scale);
        var nx = new GTransform(Bn, pos - Bn * sd.Pos);
        var delta = nx * xf.AffineInverse();
        var edits = new List<(Inst, GTransform)>();
        foreach (var i in moving) if (InstAlive(i)) edits.Add((i, i == ins ? nx : delta * i.Node.GlobalTransform));
        int n = ApplyTransformsUndoable(edits, "socket join");
        foreach (var (i, _) in edits) { i.Modified = true; RebuildWaterFor(i); }
        string a = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? ""), b = System.IO.Path.GetFileNameWithoutExtension(InstPath(tIns) ?? "");
        PfsLastJoin = $"{a}:{sd.Name} -> {b}:{td.Name} moved={n}";
        GD.Print($"[sockets] join {PfsLastJoin} by {xf.Origin.DistanceTo(nx.Origin):F2} m");
        return n == 0 ? $"{a} is already joined to {b}" : $"Joined {a} to {b} ({sd.Type}{(n > 1 ? $", {n} prefabs moved" : "")})";
    }
}
