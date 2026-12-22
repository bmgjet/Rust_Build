using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Server Save ▸ Regenerate World (Keep Players): the open .sav rebuilt for the edited map. The world part comes from a first
// start of the map on the user's Rust dedicated server (SaveRegenRun.cs) — or from a first-start .sav the user made — and
// everything players own comes from the open save (libs/RustSave SaveRegen). A preview lists what is kept / dropped / added
// and the kept player entities the edited map now conflicts with, before "<name>.regen.sav" is written next to the original.
public partial class Main
{
    PanelContainer _rgPanel; Label _rgInfo, _rgServer, _rgPhase, _rgSummary, _rgLog; ProgressBar _rgBar;
    CheckBox _rgUseServer, _rgUseFile, _rgKeepVeh, _rgKeepAllVeh, _rgKeepSel, _rgKeepWipe;
    Button _rgStart, _rgCancel, _rgWrite, _rgWriteOpen, _rgPickFile; GridContainer _rgGrid; ItemList _rgConflicts; VBoxContainer _rgPreview, _rgSetup;
    Godot.Timer _rgTimer; FileDialog _rgFileDlg;
    RegenRun _rgRun; string _rgFreshPath; SaveRegenResult _rgResult; SavFile _rgFresh; List<SavIssue> _rgIssues = new(); List<string> _rgBad = new();
    string _rgLastOut, _rgLastFresh; bool _rgExitHooked;

    public void SavRegenShow()
    {
        if (_world == null) { ShowNotice("Regenerate World", "Open the map this server uses first, then its .sav (File ▸ Server Save ▸ Open .sav…)."); return; }
        if (!SavOpen) { ShowNotice("Regenerate World", "Open the server's .sav first (File ▸ Server Save ▸ Open .sav…). Its player-made entities are kept; the world is rebuilt for the map as it is now."); return; }
        if (_rgPanel == null || !GodotObject.IsInstanceValid(_rgPanel)) SavRegenBuild();
        _rgPanel.Visible = true; _rgPanel.MoveToFront();
        SavRegenRefresh();
    }

    void SavRegenBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _rgPanel = new PanelContainer { Name = "SaveRegenPanel", Position = new Vector2(Mathf.Max(20, vs.X * 0.5f - 330), 80) };
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 5);
        _rgSetup = new VBoxContainer(); _rgSetup.AddThemeConstantOverride("separation", 5); box.AddChild(_rgSetup);   // hidden while a preview is shown
        VBoxContainer to = _rgSetup;
        Label L(string t = "", Color? c = null) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(640, 0) }; if (c is Color cc) l.Modulate = cc; to.AddChild(l); return l; }
        L("Rebuilds the save's world for the map as it is now and keeps everything players own. Use it after moving, adding or changing monuments: their doors, recyclers, loot and spawns are created again in the right places, while bases, deployables, sleepers with their inventories, bags, owned vehicles, teams and clans stay as they are.", new Color(0.85f, 0.9f, 1f));
        _rgInfo = L();
        var src = new HBoxContainer(); to.AddChild(src);
        var grp = new ButtonGroup();
        _rgUseServer = new CheckBox { Text = "Run my Rust server for a first start of this map (exact)", ButtonGroup = grp, ButtonPressed = true };
        _rgUseFile = new CheckBox { Text = "Use a first-start .sav I already made", ButtonGroup = grp };
        _rgUseServer.Toggled += _ => SavRegenRefresh(); _rgUseFile.Toggled += _ => SavRegenRefresh();
        src.AddChild(_rgUseServer); src.AddChild(_rgUseFile);
        var sh = new HBoxContainer(); to.AddChild(sh);
        _rgServer = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(480, 0) };
        var chg = new Button { Text = "Server folder…", TooltipText = "The folder with RustDedicated.exe (Linux: RustDedicated). Also in Preferences ▸ Folders." };
        chg.Pressed += () => OpenServerFolderDialog(SavRegenRefresh);
        _rgPickFile = new Button { Text = "Choose .sav…", TooltipText = "A .sav your server wrote when it started this edited map with no save (first start)" };
        _rgPickFile.Pressed += SavRegenPickFresh;
        sh.AddChild(_rgServer); sh.AddChild(chg); sh.AddChild(_rgPickFile);
        to = box;
        L("Also keep from the open save:");
        var og = new GridContainer { Columns = 2 }; box.AddChild(og);
        CheckBox C(string t, string tip, bool on) { var c = new CheckBox { Text = t, TooltipText = tip, ButtonPressed = on, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; c.Toggled += _ => { if (_rgResult != null && _rgLastFresh != null) SlowOp("Merging saves", () => SavRegenMerge(_rgLastFresh)); else SavRegenRefresh(); }; og.AddChild(c); return c; }
        _rgKeepVeh = C("Vehicles the map never spawns", "Unowned minicopters, scrap helicopters, submarines… of kinds the world never spawns: players bought or crafted them", true);
        _rgKeepAllVeh = C("All other unowned vehicles", "Also cars, boats, bikes and horses of kinds the world spawns (a first start makes its own)", false);
        _rgKeepSel = C("Selected save entities", "Entities you selected in the save (with their children)", true);
        _rgKeepWipe = C("Original wipe ID", "Keep the save's wipe ID (off: take the first start's new one)", true);
        var bh = new HBoxContainer(); box.AddChild(bh);
        _rgStart = new Button { Text = "Start" }; _rgStart.Pressed += SavRegenStart;
        _rgCancel = new Button { Text = "Cancel", Disabled = true }; _rgCancel.Pressed += () => { if (_rgRun != null) _rgRun.Cancel = true; };
        bh.AddChild(_rgStart); bh.AddChild(_rgCancel);
        _rgBar = new ProgressBar { MinValue = 0, MaxValue = 1, Step = 0.001, CustomMinimumSize = new Vector2(640, 18), ShowPercentage = true };
        box.AddChild(_rgBar);
        _rgPhase = L("", new Color(0.75f, 0.85f, 1f));
        _rgLog = L("", new Color(1f, 0.7f, 0.6f));
        _rgPreview = new VBoxContainer { Visible = false }; box.AddChild(_rgPreview);
        _rgSummary = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(640, 0) };
        _rgPreview.AddChild(_rgSummary);
        var wh = new HBoxContainer(); _rgPreview.AddChild(wh);
        _rgWrite = new Button { Text = "Write .regen.sav" }; _rgWrite.Pressed += () => SavRegenWrite(false);
        _rgWriteOpen = new Button { Text = "Write and open it", TooltipText = "Write the file, then open it here to fix the listed conflicts (drop to ground, delete)" }; _rgWriteOpen.Pressed += () => SavRegenWrite(true);
        var disc = new Button { Text = "Discard" }; disc.Pressed += () => { _rgResult = null; _rgFresh = null; _rgIssues.Clear(); SavRegenRefresh(); };
        wh.AddChild(_rgWrite); wh.AddChild(_rgWriteOpen); wh.AddChild(disc);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(640, Mathf.Min(170f, vs.Y * 0.2f)), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _rgGrid = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rgGrid.AddThemeConstantOverride("h_separation", 18);
        var gpad = new MarginContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; gpad.AddThemeConstantOverride("margin_right", 16);
        gpad.AddChild(_rgGrid); sc.AddChild(gpad); _rgPreview.AddChild(sc);
        _rgPreview.AddChild(new Label { Text = "Kept player entities that conflict with the edited map (double-click to fly there):" });
        _rgConflicts = new ItemList { CustomMinimumSize = new Vector2(640, Mathf.Min(110f, vs.Y * 0.14f)), SelectMode = ItemList.SelectModeEnum.Multi };
        _rgConflicts.ItemActivated += ix => SavRegenFocus((int)ix);
        _rgPreview.AddChild(_rgConflicts);
        _rgPanel.AddChild(box);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_rgPanel);
        MakeFloating(_rgPanel, "Regenerate World (Keep Players)", 660, 0);
        _rgTimer = new Godot.Timer { WaitTime = 0.25, Autostart = true };
        _rgTimer.Timeout += SavRegenPoll;
        _rgPanel.AddChild(_rgTimer);
    }

    void SavRegenRefresh()
    {
        if (_rgPanel == null || !GodotObject.IsInstanceValid(_rgPanel)) return;
        bool running = _rgRun != null && !_rgRun.Done;
        if (_sav == null) _rgInfo.Text = "No server save is open.";
        else
        {
            int own = _sav.Entities.Count(e => !e.Deleted && e.Ownership == SaveOwnership.Player);
            _rgInfo.Text = $"Open save: {Path.GetFileName(_savPath)} — {_sav.Count} entities, {own} made or owned by players.";
        }
        string root = RegenServerRoot();
        _rgLog.Visible = _rgLog.Text != "";
        _rgPhase.Visible = _rgPhase.Text != "";
        if (_rgUseServer.ButtonPressed)
        {
            if (root == null) _rgServer.Text = "No Rust dedicated server found. An exact rebuild needs one: monument parts (doors, recyclers, vending machines…) are only created when a server starts a map with no save. Install \"Rust Dedicated Server\" (Steam tools or SteamCMD app 258550) and pick its folder, or use a first-start .sav made on another PC.";
            else
            {
                var mods = RegenServerMods(root);
                var mem = PlatformMemory();
                _rgServer.Text = $"Server: {root}" + (mods.Count > 0 ? $"\nMods in this server also run during the first start and can change or stop it: {string.Join(", ", mods)}." : "")
                    + $"\nThe server runs on this PC only (127.0.0.1), not listed, and is stopped when done. It needs a lot of memory (8+ GB for a big map; {mem.avail / 1073741824.0:F0} GB free now).";
            }
        }
        else _rgServer.Text = _rgFreshPath == null ? "Start your server once on the EDITED map with no .sav in its folder (a first start), stop it, and choose the .sav it wrote." : "First-start save: " + _rgFreshPath;
        _rgPickFile.Visible = _rgUseFile.ButtonPressed;
        int sel = SavSelectedRoots().Count;
        _rgKeepSel.Text = $"Selected save entities ({sel})"; _rgKeepSel.Disabled = sel == 0;
        _rgStart.Disabled = running || _sav == null || (_rgUseServer.ButtonPressed ? root == null : _rgFreshPath == null);
        _rgCancel.Disabled = !running;
        _rgUseServer.Disabled = _rgUseFile.Disabled = running;
        _rgPreview.Visible = _rgResult != null;
        _rgSetup.Visible = _rgResult == null || running;
        if (_rgResult != null) SavRegenFillPreview();
    }

    void SavRegenPickFresh()
    {
        if (_rgFileDlg == null)
        {
            _rgFileDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "First-start save of the edited map (.sav)", OkButtonText = "Use" };
            _rgFileDlg.AddFilter("*.sav", "Rust server save");
            _rgFileDlg.FileSelected += f => { _rgFreshPath = f; SavRegenRefresh(); };
            AddChild(_rgFileDlg);
        }
        _rgFileDlg.PopupCenteredRatio(0.7f);
    }

    void SavRegenStart()
    {
        if (_sav == null || (_rgRun != null && !_rgRun.Done)) return;
        _rgResult = null; _rgFresh = null; _rgIssues.Clear(); _rgLog.Text = "";
        if (_rgUseFile.ButtonPressed) { SlowOp("Merging saves", () => SavRegenMerge(_rgFreshPath), Path.GetFileName(_rgFreshPath)); return; }
        string root = RegenServerRoot();
        if (root == null) { SavRegenRefresh(); return; }
        SlowOp("Writing the map for the server", () =>
        {
            try { _rgRun = RegenPrepare(root, null); SavRegenLaunch(_rgRun); }
            catch (Exception ex) { _rgLog.Text = "Could not prepare the server run: " + ex.Message; _rgLog.Visible = true; _rgRun = null; SavRegenRefresh(); }
        });
    }

    void SavRegenLaunch(RegenRun run)
    {
        if (!_rgExitHooked) { _rgExitHooked = true; TreeExiting += () => { foreach (var r in new[] { _rgRun, _dbgRegen }) if (r != null && !r.Done) { r.Cancel = true; RegenKill(r); RegenDeleteIdentity(r); } }; }   // never leave a server running
        var t = new System.Threading.Thread(() => RegenServerThread(run)) { IsBackground = true, Name = "regen-server" };
        t.Start();
        SavRegenRefresh();
    }

    void SavRegenPoll()
    {
        var run = _rgRun;
        if (run == null || _rgPanel == null || !_rgPanel.IsInsideTree()) return;
        string phase; float p;
        lock (run.Lock) { phase = run.Phase; p = run.Progress; }
        _rgBar.Value = p;
        _rgPhase.Text = $"{phase} — {run.Clock.Elapsed:mm\\:ss}" + (run.RamNow > 0 ? $", server memory {run.RamNow / 1073741824.0:F1} GB" : ""); _rgPhase.Visible = true;
        if (!run.Done) return;
        _rgRun = null;
        if (run.Error != null)
        {
            _rgPhase.Text = $"Stopped after {run.Clock.Elapsed:mm\\:ss}.";
            _rgLog.Text = run.Error; _rgLog.Visible = true;
            SavMsg("regenerate world: " + run.Error.Split('\n')[0]);
            SavRegenRefresh();
            return;
        }
        _rgPhase.Text = $"First start done in {run.Clock.Elapsed:mm\\:ss} ({run.SavedEnts:N0} entities, server memory peak {run.RamPeak / 1073741824.0:F1} GB). Merging…";
        SlowOp("Merging saves", () => SavRegenMerge(run.FreshCopy), Path.GetFileName(run.FreshCopy));
    }

    SaveRegenOptions SavRegenOptions()
    {
        var o = new SaveRegenOptions { KeepUnspawnedVehicles = _rgKeepVeh?.ButtonPressed ?? true, KeepAllVehicles = _rgKeepAllVeh?.ButtonPressed ?? false, KeepWipeId = _rgKeepWipe?.ButtonPressed ?? true };
        if (_rgKeepSel == null || _rgKeepSel.ButtonPressed) foreach (var v in SavSelectedRoots()) o.KeepUids.Add(v.E.Uid);
        if (_savSrv != null) foreach (var f in _savSrv.Files) o.MinNewUid = Math.Max(o.MinNewUid, f.entity);
        return o;
    }

    public string SavRegenMerge(string freshPath)
    {
        if (_sav == null) return "no save open";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var fresh = SavFile.Load(freshPath);
            fresh.PrefabPath = id => pool?.TryGet(id);
            fresh.Classify();
            if (fresh.Entities.Any(e => e.Ownership == SaveOwnership.Player && e.Category == SaveCategory.Player))
                throw new InvalidDataException("that .sav has players in it — it is not a first start. Start the server on the edited map with no .sav, then use the save it writes.");
            SavSyncTransforms();
            var r = SaveRegen.Merge(_sav, fresh, SavRegenOptions());
            var merged = SavFile.Parse(r.Bytes);
            _rgBad = SaveRegen.Validate(merged, _sav, fresh, r);
            var kept = r.KeptUids;
            _rgIssues = SavIssuesFor(v => kept.Contains(v.E.Uid) && v.E.Ownership == SaveOwnership.Player);
            foreach (var u in r.Unparented)
                if (_sav.ByUid(u.uid) is SaveEntity ue && _savOf.TryGetValue(ue, out var uv))
                    _rgIssues.Insert(0, new SavIssue { V = uv, Kind = "Was on a world entity", Detail = $"{Path.GetFileNameWithoutExtension(u.parent?.Path ?? "?")} is rebuilt: left where it was, unparented" });
            _rgResult = r; _rgFresh = fresh; _rgLastFresh = freshPath;
            if (_rgPhase != null) _rgPhase.Text = _rgPhase.Text.Replace(" Merging…", "");
            SavRegenRefresh();
            return SavMsg($"regenerate world: kept {r.KeptTotal:N0}, dropped {r.DroppedTotal:N0}, added {r.AddedTotal:N0}, {_rgIssues.Count} conflict(s){(_rgBad.Count > 0 ? ", PROBLEMS: " + string.Join("; ", _rgBad) : "")} in {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            if (_rgLog != null) { _rgLog.Text = "Could not merge: " + ex.Message; _rgLog.Visible = true; }
            return SavMsg("regenerate world: could not merge: " + ex.Message);
        }
    }

    // Check Against Map limited to the given entities (the check panel's own list is left as it was).
    List<SavIssue> SavIssuesFor(Func<SavView, bool> only)
    {
        var keep = _savIssues.ToList(); string msg = _savLastMsg;
        _savCheckOnly = only;
        try { SavCheck(); return _savIssues.ToList(); }
        finally { _savCheckOnly = null; _savIssues.Clear(); _savIssues.AddRange(keep); _savLastMsg = msg; }
    }

    void SavRegenFillPreview()
    {
        var r = _rgResult;
        foreach (var c in _rgGrid.GetChildren()) { _rgGrid.RemoveChild(c); c.QueueFree(); }
        void Cell(string t, Color c, bool right = false) { var l = new Label { Text = t, Modulate = c, HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, SizeFlagsHorizontal = right ? Control.SizeFlags.ShrinkEnd : Control.SizeFlags.ExpandFill }; _rgGrid.AddChild(l); }
        var head = new Color(0.7f, 0.8f, 1f);
        Cell("Category", head); Cell("Kept", head, true); Cell("Dropped", head, true); Cell("Added", head, true);
        for (int c = 0; c < SaveClassify.CategoryCount; c++)
        {
            if (r.Kept[c] + r.Dropped[c] + r.Added[c] == 0) continue;
            var col = SavCatColor[c].Lerp(Colors.White, 0.5f);
            Cell(SaveClassify.CategoryNames[c], col);
            Cell(r.Kept[c].ToString("N0"), r.Kept[c] > 0 ? new Color(0.6f, 1f, 0.6f) : Colors.Gray, true);
            Cell(r.Dropped[c].ToString("N0"), r.Dropped[c] > 0 ? new Color(1f, 0.7f, 0.6f) : Colors.Gray, true);
            Cell(r.Added[c].ToString("N0"), r.Added[c] > 0 ? new Color(0.6f, 0.85f, 1f) : Colors.Gray, true);
        }
        Cell("Total", head); Cell(r.KeptTotal.ToString("N0"), head, true); Cell(r.DroppedTotal.ToString("N0"), head, true); Cell(r.AddedTotal.ToString("N0"), head, true);
        int own = _sav.Entities.Count(e => !e.Deleted && e.Ownership == SaveOwnership.Player);
        var notes = new List<string>
        {
            $"Result: {r.KeptTotal + r.AddedTotal:N0} entities, save version {r.Version}{(_sav.Version != r.Version ? $" (the open save is {_sav.Version})" : "")}. All {own:N0} player-made entities kept with their ids, so the server's player data and sign images stay valid."
            + (r.KeptVehicles > 0 ? $" {r.KeptVehicles} unowned vehicle(s) kept." : "") + (r.KeptPicked > 0 ? $" {r.KeptPicked} selected entit(ies) kept." : "") + " Teams, clans, time of day and buried items are kept too.",
        };
        _rgSummary.TooltipText = $"Server state kept from the open save: {string.Join(", ", r.KeptSystem)}" + (r.FreshSystem.Count > 0 ? $"\nFrom the first start: {string.Join(", ", r.FreshSystem)}" : "") + $"\nWipe ID {r.WipeId ?? "none"}";
        _rgSummary.MouseFilter = Control.MouseFilterEnum.Pass;
        if (_rgFresh != null && _rgFresh.Version < _sav.Version) notes.Add($"Warning: the server that made the first start is older (save version {_rgFresh.Version}) than the open save ({_sav.Version}). Update the server before using the result.");
        if (_rgBad.Count > 0) notes.Add("PROBLEMS: " + string.Join("; ", _rgBad));
        _rgSummary.Text = string.Join("\n", notes);
        _rgConflicts.Clear();
        foreach (var i in _rgIssues)
        {
            var e = i.V.E;
            int ix = _rgConflicts.AddItem($"{i.Kind} — {Path.GetFileNameWithoutExtension(e.Path ?? $"prefab {e.PrefabId}")} #{e.Uid} ({i.Detail})");
            _rgConflicts.SetItemCustomFgColor(ix, i.Kind.StartsWith("Inside") || i.Kind.StartsWith("Was on") ? new Color(1f, 0.6f, 0.5f) : new Color(1f, 0.9f, 0.6f));
        }
        if (_rgIssues.Count == 0) _rgConflicts.AddItem("None: every kept player entity sits on the edited map as it should.");
        string outName = Path.GetFileNameWithoutExtension(_savPath) + ".regen.sav";
        _rgWrite.Text = "Write " + outName;
        _rgWrite.Disabled = _rgBad.Count > 0;
        _rgWriteOpen.Disabled = _rgBad.Count > 0 || SavIsDirty();
        _rgWriteOpen.TooltipText = SavIsDirty() ? "The open save has unsaved changes: save or close it first (they are in the result either way)" : "Write the file, then open it here to fix the listed conflicts (drop to ground, delete)";
    }

    void SavRegenFocus(int row)
    {
        if (row < 0 || row >= _rgIssues.Count) return;
        var v = _rgIssues[row].V;
        if (v.E.Deleted) return;
        if (!_savCatOn[v.Cat]) SavSetCategoryVisible(v.Cat, true);
        SavSelectViews(new List<SavView> { v });
        FocusEntity(v.Pivot != null ? v.Pivot.GlobalPosition : v.World.Origin, 20f);
    }

    public string SavRegenWrite(bool open)
    {
        if (_rgResult == null || _sav == null) return "nothing to write";
        string outPath = Path.Combine(Path.GetDirectoryName(_savPath) ?? "", Path.GetFileNameWithoutExtension(_savPath) + ".regen.sav");
        try
        {
            if (Path.GetFullPath(outPath) == Path.GetFullPath(_savPath)) throw new IOException("would overwrite the original");
            File.WriteAllBytes(outPath + ".tmp", _rgResult.Bytes);
            File.Move(outPath + ".tmp", outPath, true);
        }
        catch (Exception ex) { ShowNotice("Regenerate World", "Could not write the file:\n" + ex.Message); return SavMsg("regenerate world: write failed: " + ex.Message); }
        _rgLastOut = outPath;
        string stem = System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(_savPath), @"\.\d+$", "");
        var msg = SavMsg($"wrote {Path.GetFileName(outPath)}: {_rgResult.KeptTotal + _rgResult.AddedTotal:N0} entities");
        ShowNotice("Regenerate World", $"Wrote {outPath}\n\nTo use it:\n1. Stop the server.\n2. Put the edited map on the server (a new file name or map URL, as for any map update).\n3. In the server's identity folder, keep a copy of the old save, then give this file the save name the server uses for the edited map: <map name>.{_rgResult.Version}.sav (now {stem}.*.sav; a new map file name or URL changes it).\n4. Delete the old .navmesh file there: the server builds a new one for the edited map.\n5. Start the server. The player databases (*.db) stay as they are.");
        if (open)
        {
            SavCloseNow();
            SavOpenFile(outPath);
            _rgResult = null; _rgFresh = null; _rgIssues.Clear();
            SavRegenRefresh();
            _rgPanel.Visible = false;   // the check list takes over
            if (_savCheckPanel == null || !GodotObject.IsInstanceValid(_savCheckPanel) || !_savCheckPanel.Visible) SavCheckShow();
        }
        return msg;
    }

    RegenRun _dbgRegen = null; string _dbgRegenLoadSav; string _dbgRegenLoadOrig;
}
