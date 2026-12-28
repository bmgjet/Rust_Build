using AssetStudio;
using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ASM2D = AssetStudio.Texture2D;
using Texture2D = Godot.Texture2D;
using Vector2 = Godot.Vector2;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Video memory limit (Preferences ▸ General ▸ Memory ▸ "Video memory limit", Auto = detected VRAM − a safety margin).
// A 73k-prefab map on an 8 GB card ran the GPU out of memory (VK_ERROR_OUT_OF_DEVICE_MEMORY) right after loading:
// meshes whose buffers failed drew nothing, and every frame the UI's DrawCircle polygons (minimap markers, view gizmo)
// failed again, so tens of thousands of errors were written until the renderer crashed. Kept under the limit by:
//   1. a load plan: after the load threads have read every prefab, the texture size cap is the largest that fits the
//      textures (and mesh estimate) into what is left of the limit (meshes are packed to 16 bit when they alone would
//      take more than half); terrain layer textures follow the limit too;
//   2. normal maps are BC5-compressed on the decode threads (half of RG8);
//   3. while loading, the cap halves when the GPU fills up anyway; afterwards a monitor (1 s) frees cached models and
//      textures nothing draws, then drops the top mip of the largest textures, then lowers render targets (MSAA, AO,
//      glow, shadow atlas, render scale) — never what the settings store;
//   4. out-of-memory errors from the GPU driver switch to an emergency step and are counted instead of logged one by one.
public partial class Main
{
    long _vramLimitMb = -1;          // -1 = Auto
    static bool _vramOff = false;            // DebugVram "before": no plan, no BC5 normal maps, no monitor, no texture fitting
    int _vramTexCap = 8192;          // texture size cap from the budget (GfxMaxTex = min(setting, this))
    bool _vramCompressMeshes;        // 16-bit vertex data for this load (budget)
    int _vramRenderLevel;            // 0..3 render-target reductions while over the limit (reset per map)
    int _vramFloor = 128;            // smallest texture size the monitor drops mips to (64 in an emergency)
    bool _vramDropPending, _vramLoopOn, _vramBusy;
    string _vramPlan = "", _vramAct = "";
    long _vramPeak;                  // highest VideoMemUsed seen since the last map load began
    double _vramNoticeT, _vramLastCut, _vramRenderT;
    int _vramOomSeen;
    Label _vramLbl;
    static int _vramOom, _vramErrLogged, _vramErrHidden;
    static int _vramTooMany;   // Vulkan VK_ERROR_TOO_MANY_OBJECTS (-10): the card's memory allocation count used up
    static long _vramOomTicks;

    // ---------- limit ----------
    static long VramMargin(long mb) => Math.Clamp(mb / 5, 96, 1536);
    long VramDetectedMb => _gfxVram / 1048576;
    // Integrated GPUs on Direct3D 12 / OpenGL use shared system memory (the 512 MB carve-out is not the limit there);
    // on Vulkan they only get the device-local heap.
    // Direct3D 12 reports AMD / Intel APUs as discrete; their names give them away.
    bool VramIntegrated => _gfxIntegrated || System.Text.RegularExpressions.Regex.IsMatch(_gfxGpuName ?? "", @"Intel\(R\) (UHD|HD|Iris)|Radeon\(TM\) Graphics|^AMD Radeon Graphics|Radeon Vega|Vega \d+ Graphics", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    long VramAutoMb()
    {
        long det = VramDetectedMb;
        if (VramIntegrated && RenderingServer.GetCurrentRenderingDriverName() != "vulkan")
            return Math.Max(det - VramMargin(det), Math.Clamp((long)(MemTotalGb() * 1024) / 4, 1024, 4096));
        if (det <= 0) return VramIntegrated ? 1024 : 4096;
        return det - VramMargin(det);
    }
    long VramLimitMb => _vramLimitMb > 0 ? _vramLimitMb : VramAutoMb();
    long VramLimit => VramLimitMb * 1048576;
    static long VramUsed() => (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed);
    int VramTexCap => _vramOff ? 8192 : _vramTexCap;
    bool MeshCompressOn => _gfx.CompressMeshes || (!_vramOff && _vramCompressMeshes);
    // Terrain layers (8 albedo RGBA8 + 8 normal maps, built before the prefabs): by the limit, never above the setting.
    int VramTerrainCap { get { long l = VramLimitMb; return _vramOff ? 4096 : l >= 3000 ? 4096 : l >= 1500 ? 1024 : l >= 700 ? 512 : 256; } }

    void VramLoadPrefs(ConfigFile cf)
    {
        _vramLimitMb = (long)cf.GetValue("gfx2", "vramLimitMb", -1L);
        if (!_vramLoopOn) { _vramLoopOn = true; Callable.From(() => { _ = VramLoop(); }).CallDeferred(); }
    }
    void VramSavePrefs(ConfigFile cf) => cf.SetValue("gfx2", "vramLimitMb", _vramLimitMb);

    // ---------- accounting ----------
    static long VramMB(long b) => b / 1048576;

    // Bytes of a texture with its mip chain, as Godot sizes it (block formats: whole 4×4 blocks, chain down to 1×1).
    // cpu: RGB8 as stored in an Image (3 bytes) instead of on the GPU (expanded to RGBA8).
    static long VramTexBytes(int w, int h, Image.Format f, bool mips, bool cpu = false)
    {
        if (w <= 0 || h <= 0) return 0;
        int bits; bool block = false;
        switch (f)
        {
            case Image.Format.Dxt1: case Image.Format.RgtcR: case Image.Format.Etc: case Image.Format.Etc2R11: case Image.Format.Etc2Rgb8: bits = 4; block = true; break;
            case Image.Format.Dxt3: case Image.Format.Dxt5: case Image.Format.RgtcRg: case Image.Format.BptcRgba: case Image.Format.BptcRgbf: case Image.Format.BptcRgbfu:
            case Image.Format.Etc2Rg11: case Image.Format.Etc2Rgba8: bits = 8; block = true; break;
            case Image.Format.L8: case Image.Format.R8: bits = 8; break;
            case Image.Format.La8: case Image.Format.Rg8: case Image.Format.Rh: bits = 16; break;
            case Image.Format.Rgb8: bits = cpu ? 24 : 32; break;
            case Image.Format.Rgba8: case Image.Format.Rf: case Image.Format.Rgh: case Image.Format.Rgba4444: bits = 32; break;
            case Image.Format.Rgbah: case Image.Format.Rgf: bits = 64; break;
            case Image.Format.Rgbaf: bits = 128; break;
            default: bits = 32; break;
        }
        long total = 0;
        while (true)
        {
            long ww = block ? (w + 3) / 4 * 4 : w, hh = block ? (h + 3) / 4 * 4 : h;
            total += ww * hh * bits / 8;
            if (!mips || (w == 1 && h == 1)) break;
            w = Math.Max(1, w >> 1); h = Math.Max(1, h >> 1);
        }
        return total;
    }

    static long VramTexBytes(Texture2D t)
    {
        if (t is not ImageTexture it || !GodotObject.IsInstanceValid(it)) return 0;
        return VramTexBytes(it.GetWidth(), it.GetHeight(), it.GetFormat(), true);   // Godot 4.8's ImageTexture.HasMipmaps() is always false; prefab textures have them
    }

    // Vertex + attribute + index buffer bytes of a runtime-built mesh (Godot 4.2+ stream layout).
    static long VramMeshBytes(ArrayMesh am)
    {
        if (am == null || !GodotObject.IsInstanceValid(am)) return 0;
        long total = 0;
        int sc = am.GetSurfaceCount();
        for (int s = 0; s < sc; s++)
        {
            var f = am.SurfaceGetFormat(s);
            long n = am.SurfaceGetArrayLen(s), ni = am.SurfaceGetArrayIndexLen(s);
            total += n * VramStride(f) + ni * (n <= 65535 ? 2 : 4);
        }
        return total;
    }
    static long VramStride(Mesh.ArrayFormat f)
    {
        bool c = (f & Mesh.ArrayFormat.FlagCompressAttributes) != 0;
        long v = c ? 8 : 12;
        if ((f & Mesh.ArrayFormat.FormatNormal) != 0) v += 4;
        if ((f & Mesh.ArrayFormat.FormatTangent) != 0 && !c) v += 4;
        if ((f & Mesh.ArrayFormat.FormatColor) != 0) v += 4;
        if ((f & Mesh.ArrayFormat.FormatTexUV) != 0) v += c ? 4 : 8;
        if ((f & Mesh.ArrayFormat.FormatTexUV2) != 0) v += c ? 4 : 8;
        if ((f & Mesh.ArrayFormat.FormatBones) != 0) v += 16;
        return v;
    }

    (long albedo, long normal, long mesh, int na, int nn, int nm) VramCacheSums()
    {
        long a = 0, n = 0, m = 0; int ca = 0, cn = 0, cm = 0;
        foreach (var t in godotTexCache.Values) { long b = VramTexBytes(t); if (b > 0) { a += b; ca++; } }
        foreach (var t in normalTexCache.Values) { long b = VramTexBytes(t); if (b > 0) { n += b; cn++; } }
        foreach (var am in meshCache.Values) { long b = VramMeshBytes(am); if (b > 0) { m += b; cm++; } }
        foreach (var am in _skinnedCache.Values) { long b = VramMeshBytes(am); if (b > 0) { m += b; cm++; } }
        return (a, n, m, ca, cn, cm);
    }

    string VramUsageText()
    {
        long used = VramUsed(), tex = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed), buf = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed);
        return $"Video memory in use: {VramMB(used)} MB of {VramLimitMb} MB (textures {VramMB(tex)} MB, models {VramMB(buf)} MB)." +
            (_vramTexCap < 8192 && instances.Count > 0 ? $" Texture size on this map: {Math.Min(_vramTexCap, Math.Clamp(_gfx.MaxTex, 64, 8192))} px." : "") +
            (_vramRenderLevel > 0 ? $" Effects lowered (step {_vramRenderLevel}/3)." : "") + (_vramAct.Length > 0 ? " Last: " + _vramAct : "");
    }
    string VramNoteLine() => $" Video memory: {VramMB(VramUsed())} of {VramLimitMb} MB.";

    // ---------- settings (General ▸ Memory) ----------
    void VramSettingsRows(VBoxContainer g)
    {
        var hb = new HBoxContainer();
        var auto = new CheckBox { Text = "Auto", FocusMode = Control.FocusModeEnum.None };
        var sp = new SpinBox { MinValue = 256, MaxValue = 65536, Step = 64, Suffix = " MB", CustomMinimumSize = new Vector2(110, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        auto.Toggled += on => { if (_setSync) return; _vramLimitMb = on ? -1 : VramLimitMb; SavePrefs(); RefreshSettings(); };
        sp.ValueChanged += v => { if (_setSync) return; _vramLimitMb = (long)v; SavePrefs(); RefreshSettings(); };
        _setRefresh.Add(() => { auto.ButtonPressed = _vramLimitMb <= 0; sp.Value = VramLimitMb; sp.Editable = _vramLimitMb > 0; });
        hb.AddChild(sp); hb.AddChild(auto);
        SRow(g, "Video memory limit", hb, $"Rust Build keeps its video memory under this: smaller textures when a map would not fit, models and textures nothing draws are unloaded, effects lowered when needed. Auto = detected video memory minus a safety margin ({VramAutoMb()} MB on this computer).");
        _vramLbl = SNote(g, "");
        _setRefresh.Add(() => _vramLbl.Text = $"{(string.IsNullOrEmpty(_gfxDetected) ? "" : "Graphics card: " + _gfxDetected + ". ")}{VramUsageText()}");
    }

    // ---------- load plan ----------
    readonly ConcurrentQueue<((SerializedFile, long) key, ASM2D tex, bool nrm, bool cached)> _vramWarmTex = new();

    // PerfWarmAsync start: per-map state back to the settings.
    void VramLoadBegin()
    {
        _vramTexCap = 8192; _vramCompressMeshes = false; _vramFloor = 128; _vramDropPending = false; _vramPlan = ""; _vramAct = "";
        VramNearReset();
        _vramWarmTex.Clear();
        _vramPeak = VramUsed();
        if (_vramRenderLevel > 0) { _vramRenderLevel = 0; ApplyGraphics(); }
        _gfxNormalCap = Math.Min(1024, GfxMaxTex);
    }

    // PerfWarmMaterial: textures are decoded after the plan (VramWarmTexturesAsync), unless the budget is off.
    void VramWarmQueue((SerializedFile, long) key, ASM2D t2, bool nrm, bool cached)
    {
        if (_vramOff) { if (!cached) VramWarmDecode(key, t2, nrm); return; }
        _vramWarmTex.Enqueue((key, t2, nrm, cached));
    }

    void VramWarmDecode((SerializedFile, long) key, ASM2D t2, bool nrm)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var img = nrm ? PerfDecodeNormal(t2) : PerfDecodeTexture(t2);
            if (img != null) (nrm ? _perfPreNrm : _perfPreTex)[key] = img;
        }
        catch { }   // decoded again on the main thread
        Interlocked.Add(ref nrm ? ref _pwNrmT : ref _pwTexT, System.Diagnostics.Stopwatch.GetTimestamp() - t0);   // LoadWarm.cs timing
    }

    // Albedo / normal-map bytes of one texture at a size cap (what BuildTexture / DecodeNormalImage would upload).
    static long VramPlanTexBytes(ASM2D t, bool nrm, int cap)
    {
        int w = t.m_Width, h = t.m_Height, fmt = (int)t.m_TextureFormat, mips = Math.Max(1, t.m_MipCount);
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return 0;
        var kind = DdsBuilder.Classify(fmt);
        if (kind == DdsBuilder.Kind.Unsupported) return 0;
        if (nrm)
        {
            int nc = Math.Min(1024, cap);
            if (kind == DdsBuilder.Kind.Compressed) DdsBuilder.MipSkipBytes(nc, fmt, w, h, mips, out w, out h, out _);
            if (w > nc || h > nc) { float s = nc / (float)Math.Max(w, h); w = Math.Max(1, (int)(w * s)); h = Math.Max(1, (int)(h * s)); }
            return VramTexBytes(w, h, w >= 4 && h >= 4 ? Image.Format.RgtcRg : Image.Format.Rg8, true);
        }
        if (kind == DdsBuilder.Kind.Compressed)
        {
            DdsBuilder.MipSkipBytes(cap, fmt, w, h, mips, out w, out h, out int m2);
            var f = fmt == 10 ? Image.Format.Dxt1 : fmt == 26 ? Image.Format.RgtcR : Image.Format.Dxt5;   // 8 or 16 bytes per block
            return VramTexBytes(w, h, f, m2 > 1);
        }
        if (w > cap || h > cap) { float s = cap / (float)Math.Max(w, h); w = Math.Max(1, (int)(w * s)); h = Math.Max(1, (int)(h * s)); }
        return VramTexBytes(w, h, Image.Format.Rgba8, mips > 1);
    }

    // Direct3D 12 places every buffer at 64 KB: a small mesh surface (vertex + attribute + index stream) costs 192 KB.
    static bool VramD3d12 => RenderingServer.GetCurrentRenderingDriverName() == "d3d12";
    static long VramPreMeshBytes(PerfPreMesh pm, bool compress, bool d3d12)
    {
        long total = 0;
        foreach (var s in pm.Surfaces)
        {
            long n = s.v?.Length ?? 0;
            bool c = compress && s.t != null;
            long vs = n * (c ? 12 : 16 + (s.t != null ? 4 : 0)), at = n * ((c ? 4 : 8) + (s.col != null ? 4 : 0) + (s.uv2 != null ? (c ? 4 : 8) : 0));
            long ib = (long)(s.idx?.Length ?? 0) * (n <= 65535 ? 2 : 4);
            total += d3d12 ? VramAlign(vs) + VramAlign(at) + VramAlign(ib) : vs + at + ib;
        }
        return total;
    }

    // After the load threads have walked every prefab (meshes converted, texture headers known): pick the texture size
    // cap that fits, then decode the textures at that size on the same threads.
    async Task VramWarmTexturesAsync(ParallelOptions opts, bool pump, float f0, float f1)
    {
        var list = new List<((SerializedFile, long) key, ASM2D tex, bool nrm, bool cached)>();
        while (_vramWarmTex.TryDequeue(out var e)) list.Add(e);
        if (list.Count == 0) return;
        long limit = VramLimit, used = Math.Max(0, VramUsed() - ReusePlanBegin()), reserve = Math.Max(48L << 20, limit * 8 / 100);
        long avail = limit - used - reserve;
        long mesh = 0, meshC = 0;
        bool d3d = VramD3d12;
        foreach (var pm in _perfPreMesh.Values) { mesh += VramPreMeshBytes(pm, MeshCompressOn, d3d); meshC += VramPreMeshBytes(pm, true, d3d); }
        foreach (var am in meshCache.Values) { var (raw, _, al) = VramMeshBuffers(am); mesh += d3d ? al : raw; meshC += d3d ? al : raw; }
        if (!MeshCompressOn && mesh > avail / 2) { _vramCompressMeshes = true; mesh = meshC; }
        int user = Math.Clamp(_gfx.MaxTex, 64, 8192), pick = 64;
        long texAtPick = 0;
        foreach (int c in new[] { 8192, 4096, 2048, 1024, 512, 256, 128, 64 })
        {
            if (c > user && c != 64) continue;
            long t = 0;
            foreach (var e in list) t += VramPlanTexBytes(e.tex, e.nrm, c);
            pick = c; texAtPick = t;
            if (t <= avail - mesh) break;
        }
        _vramTexCap = pick;
        _gfxNormalCap = Math.Min(1024, GfxMaxTex);
        ReusePlanPicked(list);   // MapReuse.cs: kept textures of another size are read again
        _vramPlan = $"limit {VramMB(limit)} MB, in use {VramMB(used)} MB, models ~{VramMB(mesh)} MB{(_vramCompressMeshes ? " (16-bit)" : "")}, {list.Count} textures ~{VramMB(texAtPick)} MB at {Math.Min(pick, user)} px";
        GD.Print("[vram] plan: " + _vramPlan + (texAtPick > avail - mesh ? " — still over; the monitor lowers more after the load" : ""));
        if (texAtPick > avail - mesh) _vramDropPending = true;
        int done = 0;
        var task = Task.Run(() => Parallel.ForEach(list, opts, e => { if (!LoadWarmSkip && !e.cached) VramWarmDecode(e.key, e.tex, e.nrm); Interlocked.Increment(ref done); }));
        while (!task.IsCompleted)
        {
            if (pump) { SetLoading(Mathf.Lerp(f0, f1, 0.15f), "Reading textures…", $"{done}/{list.Count} textures"); await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
            else task.Wait();
        }
        task.Wait();
    }

    // ---------- images ----------
    // Image without its top mip levels (same chain layout as Godot's); null when the layout does not match.
    static Image VramDropLevels(Image img, int n)
    {
        if (img == null || img.IsEmpty() || !img.HasMipmaps() || n <= 0 || n > img.GetMipmapCount()) return null;
        int w = img.GetWidth(), h = img.GetHeight(), w2 = Math.Max(1, w >> n), h2 = Math.Max(1, h >> n);
        var f = img.GetFormat();
        if (img.IsCompressed() && (w2 < 4 || h2 < 4)) return null;
        long off = img.GetMipmapOffset(n);
        byte[] data = img.GetData();
        if (off <= 0 || data.Length - off != VramTexBytes(w2, h2, f, true, true)) return null;
        var r = Image.CreateFromData(w2, h2, true, f, data[(int)off..]);
        return r == null || r.IsEmpty() ? null : r;
    }

    // Fit a decoded image under a size cap: drop top mips (no re-encode), uncompressed without mips → resized.
    Image VramFitImage(Image img, int cap)
    {
        if (_vramOff || img == null || img.IsEmpty()) return img;
        int w = img.GetWidth(), h = img.GetHeight();
        if (w <= cap && h <= cap) return img;
        int n = 0;
        while ((w >> n) > cap || (h >> n) > cap) n++;
        var r = VramDropLevels(img, n);
        if (r != null) return r;
        if (img.IsCompressed()) return img;
        bool mips = img.HasMipmaps();
        img.ClearMipmaps();
        float s = cap / (float)Math.Max(w, h);
        img.Resize(Math.Max(1, (int)(w * s)), Math.Max(1, (int)(h * s)), Image.Interpolation.Bilinear);
        if (mips) img.GenerateMipmaps();
        return img;
    }

    // DecodeNormalImage tail: RG8 → BC5 (half the memory; Godot reconstructs Z for both).
    static Image VramNormalOut(Image rg8) => _vramOff ? rg8 : BcEncode.Bc5(rg8) ?? rg8;

    // ---------- GPU mesh read-back after the GPU refused buffers ----------
    // Once the driver has refused buffers (out of video memory, or Vulkan's allocation count used up: VkResult -10 on an
    // integrated AMD GPU with a 256 MB device heap and 4096 allocations), some meshes have no GPU data, and reading one back
    // (Mesh.SurfaceGetArrays) crashed inside Godot (c0000005 in mesh_surface_get_arrays). From then on the editor's
    // read-backs get an empty array instead, which every caller already treats as "nothing to read": the mesh is kept as is.
    static bool GpuReadUnsafe => Volatile.Read(ref _vramOom) > 0;
    static Godot.Collections.Array MeshArrays(Mesh m, int s) => m == null || GpuReadUnsafe ? new Godot.Collections.Array() : m.SurfaceGetArrays(s);

    // ---------- engine errors (FileLogger, any thread) ----------
    // true = do not write this error to the log (counted instead): the out-of-memory errors themselves after the first
    // few dozen, and what follows from them (failed buffers freed / bound / drawn every frame).
    static bool VramLogError(string code, string rationale, string file)
    {
        string r = rationale ?? "", c = code ?? "";
        if (file != null && (file.Contains("rendering") || file.Contains("drivers"))) Interlocked.Increment(ref _vramErrSeen);
        if (r.Contains("VkResult error -10)")) Interlocked.Increment(ref _vramTooMany);   // DriverGuard.cs DrvVulkanRefusedCheck
        bool oom = r.Contains("VkResult error -2)") || r.Contains("VkResult error -10)") || r.Contains("0x8007000e", StringComparison.OrdinalIgnoreCase)
            || r.Contains("E_OUTOFMEMORY", StringComparison.Ordinal) || (c.Contains("Condition \"err\" is true") && r.Contains("VkResult error"));
        if (oom) { Interlocked.Increment(ref _vramOom); Interlocked.Exchange(ref _vramOomTicks, System.Environment.TickCount64); }
        else if (Volatile.Read(ref _vramOom) == 0) return false;
        else if (!(c.Contains("driver_id") || c.Contains("_owner.owns(") || c.Contains("\"vertex_array\" is null") || c.StartsWith("Attempted to free invalid ID")
            || c.Contains("rd_texture.is_null()") || c.Contains("get_id_count()") || c.Contains("Parameter \"us\" is null") || c.Contains("Parameter \"buffer\" is null")
            || c.Contains("\"uniform_set\" is null") || r.Contains("vertex format used to create the pipeline"))) return false;
        if (Interlocked.Increment(ref _vramErrLogged) <= 40) return false;
        Interlocked.Increment(ref _vramErrHidden);
        return true;
    }

    // ---------- monitor ----------
    async Task VramLoop()
    {
        while (IsInsideTree())
        {
            await ToSignal(GetTree().CreateTimer(1.0), SceneTreeTimer.SignalName.Timeout);
            try { await VramTick(); }
            catch (Exception e) { GD.PrintErr("[vram] " + e.Message); }
        }
    }

    double _vramRetryT;   // over the limit with nothing left to lower: only look again after a while (every round costs a full collection)
    async Task VramTick()
    {
        long used = VramUsed(), limit = VramLimit;
        if (used > _vramPeak) _vramPeak = used;
        int hidden = Interlocked.Exchange(ref _vramErrHidden, 0);
        if (hidden > 0) GD.Print($"[vram] {hidden} more GPU errors after running out of video memory (not written one by one)");
        DrvVulkanRefusedCheck();   // DriverGuard.cs: Vulkan used up the card's allocations → Direct3D 12
        if (Volatile.Read(ref _vramOom) > 0 && System.Environment.TickCount64 - Interlocked.Read(ref _vramOomTicks) > 60000) { Interlocked.Exchange(ref _vramErrLogged, 0); }
        if (_vramLbl != null && GodotObject.IsInstanceValid(_vramLbl) && _vramLbl.IsVisibleInTree()) _vramLbl.Text = $"{(string.IsNullOrEmpty(_gfxDetected) ? "" : "Graphics card: " + _gfxDetected + ". ")}{VramUsageText()}";
        if (_vramOff || _vramBusy) return;
        int oom = Volatile.Read(ref _vramOom);
        bool newOom = oom > _vramOomSeen;
        _vramOomSeen = oom;
        double now = NowS;
        if (MapLoading || _pmBusy)   // _pmBusy: generation steps on the open map place monuments too (Step by Step ran the card out of memory)
        {
            // during placement: halve the cap for the textures still to come (the plan may underestimate)
            if ((used > limit * 92 / 100 && !FerriteReady || newOom) && _vramTexCap > 64 && now - _vramLastCut > 2)
            {
                _vramLastCut = now;
                _vramTexCap = Math.Max(64, Math.Min(_vramTexCap, Math.Clamp(_gfx.MaxTex, 64, 8192)) / 2);
                _gfxNormalCap = Math.Min(1024, GfxMaxTex);
                _vramDropPending = true;
                GD.Print($"[vram] loading at {VramMB(used)} of {VramMB(limit)} MB{(newOom ? " (GPU out of memory)" : "")}: textures still to load capped at {_vramTexCap} px");
            }
            return;
        }
        if (BusyActive || _gfxApplying) return;
        if (newOom) { await VramReduce(used, limit, true); return; }
        if (used > limit * 97 / 100 || (_vramDropPending && used > limit * 90 / 100)) { if (now >= _vramRetryT) await VramReduce(used, limit, false); }
        else { _vramDropPending = false; VramNearTick(used, limit); }   // VramNear.cs
    }

    // One step down: unused cache entries → top mips of the largest textures → render targets.
    async Task VramReduce(long used, long limit, bool emergency)
    {
        _vramBusy = true;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long target = limit * (emergency ? 75 : 88) / 100, need = Math.Max(used - target, 16L << 20);
            var acts = new List<string>();
            bool lowered = false;
            _vnUp.Clear(); _vnNext = NowS + 30;   // VramNear.cs: no upgrades for a while
            if (emergency)
            {
                _vramFloor = 64;
                if (_vramRenderLevel < 2) { _vramRenderLevel = 2; VramApplyRenderCaps(); acts.Add("effects lowered"); }
            }
            int freed = VramFreeUnused();
            if (freed > 0) { await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }); acts.Add($"{freed} unused models/textures unloaded"); }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            long after = VramUsed();
            if (after > target)
            {
                var (n, saved) = await VramDropMips(Math.Max(after - target, need / 2), emergency ? 2 : 1);
                int before = acts.Count;
                if (n > 0) acts.Add($"{n} textures halved (~{VramMB(saved)} MB)");
                else if (_vramFloor > 64 && (emergency || !_vramTexSmall)) { _vramFloor = 64; acts.Add("texture floor 64 px"); }
                else if (_vramRenderLevel < 3 && instances.Count > 0 && NowS - _vramRenderT > 5) { _vramRenderT = NowS; _vramRenderLevel++; VramApplyRenderCaps(); acts.Add($"effects lowered (step {_vramRenderLevel})"); }
                lowered = acts.Count > before;
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            after = VramUsed();
            _vramRetryT = !lowered && _vramRenderLevel >= 3 && after > limit * 97 / 100 ? NowS + 30 : 0;
            if (acts.Count == 0) { _vramDropPending = false; return; }
            _vramAct = $"{DateTime.Now:HH:mm} {string.Join(", ", acts)}: {VramMB(used)} → {VramMB(after)} MB";
            GD.Print($"[vram] {(emergency ? "GPU out of memory" : $"over {VramMB(limit) * (emergency ? 75 : 97) / 100} MB")}: {string.Join(", ", acts)}; {VramMB(used)} → {VramMB(after)} MB of {VramMB(limit)} ({sw.ElapsedMilliseconds} ms)");
            if (after <= limit * 90 / 100) _vramDropPending = false;
            if (emergency || NowS - _vramNoticeT > 60)
            {
                _vramNoticeT = NowS;
                Notify(emergency
                    ? $"The graphics card ran out of video memory. Textures and effects were lowered ({VramMB(after)} MB in use now); models that failed to load stay invisible until the map is reloaded. Set a lower limit in Preferences ▸ General ▸ Memory ▸ Video memory limit."
                    : $"Video memory {VramMB(used)} MB of the {VramMB(limit)} MB limit: {string.Join(", ", acts)} ({VramMB(after)} MB now). Preferences ▸ General ▸ Memory.", emergency ? LogError : LogWarn);
            }
        }
        finally { _vramBusy = false; }
    }

    // Cached meshes / textures that no node uses any more (only the cache holds them): unloaded now.
    int VramFreeUnused()
    {
        static bool Unused(GodotObject o) => o is RefCounted rc && GodotObject.IsInstanceValid(rc) && rc.GetReferenceCount() <= 1;
        int n = 0;
        foreach (var kv in meshCache.ToList()) if (Unused(kv.Value)) { meshCache.Remove(kv.Key); MemDropMesh(kv.Value); n++; }
        foreach (var kv in _skinnedCache.ToList()) if (Unused(kv.Value)) { _skinnedCache.Remove(kv.Key); MemDropMesh(kv.Value); n++; }
        foreach (var kv in godotTexCache.ToList()) if (kv.Value != null && Unused(kv.Value)) { godotTexCache.Remove(kv.Key); texColorSpace.Remove(kv.Key); _memLastUse.Remove(kv.Value); n++; }
        foreach (var kv in normalTexCache.ToList()) if (kv.Value != null && Unused(kv.Value)) { normalTexCache.Remove(kv.Key); _memLastUse.Remove(kv.Value); n++; }
        return n + FerriteFreeUnused();   // FerriteMem.cs
    }

    // Largest prefab textures first: drop `levels` top mips (read back from the GPU, replaced in place — materials keep the
    // same texture object) until about `need` bytes are saved; sliced over frames.
    // Once all of them together are under an eighth of the limit it stops (levels = 1): smaller ones save next to nothing.
    bool _vramTexSmall;
    async Task<(int n, long saved)> VramDropMips(long need, int levels)
    {
        var all = new HashSet<ImageTexture>();
        foreach (var t in godotTexCache.Values) if (t is ImageTexture it && GodotObject.IsInstanceValid(it)) all.Add(it);
        foreach (var t in normalTexCache.Values) if (t is ImageTexture it && GodotObject.IsInstanceValid(it)) all.Add(it);
        foreach (var t in _ferriteTextures.Values) if (t is ImageTexture it && GodotObject.IsInstanceValid(it)) all.Add(it);
        long total = all.Sum(t => VramTexBytes(t)), small8 = VramLimit / 8;
        // Direct3D 12 gives every texture whole 64 KB blocks: under 256 px there is next to nothing left to save
        int floor = levels <= 1 && VramD3d12 ? Math.Max(_vramFloor, 256) : _vramFloor;
        var cands = all.Where(t => Math.Max(t.GetWidth(), t.GetHeight()) > floor).Select(t => (t, b: VramTexBytes(t))).OrderByDescending(x => x.b).ToList();
        long saved = 0; int n = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        VramReadAhead(cands, 0);
        for (int ci = 0; ci < cands.Count; ci++)
        {
            var (t, b) = cands[ci];
            if (saved >= need) break;
            if (levels <= 1 && total - saved < small8) break;
            if (!GodotObject.IsInstanceValid(t)) { _vramRead.Remove(t); continue; }
            int lv = levels;
            while (lv > 1 && Math.Max(t.GetWidth(), t.GetHeight()) >> (lv - 1) <= floor) lv--;
            if (ci % 8 == 0) VramReadAhead(cands, ci);
            if (_vramRead.TryGetValue(t, out var rd))
                for (int w = 0; w < 60 && !rd.Done; w++) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); sw.Restart(); }
            _vramRead.Remove(t);
            if (!GodotObject.IsInstanceValid(t)) continue;
            using var img = rd?.Take(t) ?? t.GetImage();
            var small = VramDropLevels(img, lv);
            if (small == null) continue;
            t.SetImage(small); if (!ReferenceEquals(small, img)) small.Dispose();
            saved += b - VramTexBytes(t); n++;
            if (sw.ElapsedMilliseconds > 8) { await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); sw.Restart(); }
        }
        _vramRead.Clear();
        _vramTexSmall = total - saved < small8;
        return (n, saved);
    }

    // Textures read back without waiting: ImageTexture.GetImage stops the editor until the card has finished its frames (150 to
    // 300 ms each when video memory is full, for minutes after a big map's load). The rendering device hands the bytes over a few
    // frames later instead; the next 32 textures (at most 64 MB) are always on their way.
    sealed class VramReadJob
    {
        public bool Done; public byte[] Data; public int W, H; public Image.Format F;
        public Image Take(ImageTexture t)
        {
            if (Data == null || t.GetWidth() != W || t.GetHeight() != H || t.GetFormat() != F || Data.Length != VramTexBytes(W, H, F, true, true)) return null;
            var i = Image.CreateFromData(W, H, true, F, Data); Data = null;
            return i == null || i.IsEmpty() ? null : i;
        }
    }
    readonly Dictionary<ImageTexture, VramReadJob> _vramRead = new();
    void VramReadAhead(List<(ImageTexture t, long b)> cands, int from)
    {
        var rd = RenderingServer.GetRenderingDevice();
        if (rd == null) return;   // OpenGL
        long bytes = 0;
        for (int k = from; k < Math.Min(cands.Count, from + 32) && bytes < (64L << 20); k++)
        {
            var (t, b) = cands[k]; bytes += b;
            if (!GodotObject.IsInstanceValid(t) || _vramRead.ContainsKey(t)) continue;
            var job = new VramReadJob { W = t.GetWidth(), H = t.GetHeight(), F = t.GetFormat() };
            var tex = RenderingServer.TextureGetRdTexture(t.GetRid());
            if (!tex.IsValid || rd.TextureGetDataAsync(tex, 0, Callable.From((byte[] d) => { job.Data = d; job.Done = true; })) != Error.Ok) job.Done = true;
            _vramRead[t] = job;
        }
    }

    // Tail of ApplyGraphics2 (and the monitor): render-target reductions on top of the settings, never stored.
    void VramApplyRenderCaps()
    {
        if (_vramRenderLevel <= 0 || _vramOff) return;
        var vp = GetViewport();
        if (vp != null)
        {
            vp.Msaa3D = Viewport.Msaa.Disabled;
            if (GetWindow() is Window w) w.Msaa3D = Viewport.Msaa.Disabled;
            vp.UseTaa = false;
            if (_vramRenderLevel >= 2) vp.PositionalShadowAtlasSize = Math.Min(vp.PositionalShadowAtlasSize, 1024);
            float maxScale = _vramRenderLevel >= 3 ? 0.5f : _vramRenderLevel >= 2 ? 0.75f : 2f;
            if (vp.Scaling3DScale > maxScale) { vp.Scaling3DScale = maxScale; if (vp.Scaling3DMode == Viewport.Scaling3DModeEnum.Bilinear && !GfxCompat) vp.Scaling3DMode = Viewport.Scaling3DModeEnum.Fsr; }
        }
        if (_env != null) { _env.SsaoEnabled = false; _env.SsilEnabled = false; _env.SsrEnabled = false; if (_vramRenderLevel >= 2) _env.GlowEnabled = false; }
        if (_vramRenderLevel >= 2) RenderingServer.DirectionalShadowAtlasSetSize(1024, true);
        if (_vramRenderLevel >= 3 && _sun != null) _sun.ShadowEnabled = false;
    }

    // ---------- per-frame UI ----------
    // The view gizmo and the minimap overlay redrew every frame; each DrawCircle is a fresh GPU polygon (vertex + index
    // buffer), so once video memory was full every frame failed again. Redrawn only when what they show changed.
    (float, float, Vector2, Vector2) _gzSig;
    bool GizmoChanged()
    {
        var s = (_yaw, _pitch, _gizmo.Position, _gizmo.Size);
        if (s == _gzSig) return false;
        _gzSig = s; return true;
    }

    int _mmSig;
    bool MmOverlayChanged()
    {
        var h = new HashCode();
        h.Add(_heightSize); h.Add(_monEntries.Count); h.Add(_selection.Count); h.Add(_mmMarks.Count);
        foreach (var en in _monEntries)
        {
            if (!MonEntryLive(en)) continue;
            h.Add(en.Ins.Node.GlobalPosition); h.Add(en.Marker); h.Add(en.Icon); h.Add(_selection.Contains(en.Ins)); h.Add(en.PathSeen);
            if (en.Marker) h.Add(MonEntryName(en.Ins));
        }
        foreach (var m in _mmMarks.Values) { h.Add(m.World); h.Add(m.Yaw); h.Add(m.Color); h.Add(m.Label); }
        int sig = h.ToHashCode();
        if (sig == _mmSig) return false;
        _mmSig = sig; return true;
    }


    static int _vramErrSeen;   // every engine error (FileLogger), for the verifier
}
public partial class Main
{
}
