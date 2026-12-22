using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Play mode: computer stations (monument CCTV desks, placed computer stations) can be mounted with E and show what their
// CCTV cameras see. Cameras: a static station (isStatic) bookmarks every static CCTV camera within autoGatherRadius
// (ComputerStation.GatherStaticCameras, 100 m on the monument desks); otherwise, or when none is in range, every camera on
// the map. The nearest one is shown first; ← / → (A / D, mouse buttons) switch, E or Esc leave. The view is the camera's
// viewEyes transform (CCTV_RC); a placed camera's RC identifier comes from the map's IO data.
public partial class Main
{
    sealed class PcCam { public Node3D Host; public Transform3D Eye; public string Id = ""; public float Dist; public bool Static; }
    SimTagged _pcStation; List<PcCam> _pcCams = new(); int _pcIx; Vector3 _pcFeet; float _pcYaw, _pcPitch; bool _pcHudWas, _pcThirdWas;
    CanvasLayer _pcLayer; Label _pcTitle, _pcHint, _pcHover; double _pcHoverT; Node3D _pcHidden;
    bool PcMounted => _pcStation != null;

    // PlayInput hook (runs first).
    bool PlayComputerInput(InputEvent e)
    {
        if (!_playMode || _player == null) { if (PcMounted) PcUnmount(); return false; }
        if (PcMounted)
        {
            if (e is InputEventMouseButton mb)
            {
                if (mb.Pressed && mb.ButtonIndex == MouseButton.Left) PcSwitch(1);
                else if (mb.Pressed && mb.ButtonIndex == MouseButton.Right) PcSwitch(-1);
                return true;
            }
            if (e is InputEventKey k)
            {
                if (k.Pressed && !k.Echo)
                {
                    if (k.Keycode is Key.Right or Key.D or Key.Up) PcSwitch(1);
                    else if (k.Keycode is Key.Left or Key.A or Key.Down) PcSwitch(-1);
                    else if (k.Keycode == Key.Escape || KB("play.interact", k) || KB("play.exit", k)) PcUnmount();
                }
                return true;
            }
            return e is InputEventMouseMotion;
        }
        if (e is InputEventKey k2 && k2.Pressed && !k2.Echo && KB("play.interact", k2))
        {
            var st = PcTarget();
            if (st != null) { PcMount(st); return true; }
        }
        return false;
    }

    // The station in front of the eye (its entity bounds, 3 m reach).
    SimTagged PcTarget()
    {
        if (_cam == null) return null;
        var o = _cam.GlobalPosition; var d = -_cam.GlobalTransform.Basis.Z;
        SimTagged best = null; float bt = 3f;
        foreach (var s in SimTaggedLive(SimKStation))
        {
            var inv = s.Host.GlobalTransform.AffineInverse();
            var box = new Aabb(new Vector3(-0.85f, 0f, -0.95f), new Vector3(1.7f, 1.75f, 1.6f));   // ComputerStation bounds (+ a margin)
            if (RayAabb(inv * o, (inv.Basis * d).Normalized(), box, out float t) && t < bt) { bt = t; best = s; }
        }
        return best;
    }

    List<PcCam> PcCamerasFor(SimTagged st)
    {
        var f = SimFields(st.Mb);
        bool isStatic = IOB(f, "isStatic"); float radius = IOF(f, "autoGatherRadius", 0f);
        var spos = st.Host.GlobalPosition;
        var all = new List<PcCam>();
        foreach (var c in SimTaggedLive(SimKCctv))
        {
            var cf = SimFields(c.Mb);
            var cam = new PcCam { Host = c.Host, Dist = c.Host.GlobalPosition.DistanceTo(spos), Id = cf?["rcIdentifier"] as string ?? "" };
            cam.Eye = PPtrOf<AssetStudio.Transform>(cf?["viewEyes"], c.Mb.assetsFile) is { } pp && pp.TryGet(out var tr) ? PcRel(c.Go, tr) : new Transform3D(Basis.Identity, new Vector3(0, 0.1f, -0.2f));
            var rec = _io.FirstOrDefault(r => r?.Inst?.Node == c.Host && !string.IsNullOrEmpty(r.rcIdentifier));   // placed camera: map IO data
            if (rec != null) cam.Id = rec.rcIdentifier;
            cam.Id = string.IsNullOrEmpty(cam.Id) ? "CCTV" : cam.Id.Replace("#ID", "");   // appendEntityIDToIdentifier: the server appends the entity id
            cam.Static = IOB(cf, "isStatic");
            all.Add(cam);
        }
        var gathered = isStatic && radius > 0f ? all.Where(c => c.Static && c.Dist <= radius).ToList() : new List<PcCam>();
        return (gathered.Count > 0 ? gathered : all).OrderBy(c => c.Dist).ToList();
    }

    // viewEyes relative to the camera's own GameObject (Godot space).
    static Transform3D PcRel(GameObject camGo, AssetStudio.Transform eye)
    {
        var x = Transform3D.Identity;
        camGo.EnsureLinks();
        var stop = camGo.m_Transform?.m_PathID ?? 0;
        for (var t = eye; t != null && t.m_PathID != stop;)
        {
            x = LocalTransform(t) * x;
            if (t.m_Father == null || !t.m_Father.TryGet(out AssetStudio.Transform f)) break;
            t = f;
        }
        return x;
    }

    void PcMount(SimTagged st)
    {
        var cams = PcCamerasFor(st);
        if (cams.Count == 0) { PiToast("This computer station has no CCTV camera to view"); return; }
        _pcStation = st; _pcCams = cams; _pcIx = 0;
        _pcFeet = _player.GlobalPosition; _pcYaw = _pYaw; _pcPitch = _pPitch;
        _pcThirdWas = _playThird; _playThird = false;
        _pcHudWas = _playHud != null && _playHud.Visible;
        if (_playHud != null) _playHud.Visible = false;
        PcEnsureHud();
        _pcLayer.Visible = true;
        PcShow();
        GD.Print($"[play] computer station mounted: {cams.Count} camera(s): {string.Join(", ", cams.Select(c => c.Id))}");
    }

    void PcUnmount()
    {
        if (!PcMounted) return;
        _pcStation = null;
        PcRestoreHidden();
        if (_pcLayer != null) _pcLayer.Visible = false;
        if (_playMode && _player != null && GodotObject.IsInstanceValid(_player))
        {
            _player.GlobalPosition = _pcFeet; _player.Velocity = Vector3.Zero; _pYaw = _pcYaw; _pPitch = _pcPitch; _playThird = _pcThirdWas;
            if (_playHud != null) _playHud.Visible = _pcHudWas;
            if (_cam != null) { _cam.Fov = _pcFovWas > 1f ? _pcFovWas : _cam.Fov; }
        }
        _pcFovWas = 0f;
        GD.Print("[play] computer station left");
    }
    float _pcFovWas;

    void PcSwitch(int d)
    {
        if (!PcMounted || _pcCams.Count == 0) return;
        _pcIx = ((_pcIx + d) % _pcCams.Count + _pcCams.Count) % _pcCams.Count;
        PcShow();
    }

    void PcShow()
    {
        PcRestoreHidden();
        var c = _pcCams[_pcIx];
        if (GodotObject.IsInstanceValid(c.Host)) { _pcHidden = c.Host; c.Host.Visible = false; }   // the camera's own model would block the lens
        if (_pcTitle != null) _pcTitle.Text = $"{c.Id}    {_pcIx + 1} / {_pcCams.Count}";
    }

    void PcRestoreHidden() { if (_pcHidden != null && GodotObject.IsInstanceValid(_pcHidden)) _pcHidden.Visible = true; _pcHidden = null; }

    void PcEnsureHud()
    {
        if (_pcLayer != null && GodotObject.IsInstanceValid(_pcLayer)) return;
        _pcLayer = new CanvasLayer { Name = "ComputerStationHud", Layer = 9, Visible = false };
        AddChild(_pcLayer);
        var tint = new ColorRect { Color = new Color(0.55f, 0.75f, 0.6f, 0.07f), MouseFilter = Control.MouseFilterEnum.Ignore };
        tint.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _pcLayer.AddChild(tint);
        Label L(int size)
        {
            var l = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
            l.AddThemeFontSizeOverride("font_size", size);
            l.AddThemeConstantOverride("outline_size", 5);
            l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            l.AddThemeColorOverride("font_color", new Color(0.85f, 1f, 0.85f));
            _pcLayer.AddChild(l);
            return l;
        }
        _pcTitle = L(22); _pcTitle.Position = new Vector2(28, 22);
        _pcHint = L(15); _pcHint.Text = "← / →  switch camera      E / Esc  leave the computer station";
        _pcHint.SetAnchorsPreset(Control.LayoutPreset.CenterBottom); _pcHint.GrowHorizontal = Control.GrowDirection.Both; _pcHint.GrowVertical = Control.GrowDirection.Begin;
        _pcHint.HorizontalAlignment = HorizontalAlignment.Center; _pcHint.OffsetTop = -54; _pcHint.OffsetBottom = -30; _pcHint.OffsetLeft = -400; _pcHint.OffsetRight = 400;
    }

    // PlayProcess hook (end, after the player camera is placed).
    void PlayComputerTick(float dt)
    {
        if (!PcMounted)
        {
            if ((_pcHoverT -= dt) > 0) return;
            _pcHoverT = 0.15;
            var st = PcTarget();
            if (_playHud != null && (_pcHover == null || !GodotObject.IsInstanceValid(_pcHover)))
            {
                _pcHover = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center };
                _pcHover.AddThemeFontSizeOverride("font_size", 16);
                _pcHover.AddThemeConstantOverride("outline_size", 5);
                _pcHover.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
                _pcHover.SetAnchorsPreset(Control.LayoutPreset.Center); _pcHover.GrowHorizontal = Control.GrowDirection.Both;
                _pcHover.OffsetTop = 40; _pcHover.OffsetBottom = 70; _pcHover.OffsetLeft = -300; _pcHover.OffsetRight = 300;
                _playHud.AddChild(_pcHover);
            }
            if (_pcHover != null) _pcHover.Text = st != null ? "Computer Station\n[E use]" : "";
            return;
        }
        if (_player == null || !GodotObject.IsInstanceValid(_pcStation.Host)) { PcUnmount(); return; }
        _player.GlobalPosition = _pcFeet; _player.Velocity = Vector3.Zero;
        if (_piHand != null && GodotObject.IsInstanceValid(_piHand)) _piHand.Visible = false;
        if (_piHud != null && GodotObject.IsInstanceValid(_piHud)) _piHud.Visible = false;   // PlayItems shows it again next frame
        var c = _pcCams[Math.Clamp(_pcIx, 0, _pcCams.Count - 1)];
        if (!GodotObject.IsInstanceValid(c.Host)) { _pcCams.RemoveAt(_pcIx); if (_pcCams.Count == 0) { PcUnmount(); return; } _pcIx %= _pcCams.Count; PcShow(); return; }
        var xf = c.Host.GlobalTransform * c.Eye;
        if (_pcFovWas <= 0f) _pcFovWas = _cam.Fov;
        _cam.Fov = 75f;
        _cam.GlobalTransform = new Transform3D(xf.Basis.Orthonormalized(), xf.Origin);
    }


    // Enter play mode facing the station from its front and press E (real input path).
    string PcDebugMount(SimTagged st)
    {
        if (_playMode) ExitPlayMode();
        var xf = st.Host.GlobalTransform;
        var f = SimFields(st.Mb);
        var front = PPtrOf<AssetStudio.Transform>(f?["mountAnchor"], st.Mb.assetsFile) is { } pp && pp.TryGet(out var anchor) ? xf * PcRel(st.Go, anchor).Origin : xf.Origin + xf.Basis.Z.Normalized() * 1.1f;   // the seat
        front.Y = xf.Origin.Y;
        var toDesk = xf.Origin + new Vector3(0, 0.8f, 0) - (front + new Vector3(0, PlayEye, 0));
        float yaw = Mathf.Atan2(-toDesk.X, -toDesk.Z);
        _cam.GlobalPosition = front + new Vector3(0, 1.5f, 0); _yaw = yaw; _pitch = -0.3f;
        EnterPlayMode();
        if (!_playMode) return "could not enter play mode";
        _player.GlobalPosition = front + new Vector3(0, 0.05f, 0); _player.Velocity = Vector3.Zero;
        _pYaw = yaw; _pPitch = Mathf.Atan2(toDesk.Y, new Vector2(toDesk.X, toDesk.Z).Length());
        _cam.GlobalPosition = _player.GlobalPosition + new Vector3(0, PlayEye, 0); _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
        PlayInput(new InputEventKey { Keycode = Key.E, PhysicalKeycode = Key.E, Pressed = true });
        return PcMounted ? $"ok mounted: {_pcCams.Count} camera(s), first {_pcCams[0].Id} {_pcCams[0].Dist:F0} m" : "E did not mount the station";
    }
}
