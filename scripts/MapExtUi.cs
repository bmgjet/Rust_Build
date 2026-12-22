using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Entity Data window (Tools ▸ Entities ▸ Entity Data…; opens by itself when a sign, picture frame or other entity is clicked —
// Preferences ▸ Editing): paint an image / animated GIF on a paintable entity, set a workshop skin ID, see the scale that is
// saved for the server plugin. Tools ▸ Entities ▸ Save Server Plugin… writes RustBuildHelper.cs + README for server owners.
public partial class Main
{
    bool _extAutoOpen = true;             // prefs [general] entityDataWindow
    PanelContainer _extWin; Label _extTitle, _extInfo, _extImgInfo, _extScaleLbl, _extSkinMsg;
    VBoxContainer _extImgBox; OptionButton _extSlot, _extFit; TextureRect _extPreview; LineEdit _extSkinEdit; Button _extRemoveBtn;
    CheckBox _extSpread; FileDialog _extDlg, _extPluginDlg;
    Inst _extWinFor; bool _extWinAuto; Inst _extSelSeen; bool _extSelSeenSet;
    float _extPrevT; int _extPrevFrame;
    string _extLastFile; Inst _extLastFileFor; int _extLastFileSlot;
    static readonly string[] ExtFits = { "crop", "fit", "stretch" };
    static readonly string[] ExtFitNames = { "Crop to fill", "Fit inside (transparent bars)", "Stretch" };

    void OpenExtWindow()
    {
        if (_extWin == null) BuildExtWindow();
        _extWinAuto = false;
        _extWin.Visible = true; _extWin.MoveToFront();
        _extWinFor = InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        ExtWinRefresh();
    }

    void BuildExtWindow()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _extWin = new PanelContainer { Name = "EntityDataWindow", Position = new Vector2(vs.X - 372, 110), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        _extWin.AddChild(vb);
        _extTitle = new Label { Text = "" }; _extTitle.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_extTitle);
        _extInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        _extInfo.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.88f));
        vb.AddChild(_extInfo);

        _extImgBox = new VBoxContainer(); _extImgBox.AddThemeConstantOverride("separation", 4);
        vb.AddChild(new HSeparator());
        var ih = new Label { Text = "Image on the sign" }; ih.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        _extImgBox.AddChild(ih);
        var sh = new HBoxContainer();
        sh.AddChild(new Label { Text = "Texture" });
        _extSlot = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Signs with several paintable textures (neon animation frames, multi-panel signs): which one to set" };
        _extSlot.ItemSelected += _ => ExtWinRefresh();
        sh.AddChild(_extSlot);
        _extImgBox.AddChild(sh);
        var frame = new PanelContainer { CustomMinimumSize = new Vector2(330, 150) };
        var fsb = new StyleBoxFlat { BgColor = new Color(0.07f, 0.08f, 0.1f), BorderColor = new Color(0.3f, 0.35f, 0.45f), BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1 };
        frame.AddThemeStyleboxOverride("panel", fsb);
        _extPreview = new TextureRect { ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, CustomMinimumSize = new Vector2(326, 146), TextureFilter = CanvasItem.TextureFilterEnum.Linear };
        frame.AddChild(_extPreview);
        _extImgBox.AddChild(frame);
        _extImgInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        _extImgBox.AddChild(_extImgInfo);
        var bh = new HBoxContainer(); bh.AddThemeConstantOverride("separation", 6);
        var choose = new Button { Text = "Choose Image / GIF…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "PNG, JPG, GIF (animated), WebP or BMP. It is resized to the game's texture size for this sign and stored in the map." };
        choose.Pressed += ExtPickImage;
        bh.AddChild(choose);
        _extRemoveBtn = new Button { Text = "Remove", TooltipText = "Remove the image from this texture (Ctrl+Z to undo)" };
        _extRemoveBtn.Pressed += () => { if (_extWinFor != null) ExtEdit(_extWinFor, "remove sign image", r => r.Textures.RemoveAll(t => t.Slot == ExtWinSlot())); };
        bh.AddChild(_extRemoveBtn);
        _extImgBox.AddChild(bh);
        var fh = new HBoxContainer();
        fh.AddChild(new Label { Text = "Fit" });
        _extFit = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "How a picture with a different shape fills the sign's texture" };
        foreach (var n in ExtFitNames) _extFit.AddItem(n);
        _extFit.ItemSelected += _ => { if (_extLastFile != null && _extLastFileFor == _extWinFor && _extLastFileSlot == ExtWinSlot()) ExtSetImageFromFile(_extWinFor, ExtWinSlot(), _extLastFile); };
        fh.AddChild(_extFit);
        _extImgBox.AddChild(fh);
        ExtRotRow(_extImgBox);   // SignRotation.cs
        SignImageUrlRow(_extImgBox);   // SignImageUrl.cs: image URL
        _extSpread = new CheckBox { Text = "Spread GIF frames over the neon's animation frames", TooltipText = "Neon signs animate through their textures in the game by themselves: put the GIF's first frames into texture 1, 2, 3… instead of animating one texture with the server plugin" };
        _extImgBox.AddChild(_extSpread);
        vb.AddChild(_extImgBox);

        vb.AddChild(new HSeparator());
        var kh = new Label { Text = "Skin" }; kh.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        vb.AddChild(kh);
        var kr = new HBoxContainer(); kr.AddThemeConstantOverride("separation", 6);
        kr.AddChild(new Label { Text = "Skin ID" });
        _extSkinEdit = new LineEdit { PlaceholderText = "0 = default skin", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Workshop skin ID: the number at the end of the item's Steam Workshop link (…?id=1234567890)" };
        _extSkinEdit.TextSubmitted += _ => ExtApplySkinText();
        kr.AddChild(_extSkinEdit);
        var ka = new Button { Text = "Apply", TooltipText = "Save this skin ID for the entity (Ctrl+Z to undo)" };
        ka.Pressed += ExtApplySkinText;
        kr.AddChild(ka);
        var kc = new Button { Text = "Clear", TooltipText = "Back to the default skin" };
        kc.Pressed += () => { _extSkinEdit.Text = ""; ExtApplySkinText(); };
        kr.AddChild(kc);
        vb.AddChild(kr);
        vb.AddChild(WorkshopSkinsWsBadge(() => WsParse(_extSkinEdit.Text), false));   // WorkshopSkins.cs: workshop icon + name
        SkinPickerEdit(_extSkinEdit, SkKItem);   // SkinPicker.cs: saved / recent skin IDs
        _extSkinMsg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        _extSkinMsg.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.88f));
        vb.AddChild(_extSkinMsg);
        LootRespawnRespRow(vb);   // LootRespawn.cs: respawn timer

        vb.AddChild(new HSeparator());
        _extScaleLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        vb.AddChild(_extScaleLbl);
        vb.AddChild(new HSeparator());
        var foot = new Label { Text = "Saved inside the map file. On the server, the RustBuildHelper plugin (Oxide) puts the images, skins and scale on these entities when the server starts — Tools ▸ Utilities ▸ Server Plugin…", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        foot.AddThemeFontSizeOverride("font_size", 11);
        foot.AddThemeColorOverride("font_color", new Color(0.6f, 0.65f, 0.72f));
        vb.AddChild(foot);
        MakeFloating(_extWin, "Entity Data", 350, 0);

        _extDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Choose an image or GIF for the sign", OkButtonText = "Use" };
        _extDlg.AddFilter("*.png, *.jpg, *.jpeg, *.gif, *.webp, *.bmp", "Images");
        _extDlg.FileSelected += f => { _extDlg.Hide(); if (_extWinFor != null) ExtSetImageFromFile(_extWinFor, ExtWinSlot(), f); };
        AddChild(_extDlg);
    }

    int ExtWinSlot() => _extSlot != null && _extSlot.Visible && _extSlot.Selected >= 0 ? _extSlot.Selected : 0;

    void ExtPickImage()
    {
        if (_extWinFor == null || PaintableInfo(InstPath(_extWinFor)) == null) return;
        _extDlg.PopupCenteredRatio(0.7f);
    }

    // The Choose Image path (also the bridge's): import, fit to the slot's texture size, store, undoable.
    string ExtSetImageFromFile(Inst ins, int slot, string file)
    {
        var pi = PaintableInfo(InstPath(ins));
        if (pi == null || !IsExtInst(ins)) return "not a paintable entity";
        byte[] bytes;
        try { bytes = System.IO.File.ReadAllBytes(file); } catch (System.Exception ex) { ExtImgMsg("Could not read the file: " + ex.Message); return "read failed"; }
        string fit = ExtFits[System.Math.Clamp(_extFit?.Selected ?? 0, 0, ExtFits.Length - 1)];
        var t = ExtImportImage(bytes, file, pi.W, pi.H, fit, out string err, ExtWinRot());   // SignRotation.cs: rotation
        if (t == null) { ExtImgMsg("Could not use this file: " + err); return err; }
        SignImageUrlKeepUrl(file, t);   // SignImageUrl.cs: re-import of a downloaded picture keeps its URL
        slot = System.Math.Clamp(slot, 0, pi.Sources.Count - 1);
        _extLastFile = file; _extLastFileFor = ins; _extLastFileSlot = slot;
        bool spread = pi.Neon && pi.Sources.Count > 1 && t.Frames.Count > 1 && (_extSpread?.ButtonPressed ?? false);
        ExtEdit(ins, "sign image", r =>
        {
            if (spread)
            {
                r.Textures.Clear();
                for (int s = 0; s < pi.Sources.Count && s < t.Frames.Count; s++)
                    r.Textures.Add(new ExtTexture { Slot = s, Source = t.Source, Fit = t.Fit, W = t.W, H = t.H, Rot = t.Rot, Frames = new List<ExtFrame> { new ExtFrame { Png = t.Frames[s].Png, DelayCs = 0 } } });
            }
            else { r.Textures.RemoveAll(x => x.Slot == slot); t.Slot = slot; r.Textures.Add(t); }
        });
        string res = $"[mapext] image {System.IO.Path.GetFileName(file)} → {System.IO.Path.GetFileName(InstPath(ins))} slot {slot}: {t.Frames.Count} frame(s) {pi.W}x{pi.H} {t.Bytes / 1024} KB{(spread ? " (spread over neon frames)" : "")}";
        GD.Print(res);
        return res;
    }
    void ExtImgMsg(string s) { if (_extImgInfo != null) _extImgInfo.Text = s; GD.Print("[mapext] " + s); }

    void ExtApplySkinText()
    {
        if (_extWinFor == null) return;
        string s = (_extSkinEdit.Text ?? "").Trim();
        ulong v = 0;
        if (s.Length > 0)
        {
            var m = System.Text.RegularExpressions.Regex.Match(s, @"(\d{1,20})\s*$");   // accepts a pasted workshop link (…?id=123)
            if (!m.Success || !ulong.TryParse(m.Groups[1].Value, out v)) { _extSkinMsg.Text = "A skin ID is a number (or paste the workshop link)."; return; }
        }
        ExtSetSkin(_extWinFor, v);
    }
    void ExtSetSkin(Inst ins, ulong skin)
    {
        _ext.TryGetValue(ins, out var cur);
        if ((cur?.Skin ?? 0) == skin) { ExtWinRefresh(); return; }
        ExtEdit(ins, skin == 0 ? "clear skin" : "skin ID", r => r.Skin = skin);
        GD.Print($"[mapext] skin {skin} → {System.IO.Path.GetFileName(InstPath(ins))}");
    }

    // ---------------------------------------------------------------- follow the selection
    void ExtWinTick()
    {
        var sel = InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        if (!_extSelSeenSet || sel != _extSelSeen)
        {
            _extSelSeenSet = true; _extSelSeen = sel;
            bool ext = sel != null && IsExtInst(sel) && !_playMode;
            if (ext && _extAutoOpen && (_extWin == null || !_extWin.Visible))
            {
                if (_extWin == null) BuildExtWindow();
                _extWin.Visible = true; _extWinAuto = true;
            }
            if (_extWin != null && _extWin.Visible)
            {
                if (!ext && _extWinAuto) _extWin.Visible = false;
                _extWinFor = ext ? sel : null;
                ExtWinRefresh();
            }
        }
        // animated preview in the window
        if (_extWin != null && _extWin.Visible && _extWinFor != null && _ext.TryGetValue(_extWinFor, out var rec) && rec.Tex(ExtWinSlot()) is ExtTexture t && t.Frames.Count > 1)
        {
            _extPrevT += (float)GetProcessDeltaTime();
            float d = Mathf.Max(t.Frames[_extPrevFrame % t.Frames.Count].DelayCs, 2) / 100f;
            if (_extPrevT >= d) { _extPrevT = 0; _extPrevFrame = (_extPrevFrame + 1) % t.Frames.Count; _extPreview.Texture = ExtFrameTex(t.Frames[_extPrevFrame]); }
        }
        if (_extWin != null && _extWin.Visible && _extWinFor != null && _extScaleLbl != null && Engine.GetProcessFrames() % 20 == 0) ExtScaleText();
    }

    void ExtWinRefresh()
    {
        if (_extWin == null || !_extWin.Visible) return;
        var ins = _extWinFor;
        bool ok = ins != null && IsExtInst(ins);
        string path = ok ? InstPath(ins) : null;
        var pi = ok ? PaintableInfo(path) : null;
        _extTitle.Text = ok ? System.IO.Path.GetFileNameWithoutExtension(path) : "Entity Data";
        if (!ok)
        {
            _extInfo.Text = "Select a sign, picture frame or another entity (doors, boxes, deployables…) to give it an image, a skin or a scale for the game.";
            _extImgBox.Visible = false; _extSkinEdit.Editable = false; _extSkinEdit.Text = ""; _extSkinMsg.Text = ""; _extScaleLbl.Text = "";
            LootRespawnRespSync(null, null);   // LootRespawn.cs
            return;
        }
        _ext.TryGetValue(ins, out var rec);
        _extSkinEdit.Editable = true;
        _extInfo.Text = pi != null
            ? $"{(pi.Neon ? "Neon sign" : pi.Frame ? "Picture frame" : pi.Cls == "CarvablePumpkin" ? "Carvable pumpkin" : "Paintable sign")} · texture {pi.W}×{pi.H}{(pi.Sources.Count > 1 ? $" · {pi.Sources.Count} textures" : "")}"
            : "Entity (the game spawns it as an entity, so it can have a workshop skin and a scale)";
        _extImgBox.Visible = pi != null;
        if (pi != null)
        {
            int keep = ExtWinSlot();
            _extSlot.Clear();
            for (int s = 0; s < pi.Sources.Count; s++) _extSlot.AddItem($"{(pi.Neon ? "Frame" : "Texture")} {s + 1}{(rec?.Tex(s) != null ? "  ●" : "")}");
            _extSlot.Visible = pi.Sources.Count > 1;
            _extSlot.Select(System.Math.Clamp(keep, 0, pi.Sources.Count - 1));
            _extSpread.Visible = pi.Neon && pi.Sources.Count > 1;
            var t = rec?.Tex(ExtWinSlot());
            _extPrevFrame = 0; _extPrevT = 0;
            _extPreview.Texture = t != null ? ExtFrameTex(t.Frames[0]) : null;
            _extRemoveBtn.Disabled = t == null;
            if (t != null) { int fi = System.Array.IndexOf(ExtFits, t.Fit); if (fi >= 0) _extFit.Select(fi); }
            ExtRotSync(t);   // SignRotation.cs
            _extImgInfo.Text = t == null ? "No image. The game's own (blank) texture is used."
                : $"{(string.IsNullOrEmpty(t.Source) ? "image" : t.Source)} — {(t.Frames.Count > 1 ? $"{t.Frames.Count} frames, {t.Frames.Sum(f => f.DelayCs) / 100f:0.#} s loop" : "still image")}, {t.W}×{t.H}, {t.Bytes / 1024.0:0.#} KB in the map";
            SignImageUrlSync(t);   // SignImageUrl.cs
        }
        _extSkinEdit.Text = rec != null && rec.Skin != 0 ? rec.Skin.ToString() : "";
        _extSkinMsg.Text = rec != null && rec.Skin != 0 ? "The server plugin sets this skin when the server starts." : "Default skin.";
        LootRespawnRespSync(ins, rec);   // LootRespawn.cs
        ExtScaleText();
    }
    void ExtScaleText()
    {
        var ins = _extWinFor;
        if (!InstAlive(ins)) { _extScaleLbl.Text = ""; return; }
        var b = ins.Node.GlobalTransform.Basis;
        var s = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        _extScaleLbl.Text = ExtIsScaled(ins)
            ? $"Scale {s.X:0.##} × {s.Y:0.##} × {s.Z:0.##} — saved for the server plugin. The game draws entities at scale 1; the plugin scales it {(Mathf.Abs(s.X - s.Y) > 1e-3f || Mathf.Abs(s.X - s.Z) > 1e-3f ? $"uniformly by {ExtUniform(s):0.##} (the game can only scale entities evenly)" : $"by {s.X:0.##}")}."
            : "Scale 1 (scale the entity with the gizmo or the inspector and the server plugin applies it in the game).";
    }
    static float ExtUniform(Vector3 s) => Mathf.Pow(Mathf.Abs(s.X * s.Y * s.Z), 1f / 3f);

    // ---------------------------------------------------------------- plugin export
    void ExportExtPlugin()
    {
        if (_extPluginDlg == null)
        {
            _extPluginDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, Title = "Save the RustBuildHelper server plugin to a folder (your server's oxide/plugins)", OkButtonText = "Save here" };
            _extPluginDlg.DirSelected += d => { _extPluginDlg.Hide(); var r = WriteExtPlugin(d); ShowNotice("Server plugin", r); };
            AddChild(_extPluginDlg);
        }
        _extPluginDlg.PopupCenteredRatio(0.7f);
    }
    string WriteExtPlugin(string dir)
    {
        try
        {
            var asm = typeof(Main).Assembly;
            int n = 0;
            foreach (var (res, name) in new[] { ("RustBuild.RustBuildHelper.cs", "RustBuildHelper.cs"), ("RustBuild.RustBuildHelper.README.md", "RustBuildHelper_README.md") })
            {
                using var s = asm.GetManifestResourceStream(res);
                if (s == null) continue;
                using var f = System.IO.File.Create(System.IO.Path.Combine(dir, name));
                s.CopyTo(f); n++;
            }
            string r = n == 2 ? $"Saved RustBuildHelper.cs and RustBuildHelper_README.md to {dir}. Put RustBuildHelper.cs in the server's oxide/plugins folder." : "The plugin is missing from this build.";
            GD.Print("[mapext] " + r);
            return r;
        }
        catch (System.Exception ex) { return "Could not save the plugin: " + ex.Message; }
    }
    AcceptDialog _notice;   // two notices in a row share one window
    void ShowNotice(string title, string text)
    {
        if (_notice != null && IsInstanceValid(_notice) && !_notice.IsQueuedForDeletion() && _notice.Visible)
        {
            if (_notice.Title == title) _notice.DialogText += "\n\n" + text; else _notice.DialogText += $"\n\n{title}\n{text}";
            _notice.PopupCentered();
            return;
        }
        var d = _notice = new AcceptDialog { Title = title, DialogText = text };
        AddChild(d); d.Confirmed += d.QueueFree; d.Canceled += d.QueueFree;
        d.PopupCentered();
    }
}
