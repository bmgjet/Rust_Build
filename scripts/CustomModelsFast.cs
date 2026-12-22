using Godot;
using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using FileAccess = System.IO.FileAccess;

namespace RustBuild;

// The fast path of the 3D model import (CustomModels.cs / CustomModelsImport.cs). OBJ, STL and PLY are read into plain arrays
// (CmRaw) on a worker thread without touching the engine per vertex, baked (scale, up axis, pivot) and written straight to a
// GLB, so a 600 MB OBJ with 5 million triangles takes seconds and every stage can be cancelled. Only the last step, handing
// the arrays to the renderer, runs on the main thread, a few surfaces per frame.
// GLBs written here carry CmFastGen as their generator and are read back by CmGlbRead, so a big model also opens quickly from
// the library or a map. The file is ordinary glTF 2.0 for every other program.
public partial class Main
{
    const string CmFastGen = "Rust Build fast writer";
    const int CmMaxSurfaces = 200;   // the renderer allows 256 surfaces per mesh: more materials go in further meshes

    sealed class CmJob
    {
        public readonly System.Threading.CancellationTokenSource Cts = new();
        float _f; volatile string _stage = ""; volatile bool _busy;
        public float Frac { get => System.Threading.Volatile.Read(ref _f); set => System.Threading.Volatile.Write(ref _f, value); }
        public string Stage { get => _stage; set => _stage = value; }
        public bool Indeterminate { get => _busy; set => _busy = value; }   // a step that cannot report how far it is
        public void Check() => Cts.Token.ThrowIfCancellationRequested();
        public void Report(float f, string stage = null) { Frac = f; if (stage != null) _stage = stage; Check(); }
    }

    sealed class CmRawTex
    {
        public string File, AlphaFile, Name; public bool IsNormal; public Image Img, Source; public byte[] Encoded; public string Mime; public Image.AlphaMode Alpha; public string Missing;
        public Texture2D Tex, RoughTex, MetalTex; public int RoughCh, MetalCh;   // from the engine's glTF / FBX reader
    }
    sealed class CmRawMat
    {
        public string Name; public Color Albedo = Colors.White, Emission = Colors.Black; public float Rough = 1f, Metal, AlphaCut = 0.5f;
        public bool Blend, Scissor, VertexColors, Unshaded, HasMapD, KeepAlpha, DoubleSided; public int Base = -1, Normal = -1, Emissive = -1, MetalRough = -1, Occlusion = -1;
    }
    sealed class CmRawSurf { public string Name; public Vector3[] Pos, Nrm; public Vector2[] Uv; public Color[] Col; public float[] Tan; public int[] Idx; public int Mat; public Vector3 Min, Max; }
    sealed class CmRaw { public string Name; public readonly List<CmRawSurf> Surfs = new(); public readonly List<CmRawMat> Mats = new(); public readonly List<CmRawTex> Texs = new(); public Aabb Box; public int Tris; public int MissingTextures; }
    sealed class CmPrepared { public CmRaw Raw; public byte[] Glb, Deflated; public uint Crc; public string Id; }

    static System.Threading.Tasks.ParallelOptions CmPar(CmJob job) => new() { CancellationToken = job?.Cts.Token ?? default, MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount - 1) };
    static readonly string[] CmRawFormats = { ".obj", ".stl", ".ply" };

    // ------------------------------------------------------------------ OBJ geometry (no engine calls)
    sealed class CmObjGeo
    {
        public readonly List<Vector3> V = new(), N = new(); public readonly List<Vector2> T = new(); public readonly List<Color> C = new();
        public readonly Dictionary<string, List<int>> Groups = new(); public readonly List<string> Order = new(), Mtllibs = new();
        public bool NoMaterialFaces;
    }
    static List<int> CmObjGroup(CmObjGeo g, string name)
    {
        if (!g.Groups.TryGetValue(name, out var l)) { g.Groups[name] = l = new List<int>(); g.Order.Add(name); }
        return l;
    }

    static CmObjGeo CmObjParse(string file, CmJob job, float f0, float f1)
    {
        var g = new CmObjGeo();
        long total = Math.Max(1, new FileInfo(file).Length), done = 0;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        var buf = new byte[16 << 20]; int have = 0; List<int> cur = null; var poly = new int[64 * 3];
        while (true)
        {
            int n = fs.Read(buf, have, buf.Length - have);
            int end = have + n; bool eof = n == 0;
            if (end == 0) break;
            int cut = eof ? end : Array.LastIndexOf(buf, (byte)'\n', end - 1, end) + 1;
            if (cut == 0) { Array.Resize(ref buf, buf.Length * 2); have = end; continue; }   // one very long line
            CmObjChunk(buf.AsSpan(0, cut), g, ref cur, ref poly);
            done += cut;
            job?.Report(f0 + (f1 - f0) * (float)(done / (double)total), $"Reading {done / 1048576:N0} of {total / 1048576:N0} MB");
            int tail = end - cut;
            Buffer.BlockCopy(buf, cut, buf, 0, tail);
            have = tail;
            if (eof) break;
        }
        return g;
    }

    static float CmObjFloat(ReadOnlySpan<byte> s, ref int q, out bool any)
    {
        while (q < s.Length && s[q] <= ' ') q++;
        any = q < s.Length;
        if (!any) return 0f;
        if (Utf8Parser.TryParse(s.Slice(q), out float f, out int used) && used > 0) { q += used; return f; }
        while (q < s.Length && s[q] > ' ') q++;
        return 0f;
    }

    static int CmObjIndex(ReadOnlySpan<byte> s, ref int q, int count)
    {
        bool neg = false; int st = q, x = 0;
        if (q < s.Length && s[q] == '-') { neg = true; q++; st = q; }
        while (q < s.Length && s[q] >= '0' && s[q] <= '9') { x = x * 10 + (s[q] - '0'); q++; }
        if (q == st) return -1;
        if (neg) return count - x;
        return x - 1;
    }

    static void CmObjChunk(ReadOnlySpan<byte> s, CmObjGeo g, ref List<int> cur, ref int[] poly)
    {
        int p = 0;
        while (p < s.Length)
        {
            int e = s.Slice(p).IndexOf((byte)'\n');
            var line = e < 0 ? s.Slice(p) : s.Slice(p, e);
            p += e < 0 ? s.Length - p : e + 1;
            int a = 0, b = line.Length;
            while (a < b && line[a] <= ' ') a++;
            while (b > a && line[b - 1] <= ' ') b--;
            if (b - a < 2 || line[a] == '#') continue;
            line = line.Slice(a, b - a);
            byte c0 = line[0], c1 = line[1];
            bool ws1 = c1 == ' ' || c1 == '\t';
            if (c0 == 'v')
            {
                int q = 1;
                if (ws1)
                {
                    float x = CmObjFloat(line, ref q, out _), y = CmObjFloat(line, ref q, out _), z = CmObjFloat(line, ref q, out _);
                    g.V.Add(new Vector3(x, y, z));
                    float r = CmObjFloat(line, ref q, out bool hr), gg = CmObjFloat(line, ref q, out bool hg), bb = CmObjFloat(line, ref q, out bool hb);
                    if (hr && hg && hb) g.C.Add(new Color(r, gg, bb));
                }
                else if (c1 == 't' && line.Length > 2 && line[2] <= ' ')
                {
                    q = 2; float u = CmObjFloat(line, ref q, out _), w = CmObjFloat(line, ref q, out _);
                    g.T.Add(new Vector2(u, w));
                }
                else if (c1 == 'n' && line.Length > 2 && line[2] <= ' ')
                {
                    q = 2; float x = CmObjFloat(line, ref q, out _), y = CmObjFloat(line, ref q, out _), z = CmObjFloat(line, ref q, out _);
                    g.N.Add(new Vector3(x, y, z));
                }
            }
            else if (c0 == 'f' && ws1)
            {
                if (cur == null) { cur = CmObjGroup(g, "default"); g.NoMaterialFaces = true; }
                int q = 1, cnt = 0, vc = g.V.Count, tc = g.T.Count, nc = g.N.Count;
                while (true)
                {
                    while (q < line.Length && line[q] <= ' ') q++;
                    if (q >= line.Length) break;
                    if (cnt * 3 + 3 > poly.Length) Array.Resize(ref poly, poly.Length * 2);
                    int iv = CmObjIndex(line, ref q, vc), it = -1, inn = -1;
                    if (q < line.Length && line[q] == '/')
                    {
                        q++; it = CmObjIndex(line, ref q, tc);
                        if (q < line.Length && line[q] == '/') { q++; inn = CmObjIndex(line, ref q, nc); }
                    }
                    while (q < line.Length && line[q] > ' ') q++;
                    poly[cnt * 3] = iv; poly[cnt * 3 + 1] = it; poly[cnt * 3 + 2] = inn; cnt++;
                }
                for (int i = 1; i + 1 < cnt; i++)
                {
                    cur.Add(poly[0]); cur.Add(poly[1]); cur.Add(poly[2]);
                    cur.Add(poly[i * 3]); cur.Add(poly[i * 3 + 1]); cur.Add(poly[i * 3 + 2]);
                    cur.Add(poly[(i + 1) * 3]); cur.Add(poly[(i + 1) * 3 + 1]); cur.Add(poly[(i + 1) * 3 + 2]);
                }
            }
            else if (c0 == 'u' && line.StartsWith("usemtl"u8) && line.Length > 6 && line[6] <= ' ')
                cur = CmObjGroup(g, System.Text.Encoding.UTF8.GetString(line.Slice(7)).Trim());
            else if (c0 == 'm' && line.StartsWith("mtllib"u8) && line.Length > 6 && line[6] <= ' ')
                g.Mtllibs.Add(System.Text.Encoding.UTF8.GetString(line.Slice(7)).Trim());
        }
    }

    readonly struct CmCorner : IEquatable<CmCorner>
    {
        readonly int _v, _t, _n;
        public CmCorner(int v, int t, int n) { _v = v; _t = t; _n = n; }
        public bool Equals(CmCorner o) => _v == o._v && _t == o._t && _n == o._n;
        public override bool Equals(object o) => o is CmCorner c && Equals(c);
        public override int GetHashCode() => unchecked((_v * 73856093) ^ (_t * 19349663) ^ (_n * 83492791));
    }

    // One material's faces → indexed arrays (a corner is one vertex per different position / UV / normal).
    static CmRawSurf CmObjWeld(CmObjGeo g, string name)
    {
        var cs = CollectionsMarshal.AsSpan(g.Groups[name]);
        var V = CollectionsMarshal.AsSpan(g.V); var T = CollectionsMarshal.AsSpan(g.T); var N = CollectionsMarshal.AsSpan(g.N); var C = CollectionsMarshal.AsSpan(g.C);
        bool hasC = C.Length == V.Length && C.Length > 0, hasN = true, hasT = false; int good = 0;
        for (int o = 0; o + 8 < cs.Length; o += 9)
        {
            int a = cs[o], b = cs[o + 3], c = cs[o + 6];
            if (a < 0 || b < 0 || c < 0 || a >= V.Length || b >= V.Length || c >= V.Length) continue;
            good++;
            for (int k = 0; k < 3; k++)
            {
                int tt = cs[o + k * 3 + 1], nn = cs[o + k * 3 + 2];
                if (tt >= 0 && tt < T.Length) hasT = true;
                if (nn < 0 || nn >= N.Length) hasN = false;
            }
        }
        if (good == 0) return null;
        int cap = Math.Max(16, good);
        var map = new Dictionary<CmCorner, int>(cap);
        var pos = new List<Vector3>(cap); var nrm = hasN ? new List<Vector3>(cap) : null; var uv = hasT ? new List<Vector2>(cap) : null;
        var col = hasC ? new List<Color>(cap) : null; var src = hasN ? null : new List<int>(cap);
        var idx = new int[good * 3]; int w = 0;
        for (int o = 0; o + 8 < cs.Length; o += 9)
        {
            int a = cs[o], b = cs[o + 3], c = cs[o + 6];
            if (a < 0 || b < 0 || c < 0 || a >= V.Length || b >= V.Length || c >= V.Length) continue;
            for (int k = 0; k < 3; k++)
            {
                int v = cs[o + k * 3], tt = cs[o + k * 3 + 1], nn = cs[o + k * 3 + 2];
                if (tt >= T.Length) tt = -1;
                ref int slot = ref CollectionsMarshal.GetValueRefOrAddDefault(map, new CmCorner(v, tt, hasN ? nn : -1), out bool exists);
                if (!exists)
                {
                    slot = pos.Count;
                    pos.Add(V[v]);
                    if (hasN) nrm.Add(N[nn]); else src.Add(v);
                    if (hasT) uv.Add(tt >= 0 ? new Vector2(T[tt].X, 1f - T[tt].Y) : Vector2.Zero);
                    if (hasC) col.Add(C[v]);
                }
                idx[w++] = slot;
            }
        }
        var s = new CmRawSurf { Name = name, Pos = pos.ToArray(), Nrm = nrm?.ToArray(), Uv = uv?.ToArray(), Col = col?.ToArray(), Idx = idx, Mat = -1 };
        if (!hasN) CmSmoothNormals(s, src.ToArray());
        return s;
    }

    // Normals for a surface that has none: averaged over every corner at the same position.
    static void CmSmoothNormals(CmRawSurf s, int[] src)
    {
        var sum = new Dictionary<int, Vector3>(s.Pos.Length);
        int Key(int i) => src != null ? src[i] : i;
        for (int t = 0; t + 2 < s.Idx.Length; t += 3)
        {
            int a = s.Idx[t], b = s.Idx[t + 1], c = s.Idx[t + 2];
            var fn = (s.Pos[b] - s.Pos[a]).Cross(s.Pos[c] - s.Pos[a]);
            foreach (int i in new[] { a, b, c })
            {
                ref var v = ref CollectionsMarshal.GetValueRefOrAddDefault(sum, Key(i), out _);
                v += fn;
            }
        }
        s.Nrm = new Vector3[s.Pos.Length];
        for (int i = 0; i < s.Nrm.Length; i++)
        {
            var n = sum.TryGetValue(Key(i), out var v) ? v : Vector3.Zero;
            s.Nrm[i] = n.LengthSquared() > 1e-20f ? n.Normalized() : Vector3.Up;
        }
    }

    static List<CmRawSurf> CmObjSurfaces(CmObjGeo g, CmJob job, float f0, float f1)
    {
        var res = new CmRawSurf[g.Order.Count]; int done = 0;
        Parallel.For(0, g.Order.Count, CmPar(job), i =>
        {
            res[i] = CmObjWeld(g, g.Order[i]);
            int d = System.Threading.Interlocked.Increment(ref done);
            job?.Report(f0 + (f1 - f0) * d / Math.Max(1, g.Order.Count), $"Building the mesh: material {d} of {g.Order.Count}");
        });
        return res.Where(s => s != null).ToList();
    }

    // ------------------------------------------------------------------ MTL (shared with the OBJ Editor)
    sealed class CmMtlTex { public string Opts = "", Path = ""; }
    class CmMtlMat
    {
        public string Name; public Color? Kd, Ke; public float? D, Ns;
        public readonly Dictionary<string, CmMtlTex> Tex = new();
        public readonly List<string> Other = new();
    }
    public const string CmSlotColour = "map_kd", CmSlotNormal = "map_bump", CmSlotEmission = "map_ke", CmSlotOpacity = "map_d";

    static string CmMtlSlot(string key) => key switch { "map_kd" => CmSlotColour, "map_bump" or "bump" or "norm" or "map_kn" => CmSlotNormal, "map_ke" => CmSlotEmission, "map_d" => CmSlotOpacity, _ => null };

    // "map_Kd -s 1 1 1 -clamp on my texture.png" → options, file name (which may hold spaces)
    static CmMtlTex CmMtlTexParse(string rest)
    {
        var t = rest.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        while (i < t.Length && t[i].StartsWith('-') && t[i].Length > 1 && char.IsLetter(t[i][1]))
        {
            int args = t[i].ToLowerInvariant() switch { "-o" or "-s" or "-t" => 3, "-mm" => 2, _ => 1 };
            i++;
            int used = 0;
            while (used < args && i < t.Length - 1 && (args == 1 || float.TryParse(t[i], NumberStyles.Float, CultureInfo.InvariantCulture, out _))) { i++; used++; }
        }
        return new CmMtlTex { Opts = string.Join(" ", t.Take(i)), Path = string.Join(" ", t.Skip(i)) };
    }

    static List<CmMtlMat> CmMtlRead(string file) => CmMtlRead(file, () => new CmMtlMat());
    static List<T> CmMtlRead<T>(string file, Func<T> make) where T : CmMtlMat
    {
        var mats = new List<T>(); T m = null;
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int sp = line.IndexOfAny(new[] { ' ', '\t' });
            string key = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant(), rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
            if (key == "newmtl") { m = make(); m.Name = rest; mats.Add(m); continue; }
            if (m == null) continue;
            var slot = CmMtlSlot(key);
            if (slot != null && rest.Length > 0) { m.Tex[slot] = CmMtlTexParse(rest); continue; }
            var t = rest.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            try
            {
                switch (key)
                {
                    case "kd" when t.Length >= 3: m.Kd = new Color(Pf(t[0]), Pf(t[1]), Pf(t[2])); continue;
                    case "ke" when t.Length >= 3: m.Ke = new Color(Pf(t[0]), Pf(t[1]), Pf(t[2])); continue;
                    case "d" when t.Length >= 1: m.D = Pf(t[0]); continue;
                    case "tr" when t.Length >= 1: m.D = 1f - Pf(t[0]); continue;
                    case "ns" when t.Length >= 1: m.Ns = Pf(t[0]); continue;
                }
            }
            catch (FormatException) { }
            m.Other.Add(line);
        }
        return mats;
    }

    static readonly string[] CmTexFolders = { "", "textures", "Textures", "texture", "Texture", "maps", "Maps", "tex", "images", "Images" };
    static string CmMtlResolve(string dir, string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        p = p.Replace('\\', '/').Trim();
        try
        {
            if (System.IO.Path.IsPathRooted(p) && File.Exists(p)) return p;
            var full = System.IO.Path.Combine(dir, p);
            if (File.Exists(full)) return full;
            var name = System.IO.Path.GetFileName(p);
            foreach (var sub in CmTexFolders) { var c = System.IO.Path.Combine(dir, sub, name); if (File.Exists(c)) return c; }
        }
        catch (ArgumentException) { }
        return null;
    }
    static string CmObjMtlPath(string dir, string lib)
    {
        if (string.IsNullOrWhiteSpace(lib)) return null;
        var whole = CmMtlResolve(dir, lib);
        if (whole != null) return whole;
        foreach (var part in lib.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)) { var c = CmMtlResolve(dir, part); if (c != null) return c; }
        return null;
    }

    // What is wrong with an OBJ's materials, read from the start of the file; null when it all looks fine.
    static string CmObjQuickCheck(string file)
    {
        try
        {
            string dir = System.IO.Path.GetDirectoryName(file);
            var head = new byte[1 << 20]; int n;
            using (var fs = File.OpenRead(file)) n = fs.Read(head, 0, head.Length);
            string lib = null;
            foreach (var l in System.Text.Encoding.UTF8.GetString(head, 0, n).Split('\n'))
                if (l.StartsWith("mtllib", StringComparison.Ordinal)) { lib = l.Substring(6).Trim(); break; }
            if (lib == null) return "This OBJ names no material file, so it will import in plain white.";
            var mtl = CmObjMtlPath(dir, lib);
            if (mtl == null) return $"Its material file {lib} is missing, so it will import in plain white.";
            var mats = CmMtlRead(mtl);
            int all = 0, gone = 0;
            foreach (var m in mats) foreach (var t in m.Tex.Values) { all++; if (CmMtlResolve(System.IO.Path.GetDirectoryName(mtl), t.Path) == null) gone++; }
            return gone == 0 ? null : $"{gone} of its {all} textures cannot be found.";
        }
        catch (Exception e) { return "Could not check its materials: " + e.Message; }
    }

    // ------------------------------------------------------------------ readers → CmRaw
    static CmRaw CmObjToRaw(string file, CmJob job)
    {
        var g = CmObjParse(file, job, 0f, 0.5f);
        var surfs = CmObjSurfaces(g, job, 0.5f, 0.58f);
        var raw = new CmRaw { Name = System.IO.Path.GetFileNameWithoutExtension(file) };
        raw.Surfs.AddRange(surfs);
        bool allColours = g.C.Count == g.V.Count && g.C.Count > 0;
        string dir = System.IO.Path.GetDirectoryName(file);
        var defs = new Dictionary<string, (CmMtlMat m, string dir)>();
        foreach (var lib in g.Mtllibs)
        {
            var p = CmObjMtlPath(dir, lib);
            if (p == null) continue;
            foreach (var m in CmMtlRead(p)) defs[m.Name] = (m, System.IO.Path.GetDirectoryName(p));
        }
        var texIndex = new Dictionary<string, int>();
        int Tex(string f, string alpha, bool normal)
        {
            string key = f + "|" + alpha + "|" + normal;
            if (texIndex.TryGetValue(key, out int i)) return i;
            raw.Texs.Add(new CmRawTex { File = f, AlphaFile = alpha, IsNormal = normal, Name = System.IO.Path.GetFileNameWithoutExtension(f) });
            return texIndex[key] = raw.Texs.Count - 1;
        }
        foreach (var s in surfs)
        {
            var rm = new CmRawMat { Name = s.Name, VertexColors = allColours };
            if (defs.TryGetValue(s.Name, out var d))
            {
                var m = d.m; rm.VertexColors = false;
                string R(string slot) { if (!m.Tex.TryGetValue(slot, out var t)) return null; var r = CmMtlResolve(d.dir, t.Path); if (r == null) raw.MissingTextures++; return r; }
                if (m.Kd is { } kd) rm.Albedo = kd;
                if (m.D is { } a && a < 0.999f) { rm.Albedo = new Color(rm.Albedo, a); rm.Blend = true; }
                if (m.Ns is { } ns) rm.Rough = Mathf.Clamp(1f - Mathf.Sqrt(ns / 1000f), 0.05f, 1f);
                if (m.Ke is { } ke && ke.R + ke.G + ke.B > 0.01f) rm.Emission = ke;
                string kdf = R(CmSlotColour), df = R(CmSlotOpacity), nf = R(CmSlotNormal), ef = R(CmSlotEmission);
                rm.HasMapD = df != null;
                if (kdf != null) rm.Base = Tex(kdf, df != null && !string.Equals(df, kdf, StringComparison.OrdinalIgnoreCase) ? df : null, false);
                if (nf != null) rm.Normal = Tex(nf, null, true);
                if (ef != null) { rm.Emissive = Tex(ef, null, false); if (m.Ke == null || rm.Emission.R + rm.Emission.G + rm.Emission.B <= 0.01f) rm.Emission = Colors.White; }
            }
            s.Mat = raw.Mats.Count; raw.Mats.Add(rm);
        }
        return raw;
    }

    static CmRaw CmStlToRaw(string file, CmJob job)
    {
        var d = File.ReadAllBytes(file);
        var raw = new CmRaw { Name = System.IO.Path.GetFileNameWithoutExtension(file) };
        Vector3[] pos, nrm;
        bool binary = d.Length >= 84 && 84 + 50L * BitConverter.ToUInt32(d, 80) == d.Length;
        if (binary)
        {
            int n = (int)BitConverter.ToUInt32(d, 80);
            pos = new Vector3[n * 3]; nrm = new Vector3[n * 3];
            Parallel.For(0, n, CmPar(job), i =>
            {
                int o = 84 + i * 50;
                var nn = MemoryMarshal.Read<Vector3>(d.AsSpan(o, 12));
                pos[i * 3] = MemoryMarshal.Read<Vector3>(d.AsSpan(o + 12, 12));
                pos[i * 3 + 1] = MemoryMarshal.Read<Vector3>(d.AsSpan(o + 24, 12));
                pos[i * 3 + 2] = MemoryMarshal.Read<Vector3>(d.AsSpan(o + 36, 12));
                nrm[i * 3] = nrm[i * 3 + 1] = nrm[i * 3 + 2] = nn;
            });
        }
        else
        {
            var ps = new List<Vector3>(); var ns = new List<Vector3>(); var tri = new List<Vector3>(); Vector3 nn = Vector3.Zero; int ln = 0;
            foreach (var r in System.Text.Encoding.ASCII.GetString(d).Split('\n'))
            {
                if ((++ln & 0xFFFF) == 0) job?.Report(0.2f, "Reading the STL");
                var t = r.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length >= 5 && t[0] == "facet") nn = new Vector3(Pf(t[2]), Pf(t[3]), Pf(t[4]));
                else if (t.Length >= 4 && t[0] == "vertex") tri.Add(new Vector3(Pf(t[1]), Pf(t[2]), Pf(t[3])));
                else if (t.Length >= 1 && t[0] == "endfacet") { if (tri.Count == 3) { ps.AddRange(tri); ns.Add(nn); ns.Add(nn); ns.Add(nn); } tri.Clear(); }
            }
            pos = ps.ToArray(); nrm = ns.ToArray();
        }
        if (pos.Length == 0) throw new Exception("the file has no meshes");
        Parallel.For(0, pos.Length / 3, CmPar(job), i =>
        {
            if (nrm[i * 3].LengthSquared() > 0.5f) return;
            var fn = (pos[i * 3 + 1] - pos[i * 3]).Cross(pos[i * 3 + 2] - pos[i * 3]);
            nrm[i * 3] = nrm[i * 3 + 1] = nrm[i * 3 + 2] = fn.LengthSquared() > 1e-20f ? fn.Normalized() : Vector3.Up;
        });
        raw.Mats.Add(new CmRawMat { Name = "STL", Albedo = new Color(0.75f, 0.75f, 0.78f), Rough = 0.7f });
        raw.Surfs.Add(new CmRawSurf { Name = "STL", Pos = pos, Nrm = nrm, Idx = Enumerable.Range(0, pos.Length).ToArray(), Mat = 0 });
        return raw;
    }

    static CmRaw CmPlyToRaw(string file, CmJob job)
    {
        var d = File.ReadAllBytes(file);
        int hdrEnd = -1;
        for (int i = 0; i + 10 < d.Length && i < 65536; i++)
            if (d[i] == 'e' && System.Text.Encoding.ASCII.GetString(d, i, 10) == "end_header") { hdrEnd = i + 10; while (hdrEnd < d.Length && d[hdrEnd] != '\n') hdrEnd++; hdrEnd++; break; }
        if (hdrEnd < 0) throw new Exception("not a PLY file");
        string format = "ascii";
        var elems = new List<(string name, int count, List<(string name, string type, string countType)> props)>();
        foreach (var l in System.Text.Encoding.ASCII.GetString(d, 0, hdrEnd).Split('\n').Select(l => l.Trim()))
        {
            var t = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (t.Length == 0) continue;
            if (t[0] == "format") format = t[1];
            else if (t[0] == "element") elems.Add((t[1], int.Parse(t[2], CultureInfo.InvariantCulture), new()));
            else if (t[0] == "property" && elems.Count > 0)
            {
                if (t[1] == "list") elems[^1].props.Add((t[4], t[3], t[2]));
                else elems[^1].props.Add((t[2], t[1], null));
            }
        }
        bool big = format == "binary_big_endian";
        var pos = new List<Vector3>(); var nrm = new List<Vector3>(); var col = new List<Color>(); var uv = new List<Vector2>(); var idx = new List<int>();
        int p = hdrEnd, ti = 0;
        string[] tok = format == "ascii" ? System.Text.Encoding.ASCII.GetString(d, hdrEnd, d.Length - hdrEnd).Split((char[])null, StringSplitOptions.RemoveEmptyEntries) : null;
        double Read(string type)
        {
            if (tok != null) return double.Parse(tok[ti++], CultureInfo.InvariantCulture);
            int n = type switch { "char" or "uchar" or "int8" or "uint8" => 1, "short" or "ushort" or "int16" or "uint16" => 2, "double" or "float64" => 8, _ => 4 };
            Span<byte> b = stackalloc byte[8];
            d.AsSpan(p, n).CopyTo(b); p += n;
            if (big == BitConverter.IsLittleEndian) b.Slice(0, n).Reverse();
            return type switch
            {
                "char" or "int8" => (sbyte)b[0], "uchar" or "uint8" => b[0], "short" or "int16" => BitConverter.ToInt16(b), "ushort" or "uint16" => BitConverter.ToUInt16(b),
                "int" or "int32" => BitConverter.ToInt32(b), "uint" or "uint32" => BitConverter.ToUInt32(b), "double" or "float64" => BitConverter.ToDouble(b), _ => BitConverter.ToSingle(b),
            };
        }
        var vals = new Dictionary<string, double>(); var list = new List<int>();
        foreach (var (name, count, props) in elems)
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0) job?.Report(0.1f + 0.4f * i / Math.Max(1, count), $"Reading {name} {i:N0} of {count:N0}");
                vals.Clear(); list.Clear(); bool hasList = false;
                foreach (var (pn, pt, ct) in props)
                {
                    if (ct != null) { int n = (int)Read(ct); bool keep = pn is "vertex_indices" or "vertex_index"; hasList |= keep; for (int k = 0; k < n; k++) { int v = (int)Read(pt); if (keep) list.Add(v); } }
                    else vals[pn] = Read(pt);
                }
                if (name == "vertex")
                {
                    pos.Add(new Vector3((float)vals.GetValueOrDefault("x"), (float)vals.GetValueOrDefault("y"), (float)vals.GetValueOrDefault("z")));
                    if (vals.ContainsKey("nx")) nrm.Add(new Vector3((float)vals["nx"], (float)vals.GetValueOrDefault("ny"), (float)vals.GetValueOrDefault("nz")));
                    if (vals.ContainsKey("red")) { float s = props.First(x => x.name == "red").type is "float" or "float32" or "double" ? 1f : 255f; col.Add(new Color((float)vals["red"] / s, (float)vals.GetValueOrDefault("green") / s, (float)vals.GetValueOrDefault("blue") / s)); }
                    double u = vals.GetValueOrDefault("s", vals.GetValueOrDefault("u", vals.GetValueOrDefault("texture_u", double.NaN)));
                    double w = vals.GetValueOrDefault("t", vals.GetValueOrDefault("v", vals.GetValueOrDefault("texture_v", double.NaN)));
                    if (!double.IsNaN(u)) uv.Add(new Vector2((float)u, 1f - (float)w));
                }
                else if (name == "face" && hasList)
                    for (int k = 1; k + 1 < list.Count; k++) { if (list[0] < 0 || list[k] < 0 || list[k + 1] < 0) continue; idx.Add(list[0]); idx.Add(list[k]); idx.Add(list[k + 1]); }
            }
        if (pos.Count == 0) return null;
        if (idx.Count == 0) idx.AddRange(Enumerable.Range(0, pos.Count - pos.Count % 3));
        {
            var ok = new List<int>(idx.Count);
            for (int t = 0; t + 2 < idx.Count; t += 3)
                if ((uint)idx[t] < pos.Count && (uint)idx[t + 1] < pos.Count && (uint)idx[t + 2] < pos.Count) { ok.Add(idx[t]); ok.Add(idx[t + 1]); ok.Add(idx[t + 2]); }
            idx = ok;
        }
        if (idx.Count == 0) return null;
        var raw = new CmRaw { Name = System.IO.Path.GetFileNameWithoutExtension(file) };
        bool hasCol = col.Count == pos.Count;
        raw.Mats.Add(new CmRawMat { Name = "PLY", VertexColors = hasCol, Albedo = hasCol ? Colors.White : new Color(0.75f, 0.75f, 0.78f) });
        var s0 = new CmRawSurf { Name = "PLY", Pos = pos.ToArray(), Nrm = nrm.Count == pos.Count ? nrm.ToArray() : null, Uv = uv.Count == pos.Count ? uv.ToArray() : null, Col = hasCol ? col.ToArray() : null, Idx = idx.ToArray(), Mat = 0 };
        if (s0.Nrm == null) CmSmoothNormals(s0, null);
        raw.Surfs.Add(s0);
        return raw;
    }

    // ------------------------------------------------------------------ bake: scale, up axis, pivot, tangents, textures
    static void CmRawBake(CmRaw r, CmOpts o, CmJob job, float f0, float f1)
    {
        job?.Report(f0, "Applying scale and pivot");
        float k = Mathf.Max(o.Scale, 1e-5f); bool z = o.ZUp;
        Parallel.ForEach(r.Surfs, CmPar(job), s =>
        {
            var min = Vector3.Inf; var max = -Vector3.Inf;
            for (int i = 0; i < s.Pos.Length; i++)
            {
                var p = s.Pos[i] * k;
                if (z) p = new Vector3(p.X, p.Z, -p.Y);
                s.Pos[i] = p; min = min.Min(p); max = max.Max(p);
            }
            if (z && s.Nrm != null) for (int i = 0; i < s.Nrm.Length; i++) { var n = s.Nrm[i]; s.Nrm[i] = new Vector3(n.X, n.Z, -n.Y); }
            s.Min = min; s.Max = max;
        });
        var bmin = Vector3.Inf; var bmax = -Vector3.Inf; long tris = 0;
        foreach (var s in r.Surfs) { bmin = bmin.Min(s.Min); bmax = bmax.Max(s.Max); tris += s.Idx.Length / 3; }
        if (r.Surfs.Count == 0 || tris == 0) throw new Exception("the file has no meshes");
        if (tris > int.MaxValue) throw new Exception("the model has too many triangles");
        r.Tris = (int)tris;
        if (o.BottomPivot)
        {
            var off = new Vector3((bmin.X + bmax.X) * 0.5f, bmin.Y, (bmin.Z + bmax.Z) * 0.5f);
            Parallel.ForEach(r.Surfs, CmPar(job), s => { for (int i = 0; i < s.Pos.Length; i++) s.Pos[i] -= off; s.Min -= off; s.Max -= off; });
            bmin -= off; bmax -= off;
        }
        r.Box = new Aabb(bmin, bmax - bmin);
        Parallel.ForEach(r.Surfs, CmPar(job), s =>
        {
            var m = s.Mat >= 0 && s.Mat < r.Mats.Count ? r.Mats[s.Mat] : null;
            if (m == null) return;
            if (s.Uv == null && (m.Base >= 0 || m.Normal >= 0 || m.Emissive >= 0)) CmBoxUv(s);
            if (m.Normal >= 0 && s.Uv != null) CmTangents(s);
        });
        job?.Report(f1);
    }

    // A model without UVs still shows its texture: one repeat per metre, projected along each vertex's main axis.
    static void CmBoxUv(CmRawSurf s)
    {
        s.Uv = new Vector2[s.Pos.Length];
        for (int i = 0; i < s.Pos.Length; i++)
        {
            var p = s.Pos[i]; var n = s.Nrm[i].Abs();
            s.Uv[i] = n.Y >= n.X && n.Y >= n.Z ? new Vector2(p.X, p.Z) : n.X >= n.Z ? new Vector2(p.Z, -p.Y) : new Vector2(p.X, -p.Y);
        }
    }

    static void CmTangents(CmRawSurf s)
    {
        var t1 = new Vector3[s.Pos.Length]; var t2 = new Vector3[s.Pos.Length];
        for (int t = 0; t + 2 < s.Idx.Length; t += 3)
        {
            int a = s.Idx[t], b = s.Idx[t + 1], c = s.Idx[t + 2];
            var e1 = s.Pos[b] - s.Pos[a]; var e2 = s.Pos[c] - s.Pos[a];
            var d1 = s.Uv[b] - s.Uv[a]; var d2 = s.Uv[c] - s.Uv[a];
            float det = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(det) < 1e-12f) continue;
            float r = 1f / det;
            var sd = (e1 * d2.Y - e2 * d1.Y) * r; var td = (e2 * d1.X - e1 * d2.X) * r;
            t1[a] += sd; t1[b] += sd; t1[c] += sd; t2[a] += td; t2[b] += td; t2[c] += td;
        }
        s.Tan = new float[s.Pos.Length * 4];
        for (int i = 0; i < s.Pos.Length; i++)
        {
            var n = s.Nrm[i];
            var tg = t1[i] - n * n.Dot(t1[i]);
            tg = tg.LengthSquared() > 1e-20f ? tg.Normalized() : n.Cross(MathF.Abs(n.X) < 0.9f ? Vector3.Right : Vector3.Up).Normalized();
            s.Tan[i * 4] = tg.X; s.Tan[i * 4 + 1] = tg.Y; s.Tan[i * 4 + 2] = tg.Z;
            s.Tan[i * 4 + 3] = n.Cross(tg).Dot(-t2[i]) < 0f ? -1f : 1f;
        }
    }

    static Image CmLoadImage(string file)
    {
        var img = Image.LoadFromFile(file);
        if (img == null || img.IsEmpty()) return null;
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        return img;
    }

    static Image CmTexImage(Texture2D t)
    {
        var i = t?.GetImage();
        if (i == null || i.IsEmpty()) return null;
        i = (Image)i.Duplicate();
        if (i.IsCompressed()) i.Decompress();
        i.ClearMipmaps();
        return i;
    }

    static void CmTexSource(CmRawTex t)
    {
        if (t.Tex != null) { t.Source = CmTexImage(t.Tex); return; }
        if (t.RoughTex == null && t.MetalTex == null) return;
        // roughness and metallic from different pictures or channels → one glTF picture (green = roughness, blue = metallic)
        var r = CmTexImage(t.RoughTex); var m = CmTexImage(t.MetalTex);
        var size = r ?? m;
        if (size == null) return;
        int w = Math.Max(r?.GetWidth() ?? 1, m?.GetWidth() ?? 1), h = Math.Max(r?.GetHeight() ?? 1, m?.GetHeight() ?? 1);
        byte[] Bytes(Image i) { i.Convert(Image.Format.Rgba8); if (i.GetWidth() != w || i.GetHeight() != h) i.Resize(w, h); return i.GetData(); }
        byte[] rb = r != null ? Bytes(r) : null, mb = m != null ? Bytes(m) : null;
        var o = new byte[w * h * 4];
        for (int i = 0; i + 3 < o.Length; i += 4)
        {
            o[i] = 255;
            o[i + 1] = rb != null ? rb[i + t.RoughCh] : (byte)255;
            o[i + 2] = mb != null ? mb[i + t.MetalCh] : (byte)255;
            o[i + 3] = 255;
        }
        t.Source = Image.CreateFromData(w, h, false, Image.Format.Rgba8, o);
    }

    static void CmRawTextures(CmRaw r, CmOpts o, CmJob job, float f0, float f1)
    {
        if (r.Texs.Count == 0) return;
        foreach (var t in r.Texs) CmTexSource(t);   // one at a time: these read from the renderer
        int done = 0;
        Parallel.ForEach(r.Texs, CmPar(job), t =>
        {
            var img = t.Source ?? t.Img ?? (t.File != null ? CmLoadImage(t.File) : null);
            t.Source = null;
            if (img == null) { t.Missing = "cannot be read"; System.Threading.Interlocked.Increment(ref done); return; }
            if (t.AlphaFile != null && CmLoadImage(t.AlphaFile) is { } am)
            {
                img.Convert(Image.Format.Rgba8); am.Convert(Image.Format.Rgba8);
                if (am.GetWidth() != img.GetWidth() || am.GetHeight() != img.GetHeight()) am.Resize(img.GetWidth(), img.GetHeight());
                bool hasA = am.DetectAlpha() != Image.AlphaMode.None;
                byte[] a = img.GetData(), b = am.GetData();
                for (int i = 0; i + 3 < a.Length; i += 4) a[i + 3] = hasA ? b[i + 3] : b[i];
                img.SetData(img.GetWidth(), img.GetHeight(), false, Image.Format.Rgba8, a);
            }
            t.Alpha = t.IsNormal ? Image.AlphaMode.None : img.DetectAlpha();
            int w = img.GetWidth(), h = img.GetHeight(), mx = Math.Max(w, h);
            if (o.MaxTex > 0 && mx > o.MaxTex) img.Resize(Math.Max(1, w * o.MaxTex / mx), Math.Max(1, h * o.MaxTex / mx), Image.Interpolation.Lanczos);
            bool jpeg = o.Format == "JPEG" && t.Alpha == Image.AlphaMode.None, webp = o.Format.Contains("WebP");
            t.Encoded = jpeg ? img.SaveJpgToBuffer(o.LossyQuality) : webp ? img.SaveWebpToBuffer(true, o.LossyQuality) : img.SavePngToBuffer();
            t.Mime = jpeg ? "image/jpeg" : webp ? "image/webp" : "image/png";
            img.GenerateMipmaps();
            t.Img = img;
            int d = System.Threading.Interlocked.Increment(ref done);
            job?.Report(f0 + (f1 - f0) * d / r.Texs.Count, $"Textures: {d} of {r.Texs.Count}");
        });
        foreach (var m in r.Mats)
        {
            if (m.Base >= 0 && r.Texs[m.Base].Img != null && !m.KeepAlpha)
            {
                var a = r.Texs[m.Base].Alpha;
                if (a == Image.AlphaMode.Blend) m.Blend = true;
                else if (a == Image.AlphaMode.Bit || m.HasMapD) m.Scissor = true;
            }
            if (m.Base >= 0 && r.Texs[m.Base].Img == null) m.Base = -1;
            if (m.Normal >= 0 && r.Texs[m.Normal].Img == null) m.Normal = -1;
            if (m.Emissive >= 0 && r.Texs[m.Emissive].Img == null) m.Emissive = -1;
            if (m.MetalRough >= 0 && r.Texs[m.MetalRough].Img == null) m.MetalRough = -1;
            if (m.Occlusion >= 0 && r.Texs[m.Occlusion].Img == null) m.Occlusion = -1;
        }
    }

    // ------------------------------------------------------------------ GLB writer / reader
    static byte[] CmGlbWrite(CmRaw r, CmJob job, float f0, float f1)
    {
        job?.Report(f0, "Writing the model");
        var views = new JsonArray(); var acc = new JsonArray(); var blobs = new List<(Array data, byte[] bytes, int size)>(); long binLen = 0;
        static JsonArray Num(params float[] v) { var a = new JsonArray(); foreach (var x in v) a.Add(JsonValue.Create((double)x)); return a; }
        int View(int byteLen, Array data, byte[] bytes, int? target)
        {
            var bv = new JsonObject { ["buffer"] = 0, ["byteOffset"] = binLen, ["byteLength"] = byteLen };
            if (target != null) bv["target"] = target;
            views.Add(bv);
            blobs.Add((data, bytes, byteLen));
            binLen += (byteLen + 3L) & ~3L;
            if (binLen > int.MaxValue - (1 << 24)) throw new Exception("the model is too big: it would be over 2 GB once packed");
            return views.Count - 1;
        }
        int Accessor(Array data, int byteLen, int comp, string type, int count, int target, JsonArray min = null, JsonArray max = null)
        {
            var a = new JsonObject { ["bufferView"] = View(byteLen, data, null, target), ["componentType"] = comp, ["count"] = count, ["type"] = type };
            if (min != null) { a["min"] = min; a["max"] = max; }
            acc.Add(a);
            return acc.Count - 1;
        }
        var meshes = new JsonArray(); var nodes = new JsonArray(); var root = new JsonArray();
        JsonArray prims = null;
        foreach (var s in r.Surfs)
        {
            if (prims == null || prims.Count >= CmMaxSurfaces)
            {
                prims = new JsonArray();
                meshes.Add(new JsonObject { ["name"] = $"{r.Name}_{meshes.Count}", ["primitives"] = prims });
                nodes.Add(new JsonObject { ["name"] = $"{r.Name}_{nodes.Count}", ["mesh"] = meshes.Count - 1 });
                root.Add(nodes.Count - 1);
            }
            var at = new JsonObject
            {
                ["POSITION"] = Accessor(s.Pos, s.Pos.Length * 12, 5126, "VEC3", s.Pos.Length, 34962, Num(s.Min.X, s.Min.Y, s.Min.Z), Num(s.Max.X, s.Max.Y, s.Max.Z)),
                ["NORMAL"] = Accessor(s.Nrm, s.Nrm.Length * 12, 5126, "VEC3", s.Nrm.Length, 34962),
            };
            if (s.Tan != null) at["TANGENT"] = Accessor(s.Tan, s.Tan.Length * 4, 5126, "VEC4", s.Tan.Length / 4, 34962);
            if (s.Uv != null) at["TEXCOORD_0"] = Accessor(s.Uv, s.Uv.Length * 8, 5126, "VEC2", s.Uv.Length, 34962);
            if (s.Col != null) at["COLOR_0"] = Accessor(s.Col, s.Col.Length * 16, 5126, "VEC4", s.Col.Length, 34962);
            int ind;
            if (s.Pos.Length <= 65535)
            {
                var u = new ushort[s.Idx.Length];
                for (int i = 0; i < u.Length; i++) u[i] = (ushort)s.Idx[i];
                ind = Accessor(u, u.Length * 2, 5123, "SCALAR", u.Length, 34963);
            }
            else ind = Accessor(s.Idx, s.Idx.Length * 4, 5125, "SCALAR", s.Idx.Length, 34963);
            prims.Add(new JsonObject { ["attributes"] = at, ["indices"] = ind, ["material"] = s.Mat, ["mode"] = 4 });
        }
        var images = new JsonArray(); var textures = new JsonArray(); bool webp = false; var texMap = new int[r.Texs.Count];
        for (int i = 0; i < r.Texs.Count; i++)
        {
            var t = r.Texs[i];
            if (t.Encoded == null) { texMap[i] = -1; continue; }
            images.Add(new JsonObject { ["name"] = t.Name, ["bufferView"] = View(t.Encoded.Length, null, t.Encoded, null), ["mimeType"] = t.Mime });
            bool w = t.Mime == "image/webp"; webp |= w;
            textures.Add(w ? new JsonObject { ["extensions"] = new JsonObject { ["EXT_texture_webp"] = new JsonObject { ["source"] = images.Count - 1 } } } : new JsonObject { ["source"] = images.Count - 1 });
            texMap[i] = textures.Count - 1;
        }
        var mats = new JsonArray();
        foreach (var m in r.Mats)
        {
            var lin = m.Albedo.SrgbToLinear();
            var pbr = new JsonObject { ["baseColorFactor"] = Num(lin.R, lin.G, lin.B, m.Albedo.A), ["metallicFactor"] = (double)m.Metal, ["roughnessFactor"] = (double)m.Rough };
            if (m.MetalRough >= 0) pbr["metallicRoughnessTexture"] = new JsonObject { ["index"] = texMap[m.MetalRough] };
            if (m.Base >= 0) pbr["baseColorTexture"] = new JsonObject { ["index"] = texMap[m.Base] };
            var j = new JsonObject { ["name"] = m.Name, ["pbrMetallicRoughness"] = pbr };
            if (m.Normal >= 0) j["normalTexture"] = new JsonObject { ["index"] = texMap[m.Normal] };
            if (m.Emission.R + m.Emission.G + m.Emission.B > 0f) { var e = m.Emission.SrgbToLinear(); j["emissiveFactor"] = Num(e.R, e.G, e.B); }
            if (m.Emissive >= 0) j["emissiveTexture"] = new JsonObject { ["index"] = texMap[m.Emissive] };
            if (m.Occlusion >= 0) j["occlusionTexture"] = new JsonObject { ["index"] = texMap[m.Occlusion] };
            if (m.DoubleSided) j["doubleSided"] = true;
            if (m.Blend) j["alphaMode"] = "BLEND";
            else if (m.Scissor) { j["alphaMode"] = "MASK"; j["alphaCutoff"] = (double)m.AlphaCut; }
            if (m.Unshaded) j["extensions"] = new JsonObject { ["KHR_materials_unlit"] = new JsonObject() };
            if (m.VertexColors || m.Unshaded)
            {
                var ex = new JsonObject();
                if (m.VertexColors) ex["rustBuildVertexColors"] = true;
                if (m.Unshaded) ex["rustBuildUnlit"] = true;
                j["extras"] = ex;
            }
            mats.Add(j);
        }
        var doc = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = CmFastGen },
            ["scene"] = 0, ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = root }), ["nodes"] = nodes, ["meshes"] = meshes, ["materials"] = mats,
            ["accessors"] = acc, ["bufferViews"] = views, ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = binLen }),
        };
        if (images.Count > 0) { doc["images"] = images; doc["textures"] = textures; }
        var used = new JsonArray();
        if (webp) used.Add("EXT_texture_webp");
        if (r.Mats.Any(m => m.Unshaded)) used.Add("KHR_materials_unlit");
        if (used.Count > 0) doc["extensionsUsed"] = used;
        var json = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
        int jsonPad = (4 - json.Length % 4) % 4, jsonLen = json.Length + jsonPad;
        long totalLen = 12L + 8 + jsonLen + 8 + binLen;
        if (totalLen > int.MaxValue - 64) throw new Exception("the model is too big: it would be over 2 GB once packed");
        var o = new byte[totalLen];
        var w32 = MemoryMarshal.Cast<byte, uint>(o.AsSpan(0, 20));
        w32[0] = 0x46546C67; w32[1] = 2; w32[2] = (uint)totalLen; w32[3] = (uint)jsonLen; w32[4] = 0x4E4F534A;
        json.CopyTo(o, 20);
        o.AsSpan(20 + json.Length, jsonPad).Fill((byte)' ');
        int bin = 20 + jsonLen;
        BitConverter.TryWriteBytes(o.AsSpan(bin), (uint)binLen); BitConverter.TryWriteBytes(o.AsSpan(bin + 4), 0x004E4942u);
        bin += 8;
        var offsets = new int[blobs.Count]; long off = bin;
        for (int i = 0; i < blobs.Count; i++) { offsets[i] = (int)off; off += (blobs[i].size + 3L) & ~3L; }
        Parallel.For(0, blobs.Count, CmPar(job), i =>
        {
            var (data, bytes, size) = blobs[i];
            if (bytes != null) Buffer.BlockCopy(bytes, 0, o, offsets[i], size);
            else CmCopyBytes(data, o.AsSpan(offsets[i], size));
        });
        job?.Report(f1);
        return o;
    }
    static void CmCopyBytes(Array a, Span<byte> to)
    {
        switch (a)
        {
            case Vector3[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
            case Vector2[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
            case Color[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
            case float[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
            case int[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
            case ushort[] v: MemoryMarshal.AsBytes(v.AsSpan()).CopyTo(to); break;
        }
    }

    static bool CmGlbIsFast(byte[] d)
    {
        if (d == null || d.Length < 20) return false;
        int jl = BitConverter.ToInt32(d, 12);
        return d.AsSpan(20, Math.Min(Math.Max(jl, 0), Math.Min(200, d.Length - 20))).IndexOf(System.Text.Encoding.UTF8.GetBytes(CmFastGen)) >= 0;
    }

    static CmRaw CmGlbRead(byte[] d, CmJob job)
    {
        int jl = BitConverter.ToInt32(d, 12), bin = 20 + jl + 8;
        var j = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(d, 20, jl));
        var views = j["bufferViews"].AsArray(); var acc = j["accessors"].AsArray();
        var raw = new CmRaw { Name = "" };
        ReadOnlySpan<byte> Span(int a, out int count)
        {
            var ac = acc[a]; var bv = views[(int)ac["bufferView"]]; count = (int)ac["count"];
            return d.AsSpan(bin + (int)bv["byteOffset"], (int)bv["byteLength"]);
        }
        T[] Arr<T>(JsonNode a) where T : struct { if (a == null) return null; var s = Span((int)a, out _); return MemoryMarshal.Cast<byte, T>(s).ToArray(); }
        var prims = new List<JsonObject>();
        foreach (var m in j["meshes"].AsArray()) foreach (var p in m["primitives"].AsArray()) prims.Add(p.AsObject());
        var surfs = new CmRawSurf[prims.Count];
        Parallel.For(0, prims.Count, CmPar(job), i =>
        {
            var p = prims[i]; var at = p["attributes"];
            int ia = (int)p["indices"]; int[] idx;
            if ((int)acc[ia]["componentType"] == 5123)
            {
                var u = Span(ia, out _); var us = MemoryMarshal.Cast<byte, ushort>(u);
                idx = new int[us.Length]; for (int k = 0; k < us.Length; k++) idx[k] = us[k];
            }
            else idx = Arr<int>(p["indices"]);
            surfs[i] = new CmRawSurf { Pos = Arr<Vector3>(at["POSITION"]), Nrm = Arr<Vector3>(at["NORMAL"]), Tan = Arr<float>(at["TANGENT"]), Uv = Arr<Vector2>(at["TEXCOORD_0"]), Col = Arr<Color>(at["COLOR_0"]), Idx = idx, Mat = (int)p["material"] };
        });
        raw.Surfs.AddRange(surfs);
        foreach (var s in surfs) raw.Tris += s.Idx.Length / 3;
        var imgs = j["images"]?.AsArray(); var texs = j["textures"]?.AsArray();
        if (imgs != null && texs != null)
        {
            for (int i = 0; i < texs.Count; i++) raw.Texs.Add(new CmRawTex());
            Parallel.For(0, texs.Count, CmPar(job), i =>
            {
                var t = texs[i]; int src = (int?)t["source"] ?? (int)t["extensions"]["EXT_texture_webp"]["source"];
                var im = imgs[src]; var bv = views[(int)im["bufferView"]];
                var bytes = d.AsSpan(bin + (int)bv["byteOffset"], (int)bv["byteLength"]).ToArray();
                var img = new Image();
                string mime = (string)im["mimeType"];
                var e = mime == "image/jpeg" ? img.LoadJpgFromBuffer(bytes) : mime == "image/webp" ? img.LoadWebpFromBuffer(bytes) : img.LoadPngFromBuffer(bytes);
                if (e == Error.Ok) { img.GenerateMipmaps(); raw.Texs[i].Img = img; }
            });
        }
        foreach (var mj in j["materials"]?.AsArray() ?? new JsonArray())
        {
            var pbr = mj["pbrMetallicRoughness"]; var c = pbr?["baseColorFactor"]?.AsArray();
            var m = new CmRawMat { KeepAlpha = true, Name = (string)mj["name"], Rough = (float?)pbr?["roughnessFactor"] ?? 1f, Metal = (float?)pbr?["metallicFactor"] ?? 0f, AlphaCut = (float?)mj["alphaCutoff"] ?? 0.5f, DoubleSided = (bool?)mj["doubleSided"] ?? false };
            m.MetalRough = (int?)pbr?["metallicRoughnessTexture"]?["index"] ?? -1; m.Occlusion = (int?)mj["occlusionTexture"]?["index"] ?? -1;
            if (c != null) { var srgb = new Color((float)c[0], (float)c[1], (float)c[2]).LinearToSrgb(); m.Albedo = new Color(srgb.R, srgb.G, srgb.B, (float)c[3]); }
            var ef = mj["emissiveFactor"]?.AsArray();
            if (ef != null) m.Emission = new Color((float)ef[0], (float)ef[1], (float)ef[2]).LinearToSrgb();
            m.Base = (int?)pbr?["baseColorTexture"]?["index"] ?? -1; m.Normal = (int?)mj["normalTexture"]?["index"] ?? -1; m.Emissive = (int?)mj["emissiveTexture"]?["index"] ?? -1;
            string am = (string)mj["alphaMode"]; m.Blend = am == "BLEND"; m.Scissor = am == "MASK";
            m.VertexColors = (bool?)mj["extras"]?["rustBuildVertexColors"] ?? false;
            m.Unshaded = (bool?)mj["extras"]?["rustBuildUnlit"] ?? (mj["extensions"]?["KHR_materials_unlit"] != null);
            raw.Mats.Add(m);
        }
        foreach (var s in raw.Surfs) if (s.Col != null && s.Mat >= 0 && s.Mat < raw.Mats.Count) raw.Mats[s.Mat].VertexColors = true;
        return raw;
    }

    // The arrays are glTF order (counter-clockwise); the renderer wants clockwise.
    static void CmFlip(List<CmRawSurf> surfs, CmJob job)
    {
        Parallel.ForEach(surfs, CmPar(job), s => { for (int t = 0; t + 2 < s.Idx.Length; t += 3) (s.Idx[t + 1], s.Idx[t + 2]) = (s.Idx[t + 2], s.Idx[t + 1]); });
    }

    // ------------------------------------------------------------------ compress once, in parallel; a plain ZIP is written from the result
    static byte[] CmDeflate(byte[] data, CmJob job, float f0, float f1)
    {
        const int Chunk = 1 << 22;
        int n = (int)Math.Max(1, (data.Length + (long)Chunk - 1) / Chunk), done = 0;
        var parts = new byte[n][];
        Parallel.For(0, n, CmPar(job), i =>
        {
            int off = i * Chunk, len = Math.Min(Chunk, data.Length - off);
            using var ms = new MemoryStream();
            var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, true);
            ds.Write(data, off, len);
            if (i < n - 1) { ds.Flush(); parts[i] = ms.ToArray(); ds.Dispose(); }   // a sync flush keeps the stream open: the next chunk continues it
            else { ds.Dispose(); parts[i] = ms.ToArray(); }
            int d = System.Threading.Interlocked.Increment(ref done);
            job?.Report(f0 + (f1 - f0) * d / n, $"Compressing: {d * 100 / n} %");
        });
        var res = new byte[parts.Sum(p => (long)p.Length)]; int w = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, res, w, p.Length); w += p.Length; }
        return res;
    }

    static readonly uint[] CmCrcTable = Enumerable.Range(0, 256).Select(i => { uint c = (uint)i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
    static uint CmCrc(byte[] d)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in d) c = CmCrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    static byte[] CmZip(List<(string name, byte[] deflated, uint crc, long size)> files)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var offsets = new List<uint>();
        foreach (var f in files)
        {
            var nm = System.Text.Encoding.UTF8.GetBytes(f.name);
            offsets.Add((uint)ms.Position);
            w.Write(0x04034b50u); w.Write((ushort)20); w.Write((ushort)0); w.Write((ushort)8); w.Write((ushort)0); w.Write((ushort)0x21);
            w.Write(f.crc); w.Write((uint)f.deflated.Length); w.Write((uint)f.size); w.Write((ushort)nm.Length); w.Write((ushort)0);
            w.Write(nm); w.Write(f.deflated);
        }
        long cd = ms.Position;
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i]; var nm = System.Text.Encoding.UTF8.GetBytes(f.name);
            w.Write(0x02014b50u); w.Write((ushort)20); w.Write((ushort)20); w.Write((ushort)0); w.Write((ushort)8); w.Write((ushort)0); w.Write((ushort)0x21);
            w.Write(f.crc); w.Write((uint)f.deflated.Length); w.Write((uint)f.size); w.Write((ushort)nm.Length);
            w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0); w.Write(0u); w.Write(offsets[i]); w.Write(nm);
        }
        long cdLen = ms.Position - cd;
        w.Write(0x06054b50u); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)files.Count); w.Write((ushort)files.Count); w.Write((uint)cdLen); w.Write((uint)cd); w.Write((ushort)0);
        w.Flush();
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ arrays → renderer
    sealed class CmBuilder
    {
        readonly List<CmRawSurf> _surfs; readonly Func<CmRawSurf, Material> _mat; readonly Action<CmRawSurf, MeshInstance3D, int> _each;
        ArrayMesh _mesh; MeshInstance3D _mi; int _next;
        public readonly Node3D Root;
        public CmBuilder(List<CmRawSurf> surfs, string name, Func<CmRawSurf, Material> mat, Action<CmRawSurf, MeshInstance3D, int> each = null)
        {
            _surfs = surfs; _mat = mat; _each = each;
            Root = new Node3D { Name = CmSafe(name) };
        }
        public float Done => _surfs.Count == 0 ? 1f : (float)_next / _surfs.Count;
        public bool Step()
        {
            if (_next >= _surfs.Count) return false;
            if (_mesh == null || _mesh.GetSurfaceCount() >= CmMaxSurfaces)
            {
                _mesh = new ArrayMesh();
                _mi = new MeshInstance3D { Name = "Mesh" + Root.GetChildCount(), Mesh = _mesh };
                Root.AddChild(_mi);
            }
            var s = _surfs[_next++];
            var a = new Godot.Collections.Array(); a.Resize((int)Godot.Mesh.ArrayType.Max);
            a[(int)Godot.Mesh.ArrayType.Vertex] = s.Pos;
            a[(int)Godot.Mesh.ArrayType.Normal] = s.Nrm;
            if (s.Tan != null) a[(int)Godot.Mesh.ArrayType.Tangent] = s.Tan;
            if (s.Uv != null) a[(int)Godot.Mesh.ArrayType.TexUV] = s.Uv;
            if (s.Col != null) a[(int)Godot.Mesh.ArrayType.Color] = s.Col;
            a[(int)Godot.Mesh.ArrayType.Index] = s.Idx;
            _mesh.AddSurfaceFromArrays(Godot.Mesh.PrimitiveType.Triangles, a);
            int idx = _mesh.GetSurfaceCount() - 1;
            _mesh.SurfaceSetMaterial(idx, _mat(s));
            _each?.Invoke(s, _mi, idx);
            return true;
        }
    }

    // One material factory per model: the same texture object is shared between materials.
    static Func<CmRawSurf, Material> CmMaterialMaker(CmRaw r)
    {
        var mats = new Dictionary<int, StandardMaterial3D>(); var texs = new Dictionary<int, ImageTexture>();
        ImageTexture T(int i) { if (i < 0 || i >= r.Texs.Count || r.Texs[i].Img == null) return null; if (!texs.TryGetValue(i, out var t)) texs[i] = t = ImageTexture.CreateFromImage(r.Texs[i].Img); return t; }
        return s =>
        {
            if (mats.TryGetValue(s.Mat, out var m)) return m;
            var rm = s.Mat >= 0 && s.Mat < r.Mats.Count ? r.Mats[s.Mat] : new CmRawMat();
            m = new StandardMaterial3D { ResourceName = rm.Name ?? "", AlbedoColor = rm.Albedo, Roughness = rm.Rough, Metallic = rm.Metal, VertexColorUseAsAlbedo = rm.VertexColors, AlphaScissorThreshold = rm.AlphaCut };
            if (rm.Unshaded) m.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
            if (rm.DoubleSided) m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
            var baseTex = rm.Base >= 0 ? T(rm.Base) : null;
            bool fallback = (rm.Base >= 0 && baseTex == null) || (rm.Name ?? "").Contains("WorldGridMaterial", System.StringComparison.OrdinalIgnoreCase);   // a texture that did not load, or UE's placeholder: plain grey (a colour-only material keeps its colour)
            if (fallback)
            {
                float alpha = rm.Albedo.A;
                m.AlbedoColor = new Color(0.55f, 0.55f, 0.55f, alpha);
                m.VertexColorUseAsAlbedo = false;
                m.NormalEnabled = false;
                m.EmissionEnabled = false;
            }
            else
            {
                if (T(rm.MetalRough) is { } mr)
                {
                    m.RoughnessTexture = mr; m.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Green;
                    m.MetallicTexture = mr; m.MetallicTextureChannel = BaseMaterial3D.TextureChannel.Blue;
                }
                if (T(rm.Occlusion) is { } ao) { m.AOEnabled = true; m.AOTexture = ao; m.AOTextureChannel = BaseMaterial3D.TextureChannel.Red; }
                m.AlbedoTexture = baseTex;
                if (T(rm.Normal) is { } n) { m.NormalEnabled = true; m.NormalTexture = n; }
                if (rm.Emission.R + rm.Emission.G + rm.Emission.B > 0f || rm.Emissive >= 0) { m.EmissionEnabled = true; m.Emission = rm.Emission; if (T(rm.Emissive) is { } e) m.EmissionTexture = e; }
            }
            if (rm.Blend) m.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            else if (rm.Scissor) m.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            return mats[s.Mat] = m;
        };
    }

    // ------------------------------------------------------------------ the whole worker-thread part of an import
    static CmPrepared CmRawPipeline(string file, CmOpts o, CmJob job)
    {
        string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
        job?.Report(0f, "Reading the file");
        var raw = ext switch { ".obj" => CmObjToRaw(file, job), ".stl" => CmStlToRaw(file, job), ".ply" => CmPlyToRaw(file, job), _ => throw new Exception("not a format read here") };
        if (raw == null) throw new Exception("the file could not be read");
        return CmRawFinish(raw, o, job);
    }

    static CmPrepared CmRawFinish(CmRaw raw, CmOpts o, CmJob job)
    {
        CmRawBake(raw, o, job, 0.58f, 0.62f);
        CmRawTextures(raw, o, job, 0.62f, 0.74f);
        var glb = CmGlbWrite(raw, job, 0.74f, 0.78f);
        job?.Report(0.78f, "Compressing");
        var p = new CmPrepared { Raw = raw, Glb = glb, Id = CmHash(glb), Crc = CmCrc(glb) };
        p.Deflated = CmDeflate(glb, job, 0.8f, 0.95f);
        job?.Report(0.95f, "Preparing the model for the view");
        CmFlip(raw.Surfs, job);
        foreach (var t in raw.Texs) t.Encoded = null;
        return p;
    }

    // ------------------------------------------------------------------ glTF / FBX: what the engine's reader parsed → CmRaw
    const long CmInstancedKeep = 1000000;

    static int CmChannel(BaseMaterial3D.TextureChannel c) => c switch { BaseMaterial3D.TextureChannel.Red => 0, BaseMaterial3D.TextureChannel.Green => 1, BaseMaterial3D.TextureChannel.Blue => 2, BaseMaterial3D.TextureChannel.Alpha => 3, _ => 0 };

    static bool[] CmGltfUnlit(GltfState st)
    {
        if (st == null || !st.Json.TryGetValue("materials", out var mv) || mv.VariantType != Variant.Type.Array) return null;
        var mats = mv.AsGodotArray(); var res = new bool[mats.Count];
        for (int i = 0; i < mats.Count; i++)
        {
            if (mats[i].VariantType != Variant.Type.Dictionary) continue;
            var mj = mats[i].AsGodotDictionary();
            if (!mj.TryGetValue("extensions", out var ev) || ev.VariantType != Variant.Type.Dictionary) continue;
            res[i] = ev.AsGodotDictionary().ContainsKey("KHR_materials_unlit");
        }
        return res;
    }

    // null: this model is better left to the engine's exporter (skinned, or millions of triangles of repeated parts).
    static CmRaw CmGltfToRaw(GltfState st, string name, CmJob job)
    {
        if (st.GetSkins().Count > 0) return null;
        var nodes = st.GetNodes(); var meshes = st.GetMeshes();
        var global = new Transform3D[nodes.Count]; var seen = new bool[nodes.Count];
        Transform3D G(int i)
        {
            if (i < 0 || i >= nodes.Count) return Transform3D.Identity;
            if (seen[i]) return global[i];
            seen[i] = true;
            return global[i] = G(nodes[i].Parent) * nodes[i].Xform;
        }
        var src = new Dictionary<int, List<(Vector3[] p, Vector3[] n, Vector2[] t, Color[] c, int[] i, Material m, string name)>>();
        var uses = new List<(int mesh, Transform3D xf)>();
        long unique = 0, placed = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            int mi = nodes[i].Mesh;
            if (mi < 0 || mi >= meshes.Count) continue;
            job?.Check();
            if (!src.TryGetValue(mi, out var parts))
            {
                src[mi] = parts = new();
                var im = meshes[mi].Mesh;
                for (int s = 0; im != null && s < im.GetSurfaceCount(); s++)
                {
                    if (im.GetSurfacePrimitiveType(s) != Godot.Mesh.PrimitiveType.Triangles) continue;
                    var a = im.GetSurfaceArrays(s);
                    var p = a[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
                    if (p.Length == 0) continue;
                    var nn = a[(int)Godot.Mesh.ArrayType.Normal].AsVector3Array(); var uv = a[(int)Godot.Mesh.ArrayType.TexUV].AsVector2Array();
                    var col = a[(int)Godot.Mesh.ArrayType.Color].AsColorArray(); var idx = a[(int)Godot.Mesh.ArrayType.Index].AsInt32Array();
                    if (idx.Length == 0) idx = Enumerable.Range(0, p.Length - p.Length % 3).ToArray();
                    parts.Add((p, nn.Length == p.Length ? nn : null, uv.Length == p.Length ? uv : null, col.Length == p.Length ? col : null, idx, im.GetSurfaceMaterial(s), im.GetSurfaceName(s)));
                    unique += idx.Length / 3;
                }
            }
            placed += parts.Sum(x => (long)x.i.Length / 3);
            uses.Add((mi, G(i)));
        }
        if (placed > CmInstancedKeep && placed > unique * 2) return null;   // baked apart this would make the file far bigger
        var raw = new CmRaw { Name = name };
        var unlit = CmGltfUnlit(st);
        var unlitIds = new HashSet<ulong>(); var unlitNames = new HashSet<string>();
        for (int i = 0; unlit != null && i < unlit.Length && i < st.Materials.Count; i++)
            if (unlit[i] && st.Materials[i] is { } sm)
            {
                unlitIds.Add(sm.GetInstanceId());
                if (!string.IsNullOrEmpty(sm.ResourceName)) unlitNames.Add(sm.ResourceName);
            }
        var matIndex = new Dictionary<ulong, int>(); var texIndex = new Dictionary<string, int>();
        int Tex(CmRawTex t, string key) { if (texIndex.TryGetValue(key, out int i)) return i; raw.Texs.Add(t); return texIndex[key] = raw.Texs.Count - 1; }
        int One(Texture2D t, bool data) => t == null ? -1 : Tex(new CmRawTex { Tex = t, IsNormal = data, Name = string.IsNullOrEmpty(t.ResourceName) ? "texture" : t.ResourceName }, t.GetInstanceId().ToString());
        int Mat(Material m)
        {
            ulong key = m?.GetInstanceId() ?? 0;
            if (matIndex.TryGetValue(key, out int i)) return i;
            var rm = new CmRawMat { KeepAlpha = true, Name = m?.ResourceName ?? "default", Unshaded = m != null && (unlitIds.Contains(m.GetInstanceId()) || (!string.IsNullOrEmpty(m.ResourceName) && unlitNames.Contains(m.ResourceName))) };
            if (m is BaseMaterial3D b)
            {
                rm.Albedo = b.AlbedoColor; rm.Rough = b.Roughness; rm.Metal = b.Metallic; rm.VertexColors = b.VertexColorUseAsAlbedo; rm.AlphaCut = b.AlphaScissorThreshold;
                rm.DoubleSided = b.CullMode == BaseMaterial3D.CullModeEnum.Disabled;
                rm.Blend = b.Transparency is BaseMaterial3D.TransparencyEnum.Alpha or BaseMaterial3D.TransparencyEnum.AlphaDepthPrePass;
                rm.Scissor = b.Transparency is BaseMaterial3D.TransparencyEnum.AlphaScissor or BaseMaterial3D.TransparencyEnum.AlphaHash;
                rm.Base = One(b.AlbedoTexture, false);
                if (b.NormalEnabled) rm.Normal = One(b.NormalTexture, true);
                if (b.EmissionEnabled) { rm.Emission = b.Emission * Mathf.Min(b.EmissionEnergyMultiplier, 1f); rm.Emission.A = 1f; rm.Emissive = One(b.EmissionTexture, false); }
                Texture2D rt = b.RoughnessTexture, mt = b.MetallicTexture;
                if (rt != null || mt != null)
                {
                    if (rt == mt && b.RoughnessTextureChannel == BaseMaterial3D.TextureChannel.Green && b.MetallicTextureChannel == BaseMaterial3D.TextureChannel.Blue) rm.MetalRough = One(rt, true);
                    else
                    {
                        int rc = CmChannel(b.RoughnessTextureChannel), mc = CmChannel(b.MetallicTextureChannel);
                        rm.MetalRough = Tex(new CmRawTex { RoughTex = rt, MetalTex = mt, RoughCh = rc, MetalCh = mc, IsNormal = true, Name = "metal_rough" }, $"{rt?.GetInstanceId()}|{mt?.GetInstanceId()}|{rc}|{mc}");
                    }
                }
                if (b.AOEnabled && b.AOTextureChannel == BaseMaterial3D.TextureChannel.Red) rm.Occlusion = One(b.AOTexture, true);
            }
            raw.Mats.Add(rm);
            return matIndex[key] = raw.Mats.Count - 1;
        }
        var work = new List<(Transform3D xf, (Vector3[] p, Vector3[] n, Vector2[] t, Color[] c, int[] i, Material m, string name) s, int mat, Vector2 uvScale, Vector2 uvOff)>();
        foreach (var (mi, xf) in uses)
            foreach (var part in src[mi])
            {
                var sc = Vector2.One; var off = Vector2.Zero;
                if (part.m is BaseMaterial3D b) { sc = new Vector2(b.Uv1Scale.X, b.Uv1Scale.Y); off = new Vector2(b.Uv1Offset.X, b.Uv1Offset.Y); }
                work.Add((xf, part, Mat(part.m), sc, off));
            }
        var res = new CmRawSurf[work.Count]; int done = 0;
        Parallel.For(0, work.Count, CmPar(job), w =>
        {
            var (xf, s, mat, sc, off) = work[w];
            bool mirrored = xf.Basis.Determinant() < 0f;
            var nb = xf.Basis.Inverse().Transposed();
            var r = new CmRawSurf { Name = s.name ?? "", Mat = mat, Pos = new Vector3[s.p.Length], Col = s.c };
            for (int i = 0; i < s.p.Length; i++) r.Pos[i] = xf * s.p[i];
            if (s.t != null)
            {
                r.Uv = new Vector2[s.t.Length];
                for (int i = 0; i < s.t.Length; i++) r.Uv[i] = s.t[i] * sc + off;
            }
            r.Idx = new int[s.i.Length];
            for (int t = 0; t + 2 < s.i.Length; t += 3)
            {
                r.Idx[t] = s.i[t];
                r.Idx[t + 1] = mirrored ? s.i[t + 1] : s.i[t + 2];   // the engine's clockwise → glTF's counter-clockwise (a mirrored node has already swapped it)
                r.Idx[t + 2] = mirrored ? s.i[t + 2] : s.i[t + 1];
            }
            if (s.n != null)
            {
                r.Nrm = new Vector3[s.n.Length];
                for (int i = 0; i < s.n.Length; i++) { var v = nb * s.n[i]; r.Nrm[i] = v.LengthSquared() > 1e-20f ? v.Normalized() : Vector3.Up; }
            }
            else CmSmoothNormals(r, null);
            res[w] = r;
            int d = System.Threading.Interlocked.Increment(ref done);
            job?.Report(0.3f + 0.28f * d / Math.Max(1, work.Count), $"Reading meshes: {d} of {work.Count}");
        });
        raw.Surfs.AddRange(res);
        foreach (var s in raw.Surfs) if (s.Col != null && s.Mat >= 0 && s.Mat < raw.Mats.Count) raw.Mats[s.Mat].VertexColors = true;
        return raw;
    }

    // ------------------------------------------------------------------ progress window (import and OBJ Editor)
    PanelContainer _cmjWin; Label _cmjName, _cmjStage, _cmjTime; ProgressBar _cmjBar; Button _cmjCancel; CmJob _cmjJob; ulong _cmjStart;

    CmJob CmJobBegin(string title)
    {
        if (_cmjWin == null)
        {
            _cmjWin = new PanelContainer { Name = "ModelProgress", Visible = false, CustomMinimumSize = new Vector2(480, 0) };
            var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 8);
            _cmjWin.AddChild(vb);
            _cmjName = new Label { ClipText = true, CustomMinimumSize = new Vector2(456, 0) };
            vb.AddChild(_cmjName);
            _cmjBar = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(456, 20) };
            vb.AddChild(_cmjBar);
            _cmjStage = new Label { ClipText = true, CustomMinimumSize = new Vector2(456, 0) };
            _cmjStage.AddThemeColorOverride("font_color", new Color(0.8f, 0.85f, 0.92f));
            vb.AddChild(_cmjStage);
            var foot = new HBoxContainer();
            _cmjTime = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _cmjTime.AddThemeColorOverride("font_color", new Color(0.65f, 0.7f, 0.78f));
            foot.AddChild(_cmjTime);
            _cmjCancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(100, 0) };
            _cmjCancel.Pressed += CmJobCancel;
            foot.AddChild(_cmjCancel);
            vb.AddChild(foot);
            var timer = new Godot.Timer { WaitTime = 0.05, Autostart = true };
            timer.Timeout += CmJobTick;
            _cmjWin.AddChild(timer);
            StartScreenTop().AddChild(_cmjWin);
        }
        var job = new CmJob();
        _cmjJob = job; _cmjStart = Time.GetTicksMsec();
        _cmjName.Text = title; _cmjStage.Text = "Starting…"; _cmjTime.Text = ""; _cmjBar.Value = 0; _cmjCancel.Disabled = false;
        _cmjWin.Visible = true; _cmjWin.MoveToFront();
        _cmjWin.ResetSize();
        var vs = GetViewport().GetVisibleRect().Size;
        _cmjWin.Position = (vs - _cmjWin.Size) * 0.5f;
        return job;
    }

    void CmJobCancel()
    {
        if (_cmjJob == null) return;
        _cmjJob.Cts.Cancel();
        _cmjStage.Text = "Cancelling…"; _cmjCancel.Disabled = true;
    }

    void CmJobTick()
    {
        var j = _cmjJob;
        if (j == null || !_cmjWin.Visible) return;
        _cmjBar.Indeterminate = j.Indeterminate;
        if (!j.Indeterminate) _cmjBar.Value = j.Frac * 100f;
        if (!j.Cts.IsCancellationRequested) _cmjStage.Text = j.Stage;
        float s = (Time.GetTicksMsec() - _cmjStart) / 1000f;
        _cmjTime.Text = s < 60 ? $"{s:0} s" : $"{(int)s / 60} min {(int)s % 60:00} s";
        if (j.Frac > 0.05f && !j.Indeterminate && s > 3f) { float left = s / j.Frac - s; _cmjTime.Text += left < 60 ? $", about {left:0} s left" : $", about {left / 60f:0.#} min left"; }
    }

    void CmJobEnd(CmJob j, bool big)
    {
        if (_cmjJob == j) { _cmjJob = null; _cmjBar.Indeterminate = false; _cmjWin.Visible = false; }
        if (big) Task.Run(() => GC.Collect());   // hand a big model's working memory back
    }

    // A wait the Cancel button can leave at once, for an engine call that cannot be stopped; what it returns later is freed.
    static async Task<T> CmLeavable<T>(Task<T> work, CmJob job, Action<T> discard = null)
    {
        var cancelled = new TaskCompletionSource();
        using var reg = job.Cts.Token.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(work, cancelled.Task) == work) return await work;
        if (discard != null) _ = work.ContinueWith(t => { if (t.IsCompletedSuccessfully) Callable.From(() => discard(t.Result)).CallDeferred(); });
        throw new OperationCanceledException();
    }
}
