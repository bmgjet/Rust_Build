using Godot;
using System.Linq;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Building planner, part 7: the height of a block placed on the terrain (first foundation, nothing to snap to). The game puts
// the Socket_Terrain at the aimed terrain point and then runs the block's SocketMod_TerrainCheck points (IsInTerrain: terrain
// mesh height above the point, or a World-layer collider within 3 m above it). foundation.prefab: four "terrain_test" points
// at the bottom corners (±1.5, −2.6, ±1.5 from the socket) must ALL be in the terrain, and of the nine "not_terrain" points
// (SocketMod_Grouping: 3×3 grid at ±1.4, +0.1) at least ONE must be out of it — so the terrain may cover the block from just
// under its top down to 2.6 m below it: on flat ground the foundation may stand from −0.1 to +2.6 m above the ground. In the
// game the height only comes from the slope under the aim point; the editor lets you raise the block (panel "Foundation
// height", PgUp/PgDn, Shift+wheel) and keeps the same checks: green inside the band, red outside. Editor only, rules on; play
// mode and "Ignore placement rules" (its own height field) are unchanged.
public partial class Main
{
    const float BpRaiseMin = -1f, BpRaiseMax = 4f, BpRaiseScan = 0.05f;
    float _bpRaise;   // m above the aimed ground
    SpinBox _bpRaiseSpin; Label _bpRaiseLbl; bool _bpRaiseSync;
    (BpDef def, Vector3 p, Vector3 rot, Vector3 dir, float lo, float hi) _bpBandCache;

    bool BpRaiseActive => _bpEyeU == null && !_playMode && !_bpFree;

    // Hook (BpAcquire, terrain hit): move the target up/down by the height.
    void BpApplyRaise(BpTarget t)
    {
        if (!BpRaiseActive || _bpRaise == 0f) return;
        t.Raise = _bpRaise; t.Pos.Y += _bpRaise;
    }

    // Heights (m) at which this block passes every terrain check at the aimed ground point (first passing interval from
    // BpRaiseMin up); lo > hi = none. Unity space.
    (float lo, float hi) BpRaiseBand(BpDef def, BpTarget t)
    {
        var m = def.Socks.FirstOrDefault(s => s.Male && !s.MaleDummy && s.Cls == "Socket_Terrain");
        if (m == null || !t.OnTerrain || t.Air) return (1f, 0f);
        var gp = t.Pos - new Vector3(0f, t.Raise, 0f);
        var c = _bpBandCache;
        if (c.def == def && c.p.DistanceSquaredTo(gp) < 1e-6f && c.rot == t.Rot && c.dir.DistanceSquaredTo(t.RayD) < 1e-6f) return (c.lo, c.hi);
        float lo = 1f, hi = 0f;
        for (int i = 0; ; i++)
        {
            float h = BpRaiseMin + i * BpRaiseScan;
            if (h > BpRaiseMax + 1e-4f) break;
            var tt = new BpTarget { Valid = true, OnTerrain = true, RayO = t.RayO, RayD = t.RayD, Rot = t.Rot, Normal = t.Normal, Pos = gp + new Vector3(0f, h, 0f) };
            var p = BpDoPlacement(m, tt);
            if (!p.Ok || !BpCheckMods(m, p, out _)) { if (lo <= hi) break; continue; }
            if (lo > hi) lo = h;
            hi = h;
        }
        _bpBandCache = (def, gp, t.Rot, t.RayD, lo, hi);
        return (lo, hi);
    }

    string BpRaiseText(BpDef def, BpTarget t)
    {
        if (!BpRaiseActive || t.Air || def.Socks.All(s => s.Cls != "Socket_Terrain")) return "";
        var (lo, hi) = BpRaiseBand(def, t);
        return $", {t.Raise:+0.00;-0.00;0.00} m (allowed here {(lo <= hi ? $"{lo:+0.00;-0.00;0.00} to {hi:+0.00;-0.00;0.00} m" : "none")})";
    }

    bool BpNudgeRaise(float d)
    {
        if (!BpRaiseActive) return false;
        BpSetRaise(_bpRaise + d * 0.25f);
        if (_status != null) _status.Text = $"foundation height {_bpRaise:+0.00;-0.00;0.00} m above the ground";
        return true;
    }

    void BpSetRaise(float v)
    {
        _bpRaise = Mathf.Clamp(Mathf.Snapped(v, 0.01f), BpRaiseMin, BpRaiseMax);
        if (_bpRaiseSpin == null) return;
        _bpRaiseSync = true; _bpRaiseSpin.Value = _bpRaise; _bpRaiseSync = false;
    }

    void BpRaiseSync()
    {
        if (_bpRaiseSpin == null) return;
        _bpRaiseSpin.Editable = !_bpFree;
        _bpRaiseLbl.Modulate = _bpFree ? new Color(1f, 1f, 1f, 0.45f) : Colors.White;
    }

    // Panel row under the free-placement rows (BuildBpPanel).
    void BpRaiseUi(VBoxContainer box)
    {
        var row = new HBoxContainer();
        _bpRaiseLbl = new Label { Text = "Foundation height", CustomMinimumSize = new Vector2(150, 0), TooltipText = "Height of a block placed on the terrain above the aimed ground" };
        _bpRaiseSpin = new SpinBox { MinValue = BpRaiseMin, MaxValue = BpRaiseMax, Step = 0.05, Value = _bpRaise, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "First foundation on the terrain: how high it stands above the aimed ground. Green while the game's terrain checks pass — all four bottom corners in the ground and the top not buried (on flat ground about 0 to 2.6 m), red outside. PgUp/PgDn ±0.25 m, Shift+PgUp/PgDn ±0.75 m, Shift+wheel ±0.125 m. With \"Ignore placement rules\" the height field above is used instead." };
        _bpRaiseSpin.ValueChanged += v => { if (!_bpRaiseSync) _bpRaise = (float)v; };
        row.AddChild(_bpRaiseLbl); row.AddChild(_bpRaiseSpin);
        box.AddChild(row);
        if (_bpFreeChk != null) _bpFreeChk.Toggled += _ => BpRaiseSync();
        BpRaiseSync();
    }

}
