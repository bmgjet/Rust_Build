using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- Custom topology layers: load / paint / create / delete / save ----
    void LoadCustomTopology(WorldData w)
    {
        _customTopo.Clear(); _activeCustomTopo = -1; _customTopoDirty = false; _customTopoTouched = null;
        var lookupBlob = w.maps.Find(mm => mm.name == RustBuild.MapIO.CustomTopologyIO.LookupName);
        var lookups = lookupBlob?.data != null ? RustBuild.MapIO.CustomTopologyIO.DeserializeLookup(lookupBlob.data) : null;
        foreach (var m in w.maps)
        {
            if (m?.data == null || !m.name.StartsWith(RustBuild.MapIO.CustomTopologyIO.DataPrefix)) continue;
            string nm = m.name.Substring(RustBuild.MapIO.CustomTopologyIO.DataPrefix.Length);
            if (m.data.Length % 4 != 0) continue;
            int gr = (int)System.Math.Round(System.Math.Sqrt(m.data.Length / 4.0));
            if (gr * gr * 4 != m.data.Length || gr < 2) continue;
            int[] g = new int[gr * gr];
            System.Buffer.BlockCopy(m.data, 0, g, 0, g.Length * 4);
            ReverseRowsInPlace(g, gr, 1);   // Unity orientation → runtime (matches _topo)
            string[] layerNames = null;
            if (lookups != null) foreach (var l in lookups) if (string.Equals(l.name, nm, System.StringComparison.OrdinalIgnoreCase)) { layerNames = l.layers; break; }
            _customTopo.Add(new CustomTopoLayer { name = nm, layers = layerNames ?? DefaultTopoLayerNames(), grid = g, res = gr });
        }
        if (_customTopo.Count > 0) _activeCustomTopo = 0;
        if (_customTopo.Count > 0) GD.Print($"[custop] loaded {_customTopo.Count} custom topology layer(s): {string.Join(", ", _customTopo.Select(c => c.name))}");
    }

    readonly StrokeSnap<int> _stkCustom = new();
    void PaintCustomTopoAt(float wx, float wz)
    {
        if (_activeCustomTopo < 0 || _activeCustomTopo >= _customTopo.Count) return;
        var L = _customTopo[_activeCustomTopo];
        if (L.grid == null || L.res < 2) return;
        int tr = L.res;
        float mps = _heightSize / (float)tr;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        bool erase = _paintTool == 1 || StrokeInvert;   // Erase tool or Alt
        bool clearOthers = _clearOtherTopo && !erase;
        int bit = 1 << System.Math.Min(_paintLayer, 30);   // _paintLayer = the bit index (paint panel layer dropdown)
        if (_customTopoTouched != null) _stkCustom.Capture(L.grid, tr, 1, _customTopoTouched, cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(tr - 1, cr + r) + 1, row =>
        {
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= tr) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * CondMask(4, col, row, tr);
                if (fall < 0.5f) continue;   // bitmask: hard coverage threshold
                int idx = row * tr + col;
                int cur = L.grid[idx];
                int nv = erase ? cur & ~bit : clearOthers ? bit : cur | bit;
                if (nv == cur) continue;
                L.grid[idx] = nv;
            }
        });
        _customTopoDirty = true;
        OverlayTouched(cr - r, cr + r, cc - r, cc + r);   // LayerOverlay.cs
    }

    void CommitCustomTopo()
    {
        if (_customTopoTouched == null) return;
        int li = _activeCustomTopo;
        var st = _stkCustom; bool snap = st.On && ReferenceEquals(st.Owner, _customTopoTouched) && li >= 0 && li < _customTopo.Count && st.Length == _customTopo[li].grid?.Length;
        if (snap && _customTopoTouched.Count == 0)
        {
            var G = _customTopo[li]; int m = StkDiff(st, G.grid, out var ix, out var ol, out var nw, out _, out _, out _, out _);
            st.Reset(); _customTopoTouched = null;
            if (m > 0) Push(new CustomTopoOp($"paint custom topo '{G.name}'", this, _customTopo, li, ix, ol, nw));
            return;
        }
        st.Reset();
        if (_customTopoTouched.Count == 0 || li < 0 || li >= _customTopo.Count) { _customTopoTouched = null; return; }
        var L = _customTopo[li];
        var idxs = new int[_customTopoTouched.Count]; var olds = new int[idxs.Length]; var news = new int[idxs.Length];
        int n = 0; foreach (var kv in _customTopoTouched) { idxs[n] = kv.Key; olds[n] = kv.Value; news[n] = L.grid[kv.Key]; n++; }
        _customTopoTouched = null;
        Push(new CustomTopoOp($"paint custom topo '{L.name}'", this, _customTopo, li, idxs, olds, news));
    }

    // Undoable bitmask edit on one custom topology layer's grid (mirrors the topo PaintOp shape).
    sealed class CustomTopoOp : IUndoable
    {
        readonly Main m; readonly List<CustomTopoLayer> _list; readonly int _li; readonly int[] _idx, _old, _new;
        public string Label { get; }
        public CustomTopoOp(string label, Main m, List<CustomTopoLayer> list, int li, int[] idx, int[] oldV, int[] newV)
        { Label = label; this.m = m; _list = list; _li = li; _idx = idx; _old = oldV; _new = newV; }
        void Apply(int[] vals) { if (_li < 0 || _li >= _list.Count) return; var g = _list[_li].grid; for (int i = 0; i < _idx.Length; i++) g[_idx[i]] = vals[i]; m._customTopoDirty = true; }
        public void DoUndo() => Apply(_old);
        public void DoRedo() => Apply(_new);
    }

    // Create a new empty custom topology layer at the built-in topology resolution.
    public bool CreateCustomTopo(string name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) { Notify("Type a name for the new custom topology layer.", LogNotice); return false; }
        if (_customTopo.Any(c => string.Equals(c.name, name, System.StringComparison.OrdinalIgnoreCase))) { Notify($"There is already a custom topology layer '{name}'.", LogNotice); return false; }
        int res = _topoRes >= 2 ? _topoRes : 2048;
        _customTopo.Add(new CustomTopoLayer { name = name, layers = DefaultTopoLayerNames(), grid = new int[res * res], res = res });
        CustopApplyPrefNames(_customTopo[^1]);   // CustomTopoNames.cs: remembered bit names
        var L = _customTopo[^1]; int at = _customTopo.Count - 1;
        Push(new DelegateOp($"add custom topology '{name}'", () => CustopPut(L, at, false), () => CustopPut(L, at, true)));
        _activeCustomTopo = _customTopo.Count - 1; _customTopoDirty = true;
        GD.Print($"[custop] created '{name}' res={res}");
        RefreshCustomTopoPanel();
        return true;
    }

    // undo / redo of adding and deleting a layer
    void CustopPut(CustomTopoLayer L, int at, bool there)
    {
        _customTopo.RemoveAll(c => string.Equals(c.name, L.name, System.StringComparison.OrdinalIgnoreCase));
        if (there) { at = System.Math.Min(at, _customTopo.Count); _customTopo.Insert(at, L); _activeCustomTopo = at; }
        else _activeCustomTopo = System.Math.Min(_activeCustomTopo, _customTopo.Count - 1);
        CustopChanged();
    }
    void CustopChanged()
    {
        _customTopoDirty = true; SyncTerrainPanels(); RefreshCustomTopoPanel(); MarkLayerOverlayDirty(); _ovCtSig = null;
    }

    // Undo step of naming a bit; typing on in the same name stays one step.
    sealed class CustopNameOp : IUndoable
    {
        public Main M; public string Layer, Old, New; public int Bit;
        public string Label => $"name custom topology bit {Bit}";
        void Set(string n)
        {
            var l = M._customTopo.Find(c => c.name == Layer)?.layers;
            if (l != null && Bit < l.Length) { l[Bit] = n; M.CustopChanged(); }
        }
        public void DoUndo() => Set(Old);
        public void DoRedo() => Set(New);
    }
    void CustopRename(CustomTopoLayer L, int bit, string name)
    {
        string old = L.layers[bit];
        if (old == name) return;
        L.layers[bit] = name; _customTopoDirty = true;
        if (_undoTop > 0 && _undoTop == _undoStack.Count && _undoStack[_undoTop - 1] is CustopNameOp op && op.Layer == L.name && op.Bit == bit && op != _unsavedMark) op.New = name;
        else Push(new CustopNameOp { M = this, Layer = L.name, Bit = bit, Old = old, New = name });
    }

    public bool DeleteCustomTopo(string name)
    {
        int ix = _customTopo.FindIndex(c => string.Equals(c.name, name, System.StringComparison.OrdinalIgnoreCase));
        if (ix < 0) return false;
        var L = _customTopo[ix];
        _customTopo.RemoveAt(ix);
        Push(new DelegateOp($"delete custom topology '{L.name}'", () => CustopPut(L, ix, true), () => CustopPut(L, ix, false)));
        if (_activeCustomTopo >= _customTopo.Count) _activeCustomTopo = _customTopo.Count - 1;
        _customTopoDirty = true;
        GD.Print($"[custop] deleted '{name}'");
        RefreshCustomTopoPanel();
        return true;
    }

    // Re-emit custom_topology_* + topology_layer_lookup from the model (Unity orientation). Returns the
    // new maps list with any stale custom blobs stripped. Called from SaveTo only when _customTopoDirty.
    List<MapData> RebuildCustomTopoBlobs(List<MapData> maps)
    {
        var outMaps = maps.Where(m => m.name != RustBuild.MapIO.CustomTopologyIO.LookupName && !m.name.StartsWith(RustBuild.MapIO.CustomTopologyIO.DataPrefix)).ToList();
        if (_customTopo.Count == 0) return outMaps;   // nothing to write when empty
        var lookups = new List<RustBuild.MapIO.LayerLookup>();
        foreach (var c in _customTopo)
        {
            if (PdTopoInBlock(c)) continue;   // ProtectedData.cs: stored in the protected map data instead
            byte[] gb = new byte[c.grid.Length * 4];
            System.Buffer.BlockCopy(c.grid, 0, gb, 0, gb.Length);
            ReverseRowsInPlace4(gb, c.res);   // runtime → Unity orientation
            outMaps.Add(new MapData { name = RustBuild.MapIO.CustomTopologyIO.DataPrefix + c.name, data = gb });
            lookups.Add(new RustBuild.MapIO.LayerLookup { name = c.name, layers = c.layers });
        }
        outMaps.Add(new MapData { name = RustBuild.MapIO.CustomTopologyIO.LookupName, data = RustBuild.MapIO.CustomTopologyIO.SerializeLookup(lookups) });
        return outMaps;
    }


    string BiomeDbg(float wx, float wz)
    {
        if (_biomeMap == null || _biomeRes < 2) return "biome: none";
        int br = _biomeRes; float mps = _heightSize / (float)br;
        int col = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps), row = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        if (col < 0 || col >= br || row < 0 || row >= br) return "biome: offmap";
        var sb = new System.Text.StringBuilder($"biome({wx:F0},{wz:F0})");
        int plane = br * br; int baseIdx = row * br + col;
        for (int j = 0; j < _biomeChannels; j++) sb.Append($" {BiomeLayerNames[j]}={_biomeMap.data[j * plane + baseIdx] / 255f:F2}");
        return sb.ToString();
    }

    string TopoDbg(float wx, float wz)
    {
        if (_topo == null || _topoRes < 2) return "topo: none";
        int tr = _topoRes; float mps = _heightSize / (float)tr;
        int col = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps), row = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        if (col < 0 || col >= tr || row < 0 || row >= tr) return "topo: offmap";
        int v = _topo[row * tr + col];
        var sb = new System.Text.StringBuilder($"topo({wx:F0},{wz:F0})={v}[");
        for (int b = 0; b < 31; b++) if ((v & (1 << b)) != 0) sb.Append(TopologyLayerNames[b]).Append(',');
        return sb.Append(']').ToString();
    }

    string AlphaDbg(float wx, float wz)
    {
        if (_alphaMap == null || _alphaRes < 2) return "alpha: none";
        int ar = _alphaRes; float mps = _heightSize / (float)ar;
        int col = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps), row = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        if (col < 0 || col >= ar || row < 0 || row >= ar) return "alpha: offmap";
        return $"alpha({wx:F0},{wz:F0})={_alphaMap.data[row * ar + col]}";
    }

    // debug: paint Biome layer Jungle(4) at a known spot — proves PaintBiomeAt + PlanePaintOp undo
    void DebugPaintBiome()
    {
        if (_biomeMap == null) { GD.Print("[biome] no biome blob"); return; }
        float tx = -1000f, tz = -1000f;
        GD.Print($"[biome] before {BiomeDbg(tx, tz)}");
        _paintLayerType = 1; _paintLayer = 4; _paintRadius = 80f; _paintOpacity = 1f;
        _paintTouchedType = 1; _paintTouched = new();
        PaintAt(tx, tz);
        CommitPaint();
        GD.Print($"[biome] after(Jungle) {BiomeDbg(tx, tz)}");
    }

    // debug: paint Topology bit Road(11) then Alpha at a known spot — proves PaintTopoAt/TopoPaintOp + PaintAlphaAt/PlanePaintOp
    void DebugPaintTopoAlpha()
    {
        float tx = 0f, tz = -500f;
        if (_topo != null)
        {
            GD.Print($"[topo] before {TopoDbg(tx, tz)}");
            _paintLayerType = 3; _paintLayer = 11; _paintRadius = 60f; _paintOpacity = 1f;
            _paintTouchedType = 3; _topoTouched = new();
            PaintAt(tx, tz);
            CommitTopoPaint();
            GD.Print($"[topo] after(Road bit) {TopoDbg(tx, tz)}");
        }
        if (_alphaMap != null)
        {
            GD.Print($"[alpha] before {AlphaDbg(tx, tz)}");
            _paintLayerType = 2; _paintRadius = 60f; _paintOpacity = 1f;
            _paintTouchedType = 2; _paintTouched = new();
            PaintAt(tx, tz);
            CommitPaint();
            GD.Print($"[alpha] after(paint) {AlphaDbg(tx, tz)}");
        }
    }

    static Color TerrainColor(float y, float ny)
    {
        Color c;
        if (y < 6f) c = new Color(0.72f, 0.66f, 0.47f);           // sand / beach
        else if (ny < 0.55f) c = new Color(0.45f, 0.43f, 0.40f);  // rock cliff
        else if (y > 120f) c = new Color(0.85f, 0.87f, 0.90f);    // snow
        else if (y > 70f) c = new Color(0.42f, 0.44f, 0.36f);     // high grass/rock mix
        else c = new Color(0.30f, 0.42f, 0.22f);                  // grass
        return c;
    }

    // Representative albedo per splat layer, index order = splatNames {Dirt,Snow,Sand,Rock,Grass,Forest,Stones,Gravel}.
    static readonly Color[] SplatLayerColors = {
        new Color(0.36f, 0.27f, 0.18f), // Dirt
        new Color(0.90f, 0.92f, 0.95f), // Snow
        new Color(0.78f, 0.70f, 0.48f), // Sand
        new Color(0.40f, 0.38f, 0.36f), // Rock
        new Color(0.32f, 0.44f, 0.22f), // Grass
        new Color(0.17f, 0.27f, 0.15f), // Forest
        new Color(0.46f, 0.44f, 0.42f), // Stones
        new Color(0.56f, 0.53f, 0.49f), // Gravel
    };
    static readonly string[] SplatLayerNames = { "Dirt", "Snow", "Sand", "Rock", "Grass", "Forest", "Stones", "Gravel" };
    // paint layer types + channel names
    static readonly string[] PaintLayerTypeNames = { "Splat", "Biome", "Alpha", "Topology", "Custom Topology", "Water Map" };
    static readonly string[] BiomeLayerNames = { "Arid", "Temperate", "Tundra", "Arctic", "Jungle" };
    static readonly string[] TopologyLayerNames = { "Field", "Cliff", "Summit", "Beachside", "Beach", "Forest", "Forestside", "Ocean", "Oceanside", "Decor", "Monument", "Road", "Roadside", "Swamp", "River", "Riverside", "Lake", "Lakeside", "Offshore", "Rail", "Railside", "Building", "Cliffside", "Mountain", "Clutter", "Alt", "Tier0", "Tier1", "Tier2", "Mainland", "Hilltop" };
    string[] PaintChannelNames(int type) => type switch { 1 => BiomeLayerNames, 2 => new[] { "Alpha" }, WaterLayer => new[] { "Water" }, 3 => TopologyLayerNames, 4 => (_activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count ? _customTopo[_activeCustomTopo].layers : DefaultTopoLayerNames()), _ => SplatLayerNames };
    int PaintChannelCount(int type) => type switch { 1 => 5, 2 or WaterLayer => 1, 3 => 31, 4 => 31, _ => 8 };
    string PaintChannelLabel() { var n = PaintChannelNames(_paintLayerType); return n[System.Math.Min(_paintLayer, n.Length - 1)]; }
    static readonly string[] SculptOpNames = { "Raise/Lower", "Flatten", "Smooth", "Sharpen", "Terrace", "Erode", "Pinch", "Twist", "Smudge", "SlopeFlatten", "Clone Stamp", "Bridge", "Hydraulic", "RidgeErode", "TerraceErosion", "MeshStamp" };

    // Weighted blend of the 8 splat layers at a world position; falls back to height heuristic where splat is empty.
    Color SplatColor(float wx, float wz, Color fallback)
    {
        if (_splat == null) return fallback;
        int sr = _splatRes;
        float mps = _splatSize / (float)sr;
        int col = (int)System.Math.Round((wx + _splatSize * 0.5f) / mps);
        int row = (int)System.Math.Round((wz + _splatSize * 0.5f) / mps);
        if (col < 0 || col >= sr || row < 0 || row >= sr) return fallback;
        int baseIdx = row * sr + col;
        int plane = sr * sr;
        float sum = 0f;
        Span<float> w = stackalloc float[8];
        for (int j = 0; j < 8; j++) { float v = _splat[j * plane + baseIdx] / 255f; w[j] = v; sum += v; }
        if (sum < 0.02f) return fallback;
        float r = 0f, g = 0f, b = 0f;
        for (int j = 0; j < 8; j++)
        {
            if (w[j] <= 0f) continue;
            float ww = w[j] / sum;
            Color c = SplatLayerColors[j];
            r += c.R * ww; g += c.G * ww; b += c.B * ww;
        }
        return new Color(r, g, b);
    }

    // Debug: readable splat weights at a world position.
    string SplatDbg(float wx, float wz)
    {
        if (_splat == null) return "no splat";
        int sr = _splatRes;
        float mps = _splatSize / (float)sr;
        int col = (int)System.Math.Floor((wx + _splatSize * 0.5f) / mps);
        int row = (int)System.Math.Floor((wz + _splatSize * 0.5f) / mps);
        if (col < 0 || col >= sr || row < 0 || row >= sr) return "out of range";
        int baseIdx = row * sr + col, plane = sr * sr;
        var sb = new System.Text.StringBuilder($"({wx:F0},{wz:F0}) ");
        float sum = 0f;
        for (int j = 0; j < 8; j++) { float v = _splat[j * plane + baseIdx] / 255f; sum += v; if (v > 0.02f) sb.Append($"{SplatLayerNames[j]}={v:F2} "); }
        sb.Append($"sum={sum:F2}");
        return sb.ToString();
    }


    // Per-instance GameObject cap (was 64, which cut buildings/monuments down to their first 64 parts).
    const int MaxPrefabGameObjects = 100000;   // asset-scene monuments: launch site ~36k GameObjects

    Node3D BuildInstance(GameObject rootGo, PrefabData pd, string path)
    {
        if (CmIsPath(path)) return CmBuildNode(path, MapTransform(pd));   // CustomModels.cs: imported 3D model
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path) };
        root.Transform = MapTransform(pd);
        if (PlaceTplBegin(rootGo, path, root) is Node3D tplCopy) return tplCopy;   // PlaceTpl.cs: copy of a built template
        int budget = MaxPrefabGameObjects;
        BeginInstanceBiome(root.Transform.Origin.X, root.Transform.Origin.Z);
        var visited = new HashSet<long>();
        bool fxWas = _fxBuildEffect; _fxBuildEffect = FxIsEffectPath(path);   // FxShot.cs: lights / decals / shakes of effect prefabs
        try
        {
            // FerriteAssets.cs: a ferrite client's prefab builds from the cooked graph (the stand-in
            // GameObject from BundleIndex.Virtual carries no components, so Recurse would draw nothing).
            if (FerriteReady && FerriteHasPrefab(path)) FerriteRecurseAt(path, root, true, ref budget);
            else Recurse(rootGo, root, true, ref budget, visited);
        }
        finally { _fxBuildEffect = fxWas; }
        ServerEntitiesAdd(rootGo, path, root);   // ServerEntities.cs: nested entities the client no longer ships
        AddBlockSkin(root, rootGo, path, _blockBuildGrade);   // building block: draw its grade's skin model
        DedupeOverlaps(root);
        FixCableMeshes(root);   // PowerWires.cs: cable shader (wire_prefab) thickness
        if (budget < MaxPrefabGameObjects && CountMeshes(root) == 0) AddVisualProxy(root, rootGo, path);
        PlaceTplEnd(rootGo, path, budget < MaxPrefabGameObjects ? root : null);   // PlaceTpl.cs
        return budget < MaxPrefabGameObjects ? root : null;
    }

    Node3D PlacePrefab(GameObject rootGo, string path, Vector3 godotPos, float yawDeg)
    {
        if (CmIsPath(path)) return CmBuildNode(path, new Transform3D(Basis.FromEuler(new Vector3(0f, Mathf.DegToRad(yawDeg), 0f)), godotPos));   // CustomModels.cs
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path) };
        root.Transform = new Transform3D(Basis.FromEuler(new Vector3(0f, Mathf.DegToRad(yawDeg), 0f)).ScaledLocal(PrefabRootScale(rootGo)), godotPos);
        if (PlaceTplBegin(rootGo, path, root) is Node3D tplCopy) return tplCopy;   // PlaceTpl.cs: copy of a built template
        int budget = MaxPrefabGameObjects;
        BeginInstanceBiome(godotPos.X, godotPos.Z);
        var visited = new HashSet<long>();
        bool fxWas = _fxBuildEffect; _fxBuildEffect = FxIsEffectPath(path);   // FxShot.cs: lights / decals / shakes of effect prefabs
        try
        {
            // FerriteAssets.cs: build from the ferrite cooked graph (same as BuildInstance/PlacePrefabXf).
            if (FerriteReady && FerriteHasPrefab(path)) FerriteRecurseAt(path, root, true, ref budget);
            else Recurse(rootGo, root, true, ref budget, visited);
        }
        finally { _fxBuildEffect = fxWas; }
        ServerEntitiesAdd(rootGo, path, root);   // ServerEntities.cs: nested entities the client no longer ships
        AddBlockSkin(root, rootGo, path, _blockBuildGrade);   // building block: draw its grade's skin model
        DedupeOverlaps(root);
        FixCableMeshes(root);   // PowerWires.cs: cable shader (wire_prefab) thickness
        if (budget < MaxPrefabGameObjects && CountMeshes(root) == 0) AddVisualProxy(root, rootGo, path);
        PlaceTplEnd(rootGo, path, budget < MaxPrefabGameObjects ? root : null);   // PlaceTpl.cs
        return budget < MaxPrefabGameObjects ? root : null;
    }

    bool RayTerrain(Vector3 o, Vector3 d, out Vector3 hit)
    {
        hit = default;
        float t = 0f, step = 3f, maxT = Mathf.Max(9000f, Mathf.Abs(o.Y) + Mathf.Max(_terrHalf, _heightSize * 0.5f) * 3f + 2000f);
        while (t < maxT)
        {
            t += step;
            var p = o + d * t;
            if (System.Math.Abs(p.X) > _terrHalf + 300f || System.Math.Abs(p.Z) > _terrHalf + 300f)
            {
                if (p.Y < -800f) break;
                step = Mathf.Max(step, 20f);
                continue;
            }
            float h = DrawnTerrainY(p.X, p.Z);   // brush25: the drawn surface (nearest-sample steps hid ground behind each step)
            if (p.Y <= h)
            {
                hit = RayRefine(o, d, t - step, t);   // BrushStrokeGaps.cs: bisect to the surface
                // far away the drawn mesh is coarse: what is placed there goes on the exact ground
                if (Mathf.Abs(hit.X) <= _terrHalf && Mathf.Abs(hit.Z) <= _terrHalf) hit.Y = SampleTerrain(hit.X, hit.Z);
                return true;
            }
            step = Mathf.Max(0.5f, t * 0.005f);   // brush25: finer march (grazing rays stepped over hill crests)
        }
        return false;
    }

    // ---- brush cursor (sculpt/paint footprint ring on the terrain) ----
    void BuildBrushCursor()
    {
        if (_brushCursor != null) return;
        _brushMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            VertexColorUseAsAlbedo = false,
            EmissionEnabled = true,
            NoDepthTest = true,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = new Color(1f, 0.6f, 0.15f, 0.85f),
        };
        // Unit flat ring in the XZ plane (radius ~1); scaled by the live brush radius each frame.
        _brushCursor = new MeshInstance3D
        {
            Name = "BrushCursor",
            Mesh = MakeUnitRing(),
            MaterialOverride = _brushMat,
            Visible = false,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_brushCursor);
    }

    // Flat annulus (inner 0.86, outer 1.0) in the XZ plane at y=0, built as an ArrayMesh so it is
    // orientation-deterministic and independent of which primitive-mesh classes the engine exposes.
    static ArrayMesh MakeUnitRing()
    {
        const int seg = 64;
        float ri = 0.86f, ro = 1.0f;
        var verts = new Vector3[(seg + 1) * 2];
        for (int i = 0; i <= seg; i++)
        {
            float a = (float)i / seg * Mathf.Tau;
            float c = Mathf.Cos(a), s = Mathf.Sin(a);
            verts[i * 2] = new Vector3(c * ri, 0f, s * ri);
            verts[i * 2 + 1] = new Vector3(c * ro, 0f, s * ro);
        }
        var idx = new int[seg * 6];
        for (int i = 0; i < seg; i++)
        {
            int b = i * 2, o = i * 6;
            idx[o] = b; idx[o + 1] = b + 1; idx[o + 2] = b + 3;
            idx[o + 3] = b; idx[o + 4] = b + 3; idx[o + 5] = b + 2;
        }
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Index] = idx;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    void UpdateBrushCursor()
    {
        if (_brushCursor == null) return;
        if (_brushScripted) return;   // DebugBrushFrame drives the ring
        if (!(_sculptMode || _paintMode)) { _brushCursor.Visible = false; return; }
        var mp = GetViewport().GetMousePosition();
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (!PaintRay(o, d, out var hit)) { _brushCursor.Visible = false; return; }
        float r = _paintMode ? _paintRadius : _sculptRadius;
        _brushCursor.GlobalPosition = hit + Vector3.Up * 0.6f;
        _brushCursor.Scale = new Vector3(r, 1f, r);
        Color c;
        if (_paintMode)
            c = (_paintLayerType == 0 && _paintLayer >= 0 && _paintLayer < SplatLayerColors.Length)
                ? SplatLayerColors[_paintLayer] : new Color(0.3f, 0.9f, 0.4f);
        else
            c = new Color(1f, 0.6f, 0.15f);
        _brushMat.AlbedoColor = new Color(c.R, c.G, c.B, 0.85f);
        _brushMat.Emission = new Color(c.R, c.G, c.B) * 0.8f;
        _brushCursor.Visible = true;
    }

    // ---- Rust BiomeVisuals parity --------------------------------------------------------
    // Rock/cliff prefabs carry one child per biome (base name = temperate, plus "_arid", "_tundra",
    // "_arctic", "_jungle" siblings); Rust enables only the variant for the biome under the prefab.
    // Rendering every variant stacked them on top of each other (z-fighting, "only bits visible").
    // "_snow" is Rust's arctic suffix for decor (cracks_grass_e_snow, shrub_sparse_snow, pine_sapling_a_snow_LOD0...).
    static readonly string[] BiomeSuffixes = { "_arid", "_temperate", "_tundra", "_arctic", "_jungle", "_snow" };
    static int SuffixBiome(int suffixIdx) => suffixIdx == 5 ? 3 : suffixIdx;
    int _curBiome = 1; // biome of the instance being built (0 Arid, 1 Temperate, 2 Tundra, 3 Arctic, 4 Jungle)

    // GameObjects (pathIDs) that a BiomeVisuals component in the instance being built switched off.
    readonly HashSet<long> _biomeVisSkip = new();
    // per BiomeVisuals GameObject: its Arid/Temperate/Tundra/Arctic targets (0 = unset); null = no component
    readonly Dictionary<(object file, long pid), long[]> _biomeVisCache = new();
    int _biomeVisHits;

    void BeginInstanceBiome(float wx, float wz)
    {
        _curBiome = _debugForceBiome >= 0 ? _debugForceBiome : BiomeAt(wx, wz);
        _biomeVisSkip.Clear(); _biomeVisKeep.Clear();
        _entDepth = 0;   // MonumentEntities.cs (nested proxy builds re-enter Recurse at a root)
    }

    // Rust's BiomeVisuals (Arid/Temperate/Tundra/Arctic GameObject refs) keeps the variant for the biome under the
    // prefab, SetActive(true)s it (arid/arctic variants are saved inactive) and destroys the rest. Jungle/unknown
    // biomes keep the first variant that is active in the prefab; empty slots fall back to Temperate.
    // Returns true when `go` carries the component (its children are then not suffix-matched again).
    bool ApplyBiomeVisuals(GameObject go, Node parent, Transform ut)
    {
        var key = ((object)go.assetsFile, go.m_PathID);
        if (!_biomeVisCache.TryGetValue(key, out var refs))
        {
            refs = null;
            foreach (var cp in go.m_Components)
            {
                if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
                if (!mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "BiomeVisuals") continue;
                System.Collections.IDictionary f;
                try { f = mb.ToType() as System.Collections.IDictionary; } catch { continue; }
                if (f == null) continue;
                long dflt = 0;
                long Ref(string k)
                {
                    if (!f.Contains(k) || f[k] is not System.Collections.IDictionary pp) return 0;
                    long pid = System.Convert.ToInt64(pp["m_PathID"]); int fid = System.Convert.ToInt32(pp["m_FileID"]);
                    if (pid == 0 || !new PPtr<GameObject>(fid, pid, mb.assetsFile).TryGet(out var g)) return 0;
                    if (dflt == 0 && g.m_IsActive) dflt = g.m_PathID;
                    return g.m_PathID;
                }
                long ovr = -1;
                try { if (f.Contains("OverrideBiome") && System.Convert.ToInt32(f["OverrideBiome"]) != 0) ovr = System.Convert.ToInt32(f["ToOverride"]); } catch { }
                refs = new[] { Ref("Arid"), Ref("Temperate"), Ref("Tundra"), Ref("Arctic"), 0, ovr };
                refs[4] = dflt;
                break;
            }
            _biomeVisCache[key] = refs;
        }
        if (refs == null) return false;
        _biomeVisHits++;
        // TerrainBiome.Enum flags (Arid 1, Temperate 2, Tundra 4, Arctic 8, Jungle 16) -> slot; -1 = default selection
        int ob = BiomeVisualsBiome(parent, ut);   // Visuals.cs: biome under this object, like Rust (not the instance centre)
        int b = refs[5] >= 0 ? refs[5] switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 } : ob <= 3 ? ob : -1;
        long keep = b >= 0 ? refs[b] : refs[4];   // Rust SetChoice: an empty slot for the biome destroys every variant
        for (int i = 0; i < 4; i++) if (refs[i] != 0 && refs[i] != keep) _biomeVisSkip.Add(refs[i]);
        if (keep != 0) _biomeVisKeep.Add(keep);
        return true;
    }

    // Dominant biome at a Godot world position (planar biome blob, same texel mapping as the paint tools).
    int BiomeAt(float wx, float wz)
    {
        if (_biomeMap?.data == null || _biomeRes < 2) return 1;
        int br = _biomeRes, plane = br * br;
        float mps = _heightSize / (float)br;
        int col = System.Math.Clamp((int)System.Math.Floor((wx + _heightSize * 0.5f) / mps), 0, br - 1);
        int row = System.Math.Clamp((int)System.Math.Floor((wz + _heightSize * 0.5f) / mps), 0, br - 1);
        int best = 1, bestW = -1, chans = System.Math.Min(_biomeChannels, 5);
        for (int c = 0; c < chans; c++)
        {
            int v = _biomeMap.data[c * plane + row * br + col];
            if (v > bestW) { bestW = v; best = c; }
        }
        return best;
    }

    // Biome suffix of a child name, ignoring Unity's duplicate counter (" (3)") and a trailing _LODn
    // ("pine_sapling_a_snow_LOD0"). prefix = the name with the biome suffix cut out (counter/LOD kept so
    // duplicates group with their own siblings).
    static readonly System.Text.RegularExpressions.Regex BiomeTailRx = new(@"(_lod\d)?( \(\d+\))?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static int BiomeSuffixIndex(string name) => BiomeSuffixIndex(name, out _);
    static int BiomeSuffixIndex(string name, out string prefix)
    {
        prefix = name;
        if (string.IsNullOrEmpty(name)) return -1;
        string core = name, tail = "";
        var m = BiomeTailRx.Match(name);
        if (m.Success && m.Length > 0) { core = name.Substring(0, m.Index); tail = m.Value; }
        for (int i = 0; i < BiomeSuffixes.Length; i++)
            if (core.EndsWith(BiomeSuffixes[i], StringComparison.OrdinalIgnoreCase))
            {
                prefix = core.Substring(0, core.Length - BiomeSuffixes[i].Length) + tail;
                return i;
            }
        return -1;
    }

    // Given a transform's children, returns the child GameObjects to SKIP because they are biome variants
    // other than the one for _curBiome. Variants are siblings sharing a prefix with a biome suffix
    // (e.g. foo_temperate / foo_arid / foo_arctic, or foo / foo_arid / foo_arctic). Choice order:
    // exact biome, then "_temperate", then the unsuffixed base. Null when there is no variant group.
    static string BiomeSpot(Vector3 o) => $"|{Mathf.RoundToInt(o.X * 10f)},{Mathf.RoundToInt(o.Y * 10f)},{Mathf.RoundToInt(o.Z * 10f)}";
    HashSet<GameObject> BiomeVariantSkips(List<GameObject> kids)
    {
        Dictionary<string, List<(GameObject go, int biome)>> groups = null;
        var plain = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
        // the same plant can stand in a monument many times under one name: variants belong together at one spot
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); bool bySpot = false;
        foreach (var k in kids) if (k != null && BiomeSuffixIndex(k.m_Name ?? "") >= 0 && !seen.Add(k.m_Name)) { bySpot = true; break; }
        string Spot(GameObject g) => !bySpot || g?.m_Transform == null ? "" : BiomeSpot(LocalTransform(g.m_Transform).Origin);
        foreach (var k in kids)
        {
            string n = k?.m_Name ?? "";
            int bi = BiomeSuffixIndex(n, out string prefix);
            if (bi < 0) { plain.TryAdd(n + Spot(k), k); continue; }
            prefix += Spot(k);
            bi = SuffixBiome(bi);
            groups ??= new(StringComparer.OrdinalIgnoreCase);
            if (!groups.TryGetValue(prefix, out var list)) groups[prefix] = list = new();
            list.Add((k, bi));
        }
        if (groups == null) return null;
        HashSet<GameObject> skip = null;
        foreach (var (prefix, list) in groups)
        {
            plain.TryGetValue(prefix, out var baseGo);
            if (list.Count < 2 && baseGo == null) continue; // a lone "_arid"-named child is not a variant set
            GameObject chosen = list.Find(v => v.biome == _curBiome).go
                             ?? list.Find(v => v.biome == 1).go
                             ?? baseGo
                             ?? list[0].go;
            skip ??= new HashSet<GameObject>();
            if (chosen != null && !chosen.m_IsActive && (baseGo?.m_IsActive == true || list.Exists(v => v.go.m_IsActive))) _biomeVisKeep.Add(chosen.m_PathID);
            foreach (var v in list) if (v.go != chosen) skip.Add(v.go);
            if (baseGo != null && baseGo != chosen) skip.Add(baseGo);
        }
        return skip;
    }

    void Recurse(GameObject go, Node parent, bool isRoot, ref int budget, HashSet<long> visited)
    {
        if (go == null) return;
        // a Ferrite prefab resolved through ResolveDataGo (FerriteShim.cs) has data but no meshes: build it with the
        // Ferrite builder (spawn layouts, server spawns, tools that build what a prefab spawns)
        if (isRoot && FShimPrefabPathOf(go) is string fpath) { FerriteRecurseAt(fpath, parent, true, ref budget); return; }
        if (budget-- <= 0) return;
        if (VkGiveUp) return;   // LowMemGuard.cs: Vulkan refused objects in this load — creating more makes Godot crash
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        if (_biomeVisSkip.Count > 0 && _biomeVisSkip.Contains(go.m_PathID)) return;
        // inactive objects are off in the game too: light on/off and card-reader colour variants stacked at the
        // same spot (z-fighting at launch site and labs), destroyed-state models, disabled LOD copies
        if (!isRoot && !go.m_IsActive && !_biomeVisKeep.Contains(go.m_PathID) && !LodKeepChild(go)) { if (_fxBuildEffect) FxInactiveLight(go, parent as Node3D, ut); return; }   // FxShot.cs: an effect's switched-off light
        if (!isRoot && (IsLodProxy(go) || IsMotionBlurProxy(go) || GoIsImpostorCard(go))) return;   // Lod.cs: impostor cards
        if (!isRoot && IsBirthdayDecor(go.m_Name)) return;   // Visuals.cs
        if (!isRoot && IsDamageStateGo(go)) return;   // Visuals.cs: damaged / destroyed entity states
        bool entPush = !isRoot && EntityGoEnter(go);   // MonumentEntities.cs: entities nested in a prefab keep their own LOD
        bool hasBiomeVis = ApplyBiomeVisuals(go, parent, isRoot ? null : ut);
        LodScanGo(go, isRoot, parent);   // Lod.cs: game LOD states / monument HLOD

        MeshFilter mf = go.m_MeshFilter;
        Renderer mr = go.m_MeshRenderer;
        PPtr<ASM> meshRef = mf != null ? mf.m_Mesh : null;
        // Skinned renderers (hinged doors, animated parts, ragdoll-style props) were never drawn. Render
        // their mesh statically in its bind/rest pose at the renderer's transform.
        if ((mf == null || mr == null) && go.m_SkinnedMeshRenderer != null)
        {
            mr = go.m_SkinnedMeshRenderer;
            meshRef = go.m_SkinnedMeshRenderer.m_Mesh;
            _smrSkipped++; // counts skinned renderers now drawn (name kept for the diagnostic)
        }
        if (mr != null) meshRef = MeshLodFallback(go, meshRef);   // MissingPrefabFallbacks.cs: MeshLOD sets its mesh at runtime

        _layerHist.TryGetValue(go.m_Layer, out int lhC); _layerHist[go.m_Layer] = lhC + 1;

        ASM mesh = null;
        ArrayMesh goAm = null;
        // Rust decor renderers (cracks_grass_*, shrub_sparse, creeping_plant_*) serialize NO material — the
        // game assigns one at runtime. Drawn with the gray fallback they showed up as white shards, so skip them.
        bool noMaterials = mr?.m_Materials != null && mr.m_Materials.Length > 0
                           && (System.Array.TrueForAll(mr.m_Materials, p => p.m_FileID == 0 && p.m_PathID == 0)
                               || System.Array.TrueForAll(mr.m_Materials, p => IsDistanceFlare(MatName(p))));   // far-only glow sprites
        ArrayMesh builtin = null; Node3D leaf = null; long leafStamp = 0;   // LoadMem.cs: empty transform nodes are dropped
        if (mr != null && !mr.m_Enabled && !LodKeepChild(go)) mr = null;   // disabled renderer (runtime-toggled state; RendererLOD switches its LOD renderers on)
        if (mr != null && BbGuideOnly(go)) mr = null;   // InspectorCameraCapture.cs: client-only building-blocked preview (swamp_c bounds)
        if (meshRef != null && mr != null && !noMaterials && (meshRef.TryGet(out mesh) || (builtin = BuiltinMesh(meshRef, go)) != null))
        {
            _swMesh.Start();
            var am = builtin ?? (mr is AssetStudio.SkinnedMeshRenderer smrr ? GetSkinnedPose(mesh, smrr, ut) : GetArrayMesh(mesh));
            goAm = am;
            _swMesh.Stop();
            var mi = new MeshInstance3D { Name = string.IsNullOrEmpty(go.m_Name) ? "go_" + (mesh?.m_Name ?? am.ResourceName) : go.m_Name, Mesh = am };
            if (IsFlareGo(go)) mi.SetMeta(PickIgnoreMeta, true);
            _swMat.Start();
            ApplyMaterials(mi, mr, mesh?.assetsFile, mesh?.m_PathID ?? 0);
            FixMaterialOrder(mi);
            _swMat.Stop();
            // Unity ShadowCastingMode.ShadowsOnly (Rust "shadow_proxy" low-poly casters): invisible, shadow only.
            // Some proxies keep CastShadows=On and are hidden by Rust at runtime — they rendered as untextured white rock.
            if (mr.m_CastShadows == 3 || (go.m_Name != null && go.m_Name.Replace("_", "").Contains("shadowproxy", StringComparison.OrdinalIgnoreCase)))
                mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.ShadowsOnly;
            mi.Transform = isRoot ? Transform3D.Identity : LocalTransform(ut);
            parent.AddChild(mi);
            ConvertWaterBody(go, mi);   // WaterFixes.cs
            LodAttach(go, mr, mi, parent);   // Lod.cs
            if (go.m_Layer == 21 && !_blockSkinBuild) _volumeNodes.Add(mi);   // block skins live on layer 21 too but are the visible model
            parent = mi;
        }
        else if (!isRoot)
        {
            var n3 = new Node3D { Name = go.m_Name };
            n3.Transform = LocalTransform(ut);
            parent.AddChild(n3);
            if (go.m_Layer == 21 && !_blockSkinBuild) _volumeNodes.Add(n3);
            parent = n3; leaf = n3; leafStamp = LeafStamp();
        }

        FxCollect(go, parent as Node3D, isRoot);   // particle systems / sound emitters (ParticleFx.cs)
        NestedEntityProxy(go, parent as Node3D, isRoot);   // Visuals.cs: tree entities nested in monuments (oasis palms)
        _swCol.Start();
        int vs0 = _volSpecs.Count;
        if (_volSpecs.Count < MaxVolSpecs) CollectColliders(go, parent as Node3D, goAm);
        PlayTagGo(go, parent as Node3D, vs0);
        _swCol.Stop();

        var kids = new List<GameObject>(ut.m_Children.Length);
        foreach (var childRef in ut.m_Children)
            if (childRef.TryGet(out Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) kids.Add(cgo);
        var biomeSkip = kids.Count > 1 && !hasBiomeVis ? BiomeVariantSkips(kids) : null;
        var orphanLod = _skipLowerLODs ? OrphanLodKeep(kids, goAm != null) : null;   // MissingPrefabFallbacks.cs: LOD sets without LOD0
        foreach (var cgo in kids)
        {
            if (_biomeVisSkip.Count > 0 && _biomeVisSkip.Contains(cgo.m_PathID)) continue;
            // Rust prefabs stack every LOD level (foo_LOD0/_LOD1/_LOD2) at the same transform;
            // rendering all of them z-fights and triples overdraw -> "prefabs look bad". Keep LOD0 only.
            if (_skipLowerLODs && IsLowerLOD(cgo.m_Name) && !LodKeepChild(cgo) && !(orphanLod?.Contains(cgo) ?? false)) { _lodSkipped++; continue; }
            if (biomeSkip != null && biomeSkip.Contains(cgo)) continue;
            Recurse(cgo, parent, false, ref budget, visited);
        }
        if (entPush) EntityGoExit(go, parent);
        if (leaf != null) PruneLeaf(leaf, leafStamp);
    }

    int _smrSkipped, _gizmoCount;
    readonly System.Diagnostics.Stopwatch _swResolve = new(), _swBuild = new(), _swAdd = new(), _swMesh = new(), _swMat = new(), _swCol = new(), _swTex = new(), _swNrm = new();
    readonly Dictionary<string, int> _missingPaths = new();
    void NoteMissing(string p) => _missingPaths[p] = _missingPaths.TryGetValue(p, out int c) ? c + 1 : 1;

    bool _skipLowerLODs = true;
    int _lodSkipped;
    // Matches Unity LOD-level naming: a "lod" token immediately followed by digit 1-9 (LOD1..LOD9),
    // case-insensitive, anywhere in the name (e.g. "rock_quarry_small_b_LOD2"). LOD0 is kept.
    static bool IsLowerLOD(string n)
    {
        if (string.IsNullOrEmpty(n)) return false;
        for (int i = 0; i + 3 < n.Length; i++)
            if ((n[i] == 'l' || n[i] == 'L') && (n[i + 1] == 'o' || n[i + 1] == 'O') && (n[i + 2] == 'd' || n[i + 2] == 'D')
                && n[i + 3] >= '1' && n[i + 3] <= '9')
                return true;
        return false;
    }

    // posOverride / nrmOverride: Unity-space xyz per vertex (skinned meshes baked into their prefab pose).
    ArrayMesh GetArrayMesh(ASM m, float[] posOverride = null, float[] nrmOverride = null)
    {
        var key = (m.assetsFile, m.m_PathID);
        bool shared = posOverride == null;
        if (shared && meshCache.TryGetValue(key, out var cached)) return cached;
        if (shared && PerfTakePreMesh(key, out var pre)) { meshCache[key] = pre; return pre; }   // LoadWarm.cs: converted on a load thread

        int n = m.m_VertexCount;
        var am = new ArrayMesh { ResourceName = m.m_Name ?? "" };
        if (m.m_Vertices == null || n == 0 || m.m_Vertices.Length < n * 3) { if (shared) meshCache[key] = am; return am; }

        var srcV = posOverride ?? m.m_Vertices;
        var verts = new Vector3[n];
        for (int i = 0; i < n; i++)
            verts[i] = new Vector3(srcV[i * 3], srcV[i * 3 + 1], -srcV[i * 3 + 2]);

        Vector3[] normals = null;
        var srcN = nrmOverride ?? m.m_Normals;
        if (srcN != null && srcN.Length >= n)
        {
            int stride = nrmOverride != null ? 3 : srcN.Length / n; // 3 or 4 (packed xyzw)
            normals = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var v = new Vector3(srcN[i * stride], srcN[i * stride + 1], -srcN[i * stride + 2]);
                normals[i] = v.LengthSquared() > 1e-6f ? v.Normalized() : Vector3.Up;
            }
        }

        // UVs are NOT flipped: Unity texture data is stored bottom row first and Unity samples v=0 at data
        // row 0; Godot also samples v=0 at data row 0, and textures are uploaded as raw Unity bytes.
        Vector2[] uvs = null;
        if (m.m_UV0 != null && m.m_UV0.Length >= n * 2)
        {
            uvs = new Vector2[n];
            for (int i = 0; i < n; i++)
                uvs[i] = new Vector2(m.m_UV0[i * 2], m.m_UV0[i * 2 + 1]);
        }

        // Unity tangents (xyz + binormal sign w). Under the z-negation basis change cross(n,t) flips sign,
        // so w is negated to keep the binormal (and normal-map green axis) pointing the same way.
        float[] tangents = null;
        if (m.m_Tangents != null && m.m_Tangents.Length >= n * 4)
        {
            tangents = new float[n * 4];
            for (int i = 0; i < n; i++)
            {
                tangents[i * 4] = m.m_Tangents[i * 4];
                tangents[i * 4 + 1] = m.m_Tangents[i * 4 + 1];
                tangents[i * 4 + 2] = -m.m_Tangents[i * 4 + 2];
                tangents[i * 4 + 3] = m.m_Tangents[i * 4 + 3] < 0f ? 1f : -1f;
            }
        }

        // Winding is kept as-is. Negating Z converts Unity's left-handed frame to Godot's right-handed one
        // without mirroring the scene (screen-space order is unchanged), and both engines treat clockwise
        // triangles as front faces. Reversing here made Godot cull the outside of every prefab.
        int cursor = 0;
        foreach (var sm in m.m_SubMeshes)
        {
            bool handled = sm.topology == GfxPrimitiveType.Triangles
                        || sm.topology == GfxPrimitiveType.TriangleStrip
                        || sm.topology == GfxPrimitiveType.Quads; // GetTriangles normalized these into m_Indices
            if (!handled) continue;
            int count = (int)sm.indexCount;
            if (count < 3 || cursor + count > m.m_Indices.Count) { cursor += count; continue; }
            count -= count % 3;
            int bv = (int)sm.baseVertex; // GetTriangles returns submesh-relative indices
            var idx = new int[count];
            bool bad = false;
            for (int i = 0; i < count; i++)
            {
                int v = (int)m.m_Indices[cursor + i] + bv;
                if ((uint)v >= (uint)n) { bad = true; break; }
                idx[i] = v;
            }
            cursor += (int)sm.indexCount;
            if (bad) continue;

            AddMeshSurface(am, verts, normals ?? (normals = FlatNormals(n)), tangents, uvs ?? (uvs = new Vector2[n]), idx, m.m_SubMeshes.Length > 1, MeshColors(m, n), MeshUv2(m, n));   // MemDiag.cs: per-submesh vertex subset (+ optional compression)
        }
        if (shared) meshCache[key] = am;
        return am;
    }

    static Vector3[] FlatNormals(int n)
    {
        var a = new Vector3[n];
        Array.Fill(a, Vector3.Up);
        return a;
    }

    // ---- Materials & textures (Unity Material -> Godot StandardMaterial3D, BC textures via DDS passthrough) ----

    void ApplyMaterials(MeshInstance3D mi, Renderer mr, SerializedFile meshSF = null, long meshPathID = 0)
    {
        var am = mi.Mesh as ArrayMesh;
        int surf = am?.GetSurfaceCount() ?? 0;
        if (mr?.m_Materials == null || mr.m_Materials.Length == 0 || surf == 0)
        { mi.MaterialOverride = debugMat; return; }
        // Fallback: Rust autospawn prefab assets (CAB-*) ship their LOD meshes with the "Default-Material"
        // placeholder; the real material is only on the scene-instance copy. Substitute by mesh object ref.
        PPtr<ASMMat>[] fb = null;
        bool fbTried = false, anyDefault = false;
        for (int i = 0; i < surf; i++)
        {
            if (i >= mr.m_Materials.Length) { mi.SetSurfaceOverrideMaterial(i, NoDrawMat); continue; }
            var mp = mr.m_Materials[i];
            var gm = GetMaterial(mp);
            if (gm == null || IsDefaultMatName(MatName(mp)))
            {
                anyDefault = true;
                if (!fbTried) { fbTried = true; if (meshSF != null && meshPathID != 0) bundles.TryGetMaterialFallback(meshSF, meshPathID, out fb); }
                if (fb != null)
                {
                    var fmp = fb[System.Math.Min(i, fb.Length - 1)];
                    var fgm = GetMaterial(fmp);
                    if (fgm != null && !IsDefaultMatName(MatName(fmp))) { mi.SetSurfaceOverrideMaterial(i, BiomeMaterial(fgm)); _matFixed++; continue; }
                }
                _matDefault++;
                if (_unresolvedMatLog < 20 && gm == null && (mp.m_FileID != 0 || mp.m_PathID != 0)) // real resolve failures only
                {
                    _unresolvedMatLog++;
                    GD.Print($"[matmiss] mesh={(mi.Mesh as ArrayMesh)?.ResourceName} go={mi.Name} matRef=({mp.m_FileID},{mp.m_PathID}) meshFile={meshSF?.fileName} rendererFile={mr.assetsFile?.fileName} externals={mr.assetsFile?.m_Externals?.Count}");
                }
            }
            else _matReal++;
            mi.SetSurfaceOverrideMaterial(i, BiomeMaterial(gm) ?? debugMat);
        }
        if (anyDefault && _defaultSamples.Count < 24 && meshPathID != 0) _defaultSamples.Add(meshSF?.fileName + ":" + meshPathID);
    }

    // A mesh part beyond the renderer's materials is not drawn by the game (the scrap helicopter's rotor blur, shadow proxies).
    static StandardMaterial3D _noDrawMat;
    static StandardMaterial3D NoDrawMat => _noDrawMat ??= new StandardMaterial3D { ResourceName = "nodraw", ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor, AlphaScissorThreshold = 0.5f, AlbedoColor = new Color(0, 0, 0, 0) };

    int _matDefault, _matReal, _matFixed, _unresolvedMatLog;
    readonly List<string> _defaultSamples = new();
    // Unity's built-in placeholder is literally "Default-Material". Rust ships REAL materials named
    // "Standard"/"Specular" (rocks, glass, stalagmites — see MaterialsList.txt), so matching "standard"
    // here wrongly placeholder-ized them into gray. Only empty/default counts.
    static bool IsDefaultMatName(string n) => string.IsNullOrEmpty(n)
        || n.IndexOf("default", StringComparison.OrdinalIgnoreCase) >= 0;
    static string MatName(PPtr<ASMMat> mp) => mp.TryGet(out ASMMat m) && m != null ? m.m_Name : null;

    StandardMaterial3D GetMaterial(PPtr<ASMMat> mp)
    {
        if (!mp.TryGet(out ASMMat um) || um == null) return null;
        return GetMaterialFrom(um);
    }

    // The Unity material rules, from a Material object: one read from the bundles, or one bridged from a Ferrite .mat
    // (FerriteAssets.cs ParseFerriteUnityMat: same saved properties, textures as synthetic ids GetGodotTexture resolves).
    StandardMaterial3D GetMaterialFrom(ASMMat um)
    {
        var key = (um.assetsFile, um.m_PathID);
        if (matCache.TryGetValue(key, out var cached)) return cached;
        var m = new StandardMaterial3D { ResourceName = um.m_Name ?? "" };
        var sp = um.m_SavedProperties;
        float occlusionStrength = 1f, metallic = 0f, gloss = 0.5f;
        if (sp?.m_Floats != null)
            foreach (var kv in sp.m_Floats)
            {
                string fk = kv.Key.ToLowerInvariant();
                if (fk == "_occlusionstrength") occlusionStrength = System.Math.Clamp(kv.Value, 0f, 1f);
                else if (fk == "_metallic" || fk == "_metallicstrength") metallic = System.Math.Clamp(kv.Value, 0f, 1f);
                else if (fk == "_glossiness" || fk == "_smoothness") gloss = System.Math.Clamp(kv.Value, 0f, 1f);
                else if (fk == "_bumpscale") m.NormalScale = System.Math.Clamp(kv.Value, 0f, 4f);
            }
        // Rust's shaders treat _Metallic/_Glossiness as MULTIPLIERS of _MetallicGlossMap (R = metal,
        // A = smoothness), and most materials leave both at 1. Applied as plain values that made every
        // mapped surface a perfect chrome mirror (black with white glints). With a map: metallic comes
        // from the map's R channel; smoothness (A, which Godot cannot invert) is approximated as mid-range.
        // Spec-gloss materials (_SpecGlossMap) are non-metal. Only unmapped materials use the scalars as-is.
        bool hasMetalMap = false, hasSpecMap = false;
        Godot.Texture2D metalTex = null;
        if (sp?.m_TexEnvs != null)
            foreach (var kv in sp.m_TexEnvs)
            {
                string k = kv.Key.ToLowerInvariant();
                bool assigned = kv.Value.m_Texture.m_PathID != 0;
                if (k == "_metallicglossmap" && assigned) { hasMetalMap = true; metalTex = GetGodotTexture(kv.Value.m_Texture, out _); }
                else if (k == "_specglossmap" && assigned) hasSpecMap = true;
            }
        if (hasMetalMap)
        {
            if (metalTex != null)
            {
                m.MetallicTexture = metalTex;
                m.MetallicTextureChannel = BaseMaterial3D.TextureChannel.Red;
                m.Metallic = metallic;
            }
            else m.Metallic = 0f;
            m.Roughness = 1f - 0.5f * gloss;
        }
        else if (hasSpecMap)
        {
            m.Metallic = 0f;
            m.Roughness = 1f - 0.5f * gloss;
        }
        else
        {
            m.Metallic = metallic;
            m.Roughness = 1f - gloss;
        }
        if (sp?.m_TexEnvs != null)
        {
            // bind ONLY the primary albedo/normal slots. The old substring match let
            // _DetailAlbedoMap ("albedo") / _BiomeLayer_TintMask ("tint") overwrite _MainTex — rocks
            // rendered with a generic detail tile instead of their own texture.
            Godot.Texture2D albedo = null, normal = null, occlusion = null;
            bool foliageV2 = um.m_ValidKeywords != null && System.Array.Exists(um.m_ValidKeywords, w => w.Equals("_WINDENABLED_ON", StringComparison.OrdinalIgnoreCase) || w.StartsWith("_FOLIAGE_", StringComparison.OrdinalIgnoreCase));
            int albedoCs = 0; float albedoRank = -1f, normalRank = -1f;
            Vector2 albedoScale = Vector2.One, albedoOffset = Vector2.Zero;
            foreach (var kv in sp.m_TexEnvs)
            {
                string k = kv.Key.ToLowerInvariant();
                // Rust rock/cliff materials bind albedo in _RockAlbedo (NOT _MainTex) and normals in
                // _RockNormal/_GlobalNormal — matdiag proved this (Clutter_medium_abcde). Ranks:
                // _MainTex top, rock slots just below; _CliffDataMap is a blend/height map (not albedo).
                float rank = k switch
                {
                    "_maintex" => 3f,
                    "_rockalbedo" => 2.5f,
                    "_diffusemap" or "_albedomap" or "_basecolormap" => 2f,
                    "_diffuse" or "_albedo" => 1f,
                    _ => -1f,
                };
                // the newer foliage shader (_WINDENABLED_ON / _FOLIAGE_*: swamp trees …) reads the leaf atlas from _BaseColorMap
                // (alpha = leaf cut-out) and _NormalMap; a stale _MainTex / _BumpMap (plain bark) is still saved on it and won,
                // so every leaf card drew as an opaque slab of bark
                if (k == "_basecolormap" && foliageV2) rank = 4f;
                if (rank >= 0f)
                {
                    var tex = GetGodotTexture(kv.Value.m_Texture, out int cs);
                    if (tex != null && rank > albedoRank)
                    {
                        albedo = tex; albedoCs = cs; albedoRank = rank;
                        albedoScale = new Vector2(kv.Value.m_Scale.X, kv.Value.m_Scale.Y);
                        albedoOffset = new Vector2(kv.Value.m_Offset.X, kv.Value.m_Offset.Y);
                    }
                    continue;
                }
                if (k == "_bumpmap" || k == "_normalmap" || k == "_bump" || k == "_rocknormal" || k == "_globalnormal")
                {
                    var tex = GetNormalTexture(kv.Value.m_Texture);
                    float nr = k == "_normalmap" && foliageV2 ? 3f : (k == "_bumpmap" || k == "_rocknormal") ? 2f : 1f;
                    if (tex != null && nr > normalRank) { normal = tex; normalRank = nr; }
                    continue;
                }
                // Unity Standard occlusion map (Unity samples it from G).
                if (k == "_occlusionmap") occlusion = GetGodotTexture(kv.Value.m_Texture, out _);
                // Rust's _DetailAlbedoMap/_DetailNormalMap are 14-36x tiling micro-detail overlays (x2 multiply
                // under a mask). Godot's detail layer has no matching tiling/blend, so binding them replaced the
                // real rock texture with one stretched gray tile — they are intentionally NOT bound, nor are
                // masks, tint masks, _MetallicGlossMap or wetness slots.
            }
            if (albedo != null)
            {
                m.AlbedoTexture = albedo;
                // No AlbedoTextureForceSrgb: StandardMaterial3D already samples albedo with source_color (sRGB view);
                // forcing it converted the texture twice and darkened every prefab.
                if (albedoScale != Vector2.One || albedoOffset != Vector2.Zero) { m.Uv1Scale = new Vector3(albedoScale.X, albedoScale.Y, 1f); m.Uv1Offset = new Vector3(albedoOffset.X, albedoOffset.Y, 0f); }
            }
            if (normal != null) { m.NormalEnabled = true; m.NormalTexture = normal; }
            if (occlusion != null)
            {
                m.AOEnabled = true;
                m.AOTexture = occlusion;
                m.AOTextureChannel = BaseMaterial3D.TextureChannel.Green;
                m.AOLightAffect = 0.25f * occlusionStrength;
            }
        }
        if (sp?.m_Colors != null)
        {
            // Capture the RAW _Color (Unity allows components > 1 as a brightness multiplier; Godot Color
            // clamps to 1 in its setter, so the excess must be recovered here or rocks lose exposure.
            float rawR = 1f, rawG = 1f, rawB = 1f;
            foreach (var kv in sp.m_Colors)
            {
                string n = kv.Key.ToLowerInvariant();
                if (BaseColorUsed(um, n))   // MaterialTint.cs: only the colour property the material's shader reads (stale _TintColor)
                {
                    rawR = kv.Value.R; rawG = kv.Value.G; rawB = kv.Value.B;
                    m.AlbedoColor = new Color(rawR, rawG, rawB, 1f);
                }
            }
            // Unity's Standard shader multiplies _Color into the albedo texture. Rust rock
            // materials use _Color as a BRIGHTENING tint (values > 1, e.g. 1.5). Route the excess above 1
            // into Emission (albedo*tint ≈ albedo + albedo*(tint-1)) so rocks keep their authored exposure.
            // (Emission is NOT used for _Color > 1: a flat emissive colour ignores texture and shading and showed
            // up as white "snow" patches on rocks. Godot clamps AlbedoColor to 1, which is the safe choice.)
        }
        ApplyEmission(m, um);
        if (!ApplyParticleBlend(m, um)) { ApplyBlendMode(m, um); ApplyTerrainLayer(m, um); }
        MarkBiomeLayer(m, um);
        ApplyRustMatExtras(m, um);
        ApplyBaseMaps(m, um);   // DistortionParticles.cs: modding "tiled" cubes tile their textures in world space
        CableTag(m, um);   // WireMaterialLookup.cs: wire materials remember their Unity wire parameters
        matCache[key] = m;
        return m;
    }

    // Unity Standard emission: only with the _EMISSION keyword (rocks keep a stale _EmissionColor without it).
    // _EmissionColor is HDR (glowing cubes, lamps, signs use 10-30×); the hue goes to Emission and the intensity
    // is compressed so a ×30 light reads as a bright glow instead of a white blow-out.
    void ApplyEmission(StandardMaterial3D m, ASMMat um)
    {
        var kw = um.m_ValidKeywords;
        if (kw == null || !System.Array.Exists(kw, s => s.Equals("_EMISSION", StringComparison.OrdinalIgnoreCase))) return;
        var sp = um.m_SavedProperties;
        if (sp?.m_Colors == null) return;
        float r = 0, g = 0, b = 0;
        foreach (var kv in sp.m_Colors)
            if (kv.Key.Equals("_EmissionColor", StringComparison.OrdinalIgnoreCase)) { r = kv.Value.R; g = kv.Value.G; b = kv.Value.B; }
        float mx = System.Math.Max(r, System.Math.Max(g, b));
        if (mx < 0.01f) return;
        Godot.Texture2D emTex = null;
        if (sp.m_TexEnvs != null)
            foreach (var kv in sp.m_TexEnvs)
                if (kv.Key.Equals("_EmissionMap", StringComparison.OrdinalIgnoreCase) && kv.Value.m_Texture.m_PathID != 0) emTex = GetGodotTexture(kv.Value.m_Texture, out _);
        m.EmissionEnabled = true;
        m.Emission = new Color(r / mx, g / mx, b / mx);
        m.EmissionEnergyMultiplier = mx <= 1f ? mx : 1f + Mathf.Log(mx) * 0.6f;
        if (emTex != null) { m.EmissionTexture = emTex; m.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply; }
    }

    // Opaque / cutout / transparent from the Unity material's tags, render queue and keywords. Without this
    // foliage cards and decals rendered as solid quads (white shards, black ground patches).
    static void ApplyBlendMode(StandardMaterial3D m, ASMMat um)
    {
        um.m_StringTagMap.TryGetValue("RenderType", out var renderType);
        var kw = um.m_ValidKeywords ?? System.Array.Empty<string>();
        bool Kw(string k) => System.Array.Exists(kw, s => s.Equals(k, StringComparison.OrdinalIgnoreCase));
        bool foliage = System.Array.Exists(kw, s => s.StartsWith("_FOLIAGE", StringComparison.OrdinalIgnoreCase) || s.Equals("_WINDENABLED_ON", StringComparison.OrdinalIgnoreCase));
        int q = um.m_CustomRenderQueue;
        string name = um.m_Name ?? "";
        float cutoff = 0.5f;
        bool hdCutout = false;   // HDRP-style Lit materials (cave roots/ivy): _AlphaCutoffEnable / _DoubleSidedEnable, no keyword
        if (um.m_SavedProperties?.m_Floats != null)
            foreach (var kv in um.m_SavedProperties.m_Floats)
            {
                if (kv.Key.Equals("_Cutoff", StringComparison.OrdinalIgnoreCase)) cutoff = System.Math.Clamp(kv.Value, 0.01f, 0.99f);
                else if (kv.Key.Equals("_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase) && kv.Value > 0.5f) hdCutout = true;
                // Unity CullMode 0 = Off (double-sided), or the _DoubleSided toggle.
                else if ((kv.Key.Equals("_Cull", StringComparison.OrdinalIgnoreCase) && kv.Value < 0.5f) || ((kv.Key.Equals("_DoubleSided", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("_DoubleSidedEnable", StringComparison.OrdinalIgnoreCase)) && kv.Value > 0.5f))
                    m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
            }

        if (m.AlbedoTexture == null) return; // blend modes need an albedo alpha channel
        bool transparent = string.Equals(renderType, "Transparent", StringComparison.OrdinalIgnoreCase) || q >= 2900
                           || Kw("_ALPHABLEND_ON") || Kw("_ALPHAPREMULTIPLY_ON")
                           || name.Contains("decal", StringComparison.OrdinalIgnoreCase);
        bool cutout = !transparent && (string.Equals(renderType, "TransparentCutout", StringComparison.OrdinalIgnoreCase)
                           || (q >= 2450 && q < 2900) || Kw("_ALPHATEST_ON") || foliage || hdCutout);
        if (transparent)
        {
            m.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            m.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly;
        }
        else if (cutout)
        {
            m.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            m.AlphaScissorThreshold = cutoff;
            if (foliage) m.CullMode = BaseMaterial3D.CullModeEnum.Disabled; // leaf cards are single-sided quads
        }
    }

    Godot.Texture2D GetGodotTexture(PPtr<ASMTEX> tp) => GetGodotTexture(tp, out _);

    Godot.Texture2D GetGodotTexture(PPtr<ASMTEX> tp, out int colorSpace)
    {
        colorSpace = 0;
        if (tp != null && FerriteSynthTex(tp.m_PathID, out var fg)) { colorSpace = 1; return GetFerriteTexture(fg, FTexColor); }   // FerriteAssets.cs: bridged Ferrite material
        if (!tp.TryGet(out ASMTEX t) || t == null) return null;
        var t2 = t as ASM2D;
        if (t2 == null) return null;
        var key = (t2.assetsFile, t2.m_PathID);
        if (godotTexCache.TryGetValue(key, out var cached))
        { texColorSpace.TryGetValue(key, out colorSpace); return cached; }
        _swTex.Start();
        var tex = BuildTexture(t2);
        _swTex.Stop();
        godotTexCache[key] = tex; // cache null too, to avoid retrying failures
        texColorSpace[key] = t2.m_ColorSpace;
        colorSpace = t2.m_ColorSpace;
        return tex;
    }

    // Normal-map slots get their own decode: Rust normal maps are mostly BC7/DXT5 with x packed in ALPHA
    // ("DXT5nm"/AG), which Godot's RG-only normal sampling cannot read. Unpack with Unity's own rule
    // (UnpackNormalmapRGorAG: x = R*A, y = G — also correct for plain RG/RGB maps where A = 1) into RG8.
    readonly Dictionary<(SerializedFile, long), Godot.Texture2D> normalTexCache = new();
    static int MaxNormalTexSize => _gfxNormalCap; // RG8 is uncompressed; cap VRAM per map (1024, lower with GraphicsSettings texture size)

    Godot.Texture2D GetNormalTexture(PPtr<ASMTEX> tp)
    {
        if (!_gfx.NormalMaps) return null;   // GraphicsSettings.cs
        if (tp != null && FerriteSynthTex(tp.m_PathID, out var fg)) return GetFerriteTexture(fg, FTexNormal);   // FerriteAssets.cs: bridged Ferrite material
        if (!tp.TryGet(out ASMTEX t) || t is not ASM2D t2) return null;
        var key = (t2.assetsFile, t2.m_PathID);
        if (normalTexCache.TryGetValue(key, out var cached)) return cached;
        Godot.Texture2D tex = null;
        _swNrm.Start();
        try { tex = BuildNormalTexture(t2, async: true); }
        catch (Exception ex) { GD.Print($"[tex] normal decode failed '{t2.m_Name}': {ex.Message}"); }
        finally { _swNrm.Stop(); }
        normalTexCache[key] = tex;
        return tex;
    }

    // Normal maps are CPU-decoded (unpack x = R*A into RG8), which dominated map load time. The decode runs on
    // worker threads: materials get a flat-normal placeholder ImageTexture now, and the finished image is
    // swapped in on the main thread (DrainNormalDecodes) — the same texture object stays bound to the material.
    readonly System.Collections.Concurrent.ConcurrentQueue<(ImageTexture tex, Image img)> _normalDone = new();
    int _normalPending;
    Image _flatNormal;

    Godot.Texture2D BuildNormalTexture(ASM2D t2, bool async = false)
    {
        if (PerfTakePreTex(t2, true, out var preTex)) return preTex;   // LoadWarm.cs
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
        int mipCount = System.Math.Max(1, t2.m_MipCount);
        if (DdsBuilder.Classify(fmt) == DdsBuilder.Kind.Compressed)
        {
            // TexturePool.cs: the top mip under the cap read into a rented buffer (bundle IO on the main thread), decoded with
            // rented buffers
            byte[] dds; int len;
            try { dds = SbRentDds(t2, MaxNormalTexSize, ref w, ref h, ref mipCount, fmt, 1, out len); } catch { return null; }
            if (dds == null) return null;
            Image Decode()
            {
                try
                {
                    var im = new Image();
                    if (SbDdsLoad(im, dds, len) != Error.Ok) return null;
                    var r = SbNormalFromImage(im);
                    if (SbNormalCheck && r != null) SbCheckNormal(t2, r);
                    return r;
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(dds); }
            }
            if (!async) { var im = Decode(); return im == null ? null : ImageTexture.CreateFromImage(im); }
            if (_flatNormal == null) { _flatNormal = Image.CreateFromData(4, 4, false, Image.Format.Rg8, Enumerable.Repeat((byte)128, 32).ToArray()); _flatNormal.GenerateMipmaps(); }
            var ph = ImageTexture.CreateFromImage(_flatNormal);
            System.Threading.Interlocked.Increment(ref _normalPending);
            System.Threading.Tasks.Task.Run(() =>
            {
                Image im = null;
                try { im = Decode(); } catch { }
                if (im != null) _normalDone.Enqueue((ph, im));
                System.Threading.Interlocked.Decrement(ref _normalPending);
            });
            return ph;
        }
        byte[] data;
        try { data = t2.image_data?.GetData(); } catch { return null; }   // bundle IO stays on the main thread
        if (data == null || data.Length == 0) return null;
        if (!async)
        {
            var img = DecodeNormalImage(data, w, h, fmt, mipCount);
            return img == null ? null : ImageTexture.CreateFromImage(img);
        }
        if (_flatNormal == null) { _flatNormal = Image.CreateFromData(4, 4, false, Image.Format.Rg8, Enumerable.Repeat((byte)128, 32).ToArray()); _flatNormal.GenerateMipmaps(); }
        var placeholder = ImageTexture.CreateFromImage(_flatNormal);
        System.Threading.Interlocked.Increment(ref _normalPending);
        System.Threading.Tasks.Task.Run(() =>
        {
            Image img = null;
            try { img = DecodeNormalImage(data, w, h, fmt, mipCount); } catch { }
            if (img != null) _normalDone.Enqueue((placeholder, img));
            System.Threading.Interlocked.Decrement(ref _normalPending);
        });
        return placeholder;
    }

    void DrainNormalDecodes()
    {
        int n = 0;
        while (n < 64 && _normalDone.TryDequeue(out var r)) { r.tex.SetImage(r.img); n++; }
    }

    static Image DecodeNormalImage(byte[] data, int w, int h, int fmt, int mipCount)
    {
        Image img;
        switch (DdsBuilder.Classify(fmt))
        {
            case DdsBuilder.Kind.Compressed:
                // Decode only the mip we keep (a 4096 map would otherwise cost 16x the CPU decode).
                DdsBuilder.SkipMipsTo(MaxNormalTexSize, fmt, ref w, ref h, ref mipCount, ref data);
                var dds = DdsBuilder.BuildCompressed(w, h, 1, fmt, data);
                if (dds == null) return null;
                img = new Image();
                if (DdsLoad(img, dds) != Error.Ok) return null;
                break;
            case DdsBuilder.Kind.Rgba:
                if (fmt == 5) DdsBuilder.SwizzleBgraToRgba(data);
                img = CreateUncompressed(w, h, 4, Image.Format.Rgba8, data, mipCount);
                break;
            case DdsBuilder.Kind.Rgb:
                img = CreateUncompressed(w, h, 3, Image.Format.Rgb8, data, mipCount);
                break;
            default: return null;
        }
        if (img == null) return null;
        if (img.IsCompressed()) img.Decompress();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        img.ClearMipmaps();
        if (img.GetWidth() > MaxNormalTexSize || img.GetHeight() > MaxNormalTexSize)
        {
            float s = MaxNormalTexSize / (float)System.Math.Max(img.GetWidth(), img.GetHeight());
            img.Resize(System.Math.Max(1, (int)(img.GetWidth() * s)), System.Math.Max(1, (int)(img.GetHeight() * s)), Image.Interpolation.Bilinear);
        }
        int iw = img.GetWidth(), ih = img.GetHeight();
        byte[] px = img.GetData();
        var rg = new byte[iw * ih * 2];
        for (int i = 0, o = 0; o < rg.Length; i += 4, o += 2)
        {
            rg[o] = (byte)((px[i] * px[i + 3] + 127) / 255); // x = R * A
            rg[o + 1] = px[i + 1];                           // y = G
        }
        var outImg = Image.CreateFromData(iw, ih, false, Image.Format.Rg8, rg);
        outImg.GenerateMipmaps();
        return VramNormalOut(outImg);   // Vram.cs: BC5
    }

    Godot.Texture2D BuildTexture(ASM2D t2)
    {
        if (PerfTakePreTex(t2, false, out var preTex)) return preTex;   // LoadWarm.cs: decoded on a load thread
        int w = t2.m_Width, h = t2.m_Height;
        int fmt = (int)t2.m_TextureFormat;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null; // guard arrays/cubemaps/garbage
        int mipCount = System.Math.Max(1, t2.m_MipCount);
        byte[] data = null;
        if (DdsBuilder.Classify(fmt) != DdsBuilder.Kind.Compressed)
        {
            try { data = t2.image_data?.GetData(); } catch { return null; }
            if (data == null || data.Length == 0) return null;
        }
        Image img;
        switch (DdsBuilder.Classify(fmt))
        {
            case DdsBuilder.Kind.Compressed:
                // TexturePool.cs: only the mips at or under the texture size cap (GraphicsSettings.cs), read from the bundle
                // straight into one rented buffer behind the DDS header (was the whole chain, a trimmed copy, then a DDS copy)
                try { img = SbLoadCompressed(t2, GfxMaxTex, 0, ref w, ref h, ref mipCount, fmt); } catch { return null; }
                if (img == null) return null;
                if (t2.m_Swizzle == 1 && fmt == 12) // DXT5nm: x in ALPHA, y in GREEN, z reconstructed — Godot would read a bogus normal
                {
                    img.Decompress();
                    UnpackDxt5nm(img);
                }
                break;
            case DdsBuilder.Kind.Rgba:
                if (fmt == 5) DdsBuilder.SwizzleBgraToRgba(data); // ARGB32 memory is B,G,R,A -> R,G,B,A (BGRA32=14 is already R,G,B,A)
                img = CreateUncompressed(w, h, 4, Image.Format.Rgba8, data, mipCount);
                if (img == null) return null;
                break;
            case DdsBuilder.Kind.Rgb:
                img = CreateUncompressed(w, h, 3, Image.Format.Rgb8, data, mipCount);
                if (img == null) return null;
                break;
            default: return null;
        }
        return ImageTexture.CreateFromImage(GfxCapImage(img));
    }

    // DXT5nm (Unity swizzle=1) -> standard tangent-space RGB: x=alpha, y=green, z=sqrt(1-x^2-y^2).
    // Runs on the FULL mip chain buffer (GetData returns every level concatenated); mip0 only is
    // black at the corners, so sampling must cover the whole chain or the all-black verdict misleads.
    static void UnpackDxt5nm(Image img)
    {
        byte[] px = img.GetData(); // RGBA8, raw (non-sRGB) values, all mips concatenated
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            float nx = px[i + 3] / 255f * 2f - 1f, ny = px[i + 1] / 255f * 2f - 1f;
            float nz = (float)System.Math.Sqrt(System.Math.Max(0f, 1f - nx * nx - ny * ny));
            px[i] = (byte)System.Math.Clamp((nx * 0.5f + 0.5f) * 255f, 0f, 255f);
            px[i + 1] = (byte)System.Math.Clamp((ny * 0.5f + 0.5f) * 255f, 0f, 255f);
            px[i + 2] = (byte)System.Math.Clamp((nz * 0.5f + 0.5f) * 255f, 0f, 255f);
            px[i + 3] = 255;
        }
        int w = img.GetWidth(), h = img.GetHeight();
        bool hadMips = img.HasMipmaps();
        var rep = Image.CreateFromData(w, h, hadMips, Image.Format.Rgba8, px); // full chain when present
        if (!hadMips && IsPo2(w)) rep.GenerateMipmaps();
        img.CopyFrom(rep);
    }

    // Build an uncompressed Image, auto-detecting whether `data` is a single mip or a full mip chain.
    static Image CreateUncompressed(int w, int h, int bpp, Image.Format fmt, byte[] data, int mipCount)
    {
        long flat = (long)w * h * bpp;
        if (data.Length == flat)
            return Image.CreateFromData(w, h, false, fmt, data);
        long chain = 0; int mw = w, mh = h;
        for (int i = 0; i < 32 && (mw > 1 || mh > 1); i++) { chain += (long)mw * mh * bpp; mw = System.Math.Max(1, mw / 2); mh = System.Math.Max(1, mh / 2); }
        chain += (long)System.Math.Max(1, mw) * System.Math.Max(1, mh) * bpp;
        if (data.Length == chain)
            return Image.CreateFromData(w, h, true, fmt, data);
        return null; // size mismatch (texture array / unexpected layout) -> skip
    }

    // ---- Unity -> Godot (Z-flip): pos (x,y,-z), quat (-x,-y,z,w), scale as-is, mesh winding kept (basis change, not a mirror).
    //    (negate-Z = negate-X composed with 180° Y-rotation; chosen so the world matches RustMapper's orientation.)

    static Transform3D MapTransform(PrefabData pd)
    {
        var pos = pd.position == null ? Vector3.Zero : new Vector3(pd.position.x, pd.position.y, -pd.position.z);
        var scl = pd.scale == null ? Vector3.One : new Vector3(pd.scale.x, pd.scale.y, pd.scale.z);
        var q = pd.rotation == null ? Godot.Quaternion.Identity : UnityEulerToGodot(pd.rotation.x, pd.rotation.y, pd.rotation.z);
        var basis = new Basis(q);
        if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
        return new Transform3D(basis, pos);
    }

    static Transform3D LocalTransform(Transform t)
    {
        var lp = t.m_LocalPosition;
        var lr = t.m_LocalRotation;
        var ls = t.m_LocalScale;
        var pos = new Vector3(lp.X, lp.Y, -lp.Z);
        var q = new Godot.Quaternion(-lr.X, -lr.Y, lr.Z, lr.W);
        var basis = new Basis(q);
        var scl = new Vector3(ls.X, ls.Y, ls.Z);
        if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
        return new Transform3D(basis, pos);
    }

    static Godot.Quaternion UnityEulerToGodot(float x, float y, float z)
    {
        const float d2r = (float)(Math.PI / 180.0);
        float cx = Mathf.Cos(x * d2r * 0.5f), sx = Mathf.Sin(x * d2r * 0.5f);
        float cy = Mathf.Cos(y * d2r * 0.5f), sy = Mathf.Sin(y * d2r * 0.5f);
        float cz = Mathf.Cos(z * d2r * 0.5f), sz = Mathf.Sin(z * d2r * 0.5f);
        // Unity Quaternion.Euler(x,y,z) = qy(y)*qx(x)*qz(z)  (YXZ intrinsic, left-handed)
        float qx = cy * sx * cz + sy * cx * sz;
        float qy = sy * cx * cz - cy * sx * sz;
        float qz = cy * cx * sz - sy * sx * cz;
        float qw = cy * cx * cz + sy * sx * sz;
        // mirror across XY plane (negate Z axis): negate x,y quaternion components -> matches LocalTransform
        return new Godot.Quaternion(-qx, -qy, qz, qw);
    }

    // Exact inverse of UnityEulerToGodot: Godot world quaternion -> Unity Quaternion.eulerAngles (degrees).
    static Vector3 GodotQuatToUnityEuler(Godot.Quaternion qg)
    {
        // undo mirror: unity quaternion = (-x, -y, z, w); doubles, normalised
        double x = -qg.X, y = -qg.Y, z = qg.Z, w = qg.W, n = Math.Sqrt(x * x + y * y + z * z + w * w);
        if (n > 0) { x /= n; y /= n; z /= n; w /= n; }
        double xx = x * x, yy = y * y, zz = z * z;
        // M = Ry(y)*Rx(x)*Rz(z); M12=-sin(x), M10=cx*sz, M11=cx*cz, M02=sy*cx, M22=cy*cx
        double m12 = 2 * (y * z - w * x), m10 = 2 * (x * y + w * z), m11 = 1 - 2 * (xx + zz), m02 = 2 * (x * z + w * y), m22 = 1 - 2 * (xx + yy);
        double cx = Math.Sqrt(m10 * m10 + m11 * m11), ex = Math.Atan2(-m12, cx), ey, ez;
        if (cx > 1e-6) { ey = Math.Atan2(m02, m22); ez = Math.Atan2(m10, m11); }
        else
        {
            // x = ±90°: only y∓z is defined → z = 0, y from M00/M20 (the old Atan2(-M01, M22) gave ±90° here and the snap
            // band |M12| > 0.9999 rounded x by up to 0.8°: cubes turned 90° came back with the wrong yaw — cprefab20)
            double m20 = 2 * (x * z - w * y), m00 = 1 - 2 * (yy + zz);
            ey = Math.Atan2(-m20, m00); ez = 0;
        }
        const double r2d = 180.0 / Math.PI;
        return new Vector3(Norm360((float)(ex * r2d)), Norm360((float)(ey * r2d)), Norm360((float)(ez * r2d)));
    }

    static float Norm360(float d) { d %= 360f; if (d < 0f) d += 360f; return d; }

    void SetupCameraLight()
    {
        _cam = new Camera3D { Fov = _fov, Far = _viewDistance };
        AddChild(_cam);
        _cam.Current = true;

        _sun = new DirectionalLight3D { ShadowEnabled = true };
        AddChild(_sun);

        _env = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Sky };
        _skyMat = new ShaderMaterial { Shader = GD.Load<Godot.Shader>("res://shaders/sky.gdshader") };
        // Animated clouds use TIME: refresh the radiance map incrementally at a small size so ambient follows the sky cheaply.
        _env.Sky = new Sky { SkyMaterial = _skyMat, ProcessMode = Sky.ProcessModeEnum.Incremental, RadianceSize = Sky.RadianceSizeEnum.Size128 };
        _env.TonemapMode = Godot.Environment.ToneMapper.Aces;
        _env.TonemapExposure = 1.0f;
        ApplyToneCurve();   // Visuals.cs: ACES white point (bright surfaces / snow no longer clip)
        _env.AmbientLightSource = Godot.Environment.AmbientSource.Bg;
        _env.FogEnabled = true;
        _env.FogSkyAffect = 0.0f;   // sky is at infinite distance: scene fog would wash it out completely (sky.gdshader adds its own haze)
        AddChild(new WorldEnvironment { Environment = _env });
        ApplyTimeOfDay();
        ApplyGraphics();   // re-apply graphics prefs now that _env/_sun exist (LoadPrefs ran before them)

        FrameCameraOnMap();
        BuildHud();
        BuildSelection();
        BuildBrushCursor();
    }

    // Frame the fly camera on the DENSEST prefab cluster of the current map (reusable across reloads).
    void FrameCameraOnMap()
    {
        if (_cam == null) return;
        // User-specified start: Vector3.zero is the dead center of the map; begin 500 m above
        // sea level (y=0), looking north with a slight downward tilt. Predictable on every
        // load/reload — the fly camera (RMB+WASD) reaches anywhere from here.
        _cam.GlobalPosition = new Vector3(0, 500, 0);
        _yaw = Mathf.Pi * 0.25f;   // face north-west diagonal (over most maps' content)
        _pitch = -0.35f;           // ~20° down
        _moveSpeed = 100f;
        GD.Print("[cam] start pos=(0, 500, 0) yaw=45° pitch=-20°");
    }

    // ---- Map image ----
    // Top-down Rust-style map: splat-weighted map colours, sun-direction relief shading, ocean tinted by depth
    // (shallow → offshore), rivers/lakes from topology, then Rust's brightness/contrast, plus the map grid.
    static readonly Vector3 MapStart = new(0.28627452f, 0.27058825f, 0.24705884f);
    static readonly Vector3 MapWater = new(0.16941601f, 0.31755757f, 0.36200002f);
    static readonly Vector3 MapOffShore = new(0.04090196f, 0.22060032f, 0.27450982f);
    // splat order: Dirt, Snow, Sand, Rock, Grass, Forest, Stones(pebble), Gravel
    static readonly Vector3[] MapSplat =
    {
        new(0.6f, 0.47959182f, 0.33f), new(0.86274517f, 0.9294118f, 0.94117653f), new(0.7f, 0.65968585f, 0.5277487f), new(0.4f, 0.39379844f, 0.37519377f),
        new(0.35486364f, 0.37f, 0.2035f), new(0.24843751f, 0.3f, 0.05625f), new(0.13725491f, 0.2784314f, 0.2761563f), new(0.25f, 0.24342105f, 0.22039475f),
    };
    static readonly Vector3 MapSun = new Vector3(0.95f, 2.87f, 2.37f).Normalized();

    public string ExportMapImage(string path, int px = 2048, bool grid = true)
    {
        if (_world == null || _heightSize <= 0f) return "no map";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        float size = _heightSize, half = size * 0.5f, step = size / px;
        var data = new byte[px * px * 3];
        int sr = _splatRes, plane = sr * sr;
        int tr = _topoRes;
        System.Threading.Tasks.Parallel.For(0, px, y =>
        {
            for (int x = 0; x < px; x++)
            {
                // image row 0 = north; Godot z = -Unity z, north = Unity +z = Godot -z
                float gx = -half + (x + 0.5f) * step, gz = -half + (y + 0.5f) * step;
                float h = SampleTerrain(gx, gz);
                float hx = SampleTerrain(gx + step, gz) - SampleTerrain(gx - step, gz);
                float hz = SampleTerrain(gx, gz + step) - SampleTerrain(gx, gz - step);
                var n = new Vector3(-hx, 2f * step, hz).Normalized();   // Unity-space normal (z flipped back)
                var c = MapStart;
                if (_splat != null && sr > 1)
                {
                    float mps = _splatSize / (float)sr;
                    int col = System.Math.Clamp((int)((gx + _splatSize * 0.5f) / mps), 0, sr - 1);
                    int row = System.Math.Clamp((int)((gz + _splatSize * 0.5f) / mps), 0, sr - 1);
                    int bi = row * sr + col;
                    foreach (int L in new[] { 7, 6, 3, 0, 4, 5, 2, 1 })   // gravel, pebble, rock, dirt, grass, forest, sand, snow (Rust order)
                        c = c.Lerp(MapSplat[L], _splat[L * plane + bi] / 255f);
                }
                bool inland = false;
                if (_topo != null && tr > 1)
                {
                    float tm = size / tr;
                    int tc = System.Math.Clamp((int)((gx + half) / tm), 0, tr - 1), trw = System.Math.Clamp((int)((gz + half) / tm), 0, tr - 1);
                    inland = (_topo[trw * tr + tc] & InlandMask) != 0;
                }
                if (h < 0f)
                {
                    c = c.Lerp(MapWater, Mathf.Clamp(0.5f + -h / 5f, 0f, 1f));
                    c = c.Lerp(MapOffShore, Mathf.Clamp(-h / 50f, 0f, 1f));
                }
                else
                {
                    float shade = n.Dot(MapSun);
                    c += (shade - 0.5f) * 0.65f * c;
                    if (inland) c = c.Lerp(MapWater, 0.8f);
                }
                c = (c - new Vector3(0.5f, 0.5f, 0.5f)) * 0.94f + new Vector3(0.5f, 0.5f, 0.5f);
                c *= 1.05f;
                int o = (y * px + x) * 3;
                data[o] = (byte)Mathf.Clamp(c.X * 255f, 0f, 255f);
                data[o + 1] = (byte)Mathf.Clamp(c.Y * 255f, 0f, 255f);
                data[o + 2] = (byte)Mathf.Clamp(c.Z * 255f, 0f, 255f);
            }
        });
        var img = Image.CreateFromData(px, px, false, Image.Format.Rgb8, data);
        if (grid)
        {
            int cells = GridCellCount;
            float cellPx = px / (size / (1024f / 7f));
            var line = new Color(0f, 0f, 0f, 0.55f);
            for (int k = 1; k * cellPx < px; k++)
            {
                int p = (int)(k * cellPx);
                for (int i = 0; i < px; i++) { img.SetPixel(p, i, img.GetPixel(p, i).Lerp(line, line.A)); img.SetPixel(i, p, img.GetPixel(i, p).Lerp(line, line.A)); }
            }
        }
        var err = img.SavePng(path);
        string r = $"[mapimg] {px}x{px} -> {path} ({err}, {sw.ElapsedMilliseconds} ms)";
        GD.Print(r);
        return r;
    }

    FileDialog _mapImgDlg;
    void OpenExportMapImageDialog()
    {
        if (_mapImgDlg == null)
        {
            _mapImgDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export Map Image (PNG)", OkButtonText = "Export", Filters = new[] { "*.png ; PNG image" } };
            _mapImgDlg.FileSelected += f => { if (!string.IsNullOrEmpty(f)) SlowOp("Exporting map image", () => ExportMapImage(f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? f : f + ".png", 2048, _gridOn)); };   // SlowOps.cs
            AddChild(_mapImgDlg);
        }
        _mapImgDlg.CurrentFile = (string.IsNullOrEmpty(MapFile) ? "map" : System.IO.Path.GetFileNameWithoutExtension(MapFile)) + "_map.png";
        _mapImgDlg.PopupCenteredRatio(0.7f);
    }

    // ---- Rust map grid ----
    // 7 cells per km of map size, letters left→right (A..Z, AA..), numbers top (north) → bottom from 0.
    bool _gridOn;
    int GridCellCount => Mathf.Max(1, Mathf.FloorToInt(_heightSize / 1024f * 7f));
    string GridCell(float gx, float gz) => UiGridName(gx, gz);   // MapHelper.PositionToGrid (UiStartAndCamera.cs)
    void SetGrid(bool on)
    {
        _gridOn = on;
        LayerViewOffFor(on, "Map grid");
        if (_terrainSplatMat != null) { _terrainSplatMat.SetShaderParameter("grid_on", on); _terrainSplatMat.SetShaderParameter("grid_cells", GridShaderCells); }
        GD.Print($"[view] map grid={on} ({GridCellCount}x{GridCellCount} cells)");
    }

    // ---- Flashlight (View > Flashlight / Ctrl+L): camera-mounted spot + soft fill for dark interiors ----
    bool _flashlightOn;
    SpotLight3D _flashSpot;
    OmniLight3D _flashFill;

    void ToggleFlashlight() => SetFlashlight(!_flashlightOn);

    void SetFlashlight(bool on)
    {
        _flashlightOn = on;
        if (_cam == null) return;
        if (_flashSpot == null)
        {
            _flashSpot = new SpotLight3D
            {
                Name = "Flashlight",
                LightColor = new Color(1f, 0.95f, 0.85f),
                LightEnergy = EditorFlashEnergy,   // PlayLights.cs (was 60: too bright, user)
                SpotRange = EditorFlashRange,
                SpotAngle = 32f,
                SpotAngleAttenuation = 1.4f,
                ShadowEnabled = true,
            };
            _cam.AddChild(_flashSpot);   // camera looks down -Z, so does the spot
            _flashFill = new OmniLight3D
            {
                Name = "FlashlightFill",
                LightColor = new Color(1f, 0.93f, 0.82f),
                LightEnergy = 2.5f,
                OmniRange = 44f,
                ShadowEnabled = false,
            };
            _cam.AddChild(_flashFill);
        }
        _flashSpot.Visible = on;
        _flashFill.Visible = on;
        GD.Print($"[view] flashlight={on}");
    }

    // Sun elevation/azimuth + sky tint + fog from time-of-day and weather.
    void ApplyTimeOfDay()
    {
        _timeOfDay = ((_timeOfDay % 24f) + 24f) % 24f;
        // day factor: 0 at/below horizon (night), 1 at noon. sunrise 6h, sunset 18h.
        float dayT = Mathf.Sin(Mathf.Pi * (_timeOfDay - 6f) / 12f); // -1..1, >0 during 6..18
        float day = Mathf.Clamp(dayT, 0f, 1f);
        float elev = dayT * (62f + (dayT > 0f ? SeasonElevOffset() : 0f));   // degrees above horizon (negative at night); noon height follows the date
        float azim = (_timeOfDay / 24f) * 360f + 90f;  // sun swings east->west
        _sun.RotationDegrees = new Vector3(-elev, azim, 0f);

        // sun colour: warm near horizon, white at noon, dim blue moon at night
        Color sunCol = day > 0.02f
            ? new Color(1f, 0.98f, 0.92f).Lerp(new Color(1f, 0.55f, 0.25f), 1f - day)
            : new Color(0.35f, 0.45f, 0.7f);
        _sun.LightColor = sunCol;
        // the prefab-preview lights used to leak into the main scene; with them gone the sun carries the daylight
        // Calibrated with textures in correct sRGB: a 0.5-grey surface reads mid-grey at noon (was 2.1 + exposure 1.25 = blown out).
        _sun.LightEnergy = (day > 0.02f ? Mathf.Lerp(0.25f, 1.0f, day) : 0.1f) * WeatherSunMult[_weather];
        _sun.ShadowEnabled = day > 0.05f && _weather != 2;   // storm: no direct shadows

        // sky (shaders/sky.gdshader): gradient + sunset + clouds/haze per weather preset
        // weather: 0 Clear, 1 Overcast, 2 Storm, 3 Dust, 4 Fog, 5 Rain
        float[] cover = { 0.32f, 0.82f, 0.97f, 0.25f, 0.6f, 0.85f };
        float[] dark = { 0f, 0.25f, 0.65f, 0f, 0.15f, 0.45f };
        float[] hazeAmt = { 0.03f, 0.18f, 0.35f, 0.55f, 0.75f, 0.3f };
        Color hazeCol = _weather == 3 ? new Color(0.72f, 0.60f, 0.42f) : new Color(0.62f, 0.65f, 0.69f);
        _skyMat.SetShaderParameter("day", day);
        _skyMat.SetShaderParameter("cloud_cover", cover[_weather]);
        _skyMat.SetShaderParameter("cloud_dark", dark[_weather]);
        _skyMat.SetShaderParameter("haze", hazeAmt[_weather]);
        _skyMat.SetShaderParameter("haze_tint", hazeCol);
        Color hor = new Color(0.025f, 0.035f, 0.07f).Lerp(new Color(0.66f, 0.78f, 0.92f), day).Lerp(hazeCol, hazeAmt[_weather]);

        _env.AmbientLightEnergy = Mathf.Lerp(0.2f, 0.5f, day) * WeatherAmbient[_weather];
        UpdateGlowMaterials(day);
        _env.FogDensity = WeatherFog[_weather];
        _env.FogLightColor = _weather == 3 ? new Color(0.68f, 0.58f, 0.42f) : hor;   // dust = tan haze
        NativeAtmosphere();   // NativeEnvironment.cs: the game's biome haze in clear weather (before EnvFxBase captures the fog)
        if (_twPanel != null && _twPanel.Visible) SyncTimeWeatherPanel();
        TropicLight();   // TropicalMap.cs: tropical map light
        EnvFxBase();   // EnvFx.cs: environment volume / underwater multipliers on top
    }

    void BuildSelection()
    {
        _selMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.2f, 1f, 0.4f, 0.15f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            EmissionEnabled = true,
            Emission = new Color(0.2f, 1f, 0.4f),
            NoDepthTest = true,
        };
        _selBox = new MeshInstance3D
        {
            Name = "SelBox",
            Mesh = new BoxMesh(),
            MaterialOverride = _selMat,
            Visible = false,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_selBox);
        _sockMaleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(1f, 0.55f, 0.1f, 0.55f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            EmissionEnabled = true, Emission = new Color(1f, 0.55f, 0.1f), NoDepthTest = true,
        };
        _sockFemaleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = new Color(0.1f, 0.7f, 1f, 0.55f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            EmissionEnabled = true, Emission = new Color(0.1f, 0.7f, 1f), NoDepthTest = true,
        };
    }

}
