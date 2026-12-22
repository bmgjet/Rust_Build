using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using NV = System.Numerics.Vector3;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Demo cameras: Free (the editor's fly camera), Follow (third person behind the watched player; right-drag orbits),
// First person (the player's eyes with their view angles), Barrel (from the held weapon along the aim) and Bullet
// (follows the next bullet / rocket the player fires until it lands, holds on the impact, then back to first person;
// optional slow motion while a bullet flies). Mode / player changes blend over 0.45 s.
public partial class Main
{
    float _demFov0; bool _demCamBlending; Transform3D _demBlendFrom; float _demBlendFromFov, _demBlendT;
    float _demYawRef, _demPitchRef, _demFollowYaw; bool _demFollowInit;
    Vector3 _demFollowPos;
    sealed class DemProjFollow { public DemShot Shot; public DemEnt Ent; public int T0, T1; }
    DemProjFollow _demBulletFollow;
    const int DemImpactHoldMs = 700;
    public float DemBulletSlowMo = 0.04f;
    int _demCamEff;   // the mode the camera really uses this frame (the bullet camera falls back to first person)

    void DemSetCam(int mode)
    {
        if (_dem == null) return;
        mode = Math.Clamp(mode, 0, DemCamNames.Length - 1);
        if (_dem.Cam == mode) { DemUiRefresh(); return; }
        if (_dem.Cam == DemCamFree) _demFov0 = _cam.Fov;
        DemCamBlendStart();
        _dem.Cam = mode;
        _demBulletFollow = null; _demFollowInit = false;
        if (mode == DemCamFree)
        {
            // the editor camera carries on from where the demo camera is
            var f = -_cam.GlobalTransform.Basis.Z;
            _yaw = Mathf.Atan2(-f.X, -f.Z); _pitch = Mathf.Asin(Mathf.Clamp(f.Y, -1f, 1f));
            if (_demFov0 > 1f) _cam.Fov = _demFov0;
            _demCamBlending = false;
        }
        else { _demYawRef = _yaw; _demPitchRef = _pitch; }
        DemUiRefresh();
    }

    void DemCamBlendStart()
    {
        if (_cam == null) return;
        _demBlendFrom = _cam.GlobalTransform; _demBlendFromFov = _cam.Fov; _demBlendT = 0f; _demCamBlending = true;
    }

    // true = the demo placed the camera (the editor's fly camera is skipped this frame)
    bool DemCamTick(float dt, Camera3D extra)
    {
        var s = _dem;
        if (s == null || s.Cam == DemCamFree) { _demCamBlending = false; _demCamEff = DemCamFree; return false; }
        if (s.Watch < 0 || s.Watch >= s.D.Players.Count) return false;
        var p = s.D.Players[s.Watch];
        if (!DemCamTarget(p, dt, out var xf, out float fov)) { if (extra != null) { extra.GlobalTransform = _cam.GlobalTransform; extra.Fov = _cam.Fov; } return true; }
        if (_demCamBlending)
        {
            _demBlendT += dt;
            float f = Mathf.SmoothStep(0f, 1f, Mathf.Clamp(_demBlendT / 0.45f, 0f, 1f));
            xf = new Transform3D(new Basis(_demBlendFrom.Basis.GetRotationQuaternion().Slerp(xf.Basis.GetRotationQuaternion(), f)), _demBlendFrom.Origin.Lerp(xf.Origin, f));
            fov = Mathf.Lerp(_demBlendFromFov, fov, f);
            if (f >= 1f) _demCamBlending = false;
        }
        _cam.GlobalTransform = xf; _cam.Fov = fov;
        if (extra != null) { extra.GlobalTransform = xf; extra.Fov = fov; extra.Near = _cam.Near; extra.Far = _cam.Far; }
        return true;
    }

    bool DemCamTarget(DemPlayer p, float dt, out Transform3D xf, out float fov)
    {
        var s = _dem; int t = (int)s.Ms;
        xf = _cam.GlobalTransform; fov = 75f;
        var eye = DemEye(p, s.Ms, out bool ok);
        if (!ok) return false;
        var ang = DemViewAngles(p, s.Ms);
        var vb = DemViewBasis(ang);
        int mode = s.Cam;
        _demCamEff = mode;
        if (mode == DemCamBullet)
        {
            var f = DemProjNow(p, t);
            if (f != null && DemProjCam(f, t, out xf)) { fov = 60f; return true; }
            mode = _demCamEff = DemCamFirst;
        }
        switch (mode)
        {
            case DemCamFollow:
            {
                var feet = DemPlayerPos(p, s.Ms, out _);
                var pivot = feet + Vector3.Up * Mathf.Min(1.7f, s.D.EyeHeight(p, t) + 0.15f);
                float yawT = -Mathf.DegToRad(ang.Y) + (_yaw - _demYawRef);
                if (!_demFollowInit) { _demFollowYaw = yawT; _demFollowPos = pivot; _demFollowInit = true; }
                _demFollowYaw = Mathf.LerpAngle(_demFollowYaw, yawT, 1f - Mathf.Exp(-dt * 5f));
                _demFollowPos = _demFollowPos.DistanceTo(pivot) > 30f ? pivot : _demFollowPos.Lerp(pivot, 1f - Mathf.Exp(-dt * 14f));
                float pitch = Mathf.Clamp(-0.28f + (_pitch - _demPitchRef), -1.35f, 1.0f);
                var b = Basis.FromEuler(new Vector3(pitch, _demFollowYaw, 0f));
                var pos = _demFollowPos + b.Z * s.FollowDist;
                // pulled in when a wall / hull / the terrain is between the player and the camera
                if (DemSegBlocked(_demFollowPos, pos + b.Z * 0.3f, s.TerrainLos, out var hit)) pos = _demFollowPos + b.Z * Mathf.Max(0.6f, _demFollowPos.DistanceTo(hit) - 0.3f);
                if (s.MapMatches && _terrH != null) pos.Y = Mathf.Max(pos.Y, SampleTerrain(pos.X, pos.Z) + 0.4f);
                xf = new Transform3D(Basis.LookingAt((_demFollowPos - pos).Normalized(), Vector3.Up), pos);
                fov = 70f;
                return true;
            }
            case DemCamBarrel:
            {
                var dir = -vb.Z;
                var muzzle = DemMuzzle(p) ?? eye + vb.X * 0.18f - vb.Y * 0.14f;
                // the barrel: ahead of the hand along the aim, so the camera sits at the muzzle looking where the gun points
                xf = new Transform3D(vb, muzzle + dir * 0.75f + vb.Y * 0.05f);
                fov = 50f;
                return true;
            }
            default:   // first person
                xf = new Transform3D(vb, eye);
                fov = 75f;
                return true;
        }
    }

    // the watched player's projectile in flight (or just landed) at t: newest bullet or rocket / cannon ball entity
    DemProjFollow DemProjNow(DemPlayer p, int t)
    {
        var s = _dem; var d = s.D;
        var cur = _demBulletFollow;
        if (cur != null && t >= cur.T0 && t <= cur.T1 + DemImpactHoldMs) return cur;
        DemProjFollow best = null;
        int i = DemShotIndexAt(t);
        for (int k = i; k >= 0; k--)
        {
            var sh = d.Shots[k];
            if (t - sh.T > 3500) break;
            if (sh.Shooter != p.Ix) continue;
            int t1 = sh.T + (int)(DemShotFlight(sh) * 1000f);
            if (t <= t1 + DemImpactHoldMs) { best = new DemProjFollow { Shot = sh, T0 = sh.T, T1 = t1 }; break; }
        }
        foreach (var e in d.Ents)
        {
            if (e.Kind != DemKind.Projectile || e.Owner != p.SteamId || p.SteamId == 0 || e.Xf.Count == 0) continue;
            int t0 = e.FirstSeen, t1 = e.Life[^1] == int.MaxValue ? d.DurationMs : e.Life[^1];
            if (t < t0 || t > t1 + DemImpactHoldMs) continue;
            if (best == null || t0 > best.T0) best = new DemProjFollow { Ent = e, T0 = t0, T1 = t1 };
        }
        if (best != null && (cur == null || best.T0 != cur.T0)) DemCamBlendStart();
        _demBulletFollow = best;
        return best;
    }

    bool DemProjCam(DemProjFollow f, int t, out Transform3D xf)
    {
        xf = default;
        Vector3 pos, vel;
        if (f.Shot != null)
        {
            var sh = f.Shot;
            float tt = Mathf.Clamp((t - sh.T) / 1000f, 0f, DemShotFlight(sh));
            pos = DG(DemoFile.ShotPos(sh, tt));
            var p2 = DG(DemoFile.ShotPos(sh, tt + 0.01f));
            vel = (p2 - pos) / 0.01f;
            if (vel.LengthSquared() < 1e-4f) vel = DG(sh.V);
        }
        else
        {
            var e = f.Ent;
            int tc = Math.Min(t, f.T1 - 1);
            if (!DemWorldU(e, tc, out var u, out _)) return false;
            pos = DG(u);
            DemWorldU(e, Math.Max(e.FirstSeen, tc - 120), out var u0, out _);
            vel = (pos - DG(u0)) / 0.12f;
            if (vel.LengthSquared() < 0.01f) vel = Vector3.Forward;
        }
        var dir = vel.Normalized();
        bool landed = t > f.T1;
        var side = dir.Cross(Vector3.Up); if (side.LengthSquared() < 1e-4f) side = Vector3.Right; side = side.Normalized();
        var up = side.Cross(dir).Normalized();
        Vector3 cam = landed ? pos - dir * 3.2f + up * 0.9f + side * 0.9f : pos - dir * 2.2f + up * 0.35f;
        var look = landed ? pos : pos + dir * 6f;
        if (_dem.MapMatches && _terrH != null) cam.Y = Mathf.Max(cam.Y, SampleTerrain(cam.X, cam.Z) + 0.3f);
        var fwd = (look - cam).Normalized();
        xf = new Transform3D(Basis.LookingAt(fwd, Mathf.Abs(fwd.Y) > 0.98f ? Vector3.Forward : Vector3.Up), cam);
        return true;
    }

    // playback speed multiplier: slow motion while the bullet camera follows a bullet in flight
    float DemSlowMoFactor()
    {
        var s = _dem;
        if (s == null || s.Cam != DemCamBullet || !s.SlowMo || s.Watch < 0) return 1f;
        return DemSlowAt((int)s.Ms);   // DemoRecord.cs
    }

    int DemShotIndexAt(int t)
    {
        var sh = _dem.D.Shots; int lo = 0, hi = sh.Count - 1, r = -1;
        while (lo <= hi) { int m = (lo + hi) >> 1; if (sh[m].T <= t) { r = m; lo = m + 1; } else hi = m - 1; }
        return r;
    }

    // seconds a bullet flies: to its impact effect, else until it reaches the ground / a map collider (max 2 s)
    readonly Dictionary<DemShot, float> _demFlight = new();
    float DemShotFlight(DemShot sh)
    {
        if (sh.Flight > 0f) return sh.Flight;
        if (_demFlight.TryGetValue(sh, out var f)) return f;
        f = 2f;
        var prev = DG(sh.O);
        for (float tt = 0.01f; tt <= 2f; tt += 0.01f)
        {
            var p = DG(DemoFile.ShotPos(sh, tt));
            bool under = (_dem?.MapMatches ?? false) && _terrH != null && p.Y < SampleTerrain(p.X, p.Z);
            bool water = p.Y < 0f && sh.O.Y > 0f;   // sea level
            if (under || water || DemSegBlocked(prev, p, false, out _)) { f = tt; break; }
            prev = p;
        }
        _demFlight[sh] = f;
        return f;
    }
}
