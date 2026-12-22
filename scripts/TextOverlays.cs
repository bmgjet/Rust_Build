using Godot;
using System.Linq;

namespace RustBuild;

// View ▸ Overlays text toggles for in-world labels: monument marker names (the blue pin's name), NPC spawner labels
// ("NPC Spawner / Scientist …") and — already there — the name tags on prefabs without models (spawners, sounds,
// triggers). Saved in the prefs ([view] markerNames / npcLabels); default on (the old behaviour).
public partial class Main
{
    bool _ovMarkerNames = true, _ovNpcLabels = true;

    void TextOvLoadPrefs(ConfigFile cf)
    {
        _ovMarkerNames = (bool)cf.GetValue("view", "markerNames", true);
        _ovNpcLabels = (bool)cf.GetValue("view", "npcLabels", true);
    }
    void TextOvSavePrefs(ConfigFile cf)
    {
        cf.SetValue("view", "markerNames", _ovMarkerNames);
        cf.SetValue("view", "npcLabels", _ovNpcLabels);
    }

    public void SetMarkerNamesShown(bool on)
    {
        _ovMarkerNames = on;
        foreach (var en in _monEntries) if (en.Marker && MonEntryLive(en)) SyncMarkerViz(en.Ins);
        SavePrefs();
        GD.Print($"[textov] marker names {(on ? "ON" : "OFF")}");
    }

    public void SetNpcLabelsShown(bool on)
    {
        _ovNpcLabels = on;
        foreach (var p in _npcProx) if (p.Lbl != null && GodotObject.IsInstanceValid(p.Lbl)) p.Lbl.Visible = on;
        SavePrefs();
        GD.Print($"[textov] NPC spawner labels {(on ? "ON" : "OFF")}");
    }
}
