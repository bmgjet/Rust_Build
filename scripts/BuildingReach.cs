using Godot;
using System.Linq;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Quaternion = Godot.Quaternion;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Building planner, part 6: the game's reach sphere. The planner ray from the eye (play mode: the player's eyes; editor: the
// camera) is only cast as far as Construction.maxplaceDistance (4 m on every vanilla block). A hit inside it is the target
// (socket / ground as before); with nothing hit the target is the point on the sphere along the ray, so the ghost floats in
// front of the eye — looking far away it stops at the sphere edge and lifts off the ground, looking up it floats overhead.
// Such a target (or a hit on something that isn't ground) is never grounded: red, "Out of reach", unless Ignore placement rules
// is ticked, which places the floating block. Blocks that need a socket show their red guide at the aim point (Construction
// guideMesh). Before, the editor ray ran 2000 m and the ghost snapped to whatever ground lay far away. Editor panel: Reach
// (0 = the game's) for building from higher up. Editor default 20 m, saved in the prefs; play mode keeps the game's.
public partial class Main
{
    const float BpReachDefault = 20f, BpReachMax = 1000f;
    float _bpReachEd = BpReachDefault;   // editor reach override in m; 0 = the block's maxplaceDistance
    SpinBox _bpReachSpin;

    float BpReach(BpDef def) => _bpEyeU != null || _playMode || _bpReachEd <= 0f ? def.MaxPlace : _bpReachEd;

    // Ungrounded target on the reach sphere (or on a non-ground surface hit inside it), Godot-space point.
    void BpReachPoint(BpTarget t, Vector3 g, bool hitSomething)
    {
        t.Valid = true; t.OnTerrain = true; t.Air = true; t.Pos = BpMirror(g); t.Normal = Vector3.Up;
        t.AirWhy = hitSomething ? "Not on the ground" : "Out of reach — not on the ground";
    }

    // Guide pose (Godot) for a block with no placement at this target: facing along the ray, base (terrain socket) at the point.
    GTransform BpGuideXf(BpDef def, BpTarget t)
    {
        var f = new Vector3(t.RayD.X, 0f, t.RayD.Z);
        var q = (BpLook(f.LengthSquared() > 1e-8f ? f : BpFwd, Vector3.Up) * BpEuler(t.Rot)).Normalized();
        var m = def.Socks.FirstOrDefault(s => s.Male && s.Cls == "Socket_Terrain");
        var p = t.Ent != null && t.Sock != null ? t.WorldPos() : t.Pos;
        return BpXf(m != null ? p - q * m.Pos : p, q);
    }

    void BpReachUi(VBoxContainer box)
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Reach (0 = game's)", CustomMinimumSize = new Vector2(150, 0), TooltipText = "How far from the camera the planner reaches" });
        _bpReachSpin = new SpinBox { MinValue = 0, MaxValue = BpReachMax, Step = 0.5, Value = _bpReachEd, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TooltipText = "Planner reach from the camera. The ghost floats at this distance when nothing closer is aimed at, and is red until it touches the ground or a socket. 0 = the game's reach (4 m). Saved; play mode always uses the game's reach." };
        _bpReachSpin.ValueChanged += v => { _bpReachEd = (float)v; SavePrefs(); };
        row.AddChild(_bpReachSpin);
        box.AddChild(row);
    }

    void BpReachLoadPrefs(ConfigFile cf) { _bpReachEd = Mathf.Clamp((float)(double)cf.GetValue("planner", "reach", (double)BpReachDefault), 0f, BpReachMax); if (Mathf.IsEqualApprox(_bpReachEd, 40f)) _bpReachEd = BpReachDefault; /* the old default */ if (_bpReachSpin != null) _bpReachSpin.SetValueNoSignal(_bpReachEd); }
    void BpReachSavePrefs(ConfigFile cf) => cf.SetValue("planner", "reach", (double)_bpReachEd);

}
