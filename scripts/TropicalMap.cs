using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using ASM2D = AssetStudio.Texture2D;

namespace RustBuild;

// tropic34: Tools ▸ Map ▸ Tropical Map. The game's replicated convar deepsea.terrain_everywhere ("Applies the deep sea terrain
// config and foliage to the whole map") draws the whole map with the deep-sea islands' look: the client's "Terrain4-Tropical"
// TerrainConfig (splat 1 Snow → "Sand Flat" sand2_bc, splat 2 Sand → "Sand Waves" sand3_bc, white tints, its own per-layer
// tiling and biome tints: TerrainOverride.cs TropicalTint / TropicalTiling) and the ocean's shallow water from the
// OceanVariantMaterial "ocean_tropical_shore" (content.bundle; values below: colour, extinction, fade-in 15 → -4 m).
// Stored like the other map editor does: entry "tropical" (one byte) in the protected data block when the map has one,
// otherwise <tropical on="1"/> in the RustBuild data blob. The server extension sets the convar from the block;
// RustBuildHelper (feature tropical) sets it from either when it is still off and puts it back on unload.
// Editor: terrain layers 1/2 swapped to the tropical sand (splat shader), tropical tints / tiling, ocean shallows from the
// shore variant, sea a little bluer, sun a little brighter. One undo step, co-op item kind "tropic".
public partial class Main
{
    bool _tropic;
    readonly object CoopTropicKey = new();
    const float TropicSunMul = 1.12f, TropicAmbMul = 1.15f;
    // ocean_tropical_shore (sRGB as stored; the game converts to linear): color, waterExtinction, fadeInBegin / fadeInEnd
    static readonly Color TropicShore = new(0.25f, 0.70f, 0.88f);   // the game's 0.467 / 0.719 / 0.847 at alpha 0.255, made opaque for our water: matched to the user's screenshots
    static readonly Vector3 TropicExt = new(0.5961f, 0.4667f, 0.2980f);
    static readonly Color TropicDeep = new(0.10f, 0.22f, 0.42f);   // open sea in the user's screenshots: bluer than our default
    static readonly string[] TropicLayerNames = { "-", "sand2_bc", "sand3_bc", "-", "-", "-", "-", "-" };
    static readonly string[] TropicNrmNames = { "sand2_nrm", "sand3_nrm" };
    Godot.Texture2D[] _tropTex, _tropNrm;
    ShaderMaterial _tropMat; Variant[] _tropWorld;   // the splat material's own layer 1/2 textures, tiling, tints

    sealed class TropicOp : IUndoable
    {
        readonly Main m; readonly bool on;
        public string Label => on ? "tropical map on" : "tropical map off";
        public TropicOp(Main m, bool on) { this.m = m; this.on = on; }
        public void DoUndo() => m.TropicApply(!on);
        public void DoRedo() => m.TropicApply(on);
    }

    public string TropicSet(bool on)
    {
        if (_world == null) return "fail no map";
        if (_tropic == on) return "ok";
        var op = new TropicOp(this, on); op.DoRedo(); Push(op);
        Notify(on ? "Tropical map on: white sand and clear blue shallows (saved with the map; the server plugin turns it on in game)" : "Tropical map off", LogNotice, null, true);
        return "ok";
    }

    void TropicApply(bool on)
    {
        _tropic = on;
        if (PdHasBlock && _pd?.Plain != null) _pdTropical = on;   // Map Data window row
        TropicVisuals();
    }

    void TropicVisuals()
    {
        if (_terrainSplatMat != null) { TropicTerrain(_terrainSplatMat); SyncTerrainLayerMats(); }
        if (_waterNode != null && IsInstanceValid(_waterNode))
        {
            if (_waterNode.MaterialOverride is ShaderMaterial wm) TropicWater(wm);
            foreach (var c in _waterNode.GetChildren()) if (c is MeshInstance3D mi && mi.MaterialOverride is ShaderMaterial sm) TropicWater(sm);
        }
        if (_sun != null && _env != null) ApplyTimeOfDay();
    }

    // ---------------------------------------------------------------- look
    // Hook (BuildTerrainSplatMaterial, after ApplyTerrainOverlay) and on toggle: tropical terrain config on / off.
    void TropicTerrain(ShaderMaterial mat)
    {
        if (mat == null) return;
        if (!ReferenceEquals(_tropMat, mat))
        {
            if (!_tropic) return;
            _tropMat = mat;
            _tropWorld = new[] { mat.GetShaderParameter("tex1"), mat.GetShaderParameter("tex2"), mat.GetShaderParameter("nrm1"), mat.GetShaderParameter("nrm2"), mat.GetShaderParameter("tiling"), mat.GetShaderParameter("tints") };
        }
        if (!_tropic)
        {
            string[] k = { "tex1", "tex2", "nrm1", "nrm2", "tiling", "tints" };
            for (int i = 0; i < k.Length; i++) mat.SetShaderParameter(k[i], _tropWorld[i]);
            return;
        }
        TropicLoadTextures();
        if (_tropTex[1] != null) mat.SetShaderParameter("tex1", _tropTex[1]);
        if (_tropTex[2] != null) mat.SetShaderParameter("tex2", _tropTex[2]);
        if (_tropNrm[0] != null && _tropNrm[1] != null) { mat.SetShaderParameter("nrm1", _tropNrm[0]); mat.SetShaderParameter("nrm2", _tropNrm[1]); }
        var til = new Godot.Collections.Array(); foreach (var t in TropicalTiling) til.Add(t);
        var tints = new Godot.Collections.Array();
        for (int l = 0; l < 8; l++) for (int b = 0; b < 5; b++) tints.Add(new Vector3(TintLin(TropicalTint[l][b][0]), TintLin(TropicalTint[l][b][1]), TintLin(TropicalTint[l][b][2])));
        mat.SetShaderParameter("tiling", til);
        mat.SetShaderParameter("tints", tints);
    }

    void TropicLoadTextures()
    {
        if (_tropTex != null) return;
        _tropTex = new Godot.Texture2D[8]; _tropNrm = new Godot.Texture2D[2];
        try
        {
            var raw = new byte[8][]; var size = new int[8];
            DecodeLayerSet(TropicLayerNames, raw, size);
            for (int j = 1; j <= 2; j++)
            {
                if (raw[j] == null || size[j] < 2) continue;
                int sz = size[j]; byte[] d = raw[j];
                if (d.Length > sz * sz * 4) d = d[..(sz * sz * 4)];
                TerrainLayerHeights();   // TerrainOverlay.cs
                var img = Image.CreateFromData(sz, sz, false, Image.Format.Rgba8, TerrainLayerWithHeight(j, d, sz));   // height of the layer it replaces (overlay blend)
                if (IsPo2(sz)) img.GenerateMipmaps();
                _tropTex[j] = ImageTexture.CreateFromImage(img);
            }
            var found = bundles.FindTexturesByName(new HashSet<string>(TropicNrmNames, System.StringComparer.OrdinalIgnoreCase));
            for (int j = 0; j < 2; j++)
                if (found.TryGetValue(TropicNrmNames[j], out var e) && bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) is ASM2D nt) _tropNrm[j] = BuildNormalTexture(nt);
            GD.Print($"[tropic] tropical sand: flat {(_tropTex[1] != null ? size[1] + "²" : "missing")}, waves {(_tropTex[2] != null ? size[2] + "²" : "missing")}, normals {(_tropNrm[0] != null && _tropNrm[1] != null ? "yes" : "no")}");
        }
        catch (System.Exception ex) { GD.PrintErr($"[tropic] tropical sand textures: {ex.Message}"); }
    }

    // Hook (MakeWaterMaterial, ocean) and on toggle.
    void TropicWater(ShaderMaterial m)
    {
        if (m == null) return;
        m.SetShaderParameter("tropical", _tropic ? 1f : 0f);
        m.SetShaderParameter("trop_color", TropicShore);
        m.SetShaderParameter("trop_deep", TropicDeep);
        m.SetShaderParameter("trop_ext", TropicExt);
        m.SetShaderParameter("trop_fade", new Vector2(15f, -4f));
    }

    // Hook (ApplyTimeOfDay, before EnvFxBase): the brighter tropical light.
    void TropicLight()
    {
        if (!_tropic || _sun == null || _env == null) return;
        _sun.LightEnergy *= TropicSunMul;
        _env.AmbientLightEnergy *= TropicAmbMul;
    }

    // ---------------------------------------------------------------- map data
    // Hook (LoadMapExt): null = start of every load (protected block value), then the RustBuild data root when present.
    void TropicLoadXml(XElement root)
    {
        if (root == null) _tropic = _pdTropical == true;
        else if (!(_pd?.Plain != null && _pdTropical.HasValue) && root.Element("tropical") is XElement e) _tropic = PF(e.Attribute("on"), 1f) != 0f;
        else return;
        if (root == null || _tropic) GD.Print($"[tropic] tropical map: {(_tropic ? "on" : "off")}{(_pdTropical.HasValue ? " (protected data)" : root != null ? " (RustBuild data)" : "")}");
        TropicVisuals();
    }

    // Hook (PdWriteBlob, before Build): the protected block carries the value (as the other editor writes it).
    void TropicWriteBlock(List<ProtectedEntry> plain)
    {
        if (_tropic || plain.Any(e => e.name == ProtectedData.Tropical)) PdSetBlock(plain, ProtectedData.Tropical, new byte[] { (byte)(_tropic ? 1 : 0) });
    }

    // Hook (WriteMapExtBlob): maps without a written protected block keep it in the RustBuild data.
    int TropicWriteXml(XElement root)
    {
        if (!_tropic || _pd?.Plain != null) return 0;
        root.Add(new XElement("tropical", new XAttribute("on", 1)));
        return 1;
    }

    // ---------------------------------------------------------------- co-op (item kind "tropic": one item while on)
    byte[] CoopTropicBytes() => _tropic ? new byte[] { 1 } : null;
    void CoopRebuildTropic(List<CoopMerge> merged)
    {
        bool on = merged.Count > 0 && merged[0].D != null && merged[0].D.Length > 0 && merged[0].D[0] != 0;
        if (on != _tropic) TropicApply(on);
    }


    string TropicFileInfo(WorldData w)
    {
        string blk = "absent";
        var pb = ProtectedData.FindBlob(w);
        if (pb != null)
        {
            var c = ProtectedData.Parse(pb.data);
            bool locked = ProtectedData.IsLocked(c);
            string pw = locked ? PdKnownFor(c) : null;   // a password used this session (the editor's own save)
            var t = locked && pw == null ? null : ProtectedData.Decrypt(c, pw).LastOrDefault(e => e.name == ProtectedData.Tropical)?.data;
            blk = locked && pw == null ? "locked" : (t == null ? "block-no-entry" : $"block={t[0]}") + (locked ? " (password protected)" : "");
        }
        var ext = FindExtBlob(w, w.prefabs.Count);
        string xml = ext == null ? null : ExtDecompress(ext.data);
        bool inXml = xml != null && XDocument.Parse(xml).Root?.Element("tropical") != null;
        return $"protected:{blk} rustbuilddata:{(inXml ? "tropical" : ext == null ? "absent" : "no-entry")}";
    }
}
