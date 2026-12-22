using Godot;
using AssetStudio;
using Vector3 = Godot.Vector3;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// rail36: Train Test ▸ Instant check and no false collisions on the game's own monuments.
//   • Instant check: the whole check without the animated drive (progress + Cancel, same results list and Auto fix).
//   • The game's train only stops for what its front / rear TriggerTrainCollisions see: colliders on the trigger's
//     interestLayers, never triggers, never "Railway" objects. The installed bundles carry no TriggerTrainCollisions (the
//     TrainCar fields point nowhere), so the layer list in SimTrain24 stays; a bundle that has them is read. A monument or tunnel
//     piece from the game (autospawn prefabs: trainyard, stations, tunnels, harbours…) is laid out by the game's level
//     designers around its own tracks: its platforms, buffers, parked wagons, signals and the walls behind its track ends
//     are where they belong (trains stop at buffers and parked wagons in the game too). Its own parts are skipped while a
//     car of the train is on that prefab's own tracks; anything else (user prefabs, other monuments, terrain, a map rail
//     run through a monument) is still checked.
public partial class Main
{
    Button _trainTestInstant;

    static bool TrainTestInstantGamePrefab(string path) => path != null && path.StartsWith("assets/bundled/prefabs/autospawn/", StringComparison.OrdinalIgnoreCase);

    bool TrainTestInstantOwnPrefab(TrRun run, int car, Inst ins)
    {
        if (ins == null || car >= run.PoseGroups.Count) return false;
        foreach (int g in run.PoseGroups[car])
        {
            var gi = g >= 0 && g < run.Groups.Count ? run.Groups[g].Ins : null;
            if (gi == ins && TrainTestInstantGamePrefab(InstPath(ins))) return true;
        }
        return false;
    }

    // Terrain over the track. On a game monument's own tracks the ground is the monument's own design (its terrain stamp,
    // tunnel mouths with their rocks): pieces that dive under the ground are skipped, elsewhere only real contact counts
    // (no clearance margin, 0.5 m tolerance). Map rails and other tracks: unchanged (clearance margin, 5 cm).
    readonly Dictionary<int, bool> _trainTestInstantDive = new();
    bool TrainTestInstantTerrain(TrRun run, int car, int pi, TrCarSpec c, Transform3D xf, out Vector3 at)
    {
        at = default;
        bool own = false;
        if (car < run.PoseGroups.Count)
            foreach (int g in run.PoseGroups[car]) if (g >= 0 && g < run.Groups.Count && run.Groups[g].Ins is Inst gi && TrainTestInstantGamePrefab(InstPath(gi))) own = true;
        if (!own) { foreach (var p in c.Parts) if (TrPartTerrain(p, xf, run.Margin, out at)) return true; return false; }
        if (run != _trainTestInstantDiveRun) { _trainTestInstantDive.Clear(); _trainTestInstantDiveRun = run; }
        if (!_trainTestInstantDive.TryGetValue(pi, out bool dive))
        {
            var s = run.Sp[pi]; dive = false;
            for (int i = 0; i < s.S.Length && !dive; i += 4) if (s.S[i].Y < TrTerrainBilinear(s.S[i].X, s.S[i].Z) - 1.5f && !TrHole(s.S[i].X, s.S[i].Z)) dive = true;
            _trainTestInstantDive[pi] = dive;
        }
        if (dive || RailBigMapsDive(run, car)) return false;   // rail54: also the tunnel track the car itself is on (the engine may still be on the map rail)
        foreach (var p in c.Parts)
        {
            int nz = Math.Max(1, Mathf.CeilToInt(p.Half.Z * 2f));
            for (int iz = 0; iz <= nz; iz++)
                for (int ix = -2; ix <= 2; ix++)
                {
                    var q = xf * new Vector3(p.O.X + p.Half.X * ix * 0.5f, p.O.Y - p.Half.Y, p.O.Z - p.Half.Z + p.Half.Z * 2f * iz / nz);
                    if (Mathf.Abs(q.X) > _heightSize * 0.5f || Mathf.Abs(q.Z) > _heightSize * 0.5f) continue;
                    float th = TrTerrainBilinear(q.X, q.Z);
                    if (th <= q.Y + 0.5f || TrHole(q.X, q.Z)) continue;
                    at = new Vector3(q.X, th, q.Z); return true;
                }
        }
        return false;
    }
    TrRun _trainTestInstantDiveRun;

    // union of the cars' TriggerTrainCollisions interestLayers; 0 = none found (fall back to the old layer list)
    readonly Dictionary<string, uint> _trainTestInstantMasks = new(StringComparer.OrdinalIgnoreCase);
    uint TrainTestInstantGameMask(List<TrCarSpec> cars)
    {
        uint m = 0;
        foreach (var c in cars)
        {
            if (!_trainTestInstantMasks.TryGetValue(c.Path, out uint cm))
            {
                cm = 0;
                foreach (var (g, mb, cls) in TrScan(c.Path))
                    if (SimFields(mb)?["interestLayers"] is System.Collections.Specialized.OrderedDictionary il && il.Contains("m_Bits")) cm |= Convert.ToUInt32(il["m_Bits"]);
                _trainTestInstantMasks[c.Path] = cm;
                if (cm != 0) GD.Print($"[trainsim] {System.IO.Path.GetFileNameWithoutExtension(c.Path)}: TriggerTrainCollisions interestLayers 0x{cm:X8}");
            }
            m |= cm;
        }
        return m;
    }

    // TrUi hook: the Instant check button in the run row
    void TrainTestInstantUi(HBoxContainer row)
    {
        _trainTestInstant = new Button { Text = "Instant check", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Check every rail right away without watching the train drive: the same collisions, near misses and Auto fix, as fast as possible (Cancel stops it)" };
        _trainTestInstant.Pressed += () => { if (_tr != null) TrStop("cancelled"); else TrainTestInstantRun(); };
        row.AddChild(_trainTestInstant);
    }

    string TrainTestInstantRun()
    {
        bool anim = _trOptAnim; _trOptAnim = false;
        string r = TrStart(-1);
        _trOptAnim = anim;
        if (_tr != null) { _tr.Instant = true; _tr.What = "all rails, instant check"; }
        TrUiRefresh();
        return r;
    }

    // TrUiRefresh hook
    void TrainTestInstantSync(bool running) { if (_trainTestInstant != null && GodotObject.IsInstanceValid(_trainTestInstant)) _trainTestInstant.Visible = !running; }
}
