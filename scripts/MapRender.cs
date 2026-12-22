using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Timer = Godot.Timer;

namespace RustBuild;

// File ▸ Render Map…: a top-down map image like the game server's MapImageRenderer (same colour constants, splat
// blend order, sun shading, shore-distance water and offshore depth tint, brightness/contrast) and the standard map
// renderer (sun power / brightness / contrast sliders, grid, monuments), plus layer views and overlays: height,
// splat, biome, topology, alpha, roads/rails/rivers/powerlines, prefab dots, monument markers + names, the Rust
// grid (MapHelper: cells = floor(size/146.28572), A0 top-left) with labels, map border, server-style ocean margin.
// Everything is CPU work on byte buffers: a main-thread snapshot (arrays, paths, prefab positions, monument names,
// glyph bitmaps from the editor's font) then Task.Run → Godot Image → PNG. Image row 0 = north (Godot −Z).
public partial class Main
{
    sealed class RmOpts
    {
        public int Res = 2048, Base, TopoLayer = -1;   // Base: 0 Terrain, 1 Height, 2 Splat, 3 Biome, 4 Topology, 5 Alpha
        public bool Water = true, Shade = true, Roads = true, Rails = true, Rivers = true, Power = false;
        public bool Prefabs, Monuments = true, Names = true, Grid = true, GridLabels = true, Border = true, Margin, Tunnels = true, LightOverlay, BiomeColors;
        public float SunPower = 0.65f, Brightness = 1.05f, Contrast = 0.94f, Relief = 1f, BiomeBlend = 0.5f, BiomeContrast = 0.9f;
        public Color[] Col = (Color[])RmDefaultColors.Clone();   // [type * 6 + variant], see RmColorTypes / RmColorVariants
        public System.Threading.CancellationToken Ct;   // CancelButtons.cs: export Cancel stops the rows
        public RmOpts Clone() { var c = (RmOpts)MemberwiseClone(); c.Col = (Color[])Col.Clone(); return c; }
        public Vector3 V(int type, int variant = 0) { var k = Col[type * 6 + variant]; return new Vector3(k.R, k.G, k.B); }
    }
    sealed class RmGlyph { public int W, H; public byte[] A; public float OffX, OffY, Adv; }
    sealed class RmFont { public readonly Dictionary<char, RmGlyph> G = new(); public float Ascent, Descent; }
    sealed class RmPath { public int Kind; public float Width; public float[] XZ; }   // Kind 0 road 1 rail 2 river 3 power
    // Standard map-image splat colour defaults: per type the plain splat colour and
    // its Arid/Temperate/Tundra/Arctic/Jungle variants ("Use Biome Colors"). Grid/Monument: [0] dark, [1] light overlay.
    static readonly string[] RmColorTypes = { "Dirt", "Snow", "Sand", "Rock", "Grass", "Forest", "Stones", "Gravel", "Water", "Offshore", "Grid", "Monument" };
    static readonly string[] RmColorVariants = { "Splat", "Arid", "Temperate", "Tundra", "Arctic", "Jungle" };
    static readonly Color[] RmDefaultColors = RmDefColors();
    static Color[] RmDefColors()
    {
        float[][] t =
        {
            new[] { 0.6000f, 0.4784f, 0.3294f, 0.6000f, 0.4235f, 0.3294f, 0.6000f, 0.4784f, 0.3294f, 0.4706f, 0.3882f, 0.2980f, 0.6784f, 0.5608f, 0.4118f, 0.6000f, 0.4784f, 0.3294f },
            new[] { 0.8627f, 0.9294f, 0.9412f, 0.8627f, 0.9294f, 0.9412f, 0.8627f, 0.9294f, 0.9412f, 0.8627f, 0.9294f, 0.9412f, 0.8627f, 0.9294f, 0.9412f, 0.8627f, 0.9294f, 0.9412f },
            new[] { 0.6980f, 0.6588f, 0.5294f, 0.6118f, 0.4471f, 0.3804f, 0.6980f, 0.6588f, 0.5294f, 0.6510f, 0.5216f, 0.3843f, 0.6588f, 0.7059f, 0.7373f, 0.6980f, 0.6588f, 0.5294f },
            new[] { 0.4000f, 0.3922f, 0.3765f, 0.4706f, 0.3569f, 0.2392f, 0.6588f, 0.5569f, 0.3451f, 0.5294f, 0.4627f, 0.3765f, 0.3294f, 0.2941f, 0.2235f, 0.6588f, 0.6068f, 0.3451f },
            new[] { 0.3529f, 0.3686f, 0.2039f, 0.7176f, 0.5961f, 0.4549f, 0.4863f, 0.5098f, 0.2824f, 0.6235f, 0.4745f, 0.2902f, 0.9057f, 0.8706f, 0.7305f, 0.4863f, 0.5098f, 0.2824f },
            new[] { 0.2484f, 0.3000f, 0.0703f, 0.6321f, 0.3463f, 0.2892f, 0.6038f, 0.4146f, 0.3047f, 0.5660f, 0.3617f, 0.2910f, 0.7069f, 0.6628f, 0.5680f, 0.6226f, 0.4470f, 0.1972f },
            new[] { 0.1373f, 0.2784f, 0.2762f, 0.1373f, 0.2784f, 0.2745f, 0.1373f, 0.2784f, 0.2745f, 0.1373f, 0.2784f, 0.2745f, 0.1373f, 0.2784f, 0.2745f, 0.1373f, 0.2784f, 0.2745f },
            new[] { 0.2500f, 0.2434f, 0.2204f, 0.2510f, 0.2431f, 0.2196f, 0.2510f, 0.2431f, 0.2196f, 0.2510f, 0.2431f, 0.2196f, 0.2510f, 0.2431f, 0.2196f, 0.2510f, 0.2431f, 0.2196f },
        };
        var c = new Color[RmColorTypes.Length * 6];
        for (int i = 0; i < c.Length; i++) c[i] = new Color(1, 1, 1);
        for (int ty = 0; ty < t.Length; ty++) for (int v = 0; v < 6; v++) c[ty * 6 + v] = new Color(t[ty][v * 3], t[ty][v * 3 + 1], t[ty][v * 3 + 2]);
        // exact MapImageRenderer floats for the plain splat colours (other editors use the same, rounded through 8-bit colour)
        Vector3[] game = { new(0.6f, 0.47959462f, 0.33f), new(0.86274517f, 0.9294118f, 0.94117653f), new(0.7f, 0.65968585f, 0.5277487f), new(0.4f, 0.39379844f, 0.37519377f), new(0.35486364f, 0.37f, 0.2035f), new(0.24843751f, 0.3f, 9f / 128f), new(7f / 51f, 0.2784314f, 0.2761563f), new(0.25f, 37f / 152f, 0.22039475f) };
        for (int ty = 0; ty < 8; ty++) c[ty * 6] = new Color(game[ty].X, game[ty].Y, game[ty].Z);
        c[8 * 6] = new Color(0.16941601f, 0.31755757f, 0.36200002f); c[9 * 6] = new Color(0.04090196f, 0.22060032f, 14f / 51f);
        c[10 * 6] = new Color(0.1033f, 0.1033f, 0.1033f, 0.77f); c[10 * 6 + 1] = new Color(0.6321f, 0.6321f, 0.6321f, 0.6f);
        c[11 * 6] = new Color(0.1330f, 0.1330f, 0.1330f); c[11 * 6 + 1] = new Color(0.6942f, 0.6942f, 0.6942f);
        return c;
    }
    sealed class RmSnap
    {
        public float Size; public short[] H; public int HRes;
        public byte[] Splat; public int SRes;
        public int[] Topo; public int TRes;
        public byte[] Biome; public int BRes, BCh;
        public byte[] Alpha; public int ARes;
        public byte[] Water; public int WRes;
        public List<RmPath> Paths = new();
        public List<Vector2> Prefabs = new();
        public List<(Vector2 p, string name)> Monuments = new();
        public List<float[]> Tunnels = new();   // Unity x/z triangles (6 floats each), packed per mesh instance
        public RmFont NameFont, GridFont;
    }

    // MapImageRenderer constants
    static readonly Vector3 RmStart = new(0.28627452f, 23f / 85f, 0.24705884f), RmWater = new(0.16941601f, 0.31755757f, 0.36200002f), RmOffShore = new(0.04090196f, 0.22060032f, 14f / 51f);
    static readonly Vector3 RmGravel = new(0.25f, 37f / 152f, 0.22039475f), RmDirt = new(0.6f, 0.47959462f, 0.33f), RmSand = new(0.7f, 0.65968585f, 0.5277487f), RmGrass = new(0.35486364f, 0.37f, 0.2035f);
    static readonly Vector3 RmForest = new(0.24843751f, 0.3f, 9f / 128f), RmRock = new(0.4f, 0.39379844f, 0.37519377f), RmSnow = new(0.86274517f, 0.9294118f, 0.94117653f), RmPebble = new(7f / 51f, 0.2784314f, 0.2761563f);
    static readonly Vector3 RmSunDir = new Vector3(0.95f, 2.87f, 2.37f).Normalized();
    // splat planes in editor order (Dirt, Snow, Sand, Rock, Grass, Forest, Stones, Gravel); blended in the game's order
    static readonly int[] RmSplatOrder = { 7, 6, 3, 0, 4, 5, 2, 1 };
    static readonly Vector3[] RmSplatCol = { RmDirt, RmSnow, RmSand, RmRock, RmGrass, RmForest, RmPebble, RmGravel };
    static readonly Vector3[] RmBiomeCol = { new(0.82f, 0.68f, 0.42f), new(0.38f, 0.58f, 0.28f), new(0.56f, 0.50f, 0.36f), new(0.92f, 0.95f, 0.98f), new(0.14f, 0.42f, 0.20f) };
    static readonly string[] RmBaseNames = { "Terrain (game colours)", "Height", "Splat", "Biome", "Topology", "Alpha" };
    const float RmGridCell = 146.28572f;

    // ---------------------------------------------------------------- snapshot (main thread)
    readonly Dictionary<string, string> _rmMonNames = new();
    string MonumentMapName(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_rmMonNames.TryGetValue(path, out var n)) return n;
        n = null;
        if (path.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase))
        {
            var go = ResolveDataGo(path);   // FerriteShim.cs
            System.Collections.IDictionary f = null;
            try { f = go == null ? null : FindMBFields(go, "MonumentInfo") ?? FindMBFields(go, "LandmarkInfo"); } catch { }
            if (f != null)
            {
                bool show = !f.Contains("shouldDisplayOnMap") || System.Convert.ToBoolean(f["shouldDisplayOnMap"]);
                string eng = (f.Contains("displayPhrase") && f["displayPhrase"] is System.Collections.IDictionary ph && ph.Contains("english")) ? ph["english"] as string : null;
                if (show) n = !string.IsNullOrWhiteSpace(eng) ? eng.Trim() : PrettyPrefabName(path);
            }
        }
        _rmMonNames[path] = n;
        return n;
    }
    static string PrettyPrefabName(string path)
    {
        var s = System.IO.Path.GetFileNameWithoutExtension(path).Replace('_', ' ').Replace('.', ' ');
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+\d+$", "");
        return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);
    }

    RmSnap RmSnapshot(RmOpts o, int px)
    {
        var s = new RmSnap { Size = _heightSize, H = _heightRaw, HRes = _heightRes, Splat = _splat, SRes = _splatRes, Topo = _topo, TRes = _topoRes };
        if (_biomeMap?.data != null && _biomeRes >= 2) { s.Biome = _biomeMap.data; s.BRes = _biomeRes; s.BCh = System.Math.Min(_biomeChannels, s.Biome.Length / (_biomeRes * _biomeRes)); }
        if (_alphaMap?.data != null && _alphaRes >= 2) { s.Alpha = _alphaMap.data; s.ARes = _alphaRes; }
        var wb = _world?.maps?.Find(m => m.name == "water");
        if (wb?.data != null) { int wr = (int)System.Math.Round(System.Math.Sqrt(wb.data.Length / 2)); if (wr * wr * 2 == wb.data.Length) { s.Water = wb.data; s.WRes = wr; } }
        if (_world?.paths != null)
            foreach (var p in _world.paths)
            {
                if (p?.nodes == null || p.nodes.Length < 2) continue;
                string nm = (p.name ?? "").ToLowerInvariant();
                int kind = nm.Contains("rail") ? 1 : nm.Contains("river") ? 2 : nm.Contains("power") ? 3 : nm.Contains("road") ? 0 : -1;
                if (kind < 0) continue;
                var xz = new float[p.nodes.Length * 2];
                for (int i = 0; i < p.nodes.Length; i++) { xz[i * 2] = p.nodes[i].x; xz[i * 2 + 1] = p.nodes[i].z; }
                s.Paths.Add(new RmPath { Kind = kind, Width = p.width, XZ = xz });
            }
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            var gp = ins.Node.GlobalPosition;
            var up = new Vector2(gp.X, -gp.Z);   // Unity x/z
            if (o.Prefabs) s.Prefabs.Add(up);
            string ipath = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (o.Monuments || o.Names)
            {
                string name = MonumentMapName(ipath);
                if (name != null) s.Monuments.Add((up, name));
            }
            if (o.Tunnels && ipath != null && ipath.StartsWith("assets/bundled/prefabs/autospawn/tunnel", System.StringComparison.OrdinalIgnoreCase)) RmTunnelTris(ins.Node, s.Tunnels);
        }
        RmMarkersSnap(s, o, px);   // RichTextNames.cs: monument_marker names
        float total = px * (o.Margin ? 1f + 2000f / System.Math.Max(1f, _heightSize) : 1f);
        if (o.Names && s.Monuments.Count > 0)
            s.NameFont = RmBuildFont((int)System.Math.Clamp(px / 75f, 9f, 96f), string.Concat(s.Monuments.Select(m => m.name.ToUpperInvariant())));
        if (o.Grid && o.GridLabels)
        {
            int cells = System.Math.Max(1, (int)System.Math.Floor(_heightSize / RmGridCell + 0.001f));
            s.GridFont = RmBuildFont((int)System.Math.Clamp(px / (float)cells * 0.11f, 7f, 48f), "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
        }
        return s;
    }

    // Train tunnel footprint (drawn from the DungeonGridCell meshes seen from above): every visible mesh
    // of a tunnel cell, projected onto Unity x/z. Local triangle lists are cached per Mesh.
    readonly Dictionary<ulong, float[]> _rmMeshTris = new();
    void RmTunnelTris(Node n, List<float[]> outTris)
    {
        if (n is MeshInstance3D mi && mi.Visible && mi.Mesh != null)
        {
            ulong key = mi.Mesh.GetInstanceId();
            if (!_rmMeshTris.TryGetValue(key, out var loc))
            {
                var l = new List<float>();
                for (int si = 0; si < mi.Mesh.GetSurfaceCount(); si++)
                {
                    var arr = MeshArrays(mi.Mesh, si);
                    if (arr == null || arr.Count <= (int)Godot.Mesh.ArrayType.Index) continue;
                    var v = arr[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
                    var ix = arr[(int)Godot.Mesh.ArrayType.Index].AsInt32Array();
                    if (v == null || v.Length == 0) continue;
                    if (ix == null || ix.Length == 0) { ix = new int[v.Length - v.Length % 3]; for (int i = 0; i < ix.Length; i++) ix[i] = i; }
                    for (int i = 0; i < ix.Length - ix.Length % 3; i++) { var a = v[ix[i]]; l.Add(a.X); l.Add(a.Y); l.Add(a.Z); }
                }
                _rmMeshTris[key] = loc = l.ToArray();
            }
            if (loc.Length > 0)
            {
                var xf = mi.GlobalTransform;
                var w = new float[loc.Length / 3 * 2];
                for (int i = 0, j = 0; i + 2 < loc.Length; i += 3, j += 2) { var p = xf * new Vector3(loc[i], loc[i + 1], loc[i + 2]); w[j] = p.X; w[j + 1] = -p.Z; }
                outTris.Add(w);
            }
        }
        foreach (var c in n.GetChildren()) if (c is not Node3D n3 || n3.Visible) RmTunnelTris(c, outTris);
    }

    // Glyph coverage bitmaps from the UI font through the TextServer (font atlas images are CPU-side).
    RmFont RmBuildFont(int size, string chars)
    {
        var f = new RmFont();
        try
        {
            var font = ThemeDB.FallbackFont;
            var ts = TextServerManager.GetPrimaryInterface();
            var rids = font.GetRids();
            if (rids.Count == 0) return f;
            var rid = (Rid)rids[0];
            var sz = new Vector2I(size, 0);
            f.Ascent = (float)ts.FontGetAscent(rid, size); f.Descent = (float)ts.FontGetDescent(rid, size);
            var atlases = new Dictionary<long, Image>();
            foreach (char c in chars.Distinct())
            {
                if (f.G.ContainsKey(c)) continue;
                long gi = ts.FontGetGlyphIndex(rid, size, c, 0);
                ts.FontRenderGlyph(rid, sz, gi);
                var g = new RmGlyph { Adv = ts.FontGetGlyphAdvance(rid, size, gi).X };
                var off = ts.FontGetGlyphOffset(rid, sz, gi);
                var uv = ts.FontGetGlyphUVRect(rid, sz, gi);
                long ti = ts.FontGetGlyphTextureIdx(rid, sz, gi);
                g.OffX = off.X; g.OffY = off.Y;
                if (ti >= 0 && uv.Size.X >= 1 && uv.Size.Y >= 1)
                {
                    if (!atlases.TryGetValue(ti, out var atl)) { atl = ts.FontGetTextureImage(rid, sz, ti); if (atl != null && atl.IsCompressed()) atl.Decompress(); atlases[ti] = atl; }
                    if (atl != null && !atl.IsEmpty())
                    {
                        int x0 = (int)uv.Position.X, y0 = (int)uv.Position.Y, w = (int)uv.Size.X, h = (int)uv.Size.Y;
                        g.W = w; g.H = h; g.A = new byte[w * h];
                        bool lum = atl.GetFormat() == Image.Format.La8 || atl.GetFormat() == Image.Format.Rgba8 || atl.GetFormat() == Image.Format.L8;
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                            {
                                int ax = x0 + x, ay = y0 + y;
                                if (ax < 0 || ay < 0 || ax >= atl.GetWidth() || ay >= atl.GetHeight()) continue;
                                var col = atl.GetPixel(ax, ay);
                                g.A[y * w + x] = (byte)Mathf.Clamp((atl.GetFormat() == Image.Format.L8 ? col.R : col.A) * 255f, 0f, 255f);
                            }
                        _ = lum;
                    }
                }
                f.G[c] = g;
            }
        }
        catch (System.Exception e) { GD.Print("[rendermap] font: " + e.Message); }
        return f;
    }

    // ---------------------------------------------------------------- renderer (worker thread)
    static float RmH(RmSnap s, float u, float v)
    {
        int r = s.HRes; float fx = Mathf.Clamp(u, 0f, 1f) * (r - 1), fy = Mathf.Clamp(v, 0f, 1f) * (r - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = System.Math.Min(x0 + 1, r - 1), y1 = System.Math.Min(y0 + 1, r - 1);
        float tx = fx - x0, ty = fy - y0;
        float a = s.H[y0 * r + x0], b = s.H[y0 * r + x1], c = s.H[y1 * r + x0], d = s.H[y1 * r + x1];
        float raw = (a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty;
        return -500f + raw / 32766f * 1000f;
    }
    static void RmBil(int res, float u, float v, out int i00, out int i01, out int i10, out int i11, out float tx, out float ty)
    {
        float fx = Mathf.Clamp(u * res - 0.5f, 0f, res - 1), fy = Mathf.Clamp(v * res - 0.5f, 0f, res - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = System.Math.Min(x0 + 1, res - 1), y1 = System.Math.Min(y0 + 1, res - 1);
        tx = fx - x0; ty = fy - y0;
        i00 = y0 * res + x0; i01 = y0 * res + x1; i10 = y1 * res + x0; i11 = y1 * res + x1;
    }
    static float RmPlane(byte[] d, int off, int i00, int i01, int i10, int i11, float tx, float ty)
    {
        float a = d[off + i00], b = d[off + i01], c = d[off + i10], e = d[off + i11];
        return ((a + (b - a) * tx) * (1 - ty) + (c + (e - c) * tx) * ty) / 255f;
    }
    // Ocean topology at (u, v) (row 0 = north). The sea used to be everything below 0 m, which filled dry canyons with
    // water; without a topology map the old rule stays.
    static bool RmOcean(RmSnap s, float u, float v) => s.Topo == null || s.TRes < 2 || (s.Topo[RmNear(s.TRes, Mathf.Clamp(u, 0f, 1f), Mathf.Clamp(v, 0f, 1f))] & OceanMask) != 0;

    static int RmNear(int res, float u, float v) => System.Math.Clamp((int)(v * res), 0, res - 1) * res + System.Math.Clamp((int)(u * res), 0, res - 1);

    // Mainland shore distance (m) in water, 0 on land — the game's distance field over "terrain under the water level"
    // (ocean 0 m or the water map), exact EDT + one blur pass. Res sg², normalised like the image (row 0 = north).
    static float[] RmShoreField(RmSnap s, int sg)
    {
        var land = new bool[sg * sg];
        bool any = false, anyWater = false;
        Parallel.For(0, sg, y =>
        {
            for (int x = 0; x < sg; x++)
            {
                float u = (x + 0.5f) / sg, v = (y + 0.5f) / sg;
                float h = RmH(s, u, v), wl = RmOcean(s, u, v) ? 0f : float.NegativeInfinity;   // the sea only where the topology says ocean
                if (s.Water != null)
                {
                    int wr = s.WRes, wx = System.Math.Clamp((int)(u * (wr - 1) + 0.5f), 0, wr - 1), wy = System.Math.Clamp((int)((1f - v) * (wr - 1) + 0.5f), 0, wr - 1);
                    int wi = (wy * wr + wx) * 2;
                    float wh = -500f + (short)(s.Water[wi] | (s.Water[wi + 1] << 8)) / 32766f * 1000f;
                    if (wh > h + 0.05f) wl = System.Math.Max(wl, wh);   // lakes / rivers
                }
                land[y * sg + x] = !(wl - h > 0f);
            }
        });
        foreach (var b in land) { if (b) any = true; else anyWater = true; if (any && anyWater) break; }
        var dist = new float[sg * sg];
        if (!any) { System.Array.Fill(dist, 10000f); return dist; }
        if (!anyWater) return dist;
        const float INF = 1e20f;
        var g = new float[sg * sg];
        for (int i = 0; i < g.Length; i++) g[i] = land[i] ? 0f : INF;
        void Edt1(float[] f, int n, float[] d, int[] vv, float[] z)
        {
            int k = 0; vv[0] = 0; z[0] = -INF; z[1] = INF;
            for (int q = 1; q < n; q++)
            {
                float sx;
                while (true)
                {
                    int p = vv[k];
                    sx = ((f[q] + q * q) - (f[p] + p * p)) / (2f * q - 2f * p);
                    if (sx <= z[k] && k > 0) { k--; continue; }
                    break;
                }
                if (sx <= z[k]) { vv[0] = q; z[0] = -INF; z[1] = INF; k = 0; continue; }
                k++; vv[k] = q; z[k] = sx; z[k + 1] = INF;
            }
            k = 0;
            for (int q = 0; q < n; q++) { while (z[k + 1] < q) k++; int p = vv[k]; d[q] = (q - p) * (q - p) + f[p]; }
        }
        Parallel.For(0, sg, x =>
        {
            var f = new float[sg]; var d = new float[sg]; var vv = new int[sg]; var z = new float[sg + 1];
            for (int y = 0; y < sg; y++) f[y] = g[y * sg + x];
            Edt1(f, sg, d, vv, z);
            for (int y = 0; y < sg; y++) g[y * sg + x] = d[y];
        });
        float cell = s.Size / sg;
        Parallel.For(0, sg, y =>
        {
            var f = new float[sg]; var d = new float[sg]; var vv = new int[sg]; var z = new float[sg + 1];
            for (int x = 0; x < sg; x++) f[x] = g[y * sg + x];
            Edt1(f, sg, d, vv, z);
            for (int x = 0; x < sg; x++) dist[y * sg + x] = Mathf.Sqrt(System.Math.Min(d[x], 1e12f)) * cell;
        });
        var bl = new float[sg * sg];
        Parallel.For(0, sg, y =>
        {
            for (int x = 0; x < sg; x++)
            {
                float acc = 0f; int n = 0;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if (xx < 0 || yy < 0 || xx >= sg || yy >= sg) continue;
                    acc += dist[yy * sg + xx]; n++;
                }
                bl[y * sg + x] = acc / n;
            }
        });
        return bl;
    }

    // Ocean|Oceanside (0x180) anywhere within 16 m — TerrainTopologyMap.GetTopology(x, y, 16f)
    static bool[] RmOceanNear(RmSnap s)
    {
        if (s.Topo == null || s.TRes < 2) return null;
        int r = s.TRes, rad = System.Math.Max(1, (int)System.Math.Ceiling(16f / (s.Size / r)));
        var a = new bool[r * r]; var b = new bool[r * r];
        Parallel.For(0, r, y => { for (int x = 0; x < r; x++) a[y * r + x] = (s.Topo[y * r + x] & 0x180) != 0; });
        Parallel.For(0, r, y =>
        {
            int run = -1 << 30;
            for (int x = -rad; x < r + rad; x++)
            {
                int xs = x + rad; if (xs < r && a[y * r + xs]) run = xs;
                if (x >= 0 && x < r) b[y * r + x] = xs - run <= 2 * rad && run >= 0;
            }
        });
        Parallel.For(0, r, x =>
        {
            int run = -1 << 30;
            for (int y = -rad; y < r + rad; y++)
            {
                int ys = y + rad; if (ys < r && b[ys * r + x]) run = ys;
                if (y >= 0 && y < r) a[y * r + x] = ys - run <= 2 * rad && run >= 0;
            }
        });
        return a;
    }

    static Image RmRender(RmSnap s, RmOpts o)
    {
        int px = o.Res;
        float size = s.Size;
        int margin = o.Margin ? (int)System.Math.Round(px * 1000f / size) : 0;
        int W = px + margin * 2;
        var buf = new byte[W * W * 4];
        int hr = s.HRes; float texel = size / (hr - 1);
        float[] shore = null; int sg = 0;
        bool[] oceanNear = null;
        if (o.Base == 0 && o.Water)
        {
            sg = System.Math.Clamp(hr / 2, 64, 1024);
            shore = RmShoreField(s, sg);
            oceanNear = RmOceanNear(s);
        }
        int sr = s.SRes, splane = sr * sr;
        var splatCol = new Vector3[8];
        for (int L = 0; L < 8; L++) splatCol[L] = o.V(L);
        var biomeCol = new Vector3[8, 5];
        for (int L = 0; L < 8; L++) for (int b = 0; b < 5; b++) biomeCol[L, b] = o.V(L, b + 1);
        bool useBiome = o.BiomeColors && s.Biome != null && s.BCh >= 1;
        Vector3 waterCol = o.V(8), offCol = o.V(9);
        Parallel.For(0, W, y =>
        {
            if (o.Ct.IsCancellationRequested) return;
            for (int x = 0; x < W; x++)
            {
                float u = (x - margin + 0.5f) / px, v = (y - margin + 0.5f) / px;
                float uc = Mathf.Clamp(u, 0f, 1f), vc = Mathf.Clamp(v, 0f, 1f);
                float h = RmH(s, uc, vc);
                float du = 1f / (hr - 1);
                float hL = RmH(s, uc - du, vc), hR = RmH(s, uc + du, vc), hN = RmH(s, uc, vc - du), hS = RmH(s, uc, vc + du);
                var nrm = new Vector3(-(hR - hL) / (2f * texel) * o.Relief, 1f, -(hN - hS) / (2f * texel) * o.Relief).Normalized();
                float sun = System.Math.Max(nrm.Dot(RmSunDir), 0f);
                Vector3 c;
                bool waterPx = false;
                if (o.Base == 0)
                {
                    c = RmStart;
                    if (s.Splat != null && sr > 1)
                    {
                        RmBil(sr, uc, vc, out int i00, out int i01, out int i10, out int i11, out float tx, out float ty);
                        float bw0 = 0, bw1 = 0, bw2 = 0, bw3 = 0, bw4 = 0, bsum = 0f;
                        if (useBiome)
                        {
                            int br = s.BRes, bp = br * br;
                            RmBil(br, uc, vc, out int b00, out int b01, out int b10, out int b11, out float btx, out float bty);
                            float BW(int b) => b < s.BCh ? RmPlane(s.Biome, b * bp, b00, b01, b10, b11, btx, bty) : 0f;
                            bw0 = BW(0); bw1 = BW(1); bw2 = BW(2); bw3 = BW(3); bw4 = BW(4);
                            bsum = bw0 + bw1 + bw2 + bw3 + bw4;
                        }
                        foreach (int L in RmSplatOrder)
                        {
                            var sc = splatCol[L];
                            if (bsum > 0.001f)
                            {
                                // "Use Biome Colors": biome-weighted variant, contrast about mid grey, blended with the plain colour
                                var bc = (biomeCol[L, 0] * bw0 + biomeCol[L, 1] * bw1 + biomeCol[L, 2] * bw2 + biomeCol[L, 3] * bw3 + biomeCol[L, 4] * bw4) / bsum;
                                bc = (bc - new Vector3(0.5f, 0.5f, 0.5f)) * o.BiomeContrast + new Vector3(0.5f, 0.5f, 0.5f);
                                sc = sc.Lerp(bc, o.BiomeBlend);
                            }
                            c = c.Lerp(sc, RmPlane(s.Splat, L * splane, i00, i01, i10, i11, tx, ty));
                        }
                    }
                    float depth = 0f;
                    if (shore != null)
                    {
                        RmBil(sg, uc, vc, out int a0, out int a1, out int a2, out int a3, out float tx, out float ty);
                        float sd = (shore[a0] + (shore[a1] - shore[a0]) * tx) * (1 - ty) + (shore[a2] + (shore[a3] - shore[a2]) * tx) * ty;
                        if (u < 0f || u > 1f || v < 0f || v > 1f) sd = System.Math.Max(sd, 1f);
                        bool flag = oceanNear != null && oceanNear[RmNear(s.TRes, uc, vc)];
                        if (sd > 0f) { depth = -h; if (depth <= 0f || !flag) depth = System.Math.Max(depth, 0.1f * sd); }
                    }
                    if (depth > 0f)
                    {
                        c = c.Lerp(waterCol, Mathf.Clamp(0.5f + depth / 5f, 0f, 1f));
                        c = c.Lerp(offCol, Mathf.Clamp(depth / 50f, 0f, 1f));
                        waterPx = true;
                    }
                    else
                    {
                        if (o.Shade) c += (sun - 0.5f) * o.SunPower * c;
                        c = (c - new Vector3(0.5f, 0.5f, 0.5f)) * o.Contrast + new Vector3(0.5f, 0.5f, 0.5f);
                    }
                    c *= o.Brightness;
                }
                else
                {
                    if (o.Base == 1)
                    {
                        if (h < 0f && RmOcean(s, uc, vc)) c = new Vector3(0.30f, 0.55f, 0.72f).Lerp(new Vector3(0.04f, 0.14f, 0.32f), Mathf.Clamp(-h / 80f, 0f, 1f));
                        else
                        {
                            float t = System.Math.Max(h, 0f);   // a dry canyon below 0 m: the lowest land colour
                            c = t < 40f ? new Vector3(0.34f, 0.52f, 0.30f).Lerp(new Vector3(0.56f, 0.64f, 0.36f), t / 40f)
                              : t < 140f ? new Vector3(0.56f, 0.64f, 0.36f).Lerp(new Vector3(0.76f, 0.66f, 0.44f), (t - 40f) / 100f)
                              : t < 300f ? new Vector3(0.76f, 0.66f, 0.44f).Lerp(new Vector3(0.58f, 0.48f, 0.40f), (t - 140f) / 160f)
                              : new Vector3(0.58f, 0.48f, 0.40f).Lerp(new Vector3(0.97f, 0.97f, 0.97f), Mathf.Clamp((t - 300f) / 200f, 0f, 1f));
                        }
                    }
                    else if (o.Base == 2 && s.Splat != null && sr > 1)
                    {
                        RmBil(sr, uc, vc, out int i00, out int i01, out int i10, out int i11, out float tx, out float ty);
                        c = Vector3.Zero; float wsum = 0f;
                        for (int L = 0; L < 8; L++) { float w = RmPlane(s.Splat, L * splane, i00, i01, i10, i11, tx, ty); var p = LayerPalette[L]; c += new Vector3(p[0], p[1], p[2]) * w; wsum += w; }
                        c = wsum > 0.001f ? c / wsum : RmStart;
                    }
                    else if (o.Base == 3 && s.Biome != null)
                    {
                        int br = s.BRes, bp = br * br;
                        RmBil(br, uc, vc, out int i00, out int i01, out int i10, out int i11, out float tx, out float ty);
                        c = Vector3.Zero; float wsum = 0f;
                        for (int L = 0; L < s.BCh && L < 5; L++) { float w = RmPlane(s.Biome, L * bp, i00, i01, i10, i11, tx, ty); c += RmBiomeCol[L] * w; wsum += w; }
                        c = wsum > 0.001f ? c / wsum : RmBiomeCol[1];
                    }
                    else if (o.Base == 4 && s.Topo != null && s.TRes > 1)
                    {
                        var tc = TopoColor(s.Topo[RmNear(s.TRes, uc, vc)]);
                        c = new Vector3(tc.R, tc.G, tc.B);
                    }
                    else if (o.Base == 5 && s.Alpha != null)
                    {
                        float a = s.Alpha[RmNear(s.ARes, uc, vc)] / 255f; c = new Vector3(a, a, a);
                    }
                    else c = RmStart;
                    if (o.Water && o.Base != 1 && h < 0f && RmOcean(s, uc, vc)) { c = c.Lerp(waterCol, 0.55f); waterPx = true; }
                    if (o.Shade && !waterPx) c += (sun - 0.5f) * o.SunPower * c;
                }
                if (o.TopoLayer >= 0 && s.Topo != null && s.TRes > 1 && (s.Topo[RmNear(s.TRes, uc, vc)] & (1 << o.TopoLayer)) != 0)
                    c = c.Lerp(new Vector3(1f, 0.15f, 0.55f), 0.6f);
                int oi = (y * W + x) * 4;
                buf[oi] = (byte)Mathf.Clamp(c.X * 255f, 0f, 255f); buf[oi + 1] = (byte)Mathf.Clamp(c.Y * 255f, 0f, 255f); buf[oi + 2] = (byte)Mathf.Clamp(c.Z * 255f, 0f, 255f); buf[oi + 3] = 255;
            }
        });
        var cv = new RmCanvas(buf, W);
        float mpp = px / size;   // pixels per metre
        float half = size * 0.5f;
        float IX(float ux) => margin + (ux + half) * mpp;
        float IY(float uz) => margin + (half - uz) * mpp;
        // paths (draw order: rivers, powerlines, roads, rails)
        foreach (int kind in new[] { 2, 3, 0, 1 })
        {
            if ((kind == 0 && !o.Roads) || (kind == 1 && !o.Rails) || (kind == 2 && !o.Rivers) || (kind == 3 && !o.Power)) continue;
            foreach (var p in s.Paths)
            {
                if (p.Kind != kind) continue;
                var pts = new Vector2[p.XZ.Length / 2];
                for (int i = 0; i < pts.Length; i++) pts[i] = new Vector2(IX(p.XZ[i * 2]), IY(p.XZ[i * 2 + 1]));
                float wpx = kind switch { 0 => System.Math.Max(p.Width > 0 ? p.Width : 10f, 4f) * mpp, 1 => 4f * mpp, 2 => System.Math.Max(p.Width > 0 ? p.Width * 0.6f : 12f, 4f) * mpp, _ => 1f };
                wpx = System.Math.Max(wpx, kind == 3 ? 1f : 1.6f);
                if (kind == 0) { cv.Polyline(pts, wpx * 0.5f + System.Math.Max(1f, wpx * 0.15f)); cv.Flush(new Vector3(0.22f, 0.19f, 0.15f), 0.75f); cv.Polyline(pts, wpx * 0.5f); cv.Flush(new Vector3(0.80f, 0.71f, 0.54f), 1f); }
                else if (kind == 1) { cv.Polyline(pts, wpx * 0.5f + 1f); cv.Flush(new Vector3(0.85f, 0.82f, 0.75f), 0.6f); cv.Polyline(pts, wpx * 0.5f); cv.Flush(new Vector3(0.20f, 0.18f, 0.17f), 1f); }
                else if (kind == 2)
                {
                    // a river is not drawn where the ground is under sea level: its path runs on along the sea bed past the
                    // river mouth, and showed as a dark line out into the sea
                    bool any = false;
                    for (int i = 1; i < pts.Length; i++)
                    {
                        float ha = RmH(s, (p.XZ[i * 2 - 2] + half) / size, (half - p.XZ[i * 2 - 1]) / size), hb = RmH(s, (p.XZ[i * 2] + half) / size, (half - p.XZ[i * 2 + 1]) / size);
                        if (ha < 0f || hb < 0f) continue;
                        cv.Seg(pts[i - 1], pts[i], wpx * 0.5f); any = true;
                    }
                    if (any) cv.Flush(new Vector3(0.18f, 0.36f, 0.42f), 0.9f);
                }
                else { cv.Polyline(pts, wpx * 0.5f); cv.Flush(new Vector3(0.95f, 0.82f, 0.25f), 0.85f); }
            }
        }
        if (o.Tunnels && s.Tunnels.Count > 0)
        {
            foreach (var t in s.Tunnels)
                for (int i = 0; i + 5 < t.Length; i += 6)
                    cv.Tri(new Vector2(IX(t[i]), IY(t[i + 1])), new Vector2(IX(t[i + 2]), IY(t[i + 3])), new Vector2(IX(t[i + 4]), IY(t[i + 5])));
            cv.Flush(new Vector3(0.12f, 0.11f, 0.10f), 0.55f);
        }
        if (o.Prefabs)
        {
            float r = System.Math.Max(0.7f, px / 2048f);
            foreach (var p in s.Prefabs) cv.Disc(IX(p.X), IY(p.Y), r);
            cv.Flush(new Vector3(0.85f, 0.2f, 0.2f), 0.75f);
        }
        if (o.Grid)
        {
            int cells = System.Math.Max(1, (int)System.Math.Floor(size / RmGridCell + 0.001f));
            float cellM = (int)size / cells;   // MapHelper: World.Size / num2 is an integer division
            float lw = System.Math.Max(0.5f, px / 4096f);
            for (int k = 0; k <= cells; k++)
            {
                float xx = margin + k * cellM * mpp, yy = margin + k * cellM * mpp;
                if (k * cellM > size + 0.01f) break;
                cv.Seg(new Vector2(xx, margin), new Vector2(xx, margin + px), lw);
                cv.Seg(new Vector2(margin, yy), new Vector2(margin + px, yy), lw);
            }
            var gc = o.Col[10 * 6 + (o.LightOverlay ? 1 : 0)];
            var gcv = new Vector3(gc.R, gc.G, gc.B);
            var goutline = o.LightOverlay ? new Vector3(0.05f, 0.05f, 0.05f) : new Vector3(1f, 1f, 1f);
            cv.Flush(gcv, gc.A * 0.6f);
            if (o.GridLabels && s.GridFont != null)
            {
                float pad = System.Math.Max(2f, cellM * mpp * 0.04f);
                for (int gy = 0; gy < cells + 1 && gy * cellM < size; gy++)
                    for (int gx = 0; gx < cells + 1 && gx * cellM < size; gx++)
                    {
                        string lbl = RmGridName(gx, gy);
                        cv.Text(s.GridFont, lbl, margin + gx * cellM * mpp + pad, margin + gy * cellM * mpp + pad, false, gcv, System.Math.Min(1f, gc.A + 0.1f), goutline, 0.35f, 1);
                    }
            }
        }
        if (o.Monuments || o.Names)
        {
            float mr = System.Math.Clamp(px / 300f, 2.5f, 28f);
            var mDark = o.V(11, 0); var mLight = o.V(11, 1);
            var mText = o.LightOverlay ? mLight : mDark; var mOut = o.LightOverlay ? mDark : mLight;
            foreach (var (p, name) in s.Monuments)
            {
                float x = IX(p.X), y = IY(p.Y);
                if (o.Monuments)
                {
                    cv.Disc(x, y, mr + System.Math.Max(1f, mr * 0.3f)); cv.Flush(mText, 0.9f);
                    cv.Disc(x, y, mr); cv.Flush(mOut, 1f);
                }
                if (o.Names && s.NameFont != null)
                    cv.Text(s.NameFont, name.ToUpperInvariant(), x, y + (o.Monuments ? mr * 1.6f : 0f), true, mText, 1f, mOut, 0.85f, System.Math.Max(1, (int)(s.NameFont.Ascent / 9f)));
            }
        }
        RmMarkersDraw(s, o, cv, IX, IY);   // RichTextNames.cs
        if (o.Border)
        {
            float bw = System.Math.Max(1f, px / 1024f);
            var a = new Vector2(margin, margin); var b = new Vector2(margin + px, margin); var c2 = new Vector2(margin + px, margin + px); var d = new Vector2(margin, margin + px);
            cv.Polyline(new[] { a, b, c2, d, a }, bw); cv.Flush(new Vector3(0.06f, 0.06f, 0.06f), 0.9f);
        }
        return Image.CreateFromData(W, W, false, Image.Format.Rgba8, buf);
    }

    static string RmGridName(int gx, int gy)
    {
        int n = gx + 1; string t = "";
        while (n > 0) { n--; t = (char)('A' + n % 26) + t; n /= 26; }
        return t + gy.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // Coverage-mask canvas: shapes accumulate max coverage into a mask, Flush composites one colour over the touched box
    // (so overlapping segments of one polyline never double-blend).
    sealed class RmCanvas
    {
        readonly byte[] _buf, _cov; readonly int _w;
        int _x0, _y0, _x1, _y1;
        public RmCanvas(byte[] buf, int w) { _buf = buf; _w = w; _cov = new byte[w * w]; Reset(); }
        void Reset() { _x0 = _y0 = int.MaxValue; _x1 = _y1 = int.MinValue; }
        void Touch(int x0, int y0, int x1, int y1)
        {
            x0 = System.Math.Max(x0, 0); y0 = System.Math.Max(y0, 0); x1 = System.Math.Min(x1, _w - 1); y1 = System.Math.Min(y1, _w - 1);
            if (x0 > x1 || y0 > y1) return;
            _x0 = System.Math.Min(_x0, x0); _y0 = System.Math.Min(_y0, y0); _x1 = System.Math.Max(_x1, x1); _y1 = System.Math.Max(_y1, y1);
        }
        void Put(int x, int y, float a)
        {
            if (a <= 0f || x < 0 || y < 0 || x >= _w || y >= _w) return;
            byte v = (byte)System.Math.Min(255f, a * 255f + 0.5f);
            int i = y * _w + x; if (v > _cov[i]) _cov[i] = v;
        }
        public void Seg(Vector2 a, Vector2 b, float hw)
        {
            int x0 = System.Math.Max(0, (int)System.Math.Floor(System.Math.Min(a.X, b.X) - hw - 1)), x1 = System.Math.Min(_w - 1, (int)System.Math.Ceiling(System.Math.Max(a.X, b.X) + hw + 1));
            int y0 = System.Math.Max(0, (int)System.Math.Floor(System.Math.Min(a.Y, b.Y) - hw - 1)), y1 = System.Math.Min(_w - 1, (int)System.Math.Ceiling(System.Math.Max(a.Y, b.Y) + hw + 1));
            if (x0 > x1 || y0 > y1) return;
            Touch(x0, y0, x1, y1);
            var ab = b - a; float l2 = ab.LengthSquared();
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    float t = l2 > 1e-6f ? Mathf.Clamp((p - a).Dot(ab) / l2, 0f, 1f) : 0f;
                    float d = (p - (a + ab * t)).Length();
                    Put(x, y, Mathf.Clamp(hw + 0.5f - d, 0f, 1f));
                }
        }
        public void Polyline(Vector2[] pts, float hw) { for (int i = 1; i < pts.Length; i++) Seg(pts[i - 1], pts[i], hw); }
        public void Disc(float cx, float cy, float r) => Seg(new Vector2(cx, cy), new Vector2(cx, cy), r);
        // Solid triangle (pixel centres inside, no AA: tunnel meshes are dense enough).
        public void Tri(Vector2 a, Vector2 b, Vector2 c)
        {
            float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (System.Math.Abs(area) < 1e-6f) return;
            int x0 = System.Math.Max(0, (int)System.Math.Floor(System.Math.Min(a.X, System.Math.Min(b.X, c.X)))), x1 = System.Math.Min(_w - 1, (int)System.Math.Ceiling(System.Math.Max(a.X, System.Math.Max(b.X, c.X))));
            int y0 = System.Math.Max(0, (int)System.Math.Floor(System.Math.Min(a.Y, System.Math.Min(b.Y, c.Y)))), y1 = System.Math.Min(_w - 1, (int)System.Math.Ceiling(System.Math.Max(a.Y, System.Math.Max(b.Y, c.Y))));
            if (x0 > x1 || y0 > y1) return;
            Touch(x0, y0, x1, y1);
            float inv = 1f / area;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float w0 = ((b.X - px) * (c.Y - py) - (b.Y - py) * (c.X - px)) * inv;
                    float w1 = ((c.X - px) * (a.Y - py) - (c.Y - py) * (a.X - px)) * inv;
                    if (w0 < -1e-4f || w1 < -1e-4f || w0 + w1 > 1f + 1e-4f) continue;
                    _cov[y * _w + x] = 255;
                }
        }
        public void Flush(Vector3 col, float alpha)
        {
            if (_x0 > _x1) return;
            for (int y = _y0; y <= _y1; y++)
                for (int x = _x0; x <= _x1; x++)
                {
                    int i = y * _w + x; byte cv = _cov[i];
                    if (cv == 0) continue;
                    _cov[i] = 0;
                    float a = cv / 255f * alpha; int o = i * 4;
                    _buf[o] = (byte)(_buf[o] + (col.X * 255f - _buf[o]) * a);
                    _buf[o + 1] = (byte)(_buf[o + 1] + (col.Y * 255f - _buf[o + 1]) * a);
                    _buf[o + 2] = (byte)(_buf[o + 2] + (col.Z * 255f - _buf[o + 2]) * a);
                }
            Reset();
        }
        // Text at (x, top y) or centred on x; outline = coverage dilated by `ow` px in the outline colour.
        public void Text(RmFont f, string s, float x, float y, bool centre, Vector3 col, float alpha, Vector3 outline, float oAlpha, int ow)
        {
            float wsum = 0f;
            foreach (char ch in s) if (f.G.TryGetValue(ch, out var g)) wsum += g.Adv; else if (f.G.TryGetValue(' ', out var sp)) wsum += sp.Adv; else wsum += f.Ascent * 0.3f;
            float pen = centre ? x - wsum * 0.5f : x, baseY = y + f.Ascent;
            void Stamp(int dil)
            {
                float pn = pen;
                foreach (char ch in s)
                {
                    if (!f.G.TryGetValue(ch, out var g)) { pn += f.Ascent * 0.3f; continue; }
                    if (g.A != null)
                    {
                        int gx0 = (int)System.Math.Round(pn + g.OffX), gy0 = (int)System.Math.Round(baseY + g.OffY);
                        Touch(gx0 - dil, gy0 - dil, gx0 + g.W + dil, gy0 + g.H + dil);
                        for (int yy = 0; yy < g.H; yy++)
                            for (int xx = 0; xx < g.W; xx++)
                            {
                                float a = g.A[yy * g.W + xx] / 255f;
                                if (a <= 0f) continue;
                                if (dil == 0) Put(gx0 + xx, gy0 + yy, a);
                                else for (int dy = -dil; dy <= dil; dy++) for (int dx = -dil; dx <= dil; dx++) if (dx * dx + dy * dy <= dil * dil + 1) Put(gx0 + xx + dx, gy0 + yy + dy, a);
                            }
                    }
                    pn += g.Adv;
                }
            }
            if (ow > 0 && oAlpha > 0f) { Stamp(ow); Flush(outline, oAlpha); }
            Stamp(0); Flush(col, alpha);
        }
    }

    // ---------------------------------------------------------------- public entry points
    string RenderMapToPng(string outPath, RmOpts o)
    {
        if (_world == null || _heightRaw == null || _heightRes < 2) return "no map";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snap = RmSnapshot(o, o.Res);
        long tSnap = sw.ElapsedMilliseconds;
        var img = RmRender(snap, o);
        long tRender = sw.ElapsedMilliseconds - tSnap;
        var err = img.SavePng(outPath);
        return $"{(err == Error.Ok ? "ok" : "FAIL " + err)} {img.GetWidth()}x{img.GetHeight()} -> {outPath} (snapshot {tSnap} ms, render {tRender} ms, monuments={snap.Monuments.Count}, paths={snap.Paths.Count}, tunnelMeshes={snap.Tunnels.Count})";
    }



    // ---------------------------------------------------------------- dialog
    PanelContainer _rmPanel;
    TextureRect _rmPreview; Label _rmStatus;
    readonly RmOpts _rmOpts = new();
    Timer _rmTimer; bool _rmBusy, _rmAgain;
    FileDialog _rmDlg;
    const int RmPreviewRes = 1024;

    void ToggleRenderMapPanel()
    {
        if (_rmPanel == null) BuildRenderMapPanel();
        _rmPanel.Visible = !_rmPanel.Visible;
        if (_rmPanel.Visible) { _rmPanel.MoveToFront(); RmQueue(); }
    }

    void BuildRenderMapPanel()
    {
        _rmPanel = new PanelContainer { Name = "RenderMapPanel", Position = new Vector2(300, 60) };
        var root = new HBoxContainer(); root.AddThemeConstantOverride("separation", 10);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(250, 600), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var left = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(left); root.AddChild(scroll);
        var o = _rmOpts;
        HBoxContainer Row(string label, Control c) { var h = new HBoxContainer(); h.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(90, 0) }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; h.AddChild(c); left.AddChild(h); return h; }
        var res = new OptionButton();
        foreach (int r in new[] { 1024, 2048, 3072, 4096, 6144, 8192 }) res.AddItem($"{r} px", r);
        res.Selected = 1;
        res.ItemSelected += ix => { o.Res = res.GetItemId((int)ix); RmQueue(); };
        Row("Resolution", res);
        var bas = new OptionButton();
        for (int i = 0; i < RmBaseNames.Length; i++) bas.AddItem(RmBaseNames[i], i);
        bas.ItemSelected += ix => { o.Base = (int)ix; RmQueue(); };
        Row("View", bas);
        var topo = new OptionButton();
        topo.AddItem("(none)", 0);
        for (int i = 0; i < TopologyLayerNames.Length; i++) topo.AddItem(TopologyLayerNames[i], i + 1);
        topo.ItemSelected += ix => { o.TopoLayer = (int)ix - 1; RmQueue(); };
        Row("Topology", topo).TooltipText = "Highlight one topology layer over the view";
        void Check(string t, bool v, System.Action<bool> set, string tip = null)
        {
            var cb = new CheckBox { Text = t, ButtonPressed = v, FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "" };
            cb.Toggled += on => { set(on); RmQueue(); };
            left.AddChild(cb);
        }
        left.AddChild(new HSeparator());
        Check("Water", o.Water, v => o.Water = v, "Ocean / lakes coloured by shore distance and depth like the game");
        Check("Hill shading", o.Shade, v => o.Shade = v);
        Check("Roads", o.Roads, v => o.Roads = v);
        Check("Rails", o.Rails, v => o.Rails = v);
        Check("Rivers", o.Rivers, v => o.Rivers = v);
        Check("Powerlines", o.Power, v => o.Power = v);
        Check("Prefabs (dots)", o.Prefabs, v => o.Prefabs = v);
        Check("Monument markers", o.Monuments, v => o.Monuments = v);
        Check("Monument names", o.Names, v => o.Names = v);
        Check("Grid", o.Grid, v => o.Grid = v, "Rust map grid: 146.3 m cells, A0 at the top-left");
        Check("Grid labels", o.GridLabels, v => o.GridLabels = v);
        Check("Map border", o.Border, v => o.Border = v);
        Check("Train tunnels", o.Tunnels, v => o.Tunnels = v, "Footprint of the underground train tunnel cells (tunnel overlay)");
        Check("Ocean margin (server)", o.Margin, v => o.Margin = v, "Pad with 1000 m of ocean on every side like the server's map.png");
        Check("Light grid / names", o.LightOverlay, v => o.LightOverlay = v, "Light grid lines and monument names instead of dark ones");
        Check("Use biome colours", o.BiomeColors, v => o.BiomeColors = v, "Tint each splat colour by its per-biome variant");
        left.AddChild(new HSeparator());
        void Slider(string t, double min, double max, double step, float v, System.Action<float> set)
        {
            var sb = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = v, CustomMinimumSize = new Vector2(90, 0) };
            sb.ValueChanged += x => { set((float)x); RmQueue(); };
            Row(t, sb);
        }
        Slider("Sun power", 0, 2, 0.05, o.SunPower, v => o.SunPower = v);
        Slider("Brightness", 0.5, 2, 0.01, o.Brightness, v => o.Brightness = v);
        Slider("Contrast", 0.5, 1.5, 0.01, o.Contrast, v => o.Contrast = v);
        Slider("Normal strength", 0, 4, 0.1, o.Relief, v => o.Relief = v);
        Slider("Biome blend", 0, 1, 0.05, o.BiomeBlend, v => o.BiomeBlend = v);
        Slider("Biome contrast", 0, 2, 0.05, o.BiomeContrast, v => o.BiomeContrast = v);
        left.AddChild(new HSeparator());
        // colour table (splat colour panel): one row per type, plain colour + biome variants
        var colBtn = new Button { Text = "Colours ▸", ToggleMode = true, FocusMode = Control.FocusModeEnum.None };
        var colBox = new VBoxContainer { Visible = false };
        colBtn.Toggled += on => { colBox.Visible = on; colBtn.Text = on ? "Colours ▾" : "Colours ▸"; };
        left.AddChild(colBtn); left.AddChild(colBox);
        var cg = new GridContainer { Columns = 7 };
        cg.AddThemeConstantOverride("h_separation", 2); cg.AddThemeConstantOverride("v_separation", 2);
        cg.AddChild(new Label());
        foreach (var vn in RmColorVariants) cg.AddChild(new Label { Text = vn.Substring(0, 3), HorizontalAlignment = HorizontalAlignment.Center, TooltipText = vn });
        var pickers = new List<(ColorPickerButton b, int idx)>();
        for (int ty = 0; ty < RmColorTypes.Length; ty++)
        {
            cg.AddChild(new Label { Text = RmColorTypes[ty] });
            int nv = ty < 8 ? 6 : ty < 10 ? 1 : 2;
            for (int v = 0; v < 6; v++)
            {
                if (v >= nv) { cg.AddChild(new Control()); continue; }
                int idx = ty * 6 + v;
                var pb = new ColorPickerButton { Color = o.Col[idx], CustomMinimumSize = new Vector2(24, 18), EditAlpha = ty == 10, FocusMode = Control.FocusModeEnum.None,
                    TooltipText = ty >= 10 ? $"{RmColorTypes[ty]} ({(v == 0 ? "dark" : "light")})" : $"{RmColorTypes[ty]} · {RmColorVariants[v]}" };
                pb.ColorChanged += c => { o.Col[idx] = c; RmQueue(); };
                cg.AddChild(pb); pickers.Add((pb, idx));
            }
        }
        colBox.AddChild(cg);
        var reset = new Button { Text = "Reset colours (game defaults)", FocusMode = Control.FocusModeEnum.None };
        reset.Pressed += () => { o.Col = (Color[])RmDefaultColors.Clone(); foreach (var (b, i) in pickers) b.Color = o.Col[i]; RmQueue(); };
        colBox.AddChild(reset);
        left.AddChild(new HSeparator());
        var exp = new Button { Text = "Export PNG…" };
        exp.Pressed += RmExportDialog;
        left.AddChild(exp);
        _rmStatus = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(230, 0) };
        left.AddChild(_rmStatus);
        _rmPreview = new TextureRect { CustomMinimumSize = new Vector2(620, 620), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, TextureFilter = CanvasItem.TextureFilterEnum.Linear };
        root.AddChild(_rmPreview);
        _rmPanel.AddChild(root);
        _rmTimer = new Timer { OneShot = true, WaitTime = 0.3 };
        _rmTimer.Timeout += RmRunPreview;
        AddChild(_rmTimer);
        MakeFloating(_rmPanel, "Render Map", 900, 0);
        _rmPanel.Visible = false;
    }

    void RmQueue() { if (_rmTimer != null && _rmPanel != null && _rmPanel.Visible) _rmTimer.Start(); }

    async void RmRunPreview()
    {
        if (_world == null || _heightRaw == null) { _rmStatus.Text = "no map loaded"; return; }
        if (_rmBusy) { _rmAgain = true; return; }
        _rmBusy = true;
        var o = _rmOpts.Clone();
        int full = o.Res;
        o.Res = System.Math.Min(RmPreviewRes, full);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _rmStatus.Text = "rendering preview…";
        var snap = RmSnapshot(o, o.Res);
        Image img = null;
        try { img = await Task.Run(() => RmRender(snap, o)); } catch (System.Exception e) { _rmStatus.Text = "render failed: " + e.Message; }
        _rmBusy = false;
        if (img != null)
        {
            _rmPreview.Texture = ImageTexture.CreateFromImage(img);
            int W = full + (o.Margin ? 2 * (int)System.Math.Round(full * 1000f / _heightSize) : 0);
            _rmStatus.Text = $"preview {img.GetWidth()}² in {sw.ElapsedMilliseconds} ms · export {W}×{W} · {snap.Monuments.Count} monuments, {snap.Paths.Count} paths";
        }
        if (_rmAgain) { _rmAgain = false; RmRunPreview(); }
    }

    void RmExportDialog()
    {
        if (_rmDlg == null)
        {
            _rmDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export map render (PNG)", OkButtonText = "Export", Filters = new[] { "*.png ; PNG image" } };
            _rmDlg.FileSelected += f => RmExportUi(f.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) ? f : f + ".png");   // CancelButtons.cs: progress window with Cancel
            AddChild(_rmDlg);
        }
        _rmDlg.CurrentFile = (string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile)) + "_render.png";
        _rmDlg.PopupCenteredRatio(0.7f);
    }
}
