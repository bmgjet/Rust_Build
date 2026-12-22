using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;
using ASM = AssetStudio.Mesh;

namespace RustBuild;

// Play mode, batch 22:
//  • E opens only the game's Door entities: the name fallback (any node called *door* / *gate* / *hatch* / *shutter*)
//    swung static props such as garage_door_large_a (a plain wall panel at monuments). It now needs a Door script on the
//    node or one of its parents (tagged with the other sim entities in SimTagGo, so placement templates keep it).
//  • Barricades (door_barricade_* entities, spawned at monument doors) and MonumentBlocker entities (military tunnel,
//    missile silo: barrels, lockers, terminals… blocking a passage) can be broken with the held tool (LMB): startHealth from
//    the entity, MonumentBlocker swaps its StagedDestructionEntityInfo stage meshes as it loses health (FindBestStage).
//    Broken ones are hidden and stop blocking; everything comes back when play mode ends.
//  • Rope ladders (rope_ladder material) kept stale _WireThickness/_Drop values from an older shader, so they were drawn
//    with the wire shader: squashed to 4 cm and sagging. Wire parameters are taken only from materials that are not of
//    a standard/foliage kind.
public partial class Main
{
    const int SimKDoorEnt = 40, SimKBarricade = 41, SimKBlocker = 42;
    static int PlayModeDoorsBarricadesKind(string cls) => cls switch { "Door" => SimKDoorEnt, "Barricade" => SimKBarricade, "MonumentBlocker" => SimKBlocker, _ => 0 };

    // ---------------------------------------------------------------- doors
    readonly HashSet<Node3D> _doorEntHosts = new();
    int _doorEntStamp = -1;
    bool InDoorEntity(Node n)
    {
        if (_doorEntStamp != _simTagged.Count)
        {
            _doorEntStamp = _simTagged.Count; _doorEntHosts.Clear();
            foreach (var t in _simTagged) if (t.Kind == SimKDoorEnt && GodotObject.IsInstanceValid(t.Host)) _doorEntHosts.Add(t.Host);
        }
        for (Node q = n; q != null && q != world; q = q.GetParent()) if (q is Node3D q3 && _doorEntHosts.Contains(q3)) return true;
        return false;
    }

    // ---------------------------------------------------------------- rope ladders
    // Unity keeps the saved properties of a material's earlier shader: a real Custom/Wire material ("cable") holds only
    // the wire floats, rope_ladder (wind foliage shader) also _Cutoff, _Mode, _Glossiness …
    static bool StaleWireProps(AssetStudio.Material um)
    {
        var f = um?.m_SavedProperties?.m_Floats;
        if (f == null) return false;
        foreach (var kv in f) if (kv.Key is "_Cutoff" or "_Mode" or "_Glossiness" or "_OpacityMaskClip") return true;
        return false;
    }

    // ---------------------------------------------------------------- breakable barricades
    sealed class Breakable
    {
        public Node3D Host; public SimTagged Tag; public string Name; public float Max, Hp;
        public List<(float health, ASM mesh)> Stages; public int Stage; public Godot.Mesh OrigMesh; public bool Broken;
    }
    readonly Dictionary<Node3D, Breakable> _breakables = new();
    readonly List<Breakable> _brokenOrHit = new();

    Breakable BreakableAt(Node from)
    {
        for (Node q = from; q != null && q != world; q = q.GetParent())
        {
            if (q is not Node3D q3) continue;
            if (_breakables.TryGetValue(q3, out var b)) return b.Broken ? null : b;
            var t = _simTagged.FirstOrDefault(s => s.Host == q3 && (s.Kind == SimKBarricade || s.Kind == SimKBlocker));
            if (t == null) continue;
            b = BreakableMake(t);
            if (b == null) continue;
            _breakables[q3] = b;
            return b;
        }
        return null;
    }

    Breakable BreakableMake(SimTagged t)
    {
        string nm = (t.Go?.m_Name ?? t.Host.Name.ToString()).ToLowerInvariant();
        if (t.Kind == SimKBarricade && !nm.Contains("barricade")) return null;   // spikes_static is a Barricade too (hurts, is not broken open)
        float max = 50f;
        try { max = Mathf.Max(1f, IOF(t.Mb.ToType(), "startHealth", t.Kind == SimKBlocker ? 350f : 50f)); } catch { }
        var b = new Breakable { Host = t.Host, Tag = t, Max = max, Hp = max, Name = BreakableName(nm, t.Kind) };
        if (t.Kind == SimKBlocker)
        {
            b.Stages = new();
            try
            {
                var info = PiRootMb(t.Go, c => c == "StagedDestructionEntityInfo", out var sf);
                if (info?["Stages"] is System.Collections.IList st)
                    foreach (System.Collections.IDictionary s in st)
                    {
                        ASM mesh = null;
                        if (s["VisualLods"] is System.Collections.IList lods && lods.Count > 0 && lods[0] is System.Collections.IDictionary l0 && l0["Mesh"] is System.Collections.IDictionary pp)
                            new PPtr<ASM>(Convert.ToInt32(pp["m_FileID"]), Convert.ToInt64(pp["m_PathID"]), sf).TryGet(out mesh);
                        b.Stages.Add((IOF(s, "Health", 0f), mesh));
                    }
            }
            catch (Exception e) { GD.Print($"[playmode] stages of {nm}: {e.Message}"); }
        }
        return b;
    }

    static string BreakableName(string nm, int kind)
    {
        if (kind == SimKBarricade) return "Door Barricade";
        nm = System.IO.Path.GetFileName(nm.Replace(".prefab", "")).Replace("monumentblocker_", "").Replace(".entity", "");
        int sp = nm.IndexOfAny(new[] { '_', ' ', '(' }); if (sp > 0) nm = nm[..sp];
        return "Blocked passage (" + nm + ")";
    }

    const float BlockerHits = 4f;
    static float BreakToolDamage(int tool) => tool switch { ToolRock => 10f, ToolHatchet => 16f, ToolPickaxe => 18f, ToolTorch => 6f, _ => 0f };

    // the breakable under the crosshair: the collider hit, else (colliders not streamed yet) the closest mesh box on the ray
    Breakable BreakTarget(float reach, out Vector3 at)
    {
        at = default;
        if (_player == null || _breakTagCount() == 0) return null;
        PiRay(out var from, out var dir);
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * reach, 0xFFFFFFFF);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        float wall = reach;
        if (hit.Count > 0)
        {
            at = (Vector3)hit["position"]; wall = at.DistanceTo(from);
            if (hit["collider"].AsGodotObject() is Node col && col.HasMeta("hostPath") && BreakableAt(GetNodeOrNull<Node3D>(col.GetMeta("hostPath").AsNodePath())) is Breakable bh) return bh;
        }
        Breakable best = null; float bd = wall + 0.1f;
        foreach (var t in _simTagged)
        {
            if (t.Kind != SimKBarricade && t.Kind != SimKBlocker || !GodotObject.IsInstanceValid(t.Host) || !t.Host.IsInsideTree() || !t.Host.IsVisibleInTree()) continue;   // deleted prefabs are kept for undo outside the tree
            if (t.Host.GlobalPosition.DistanceTo(from) > reach + 8f) continue;
            foreach (var mi in t.Host.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(t.Host as MeshInstance3D))
            {
                if (mi == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
                var inv = mi.GlobalTransform.AffineInverse();
                var lf = inv * from; var ld = (inv.Basis * dir);
                var box = mi.GetAabb();
                if (!RayBox(box, lf, ld, out float tl)) continue;
                var w = mi.GlobalTransform * (lf + ld * tl); float d = w.DistanceTo(from);
                if (d < bd && (BreakableAt(t.Host) is Breakable b)) { bd = d; best = b; at = w; }
            }
        }
        return best;
    }
    static bool RayBox(Godot.Aabb b, Vector3 o, Vector3 d, out float t)
    {
        float t0 = 0f, t1 = float.MaxValue; t = 0f;
        for (int a = 0; a < 3; a++)
        {
            float lo = b.Position[a], hi = b.End[a];
            if (Mathf.Abs(d[a]) < 1e-8f) { if (o[a] < lo || o[a] > hi) return false; continue; }
            float u = (lo - o[a]) / d[a], v = (hi - o[a]) / d[a];
            if (u > v) (u, v) = (v, u);
            t0 = Mathf.Max(t0, u); t1 = Mathf.Min(t1, v);
            if (t0 > t1) return false;
        }
        t = t0; return true;
    }
    int _breakTagCount() { int n = 0; foreach (var t in _simTagged) if (t.Kind == SimKBarricade || t.Kind == SimKBlocker) { n++; break; } return n; }

    // PiAttack hook: true when a barricade / blocker took the swing.
    bool BreakAttack(int tool)
    {
        var b = BreakTarget(2.6f, out var at);
        if (b == null) return false;
        PiToast(BreakHit(b, tool, at));
        return true;
    }

    string BreakHit(Breakable b, int tool, Vector3 at)
    {
        float dmg = BreakToolDamage(tool);
        if (dmg <= 0f) return $"{b.Name}: hit it with a rock, hatchet, pickaxe or torch";
        if (b.Tag.Kind == SimKBlocker) dmg = b.Max / BlockerHits * 1.0001f;   // misc23: blocked passages break in 4 hits with any tool
        if (!_brokenOrHit.Contains(b)) _brokenOrHit.Add(b);
        b.Hp -= dmg;
        bool wood = b.Tag.Kind == SimKBarricade;
        PsChips(at, wood ? new Color(0.45f, 0.33f, 0.2f) : new Color(0.4f, 0.4f, 0.42f), 4);
        if (b.Hp > 0f)
        {
            BreakStage(b);
            return $"{b.Name} {Mathf.CeilToInt(b.Hp / b.Max * 100f)}%";
        }
        b.Broken = true;
        var c = b.Host.GlobalPosition;
        foreach (var mi in b.Host.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(b.Host as MeshInstance3D))
            if (mi != null) { c = mi.GlobalTransform * mi.GetAabb().GetCenter(); break; }
        b.Host.Visible = false;
        _blockedHosts.Add(b.Host); PlayEnforceBlockers();
        PsChips(c, wood ? new Color(0.45f, 0.33f, 0.2f) : new Color(0.4f, 0.4f, 0.42f), 16);
        GD.Print($"[playmode] broke {b.Name} at {c}");
        return $"{b.Name} destroyed — the way is open";
    }

    // StagedResourceEntity.FindBestStage: first stage whose Health fraction the entity still has, else the last
    void BreakStage(Breakable b)
    {
        if (b.Stages == null || b.Stages.Count == 0 || b.Host is not MeshInstance3D mi) return;
        float f = b.Hp / b.Max; int s = b.Stages.Count - 1;
        for (int i = 0; i < b.Stages.Count; i++) if (f >= b.Stages[i].health) { s = i; break; }
        if (s == b.Stage || b.Stages[s].mesh == null) return;
        b.OrigMesh ??= mi.Mesh;
        var am = GetArrayMesh(b.Stages[s].mesh);
        if (am == null) return;
        var mats = Enumerable.Range(0, mi.Mesh.GetSurfaceCount()).Select(i => mi.GetActiveMaterial(i)).ToArray();
        mi.Mesh = am;
        for (int i = 0; i < am.GetSurfaceCount(); i++) mi.SetSurfaceOverrideMaterial(i, mats.Length == 0 ? null : mats[Math.Min(i, mats.Length - 1)]);
        b.Stage = s;
    }

    // hover hook: shown when the generic target finder found nothing
    string BreakHover()
    {
        var b = BreakTarget(3.5f, out _);
        return b == null ? "" : $"{b.Name}  {Mathf.CeilToInt(b.Hp / b.Max * 100f)}%\n[LMB break]";
    }

    // ---------------------------------------------------------------- crab / jellyfish swarms
    // crabs.prefab / jellyfish.prefab carry only an inactive debug cube: the game's client draws the swarm from the
    // CrabSwarm / JellyfishSwarm component (crabTypes / jellyfishTypes: mesh, material, maxCount, swarmRadius, scale range;
    // jellyfish keep floorMargin above the sea bed). Server Spawns showed them as orange "unknown" marker capsules.
    sealed class SwarmLook { public ArrayMesh Mesh; public Godot.Material Mat; public List<Transform3D> Xf = new(); }
    readonly Dictionary<(SerializedFile, long), SwarmLook> _swarmCache = new();

    SwarmLook SwarmFor(GameObject go)
    {
        if (go == null) return null;
        var key = (go.assetsFile, go.m_PathID);
        if (_swarmCache.TryGetValue(key, out var sw)) return sw;
        _swarmCache[key] = null;
        try
        {
            bool jelly = false;
            var t = PiRootMb(go, c => c == "CrabSwarm", out var sf);
            if (t == null) { t = PiRootMb(go, c => c == "JellyfishSwarm", out sf); jelly = t != null; }
            if (t?[jelly ? "jellyfishTypes" : "crabTypes"] is not System.Collections.IList types || types.Count == 0 || types[0] is not System.Collections.IDictionary ty) return null;
            if (ty["mesh"] is not System.Collections.IDictionary mp) return null;
            // Ferrite (FerriteShim.cs): the reference names a cooked RenderMesh
            var am = FShimMesh(sf, Convert.ToInt64(mp["m_PathID"]));
            if (am == null && new PPtr<ASM>(Convert.ToInt32(mp["m_FileID"]), Convert.ToInt64(mp["m_PathID"]), sf).TryGet(out var mesh)) am = GetArrayMesh(mesh);
            if (am == null || am.GetSurfaceCount() == 0) return null;
            Godot.Material mat = null;
            if (ty["material"] is System.Collections.IDictionary tp) mat = GetMaterial(new PPtr<AssetStudio.Material>(Convert.ToInt32(tp["m_FileID"]), Convert.ToInt64(tp["m_PathID"]), sf));
            int count = Math.Clamp((int)IOF(ty, "maxCount", 10f), 1, 40);
            float rad = Mathf.Clamp(IOF(ty, "swarmRadius", 6f), 1f, 30f), s0 = IOF(ty, "minScale", 1f), s1 = IOF(ty, "maxScale", 1f);
            float floor = IOF(ty, "floorMargin", 1f);
            sw = new SwarmLook { Mesh = am, Mat = mat };
            var rng = new Random((int)(go.m_PathID & 0x7fffffff));
            for (int i = 0; i < count; i++)
            {
                // the game's swarm members keep close to the swarm centre (followTightness); half the radius looks like it
                float a = (float)rng.NextDouble() * Mathf.Tau, r = rad * 0.5f * Mathf.Sqrt((float)rng.NextDouble());
                float s = Mathf.Lerp(s0, s1, (float)rng.NextDouble());
                float y = jelly ? floor + (float)rng.NextDouble() * 1.5f : 0f;
                var b = new Basis(Vector3.Up, (float)rng.NextDouble() * Mathf.Tau).Scaled(Vector3.One * s);
                sw.Xf.Add(new Transform3D(b, new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r)));
            }
            _swarmCache[key] = sw;
        }
        catch (Exception e) { GD.Print($"[playmode] swarm {go.m_Name}: {e.Message}"); }
        return sw;
    }

    // ServerSpawns SpHarvest hook: the swarm as template parts
    void SpSwarmInto(string path, SpTpl tpl)
    {
        var sw = SwarmFor(ResolveDataGo(path));
        if (sw == null) return;
        var mats = new Godot.Material[sw.Mesh.GetSurfaceCount()];
        for (int i = 0; i < mats.Length; i++) mats[i] = sw.Mat ?? sw.Mesh.SurfaceGetMaterial(i) ?? debugMat;
        foreach (var xf in sw.Xf)
        {
            var raw = new SpRaw { Am = sw.Mesh, Mats = mats, Xf = xf, Level = -1, Shadow = true };
            var mr = SpMeshRid(raw);
            for (int r = 0; r < 3; r++) tpl.Lod[r].Add(new SpPart { Mesh = mr.mesh, Override = mr.over, Local = xf, Shadow = true, Verts = sw.Mesh.SurfaceGetArrayLen(0) });
        }
    }

    // AddVisualProxy hook: a placed crabs / jellyfish prefab draws its swarm (selectable like any prefab)
    bool AddSwarmProxy(Node3D root, GameObject go)
    {
        var sw = SwarmFor(go);
        if (sw == null) return false;
        var holder = new Node3D { Name = "Swarm" };
        root.AddChild(holder);
        int k = 0;
        foreach (var xf in sw.Xf) holder.AddChild(new MeshInstance3D { Name = "member" + k++, Mesh = sw.Mesh, MaterialOverride = sw.Mat, Transform = xf });
        return true;
    }



    // PlayItemsExit hook: everything back as it was
    void BreakExit()
    {
        foreach (var b in _brokenOrHit)
        {
            if (!GodotObject.IsInstanceValid(b.Host)) continue;
            if (b.Broken) { b.Host.Visible = true; _blockedHosts.Remove(b.Host); }
            if (b.OrigMesh != null && b.Host is MeshInstance3D mi)
            {
                var mats = Enumerable.Range(0, mi.Mesh.GetSurfaceCount()).Select(i => mi.GetActiveMaterial(i)).ToArray();
                mi.Mesh = b.OrigMesh;
                for (int i = 0; i < b.OrigMesh.GetSurfaceCount(); i++) mi.SetSurfaceOverrideMaterial(i, mats.Length == 0 ? null : mats[Math.Min(i, mats.Length - 1)]);
            }
        }
        _brokenOrHit.Clear(); _breakables.Clear();
    }
}
