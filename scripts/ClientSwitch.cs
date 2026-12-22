using Godot;
using System;
using RustBuild.Core;

namespace RustBuild;

// Changing the Rust client folder in a running editor (start screen and Settings ▸ Set Client Folder, the generator window).
// Everything the editor shows comes from the client: prefabs, textures, materials, the string pool, the prefab library. Hundreds of
// caches hold parts of it, so the editor starts itself again with the new folder and opens the same map at the same view.
public partial class Main
{
    const string ClientSwitchCamEnv = "RUSTBUILD_REOPEN_CAM";

    static bool SameFolder(string a, string b)
    {
        try { return string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch { return a == b; }
    }

    void ClientSwitchTo(string folder)
    {
        if (SameFolder(folder, ClientRoot)) { Notify("That Rust client folder is already loaded.", LogNotice); return; }
        if (BusyActive || MapLoading) { Notify("Wait until the current operation is finished, then set the client folder again.", LogWarn); return; }
        string kind = ClientLayout.IsFerrite(folder) ? "Ferrite" : "Unity";
        bool hasFile = !string.IsNullOrEmpty(MapFile) && System.IO.File.Exists(MapFile);
        bool edited = _world != null && (_cbe == null ? _undoTop > 0 : _undoTop != _cbe.SavedUndo);
        if (!edited) { ClientSwitchGo(folder, hasFile ? MapFile : null); return; }

        bool canSave = _cbe == null && !_coopClient && !string.IsNullOrEmpty(MapFile) && !IsScenePath(MapFile);
        string name = _cbe != null ? _cbe.Name : hasFile ? System.IO.Path.GetFileName(MapFile) : "The open map";
        string saved = canSave ? MapFile.Replace(".map", "_edited.map") : null;   // the same file File ▸ Save writes
        var d = new ConfirmationDialog
        {
            Title = "Change Rust client folder",
            DialogText = $"Rust Build reloads with the {kind} client in\n{folder}\n\n{name} has been edited. "
                + (canSave ? $"Save it as {System.IO.Path.GetFileName(saved)} first?" : "Changes that are not saved will be lost: press Cancel to save them first."),
            OkButtonText = canSave ? "Save and reload" : "Reload without saving",
        };
        if (canSave) d.AddButton("Reload without saving", true, "nosave");
        AddChild(d);
        d.Canceled += d.QueueFree;
        d.CustomAction += _ => { d.QueueFree(); ClientSwitchGo(folder, hasFile ? MapFile : null); };
        d.Confirmed += () =>
        {
            d.QueueFree();
            if (!canSave) { ClientSwitchGo(folder, hasFile ? MapFile : null); return; }
            bool ok = false;
            try { ok = SaveTo(saved); } catch (Exception e) { GD.PrintErr("[client] save: " + e.Message); }
            if (!ok) { Notify("The map could not be saved, so the client folder was not changed.", LogError); return; }
            ClientSwitchGo(folder, saved);
        };
        d.PopupCentered();
    }

    void ClientSwitchGo(string folder, string reopen)
    {
        string old = ClientRoot;
        ClientRoot = folder;
        if (!SaveClientRoot(true)) { ClientRoot = old; Notify("The client folder could not be saved to the settings.", LogError); return; }
        System.Environment.SetEnvironmentVariable(TexCheckReopenEnv, reopen ?? "");
        if (reopen != null && _cam != null)
        {
            var p = _cam.GlobalPosition; var r = _cam.GlobalRotationDegrees;
            System.Environment.SetEnvironmentVariable(ClientSwitchCamEnv, FormattableString.Invariant($"{p.X} {p.Y} {p.Z} {r.Y} {r.X}"));
        }
        GD.Print($"[client] set to {folder}: reloading{(reopen != null ? " with " + System.IO.Path.GetFileName(reopen) : "")}");
        FastQuit("client folder", true);   // FastQuit.cs
    }

    // Tail of TexCheckReopen: the view the map was left at.
    void ClientSwitchCamera()
    {
        string s = System.Environment.GetEnvironmentVariable(ClientSwitchCamEnv);
        System.Environment.SetEnvironmentVariable(ClientSwitchCamEnv, null);
        if (string.IsNullOrEmpty(s)) return;
        var v = s.SplitFloats(" ", false);
        if (v.Length != 5 || _cam == null) return;
        _yaw = Mathf.DegToRad(v[3]); _pitch = Mathf.DegToRad(v[4]);
        _cam.GlobalPosition = new Vector3(v[0], v[1], v[2]); _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
    }
}
