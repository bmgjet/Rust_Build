using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RustBuild;

// Top-right navigation: the grid readout follows the CAMERA (not the pointer); clicking it opens "Go To Grid"
// (type a cell like A20 → the camera flies there); clicking the compass position opens Go To Coordinate prefilled with the
// camera position; the Controls window links to Preferences ▸ Keybindings. Also DdsLoad: block-compressed textures whose
// size is not a multiple of 4 (tiny mips, 8×2 ramps) go straight into the Image instead of through the DDS loader, which
// warned "DDS height '2' is not divisible by 4" for each (the pixels are the same either way).
public partial class Main
{
    PanelContainer _gridGoPanel; LineEdit _gridGoEdit; Label _gridGoMsg;
    CheckBox _gotoAltOn; SpinBox _gotoAlt;
    bool _compassHooked;
    public static int DdsDirectCount;

    string CamGridCell() => _cam == null ? "" : GridCell(_cam.GlobalPosition.X, _cam.GlobalPosition.Z);

    // UiPolish.SetPointerReadout: the grid label is made clickable once; the compass gets its click the same moment.
    void NavHookLabels()
    {
        if (_gridLabel != null && _gridLabel.MouseFilter != Control.MouseFilterEnum.Stop)
        {
            _gridLabel.MouseFilter = Control.MouseFilterEnum.Stop;
            _gridLabel.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            _gridLabel.TooltipText = "Map grid cell of the camera. Click to go to a grid cell (e.g. A20).";
            _gridLabel.GuiInput += ev => { if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left) { OpenGridGoto(); _gridLabel.AcceptEvent(); } };
        }
        if (!_compassHooked && _compass != null)
        {
            _compassHooked = true;
            _compass.MouseFilter = Control.MouseFilterEnum.Stop;
            _compass.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            _compass.TooltipText = "Heading and camera position. Click to open Go To Coordinate.";
            _compass.GuiInput += ev => { if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left) { OpenGotoAtCamera(); _compass.AcceptEvent(); } };
        }
    }

    // ---------- Go To Coordinate from the compass ----------
    // The panel works in game coordinates (Unity: z = −editor z); the camera's own height is filled in and ticked.
    public void OpenGotoAtCamera()
    {
        if (_gotoPanel == null) BuildGoToPanel();
        if (_cam != null)
        {
            var p = _cam.GlobalPosition;
            _gotoX.Value = Mathf.Round(p.X); _gotoZ.Value = Mathf.Round(-p.Z);
            if (_gotoAlt != null) { _gotoAlt.Value = Mathf.Round(p.Y); _gotoAltOn.ButtonPressed = true; }
        }
        _gotoPanel.Visible = true;
        _gotoPanel.MoveToFront();
        GD.Print($"[goto] opened at camera x={_gotoX.Value} z={_gotoZ.Value} y={_gotoAlt?.Value}");
    }

    // Main.BuildGoToPanel hook: optional height row + where the numbers come from.
    void GotoExtras(VBoxContainer box)
    {
        var hy = new HBoxContainer();
        _gotoAltOn = new CheckBox { Text = "Height", FocusMode = Control.FocusModeEnum.None, TooltipText = "Off: 120 m above the ground. On: this height above sea level." };
        _gotoAlt = new SpinBox { MinValue = -500, MaxValue = 5000, Step = 1, Value = 120, CustomMinimumSize = new Vector2(140, 0), Editable = false };
        _gotoAltOn.Toggled += on => _gotoAlt.Editable = on;
        hy.AddChild(_gotoAltOn); hy.AddChild(_gotoAlt);
        box.AddChild(hy);
        box.AddChild(new Label { Text = "Game coordinates (map centre 0, 0), the same numbers as the Inspector and the position read-outs.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(1, 1, 1, 0.7f) });
    }

    float? GotoAlt() => _gotoAltOn != null && _gotoAltOn.ButtonPressed ? (float)_gotoAlt.Value : null;

    // ---------- Go To Grid ----------
    // Column letters A..Z, AA.. (west → east) and row number (north → south), the same names as the map grid / Render Map.
    // Returns the cell centre in editor coordinates, or an error message.
    bool ParseGridCell(string text, out Vector2 centre, out string err)
    {
        centre = default; err = "";
        if (_heightSize <= 0) { err = "No map is open."; return false; }
        int cells = GameGridCells(_heightSize);
        string last = RmGridName(cells - 1, cells - 1);
        var m = Regex.Match(text ?? "", @"^\s*([A-Za-z]{1,3})\s*-?\s*(\d{1,4})\s*$");
        if (!m.Success) { err = $"Type a grid cell like A0 or {last}."; return false; }
        int col = 0;
        foreach (char c in m.Groups[1].Value.ToUpperInvariant()) col = col * 26 + (c - 'A' + 1);
        col -= 1;
        int row = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (col >= cells || row >= cells) { err = $"{m.Groups[1].Value.ToUpperInvariant()}{row} is off this map (A0 to {last})."; return false; }
        float cell = GameGridCellM(_heightSize), half = _heightSize * 0.5f;
        centre = new Vector2(-half + (col + 0.5f) * cell, -half + (row + 0.5f) * cell);
        return true;
    }

    // Camera south of the cell centre looking north and down, high enough to see the whole cell.
    void FlyToGridCell(Vector2 c)
    {
        if (_cam == null) return;
        float cell = GameGridCellM(_heightSize);
        float ground = Mathf.Max(SampleTerrain(c.X, c.Y), 0f);
        var target = new Vector3(c.X, ground, c.Y);
        var eye = target + new Vector3(0f, cell * 0.8f, cell * 0.4f);   // still inside the cell, so the readout names it
        eye.Y = Mathf.Max(eye.Y, Mathf.Max(SampleTerrain(eye.X, eye.Z), 0f) + 25f);
        var fwd = (target - eye).Normalized();
        _yaw = 0f;
        _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        _moveSpeed = Mathf.Clamp(cell * 0.4f, 15f, 400f);
        GD.Print($"[goto] grid {CamGridCell()} centre=({c.X:F0},{c.Y:F0}) eye={eye}");
    }

    public void OpenGridGoto()
    {
        if (_gridGoPanel == null || !GodotObject.IsInstanceValid(_gridGoPanel))
        {
            _gridGoPanel = new PanelContainer { Name = "GridGoPanel", Visible = false };
            var vb = new VBoxContainer();
            vb.AddThemeConstantOverride("separation", 6);
            vb.AddChild(new Label { Text = "Grid cell (column letter + row number, e.g. A20):" });
            var hb = new HBoxContainer();
            _gridGoEdit = new LineEdit { PlaceholderText = "A20", CustomMinimumSize = new Vector2(120, 0), MaxLength = 8 };
            var go = new Button { Text = "Go", FocusMode = Control.FocusModeEnum.None };
            hb.AddChild(_gridGoEdit); hb.AddChild(go);
            vb.AddChild(hb);
            _gridGoMsg = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(280, 0) };
            _gridGoMsg.AddThemeColorOverride("font_color", new Color(1f, 0.6f, 0.5f));
            vb.AddChild(_gridGoMsg);
            _gridGoPanel.AddChild(vb);
            MakeFloating(_gridGoPanel, "Go To Grid", 300, 0);
            go.Pressed += () => GridGotoSubmit(_gridGoEdit.Text);
            _gridGoEdit.TextSubmitted += t => GridGotoSubmit(t);
            var vs = GetViewport().GetVisibleRect().Size;
            if (_gridGoPanel.Position == Vector2.Zero) _gridGoPanel.Position = new Vector2(vs.X - 340, 40);
        }
        _gridGoEdit.Text = CamGridCell();
        _gridGoMsg.Text = "";
        _gridGoPanel.Visible = true;
        _gridGoPanel.MoveToFront();
        _gridGoEdit.GrabFocus();
        _gridGoEdit.SelectAll();
    }

    // Enter / Go: a valid cell flies the camera there and closes the window; otherwise the window says why.
    string GridGotoSubmit(string text)
    {
        if (!ParseGridCell(text, out var c, out var err)) { if (_gridGoMsg != null) _gridGoMsg.Text = err; return err; }
        FlyToGridCell(c);
        if (_gridGoPanel != null) { _gridGoMsg.Text = ""; _gridGoPanel.Visible = false; _gridGoEdit.ReleaseFocus(); }
        return "";
    }

    // ---------- Controls window → Keybindings ----------
    // Main.BuildKeysPanel hook: a button row above the reference text.
    Control KeysPanelBody(RichTextLabel rt)
    {
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 6);
        var hb = new HBoxContainer();
        var b = new Button { Text = "Change key bindings…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Preferences ▸ Keybindings" };
        b.Pressed += OpenKeybindSettings;
        hb.AddChild(b);
        vb.AddChild(hb);
        rt.CustomMinimumSize = new Vector2(rt.CustomMinimumSize.X, Mathf.Max(200f, rt.CustomMinimumSize.Y - 38f));
        rt.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        vb.AddChild(rt);
        return vb;
    }

    public void OpenKeybindSettings()
    {
        if (_prefsPanel != null && _prefsPanel.Visible && SettingsTabName() == "Keybindings") { _prefsPanel.MoveToFront(); return; }
        OpenSettings("Keybindings");
    }

    // ---------- tiny block-compressed textures ----------
    // Reads the header DdsBuilder wrote; sizes that are multiples of 4 still go through Godot's DDS loader.
    static Error DdsLoad(Image img, byte[] dds)
    {
        var e = DdsLoadRaw(img, dds);
        if (e == Error.Ok && DdsCpuDecode && img.IsCompressed())   // GpuChoice.cs: drivers that draw block-compressed textures as noise
        {
            bool mips = img.HasMipmaps();
            if (img.Decompress() != Error.Ok) return e;
            if (mips && !img.HasMipmaps()) img.GenerateMipmaps();
        }
        return e;
    }

    static Error DdsLoadRaw(Image img, byte[] dds)
    {
        if (dds == null || dds.Length < 128) return Error.InvalidData;
        int h = BitConverter.ToInt32(dds, 12), w = BitConverter.ToInt32(dds, 16), mips = Math.Max(1, BitConverter.ToInt32(dds, 28));
        if ((w & 3) == 0 && (h & 3) == 0) return img.LoadDdsFromBuffer(dds);
        string cc = System.Text.Encoding.ASCII.GetString(dds, 84, 4);
        int off = 128;
        Image.Format fmt;
        if (cc == "DX10")
        {
            if (dds.Length < 148) return Error.InvalidData;
            off = 148;
            uint dxgi = BitConverter.ToUInt32(dds, 128);
            if (dxgi == 80) fmt = Image.Format.RgtcR; else if (dxgi == 83) fmt = Image.Format.RgtcRg;
            else if (dxgi == 95) fmt = Image.Format.BptcRgbfu; else if (dxgi == 98) fmt = Image.Format.BptcRgba;
            else return img.LoadDdsFromBuffer(dds);
        }
        else if (cc == "DXT1") fmt = Image.Format.Dxt1; else if (cc == "DXT3") fmt = Image.Format.Dxt3; else if (cc == "DXT5") fmt = Image.Format.Dxt5;
        else return img.LoadDdsFromBuffer(dds);
        int bs = fmt == Image.Format.Dxt1 || fmt == Image.Format.RgtcR ? 8 : 16;
        long top = BcLevelBytes(w, h, bs), full = 0;
        int lw = w, lh = h;
        while (true) { full += BcLevelBytes(lw, lh, bs); if (lw == 1 && lh == 1) break; lw = Math.Max(1, lw >> 1); lh = Math.Max(1, lh >> 1); }
        long have = dds.Length - off;
        bool useMips = mips > 1 && have >= full;
        long n = useMips ? full : top;
        if (have < n) return Error.InvalidData;
        var data = new byte[n];
        Buffer.BlockCopy(dds, off, data, 0, (int)n);
        img.SetData(w, h, useMips, fmt, data);
        System.Threading.Interlocked.Increment(ref DdsDirectCount);
        return img.IsEmpty() ? Error.InvalidData : Error.Ok;
    }

    static long BcLevelBytes(int w, int h, int bs) => (long)((w + 3) / 4) * ((h + 3) / 4) * bs;
}
