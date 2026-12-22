using Godot;

namespace RustBuild;

// Bottom read-out names the active tool instead of "Pointer". Most specific mode first; the transform gizmo mode shows when a selection exists.
// Play mode hides the editor HUD, so its read-out is a small label on the play HUD.
public partial class Main
{
    string ActiveToolName()
    {
        if (_playMode) return "Play Mode";
        if (_bpMode) return _bpBoatMode ? "Boat Building Planner" : "Building Planner";
        if (_tunnelMode) return "Train Tunnels";
        if (_newPathMode) return "New Path";
        if (_ioMode || _wireSource >= 0) return "IO Entities";
        if (_npcMode) return "NPC Spawner";
        if (_vehicleMode) return "Vehicle";
        if (_sculptMode) return "Terrain Tool · " + SculptOpNames[Mathf.Clamp(_sculptOp, 0, SculptOpNames.Length - 1)];
        if (_paintMode) return "Terrain Painter · " + (_paintReplace ? "Replace " : "") + PaintLayerTypeNames[Mathf.Clamp(_paintLayerType, 0, PaintLayerTypeNames.Length - 1)];
        if (_autoTexMode) return "Auto-Texture Brush";
        if (_tsMode) return "Terrain Sampler";
        if (_brushMode) return "Prefab Brush";
        if (_scatterMode) return "Scatter";
        if (_fillMode) return "Fill Region";
        if (_wireMode) return "Wire / Stretch";
        if (_customMode) return "Custom Prefab";
        if (_cpArmed) return "CopyPaste Paste";
        if (_mtcArmed) return "Move to Cursor";
        if (_libDragging) return "Library Drop";
        if (_placePath != null) return "Place " + System.IO.Path.GetFileNameWithoutExtension(_placePath);
        if (_pathPanel != null && _pathPanel.Visible) return "Path Tools";
        bool sel = (_selected != null && !_selected.Deleted) || _selection.Count > 0;
        if (!sel) return "Select";
        return _gzMode switch { GzMode.Rotate => "Rotate Tool", GzMode.Scale => "Scale Tool", _ => "Move Tool" };
    }

    Label _playCoord;
    void PlayCoordTick()
    {
        if (!_playMode || _playHud == null || !GodotObject.IsInstanceValid(_playHud) || _player == null) { if (_playCoord != null && GodotObject.IsInstanceValid(_playCoord)) _playCoord.Visible = false; return; }
        if (_playCoord == null || !GodotObject.IsInstanceValid(_playCoord))
        {
            _playCoord = new Label { Name = "PlayCoord", MouseFilter = Control.MouseFilterEnum.Ignore };
            _playCoord.AddThemeStyleboxOverride("normal", new StyleBoxFlat { BgColor = new Color(0.06f, 0.07f, 0.09f, 0.55f), ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 1, ContentMarginBottom = 1, CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
            _playHud.AddChild(_playCoord);
        }
        var p = _player.GlobalPosition;
        string t = $"Play Mode  ({NoNegZero(p.X)}, {NoNegZero(p.Y)}, {NoNegZero(-p.Z)})";
        if (_playCoord.Text != t) _playCoord.Text = t;
        _playCoord.Visible = true;
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = _playCoord.GetCombinedMinimumSize();
        _playCoord.Size = sz;
        _playCoord.Position = new Vector2(Mathf.Round(vs.X - TitleBarReserve - sz.X - 12f), 8f);   // top right: the hotbar owns the bottom
    }

}
