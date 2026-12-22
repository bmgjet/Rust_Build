using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// CopyPaste import with the shared progress window (ProgressUI.cs): bar per entity, the window repaints and the camera
// flies while prefabs are built, Cancel / Esc removes everything placed so far (no undo step). Big bases took many
// seconds with a frozen window before.
public partial class Main
{
    bool _cpImporting;

    async Task<string> CopyPasteImportWithProgress(Vector3 start, CpOpts opts = null, List<Inst> placedOut = null)
    {
        if (_cpFile == null || _cpImporting) return "[copypaste] busy";
        _cpImporting = true;
        var b = BusyBegin($"Importing CopyPaste building {System.IO.Path.GetFileName(_cpFile.Path)}", cancellable: true);
        string r;
        try
        {
            await BusyFrames(1);
            r = await ImportCopyPasteCore(_cpFile, start, ParseF(_cpRotEdit?.Text ?? "0"), opts ?? CpReadOpts(), placedOut, b);
        }
        catch (System.Exception e) { r = "[copypaste] import failed: " + e.Message; GD.PrintErr(r); }
        finally { BusyEnd(b); _cpImporting = false; }
        if (_cpInfo != null) _cpInfo.Text = r.Replace("[copypaste] ", "");
        if (_status != null) _status.Text = r.Replace("[copypaste] ", "CopyPaste: ");
        return r;
    }

    // Cancel: take back every prefab placed so far (nothing was pushed to undo yet).
    string CpCancelImport(List<Inst> placed, CpFile f)
    {
        foreach (var ins in placed)
        {
            if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); }
            instances.Remove(ins); _newPlacements.Remove(ins.NewPath); _blockGrade.Remove(ins); _cpEntityOf.Remove(ins);
        }
        string m = $"[copypaste] {System.IO.Path.GetFileName(f.Path)}: import cancelled, {placed.Count} placed prefab(s) removed";
        GD.Print(m);
        return m;
    }

    async Task DbgCpProgress(int cancelAfterMs)
    {
        var start = CpStartFor(1, null) ?? Vector3.Zero;
        int inst0 = instances.Count, undo0 = _undoTop;
        ulong f0 = Engine.GetProcessFrames(), t0 = Time.GetTicksMsec();
        float maxFrac = 0f; bool sawWindow = false; string text = "";
        var placed = new List<Inst>();
        var task = CopyPasteImportWithProgress(start, new CpOpts { CheckPlaced = false }, placed);
        bool pressed = false, shot = false;
        while (!task.IsCompleted)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (_busy != null) { sawWindow |= _busyLayer != null && _busyLayer.Visible; maxFrac = Mathf.Max(maxFrac, _busy.Frac); text = _busy.Text; }
            if (!shot && maxFrac >= 0.25f) { shot = true; try { GetViewport().GetTexture().GetImage().SavePng(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_cpprog.png")); } catch { } }
            if (!pressed && cancelAfterMs > 0 && Time.GetTicksMsec() - t0 > (ulong)cancelAfterMs && _busyCancel != null) { _busyCancel.EmitSignal(BaseButton.SignalName.Pressed); pressed = true; }
        }
        string r = task.Result;
        ulong frames = Engine.GetProcessFrames() - f0, ms = Time.GetTicksMsec() - t0;
        bool ok;
        if (pressed && r.Contains("cancelled")) ok = instances.Count == inst0 && _undoTop == undo0 && sawWindow;
        else ok = r.Contains("placed") && placed.Count > 0 && instances.Count == inst0 + placed.Count && _undoTop == undo0 + 1 && sawWindow && frames > 3;
        _dbgAsync = $"{(ok ? "ok" : "FAIL")} window={sawWindow} frames={frames} in {ms} ms maxFrac={maxFrac:F2} last='{text}' cancelPressed={pressed} inst {inst0}->{instances.Count} undo {undo0}->{_undoTop} | {r}";
        GD.Print("[cpprog] " + _dbgAsync);
    }
}
