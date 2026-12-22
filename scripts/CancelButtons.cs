using Godot;
using System;
using System.Threading;
using System.Threading.Tasks;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Cancel on the remaining progress screens. Every cancel is cooperative: work running on a worker is stopped at its next
// check or its result thrown away, edits already made are undone (and dropped from redo), partial files are deleted.
//  - Render Map export (progress window, rows stop), MP4 recording (button on the recording screen) and encoding (small
//    panel while a video is encoded; the frames are kept), Server Save open (file read on a worker), Double Check,
//    Break prefab, multi-prefab terrain stamps, benchmark fly-through, APC / CH47 clearance checks.
public partial class Main
{
    // Undo everything pushed since `mark` and forget it (a cancelled operation is not redoable).
    void UndoRollbackTo(int mark)
    {
        mark = Math.Max(0, mark);
        while (_undoTop > mark) Undo();
        if (_undoStack.Count > mark) _undoStack.RemoveRange(mark, _undoStack.Count - mark);
        if (_undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    // ---------------------------------------------------------------- Render Map export
    async void RmExportUi(string path)
    {
        if (_world == null || BusyActive) return;
        var b = BusyBegin("Rendering map", cancellable: true);
        var o = _rmOpts.Clone();
        o.Ct = b.Token;
        string r;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            BusyReport(b, -1f, $"{o.Res} px → {System.IO.Path.GetFileName(path)}");
            await BusyFrames(2);
            var snap = RmSnapshot(o, o.Res);
            if (b.Cancelled) throw new OperationCanceledException();
            r = await Task.Run(() =>
            {
                var img = RmRender(snap, o);
                o.Ct.ThrowIfCancellationRequested();
                var e = img.SavePng(path);
                return e == Error.Ok ? $"saved {img.GetWidth()}² → {path}" : "save failed: " + e;
            });
            if (b.Cancelled) { try { System.IO.File.Delete(path); } catch { } r = "export cancelled"; }
        }
        catch (OperationCanceledException) { r = "export cancelled"; }
        catch (Exception e) { r = "export failed: " + e.Message; }
        finally { BusyEnd(b); }
        if (_rmStatus != null) _rmStatus.Text = $"{r} ({sw.ElapsedMilliseconds} ms)";
        GD.Print($"[rendermap] {r} ({sw.ElapsedMilliseconds} ms)");
    }

    // ---------------------------------------------------------------- MP4: recording screen + encoding
    volatile bool _encCancel; bool _encTickOn;
    CanvasLayer _encLayer; Label _encLbl; ProgressBar _encBar;

    // Recording screens (CinemaPlay.cs / DemoRecord.cs): Cancel next to the "Esc cancels" text.
    void RecCancelRow(VBoxContainer vb)
    {
        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        var b = new Button { Text = "Cancel recording", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(150, 0), TooltipText = "Stop (Esc); the frames recorded so far are kept in Cinematic Mode ▸ Video ▸ Recordings" };
        b.Pressed += () => { if (_cinRecording) RecCancel(); };
        row.AddChild(b);
        vb.AddChild(row);
    }

    // RecEncode start / end: a small panel with the encode progress and Cancel (the editor stays usable meanwhile).
    void EncPanel(bool on)
    {
        if (!on) { if (_encLayer != null) _encLayer.Visible = false; if (_encTickOn) { GetTree().ProcessFrame -= EncPanelTick; _encTickOn = false; } return; }
        _encCancel = false;
        if (_encLayer == null)
        {
            _encLayer = new CanvasLayer { Name = "EncodeProgress", Layer = 19 };
            AddChild(_encLayer);
            var p = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Stop };
            p.AnchorLeft = 0; p.AnchorTop = 1; p.AnchorRight = 0; p.AnchorBottom = 1;
            p.OffsetLeft = 16; p.OffsetTop = -112; p.OffsetRight = 396; p.OffsetBottom = -40;
            _encLayer.AddChild(p);
            var vb = new VBoxContainer();
            p.AddChild(vb);
            _encLbl = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(360, 0) };
            vb.AddChild(_encLbl);
            var hb = new HBoxContainer();
            _encBar = new ProgressBar { MinValue = 0, MaxValue = 100, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, CustomMinimumSize = new Vector2(0, 18) };
            var c = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stop encoding; the recorded frames are kept (Cinematic Mode ▸ Video ▸ Recordings ▸ Encode / Retry)" };
            c.Pressed += () => { _encCancel = true; if (_encLbl != null) _encLbl.Text = "Cancelling…"; };
            hb.AddChild(_encBar); hb.AddChild(c);
            vb.AddChild(hb);
        }
        _encLayer.Visible = true;
        if (!_encTickOn) { GetTree().ProcessFrame += EncPanelTick; _encTickOn = true; }
    }

    void EncPanelTick()
    {
        if (_encLayer == null || !_encLayer.Visible) return;
        if (!_encBusy) { EncPanel(false); return; }
        if (!_encCancel) _encLbl.Text = $"Encoding {_encSession?.PathName ?? "video"}: {_encProgress * 100:0} %";
        _encBar.Value = Mathf.Clamp(_encProgress, 0f, 1f) * 100.0;
    }

    // ---------------------------------------------------------------- Server Save open (file read on a worker)
    async void SavOpenFileUi(string path)
    {
        string pre = SavOpenPre();
        if (pre != null) return;
        var b = BusyBegin("Opening server save", cancellable: true);
        SavFile f = null; SaveServerData srv = null; string err = null;
        try
        {
            BusyReport(b, -1f, System.IO.Path.GetFileName(path));
            await BusyFrames(2);
            var t = Task.Run(() => SavOpenRead(path));
            while (!t.IsCompleted && !b.Cancelled) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (b.Cancelled) { SavMsg("opening cancelled"); GD.Print($"[sav] opening {System.IO.Path.GetFileName(path)} cancelled"); return; }   // the worker's result is dropped
            if (t.IsFaulted) err = t.Exception?.GetBaseException().Message ?? "read failed";
            else (f, srv) = t.Result;
            if (err == null)
            {
                BusyReport(b, -1f, $"{f.Entities.Count} entities: adding them to the map…");
                await BusyFrames(1);
                if (b.Cancelled) { SavMsg("opening cancelled"); return; }
            }
        }
        finally { BusyEnd(b); }
        if (err != null) { ShowNotice("Server Save", "This file could not be read as a Rust server save:\n" + err); SavMsg("could not read " + System.IO.Path.GetFileName(path) + ": " + err); return; }
        if (SavOpenPre() == null) SavOpenAttach(path, f, srv);
    }

    // ---------------------------------------------------------------- heightmap import (Import button)
    // Cancel while the image is still being converted leaves the terrain and the import window as they were; the final
    // terrain rebuild (a few seconds, one step) is not interruptible and runs without the Cancel button.
    async void HmiCommitUi()
    {
        if (BusyActive || _hmiOrig == null) { HmiClose(true); return; }
        if (!await HeightMapImportChecksHmFlowResize()) return;   // HeightMapImportChecks.cs: Load Height Map with a changed map size
        bool c45 = CoopBigChangesWrap(); if (c45 && !await CoopBigChangesBegin("is importing a height map", true)) return;   // CoopBigChanges.cs
        var b = BusyBegin("Importing heightmap", cancellable: true);
        try
        {
            BusyReport(b, -1f, System.IO.Path.GetFileName(_hmiPath ?? ""));
            await BusyFrames(2);
            if (_hmiResult == null && _hmiSrc != null)
            {
                BusyReport(b, -1f, "converting the image…");
                var st = _hmi.Clone(); var src = HmiSrcFor(st); int w = _hmiSrcW, h = _hmiSrcH, res = _heightRes;
                var r = await Task.Run(() => HmiConvert(src, w, h, res, st, () => b.Cancelled));
                if (!b.Cancelled && r != null) { _hmiResult = r; _hmiResultRes = res; }
            }
            if (b.Cancelled) { GD.Print("[heightmap] import cancelled — terrain unchanged"); if (_status != null) _status.Text = "Heightmap import cancelled."; return; }
            b.Cts = null;   // the rebuild below is one step
            BusyReport(b, 0.6f, "rebuilding the terrain…");
            await BusyFrames(2);
            HmiClose(true);
        }
        finally { BusyEnd(b); if (c45) CoopBigChangesEnd(); }
        HeightMapImportChecksHmAfterImport();
    }

    // ---------------------------------------------------------------- benchmark fly-through
    Button _benchCancelBtn;
    void CancelButtonsCancel(bool on)
    {
        if (on && _benchCancelBtn == null && _uiLayer != null)
        {
            _benchCancelBtn = new Button { Name = "BenchCancel", Text = "Cancel benchmark", FocusMode = Control.FocusModeEnum.None, Position = new Vector2(12, 62), TooltipText = "Stop the benchmark (Esc)" };
            _benchCancelBtn.Pressed += () =>
            {
                _benchCancel = true;
                if (_benchFlyDone != null && !_benchFlyDone.Task.IsCompleted) { BenchSay("Benchmark cancelled."); _benchFlyDone.TrySetResult(false); }
                else if (_busy != null && _busy.Cts != null) _busy.Cts.Cancel();   // generating: the progress window's Cancel
                else LoadCancelRequest();   // loading the benchmark map
            };
            _uiLayer.AddChild(_benchCancelBtn);
        }
        if (_benchCancelBtn != null) _benchCancelBtn.Visible = on;
    }

    // ---------------------------------------------------------------- APC / CH47 clearance checks
    Button _apcUiChk, _chinookUiChk;
    void ApcCheckButton()
    {
        if (_apcUiChk == null || !GodotObject.IsInstanceValid(_apcUiChk)) return;
        string t = _apcCheck != null ? "Cancel check" : "Check only";
        if (_apcUiChk.Text != t) _apcUiChk.Text = t;
    }
    void ApcCheckCancel()
    {
        ApcClear();
        ApcVizFree();
        ApcSay("Check cancelled.", null);
        GD.Print("[apc] check cancelled");
    }
    void Ch47CheckButton16()
    {
        if (_chinookUiChk == null || !GodotObject.IsInstanceValid(_chinookUiChk)) return;
        string t = _simOilRigClearanceCheck != null || _simOilRigClearanceDirQueue.Count > 0 ? "Cancel check" : "Check clearance only";
        if (_chinookUiChk.Text != t) _chinookUiChk.Text = t;
    }
    void Ch47CheckCancel16()
    {
        Ch47ColClear();
        Ch47ColSay("Clearance check cancelled.", null);
        GD.Print("[ch47col] check cancelled");
    }
}
