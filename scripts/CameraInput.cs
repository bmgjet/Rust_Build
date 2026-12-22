using Godot;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Batch 22 workflow: camera raise / lower (Space / C) only while the right mouse button is held; while it is held the
// camera owns the keyboard (the focused text box / button loses focus, nothing types into it while flying); the top bar
// (menu bar + tool bar) fades out when the pointer is away from it (Preferences ▸ General, default on; stays while one
// of its menus or Find is open). Prefs [ui] topBarAutoHide, [library] view.
public partial class Main
{
    bool CamRmbHeld => _captured && !_playMode && Input.IsMouseButtonPressed(MouseButton.Right);

    bool _tbAutoHide = true; float _tbAlpha = 1f, _tbAway; Button _tbFind;
    CameraMouseInput _camMouse;
    readonly List<PopupMenu> _tbMenus = new(); double _tbMenusAt = -10;
    const float TbNearPx = 28f, TbHideDelay = 0.6f, TbFadeTime = 0.15f;

    void CameraInputInit()
    {
        _camMouse = new CameraMouseInput { Name = "CameraMouseInput" };
        AddChild(_camMouse);
        // misc23: no toolbar Find button any more: Edit ▸ Find… and Ctrl+F only
        LibViewRow();   // LibraryView.cs
        InvisibleCollidersInit();   // InvisibleColliders.cs
    }

    void CameraInputLoadPrefs(ConfigFile cf)
    {
        _tbAutoHide = (bool)cf.GetValue("ui", "topBarAutoHide", true);
        string view = (string)cf.GetValue("library", "view", "tree");
        _libView = view == "list" ? 1 : view == "icons" ? 2 : 0;
        _libIconSize = Math.Clamp((int)(long)cf.GetValue("library", "iconSize", 72L), 48, 160);
        LibRotLoadPrefs(cf);   // LibraryIcons.cs: per-prefab preview / icon rotation
        if (_libViewOpt != null) { _libViewOpt.Select(Mathf.Clamp(_libView, 0, 2)); LibViewVisible(); RebuildPrefabTree(_search?.Text ?? ""); }
    }
    void CameraInputSavePrefs(ConfigFile cf)
    {
        cf.SetValue("ui", "topBarAutoHide", _tbAutoHide);
        cf.SetValue("library", "view", LibViewName);
        cf.SetValue("library", "iconSize", (long)_libIconSize);
        LibRotSavePrefs(cf);
    }
    void CameraInputSettingsRows(VBoxContainer g)
    {
        SCheck(g, "Auto-hide the top bar", () => _tbAutoHide, on => _tbAutoHide = on, "The menu bar and tool bar fade out while the mouse pointer is away from the top of the window; move the pointer up to bring them back.");
        SSpin(g, "Prefab icon size", 48, 160, 8, " px", () => _libIconSize, v => { _libIconSize = Mathf.Clamp((int)v, 48, 160); LibIconSizeChanged(); }, "Icon size in Prefab Library ▸ View as Icons.");   // LibraryIcons.cs
    }

    void CameraInputTick(float dt)
    {
        if (CamRmbHeld && GetViewport().GuiGetFocusOwner() != null) GetViewport().GuiReleaseFocus();   // the camera has the keyboard while RMB is held
        TopBarTick(dt);
    }

    // ---------------- top bar auto-hide ----------------
    void TopBarTick(float dt)
    {
        if (_menuBar == null && _toolbar == null) return;
        // The own title bar (borderless / Linux) hides with the rest too (TopBar.cs, like the Windows taskbar): moving the
        // pointer to the top brings it back, window drag and ─ □ ✕ included. It used to stay up whenever the title bar
        // was on, so in borderless windowed (now the default) the bar never hid.
        bool want = !_tbAutoHide || StartMenuVisible || TopBarWanted();
        _tbAway = want ? 0f : _tbAway + dt;
        float target = _tbAway < TbHideDelay ? 1f : 0f;
        if (_tbAlpha == target && (_menuBar == null || _menuBar.Visible == target > 0f)) return;
        _tbAlpha = Mathf.MoveToward(_tbAlpha, target, dt / TbFadeTime);
        foreach (Control c in new Control[] { _menuBar, _toolbar, _gzBar })
        {
            if (c == null) continue;
            c.Modulate = new Color(1, 1, 1, _tbAlpha);
            bool vis = _tbAlpha > 0.01f;
            if (c.Visible != vis) c.Visible = vis;
        }
        // the readouts and window buttons in the same row fade with it (their own code owns Visible)
        // the grid cell and the camera position stay up (on their own pills) while the bar is hidden
        foreach (Control c in new Control[] { _fsBtn, _otbButtons })
            if (c != null) c.Modulate = new Color(1, 1, 1, _tbAlpha);
    }

    bool TopBarShown => _menuBar == null || (_menuBar.Visible && _tbAlpha >= 0.99f);

    bool TopBarWanted()
    {
        if (TopMenuOpen() || FindMenuOpen) return true;
        if (_captured) return false;   // flying: the pointer is captured
        var m = _camMouse != null && _camMouse.Seen ? _camMouse.Pos : GetViewport().GetMousePosition();
        float bottom = 0f;
        if (_menuBar != null) bottom = Mathf.Max(bottom, _menuBar.GetGlobalRect().End.Y);
        if (_toolbar != null) bottom = Mathf.Max(bottom, _toolbar.Position.Y + _toolbar.GetCombinedMinimumSize().Y);
        return m.Y <= bottom + TbNearPx;
    }

    bool TopMenuOpen()
    {
        if (_menuBar == null) return false;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now - _tbMenusAt > 2.0)
        {
            _tbMenusAt = now; _tbMenus.Clear();
            _tbMenus.AddRange(_menuBar.FindChildren("*", "PopupMenu", true, false).OfType<PopupMenu>());
        }
        foreach (var pm in _tbMenus) if (GodotObject.IsInstanceValid(pm) && pm.Visible) return true;
        return false;
    }

    // verifier helper: hold / release the right mouse button over the 3D view (as a click on empty viewport space)
    void CamTestRmb(bool down)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        var p = new Vector2(vs.X * 0.5f, vs.Y * 0.62f);
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = down, Position = p, GlobalPosition = p, ButtonMask = down ? MouseButtonMask.Right : 0 });
        if (!down && _captured) { _captured = false; Input.MouseMode = Input.MouseModeEnum.Visible; }
    }
}

// Tracks the pointer from input events (real and synthetic) for the top bar auto-hide.
public partial class CameraMouseInput : Node
{
    public Vector2 Pos; public bool Seen;
    public override void _Ready() => ProcessMode = ProcessModeEnum.Always;
    public override void _Input(InputEvent e)
    {
        if (e is InputEventMouse m && Input.MouseMode != Input.MouseModeEnum.Captured) { Pos = m.Position; Seen = true; }
        if (GetParent() is Main mn && mn.InspectorCameraCaptureCamInput(e)) GetViewport().SetInputAsHandled();   // InspectorCameraCapture.cs: camera look under windows
    }
}
