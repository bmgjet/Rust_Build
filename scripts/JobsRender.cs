using Godot;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// Job type "map-render": the File ▸ Export ▸ Render Map picture of a .map (terrain colours, water, roads / rails /
// rivers, monuments with names, grid) as PNG or JPEG, with every option of the Render Map window. The map is opened in
// the editor (headless is fine) because monument names and train tunnels come from the placed prefabs.
public partial class Main
{
    static readonly string[] JobRmLayers = { "terrain", "height", "splat", "biome", "topology", "alpha" };

    JobDef JobMapRenderDef()
    {
        var fields = new JF[]
        {
            JFile("map", "Map (.map)", new[] { ".map" }, "The map to render (path, base64 or {\"step\": id} of a procgen step).", "Map", required: true),
            JInt("size", "Image size (px)", 2048, 256, 8192, "Width and height of the picture.", "Image"),
            JEnum("layer", "Base layer", "terrain", JobRmLayers, "terrain (game colours), height, splat, biome, topology or alpha.", "Image"),
            JEnum("topology_layer", "Topology layer", "all", new[] { "all" }.Concat(TopologyLayerNames).ToArray(), "With layer topology: one layer only (all = every layer).", "Image"),
            JEnum("format", "Format", "auto", new[] { "auto", "png", "jpeg" }, "auto = from the output extension (.jpg = JPEG), else PNG.", "Image"),
            JNum("jpeg_quality", "JPEG quality", 0.92, 0.1, 1.0, 0.01, null, "Image"),
            JBool("margin", "Ocean margin around the map", false, "Adds the game's map-screen ocean border.", "Image"),
            JBool("border", "Border", true, null, "Image"),
            JBool("water", "Water", true, null, "Show"),
            JBool("shade", "Relief shading", true, null, "Show"),
            JBool("roads", "Roads", true, null, "Show"),
            JBool("rails", "Rails", true, null, "Show"),
            JBool("rivers", "Rivers", true, null, "Show"),
            JBool("power", "Power lines", false, null, "Show"),
            JBool("tunnels", "Train tunnels", true, null, "Show"),
            JBool("monuments", "Monument markers", true, null, "Show"),
            JBool("names", "Monument names", true, null, "Show"),
            JBool("prefabs", "Dots for other prefabs", false, null, "Show"),
            JBool("grid", "Grid", true, null, "Show"),
            JBool("grid_labels", "Grid labels", true, null, "Show"),
            JBool("light_overlay", "Light grid / names (for dark maps)", false, null, "Show"),
            JBool("biome_colors", "Biome colours", false, "Splat colours per biome.", "Colours"),
            JNum("biome_blend", "Biome blend", 0.5, 0, 1, 0.01, null, "Colours"),
            JNum("biome_contrast", "Biome contrast", 0.9, 0, 2, 0.01, null, "Colours"),
            JNum("sun_power", "Sun power", 0.65, 0, 2, 0.01, null, "Colours"),
            JNum("brightness", "Brightness", 1.05, 0, 3, 0.01, null, "Colours"),
            JNum("contrast", "Contrast", 0.94, 0, 3, 0.01, null, "Colours"),
            JNum("relief", "Relief", 1, 0, 4, 0.01, null, "Colours"),
        };
        return new JobDef
        {
            Type = "map-render", Title = "Render map image", OutExt = ".png", Fields = fields, Need = _ => JobNeedEditor,
            Desc = "Renders the top-down map picture of a .map (Render Map) as PNG or JPEG.",
            Run = JobMapRenderRun,
            Sample = new JsonObject { ["type"] = "map-render", ["map"] = "island.map", ["output"] = "island.png", ["size"] = 2048 },
        };
    }

    async Task<JobResult> JobMapRenderRun(JobCtx ctx, JsonObject st, string outPath)
    {
        var f = JobDefOf("map-render").Fields;
        string map = JobFile(ctx, st["map"], "map", new[] { ".map" });
        await JobOpenMap(ctx, map, 0f, 0.7f);
        var o = new RmOpts
        {
            Res = (int)JobIntV(st, f, "size", 2048), Base = Math.Max(0, Array.IndexOf(JobRmLayers, JobStrV(st, f, "layer"))),
            Margin = JobBoolV(st, f, "margin"), Border = JobBoolV(st, f, "border"), Water = JobBoolV(st, f, "water"), Shade = JobBoolV(st, f, "shade"),
            Roads = JobBoolV(st, f, "roads"), Rails = JobBoolV(st, f, "rails"), Rivers = JobBoolV(st, f, "rivers"), Power = JobBoolV(st, f, "power"), Tunnels = JobBoolV(st, f, "tunnels"),
            Monuments = JobBoolV(st, f, "monuments"), Names = JobBoolV(st, f, "names"), Prefabs = JobBoolV(st, f, "prefabs"), Grid = JobBoolV(st, f, "grid"), GridLabels = JobBoolV(st, f, "grid_labels"),
            LightOverlay = JobBoolV(st, f, "light_overlay"), BiomeColors = JobBoolV(st, f, "biome_colors"),
            BiomeBlend = (float)JobNumV(st, f, "biome_blend", 0.5), BiomeContrast = (float)JobNumV(st, f, "biome_contrast", 0.9), SunPower = (float)JobNumV(st, f, "sun_power", 0.65),
            Brightness = (float)JobNumV(st, f, "brightness", 1.05), Contrast = (float)JobNumV(st, f, "contrast", 0.94), Relief = (float)JobNumV(st, f, "relief", 1), Ct = ctx.Ct,
        };
        string tl = JobStrV(st, f, "topology_layer");
        o.TopoLayer = tl == "all" ? -1 : Array.IndexOf(TopologyLayerNames, tl);
        string fmt = JobStrV(st, f, "format");
        outPath ??= Path.Combine(ctx.OutDir, Path.GetFileNameWithoutExtension(map) + (fmt == "jpeg" ? ".jpg" : ".png"));
        bool jpg = fmt == "jpeg" || (fmt == "auto" && (outPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)));
        ctx.Report(0.72f, "rendering the map picture");
        var snap = RmSnapshot(o, o.Res);
        var img = await Task.Run(() => RmRender(snap, o));
        ctx.Check();
        if (img == null) throw new JobException(Cli.ExitFailed, "rendering failed");
        ctx.Report(0.95f, "saving");
        var err = jpg ? img.SaveJpg(outPath, (float)JobNumV(st, f, "jpeg_quality", 0.92)) : img.SavePng(outPath);
        if (err != Error.Ok) throw new JobException(Cli.ExitFailed, $"could not write {outPath} ({err})");
        var r = new JobResult { Path = outPath };
        r.Info["width"] = img.GetWidth(); r.Info["height"] = img.GetHeight(); r.Info["map_size"] = _heightSize; r.Info["monuments"] = snap.Monuments.Count;
        return r;
    }
}
