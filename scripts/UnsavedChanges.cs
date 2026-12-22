using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RustBuild;

// Quitting, or opening / creating another map, asks about changes that are not saved: Save / Don't save / Cancel.
// "Changed" = the newest undo step is not the one the map was last saved at (so undoing back to the saved state is clean
// again), or the world itself was rebuilt (rotate, import) since. A new blank map without edits has nothing to save.
// Not asked: command-line jobs, the MCP tools (they ask in their own way) and the restarts that say so themselves.
public partial class Main
{
    IUndoable _unsavedMark;     // the newest undo step at the last save (null = the start of the history)
    bool _unsavedKept;          // the rebuilt world (_ldMapDiffers) is saved, or is an untouched blank map
    bool _unsavedTrimmed;       // undo steps were dropped since the last save: the start of the history is no longer the saved state
    ConfirmationDialog _unsavedDlg;
    Action _unsavedAfterSaveAs; // Save As opened by the question: what goes on when the file is written

    void UnsavedMapReset() { _unsavedMark = null; _unsavedKept = false; _unsavedTrimmed = false; }   // TeardownMap hook
    // the newest undo step that changes the map (edits of an open server save are in its own file)
    IUndoable UnsavedTop() { for (int i = _undoTop - 1; i >= 0; i--) if (_undoStack[i] is not SavOp) return _undoStack[i]; return null; }
    void UnsavedSaved() { _unsavedMark = UnsavedTop(); _unsavedKept = true; _unsavedTrimmed = false; }

    bool MapUnsaved()
    {
        if (_world == null) return false;
        if (_cbe != null) return _undoTop != _cbe.SavedUndo;
        if (_coopClient) return false;   // the host has the map
        if (_ldMapDiffers && !_unsavedKept) return true;
        var top = UnsavedTop();
        return top != _unsavedMark || (top == null && _unsavedTrimmed);
    }

    // Runs `go` at once when nothing would be lost, else after the user's answer. doing = "Quit", "Open another map"…
    void AskUnsaved(string doing, Action go)
    {
        bool sav = SavOpen && SavIsDirty();
        if (Cli.Active || JobRunning || BusyActive || MapLoading || !(MapUnsaved() || sav)) { go(); return; }
        if (_unsavedDlg != null && IsInstanceValid(_unsavedDlg) && !_unsavedDlg.IsQueuedForDeletion()) { _unsavedDlg.GrabFocus(); return; }
        bool own = _cbe != null || _cpe != null;   // these editors save their own file
        string name = _cbe != null ? _cbe.Name : _cpe != null ? _cpe.Name : string.IsNullOrEmpty(MapFile) ? "The open map" : System.IO.Path.GetFileName(MapFile);
        bool map = MapUnsaved(), canSave = map && !own && !sav;
        bool saveAs = canSave && (string.IsNullOrEmpty(MapFile) || IsScenePath(MapFile) || !System.IO.File.Exists(MapFile));   // never written: ask where
        string text = map ? $"{name} has changes that are not saved." : "";
        if (sav) text += (text == "" ? "" : "\n") + "The open server save has changes that are not saved.";
        text += canSave ? (saveAs ? "\n\nSave them first?" : $"\n\nSave them as {System.IO.Path.GetFileName(EditedMapPath())} first?") : "\n\nPress Cancel to go back and save them.";
        var d = new ConfirmationDialog { Title = doing, DialogText = text, OkButtonText = canSave ? (saveAs ? "Save As…" : "Save") : "Don't save", Exclusive = true };
        if (canSave) d.AddButton("Don't save", true, "nosave");
        _unsavedDlg = d;
        void Close() { d.Hide(); d.QueueFree(); if (_unsavedDlg == d) _unsavedDlg = null; }
        d.Canceled += Close;
        d.CustomAction += a => { if (a != "nosave") return; Close(); GD.Print($"[unsaved] {doing}: changes dropped"); go(); };
        d.Confirmed += () =>
        {
            Close();
            if (!canSave) { GD.Print($"[unsaved] {doing}: changes dropped"); go(); }
            else if (saveAs) { OpenSaveAsDialog(); _unsavedAfterSaveAs = go; }
            else _ = UnsavedSaveThen(EditedMapPath(), go);
        };
        AddChild(d);
        d.PopupCentered();
        GD.Print($"[unsaved] {doing}: asked");
    }

    // The answer as a task (start screen tiles that build a blank map); false = cancelled.
    Task<bool> AskUnsavedAsync(string doing)
    {
        var t = new TaskCompletionSource<bool>();
        AskUnsaved(doing, () => t.TrySetResult(true));   // Cancel: the task never ends and is collected with its caller
        return t.Task;
    }

    async Task UnsavedSaveThen(string target, Action go)
    {
        bool ok = false;
        await BusyRunSync("Saving map", () => ok = SaveTo(target), System.IO.Path.GetFileName(target));
        if (!ok) { Notify("The map could not be saved, so nothing was closed.", LogError); return; }
        UnsavedSaved();
        go();
    }

    // The window's own ✕ and Alt+F4: the engine must not end the program while the question is open.
    void AskThenQuit(string why)
    {
        GetTree().AutoAcceptQuit = false;
        AskUnsaved("Quit Rust Build", () => FastQuit(why));
    }
}
