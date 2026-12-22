using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// File ▸ Server Save ▸ Wipe / Reset…: every SaveWipeOptions setting (built from the options' own labels / help), presets,
// zones drawn on the map, a preview (counts per rule + the entities, click to fly), Apply as one undo step, report export,
// settings as JSON (the same file the command line takes). The work itself is libs/RustSave SaveWipe (no UI in it).
public partial class Main
{
    PanelContainer _wipePanel; OptionButton _wipePreset; Label _wipePresetHelp, _wipeStatus; TabContainer _wipeTabs; Tree _wipeTree;
    SaveWipeOptions _wipeOpts = new(); SaveWipeReport _wipeLast; bool _wipeLastApplied; bool _wipeFilling;
    readonly List<Action> _wipeSync = new();   // refresh every control from _wipeOpts
    ItemList _wipeZoneList; MeshInstance3D _wipeZoneMesh; FileDialog _wipeJsonDlg, _wipeReportDlg, _wipeSaveDlg; bool _wipeJsonSave;
    Button _wipeApplyBtn;

    public void SavWipeShow()
    {
        if (!SavOpen) { ShowNotice("Server Save", "Open a server save first (File ▸ Server Save ▸ Open .sav…)."); return; }
        if (_wipePanel == null || !GodotObject.IsInstanceValid(_wipePanel)) SavWipeBuild();
        _wipePanel.Visible = true; _wipePanel.MoveToFront();
        SavWipeSyncAll();
        SavWipeDrawZones();
    }

    void SavWipeBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _wipePanel = new PanelContainer { Name = "ServerSaveWipePanel", Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 330), 70) };
        var box = new VBoxContainer(); box.AddThemeConstantOverride("separation", 6);
        // presets + settings files
        var ph = new HBoxContainer();
        ph.AddChild(new Label { Text = "Preset" });
        _wipePreset = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var n in SaveWipeOptions.PresetNames) _wipePreset.AddItem(n);
        _wipePreset.ItemSelected += ix => SavWipeSetPreset(SaveWipeOptions.PresetNames[ix]);
        ph.AddChild(_wipePreset);
        var load = new Button { Text = "Load…", TooltipText = "Load wipe settings (.json)" }; load.Pressed += () => SavWipeJsonDialog(false);
        var save = new Button { Text = "Save…", TooltipText = "Save these settings as .json (the command line runs the same file)" }; save.Pressed += () => SavWipeJsonDialog(true);
        ph.AddChild(load); ph.AddChild(save);
        box.AddChild(ph);
        _wipePresetHelp = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(640, 0), Modulate = new Color(0.8f, 0.88f, 1f) };
        box.AddChild(_wipePresetHelp);
        // one tab per option group
        _wipeTabs = new TabContainer { CustomMinimumSize = new Vector2(640, Mathf.Min(380f, vs.Y * 0.4f)) };
        foreach (var g in SaveWipeOptions.Describe().GroupBy(i => i.Group))
        {
            var sc = new ScrollContainer { Name = g.Key, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            var col = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            col.AddThemeConstantOverride("separation", 3);
            foreach (var i in g) SavWipeAddControl(col, i);
            sc.AddChild(col);
            _wipeTabs.AddChild(sc);
        }
        box.AddChild(_wipeTabs);
        // actions
        var ah = new HBoxContainer();
        var prev = new Button { Text = "Preview", TooltipText = "Work out what would change (nothing is changed)" }; prev.Pressed += () => SavWipeRun(false);
        _wipeApplyBtn = new Button { Text = "Apply to the open save", TooltipText = "Wipe the open save now (one undo step); then save it under a new name" }; _wipeApplyBtn.Pressed += () => SavWipeRun(true);
        var saveAs = new Button { Text = "Save as new file…", TooltipText = "Save the open save under a new name (suggested: <name>.wiped.<version>.sav)" }; saveAs.Pressed += SavWipeSaveAsDialog;
        var rep = new Button { Text = "Export report…", TooltipText = "The last preview / wipe as text (.txt) or JSON (.json)" }; rep.Pressed += SavWipeReportDialog;
        ah.AddChild(prev); ah.AddChild(_wipeApplyBtn); ah.AddChild(saveAs); ah.AddChild(rep);
        box.AddChild(ah);
        _wipeStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(640, 0), Modulate = new Color(0.75f, 0.85f, 1f) };
        box.AddChild(_wipeStatus);
        _wipeTree = new Tree { Columns = 2, HideRoot = true, CustomMinimumSize = new Vector2(640, Mathf.Min(260f, vs.Y * 0.28f)), SelectMode = Tree.SelectModeEnum.Row, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _wipeTree.SetColumnExpandRatio(0, 3); _wipeTree.SetColumnExpandRatio(1, 2);
        _wipeTree.ItemSelected += SavWipeTreePicked;
        _wipeTree.TooltipText = "Click an entity to fly to it";
        box.AddChild(_wipeTree);
        _wipePanel.AddChild(box);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_wipePanel);
        MakeFloating(_wipePanel, "Server Save — Wipe / Reset", 660, 0);
        _wipePanel.VisibilityChanged += () => { if (_wipeZoneMesh != null && GodotObject.IsInstanceValid(_wipeZoneMesh)) _wipeZoneMesh.Visible = _wipePanel.Visible; };
    }

    // A control for one option; edits write straight into _wipeOpts (preset becomes Custom).
    void SavWipeAddControl(VBoxContainer col, WipeOptionInfo i)
    {
        void Changed() { if (_wipeFilling) return; _wipeOpts.Preset = "Custom"; _wipePreset.Selected = 0; _wipePresetHelp.Text = SaveWipeOptions.PresetHelp[0]; }
        var t = i.Type; var prop = i.Prop;
        if (i.Name == nameof(SaveWipeOptions.Preset)) return;
        if (t == typeof(bool))
        {
            var cb = new CheckBox { Text = i.Label, TooltipText = i.Help };
            cb.Toggled += on => { if (_wipeFilling) return; prop.SetValue(_wipeOpts, on); Changed(); };
            _wipeSync.Add(() => cb.SetPressedNoSignal((bool)prop.GetValue(_wipeOpts)));
            col.AddChild(cb); return;
        }
        var row = new HBoxContainer();
        var lbl = new Label { Text = i.Label, TooltipText = i.Help, MouseFilter = Control.MouseFilterEnum.Pass, CustomMinimumSize = new Vector2(200, 0) };
        row.AddChild(lbl);
        if (t == typeof(int) || t == typeof(float))
        {
            var sp = new SpinBox { MinValue = float.IsNaN(i.Min) ? -100000 : i.Min, MaxValue = float.IsNaN(i.Max) ? 100000 : i.Max, Step = t == typeof(int) ? 1 : 0.5, TooltipText = i.Help, CustomMinimumSize = new Vector2(140, 0), AllowGreater = float.IsNaN(i.Max), AllowLesser = float.IsNaN(i.Min) };
            sp.ValueChanged += v => { if (_wipeFilling) return; prop.SetValue(_wipeOpts, t == typeof(int) ? (object)(int)v : (float)v); Changed(); SavWipeDrawZones(); };
            _wipeSync.Add(() => sp.SetValueNoSignal(Convert.ToDouble(prop.GetValue(_wipeOpts))));
            row.AddChild(sp);
            if (i.Name == nameof(SaveWipeOptions.TeleportZ))
            {
                var here = new Button { Text = "Use camera target", TooltipText = "The ground point at the centre of the view" };
                here.Pressed += () => { if (SavWipeCameraGround(out var g)) { _wipeOpts.TeleportX = g.X; _wipeOpts.TeleportY = g.Y; _wipeOpts.TeleportZ = -g.Z; _wipeOpts.TeleportSleepers = true; Changed(); SavWipeSyncAll(); } };
                row.AddChild(here);
            }
        }
        else if (t.IsEnum)
        {
            var ob = new OptionButton { TooltipText = i.Help };
            foreach (var n in Enum.GetNames(t)) ob.AddItem(n);
            ob.ItemSelected += ix => { if (_wipeFilling) return; prop.SetValue(_wipeOpts, Enum.GetValues(t).GetValue((int)ix)); Changed(); SavWipeDrawZones(); };
            _wipeSync.Add(() => ob.Selected = Array.IndexOf(Enum.GetValues(t), prop.GetValue(_wipeOpts)));
            row.AddChild(ob);
        }
        else if (t == typeof(List<string>) && i.Choices != null)
        {
            col.AddChild(row);
            var flow = new HFlowContainer();
            string[] labels = i.Name == nameof(SaveWipeOptions.RemoveDeployables) ? SaveWipeOptions.DeployableKindLabels : null;
            for (int k = 0; k < i.Choices.Length; k++)
            {
                string ch = i.Choices[k];
                var cb = new CheckBox { Text = ch, TooltipText = labels != null ? labels[k] : i.Help };
                cb.Toggled += on => { if (_wipeFilling) return; var l = (List<string>)prop.GetValue(_wipeOpts); l.RemoveAll(x => x.Equals(ch, StringComparison.OrdinalIgnoreCase)); if (on) l.Add(ch); Changed(); };
                _wipeSync.Add(() => cb.SetPressedNoSignal(((List<string>)prop.GetValue(_wipeOpts)).Contains(ch, StringComparer.OrdinalIgnoreCase)));
                flow.AddChild(cb);
            }
            col.AddChild(flow); return;
        }
        else if (t == typeof(List<string>) || t == typeof(List<ulong>))
        {
            var le = new LineEdit { TooltipText = i.Help + " Comma separated.", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "comma separated" };
            void Commit()
            {
                if (_wipeFilling) return;
                var parts = le.Text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
                if (t == typeof(List<ulong>)) prop.SetValue(_wipeOpts, parts.Select(s => ulong.TryParse(s, out var u) ? u : 0).Where(u => u != 0).ToList());
                else prop.SetValue(_wipeOpts, parts.ToList());
                Changed();
            }
            le.TextSubmitted += _ => Commit(); le.FocusExited += Commit;
            _wipeSync.Add(() => le.Text = t == typeof(List<ulong>) ? string.Join(", ", (List<ulong>)prop.GetValue(_wipeOpts)) : string.Join(", ", (List<string>)prop.GetValue(_wipeOpts)));
            row.AddChild(le);
        }
        else if (t == typeof(List<WipeZone>)) { col.AddChild(row); SavWipeZoneUi(col, Changed); return; }
        col.AddChild(row);
    }

    // Zones: list + add at the camera target + editable fields; drawn on the terrain while the window is open.
    void SavWipeZoneUi(VBoxContainer col, Action changed)
    {
        _wipeZoneList = new ItemList { CustomMinimumSize = new Vector2(600, 90), SelectMode = ItemList.SelectModeEnum.Single };
        col.AddChild(_wipeZoneList);
        var bh = new HBoxContainer();
        var fields = new HBoxContainer();
        SpinBox F(string label, Func<WipeZone, float> get, Action<WipeZone, float> set)
        {
            fields.AddChild(new Label { Text = label });
            var sp = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = 1, CustomMinimumSize = new Vector2(96, 0) };
            sp.ValueChanged += v => { if (_wipeFilling) return; int ix = _wipeZoneList.GetSelectedItems().FirstOrDefault(-1); if (ix < 0 || ix >= _wipeOpts.Zones.Count) return; set(_wipeOpts.Zones[ix], (float)v); changed(); SavWipeZoneListFill(ix); SavWipeDrawZones(); };
            _wipeSync.Add(() => { int ix = _wipeZoneList.GetSelectedItems().FirstOrDefault(-1); sp.SetValueNoSignal(ix >= 0 && ix < _wipeOpts.Zones.Count ? get(_wipeOpts.Zones[ix]) : 0); });
            fields.AddChild(sp); return sp;
        }
        void Add(WipeZoneShape s)
        {
            if (!SavWipeCameraGround(out var g)) g = Vector3.Zero;
            _wipeOpts.Zones.Add(new WipeZone { Name = $"zone {_wipeOpts.Zones.Count + 1}", Shape = s, X = g.X, Z = -g.Z, Radius = 150, SizeX = 300, SizeZ = 300 });
            if (_wipeOpts.AreaMode == WipeAreaMode.Everywhere) _wipeOpts.AreaMode = WipeAreaMode.InsideZones;
            changed(); SavWipeZoneListFill(_wipeOpts.Zones.Count - 1); SavWipeSyncAll(); SavWipeDrawZones();
        }
        var ac = new Button { Text = "Add circle", TooltipText = "A 150 m circle at the ground point in the centre of the view" }; ac.Pressed += () => Add(WipeZoneShape.Circle);
        var ar = new Button { Text = "Add rectangle", TooltipText = "A 300 × 300 m rectangle at the ground point in the centre of the view" }; ar.Pressed += () => Add(WipeZoneShape.Rectangle);
        var mv = new Button { Text = "Move here", TooltipText = "Centre the selected zone on the view's ground point" };
        mv.Pressed += () => { int ix = _wipeZoneList.GetSelectedItems().FirstOrDefault(-1); if (ix < 0 || !SavWipeCameraGround(out var g)) return; _wipeOpts.Zones[ix].X = g.X; _wipeOpts.Zones[ix].Z = -g.Z; changed(); SavWipeZoneListFill(ix); SavWipeSyncAll(); SavWipeDrawZones(); };
        var go = new Button { Text = "Fly to", TooltipText = "Look at the selected zone" };
        go.Pressed += () => { int ix = _wipeZoneList.GetSelectedItems().FirstOrDefault(-1); if (ix < 0) return; var z = _wipeOpts.Zones[ix]; FocusEntity(new Vector3(z.X, SampleTerrain(z.X, -z.Z), -z.Z), Mathf.Max(z.Radius, Mathf.Max(z.SizeX, z.SizeZ) * 0.5f) * 1.2f); };
        var rm = new Button { Text = "Remove" };
        rm.Pressed += () => { int ix = _wipeZoneList.GetSelectedItems().FirstOrDefault(-1); if (ix < 0) return; _wipeOpts.Zones.RemoveAt(ix); changed(); SavWipeZoneListFill(-1); SavWipeSyncAll(); SavWipeDrawZones(); };
        bh.AddChild(ac); bh.AddChild(ar); bh.AddChild(mv); bh.AddChild(go); bh.AddChild(rm);
        col.AddChild(bh);
        F("X", z => z.X, (z, v) => z.X = v); F("Z", z => z.Z, (z, v) => z.Z = v); F("Radius", z => z.Radius, (z, v) => z.Radius = Mathf.Max(1, v));
        F("Size X", z => z.SizeX, (z, v) => z.SizeX = Mathf.Max(1, v)); F("Size Z", z => z.SizeZ, (z, v) => z.SizeZ = Mathf.Max(1, v));
        col.AddChild(fields);
        _wipeZoneList.ItemSelected += _ => SavWipeSyncAll();
        _wipeSync.Add(() => { if (_wipeZoneList.ItemCount != _wipeOpts.Zones.Count) SavWipeZoneListFill(-1); });
    }

    void SavWipeZoneListFill(int select)
    {
        if (_wipeZoneList == null) return;
        int keep = select >= 0 ? select : _wipeZoneList.GetSelectedItems().FirstOrDefault(-1);
        _wipeZoneList.Clear();
        foreach (var z in _wipeOpts.Zones) _wipeZoneList.AddItem(z.ToString());
        if (keep >= 0 && keep < _wipeZoneList.ItemCount) _wipeZoneList.Select(keep);
    }

    bool SavWipeCameraGround(out Vector3 g)
    {
        g = Vector3.Zero;
        if (_cam == null) return false;
        var c = GetViewport().GetVisibleRect().Size * 0.5f;
        if (RayTerrain(_cam.ProjectRayOrigin(c), _cam.ProjectRayNormal(c), out g)) return true;
        var p = _cam.GlobalPosition; g = new Vector3(p.X, SampleTerrain(p.X, p.Z), p.Z);
        return true;
    }

    void SavWipeDrawZones()
    {
        if (world == null) return;
        if (_wipeZoneMesh == null || !GodotObject.IsInstanceValid(_wipeZoneMesh))
        {
            _wipeZoneMesh = new MeshInstance3D { Name = "WipeZones", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _wipeZoneMesh.MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.55f, 0.1f), NoDepthTest = true, VertexColorUseAsAlbedo = true };
            world.AddChild(_wipeZoneMesh);
        }
        var im = new ImmediateMesh();
        bool any = false;
        if (_wipeOpts.AreaMode != WipeAreaMode.Everywhere || _wipeOpts.Zones.Count > 0)
            foreach (var z in _wipeOpts.Zones)
            {
                var pts = new List<Vector3>();
                if (z.Shape == WipeZoneShape.Circle) for (int k = 0; k <= 96; k++) { float a = k * Mathf.Tau / 96; pts.Add(new Vector3(z.X + z.Radius * Mathf.Cos(a), 0, -(z.Z + z.Radius * Mathf.Sin(a)))); }
                else
                {
                    float hx = z.SizeX * 0.5f, hz = z.SizeZ * 0.5f;
                    var corners = new[] { (-hx, -hz), (hx, -hz), (hx, hz), (-hx, hz), (-hx, -hz) };
                    for (int c = 0; c < 4; c++) for (int k = 0; k < 24; k++) { float u = k / 24f; pts.Add(new Vector3(z.X + Mathf.Lerp(corners[c].Item1, corners[c + 1].Item1, u), 0, -(z.Z + Mathf.Lerp(corners[c].Item2, corners[c + 1].Item2, u)))); }
                    pts.Add(pts[0]);
                }
                im.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
                var col = _wipeOpts.AreaMode == WipeAreaMode.OutsideZones ? new Color(0.3f, 0.8f, 1f) : new Color(1f, 0.55f, 0.1f);
                foreach (var p in pts) { im.SurfaceSetColor(col); im.SurfaceAddVertex(new Vector3(p.X, SampleTerrain(p.X, p.Z) + 2f, p.Z)); }
                im.SurfaceEnd();
                any = true;
            }
        _wipeZoneMesh.Mesh = any ? im : null;
        _wipeZoneMesh.Visible = _wipePanel != null && _wipePanel.Visible;
    }

    void SavWipeSyncAll()
    {
        if (_wipePanel == null) return;
        _wipeFilling = true;
        try
        {
            int pi = Array.IndexOf(SaveWipeOptions.PresetNames, _wipeOpts.Preset);
            _wipePreset.Selected = Math.Max(0, pi);
            _wipePresetHelp.Text = SaveWipeOptions.PresetHelp[Math.Max(0, pi)];
            foreach (var a in _wipeSync) a();
        }
        finally { _wipeFilling = false; }
    }

    // A preset replaces the rule settings; where (zones, area, monuments, kept players, item scope) stays.
    public void SavWipeSetPreset(string name)
    {
        var o = SaveWipeOptions.FromPreset(name);
        o.AreaMode = _wipeOpts.AreaMode; o.Zones = _wipeOpts.Zones; o.ProtectMonuments = _wipeOpts.ProtectMonuments; o.KeepSteamIds = _wipeOpts.KeepSteamIds; o.ItemScope = _wipeOpts.ItemScope;
        o.TeleportX = _wipeOpts.TeleportX; o.TeleportY = _wipeOpts.TeleportY; o.TeleportZ = _wipeOpts.TeleportZ;
        _wipeOpts = o;
        SavWipeSyncAll();
    }

    // ---------------------------------------------------------------- run
    sealed class BusyProgress : IProgress<SaveWipeProgress>
    {
        readonly Busy _b; public BusyProgress(Busy b) => _b = b;
        public void Report(SaveWipeProgress p) { _b.Frac = (float)p.Fraction; _b.Text = p.Stage; }
    }

    // Monument areas of the open map: mesh boxes of its monument prefabs on a 64 m grid (caves excluded: players build there).
    SaveWipeContext SavWipeContext()
    {
        var grid = new Dictionary<(int, int), List<Aabb>>();
        int n = 0;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string ip = InstPath(ins) ?? "";
            if (!ip.Contains("/monument/", StringComparison.OrdinalIgnoreCase) || ip.Contains("cave", StringComparison.OrdinalIgnoreCase)) continue;
            var boxes = InstGeoOf(ins) is InstGeo g && g.Box != null ? g.Box.Where((b, i) => (g.NoPick == null || !g.NoPick[i]) && b.HasVolume() && b.Size.X <= 400f && b.Size.Z <= 400f).ToList() : new List<Aabb>();
            if (boxes.Count == 0 && InstanceAabb(ins, out var bb)) boxes.Add(bb);
            n++;
            foreach (var mb in boxes)
                for (int gx = (int)Mathf.Floor(mb.Position.X / 64f); gx <= (int)Mathf.Floor(mb.End.X / 64f); gx++)
                    for (int gz = (int)Mathf.Floor(mb.Position.Z / 64f); gz <= (int)Mathf.Floor(mb.End.Z / 64f); gz++)
                    { if (!grid.TryGetValue((gx, gz), out var l)) grid[(gx, gz)] = l = new(); l.Add(mb.Grow(2f)); }
        }
        var ctx = new SaveWipeContext();
        ctx.InsideMonument = (x, z) =>
        {
            float gz0 = -z;
            if (!grid.TryGetValue(((int)Mathf.Floor(x / 64f), (int)Mathf.Floor(gz0 / 64f)), out var l)) return false;
            foreach (var b in l) if (x >= b.Position.X && x <= b.End.X && gz0 >= b.Position.Z && gz0 <= b.End.Z) return true;
            return false;
        };
        GD.Print($"[wipe] {n} monuments on the map for 'Leave monuments alone'");
        return ctx;
    }

    void SavWipeRegisterItems()
    {
        foreach (var d in ItemCatalog()) SaveItemTable.Register(d.Id, d.Short, d.Cat);
    }

    public async void SavWipeRun(bool apply)
    {
        if (!SavOpen) { ShowNotice("Server Save", "No server save is open."); return; }
        if (BusyActive) return;
        var probs = _wipeOpts.Validate();
        if (probs.Count > 0) { ShowNotice("Wipe / Reset", string.Join("\n", probs)); return; }
        if (SaveWipe.Rules(_wipeOpts).Count == 0) { SavWipeStatus("Nothing is ticked: choose a preset or some settings first."); return; }
        var o = _wipeOpts.Clone();
        SavSyncTransforms();
        SavWipeRegisterItems();
        var ctx = o.ProtectMonuments ? SavWipeContext() : new SaveWipeContext();
        var b = BusyBegin(apply ? "Wiping server save" : "Previewing wipe", cancellable: true);
        SaveWipeReport r = null;
        try
        {
            var prog = new BusyProgress(b);
            var tok = b.Token;
            var f = _sav;
            r = await BusyExclusive(b, () => apply ? SaveWipe.Apply(f, o, ctx, prog, tok) : SaveWipe.Preview(f, o, ctx, prog, tok));
        }
        catch (OperationCanceledException) { SavWipeStatus(apply ? "Cancelled — the save is unchanged." : "Preview cancelled."); return; }
        catch (Exception ex) { GD.PrintErr("[wipe] " + ex); ShowNotice("Wipe / Reset", "The wipe failed and nothing was changed:\n" + ex.Message); return; }
        finally { BusyEnd(b); }
        SavWipeAfterRun(r, apply, o);
    }

    void SavWipeAfterRun(SaveWipeReport r, bool apply, SaveWipeOptions o)
    {
        _wipeLast = r; _wipeLastApplied = apply;
        if (apply && r.Undo != null && !r.Empty)
        {
            var u = r.Undo; bool grades = o.GradeMode != WipeGradeMode.Keep;
            SavWipeRefreshViews(u, grades);
            Push(new SavOp($"wipe server save ({o.Preset})", () => { u.Undo(); SavWipeRefreshViews(u, grades); }, () => { u.Redo(); SavWipeRefreshViews(u, grades); }));
        }
        SavWipeFillTree(r);
        string what = apply ? (r.Empty ? "Nothing matched: the save is unchanged." : $"Wiped: {r.Summary()}. Save it with ‘Save as new file…’ (Ctrl+Z undoes the wipe).") : $"Preview: {r.Summary()}.";
        SavWipeStatus(what + (r.Warnings.Count > 0 ? "\n" + string.Join("\n", r.Warnings) : "") + $" ({r.Ms} ms)");
        GD.Print($"[wipe] {(apply ? "applied" : "preview")} {o.Preset}: {r.Summary()} in {r.Ms} ms");
        SavPanelRefresh();
    }

    void SavWipeStatus(string s) { if (_wipeStatus != null) _wipeStatus.Text = s; SavMsg(s.Split('\n')[0]); }

    // Views follow the wiped / restored entities: removed ones hidden, edited ones redrawn (grades re-skinned, sleepers moved).
    void SavWipeRefreshViews(SaveWipeUndo u, bool grades)
    {
        foreach (var e in u.DeletedEntities)
            if (_savOf.TryGetValue(e, out var v)) { SavSetVisible(v, !e.Deleted); SavTouch(v); }
        _selection.RemoveAll(i => SavViewOf(i)?.E.Deleted == true);
        if (SavViewOf(_selected)?.E.Deleted == true) SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null);
        var pids = new HashSet<uint>();
        foreach (var e in u.EditedEntities)
        {
            if (!_savOf.TryGetValue(e, out var v)) continue;
            SavTouch(v);
            SavComputeWorld(v);
            if (v.Promoted && v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot))
            {
                if (e.Parent == null && v.Pivot.GetParent() != _savRoot) v.Pivot.Reparent(_savRoot, false);
                var pv = e.Parent != null && _savOf.TryGetValue(e.Parent, out var p) ? p : null;
                if (pv != null && pv.Promoted && v.Pivot.GetParent() == pv.Pivot) v.Pivot.Transform = v.Local; else v.Pivot.GlobalTransform = v.World;
                if (_savOrigXf.ContainsKey(e)) _savOrigXf[e] = (e.Pos, e.Rot);
                InstGeoDirty(v.Ins);
            }
            SavAfterEdit(v);
            SavTouch(v);
            if (e.IsBlock) pids.Add(e.PrefabId);
        }
        if (grades && pids.Count > 0)
        {   // blocks drawn by grade: regroup the changed prefabs by their new grade and rebuild those models
            foreach (var k in _savByKey.Keys.Where(k => pids.Contains(k.Item1)).ToList()) _savByKey.Remove(k);
            foreach (var v in _savV)
            {
                if (v.E.IsPlayer || !pids.Contains(v.E.PrefabId)) continue;
                var key = (v.E.PrefabId, v.E.IsBlock ? v.E.Grade : -1);
                if (!_savByKey.TryGetValue(key, out var l)) _savByKey[key] = l = new List<SavView>();
                l.Add(v);
            }
            foreach (var k in _savByKey.Keys.Where(k => pids.Contains(k.Item1))) if (!_savTplQueue.Contains(k)) _savTplQueue.Enqueue(k);
            _savTplTotal = _savTplQueue.Count;
        }
        _savDirtyView = true;
        SavInspRefresh(); SavPanelRefresh();
    }

    // ---------------------------------------------------------------- results list
    readonly Dictionary<TreeItem, SaveWipeEntry> _wipeRows = new();

    void SavWipeFillTree(SaveWipeReport r)
    {
        _wipeTree.Clear(); _wipeRows.Clear();
        var root = _wipeTree.CreateItem();
        void Section(string title, IEnumerable<(string reason, string count)> rows, string action)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            var s = _wipeTree.CreateItem(root); s.SetText(0, title); s.SetCustomColor(0, new Color(1f, 0.9f, 0.6f)); s.SetSelectable(0, false); s.SetSelectable(1, false);
            foreach (var (reason, count) in list)
            {
                var g = _wipeTree.CreateItem(s); g.SetText(0, reason); g.SetText(1, count); g.Collapsed = true; g.SetSelectable(0, false); g.SetSelectable(1, false);
                var ents = r.Entries.Where(e => e.Action == action && (action == "Items" ? e.Reason.Split(", ").Contains(reason) : e.Reason == reason)).ToList();
                foreach (var e in ents.Take(400))
                {
                    var it = _wipeTree.CreateItem(g);
                    it.SetText(0, $"{e.Prefab} #{e.Uid}");
                    it.SetText(1, string.IsNullOrEmpty(e.Detail) ? $"{e.X:0}, {e.Z:0}" : e.Detail);
                    it.SetTooltipText(0, $"{e.Prefab} #{e.Uid} at {e.X:0.#}, {e.Y:0.#}, {e.Z:0.#}"); it.SetTooltipText(1, e.Detail);
                    _wipeRows[it] = e;
                }
                if (ents.Count > 400) { var more = _wipeTree.CreateItem(g); more.SetText(0, $"… {ents.Count - 400} more (Export report for the full list)"); more.SetSelectable(0, false); }
            }
        }
        Section("Entities removed", r.Removed.Select(k => (k.Key, $"{k.Value.roots} ({k.Value.total} with parts)")), "Removed");
        Section("Items removed", r.Items.Select(k => (k.Key, $"{k.Value.stacks} stacks, {k.Value.amount} items")), "Items");
        Section("Changed", r.Changed.Select(k => (k.Key, k.Value.ToString(CultureInfo.InvariantCulture))), "Changed");
        if (r.Notes.Count > 0) { var n = _wipeTree.CreateItem(root); n.SetText(0, "Notes"); n.SetSelectable(0, false); foreach (var s in r.Notes) { var x = _wipeTree.CreateItem(n); x.SetText(0, s); x.SetSelectable(0, false); } }
    }

    void SavWipeTreePicked()
    {
        var it = _wipeTree.GetSelected();
        if (it == null || !_wipeRows.TryGetValue(it, out var e)) return;
        SavWipeFlyTo(e);
    }

    public string SavWipeFlyTo(SaveWipeEntry e)
    {
        var v = _sav?.ByUid(e.Uid) is SaveEntity se && _savOf.TryGetValue(se, out var sv) ? sv : null;
        if (v != null && !v.E.Deleted)
        {
            if (!_savCatOn[v.Cat]) SavSetCategoryVisible(v.Cat, true);
            SavSelectViews(new List<SavView> { v });
            FocusEntity(v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot) ? v.Pivot.GlobalPosition : v.World.Origin, v.E.IsBlock || v.E.BuildingId != 0 ? 25f : 10f);
            return "selected";
        }
        FocusEntity(new Vector3(e.X, e.Y, -e.Z), 15f);
        return "position";
    }

    // ---------------------------------------------------------------- files
    void SavWipeJsonDialog(bool save)
    {
        _wipeJsonSave = save;
        if (_wipeJsonDlg == null)
        {
            _wipeJsonDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem };
            _wipeJsonDlg.AddFilter("*.json", "Wipe settings");
            _wipeJsonDlg.FileSelected += p => { _wipeJsonDlg.Hide(); SavWipeJsonFile(p, _wipeJsonSave); };
            AddChild(_wipeJsonDlg);
        }
        _wipeJsonDlg.FileMode = save ? FileDialog.FileModeEnum.SaveFile : FileDialog.FileModeEnum.OpenFile;
        _wipeJsonDlg.Title = save ? "Save wipe settings" : "Load wipe settings";
        _wipeJsonDlg.OkButtonText = save ? "Save" : "Load";
        if (save) _wipeJsonDlg.CurrentFile = "wipe-settings.json";
        if (_savPath != null) _wipeJsonDlg.CurrentDir = System.IO.Path.GetDirectoryName(_savPath);
        _wipeJsonDlg.PopupCenteredRatio(0.6f);
    }

    public string SavWipeJsonFile(string path, bool save)
    {
        try
        {
            if (save) { if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path += ".json"; System.IO.File.WriteAllText(path, _wipeOpts.ToJson()); SavWipeStatus("Settings saved to " + path); }
            else { _wipeOpts = SaveWipeOptions.FromJson(System.IO.File.ReadAllText(path)); SavWipeSyncAll(); SavWipeDrawZones(); SavWipeStatus("Settings loaded from " + path); }
            return "ok";
        }
        catch (Exception ex) { ShowNotice("Wipe settings", (save ? "Could not save:\n" : "Could not read the settings:\n") + ex.Message); return "FAIL " + ex.Message; }
    }

    void SavWipeReportDialog()
    {
        if (_wipeLast == null) { SavWipeStatus("Run a preview or a wipe first."); return; }
        if (_wipeReportDlg == null)
        {
            _wipeReportDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export wipe report", OkButtonText = "Export" };
            _wipeReportDlg.AddFilter("*.txt", "Text report (tab separated list)"); _wipeReportDlg.AddFilter("*.json", "JSON report");
            _wipeReportDlg.FileSelected += p => { _wipeReportDlg.Hide(); SavWipeExportReport(p); };
            AddChild(_wipeReportDlg);
        }
        _wipeReportDlg.CurrentFile = System.IO.Path.GetFileNameWithoutExtension(_savPath ?? "save") + (_wipeLastApplied ? ".wipe-report.txt" : ".wipe-preview.txt");
        if (_savPath != null) _wipeReportDlg.CurrentDir = System.IO.Path.GetDirectoryName(_savPath);
        _wipeReportDlg.PopupCenteredRatio(0.6f);
    }

    public string SavWipeExportReport(string path)
    {
        if (_wipeLast == null) return "FAIL no report";
        try
        {
            System.IO.File.WriteAllText(path, path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? _wipeLast.ToJson() : _wipeLast.ToText());
            SavWipeStatus("Report written to " + path);
            return "ok";
        }
        catch (Exception ex) { ShowNotice("Wipe report", "Could not write the report:\n" + ex.Message); return "FAIL " + ex.Message; }
    }

    void SavWipeSaveAsDialog()
    {
        if (!SavOpen) return;
        if (_wipeLast != null && _wipeLastApplied && _sav.IsDirty) { SavWipeSaveAsPick(); return; }
        // only previewed, never run, or undone: the file would still hold everything
        var d = new ConfirmationDialog { Title = "Save as new file", DialogText = "The wipe is not applied to the open save, so the new file would not be wiped.\nPress ‘Apply to the open save’ first, or save the save as it is.", OkButtonText = "Save as it is" };
        AddChild(d);
        d.Confirmed += () => { d.QueueFree(); SavWipeSaveAsPick(); };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
    }

    void SavWipeSaveAsPick()
    {
        if (_wipeSaveDlg == null)
        {
            _wipeSaveDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Save server save as", OkButtonText = "Save" };
            _wipeSaveDlg.AddFilter("*.sav", "Rust server save");
            _wipeSaveDlg.FileSelected += f => { _wipeSaveDlg.Hide(); if (!f.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)) f += ".sav"; SlowOp("Saving server save", () => SavSaveTo(f), System.IO.Path.GetFileName(f)); };
            AddChild(_wipeSaveDlg);
        }
        string sug = SaveWipe.DefaultOutputPath(_savPath);
        _wipeSaveDlg.CurrentDir = System.IO.Path.GetDirectoryName(sug);
        _wipeSaveDlg.CurrentFile = System.IO.Path.GetFileName(sug);
        _wipeSaveDlg.PopupCenteredRatio(0.7f);
    }
}
