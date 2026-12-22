extern alias wg;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Long procedural jobs (New Procedural Map, Rerun Generation Steps, Double Check ▸ Rocks): a time estimate from the map size and
// the chosen steps, a confirm window when the job takes a while (so a stray click doesn't lock the editor), and the
// shared progress window with Cancel while it runs (the generator stops at the next step or inside the long ones).
// Rerun Generation Steps works at the size of the open map (shown in its window and copied to the Map size setting).
public partial class Main
{
    // seconds per pipeline step on a 2000 m map with 31 worker threads (warm prefab data), measured with worldgen-cli
    static readonly float[] GenStepCost2000 =
    {
        0.00f, 0.12f, 0.01f, 0.03f, 0.01f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 7.24f, 0.05f, 0.02f, 0.05f, 0.02f, 0.02f, 0.05f, 0.36f, 0.19f, 0.04f,
        0.06f, 1.24f, 0.35f, 0.05f, 0.33f, 0.05f, 0.05f, 0.05f, 0.02f, 0.32f, 0.16f, 0.11f, 0.31f, 0.05f, 0.04f, 0.04f, 0.48f, 0.03f, 0.02f, 0.09f,
        0.02f, 0.02f, 0.02f, 0.02f, 0.04f, 0.02f, 0.01f, 0.02f, 0.02f, 0.74f, 0.01f, 1.20f, 0.02f, 0.03f, 0.28f, 0.02f, 0.97f, 0.63f, 0.01f, 0.01f,
        0.01f, 0.01f, 1.00f, 0.01f, 0.01f, 0.01f, 0.01f, 0.01f, 0.01f, 0.01f, 0.01f, 0.01f, 0.16f, 0.04f, 0.16f, 0.01f, 0.02f, 0.02f, 0.01f, 0.01f,
        0.02f, 0.02f, 0.02f, 0.02f, 0.02f, 0.06f, 0.02f, 0.03f, 0.02f, 0.05f, 0.26f,
    };
    const double GenConfirmSeconds = 20;
    bool _genWarm;   // prefab data of the client bundles loaded in this session (the first run reads it)

    static double GenParallelShare(string type) => type switch
    {
        "GenerateErosion" => 0.97,
        "PlaceMonuments" => 0.85,
        "PlaceCliffsUniform" => 0.4,
        _ => 0.0,
    };

    /// <summary>Seconds a generation / step run of <paramref name="steps"/> on a map of <paramref name="size"/> m takes here (rough).</summary>
    double GenEstimate(uint size, IEnumerable<int> steps, int existingPrefabs = 0, int placeEstimate = -1)
    {
        List<WGen.PipelineEntry> pipe = null;
        try { pipe = WGen.WorldSetupPipeline.LoadEmbedded(); } catch { }
        double area = Math.Max(0.25, size / 2000.0 * (size / 2000.0));
        double threads = 31.0 / Math.Max(1, WGen.Par.Count);
        double t = 0;
        int n = 0;
        foreach (int i in steps)
        {
            double c = i >= 0 && i < GenStepCost2000.Length ? GenStepCost2000[i] : 0.05;
            double p = pipe != null && i >= 0 && i < pipe.Count ? GenParallelShare(pipe[i].Type) : 0.0;
            t += c * area * ((1 - p) + p * threads);
            n++;
        }
        if (n == 0) return 0;
        if (!_genWarm) t += 6.0 * Math.Sqrt(area) + 4.0;   // first run of the session reads the prefab data
        t += existingPrefabs * 0.0004;                       // Rerun Generation Steps: registering what is on the map
        if (placeEstimate < 0) placeEstimate = (int)(steps.Count(i => i >= 54 && i <= 79) > 0 ? 1600 * area : 0);
        t += placeEstimate * 0.002;                          // placing the new prefabs in the editor
        return t;
    }

    static string GenDuration(double s) => s < 90 ? $"{Math.Max(1, Math.Round(s)):0} seconds" : $"{s / 60.0:0.#} minutes";

    ConfirmationDialog _genConfirmDlg;
    string _genConfirmText = "";

    /// <summary>Runs <paramref name="go"/> now when the job is short, else after the user confirms the estimate.</summary>
    void GenConfirm(string title, string what, double est, Action go)
    {
        if (est < GenConfirmSeconds) { go(); return; }
        if (_genConfirmDlg != null && IsInstanceValid(_genConfirmDlg)) { _genConfirmDlg.Hide(); _genConfirmDlg.QueueFree(); }   // hidden first: one exclusive dialog at a time
        _genConfirmText = $"{what}\n\nEstimated time: about {GenDuration(est)} on this PC ({WGen.Par.Count} worker threads).\n" +
                          "The editor is busy until it finishes; Cancel in the progress window (or Esc) stops it without changing the map.";
        var dlg = _genConfirmDlg = new ConfirmationDialog { Title = title, DialogText = _genConfirmText, OkButtonText = "Start" };
        dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart;
        dlg.GetLabel().CustomMinimumSize = new Vector2(460, 0);
        dlg.Confirmed += () => { dlg.QueueFree(); _genConfirmDlg = null; go(); };
        dlg.Canceled += () => { dlg.QueueFree(); _genConfirmDlg = null; };
        AddChild(dlg);
        dlg.PopupCentered();
        GD.Print($"[procgen] confirm: {title} — about {GenDuration(est)}");
    }

    // ---------------------------------------------------------------- UI entry points
    void GenStartConfirmed()
    {
        SaveGenSettings();
        uint size = GenMapSize();
        int steps = WGen.WorldSetupPipeline.LoadEmbedded().Count;
        double est = GenEstimate(size, Enumerable.Range(0, steps).Where(i => !_genDisabledSteps.Contains(i))) + 5.0 * size / 2000.0;   // + loading the new map
        GenConfirm(GenTitleNew, $"Generate a new {size} m procedural map (replaces the open map — unsaved changes are lost).", est, () => _ = RunProcGen());
    }

    void PmStartConfirmed()
    {
        if (_heightRaw == null) { PmMsg("no map loaded"); return; }
        PmSyncSize();
        var steps = _pmSelected.OrderBy(i => i).ToList();
        uint size = PmMapSize;
        uint seed = PmSeed();
        double est = GenEstimate(size, steps, instances.Count);
        GenConfirm(GenTitleRerun, $"Run {steps.Count} generator step(s) on the open {size} m map (seed {seed}); the open map is changed (one undo step)." + RerunStepsRerunWarning(steps), est, () => _ = GeneratorStepsRerunAsync(steps, seed));   // GeneratorSteps.cs
    }

    // ---------------------------------------------------------------- Rerun Generation Steps: size of the open map, seed
    Label _pmSizeLabel;
    uint PmMapSize => (uint)Math.Max(1, Math.Round((double)_heightSize));
    // the Map tab's seed (shared with New Procedural Map); 0 = random → 1 as before
    uint PmSeed() => uint.TryParse(_genValues.GetValueOrDefault("map.seed", "1337"), out var s) && s != 0 ? s : 1u;

    void PmSyncSizeLabel()
    {
        if (_pmSizeLabel == null || !IsInstanceValid(_pmSizeLabel)) return;
        _pmSizeLabel.Text = _heightRaw == null ? "No map open." : $"Open map {PmMapSize} m (the steps run at this size) · seed {PmSeed()} from the Map tab, step i uses seed + i";
    }

    void PmSyncSize()
    {
        PmSyncSizeLabel();
        if (_heightRaw == null) return;
        uint size = PmMapSize;
        if (_genValues.Count == 0) LoadGenSettings();
        string want = Math.Clamp(size, 1000u, 6000u).ToString();
        if (_genValues.GetValueOrDefault("map.size") != want)
        {
            _genValues["map.size"] = want;
            SaveGenSettings();
            RebuildGenPanel();
        }
    }



}
