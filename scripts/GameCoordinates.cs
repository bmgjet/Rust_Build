using Godot;

namespace RustBuild;

// Game coordinates everywhere. The scene is the game's world mirrored on Z (Unity (x, y, z) -> Godot (x, y, -z), quaternion
// (-x, -y, z, w)); maps are read and written in game space, but the Inspector, the pointer / camera / play read-outs, status
// messages and the gizmo's Z read-out printed the scene's numbers. Every position shown or typed is now the game's: z = -scene z,
// rotation = the game's Euler angles (Quaternion.eulerAngles, YXZ, 0..360), scale unchanged (local axes keep their length).
// Inspector fields also follow live edits (gizmo, nudges, R, undo/redo, co-op) at most every 100 ms; a field the user has typed
// into is never overwritten, and Apply keeps the exact current value of every field that still shows what was filled in.
public partial class Main
{
    static readonly System.Globalization.CultureInfo InvCulture = System.Globalization.CultureInfo.InvariantCulture;

    // scene <-> game position (the mirror is its own inverse)
    static Vector3 GameV(Vector3 g) => new Vector3(g.X, g.Y, -g.Z);
    static string GameStr(Vector3 g, string f) => $"{g.X.ToString(f)}, {g.Y.ToString(f)}, {(-g.Z).ToString(f)}";

    // game Euler angles (degrees, 0..360) of a scene basis (scale removed)
    static Vector3 GameEuler(Basis b)
    {
        float sx = b.X.Length(), sy = b.Y.Length(), sz = b.Z.Length();
        if (sx < 1e-6f) sx = 1f; if (sy < 1e-6f) sy = 1f; if (sz < 1e-6f) sz = 1f;
        if (b.Determinant() < 0f) sx = -sx;   // mirrored: the rotation without the flip (as UnityRotScale)
        return GodotQuatToUnityEuler(new Basis(b.X / sx, b.Y / sy, b.Z / sz).GetRotationQuaternion());
    }
    // two decimals, never "-0.00"
    static string NoNegZero(float v) { string s = v.ToString("F2", InvCulture); return s == "-0.00" ? "0.00" : s; }
    static string EulerStr(float d, string f) { string s = d.ToString(f, InvCulture); float r = float.Parse(s, InvCulture); return r >= 360f || r == 0f ? 0f.ToString(f, InvCulture) : s; }

    // ---------- Inspector transform fields ----------
    readonly string[] _inspShown = new string[9];
    Transform3D _inspShownXf; ulong _inspLiveMs; Inst _inspShownFor;
    LineEdit[] InspFields => new[] { _inspX, _inspY, _inspZ, _inspRotX, _inspRotY, _inspRotZ, _inspScaleX, _inspScaleY, _inspScaleZ };

    static string[] InspTexts(Transform3D xf)
    {
        var b = xf.Basis; var e = GameEuler(b); var p = xf.Origin;
        return new[]
        {
            NoNegZero(p.X), NoNegZero(p.Y), NoNegZero(-p.Z),
            EulerStr(e.X, "F1"), EulerStr(e.Y, "F1"), EulerStr(e.Z, "F1"),
            b.X.Length().ToString("F3", InvCulture), b.Y.Length().ToString("F3", InvCulture), b.Z.Length().ToString("F3", InvCulture),
        };
    }

    // keepEdited: leave fields whose text differs from what was last filled in (the user is typing there)
    void InspFill(Transform3D xf, bool keepEdited)
    {
        var f = InspFields; var t = InspTexts(xf);
        for (int i = 0; i < 9; i++)
        {
            if (f[i] == null) continue;
            if (keepEdited && _inspShown[i] != null && f[i].Text != _inspShown[i]) continue;
            if (f[i].Text != t[i]) { int caret = f[i].CaretColumn; f[i].Text = t[i]; if (f[i].HasFocus()) f[i].CaretColumn = Mathf.Min(caret, t[i].Length); }
            _inspShown[i] = t[i];
        }
        _inspShownXf = xf; _inspShownFor = _selected; _inspLiveMs = Time.GetTicksMsec();
    }

    // per-frame (Main._Process inspector block): follow transform changes of the selection, throttled
    void InspLiveTick()
    {
        SelBoxFollow();   // SelectionBoxRotation.cs
        if (_selected == null || _selected.Node == null || !_selected.Node.IsInsideTree() || _inspShownFor != _selected) return;
        var xf = _selected.Node.GlobalTransform;
        if (xf.IsEqualApprox(_inspShownXf) || Time.GetTicksMsec() - _inspLiveMs < 100) return;
        InspFill(xf, true);
    }

    // The typed fields -> a scene transform. Untouched fields keep the exact current value (no F1/F2 rounding creep).
    Transform3D InspRead(Transform3D before)
    {
        var f = InspFields; var cur = InspTexts(before);
        bool Same(int i) => f[i] == null || f[i].Text == _inspShown[i] || f[i].Text == cur[i];
        float Val(int i, float now) => !Same(i) && ParseF(f[i].Text.Trim(), out float v) ? v : now;
        var b = before.Basis; var o = before.Origin;
        var pos = new Vector3(Val(0, o.X), Val(1, o.Y), -Val(2, -o.Z));
        float sx = b.X.Length(), sy = b.Y.Length(), sz = b.Z.Length();
        var scl = new Vector3(Val(6, sx), Val(7, sy), Val(8, sz));
        Basis rot;
        if (Same(3) && Same(4) && Same(5)) rot = new Basis((sx > 1e-6f ? b.X / sx : Vector3.Right), (sy > 1e-6f ? b.Y / sy : Vector3.Up), (sz > 1e-6f ? b.Z / sz : Vector3.Back));
        else { var e = GameEuler(b); rot = new Basis(UnityEulerToGodot(Val(3, e.X), Val(4, e.Y), Val(5, e.Z))); if (b.Determinant() < 0f) rot.X = -rot.X; }   // mirrored stays mirrored
        rot.X *= scl.X; rot.Y *= scl.Y; rot.Z *= scl.Z;
        return new Transform3D(rot, pos);
    }

    // Gizmo axis read-outs in game terms: the scene's Z handle points along the game's -Z; turning about the scene's X / Y
    // is the opposite sign of the game's angle about X / Y (mirror), about Z the same.
    static float GameAxisSign(int axis, bool rotate) => rotate ? (axis == 2 ? 1f : -1f) : (axis == 2 ? -1f : 1f);

}
