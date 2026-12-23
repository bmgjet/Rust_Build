extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// rail36: Rebuild Underground Rail Network (Inspector button on monuments with a train tunnel entrance, and Tools ▸
// Generation). Runs the generator's train tunnel step (GenerateDungeonGrid, "Tunnels") on the open map through the
// Procedural Manager's StepRunner, with its own density / island settings: the old tunnel cells, stations, transitions
// and entrance links are removed first (so they don't block the new layout), and removal + new network are ONE undo step.
// Optionally the "Tunnel Entrances" step runs first (more entrances where there is room, on every island).
// Tunnel exits up to the surface rails are not rebuilt: the Rail Layout step that joins them to the rails is not rerun.
public partial class Main
{
    PanelContainer _undergroundRailRebuildWin; SpinBox _undergroundRailRebuildSeed, _undergroundRailRebuildDens, _undergroundRailRebuildDepth, _undergroundRailRebuildLen; CheckBox _undergroundRailRebuildIslands, _undergroundRailRebuildAddEnt;
    Label _undergroundRailRebuildInfo, _undergroundRailRebuildStatus; Button _undergroundRailRebuildGo; bool _undergroundRailRebuildBusy; string _undergroundRailRebuildLast = "";
    VBoxContainer _undergroundRailRebuildInspBox; Label _undergroundRailRebuildInspLbl;
    readonly Dictionary<string, bool> _undergroundRailRebuildEntCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly string[] UndergroundRailRebuildFolders = { "tunnel", "tunnel-station", "tunnel-upwards", "tunnel-transition", "tunnel-link" };
    static string UndergroundRailRebuildCfgPath => UserFile("underground_rail.cfg");

    // a prefab whose game object carries a DungeonGridInfo: tunnel entrances (entrance bunkers, trainyard, …)
    bool UndergroundRailRebuildIsEntrance(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith(TunRoot, StringComparison.OrdinalIgnoreCase)) return false;
        if (_undergroundRailRebuildEntCache.TryGetValue(path, out bool b)) return b;
        b = TunFolderOf(path) == "tunnel-entrance";
        if (!b && bundles != null) { var go = ResolveDataGo(path); b = go != null && FindMBFields(go, "DungeonGridInfo") != null; }
        _undergroundRailRebuildEntCache[path] = b;
        return b;
    }

    (int entrances, int pieces, int exits) UndergroundRailRebuildCounts()
    {
        int e = 0, p = 0, x = 0;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string path = InstPath(ins); string f = TunFolderOf(path);
            if (f != null && UndergroundRailRebuildFolders.Contains(f)) { p++; if (f == "tunnel-upwards") x++; }
            else if (UndergroundRailRebuildIsEntrance(path)) e++;
        }
        return (e, p, x);
    }

    // ---------------------------------------------------------------- inspector (hook: BuildInspector)
    void UndergroundRailRebuildRow(VBoxContainer vb)
    {
        _undergroundRailRebuildInspBox = new VBoxContainer { Name = "UndergroundRailBox", Visible = false };
        _undergroundRailRebuildInspBox.AddThemeConstantOverride("separation", 4);
        _undergroundRailRebuildInspBox.AddChild(new HSeparator());
        _undergroundRailRebuildInspLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        _undergroundRailRebuildInspBox.AddChild(_undergroundRailRebuildInspLbl);
        var b = new Button { Text = "Rebuild underground rail network…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Open the underground rail generator: a new train tunnel network joining every tunnel entrance on the map replaces the old one (one undo step)" };
        b.Pressed += () => UndergroundRailRebuildToggle(true);
        _undergroundRailRebuildInspBox.AddChild(b);
        vb.AddChild(_undergroundRailRebuildInspBox);
        var t = new Godot.Timer { WaitTime = 0.25, Autostart = true };
        t.Timeout += UndergroundRailRebuildInspTick;
        _undergroundRailRebuildInspBox.AddChild(t);
    }

    Inst _undergroundRailRebuildInspFor;
    void UndergroundRailRebuildInspTick()
    {
        if (_undergroundRailRebuildInspBox == null || !IsInstanceValid(_undergroundRailRebuildInspBox)) return;
        var ins = InstAlive(_selected) && _selection.Count <= 1 && UndergroundRailRebuildIsEntrance(InstPath(_selected)) ? _selected : null;
        _undergroundRailRebuildInspBox.Visible = ins != null;
        if (ins == null || ins == _undergroundRailRebuildInspFor) return;
        _undergroundRailRebuildInspFor = ins;
        var (e, p, _) = UndergroundRailRebuildCounts();
        _undergroundRailRebuildInspLbl.Text = $"Train tunnel entrance. The map has {e} tunnel entrance(s) and {p} underground rail piece(s).";
    }

    // ---------------------------------------------------------------- window
    public void UndergroundRailRebuildToggle(bool show)
    {
        if (_undergroundRailRebuildWin == null) UndergroundRailRebuildBuild();
        _undergroundRailRebuildWin.Visible = show || !_undergroundRailRebuildWin.Visible;
        if (_undergroundRailRebuildWin.Visible) { _undergroundRailRebuildWin.MoveToFront(); UndergroundRailRebuildRefresh(); }
    }

    void UndergroundRailRebuildBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _undergroundRailRebuildWin = new PanelContainer { Name = "UndergroundRail", Position = new Vector2(140, 150), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        vb.AddChild(new Label { Text = "Builds a new train tunnel network under the map with the game's tunnel generator: tunnels, stations under every tunnel entrance and the stairs up to the entrances. It replaces the tunnels already there (one undo step).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) });
        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 10); grid.AddThemeConstantOverride("v_separation", 4);
        void Row(string label, Control c, string tip)
        {
            grid.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; grid.AddChild(c);
        }
        var seedRow = new HBoxContainer();
        _undergroundRailRebuildSeed = new SpinBox { MinValue = 1, MaxValue = int.MaxValue, Step = 1, CustomMinimumSize = new Vector2(130, 0), SelectAllOnFocus = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var rnd = new Button { Text = "Random", FocusMode = Control.FocusModeEnum.None, TooltipText = "Pick a new random seed" };
        rnd.Pressed += () => _undergroundRailRebuildSeed.Value = 1 + (int)(GD.Randi() % 2000000000u);
        seedRow.AddChild(_undergroundRailRebuildSeed); seedRow.AddChild(rnd);
        Row("Seed", seedRow, "The same seed and settings give the same network. Another seed gives other tunnel pieces and loops.");
        _undergroundRailRebuildDens = new SpinBox { MinValue = 0, MaxValue = 10, Step = 1, CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true };
        Row("Density", _undergroundRailRebuildDens, "0 = the game's layout (the shortest tunnels that join every entrance). Higher values add loops between tunnels that are close on the map but far apart underground, so trains have more ways around. 3 adds about one loop per three entrances.");
        vb.AddChild(grid);
        _undergroundRailRebuildIslands = new CheckBox { Text = "Use the whole map: join islands under the sea", FocusMode = Control.FocusModeEnum.None, TooltipText = "Tunnels may cross under the sea to entrances on other islands where the sea is shallow and narrow enough (limits below). Islands beyond deep or wide sea get their own tunnel network. Off: tunnels go wherever the game's generator takes them." };
        vb.AddChild(_undergroundRailRebuildIslands);
        var g2 = new GridContainer { Columns = 2 }; g2.AddThemeConstantOverride("h_separation", 10); g2.AddThemeConstantOverride("v_separation", 4);
        _undergroundRailRebuildDepth = new SpinBox { MinValue = 5, MaxValue = 200, Step = 1, Suffix = "m", CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true };
        _undergroundRailRebuildLen = new SpinBox { MinValue = 216, MaxValue = 6000, Step = 1, Suffix = "m", CustomMinimumSize = new Vector2(90, 0), SelectAllOnFocus = true };
        void Row2(string label, Control c, string tip) { g2.AddChild(new Label { Text = "    " + label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; g2.AddChild(c); }
        Row2("Deepest sea floor", _undergroundRailRebuildDepth, "Tunnels never pass under sea deeper than this. All train tunnels share one depth: one tunnel under deep water would pull every tunnel down and make the stairs to the entrances very long.");
        Row2("Longest crossing", _undergroundRailRebuildLen, "Longest stretch of tunnel under the sea (tunnel cells are 216 m).");
        vb.AddChild(g2);
        _undergroundRailRebuildAddEnt = new CheckBox { Text = "Add tunnel entrances where there is room (every island)", FocusMode = Control.FocusModeEnum.None, TooltipText = "First place more tunnel entrance bunkers like the generator does (at least 500 m apart, on flat ground away from other monuments), so stations spread over the whole map. Off: only the entrances already on the map are used." };
        vb.AddChild(_undergroundRailRebuildAddEnt);
        _undergroundRailRebuildInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0), Modulate = new Color(0.8f, 0.88f, 1f) };
        vb.AddChild(_undergroundRailRebuildInfo);
        _undergroundRailRebuildStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) };
        vb.AddChild(_undergroundRailRebuildStatus);
        var br = new HBoxContainer(); br.AddThemeConstantOverride("separation", 8);
        _undergroundRailRebuildGo = new Button { Text = "Rebuild", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Remove the old train tunnels and build the new network (one undo step: Ctrl+Z brings the old tunnels back)" };
        _undergroundRailRebuildGo.Pressed += () => { UndergroundRailRebuildSave(); _ = UndergroundRailRebuildRunFromUi(); };
        var close = new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None };
        close.Pressed += () => { UndergroundRailRebuildSave(); _undergroundRailRebuildWin.Visible = false; };
        br.AddChild(_undergroundRailRebuildGo); br.AddChild(close);
        vb.AddChild(br);
        _undergroundRailRebuildWin.AddChild(vb);
        _uiLayer.AddChild(_undergroundRailRebuildWin);
        MakeFloating(_undergroundRailRebuildWin, "Rebuild Underground Rail Network", 430, 0);
        UndergroundRailRebuildLoad();
    }

    void UndergroundRailRebuildLoad()
    {
        var cf = new ConfigFile(); bool ok = cf.Load(UndergroundRailRebuildCfgPath) == Error.Ok;
        double D(string k, double d) => ok ? (double)cf.GetValue("rail36", k, d) : d;
        _undergroundRailRebuildSeed.Value = D("seed", 1 + (_genValues.TryGetValue("map.seed", out var s) && double.TryParse(s, out var sv) ? Math.Abs(sv) % 2000000000 : 1234));
        _undergroundRailRebuildDens.Value = D("density", 0); _undergroundRailRebuildIslands.ButtonPressed = D("islands", 1) != 0; _undergroundRailRebuildDepth.Value = D("depth", 30); _undergroundRailRebuildLen.Value = D("length", 1300); _undergroundRailRebuildAddEnt.ButtonPressed = D("addent", 0) != 0;
    }

    void UndergroundRailRebuildSave()
    {
        if (_undergroundRailRebuildWin == null) return;
        var cf = new ConfigFile();
        cf.SetValue("rail36", "seed", _undergroundRailRebuildSeed.Value); cf.SetValue("rail36", "density", _undergroundRailRebuildDens.Value); cf.SetValue("rail36", "islands", _undergroundRailRebuildIslands.ButtonPressed ? 1.0 : 0.0);
        cf.SetValue("rail36", "depth", _undergroundRailRebuildDepth.Value); cf.SetValue("rail36", "length", _undergroundRailRebuildLen.Value); cf.SetValue("rail36", "addent", _undergroundRailRebuildAddEnt.ButtonPressed ? 1.0 : 0.0);
        try { cf.Save(UndergroundRailRebuildCfgPath); } catch { }
    }

    void UndergroundRailRebuildRefresh()
    {
        if (_undergroundRailRebuildWin == null) return;
        var (e, p, x) = UndergroundRailRebuildCounts();
        _undergroundRailRebuildInfo.Text = $"On this map: {e} tunnel entrance(s), {p} underground rail piece(s)" + (x > 0 ? $", {x} of them tunnel exit(s) up to the surface rails (not rebuilt: the rails that led down there will end at the surface)." : ".");
        _undergroundRailRebuildGo.Disabled = _undergroundRailRebuildBusy || world == null;
        _undergroundRailRebuildStatus.Text = _undergroundRailRebuildLast;
    }

    async Task UndergroundRailRebuildRunFromUi()
    {
        string r = await UndergroundRailRebuildRun((uint)_undergroundRailRebuildSeed.Value, (int)_undergroundRailRebuildDens.Value, _undergroundRailRebuildIslands.ButtonPressed, (float)_undergroundRailRebuildDepth.Value, (float)_undergroundRailRebuildLen.Value, _undergroundRailRebuildAddEnt.ButtonPressed);
        Notify("Underground rail: " + r, r.StartsWith("Built") ? LogNotice : LogWarn);
    }

    // ---------------------------------------------------------------- run
    public async Task<string> UndergroundRailRebuildRun(uint seed, int density, bool islands, float depth, float length, bool addEntrances)
    {
        void Say(string s) { _undergroundRailRebuildLast = s; GD.Print("[undergroundrail] " + s); if (_undergroundRailRebuildStatus != null && IsInstanceValid(_undergroundRailRebuildStatus)) _undergroundRailRebuildStatus.Text = s; }
        if (_undergroundRailRebuildBusy || _pmBusy || _genRunning) { Say("Busy: wait for the running generation."); return _undergroundRailRebuildLast; }
        if (world == null || _heightRaw == null) { Say("No map open."); return _undergroundRailRebuildLast; }
        List<WGen.PipelineEntry> pipe;
        try { pipe = WGen.WorldSetupPipeline.LoadEmbedded(); } catch (Exception ex) { Say("The generator steps could not be read: " + ex.Message); return _undergroundRailRebuildLast; }
        int iTun = pipe.FindIndex(p => p.Type == "GenerateDungeonGrid");
        int iEnt = pipe.FindIndex(p => p.Type == "PlaceMonuments" && p.Parameters.TryGetValue("ResourceFolder", out var f) && f as string == "tunnel-entrance");
        if (iTun < 0) { Say("The generator has no tunnel step."); return _undergroundRailRebuildLast; }
        var steps = new List<int> { iTun };
        if (addEntrances && iEnt >= 0) steps.Insert(0, iEnt);
        if (_genValues.Count == 0) LoadGenSettings();
        var set = new Dictionary<string, string>
        {
            ["wc.belowrails"] = "true", ["rail.tunnel.density"] = density.ToString(), ["rail.tunnel.islands"] = islands ? "true" : "false",
            ["rail.tunnel.seadepth"] = depth.ToString(System.Globalization.CultureInfo.InvariantCulture), ["rail.tunnel.sealength"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["rail.tunnel.upwards"] = "false",
        };
        var old = set.Keys.ToDictionary(k => k, k => _genValues.TryGetValue(k, out var v) ? v : null);
        var (e0, p0, x0) = UndergroundRailRebuildCounts();
        _undergroundRailRebuildBusy = true; UndergroundRailRebuildRefresh();
        // the old network goes first so it doesn't block the new one (kept for the undo step, put back if nothing is built)
        var rem = new List<IUndoable>();
        foreach (var ins in instances.ToList())
            if (InstAlive(ins) && TunFolderOf(InstPath(ins)) is string f && UndergroundRailRebuildFolders.Contains(f)) TunRemove(ins, rem);
        var remOp = new CompositeOp("remove train tunnels", rem);
        var before = _undoTop > 0 ? _undoStack[_undoTop - 1] : null;   // the counts are no sign of a new step: it replaces redo steps, or drops the oldest one
        string msg;
        Say($"Building the train tunnels (seed {seed})…");
        try
        {
            foreach (var kv in set) _genValues[kv.Key] = kv.Value;
            _pmNoExtras = true;
            msg = await RunProcManagerAsync(steps, seed);
        }
        finally
        {
            _pmNoExtras = false;
            foreach (var kv in old) if (kv.Value != null) _genValues[kv.Key] = kv.Value; else _genValues.Remove(kv.Key);
            _undergroundRailRebuildBusy = false;
        }
        var (e1, p1, _) = UndergroundRailRebuildCounts();
        bool stepped = _undoTop > 0 && _undoStack[_undoTop - 1] != before;
        if (stepped && p1 > 0)
        {
            var add = _undoStack[_undoTop - 1]; _undoStack.RemoveAt(_undoTop - 1); _undoTop--;
            Push(new CompositeOp("rebuild underground rail network", new List<IUndoable> { remOp, add }));
            TunScan();
            int bad = UndergroundRailRebuildBroken(out _);
            int loops = wg::GenerateDungeonGrid.UndergroundRailRebuildLoopsAdded, crossed = wg::GenerateDungeonGrid.UndergroundRailRebuildCrossed;
            Say($"Built {p1} underground rail piece(s) for {e1} tunnel entrance(s) (was {p0} piece(s){(e1 > e0 ? $", {e1 - e0} new entrance(s)" : "")}). "
                + (bad > 0 ? $"{bad} tunnel piece(s) don't join up. " : "") + (x0 > 0 ? $"{x0} tunnel exit(s) to the surface rails were removed. " : "")
                + (density > 0 ? $"{loops} extra loop(s). " : "")
                + (crossed > 0 ? $"{crossed} tunnel(s) had no other way than under deeper or wider sea than the limits. " : "") + "Ctrl+Z brings the old tunnels back.");
            GD.Print("[undergroundrail] generator: " + wg::GenerateDungeonGrid.UndergroundRailRebuildLastReport);
        }
        else
        {
            if (stepped) Undo();   // something applied but no tunnels: take it back
            remOp.DoUndo();
            TunScan();
            Say($"No new tunnels were built, the old ones are kept ({msg})");
        }
        UndergroundRailRebuildRefresh();
        _undergroundRailRebuildInspFor = null;
        return _undergroundRailRebuildLast;
    }

    // tunnel cells whose openings don't meet a neighbour's opening (placed prefabs, after TunScan)
    int UndergroundRailRebuildBroken(out List<(int, int)> cells)
    {
        cells = new List<(int, int)>();
        foreach (var kv in _tunModel)
            for (int d = 0; d < 4; d++)
            {
                if ((kv.Value.Mask & (1 << d)) == 0) continue;
                var nb = (kv.Key.Item1 + TunDirs[d].di, kv.Key.Item2 + TunDirs[d].dj);
                if (!_tunModel.TryGetValue(nb, out var s) || (s.Mask & (1 << ((d + 2) & 3))) == 0) { cells.Add(kv.Key); break; }
            }
        return cells.Count;
    }
}
