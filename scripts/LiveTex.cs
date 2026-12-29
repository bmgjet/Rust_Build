using Godot;
using System;
using System.Threading.Tasks;

namespace RustBuild;

// A map-sized texture (ground splat, biome, holes, topology overlay) that a brush can change in part. Godot only replaces whole
// textures: every step of a stroke sent four pictures of the whole map (4 × 16 MB on a 2048² map) to the graphics card ten
// times a second and kept a copy of each in memory for it. Here the painted rectangle alone is packed, uploaded to a small
// texture and copied into place on the card. The Compatibility renderer has no such copy: whole pictures, as before.
public sealed class LiveTex
{
    public delegate void PackRow(int row, int c0, int c1, Span<byte> to);   // cells c0..c1 of one row

    public Texture2D Tex { get; private set; }
    public readonly int Res, Bpp;
    readonly PackRow _pack; readonly Image.Format _f;
    Rid _rd; ImageTexture _img; byte[] _cpu;
    public static bool Whole;   // force whole pictures (checks)
    public long Sent;

    public LiveTex(int res, int bpp, PackRow pack)
    {
        Res = res; Bpp = bpp; _pack = pack; _f = bpp == 4 ? Image.Format.Rgba8 : Image.Format.L8;
        var data = Pack(0, res - 1, 0, res - 1);
        var rd = Whole ? null : RenderingServer.GetRenderingDevice();
        if (rd != null)
        {
            _rd = Make(rd, res, res, data, RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanCopyToBit | RenderingDevice.TextureUsageBits.CanCopyFromBit | RenderingDevice.TextureUsageBits.CanUpdateBit);
            if (_rd.IsValid) { Tex = new Texture2Drd { TextureRdRid = _rd }; return; }
        }
        _cpu = data;
        using var img = Image.CreateFromData(res, res, false, _f, data);
        Tex = _img = ImageTexture.CreateFromImage(img);
    }

    Rid Make(RenderingDevice rd, int w, int h, byte[] data, RenderingDevice.TextureUsageBits use)
    {
        using var f = new RDTextureFormat { Width = (uint)w, Height = (uint)h, Format = Bpp == 4 ? RenderingDevice.DataFormat.R8G8B8A8Unorm : RenderingDevice.DataFormat.R8Unorm, UsageBits = use };
        using var v = new RDTextureView();
        var layers = new Godot.Collections.Array<byte[]> { data }; var made = rd.TextureCreate(f, v, layers);
        GC.KeepAlive(layers);   // MeshSurfaces.cs: not freed during the call
        return made;
    }

    byte[] Pack(int r0, int r1, int c0, int c1)
    {
        int w = (c1 - c0 + 1) * Bpp; var d = new byte[w * (r1 - r0 + 1)];
        if (r1 - r0 < 16) for (int r = r0; r <= r1; r++) _pack(r, c0, c1, d.AsSpan((r - r0) * w, w));
        else Parallel.For(r0, r1 + 1, r => _pack(r, c0, c1, d.AsSpan((r - r0) * w, w)));
        return d;
    }

    public void Update() => Update(0, Res - 1, 0, Res - 1);
    public void Update(int r0, int r1, int c0, int c1)
    {
        r0 = Math.Max(0, r0); c0 = Math.Max(0, c0); r1 = Math.Min(Res - 1, r1); c1 = Math.Min(Res - 1, c1);
        if (r0 > r1 || c0 > c1 || Tex == null) return;
        if (_img != null)
        {
            int w = c1 - c0 + 1; var part = Pack(r0, r1, c0, c1);
            for (int r = r0; r <= r1; r++) Buffer.BlockCopy(part, (r - r0) * w * Bpp, _cpu, (r * Res + c0) * Bpp, w * Bpp);
            using var img = Image.CreateFromData(Res, Res, false, _f, _cpu);
            _img.Update(img); Sent += _cpu.Length; return;
        }
        var rd = RenderingServer.GetRenderingDevice();
        var data = Pack(r0, r1, c0, c1); Sent += data.Length;
        if (r0 == 0 && c0 == 0 && r1 == Res - 1 && c1 == Res - 1) { rd.TextureUpdate(_rd, 0, data); return; }
        var part2 = Make(rd, c1 - c0 + 1, r1 - r0 + 1, data, RenderingDevice.TextureUsageBits.CanCopyFromBit);
        if (!part2.IsValid) return;
        rd.TextureCopy(part2, _rd, Vector3.Zero, new Vector3(c0, r0, 0), new Vector3(c1 - c0 + 1, r1 - r0 + 1, 1), 0, 0, 0, 0);
        rd.FreeRid(part2);
    }

    // What the texture should hold / what the card holds (TexCheck.cs, checks).
    public byte[] Want() => Pack(0, Res - 1, 0, Res - 1);
    public byte[] Read()
    {
        if (_img != null) { using var i = _img.GetImage(); return i?.GetData(); }
        return _rd.IsValid ? RenderingServer.GetRenderingDevice()?.TextureGetData(_rd, 0) : null;
    }

    // Frames still being drawn may use it: let go a few frames late.
    public void Drop()
    {
        var t = Tex; var rid = _rd; Tex = null; _img = null; _cpu = null; _rd = default;
        if (t == null) return;
        DeferredFree.Keep(t, () => { t.Dispose(); if (rid.IsValid) RenderingServer.GetRenderingDevice()?.FreeRid(rid); });
    }
}
