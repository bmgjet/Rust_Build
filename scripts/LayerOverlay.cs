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
		if (texelFetch(topo_tex, p, 0).r < 0.5) discard;   // the selected topology alone
		ALBEDO = topo_col.rgb;
		ALPHA = opacity;
	}
}";

    ShaderMaterial _ovMat;
    LiveTex _ovBiomeTex, _ovTopoTex;   // LiveTex.cs; the biome overlay shares the ground's own biome texture when there is one
    int _ovR0 = int.MaxValue, _ovR1 = -1, _ovC0 = int.MaxValue, _ovC1 = -1; ulong _ovOffMs;
    int _ovMode, _ovBit = -1;       // applied state (0 off, 1 biome, 2 topology)
    MeshInstance3D[,] _ovChunks;
    bool _ovDirty = true;
    int _ovUndoTop = -1, _ovUndoCount = -1;
    double _ovNextLive;

    void WaterViewsTick()
    {
        WaterBuildTick();   // WaterBuild.cs
        UpdateLayerOverlay();
        VolumeViewsTick();
        WaterMapTick();   // WaterMapEditor.cs
        DeepSeaZoneTick();   // DeepSeaZone.cs: View ▸ Overlays ▸ DeepSea Zone
        SyncWaterBodyVisibility();
    }

    void MarkLayerOverlayDirty() => _ovDirty = true;
    // A brush changed these topology cells: only they are sent to the overlay texture.
    void OverlayTouched(int r0, int r1, int c0, int c1) { _ovR0 = System.Math.Min(_ovR0, r0); _ovR1 = System.Math.Max(_ovR1, r1); _ovC0 = System.Math.Min(_ovC0, c0); _ovC1 = System.Math.Max(_ovC1, c1); }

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
            if (_ovMode != 0) { ApplyOverlayToChunks(null); _ovMode = 0; _ovOffMs = Time.GetTicksMsec(); GD.Print("[overlay] off"); }
            if ((_ovTopoTex != null || _ovBiomeTex != null || _ovCtTex != null) && Time.GetTicksMsec() - _ovOffMs > 20000)   // not used for a while: let go
            { _ovTopoTex?.Drop(); _ovBiomeTex?.Drop(); _ovTopoTex = _ovBiomeTex = null; _ovCtTex = null; if (_ovMat != null) { DeferredFree.Keep(_ovMat); _ovMat = null; } _ovDirty = true; }
            OverlayDetailSync();
            return;
        }
        if (_undoTop != _ovUndoTop || _undoStack.Count != _ovUndoCount) { _ovUndoTop = _undoTop; _ovUndoCount = _undoStack.Count; _ovDirty = true; }
        double now = Time.GetTicksMsec() / 1000.0;
        bool touched = _ovR0 <= _ovR1 && _ovC0 <= _ovC1;
        if (touched && mode == 2 && !_ovDirty && _ovTopoTex != null && _ovTopoTex.Res == _topoRes && _ovBit == bit) _ovTopoTex.Update(_ovR0, _ovR1, _ovC0, _ovC1);
        else if (touched && mode == 3 && now >= _ovNextLive) { _ovNextLive = now + 0.12; _ovDirty = true; }
        else if (touched && mode == 3) touched = false;   // sent with the next one
        if (touched) { _ovR0 = _ovC0 = int.MaxValue; _ovR1 = _ovC1 = -1; }
        if (mode == 1 && _painting && _ovBiomeTex != null && now >= _ovNextLive) { _ovNextLive = now + 0.12; _ovDirty = true; }   // no ground texture to share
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
        if (_terrainSplatMat != null && _biomeTex?.Tex != null && _biomeTex.Res == _biomeRes) { _ovBiomeTex?.Drop(); _ovBiomeTex = null; _ovMat.SetShaderParameter("biome_tex", _biomeTex.Tex); return; }
        if (_biomeMap.data == null || _biomeMap.data.Length < _biomeRes * _biomeRes * System.Math.Min(4, _biomeChannels)) return;
        if (_ovBiomeTex != null && _ovBiomeTex.Res == _biomeRes) _ovBiomeTex.Update();
        else { _ovBiomeTex?.Drop(); _ovBiomeTex = new LiveTex(_biomeRes, 4, (r, c0, c1, to) => PackPlanes(_biomeMap.data, _biomeRes, 0, System.Math.Min(4, _biomeChannels), r, c0, c1, to)); }
        _ovMat.SetShaderParameter("biome_tex", _ovBiomeTex.Tex);
    }

    void RefreshOverlayTopo()
    {
        int tr = _topoRes;
        if (_topo == null || _topo.Length != tr * tr) return;
        if (_ovTopoTex != null && _ovTopoTex.Res == tr) _ovTopoTex.Update();
        else
        {
            _ovTopoTex?.Drop();
            _ovTopoTex = new LiveTex(tr, 1, (r, c0, c1, to) =>
            {
                int b = 1 << System.Math.Clamp(_paintLayer, 0, 30), o = r * _topoRes; var t = _topo;
                for (int c = c0; c <= c1; c++) to[c - c0] = (t[o + c] & b) != 0 ? (byte)255 : (byte)0;
            });
        }
        _ovMat.SetShaderParameter("topo_tex", _ovTopoTex.Tex);
    }
}
