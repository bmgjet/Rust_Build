using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using GTransform = Godot.Transform3D;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Create Custom Prefab (batch 11): a window where you draw a region on the map (box / polygon / lasso), name it and pick what
// to copy (prefabs, height, splat, biome, alpha, topology, roads/paths). Everything inside is saved to the custom prefabs
// folder (shows in the library). Placing it again reproduces the area: each terrain layer is captured at its own map
// resolution (PrefabBrushFile.terrLayers) and stamped back texel for texel when the placement is grid-aligned (Snap to
// terrain grid, yaw 0, no edge falloff). The Place Custom Prefab window chooses which layers to apply and how to blend
// (replace / raise only / lower only, edge falloff width, topology replace / add).
//
// Same files as other map editors' custom prefabs: member 1 options (selection circle diameter + fade + layer masks),
// prefabs / paths / IO / blocks as before, and the terrain as sidecar PNGs next to the file — <file>.heights (RGBA:
// R = low byte, B = high byte of the int16 height relative to the centre, G = 0, A = 1), .splat0/.splat1 (RGBA = splat
// layers 0-3 / 4-7), .biome (RGBA = biomes 0-3), .alpha, .topology (RGBA = int32 bitmask, little endian). The textures cover
// the square around the centre at each map layer's resolution, top PNG row = north. Their files load here too (sidecars
// are read into the same layer form) and ours load there.
public partial class Main
{
    sealed class CustomPrefabCopyOptions { public bool Prefabs = true, Height = true, Splat = true, Biome = true, Alpha = true, Topo = true, Paths = true; }
    static readonly string[] CustomPrefabCreateSideExt = { ".heights", ".splat0", ".splat1", ".biome", ".alpha", ".topology" };
    static readonly string[] CustomPrefabCreateKindNames = { "height", "splat", "biome", "alpha", "topology" };

    // ======================= map layer grids =======================
    // Texel (row, col) of layer `kind` sits at Godot world (x = -half + col*m, z = -half + row*m).
    bool CustomPrefabCreateGrid(int kind, out int res, out float m, out float half)
    {
        res = 0; m = 0f; half = _heightSize * 0.5f;
        switch (kind)
        {
            case 0: res = _heightRes; if (_heightRaw == null || res < 2) return false; m = _heightSize / (float)(res - 1); return true;
            case 1: res = _splatRes; if (_splat == null || res < 2) return false; m = _splatSize / (float)res; half = _splatSize * 0.5f; return true;
            case 2: res = _biomeRes; if (_biomeMap?.data == null || res < 2) return false; m = _heightSize / (float)res; return true;
            case 3: res = _alphaRes; if (_alphaMap?.data == null || res < 2) return false; m = _heightSize / (float)res; return true;
            case 4: res = _topoRes; if (_topo == null || res < 2) return false; m = _heightSize / (float)res; return true;
        }
        return false;
    }

    // Coarsest grid of the map (every layer + the decimated height grid prefabs stand on): a capture centre and a placement
    // point on this grid line up texel for texel in every layer.
    float CustomPrefabCreateGridStep()
    {
        float s = 0f;
        if (_heightRaw != null && _heightRes >= 2) s = Step * _heightSize / (float)(_heightRes - 1);
        for (int k = 1; k <= 4; k++) if (CustomPrefabCreateGrid(k, out _, out float m, out _)) s = Mathf.Max(s, m);
        return s;
    }

    void CustomPrefabCreateSnapPoint(ref float x, ref float z)
    {
        float s = CustomPrefabCreateGridStep(), half = _heightSize * 0.5f;
        if (s <= 0f) return;
        x = -half + Mathf.Round((x + half) / s) * s;
        z = -half + Mathf.Round((z + half) / s) * s;
    }

    // Placement snap (CustomGroupXf / PlaceCustomGroup): only for files captured on a grid like this map's.
    void CustomPrefabCreateSnap(ref float gx, ref float gz)
    {
        if (!_customPrefabCreateSnapOn || !CustomPrefabCreateSnappable(_customBrushFile)) return;
        CustomPrefabCreateSnapPoint(ref gx, ref gz);
    }

    PrefabBrushFile _customPrefabCreateSnapFile; bool _customPrefabCreateSnapOk;
    bool CustomPrefabCreateSnappable(PrefabBrushFile b)
    {
        if (b == null || !b.HasLayers) return false;
        if (ReferenceEquals(b, _customPrefabCreateSnapFile)) return _customPrefabCreateSnapOk;
        _customPrefabCreateSnapFile = b; _customPrefabCreateSnapOk = true;
        foreach (var L in b.terrLayers)
            if (!CustomPrefabCreateGrid(L.kind, out _, out float m, out _) || Mathf.Abs(L.spacing - m) > 1e-3f) { _customPrefabCreateSnapOk = false; break; }
        return _customPrefabCreateSnapOk;
    }

    static bool CustomPrefabCreateInside(List<Vector2> poly, float x, float z)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i]; var b = poly[j];
            if ((a.Y > z) != (b.Y > z) && x < (b.X - a.X) * (z - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    // 1 inside the region (beyond the falloff band), 0 outside, linear across the band of width `fade` inside the edge.
    static float CustomPrefabCreateWeight(float x, float z, Vector2[] poly, float fade)
    {
        if (poly == null) return 1f;
        bool inside = false; float best = float.MaxValue;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            var a = poly[i]; var b = poly[j];
            if ((a.Y > z) != (b.Y > z) && x < (b.X - a.X) * (z - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            if (fade > 0f)
            {
                float ex = b.X - a.X, ez = b.Y - a.Y, l2 = ex * ex + ez * ez;
                float t = l2 > 0f ? Mathf.Clamp(((x - a.X) * ex + (z - a.Y) * ez) / l2, 0f, 1f) : 0f;
                float dx = a.X + ex * t - x, dz = a.Y + ez * t - z, d2 = dx * dx + dz * dz;
                if (d2 < best) best = d2;
            }
        }
        if (!inside) return 0f;
        if (fade <= 0f) return 1f;
        return Mathf.Clamp(Mathf.Sqrt(best) / fade, 0f, 1f);
    }

    static Vector2[] CustomPrefabCreatePoly(PrefabBrushFile b)
    {
        if (b.region == null || b.region.Length < 6) return null;
        var p = new Vector2[b.region.Length / 2];
        for (int i = 0; i < p.Length; i++) p[i] = new Vector2(b.region[i * 2], b.region[i * 2 + 1]);
        return p;
    }

    static float[] CustomPrefabCreateCircle(float r, int n = 64)
    {
        var a = new float[n * 2];
        for (int i = 0; i < n; i++) { float t = i * Mathf.Tau / n; a[i * 2] = Mathf.Cos(t) * r; a[i * 2 + 1] = Mathf.Sin(t) * r; }
        return a;
    }

    // ======================= loading =======================
    PrefabBrushFile LoadCustomFile(string path)
    {
        var f = PrefabFile.Load(path);
        if (!f.HasLayers) CustomPrefabCreateReadSidecars(f, path);
        return f;
    }

    // Other editors' sidecar textures → layers. Pixel p of a w-wide texture sits at local -D/2 + p*D/(w-1) (D = options.Radius,
    // the diameter); the top PNG row is the far (+Z) edge. Channels outside the option masks are dropped like they drop them.
    void CustomPrefabCreateReadSidecars(PrefabBrushFile f, string path)
    {
        var o = f.options;
        if (o == null || o.Radius <= 0) return;
        float D = o.Radius;
        byte[] Read(string ext, out int w, out bool alpha)
        {
            w = 0; alpha = false;
            string p = path + ext;
            if (!System.IO.File.Exists(p)) return null;
            var img = new Image();
            if (img.LoadPngFromBuffer(System.IO.File.ReadAllBytes(p)) != Error.Ok || img.GetWidth() < 2 || img.GetWidth() != img.GetHeight()) return null;
            var fmt = img.GetFormat();
            alpha = fmt == Image.Format.La8 || fmt == Image.Format.Rgba8;
            if (fmt != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
            w = img.GetWidth();
            return img.GetData();
        }
        PBTerrLayer New(int kind, int w, int ch) => new PBTerrLayer { kind = kind, w = w, h = w, channels = ch, x0 = -D * 0.5f, z0 = -D * 0.5f, spacing = D / (w - 1), data = new byte[w * w * (kind == 0 ? 2 : kind == 4 ? 4 : ch)] };
        // layer row r (south → north) = PNG row w-1-r
        var hb = Read(".heights", out int hw, out _);
        if (hb != null)
        {
            var L = New(0, hw, 1);
            for (int r = 0; r < hw; r++) for (int c = 0; c < hw; c++)
            { int s = ((hw - 1 - r) * hw + c) * 4, d = (r * hw + c) * 2; L.data[d] = hb[s]; L.data[d + 1] = hb[s + 2]; }
            f.terrLayers.Add(L);
        }
        var s0 = Read(".splat0", out int sw0, out _); var s1 = Read(".splat1", out int sw1, out _);
        int sw = s0 != null ? sw0 : sw1;
        if ((s0 != null || s1 != null) && (s0 == null || s1 == null || sw0 == sw1) && o.SplatMask != 0)
        {
            var L = New(1, sw, 8); int plane = sw * sw;
            for (int r = 0; r < sw; r++) for (int c = 0; c < sw; c++)
            {
                int s = ((sw - 1 - r) * sw + c) * 4, d = r * sw + c;
                for (int k = 0; k < 8; k++)
                {
                    var src = k < 4 ? s0 : s1;
                    if (src != null && (o.SplatMask & (1 << k)) != 0) L.data[k * plane + d] = src[s + (k & 3)];
                }
            }
            f.terrLayers.Add(L);
        }
        var bb = Read(".biome", out int bw, out _);
        if (bb != null && o.BiomeMask != 0)
        {
            var L = New(2, bw, 5); int plane = bw * bw;
            for (int r = 0; r < bw; r++) for (int c = 0; c < bw; c++)
            {
                int s = ((bw - 1 - r) * bw + c) * 4, d = r * bw + c, sum = bb[s] + bb[s + 1] + bb[s + 2] + bb[s + 3];
                for (int k = 0; k < 5; k++)
                    if ((o.BiomeMask & (1 << k)) != 0) L.data[k * plane + d] = k < 4 ? bb[s + k] : (byte)Math.Clamp(255 - sum, 0, 255);
            }
            f.terrLayers.Add(L);
        }
        var ab = Read(".alpha", out int aw, out bool aa);
        if (ab != null)
        {
            var L = New(3, aw, 1);
            for (int r = 0; r < aw; r++) for (int c = 0; c < aw; c++) { int s = ((aw - 1 - r) * aw + c) * 4; L.data[r * aw + c] = ab[s + (aa ? 3 : 0)]; }
            f.terrLayers.Add(L);
        }
        var tb = Read(".topology", out int tw, out _);
        if (tb != null && o.TopologyMask != 0)
        {
            var L = New(4, tw, 1);
            for (int r = 0; r < tw; r++) for (int c = 0; c < tw; c++)
            {
                int s = ((tw - 1 - r) * tw + c) * 4, d = (r * tw + c) * 4;
                int v = (tb[s] | (tb[s + 1] << 8) | (tb[s + 2] << 16) | (tb[s + 3] << 24)) & o.TopologyMask;
                L.data[d] = (byte)v; L.data[d + 1] = (byte)(v >> 8); L.data[d + 2] = (byte)(v >> 16); L.data[d + 3] = (byte)(v >> 24);
            }
            f.terrLayers.Add(L);
        }
        if (f.HasLayers) { f.region = CustomPrefabCreateCircle(D * 0.5f); f.regionFade = Math.Max(0, o.Fade); }
    }

    // Old single-grid region captures (members 20-27) → layers, so they place through the same path with the same options.
    void CustomPrefabCreateFromLegacy(PrefabBrushFile b)
    {
        int side = b.terrSide, R = (side - 1) / 2, n = side * side;
        float sp = b.terrMeters / (side - 1);
        PBTerrLayer New(int kind, int ch) => new PBTerrLayer { kind = kind, w = side, h = side, channels = ch, x0 = -R * sp, z0 = -R * sp, spacing = sp, data = new byte[n * (kind == 0 ? 2 : kind == 4 ? 4 : ch)] };
        int Cell(int r, int c) => (side - 1 - r) * side + c;   // layer row r runs south → north, the old grid north → south
        short H(int cell) => (short)(b.terrHeight[cell * 2] | (b.terrHeight[cell * 2 + 1] << 8));
        short h0 = H(R * side + R);
        var hl = New(0, 1);
        for (int r = 0; r < side; r++) for (int c = 0; c < side; c++) { short v = (short)Math.Clamp(H(Cell(r, c)) - h0, short.MinValue, short.MaxValue); int d = (r * side + c) * 2; hl.data[d] = (byte)v; hl.data[d + 1] = (byte)(v >> 8); }
        b.terrLayers.Add(hl);
        if (b.terrSplat != null && b.terrSplat.Length == n * 8)
        {
            var L = New(1, 8);
            for (int r = 0; r < side; r++) for (int c = 0; c < side; c++) for (int k = 0; k < 8; k++) L.data[k * n + r * side + c] = b.terrSplat[Cell(r, c) * 8 + k];
            b.terrLayers.Add(L);
        }
        if (b.HasBiome)
        {
            int ch = b.terrBiomeChannels; var L = New(2, ch);
            for (int r = 0; r < side; r++) for (int c = 0; c < side; c++) for (int k = 0; k < ch; k++) L.data[k * n + r * side + c] = b.terrBiome[Cell(r, c) * ch + k];
            b.terrLayers.Add(L);
        }
        if (b.HasAlpha) { var L = New(3, 1); for (int r = 0; r < side; r++) for (int c = 0; c < side; c++) L.data[r * side + c] = b.terrAlpha[Cell(r, c)]; b.terrLayers.Add(L); }
        if (b.HasTopo) { var L = New(4, 1); for (int r = 0; r < side; r++) for (int c = 0; c < side; c++) Array.Copy(b.terrTopo, Cell(r, c) * 4, L.data, (r * side + c) * 4, 4); b.terrLayers.Add(L); }
        b.region = CustomPrefabCreateCircle(b.terrMeters * 0.5f);
        b.regionFade = b.terrMeters * 0.25f;
    }

    // StampBrushTerrain hook: true when this file's terrain goes through CustomPrefabCreateStamp.
    bool CustomPrefabCreateOwns(PrefabBrushFile b)
    {
        if (b == null || _heightRaw == null) return false;
        if (!b.HasLayers && b.terrSide >= 3 && b.terrHeight != null && b.terrHeight.Length == b.terrSide * b.terrSide * 2) CustomPrefabCreateFromLegacy(b);
        return b.HasLayers;
    }

    // ======================= stamping =======================
    bool _customPrefabCreatePrefabs = true, _customPrefabCreateHeight = true, _customPrefabCreateSplat = true, _customPrefabCreateBiome = true, _customPrefabCreateAlpha = true, _customPrefabCreateTopo = true, _customPrefabCreatePaths = true, _customPrefabCreateSnapOn = true;
    int _customPrefabCreateHeightMode, _customPrefabCreateTopoMode;   // height: 0 replace, 1 raise only, 2 lower only; topology: 0 replace, 1 add
    float _customPrefabCreateFalloff; PrefabBrushFile _customPrefabCreateFalloffFile;

    float CustomPrefabCreateFadeFor(PrefabBrushFile b)
    {
        if (!ReferenceEquals(b, _customPrefabCreateFalloffFile)) { _customPrefabCreateFalloffFile = b; _customPrefabCreateFalloff = Mathf.Max(0f, b.regionFade); _customPrefabCreateFalloffSpin?.SetValueNoSignal(_customPrefabCreateFalloff); }
        return _customPrefabCreateFalloff;
    }

    static bool CustomPrefabCreateCoord(PBTerrLayer L, float ux, float uz, out int c0, out int r0, out float fc, out float fr)
    {
        float c = (ux - L.x0) / L.spacing, r = (uz - L.z0) / L.spacing;
        c0 = r0 = 0; fc = fr = 0f;
        if (c < -1e-3f || r < -1e-3f || c > L.w - 1 + 1e-3f || r > L.h - 1 + 1e-3f) return false;
        float rc = Mathf.Round(c), rr = Mathf.Round(r);
        if (Mathf.Abs(c - rc) < 1e-3f) c = rc;
        if (Mathf.Abs(r - rr) < 1e-3f) r = rr;
        c0 = Math.Clamp((int)Mathf.Floor(c), 0, Math.Max(0, L.w - 2)); r0 = Math.Clamp((int)Mathf.Floor(r), 0, Math.Max(0, L.h - 2));
        fc = L.w < 2 ? 0f : Mathf.Clamp(c - c0, 0f, 1f); fr = L.h < 2 ? 0f : Mathf.Clamp(r - r0, 0f, 1f);
        return true;
    }

    static float CustomPrefabCreateBilerp(Func<int, int, float> v, int c0, int r0, float fc, float fr, int w, int h)
    {
        int c1 = Math.Min(c0 + 1, w - 1), r1 = Math.Min(r0 + 1, h - 1);
        float a = v(r0, c0), bb = fc > 0f ? v(r0, c1) : a, cc = fr > 0f ? v(r1, c0) : a, dd = fc > 0f && fr > 0f ? v(r1, c1) : (fc > 0f ? bb : cc);
        return (a * (1f - fc) + bb * fc) * (1f - fr) + (cc * (1f - fc) + dd * fc) * fr;
    }

    // Stamp the file's layers at (gx,gz) turned by yaw (the group frame the members use). Values are looked up in the
    // capture frame: aligned placements copy texels exactly, others interpolate (topology: nearest). Returns the undo ops.
    bool CustomPrefabCreateStamp(PrefabBrushFile b, float gx, float gz, float yaw, out List<IUndoable> tops)
    {
        tops = null;
        float fade = CustomPrefabCreateFadeFor(b);
        var poly = CustomPrefabCreatePoly(b);
        var inv = new Basis(Vector3.Up, yaw).Inverse();
        var rot = new Basis(Vector3.Up, yaw);
        var ops = new List<IUndoable>();
        int hres = _heightRes; float mH = _heightSize / (float)(hres - 1), hHalf = _heightSize * 0.5f;
        int ib = Math.Clamp((int)Mathf.Round((gz + hHalf) / mH), 0, hres - 1), jb = Math.Clamp((int)Mathf.Round((gx + hHalf) / mH), 0, hres - 1);
        int baseRaw = _heightRaw[ib * hres + jb];
        int chunkSpan = Step * Chunk;
        Span<float> sv = stackalloc float[8];
        foreach (var L in b.terrLayers)
        {
            bool on = L.kind switch { 0 => _customPrefabCreateHeight, 1 => _customPrefabCreateSplat, 2 => _customPrefabCreateBiome, 3 => _customPrefabCreateAlpha, 4 => _customPrefabCreateTopo, _ => false };
            if (!on || L.w < 1 || L.h < 1 || L.spacing <= 0f || !CustomPrefabCreateGrid(L.kind, out int res, out float m, out float half)) continue;
            float x1 = L.x0 + (L.w - 1) * L.spacing, z1 = L.z0 + (L.h - 1) * L.spacing;
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var (ux, uz) in new[] { (L.x0, L.z0), (x1, L.z0), (L.x0, z1), (x1, z1) })
            {
                var w = rot * new Vector3(ux, 0f, -uz);
                minX = Mathf.Min(minX, gx + w.X); maxX = Mathf.Max(maxX, gx + w.X); minZ = Mathf.Min(minZ, gz + w.Z); maxZ = Mathf.Max(maxZ, gz + w.Z);
            }
            int ic0 = Math.Max(0, (int)Mathf.Floor((minX + half) / m)), ic1 = Math.Min(res - 1, (int)Mathf.Ceil((maxX + half) / m));
            int ir0 = Math.Max(0, (int)Mathf.Floor((minZ + half) / m)), ir1 = Math.Min(res - 1, (int)Mathf.Ceil((maxZ + half) / m));
            if (ic0 > ic1 || ir0 > ir1) continue;
            int plane = L.w * L.h, mapPlane = res * res;
            var idx = new List<int>(); var oldB = new List<byte>(); var newB = new List<byte>();
            var hOld = new List<short>(); var hNew = new List<short>(); var tOld = new List<int>(); var tNew = new List<int>();
            int rMin = int.MaxValue, rMax = int.MinValue, cMin = int.MaxValue, cMax = int.MinValue;
            for (int ir = ir0; ir <= ir1; ir++)
            {
                float pz = -half + ir * m;
                for (int ic = ic0; ic <= ic1; ic++)
                {
                    float px = -half + ic * m;
                    var l = inv * new Vector3(px - gx, 0f, pz - gz);
                    float ux = l.X, uz = -l.Z;
                    float wgt = CustomPrefabCreateWeight(ux, uz, poly, fade);
                    if (wgt <= 0f || !CustomPrefabCreateCoord(L, ux, uz, out int c0, out int r0, out float fc, out float fr)) continue;
                    int t = ir * res + ic; bool changed = false;
                    switch (L.kind)
                    {
                        case 0:
                        {
                            float rel = CustomPrefabCreateBilerp((r, c) => (short)(L.data[(r * L.w + c) * 2] | (L.data[(r * L.w + c) * 2 + 1] << 8)), c0, r0, fc, fr, L.w, L.h);
                            float target = baseRaw + rel, cur = _heightRaw[t];
                            if ((_customPrefabCreateHeightMode == 1 && target <= cur) || (_customPrefabCreateHeightMode == 2 && target >= cur)) break;
                            float k = wgt >= 1f ? 1f : wgt * wgt * (3f - 2f * wgt);
                            short nv = (short)Math.Clamp(Mathf.Round(cur + (target - cur) * k), 0, short.MaxValue);
                            if (nv != _heightRaw[t]) { idx.Add(t); hOld.Add(_heightRaw[t]); hNew.Add(nv); changed = true; }
                            break;
                        }
                        case 1:
                        {
                            float sum = 0f;
                            for (int k = 0; k < 8; k++) { int kk = k; sv[k] = L.channels > k ? CustomPrefabCreateBilerp((r, c) => L.data[kk * plane + r * L.w + c], c0, r0, fc, fr, L.w, L.h) : 0f; sum += sv[k]; }
                            if (sum <= 0f) break;
                            float sc = Mathf.Abs(sum - 255f) > 3f ? 255f / sum : 1f;
                            for (int k = 0; k < 8; k++)
                            {
                                int a = k * mapPlane + t, ob = _splat[a];
                                int nb = Math.Clamp((int)Mathf.Round(ob + (sv[k] * sc - ob) * wgt), 0, 255);
                                if (nb != ob) { idx.Add(a); oldB.Add((byte)ob); newB.Add((byte)nb); changed = true; }
                            }
                            break;
                        }
                        case 2:
                        {
                            int mc = _biomeChannels; float s4 = 0f;
                            for (int k = 0; k < Math.Min(4, L.channels); k++) { int kk = k; sv[k] = CustomPrefabCreateBilerp((r, c) => L.data[kk * plane + r * L.w + c], c0, r0, fc, fr, L.w, L.h); s4 += sv[k]; }
                            if (L.channels >= 5) sv[4] = CustomPrefabCreateBilerp((r, c) => L.data[4 * plane + r * L.w + c], c0, r0, fc, fr, L.w, L.h);
                            else sv[4] = Mathf.Clamp(255f - s4, 0f, 255f);
                            for (int k = 0; k < mc && k < 5; k++)
                            {
                                if (k >= L.channels && k != 4) continue;
                                int a = k * mapPlane + t, ob = _biomeMap.data[a];
                                int nb = Math.Clamp((int)Mathf.Round(ob + (sv[k] - ob) * wgt), 0, 255);
                                if (nb != ob) { idx.Add(a); oldB.Add((byte)ob); newB.Add((byte)nb); changed = true; }
                            }
                            break;
                        }
                        case 3:
                        {
                            float v = CustomPrefabCreateBilerp((r, c) => L.data[r * L.w + c], c0, r0, fc, fr, L.w, L.h);
                            int ob = _alphaMap.data[t], nb = Math.Clamp((int)Mathf.Round(ob + (v - ob) * wgt), 0, 255);
                            if (nb != ob) { idx.Add(t); oldB.Add((byte)ob); newB.Add((byte)nb); changed = true; }
                            break;
                        }
                        case 4:
                        {
                            if (wgt < 0.5f) break;
                            int cc = Math.Clamp(c0 + (fc >= 0.5f ? 1 : 0), 0, L.w - 1), rr = Math.Clamp(r0 + (fr >= 0.5f ? 1 : 0), 0, L.h - 1), o = (rr * L.w + cc) * 4;
                            int v = L.data[o] | (L.data[o + 1] << 8) | (L.data[o + 2] << 16) | (L.data[o + 3] << 24);
                            int ov = _topo[t], nv = _customPrefabCreateTopoMode == 1 ? ov | v : v;
                            if (nv != ov) { idx.Add(t); tOld.Add(ov); tNew.Add(nv); changed = true; }
                            break;
                        }
                    }
                    if (changed) { rMin = Math.Min(rMin, ir); rMax = Math.Max(rMax, ir); cMin = Math.Min(cMin, ic); cMax = Math.Max(cMax, ic); }
                }
            }
            if (idx.Count == 0) continue;
            IUndoable op = null;
            // map texel rows → terrain chunk rect (chunks span Step*Chunk height texels)
            int Ch(int t) => Math.Clamp((int)((-half + t * m + hHalf) / mH) / chunkSpan, 0, _chunksX - 1);
            switch (L.kind)
            {
                case 0: op = new SculptOp(this, idx.ToArray(), hOld.ToArray(), hNew.ToArray(), Ch(rMin), Ch(rMax), Ch(cMin), Ch(cMax)); break;
                case 1: op = new PaintOp(this, idx.ToArray(), oldB.ToArray(), newB.ToArray(), Ch(rMin), Ch(rMax), Ch(cMin), Ch(cMax)); break;
                case 2: op = new PlanePaintOp(this, _biomeMap, "custom prefab biome", idx.ToArray(), oldB.ToArray(), newB.ToArray(), res); break;
                case 3: op = new PlanePaintOp(this, _alphaMap, "custom prefab alpha", idx.ToArray(), oldB.ToArray(), newB.ToArray(), res); break;
                case 4: op = new TopoPaintOp(this, idx.ToArray(), tOld.ToArray(), tNew.ToArray()); break;
            }
            op.DoRedo();
            if (L.kind == 0) BuildMinimap();
            ops.Add(op);
            if (L.kind == 0) TsSettle(TsSnapFromChange(idx, hOld), null, ops);   // gen41: rocks / trees the blend leaves floating or buried
        }
        if (ops.Count == 0) return false;
        tops = ops;
        return true;
    }

    // ======================= placing (PlaceCustomGroup) =======================
    // Terrain first (props land on the new ground), then members, IO and paths — one undo step.
    int PlaceCustomGroup(float gx, float gz)
    {
        bool terr = _customBrushFile?.HasTerrain == true;
        if ((_customGroup == null || _customGroup.Count == 0) && !terr && (_customBrushFile?.paths?.Count ?? 0) == 0) { GD.Print("[custom] no group loaded"); return 0; }
        CustomPrefabCreateSnap(ref gx, ref gz);
        var ops = new List<IUndoable>();
        bool stamped = StampBrushTerrain(gx, gz, out var terrainOps, _customYaw);
        if (terrainOps != null) ops.AddRange(terrainOps);
        var placedList = new List<Inst>();
        var groupXf = CustomGroupXf(gx, gz);
        int skipped = 0, members = _customGroup?.Count ?? 0;
        if (_customPrefabCreatePrefabs && _customGroup != null) PlaceWarmPaths(_customGroup.Select(e => pool.TryGet(e.id)));   // PlaceWarm.cs
        if (_customPrefabCreatePrefabs && _customGroup != null)
            foreach (var e in _customGroup)
            {
                string p = pool.TryGet(e.id);
                var go = p == null ? null : ResolveDataGo(p);
                if (go == null) { skipped++; continue; }
                var node = PlaceCustomMember(go, p, groupXf * CustomMemberLocal(e), e);
                if (node == null) { skipped++; continue; }
                world.AddChild(node);
                var ins = new Inst { Node = node, Id = e.id, MapIndex = -1, IsNew = true, NewPath = p, Modified = true };
                if (!string.IsNullOrEmpty(e.category) && e.category != "Decor" && e.category != BlockGenCat && !IsBlockInst(ins))
                    ins.Orig = new PrefabData { category = e.category, id = e.id };   // category carrier (monument_marker names); SaveTo builds the transform
                if (IsMonumentMarker(p)) SyncMarkerViz(ins);
                instances.Add(ins); _newPlacements.Add(p); placedList.Add(ins); NoteCustomMemberGrade(ins, e);
            }
        if (placedList.Count > 0) ops.Add(new ScatterOp(this, placedList, world));
        TagCustomGroup(placedList, _customGroupFile);   // one breakable group per placed custom prefab (PrefabBreakExtras.cs)
        PlaceCustomExtras(groupXf, placedList, ops);
        if (ops.Count == 1) Push(ops[0]);
        else if (ops.Count > 1) Push(new CompositeOp(stamped ? "custom prefab + terrain" : "custom prefab", ops));
        GD.Print($"[custom] placed group '{System.IO.Path.GetFileName(_customGroupFile)}' at ({gx:F2},{gz:F2}) yaw={Mathf.RadToDeg(_customYaw):F0}° members={placedList.Count}/{members}{(skipped > 0 ? $" ({skipped} unknown ids skipped)" : "")}{(stamped ? " +terrain" : "")}");
        return placedList.Count;
    }

    // Custom prefab IO + paths: positions are relative (Unity space) to the group origin. With `ops` the IO records and the
    // paths join the caller's undo step; without it they get their own (procedural custom prefabs).
    void PlaceCustomExtras(GTransform groupXf, List<Inst> placed, List<IUndoable> ops = null)
    {
        var b = _customBrushFile;
        if (b == null) return;
        Vector3 ToUnityWorld(RustBuild.MapIO.VectorData v)
        {
            var g = groupXf * new Vector3(v?.x ?? 0f, v?.y ?? 0f, -(v?.z ?? 0f));
            return new Vector3(g.X, g.Y, -g.Z);
        }
        Inst FindPlaced(string path, Vector3 u) => placed.Where(i => string.Equals(InstPath(i), path, StringComparison.OrdinalIgnoreCase))
                                                      .OrderBy(i => (InstUnityPos(i) - u).Length()).FirstOrDefault(i => (InstUnityPos(i) - u).Length() < 0.1f);
        var own = new List<IUndoable>();
        if (_customPrefabCreatePrefabs && b.ioData?.entities != null && b.ioData.entities.Count > 0)
        {
            var before = _io.Select(x => x.Clone()).ToList();
            var made = new List<(RustBuild.MapIO.PBIOEntity src, IOEntityRec rec)>();
            foreach (var e in b.ioData.entities)
            {
                var u = ToUnityWorld(e.position);
                var ins = FindPlaced(e.fullPath, u);
                if (ins != null) u = InstUnityPos(ins);
                var rec = new IOEntityRec
                {
                    fullPath = e.fullPath, ux = u.X, uy = u.Y, uz = u.Z, Inst = ins,
                    accessLevel = e.accessLevel, doorEffect = e.doorEffect, timerLength = e.timerLength, frequency = e.frequency,
                    unlimitedAmmo = e.unlimitedAmmo, peaceKeeper = e.peaceKeeper, autoTurretWeapon = e.autoTurretWeapon ?? "",
                    branchAmount = e.branchAmount, targetCounterNumber = e.targetCounterNumber, rcIdentifier = e.rcIdentifier ?? "",
                    counterPassthrough = e.counterPassthrough, floors = e.floors, phoneName = e.phoneName ?? "",
                };
                _io.Add(rec); made.Add((e, rec));
            }
            // CardReaderLevels.cs: a custom prefab saved by Rust Build before 0.19 has Rust's own 1..3 (no marker in this format)
            if (IoLevelsOneBased(made.Select(x => (IoIsCardReader(x.rec.fullPath), x.rec.accessLevel)), false, false))
                GD.Print($"[io] custom prefab: older Rust Build card reader levels, {IoLevelsConvert(made.Select(x => x.rec))} converted");
            IOConn Conv(RustBuild.MapIO.PBConnection c)
            {
                if (c == null || string.IsNullOrEmpty(c.fullPath)) return null;
                var u = ToUnityWorld(c.position);
                var tgt = made.Select(m => m.rec).Where(r => r.fullPath == c.fullPath).OrderBy(r => (new Vector3(r.ux, r.uy, r.uz) - u).Length()).FirstOrDefault();
                if (tgt != null && (new Vector3(tgt.ux, tgt.uy, tgt.uz) - u).Length() < 0.1f) u = new Vector3(tgt.ux, tgt.uy, tgt.uz);
                return new IOConn { fullPath = c.fullPath, x = u.X, y = u.Y, z = u.Z, input = c.input, connectedTo = c.connectedTo, type = c.type };
            }
            foreach (var (src, rec) in made)
            {
                if (src.inputs != null) foreach (var c in src.inputs) rec.inputs.Add(Conv(c));
                if (src.outputs != null) foreach (var c in src.outputs) rec.outputs.Add(Conv(c));
            }
            _ioDirty = true;
            RebuildIOVisuals(); RefreshIOPanel();
            own.Add(new EntityOp<IOEntityRec>("custom prefab io", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
            GD.Print($"[custom] +{made.Count} IO entity(ies), {made.Count(m => m.rec.Inst != null)} linked");
        }
        if (_customPrefabCreatePaths && b.paths != null && b.paths.Count > 0 && _world != null)
        {
            int n = 0;
            foreach (var p in b.paths)
            {
                if (p?.nodes == null || p.nodes.Length < 2) continue;
                var np = new RustBuild.MapIO.PathData
                {
                    name = p.name, spline = p.spline, start = p.start, end = p.end, width = p.width, innerPadding = p.innerPadding, outerPadding = p.outerPadding,
                    innerFade = p.innerFade, outerFade = p.outerFade, randomScale = p.randomScale, meshOffset = p.meshOffset, terrainOffset = p.terrainOffset,
                    splat = p.splat, topology = p.topology,
                    nodes = p.nodes.Select(nd => { var u = ToUnityWorld(nd); return new RustBuild.MapIO.VectorData(u.X, u.Y, u.Z); }).ToArray(),
                };
                _world.paths.Add(np);
                int ix = _world.paths.Count - 1;
                own.Add(new PathAddOp(this, MakePathViz(np, ix), ix, "custom prefab path"));
                n++;
            }
            GD.Print($"[custom] +{n} path(s)");
        }
        if (ops != null) ops.AddRange(own);
        else foreach (var o in own) Push(o);
    }

    // ======================= capturing =======================
    static string CustomPrefabCreateSafeName(string name)
    {
        name = (name ?? "").Trim().Replace('\\', '/');
        if (name.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) name = name[..^7];
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            foreach (var c in System.IO.Path.GetInvalidFileNameChars()) p = p.Replace(c, '_');
            return p.Trim().Trim('.');
        }).Where(p => p.Length > 0).ToArray();
        return string.Join("/", parts);
    }

    static string CustomPrefabCreatePathFor(string safe) => System.IO.Path.Combine(CustomPrefabDir, safe.Replace('/', System.IO.Path.DirectorySeparatorChar) + ".prefab");

    PrefabData CustomPrefabCreateMember(Inst ins, Vector3 originU)
    {
        uint id;
        if (ins.MapIndex >= 0) id = _world.prefabs[ins.MapIndex].id;
        else if (!pathToId.TryGetValue(ins.NewPath ?? "", out id)) id = pool.TryGetId(ins.NewPath) ?? 0u;
        if (id == 0u) return null;
        var xf = ins.Node.GlobalTransform;
        var p = new Vector3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z) - originU;
        UnityRotScale(xf.Basis, out var e, out var s);   // CustomPrefabCopies.cs
        return new PrefabData { category = ins.Orig?.category ?? "Decor", id = id, position = new VectorData(p.X, p.Y, p.Z), rotation = new VectorData(e.X, e.Y, e.Z), scale = new VectorData(s.X, s.Y, s.Z) };
    }

    // The same checksum the other editors write over the member list (id + position/rotation/scale, 3 high bytes per float).
    static string CustomPrefabCreateChecksum(List<PrefabData> list)
    {
        if (list.Count == 0) return string.Empty;
        var bytes = new List<byte>(list.Count * 40);
        void U(uint u) { bytes.Add((byte)u); bytes.Add((byte)(u >> 8)); bytes.Add((byte)(u >> 16)); bytes.Add((byte)(u >> 24)); }
        void F(float f) { if (f == 0f) f = 0f; uint u = BitConverter.SingleToUInt32Bits(f); bytes.Add((byte)(u >> 8)); bytes.Add((byte)(u >> 16)); bytes.Add((byte)(u >> 24)); }
        foreach (var p in list)
        {
            U(p.id);
            F(p.position?.x ?? 0f); F(p.position?.y ?? 0f); F(p.position?.z ?? 0f);
            F(p.rotation?.x ?? 0f); F(p.rotation?.y ?? 0f); F(p.rotation?.z ?? 0f);
            F(p.scale?.x ?? 0f); F(p.scale?.y ?? 0f); F(p.scale?.z ?? 0f);
        }
        return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes.ToArray())).ToLowerInvariant();
    }

    // One layer at its own resolution over the region's local bounding box (Unity space, + one texel of margin).
    PBTerrLayer CustomPrefabCreateCaptureLayer(int kind, float cx, float cz, float minX, float maxX, float minZ, float maxZ, int baseRaw)
    {
        if (!CustomPrefabCreateGrid(kind, out int res, out float m, out float half)) return null;
        int ic0 = Math.Clamp((int)Mathf.Floor((cx + minX + half) / m) - 1, 0, res - 1), ic1 = Math.Clamp((int)Mathf.Ceil((cx + maxX + half) / m) + 1, 0, res - 1);
        int ir0 = Math.Clamp((int)Mathf.Floor((cz - maxZ + half) / m) - 1, 0, res - 1), ir1 = Math.Clamp((int)Mathf.Ceil((cz - minZ + half) / m) + 1, 0, res - 1);
        int w = ic1 - ic0 + 1, h = ir1 - ir0 + 1;
        if (w < 1 || h < 1) return null;
        int ch = kind == 1 ? 8 : kind == 2 ? _biomeChannels : 1, plane = w * h, mp = res * res;
        var L = new PBTerrLayer { kind = kind, w = w, h = h, channels = ch, x0 = (-half + ic0 * m) - cx, z0 = cz - (-half + ir1 * m), spacing = m, data = new byte[plane * (kind == 0 ? 2 : kind == 4 ? 4 : ch)] };
        for (int k = 0; k < h; k++)
        {
            int ir = ir1 - k;   // layer rows run south → north (Unity +Z), map rows north → south
            for (int c = 0; c < w; c++)
            {
                int t = ir * res + ic0 + c, d = k * w + c;
                switch (kind)
                {
                    case 0: { short v = (short)Math.Clamp(_heightRaw[t] - baseRaw, short.MinValue, short.MaxValue); L.data[d * 2] = (byte)v; L.data[d * 2 + 1] = (byte)(v >> 8); break; }
                    case 1: for (int j = 0; j < 8; j++) L.data[j * plane + d] = _splat[j * mp + t]; break;
                    case 2: for (int j = 0; j < ch; j++) L.data[j * plane + d] = _biomeMap.data[j * mp + t]; break;
                    case 3: L.data[d] = _alphaMap.data[t]; break;
                    case 4: { int v = _topo[t]; L.data[d * 4] = (byte)v; L.data[d * 4 + 1] = (byte)(v >> 8); L.data[d * 4 + 2] = (byte)(v >> 16); L.data[d * 4 + 3] = (byte)(v >> 24); break; }
                }
            }
        }
        return L;
    }

    // Save a custom prefab: polyW = region (Godot world XZ) or null with `sel` = the selected prefabs only.
    // Returns the file path (null + message on failure).
    // centre: the anchor (Godot XZ) instead of the middle of the region (Custom Prefab Editor).
    string CustomPrefabCreateSave(string name, List<Vector2> polyW, List<Inst> sel, CustomPrefabCopyOptions o, out string msg, Vector2? centre = null)
    {
        msg = null;
        string safe = CustomPrefabCreateSafeName(name);
        if (safe.Length == 0) { msg = "Enter a name for the custom prefab."; return null; }
        if (_heightRaw == null) { msg = "No map loaded."; return null; }
        bool region = polyW != null && polyW.Count >= 3;
        float cx, cz;
        List<Inst> members;
        if (region)
        {
            cx = (polyW.Min(p => p.X) + polyW.Max(p => p.X)) * 0.5f; cz = (polyW.Min(p => p.Y) + polyW.Max(p => p.Y)) * 0.5f;
            if (centre is Vector2 cc) { cx = cc.X; cz = cc.Y; }
            CustomPrefabCreateSnapPoint(ref cx, ref cz);
            members = !o.Prefabs ? new List<Inst>() : instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && CustomPrefabCreateInside(polyW, i.Node.GlobalPosition.X, i.Node.GlobalPosition.Z)).ToList();
        }
        else
        {
            members = (sel ?? new List<Inst>()).Where(i => InstAlive(i) && i.Node.IsInsideTree()).ToList();
            if (members.Count == 0) { msg = "Select the prefabs to save first."; return null; }
            cx = (members.Min(i => i.Node.GlobalPosition.X) + members.Max(i => i.Node.GlobalPosition.X)) * 0.5f;
            cz = (members.Min(i => i.Node.GlobalPosition.Z) + members.Max(i => i.Node.GlobalPosition.Z)) * 0.5f;
            CustomPrefabCreateSnapPoint(ref cx, ref cz);
        }
        float cy = SampleTerrain(cx, cz);
        var originU = new Vector3(cx, cy, -cz);
        var file = new PrefabBrushFile();
        var kept = new List<Inst>();
        foreach (var ins in members) { var pd = CustomPrefabCreateMember(ins, originU); if (pd == null) continue; AddCustomMember(file, ins, pd); kept.Add(ins); }
        if (kept.Count > 0) SaveCustomIO(kept, originU, file);
        float maxR = 0f;
        if (region)
        {
            var loc = polyW.Select(p => new Vector2(p.X - cx, -(p.Y - cz))).ToList();   // Unity local
            file.region = loc.SelectMany(p => new[] { p.X, p.Y }).ToArray();
            maxR = loc.Max(p => p.Length());
            if (o.Paths && _world?.paths != null)
                foreach (var pd in _world.paths)
                {
                    if (pd?.nodes == null) continue;
                    var run = new List<VectorData>();
                    void Flush()
                    {
                        if (run.Count >= 2)
                            file.paths.Add(new PathData
                            {
                                name = pd.name, spline = pd.spline, start = pd.start, end = pd.end, width = pd.width, innerPadding = pd.innerPadding, outerPadding = pd.outerPadding,
                                innerFade = pd.innerFade, outerFade = pd.outerFade, randomScale = pd.randomScale, meshOffset = pd.meshOffset, terrainOffset = pd.terrainOffset,
                                splat = pd.splat, topology = pd.topology,
                                nodes = run.Select(v => new VectorData(v.x - originU.X, v.y - originU.Y, v.z - originU.Z)).ToArray(),
                            });
                        run.Clear();
                    }
                    foreach (var v in pd.nodes) { if (v != null && CustomPrefabCreateInside(polyW, v.x, -v.z)) run.Add(v); else Flush(); }
                    Flush();
                }
            int ib = Math.Clamp((int)Mathf.Round((cz + _heightSize * 0.5f) / (_heightSize / (float)(_heightRes - 1))), 0, _heightRes - 1);
            int jb = Math.Clamp((int)Mathf.Round((cx + _heightSize * 0.5f) / (_heightSize / (float)(_heightRes - 1))), 0, _heightRes - 1);
            int baseRaw = _heightRaw[ib * _heightRes + jb];
            float minX = loc.Min(p => p.X), maxX = loc.Max(p => p.X), minZ = loc.Min(p => p.Y), maxZ = loc.Max(p => p.Y);
            var want = new[] { o.Height, o.Splat, o.Biome, o.Alpha, o.Topo };
            for (int k = 0; k < 5; k++)
                if (want[k]) { var L = CustomPrefabCreateCaptureLayer(k, cx, cz, minX, maxX, minZ, maxZ, baseRaw); if (L != null) file.terrLayers.Add(L); }
        }
        if (file.prefabs.Count + file.serializedBlocks.list.Count == 0 && !file.HasLayers && file.paths.Count == 0)
        { msg = region ? "Nothing to save: the region has no prefabs and no terrain layer is ticked." : "The selection has no prefabs that can be saved."; return null; }
        int D = region ? Math.Max(2, (int)Mathf.Ceil(maxR * 2f)) : 0;
        bool has(int k) => file.terrLayers.Any(l => l.kind == k);
        file.options = region ? new PBOptions
        {
            Radius = D, Fade = Math.Clamp(D / 4, 1, 10),
            SplatMask = has(1) ? 0xFF : 0, BiomeMask = has(2) ? (_biomeChannels >= 5 ? 0x1F : 0x0F) : 0, TopologyMask = has(4) ? 0x7FFFFFFF : 0,
        } : new PBOptions();
        file.checksum = CustomPrefabCreateChecksum(file.prefabs);
        string path = CustomPrefabCreatePathFor(safe);
        try
        {
            PrefabFile.Save(path, file);
            CustomPrefabCreateWriteSidecars(path, cx, cz, cy, D, region ? file : null);
        }
        catch (Exception ex) { msg = "Save failed: " + ex.Message; return null; }
        GD.Print($"[prefabcreate] saved '{safe}' members={file.prefabs.Count}+{file.serializedBlocks.list.Count} layers=[{string.Join(",", file.terrLayers.Select(l => $"{CustomPrefabCreateKindNames[l.kind]} {l.w}x{l.h}"))}] paths={file.paths.Count} D={D} centre=({cx:F2},{cz:F2}) -> {path}");
        return path;
    }

    // Sidecar PNGs in the other editors' layout (see the header comment): the square ±D/2 around the centre, texel range
    // Index(normalized(x ± D/2)) of each map layer, heights relative to the centre's ground. Stale sidecars are removed.
    void CustomPrefabCreateWriteSidecars(string path, float cx, float cz, float cy, int D, PrefabBrushFile f)
    {
        foreach (var ext in CustomPrefabCreateSideExt) { try { if (System.IO.File.Exists(path + ext)) System.IO.File.Delete(path + ext); } catch { } }
        if (f == null || D <= 0) return;
        float ux = cx, uz = -cz, R = D * 0.5f;
        void Write(int kind, string ext, Func<int, int, int, int, (byte, byte, byte, byte)> px)
        {
            if (!f.terrLayers.Any(l => l.kind == kind) || !CustomPrefabCreateGrid(kind, out int res, out _, out float half)) return;
            float size = half * 2f;
            int Ix(float u) => Math.Clamp((int)((u + half) / size * res), 0, res - 1);
            int num = Ix(ux - R), num2 = Ix(uz - R), w = Ix(ux + R) - num;
            if (w < 2) return;
            var data = new byte[w * w * 4];
            for (int p = 0; p < w; p++)
            {
                int dz = Math.Clamp(num2 + (w - 1 - p), 0, res - 1), ir = res - 1 - dz;   // PNG row 0 = north edge
                for (int j = 0; j < w; j++)
                {
                    int ic = Math.Clamp(num + j, 0, res - 1);
                    var (r, g, b, a) = px(ir, ic, res, res * res);
                    int o = (p * w + j) * 4; data[o] = r; data[o + 1] = g; data[o + 2] = b; data[o + 3] = a;
                }
            }
            Image.CreateFromData(w, w, false, Image.Format.Rgba8, data).SavePng(path + ext);
        }
        float cyN = (cy - YOff) / MaxH;
        Write(0, ".heights", (ir, ic, res, mp) => { short s = (short)((_heightRaw[ir * res + ic] * 3.051944E-05f - cyN) * 32766f + 0.5f); return ((byte)s, 0, (byte)(s >> 8), 1); });
        Write(1, ".splat0", (ir, ic, res, mp) => { int t = ir * res + ic; return (_splat[t], _splat[mp + t], _splat[2 * mp + t], _splat[3 * mp + t]); });
        Write(1, ".splat1", (ir, ic, res, mp) => { int t = ir * res + ic; return (_splat[4 * mp + t], _splat[5 * mp + t], _splat[6 * mp + t], _splat[7 * mp + t]); });
        Write(2, ".biome", (ir, ic, res, mp) => { int t = ir * res + ic; var d = _biomeMap.data; return (d[t], d[mp + t], d[2 * mp + t], d[3 * mp + t]); });
        Write(3, ".alpha", (ir, ic, res, mp) => { byte v = _alphaMap.data[ir * res + ic]; return (v, v, v, v); });
        Write(4, ".topology", (ir, ic, res, mp) => { int v = _topo[ir * res + ic]; return ((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24)); });
    }

    // File ▸ Import ▸ Custom Prefab: a file from elsewhere is copied (with its sidecar textures) into the custom prefabs folder
    // so it stays in the library.
    string ImportCustomFile(string f)
    {
        try
        {
            string dir = System.IO.Path.GetFullPath(CustomPrefabDir);
            if (System.IO.Path.GetFullPath(f).StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return f;
            System.IO.Directory.CreateDirectory(dir);
            string dst = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(f));
            System.IO.File.Copy(f, dst, true);
            foreach (var ext in CustomPrefabCreateSideExt)
            {
                if (System.IO.File.Exists(f + ext)) System.IO.File.Copy(f + ext, dst + ext, true);
                else if (System.IO.File.Exists(dst + ext)) System.IO.File.Delete(dst + ext);
            }
            RebuildPrefabTree(_search?.Text ?? "");
            return dst;
        }
        catch (Exception ex) { GD.Print($"[prefabcreate] import copy failed: {ex.Message}"); return f; }
    }

    // ======================= preview patch (CustomExtrasNode) =======================
    void CustomPrefabCreatePatchNode(PrefabBrushFile b, bool ghost, Node3D root)
    {
        var hl = b.terrLayers.FirstOrDefault(l => l.kind == 0);
        var poly = CustomPrefabCreatePoly(b);
        float H(float ux, float uz)
        {
            if (hl == null || !CustomPrefabCreateCoord(hl, ux, uz, out int c0, out int r0, out float fc, out float fr)) return 0f;
            return CustomPrefabCreateBilerp((r, c) => (short)(hl.data[(r * hl.w + c) * 2] | (hl.data[(r * hl.w + c) * 2 + 1] << 8)), c0, r0, fc, fr, hl.w, hl.h) / 32766f * MaxH;
        }
        if (ghost)
        {
            if (poly == null) return;
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.LineStrip); im.SurfaceSetColor(new Color(1f, 0.9f, 0.3f, 0.95f));
            for (int i = 0; i <= poly.Length; i++)
            {
                var a = poly[i % poly.Length]; var c = poly[(i + 1) % poly.Length];
                int n = i == poly.Length ? 1 : Math.Max(1, (int)(a.DistanceTo(c) / 2f));
                for (int k = 0; k < n; k++) { var p = a.Lerp(c, k / (float)n); im.SurfaceAddVertex(new Vector3(p.X, H(p.X, p.Y) + 0.4f, -p.Y)); }
            }
            im.SurfaceEnd();
            root.AddChild(new MeshInstance3D { Name = "TerrainPatch", Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = true } });
            return;
        }
        if (hl == null) return;
        var sl = b.terrLayers.FirstOrDefault(l => l.kind == 1);
        int step = Math.Max(1, Math.Max(hl.w, hl.h) / 120), tris = 0;
        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles);
        Color Col(float ux, float uz)
        {
            if (sl == null || !CustomPrefabCreateCoord(sl, ux, uz, out int c0, out int r0, out _, out _)) return new Color(0.45f, 0.5f, 0.35f);
            int pl = sl.w * sl.h, o = r0 * sl.w + c0; float s = 0f; var acc = new Color(0, 0, 0);
            for (int j = 0; j < 8; j++) { float w = sl.data[j * pl + o]; s += w; acc += SplatLayerColors[j] * w; }
            return s > 0 ? new Color(acc.R / s, acc.G / s, acc.B / s) : new Color(0.45f, 0.5f, 0.35f);
        }
        for (int r = 0; r + step < hl.h; r += step)
            for (int c = 0; c + step < hl.w; c += step)
            {
                float ux0 = hl.x0 + c * hl.spacing, uz0 = hl.z0 + r * hl.spacing, ux1 = ux0 + step * hl.spacing, uz1 = uz0 + step * hl.spacing;
                if (poly != null && CustomPrefabCreateWeight((ux0 + ux1) * 0.5f, (uz0 + uz1) * 0.5f, poly, 0f) <= 0f) continue;
                foreach (var (x, z) in new[] { (ux0, uz0), (ux0, uz1), (ux1, uz0), (ux0, uz1), (ux1, uz1), (ux1, uz0) })
                { st.SetColor(Col(x, z)); st.AddVertex(new Vector3(x, H(x, z), -z)); }
                tris += 2;
            }
        if (tris == 0) return;
        st.GenerateNormals();
        root.AddChild(new MeshInstance3D { Name = "TerrainPatch", Mesh = st.Commit(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D { VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Roughness = 1f } });
    }
}
