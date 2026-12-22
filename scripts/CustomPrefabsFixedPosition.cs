using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// procstep23: "Fixed position" for an entry of the Custom Prefabs (procedural placement) window — for prefabs that must always be
// in the same place (a city, bridges): one copy exactly at X / Z (map coordinates), on the terrain (+ height offset) or at an
// absolute Y, with a fixed yaw. Fixed entries are placed first on every run (any seed), with the entry's terrain options
// (flatten / captured height, splat, biome, alpha, topology, the members' own stamps), and block the random placements around them.
// "Pick on map": the next click on the terrain (or on the window's overview map) sets the spot.
public partial class Main
{
    static bool CpUsed(CpRule r) => r.On && (r.Count > 0 || r.Fixed);

    int _cpFixPick = -1;   // entry waiting for a pick-on-map click

    int CpPlaceFixed(PrefabBrushFile file, List<PrefabData> members, CpRule rule, int ri, float rad, CpObstacles obs, bool dry, ref int cleared, List<string> msgs)
    {
        float half = _heightSize * 0.5f, x = rule.FixX, z = -rule.FixZ;
        string name = System.IO.Path.GetFileNameWithoutExtension(rule.File);
        if (Mathf.Abs(x) > half || Mathf.Abs(z) > half) { msgs.Add($"{name}: fixed spot ({rule.FixX:F0}, {rule.FixZ:F0}) is outside the map"); return 0; }
        float? y = rule.FixOnTerrain ? null : rule.FixY;
        if (!dry && KoFixedPresent(members, x, z, rule.FixYaw)) { obs.Add(x, z, rad + rule.Clearance); _cpLast.Add(new CpPlaced { File = rule.File, X = x, Z = z, Yaw = rule.FixYaw, Radius = rad, Island = -1, Members = members.Count, Rule = ri }); msgs.Add($"{name} already at its fixed spot"); return members.Count; }   // FixedAreas.cs: a rerun does not stack a second copy
        int m = dry ? members.Count : CpPlaceOne(file, members, rule, ref x, ref z, Mathf.DegToRad(rule.FixYaw), rad, y, true);
        if (m == 0) { msgs.Add($"{name}: fixed spot, nothing placed"); return 0; }
        obs.Add(x, z, rad + rule.Clearance);   // the random placements keep clear of it
        if (GenBool("cp.cleardecor") && !dry) cleared += CpClearDecor(obs.Decor, x, z, rad);
        _cpLast.Add(new CpPlaced { File = rule.File, X = x, Z = z, Yaw = rule.FixYaw, Radius = rad, Island = -1, Members = m, Rule = ri, Dry = dry });
        msgs.Add($"{name} fixed at ({rule.FixX:F1}, {(rule.FixOnTerrain ? "terrain" : rule.FixY.ToString("F1"))}, {rule.FixZ:F1})");
        return m;
    }

    // ---------------------------------------------------------------- the entry's "Fixed position" block (CpWinEntryBody hook)
    void CpFixSection(VBoxContainer body, int idx, CpRule r, System.Action save)
    {
        var on = new CheckBox { Name = "FixOn", Text = "Fixed position (always exactly here, placed before the random ones)", ButtonPressed = r.Fixed,
            TooltipText = "For prefabs that must always be in the same place, like a city or bridges: one copy at this spot on every generation, whatever the seed. Its terrain options below apply there; the random placements keep clear of it. Count, spacing and the Where rules are not used." };
        on.Toggled += b =>
        {
            r.Fixed = b;
            if (b && r.FixX == 0 && r.FixZ == 0 && _cam != null) { var c = _cam.GlobalPosition; r.FixX = c.X; r.FixZ = -c.Z; }   // start at the camera
            save(); CpPmStepText(); CpWinFillChosen();
        };
        body.AddChild(on);
        if (!r.Fixed) return;
        var g = new GridContainer { Name = "FixGrid", Columns = 4 }; g.AddThemeConstantOverride("h_separation", 6);
        SpinBox Num(string label, double v, System.Action<double> set, string tip, double step = 0.1)
        {
            g.AddChild(new Label { Text = label, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass });
            var s = new SpinBox { Name = "Fix" + label.Split(' ')[0], MinValue = -100000, MaxValue = 100000, Step = step, Value = v, AllowGreater = true, AllowLesser = true, CustomMinimumSize = new Vector2(100, 0), TooltipText = tip, SelectAllOnFocus = true };
            s.ValueChanged += x => { set(x); save(); CpFixMarkers(); };
            g.AddChild(s); return s;
        }
        Num("X", r.FixX, v => r.FixX = (float)v, "Map X of the custom prefab's centre (as the Inspector shows positions)");
        Num("Z", r.FixZ, v => r.FixZ = (float)v, "Map Z of the custom prefab's centre");
        g.AddChild(new Label { Text = "On terrain" });
        var ot = new CheckBox { Name = "FixOnTerrain", ButtonPressed = r.FixOnTerrain, TooltipText = "Stand it on the ground there (+ Height offset); untick for an absolute height (bridges)" };
        g.AddChild(ot);
        var ys = Num("Y (m)", r.FixY, v => r.FixY = (float)v, "Absolute height of the custom prefab's centre (when On terrain is off)");
        ys.Editable = !r.FixOnTerrain;
        ot.Toggled += b => { r.FixOnTerrain = b; ys.Editable = !b; save(); };
        Num("Yaw (°)", r.FixYaw, v => r.FixYaw = (float)v, "Turn of the custom prefab at its fixed spot", 1);
        body.AddChild(g);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
        var pick = new Button { Name = "FixPick", Text = _cpFixPick == idx ? "Click the terrain… (Esc)" : "Pick on map", TooltipText = "Click the terrain in the 3-D view (or the overview map in this window) to set X / Z (and Y)" };
        pick.Pressed += () => { _cpFixPick = _cpFixPick == idx ? -1 : idx; CpWinFillChosen(); CpWinMsg(_cpFixPick >= 0 ? "Click the terrain (or the overview map) for the fixed spot of " + System.IO.Path.GetFileNameWithoutExtension(r.File) + ". Esc cancels." : ""); };
        row.AddChild(pick);
        var cam = new Button { Text = "Camera spot", TooltipText = "Use the point on the ground under the middle of the view" };
        cam.Pressed += () =>
        {
            if (_cam == null) return;
            var vs = GetViewport().GetVisibleRect().Size * 0.5f;
            if (RayTerrain(_cam.ProjectRayOrigin(vs), _cam.ProjectRayNormal(vs), out var hit)) CpFixPicked(hit.X, hit.Z, hit.Y, idx);
        };
        row.AddChild(cam);
        var fly = new Button { Text = "Fly there", TooltipText = "Fly the camera to the fixed spot" };
        fly.Pressed += () => FocusEntity(new Vector3(r.FixX, r.FixOnTerrain ? HeightAt(r.FixX, -r.FixZ) : r.FixY, -r.FixZ), 60f);
        row.AddChild(fly);
        body.AddChild(row);
    }

    /// <summary>A pick-on-map click at Godot x / z (y = hit height, null = ground there); false when no pick is armed.</summary>
    bool CpFixPicked(float x, float z, float? y, int idx = -1)
    {
        if (idx < 0) idx = _cpFixPick;
        if (idx < 0) return false;
        _cpFixPick = -1;
        var all = CpRules();
        if (idx >= all.Count) return true;
        var r = all[idx];
        r.Fixed = true; r.FixX = x; r.FixZ = -z; r.FixY = y ?? HeightAt(x, z);
        CpSaveRules(all);
        CpWinMsg($"{System.IO.Path.GetFileNameWithoutExtension(r.File)}: fixed spot ({r.FixX:F1}, {r.FixY:F1}, {r.FixZ:F1})");
        _cpWinOpen.Add(r.File); _cpWinFocus = idx;
        CpWinFillChosen(); CpFixMarkers();
        return true;
    }

    bool CpFixPickInput(InputEvent e)
    {
        if (_cpFixPick < 0) return false;
        if (!CpWinShown) { _cpFixPick = -1; return false; }
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape) { _cpFixPick = -1; CpWinFillChosen(); CpWinMsg("pick cancelled"); return true; }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed && !_captured && _cam != null)
        {
            if (RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit)) CpFixPicked(hit.X, hit.Z, hit.Y);
            else CpWinMsg("No terrain under the cursor: click the ground.");
            return true;
        }
        return false;
    }

    // the fixed spots as spot markers (rings) while the window is open
    void CpFixMarkers()
    {
        if (!CpWinShown) return;
        var all = CpRules();
        float half = _heightSize * 0.5f;
        if (!ReferenceEquals(_heightRaw, _cpLastMap)) _cpLast.Clear();   // cp25: spots of another map (reload / new map)
        _cpLast.RemoveAll(p => p.Rule >= 0 && p.Rule < all.Count && all[p.Rule].Fixed && (p.Dry || !CpFixAt(p, all[p.Rule])));   // cp25: a placed copy keeps its ring only while the spot is unchanged
        for (int i = 0; i < all.Count; i++)
        {
            var r = all[i];
            if (!r.Fixed || !CpUsed(r) || _cpLast.Any(p => p.Rule == i)) continue;
            var info = CpInfo(r.File);
            if (info.Error != null || Mathf.Abs(r.FixX) > half || Mathf.Abs(r.FixZ) > half) continue;
            _cpLast.Add(new CpPlaced { File = r.File, X = r.FixX, Z = -r.FixZ, Yaw = r.FixYaw, Radius = info.Extent + r.Padding, Island = -1, Members = info.Members, Rule = i, Dry = true });
        }
        _cpLastMap = _heightRaw;
        CpMarkersBuild(); _cpWinMap?.QueueRedraw();
    }

    // ---------------------------------------------------------------- verifier
    // PNG: the Height Map step of Step by Step (Rerun mode, only that step) with hm.path = a synthetic PNG gives exactly the terrain
    // File ▸ Import ▸ Heightmap makes from it with the same settings. Fixed: a custom prefab with a fixed spot (+ a random entry)
    // through Finish (the Custom Prefabs step) with two seeds: members land at the exact spot both times, random copies keep clear.
    // Call repeatedly: "started" / "running …" / the result.
    string _fixedPosState = "";

    async System.Threading.Tasks.Task CustomPrefabsFixedPositionRun()
    {
        var fails = new List<string>(); var notes = new List<string>();
        if (_genValues.Count == 0) LoadGenSettings();
        var keep = new Dictionary<string, string>(_genValues);
        var keepDis = new HashSet<int>(_genDisabledSteps);
        string png = System.IO.Path.Combine(UserDataDir, "procstep23_island.png");
        try
        {
            if (_heightRaw == null) { fails.Add("no map"); return; }
            var img = Image.CreateEmpty(256, 256, false, Image.Format.Rgb8);
            for (int y = 0; y < 256; y++) for (int x = 0; x < 256; x++)
            {
                float d = new Vector2(x - 128, y - 110).Length() / 95f, v = Mathf.Clamp(1f - d, 0f, 1f); v = v * v * (3 - 2 * v);
                img.SetPixel(x, y, new Color(v, v, v));
            }
            img.SavePng(png);
            _genValues["hm.path"] = png; _genValues["hm.mode"] = "0"; _genValues["hm.max"] = "120"; _genValues["hm.edge"] = "12"; _genValues["hm.smooth"] = "8";
            _genValues["cp.enabled"] = "false"; _genValues["cargo.on"] = "false"; _genValues["dc.enabled"] = "false";
            // 1. the import window with the same settings
            int u0 = _undoTop; var before = (short[])_heightRaw.Clone();
            OpenHeightmapImportWindow(png);
            HmiCopy(HpGenSettings(), _hmi); HmiSyncUi(); _hmiResult = null; _hmClearOnce = HmClear.None;
            bool autoTex = _hmiAutoTex.ButtonPressed; _hmiAutoTex.ButtonPressed = false;
            HmiClose(true);
            _hmiAutoTex.ButtonPressed = autoTex;
            var imported = (short[])_heightRaw.Clone();
            while (_undoTop > u0) Undo();
            if (!before.SequenceEqual(_heightRaw)) fails.Add("import undo");
            // 2. Step by Step: only the Height Map step on the open map
            int hi = SbsPipe.FindIndex(p => p.Type == "GenerateHeight");
            DebugStepByStep("select", hi.ToString());
            string st = DebugStepByStep("start", "");
            if (!st.StartsWith("started")) { fails.Add("step by step: " + st); return; }
            if (!await CustomPrefabsFixedPositionWait(() => _sbsWait != null || !_sbsActive, 600)) { fails.Add("height step timeout"); return; }
            int diff = 0, maxd = 0;
            for (int i = 0; i < imported.Length; i++) { int dd = System.Math.Abs(imported[i] - _heightRaw[i]); if (dd > 0) diff++; maxd = System.Math.Max(maxd, dd); }
            notes.Add($"png step vs import: {diff} texels differ (max {maxd}) of {imported.Length}");
            if (diff > 0) fails.Add($"PNG step differs from the import in {diff} texels (max {maxd})");
            bool regenTab = false;
            DebugStepByStep("regen", "");
            if (_sbsRegenPanel != null && _sbsRegenPanel.FindChild("PNG Heightmap", true, false) is Control tab) regenTab = tab.FindChild("HpPath", true, false) is LineEdit le && le.Text == png;
            if (!regenTab) fails.Add("Regen window has no PNG Heightmap tab with the image");
            if (_sbsRegenPanel != null) _sbsRegenPanel.Visible = false;
            DebugStepByStep("continue", "");
            await CustomPrefabsFixedPositionWait(() => !_sbsActive, 120);
            while (_undoTop > u0) Undo();

            // 3. fixed position through the Custom Prefabs step, two seeds
            string file = null; List<PrefabData> members = null;
            foreach (var f in CpLibraryFiles())
            {
                try { var bf = LoadCustomFile(f); var mm = CustomGroupMembers(bf); if (mm.Count > 0 && mm.All(e => pool.TryGet(e.id) is string p && ResolveDataGo(p) != null)) { file = f; members = mm; break; } } catch { }
            }
            if (file == null) { fails.Add("no usable custom prefab in the library"); return; }
            notes.Add("prefab " + System.IO.Path.GetFileNameWithoutExtension(file));
            var fx = new CpRule { File = file, Fixed = true, FixX = 123.4f, FixZ = -87.6f, FixOnTerrain = true, FixYaw = 30f, Terrain = 1, Clearance = 20f };
            var rnd = new CpRule { File = file, Count = 6, Spacing = 30f, Clearance = 5f, MinH = -100f, MaxH = 400f, MaxSlope = 60f, TopoNot = 0, AllowWater = true, Terrain = 0 };
            _genValues["cp.list"] = System.Text.Json.JsonSerializer.Serialize(new List<CpRule> { fx, rnd });
            _genValues["cp.enabled"] = "true"; _genValues["cp.attempts"] = "3000";
            float rad = CpRadius(members, fx);
            var spots = new List<string>();
            foreach (int seed in new[] { 11, 22 })
            {
                _genValues["cp.seed"] = seed.ToString(); _genValues["map.seed"] = (1000 + seed).ToString();
                int n0 = instances.Count;
                DebugStepByStep("select", hi.ToString());
                DebugStepByStep("start", "");
                if (!await CustomPrefabsFixedPositionWait(() => _sbsWait != null || !_sbsActive, 600)) { fails.Add("timeout"); return; }
                DebugStepByStep("continue", "");   // Finish: the Custom Prefabs step
                if (!await CustomPrefabsFixedPositionWait(() => !_sbsActive, 300)) { fails.Add("finish timeout"); return; }
                var fixedSpot = _cpLast.FirstOrDefault(p => p.Rule == 0);
                if (fixedSpot == null) { fails.Add($"seed {seed}: fixed copy not placed ({_cpLastMsg})"); continue; }
                float gy = HeightAt(123.4f, 87.6f);
                var xf = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(30f)), new Vector3(123.4f, gy, 87.6f));
                var added = instances.Skip(n0).Where(InstAlive).ToList();
                int hit = 0;
                foreach (var e in members)
                {
                    var want = (xf * CustomMemberLocal(e)).Origin;
                    if (added.Any(a => a.Node.GlobalPosition.DistanceTo(want) < 0.01f)) hit++;
                }
                if (hit != members.Count) fails.Add($"seed {seed}: {hit}/{members.Count} members at the fixed spot");
                var others = _cpLast.Where(p => p.Rule == 1).ToList();
                float near = others.Count == 0 ? -1 : others.Min(p => new Vector2(p.X - fixedSpot.X, p.Z - fixedSpot.Z).Length());
                if (others.Count > 0 && near < rad + fx.Clearance + p0(others[0]) - 0.01f) fails.Add($"seed {seed}: a random copy is {near:F1} m from the fixed one");
                if (others.Count == 0) notes.Add($"seed {seed}: no random copies ({_cpLastMsg})");
                spots.Add($"seed {seed}: fixed ({fixedSpot.X:F2},{-fixedSpot.Z:F2}) y {gy:F2}, {hit}/{members.Count} members exact, {others.Count} random (nearest {near:F0} m), random spots {string.Join(" ", others.Take(3).Select(p => $"({p.X:F0},{-p.Z:F0})"))}");
                while (_undoTop > u0) Undo();
                if (instances.Count(InstAlive) != instances.Take(n0).Count(InstAlive)) fails.Add("undo left prefabs");
            }
            notes.AddRange(spots);
            if (spots.Count == 2 && spots[0].Split(" random spots ")[1] == spots[1].Split(" random spots ")[1]) notes.Add("(random spots equal for both seeds?)");
            if (!before.SequenceEqual(_heightRaw)) fails.Add("height not restored after undo");
        }
        catch (System.Exception ex) { fails.Add("exception " + ex.Message); GD.PrintErr("[fixedpos] " + ex); }
        finally
        {
            GenSetValues(keep.Concat(new[] { new KeyValuePair<string, string>("_disabled", string.Join(",", keepDis)) }).ToDictionary(k => k.Key, k => k.Value));
            SaveGenSettings();
            try { System.IO.File.Delete(png); } catch { }
            _fixedPosState = (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ") + string.Join(" | ", notes);
            GD.Print("[fixedpos] " + _fixedPosState);
        }
        static float p0(CpPlaced p) => p.Radius;
    }


    async System.Threading.Tasks.Task<bool> CustomPrefabsFixedPositionWait(System.Func<bool> cond, double secs)
    {
        double end = Time.GetTicksMsec() / 1000.0 + secs;
        while (!cond()) { if (Time.GetTicksMsec() / 1000.0 > end) return false; await ToSignal(GetTree().CreateTimer(0.2), SceneTreeTimer.SignalName.Timeout); }
        for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        return true;
    }
}
