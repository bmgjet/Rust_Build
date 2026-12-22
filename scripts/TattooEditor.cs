using Godot;
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

public partial class Main
{
    PanelContainer _tatWin;
    OptionButton _tatSide;
    OptionButton _tatModelGender, _tatModelFace, _tatModelHair, _tatModelBeard;
    Outfit _tatModel;
    bool _tatModelSync;
    HSlider _tatSize;
    ColorPickerButton _tatColour, _tatBgColour;
    Button _tatErase, _tatStampClear;
    FileDialog _tatFile, _tatSaveFile;
    Label _tatNote, _tatHint, _tatBrush, _tatStampScaleLbl, _tatStampOpacityLbl, _tatStampRotateLbl;
    HBoxContainer _tatStampBox;
    TextureRect _tatStampPrev;
    HSlider _tatStampScale, _tatStampOpacity, _tatStampRotate;
    SubViewportContainer _tatView;
    SubViewport _tatVp, _tatUvVp;
    Camera3D _tatCam, _tatUvCam;
    Node3D _tatRoot, _tatUvRoot;
    AnimAvatar _tatAv, _tatUvAv;
    Texture2D _tatHeadTex, _tatBodyTex;
    Shader _tatOverlayShader, _tatBodyOverlayShader, _tatUvShader, _tatGhostShader;
    ShaderMaterial _tatHeadOverlayMat, _tatBodyOverlayMat; readonly ShaderMaterial[] _tatGhostMat = new ShaderMaterial[2];
    Image _tatUvCache; readonly Image[] _tatGhostImg = new Image[2]; readonly ImageTexture[] _tatGhostTex = new ImageTexture[2]; readonly List<Image[]> _tatUndo = new(); bool _tatGhostVisible, _tatStrokeUndoPushed; double _tatNextGhost; CheckBox _tatKeyOn;
    readonly Image[] _tatImg = new Image[2];
    readonly ImageTexture[] _tatTex = new ImageTexture[2];
    readonly bool[] _tatDirtyPart = new bool[2];
    Image _tatStampImg, _tatRawStamp, _tatStampPreviewImg;
    bool _tatHasStamp, _tatStampPlaced, _tatFileStamp, _tatUvDirty = true, _tatTried;
    string _tatStampName = "";
    int _tatPart, _tatLastPart = -1;
    bool _tatDrawing, _tatErasing, _tatOrbiting, _tatHasPick;
    Vector2 _tatLastPick, _tatLastScreen;
    double _tatNextPaint, _tatNextPick, _tatSettle;
    float _tatYaw = Mathf.Pi, _tatPitch, _tatDist = 3.4f, _tatTargetY = 0.95f;

    public void ToggleTattooEditor()
    {
        if (_tatWin == null || !IsInstanceValid(_tatWin)) TatBuild();
        if (_tatWin.Visible) { TatClose(); return; }
        _tatWin.Visible = true;
        _tatWin.MoveToFront();
        TatNote("Paint on the model, load a PNG over the part, or open a PNG as a stamp and click the model to place it.");
    }

    void TattooEditorStart()
    {
        HideStartMenu();
        if (_tatWin != null && IsInstanceValid(_tatWin) && _tatWin.Visible) return;
        ToggleTattooEditor();
    }

    void TatBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _tatWin = new PanelContainer { Name = "TattooEditor", Visible = false };
        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 8);
        _tatWin.AddChild(outer);

        var root = new HBoxContainer();
        root.AddThemeConstantOverride("separation", 14);
        outer.AddChild(root);

        var leftScroll = new ScrollContainer { CustomMinimumSize = new Vector2(264, 0), SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, VerticalScrollMode = ScrollContainer.ScrollMode.Auto };
        root.AddChild(leftScroll);
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation", 8);
        leftScroll.AddChild(left);
        left.AddChild(TatLabel("TATTOOS", 24));
        _tatNote = TatLabel("", 13, new Color(0.75f, 0.75f, 0.75f));
        _tatNote.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        left.AddChild(_tatNote);

        left.AddChild(TatLabel("Model", 14));
        _tatModelGender = TatModelRow(left, "Body", ix => TatModelBody(ix));
        _tatModelFace = TatModelRow(left, "Face", ix => TatModelFacePicked(ix));
        _tatModelHair = TatModelRow(left, "Hair", ix => TatModelHairPicked(ix));
        _tatModelBeard = TatModelRow(left, "Beard", ix => TatModelBeardPicked(ix));

        left.AddChild(TatLabel("Part", 14));
        _tatSide = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        _tatSide.AddItem("Head (512 x 512)", 0);
        _tatSide.AddItem("Body (2048 x 1024)", 1);
        left.AddChild(_tatSide);

        left.AddChild(TatLabel("Brush size", 14));
        _tatSize = new HSlider { MinValue = 2, MaxValue = 180, Value = 36, Step = 1, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 34), FocusMode = Control.FocusModeEnum.None };
        left.AddChild(_tatSize);
        _tatBrush = TatLabel("", 13, new Color(0.75f, 0.75f, 0.75f));
        left.AddChild(_tatBrush);
        _tatSize.ValueChanged += v => _tatBrush.Text = $"{v:0} px";
        _tatBrush.Text = $"{_tatSize.Value:0} px";

        left.AddChild(TatLabel("Ink", 14));
        var ink = new HBoxContainer();
        ink.AddThemeConstantOverride("separation", 8);
        left.AddChild(ink);
        _tatColour = new ColorPickerButton { Color = Colors.Black, CustomMinimumSize = new Vector2(52, 36), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        ink.AddChild(_tatColour);
        _tatErase = new Button { Text = "Erase", ToggleMode = true, CustomMinimumSize = new Vector2(78, 36), FocusMode = Control.FocusModeEnum.None };
        ink.AddChild(_tatErase);

        left.AddChild(TatLabel("PNG background", 14));
        var keyRow = new HBoxContainer();
        keyRow.AddThemeConstantOverride("separation", 8);
        left.AddChild(keyRow);
        _tatKeyOn = new CheckBox { Text = "Remove", TooltipText = "Make pixels of this colour transparent", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(84, 32) };
        keyRow.AddChild(_tatKeyOn);
        _tatBgColour = new ColorPickerButton { Color = Colors.White, CustomMinimumSize = new Vector2(52, 32), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None, TooltipText = "Colour to remove from loaded PNGs and stamps" };
        keyRow.AddChild(_tatBgColour);

        left.AddChild(TatButtonRow("Clear", TatClearPart, "Load PNG", TatUpload));
        left.AddChild(TatButtonRow("PNG stamp", TatOpenStamp, "Clear stamp", TatClearStamp));
        _tatStampBox = new HBoxContainer { Visible = false };
        _tatStampBox.AddThemeConstantOverride("separation", 6);
        left.AddChild(_tatStampBox);
        _tatStampPrev = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(64, 64), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, MouseFilter = Control.MouseFilterEnum.Ignore };
        _tatStampBox.AddChild(_tatStampPrev);
        var stampCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        stampCol.AddThemeConstantOverride("separation", 2);
        _tatStampBox.AddChild(stampCol);
        var scaleRow = new HBoxContainer();
        scaleRow.AddThemeConstantOverride("separation", 6);
        stampCol.AddChild(scaleRow);
        var scaleName = TatLabel("Scale", 13, new Color(0.75f, 0.75f, 0.75f));
        scaleName.AutowrapMode = TextServer.AutowrapMode.Off;
        scaleName.CustomMinimumSize = new Vector2(50, 0);
        scaleRow.AddChild(scaleName);
        _tatStampScale = new HSlider { MinValue = 10, MaxValue = 300, Value = 100, Step = 5, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 30), FocusMode = Control.FocusModeEnum.None };
        scaleRow.AddChild(_tatStampScale);
        _tatStampScaleLbl = TatLabel("100%", 13, new Color(0.75f, 0.75f, 0.75f));
        _tatStampScaleLbl.AutowrapMode = TextServer.AutowrapMode.Off;
        _tatStampScaleLbl.CustomMinimumSize = new Vector2(36, 0);
        _tatStampScaleLbl.HorizontalAlignment = HorizontalAlignment.Right;
        scaleRow.AddChild(_tatStampScaleLbl);
        var opacityRow = new HBoxContainer();
        opacityRow.AddThemeConstantOverride("separation", 6);
        stampCol.AddChild(opacityRow);
        var opacityName = TatLabel("Opacity", 13, new Color(0.75f, 0.75f, 0.75f));
        opacityName.AutowrapMode = TextServer.AutowrapMode.Off;
        opacityName.CustomMinimumSize = new Vector2(50, 0);
        opacityRow.AddChild(opacityName);
        _tatStampOpacity = new HSlider { MinValue = 0, MaxValue = 100, Value = 100, Step = 1, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 30), FocusMode = Control.FocusModeEnum.None };
        opacityRow.AddChild(_tatStampOpacity);
        _tatStampOpacityLbl = TatLabel("100%", 13, new Color(0.75f, 0.75f, 0.75f));
        _tatStampOpacityLbl.AutowrapMode = TextServer.AutowrapMode.Off;
        _tatStampOpacityLbl.CustomMinimumSize = new Vector2(36, 0);
        _tatStampOpacityLbl.HorizontalAlignment = HorizontalAlignment.Right;
        opacityRow.AddChild(_tatStampOpacityLbl);
        var rotateRow = new HBoxContainer();
        rotateRow.AddThemeConstantOverride("separation", 6);
        stampCol.AddChild(rotateRow);
        var rotateName = TatLabel("Rotate", 13, new Color(0.75f, 0.75f, 0.75f));
        rotateName.AutowrapMode = TextServer.AutowrapMode.Off;
        rotateName.CustomMinimumSize = new Vector2(50, 0);
        rotateRow.AddChild(rotateName);
        _tatStampRotate = new HSlider { MinValue = 0, MaxValue = 360, Value = 0, Step = 1, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 30), FocusMode = Control.FocusModeEnum.None };
        rotateRow.AddChild(_tatStampRotate);
        _tatStampRotateLbl = TatLabel("0°", 13, new Color(0.75f, 0.75f, 0.75f));
        _tatStampRotateLbl.AutowrapMode = TextServer.AutowrapMode.Off;
        _tatStampRotateLbl.CustomMinimumSize = new Vector2(36, 0);
        _tatStampRotateLbl.HorizontalAlignment = HorizontalAlignment.Right;
        rotateRow.AddChild(_tatStampRotateLbl);
        _tatStampRotate.ValueChanged += v => _tatStampRotateLbl.Text = $"{v:0}°";
        _tatStampScale.ValueChanged += v => _tatStampScaleLbl.Text = $"{v:0}%";
        _tatStampOpacity.ValueChanged += v =>
        {
            _tatStampOpacityLbl.Text = $"{v:0}%";
            if (_tatStampPrev != null) _tatStampPrev.Modulate = new Color(1, 1, 1, (float)v / 100f);
        };
        left.AddChild(TatButton("Save PNG", TatSavePng, true));
        left.AddChild(new Control { SizeFlagsVertical = Control.SizeFlags.ExpandFill });
        left.AddChild(TatButtonRow("Save", TatSave, "Cancel", TatCancel));

        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        right.AddThemeConstantOverride("separation", 6);
        root.AddChild(right);
        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", 8);
        right.AddChild(head);
        _tatHint = TatLabel("Drag to draw. Right-drag to turn, wheel to zoom.", 13, new Color(0.72f, 0.75f, 0.8f));
        _tatHint.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        head.AddChild(_tatHint);
        var hv = new Button { Text = "Head view", FocusMode = Control.FocusModeEnum.None };
        hv.Pressed += () => TatSetView(true);
        head.AddChild(hv);
        var bv = new Button { Text = "Body view", FocusMode = Control.FocusModeEnum.None };
        bv.Pressed += () => TatSetView(false);
        head.AddChild(bv);

        _tatView = new SubViewportContainer { Stretch = true, CustomMinimumSize = new Vector2(400, 570), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill, MouseDefaultCursorShape = Control.CursorShape.Cross, FocusMode = Control.FocusModeEnum.None };
        right.AddChild(_tatView);
        _tatVp = new SubViewport { Size = new Vector2I(900, 760), OwnWorld3D = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Always, TransparentBg = false };
        _tatView.AddChild(_tatVp);
        _tatRoot = new Node3D();
        _tatVp.AddChild(_tatRoot);
        _tatVp.AddChild(new WorldEnvironment { Environment = TatEnvironment(new Color(0.12f, 0.13f, 0.15f), new Color(0.72f, 0.72f, 0.76f), 0.85f) });
        _tatVp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-28, 22, 0), LightEnergy = 1.35f });
        _tatVp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-10, -145, 0), LightEnergy = 0.45f, LightColor = new Color(0.7f, 0.8f, 1f) });
        _tatCam = new Camera3D { Current = true, Fov = 34, Near = 0.01f, Far = 200f };
        _tatVp.AddChild(_tatCam);

        _tatUvVp = new SubViewport { Size = new Vector2I(900, 760), OwnWorld3D = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Always, TransparentBg = false };
        _tatWin.AddChild(_tatUvVp);
        _tatUvRoot = new Node3D();
        _tatUvVp.AddChild(_tatUvRoot);
        _tatUvVp.AddChild(new WorldEnvironment { Environment = TatEnvironment(Colors.Black, Colors.Black, 0f) });
        _tatUvCam = new Camera3D { Current = true, Fov = 34, Near = 0.01f, Far = 200f };
        _tatUvVp.AddChild(_tatUvCam);

        _tatView.GuiInput += TatViewInput;
        _tatSide.ItemSelected += _ => _tatPart = (int)_tatSide.GetItemId((int)_tatSide.Selected);
        _tatColour.ColorChanged += _ => { _tatErase.ButtonPressed = false; _tatErasing = false; };
        _tatErase.Toggled += on => _tatErasing = on;
        _tatKeyOn.Toggled += _ => TatReapplyStampKey();
        _tatBgColour.ColorChanged += _ => { if (!_tatKeyOn.ButtonPressed) _tatKeyOn.SetPressedNoSignal(true); TatReapplyStampKey(); };

        _tatFile = new FileDialog { FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, Size = new Vector2I(800, 560), Title = "Choose a tattoo PNG" };
        _tatFile.SetMeta("fd_key", "tattoo-upload");
        _tatFile.AddFilter("*.png", "PNG images");
        _tatFile.FileSelected += TatUploadPath;
        AddChild(_tatFile);
        _tatSaveFile = new FileDialog { FileMode = FileDialog.FileModeEnum.SaveFile, Access = FileDialog.AccessEnum.Filesystem, Size = new Vector2I(800, 560), Title = "Save tattoo PNG" };
        _tatSaveFile.SetMeta("fd_key", "tattoo-save");
        _tatSaveFile.AddFilter("*.png", "PNG images");
        _tatSaveFile.FileSelected += TatSavePath;
        AddChild(_tatSaveFile);

        _tatImg[0] = TatLoadImage(0);
        _tatImg[1] = TatLoadImage(1);
        _tatTex[0] = ImageTexture.CreateFromImage(_tatImg[0]);
        _tatTex[1] = ImageTexture.CreateFromImage(_tatImg[1]);
        _tatHeadTex = _tatTex[0];
        _tatBodyTex = _tatTex[1];
        _tatPart = 0;
        _tatSide.Selected = 0;
        TatSetView(false);

        _uiLayer.AddChild(_tatWin);
        MakeFloating(_tatWin, "Tattoo Editor", 1180, 0);
        var vs = GetViewport().GetVisibleRect().Size;
        _tatWin.Position = new Vector2(Mathf.Max(8, (vs.X - 1180) * 0.5f), 70);
        GetTree().ProcessFrame += TatTick;
        TatNote(bundles == null ? "Rust's assets are still loading. The model appears when they have." : "Paint on the model, load a PNG over the part, or open a PNG as a stamp and click the model to place it.");
    }

    Label TatLabel(string text, int size, Color? color = null)
    {
        var l = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        l.AddThemeFontSizeOverride("font_size", size);
        if (color is Color c) l.Modulate = c;
        return l;
    }

    Button TatButton(string text, Action action, bool expand = false)
    {
        var b = new Button { Text = text, FocusMode = Control.FocusModeEnum.None };
        if (expand) b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        b.Pressed += action;
        return b;
    }

    HBoxContainer TatButtonRow(string a, Action aa, string b, Action bb)
    {
        var r = new HBoxContainer();
        r.AddThemeConstantOverride("separation", 8);
        r.AddChild(TatButton(a, aa, true));
        r.AddChild(TatButton(b, bb, true));
        return r;
    }

    OptionButton TatModelRow(VBoxContainer parent, string label, Action<int> picked)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var l = TatLabel(label, 14);
        l.AutowrapMode = TextServer.AutowrapMode.Off;
        l.CustomMinimumSize = new Vector2(58, 0);
        row.AddChild(l);
        var ob = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FitToLongestItem = false, ClipText = true, FocusMode = Control.FocusModeEnum.None };
        ob.ItemSelected += ix => { if (!_tatModelSync) picked((int)ix); };
        row.AddChild(ob);
        parent.AddChild(row);
        return ob;
    }

    Outfit TatModelOutfit()
    {
        if (_tatModel == null)
        {
            _tatModel = OfFromSpec(string.IsNullOrEmpty(_coopAvatar) ? OutfitDefaultSpec : _coopAvatar);
            _tatModel.Wear.Clear();
        }
        return _tatModel;
    }

    void TatModelBody(int ix)
    {
        var o = TatModelOutfit();
        bool female = ix == 1;
        if (o.Female == female) return;
        o.Female = female; o.Head = ""; o.Hair = o.Beard = o.Dye = -1;
        TatModelChanged();
    }

    void TatModelFacePicked(int ix)
    {
        var o = TatModelOutfit();
        var faces = OfFaces(o.Female);
        if (ix < 0 || ix >= faces.Count) return;
        o.Head = faces[ix].Name; o.Hair = o.Beard = o.Dye = -1;
        TatModelChanged();
    }

    void TatModelHairPicked(int ix)
    {
        var o = TatModelOutfit();
        o.Hair = ix; o.Dye = -1;
        TatModelChanged();
    }

    void TatModelBeardPicked(int ix)
    {
        var o = TatModelOutfit();
        if (o.Female) return;
        o.Beard = ix;
        TatModelChanged();
    }

    void TatModelChanged()
    {
        TatFillModel();
        TatRebuildModel();
    }

    void TatFillModel()
    {
        if (_tatModelGender == null) return;
        var o = TatModelOutfit();
        var lk = bundles != null ? OfResolveLook(o) : null;
        _tatModelSync = true;
        try
        {
            _tatModelGender.Clear(); _tatModelGender.AddItem("Male"); _tatModelGender.AddItem("Female"); _tatModelGender.Select(o.Female ? 1 : 0);
            _tatModelFace.Clear(); _tatModelHair.Clear(); _tatModelBeard.Clear();
            if (lk == null)
            {
                _tatModelFace.AddItem("Loading...");
                _tatModelHair.AddItem("Loading...");
                _tatModelBeard.AddItem("Loading...");
                _tatModelFace.Disabled = _tatModelHair.Disabled = _tatModelBeard.Disabled = true;
                return;
            }
            var faces = OfFaces(o.Female);
            foreach (var f in faces) _tatModelFace.AddItem(f.Label);
            if (_tatModelFace.ItemCount == 0) _tatModelFace.AddItem("None");
            int fi = o.Head.Length > 0 ? faces.FindIndex(f => f.Name == o.Head) : faces.FindIndex(f => f.Name == lk.Set.Name);
            _tatModelFace.Select(Mathf.Clamp(fi, 0, _tatModelFace.ItemCount - 1));
            _tatModelFace.Disabled = faces.Count == 0;
            var hl = lk.Set.Hair[0];
            for (int i = 0; i < hl.Count; i++) _tatModelHair.AddItem(OfHairName(hl[i].Prefab, i));
            if (hl.Count == 0) _tatModelHair.AddItem("None");
            _tatModelHair.Select(Math.Max(0, hl.IndexOf(lk.HeadHair)));
            _tatModelHair.Disabled = hl.Count < 2;
            var bl = lk.Set.Hair[2];
            for (int i = 0; i < bl.Count; i++) _tatModelBeard.AddItem(OfHairName(bl[i].Prefab, i));
            if (bl.Count == 0) _tatModelBeard.AddItem("None");
            _tatModelBeard.Select(Math.Max(0, bl.IndexOf(lk.Beard)));
            _tatModelBeard.Disabled = o.Female || bl.Count < 2;
        }
        finally { _tatModelSync = false; }
    }

    void TatRebuildModel()
    {
        TatFreeAvatars();
        _tatTried = false;
        _tatSettle = 0;
        _tatUvCache = null;
        _tatUvDirty = true;
        _tatHasPick = false;
        TatHideStampGhost();
        if (bundles != null) TatBuildAvatar();
    }

    static Godot.Environment TatEnvironment(Color bg, Color ambient, float energy) => new Godot.Environment
    {
        BackgroundMode = Godot.Environment.BGMode.Color,
        BackgroundColor = bg,
        AmbientLightSource = Godot.Environment.AmbientSource.Color,
        AmbientLightColor = ambient,
        AmbientLightEnergy = energy,
    };

    void TatNote(string text)
    {
        if (_tatNote != null) _tatNote.Text = text;
    }

    static string TatDir => Path.Combine(UserDataDir, "tattoos");
    static string TatPathOf(int part) => Path.Combine(TatDir, part == 0 ? "head.png" : "body.png");

    static Image TatNewImage(int w, int h)
    {
        var i = Image.CreateEmpty(w, h, false, Image.Format.Rgba8);
        i.Fill(new Color(0, 0, 0, 0));
        return i;
    }

    static Image TatLoadImage(int part)
    {
        int w = part == 0 ? 512 : 2048, h = part == 0 ? 512 : 1024;
        try
        {
            var p = TatPathOf(part);
            if (File.Exists(p))
            {
                var b = File.ReadAllBytes(p);
                var i = new Image();
                if (b.Length > 0 && i.LoadPngFromBuffer(b) == Error.Ok && !i.IsEmpty())
                {
                    if (i.GetWidth() != w || i.GetHeight() != h) i.Resize(w, h, Image.Interpolation.Bilinear);
                    if (i.GetFormat() != Image.Format.Rgba8) i.Convert(Image.Format.Rgba8);
                    return i;
                }
            }
        }
        catch { }
        return TatNewImage(w, h);
    }

    void TatReloadImages()
    {
        _tatImg[0] = TatLoadImage(0);
        _tatImg[1] = TatLoadImage(1);
        _tatTex[0] = ImageTexture.CreateFromImage(_tatImg[0]);
        _tatTex[1] = ImageTexture.CreateFromImage(_tatImg[1]);
        _tatHeadTex = _tatTex[0];
        _tatBodyTex = _tatTex[1];
        TatApplyOverlay();
    }

    void TatBuildAvatar()
    {
        if (bundles == null || _tatAv != null) return;
        var outfit = TatModelOutfit();
        outfit.Wear.Clear();
        string spec = OfFormat(outfit);
        TatFillModel();
        _tatAv = BuildPlayerAvatar(spec);
        _tatUvAv = BuildPlayerAvatar(spec);
        if (_tatAv?.Root == null || _tatUvAv?.Root == null)
        {
            TatNote("Could not build the player model.");
            return;
        }
        _tatRoot.AddChild(_tatAv.Root);
        _tatAv.Root.Position = Vector3.Zero;
        _tatUvRoot.AddChild(_tatUvAv.Root);
        _tatUvAv.Root.Position = Vector3.Zero;
        TatPrepareUvAvatar(_tatUvAv.Root);
        TatApplyOverlay();
        TatPose(0.033f);
        TatNote("Drag to draw. Right-drag to turn, wheel to zoom.");
    }

    void TatPrepareUvAvatar(Node3D root)
    {
        _tatUvShader ??= new Shader { Code = TatUvShaderCode };
        foreach (var mi in root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
        {
            string slot = mi.GetMeta("tattoo_slot", "").AsString();
            bool hasUv2 = mi.Mesh != null && mi.Mesh.HasMeta("tattoo_uv2") && (bool)mi.Mesh.GetMeta("tattoo_uv2");
            bool body = slot == "body" && hasUv2;
            if (slot != "head" && !body) { mi.Visible = false; continue; }
            var mat = new ShaderMaterial { Shader = _tatUvShader };
            mat.SetShaderParameter("use_uv2", body);
            mat.SetShaderParameter("part", slot == "head" ? 0.30f : 0.72f);
            mi.MaterialOverride = mat;
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
            mi.GIMode = GeometryInstance3D.GIModeEnum.Disabled;
            mi.Visible = true;
        }
    }

    void TatPose(float dt)
    {
        if (_tatAv?.Root != null && IsInstanceValid(_tatAv.Root)) AnimAvatarTick(_tatAv, new AnimIn { Grounded = true }, dt);
        if (_tatUvAv?.Root != null && IsInstanceValid(_tatUvAv.Root)) AnimAvatarTick(_tatUvAv, new AnimIn { Grounded = true }, dt);
    }

    void TatUpdateCamera()
    {
        var dir = new Vector3(0, 0, _tatDist).Rotated(Vector3.Right, _tatPitch).Rotated(Vector3.Up, _tatYaw);
        var look = new Vector3(0, _tatTargetY, 0);
        _tatCam.Position = look + dir; _tatCam.LookAt(look, Vector3.Up);
        _tatUvCam.Position = look + dir; _tatUvCam.LookAt(look, Vector3.Up);
    }

    void TatSetView(bool headView)
    {
        _tatTargetY = headView ? 1.58f : 0.98f;
        _tatDist = headView ? 0.95f : 3.4f;
        _tatPitch = headView ? 0.02f : 0f;
        _tatYaw = Mathf.Pi;
        _tatUvDirty = true;
        _tatPart = headView ? 0 : 1;
        if (_tatSide != null) _tatSide.Selected = _tatPart;
    }

    void TatTick()
    {
        if (_tatWin == null || !IsInstanceValid(_tatWin) || !_tatWin.Visible) return;
        if (_tatAv == null && !_tatTried && bundles != null) { _tatTried = true; TatBuildAvatar(); }
        if (_tatAv?.Root == null) return;
        double delta = GetProcessDeltaTime();
        _tatSettle += delta;
        float poseDt = _tatSettle < 1.2 ? (float)delta : 0f;
        TatPose(poseDt);
        if (poseDt > 0f) _tatUvDirty = true;
        TatUpdateCamera();
        TatSyncUvSize();

        double now = Time.GetTicksMsec();
        TatTickGhost(now);
        if (_tatDrawing)
        {
            if (Input.IsMouseButtonPressed(MouseButton.Left))
            {
                var local = _tatView.GetLocalMousePosition();
                if (now >= _tatNextPick && (!_tatHasPick || local.DistanceSquaredTo(_tatLastScreen) > 0.25f))
                {
                    _tatNextPick = now + 25;
                    TatPaintAt(local);
                }
            }
            else { _tatDrawing = false; _tatLastPart = -1; _tatHasPick = false; _tatStampPlaced = false; _tatStrokeUndoPushed = false; _tatNextGhost = 0; }
        }
        if (now >= _tatNextPaint)
        {
            _tatNextPaint = now + 66;
            if (_tatDirtyPart[0]) { _tatDirtyPart[0] = false; _tatTex[0].Update(_tatImg[0]); }
            if (_tatDirtyPart[1]) { _tatDirtyPart[1] = false; _tatTex[1].Update(_tatImg[1]); }
        }
    }

    void TatViewInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                _tatDrawing = mb.Pressed; _tatLastPart = -1; _tatHasPick = false; _tatStampPlaced = false; _tatStrokeUndoPushed = false;
                if (mb.Pressed) TatPaintAt(_tatView.GetLocalMousePosition());
                else { _tatNextPaint = 0; _tatNextGhost = 0; _tatHasPick = false; _tatStrokeUndoPushed = false; }
                _tatView.AcceptEvent();
            }
            else if (mb.ButtonIndex == MouseButton.Right) { _tatOrbiting = mb.Pressed; _tatView.AcceptEvent(); }
            else if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed) { _tatDist = Mathf.Max(0.55f, _tatDist - 0.25f); _tatUvDirty = true; _tatView.AcceptEvent(); }
            else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed) { _tatDist = Mathf.Min(6.5f, _tatDist + 0.25f); _tatUvDirty = true; _tatView.AcceptEvent(); }
        }
        else if (e is InputEventMouseMotion mm)
        {
            if (_tatOrbiting) { _tatYaw -= mm.Relative.X * 0.012f; _tatPitch = Mathf.Clamp(_tatPitch - mm.Relative.Y * 0.008f, -0.65f, 0.65f); _tatUvDirty = true; _tatView.AcceptEvent(); }
            else if (_tatDrawing) _tatView.AcceptEvent();
        }
    }

    void TatSyncUvSize()
    {
        if (_tatVp.Size.X <= 0 || _tatVp.Size.Y <= 0 || _tatUvVp.Size == _tatVp.Size) return;
        _tatUvVp.Size = _tatVp.Size;
        _tatUvCache = null;
        _tatUvDirty = true;
    }

    bool TatPick(Vector2 local, out int part, out Vector2 uv)
    {
        part = -1; uv = Vector2.Zero;
        TatSyncUvSize();
        if (_tatView.Size.X <= 0 || _tatView.Size.Y <= 0) return false;
        var uvSize = _tatUvVp.Size;
        if (uvSize.X <= 0 || uvSize.Y <= 0) return false;
        var p = new Vector2(local.X / _tatView.Size.X * uvSize.X, local.Y / _tatView.Size.Y * uvSize.Y);
        if (p.X < 0 || p.Y < 0 || p.X >= uvSize.X || p.Y >= uvSize.Y) return false;
        if (_tatUvCache == null || _tatUvDirty)
        {
            var tex = _tatUvVp.GetTexture();
            if (tex == null) return false;
            _tatUvCache = tex.GetImage();
            _tatUvDirty = false;
        }
        if (_tatUvCache == null || _tatUvCache.IsEmpty()) return false;
        if (_tatUvCache.GetWidth() != (int)uvSize.X || _tatUvCache.GetHeight() != (int)uvSize.Y) { _tatUvDirty = true; return false; }
        var lin = _tatUvCache.GetPixel((int)p.X, (int)p.Y).SrgbToLinear();
        if (lin.B < 0.1f) return false;
        part = lin.B > 0.5f ? 1 : 0;
        uv = new Vector2(lin.R, lin.G);
        return true;
    }

    void TatPaintAt(Vector2 local)
    {
        if (!TatPick(local, out int part, out var uv)) { _tatLastPart = -1; _tatHasPick = false; return; }
        if (_tatHasStamp && _tatStampImg != null && !_tatErasing)
        {
            if (_tatStampPlaced) return;
            TatPushUndo();
            TatPlaceStamp(part, uv);
            _tatStampPlaced = true; _tatLastPart = part; _tatHasPick = false;
            TatHideStampGhost();
            TatPickPart(part);
            return;
        }
        if (!_tatStrokeUndoPushed) { _tatStrokeUndoPushed = true; TatPushUndo(); }
        var at = new Vector2(uv.X * _tatImg[part].GetWidth(), (1f - uv.Y) * _tatImg[part].GetHeight());
        if (_tatLastPart == part && _tatHasPick && !TatSeamJump(local, at, part)) TatStrokeImage(part, _tatLastPick, at); else TatStampImage(part, at);
        _tatLastPart = part; _tatLastPick = at; _tatLastScreen = local; _tatHasPick = true; _tatDirtyPart[part] = true;
        TatPickPart(part);
    }

    bool TatSeamJump(Vector2 local, Vector2 at, int part)
    {
        float screenStep = local.DistanceTo(_tatLastScreen);
        float imageStep = (at - _tatLastPick).Length();
        float expected = screenStep * _tatImg[part].GetWidth() / Mathf.Max(1f, _tatView.Size.X);
        return imageStep > expected * 2.5f + 8f;
    }

    float TatViewWidth() => Mathf.Max(1f, _tatView.Size.X > 0f ? _tatView.Size.X : _tatVp.Size.X);

    void TatStrokeImage(int part, Vector2 a, Vector2 b)
    {
        var img = _tatImg[part];
        float step = Mathf.Max(0.75f, (float)_tatSize.Value * 0.22f * img.GetWidth() / TatViewWidth());
        int n = Mathf.Max(1, (int)((b - a).Length() / step));
        for (int i = 0; i <= n; i++) TatStampImage(part, a.Lerp(b, (float)i / n));
    }

    void TatStampImage(int part, Vector2 c)
    {
        var img = _tatImg[part];
        float scale = img.GetWidth() / TatViewWidth();
        int r = Mathf.Max(1, Mathf.RoundToInt((float)_tatSize.Value * 0.5f * scale));
        for (int y = -r; y <= r; y++)
            for (int x = -r; x <= r; x++)
            {
                float d = Mathf.Sqrt(x * x + y * y);
                if (d > r) continue;
                int px = (int)c.X + x, py = (int)c.Y + y;
                if ((uint)px >= (uint)img.GetWidth() || (uint)py >= (uint)img.GetHeight()) continue;
                float a = Mathf.Clamp(1f - d / Mathf.Max(1f, r), 0f, 1f);
                var old = img.GetPixel(px, py);
                img.SetPixel(px, py, _tatErasing ? new Color(0, 0, 0, Mathf.Min(old.A, 1f - a)) : new Color(_tatColour.Color.R, _tatColour.Color.G, _tatColour.Color.B, Mathf.Max(old.A, a)));
            }
        _tatDirtyPart[part] = true;
    }

    void TatPickPart(int part)
    {
        _tatPart = part == 1 ? 1 : 0;
        _tatSide.Selected = _tatPart;
    }

    void TatClearPart()
    {
        TatPushUndo();
        _tatImg[_tatPart].Fill(new Color(0, 0, 0, 0));
        _tatDirtyPart[_tatPart] = true;
        _tatTex[_tatPart].Update(_tatImg[_tatPart]);
    }

    static string TatPicturesDir()
    {
        var p = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyPictures);
        return string.IsNullOrEmpty(p) ? ProjectSettings.GlobalizePath("user://") : p;
    }

    void TatPopupFile(FileDialog fd)
    {
        var vs = GetViewport().GetVisibleRect().Size;
        var sz = new Vector2I(Math.Clamp(Mathf.RoundToInt(vs.X * 0.72f), 560, 800), Math.Clamp(Mathf.RoundToInt(vs.Y * 0.72f), 360, 540));
        fd.PopupCentered(sz);
    }

    void TatUpload()
    {
        _tatFileStamp = false;
        _tatFile.CurrentDir = TatPicturesDir();
        TatPopupFile(_tatFile);
    }

    void TatOpenStamp()
    {
        _tatFileStamp = true;
        _tatFile.CurrentDir = TatPicturesDir();
        TatPopupFile(_tatFile);
    }

    void TatClearStamp()
    {
        _tatHasStamp = false; _tatStampImg = null; _tatRawStamp = null; _tatStampName = ""; _tatStampPlaced = false;
        TatHideStampGhost();
        TatSetStampPreview(null);
        _tatHint.Text = "Drag to draw. Right-drag to turn, wheel to zoom.";
    }

    void TatSetStampPreview(Image img)
    {
        _tatStampPreviewImg = img;
        if (_tatStampPrev == null) return;
        _tatStampPrev.Texture = img == null ? null : ImageTexture.CreateFromImage(img);
        float opacity = _tatStampOpacity == null ? 1f : (float)_tatStampOpacity.Value / 100f;
        _tatStampPrev.Modulate = new Color(1, 1, 1, opacity);
        if (_tatStampBox != null) _tatStampBox.Visible = img != null;
    }

    void TatReapplyStampKey()
    {
        if (!_tatHasStamp || _tatRawStamp == null) return;
        var prepared = TatPreparePng(_tatRawStamp, _tatKeyOn.ButtonPressed, _tatBgColour.Color);
        _tatStampImg = TatPremultiply(prepared);
        TatSetStampPreview(prepared);
    }

    static Image TatPremultiply(Image i)
    {
        int w = i.GetWidth(), h = i.GetHeight();
        var d = (byte[])i.GetData().Clone();
        for (int p = 0; p + 3 < d.Length; p += 4)
        {
            float a = d[p + 3] / 255f;
            d[p] = (byte)(d[p] * a); d[p + 1] = (byte)(d[p + 1] * a); d[p + 2] = (byte)(d[p + 2] * a);
        }
        return Image.CreateFromData(w, h, false, Image.Format.Rgba8, d);
    }

    static Image TatKeyColour(Image i, Color key)
    {
        const int tol = 48;
        int w = i.GetWidth(), h = i.GetHeight();
        var d = (byte[])i.GetData().Clone();
        for (int p = 0; p + 3 < d.Length; p += 4)
            if (Math.Abs(d[p] - key.R8) <= tol && Math.Abs(d[p + 1] - key.G8) <= tol && Math.Abs(d[p + 2] - key.B8) <= tol) d[p + 3] = 0;
        return Image.CreateFromData(w, h, false, Image.Format.Rgba8, d);
    }

    static Image TatPreparePng(Image src, bool key, Color colour)
    {
        var i = (Image)src.Duplicate();
        if (i.GetFormat() != Image.Format.Rgba8) i.Convert(Image.Format.Rgba8);
        if (key) i = TatKeyColour(i, colour);
        return i;
    }

    float TatStampScaleValue() => _tatStampScale == null ? 1f : Mathf.Max(0.1f, (float)_tatStampScale.Value / 100f);
    float TatStampOpacityValue() => _tatStampOpacity == null ? 1f : Mathf.Clamp((float)_tatStampOpacity.Value / 100f, 0f, 1f);
    float TatStampRotateValue() => _tatStampRotate == null ? 0f : (float)_tatStampRotate.Value % 360f;

    static Color TatSample(Image im, int x, int y) => (uint)x >= (uint)im.GetWidth() || (uint)y >= (uint)im.GetHeight() ? new Color(0, 0, 0, 0) : im.GetPixel(x, y);

    static Image TatRotateStamp(Image src, float deg)
    {
        float rad = Mathf.DegToRad(deg), co = Mathf.Cos(rad), si = Mathf.Sin(rad);
        int w = src.GetWidth(), h = src.GetHeight();
        int dw = Mathf.Max(1, Mathf.CeilToInt(Mathf.Abs(w * co) + Mathf.Abs(h * si)));
        int dh = Mathf.Max(1, Mathf.CeilToInt(Mathf.Abs(w * si) + Mathf.Abs(h * co)));
        var dst = TatNewImage(dw, dh);
        float cx = (w - 1) * 0.5f, cy = (h - 1) * 0.5f, dcx = (dw - 1) * 0.5f, dcy = (dh - 1) * 0.5f;
        for (int y = 0; y < dh; y++)
            for (int x = 0; x < dw; x++)
            {
                float dx = x - dcx, dy = y - dcy;
                float sx = co * dx + si * dy + cx, sy = -si * dx + co * dy + cy;
                if (sx < 0 || sy < 0 || sx > w - 1 || sy > h - 1) continue;
                int ix = Mathf.FloorToInt(sx), iy = Mathf.FloorToInt(sy);
                float fx = sx - ix, fy = sy - iy;
                var a = TatSample(src, ix, iy).Lerp(TatSample(src, ix + 1, iy), fx);
                var b = TatSample(src, ix, iy + 1).Lerp(TatSample(src, ix + 1, iy + 1), fx);
                dst.SetPixel(x, y, a.Lerp(b, fy));
            }
        return dst;
    }

    void TatDrawStamp(Image img, Image st, Vector2 uv, float opacity, float scalePct)
    {
        float sw = Mathf.Max(2f, img.GetWidth() * 0.2f * scalePct);
        int tw = Mathf.Max(1, Mathf.RoundToInt(sw)), th = Mathf.Max(1, Mathf.RoundToInt(sw * st.GetHeight() / (float)st.GetWidth()));
        var s = st;
        if (st.GetWidth() != tw || st.GetHeight() != th) { s = (Image)st.Duplicate(); s.Resize(tw, th, Image.Interpolation.Bilinear); }
        float rot = TatStampRotateValue();
        if (rot > 0.01f) s = TatRotateStamp(s, rot);
        int dw = s.GetWidth(), dh = s.GetHeight();
        var c = new Vector2(uv.X * img.GetWidth(), (1f - uv.Y) * img.GetHeight());
        int x0 = Mathf.RoundToInt(c.X - dw * 0.5f), y0 = Mathf.RoundToInt(c.Y - dh * 0.5f);
        for (int sy = 0; sy < dh; sy++)
        {
            int py = y0 + sy;
            if ((uint)py >= (uint)img.GetHeight()) continue;
            for (int sx = 0; sx < dw; sx++)
            {
                int px = x0 + sx;
                if ((uint)px >= (uint)img.GetWidth()) continue;
                var sp = s.GetPixel(sx, sy);
                float sa = sp.A * opacity;
                if (sa < 0.01f) continue;
                var dp = img.GetPixel(px, py);
                float sr = sp.R * opacity, sg = sp.G * opacity, sb = sp.B * opacity;
                float oa = sa + dp.A * (1f - sa);
                img.SetPixel(px, py, oa < 0.01f ? new Color(0, 0, 0, 0)
                    : new Color((sr + dp.R * dp.A * (1f - sa)) / oa, (sg + dp.G * dp.A * (1f - sa)) / oa, (sb + dp.B * dp.A * (1f - sa)) / oa, oa));
            }
        }
    }

    void TatPlaceStamp(int part, Vector2 uv)
    {
        TatDrawStamp(_tatImg[part], _tatStampImg, uv, TatStampOpacityValue(), TatStampScaleValue());
        _tatDirtyPart[part] = true;
    }

    void TatHideStampGhost()
    {
        _tatGhostVisible = false;
        for (int i = 0; i < 2; i++) _tatGhostMat[i]?.SetShaderParameter("ghost_alpha", 0f);
    }

    void TatUpdateStampGhost(int part, Vector2 uv)
    {
        if (!_tatHasStamp || _tatStampImg == null || TatStampOpacityValue() < 0.02f) { TatHideStampGhost(); return; }
        int w = part == 0 ? 512 : 2048, h = part == 0 ? 512 : 1024;
        var img = _tatGhostImg[part];
        if (img == null) { img = TatNewImage(w, h); _tatGhostImg[part] = img; }
        img.Fill(new Color(0, 0, 0, 0));
        TatDrawStamp(img, _tatStampImg, uv, TatStampOpacityValue() * 0.55f, TatStampScaleValue());
        if (_tatGhostTex[part] == null) _tatGhostTex[part] = ImageTexture.CreateFromImage(img);
        else _tatGhostTex[part].Update(img);
        var mat = _tatGhostMat[part];
        if (mat != null) { mat.SetShaderParameter("tattoo_tex", _tatGhostTex[part]); mat.SetShaderParameter("ghost_alpha", 1f); }
        _tatGhostMat[1 - part]?.SetShaderParameter("ghost_alpha", 0f);
        _tatGhostVisible = true;
    }

    void TatTickGhost(double now)
    {
        if (!_tatHasStamp || _tatStampImg == null || _tatErasing || _tatDrawing || _tatOrbiting || _tatStampPlaced) { TatHideStampGhost(); return; }
        if (now < _tatNextGhost) return;
        _tatNextGhost = now + 100;
        var local = _tatView.GetLocalMousePosition();
        if (local.X < 0 || local.Y < 0 || local.X >= _tatView.Size.X || local.Y >= _tatView.Size.Y || !TatPick(local, out int part, out var uv)) { TatHideStampGhost(); return; }
        TatUpdateStampGhost(part, uv);
    }

    void TatPushUndo()
    {
        var snap = new Image[2];
        for (int i = 0; i < 2; i++) snap[i] = (Image)_tatImg[i].Duplicate();
        _tatUndo.Add(snap);
        if (_tatUndo.Count > 20) _tatUndo.RemoveAt(0);
    }

    void TatUndoLast()
    {
        if (_tatUndo.Count == 0) { TatNote("Nothing to undo."); return; }
        var snap = _tatUndo[_tatUndo.Count - 1]; _tatUndo.RemoveAt(_tatUndo.Count - 1);
        for (int i = 0; i < 2; i++) { _tatImg[i] = snap[i]; _tatTex[i]?.Update(_tatImg[i]); }
        _tatHeadTex = _tatTex[0]; _tatBodyTex = _tatTex[1];
        _tatHeadOverlayMat?.SetShaderParameter("tattoo_tex", _tatHeadTex);
        _tatBodyOverlayMat?.SetShaderParameter("tattoo_tex", _tatBodyTex);
        _tatDirtyPart[0] = _tatDirtyPart[1] = true;
        _tatStrokeUndoPushed = false;
        TatNote("Undone.");
    }

    void TatSavePng()
    {
        _tatSaveFile.CurrentDir = TatPicturesDir();
        _tatSaveFile.CurrentFile = _tatPart == 0 ? "tattoo_head.png" : "tattoo_body.png";
        TatPopupFile(_tatSaveFile);
    }

    void TatSavePath(string path)
    {
        try
        {
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) path += ".png";
            var err = _tatImg[_tatPart].SavePng(path);
            TatNote(err == Error.Ok ? $"Saved {Path.GetFileName(path)}." : $"Could not save that PNG ({err}).");
        }
        catch (Exception e) { TatNote("Could not save that PNG: " + e.Message); }
    }

    void TatUploadPath(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var i = new Image();
            if (i.LoadPngFromBuffer(bytes) != Error.Ok || i.IsEmpty()) { TatNote("That file is not a PNG image."); return; }
            if (_tatFileStamp)
            {
                _tatRawStamp = i;
                var prepared = TatPreparePng(i, _tatKeyOn.ButtonPressed, _tatBgColour.Color);
                _tatStampImg = TatPremultiply(prepared);
                _tatHasStamp = true; _tatStampPlaced = false;
                _tatStampName = Path.GetFileName(path);
                TatSetStampPreview(prepared);
                _tatHint.Text = $"Stamp {_tatStampName}: click the model to place it; adjust scale and opacity on the left.";
                TatNote($"Stamp loaded: {_tatStampName} ({i.GetWidth()} x {i.GetHeight()}). Click the model to place it.");
                return;
            }
            i = TatPreparePng(i, _tatKeyOn.ButtonPressed, _tatBgColour.Color);
            int w = _tatPart == 0 ? 512 : 2048, h = _tatPart == 0 ? 512 : 1024;
            if (i.GetWidth() != w || i.GetHeight() != h) i.Resize(w, h, Image.Interpolation.Bilinear);
            if (i.GetFormat() != Image.Format.Rgba8) i.Convert(Image.Format.Rgba8);
            TatPushUndo();
            _tatImg[_tatPart] = i;
            _tatTex[_tatPart] = ImageTexture.CreateFromImage(i);
            if (_tatPart == 0) _tatHeadTex = _tatTex[0]; else _tatBodyTex = _tatTex[1];
            TatApplyOverlay();
            TatNote($"Loaded {Path.GetFileName(path)} ({w} x {h}).");
        }
        catch (Exception e) { TatNote("Could not read that PNG: " + e.Message); }
    }

    void TatSave()
    {
        try
        {
            Directory.CreateDirectory(TatDir);
            for (int part = 0; part < 2; part++) File.WriteAllBytes(TatPathOf(part), _tatImg[part].SavePngToBuffer());
            TatNote("Tattoos saved.");
        }
        catch (Exception e) { TatNote("Could not save the tattoos: " + e.Message); return; }
        TatClose();
    }

    bool TatEditorInput(InputEvent e)
    {
        if (_tatWin == null || !_tatWin.Visible) return false;
        if ((_tatFile?.Visible ?? false) || (_tatSaveFile?.Visible ?? false)) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && (k.CtrlPressed || k.MetaPressed) && !k.ShiftPressed
            && (k.Keycode == Key.Z || k.PhysicalKeycode == Key.Z))
        {
            TatUndoLast();
            return true;
        }
        return false;
    }
    void TatCancel()
    {
        _tatUndo.Clear(); _tatStrokeUndoPushed = false;
        TatReloadImages();
        TatClose();
    }

    void TatClose()
    {
        TatHideStampGhost();
        _tatUndo.Clear(); _tatStrokeUndoPushed = false;
        TatFreeAvatars();
        _tatTried = false;
        if (_tatWin != null && IsInstanceValid(_tatWin)) _tatWin.Visible = false;
    }

    void TatFreeAvatars()
    {
        if (_tatAv?.Root != null && IsInstanceValid(_tatAv.Root)) _tatAv.Root.QueueFree();
        if (_tatUvAv?.Root != null && IsInstanceValid(_tatUvAv.Root)) _tatUvAv.Root.QueueFree();
        _tatAv = null; _tatUvAv = null;
    }

    void TatApplyOverlay()
    {
        if (_tatAv?.Root == null || !IsInstanceValid(_tatAv.Root)) return;
        _tatOverlayShader ??= new Shader { Code = TatOverlayShaderCode };
        _tatBodyOverlayShader ??= new Shader { Code = TatBodyOverlayShaderCode };
        _tatGhostShader ??= new Shader { Code = TatGhostShaderCode };
        _tatHeadOverlayMat ??= new ShaderMaterial { Shader = _tatOverlayShader, ResourceName = "TattooHead" };
        _tatBodyOverlayMat ??= new ShaderMaterial { Shader = _tatBodyOverlayShader, ResourceName = "TattooBody" };
        _tatGhostMat[0] ??= new ShaderMaterial { Shader = _tatGhostShader, ResourceName = "TattooGhostHead", RenderPriority = 1 };
        _tatGhostMat[1] ??= new ShaderMaterial { Shader = _tatGhostShader, ResourceName = "TattooGhostBody", RenderPriority = 1 };
        _tatGhostMat[0].SetShaderParameter("use_uv2", false);
        _tatGhostMat[1].SetShaderParameter("use_uv2", true);
        _tatGhostMat[0].SetShaderParameter("ghost_alpha", 0f);
        _tatGhostMat[1].SetShaderParameter("ghost_alpha", 0f);
        _tatHeadOverlayMat.SetShaderParameter("tattoo_tex", _tatHeadTex ?? _tatTex[0]);
        _tatBodyOverlayMat.SetShaderParameter("tattoo_tex", _tatBodyTex ?? _tatTex[1]);
        bool hasOverlay = false;
        foreach (var n in _tatAv.Root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            if (n.Name.ToString().StartsWith("TattooOverlay_", StringComparison.Ordinal)) { hasOverlay = true; break; }
        if (hasOverlay) return;
        int head = TatOverlayPart(_tatAv.Root, false, _tatHeadOverlayMat);
        int body = TatOverlayPart(_tatAv.Root, true, _tatBodyOverlayMat);
        TatOverlayPart(_tatAv.Root, false, _tatGhostMat[0], "TattooGhost_Head_");
        TatOverlayPart(_tatAv.Root, true, _tatGhostMat[1], "TattooGhost_Body_");
        int made = head + body;
        if (made == 0 && _tatAv != null) TatNote("This player model has no usable tattoo surfaces (the body needs a second UV map).");
    }

    int TatOverlayPart(Node3D root, bool body, ShaderMaterial mat, string prefix = null)
    {
        int made = 0;
        foreach (var mi in root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
        {
            string nm = mi.Name.ToString();
            if (nm.StartsWith("TattooOverlay_", StringComparison.Ordinal) || nm.StartsWith("TattooGhost_", StringComparison.Ordinal) || mi.Mesh == null || mi.Skin == null) continue;
            string slot = mi.GetMeta("tattoo_slot", "").AsString();
            if (body)
            {
                if (slot != "body" || !mi.Mesh.HasMeta("tattoo_uv2") || !(bool)mi.Mesh.GetMeta("tattoo_uv2")) continue;
            }
            else if (slot != "head") continue;
            var ov = new MeshInstance3D
            {
                Name = (prefix ?? (body ? "TattooOverlay_Body_" : "TattooOverlay_Head_")) + made,
                Mesh = mi.Mesh, Skin = mi.Skin, Skeleton = mi.Skeleton, MaterialOverride = mat,
                Transform = mi.Transform, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled, ExtraCullMargin = 1.5f,
            };
            mi.GetParent()?.AddChild(ov);
            made++;
        }
        return made;
    }

    const string TatOverlayShaderCode = @"shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never;
uniform sampler2D tattoo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
void vertex() { VERTEX += NORMAL * 0.003; }
void fragment() {
    vec2 uv = fract(UV);
    vec4 t = texture(tattoo_tex, vec2(uv.x, 1.0 - uv.y));
    ALBEDO = t.rgb;
    ALPHA = t.a;
}
";

    const string TatBodyOverlayShaderCode = @"shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never;
uniform sampler2D tattoo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
void vertex() { VERTEX += NORMAL * 0.003; }
void fragment() {
    vec2 uv = fract(UV2);
    vec4 t = texture(tattoo_tex, vec2(uv.x, 1.0 - uv.y));
    ALBEDO = t.rgb;
    ALPHA = t.a;
}
";

    const string TatGhostShaderCode = @"shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never;
uniform sampler2D tattoo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
uniform bool use_uv2;
uniform float ghost_alpha;
void vertex() { VERTEX += NORMAL * 0.004; }
void fragment() {
    vec2 uv = fract(use_uv2 ? UV2 : UV);
    vec4 t = texture(tattoo_tex, vec2(uv.x, 1.0 - uv.y));
    ALBEDO = t.rgb;
    ALPHA = t.a * ghost_alpha;
}
";

    const string TatUvShaderCode = @"shader_type spatial;
render_mode unshaded, cull_back, depth_draw_always;
uniform bool use_uv2;
uniform float part;
void fragment() {
    vec2 uv = fract(use_uv2 ? UV2 : UV);
    ALBEDO = vec3(uv, part);
    ALPHA = 1.0;
}
";
}












