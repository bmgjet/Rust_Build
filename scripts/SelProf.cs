using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Selection profiler: clicks (real input path) on the biggest and some small prefabs of the open map and reports the time of
// the press, the release and the following frames, with a per-step breakdown (SpMark hooks).
//   DebugSelProf(n) → "started"; poll DebugSelProfResult().
public partial class Main
{
    static readonly System.Diagnostics.Stopwatch _spSw = System.Diagnostics.Stopwatch.StartNew();
    readonly Dictionary<string, double> _spAcc = new();
    bool _spOn; double _spLast;
    string _spResult = "";

    void SpBegin() { if (_spOn) _spLast = _spSw.Elapsed.TotalMilliseconds; }
    void SpMark(string k)
    {
        if (!_spOn) return;
        double now = _spSw.Elapsed.TotalMilliseconds;
        _spAcc[k] = _spAcc.GetValueOrDefault(k) + now - _spLast;
        _spLast = now;
    }


    async Task SpRun(int n)
    {
        var lines = new List<string>();
        try
        {
            if (world == null) { _spResult = "fail: no map"; return; }
            var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.Node.IsVisibleInTree()).ToList();
            var sw0 = System.Diagnostics.Stopwatch.StartNew();
            var cnt = live.ToDictionary(i => i, i => i.Node.FindChildren("*", "MeshInstance3D", true, false).Count);
            int totalMeshes = cnt.Values.Sum();
            lines.Add($"live={live.Count} meshes={totalMeshes} (count {sw0.ElapsedMilliseconds} ms)");
            var big = live.OrderByDescending(i => cnt[i]).Take(n).ToList();
            var rnd = new System.Random(7);
            var small = live.Where(i => cnt[i] > 0 && cnt[i] < 20).OrderBy(_ => rnd.Next()).Take(n).ToList();
            var all = big.Concat(small).ToList();
            var tot = new List<double>();
            foreach (var t in all)
            {
                if (!InstAlive(t) || !InstanceAabb(t, out var bb)) continue;
                var c = bb.Position + bb.Size * 0.5f;
                float r = Mathf.Clamp(bb.Size.Length() * 0.5f, 4f, 300f);
                LvLookAt(c, c + new Vector3(r * 0.9f, r * 1.1f, r * 0.9f));
                Select(null);
                await LvFrames(3);
                var sp = _cam.UnprojectPosition(c);
                for (int pass = 0; pass < 2; pass++)
                {
                    Select(null); await LvFrames(2);
                    _spAcc.Clear(); _spOn = true; int ig0 = _igBuilds, tg0 = _triGens; double tm0 = _triMs;
                    double t0 = _spSw.Elapsed.TotalMilliseconds;
                    LvMove(sp, sp); LvBtn(sp, MouseButton.Left, true);
                    double t1 = _spSw.Elapsed.TotalMilliseconds;
                    LvBtn(sp, MouseButton.Left, false);
                    double t2 = _spSw.Elapsed.TotalMilliseconds;
                    var fr = new List<double>(); double last = t2;
                    for (int f = 0; f < 4; f++) { await LvFrames(1); double now = _spSw.Elapsed.TotalMilliseconds; fr.Add(now - last); last = now; }
                    _spOn = false;
                    string got = _selected == null ? "none" : System.IO.Path.GetFileNameWithoutExtension(PathOf(_selected) ?? "?");
                    var steps = string.Join(" ", _spAcc.Where(kv => kv.Value >= 1.0).OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value:0}"));
                    lines.Add($"{System.IO.Path.GetFileNameWithoutExtension(PathOf(t) ?? "?")}[{cnt[t]}] p{pass} press={t1 - t0:0} release={t2 - t1:0} frames={string.Join("/", fr.Select(x => x.ToString("0")))} sel={got} geoBuilds={_igBuilds - ig0} triGen={_triGens - tg0}/{_triMs - tm0:0}ms | {steps}");
                    if (pass == 0) tot.Add(t2 - t0 + fr.Sum());
                }
            }
            Select(null);
            lines.Insert(0, $"cold click+4 frames: avg={(tot.Count > 0 ? tot.Average() : 0):0} max={(tot.Count > 0 ? tot.Max() : 0):0} ms");
            _spResult = "ok " + string.Join("\n", lines);
        }
        catch (System.Exception ex) { _spOn = false; _spResult = "fail: " + ex + "\n" + string.Join("\n", lines); }
        GD.Print("[selprof] " + _spResult);
    }


    async Task OpsRun()
    {
        var lines = new List<string>();
        var sw = new System.Diagnostics.Stopwatch();
        void T(string name, System.Action a) { sw.Restart(); a(); lines.Add($"{name}={sw.ElapsedMilliseconds}"); GD.Print($"[opsprof] {name} {sw.ElapsedMilliseconds} ms"); }
        try
        {
            if (world == null) { _spResult = "fail: no map"; return; }
            var live = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && !SelBlocked(i)).ToList();
            lines.Add($"live={live.Count}");
            _selection.Clear(); _selection.AddRange(live); SetPrimaryBox(live[0]);
            await LvFrames(2);
            T("deleteAll", DeleteSelected); await LvFrames(2);
            T("undoDeleteAll", Undo); await LvFrames(2);
            T("redoDeleteAll", Redo); await LvFrames(2);
            T("undoDeleteAll2", Undo); await LvFrames(2);
            var rnd = new System.Random(3);
            var some = live.OrderBy(_ => rnd.Next()).Take(300).ToList();
            _selection.Clear(); _selection.AddRange(some); SetPrimaryBox(some[0]);
            T("duplicate300", DuplicateSelected); await LvFrames(2);
            T("undoDuplicate300", Undo); await LvFrames(2);
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_perf2_save.map");
            T("save", () => SaveTo(tmp)); await LvFrames(2);
            T("removeDupScan", () => RemoveDuplicates(true)); await LvFrames(2);
            var big = live.OrderByDescending(i => InstanceAabb(i, out var bb) ? bb.Size.Length() : 0f).First(i => (PathOf(i) ?? "").Contains("harbor"));
            Select(big); await LvFrames(2);
            int u0 = _undoTop;
            T("break " + System.IO.Path.GetFileNameWithoutExtension(PathOf(big)), () => BreakSelectedPrefab(false)); await LvFrames(2);
            if (_undoTop > u0) { T("undoBreak", Undo); await LvFrames(2); }
            Select(null);
            u0 = _undoTop;
            T("cargoSync", () => GenerateCargoPath(200f, false, 100000)); await LvFrames(2);
            if (_undoTop > u0) { Undo(); await LvFrames(2); }
            sw.Restart(); string dc = await DcRunAsync(false, false); lines.Add($"doubleCheck={sw.ElapsedMilliseconds} ({dc?.Split('\n')[0]})");
            _spResult = "ok " + string.Join(" ", lines);
        }
        catch (System.Exception ex) { _spResult = "fail: " + ex + "\n" + string.Join(" ", lines); }
        GD.Print("[opsprof] " + _spResult);
    }


    string _dbgAsync = "";
    async Task DbgCargo(float shore) { int u = _undoTop; var sw = System.Diagnostics.Stopwatch.StartNew(); string r = await GenerateCargoPathAsync(shore, false, 100000); _dbgAsync = $"{r} | total {sw.ElapsedMilliseconds} ms undo+{_undoTop - u}"; }
}
