using System;
using System.Collections.Generic;
using System.IO;

namespace RustBuild;

// FSB5 (Unity AudioClip container) → standard Ogg Vorbis, fully managed. FSB5 Vorbis stores only the audio packets
// ([u16 size][packet]…): the identification and comment headers are rebuilt from the sample header (channels, rate,
// FMOD's fixed 256/2048 block sizes) and the setup header (codebooks) is looked up by the CRC32 stored in the sample's
// VORBISDATA chunk. The setup header table (data/fsb_vorbis_setup.bin, deflated: u32 count, then u32 crc, u32 len,
// bytes) comes from python-fsb5 (MIT, © 2016 Simon Pinfold, github.com/HearthSim/python-fsb5). Granule positions
// are computed from each packet's block size (mode → blockflag, parsed from the setup header). No Godot types here.
public static class FsbVorbis
{
    public sealed class Sample { public int Mode, Channels, Rate, Samples; public uint Crc; public byte[] Data; public int Offset, Length; }

    // First sample of an FSB5 file (Rust AudioClips hold one). Mode: 2 PCM16, 15 Vorbis, …
    public static Sample ParseFsb5(byte[] d)
    {
        if (d == null || d.Length < 64 || d[0] != 'F' || d[1] != 'S' || d[2] != 'B' || d[3] != '5') return null;
        int ver = BitConverter.ToInt32(d, 4), num = BitConverter.ToInt32(d, 8), shdr = BitConverter.ToInt32(d, 12);
        int names = BitConverter.ToInt32(d, 16), size = BitConverter.ToInt32(d, 20), mode = BitConverter.ToInt32(d, 24);
        int hdr = ver == 0 ? 64 : 60, p = hdr;
        if (num < 1 || hdr + shdr + names > d.Length) return null;
        ulong raw = BitConverter.ToUInt64(d, p); p += 8;
        bool next = (raw & 1) != 0;
        int freq = (int)((raw >> 1) & 0xF), ch = (int)((raw >> 5) & 1) + 1;
        long dataOff = (long)((raw >> 6) & 0xFFFFFFF) * 16;
        var s = new Sample { Mode = mode, Channels = ch, Samples = (int)((raw >> 34) & 0x3FFFFFFF), Data = d };
        s.Rate = freq switch { 1 => 8000, 2 => 11000, 3 => 11025, 4 => 16000, 5 => 22050, 6 => 24000, 7 => 32000, 8 => 44100, 9 => 48000, _ => 44100 };
        while (next && p + 4 <= hdr + shdr)
        {
            uint c = BitConverter.ToUInt32(d, p); p += 4;
            next = (c & 1) != 0;
            int csize = (int)((c >> 1) & 0xFFFFFF), ctype = (int)(c >> 25);
            if (p + csize > d.Length) return null;
            if (ctype == 1 && csize >= 1) s.Channels = d[p];
            else if (ctype == 2 && csize >= 4) s.Rate = BitConverter.ToInt32(d, p);
            else if (ctype == 11 && csize >= 4) s.Crc = BitConverter.ToUInt32(d, p);
            p += csize;
        }
        long start = hdr + shdr + names + dataOff;
        long end = hdr + shdr + names + size;
        if (num > 1 && p + 8 <= hdr + shdr) end = Math.Min(end, hdr + shdr + names + (long)((BitConverter.ToUInt64(d, p) >> 6) & 0xFFFFFFF) * 16);
        end = Math.Min(end, d.Length);
        if (start < 0 || start >= end) return null;
        s.Offset = (int)start; s.Length = (int)(end - start);
        return s;
    }

    // ------------------------------------------------------------------ setup header table
    static Dictionary<uint, byte[]> _setup;
    static readonly object _setupLock = new();
    public static Func<Stream> SetupTableSource = () => typeof(FsbVorbis).Assembly.GetManifestResourceStream("fsb_vorbis_setup.bin");

    public static byte[] SetupHeader(uint crc)
    {
        lock (_setupLock)
        {
            if (_setup == null)
            {
                _setup = new();
                using var src = SetupTableSource?.Invoke();
                if (src != null)
                {
                    using var z = new System.IO.Compression.DeflateStream(src, System.IO.Compression.CompressionMode.Decompress);
                    using var br = new BinaryReader(z);
                    int n = br.ReadInt32();
                    for (int i = 0; i < n; i++) { uint k = br.ReadUInt32(); int len = br.ReadInt32(); _setup[k] = br.ReadBytes(len); }
                }
            }
            return _setup.TryGetValue(crc, out var b) ? b : null;
        }
    }
    public static int SetupCount { get { SetupHeader(0); return _setup.Count; } }

    // ------------------------------------------------------------------ Ogg rebuild
    // Returns null + reason when the clip cannot be rebuilt (unknown setup CRC, malformed data).
    public static byte[] ToOgg(Sample s, out string why)
    {
        why = null;
        if (s == null || s.Mode != 15) { why = "not Vorbis"; return null; }
        var setup = SetupHeader(s.Crc);
        if (setup == null) { why = $"unknown Vorbis setup crc32={s.Crc:x8} (table has {SetupCount})"; return null; }
        bool[] blockflags;
        try { blockflags = ModeBlockflags(setup, s.Channels); }
        catch (Exception e) { why = "bad setup header: " + e.Message; return null; }
        if (blockflags == null || blockflags.Length == 0) { why = "setup header has no modes"; return null; }
        int modeBits = ILog(blockflags.Length - 1);

        var ms = new MemoryStream(s.Length + 8192);
        var w = new OggWriter(ms, 0x52425344);
        var id = new byte[30];
        id[0] = 1; "vorbis"u8.CopyTo(id.AsSpan(1));
        id[11] = (byte)s.Channels;
        BitConverter.GetBytes(s.Rate).CopyTo(id, 12);
        id[28] = 8 | (11 << 4);   // blocksize 256 / 2048 (FMOD's fixed sizes)
        id[29] = 1;
        w.Packet(id, 0, id.Length, 0, bos: true);
        w.Flush();
        var vendor = "RustBuild FSB5"u8;
        var com = new byte[7 + 4 + vendor.Length + 4 + 1];
        com[0] = 3; "vorbis"u8.CopyTo(com.AsSpan(1));
        BitConverter.GetBytes(vendor.Length).CopyTo(com, 7);
        vendor.CopyTo(com.AsSpan(11));
        com[^1] = 1;
        w.Packet(com, 0, com.Length, 0);
        w.Packet(setup, 0, setup.Length, 0);
        w.Flush();

        var d = s.Data;
        int p = s.Offset, end = s.Offset + s.Length, prevBs = 0, npk = 0;
        long granule = 0;
        while (p + 2 <= end)
        {
            int len = d[p] | (d[p + 1] << 8);
            p += 2;
            if (len == 0 || p + len > end) break;
            int bs = 256;
            if ((d[p] & 1) == 0)
            {
                int mode = (d[p] >> 1) & ((1 << modeBits) - 1);   // ≤ 64 modes → ≤ 6 bits, all in the first byte
                if (mode < blockflags.Length && blockflags[mode]) bs = 2048;
            }
            if (prevBs != 0) granule += (bs + prevBs) / 4;
            prevBs = bs;
            int nextPos = p + len;
            bool last = nextPos + 2 > end || (d[nextPos] | (d[nextPos + 1] << 8)) == 0;
            long g = last && s.Samples > 0 && granule > s.Samples ? s.Samples : granule;
            w.Packet(d, p, len, g, eos: last);
            npk++;
            p = nextPos;
        }
        w.Flush();
        if (npk == 0) { why = "no audio packets"; return null; }
        return ms.ToArray();
    }

    static int ILog(int v) { int r = 0; while (v > 0) { r++; v >>= 1; } return r; }

    // Walks the Vorbis setup header (codebooks, time, floors, residues, mappings) to reach the modes' blockflags.
    static bool[] ModeBlockflags(byte[] h, int channels)
    {
        var r = new BitReader(h, 7);
        int books = (int)r.Read(8) + 1;
        for (int b = 0; b < books; b++)
        {
            if (r.Read(24) != 0x564342) throw new InvalidDataException("codebook sync");
            int dims = (int)r.Read(16), entries = (int)r.Read(24);
            if (r.Read(1) != 0)
            {
                int cur = 0; r.Read(5);
                while (cur < entries) cur += (int)r.Read(ILog(entries - cur));
            }
            else
            {
                bool sparse = r.Read(1) != 0;
                for (int e = 0; e < entries; e++) if (!sparse || r.Read(1) != 0) r.Read(5);
            }
            int lt = (int)r.Read(4);
            if (lt == 1 || lt == 2)
            {
                r.Read(32); r.Read(32);
                int vb = (int)r.Read(4) + 1; r.Read(1);
                long vals = lt == 1 ? Lookup1(entries, dims) : (long)entries * dims;
                r.Skip(vals * vb);
            }
            else if (lt != 0) throw new InvalidDataException("lookup type");
        }
        int times = (int)r.Read(6) + 1;
        for (int i = 0; i < times; i++) r.Read(16);
        int floors = (int)r.Read(6) + 1;
        for (int i = 0; i < floors; i++)
        {
            int type = (int)r.Read(16);
            if (type == 0) { r.Read(8); r.Read(16); r.Read(16); r.Read(6); r.Read(8); int nb = (int)r.Read(4) + 1; r.Skip(nb * 8); }
            else if (type == 1)
            {
                int parts = (int)r.Read(5), maxClass = -1;
                var pc = new int[parts];
                for (int j = 0; j < parts; j++) { pc[j] = (int)r.Read(4); maxClass = Math.Max(maxClass, pc[j]); }
                var cdim = new int[maxClass + 1];
                for (int j = 0; j <= maxClass; j++)
                {
                    cdim[j] = (int)r.Read(3) + 1;
                    int sub = (int)r.Read(2);
                    if (sub != 0) r.Read(8);
                    r.Skip((1 << sub) * 8);
                }
                r.Read(2);
                int rb = (int)r.Read(4);
                for (int j = 0; j < parts; j++) r.Skip(cdim[pc[j]] * rb);
            }
            else throw new InvalidDataException("floor type");
        }
        int residues = (int)r.Read(6) + 1;
        for (int i = 0; i < residues; i++)
        {
            if (r.Read(16) > 2) throw new InvalidDataException("residue type");
            r.Read(24); r.Read(24); r.Read(24);
            int cls = (int)r.Read(6) + 1; r.Read(8);
            int books2 = 0;
            for (int j = 0; j < cls; j++)
            {
                int low = (int)r.Read(3), high = r.Read(1) != 0 ? (int)r.Read(5) : 0;
                books2 += System.Numerics.BitOperations.PopCount((uint)(high * 8 + low));
            }
            r.Skip(books2 * 8);
        }
        int maps = (int)r.Read(6) + 1;
        int chBits = ILog(channels - 1);
        for (int i = 0; i < maps; i++)
        {
            if (r.Read(16) != 0) throw new InvalidDataException("mapping type");
            int sub = r.Read(1) != 0 ? (int)r.Read(4) + 1 : 1;
            if (r.Read(1) != 0) { int steps = (int)r.Read(8) + 1; r.Skip(steps * 2 * chBits); }
            r.Read(2);
            if (sub > 1) r.Skip(channels * 4);
            r.Skip(sub * 24);
        }
        int modes = (int)r.Read(6) + 1;
        var flags = new bool[modes];
        for (int i = 0; i < modes; i++) { flags[i] = r.Read(1) != 0; r.Read(16); r.Read(16); r.Read(8); }
        if (r.Read(1) != 1) throw new InvalidDataException("framing bit");
        return flags;
    }

    static long Lookup1(int entries, int dims)
    {
        long v = (long)Math.Floor(Math.Pow(entries, 1.0 / dims));
        while (Math.Pow(v + 1, dims) <= entries) v++;
        while (v > 0 && Math.Pow(v, dims) > entries) v--;
        return v;
    }

    sealed class BitReader
    {
        readonly byte[] _b; long _bit;
        public BitReader(byte[] b, int byteOffset) { _b = b; _bit = byteOffset * 8L; }
        public uint Read(int n)
        {
            uint v = 0;
            for (int i = 0; i < n; i++, _bit++)
            {
                long by = _bit >> 3;
                if (by >= _b.Length) throw new EndOfStreamException("setup header truncated");
                v |= (uint)((_b[by] >> (int)(_bit & 7)) & 1) << i;
            }
            return v;
        }
        public void Skip(long n) { _bit += n; if ((_bit + 7) >> 3 > _b.Length) throw new EndOfStreamException("setup header truncated"); }
    }

    // Minimal Ogg page writer: packets laced into pages of ≤ 255 segments / ~4 KB; page granule = last packet that ends on it.
    sealed class OggWriter
    {
        readonly Stream _o; readonly int _serial; int _seq;
        readonly List<byte> _lace = new(); readonly MemoryStream _body = new();
        bool _bos, _eos, _cont; long _granule = -1;
        public OggWriter(Stream o, int serial) { _o = o; _serial = serial; }

        public void Packet(byte[] d, int off, int len, long granule, bool bos = false, bool eos = false)
        {
            if (bos) _bos = true;
            int left = len;
            while (true)
            {
                if (_lace.Count == 255) Flush();   // continues on the next page
                int seg = Math.Min(255, left);
                _lace.Add((byte)seg);
                _body.Write(d, off + len - left, seg);
                left -= seg;
                if (seg < 255) break;
            }
            _granule = granule;
            if (eos) _eos = true;
            if (_body.Length >= 4096 || _lace.Count >= 240) Flush();
        }

        public void Flush()
        {
            if (_lace.Count == 0) return;
            // A page that ends mid-packet (last lacing value 255) carries granule -1.
            long g = _lace[^1] == 255 ? -1 : _granule;
            var hdr = new byte[27 + _lace.Count];
            "OggS"u8.CopyTo(hdr);
            hdr[5] = (byte)((_cont ? 1 : 0) | (_bos ? 2 : 0) | (_eos ? 4 : 0));
            BitConverter.GetBytes(g).CopyTo(hdr, 6);
            BitConverter.GetBytes(_serial).CopyTo(hdr, 14);
            BitConverter.GetBytes(_seq++).CopyTo(hdr, 18);
            hdr[26] = (byte)_lace.Count;
            for (int i = 0; i < _lace.Count; i++) hdr[27 + i] = _lace[i];
            var body = _body.ToArray();
            uint crc = Crc(0, hdr); crc = Crc(crc, body);
            BitConverter.GetBytes(crc).CopyTo(hdr, 22);
            _o.Write(hdr); _o.Write(body);
            _cont = _lace[^1] == 255;
            _lace.Clear(); _body.SetLength(0);
            _bos = false; _eos = false;
        }

        static readonly uint[] _crcTab = MakeTab();
        static uint[] MakeTab()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++) { uint r = i << 24; for (int j = 0; j < 8; j++) r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1; t[i] = r; }
            return t;
        }
        static uint Crc(uint crc, byte[] b) { foreach (var x in b) crc = (crc << 8) ^ _crcTab[((crc >> 24) ^ x) & 0xFF]; return crc; }
    }
}
