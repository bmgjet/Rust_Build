using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// skin37: Tools ▸ Skin Creator — the map's custom pictures (sprays, wallpapers, item icons): import, crop / scale / rotate / flip
// on a canvas (drag = move, wheel = zoom), a preview as the game would show it (spray on a wall, wallpaper on a wall / floor /
// ceiling, icon in an inventory slot), the Steam Workshop ID (typed in or published from here, WorkshopPublish.cs) and buttons to
// use it: spray it on the map (Spray Decals tool) or put the wallpaper on the selected building blocks.
public partial class Main
{
    PanelContainer _skWin;
    ItemList _skList; LineEdit _skName, _skWsEdit, _skDesc; OptionButton _skType, _skFit, _skVis, _skWpSide;
    HSlider _skZoom; SpinBox _skRot; CheckBox _skFlip; TextureRect _skCanvas; Label _skNote, _skInfo, _skPubNote;
    Button _skApply, _skPublish, _skUse, _skWpUse; VBoxContainer _skRight;
    SubViewport _skPrevVp; Node3D _skPrevRoot; SubViewportContainer _skPrevBox; PanelContainer _skIconSlot; TextureRect _skIconTex;
    int _skSel; bool _skSync, _skDirty, _skBusy;
    FileDialog _skOpenDlg, _skSaveDlg;
    // edit session per image: the source picture (not saved: re-editing a stored image starts from the stored result)
    sealed class SkEditS { public SkSrc Src; public bool Fill = true; public float Zoom = 1f, Rot, OffX, OffY; public bool Flip; }
    readonly Dictionary<int, SkEditS> _skEdits = new();

    void SkinCreatorStart()
    {
        HideStartMenu();
        if (_world != null) { SkShowCreator(); return; }
        _ = SkinCreatorBlank();
    }

    async System.Threading.Tasks.Task SkinCreatorBlank()
    {
        if (await StartScreenBlank(1000, 20f, "Opening the Skin Creator…")) SkShowCreator();
    }

    void SkShowCreator()
    {
        if (_skWin == null || !IsInstanceValid(_skWin)) SkBuildWindow();
        _skWin.Visible = true;
        _skWin.MoveToFront();
        SkUiRefresh();
    }

    public void ToggleSkinEditor()
    {
        if (_skWin == null || !IsInstanceValid(_skWin)) SkBuildWindow();
        _skWin.Visible = !_skWin.Visible;
        if (_skWin.Visible) { _skWin.MoveToFront(); SkUiRefresh(); }
    }

    void SkBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _skWin = new PanelContainer { Name = "SkinEditor", Position = new Vector2(90, 80), Visible = false };
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 10);
        Button B(Container parent, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None }; b.Pressed += a; parent.AddChild(b); return b; }

        // left: the map's pictures
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(200, 0) }; left.AddThemeConstantOverride("separation", 4);
        left.AddChild(new Label { Text = "Pictures in this map" });
        _skList = new ItemList { CustomMinimumSize = new Vector2(200, 330), FocusMode = Control.FocusModeEnum.None, IconMode = ItemList.IconModeEnum.Left, FixedIconSize = new Vector2I(40, 40), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _skList.ItemSelected += ix => { if (_skSync) return; int i = (int)ix; if (i >= 0 && i < _skLib.Count) { _skSel = _skLib[i].Id; _skDirty = false; SkUiRefresh(); } };
        left.AddChild(_skList);
        var lb = new GridContainer { Columns = 2 }; lb.AddThemeConstantOverride("h_separation", 4); lb.AddThemeConstantOverride("v_separation", 4);
        B(lb, "New from Picture…", "Import a PNG, JPG, WebP, BMP or GIF (first frame)", () => SkOpenPicture());
        B(lb, "Duplicate", "Copy the selected picture", () => { if (SkById(_skSel) is { } s) { var c = s.Clone(); SkEdit("duplicate picture", () => { c.Id = _skNextId++; c.Name = s.Name + " copy"; c.Ws = 0; c.Tex = null; _skLib.Add(c); }); _skSel = c.Id; SkUiRefresh(); } });
        B(lb, "Delete", "Remove the selected picture from the map (sprays that use it fall back to their skin ID)", () => { if (SkById(_skSel) is { } s) { SkEdit("delete picture", () => { _skLib.Remove(s); foreach (var k in _skSprayImg.Where(kv => kv.Value == s.Id).Select(kv => kv.Key).ToList()) _skSprayImg.Remove(k); }); _skSel = _skLib.FirstOrDefault()?.Id ?? 0; SkUiRefresh(); } });
        B(lb, "Save PNG…", "Save the selected picture as a PNG file", () => SkSavePicture(false));
        left.AddChild(lb);
        _skInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(200, 0), Modulate = new Color(0.8f, 0.8f, 0.8f) };
        left.AddChild(_skInfo);
        top.AddChild(left);

        // right: the selected picture
        _skRight = new VBoxContainer { CustomMinimumSize = new Vector2(560, 0) }; _skRight.AddThemeConstantOverride("separation", 5);
        var g = new GridContainer { Columns = 4 }; g.AddThemeConstantOverride("h_separation", 8); g.AddThemeConstantOverride("v_separation", 4);
        g.AddChild(new Label { Text = "Name" });
        _skName = new LineEdit { CustomMinimumSize = new Vector2(190, 0) };
        _skName.TextSubmitted += t => SkRename(t); _skName.FocusExited += () => SkRename(_skName.Text);
        g.AddChild(_skName);
        g.AddChild(new Label { Text = "Use as" });
        _skType = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "What the picture is for: sets its size (spray 512², wallpaper 1024², icon 512²) and the Workshop item type" };
        foreach (var t in SkTypeNames) _skType.AddItem(t);
        _skType.ItemSelected += ix => { if (_skSync || SkById(_skSel) is not { } s) return; int t = (int)ix; SkEdit("picture type", () => s.Type = t); _skDirty = true; SkRecompose(true); SkUiRefresh(); };
        g.AddChild(_skType);
        _skRight.AddChild(g);

        var mid = new HBoxContainer(); mid.AddThemeConstantOverride("separation", 10);
        // canvas
        var cv = new VBoxContainer(); cv.AddThemeConstantOverride("separation", 4);
        var bg = new TextureRect { Texture = SkChecker(), StretchMode = TextureRect.StretchModeEnum.Tile, CustomMinimumSize = new Vector2(256, 256), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize };
        _skCanvas = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.Scale, MouseFilter = Control.MouseFilterEnum.Stop, TooltipText = "Drag to move the picture, mouse wheel to zoom" };
        _skCanvas.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _skCanvas.GuiInput += SkCanvasInput;
        bg.AddChild(_skCanvas);
        cv.AddChild(bg);
        var ec = new GridContainer { Columns = 2 }; ec.AddThemeConstantOverride("h_separation", 6);
        ec.AddChild(new Label { Text = "Fit" });
        _skFit = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Fill: cover the square (crops the edges). Fit: whole picture, transparent borders." };
        _skFit.AddItem("Fill (crop)"); _skFit.AddItem("Fit (borders)");
        _skFit.ItemSelected += ix => { if (SkEditOf() is { } e) { e.Fill = ix == 0; SkTouched(); } };
        ec.AddChild(_skFit);
        ec.AddChild(new Label { Text = "Zoom" });
        _skZoom = new HSlider { MinValue = 0.2, MaxValue = 5, Step = 0.01, Value = 1, CustomMinimumSize = new Vector2(150, 0), FocusMode = Control.FocusModeEnum.None };
        _skZoom.ValueChanged += v => { if (!_skSync && SkEditOf() is { } e) { e.Zoom = (float)v; SkTouched(); } };
        ec.AddChild(_skZoom);
        ec.AddChild(new Label { Text = "Rotate" });
        _skRot = new SpinBox { MinValue = -180, MaxValue = 180, Step = 1, Suffix = "°", AllowGreater = false };
        _skRot.ValueChanged += v => { if (!_skSync && SkEditOf() is { } e) { e.Rot = (float)v; SkTouched(); } };
        ec.AddChild(_skRot);
        ec.AddChild(new Label { Text = "" });
        _skFlip = new CheckBox { Text = "Mirror", FocusMode = Control.FocusModeEnum.None };
        _skFlip.Toggled += on => { if (!_skSync && SkEditOf() is { } e) { e.Flip = on; SkTouched(); } };
        ec.AddChild(_skFlip);
        cv.AddChild(ec);
        var eb = new HBoxContainer(); eb.AddThemeConstantOverride("separation", 4);
        B(eb, "Reset", "Centre the picture, no zoom / rotation", () => { if (SkEditOf() is { } e) { e.Zoom = 1; e.Rot = 0; e.OffX = e.OffY = 0; e.Flip = false; SkTouched(); SkUiRefresh(); } });
        _skApply = B(eb, "Apply Changes", "Store the edited picture in the map (one undo step)", () => SkRecompose(true));
        cv.AddChild(eb);
        mid.AddChild(cv);

        // preview
        var pv = new VBoxContainer(); pv.AddThemeConstantOverride("separation", 4);
        pv.AddChild(new Label { Text = "In the game" });
        _skPrevBox = new SubViewportContainer { Stretch = true, CustomMinimumSize = new Vector2(280, 256) };
        _skPrevVp = new SubViewport { OwnWorld3D = true, Size = new Vector2I(280, 256), RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible, Msaa3D = Viewport.Msaa.Msaa2X };
        _skPrevBox.AddChild(_skPrevVp);
        pv.AddChild(_skPrevBox);
        _skIconSlot = new PanelContainer { CustomMinimumSize = new Vector2(280, 256), Visible = false };
        var slotSb = new StyleBoxFlat { BgColor = new Color(0.12f, 0.12f, 0.12f) };
        _skIconSlot.AddThemeStyleboxOverride("panel", slotSb);
        var cc = new CenterContainer();
        var slot = new PanelContainer { CustomMinimumSize = new Vector2(96, 96) };
        slot.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.45f, 0.45f, 0.42f, 0.55f), BorderColor = new Color(0.6f, 0.6f, 0.55f, 0.6f), BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1 });
        _skIconTex = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(88, 88) };
        slot.AddChild(_skIconTex); cc.AddChild(slot); _skIconSlot.AddChild(cc);
        pv.AddChild(_skIconSlot);
        var ub = new HBoxContainer(); ub.AddThemeConstantOverride("separation", 4);
        _skUse = B(ub, "Spray It on the Map", "Open the Spray Decals tool with this picture", () => { if (SkById(_skSel) is { } s) SprPickImage(s.Id); });
        _skWpSide = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Which side of a wall gets the wallpaper" };
        _skWpSide.AddItem("Inside (soft side)"); _skWpSide.AddItem("Outside (hard side)"); _skWpSide.AddItem("Both sides");
        ub.AddChild(_skWpSide);
        pv.AddChild(ub);
        _skWpUse = B(pv, "Put on Selected Blocks", "Wallpaper the selected building blocks with this picture (needs its Workshop ID: the game loads wallpapers from the Workshop)", () => SkWallpaperSelection());
        mid.AddChild(pv);
        _skRight.AddChild(mid);

        // workshop
        _skRight.AddChild(new HSeparator());
        var wg = new GridContainer { Columns = 2 }; wg.AddThemeConstantOverride("h_separation", 8); wg.AddThemeConstantOverride("v_separation", 4);
        wg.AddChild(new Label { Text = "Workshop ID", TooltipText = "The Steam Workshop item of this picture: the skin ID the game uses. Filled in when you publish, or type / paste it." });
        _skWsEdit = new LineEdit { CustomMinimumSize = new Vector2(220, 0), PlaceholderText = "none yet (publish, or paste the ID / link)" };
        _skWsEdit.TextSubmitted += _ => SkSetWs(); _skWsEdit.FocusExited += SkSetWs;
        wg.AddChild(_skWsEdit);
        wg.AddChild(new Label { Text = "Description" });
        _skDesc = new LineEdit { CustomMinimumSize = new Vector2(220, 0), PlaceholderText = "shown on the Workshop page" };
        wg.AddChild(_skDesc);
        wg.AddChild(new Label { Text = "Visibility" });
        _skVis = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _skVis.AddItem("Private"); _skVis.AddItem("Public"); _skVis.AddItem("Friends only");
        wg.AddChild(_skVis);
        _skRight.AddChild(wg);
        WsWatchEdit(_skWsEdit, false);   // WorkshopSkins.cs: icon + name of the item
        var pb = new HBoxContainer(); pb.AddThemeConstantOverride("separation", 4);
        _skPublish = B(pb, "Publish to Steam Workshop", "Upload the picture as a Workshop item through your running Steam client (it uses Steam's own sign-in; nothing is asked or stored here)", () => SkPublish());
        B(pb, "Save Workshop Folder…", "Write the Workshop item files (manifest, picture, icons) to a folder, to upload them another way", () => SkSavePicture(true));
        _skRight.AddChild(pb);
        _skPubNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(540, 0) };
        _skRight.AddChild(_skPubNote);
        _skNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(540, 0), Modulate = new Color(0.85f, 0.85f, 0.7f) };
        _skRight.AddChild(_skNote);
        top.AddChild(_skRight);

        _skWin.AddChild(top);
        _uiLayer.AddChild(_skWin);
        MakeFloating(_skWin, "Skin Creator", 800, 0);
        SkBuildPreviewScene();
        SkEnsureTick();
    }

    SkEditS SkEditOf()
    {
        if (SkById(_skSel) is not { } s) return null;
        if (_skEdits.TryGetValue(s.Id, out var e)) return e;
        return _skEdits[s.Id] = new SkEditS { Src = SkDecode(s.Png, out _) };
    }
    void SkTouched() { _skDirty = true; SkRecompose(false); }

    // preview (256²) or store (full size, undo step)
    void SkRecompose(bool store)
    {
        if (SkById(_skSel) is not { } s || SkEditOf() is not { } e || e.Src == null) return;
        if (!store)
        {
            var im = SkCompose(e.Src, 256, 256, e.Fill, e.Zoom, e.Rot, e.OffX, e.OffY, e.Flip);
            var t = ImageTexture.CreateFromImage(im);
            _skCanvas.Texture = t; SkPreviewTex(t, s.Type);
            if (_skApply != null) _skApply.Disabled = !_skDirty;
            return;
        }
        int size = SkSizes[s.Type];
        var full = SkCompose(e.Src, size, size, e.Fill, e.Zoom, e.Rot, e.OffX, e.OffY, e.Flip);
        var png = SkPng(full, out int w, out int h);
        SkEdit("edit picture", () => { s.Png = png; s.W = w; s.H = h; s.Tex = null; });
        _skDirty = false;
        SkUiRefresh();
    }

    void SkCanvasInput(InputEvent ev)
    {
        if (SkEditOf() is not { } e) return;
        if (ev is InputEventMouseMotion mm && (mm.ButtonMask & MouseButtonMask.Left) != 0)
        {
            var sz = _skCanvas.Size; if (sz.X < 1) return;
            e.OffX += mm.Relative.X / sz.X; e.OffY += mm.Relative.Y / sz.Y;
            SkTouched(); _skCanvas.AcceptEvent();
        }
        else if (ev is InputEventMouseButton mb && mb.Pressed && (mb.ButtonIndex == MouseButton.WheelUp || mb.ButtonIndex == MouseButton.WheelDown))
        {
            e.Zoom = Mathf.Clamp(e.Zoom * (mb.ButtonIndex == MouseButton.WheelUp ? 1.08f : 1f / 1.08f), 0.2f, 5f);
            _skSync = true; _skZoom.Value = e.Zoom; _skSync = false;
            SkTouched(); _skCanvas.AcceptEvent();
        }
    }

    void SkRename(string t)
    {
        if (_skSync || SkById(_skSel) is not { } s || (t ?? "").Trim() == s.Name || (t ?? "").Trim() == "") return;
        SkEdit("rename picture", () => s.Name = t.Trim());
    }
    void SkSetWs()
    {
        if (_skSync || SkById(_skSel) is not { } s) return;
        ulong v = WsParse(_skWsEdit.Text);
        if (v == s.Ws) return;
        SkEdit("picture workshop ID", () => s.Ws = v);
        SkUiRefresh();
    }

    // ---------------------------------------------------------------- import / export
    void SkOpenPicture()
    {
        if (_skOpenDlg == null)
        {
            _skOpenDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Choose a picture", OkButtonText = "Import" };
            _skOpenDlg.AddFilter("*.png, *.jpg, *.jpeg, *.webp, *.bmp, *.gif", "Pictures");
            _skOpenDlg.SetMeta("fd_key", "skinpicture");
            _skOpenDlg.FileSelected += f => { _skOpenDlg.Hide(); var r = SkImportFile(f, _skType != null && SkById(_skSel) is { } cur ? cur.Type : SkSpray); if (r.StartsWith("fail")) SkMsg(r[5..]); };
            AddChild(_skOpenDlg);
        }
        _skOpenDlg.PopupCenteredRatio(0.7f);
    }

    // file → new picture (type sets the size), undoable
    public string SkImportFile(string file, int type)
    {
        byte[] data;
        try { data = System.IO.File.ReadAllBytes(file); } catch (Exception ex) { return "fail " + ex.Message; }
        return SkImportBytes(data, System.IO.Path.GetFileNameWithoutExtension(file), type);
    }
    string SkImportBytes(byte[] data, string name, int type)
    {
        var src = SkDecode(data, out var err);
        if (src == null) return "fail " + err;
        type = Math.Clamp(type, 0, SkIcon);
        int size = SkSizes[type];
        var im = SkCompose(src, size, size, true, 1f, 0f, 0f, 0f, false);
        var png = SkPng(im, out int w, out int h);
        if (_skLib.Sum(i => i.Png?.Length ?? 0) + png.Length > SkMaxLib) return $"fail the map already holds {_skLib.Sum(i => i.Png?.Length ?? 0) / 1048576} MB of pictures (limit {SkMaxLib / 1048576} MB): delete some first";
        var img = new SkImg { Type = type, Name = string.IsNullOrWhiteSpace(name) ? "Picture" : name, Png = png, W = w, H = h };
        SkEdit("import picture", () => { img.Id = _skNextId++; _skLib.Add(img); });
        _skEdits[img.Id] = new SkEditS { Src = src };
        _skSel = img.Id; _skDirty = false;
        SkUiRefresh();
        return $"ok picture {img.Id} {w}x{h} {png.Length / 1024} KB";
    }

    void SkSavePicture(bool workshopFolder)
    {
        if (SkById(_skSel) is not { } s) return;
        if (workshopFolder && SkWsTypes[s.Type] == null) { SkMsg("Item icons are not Workshop items."); return; }
        _skSaveDlg?.QueueFree();
        _skSaveDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = workshopFolder ? FileDialog.FileModeEnum.OpenDir : FileDialog.FileModeEnum.SaveFile, Title = workshopFolder ? "Folder for the Workshop item files" : "Save picture", OkButtonText = "Save" };
        if (!workshopFolder) { _skSaveDlg.AddFilter("*.png", "PNG"); _skSaveDlg.CurrentFile = SafeName(s.Name) + ".png"; }
        _skSaveDlg.SetMeta("fd_key", "skinpicture");
        _skSaveDlg.FileSelected += f => { try { System.IO.File.WriteAllBytes(f, s.Png); SkMsg("Saved " + f); } catch (Exception ex) { SkMsg("Could not save: " + ex.Message); } };
        _skSaveDlg.DirSelected += d =>
        {
            try { string dir = SkWriteWorkshopFolder(System.IO.Path.Combine(d, SafeName(s.Name)), s.Type, s.Png, s.Name, _skDesc.Text, 0, _skVis.Selected); SkMsg("Workshop files written to " + dir); }
            catch (Exception ex) { SkMsg("Could not write the files: " + ex.Message); }
        };
        AddChild(_skSaveDlg);
        _skSaveDlg.PopupCenteredRatio(0.7f);
        static string SafeName(string n) { foreach (var c in System.IO.Path.GetInvalidFileNameChars()) n = n.Replace(c, '_'); return n.Length == 0 ? "picture" : n; }
    }

    void SkMsg(string t) { if (_skNote != null) _skNote.Text = t; GD.Print("[skins] " + t); }

    // ---------------------------------------------------------------- workshop
    void SkPublish()
    {
        if (_skBusy || SkById(_skSel) is not { } s) return;
        string why = SkSteamWhyNot();
        if (why != "") { _skPubNote.Text = why; return; }
        if (_skDirty) SkRecompose(true);
        _skBusy = true; _skPublish.Disabled = true;
        _skPubNote.Text = "Talking to Steam… (Steam may show you as playing Rust while this runs)";
        int type = s.Type, id = s.Id, perm = _skVis.Selected; byte[] png = s.Png; string title = s.Name, desc = _skDesc.Text; ulong existing = s.Ws;
        string work = UserFile("workshop_upload");
        System.Threading.Tasks.Task.Run(async () =>
        {
            var r = await SkSteamPublish(type, png, title, desc, perm, existing, work);
            Callable.From(() =>
            {
                _skBusy = false; if (GodotObject.IsInstanceValid(_skPublish)) _skPublish.Disabled = false;
                _skPubNote.Text = r.msg;
                if (r.id != 0 && SkById(id) is { } img && img.Ws != r.id) { SkEdit("published picture", () => img.Ws = r.id); SkSprayUseWs(img); }
                SkUiRefresh();
            }).CallDeferred();
        });
    }
    // sprays that show this picture get its workshop ID as their skin (what the game will show)
    void SkSprayUseWs(SkImg img)
    {
        if (img.Ws == 0 || img.Type != SkSpray) return;
        var ops = new List<IUndoable>();
        foreach (var ins in _skSprayImg.Where(kv => kv.Value == img.Id && SkIsSpray(kv.Key)).Select(kv => kv.Key).ToList())
        {
            _ext.TryGetValue(ins, out var cur); var before = cur?.Clone(); var after = cur?.Clone() ?? new ExtRec();
            if (after.Skin == img.Ws) continue;
            after.Skin = img.Ws; ExtSet(ins, after.Clone()); ops.Add(new ExtOp(this, ins, before, after, "spray skin"));
        }
        if (ops.Count > 0) Push(new CompositeOp($"sprays use workshop item x{ops.Count}", ops));
    }

    void SkWallpaperSelection()
    {
        if (SkById(_skSel) is not { } s || !SkIsWallpaper(s.Type)) return;
        if (s.Ws == 0) { SkMsg("Enter the picture's Workshop ID (or publish it) first: the game loads wallpapers from the Steam Workshop."); return; }
        int side = _skWpSide.Selected;
        int n = BsEdit(ActiveSelection().Where(BsBlock), (ins, r) =>
        {
            string path = InstPath(ins);
            for (int sd = 0; sd < 2; sd++)
            {
                if (BsCategory(path, sd) != s.Type) continue;
                if (s.Type == SkWall && side != 2 && side != sd) continue;
                r.SetW(sd, (long)s.Ws);
            }
        }, "custom wallpaper");
        SkMsg(n > 0 ? $"Wallpaper put on {n} block(s)." : "Select building blocks with a matching side first (walls for a wall wallpaper, floors for flooring / ceiling).");
    }

    // ---------------------------------------------------------------- preview scene
    MeshInstance3D _skPrevWall, _skPrevFloor, _skPrevDecal; Camera3D _skPrevCam;
    void SkBuildPreviewScene()
    {
        _skPrevRoot = new Node3D();
        _skPrevVp.AddChild(_skPrevRoot);
        var env = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.55f, 0.62f, 0.7f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.6f, 0.6f, 0.62f), AmbientLightEnergy = 0.6f };
        _skPrevRoot.AddChild(new WorldEnvironment { Environment = env });
        var sun = new DirectionalLight3D { LightEnergy = 1.1f }; sun.RotationDegrees = new Vector3(-45, 35, 0); _skPrevRoot.AddChild(sun);
        var concrete = new StandardMaterial3D { AlbedoColor = new Color(0.55f, 0.54f, 0.5f), Roughness = 0.95f };
        _skPrevWall = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(3f, 3f, 0.2f) }, MaterialOverride = concrete, Position = new Vector3(0, 1.5f, -0.1f) };
        _skPrevFloor = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(3f, 0.2f, 3f) }, MaterialOverride = (Material)concrete.Duplicate(), Position = new Vector3(0, -0.1f, 1.5f) };
        _skPrevDecal = new MeshInstance3D { Mesh = SkQuad, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _skPrevDecal.Transform = new Transform3D(SkSprayBasis(Vector3.Back, Vector3.Up, 0, 1.2f), new Vector3(0, 1.5f, 0f));
        _skPrevRoot.AddChild(_skPrevWall); _skPrevRoot.AddChild(_skPrevFloor); _skPrevRoot.AddChild(_skPrevDecal);
        _skPrevCam = new Camera3D { Fov = 50, Current = true };
        _skPrevRoot.AddChild(_skPrevCam);
    }
    void SkPreviewTex(Texture2D tex, int type)
    {
        if (_skPrevRoot == null) return;
        _skPrevBox.Visible = type != SkIcon; _skIconSlot.Visible = type == SkIcon;
        _skIconTex.Texture = tex;
        _skPrevDecal.Visible = type == SkSpray;
        _skPrevDecal.MaterialOverride = SkDecalMat(tex);
        if (SkDecalsOk)   // projected like the game's spray: it bends round onto the floor at the wall's foot
        {
            _skPrevDecal.Layers = 0;
            var d = _skPrevDecal.GetNodeOrNull<Decal>("Decal");
            if (d == null) { d = SkMakeDecal(); d.Name = "Decal"; _skPrevDecal.AddChild(d); }
            SkDecalSet(d, tex, 1f);
        }
        var plain = new StandardMaterial3D { AlbedoColor = new Color(0.55f, 0.54f, 0.5f), Roughness = 0.95f };
        var papered = new StandardMaterial3D { AlbedoTexture = tex, Roughness = 0.9f, Uv1Scale = new Vector3(3, 2, 1) };   // box UVs: the face shows a third of the width
        _skPrevWall.MaterialOverride = type == SkWall ? papered : plain;
        _skPrevFloor.MaterialOverride = type is SkFloor or SkCeil ? papered : plain;
        _skPrevFloor.Position = type == SkCeil ? new Vector3(0, 3.1f, 1.5f) : new Vector3(0, -0.1f, 1.5f);
        _skPrevCam.Transform = type switch
        {
            SkFloor => new Transform3D(Basis.Identity, new Vector3(0, 2.6f, 3.6f)).LookingAt(new Vector3(0, 0, 1.4f), Vector3.Up),
            SkCeil => new Transform3D(Basis.Identity, new Vector3(0, 0.5f, 3.6f)).LookingAt(new Vector3(0, 3f, 1.4f), Vector3.Up),
            _ => new Transform3D(Basis.Identity, new Vector3(0.35f, 1.55f, 2.9f)).LookingAt(new Vector3(0, 1.5f, 0), Vector3.Up),
        };
    }

    // ---------------------------------------------------------------- refresh
    void SkUiRefresh()
    {
        if (_skWin == null || !_skWin.Visible) return;
        _skSync = true;
        try
        {
            if (SkById(_skSel) == null) _skSel = _skLib.FirstOrDefault()?.Id ?? 0;
            _skList.Clear();
            for (int i = 0; i < _skLib.Count; i++)
            {
                var s = _skLib[i];
                _skList.AddItem($"{s.Name} · {SkTypeNames[s.Type]}{(s.Ws != 0 ? " · Workshop" : "")}", SkTex(s));
                if (s.Id == _skSel) _skList.Select(i);
            }
            int bytes = _skLib.Sum(i => i.Png?.Length ?? 0);
            int sprays = SkSprays().Count();
            _skInfo.Text = $"{_skLib.Count} picture(s), {bytes / 1024} KB in the map · {sprays} spray(s) placed";
            var cur = SkById(_skSel);
            _skRight.Modulate = cur == null ? new Color(1, 1, 1, 0.45f) : Colors.White;
            foreach (var c in new Control[] { _skName, _skType, _skFit, _skZoom, _skRot, _skFlip, _skWsEdit, _skDesc, _skVis, _skUse, _skWpUse, _skWpSide, _skPublish })
            { if (c is BaseButton bb) bb.Disabled = cur == null; else if (c is LineEdit le) le.Editable = cur != null; else if (c is SpinBox sb) sb.Editable = cur != null; else if (c is Slider sl) sl.Editable = cur != null; }
            if (cur == null)
            {
                _skCanvas.Texture = null; _skName.Text = ""; _skWsEdit.Text = "";
                _skNote.Text = "Import a picture to make a spray, a wallpaper or an item icon. Pictures are kept in the map file.";
                return;
            }
            _skName.Text = cur.Name; _skType.Selected = cur.Type; _skWsEdit.Text = cur.Ws == 0 ? "" : cur.Ws.ToString();
            var e = SkEditOf();
            if (e != null) { _skFit.Selected = e.Fill ? 0 : 1; _skZoom.Value = e.Zoom; _skRot.Value = e.Rot; _skFlip.ButtonPressed = e.Flip; }
            if (_skDirty) SkRecompose(false);
            else { var t = SkTex(cur); _skCanvas.Texture = t; SkPreviewTex(t, cur.Type); }
            _skApply.Disabled = !_skDirty;
            _skUse.Visible = cur.Type == SkSpray;
            _skWpUse.Visible = _skWpSide.Visible = SkIsWallpaper(cur.Type);
            _skWpSide.Disabled = cur.Type != SkWall;
            string why = SkSteamWhyNot();
            bool pubOk = why == "" && SkWsTypes[cur.Type] != null;
            _skPublish.Disabled = !pubOk || _skBusy;
            _skPublish.Text = cur.Ws != 0 ? "Update Workshop Item" : "Publish to Steam Workshop";
            if (!_skBusy) _skPubNote.Text = why != "" ? why : SkWsTypes[cur.Type] == null ? "Item icons stay in Rust Build: the game makes item skins from 3D models, not from a picture."
                : cur.Ws != 0 ? "The game shows this picture through its Workshop item." : "Without a Workshop ID the picture shows only in Rust Build (sprays show the game's default spray in the game).";
            _skNote.Text = $"{cur.W}×{cur.H}, {cur.Png.Length / 1024} KB" + (_skDirty ? " · not applied yet" : "") + (e?.Src == null ? "" : "");
        }
        finally { _skSync = false; }
    }
}
