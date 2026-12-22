using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// batch 10 "look9" test scenes + verifier (underwater fade, monument ground, rock terrain blend, heightmap import).
public partial class Main
{

    // Transparent surfaces of submerged prefab parts (lab windows, dive-site glass / decals) are sorted by their centre like
    // every transparent object, and the ocean is one huge mesh: they were drawn after the water, on top of the sea. Parts whose
    // bounds are below the sea level get a large negative sorting offset (drawn before the water, which then covers them);
    // a sliced sweep re-checks instances whose transform changed (placed, moved, map loaded). Hook in TerrainLayerHeightTick.
    int _uwSweep;
    const float UnderwaterSortOffset = -100000f;
    void UnderwaterSortTick()
    {
        int count = instances.Count;
        if (count == 0) return;
        for (int k = 0, n = SweepCount(count, GetProcessDeltaTime(), 2.0, 20, 150); k < n; k++)   // BackgroundSaver.cs
        {
            if (_uwSweep >= count) _uwSweep = 0;
            var ins = instances[_uwSweep++];
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            var xf = ins.Node.GlobalTransform;
            if (ins.Node.HasMeta("uw_xf") && (Transform3D)ins.Node.GetMeta("uw_xf") == xf) continue;
            ins.Node.SetMeta("uw_xf", xf);
            UnderwaterSortNode(ins.Node);
        }
    }
    void UnderwaterSortNode(Node3D root)
    {
        foreach (var n in root.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || mi.Mesh == null) continue;
            bool alpha = false;
            for (int s = 0; s < mi.Mesh.GetSurfaceCount() && !alpha; s++)
                alpha = mi.GetActiveMaterial(s) is BaseMaterial3D bm && bm.Transparency == BaseMaterial3D.TransparencyEnum.Alpha && bm.RenderPriority >= 0;
            if (!alpha) { if (mi.SortingOffset == UnderwaterSortOffset) mi.SortingOffset = 0f; continue; }
            var ab = mi.GlobalTransform * mi.GetAabb();
            mi.SortingOffset = ab.End.Y < -0.3f ? UnderwaterSortOffset : 0f;
        }
    }



    IEnumerable<(Inst ins, MeshInstance3D mi, int surf, Godot.Material m)> LookTestScenesSurfaces()
    {
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
            {
                if (n is not MeshInstance3D mi || mi.Mesh == null || !mi.IsVisibleInTree()) continue;
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                    for (var m = mi.GetSurfaceOverrideMaterial(s) ?? mi.MaterialOverride ?? mi.Mesh.SurfaceGetMaterial(s); m != null; m = m.NextPass)
                        yield return (ins, mi, s, m);
            }
        }
    }

    // Overlay passes (blend layers, terrain layer, detail, blended decals) must draw before the water: the water composites the
    // opaque scene behind it, anything sorted after it is painted on top of the sea (labs / dive sites / rocks "on the water").
    void LookTestScenesWater(List<string> fails, List<string> info)
    {
        int waterPrio = (_waterNode?.MaterialOverride as Godot.Material)?.RenderPriority ?? 0;
        int overlays = 0, badOverlay = 0, under = 0, underTransparent = 0;
        foreach (var (ins, mi, s, m) in LookTestScenesSurfaces())
        {
            bool overlay = m is ShaderMaterial sm && (sm.Shader == _terrainLayerShader || sm.Shader == _layerShaderBack || sm.Shader == _layerShaderTwo || sm.Shader == _terrainOverrideShader || (sm.ResourceName ?? "").EndsWith("_detailmul"))
                || (m is StandardMaterial3D d && d.HasMeta("decal") && d.Transparency == BaseMaterial3D.TransparencyEnum.Alpha);
            if (overlay) { overlays++; if (m.RenderPriority >= waterPrio) badOverlay++; }
            var ab = mi.GlobalTransform * mi.GetAabb();
            if (ab.End.Y < -0.5f)
            {
                under++;
                if (!overlay && m is BaseMaterial3D bm && bm.Transparency == BaseMaterial3D.TransparencyEnum.Alpha && m.RenderPriority >= waterPrio && mi.SortingOffset > -1000f) underTransparent++;
            }
        }
        if (_waterNode?.MaterialOverride is not ShaderMaterial) fails.Add("no ocean water material");
        if (badOverlay > 0) fails.Add($"{badOverlay}/{overlays} overlay passes sort after the water");
        if (underTransparent > 0) fails.Add($"{underTransparent} submerged transparent surfaces sort with the water");
        info.Add($"water: overlays={overlays} (prio<{waterPrio}) submergedSurfaces={under}");
    }

    // Terrain-layer coverage of the placed rocks (mean over vertices, the shader formulas on the CPU): the old pass covered the
    // BlendDetail=0 rocks completely.
    void LookTestScenesRocks(List<string> fails, List<string> info)
    {
        var per = new Dictionary<string, (double oldS, double newS, int n)>();
        foreach (var (ins, mi, s, m) in LookTestScenesSurfaces())
        {
            if (m is not ShaderMaterial sm || sm.Shader != _terrainLayerShader || mi.Mesh is not ArrayMesh am || !(bool)sm.GetShaderParameter("fades")) continue;
            var arr = am.SurfaceGetArrays(s);
            var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array(); var ns = arr[(int)Mesh.ArrayType.Normal].AsVector3Array();
            if (vs.Length == 0 || ns.Length != vs.Length) continue;
            var dir = (Vector3)sm.GetShaderParameter("world_dir"); float f = (float)sm.GetShaderParameter("factor"), fo = (float)sm.GetShaderParameter("falloff");
            bool det = (bool)sm.GetShaderParameter("blend_detail");
            var fa = (Vector4)sm.GetShaderParameter("fade_a"); var fb = (Vector2)sm.GetShaderParameter("fade_b"); var co = (Vector2)sm.GetShaderParameter("coat");
            float dt = (float)sm.GetShaderParameter("detail_t");
            static float S(float v) { v = Mathf.Clamp(v, 0f, 1f); return v * v * (3f - 2f * v); }
            var xf = mi.GlobalTransform; double so = 0, sn = 0; int step = System.Math.Max(1, vs.Length / 4000), cnt = 0;
            for (int i = 0; i < vs.Length; i += step)
            {
                var wp = xf * vs[i]; var wn = (xf.Basis * ns[i]).Normalized();
                float facing = Mathf.Clamp(wn.Dot(dir), 0f, 1f);
                so += Mathf.Min(Mathf.Pow(Mathf.Max((det ? facing : 1f) * (f + 1f), 0f), fo), 1f);   // the old pass
                float t = det ? facing : dt, ha = wp.Y - SampleTerrain(wp.X, wp.Z), k = (1f + t) * (f + 1f);
                float sa = S((ha - fa.X) / Mathf.Max(fa.Y, 1e-4f)), sb = S((facing - fa.Z) / Mathf.Max(fa.W, 1e-4f)), sc = S((ha - fb.X) / Mathf.Max(fb.Y, 1e-4f));
                float W(float v) => Mathf.Min(Mathf.Pow(Mathf.Max(v * k, 0f), fo), 1f);
                float wz = W(1f - sc), bl = Mathf.Min(W(facing * (1f - sa)) + W(sb), 1f) * wz;
                float c = Mathf.Min(Mathf.Pow(facing * (co.X + 1f) + 1e-6f, co.Y), 1f) * wz;
                sn += 1f - (1f - c) * (1f - bl); cnt++;
            }
            string key = System.IO.Path.GetFileNameWithoutExtension(PathOf(ins) ?? "?");
            var e = per.TryGetValue(key, out var v) ? v : (0, 0, 0);
            per[key] = (e.oldS + so, e.newS + sn, e.n + cnt);
        }
        if (per.Count == 0) { fails.Add("no placed rock with a terrain-layer pass"); return; }
        foreach (var (k, v) in per)
        {
            double o = v.oldS / v.n, n = v.newS / v.n;
            info.Add($"{k}:terrain {o:P0}->{n:P0}");
            if (n > 0.75) fails.Add($"{k} still {n:P0} terrain-covered");
        }
    }

    // Heightmap import: an analytic terrain written as an 8-bit (hmA²) and a 16-bit (hmB²) PNG, imported in Raw mode at the
    // map resolution: height error, slope error and creases (second differences beyond the analytic ones = the crosshatch),
    // new path vs. the old one (Godot 8-bit load + bilinear).
    void LookTestScenesHeightmap(List<string> fails, List<string> info, int hmA, int hmB)
    {
        int res = _heightRes; if (res < 64 || hmA < 16 || hmB < 16) { fails.Add("no map / bad sizes"); return; }
        string dir = System.IO.Path.Combine(UserDataDir, "look9_hm"); System.IO.Directory.CreateDirectory(dir);
        static float H(float u, float v) => -30f + 260f * Mathf.Exp(-((u - 0.4f) * (u - 0.4f) + (v - 0.45f) * (v - 0.45f)) / 0.03f)
            + 120f * Mathf.Exp(-((u - 0.7f) * (u - 0.7f) + (v - 0.7f) * (v - 0.7f)) / 0.01f) + 8f * Mathf.Sin(u * 23f) * Mathf.Cos(v * 17f);
        string p8 = System.IO.Path.Combine(dir, $"hm8_{hmA}.png"), p16 = System.IO.Path.Combine(dir, $"hm16_{hmB}.png");
        var l8 = new byte[hmA * hmA];
        for (int y = 0; y < hmA; y++) for (int x = 0; x < hmA; x++) l8[y * hmA + x] = (byte)System.Math.Clamp(System.Math.Round((H((x + 0.5f) / hmA, (y + 0.5f) / hmA) + 500f) / 1000f * 255f), 0, 255);
        Image.CreateFromData(hmA, hmA, false, Image.Format.L8, l8).SavePng(p8);
        var g16 = new ushort[hmB * hmB];
        for (int y = 0; y < hmB; y++) for (int x = 0; x < hmB; x++) g16[y * hmB + x] = (ushort)System.Math.Clamp(System.Math.Round((H((x + 0.5f) / hmB, (y + 0.5f) / hmB) + 500f) / 1000f * 65535f), 0, 65535);
        LookTestScenesWritePng16(p16, g16, hmB, hmB);
        var raw = new HmSettings { Mode = 1 };
        (double rms, double slope, double crease) Score(short[] hm)
        {
            double e2 = 0, s2 = 0, cr = 0; int n = 0; float mps = (float)_heightSize / (res - 1);
            float Hm(int r, int c) => YOff + hm[r * res + c] / 32766f * MaxH;
            float Ht(int r, int c) => H((c + 0.5f) / res, (r + 0.5f) / res);
            for (int r = 2; r < res - 2; r += 3)
                for (int c = 2; c < res - 2; c += 3)
                {
                    double d = Hm(r, c) - Ht(r, c); e2 += d * d;
                    double gx = (Hm(r, c + 1) - Hm(r, c - 1)) / (2 * mps), gt = (Ht(r, c + 1) - Ht(r, c - 1)) / (2 * mps); s2 += (gx - gt) * (gx - gt);
                    double lx = Hm(r, c + 1) - 2 * Hm(r, c) + Hm(r, c - 1), lt = Ht(r, c + 1) - 2 * Ht(r, c) + Ht(r, c - 1);
                    cr += System.Math.Abs(lx - lt); n++;
                }
            return (System.Math.Sqrt(e2 / n), System.Math.Sqrt(s2 / n), cr / n);
        }
        short[] Legacy(string path)
        {
            var im = Image.LoadFromFile(path); im.Convert(Image.Format.Rgb8);
            int w = im.GetWidth(), h = im.GetHeight(); var d = im.GetData(); var src = new float[w * h];
            for (int q = 0; q < w * h; q++) src[q] = (d[q * 3] + d[q * 3 + 1] + d[q * 3 + 2]) / 3f;
            var outp = new short[res * res];
            System.Threading.Tasks.Parallel.For(0, res, ti =>
            {
                for (int tj = 0; tj < res; tj++)
                    outp[ti * res + tj] = (short)System.Math.Clamp(System.Math.Round(SampleFloatBilinear(src, w, h, (tj + 0.5f) / res * w - 0.5f, (ti + 0.5f) / res * h - 0.5f) / 255f * 32766f), 0, 32766);
            });
            return outp;
        }
        foreach (var (path, label, maxRms, maxCrease) in new[] { (p8, $"8bit{hmA}", 1.6, 0.05), (p16, $"16bit{hmB}", 0.25, 0.02) })
        {
            var src = HmLoadSource(path, out int w, out int h, out string kind);
            if (src == null) { fails.Add(label + " not loaded"); continue; }
            var now = Score(HmiConvert(src, w, h, res, raw, null));
            var old = Score(Legacy(path));
            info.Add($"{label}({kind}): rms {old.rms:F2}->{now.rms:F2}m slope {old.slope:F3}->{now.slope:F3} crease {old.crease:F3}->{now.crease:F3}");
            if (now.rms > maxRms || now.crease > maxCrease) fails.Add($"{label} rms {now.rms:F2} crease {now.crease:F3}");
            if (label.StartsWith("16") && !kind.StartsWith("16-bit")) fails.Add("16-bit PNG read as " + kind);
        }
        // our packed export still round-trips exactly
        string pk = System.IO.Path.Combine(dir, "packed.png");
        ExportHeightmapPng(pk);
        var ps = HmLoadSource(pk, out int pw, out int ph, out string pkind);
        var back = HmiConvert(ps, pw, ph, res, raw, null);
        int diff = 0; for (int i = 0; i < back.Length; i++) if (back[i] != System.Math.Clamp((int)_heightRaw[i], 0, 32766)) diff++;
        info.Add($"packed({pkind}) diff={diff}");
        if (diff > 0) fails.Add($"packed round trip {diff} texels differ");
    }


    static void LookTestScenesWritePng16(string path, ushort[] v, int w, int h)
    {
        using var raw = new System.IO.MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(raw, System.IO.Compression.CompressionLevel.Fastest, true))
        {
            var row = new byte[1 + w * 2];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++) { ushort s = v[y * w + x]; row[1 + x * 2] = (byte)(s >> 8); row[2 + x * 2] = (byte)s; }
                z.Write(row, 0, row.Length);
            }
        }
        using var f = System.IO.File.Create(path);
        static uint Crc(byte[] d, uint c) { foreach (byte b in d) { c ^= b; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; } return c; }
        void Chunk(string type, byte[] data)
        {
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            f.Write(new[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length });
            f.Write(t); f.Write(data);
            uint crc = Crc(data, Crc(t, 0xFFFFFFFFu)) ^ 0xFFFFFFFFu;
            f.Write(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
        }
        f.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        Chunk("IHDR", new byte[] { (byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h, 16, 0, 0, 0, 0 });
        Chunk("IDAT", raw.ToArray());
        Chunk("IEND", System.Array.Empty<byte>());
    }
}
