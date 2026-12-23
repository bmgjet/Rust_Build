extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Double Check ▸ Rocks: every procedural rock and cliff (the prefabs of the generator's cliff / rock decor steps, found by
// their autospawn folder) can be selected, or deleted and placed again by those steps on the current terrain (Procedural
// Manager / StepRunner) — delete + new rocks are one undo step.
public partial class Main
{
    // pipeline steps that place rocks and cliffs (cliff, coastal rock and rock formation folders; not shore ice / icebergs)
    static List<(int index, string folder)> _dcRockSteps;
    static List<(int index, string folder)> DcRockSteps()
    {
        if (_dcRockSteps != null) return _dcRockSteps;
        var l = new List<(int, string)>();
        try
        {
            var pipe = WGen.WorldSetupPipeline.LoadEmbedded();
            for (int i = 0; i < pipe.Count; i++)
            {
                var e = pipe[i];
                if (!(e.Type.StartsWith("PlaceCliffs") || e.Type.StartsWith("PlaceDecor"))) continue;
                string f = e.Parameters.TryGetValue("ResourceFolder", out var o) ? o as string ?? "" : "";
                if (!f.StartsWith("decor/") || !(f.Contains("cliff") || f.Contains("rock"))) continue;
                l.Add((i, f));
            }
        }
        catch (Exception ex) { GD.PrintErr("[doublecheck] rock steps: " + ex.Message); }
        return _dcRockSteps = l;
    }

    static string[] _dcRockPrefixes;
    static bool DcIsProcRock(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        _dcRockPrefixes ??= DcRockSteps().Select(s => "assets/bundled/prefabs/autospawn/" + s.folder.TrimEnd('/') + "/").Distinct().ToArray();
        foreach (var p in _dcRockPrefixes) if (path.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    List<Inst> DcRockInstances() => instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && DcIsProcRock(InstPath(i))).ToList();

    int DcSelectRocks()
    {
        var rocks = DcRockInstances();
        _selection.Clear();
        _selection.AddRange(rocks);
        SetPrimaryBox(rocks.Count > 0 ? rocks[0] : null);
        _dcLast = $"selected {rocks.Count} procedural rock / cliff prefab(s) (Delete removes them)";
        GD.Print("[doublecheck] " + _dcLast);
        return rocks.Count;
    }

    uint DcRockSeed() => uint.TryParse(_genValues.GetValueOrDefault("map.seed", "1337"), out var s) && s != 0 ? s : 1337u;

    void DcRocksConfirm()
    {
        if (_heightRaw == null) return;
        if (_genValues.Count == 0) LoadGenSettings();
        var rocks = DcRockInstances();
        var steps = DcRockSteps().Select(s => s.index).ToList();
        uint size = PmMapSize;
        double est = GenEstimate(size, steps, instances.Count) + rocks.Count * 0.0005;
        string what = $"Rock check: delete the {rocks.Count} procedural rock and cliff prefab(s) on this map, then place rocks and cliffs again with the generator's " +
                      $"rock steps ({string.Join(", ", steps)}) on the current terrain (seed {DcRockSeed()}). One undo step.";
        GenConfirm("Double Check ▸ Rocks", what, Math.Max(est, GenConfirmSeconds), () => _ = DcRocksRunAsync(DcRockSeed()));   // always asks (it deletes)
    }

    bool _pmNoExtras;   // Procedural Manager run without the custom prefab / cargo / double check extras
    bool _dcRocksBusy;
    async Task<string> DcRocksRunAsync(uint seed)
    {
        if (_dcRocksBusy || _pmBusy || _genRunning) return "busy";
        _dcRocksBusy = true;
        try
        {
            if (_genValues.Count == 0) LoadGenSettings();
            int mark = _undoTop;
            var rocks = DcRockInstances();
            if (rocks.Count > 0) { _selection.Clear(); _selection.AddRange(rocks); _pmRemoved.Clear(); PmNoteRemoved(rocks); DeleteSelected(); }
            int afterDelete = _undoTop;
            var steps = DcRockSteps().Select(s => s.index).ToList();
            _pmNoExtras = true;
            string msg;
            try { msg = await RunProcManagerAsync(steps, seed); }
            finally { _pmNoExtras = false; _pmRemoved.Clear(); }
            if (_undoTop <= afterDelete)
            {
                // the steps did not apply (cancelled / failed): put the rocks back, leave no undo step behind
                if (_undoTop > mark) { Undo(); _undoStack.RemoveRange(mark, _undoStack.Count - mark); _undoTop = mark; }
                _dcLast = "rock check: nothing changed — " + msg;
            }
            else
            {
                UndoFold(mark, "double check: rocks");
                int now = DcRockInstances().Count;
                _dcLast = $"rock check: removed {rocks.Count}, placed {now} rock / cliff prefab(s) — one undo step ({msg})";
            }
            GD.Print("[doublecheck] " + _dcLast);
            if (_dcPanel != null && _dcPanel.Visible) DcShowWindow();
            return _dcLast;
        }
        finally { _dcRocksBusy = false; }
    }

    Control DcRocksRow()
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Rocks:" });
        var sel = new Button { Text = "Select all rocks", TooltipText = "Selects every procedural rock and cliff prefab (cliff, coastal rock and rock formation decor)." };
        sel.Pressed += () => { DcSelectRocks(); DcShowWindow(); };
        row.AddChild(sel);
        var run = new Button { Text = "Rock check (delete + re-run)…", TooltipText = "Deletes the procedural rocks and cliffs and runs the generator's rock and cliff steps again on this map. One undo step." };
        run.Pressed += DcRocksConfirm;
        row.AddChild(run);
        return row;
    }

    // ---------------------------------------------------------------- verification (eval)
    // Runs the rock check, then: rocks were replaced (old instances gone, new ones present), Undo brings the old ones back
    // (same instances), Redo the new ones. Leaves the redo state.
    string _dcRocksDebug = "";
    async Task DebugDcRocksAsync(uint seed)
    {
        string R(string s) { _dcRocksDebug = s; GD.Print("[doublecheck] DEBUG " + s); return s; }
        try
        {
            var before = DcRockInstances(); int depth0 = _undoTop, all0 = instances.Count(InstAlive);
            int sel = DcSelectRocks(); _selection.Clear();
            string msg = await DcRocksRunAsync(seed);
            var after = DcRockInstances();
            bool replaced = after.Count > 0 && !after.Any(before.Contains) && _undoTop == depth0 + 1;
            Undo();
            var undone = DcRockInstances();
            bool undoOk = undone.Count == before.Count && before.All(undone.Contains);
            Redo();
            var redone = DcRockInstances();
            bool redoOk = redone.Count == after.Count && after.All(redone.Contains);
            R($"ok={replaced && undoOk && redoOk} selected={sel} before={before.Count} after={after.Count} undoSteps={_undoTop - depth0} undo={undoOk} redo={redoOk} prefabs {all0}->{instances.Count(InstAlive)} | {msg}");
        }
        catch (Exception e) { R("ok=False " + e.Message); }
    }
}
