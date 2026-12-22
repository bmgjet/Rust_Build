extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using WGData = wg::RustWorldGen.Data;

namespace RustBuild;

// dc44: memory of Double Check. Its alpha check stamps every monument (and every prefab near unexplained holes) on a clean
// alpha map with the generator's own terrain stamper: hundreds of game-code spawns. Each decoded all the monument's stamp
// textures (height, splat, biome, topology, water: ~70 MB of pixel copies for a big monument) although only the alpha map
// is read back, plus a new placement scratch map; the garbage piled up to +3..8 GB before the collector ran, and the
// generator prefab source loaded for the check (prefab trees + 750 MB of decoded textures) stayed after it, also pinned by
// a static of the stamper. Now: alpha-only stamps (TerrainStampMaps.AlphaOnly), a reused placement scratch, a collection
// (and the check's own prefab source emptied) whenever the heap grew by 512 MB while stamping, and at the end the prefab source the check loaded (and the cargo
// collider faces it built) dropped and the heap compacted. Same stamps in the same order: identical results.
// [doublecheck] stage log (process private bytes, managed heap, growth since the start, peak sampled every 100 ms on a worker).
public partial class Main
{
    bool _doubleCheckMemoryRun; long _doubleCheckMemoryPeak, _doubleCheckMemoryP0; ulong _doubleCheckMemoryT0;
    public readonly List<string> DoubleCheckMemoryLog = new();

    bool _doubleCheckMemoryOwnSrc, _doubleCheckMemoryOwnFaces; int _doubleCheckMemoryGcs;
    void DoubleCheckMemoryBegin()
    {
        DoubleCheckMemoryLog.Clear();
        _doubleCheckMemoryOwnSrc = _genSource == null; _doubleCheckMemoryGcs = 0;
        lock (_cargoFaces) _doubleCheckMemoryOwnFaces = _cargoFaces.Count == 0;
        _doubleCheckMemoryT0 = Time.GetTicksMsec(); _doubleCheckMemoryPeak = _doubleCheckMemoryP0 = MemPrivateBytes(); _doubleCheckMemoryRun = true;
        new Thread(() => { while (_doubleCheckMemoryRun) { long p = MemPrivateBytes(); if (p > _doubleCheckMemoryPeak) _doubleCheckMemoryPeak = p; Thread.Sleep(100); } }) { IsBackground = true, Name = "mem44" }.Start();
        DoubleCheckMemoryMem("start");
    }

    void DoubleCheckMemoryMem(string label, WGData.IPrefabSource src = null)
    {
        if (!_doubleCheckMemoryRun) return;
        long priv = MemPrivateBytes();
        if (priv > _doubleCheckMemoryPeak) _doubleCheckMemoryPeak = priv;
        string s = $"[doublecheck] {(Time.GetTicksMsec() - _doubleCheckMemoryT0) / 1000.0,6:0.0}s {label}: priv={priv >> 20} (+{(priv - _doubleCheckMemoryP0) >> 20}) gc={System.GC.GetTotalMemory(false) >> 20} MB peak=+{(_doubleCheckMemoryPeak - _doubleCheckMemoryP0) >> 20}"
            + (src != null ? (src is WGData.ServerPrefabSource sp
                ? $" src: bundles={sp.BundlesOpen} prefabs={sp.CachedPrefabCount} tex={sp.TextureMemoryBytes >> 20} MB conv={sp.Conversions} disk={sp.DiskCacheHits}"
                : " src: ferrite") : "");
        DoubleCheckMemoryLog.Add(s); GD.Print(s);
    }

    // PftStamp (PrefabTerrain.cs) for the check's clean-alpha passes, on the worker: same items, same order, plus a blocking
    // (non-compacting) collection whenever the managed heap grew by 512 MB since the last one; a prefab source the check
    // loaded itself also drops its prefab trees and decoded textures then (read again from its disk cache when needed)
    WGen.TerrainStampResult DoubleCheckMemoryStamp(PftJob job, WGData.IPrefabSource src)
    {
        long mark = System.GC.GetTotalMemory(false);
        var e = WGen.StampRect.Empty;
        var sum = new WGen.TerrainStampResult { Height = e, Splat = e, Biome = e, Alpha = e, Topology = e, Water = e };
        for (int k = 0; k < job.Items.Count; k++)
        {
            var it = job.Items[k];
            if (job.FilterStamped && !PftHasStamp(src, it.Path)) job.Skipped++;
            else { var r = WGen.TerrainStamper.Apply(job.Lib, src, it.Path, it.Pos, it.Euler, it.Scale, it.Category); if (r.Applied) { sum.Applied = true; sum.Alpha = PftUnion(sum.Alpha, r.Alpha); } }
            long now = System.GC.GetTotalMemory(false);
            if (now - mark > (512L << 20)) { if (_doubleCheckMemoryOwnSrc && src is WGData.ServerPrefabSource sp) sp.ClearMemoryCache(); System.GC.Collect(System.GC.MaxGeneration, System.GCCollectionMode.Forced, true, false); mark = System.GC.GetTotalMemory(false); _doubleCheckMemoryGcs++; }
        }
        return sum;
    }

    // end of a check: the generator prefab source the check loaded and the cargo collider faces it built are dropped, the heap
    // compacted (a New Procedural Map run frees memory itself right after: FastGenerationTrim)
    async Task DoubleCheckMemoryFree()
    {
        bool src = DoubleCheckMemoryDrop();
        if (!_fastGenerationFast && !_memEvicting) await MemCollect(true);
        DoubleCheckMemoryMem($"freed (source {(src ? "dropped" : "kept")}, {_doubleCheckMemoryGcs} collections while stamping)");
    }
    bool DoubleCheckMemoryDrop()   // also on cancel (DoubleCheckMemoryEnd)
    {
        if (_doubleCheckMemoryOwnFaces) lock (_cargoFaces) _cargoFaces.Clear();
        if (!_doubleCheckMemoryOwnSrc || _genSource == null || _genRunning || _pftBusy || _spBusy) return false;
        lock (_genSourceLock) _genSource = null;
        _doubleCheckMemoryOwnSrc = false;
        return true;
    }

    void DoubleCheckMemoryEnd()
    {
        DoubleCheckMemoryDrop();
        if (!_doubleCheckMemoryRun) return;
        DoubleCheckMemoryMem("end");
        _doubleCheckMemoryRun = false;
        string s = $"[doublecheck] run: {(Time.GetTicksMsec() - _doubleCheckMemoryT0) / 1000.0:0.0} s, peak growth {(_doubleCheckMemoryPeak - _doubleCheckMemoryP0) >> 20} MB, after {(MemPrivateBytes() - _doubleCheckMemoryP0) >> 20} MB (start {_doubleCheckMemoryP0 >> 20} MB)";
        DoubleCheckMemoryLog.Add(s); GD.Print(s);
    }

    // DebugDc(op): "run:<fix 0|1>:<out file>" Double Check, full result text to the file (a fix is undone after), poll "status";
    // "log" the [doublecheck] lines; "after" memory now (after a compacting collection: "after:gc").
    string _doubleCheckMemoryDbg = "";

    // the check's result text equals the reference (same issues, same expected-hole map), peak growth under the limit, no prefab
    // source left behind (neither the editor's nor the stamper's static), heap back near where it started
    async Task DoubleCheckMemoryDbgVerify(long maxMb, bool fix, string reference)
    {
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dc44_{System.Environment.ProcessId}.txt");
        bool owned = _genSource == null;
        await DoubleCheckMemoryDbgRun(fix, tmp);
        string run = _doubleCheckMemoryDbg;
        var f = new List<string>();
        if (!run.StartsWith("done")) f.Add(run);
        string sum = DoubleCheckMemoryLog.LastOrDefault() ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(sum, @"peak growth (-?\d+) MB, after (-?\d+) MB");
        if (!m.Success) f.Add("no memory log");
        else
        {
            if (long.Parse(m.Groups[1].Value) > maxMb) f.Add($"peak growth {m.Groups[1].Value} MB > {maxMb} MB");
            if (!_fastGenerationFast && long.Parse(m.Groups[2].Value) > 512) f.Add($"{m.Groups[2].Value} MB left after the check");
        }
        if (owned && _genSource != null) f.Add("generator prefab source kept");
        if (WGen.WorldGenContext.Source != null) f.Add("stamper still holds a prefab source");
        if (reference != null)
        {
            string a = System.IO.File.Exists(reference) ? System.IO.File.ReadAllText(reference) : null, b = System.IO.File.ReadAllText(tmp);
            if (a == null) { System.IO.File.Copy(tmp, reference); f.Add("reference written (run again to compare)"); }
            else if (a != b) f.Add("result differs from the reference: " + string.Join(" / ", b.Split('\n').Zip(a.Split('\n')).Where(z => z.First != z.Second).Take(2).Select(z => $"'{z.First.Trim()}' vs '{z.Second.Trim()}'")));
        }
        try { System.IO.File.Delete(tmp); } catch { }
        _doubleCheckMemoryDbg = (f.Count == 0 ? "ok" : "FAIL " + string.Join("; ", f)) + " | " + sum;
    }

    async Task DoubleCheckMemoryDbgRun(bool fix, string file)
    {
        try
        {
            int u0 = _undoTop;
            string r = await DcRunAsync(fix, false);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(r);
            sb.AppendLine($"stamped={_dcStamped} expected={(_dcExpectedAlpha == null ? "null" : DoubleCheckMemoryHash(_dcExpectedAlpha).ToString("x16"))} alpha={(_alphaMap?.data == null ? "null" : DoubleCheckMemoryHash(_alphaMap.data).ToString("x16"))} height={GeneratorMemoryHeightHash():x16} userHoles={_dcUserHoles.Length}");
            foreach (var i in _dcIssues) sb.AppendLine(i.ToString());
            if (fix && _undoTop > u0) Undo();
            sb.AppendLine($"after undo: alpha={(_alphaMap?.data == null ? "null" : DoubleCheckMemoryHash(_alphaMap.data).ToString("x16"))} height={GeneratorMemoryHeightHash():x16} undo={_undoTop}/{u0}");
            if (!string.IsNullOrEmpty(file)) System.IO.File.WriteAllText(file, sb.ToString());
            _doubleCheckMemoryDbg = "done " + r + " | " + DoubleCheckMemoryLog.LastOrDefault();
        }
        catch (System.Exception ex) { _doubleCheckMemoryDbg = "failed " + ex; }
    }

    // an "edited" map for the before/after comparison: rocks lifted, props sunk, a monument lifted, one monument's holes filled,
    // a few user holes cut (deterministic: first matches in instance order)
    string DoubleCheckMemoryEdit()
    {
        var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).ToList();
        void Move(Inst i, float dy) { var t = i.Node.GlobalTransform; t.Origin += new Vector3(0, dy, 0); i.Node.GlobalTransform = t; i.Modified = true; }
        var rocks = live.Where(i => DcIsRock(InstPath(i) ?? "")).Take(5).ToList(); foreach (var r in rocks) Move(r, 12f);
        var props = live.Where(i => (InstPath(i) ?? "").Contains("/autospawn/") && !DcIsRock(InstPath(i)) && !InstPath(i).Contains("/monument/")).Skip(10).Take(3).ToList(); foreach (var r in props) Move(r, -20f);
        var mons = live.Where(i => (InstPath(i) ?? "").Contains("/monument/") && AnchorFit(i).n > 0).ToList();
        if (mons.Count > 0) Move(mons[0], 6f);
        int filled = 0, cut = 0;
        if (_alphaMap?.data != null && mons.Count > 1)
        {
            int n = _alphaRes; float mps = _heightSize / (float)n, half = _heightSize * 0.5f; var d = _alphaMap.data;
            var c = mons[1].Node.GlobalPosition;
            for (int r = 0; r < n; r++) for (int k = 0; k < n; k++)
                {
                    float x = -half + (k + 0.5f) * mps, z = -half + (r + 0.5f) * mps;
                    if (d[r * n + k] < 128 && new Vector2(x - c.X, z - c.Z).Length() < 150f) { d[r * n + k] = 255; filled++; }
                }
            for (int q = 0; q < 3; q++) { int r0 = n / 4 + q * n / 5, k0 = n / 3 + q * 7; for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) { d[(r0 + a) * n + k0 + b] = 0; cut++; } }
            _alphaTex = null; UpdateShaderTerrainTextures();
        }
        return $"ok rocks={rocks.Count} props={props.Count} monument={(mons.Count > 0 ? InstPath(mons[0]) : "-")} filled={filled} near {(mons.Count > 1 ? InstPath(mons[1]) : "-")} cut={cut}";
    }

    static ulong DoubleCheckMemoryHash(byte[] d) { ulong h = 1469598103934665603UL; foreach (byte b in d) { h ^= b; h *= 1099511628211UL; } return h; }
}
