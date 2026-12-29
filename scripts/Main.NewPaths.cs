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
    // ---- create-new-path --------------------------------------------------------------------
    void StartNewPath()
    {
        DeselectPath(); Select(null); CancelPlace();
        _newPathMode = true;
        _draftNodes = new List<RustBuild.MapIO.VectorData>();
        _draftMesh = new MeshInstance3D
        {
            Name = "DraftPath",
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.3f, 1f, 0.5f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                NoDepthTest = true,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _pathsRoot?.AddChild(_draftMesh);
        GD.Print($"[newpath] mode ON — click terrain to add '{_newPathType}' nodes, Enter finish, Esc cancel, N type");
        UpdatePathStatus();
    }

    void CancelNewPath()
    {
        _newPathMode = false;
        if (_draftMesh != null) { _draftMesh.QueueFree(); _draftMesh = null; }
        _draftNodes = null;
        UpdatePathStatus();
    }

    void AddDraftNode(Vector2 mouse)
    {
        if (_cam == null || _draftNodes == null) return;
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(from, dir, out var hit)) { GD.Print("[newpath] no terrain under cursor"); return; }
        // Godot world → Unity node: x = X, z = -Z (Z-flip); y = terrain height at that point
        _draftNodes.Add(new RustBuild.MapIO.VectorData { x = hit.X, y = SampleTerrain(hit.X, hit.Z), z = -hit.Z });
        UpdateDraftMesh();
        GD.Print($"[newpath] node {_draftNodes.Count} at unity({hit.X:F1}, {hit.Y:F1}, {-hit.Z:F1})");
    }

    void UpdateDraftMesh()
    {
        if (_draftMesh == null || _draftNodes == null) return;
        if (_draftNodes.Count < 2) return;
        var tmp = new RustBuild.MapIO.PathData { name = _newPathType, width = 12f, meshOffset = 0f, nodes = _draftNodes.ToArray() };
        var am = BuildRibbon(tmp, out _);
        if (am != null) _draftMesh.Mesh = am;
    }

    string NextPathName()
    {
        int n = 0;
        if (_world?.paths != null)
            foreach (var p in _world.paths)
                if (!string.IsNullOrEmpty(p.name) && p.name.StartsWith(_newPathType, StringComparison.Ordinal)) n++;
        return $"{_newPathType} {n}";
    }

    void FinishNewPath()
    {
        if (PathEdFinishDraft()) { UpdatePathStatus(); return; }   // PathMapReset.cs: standard defaults + real meshes for every type
        if (_draftNodes == null || _draftNodes.Count < 2)
        {
            GD.Print($"[newpath] need >=2 nodes (have {_draftNodes?.Count ?? 0}) — cancelled");
            CancelNewPath();
            return;
        }
        // Ocean/APC paths are stored in ENTITY BLOBS (oceanpathpoints / bradleypathpoints), not PathData.paths.
        // OceanPath is a singleton — refuse a second one.
        if (_newPathType == "Ocean" || _newPathType == "APC")
        {
            bool ocean = _newPathType == "Ocean";
            if (ocean && _oceanViz != null)
            {
                GD.Print("[newpath] an ocean path already exists (only one allowed) — cancelled");
                CancelNewPath();
                return;
            }
            int kind = ocean ? 1 : 2;
            var bpd = new RustBuild.MapIO.PathData
            {
                name = ocean ? "Ocean path" : $"APC path {_apcVizes.Count}",
                spline = true, start = false, end = false,
                width = ocean ? 6f : 3f, meshOffset = 0f, terrainOffset = 0f,
                nodes = _draftNodes.ToArray(),
            };
            var bpv = AddBlobPathViz(bpd, kind, null, ocean ? -1 : _apcVizes.Count);
            if (ocean) { _oceanViz = bpv; _oceanDirty = true; }
            else { _apcVizes.Add(bpv); _apcDirty = true; }
            if (_draftMesh != null) { _draftMesh.QueueFree(); _draftMesh = null; }
            _draftNodes = null;
            _newPathMode = false;
            Push(new BlobPathOp(this, bpv, kind));
            GD.Print($"[newpath] created '{bpd.name}' nodes={bpd.nodes.Length} width={bpd.width} (blob path) — press F5 to save");
            return;
        }
        var pd = new RustBuild.MapIO.PathData
        {
            name = NextPathName(),
            spline = _newPathType != "Powerline", // roads/rivers/rail are splines; powerlines are straight (matches Rust)
            start = false, end = false,
            width = _newPathType == "Road" ? 12f : _newPathType == "River" ? 6f : _newPathType == "Rail" ? 4f : 0f,
            meshOffset = 0f, terrainOffset = 0f,
            nodes = _draftNodes.ToArray(),
        };
        _world.paths.Add(pd);
        var am = BuildRibbon(pd, out var bounds);
        var mi = new MeshInstance3D
        {
            Name = $"Path_{pd.name}_{_pathCount}",
            Mesh = am,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = PathColor(pd.name),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = pd, Mesh = mi, Index = _world.paths.Count - 1, Bounds = bounds };
        _pathVizes.Add(pv);
        _pathCount++;
        // tear down the draft, then push undo (removes this path on undo)
        if (_draftMesh != null) { _draftMesh.QueueFree(); _draftMesh = null; }
        _draftNodes = null;
        _newPathMode = false;
        Push(new NewPathOp(this, pv));
        GD.Print($"[newpath] created '{pd.name}' nodes={pd.nodes.Length} width={pd.width} spline={pd.spline} — press F5 to save");
        UpdatePathStatus();
    }

    // debug: create a new path from explicit Unity-space nodes (no pixel clicking) to verify create+save headlessly
    void DebugNewPath()
    {
        int before = _world?.paths?.Count ?? 0;
        StartNewPath();
        _newPathType = "Road"; _newPathTypeIx = 0;
        // a small triangle-ish path near the map centre (Unity coords)
        _draftNodes.Add(new RustBuild.MapIO.VectorData { x = -100f, y = SampleTerrain(100f, -100f), z = -100f });
        _draftNodes.Add(new RustBuild.MapIO.VectorData { x = 0f, y = SampleTerrain(0f, 0f), z = 0f });
        _draftNodes.Add(new RustBuild.MapIO.VectorData { x = 100f, y = SampleTerrain(-100f, 100f), z = 100f });
        UpdateDraftMesh();
        FinishNewPath();
        int after = _world?.paths?.Count ?? 0;
        GD.Print($"[newpath] DEBUG create: paths {before}->{after} (undo with K, redo with L)");
    }

    // debug: replace every instance of the most-common placed path with the 2nd-most-common (verifies replace-all + undo headlessly)
    void DebugReplace()
    {
        var counts = new Dictionary<string, int>();
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (string.IsNullOrEmpty(p)) continue;
            counts[p] = counts.TryGetValue(p, out var c) ? c + 1 : 1;
        }
        if (counts.Count < 2) { GD.Print("[replace] DEBUG: need >=2 distinct placed paths"); return; }
        var ordered = counts.OrderByDescending(kv => kv.Value).ToList();
        string source = ordered[0].Key, target = ordered[1].Key;
        int srcBefore = ordered[0].Value, tgtBefore = ordered[1].Value;
        int n = ReplaceAllInstances(source, target);
        int srcAfter = 0, tgtAfter = 0;
        foreach (var ins in instances)
        {
            if (ins.Deleted) continue;
            string p = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
            if (p == source) srcAfter++; else if (p == target) tgtAfter++;
        }
        GD.Print($"[replace] DEBUG '{System.IO.Path.GetFileName(source)}'({srcBefore}->{srcAfter}) -> '{System.IO.Path.GetFileName(target)}'({tgtBefore}->{tgtAfter}) replaced={n} (undo K, redo L)");
    }

    // debug: select the densest path and move node[0] by +delta in Unity X (verifies edit+rebuild+save headlessly)
    void DebugPathEdit(float delta)
    {
        PathViz best = null; int bn = -1;
        foreach (var pv in _pathVizes) { int n = pv.Data.nodes?.Length ?? 0; if (n > bn) { bn = n; best = pv; } }
        if (best == null) { GD.Print("[pathedit] no paths"); return; }
        SelectPath(best);
        _selNode = 0;
        var n0 = best.Data.nodes[0];
        float bx = n0.x;
        n0.x += delta;
        RebuildPathViz(best);
        _nodeWorld[0] = NodeWorldPos(best, n0);
        _handleMM.Multimesh.SetInstanceTransform(0, new GTransform(Basis.Identity, _nodeWorld[0]));
        GD.Print($"[pathedit] '{best.Data.name}' node0 x {bx:F1}->{n0.x:F1} (d={delta}) handles={_nodeWorld.Count} — press F5 to save");
    }


    void DebugRoadPreview()
    {
        if (_roadPreviewOn) { ClearRoadPreview(); GD.Print("[road] preview off"); return; }
        if (_selPath == null)
        {
            PathViz best = null; int bn = -1;
            foreach (var pv in _pathVizes) { int n = pv.Data.nodes?.Length ?? 0; if (n > bn) { bn = n; best = pv; } }
            if (best == null) { GD.Print("[road] no paths"); return; }
            SelectPath(best);
        }
        ToggleRoadPreview();
    }


    static Color PathColor(string name)
    {
        if (string.IsNullOrEmpty(name)) return new Color(0.7f, 0.7f, 0.3f);
        string n = name.ToLowerInvariant();
        if (n.Contains("river")) return new Color(0.15f, 0.35f, 0.6f);
        if (n.Contains("ocean")) return new Color(0.1f, 0.5f, 0.6f);
        if (n.Contains("power")) return new Color(0.9f, 0.8f, 0.2f);
        if (n.Contains("rail")) return new Color(0.3f, 0.28f, 0.26f);
        if (n.Contains("road")) return new Color(0.55f, 0.5f, 0.42f);
        return new Color(0.7f, 0.55f, 0.3f);
    }

    // Rebuild decimated float grid _terrH (world Y) from full-res _heightRaw (int16). Cheap: samples^2 reads.
    void RecomputeDecimated()
    {
        _editRev++;
        int samples = _terrSamples, res = _heightRes;
        RecomputeDecimatedRows(0, samples - 1, 0, samples - 1);
        _terrHRev++;
    }
    void RecomputeDecimatedRows(int s0, int s1, int t0, int t1)
    {
        int samples = _terrSamples, res = _heightRes; var to = _terrH; var raw = _heightRaw;
        void Row(int i) { int src = i * Step * res; for (int j = t0; j <= t1; j++) to[i * samples + j] = YOff + raw[src + j * Step] / 32766f * MaxH; }
        if ((long)(s1 - s0 + 1) * (t1 - t0 + 1) < 65536) for (int i = s0; i <= s1; i++) Row(i);
        else System.Threading.Tasks.Parallel.For(s0, s1 + 1, Row);
    }
    // A brush changed the heights i0..i1 × j0..j1 only.
    void RecomputeDecimated(int i0, int i1, int j0, int j1)
    {
        int n = _terrSamples - 1;
        _editRev++;
        RecomputeDecimatedRows(System.Math.Clamp(i0 / Step, 0, n), System.Math.Clamp(i1 / Step + 1, 0, n), System.Math.Clamp(j0 / Step, 0, n), System.Math.Clamp(j1 / Step + 1, 0, n));
        _terrHRev++;
    }
    // Counts the height grid's rebuilds. Paint strokes rebuild chunk meshes too, without it: what depends on the heights alone
    // (road and rail meshes, the terrain occluder, the height texture) compares this and leaves paint strokes alone.
    int _terrHRev;

    // Regenerate one terrain chunk mesh from _terrH. Creates the MeshInstance3D on first call.
    void RebuildChunk(int cx, int cz)
    {
        int samples = _terrSamples; float scale = _terrScale, half = _terrHalf;
        int x0 = cx * Chunk, z0 = cz * Chunk;
        int nx = System.Math.Min(Chunk, samples - 1 - x0), nz = System.Math.Min(Chunk, samples - 1 - z0);
        if (nx <= 0 || nz <= 0) return;
        var h = _terrH;
        int vs = (nx + 1) * (nz + 1);
        ChunkBufs(vs, out var verts, out var cols, out var norms, out var uvs);   // PerfEdit.cs: reused (copied into the mesh below)
        float hs = _heightSize, hh = _heightSize * 0.5f;
        System.Threading.Tasks.Parallel.For(0, nz + 1, i =>   // terrain11: rows in parallel (big brushes rebuild every chunk each frame)
            {
            for (int j = 0; j <= nx; j++)
            {
                int gi = z0 + i, gj = x0 + j, k = i * (nx + 1) + j;
                float y = h[gi * samples + gj];
                int s2 = 2;
                float hl = h[gi * samples + System.Math.Max(0, gj - s2)], hr = h[gi * samples + System.Math.Min(samples - 1, gj + s2)];
                float hd = h[System.Math.Max(0, gi - s2) * samples + gj], hu = h[System.Math.Min(samples - 1, gi + s2) * samples + gj];
                float cell = scale * s2;
                var n = new Vector3((hl - hr) / (2 * cell), 1f, (hd - hu) / (2 * cell));
                n = n.LengthSquared() > 0 ? n.Normalized() : Vector3.Up;
                float wx = -half + gj * scale, wz = -half + gi * scale;
                verts[k] = new Vector3(wx, y, wz);
                norms[k] = n;
                cols[k] = SplatColor(wx, wz, TerrainColor(y, n.Y));
                uvs[k] = new Vector2((wx + hh) / hs, (wz + hh) / hs); // world -> [0,1] over map size (bake lookup)
            }
            });
        var idx = ChunkIdx(nx, nz);   // PerfEdit.cs: the same for every chunk of this size (clockwise from above)
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Normal] = norms;
        arr[(int)Mesh.ArrayType.Color] = cols;
        arr[(int)Mesh.ArrayType.TexUV] = uvs;
        arr[(int)Mesh.ArrayType.Index] = idx;
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        if (_chunks[cx, cz] == null)
            _chunks[cx, cz] = new MeshInstance3D { MaterialOverride = (Godot.Material)_terrainSplatMat ?? _terrainMat, Name = $"TChunk_{cx}_{cz}" };
        MeshSwap(_chunks[cx, cz], am);
        if (_chunks[cx, cz].GetParent() == null) _terrainRoot.AddChild(_chunks[cx, cz]);
        TerrLodQueue(cx, cz, am, arr);   // PerfTerrainLod.cs
    }

    // Brush falloff sampled in rotated stamp space.
    // dx,dz = offset from brush center in grid units; radius = brush radius in the same units. Returns 0..1.
    float BrushFalloff(float dx, float dz, float radius)
        => FalloffCore(_brushShape, dx, dz, radius, _brushRotation);

    // MeshStamp landform height profile, t = 0 at brush centre → 1 at brush edge; returns a signed height
    // multiplier in ~[-1,1] (positive = build up, negative = carve). All profiles → 0 at t=1 so the stamp
    // blends into the surrounding terrain with no hard rim.
    static float StampProfile(int shape, float t)
    {
        float dome = 0.5f * (Mathf.Cos(Mathf.Pi * Mathf.Clamp(t, 0f, 1f)) + 1f);   // 1 at centre → 0 at edge, zero slope both ends
        switch (shape)
        {
            case 0: return dome;                                              // Hill: smooth dome
            case 1: return dome * dome;                                       // Mountain: sharper peak, steeper flanks
            case 2: return 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.55f, 1f, t));   // Mesa: flat top to 0.55 then edge falloff
            case 3: return t < 0.6f ? 0.5f * (Mathf.Cos(Mathf.Pi * (t / 0.6f)) + 1f)         // Island: dome core
                                          : -0.4f * Mathf.Sin(Mathf.Pi * ((t - 0.6f) / 0.4f));  // + surrounding moat (below 0)
            case 4: return Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, 0.85f, t)) - 1f;   // Lake: bowl, centre -1 → 0 at rim
            case 5: return -(1f - t * t);                                     // Valley: wide U depression (centre -1)
            case 6: return Mathf.Sin(Mathf.Pi * t) * 1f - (t < 0.35f ? (0.35f - t) / 0.35f * 0.8f : 0f);   // Crater: raised ring + central dip
            default: return dome;
        }
    }

    // Deterministic value-noise hash (for the speckle/scatter brush shapes).
    static float Hash2(float x, float y)
    {
        int ix = Mathf.FloorToInt(x), iy = Mathf.FloorToInt(y);
        uint h = (uint)ix * 374761393u + (uint)iy * 668265263u;
        h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16;
        return (h & 0xffffffu) / 16777216f;
    }

    // Core falloff for a given shape index (0..15), used both by the live brush (BrushFalloff) and the
    // brush-type thumbnail grid (rot=0). Mirrors 16 texture stencils with procedural equivalents.
    static float FalloffCore(int shape, float dx, float dz, float radius, float rot)
    {
        float lx = dx, ly = dz;
        if (rot != 0f)
        {
            float a = -Mathf.DegToRad(rot);
            float c = Mathf.Cos(a), s = Mathf.Sin(a);
            lx = dx * c - dz * s; ly = dx * s + dz * c;
        }
        float nx = lx / radius, ny = ly / radius;         // normalized [-1,1]
        float rr = Mathf.Sqrt(nx * nx + ny * ny);
        float ang = Mathf.Atan2(ny, nx);
        float env = 1f;
        switch (shape)
        {
            case 0:  if (rr >= 1f) return 0f; { float f = 1f - rr; return f * f * (3f - 2f * f); }            // Circle (smooth)
            case 1:  if (rr >= 1f) return 0f; { float f = 1f - rr; f = f * f * (3f - 2f * f); return f * f * (3f - 2f * f); } // Circle Soft (gentle)
            case 2:  if (rr >= 1f) return 0f; if (rr <= 0.6f) return 1f; { float f = (1f - rr) / 0.4f; return f * f * (3f - 2f * f); } // Circle Hard (flat top)
            case 3:  if (rr >= 1f) return 0f; return 1f - rr;                                                  // Spike (linear cone)
            case 4:  { if (rr >= 1f) return 0f; return Mathf.Exp(-(rr * rr) / (2f * 0.32f * 0.32f)); }          // Gaussian bell
            case 5:  { float m = Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny)); if (m >= 1f) return 0f; float t = 1f - m; return t * t * (3f - 2f * t); } // Square
            case 6:  { float m = Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny)); if (m >= 1f) return 0f; if (m <= 0.6f) return 1f; float t = (1f - m) / 0.4f; return t * t * (3f - 2f * t); } // Square Hard
            case 7:  { float m = Mathf.Abs(nx) + Mathf.Abs(ny); if (m >= 1f) return 0f; float t = 1f - m; return t * t * (3f - 2f * t); } // Diamond (L1)
            case 8:  return rr >= 1f ? 0f : 1f;                                                                // Flat (constant, hard edge)
            case 9:  { if (rr >= 1f || rr <= 0.05f) return 0f; float d = (rr - 0.6f) / 0.4f; float v = 1f - d * d; return v < 0f ? 0f : v; } // Ring (annulus)
            case 10: env = 0.45f + 0.55f * Mathf.Abs(Mathf.Cos(2.5f * ang)); break;                            // Star (5-petal)
            case 11: env = 0.40f + 0.60f * Mathf.Abs(Mathf.Cos(2f * ang)); break;                              // Star 4 (4-petal)
            case 12: env = 0.72f + 0.28f * Mathf.Sin(3f * ang + 1.7f) * Mathf.Cos(2f * ang - 0.3f); break;     // Blob (organic)
            case 13: { if (rr >= 1f) return 0f; float f = 1f - rr; f = f * f * (3f - 2f * f); return f * (0.3f + 0.7f * Hash2(lx * 0.15f, ly * 0.15f)); } // Noise (coarse)
            case 14: { if (rr >= 1f) return 0f; float f = 1f - rr; f = f * f * (3f - 2f * f); return f * (0.2f + 0.8f * Hash2(lx * 0.6f, ly * 0.6f)); }    // Noise Fine
            case 15: { if (rr >= 1f) return 0f; float f = 1f - rr; f = f * f * (3f - 2f * f);
                           float gx = lx * 0.25f, gy = ly * 0.25f; float cx = gx - Mathf.Floor(gx) - 0.5f, cy = gy - Mathf.Floor(gy) - 0.5f;
                           float dd = Mathf.Sqrt(cx * cx + cy * cy); return dd < 0.35f ? f * (1f - dd / 0.35f) : 0f; } // Scatter (dot grid)
            default: if (rr >= 1f) return 0f; { float f = 1f - rr; return f * f * (3f - 2f * f); }
        }
        if (rr >= env) return 0f;
        float ff = 1f - rr / env;
        return ff * ff * (3f - 2f * ff);
    }

    // Grayscale thumbnail of a brush shape (white shape on dark bg), for the brush-type grid.
    ImageTexture MakeBrushThumb(int shape, int size = 44)
    {
        var img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float r = size * 0.5f;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float v = Mathf.Clamp(FalloffCore(shape, x + 0.5f - r, y + 0.5f - r, r, 0f), 0f, 1f);
                float c = 0.13f + 0.87f * v;
                img.SetPixel(x, y, new Color(c, c, c, 1f));
            }
        return ImageTexture.CreateFromImage(img);
    }

    void SetBrushShape(int i) { _brushShape = i; UpdateBrushHighlight(); }

    void UpdateBrushHighlight()
    {
        if (_brushBtns == null) return;
        for (int i = 0; i < _brushBtns.Count; i++)
            _brushBtns[i].Modulate = (i == _brushShape) ? new Color(1f, 0.35f, 0.35f) : Colors.White;
        for (int i = 0; i < _brushBtnsExtra.Count; i++)
            _brushBtnsExtra[i].Modulate = (i % BrushShapeNames.Length == _brushShape) ? new Color(1f, 0.35f, 0.35f) : Colors.White;
    }

    // Cycle brush shape and print the falloff profile along +X, +Z and the diagonal (numeric verification without terrain).
    void DebugBrushCycle()
    {
        _brushShape = (_brushShape + 1) % BrushShapeNames.Length; UpdateBrushHighlight();
        var px = new System.Text.StringBuilder(); var pd = new System.Text.StringBuilder();
        for (int a = 0; a <= 10; a++)
        {
            float t = a / 10f;
            px.Append(BrushFalloff(t * 100f, 0f, 100f).ToString("F2")); px.Append(' ');
            pd.Append(BrushFalloff(t * 100f, t * 100f, 100f).ToString("F2")); pd.Append(' ');
        }
        GD.Print($"[brush] shape={BrushShapeNames[_brushShape]} rot={_brushRotation:F0} profX={px} profDiag={pd}");
    }


    int CountLeaves(TreeItem it)
    {
        if (it == null) return 0;
        int c = it.GetMetadata(0).VariantType != Variant.Type.Nil ? 1 : 0;
        for (int i = 0; i < it.GetChildCount(); i++) c += CountLeaves(it.GetChild(i));
        return c;
    }
    bool AllLeavesContain(TreeItem it, string sub)
    {
        if (it == null) return true;
        var md = it.GetMetadata(0);
        if (md.VariantType != Variant.Type.Nil) { string s = md.AsString(); if (!s.StartsWith("custom:") && !s.ToLowerInvariant().Contains(sub)) return false; }
        for (int i = 0; i < it.GetChildCount(); i++) if (!AllLeavesContain(it.GetChild(i), sub)) return false;
        return true;
    }
    TreeItem FindFirstLeaf(TreeItem it)
    {
        if (it == null) return null;
        if (it.GetMetadata(0).VariantType != Variant.Type.Nil) return it;
        for (int i = 0; i < it.GetChildCount(); i++) { var f = FindFirstLeaf(it.GetChild(i)); if (f != null) return f; }
        return null;
    }

    // Sculpt: raise/lower full-res height within world-space radius (Gaussian falloff), rebuild affected chunks.
    void SculptAt(float wx, float wz, float delta)
    {
        if (_heightRaw == null) return;
        int res = _heightRes;
        float mPerSample = _heightSize / (float)(res - 1);
        float rSamples = _sculptRadius / mPerSample;
        int ci = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mPerSample + 0.5f);   // brush25: nearest height vertex (was truncated: centre up to a texel off)
        int cj = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mPerSample + 0.5f);
        int r = (int)System.Math.Ceiling(rSamples);
        // Hydraulic erosion (op12): region-wide drop sim, not a per-texel kernel — run it and return.
        if (_sculptOp == 12) { ErodeRegion(ci, cj, r, _erodeDropsPerCall, _erodeSeedCounter++); return; }
        if (_sculptOp == 15 && _stampImgOn && _stampImg != null) { StampImageAt(ci, cj, rSamples); return; }   // PNG stamp (TerrainToolExtras.cs)
        // Offset-sampling ops (Pinch/Twist/Smudge/SlopeFlatten) read from a pre-write snapshot so the
        // fractional-coordinate sampling doesn't feed back on values already written this stroke.
        bool needSnap = _sculptOp >= 6 && _sculptOp != 10 && _sculptOp != 13;   // op13 reads the live local average (like Sharpen); op14 bevels from the snapshot
        int W = 2 * r + 1;
        short[] snap = null;
        if (needSnap)
        {
            snap = new short[W * W];
            for (int a = -r; a <= r; a++)
            {
                int ii = ci + a; if (ii < 0 || ii >= res) continue;
                for (int b = -r; b <= r; b++)
                {
                    int jj = cj + b; if (jj < 0 || jj >= res) continue;
                    snap[(a + r) * W + (b + r)] = _heightRaw[ii * res + jj];
                }
            }
        }
        float SnapH(float fi, float fj)   // bilinear sample of the snapshot at full-res index (fi=row/z, fj=col/x)
        {
            float si = System.Math.Clamp(fi - (ci - r), 0f, W - 1f), sj = System.Math.Clamp(fj - (cj - r), 0f, W - 1f);
            int i0 = (int)si, j0 = (int)sj, i1 = System.Math.Min(i0 + 1, W - 1), j1 = System.Math.Min(j0 + 1, W - 1);
            float u = si - i0, v = sj - j0;
            float H(short s) => YOff + s / 32766f * MaxH;
            float h00 = H(snap[i0 * W + j0]), h10 = H(snap[i1 * W + j0]), h01 = H(snap[i0 * W + j1]), h11 = H(snap[i1 * W + j1]);
            return (h00 * (1 - u) + h10 * u) * (1 - v) + (h01 * (1 - u) + h11 * u) * v;
        }
        // Clone Stamp (op10): capture the SOURCE region (brush footprint shifted by the locked stroke
        // offset) from the committed heightmap BEFORE any writes this call, so the copy never feeds back.
        short[] csnap = null; int csCi = 0, csCj = 0; float cOffI = 0, cOffJ = 0;
        if (_sculptOp == 10 && _cloneSourceSet)
        {
            float mpsC = _heightSize / (float)(res - 1);
            cOffI = _cloneOffset.Y / mpsC;   // world Z → row index
            cOffJ = _cloneOffset.X / mpsC;   // world X → col index
            csCi = ci + (int)System.Math.Round(cOffI);
            csCj = cj + (int)System.Math.Round(cOffJ);
            csnap = new short[W * W];
            for (int a = -r; a <= r; a++) { int ii = csCi + a; if (ii < 0 || ii >= res) continue;
                for (int b = -r; b <= r; b++) { int jj = csCj + b; if (jj < 0 || jj >= res) continue;
                    csnap[(a + r) * W + (b + r)] = _heightRaw[ii * res + jj]; } }
        }
        float CloneH(float fi, float fj)   // bilinear sample of csnap at full-res index (fi=row/z, fj=col/x)
        {
            float si = System.Math.Clamp(fi - (csCi - r), 0f, W - 1f), sj = System.Math.Clamp(fj - (csCj - r), 0f, W - 1f);
            int i0 = (int)si, j0 = (int)sj, i1 = System.Math.Min(i0 + 1, W - 1), j1 = System.Math.Min(j0 + 1, W - 1);
            float u = si - i0, v = sj - j0;
            float H(short s) => YOff + s / 32766f * MaxH;
            float h00 = H(csnap[i0 * W + j0]), h10 = H(csnap[i1 * W + j0]), h01 = H(csnap[i0 * W + j1]), h11 = H(csnap[i1 * W + j1]);
            return (h00 * (1 - u) + h10 * u) * (1 - v) + (h01 * (1 - u) + h11 * u) * v;
        }
        // SlopeFlatten: least-squares best-fit plane h = pA + pB*(i-ci) + pC*(j-cj) over the brush footprint.
        float pA = 0, pB = 0, pC = 0; bool havePlane = false;
        if (_sculptOp == 9)
        {
            double N = 0, Si = 0, Sj = 0, Sh = 0, Sii = 0, Sjj = 0, Sij = 0, Sih = 0, Sjh = 0;
            for (int a = -r; a <= r; a++) { int ii = ci + a; if (ii < 0 || ii >= res) continue;
                for (int b = -r; b <= r; b++) { int jj = cj + b; if (jj < 0 || jj >= res) continue;
                    if (BrushFalloff(b, a, rSamples) <= 0f) continue;
                    double h = YOff + _heightRaw[ii * res + jj] / 32766.0 * MaxH;
                    N++; Si += a; Sj += b; Sh += h; Sii += a * (double)a; Sjj += b * (double)b; Sij += a * (double)b; Sih += a * h; Sjh += b * h;
                } }
            if (N >= 3 && Solve3(new double[,] { { N, Si, Sj }, { Si, Sii, Sij }, { Sj, Sij, Sjj } }, new[] { Sh, Sih, Sjh }, out double A, out double B, out double C))
            { pA = (float)A; pB = (float)B; pC = (float)C; havePlane = true; }
        }
        if (_sculptTouched != null) StkCaptureHeight(ci - r, ci + r, cj - r, cj + r);   // TerrainFast.cs: stroke undo snapshot (was a per-texel dictionary)
        if (!SculptKernelDab(ci, cj, r, rSamples))   // TerrainFast.cs: Smooth / Sharpen / Erode / RidgeErode (separable box mean, threaded)
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, ci - r), System.Math.Min(res - 1, ci + r) + 1, i =>   // texels are independent: rows in parallel
        {
            for (int j = cj - r; j <= cj + r; j++)
            {
                if (j < 0 || j >= res) continue;
                float dx = (j - cj), dz = (i - ci);
                if (Mathf.Abs(dx) > rSamples || Mathf.Abs(dz) > rSamples) continue;   // box cull (square corners exceed circle radius)
                float fall = BrushFalloff(dx, dz, rSamples);   // sampled in rotated stamp space
                if (fall <= 0f) continue;
                int idx = i * res + j;
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH;   // true world Y (matches RecomputeDecimated)
                float blend = fall * System.Math.Clamp(_sculptStrength / 100f * _strokeK, 0.001f, 1f);
                if (_sculptOp == 1)   // Flatten: blend toward the stroke-start plane height
                {
                    cur += (_flattenTarget - cur) * blend;
                }
                else if (_sculptOp == 4)   // Terrace: quantize toward a flat step grid (creates plateaus/cliffs)
                {
                    float terr = Mathf.Floor(cur / _terraceStep + 0.5f) * _terraceStep;
                    cur += (terr - cur) * blend;
                }
                else if (_sculptOp == 6)   // Pinch: pull terrain toward the brush centre — the shoulder rises toward the peak, steepening/sharpening ridges
                {
                    float ox = dx * 0.5f * blend, oz = dz * 0.5f * blend;   // sample from nearer the centre → shoulder climbs toward the peak
                    cur += (SnapH(i - oz, j - ox) - cur) * blend;
                }
                else if (_sculptOp == 7)   // Twist: rotate terrain content about the brush centre (angle ∝ falloff)
                {
                    float ang = blend * 1.5f, ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
                    float rx = dx * ca + dz * sa, rz = -dx * sa + dz * ca;   // rotate sample coord by -angle
                    cur += (SnapH(i + rz, j + rx) - cur) * blend;
                }
                else if (_sculptOp == 8)   // Smudge: drag terrain along the brush motion (per-frame drag delta)
                {
                    float mpsS = _heightSize / (float)(res - 1);
                    float ox = _smudgeDelta.X / mpsS * blend, oz = _smudgeDelta.Y / mpsS * blend;
                    cur += (SnapH(i - oz, j - ox) - cur) * blend;
                }
                else if (_sculptOp == 9)   // SlopeFlatten: blend toward the best-fit plane (keeps overall slope, removes bumps)
                {
                    if (havePlane) { float planeH = pA + pB * (i - ci) + pC * (j - cj); cur += (planeH - cur) * blend; }
                }
                else if (_sculptOp == 10)  // Clone Stamp: copy height from the source region (brush footprint + locked offset)
                {
                    if (csnap != null) cur += (CloneH(i + cOffI, j + cOffJ) - cur) * blend;
                }
                else if (_sculptOp == 14)  // TerraceErosion: quantize to step levels; risers (neighbours on a different level) bevel into slopes
                {
                    float terr = Mathf.Floor(cur / _terraceStep + 0.5f) * _terraceStep;
                    float avgN = (SnapH(i - 1, j) + SnapH(i + 1, j) + SnapH(i, j - 1) + SnapH(i, j + 1)) * 0.25f;
                    float terrAvg = Mathf.Floor(avgN / _terraceStep + 0.5f) * _terraceStep;
                    float target = System.Math.Abs(terr - terrAvg) < 1e-3f ? terr : Mathf.Lerp(terr, terrAvg, _terraceBevel);   // riser → slope between the two levels
                    cur += (target - cur) * blend;
                }
                else if (_sculptOp == 15)  // MeshStamp: stamp a procedural landform profile (shape defines extent, not the radial falloff)
                {
                    float t = Mathf.Sqrt(dx * dx + dz * dz) / rSamples;   // 0 at centre → 1 at brush edge
                    if (t <= 1f)
                    {
                        float prof = StampProfile(_stampShape, t);
                        float amp = _stampHeight * System.Math.Clamp(_sculptStrength / 100f, 0.02f, 1f) * (_stampSubtract ? -1f : 1f);
                        cur += prof * amp;
                    }
                }
                else cur += delta * fall;   // Raise/Lower
                cur = System.Math.Clamp(cur, YOff, YOff + MaxH);
                _heightRaw[idx] = (short)System.Math.Clamp((cur - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            }
        });
        if (_skDefer) { SkDeferMark(ci, cj, r); return; }   // BrushStrokeGaps.cs: stroke dabs rebuild once per frame
        SculptedRect(ci - r, ci + r, cj - r, cj + r);   // TerrainStrokeMesh.cs
    }

    // Bridge tool: lay a flat deck from _bridgeA(h _bridgeAh) to _bridgeB(h _bridgeBh). Each texel within
    // half-width of the A→B segment is pulled toward the along-segment height lerp, feathered over
    // _bridgeFeather beyond the deck edge. commit=false skips the undo push + prefab auto-adjust (verifier).
    void ApplyBridge(bool commit = true)
    {
        if (_heightRaw == null || !_bridgeASet) return;
        int res = _heightRes; float mps = _heightSize / (res - 1f); float half = _heightSize * 0.5f;
        Vector2 A = _bridgeA, B = _bridgeB, ab = B - A; float len2 = ab.Dot(ab);
        if (len2 < 1e-3f) { GD.Print("[bridge] A==B, aborted"); _bridgeASet = false; return; }
        float hw = _bridgeWidth * 0.5f, fw = Mathf.Max(0.5f, _bridgeFeather);
        float minx = Mathf.Min(A.X, B.X) - hw - fw, maxx = Mathf.Max(A.X, B.X) + hw + fw;
        float minz = Mathf.Min(A.Y, B.Y) - hw - fw, maxz = Mathf.Max(A.Y, B.Y) + hw + fw;
        int j0 = System.Math.Max(0, (int)((minx + half) / mps)), j1 = System.Math.Min(res - 1, (int)((maxx + half) / mps));
        int i0 = System.Math.Max(0, (int)((minz + half) / mps)), i1 = System.Math.Min(res - 1, (int)((maxz + half) / mps));
        if (commit) _sculptTouched = new();
        int touched = 0;
        for (int i = i0; i <= i1; i++)
        {
            float wz = -half + i * mps;
            for (int j = j0; j <= j1; j++)
            {
                float wx = -half + j * mps;
                Vector2 p = new Vector2(wx, wz);
                float t = System.Math.Clamp((p - A).Dot(ab) / len2, 0f, 1f);
                Vector2 closest = A + ab * t; float dist = (p - closest).Length();
                if (dist > hw + fw) continue;
                float w = dist <= hw ? 1f : 1f - System.Math.Clamp((dist - hw) / fw, 0f, 1f);
                w = w * w * (3f - 2f * w);   // smoothstep feather
                if (w <= 0f) continue;
                float targetH = Mathf.Lerp(_bridgeAh, _bridgeBh, t);
                int idx = i * res + j;
                if (commit && _sculptTouched != null && !_sculptTouched.ContainsKey(idx)) _sculptTouched[idx] = _heightRaw[idx];
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                cur += (targetH - cur) * w;
                cur = System.Math.Clamp(cur, YOff, YOff + MaxH);
                _heightRaw[idx] = (short)System.Math.Clamp((cur - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                touched++;
            }
        }
        RecomputeDecimated();
        int cj0 = System.Math.Max(0, j0 / (Step * Chunk)), cj1 = System.Math.Min(_chunksX - 1, j1 / (Step * Chunk));
        int ci0 = System.Math.Max(0, i0 / (Step * Chunk)), ci1 = System.Math.Min(_chunksX - 1, i1 / (Step * Chunk));
        for (int cz = ci0; cz <= ci1; cz++) for (int cx = cj0; cx <= cj1; cx++) RebuildChunk(cx, cz);
        if (commit) CommitSculpt();   // undo push + prefab auto-adjust over the corridor
        GD.Print($"[bridge] A=({A.X:F0},{A.Y:F0})h{_bridgeAh:F1} B=({B.X:F0},{B.Y:F0})h{_bridgeBh:F1} w={_bridgeWidth:F0} feather={_bridgeFeather:F0} texels={touched}");
    }

    // Drop-based hydraulic erosion over the (2r+1)² brush footprint centred at (ci,cj). Classic
    // Adams/Lindley sim: raindrops pick up sediment on the way down and drop it where they slow, carving
    // valleys and filling basins. Deterministic for a given seed. Writes _heightRaw + captures _sculptTouched.
    void ErodeRegion(int ci, int cj, int r, int drops, int seed)
    {
        int res = _heightRes; float mPerSample = _heightSize / (res - 1f);
        int W = 2 * r + 3, off = 1;
        var h = new float[W * W];
        for (int a = 0; a < W; a++)
        {
            int ii = ci - r - off + a;
            for (int b = 0; b < W; b++)
            {
                int jj = cj - r - off + b;
                h[a * W + b] = (ii < 0 || ii >= res || jj < 0 || jj >= res) ? YOff : YOff + _heightRaw[ii * res + jj] / 32766f * MaxH;
            }
        }
        var rng = new System.Random(seed);
        float inertia = 0.05f, erodeSpeed = 0.3f, depositSpeed = 0.3f, gravity = 4f, kCap = 0.4f, minCap = 0.01f;
        int maxSteps = 6 * r + 24;
        float strength = System.Math.Clamp(_sculptStrength / 100f, 0f, 1f);
        for (int d = 0; d < drops; d++)
        {
            float px = (float)(rng.NextDouble() * (W - 2)) + 1f, pz = (float)(rng.NextDouble() * (W - 2)) + 1f;
            float sediment = 0f, vel = 0f, dirx = 0f, dirz = 0f;
            for (int s = 0; s < maxSteps; s++)
            {
                SampleHGrad(h, W, px, pz, out _, out float gx, out float gz);
                float dx = -gx, dz = -gz, dl = (float)System.Math.Sqrt(dx * dx + dz * dz);
                if (dl > 1e-6f) { dx /= dl; dz /= dl; }
                dx = dirx * (1 - inertia) + dx * inertia; dz = dirz * (1 - inertia) + dz * inertia;
                float nl = (float)System.Math.Sqrt(dx * dx + dz * dz); if (nl < 1e-6f) break; dx /= nl; dz /= nl;
                float nx = px + dx, nz = pz + dz;
                if (nx < 1 || nx >= W - 1 || nz < 1 || nz >= W - 1) break;
                SampleHGrad(h, W, nx, nz, out float hn, out _, out _);
                float deltaH = hn - SampleH(h, W, px, pz);
                vel = (float)System.Math.Sqrt(System.Math.Max(vel * vel - deltaH * gravity, 0f));
                float cap = System.Math.Max(-deltaH * vel * kCap, minCap);
                if (sediment > cap || deltaH > 0)
                {
                    float dep = (sediment - cap) * depositSpeed; sediment -= dep; Splat(h, W, nx, nz, dep * strength);
                }
                else
                {
                    float er = System.Math.Min((cap - sediment) * erodeSpeed, System.Math.Max(-deltaH, 0f) * 0.5f);
                    sediment += er; Splat(h, W, px, pz, -er * strength);
                }
                dirx = dx; dirz = dz; px = nx; pz = nz;
                vel *= 0.99f; if (vel < 1e-4f) break;
            }
        }
        if (_sculptTouched != null) StkCaptureHeight(ci - r, ci + r, cj - r, cj + r);   // TerrainFast.cs
        for (int a = 0; a < 2 * r + 1; a++)
        {
            int ii = ci - r + a; if (ii < 0 || ii >= res) continue;
            for (int b = 0; b < 2 * r + 1; b++)
            {
                int jj = cj - r + b; if (jj < 0 || jj >= res) continue;
                short sv = (short)System.Math.Clamp((h[(a + off) * W + (b + off)] - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                int idx = ii * res + jj;
                _heightRaw[idx] = sv;
            }
        }
        SculptedRect(ci - r, ci + r, cj - r, cj + r);
    }

    static float SampleH(float[] h, int W, float x, float z)
    {
        int x0 = (int)System.Math.Floor(x), z0 = (int)System.Math.Floor(z);
        float fx = x - x0, fz = z - z0;
        float H(int xx, int zz) => h[System.Math.Clamp(zz, 0, W - 1) * W + System.Math.Clamp(xx, 0, W - 1)];
        return (H(x0, z0) * (1 - fx) + H(x0 + 1, z0) * fx) * (1 - fz) + (H(x0, z0 + 1) * (1 - fx) + H(x0 + 1, z0 + 1) * fx) * fz;
    }
    static void SampleHGrad(float[] h, int W, float x, float z, out float hc, out float gx, out float gz)
    {
        int x0 = (int)System.Math.Floor(x), z0 = (int)System.Math.Floor(z);
        float fx = x - x0, fz = z - z0;
        float H(int xx, int zz) => h[System.Math.Clamp(zz, 0, W - 1) * W + System.Math.Clamp(xx, 0, W - 1)];
        hc = (H(x0, z0) * (1 - fx) + H(x0 + 1, z0) * fx) * (1 - fz) + (H(x0, z0 + 1) * (1 - fx) + H(x0 + 1, z0 + 1) * fx) * fz;
        gx = (H(x0 + 1, z0) - H(x0 - 1, z0)) * 0.5f; gz = (H(x0, z0 + 1) - H(x0, z0 - 1)) * 0.5f;
    }
    static void Splat(float[] h, int W, float x, float z, float dv)
    {
        int x0 = (int)System.Math.Floor(x), z0 = (int)System.Math.Floor(z);
        float fx = x - x0, fz = z - z0;
        void Add(int xx, int zz, float w) { if (xx < 0 || xx >= W || zz < 0 || zz >= W) return; h[zz * W + xx] += dv * w; }
        Add(x0, z0, (1 - fx) * (1 - fz)); Add(x0 + 1, z0, fx * (1 - fz)); Add(x0, z0 + 1, (1 - fx) * fz); Add(x0 + 1, z0 + 1, fx * fz);
    }

    // 3×3 linear solve by Cramer's rule (used by the SlopeFlatten plane fit). Returns false if singular.
    static bool Solve3(double[,] m, double[] r, out double x, out double y, out double z)
    {
        static double Det(double[,] a) =>
            a[0, 0] * (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1]) - a[0, 1] * (a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0]) + a[0, 2] * (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]);
        double d = Det(m);
        if (System.Math.Abs(d) < 1e-9) { x = y = z = 0; return false; }
        double[,] mx = { { r[0], m[0, 1], m[0, 2] }, { r[1], m[1, 1], m[1, 2] }, { r[2], m[2, 1], m[2, 2] } };
        double[,] my = { { m[0, 0], r[0], m[0, 2] }, { m[1, 0], r[1], m[1, 2] }, { m[2, 0], r[2], m[2, 2] } };
        double[,] mz = { { m[0, 0], m[0, 1], r[0] }, { m[1, 0], m[1, 1], r[1] }, { m[2, 0], m[2, 1], r[2] } };
        x = Det(mx) / d; y = Det(my) / d; z = Det(mz) / d; return true;
    }

    // Sculpt from a screen point: ray → terrain hit → raise (or lower with Shift) by strength.
    void SculptAtScreen(Vector2 mouse)
    {
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(from, dir, out var hit)) return;
        if (_strokeStart) { _flattenTarget = FlattenStartHeight(hit.Y); _strokeStart = false; _lastSculptHit = new Vector2(hit.X, hit.Z); if (_sculptOp == 10 && _cloneSourceSet) _cloneOffset = _cloneSource - new Vector2(hit.X, hit.Z); }   // flatten plane = terrain height where the stroke began; Clone locks source−start offset
        _smudgeDelta = new Vector2(hit.X - _lastSculptHit.X, hit.Z - _lastSculptHit.Y);   // Smudge drag delta this frame
        _lastSculptHit = new Vector2(hit.X, hit.Z);
        _sculptDown = StrokeInvert;   // Alt (or Shift) lowers / inverts
        // interactive strokes run every frame: raise rate is metres per second, other ops blend by the frame share
        _strokeK = Mathf.Clamp(_strokeDt * 12f, 0.01f, 1f);
        float delta = (_sculptDown ? -1f : 1f) * Mathf.Clamp(_sculptStrength, 0f, 100f) / 100f * SculptRaiseRate * _strokeDt;
        SculptStrokeTo(hit.X, hit.Z, delta);   // BrushStrokeGaps.cs: dabs along the cursor path
        _strokeK = 1f;
    }

    // Paint the selected splat layer into _splat with a Gaussian brush, preserving each texel's total weight.
    void PaintAt(float wx, float wz)
    {
        if (_paintLayerType == WaterLayer) { PaintWaterAt(wx, wz); return; }   // WaterMapEditor.cs
        if (_paintTool == CliffToolId) { if (_paintLayerType == 0 && !_cliffRunning) { PaintCliffAt(wx, wz); RebuildChunksAround(wx, wz); MarkLivePaint(wx, wz, _paintRadius + 2f); } return; }   // CliffBrush.cs
        if (_paintTool >= 4 && !_condActive) { CondPaintAt(wx, wz); return; }   // Cond. Paint / Erase (PainterExtras.cs)
        if (_paintTool == 2 && (_paintLayerType == 0 || _paintLayerType == 1)) { PaintBlendAt(wx, wz); RebuildChunksAround(wx, wz); MarkLivePaint(wx, wz, _paintRadius + 2f); return; }
        if (_paintReplace)
        {
            // Replace mode: splat/biome only (topology is a bitmask, alpha a single layer — nothing to swap).
            if (_paintLayerType == 1) { PaintReplaceBiomeAt(wx, wz); RebuildChunksAround(wx, wz); MarkLivePaint(wx, wz, _paintRadius + 2f); return; }
            if (_paintLayerType != 0) _paintLayerType = 0;   // fall back to splat if replace chosen on an unsupported type
            PaintReplaceSplatAt(wx, wz); RebuildChunksAround(wx, wz); MarkLivePaint(wx, wz, _paintRadius + 2f); return;
        }
        switch (_paintLayerType)
        {
            case 1: PaintBiomeAt(wx, wz); break;
            case 2: PaintAlphaAt(wx, wz); break;
            case 3: PaintTopoAt(wx, wz); break;
            case 4: PaintCustomTopoAt(wx, wz); break;
            default: PaintSplatAt(wx, wz); break;
        }
        RebuildChunksAround(wx, wz);
        if (_paintLayerType <= 2) MarkLivePaint(wx, wz, _paintRadius + 2f);
    }

    // Painting changes the chunk meshes only while the ground is drawn from their vertex colours (no ground textures). It
    // used to rebuild every chunk under the brush on every frame of a stroke, for every layer.
    bool ChunkColours => _terrainSplatMat == null && !_realTerrainTex;
    void PaintedChunks(int imin, int imax, int jmin, int jmax) { if (ChunkColours) RebuildChunkRect(imin, imax, jmin, jmax); }

    // The ground texture under changed splat cells (undo / redo of a stroke).
    void RebakeSplatCells(int[] idx)
    {
        if (idx.Length == 0 || !_realTerrainTex && _terrainSplatMat == null) return;
        int sr = _splatRes, plane = sr * sr, c0 = sr, c1 = -1, r0 = sr, r1 = -1;
        foreach (int q in idx) { int i = q % plane, r = i / sr, c = i - r * sr; if (c < c0) c0 = c; if (c > c1) c1 = c; if (r < r0) r0 = r; if (r > r1) r1 = r; }
        float mps = _splatSize / (float)sr, h0 = _heightSize * 0.5f;
        RebakeAlbedoRect(-h0 + c0 * mps, -h0 + (c1 + 1) * mps, -h0 + r0 * mps, -h0 + (r1 + 1) * mps, 1);
    }

    void RebuildChunksAround(float wx, float wz)
    {
        if (_psDefer || !ChunkColours) return;   // BrushStrokeGaps.cs: stroke dabs rebuild the segment once
        // dirty chunk rect (correct tight span): world → full-res height index → chunk = idx/(Step*Chunk)
        float mpsH = _heightSize / (float)(_heightRes - 1);
        int cjh = (int)System.Math.Round((wx + _heightSize * 0.5f) / mpsH);
        int cih = (int)System.Math.Round((wz + _heightSize * 0.5f) / mpsH);
        int rH = (int)System.Math.Ceiling(_paintRadius / mpsH) + 3 * Step;   // + shared chunk-edge vertices / normal stencil
        int sc = Step * Chunk;
        int jmin = System.Math.Max(0, (cjh - rH) / sc), jmax = System.Math.Min(_chunksX - 1, (cjh + rH) / sc);
        int imin = System.Math.Max(0, (cih - rH) / sc), imax = System.Math.Min(_chunksX - 1, (cih + rH) / sc);
        for (int cz = imin; cz <= imax; cz++)
            for (int cx = jmin; cx <= jmax; cx++)
                RebuildChunk(cx, cz);
    }

    void PaintSplatAt(float wx, float wz)
    {
        if (_splat == null) return;
        int sr = _splatRes;
        float mps = _splatSize / (float)sr;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _splatSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _splatSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        int plane = sr * sr;
        if (_paintTouched != null) StkCaptureSplat(cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot (was a per-byte dictionary)
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(sr - 1, cr + r) + 1, row =>   // CondMask caches in a dictionary: one thread then
        {
            Span<float> w = stackalloc float[8];   // per row (stack overflow on big brushes when inside the texel loop)
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= sr) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;   // box cull (square corners exceed circle radius)
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity * _strokeK * CondMask(0, col, row, sr);   // sampled in rotated stamp space
                if (fall <= 1e-5f) continue;
                int baseIdx = row * sr + col;
                float sum = 0f;
                for (int j = 0; j < 8; j++) { w[j] = _splat[j * plane + baseIdx] / 255f; sum += w[j]; }
                float target = w[_paintLayer];
                float newT = System.Math.Min(_capOpacity && _paintTool == 0 ? _paintOpacity : 1f, target + fall);
                float dlt = newT - target;
                if (dlt <= 1e-5f) continue;
                float otherSum = sum - target;
                for (int j = 0; j < 8; j++)
                {
                    if (j == _paintLayer) { w[j] = newT; continue; }
                    if (otherSum > 1e-5f) w[j] -= dlt * (w[j] / otherSum);
                    if (w[j] < 0f) w[j] = 0f;
                }
                for (int j = 0; j < 8; j++)
                {
                    int abs = j * plane + baseIdx;
                    _splat[abs] = (byte)System.Math.Clamp(w[j] * 255f, 0f, 255f);
                }
            }
        });
    }

    // Auto-texture BRUSH: paint the height/slope model into the splat under the cursor, blended by the brush
    // falloff*opacity (same falloff/opacity as PaintSplatAt). Records original bytes in _autoTexOld so the
    // stroke commits as one undoable PaintOp.
    void PaintAutoTexAt(float wx, float wz)
    {
        if (_splat == null) return;
        int sr = _splatRes;
        float mps = _splatSize / (float)sr;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _splatSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _splatSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        int plane = sr * sr;
        float snowLine = _atSnowLine != null ? (float)_atSnowLine.Value : 110f;
        float snowRamp = _atSnowRamp != null ? (float)_atSnowRamp.Value : 30f;
        Span<float> w = stackalloc float[8];
        for (int row = cr - r; row <= cr + r; row++)
        {
            if (row < 0 || row >= sr) continue;
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= sr) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;   // box cull
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity;
                if (fall <= 1e-5f) continue;
                int baseIdx = row * sr + col;
                float twx = col * mps - _splatSize * 0.5f, twz = row * mps - _splatSize * 0.5f;
                AutoTexHeightSlope(twx, twz, out float h, out float slope);   // AutoTextureSlopes.cs: full-res bilinear (no grid pattern)
                AutoTextureWeights(h, slope, snowLine, snowRamp, w);
                float sum = 0f;
                for (int j = 0; j < 8; j++) sum += _splat[j * plane + baseIdx] / 255f;
                for (int j = 0; j < 8; j++)
                {
                    int abs = j * plane + baseIdx;
                    float cur = _splat[abs] / 255f;
                    float nw = cur + (w[j] - cur) * fall;
                    byte b = (byte)System.Math.Clamp(nw * 255f, 0f, 255f);
                    if (b == _splat[abs]) continue;
                    if (_autoTexOld != null && !_autoTexOld.ContainsKey(abs)) _autoTexOld[abs] = _splat[abs];
                    _splat[abs] = b;
                    if (_autoTexTouched != null) _autoTexTouched[abs] = 0;
                }
                if (sum < 1e-5f) { }   // (renorm handled by the bake; weights already sum to 1 from the model)
            }
        }
    }

    // Auto-texture stroke -> PaintOp (rebuild chunks + rebake albedo rect), same machinery as a splat stroke.
    void CommitAutoTex()
    {
        if (_autoTexTouched == null || _autoTexTouched.Count == 0) { _autoTexTouched = null; _autoTexOld = null; return; }
        int sr = _splatRes, plane = sr * sr;
        var idxs = new int[_autoTexOld.Count];
        var olds = new byte[idxs.Length];
        var news = new byte[idxs.Length];
        int minc = int.MaxValue, maxc = int.MinValue, minr = int.MaxValue, maxr = int.MinValue, n = 0;
        foreach (var kv in _autoTexOld)
        {
            int abs = kv.Key;
            idxs[n] = abs; olds[n] = kv.Value; news[n] = _splat[abs]; n++;
            int baseIdx = abs % plane; int row = baseIdx / sr, col = baseIdx % sr;
            if (col < minc) minc = col; if (col > maxc) maxc = col;
            if (row < minr) minr = row; if (row > maxr) maxr = row;
        }
        int num = _heightRes - 1, sc = Step * Chunk;
        int jmin = System.Math.Clamp(minc * num / sr / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxc * num / sr / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(minr * num / sr / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxr * num / sr / sc, 0, _chunksX - 1);
        Push(new PaintOp(this, idxs, olds, news, imin, imax, jmin, jmax));
        if (_realTerrainTex)
        {
            float mpsS = _splatSize / (float)sr, h0 = _heightSize * 0.5f;
            RebakeAlbedoRect(-h0 + minc * mpsS, -h0 + (maxc + 1) * mpsS, -h0 + minr * mpsS, -h0 + (maxr + 1) * mpsS);
        }
        _autoTexTouched = null; _autoTexOld = null;
    }

    // TARGET (_paintLayer), scaled by the brush falloff*opacity. Weight-preserving: sum of the 8 layers is unchanged
    // (no renormalization), so it reads as "convert grass→dirt under the brush" rather than "add dirt".
    void PaintReplaceSplatAt(float wx, float wz)
    {
        if (_splat == null || _replaceSource == _paintLayer) return;
        int sr = _splatRes;
        float mps = _splatSize / (float)sr;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _splatSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _splatSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        int plane = sr * sr;
        if (_paintTouched != null) StkCaptureSplat(cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(sr - 1, cr + r) + 1, row =>
        {
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= sr) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity * _strokeK;
                if (fall <= 1e-5f) continue;
                int baseIdx = row * sr + col;
                int srcAbs = _replaceSource * plane + baseIdx, tgtAbs = _paintLayer * plane + baseIdx;
                float srcW = _splat[srcAbs] / 255f;
                float transfer = srcW * fall;
                if (transfer <= 1e-5f) continue;
                float tgtW = _splat[tgtAbs] / 255f;
                _splat[srcAbs] = (byte)System.Math.Clamp((srcW - transfer) * 255f, 0f, 255f);
                _splat[tgtAbs] = (byte)System.Math.Clamp((tgtW + transfer) * 255f, 0f, 255f);
            }
        });
    }

    // Replace-layer for biome (5 planar byte layers) — same source→target weight transfer as splat.
    void PaintReplaceBiomeAt(float wx, float wz)
    {
        if (_biomeMap == null || _biomeRes < 2) return;
        int src = System.Math.Min(_replaceSource, _biomeChannels - 1), tgt = System.Math.Min(_paintLayer, _biomeChannels - 1);
        if (src == tgt) return;
        int br = _biomeRes, plane = br * br;
        float mps = _heightSize / (float)br;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        var data = _biomeMap.data;
        if (_paintTouched != null) StkCapturePlane(data, br, _biomeChannels, cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(br - 1, cr + r) + 1, row =>
        {
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= br) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity * _strokeK;
                if (fall <= 1e-5f) continue;
                int baseIdx = row * br + col;
                int srcAbs = src * plane + baseIdx, tgtAbs = tgt * plane + baseIdx;
                float srcW = data[srcAbs] / 255f;
                float transfer = srcW * fall;
                if (transfer <= 1e-5f) continue;
                float tgtW = data[tgtAbs] / 255f;
                data[srcAbs] = (byte)System.Math.Clamp((srcW - transfer) * 255f, 0f, 255f);
                data[tgtAbs] = (byte)System.Math.Clamp((tgtW + transfer) * 255f, 0f, 255f);
            }
        });
    }

    // Biome: 5 planar byte layers (Arid..Jungle) — same TargetPaint+TargetNormalize blend as splat.
    void PaintBiomeAt(float wx, float wz)
    {
        if (_biomeMap == null || _biomeRes < 2) return;
        int br = _biomeRes, plane = br * br;
        float mps = _heightSize / (float)br;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        int layer = System.Math.Min(_paintLayer, _biomeChannels - 1);
        var data = _biomeMap.data;
        if (_paintTouched != null) StkCapturePlane(data, br, _biomeChannels, cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(br - 1, cr + r) + 1, row =>
        {
            Span<float> w = stackalloc float[8];   // per row (stack overflow on big brushes when inside the texel loop)
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= br) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * _paintOpacity * _strokeK * CondMask(1, col, row, br);
                if (fall <= 1e-5f) continue;
                int baseIdx = row * br + col;
                float sum = 0f;
                for (int j = 0; j < _biomeChannels; j++) { w[j] = data[j * plane + baseIdx] / 255f; sum += w[j]; }
                float target = w[layer];
                float newT = System.Math.Min(_capOpacity && _paintTool == 0 ? _paintOpacity : 1f, target + fall);
                float dlt = newT - target;
                if (dlt <= 1e-5f && sum < 1.01f) continue;
                newT = System.Math.Max(newT, target);
                float otherSum = sum - target;
                for (int j = 0; j < _biomeChannels; j++)
                {
                    if (j == layer) { w[j] = newT; continue; }
                    if (otherSum > 1e-5f) w[j] = w[j] / otherSum * System.Math.Max(0f, 1f - newT);   // biome19: the others fill 1 - target (kept the old sum: over-full texels stayed bright)
                    if (w[j] < 0f) w[j] = 0f;
                }
                for (int j = 0; j < _biomeChannels; j++)
                {
                    int abs = j * plane + baseIdx;
                    data[abs] = (byte)System.Math.Clamp(w[j] * 255f, 0f, 255f);
                }
            }
        });
    }

    // Alpha: single planar byte layer — Paint cuts the terrain away, Erase / Alt restores it.
    void PaintAlphaAt(float wx, float wz)
    {
        if (_alphaMap == null || _alphaRes < 2) return;
        int ar = _alphaRes;
        float mps = _heightSize / (float)ar;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        bool restore = _paintTool == 1 || StrokeInvert;   // Paint cuts the terrain away; Erase (or Alt) restores it
        var data = _alphaMap.data;
        if (_paintTouched != null) StkCapturePlane(data, ar, 1, cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(ar - 1, cr + r) + 1, row =>
        {
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= ar) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * CondMask(2, col, row, ar);
                if (fall < 0.5f) continue;   // alpha is binary in game: hard coverage threshold
                int abs = row * ar + col;
                float cur = data[abs] / 255f;
                float nv = restore ? 1f : 0f;
                byte nb = (byte)System.Math.Clamp(nv * 255f, 0f, 255f);
                if (nb == data[abs]) continue;
                data[abs] = nb;
            }
        });
    }

    // Topology: int32 bitmask — set/clear bit under brush coverage.
    void PaintTopoAt(float wx, float wz)
    {
        if (_topo == null || _topoRes < 2) return;
        int tr = _topoRes;
        float mps = _heightSize / (float)tr;
        float rTex = _paintRadius / mps;
        int cc = (int)System.Math.Floor((wx + _heightSize * 0.5f) / mps);
        int cr = (int)System.Math.Floor((wz + _heightSize * 0.5f) / mps);
        int r = (int)System.Math.Ceiling(rTex);
        bool erase = _paintTool == 1 || StrokeInvert;   // Erase tool or Alt
        bool clearOthers = _clearOtherTopo && !erase;
        int bit = 1 << System.Math.Min(_paintLayer, 30);
        if (_topoTouched != null) StkCaptureTopo(cr - r, cr + r, cc - r, cc + r);   // TerrainFast.cs: stroke undo snapshot
        System.Threading.Tasks.Parallel.For(System.Math.Max(0, cr - r), System.Math.Min(tr - 1, cr + r) + 1, row =>
        {
            for (int col = cc - r; col <= cc + r; col++)
            {
                if (col < 0 || col >= tr) continue;
                float dx = col - cc, dz = row - cr;
                if (Mathf.Abs(dx) > rTex || Mathf.Abs(dz) > rTex) continue;
                float fall = BrushFalloff(dx, dz, rTex) * CondMask(3, col, row, tr);
                if (fall < 0.5f) continue;   // bitmask: hard coverage threshold
                int idx = row * tr + col;
                int cur = _topo[idx];
                int nv = erase ? cur & ~bit : clearOthers ? bit : cur | bit;
                if (nv == cur) continue;
                _topo[idx] = nv;
            }
            int c0 = System.Math.Max(0, cc - r), c1 = System.Math.Min(tr - 1, cc + r);
            if (c1 >= c0) System.Buffer.BlockCopy(_topo, (row * tr + c0) * 4, _topoMap.data, (row * tr + c0) * 4, (c1 - c0 + 1) * 4);   // keep MapData in sync for save
        });
        OverlayTouched(cr - r, cr + r, cc - r, cc + r);   // LayerOverlay.cs
    }

    void PaintAtScreen(Vector2 mouse)
    {
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!PaintRay(from, dir, out var hit)) return;
        _strokeK = Mathf.Clamp(_strokeDt * 12f, 0.01f, 1f);
        PaintStrokeTo(hit.X, hit.Z);   // PainterStrokes.cs: dabs along the cursor path
        _strokeK = 1f;
    }

    void AutoTexAtScreen(Vector2 mouse)
    {
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(from, dir, out var hit)) return;
        PaintAutoTexAt(hit.X, hit.Z);
    }

}
