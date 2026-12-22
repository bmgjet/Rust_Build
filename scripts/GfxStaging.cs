using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Preferences ▸ Graphics stages every change. The page edits a snapshot (GfxSnap, `Gs`) of every graphics field;
// nothing reaches the renderer until Apply / OK, which applies all at once (detail ranges in slices behind the progress
// window when the map is big or textures / terrain bake / splat mode change). Revert discards; Cancel and closing the
// window discard too. Presets, the settings key and Detect & tune only fill the snapshot. Menus, the benchmark and the
// screenshot mode still change the live values directly; the page shows those whenever nothing is staged.
public partial class Main
{
    sealed class GfxSnap
    {
        public GfxSettings G; public PerfSettings P;
        public int Msaa, BakeRes, FpsLimit, LoadThreads;
        public bool ShadowsOn, Glow, Ssao, Ssil, Splat, LowFpsAsk;
        public float ViewDist, Bright, Contrast, Sat;
        public GfxSnap Clone() { var s = (GfxSnap)MemberwiseClone(); s.G = G.Clone(); s.P = P.Clone(); return s; }
        static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        public string Key() => string.Join("|", new[]
        {
            G.Preset.ToString(), F(G.RenderScale), G.ScaleMode.ToString(), G.PostAa.ToString(), G.Shadows.ToString(), G.MaxTex.ToString(), G.TerrainTex.ToString(),
            G.NormalMaps ? "1" : "0", G.CpuTextures ? "1" : "0", G.Ssr ? "1" : "0", G.NativeWater ? "1" : "0", G.NativeEnv ? "1" : "0", F(G.NativeEnvDist), F(G.Detail), F(G.Vegetation), G.Driver ?? "", G.KeepCaches ? "1" : "0", G.CompressMeshes ? "1" : "0",
            P.LodOn ? "1" : "0", F(P.LodBias), F(P.CatMax[0]), F(P.CatMax[1]), F(P.CatMax[2]), F(P.CatMax[3]), P.Occlusion ? "1" : "0", P.SmallShadows ? "1" : "0", P.FarShadowCull ? "1" : "0",
            Msaa.ToString(), BakeRes.ToString(), FpsLimit.ToString(), LoadThreads.ToString(), ShadowsOn ? "1" : "0", Glow ? "1" : "0", Ssao ? "1" : "0", Ssil ? "1" : "0",
            Splat ? "1" : "0", LowFpsAsk ? "1" : "0", F(ViewDist), F(Bright), F(Contrast), F(Sat),
        });
    }

    GfxSnap _gs;                       // staged settings of the Graphics page (null = follow the live values)
    GfxSnap Gs => _gs ??= GfxCapture();
    bool _gfxDeferDetail, _gfxApplying;
    Label _gfxDrvNote;

    GfxSnap GfxCapture() => new()
    {
        G = _gfx.Clone(), P = _perf.Clone(), Msaa = _gfxMsaa, BakeRes = _terrainBakeRes, FpsLimit = _gfxFpsLimit, LoadThreads = _perfLoadThreads,
        ShadowsOn = _gfxShadows, Glow = _gfxGlow, Ssao = _gfxSsao, Ssil = _gfxSsil, Splat = UseSplatShader, LowFpsAsk = _gfxLowFpsAsk,
        ViewDist = _viewDistance, Bright = _gfxBright, Contrast = _gfxContrast, Sat = _gfxSat,
    };

    // Live fields from a snapshot (no renderer calls). The splat mode always goes through SetUseSplatShader; the terrain bake
    // resolution through SetTerrainBakeRes unless `bake` (presets write it raw, as before).
    void GfxRestore(GfxSnap s, bool bake = true)
    {
        foreach (var f in typeof(GfxSettings).GetFields()) f.SetValue(_gfx, f.GetValue(s.G));
        foreach (var f in typeof(PerfSettings).GetFields()) if (f.Name != nameof(PerfSettings.CatMax)) f.SetValue(_perf, f.GetValue(s.P));
        Array.Copy(s.P.CatMax, _perf.CatMax, _perf.CatMax.Length);
        _gfxMsaa = s.Msaa; _gfxFpsLimit = s.FpsLimit; _perfLoadThreads = s.LoadThreads;
        _gfxShadows = s.ShadowsOn; _gfxGlow = s.Glow; _gfxSsao = s.Ssao; _gfxSsil = s.Ssil; _gfxLowFpsAsk = s.LowFpsAsk;
        _viewDistance = s.ViewDist; _gfxBright = s.Bright; _gfxContrast = s.Contrast; _gfxSat = s.Sat;
        if (bake) _terrainBakeRes = s.BakeRes;
    }

    bool GfxDirty => (_gs != null && _gs.Key() != GfxCapture().Key()) || GfxTuneRamPending;
    bool GfxTuneRamPending => _gfxTuneRam > 0 && Math.Abs(_gfxTuneRam - MemCapGb) > 0.05;

    static bool GfxTexDiff(GfxSnap a, GfxSnap b) => a.G.MaxTex != b.G.MaxTex || a.G.TerrainTex != b.G.TerrainTex || a.G.NormalMaps != b.G.NormalMaps || a.G.CompressMeshes != b.G.CompressMeshes;

    void GfxTakeTuneRam()
    {
        if (_gfxTuneRam <= 0) return;
        _memCapGb = Math.Abs(_gfxTuneRam - MemDefaultCapGb()) < 0.05 ? -1 : _gfxTuneRam;
        _gfxTuneRam = 0;
    }

    // Synchronous apply (settings key, first-start tune): true when texture settings changed (used from the next map load).
    bool GfxApplyNow(GfxSnap s)
    {
        var old = GfxCapture();
        bool tex = GfxTexDiff(old, s);
        GfxRestore(s, false);
        GfxTakeTuneRam();
        ApplyGraphics();
        if (s.BakeRes != old.BakeRes) SetTerrainBakeRes(s.BakeRes);
        if (s.Splat != old.Splat) SetUseSplatShader(s.Splat);
        if (tex) GfxTexturesChanged();
        if ((s.G.Driver ?? "") != (old.G.Driver ?? "")) GfxDriverNote(GfxWriteDriver(s.G.Driver));
        SavePrefs();
        _gs = null;
        GfxSyncUi();
        return tex;
    }

    // Apply / OK: everything at once; a progress window when it will take a moment (big map, texture caches, terrain bake,
    // splat mode, renderer pipelines on a loaded map).
    async Task GfxApplyAsync(GfxSnap s, string title = "Applying graphics settings")
    {
        if (_gfxApplying || s == null) return;
        _gfxApplying = true;
        var old = GfxCapture();
        bool tex = GfxTexDiff(old, s), bake = s.BakeRes != old.BakeRes, splat = s.Splat != old.Splat, drv = (s.G.Driver ?? "") != (old.G.Driver ?? "");
        bool lodOn = s.P.LodOn && !old.P.LodOn;
        bool pipes = s.Msaa != old.Msaa || s.G.PostAa != old.G.PostAa || s.G.Shadows != old.G.Shadows || s.ShadowsOn != old.ShadowsOn || s.Ssao != old.Ssao || s.Ssil != old.Ssil || s.G.Ssr != old.G.Ssr || s.Glow != old.Glow;
        bool slow = !BusyActive && (instances.Count > 400 || bake || splat || (tex && instances.Count > 0) || (pipes && instances.Count > 0));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Busy b = slow ? BusyBegin(title) : null;
        try
        {
            if (b != null) { BusyReport(b, 0f, "renderer settings"); await BusyFrames(2); }
            GfxRestore(s, false);
            GfxTakeTuneRam();
            _gfxDeferDetail = b != null;
            try { ApplyGraphics(); } finally { _gfxDeferDetail = false; }
            if (b != null) await GfxApplyDetailAsync(b);
            if (bake) { if (b != null) { BusyReport(b, -1f, "terrain textures"); await BusyFrames(1); } SetTerrainBakeRes(s.BakeRes); }
            if (splat) { if (b != null) { BusyReport(b, -1f, "terrain shader"); await BusyFrames(1); } SetUseSplatShader(s.Splat); }
            if (tex) { if (b != null) BusyReport(b, -1f, "releasing textures of the old size"); GfxTexturesChanged(); }
            if (drv) GfxDriverNote(GfxWriteDriver(s.G.Driver));
            SavePrefs();
            if (b != null) { BusyReport(b, 1f, "done"); await BusyFrames(2); }   // pipeline / shadow-atlas rebuilds happen behind the window
        }
        catch (Exception e) { GD.PrintErr("[gfx] apply: " + e); }
        finally { BusyEnd(b); _gfxApplying = false; }
        _gs = null;
        GfxSyncUi();
        GD.Print($"[gfx] applied {GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]} in {sw.ElapsedMilliseconds} ms (progress window {(b != null ? "yes" : "no")}, textures {tex}, bake {bake}, splat {splat})");
        if (tex && instances.Count > 0) Notify("Texture settings are used from the next map load (Preferences ▸ Graphics ▸ Reload the map now).");
        else if (lodOn && instances.Count > 0) Notify("Game LOD low-detail models appear after the map is reloaded.");
    }

    // GfxApplyDetail in slices with progress (the editor is blocked meanwhile, so the instance list cannot change).
    async Task GfxApplyDetailAsync(Busy b)
    {
        ScReset();   // ShadowCull.cs: the settings pass sees every mesh's own shadow state
        int n = instances.Count;
        if (n == 0) return;
        float det = _gfx.Detail, veg = Math.Clamp(_gfx.Vegetation, 0f, 1f);
        int hidden = 0, ranged = 0;
        for (int k = 0; k < instances.Count; k++)
        {
            if (GfxApplyDetailInst(instances[k], det, veg, ref ranged)) hidden++;
            if ((k & 127) == 127) { BusyReport(b, 0.05f + 0.9f * k / n, $"draw distances: {k:N0} / {n:N0} prefabs"); await BusyYield(b); }
        }
        _perfInstApplied = instances.Count;
        GD.Print($"[gfx] detail: {hidden} vegetation prefabs thinned, {ranged} meshes with a draw distance (sliced)");
    }

    void GfxDriverNote(string msg) { if (_gfxDrvNote != null) _gfxDrvNote.Text = msg; GD.Print("[gfx] driver: " + msg); }

    void GfxRevert()
    {
        _gs = null; _gfxTuneRam = 0;
        if (_gfxTuneNote != null) _gfxTuneNote.Text = "";
        GfxSyncUi();
    }

    // ---------- Apply bar (bottom of the Graphics page, outside the scroll area) ----------
    const int GfxBarH = 44;
    Label _gfxDirtyLbl;
    Button _gfxApplyBtn, _gfxRevertBtn, _gfxOkBtn, _gfxCancelBtn;

    void GfxBuildApplyBar(VBoxContainer page)
    {
        page.AddChild(new HSeparator());
        var hb = new HBoxContainer { Name = "GfxApplyBar" };
        hb.AddThemeConstantOverride("separation", 6);
        _gfxDirtyLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center, ClipText = true };
        Button B(string t, string tip, Action a)
        {
            var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(62, 0) };
            b.Pressed += a; hb.AddChild(b); return b;
        }
        hb.AddChild(_gfxDirtyLbl);
        _gfxRevertBtn = B("Revert", "Discard the changes on this page.", GfxRevert);
        _gfxApplyBtn = B("Apply", "Use the changed settings now.", () => _ = GfxApplyAsync(Gs.Clone()));
        _gfxOkBtn = B("OK", "Apply the changes and close Preferences.", () => _ = GfxOkAsync());
        _gfxCancelBtn = B("Cancel", "Discard the changes and close Preferences.", () => { GfxRevert(); if (_prefsPanel != null) _prefsPanel.Visible = false; });
        page.AddChild(hb);
        if (_prefsPanel != null) _prefsPanel.VisibilityChanged += GfxPrefsVisibility;
    }

    async Task GfxOkAsync()
    {
        if (GfxDirty) await GfxApplyAsync(Gs.Clone());
        if (_prefsPanel != null) _prefsPanel.Visible = false;
    }

    // Closing Preferences with staged graphics changes discards them (like Cancel).
    void GfxPrefsVisibility()
    {
        if (_prefsPanel == null || _prefsPanel.Visible || _gfxApplying || !GfxDirty) return;
        GfxRevert();
        Notify("Graphics changes were discarded (Preferences closed without Apply).", LogWarn);
    }

    void GfxApplyBarSync()
    {
        if (_gfxDirtyLbl == null) return;
        bool dirty = GfxDirty;
        _gfxDirtyLbl.Text = _gfxApplying ? "Applying…" : dirty ? "● Unsaved changes" : "No unsaved changes";
        _gfxDirtyLbl.TooltipText = dirty ? "Press Apply (or OK) to use the changed graphics settings; Revert or Cancel discards them." : "";
        _gfxDirtyLbl.AddThemeColorOverride("font_color", dirty ? new Color(1f, 0.78f, 0.35f) : new Color(1, 1, 1, 0.55f));
        _gfxApplyBtn.Disabled = !dirty || _gfxApplying;
        _gfxRevertBtn.Disabled = !dirty || _gfxApplying;
    }

    // ---------- verifier ----------
    // Finds the control of a Graphics page row by its label text.
    T GfxRowControl<T>(string label) where T : Control
    {
        T found = null;
        void Walk(Node n)
        {
            if (found != null) return;
            if (n is HBoxContainer hb && hb.GetChildCount() >= 2 && hb.GetChild(0) is Label l && l.Text == label)
            {
                foreach (var c in hb.GetChildren()) { if (c is T t) { found = t; return; } foreach (var cc in c.GetChildren()) if (cc is T t2) { found = t2; return; } }
            }
            foreach (var c in n.GetChildren()) Walk(c);
        }
        if (_gfxPanel != null) Walk(_gfxPanel);
        return found;
    }

    // Staging end to end through the page's own controls: slider / option / preset changes leave the renderer alone (and
    // cost no stall), the bar shows unsaved changes, Revert discards, Apply applies everything, closing discards.
    // The live settings are restored afterwards. Result: DebugGfxStagingResult().
    string _gfxStagingLast = "";
    async Task GfxStagingTest()
    {
        try { _gfxStagingLast = await GfxStagingRun(); } catch (Exception e) { _gfxStagingLast = "FAIL exception " + e.Message; }
        GD.Print("[gfx] staging test: " + _gfxStagingLast);
    }
    async Task<string> GfxStagingRun()
    {
        var fails = new List<string>();
        var orig = GfxCapture();
        OpenSettings("Graphics");
        if (_prefsPanel == null || !_prefsPanel.Visible) return "FAIL preferences did not open";
        GfxRevert();
        var vp = GetViewport();
        var scale = GfxRowControl<HSlider>("Render scale");
        var veg = GfxRowControl<HSlider>("Vegetation density");
        var msaa = GfxRowControl<OptionButton>("MSAA");
        var preset = GfxRowControl<OptionButton>("Preset");
        if (scale == null || veg == null || msaa == null || preset == null) return $"FAIL controls scale={scale != null} veg={veg != null} msaa={msaa != null} preset={preset != null}";
        float liveScale = vp.Scaling3DScale; int liveMsaa = (int)GetWindow().Msaa3D; float liveVeg = _gfx.Vegetation;
        // 1. a slider "drag": 40 value changes, renderer untouched, no stall
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 40; i++) { scale.Value = 0.4 + (i % 13) * 0.05; veg.Value = 0.1 + (i % 9) * 0.1; }
        double dragMs = sw.Elapsed.TotalMilliseconds;
        scale.Value = Math.Abs(liveScale - 0.55f) < 0.01f ? 0.7 : 0.55;
        msaa.Select(liveMsaa == 1 ? 2 : 1); msaa.EmitSignal(OptionButton.SignalName.ItemSelected, (long)msaa.Selected);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (Math.Abs(vp.Scaling3DScale - liveScale) > 0.001f) fails.Add("render scale applied before Apply");
        if ((int)GetWindow().Msaa3D != liveMsaa) fails.Add("MSAA applied before Apply");
        if (Math.Abs(_gfx.Vegetation - liveVeg) > 0.001f) fails.Add("vegetation field changed before Apply");
        if (!GfxDirty || !_gfxDirtyLbl.Text.Contains("Unsaved")) fails.Add("no unsaved-changes state");
        if (_gfxApplyBtn.Disabled) fails.Add("Apply disabled while dirty");
        if (dragMs > 200) fails.Add($"slider changes took {dragMs:F0} ms");
        // 2. Revert
        _gfxRevertBtn.EmitSignal(BaseButton.SignalName.Pressed);
        if (GfxDirty || Math.Abs(scale.Value - _gfx.RenderScale) > 0.01 || msaa.Selected != _gfxMsaa) fails.Add("revert did not restore the page");
        // 3. preset staged, then Apply
        int target = _gfx.Preset == 1 ? 2 : 1;
        preset.Select(target); preset.EmitSignal(OptionButton.SignalName.ItemSelected, (long)target);
        if (_gfx.Preset == target) fails.Add("preset applied before Apply");
        var staged = Gs.Clone();
        sw.Restart();
        _gfxApplyBtn.EmitSignal(BaseButton.SignalName.Pressed);
        for (int i = 0; i < 600 && _gfxApplying; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        double applyMs = sw.Elapsed.TotalMilliseconds;
        if (_gfx.Preset != target || GfxCapture().Key() != staged.Key()) fails.Add("Apply did not apply the staged preset");
        if (Math.Abs(vp.Scaling3DScale - _gfx.RenderScale) > 0.001f || (int)GetWindow().Msaa3D != _gfxMsaa) fails.Add("renderer not updated by Apply");
        if (GfxDirty) fails.Add("still dirty after Apply");
        // 4. closing with staged changes discards them
        scale.Value = Math.Abs(_gfx.RenderScale - 0.5f) < 0.01f ? 0.65 : 0.5;
        bool wasDirty = GfxDirty;
        _prefsPanel.Visible = false;
        if (!wasDirty || GfxDirty || Math.Abs(vp.Scaling3DScale - _gfx.RenderScale) > 0.001f) fails.Add("close did not discard");
        // restore the original live settings
        await GfxApplyAsync(orig);
        if (GfxCapture().Key() != orig.Key()) fails.Add("restore");
        return (fails.Count == 0 ? "ok" : "FAIL " + string.Join(", ", fails)) + $" drag={dragMs:F1}ms/80 changes apply={applyMs:F0}ms instances={instances.Count} preset={GfxPresetNames[Math.Clamp(_gfx.Preset, 0, 5)]}";
    }
}
