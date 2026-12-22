using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RustBuild;

// Screenshot mode (View ▸ High-Quality Screenshot…, Graphics tab button): turns everything up for one frame — Ultra
// lighting, full view distance, no draw distances, full-detail models (game LOD off), 4× MSAA plus supersampling —
// hides the UI, captures the frame, restores the user's settings, then asks where to save the PNG.
// Texture size stays as loaded (changing it needs a map reload).
public partial class Main
{
    bool _shotBusy;
    string _shotLast = "";
    FileDialog _shotDlg;
    Image _shotPending;

    public void HqScreenshotMenu() { if (!_shotBusy) _ = TakeHqScreenshot(null); }

    void ShotMaxSettings()
    {
        GfxApplyPreset(4);
        _gfx.RenderScale = _gfxRecommended >= 3 ? 2f : 1.5f;   // supersampled, then filtered down to the window
        _gfx.ScaleMode = 0;
        _gfxMsaa = 2;
        _gfx.PostAa = 0;
        _gfx.Shadows = 4; _gfxShadows = true;
        _viewDistance = 200000f;
        _gfx.Detail = 0f;
        _gfx.Vegetation = 1f;
        _perf.LodOn = false;    // full-detail models everywhere, nothing culled by distance
        Array.Clear(_perf.CatMax);
        _perf.SmallShadows = true;
    }

    // savePath null: file dialog after the capture. Returns a status line.
    public async Task<string> TakeHqScreenshot(string savePath)
    {
        if (_shotBusy || _cam == null) return "busy";
        _shotBusy = true;
        var snap = new ConfigFile(); SavePrefsGfx(snap);
        var saved = (_gfxMsaa, _gfxShadows, _gfxGlow, _gfxSsao, _gfxSsil, _viewDistance, _terrainBakeRes);
        var hidden = new List<CanvasLayer>();
        Image img = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (_status != null) _status.Text = "Taking a high-quality screenshot…";
            ShotMaxSettings();
            ApplyGraphics();
            void Hide(Node n)
            {
                foreach (var c in n.GetChildren())
                {
                    if (c is CanvasLayer cl && cl.Visible) { cl.Visible = false; hidden.Add(cl); }
                    else Hide(c);
                }
            }
            Hide(GetTree().Root);
            RenderingServer.ViewportSetDisable2D(GetViewport().GetViewportRid(), true);   // notices and monument labels show themselves again every frame
            // shadows, MSAA buffers and any still-decoding normal maps settle
            for (int i = 0; i < 12 || (_normalPending > 0 && i < 300); i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(RenderingServer.Singleton, RenderingServerInstance.SignalName.FramePostDraw);
            img = GetViewport().GetTexture().GetImage();
        }
        catch (Exception e) { GD.PrintErr("[shot] " + e.Message); }
        finally
        {
            RenderingServer.ViewportSetDisable2D(GetViewport().GetViewportRid(), false);
            foreach (var cl in hidden) if (GodotObject.IsInstanceValid(cl)) cl.Visible = true;
            LoadPrefsGfx(snap);
            (_gfxMsaa, _gfxShadows, _gfxGlow, _gfxSsao, _gfxSsil, _viewDistance, _terrainBakeRes) = saved;
            ApplyGraphics();
            _shotBusy = false;
        }
        if (img == null || img.IsEmpty()) { _shotLast = "capture failed"; if (_status != null) _status.Text = "Screenshot failed."; return _shotLast; }
        img.Convert(Image.Format.Rgb8);
        GD.Print($"[shot] captured {img.GetWidth()}x{img.GetHeight()} in {sw.ElapsedMilliseconds} ms");
        if (savePath != null) return _shotLast = ShotSave(img, savePath);
        ShotAskPath(img);
        return _shotLast = "asking";
    }

    string ShotSave(Image img, string path)
    {
        try
        {
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) path += ".png";
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            var e = img.SavePng(path);
            string r = e == Error.Ok ? $"saved {img.GetWidth()}x{img.GetHeight()} {path}" : $"save failed ({e}) {path}";
            if (_status != null) _status.Text = "Screenshot " + r;
            GD.Print("[shot] " + r);
            return r;
        }
        catch (Exception ex) { return "save failed: " + ex.Message; }
    }

    void ShotAskPath(Image img)
    {
        _shotPending = img;
        if (_shotDlg == null)
        {
            _shotDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Save Screenshot (.png)",
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.SaveFile,
                Filters = new[] { "*.png ; PNG image" },
                OkButtonText = "Save",
            };
            _shotDlg.FileSelected += p => { if (_shotPending != null) _shotLast = ShotSave(_shotPending, p); _shotPending = null; };
            _shotDlg.Canceled += () => { _shotPending = null; if (_status != null) _status.Text = "Screenshot discarded."; };
            AddChild(_shotDlg);
        }
        string dir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) dir = UserDataDir;
        _shotDlg.CurrentDir = dir;
        string map = string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile);
        _shotDlg.CurrentFile = $"RustBuild_{map}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        _shotDlg.PopupCentered(new Vector2I(900, 600));
    }

    string _shotVerdict = "";
    async Task DebugScreenshotRun(string path, string before)
    {
        _shotVerdict = "busy";
        float scaleDuring = 0f;
        var t = TakeHqScreenshot(path);
        for (int i = 0; i < 4; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        scaleDuring = GetViewport().Scaling3DScale;
        bool lodDuring = _perf.LodOn;
        string r = await t;
        var after = new ConfigFile(); SavePrefsGfx(after);
        var fails = new List<string>();
        if (after.EncodeToText() != before) fails.Add("settings not restored");
        if (!r.StartsWith("saved")) fails.Add(r);
        var img = System.IO.File.Exists(path) ? Image.LoadFromFile(path) : null;
        if (img == null || img.GetWidth() < 100) fails.Add("no png");
        if (scaleDuring < 1.4f || lodDuring) fails.Add($"not max during capture (scale {scaleDuring}, lod {lodDuring})");
        _shotVerdict = (fails.Count == 0 ? "ok" : "FAIL " + string.Join(", ", fails)) + $" | {r} | scaleDuring={scaleDuring} restoredScale={GetViewport().Scaling3DScale}";
    }
}
