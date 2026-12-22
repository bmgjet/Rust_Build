using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Break Prefab from the menu / inspector with the progress window (harbor_2 on a 1500 map: parts 5.8 s + mesh scan 5.5 s +
// placing 5709 parts 5.8 s, all frozen before). Reading the parts and the mesh scan only use bundle / pool data and run on a
// worker while the editor's per-frame work is paused (BusyExclusive); the parts are placed on the main thread in steps.
// Verifiers and co-op keep calling the synchronous BreakSelectedPrefab.
public partial class Main
{
    (int done, int total) _breakStep;
    const int BreakUiMinParts = 400;   // smaller breaks commit at once (also keeps the dialog verifiers synchronous)

    async void BreakSelectedPrefabUi(bool deep)
    {
        var ins = _selected;
        if (ins == null || ins.Deleted || ins.Node == null || (ins.GroupId != 0 && _customGroupNames.ContainsKey(ins.GroupId)) || string.IsNullOrEmpty(PathOf(ins)))
        { string m = BreakSelectedPrefab(deep); GD.Print("[break] " + m); if (!m.StartsWith("ok") && _status != null) _status.Text = "Break prefab: " + m; return; }
        var geo = InstGeoOf(ins);
        if (geo != null && geo.Meshes.Length < 300) { string m = BreakSelectedPrefab(deep); GD.Print("[break] " + m); if (!m.StartsWith("ok") && !m.StartsWith("asking") && _status != null) _status.Text = "Break prefab: " + m; return; }   // small: quick, synchronous
        string path = PathOf(ins), name = System.IO.Path.GetFileNameWithoutExtension(path);
        var b = BusyBegin($"Breaking {name}", cancellable: true);
        try
        {
            BusyReport(b, -1f, "reading the prefab's parts…");
            await BusyFrames(2);
            var rootXf = ins.Node.GlobalTransform;
            var items = new List<BreakItem>();
            int unmatched = 0, dropped = 0;
            var parts = await BusyExclusive(b, () => { var p = BreakParts(path, rootXf.Origin, deep, out int u, out int d, items); unmatched = u; dropped = d; return p; });
            if (b.Cancelled) { GD.Print("[break] cancelled"); return; }   // CancelButtons.cs: nothing changed yet
            var job = new BreakJob { Ins = ins, Path = path, Parts = parts, Unmatched = unmatched, Dropped = dropped };
            if (_breakScan && items.Count > 0)
            {
                BusyReport(b, -1f, $"{parts.Count} parts found; matching {items.Count} unnamed meshes to prefabs…");
                await BusyExclusive(b, () => { BreakScanMeshes(job, items, rootXf.Origin); return 0; });
                if (b.Cancelled) { GD.Print("[break] cancelled"); return; }
            }
            if (!InstAlive(ins)) { GD.Print("[break] the prefab being broken is gone"); return; }
            if (job.Parts.Count == 0 && job.Questions.Count == 0)
            {
                string r0 = ins.GroupId != 0 ? BreakGroup(ins.GroupId) : $"'{System.IO.Path.GetFileName(path)}' has no child prefabs to break into ({unmatched} unique meshes)";
                if (_status != null) _status.Text = r0;
                GD.Print("[break] " + r0);
                return;
            }
            if (job.Questions.Count > 0 && _breakAsk)
            {
                BusyEnd(b); b = null;   // the question dialog takes over; its commit shows the window again
                BreakAskThenCommit(job);
                return;
            }
            job.Skipped += job.Questions.Sum(q => q.Items.Count);
            await BreakCommitUi(job, b);
        }
        finally { BusyEnd(b); }
    }

    // Commit with progress (own window when b is null). Small jobs commit at once.
    async Task<string> BreakCommitUi(BreakJob job, Busy b = null)
    {
        if (job.Parts.Count < BreakUiMinParts) return BreakCommit(job);
        bool own = b == null;
        if (own) b = BusyBegin($"Breaking {System.IO.Path.GetFileNameWithoutExtension(job.Path)}", cancellable: true);
        string res = null;
        int mark = _undoTop;
        try
        {
            BusyReport(b, 0f, $"placing {job.Parts.Count} parts…");
            await BusyFrames(1);
            _breakStep = (0, job.Parts.Count);
            foreach (var _ in BreakCommitSteps(job, r => res = r))
            {
                BusyReport(b, _breakStep.total > 0 ? _breakStep.done / (float)_breakStep.total : -1f, $"placing parts {_breakStep.done} / {_breakStep.total}");
                await BusyYield(b);
            }
            if (b.Cancelled) { UndoRollbackTo(mark); res = "break cancelled (undone)"; GD.Print("[break] " + res); }   // CancelButtons.cs: finished, then taken back
        }
        finally { if (own) BusyEnd(b); }
        return res;
    }
}
