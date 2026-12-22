using Godot;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// misc24: invisible colliders you can see.
// invisible_collider has no mesh (its prefab root is even inactive): a library-placed one was a bare box node that was hidden unless
// View ▸ Show Volumes was on when it was placed (it was never in the Show Volumes list, so the toggle never showed it, and clicks
// never picked it: picking reads the node's children); a map-loaded one only had the Show Volumes box. Now every invisible collider draws the translucent volume box at its collider's real
// size while View ▸ Show Gizmos (default on) or Show Volumes is on, so it can be seen, clicked, boxed and resized. Other trigger
// volumes keep Show Volumes; library-placed ones now follow that toggle too. (vol25: superseded by InvisiblePrefabs.cs for every mesh-less prefab.)
public partial class Main
{
    readonly Dictionary<string, (Vector3 c, Vector3 s)> _volBox = new();
    // The prefab's box collider (centre, size) in the prefab root's space; the unit cube when it has none (the instance scale is the size).
    (Vector3 c, Vector3 s) VolPrefabBox(string path)
    {
        if (_volBox.TryGetValue(path, out var b)) return b;
        b = (Vector3.Zero, Vector3.One);
        try
        {
            var root = ResolveDataGo(path);
            if (root != null) foreach (var t in ReadColliderTemplates(root)) if (t.Kind == 0) { b = (t.Center, t.Size); break; }
        }
        catch (System.Exception ex) { GD.PrintErr($"[volumes] {path}: {ex.Message}"); }
        return _volBox[path] = b;
    }

    // vol25: every prefab with nothing to draw gets its collider-shaped dummy (InvisiblePrefabs.cs), invisible colliders included.
    void InvisibleCollidersVolApply(Inst ins) => InvisiblePrefabsApply(ins);
    void InvisibleCollidersVolSync() => InvisiblePrefabsSync();

    // New instances (placed, pasted, loaded, generated) get their box as they appear: a few thousand checked per frame.
    int _invisibleCollidersVolScan; Inst _invisibleCollidersVolFirst; bool _invisibleCollidersVolGz = true, _invisibleCollidersVolVv, _invisibleCollidersVolPlay;
    void InvisibleCollidersVolTick()
    {
        if (_volumesVisible != _invisibleCollidersVolVv || _gizmosShown != _invisibleCollidersVolGz || _playMode != _invisibleCollidersVolPlay) { _invisibleCollidersVolVv = _volumesVisible; _invisibleCollidersVolGz = _gizmosShown; _invisibleCollidersVolPlay = _playMode; InvisibleCollidersVolSync(); return; }
        var first = instances.Count > 0 ? instances[0] : null;
        if (instances.Count < _invisibleCollidersVolScan || first != _invisibleCollidersVolFirst) { _invisibleCollidersVolScan = 0; _invisibleCollidersVolFirst = first; InvisiblePrefabsPrune(); }
        int end = System.Math.Min(instances.Count, _invisibleCollidersVolScan + 4000);
        for (int i = _invisibleCollidersVolScan; i < end; i++) InvisibleCollidersVolApply(instances[i]);
        _invisibleCollidersVolScan = end;
    }

    void InvisibleCollidersInit()
    {
        AddChild(new ServerSpawnsTicker { Name = "Misc24Ticker", OnTick = _ => { InvisibleCollidersVolTick(); SmoothBrushHitchGcTick(); } });   // SmoothBrushHitchGcTick: SmoothBrushHitch.cs
    }
}
