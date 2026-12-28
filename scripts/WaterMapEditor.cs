using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Water map editor: the Terrain Painter's "Water Map" layer, its picture in the view and the ocean check.
// The map's "water" blob holds a water height for each point of a grid as fine as the height map (Unity layout, rows from the
// south; 0 = no water stored). The game takes the higher of it and the sea, so a value left over the sea lifts the water there.
//   • view: every stored cell is a flat see-through square at its height: cyan inland, blue at sea level, red where it is
//     raised over the sea. Also on its own under View ▸ Overlays ▸ Water Map.
//   • tools: Paint at Height, Above Terrain (rivers), Flatten (only where water is stored), Erase. Alt erases.
//   • ocean check (Double Check Work): patches of raised water over the sea; the fix takes them down to the sea.
public partial class Main
{
    const int WaterLayer = 5, WaterToolAbove = 7, WaterToolFlatten = 8;
    const int WmTile = 64;
    const int WmSeaBits = 128 | 262144;   // Ocean, Offshore

    float _wmHeight, _wmAbove = 1.5f;
    bool _wmLevelAcross = true, _wmOnlyLow = true, _wmPick, _wmOn;

    // ---------------------------------------------------------------- data
    static short WmRaw(float h) => (short)Math.Clamp((int)MathF.Round((h - YOff) / MaxH * 32766f), 1, short.MaxValue);
    static float WmH(short raw) => YOff + raw / 32766f * MaxH;

    // The blob and its grid size (0 = none). create: maps without one get an empty one as fine as the height map.
    byte[] WmData(out int res, bool create = false)
    {
        res = 0;
        if (_world == null || _heightSize <= 0) return null;
        var b = PftWaterBlob();
        if (create && _heightRes >= 2 && (b?.data == null || b.data.Length < 8))
        {
            if (b == null) { b = new MapData { name = "water" }; (_world.maps ??= new()).Add(b); }
            b.data = new byte[_heightRes * _heightRes * 2];
        }
        if (b?.data == null) return null;
        int r = (int)Math.Round(Math.Sqrt(b.data.Length / 2.0));
        if (r < 2 || r * r * 2 != b.data.Length) return null;
        res = r;
        return b.data;
    }
    static Span<short> WmS(byte[] d) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(d.AsSpan());

    float WaterTexel() { WmData(out int r); if (r < 2) r = _heightRes; return r > 1 ? _heightSize / (r - 1f) : 1f; }

    // Is this the sea? (Ocean / Offshore topology that is not also a river or a lake)
    bool WmSea(float x, float z)
    {
        if (_topo == null || _topoRes < 2) return false;
        int t = _topo[CondTexel(x, z, _topoRes, _heightSize)];
        return (t & WmSeaBits) != 0 && (t & (RiverBit | LakeBit)) == 0;
    }

    // ---------------------------------------------------------------- painting
    object _wmStroke; float[] _wmNear; bool _wmNearOn;
    readonly StrokeSnap<short> _wmSnap = new();
    short[] _wmLive;   // the stroke works on this copy for the snapshot; the blob gets the same values

    void PaintWaterAt(float wx, float wz)
    {
        var data = WmData(out int res, true);
        if (data == null || _paintTouched == null) return;
        float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f, rTex = _paintRadius / mps;
        if (!ReferenceEquals(_wmStroke, _paintTouched))
        {
            _wmStroke = _paintTouched; _wmNearOn = false;
            if (_wmLive == null || _wmLive.Length != res * res) _wmLive = new short[res * res];
            WmS(data).CopyTo(_wmLive);
            _wmSnap.Reset();
        }
        float fc = (wx + half) / mps, fr = (-wz + half) / mps;   // rows from the south
        int cc = (int)MathF.Round(fc), cr = (int)MathF.Round(fr), r = (int)Math.Ceiling(rTex);
        bool erase = _paintTool == 1 || StrokeInvert, above = _paintTool == WaterToolAbove && !erase, flat = _paintTool == WaterToolFlatten && !erase;
        bool level = above && _wmLevelAcross, only = _wmOnlyLow && !erase && !flat && !(above && !level);
        // river across the slope: each point takes the level of the nearest place the brush went over, so the water runs down
        // with the stroke and is level from bank to bank
        if (level && !_wmNearOn) { if (_wmNear == null || _wmNear.Length != res * res) _wmNear = new float[res * res]; Array.Fill(_wmNear, float.MaxValue); _wmNearOn = true; }
        float ground = above ? HeightBilinear(wx, wz) : 0f;
        short set = erase ? (short)0 : WmRaw(above ? ground + _wmAbove : _wmHeight);
        float setH = above ? ground + _wmAbove : _wmHeight, aboveBy = _wmAbove;
        int r0 = Math.Max(0, cr - r), r1 = Math.Min(res - 1, cr + r), c0 = Math.Max(0, cc - r), c1 = Math.Min(res - 1, cc + r);
        if (r0 > r1 || c0 > c1) return;
        _wmSnap.Capture(_wmLive, res, 1, _wmStroke, r0, r1, c0, c1);
        var live = _wmLive; var near = _wmNear;
        Parallel.For(r0, r1 + 1, row =>
        {
            for (int col = c0; col <= c1; col++)
            {
                float dx = col - cc, dy = row - cr;
                if (r > 0 && BrushFalloff(dx, -dy, Math.Max(rTex, 0.5f)) < 0.05f && !(dx == 0 && dy == 0)) continue;   // on / off: the whole ring
                int k = row * res + col; short v = set;
                if (flat && live[k] == 0) continue;
                float x = col * mps - half, z = half - row * mps;
                if (above && !level) v = WmRaw(HeightBilinear(x, z) + aboveBy);
                else if (level)
                {
                    float ex = col - fc, ey = row - fr, d = ex * ex + ey * ey;
                    if (d >= near[k]) continue;
                    near[k] = d;
                }
                if (only)
                {
                    // the ring of points round the water keeps the level too: the game blends between points, and an empty
                    // one next to the bank would pull the edge of the water down
                    float g = HeightBilinear(x, z);
                    for (int a = -1; a <= 1 && g >= setH; a++) for (int b = -1; b <= 1; b++) g = Math.Min(g, HeightBilinear(Math.Clamp(x + a * mps, -half, half), Math.Clamp(z + b * mps, -half, half)));
                    if (g >= setH) { if (level) live[k] = _wmSnap.Snap[k]; continue; }   // not the level an earlier, farther dab left here
                }
                live[k] = v;
            }
            Buffer.BlockCopy(live, (row * res + c0) * 2, data, (row * res + c0) * 2, (c1 - c0 + 1) * 2);
        });
        WmDirty(r0, r1, c0, c1);
    }

    void CommitWaterPaint()
    {
        _paintTouched = null; _wmStroke = null;
        var st = _wmSnap;
        if (!st.On || _wmLive == null || st.Snap.Length != _wmLive.Length) { st.Reset(); return; }
        int n = StkDiff(st, _wmLive, out var idx, out var olds, out var news, out _, out _, out _, out _);
        st.Reset();
        if (n > 0) Push(new WaterMapOp(this, "water map paint", idx, olds, news));
    }

    sealed class WaterMapOp : IUndoable
    {
        readonly Main m; readonly string label; readonly int[] idx; readonly short[] olds, news;
        public string Label => label;
        public WaterMapOp(Main m, string label, int[] idx, short[] olds, short[] news) { this.m = m; this.label = label; this.idx = idx; this.olds = olds; this.news = news; }
        void Apply(short[] v)
        {
            var d = m.WmData(out int res); if (d == null) return;
            var s = WmS(d);
            for (int k = 0; k < idx.Length; k++) if (idx[k] < s.Length) s[idx[k]] = v[k];
            m._wmNextLook = 0;
        }
        public void DoUndo() => Apply(olds);
        public void DoRedo() => Apply(news);
    }

    // The point under the mouse for this layer: the ground, the sea, or stored water in front of them, as it was when the
    // stroke began (the brush would climb onto the water it paints).
    bool WmRay(Vector3 o, Vector3 d, out Vector3 hit)
    {
        bool ok = RayTerrain(o, d, out hit);
        float tEnd = ok ? (hit - o).Dot(d) : 20000f, half = _heightSize * 0.5f;
        var data = WmData(out int res);
        bool stroke = data != null && _wmStroke != null && _wmSnap.On && _wmLive?.Length == res * res;
        float Top(float x, float z)
        {
            if (Mathf.Abs(x) > half || Mathf.Abs(z) > half) return float.MinValue;
            float top = WmSea(x, z) ? 0f : float.MinValue;
            if (data == null) return top;
            float mps = _heightSize / (res - 1f);
            int c = (int)MathF.Round((x + half) / mps), r = (int)MathF.Round((half - z) / mps), k = r * res + c;
            short v = stroke && r >= _wmSnap.R0 && r <= _wmSnap.R1 && c >= _wmSnap.C0 && c <= _wmSnap.C1 ? _wmSnap.Snap[k] : WmS(data)[k];
            return v == 0 ? top : Math.Max(top, WmH(v));
        }
        if (o.Y <= Top(o.X, o.Z)) return ok;   // looking up from under water
        float t = 0f;
        while (t < tEnd)
        {
            float step = Mathf.Max(0.5f, t * 0.003f), t1 = Math.Min(tEnd, t + step); var p = o + d * t1;
            if (p.Y <= Top(p.X, p.Z))
            {
                for (int k = 0; k < 16; k++) { float tm = (t + t1) * 0.5f; var q = o + d * tm; if (q.Y <= Top(q.X, q.Z)) t1 = tm; else t = tm; }
                hit = o + d * t1; return true;
            }
            t = t1;
        }
        return ok;
    }

    bool PaintRay(Vector3 o, Vector3 d, out Vector3 hit) => _paintMode && _paintLayerType == WaterLayer ? WmRay(o, d, out hit) : RayTerrain(o, d, out hit);

    // Pick button: the next click takes the height under the mouse instead of painting.
    bool WmPickClick(Vector2 mouse)
    {
        if (!_wmPick || _paintLayerType != WaterLayer) return false;
        _wmPick = false;
        if (WmRay(_cam.ProjectRayOrigin(mouse), _cam.ProjectRayNormal(mouse), out var h)) _wmHeightBox.Value = Math.Round(h.Y, 2);
        SyncTerrainPanels();
        return true;
    }

    // ---------------------------------------------------------------- view
    Node3D _wmRoot; MeshInstance3D[] _wmTiles; byte[] _wmShown; bool[] _wmTileDirty; int _wmRes; StandardMaterial3D _wmMat;
    ulong _wmNextLook; int _wmTopoTop = -1, _wmTopoCount; int[] _wmTopoRef; float _wmSize; bool _wmAny;

    bool WmWanted() => !_playMode && _heightRaw != null && (_wmOn || (_paintMode && _paintLayerType == WaterLayer));

    void WmDirty(int r0, int r1, int c0, int c1)
    {
        if (_wmTileDirty == null) return;
        int n = WmTilesAcross(_wmRes);
        for (int a = r0 / WmTile; a <= Math.Min(n - 1, r1 / WmTile); a++) for (int b = c0 / WmTile; b <= Math.Min(n - 1, c1 / WmTile); b++) { _wmTileDirty[a * n + b] = true; _wmAny = true; }
    }
    static int WmTilesAcross(int res) => (res + WmTile - 1) / WmTile;

    void WmClear()
    {
        if (_wmRoot != null && GodotObject.IsInstanceValid(_wmRoot)) { foreach (var t in _wmTiles) if (t?.Mesh is ArrayMesh m) { t.Mesh = null; m.Dispose(); } _wmRoot.QueueFree(); }
        _wmRoot = null; _wmTiles = null; _wmShown = null; _wmTileDirty = null; _wmRes = 0; _wmTopoRef = null;
    }

    void WaterMapTick()   // Hook (LayerOverlay.WaterViewsTick)
    {
        WmReadout();
        if (!WmWanted() || MapLoading) { if (_wmRoot != null) WmClear(); return; }
        var data = WmData(out int res);
        if (data == null) { if (_wmRoot != null) WmClear(); return; }
        ulong now = Time.GetTicksMsec();
        if (_wmRoot == null || !GodotObject.IsInstanceValid(_wmRoot) || _wmRes != res || _wmSize != _heightSize)
        {
            WmClear();
            _wmRes = res; _wmSize = _heightSize;
            int n = WmTilesAcross(res);
            _wmRoot = new Node3D { Name = "WaterMapView" }; world.AddChild(_wmRoot);
            _wmTiles = new MeshInstance3D[n * n]; _wmTileDirty = new bool[n * n]; Array.Fill(_wmTileDirty, true); _wmAny = true;
            _wmShown = (byte[])data.Clone(); _wmNextLook = now + 500; WmTopoSeen();
        }
        else if (now >= _wmNextLook && !_painting)
        {
            // undo, co-op, terrain stamps and generator steps write the blob too: tiles whose bytes changed are drawn again
            _wmNextLook = now + 500;
            if (!data.AsSpan().SequenceEqual(_wmShown))
            {
                int n = WmTilesAcross(res);
                for (int r = 0; r < res; r++)
                {
                    if (data.AsSpan(r * res * 2, res * 2).SequenceEqual(_wmShown.AsSpan(r * res * 2, res * 2))) continue;
                    for (int b = 0; b < n; b++)
                    {
                        int at = (r * res + b * WmTile) * 2, len = Math.Min(WmTile, res - b * WmTile) * 2;
                        if (!data.AsSpan(at, len).SequenceEqual(_wmShown.AsSpan(at, len))) { _wmTileDirty[r / WmTile * n + b] = true; _wmAny = true; }
                    }
                }
            }
            if (!ReferenceEquals(_wmTopoRef, _topo) || _wmTopoTop != _undoTop || _wmTopoCount != _undoStack.Count) { bool sea = !(_paintMode && _paintLayerType == WaterLayer) || !ReferenceEquals(_wmTopoRef, _topo); WmTopoSeen(); if (sea) { for (int k = 0; k < _wmTiles.Length; k++) if (_wmTiles[k] != null) { _wmTileDirty[k] = true; _wmAny = true; } } }
        }
        if (_wmAny) WmBuildTiles(data);
    }
    void WmTopoSeen() { _wmTopoRef = _topo; _wmTopoTop = _undoTop; _wmTopoCount = _undoStack.Count; }

    void WmBuildTiles(byte[] data)
    {
        _wmAny = false;
        int res = _wmRes, n = WmTilesAcross(res);
        var todo = new List<int>(); for (int k = 0; k < _wmTileDirty.Length; k++) if (_wmTileDirty[k]) { todo.Add(k); _wmTileDirty[k] = false; }
        var built = new (Vector3[] v, Color[] c, int[] i)[todo.Count];
        Parallel.For(0, todo.Count, q => built[q] = WmTileArrays(data, res, todo[q] / n, todo[q] % n));
        for (int q = 0; q < todo.Count; q++)
        {
            int k = todo[q]; var mi = _wmTiles[k]; var old = mi?.Mesh as ArrayMesh;
            if (built[q].v == null) { if (mi != null) { mi.Mesh = null; old?.Dispose(); mi.QueueFree(); _wmTiles[k] = null; } continue; }
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = built[q].v; arr[(int)Mesh.ArrayType.Color] = built[q].c; arr[(int)Mesh.ArrayType.Index] = built[q].i;
            var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            if (mi == null)
            {
                _wmMat ??= new StandardMaterial3D
                {
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled, DisableFog = true, RenderPriority = 3,
                };
                _wmTiles[k] = mi = new MeshInstance3D { CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = _wmMat };
                _wmRoot.AddChild(mi);
            }
            mi.Mesh = am; old?.Dispose();
            int a = k / n * WmTile, rows = Math.Min(WmTile, res - a);

            for (int r = a, b = k % n * WmTile, len = Math.Min(WmTile, res - b); r < a + rows; r++) Buffer.BlockCopy(data, (r * res + b) * 2, _wmShown, (r * res + b) * 2, len * 2);
        }
        // tiles that became empty have nothing to draw, but their bytes were seen too
        foreach (int k in todo) if (_wmTiles[k] == null)
            for (int a = k / n * WmTile, r = a, b = k % n * WmTile, len = Math.Min(WmTile, res - b); r < Math.Min(res, a + WmTile); r++) Buffer.BlockCopy(data, (r * res + b) * 2, _wmShown, (r * res + b) * 2, len * 2);
    }

    static readonly Color WmInland = new(0.1f, 0.95f, 0.95f, 0.55f), WmLevelCol = new(0.15f, 0.4f, 1f, 0.45f), WmRaised = new(1f, 0.12f, 0.1f, 0.7f);
    const float WmTol = 0.3f;

    (Vector3[], Color[], int[]) WmTileArrays(byte[] data, int res, int ta, int tb)
    {
        var s = WmS(data); float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
        List<Vector3> v = null; List<Color> c = null; List<int> ix = null;
        int r1 = Math.Min(res, (ta + 1) * WmTile), c1 = Math.Min(res, (tb + 1) * WmTile);
        Color Col(int row, int col, float h) => Mathf.Abs(h) <= WmTol ? WmLevelCol : h > 0f && WmSea(col * mps - half, half - row * mps) ? WmRaised : WmInland;
        for (int row = ta * WmTile; row < r1; row++)
            for (int col = tb * WmTile; col < c1;)
            {
                short raw = s[row * res + col];
                if (raw == 0) { col++; continue; }
                float h = WmH(raw); var cl = Col(row, col, h); int e = col + 1;
                while (e < c1 && s[row * res + e] == raw && Col(row, e, h) == cl) e++;
                v ??= new(); c ??= new(); ix ??= new();
                float x0 = Math.Max(-half, (col - 0.5f) * mps - half), x1 = Math.Min(half, (e - 0.5f) * mps - half), z0 = Math.Max(-half, half - (row + 0.5f) * mps), z1 = Math.Min(half, half - (row - 0.5f) * mps);
                int b = v.Count; h += 0.06f;
                v.Add(new(x0, h, z0)); v.Add(new(x1, h, z0)); v.Add(new(x1, h, z1)); v.Add(new(x0, h, z1));
                for (int k = 0; k < 4; k++) c.Add(cl);
                ix.Add(b); ix.Add(b + 1); ix.Add(b + 2); ix.Add(b); ix.Add(b + 2); ix.Add(b + 3);
                col = e;
            }
        return v == null ? (null, null, null) : (v.ToArray(), c.ToArray(), ix.ToArray());
    }

    // ---------------------------------------------------------------- panel (Terrain Painter)
    VBoxContainer _wmBox; SpinBox _wmHeightBox, _wmAboveBox; Control _wmHeightRow, _wmAboveRow; CheckBox _wmAcrossBox, _wmLowBox; Label _wmInfo; Button _wmPickBtn;
    int _wmNext;

    Control WaterMapOptions()
    {
        _wmBox = new VBoxContainer { Visible = false };
        _wmBox.AddChild(Header("WATER HEIGHT"));
        var hr = new HBoxContainer(); _wmHeightRow = hr;
        hr.AddChild(new Label { Text = "Height" });
        _wmHeightBox = new SpinBox { MinValue = -499, MaxValue = 499, Step = 0.01, Value = _wmHeight, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Water height in metres above sea level" };
        _wmHeightBox.ValueChanged += v => _wmHeight = (float)v;
        hr.AddChild(_wmHeightBox);
        var sea = new Button { Text = "Sea Level", TooltipText = "Set the height to 0 m" }; sea.Pressed += () => _wmHeightBox.Value = 0; hr.AddChild(sea);
        _wmPickBtn = new Button { Text = "Pick", ToggleMode = true, TooltipText = "Then click in the view: takes the height of the water or ground there" }; _wmPickBtn.Toggled += on => _wmPick = on; hr.AddChild(_wmPickBtn);
        _wmBox.AddChild(hr);
        var ar = new HBoxContainer(); _wmAboveRow = ar;
        ar.AddChild(new Label { Text = "Above terrain" });
        _wmAboveBox = new SpinBox { MinValue = -50, MaxValue = 200, Step = 0.05, Value = _wmAbove, Suffix = " m", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "How far the water stands above the ground under the brush" };
        _wmAboveBox.ValueChanged += v => _wmAbove = (float)v;
        ar.AddChild(_wmAboveBox); _wmBox.AddChild(ar);
        _wmAcrossBox = new CheckBox { Text = "Level from bank to bank", ButtonPressed = _wmLevelAcross, TooltipText = "On: the ground under the middle of the brush sets the height for its whole width, so follow the river bed with it.\nOff: every point stands the same distance above its own ground." };
        _wmAcrossBox.Toggled += on => { _wmLevelAcross = on; SyncTerrainPanels(); }; _wmBox.AddChild(_wmAcrossBox);
        _wmLowBox = new CheckBox { Text = "Only where the ground is lower", ButtonPressed = _wmOnlyLow, TooltipText = "Leaves ground that stands above the water alone, so a big brush fills a lake up to its shore" };
        _wmLowBox.Toggled += on => _wmOnlyLow = on; _wmBox.AddChild(_wmLowBox);
        var next = new Button { Text = "Go to Next Raised Spot", TooltipText = "Flies to the next place where the water map stands above the sea (red)" };
        next.Pressed += () =>
        {
            var l = WmRaisedSea(GenF("dc.oceanabove", WmTol));
            if (l.Count == 0) { Notify("No raised water over the sea."); return; }
            FocusEntity(l[_wmNext++ % l.Count].At, 120f);
        };
        _wmBox.AddChild(next);
        _wmInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _wmBox.AddChild(_wmInfo);
        return _wmBox;
    }

    void WaterMapSync(Label help)
    {
        if (_wmBox == null) return;
        bool on = _paintLayerType == WaterLayer; _wmBox.Visible = on;
        if (_tpOpacity != null) _tpOpacity.GetParent<Control>().Visible = !on;
        if (_painterExtrasBody != null) for (Node p = _painterExtrasBody; p != null && p != _tpPanel; p = p.GetParent()) if (p.GetParent() is VBoxContainer v && v.GetParent() is not ScrollContainer && v.IsAncestorOf(_tpSize)) { ((Control)p).Visible = !on; break; }
        if (!on) return;
        _tpChannel.GetParent<Control>().Visible = false;
        _wmHeightRow.Visible = _paintTool is 0 or WaterToolFlatten; _wmAboveRow.Visible = _wmAcrossBox.Visible = _paintTool == WaterToolAbove;
        _wmLowBox.Visible = _paintTool == 0 || (_paintTool == WaterToolAbove && _wmLevelAcross);
        _wmPickBtn.SetPressedNoSignal(_wmPick);
        help.Text = _paintTool switch
        {
            1 => "Remove the stored water. The sea stays at sea level by itself.",
            WaterToolAbove => "For rivers: the water stands this far above the terrain. Follow the river bed with the middle of the brush.\nHold ALT to erase.",
            WaterToolFlatten => "Bring stored water to the height below, for example to sea level. Places without stored water stay empty.\nHold ALT to erase.",
            _ => "Store water at the height below, for example for a lake.\nHold ALT to erase.",
        } + "\nCyan: inland water. Blue: at sea level. Red: raised over the sea.";
    }

    void WmReadout()
    {
        if (_wmInfo == null || !_wmInfo.IsVisibleInTree()) return;
        string s = " ";
        var mp = GetViewport().GetMousePosition();
        if (!_captured && WmRay(_cam.ProjectRayOrigin(mp), _cam.ProjectRayNormal(mp), out var h) && Mathf.Abs(h.X) <= _heightSize * 0.5f && Mathf.Abs(h.Z) <= _heightSize * 0.5f)
        {
            var d = WmData(out int res); float w = 0f; bool has = false;
            if (d != null) { float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f; short raw = WmS(d)[(int)MathF.Round((half - h.Z) / mps) * res + (int)MathF.Round((h.X + half) / mps)]; has = raw != 0; w = WmH(raw); }
            s = $"Under the mouse: {(has ? $"water {w:0.00} m" : "no water stored")}, ground {HeightBilinear(h.X, h.Z):0.00} m";
        }
        if (_wmInfo.Text != s) _wmInfo.Text = s;
    }

    // ---------------------------------------------------------------- ocean check (Double Check Work)
    sealed class WmSpot { public List<int> Cells = new(); public float Lo = float.MaxValue, Hi = float.MinValue; public Vector3 At; }

    // Patches where stored water stands over the sea. Points up to 3 cells apart belong together. A river's last points at its
    // mouth lie over Ocean topology too: a few low ones next to more inland water are that, not a fault.
    List<WmSpot> WmRaisedSea(float tol)
    {
        var res = new List<WmSpot>();
        var data = WmData(out int n);
        if (data == null || _topo == null) return res;
        float mps = _heightSize / (n - 1f), half = _heightSize * 0.5f; short lim = WmRaw(tol);
        var up = new byte[n * n];   // 1 = over the sea, 2 = inland
        Parallel.For(0, n, r =>
        {
            var s = WmS(data);
            for (int c = 0; c < n; c++)
            {
                short v = s[r * n + c]; if (v <= lim) continue;
                float x = c * mps - half, z = half - r * mps;
                if (!WmSea(x, z)) up[r * n + c] = 2; else if (HeightBilinear(x, z) < WmH(v)) up[r * n + c] = 1;
            }
        });
        var todo = new Stack<int>();
        for (int k0 = 0; k0 < up.Length; k0++)
        {
            if (up[k0] != 1) continue;
            var p = new WmSpot(); var inland = new HashSet<int>(); int top = k0;
            up[k0] = 3; todo.Push(k0);
            while (todo.Count > 0)
            {
                int k = todo.Pop(), r = k / n, c = k % n; float h = WmH(WmS(data)[k]);
                p.Cells.Add(k); p.Lo = Math.Min(p.Lo, h); if (h > p.Hi) { p.Hi = h; top = k; }
                for (int a = Math.Max(0, r - 3); a <= Math.Min(n - 1, r + 3); a++) for (int b = Math.Max(0, c - 3); b <= Math.Min(n - 1, c + 3); b++)
                {
                    int q = a * n + b;
                    if (up[q] == 1) { up[q] = 3; todo.Push(q); } else if (up[q] == 2) inland.Add(q);
                }
            }
            if (inland.Count >= p.Cells.Count && p.Hi < 3f) continue;
            p.At = new Vector3(top % n * mps - half, p.Hi, half - top / n * mps);
            res.Add(p);
        }
        res.Sort((a, b) => b.Hi.CompareTo(a.Hi));
        return res;
    }

    int _dcRaised;
    void OceanDoubleCheck(bool fix, ref int fixedN)   // Hook (DoubleCheck.DcRunAsync)
    {
        _dcRaised = 0;
        if (!GenBool("dc.ocean")) return;
        var l = WmRaisedSea(GenF("dc.oceanabove", WmTol)); _dcRaised = l.Count;
        float mps = WaterTexel();
        var rows = l.Take(200).Select(p => new DcIssue { Kind = "raised sea", Amount = p.Hi, At = p.At, Cells = p.Cells.ToArray(), Name = $"the water map holds water {(p.Hi - p.Lo < 0.05f ? $"{p.Hi:0.0}" : $"{p.Lo:0.0} to {p.Hi:0.0}")} m above the sea over {p.Cells.Count * mps * mps:N0} m²" }).ToList();
        _dcIssues.InsertRange(0, rows);
        if (fix) fixedN += DcFixOcean(rows);
    }

    int DcFixOcean(List<DcIssue> rows)
    {
        var data = WmData(out int n);
        rows = rows.Where(r => r.Kind == "raised sea" && !r.Fixed && r.Cells != null).ToList();
        if (data == null || rows.Count == 0) return 0;
        // as the rest of this map's sea: most maps store nothing there, some store sea level
        int empty = 0, level = 0; short zero = WmRaw(0f); float mps = _heightSize / (n - 1f), half = _heightSize * 0.5f;
        for (int r = 0; r < n; r += 8) for (int c = 0; c < n; c += 8) if (WmSea(c * mps - half, half - r * mps)) { short v = WmS(data)[r * n + c]; if (v == 0) empty++; else if (Math.Abs(v - zero) < 10) level++; }
        short to = level > empty ? zero : (short)0;
        var idx = rows.SelectMany(r => r.Cells).Where(k => k < n * n).Distinct().ToArray();
        var olds = idx.Select(k => WmS(data)[k]).ToArray(); var news = new short[idx.Length]; Array.Fill(news, to);
        var op = new WaterMapOp(this, "flatten raised sea water", idx, olds, news); op.DoRedo(); Push(op);
        foreach (var r in rows) r.Fixed = true;
        return rows.Count;
    }
    string DcOceanSummary() => _dcRaised > 0 ? $"; {_dcRaised} raised spot(s) in the sea" : "";
}
