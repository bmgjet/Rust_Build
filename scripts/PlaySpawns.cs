using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Play mode on the Server Spawns layer: spawned trees / ores / barrels / crates / collectables get their prefab's real
// colliders near the player (so they block and can be aimed at) and react to the held item: trees fall and leave a
// stump, ores and logs are gathered away, barrels break into gibs and drop their loot, crates open, collectables are
// picked up. Loot is rolled from the container's own LootSpawn tables (LootContainer.FillLoot / LootSpawn.SpawnIntoContainer).
// All of it is view state: gone spawns come back when play mode ends or the layer is cleared/regenerated.
public partial class Main
{
    const int PsOther = 0, PsTree = 1, PsLog = 2, PsOre = 3, PsBarrel = 4, PsCrate = 5, PsCollect = 6, PsJunk = 7, PsBush = 8, PsAnimal = 9, PsVehicle = 10;
    const int ToolHand = 0, ToolRock = 1, ToolHatchet = 2, ToolPickaxe = 3, ToolTorch = 4, ToolFlashlight = 5;
    int[] _psKind;
    readonly Dictionary<int, List<(Transform3D xf, VolSpec s)>> _psCols = new();
    readonly Dictionary<int, float> _psHp = new();
    readonly HashSet<int> _psGone = new();
    readonly Dictionary<int, Node3D> _psBodies = new();
    readonly Dictionary<(Mesh, Vector3), Shape3D> _psMeshShapes = new();
    Vector3 _psBodyAt = new(float.NaN, 0, 0); double _psBodyT;
    sealed class PsFall { public List<(Rid inst, Transform3D local)> Parts = new(); public Transform3D Base; public Vector3 Axis, Pivot; public float T, Dur = 2.2f; }
    readonly List<PsFall> _psFalls = new();
    readonly List<(Node3D node, double until)> _psTemp = new();
    readonly List<MeshInstance3D> _psStumps = new();

    bool SpHiddenInst(int i) => _psGone.Count > 0 && _psGone.Contains(i);   // ServerSpawns.cs: skipped when cells are built

    // Rebuild the cell / far block that draws spawn i (it disappears or comes back).
    void SpInvalidateInst(int i)
    {
        if (_spInst == null || _spSide == 0 || i < 0 || i >= _spInst.Length) return;
        var o = _spInst[i].Xf.Origin; float half = _heightSize * 0.5f;
        int cx = Math.Clamp((int)((o.X + half) / SpCellSize), 0, _spSide - 1), cz = Math.Clamp((int)((o.Z + half) / SpCellSize), 0, _spSide - 1);
        int key = cz * _spSide + cx;
        if (_spBuiltCells.TryGetValue(key, out var b)) { SpFreeBuiltEntry(b); _spBuiltCells.Remove(key); }
        int bSide = (_spSide + SpBlockCells - 1) / SpBlockCells, bk = (cz / SpBlockCells) * bSide + cx / SpBlockCells;
        if (_spBuiltBlocks.TryGetValue(bk, out var bb)) { SpFreeBuiltEntry(bb); _spBuiltBlocks.Remove(bk); }
        _spDirty = true;
    }

    // SpFreeAll hook (clear / regenerate / new map): indices are about to change.
    void PsReset()
    {
        _psGone.Clear(); _psHp.Clear(); _psCols.Clear(); _psKind = null; _psMeshShapes.Clear();
        foreach (var b in _psBodies.Values) if (GodotObject.IsInstanceValid(b)) b.QueueFree();
        _psBodies.Clear(); _psBodyAt = new Vector3(float.NaN, 0, 0);
        _piLootCache.Clear();
    }

    // Leaving play mode: every gathered / broken spawn comes back, temporary visuals go.
    void PsExit()
    {
        var gone = _psGone.ToList(); _psGone.Clear(); _psHp.Clear();
        foreach (int i in gone) SpInvalidateInst(i);
        CoopWorldReapply();   // CoopSpawnSync.cs: in a co-op session what is gone for everybody stays gone
        foreach (var b in _psBodies.Values) if (GodotObject.IsInstanceValid(b)) b.QueueFree();
        _psBodies.Clear(); _psBodyAt = new Vector3(float.NaN, 0, 0);
        foreach (var f in _psFalls) foreach (var p in f.Parts) RenderingServer.FreeRid(p.inst);
        _psFalls.Clear();
        foreach (var (n, _) in _psTemp) if (GodotObject.IsInstanceValid(n)) n.QueueFree();
        _psTemp.Clear();
        foreach (var s in _psStumps) if (GodotObject.IsInstanceValid(s)) s.QueueFree();
        _psStumps.Clear();
    }

    int PsKind(int i)
    {
        if (_spInst == null) return PsOther;
        int p = _spInst[i].Prefab;
        _psKind ??= Enumerable.Repeat(-1, _spPrefabs.Length).ToArray();
        if (_psKind[p] >= 0) return _psKind[p];
        string path = _spPrefabs[p].ToLowerInvariant();
        List<string> cls = new();
        try { cls = RootScriptClasses(ResolveDataGo(_spPrefabs[p]), out _); } catch { }
        int cat = _spInst[i].Cat;
        int k = cls.Contains("TreeEntity") ? PsTree
            : cls.Contains("OreResourceEntity") ? PsOre
            : cls.Contains("CollectibleEntity") ? PsCollect
            : cls.Any(LootClasses.Contains) ? (path.Contains("barrel") ? PsBarrel : PsCrate)
            : cls.Contains("JunkPile") || path.Contains("junkpile") ? PsJunk
            : cat == SpCatTrees ? PsTree : cat == SpCatLogs ? PsLog : cat == SpCatOres ? PsOre : cat == SpCatCollect ? PsCollect : cat == SpCatBushes ? PsBush
            : cat == SpCatAnimals ? PsAnimal : cat == SpCatVehicles ? PsVehicle : cat == SpCatLoot ? PsJunk : PsOther;
        if (k == PsTree && (path.Contains("log") || path.Contains("driftwood"))) k = PsLog;
        if (cat == SpCatLogs && k == PsOther) k = PsLog;
        return _psKind[p] = k;
    }

    static string PsKindName(int k) => k switch { PsTree => "Tree", PsLog => "Log", PsOre => "Ore node", PsBarrel => "Loot barrel", PsCrate => "Loot container", PsCollect => "Collectable", PsJunk => "Junk pile", PsBush => "Bush", PsAnimal => "Animal", PsVehicle => "Vehicle", _ => "Spawn" };

    string PsName(int i) => System.IO.Path.GetFileNameWithoutExtension(_spPrefabs[_spInst[i].Prefab]).Replace('_', ' ').Replace('-', ' ');

    // Prefab-local colliders of a spawn prefab (active GameObjects, like the game).
    List<(Transform3D xf, VolSpec s)> PsColliders(int prefab)
    {
        if (_psCols.TryGetValue(prefab, out var list)) return list;
        list = new();
        var go = ResolveDataGo(_spPrefabs[prefab]);
        var visited = new HashSet<long>();
        void Walk(GameObject g, Transform3D xf, bool root, int depth)
        {
            if (g == null || depth > 24) return;
            g.EnsureLinks();
            var ut = g.m_Transform; if (ut == null || !visited.Add(ut.m_PathID)) return;
            if (!root && !g.m_IsActive) return;
            if (!root) xf = xf * LocalTransform(ut);
            var key = (g.assetsFile, g.m_PathID);
            if (!_colTemplates.TryGetValue(key, out var t)) _colTemplates[key] = t = ReadColliderTemplates(g);
            foreach (var s in t) if (s.Enabled && (s.Kind != 3 || s.ColMesh != null)) list.Add((xf, s));
            foreach (var cr in ut.m_Children)
                if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, xf, false, depth + 1);
        }
        try { Walk(go, Transform3D.Identity, true, 0); } catch (Exception ex) { GD.Print($"[playspawns] colliders {_spPrefabs[prefab]}: {ex.Message}"); }
        _psCols[prefab] = list;
        return list;
    }

    Shape3D PsShape(VolSpec s, Vector3 abs, out Transform3D local)
    {
        local = Transform3D.Identity;
        switch (s.Kind)
        {
            case 0: return new BoxShape3D { Size = (s.Size * abs).Abs() };
            case 1: return new SphereShape3D { Radius = Mathf.Max(0.02f, s.Radius * Mathf.Max(abs.X, Mathf.Max(abs.Y, abs.Z))) };
            case 2:
            {
                float sAxis = s.Dir == 0 ? abs.X : s.Dir == 2 ? abs.Z : abs.Y;
                float sRad = s.Dir == 0 ? Mathf.Max(abs.Y, abs.Z) : s.Dir == 2 ? Mathf.Max(abs.X, abs.Y) : Mathf.Max(abs.X, abs.Z);
                float r = Mathf.Max(0.02f, s.Radius * sRad);
                if (s.Dir == 0) local = new Transform3D(new Basis(Vector3.Back, Mathf.Pi / 2f), Vector3.Zero);
                else if (s.Dir == 2) local = new Transform3D(new Basis(Vector3.Right, Mathf.Pi / 2f), Vector3.Zero);
                return new CapsuleShape3D { Radius = r, Height = Mathf.Max(2f * r, s.Height * sAxis) };
            }
            default:
            {
                Mesh m = s.Mesh;
                if (m == null && s.ColMesh != null && ColMeshOf(s.ColMesh) is { } cm) { m = cm; s.Mesh = m; }
                if (m == null || m.GetSurfaceCount() == 0) return null;
                var key = (m, new Vector3(Mathf.Snapped(abs.X, 0.01f), Mathf.Snapped(abs.Y, 0.01f), Mathf.Snapped(abs.Z, 0.01f)));
                if (_psMeshShapes.TryGetValue(key, out var sh)) return sh;
                var faces = MeshFacesOf(m); if (faces.Length == 0) return null;
                for (int i = 0; i < faces.Length; i++) faces[i] *= key.Item2;
                return _psMeshShapes[key] = new ConcavePolygonShape3D { Data = faces, BackfaceCollision = true };
            }
        }
    }

    StaticBody3D PsNewBody(int i, uint layer)
    {
        var b = new StaticBody3D { Name = "SpawnBody", CollisionLayer = layer, CollisionMask = 0, TopLevel = true };
        b.SetMeta("sp", i);
        return b;
    }

    // Blocking body (player movement layers, layer 1) + aim-only body (layer 2) from the prefab's colliders.
    Node3D PsMakeBodies(int i)
    {
        var inst = _spInst[i]; int kind = PsKind(i);
        var cols = PsColliders(inst.Prefab);
        bool anyPrim = cols.Any(c => c.s.Kind != 3 && !c.s.Trigger);
        var root = new Node3D { Name = "Spawn" + i };
        StaticBody3D block = null, aim = null;
        if (kind == PsAnimal) { root.AddChild(CoopAnimalBody(i)); return root; }   // CoopPlay.cs: animals block and can be hunted
        foreach (var (lx, s) in cols)
        {
            if (s.Trigger && cols.Count > 1) continue;
            var g = inst.Xf * lx;
            var shape = PsShape(s, g.Basis.Scale.Abs(), out var local); if (shape == null) continue;
            bool blocks = !s.Trigger && ((PlayMoveMask >> s.Layer) & 1) != 0 && (s.Kind != 3 || !anyPrim) && kind is not (PsCollect or PsBush or PsAnimal);
            var body = blocks ? (block ??= PsNewBody(i, 1)) : (aim ??= PsNewBody(i, 2));
            body.AddChild(new CollisionShape3D { Shape = shape, Transform = new Transform3D(g.Basis.Orthonormalized(), g * s.Center) * local });
        }
        if (block == null && aim == null)
        {
            aim = PsNewBody(i, 2);
            float r = kind is PsCollect ? 0.45f : kind is PsAnimal ? 0.7f : 0.6f;
            aim.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = r }, Position = inst.Xf.Origin + Vector3.Up * r });
        }
        if (block != null) root.AddChild(block);
        if (aim != null) root.AddChild(aim);
        return root;
    }

    // Spawn bodies within 22 m of the player (cells of the spawn grid), refreshed as the player moves.
    void PsBodiesTick(float dt)
    {
        if (_spInst == null || !_spReady || _spCell == null || !_spShow || _player == null || _playRoot == null)
        {
            if (_psBodies.Count > 0) { foreach (var b in _psBodies.Values) if (GodotObject.IsInstanceValid(b)) b.QueueFree(); _psBodies.Clear(); }
            return;
        }
        if ((_psBodyT -= dt) > 0) return;
        _psBodyT = 0.25;
        var p = _player.GlobalPosition;
        if (!float.IsNaN(_psBodyAt.X) && p.DistanceTo(_psBodyAt) < 2.5f) return;
        _psBodyAt = p;
        const float R = 22f;
        float half = _heightSize * 0.5f;
        int c0 = Math.Clamp((int)((p.X - R + half) / SpCellSize), 0, _spSide - 1), c1 = Math.Clamp((int)((p.X + R + half) / SpCellSize), 0, _spSide - 1);
        int r0 = Math.Clamp((int)((p.Z - R + half) / SpCellSize), 0, _spSide - 1), r1 = Math.Clamp((int)((p.Z + R + half) / SpCellSize), 0, _spSide - 1);
        var want = new HashSet<int>();
        for (int cz = r0; cz <= r1; cz++)
            for (int cx = c0; cx <= c1; cx++)
                foreach (int i in _spCell[cz * _spSide + cx])
                {
                    if (_psGone.Contains(i) || !_spCatOn[_spInst[i].Cat]) continue;
                    var o = _spInst[i].Xf.Origin;
                    if (new Vector2(o.X - p.X, o.Z - p.Z).Length() < R) want.Add(i);
                }
        foreach (var k in _psBodies.Keys.Where(k => !want.Contains(k)).ToList()) { if (GodotObject.IsInstanceValid(_psBodies[k])) _psBodies[k].QueueFree(); _psBodies.Remove(k); }
        foreach (int i in want)
        {
            if (_psBodies.ContainsKey(i)) continue;
            var b = PsMakeBodies(i);
            _playRoot.AddChild(b);
            _psBodies[i] = b;
        }
    }

    void PsRemove(int i)
    {
        _psGone.Add(i);
        if (_psBodies.TryGetValue(i, out var b)) { if (GodotObject.IsInstanceValid(b)) b.QueueFree(); _psBodies.Remove(i); }
        SpInvalidateInst(i);
    }

    // ---- melee (LMB) ----
    static float PsToolDamage(int kind, int tool) => kind switch
    {
        PsTree or PsLog => tool switch { ToolHatchet => 0.1f, ToolRock => 0.04f, ToolPickaxe => 0.05f, ToolTorch => 0.02f, _ => 0f },
        PsOre => tool switch { ToolPickaxe => 0.1f, ToolRock => 0.035f, ToolHatchet => 0.03f, ToolTorch => 0.015f, _ => 0f },
        PsBarrel => tool switch { ToolHand or ToolFlashlight => 0f, ToolRock => 0.25f, ToolTorch => 0.2f, _ => 0.34f },
        _ => 0f,
    };

    string PsHit(int i, int tool, Vector3 at)
    {
        int kind = PsKind(i);
        float dmg = PsToolDamage(kind, tool);
        if (kind is PsCrate or PsJunk) return kind == PsCrate ? "press E to open it" : "a junk pile — nothing to gather";
        if (kind is PsCollect) return "press E to pick it up";
        if (kind is PsAnimal) return CoopAnimalHit(i, tool, at);   // CoopPlay.cs
        if (kind is PsBush or PsVehicle or PsOther) return null;
        if (dmg <= 0f) return kind == PsBarrel ? "barrels need a rock, hatchet, pickaxe or torch" : kind == PsOre ? "you need a pickaxe or a rock" : "you need a hatchet or a rock";
        float hp = _psHp.TryGetValue(i, out var h) ? h : 1f;
        hp -= dmg; _psHp[i] = hp;
        var sc = _spInst[i].Xf.Basis.Scale;
        string path = _spPrefabs[_spInst[i].Prefab].ToLowerInvariant();
        string got = "";
        if (kind is PsTree or PsLog)
        {
            int total = (int)(300f * Mathf.Clamp(sc.Y, 0.5f, 2f) * (kind == PsLog ? 0.5f : 1f));
            got = PiGive("Wood", Mathf.Max(1, (int)(total * dmg)));
            PsChips(at, new Color(0.45f, 0.33f, 0.2f), 4);
        }
        else if (kind == PsOre)
        {
            string item = path.Contains("sulfur") ? "Sulfur Ore" : path.Contains("hqm") ? "High Quality Metal Ore" : path.Contains("metal") ? "Metal Ore" : "Stones";
            int total = item == "Stones" ? 1000 : item == "High Quality Metal Ore" ? 40 : 600;
            got = PiGive(item, Mathf.Max(1, (int)(total * dmg)));
            if (item != "Stones" && item != "High Quality Metal Ore") got += ", " + PiGive("Stones", Mathf.Max(1, (int)(300 * dmg)));
            PsChips(at, item == "Sulfur Ore" ? new Color(0.75f, 0.7f, 0.35f) : new Color(0.5f, 0.5f, 0.5f), 4);
        }
        else PsChips(at, new Color(0.35f, 0.38f, 0.42f), 3);
        if (hp > 0f) return (got.Length > 0 ? got + "  " : "") + $"({PsKindName(kind).ToLowerInvariant()} {Mathf.CeilToInt(hp * 100)}%)";
        switch (kind)
        {
            case PsTree: PsFell(i); return got + " — timber!";
            case PsLog: PsRemove(i); PsChips(_spInst[i].Xf.Origin + Vector3.Up * 0.4f, new Color(0.45f, 0.33f, 0.2f), 10); return got + " — log gathered";
            case PsOre: PsRemove(i); PsChips(_spInst[i].Xf.Origin + Vector3.Up * 0.6f, new Color(0.5f, 0.5f, 0.5f), 14); return got + " — ore node depleted";
            case PsBarrel:
            {
                var xf = _spInst[i].Xf;
                PsRemove(i);
                PsGibs(xf, "assets/bundled/prefabs/fx/entities/loot_barrel/gib.prefab", new Color(0.25f, 0.33f, 0.45f));
                PiDropLoot(xf.Origin, PiSpawnLoot(i));
                return "barrel broken — loot dropped (E to look)";
            }
        }
        return got;
    }

    // Tree falls away from the player (TreeEntity fallOnDied), lies a moment, sinks away; a stump stays.
    void PsFell(int i, Vector3? from = null)
    {
        var inst = _spInst[i];
        float fallDur = 2.2f;
        try { var go = ResolveDataGo(_spPrefabs[inst.Prefab]); foreach (var cp in go.m_Components) if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "TreeEntity" && mb.ToType() is System.Collections.IDictionary t) fallDur = Mathf.Clamp(IOF(t, "fallDuration", 2.2f), 0.8f, 6f); } catch { }
        PsRemove(i);
        var pivot = inst.Xf.Origin;
        var away = pivot - (from ?? _player?.GlobalPosition ?? _cam.GlobalPosition); away.Y = 0;
        if (away.LengthSquared() < 1e-4f) away = Vector3.Forward;
        var f = new PsFall { Base = inst.Xf, Pivot = pivot, Axis = Vector3.Up.Cross(away.Normalized()).Normalized(), Dur = fallDur };
        if (inst.Tpl >= 0 && inst.Tpl < _spTpls.Count && !_spTpls[inst.Tpl].Marker)
        {
            var scen = GetWorld3D().Scenario;
            foreach (var part in _spTpls[inst.Tpl].Lod[0])
            {
                var ri = RenderingServer.InstanceCreate2(part.Mesh, scen);
                if (part.Override.IsValid) RenderingServer.InstanceGeometrySetMaterialOverride(ri, part.Override);
                RenderingServer.InstanceGeometrySetCastShadowsSetting(ri, part.Shadow ? RenderingServer.ShadowCastingSetting.On : RenderingServer.ShadowCastingSetting.Off);
                RenderingServer.InstanceSetTransform(ri, inst.Xf * part.Local);
                f.Parts.Add((ri, part.Local));
            }
            _psFalls.Add(f);
        }
        // stump: trunk radius from the tree's capsule collider
        float r = 0.3f;
        foreach (var (lx, s) in PsColliders(inst.Prefab)) if (s.Kind == 2 && !s.Trigger) { r = Mathf.Clamp(s.Radius * Mathf.Max((inst.Xf * lx).Basis.Scale.X, 0.1f), 0.08f, 1.2f); break; }
        var stump = new MeshInstance3D
        {
            Name = "TreeStump",
            Mesh = new CylinderMesh { TopRadius = r * 0.92f, BottomRadius = r * 1.1f, Height = 0.55f, RadialSegments = 12, Rings = 1 },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.36f, 0.27f, 0.18f), Roughness = 0.95f },
        };
        _playRoot.AddChild(stump);
        stump.GlobalPosition = pivot + Vector3.Up * 0.2f;
        var top = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = r * 0.9f, BottomRadius = r * 0.9f, Height = 0.02f, RadialSegments = 12, Rings = 1 }, MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.78f, 0.66f, 0.45f), Roughness = 0.9f }, Position = new Vector3(0, 0.28f, 0) };
        stump.AddChild(top);
        _psStumps.Add(stump);
        GD.Print($"[playspawns] tree {PsName(i)} felled ({f.Parts.Count} parts, stump r={r:F2})");
    }

    void PsFallTick(float dt)
    {
        for (int k = _psFalls.Count - 1; k >= 0; k--)
        {
            var f = _psFalls[k];
            f.T += dt;
            float ang = Mathf.Min(1f, f.T / f.Dur); ang = ang * ang * (Mathf.Pi / 2f - 0.06f);
            float sink = Mathf.Max(0f, f.T - f.Dur - 2.5f) * 0.9f;
            var rot = new Transform3D(Basis.Identity, f.Pivot + Vector3.Down * sink) * new Transform3D(new Basis(f.Axis, ang), Vector3.Zero) * new Transform3D(Basis.Identity, -f.Pivot);
            foreach (var (ri, local) in f.Parts) RenderingServer.InstanceSetTransform(ri, rot * f.Base * local);
            if (f.T > f.Dur + 4.5f) { foreach (var p in f.Parts) RenderingServer.FreeRid(p.inst); _psFalls.RemoveAt(k); }
        }
        double now = Time.GetTicksMsec() / 1000.0;
        for (int k = _psTemp.Count - 1; k >= 0; k--)
            if (now >= _psTemp[k].until) { if (GodotObject.IsInstanceValid(_psTemp[k].node)) _psTemp[k].node.QueueFree(); _psTemp.RemoveAt(k); }
    }

    // Wood / stone chips at the hit point.
    void PsChips(Vector3 at, Color col, int n)
    {
        if (_playRoot == null) return;
        var root = new Node3D { Name = "Chips" }; _playRoot.AddChild(root);
        var mat = new StandardMaterial3D { AlbedoColor = col, Roughness = 1f };
        var rng = new Random(System.Environment.TickCount);
        for (int k = 0; k < n; k++)
        {
            float s = 0.04f + (float)rng.NextDouble() * 0.06f;
            var rb = new RigidBody3D { Mass = 0.05f, CollisionLayer = 0, CollisionMask = 1 };
            rb.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = Vector3.One * s } });
            rb.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = Vector3.One * s }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            root.AddChild(rb);
            rb.GlobalPosition = at + new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.3f, (float)rng.NextDouble() - 0.5f) * 0.2f;
            rb.LinearVelocity = new Vector3((float)rng.NextDouble() * 2 - 1, 1.5f + (float)rng.NextDouble() * 2f, (float)rng.NextDouble() * 2 - 1) * 1.5f;
            rb.AngularVelocity = new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble()) * 8f;
        }
        _psTemp.Add((root, Time.GetTicksMsec() / 1000.0 + 2.5));
    }

    // Break effect: the game's gib prefab pieces as rigid bodies (fallback: coloured shards).
    void PsGibs(Transform3D at, string gibPath, Color fallback)
    {
        if (_playRoot == null) return;
        var root = new Node3D { Name = "Gibs" }; _playRoot.AddChild(root);
        int pieces = 0;
        var rng = new Random(System.Environment.TickCount);
        try
        {
            var built = gibPath == null ? null : PiBuildModel(gibPath, at);
            {
                if (built != null)
                {
                    root.AddChild(built);
                    built.GlobalTransform = at;
                    foreach (var mi in built.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().ToList())
                    {
                        if (mi.Mesh == null || !mi.IsVisibleInTree() || pieces >= 24) continue;
                        var gx = mi.GlobalTransform; var box = mi.GetAabb();
                        if (box.Size.Length() > 3f) continue;
                        var rb = new RigidBody3D { Mass = 0.5f, CollisionLayer = 0, CollisionMask = 1 };
                        root.AddChild(rb);
                        rb.GlobalTransform = new Transform3D(gx.Basis.Orthonormalized(), gx * box.GetCenter());
                        mi.GetParent().RemoveChild(mi); rb.AddChild(mi);
                        mi.GlobalTransform = gx;
                        rb.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = (box.Size * gx.Basis.Scale.Abs()).Clamp(Vector3.One * 0.03f, Vector3.One * 2f) } });
                        var outward = (rb.GlobalPosition - at.Origin); outward.Y = 0;
                        rb.LinearVelocity = outward.Normalized() * (1.5f + (float)rng.NextDouble() * 2f) + Vector3.Up * (2f + (float)rng.NextDouble() * 2f);
                        rb.AngularVelocity = new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) * 10f;
                        pieces++;
                    }
                    built.QueueFree();
                }
            }
        }
        catch (Exception ex) { GD.Print($"[playspawns] gibs: {ex.Message}"); }
        if (pieces < 4)
        {
            var mat = new StandardMaterial3D { AlbedoColor = fallback, Roughness = 0.7f, Metallic = 0.4f };
            for (int k = 0; k < 9; k++)
            {
                var sz = new Vector3(0.12f + (float)rng.NextDouble() * 0.25f, 0.05f, 0.1f + (float)rng.NextDouble() * 0.2f);
                var rb = new RigidBody3D { Mass = 0.4f, CollisionLayer = 0, CollisionMask = 1 };
                rb.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = sz } });
                rb.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = sz }, MaterialOverride = mat });
                root.AddChild(rb);
                rb.GlobalPosition = at.Origin + new Vector3((float)rng.NextDouble() - 0.5f, 0.3f + (float)rng.NextDouble() * 0.8f, (float)rng.NextDouble() - 0.5f) * 0.6f;
                var o = rb.GlobalPosition - at.Origin; o.Y = 0;
                rb.LinearVelocity = o.Normalized() * 2.5f + Vector3.Up * 3f;
                rb.AngularVelocity = new Vector3(5, 3, 7);
                pieces++;
            }
        }
        _psTemp.Add((root, Time.GetTicksMsec() / 1000.0 + 5.0));
        GD.Print($"[playspawns] gibs: {pieces} pieces");
    }

    // ---- E on a spawn ----
    string PsUse(int i)
    {
        int kind = PsKind(i);
        switch (kind)
        {
            case PsCollect:
            {
                var items = PiCollectibleItems(ResolveDataGo(_spPrefabs[_spInst[i].Prefab]));
                if (items.Count == 0) items.Add((PsName(i), 1));
                PsRemove(i);
                return "picked up " + string.Join(", ", items.Select(it => PiGive(it.name, it.amount)));
            }
            case PsCrate:
            {
                var loot = PiSpawnLoot(i);
                loot.OnEmptied = () => { if (PiDestroyOnEmpty(ResolveDataGo(_spPrefabs[_spInst[i].Prefab]))) PsRemove(i); };
                PiShowLoot(loot);
                return null;
            }
            case PsBarrel: return "break it with a tool (LMB) to get its loot";
            case PsTree: case PsLog: return "chop it with a hatchet or rock (LMB)";
            case PsOre: return "mine it with a pickaxe or rock (LMB)";
            default: return $"{PsKindName(kind)}: {PsName(i)}";
        }
    }

    string PsHover(int i)
    {
        int kind = PsKind(i);
        string hp = _psHp.TryGetValue(i, out var h) ? $"  {Mathf.CeilToInt(h * 100)}%" : "";
        string act = kind switch { PsTree or PsLog => "LMB chop", PsOre => "LMB mine", PsBarrel => "LMB break", PsCrate => "E open", PsCollect => "E pick up", _ => "" };
        return $"{PsName(i)}{hp}{(act.Length > 0 ? $"\n[{act}]" : "")}";
    }
}
