using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Train Test ▸ Auto fix: a fix for every collision the last run found, shown on the map before anything changes.
//   • Move the prefab sideways off the track (its colliders clear the train + clearance + 0.5 m; it keeps its height
//     above the ground), or delete it (rocks, cliffs, trees and other natural decor are deleted by default).
//   • Terrain over the track: cut the ground down to the track bed under the train's width, 45° banks.
//   • Move the map rail away from what it runs into (nodes near the hit shifted sideways with a smooth fall-off; a node
//     is added when none is close) — for monuments and other things that should stay.
// Per-collision Fix or Fix all: one undo step for everything applied, then the same check runs again.
public partial class Main
{
    sealed class TrFix
    {
        public TrHit Hit; public int Kind; public readonly List<int> Kinds = new(); public bool On = true; public string Why = "";
        public Vector3 P, T, Lat; public float Shift; public List<Aabb> Boxes = new(); public int Group;
        public Dictionary<int, short> Terr; public float TerrDepth, TerrLen; public VD[] RailAfter; public int RailNodes;
    }
    static readonly string[] TrFixNames = { "Move it", "Delete it", "Lower the terrain", "Move the rail", "Leave it", "Widen the bend", "Ease the slope" };
    readonly List<TrFix> _trainTestAutoFixFixes = new();
    VBoxContainer _trainTestAutoFixBox, _trainTestAutoFixRows; Button _trainTestAutoFixBtn, _trainTestAutoFixAll; Label _trainTestAutoFixHead; Node3D _trainTestAutoFixViz; TrRun _trainTestAutoFixFor;
    int _trainTestAutoFixGroup = -1; string _trainTestAutoFixLastApplied = "";

    // ---------------------------------------------------------------- UI (TrUi hook)
    void TrainTestAutoFixTrainUi(VBoxContainer box, HBoxContainer buttons)
    {
        _trainTestAutoFixBtn = new Button { Text = "Auto fix…", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Suggest a fix for every collision (move or delete the prefab, lower the terrain, move the rail), shown on the map before anything changes" };
        _trainTestAutoFixBtn.Pressed += () => { if (_trainTestAutoFixBox.Visible) TrainTestAutoFixClose(); else TrainTestAutoFixOpen(); };
        buttons.AddChild(_trainTestAutoFixBtn); buttons.MoveChild(_trainTestAutoFixBtn, 0);
        _trainTestAutoFixBox = new VBoxContainer { Visible = false };
        _trainTestAutoFixBox.AddThemeConstantOverride("separation", 4);
        _trainTestAutoFixHead = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _trainTestAutoFixHead.AddThemeColorOverride("font_color", new Color(0.55f, 0.85f, 1f));
        _trainTestAutoFixBox.AddChild(_trainTestAutoFixHead);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(360, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, Name = "FixScroll" };
        _trainTestAutoFixRows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _trainTestAutoFixRows.AddThemeConstantOverride("separation", 2);
        sc.AddChild(_trainTestAutoFixRows);
        _trainTestAutoFixBox.AddChild(sc);
        var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 8);
        _trainTestAutoFixAll = new Button { Text = "Fix all", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Apply every ticked fix (one undo step), then run the check again" };
        _trainTestAutoFixAll.Pressed += () => TrainTestAutoFixApply(_trainTestAutoFixFixes.Where(f => f.On && f.Kind != 4).ToList());
        var cancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, TooltipText = "Close the fix list without changing anything" };
        cancel.Pressed += TrainTestAutoFixClose;
        r.AddChild(_trainTestAutoFixAll); r.AddChild(cancel);
        _trainTestAutoFixBox.AddChild(r);
        box.AddChild(_trainTestAutoFixBox);
    }

    // TrUiList hook
    void TrainTestAutoFixTrainSync()
    {
        if (_trainTestAutoFixBtn == null || !GodotObject.IsInstanceValid(_trainTestAutoFixBtn)) return;
        var run = _trLast;
        bool can = _tr == null && run != null && run.Finished && run.Hits.Any(h => h.Sev == 0);
        _trainTestAutoFixBtn.Disabled = !can;
        _trainTestAutoFixBtn.Text = _trainTestAutoFixBox.Visible ? "Close fixes" : "Auto fix…";
        if (_trainTestAutoFixBox.Visible && (!can || run != _trainTestAutoFixFor)) TrainTestAutoFixClose();
    }

    public string TrainTestAutoFixOpen()
    {
        var run = _trLast;
        if (_tr != null || run == null || !run.Finished) return "no finished run";
        TrainTestAutoFixPlan(run);
        _trainTestAutoFixFor = run;
        TrainTestAutoFixRows();
        _trainTestAutoFixBox.Visible = true;
        _trainTestAutoFixBtn.Text = "Close fixes";
        TrainTestAutoFixViz();
        return $"ok {_trainTestAutoFixFixes.Count} fix(es)";
    }

    void TrainTestAutoFixClose()
    {
        if (_trainTestAutoFixBox != null) _trainTestAutoFixBox.Visible = false;
        if (_trainTestAutoFixBtn != null && GodotObject.IsInstanceValid(_trainTestAutoFixBtn)) _trainTestAutoFixBtn.Text = "Auto fix…";
        _trainTestAutoFixFixes.Clear(); _trainTestAutoFixFor = null;
        SimFree(_trainTestAutoFixViz); _trainTestAutoFixViz = null;
    }

    void TrainTestAutoFixRows()
    {
        foreach (var c in _trainTestAutoFixRows.GetChildren()) { _trainTestAutoFixRows.RemoveChild(c); c.QueueFree(); }
        int n = 0;
        foreach (var f in _trainTestAutoFixFixes)
        {
            var fx = f;
            var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 4);
            var on = new CheckBox { ButtonPressed = f.On, FocusMode = Control.FocusModeEnum.None, TooltipText = "Include in Fix all", Disabled = f.Kinds.Count == 1 && f.Kinds[0] == 4 };
            on.Toggled += v => { fx.On = v; TrainTestAutoFixViz(); };
            var lb = new Button { Text = TrainTestAutoFixText(f), Flat = true, Alignment = HorizontalAlignment.Left, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None,
                TooltipText = $"{(f.Hit.Terrain ? "Terrain over the track" : f.Hit.Name)} · {f.Hit.Rail} · {f.Hit.Along:0} m\n{f.Why}\nClick to fly there" };
            lb.AddThemeColorOverride("font_color", f.Kind == 4 ? new Color(0.7f, 0.72f, 0.76f) : new Color(0.92f, 0.94f, 0.97f));
            lb.Pressed += () => { if (InstAlive(fx.Hit.Ins) && !SelBlocked(fx.Hit.Ins)) Select(fx.Hit.Ins); if (_trUi != null) _trUi.Follow.ButtonPressed = false; FocusEntity(fx.Hit.Point, 25f); };
            var opt = new OptionButton { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(104, 0), FitToLongestItem = false, TooltipText = "How to fix it" };
            foreach (int k in f.Kinds) opt.AddItem(TrFixNames[k], k);
            opt.Selected = Math.Max(0, f.Kinds.IndexOf(f.Kind));
            opt.ItemSelected += i => { fx.Kind = fx.Kinds[(int)i]; lb.Text = TrainTestAutoFixText(fx); TrainTestAutoFixViz(); };
            var go = new Button { Text = "Fix", FocusMode = Control.FocusModeEnum.None, TooltipText = "Apply only this fix (one undo step) and run the check again" };
            go.Pressed += () => { if (fx.Kind != 4) TrainTestAutoFixApply(new List<TrFix> { fx }); };
            go.Disabled = f.Kinds.Count == 1 && f.Kinds[0] == 4;
            row.AddChild(on); row.AddChild(lb); row.AddChild(opt); row.AddChild(go);
            _trainTestAutoFixRows.AddChild(row); n++;
        }
        _trainTestAutoFixRows.GetParent<ScrollContainer>().CustomMinimumSize = new Vector2(360, Mathf.Min(240, 6 + 34 * n));
        int fixable = _trainTestAutoFixFixes.Count(f => f.Kind != 4);
        _trainTestAutoFixHead.Text = n == 0 ? "No collisions to fix." : $"{n} collision(s), {fixable} with a fix. The changes are drawn on the map (green = new place, red = deleted, blue = new rail / lowered ground). Pick another fix in the list if you like.";
        _trainTestAutoFixAll.Disabled = fixable == 0;
    }

    static string TrainTestAutoFixCompass(Vector3 d)
    {
        float a = Mathf.RadToDeg(Mathf.Atan2(d.X, -d.Z));
        string[] n = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
        return n[((int)Mathf.Round(a / 45f) % 8 + 8) % 8];
    }

    string TrainTestAutoFixText(TrFix f)
    {
        string nm = f.Hit.Terrain ? "terrain" : f.Hit.Name;
        return f.Kind switch
        {
            0 => $"Move {nm} {Mathf.Abs(f.Shift):0.0} m {TrainTestAutoFixCompass(f.Lat * Mathf.Sign(f.Shift))}",
            1 => $"Delete {nm}",
            2 => $"Lower the terrain along {f.TerrLen:0} m (up to {f.TerrDepth:0.0} m)",
            3 => $"Move the rail {Mathf.Abs(f.Shift):0.0} m away from {nm}",
            5 => "Widen the bend",
            6 => "Ease the slope",
            _ => $"{nm}: {(f.Kinds.Count == 1 ? "no automatic fix" : "leave it")}",
        };
    }

    // ---------------------------------------------------------------- planning
    (TrSpline s, float d) TrainTestAutoFixAt(TrRun run, int group, float along)
    {
        var g = run.Groups[group]; TrSpline last = null;
        foreach (int pi in g.Pieces) { var s = run.Sp[pi]; last = s; if (along <= s.GroupOff + s.Len) return (s, Mathf.Clamp(along - s.GroupOff, 0f, s.Len)); }
        return (last, last?.Len ?? 0f);
    }

    static float TrainTestAutoFixHalfWidth(TrRun run)
    {
        float w = 1.6f;
        foreach (var c in (run.Above ?? new()).Concat(run.Below ?? new()))
            w = Mathf.Max(w, c.Env != null ? c.Env.Half.X + Mathf.Abs(c.Env.O.X) : c.Size.X * 0.5f);
        return w;
    }

    static bool TrainTestAutoFixNatural(string path)
    {
        string p = (path ?? "").ToLowerInvariant();
        if (p.Contains("powerline") || p.Contains("/monument/")) return false;
        return p.Contains("/decor/") || p.Contains("/resource/") || p.Contains("/nature/") || p.Contains("/collectable/") || p.Contains("/foliage/")
            || p.Contains("rock") || p.Contains("cliff") || p.Contains("tree") || p.Contains("bush") || p.Contains("boulder");
    }

    void TrainTestAutoFixPlan(TrRun run)
    {
        _trainTestAutoFixFixes.Clear();
        float clear = TrainTestAutoFixHalfWidth(run) + run.Margin + 0.5f;
        _trainTestAutoFixGroup = run.What == "all rails" ? -1 : run.Groups.FindIndex(g => g.Name == run.What);
        foreach (var h in run.Hits.Where(x => x.Sev == 0).OrderBy(x => x.Group).ThenBy(x => x.Along))
        {
            if (RailBendsPlan(run, h)) continue;   // rail51 (RailBends.cs): tight bends
            if (RailTrackBedPlan(run, h)) continue;   // track52 (RailTrackBed.cs): slope kinks
            var f = new TrFix { Hit = h, Group = h.Group };
            var (s, d) = TrainTestAutoFixAt(run, h.Group, h.Along);
            if (s == null) continue;
            f.P = TrAt(s, d);
            var t = TrAt(s, Mathf.Min(s.Len, d + 1f)) - TrAt(s, Mathf.Max(0f, d - 1f)); t.Y = 0f;
            f.T = t.LengthSquared() > 1e-6f ? t.Normalized() : Vector3.Forward;
            f.Lat = f.T.Cross(Vector3.Up).Normalized();
            var pv = run.Groups[h.Group].Path;
            if (h.Terrain)
            {
                TrainTestAutoFixPlanTerrain(run, f, clear);
                if (f.Terr != null && f.Terr.Count > 0) f.Kinds.Add(2); else f.Why = "The ground is already below the track bed here (a terrain hole edge or a tunnel mouth?).";
                f.Kinds.Add(4); f.Kind = f.Kinds[0];
                _trainTestAutoFixFixes.Add(f);
                continue;
            }
            // what to clear: every collider of the prefab the train meets
            if (h.Ins != null) foreach (var c in run.W.Cols) { if (c.Ins == h.Ins) f.Boxes.Add(c.Box); }
            if (f.Boxes.Count == 0) f.Boxes.AddRange(h.Boxes);
            float minL = float.MaxValue, maxL = float.MinValue; Vector3 ctr = Vector3.Zero; int nc = 0;
            foreach (var b in f.Boxes)
                for (int k = 0; k < 8; k++)
                {
                    var q = b.Position + new Vector3((k & 1) != 0 ? b.Size.X : 0, (k & 2) != 0 ? b.Size.Y : 0, (k & 4) != 0 ? b.Size.Z : 0);
                    float l = (q - f.P).Dot(f.Lat); minL = Mathf.Min(minL, l); maxL = Mathf.Max(maxL, l); ctr += q; nc++;
                }
            float side = nc > 0 ? ((ctr / nc) - f.P).Dot(f.Lat) : 1f;
            f.Shift = side >= 0f ? Mathf.Max(1f, clear - minL) : -Mathf.Max(1f, clear + maxL);
            string path = h.Ins != null ? InstPath(h.Ins) ?? "" : "";
            bool alive = InstAlive(h.Ins) && h.Ins.Node.IsInsideTree() && !EntProxySet.Contains(h.Ins) && !SelBlocked(h.Ins);
            bool monument = path.Contains("/monument/", StringComparison.OrdinalIgnoreCase) || (h.Ins != null && run.Groups.Any(g => g.Ins == h.Ins));
            bool natural = TrainTestAutoFixNatural(path);
            bool canMove = alive && !monument && Mathf.Abs(f.Shift) <= 25f;
            bool canRail = pv != null && pv.Data?.nodes != null && Mathf.Abs(f.Shift) <= 25f;
            if (canRail) TrainTestAutoFixPlanRail(f, pv);
            if (f.RailAfter == null) canRail = false;
            if (alive && natural) f.Kinds.Add(1);
            if (canMove) f.Kinds.Add(0);
            if (canRail) f.Kinds.Add(3);
            if (alive && !monument && !natural) f.Kinds.Add(1);
            f.Kinds.Add(4);
            f.Kind = f.Kinds[0];
            f.Why = f.Kind == 4 ? (monument ? "Part of a monument on a monument's own track: move the monument or the track by hand." : "Too big to move out of the way automatically.")
                  : natural ? "Natural decor: deleted by default." : monument ? "Part of a monument: the rail moves instead." : "Moved sideways off the track.";
            _trainTestAutoFixFixes.Add(f);
        }
    }

    // ground over the track bed under the train (+ clearance), 45° banks, only lowered
    void TrainTestAutoFixPlanTerrain(TrRun run, TrFix f, float clear)
    {
        if (_heightRaw == null) return;
        var h = f.Hit; var g = run.Groups[h.Group];
        // the check reads the terrain on the coarser collision grid (bilinear): keep that grid's cells on the bed too
        float cg = Mathf.Max(RailTrackBedFine ? _heightSize / (_heightRes - 1f) : _terrScale, 0.5f);   // track52: Train Test reads every height texel
        clear += cg * 1.5f;
        float behind = run.Cars.Count > 0 ? run.Cars[0].FWtoBC + run.Cars.Skip(1).Sum(c => c.FWtoFC + c.FWtoBC) : 0f, ahead = run.Cars.Count > 0 ? run.Cars[0].FWtoFC : 0f;   // track52: the row is where the front wheel was; the car that met the ground may be a wagon further back
        float a0 = Mathf.Max(0f, h.Along - behind - 6f - cg * 2f), a1 = Mathf.Min(g.Len, h.AlongEnd + ahead + 6f + cg * 2f);
        int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
        var t = new Dictionary<int, short>(); float depth = 0f;
        const float bank = 10f;
        float step = Mathf.Max(0.25f, mps * 0.5f);
        for (float a = a0; a <= a1 + 1e-3f; a += step)
        {
            var (s, d) = TrainTestAutoFixAt(run, h.Group, a);
            if (s == null) break;
            var p = TrAt(s, d);
            var tg = TrAt(s, Mathf.Min(s.Len, d + 0.5f)) - TrAt(s, Mathf.Max(0f, d - 0.5f)); tg.Y = 0f;
            if (tg.LengthSquared() < 1e-8f) continue;
            var lat = tg.Normalized().Cross(Vector3.Up).Normalized();
            float bed = p.Y - TrRailLift;
            for (float o = -(clear + bank); o <= clear + bank + 1e-3f; o += step)
            {
                var q = p + lat * o;
                int ci = (int)Mathf.Round((q.Z + half) / mps), cj = (int)Mathf.Round((q.X + half) / mps);
                if (ci < 0 || cj < 0 || ci >= res || cj >= res) continue;
                int idx = ci * res + cj;
                float allowed = bed + Mathf.Max(0f, Mathf.Abs(o) - clear);
                short cur = t.TryGetValue(idx, out var v) ? v : _heightRaw[idx];
                float ch = YOff + cur / 32766f * MaxH;
                if (ch <= allowed + 0.01f) continue;
                short nr = (short)Math.Clamp((allowed - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
                if (nr >= cur) continue;
                depth = Mathf.Max(depth, (YOff + _heightRaw[idx] / 32766f * MaxH) - allowed);
                t[idx] = nr;
            }
        }
        f.Terr = t; f.TerrDepth = depth; f.TerrLen = a1 - a0;
    }

    // rail nodes near the hit shifted away from the obstacle (smooth fall-off), a node added at the hit when none is near
    void TrainTestAutoFixPlanRail(TrFix f, PathViz pv)
    {
        var nodes = CloneNodes(pv.Data.nodes);
        if (nodes.Length < 2) return;
        bool ny = PathUsesNodeY(pv.Data);
        Vector3 G(VD n) => new(n.x, 0f, -n.z);
        var hp = new Vector3(f.P.X, 0f, f.P.Z);
        float R = Mathf.Max(30f, Mathf.Abs(f.Shift) * 6f);
        int near = -1; float nd = float.MaxValue;
        for (int i = 0; i < nodes.Length; i++) { float d = G(nodes[i]).DistanceTo(hp); if (d < nd) { nd = d; near = i; } }
        if (nd > R * 0.4f)
        {
            int seg = 0; float sd = float.MaxValue;
            for (int i = 0; i + 1 < nodes.Length; i++)
            {
                var c = Geometry3D.GetClosestPointToSegment(hp, G(nodes[i]), G(nodes[i + 1]));
                float d = c.DistanceTo(hp); if (d < sd) { sd = d; seg = i; }
            }
            var l = nodes.ToList();
            l.Insert(seg + 1, new VD(f.P.X, ny ? f.P.Y - TrRailLift : 0f, -f.P.Z));
            nodes = l.ToArray(); near = seg + 1;
        }
        // distance along the node line from the node nearest the hit
        var dist = new float[nodes.Length];
        for (int i = near + 1; i < nodes.Length; i++) dist[i] = dist[i - 1] + G(nodes[i]).DistanceTo(G(nodes[i - 1]));
        for (int i = near - 1; i >= 0; i--) dist[i] = dist[i + 1] + G(nodes[i]).DistanceTo(G(nodes[i + 1]));
        float s = -f.Shift; int moved = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (dist[i] >= R) continue;
            if ((i == 0 || i == nodes.Length - 1) && dist[i] > 0.5f) continue;   // keep the ends joined where they are
            float w = 0.5f * (1f + Mathf.Cos(Mathf.Pi * dist[i] / R));
            nodes[i].x += f.Lat.X * s * w; nodes[i].z += -f.Lat.Z * s * w; moved++;
        }
        if (moved == 0) return;
        f.RailAfter = nodes; f.RailNodes = moved;
    }

    // ---------------------------------------------------------------- preview
    void TrainTestAutoFixViz()
    {
        SimFree(_trainTestAutoFixViz); _trainTestAutoFixViz = null;
        if (_trainTestAutoFixFixes.Count == 0) return;
        _trainTestAutoFixViz = new Node3D { Name = "TrainAutoFix" };
        SimRoot().AddChild(_trainTestAutoFixViz);
        var lines = new List<(Vector3, Color)>();
        var green = new Color(0.3f, 1f, 0.45f); var red = new Color(1f, 0.2f, 0.15f); var blue = new Color(0.35f, 0.75f, 1f); var orange = new Color(1f, 0.6f, 0.2f);
        void Box(Aabb b, Color c)
        {
            int[] e = { 0, 1, 1, 3, 3, 2, 2, 0, 4, 5, 5, 7, 7, 6, 6, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
            foreach (int i in e) lines.Add((b.Position + new Vector3((i & 1) != 0 ? b.Size.X : 0, (i & 2) != 0 ? b.Size.Y : 0, (i & 4) != 0 ? b.Size.Z : 0), c));
        }
        foreach (var f in _trainTestAutoFixFixes)
        {
            if (!f.On || f.Kind == 4) continue;
            if (f.Kind == 0)
            {
                var mv = f.Lat * f.Shift;
                foreach (var b in f.Boxes) { Box(b, orange); Box(new Aabb(b.Position + mv, b.Size), green); }
                var c = f.Boxes.Count > 0 ? f.Boxes[0].GetCenter() : f.Hit.Point;
                lines.Add((c, green)); lines.Add((c + mv, green));
            }
            else if (f.Kind == 1)
                foreach (var b in f.Boxes)
                {
                    Box(b, red);
                    var p0 = b.Position; var p1 = b.End;
                    lines.Add((p0, red)); lines.Add((p1, red));
                    lines.Add((new Vector3(p1.X, p0.Y, p0.Z), red)); lines.Add((new Vector3(p0.X, p1.Y, p1.Z), red));
                }
            else if (f.Kind == 2 && f.Terr != null)
            {
                int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
                foreach (var (idx, v) in f.Terr)
                {
                    int ci = idx / res, cj = idx % res;
                    float x = -half + cj * mps, z = -half + ci * mps, y = YOff + v / 32766f * MaxH;
                    lines.Add((new Vector3(x, y + 0.05f, z), blue)); lines.Add((new Vector3(x, y + 0.6f, z), blue));
                }
            }
            else if ((f.Kind == 3 || f.Kind == 5 || f.Kind == 6) && f.RailAfter != null)
            {
                var pv = _trLast?.Groups[f.Group].Path;
                bool ny = pv != null && PathUsesNodeY(pv.Data);
                Vector3 W(VD n) => new(n.x, (ny ? n.y : SampleTerrain(n.x, -n.z)) + 1.2f, -n.z);
                for (int i = 0; i + 1 < f.RailAfter.Length; i++) { lines.Add((W(f.RailAfter[i]), blue)); lines.Add((W(f.RailAfter[i + 1]), blue)); }
            }
        }
        if (lines.Count == 0) return;
        var im = new ImmediateMesh();
        im.SurfaceBegin(Mesh.PrimitiveType.Lines, SimOilRigClearanceMat(true));
        foreach (var (p, c) in lines) { im.SurfaceSetColor(c); im.SurfaceAddVertex(p); }
        im.SurfaceEnd();
        _trainTestAutoFixViz.AddChild(new MeshInstance3D { Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }

    // ---------------------------------------------------------------- apply (one undo step) + run again
    string TrainTestAutoFixApply(List<TrFix> fixes)
    {
        fixes = fixes.Where(f => f.Kind != 4).ToList();
        if (fixes.Count == 0) return "nothing to fix";
        var ops = new List<IUndoable>();
        var done = new HashSet<Inst>();
        int moved = 0, deleted = 0, terr = 0, rails = 0;
        rails += RailBendsApply(fixes, ops);   // rail51 (RailBends.cs)
        rails += RailTrackBedApply(fixes, ops);   // track52 (RailTrackBed.cs)
        // rails: every fix on the same rail in turn on one node list
        foreach (var grp in fixes.Where(f => f.Kind == 3).GroupBy(f => f.Group))
        {
            var pv = _trLast.Groups[grp.Key].Path;
            if (pv?.Data?.nodes == null) continue;
            var before = CloneNodes(pv.Data.nodes);
            foreach (var f in grp) { TrainTestAutoFixPlanRail(f, pv); if (f.RailAfter != null) { pv.Data.nodes = f.RailAfter; rails++; } }
            var after = CloneNodes(pv.Data.nodes);
            pv.Data.nodes = before;
            var op = new PathNodesOp(this, pv, "train fix: rail", before, after, pv.Data.start, pv.Data.end, pv.Data.start, pv.Data.end, -1, -1);
            op.DoRedo(); ops.Add(op);
        }
        foreach (var f in fixes.Where(f => f.Kind == 0 || f.Kind == 1))
        {
            var ins = f.Hit.Ins;
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !done.Add(ins)) continue;
            if (f.Kind == 0)
            {
                var b = ins.Node.GlobalTransform; var a = b;
                var o = b.Origin + f.Lat * f.Shift;
                o.Y = b.Origin.Y + SampleTerrain(o.X, o.Z) - SampleTerrain(b.Origin.X, b.Origin.Z);
                a.Origin = o;
                var op = new TransformOp(this, ins, b, a); op.DoRedo(); ops.Add(op); moved++;
            }
            else if (ins.Node.GetParent() is Node3D parent)
            {
                var op = new DeleteOp(this, ins, parent); op.DoRedo(); ops.Add(op); deleted++;
            }
        }
        var tf = fixes.Where(f => f.Kind == 2 && f.Terr != null && f.Terr.Count > 0).ToList();
        if (tf.Count > 0 && _heightRaw != null)
        {
            var news = new Dictionary<int, short>();
            foreach (var f in tf) foreach (var (idx, v) in f.Terr) news[idx] = news.TryGetValue(idx, out var o) ? Math.Min(o, v) : v;
            int res = _heightRes, sc = Step * Chunk;
            var idxs = news.Keys.ToArray(); var olds = idxs.Select(i => _heightRaw[i]).ToArray(); var nv = idxs.Select(i => news[i]).ToArray();
            int mini = idxs.Min(i => i / res), maxi = idxs.Max(i => i / res), minj = idxs.Min(i => i % res), maxj = idxs.Max(i => i % res);
            int imin = Math.Clamp((mini - 2) / sc, 0, _chunksX - 1), imax = Math.Clamp((maxi + 2) / sc, 0, _chunksX - 1), jmin = Math.Clamp((minj - 2) / sc, 0, _chunksX - 1), jmax = Math.Clamp((maxj + 2) / sc, 0, _chunksX - 1);
            var op = new SculptOp(this, idxs, olds, nv, imin, imax, jmin, jmax);
            op.DoRedo(); ops.Add(op); terr = tf.Count;
            TsSettle(TsSnapFromChange(idxs, olds), null, ops);   // rocks51: rocks / decor the lowered ground leaves in the air
        }
        if (ops.Count == 0) return "nothing changed";
        Push(new CompositeOp($"train auto fix ({ops.Count})", ops));
        _trainTestAutoFixLastApplied = $"moved {moved}, deleted {deleted}, terrain {terr}, rail {rails}";
        GD.Print($"[trainfix] applied {fixes.Count} fix(es): {_trainTestAutoFixLastApplied} — one undo step");
        Notify($"Train test: {fixes.Count} fix(es) applied ({string.Join(", ", new[] { moved > 0 ? $"{moved} moved" : null, deleted > 0 ? $"{deleted} deleted" : null, terr > 0 ? $"terrain lowered in {terr} place(s)" : null, rails > 0 ? $"rail moved at {rails} place(s)" : null }.Where(x => x != null))}). Ctrl+Z undoes them all. Checking again…");
        TrainTestAutoFixClose();
        _trSig = null;
        int grpRun = _trainTestAutoFixGroup;
        bool anim = _trOptAnim; _trOptAnim = false;
        TrStart(grpRun >= 0 && _trGroups != null && grpRun < _trGroups.Count ? grpRun : -1);
        _trOptAnim = anim;
        return "ok " + _trainTestAutoFixLastApplied;
    }
}
