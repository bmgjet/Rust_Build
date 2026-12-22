using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;
using PdNpcPath = RustBuild.MapIO.PdNpcPath;

namespace RustBuild;

// NPC patrol paths: scientists walk a path you draw, attack players who shoot them or that they see / hear, and go back to
// the path when the player is dead or lost. A PathViz with BlobKind 5 (any number per map, nodes at their own height,
// put on the ground when dragged), edited with the normal path tool; Path Tools ▸ NPC tab holds the patrol's settings:
// number of scientists, scientist type (the game's scientist prefabs), loop or back and forth, respawn time, aggro range,
// wait at every node, walking speed. Saved as NPC paths + NPC spawners in the prefab / entity data block (NpcPatrolsExtension.cs), which
// the server extension runs; old maps' <npcPatrol> elements of the RustBuild data are converted on load. Play mode
// simulates them (NpcPatrolsPlay.cs). Scientist k of N starts at k/N of the way along the path and walks to the nearest
// node, then forwards (the extension's rule).
public partial class Main
{
    sealed class NpCfg
    {
        public int Route, Speed, Count = 2; public string Type = NpTypes[0].Prefab;   // Route 0 loop, 1 back and forth, 2 to the end and stop; Speed = NpSpeedNames
        public float Respawn = 300f, Aggro = 30f, Wait = 0f;
        public float Health, Damage, Aim; public string Corpse = "";   // NPC settings, 0 / "" = the game's (NpcPatrolsExtension.cs: the spawner record's Health, DamageScale, AimConeScale, CorpseLoot)
        public bool Loop => Route == 0;
        public bool Enabled => Count > 0;
        public NpCfg Clone() => (NpCfg)MemberwiseClone();
        public bool Same(NpCfg o) => o != null && Route == o.Route && Speed == o.Speed && Count == o.Count && Type == o.Type && Respawn == o.Respawn && Aggro == o.Aggro && Wait == o.Wait
            && Health == o.Health && Damage == o.Damage && Aim == o.Aim && (Corpse ?? "") == (o.Corpse ?? "");
    }
    sealed class NpPatrol
    {
        public PathViz Pv; public NpCfg Cfg = new();
        // NpcPatrolsExtension.cs: the NPC path's id in the protected data and what was read (unchanged parts are written back as read)
        public uint PathId; public int PathIx; public List<uint> SpawnerIds = new();
        public uint ZoneId;   // the patrol's own AI zone record (NpxZoneEntity)
        public PdNpcPath Src; public VD[] SrcNodes; public NpCfg SrcCfg; public string SrcName; public List<System.Text.Json.Nodes.JsonObject> SrcSpawners; public System.Text.Json.Nodes.JsonObject SrcSpline;
    }

    // the game's scientist prefabs: name, prefab, health, weapon used by the play mode simulation (0 SMG, 1 rifle, 2 shotgun, 3 pistol, 4 LMG)
    const string NpPfx = "assets/rust.ai/agents/npcplayer/humannpc/scientist/";
    static readonly (string Name, string Prefab, float Hp, int Weapon)[] NpTypes =
    {
        ("Scientist (patrol)", NpPfx + "scientistnpc_patrol.prefab", 150f, 0),
        ("Scientist (patrol, arctic)", NpPfx + "scientistnpc_patrol_arctic.prefab", 150f, 0),
        ("Scientist (roaming)", NpPfx + "scientistnpc_roam.prefab", 150f, 0),
        ("Scientist (night vision)", NpPfx + "scientistnpc_roam_nvg_variant.prefab", 150f, 0),
        ("Heavy scientist", NpPfx + "scientistnpc_heavy.prefab", 300f, 4),
        ("Oil rig scientist", NpPfx + "scientistnpc_oilrig.prefab", 150f, 1),
        ("Cargo ship scientist", NpPfx + "scientistnpc_cargo.prefab", 150f, 0),
        ("Scientist with LR-300", NpPfx + "scientistnpc_full_lr300.prefab", 150f, 1),
        ("Scientist with MP5", NpPfx + "scientistnpc_full_mp5.prefab", 150f, 0),
        ("Scientist with shotgun", NpPfx + "scientistnpc_full_shotgun.prefab", 150f, 2),
        ("Scientist with pistol", NpPfx + "scientistnpc_full_pistol.prefab", 150f, 3),
        ("Scientist with any gun", NpPfx + "scientistnpc_full_any.prefab", 150f, 0),
        ("Junkpile scientist (pistol)", NpPfx + "scientistnpc_junkpile_pistol.prefab", 150f, 3),
    };
    static int NpTypeIx(string prefab) { for (int i = 0; i < NpTypes.Length; i++) if (NpTypes[i].Prefab == prefab) return i; return 0; }

    readonly Dictionary<PathViz, NpPatrol> _np = new();
    NpCfg _npNew = new();   // settings for the next new patrol (and shown while no patrol is selected)
    const int NpMaxCount = 50;
    static readonly Color NpCol = new(1f, 0.32f, 0.42f), NpColOff = new(0.6f, 0.55f, 0.58f), NpColNpc = new(0.3f, 0.6f, 1f);

    IEnumerable<NpPatrol> NpLive => _np.Values.Where(e => _pathVizes.Contains(e.Pv));
    NpPatrol NpOf(PathViz pv) => pv != null && pv.BlobKind == 5 && _np.TryGetValue(pv, out var e) ? e : null;
    NpPatrol NpSel => NpOf(_selPath);

    void NpMapReset() { _np.Clear(); _npHotBuilt.Clear(); _npUiSig = null; NpPlayClear(); }

    static Vector3 NpG(VD n) => new(n.x, n.y, -n.z);

    // patrol polyline in Godot space; closed (last → first) for a loop with 3+ nodes
    static List<Vector3> NpLine(PathViz pv, bool loop)
    {
        var l = pv.Data.nodes.Select(NpG).ToList();
        if (loop && l.Count >= 3) l.Add(l[0]);
        return l;
    }
    static float NpLen(List<Vector3> l) { float s = 0f; for (int i = 1; i < l.Count; i++) s += new Vector2(l[i].X - l[i - 1].X, l[i].Z - l[i - 1].Z).Length(); return s; }

    // Start of scientist k of n: arc length k/n of the loop or of the path; returns the position and the node after it (dir +1).
    static Vector3 NpStartAt(List<Vector3> nodes, bool loop, int k, int n, out int next, out int dir)
    {
        next = 0; dir = 1;
        if (nodes.Count == 0) return Vector3.Zero;
        if (nodes.Count == 1) return nodes[0];
        bool closed = loop && nodes.Count >= 3;
        var pts = new List<Vector3>(nodes); if (closed) pts.Add(nodes[0]);
        float len = NpLen(pts), s = n <= 0 ? 0f : len * k / n;
        float acc = 0f;
        for (int i = 1; i < pts.Count; i++)
        {
            float seg = new Vector2(pts[i].X - pts[i - 1].X, pts[i].Z - pts[i - 1].Z).Length();
            if (acc + seg >= s || i == pts.Count - 1)
            {
                float t = seg > 1e-4f ? Mathf.Clamp((s - acc) / seg, 0f, 1f) : 0f;
                if (dir > 0) next = i % nodes.Count; else next = i - 1;
                return pts[i - 1].Lerp(pts[i], t);
            }
            acc += seg;
        }
        return pts[0];
    }

    // the node after i (AIMovePointPath.GetNextPointIndex: loop wraps, back and forth turns round at the ends)
    static int NpNext(int i, ref int dir, int n, bool loop)
    {
        if (n <= 1) return 0;
        int j = i + dir;
        if (j < 0) { if (loop) j = n - 1; else { j = 1; dir = 1; } }
        else if (j >= n) { if (loop) j = 0; else { j = n - 2; dir = -1; } }
        return j;
    }

    // ---------------------------------------------------------------- viz
    PathViz NpMakeViz(VD[] nodes, NpCfg cfg, string name)
    {
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        var mi = new MeshInstance3D { Name = "NpcPatrol", MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        var pv = new PathViz { Data = new PD { name = name, spline = false, width = 1.5f, nodes = nodes }, Mesh = mi, Index = -2, BlobKind = 5, InterestNodesRaw = new XElement("interestNodes"), ApcIndex = -1 };
        _np[pv] = new NpPatrol { Pv = pv, Cfg = cfg.Clone() };
        _pathVizes.Add(pv);
        RebuildPathViz(pv);
        return pv;
    }

    string NpNextName()
    {
        var used = new HashSet<string>(_pathVizes.Where(p => p.BlobKind == 5).Select(p => p.Data.name ?? ""));
        for (int i = 1; ; i++) if (!used.Contains($"NPC patrol {i}")) return $"NPC patrol {i}";
    }

    // Hook (RebuildPathViz): a ribbon 1 m wide on the ground (or at the node heights off the ground) with chevrons in the
    // walking direction (both ways for back and forth), a post at every node (a plate where they wait), a blue marker at
    // every scientist's start and, while selected, its aggro range as a ring.
    ArrayMesh NpMesh(PathViz pv, out Aabb bounds)
    {
        bounds = new Aabb();
        var e = NpOf(pv); var n = pv.Data.nodes;
        if (e == null || n == null || n.Length < 1) return null;
        var c = e.Cfg; bool hot = _selPath == pv;
        if (hot) _npHotBuilt.Add(pv); else _npHotBuilt.Remove(pv);
        var v = new List<Vector3>(); var col = new List<Color>(); var idx = new List<int>();
        void Tri(Vector3 a, Vector3 b, Vector3 d, Color k) { int q = v.Count; v.Add(a); v.Add(b); v.Add(d); col.Add(k); col.Add(k); col.Add(k); idx.Add(q); idx.Add(q + 1); idx.Add(q + 2); }
        void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color k) { Tri(a, b, cc, k); Tri(a, cc, d, k); }
        var baseCol = c.Enabled ? NpCol : NpColOff;
        var rib = hot ? baseCol : baseCol.Darkened(0.3f);
        var chev = hot ? new Color(1f, 0.95f, 0.9f) : new Color(1f, 0.85f, 0.8f).Darkened(0.25f);
        var line = NpLine(pv, c.Loop);
        float Y(Vector3 a, Vector3 b, float t)
        {
            var p = a.Lerp(b, t);
            bool ground = Mathf.Abs(a.Y - HeightAt(a.X, a.Z)) < 1.5f && Mathf.Abs(b.Y - HeightAt(b.X, b.Z)) < 1.5f;
            return (ground ? HeightAt(p.X, p.Z) : p.Y) + 0.18f;
        }
        for (int s = 0; s + 1 < line.Count; s++)
        {
            var a = line[s]; var b = line[s + 1];
            var d = new Vector3(b.X - a.X, 0f, b.Z - a.Z); float len = d.Length(); if (len < 1e-3f) continue;
            var f = d / len; var perp = f.Cross(Vector3.Up) * 0.5f;
            bool closing = c.Loop && s == line.Count - 2 && line.Count > n.Length;
            var rc = closing ? rib.Darkened(0.3f) : rib;
            int k = Mathf.Max(1, Mathf.CeilToInt(len / 4f));
            var p0 = new Vector3(a.X, Y(a, b, 0f), a.Z);
            for (int i = 1; i <= k; i++)
            {
                float t = i / (float)k; var p1 = a.Lerp(b, t); p1.Y = Y(a, b, t);
                Quad(p0 - perp, p0 + perp, p1 + perp, p1 - perp, rc);
                p0 = p1;
            }
            int m = Mathf.Max(1, (int)(len / 6f));
            for (int i = 0; i < m; i++)
            {
                float t = (i + 0.5f) / m; var p = a.Lerp(b, t); p.Y = Y(a, b, t) + 0.03f;
                var fw = c.Route == 1 && (i & 1) == 1 ? -f : f;
                var sd = fw.Cross(Vector3.Up) * 0.38f;
                Tri(p + fw * 0.45f, p - fw * 0.3f + sd, p - fw * 0.3f - sd, chev);
            }
        }
        var post = hot ? new Color(1f, 0.6f, 0.65f) : new Color(0.8f, 0.45f, 0.5f);
        foreach (var nd in n)
        {
            var p = NpG(nd); float g = Mathf.Min(HeightAt(p.X, p.Z), p.Y);
            Quad(new Vector3(p.X - 0.12f, g, p.Z), new Vector3(p.X + 0.12f, g, p.Z), new Vector3(p.X + 0.12f, p.Y + 1.8f, p.Z), new Vector3(p.X - 0.12f, p.Y + 1.8f, p.Z), post);
            Quad(new Vector3(p.X, g, p.Z - 0.12f), new Vector3(p.X, g, p.Z + 0.12f), new Vector3(p.X, p.Y + 1.8f, p.Z + 0.12f), new Vector3(p.X, p.Y + 1.8f, p.Z - 0.12f), post);
            if (c.Wait > 0f) Quad(p + new Vector3(-0.9f, 0.22f, -0.9f), p + new Vector3(0.9f, 0.22f, -0.9f), p + new Vector3(0.9f, 0.22f, 0.9f), p + new Vector3(-0.9f, 0.22f, 0.9f), post.Darkened(0.2f));
        }
        var nodesG = n.Select(NpG).ToList();
        var npc = c.Enabled ? NpColNpc : NpColOff;
        for (int k = 0; k < Mathf.Clamp(c.Count, 0, NpMaxCount); k++)
        {
            var p = NpStartAt(nodesG, c.Loop, k, c.Count, out _, out _);
            float g = HeightAt(p.X, p.Z); if (Mathf.Abs(p.Y - g) < 1.5f) p.Y = g;
            Quad(p + new Vector3(-0.3f, 0f, 0f), p + new Vector3(0.3f, 0f, 0f), p + new Vector3(0.3f, 1.8f, 0f), p + new Vector3(-0.3f, 1.8f, 0f), npc);
            Quad(p + new Vector3(0f, 0f, -0.3f), p + new Vector3(0f, 0f, 0.3f), p + new Vector3(0f, 1.8f, 0.3f), p + new Vector3(0f, 1.8f, -0.3f), npc);
            if (!hot) continue;
            const int segs = 48; var rc = new Color(npc, 1f).Darkened(0.2f);
            for (int i = 0; i < segs; i++)
            {
                float a0 = Mathf.Tau * i / segs, a1 = Mathf.Tau * (i + 1) / segs, r = c.Aggro;
                var q0 = p + new Vector3(Mathf.Cos(a0) * r, 0f, Mathf.Sin(a0) * r); var q1 = p + new Vector3(Mathf.Cos(a1) * r, 0f, Mathf.Sin(a1) * r);
                q0.Y = HeightAt(q0.X, q0.Z) + 0.25f; q1.Y = HeightAt(q1.X, q1.Z) + 0.25f;
                var o0 = (q0 - p) with { Y = 0 }; o0 = o0.Normalized() * 0.25f; var o1 = (q1 - p) with { Y = 0 }; o1 = o1.Normalized() * 0.25f;
                Quad(q0 - o0, q0 + o0, q1 + o1, q1 - o1, rc);
            }
        }
        if (v.Count == 0) return null;
        var lo = v[0]; var hi = v[0]; foreach (var q in v) { lo = lo.Min(q); hi = hi.Max(q); }
        bounds = new Aabb(lo, hi - lo);
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = v.ToArray(); arr[(int)Mesh.ArrayType.Color] = col.ToArray(); arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return am;
    }

    // ---------------------------------------------------------------- create (undo)
    sealed class NpExistOp : IUndoable
    {
        readonly Main m; readonly PathViz pv;
        public string Label => "new NPC patrol";
        public NpExistOp(Main m, PathViz pv) { this.m = m; this.pv = pv; }
        public void DoUndo()
        {
            if (m._selPath == pv) m.DeselectPath();
            m._pathVizes.Remove(pv);
            if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);   // kept alive for redo
            m.NpUiRefresh(true);
        }
        public void DoRedo()
        {
            if (!pv.Mesh.IsInsideTree()) m._pathsRoot.AddChild(pv.Mesh);
            if (!m._pathVizes.Contains(pv)) m._pathVizes.Add(pv);
            pv.Mesh.Visible = true;
            m.NpUiRefresh(true);
        }
    }

    // Hook (PathEdCreateAtView): a 40 m square of 4 nodes round the view centre on the ground.
    string NpCreateAtView(Vector3 c)
    {
        float half = _heightSize * 0.5f - 30f, r = 20f;
        c.X = Mathf.Clamp(c.X, -half + r, half - r); c.Z = Mathf.Clamp(c.Z, -half + r, half - r);
        var nodes = new VD[4];
        for (int i = 0; i < 4; i++)
        {
            float gx = c.X + (i is 1 or 2 ? r : -r), gz = c.Z + (i >= 2 ? r : -r);
            nodes[i] = new VD(gx, HeightAt(gx, gz), -gz);
        }
        return NpAdd(nodes, $"created an NPC patrol (4 nodes, 40 m square, {_npNew.Count} scientist(s)) — drag the nodes, see the NPC tab");
    }

    // Hook (PathEdFinishDraft): Draw New → nodes on the ground.
    bool NpFromDraft(VD[] draft)
    {
        var nodes = draft.Select(q => new VD(q.x, HeightAt(q.x, -q.z), q.z)).ToArray();
        NpAdd(nodes, $"created an NPC patrol ({nodes.Length} nodes, {_npNew.Count} scientist(s))");
        return true;
    }

    string NpAdd(VD[] nodes, string msg)
    {
        var pv = NpMakeViz(nodes, _npNew, NpNextName());
        Push(new NpExistOp(this, pv));
        SelectPath(pv);
        PedMsg(msg);
        if (_ppTabs != null && IsInstanceValid(_ppTabs)) _ppTabs.CurrentTab = NpTabIx;
        NpUiRefresh(true);
        return "ok";
    }

    // ---------------------------------------------------------------- settings (undo)
    sealed class NpCfgOp : IUndoable
    {
        readonly Main m; readonly NpPatrol p; public NpCfg Before, After; readonly string label;
        public string Label => label;
        public NpCfgOp(Main m, NpPatrol p, NpCfg b, NpCfg a, string label) { this.m = m; this.p = p; Before = b.Clone(); After = a.Clone(); this.label = label; }
        void Set(NpCfg c) { if (p == null) m._npNew = c.Clone(); else { p.Cfg = c.Clone(); m.RebuildPathViz(p.Pv); } m.NpUiRefresh(true); }
        public void DoUndo() => Set(Before);
        public void DoRedo() => Set(After);
    }
    NpCfgOp _npLastOp; ulong _npLastMs; string _npLastLabel;

    // edits the selected patrol (or the settings for new patrols when none is selected)
    string NpCfgEdit(string label, System.Action<NpCfg> change)
    {
        if (_npUiSync) return "sync";
        var p = NpSel; var cur = p?.Cfg ?? _npNew;
        var after = cur.Clone(); change(after);
        if (after.Same(cur)) return "same";
        if (p == null) { _npNew = after; NpUiRefresh(true); return "ok"; }   // defaults for new patrols: no undo step
        ulong now = Time.GetTicksMsec();
        if (_npLastOp != null && _npLastLabel == label && now - _npLastMs < 800 && _undoTop == _undoStack.Count && _undoTop > 0 && _undoStack[_undoTop - 1] == _npLastOp)
        { _npLastOp.After = after.Clone(); _npLastOp.DoRedo(); }   // spin ticks on one field = one undo step
        else { var op = new NpCfgOp(this, p, cur, after, label); op.DoRedo(); Push(op); _npLastOp = op; }
        _npLastMs = now; _npLastLabel = label;
        _npNew = after.Clone();   // the next new patrol starts like this one
        return "ok";
    }

    // ---------------------------------------------------------------- old maps: <npcPatrol> of the RustBuild data (converted, not written)
    static NpCfg NpCfgFrom(XElement e) => new()
    {
        Route = PF(e.Attribute("loop"), 1f) != 0f ? 0 : 1, Count = PF(e.Attribute("enabled"), 1f) == 0f ? 0 : Mathf.Clamp((int)PF(e.Attribute("count"), 2f), 1, NpMaxCount),
        Type = (string)e.Attribute("type") ?? NpTypes[0].Prefab, Respawn = Mathf.Max(10f, PF(e.Attribute("respawn"), 300f)), Aggro = Mathf.Clamp(PF(e.Attribute("aggro"), 30f), 5f, 200f), Wait = Mathf.Max(0f, PF(e.Attribute("wait"), 0f)),
    };

    // Hook (LoadMapExt)
    void NpLoadXml(XElement root)
    {
        if (root == null || _pathsRoot == null) return;
        int k = 0;
        foreach (var e in root.Elements("npcPatrol"))
        {
            var nodes = e.Elements("node").Select(q => new VD(PF(q.Attribute("x")), PF(q.Attribute("y")), PF(q.Attribute("z")))).ToArray();
            if (nodes.Length < 2 || NpxIsDuplicate(nodes)) continue;
            NpMakeViz(nodes, NpCfgFrom(e), (string)e.Attribute("name") ?? NpNextName());
            k++;
        }
        if (k > 0) GD.Print($"[npcpatrol] converted {k} old NPC patrol(s) (saved as NPC paths from now on)");
    }

    // ---------------------------------------------------------------- Path Tools ▸ NPC tab
    const int NpTabIx = 7;
    Label _npInfo; bool _npUiSync; string _npUiSig;
    SpinBox _npCount, _npRespawn, _npAggro, _npWait; OptionButton _npType, _npLoop, _npSpeed; Button _npNextBtn;
    SpinBox _npHealth, _npDamage, _npAim; OptionButton _npCorpse; List<string> _npCorpseNames = new();

    void BuildPPNpc(VBoxContainer v)
    {
        v.AddChild(PPLabel("NPC patrol: scientists walk this path. Players who shoot them, or come within the aggro range where they can be seen, are attacked; when the player is dead or lost they walk back to the path. On your server it needs the server extension that runs the map's NPC spawners and paths; play mode shows it. Hover any setting for help.", 11f, new Color(0.75f, 0.8f, 0.88f)));
        _npInfo = PPLabel("", 12f);
        v.AddChild(_npInfo);
        var r1 = PPRow(v);
        PPBtn(r1, "NpNew", "New Patrol", "Create an NPC patrol: 4 nodes on a 40 m square round the screen centre (or choose Type NPC Patrol and Draw New)", () => PathEdCreateAtView("NPC"));
        _npNextBtn = PPBtn(r1, "NpSelNext", "Select Next", "Select the next NPC patrol of the map and fly to it", () => NpSelectNext());
        v.AddChild(new HSeparator());
        var g = new GridContainer { Columns = 2 };
        g.AddThemeConstantOverride("h_separation", 6);
        v.AddChild(g);
        SpinBox Spin(string name, string label, double min, double max, double step, string tip, System.Action<NpCfg, float> set)
        {
            var l = PPSmall(label); l.TooltipText = tip; l.MouseFilter = Control.MouseFilterEnum.Pass; g.AddChild(l);
            var sb = PP(name, new SpinBox { MinValue = min, MaxValue = max, Step = step, CustomMinimumSize = new Vector2(110, 0), TooltipText = tip });
            sb.ValueChanged += val => NpCfgEdit("NPC patrol " + label.ToLowerInvariant(), c => set(c, (float)val));
            g.AddChild(sb); return sb;
        }
        _npCount = Spin("NpCount", "Scientists", 0, NpMaxCount, 1, "How many scientists walk this path (default 2). They start spread evenly along it. 0 = the path only, no scientists.", (c, x) => c.Count = (int)x);
        g.AddChild(PPSmall("Scientist type"));
        _npType = PP("NpType", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Which of the game's scientists walk the path: their outfit, health and weapons are the game's (heavy scientists have 300 health and a big gun)" });
        foreach (var t in NpTypes) _npType.AddItem(t.Name);
        _npType.ItemSelected += i => NpCfgEdit("NPC patrol type", c => c.Type = NpTypes[(int)i].Prefab);
        g.AddChild(_npType);
        g.AddChild(PPSmall("Route"));
        _npLoop = PP("NpLoop", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Loop: from the last node back to the first and round again. Back and forth: to the last node, then back to the first, and again. Once: to the last node, then they stay there." });
        _npLoop.AddItem("Loop"); _npLoop.AddItem("Back and forth"); _npLoop.AddItem("Once, then stop");
        _npLoop.ItemSelected += i => NpCfgEdit("NPC patrol route", c => c.Route = (int)i);
        g.AddChild(_npLoop);
        g.AddChild(PPSmall("Walking speed"));
        _npSpeed = PP("NpSpeed", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "How fast they move along the path. Game default: the scientist's own patrol pace." });
        foreach (var sn in NpSpeedNames) _npSpeed.AddItem(sn);
        _npSpeed.ItemSelected += i => NpCfgEdit("NPC patrol speed", c => c.Speed = (int)i);
        g.AddChild(_npSpeed);
        _npRespawn = Spin("NpRespawn", "Respawn (s)", 10, 7200, 10, "Seconds after a scientist was killed before a new one appears at its start point (default 300 = 5 minutes).", (c, x) => c.Respawn = x);
        _npAggro = Spin("NpAggro", "Aggro range (m)", 5, 200, 1, "How far they see players (in front of them, with nothing in the way) and hear them all round at a third of it (default 30 m). Players who shoot them are attacked from any distance. They give up when the player is 2.5 times this far away (in play mode also after 10 s unseen).", (c, x) => c.Aggro = x);
        _npWait = Spin("NpWait", "Wait at nodes (s)", 0, 120, 1, "Seconds every scientist stands at each node before walking on (default 0 = keep walking).", (c, x) => c.Wait = x);
        _npHealth = Spin("NpHealth", "Health (0 = game)", 0, 10000, 10, "The health each scientist spawns with (a patrol scientist has 150, a heavy one 300). 0 = the game's own health.", (c, x) => c.Health = x);
        _npDamage = Spin("NpDamage", "Damage ×", 0, 10, 0.1, "Multiplies all damage the scientists deal: 2 = twice as hard, 0.5 = half. 0 or 1 = the game's own damage.", (c, x) => c.Damage = x == 1f ? 0f : x);
        _npAim = Spin("NpAim", "Aim cone × (0 = game)", 0, 5, 0.05, "Scales how wide their shots spread: below 1 they aim better, above 1 worse. 0 = the game's own aim.", (c, x) => c.Aim = x);
        { var l = PPSmall("Corpse loot"); l.TooltipText = "A loot profile of the map their corpses are filled with instead of the game's own loot. Profiles are made in the Loot Profile Manager."; l.MouseFilter = Control.MouseFilterEnum.Pass; g.AddChild(l); }
        _npCorpse = PP("NpCorpse", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "A loot profile of the map their corpses are filled with instead of the game's own loot. Profiles are made in the Loot Profile Manager." });
        _npCorpse.ItemSelected += i =>
        {
            if (_npUiSync) return;
            string prof = i > 0 && i - 1 < _npCorpseNames.Count ? _npCorpseNames[(int)i - 1] : "";
            // the map must carry the profile a corpse names: a preset file is copied in
            if (prof.Length > 0 && (_loot == null || !_loot.Any(x => x.filename == prof))) { var lc = LootFolderPresets().FirstOrDefault(x => x.filename == prof); if (lc != null) LootPutInMap(lc, "add loot profile"); }
            NpCfgEdit("NPC patrol corpse loot", c => c.Corpse = prof);
        };
        g.AddChild(_npCorpse);
        v.AddChild(new HSeparator());
        v.AddChild(PPLabel("Making a good patrol", 12f));
        v.AddChild(PPLabel("• Keep it on open walkable ground: scientists follow the game's walkable area (navmesh), they can't climb rocks or walk through walls.\n" +
            "• Inside a monument, put the nodes on its floors (drag a node, then raise it with the gizmo's up arrow).\n" +
            "• 5–30 m between nodes. A loop needs 3 nodes or more; back and forth works with 2.\n" +
            "• Aggro range: 20–40 m is like the game's scientists; much more makes them shoot from far away.\n" +
            "• Blue posts show where each scientist starts; the ring (when selected) is how far they see.\n" +
            "• Play mode: walk up to them or shoot them to test it — your health is shown bottom left.", 11f, new Color(0.7f, 0.75f, 0.82f)));
        NpUiRefresh(true);
    }

    int _npNextIx;
    void NpSelectNext()
    {
        var l = NpLive.ToList();
        if (l.Count == 0) { PedMsg("this map has no NPC patrols — New Patrol, or Type NPC Patrol + Draw New"); return; }
        var p = l[_npNextIx++ % l.Count];
        SelectPath(p.Pv);
        var ns = p.Pv.Data.nodes; var c = Vector3.Zero; foreach (var n in ns) c += NpG(n); c /= ns.Length;
        FocusEntity(c, 40f);
    }

    void NpUiRefresh(bool force)
    {
        if (_npInfo == null || !IsInstanceValid(_npInfo)) return;
        var p = NpSel; var c = p?.Cfg ?? _npNew;
        float len = p != null ? NpLen(NpLine(p.Pv, c.Loop)) : 0f;
        string sig = $"{p?.GetHashCode()}|{p?.Pv.Data.nodes?.Length}|{len:0}|{c.Route}|{c.Speed}|{c.Count}|{c.Type}|{c.Respawn}|{c.Aggro}|{c.Wait}|{c.Health}|{c.Damage}|{c.Aim}|{c.Corpse}|{_loot?.Count}|{NpLive.Count()}";
        if (!force && sig == _npUiSig) return;
        _npUiSig = sig;
        _npUiSync = true;
        _npCount.Value = c.Count; _npRespawn.Value = c.Respawn; _npAggro.Value = c.Aggro; _npWait.Value = c.Wait;
        _npHealth.Value = c.Health; _npDamage.Value = c.Damage; _npAim.Value = c.Aim;
        _npCorpseNames = LootLibrary().Select(x => x.filename).Where(n => !string.IsNullOrEmpty(n)).ToList();
        string corpse = c.Corpse ?? "";
        if (corpse.Length > 0 && !_npCorpseNames.Contains(corpse)) _npCorpseNames.Add(corpse);
        var inMap = new HashSet<string>((_loot ?? new()).Select(x => x.filename));
        _npCorpse.Clear(); _npCorpse.AddItem("Game's own loot");
        foreach (var n in _npCorpseNames) _npCorpse.AddItem(inMap.Contains(n) ? n : (n == corpse ? n + "  (missing!)" : n + "  (preset file)"));
        _npCorpse.Selected = corpse.Length > 0 ? _npCorpseNames.IndexOf(corpse) + 1 : 0;
        _npType.Selected = NpTypeIx(c.Type); _npLoop.Selected = c.Route; _npSpeed.Selected = c.Speed;
        _npUiSync = false;
        int all = NpLive.Count();
        _npNextBtn.Disabled = all == 0;
        var warn = new List<string>();
        if (p == null) _npInfo.Text = $"{all} NPC patrol(s) on this map. No patrol selected: the settings below are for the next new patrol.";
        else
        {
            int n = p.Pv.Data.nodes.Length;
            if (c.Loop && n < 3) warn.Add("a loop needs 3 nodes or more: it walks back and forth until then");
            if (!c.Enabled) warn.Add("0 scientists: the path only");
            if (len > 0f && c.Count > len / 4f) warn.Add("many scientists for a short path: they walk close together");
            float lap = (c.Route == 1 ? len * 2f : len) / NpSpeedMs[Mathf.Clamp(c.Speed, 0, NpSpeedMs.Length - 1)] + c.Wait * (c.Route == 1 ? 2 * n - 2 : n);
            _npInfo.Text = $"'{p.Pv.Data.name}': {n} nodes, {(c.Route == 0 ? "loop" : c.Route == 1 ? "back and forth" : "once")} {len:0} m (~{lap / 60f:0.0} min {(c.Route == 2 ? "to the end" : "per round")}), {c.Count} × {NpTypes[NpTypeIx(c.Type)].Name}" + (warn.Count > 0 ? "\n⚠ " + string.Join("\n⚠ ", warn) : " — OK");
        }
        _npInfo.Modulate = p != null && warn.Count > 0 ? new Color(1f, 0.6f, 0.45f) : new Color(0.85f, 1f, 0.85f);
    }

    // per tick (PathEdTick): the ribbon brightens while selected, the tab follows the selection
    readonly HashSet<PathViz> _npHotBuilt = new();
    void NpTick()
    {
        foreach (var p in _np.Values)
            if ((_selPath == p.Pv) != _npHotBuilt.Contains(p.Pv) && _pathVizes.Contains(p.Pv)) RebuildPathViz(p.Pv);
        if (_npInfo != null && IsInstanceValid(_npInfo) && _npInfo.IsVisibleInTree()) NpUiRefresh(false);
    }
}
