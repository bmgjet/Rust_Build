using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Dungeon Generator window rows for the sewer extras (ladder entrances, big rooms, buildable rooms, trigger volumes).
public partial class Main
{
    SpinBox _dgLad, _dgLevels, _dgBig, _dgBld, _dgBldW, _dgBldL, _dgBldH;
    OptionButton _dgBigType, _dgMat;
    CheckBox _dgFit, _dgTrig;
    readonly List<Control> _dgSewerRows = new();

    void DgExtrasRows(System.Func<string, Control, string, Control> row, System.Func<double, double, double, string, SpinBox> spin)
    {
        void R(string l, Control c, string tip) { _dgSewerRows.Add(row(l, c, tip)); _dgSewerRows.Add(c); }
        _dgLad = spin(0, 16, 1, ""); R("Ladder entrances", _dgLad, "Ladder shafts (the game's high sewer ladder) from the sewer up to the ground. The ground around each one is levelled to the manhole and opened under it.");
        _dgFit = new CheckBox { Text = "Set the depth so the ladders reach the ground", FocusMode = Control.FocusModeEnum.None };
        R("Depth", _dgFit, "On: the sewer floor is placed so the lowest ladder entrance comes out exactly at ground level (the Height setting is not used). The ground at the other entrances is levelled to them.");
        _dgLevels = spin(0, 10, 1, ""); DgLevelsSuffix(0);
        R("Depth below ground", _dgLevels, "Ramp levels between the sewer and its ladder entrances. 0: the ladders sit in the tunnels and the floor is 8.9 m below the manholes. Each level adds a 15 m sloping tunnel that climbs 6 m, so the sewer lies 6 m deeper; the entrances then branch off at the edge of the sewer and climb up to their ladders. Large big rooms need at least 1 level.");
        var bigRow = new HBoxContainer();
        _dgBig = spin(0, 20, 1, ""); _dgBig.CustomMinimumSize = new Vector2(80, 0); bigRow.AddChild(_dgBig);
        _dgBigType = new OptionButton { FocusMode = Control.FocusModeEnum.None }; foreach (var n in DgBigRoomTypes) _dgBigType.AddItem(n); bigRow.AddChild(_dgBigType);
        R("Big rooms", bigRow, "The game's big sewer rooms joined into the tunnels. Small: 15 × 40 m, 6 m high. Large: 24 × 42 m, 12 m high with an upper walkway (needs about 13 m of ground above the sewer floor: set Depth below ground to 1 level or more).");
        _dgBld = spin(0, 20, 1, ""); R("Buildable rooms", _dgBld, "Rooms made of cubes with a doorway into the sewer. Their floor is buildable ground, so players can build bases in them.");
        var szRow = new HBoxContainer();
        _dgBldW = spin(1, 8, 1, ""); _dgBldL = spin(1, 8, 1, ""); _dgBldW.CustomMinimumSize = _dgBldL.CustomMinimumSize = new Vector2(70, 0);
        szRow.AddChild(_dgBldW); szRow.AddChild(new Label { Text = "×" }); szRow.AddChild(_dgBldL);
        _dgBldH = spin(3.5, 30, 0.5, "m"); _dgBldH.CustomMinimumSize = new Vector2(90, 0); szRow.AddChild(new Label { Text = " high" }); szRow.AddChild(_dgBldH);
        R("Room size (cells)", szRow, "Buildable room floor in 6 m cells and the height from floor to ceiling.");
        _dgMat = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _dgMat.AddItem("Concrete"); foreach (var p in PngPalette) _dgMat.AddItem(p.name);
        R("Room walls", _dgMat, "Cube used for the buildable rooms' floor, walls and ceiling.");
        _dgTrig = new CheckBox { Text = "Add terrain and water trigger volumes", FocusMode = Control.FocusModeEnum.None };
        R("Server", _dgTrig, "Covers the whole sewer and its rooms with terrain_trigger_noenv and water_trigger_noenv volumes, so on a server players are not kicked for being inside the terrain and the tunnels never fill with water, even under the sea.");
        foreach (var sp in new[] { _dgLad, _dgLevels, _dgBig, _dgBld, _dgBldW, _dgBldL, _dgBldH }) sp.ValueChanged += _ => DgFromUi();
        _dgBigType.ItemSelected += _ => DgFromUi(); _dgMat.ItemSelected += _ => DgFromUi();
        _dgFit.Toggled += _ => DgFromUi(); _dgTrig.Toggled += _ => DgFromUi();
    }

    void DgExtrasLoad(ConfigFile cf)
    {
        int I(string k, int d) => (int)(long)cf.GetValue("dungeon", k, (long)d);
        _dg.Ladders = I("ladders", 2); _dg.FitDepth = I("fitdepth", 1) != 0; _dg.Levels = System.Math.Clamp(I("levels", 1), 0, 10); _dg.BigRooms = I("bigrooms", 0); _dg.BigRoomType = System.Math.Clamp(I("bigtype", 0), 0, 2);
        _dg.BuildRooms = I("buildrooms", 0); _dg.BuildW = I("buildw", 2); _dg.BuildL = I("buildl", 3); _dg.BuildH = (float)(double)cf.GetValue("dungeon", "buildh", 4.0);
        _dg.RoomMat = System.Math.Clamp(I("roommat", 0), 0, PngPalette.Length); _dg.Triggers = I("triggers", 1) != 0;
    }

    void DgExtrasSave(ConfigFile cf)
    {
        void S(string k, Variant v) => cf.SetValue("dungeon", k, v);
        S("ladders", _dg.Ladders); S("fitdepth", _dg.FitDepth ? 1 : 0); S("levels", _dg.Levels); S("bigrooms", _dg.BigRooms); S("bigtype", _dg.BigRoomType);
        S("buildrooms", _dg.BuildRooms); S("buildw", _dg.BuildW); S("buildl", _dg.BuildL); S("buildh", _dg.BuildH); S("roommat", _dg.RoomMat); S("triggers", _dg.Triggers ? 1 : 0);
    }

    void DgExtrasToUi()
    {
        if (_dgLad == null) return;
        _dgLad.Value = _dg.Ladders; _dgFit.ButtonPressed = _dg.FitDepth; _dgLevels.SetValueNoSignal(_dg.Levels); DgLevelsSuffix(_dg.Levels); _dgBig.Value = _dg.BigRooms; _dgBigType.Selected = _dg.BigRoomType;
        _dgBld.Value = _dg.BuildRooms; _dgBldW.Value = _dg.BuildW; _dgBldL.Value = _dg.BuildL; _dgBldH.Value = _dg.BuildH; _dgMat.Selected = _dg.RoomMat; _dgTrig.ButtonPressed = _dg.Triggers;
    }

    void DgExtrasFromUi()
    {
        if (_dgLad == null) return;
        _dg.Ladders = (int)_dgLad.Value; _dg.FitDepth = _dgFit.ButtonPressed; _dg.Levels = (int)_dgLevels.Value; DgLevelsSuffix(_dg.Levels); _dg.BigRooms = (int)_dgBig.Value; _dg.BigRoomType = _dgBigType.Selected;
        _dg.BuildRooms = (int)_dgBld.Value; _dg.BuildW = (int)_dgBldW.Value; _dg.BuildL = (int)_dgBldL.Value; _dg.BuildH = (float)_dgBldH.Value; _dg.RoomMat = _dgMat.Selected; _dg.Triggers = _dgTrig.ButtonPressed;
    }

    void DgLevelsSuffix(int n) { if (_dgLevels != null) _dgLevels.Suffix = n == 1 ? "level" : "levels"; if (_dgLevels != null) _dgLevels.TooltipText = $"Sewer floor {DgDiscY + DgRampRise * n:0.0} m below the entrances."; }

    void DgExtrasVisible(bool sewer)
    {
        foreach (var c in _dgSewerRows) c.Visible = sewer;
        bool auto = sewer && _dg.Ladders > 0 && _dg.FitDepth;
        if (_dgY != null) { _dgY.Editable = !auto; _dgY.TooltipText = auto ? "Set by the ladder entrances (Depth)." : "Floor height of the dungeon."; }
    }

    // preview: rooms (blue big, green buildable) and ladder shafts (yellow)
    void DgPreviewExtras(DgLayout L, Vector3 o, float sp, System.Action<Vector3, Vector3, Vector3, Vector3, Color> quad)
    {
        float h = sp * 0.45f;
        foreach (var r in L.Rooms)
        {
            var col = r.Def >= 0 ? new Color(0.3f, 0.55f, 1f, 0.6f) : new Color(0.3f, 1f, 0.5f, 0.6f);
            foreach (var c in r.Cells)
            {
                var p = o + new Vector3(c.Item1, 0, c.Item2) * sp;
                quad(p + new Vector3(-h, 0, -h), p + new Vector3(-h, 0, h), p + new Vector3(h, 0, h), p + new Vector3(h, 0, -h), col);
            }
        }
        foreach (var l in L.Ladders)
        {
            var p = new Vector3(l.Shaft.X, o.Y, l.Shaft.Z); float q = 1.6f;
            quad(p + new Vector3(-q, 0, -q), p + new Vector3(-q, 0, q), p + new Vector3(q, 0, q), p + new Vector3(q, 0, -q), new Color(1f, 0.95f, 0.2f, 0.95f));
        }
        DgPreviewStubs(L, o, quad);
    }
}
