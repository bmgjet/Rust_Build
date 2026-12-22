using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Mission Creator (Tools ▸ Entities ▸ Mission Creator…): missions for Rust Royale's PVE mode, mission file format 1
//.
//
// A mission is one JSON file: a header (id, name, description, players, start, intro / outro video), a table of named
// places ("points"), a list of stages (objective, actions run when the stage starts, the condition that ends it, actions
// run when it ends) and optional fail conditions. The game's engine reads the file; nothing here runs a mission.
//   Points    the main thing the editor makes. Add Point, then click the map: a click on a monument stores the spot as an
//             offset in the monument's own frame (Unity axes of the prefab, metres right / up / forward from its origin;
//             rotation only, so a scaled monument still gives metres) under "name@<monument file name>", so one point
//             works on every map with that monument; anywhere else it is a world point "name" with Unity coordinates
//             (this map only). An optional facing is stored as a yaw (degrees clockwise from Unity +z, relative to the
//             monument for monument points). Points are drawn in the map with their names.
//   Stages    id and objective as fields; do / until / then as JSON in text boxes, with menus that add any action or
//             condition of the format and insert a place (a point, a monument of this map, a spot clicked on the map).
//   Checks    run while you type: unknown actions / conditions / places (the engine would not offer the mission),
//             duplicate ids, ids nothing spawns, variables nothing sets, and "can it run here": every monument and named
//             point the stages use, for each choice of a "set … pick" list, on the open map. Missing points are listed on
//             the Points tab with a button that places them.
//   Files     Save writes <map>.missions/<id>.json beside the map (missions for that map) or into a folder you choose
//             (missions/ next to the server: any map), and copies the intro / end videos next to it as <id>_intro.mp4 /
//             <id>_end.mp4. Open reads any mission file; keys this window does not know are kept as they were.
// The mission is not part of the map: it has no undo steps and stays open when another map is opened.
public partial class Main
{
    JsonObject _mis; string _misFile, _misIntroSrc, _misOutroSrc; bool _misSync, _misDirty;
    PanelContainer _misWin; TabContainer _misTabs; Label _misFileLbl, _misStatus;
    LineEdit _misId, _misName, _misStartAt; TextEdit _misDesc; SpinBox _misPMin, _misPMax; OptionButton _misStart, _misWhere; Label _misIntroLbl, _misOutroLbl; CodeEdit _misFail;
    ItemList _misPts, _misNeed; LineEdit _misPtName; SpinBox[] _misPtNum = new SpinBox[4]; CheckBox _misPtFacing, _misPtGround, _misPtWorld; Label _misPtInfo; string _misPtSel;
    ItemList _misStages; LineEdit _misStId, _misStObj; CodeEdit _misDo, _misUntil, _misThen, _misLastBox; Label _misStErr; int _misStSel = -1;
    RichTextLabel _misCheck; readonly Dictionary<CodeEdit, string> _misBoxErr = new();
    int _misPick; string _misPickName, _misPickMon;   // pick: 1 add point, 2 move the selected point, 3 insert a place, 4 ground start
    Node3D _misViz; string _misVizSig; ulong _misCheckAt; List<(int lvl, string msg)> _misIssues = new(); List<(string point, string mon, bool here)> _misNeeds = new();
    public string MisLast = "";

    static readonly string[] MisActions = { "spawn", "call", "marker", "unmark", "set", "say", "give", "remove", "goto", "win", "fail" };
    static readonly string[] MisConds = { "dead", "destroyed", "have", "near", "started", "opened", "landed", "aboard", "timer", "all_dead", "all", "any", "not" };
    static readonly string[] MisSpawnKinds = { "scientist", "bradley", "barricade", "crate", "item" };
    static readonly string[] MisPlaceKeys = { "unity", "pos", "monument", "random_monument", "entity", "players" };
    static readonly JsonSerializerOptions MisJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonDocumentOptions MisDocOpts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly Color MisErrCol = new(1f, 0.45f, 0.4f), MisWarnCol = new(1f, 0.78f, 0.35f), MisOkCol = new(0.55f, 0.95f, 0.55f), MisPtCol = new(0.3f, 0.95f, 1f), MisSelCol = new(1f, 0.9f, 0.2f);

    // ================================================================ the mission as JSON
    static JsonObject MisNew() => new()
    {
        ["format"] = 1, ["id"] = "my_mission", ["name"] = "My mission", ["description"] = "",
        ["start"] = new JsonObject { ["type"] = "plane" },
        ["points"] = new JsonObject(),
        ["stages"] = new JsonArray { new JsonObject { ["id"] = "stage1", ["objective"] = "Kill the scientists", ["do"] = new JsonArray(), ["until"] = new JsonObject { ["timer"] = 60 } } },
    };

    // Two example missions, as starting points.
    const string MisOilRig = """
    { "format": 1, "id": "oil_rig", "name": "Oil rig",
      "description": "A scientist somewhere on the island carries five C4. Take it, blow your way into an oil rig, crack the locked crate and leave on the helicopter that comes for it.",
      "start": { "type": "plane" },
      "intro": "oil_rig_intro.mp4", "outro": "oil_rig_end.mp4",
      "points": {},
      "stages": [
        { "id": "c4", "objective": "Kill the marked scientist and take the C4",
          "do": [
            { "set": "site", "place": { "random_monument": { "exclude": ["oilrig", "underwater", "lighthouse"] } } },
            { "spawn": "scientist", "id": "carrier", "at": "$site", "carry": ["explosive.timed:5"], "marker": "C4" },
            { "spawn": "scientist", "id": "escort", "at": { "entity": "carrier", "radius": 12 }, "count": 5 } ],
          "until": { "have": "explosive.timed", "count": 1 } },
        { "id": "rig", "objective": "Get to the {rig_name} and blow the barricade",
          "do": [
            { "set": "rig", "pick": ["oilrig_2", "oilrig_1"] },
            { "set": "rig_name", "from": "rig", "names": { "oilrig_2": "small oil rig", "oilrig_1": "large oil rig" } },
            { "marker": "{rig_name}", "at": { "monument": "$rig" } },
            { "spawn": "barricade", "id": "door", "at": { "monument": "$rig", "point": "crate_door" }, "item": "barricade.concrete", "health": 500, "only": "explosive" },
            { "spawn": "scientist", "id": "rig_guards", "at": { "monument": "$rig", "point": "deck" }, "count": 8, "roam": 25 } ],
          "until": { "destroyed": "door" } },
        { "id": "crate", "objective": "Start the locked crate",
          "do": [ { "spawn": "crate", "id": "crate", "at": { "monument": "$rig", "point": "crate" }, "kind": "locked", "seconds": 90 },
                  { "marker": "Crate", "at": { "entity": "crate" } } ],
          "until": { "started": "crate" } },
        { "id": "hold", "objective": "Heavy scientists are flying in. Hold until the helicopter lands",
          "do": [ { "call": "ch47", "id": "heli", "to": { "monument": "$rig", "point": "helipad" }, "drop": { "kind": "heavy", "count": 6 }, "land": true },
                  { "say": "A Chinook is on its way to the rig." } ],
          "until": { "landed": "heli" } },
        { "id": "out", "objective": "Board the Chinook",
          "do": [ { "marker": "Chinook", "at": { "entity": "heli" } } ],
          "until": { "aboard": "heli" } } ] }
    """;
    const string MisBradley = """
    { "format": 1, "id": "bradley", "name": "Bradley",
      "description": "Scientists carry the rockets and the launcher. Take them, destroy the Bradley, clear the heavies the Chinook brings and fly out on it.",
      "start": { "type": "plane" },
      "stages": [
        { "id": "apc", "objective": "Take rockets from the marked scientists and destroy the Bradley",
          "do": [
            { "spawn": "bradley", "id": "apc", "marker": "Bradley", "keep": true },
            { "spawn": "scientist", "id": "rocketeer", "at": { "random_monument": { "exclude": ["oilrig", "underwater", "launch"] } },
              "carry": ["rocket.launcher:1", "ammo.rocket.basic:4"], "marker": "Rockets",
              "respawn": { "seconds": 10, "at": { "random_monument": { "exclude": ["oilrig", "underwater", "launch"] } } } } ],
          "until": { "destroyed": "apc" } },
        { "id": "heavies", "objective": "Kill the heavy scientists guarding the Chinook",
          "do": [ { "call": "ch47", "id": "heli", "to": { "entity": "apc", "radius": 25 }, "drop": { "kind": "heavy", "count": 8 }, "land": true },
                  { "marker": "Chinook", "at": { "entity": "heli" }, "keep": true } ],
          "until": { "all": [ { "landed": "heli" }, { "dead": "heli.drop" } ] } },
        { "id": "out", "objective": "Board the Chinook", "until": { "aboard": "heli" } } ] }
    """;

    static JsonObject MisParseObj(string text) => JsonNode.Parse(text, null, MisDocOpts) as JsonObject ?? throw new Exception("not a JSON object");

    // Readable JSON: a node goes on one line when it fits in `width` characters, otherwise one item a line.
    static string MisFormat(JsonNode n, int indent = 0, int width = 110)
    {
        string flat = MisFlat(n);
        if (n is not JsonObject && n is not JsonArray || flat.Length + indent <= width) return flat;
        var sb = new StringBuilder(); string pad = new(' ', indent + 2), end = new(' ', indent);
        if (n is JsonObject o)
        {
            sb.Append("{\n"); int i = 0;
            foreach (var kv in o) { sb.Append(pad).Append(JsonSerializer.Serialize(kv.Key, MisJson)).Append(": ").Append(MisFormat(kv.Value, indent + 2, width)); if (++i < o.Count) sb.Append(','); sb.Append('\n'); }
            sb.Append(end).Append('}');
        }
        else
        {
            var a = (JsonArray)n;
            sb.Append("[\n");
            for (int i = 0; i < a.Count; i++) { sb.Append(pad).Append(MisFormat(a[i], indent + 2, width)); if (i < a.Count - 1) sb.Append(','); sb.Append('\n'); }
            sb.Append(end).Append(']');
        }
        return sb.ToString();
    }
    static string MisFlat(JsonNode n)
    {
        if (n == null) return "null";
        if (n is JsonObject o) return o.Count == 0 ? "{}" : "{ " + string.Join(", ", o.Select(kv => JsonSerializer.Serialize(kv.Key, MisJson) + ": " + MisFlat(kv.Value))) + " }";
        if (n is JsonArray a) return "[" + string.Join(", ", a.Select(MisFlat)) + "]";
        return n.ToJsonString(MisJson);
    }

    JsonObject MisPoints() { if (_mis["points"] is not JsonObject p) { p = new JsonObject(); _mis["points"] = p; } return p; }
    JsonArray MisStagesArr() { if (_mis["stages"] is not JsonArray a) { a = new JsonArray(); _mis["stages"] = a; } return a; }
    static string MisStr(JsonNode n) { try { return n is JsonValue v && v.TryGetValue(out string s) ? s : null; } catch { return null; } }
    // a number read from a file, or one this window made (int, long, float…)
    static double? MisNum(JsonNode n)
    {
        try
        {
            if (n is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
            return v.TryGetValue(out double d) ? d : double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
        }
        catch { return null; }
    }
    static double MisR(double v, int d = 2) { double r = Math.Round(v, d); return r == 0 ? 0 : r; }   // no -0 in the file
    static JsonArray MisVec(double x, double y, double z) => new() { MisR(x), MisR(y), MisR(z) };
    static bool MisVecOf(JsonNode n, out Vector3 v)
    {
        v = default;
        if (n is not JsonArray a || a.Count < 3) return false;
        var x = MisNum(a[0]); var y = MisNum(a[1]); var z = MisNum(a[2]);
        if (x == null || y == null || z == null) return false;
        v = new Vector3((float)x, (float)y, (float)z); return true;
    }

    // ================================================================ monuments of the open map
    List<(string name, string path, Inst ins)> MisMonuments()
    {
        var l = new List<(string, string, Inst)>();
        if (world == null) return l;
        try { ScanMonuments(); } catch { }
        foreach (var e in _monEntries)
        {
            if (e.Marker || !InstAlive(e.Ins) || !e.Ins.Node.IsInsideTree()) continue;
            string p = InstPath(e.Ins) ?? "";
            l.Add((System.IO.Path.GetFileNameWithoutExtension(p), p, e.Ins));
        }
        return l;
    }
    // As the engine matches: the monument's name or prefab path contains it, case-insensitive; the first one.
    static (string name, string path, Inst ins)? MisFindMon(List<(string name, string path, Inst ins)> mons, string m)
    {
        if (string.IsNullOrEmpty(m)) return null;
        foreach (var x in mons) if (x.name.Contains(m, StringComparison.OrdinalIgnoreCase) || x.path.Contains(m, StringComparison.OrdinalIgnoreCase)) return x;
        return null;
    }
    static Basis MisMonBasis(Inst ins) => ins.Node.GlobalTransform.Basis.Orthonormalized();
    static float MisMonYaw(Inst ins) { var f = MisMonBasis(ins) * new Vector3(0, 0, -1); return Mathf.RadToDeg(Mathf.Atan2(f.X, -f.Z)); }   // clockwise from Unity +z
    static float MisWrap(float deg) { deg %= 360f; if (deg > 180f) deg -= 360f; if (deg <= -180f) deg += 360f; return deg; }

    // A point of the points table on this map (Godot space); null with the reason when it cannot be placed here.
    Vector3? MisPointWorld(JsonObject pv, List<(string name, string path, Inst ins)> mons, out string why, out float yawWorld)
    {
        why = null; yawWorld = float.NaN;
        float yaw = MisNum(pv["yaw"]) is double yd ? (float)yd : float.NaN;
        if (MisVecOf(pv["unity"], out var u)) { yawWorld = yaw; return new Vector3(u.X, u.Y, -u.Z); }
        if (MisVecOf(pv["pos"], out var g)) { yawWorld = yaw; return g; }
        string m = MisStr(pv["monument"]);
        if (m == null) { why = "no position"; return null; }
        var hit = MisFindMon(mons, m);
        if (hit == null) { why = $"{m} is not on this map"; return null; }
        var ins = hit.Value.ins; var o = ins.Node.GlobalPosition;
        if (!float.IsNaN(yaw)) yawWorld = yaw + MisMonYaw(ins);
        if (!MisVecOf(pv["offset"], out var off)) return o;
        return o + MisMonBasis(ins) * new Vector3(off.X, off.Y, -off.Z);
    }

    // ================================================================ window
    void ToggleMissionCreator()
    {
        if (_misWin == null) MisBuild();
        _misWin.Visible = !_misWin.Visible;
        if (_misWin.Visible) { _misWin.MoveToFront(); MisRefreshAll(); }
    }

    void MisBuild()
    {
        _mis ??= MisNew();
        _misWin = new PanelContainer { Name = "MissionCreator", Visible = false };
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(620, 0) }; vb.AddThemeConstantOverride("separation", 6);
        _misWin.AddChild(vb);
        var intro = new Label { Text = "Missions for Rust Royale's PVE mode. Make the places on the Points tab, the steps on the Stages tab, then Save. Checks run as you type.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(600, 0), Modulate = new Color(1, 1, 1, 0.7f) };
        vb.AddChild(intro);
        _misTabs = new TabContainer { CustomMinimumSize = new Vector2(600, 616), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(_misTabs);
        _misTabs.AddChild(MisBuildMissionTab()); _misTabs.SetTabTitle(0, "Mission");
        _misTabs.AddChild(MisBuildPointsTab()); _misTabs.SetTabTitle(1, "Points");
        _misTabs.AddChild(MisBuildStagesTab()); _misTabs.SetTabTitle(2, "Stages");
        var ck = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _misCheck = new RichTextLabel { BbcodeEnabled = true, FitContent = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SelectionEnabled = true };
        ck.AddChild(_misCheck);
        _misTabs.AddChild(ck); _misTabs.SetTabTitle(3, "Check");
        _misStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(600, 0) };
        vb.AddChild(_misStatus);
        var fr = new HBoxContainer(); fr.AddThemeConstantOverride("separation", 6); vb.AddChild(fr);
        var nb = new MenuButton { Text = "New ▾", Flat = false, TooltipText = "Start a new mission: empty, or one of the two missions the game ships" };
        nb.GetPopup().AddItem("Empty mission", 0); nb.GetPopup().AddItem("Oil rig (example)", 1); nb.GetPopup().AddItem("Bradley (example)", 2);
        nb.GetPopup().IdPressed += id => MisNewFrom((int)id);
        fr.AddChild(nb);
        MisBtn(fr, "Open…", "Open a mission file (.json)", MisOpenUi);
        MisBtn(fr, "Save", "Save the mission (and copy its videos next to it)", () => MisSaveUi(false));
        MisBtn(fr, "Save As…", "Save the mission under another file name", () => MisSaveUi(true));
        _misFileLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, Modulate = new Color(1, 1, 1, 0.6f), MouseFilter = Control.MouseFilterEnum.Pass };
        fr.AddChild(_misFileLbl);
        _uiLayer.AddChild(_misWin);
        MakeFloating(_misWin, "Mission Creator", 640, 0);
        _misWin.VisibilityChanged += () => { if (!_misWin.Visible) _misPick = 0; _misVizSig = null; };
        GetTree().ProcessFrame += MisTick;
    }

    static Button MisBtn(Container row, string t, string tip, Action a, bool expand = true)
    {
        var b = new Button { Text = t, TooltipText = tip, CustomMinimumSize = new Vector2(0, 30), SizeFlagsHorizontal = expand ? Control.SizeFlags.ExpandFill : Control.SizeFlags.ShrinkBegin, FocusMode = Control.FocusModeEnum.None };
        b.Pressed += a; row.AddChild(b); return b;
    }
    static HBoxContainer MisRow(Container parent, string label, float w = 110)
    {
        var h = new HBoxContainer(); h.AddThemeConstantOverride("separation", 6);
        h.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(w, 0) });
        parent.AddChild(h); return h;
    }
    static CodeEdit MisCode(float h, string placeholder) => new()
    {
        CustomMinimumSize = new Vector2(0, h), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, GuttersDrawLineNumbers = true, AutoBraceCompletionEnabled = true,
        PlaceholderText = placeholder, WrapMode = TextEdit.LineWrappingMode.Boundary, ScrollFitContentHeight = false,
    };

    Control MisBuildMissionTab()
    {
        var sc = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        sc.AddChild(vb);
        var r = MisRow(vb, "Id");
        _misId = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Unique: letters, digits and _. The file is saved as <id>.json; a server.json names it with \"mission\"." };
        _misId.TextChanged += t => { if (_misSync) return; _mis["id"] = t.Trim(); MisChanged(); };
        r.AddChild(_misId);
        r = MisRow(vb, "Name");
        _misName = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Shown to the players" };
        _misName.TextChanged += t => { if (_misSync) return; _mis["name"] = t; MisChanged(); };
        r.AddChild(_misName);
        vb.AddChild(new Label { Text = "Description" });
        _misDesc = new TextEdit { CustomMinimumSize = new Vector2(0, 64), WrapMode = TextEdit.LineWrappingMode.Boundary, PlaceholderText = "What the players have to do" };
        _misDesc.TextChanged += () => { if (_misSync) return; _mis["description"] = _misDesc.Text; MisChanged(); };
        vb.AddChild(_misDesc);
        r = MisRow(vb, "Players");
        r.AddChild(new Label { Text = "min" });
        _misPMin = new SpinBox { MinValue = 0, MaxValue = 100, TooltipText = "0 = not set" };
        r.AddChild(_misPMin);
        r.AddChild(new Label { Text = "max" });
        _misPMax = new SpinBox { MinValue = 0, MaxValue = 100, TooltipText = "0 = not set" };
        r.AddChild(_misPMax);
        void Players(double _)
        {
            if (_misSync) return;
            int a = (int)_misPMin.Value, b = (int)_misPMax.Value;
            if (a == 0 && b == 0) _mis.Remove("players");
            else { var p = new JsonObject(); if (a > 0) p["min"] = a; if (b > 0) p["max"] = b; MisSet(_mis, "players", p, "description"); }
            MisChanged();
        }
        _misPMin.ValueChanged += Players; _misPMax.ValueChanged += Players;
        r = MisRow(vb, "Start");
        _misStart = new OptionButton(); _misStart.AddItem("From the plane"); _misStart.AddItem("On the ground at…");
        _misStart.TooltipText = "The plane: players jump as in the royale modes. On the ground: everyone starts at one place.";
        r.AddChild(_misStart);
        _misStartAt = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "a point name, or a place as JSON", TooltipText = "Where a ground start puts the players: the name of a point (lz), or any place, e.g. { \"monument\": \"airfield\" }" };
        r.AddChild(_misStartAt);
        var pick = MisBtn(r, "Pick…", "Click the map: the players start there", () => { _misPick = 4; MisSay("Click the map where the players start (Esc cancels)."); }, false);
        void Start()
        {
            if (_misSync) return;
            var s = new JsonObject { ["type"] = _misStart.Selected == 1 ? "ground" : "plane" };
            if (_misStart.Selected == 1 && _misStartAt.Text.Trim().Length > 0)
            {
                string t = _misStartAt.Text.Trim();
                try { s["at"] = t.StartsWith("{") ? JsonNode.Parse(t, null, MisDocOpts) : (JsonNode)(t.StartsWith("$") ? t : "$" + t); _misStartAt.RemoveThemeColorOverride("font_color"); }
                catch { _misStartAt.AddThemeColorOverride("font_color", MisErrCol); return; }
            }
            MisSet(_mis, "start", s, "players", "description");
            _misStartAt.Editable = pick.Visible = _misStart.Selected == 1;
            MisChanged();
        }
        _misStart.ItemSelected += _ => Start(); _misStartAt.TextChanged += _ => Start();
        vb.AddChild(new HSeparator());
        vb.AddChild(new Label { Text = "Videos (optional; .mp4, kept short: 10 to 40 seconds)" });
        (Label, Action<string>) Video(string label, string key, string suffix)
        {
            var row = MisRow(vb, label);
            var l = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, Text = "none" };
            row.AddChild(l);
            void Set(string src)
            {
                if (key == "intro") _misIntroSrc = src; else _misOutroSrc = src;
                if (src == null) _mis.Remove(key);
                else MisSet(_mis, key, $"{MisStr(_mis["id"]) ?? "mission"}{suffix}{System.IO.Path.GetExtension(src).ToLowerInvariant()}", "start");
                MisChanged(); MisRefreshAll();
            }
            MisBtn(row, "Choose…", $"The video played {(key == "intro" ? "to everyone when the mission starts" : "when the mission is won")}", () => MisPickFile("Video", new[] { "*.mp4, *.ogv ; Video" }, false, Set), false);
            MisBtn(row, "None", "No video", () => Set(null), false);
            return (l, Set);
        }
        (_misIntroLbl, _) = Video("Intro video", "intro", "_intro");
        (_misOutroLbl, _) = Video("End video", "outro", "_end");
        vb.AddChild(new HSeparator());
        r = MisRow(vb, "Saved for");
        _misWhere = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _misWhere.AddItem("This map: <map file>.missions/ beside the map");
        _misWhere.AddItem("Any map: a folder you choose (the server's missions/)");
        _misWhere.TooltipText = "Where Save puts a new mission. A mission with world points (fixed spots) only works on this map; one with monument points works on any map with those monuments.";
        r.AddChild(_misWhere);
        vb.AddChild(new Label { Text = "Fail when (optional; the default is: every player dead at the same time)" });
        _misFail = MisCode(70, "[ { \"when\": { \"timer\": 600 }, \"text\": \"Too slow.\" } ]");
        _misFail.TextChanged += () => MisBoxChanged(_misFail, n => { if (n == null) _mis.Remove("fail"); else MisSet(_mis, "fail", n, "stages"); }, true, true);
        vb.AddChild(_misFail);
        return sc;
    }

    Control MisBuildPointsTab()
    {
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        vb.AddChild(new Label { Text = "Named places. A click on a monument stores the spot in the monument's own frame, so it works on every map with that monument; anywhere else it is a fixed spot on this map.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0), Modulate = new Color(1, 1, 1, 0.7f) });
        _misPts = new ItemList { CustomMinimumSize = new Vector2(0, 150), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _misPts.ItemSelected += i => { _misPtSel = (string)_misPts.GetItemMetadata((int)i); MisRefreshPointFields(); _misVizSig = null; };
        _misPts.ItemActivated += _ => MisGoToPoint();
        vb.AddChild(_misPts);
        var br = new HBoxContainer(); br.AddThemeConstantOverride("separation", 6); vb.AddChild(br);
        MisBtn(br, "Add Point", "Then click the map: on a monument, a point of that monument; elsewhere a fixed spot", () => { _misPick = 1; _misPickName = null; _misPickMon = null; MisSay("Click the map where the point goes (Esc cancels)."); });
        MisBtn(br, "Move", "Then click the map: the selected point moves there", () => { if (_misPtSel == null) return; _misPick = 2; MisSay("Click the map where the point goes (Esc cancels)."); });
        MisBtn(br, "Go To", "Fly the camera to the selected point", MisGoToPoint);
        MisBtn(br, "Remove", "Remove the selected point", () => { if (_misPtSel == null) return; MisPoints().Remove(_misPtSel); _misPtSel = null; MisChanged(); MisRefreshAll(); });
        _misPtWorld = new CheckBox { Text = "Fixed spots only", TooltipText = "On: a click on a monument also makes a fixed spot of this map, not a point of the monument" };
        br.AddChild(_misPtWorld);
        var r = MisRow(vb, "Name", 80);
        _misPtName = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The name the stages use: \"point\": \"helipad\" with a monument, or \"$lz\" for a fixed spot" };
        _misPtName.TextSubmitted += _ => MisRenamePoint();
        _misPtName.FocusExited += MisRenamePoint;
        r.AddChild(_misPtName);
        r = MisRow(vb, "Offset", 80);
        string[] tips = { "Right (x)", "Up (y)", "Forward (z)", "Facing: degrees clockwise from the monument's forward (world: from north)" };
        for (int k = 0; k < 4; k++)
        {
            int kk = k;
            if (k == 3) { _misPtFacing = new CheckBox { Text = "Facing", TooltipText = "Store a facing (yaw) for this point: barricades and crates turn to it" }; _misPtFacing.Toggled += _ => MisPointFieldsChanged(); r.AddChild(_misPtFacing); }
            _misPtNum[k] = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = k == 3 ? 1 : 0.01, AllowGreater = true, AllowLesser = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tips[k], Suffix = k == 3 ? "°" : "" };
            _misPtNum[k].ValueChanged += _ => MisPointFieldsChanged();
            r.AddChild(_misPtNum[k]);
        }
        _misPtGround = new CheckBox { Text = "Drop onto the ground or floor under it", ButtonPressed = true, TooltipText = "Off writes \"ground\": false: the height is used as it is (a point in the air, or on a roof the engine should not search under)" };
        _misPtGround.Toggled += _ => MisPointFieldsChanged();
        vb.AddChild(_misPtGround);
        _misPtInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        vb.AddChild(_misPtInfo);
        vb.AddChild(new HSeparator());
        vb.AddChild(new Label { Text = "Points the stages use that are missing (double-click one to place it)" });
        _misNeed = new ItemList { CustomMinimumSize = new Vector2(0, 90) };
        _misNeed.ItemActivated += i => MisPlaceNeeded((int)i);
        vb.AddChild(_misNeed);
        return vb;
    }

    Control MisBuildStagesTab()
    {
        var hb = new HBoxContainer(); hb.AddThemeConstantOverride("separation", 8);
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(170, 0) }; left.AddThemeConstantOverride("separation", 4);
        hb.AddChild(left);
        _misStages = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _misStages.ItemSelected += i => { _misStSel = (int)i; MisRefreshStageFields(); };
        left.AddChild(_misStages);
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 4); g.AddThemeConstantOverride("v_separation", 4); left.AddChild(g);
        MisBtn(g, "Add", "A new stage after the selected one", () => MisStageOp(0));
        MisBtn(g, "Copy", "A copy of the selected stage after it", () => MisStageOp(1));
        MisBtn(g, "Up", "Move the stage earlier", () => MisStageOp(2));
        MisBtn(g, "Down", "Move the stage later", () => MisStageOp(3));
        MisBtn(g, "Remove", "Remove the selected stage", () => MisStageOp(4));
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; right.AddThemeConstantOverride("separation", 4);
        hb.AddChild(right);
        var r = MisRow(right, "Id", 70);
        _misStId = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Unique in the mission; \"goto\" jumps to it" };
        _misStId.TextChanged += t => { if (_misSync || MisStage() is not JsonObject s) return; s["id"] = t.Trim(); MisChanged(); MisRefreshStageList(); };
        r.AddChild(_misStId);
        r = MisRow(right, "Objective", 70);
        _misStObj = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Shown to the players while the stage runs; {name} is replaced by a variable" };
        _misStObj.TextChanged += t => { if (_misSync || MisStage() is not JsonObject s) return; s["objective"] = t; MisChanged(); MisRefreshStageList(); };
        r.AddChild(_misStObj);
        var ins = new HBoxContainer(); ins.AddThemeConstantOverride("separation", 6); right.AddChild(ins);
        var am = new MenuButton { Text = "Add Action ▾", Flat = false, TooltipText = "Add an action to Do (or to Then, when that box was used last)" };
        var ap = am.GetPopup(); var acts = MisActionTemplates();
        for (int i = 0; i < acts.Length; i++) ap.AddItem(acts[i].label, i);
        ap.IdPressed += id => MisAddAction(acts[id].json);
        ins.AddChild(am);
        var cm = new MenuButton { Text = "Add Condition ▾", Flat = false, TooltipText = "Set Until; a second condition makes \"all\" of them" };
        var cp = cm.GetPopup(); var conds = MisCondTemplates();
        for (int i = 0; i < conds.Length; i++) cp.AddItem(conds[i].label, i);
        cp.IdPressed += id => MisAddCondition(conds[id].json);
        ins.AddChild(cm);
        var pm = new MenuButton { Text = "Insert Place ▾", Flat = false, TooltipText = "Type a place at the cursor of the last box you used" };
        pm.GetPopup().AboutToPopup += () => MisFillPlaceMenu(pm.GetPopup());
        pm.GetPopup().IdPressed += id => MisInsertPlace((int)id, pm.GetPopup());
        ins.AddChild(pm);
        right.AddChild(new Label { Text = "Do: actions run once, in order, when the stage starts" });
        _misDo = MisCode(200, "[ { \"spawn\": \"scientist\", \"id\": \"guards\", \"at\": { \"monument\": \"airfield\" }, \"count\": 4 } ]");
        _misDo.TextChanged += () => MisBoxChanged(_misDo, n => MisStageSet("do", n), true, true);
        right.AddChild(_misDo);
        right.AddChild(new Label { Text = "Until: the stage ends when this is true" });
        _misUntil = MisCode(90, "{ \"dead\": \"guards\" }");
        _misUntil.TextChanged += () => MisBoxChanged(_misUntil, n => MisStageSet("until", n), false, false);
        right.AddChild(_misUntil);
        right.AddChild(new Label { Text = "Then: actions run once when it ends (optional)" });
        _misThen = MisCode(80, "[ { \"say\": \"Done.\" } ]");
        _misThen.TextChanged += () => MisBoxChanged(_misThen, n => MisStageSet("then", n), true, true);
        right.AddChild(_misThen);
        foreach (var b in new[] { _misDo, _misUntil, _misThen, _misFail }.Where(x => x != null)) { var bb = b; bb.FocusEntered += () => _misLastBox = bb; }
        _misLastBox = _misDo;
        _misStErr = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
        _misStErr.AddThemeColorOverride("font_color", MisErrCol);
        right.AddChild(_misStErr);
        return hb;
    }

    // Puts key = value into o; a new key goes after `after` (the first of them that exists), so files keep the format's order.
    static void MisSet(JsonObject o, string key, JsonNode value, params string[] after)
    {
        if (o.ContainsKey(key) || after.Length == 0) { o[key] = value; return; }
        string anchor = after.FirstOrDefault(o.ContainsKey);
        if (anchor == null) { o[key] = value; return; }
        var items = o.ToList(); o.Clear();
        foreach (var kv in items) { o[kv.Key] = kv.Value; if (kv.Key == anchor) o[key] = value; }
    }

    void MisSay(string t) { if (_misStatus != null) { _misStatus.Text = t; _misStatus.Modulate = MisSelCol; } }
    void MisChanged() { _misDirty = true; _misCheckAt = Time.GetTicksMsec() + 250; _misVizSig = null; }

    // A JSON box: parsed as you type; a valid one is written into the mission, an invalid one keeps the last valid value.
    void MisBoxChanged(CodeEdit box, Action<JsonNode> set, bool array, bool optional)
    {
        if (_misSync) return;
        string t = box.Text.Trim();
        if (t.Length == 0)
        {
            if (!optional) { _misBoxErr[box] = "Until needs a condition."; MisShowBoxErr(); return; }
            _misBoxErr.Remove(box); set(null); MisShowBoxErr(); MisChanged(); return;
        }
        try
        {
            var n = JsonNode.Parse(t, null, MisDocOpts);
            if (array && n is not JsonArray) throw new Exception("this box is a list: [ … ]");
            if (!array && n is not JsonObject) throw new Exception("this box is one condition: { … }");
            _misBoxErr.Remove(box); set(n);
            MisChanged();
        }
        catch (JsonException e) { _misBoxErr[box] = $"Not valid JSON: {e.Message.Split(" Path:")[0].Split(" LineNumber:")[0]} (line {e.LineNumber + 1})"; }
        catch (Exception e) { _misBoxErr[box] = e.Message; }
        MisShowBoxErr();
    }
    void MisShowBoxErr()
    {
        string Name(CodeEdit b) => b == _misDo ? "Do" : b == _misUntil ? "Until" : b == _misThen ? "Then" : "Fail when";
        foreach (var b in new[] { _misDo, _misUntil, _misThen, _misFail }.Where(x => x != null))
        {
            bool bad = _misBoxErr.ContainsKey(b);
            if (bad) b.AddThemeColorOverride("background_color", new Color(0.35f, 0.08f, 0.08f)); else b.RemoveThemeColorOverride("background_color");
        }
        if (_misStErr != null) _misStErr.Text = string.Join("\n", _misBoxErr.Select(kv => $"{Name(kv.Key)}: {kv.Value}"));
    }

    JsonObject MisStage() { var a = MisStagesArr(); return _misStSel >= 0 && _misStSel < a.Count ? a[_misStSel] as JsonObject : null; }
    void MisStageSet(string key, JsonNode n)
    {
        if (MisStage() is not JsonObject s) return;
        if (n == null) s.Remove(key);
        else MisSet(s, key, n, key == "do" ? new[] { "objective", "id" } : key == "until" ? new[] { "do", "objective", "id" } : new[] { "until", "do", "objective" });
    }

    void MisStageOp(int op)
    {
        var a = MisStagesArr(); int i = _misStSel;
        switch (op)
        {
            case 0:
            case 1:
                JsonObject n;
                if (op == 1 && MisStage() is JsonObject cur) { n = (JsonObject)cur.DeepClone(); n["id"] = MisUniqueStageId(MisStr(cur["id"]) ?? "stage"); }
                else n = new JsonObject { ["id"] = MisUniqueStageId("stage" + (a.Count + 1)), ["objective"] = "", ["do"] = new JsonArray(), ["until"] = new JsonObject { ["timer"] = 60 } };
                int at = Math.Clamp(i + 1, 0, a.Count);
                a.Insert(at, n); _misStSel = at; break;
            case 2: if (i > 0) { var x = a[i]; a.RemoveAt(i); a.Insert(i - 1, x); _misStSel = i - 1; } break;
            case 3: if (i >= 0 && i < a.Count - 1) { var x = a[i]; a.RemoveAt(i); a.Insert(i + 1, x); _misStSel = i + 1; } break;
            case 4: if (i >= 0 && i < a.Count) { a.RemoveAt(i); _misStSel = Math.Min(i, a.Count - 1); } break;
        }
        MisChanged(); MisRefreshStageList(); MisRefreshStageFields();
    }
    string MisUniqueStageId(string b)
    {
        var ids = MisStagesArr().OfType<JsonObject>().Select(s => MisStr(s["id"])).ToHashSet();
        string t = b; int k = 2; while (ids.Contains(t)) t = $"{b}_{k++}";
        return t;
    }

    // ---------------------------------------------------------------- templates
    (string label, string json)[] MisActionTemplates() => new[]
    {
        ("Spawn scientists", "{ \"spawn\": \"scientist\", \"id\": \"guards\", \"at\": { \"monument\": \"airfield\" }, \"count\": 4, \"roam\": 20 }"),
        ("Spawn heavy scientists", "{ \"spawn\": \"scientist\", \"kind\": \"heavy\", \"id\": \"heavies\", \"at\": { \"monument\": \"airfield\" }, \"count\": 3 }"),
        ("Spawn a scientist carrying items (marked)", "{ \"spawn\": \"scientist\", \"id\": \"carrier\", \"at\": { \"random_monument\": { \"exclude\": [\"oilrig\", \"underwater\"] } }, \"carry\": [\"explosive.timed:5\"], \"marker\": \"C4\" }"),
        ("Spawn scientists that respawn", "{ \"spawn\": \"scientist\", \"id\": \"wave\", \"at\": { \"monument\": \"airfield\" }, \"count\": 3, \"respawn\": { \"seconds\": 15, \"at\": { \"monument\": \"airfield\", \"radius\": 30 } } }"),
        ("Spawn the Bradley", "{ \"spawn\": \"bradley\", \"id\": \"apc\", \"marker\": \"Bradley\" }"),
        ("Spawn a barricade (explosives only)", "{ \"spawn\": \"barricade\", \"id\": \"door\", \"at\": \"$door\", \"item\": \"barricade.concrete\", \"health\": 500, \"only\": \"explosive\" }"),
        ("Spawn a locked crate", "{ \"spawn\": \"crate\", \"id\": \"crate\", \"at\": \"$crate\", \"kind\": \"locked\", \"seconds\": 90 }"),
        ("Spawn an elite crate", "{ \"spawn\": \"crate\", \"id\": \"elite\", \"at\": \"$crate\", \"kind\": \"elite\" }"),
        ("Spawn items on the ground", "{ \"spawn\": \"item\", \"item\": \"ammo.rocket.basic\", \"count\": 3, \"at\": { \"players\": \"centre\" } }"),
        ("Call a Chinook (drops heavies, lands)", "{ \"call\": \"ch47\", \"id\": \"heli\", \"to\": \"$lz\", \"drop\": { \"kind\": \"heavy\", \"count\": 6 }, \"land\": true }"),
        ("Marker on the map", "{ \"marker\": \"Target\", \"id\": \"m_target\", \"at\": { \"monument\": \"airfield\" } }"),
        ("Remove a marker", "{ \"unmark\": \"m_target\" }"),
        ("Variable: pick one of a list", "{ \"set\": \"site\", \"pick\": [\"airfield\", \"launch_site\"] }"),
        ("Variable: a place, worked out once", "{ \"set\": \"spot\", \"place\": { \"random_monument\": { \"exclude\": [\"oilrig\", \"underwater\"] } } }"),
        ("Variable: a name from a table", "{ \"set\": \"site_name\", \"from\": \"site\", \"names\": { \"airfield\": \"the airfield\", \"launch_site\": \"the launch site\" } }"),
        ("Say a line to everyone", "{ \"say\": \"Hold on.\" }"),
        ("Give items to every player", "{ \"give\": \"syringe.medical:2\", \"to\": \"all\" }"),
        ("Remove something spawned", "{ \"remove\": \"door\" }"),
        ("Go to another stage", "{ \"goto\": \"stage1\" }"),
        ("Win the mission", "{ \"win\": true }"),
        ("Fail the mission", "{ \"fail\": \"The crate was lost.\" }"),
    };
    (string label, string json)[] MisCondTemplates() => new[]
    {
        ("Dead: every scientist of an id", "{ \"dead\": \"guards\" }"),
        ("Destroyed: barricade, Bradley or crate", "{ \"destroyed\": \"door\" }"),
        ("Have: players hold items", "{ \"have\": \"explosive.timed\", \"count\": 1 }"),
        ("Near: a player reaches a place", "{ \"near\": \"$lz\", \"radius\": 40 }"),
        ("Started: the locked crate's timer", "{ \"started\": \"crate\" }"),
        ("Opened: the locked crate", "{ \"opened\": \"crate\" }"),
        ("Landed: the Chinook", "{ \"landed\": \"heli\" }"),
        ("Aboard: every player in the Chinook", "{ \"aboard\": \"heli\" }"),
        ("Timer: seconds since the stage started", "{ \"timer\": 30 }"),
        ("All players dead", "{ \"all_dead\": true }"),
        ("Not …", "{ \"not\": { \"timer\": 30 } }"),
    };

    // An id in a template is made unique in the mission (guards → guards_2).
    JsonObject MisUniqueIds(JsonObject t)
    {
        var used = MisAllIds();
        if (MisStr(t["id"]) is string id && used.Contains(id)) { string b = id; int k = 2; while (used.Contains($"{b}_{k}")) k++; t["id"] = $"{b}_{k}"; }
        return t;
    }
    HashSet<string> MisAllIds()
    {
        var s = new HashSet<string>();
        foreach (var st in MisStagesArr().OfType<JsonObject>())
            foreach (var key in new[] { "do", "then" })
                if (st[key] is JsonArray a) foreach (var x in a.OfType<JsonObject>()) if (MisStr(x["id"]) is string id) s.Add(id);
        return s;
    }

    void MisAddAction(string json)
    {
        if (MisStage() is not JsonObject s) { MisSay("Add a stage first."); return; }
        var box = _misLastBox == _misThen ? _misThen : _misDo; string key = box == _misThen ? "then" : "do";
        if (_misBoxErr.ContainsKey(box)) { MisSay($"Fix the {(key == "do" ? "Do" : "Then")} box first (it is not valid JSON)."); return; }
        var a = s[key] as JsonArray ?? new JsonArray();
        a.Add(MisUniqueIds(MisParseObj(json)));
        MisStageSet(key, a.Parent == null ? a : a);
        MisChanged(); MisRefreshStageFields();
        box.GrabFocus(); box.SetCaretLine(box.GetLineCount() - 1);
    }
    void MisAddCondition(string json)
    {
        if (MisStage() is not JsonObject s) { MisSay("Add a stage first."); return; }
        if (_misBoxErr.ContainsKey(_misUntil) && _misUntil.Text.Trim().Length > 0) { MisSay("Fix the Until box first (it is not valid JSON)."); return; }
        var c = MisParseObj(json);
        if (s["until"] is not JsonObject u || u.Count == 0) MisStageSet("until", c);
        else if (u["all"] is JsonArray all && u.Count == 1) all.Add(c);
        else { s.Remove("until"); MisStageSet("until", new JsonObject { ["all"] = new JsonArray { u, c } }); }
        _misBoxErr.Remove(_misUntil);
        MisChanged(); MisRefreshStageFields();
    }

    // Insert Place: the points, the monuments of this map, other forms, and a click on the map.
    void MisFillPlaceMenu(PopupMenu p)
    {
        p.Clear(); p.SetMeta("vals", new Godot.Collections.Array<string>());
        var vals = new List<string>();
        void Add(string label, string val) { p.AddItem(label, vals.Count); vals.Add(val); }
        p.AddItem("Click on the map…", 9999);
        p.AddSeparator("Points");
        foreach (var kv in MisPoints())
        {
            int at = kv.Key.IndexOf('@');
            if (at > 0) Add($"{kv.Key[..at]} of {kv.Key[(at + 1)..]}", MisFlat(new JsonObject { ["monument"] = kv.Key[(at + 1)..], ["point"] = kv.Key[..at] }));
            else Add(kv.Key, JsonSerializer.Serialize("$" + kv.Key, MisJson));
        }
        p.AddSeparator("Monuments on this map");
        foreach (var n in MisMonuments().Select(m => m.name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(80))
            Add(n, MisFlat(new JsonObject { ["monument"] = n }));
        p.AddSeparator("Others");
        Add("A random land monument", "{ \"random_monument\": { \"exclude\": [\"oilrig\", \"underwater\"] } }");
        Add("Where something spawned is now (entity)", "{ \"entity\": \"carrier\", \"radius\": 12 }");
        Add("The middle of the living players", "{ \"players\": \"centre\" }");
        p.SetMeta("vals", new Godot.Collections.Array<string>(vals));
    }
    void MisInsertPlace(int id, PopupMenu p)
    {
        if (id == 9999) { _misPick = 3; MisSay("Click the map: the spot is typed at the cursor (Esc cancels)."); return; }
        var vals = p.GetMeta("vals").AsGodotArray<string>();
        if (id >= 0 && id < vals.Count) MisTypeAtCaret(vals[id]);
    }
    void MisTypeAtCaret(string text)
    {
        var box = _misLastBox ?? _misDo;
        if (box == null) return;
        box.GrabFocus(); box.InsertTextAtCaret(text);
    }

    // ================================================================ points
    void MisRenamePoint()
    {
        if (_misSync || _misPtSel == null) return;
        string nb = _misPtName.Text.Trim().Replace("@", "").Replace(" ", "_");
        int at = _misPtSel.IndexOf('@');
        string nk = at > 0 ? nb + _misPtSel[at..] : nb;
        if (nb.Length == 0 || nk == _misPtSel) { MisRefreshPointFields(); return; }
        var pts = MisPoints();
        if (pts.ContainsKey(nk)) { MisSay($"There is already a point {nk}."); MisRefreshPointFields(); return; }
        var items = pts.ToList(); pts.Clear();
        foreach (var kv in items) pts[kv.Key == _misPtSel ? nk : kv.Key] = kv.Value;
        _misPtSel = nk; MisChanged(); MisRefreshAll();
    }
    void MisPointFieldsChanged()
    {
        if (_misSync || _misPtSel == null || MisPoints()[_misPtSel] is not JsonObject pv) return;
        string vk = pv.ContainsKey("offset") || pv.ContainsKey("monument") ? "offset" : pv.ContainsKey("pos") ? "pos" : "unity";
        MisSet(pv, vk, MisVec(_misPtNum[0].Value, _misPtNum[1].Value, _misPtNum[2].Value), "monument");
        if (_misPtFacing.ButtonPressed) MisSet(pv, "yaw", MisR(MisWrap((float)_misPtNum[3].Value), 1), vk); else pv.Remove("yaw");
        if (_misPtGround.ButtonPressed) pv.Remove("ground"); else pv["ground"] = false;
        _misPtNum[3].Editable = _misPtFacing.ButtonPressed;
        MisChanged(); MisRefreshPointList();
    }
    void MisGoToPoint()
    {
        if (_misPtSel == null || MisPoints()[_misPtSel] is not JsonObject pv) return;
        var w = MisPointWorld(pv, MisMonuments(), out string why, out _);
        if (w == null) { MisSay($"{_misPtSel}: {why}."); return; }
        FocusEntity(w.Value, 25f);
    }
    void MisPlaceNeeded(int i)
    {
        if (i < 0 || i >= _misNeeds.Count) return;
        var (pt, mon, here) = _misNeeds[i];
        if (!here) { MisSay($"There is no {mon} on this map: open a map with one to place {pt}@{mon}."); return; }
        _misPick = 1; _misPickName = pt; _misPickMon = mon;
        var m = MisFindMon(MisMonuments(), mon);
        if (m != null) FocusEntity(m.Value.ins.Node.GlobalPosition, 90f);
        MisSay($"Click on the {mon} where {pt} goes (Esc cancels).");
    }

    // Main._UnhandledInput: Esc cancels a pick, a left click on the map does it.
    bool MisInput(InputEvent e)
    {
        if (_misPick == 0 || _misWin == null || !_misWin.Visible) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape) { _misPick = 0; MisSay("Cancelled."); return true; }
        if (e is not InputEventMouseButton mb || mb.ButtonIndex != MouseButton.Left || !mb.Pressed || _captured || _cam == null) return false;
        var o = _cam.ProjectRayOrigin(mb.Position); var d = _cam.ProjectRayNormal(mb.Position);
        if (!BpRaySolid(o, d, 6000f, out _, out var hit, out _, out _, out _, -1)) { MisSay("Nothing there to click on."); return true; }
        float lookYaw = Mathf.RadToDeg(Mathf.Atan2(d.X, -d.Z));
        MisPickAt(hit, lookYaw);
        return true;
    }

    // What a pick at `hit` (Godot space) does. lookYaw: the camera's facing, degrees clockwise from Unity +z.
    public string MisPickAt(Vector3 hit, float lookYaw)
    {
        int mode = _misPick; _misPick = 0;
        var u = MisVec(hit.X, hit.Y, -hit.Z);
        if (mode == 3) { MisTypeAtCaret(MisFlat(new JsonObject { ["unity"] = u })); MisSay("Typed the spot."); return "typed"; }
        if (mode == 4) { _misStart.Selected = 1; _misStartAt.Text = MisFlat(new JsonObject { ["unity"] = u }); _misStartAt.EmitSignal(LineEdit.SignalName.TextChanged, _misStartAt.Text); return "start"; }
        var mons = MisMonuments();
        (string name, string path, Inst ins)? mon = null;
        if (_misPickMon != null)
        {
            mon = MisFindMon(mons, _misPickMon);
            // a point of that monument has to be on it (or within 30 m of its box)
            if (mon == null || !InstanceAabb(mon.Value.ins, out var mb) || !mb.Grow(30f).HasPoint(hit))
            { _misPick = mode; MisSay($"That is not on the {_misPickMon}: click on it (Esc cancels)."); return "not on " + _misPickMon; }
        }
        else if (!_misPtWorld.ButtonPressed)
        {
            // the smallest monument whose box holds the spot (2 m of slack)
            float best = float.MaxValue;
            foreach (var m in mons)
            {
                if (!InstanceAabb(m.ins, out var bb) || !bb.Grow(2f).HasPoint(hit)) continue;
                float vol = bb.Size.X * bb.Size.Y * bb.Size.Z;
                if (vol < best) { best = vol; mon = m; }
            }
        }
        JsonObject pv;
        string monName = null;
        if (mon != null)
        {
            monName = _misPickMon ?? mon.Value.name;
            var ins = mon.Value.ins;
            var l = MisMonBasis(ins).Transposed() * (hit - ins.Node.GlobalPosition);
            pv = new JsonObject { ["monument"] = monName, ["offset"] = MisVec(l.X, l.Y, -l.Z) };
        }
        else pv = new JsonObject { ["unity"] = u };
        var pts = MisPoints();
        string key;
        if (mode == 2 && _misPtSel != null && pts[_misPtSel] is JsonObject old)
        {
            // moved: keeps its name and options; a point moved off its monument (or onto one) changes kind
            int at = _misPtSel.IndexOf('@'); string b = at > 0 ? _misPtSel[..at] : _misPtSel;
            key = monName != null ? $"{b}@{monName}" : b;
            foreach (var kv in old.ToList()) if (kv.Key is "yaw" or "ground" or "radius") { old.Remove(kv.Key); pv[kv.Key] = kv.Value; }
            if (pv["yaw"] is JsonNode yn && MisNum(yn) is double yv)
            {
                // the facing stays the same in the world
                float wy = (float)yv + (old["monument"] != null && MisFindMon(mons, MisStr(old["monument"])) is { } om ? MisMonYaw(om.ins) : 0f);
                pv["yaw"] = MisR(MisWrap(wy - (mon != null ? MisMonYaw(mon.Value.ins) : 0f)), 1);
            }
            if (key != _misPtSel && pts.ContainsKey(key)) { MisSay($"There is already a point {key}."); return "exists"; }
            var items = pts.ToList(); pts.Clear();
            foreach (var kv in items) { if (kv.Key == _misPtSel) { kv.Value.AsObject().Clear(); pts[key] = pv; } else pts[kv.Key] = kv.Value; }
        }
        else
        {
            string b = _misPickName ?? "point";
            key = monName != null ? $"{b}@{monName}" : b;
            if (_misPickName == null || pts.ContainsKey(key)) { int n = 1; while (pts.ContainsKey(key)) { n++; key = monName != null ? $"{b}{n}@{monName}" : $"{b}{n}"; } }
            // a facing is stored only when Facing is ticked: the look direction waits in the Facing box
            _misPtNum[3].SetValueNoSignal(MisR(MisWrap(lookYaw - (mon != null ? MisMonYaw(mon.Value.ins) : 0f)), 1));
            pts[key] = pv;
        }
        _misPickName = null; _misPickMon = null;
        _misPtSel = key; MisChanged(); MisRefreshAll();
        if (mode != 2) { _misPtName.GrabFocus(); _misPtName.SelectAll(); }
        string res = mon != null ? $"{key}: offset {MisFlat(pv["offset"])} in {monName}'s frame" : $"{key}: fixed spot {MisFlat(u)} on this map";
        MisSay(res + (mode == 2 ? "" : ". Type its name and press Enter."));
        MisLast = res;
        return res;
    }

    // ================================================================ refresh
    void MisRefreshAll()
    {
        if (_misWin == null) return;
        _misSync = true;
        try
        {
            _misId.Text = MisStr(_mis["id"]) ?? ""; _misName.Text = MisStr(_mis["name"]) ?? "";
            if (_misDesc.Text != (MisStr(_mis["description"]) ?? "")) _misDesc.Text = MisStr(_mis["description"]) ?? "";
            _misPMin.Value = MisNum(_mis["players"]?["min"]) ?? 0; _misPMax.Value = MisNum(_mis["players"]?["max"]) ?? 0;
            var st = _mis["start"] as JsonObject;
            bool ground = MisStr(st?["type"]) == "ground";
            _misStart.Selected = ground ? 1 : 0;
            var at = st?["at"];
            string atText = at == null ? "" : MisStr(at) is string s ? s.TrimStart('$') : MisFlat(at);
            if (!_misStartAt.HasFocus()) _misStartAt.Text = atText;
            _misStartAt.Editable = ground;
            string Vid(string key, string src) => MisStr(_mis[key]) is string n ? n + (src != null ? $"  ←  {src}" : MisVideoBeside(n) is string f ? "  (beside the mission file)" : "  (not found: choose the file)") : "none";
            _misIntroLbl.Text = Vid("intro", _misIntroSrc); _misOutroLbl.Text = Vid("outro", _misOutroSrc);
            _misIntroLbl.TooltipText = _misIntroLbl.Text; _misOutroLbl.TooltipText = _misOutroLbl.Text;
            if (!_misFail.HasFocus()) { _misFail.Text = _mis["fail"] is JsonNode f ? MisFormat(f, 0, 90) : ""; _misBoxErr.Remove(_misFail); }
            _misWhere.Selected = _misFile != null && !_misFile.Replace('\\', '/').Contains(".missions/", StringComparison.OrdinalIgnoreCase) ? 1 : _misWhere.Selected;
            _misFileLbl.Text = _misFile ?? "not saved yet"; _misFileLbl.TooltipText = _misFileLbl.Text;
        }
        finally { _misSync = false; }
        MisRefreshPointList(); MisRefreshPointFields(); MisRefreshStageList(); MisRefreshStageFields(); MisShowBoxErr();
        _misCheckAt = 1;
    }
    string MisVideoBeside(string name)
    {
        if (_misFile == null || string.IsNullOrEmpty(name)) return null;
        string p = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_misFile) ?? "", name);
        return System.IO.File.Exists(p) ? p : null;
    }

    void MisRefreshPointList()
    {
        if (_misPts == null) return;
        var mons = MisMonuments();
        _misPts.Clear();
        foreach (var kv in MisPoints())
        {
            var pv = kv.Value as JsonObject;
            var w = pv != null ? MisPointWorld(pv, mons, out string why, out _) : null;
            string where = pv == null ? "not a place" : pv["monument"] != null ? $"{MisFlat(pv["offset"])} in {MisStr(pv["monument"])}" : pv["unity"] != null ? $"fixed spot {MisFlat(pv["unity"])}" : MisFlat(pv);
            int i = _misPts.AddItem($"{kv.Key}    {where}{(pv?["yaw"] != null ? $"   facing {MisFlat(pv["yaw"])}°" : "")}{(w == null ? "   (not on this map)" : "")}");
            _misPts.SetItemMetadata(i, kv.Key);
            if (w == null) _misPts.SetItemCustomFgColor(i, MisWarnCol);
            if (kv.Key == _misPtSel) _misPts.Select(i);
        }
        if (_misPtSel != null && !MisPoints().ContainsKey(_misPtSel)) _misPtSel = null;
        _misTabs?.SetTabTitle(1, $"Points ({MisPoints().Count})");
    }

    void MisRefreshPointFields()
    {
        if (_misPtName == null) return;
        _misSync = true;
        try
        {
            var pv = _misPtSel != null ? MisPoints()[_misPtSel] as JsonObject : null;
            foreach (var c in new Control[] { _misPtName, _misPtFacing, _misPtGround }.Concat(_misPtNum))
            { if (c is LineEdit le) le.Editable = pv != null; else if (c is SpinBox sb) sb.Editable = pv != null; else if (c is BaseButton bb) bb.Disabled = pv == null; }
            if (pv == null) { _misPtName.Text = ""; _misPtInfo.Text = "Select a point, or Add Point and click the map."; return; }
            int at = _misPtSel.IndexOf('@');
            _misPtName.Text = at > 0 ? _misPtSel[..at] : _misPtSel;
            bool mon = pv["monument"] != null;
            MisVecOf(mon ? pv["offset"] : pv["unity"] ?? pv["pos"], out var v);
            for (int k = 0; k < 3; k++) _misPtNum[k].SetValueNoSignal(v[k]);
            _misPtNum[0].TooltipText = mon ? "Right of the monument's origin (m, its own x)" : "x (Unity, as the editor shows it)";
            _misPtNum[1].TooltipText = mon ? "Above the monument's origin (m)" : "y (height)";
            _misPtNum[2].TooltipText = mon ? "Forward of the monument's origin (m, its own z)" : "z (Unity, as the editor shows it)";
            bool facing = pv["yaw"] != null;
            _misPtFacing.ButtonPressed = facing;
            if (facing) _misPtNum[3].SetValueNoSignal(MisNum(pv["yaw"]) ?? 0);
            _misPtNum[3].Editable = facing;
            _misPtGround.ButtonPressed = pv["ground"] is not JsonValue g || !g.TryGetValue(out bool gb) || gb;
            var w = MisPointWorld(pv, MisMonuments(), out string why, out _);
            _misPtInfo.Text = mon
                ? $"A point of {MisStr(pv["monument"])}: stages use it as {{ \"monument\": \"{MisStr(pv["monument"])}\", \"point\": \"{_misPtName.Text}\" }} (or with \"$var\" for the monument). " + (w != null ? $"Here at {w.Value.X:0.0}, {w.Value.Y:0.0}, {-w.Value.Z:0.0}." : why + ".")
                : $"A fixed spot of this map: stages use it as \"${_misPtName.Text}\". It only fits this map.";
        }
        finally { _misSync = false; }
    }

    void MisRefreshStageList()
    {
        if (_misStages == null) return;
        var a = MisStagesArr();
        _misStages.Clear();
        for (int i = 0; i < a.Count; i++)
        {
            var s = a[i] as JsonObject;
            _misStages.AddItem($"{i + 1}. {MisStr(s?["id"]) ?? "?"}");
            _misStages.SetItemTooltip(i, MisStr(s?["objective"]) ?? "");
        }
        _misStSel = Math.Clamp(_misStSel, a.Count > 0 ? 0 : -1, a.Count - 1);
        if (_misStSel >= 0) _misStages.Select(_misStSel);
        _misTabs?.SetTabTitle(2, $"Stages ({a.Count})");
    }

    void MisRefreshStageFields()
    {
        if (_misStId == null) return;
        _misSync = true;
        try
        {
            var s = MisStage();
            foreach (var b in new[] { _misDo, _misUntil, _misThen }) { b.Editable = s != null; _misBoxErr.Remove(b); }
            _misStId.Editable = _misStObj.Editable = s != null;
            _misStId.Text = MisStr(s?["id"]) ?? ""; _misStObj.Text = MisStr(s?["objective"]) ?? "";
            _misDo.Text = s?["do"] is JsonNode d ? MisFormat(d, 0, 80) : "";
            _misUntil.Text = s?["until"] is JsonNode u ? MisFormat(u, 0, 80) : "";
            _misThen.Text = s?["then"] is JsonNode t ? MisFormat(t, 0, 80) : "";
        }
        finally { _misSync = false; }
        MisShowBoxErr();
    }

    // ================================================================ checks
    void MisRunChecks()
    {
        var o = new List<(int, string)>();   // 0 ok, 1 warning, 2 error
        _misNeeds = new();
        var mons = world != null ? MisMonuments() : null;
        string id = MisStr(_mis["id"]) ?? "";
        if ((MisNum(_mis["format"]) ?? 0) != 1) o.Add((2, "\"format\" must be 1."));
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) o.Add((2, "The id must be letters, digits and _ only."));
        if (string.IsNullOrWhiteSpace(MisStr(_mis["name"]))) o.Add((1, "The mission has no name."));
        foreach (var kv in _misBoxErr) o.Add((2, $"{(kv.Key == _misFail ? "Fail when" : "Stage " + (MisStr(MisStage()?["id"]) ?? "?"))}: {kv.Value} (not saved into the mission until it is fixed)"));
        var stages = MisStagesArr().OfType<JsonObject>().ToList();
        if (stages.Count == 0) o.Add((2, "The mission has no stages."));
        var stageIds = new HashSet<string>(); var ids = new Dictionary<string, string>(); var refs = new List<(string id, string where)>();
        var vars = new HashSet<string>(); var picks = new Dictionary<string, List<string>>(); var texts = new List<(string text, string where)>(); var gotos = new List<(string id, string where)>();
        var places = new List<(JsonNode p, string where)>();
        foreach (var s in stages)
        {
            string sid = MisStr(s["id"]) ?? "";
            if (sid.Length == 0) o.Add((2, "A stage has no id."));
            else if (!stageIds.Add(sid)) o.Add((2, $"Two stages are called {sid}."));
            if (string.IsNullOrWhiteSpace(MisStr(s["objective"]))) o.Add((1, $"Stage {sid}: no objective (the players see nothing to do)."));
            else texts.Add((MisStr(s["objective"]), $"stage {sid}"));
            if (s["until"] is not JsonObject) o.Add((2, $"Stage {sid}: no Until condition (the stage would never end)."));
            foreach (var key in new[] { "do", "then" })
            {
                if (s[key] == null) continue;
                if (s[key] is not JsonArray a) { o.Add((2, $"Stage {sid}: {key} must be a list.")); continue; }
                foreach (var x in a) MisCheckAction(x, $"stage {sid} ({key})", o, ids, refs, vars, picks, texts, gotos, places);
            }
            if (s["until"] is JsonObject u) MisCheckCond(u, $"stage {sid} (until)", o, refs, places);
            foreach (var kv in s) if (kv.Key is not ("id" or "objective" or "do" or "until" or "then")) o.Add((1, $"Stage {sid}: unknown key \"{kv.Key}\" (the engine ignores it)."));
        }
        if (_mis["fail"] is JsonArray fl)
            foreach (var f in fl)
            {
                if (f is not JsonObject fo || fo["when"] is not JsonObject w) { o.Add((2, "Fail when: each entry is { \"when\": <condition>, \"text\": \"…\" }.")); continue; }
                MisCheckCond(w, "fail", o, refs, places);
            }
        else if (_mis["fail"] != null) o.Add((2, "Fail when must be a list."));
        if (_mis["start"] is JsonObject st && MisStr(st["type"]) == "ground")
        {
            if (st["at"] == null) o.Add((2, "A ground start needs a place."));
            else places.Add((st["at"], "start"));
        }
        foreach (var (r, where) in refs) if (!ids.ContainsKey(r) && !ids.ContainsKey(r.Split('.')[0] + ".drop") ) o.Add((1, $"{Cap(where)}: \"{r}\" is never spawned in this mission (the condition stays false)."));
        foreach (var (g, where) in gotos) if (!stageIds.Contains(g)) o.Add((2, $"{Cap(where)}: goto \"{g}\": there is no such stage."));
        foreach (var (t, where) in texts)
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(t ?? "", @"\{(\w+)\}"))
                if (!vars.Contains(m.Groups[1].Value)) o.Add((1, $"{Cap(where)}: {{{m.Groups[1].Value}}} is not set by any \"set\"."));
        // places: monuments and named points on this map
        var pts = MisPoints();
        var needSeen = new HashSet<string>();
        List<string> Cands(string m, string where)
        {
            if (m == null) return new();
            if (!m.StartsWith("$")) return new() { m };
            string v = m[1..];
            if (picks.TryGetValue(v, out var l)) return l;
            if (!vars.Contains(v)) o.Add((1, $"{Cap(where)}: {m} is not set by any \"set\"."));
            return new();
        }
        foreach (var (p, where) in places)
        {
            if (p is JsonValue pvs && MisStr(pvs) is string ps)
            {
                string nm = ps.StartsWith("$") ? ps[1..] : ps;
                if (pts[nm] is JsonObject pt)
                {
                    if (mons != null && MisPointWorld(pt, mons, out string why, out _) == null) o.Add((2, $"{Cap(where)}: point {nm}: {why}."));
                }
                else if (!vars.Contains(nm)) o.Add((2, $"{Cap(where)}: \"{ps}\" is neither a point nor a variable."));
                continue;
            }
            if (p is not JsonObject po) continue;
            string mon = MisStr(po["monument"]); string pointName = MisStr(po["point"]);
            if (mon == null) continue;
            var cands = Cands(mon, where);
            int ok = 0; var missing = new List<string>();
            foreach (var c in cands)
            {
                bool here = mons == null || MisFindMon(mons, c) != null;
                bool good = here;
                if (pointName != null)
                {
                    string key = $"{pointName}@{c}";
                    if (!pts.ContainsKey(key)) { good = false; if (needSeen.Add(key)) _misNeeds.Add((pointName, c, mons != null && here)); missing.Add($"point {key}"); }
                }
                if (!here) missing.Add($"{c} (not on this map)");
                if (good) ok++;
            }
            if (cands.Count == 0) continue;
            if (ok == 0) o.Add((2, $"{Cap(where)}: cannot run here: {string.Join(", ", missing.Distinct())} missing."));
            else if (missing.Count > 0) o.Add((1, $"{Cap(where)}: {ok} of {cands.Count} choices can run here; missing {string.Join(", ", missing.Distinct())}."));
        }
        foreach (var key in new[] { "intro", "outro" })
            if (MisStr(_mis[key]) is string vn)
            {
                string src = key == "intro" ? _misIntroSrc : _misOutroSrc;
                if (src != null && !System.IO.File.Exists(src)) o.Add((2, $"The {(key == "intro" ? "intro" : "end")} video {src} is gone."));
                else if (src == null && MisVideoBeside(vn) == null) o.Add((1, $"The {(key == "intro" ? "intro" : "end")} video {vn} is not beside the mission file: choose it, or the mission runs without it."));
                else if (src != null && new System.IO.FileInfo(src).Length > 64L << 20) o.Add((1, $"The {(key == "intro" ? "intro" : "end")} video is over 64 MB: the game does not play it."));
            }
        foreach (var kv in pts)
            if (kv.Value is not JsonObject) o.Add((2, $"Point {kv.Key} is not a place."));
            else if (kv.Key.Contains('@') && MisStr(kv.Value["monument"]) is string pm && !kv.Key.EndsWith("@" + pm)) o.Add((1, $"Point {kv.Key}: its name ends in @{kv.Key[(kv.Key.IndexOf('@') + 1)..]} but it is a point of {pm}."));
        if (world == null) o.Add((1, "No map is open: the monuments and points were not checked."));
        _misIssues = o.Select(x => (x.Item1, Cap(x.Item2))).ToList();
        static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    void MisCheckAction(JsonNode n, string where, List<(int, string)> o, Dictionary<string, string> ids, List<(string, string)> refs, HashSet<string> vars,
        Dictionary<string, List<string>> picks, List<(string, string)> texts, List<(string, string)> gotos, List<(JsonNode, string)> places)
    {
        if (n is not JsonObject a || a.Count == 0) { o.Add((2, $"{where}: an action must be an object {{ … }}.")); return; }
        string kind = a.First().Key;
        if (!MisActions.Contains(kind)) { o.Add((2, $"{where}: unknown action \"{kind}\" (the engine would not offer the mission).")); return; }
        void Def(string id) { if (id == null) return; if (ids.TryGetValue(id, out var w)) o.Add((2, $"{where}: id \"{id}\" is used twice (also {w}).")); else ids[id] = where; }
        string sv = MisStr(a[kind]);
        switch (kind)
        {
            case "spawn":
                if (!MisSpawnKinds.Contains(sv)) o.Add((2, $"{where}: spawn \"{sv}\": must be one of {string.Join(", ", MisSpawnKinds)}."));
                Def(MisStr(a["id"]));
                if (a["at"] != null) places.Add((a["at"], where)); else if (sv != "bradley") o.Add((2, $"{where}: spawn {sv} needs \"at\"."));
                if (a["respawn"] is JsonObject rs && rs["at"] != null) places.Add((rs["at"], where + " respawn"));
                if (MisStr(a["marker"]) is string mk) texts.Add((mk, where));
                if (sv == "item" && MisStr(a["item"]) == null) o.Add((2, $"{where}: spawn item needs \"item\"."));
                break;
            case "call":
                if (sv != "ch47") o.Add((2, $"{where}: call \"{sv}\": only \"ch47\"."));
                string cid = MisStr(a["id"]); Def(cid);
                if (cid != null && a["drop"] != null) ids[cid + ".drop"] = where;
                if (a["to"] != null) places.Add((a["to"], where)); else o.Add((2, $"{where}: call ch47 needs \"to\"."));
                break;
            case "marker":
                texts.Add((sv, where));
                if (MisStr(a["id"]) is string mid) Def(mid);
                if (a["at"] != null) places.Add((a["at"], where)); else o.Add((2, $"{where}: a marker needs \"at\"."));
                break;
            case "unmark": case "remove": if (sv != null) refs.Add((sv, where)); break;
            case "set":
                if (sv == null) { o.Add((2, $"{where}: set needs a variable name.")); break; }
                vars.Add(sv);
                if (a["pick"] is JsonArray pk) { var l = pk.Select(MisStr).Where(x => x != null).ToList(); if (l.Count == 0) o.Add((2, $"{where}: set {sv}: pick has nothing to pick.")); picks[sv] = l; }
                else if (a["place"] != null) places.Add((a["place"], where));
                else if (a["from"] != null) { if (MisStr(a["from"]) is string f && !vars.Contains(f)) o.Add((1, $"{where}: set {sv} from {f}: {f} is not set before.")); }
                else if (a["value"] == null) o.Add((2, $"{where}: set {sv} needs pick, value, place or from."));
                break;
            case "say": texts.Add((sv, where)); break;
            case "goto": if (sv != null) gotos.Add((sv, where)); break;
        }
    }

    void MisCheckCond(JsonNode n, string where, List<(int, string)> o, List<(string, string)> refs, List<(JsonNode, string)> places)
    {
        if (n is not JsonObject c || c.Count == 0) { o.Add((2, $"{where}: a condition must be an object {{ … }}.")); return; }
        string kind = c.First().Key;
        if (!MisConds.Contains(kind)) { o.Add((2, $"{where}: unknown condition \"{kind}\" (the engine would not offer the mission).")); return; }
        switch (kind)
        {
            case "dead": case "destroyed": case "started": case "opened": case "landed": case "aboard": if (MisStr(c[kind]) is string r) refs.Add((r, where)); break;
            case "near": places.Add((c["near"], where)); break;
            case "all": case "any":
                if (c[kind] is JsonArray l) foreach (var x in l) MisCheckCond(x, where, o, refs, places);
                else o.Add((2, $"{where}: {kind} needs a list of conditions."));
                break;
            case "not": MisCheckCond(c["not"], where, o, refs, places); break;
        }
    }

    void MisShowChecks()
    {
        if (_misCheck == null) return;
        int err = _misIssues.Count(x => x.lvl == 2), warn = _misIssues.Count(x => x.lvl == 1);
        var sb = new StringBuilder();
        string Esc(string s) => s.Replace("[", "[lb]");
        if (err == 0 && warn == 0) sb.Append($"[color=#{MisOkCol.ToHtml(false)}]No problems found.[/color]\n");
        foreach (var (lvl, msg) in _misIssues.OrderByDescending(x => x.lvl))
            sb.Append($"[color=#{(lvl == 2 ? MisErrCol : MisWarnCol).ToHtml(false)}]{(lvl == 2 ? "Error" : "Warning")}:[/color] {Esc(msg)}\n");
        _misCheck.Text = sb.ToString();
        _misTabs.SetTabTitle(3, err > 0 ? $"Check ({err} errors)" : warn > 0 ? $"Check ({warn} warnings)" : "Check");
        if (_misStatus != null && _misPick == 0)
        {
            _misStatus.Text = err > 0 ? $"{err} error{(err == 1 ? "" : "s")}, {warn} warning{(warn == 1 ? "" : "s")}: see the Check tab." : warn > 0 ? $"{warn} warning{(warn == 1 ? "" : "s")}: see the Check tab." : "No problems found.";
            _misStatus.Modulate = err > 0 ? MisErrCol : warn > 0 ? MisWarnCol : MisOkCol;
        }
        if (_misNeed != null)
        {
            _misNeed.Clear();
            foreach (var (pt, mon, here) in _misNeeds) { int i = _misNeed.AddItem($"{pt}@{mon}{(here ? "" : "   (no " + mon + " on this map)")}"); if (!here) _misNeed.SetItemCustomFgColor(i, MisWarnCol); }
            if (_misNeeds.Count == 0) _misNeed.AddItem("none");
        }
    }

    // ================================================================ map drawing and the tick
    void MisTick()
    {
        if (!IsInsideTree()) return;
        bool show = _misWin != null && _misWin.Visible && world != null;
        if (!show) { if (_misViz != null && IsInstanceValid(_misViz)) _misViz.Visible = false; return; }
        ulong now = Time.GetTicksMsec();
        if (_misCheckAt != 0 && now >= _misCheckAt) { _misCheckAt = 0; MisRunChecks(); MisShowChecks(); }
        string sig = $"{_misVizSig}|{_misPtSel}|{instances.Count}|{world.GetInstanceId()}";
        if (_misViz != null && IsInstanceValid(_misViz) && _misViz.GetParent() == world && _misVizSig != null && _misViz.GetMeta("sig").AsString() == sig) { _misViz.Visible = true; return; }
        if (_misViz != null && IsInstanceValid(_misViz)) _misViz.QueueFree();
        _misVizSig = "v";
        _misViz = new Node3D { Name = "MissionPoints" };
        _misViz.SetMeta("sig", $"v|{_misPtSel}|{instances.Count}|{world.GetInstanceId()}");
        world.AddChild(_misViz);
        var im = new ImmediateMesh();
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, RenderPriority = 10 };
        _misViz.AddChild(new MeshInstance3D { Mesh = im, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        var mons = MisMonuments();
        bool any = false;
        foreach (var kv in MisPoints())
        {
            if (kv.Value is not JsonObject pv) continue;
            var w = MisPointWorld(pv, mons, out _, out float yaw);
            if (w == null) continue;
            if (!any) { im.SurfaceBegin(Mesh.PrimitiveType.Lines); any = true; }
            var p = w.Value; var col = kv.Key == _misPtSel ? MisSelCol : MisPtCol; float r = 0.8f;
            void L(Vector3 a, Vector3 b) { im.SurfaceSetColor(col); im.SurfaceAddVertex(a); im.SurfaceSetColor(col); im.SurfaceAddVertex(b); }
            L(p, p + Vector3.Up * 4f);
            Vector3 e = p + new Vector3(r, 0, 0), wv = p - new Vector3(r, 0, 0), n = p + new Vector3(0, 0, -r), s = p + new Vector3(0, 0, r);
            L(e, n); L(n, wv); L(wv, s); L(s, e);
            if (!float.IsNaN(yaw))
            {
                float a = Mathf.DegToRad(yaw); var f = new Vector3(Mathf.Sin(a), 0, -Mathf.Cos(a));   // Unity yaw → Godot direction
                var side = new Vector3(-f.Z, 0, f.X);
                L(p, p + f * 3f); L(p + f * 3f, p + f * 2.2f + side * 0.5f); L(p + f * 3f, p + f * 2.2f - side * 0.5f);
            }
            _misViz.AddChild(new Label3D { Text = kv.Key, Position = p + Vector3.Up * 4.6f, FontSize = 22, PixelSize = 0.0012f, FixedSize = true, NoDepthTest = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, OutlineSize = 6, Modulate = col, RenderPriority = 20, OutlineRenderPriority = 19 });
        }
        if (any) im.SurfaceEnd();
    }

    // ================================================================ files
    void MisNewFrom(int which)
    {
        _mis = which switch { 1 => MisParseObj(MisOilRig), 2 => MisParseObj(MisBradley), _ => MisNew() };
        if (_mis["points"] == null) MisSet(_mis, "points", new JsonObject(), "outro", "intro", "start");
        _misFile = null; _misIntroSrc = _misOutroSrc = null; _misPtSel = null; _misStSel = 0; _misBoxErr.Clear(); _misDirty = false;
        MisRefreshAll(); MisChanged();
        MisSay(which == 1 ? "The oil rig mission: its points (crate_door, deck, crate, helipad of each rig) are listed on the Points tab to place." : which == 2 ? "The Bradley mission: it needs no points." : "A new mission.");
    }

    FileDialog _misDlg;
    void MisPickFile(string title, string[] filters, bool save, Action<string> picked, string dir = null, string file = null)
    {
        _misDlg?.QueueFree();
        _misDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = save ? FileDialog.FileModeEnum.SaveFile : FileDialog.FileModeEnum.OpenFile, Title = title, Filters = filters, OkButtonText = save ? "Save" : "Open" };
        try { if (dir != null && System.IO.Directory.Exists(dir)) _misDlg.CurrentDir = dir; if (file != null) _misDlg.CurrentFile = file; } catch { }
        _misDlg.FileSelected += p => { _misDlg.Hide(); picked(p); };
        AddChild(_misDlg);
        _misDlg.PopupCenteredRatio(0.7f);
    }
    void MisPickDir(string title, Action<string> picked)
    {
        _misDlg?.QueueFree();
        _misDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, Title = title };
        _misDlg.DirSelected += p => { _misDlg.Hide(); picked(p); };
        AddChild(_misDlg);
        _misDlg.PopupCenteredRatio(0.7f);
    }
    string MisMapDir() => string.IsNullOrEmpty(MapFile) ? null : MapFile + ".missions";

    void MisOpenUi() => MisPickFile("Open a mission", new[] { "*.json ; Mission" }, false, p => { var r = MisOpen(p); if (!r.StartsWith("ok")) Notify("Mission Creator: " + r, LogWarn); }, MisMapDir());

    public string MisOpen(string path)
    {
        try
        {
            var o = MisParseObj(System.IO.File.ReadAllText(path));
            if (_misWin == null) MisBuild();
            _mis = o; _misFile = path.Replace('\\', '/'); _misIntroSrc = _misOutroSrc = null; _misPtSel = null; _misStSel = 0; _misBoxErr.Clear(); _misDirty = false;
            if (_mis["points"] == null) MisSet(_mis, "points", new JsonObject(), "outro", "intro", "start");
            MisRefreshAll(); MisRunChecks(); MisShowChecks();
            return $"ok {MisStagesArr().Count} stages, {MisPoints().Count} points";
        }
        catch (Exception e) { return "can't read " + System.IO.Path.GetFileName(path) + ": " + e.Message; }
    }

    void MisSaveUi(bool saveAs)
    {
        if (_misBoxErr.Count > 0) { Notify("Mission Creator: fix the box marked red first (it is not valid JSON).", LogWarn); return; }
        string id = MisStr(_mis["id"]) ?? "";
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) { Notify("Mission Creator: give the mission an id of letters, digits and _ first.", LogWarn); _misTabs.CurrentTab = 0; return; }
        if (!saveAs && _misFile != null) { MisSaveReport(MisSaveTo(_misFile)); return; }
        if (saveAs) { MisPickFile("Save the mission as", new[] { "*.json ; Mission" }, true, p => MisSaveReport(MisSaveTo(p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? p : p + ".json")), _misFile != null ? System.IO.Path.GetDirectoryName(_misFile) : MisMapDir(), id + ".json"); return; }
        if (_misWhere.Selected == 0)
        {
            string dir = MisMapDir();
            if (dir == null) { Notify("Mission Creator: save the map first (its missions go in a folder beside it), or choose Any map.", LogWarn); return; }
            MisSaveReport(MisSaveTo(System.IO.Path.Combine(dir, id + ".json")));
        }
        else MisPickDir("Folder for the mission (the server's missions/)", d => MisSaveReport(MisSaveTo(System.IO.Path.Combine(d, id + ".json"))));
    }
    void MisSaveReport(string r)
    {
        if (r.StartsWith("ok")) { Notify("Saved the mission: " + r[3..], LogNotice, null, true); MisSay("Saved " + r[3..]); }
        else Notify("Mission Creator: " + r, LogWarn);
    }

    public string MisSaveTo(string path)
    {
        try
        {
            path = path.Replace('\\', '/');
            string dir = System.IO.Path.GetDirectoryName(path) ?? ".";
            System.IO.Directory.CreateDirectory(dir);
            string id = MisStr(_mis["id"]) ?? "mission";
            var copied = new List<string>();
            foreach (var (key, suffix) in new[] { ("intro", "_intro"), ("outro", "_end") })
            {
                string src = key == "intro" ? _misIntroSrc : _misOutroSrc;
                if (src == null)
                {
                    // a video beside the file it was opened from goes along to the new place
                    if (MisStr(_mis[key]) is string vn && MisVideoBeside(vn) is string old && System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(old)) != System.IO.Path.GetFullPath(dir))
                    { System.IO.File.Copy(old, System.IO.Path.Combine(dir, vn), true); copied.Add(vn); }
                    continue;
                }
                string name = id + suffix + System.IO.Path.GetExtension(src).ToLowerInvariant(), dst = System.IO.Path.Combine(dir, name);
                if (System.IO.Path.GetFullPath(src) != System.IO.Path.GetFullPath(dst)) { System.IO.File.Copy(src, dst, true); copied.Add(name); }
                _mis[key] = name;
                if (key == "intro") _misIntroSrc = null; else _misOutroSrc = null;
            }
            var outObj = (JsonObject)_mis.DeepClone();
            if (outObj["points"] is JsonObject p && p.Count == 0) outObj.Remove("points");
            System.IO.File.WriteAllText(path, MisFormat(outObj) + "\n", new UTF8Encoding(false));
            _misFile = path; _misDirty = false;
            MisRefreshAll();
            GD.Print($"[mission] saved {path} stages={MisStagesArr().Count} points={MisPoints().Count} videos=[{string.Join(", ", copied)}]");
            return $"ok {path}{(copied.Count > 0 ? $" (and {string.Join(", ", copied)})" : "")}";
        }
        catch (Exception e) { return "save failed: " + e.Message; }
    }

    string MisPtFieldsText() => $"{_misPtSel}: name='{_misPtName.Text}' num=({_misPtNum[0].Value},{_misPtNum[1].Value},{_misPtNum[2].Value}) facing={_misPtFacing.ButtonPressed} yaw={_misPtNum[3].Value} ground={_misPtGround.ButtonPressed} json={MisFlat(MisPoints()[_misPtSel ?? ""])} info={_misPtInfo.Text}";
}
