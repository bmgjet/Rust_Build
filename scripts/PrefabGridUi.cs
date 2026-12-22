using Godot;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab Test Grid with the progress window (Tools ▸ Prefabs ▸ Prefab Test Grid): models of each chunk of 48 prefabs are
// read and decoded on the load threads first (LoadWarm.cs), then placed on the main thread a few per frame — the camera
// keeps flying, Cancel/Esc removes what was placed. DebugPrefabGrid (verifiers) runs the same code synchronously.
public partial class Main
{
    const int GridChunk = 48;

    async Task<string> PrefabGridRun(string filter, int max, bool ui)
    {
        if (world == null || _allPaths == null) return "no map";
        var paths = _allPaths.Where(p => string.IsNullOrEmpty(filter) || p.Contains(filter, System.StringComparison.OrdinalIgnoreCase)).Take(max > 0 ? max : int.MaxValue).ToList();
        float half = _heightSize * 0.5f, margin = 40f, gap = 4f, x = -half + margin, z = -half + margin, rowDepth = 0f;
        var ops = new List<IUndoable>();
        var made = new List<Inst>();
        int placed = 0, empty = 0, failed = 0, done = 0;
        bool full = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Busy b = ui ? BusyBegin($"Placing prefab test grid ({paths.Count} prefabs)", true) : null;
        try
        {
            if (ui) await BusyFrames(2);
            for (int c0 = 0; c0 < paths.Count && !full && !(b?.Cancelled ?? false); c0 += GridChunk)
            {
                var chunk = paths.GetRange(c0, System.Math.Min(GridChunk, paths.Count - c0));
                if (ui && chunk.Count > 1 && !FerriteReady) await GridWarmAsync(b, chunk, c0, paths.Count);   // LoadWarm.cs: Unity bundle worker warm (ferrite decodes on its own workers)
                foreach (var path in chunk)
                {
                    if (b?.Cancelled ?? false) break;
                    done++;
                    Node3D node;
                    if (FerriteReady) node = BuildInstanceFerriteXf(path, GTransform.Identity);   // FerriteAssets.cs
                    else
                    {
                        var go = bundles.ResolveGameObject(path);
                        node = go != null ? PlacePrefabXf(go, path, GTransform.Identity) : null;
                    }
                    if (node == null) { failed++; continue; }
                    var bb = LocalBounds(node);
                    float w = System.Math.Clamp(bb.Size.X, 2f, 600f), d = System.Math.Clamp(bb.Size.Z, 2f, 600f);
                    if (x + w > half - margin) { x = -half + margin; z += rowDepth + gap; rowDepth = 0f; }
                    if (z + d > half - margin) { node.QueueFree(); GD.Print($"[grid] map full after {placed}"); full = true; break; }
                    float cx = x - bb.Position.X, cz = z - bb.Position.Z;
                    node.Transform = new GTransform(Basis.Identity, new Vector3(cx, SampleTerrain(cx, cz), cz));
                    world.AddChild(node);
                    uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
                    var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
                    instances.Add(ins); _newPlacements.Add(path); made.Add(ins);
                    ops.Add(new PlaceOp(this, ins, world));
                    if (CountMeshes(node) == 0) empty++;
                    x += w + gap; rowDepth = System.Math.Max(rowDepth, d);
                    placed++;
                    if (ui)
                    {
                        BusyReport(b, done / (float)paths.Count, $"{done} / {paths.Count}   {System.IO.Path.GetFileNameWithoutExtension(path)}");
                        await BusyYield(b);
                    }
                }
            }
            if (b?.Cancelled ?? false)
            {
                foreach (var ins in made)
                {
                    instances.Remove(ins); _newPlacements.Remove(ins.NewPath);
                    if (GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); }
                }
                string rc = $"[grid] cancelled after {placed} of {paths.Count} — nothing placed";
                GD.Print(rc);
                return rc;
            }
            if (ops.Count > 0) Push(new CompositeOp($"prefab test grid ({ops.Count})", ops));
        }
        finally { if (ui) { PerfWarmDone(); BusyEnd(b); } }
        string r = $"[grid] placed={placed} labelOnly={empty} unresolved={failed} of {paths.Count}" + (ui ? $" in {sw.ElapsedMilliseconds} ms" : "");
        GD.Print(r);
        return r;
    }

    // Meshes / textures of a chunk parsed and decoded on the load threads (same as map loading); GetArrayMesh and
    // BuildTexture take the results.
    async Task GridWarmAsync(Busy b, List<string> chunk, int before, int total)
    {
        int threads = PerfThreads();
        if (threads <= 1) return;
        var roots = new List<GameObject>();
        foreach (var p in chunk) { var go = bundles.ResolveGameObject(p); if (go != null) roots.Add(go); }
        int n = 0;
        bool lod = PerfLodBuild;
        var opts = new ParallelOptions { MaxDegreeOfParallelism = threads };
        bundles.Manager.BeginConcurrent();
        try
        {
            var task = Task.Run(() => Parallel.ForEach(Partitioner.Create(roots, EnumerablePartitionerOptions.NoBuffering), opts, root =>
            {
                try { PerfWarmPrefab(root, lod); } catch { }
                Interlocked.Increment(ref n);
            }));
            while (!task.IsCompleted)
            {
                BusyReport(b, before / (float)total, $"reading models {before + n} / {total} on {threads} threads");
                await BusyFrames(1);
            }
            await task;
        }
        finally { bundles.Manager.EndConcurrent(); }
    }

    async Task PrefabGridUiAsync(string filter)
    {
        var r = await PrefabGridRun(filter, 0, true);
        var done = new AcceptDialog { Title = "Prefab Test Grid", DialogText = r.Replace("[grid] ", "") };
        done.Confirmed += done.QueueFree; done.Canceled += done.QueueFree;
        AddChild(done); done.PopupCentered();
    }

    async Task DbgGridUi(string filter, int max) { try { _dbgAsync = "ok " + await PrefabGridRun(filter, max, true); } catch (System.Exception e) { _dbgAsync = "fail: " + e; } }
}
