using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Rust moved the origin of some monuments down (2026): everything inside the prefab now sits at local y = +shift, so a
// map saved before the update stores positions `shift` metres too high for the current prefab. The server spawns map
// prefabs exactly where the file says (World.SpawnPrefab with World.Cached = true: no terrain placement, no correction),
// so on old maps these monuments float in the game as well. Newly generated / re-saved maps are right.
// Measured on real maps: median ground in a 40 m disc around the origin, old maps vs new maps (identical terrain stamps):
//   nuclear_missile_silo 0.2 → 46.2 m, military_tunnel_1 20.6 → 70.5 m, cave_large_sewers_hard 3.0 → 33.1 m;
// the shift equals the prefab's new group offset (Exterior / Props / Rocks at local y = 46 / 50 / 30).
// The editor never moves them on its own: opening such a map offers "Fix" (one undo step), Tools ▸ Generation ▸ Fix Moved
// Monument Origins and Double Check list them.
public partial class Main
{
    sealed record Repivot(float Shift, float NewGround);
    static readonly Dictionary<string, Repivot> RepivotedMonuments = new(System.StringComparer.OrdinalIgnoreCase)
    {
        ["assets/bundled/prefabs/autospawn/monument/medium/nuclear_missile_silo.prefab"] = new(46f, 46.2f),
        ["assets/bundled/prefabs/autospawn/monument/large/military_tunnel_1.prefab"] = new(50f, 70.5f),
        ["assets/bundled/prefabs/autospawn/monument/cave/cave_large_sewers_hard.prefab"] = new(30f, 33.1f),
    };

    // median (terrain − origin) over a 40 m disc around the instance origin
    float MoGroundAboveOrigin(Inst ins)
    {
        var o = ins.Node.GlobalPosition;
        var l = new List<float>();
        for (float dx = -40f; dx <= 40f; dx += 4f)
            for (float dz = -40f; dz <= 40f; dz += 4f)
                if (dx * dx + dz * dz <= 1600f) l.Add(HeightAt(o.X + dx, o.Z + dz) - o.Y);
        l.Sort();
        return l[l.Count / 2];
    }

    // Instances still at the old origin: (instance, shift metres, measured ground above origin)
    List<(Inst ins, float shift, float ground)> FindMovedOrigins()
    {
        var res = new List<(Inst, float, float)>();
        if (_heightRaw == null) return res;
        float half = _heightSize * 0.5f;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            var p = InstPath(ins);
            if (p == null || !RepivotedMonuments.TryGetValue(p, out var rp)) continue;
            var o = ins.Node.GlobalPosition;
            if (Mathf.Abs(o.X) > half || Mathf.Abs(o.Z) > half) continue;
            float sy = ins.Node.GlobalTransform.Basis.Y.Length();
            float g = MoGroundAboveOrigin(ins) / System.Math.Max(sy, 0.01f);
            if (g < rp.NewGround - rp.Shift * 0.5f) res.Add((ins, rp.Shift, g));   // nearer the old ground level than the new one
        }
        return res;
    }

    IUndoable MovedOriginOp(Inst ins, float shift)
    {
        var before = ins.Node.GlobalTransform;
        var after = before; after.Origin -= before.Basis.Y * shift;   // along the prefab's own up axis (× its Y scale)
        ins.Node.GlobalTransform = after; ins.Modified = true;
        return new TransformOp(this, ins, before, after);
    }

    int FixMovedOrigins(List<(Inst ins, float shift, float ground)> list)
    {
        var ops = new List<IUndoable>();
        foreach (var (ins, shift, _) in list) if (InstAlive(ins)) ops.Add(MovedOriginOp(ins, shift));
        if (ops.Count == 0) return 0;
        Push(new CompositeOp(ops.Count == 1 ? "fix moved monument origin" : $"fix moved monument origins ({ops.Count})", ops));
        if (_selected != null) SelectNoRebuild(_selected);
        GD.Print($"[movedorigin] moved {ops.Count} monument(s) down to Rust's new origin");
        if (_status != null) _status.Text = $"Moved {ops.Count} monument(s) down to Rust's new origin (Ctrl+Z undoes).";
        return ops.Count;
    }

    string MovedOriginsText(List<(Inst ins, float shift, float ground)> list)
        => $"This map was saved before Rust moved the origin of {list.Count} monument{(list.Count == 1 ? "" : "s")}:\n"
           + string.Join("\n", list.Take(12).Select(m => $"  • {System.IO.Path.GetFileNameWithoutExtension(InstPath(m.ins))} at ({System.Math.Round(m.ins.Node.GlobalPosition.X) + 0:F0}, {System.Math.Round(-m.ins.Node.GlobalPosition.Z) + 0:F0}) — {m.shift:F0} m too high"))
           + (list.Count > 12 ? $"\n  … and {list.Count - 12} more" : "")
           + "\n\nThe current game spawns them where the map says, so they float above the ground in Rust too."
           + "\nFix moves each one down by the amount Rust changed (one undo step). You can also do it later from Tools ▸ Generation ▸ Fix Moved Monument Origins or Double Check.";

    ConfirmationDialog _moDlg;
    void ShowMovedOriginsDialog(List<(Inst ins, float shift, float ground)> list)
    {
        if (_moDlg != null && GodotObject.IsInstanceValid(_moDlg)) _moDlg.QueueFree();
        _moDlg = new ConfirmationDialog { Title = "Moved monument origins", DialogText = MovedOriginsText(list), OkButtonText = "Fix", CancelButtonText = "Not now", DialogAutowrap = true, Size = new Vector2I(620, 0) };
        var keep = list;
        _moDlg.Confirmed += () => { FixMovedOrigins(keep); _moDlg.QueueFree(); };
        _moDlg.Canceled += () => _moDlg.QueueFree();
        AddChild(_moDlg);
        _moDlg.PopupCentered();
    }

    // Tools ▸ Generation ▸ Fix Moved Monument Origins…
    void ShowMovedOrigins()
    {
        if (_heightRaw == null) return;
        var list = FindMovedOrigins();
        if (list.Count == 0) { ShowNotice("Moved monument origins", "No monuments with Rust's old origin on this map (nuclear missile silo, military tunnel, large sewer cave)."); return; }
        if (CoopViewOnly) { CoopViewOnlyFlash("Editing is off: you are view-only."); return; }
        ShowMovedOriginsDialog(list);
    }

    // Hook (ReloadMapAsync, after the map is shown): offer the fix, never move them silently.
    void MovedOriginsOnLoad()
    {
        if (CoopViewOnly || _coopClient) return;   // the host's map: the host decides
        var list = FindMovedOrigins();
        if (list.Count == 0) return;
        GD.Print($"[movedorigin] {list.Count} monument(s) at Rust's old origin: " + string.Join(", ", list.Select(m => $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(m.ins))} ground {m.ground:F1} m shift {m.shift:F0} m")));
        Callable.From(() => ShowMovedOriginsDialog(list)).CallDeferred();
    }

    // Hook (DoubleCheck.DcCheckPrefabs, monuments): a monument at the old origin is reported as its own kind.
    bool DcMovedOrigin(Inst ins, Vector3 at, string name, List<DcIssue> res)
    {
        var p = InstPath(ins);
        if (p == null || !RepivotedMonuments.TryGetValue(p, out var rp)) return false;
        float sy = System.Math.Max(ins.Node.GlobalTransform.Basis.Y.Length(), 0.01f);
        if (MoGroundAboveOrigin(ins) / sy >= rp.NewGround - rp.Shift * 0.5f) return false;
        res.Add(new DcIssue { Kind = "moved origin", Ins = ins, Amount = rp.Shift, At = at, Name = name + " (saved before Rust moved its origin)" });
        return true;
    }

    // Hook (DoubleCheck.DcFixPrefab)
    int DcFixMovedOrigin(DcIssue i)
    {
        if (!InstAlive(i.Ins)) return 0;
        Push(MovedOriginOp(i.Ins, i.Amount));
        i.Fixed = true;
        return 1;
    }
}
