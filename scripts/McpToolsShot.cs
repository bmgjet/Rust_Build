using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RustBuild;

// AI assistant tool (Mcp.cs): screenshot with its own size and lens. The live capture (McpCaptureView, McpToolsMisc.cs) has
// the editor window's shape; with image_height, aspect or fov the picture is rendered once through an off-screen SubViewport whose
// Camera3D shares the main World3D and copies the editor camera (pose, near / far, cull mask, environment, attributes,
// compositor), with the viewport's 3D quality settings copied as the video recorder does (DemoRecord.cs). The viewport is freed
// after the one frame.
public partial class Main
{
    const int McpShotMax = 1920;

    static JsonObject McpShotAspectSchema => new()
    {
        ["description"] = "Width:height of an off-screen render: \"16:9\", \"4:3\", \"1:1\" or a number (1.5).",
        ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 }),
    };

    static double McpShotAspect(JsonNode n)
    {
        string s = n is JsonValue v && v.TryGetValue(out string sv) ? sv.Trim() : n?.ToJsonString() ?? "";
        double r = double.NaN;
        int c = s.IndexOfAny(new[] { ':', '/', 'x' });
        if (c > 0)
        {
            if (double.TryParse(s[..c], NumberStyles.Float, CultureInfo.InvariantCulture, out double aw) && double.TryParse(s[(c + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double ah) && ah > 0) r = aw / ah;
        }
        else if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) r = d;
        if (!double.IsFinite(r) || r < 0.1 || r > 10) throw new McpArgException("aspect must be width:height (\"16:9\", \"1:1\") or a number between 0.1 and 10");
        return r;
    }

    // Screenshots show placed prefabs at the game's view distances (View > Game View Distances rules, HideTriggers.cs), whatever
    // the graphics settings are: on low presets most prefabs stop drawing after 150 m, which looks like missing buildings.
    // The far plane is raised to the game's draw distance but never lowered, so far overviews still work. Not saved, and
    // the user's own distances are back after the picture.
    int _shotGameDist;

    static bool McpShotGameDistances(McpArgs a) => a.Str("draw_distance", "game") switch
    {
        "game" => true, "editor" => false, _ => throw new McpArgException("draw_distance must be game or editor"),
    };

    async Task<T> McpWithGameDistances<T>(bool on, Func<Task<T>> capture)
    {
        if (!on || _gameDist || _cam == null) return await capture();   // already the game's
        float far = _cam.Far;
        try
        {
            if (++_shotGameDist == 1) GfxApplyDetail();
            _cam.Far = Math.Max(far, GameDrawDist);
            return await capture();
        }
        finally
        {
            _shotGameDist--;
            if (GodotObject.IsInstanceValid(_cam)) _cam.Far = far;
            if (_shotGameDist == 0) GfxApplyDetail();
        }
    }

    async Task<McpResult> McpScreenshotOffscreen(McpArgs a)
    {
        if (_cam == null) throw new McpArgException("no camera");
        var vs = GetViewport().GetVisibleRect().Size;
        double vpAspect = vs.Y > 0 ? vs.X / vs.Y : 16.0 / 9.0;
        double? asp = a.Has("aspect") ? McpShotAspect(a.O["aspect"]) : null;
        bool hw = a.Has("width"), hh = a.Has("image_height");
        var notes = new JsonArray();
        double w, h;
        if (hw && hh) { w = a.Int("width"); h = a.Int("image_height"); if (asp != null) notes.Add((JsonNode)"aspect ignored: width and image_height are both given"); }
        else if (hh) { h = a.Int("image_height"); w = asp != null ? h * asp.Value : a.Int("width", 1024); }
        else { w = a.Int("width", 1024); h = w / (asp ?? vpAspect); }
        if (w > McpShotMax || h > McpShotMax) { double f = Math.Min(McpShotMax / w, McpShotMax / h); w *= f; h *= f; notes.Add((JsonNode)$"scaled down to fit {McpShotMax} × {McpShotMax}"); }
        int iw = Math.Clamp((int)Math.Round(w), 64, McpShotMax), ih = Math.Clamp((int)Math.Round(h), 64, McpShotMax);
        float fov = a.Has("fov") ? Mathf.Clamp(a.F("fov"), 10f, 120f) : _cam.Fov;
        bool hideUi = !a.Bool("include_ui", false);
        if (!hideUi) notes.Add((JsonNode)"the editor's windows are not part of an off-screen render (gizmos are)");
        var img = await McpWithGameDistances(McpShotGameDistances(a), () => McpCaptureOffscreen(iw, ih, fov, hideUi));
        if (img == null) return McpResult.Err("capture failed");
        var bytes = McpEncode(img, iw, a.Str("format", "jpeg"), out string mime);
        var p = _cam.GlobalPosition;
        var info = new JsonObject
        {
            ["width"] = img.GetWidth(), ["height"] = img.GetHeight(), ["fov"] = Math.Round(fov, 2), ["offscreen"] = true, ["camera"] = McpPos(p),
            ["heading"] = Math.Round(Mathf.PosMod(-Mathf.RadToDeg(_yaw), 360f), 1), ["pitch"] = Math.Round(Mathf.RadToDeg(_pitch), 1), ["grid"] = McpGrid(p.X, -p.Z),
        };
        if (notes.Count > 0) info["notes"] = notes;
        var r = McpResult.Of(info); r.AddImage(bytes, mime);
        return r;
    }

    async Task<Image> McpCaptureOffscreen(int w, int h, float fov, bool hideUi)
    {
        var main = GetViewport();
        var sv = new SubViewport
        {
            Name = "McpShotViewport", Size = new Vector2I(w, h), World3D = main.World3D, TransparentBg = false, RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,
            Msaa3D = main.Msaa3D, ScreenSpaceAA = main.ScreenSpaceAA, UseTaa = main.UseTaa, Scaling3DMode = main.Scaling3DMode, Scaling3DScale = main.Scaling3DScale,
            PositionalShadowAtlasSize = main.PositionalShadowAtlasSize, PositionalShadowAtlas16Bits = main.PositionalShadowAtlas16Bits, MeshLodThreshold = main.MeshLodThreshold,
            UseDebanding = main.UseDebanding, UseOcclusionCulling = main.UseOcclusionCulling, HandleInputLocally = false, GuiDisableInput = true,
        };
        var cam = new Camera3D
        {
            Name = "McpShotCamera", Near = _cam.Near, Far = _cam.Far, Fov = fov, KeepAspect = _cam.KeepAspect, Projection = _cam.Projection, Size = _cam.Size,
            HOffset = _cam.HOffset, VOffset = _cam.VOffset, Environment = _cam.Environment, Attributes = _cam.Attributes, Compositor = _cam.Compositor,
            CullMask = hideUi ? _cam.CullMask & ~GizmoLayer & ~CinVizLayer : _cam.CullMask,
        };
        sv.AddChild(cam);
        if (_uwMat != null && _uwLayer != null && _uwLayer.Visible)   // under water: the same tint the view has
        {
            var uwl = new CanvasLayer { Layer = -1 };
            var uw = new ColorRect { Material = _uwMat, MouseFilter = Control.MouseFilterEnum.Ignore };
            uw.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            uwl.AddChild(uw); sv.AddChild(uwl);
        }
        Image img = null;
        bool gz = hideUi && _gzRoot != null && GodotObject.IsInstanceValid(_gzRoot) && _gzRoot.Visible;
        void Quiet() { if (gz) _gzRoot.Visible = false; }   // per-frame code re-shows the gizmo
        AddChild(sv);
        RenderingServer.FramePreDraw += Quiet;
        try
        {
            cam.GlobalTransform = _cam.GlobalTransform;
            cam.Current = true;
            Quiet();
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            cam.GlobalTransform = _cam.GlobalTransform;   // the pose after this frame's camera code
            sv.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            await ToSignal(RenderingServer.Singleton, RenderingServerInstance.SignalName.FramePostDraw);
            img = sv.GetTexture().GetImage();
        }
        finally
        {
            RenderingServer.FramePreDraw -= Quiet;
            if (gz && GodotObject.IsInstanceValid(_gzRoot)) _gzRoot.Visible = true;
            sv.QueueFree();
        }
        if (img == null || img.IsEmpty()) return null;
        img.Convert(Image.Format.Rgb8);
        return img;
    }
}
