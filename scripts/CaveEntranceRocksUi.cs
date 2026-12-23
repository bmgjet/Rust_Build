using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Cave Generator window, part 2: "Rocks around the entrances" and the exposure check (list of spots with Go to,
// Raise Terrain, Rebuild Deeper, markers in the view).
public partial class Main
{
    CheckBox _cvRocksChk;
    SpinBox _cvCover;
    Label _cvExpStatus;
    VBoxContainer _cvExpList;
    ScrollContainer _cvExpScroll;
    Button _cvFixAll, _cvDeeper;
    bool _cvChecking;

    void CaveEntranceRocksUi(Container vb)
    {
        _cvRocksChk = new CheckBox { Text = "Rocks around the entrances", FocusMode = Control.FocusModeEnum.None, TooltipText = "Ring each sinkhole with the rock formations the game's own cave monuments use there, so the edge of the terrain hole can't show gaps" };
        vb.AddChild(_cvRocksChk);
        _cvRocksChk.Toggled += _ => CvFromUi();
    }

    void CaveEntranceRocksExposureUi(VBoxContainer vb)
    {
        vb.AddChild(new HSeparator());
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
        var chk = new Button { Text = "Check Exposure", FocusMode = Control.FocusModeEnum.None, TooltipText = "Test every cave piece on the map against the terrain: ceiling out of the ground, too little ground over it, or a terrain hole a player could fall through. Runs after every build." };
        chk.Pressed += () => _ = CaveEntranceRocksRunCheck();
        row.AddChild(chk);
        row.AddChild(new Label { Text = "Min. ground above", TooltipText = "Less ground than this over a cave piece is reported" });
        _cvCover = new SpinBox { MinValue = 0, MaxValue = 20, Step = 0.5, Suffix = "m", CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true, TooltipText = "Less ground than this over a cave piece is reported" };
        _cvCover.ValueChanged += _ => CvFromUi();
        row.AddChild(_cvCover);
        var clr = new Button { Text = "Clear Markers", FocusMode = Control.FocusModeEnum.None };
        clr.Pressed += () => { _cvSpots = new(); CvClearSpots(); CaveEntranceRocksShowSpots(); _cvExpStatus.Text = ""; };
        row.AddChild(clr);
        vb.AddChild(row);
        _cvExpStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        vb.AddChild(_cvExpStatus);
        _cvExpScroll = new ScrollContainer { CustomMinimumSize = new Vector2(400, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, Visible = false };
        _cvExpList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _cvExpScroll.AddChild(_cvExpList);
        vb.AddChild(_cvExpScroll);
        var fixRow = new HBoxContainer(); fixRow.AddThemeConstantOverride("separation", 6);
        _cvFixAll = new Button { Text = "Raise Terrain at All", FocusMode = Control.FocusModeEnum.None, Visible = false, TooltipText = "Raise the ground over every spot to the minimum above the cave and close terrain holes there (one undo step)" };
        _cvFixAll.Pressed += () => { var r = CvRaiseTerrain(_cvSpots, _cv.MinCover); _ = CaveEntranceRocksRunCheck(char.ToUpper(r[0]) + r[1..] + ". "); };
        fixRow.AddChild(_cvFixAll);
        _cvDeeper = new Button { Text = "Rebuild Deeper", FocusMode = Control.FocusModeEnum.None, Visible = false, TooltipText = "Undo the cave just built and build it again lower by what the worst spot needs (same seed and settings)" };
        _cvDeeper.Pressed += async () =>
        {
            if (_cvBuilding) return;
            _cvBuilding = true;
            try { var r = await CvRebuildDeeper(_cv.MinCover, true); _cvStatus.Text = char.ToUpper(r[0]) + r[1..]; } finally { _cvBuilding = false; }
            await CaveEntranceRocksRunCheck();
        };
        fixRow.AddChild(_cvDeeper);
        vb.AddChild(fixRow);
        _cvWin.VisibilityChanged += () => { if (!_cvWin.Visible) CvClearSpots(); else if (_cvSpots.Count > 0) CvDrawSpots(); };
    }

    void CaveEntranceRocksToUi() { if (_cvRocksChk == null) return; _cvRocksChk.ButtonPressed = _cv.Rocks; _cvCover.Value = _cv.MinCover; }
    void CaveEntranceRocksFromUi() { if (_cvRocksChk == null) return; _cv.Rocks = _cvRocksChk.ButtonPressed; _cv.MinCover = (float)_cvCover.Value; }

    // "No exposed spots" is about the map as it was then: gone after an undo or on another map
    string _cvExpFor = "";
    void CaveEntranceRocksStale() { if (_cvExpFor.Length > 0 && !_cvChecking && !_cvBuilding && _cvExpFor != $"{_undoTop}|{MapFile}") { _cvExpFor = ""; _cvExpStatus.Text = ""; } }

    async Task CaveEntranceRocksRunCheck(string prefix = "")
    {
        if (_cvChecking) return;
        _cvChecking = true;
        try
        {
            if (_cvExpStatus != null) _cvExpStatus.Text = prefix + "Checking…";
            CvClearPreview();
            var spots = await CvCheckExposure(_cv.MinCover, _cvWin != null);
            CaveEntranceRocksShowSpots(prefix);
        }
        finally { _cvChecking = false; }
    }

    void CaveEntranceRocksShowSpots(string prefix = "")
    {
        if (_cvExpList == null) return;
        foreach (var c in _cvExpList.GetChildren()) c.QueueFree();
        var spots = _cvSpots;
        int pieces = instances.Count(i => InstAlive(i) && (InstPath(i) ?? "").StartsWith(CvRoot));
        _cvExpFor = spots.Count == 0 ? $"{_undoTop}|{MapFile}" : "";
        if (spots.Count == 0)
        {
            _cvExpStatus.Text = prefix + (pieces == 0 ? "No cave pieces on the map." : $"No exposed spots: {pieces} cave pieces all have at least {_cv.MinCover:0.#} m of ground over them, and no terrain holes except the entrances.");
            _cvExpStatus.Modulate = pieces == 0 ? Colors.White : new Color(0.5f, 1f, 0.55f);
        }
        else
        {
            int falls = spots.Count(s => s.Kind != "thin");
            _cvExpStatus.Text = prefix + $"Warning: {spots.Count} exposed spot{(spots.Count == 1 ? "" : "s")}{(falls > 0 ? $" ({falls} where players can see or fall into the cave)" : "")}. Numbered markers show them in the view (red: a hole or the cave out of the ground, orange: too little ground).";
            _cvExpStatus.Modulate = new Color(1f, 0.35f, 0.3f);
            int n = 0;
            foreach (var sp in spots.Take(100))
            {
                int idx = n++;
                var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
                var l = new Label { Text = $"{idx + 1}. {CvSpotText(sp)} at ({sp.G.X:0}, {-sp.G.Z:0})", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = sp.Kind == "thin" ? new Color(1f, 0.7f, 0.35f) : new Color(1f, 0.45f, 0.4f) };
                l.AddThemeFontSizeOverride("font_size", 12);
                row.AddChild(l);
                var go = new Button { Text = "Go to", FocusMode = Control.FocusModeEnum.None };
                go.Pressed += () => CvGoToSpot(idx);
                row.AddChild(go);
                var fix = new Button { Text = "Raise Terrain", FocusMode = Control.FocusModeEnum.None, TooltipText = "Raise the ground here (and close a terrain hole) — one undo step" };
                fix.Pressed += () => { var r = CvRaiseTerrain(new[] { sp }, _cv.MinCover); _ = CaveEntranceRocksRunCheck(char.ToUpper(r[0]) + r[1..] + ". "); };
                row.AddChild(fix);
                _cvExpList.AddChild(row);
            }
        }
        _cvExpScroll.Visible = spots.Count > 0;
        _cvExpScroll.CustomMinimumSize = new Vector2(400, Mathf.Min(spots.Count, 6) * 30);
        _cvFixAll.Visible = spots.Count > 0;
        _cvDeeper.Visible = spots.Count > 0 && _cvLastSettings != null && _cvLastUndo == _undoTop;
    }

}
