using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab library like a standard map editor's prefab hierarchy:
//  - double-click a prefab = place it where the camera looks (screen-centre ray onto terrain or prefab geometry), selected, one undo step;
//  - drag a prefab out of the library into the 3D view: a ghost follows the mouse over terrain/geometry, release places it,
//    release over a window drops nothing, Esc / RMB cancel;
//  - right-click a prefab: place at view centre / go to a placed instance (cycles) / select all placed / copy path;
//  - a click (or keyboard selection) arms the prefab for click-placement and shows it in the preview.
public partial class Main
{
    bool _libHooked;
    string _libPressPath; Vector2 _libPressPos;
    bool _libDragging, _libDragCustom; Vector2 _libDragMouse;
    PopupMenu _libMenu; string _libMenuPath;
    const float LibDragStartPx = 8f;

    void LibTick()
    {
        if (!_libHooked && _tree != null) LibHook();
        if (_libDragging) LibDragGhost();
        MarqueeTick();   // BoxSelect.cs
    }

    void LibHook()
    {
        _libHooked = true;
        _tree.GuiInput += LibTreeInput;
        // A Tree in Row select mode never emits cell_selected, so OnTreeCellSelected (arm placement + preview) never ran on a
        // click: the preview stayed on the first prefab and a click armed nothing. item_selected fires on clicks and keyboard
        // navigation; AllowReselect re-arms when the already-selected row is clicked again (e.g. after a placement).
        _tree.AllowReselect = true;
        _tree.ItemSelected += OnTreeCellSelected;
        LibIconHook();   // LibraryIcons.cs: the Icons grid shares click / drag / right-click with the tree
    }

    // The control a drag came from (the library can be in its own OS window): Icons when visible, else the Tree.
    Control LibDragSource() => _libIcons != null && _libIcons.Visible ? _libIcons : _tree;

    // Arming a prefab must leave the custom-group ghost behind; otherwise both ghosts show in the view.
    void LibDisarmCustom()
    {
        _customMode = false;
        if (_customGhost == null) return;
        _customGhost.QueueFree();
        _customGhost = null;
        _customGhostFile = null;
    }

    // R / Shift+R while the Tree or Icons grid has focus: rotate the armed ghost, the custom group, or the selection.
    // Without this the Tree / ItemList consumes R for incremental search ("prefabs starting with r").
    bool LibHandleRotateKey(Control source, InputEventKey k)
    {
        if (!k.Pressed || k.Echo) return false;
        if (_customMode && KB("custom.rotate", k))
        {
            source.AcceptEvent();
            _customYaw += Mathf.DegToRad(k.ShiftPressed ? -15f : 15f);
            if (_status != null) _status.Text = $"Custom group rotation {Mathf.RadToDeg(_customYaw):F0}° — R / Shift+R";
            GD.Print($"[custom] group yaw {Mathf.RadToDeg(_customYaw):F0}°");
            return true;
        }
        if (!KB("edit.rotate", k)) return false;
        source.AcceptEvent();
        float deg = k.ShiftPressed ? -45f : 45f;
        if (_placePath != null) RotatePlaceGhost(deg);
        else RotateSelected(deg);
        return true;
    }

    static string LibItemPath(TreeItem it)
    {
        if (it == null) return null;
        var md = it.GetMetadata(0);
        return md.VariantType == Variant.Type.Nil ? null : md.AsString();
    }

    void LibTreeInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left && mb.Pressed && mb.DoubleClick)
            {
                string p = LibItemPath(_tree.GetItemAtPosition(mb.Position));
                if (p == null) return;
                _tree.AcceptEvent();
                LibEndDrag(false);
                LibPlaceAtView(p);
                return;
            }
            if (mb.ButtonIndex == MouseButton.Left && mb.Pressed)
            {
                _libPressPath = LibItemPath(_tree.GetItemAtPosition(mb.Position));
                _libPressPos = mb.GlobalPosition; _libDragMouse = mb.GlobalPosition;
                return;   // the Tree selects the row (CellSelected → BeginPlace arms it + preview)
            }
            if (mb.ButtonIndex == MouseButton.Left && !mb.Pressed)
            {
                if (_libDragging) { _tree.AcceptEvent(); _libDragMouse = mb.GlobalPosition; LibDrop(); }
                _libPressPath = null;
                return;
            }
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                _tree.AcceptEvent();
                if (_libDragging) { LibEndDrag(true); _status.Text = "drag cancelled"; return; }
                string p = LibItemPath(_tree.GetItemAtPosition(mb.Position));
                if (p != null) LibShowMenu(p, mb.GlobalPosition);
                return;
            }
        }
        else if (ev is InputEventMouseMotion mm)
        {
            if (_libPressPath == null || (mm.ButtonMask & MouseButtonMask.Left) == 0) return;
            _libDragMouse = mm.GlobalPosition;
            if (!_libDragging && (_libDragMouse - _libPressPos).Length() >= LibDragStartPx && !_tree.GetGlobalRect().HasPoint(_libDragMouse))
                LibBeginDrag(_libPressPath);
            if (_libDragging) _tree.AcceptEvent();
        }
        else if (ev is InputEventKey k && k.Pressed && KB("edit.escape", k) && _libDragging)
        {
            _tree.AcceptEvent();
            LibEndDrag(true);
            _status.Text = "drag cancelled";
        }
        else if (ev is InputEventKey rk && LibHandleRotateKey(_tree, rk)) { }
    }

    void LibBeginDrag(string p)
    {
        if (CoopViewOnly) { _libPressPath = null; CoopViewOnlyFlash("Placing prefabs is off: you are view-only."); return; }
        _libDragCustom = p.StartsWith("custom:");
        if (_libDragCustom)
        {
            CancelPlace();   // the custom group replaces the prefab ghost (never show both)
            if (!(_customMode && _customGroupFile == p.Substring(7)))
            {
                LibDisarmCustom();
                if (!LoadCustomGroup(p.Substring(7))) { _libPressPath = null; return; }
                _customMode = true;
            }
        }
        else
        {
            if (_placePath != p || _placeGo == null) BeginPlace(p);
            if (_placeGo == null) { _libPressPath = null; return; }
        }
        _libDragging = true;
        _status.Text = $"Drag {System.IO.Path.GetFileName(_libDragCustom ? p.Substring(7) : p)} into the view — release places, Esc / RMB cancel";
        GD.Print($"[library] drag start {p}");
    }

    // cancel = Esc / RMB: also disarm placement; a drop over a window just ends the drag (the click's arming stays)
    void LibEndDrag(bool cancel)
    {
        if (!_libDragging) { _libPressPath = null; return; }
        _libDragging = false; _libPressPath = null;
        if (cancel) { if (_libDragCustom) _customMode = false; else CancelPlace(); GD.Print("[library] drag cancelled"); }
    }

    void LibDrop()
    {
        string p = _libPressPath;
        bool custom = _libDragCustom;
        var at = ToMainView(LibDragSource(), _libDragMouse);   // TornWindows.cs: the library may be in its own OS window
        _libDragging = false; _libPressPath = null;
        if (p == null) return;
        if (LibOverUi(at)) { _status.Text = "dropped on a window — nothing placed"; GD.Print("[library] drop over UI, nothing placed"); return; }
        var o = _cam.ProjectRayOrigin(at); var d = _cam.ProjectRayNormal(at);
        if (!LibRayHit(o, d, out var hit)) { _status.Text = "nothing under the cursor"; return; }
        if (custom) { LibPlaceCustom(p.Substring(7), hit); _customMode = false; }
        else { LibPlaceAtPoint(p, hit); CancelPlace(); }
    }

    // Ghost follows the drag position (UpdateGhost / UpdateCustomGhost use the OS cursor and terrain only).
    void LibDragGhost()
    {
        if (_libDragCustom ? !_customMode : _placePath == null) { _libDragging = false; _libPressPath = null; return; }   // Esc handled elsewhere disarmed it
        var dm = ToMainView(LibDragSource(), _libDragMouse);   // TornWindows.cs
        bool show = !LibOverUi(dm);
        Vector3 hit = default;
        if (show) { var o = _cam.ProjectRayOrigin(dm); var d = _cam.ProjectRayNormal(dm); show = LibRayHit(o, d, out hit); }
        if (_libDragCustom)
        {
            if (_customGhost == null) return;
            if (show) { _customGhost.GlobalTransform = CustomGroupXf(hit.X, hit.Z); CustomGhostAfterMove(_customGhost); }
            _customGhost.Visible = show;
            return;
        }
        if (_ghostNode == null) return;
        if (show)
        {
            var xf = new GTransform(Basis.FromEuler(Vector3.Up * (_yaw + Mathf.DegToRad(_placeYawOffset))), hit);
            ApplyPlacementSnap(ref xf, hit);
            _ghostNode.GlobalTransform = xf;
        }
        _ghostNode.Visible = show;
    }

    // A visible window / button (mouse_filter Stop) under the point.
    bool LibOverUi(Vector2 p)
    {
        if (TornCovers(p)) return true;   // TornWindows.cs
        bool Hit(Node n, int depth)
        {
            foreach (var ch in n.GetChildren())
            {
                if (ch is not Control c || !c.Visible) continue;
                if (c.MouseFilter == Control.MouseFilterEnum.Stop && c.GetGlobalRect().HasPoint(p)) return true;
                if (depth < 4 && Hit(c, depth + 1)) return true;
            }
            return false;
        }
        foreach (var layer in FindChildren("*", "CanvasLayer", true, false))
            if (layer is CanvasLayer cl && cl.Visible && Hit(cl, 0)) return true;
        return false;
    }

    // Camera ray onto terrain or the visible triangles of placed prefabs (nearest wins); trigger volumes and hidden prefabs ignored.
    bool LibRayHit(Vector3 o, Vector3 d, out Vector3 hit)
    {
        float best = float.MaxValue; hit = default;
        if (RayTerrain(o, d, out var th)) { best = (th - o).Length(); hit = th; }
        const float R = 400f;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            if (_hiddenByFilter.Contains(ins) || SelBlocked(ins) || IsTriggerVolume(PathOf(ins))) continue;
            var pp = ins.Node.GlobalPosition;
            float tp = (pp - o).Dot(d);
            if (tp < -R || tp > best + R || (o + d * tp - pp).Length() > R) continue;
            if (!InstanceAabb(ins, out var bb) || !RayAabb(o, d, bb, out float t) || Mathf.Max(t, 0f) >= best) continue;
            if (PickRefine(ins, o, d, ref t) && t < best) { best = t; hit = o + d * t; }
        }
        return best < float.MaxValue;
    }

    Vector2 LibViewCentre() => GetViewport().GetVisibleRect().Size * 0.5f;

    // Double-click / menu: place where the camera looks (screen-centre raycast).
    void LibPlaceAtView(string p)
    {
        if (_cam == null || world == null || string.IsNullOrEmpty(p)) return;
        if (CoopViewOnly) { CoopViewOnlyFlash("Placing prefabs is off: you are view-only."); return; }
        var c = LibViewCentre();
        var o = _cam.ProjectRayOrigin(c); var d = _cam.ProjectRayNormal(c);
        if (!LibRayHit(o, d, out var hit)) { _status.Text = "nothing under the view centre — look at the ground"; GD.Print("[library] view-centre ray hit nothing"); return; }
        if (p.StartsWith("custom:"))
        {
            CancelPlace();   // placing a custom group must not leave an armed prefab ghost behind
            LibPlaceCustom(p.Substring(7), hit);
            LibDisarmCustom();
        }
        else
        {
            LibDisarmCustom();   // placing a prefab / imported model must not leave the custom ghost behind
            LibPlaceAtPoint(p, hit);
            CancelPlace();
        }
    }

    void LibPlaceCustom(string file, Vector3 hit)
    {
        if (_customGroupFile != file && !LoadCustomGroup(file)) return;
        int n = PlaceCustomGroup(hit.X, hit.Z);
        _status.Text = $"placed custom prefab {System.IO.Path.GetFileName(file)} ({n} prefabs)";
        GD.Print($"[library] custom {file} placed n={n} at ({hit.X:F1},{hit.Z:F1})");
    }

    // PlaceAt for a world point: PlaceAt itself runs (same snap / socket / volume / terrain-stamp rules) with its terrain ray
    // replaced by this point (PlaceRay); the result is selected.
    Vector3? _libHit;
    bool PlaceRay(Vector3 o, Vector3 d, out Vector3 hit)
    {
        if (_libHit is Vector3 h) { hit = h; return true; }
        return PlaceSurfaceRay(o, d, out hit);   // PlaceOnPrefabs.cs: monuments / prefabs too
    }

    Inst LibPlaceAtPoint(string path, Vector3 hit)
    {
        var go = bundles?.ResolveGameObject(path);
        if (go == null) { _status.Text = "cannot resolve: " + System.IO.Path.GetFileName(path); return null; }
        string prevPath = _placePath; var prevGo = _placeGo; float prevYaw = _placeYawOffset;
        if (!string.Equals(prevPath, path, StringComparison.OrdinalIgnoreCase)) _placeYawOffset = 0f;
        _placePath = path; _placeGo = go; _libHit = hit;
        int before = instances.Count;
        try { PlaceAt(LibViewCentre()); }
        finally { _placePath = prevPath; _placeGo = prevGo; _placeYawOffset = prevYaw; _libHit = null; }
        var placed = instances.Count > before ? instances[instances.Count - 1] : null;
        if (placed == null) return null;
        RecordRecentPrefab(path);
        DeselectPath(); Select(placed);
        var o = placed.Node.GlobalPosition;
        _status.Text = $"placed {System.IO.Path.GetFileName(path)} at ({o.X:F0},{o.Y:F0},{-o.Z:F0}) — Ctrl+Z undoes";
        GD.Print($"[library] PLACED {path} at ({o.X:F1},{o.Y:F1},{o.Z:F1})");
        return placed;
    }

    // ---- context menu ----
    void LibShowMenu(string p, Vector2 at)
    {
        if (_libMenu == null)
        {
            _libMenu = new PopupMenu { Name = "LibraryMenu" };
            _libMenu.IdPressed += id => LibMenuAction((int)id, _libMenuPath);
            _uiLayer.AddChild(_libMenu);
        }
        _libMenuPath = p;
        _libMenu.Clear();
        bool custom = p.StartsWith("custom:");
        int placed = custom ? 0 : instances.Count(i => InstAlive(i) && i.Node.IsInsideTree() && string.Equals(PathOf(i), p, System.StringComparison.OrdinalIgnoreCase));
        _libMenu.AddItem("Place at View Centre   (double-click)", 0);
        _libMenu.AddItem($"Go to Placed Instance ({placed} on map; again = next)", 1);
        _libMenu.AddItem("Select All Placed", 2);
        _libMenu.AddSeparator();
        _libMenu.AddItem("Copy Path", 3);
        if (custom) _libMenu.AddItem("Publish Online…", 10);   // OnlinePrefabsUi.cs
        _libMenu.SetItemDisabled(_libMenu.GetItemIndex(1), placed == 0);
        _libMenu.SetItemDisabled(_libMenu.GetItemIndex(2), placed == 0);
        if (TornPopup(_libMenu, _tree, at)) return;   // TornWindows.cs: library in its own OS window
        _libMenu.Position = new Vector2I((int)at.X, (int)at.Y);
        _libMenu.Popup();
    }

    void LibMenuAction(int id, string p)
    {
        if (string.IsNullOrEmpty(p)) return;
        switch (id)
        {
            case 0: LibPlaceAtView(p); break;
            case 1:
                if (GoToPrefabInstance(p)) { CancelPlace(); _customMode = false; }
                else _status.Text = $"no {System.IO.Path.GetFileName(p)} placed on this map";
                break;
            case 2:
                CancelPlace(); _customMode = false;
                SelectInstancesOfPath(p); FocusSelected();
                _status.Text = $"selected {_selection.Count} × {System.IO.Path.GetFileName(p)}";
                break;
            case 3: DisplayServer.ClipboardSet(p.StartsWith("custom:") ? p.Substring(7) : p); _status.Text = "path copied"; break;
            case 10: OnlinePrefabsPublishFile(p.Substring(7)); break;
        }
    }
}
