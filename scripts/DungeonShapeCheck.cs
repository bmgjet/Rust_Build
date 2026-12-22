using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// dungeon47: sewer pieces checked by their real shape where they end up. Every visible LOD0 mesh vertex of a placed piece
// (world transform, so a moved / turned group is checked where it is now) against the terrain under it: a vertex less
// than `cover` under the ground pokes out. Manhole shafts (ladder piece above its tube) and trigger volumes reach the
// surface on purpose and are left out.
public partial class Main
{
    readonly Dictionary<string, Vector3[]> _dungeonShapeCheckVerts = new(System.StringComparer.OrdinalIgnoreCase);

    // piece-local (Godot) vertices of a placed prefab node, LOD0 only, thinned to ≤ 6000
    Vector3[] DungeonShapeCheckLocalVerts(Inst ins)
    {
        string p = InstPath(ins) ?? "";
        if (_dungeonShapeCheckVerts.TryGetValue(p, out var have)) return have;
        var inv = ins.Node.GlobalTransform.AffineInverse();
        var list = new List<Vector3>(); var seen = new HashSet<(int, int, int)>();
        foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || mi.Mesh == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || IsOverlayMesh(mi)) continue;
            string nm = mi.Name.ToString();
            if (nm.Contains("LOD1") || nm.Contains("LOD2") || nm.Contains("LOD3")) continue;
            var xf = inv * mi.GlobalTransform;
            for (int sfc = 0; sfc < mi.Mesh.GetSurfaceCount(); sfc++)
                foreach (var v in mi.Mesh.SurfaceGetArrays(sfc)[(int)Mesh.ArrayType.Vertex].AsVector3Array())
                {
                    var l = xf * v;
                    if (seen.Add((Mathf.RoundToInt(l.X * 4), Mathf.RoundToInt(l.Y * 4), Mathf.RoundToInt(l.Z * 4)))) list.Add(l);   // 25 cm
                }
        }
        if (p.Equals(DgLadderPath, System.StringComparison.OrdinalIgnoreCase)) list.RemoveAll(v => v.Y > 4.9f);   // the shaft + ground disc are the manhole
        var arr = list.ToArray();
        if (arr.Length > 6000) { int step = arr.Length / 6000 + 1; arr = arr.Where((_, i) => i % step == 0).ToArray(); }
        if (arr.Length > 0) _dungeonShapeCheckVerts[p] = arr;   // not cached while the meshes may still be loading
        return arr;
    }

    static bool DungeonShapeCheckSkip(string p) => p == null || p == DgTerrainTrig || p == DgWaterTrig || p == DgBlendPath || p == DgInvisCol;

    // worst piece-vertex lack of cover: > 0 = that many metres short of `cover` under the ground (at = the vertex, Godot)
    float DungeonShapeCheckLack(Inst ins, float cover, out Vector3 at)
    {
        at = default; float worst = float.MinValue;
        var vs = DungeonShapeCheckLocalVerts(ins);
        var xf = ins.Node.GlobalTransform;
        foreach (var v in vs)
        {
            var w = xf * v;
            float lack = w.Y + cover - HeightAt(w.X, w.Z);
            if (lack > worst) { worst = lack; at = w; }
        }
        return worst;
    }

    // pieces of a sewer / dungeon group with any part less than `cover` under the ground
    List<(Inst ins, float lack, Vector3 at)> DungeonShapeCheckExposed(IEnumerable<Inst> pieces, float cover)
    {
        var res = new List<(Inst, float, Vector3)>();
        if (_heightRaw == null) return res;
        foreach (var ins in pieces)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins);
            if (DungeonShapeCheckSkip(p)) continue;
            float l = DungeonShapeCheckLack(ins, cover, out var at);
            if (l > 0f) res.Add((ins, l, at));
        }
        return res;
    }

    // DgBuild hooks: why nothing was placed / pieces still out of the ground after the build (should be none)
    string DungeonShapeCheckEmpty(DgLayout L) => L.Mask.Count == 0 && L.Warnings.Count > 0 ? "not built: " + (L.Warnings.FirstOrDefault(w => w.StartsWith("no part")) ?? L.Warnings[0]) : "nothing to place (piece set not found in the game files)";
    string DungeonShapeCheckNote(List<Inst> made, DgSettings s)
    {
        if (s.Set != 2) return "";
        var e = DungeonShapeCheckExposed(made, 0f);
        _dungeonShapeCheckLastPoke = e.Count;
        return e.Count == 0 ? "" : $"; warning: {e.Count} pieces reach out of the ground ({string.Join(", ", e.OrderByDescending(t => t.lack).Take(3).Select(t => $"({t.at.X:0}, {-t.at.Z:0}) {t.lack:0.0} m"))})";
    }
    int _dungeonShapeCheckLastPoke;

    // ---------------------------------------------------------------- inspector: a moved / turned sewer still under the ground?
    VBoxContainer _dungeonShapeCheckBox; Label _dungeonShapeCheckLbl; Button _dungeonShapeCheckShow; Vector3 _dungeonShapeCheckWorst;
    (Inst sel, int undo, int top, Transform3D xf, int n) _dungeonShapeCheckSig;

    void DungeonShapeCheckRow(VBoxContainer vb)
    {
        _dungeonShapeCheckBox = new VBoxContainer { Name = "SewerGroundBox", Visible = false };
        _dungeonShapeCheckBox.AddThemeConstantOverride("separation", 4);
        _dungeonShapeCheckBox.AddChild(new HSeparator());
        _dungeonShapeCheckLbl = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _dungeonShapeCheckBox.AddChild(_dungeonShapeCheckLbl);
        _dungeonShapeCheckShow = new Button { Text = "Show the highest one", FocusMode = Control.FocusModeEnum.None, TooltipText = "Move the camera to the sewer piece that reaches furthest out of the ground" };
        _dungeonShapeCheckShow.Pressed += () => FocusEntity(_dungeonShapeCheckWorst, 25f);
        _dungeonShapeCheckBox.AddChild(_dungeonShapeCheckShow);
        vb.AddChild(_dungeonShapeCheckBox);
        var t = new Godot.Timer { WaitTime = 0.5, Autostart = true };
        t.Timeout += DungeonShapeCheckInspTick;
        _dungeonShapeCheckBox.AddChild(t);
    }

    // the sewer the selected piece belongs to: its group, else every sewer piece within 250 m
    List<Inst> DungeonShapeCheckGroupOf(Inst sel)
    {
        if (sel.GroupId != 0) return instances.Where(i => i.GroupId == sel.GroupId && InstAlive(i)).ToList();
        var c = sel.Node.GlobalPosition;
        return instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").StartsWith(DgSewerRoot) && i.Node.GlobalPosition.DistanceSquaredTo(c) < 250f * 250f).ToList();
    }

    void DungeonShapeCheckInspTick()
    {
        if (_dungeonShapeCheckBox == null || !IsInstanceValid(_dungeonShapeCheckBox)) return;
        var sel = InstAlive(_selected) && _selected.Node.IsInsideTree() ? _selected : null;
        bool sewer = sel != null && ((InstPath(sel) ?? "").StartsWith(DgSewerRoot) || sel.GroupId != 0 && _customGroupNames.TryGetValue(sel.GroupId, out var nm) && nm == "sewer");
        _dungeonShapeCheckBox.Visible = sewer && _heightRaw != null;
        if (!_dungeonShapeCheckBox.Visible) { _dungeonShapeCheckSig = default; return; }
        var sig = (sel, _undoStack.Count, _undoTop, sel.Node.GlobalTransform, _selection.Count);
        if (sig.Equals(_dungeonShapeCheckSig)) return;
        _dungeonShapeCheckSig = sig;
        var group = DungeonShapeCheckGroupOf(sel).Where(i => (InstPath(i) ?? "").StartsWith(DgSewerRoot) || (InstPath(i) ?? "") == DgCubePath).ToList();
        var e = DungeonShapeCheckExposed(group, 0f);
        _dungeonShapeCheckShow.Visible = e.Count > 0;
        if (e.Count == 0)
        {
            _dungeonShapeCheckLbl.Modulate = new Color(0.7f, 1f, 0.75f);
            _dungeonShapeCheckLbl.Text = $"Sewer: all {group.Count} pieces are under the ground.";
            return;
        }
        var w = e.OrderByDescending(t => t.lack).First(); _dungeonShapeCheckWorst = w.at;
        _dungeonShapeCheckLbl.Modulate = new Color(1f, 0.75f, 0.45f);
        _dungeonShapeCheckLbl.Text = $"Sewer: {e.Count} of {group.Count} pieces reach out of the ground (up to {w.lack:0.0} m), e.g. at " + string.Join(", ", e.OrderByDescending(t => t.lack).Take(3).Select(t => $"({t.at.X:0}, {-t.at.Z:0})")) + ". Move or turn it back, lower it, or raise the ground there.";
    }
}
