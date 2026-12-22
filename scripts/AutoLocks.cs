using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// misc29: "Add locks automatically" — a code lock (or key lock) on every selected / every lockable door and storage container
// without a lock, snapped onto its lock slot exactly like the hand placement (Locks22 rules: the "lock" bone the game parents a
// deployed lock to). Storage containers count when the game gives them a lock slot (StorageContainer / ContainerIOEntity
// isLockable, not a loot container) and their prefab has a "lock" bone; the lock check, ghost snap and Snap to door use them too.
// One undo step (placements + codes); the result says how many were added and why others were skipped.
public partial class Main
{
    sealed class LkBoxInfo { public bool Lockable; public LkDoorInfo Inf; }
    readonly Dictionary<string, LkBoxInfo> _lkBox = new(StringComparer.OrdinalIgnoreCase);

    LkBoxInfo LkBox(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return null;
        if (_lkBox.TryGetValue(path, out var bi)) return bi;
        bi = new LkBoxInfo();
        try
        {
            if (LockKind(path) == 0 && !path.Contains("/building/door", StringComparison.OrdinalIgnoreCase))
            {
                var go = ResolveDataGo(path);
                if (go != null)
                {
                    go.EnsureLinks();
                    bool lockable = false, other = false;
                    foreach (var cp in go.m_Components)
                    {
                        if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                        if (ms.m_ClassName == "Door" || LootClasses.Contains(ms.m_ClassName)) { other = true; break; }
                        try { if (mb.ToType() is System.Collections.IDictionary t && t.Contains("isLockable")) lockable |= Convert.ToBoolean(t["isLockable"]); } catch { }
                    }
                    if (lockable && !other)
                    {
                        var inf = LkInfo(go);
                        if (inf.Chain.Count > 0) { bi.Lockable = true; bi.Inf = inf; }
                    }
                }
            }
        }
        catch (Exception e) { GD.Print($"[locks] box info {path}: {e.Message}"); }
        return _lkBox[path] = bi;
    }

    LkDoor LkBoxDoor(Inst ins)
    {
        if (!InstAlive(ins)) return null;
        var bi = LkBox(InstPath(ins));
        if (bi == null || !bi.Lockable) return null;
        var a = LkAnchor(ins.Node, bi.Inf, out var follow);
        return new LkDoor { Ent = ins.Node, Follow = follow, Anchor = a, Takes = true, Name = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins)) };
    }

    // LkDoorsNear hook: lockable storage containers near p
    void LkBoxesNear(Vector3 p, float r, List<LkDoor> res, HashSet<Node3D> seen)
    {
        float r2 = r * r;
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || ins.Node.GlobalPosition.DistanceSquaredTo(p) > r2 || seen.Contains(ins.Node) || !ins.Node.IsVisibleInTree()) continue;
            var d = LkBoxDoor(ins);
            if (d != null && seen.Add(ins.Node)) res.Add(d);
        }
    }

    // ---------------------------------------------------------------- targets
    sealed class LkAutoPlan { public List<LkDoor> Free = new(); public int Doors, Boxes, Locked, NoLock; }

    // Doors / containers that are their own prefab (monument parts are left alone) among `scope` (null = the whole map).
    LkAutoPlan LkAutoTargets(IEnumerable<Inst> scope)
    {
        var plan = new LkAutoPlan();
        if (world == null) return plan;
        var inScope = new Dictionary<Node3D, Inst>();
        foreach (var i in scope ?? instances) if (InstAlive(i) && i.Node.IsVisibleInTree()) inScope[i.Node] = i;
        var cands = new List<LkDoor>(); var seen = new HashSet<Node3D>();
        foreach (var (host, go) in _animHosts)
        {
            if (!GodotObject.IsInstanceValid(host) || !host.IsInsideTree() || !world.IsAncestorOf(host)) continue;
            int lv = DoorLevelOf(go); if (lv < 0) continue;
            Node3D ent = host; var dgo = go;
            for (int i = 0; i < lv && ent?.GetParent() is Node3D par; i++) { ent = par; dgo = GoFather(dgo) ?? dgo; }
            if (ent == null || !inScope.ContainsKey(ent) || !seen.Add(ent) || _lkLockNodes.Contains(ent)) continue;
            var inf = LkInfo(dgo);
            if (inf.Chain.Count == 0 && !inf.Takes) { plan.NoLock++; continue; }
            var a = LkAnchor(ent, inf, out var follow);
            cands.Add(new LkDoor { Ent = ent, Follow = follow, Anchor = a, Takes = inf.Takes, Name = DcDoorName(ent) });
        }
        foreach (var (node, ins) in inScope)
        {
            if (seen.Contains(node)) continue;
            var d = LkBoxDoor(ins);
            if (d != null && seen.Add(node)) cands.Add(d);
        }
        // already locked: a lock links to it (same rule as the check text / the server plugin)
        var keys = LkLockKeys(null);
        var locked = LkLinkAll(keys).Values.Where(v => v.Door != null).Select(v => v.Door.Ent).ToHashSet();
        foreach (var d in cands)
        {
            bool box = LkBox(DcPathOf(d.Ent))?.Lockable == true;
            if (!d.Takes) { plan.NoLock++; continue; }
            if (locked.Contains(d.Ent)) { plan.Locked++; continue; }
            // a lock within 1 m that lost this door to another one still counts as "has a lock" here (it would take it)
            if (keys.Any(k => k.Item2.DistanceTo(d.Anchor.Origin) < 0.05f)) { plan.Locked++; continue; }
            plan.Free.Add(d);
            if (box) plan.Boxes++; else plan.Doors++;
        }
        return plan;
    }

    string DcPathOf(Node3D ent) { foreach (var ins in instances) if (ins.Node == ent && InstAlive(ins)) return InstPath(ins); return null; }

    // kind 1 = key lock, 2 = code lock; code: null = a random code per lock, "" = no code, else 4 digits.
    string LocksAuto(IEnumerable<Inst> scope, int kind, string code)
    {
        if (world == null) return "no map";
        if (CoopViewOnly) return "view only";
        if (kind == 2 && !string.IsNullOrEmpty(code) && !LockCodeOk(code)) return "the code needs 4 digits";
        var plan = LkAutoTargets(scope);
        string path = kind == 2 ? LockCodePath : LockKeyPath;
        var go = ResolveDataGo(path);
        if (go == null) return "can't load the lock prefab";
        var ops = new List<IUndoable>(); var rnd = new Random();
        int added = 0, failed = 0;
        foreach (var d in plan.Free)
        {
            var b = d.Anchor.Basis.Orthonormalized();
            float yaw = Mathf.RadToDeg(Mathf.Atan2(b.Z.X, b.X.X));
            var node = PlacePrefab(go, path, d.Anchor.Origin, yaw);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); failed++; continue; }
            world.AddChild(node);
            node.GlobalTransform = new Transform3D(b, d.Anchor.Origin);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins); _newPlacements.Add(path);
            ops.Add(new PlaceOp(this, ins, world));
            if (kind == 2 && code != "")
            {
                var rec = new ExtRec { Code = code ?? rnd.Next(0, 10000).ToString("0000") };
                ExtSet(ins, rec.Clone());
                ops.Add(new ExtOp(this, ins, null, rec, "set code lock code"));
            }
            added++;
        }
        if (ops.Count > 0) Push(new CompositeOp(kind == 2 ? "add code locks" : "add key locks", ops));
        _lkLocksN = -1; _dcT = 0;
        string what = kind == 2 ? "code lock" : "key lock";
        var parts = new List<string>();
        if (plan.Locked > 0) parts.Add($"{plan.Locked} already locked");
        if (plan.NoLock > 0) parts.Add($"{plan.NoLock} can't take a lock");
        if (failed > 0) parts.Add($"{failed} failed");
        string res = added == 0 && plan.Free.Count == 0 ? $"No door or box without a lock{(scope == null ? " on the map" : " in the selection")}"
            : $"Added {added} {what}{(added == 1 ? "" : "s")} ({plan.Doors} door{(plan.Doors == 1 ? "" : "s")}, {plan.Boxes} box{(plan.Boxes == 1 ? "" : "es")})"
              + (kind == 2 ? code == null ? ", each with its own random code" : code == "" ? ", no code (unlocked)" : $", code {code}" : "");
        if (parts.Count > 0) res += "; skipped: " + string.Join(", ", parts);
        GD.Print("[locks] auto: " + res);
        return res;
    }

    // ---------------------------------------------------------------- dialog
    ConfirmationDialog _lkAutoDlg; OptionButton _lkAutoScope, _lkAutoKind, _lkAutoCodeMode; LineEdit _lkAutoCode; Label _lkAutoInfo;
    string _lkAutoLast = "";

    void LocksAutoOpen(bool? selection)
    {
        if (world == null) { Notify("Open a map first.", LogWarn); return; }
        if (_lkAutoDlg == null)
        {
            var d = _lkAutoDlg = new ConfirmationDialog { Title = "Add locks automatically", OkButtonText = "Add locks" };
            var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
            v.AddChild(new Label { Text = "Puts a lock on every door and storage box that can take one and has none yet, on its lock slot where the game puts it.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) });
            HBoxContainer Row(string label, Control c) { var r = new HBoxContainer(); r.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(90, 0) }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; r.AddChild(c); v.AddChild(r); return r; }
            _lkAutoScope = new OptionButton { Name = "LockAutoScope" }; _lkAutoScope.AddItem("Selected doors and boxes"); _lkAutoScope.AddItem("Whole map");
            Row("Where", _lkAutoScope);
            _lkAutoKind = new OptionButton { Name = "LockAutoKind" }; _lkAutoKind.AddItem("Code lock"); _lkAutoKind.AddItem("Key lock (always locked)");
            Row("Lock", _lkAutoKind);
            _lkAutoCodeMode = new OptionButton { Name = "LockAutoCodeMode" }; _lkAutoCodeMode.AddItem("Random code for each lock"); _lkAutoCodeMode.AddItem("This code for all:"); _lkAutoCodeMode.AddItem("No code (unlocked)");
            var cr = Row("Code", _lkAutoCodeMode);
            _lkAutoCode = new LineEdit { Name = "LockAutoCode", PlaceholderText = "1234", MaxLength = 4, CustomMinimumSize = new Vector2(70, 0) };
            cr.AddChild(_lkAutoCode);
            _lkAutoInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(380, 0) };
            _lkAutoInfo.AddThemeColorOverride("font_color", new Color(0.75f, 0.85f, 0.75f));
            v.AddChild(_lkAutoInfo);
            d.AddChild(v);
            void Upd(long _ = 0) => LocksAutoRefresh();
            _lkAutoScope.ItemSelected += Upd; _lkAutoKind.ItemSelected += Upd; _lkAutoCodeMode.ItemSelected += Upd;
            _lkAutoCode.TextChanged += _ => LocksAutoRefresh();
            d.Confirmed += LocksAutoRun;
            AddChild(d);
        }
        _lkAutoScope.Selected = selection ?? ActiveSelection().Count > 0 ? 0 : 1;
        LocksAutoRefresh();
        _lkAutoDlg.PopupCentered();
    }

    IEnumerable<Inst> LkAutoScope() => _lkAutoScope.Selected == 0 ? ActiveSelection().ToList() : null;

    void LocksAutoRefresh()
    {
        if (_lkAutoDlg == null) return;
        bool code = _lkAutoKind.Selected == 0;
        _lkAutoCodeMode.GetParent<Control>().Visible = code;
        _lkAutoCode.Visible = code && _lkAutoCodeMode.Selected == 1;
        var plan = LkAutoTargets(LkAutoScope());
        bool codeOk = !code || _lkAutoCodeMode.Selected != 1 || LockCodeOk(_lkAutoCode.Text.Trim());
        _lkAutoInfo.Text = (plan.Free.Count == 0 ? "Nothing to lock here." : $"{plan.Free.Count} to lock: {plan.Doors} door(s), {plan.Boxes} box(es).")
            + (plan.Locked > 0 ? $" {plan.Locked} already locked." : "") + (plan.NoLock > 0 ? $" {plan.NoLock} can't take a lock." : "")
            + (codeOk ? "" : "\nThe code needs 4 digits.") + (CoopViewOnly ? "\n(view only: you can't change the map)" : "");
        _lkAutoDlg.GetOkButton().Disabled = plan.Free.Count == 0 || !codeOk || CoopViewOnly;
    }

    void LocksAutoRun()
    {
        int kind = _lkAutoKind.Selected == 0 ? 2 : 1;
        string code = kind == 1 ? "" : _lkAutoCodeMode.Selected switch { 0 => null, 1 => _lkAutoCode.Text.Trim(), _ => "" };
        _lkAutoLast = LocksAuto(LkAutoScope(), kind, code);
        Notify(_lkAutoLast, _lkAutoLast.StartsWith("Added") ? LogNotice : LogWarn);
    }

    // ---------------------------------------------------------------- Inspector row (door / box selection) + IO window button
    HBoxContainer _lkAutoRow; Label _lkAutoRowLbl; string _lkAutoRowKey; double _lkAutoRowT;

    void BuildAutoLockRow(VBoxContainer vb)
    {
        _lkAutoRow = new HBoxContainer { Name = "InspAutoLockRow", Visible = false };
        _lkAutoRow.AddThemeConstantOverride("separation", 4);
        _lkAutoRowLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        var b = new Button { Name = "AddLocksAuto", Text = "Add locks…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Put a code lock or key lock on the selected doors and boxes that have none (one undo step)" };
        b.Pressed += () => LocksAutoOpen(true);
        _lkAutoRow.AddChild(_lkAutoRowLbl); _lkAutoRow.AddChild(b);
        vb.AddChild(_lkAutoRow);
        if (_lkRow != null && _lkRow.GetParent() == vb) vb.MoveChild(_lkAutoRow, _lkRow.GetIndex() + 1);
    }

    void AutoLockRowTick(Inst s)
    {
        if (_lkAutoRow == null) return;
        if (_playMode || s == null || CoopViewOnly) { if (_lkAutoRow.Visible) { _lkAutoRow.Visible = false; _insp?.ResetSize(); } return; }
        string key = $"{s.GetHashCode()}|{_selection.Count}|{LkLocks().Count}";
        if (key == _lkAutoRowKey && Time.GetTicksMsec() < _lkAutoRowT) return;
        _lkAutoRowKey = key; _lkAutoRowT = Time.GetTicksMsec() + 1000;
        var sel = ActiveSelection();
        bool any = sel.Count <= 400 && sel.Any(i => LkBox(InstPath(i))?.Lockable == true || (InstPath(i) ?? "").Contains("door", StringComparison.OrdinalIgnoreCase));
        var plan = any ? LkAutoTargets(sel) : null;
        bool show = plan != null && plan.Free.Count > 0;
        if (_lkAutoRow.Visible != show) { _lkAutoRow.Visible = show; _insp?.ResetSize(); }
        if (show) _lkAutoRowLbl.Text = plan.Free.Count == 1 ? "No lock on it yet" : $"{plan.Free.Count} without a lock";
    }

    Button LocksAutoIoButton()
    {
        var b = new Button { Text = "Add Locks Automatically…", FocusMode = Control.FocusModeEnum.None, TooltipText = "A code lock or key lock on every selected (or every) door and storage box without one, snapped onto its lock slot" };
        b.Pressed += () => LocksAutoOpen(null);
        return b;
    }
}
