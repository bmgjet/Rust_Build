using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Texture check: one PC (Ryzen laptop with an RTX 5080 next to the built-in Radeon) drew the terrain in stripes and the
// ground / road textures as noise while every model looked right, on every graphics setting. Models use the game's
// block-compressed textures; the terrain's control maps and ground textures are plain RGBA pictures the editor uploads
// itself, so on that PC plain texture uploads reach the graphics card damaged with the rendering driver in use. No
// setting changes how they are uploaded, only the rendering driver does. The editor now checks this itself:
//  • at every start (about 0.3 s, a few frames in): a burst of known pictures the size of the terrain's (2048² RGBA,
//    1024² with mipmaps, 2048² grey) is uploaded, read back from the graphics card and compared byte for byte, and one of
//    them is drawn 1:1 into an off-screen view and compared;
//  • after every map load: the terrain's own control maps and ground textures are read back and compared with what was
//    uploaded (the upload burst of a real load).
// Damaged = that rendering driver is marked as drawing textures wrong on this PC (kept across starts, unlike a crash it is
// never "confirmed working" again) and the editor restarts itself with the next one (Vulkan → Direct3D 12 → OpenGL),
// opening the same map again; the new start is checked the same way. When every driver fails, the terrain is uploaded
// once more and the user is told. Everything is written to rustbuild_gfx_report.txt next to the exe (one file to send).
// Exported builds only read back from the graphics card (the Godot editor binary answers from a copy in memory), so in an
// editor run only the drawn check is real. DebugTexCheck("run" | "terrain" | "fail" | "state").
public partial class Main
{
    const string TexCheckReopenEnv = "RUSTBUILD_REOPEN", TexCheckHopsEnv = "RUSTBUILD_TEXCHECK_HOPS";
    readonly ulong[] _texCheckLayerHash = new ulong[8];
    readonly ImageTexture[] _texCheckLayerTex = new ImageTexture[8];
    readonly int[] _texCheckLayerSize = new int[8];
    string _texCheckBoot = "not run", _texCheckTerrain = "not run";
    bool _texCheckBusy, _texCheckForceFail, _texCheckTold;

    static string TexCheckReportPath => System.IO.Path.Combine(ExeDir, "rustbuild_gfx_report.txt");

    static ulong TexCheckHash(ReadOnlySpan<byte> d)
    {
        ulong h = 14695981039346656037UL;
        foreach (byte b in d) { h ^= b; h *= 1099511628211UL; }
        return h;
    }

    // every byte different from its neighbours and from the same place in the next picture (a shifted, repeated or stale
    // block cannot pass); alpha 255 when opaque
    static byte[] TexCheckPattern(int w, int h, int bpp, uint seed, bool opaque)
    {
        var d = new byte[w * h * bpp];
        uint s = seed * 2654435761u + 12345u;
        for (int i = 0; i < d.Length; i++)
        {
            s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            d[i] = (byte)(s >> 11);
        }
        if (opaque && bpp == 4) for (int i = 3; i < d.Length; i += 4) d[i] = 255;
        return d;
    }

    // rows that differ (tol: allowed difference per byte), the first one, and how many bytes differ
    static (int rows, int first, long bytes) TexCheckCompare(byte[] want, byte[] got, int w, int h, int bpp, int tol = 0)
    {
        if (got == null || got.Length < w * h * bpp) return (h, 0, (long)w * h * bpp);
        int rows = 0, first = -1; long bytes = 0; int stride = w * bpp;
        for (int y = 0; y < h; y++)
        {
            int o = y * stride; bool bad = false;
            if (tol == 0 && want.AsSpan(o, stride).SequenceEqual(got.AsSpan(o, stride))) continue;
            for (int x = 0; x < stride; x++)
                if (Math.Abs(want[o + x] - got[o + x]) > tol) { bytes++; bad = true; }
            if (bad) { rows++; if (first < 0) first = y; }
        }
        return (rows, first, bytes);
    }

    // mip 0 of a texture as the graphics card holds it (null: could not be read)
    static byte[] TexCheckRead(Texture2D t, Image.Format fmt)
    {
        try
        {
            var img = t?.GetImage();
            if (img == null || img.IsEmpty()) return null;
            if (img.IsCompressed()) img.Decompress();
            if (img.GetFormat() != fmt) img.Convert(fmt);
            return img.GetData();
        }
        catch (Exception e) { GD.Print("[texcheck] read back failed: " + e.Message); return null; }
    }

    string TexCheckSystem()
    {
        string drv = RenderingServer.GetCurrentRenderingDriverName(), name = "", vendor = "", api = "", info = "";
        try { name = RenderingServer.GetVideoAdapterName(); vendor = RenderingServer.GetVideoAdapterVendor(); api = RenderingServer.GetVideoAdapterApiVersion(); } catch { }
        try { info = string.Join(" ", OS.GetVideoAdapterDriverInfo()); } catch { }
        return $"driver {DrvName(DrvNorm(drv))}, card \"{name}\" ({vendor}), API {api}, driver files {info}, detected \"{_gfxDetected}\", {System.Environment.ProcessorCount} CPU threads, {MemTotalGb():0} GB RAM, Rust Build {AppVersion}";
    }

    void TexCheckReport(string line)
    {
        GD.Print("[texcheck] " + line);
        try { System.IO.File.AppendAllText(TexCheckReportPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\n"); } catch { }
    }

    async Task TexCheckFrames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }

    // The burst of known pictures. ok = every one came back as it was sent.
    async Task<(bool ok, string info)> TexCheckSynthetic()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var specs = new (int size, int bpp, bool mips)[] { (2048, 4, false), (2048, 4, false), (2048, 4, false), (1024, 4, true), (1024, 4, true), (1024, 4, true), (2048, 1, false) };
        var want = new byte[specs.Length][]; var tex = new ImageTexture[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            var (size, bpp, mips) = specs[i];
            want[i] = TexCheckPattern(size, size, bpp, (uint)(i + 1), true);
            var img = Image.CreateFromData(size, size, false, bpp == 4 ? Image.Format.Rgba8 : Image.Format.L8, want[i]);
            if (mips) img.GenerateMipmaps();
            tex[i] = ImageTexture.CreateFromImage(img);
        }
        // one of them drawn 1:1 (what a shader samples), off screen
        var vp = new SubViewport { Size = new Vector2I(1024, 1024), RenderTargetUpdateMode = SubViewport.UpdateMode.Always, Disable3D = true, TransparentBg = false, Msaa2D = Viewport.Msaa.Disabled };
        var rect = new TextureRect { Texture = tex[3], TextureFilter = CanvasItem.TextureFilterEnum.Nearest, StretchMode = TextureRect.StretchModeEnum.Keep, Position = Vector2.Zero, Size = new Vector2(1024, 1024) };
        vp.AddChild(rect); AddChild(vp);
        int drawn0 = Engine.GetFramesDrawn();
        await TexCheckFrames(4);
        bool wasDrawn = Engine.GetFramesDrawn() - drawn0 >= 2;   // a minimized window draws nothing: the off-screen picture is then empty, not damaged
        var bad = new List<string>();
        for (int i = 0; i < specs.Length; i++)
        {
            var (size, bpp, mips) = specs[i];
            var got = TexCheckRead(tex[i], bpp == 4 ? Image.Format.Rgba8 : Image.Format.L8);
            var (rows, first, bytes) = TexCheckCompare(want[i], got, size, size, bpp);
            if (rows > 0) bad.Add($"picture {i + 1} ({size}² {(bpp == 4 ? "RGBA" : "grey")}{(mips ? " + mipmaps" : "")}): {rows} of {size} rows wrong from row {first}, {bytes} bytes{(got == null ? " (not readable)" : "")}");
        }
        byte[] drawn = null;
        try { var di = vp.GetTexture().GetImage(); if (di != null) { if (di.GetFormat() != Image.Format.Rgba8) di.Convert(Image.Format.Rgba8); drawn = di.GetData(); } } catch (Exception e) { GD.Print("[texcheck] drawn check: " + e.Message); }
        if (wasDrawn && drawn != null && drawn.Length == 1024 * 1024 * 4)
        {
            for (int i = 3; i < drawn.Length; i += 4) drawn[i] = 255;
            var (rows, first, bytes) = TexCheckCompare(want[3], drawn, 1024, 1024, 4, 3);
            if (rows > 0) bad.Add($"drawn picture: {rows} of 1024 rows wrong from row {first}, {bytes} bytes");
        }
        vp.QueueFree();
        foreach (var t in tex) t?.Dispose();   // about 70 MB of video memory, not left to the collector
        if (_texCheckForceFail) bad.Add("forced (verifier)");
        string info = bad.Count == 0 ? $"ok: {specs.Length} pictures read back and 1 drawn, all exact ({sw.ElapsedMilliseconds} ms)" : "DAMAGED: " + string.Join("; ", bad);
        return (bad.Count == 0, info);
    }

    // Hook (_Ready, before ReadyAsync): the check a few frames into the start.
    async Task TexCheckBootAsync()
    {
        if (IsAndroid || Cli.Active || DisplayServer.GetName() == "headless") return;
        try
        {
            await TexCheckFrames(3);
            var (ok, info) = await TexCheckSynthetic();
            _texCheckBoot = info;
            TexCheckReport($"start: {info} | {TexCheckSystem()}");
            if (!ok) TexCheckFailed("the start check", null);
        }
        catch (Exception e) { GD.Print("[texcheck] start check skipped: " + e.Message); }
    }

    // BuildTerrainSplatMaterial hook: what was uploaded for ground layer j.
    void TexCheckNoteLayer(int j, ImageTexture t, byte[] mip0, int sz)
    {
        _texCheckLayerTex[j] = t; _texCheckLayerSize[j] = sz;
        _texCheckLayerHash[j] = TexCheckHash(mip0.AsSpan(0, Math.Min(mip0.Length, sz * sz * 4)));
    }

    // The terrain's own textures against what was uploaded. null = all as sent, else what is wrong.
    string TexCheckTerrainNow()
    {
        if (_terrainSplatMat == null) return null;
        var bad = new List<string>();
        void Cmp(string name, Texture2D t, byte[] want, int res, int bpp)
        {
            if (t == null || want == null || want.Length != res * res * bpp) return;
            var (rows, first, bytes) = TexCheckCompare(want, TexCheckRead(t, bpp == 4 ? Image.Format.Rgba8 : Image.Format.L8), res, res, bpp);
            if (rows > 0) bad.Add($"{name} ({res}²): {rows} rows wrong from row {first}, {bytes} bytes");
        }
        Cmp("control map 1", _splatTex0, _shSplat0, _splatRes, 4);
        Cmp("control map 2", _splatTex1, _shSplat1, _splatRes, 4);
        Cmp("biome map", _biomeTex, _shBiome, _biomeRes, 4);
        for (int j = 0; j < 8; j++)
        {
            var t = _texCheckLayerTex[j]; int sz = _texCheckLayerSize[j];
            if (t == null || !IsInstanceValid(t) || sz < 2) continue;
            var got = TexCheckRead(t, Image.Format.Rgba8);
            if (got == null || got.Length < sz * sz * 4) { bad.Add($"ground texture {j + 1} ({sz}²): not readable"); continue; }
            if (TexCheckHash(got.AsSpan(0, sz * sz * 4)) != _texCheckLayerHash[j]) bad.Add($"ground texture {j + 1} ({sz}²): differs");
        }
        if (_texCheckForceFail) bad.Add("forced (verifier)");
        return bad.Count == 0 ? null : string.Join("; ", bad);
    }

    // Hook (end of a map load).
    async void TexCheckAfterLoad()
    {
        if (_texCheckBusy || IsAndroid || Cli.Active || _terrainSplatMat == null) return;
        _texCheckBusy = true;
        try
        {
            await TexCheckFrames(12);
            if (MapLoading) await TexCheckFrames(60);
            string map = MapFile;
            string bad = TexCheckTerrainNow();
            _texCheckTerrain = bad == null ? "ok" : "DAMAGED: " + bad;
            if (bad == null) { GD.Print("[texcheck] terrain textures after the load: as uploaded"); return; }
            TexCheckReport($"terrain of {System.IO.Path.GetFileName(map ?? "")}: DAMAGED: {bad} | {TexCheckSystem()}");
            if (TexCheckFailed("the terrain of the loaded map", _undoStack.Count == 0 ? map : null)) return;
            // no other driver to go to: upload the terrain once more
            if (BuildTerrainSplatMaterial()) ApplyTerrainChunkMaterial();
            await TexCheckFrames(12);
            string again = TexCheckTerrainNow();
            _texCheckTerrain += again == null ? " — uploading it again fixed it" : " — still damaged after uploading it again: " + again;
            TexCheckReport("terrain uploaded again: " + (again == null ? "now as uploaded" : "still DAMAGED: " + again));
        }
        catch (Exception e) { GD.Print("[texcheck] terrain check skipped: " + e.Message); }
        finally { _texCheckBusy = false; }
    }

    // The driver in use draws textures wrong: mark it and restart with the next one (true = restarting now).
    bool TexCheckFailed(string where, string reopenMap)
    {
        string cur = _drvCur;
        var chain = DrvChain(DrvOs);
        int hops = int.TryParse(System.Environment.GetEnvironmentVariable(TexCheckHopsEnv), out var hv) ? hv : 0;
        if (!_drvActive || _drv == null)
        {
            TexCheckReport($"{DrvName(cur)} draws textures wrong ({where}); the rendering driver is not switched here ({(DrvEnabled ? "the driver was chosen on the command line" : "editor run")})");
            TexCheckTell($"Textures reach the graphics card damaged with the {DrvName(cur)} rendering driver. Start Rust Build without --rendering-driver so it can pick another one.");
            return false;
        }
        bool already = _drv.TexBad.Contains(cur);
        if (!already) _drv.TexBad.Add(cur);
        if (!_drv.Failed.Contains(cur)) _drv.Failed.Add(cur);
        string next = DrvNext(chain, cur, _drv.Failed);
        if (next == null || hops >= chain.Length || already && hops > 0)
        {
            DrvSave();
            TexCheckReport($"{DrvName(cur)} draws textures wrong ({where}) and no other rendering driver is left (wrong with: {string.Join(", ", _drv.TexBad.Select(DrvName))})");
            TexCheckTell($"Textures reach the graphics card damaged with every rendering driver on this PC ({string.Join(", ", _drv.TexBad.Select(DrvName))}). Please send the file rustbuild_gfx_report.txt (next to RustBuildEditor.exe) to the author.");
            return false;
        }
        _drv.Auto = $"{DrvName(next)} was chosen automatically: {DrvName(cur)} drew textures wrong on this PC ({DateTime.Now:yyyy-MM-dd}).";
        _drv.Notice = $"The {DrvName(cur)} rendering driver drew textures wrong on this PC (striped terrain, noise instead of ground and road textures), so Rust Build now uses {DrvName(next)}."
            + (next == "opengl3" ? " OpenGL works on almost every PC but is slower." : "")
            + "\n\nYou can change the driver in Preferences ▸ Graphics ▸ Rendering driver.";
        _drv.Phase = "clean"; _drv.Crashes = 0;
        DrvSave();
        try { var cf = new ConfigFile(); cf.Load(PrefsPath); cf.SetValue("gfx2", "driver", next); cf.Save(PrefsPath); } catch { }
        _gfx.Driver = next;
        string ow = DrvWriteOverride(next);
        TexCheckReport($"{DrvName(cur)} draws textures wrong ({where}): restarting with {DrvName(next)}{(reopenMap != null ? ", opening " + System.IO.Path.GetFileName(reopenMap) + " again" : "")}{(ow != null ? " — " + ow : "")}");
        if (ow != null) { TexCheckTell($"The {DrvName(cur)} rendering driver draws textures wrong on this PC, and the driver could not be switched ({ow}). Choose another one in Preferences ▸ Graphics ▸ Rendering driver."); return false; }
        System.Environment.SetEnvironmentVariable(TexCheckHopsEnv, (hops + 1).ToString());
        System.Environment.SetEnvironmentVariable(TexCheckReopenEnv, reopenMap ?? System.Environment.GetEnvironmentVariable(TexCheckReopenEnv) ?? "");
        _drvActive = false;   // the exit hook must not put the old driver back
        CrashMarkClean("texture check restart");   // the kill below runs no exit handlers: the next copy must not take this for a crash
        if (!DrvRelaunch(next)) { _drvActive = true; TexCheckTell($"The {DrvName(cur)} rendering driver draws textures wrong on this PC. Restart Rust Build: it will use {DrvName(next)}."); return false; }
        OS.Kill(OS.GetProcessId());
        return true;
    }

    void TexCheckTell(string text)
    {
        if (_texCheckTold) return;
        _texCheckTold = true;
        Callable.From(() =>
        {
            try
            {
                var dlg = new AcceptDialog { Title = "Graphics problem found", DialogText = text, OkButtonText = "OK", Exclusive = false };
                dlg.Confirmed += () => dlg.QueueFree(); dlg.Canceled += () => dlg.QueueFree();
                dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart; dlg.GetLabel().CustomMinimumSize = new Vector2(520, 0);
                AddChild(dlg); dlg.PopupCentered(new Vector2I(560, 0));
            }
            catch { }
            Notify(text, LogError);
        }).CallDeferred();
    }

    // Hook (end of ReadyAsync): the map that was open when the driver was switched.
    void TexCheckReopen()
    {
        string map = System.Environment.GetEnvironmentVariable(TexCheckReopenEnv);
        System.Environment.SetEnvironmentVariable(TexCheckReopenEnv, null);
        if (string.IsNullOrEmpty(map) || !System.IO.File.Exists(map)) return;
        GD.Print($"[texcheck] opening {System.IO.Path.GetFileName(map)} again after the restart");
        _ = Open();
        async System.Threading.Tasks.Task Open() { await ReloadMapAsync(map); ClientSwitchCamera(); }   // ClientSwitch.cs
    }

}
