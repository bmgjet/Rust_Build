using Godot;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Terrain Tool extras:
//   • Flatten: optional fixed target height (spin box); Ctrl+click samples the terrain height under the cursor,
//     Alt+click only samples it (EditGroupTransforms.cs; no terrain change), "Sea level" sets 0 m. Without a fixed height it flattens to the height where the stroke began.
//   • MeshStamp: one stamp per click (it used to pile up every frame while the button was held), and a
//     "PNG image" shape — a grayscale heightmap stamp loaded with a file dialog (white = full stamp height,
//     black = none), scaled to the brush size, rotated by the brush rotation, optional edge fade.
public partial class Main
{
    bool _flattenFixed; float _flattenHeight = 10f;
    float[] _stampImg; int _stampImgW, _stampImgH; string _stampImgPath; bool _stampImgOn, _stampFade = true;

    VBoxContainer _terrainToolExtrasFlatten, _terrainToolExtrasStamp;
    CheckBox _terrainToolExtrasFlatFixed, _terrainToolExtrasStampSub, _terrainToolExtrasStampFade;
    SpinBox _terrainToolExtrasFlatH, _terrainToolExtrasStampH;
    OptionButton _terrainToolExtrasStampShape;
    Label _terrainToolExtrasStampFile;
    FileDialog _stampPngDlg;

    // SculptAtScreen hook: target height of a flatten stroke
    float FlattenStartHeight(float hitY)
    {
        if (_sculptOp != 1) return hitY;
        if (Input.IsKeyPressed(Key.Ctrl))
        {
            _flattenHeight = Mathf.Snapped(hitY, 0.01f); _flattenFixed = true; SyncTerrainTools3();
            if (_status != null) _status.Text = $"flatten height set to {_flattenHeight:F2} m";
            return _flattenHeight;
        }
        return _flattenFixed ? _flattenHeight : hitY;
    }

    void BuildTerrainTools3Section(VBoxContainer box)
    {
        // Flatten
        _terrainToolExtrasFlatten = new VBoxContainer();
        _terrainToolExtrasFlatten.AddChild(Header("FLATTEN"));
        var fr = new HBoxContainer();
        _terrainToolExtrasFlatFixed = new CheckBox { Text = "Flatten to height", ButtonPressed = _flattenFixed, FocusMode = Control.FocusModeEnum.None, TooltipText = "Flatten toward this height instead of the height where the stroke started" };
        _terrainToolExtrasFlatFixed.Toggled += on => _flattenFixed = on;
        _terrainToolExtrasFlatH = new SpinBox { MinValue = -500, MaxValue = 500, Step = 0.01, Value = _flattenHeight, Suffix = "m", CustomMinimumSize = new Vector2(110, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _terrainToolExtrasFlatH.ValueChanged += v => { if (_panelSync) return; _flattenHeight = (float)v; _flattenFixed = true; _terrainToolExtrasFlatFixed.SetPressedNoSignal(true); };
        fr.AddChild(_terrainToolExtrasFlatFixed); fr.AddChild(_terrainToolExtrasFlatH); EditGroupTransformsSeaLevelButton(fr);   // EditGroupTransforms.cs
        _terrainToolExtrasFlatten.AddChild(fr);
        var fh = new Label { Text = "Alt+click samples the terrain height (nothing is changed). Ctrl+click samples it and starts flattening.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        fh.AddThemeColorOverride("font_color", new Color(0.7f, 0.72f, 0.76f));
        _terrainToolExtrasFlatten.AddChild(fh);
        box.AddChild(_terrainToolExtrasFlatten);

        // MeshStamp
        _terrainToolExtrasStamp = new VBoxContainer();
        _terrainToolExtrasStamp.AddChild(Header("STAMP"));
        var sr = new HBoxContainer();
        sr.AddChild(new Label { Text = "Shape", CustomMinimumSize = new Vector2(64, 0) });
        _terrainToolExtrasStampShape = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        foreach (var n in StampShapeNames) _terrainToolExtrasStampShape.AddItem(n);
        _terrainToolExtrasStampShape.AddItem("PNG image…");
        _terrainToolExtrasStampShape.ItemSelected += i =>
        {
            if (i >= StampShapeNames.Length) { _stampImgOn = true; if (_stampImg == null) OpenStampPngDialog(); }
            else { _stampImgOn = false; _stampShape = (int)i; }
            SyncTerrainTools3();
        };
        sr.AddChild(_terrainToolExtrasStampShape);
        _terrainToolExtrasStamp.AddChild(sr);
        var pr = new HBoxContainer();
        var load = new Button { Text = "Load PNG…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Grayscale heightmap stamp: white = full stamp height, black = unchanged" };
        load.Pressed += OpenStampPngDialog;
        _terrainToolExtrasStampFile = new Label { Text = "(no image)", ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        pr.AddChild(load); pr.AddChild(_terrainToolExtrasStampFile);
        _terrainToolExtrasStamp.AddChild(pr);
        var hr = new HBoxContainer();
        hr.AddChild(new Label { Text = "Height", CustomMinimumSize = new Vector2(64, 0) });
        _terrainToolExtrasStampH = new SpinBox { MinValue = 0.5, MaxValue = 500, Step = 0.5, Value = _stampHeight, Suffix = "m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _terrainToolExtrasStampH.ValueChanged += v => { if (!_panelSync) _stampHeight = (float)v; };
        hr.AddChild(_terrainToolExtrasStampH);
        _terrainToolExtrasStamp.AddChild(hr);
        var cr = new HBoxContainer();
        _terrainToolExtrasStampSub = new CheckBox { Text = "Subtract", ButtonPressed = _stampSubtract, FocusMode = Control.FocusModeEnum.None, TooltipText = "Carve the shape into the terrain instead of raising it" };
        _terrainToolExtrasStampSub.Toggled += on => _stampSubtract = on;
        _terrainToolExtrasStampFade = new CheckBox { Text = "Fade edges", ButtonPressed = _stampFade, FocusMode = Control.FocusModeEnum.None, TooltipText = "Blend the outer 10 % of a PNG stamp into the terrain" };
        _terrainToolExtrasStampFade.Toggled += on => _stampFade = on;
        cr.AddChild(_terrainToolExtrasStampSub); cr.AddChild(_terrainToolExtrasStampFade);
        _terrainToolExtrasStamp.AddChild(cr);
        var sh = new Label { Text = "Click to stamp once. Size and rotation come from the brush options; opacity scales the height.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        sh.AddThemeColorOverride("font_color", new Color(0.7f, 0.72f, 0.76f));
        _terrainToolExtrasStamp.AddChild(sh);
        MeshStampUi(_terrainToolExtrasStamp);   // MeshStamp.cs: models / prefabs, recent stamps
        box.AddChild(_terrainToolExtrasStamp);
    }

    void SyncTerrainTools3()
    {
        if (_terrainToolExtrasFlatten == null) return;
        bool was = _panelSync; _panelSync = true;
        _terrainToolExtrasFlatten.Visible = _sculptOp == 1;
        _terrainToolExtrasFlatFixed.SetPressedNoSignal(_flattenFixed);
        _terrainToolExtrasFlatH.Value = _flattenHeight;
        _terrainToolExtrasStamp.Visible = _sculptOp == 15;
        _terrainToolExtrasStampShape.Selected = _stampImgOn ? StampShapeNames.Length : Mathf.Clamp(_stampShape, 0, StampShapeNames.Length - 1);
        _terrainToolExtrasStampH.Value = _stampHeight;
        _terrainToolExtrasStampSub.SetPressedNoSignal(_stampSubtract);
        _terrainToolExtrasStampFade.SetPressedNoSignal(_stampFade);
        _terrainToolExtrasStampFile.Text = _stampImgPath != null ? $"{System.IO.Path.GetFileName(_stampImgPath)} ({_stampImgW}×{_stampImgH})" : "(no image)";
        _terrainToolExtrasStampFile.GetParent<Control>().Visible = _stampImgOn;
        _terrainToolExtrasStampFade.Visible = _stampImgOn;
        _panelSync = was;
        MeshStampSync();   // MeshStamp.cs
    }

    void OpenStampPngDialog()
    {
        if (_stampPngDlg == null)
        {
            _stampPngDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Stamp heightmap (PNG)", OkButtonText = "Load" };
            _stampPngDlg.AddFilter("*.png, *.jpg, *.jpeg", "PNG / JPG heightmap");
            _stampPngDlg.FileSelected += f => { _stampPngDlg.Hide(); string err = LoadStampPng(f); if (err != null && _status != null) _status.Text = err; };
            AddChild(_stampPngDlg);
        }
        _stampPngDlg.PopupCenteredRatio(0.7f);
    }

    // grayscale PNG → 0..1 floats (luminance; alpha multiplies, so transparent pixels stamp nothing)
    public string LoadStampPng(string path)
    {
        var img = Image.LoadFromFile(path);
        if (img == null || img.GetWidth() < 2 || img.GetHeight() < 2) return "stamp: could not load " + path;
        img.Convert(Image.Format.Rgba8);
        int w = img.GetWidth(), h = img.GetHeight();
        var d = img.GetData();
        var f = new float[w * h];
        for (int p = 0; p < w * h; p++)
        {
            int o = p * 4;
            f[p] = (0.299f * d[o] + 0.587f * d[o + 1] + 0.114f * d[o + 2]) / 255f * (d[o + 3] / 255f);
        }
        _stampImg = f; _stampImgW = w; _stampImgH = h; _stampImgPath = path; _stampImgOn = true;
        SyncTerrainTools3();
        string s = $"stamp: loaded {System.IO.Path.GetFileName(path)} ({w}×{h})";
        GD.Print("[stamp] " + s);
        if (_status != null) _status.Text = s;
        return null;
    }

    float StampImgSample(float u, float v)   // u,v in 0..1, bilinear
    {
        float x = u * (_stampImgW - 1), y = v * (_stampImgH - 1);
        int x0 = System.Math.Clamp((int)x, 0, _stampImgW - 1), y0 = System.Math.Clamp((int)y, 0, _stampImgH - 1);
        int x1 = System.Math.Min(x0 + 1, _stampImgW - 1), y1 = System.Math.Min(y0 + 1, _stampImgH - 1);
        float fx = x - x0, fy = y - y0;
        float a = Mathf.Lerp(_stampImg[y0 * _stampImgW + x0], _stampImg[y0 * _stampImgW + x1], fx);
        float b = Mathf.Lerp(_stampImg[y1 * _stampImgW + x0], _stampImg[y1 * _stampImgW + x1], fx);
        return Mathf.Lerp(a, b, fy);
    }

    // SculptAt hook (op15 with a PNG): square stamp of side 2·radius centred on the brush, image top = north (−Z).
    void StampImageAt(int ci, int cj, float rSamples)
    {
        MeshStampUsed();   // MeshStamp.cs: recent stamps
        int res = _heightRes;
        int r = (int)System.Math.Ceiling(rSamples * 1.4143f);   // rotated square corners
        float a = Mathf.DegToRad(_brushRotation), ca = Mathf.Cos(a), sa = Mathf.Sin(a);
        float amp = _stampHeight * System.Math.Clamp(_sculptStrength / 100f, 0.02f, 1f) * (_stampSubtract ? -1f : 1f);
        for (int i = ci - r; i <= ci + r; i++)
        {
            if (i < 0 || i >= res) continue;
            for (int j = cj - r; j <= cj + r; j++)
            {
                if (j < 0 || j >= res) continue;
                float dx = j - cj, dz = i - ci;
                float lx = (dx * ca + dz * sa) / rSamples, lz = (-dx * sa + dz * ca) / rSamples;   // stamp-local, rotated by the brush rotation
                if (lx < -1f || lx > 1f || lz < -1f || lz > 1f) continue;
                float u = (lx + 1f) * 0.5f, v = (lz + 1f) * 0.5f;
                float val = StampImgSample(u, v);
                if (_stampFade) val *= Mathf.SmoothStep(0f, 1f, Mathf.Min(Mathf.Min(u, 1f - u), Mathf.Min(v, 1f - v)) / 0.1f);
                if (val <= 1e-4f) continue;
                int idx = i * res + j;
                if (_sculptTouched != null && !_sculptTouched.ContainsKey(idx)) _sculptTouched[idx] = _heightRaw[idx];
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH + val * amp;
                cur = System.Math.Clamp(cur, YOff, YOff + MaxH);
                _heightRaw[idx] = (short)System.Math.Clamp((cur - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            }
        }
        RecomputeDecimated();
        int sc = Step * Chunk;
        int jmin = System.Math.Max(0, (cj - r - 3 * Step) / sc), jmax = System.Math.Min(_chunksX - 1, (cj + r + 3 * Step) / sc);
        int imin = System.Math.Max(0, (ci - r - 3 * Step) / sc), imax = System.Math.Min(_chunksX - 1, (ci + r + 3 * Step) / sc);
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }

}
