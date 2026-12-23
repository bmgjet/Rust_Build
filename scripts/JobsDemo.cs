using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// Job type "demo-mp4": a Rust .dem replayed over its map in the Demo Player and saved as MP4 through the cinematic
// recorder (Demo ▸ Save as MP4): map (the demo's map from the Rust maps folder, a .map, the procedural map from the demo's
// size/seed or a size/seed override, or none), camera, watched player, time range, speed, slow motion, overlays, video
// size, frame rate, codec, encoder (Windows built-in or ffmpeg), quality, frame format, max graphics and a cinematic look.
// Rendering needs a window (on Linux servers: a virtual display such as xvfb-run).
public partial class Main
{
    static readonly string[] JobDemCams = { "free", "follow", "first", "barrel", "bullet" };

    JobDef JobDemoDef()
    {
        var looks = new[] { "none" }.Concat(CinPresets.Select(p => p.Preset)).ToArray();
        var fields = new JF[]
        {
            JFile("demo", "Demo (.dem)", new[] { ".dem" }, "The Rust demo file.", "Demo", required: true),
            JFile("map", "Map", new[] { ".map" }, "auto = the demo's map from the Rust client's maps folder (else the procedural map of a procedural demo); procedural = generate it from the demo's size and seed (or map_size / map_seed); none = no terrain; or a .map file / {\"step\": id}.", "Map", false, "auto", "procedural", "none"),
            JInt("map_size", "Map size override (m)", 0, 0, 65536, "0 = the demo's map size. For map procedural (1000–6000 m), or to lay a .map out at this size.", "Map"),
            JInt("map_seed", "Procedural map seed override", 0, 0, 2147483647, "0 = the demo's seed. Used with map procedural.", "Map"),
            new JF { Key = "procgen_settings", Label = "Procedural map settings", Kind = JK.Map, Sub = JobGenSettings(), MapAllow = k => k.StartsWith("step."), Group = "Map", Tip = "Generator settings for map procedural (keys as in the procgen job's settings)." },
            JTime("start", "Start time", "Seconds or m:ss.f from the start of the demo; default = where the recording player first appears.", "Range"),
            JTime("end", "End time", "Seconds or m:ss.f; default = the end of the demo.", "Range"),
            JNum("speed", "Playback speed", 1, 0.05, 16, 0.05, "0.05 – 16× (video time = demo time / speed).", "Range"),
            JEnum("camera", "Camera", "follow", JobDemCams, "free (fixed camera, see free_camera), follow (third person), first (first person), barrel (along the weapon), bullet (follows the watched player's bullets / rockets).", "Camera"),
            JStr("player", "Watched player", "", "Name, SteamID or #index of the player the camera follows; empty = the player who recorded the demo.", "Camera"),
            JNum("follow_distance", "Follow distance (m)", 4.5, 1, 50, 0.5, null, "Camera"),
            JBool("slow_motion", "Bullet camera slow motion", true, null, "Camera"),
            JNum("bullet_slowmo", "Slow-motion factor", 0.04, 0.01, 1, 0.01, "Speed while the bullet camera follows a bullet.", "Camera"),
            new JF { Key = "free_camera", Label = "Free camera position", Kind = JK.Obj, Group = "Camera", Tip = "camera free: x / z (map coordinates, x east, z north), y height, yaw (° from north, clockwise), pitch (° down negative), fov.",
                Sub = new[] { JNum("x", "x (east)", 0, -8000, 8000, 1, unbounded: true), JNum("y", "y (height)", 100, -500, 2000, 1, unbounded: true), JNum("z", "z (north)", 0, -8000, 8000, 1, unbounded: true),
                    JNum("yaw", "Yaw (°)", 0, -360, 360, 1), JNum("pitch", "Pitch (°)", -30, -89, 89, 1), JNum("fov", "Field of view (°)", 60, 10, 120, 1) } },
            JBool("aim", "Aim pointers", true, null, "Overlays"),
            JBool("labels", "Name labels", true, null, "Overlays"),
            JBool("boxes", "Player boxes", true, null, "Overlays"),
            JBool("visibility_colors", "Colours by line of sight", true, "Green seen / red hidden / blue watched / grey down.", "Overlays"),
            JBool("terrain_los", "Terrain blocks line of sight", true, "Only when the map matches the demo.", "Overlays"),
            JBool("bullets", "Bullet tracers", true, null, "Overlays"),
            JBool("npcs", "NPCs", true, null, "Overlays"),
            JBool("resources", "Resources (trees, ores…)", true, null, "Overlays"),
            JNum("draw_distance", "Model draw distance (m)", 1200, 100, 8000, 50, null, "Overlays"),
            JInt("width", "Video width", 1280, 16, 7680, "Even number (rounded down).", "Video"),
            JInt("height", "Video height", 720, 16, 4320, "Even number (rounded down).", "Video"),
            JInt("fps", "Frame rate", 30, 1, 240, null, "Video"),
            JEnum("codec", "Codec", "h264", new[] { "h264", "h265" }, "h265 needs ffmpeg, or the HEVC extension with the Windows encoder.", "Video"),
            JEnum("encoder", "Encoder", "auto", new[] { "auto", "windows", "ffmpeg" }, "auto = Preferences ▸ Recording; windows = Windows built-in (Media Foundation, Windows only); ffmpeg = an ffmpeg program.", "Video"),
            JStr("ffmpeg", "ffmpeg program", "", "Path of ffmpeg / ffmpeg.exe; empty = Preferences ▸ Recording, else ffmpeg from PATH.", "Video"),
            JEnum("rate_mode", "Rate control", "quality", new[] { "quality", "bitrate" }, "quality = constant quality (crf, ffmpeg), bitrate = target Mbit/s.", "Video"),
            JInt("crf", "Quality (CRF, lower = better)", 18, 0, 51, null, "Video"),
            JNum("mbps", "Bitrate (Mbit/s)", 16, 0.5, 200, 0.5, null, "Video"),
            JEnum("frame_format", "Frame format while recording", "png", new[] { "png", "jpg" }, "jpg = smaller temporary frames.", "Video"),
            JBool("max_graphics", "Max graphics while recording", true, null, "Video"),
            JEnum("look", "Cinematic look", "none", looks, "Time of day / weather preset of Cinematic Mode; none = as the editor shows it.", "Video"),
            JBool("keep_frames_on_failure", "Keep the recorded frames when encoding fails", false, "They stay in the recordings folder (Cinematic Mode ▸ Video ▸ Recordings).", "Video"),
        };
        return new JobDef
        {
            Type = "demo-mp4", Title = "Demo to MP4", OutExt = ".mp4", Fields = fields, Need = _ => JobNeedRender,
            Desc = "Plays a Rust .dem in the Demo Player and records it as an MP4 video (needs a window / display).",
            Run = JobDemoRun,
            Check = (m, st) =>
            {
                double? a = st["start"] is JsonValue s ? (double)s : null, b = st["end"] is JsonValue e ? (double)e : null;
                if (a != null && b != null && b <= a) return "end must be after start";
                if (st["encoder"]?.ToString() == "windows" && !OperatingSystem.IsWindows()) return "the windows encoder exists only on Windows; use ffmpeg";
                return null;
            },
            Sample = new JsonObject { ["type"] = "demo-mp4", ["demo"] = "match.dem", ["map"] = "auto", ["output"] = "match.mp4", ["start"] = "1:00", ["end"] = "1:20", ["camera"] = "follow", ["width"] = 1280, ["height"] = 720, ["fps"] = 30 },
        };
    }

    int JobDemFindPlayer(string spec)
    {
        var ps = _dem.D.Players;
        if (string.IsNullOrWhiteSpace(spec)) return _dem.Watch;
        spec = spec.Trim();
        if (spec.StartsWith("#") && int.TryParse(spec[1..], out int ix) && ix >= 0 && ix < ps.Count) return ix;
        if (ulong.TryParse(spec, out ulong sid)) { int i = ps.FindIndex(p => p.SteamId == sid); if (i >= 0) return i; }
        int k = ps.FindIndex(p => string.Equals(p.Name, spec, StringComparison.OrdinalIgnoreCase));
        if (k < 0) k = ps.FindIndex(p => p.Name != null && p.Name.Contains(spec, StringComparison.OrdinalIgnoreCase));
        if (k >= 0) return k;
        throw new JobException(Cli.ExitInput, $"no player '{spec}' in the demo; players: {string.Join(", ", ps.Where(p => !p.Npc).Take(40).Select(p => $"#{p.Ix} {p.Name} ({p.SteamId})"))}");
    }

    async Task<JobResult> JobDemoRun(JobCtx ctx, JsonObject st, string outPath)
    {
        var f = JobDefOf("demo-mp4").Fields;
        if (DisplayServer.GetName() == "headless") throw new JobException(Cli.ExitFailed, "demo-mp4 needs a window (run without --headless; on Linux servers use a virtual display such as xvfb-run)");
        if (_cinPlaying || _encBusy) throw new JobException(Cli.ExitFailed, "a recording or encode is already running");
        string dem = JobFile(ctx, st["demo"], "demo", new[] { ".dem" });
        DemoHeaderInfo h;
        try { h = DemoFile.ReadHeader(dem); } catch (Exception e) { throw new JobException(Cli.ExitInput, $"{Path.GetFileName(dem)} is not a readable Rust demo: {e.Message}"); }
        ctx.Log($"demo {Path.GetFileName(dem)}: {(h.Procedural ? $"procedural map {h.Size} m seed {h.Seed}" : $"map {h.MapFileName} ({h.Size} m)")}, {h.LengthMs / 1000.0:F0} s");
        // ---- map
        string mapSpec = st["map"] is JsonValue mv && mv.TryGetValue(out string ms) ? ms : st["map"] == null ? "auto" : null;
        string mapPath = null;
        if (mapSpec == "auto")
        {
            mapPath = DemFindCachedMap(h);
            if (mapPath == null && !h.Procedural) throw new JobException(Cli.ExitInput, $"the demo's map {h.MapFileName} is not in the Rust client's maps folder; give \"map\" (a .map file, procedural or none)");
            if (mapPath == null) mapSpec = "procedural";
            else ctx.Log("map from the Rust maps folder: " + Path.GetFileName(mapPath));
        }
        if (mapSpec == "procedural")
        {
            long size = JobIntV(st, f, "map_size") is long s1 && s1 > 0 ? s1 : h.Size, seed = JobIntV(st, f, "map_seed") is long s2 && s2 > 0 ? s2 : h.Seed;
            if (size < 1000 || size > 6000) throw new JobException(Cli.ExitInput, $"the demo's map is {size} m; procedural maps are 1000–6000 m (set map_size, or give the .map)");
            var gen = new JsonObject { ["type"] = "procgen", ["size"] = size, ["seed"] = seed == 0 ? 1 : seed, ["finish"] = false };   // the bare generator: the map the server had
            if (st["procgen_settings"] is JsonObject ps) gen["settings"] = ps.DeepClone();
            ctx.Report(0f, $"generating the procedural map {size} m seed {seed}");
            var sub = new JobCtx { JobName = ctx.JobName, BaseDir = ctx.BaseDir, OutDir = ctx.TempDir, TempDir = ctx.TempDir, Index = ctx.Index, Count = ctx.Count, StepType = ctx.StepType, InEditor = ctx.InEditor, IntervalMs = ctx.IntervalMs };
            sub.Sink = e => { if (e["event"]?.ToString() == "progress" && e["step_pct"] is JsonValue sp) ctx.Report((float)((double)sp / 100.0 * 0.3), e["msg"]?.ToString()); else ctx.Sink(e); };
            using (ctx.Ct.Register(() => sub.Cts.Cancel()))
                mapPath = (await JobProcgenRun(sub, gen, Path.Combine(ctx.TempDir, $"demo_map_{size}_{seed}.map"))).Path;
            ctx.Check();
        }
        else if (mapSpec == null) mapPath = JobFile(ctx, st["map"], "map", new[] { ".map" });
        if (mapPath != null)
        {
            int want = JobIntV(st, f, "map_size") is long mz && mz >= 512 ? (int)mz : 0;
            _mapSizeHint = want > 0 ? want : (int)Math.Min(h.Size, 65536u);   // a map without a size of its own opens at the demo's
            try { await JobOpenMap(ctx, mapPath, 0.3f, 0.5f); } finally { _mapSizeHint = 0; }
            if (want > 0 && mapSpec != "procedural" && want != _heightSize) ApplyTerrainExtent(want, _world.size);
        }
        else if (mapSpec == "none" && _world != null && !string.IsNullOrEmpty(MapFile)) await ResetToBlankWorldAsync();
        ctx.Check();
        // ---- demo
        ctx.Report(0.5f, "reading the demo");
        _demPendingHdr = h;
        DemStartLoad(dem);
        ctx.PollSource = () => JobPollEditor(0.5f, 0.6f);
        await DemoOpenWithMap(dem, 0, null);
        ctx.PollSource = null;
        ctx.Check();
        if (_dem == null) throw new JobException(Cli.ExitInput, "the demo could not be read (see the log)");
        await JobWait(ctx, () => _dem == null || !_demWarming, () => JobPollEditor(0.6f, 0.7f));
        if (_dem == null) throw new JobException(Cli.ExitFailed, "the demo was closed while preparing");
        var s = _dem;
        // ---- settings (nothing written to the preferences)
        var vid = (_vidW, _vidH, _vidFps, _vidCodec, _vidRate, _vidCrf, _vidMbps, _vidFrameFmt, _encKind, _ffmpegPath, _cinMaxGfx, DemBulletSlowMo);
        string recDir = null; bool lookOn = false; bool ok = false;
        CinLook look = CinPresets.FirstOrDefault(p => p.Preset == JobStrV(st, f, "look"));
        try
        {
            int watch = JobDemFindPlayer(JobStrV(st, f, "player"));
            if (watch != s.Watch) DemWatch(watch);
            int cam = Math.Max(0, Array.IndexOf(JobDemCams, JobStrV(st, f, "camera")));
            if (cam != DemCamFree && s.Watch < 0) throw new JobException(Cli.ExitInput, "this camera needs a player to follow (set \"player\")");
            DemSetCam(cam);
            s.Speed = (float)JobNumV(st, f, "speed", 1);
            s.SlowMo = JobBoolV(st, f, "slow_motion"); DemBulletSlowMo = (float)JobNumV(st, f, "bullet_slowmo", 0.04);
            s.FollowDist = (float)JobNumV(st, f, "follow_distance", 4.5); s.DrawDist = (float)JobNumV(st, f, "draw_distance", 1200);
            s.Aim = JobBoolV(st, f, "aim"); s.Labels = JobBoolV(st, f, "labels"); s.Wire = JobBoolV(st, f, "boxes"); s.VisColors = JobBoolV(st, f, "visibility_colors");
            s.TerrainLos = JobBoolV(st, f, "terrain_los") && s.MapMatches; s.Bullets = JobBoolV(st, f, "bullets"); s.ShowNpcs = JobBoolV(st, f, "npcs"); s.ShowResources = JobBoolV(st, f, "resources");
            int dur = s.D.DurationMs;
            int t0 = st["start"] is JsonValue a ? (int)Math.Round((double)a * 1000) : (int)s.Ms, t1 = st["end"] is JsonValue b ? (int)Math.Round((double)b * 1000) : dur;
            t0 = Math.Clamp(t0, 0, dur); t1 = Math.Clamp(t1, 0, dur);
            if (t1 <= t0) throw new JobException(Cli.ExitInput, $"empty time range {DemTime(t0)} – {DemTime(t1)} (the demo is {DemTime(dur)} long)");
            s.In = t0; s.Out = t1;
            DemSeek(t0);
            if (cam == DemCamFree && st["free_camera"] is JsonObject fc)
            {
                var cf = f.First(x => x.Key == "free_camera").Sub;
                _cam.GlobalPosition = new Vector3((float)JobNumV(fc, cf, "x"), (float)JobNumV(fc, cf, "y", 100), -(float)JobNumV(fc, cf, "z"));
                _yaw = Mathf.DegToRad(-(float)JobNumV(fc, cf, "yaw")); _pitch = Mathf.DegToRad((float)JobNumV(fc, cf, "pitch", -30)); _cam.Fov = (float)JobNumV(fc, cf, "fov", 60);
                _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
            }
            int w = (int)JobIntV(st, f, "width", 1280), hh = (int)JobIntV(st, f, "height", 720), fps = (int)JobIntV(st, f, "fps", 30);
            _vidW = w & ~1; _vidH = hh & ~1; _vidFps = fps;
            _vidCodec = JobStrV(st, f, "codec") == "h265" ? 1 : 0;
            _vidRate = JobStrV(st, f, "rate_mode") == "bitrate" ? 1 : 0;
            _vidCrf = (int)JobIntV(st, f, "crf", 18); _vidMbps = (float)JobNumV(st, f, "mbps", 16);
            _vidFrameFmt = JobStrV(st, f, "frame_format") == "jpg" ? 1 : 0;
            _cinMaxGfx = JobBoolV(st, f, "max_graphics");
            string enc = JobStrV(st, f, "encoder");
            if (enc == "windows") _encKind = 0; else if (enc == "ffmpeg") _encKind = 1;
            if (!OperatingSystem.IsWindows()) _encKind = 1;
            string ff = JobStrV(st, f, "ffmpeg");
            if (ff.Length > 0) { ff = JobAbs(ctx, ff, ctx.BaseDir); if (!File.Exists(ff)) throw new JobException(Cli.ExitInput, "ffmpeg not found: " + ff); _ffmpegPath = ff; _ffEncCache.Clear(); }
            if (_encKind == 1)
            {
                string t = await EncTest();
                if (!t.StartsWith("OK")) throw new JobException(Cli.ExitInput, "ffmpeg: " + t);
            }
            if (look != null) { CinApplyLook(look); lookOn = true; }
            outPath ??= Path.Combine(ctx.OutDir, $"{string.Concat(Path.GetFileNameWithoutExtension(dem).Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'))}_{DemTime(t0).Replace(':', '-').Replace('.', '-')}.mp4");
            if (!outPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) outPath += ".mp4";
            _cinLastEnc = "";
            ctx.Report(0.7f, "recording");
            string r = DemRecord(outPath, _vidFps, _vidW, _vidH, s.Speed);
            if (r != "ok") throw new JobException(Cli.ExitFailed, "recording could not start: " + r);
            recDir = _recSession?.Dir;
            int frames = _recFrames;
            ctx.Log($"recording {frames} frames {_vidW}x{_vidH} @ {_vidFps} fps, demo {DemTime(t0)} – {DemTime(t1)}, camera {DemCamNames[cam]}{(s.Watch >= 0 ? " on " + s.D.Players[s.Watch].Name : "")}");
            await JobWait(ctx, () =>
            {
                if (lookOn && _cinRecording) CinLookFrame(look, _recIdx / (float)Math.Max(1, _recFps));
                return _cinLastEnc != "" && !_cinRecording && !_encBusy;
            }, () => _cinRecording ? (0.7f + 0.2f * _recIdx / Math.Max(1, _recFrames), $"recording frame {_recIdx} / {_recFrames}")
                    : _encBusy ? (0.9f + 0.1f * Math.Clamp(_encProgress, 0f, 1f), "encoding " + (_encKind == 1 ? "(ffmpeg)" : "(Windows)")) : (-1f, null));
            string res = _cinLastEnc;
            if (res == "cancelled" || res.Contains("cancelled")) throw new OperationCanceledException();
            if (!res.StartsWith("ok")) throw new JobException(Cli.ExitFailed, res.StartsWith("FAIL ") ? res[5..] : res);
            ok = true;
            var jr = new JobResult { Path = outPath };
            jr.Info["frames"] = frames; jr.Info["fps"] = _vidFps; jr.Info["width"] = _vidW; jr.Info["height"] = _vidH; jr.Info["video_seconds"] = Math.Round(frames / (double)Math.Max(1, _vidFps), 2);
            jr.Info["demo_start"] = DemTime(t0); jr.Info["demo_end"] = DemTime(t1); jr.Info["camera"] = JobDemCams[cam];
            if (s.Watch >= 0) { jr.Info["player"] = s.D.Players[s.Watch].Name; jr.Info["steamid"] = s.D.Players[s.Watch].SteamId.ToString(); }
            jr.Info["encoder"] = _encKind == 1 ? "ffmpeg" : "windows";
            return jr;
        }
        finally
        {
            if (_cinRecording) RecCancel();
            if (lookOn) CinRestoreLook();
            (_vidW, _vidH, _vidFps, _vidCodec, _vidRate, _vidCrf, _vidMbps, _vidFrameFmt, _encKind, _ffmpegPath, _cinMaxGfx, DemBulletSlowMo) = vid;
            _ffEncCache.Clear();
            if (!ok && recDir != null && !JobBoolV(st, f, "keep_frames_on_failure")) try { if (Directory.Exists(recDir)) Directory.Delete(recDir, true); } catch { }
            DemoClose();
        }
    }
}
