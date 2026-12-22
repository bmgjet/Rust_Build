using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Building planner, part 4: free placement off the ground ("Ignore placement rules" ticked). The terrain-socket target
// is the aim ray against a lifted surface — terrain + height (relative) or a flat plane at an absolute Y — instead of
// the terrain itself (map editors float the guide at maxplaceDistance × slider along the ray when nothing is hit; a height
// is easier to build with). Height: panel field, PgUp/PgDn (Shift = one 3 m storey), Shift+wheel (0.5 m). A guide line
// drops from the ghost's base to the ground. Sockets attach to floating blocks as usual; without the option nothing
// changes (terrain checks still reject floating foundations).
public partial class Main
{
    float _bpLift, _bpAbsY; bool _bpAbs, _bpSpinSync, _bpAimSet;
    Vector2 _bpAim;
    SpinBox _bpLiftSpin; Label _bpLiftLbl; CheckBox _bpAbsChk, _bpFreeChk; Button _bpLastLvl; BpMouseTap _bpTap;
    MeshInstance3D _bpGuide, _bpGuideFoot;

    bool BpFloating => _bpFree && (_bpAbs || Mathf.Abs(_bpLift) > 0.001f);

    // Ray (Godot space) against the free-placement surface. Relative: march + bisect on y - (terrain + lift), from either side.
    bool BpRayAir(Vector3 o, Vector3 d, out Vector3 hit)
    {
        hit = default;
        if (_bpAbs)
        {
            if (Mathf.Abs(d.Y) < 1e-6f) return false;
            float t = (_bpAbsY - o.Y) / d.Y;
            if (t <= 0f || t > 6000f) return false;
            hit = o + d * t; return true;
        }
        float F(float tt) { var p = o + d * tt; return p.Y - (SampleTerrain(p.X, p.Z) + _bpLift); }
        float t0 = 0f, f0 = F(0f);
        for (float t1 = 0.5f; t1 < 6000f; t1 += Mathf.Max(0.5f, t1 * 0.01f))
        {
            var p1 = o + d * t1;
            if (Mathf.Abs(p1.X) > _terrHalf + 300f || Mathf.Abs(p1.Z) > _terrHalf + 300f) return false;
            float f1 = F(t1);
            if ((f0 > 0f) != (f1 > 0f))
            {
                float a = t0, b = t1;
                for (int i = 0; i < 20; i++) { float m = (a + b) * 0.5f; if ((F(m) > 0f) == (f0 > 0f)) a = m; else b = m; }
                hit = o + d * b; hit.Y = SampleTerrain(hit.X, hit.Z) + _bpLift;
                return true;
            }
            t0 = t1; f0 = f1;
        }
        return false;
    }

    string BpAirText(BpTarget t)
    {
        var g = BpMirror(t.Pos);
        return $"air {g.Y - SampleTerrain(g.X, g.Z):+0.0;-0.0} m above ground{(_bpAbs ? $" (Y {_bpAbsY:F1})" : "")}";
    }

    // Unity-space base of a placement: the block's terrain socket (foundations), else its pivot.
    static Vector3 BpBase(BpDef def, Vector3 p, Quaternion q)
    {
        var m = def.Socks.FirstOrDefault(s => s.Male && s.Cls == "Socket_Terrain");
        return m != null ? p + q * m.Pos : p;
    }

    void BpGuide(BpDef def, bool show)
    {
        bool on = show && _bpFree && _bpGhost != null;
        Vector3 g = default; float ground = 0f;
        if (on) { g = BpMirror(BpBase(def, _bpLast.Pos, _bpLast.Rot)); ground = SampleTerrain(g.X, g.Z); on = g.Y - ground > 0.1f; }
        if (_bpGuide == null)
        {
            if (!on) return;
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(1f, 0.85f, 0.2f, 0.85f), NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
            _bpGuide = new MeshInstance3D { Name = "BuildHeightGuide", Mesh = new BoxMesh { Size = new Vector3(0.07f, 1f, 0.07f) }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _bpGuideFoot = new MeshInstance3D { Name = "BuildHeightFoot", Mesh = new CylinderMesh { TopRadius = 0.6f, BottomRadius = 0.6f, Height = 0.03f, RadialSegments = 24 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(_bpGuide); AddChild(_bpGuideFoot);
        }
        _bpGuide.Visible = _bpGuideFoot.Visible = on;
        if (!on) return;
        float h = g.Y - ground;
        _bpGuide.GlobalTransform = new GTransform(Basis.Identity.Scaled(new Vector3(1f, h, 1f)), new Vector3(g.X, ground + h * 0.5f, g.Z));
        _bpGuideFoot.GlobalTransform = new GTransform(Basis.Identity, new Vector3(g.X, ground + 0.02f, g.Z));
    }

    void BpHideGuide() { if (_bpGuide != null) _bpGuide.Visible = _bpGuideFoot.Visible = false; }

    // Panel rows under the "Ignore placement rules" box (BuildBpPanel).
    void BpFloatUi(VBoxContainer box, CheckBox free)
    {
        _bpFreeChk = free;
        free.Toggled += _ => BpFloatSync();
        var row = new HBoxContainer();
        _bpLiftLbl = new Label { CustomMinimumSize = new Vector2(150, 0) };
        _bpLiftSpin = new SpinBox { Step = 0.1, MinValue = -100, MaxValue = 1000, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AllowGreater = true, AllowLesser = true,
            TooltipText = "Free placement height (only with \"Ignore placement rules\"). PgUp/PgDn ±1 m, Shift+PgUp/PgDn ±3 m, Shift+wheel ±0.5 m" };
        _bpLiftSpin.ValueChanged += v => { if (_bpSpinSync) return; if (_bpAbs) _bpAbsY = (float)v; else _bpLift = (float)v; };
        row.AddChild(_bpLiftLbl); row.AddChild(_bpLiftSpin);
        box.AddChild(row);
        var row2 = new HBoxContainer();
        _bpAbsChk = new CheckBox { Text = "Absolute Y (flat)", TooltipText = "Off: height above the ground under the cursor. On: a flat plane at this world Y" };
        _bpAbsChk.Toggled += BpSetAbs;
        _bpLastLvl = new Button { Text = "Last block's level", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Free placement on the flat plane through the base of the last placed block" };
        _bpLastLvl.Pressed += BpLevelFromLast;
        row2.AddChild(_bpAbsChk); row2.AddChild(_bpLastLvl);
        box.AddChild(row2);
        if (_bpTap == null) { _bpTap = new BpMouseTap { Name = "BuildMouseTap", Aim = p => { _bpAim = p; _bpAimSet = true; }, Wheel = BpWheel }; AddChild(_bpTap); }
        BpFloatSync();
    }

    void BpFloatSync()
    {
        if (_bpLiftSpin == null) return;
        _bpSpinSync = true;
        _bpLiftLbl.Text = _bpAbs ? "Height: world Y" : "Height above ground";
        _bpLiftSpin.Value = _bpAbs ? _bpAbsY : _bpLift;
        _bpLiftSpin.Editable = _bpFree;
        _bpAbsChk.ButtonPressed = _bpAbs;
        _bpAbsChk.Disabled = !_bpFree;
        _bpLiftLbl.Modulate = _bpFree ? Colors.White : new Color(1f, 1f, 1f, 0.45f);
        _bpSpinSync = false;
    }

    float BpAimGround()
    {
        var g = _bpTarget != null && _bpTarget.Valid ? BpMirror(_bpTarget.Ent != null ? _bpTarget.WorldPos() : _bpTarget.Pos) : _cam?.GlobalPosition ?? Vector3.Zero;
        return SampleTerrain(g.X, g.Z);
    }

    void BpSetAbs(bool on)
    {
        if (_bpSpinSync || on == _bpAbs) return;
        float gr = BpAimGround();
        if (on) _bpAbsY = Mathf.Snapped(gr + _bpLift, 0.01f); else _bpLift = Mathf.Snapped(_bpAbsY - gr, 0.01f);
        _bpAbs = on;
        BpFloatSync();
    }

    void BpLevelFromLast()
    {
        var last = BpBlocks().LastOrDefault();
        var od = last != null ? BpDefFor(InstPath(last)) : null;
        if (od == null) { if (_status != null) _status.Text = "No building block placed yet"; return; }
        var (p, q) = BpU(last.Node.GlobalTransform);
        _bpAbsY = Mathf.Snapped(BpBase(od, p, q).Y, 0.001f); _bpAbs = true;
        if (!_bpFree && _bpFreeChk != null) _bpFreeChk.ButtonPressed = true; else _bpFree = true;
        BpFloatSync();
        GD.Print($"[build] free placement level Y {_bpAbsY:F2} (from {od.Name})");
    }

    bool BpNudgeHeight(float d)
    {
        if (_bpMode && !_bpFree) return BpNudgeRaise(d);   // rules on: first foundation's height above the ground (BuildingRaise.cs)
        if (!_bpMode || !_bpFree) return false;
        if (_bpAbs) _bpAbsY = Mathf.Snapped(_bpAbsY + d, 0.01f); else _bpLift = Mathf.Snapped(_bpLift + d, 0.01f);
        BpFloatSync();
        if (_status != null) _status.Text = _bpAbs ? $"build level Y {_bpAbsY:F2} m" : $"build height {_bpLift:+0.00;-0.00} m above ground";
        return true;
    }

    bool BpWheel(InputEventMouseButton b) => b.ShiftPressed && !b.CtrlPressed && !b.AltPressed && !_captured && BpNudgeHeight(b.ButtonIndex == MouseButton.WheelUp ? 0.5f : -0.5f);

    // ---------------------------------------------------------------- verifier part (called from DebugBuildPlanner)
    // Floating foundation through the real ray acquisition at `lift`, the same rejected without the option, a foundation
    // and a wall socketed onto it, then a flat absolute-Y plane. Returns the built blocks (left for the caller to save/undo).
    List<Inst> BpDebugFloat(float gx, float gz, float lift, System.Text.StringBuilder sb, System.Action<string> fail)
    {
        var made = new List<Inst>();
        bool free0 = _bpFree, abs0 = _bpAbs; float lift0 = _bpLift, absY0 = _bpAbsY;
        try
        {
            var fdef = BpDefNamed("foundation.prefab"); var wdef = BpDefNamed("wall.prefab");
            if (fdef == null || wdef == null) { fail("float: no foundation/wall def"); return made; }
            _bpFree = true; _bpAbs = false; _bpLift = lift;
            var dir = new Vector3(0.2f, -1f, 0.3f).Normalized();
            float gy = SampleTerrain(gx, gz);
            var gO = new Vector3(gx, gy + lift + 25f, gz);
            var t = BpAcquire(fdef, gO, dir, Vector3.Zero);
            if (!t.Air || t.Sock != null) { fail($"float: acquire air={t.Air} sock={t.Sock?.Name}"); return made; }
            var hp = BpMirror(t.Pos); float above = hp.Y - SampleTerrain(hp.X, hp.Z);
            if (Mathf.Abs(above - lift) > 0.05f) fail($"float: target {above:F2} m above ground, want {lift}");
            if (BpUpdatePlacement(fdef, t, false, out _, out _, out var nerr)) fail("float: normal rules accepted a floating foundation");
            else sb.Append($" floatRules:blocked({nerr})");
            if (!BpUpdatePlacement(fdef, t, true, out var pl, out _, out var ferr)) { fail("float: free placement " + ferr); return made; }
            var fa = BpCreate(fdef, pl.Pos, pl.Rot, 2);
            if (fa == null) { fail("float: build"); return made; }
            made.Add(fa);
            var ba = BpMirror(BpBase(fdef, pl.Pos, pl.Rot));
            float baseAbove = ba.Y - SampleTerrain(ba.X, ba.Z);
            sb.Append($" floatF:{baseAbove:F2}m");
            if (Mathf.Abs(baseAbove - lift) > 0.05f) fail($"float: base {baseAbove:F2} m above ground, want {lift}");
            // a foundation socketed onto the floating one (free), and a wall by the normal rules
            var st = BpAimSocket(fa, 1, 0, dir, "foundation-mid");
            if (st.Sock == null) fail("float: no foundation-mid socket");
            else if (BpUpdatePlacement(fdef, st, true, out var pl2, out _, out var e2))
            {
                if (!fdef.Socks.Any(m => m.Male && BpCanConnect(m, pl2.Pos, pl2.Rot, st.Sock, st.EntPos, st.EntRot))) fail("float: F2 not aligned");
                if (Mathf.Abs(pl2.Pos.Y - pl.Pos.Y) > 0.01f) fail($"float: F2 y {pl2.Pos.Y:F2} != {pl.Pos.Y:F2}");
                var fb = BpCreate(fdef, pl2.Pos, pl2.Rot, 2); if (fb != null) { made.Add(fb); sb.Append(" floatF2:ok"); }
            }
            else fail("float: F2 " + e2);
            var ws = BpAimSocket(fa, 5, 0, dir); string ew = "no wall socket";
            if (ws.Sock != null && BpUpdatePlacement(wdef, ws, false, out var pw, out _, out ew)) { var w = BpCreate(wdef, pw.Pos, pw.Rot, 3); if (w != null) { made.Add(w); sb.Append(" floatWall:ok"); } }
            else fail("float: wall on floating foundation " + ew);
            // re-acquiring at the floating block hits its sockets, not the ground under it
            var t2 = BpAcquire(wdef, BpMirror(ws.Pos) - dir * 6f, dir, Vector3.Zero);
            sb.Append($" floatRay:{(t2.Sock != null ? t2.Sock.Name.Split('/').Last() : t2.Air ? "air" : "none")}");
            // flat plane at an absolute Y (level of FA + 3 m), 20 m away
            _bpAbs = true; _bpAbsY = ba.Y + 3f;
            var gO3 = new Vector3(gx + 20f, _bpAbsY + 20f, gz);
            var t3 = BpAcquire(fdef, gO3, dir, Vector3.Zero);
            if (!t3.Air || Mathf.Abs(BpMirror(t3.Pos).Y - _bpAbsY) > 0.01f) fail($"float: abs plane air={t3.Air} y={BpMirror(t3.Pos).Y:F2}");
            else if (BpUpdatePlacement(fdef, t3, true, out var p3, out _, out _))
            {
                var fc = BpCreate(fdef, p3.Pos, p3.Rot, 1);
                if (fc != null) { made.Add(fc); sb.Append($" floatAbs:{BpMirror(BpBase(fdef, p3.Pos, p3.Rot)).Y - ba.Y:F2}m"); }
            }
            // no air hit (plane above a camera looking down): nothing, not the terrain
            _bpAbsY = gO3.Y + 50f;
            var t4 = BpAcquire(fdef, gO3, dir, Vector3.Zero);
            if (t4.Valid && t4.Sock == null) fail("float: plane above camera still gave a target");
        }
        finally { _bpFree = free0; _bpAbs = abs0; _bpLift = lift0; _bpAbsY = absY0; }
        return made;
    }

}
