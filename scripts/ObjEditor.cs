using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using FileAccess = System.IO.FileAccess;

namespace RustBuild;

// Tools ▸ Utilities ▸ OBJ Editor…: gives an OBJ what it is missing without a 3D program. It opens the OBJ, lists every material
// it uses with what is wrong (no material file, texture files that cannot be found, no texture), shows the model, and lets you
// set colour, opacity, roughness, glow and the Colour / Normal / Emission / Opacity textures for one material or many at once.
// Find Textures looks through a folder by file name and by material name (mat_3.png, mat_3_normal.png…).
// Save writes the .mtl next to the OBJ (the old one is kept once as .mtl.bak, lines it does not know are preserved); the
// geometry is not touched, the OBJ only gains an "mtllib" line when it had none.
public partial class Main
{
    static readonly (string Key, string Label, string Tip)[] OeSlots =
    {
        (CmSlotColour, "Colour", "map_Kd: the picture on the surface"),
        (CmSlotNormal, "Normal", "map_Bump: normal map for surface detail"),
        (CmSlotEmission, "Emission", "map_Ke: parts of the surface that glow"),
        (CmSlotOpacity, "Opacity", "map_d: see-through parts; a picture with alpha, or black = hidden, white = solid"),
    };

    sealed class OeMat : CmMtlMat { public int Tris; public bool InFile, Used; public StandardMaterial3D Pv; public readonly List<(MeshInstance3D Mi, int Surf)> Parts = new(); }

    PanelContainer _oeWin; Tree _oeTree; LineEdit _oeFilter; CheckBox _oeOnlyBad, _oeCopyTex, _oeHighlight; Label _oeFacts, _oeHeading; Button _oeFind, _oeSave, _oeSaveImp, _oeAll;
    ColorPickerButton _oeKd, _oeKe; SpinBox _oeAlpha, _oeRough; readonly LineEdit[] _oePath = new LineEdit[4]; TextureRect _oeThumb, _oeView;
    SubViewport _oeVp; Node3D _oeRoot; Camera3D _oeCam; FileDialog _oeDlg; string _oeDlgMode; int _oeDlgSlot; Godot.Timer _oeTick;
    string _oeFile, _oeMtl; bool _oeHasLib, _oeDirty, _oeFilling, _oeSelDirty, _oeNoUv, _oeNoNormals, _oeBusy;
    List<OeMat> _oeMats = new(); List<OeMat> _oeSel = new(); long _oeVerts, _oeTrisAll;
    readonly Dictionary<string, ImageTexture> _oeTex = new(); readonly HashSet<string> _oeTexBusy = new(); readonly System.Threading.SemaphoreSlim _oeTexGate = new(4);
    StandardMaterial3D _oeHi; float _oeYaw = 0.7f, _oePitch = -0.4f, _oeDist = 10f; Vector3 _oeCenter;

    public void ToggleObjEditor()
    {
        if (_oeWin == null) OeBuild();
        _oeWin.Visible = !_oeWin.Visible;
        if (_oeWin.Visible) { _oeWin.MoveToFront(); OeShown(); }
    }

    public void ObjEditorOpen(string file)
    {
        if (_oeWin == null) OeBuild();
        _oeWin.Visible = true; _oeWin.MoveToFront();
        if (file != null) OeOpen(file);
        else if (_oeFile == null) OeDialog("obj", 0);
        else OeShown();
    }

    void OeShown() { if (_oeFile != null && _oeRoot.GetChildCount() == 0 && !_oeBusy) OeLoad(true); }

    // ------------------------------------------------------------------ window
    void OeBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        float w = Mathf.Min(1200, vs.X - 40), h = Mathf.Min(800, vs.Y - 80);
        _oeWin = new PanelContainer { Name = "ObjEditor", Position = new Vector2(Mathf.Max(20, (vs.X - w) * 0.5f), 45), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 6);
        _oeWin.AddChild(vb);

        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        var open = new Button { Text = "Open OBJ…", TooltipText = "Choose the .obj file to work on" };
        open.Pressed += () => OeDialog("obj", 0);
        top.AddChild(open);
        _oeFind = new Button { Text = "Find Textures…", Disabled = true, TooltipText = "Choose a folder: textures that are missing are found by file name, and materials without textures by material name (mat_3.png, mat_3_normal.png, mat_3_emission.png…)" };
        _oeFind.Pressed += () => OeDialog("folder", 0);
        top.AddChild(_oeFind);
        _oeCopyTex = new CheckBox { Text = "Copy textures next to the OBJ", ButtonPressed = true, TooltipText = "On Save, textures from other folders are copied next to the OBJ, so the model and its files stay together" };
        top.AddChild(_oeCopyTex);
        top.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _oeSave = new Button { Text = "Save", Disabled = true, TooltipText = "Write the material file next to the OBJ. The old one is kept once as .mtl.bak" };
        _oeSave.Pressed += () => OeSave(null);
        top.AddChild(_oeSave);
        _oeSaveImp = new Button { Text = "Save and Import…", Disabled = true, TooltipText = "Save, then import this OBJ into the map" };
        _oeSaveImp.Pressed += () => OeSave(() => { if (world == null) { Notify("Saved. Open or create a map to import it.", LogNotice, null, true); return; } _cmImpFile = _oeFile; CmOptions(); });
        top.AddChild(_oeSaveImp);
        vb.AddChild(top);
        _oeFacts = new Label { Text = "Open an OBJ to see what it is missing.", ClipText = true, CustomMinimumSize = new Vector2(200, 0) };
        _oeFacts.AddThemeColorOverride("font_color", new Color(0.82f, 0.86f, 0.93f));
        vb.AddChild(_oeFacts);

        var split = new HSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(split);
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(400, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; left.AddThemeConstantOverride("separation", 5);
        split.AddChild(left);
        var fr = new HBoxContainer(); fr.AddThemeConstantOverride("separation", 6);
        _oeFilter = new LineEdit { PlaceholderText = "Filter materials…", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _oeFilter.TextChanged += _ => OeFill();
        fr.AddChild(_oeFilter);
        left.AddChild(fr);
        fr = new HBoxContainer(); fr.AddThemeConstantOverride("separation", 6);
        _oeOnlyBad = new CheckBox { Text = "Only with problems", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _oeOnlyBad.Toggled += _ => OeFill();
        fr.AddChild(_oeOnlyBad);
        _oeAll = new Button { Text = "Select All", TooltipText = "Select every material in the list, to give them all the same setting" };
        _oeAll.Pressed += OeSelectAll;
        fr.AddChild(_oeAll);
        left.AddChild(fr);
        _oeTree = new Tree { HideRoot = true, Columns = 3, SelectMode = Tree.SelectModeEnum.Multi, SizeFlagsVertical = Control.SizeFlags.ExpandFill, ColumnTitlesVisible = true };
        _oeTree.SetColumnTitle(0, "Material"); _oeTree.SetColumnTitle(1, "Triangles"); _oeTree.SetColumnTitle(2, "State");
        _oeTree.SetColumnExpand(1, false); _oeTree.SetColumnCustomMinimumWidth(1, 90);
        _oeTree.SetColumnExpand(2, false); _oeTree.SetColumnCustomMinimumWidth(2, 170);
        _oeTree.MultiSelected += (_, _, _) => _oeSelDirty = true;
        left.AddChild(_oeTree);

        var right = new VBoxContainer { CustomMinimumSize = new Vector2(500, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; right.AddThemeConstantOverride("separation", 6);
        split.AddChild(right);
        var viewBox = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 240) };
        right.AddChild(viewBox);
        _oeVp = new SubViewport { Name = "ObjEditorView", Size = new Vector2I(640, 360), OwnWorld3D = true, Msaa3D = Viewport.Msaa.Msaa2X, RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled };
        _oeWin.AddChild(_oeVp);
        _oeVp.AddChild(new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.12f, 0.14f, 0.17f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.72f, 0.74f, 0.78f), AmbientLightEnergy = 0.75f } });
        _oeVp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55f, 30f, 0f), LightEnergy = 1f });
        _oeVp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-20f, -140f, 0f), LightEnergy = 0.4f });
        _oeRoot = new Node3D { Name = "Model" };
        _oeVp.AddChild(_oeRoot);
        _oeCam = new Camera3D { Current = true, Fov = 50f };
        _oeVp.AddChild(_oeCam);
        _oeView = new TextureRect { Texture = _oeVp.GetTexture(), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.Scale, TooltipText = "Left drag: turn. Right drag: move. Wheel: zoom. The selected materials are shown in orange." };
        _oeView.GuiInput += OeViewInput;
        _oeView.Resized += () => { var s = _oeView.Size; if (s.X > 8 && s.Y > 8) { _oeVp.Size = new Vector2I((int)s.X, (int)s.Y); OeRedraw(); } };
        viewBox.AddChild(_oeView);

        _oeHeading = new Label { Text = "Select a material", ClipText = true, CustomMinimumSize = new Vector2(200, 0) };
        right.AddChild(_oeHeading);
        var vals = new HBoxContainer(); vals.AddThemeConstantOverride("separation", 8);
        void Val(string text, Control c, string tip) { vals.AddChild(new Label { Text = text, TooltipText = tip }); c.TooltipText = tip; vals.AddChild(c); }
        _oeKd = new ColorPickerButton { CustomMinimumSize = new Vector2(52, 26), EditAlpha = false };
        _oeKd.ColorChanged += c => OeEdit(m => m.Kd = c);
        Val("Colour", _oeKd, "Kd: the surface colour. It multiplies the Colour texture, so use white to show a texture as it is");
        _oeAlpha = new SpinBox { MinValue = 0, MaxValue = 1, Step = 0.01, CustomMinimumSize = new Vector2(82, 0) };
        _oeAlpha.ValueChanged += v => OeEdit(m => m.D = (float)v);
        Val("Opacity", _oeAlpha, "d: 1 is solid, 0 is invisible");
        _oeRough = new SpinBox { MinValue = 0.05, MaxValue = 1, Step = 0.01, CustomMinimumSize = new Vector2(82, 0) };
        _oeRough.ValueChanged += v => OeEdit(m => m.Ns = OeRoughToNs((float)v));
        Val("Roughness", _oeRough, "Ns: 1 is matt, low values are shiny");
        _oeKe = new ColorPickerButton { CustomMinimumSize = new Vector2(52, 26), EditAlpha = false };
        _oeKe.ColorChanged += c => OeEdit(m => m.Ke = c);
        Val("Glow", _oeKe, "Ke: light the surface gives off. Black is none");
        _oeHighlight = new CheckBox { Text = "Highlight", ButtonPressed = true, TooltipText = "Show the selected materials in orange in the view above" };
        _oeHighlight.Toggled += _ => OeHighlight();
        vals.AddChild(_oeHighlight);
        right.AddChild(vals);

        var texRow = new HBoxContainer(); texRow.AddThemeConstantOverride("separation", 8);
        var thumbBox = new PanelContainer { CustomMinimumSize = new Vector2(112, 112) };
        _oeThumb = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(104, 104) };
        thumbBox.AddChild(_oeThumb);
        texRow.AddChild(thumbBox);
        var grid = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddThemeConstantOverride("h_separation", 6); grid.AddThemeConstantOverride("v_separation", 4);
        for (int i = 0; i < OeSlots.Length; i++)
        {
            int slot = i;
            grid.AddChild(new Label { Text = OeSlots[i].Label, TooltipText = OeSlots[i].Tip });
            _oePath[i] = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, PlaceholderText = "none", TooltipText = OeSlots[i].Tip };
            _oePath[i].TextSubmitted += t => OeSetTex(slot, t.Trim());
            grid.AddChild(_oePath[i]);
            var b = new Button { Text = "Browse…", TooltipText = "Choose the picture for the selected materials" };
            b.Pressed += () => OeDialog("tex", slot);
            grid.AddChild(b);
            var c = new Button { Text = "Clear", TooltipText = "Remove this texture from the selected materials" };
            c.Pressed += () => OeSetTex(slot, "");
            grid.AddChild(c);
        }
        texRow.AddChild(grid);
        right.AddChild(texRow);

        _oeTick = new Godot.Timer { WaitTime = 0.06, Autostart = true };
        _oeTick.Timeout += () => { if (_oeSelDirty) { _oeSelDirty = false; OeSelChanged(); } };
        _oeWin.AddChild(_oeTick);
        _oeWin.VisibilityChanged += () => { if (!_oeWin.Visible) OeDropView(); };
        StartScreenTop().AddChild(_oeWin);
        MakeFloating(_oeWin, "OBJ Editor", (int)w, (int)h);
        _oeWin.Size = new Vector2(w, h);
        OeSelChanged();
    }

    void OeDialog(string mode, int slot)
    {
        _oeDlgMode = mode; _oeDlgSlot = slot;
        if (_oeDlg == null)
        {
            _oeDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem };
            _oeDlg.FileSelected += OeFilePicked;
            _oeDlg.DirSelected += OeFilePicked;
            AddChild(_oeDlg);
        }
        _oeDlg.FileMode = mode == "folder" ? FileDialog.FileModeEnum.OpenDir : FileDialog.FileModeEnum.OpenFile;
        _oeDlg.Title = mode switch { "obj" => "Open OBJ", "folder" => "Folder to search for textures", _ => $"{OeSlots[slot].Label} texture" };
        _oeDlg.Filters = mode switch { "obj" => new[] { "*.obj ; Wavefront OBJ" }, "folder" => Array.Empty<string>(), _ => new[] { "*.png, *.jpg, *.jpeg, *.tga, *.bmp, *.webp, *.dds, *.exr, *.hdr ; Pictures" } };
        if (_oeFile != null && mode != "obj") _oeDlg.CurrentDir = System.IO.Path.GetDirectoryName(_oeFile);
        _oeDlg.PopupCenteredRatio(0.7f);
    }

    void OeFilePicked(string path)
    {
        _oeDlg.Hide();
        if (_oeDlgMode == "obj") OeOpen(path);
        else if (_oeDlgMode == "folder") OeFindIn(path);
        else OeSetTex(_oeDlgSlot, path);
    }

    // ------------------------------------------------------------------ open
    void OeOpen(string file)
    {
        if (!File.Exists(file)) { Notify("That OBJ file does not exist.", LogWarn); return; }
        if (_cmjJob != null || _oeBusy) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        _oeFile = file;
        _oeDirty = false;
        OeLoad(false);
    }

    async void OeLoad(bool keepMats)
    {
        if (_cmjJob != null) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        string file = _oeFile; string nameOnly = System.IO.Path.GetFileName(file);
        bool big = new FileInfo(file).Length > 64L << 20;
        OeDropView();
        var job = CmJobBegin("Opening " + nameOnly);
        _oeBusy = true;
        try
        {
            var res = await Task.Run(() =>
            {
                var g = CmObjParse(file, job, 0f, 0.8f);
                var surfs = CmObjSurfaces(g, job, 0.8f, 0.93f);
                job.Report(0.93f, "Preparing the view");
                CmFlip(surfs, job);
                bool noUv = g.T.Count == 0, noN = g.N.Count == 0;
                long verts = g.V.Count;
                string dir = System.IO.Path.GetDirectoryName(file), lib = g.Mtllibs.FirstOrDefault();
                string found = null;
                foreach (var l in g.Mtllibs) { found = CmObjMtlPath(dir, l); if (found != null) break; }
                var mats = found != null ? CmMtlRead(found, () => new OeMat()) : new List<OeMat>();
                return (surfs, noUv, noN, verts, lib, found, mats, dir);
            });
            if (!keepMats)
            {
                _oeMats = res.mats;
                foreach (var m in _oeMats) m.InFile = true;
                _oeHasLib = res.lib != null;
                _oeMtl = res.found ?? (res.lib != null ? System.IO.Path.Combine(res.dir, res.lib.Replace('\\', '/')) : System.IO.Path.ChangeExtension(file, ".mtl"));
            }
            _oeNoUv = res.noUv; _oeNoNormals = res.noN; _oeVerts = res.verts;
            foreach (var m in _oeMats) { m.Tris = 0; m.Used = false; m.Parts.Clear(); }
            var byName = new Dictionary<string, OeMat>();
            foreach (var m in _oeMats) byName[m.Name] = m;
            foreach (var s in res.surfs)
            {
                if (!byName.TryGetValue(s.Name, out var m)) { m = new OeMat { Name = s.Name }; byName[s.Name] = m; _oeMats.Add(m); }
                m.Tris += s.Idx.Length / 3; m.Used = true;
            }
            _oeTrisAll = _oeMats.Sum(m => (long)m.Tris);
            _oeMats = _oeMats.OrderByDescending(m => m.Used).ThenBy(m => m.Name, new OeNatural()).ToList();
            foreach (var m in _oeMats) { m.Pv = new StandardMaterial3D(); OeApply(m); }

            job.Report(0.95f, "Sending the model to the graphics card");
            var b = new CmBuilder(res.surfs, "View", s => byName[s.Name].Pv, (s, mi, idx) => byName[s.Name].Parts.Add((mi, idx)));
            try
            {
                ulong t = Time.GetTicksMsec();
                while (b.Step())
                {
                    job.Report(0.95f + 0.05f * b.Done);
                    if (Time.GetTicksMsec() - t < 12) continue;
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    t = Time.GetTicksMsec();
                }
            }
            catch { foreach (var m in _oeMats) m.Parts.Clear(); b.Root.Free(); throw; }   // cancelled: the part already uploaded goes
            _oeRoot.AddChild(b.Root);
            var min = Vector3.Inf; var max = -Vector3.Inf;
            foreach (var mi in b.Root.GetChildren().OfType<MeshInstance3D>()) { var a = mi.Mesh.GetAabb(); min = min.Min(a.Position); max = max.Max(a.End); }
            _oeCenter = (min + max) * 0.5f; _oeDist = Mathf.Max((max - min).Length() * 1.05f, 0.1f);
            OeFinishOpen();
        }
        catch (Exception ex)
        {
            if (!keepMats) { _oeFile = null; _oeMats = new(); _oeSel = new(); OeFinishOpen(); }   // nothing half open: Save has no file to write to
            if (job.Cts.IsCancellationRequested) Notify($"Cancelled opening {nameOnly}.", LogInfo);
            else { GD.Print($"[objedit] {file}: {ex}"); Notify($"Could not open {nameOnly}: {(ex is OutOfMemoryException ? "not enough memory" : (ex as AggregateException)?.InnerException?.Message ?? ex.Message)}", LogWarn); }
        }
        _oeBusy = false;
        CmJobEnd(job, big);
    }

    void OeFinishOpen()
    {
        bool on = _oeFile != null;
        _oeFind.Disabled = _oeSave.Disabled = _oeSaveImp.Disabled = !on;
        OeFill(); OeFactsUpdate(); OeSelChanged(); OeCamera();
    }

    void OeDropView()
    {
        foreach (var c in _oeRoot?.GetChildren() ?? new Godot.Collections.Array<Node>()) c.Free();
        foreach (var m in _oeMats) m.Parts.Clear();
        _oeVp?.SetDeferred("render_target_update_mode", (int)SubViewport.UpdateMode.Disabled);
    }

    sealed class OeNatural : IComparer<string>
    {
        static readonly System.Text.RegularExpressions.Regex Rx = new(@"\d+", System.Text.RegularExpressions.RegexOptions.Compiled);
        static string Key(string s) => Rx.Replace(s ?? "", m => m.Value.PadLeft(12, '0'));
        public int Compare(string a, string b) => string.Compare(Key(a), Key(b), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ what each material is missing
    string OeMtlDir => System.IO.Path.GetDirectoryName(_oeMtl ?? _oeFile ?? "");
    string OeResolve(string p) => CmMtlResolve(OeMtlDir, p);

    (string text, Color colour, bool bad) OeState(OeMat m)
    {
        int gone = m.Tex.Values.Count(t => OeResolve(t.Path) == null);
        if (gone > 0) return ($"{gone} texture file{(gone == 1 ? "" : "s")} missing", new Color(1f, 0.45f, 0.4f), true);
        if (!m.InFile && !m.Tex.Any() && m.Kd == null) return ("not defined", new Color(1f, 0.6f, 0.35f), true);
        if (!m.Tex.ContainsKey(CmSlotColour)) return (m.Kd != null ? "colour only" : "no texture", new Color(1f, 0.85f, 0.45f), m.Kd == null);
        return ("OK", new Color(0.55f, 0.9f, 0.6f), false);
    }

    void OeFactsUpdate()
    {
        if (_oeFile == null) { _oeFacts.Text = "Open an OBJ to see what it is missing."; return; }
        int bad = _oeMats.Count(m => OeState(m).bad);
        string mtl = File.Exists(_oeMtl) ? System.IO.Path.GetFileName(_oeMtl) : $"{System.IO.Path.GetFileName(_oeMtl)} (missing, Save creates it)";
        _oeFacts.Text = $"{(_oeDirty ? "* " : "")}{System.IO.Path.GetFileName(_oeFile)}: {_oeVerts:N0} vertices, {_oeTrisAll:N0} triangles, {_oeMats.Count} materials, {bad} with problems. Material file: {mtl}."
            + (_oeNoUv ? " No UVs: textures are projected from the sides at import." : "") + (_oeNoNormals ? " No normals: they are made at import." : "");
        _oeFacts.TooltipText = _oeFile;
    }

    void OeFill()
    {
        if (_oeTree == null) return;
        var keep = _oeSel.ToHashSet();
        _oeTree.Clear();
        var root = _oeTree.CreateItem();
        string f = (_oeFilter.Text ?? "").Trim().ToLowerInvariant();
        for (int i = 0; i < _oeMats.Count; i++)
        {
            var m = _oeMats[i];
            if (f.Length > 0 && !m.Name.ToLowerInvariant().Contains(f)) continue;
            var st = OeState(m);
            if (_oeOnlyBad.ButtonPressed && !st.bad) continue;
            var it = root.CreateChild();
            it.SetText(0, m.Name); it.SetMetadata(0, i);
            OeRow(it, m, st);
            if (keep.Contains(m)) it.Select(0);
        }
    }

    void OeRow(TreeItem it, OeMat m, (string text, Color colour, bool bad) st)
    {
        it.SetText(1, m.Used ? m.Tris.ToString("N0") : "unused");
        it.SetTextAlignment(1, HorizontalAlignment.Right);
        it.SetText(2, st.text);
        it.SetCustomColor(2, st.colour);
    }

    void OeRefreshRows()
    {
        for (var it = _oeTree.GetRoot()?.GetFirstChild(); it != null; it = it.GetNext())
        {
            var m = _oeMats[(int)it.GetMetadata(0)];
            if (_oeSel.Contains(m)) OeRow(it, m, OeState(m));
        }
        OeFactsUpdate();
    }

    void OeSelectAll()
    {
        for (var it = _oeTree.GetRoot()?.GetFirstChild(); it != null; it = it.GetNext()) it.Select(0);
        _oeSelDirty = true;
    }

    void OeSelChanged()
    {
        _oeSel = new List<OeMat>();
        for (var it = _oeTree.GetRoot()?.GetFirstChild(); it != null; it = it.GetNext()) if (it.IsSelected(0) || it.IsSelected(1) || it.IsSelected(2)) _oeSel.Add(_oeMats[(int)it.GetMetadata(0)]);
        _oeFilling = true;
        var one = _oeSel.FirstOrDefault();
        _oeHeading.Text = _oeSel.Count == 0 ? "Select one or more materials" : _oeSel.Count == 1 ? $"{one.Name}: {one.Tris:N0} triangles" : $"{_oeSel.Count} materials selected: changes apply to all of them";
        foreach (var c in new Control[] { _oeKd, _oeKe, _oeAlpha, _oeRough }) { if (c is BaseButton b) b.Disabled = one == null; else if (c is SpinBox s) s.Editable = one != null; }
        _oeKd.Color = one != null ? OeKdOf(one) : new Color(0.8f, 0.8f, 0.8f);
        _oeKe.Color = one?.Ke ?? Colors.Black;
        _oeAlpha.Value = one?.D ?? 1f;
        _oeRough.Value = one?.Ns is { } ns ? OeNsToRough(ns) : 1f;
        for (int i = 0; i < OeSlots.Length; i++)
        {
            _oePath[i].Editable = one != null;
            string v = one != null && one.Tex.TryGetValue(OeSlots[i].Key, out var t) ? t.Path : "";
            bool same = _oeSel.All(m => (m.Tex.TryGetValue(OeSlots[i].Key, out var x) ? x.Path : "") == v);
            _oePath[i].Text = same ? v : "";
            _oePath[i].PlaceholderText = same ? "none" : "(different in each)";
            bool missing = same && v.Length > 0 && OeResolve(v) == null;
            if (missing) _oePath[i].AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.4f)); else _oePath[i].RemoveThemeColorOverride("font_color");
            _oePath[i].TooltipText = missing ? $"This file cannot be found: {v}" : OeSlots[i].Tip;
        }
        _oeFilling = false;
        OeThumb();
        OeHighlight();
    }

    void OeThumb()
    {
        var one = _oeSel.FirstOrDefault();
        string full = one != null && one.Tex.TryGetValue(CmSlotColour, out var t) ? OeResolve(t.Path) : null;
        _oeThumb.Texture = full != null && _oeTex.TryGetValue(full, out var tex) ? tex : null;
    }

    // ------------------------------------------------------------------ editing
    static Color OeKdOf(OeMat m) => m.Kd ?? (m.Tex.ContainsKey(CmSlotColour) ? Colors.White : new Color(0.8f, 0.8f, 0.8f));
    static float OeRoughToNs(float r) => (1f - r) * (1f - r) * 1000f;
    static float OeNsToRough(float ns) => Mathf.Clamp(1f - Mathf.Sqrt(ns / 1000f), 0.05f, 1f);

    void OeEdit(Action<OeMat> change)
    {
        if (_oeFilling || _oeSel.Count == 0) return;
        foreach (var m in _oeSel) { change(m); OeApply(m); }
        _oeDirty = true;
        OeRefreshRows();
        OeRedraw();
    }

    void OeSetTex(int slot, string path)
    {
        if (_oeFilling || _oeSel.Count == 0) return;
        string key = OeSlots[slot].Key;
        OeEdit(m =>
        {
            if (path.Length == 0) { m.Tex.Remove(key); return; }
            if (m.Tex.TryGetValue(key, out var t)) t.Path = path; else m.Tex[key] = new CmMtlTex { Path = path };
        });
        _oeSelDirty = true;
    }

    // Other textures in a folder: by the missing file's name, then by material name + a usual ending.
    static readonly (string slot, string[] ends)[] OeEnds =
    {
        (CmSlotColour, new[] { "", "d", "diff", "diffuse", "albedo", "basecolor", "base", "color", "colour", "col" }),
        (CmSlotNormal, new[] { "n", "nrm", "nor", "norm", "normal", "normalmap", "bump" }),
        (CmSlotEmission, new[] { "e", "em", "emis", "emission", "emissive", "glow" }),
        (CmSlotOpacity, new[] { "a", "alpha", "opacity", "mask" }),
    };
    static string OeSquash(string s) => new string((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    void OeFindIn(string dir)
    {
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".webp", ".dds", ".exr", ".hdr" };
        var byFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var byStem = new Dictionary<string, string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (!exts.Contains(System.IO.Path.GetExtension(f))) continue;
                byFile.TryAdd(System.IO.Path.GetFileName(f), f);
                byStem.TryAdd(OeSquash(System.IO.Path.GetFileNameWithoutExtension(f)), f);
            }
        }
        catch (Exception ex) { Notify("Could not read that folder: " + ex.Message, LogWarn); return; }
        int found = 0;
        foreach (var m in _oeMats)
        {
            bool changed = false;
            foreach (var (slot, ends) in OeEnds)
            {
                if (m.Tex.TryGetValue(slot, out var t))
                {
                    if (OeResolve(t.Path) == null && byFile.TryGetValue(System.IO.Path.GetFileName(t.Path.Replace('\\', '/')), out var hit)) { t.Path = hit; changed = true; found++; }
                    continue;
                }
                string nm = OeSquash(m.Name);
                foreach (var e in ends)
                    if (byStem.TryGetValue(nm + e, out var hit)) { m.Tex[slot] = new CmMtlTex { Path = hit }; changed = true; found++; break; }
            }
            if (changed) OeApply(m);
        }
        if (found > 0) _oeDirty = true;
        Notify(found == 0 ? "No matching textures in that folder." : $"Found {found} texture(s). Check them, then Save.", found == 0 ? LogWarn : LogNotice, null, true);
        OeFill(); OeFactsUpdate(); _oeSelDirty = true;
    }

    // ------------------------------------------------------------------ view
    void OeApply(OeMat m)
    {
        if (m.Pv == null) return;
        var p = m.Pv;
        p.AlbedoColor = new Color(OeKdOf(m), m.D ?? 1f);
        p.Roughness = m.Ns is { } ns ? OeNsToRough(ns) : 1f;
        p.Transparency = (m.D ?? 1f) < 0.999f ? BaseMaterial3D.TransparencyEnum.Alpha : m.Tex.ContainsKey(CmSlotOpacity) ? BaseMaterial3D.TransparencyEnum.AlphaScissor : BaseMaterial3D.TransparencyEnum.Disabled;
        var ke = m.Ke ?? Colors.Black;
        p.EmissionEnabled = ke.R + ke.G + ke.B > 0.01f || m.Tex.ContainsKey(CmSlotEmission);
        p.Emission = m.Tex.ContainsKey(CmSlotEmission) && ke.R + ke.G + ke.B <= 0.01f ? Colors.White : ke;
        ImageTexture Get(string slot) { if (!m.Tex.TryGetValue(slot, out var t)) return null; var f = OeResolve(t.Path); if (f == null) return null; if (_oeTex.TryGetValue(f, out var x)) return x; OeLoadTex(f); return null; }
        p.AlbedoTexture = Get(CmSlotColour);
        var n = Get(CmSlotNormal);
        p.NormalEnabled = n != null; p.NormalTexture = n;
        p.EmissionTexture = Get(CmSlotEmission);
    }

    async void OeLoadTex(string file)
    {
        if (!_oeTexBusy.Add(file)) return;
        Image img = null;
        await _oeTexGate.WaitAsync();
        try
        {
            img = await Task.Run(() =>
            {
                var i = CmLoadImage(file);
                if (i == null) return null;
                int w = i.GetWidth(), h = i.GetHeight(), mx = Math.Max(w, h);
                if (mx > 1024) i.Resize(Math.Max(1, w * 1024 / mx), Math.Max(1, h * 1024 / mx));
                i.GenerateMipmaps();
                return i;
            });
        }
        catch (Exception ex) { GD.Print($"[objedit] {file}: {ex.Message}"); }
        finally { _oeTexGate.Release(); }
        _oeTexBusy.Remove(file);
        if (img == null || !GodotObject.IsInstanceValid(_oeWin)) return;
        _oeTex[file] = ImageTexture.CreateFromImage(img);
        foreach (var m in _oeMats) if (m.Tex.Values.Any(t => OeResolve(t.Path) == file)) OeApply(m);
        OeThumb();
        OeRedraw();
    }

    void OeHighlight()
    {
        _oeHi ??= new StandardMaterial3D { AlbedoColor = new Color(1f, 0.55f, 0.1f), EmissionEnabled = true, Emission = new Color(1f, 0.45f, 0.05f), EmissionEnergyMultiplier = 0.55f };
        bool on = _oeHighlight?.ButtonPressed == true;
        var sel = _oeSel.ToHashSet();
        foreach (var m in _oeMats)
            foreach (var (mi, surf) in m.Parts)
                mi.SetSurfaceOverrideMaterial(surf, on && sel.Contains(m) ? _oeHi : null);
        OeRedraw();
    }

    void OeCamera()
    {
        if (_oeCam == null) return;
        var dir = new Basis(Vector3.Up, _oeYaw) * (new Basis(Vector3.Right, _oePitch) * Vector3.Back);
        _oeCam.Near = Mathf.Max(_oeDist * 0.002f, 0.005f); _oeCam.Far = _oeDist * 30f;
        _oeCam.LookAtFromPosition(_oeCenter + dir * _oeDist, _oeCenter, Vector3.Up);
        OeRedraw();
    }

    void OeRedraw() { if (_oeVp != null && _oeRoot.GetChildCount() > 0) _oeVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once; }

    void OeViewInput(InputEvent e)
    {
        if (e is InputEventMouseButton b && b.Pressed)
        {
            if (b.ButtonIndex == MouseButton.WheelUp) { _oeDist *= 0.88f; OeCamera(); _oeView.AcceptEvent(); }
            else if (b.ButtonIndex == MouseButton.WheelDown) { _oeDist *= 1.14f; OeCamera(); _oeView.AcceptEvent(); }
        }
        else if (e is InputEventMouseMotion m)
        {
            if ((m.ButtonMask & MouseButtonMask.Left) != 0)
            {
                _oeYaw -= m.Relative.X * 0.01f; _oePitch = Mathf.Clamp(_oePitch - m.Relative.Y * 0.01f, -1.5f, 1.5f);
                OeCamera(); _oeView.AcceptEvent();
            }
            else if ((m.ButtonMask & (MouseButtonMask.Right | MouseButtonMask.Middle)) != 0)
            {
                float k = _oeDist * 0.0016f;
                _oeCenter += (-_oeCam.GlobalBasis.X * m.Relative.X + _oeCam.GlobalBasis.Y * m.Relative.Y) * k;
                OeCamera(); _oeView.AcceptEvent();
            }
        }
    }

    // ------------------------------------------------------------------ save
    static string OeN(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    string OeMtlText(string mtlDir, string objDir, bool copy)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# Written by the Rust Build OBJ Editor\n");
        static string Slot(string key) => key switch { CmSlotColour => "map_Kd", CmSlotNormal => "map_Bump", CmSlotEmission => "map_Ke", CmSlotOpacity => "map_d", _ => key };
        foreach (var m in _oeMats)
        {
            sb.Append("\nnewmtl ").Append(m.Name).Append('\n');
            var kd = OeKdOf(m);
            sb.Append($"Kd {OeN(kd.R)} {OeN(kd.G)} {OeN(kd.B)}\n");
            if (m.Ns is { } ns) sb.Append($"Ns {OeN(ns)}\n");
            if (m.D is { } d) sb.Append($"d {OeN(d)}\n");
            if (m.Ke is { } ke) sb.Append($"Ke {OeN(ke.R)} {OeN(ke.G)} {OeN(ke.B)}\n");
            foreach (var kv in m.Tex)
            {
                string outPath = OeTexOut(kv.Value.Path, mtlDir, objDir, copy);
                kv.Value.Path = outPath;
                sb.Append(Slot(kv.Key)).Append(' ');
                if (kv.Value.Opts.Length > 0) sb.Append(kv.Value.Opts).Append(' ');
                sb.Append(outPath).Append('\n');
            }
            foreach (var l in m.Other) sb.Append(l).Append('\n');
        }
        return sb.ToString();
    }

    // Copies a texture beside the OBJ when asked; the path is written relative to the material file where it can be.
    string OeTexOut(string path, string mtlDir, string objDir, bool copy)
    {
        var full = CmMtlResolve(mtlDir, path);
        if (full == null) return path;
        full = System.IO.Path.GetFullPath(full);
        string root = System.IO.Path.GetFullPath(objDir).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        if (copy && !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            string name = System.IO.Path.GetFileName(full), dest = System.IO.Path.Combine(objDir, name);
            for (int i = 1; File.Exists(dest) && new FileInfo(dest).Length != new FileInfo(full).Length; i++)
                dest = System.IO.Path.Combine(objDir, $"{System.IO.Path.GetFileNameWithoutExtension(name)}_{i}{System.IO.Path.GetExtension(name)}");
            if (!File.Exists(dest)) File.Copy(full, dest);
            full = dest;
        }
        var rel = System.IO.Path.GetRelativePath(mtlDir, full);
        return (rel.StartsWith("..") || System.IO.Path.IsPathRooted(rel) ? full : rel).Replace('\\', '/');
    }

    async void OeSave(Action after)
    {
        if (_oeFile == null) return;
        if (_cmjJob != null) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        try
        {
            string mtl = _oeMtl, mtlDir = System.IO.Path.GetDirectoryName(mtl), objDir = System.IO.Path.GetDirectoryName(_oeFile);
            Directory.CreateDirectory(mtlDir);
            var text = OeMtlText(mtlDir, objDir, _oeCopyTex.ButtonPressed);
            if (File.Exists(mtl) && !File.Exists(mtl + ".bak")) File.Copy(mtl, mtl + ".bak");
            File.WriteAllText(mtl, text, new System.Text.UTF8Encoding(false));
            if (!_oeHasLib)
            {
                string obj = _oeFile, line = "mtllib " + System.IO.Path.GetRelativePath(objDir, mtl).Replace('\\', '/') + "\n";
                var job = CmJobBegin("Linking the material file to " + System.IO.Path.GetFileName(obj));
                try { await Task.Run(() => OeInsertHead(obj, line, job)); }
                finally { CmJobEnd(job, false); }
                _oeHasLib = true;
            }
            foreach (var m in _oeMats) m.InFile = true;
            _oeDirty = false;
            OeFill(); OeFactsUpdate(); _oeSelDirty = true;
            Notify($"Saved {System.IO.Path.GetFileName(mtl)}.", LogNotice, null, true);
            after?.Invoke();
        }
        catch (OperationCanceledException) { Notify("Save cancelled: the OBJ was not changed, the material file was written.", LogWarn); }
        catch (Exception ex) { GD.Print($"[objedit] save: {ex}"); Notify("Could not save: " + ex.Message, LogWarn); }
    }

    static void OeInsertHead(string obj, string head, CmJob job)
    {
        string tmp = obj + ".rbtmp";
        try
        {
            using (var i = new FileStream(obj, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var o = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                var h = System.Text.Encoding.UTF8.GetBytes(head);
                o.Write(h, 0, h.Length);
                var buf = new byte[16 << 20]; long done = 0, total = Math.Max(1, i.Length); int n;
                while ((n = i.Read(buf, 0, buf.Length)) > 0) { o.Write(buf, 0, n); done += n; job.Report((float)(done / (double)total), $"Writing {done / 1048576:N0} of {total / 1048576:N0} MB"); }
            }
            File.Move(tmp, obj, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    string _cmDebugJob = "";
}
