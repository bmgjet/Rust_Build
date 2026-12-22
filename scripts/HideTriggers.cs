using Godot;
using System;
using System.Collections.Generic;

namespace RustBuild;

// View ▸ Hide Trigger Prefabs: the see-through shapes of trigger prefabs (terrain / water triggers, zones, other trigger
// volumes: InvisiblePrefabs.cs kind "trigger" or "trigger" in the name) and of prevent-building volumes (kind 0: the
// prevent_building prefabs and colliders on the Prevent_Building layer) hide while the other volume shapes (solid
// colliders, spawn points) stay; hidden shapes are not clicked. Saved in the prefs ([view] hideTriggers); the map is not changed.
//
// View ▸ Game View Distances: LOD switches and cull distances as the game draws them at its highest settings, so a prefab
// that would vanish in game vanishes here too. The game's client rules (LODComponent / MeshLOD / RendererLOD / TreeLOD /
// LODMasterMesh): the distance is camera -> the LOD object's position, never scaled by the object's size or scale (a cube
// scaled to 100 m still switches by its pivot); a state starts at min(500, distance × quality) with Mesh Quality and Tree
// Quality at their maximum 200 (× 2 for LOD steps and for the final cull); a TreeLOD's last state starts at its own
// distance; a monument HLOD takes over at min(500, its distance); everything else draws to the maximum draw distance
// (graphics.drawdistance 2500 m). Off = the editor's own distances (LOD distance, detail, category maximums, never closer
// than 150 m for placed prefabs). Saved in the prefs ([view] gameDistances).
public partial class Main
{
    bool _hideTrig, _gameDist;
    const float GameQuality = 2f, GameLodCap = 500f, GameDrawDist = 2500f;
    ServerSpawnsTicker _hideTriggersTicker;
    readonly Dictionary<long, float> _lodTree = new();   // Lod.cs: TreeLOD renderer -> its last state's distance

    void LoadPrefsView(ConfigFile cf)
    {
        _hideTrig = (bool)cf.GetValue("view", "hideTriggers", false);
        _gameDist = (bool)cf.GetValue("view", "gameDistances", false);
        _fxPref = _fxEnabled = (bool)cf.GetValue("view", "effects", true);
        if (_hideTriggersTicker == null) Callable.From(HideTriggersInit).CallDeferred();
    }
    void SavePrefsView(ConfigFile cf)
    {
        cf.SetValue("view", "hideTriggers", _hideTrig);
        cf.SetValue("view", "gameDistances", _gameDist);
        cf.SetValue("view", "effects", _fxPref);
    }

    void HideTriggersInit()
    {
        if (_hideTriggersTicker != null) return;
        _hideTriggersTicker = new ServerSpawnsTicker { Name = "View28Ticker", OnTick = _ => HideTriggersTick() };
        AddChild(_hideTriggersTicker);
    }

    void HideTriggersTick()
    {
        if (_gameDist && _cam != null && _cam.Far > GameDrawDist) _cam.Far = GameDrawDist;   // other code resets Far from the view distance
    }

    // ---------- Hide Trigger Prefabs ----------
    static bool HideTriggersIsTrigger(int kind, string path) => kind == 1 || kind == 0 || (path != null && System.IO.Path.GetFileNameWithoutExtension(path).Contains("trigger", StringComparison.OrdinalIgnoreCase));

    public void SetHideTriggers(bool on)
    {
        _hideTrig = on;
        InvisiblePrefabsSync();
        SavePrefs();
        GD.Print($"[view] hide trigger prefabs={on}");
    }

    // ---------- Game View Distances ----------
    public void SetGameDistances(bool on)
    {
        _gameDist = on;
        HideTriggersInit();
        if (_cam != null) _cam.Far = on ? Math.Min(_viewDistance, GameDrawDist) : _viewDistance;
        GfxApplyDetail();   // every placed prefab's ranges again (PerfApplyRange -> GameDistRange while on)
        SavePrefs();
        if (on && !_perf.LodOn) Notify("Game View Distances: the game's lower-detail models need Preferences ▸ Graphics ▸ Game LOD (then reopen the map). Cull distances apply now.");
        GD.Print($"[view] game view distances={on}");
    }

    // Distance where a game LOD state starts (unscaled state distance d).
    static float GameLodDist(float d, MeshInstance3D mi)
    {
        if (d <= 0f) return 0f;
        if (mi.Name.ToString().EndsWith("_HLOD")) return Math.Min(GameLodCap, d);                                // LODMasterMesh
        if (mi.HasMeta("lodt") && Math.Abs((float)mi.GetMeta("lodt") - d) < 1e-3f) return d;                       // TreeLOD last state
        return Math.Min(GameLodCap, d * GameQuality);                                                          // MeshLOD / RendererLOD / TreeLOD
    }

    // PerfApplyRange while Game View Distances is on. Same contract: true when the mesh got a draw distance.
    bool GameDistRange(MeshInstance3D mi)
    {
        bool lods = mi.HasMeta("lods"), hasLod = mi.HasMeta("lodr");
        if (lods && !_perf.LodOn) { mi.Visible = false; return false; }
        if (!hasLod && !mi.HasMeta("gfxvr") && mi.VisibilityRangeEnd > 0f) return false;   // someone else's range (volumes, overlays)
        float begin = 0f, end = 0f;
        if (hasLod && _perf.LodOn)
        {
            var v = (Vector2)mi.GetMeta("lodr");
            begin = GameLodDist(v.X, mi); end = GameLodDist(v.Y, mi);
            if (mi.HasMeta("lodfar")) end = Math.Max(end, (float)mi.GetMeta("lodfar"));   // FerriteLod.cs
            if (begin > 0f && mi.HasMeta("lodmin")) begin = Math.Max(begin, (float)mi.GetMeta("lodmin"));   // HLOD: measured from its bounds in game
        }
        if (lods) mi.Visible = end <= 0f || begin < end;
        mi.VisibilityRangeBegin = begin;
        mi.VisibilityRangeEnd = end;
        if (begin > 0f || end > 0f) mi.SetMeta("gfxvr", true); else if (mi.HasMeta("gfxvr")) mi.RemoveMeta("gfxvr");
        return end > 0f;
    }

}
