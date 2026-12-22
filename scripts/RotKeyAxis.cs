using Godot;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Inspector: the X / Y / Z heads of the transform grid are buttons that choose the axis the rotate key (R, Shift+R) turns
// the selection about.
// Y is the default, as before. One prefab turns about its own axis, several (or a group) about that axis through their
// middle (or the Custom Prefab Editor's pivot). Rust axes: X = +X, Y = up, Z (north) = Godot -Z, as the Rotate 90° buttons.
// The choice is kept in the preferences.
public partial class Main
{
    int _rotKeyAxis = 1;
    readonly Button[] _rotAxisBtns = new Button[3];
    static readonly Color[] RotAxisCols = { new(0.95f, 0.36f, 0.33f), new(0.45f, 0.88f, 0.4f), new(0.35f, 0.62f, 1f) };

    Vector3 RotKeyAxisVec => _rotKeyAxis == 0 ? Vector3.Right : _rotKeyAxis == 2 ? Vector3.Forward : Vector3.Up;

    Button RotAxisButton(int axis)
    {
        var b = new Button { Flat = true, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        b.AddThemeFontSizeOverride("font_size", 15);
        foreach (var st in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_focus_color" }) b.AddThemeColorOverride(st, RotAxisCols[axis]);
        b.Pressed += () => SetRotKeyAxis(axis);
        _rotAxisBtns[axis] = b;
        RotAxisRefresh();
        return b;
    }

    public void SetRotKeyAxis(int axis)
    {
        axis = Mathf.Clamp(axis, 0, 2);
        if (axis == _rotKeyAxis) return;
        _rotKeyAxis = axis;
        RotAxisRefresh();
        SavePrefs();
        Notify($"{KBText("edit.rotate")} now rotates about {"XYZ"[axis]}", LogNotice, null, true);
    }

    // The picked axis shows the rotate key next to its letter and a line under it; the others are dimmed.
    void RotAxisRefresh()
    {
        string key = KBText("edit.rotate");
        for (int i = 0; i < 3; i++)
        {
            var b = _rotAxisBtns[i]; if (b == null || !IsInstanceValid(b)) continue;
            bool on = i == _rotKeyAxis;
            b.Text = on && !string.IsNullOrEmpty(key) ? $"{"XYZ"[i]} ({key})" : "XYZ"[i].ToString();
            b.Modulate = on ? Colors.White : new Color(1, 1, 1, 0.6f);
            b.TooltipText = on ? $"The rotate key ({key}, with Shift the other way) turns the selection about {"XYZ"[i]}. Click X, Y or Z to change it."
                               : $"Click: the rotate key ({key}) turns the selection about {"XYZ"[i]}";
            var sb = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0), BorderColor = on ? RotAxisCols[i] : new Color(0, 0, 0, 0), BorderWidthBottom = 2 };
            sb.ContentMarginTop = 2; sb.ContentMarginBottom = 2;
            foreach (var st in new[] { "normal", "hover", "pressed", "focus" }) b.AddThemeStyleboxOverride(st, sb);
        }
    }

}
