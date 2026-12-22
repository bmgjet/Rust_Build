using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Utilities ▸ Job Editor…: builds the JSON job files the command line runs (CommandLine.cs / Jobs*.cs). Steps list,
// a form generated from each job type's field list (every setting, tooltips, ranges; only changed values are written),
// files as a path, embedded base64 or the output of an earlier step, the JSON text, Validate, Save / Open, samples,
// "Copy command line" and "Run now" (runs the job in this editor with the progress window).
public partial class Main
{
    PanelContainer _jeWin; ItemList _jeSteps; VBoxContainer _jeForm; TextEdit _jeJson, _jeLog; Label _jeStatus; LineEdit _jeName, _jeFilter; TabContainer _jeTabs;
    JsonObject _je = new() { ["name"] = "job", ["steps"] = new JsonArray() };
    int _jeSel = -1; string _jePath; FileDialog _jeDlg; Action<string> _jeDlgCb; ProgressBar _jeBar; Button _jeCancel;
    readonly List<(Control row, string text)> _jeRows = new();
    static readonly Color JeChanged = new(1f, 0.82f, 0.45f);

    JsonArray JeStepsArr => _je["steps"] as JsonArray ?? (JsonArray)(_je["steps"] = new JsonArray());

    public void OpenJobEditor()
    {
        if (_jeWin == null) JeBuild();
        _jeWin.Visible = true; _jeWin.MoveToFront();
        if (JeStepsArr.Count == 0) { JeStepsArr.Add(new JsonObject { ["type"] = "procgen" }); _jeSel = 0; }
        JeRefreshAll();
    }

    void JeBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Min(1180, vs.X - 40), h = Mathf.Min(880, MaxWinH() - 20);
        _jeWin = new PanelContainer { Name = "JobEditorWindow", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 70), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _jeWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        var newB = new MenuButton { Text = "New", Flat = false, TooltipText = "Start a new job with one step of this type" };
        foreach (var d in JobDefs) newB.GetPopup().AddItem(d.Title);
        newB.GetPopup().IdPressed += id => { _je = new JsonObject { ["name"] = "job", ["steps"] = new JsonArray(new JsonObject { ["type"] = JobDefs[(int)id].Type }) }; _jePath = null; _jeSel = 0; JeRefreshAll(); };
        top.AddChild(newB);
        var open = new Button { Text = "Open…", TooltipText = "Load a job file (.json)" };
        open.Pressed += () => JeAskFile(false, new[] { "*.json ; Job files" }, JeLoad);
        top.AddChild(open);
        var save = new Button { Text = "Save", TooltipText = "Save the job file" };
        save.Pressed += () => { if (_jePath != null) JeSave(_jePath); else JeAskFile(true, new[] { "*.json ; Job files" }, JeSave); };
        top.AddChild(save);
        var saveAs = new Button { Text = "Save As…" };
        saveAs.Pressed += () => JeAskFile(true, new[] { "*.json ; Job files" }, JeSave);
        top.AddChild(saveAs);
        var samples = new MenuButton { Text = "Samples", Flat = false, TooltipText = "Load a sample job" };
        foreach (var d in JobDefs) samples.GetPopup().AddItem(d.Title);
        samples.GetPopup().AddItem("Procedural map + map picture (two steps)");
        samples.GetPopup().IdPressed += id =>
        {
            var s = id < JobDefs.Count ? JobSample(JobDefs[(int)id].Type) : JobSample(null);
            _je = s.ContainsKey("steps") ? s : new JsonObject { ["name"] = "sample", ["steps"] = new JsonArray(s) };
            _jePath = null; _jeSel = 0; JeRefreshAll();
        };
        top.AddChild(samples);
        top.AddChild(new Label { Text = "  Name" });
        _jeName = new LineEdit { CustomMinimumSize = new Vector2(160, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Job name (shown in the progress lines)" };
        _jeName.TextChanged += t => { _je["name"] = t; JeJsonRefresh(); };
        top.AddChild(_jeName);
        vb.AddChild(top);

        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(split);
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(210, 0) };
        left.AddChild(new Label { Text = "Steps (run in order)" });
        _jeSteps = new ItemList { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(200, 160) };
        _jeSteps.ItemSelected += i => { _jeSel = (int)i; JeFormRefresh(); };
        left.AddChild(_jeSteps);
        var sb = new HFlowContainer();
        var add = new MenuButton { Text = "Add step", Flat = false };
        foreach (var d in JobDefs) add.GetPopup().AddItem(d.Title);
        add.GetPopup().IdPressed += id => { JeStepsArr.Add(new JsonObject { ["type"] = JobDefs[(int)id].Type }); _jeSel = JeStepsArr.Count - 1; JeRefreshAll(); };
        sb.AddChild(add);
        var rem = new Button { Text = "Remove" };
        rem.Pressed += () => { if (_jeSel < 0 || _jeSel >= JeStepsArr.Count) return; JeStepsArr.RemoveAt(_jeSel); _jeSel = Math.Min(_jeSel, JeStepsArr.Count - 1); JeRefreshAll(); };
        sb.AddChild(rem);
        var up = new Button { Text = "▲", TooltipText = "Move up" };
        up.Pressed += () => JeMove(-1);
        var dn = new Button { Text = "▼", TooltipText = "Move down" };
        dn.Pressed += () => JeMove(1);
        sb.AddChild(up); sb.AddChild(dn);
        left.AddChild(sb);
        split.AddChild(left);

        _jeTabs = new TabContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(520, 300) };
        var formTab = new VBoxContainer { Name = "Settings" };
        _jeFilter = new LineEdit { PlaceholderText = "Find a setting…", ClearButtonEnabled = true };
        _jeFilter.TextChanged += JeApplyFilter;
        formTab.AddChild(_jeFilter);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _jeForm = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _jeForm.AddThemeConstantOverride("separation", 3);
        scroll.AddChild(_jeForm);
        formTab.AddChild(scroll);
        _jeTabs.AddChild(formTab);
        var jsonTab = new VBoxContainer { Name = "JSON" };
        _jeJson = new TextEdit { SizeFlagsVertical = Control.SizeFlags.ExpandFill, WrapMode = TextEdit.LineWrappingMode.Boundary };
        jsonTab.AddChild(_jeJson);
        var apply = new Button { Text = "Apply JSON", TooltipText = "Use the text above as the job (the form follows)" };
        apply.Pressed += JeApplyJson;
        jsonTab.AddChild(apply);
        _jeTabs.AddChild(jsonTab);
        _jeTabs.TabChanged += t => { if (t == 1) JeJsonRefresh(); };
        split.AddChild(_jeTabs);

        var bot = new HBoxContainer(); bot.AddThemeConstantOverride("separation", 6);
        var val = new Button { Text = "Validate" };
        val.Pressed += () => JeValidate(true);
        bot.AddChild(val);
        var cmd = new Button { Text = "Copy command line", TooltipText = "The command that runs this job file (save it first; unsaved jobs are copied as --job-base64)" };
        cmd.Pressed += JeCopyCommand;
        bot.AddChild(cmd);
        var run = new Button { Text = "▶ Run now", TooltipText = "Run the job in this editor (steps that open maps replace the open map)" };
        run.Pressed += JeRunAsk;
        bot.AddChild(run);
        _jeStatus = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        bot.AddChild(_jeStatus);
        vb.AddChild(bot);
        var prog = new HBoxContainer();
        _jeBar = new ProgressBar { MinValue = 0, MaxValue = 100, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 18), Visible = false };
        _jeCancel = new Button { Text = "Cancel", Visible = false, TooltipText = "Stop the running job" };
        _jeCancel.Pressed += () => { if (JobRunning) { JobCancel(); JeSetStatus("Cancelling…", true); } };
        prog.AddChild(_jeBar); prog.AddChild(_jeCancel);
        vb.AddChild(prog);
        _jeLog = new TextEdit { Editable = false, CustomMinimumSize = new Vector2(0, 80), WrapMode = TextEdit.LineWrappingMode.Boundary, PlaceholderText = "Run now: steps, progress and results appear here." };
        vb.AddChild(_jeLog);
        MakeFloating(_jeWin, "Job Editor (command-line jobs)", (int)w, (int)h);
    }

    void JeMove(int d)
    {
        int j = _jeSel + d;
        if (_jeSel < 0 || j < 0 || j >= JeStepsArr.Count) return;
        var a = JeStepsArr[_jeSel]; var b = JeStepsArr[j];
        JeStepsArr[_jeSel] = null; JeStepsArr[j] = null;
        JeStepsArr[_jeSel] = b; JeStepsArr[j] = a;
        _jeSel = j; JeRefreshAll();
    }

    void JeRefreshAll()
    {
        if (_jeWin == null) return;
        _jeName.Text = _je["name"]?.ToString() ?? "";
        _jeSteps.Clear();
        for (int i = 0; i < JeStepsArr.Count; i++)
        {
            var s = JeStepsArr[i] as JsonObject;
            var d = JobDefOf(s?["type"]?.ToString() ?? "");
            string id = s?["id"]?.ToString();
            _jeSteps.AddItem($"{i + 1}. {d?.Title ?? s?["type"]?.ToString() ?? "?"}{(string.IsNullOrEmpty(id) ? "" : $"  [{id}]")}");
        }
        if (_jeSel >= JeStepsArr.Count) _jeSel = JeStepsArr.Count - 1;
        if (_jeSel >= 0) _jeSteps.Select(_jeSel);
        JeFormRefresh();
        JeJsonRefresh();
    }

    void JeJsonRefresh() { if (_jeJson != null && _jeTabs?.CurrentTab == 1) _jeJson.Text = _je.ToJsonString(JobPretty); }
    void JeChangedAny() { JeJsonRefresh(); }

    void JeApplyJson()
    {
        var errs = new List<string>();
        var n = JobParseText(_jeJson.Text, errs);
        if (n is not JsonObject o) { JeSetStatus(errs.FirstOrDefault() ?? "the job must be a JSON object", true); return; }
        _je = o.ContainsKey("steps") ? o : new JsonObject { ["name"] = o["name"]?.ToString() ?? "job", ["steps"] = new JsonArray(JeWithout(o, "name")) };
        _jeSel = JeStepsArr.Count > 0 ? 0 : -1;
        JeRefreshAll();
        JeValidate(true);
    }
    static JsonObject JeWithout(JsonObject o, string key) { var c = (JsonObject)o.DeepClone(); c.Remove(key); return c; }

    void JeSetStatus(string s, bool bad) { if (_jeStatus == null) return; _jeStatus.Text = s; _jeStatus.Modulate = bad ? new Color(1f, 0.6f, 0.55f) : new Color(0.7f, 1f, 0.75f); }

    JobSpec JeValidate(bool show)
    {
        var errs = new List<string>();
        var spec = JobValidate(JsonNode.Parse(_je.ToJsonString()), errs);
        if (show)
        {
            if (spec == null) JeSetStatus($"{errs.Count} problem(s): " + string.Join("  •  ", errs.Take(8)) + (errs.Count > 8 ? " …" : ""), true);
            else { int need = JobNeedOf(spec); JeSetStatus($"Valid: {spec.Steps.Count} step(s); {(need == JobNeedNone ? "runs headless (no editor needed)" : need == JobNeedEditor ? "opens maps in the editor (headless works)" : "records video: needs a window")}.", false); }
        }
        return spec;
    }

    // ---------------------------------------------------------------- files
    void JeAskFile(bool save, string[] filters, Action<string> cb)
    {
        if (_jeDlg == null)
        {
            _jeDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem };
            _jeDlg.FileSelected += p => { var c = _jeDlgCb; _jeDlgCb = null; c?.Invoke(p); };
            AddChild(_jeDlg);
        }
        _jeDlg.FileMode = save ? FileDialog.FileModeEnum.SaveFile : FileDialog.FileModeEnum.OpenFile;
        _jeDlg.Title = save ? "Save job" : "Open";
        _jeDlg.Filters = filters;
        if (save) _jeDlg.CurrentFile = string.Concat((_je["name"]?.ToString() ?? "job").Split(Path.GetInvalidFileNameChars())) + ".json";
        if (_jePath != null && Directory.Exists(Path.GetDirectoryName(_jePath))) _jeDlg.CurrentDir = Path.GetDirectoryName(_jePath);
        _jeDlgCb = cb;
        _jeDlg.PopupCentered(new Vector2I(900, 600));
    }

    void JeLoad(string p)
    {
        try
        {
            var errs = new List<string>();
            var n = JobParseText(File.ReadAllText(p), errs);
            if (n is not JsonObject o) { JeSetStatus(errs.FirstOrDefault() ?? "not a job file", true); return; }
            _je = o.ContainsKey("steps") ? o : new JsonObject { ["name"] = o["name"]?.ToString() ?? Path.GetFileNameWithoutExtension(p), ["steps"] = new JsonArray(JeWithout(o, "name")) };
            _jePath = p; _jeSel = JeStepsArr.Count > 0 ? 0 : -1;
            JeRefreshAll();
            JeValidate(true);
        }
        catch (Exception e) { JeSetStatus("Could not open: " + e.Message, true); }
    }

    void JeSave(string p)
    {
        try
        {
            if (!p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) p += ".json";
            File.WriteAllText(p, _je.ToJsonString(JobPretty));
            _jePath = p;
            var spec = JeValidate(false);
            JeSetStatus($"Saved {p}{(spec == null ? " (it has problems: Validate shows them)" : "")}.", spec == null);
        }
        catch (Exception e) { JeSetStatus("Could not save: " + e.Message, true); }
    }

    string JeCommandLine(string jobArg)
    {
        string exe = OS.GetExecutablePath();
        bool exported = OS.HasFeature("template");
        string q(string s) => s.Contains(' ') || s.Contains('\'') ? $"\"{s}\"" : s;
        string pre = exported ? q(exe) : $"{q(exe)} --path {q(ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\'))}";
        return $"{pre} --headless -- {jobArg}";
    }

    void JeCopyCommand()
    {
        string arg = _jePath != null ? $"--job \"{_jePath}\"" : "--job-base64 " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(_je.ToJsonString()));
        string cmd = JeCommandLine(arg);
        DisplayServer.ClipboardSet(cmd);
        JeSetStatus(_jePath != null ? "Command line copied (it runs the saved file; save again after changes)." : $"Command line copied with the job as base64 ({cmd.Length:N0} characters). Save the job to get a short command.", false);
    }

    // ---------------------------------------------------------------- form
    void JeFormRefresh()
    {
        if (_jeForm == null) return;
        foreach (var c in _jeForm.GetChildren()) { _jeForm.RemoveChild(c); c.QueueFree(); }
        _jeRows.Clear(); _jeFileCommits.Clear();
        if (_jeSel < 0 || _jeSel >= JeStepsArr.Count || JeStepsArr[_jeSel] is not JsonObject st) { _jeForm.AddChild(new Label { Text = "Add a step (left)." }); return; }
        var def = JobDefOf(st["type"]?.ToString() ?? "");
        if (def == null) { _jeForm.AddChild(new Label { Text = $"Unknown job type '{st["type"]}'. Change it in the JSON tab." }); return; }
        var head = new Label { Text = def.Title, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        head.AddThemeFontSizeOverride("font_size", 15);
        _jeForm.AddChild(head);
        var desc = new Label { Text = def.Desc, AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(0.8f, 0.85f, 0.95f) };
        _jeForm.AddChild(desc);
        var fields = JobStepFields(def).Where(f => f.Key != "type").ToArray();
        JeFields(_jeForm, st, fields, "Step", 0);
        JeApplyFilter(_jeFilter?.Text ?? "");
    }

    void JeFields(VBoxContainer parent, JsonObject obj, JF[] fields, string defaultGroup, int depth)
    {
        var groups = fields.Select(f => f.Group ?? defaultGroup).Distinct().ToList();
        int gi = 0;
        foreach (var g in groups)
        {
            var box = new VBoxContainer();
            box.AddThemeConstantOverride("separation", 2);
            bool open = groups.Count == 1 || gi < 2 || depth > 0 && groups.Count <= 3;
            if (groups.Count > 1)
            {
                var hb = new Button { Text = (open ? "▾ " : "▸ ") + g, Flat = true, Alignment = HorizontalAlignment.Left };
                hb.AddThemeColorOverride("font_color", new Color(0.62f, 0.8f, 1f));
                hb.Pressed += () => { box.Visible = !box.Visible; hb.Text = (box.Visible ? "▾ " : "▸ ") + g; };
                parent.AddChild(hb);
                box.SetMeta("je_group", true);
            }
            box.Visible = open;
            var m = new MarginContainer(); m.AddThemeConstantOverride("margin_left", groups.Count > 1 ? 12 : 0);
            m.AddChild(box);
            parent.AddChild(m);
            foreach (var f in fields.Where(f => (f.Group ?? defaultGroup) == g)) JeRow(box, obj, f, g);
            gi++;
        }
    }

    string JeTip(JF f)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string t = f.Key + (string.IsNullOrEmpty(f.Tip) ? "" : "\n" + f.Tip);
        if (f.Def is JsonValue dv && f.Kind is not (JK.Obj or JK.ObjArr or JK.Map)) t += $"\nDefault: {JobGenText(dv)}";
        if (f.Min != null && f.Max != null) t += $"\nRange: {f.Min.Value.ToString(inv)} – {f.Max.Value.ToString(inv)}{(f.Unbounded ? " (more allowed)" : "")}";
        return t;
    }

    void JeSetVal(JsonObject obj, JF f, JsonNode v, Label lbl)
    {
        bool isDef = v == null || (f.Def != null && JsonNode.DeepEquals(v, f.Def)) || (v is JsonValue sv && sv.TryGetValue(out string s) && s.Length == 0 && (f.Def == null || f.Def.ToString() == ""));
        if (isDef) obj.Remove(f.Key); else obj[f.Key] = v;
        if (lbl != null) lbl.Modulate = isDef ? Colors.White : JeChanged;
        if (f.Key == "id" || f.Key == "type") JeRefreshStepsOnly();
        JeChangedAny();
    }

    void JeRefreshStepsOnly()
    {
        for (int i = 0; i < JeStepsArr.Count && i < _jeSteps.ItemCount; i++)
        {
            var s = JeStepsArr[i] as JsonObject; var d = JobDefOf(s?["type"]?.ToString() ?? ""); string id = s?["id"]?.ToString();
            _jeSteps.SetItemText(i, $"{i + 1}. {d?.Title ?? "?"}{(string.IsNullOrEmpty(id) ? "" : $"  [{id}]")}");
        }
    }

    void JeRow(VBoxContainer parent, JsonObject obj, JF f, string group)
    {
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 8);
        var lbl = new Label { Text = f.Label, CustomMinimumSize = new Vector2(240, 0), AutowrapMode = TextServer.AutowrapMode.WordSmart, TooltipText = JeTip(f), MouseFilter = Control.MouseFilterEnum.Pass };
        JsonNode cur = obj[f.Key];
        if (cur != null) lbl.Modulate = JeChanged;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Control ctl = null;
        switch (f.Kind)
        {
            case JK.Bool:
            {
                bool v = cur is JsonValue jv ? (jv.TryGetValue(out bool b) ? b : jv.ToString() == "true") : f.Def is JsonValue dv && dv.TryGetValue(out bool db) && db;
                var c = new CheckBox { ButtonPressed = v };
                c.Toggled += on => JeSetVal(obj, f, on, lbl);
                ctl = c; break;
            }
            case JK.Int:
            case JK.Num:
            {
                double v = cur is JsonValue jv && double.TryParse(JobGenText(jv), System.Globalization.NumberStyles.Float, inv, out var x) ? x : JobNum(f.Def, out double dd) ? dd : 0;
                var s = new SpinBox { MinValue = f.Min ?? -1e9, MaxValue = f.Max ?? 1e9, AllowGreater = f.Unbounded || f.Max == null, AllowLesser = f.Unbounded || f.Min == null, CustomMinimumSize = new Vector2(150, 0), SelectAllOnFocus = true };
                if (f.Kind == JK.Int) { s.Step = 1; s.Rounded = true; } else { s.Step = 0; s.CustomArrowStep = f.Step > 0 ? f.Step : 0.01; }
                s.Value = v;
                s.ValueChanged += x2 => JeSetVal(obj, f, f.Kind == JK.Int ? JsonValue.Create((long)Math.Round(x2)) : JsonValue.Create(Math.Round(x2, 6)), lbl);
                ctl = s; break;
            }
            case JK.Enum:
            {
                var o = new OptionButton { CustomMinimumSize = new Vector2(180, 0), FitToLongestItem = false };
                foreach (var e in f.Enum) o.AddItem(e);
                string v = cur?.ToString() ?? f.Def?.ToString() ?? f.Enum[0];
                o.Selected = Math.Max(0, Array.FindIndex(f.Enum, e => string.Equals(e, v, StringComparison.OrdinalIgnoreCase)));
                o.ItemSelected += i => JeSetVal(obj, f, f.Enum[i], lbl);
                if (f.Key == "type") o.Disabled = true;
                ctl = o; break;
            }
            case JK.Time:
            {
                var e = new LineEdit { Text = cur == null ? "" : JobGenText(cur), PlaceholderText = "seconds or m:ss.f (empty = default)", CustomMinimumSize = new Vector2(180, 0) };
                e.TextChanged += t =>
                {
                    if (t.Trim().Length == 0) { e.Modulate = Colors.White; JeSetVal(obj, f, null, lbl); return; }
                    bool ok = JobParseTime(JsonValue.Create(t)) != null;
                    e.Modulate = ok ? Colors.White : new Color(1f, 0.55f, 0.5f);
                    if (ok) JeSetVal(obj, f, t.Trim(), lbl);
                };
                ctl = e; break;
            }
            case JK.File: ctl = JeFileCtl(obj, f, lbl); break;
            case JK.Flags:
            {
                long mask = JobNum(cur, out double md) ? (long)md : cur is JsonArray ma ? ma.Select(x => Array.FindIndex(f.Flags, n => string.Equals(n, x?.ToString(), StringComparison.OrdinalIgnoreCase))).Where(i => i >= 0).Aggregate(0L, (a, i) => a | (1L << i)) : JobNum(f.Def, out double dd) ? (long)dd : 0;
                var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(300, 0) };
                var boxes = new List<CheckBox>();
                for (int i = 0; i < f.Flags.Length; i++)
                {
                    var cb = new CheckBox { Text = f.Flags[i], ButtonPressed = (mask & (1L << i)) != 0 };
                    cb.Toggled += _ =>
                    {
                        long m2 = 0; for (int k = 0; k < boxes.Count; k++) if (boxes[k].ButtonPressed) m2 |= 1L << k;
                        long def = JobNum(f.Def, out double x) ? (long)x : 0;
                        JeSetVal(obj, f, m2 == def ? null : new JsonArray(f.Flags.Where((n, k) => (m2 & (1L << k)) != 0).Select(n => (JsonNode)n).ToArray()), lbl);
                    };
                    boxes.Add(cb); flow.AddChild(cb);
                }
                ctl = flow; break;
            }
            case JK.StrArr:
            {
                var cur2 = cur is JsonArray ca ? ca.Select(x => x?.ToString() ?? "").ToList() : new List<string>();
                if (f.Enum != null)
                {
                    var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(300, 0) };
                    var boxes = new List<CheckBox>();
                    foreach (var n in f.Enum)
                    {
                        var cb = new CheckBox { Text = n, ButtonPressed = cur2.Contains(n, StringComparer.OrdinalIgnoreCase) };
                        cb.Toggled += _ => { var sel = boxes.Where(b => b.ButtonPressed).Select(b => (JsonNode)b.Text).ToArray(); JeSetVal(obj, f, sel.Length == 0 ? null : new JsonArray(sel), lbl); };
                        boxes.Add(cb); flow.AddChild(cb);
                    }
                    ctl = flow;
                }
                else
                {
                    var e = new LineEdit { Text = string.Join(", ", cur2), PlaceholderText = "comma separated", CustomMinimumSize = new Vector2(220, 0) };
                    e.TextChanged += t => { var l = t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray(); JeSetVal(obj, f, l.Length == 0 ? null : new JsonArray(l), lbl); };
                    ctl = e;
                }
                break;
            }
            case JK.IntArr:
            {
                var set = cur is JsonArray a ? a.Select(x => JobNum(x, out double d) ? (int)d : -1).ToHashSet() : new HashSet<int>();
                var vb = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                if (f.Key == "disabled_steps")
                {
                    var pipe = JobPipeline();
                    for (int i = 0; i < pipe.Count; i++)
                    {
                        int idx = i;
                        var cb = new CheckBox { Text = $"skip {i}. {pipe[i].Description}", ButtonPressed = set.Contains(i) };
                        cb.Toggled += on => { if (on) set.Add(idx); else set.Remove(idx); JeSetVal(obj, f, set.Count == 0 ? null : new JsonArray(set.OrderBy(x => x).Select(x => (JsonNode)x).ToArray()), lbl); };
                        vb.AddChild(cb);
                    }
                }
                else
                {
                    var e = new LineEdit { Text = string.Join(", ", set.OrderBy(x => x)), PlaceholderText = "comma separated numbers" };
                    e.TextChanged += t => { var l = t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => long.TryParse(x, out var n) ? n : (long?)null).Where(n => n != null).Select(n => (JsonNode)n.Value).ToArray(); JeSetVal(obj, f, l.Length == 0 ? null : new JsonArray(l), lbl); };
                    vb.AddChild(e);
                }
                ctl = vb; break;
            }
            case JK.Obj:
            case JK.Map:
            {
                var sub = cur as JsonObject ?? new JsonObject();
                var holder = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddChild(lbl); parent.AddChild(row);
                var m = new MarginContainer(); m.AddThemeConstantOverride("margin_left", 14); m.AddChild(holder); parent.AddChild(m);
                var subFields = (f.Sub ?? Array.Empty<JF>()).Select(x => { var c = x.Clone(); c.Group = x.Group; return c; }).ToArray();
                void Commit() { if (sub.Count == 0) obj.Remove(f.Key); else obj[f.Key] = sub; lbl.Modulate = sub.Count == 0 ? Colors.White : JeChanged; JeChangedAny(); }
                if (f.Kind == JK.Map && subFields.Length > 200)
                {
                    // many keys (step parameters): pick a group, then its fields
                    var groups = subFields.Select(x => x.Group ?? "").Distinct().ToList();
                    var pick = new OptionButton { FitToLongestItem = false, CustomMinimumSize = new Vector2(300, 0) };
                    foreach (var g in groups) pick.AddItem(g + (sub.Any(kv => subFields.Any(x => x.Key == kv.Key && x.Group == g)) ? "  •" : ""));
                    var area = new VBoxContainer();
                    void Fill(int gi)
                    {
                        foreach (var c in area.GetChildren()) { area.RemoveChild(c); c.QueueFree(); }
                        foreach (var x in subFields.Where(x => (x.Group ?? "") == groups[gi])) JeSubRow(area, sub, x, Commit);
                    }
                    pick.ItemSelected += i => Fill((int)i);
                    holder.AddChild(pick); holder.AddChild(area);
                    if (groups.Count > 0) Fill(0);
                }
                else
                {
                    var inner = new VBoxContainer();
                    holder.AddChild(inner);
                    var groups = subFields.Select(x => x.Group ?? f.Label).Distinct().ToList();
                    foreach (var g in groups)
                    {
                        var box = new VBoxContainer { Visible = groups.Count <= 1 };
                        if (groups.Count > 1)
                        {
                            var hb = new Button { Text = "▸ " + g, Flat = true, Alignment = HorizontalAlignment.Left };
                            hb.AddThemeColorOverride("font_color", new Color(0.62f, 0.8f, 1f));
                            hb.Pressed += () => { box.Visible = !box.Visible; hb.Text = (box.Visible ? "▾ " : "▸ ") + g; };
                            inner.AddChild(hb);
                            box.SetMeta("je_group", true);
                        }
                        var mm = new MarginContainer(); mm.AddThemeConstantOverride("margin_left", groups.Count > 1 ? 12 : 0); mm.AddChild(box); inner.AddChild(mm);
                        foreach (var x in subFields.Where(x => (x.Group ?? f.Label) == g)) JeSubRow(box, sub, x, Commit);
                    }
                }
                _jeRows.Add((row, (f.Key + " " + f.Label + " " + group).ToLowerInvariant()));
                return;
            }
            case JK.ObjArr:
            {
                var arr = cur as JsonArray ?? new JsonArray();
                row.AddChild(lbl); parent.AddChild(row);
                var holder = new VBoxContainer(); var m = new MarginContainer(); m.AddThemeConstantOverride("margin_left", 14); m.AddChild(holder); parent.AddChild(m);
                void Commit() { if (arr.Count == 0) obj.Remove(f.Key); else obj[f.Key] = arr; lbl.Modulate = arr.Count == 0 ? Colors.White : JeChanged; JeChangedAny(); }
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JsonObject item) continue;
                    int idx = i;
                    var hdr = new HBoxContainer();
                    hdr.AddChild(new Label { Text = $"#{i + 1}", Modulate = new Color(0.62f, 0.8f, 1f) });
                    var del = new Button { Text = "Remove", Flat = true };
                    del.Pressed += () => { arr.RemoveAt(idx); Commit(); JeFormRefresh(); };
                    hdr.AddChild(del);
                    holder.AddChild(hdr);
                    var ib = new VBoxContainer();
                    var im = new MarginContainer(); im.AddThemeConstantOverride("margin_left", 10); im.AddChild(ib); holder.AddChild(im);
                    foreach (var x in f.Sub) JeSubRow(ib, item, x, Commit);
                }
                var addB = new Button { Text = "Add " + f.Label.TrimEnd('s').ToLowerInvariant() + "…" };
                addB.Pressed += () =>
                {
                    var fileF = f.Sub.FirstOrDefault(x => x.Kind == JK.File);
                    if (fileF?.Exts != null)
                        JeAskFile(false, new[] { string.Join(", ", fileF.Exts.Select(e => "*" + e)) + " ; " + fileF.Label }, p => { arr.Add(new JsonObject { [fileF.Key] = p }); Commit(); JeFormRefresh(); });
                    else { arr.Add(new JsonObject()); Commit(); JeFormRefresh(); }
                };
                holder.AddChild(addB);
                _jeRows.Add((row, (f.Key + " " + f.Label + " " + group).ToLowerInvariant()));
                return;
            }
            default:
            {
                var e = new LineEdit { Text = cur?.ToString() ?? f.Def?.ToString() ?? "", CustomMinimumSize = new Vector2(220, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                e.TextChanged += t => JeSetVal(obj, f, t, lbl);
                ctl = e; break;
            }
        }
        ctl.TooltipText = JeTip(f);
        if (ctl is not HFlowContainer and not VBoxContainer) ctl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(lbl); row.AddChild(ctl);
        parent.AddChild(row);
        _jeRows.Add((row, (f.Key + " " + f.Label + " " + group).ToLowerInvariant()));
    }

    // a field of a nested object (settings, custom prefab rule, free camera): same controls, then the parent commits
    void JeSubRow(VBoxContainer parent, JsonObject sub, JF f, Action commit)
    {
        int before = _jeRows.Count;
        JeRow(parent, sub, f, f.Group ?? "");
        // JeSetVal already wrote into `sub`; attach it to its parent after every change
        var row = parent.GetChild(parent.GetChildCount() - 1);
        foreach (var c in row.GetChildren())
        {
            switch (c)
            {
                case CheckBox cb: cb.Toggled += _ => commit(); break;
                case SpinBox sb: sb.ValueChanged += _ => commit(); break;
                case OptionButton ob: ob.ItemSelected += _ => commit(); break;
                case LineEdit le: le.TextChanged += _ => commit(); break;
                case HFlowContainer fl: foreach (var k in fl.GetChildren()) if (k is CheckBox kb) kb.Toggled += _ => commit(); break;
                case HBoxContainer fileRow: fileRow.SetMeta("je_commit", true); _jeFileCommits[fileRow] = commit; break;
            }
        }
    }
    readonly Dictionary<HBoxContainer, Action> _jeFileCommits = new();

    // file setting: path / embedded base64 / output of an earlier step (+ the field's special words, e.g. auto)
    Control JeFileCtl(JsonObject obj, JF f, Label lbl)
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var modes = new List<string>();
        if (f.Specials != null) modes.AddRange(f.Specials);
        modes.Add("File path"); modes.Add("Embedded (base64)");
        var earlier = new List<string>();
        for (int i = 0; i < _jeSel && i < JeStepsArr.Count; i++) earlier.Add((JeStepsArr[i] as JsonObject)?["id"]?.ToString() is string id && id.Length > 0 ? id : $"step{i + 1}");
        if (earlier.Count > 0) modes.Add("Output of a step");
        var mode = new OptionButton { FitToLongestItem = false, CustomMinimumSize = new Vector2(130, 0) };
        foreach (var m in modes) mode.AddItem(m);
        var area = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddChild(mode); row.AddChild(area);
        JsonNode cur = obj[f.Key];
        string curMode = cur switch
        {
            null => f.Specials?.FirstOrDefault() ?? "File path",
            JsonObject o when o.ContainsKey("step") => "Output of a step",
            JsonObject o when o.ContainsKey("base64") => "Embedded (base64)",
            JsonObject => "File path",
            _ when f.Specials != null && f.Specials.Contains(cur.ToString()) => cur.ToString(),
            _ when cur.ToString().StartsWith("data:") || cur.ToString().StartsWith("base64:") => "Embedded (base64)",
            _ => "File path",
        };
        if (!modes.Contains(curMode)) curMode = "File path";
        mode.Selected = modes.IndexOf(curMode);
        void Set(JsonNode v) { JeSetVal(obj, f, v, lbl); if (_jeFileCommits.TryGetValue(row, out var c)) c(); }
        string filters = f.Exts == null ? "* ; All files" : string.Join(", ", f.Exts.Select(e => "*" + e)) + " ; " + f.Label;
        void Fill(string m, bool fromUser)
        {
            foreach (var c in area.GetChildren()) { area.RemoveChild(c); c.QueueFree(); }
            if (f.Specials != null && f.Specials.Contains(m)) { area.AddChild(new Label { Text = "", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }); if (fromUser) Set(m == f.Specials[0] && f.Def == null ? null : JsonValue.Create(m)); return; }
            if (m == "File path")
            {
                string p = obj[f.Key] is JsonObject po && po["path"] != null ? po["path"].ToString() : obj[f.Key] is JsonValue pv && !(f.Specials?.Contains(pv.ToString()) ?? false) && !pv.ToString().StartsWith("data:") ? pv.ToString() : "";
                var e = new LineEdit { Text = p, PlaceholderText = "path (relative = next to the job file)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(200, 0) };
                e.TextChanged += t => Set(t.Trim().Length == 0 ? null : JsonValue.Create(t.Trim()));
                var b = new Button { Text = "Browse…" };
                b.Pressed += () => JeAskFile(false, new[] { filters }, path => { e.Text = path; Set(path); });
                area.AddChild(e); area.AddChild(b);
                if (fromUser) Set(p.Length == 0 ? null : JsonValue.Create(p));
            }
            else if (m == "Embedded (base64)")
            {
                string info = obj[f.Key] is JsonObject eo && eo["base64"] != null ? $"{eo["name"] ?? "file"} ({(eo["base64"].ToString().Length * 3 / 4) / 1024.0:N0} KB embedded)" : "nothing embedded yet";
                var l = new Label { Text = info, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
                var b = new Button { Text = "Embed file…", TooltipText = "The file's bytes go into the job as base64 (the job then works on any machine)" };
                b.Pressed += () => JeAskFile(false, new[] { filters }, path =>
                {
                    try
                    {
                        var bytes = File.ReadAllBytes(path);
                        Set(new JsonObject { ["base64"] = Convert.ToBase64String(bytes), ["name"] = Path.GetFileName(path) });
                        l.Text = $"{Path.GetFileName(path)} ({bytes.Length / 1024.0:N0} KB embedded)";
                    }
                    catch (Exception ex) { JeSetStatus("Could not read the file: " + ex.Message, true); }
                });
                area.AddChild(l); area.AddChild(b);
                if (fromUser && obj[f.Key] is not JsonObject) Set(null);
            }
            else
            {
                var o = new OptionButton { FitToLongestItem = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                foreach (var id in earlier) o.AddItem(id);
                string curId = obj[f.Key] is JsonObject so && so["step"] != null ? so["step"].ToString() : earlier.Last();
                o.Selected = Math.Max(0, earlier.IndexOf(curId));
                void Pick(int i)
                {
                    // the earlier step gets the id if it had none
                    if (JeStepsArr[i] is JsonObject es && string.IsNullOrEmpty(es["id"]?.ToString())) { es["id"] = earlier[i]; JeRefreshStepsOnly(); }
                    Set(new JsonObject { ["step"] = earlier[i] });
                }
                o.ItemSelected += i => Pick((int)i);
                area.AddChild(o);
                if (fromUser) Pick(o.Selected);
            }
        }
        mode.ItemSelected += i => Fill(modes[(int)i], true);
        Fill(curMode, false);
        return row;
    }

    void JeApplyFilter(string text)
    {
        text = (text ?? "").Trim().ToLowerInvariant();
        foreach (var (row, t) in _jeRows)
        {
            if (!GodotObject.IsInstanceValid(row)) continue;
            row.Visible = text.Length == 0 || t.Contains(text);
            if (text.Length > 0 && row.Visible)
                for (Node n = row.GetParent(); n != null && n != _jeForm; n = n.GetParent())
                    if (n is VBoxContainer vb && vb.HasMeta("je_group")) vb.Visible = true;
        }
    }

    // ---------------------------------------------------------------- run now
    void JeRunAsk()
    {
        var spec = JeValidate(true);
        if (spec == null) return;
        if (JobRunning || _genRunning || _cinPlaying || _encBusy) { JeSetStatus("Something is already running (a job, the generator or a recording).", true); return; }
        int need = JobNeedOf(spec);
        if (need >= JobNeedEditor && _world != null && (_undoStack.Count > 0 || _ldMapDiffers))
        {
            var dlg = new ConfirmationDialog { Title = "Run job", DialogText = "This job opens maps in the editor: the open map is closed and its unsaved changes are lost.\nRun it now?", OkButtonText = "Run" };
            dlg.Confirmed += () => { dlg.QueueFree(); _ = JeRun(spec); };
            dlg.Canceled += () => dlg.QueueFree();
            AddChild(dlg); dlg.PopupCentered();
            return;
        }
        _ = JeRun(spec);
    }

    async Task JeRun(JobSpec spec)
    {
        string baseDir = _jePath != null ? Path.GetDirectoryName(_jePath) : System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) baseDir = UserDataDir;
        spec.BaseDir = baseDir;
        string outDir = spec.OutDir is string od && od.Length > 0 ? Path.GetFullPath(Path.IsPathRooted(od) ? od : Path.Combine(baseDir, od)) : baseDir;
        _jeLog.Text = "";
        void Line(string s) { _jeLog.Text += s + "\n"; _jeLog.ScrollVertical = _jeLog.GetLineCount(); }
        Line($"Running '{spec.Name}': {spec.Steps.Count} step(s), outputs in {outDir}");
        _jeBar.Value = 0; _jeBar.Visible = true; _jeCancel.Visible = true;
        var ctx = new JobCtx { BaseDir = baseDir, OutDir = outDir, InEditor = true, IntervalMs = 100 };
        ctx.Sink = e => Callable.From(() =>
        {
            string ev = e["event"]?.ToString();
            if (ev == "progress") { _jeBar.Value = (double)e["pct"]; JeSetStatus($"Step {e["step"]}/{e["steps"]} {e["type"]}: {e["msg"]}", false); }
            else if (ev == "log") Line("  " + e["msg"]);
            else if (ev == "step") Line(e["state"]?.ToString() == "start" ? $"step {e["step"]}: {e["type"]}" : $"  done in {e["seconds"]} s → {e["output"]}");
        }).CallDeferred();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (code, msg, outs) = await JobRunAll(spec, ctx);
        _jeBar.Visible = false; _jeCancel.Visible = false;
        // base64 outputs have no receiver here: keep them as files in the output folder
        foreach (var o in outs.OfType<JsonObject>())
            if (o["base64"] is JsonNode b)
            {
                string p = Path.Combine(outDir, o["name"]?.ToString() ?? "output.bin");
                try { File.WriteAllBytes(p, Convert.FromBase64String(b.ToString())); o.Remove("base64"); o["path"] = p; } catch { }
            }
        var paths = outs.OfType<JsonObject>().Select(o => o["path"]?.ToString()).Where(p => p != null).ToList();
        if (code == Cli.ExitOk)
        {
            Line($"Finished in {sw.Elapsed.TotalSeconds:F0} s: {string.Join(", ", paths)}");
            JeSetStatus($"Done in {sw.Elapsed.TotalSeconds:F0} s: {string.Join(", ", paths.Select(Path.GetFileName))}", false);
            Notify($"Job '{spec.Name}' finished: {string.Join(", ", paths.Select(Path.GetFileName))}");
        }
        else
        {
            Line($"{(code == Cli.ExitCancelled ? "Cancelled" : "Failed")} (code {code}): {msg}");
            JeSetStatus($"{(code == Cli.ExitCancelled ? "Cancelled" : "Failed")}: {msg}", true);
            Notify($"Job '{spec.Name}' {(code == Cli.ExitCancelled ? "cancelled" : "failed: " + msg)}", code == Cli.ExitCancelled ? LogNotice : LogWarn);
        }
        _jeLastRun = $"{code} {msg} | {string.Join(", ", paths)}";
    }
    string _jeLastRun = "";
}
