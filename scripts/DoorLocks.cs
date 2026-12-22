using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;

namespace RustBuild;

// Key locks and code locks on doors (batch 22).
//  • Placing or moving a key lock (lock.key.prefab) / code lock (lock.code.prefab) shows which door it locks — the same rule
//    the server plugin uses (RustBuildHelper AssignLocks): a Door whose canTakeLock is set, its lock anchor (the "lock" bone the
//    game parents a deployed lock to, Door GetSlotAnchorName(Slot.Lock)) within 1 m of the lock; nearest pairs first, one lock
//    per door. While placing, the ghost snaps to the anchor of a free door under the cursor; Inspector "Snap to door" for moved ones.
//  • Clicking a code lock opens a keypad like the game's: 4 digits, saved in the RustBuild data blob (<entity><code>1234</code>),
//    undo, co-op item kind "locks". New code locks have no code (unlocked, as in the game) until one is set.
//  • Play mode: a door with a code lock opens the keypad; the right code unlocks it until play mode ends, a wrong one is denied.
//    A key-locked door never opens by hand; door controllers (IO sim) still open it, as on the server (Door.SetOpen ignores the
//    lock). Locks follow the door leaf while it swings.
public partial class Main
{
    const string LockKeyPath = "assets/prefabs/locks/keylock/lock.key.prefab", LockCodePath = "assets/prefabs/locks/keypad/lock.code.prefab";
    const float LockRange = 1f;
    static int LockKind(string path) => path == null ? 0 : path.EndsWith("lock.code.prefab", StringComparison.OrdinalIgnoreCase) ? 2 : path.EndsWith("lock.key.prefab", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    static bool LockCodeOk(string c) => c != null && c.Length == 4 && c.All(ch => ch >= '0' && ch <= '9');
    string LockCode(Inst ins) => ins != null && _ext.TryGetValue(ins, out var r) && LockCodeOk(r.Code) ? r.Code : "";

    // ---------------------------------------------------------------- doors and their lock anchors
    sealed class LkDoorInfo { public bool Takes = true; public List<GameObject> Chain = new(); }
    sealed class LkDoor { public Node3D Ent, Follow; public Transform3D Anchor; public bool Takes; public string Name; }
    readonly Dictionary<(SerializedFile, long), LkDoorInfo> _lkInfo = new();

    LkDoorInfo LkInfo(GameObject dgo)
    {
        var key = (dgo.assetsFile, dgo.m_PathID);
        if (_lkInfo.TryGetValue(key, out var inf)) return inf;
        inf = new LkDoorInfo();
        try
        {
            dgo.EnsureLinks();
            foreach (var cp in dgo.m_Components)
                if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "Door")
                {
                    try { if (mb.ToType() is System.Collections.IDictionary t && t.Contains("canTakeLock")) inf.Takes = Convert.ToBoolean(t["canTakeLock"]); } catch { }
                    break;
                }
            // the "lock" bone: breadth first under the door
            var q = new Queue<List<GameObject>>(); q.Enqueue(new List<GameObject>());
            int seen = 0;
            while (q.Count > 0 && seen < 400)
            {
                var path = q.Dequeue(); var g = path.Count == 0 ? dgo : path[^1];
                foreach (var cg in GoChildren(g))
                {
                    seen++;
                    var np = new List<GameObject>(path) { cg };
                    if (string.Equals(cg.m_Name, "lock", StringComparison.OrdinalIgnoreCase)) { inf.Chain = np; q.Clear(); break; }
                    q.Enqueue(np);
                }
            }
        }
        catch (Exception e) { GD.Print($"[locks] door info: {e.Message}"); }
        return _lkInfo[key] = inf;
    }

    static Transform3D LkUnityLocal(GameObject g)
    {
        var t = g.m_Transform; if (t == null) return Transform3D.Identity;
        var lp = t.m_LocalPosition; var lr = t.m_LocalRotation; var ls = t.m_LocalScale;
        return new Transform3D(new Basis(new Godot.Quaternion(-lr.X, -lr.Y, lr.Z, lr.W).Normalized()).ScaledLocal(new Vector3(ls.X, ls.Y, ls.Z)), new Vector3(lp.X, lp.Y, -lp.Z));
    }

    // The anchor in world space: the built nodes along the bone chain, then the Unity transforms of the empty ones the prefab
    // builder skipped. follow = the deepest built node (the door leaf the lock moves with).
    static Transform3D LkAnchor(Node3D ent, LkDoorInfo inf, out Node3D follow)
    {
        Node3D cur = ent; int i = 0;
        for (; i < inf.Chain.Count; i++)
        {
            var c = cur.GetNodeOrNull<Node3D>((inf.Chain[i].m_Name ?? "").ValidateNodeName());
            if (c == null) break;
            cur = c;
        }
        follow = cur;
        var xf = cur.GlobalTransform;
        for (; i < inf.Chain.Count; i++) xf *= LkUnityLocal(inf.Chain[i]);
        return xf;
    }

    // Door entities near p (DcFindDoor's walk over the animated hosts)
    List<LkDoor> LkDoorsNear(Vector3 p, float r)
    {
        var res = new List<LkDoor>(); var seen = new HashSet<Node3D>();
        if (world == null) return res;
        foreach (var (host, go) in _animHosts)
        {
            if (!GodotObject.IsInstanceValid(host) || !host.IsInsideTree() || !host.IsVisibleInTree()) continue;
            if (host.GlobalPosition.DistanceSquaredTo(p) > r * r || !world.IsAncestorOf(host)) continue;
            int lv = DoorLevelOf(go); if (lv < 0) continue;
            Node3D ent = host; var dgo = go;
            for (int i = 0; i < lv && ent?.GetParent() is Node3D par; i++) { ent = par; dgo = GoFather(dgo) ?? dgo; }
            if (ent == null || !seen.Add(ent)) continue;
            if (_lkLockNodes.Contains(ent)) continue;
            var inf = LkInfo(dgo);
            var a = LkAnchor(ent, inf, out var follow);
            res.Add(new LkDoor { Ent = ent, Follow = follow, Anchor = a, Takes = inf.Takes, Name = DcDoorName(ent) });
        }
        LkBoxesNear(p, r, res, seen);   // AutoLocks.cs: storage boxes with a lock slot
        return res;
    }

    // ---------------------------------------------------------------- which door each lock locks (RustBuildHelper.AssignLocks)
    sealed class LkLink { public LkDoor Door; public float Dist; public string Why = ""; }
    readonly List<Inst> _lkLocks = new(); readonly HashSet<Node3D> _lkLockNodes = new(); int _lkLocksN = -1; ulong _lkLocksMs;

    List<Inst> LkLocks()
    {
        if (_lkLocksN != instances.Count || Time.GetTicksMsec() > _lkLocksMs + 1000)
        {
            _lkLocksN = instances.Count; _lkLocksMs = Time.GetTicksMsec();
            _lkLocks.Clear(); _lkLockNodes.Clear();
            foreach (var i in instances) if (InstAlive(i) && IkLockKind(InstPath(i)) != 0) { _lkLocks.Add(i); _lkLockNodes.Add(i.Node); }   // InstKinds.cs: LockKind kept per path
        }
        _lkLocks.RemoveAll(i => !InstAlive(i));
        return _lkLocks;
    }

    Dictionary<object, LkLink> LkLinkAll(List<(object key, Vector3 pos)> locks)
    {
        var res = new Dictionary<object, LkLink>();
        var doors = new List<LkDoor>(); var byEnt = new HashSet<Node3D>();
        foreach (var (_, p) in locks) foreach (var d in LkDoorsNear(p, 8f)) if (byEnt.Add(d.Ent)) doors.Add(d);
        var pairs = new List<(float d, int l, int k)>();
        for (int l = 0; l < locks.Count; l++)
        {
            res[locks[l].key] = new LkLink { Why = "no door within 1 m" };
            for (int k = 0; k < doors.Count; k++)
            {
                float d = doors[k].Anchor.Origin.DistanceTo(locks[l].pos);
                if (d > LockRange) continue;
                if (!doors[k].Takes) { if (res[locks[l].key].Why.StartsWith("no door")) res[locks[l].key].Why = $"{doors[k].Name} can't take a lock"; continue; }
                pairs.Add((d, l, k));
            }
        }
        // Unity uses float distances squared too; ties: lower index first (the plugin sorts the same way)
        pairs.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d) : a.l != b.l ? a.l.CompareTo(b.l) : a.k.CompareTo(b.k));
        var taken = new Dictionary<int, int>();
        foreach (var (d, l, k) in pairs)
        {
            var lk = res[locks[l].key];
            if (lk.Door != null) continue;
            if (taken.TryGetValue(k, out int other)) { lk.Why = $"{doors[k].Name} already has a closer lock"; continue; }
            lk.Door = doors[k]; lk.Dist = d; taken[k] = l;
        }
        return res;
    }

    List<(object, Vector3)> LkLockKeys(Inst skip) => LkLocks().Where(i => i != skip).Select(i => ((object)i, i.Node.GlobalPosition)).ToList();

    // ---------------------------------------------------------------- placement / selection check (DcCheckTick hook)
    string _lkText = ""; bool _lkOk; LkLink _lkLast;

    bool LockCheck()
    {
        if (_playMode || world == null) return false;
        object key = null; Vector3 at = default; int kind = 0; Inst ins = null; bool ghost = false;
        if (_ghostNode != null && GodotObject.IsInstanceValid(_ghostNode) && _ghostNode.Visible && (kind = LockKind(_placePath)) != 0) { key = "ghost"; at = _ghostNode.GlobalPosition; ghost = true; }
        else if (InstAlive(_selected) && _selection.Count <= 1 && (kind = LockKind(InstPath(_selected))) != 0) { ins = _selected; key = ins; at = ins.Node.GlobalPosition; }
        if (key == null) return false;
        var keys = LkLockKeys(null);
        if (ghost) keys.Add((key, at));
        var l = LkLinkAll(keys)[key];
        _lkLast = l;
        DcShow(l.Door != null ? new DcHit { Door = l.Door.Ent, Dist = l.Dist, Name = l.Door.Name } : null, at, ghost);
        string what = kind == 2 ? "Code lock" : "Key lock";
        if (l.Door == null) { _lkOk = false; _lkText = $"{what}: {l.Why} — it won't lock a door"; }
        else
        {
            _lkOk = true;
            string code = ghost ? "" : LockCode(ins);
            string tail = kind == 1 ? "always locked: only door controllers open it"
                : code != "" ? $"code {code}" : ghost ? "set its code after placing (click the lock)" : "no code set: unlocked (click the lock to set one)";
            _lkText = $"{what}: locks {l.Door.Name} ({l.Dist:F1} m) · {tail}";
        }
        DcShowText(_lkText, _lkOk);
        return true;
    }

    // ApplyPlacementSnap hook: a lock being placed snaps onto the lock anchor of a free door near the cursor.
    void LockPlaceSnap(ref Transform3D xf)
    {
        if (LockKind(_placePath) == 0 || world == null || _playMode) return;
        _lkSnapPending = null;
        var p = xf.Origin;
        var keys = LkLockKeys(null);
        var used = LkLinkAll(keys).Values.Where(v => v.Door != null).Select(v => v.Door.Ent).ToHashSet();
        LkDoor best = null; float bd = 1.2f;
        foreach (var d in LkDoorsNear(p, 8f))
        {
            if (!d.Takes || used.Contains(d.Ent)) continue;
            var a = d.Anchor.Origin; float h = new Vector2(a.X - p.X, a.Z - p.Z).Length();
            if (h < bd && p.Y < a.Y + 1.5f) { bd = h; best = d; }
        }
        if (best == null) return;
        xf = new Transform3D(best.Anchor.Basis.Orthonormalized(), best.Anchor.Origin);
        _lkSnapPending = (best.Anchor.Origin, best.Anchor.Basis.Orthonormalized());
    }
    (Vector3 at, Basis b)? _lkSnapPending;

    // A just-placed lock keeps the anchor's full rotation (PlaceAt keeps only the yaw).
    void LkFixSnapped()
    {
        if (_lkSnapPending == null || instances.Count == 0) return;
        var (at, b) = _lkSnapPending.Value;
        var ins = instances[^1];
        if (!InstAlive(ins) || !ins.IsNew || LockKind(ins.NewPath) == 0) return;
        if (ins.Node.GlobalPosition.DistanceTo(at) > 0.01f) return;
        _lkSnapPending = null;
        if ((ins.Node.GlobalTransform.Basis.Orthonormalized().X - b.X).Length() < 1e-3f && (ins.Node.GlobalTransform.Basis.Orthonormalized().Y - b.Y).Length() < 1e-3f) return;
        ins.Node.GlobalTransform = new Transform3D(b, at);
        ins.Modified = true;
    }

    // Inspector "Snap to door": onto the anchor of the door it locks (or the nearest free one in 1.5 m). One undo step.
    string LockSnapToDoor(Inst ins)
    {
        if (!InstAlive(ins) || LockKind(InstPath(ins)) == 0) return "not a lock";
        var l = LkLinkAll(LkLockKeys(null))[ins];
        var door = l.Door;
        if (door == null)
        {
            var used = LkLinkAll(LkLockKeys(ins)).Values.Where(v => v.Door != null).Select(v => v.Door.Ent).ToHashSet();
            door = LkDoorsNear(ins.Node.GlobalPosition, 8f).Where(d => d.Takes && !used.Contains(d.Ent) && d.Anchor.Origin.DistanceTo(ins.Node.GlobalPosition) < 1.5f).OrderBy(d => d.Anchor.Origin.DistanceTo(ins.Node.GlobalPosition)).FirstOrDefault();
        }
        if (door == null) return "no free door within 1.5 m";
        var before = ins.Node.GlobalTransform;
        var after = new Transform3D(door.Anchor.Basis.Orthonormalized(), door.Anchor.Origin);
        ins.Node.GlobalTransform = after; ins.Modified = true;
        Push(new TransformOp(this, ins, before, after));
        if (_selected == ins) SelectNoRebuild(ins);
        _dcT = 0;
        return "snapped onto " + door.Name;
    }

    // ---------------------------------------------------------------- code (undoable, saved in the RustBuild data)
    string LockSetCode(Inst ins, string code)
    {
        if (!InstAlive(ins) || LockKind(InstPath(ins)) != 2) return "not a code lock";
        if (CoopViewOnly) return "view only";
        code ??= "";
        if (code != "" && !LockCodeOk(code)) return "the code needs 4 digits";
        if (LockCode(ins) == code) return "unchanged";
        ExtEdit(ins, code == "" ? "remove code lock code" : "set code lock code", r => r.Code = code);
        _dcT = 0;
        return code == "" ? "code removed: the lock is unlocked" : "code set to " + code;
    }
    void LockSetCodeRaw(Inst ins, string code)   // co-op: no undo step
    {
        if (!InstAlive(ins)) return;
        _ext.TryGetValue(ins, out var cur);
        var r = cur?.Clone() ?? new ExtRec(); r.Code = LockCodeOk(code) ? code : "";
        ExtSet(ins, r);
    }

    // ---------------------------------------------------------------- per frame (DcCheckTick hook)
    Inst _lkSelSeen; bool _lkSelSet; double _lkVisT;
    readonly Dictionary<Inst, bool> _lkVisState = new();

    void LockFrame(double dt)
    {
        LkFixSnapped();
        if (_lkPad != null && _lkPad.Visible) LockPadTick(dt);
        if (_playMode) LkPlayTick();
        else if (_lkPlay != null) LkPlayEnd();
        // clicking a code lock opens the keypad
        var sel = !_playMode && InstAlive(_selected) && _selection.Count <= 1 ? _selected : null;
        if (!_lkSelSet || sel != _lkSelSeen)
        {
            _lkSelSet = true; _lkSelSeen = sel;
            if (sel != null && LockKind(InstPath(sel)) == 2) LockPadOpen(sel, false);
            else if (_lkPad != null && _lkPad.Visible && !_lkPadPlay) LockPadClose();
        }
        if ((_lkVisT -= dt) <= 0) { _lkVisT = 0.5; foreach (var i in LkLocks()) LkVisual(i); }
    }

    // the prefab's Locked / UnLocked parts (EntityFlag_Toggle in the game) follow the state; the "blocked" glow stays off
    void LkVisual(Inst ins)
    {
        if (!InstAlive(ins)) return;
        int kind = LockKind(InstPath(ins));
        bool locked = kind == 1 || (LockCodeOk(LockCode(ins)) && !(_playMode && _lkAuth.Contains(ins)));
        if (_lkVisState.TryGetValue(ins, out var was) && was == locked) return;
        _lkVisState[ins] = locked;
        foreach (var n in ins.Node.FindChildren("*", "Node3D", true, false))
        {
            if (n is not Node3D n3) continue;
            string nm = n3.Name.ToString();
            if (nm.Equals("Locked", StringComparison.OrdinalIgnoreCase)) n3.Visible = locked;
            else if (nm.Equals("UnLocked", StringComparison.OrdinalIgnoreCase)) n3.Visible = !locked;
            else if (nm == "Blocked") n3.Visible = false;
        }
    }

    // ---------------------------------------------------------------- play mode
    sealed class LkPlayLink { public Inst Lock; public int Kind; public Node3D Door, Follow; public Transform3D Offset, Rest, LastFollow; }
    List<LkPlayLink> _lkPlay; readonly HashSet<Inst> _lkAuth = new();

    void LkPlayTick()
    {
        if (_lkPlay == null)
        {
            _lkPlay = new List<LkPlayLink>(); _lkAuth.Clear();
            var links = LkLinkAll(LkLockKeys(null));
            foreach (var (k, l) in links)
            {
                if (k is not Inst ins || l.Door == null) continue;
                var f = l.Door.Follow;
                _lkPlay.Add(new LkPlayLink { Lock = ins, Kind = LockKind(InstPath(ins)), Door = l.Door.Ent, Follow = f, Rest = ins.Node.GlobalTransform,
                    Offset = f.GlobalTransform.AffineInverse() * ins.Node.GlobalTransform, LastFollow = f.GlobalTransform });
            }
            GD.Print($"[locks] play: {_lkPlay.Count} lock(s) on doors");
        }
        foreach (var p in _lkPlay)
        {
            if (!InstAlive(p.Lock) || !GodotObject.IsInstanceValid(p.Follow)) continue;
            var ft = p.Follow.GlobalTransform;
            if (ft.IsEqualApprox(p.LastFollow)) continue;
            p.LastFollow = ft;
            p.Lock.Node.GlobalTransform = ft * p.Offset;
            SyncBodiesUnder(p.Lock.Node);
        }
    }

    void LkPlayEnd()
    {
        foreach (var p in _lkPlay) if (InstAlive(p.Lock)) p.Lock.Node.GlobalTransform = p.Rest;
        _lkPlay = null; _lkAuth.Clear(); _lkVisState.Clear();
        if (_lkPad != null && _lkPad.Visible && _lkPadPlay) LockPadClose();
    }

    LkPlayLink LkPlayLinkFor(Node n)
    {
        if (_lkPlay == null || n == null) return null;
        foreach (var p in _lkPlay)
            if (GodotObject.IsInstanceValid(p.Door) && (p.Door == n || p.Door.IsAncestorOf(n) || (n is Node3D n3 && n3.IsAncestorOf(p.Door)))) return p;
        return null;
    }

    // TryToggleAnimDoor / ToggleDoor hook (opening a door by hand): true = the lock stops it.
    bool LockGate(Node n)
    {
        if (!_playMode) return false;
        if (_lkPlay == null) LkPlayTick();
        var p = LkPlayLinkFor(n);
        if (p == null || !InstAlive(p.Lock)) return false;
        if (p.Kind == 1) { PiToast("Locked: a key lock. Only a door controller opens this door."); _lkLastGate = "key"; return true; }
        if (!LockCodeOk(LockCode(p.Lock)) || _lkAuth.Contains(p.Lock)) { _lkLastGate = "open"; return false; }
        _lkLastGate = "pad";
        LockPadOpen(p.Lock, true);
        return true;
    }
    string _lkLastGate = "";

    // PiDescribe hook (door under the crosshair)
    string LockDoorHint(Vector3 at)
    {
        if (_lkPlay == null) return null;
        LkPlayLink best = null; float bd = 2f;
        foreach (var p in _lkPlay) { if (!InstAlive(p.Lock)) continue; float d = p.Lock.Node.GlobalPosition.DistanceTo(at); if (d < bd) { bd = d; best = p; } }
        if (best == null) return null;
        if (best.Kind == 1) return "Door · key lock (locked)\n[only a door controller opens it]";
        if (!LockCodeOk(LockCode(best.Lock))) return null;
        return _lkAuth.Contains(best.Lock) ? "Door · code lock (unlocked)\n[E open / close]" : "Door · code lock (locked)\n[E enter the code]";
    }

    // ---------------------------------------------------------------- keypad window
    CanvasLayer _lkPadLayer; PanelContainer _lkPad; Label _lkPadTitle, _lkPadDisp, _lkPadInfo, _lkPadMsg; HBoxContainer _lkPadEditRow;
    string _lkEntry = ""; Inst _lkPadFor; bool _lkPadPlay; double _lkPadCloseT, _lkPadMsgT; Vector3 _lkPadAt;

    void LockPadBuild()
    {
        _lkPadLayer = new CanvasLayer { Name = "CodeLockPad", Layer = 6 };
        AddChild(_lkPadLayer);
        _lkPad = new PanelContainer { Name = "CodeLockKeypad", Visible = false, FocusMode = Control.FocusModeEnum.All, MouseFilter = Control.MouseFilterEnum.Stop };
        _lkPad.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.11f, 0.12f, 0.11f, 0.97f), BorderColor = new Color(0.36f, 0.4f, 0.33f), BorderWidthBottom = 2, BorderWidthTop = 2, BorderWidthLeft = 2, BorderWidthRight = 2,
            CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6, CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 12 });
        _lkPadLayer.AddChild(_lkPad);
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 8);
        _lkPad.AddChild(vb);
        var top = new HBoxContainer();
        _lkPadTitle = new Label { Text = "Code Lock", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; _lkPadTitle.AddThemeFontSizeOverride("font_size", 17);
        top.AddChild(_lkPadTitle);
        var x = new Button { Text = "✕", FocusMode = Control.FocusModeEnum.None, Flat = true, TooltipText = "Close (Esc)" }; x.Pressed += LockPadClose;
        top.AddChild(x);
        vb.AddChild(top);
        _lkPadInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(236, 0) };
        _lkPadInfo.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.72f)); _lkPadInfo.AddThemeFontSizeOverride("font_size", 13);
        vb.AddChild(_lkPadInfo);
        var dispBox = new PanelContainer();
        dispBox.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.03f, 0.06f, 0.03f), BorderColor = new Color(0.2f, 0.3f, 0.2f), BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1, ContentMarginTop = 4, ContentMarginBottom = 4 });
        _lkPadDisp = new Label { HorizontalAlignment = HorizontalAlignment.Center, Text = "_ _ _ _" };
        _lkPadDisp.AddThemeFontSizeOverride("font_size", 34); _lkPadDisp.AddThemeColorOverride("font_color", new Color(0.45f, 1f, 0.45f));
        dispBox.AddChild(_lkPadDisp);
        vb.AddChild(dispBox);
        _lkPadMsg = new Label { HorizontalAlignment = HorizontalAlignment.Center, Text = "" };
        vb.AddChild(_lkPadMsg);
        var grid = new GridContainer { Columns = 3 }; grid.AddThemeConstantOverride("h_separation", 6); grid.AddThemeConstantOverride("v_separation", 6);
        foreach (var k in new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "C", "0", "OK" })
        {
            var b = new Button { Name = "Key" + k, Text = k, CustomMinimumSize = new Vector2(72, 52), FocusMode = Control.FocusModeEnum.None,
                TooltipText = k == "C" ? "Clear (Backspace removes one digit)" : k == "OK" ? "Enter the code (Enter)" : "" };
            b.AddThemeFontSizeOverride("font_size", 22);
            string kk = k; b.Pressed += () => LockPadKey(kk);
            grid.AddChild(b);
        }
        vb.AddChild(grid);
        _lkPadEditRow = new HBoxContainer(); _lkPadEditRow.AddThemeConstantOverride("separation", 6);
        var rnd = new Button { Text = "Random code", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Give the lock a random 4-digit code" };
        rnd.Pressed += () => { if (_lkPadFor != null) LockPadMsg(LockSetCode(_lkPadFor, new Random().Next(0, 10000).ToString("0000")), true); LockPadRefresh(); };
        var none = new Button { Name = "NoCode", Text = "No code", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Remove the code: the lock stays unlocked (as an unset code lock in the game)" };
        none.Pressed += () => { if (_lkPadFor != null) LockPadMsg(LockSetCode(_lkPadFor, ""), true); LockPadRefresh(); };
        _lkPadEditRow.AddChild(rnd); _lkPadEditRow.AddChild(none);
        vb.AddChild(_lkPadEditRow);
        _lkPad.GuiInput += LockPadGuiInput;
        // edit mode: the keypad takes the keyboard only while the pointer is over it (arrow keys keep nudging, shortcuts keep working)
        _lkPad.MouseEntered += () => { if (_lkPad.Visible) _lkPad.GrabFocus(); };
        _lkPad.MouseExited += () => { if (!_lkPadPlay && _lkPad.HasFocus() && !_lkPad.GetGlobalRect().HasPoint(_lkPad.GetGlobalMousePosition())) _lkPad.ReleaseFocus(); };
    }

    void LockPadGuiInput(InputEvent e)
    {
        if (e is not InputEventKey k || !k.Pressed) return;
        var kc = k.Keycode;
        if (kc >= Key.Key0 && kc <= Key.Key9) LockPadKey(((int)(kc - Key.Key0)).ToString());
        else if (kc >= Key.Kp0 && kc <= Key.Kp9) LockPadKey(((int)(kc - Key.Kp0)).ToString());
        else if (kc == Key.Backspace) LockPadKey("BS");
        else if (kc == Key.Delete) LockPadKey("C");
        else if (kc is Key.Enter or Key.KpEnter) LockPadKey("OK");
        else if (kc == Key.Escape || (_lkPadPlay && kc == Key.E)) LockPadClose();
        else return;
        _lkPad.AcceptEvent();
    }

    void LockPadOpen(Inst ins, bool play)
    {
        if (!InstAlive(ins)) return;
        if (_lkPad == null) LockPadBuild();
        _lkPadFor = ins; _lkPadPlay = play; _lkEntry = ""; _lkPadCloseT = 0; _lkPadAt = _player != null && play ? _player.GlobalPosition : Vector3.Zero;
        _lkPadEditRow.Visible = !play;
        _lkPadTitle.Text = play ? "Code Lock" : "Code Lock — set the code";
        LockPadMsg("", true);
        LockPadRefresh();
        _lkPadLayer.Visible = true;   // play mode hides the editor's canvas layers
        _lkPad.Visible = true;
        _lkPad.ResetSize();
        var vs = GetViewport().GetVisibleRect().Size;
        _lkPad.Position = play ? new Vector2(vs.X * 0.5f + 90, (vs.Y - _lkPad.Size.Y) / 2) : new Vector2(Mathf.Clamp(vs.X * 0.5f + 300, 8, vs.X - _lkPad.Size.X - 8), Mathf.Clamp(vs.Y * 0.5f - _lkPad.Size.Y / 2, 40, vs.Y - _lkPad.Size.Y - 8));
        if (play) { Input.MouseMode = Input.MouseModeEnum.Visible; _lkPad.GrabFocus(); }
        else if (_lkPad.GetGlobalRect().HasPoint(_lkPad.GetGlobalMousePosition())) _lkPad.GrabFocus();
    }

    void LockPadClose()
    {
        if (_lkPad == null) return;
        bool was = _lkPad.Visible;
        _lkPad.Visible = false; _lkEntry = "";
        if (was && _lkPadPlay && _playMode) Input.MouseMode = Input.MouseModeEnum.Captured;
        _lkPadFor = null;
    }

    void LockPadMsg(string t, bool ok)
    {
        _lkPadMsg.Text = t ?? ""; _lkPadMsgT = 3;
        _lkPadMsg.AddThemeColorOverride("font_color", ok ? new Color(0.45f, 1f, 0.45f) : new Color(1f, 0.38f, 0.3f));
    }

    void LockPadRefresh()
    {
        if (_lkPad == null) return;
        var cur = LockCode(_lkPadFor);
        _lkPadDisp.Text = string.Join(" ", Enumerable.Range(0, 4).Select(i => i < _lkEntry.Length ? (_lkPadPlay ? "*" : _lkEntry[i].ToString()) : "_"));
        if (_lkPadPlay) _lkPadInfo.Text = "Enter the 4-digit code to unlock the door.";
        else _lkPadInfo.Text = (cur != "" ? $"Current code: {cur}. Players need it to open the door." : "No code set: the lock is unlocked. Type 4 digits to set one.")
            + (CoopViewOnly ? "\n(view only: you can't change it)" : "");
    }

    void LockPadKey(string k)
    {
        if (!InstAlive(_lkPadFor) || _lkPadCloseT > 0) return;
        if (k == "C") _lkEntry = "";
        else if (k == "BS") { if (_lkEntry.Length > 0) _lkEntry = _lkEntry[..^1]; }
        else if (k == "OK") { if (_lkEntry.Length == 4) LockPadSubmit(); else LockPadMsg("the code has 4 digits", false); }
        else if (k.Length == 1 && char.IsDigit(k[0]) && _lkEntry.Length < 4) { _lkEntry += k; if (_lkEntry.Length == 4) LockPadSubmit(); }
        LockPadRefresh();
    }

    // like the game: the 4th digit enters the code
    void LockPadSubmit()
    {
        string code = _lkEntry; _lkEntry = "";
        if (!_lkPadPlay)
        {
            var r = LockSetCode(_lkPadFor, code);
            LockPadMsg(r, r.StartsWith("code set") || r == "unchanged");
            if (_status != null) _status.Text = "Code lock: " + r;
            return;
        }
        if (code == LockCode(_lkPadFor))
        {
            _lkAuth.Add(_lkPadFor);
            LkVisual(_lkPadFor);
            LockPadMsg("Code accepted: the door is unlocked", true);
            _lkPadDisp.AddThemeColorOverride("font_color", new Color(0.45f, 1f, 0.45f));
            _lkPadCloseT = 0.8;
            _lkLastGate = "accepted";
        }
        else
        {
            LockPadMsg("Wrong code: access denied", false);
            _lkLastGate = "denied";
        }
    }

    void LockPadTick(double dt)
    {
        if (_lkPadMsgT > 0 && (_lkPadMsgT -= dt) <= 0) _lkPadMsg.Text = "";
        if (_lkPadCloseT > 0 && (_lkPadCloseT -= dt) <= 0) { _lkPadCloseT = 0; LockPadClose(); if (_playMode) PiToast("Code lock unlocked: E opens the door"); return; }
        if (!InstAlive(_lkPadFor)) { LockPadClose(); return; }
        if (_lkPadPlay && (!_playMode || (_player != null && _player.GlobalPosition.DistanceTo(_lkPadAt) > 3.5f))) LockPadClose();
        else if (_lkPadPlay && !_lkPad.HasFocus() && _lkPad.GetViewport().GuiGetFocusOwner() == null) _lkPad.GrabFocus();
    }

    // ---------------------------------------------------------------- Inspector row + IO panel row
    HBoxContainer _lkRow; Label _lkRowLbl; Button _lkRowCode, _lkRowSnap; string _lkRowKey;

    // UiPassInit hook (after the group row)
    void BuildLockRow(VBoxContainer vb)
    {
        _lkRow = new HBoxContainer { Name = "InspLockRow", Visible = false };
        _lkRow.AddThemeConstantOverride("separation", 4);
        _lkRowLbl = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MouseFilter = Control.MouseFilterEnum.Stop };
        _lkRowCode = new Button { Name = "LockCode", Text = "Code…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Open the keypad to set the code players must enter" };
        _lkRowCode.Pressed += () => { if (InstAlive(_selected)) LockPadOpen(_selected, false); };
        _lkRowSnap = new Button { Name = "LockSnap", Text = "Snap to door", FocusMode = Control.FocusModeEnum.None, TooltipText = "Move the lock onto the lock slot of its door (or the nearest free door within 1.5 m)" };
        _lkRowSnap.Pressed += () => { if (_status != null) _status.Text = "Lock: " + LockSnapToDoor(_selected); _lkRowKey = null; };
        _lkRow.AddChild(_lkRowLbl); _lkRow.AddChild(_lkRowCode); _lkRow.AddChild(_lkRowSnap);
        vb.AddChild(_lkRow);
        if (_grpRow != null && _grpRow.GetParent() == vb) vb.MoveChild(_lkRow, _grpRow.GetIndex() + 1);
        BuildAutoLockRow(vb);   // AutoLocks.cs
    }

    // UiInspectorTick hook
    void LockRowTick(Inst s)
    {
        AutoLockRowTick(s);   // AutoLocks.cs
        if (_lkRow == null) return;
        int kind = s != null && _selection.Count <= 1 ? LockKind(InstPath(s)) : 0;
        bool show = kind != 0 && !_playMode;
        if (_lkRow.Visible != show) { _lkRow.Visible = show; _insp?.ResetSize(); }
        if (!show) return;
        string key = $"{s.GetHashCode()}|{LockCode(s)}|{_lkText}";
        if (key == _lkRowKey) return;
        _lkRowKey = key;
        var code = LockCode(s);
        _lkRowLbl.Text = kind == 2 ? (code != "" ? $"Code lock · code {code}" : "Code lock · no code (unlocked)") : "Key lock · always locked";
        _lkRowLbl.TooltipText = _lkText;
        _lkRowLbl.AddThemeColorOverride("font_color", _lkOk ? new Color(0.55f, 0.95f, 0.6f) : new Color(1f, 0.5f, 0.4f));
        _lkRowCode.Visible = kind == 2;
        _lkRowCode.Disabled = CoopViewOnly; _lkRowSnap.Disabled = CoopViewOnly;
    }

    // IOBuildPlaceRow hook: locks go on doors like door controllers
    void LockIoPlaceRow(VBoxContainer v)
    {
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "Door locks" });
        var c = new Button { Text = "Place Code Lock", FocusMode = Control.FocusModeEnum.None, TooltipText = "Place a code lock on a door: players need its 4-digit code (click the lock to set it)" };
        c.Pressed += () => { IOSetMode(false); BeginPlace(LockCodePath); };
        var k = new Button { Text = "Place Key Lock", FocusMode = Control.FocusModeEnum.None, TooltipText = "Place a key lock on a door: always locked, only door controllers open the door" };
        k.Pressed += () => { IOSetMode(false); BeginPlace(LockKeyPath); };
        row.AddChild(c); row.AddChild(k);
        v.AddChild(row);
        v.AddChild(LocksAutoIoButton());   // AutoLocks.cs
    }

    // ---------------------------------------------------------------- co-op: item kind "locks" (one item per code lock with a code)
    List<(object, byte[])> CoopLockItems()
    {
        var l = new List<(object, byte[])>();
        foreach (var (ins, rec) in _ext.Where(kv => LockCodeOk(kv.Value.Code) && CoopLive(kv.Key) && LockKind(InstPath(kv.Key)) == 2).OrderBy(kv => NetIdOf(kv.Key), StringComparer.Ordinal))
        {
            var p = ins.Node.GlobalPosition;
            l.Add((ins, Utf8(new XElement("lock", new XAttribute("x", F(p.X)), new XAttribute("z", F(-p.Z)), new XAttribute("code", rec.Code)).ToString(SaveOptions.DisableFormatting))));
        }
        return l;
    }
    string CoopLockId(object o) => o is Inst ins ? "lk:" + NetIdOf(ins) : null;
    Inst CoopLockInst(string id) => id != null && id.StartsWith("lk:") && _coopById.TryGetValue(id[3..], out var ins) && InstAlive(ins) ? ins : null;

    void CoopRebuildLocks(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed) { var ins = CoopLockInst(m.Id); if (ins != null) LockSetCodeRaw(ins, ""); }
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            var ins = CoopLockInst(m.Id);
            if (ins == null) { GD.Print($"[coop] locks: no prefab for {m.Id}"); continue; }
            string code = (string)XElement.Parse(Utf8s(m.D)).Attribute("code") ?? "";
            LockSetCodeRaw(ins, code); m.O = ins;
        }
        _dcT = 0;
        if (_lkPad != null && _lkPad.Visible) LockPadRefresh();
    }


    void LocksRun(float x, float z, string path, System.Text.StringBuilder log, List<string> fails)
    {
        void Check(bool ok, string what) { if (!ok) fails.Add(what); log.Append(ok ? "✓ " : "✗ ").Append(what).Append('\n'); }
        if (world == null) { fails.Add("no map"); return; }
        if (_playMode) ExitPlayMode();
        Inst P(string p, float px, float pz, float yaw) { var r = DebugPlacePrefabAt(p, px, pz, yaw); if (!r.StartsWith("placed")) fails.Add(r); return instances[^1]; }
        const string DoorPath = "assets/prefabs/building/door.hinged/door.hinged.metal.prefab";
        var door = P(DoorPath, x, z, 0);
        var door2 = P(DoorPath, x + 6, z, 0);
        var dl = LkDoorsNear(door.Node.GlobalPosition, 2f).FirstOrDefault(d => d.Ent == door.Node);
        Check(dl != null && dl.Takes && dl.Follow != door.Node, $"door lock anchor: {(dl == null ? "none" : $"{dl.Anchor.Origin - door.Node.GlobalPosition} follow {dl.Follow.Name} takes {dl.Takes}")}");
        if (dl == null) return;
        var cl = P(LockCodePath, x + 3, z + 3, 0);
        // out of range
        Select(cl); _dcT = 0; DcCheckTick(0.2);
        Check(!_lkOk && _lkText.Contains("no door within 1 m"), "3 m away: " + _lkText);
        Check(_dcBox == null || !_dcBox.Visible, "no door highlighted");
        Check(_lkPad != null && _lkPad.Visible && _lkPadFor == cl && !_lkPadPlay, "selecting the code lock opens the keypad");
        // near the door (0.58 m from the anchor), then snap
        cl.Node.GlobalPosition = dl.Anchor.Origin + new Vector3(0.5f, -0.3f, 0f);
        _dcT = 0; DcCheckTick(0.2);
        Check(_lkOk && _lkText.Contains("locks door.hinged.metal (0.6 m)"), "0.58 m from the anchor: " + _lkText);
        string snap = LockSnapToDoor(cl);
        Check(cl.Node.GlobalPosition.DistanceTo(dl.Anchor.Origin) < 0.01f, $"Snap to door: {snap}, {cl.Node.GlobalPosition.DistanceTo(dl.Anchor.Origin):F3} m from the anchor");
        _dcT = 0; DcCheckTick(0.2);
        Check(_lkOk && _lkText.Contains("locks door.hinged.metal") && _lkText.Contains("no code set"), "on the door: " + _lkText);
        Check(_dcBox != null && _dcBox.Visible, "door highlighted");
        // keypad: type 1 2 3 4 (the 4th digit enters it), undo, redo
        foreach (var k in "1234") LockPadKey(k.ToString());
        Check(LockCode(cl) == "1234", $"keypad set the code: '{LockCode(cl)}' ({_lkPadMsg.Text})");
        _dcT = 0; DcCheckTick(0.2);
        Check(_lkText.Contains("code 1234"), "check text shows the code: " + _lkText);
        Undo();
        Check(LockCode(cl) == "", "undo removes it: '" + LockCode(cl) + "'");
        Redo();
        Check(LockCode(cl) == "1234", "redo: '" + LockCode(cl) + "'");
        LockPadKey("5"); LockPadKey("6"); LockPadKey("BS"); LockPadKey("C");
        Check(_lkEntry == "" && LockCode(cl) == "1234", "backspace / clear only edit the entry");
        // a second lock on the same door
        var cl2 = P(LockCodePath, x, z, 0);
        cl2.Node.GlobalTransform = new Transform3D(dl.Anchor.Basis, dl.Anchor.Origin + new Vector3(0.3f, 0, 0));
        Select(cl2); _dcT = 0; DcCheckTick(0.2);
        Check(!_lkOk && _lkText.Contains("already has a closer lock"), "second lock on the door: " + _lkText);
        Select(null);
        DeleteInst(cl2);
        // ghost snap (placement): a cursor point on the ground under door 2's lock anchor
        var dl2 = LkDoorsNear(door2.Node.GlobalPosition, 2f).First(d => d.Ent == door2.Node);
        _placePath = LockKeyPath; _lkSnapPending = null;
        var gx = new Transform3D(Basis.Identity, new Vector3(dl2.Anchor.Origin.X + 0.2f, SampleTerrain(dl2.Anchor.Origin.X, dl2.Anchor.Origin.Z), dl2.Anchor.Origin.Z + 0.15f));
        LockPlaceSnap(ref gx);
        Check(gx.Origin.DistanceTo(dl2.Anchor.Origin) < 0.01f, $"placing: the ghost snaps onto the free door's anchor ({gx.Origin.DistanceTo(dl2.Anchor.Origin):F2} m)");
        var gx1 = new Transform3D(Basis.Identity, new Vector3(dl.Anchor.Origin.X, SampleTerrain(dl.Anchor.Origin.X, dl.Anchor.Origin.Z), dl.Anchor.Origin.Z));
        LockPlaceSnap(ref gx1);
        Check(gx1.Origin.DistanceTo(dl.Anchor.Origin) > 0.3f, "no snap onto the door that already has a lock");
        _placePath = null; _lkSnapPending = null;
        var kl = P(LockKeyPath, x + 6, z, 0);
        kl.Node.GlobalTransform = gx;
        Select(kl); _dcT = 0; DcCheckTick(0.2);
        Check(_lkOk && _lkText.Contains("always locked"), "key lock on door 2: " + _lkText);
        Check(_lkPad == null || !_lkPad.Visible, "the keypad closed (a key lock has no code)");
        Select(null);
        // door controller (powered by a generator) on door 2
        var gen = P(IoTypePaths[Array.IndexOf(IoTypeNames, "Generator (static)")], x + 6, z + 4, 0);
        var dc = P(IoTypePaths[Array.IndexOf(IoTypeNames, "DoorController")], x + 6.3f, z, 0);
        int Rec(Inst i) { bool d = _ioDirty; int r = EnsureRec(i); _ioDirty = d; return r; }
        int rg = Rec(gen), rd = Rec(dc);
        Check(rg >= 0 && rd >= 0 && IOConnect(rg, 0, rd, 0, -1, -1), "generator → door controller on the key-locked door");
        // save
        if (!string.IsNullOrEmpty(path))
        {
            Check(SaveTo(path), "saved " + path);
            var w = RustBuild.MapIO.WorldFile.Load(path, out _, out _);
            var blob = FindExtBlob(w, w.prefabs.Count);
            string xml = blob != null ? ExtDecompress(blob.data) : "";
            Check(xml.Contains("<code>1234</code>"), "the map file has the code in its RustBuild data");
        }
        // play
        Vector3 ap = dl.Anchor.Origin;
        DebugEnterPlayAt(ap.X, ap.Z - 1.4f, Mathf.Pi);   // in front of door 1, facing +Z
        for (int i = 0; i < 6; i++) { IOSimTick(0.1f); LockFrame(0.1); DoorAnimTick(0.1f); }
        Check(_lkPlay != null && _lkPlay.Count == 2, $"play: {_lkPlay?.Count ?? 0} locks on doors");
        var ad1 = FindAnimDoor(dl.Follow); var ad2 = FindAnimDoor(dl2.Follow);
        bool Open(AnimDoor d) => d != null && (d.Open || d.Playing && !d.Closing);
        Check(Open(ad2), "door 2 (key lock) opened by its powered door controller");
        void Aim(Vector3 target)
        {
            var eye = _player.GlobalPosition + Vector3.Up * PlayEye; var dir = (target - eye).Normalized();
            _pYaw = Mathf.Atan2(-dir.X, -dir.Z); _pPitch = Mathf.Asin(Mathf.Clamp(dir.Y, -1f, 1f));
            _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
        }
        void E() => PlayInput(new InputEventKey { Keycode = Key.E, Pressed = true });
        Aim(ap + Vector3.Down * 0.2f);
        log.Append("hover: ").Append(PiDescribe(PiTargetAt(3.5f)).Replace("\n", " | ")).Append('\n');
        E();
        Check(_lkLastGate == "pad" && _lkPad.IsVisibleInTree() && _lkPadPlay && !Open(ad1), $"E on the code-locked door opens the keypad, door shut (gate {_lkLastGate})");
        foreach (var k in "0000") LockPadKey(k.ToString());
        Check(_lkLastGate == "denied" && !_lkAuth.Contains(cl), "wrong code denied: " + _lkPadMsg.Text);
        foreach (var k in "1234") LockPadKey(k.ToString());
        Check(_lkLastGate == "accepted" && _lkAuth.Contains(cl), "right code accepted: " + _lkPadMsg.Text);
        LockPadTick(1.0);
        Check(!_lkPad.Visible, "keypad closes");
        Aim(ap + Vector3.Down * 0.2f); E();
        for (int i = 0; i < 10; i++) { DoorAnimTick(0.1f); LockFrame(0.1); }
        Check(Open(ad1), "E now opens door 1");
        var lp = _lkPlay.First(p => p.Lock == cl);
        Check(cl.Node.GlobalPosition.DistanceTo(lp.Rest.Origin) > 0.2f, $"the code lock swings with the door ({cl.Node.GlobalPosition.DistanceTo(lp.Rest.Origin):F2} m)");
        // door 2 by hand: close it (open by the controller) → locked
        _player.GlobalPosition = new Vector3(dl2.Anchor.Origin.X, _player.GlobalPosition.Y, dl2.Anchor.Origin.Z - 1.4f);
        Aim(dl2.Anchor.Origin + Vector3.Down * 0.2f);
        _lkLastGate = ""; E();
        Check(_lkLastGate == "key" && Open(ad2), $"key-locked door: E is refused ({_lkLastGate}), the controller keeps it open");
        Check(_piToast != null && _piToast.Text.Contains("key lock"), "message: " + _piToast?.Text);
        ExitPlayMode();
        LockFrame(0.1);
        Check(cl.Node.GlobalPosition.DistanceTo(lp.Rest.Origin) < 0.01f && _lkAuth.Count == 0, "leaving play mode: lock back, unlocks forgotten");
    }

    void DeleteInst(Inst ins)
    {
        if (!InstAlive(ins)) return;
        Select(ins); DeleteSelected(); Select(null);
    }


    void LkCam(Vector3 eye, Vector3 at)
    {
        var f = (at - eye).Normalized();
        _yaw = Mathf.Atan2(-f.X, -f.Z); _pitch = Mathf.Asin(Mathf.Clamp(f.Y, -1f, 1f));
        _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
    }


}
