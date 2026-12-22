using Godot;
using System;
using System.IO;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Start screen ▸ Load Height Map: pick a height map (PNG 8/16-bit, RAW / R16, TIFF, terrain data .redata), a blank map is
// made and the Import Heightmap window opens with suggested values and a map size row (live 3-D preview, every option);
// after Import the terrain setup wizard follows (TerrainSetup.cs).
// StartHeightMapLoadExtra (hook in HmLoadSource) reads the formats Godot's image loader can't, so File ▸ Import takes them too.
public partial class Main
{
    public const string StartHeightMapHmFilter = "*.png, *.raw, *.r16, *.tif, *.tiff, *.redata, *.jpg, *.jpeg, *.bmp ; Height maps (PNG, JPG, RAW / R16, TIFF, terrain data, topographic BMP)";
    int _startHeightMapSugSize; float _startHeightMapSugMin = float.NaN, _terrainSetupSugMax = float.NaN;

    // ---- extra formats (values 0…255 like the PNG path; .redata = our own 16-bit heights, read as "packed 16-bit")
    float[] StartHeightMapLoadExtra(string path, out int w, out int h, out string kind)
    {
        w = h = 0; kind = null;
        _startHeightMapSugSize = 0; _startHeightMapSugMin = _terrainSetupSugMax = float.NaN;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            if (ext == ".raw" || ext == ".r16") return StartHeightMapReadRaw(path, out w, out h, out kind);
            if (ext == ".tif" || ext == ".tiff") return StartHeightMapReadTiff(File.ReadAllBytes(path), out w, out h, out kind);
            if (ext == ".redata") return StartHeightMapReadRedata(path, out w, out h, out kind);
        }
        catch (Exception e) { GD.Print($"[heightmap] {Path.GetFileName(path)}: {e.Message}"); w = h = 0; kind = null; }
        return null;
    }

    static float[] StartHeightMapReadRaw(string path, out int w, out int h, out string kind)
    {
        var b = File.ReadAllBytes(path);
        int n16 = (int)Math.Round(Math.Sqrt(b.Length / 2.0)), n8 = (int)Math.Round(Math.Sqrt(b.Length));
        if (n16 >= 2 && n16 * n16 * 2 == b.Length)
        {
            w = h = n16; kind = "16-bit raw";
            var s = new float[n16 * n16];
            for (int i = 0; i < s.Length; i++) s[i] = (b[2 * i] | (b[2 * i + 1] << 8)) / 65535f * 255f;   // little-endian (Unity / World Machine .r16)
            return s;
        }
        if (n8 >= 2 && n8 * n8 == b.Length)
        {
            w = h = n8; kind = "8-bit raw";
            var s = new float[n8 * n8];
            for (int i = 0; i < s.Length; i++) s[i] = b[i];
            return s;
        }
        throw new Exception($"a raw height map must be square (16-bit: 2·n² bytes, 8-bit: n² bytes); this file has {b.Length} bytes");
    }

    float[] StartHeightMapReadRedata(string path, out int w, out int h, out string kind)
    {
        RustBuild.MapIO.ExportData ed;
        using (var fs = File.OpenRead(path))
        using (var dec = new MemoryStream(RustBuild.MapIO.Lz4NetFraming.DecompressAll(fs)))
            ed = ProtoBuf.Serializer.Deserialize<RustBuild.MapIO.ExportData>(dec);
        if (ed?.data == null || ed.name != LayerIoNames[0]) throw new Exception($"not a height layer (.redata '{ed?.name}'); export it with File ▸ Export ▸ Terrain Data");
        int res = (int)Math.Round(Math.Sqrt(ed.data.Length / 2.0));
        if (res < 2 || res * res * 2 != ed.data.Length) throw new Exception("height data is not square");
        ReverseRowsCellsInPlace(ed.data, res, 1, 2);   // Unity orientation → runtime frame (as Main.ImportLayer)
        w = h = res; kind = "packed 16-bit";
        var s = new float[res * res];
        for (int i = 0; i < s.Length; i++) s[i] = Math.Clamp((int)BitConverter.ToInt16(ed.data, 2 * i), 0, 32766) / 32766f * 255f;
        _startHeightMapSugSize = MapSizeOk(ed.size) ? (int)ed.size : 0;
        return s;
    }

    // Baseline TIFF: grey (or first sample), 8/16/32-bit int or 32/64-bit float, strips or tiles, none / LZW / Deflate /
    // PackBits, predictor 2 and 3. Float elevations keep their metres as the suggested height range.
    float[] StartHeightMapReadTiff(byte[] f, out int w, out int h, out string kind)
    {
        if (f.Length < 8) throw new Exception("too short for a TIFF");
        bool le = f[0] == 'I' && f[1] == 'I';
        if (!le && !(f[0] == 'M' && f[1] == 'M')) throw new Exception("not a TIFF file");
        int U16(long o) => le ? f[o] | (f[o + 1] << 8) : (f[o] << 8) | f[o + 1];
        long U32(long o) => le ? (uint)(f[o] | (f[o + 1] << 8) | (f[o + 2] << 16) | (f[o + 3] << 24)) : (uint)((f[o] << 24) | (f[o + 1] << 16) | (f[o + 2] << 8) | f[o + 3]);
        if (U16(2) != 42) throw new Exception("BigTIFF and other TIFF variants are not supported");
        long ifd = U32(4);
        var tags = new System.Collections.Generic.Dictionary<int, long[]>();
        int nEnt = U16(ifd);
        for (int i = 0; i < nEnt; i++)
        {
            long e = ifd + 2 + i * 12;
            int tag = U16(e), type = U16(e + 2); long cnt = U32(e + 4);
            int sz = type switch { 3 => 2, 4 => 4, 1 or 2 or 6 or 7 => 1, 16 => 8, _ => 4 };
            long at = cnt * sz <= 4 ? e + 8 : U32(e + 8);
            var vals = new long[Math.Min(cnt, 1 << 20)];
            for (long k = 0; k < vals.Length; k++) vals[k] = sz == 2 ? U16(at + k * 2) : sz == 1 ? f[at + k] : U32(at + k * sz);
            tags[tag] = vals;
        }
        long T(int tag, long def) => tags.TryGetValue(tag, out var v) && v.Length > 0 ? v[0] : def;
        w = (int)T(256, 0); h = (int)T(257, 0);
        int bits = (int)T(258, 8), comp = (int)T(259, 1), photo = (int)T(262, 1), spp = (int)T(277, 1), planar = (int)T(284, 1), pred = (int)T(317, 1), fmt = (int)T(339, 1);
        if (w < 2 || h < 2 || (long)w * h > 16384L * 16384L) throw new Exception($"unsupported size {w}×{h}");
        if (bits != 8 && bits != 16 && bits != 32 && bits != 64) throw new Exception($"{bits}-bit samples are not supported");
        if (comp != 1 && comp != 5 && comp != 8 && comp != 32946 && comp != 32773) throw new Exception($"TIFF compression {comp} is not supported (use none, LZW or Deflate)");
        int bps = bits / 8, chunkSpp = planar == 2 ? 1 : spp;
        bool tiled = tags.ContainsKey(322);
        int cw = tiled ? (int)T(322, w) : w, ch = tiled ? (int)T(323, h) : (int)Math.Min(T(278, h), h);
        var offs = tiled ? tags[324] : tags[273]; var cnts = tiled ? tags[325] : tags.TryGetValue(279, out var sc) ? sc : null;
        int across = tiled ? (w + cw - 1) / cw : 1, down = (h + ch - 1) / ch;
        var val = new double[w * h];
        for (int ci = 0; ci < across * down; ci++)   // planar 2: the first plane's chunks come first
        {
            long off = offs[ci], len = cnts != null ? cnts[ci] : f.Length - off;
            byte[] raw = new byte[len]; Array.Copy(f, off, raw, 0, Math.Min(len, f.Length - off));
            int rowBytes = cw * chunkSpp * bps, want = rowBytes * ch;
            byte[] d = comp switch { 5 => StartHeightMapLzw(raw, want), 8 or 32946 => StartHeightMapInflate(raw, want), 32773 => StartHeightMapPackBits(raw, want), _ => raw };
            if (d.Length < want) Array.Resize(ref d, want);
            for (int r = 0; r < ch; r++)
            {
                int ro = r * rowBytes;
                if (pred == 2)
                {
                    if (bps == 1) for (int i = chunkSpp; i < rowBytes; i++) d[ro + i] += d[ro + i - chunkSpp];
                    else if (bps == 2) for (int i = chunkSpp; i < cw * chunkSpp; i++) { int a = StartHeightMapGet16(d, ro + 2 * i, le) + StartHeightMapGet16(d, ro + 2 * (i - chunkSpp), le); StartHeightMapPut16(d, ro + 2 * i, a, le); }
                }
                else if (pred == 3)
                {
                    for (int i = chunkSpp; i < rowBytes; i++) d[ro + i] += d[ro + i - chunkSpp];
                    var tmp = new byte[rowBytes]; int ns = cw * chunkSpp;
                    for (int i = 0; i < ns; i++) for (int b = 0; b < bps; b++) tmp[i * bps + (le ? bps - 1 - b : b)] = d[ro + b * ns + i];
                    Array.Copy(tmp, 0, d, ro, rowBytes);
                }
            }
            int cx0 = (ci % across) * cw, cy0 = (ci / across) * ch;
            for (int r = 0; r < ch && cy0 + r < h; r++)
                for (int c = 0; c < cw && cx0 + c < w; c++)
                {
                    int o = r * rowBytes + c * chunkSpp * bps;
                    double v = bps switch
                    {
                        1 => fmt == 2 ? (sbyte)d[o] : d[o],
                        2 => fmt == 2 ? (short)StartHeightMapGet16(d, o, le) : StartHeightMapGet16(d, o, le),
                        4 => fmt == 3 ? BitConverter.Int32BitsToSingle(StartHeightMapGet32(d, o, le)) : fmt == 2 ? StartHeightMapGet32(d, o, le) : (uint)StartHeightMapGet32(d, o, le),
                        _ => BitConverter.Int64BitsToDouble(le ? BitConverter.ToInt64(d, o) : System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(o))),
                    };
                    val[(cy0 + r) * w + cx0 + c] = double.IsFinite(v) && v > -1e30 ? v : double.NaN;
                }
        }
        var s = new float[w * h];
        double lo = double.MaxValue, hi = double.MinValue;
        foreach (var v in val) if (!double.IsNaN(v)) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        if (lo > hi) throw new Exception("no height values");
        bool isFloat = fmt == 3 || bits == 64;
        double full = bits == 8 ? 255 : bits == 16 ? 65535 : 4294967295.0, bias = fmt == 2 ? full / 2 + 0.5 : 0;
        for (int i = 0; i < s.Length; i++)
        {
            double v = double.IsNaN(val[i]) ? lo : val[i];
            double g = isFloat ? (hi > lo ? (v - lo) / (hi - lo) : 0) : (v + bias) / full;
            if (photo == 0) g = 1 - g;
            s[i] = (float)Math.Clamp(g * 255.0, 0, 255);
        }
        if (isFloat && hi > lo && hi - lo < 4000) { _startHeightMapSugMin = (float)lo; _terrainSetupSugMax = (float)hi; }
        if (isFloat) { _hmExactSrc = new float[s.Length]; for (int i = 0; i < s.Length; i++) _hmExactSrc[i] = (float)Math.Clamp(((double.IsNaN(val[i]) ? lo : val[i]) + 500.0) / 1000.0 * 255.0, 0, 255); }   // metres as they are
        kind = isFloat ? $"TIFF {bits}-bit float, {lo:0.#} … {hi:0.#}" : $"TIFF {bits}-bit grayscale";
        return s;
    }

    static int StartHeightMapGet16(byte[] d, int o, bool le) => le ? d[o] | (d[o + 1] << 8) : (d[o] << 8) | d[o + 1];
    static void StartHeightMapPut16(byte[] d, int o, int v, bool le) { if (le) { d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); } else { d[o] = (byte)(v >> 8); d[o + 1] = (byte)v; } }
    static int StartHeightMapGet32(byte[] d, int o, bool le) => le ? d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24) : (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];

    static byte[] StartHeightMapInflate(byte[] raw, int want)
    {
        using var ms = new MemoryStream(raw);
        using var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress);
        var o = new MemoryStream(want); z.CopyTo(o); return o.ToArray();
    }

    static byte[] StartHeightMapPackBits(byte[] raw, int want)
    {
        var o = new MemoryStream(want);
        for (int i = 0; i < raw.Length && o.Length < want;)
        {
            int n = (sbyte)raw[i++];
            if (n >= 0) { int c = Math.Min(n + 1, raw.Length - i); o.Write(raw, i, c); i += c; }
            else if (n != -128 && i < raw.Length) { byte b = raw[i++]; for (int k = 0; k < 1 - n; k++) o.WriteByte(b); }
        }
        return o.ToArray();
    }

    // TIFF LZW: MSB-first codes, 9…12 bits, code width grows one code early, 256 = clear, 257 = end.
    static byte[] StartHeightMapLzw(byte[] raw, int want)
    {
        var o = new System.Collections.Generic.List<byte>(want);
        var dict = new byte[4096][];
        for (int i = 0; i < 256; i++) dict[i] = new[] { (byte)i };
        int next = 258, width = 9; long bitPos = 0; byte[] prev = null;
        int Read()
        {
            int v = 0;
            for (int k = 0; k < width; k++)
            {
                long bp = bitPos + k;
                if (bp >> 3 >= raw.Length) return 257;
                v = (v << 1) | ((raw[bp >> 3] >> (7 - (int)(bp & 7))) & 1);
            }
            bitPos += width;
            return v;
        }
        while (true)
        {
            int code = Read();
            if (code == 257) break;
            if (code == 256) { next = 258; width = 9; prev = null; continue; }
            byte[] entry;
            if (code < next && dict[code] != null) entry = dict[code];
            else if (prev != null) { entry = new byte[prev.Length + 1]; prev.CopyTo(entry, 0); entry[^1] = prev[0]; }
            else break;
            o.AddRange(entry);
            if (prev != null && next < 4096) { var ne = new byte[prev.Length + 1]; prev.CopyTo(ne, 0); ne[^1] = entry[0]; dict[next++] = ne; }
            prev = entry;
            if (next + 1 >= (1 << width) && width < 12) width++;
            if (o.Count >= want) break;
        }
        return o.ToArray();
    }

    // ---- the flow
    void StartHeightMapHmStart() => StartScreenPickFile("Load Height Map", new[] { StartHeightMapHmFilter, "*.png ; PNG", "*.jpg, *.jpeg ; JPG", "*.raw, *.r16 ; RAW / R16", "*.tif, *.tiff ; TIFF", "*.redata ; Terrain data", "*.bmp ; Topographic picture (BMP)" }, p => StartHeightMapHmPicked(p));

    int _startHeightMapHmSizeForce;   // verifier: map size without the picker

    // fix36: no preview window of its own any more (it asked about the height map twice): a blank map of the suggested size,
    // then straight into Import Heightmap, which has the map size row while this flow runs (HeightMapImportChecks.cs).
    public string StartHeightMapHmPicked(string path)
    {
        var src = HmLoadSource(path, out int w, out int h, out string kind);   // HeightmapPng.cs (+ StartHeightMapLoadExtra)
        if (src == null) { ShowStartMenu($"Could not read {Path.GetFileName(path)} as a height map. Supported: PNG (8 / 16-bit), JPG, RAW / R16 (16-bit, square), TIFF (grey, 8 / 16 / 32-bit or float), terrain data (.redata), topographic colour pictures (PNG, JPG, BMP)."); StartOpenMsg("hm unreadable"); return _startOpenLast; }
        var d = new HmSettings { Mode = kind == "packed 16-bit" ? 1 : 0 };
        if (!float.IsNaN(_startHeightMapSugMin)) { d.MinH = Mathf.Clamp(Mathf.Round(_startHeightMapSugMin), -200, 100); d.MaxH = Mathf.Clamp(Mathf.Round(_terrainSetupSugMax), d.MinH + 1, 500); }
        float lo = float.MaxValue, hi = float.MinValue; foreach (var v in src) { lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        d.Normalize = d.Mode == 0 && hi - lo < 160f;   // a dark / narrow image would import almost flat
        int size = _startHeightMapHmSizeForce > 0 ? _startHeightMapHmSizeForce : _startHeightMapSugSize > 0 ? _startHeightMapSugSize : 3000;
        _ = StartHeightMapHmGo(path, size, d);
        StartOpenMsg($"hm picked {Path.GetFileName(path)} {w}x{h} {kind} size={size} mode={d.Mode}");
        return _startOpenLast;
    }

    async Task StartHeightMapHmGo(string path, int size, HmSettings d)
    {
        if (!await AskUnsavedAsync("New map") || !await StartScreenBlank(size, 0f, "Creating the map for the height map…")) return;
        int commits = _hmiCommits;
        _hmiFlow = true;
        try
        {
            OpenHeightmapImportWindow(path);   // HeightmapImport.cs
            if (_hmiWin == null || !_hmiWin.Visible) { ShowStartMenu($"Could not import {Path.GetFileName(path)}."); return; }
            HmiCopy(d, _hmi);
            HmiSyncUi();
            if (_hmiAutoTex != null) _hmiAutoTex.ButtonPressed = false;   // the setup wizard paints textures from the topology and biomes
            HmiMarkDirty(0);
            StartOpenMsg($"hm import window open on a {_heightSize} m map");
            while (_hmiResizing || (_hmiWin != null && IsInstanceValid(_hmiWin) && _hmiWin.Visible)) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        finally { _hmiFlow = false; HeightMapImportChecksHmSyncFlow(); }
        if (_hmiCommits > commits) { StartOpenMsg("hm imported → setup"); TerrainSetupWizShow(); }
        else { StartOpenMsg("hm import cancelled"); ShowStartMenu(); }
    }
}
