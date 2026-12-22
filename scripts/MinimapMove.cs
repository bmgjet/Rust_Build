using Godot;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Mini map as a tool window. MakeFloating gives it
// the title bar (drag, ✕), the remembered position ([winpos] MinimapPanel), on-screen clamping, Reset Window Positions,
// resize grips and tear-out onto another monitor (TornWindows.cs). ✕ turns View ▸ Mini Map off (saved); that menu item
// (or Preferences ▸ General ▸ Mini map) opens it again. Resizing scales the map: the 256 px map sits in a holder and is
// drawn with Control.Scale, so click-to-jump, the camera arrow and the monument overlay keep working in map pixels.
public partial class Main
{
    Control _mmHolder;
    Vector2 _mmKeepPos;
    bool _mmFloating;

    // BuildMinimap hook (it has just put the panel at the bottom right).
    void MinimapAfterBuild()
    {
        if (_minimapPanel == null || _minimapRect == null) return;
        if (_mmFloating)
        {   // a map was (re)loaded: the window stays where the user put it
            _minimapPanel.Position = _torn.ContainsKey(_minimapPanel) ? Vector2.Zero : ClampWinPos(_minimapPanel, _mmKeepPos);
            return;
        }
        _mmFloating = true;
        EnsureMinimapOverlay();   // MinimapMarkers.cs: title row with the Labels toggle, while the map is still a VBox child
        if (_minimapRect.GetParent() is not VBoxContainer vb) return;
        _mmHolder = new Control { Name = "MinimapHolder", CustomMinimumSize = new Vector2(MinimapSize, MinimapSize), MouseFilter = Control.MouseFilterEnum.Ignore };
        int at = _minimapRect.GetIndex();
        vb.AddChild(_mmHolder); vb.MoveChild(_mmHolder, at);
        _minimapRect.Reparent(_mmHolder, false);
        _minimapRect.Position = Vector2.Zero;
        foreach (var l in vb.FindChildren("*", "Label", true, false))
            if (l is Label t && t.Text.StartsWith("MAP")) { t.Text = "Click to jump there"; t.Modulate = new Color(1, 1, 1, 0.7f); }
        MakeFloating(_minimapPanel, "Mini Map", MinimapSize + 16, 0);
        if (_minimapPanel.GetNodeOrNull("FloatRoot/TitleBar")?.FindChildren("*", "Button", true, false) is { Count: > 0 } bs && bs[^1] is Button close)
            close.Pressed += () => SetMinimapHidden(true);
        _minimapPanel.Visible = !_minimapHidden;
        _mmKeepPos = _minimapPanel.Position;
        UiVerifyTickerEnsure();
        GD.Print("[minimap] floating window (drag the title bar, ✕ closes, View ▸ Mini Map opens)");
    }

    // Ui9 ticker: the map follows the window size in whole map-pixel steps; remembers the place for the next map load.
    void MinimapMoveTick()
    {
        if (!_mmFloating || _mmHolder == null || !GodotObject.IsInstanceValid(_mmHolder) || !GodotObject.IsInstanceValid(_minimapRect)) return;
        if (!_minimapPanel.IsVisibleInTree()) return;
        if (!_torn.ContainsKey(_minimapPanel)) _mmKeepPos = _minimapPanel.Position;
        var hs = _mmHolder.Size;
        float s = Mathf.Max(1f, Mathf.Floor(Mathf.Min(hs.X, hs.Y) / MinimapSize * 4f) / 4f);
        var sc = new Vector2(s, s);
        if (_minimapRect.Scale != sc) _minimapRect.Scale = sc;
        var pos = ((hs - Vector2.One * MinimapSize * s) * 0.5f).Floor();
        if (_minimapRect.Position != pos) _minimapRect.Position = pos;
    }
}
