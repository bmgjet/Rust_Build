using Godot;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Fast big brushes.
//   • Smooth / Sharpen / Erode / RidgeErode averaged a (r/2)² window per texel → O(r⁴) per dab (brush 500 on a 2 km map: 30 s).
//     Now the window mean is a separable running box sum (horizontal per row, vertical per column block, both threaded) → O(r²),
//     read from the heights before the dab and written back in one pass (no in-place feedback between rows).
//   • Strokes recorded every touched texel in a Dictionary (millions of inserts per frame for big brushes). Now a stroke keeps a
//     snapshot of the area it touched (grown rect by rect, copied once); the commit diffs it against the live data and builds the
//     same SculptOp / PaintOp undo records from the changed texels only.
public partial class Main
{
    // Stroke snapshot of one terrain array (planes × res²): Capture() copies each part of the stroke's bounding rect once, before
    // the first write there; the snapshot belongs to one stroke (Owner = that stroke's touched-dictionary object). Only the rect
    // (with some room to grow) is held, and let go with the stroke: copies the size of the whole map stayed in memory.
    sealed class StrokeSnap<T> where T : unmanaged
    {
        public object Owner; public bool On; public int R0, R1, C0, C1, Res, Planes, Length;   // Length = of the array it was taken from
        T[] _s; int _r, _c, _h, _w;   // the block held: rows _r.., columns _c.., _h × _w
        public void Reset() { On = false; Owner = null; if (_s != null && (long)_s.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>() > 4 << 20) _s = null; }
        public T this[int k] { get { int p = k / (Res * Res), q = k - p * Res * Res, r = q / Res; return _s[(p * _h + r - _r) * _w + (q - r * Res) - _c]; } }
        public System.ReadOnlySpan<T> Row(int plane, int row, int c0, int n) => new(_s, (plane * _h + row - _r) * _w + c0 - _c, n);
        public void Capture(T[] live, int res, int planes, object owner, int r0, int r1, int c0, int c1)
        {
            r0 = System.Math.Max(0, r0); c0 = System.Math.Max(0, c0); r1 = System.Math.Min(res - 1, r1); c1 = System.Math.Min(res - 1, c1);
            if (r0 > r1 || c0 > c1 || live == null) return;
            if (!ReferenceEquals(owner, Owner) || Length != live.Length || Res != res) { Owner = owner; On = false; Res = res; Planes = planes; Length = live.Length; }
            int o0 = R0, o1 = R1, p0 = C0, p1 = C1; bool had = On;
            int n0 = had ? System.Math.Min(o0, r0) : r0, n1 = had ? System.Math.Max(o1, r1) : r1, m0 = had ? System.Math.Min(p0, c0) : c0, m1 = had ? System.Math.Max(p1, c1) : c1;
            if (had && n0 == o0 && n1 == o1 && m0 == p0 && m1 == p1) return;
            int plane = res * res, pl = planes;
            if (!had || n0 < _r || n1 >= _r + _h || m0 < _c || m1 >= _c + _w)
            {
                // half as much again on every side: a long stroke moves its block a few times, not every frame
                int gr = 32 + (n1 - n0) / 2, gc = 32 + (m1 - m0) / 2;
                int a0 = System.Math.Max(0, n0 - gr), a1 = System.Math.Min(res - 1, n1 + gr), b0 = System.Math.Max(0, m0 - gc), b1 = System.Math.Min(res - 1, m1 + gc);
                int h = a1 - a0 + 1, w = b1 - b0 + 1, need = pl * h * w;
                var old = _s; int or = _r, oc = _c, oh = _h, ow = _w;
                var s = had || old == null || old.Length < need ? System.GC.AllocateUninitializedArray<T>(need) : old;
                if (had) Parallel.For(o0, o1 + 1, row => { for (int p = 0; p < pl; p++) System.Array.Copy(old, (p * oh + row - or) * ow + p0 - oc, s, (p * h + row - a0) * w + p0 - b0, p1 - p0 + 1); });
                _s = s; _r = a0; _c = b0; _h = h; _w = w;
            }
            var snap = _s; int br = _r, bc = _c, bh = _h, bw = _w;
            Parallel.For(n0, n1 + 1, row =>
            {
                bool inOld = had && row >= o0 && row <= o1;
                for (int p = 0; p < pl; p++)
                {
                    int off = p * plane + row * res, to = (p * bh + row - br) * bw - bc;
                    void Seg(int a, int b) { if (b >= a) System.Array.Copy(live, off + a, snap, to + a, b - a + 1); }
                    if (!inOld) Seg(m0, m1);
                    else { Seg(m0, p0 - 1); Seg(p1 + 1, m1); }
                }
            });
            R0 = n0; R1 = n1; C0 = m0; C1 = m1; On = true;
        }
    }
    readonly StrokeSnap<short> _stkH = new();
    readonly StrokeSnap<byte> _stkSplat = new();
    int[] _kHs; float[] _kAvg; short[] _kOut;   // kernel work buffers (grow only)
    static T[] KBuf<T>(ref T[] b, int n) { if (b == null || b.Length < n) b = new T[n]; return b; }

    void StkCaptureHeight(int i0, int i1, int j0, int j1) => _stkH.Capture(_heightRaw, _heightRes, 1, _sculptTouched, i0, i1, j0, j1);
    void StkCaptureSplat(int r0, int r1, int c0, int c1) => _stkSplat.Capture(_splat, _splatRes, 8, _paintTouched, r0, r1, c0, c1);

    // Changed texels of a snapshot rect (all planes) → absolute indices + old values; also the row/col span that changed.
    static int StkDiff<T>(StrokeSnap<T> st, T[] live, out int[] idx, out T[] olds, out T[] news, out int minr, out int maxr, out int minc, out int maxc) where T : unmanaged, System.IEquatable<T>
    {
        int res = st.Res, plane = res * res, rows = st.R1 - st.R0 + 1, pl = st.Planes, c0 = st.C0, c1 = st.C1, r0 = st.R0;
        int cw = c1 - c0 + 1;
        var cnt = new int[rows * pl]; var rmin = new int[rows]; var rmax = new int[rows];
        Parallel.For(0, rows, k =>
        {
            int lo = int.MaxValue, hi = -1;
            for (int p = 0; p < pl; p++)
            {
                var old = st.Row(p, r0 + k, c0, cw); var now = new System.ReadOnlySpan<T>(live, p * plane + (r0 + k) * res + c0, cw); int c = 0;
                if (!old.SequenceEqual(now)) for (int x = 0; x < cw; x++) if (!old[x].Equals(now[x])) { c++; int col = c0 + x; if (col < lo) lo = col; if (col > hi) hi = col; }
                cnt[p * rows + k] = c;
            }
            rmin[k] = lo; rmax[k] = hi;
        });
        var start = new int[cnt.Length]; int total = 0;
        for (int q = 0; q < cnt.Length; q++) { start[q] = total; total += cnt[q]; }
        minr = int.MaxValue; maxr = -1; minc = int.MaxValue; maxc = -1;
        for (int k = 0; k < rows; k++) if (rmax[k] >= 0) { minr = System.Math.Min(minr, r0 + k); maxr = r0 + k; minc = System.Math.Min(minc, rmin[k]); maxc = System.Math.Max(maxc, rmax[k]); }
        var I = new int[total]; var O = new T[total]; var N = new T[total];
        Parallel.For(0, rows, k =>
        {
            for (int p = 0; p < pl; p++)
            {
                if (cnt[p * rows + k] == 0) continue;
                int off = p * plane + (r0 + k) * res + c0, w = start[p * rows + k]; var old = st.Row(p, r0 + k, c0, cw); var now = new System.ReadOnlySpan<T>(live, off, cw);
                for (int x = 0; x < cw; x++) if (!old[x].Equals(now[x])) { I[w] = off + x; O[w] = old[x]; N[w] = now[x]; w++; }
            }
        });
        idx = I; olds = O; news = N;
        return total;
    }

    // CommitSculpt hook: true when this stroke was recorded by the height snapshot (undo op pushed here).
    bool StkCommitSculpt()
    {
        var st = _stkH;
        if (!st.On) return false;
        if (_sculptTouched == null || !ReferenceEquals(st.Owner, _sculptTouched) || st.Length != _heightRaw.Length) { st.Reset(); return false; }
        int res = _heightRes; var live = _heightRaw; var snap = st;
        if (_sculptTouched.Count > 0)   // another writer used the dictionary in this stroke: hand the snapshot's texels to it
        {
            for (int i = st.R0; i <= st.R1; i++) for (int j = st.C0; j <= st.C1; j++) { int k = i * res + j; if (snap[k] != live[k]) _sculptTouched.TryAdd(k, snap[k]); }
            st.Reset(); return false;
        }
        int n = StkDiff(st, live, out var idxs, out var olds, out var news, out int mini, out int maxi, out int minj, out int maxj);
        st.Reset();
        if (n == 0) { _sculptTouched = null; return true; }
        int sc = Step * Chunk;
        int jmin = System.Math.Clamp(minj / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxj / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(mini / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxi / sc, 0, _chunksX - 1);
        Inst[] movedArr = null; float[] oldYs = null, newYs = null;
        if (_autoAdjustPrefab)   // same rule as CommitSculpt: prefabs on a sculpted texel ride its height change
        {
            float mPerSample = _heightSize / (float)(res - 1);
            var mv = new System.Collections.Generic.List<Inst>(); var oy = new System.Collections.Generic.List<float>(); var ny = new System.Collections.Generic.List<float>();
            foreach (var ins in instances)
            {
                if (ins.Deleted || ins.Node == null) continue;
                var p = ins.Node.GlobalPosition;
                int ci = (int)System.Math.Round((p.Z + _heightSize * 0.5f) / mPerSample), cj = (int)System.Math.Round((p.X + _heightSize * 0.5f) / mPerSample);
                if (ci < mini || ci > maxi || cj < minj || cj > maxj) continue;
                int k = ci * res + cj;
                float d = (live[k] - snap[k]) / 32766f * MaxH;
                if (System.Math.Abs(d) < 1e-4f) continue;
                mv.Add(ins); oy.Add(p.Y); ny.Add(p.Y + d);
                ins.Node.GlobalPosition = new Vector3(p.X, p.Y + d, p.Z);
                ins.Modified = true;
            }
            if (mv.Count > 0) { movedArr = mv.ToArray(); oldYs = oy.ToArray(); newYs = ny.ToArray(); if (_selected != null) Select(_selected); }
        }
        Push(new SculptOp(this, idxs, olds, news, imin, imax, jmin, jmax, movedArr, oldYs, newYs));
        { float mpsM = _heightSize / (float)(res - 1), hh = _heightSize * 0.5f; UpdateMinimapWorldRect(-hh + minj * mpsM, -hh + maxj * mpsM, -hh + mini * mpsM, -hh + maxi * mpsM); }
        _sculptTouched = null;
        return true;
    }

    // CommitSplatPaint hook: true when this stroke was recorded by the splat snapshot.
    bool StkCommitSplat()
    {
        var st = _stkSplat;
        if (!st.On) return false;
        if (_paintTouched == null || !ReferenceEquals(st.Owner, _paintTouched) || _splat == null || st.Length != _splat.Length) { st.Reset(); return false; }
        int sr = _splatRes, plane = sr * sr; var live = _splat; var snap = st;
        if (_paintTouched.Count > 0)
        {
            for (int p = 0; p < 8; p++) for (int i = st.R0; i <= st.R1; i++) for (int j = st.C0; j <= st.C1; j++) { int k = p * plane + i * sr + j; if (snap[k] != live[k]) _paintTouched.TryAdd(k, snap[k]); }
            st.Reset(); return false;
        }
        int n = StkDiff(st, live, out var idxs, out var olds, out var news, out int minr, out int maxr, out int minc, out int maxc);
        st.Reset();
        _paintTouched = null;
        if (n == 0) return true;
        int num = _heightRes - 1, sc = Step * Chunk;   // as CommitSplatPaint: splat texel → full-res height index → chunk
        int jmin = System.Math.Clamp(minc * num / sr / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxc * num / sr / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(minr * num / sr / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxr * num / sr / sc, 0, _chunksX - 1);
        Push(new PaintOp(this, idxs, olds, news, imin, imax, jmin, jmax));
        if (_realTerrainTex)
        {
            float mpsS = _splatSize / (float)sr, h0 = _heightSize * 0.5f;
            RebakeAlbedoRect(-h0 + minc * mpsS, -h0 + (maxc + 1) * mpsS, -h0 + minr * mpsS, -h0 + (maxr + 1) * mpsS, 1);
        }
        return true;
    }

    // Biome / alpha (MapData byte planes) and topology (int bitmask) strokes: same snapshot scheme.
    readonly StrokeSnap<byte> _stkPlane = new();
    readonly StrokeSnap<int> _stkTopo = new();
    void StkCapturePlane(byte[] data, int res, int planes, int r0, int r1, int c0, int c1) => _stkPlane.Capture(data, res, planes, _paintTouched, r0, r1, c0, c1);
    void StkCaptureTopo(int r0, int r1, int c0, int c1) => _stkTopo.Capture(_topo, _topoRes, 1, _topoTouched, r0, r1, c0, c1);

    // CommitPlanePaint hook (biome / alpha).
    bool StkCommitPlane(System.Collections.Generic.Dictionary<int, byte> touched, MapData md, int res, string label)
    {
        var st = _stkPlane;
        if (!st.On) return false;
        if (touched == null || md?.data == null || !ReferenceEquals(st.Owner, touched) || st.Length != md.data.Length || st.Res != res) { st.Reset(); return false; }
        var live = md.data; var snap = st; int plane = res * res;
        if (touched.Count > 0)
        {
            for (int p = 0; p < st.Planes; p++) for (int i = st.R0; i <= st.R1; i++) for (int j = st.C0; j <= st.C1; j++) { int k = p * plane + i * res + j; if (snap[k] != live[k]) touched.TryAdd(k, snap[k]); }
            st.Reset(); return false;
        }
        int n = StkDiff(st, live, out var idxs, out var olds, out var news, out int minr, out int maxr, out int minc, out int maxc);
        st.Reset();
        _paintTouched = null;
        if (n == 0) return true;
        Push(new PlanePaintOp(this, md, label, idxs, olds, news, res));
        if ((md == _alphaMap || md == _biomeMap) && res >= 2 && (_terrainSplatMat != null || (_realTerrainTex && _albedoTex != null)))   // as CommitPlanePaint: holes show live
        {
            float amps = _heightSize / (float)res, h0 = _heightSize * 0.5f;
            RebakeAlbedoRect(-h0 + minc * amps, -h0 + (maxc + 1) * amps, -h0 + minr * amps, -h0 + (maxr + 1) * amps, md == _alphaMap ? 4 : 2);
        }
        return true;
    }

    // CommitTopoPaint hook.
    bool StkCommitTopo()
    {
        var st = _stkTopo;
        if (!st.On) return false;
        if (_topoTouched == null || _topo == null || !ReferenceEquals(st.Owner, _topoTouched) || st.Length != _topo.Length) { st.Reset(); return false; }
        var live = _topo; var snap = st; int res = st.Res;
        if (_topoTouched.Count > 0)
        {
            for (int i = st.R0; i <= st.R1; i++) for (int j = st.C0; j <= st.C1; j++) { int k = i * res + j; if (snap[k] != live[k]) _topoTouched.TryAdd(k, snap[k]); }
            st.Reset(); return false;
        }
        int n = StkDiff(st, live, out var idxs, out var olds, out var news, out _, out _, out _, out _);
        st.Reset();
        _topoTouched = null;
        if (n == 0) return true;
        Push(new TopoPaintOp(this, idxs, olds, news));
        if (TopoTouchesWater(olds, news)) BuildWaterMeshSoon();   // as CommitTopoPaint
        return true;
    }

    // SculptAt hook for Smooth (2) / Sharpen (3) / Erode (5) / RidgeErode (13): same formulas as before, with the window mean
    // (half-width k = r/2, RidgeErode 3r/4, clipped at the map edge) from running box sums. False for other ops.
    bool SculptKernelDab(int ci, int cj, int r, float rSamples)
    {
        int op = _sculptOp;
        if (op != 2 && op != 3 && op != 5 && op != 13) return false;
        int res = _heightRes; var hr = _heightRaw;
        int k = System.Math.Max(1, (int)(rSamples * (op == 13 ? 0.75f : 0.5f)));
        int i0 = System.Math.Max(0, ci - r), i1 = System.Math.Min(res - 1, ci + r), j0 = System.Math.Max(0, cj - r), j1 = System.Math.Min(res - 1, cj + r);
        if (i0 > i1 || j0 > j1) return true;
        int W = j1 - j0 + 1, H = i1 - i0 + 1, a0 = System.Math.Max(0, i0 - k), a1 = System.Math.Min(res - 1, i1 + k);
        var hs = KBuf(ref _kHs, (a1 - a0 + 1) * W);
        var avg = KBuf(ref _kAvg, H * W);
        var outb = KBuf(ref _kOut, H * W);
        Parallel.For(a0, a1 + 1, row =>   // horizontal window sums (raw units; ≤ 3751 × 32766 fits an int)
        {
            int off = row * res, o = (row - a0) * W, sum = 0;
            for (int c = System.Math.Max(0, j0 - k), e = System.Math.Min(res - 1, j0 + k); c <= e; c++) sum += hr[off + c];
            hs[o] = sum;
            for (int c = j0 + 1; c <= j1; c++)
            {
                int add = c + k, rem = c - k - 1;
                if (add < res) sum += hr[off + add];
                if (rem >= 0) sum -= hr[off + rem];
                hs[o + c - j0] = sum;
            }
        });
        const int Blk = 64;
        Parallel.For(0, (W + Blk - 1) / Blk, b =>   // vertical window sums per column block → mean
        {
            int c0 = b * Blk, c1 = System.Math.Min(W, c0 + Blk), n = c1 - c0;
            var acc = new long[n];
            for (int row = System.Math.Max(0, i0 - k), e = System.Math.Min(res - 1, i0 + k); row <= e; row++) { int o = (row - a0) * W + c0; for (int c = 0; c < n; c++) acc[c] += hs[o + c]; }
            for (int i = i0; i <= i1; i++)
            {
                if (i > i0)
                {
                    int add = i + k, rem = i - k - 1;
                    if (add < res) { int o = (add - a0) * W + c0; for (int c = 0; c < n; c++) acc[c] += hs[o + c]; }
                    if (rem >= 0) { int o = (rem - a0) * W + c0; for (int c = 0; c < n; c++) acc[c] -= hs[o + c]; }
                }
                int rn = System.Math.Min(res - 1, i + k) - System.Math.Max(0, i - k) + 1, oo = (i - i0) * W + c0;
                for (int c = 0; c < n; c++)
                {
                    int col = j0 + c0 + c, cn = System.Math.Min(res - 1, col + k) - System.Math.Max(0, col - k) + 1;
                    avg[oo + c] = (float)((double)acc[c] / ((long)rn * cn));
                }
            }
        });
        float str = System.Math.Clamp(_sculptStrength / 100f * _strokeK, 0.001f, 1f), thresh = _erodeThresh, gain = _ridgeGain;
        const float toM = MaxH / 32766f;
        Parallel.For(i0, i1 + 1, i =>
        {
            int ob = (i - i0) * W;
            for (int j = j0; j <= j1; j++)
            {
                int idx = i * res + j, o = ob + j - j0;
                short v = hr[idx]; outb[o] = v;
                float dx = j - cj, dz = i - ci;
                if (Mathf.Abs(dx) > rSamples || Mathf.Abs(dz) > rSamples) continue;   // box cull
                float fall = BrushFalloff(dx, dz, rSamples);
                if (fall <= 0f) continue;
                float cur = YOff + v * toM, a = YOff + avg[o] * toM, blend = fall * str;
                if (op == 2) cur += (a - cur) * blend;                  // Smooth: low-pass toward the average
                else if (op == 3) cur += (cur - a) * blend;             // Sharpen: unsharp mask — push away from the average
                else if (op == 5)                                       // Erode: pull only steep ground toward its average
                {
                    float hl = hr[i * res + System.Math.Max(0, j - 1)], hrr = hr[i * res + System.Math.Min(res - 1, j + 1)];
                    float hd = hr[System.Math.Max(0, i - 1) * res + j], hu = hr[System.Math.Min(res - 1, i + 1) * res + j];
                    float slope = (Mathf.Abs(hrr - hl) + Mathf.Abs(hu - hd)) * toM;
                    cur += (a - cur) * blend * System.Math.Clamp(slope / thresh, 0f, 1f);
                }
                else { float d = cur - a; cur += (d > 0 ? d * 0.5f : d) * blend * gain; }   // RidgeErode: valleys deepen more than peaks rise
                cur = System.Math.Clamp(cur, YOff, YOff + MaxH);
                outb[o] = (short)System.Math.Clamp((cur - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            }
        });
        Parallel.For(i0, i1 + 1, i => System.Array.Copy(outb, (i - i0) * W, hr, i * res + j0, W));
        return true;
    }
}
