using Godot;
using System;

namespace RustBuild;

// The ground's eight layer textures (colour with height in alpha, normals) belong to the client, not to the map: they are read
// once and used again for every map opened. The first read runs on a worker while the start splash plays.
public partial class Main
{
    byte[][] _tlAlbedo; int[] _tlSize; (byte[] top, byte[] all)[] _tlPixels;   // colour as decoded; pixels ready to upload (dropped once uploaded)
    ImageTexture[] _tlTex; Godot.Texture2D[] _tlNrm;
    int _tlCap = -1;

    int TerrLayerCap => Math.Clamp(Math.Min(_gfx.TerrainTex, VramTerrainCap), 128, 4096);

    // The decoded layers, from the cache when the texture size setting is still the same. Returns how many of the 8 there are.
    int TerrLayersGet(out byte[][] albedo, out int[] size)
    {
        int cap = TerrLayerCap;
        if (_tlAlbedo == null || _tlCap != cap)
        {
            _tlAlbedo = null; _tlPixels = null; _tlTex = null; _tlNrm = null; _tlCap = cap;
            albedo = new byte[8][]; size = new int[8];
            int ok = DecodeLayerSet(LayerTexNames, albedo, size);
            if (ok < 8) return ok;
            _tlAlbedo = albedo; _tlSize = size;
        }
        albedo = _tlAlbedo; size = _tlSize;
        return 8;
    }

    // Each layer with its height in alpha and its mip chain, made on worker threads.
    (byte[] top, byte[] all)[] TerrLayerPixels(byte[][] albedo, int[] size)
    {
        if (_tlPixels != null && albedo == _tlAlbedo) return _tlPixels;
        TerrainLayerHeights();   // (read once here: the workers below only use them)
        var lay = new (byte[] top, byte[] all)[8];
        System.Threading.Tasks.Parallel.For(0, 8, j =>
        {
            int sz = size[j];
            byte[] d = albedo[j];
            if (d.Length > sz * sz * 4) d = d[..(sz * sz * 4)]; // DDS GetData() carries mip chain; CreateFromData wants mip0 only
            var top = TerrainLayerWithHeight(j, d, sz);
            lay[j] = (top, IsPo2(sz) ? MipChain(top, sz, 4) : null);
        });
        return lay;
    }

    // The eight colour textures for the ground shader.
    ImageTexture[] TerrLayerTextures(byte[][] albedo, int[] size)
    {
        if (_tlTex != null && albedo == _tlAlbedo) return _tlTex;
        var lay = TerrLayerPixels(albedo, size);
        var res = new ImageTexture[8];
        for (int j = 0; j < 8; j++)
        {
            int sz = size[j];
            var img = Image.CreateFromData(sz, sz, lay[j].all != null, Image.Format.Rgba8, lay[j].all ?? lay[j].top); // Rust layer albedo bytes are sRGB; source_color sampler converts to linear; a = height
            res[j] = ImageTexture.CreateFromImage(img);
            TexCheckNoteLayer(j, res[j], lay[j].top, sz);   // TexCheck.cs: compared with what the graphics card holds after the load
        }
        _tlPixels = null;
        if (albedo == _tlAlbedo) _tlTex = res;
        return res;
    }

    // PerfBootPrefetch hook (worker, the client's files are open, nothing else reads them yet).
    void TerrLayersPrefetch()
    {
        try { if (TerrLayersGet(out var a, out var s) == 8) _tlPixels = TerrLayerPixels(a, s); }
        catch (Exception ex) { _tlAlbedo = null; _tlPixels = null; GD.PrintErr($"[boot] ground textures not read ahead: {ex.Message}"); }   // the load reads them itself
    }
}
