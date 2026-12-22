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
    // Fly the camera directly above a Unity-space (X,Z) point (negate-Z → Godot (X, ·, -Z)) at terrain height + altitude.
    public void GoToCoordinate(float ux, float uz, float? alt = null)
    {
        if (_cam == null) return;
        float gx = ux, gz = -uz;
        float ground = Mathf.Max(SampleTerrain(gx, gz), 0f);
        float y = alt ?? (ground + 120f);
        _cam.GlobalPosition = new Vector3(gx, y, gz);
        _pitch = -1.0f;   // ~-57° downward
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        GD.Print($"[goto] unity({ux:F0},{uz:F0}) -> godot({gx:F0},{y:F0},{gz:F0}) ground={ground:F1}");
    }

    public void ToggleGoToPanel()
    {
        if (_gotoPanel == null) BuildGoToPanel();
        _gotoPanel.Visible = !_gotoPanel.Visible;
        GD.Print($"[goto] panel={_gotoPanel.Visible}");
    }

    void BuildGoToPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _gotoPanel = new PanelContainer { Name = "GoToPanel" };
        _gotoPanel.Position = new Vector2(vs.X * 0.5f - 170, 180);
        _gotoPanel.Size = new Vector2(340, 130);
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "GO TO COORDINATE  [Tools ▸ Map ▸ Go To Coordinate…]" });
        var hx = new HBoxContainer();
        hx.AddChild(new Label { Text = "X" });
        _gotoX = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = 1, CustomMinimumSize = new Vector2(140, 0) };
        hx.AddChild(_gotoX);
        box.AddChild(hx);
        var hz = new HBoxContainer();
        hz.AddChild(new Label { Text = "Z" });
        _gotoZ = new SpinBox { MinValue = -100000, MaxValue = 100000, Step = 1, CustomMinimumSize = new Vector2(140, 0) };
        hz.AddChild(_gotoZ);
        box.AddChild(hz);
        var hb = new HBoxContainer();
        var go = new Button { Text = "Go" };
        go.Pressed += () => GoToCoordinate((float)_gotoX.Value, (float)_gotoZ.Value, GotoAlt());
        hb.AddChild(go);
        var close = new Button { Text = "Close" }; close.Pressed += () => _gotoPanel.Visible = false; hb.AddChild(close);
        GotoExtras(box);   // TopNavigation.cs: height + note
        box.AddChild(hb);
        _gotoPanel.AddChild(box);
        _uiLayer.AddChild(_gotoPanel);
        _gotoPanel.Visible = false;
    }


    // ---- Auto-Texture Terrain --------------------------------------------
    // Model: given world height h (metres, sea level = 0) and slope (1 - normal.Y, 0 flat .. 1 vertical),
    // fill w[0..7] (Dirt,Snow,Sand,Rock,Grass,Forest,Stones,Gravel) with weights normalised to sum 1.
    // Layer indices match SplatLayerNames / LayerTexNames / LayerPalette.
    static void AutoTextureWeights(float h, float slope, float snowLine, float snowRamp, Span<float> w)
    {
        for (int j = 0; j < 8; j++) w[j] = 0f;
        static float S01(float x) => x <= 0f ? 0f : (x >= 1f ? 1f : x * x * (3f - 2f * x));   // smoothstep 0..1
        // Beach/sand: strongest at/just above sea level, gone by ~14 m and below -6 m.
        float beach = S01((14f - h) / 14f) * S01((h + 6f) / 6f);
        // Snow above the snow line.
        float snow = S01((h - snowLine) / System.Math.Max(1f, snowRamp));
        // Rock on steep slopes.
        float rock = S01((slope - 0.35f) / 0.35f);
        // Base ground = low, not beach, not snow, not rock.
        float ground = (1f - snow) * (1f - rock) * (1f - beach);
        float grass = ground * S01((h + 4f) / 10f);
        float forest = grass * 0.45f * S01((slope - 0.05f) / 0.25f + 0.4f);
        grass -= forest; if (grass < 0f) grass = 0f;
        float dirt = ground * 0.35f * (1f - grass);
        float stones = (1f - rock) * S01((slope - 0.2f) / 0.2f) * 0.7f;
        float gravel = stones * 0.3f; stones -= gravel;
        w[0] = dirt; w[1] = snow; w[2] = beach; w[3] = rock; w[4] = grass; w[5] = forest; w[6] = stones; w[7] = gravel;
        float sum = 0f; for (int j = 0; j < 8; j++) sum += w[j];
        if (sum < 1e-5f) { w[0] = 1f; return; }   // fallback dirt
        for (int j = 0; j < 8; j++) w[j] /= sum;
    }

    // Paint splat layers over a world-space rect (Godot X/Z). onlyEmpty skips texels that already carry
    // texture (sum of the 8 layer bytes > 40). One undoable op (whole-array swap + albedo rebake).
    public int AutoTextureTerrain(bool onlyEmpty, float snowLine, float snowRamp, float wx0, float wx1, float wz0, float wz1)
    {
        if (_splat == null || _splatRes < 2) { GD.Print("[autotex] no splat loaded"); return 0; }
        int sr = _splatRes, plane = sr * sr;
        float mps = _splatSize / (float)sr, half = _splatSize * 0.5f;
        int c0 = System.Math.Clamp((int)System.Math.Floor((wx0 + half) / mps), 0, sr - 1);
        int c1 = System.Math.Clamp((int)System.Math.Ceiling((wx1 + half) / mps), 0, sr - 1);
        int r0 = System.Math.Clamp((int)System.Math.Floor((wz0 + half) / mps), 0, sr - 1);
        int r1 = System.Math.Clamp((int)System.Math.Ceiling((wz1 + half) / mps), 0, sr - 1);
        var cur = _splat;
        var nw = (byte[])cur.Clone();
        int changed = AutoTexFill(nw, sr, c0, c1, r0, r1, onlyEmpty, snowLine, snowRamp);   // AutoTextureSlopes.cs: threaded, full-res height + slope
        if (changed == 0) { GD.Print("[autotex] no changes"); return 0; }
        _splat = nw; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1);
        Push(new DelegateOp("auto-texture",
            () => { _splat = cur; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1); },
            () => { _splat = nw; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1); }));
        GD.Print($"[autotex] changed={changed} texels (onlyEmpty={onlyEmpty} snowLine={snowLine} ramp={snowRamp} rect=[{wx0:F0},{wz0:F0}..{wx1:F0},{wz1:F0}])");
        return changed;
    }

    // Separable box blur of the 8 planar splat weight layers over a world-space rect (Godot X/Z).
    // Softens hard one-hot transitions (e.g. after auto-texture or hard-edge painting). The bake
    // re-normalises per texel, so blurring the raw bytes directly yields blended layer transitions.
    // One undoable op (whole-array swap + albedo rebake). Returns texels changed.
    public int SmoothSplat(float wx0, float wx1, float wz0, float wz1, int radius, int iterations)
    {
        if (_splat == null || _splatRes < 2) { GD.Print("[smoothsplat] no splat loaded"); return 0; }
        int sr = _splatRes, plane = sr * sr;
        float mps = _splatSize / (float)sr, half = _splatSize * 0.5f;
        int c0 = System.Math.Clamp((int)System.Math.Floor((wx0 + half) / mps), 0, sr - 1);
        int c1 = System.Math.Clamp((int)System.Math.Ceiling((wx1 + half) / mps), 0, sr - 1);
        int r0 = System.Math.Clamp((int)System.Math.Floor((wz0 + half) / mps), 0, sr - 1);
        int r1 = System.Math.Clamp((int)System.Math.Ceiling((wz1 + half) / mps), 0, sr - 1);
        int R = System.Math.Clamp(radius, 1, 256);
        iterations = System.Math.Clamp(iterations, 1, 64);
        var cur = _splat;
        var src = (byte[])cur.Clone();
        var tmp = new byte[cur.Length];
        var dst = new byte[cur.Length];
        // Horizontal pass writes rows [er0..er1] so the vertical pass has valid neighbours above/below.
        int er0 = System.Math.Max(0, r0 - R), er1 = System.Math.Min(sr - 1, r1 + R);
        int hLen = sr + 1;
        int vLen = (er1 - er0) + 2;
        var ps = new float[System.Math.Max(hLen, vLen)];
        for (int it = 0; it < iterations; it++)
        {
            // Horizontal: src -> tmp (rows er0..er1, cols c0..c1), prefix-sum window of half-width R.
            for (int j = 0; j < 8; j++)
            {
                int off = j * plane;
                for (int row = er0; row <= er1; row++)
                {
                    int rb = off + row * sr;
                    ps[0] = 0f;
                    for (int c = 0; c < sr; c++) ps[c + 1] = ps[c] + src[rb + c];
                    for (int col = c0; col <= c1; col++)
                    {
                        int lo = col - R; if (lo < 0) lo = 0;
                        int hi = col + R; if (hi > sr - 1) hi = sr - 1;
                        float sum = ps[hi + 1] - ps[lo];
                        tmp[rb + col] = (byte)System.Math.Clamp(sum / (hi - lo + 1), 0f, 255f);
                    }
                }
            }
            // Vertical: tmp -> dst (rows r0..r1, cols c0..c1), prefix-sum over valid rows [er0..er1].
            for (int j = 0; j < 8; j++)
            {
                int off = j * plane;
                for (int col = c0; col <= c1; col++)
                {
                    ps[0] = 0f;
                    for (int k = 0; k <= er1 - er0; k++) ps[k + 1] = ps[k] + tmp[off + (er0 + k) * sr + col];
                    for (int row = r0; row <= r1; row++)
                    {
                        int lo = row - R; if (lo < er0) lo = er0;
                        int hi = row + R; if (hi > er1) hi = er1;
                        float sum = ps[hi - er0 + 1] - ps[lo - er0];
                        dst[off + row * sr + col] = (byte)System.Math.Clamp(sum / (hi - lo + 1), 0f, 255f);
                    }
                }
            }
            // Fold the blurred region back into src so the next iteration blurs the result; texels
            // outside the rect stay at their original value and act as a fixed boundary.
            for (int j = 0; j < 8; j++)
            {
                int off = j * plane;
                for (int row = r0; row <= r1; row++)
                    System.Array.Copy(dst, off + row * sr + c0, src, off + row * sr + c0, c1 - c0 + 1);
            }
        }
        int changed = 0;
        for (int row = r0; row <= r1; row++)
            for (int col = c0; col <= c1; col++)
            {
                int baseIdx = row * sr + col; bool anyDiff = false;
                for (int j = 0; j < 8; j++) { int abs = j * plane + baseIdx; if (src[abs] != cur[abs]) { anyDiff = true; break; } }
                if (anyDiff) changed++;
            }
        if (changed == 0) { GD.Print("[smoothsplat] no changes"); return 0; }
        var nw = src;
        _splat = nw; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1);
        Push(new DelegateOp("smooth splat",
            () => { _splat = cur; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1); },
            () => { _splat = nw; RebakeAlbedoRect(wx0 - 1, wx1 + 1, wz0 - 1, wz1 + 1); }));
        GD.Print($"[smoothsplat] changed={changed} texels (radius={R} iters={iterations} rect=[{wx0:F0},{wz0:F0}..{wx1:F0},{wz1:F0}])");
        return changed;
    }

    public void ToggleAutoTexPanel()
    {
        if (_autotexPanel == null) BuildAutoTexPanel();
        _autotexPanel.Visible = !_autotexPanel.Visible;
        GD.Print($"[autotex] panel={_autotexPanel.Visible}");
    }

    // Auto-texture BRUSH mode: LMB paints the height/slope model under the cursor (one undoable stroke).
    public void ToggleAutoTexMode()
    {
        _autoTexMode = !_autoTexMode;
        if (_autoTexMode) { _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false; if (_brushMode) ToggleBrushMode(); if (_autotexPanel == null) BuildAutoTexPanel(); if (_autotexPanel != null) _autotexPanel.Visible = true; }
        else if (_autoTexPainting) { CommitAutoTex(); _autoTexPainting = false; }
        GD.Print($"[autotex] brush mode={_autoTexMode} (F20 off) radius={_paintRadius:F0}m opacity={_paintOpacity:F2}");
    }

    void BuildAutoTexPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _autotexPanel = new PanelContainer { Name = "AutoTexPanel" };
        _autotexPanel.Position = new Vector2(600, 64);
        _autotexPanel.CustomMinimumSize = new Vector2(360, 0);
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "AUTO-TEXTURE TERRAIN  [Tools ▸ Terrain ▸ Auto-Texture Terrain…]" });
        box.AddChild(new Label { Text = "Paint splat layers from height + slope.\nSnow on peaks, rock on cliffs, sand at shore,\ngrass/forest on gentle lowland." });
        var h1 = new HBoxContainer(); h1.AddChild(new Label { Text = "Snow line (m)" });
        _atSnowLine = new SpinBox { MinValue = 0, MaxValue = 800, Step = 5, Value = 110, CustomMinimumSize = new Vector2(150, 0) }; h1.AddChild(_atSnowLine); box.AddChild(h1);
        var h2 = new HBoxContainer(); h2.AddChild(new Label { Text = "Snow ramp (m)" });
        _atSnowRamp = new SpinBox { MinValue = 1, MaxValue = 400, Step = 5, Value = 30, CustomMinimumSize = new Vector2(150, 0) }; h2.AddChild(_atSnowRamp); box.AddChild(h2);
        var h3 = new HBoxContainer(); h3.AddChild(new Label { Text = "Radius around view (0=whole map)" });
        _atRadius = new SpinBox { MinValue = 0, MaxValue = 8192, Step = 50, Value = 0, CustomMinimumSize = new Vector2(150, 0) }; h3.AddChild(_atRadius); box.AddChild(h3);
        _atOnlyEmpty = new CheckButton { Text = "Only where untextured", ButtonPressed = true }; box.AddChild(_atOnlyEmpty);
        box.AddChild(new Label { Text = "── Smooth splat (soften transitions) ──" });
        var h4 = new HBoxContainer(); h4.AddChild(new Label { Text = "Smooth radius" });
        _atSmoothRadius = new SpinBox { MinValue = 1, MaxValue = 64, Step = 1, Value = 3, CustomMinimumSize = new Vector2(150, 0) }; h4.AddChild(_atSmoothRadius); box.AddChild(h4);
        var h5 = new HBoxContainer(); h5.AddChild(new Label { Text = "Smooth passes" });
        _atSmoothIter = new SpinBox { MinValue = 1, MaxValue = 16, Step = 1, Value = 2, CustomMinimumSize = new Vector2(150, 0) }; h5.AddChild(_atSmoothIter); box.AddChild(h5);
        var hb = new HBoxContainer();
        var apply = new Button { Text = "Apply" };
        apply.Pressed += () =>
        {
            var (x0, x1, z0, z1) = AutoTexRect((float)_atRadius.Value);   // around the view centre (CaptureRegionAndDrop.cs)
            AutoTextureTerrain(_atOnlyEmpty.ButtonPressed, (float)_atSnowLine.Value, (float)_atSnowRamp.Value, x0, x1, z0, z1);
        };
        hb.AddChild(apply);
        var smooth = new Button { Text = "Smooth" };
        smooth.Pressed += () =>
        {
            var (x0, x1, z0, z1) = AutoTexRect((float)_atRadius.Value);   // around the view centre (CaptureRegionAndDrop.cs)
            SmoothSplat(x0, x1, z0, z1, (int)_atSmoothRadius.Value, (int)_atSmoothIter.Value);
        };
        hb.AddChild(smooth);
        var brush = new Button { Text = "Brush (F20)", ToggleMode = true }; brush.Toggled += (bool on) => { if (_autoTexMode != on) ToggleAutoTexMode(); }; brush.SetPressedNoSignal(_autoTexMode); hb.AddChild(brush);
        var close = new Button { Text = "Close" }; close.Pressed += () => _autotexPanel.Visible = false; hb.AddChild(close);
        box.AddChild(hb);
        _autotexPanel.AddChild(box);
        _uiLayer.AddChild(_autotexPanel);
        _autotexPanel.Visible = false;
    }


    // Mean absolute weight difference between horizontally/vertically adjacent splat texels over a
    // world rect — a sharpness proxy. A correct blur lowers it; undo restores it.
    float SplatSharpness(float wx0, float wx1, float wz0, float wz1)
    {
        int sr = _splatRes, plane = sr * sr;
        float mps = _splatSize / (float)sr, half = _splatSize * 0.5f;
        int c0 = System.Math.Clamp((int)System.Math.Floor((wx0 + half) / mps), 0, sr - 2);
        int c1 = System.Math.Clamp((int)System.Math.Ceiling((wx1 + half) / mps), 1, sr - 1);
        int r0 = System.Math.Clamp((int)System.Math.Floor((wz0 + half) / mps), 0, sr - 2);
        int r1 = System.Math.Clamp((int)System.Math.Ceiling((wz1 + half) / mps), 1, sr - 1);
        double acc = 0; int n = 0;
        for (int j = 0; j < 8; j++)
        {
            int off = j * plane;
            for (int row = r0; row < r1; row++)
                for (int col = c0; col < c1; col++)
                {
                    int idx = off + row * sr + col;
                    acc += System.Math.Abs(_splat[idx] - _splat[idx + 1]);
                    acc += System.Math.Abs(_splat[idx] - _splat[idx + sr]);
                    n += 2;
                }
        }
        return n > 0 ? (float)(acc / n) : 0f;
    }



    // Pick a row: focus the camera on the entity and open + select it in its category's per-field editor.
    void OnEntityPicked(int cat, int ix)
    {
        if (cat == 1 && ix >= 0 && ix < _npc.Count)
        {
            var s = _npc[ix];
            FocusEntity(new Vector3(s.ux, s.uy, -s.uz));
            SelectNpcMarker(ix);
            GD.Print($"[entities] focus NPC #{ix} at ({s.ux:F0},{s.uy:F0},{s.uz:F0})");
        }
        else if (cat == 2 && ix >= 0 && ix < _vehicle.Count)
        {
            var v = _vehicle[ix];
            FocusEntity(new Vector3(v.ux, v.uy, -v.uz));
            SelectVehicleMarker(ix);
            GD.Print($"[entities] focus VEHICLE #{ix} at ({v.ux:F0},{v.uy:F0},{v.uz:F0})");
        }
        else if (cat == 3 && ix >= 0 && ix < _io.Count)
        {
            var e = _io[ix];
            FocusEntity(new Vector3(e.ux, e.uy, -e.uz));
            if (_ioPanel != null) _ioPanel.Visible = true;
            if (_ioEditI != null) { _ioEditI.Selected = ix; if (_ioSelectedOnly) RebuildIOLines(); }
            GD.Print($"[entities] focus IO #{ix} {IoNameOf(e)} at ({e.ux:F0},{e.uy:F0},{e.uz:F0})");
        }
    }


    // ===== Terrain layer export/import =====
    // Format: LZ4Stream-framed (1 MiB blocks, lz4net framing) protobuf ExportData{1 size=worldSize, 2 name=layer enum ToString, 3 data=raw layer bytes, 4 res=layer resolution}.
    // Layer enum order: Height, Splat, Biome, Topology, Alpha. Import validates name + size==current world size (faithful InvalidType/InvalidSize popups).
    PanelContainer _dataIoPanel; OptionButton _dioLayer; Label _dioStatus; int _dioLayerIx;
    static readonly string[] LayerIoNames = { "Height", "Splat", "Biome", "Topology", "Alpha" };

    void DataIoError(string t) { GD.Print("[dataio] ERROR " + t); ShowNotice("Terrain Data", t); }
    void ExportLayer(int lt)
    {
        if (_world == null) { DataIoError("no map loaded"); return; }
        byte[] data; int res;
        // .redata is Unity-orientation interop format (raw terrain array = the
        // .map blob). Our runtime arrays are row-reversed (negate-Z), so reverse each layer back to Unity on
        // export (clone first — never mutate the live arrays). Our own import reverses back, so a round-trip
        // stays byte-exact while external .redata files interop with the correct orientation.
        switch (lt)
        {
            case 0: { var b = new byte[_heightRaw.Length * 2]; Buffer.BlockCopy(_heightRaw, 0, b, 0, b.Length); ReverseRowsCellsInPlace(b, _heightRes, 1, 2); data = b; res = _heightRes; break; }
            case 1: { data = (byte[])_splat.Clone(); ReverseRowsCellsInPlace(data, _splatRes, 8, 1); res = _splatRes; break; }
            case 2: { data = (byte[])_biomeMap.data.Clone(); ReverseRowsCellsInPlace(data, _biomeRes, _biomeChannels, 1); res = _biomeRes; break; }
            case 3: { data = (byte[])_topoMap.data.Clone(); ReverseRowsCellsInPlace(data, _topoRes, 1, 4); res = _topoRes; break; }
            default: { data = (byte[])_alphaMap.data.Clone(); ReverseRowsCellsInPlace(data, _alphaRes, 1, 1); res = _alphaRes; break; }
        }
        if (data == null || data.Length == 0) { DataIoError($"nothing to export for {LayerIoNames[lt]}"); return; }
        var ed = new RustBuild.MapIO.ExportData { name = LayerIoNames[lt], size = (uint)_heightSize, data = data, res = res };
        string outPath = System.IO.Path.ChangeExtension(MapFile, null) + "_" + LayerIoNames[lt] + ".redata";
        try
        {
            using (var ms = new System.IO.MemoryStream())
            {
                ProtoBuf.Serializer.Serialize(ms, ed);
                ms.Position = 0;
                using var fs = System.IO.File.Create(outPath);
                RustBuild.MapIO.Lz4NetFraming.CompressAll(ms, fs);
            }
            GD.Print($"[dataio] exported {LayerIoNames[lt]} res={res} size={_heightSize} dataLen={data.Length} -> {outPath} ({new System.IO.FileInfo(outPath).Length} B)");
            if (_dioStatus != null) _dioStatus.Text = $"exported {LayerIoNames[lt]} ({new System.IO.FileInfo(outPath).Length} B)";
        }
        catch (Exception e) { GD.Print($"[dataio] export ERROR {e.Message}"); }
    }

    void ImportLayer(int lt, string path)
    {
        if (_world == null) { DataIoError("no map loaded"); return; }
        try
        {
            RustBuild.MapIO.ExportData ed;
            using (var fs = System.IO.File.OpenRead(path))
            using (var dec = new System.IO.MemoryStream(RustBuild.MapIO.Lz4NetFraming.DecompressAll(fs)))
                ed = ProtoBuf.Serializer.Deserialize<RustBuild.MapIO.ExportData>(dec);
            if (ed == null || ed.data == null || ed.data.Length == 0) { DataIoError("invalid .redata file"); return; }
            GD.Print($"[dataio] file name='{ed.name}' res={ed.res} size={ed.size} dataLen={ed.data.Length}");
            if (ed.name != LayerIoNames[lt]) { DataIoError($"This file holds the layer '{ed.name}', but the layer '{LayerIoNames[lt]}' is chosen."); return; }
            if (ed.size != (uint)_heightSize) { DataIoError($"This file is from a {ed.size} m map; the open map is {_heightSize} m."); return; }
            // .redata arrives in Unity orientation; reverse to our runtime (row-reversed) frame so
            // the downstream writes land at the correct world positions. Row-reverse is self-inverse, so this
            // pairs with ExportLayer's reverse and keeps our own export→import round-trip byte-exact.
            switch (lt)
            {
                case 0: ReverseRowsCellsInPlace(ed.data, _heightRes, 1, 2); break;
                case 1: ReverseRowsCellsInPlace(ed.data, _splatRes, 8, 1); break;
                case 2: { int ch = 5, br = (int)Math.Round(Math.Sqrt(ed.data.Length / 5.0)); if (br * br * 5 != ed.data.Length) { ch = 4; br = (int)Math.Round(Math.Sqrt(ed.data.Length / 4.0)); } ReverseRowsCellsInPlace(ed.data, br, ch, 1); break; }
                case 3: { int tr2 = (int)Math.Round(Math.Sqrt(ed.data.Length / 4.0)); ReverseRowsCellsInPlace(ed.data, tr2, 1, 4); break; }
                default: { int ar = (int)Math.Round(Math.Sqrt(ed.data.Length)); ReverseRowsCellsInPlace(ed.data, ar, 1, 1); break; }
            }
            switch (lt)
            {
                case 0: // Height: int16[res*res]
                {
                    if (ed.data.Length != _heightRaw.Length * 2) { DataIoError($"InvalidSize: height data {ed.data.Length} != expected {_heightRaw.Length * 2}"); return; }
                    var oldH = (short[])_heightRaw.Clone();
                    var newH = new short[_heightRaw.Length];
                    Buffer.BlockCopy(ed.data, 0, newH, 0, ed.data.Length);
                    _heightRaw = newH;
                    RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
                    HmImportPush(new DelegateOp("height import",
                        () => { _heightRaw = oldH; RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1); },
                        () => { _heightRaw = newH; RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1); }), "height import", _hmClear);   // HeightImportClear.cs
                    break;
                }
                case 1: // Splat: 8 planar byte layers
                {
                    if (_splat == null || ed.data.Length != _splat.Length) { DataIoError($"InvalidSize: splat data {ed.data.Length} != expected {_splat?.Length ?? 0}"); return; }
                    var oldS = _splat; var newS = ed.data;
                    _splat = newS; RebakeAlbedoRect(-_heightSize / 2 - 1, _heightSize / 2 + 1, -_heightSize / 2 - 1, _heightSize / 2 + 1);
                    Push(new DelegateOp("splat import",
                        () => { _splat = oldS; RebakeAlbedoRect(-_heightSize / 2 - 1, _heightSize / 2 + 1, -_heightSize / 2 - 1, _heightSize / 2 + 1); },
                        () => { _splat = newS; RebakeAlbedoRect(-_heightSize / 2 - 1, _heightSize / 2 + 1, -_heightSize / 2 - 1, _heightSize / 2 + 1); }));
                    break;
                }
                case 2: // Biome: 5 planar byte layers (blob replaced in place -> SaveMap passes it through)
                {
                    if (_biomeMap == null) { DataIoError("no biome blob"); return; }
                    var oldB = _biomeMap.data; _biomeMap.data = ed.data;
                    int br2 = (int)Math.Round(Math.Sqrt(ed.data.Length / 5.0));
                    if (br2 * br2 * 5 == ed.data.Length) { _biomeRes = br2; _biomeChannels = 5; }
                    else { br2 = (int)Math.Round(Math.Sqrt(ed.data.Length / 4.0)); if (br2 * br2 * 4 == ed.data.Length) { _biomeRes = br2; _biomeChannels = 4; } }
                    Push(new DelegateOp("biome import", () => { _biomeMap.data = oldB; }, () => { _biomeMap.data = ed.data; }));
                    break;
                }
                case 3: // Topology: int32 bitmask
                {
                    if (_topoMap == null) { DataIoError("no topology blob"); return; }
                    var oldT = _topoMap.data;
                    var newTopo = new int[ed.data.Length / 4];
                    Buffer.BlockCopy(ed.data, 0, newTopo, 0, newTopo.Length * 4);
                    var oldTopo = _topo; int oldTopoRes = _topoRes;
                    int tr2 = (int)Math.Round(Math.Sqrt(newTopo.Length));
                    _topoMap.data = ed.data; _topo = newTopo; if (tr2 * tr2 == newTopo.Length) _topoRes = tr2;
                    BuildWaterMesh();
                    Push(new DelegateOp("topology import",
                        () => { _topoMap.data = oldT; _topo = oldTopo; _topoRes = oldTopoRes; BuildWaterMesh(); },
                        () => { _topoMap.data = ed.data; _topo = newTopo; _topoRes = _topo != null && tr2 * tr2 == _topo.Length ? tr2 : _topoRes; BuildWaterMesh(); }));
                    break;
                }
                default: // Alpha: single byte plane
                {
                    if (_alphaMap == null) { DataIoError("no alpha blob"); return; }
                    var oldA = _alphaMap.data; _alphaMap.data = ed.data;
                    Push(new DelegateOp("alpha import", () => { _alphaMap.data = oldA; }, () => { _alphaMap.data = ed.data; }));
                    break;
                }
            }
            GD.Print($"[dataio] imported {LayerIoNames[lt]} from {System.IO.Path.GetFileName(path)} (undoable)");
            if (_dioStatus != null) _dioStatus.Text = $"imported {LayerIoNames[lt]}";
        }
        catch (Exception e) { GD.Print($"[dataio] import ERROR {e.Message}"); }
    }

    void DebugLayerIO()
    {
        ExportLayer(0);
        string p = System.IO.Path.ChangeExtension(MapFile, null) + "_Height.redata";
        float before = FullResHeight(0, 0);
        GD.Print($"[dataio] DEBUG h(0,0) baseline={before:F2}");
        DebugGenerate();   // regenerates height (changes it) — deterministic seed 12345
        GD.Print($"[dataio] DEBUG h(0,0) after-gen={FullResHeight(0, 0):F2}");
        ImportLayer(0, p);
        GD.Print($"[dataio] DEBUG h(0,0) after-import={FullResHeight(0, 0):F2} (expect == baseline {before:F2})");
    }

    string CmpRedata(string redataPath, byte[] origUnity, string label, int cell, int planes)
    {
        if (origUnity == null) return $"{label}=NO-ORIG";
        if (!System.IO.File.Exists(redataPath)) return $"{label}=NO-FILE";
        try
        {
            RustBuild.MapIO.ExportData ed;
            using (var fs = System.IO.File.OpenRead(redataPath))
            using (var dec = new System.IO.MemoryStream(RustBuild.MapIO.Lz4NetFraming.DecompressAll(fs)))
                ed = ProtoBuf.Serializer.Deserialize<RustBuild.MapIO.ExportData>(dec);
            if (ed?.data == null) return $"{label}=NO-DATA";
            if (ed.data.Length != origUnity.Length) return $"{label}=LEN({ed.data.Length} vs {origUnity.Length})";
            bool same = true;
            for (int i = 0; i < ed.data.Length; i++) if (ed.data[i] != origUnity[i]) { same = false; break; }
            if (same) return $"{label}=MATCH";
            var rev = (byte[])ed.data.Clone();
            ReverseRowsCellsInPlace(rev, (int)Math.Round(Math.Sqrt(ed.data.Length / (double)(cell * planes))), planes, cell);
            bool isRev = true;
            for (int i = 0; i < rev.Length; i++) if (rev[i] != origUnity[i]) { isRev = false; break; }
            return isRev ? $"{label}=ROWREVERSED" : $"{label}=DIFF";
        }
        catch (Exception e) { return $"{label}=ERR({e.Message})"; }
    }

    void BuildDataIoPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var panel = new PanelContainer { Name = "DataIO", Position = new Vector2(560, 470), CustomMinimumSize = new Vector2(244, 0), Visible = false };
        _uiLayer.AddChild(panel);
        _dataIoPanel = panel;
        var vb = new VBoxContainer();
        panel.AddChild(vb);
        vb.AddChild(new Label { Text = "Terrain Data (.redata)" });
        _dioLayer = new OptionButton();
        foreach (var n in LayerIoNames) _dioLayer.AddItem(n);
        _dioLayer.ItemSelected += ix => _dioLayerIx = (int)ix;
        vb.AddChild(_dioLayer);
        var hb = new HBoxContainer();
        vb.AddChild(hb);
        var bExp = new Button { Text = "Export" };
        bExp.Pressed += () => SlowOp("Exporting map data (.redata)", () => ExportLayer(_dioLayerIx));   // SlowOps.cs
        hb.AddChild(bExp);
        var bImp = new Button { Text = "Import" };
        bImp.Pressed += () =>
        {
            var fd = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Filters = new[] { "*.redata ; Map Data" }, Title = "Import map data" };
            string captured = LayerIoNames[_dioLayerIx];
            fd.FileSelected += f => { int lt = Array.IndexOf(LayerIoNames, captured); if (lt >= 0) SlowOp("Importing map data (.redata)", () => ImportLayer(lt, f)); };   // SlowOps.cs
            AddChild(fd); fd.PopupCentered(new Vector2I(800, 500));
        };
        hb.AddChild(bImp);
        _dioStatus = new Label { Text = "", Modulate = new Color(0.6f, 1f, 0.6f) };
        vb.AddChild(_dioStatus);
        var hmc = HmClearSection(1); hmc.Visible = _dioLayerIx == 0; vb.AddChild(hmc); _dioLayer.ItemSelected += ix => hmc.Visible = ix == 0;   // HeightImportClear.cs: Height only
    }

    // Merge Map panel: settings (source map, src/dst centers, size, 8 toggles) + Merge button.
    void BuildMergePanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _mergePanel = new PanelContainer { Name = "MergePanel", Position = new Vector2(560, 64), Size = new Vector2(280, Mathf.Min(vs.Y - 80, 620)), Visible = false };
        _uiLayer.AddChild(_mergePanel);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _mergePanel.AddChild(scroll);
        var box = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(box);
        box.AddChild(new Label { Text = "Merge Map" });
        var srcRow = new HBoxContainer();
        var srcBtn = new Button { Text = "Source map..." };
        srcBtn.Pressed += () =>
        {
            var dlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Source map", Filters = new[] { "*.map ; Rust Map" } };
            dlg.FileSelected += f => { _mergeSource = f; _mergeSrcLabel.Text = System.IO.Path.GetFileName(f); };
            AddChild(dlg);
            dlg.PopupCentered(new Vector2I(800, 600));
        };
        srcRow.AddChild(srcBtn);
        _mergeSrcLabel = new Label { Text = "(current map)", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        srcRow.AddChild(_mergeSrcLabel);
        box.AddChild(srcRow);
        var grid = new GridContainer { Columns = 2 };
        grid.AddChild(new Label { Text = "Src X" }); _mgSrcX = new LineEdit { Text = "0", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgSrcX);
        grid.AddChild(new Label { Text = "Src Z" }); _mgSrcZ = new LineEdit { Text = "0", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgSrcZ);
        grid.AddChild(new Label { Text = "Dst X" }); _mgDstX = new LineEdit { Text = "0", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgDstX);
        grid.AddChild(new Label { Text = "Dst Z" }); _mgDstZ = new LineEdit { Text = "0", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgDstZ);
        grid.AddChild(new Label { Text = "Size X" }); _mgSizeX = new LineEdit { Text = "1024", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgSizeX);
        grid.AddChild(new Label { Text = "Size Z" }); _mgSizeZ = new LineEdit { Text = "1024", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; grid.AddChild(_mgSizeZ);
        box.AddChild(grid);
        CheckButton Mk(string t, bool v) { var c = new CheckButton { Text = t, ButtonPressed = v }; box.AddChild(c); return c; }
        _mgH = Mk("Merge Height Map", true); _mgS = Mk("Merge Splat Map", true); _mgB = Mk("Merge Biome Map", true); _mgT = Mk("Merge Topology Map", true);
        _mgA = Mk("Merge Alpha Map", true); _mgP = Mk("Merge Prefabs", true); _mgPa = Mk("Merge Paths", true); _mgBL = Mk("Bilinear Interpolation", false);
        var mergeBtn = new Button { Text = "MERGE" };
        mergeBtn.Pressed += () => SlowOp("Merging map", DoMergeFromPanel);   // SlowOps.cs
        box.AddChild(mergeBtn);
        box.AddChild(new Label { Text = "Src / Dst: the centre of the area on the\nsource map and on this map (X, Z as shown\nin the position read-out)" });
    }

    float ParseF(LineEdit e, float fallback) => float.TryParse(e?.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : fallback;

    void DoMergeFromPanel()
    {
        foreach (var e in new[] { _mgSrcX, _mgSrcZ, _mgDstX, _mgDstZ, _mgSizeX, _mgSizeZ })
            if (float.IsNaN(ParseF(e, float.NaN))) { Notify($"Merge Map: \"{e.Text}\" is not a number.", LogError); return; }
        var st = new MergeSettings
        {
            sourcePath = string.IsNullOrEmpty(_mergeSource) ? MapFile : _mergeSource,
            srcCx = ParseF(_mgSrcX, 0f), srcCz = -ParseF(_mgSrcZ, 0f),   // Z is typed as shown everywhere (north +)
            dstCx = ParseF(_mgDstX, 0f), dstCz = -ParseF(_mgDstZ, 0f),
            sizeX = ParseF(_mgSizeX, 1024f), sizeZ = ParseF(_mgSizeZ, 1024f),
            height = _mgH.ButtonPressed, splat = _mgS.ButtonPressed, biome = _mgB.ButtonPressed, topology = _mgT.ButtonPressed,
            alpha = _mgA.ButtonPressed, prefabs = _mgP.ButtonPressed, paths = _mgPa.ButtonPressed, bilinear = _mgBL.ButtonPressed,
        };
        MergeWithPasswordAsync(st);   // MapPassword.cs: a protected source asks for its password first
    }

    // debug: rebuild the grouped hierarchy, then click the first type row (proves type→select-all→focus wiring headlessly)
    void DebugHierarchy()
    {
        RefreshHierarchy("");
        int types = _hierFiltered.Count;
        if (types > 0)
        {
            string path = _hierFiltered[0];
            int expect = 0;
            foreach (var i in instances)
                if (!i.Deleted && i.Node != null && i.Node.IsInsideTree() && (i.IsNew ? i.NewPath : pool.TryGet(i.Id)) == path) expect++;
            SelectInstancesOfPath(path);
            FocusSelected();
            bool ok = _selection.Count == expect && _selected != null;
            GD.Print($"[hier] types={types} first='{System.IO.Path.GetFileName(path)}' selected={_selection.Count}/{expect} ok={ok} cam=({_cam.GlobalPosition.X:F0},{_cam.GlobalPosition.Y:F0},{_cam.GlobalPosition.Z:F0})");
        }
        else GD.Print("[hier] types=0");
    }

    // Harness-testable Recent Files: report the persisted list + submenu item count, then reload the
    // current map via the recent path to prove the wiring (idempotent — reloads the same file).
    void DebugRecent()
    {
        int items = _recentMenu != null ? _recentMenu.ItemCount : -1;
        GD.Print($"[recent] count={_recentMaps.Count} submenuItems={items} current='{MapFile}'");
        for (int i = 0; i < _recentMaps.Count; i++)
            GD.Print($"[recent]   {i + 1}. {System.IO.Path.GetFileName(_recentMaps[i])} exists={System.IO.File.Exists(_recentMaps[i])}");
        // Reload the top recent entry (== current map on a fresh boot) through the menu handler.
        if (_recentMaps.Count > 0) OnMenuRecent(0);
        GD.Print($"[recent] after OnMenuRecent(0) MapFile='{MapFile}'");
    }

    // Harness-testable multi-select: select instances[0], select-all-of-its-type, batch-delete, report.
    // Undo (K) restores every instance; re-running shows the identical base count.
    void DebugMultiSelect()
    {
        if (instances.Count == 0) { GD.Print("[multi] no instances"); return; }
        // Pick the most-common prefab type so the batch genuinely spans many instances.
        var byPath = new Dictionary<string, int>();
        foreach (var i in instances) { if (i.Deleted) continue; var p = PathOf(i); if (string.IsNullOrEmpty(p)) continue; byPath.TryGetValue(p, out int c); byPath[p] = c + 1; }
        if (byPath.Count == 0) { GD.Print("[multi] no typed instances"); return; }
        string common = null; int best = -1;
        foreach (var kv in byPath) if (kv.Value > best) { best = kv.Value; common = kv.Key; }
        var first = instances.FirstOrDefault(i => !i.Deleted && PathOf(i) == common);
        if (first == null) { GD.Print("[multi] no live instance of common type"); return; }
        Select(first);
        int before = instances.Count(i => !i.Deleted);
        SelectAllOfType();
        int sel = _selection.Count;
        DeleteSelected();
        int after = instances.Count(i => !i.Deleted);
        GD.Print($"[multi] type='{System.IO.Path.GetFileName(common)}' selected={sel} live {before}->{after} undoDepth={_undoTop}");
    }

    void BeginPlace(string path)
    {
        IOEndModesForPlace();   // IOWireLook.cs: an armed prefab must not be placed as the IO/NPC/vehicle place type
        LibDisarmCustom();      // only one ghost at a time: arming a prefab leaves custom-group placement
        if (!string.Equals(_placePath, path, StringComparison.OrdinalIgnoreCase)) _placeYawOffset = 0f;
        if (!CbeAllows(path)) { CancelPlace(); return; }   // CopyPasteEditor.cs: only what the game can spawn in a base
        _placePath = path;
        _placeGo = bundles != null ? ResolveDataGo(path) : null;
        GD.Print($"[place] BeginPlace '{path}' resolved={_placeGo != null}");
        if (_placeGo == null) { CancelPlace(); _status.Text = "cannot resolve: " + System.IO.Path.GetFileName(path); return; }
        _status.Text = "Placing " + System.IO.Path.GetFileName(path) + " - click terrain (Esc cancel)";
        UpdatePreview(path);
        BuildGhost();
    }

    // Render the given prefab in the isolated preview viewport (own World3D — does not touch the map).
    void UpdatePreview(string path)
    {
        if (_previewVp == null || bundles == null) return;
        _previewPath = path;
        _previewRoot.RotationDegrees = new Vector3(0f, LibRotOf(path) * 90f, 0f);   // LibraryIcons.cs: per-prefab preview orientation
        foreach (var c in _previewRoot.GetChildren()) { _previewRoot.RemoveChild(c); c.Free(); }
        var go = ResolveDataGo(path);
        if (go == null) { GD.Print($"[preview] '{path}' unresolved"); LibPreviewRotSync(); return; }
        var node = PlacePrefab(go, path, Vector3.Zero, 0f);
        if (node == null) { GD.Print($"[preview] '{path}' no tree"); LibPreviewRotSync(); return; }
        _previewRoot.AddChild(node);
        var bounds = new GAABB(Vector3.Zero, Vector3.Zero);
        bool any = false;
        void Collect(Node n)
        {
            if (n is MeshInstance3D mi)
            {
                var wb = WorldAabb(mi);
                if (!any) { bounds = wb; any = true; }
                else
                {
                    var mn = VMin(bounds.Position, wb.Position);
                    var mx = VMax(bounds.End, wb.End);
                    bounds = new GAABB(mn, mx - mn);
                }
            }
            foreach (var ch in n.GetChildren()) Collect(ch);
        }
        Collect(node);
        if (!any) { GD.Print($"[preview] '{path}' no meshes"); LibPreviewRotSync(); return; }
        var center = bounds.Position + bounds.Size * 0.5f;
        float dist = Mathf.Max(bounds.Size.Length(), 0.5f) * 1.5f;
        var eye = center + new Vector3(dist * 0.5f, dist * 0.75f, dist * 0.5f);   // 3/4 top-down — flat monuments read well, profile still visible
        _previewCam.Position = eye;
        _previewCam.LookAt(center, Vector3.Up);   // unambiguous: rotate AT current position toward target (LookAtFromPosition semantics differ)
        int shown = 0;
        void Dump(Node n, int d)
        {
            if (shown < 12 && d <= 4)
            {
                if (n is MeshInstance3D m2 && m2.Mesh != null)
                { GD.Print($"[preview]   {new string(' ', d * 2)}{n.Name} surfaces={m2.Mesh.GetSurfaceCount()}"); shown++; }
                foreach (var ch in n.GetChildren()) Dump(ch, d + 1);
            }
        }
        Dump(node, 0);
        LibPreviewRotSync();
        GD.Print($"[preview] '{System.IO.Path.GetFileName(path)}' center={center} size={bounds.Size} dist={dist:F1} rot={LibRotOf(path) * 90}°");
    }

    void DebugPreview()
    {
        if (_allPaths == null || _allPaths.Count == 0) { GD.Print("[preview] library empty"); return; }
        var pick = _allPaths.FirstOrDefault(p => p.Contains("rock_quarry_small_b"))
                   ?? _allPaths.FirstOrDefault(p => p.Contains("bush_willow_snow_a"))
                   ?? _allPaths.FirstOrDefault(p => p.Contains("ferry_terminal"))
                   ?? _allPaths[System.Math.Min(6, _allPaths.Count - 1)];
        BeginPlace(pick);
        GD.Print($"[preview] DEBUG previewing '{pick}'");
    }















    // Re-run the world-space albedo bake with the current UseSplatPalette/PaletteDetail and refresh the
    // terrain texture live (no reload) — for A/B comparing palette vs raw-texture terrain color.
    // Re-bake the terrain splat textures at the current _terrainBakeRes and push them into the live
    // terrain material (the mesh UV0 is world→[0,1] so the mesh itself never needs rebuilding).
    void RebakeTerrainTextures()
    {
        if (_terrainSplatMat != null)
        {
            UpdateShaderTerrainTextures();
            if (_layerViewOn) { _lvAlbedo = _albedoTex; _lvNormal = _normalTex; _lvRough = _lvAO = _realTerrainMask ? _maskTex : null; SetLayerView(_layerViewMode); }
            return;
        }
        if (_layerAlbedo == null) return;
        BakeTerrainAlbedo();
        _realTerrainTex = _albedoTex != null; _realTerrainNrm = _normalTex != null; _realTerrainMask = _maskTex != null;
        if (_terrainMat != null)
        {
            if (_realTerrainTex) _terrainMat.AlbedoTexture = _albedoTex;
            if (_realTerrainNrm) _terrainMat.NormalTexture = _normalTex;
            if (_realTerrainMask) { _terrainMat.RoughnessTexture = _maskTex; _terrainMat.AOTexture = _maskTex; }
        }
        // If a layer debug view is active, refresh its cached real textures (rebake made new ones)
        // and re-apply the overlay so the rebake doesn't clobber it.
        if (_layerViewOn)
        {
            _lvAlbedo = _albedoTex; _lvNormal = _normalTex;
            _lvRough = _lvAO = _realTerrainMask ? _maskTex : null;
            SetLayerView(_layerViewMode);
        }
    }

    // ---- Terrain layer debug view (false-color overlays) ------------------------------------
    static bool IsPo2(int n) => n > 0 && (n & (n - 1)) == 0;
    static Color TopoColor(int bits)
    {
        if ((bits & 128) != 0) return new Color(0.05f, 0.20f, 0.60f);    // Ocean
        if ((bits & 262144) != 0) return new Color(0.02f, 0.10f, 0.40f); // Offshore
        if ((bits & 256) != 0) return new Color(0.30f, 0.60f, 0.90f);    // Oceanside
        if ((bits & 16384) != 0) return new Color(0.10f, 0.85f, 0.95f);  // River
        if ((bits & 65536) != 0) return new Color(0.10f, 0.55f, 0.75f);  // Lake
        if ((bits & 32768) != 0) return new Color(0.45f, 0.80f, 0.85f);  // Riverside
        if ((bits & 131072) != 0) return new Color(0.55f, 0.85f, 0.80f); // Lakeside
        if ((bits & 8192) != 0) return new Color(0.20f, 0.50f, 0.20f);   // Swamp
        return new Color(0.16f, 0.16f, 0.16f);                           // land
    }

    // Build a false-color Image for the given layer mode (1=Splat dominant layer, 2=Biome ch0,
    // 3=Alpha grayscale, 4=Topology bitmask). Baked at each layer's native res (world→[0,1] UV).
    Image BakeLayerViewImage(int mode)
    {
        if (mode == 1 && _splat != null && _splatRes >= 2)
        {
            int sr = _splatRes, plane = sr * sr;
            var img = Image.CreateEmpty(sr, sr, false, Image.Format.Rgba8);
            for (int r = 0; r < sr; r++)
                for (int c = 0; c < sr; c++)
                {
                    int idx = r * sr + c, best = 0; int bv = 0;
                    for (int j = 0; j < 8; j++) { int v = _splat[j * plane + idx]; if (v > bv) { bv = v; best = j; } }
                    var p = LayerPalette[best];
                    img.SetPixel(c, r, new Color(p[0], p[1], p[2]));
                }
            return img;
        }
        if (mode == 2 && _biomeMap?.data != null && _biomeRes >= 2)
        {
            int br = _biomeRes; var data = _biomeMap.data;
            var img = Image.CreateEmpty(br, br, false, Image.Format.Rgba8);
            for (int r = 0; r < br; r++)
                for (int c = 0; c < br; c++)
                {
                    int v = data[r * br + c];
                    img.SetPixel(c, r, Color.FromHsv(v / 255f * 0.66f, 0.9f, 0.95f));
                }
            return img;
        }
        if (mode == 3 && _alphaMap?.data != null && _alphaRes >= 2)
        {
            int ar = _alphaRes; var data = _alphaMap.data;
            var img = Image.CreateEmpty(ar, ar, false, Image.Format.Rgba8);
            for (int r = 0; r < ar; r++)
                for (int c = 0; c < ar; c++)
                {
                    float v = data[r * ar + c] / 255f;
                    img.SetPixel(c, r, new Color(v, v, v));
                }
            return img;
        }
        if (mode == 4 && _topo != null && _topoRes >= 2)
        {
            int tr = _topoRes;
            var img = Image.CreateEmpty(tr, tr, false, Image.Format.Rgba8);
            for (int r = 0; r < tr; r++)
                for (int c = 0; c < tr; c++)
                    img.SetPixel(c, r, TopoColor(_topo[r * tr + c]));
            return img;
        }
        if (mode == 5 && _activeCustomTopo >= 0 && _activeCustomTopo < _customTopo.Count)
        {
            var L = _customTopo[_activeCustomTopo];
            if (L.grid != null && L.res >= 2)
            {
                int cr = L.res;
                var img = Image.CreateEmpty(cr, cr, false, Image.Format.Rgba8);
                for (int r = 0; r < cr; r++)
                    for (int c = 0; c < cr; c++)
                    {
                        int bits = L.grid[r * cr + c];
                        if (bits == 0) { img.SetPixel(c, r, new Color(0.08f, 0.08f, 0.08f)); continue; }
                        int bit = 0; int t = bits; while ((t & 1) == 0) { t >>= 1; bit++; }   // lowest set bit
                        img.SetPixel(c, r, CustopBitColor(L, bit));   // CustomTopoNames.cs: the bit's colour (default hue when unnamed)
                    }
                return img;
            }
        }
        return null;
    }

    public void SetLayerView(int mode)
    {
        if (_terrainMat == null) return;
        if (mode == 0)
        {
            if (_layerViewOn)
            {
                _terrainMat.AlbedoTexture = _lvAlbedo;
                _terrainMat.AlbedoTextureForceSrgb = _lvForceSrgb;
                _terrainMat.Transparency = _lvTransparency;
                _terrainMat.AlphaScissorThreshold = _lvAlphaScissor;
                _terrainMat.NormalEnabled = _lvNormalEnabled;
                _terrainMat.NormalTexture = _lvNormal;
                _terrainMat.RoughnessTexture = _lvRough;
                _terrainMat.AOTexture = _lvAO;
                _terrainMat.VertexColorUseAsAlbedo = _lvVertexColor;
                _layerViewOn = false;
                ApplyTerrainChunkMaterial(); // restore splat-shader material on chunks when in shader mode
            }
            _layerViewMode = 0;
            GD.Print("[layerview] off");
            return;
        }
        var img = BakeLayerViewImage(mode);
        if (img == null) { GD.Print($"[layerview] mode {mode} unavailable (no data)"); return; }
        if (IsPo2(img.GetWidth())) img.GenerateMipmaps();
        var tex = ImageTexture.CreateFromImage(img);
        if (!_layerViewOn)
        {
            _lvAlbedo = _terrainMat.AlbedoTexture; _lvForceSrgb = _terrainMat.AlbedoTextureForceSrgb;
            _lvTransparency = _terrainMat.Transparency; _lvAlphaScissor = _terrainMat.AlphaScissorThreshold;
            _lvNormalEnabled = _terrainMat.NormalEnabled; _lvNormal = _terrainMat.NormalTexture;
            _lvRough = _terrainMat.RoughnessTexture; _lvAO = _terrainMat.AOTexture;
            _lvVertexColor = _terrainMat.VertexColorUseAsAlbedo;
            _layerViewOn = true;
        }
        _terrainMat.AlbedoTexture = tex;
        _terrainMat.AlbedoTextureForceSrgb = true;
        _terrainMat.Transparency = BaseMaterial3D.TransparencyEnum.Disabled;
        _terrainMat.NormalEnabled = false;
        _terrainMat.RoughnessTexture = null;
        _terrainMat.AOTexture = null;
        _terrainMat.VertexColorUseAsAlbedo = false;
        _layerViewMode = mode;
        if (_terrainSplatMat != null && !_layerViewOn) { } // no-op guard
        ApplyTerrainChunkMaterial(); // chunks must render the StandardMaterial3D overlay (false colors), not the splat shader
        GD.Print($"[layerview] mode={mode} ({img.GetWidth()}²)");
    }

    // Cycle Off→Splat→Biome→Alpha→Topology→Custom Topo→Off (View menu). Skips modes with no data.
    public void CycleLayerView()
    {
        for (int step = 1; step <= 5; step++)
        {
            int m = (_layerViewMode + step) % 6;
            if (m == 0) { SetLayerView(0); return; }
            if (BakeLayerViewImage(m) != null) { SetLayerView(m); return; }
        }
        SetLayerView(0);
    }


    public void SetTerrainBakeRes(int res)
    {
        if (res == _terrainBakeRes) return;
        _terrainBakeRes = res; SavePrefs();
        if (_layerAlbedo != null) { var sw = System.Diagnostics.Stopwatch.StartNew(); RebakeTerrainTextures(); GD.Print($"[bake] terrain res={_bakeRes} in {sw.ElapsedMilliseconds}ms"); }
    }







    // Shared helper for the erosion-op verifiers: write seeded ±8m noise over a 60m region centred on world
    // (300,300), run one SculptAt stroke-frame of `op`, measure a caller-supplied stat before/after, restore.
    void SculptOpNoiseTest(int op, System.Func<int, int, int, float, double> stat, string tag, string want)
    {
        if (_heightRaw == null) { GD.Print($"[{tag}] no height data"); return; }
        int res = _heightRes; float mps = _heightSize / (res - 1f); float half = _heightSize * 0.5f;
        float tx = 300f, tz = 300f; int ci = (int)((tz + half) / mps), cj = (int)((tx + half) / mps);
        int r = (int)(60f / mps), W = 2 * r + 1;
        var orig = new short[W * W];
        for (int a = -r; a <= r; a++) for (int b = -r; b <= r; b++) orig[(a + r) * W + (b + r)] = _heightRaw[(ci + a) * res + (cj + b)];
        void Restore() { for (int a = -r; a <= r; a++) for (int b = -r; b <= r; b++) _heightRaw[(ci + a) * res + (cj + b)] = orig[(a + r) * W + (b + r)]; }
        var rng = new System.Random(4242);
        for (int a = -r; a <= r; a++) for (int b = -r; b <= r; b++)
        {
            float hgt = 50f + (float)(rng.NextDouble() * 16 - 8);
            _heightRaw[(ci + a) * res + (cj + b)] = (short)System.Math.Clamp((hgt - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
        }
        RecomputeDecimated();
        double before = stat(ci, cj, r, 0f);
        float savedStrength = _sculptStrength, savedRadius = _sculptRadius; int savedOp = _sculptOp;
        _sculptStrength = 100f; _sculptRadius = 60f; _sculptOp = op;
        SculptAt(tx, tz, 0f);   // single stroke-frame, no commit (no undo push)
        double after = stat(ci, cj, r, 0f);
        _sculptOp = savedOp; _sculptStrength = savedStrength; _sculptRadius = savedRadius;
        Restore(); RecomputeDecimated();
        int jmin = System.Math.Max(0, (cj - r) / (Step * Chunk)), jmax = System.Math.Min(_chunksX - 1, (cj + r) / (Step * Chunk));
        int imin = System.Math.Max(0, (ci - r) / (Step * Chunk)), imax = System.Math.Min(_chunksX - 1, (ci + r) / (Step * Chunk));
        for (int cz = imin; cz <= imax; cz++) for (int cx = jmin; cx <= jmax; cx++) RebuildChunk(cx, cz);
        GD.Print($"[{tag}] {before:F2}->{after:F2} ({want})");
    }





    // Heightmap surface normal at a world point (central differences) — used by align-to-normal placement.
    Vector3 TerrainNormal(Vector3 p, float eps = 1f)
    {
        float hl = SampleTerrain(p.X - eps, p.Z), hr = SampleTerrain(p.X + eps, p.Z);
        float hd = SampleTerrain(p.X, p.Z - eps), hu = SampleTerrain(p.X, p.Z + eps);
        var n = new Vector3(hl - hr, 2f * eps, hd - hu);
        return n.LengthSquared() < 1e-9f ? Vector3.Up : n.Normalized();
    }

    // Placement snap: grid-snap origin X/Z, snap yaw to a step, optionally orient up to terrain normal.
    // Applied to the placement transform (and ghost) so placed prefabs land on a tidy grid / consistent heading.
    void ApplyPlacementSnap(ref GTransform xf, Vector3 hit)
    {
        bool onPrefab = _placeOnPrefab; _placeOnPrefab = false;   // PlaceOnPrefabs.cs: set by the ray just before
        if (_gridSnapM > 0f)
            xf.Origin = new Vector3(Mathf.Round(xf.Origin.X / _gridSnapM) * _gridSnapM, xf.Origin.Y,
                                    Mathf.Round(xf.Origin.Z / _gridSnapM) * _gridSnapM);
        float yaw = Mathf.Atan2(xf.Basis.Z.X, xf.Basis.X.X);   // radians; matches the yawOut recovery in PlaceAt
        if (_rotSnapDeg > 0f)
        {
            float step = Mathf.DegToRad(_rotSnapDeg);
            yaw = Mathf.Round(yaw / step) * step;
        }
        if (_alignNormal)
        {
            // on a monument / prefab surface (PlaceOnPrefabs.cs), not the terrain: stand upright, not tilted to the slope under it
            Vector3 y = onPrefab ? Vector3.Up : TerrainNormal(hit);
            Vector3 fwd = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
            Vector3 f = fwd - y * fwd.Dot(y);
            if (f.LengthSquared() < 1e-6f) f = new Vector3(1f, 0f, 0f) - y * y.X;
            f = f.Normalized();
            Vector3 x = f.Cross(y).Normalized();
            Vector3 z = x.Cross(y).Normalized();
            xf.Basis = new Basis(x, y, z);
        }
        else
            xf.Basis = Basis.FromEuler(Vector3.Up * yaw);
        LockPlaceSnap(ref xf);   // DoorLocks.cs: a lock snaps onto a door's lock slot
        HangLiftSnap(ref xf);   // TopPivotItems.cs: lift prefabs whose parts hang below the pivot
    }


    void PlaceAt(Vector2 mouse)
    {
        if (_placeGo == null || _cam == null) { GD.Print("[place] PlaceAt no-go/goal"); return; }
        var o = _cam.ProjectRayOrigin(mouse);
        var d = _cam.ProjectRayNormal(mouse);
        if (!PlaceRay(o, d, out var hit)) { _status.Text = "no terrain under cursor"; GD.Print($"[place] no terrain from o={o} d={d}"); return; }
        float yaw = Mathf.RadToDeg(_yaw) + _placeYawOffset;
        var rootXf = new GTransform(Basis.FromEuler(Vector3.Up * Mathf.DegToRad(yaw)), hit);
        ApplyPlacementSnap(ref rootXf, hit);
        if (EntPlaceAt(rootXf)) return;   // NPC spawner / vehicle → entity record (EntityProxies.cs)
        if (IsMonumentMarker(_placePath)) { PlaceMonumentMarker(rootXf, _placePath); return; }   // MonumentMap.cs: blue pin, scale 1
        if (_socketSnap) rootXf = SnapToSocket(rootXf, _placePath, hit);
        if (IsTriggerVolume(_placePath)) { PlaceVolume(rootXf); return; }   // trigger/volume prefabs are mesh-less → placed as a gizmo box
        float yawOut = Mathf.RadToDeg(Mathf.Atan2(rootXf.Basis.Z.X, rootXf.Basis.X.X));
        var node = PlacePrefab(_placeGo, _placePath, rootXf.Origin, yawOut);
        if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, _placePath);   // vol25: nothing to draw -> marker (+ collider shape, InvisiblePrefabs.cs)
        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); _status.Text = "prefab has no mesh"; GD.Print("[place] prefab produced no mesh"); return; }
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
        instances.Add(ins);
        _newPlacements.Add(_placePath);
        _status.Text = "placed " + System.IO.Path.GetFileName(_placePath) + $" at ({rootXf.Origin.X:F0},{rootXf.Origin.Y:F0},{-rootXf.Origin.Z:F0})  total new={_newPlacements.Count}";
        GD.Print($"[place] PLACED {_placePath} at ({rootXf.Origin.X:F1},{rootXf.Origin.Y:F1},{rootXf.Origin.Z:F1}) yaw={yawOut:F1} totalNew={_newPlacements.Count}");
        Push(new PlaceOp(this, ins, world));
        PrefabTerrainAfterPlace(ins);   // optional monument terrain stamp (pref), merged into this undo step
    }

    void CancelPlace() { _placePath = null; _placeGo = null; _placeYawOffset = 0f; ClearGhost(); if (_status != null) _status.Text = ""; }

    // All modding trigger/volume prefabs (water_culling_volume, water_trigger, terrain_trigger,
    // invisible_collider, prevent_building_*, …) are mesh-less boxes/spheres. They are shown as
    // gizmos and lets you place/size them; here we place them as a translucent unit-cube node whose
    // node-scale IS the volume size (matches PrefabData.scale → OBB half-extents = scale/2 on reload).
    static bool IsTriggerVolume(string p) => p != null && p.Contains("volumes_and_triggers");
    StandardMaterial3D _volGizmoMat;
    StandardMaterial3D VolGizmoMat() => _volGizmoMat ??= new StandardMaterial3D
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        AlbedoColor = new Color(0.35f, 0.75f, 1f, 0.18f),
        EmissionEnabled = true,
        Emission = new Color(0.1f, 0.4f, 0.7f),
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        VertexColorUseAsAlbedo = false,
    };
    MeshInstance3D BuildVolumeGizmo(Vector3 size)
    {
        var box = new BoxMesh { Size = Vector3.One };   // unit cube; node-scale sets the real size
        return new MeshInstance3D { Mesh = box, MaterialOverride = VolGizmoMat(), Name = "Volume", Visible = _volumesVisible };
    }
    void PlaceVolume(GTransform xf)
    {
        var node = BuildVolumeGizmo(_volDefaultSize);
        node.GlobalTransform = new GTransform(xf.Basis, xf.Origin);
        node.Scale = _volDefaultSize;
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
        instances.Add(ins);
        _newPlacements.Add(_placePath);
        RebuildWaterCullVolumes();
        BuildWaterMesh();
        _status.Text = "placed volume " + System.IO.Path.GetFileName(_placePath) + $" size=({_volDefaultSize.X:F0},{_volDefaultSize.Y:F0},{_volDefaultSize.Z:F0})  (resize via transform editor)";
        GD.Print($"[place] VOLUME {_placePath} at ({xf.Origin.X:F1},{xf.Origin.Y:F1},{xf.Origin.Z:F1}) size={_volDefaultSize} cullVolumes={_waterCullVolumes.Count}");
        Push(new PlaceOp(this, ins, world));
    }
    Vector3 _volDefaultSize = new Vector3(20, 20, 20);

}
