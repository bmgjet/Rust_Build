using Godot;
using System;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// fix36: height map import.
//  • Load Height Map goes straight to Import Heightmap (its own preview window asked about the same file first); while that
//    flow runs the window shows a Map size row; a changed size re-creates the blank map when Import is pressed.
//  • Mode "As is (no processing)": the file's values straight to height (0 … max = −500 … +500 m, the game's own heightmap
//    scale; float TIFF heights are metres), no levels, coast, ocean cuts, smoothing, invert or 8-bit de-quantizing. Only an
//    unavoidable resize when the file is not the map's heightmap size (2049 px below 8192 m maps), which the window says.
//  • "Then set up the terrain": after Import (File ▸ Import too) the Set Up the Terrain window opens (TerrainSetup.cs).
public partial class Main
{
    float[] _hmExactSrc;    // set by HmLoadSource: the file's values before 8-bit de-quantizing / float TIFF stretching
    float[] _hmiSrcExact;
    CheckBox _hmiInvert, _hmiSetup;
    Control _hmiSizeRow; Func<int> _hmiSizeGet; SpinBox _hmiSizeSpin;
    bool _hmiFlow, _hmiResizing; int _hmiCommits, _heightMapImportFixesSeenCommits;

    int _hmiSrcLevels;
    float[] HmiSrcFor(HmSettings s) { TopographicHeightMapsTopoSync(); s.Levels = _hmiSrcLevels; return s.Mode == 2 && _hmiSrcExact != null ? _hmiSrcExact : _hmiSrc; }

    // The source arrays hold 0…255 floats; snapping back to the file's own integer levels first makes As is bit-exact
    // (16-bit v → round(v / 65535 · 32766), packed exports byte-exact).
    static int HeightMapImportChecksLevels(string kind)
    {
        if (kind == null || kind.Contains("colour") || kind.Contains("float")) return 0;
        if (kind.StartsWith("packed")) return 32766;
        if (kind.Contains("16-bit")) return 65535;
        if (kind.Contains("8-bit")) return 255;
        return 0;
    }

    static short HmiAsIsValue(float v, int levels)
    {
        double t = levels > 0 ? Math.Round(v * (double)levels / 255.0) / levels : v / 255.0;
        return (short)Math.Clamp(Math.Round(t * 32766.0), 0, 32766);
    }

    static short[] HmiAsIs(float[] src, int w, int h, int res, bool flipV, int levels)
    {
        var raw = new short[res * res];
        if (w == res && h == res)
        {
            for (int r = 0; r < res; r++)
            {
                int sr = flipV ? res - 1 - r : r;
                for (int c = 0; c < res; c++) raw[r * res + c] = HmiAsIsValue(src[sr * res + c], levels);
            }
            return raw;
        }
        var g = HmResample(src, w, h, res, flipV);   // resized values are between levels: no snapping
        for (int i = 0; i < raw.Length; i++) raw[i] = HmiAsIsValue(g[i], 0);
        return raw;
    }

    string HeightMapImportChecksHmNote(HmSettings s, int res)
    {
        if (s.Mode != 2) return "";
        if (_hmiSrcColour) return "\nA coloured picture is turned into heights by its colour scale first.";
        string scale = _hmiSrcKind != null && _hmiSrcKind.Contains("float") ? "Heights in metres as in the file." : "Lowest value = −500 m, highest = +500 m (the game's height range).";
        return _hmiSrcW == res && _hmiSrcH == res ? $"\nUsed exactly as it is: {res} × {res} px = the map's heightmap. {scale}"
            : $"\nThe file is {_hmiSrcW} × {_hmiSrcH} px and the map's heightmap {res} × {res}: it is resized, everything else is used as it is. {scale}";
    }

    Control HeightMapImportChecksHmSizeRow()
    {
        var r = new VBoxContainer { Visible = false };
        var row = new GridContainer { Columns = 2, TooltipText = "Size of the new map in metres; the height map is stretched over it. A different size makes a new blank map of that size when you press Import." };   // not an HBox: the picker would move its warning out of the row while the window is built
        row.AddChild(new Label { Text = "Map size", CustomMinimumSize = new Vector2(140, 0) });
        var picker = MakeMapSizePicker(3000, out _hmiSizeGet, 110f); picker.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(picker);
        r.AddChild(row);
        _hmiSizeSpin = picker.FindChildren("*", "SpinBox", true, false).Count > 0 ? (SpinBox)picker.FindChildren("*", "SpinBox", true, false)[0] : null;
        _hmiSizeRow = r;
        return r;
    }

    CheckBox HeightMapImportChecksHmSetupCheck()
    {
        _hmiSetup = new CheckBox { Text = "Then set up the terrain", ButtonPressed = true, TooltipText = "After Import, open Set Up the Terrain: topology, biomes and ground textures from the new heights (nothing changes until you press Run there)" };
        return _hmiSetup;
    }

    void HeightMapImportChecksHmSyncUi()
    {
        if (_hmiInvert != null) _hmiInvert.Visible = _hmi.Mode != 2;
        if (_hmiTopoBox != null) { _hmiTopoBox.Visible = _hmiTopoRgb != null; if (_hmiTopoBox.Visible) TopographicHeightMapsTopoStats(); }
        HeightMapImportChecksHmSyncFlow();
    }

    void HeightMapImportChecksHmSyncFlow()
    {
        if (_hmiSizeRow == null) return;
        bool shown = _hmiSizeRow.Visible;
        _hmiSizeRow.Visible = _hmiFlow;
        if (_hmiSetup != null) _hmiSetup.Visible = !_hmiFlow;   // Load Height Map always continues with the setup
        // hmsize38: only when the flow starts (the window opens) — HmiSyncUi also runs on Mode / Defaults, which reset a size
        // the user had already chosen to the blank map's size, so Import kept the old size
        if (_hmiFlow && !shown && _hmiSizeSpin != null && !_hmiResizing && _heightSize > 0) _hmiSizeSpin.Value = _heightSize;
    }

    // Import pressed during Load Height Map with another map size: blank map of that size, same file and settings, then import.
    async Task<bool> HeightMapImportChecksHmFlowResize()
    {
        if (!_hmiFlow || _hmiSizeGet == null) return true;
        int size = ClampMapSize(_hmiSizeGet());   // MapSizeLimit.cs
        if (size == _heightSize) return true;
        _hmiResizing = true;
        try
        {
            var s = _hmi.Clone(); string path = _hmiPath;
            bool auto = _hmiAutoTex?.ButtonPressed == true, live = _hmiLive?.ButtonPressed == true;
            HmiClose(false);
            if (!await StartScreenBlank(size, 0f, "Creating the map for the height map…")) return false;
            OpenHeightmapImportWindow(path);
            if (_hmiWin == null || !_hmiWin.Visible) return false;
            HmiCopy(s, _hmi); HmiSyncUi();
            _hmiGen++;   // the preview started on reopening used the file's default settings: never commit its result
            if (_hmiAutoTex != null) _hmiAutoTex.ButtonPressed = auto;
            if (_hmiLive != null) _hmiLive.SetPressedNoSignal(live);
            _hmiResult = null;
            GD.Print($"[heightmap] map re-created at {size} m for the import");
            return true;
        }
        finally { _hmiResizing = false; if (_hmiSizeSpin != null) _hmiSizeSpin.Value = _heightSize; }
    }

    void HeightMapImportChecksHmAfterImport()
    {
        bool imported = _hmiCommits > _heightMapImportFixesSeenCommits; _heightMapImportFixesSeenCommits = _hmiCommits;
        if (!imported || _hmiFlow || _hmiSetup == null || !_hmiSetup.ButtonPressed) return;
        TerrainSetupWizShow();
    }

    // ---- verifier: DebugFixHm(file or "") → as-is exactness (2049 16-bit PNG, 8-bit PNG, float TIFF), File ▸ Import + setup,
    // and the start-screen flow with a map size change. Poll HeightMapImportFixesHmResult().
    string _heightMapImportFixesHmRes = "";
    public string HeightMapImportChecksHmResult() => _heightMapImportFixesHmRes;

    async Task HeightMapImportChecksHmRun(string mode)
    {
        string R(string s) { _heightMapImportFixesHmRes = s; GD.Print("[heightimport] " + s); return s; }
        try
        {
            if (_heightRaw == null) { R("FAIL no map"); return; }
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fix36hm"); System.IO.Directory.CreateDirectory(dir);
            int res = _heightRes; var parts = new System.Collections.Generic.List<string>(); bool ok = true;
            // 1) 16-bit PNG at the heightmap size: every texel exact
            var px = new ushort[res * res]; var rnd = new Random(36);
            for (int r = 0; r < res; r++) for (int c = 0; c < res; c++) px[r * res + c] = (ushort)Math.Clamp(32768 + 20000 * Math.Sin(r * 0.01) * Math.Cos(c * 0.013) + rnd.Next(-40, 40), 0, 65535);
            string p16 = System.IO.Path.Combine(dir, "wc16.png"); HeightMapImportChecksWritePng16(p16, px, res);
            var exp = new short[res * res]; for (int i = 0; i < exp.Length; i++) exp[i] = (short)Math.Clamp(Math.Round(px[i] / 65535.0 * 32766.0), 0, 32766);
            var before = (short[])_heightRaw.Clone(); int u0 = _undoTop;
            OpenHeightmapImportWindow(p16); _hmi.Mode = 2; _hmi.FlipV = false; HmiSyncUi(); HmiMarkDirty(0);
            await HeightMapImportChecksUntil(() => _hmiResult != null && !_hmiRunning, 600);
            string info = _hmiInfo?.Text ?? "";
            HmiCommitUi();
            await HeightMapImportChecksUntil(() => !_hmiWin.Visible && !BusyActive, 600);
            int diff = 0; for (int i = 0; i < exp.Length; i++) if (exp[i] != _heightRaw[i]) diff++;
            bool setup = _terrainSetupWiz != null && _terrainSetupWiz.Visible;
            if (_terrainSetupWiz != null) _terrainSetupWiz.Visible = false;
            parts.Add($"png16 diff={diff} setup={setup} note='{info.Replace('\n', ' ')}'"); ok &= diff == 0 && setup && info.Contains("exactly");
            while (_undoTop > u0) Undo();
            bool undo = before.AsSpan().SequenceEqual(_heightRaw); parts.Add($"undo={undo}"); ok &= undo;
            // 2) 8-bit PNG, as is = no de-quantizing; island mode still de-quantizes
            var img = Image.CreateEmpty(res, res, false, Image.Format.L8);
            for (int r = 0; r < res; r++) for (int c = 0; c < res; c++) img.SetPixel(c, r, new Color((r / 8) % 256 / 255f, 0, 0));
            string p8 = System.IO.Path.Combine(dir, "g8.png"); img.SavePng(p8);
            HmiLoadSource(p8);
            var st = new HmSettings { Mode = 2 };
            var a8 = HmiConvert(HmiSrcFor(st), _hmiSrcW, _hmiSrcH, res, st, null);
            int d8 = 0; for (int r = 0; r < res; r++) for (int c = 0; c < res; c++) if (a8[r * res + c] != (short)Math.Round((r / 8) % 256 / 255.0 * 32766.0)) d8++;
            bool deq = !_hmiSrc.AsSpan().SequenceEqual(_hmiSrcExact);
            parts.Add($"png8 diff={d8} dequantizedOtherModes={deq}"); ok &= d8 == 0 && deq;
            // 3) float TIFF in metres → metres
            string pt = System.IO.Path.Combine(dir, "m.tif"); int tn = 257; var mf = new float[tn * tn];
            for (int i = 0; i < mf.Length; i++) mf[i] = -40f + 0.5f * (i % tn) + 0.25f * (i / tn);
            HeightMapImportChecksWriteTiffF(pt, mf, tn);
            HmiLoadSource(pt);
            var at = HmiConvert(HmiSrcFor(st), _hmiSrcW, _hmiSrcH, tn, st, null);
            double worst = 0; for (int i = 0; i < at.Length; i++) worst = Math.Max(worst, Math.Abs(at[i] / 32766.0 * 1000.0 - 500.0 - mf[i]));
            parts.Add($"tiff worst={worst:F3} m"); ok &= worst < 0.04;
            // 3b) topographic colour picture: known heights back within tolerance; preset change recomputes in the window
            string topo = TopographicHeightMapsTopoCheck(dir, out bool tok);
            var t0 = (float[])_hmiSrc.Clone();
            _hmiTopoPreset.Selected = 1; _hmTopo.Scale = TopoColours(TopoPresets[1].cols); TopographicHeightMapsTopoChanged(true);
            await BlobPathDrawingFrames(2);
            bool re = await HeightMapImportChecksUntil(() => !_hmiTopoDirty && !_hmiRunning && !_hmiDirty && _hmiResult != null, 900);
            bool changed = !t0.AsSpan().SequenceEqual(_hmiSrc) && _hmiTopoList.GetChildCount() == TopoPresets[1].cols.Length;
            _hmiTopoPreset.Selected = 0; _hmTopo.Scale = TopoColours(TopoPresets[0].cols); TopographicHeightMapsTopoRows();
            HmiFinish(false);
            parts.Add($"{topo} presetRecompute={re && changed}"); ok &= tok && re && changed;
            // 4) start screen flow: picks → blank map → Import window directly (no other dialog), size change → re-created, → setup
            if (mode == "flow")
            {
                _startHeightMapHmSizeForce = 1000;
                try
                {
                    StartHeightMapHmPicked(p16);
                    bool win = await HeightMapImportChecksUntil(() => _hmiWin != null && _hmiWin.Visible && _heightSize == 1000 && _hmiFlow, 1200);
                    bool oldDlg = _startScreenTop?.GetNodeOrNull<Control>("S35Hm") != null;
                    bool sizeRow = _hmiSizeRow?.Visible == true;
                    _hmi.Mode = 2; HmiSyncUi();
                    _hmiSizeSpin.Value = 1500;
                    HmiCommitUi();
                    bool wiz = await HeightMapImportChecksUntil(() => _terrainSetupWiz != null && _terrainSetupWiz.Visible, 2400);
                    int fd = 0; for (int i = 0; i < exp.Length; i++) if (exp[i] != _heightRaw[i]) fd++;
                    parts.Add($"flow window={win} oldDialog={oldDlg} sizeRow={sizeRow} size={_heightSize} diff={fd} setup={wiz} flowOff={!_hmiFlow}");
                    ok &= win && !oldDlg && sizeRow && _heightSize == 1500 && fd == 0 && wiz && !_hmiFlow;
                }
                finally { _startHeightMapHmSizeForce = 0; }
            }
            R($"{(ok ? "ok" : "FAIL")} " + string.Join(" | ", parts));
        }
        catch (Exception e) { R("FAIL " + e); }
    }

    async Task<bool> HeightMapImportChecksUntil(Func<bool> f, int frames)
    {
        for (int i = 0; i < frames; i++) { if (f()) return true; await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
        return f();
    }

    static void HeightMapImportChecksWritePng16(string path, ushort[] px, int n)
    {
        var raw = new System.IO.MemoryStream();
        for (int r = 0; r < n; r++) { raw.WriteByte(0); for (int c = 0; c < n; c++) { ushort v = px[r * n + c]; raw.WriteByte((byte)(v >> 8)); raw.WriteByte((byte)v); } }
        var z = new System.IO.MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Fastest, true)) { raw.Position = 0; raw.CopyTo(zs); }
        using var f = System.IO.File.Create(path);
        f.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length); f.Write(len);
            var td = new byte[4 + data.Length]; System.Text.Encoding.ASCII.GetBytes(type).CopyTo(td, 0); data.CopyTo(td, 4); f.Write(td);
            var crc = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, HeightMapImportChecksCrc(td)); f.Write(crc);
        }
        var ihdr = new byte[13]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, n); System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), n); ihdr[8] = 16; ihdr[9] = 0;
        Chunk("IHDR", ihdr); Chunk("IDAT", z.ToArray()); Chunk("IEND", Array.Empty<byte>());
    }

    static uint HeightMapImportChecksCrc(byte[] d)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in d) { c ^= b; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; }
        return c ^ 0xFFFFFFFF;
    }

    static void HeightMapImportChecksWriteTiffF(string path, float[] v, int n)
    {
        using var f = new System.IO.BinaryWriter(System.IO.File.Create(path));
        int data = 8, ifd = data + v.Length * 4;
        f.Write((byte)'I'); f.Write((byte)'I'); f.Write((ushort)42); f.Write(ifd);
        foreach (var x in v) f.Write(x);
        var tags = new (ushort tag, ushort type, int val)[] { (256, 4, n), (257, 4, n), (258, 3, 32), (259, 3, 1), (262, 3, 1), (273, 4, data), (277, 3, 1), (278, 4, n), (279, 4, v.Length * 4), (339, 3, 3) };
        f.Write((ushort)tags.Length);
        foreach (var t in tags) { f.Write(t.tag); f.Write(t.type); f.Write(1); if (t.type == 3) { f.Write((ushort)t.val); f.Write((ushort)0); } else f.Write(t.val); }
        f.Write(0);
    }
}
