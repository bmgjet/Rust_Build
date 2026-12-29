using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Terrain Painter extras (standard map-editor tools), shown in the painter's collapsible "Conditions & Layer Ops" section.
//   • Cond. Paint / Cond. Erase tools: a normal Paint / Erase stroke whose per-texel weight is multiplied by a
//     predicate: height range (m), slope range (°), and per layer type "Limit to" (must have any) / "Block on"
//     (must not have any) — splat layers (weight > threshold), biomes (dominant), topology bits. The predicate is
//     evaluated once per texel per stroke on the pre-stroke data, so a stroke cannot block itself.
//     "Apply to whole map" runs the conditional paint / erase over every texel of the current layer: one undo step.
//   • Topology layer ops on the chosen bit (built-in or custom topology): Clear, Fill, Invert, Copy to another bit.
//   • Replace Layer (whole map, splat / biome): move all of layer A's weight into layer B. One undo step.
// Whole-map ops store a sparse diff (or full snapshots when most of the map changed) in a BulkPaintOp.
public partial class Main
{
    // ---- condition state ----
    bool _condHeightOn, _condSlopeOn;
    float _condHMin = 0f, _condHMax = 500f, _condSMin = 0f, _condSMax = 90f, _condSplatThr = 0.5f;
    int _condSplatLimit, _condSplatBlock, _condBiomeLimit, _condBiomeBlock, _condTopoLimit, _condTopoBlock;   // bitmasks
    bool _condActive;                      // set while a conditional stroke runs the base Paint / Erase code
    byte[] _condCache; object _condOwner;   // per-stroke predicate cache, keyed by the stroke's touched dict

    // ---- UI ----
    VBoxContainer _painterExtrasBody, _painterExtrasTopoBox, _painterExtrasReplBox;
    OptionButton _painterExtrasCopyTo, _painterExtrasReplFrom, _painterExtrasReplTo;
    Button _painterExtrasApply;
    Label _painterExtrasStatus;
    readonly List<(Button b, int cat, int bit, string name)> _painterExtrasCondBtns = new();
    int _painterExtrasReplType = -1, _painterExtrasCopyType = -1;

    string PainterExtrasHelp(string ch)
    {
        string what = _paintLayerType switch
        {
            2 => _paintTool == 5 ? "restore cut-away terrain" : "cut the terrain away",
            3 or 4 => _paintTool == 5 ? $"erase the '{ch}' topology" : $"paint the '{ch}' topology",
            _ => $"paint '{ch}'",
        };
        return $"Conditional: {what} only where the conditions hold (Conditions & Layer Ops below).";
    }

    // ---- stroke hook (PaintAt) ----
    void CondPaintAt(float wx, float wz)
    {
        int saved = _paintTool;
        _paintTool = saved == 5 ? 1 : 0;
        _condActive = true;
        try { PaintAt(wx, wz); }
        finally { _condActive = false; _paintTool = saved; }
    }

    readonly object _condLock = new();   // painter rows run on all cores
    // Per-texel stroke weight multiplier (1 = paint, 0 = skip). type = paint layer type, (col,row) a texel of that map.
    float CondMask(int type, int col, int row, int res)
    {
        if (!_condActive) return 1f;
        object owner = type == 3 ? _topoTouched : type == 4 ? _customTopoTouched : _paintTouched;
        byte[] cache = null;
        if (owner != null) lock (_condLock)
        {
            if (_condCache == null || !ReferenceEquals(owner, _condOwner) || _condCache.Length != res * res) { _condCache = new byte[res * res]; _condOwner = owner; }
            cache = _condCache;
        }
        int idx = row * res + col;
        if (owner != null && cache[idx] != 0) return cache[idx] - 1f;   // 1 = skip, 2 = paint
        float size = type == 0 ? _splatSize : _heightSize, mps = size / res;
        bool ok = CondPassWorld((col + 0.5f) * mps - size * 0.5f, (row + 0.5f) * mps - size * 0.5f);   // brush25: texel centre
        if (owner != null) cache[idx] = ok ? (byte)2 : (byte)1;
        return ok ? 1f : 0f;
    }

    bool CondAny => _condHeightOn || _condSlopeOn || (_condSplatLimit | _condSplatBlock | _condBiomeLimit | _condBiomeBlock | _condTopoLimit | _condTopoBlock) != 0;

    static int CondTexel(float wx, float wz, int res, float size)
    {
        float mps = size / res;
        int c = System.Math.Clamp((int)System.Math.Floor((wx + size * 0.5f) / mps), 0, res - 1);   // brush25: the texel containing the point
        int r = System.Math.Clamp((int)System.Math.Floor((wz + size * 0.5f) / mps), 0, res - 1);
        return r * res + c;
    }

    // The predicate at a world point (reads only: safe to call from worker threads).
    bool CondPassWorld(float wx, float wz)
    {
        if (_condHeightOn || _condSlopeOn)
        {
            float h = SampleTerrain(wx, wz);
            if (_condHeightOn && (h < _condHMin || h > _condHMax)) return false;
            if (_condSlopeOn)
            {
                var n = TerrainNormal(new Vector3(wx, h, wz), Mathf.Max(_terrScale, 1f));
                float deg = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(n.Y, -1f, 1f)));
                if (deg < _condSMin || deg > _condSMax) return false;
            }
        }
        if ((_condSplatLimit | _condSplatBlock) != 0 && _splat != null && _splatRes >= 2)
        {
            int sr = _splatRes, plane = sr * sr, idx = CondTexel(wx, wz, sr, _splatSize);
            int thr = (int)(_condSplatThr * 255f), has = 0;
            for (int j = 0; j < 8; j++) if (_splat[j * plane + idx] > thr) has |= 1 << j;
            if (_condSplatLimit != 0 && (has & _condSplatLimit) == 0) return false;
            if ((has & _condSplatBlock) != 0) return false;
        }
        if ((_condBiomeLimit | _condBiomeBlock) != 0 && _biomeMap?.data != null && _biomeRes >= 2)
        {
            int br = _biomeRes, plane = br * br, idx = CondTexel(wx, wz, br, _heightSize);
            int best = 0, bv = -1;
            for (int j = 0; j < _biomeChannels; j++) { int v = _biomeMap.data[j * plane + idx]; if (v > bv) { bv = v; best = j; } }
            int has = 1 << best;
            if (_condBiomeLimit != 0 && (has & _condBiomeLimit) == 0) return false;
            if ((has & _condBiomeBlock) != 0) return false;
        }
        if ((_condTopoLimit | _condTopoBlock) != 0 && _topo != null && _topoRes >= 2)
        {
            int v = _topo[CondTexel(wx, wz, _topoRes, _heightSize)];
            if (_condTopoLimit != 0 && (v & _condTopoLimit) == 0) return false;
            if ((v & _condTopoBlock) != 0) return false;
        }
        return true;
    }

    // Predicate for every texel of a res² map of the given world size (parallel).
    bool[] CondMaskGrid(int res, float size)
    {
        var m = new bool[res * res];
        float mps = size / res, h = size * 0.5f;
        System.Threading.Tasks.Parallel.For(0, res, row =>
        {
            float wz = row * mps - h;
            for (int col = 0; col < res; col++) m[row * res + col] = CondPassWorld(col * mps - h, wz);
        });
        return m;
    }

    // Splat / biome TargetPaint on one texel (same weight model as PaintSplatAt / PaintBiomeAt).
    static void WeightPaintTexel(byte[] data, int plane, int baseIdx, int chans, int layer, float fall, float cap)
    {
        System.Span<float> w = stackalloc float[8];
        float sum = 0f;
        for (int j = 0; j < chans; j++) { w[j] = data[j * plane + baseIdx] / 255f; sum += w[j]; }
        float target = w[layer];
        float newT = System.Math.Min(cap, target + fall);
        float dlt = newT - target;
        if (dlt <= 1e-5f) return;
        float otherSum = sum - target;
        for (int j = 0; j < chans; j++)
        {
            if (j == layer) { w[j] = newT; continue; }
            if (otherSum > 1e-5f) w[j] -= dlt * (w[j] / otherSum);
            if (w[j] < 0f) w[j] = 0f;
        }
        for (int j = 0; j < chans; j++) data[j * plane + baseIdx] = (byte)System.Math.Clamp(System.MathF.Round(w[j] * 255f), 0f, 255f);
    }

    (int[] grid, int res, int kind, int li) ActiveTopoGrid()
    {
        if (_paintLayerType == 4 && _activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count)
        {
            var L = _customTopo[_activeCustomTopo];
            if (L.grid != null && L.res >= 2) return (L.grid, L.res, 4, _activeCustomTopo);
        }
        if (_paintLayerType == 4) return (null, 0, 4, -1);
        return (_topo, _topoRes, 3, -1);
    }

    // ---- whole-map conditional paint / erase on the current layer (one undo step); returns texels changed ----
    public int CondApplyWholeMap(bool erase)
    {
        int type = _paintLayerType;
        float cap = _capOpacity ? _paintOpacity : 1f, fall = _paintOpacity;
        switch (type)
        {
            case 0:
            {
                if (_splat == null || _splatRes < 2) return 0;
                int sr = _splatRes, plane = sr * sr, layer = System.Math.Clamp(_paintLayer, 0, 7);
                var mask = CondMaskGrid(sr, _splatSize);
                var before = (byte[])_splat.Clone();
                var data = _splat;
                System.Threading.Tasks.Parallel.For(0, sr, row => { for (int col = 0; col < sr; col++) { int i = row * sr + col; if (mask[i]) WeightPaintTexel(data, plane, i, 8, layer, fall, cap); } });
                return PushBulk(BulkPaintOp.Create(this, 0, -1, "conditional splat paint", before, _splat, sr));
            }
            case 1:
            {
                if (_biomeMap?.data == null || _biomeRes < 2) return 0;
                int br = _biomeRes, plane = br * br, chans = _biomeChannels, layer = System.Math.Clamp(_paintLayer, 0, chans - 1);
                var mask = CondMaskGrid(br, _heightSize);
                var data = _biomeMap.data; var before = (byte[])data.Clone();
                System.Threading.Tasks.Parallel.For(0, br, row => { for (int col = 0; col < br; col++) { int i = row * br + col; if (mask[i]) WeightPaintTexel(data, plane, i, chans, layer, fall, cap); } });
                return PushBulk(BulkPaintOp.Create(this, 1, -1, "conditional biome paint", before, data, br));
            }
            case 2:
            {
                if (_alphaMap?.data == null || _alphaRes < 2) return 0;
                int ar = _alphaRes; var mask = CondMaskGrid(ar, _heightSize);
                var data = _alphaMap.data; var before = (byte[])data.Clone();
                byte v = erase ? (byte)255 : (byte)0;
                for (int i = 0; i < ar * ar; i++) if (mask[i]) data[i] = v;
                return PushBulk(BulkPaintOp.Create(this, 2, -1, erase ? "conditional alpha erase" : "conditional alpha paint", before, data, ar));
            }
            default:
            {
                var (g, res, kind, li) = ActiveTopoGrid();
                if (g == null || res < 2) return 0;
                var mask = CondMaskGrid(res, _heightSize);
                var before = (int[])g.Clone();
                bool clearOthers = _clearOtherTopo && !erase;
                int bit = 1 << System.Math.Min(_paintLayer, 30);
                for (int i = 0; i < g.Length; i++) if (mask[i]) g[i] = erase ? g[i] & ~bit : clearOthers ? bit : g[i] | bit;
                if (kind == 3) SyncTopoBlob();
                return PushBulk(BulkPaintOp.Create(this, kind, li, erase ? "conditional topology erase" : "conditional topology paint", before, g, res));
            }
        }
    }

    // ---- topology layer ops on one bit: 0 Clear, 1 Fill, 2 Invert, 3 Copy to dstBit ----
    static readonly string[] TopoOpNames = { "clear", "fill", "invert", "copy" };
    public int TopoLayerOp(int op, int bitIdx, int dstBitIdx = -1)
    {
        var (g, res, kind, li) = ActiveTopoGrid();
        if (g == null || res < 2) return 0;
        int bit = 1 << System.Math.Clamp(bitIdx, 0, 30);
        int dst = dstBitIdx >= 0 ? 1 << System.Math.Clamp(dstBitIdx, 0, 30) : 0;
        if (op == 3 && (dst == 0 || dst == bit)) return 0;
        var before = (int[])g.Clone();
        System.Threading.Tasks.Parallel.For(0, res, row =>
        {
            for (int i = row * res, e = i + res; i < e; i++)
            {
                int v = g[i];
                g[i] = op switch
                {
                    0 => v & ~bit,
                    1 => v | bit,
                    2 => v ^ bit,
                    _ => (v & bit) != 0 ? v | dst : v & ~dst,
                };
            }
        });
        if (kind == 3) SyncTopoBlob();
        var names = PaintChannelNames(kind == 4 ? 4 : 3);
        string nm(int b) => b >= 0 && b < names.Length ? names[b] : b.ToString();
        string lbl = op == 3 ? $"topology copy {nm(bitIdx)} → {nm(dstBitIdx)}" : $"topology {TopoOpNames[System.Math.Clamp(op, 0, 2)]} {nm(bitIdx)}";
        return PushBulk(BulkPaintOp.Create(this, kind, li, lbl, before, g, res));
    }

    void SyncTopoBlob()
    {
        if (_topo != null && _topoMap?.data != null && _topoMap.data.Length == _topo.Length * 4)
            System.Buffer.BlockCopy(_topo, 0, _topoMap.data, 0, _topoMap.data.Length);
    }

    // ---- whole-map Replace Layer: type 0 splat / 1 biome; move all of src's weight into dst ----
    public int ReplaceLayerWholeMap(int type, int src, int dst)
    {
        byte[] data; int res, chans;
        if (type == 1) { data = _biomeMap?.data; res = _biomeRes; chans = _biomeChannels; }
        else { data = _splat; res = _splatRes; chans = 8; type = 0; }
        if (data == null || res < 2) return 0;
        src = System.Math.Clamp(src, 0, chans - 1); dst = System.Math.Clamp(dst, 0, chans - 1);
        if (src == dst) return 0;
        int plane = res * res, so = src * plane, dof = dst * plane;
        var before = (byte[])data.Clone();
        System.Threading.Tasks.Parallel.For(0, res, row =>
        {
            for (int i = row * res, e = i + res; i < e; i++)
            {
                int s = data[so + i];
                if (s == 0) continue;
                data[dof + i] = (byte)System.Math.Min(255, data[dof + i] + s);
                data[so + i] = 0;
            }
        });
        var names = PaintChannelNames(type);
        return PushBulk(BulkPaintOp.Create(this, type, -1, $"replace layer {names[src]} → {names[dst]}", before, data, res));
    }

    int PushBulk(BulkPaintOp op)
    {
        if (op == null) { GD.Print("[painttools] nothing changed"); return 0; }
        Push(op);
        op.Refresh();
        GD.Print($"[painttools] {op.Label}: {op.Count} value(s) changed");
        return op.Count;
    }

    // Whole-map edit of one layer array: sparse diff, or full before/after snapshots when most values changed.
    // kind: 0 splat, 1 biome, 2 alpha (byte maps), 3 topology, 4 custom topology li (int32 bitmasks).
    sealed class BulkPaintOp : IUndoable
    {
        readonly Main m; readonly int kind, li, res; readonly string lbl;
        int[] idx; byte[] ob, nb; int[] oi, ni;
        int c0 = int.MaxValue, c1 = int.MinValue, r0 = int.MaxValue, r1 = int.MinValue;
        public int Count { get; private set; }
        public string Label => lbl;
        BulkPaintOp(Main m, int kind, int li, string lbl, int res) { this.m = m; this.kind = kind; this.li = li; this.lbl = lbl; this.res = res; }

        void Grow(int i) { int b = i % (res * res), r = b / res, c = b % res; if (c < c0) c0 = c; if (c > c1) c1 = c; if (r < r0) r0 = r; if (r > r1) r1 = r; }

        public static BulkPaintOp Create(Main m, int kind, int li, string lbl, byte[] before, byte[] after, int res)
        {
            int n = 0; var op = new BulkPaintOp(m, kind, li, lbl, res);
            for (int i = 0; i < before.Length; i++) if (before[i] != after[i]) { n++; op.Grow(i); }
            if (n == 0) return null;
            op.Count = n;
            if ((long)n * 6 > (long)before.Length * 2) { op.ob = before; op.nb = (byte[])after.Clone(); return op; }
            op.idx = new int[n]; op.ob = new byte[n]; op.nb = new byte[n];
            for (int i = 0, k = 0; i < before.Length; i++) if (before[i] != after[i]) { op.idx[k] = i; op.ob[k] = before[i]; op.nb[k] = after[i]; k++; }
            return op;
        }

        public static BulkPaintOp Create(Main m, int kind, int li, string lbl, int[] before, int[] after, int res)
        {
            int n = 0; var op = new BulkPaintOp(m, kind, li, lbl, res);
            for (int i = 0; i < before.Length; i++) if (before[i] != after[i]) { n++; op.Grow(i); }
            if (n == 0) return null;
            op.Count = n;
            if ((long)n * 12 > (long)before.Length * 8) { op.oi = before; op.ni = (int[])after.Clone(); return op; }
            op.idx = new int[n]; op.oi = new int[n]; op.ni = new int[n];
            for (int i = 0, k = 0; i < before.Length; i++) if (before[i] != after[i]) { op.idx[k] = i; op.oi[k] = before[i]; op.ni[k] = after[i]; k++; }
            return op;
        }

        byte[] ByteTarget() => kind switch { 0 => m._splat, 1 => m._biomeMap?.data, 2 => m._alphaMap?.data, _ => null };
        int[] IntTarget() => kind == 3 ? m._topo : (li >= 0 && li < m._customTopo.Count ? m._customTopo[li].grid : null);

        void Apply(bool redo)
        {
            if (kind <= 2)
            {
                var t = ByteTarget(); var src = redo ? nb : ob;
                if (t == null) return;
                if (idx == null) { if (t.Length == src.Length) System.Buffer.BlockCopy(src, 0, t, 0, t.Length); }
                else for (int k = 0; k < idx.Length; k++) if (idx[k] < t.Length) t[idx[k]] = src[k];
            }
            else
            {
                var t = IntTarget(); var src = redo ? ni : oi;
                if (t == null) return;
                if (idx == null) { if (t.Length == src.Length) System.Array.Copy(src, t, t.Length); }
                else for (int k = 0; k < idx.Length; k++) if (idx[k] < t.Length) t[idx[k]] = src[k];
                if (kind == 3) m.SyncTopoBlob();
            }
            Refresh();
        }

        public void Refresh()
        {
            if (Count == 0) return;
            switch (kind)
            {
                case 0:
                {
                    int num = m._heightRes - 1, sc = Step * Chunk;
                    if (m._chunks != null && num > 0)
                    {
                        int jmin = System.Math.Clamp(c0 * num / res / sc, 0, m._chunksX - 1), jmax = System.Math.Clamp(c1 * num / res / sc, 0, m._chunksX - 1);
                        int imin = System.Math.Clamp(r0 * num / res / sc, 0, m._chunksX - 1), imax = System.Math.Clamp(r1 * num / res / sc, 0, m._chunksX - 1);
                        m.PaintedChunks(imin, imax, jmin, jmax);
                    }
                    float mps = m._splatSize / (float)res, h0 = m._splatSize * 0.5f;
                    m.RebakeAlbedoRect(-h0 + c0 * mps, -h0 + (c1 + 1) * mps, -h0 + r0 * mps, -h0 + (r1 + 1) * mps, 1);
                    break;
                }
                case 1:
                case 2:
                {
                    float mps = m._heightSize / (float)res, h0 = m._heightSize * 0.5f;
                    m.RebakeAlbedoRect(-h0 + c0 * mps, -h0 + (c1 + 1) * mps, -h0 + r0 * mps, -h0 + (r1 + 1) * mps, kind == 1 ? 2 : 4);
                    break;
                }
                case 3: m.BuildWaterMeshSoon(); break;   // ocean mask follows topology
                default: m._customTopoDirty = true; break;
            }
            if (m._layerViewOn && m._layerViewMode == kind + 1) m.SetLayerView(m._layerViewMode);   // refresh the false-colour overlay
        }

        public void DoUndo() => Apply(false);
        public void DoRedo() => Apply(true);
    }

    // ---- Terrain Painter section ----
    VBoxContainer Fold(VBoxContainer parent, string title, bool open)
    {
        var btn = new Button { Text = (open ? "▾ " : "▸ ") + title, Flat = true, Alignment = HorizontalAlignment.Left, FocusMode = Control.FocusModeEnum.None };
        btn.AddThemeColorOverride("font_color", new Color(0.75f, 0.85f, 1f));
        var body = new VBoxContainer { Visible = open };
        btn.Pressed += () =>
        {
            body.Visible = !body.Visible;
            btn.Text = (body.Visible ? "▾ " : "▸ ") + title;
            if (_tpPanel != null) _tpPanel.CallDeferred(Control.MethodName.ResetSize);
        };
        parent.AddChild(btn); parent.AddChild(body);
        return body;
    }

    static readonly Color CondLimitTint = new(0.55f, 1f, 0.55f), CondBlockTint = new(1f, 0.5f, 0.5f);
    int CondState(int cat, int bit)
    {
        int lim = cat switch { 0 => _condSplatLimit, 1 => _condBiomeLimit, _ => _condTopoLimit };
        int blk = cat switch { 0 => _condSplatBlock, 1 => _condBiomeBlock, _ => _condTopoBlock };
        return (lim & (1 << bit)) != 0 ? 1 : (blk & (1 << bit)) != 0 ? 2 : 0;
    }
    void SetCondState(int cat, int bit, int st)
    {
        int b = 1 << bit;
        static void Set(ref int lim, ref int blk, int b, int st) { lim &= ~b; blk &= ~b; if (st == 1) lim |= b; else if (st == 2) blk |= b; }
        if (cat == 0) Set(ref _condSplatLimit, ref _condSplatBlock, b, st);
        else if (cat == 1) Set(ref _condBiomeLimit, ref _condBiomeBlock, b, st);
        else Set(ref _condTopoLimit, ref _condTopoBlock, b, st);
        _condCache = null;
    }
    void RefreshCondButtons()
    {
        foreach (var (b, cat, bit, name) in _painterExtrasCondBtns)
        {
            int st = CondState(cat, bit);
            b.Text = (st == 1 ? "+ " : st == 2 ? "− " : "") + name;
            b.Modulate = st == 1 ? CondLimitTint : st == 2 ? CondBlockTint : Colors.White;
        }
    }

    void CondGrid(VBoxContainer parent, int cat, string[] names, int cols)
    {
        var grid = new GridContainer { Columns = cols };
        for (int i = 0; i < names.Length && i < 31; i++)
        {
            int bit = i;
            var b = new Button { Text = names[i], ClipText = true, CustomMinimumSize = new Vector2(70, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None,
                TooltipText = $"{names[i]}: click to cycle  ignore → limit to (+) → block on (−)" };
            b.AddThemeFontSizeOverride("font_size", 11);
            b.Pressed += () => { SetCondState(cat, bit, (CondState(cat, bit) + 1) % 3); RefreshCondButtons(); };
            grid.AddChild(b); _painterExtrasCondBtns.Add((b, cat, bit, names[i]));
        }
        parent.AddChild(grid);
    }

    SpinBox SmallSpin(double min, double max, double step, double val, System.Action<double> set, string suffix = "")
    {
        var s = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = val, Suffix = suffix, CustomMinimumSize = new Vector2(84, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        s.ValueChanged += v => { set(v); _condCache = null; };
        return s;
    }

    void BuildPaintTools2Section(VBoxContainer box)
    {
        _painterExtrasCondBtns.Clear();
        var outer = Fold(box, "Conditions & Layer Ops", false);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(320, 300), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(body); outer.AddChild(scroll);
        _painterExtrasBody = body;

        body.AddChild(Header("CONDITIONS (Cond. Paint / Erase tools)"));
        var hr = new HBoxContainer();
        var hOn = new CheckBox { Text = "Height", ButtonPressed = _condHeightOn, CustomMinimumSize = new Vector2(72, 0), TooltipText = "Only texels whose terrain height (m) is within the range" };
        hOn.Toggled += on => { _condHeightOn = on; _condCache = null; };
        hr.AddChild(hOn);
        hr.AddChild(SmallSpin(-1000, 2000, 0.5, _condHMin, v => _condHMin = (float)v, " m"));
        hr.AddChild(SmallSpin(-1000, 2000, 0.5, _condHMax, v => _condHMax = (float)v, " m"));
        body.AddChild(hr);
        var sr = new HBoxContainer();
        var sOn = new CheckBox { Text = "Slope", ButtonPressed = _condSlopeOn, CustomMinimumSize = new Vector2(72, 0), TooltipText = "Only texels whose terrain slope (degrees) is within the range" };
        sOn.Toggled += on => { _condSlopeOn = on; _condCache = null; };
        sr.AddChild(sOn);
        sr.AddChild(SmallSpin(0, 90, 0.5, _condSMin, v => _condSMin = (float)v, " °"));
        sr.AddChild(SmallSpin(0, 90, 0.5, _condSMax, v => _condSMax = (float)v, " °"));
        body.AddChild(sr);
        var tr = new HBoxContainer();
        tr.AddChild(new Label { Text = "Splat present above", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        tr.AddChild(SmallSpin(0, 0.99, 0.01, _condSplatThr, v => _condSplatThr = (float)v));
        body.AddChild(tr);
        CondGrid(Fold(body, "Splat layers", false), 0, SplatLayerNames, 4);
        CondGrid(Fold(body, "Biomes (dominant)", false), 1, BiomeLayerNames, 3);
        CondGrid(Fold(body, "Topology", false), 2, TopologyLayerNames, 3);
        var cr = new HBoxContainer();
        var clr = new Button { Text = "Clear Conditions", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        clr.Pressed += () =>
        {
            _condSplatLimit = _condSplatBlock = _condBiomeLimit = _condBiomeBlock = _condTopoLimit = _condTopoBlock = 0;
            _condHeightOn = _condSlopeOn = false; hOn.ButtonPressed = false; sOn.ButtonPressed = false; _condCache = null;
            RefreshCondButtons();
        };
        _painterExtrasApply = new Button { Text = "Apply to Whole Map", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Run the conditional paint (or erase, with Cond. Erase) over every texel of this layer. One undo step." };
        _painterExtrasApply.Pressed += () =>
        {
            int n = CondApplyWholeMap(_paintTool == 5);
            _painterExtrasStatus.Text = n > 0 ? $"Whole map: {n:N0} value(s) changed." : "Whole map: nothing matched the conditions.";
        };
        cr.AddChild(clr); cr.AddChild(_painterExtrasApply);
        body.AddChild(cr);

        _painterExtrasTopoBox = new VBoxContainer();
        _painterExtrasTopoBox.AddChild(Header("TOPOLOGY LAYER (chosen channel)"));
        var tb = new HBoxContainer();
        foreach (var (txt, op) in new[] { ("Clear", 0), ("Fill", 1), ("Invert", 2) })
        {
            int k = op;
            var b = new Button { Text = txt, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = $"{txt} the chosen topology bit over the whole map (one undo step)" };
            b.Pressed += () => { int n = TopoLayerOp(k, _paintLayer); _painterExtrasStatus.Text = $"Topology {txt.ToLowerInvariant()}: {n:N0} texel(s) changed."; };
            tb.AddChild(b);
        }
        _painterExtrasTopoBox.AddChild(tb);
        var cp = new HBoxContainer();
        cp.AddChild(new Label { Text = "Copy to" });
        _painterExtrasCopyTo = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        cp.AddChild(_painterExtrasCopyTo);
        var cpb = new Button { Text = "Copy", TooltipText = "Overwrite the target bit with the chosen bit (one undo step)" };
        cpb.Pressed += () => { int n = TopoLayerOp(3, _paintLayer, _painterExtrasCopyTo.Selected); _painterExtrasStatus.Text = $"Topology copy: {n:N0} texel(s) changed."; };
        cp.AddChild(cpb);
        _painterExtrasTopoBox.AddChild(cp);
        body.AddChild(_painterExtrasTopoBox);

        _painterExtrasReplBox = new VBoxContainer();
        _painterExtrasReplBox.AddChild(Header("REPLACE LAYER (whole map)"));
        var rr = new HBoxContainer();
        _painterExtrasReplFrom = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _painterExtrasReplTo = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rr.AddChild(_painterExtrasReplFrom); rr.AddChild(new Label { Text = "→" }); rr.AddChild(_painterExtrasReplTo);
        var rb = new Button { Text = "Replace", TooltipText = "Move all of the first layer's weight into the second, everywhere (one undo step)" };
        rb.Pressed += () => { int n = ReplaceLayerWholeMap(_paintLayerType, _painterExtrasReplFrom.Selected, _painterExtrasReplTo.Selected); _painterExtrasStatus.Text = $"Replace layer: {n:N0} value(s) changed."; };
        rr.AddChild(rb);
        _painterExtrasReplBox.AddChild(rr);
        body.AddChild(_painterExtrasReplBox);

        _painterExtrasStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        _painterExtrasStatus.AddThemeColorOverride("font_color", new Color(0.8f, 0.82f, 0.86f));
        body.AddChild(_painterExtrasStatus);
        RefreshCondButtons();
        _painterExtrasReplType = _painterExtrasCopyType = -1;
    }

    // Called from SyncTerrainPanels: show the op groups that fit the current layer type, refill the dropdowns.
    void SyncPaintTools2()
    {
        if (_painterExtrasBody == null) return;
        int t = _paintLayerType;
        _painterExtrasTopoBox.Visible = t == 3 || t == 4;
        _painterExtrasReplBox.Visible = t == 0 || t == 1;
        _painterExtrasApply.Text = _paintTool == 5 ? "Erase on Whole Map" : "Apply to Whole Map";
        if (_painterExtrasReplBox.Visible && _painterExtrasReplType != t)
        {
            _painterExtrasReplType = t;
            var names = PaintChannelNames(t);
            int n = t == 1 ? System.Math.Min(names.Length, _biomeChannels) : names.Length;
            _painterExtrasReplFrom.Clear(); _painterExtrasReplTo.Clear();
            for (int i = 0; i < n; i++) { _painterExtrasReplFrom.AddItem(names[i]); _painterExtrasReplTo.AddItem(names[i]); }
            _painterExtrasReplFrom.Selected = 0; _painterExtrasReplTo.Selected = n > 1 ? 1 : 0;
        }
        if (_painterExtrasTopoBox.Visible)
        {
            int key = t * 1000 + (t == 4 ? _activeCustomTopo : 0);
            if (_painterExtrasCopyType != key)
            {
                _painterExtrasCopyType = key;
                int sel = _painterExtrasCopyTo.Selected;
                _painterExtrasCopyTo.Clear();
                foreach (var nm in PaintChannelNames(t).Take(31)) _painterExtrasCopyTo.AddItem(nm);
                _painterExtrasCopyTo.Selected = System.Math.Clamp(sel, 0, _painterExtrasCopyTo.ItemCount - 1);
            }
        }
    }

}
