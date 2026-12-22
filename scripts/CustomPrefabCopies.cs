using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Custom prefab copies + groups (cprefab20):
//  * Bug "concrete_d_cube is in the wrong position relative to the rest": two lossy steps turning a node back into
//    Unity position / euler / scale. (1) GodotQuatToUnityEuler at x = ±90° (cubes stood on end) returned yaw ±90°
//    instead of y − z, and its snap band rounded x by up to 0.8°; (2) a mirrored prefab (negative scale, common on
//    modding cubes) lost its sign: Godot's rotation of a mirrored basis adds a 180° turn, so a cube with its pivot on
//    a face came back flipped to the other side of the pivot. UnityRotScale keeps the mirror as a negative X scale
//    (same matrix) and the euler conversion is exact (doubles). Used by custom prefab saves, region brushes and SaveTo.
//    Old files load unchanged; members saved with the wrong yaw cannot be repaired (only y − z was lost) — re-save them.
//  * Save Selection as Custom Prefab: "Group them together" (remembered) makes the selected prefabs one named group.
//    Placed custom prefabs are one group as before. Clicking a member selects the group (gizmo moves / turns / scales
//    it as one); double-click a member, or Inspector "Edit one", selects just that prefab; Inspector / Edit ▸ Group ▸
//    Ungroup breaks it. Groups (with names) are saved in the map's RustBuild data blob and restored on open; co-op
//    already syncs group membership with each prefab record.
public partial class Main
{
    // ---------------------------------------------------------------- transforms
    // Godot basis → Unity euler + scale that rebuild the same matrix (MapTransform: Rot * ScaledLocal(scale)).
    static void UnityRotScale(Basis b, out Vector3 euler, out Vector3 scale)
    {
        var s = new Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        if (b.Determinant() < 0f) { s.X = -s.X; b = new Basis(-b.X, b.Y, b.Z); }   // mirrored: keep it as a negative X scale
        euler = GodotQuatToUnityEuler(b.GetRotationQuaternion());
        scale = s;
    }

    // ---------------------------------------------------------------- "Group them together"
    bool _customPrefabCopiesGroupSel = true;
    void CustomPrefabCopiesLoadPrefs(ConfigFile cf) => _customPrefabCopiesGroupSel = (bool)cf.GetValue("custom", "groupSelection", true);
    void CustomPrefabCopiesSavePrefs(ConfigFile cf) => cf.SetValue("custom", "groupSelection", _customPrefabCopiesGroupSel);

    // Name dialog of Save Selection as Custom Prefab, with the group checkbox.
    void AskNameGroup(string title, string def, Action<string, bool> ok)
    {
        var d = new ConfirmationDialog { Title = title, OkButtonText = "Save" };
        var v = new VBoxContainer();
        v.AddChild(new Label { Text = "Name (folder/name saves into a sub-folder):" });
        var le = new LineEdit { Text = def, CustomMinimumSize = new Vector2(320, 0) };
        v.AddChild(le);
        var chk = new CheckBox { Name = "Cp20Group", Text = "Group them together", ButtonPressed = _customPrefabCopiesGroupSel,
            TooltipText = "The selected prefabs become one group: clicking any of them selects all of them, so they move, turn and scale as one.\nDouble-click a prefab of the group to edit it alone; Ungroup (Inspector or Ctrl+Shift+G) splits it again." };
        v.AddChild(chk);
        d.AddChild(v);
        d.RegisterTextEnter(le);
        AddChild(d);
        d.Confirmed += () =>
        {
            string n = le.Text; bool g = chk.ButtonPressed; d.QueueFree();
            if (g != _customPrefabCopiesGroupSel) { _customPrefabCopiesGroupSel = g; SavePrefs(); }
            ok(n, g);
        };
        d.Canceled += d.QueueFree;
        d.PopupCentered();
        le.GrabFocus(); le.SelectAll();
    }

    // Dialog callback (also the verifier's entry): save the selection, then group it when asked.
    void CustomPrefabCopiesSaveSelection(string name, List<Inst> sel, bool group, bool arm)
        => CustomPrefabCreateSaveFlow(name, null, sel, new CustomPrefabCopyOptions(), arm, group ? safe => CustomPrefabCopiesGroupAs(sel, safe) : null);

    // The listed prefabs become one named group (one undo step); the group is selected.
    int CustomPrefabCopiesGroupAs(List<Inst> list, string name, string undoLabel = null)
    {
        var live = (list ?? new List<Inst>()).Where(i => InstAlive(i) && i.Node.IsInsideTree() && BoatOf(i) == 0).Distinct().ToList();
        if (live.Count < 2) return 0;
        int gid = ++_groupCounter;
        var before = live.Select(i => (i, i.GroupId)).ToList();
        foreach (var i in live) i.GroupId = gid;
        string nm = System.IO.Path.GetFileName((name ?? "").Replace('\\', '/'));
        _customGroupNames[gid] = nm.Length > 0 ? nm : "group";
        Push(new GroupOp(this, before, gid, undoLabel));
        var prim = _selected != null && live.Contains(_selected) ? _selected : live[0];
        Select(prim);
        if (_status != null) _status.Text = $"Grouped {live.Count} prefabs as '{_customGroupNames[gid]}': click one to select the group, double-click to edit one alone.";
        GD.Print($"[prefabcopies] grouped {live.Count} prefab(s) as '{_customGroupNames[gid]}' (#{gid})");
        return gid;
    }

    int GroupSize(int gid) => gid == 0 ? 0 : instances.Count(i => i.GroupId == gid && InstAlive(i) && i.Node.IsInsideTree());
    string GroupLabel(int gid) => _customGroupNames.TryGetValue(gid, out var n) ? $"'{n}'" : $"#{gid}";

    // Main.cs click hook: a double-click on a group member selects just that prefab (to edit one part of a group).
    bool CustomPrefabCopiesMemberOnly(InputEventMouseButton lb, Inst hit)
    {
        if (lb == null || !lb.DoubleClick || hit == null || hit.GroupId == 0 || Input.IsKeyPressed(Key.Ctrl)) return false;
        CustomPrefabCopiesSelectOne(hit);
        return true;
    }

    void CustomPrefabCopiesSelectOne(Inst ins)
    {
        if (!InstAlive(ins)) return;
        _selection.Clear(); _selection.Add(ins); SetPrimaryBox(ins);
        if (_status != null && ins.GroupId != 0) _status.Text = $"Editing one prefab of group {GroupLabel(ins.GroupId)} — click it again later to select the whole group.";
    }

    void CustomPrefabCopiesUngroup()
    {
        var s = _selected;
        if (s == null || s.GroupId == 0) return;
        int gid = s.GroupId;
        var mem = instances.Where(i => i.GroupId == gid && InstAlive(i)).ToList();
        foreach (var i in mem) if (!_selection.Contains(i)) _selection.Add(i);
        UngroupSelection();
        if (_status != null) _status.Text = $"Ungrouped {mem.Count} prefabs (Ctrl+Z regroups).";
    }

    // ---------------------------------------------------------------- Inspector row
    HBoxContainer _grpRow; Label _grpLbl; Button _grpOneBtn, _grpUngroupBtn; string _grpKey; int _grpTick;

    // UiPassInit hook (after the snap row).
    void BuildGroupRow(VBoxContainer vb)
    {
        _grpRow = new HBoxContainer { Name = "InspGroupRow", Visible = false };
        _grpRow.AddThemeConstantOverride("separation", 4);
        _grpLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MouseFilter = Control.MouseFilterEnum.Stop,
            TooltipText = "Clicking any prefab of a group selects the whole group.\nDouble-click a prefab (or Edit one) to select only it; Ungroup splits the group (Ctrl+Z undoes)." };
        _grpOneBtn = new Button { Name = "GroupEditOne", Text = "Edit one", FocusMode = Control.FocusModeEnum.None, TooltipText = "Select only this prefab of the group (same as double-clicking it)." };
        _grpOneBtn.Pressed += () => { CustomPrefabCopiesSelectOne(_selected); _grpKey = null; };
        _grpUngroupBtn = new Button { Name = "GroupUngroup", Text = "Ungroup", FocusMode = Control.FocusModeEnum.None, TooltipText = "Split the group back into separate prefabs (Ctrl+Shift+G). One undo step." };
        _grpUngroupBtn.Pressed += () => { CustomPrefabCopiesUngroup(); _grpKey = null; };
        _grpRow.AddChild(_grpLbl); _grpRow.AddChild(_grpOneBtn); _grpRow.AddChild(_grpUngroupBtn);
        vb.AddChild(_grpRow);
        int at = _snapRow != null && _snapRow.GetParent() == vb ? _snapRow.GetIndex() + 1 : Math.Min(2, vb.GetChildCount() - 1);
        vb.MoveChild(_grpRow, at);
    }

    // UiInspectorTick hook.
    void GroupRowTick(Inst s)
    {
        if (_grpRow == null) return;
        bool show = s != null && s.GroupId != 0 && BoatOf(s) == 0;
        if (_grpRow.Visible != show) { _grpRow.Visible = show; _insp?.ResetSize(); }
        if (!show) return;
        string key = $"{s.GetHashCode()}|{s.GroupId}|{_selection.Count}";
        if (key == _grpKey && ++_grpTick % 30 != 0) return;
        _grpKey = key;
        int n = GroupSize(s.GroupId);
        bool one = _selection.Count == 1 && n > 1;
        _grpLbl.Text = $"Group {GroupLabel(s.GroupId)} ({n})" + (one ? " · editing one" : "");
        _grpOneBtn.Disabled = one || CoopViewOnly;
        _grpUngroupBtn.Disabled = CoopViewOnly;
    }

    // BuildGroupPanel hook (Edit ▸ Group ▸ Prefab Groups…): group / ungroup buttons + how groups behave.
    void GroupPanelRow(VBoxContainer box)
    {
        var hb = new HBoxContainer();
        var g = new Button { Text = "Group Selection" }; g.Pressed += GroupSelection; hb.AddChild(g);
        var u = new Button { Text = "Ungroup" }; u.Pressed += UngroupSelection; hb.AddChild(u);
        box.AddChild(hb);
        box.AddChild(new Label { Text = "Click one prefab of a group to select all of it; double-click to edit one alone.\nGroups are saved with the map.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) });
    }

    // ---------------------------------------------------------------- saved with the map (RustBuild data blob)
    // <group name="…">index:id index:id …</group> — indices into the saved prefab list (blocks / boat parts not included).
    int CustomPrefabCopiesGroupsWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        int n = 0;
        foreach (var g in instances.Where(i => i.GroupId != 0 && InstAlive(i) && BoatOf(i) == 0).GroupBy(i => i.GroupId))
        {
            var idx = new SortedDictionary<int, uint>();
            foreach (var ins in g) { int k = indexOf(ExtSavedPd(ins)); if (k >= 0) idx[k] = ins.Id; }
            if (idx.Count < 2) continue;
            var e = new XElement("group", string.Join(" ", idx.Select(kv => $"{kv.Key}:{kv.Value}")));
            if (_customGroupNames.TryGetValue(g.Key, out var nm)) e.SetAttributeValue("name", nm);
            root.Add(e); n++;
        }
        return n;
    }

    // LoadMapExt hook (byIndex = map index → placed instance).
    void CustomPrefabCopiesGroupsLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        int groups = 0;
        foreach (var g in root?.Elements("group") ?? Enumerable.Empty<XElement>())
        {
            var mem = new List<Inst>();
            foreach (var tok in ((string)g ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = tok.Split(':');
                if (!int.TryParse(p[0], out int k) || !byIndex.TryGetValue(k, out var ins) || ins.GroupId != 0) continue;
                if (p.Length > 1 && (!uint.TryParse(p[1], out uint id) || id != ins.Id)) continue;
                mem.Add(ins);
            }
            if (mem.Count < 2) continue;
            int gid = ++_groupCounter; groups++;
            foreach (var i in mem) i.GroupId = gid;
            if ((string)g.Attribute("name") is { Length: > 0 } nm) _customGroupNames[gid] = nm;
        }
        if (groups > 0) GD.Print($"[prefabcopies] {groups} prefab group(s) restored from the map");
    }

    // ---------------------------------------------------------------- verifier
    // The pre-fix conversion (kept only to show the error it made).
    static Vector3 CustomPrefabCopiesOldEuler(Godot.Quaternion qg)
    {
        float x = -qg.X, y = -qg.Y, z = qg.Z, w = qg.W;
        float xx = x * x, yy = y * y, zz = z * z;
        float m12 = 2f * (y * z - w * x), m10 = 2f * (x * y + w * z), m11 = 1f - 2f * (xx + zz), m02 = 2f * (x * z + w * y), m22 = 1f - 2f * (xx + yy);
        float ex, ey, ez;
        if (Mathf.Abs(m12) > 0.9999f) { ex = (m12 < 0f ? 1f : -1f) * (Mathf.Pi * 0.5f); float m01 = 2f * (x * y - w * z); ey = Mathf.Atan2(-m01, m22); ez = 0f; }
        else { ex = Mathf.Asin(Mathf.Clamp(-m12, -1f, 1f)); ey = Mathf.Atan2(m02, m22); ez = Mathf.Atan2(m10, m11); }
        return new Vector3(Norm360(Mathf.RadToDeg(ex)), Norm360(Mathf.RadToDeg(ey)), Norm360(Mathf.RadToDeg(ez)));
    }

    static Basis CustomPrefabCopiesBasis(Vector3 eul, Vector3 scl)
    {
        var b = new Basis(UnityEulerToGodot(eul.X, eul.Y, eul.Z));
        return scl != Vector3.One ? b.ScaledLocal(scl) : b;
    }

    static float CustomPrefabCopiesAngleDeg(Basis a, Basis b)
    {
        var qa = a.Orthonormalized(); var qb = b.Orthonormalized();
        if (qa.Determinant() < 0f) qa = new Basis(-qa.X, qa.Y, qa.Z);
        if (qb.Determinant() < 0f) qb = new Basis(-qb.X, qb.Y, qb.Z);
        return Mathf.RadToDeg((qa * qb.Inverse()).GetRotationQuaternion().GetAngle());
    }

    static float CustomPrefabCopiesBasisErr(Basis a, Basis b) => Mathf.Max((a.X - b.X).Length(), Mathf.Max((a.Y - b.Y).Length(), (a.Z - b.Z).Length()));

    static readonly (string path, Vector3 eul, Vector3 scl, Vector3 off)[] CustomPrefabCopiesSpecs =
    {
        ("assets/bundled/prefabs/modding/cubes/concrete_d_cube.prefab", new(90, 30, 0), new(4, 1, 2), new(0, 1, 0)),
        ("assets/bundled/prefabs/modding/cubes/concrete_d_cube.prefab", new(0, 45, 0), new(-2, 1, 3), new(8, 0.5f, 3)),
        ("assets/bundled/prefabs/modding/cubes/concrete_cube.prefab", new(270, 120, 0), new(1, 3, 1), new(-6, 1, 5)),
        ("assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_concrete_01.prefab", new(15, 60, -30), new(5, 0.5f, 2), new(4, 2, -7)),
        ("assets/bundled/prefabs/modding/cubes/site_grounds_concrete_cube.prefab", new(90, 0, 20), new(2, 2, 2), new(-9, 0, -4)),
        ("assets/bundled/prefabs/modding/cubes/arctic_dock_concrete_cube.prefab", new(180, 20, 0), new(1, 1, -1), new(12, 1, -2)),
        ("assets/bundled/prefabs/radtown/loot_barrel_1.prefab", new(0, 200, 0), new(1, 1, 1), new(-3, 0, 10)),
        ("assets/content/props/roadsigns/roadsign1.prefab", new(10, 300, 5), new(1.5f, 1, 1), new(6, 0, 9)),
        ("assets/bundled/prefabs/radtown/crate_normal.prefab", new(89.7f, 10, 0), new(1, 1, 2), new(-12, 0.5f, 0)),
        ("assets/bundled/prefabs/autospawn/resource/ores/stone-ore.prefab", new(0, 0, 0), new(0.7f, 1.3f, 0.9f), new(2, 0, -12)),
    };

    List<Inst> CustomPrefabCopiesSpawn(float x, float z, IEnumerable<(string path, Vector3 eul, Vector3 scl, Vector3 off)> specs, List<string> notes)
    {
        var list = new List<Inst>();
        foreach (var sp in specs)
        {
            var go = ResolveDataGo(sp.path);
            if (go == null) { notes.Add("unresolved " + System.IO.Path.GetFileName(sp.path)); continue; }
            float gx = x + sp.off.X, gz = z - sp.off.Z;
            var xf = new GTransform(CustomPrefabCopiesBasis(sp.eul, sp.scl), new Vector3(gx, SampleTerrain(gx, gz) + sp.off.Y, gz));
            var node = PlacePrefabXf(go, sp.path, xf);
            if (node == null) { notes.Add("no node " + System.IO.Path.GetFileName(sp.path)); continue; }
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = pool.TryGetId(sp.path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = sp.path, Modified = true };
            instances.Add(ins); _newPlacements.Add(sp.path); list.Add(ins);
        }
        if (list.Count > 0) Push(new ScatterOp(this, list, world));
        return list;
    }

    // Each original vs its copy (same path, nearest): position / rotation / matrix / drawn box.
    string CustomPrefabCopiesCompare(List<Inst> orig, List<Inst> copies, Vector3 shift, List<string> fails, string tag)
    {
        float pe = 0, ae = 0, be = 0, xe = 0; string worst = "";
        var used = new HashSet<Inst>();
        foreach (var o in orig)
        {
            var ox = o.Node.GlobalTransform; ox.Origin += shift;
            var c = copies.Where(k => !used.Contains(k) && InstPath(k) == InstPath(o)).OrderBy(k => (k.Node.GlobalPosition - ox.Origin).Length()).FirstOrDefault();
            if (c == null) { fails.Add($"{tag}: no copy of {System.IO.Path.GetFileName(InstPath(o))}"); continue; }
            used.Add(c);
            var cx = c.Node.GlobalTransform;
            float p = (cx.Origin - ox.Origin).Length(), a = CustomPrefabCopiesAngleDeg(cx.Basis, ox.Basis), b = CustomPrefabCopiesBasisErr(cx.Basis, ox.Basis);
            float x = 0;
            if (InstanceAabbSlow(o, out var ob) && InstanceAabbSlow(c, out var cb)) x = Mathf.Max((cb.Position - ob.Position - shift).Length(), (cb.End - ob.End - shift).Length());
            if (p > pe || a > ae || b > be || x > xe) worst = System.IO.Path.GetFileNameWithoutExtension(InstPath(o));
            pe = Mathf.Max(pe, p); ae = Mathf.Max(ae, a); be = Mathf.Max(be, b); xe = Mathf.Max(xe, x);
        }
        if (pe > 0.001f || ae > 0.01f || be > 1e-3f || xe > 0.002f) fails.Add($"{tag}: pos {pe:0.#####} m, rot {ae:0.####}°, matrix {be:0.#####}, box {xe:0.#####} m (worst {worst})");
        return $"{tag} n={used.Count}/{orig.Count} pos={pe:0.######}m rot={ae:0.#####}° matrix={be:0.######} box={xe:0.######}m";
    }

    void CustomPrefabCopiesUndoTo(int u0) { int guard = 200; while (_undoTop > u0 && guard-- > 0) Undo(); }

}
