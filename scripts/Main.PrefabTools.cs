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
    // ---- Prefab Brush ---- (BrushStampOne / BrushStampAt / window: PrefabBrush.cs)
    // Walk the segment from→to stamping every _brushSpacing metres (keeps density uniform on fast drags).
    void BrushStampSegment(Vector2 from, Vector2 to)
    {
        float sp = Mathf.Max(0.5f, _brushSpacing);
        Vector2 d = to - from; float len = d.Length();
        if (len < 1e-3f) return;
        Vector2 dir = d / len;
        float travelled = 0f;
        // first stamp at `from` only if it's already >= spacing from the previous stamp
        if (!_brushHasLast || from.DistanceTo(_brushLast) >= sp)
        {
            BrushStampAt(from.X, from.Y);
            _brushLast = from; _brushHasLast = true;
        }
        while (travelled + sp <= len)
        {
            travelled += sp;
            Vector2 p = from + dir * travelled;
            BrushStampAt(p.X, p.Y);
            _brushLast = p;
        }
    }
    void BrushStrokeBegin(Vector2 mouse)
    {
        _brushStroke.Clear(); _brushHasLast = false; _brushEraseOps.Clear(); _brushStrokeErase = _brushErase || Input.IsKeyPressed(Key.Shift);
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) return;
        BrushStampAt(hit.X, hit.Z);
        _brushLast = new Vector2(hit.X, hit.Z); _brushHasLast = true;
    }
    void BrushStrokeMove(Vector2 mouse)
    {
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) return;
        var p = new Vector2(hit.X, hit.Z);
        if (_brushHasLast && p.DistanceTo(_brushLast) < Mathf.Max(0.5f, _brushSpacing)) return;
        if (_brushHasLast) BrushStampSegment(_brushLast, p); else BrushStrokeBegin(mouse);
    }
    void BrushStrokeEnd()
    {
        BrushStrokeCommit();
    }
    void ToggleBrushMode()
    {
        _brushMode = !_brushMode;
        if (_brushMode) { _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false; _sculpting = false; _painting = false; if (_brushPanel == null) BuildBrushPanel(); if (_brushPanel != null) _brushPanel.Visible = true; }
        else { _brushing = false; if (_brushPanel != null) _brushPanel.Visible = false; }
        GD.Print($"[brush] mode={_brushMode} items={_brushItems.Count} spacing={_brushSpacing}m (F18 off)");
    }

    // Terrain slope in degrees from central differences of the decimated height grid.
    float TerrainSlopeDeg(float x, float z)
    {
        float e = 4f;
        float dx = (SampleTerrain(x + e, z) - SampleTerrain(x - e, z)) / (2f * e);
        float dz = (SampleTerrain(x, z + e) - SampleTerrain(x, z - e)) / (2f * e);
        return Mathf.RadToDeg(Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)));
    }

    // ---- value-noise fBm ([0,1]) ----
    static float VHash(int x, int y, int seed)
    {
        uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2147483629u;
        h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16;
        return (h & 0xFFFFFF) / 16777215f;   // [0,1]
    }
    static float ValueNoise2D(float x, float y, int seed)
    {
        int x0 = Mathf.FloorToInt(x), y0 = Mathf.FloorToInt(y);
        float fx = x - x0, fy = y - y0;
        fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);   // smoothstep lattice blend
        float a = VHash(x0, y0, seed), b = VHash(x0 + 1, y0, seed), c = VHash(x0, y0 + 1, seed), d = VHash(x0 + 1, y0 + 1, seed);
        return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
    }
    static float Fbm2D(float x, float y, int octaves, float freq, float amp, int seed)
    {
        float sum = 0f, norm = 0f, f = freq, a = amp;
        for (int o = 0; o < octaves; o++) { sum += a * ValueNoise2D(x * f, y * f, seed + o * 131); norm += a; a *= 0.5f; f *= 2f; }
        return norm > 0f ? sum / norm : 0f;   // [0,1]
    }

    // Noise decor fill (WhiteNoise/ValueNoise): count = density*area*1e-6 random candidates; height/slope gates
    // replace Rust's SpawnFilter (gate=1 on pass); ValueNoise modulates acceptance by cluster fBm. Deterministic
    // per call (local rng seed) for reproducible verification. One batched ScatterOp (one undo).
    int FillRegionNoise(float x0, float z0, float x1, float z1)
    {
        if (_placeGo == null) { GD.Print("[fill] no prefab armed"); return 0; }
        float minx = Mathf.Min(x0, x1), maxx = Mathf.Max(x0, x1);
        float minz = Mathf.Min(z0, z1), maxz = Mathf.Max(z0, z1);
        float area = (maxx - minx) * (maxz - minz);
        int count = Math.Min(Mathf.RoundToInt(_fillDensity * area * 1e-6f), _fillMaxCount);
        var rng = new System.Random(12345);
        float seedX = (float)rng.NextDouble() * 2000000f - 1000000f, seedZ = (float)rng.NextDouble() * 2000000f - 1000000f;
        var placed = new List<Inst>();
        int cand = 0, rejH = 0, rejS = 0, rejN = 0;
        float freq = _fillFreq * 0.01f;   // Rust scales cluster frequency by 0.01
        for (int i = 0; i < count && placed.Count < _fillMaxCount; i++)
        {
            cand++;
            float x = minx + (float)rng.NextDouble() * (maxx - minx);
            float z = minz + (float)rng.NextDouble() * (maxz - minz);
            float h = SampleTerrain(x, z);
            if (h < _fillMinH || h > _fillMaxH) { rejH++; continue; }
            if (TerrainSlopeDeg(x, z) > _fillMaxSlope) { rejS++; continue; }
            float gate = 1f;   // spawn-filter equivalent (height/slope gates already applied above)
            float r = (float)rng.NextDouble();
            float accept = _fillAlgo == 2
                ? (_fillOffset + Fbm2D(seedX + x, seedZ + z, _fillOctaves, freq, _fillAmp, 7919)) * gate * gate
                : gate * gate;
            if (accept < r) { rejN++; continue; }
            float yaw = (float)(rng.NextDouble() * 360.0);
            float s = Mathf.Lerp(_scatterMinScale, _scatterMaxScale, (float)rng.NextDouble());
            var node = PlacePrefabShown(_placeGo, _placePath, new Vector3(x, h, z), yaw);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            node.Scale = new Vector3(s, s, s);
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
            instances.Add(ins); _newPlacements.Add(_placePath); placed.Add(ins);
        }
        if (placed.Count > 0) Push(new ScatterOp(this, placed, world));
        GD.Print($"[fill] {FillAlgoNames[_fillAlgo]} region {minx:F0},{minz:F0}..{maxx:F0},{maxz:F0} density={_fillDensity:F0}/Mm² cand={cand} placed={placed.Count} rejH={rejH} rejS={rejS} rejN={rejN} oct={_fillOctaves} freq={_fillFreq:F2} amp={_fillAmp:F2} off={_fillOffset:F2}");
        return placed.Count;
    }

    // Procedural fill: grid of _fillSpacing over the rectangle (x0,z0)-(x1,z1); keep cells passing height/slope
    // filters and dithering; random yaw + scale; one batched ScatterOp (one undo). Returns count placed.
    int FillRegion(float x0, float z0, float x1, float z1)
    {
        if (_fillAlgo != 0) return FillRegionNoise(x0, z0, x1, z1);   // WhiteNoise / ValueNoise
        if (_placeGo == null) { GD.Print("[fill] no prefab armed"); return 0; }
        float minx = Mathf.Min(x0, x1), maxx = Mathf.Max(x0, x1);
        float minz = Mathf.Min(z0, z1), maxz = Mathf.Max(z0, z1);
        float sp = Mathf.Max(1f, _fillSpacing);
        var placed = new List<Inst>();
        int cand = 0, rejH = 0, rejS = 0, rejD = 0;
        for (float x = minx; x <= maxx && placed.Count < _fillMaxCount; x += sp)
            for (float z = minz; z <= maxz && placed.Count < _fillMaxCount; z += sp)
            {
                cand++;
                float h = SampleTerrain(x, z);
                if (h < _fillMinH || h > _fillMaxH) { rejH++; continue; }
                if (TerrainSlopeDeg(x, z) > _fillMaxSlope) { rejS++; continue; }
                if ((float)_rng.NextDouble() < _fillDither) { rejD++; continue; }   // dithering: random skip
                float yaw = (float)(_rng.NextDouble() * 360.0);
                float s = Mathf.Lerp(_scatterMinScale, _scatterMaxScale, (float)_rng.NextDouble());
                var node = PlacePrefabShown(_placeGo, _placePath, new Vector3(x, h, z), yaw);
                if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
                node.Scale = new Vector3(s, s, s);
                world.AddChild(node);
                var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
                instances.Add(ins); _newPlacements.Add(_placePath); placed.Add(ins);
            }
        if (placed.Count > 0) Push(new ScatterOp(this, placed, world));
        GD.Print($"[fill] region {minx:F0},{minz:F0}..{maxx:F0},{maxz:F0} spacing={sp:F0} cand={cand} placed={placed.Count} rejH={rejH} rejS={rejS} rejD={rejD}");
        return placed.Count;
    }

    void FillAtScreen(Vector2 mouse, bool second)
    {
        if (_placeGo == null || _cam == null) { GD.Print("[fill] no prefab armed"); return; }
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[fill] no terrain under cursor"); return; }
        if (!second)
        {
            _fillA = hit; _fillPending = true;
            if (_status != null) _status.Text = $"fill corner A ({hit.X:F0},{hit.Z:F0}) — click corner B";
        }
        else
        {
            int n = FillRegion(_fillA.X, _fillA.Z, hit.X, hit.Z);
            _fillPending = false;
            if (_status != null) _status.Text = $"filled {n} x " + System.IO.Path.GetFileName(_placePath);
        }
    }

    // debug: arm the first resolvable mesh-bearing library prefab, then fill a fixed land region (headless verify)
    void DebugFill()
    {
        if (_placeGo == null)
        {
            int tries = 0;
            foreach (var p in _allPaths)
            {
                if (++tries > 60) break;
                var go = bundles.ResolveGameObject(p);
                if (go == null) continue;
                var probe = PlacePrefab(go, p, new Vector3(0f, SampleTerrain(0f, 0f), 0f), 0f);
                bool hasMesh = probe != null && CountMeshes(probe) > 0;
                probe?.QueueFree();
                if (hasMesh) { _placePath = p; _placeGo = go; break; }
            }
        }
        if (_placeGo == null) { GD.Print("[fill] DEBUG: no resolvable prefab to fill"); return; }
        int before = instances.Count;
        int n = FillRegion(-800f, -1300f, -200f, -700f);   // moderate SW-island land, gentle spots
        GD.Print($"[fill] DEBUG '{System.IO.Path.GetFileName(_placePath)}' placed={n} instances {before}->{instances.Count} (undo K)");
    }

    // ---- custom prefab library ----
    // Save: group origin = primary selection node; members stored as Unity-space PrefabData relative
    // to origin (id = stringpool hash, rotation = Unity euler degrees) — the .map contract.
    string SaveCustomPrefab()
    {
        var sel = ActiveSelection();
        if (sel.Count == 0) { GD.Print("[custom] nothing selected to save"); return null; }
        var o = sel[0].Node.GlobalPosition;
        var origin = new Vector3(o.X, o.Y, -o.Z); // Unity-space group origin
        var file = new PrefabBrushFile();
        foreach (var ins in sel)
        {
            var xf = ins.Node.GlobalTransform;
            uint id;
            if (ins.MapIndex >= 0) id = _world.prefabs[ins.MapIndex].id;
            else if (!pathToId.TryGetValue(ins.NewPath, out id)) id = pool.TryGetId(ins.NewPath) ?? 0u;
            if (id == 0u) continue;
            var p = new Vector3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z) - origin;
            UnityRotScale(xf.Basis, out var e, out var s);
            AddCustomMember(file, ins, new PrefabData
            {
                category = ins.Orig?.category ?? "Decor", id = id,
                position = new VectorData(p.X, p.Y, p.Z),
                rotation = new VectorData(e.X, e.Y, e.Z),
                scale = new VectorData(s.X, s.Y, s.Z),
            });
        }
        if (file.prefabs.Count + file.serializedBlocks.list.Count == 0) { GD.Print("[custom] selection had no resolvable ids"); return null; }
        SaveCustomIO(sel, origin, file);
        string path = System.IO.Path.Combine(CustomPrefabDir, $"custom_{System.DateTime.Now:yyyyMMdd_HHmmss}.prefab");
        PrefabFile.Save(path, file);
        GD.Print($"[custom] saved {file.prefabs.Count} prefab(s) + {file.serializedBlocks.list.Count} block(s) to {path}");
        return path;
    }

    bool LoadCustomGroup(string path)
    {
        try
        {
            var file = LoadCustomFile(path);   // + other editors' sidecar terrain textures
            _customGroup = CustomGroupMembers(file);   // prefabs + building blocks (CustomBlocks.cs)
            CbeFilterGroup(_customGroup, System.IO.Path.GetFileNameWithoutExtension(path));   // CopyPasteEditor.cs: spawnable parts only
            _customBrushFile = file;
            _customGroupFile = path;
            string lx = "";
            if (file.HasBiome) lx += $" biome{file.terrBiomeChannels}";
            if (file.HasAlpha) lx += " alpha";
            if (file.HasTopo) lx += " topo";
            GD.Print($"[custom] loaded '{System.IO.Path.GetFileName(path)}' v{file.Version} members={_customGroup.Count}{(file.HasTerrain ? $" +terrain {file.terrSide}²{lx}" : "")}");
            if (_customGroup.Count > 0 || file.HasTerrain) UpdateCustomPreview();
            return _customGroup.Count > 0 || file.HasTerrain || file.paths.Count > 0;
        }
        catch (System.Exception ex) { GD.Print($"[custom] load failed: {ex.Message}"); return false; }
    }

    // ---- Custom prefab groups ----
    // Member transforms are Unity-space relative to the group origin. Placement converts with the editor's
    // z-negation convention (Godot = x, y, -z; full euler rotation + scale), rotates the whole group by
    // _customYaw (R / Shift+R while armed), and keeps mesh-less members as gizmos instead of dropping them.
    float _customYaw;
    Node3D _customGhost; string _customGhostFile;

    static GTransform CustomMemberLocal(PrefabData e)
    {
        var pos = e.position == null ? Vector3.Zero : new Vector3(e.position.x, e.position.y, -e.position.z);
        var q = e.rotation == null ? Godot.Quaternion.Identity : UnityEulerToGodot(e.rotation.x, e.rotation.y, e.rotation.z);
        var basis = new Basis(q);
        if (e.scale != null && (e.scale.x != 1f || e.scale.y != 1f || e.scale.z != 1f)) basis = basis.ScaledLocal(new Vector3(e.scale.x, e.scale.y, e.scale.z));
        return new GTransform(basis, pos);
    }

    Node3D PlacePrefabXf(GameObject rootGo, string path, GTransform xf)
    {
        if (CmIsPath(path)) return CmBuildNode(path, xf);   // CustomModels.cs: imported 3D model
        var root = new Node3D { Name = System.IO.Path.GetFileNameWithoutExtension(path), Transform = xf };
        if (PlaceTplBegin(rootGo, path, root) is Node3D tplCopy) return tplCopy;   // PlaceTpl.cs: copy of a built template
        int budget = MaxPrefabGameObjects;
        BeginInstanceBiome(xf.Origin.X, xf.Origin.Z);
        bool fxWas = _fxBuildEffect; _fxBuildEffect = FxIsEffectPath(path);
        try
        {
            // FerriteAssets.cs: a ferrite client's prefab builds from the cooked graph (the stand-in
            // GameObject from BundleIndex.Virtual carries no components, so Recurse would draw nothing).
            if (FerriteReady && FerriteHasPrefab(path)) FerriteRecurseAt(path, root, true, ref budget);
            else Recurse(rootGo, root, true, ref budget, new HashSet<long>());
        }
        finally { _fxBuildEffect = fxWas; }
        if (budget >= MaxPrefabGameObjects) { root.QueueFree(); return null; }
        ServerEntitiesAdd(rootGo, path, root);   // ServerEntities.cs
        AddBlockSkin(root, rootGo, path, _blockBuildGrade);   // building block: draw its grade's skin model
        DedupeOverlaps(root);
        FixCableMeshes(root);   // PowerWires.cs: cable shader (wire_prefab) thickness
        if (budget < MaxPrefabGameObjects && CountMeshes(root) == 0) AddVisualProxy(root, rootGo, path);
        if (CountMeshes(root) == 0) AddPrefabGizmo(root, path);
        PlaceTplEnd(rootGo, path, root);   // PlaceTpl.cs
        return root;
    }

    GTransform CustomGroupXf(float gx, float gz) { CustomPrefabCreateSnap(ref gx, ref gz); return new GTransform(new Basis(Vector3.Up, _customYaw), new Vector3(gx, SampleTerrain(gx, gz) + EditGroupTransformsOffset(), gz)); }   // EditGroupTransforms.cs: height offset

    // PlaceCustomGroup / PlaceCustomExtras: CustomPrefabCreate.cs

    // IO records of the saved selection, positions relative to the group origin (Unity space).
    void SaveCustomIO(List<Inst> sel, Vector3 origin, RustBuild.MapIO.PrefabBrushFile file)
    {
        SyncIOPositions();
        var selSet = new HashSet<Inst>(sel);
        var recs = _io.Where(r => r.Inst != null && selSet.Contains(r.Inst) && RecLive(r)).ToList();
        bool Inside(IOConn c) => c != null && recs.Any(r => r.fullPath == c.fullPath && Mathf.Abs(r.ux - c.x) < 0.01f && Mathf.Abs(r.uy - c.y) < 0.01f && Mathf.Abs(r.uz - c.z) < 0.01f);
        RustBuild.MapIO.PBConnection Rel(IOConn c) => !Inside(c)
            ? new RustBuild.MapIO.PBConnection { fullPath = "", position = new RustBuild.MapIO.VectorData(0, 0, 0) }
            : new RustBuild.MapIO.PBConnection { fullPath = c.fullPath, position = new RustBuild.MapIO.VectorData(c.x - origin.X, c.y - origin.Y, c.z - origin.Z), input = c.input, connectedTo = c.connectedTo, type = c.type };
        foreach (var r in recs)
            file.ioData.entities.Add(new RustBuild.MapIO.PBIOEntity
            {
                fullPath = r.fullPath, position = new RustBuild.MapIO.VectorData(r.ux - origin.X, r.uy - origin.Y, r.uz - origin.Z),
                inputs = r.inputs.Select(Rel).ToArray(), outputs = r.outputs.Select(Rel).ToArray(),
                accessLevel = r.accessLevel, doorEffect = r.doorEffect, timerLength = r.timerLength, frequency = r.frequency,
                unlimitedAmmo = r.unlimitedAmmo, peaceKeeper = r.peaceKeeper, autoTurretWeapon = r.autoTurretWeapon, branchAmount = r.branchAmount,
                targetCounterNumber = r.targetCounterNumber, rcIdentifier = r.rcIdentifier, counterPassthrough = r.counterPassthrough, floors = r.floors, phoneName = r.phoneName,
            });
    }


    // Translucent preview of the armed group under the cursor (rebuilt when a different file is armed).
    void UpdateCustomGhost()
    {
        if (!_customMode || _customGroup == null || _cam == null)
        {
            if (_customGhost != null) { _customGhost.QueueFree(); _customGhost = null; _customGhostFile = null; }
            return;
        }
        if (_customGhost == null || _customGhostFile != _customGroupFile)
        {
            if (_customGhost != null) _customGhost.QueueFree();
            _customGhost = new Node3D { Name = "CustomGhost" };
            AddChild(_customGhost);
            _customGhostFile = _customGroupFile;
            int n = 0;
            foreach (var e in _customGroup)
            {
                n++;   // every member (the old 300 cap hid parts of big prefabs)
                string p = pool.TryGet(e.id);
                var go = p == null ? null : bundles.ResolveGameObject(p);
                if (go == null) continue;
                var node = PlaceCustomMember(go, p, CustomMemberLocal(e), e);
                if (node != null) _customGhost.AddChild(node);
            }
            if (_ghostMat == null)
                _ghostMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, AlbedoColor = new Color(0.3f, 0.9f, 0.4f, 0.45f), CullMode = BaseMaterial3D.CullModeEnum.Disabled };
            void Ov(Node x) { if (x is GeometryInstance3D gi) { gi.MaterialOverride = _ghostMat; gi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; } foreach (var c in x.GetChildren()) Ov(c); }
            Ov(_customGhost);
            CustomGhostExtras(_customGhost);   // CustomPreview.cs: terrain patch + paths
        }
        var mp = GetViewport().GetMousePosition();
        var o = _cam.ProjectRayOrigin(mp); var d = _cam.ProjectRayNormal(mp);
        if (!RayTerrain(o, d, out var hit)) { _customGhost.Visible = false; return; }
        _customGhost.GlobalTransform = CustomGroupXf(hit.X, hit.Z);
        CustomGhostAfterMove(_customGhost);
        _customGhost.Visible = true;
    }


    // Blend the brush's captured terrain into the map at (gx,gz) with a radial fade (1 at centre →
    // 0 at the brush edge). Height blended in raw-short space (linear in world Y); splat blended
    // per-layer then renormalised to preserve each texel's total weight. Applies changes directly and
    // rebuilds the affected region; returns the undo ops (height + splat) so one undo reverts both.
    bool StampBrushTerrain(float gx, float gz, out List<IUndoable> tops, float yaw = 0f)
    {
        tops = null; _stampInv = new Basis(Vector3.Up, yaw).Inverse();   // StampYaw.cs: the stamp turns with the group
        if (CustomPrefabCreateOwns(_customBrushFile)) return CustomPrefabCreateStamp(_customBrushFile, gx, gz, yaw, out tops);   // CustomPrefabCreate.cs: per-layer capture, blend options
        var b = _customBrushFile;
        if (b == null || !b.HasTerrain || _heightRaw == null) return false;
        var ops = new List<IUndoable>();
        int side = b.terrSide, R = (side - 1) / 2;
        int res = _heightRes;
        float mpsH = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        float radius = b.terrMeters * 0.5f;
        int cih = (int)System.Math.Round((gz + half) / mpsH), cjh = (int)System.Math.Round((gx + half) / mpsH);

        // ---- height ----
        var hidx = new List<int>(); var hold = new List<short>(); var hnew = new List<short>();
        int hminI = int.MaxValue, hmaxI = int.MinValue, hminJ = int.MaxValue, hmaxJ = int.MinValue;
        for (int i = cih - R; i <= cih + R; i++)
        {
            if (i < 0 || i >= res) continue;
            float wz = -half + i * mpsH;
            for (int j = cjh - R; j <= cjh + R; j++)
            {
                if (j < 0 || j >= res) continue;
                float wx = -half + j * mpsH;
                float dx = wx - gx, dz = wz - gz;
                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                if (dist > radius) continue;
                float t = System.Math.Clamp(1f - dist / radius, 0f, 1f); float f = t * t * (3f - 2f * t);
                if (f <= 1e-4f) continue;
                float bh = BilinearBrushHeight(b.terrHeight, side, StampRow(wx - gx, wz - gz, mpsH, R), StampCol(wx - gx, wz - gz, mpsH, R));
                int idx = i * res + j;
                short oldS = _heightRaw[idx];
                short newS = (short)System.Math.Clamp(System.Math.Round(oldS + (bh - oldS) * f), short.MinValue, short.MaxValue);
                if (newS == oldS) continue;
                _heightRaw[idx] = newS;
                hidx.Add(idx); hold.Add(oldS); hnew.Add(newS);
                if (i < hminI) hminI = i; if (i > hmaxI) hmaxI = i; if (j < hminJ) hminJ = j; if (j > hmaxJ) hmaxJ = j;
            }
        }
        bool anyH = hidx.Count > 0;
        if (anyH)
        {
            RecomputeDecimated();
            int imin = System.Math.Max(0, hminI / (Step * Chunk)), imax = System.Math.Min(_chunksX - 1, hmaxI / (Step * Chunk));
            int jmin = System.Math.Max(0, hminJ / (Step * Chunk)), jmax = System.Math.Min(_chunksX - 1, hmaxJ / (Step * Chunk));
            RebuildHeightRegion(imin, imax, jmin, jmax);
            BuildMinimap();
            ops.Add(new SculptOp(this, hidx.ToArray(), hold.ToArray(), hnew.ToArray(), imin, imax, jmin, jmax));
        }

        // ---- splat ----
        if (_splat != null && _splatRes >= 2 && b.terrSplat != null && b.terrSplat.Length == side * side * 8)
        {
            int sr = _splatRes, plane = sr * sr;
            float mpsS = _splatSize / (float)sr, halfS = _splatSize * 0.5f;
            int cr = (int)System.Math.Round((gz + halfS) / mpsS), cc = (int)System.Math.Round((gx + halfS) / mpsS);
            int Rs = (int)System.Math.Ceiling(radius / mpsS);
            var sidx = new List<int>(); var sold = new List<byte>(); var snew = new List<byte>();
            int sminI = int.MaxValue, smaxI = int.MinValue, sminJ = int.MaxValue, smaxJ = int.MinValue;
            Span<float> w = stackalloc float[8];   // hoisted: stackalloc inside the loop overflowed the stack on big brushes
            for (int row = cr - Rs; row <= cr + Rs; row++)
            {
                if (row < 0 || row >= sr) continue;
                float wz = -halfS + row * mpsS;
                for (int col = cc - Rs; col <= cc + Rs; col++)
                {
                    if (col < 0 || col >= sr) continue;
                    float wx = -halfS + col * mpsS;
                    float dx = wx - gx, dz = wz - gz;
                    float dist = Mathf.Sqrt(dx * dx + dz * dz);
                    if (dist > radius) continue;
                    float t = System.Math.Clamp(1f - dist / radius, 0f, 1f); float f = t * t * (3f - 2f * t);
                    if (f <= 1e-4f) continue;
                    int bi = System.Math.Clamp((int)System.Math.Round(StampRow(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bj = System.Math.Clamp((int)System.Math.Round(StampCol(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bo = (bi * side + bj) * 8;
                    int baseIdx = row * sr + col;
                    float sum = 0f;
                    for (int j = 0; j < 8; j++) { w[j] = _splat[j * plane + baseIdx] / 255f; sum += w[j]; }
                    bool changed = false;
                    for (int j = 0; j < 8; j++)
                    {
                        float bv = b.terrSplat[bo + j] / 255f;
                        float nv = w[j] + (bv - w[j]) * f;
                        int nb = (int)System.Math.Clamp(System.Math.Round(nv * 255f), 0, 255);
                        int ob = _splat[j * plane + baseIdx];
                        if (nb != ob) { sidx.Add(j * plane + baseIdx); sold.Add((byte)ob); snew.Add((byte)nb); changed = true; }
                    }
                    if (!changed) continue;
                    if (row < sminI) sminI = row; if (row > smaxI) smaxI = row; if (col < sminJ) sminJ = col; if (col > smaxJ) smaxJ = col;
                }
            }
            if (sidx.Count > 0)
            {
                for (int k = 0; k < sidx.Count; k++) _splat[sidx[k]] = snew[k];
                // splat texel → chunk (splat res may differ from height res; map via world)
                float mpsHc = mpsH;
                int imin = System.Math.Max(0, (int)((sminI * mpsS - halfS + half) / mpsHc / (Step * Chunk))), imax = System.Math.Min(_chunksX - 1, (int)((smaxI * mpsS - halfS + half) / mpsHc / (Step * Chunk)));
                int jmin = System.Math.Max(0, (int)((sminJ * mpsS - halfS + half) / mpsHc / (Step * Chunk))), jmax = System.Math.Min(_chunksX - 1, (int)((smaxJ * mpsS - halfS + half) / mpsHc / (Step * Chunk)));
                RebuildChunkRect(imin, imax, jmin, jmax);
                RebakeChunkWorldRect(imin, imax, jmin, jmax);
                ops.Add(new PaintOp(this, sidx.ToArray(), sold.ToArray(), snew.ToArray(), imin, imax, jmin, jmax));
            }
        }

        float half0 = _heightSize * 0.5f;
        // ---- biome (planar byte layers, per-channel lerp like splat; needs matching channel count) ----
        if (b.HasBiome && _biomeMap?.data != null && _biomeRes >= 2 && b.terrBiomeChannels == _biomeChannels)
        {
            int brr = _biomeRes, bplane = brr * brr, ch = _biomeChannels;
            float mpsB = _heightSize / (float)brr;
            int cr = (int)System.Math.Round((gz + half0) / mpsB), cc = (int)System.Math.Round((gx + half0) / mpsB);
            int Rb = (int)System.Math.Ceiling(radius / mpsB);
            var bidx = new List<int>(); var bold = new List<byte>(); var bnew = new List<byte>();
            for (int row = cr - Rb; row <= cr + Rb; row++)
            {
                if (row < 0 || row >= brr) continue;
                float wz = -half0 + row * mpsB;
                for (int col = cc - Rb; col <= cc + Rb; col++)
                {
                    if (col < 0 || col >= brr) continue;
                    float wx = -half0 + col * mpsB;
                    float dist = Mathf.Sqrt((wx - gx) * (wx - gx) + (wz - gz) * (wz - gz));
                    if (dist > radius) continue;
                    float t = System.Math.Clamp(1f - dist / radius, 0f, 1f); float f = t * t * (3f - 2f * t);
                    if (f <= 1e-4f) continue;
                    int bi = System.Math.Clamp((int)System.Math.Round(StampRow(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bj = System.Math.Clamp((int)System.Math.Round(StampCol(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bo = (bi * side + bj) * ch;
                    int baseIdx = row * brr + col;
                    for (int j = 0; j < ch; j++)
                    {
                        int abs = j * bplane + baseIdx;
                        int ob = _biomeMap.data[abs];
                        int nb = (int)System.Math.Clamp(System.Math.Round(ob + (b.terrBiome[bo + j] - ob) * f), 0, 255);
                        if (nb != ob) { bidx.Add(abs); bold.Add((byte)ob); bnew.Add((byte)nb); }
                    }
                }
            }
            if (bidx.Count > 0)
            {
                for (int k = 0; k < bidx.Count; k++) _biomeMap.data[bidx[k]] = bnew[k];
                ops.Add(new PlanePaintOp(this, _biomeMap, "region biome", bidx.ToArray(), bold.ToArray(), bnew.ToArray(), brr));
            }
        }

        // ---- alpha (single byte plane, direct lerp; PlanePaintOp rebakes albedo transparency) ----
        if (b.HasAlpha && _alphaMap?.data != null && _alphaRes >= 2)
        {
            int arr = _alphaRes;
            float mpsA = _heightSize / (float)arr;
            int cr = (int)System.Math.Round((gz + half0) / mpsA), cc = (int)System.Math.Round((gx + half0) / mpsA);
            int Ra = (int)System.Math.Ceiling(radius / mpsA);
            var aidx = new List<int>(); var aold = new List<byte>(); var anew = new List<byte>();
            for (int row = cr - Ra; row <= cr + Ra; row++)
            {
                if (row < 0 || row >= arr) continue;
                float wz = -half0 + row * mpsA;
                for (int col = cc - Ra; col <= cc + Ra; col++)
                {
                    if (col < 0 || col >= arr) continue;
                    float wx = -half0 + col * mpsA;
                    float dist = Mathf.Sqrt((wx - gx) * (wx - gx) + (wz - gz) * (wz - gz));
                    if (dist > radius) continue;
                    float t = System.Math.Clamp(1f - dist / radius, 0f, 1f); float f = t * t * (3f - 2f * t);
                    if (f <= 1e-4f) continue;
                    int bi = System.Math.Clamp((int)System.Math.Round(StampRow(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bj = System.Math.Clamp((int)System.Math.Round(StampCol(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int abs = row * arr + col;
                    int ob = _alphaMap.data[abs];
                    int nb = (int)System.Math.Clamp(System.Math.Round(ob + (b.terrAlpha[bi * side + bj] - ob) * f), 0, 255);
                    if (nb != ob) { aidx.Add(abs); aold.Add((byte)ob); anew.Add((byte)nb); }
                }
            }
            if (aidx.Count > 0)
            {
                for (int k = 0; k < aidx.Count; k++) _alphaMap.data[aidx[k]] = anew[k];
                ops.Add(new PlanePaintOp(this, _alphaMap, "region alpha", aidx.ToArray(), aold.ToArray(), anew.ToArray(), arr));
            }
        }

        // ---- topology (int32 bitmask; threshold at fade 0.5 — bitmasks don't interpolate) ----
        if (b.HasTopo && _topo != null && _topoRes >= 2)
        {
            int tr = _topoRes;
            float mpsT = _heightSize / (float)tr;
            int cr = (int)System.Math.Round((gz + half0) / mpsT), cc = (int)System.Math.Round((gx + half0) / mpsT);
            int Rt = (int)System.Math.Ceiling(radius / mpsT);
            var tidx = new List<int>(); var told = new List<int>(); var tnew = new List<int>();
            for (int row = cr - Rt; row <= cr + Rt; row++)
            {
                if (row < 0 || row >= tr) continue;
                float wz = -half0 + row * mpsT;
                for (int col = cc - Rt; col <= cc + Rt; col++)
                {
                    if (col < 0 || col >= tr) continue;
                    float wx = -half0 + col * mpsT;
                    float dist = Mathf.Sqrt((wx - gx) * (wx - gx) + (wz - gz) * (wz - gz));
                    if (dist > radius) continue;
                    float t = System.Math.Clamp(1f - dist / radius, 0f, 1f); float f = t * t * (3f - 2f * t);
                    if (f < 0.5f) continue;
                    int bi = System.Math.Clamp((int)System.Math.Round(StampRow(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int bj = System.Math.Clamp((int)System.Math.Round(StampCol(wx - gx, wz - gz, mpsH, R)), 0, side - 1);
                    int to = (bi * side + bj) * 4;
                    int bv = b.terrTopo[to] | (b.terrTopo[to + 1] << 8) | (b.terrTopo[to + 2] << 16) | (b.terrTopo[to + 3] << 24);
                    int abs = row * tr + col;
                    int ob = _topo[abs];
                    if (bv != ob) { tidx.Add(abs); told.Add(ob); tnew.Add(bv); }
                }
            }
            if (tidx.Count > 0)
            {
                for (int k = 0; k < tidx.Count; k++) { _topo[tidx[k]] = tnew[k]; System.Buffer.BlockCopy(new[] { tnew[k] }, 0, _topoMap.data, tidx[k] * 4, 4); }
                BuildWaterMesh();
                ops.Add(new TopoPaintOp(this, tidx.ToArray(), told.ToArray(), tnew.ToArray()));
            }
        }

        if (ops.Count == 0) return false;
        tops = ops;
        return true;
    }

    // Bilinear sample of the brush height grid (raw short encoding) at fractional (row,col).
    static float BilinearBrushHeight(byte[] h, int side, float row, float col)
    {
        int ri = (int)System.Math.Floor(row); ri = System.Math.Clamp(ri, 0, side - 1);
        int ci = (int)System.Math.Floor(col); ci = System.Math.Clamp(ci, 0, side - 1);
        int ri1 = System.Math.Min(ri + 1, side - 1), ci1 = System.Math.Min(ci + 1, side - 1);
        float fr = System.Math.Clamp(row - ri, 0f, 1f), fc = System.Math.Clamp(col - ci, 0f, 1f);
        short G(int r, int c) { int o = (r * side + c) * 2; return (short)(h[o] | (h[o + 1] << 8)); }
        float a = G(ri, ci), b = G(ri, ci1), c = G(ri1, ci), d = G(ri1, ci1);
        return (a * (1 - fc) + b * fc) * (1 - fr) + (c * (1 - fc) + d * fc) * fr;
    }

    void PlaceCustomAtScreen(Vector2 mouse)
    {
        if (_cam == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[custom] no terrain under cursor"); return; }
        PlaceCustomGroup(hit.X, hit.Z);
    }

    // Insert: empty selection = full headless round-trip (select first 3 live -> save -> reload from
    // disk -> place at known point); with selection = save+reload+arm click-to-place; while armed = disarm.
    void InsertCustomPrefab()
    {
        if (_customMode) { _customMode = false; GD.Print("[custom] placement disarmed"); return; }
        var live = instances.FindAll(i => !i.Deleted && i.Node != null && GodotObject.IsInstanceValid(i.Node));
        if (live.Count == 0) { GD.Print("[custom] no live instances"); return; }
        if (_selection.Count == 0)
        {
            if (_status != null) _status.Text = "Select the prefabs to save as a custom prefab first (Insert)";
            GD.Print("[custom] Insert: nothing selected");
        }
        else
        {
            SaveSelectionAsCustom(true);   // asks for the name, saves, arms (CustomPrefabCreateUi.cs)
        }
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (StartMenuVisible && BusyActive) { BusyBlocksInput(e); return; }   // Esc cancels a generation started from the start screen
        if (StartMenuVisible) return; // editor shortcuts stay inert until a map is created/opened
        if (TatEditorInput(e)) return;   // TattooEditor.cs: Ctrl+Z undoes tattoo strokes/stamps while that window is open
        if (BusyBlocksInput(e)) return;   // ProgressUI.cs: nothing reaches the editor while a long operation runs
        if (CinemaInput(e)) return;   // CinemaPlay.cs / CinemaViz.cs: playback keys, camera path nodes
        if (_playMode) { PlayInput(e); return; }
        if (CoopAdminInput(e)) return;   // co-op zone drawing (CoopZonesUi.cs)
        if (SamplerInput(e)) return;   // TerrainSampler.cs (read-only: before the view-only filter)
        if (CoopViewOnlyInput(e)) return;   // co-op viewer: no edit input (CoopRoles.cs)
        if (IOEditInput(e)) return;   // IO slot-handle drag wiring
        if (CustomPrefabCreateInput(e)) return;   // CustomPrefabCreateUi.cs: drawing a custom prefab region
        if (ServerDataInput(e)) return;   // ServerOccNav.cs: occlusion probe point picking
        if (RtlInput(e)) return;   // RoadTunnelsUi.cs: road tunnel entrance / exit picking
        if (CpFixPickInput(e)) return;   // CustomPrefabsFixedPosition.cs: pick a fixed custom prefab spot
        if (CpeInput(e)) return;   // CustomPrefabEditor.cs: pick the anchor
        if (MisInput(e)) return;   // MissionCreator.cs: pick a mission point
        if (SceInput(e)) return;   // SceneCreatorMap.cs: places, paths and handles of a cut scene
        if (NzPickInput(e)) return;   // IslandLinkDetection.cs: pick an island by clicking it
        if (DigInput(e)) return;   // DigLoot.cs: painting dig loot areas
        if (SprInput(e)) return;   // SprayDecals.cs
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Right)
        {
            _captured = mb.Pressed;
            Input.MouseMode = _captured ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
        }
        else if (!_captured && e is InputEventMouseButton mmb && mmb.ButtonIndex == MouseButton.Middle && mmb.Pressed)
        {
            // Pick list: middle-click cycles the pick list (Menu key has no bridge binding)
            if (_pickList != null && _pickList.Visible) { CyclePick(); return; }
            var hs = PickAll(mmb.Position);
            if (hs.Count >= 2) { _pickHits.Clear(); _pickHits.AddRange(hs); _pickIx = 0; Select(hs[0].ins); ShowPickList(mmb.Position); }
        }
        else if (!_captured && e is InputEventMouseButton lb && lb.ButtonIndex == MouseButton.Left)
        {
            if (_tunnelMode) { TunMouseButton(lb); return; }
            if (_cpArmed) { if (lb.Pressed) CopyPasteClick(lb.Position); return; }
            if (_bpMode) { BpMouseButton(lb); return; }
            if (_newPathMode)
            {
                if (lb.Pressed) AddDraftNode(lb.Position);
                return;
            }
            if (_fillMode)
            {
                if (lb.Pressed) FillAtScreen(lb.Position, _fillPending);
                return;
            }
            if (_wireMode)
            {
                if (lb.Pressed) WireClick(lb.Position);
                return;
            }
            if (_scatterMode)
            {
                if (lb.Pressed) ScatterAtScreen(lb.Position);
                return;
            }
            if (_brushMode)
            {
                if (lb.Pressed) { _brushing = true; BrushStrokeBegin(lb.Position); }
                else if (_brushing) { _brushing = false; BrushStrokeEnd(); }
                return;
            }
            if (_customMode)
            {
                if (lb.Pressed) PlaceCustomAtScreen(lb.Position);
                return;
            }
            if (_npcMode)
            {
                if (lb.Pressed)
                {
                    if (_npcMarkerRoot != null)
                    {
                        int ix = PickMarker(_npcMarkerRoot, lb.Position);
                        if (ix >= 0) { if (Input.IsKeyPressed(Key.Alt)) DeleteNpc(ix); else SelectNpcMarker(ix); return; }
                    }
                    PlaceNpcAtScreen(lb.Position);
                }
                return;
            }
            if (_vehicleMode)
            {
                if (lb.Pressed)
                {
                    if (_vehicleMarkerRoot != null)
                    {
                        int ix = PickMarker(_vehicleMarkerRoot, lb.Position);
                        if (ix >= 0) { if (Input.IsKeyPressed(Key.Alt)) DeleteVehicle(ix); else SelectVehicleMarker(ix); return; }
                    }
                    PlaceVehicleAtScreen(lb.Position);
                }
                return;
            }
            if (_ioMode)
            {
                if (lb.Pressed) IOClick(lb.Position);
                return;
            }
            if (_autoTexMode)
            {
                _autoTexPainting = lb.Pressed;
                if (lb.Pressed) { _autoTexOld = new(); _autoTexTouched = new(); AutoTexAtScreen(lb.Position); }
                else CommitAutoTex();
                return;
            }
            if (_paintMode)
            {
                if (lb.Pressed && WmPickClick(lb.Position)) return;   // WaterMapEditor.cs
                if (lb.Pressed && CustopBlockStroke()) return;   // CustomTopoNames.cs: an unnamed custom topology bit gets its name + colour first
                _painting = lb.Pressed;
                if (lb.Pressed) { _paintTouchedType = _paintLayerType; if (_paintTouchedType == 3) _topoTouched = new(); else if (_paintTouchedType == 4) _customTopoTouched = new(); else { _paintTouched = new(); if (_paintTool == CliffToolId) { _topoTouched = new(); _cliffMask = _topoRes > 1 ? new bool[_topoRes * _topoRes] : null; } } PaintAtScreen(lb.Position); }
                else CommitPaint();
                return;
            }
            if (_sculptMode)
            {
                if (lb.Pressed && _sculptOp == 1 && Input.IsKeyPressed(Key.Alt)) { FlattenSample(lb.Position); _sculpting = false; return; }   // EditGroupTransforms.cs: Alt+click samples the flatten height
                // Clone Stamp: Alt+LMB sets the clone source point (no paint this click).
                if (lb.Pressed && _sculptOp == 10 && Input.IsKeyPressed(Key.Alt))
                {
                    if (RayTerrain(_cam.ProjectRayOrigin(lb.Position), _cam.ProjectRayNormal(lb.Position), out var sh))
                    { _cloneSource = new Vector2(sh.X, sh.Z); _cloneSourceSet = true; GD.Print($"[clone] source set at ({sh.X:F0},{sh.Z:F0})"); }
                    _sculpting = false;
                    return;
                }
                // Bridge: two discrete clicks — first sets A (captures terrain height), second sets B and lays the deck.
                if (_sculptOp == 11)
                {
                    if (lb.Pressed && !_bridgeDown)
                    {
                        _bridgeDown = true;
                        if (RayTerrain(_cam.ProjectRayOrigin(lb.Position), _cam.ProjectRayNormal(lb.Position), out var bh))
                        {
                            if (!_bridgeASet) { _bridgeA = new Vector2(bh.X, bh.Z); _bridgeAh = bh.Y; _bridgeASet = true; GD.Print($"[bridge] A=({bh.X:F0},{bh.Z:F0}) h={bh.Y:F1} — now click B"); }
                            else { _bridgeB = new Vector2(bh.X, bh.Z); _bridgeBh = bh.Y; ApplyBridge(); _bridgeASet = false; }
                        }
                    }
                    else if (!lb.Pressed) _bridgeDown = false;
                    _sculpting = false;
                    return;
                }
                _sculpting = lb.Pressed;
                if (lb.Pressed) { _sculptTouched = new(); _strokeStart = true; SculptAtScreen(lb.Position); }
                else CommitSculpt();
                return;
            }
            if (lb.Pressed)
            {
                if (SelectionToolsMouseDown(lb.Position)) return;   // inspector "Move to cursor" armed: this click picks the terrain point
                if (!BoxModHeld() && GizmoMouseDown(lb.Position)) return;   // transform gizmo handles take priority
                // Alt (Keybindings sel.boxmod) + LMB-drag = marquee rectangle selection, also starting on a prefab (AltBoxSelect.cs).
                // From a selected prefab or a move arrow it becomes a terrain-following move once the mouse travels (SnapButtons.cs).
                if (BoxModHeld()) { if (_gzMode == GzMode.Move) GroundDragArm(lb.Position); MarqueePressMod(lb.Position); return; }
                if (_placePath != null) { PlaceAt(lb.Position); return; }
                if (SimClickCrate(lb.Position)) return;   // SimOilRigAssault.cs: oil rig locked crate
                // when a path is selected, clicking a node handle starts dragging that node
                if (_selPath != null && PathEdMouseDown(lb.Position)) return;   // PathEditor.cs: node gizmo, Shift+click add node
                if (_selPath != null)
                {
                    int ni = PickPathNode(lb.Position);
                    if (ni >= 0) { _selNode = ni; BeginNodeDrag(lb.Position); return; }
                }
                if (AzClickFirst(lb.Position)) return;   // AiZones.cs: a point tool of the AI Zones window is on
                if (PathClickFirst(lb.Position)) return;   // PathClickFirst.cs: Path Tools open = paths before prefabs
                var hits = PickAllFast(lb.Position, true);
                var hit = GzClickHit(hits, lb.Position);   // keeps an already-selected prefab under the cursor
                if (hit != null)
                {
                    DeselectPath();
                    if (Input.IsKeyPressed(Key.Ctrl))
                    {
                        // Ctrl+click toggles membership in the multi-select set (no drag on toggle-off).
                        HidePickList();
                        if (_selection.Contains(hit))
                        {
                            _selection.Remove(hit);
                            SetPrimaryBox(_selection.Count > 0 ? _selection[_selection.Count - 1] : null);
                            return;
                        }
                        _selection.Add(hit);
                        ExpandGroup(hit);
                        SetPrimaryBox(hit);
                    }
                    else if (CustomPrefabCopiesMemberOnly(lb, hit)) { }   // CustomPrefabCopies.cs: double-click = just this group member
                    else if (!_selection.Contains(hit)) Select(hit); else SelectNoRebuild(hit);
                    // Pick list: overlapping prefabs -> pick list (nearest auto-selected so drag still works)
                    HidePickList();   // LMB pick list removed: it popped up over the gizmo. Alt+click cycles, MMB lists
                    if (_gzMode == GzMode.Select) MarqueePressPath(lb.Position);   // Select mode: a drag from the prefab draws a box (BoxSelect.cs)
                    else BeginPrefabDrag(hit, lb.Position);
                }
                else
                {
                    HidePickList();
                    var pv = PickPath(lb.Position);
                    if (pv != null && pv != _selPath) SelectPath(pv);
                    if (pv != null) PathSelectNodeAtPick();   // PathEditor.cs: a road clicked on the ground under its path
                    if (pv == null) MarqueePressEmpty(lb.Position);   // BoxSelect.cs: empty ground = deselect + box selection
                    else MarqueePressPath(lb.Position);   // BoxSelect.cs: a drag from a road / river boxes too
                }
            }
            else
            {
                GroundDragDisarm();   // SnapButtons.cs
                if (_gzDrag != GzPart.None) { GizmoMouseUp(); return; }
                if (_marquee)
                {
                    _marquee = false;
                    if (_marqueeRect != null) _marqueeRect.Visible = false;
                    if (_marqueeLine != null) _marqueeLine.Visible = false;
                    if (_mqPlain && (_marqueeB - _marqueeA).Length() < MqStartPx) GzClickRelease(); else _clickCollapse = null;   // Select mode click on a multi-selection member: just it
                    if (AltClickCycle(_marqueeA, _marqueeB)) return;
                    MarqueeFinish();   // BoxSelect.cs
                    return;
                }
                if (_nodeDragging) CommitNodeDrag();
                if (_dragging)
                {
                    var ops = new List<IUndoable>();
                    foreach (var kv in _dragBefore)
                    {
                        var ins = kv.Key;
                        if (ins.Node == null || !ins.Node.IsInsideTree()) continue;
                        var cur = ins.Node.GlobalTransform;
                        if (cur != kv.Value) ops.Add(new TransformOp(this, ins, kv.Value, cur));
                    }
                    if (ops.Count == 1) Push(ops[0]);
                    else if (ops.Count > 1) Push(new CompositeOp("move", ops));
                    foreach (var kv in _dragBefore) if (WaterPrefab(PathOf(kv.Key))) { RebuildWaterCullVolumes(); BuildWaterMeshSoon(); break; }
                    _dragBefore.Clear();
                    GzClickRelease();
                }
                _dragging = false;
            }
        }
        else if (!_captured && _tunnelMode && e is InputEventMouseMotion tmv)
        {
            TunMouseMove(tmv.Position);
        }
        else if (!_captured && e is InputEventMouseMotion gmm && GizmoActive && (_gzDrag != GzPart.None || (!_marquee && !_nodeDragging && !_dragging)))
        {
            GizmoMouseMove(gmm.Position);
        }
        else if (!_captured && _marquee && e is InputEventMouseMotion mq)
        {
            if (GroundDragFromMarquee(mq.Position)) return;   // SnapButtons.cs: Alt press on a selected prefab / move arrow, now dragging
            _marqueeB = mq.Position; UpdateMarqueeRect();
        }
        else if (!_captured && _nodeDragging && e is InputEventMouseMotion nm)
        {
            MovePathNodeTo(nm.Position);
        }
        else if (!_captured && _painting && e is InputEventMouseMotion)
        {
            // painting is applied every frame in TickTerrainStrokes
        }
        else if (!_captured && _brushing && e is InputEventMouseMotion bm)
        {
            BrushStrokeMove(bm.Position);
        }
        else if (!_captured && _sculpting && e is InputEventMouseMotion)
        {
            // sculpting is applied every frame in TickTerrainStrokes
        }
        else if (!_captured && _dragging && e is InputEventMouseMotion dm)
        {
            MoveSelectedTo(dm.Position);
        }
        else if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (SelectionToolsKey(k)) return;
            if (BpKey(k)) return;   // building planner keys (BuildingPlannerUi.cs)
            if (KBExtraKey(k)) return;   // Keybinds.cs: keys the user gave to menu-only actions
            if (!_sculptMode && !_paintMode && !_tunnelMode && KBAny(k, "gizmo.move", "gizmo.rotate", "gizmo.scale", "gizmo.space", "gizmo.select"))   // Keybinds.cs
            {
                if (KB("gizmo.space", k)) GizmoToggleSpace();
                else GizmoSetMode(KB("gizmo.move", k) ? GzMode.Move : KB("gizmo.rotate", k) ? GzMode.Rotate : KB("gizmo.select", k) ? GzMode.Select : GzMode.Scale);
                return;
            }
            if (_sculptMode && KBSculptOp(k) is int opIx)
            {
                _sculptOp = opIx; if (opIx == 11) { _bridgeASet = false; _bridgeDown = false; } SyncTerrainPanels(); GD.Print($"[sculpt] op={_sculptOp} ({SculptOpNames[_sculptOp]})");
            }
            else if (_sculptMode && KBAny(k, "sculpt.clone", "sculpt.clone2"))
            {
                _sculptOp = 10; SyncTerrainPanels(); GD.Print($"[sculpt] op=10 ({SculptOpNames[10]}) — Alt+LMB sets source, then paint copies from it");
            }
            else if (_sculptMode && KB("sculpt.bridge", k))
            {
                _sculptOp = 11; _bridgeASet = false; _bridgeDown = false; SyncTerrainPanels(); GD.Print($"[sculpt] op=11 ({SculptOpNames[11]}) — click A then B to lay a flat bridge deck (width {_bridgeWidth:F0}m)");
            }
            else if (KB("edit.redo2", k)) UserRedo();
            else if (KB("view.fullscreen", k)) ToggleFullscreen();   // Alt+Enter — Windows fullscreen convention
            else if (KB("edit.undo", k)) UserUndo();
            else if (KB("edit.redo", k)) UserRedo();
            else if (KB("view.flashlight", k)) ToggleFlashlight();
            else if (KB("tool.play", k)) TogglePlayMode();
            else if (KB("edit.selectall", k)) { if (!PathEdSelectAll()) SelectAllInstances(); }   // Ctrl+A select all (before plain-A fill-algo cycle)
            else if (KB("edit.invert", k)) InvertSelection();      // Ctrl+I invert selection (before plain-I)
            else if (KB("edit.delete", k)) { if (_selPath != null) PathEdDelete(); else DeleteSelected(); }
            else if (KB("file.save", k)) SaveMap();
            else if (KB("path.new", k)) { if (_newPathMode) CancelNewPath(); else StartNewPath(); }
            else if (KB("tool.scatter", k))
            {
                _scatterMode = !_scatterMode;
                if (_scatterMode) { _sculptMode = false; _paintMode = false; if (_newPathMode) CancelNewPath(); }
                GD.Print($"[scatter] mode={_scatterMode} armed={_placePath != null} count={_scatterCount} r={_scatterRadius} scale=[{_scatterMinScale},{_scatterMaxScale}]");
            }
            else if (KB("path.preview", k)) { if (_selPath != null || _roadPreviewOn) DebugRoadPreview(); else GD.Print("[road] select a path first"); }   // road/river segment preview for the selected path
            else if (KB("view.timeweather", k)) ToggleTimeWeatherPanel();  // "{" = toggle Time/Weather panel (Godot 4 keycodes are unshifted: Shift+[ arrives as Bracketleft, so match the typed character)
            else if (KB("view.ioconn", k)) ToggleIOConnections(!_ioConnectionsVisible); // "}" = toggle IO connection lines
            else if (KB("ent.vending", k)) ToggleVendingPanel();   // Tools ▸ Entities (Menus.cs)
            else if (KB("ent.npc", k)) ToggleNpcPlaceMode();
            else if (KB("ent.vehicle", k) && !_captured) ToggleVehiclePlaceMode();
            else if (KB("ent.io", k) && !_captured) ToggleIoPlaceMode();
            else if (KB("ent.cycletype", k)) { if (_ioMode) { _ioType = (_ioType + 1) % IoTypeNames.Length; RefreshIOPanel(); GD.Print($"[io] type={IoTypeNames[_ioType]}"); } else if (_vehicleMode) { _vehicleType = (_vehicleType + 1) % VehicleTypeNames.Length; RefreshVehiclePanel(); GD.Print($"[vehicle] type={VehicleTypeNames[_vehicleType]}"); } else { _npcType = (_npcType + 1) % NpcTypeNames.Length; RefreshNpcPanel(); GD.Print($"[npc] type={NpcTypeNames[_npcType]}"); } }
            else if (KB("tool.fill", k))
            {
                _fillMode = !_fillMode; _fillPending = false;
                if (_fillMode) { _sculptMode = false; _paintMode = false; _scatterMode = false; if (_newPathMode) CancelNewPath(); }
                GD.Print($"[fill] mode={_fillMode} algo={FillAlgoNames[_fillAlgo]} armed={_placePath != null} spacing={_fillSpacing} dither={_fillDither:F2} density={_fillDensity:F0} h=[{_fillMinH},{_fillMaxH}] slope<={_fillMaxSlope}");
            }
            else if (KB("view.hierarchy", k)) { if (_hier != null) { _hier.Visible = !_hier.Visible; if (_hier.Visible) RefreshHierarchy(_hierSearch.Text); } }
            else if (KB("edit.selecttype", k)) SelectAllOfType();   // select every instance of the selected prefab's type
            else if (_newPathMode && KB("path.finish", k)) FinishNewPath();   // Enter = finish the new path
            else if (KB("view.pickcycle", k)) CyclePick();
            else if (KB("time.progress", k)) { _progressTime = !_progressTime; GD.Print($"[time] progress={_progressTime} rate=0.06 h/s"); }   // bridge: "CapsLock"
            else if (KB("edit.escape", k)) { HidePickList(); if (_customMode) { _customMode = false; } else if (_newPathMode) CancelNewPath(); else if (_selPath != null) DeselectPath(); else if (_placePath != null) CancelPlace(); else { Select(null); _dragging = false; } SetSelectMode(); }
            else if (KB("edit.savecustom", k)) InsertCustomPrefab();   // save selection -> .prefab -> place group (empty sel = headless round-trip)
            else if (KB("view.keys", k)) DebugKeys();   // key-bindings reference panel (Help > Controls)
            else if (KB("tool.brush", k)) ToggleBrushMode();   // prefab brush mode (stamp armed-prefab list along drag)
            else if (KB("tool.autotex", k)) ToggleAutoTexMode();   // auto-texture brush (paint height/slope model under cursor)
            else if (KB("tool.wire", k)) ToggleWireMode();   // Wire / Stretch (two-click wire_prefab spanner)
            else if (KB("view.merge", k)) { _mergePanel.Visible = !_mergePanel.Visible; GD.Print($"[merge] panel {(_mergePanel.Visible ? "on" : "off")}"); }   // ')' toggle merge panel
            else if (KB("view.dataio", k)) { if (_dataIoPanel != null) { _dataIoPanel.Visible = !_dataIoPanel.Visible; GD.Print($"[dataio] panel {(_dataIoPanel.Visible ? "on" : "off")}"); } }   // '!' toggle terrain data IO panel
            else if (_customMode && KB("custom.rotate", k)) { _customYaw += Mathf.DegToRad(k.ShiftPressed ? -15f : 15f); _status.Text = $"Custom group rotation {Mathf.RadToDeg(_customYaw):F0}° — R / Shift+R"; GD.Print($"[custom] group yaw {Mathf.RadToDeg(_customYaw):F0}°"); }
            else if (KB("edit.rotate", k)) { if (_placePath != null) RotatePlaceGhost(k.ShiftPressed ? -45f : 45f); else RotateSelected(k.ShiftPressed ? -45f : 45f); }
            else if (KB("edit.duplicate", k) && !_captured) OnMenuEdit(7);   // Ctrl+D duplicates (ui46; plain D is fly right)
            else if (KB("tool.fillalgo", k) && !_captured) { _fillAlgo = (_fillAlgo + 1) % FillAlgoNames.Length; GD.Print($"[fill] algo={FillAlgoNames[_fillAlgo]}"); }   // A cycles fill algo when not flying
            else if (KB("tool.brushrot", k) && !_captured) { _brushRotation = (_brushRotation + 15f) % 360f; foreach (var r in new Godot.Range[] { _ttRot, _ttRotBox, _tpRot, _tpRotBox }) r?.SetValueNoSignal(_brushRotation); GD.Print($"[brush] rot={_brushRotation:F0}"); }   // W rotates brush when not flying
            else if (KB("view.library", k)) { if (_browser != null) { _browser.Visible = !_browser.Visible; if (!_browser.Visible) LibIconTrimAll(); else if (_libView == 2) LibIconVisibleRefresh(); } }
            else if (KB("tool.sculpt", k)) { _sculptMode = !_sculptMode; _sculpting = false; if (_sculptMode) { _paintMode = false; _painting = false; } GD.Print($"[sculpt] mode={_sculptMode} radius={_sculptRadius:F0}m strength={_sculptStrength:F0}"); }
            else if (KB("edit.ungroup", k)) UngroupSelection(); else if (KB("edit.group", k)) GroupSelection();   // Ctrl+G group / Ctrl+Shift+G ungroup (before plain-G paint toggle)
            else if (KB("edit.drop", k)) DropSelectionToGround();   // Shift+G drop selection to ground (before plain-G paint toggle)
            else if (KB("tool.paint", k)) { _paintMode = !_paintMode; _painting = false; if (_paintMode) { _sculptMode = false; _sculpting = false; } GD.Print($"[paint] mode={_paintMode} layer={PaintLayerTypeNames[_paintLayerType]}/{PaintChannelLabel()} radius={_paintRadius:F0}m opacity={_paintOpacity:F2}"); }
            else if (KB("edit.paste", k)) BigOp("Pasting prefabs", _clipGroup.Count, () => PasteClipboard());   // Ctrl+V paste clipboard prefab at cursor
            else if (KB("view.paths", k)) { if (_pathsRoot != null) { _pathsVisible = !_pathsVisible; _pathsRoot.Visible = _pathsVisible; GD.Print($"[paths] visible={_pathsVisible} count={_pathCount}"); } }
            else if (KB("edit.nudge.n", k)) NudgeSelected(new Vector3(0, 0, -_nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f)));
            else if (KB("edit.nudge.s", k)) NudgeSelected(new Vector3(0, 0, _nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f)));
            else if (KB("edit.nudge.w", k)) NudgeSelected(new Vector3(-_nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f), 0, 0));
            else if (KB("edit.nudge.e", k)) NudgeSelected(new Vector3(_nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f), 0, 0));
            else if (KB("edit.nudge.up", k)) NudgeSelected(new Vector3(0, _nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f), 0));
            else if (KB("edit.nudge.down", k)) NudgeSelected(new Vector3(0, -_nudgeStep * (Input.IsKeyPressed(Key.Shift) ? 10f : 1f), 0));
            else if (KB("edit.copy", k)) CopySelected();   // Ctrl+C copy selected prefab
            else if (KB("edit.cut", k)) CutSelected();   // Ctrl+X cut selected prefab to clipboard (before plain-X inspect)
            else if (KB("cam.focus", k)) FocusSelected();
            else if (_paintMode && KBPaintCh(k) is int pch) { _paintLayer = System.Math.Min(pch, PaintChannelCount(_paintLayerType) - 1); SyncTerrainPanels(); GD.Print($"[paint] layer={PaintLayerTypeNames[_paintLayerType]}/{PaintChannelLabel()}"); }
            else if (KB("time.earlier", k)) { _timeOfDay -= 0.5f; ApplyTimeOfDay(); GD.Print($"[time] {_timeOfDay:F1}h weather={WeatherNames[_weather]}"); }
            else if (KB("time.later", k)) { _timeOfDay += 0.5f; ApplyTimeOfDay(); GD.Print($"[time] {_timeOfDay:F1}h weather={WeatherNames[_weather]}"); }
            else if (KB("time.weather", k)) { _weather = (_weather + 1) % WeatherNames.Length; ApplyTimeOfDay(); GD.Print($"[weather] {WeatherNames[_weather]} time={_timeOfDay:F1}h"); }
            else if (KB("time.night", k) || (_newPathMode && KB("path.type", k)))
            {
                if (_newPathMode && KB("path.type", k))
                {
                    _newPathTypeIx = (_newPathTypeIx + 1) % NewPathTypes.Length;
                    _newPathType = NewPathTypes[_newPathTypeIx];
                    UpdateDraftMesh();
                    GD.Print($"[newpath] type={_newPathType}");
                }
                else { _timeOfDay = 22f; ApplyTimeOfDay(); GD.Print($"[time] night {_timeOfDay:F1}h"); }
            }
            else if (KB("time.golden", k)) { _timeOfDay = 18.5f; ApplyTimeOfDay(); GD.Print($"[time] golden {_timeOfDay:F1}h"); }
            else if (KB("time.noon", k)) { _timeOfDay = 12f; ApplyTimeOfDay(); GD.Print($"[time] noon {_timeOfDay:F1}h"); }
            else if (KB("brush.smaller", k)) BrushResizeKey(0.8f);    // TerrainBrushSize.cs: size in texels, 1…5000, panels follow
            else if (KB("brush.larger", k)) BrushResizeKey(1.25f);
            else if (KB("brush.fainter", k)) BrushOpacityKey(-1);   // TerrainBrushSize.cs: opacity in steps of 5 %
            else if (KB("brush.stronger", k)) BrushOpacityKey(1);
        }
        else if (_captured && e is InputEventMouseMotion mm)
        {
            _yaw -= mm.Relative.X * 0.0025f;
            _pitch -= mm.Relative.Y * 0.0025f;
            _pitch = (float)System.Math.Clamp(_pitch, -CamPitchMax, CamPitchMax);
        }
        else if (e is InputEventMouseButton wb && wb.Pressed &&
                 (wb.ButtonIndex == MouseButton.WheelUp || wb.ButtonIndex == MouseButton.WheelDown))
        {
            _moveSpeed *= wb.ButtonIndex == MouseButton.WheelUp ? 1.25f : 0.8f;
            _moveSpeed = (float)System.Math.Clamp(_moveSpeed, 2f, 2000f);
        }
    }

}
