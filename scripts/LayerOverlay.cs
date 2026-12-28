using Godot;
using Color = Godot.Color;

namespace RustBuild;

// Paint overlays: while the Terrain Painter is active with Layer = Biome the terrain is tinted by the
// biome map, with Layer = Topology the selected topology bit is drawn in red. Colours/opacities are the standard
// Terrain_Biome / Terrain_Topology overlay materials. Drawn as a MaterialOverlay pass on the
// terrain chunks (same geometry → no z-fighting) and refreshed live while painting and after undo/redo.
public partial class Main
{
    const string LayerOverlayShader = @"
shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled, fog_disabled;
uniform sampler2D biome_tex : filter_linear;
uniform sampler2D topo_tex : filter_nearest;
uniform sampler2D ctopo_tex : filter_nearest;
uniform int mode = 0;
uniform int bit = 0;
uniform float map_half = 2048.0;
uniform float map_size = 4096.0;
uniform vec4 arid_col : source_color = vec4(0.376, 0.071, 0.110, 1.0);
uniform vec4 temperate_col : source_color = vec4(0.089, 0.353, 0.089, 1.0);
uniform vec4 tundra_col : source_color = vec4(0.272, 0.213, 0.094, 1.0);
uniform vec4 arctic_col : source_color = vec4(0.118, 0.118, 0.553, 1.0);
uniform vec4 jungle_col : source_color = vec4(0.255, 0.305, 0.142, 1.0);
uniform vec4 topo_col : source_color = vec4(0.376, 0.071, 0.110, 1.0);
uniform float opacity = 0.6;
varying vec3 wp;
" + TerrainDetailGlsl + @"
void vertex() { wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz; }
void fragment() {
	if (detail_cut(wp)) discard;   // the full-res patch draws its own overlay (TerrainDetail.cs)
	vec2 uv = (wp.xz + vec2(map_half)) / map_size;
	if (mode == 1) {
		vec4 b = texture(biome_tex, uv);
		float j = clamp(1.0 - (b.r + b.g + b.b + b.a), 0.0, 1.0);
		vec3 c = arid_col.rgb * b.r + temperate_col.rgb * b.g + tundra_col.rgb * b.b + arctic_col.rgb * b.a + jungle_col.rgb * j;
		ALBEDO = c / max(b.r + b.g + b.b + b.a + j, 0.001);
		ALPHA = opacity;
	} else if (mode == 3 || mode == 5 || mode == 6) {
		vec4 c = texture(ctopo_tex, uv);
		if (c.a < 0.01) discard;
		ALBEDO = c.rgb;
		ALPHA = opacity * c.a;
	} else {
		ivec2 sz = textureSize(topo_tex, 0);
		ivec2 p = clamp(ivec2(uv * vec2(sz)), ivec2(0), sz - ivec2(1));
		vec4 t = texelFetch(topo_tex, p, 0);
		int ch = bit / 8;
		float v = ch == 0 ? t.r : (ch == 1 ? t.g : (ch == 2 ? t.b : t.a));
		if (((int(round(v * 255.0)) >> (bit % 8)) & 1) == 0) discard;
		ALBEDO = topo_col.rgb;
		ALPHA = opacity;
	}
}";

    ShaderMaterial _ovMat;
    ImageTexture _ovBiomeTex, _ovTopoTex;
    int _ovMode, _ovBit = -1;       // applied state (0 off, 1 biome, 2 topology)
    MeshInstance3D[,] _ovChunks;
    bool _ovDirty = true;
    int _ovUndoTop = -1, _ovUndoCount = -1;
    double _ovNextLive;

    void WaterViewsTick()
    {
        UpdateLayerOverlay();
        VolumeViewsTick();
        WaterMapTick();   // WaterMapEditor.cs
        DeepSeaZoneTick();   // DeepSeaZone.cs: View ▸ Overlays ▸ DeepSea Zone
        SyncWaterBodyVisibility();
    }

    void MarkLayerOverlayDirty() => _ovDirty = true;

    int DesiredOverlayMode()
    {
        if (_chunks == null || _layerViewOn) return 0;
        if (DigOverlayWanted()) return 5;   // DigLoot.cs: dig loot areas while their window is open
        if (BsOverlayWanted()) return 6;   // BeachSpawnAreas.cs: View ▸ Overlays ▸ Beach Spawn Areas
        if (!_paintMode) return 0;   // the Terrain Painter panel is shown exactly while _paintMode is on
        if (_paintLayerType == 1 && _biomeMap?.data != null && _biomeRes >= 2) return 1;
        if (_paintLayerType == 3 && _topo != null && _topoRes >= 2) return 2;
        if (_paintLayerType == 4 && CustopActive?.grid != null) return 3;   // CustomTopoNames.cs: named bits in their colours
        return 0;
    }

    void UpdateLayerOverlay()
    {
        int mode = DesiredOverlayMode();
        int bit = mode >= 2 ? System.Math.Clamp(_paintLayer, 0, 30) : -1;
        if (mode == 0)
        {
            if (_ovMode != 0) { ApplyOverlayToChunks(null); _ovMode = 0; GD.Print("[overlay] off"); }
            OverlayDetailSync();
            return;
        }
        if (_undoTop != _ovUndoTop || _undoStack.Count != _ovUndoCount) { _ovUndoTop = _undoTop; _ovUndoCount = _undoStack.Count; _ovDirty = true; }
        double now = Time.GetTicksMsec() / 1000.0;
        if (_painting && now >= _ovNextLive) { _ovNextLive = now + 0.12; _ovDirty = true; }
        if (mode == 3) { var sg = CustopOverlaySig(); if (sg != _ovCtSig) { _ovCtSig = sg; _ovDirty = true; } }
        if (mode == 5) { var sg = DigOverlaySig(); if (sg != _digOvSig) { _digOvSig = sg; _ovDirty = true; } }   // DigLoot.cs
        if (mode == 6) { var sg = BsOverlaySig(); if (sg != _bsOvSig) { _bsOvSig = sg; _ovDirty = true; } }   // BeachSpawnAreas.cs
        bool changed = mode != _ovMode || bit != _ovBit || !ReferenceEquals(_ovChunks, _chunks);
        if (_ovMat == null)
        {
            _ovMat = new ShaderMaterial { Shader = new Godot.Shader { Code = LayerOverlayShader }, RenderPriority = 1 };
            _ovDirty = true;
        }
        if (_ovDirty || changed)
        {
            if (mode == 1) RefreshOverlayBiome(); else if (mode == 3) RefreshOverlayCustomTopo(); else if (mode == 5) DigRefreshOverlay(); else if (mode == 6) BsRefreshOverlay(); else RefreshOverlayTopo();
            _ovDirty = false;
        }
        if (changed)
        {
            _ovMat.SetShaderParameter("mode", mode);
            _ovMat.SetShaderParameter("bit", System.Math.Max(0, bit));
            _ovMat.SetShaderParameter("opacity", mode == 1 ? 0.608f : 0.632f);
            ApplyOverlayToChunks(_ovMat);
            if (mode != _ovMode || bit != _ovBit) GD.Print($"[overlay] {(mode == 1 ? "biome" : "topology bit " + bit)}");
            _ovMode = mode; _ovBit = bit; _ovChunks = _chunks;
        }
        _ovMat.SetShaderParameter("map_half", _heightSize * 0.5f);
        _ovMat.SetShaderParameter("map_size", _heightSize);
        OverlayDetailSync();
    }

    // The overlay also goes on the full-res terrain patch around the camera, and the chunk overlay is cut where the patch
    // draws: the chunks are discarded there, so their overlay showed only where the coarse chunk surface lay above the
    // full-res ground (painted biome / topology looked patchy near the camera).
    void OverlayDetailSync()
    {
        var want = _ovMode != 0 ? _ovMat : null;
        if (_tdMesh != null && GodotObject.IsInstanceValid(_tdMesh) && _tdMesh.MaterialOverlay != want) _tdMesh.MaterialOverlay = want;
        _ovMat?.SetShaderParameter("detail_rect", _tdShown ? _tdRect : new Vector4(1, 1, 0, 0));
    }

    void ApplyOverlayToChunks(Godot.Material m)
    {
        if (_chunks == null) return;
        foreach (var c in _chunks) if (c != null && GodotObject.IsInstanceValid(c)) c.MaterialOverlay = m;
    }

    void RefreshOverlayBiome()
    {
        int br = _biomeRes, bp = br * br, chans = System.Math.Min(4, _biomeChannels);
        var data = _biomeMap.data;
        if (data == null || data.Length < bp * chans) return;
        var bd = new byte[bp * 4];
        for (int c = 0; c < chans; c++) { int o = c * bp; for (int i = 0; i < bp; i++) bd[i * 4 + c] = data[o + i]; }
        var img = Image.CreateFromData(br, br, false, Image.Format.Rgba8, bd);
        if (_ovBiomeTex != null && _ovBiomeTex.GetWidth() == br) _ovBiomeTex.Update(img); else _ovBiomeTex = ImageTexture.CreateFromImage(img); img.Dispose();
        _ovMat.SetShaderParameter("biome_tex", _ovBiomeTex);
    }

    void RefreshOverlayTopo()
    {
        int tr = _topoRes;
        if (_topo == null || _topo.Length != tr * tr) return;
        var bytes = new byte[tr * tr * 4];
        System.Buffer.BlockCopy(_topo, 0, bytes, 0, bytes.Length);   // little-endian: R = bits 0-7, G = 8-15, B = 16-23, A = 24-31
        var img = Image.CreateFromData(tr, tr, false, Image.Format.Rgba8, bytes);
        if (_ovTopoTex != null && _ovTopoTex.GetWidth() == tr) _ovTopoTex.Update(img); else _ovTopoTex = ImageTexture.CreateFromImage(img); img.Dispose();
        _ovMat.SetShaderParameter("topo_tex", _ovTopoTex);
    }

}
