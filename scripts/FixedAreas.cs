extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using WGen = wg::RustWorldGen;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// procmon24: custom prefabs with a fixed position (CustomPrefabsFixedPosition.cs) are kept clear by the generator. Their footprint (the members'
// mesh bounds, the flatten circle / captured terrain, in the prefab's own turn) + a margin goes to the generator as a keep-out area
// (RustWorldGen.KeepOut): no monument, cliff, rock or decor spawns into it, roads / rails / power lines route around it, rivers stop
// before it, so no procedural terrain stamp lands there. The generator window's "Fixed Areas" tab and the Custom Prefabs window's
// overview map draw the areas; the generation log lists what each one kept out.
public partial class Main
{
    sealed class KoArea { public string Name; public int Rule; public Vector2[] G = new Vector2[4]; public float Margin, W, D, Yaw; public Vector2 C; }

    readonly Dictionary<string, (long stamp, float terrain, Rect2 r)> _koRectCache = new(System.StringComparer.OrdinalIgnoreCase);
    string _koLast = "";

    // the custom prefab's footprint in its own frame (Godot x / z, before the fixed yaw)
    Rect2? KoLocalRect(CpRule rule)
    {
        long stamp = 0; try { stamp = System.IO.File.GetLastWriteTimeUtc(rule.File).Ticks; } catch { }
        float terr = rule.Terrain + rule.Padding * 10f;
        if (_koRectCache.TryGetValue(rule.File, out var c) && c.stamp == stamp && c.terrain == terr) return c.r;
        PrefabBrushFile f; List<PrefabData> members;
        try
        {
            f = LoadCustomFile(rule.File);
            var keepGrades = new Dictionary<PrefabData, int>(_customGrades);
            var keep = (_customGroup, _customBrushFile, _customGroupFile);
            members = CustomGroupMembers(f);
            (_customGroup, _customBrushFile, _customGroupFile) = keep;
            _customGrades.Clear(); foreach (var kv in keepGrades) _customGrades[kv.Key] = kv.Value;
        }
        catch { return null; }
        if (members.Count == 0) return null;
        float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
        void Add(float x, float z) { x0 = Mathf.Min(x0, x); z0 = Mathf.Min(z0, z); x1 = Mathf.Max(x1, x); z1 = Mathf.Max(z1, z); }
        foreach (var e in members)
        {
            var xf = CustomMemberLocal(e);
            string p = pool.TryGet(e.id);
            var box = p == null ? null : CvPrefabBox(p);   // CaveEntranceRocks.cs: Unity-local mesh bounds
            if (box is Aabb b && b.Size.X < 3000f && b.Size.Z < 3000f)
                for (int k = 0; k < 4; k++)
                {
                    var q = xf * new Vector3((k & 1) == 0 ? b.Position.X : b.End.X, 0f, -((k & 2) == 0 ? b.Position.Z : b.End.Z));
                    Add(q.X, q.Z);
                }
            Add(xf.Origin.X - 1f, xf.Origin.Z - 1f); Add(xf.Origin.X + 1f, xf.Origin.Z + 1f);
        }
        // terrain it changes: the flatten circle, or the captured terrain square
        if (rule.Terrain == 2 && f.HasTerrain && f.terrMeters > 0f) { Add(-f.terrMeters * 0.5f, -f.terrMeters * 0.5f); Add(f.terrMeters * 0.5f, f.terrMeters * 0.5f); }
        else if (rule.Terrain >= 1) { float rad = CpRadius(members, rule); Add(-rad, -rad); Add(rad, rad); }
        var r = new Rect2(x0, z0, x1 - x0, z1 - z0);
        _koRectCache[rule.File] = (stamp, terr, r);
        return r;
    }

    /// <summary>The keep-out areas of the used fixed entries (also when the option is off: <paramref name="all"/>).</summary>
    List<KoArea> KoAreas(bool all = false)
    {
        var list = new List<KoArea>();
        if (_genValues.Count == 0) LoadGenSettings();
        if (!all && (!GenBool("cp.enabled") || !GenBool("cp.keepout"))) return list;
        float margin = Mathf.Max(0f, GenF("cp.keepmargin", 20f));
        var rules = CpRules();
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (!r.Fixed || !CpUsed(r)) continue;
            var lr = KoLocalRect(r);
            if (lr == null) continue;
            var rc = lr.Value;
            var xf = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(r.FixYaw)), new Vector3(r.FixX, 0f, -r.FixZ));
            var a = new KoArea { Name = System.IO.Path.GetFileNameWithoutExtension(r.File), Rule = i, Margin = margin, W = rc.Size.X, D = rc.Size.Y, Yaw = r.FixYaw, C = new Vector2(r.FixX, -r.FixZ) };
            for (int k = 0; k < 4; k++)
            {
                float lx = (k == 0 || k == 3) ? rc.Position.X : rc.End.X, lz = k < 2 ? rc.Position.Y : rc.End.Y;
                var q = xf * new Vector3(lx, 0f, lz);
                a.G[k] = new Vector2(q.X, q.Z);
            }
            list.Add(a);
        }
        return list;
    }

    // a fixed custom prefab already standing at its spot (every member there): Rerun Generation Steps with the Custom Prefabs step keeps it
    bool KoFixedPresent(List<PrefabData> members, float x, float z, float yawDeg)
    {
        var gx = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(yawDeg)), new Vector3(x, 0f, z));
        foreach (var e in members)
        {
            var want = (gx * CustomMemberLocal(e)).Origin;
            if (!instances.Any(i => i.Id == e.id && InstAlive(i) && new Vector2(i.Node.GlobalPosition.X - want.X, i.Node.GlobalPosition.Z - want.Z).LengthSquared() < 0.0025f)) return false;
        }
        return members.Count > 0;
    }

    // BuildGenConfig hook: the areas in the generator's (Unity) space
    void GenApplyKeepOut(WGen.WorldGenConfig cfg)
    {
        try
        {
            foreach (var a in KoAreas())
                cfg.KeepOuts.Add(new WGen.KeepOutArea { Name = a.Name, Margin = a.Margin, X = a.G.Select(p => p.X).ToArray(), Z = a.G.Select(p => -p.Y).ToArray() });
        }
        catch (System.Exception ex) { GD.PrintErr("[keepout] " + ex.Message); }
    }

    // after a generation / step run: what each area kept out
    void KoReport(WGen.WorldGenReport rep, bool status)
    {
        if (rep?.KeepOut == null || rep.KeepOut.Count == 0) return;
        _koLast = string.Join("\n", rep.KeepOut);
        foreach (var l in rep.KeepOut) GD.Print("[keepout] " + l);
        if (status) GenStatus(_genLastStatus + $" {rep.KeepOut.Count} fixed custom prefab area(s) kept clear (Fixed Areas tab).");
        if (_koTabInfo != null && IsInstanceValid(_koTabInfo)) _koTabInfo.Text = KoInfoText();
    }

    // ---------------------------------------------------------------- drawing
    static Vector2 KoGrow(Vector2[] g, int k, float m)
    {
        // corner k pushed out along both adjacent edge normals (the margin outline of a convex quad)
        var c = (g[0] + g[1] + g[2] + g[3]) * 0.25f;
        var a = g[(k + 3) % 4]; var p = g[k]; var b = g[(k + 1) % 4];
        Vector2 N(Vector2 u, Vector2 v) { var e = (v - u).Normalized(); var n = new Vector2(-e.Y, e.X); return (u - c).Dot(n) < 0 ? -n : n; }
        return p + (N(a, p) + N(p, b)) * m;
    }

    void KoDrawAreas(Control c, Rect2 rc, float size, bool labels)
    {
        if (size <= 0) return;
        float half = size * 0.5f, s = rc.Size.X / size;
        Vector2 M(Vector2 p) => rc.Position + new Vector2(p.X + half, p.Y + half) * s;
        bool on = GenBool("cp.enabled") && GenBool("cp.keepout");
        foreach (var a in KoAreas(true))
        {
            var col = on ? new Color(1f, 0.25f, 0.2f) : new Color(0.7f, 0.7f, 0.7f);
            var inner = a.G.Select(M).ToArray();
            var outer = Enumerable.Range(0, 4).Select(k => M(KoGrow(a.G, k, a.Margin))).ToArray();
            c.DrawColoredPolygon(inner, new Color(col, 0.35f));
            c.DrawPolyline(inner.Append(inner[0]).ToArray(), col, 2f);
            c.DrawPolyline(outer.Append(outer[0]).ToArray(), new Color(col, 0.8f), 1f);
            if (labels) c.DrawString(ThemeDB.FallbackFont, M(a.C) + new Vector2(-30, 4), a.Name, HorizontalAlignment.Left, 120, 11, Colors.White);
        }
    }

    // Custom Prefabs window overview map (CpWinDrawMap hook)
    void KoDrawOnCpMap(Control c, Rect2 rc) { if (_heightRaw != null) KoDrawAreas(c, rc, _heightSize, false); }

    // ---------------------------------------------------------------- generator window tab
    Label _koTabInfo; Control _koTabMap;

    float KoMapSize() => _genRerun ? _heightSize : GenF("map.size", 3000f);

    string KoInfoText()
    {
        var areas = KoAreas(true);
        var sb = new System.Text.StringBuilder();
        if (areas.Count == 0) sb.Append("No custom prefab has a fixed position. Give one a fixed spot in Tools ▸ Generation ▸ Custom Prefabs (its entry ▸ Fixed position) to keep that ground clear.");
        else
        {
            if (!GenBool("cp.enabled")) sb.Append("The Custom Prefabs step is off: fixed custom prefabs are not placed, so nothing is kept clear.\n");
            else if (!GenBool("cp.keepout")) sb.Append("Keeping clear is off: monuments and roads may land on the fixed custom prefabs (grey outlines).\n");
            float half = KoMapSize() * 0.5f;
            foreach (var a in areas)
            {
                bool outside = a.G.Any(p => Mathf.Abs(p.X) > half || Mathf.Abs(p.Y) > half);
                sb.Append($"• {a.Name}: {a.W:F0} × {a.D:F0} m at ({a.C.X:F0}, {-a.C.Y:F0}), turned {a.Yaw:F0}°, + {a.Margin:F0} m clear{(outside ? "  (reaches past the map edge)" : "")}\n");
            }
        }
        if (_koLast.Length > 0) sb.Append("\nLast run:\n" + _koLast);
        return sb.ToString().TrimEnd();
    }

    Control KoGenTab()
    {
        var scroll = new ScrollContainer { Name = "Fixed Areas", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var root = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        root.AddThemeConstantOverride("separation", 6);
        root.AddChild(new Label { Text = "Custom prefabs with a fixed position are kept clear: no monument, cliff, rock or decor lands on them, roads, rails and power lines go around them and rivers stop before them.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0) });
        var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10);
        foreach (var f in CpFields.Where(f => f.Key == "cp.keepout" || f.Key == "cp.keepmargin"))
        {
            g.AddChild(new Label { Text = f.Label, TooltipText = f.Tip ?? "", CustomMinimumSize = new Vector2(330, 0), AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = Control.MouseFilterEnum.Pass });
            var ctl = GenControl(f); ctl.TooltipText = f.Tip ?? "";
            if (ctl is CheckBox cb) cb.Toggled += _ => KoTabRefresh();
            if (ctl is SpinBox sp) sp.ValueChanged += _ => KoTabRefresh();
            g.AddChild(ctl);
        }
        root.AddChild(g);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 10);
        _koTabMap = new Control { Name = "KoMap", CustomMinimumSize = new Vector2(250, 250), TooltipText = "The map with the kept-clear areas: filled = the custom prefab's footprint, thin line = the clear margin around it" };
        _koTabMap.Draw += () =>
        {
            var c = _koTabMap; float d = Mathf.Min(c.Size.X, c.Size.Y); var rc = new Rect2(0, 0, d, d);
            c.DrawRect(rc, new Color(0.08f, 0.09f, 0.12f));
            float size = KoMapSize();
            if (_minimapTex != null && _heightRaw != null && Mathf.Abs(_heightSize - size) < 1f) c.DrawTextureRect(_minimapTex, rc, false);
            else for (int i = 1; i < 4; i++) { float t = d * i / 4f; c.DrawLine(new Vector2(t, 0), new Vector2(t, d), new Color(1, 1, 1, 0.08f)); c.DrawLine(new Vector2(0, t), new Vector2(d, t), new Color(1, 1, 1, 0.08f)); }
            c.DrawRect(rc, new Color(1, 1, 1, 0.3f), false, 1f);
            KoDrawAreas(c, rc, size, true);
        };
        row.AddChild(_koTabMap);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _koTabInfo = new Label { Text = KoInfoText(), AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(310, 0) };
        right.AddChild(_koTabInfo);
        var open = new Button { Text = "Custom Prefabs…", TooltipText = "Open the Custom Prefabs window (fixed positions are set in an entry's settings)", SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin };
        open.Pressed += () => ShowCustomPrefabsWindow();
        right.AddChild(open);
        row.AddChild(right);
        root.AddChild(row);
        scroll.AddChild(root);
        scroll.VisibilityChanged += () => { if (scroll.IsVisibleInTree()) KoTabRefresh(); };
        return scroll;
    }

    void KoTabRefresh()
    {
        if (_koTabInfo != null && IsInstanceValid(_koTabInfo)) _koTabInfo.Text = KoInfoText();
        if (_koTabMap != null && IsInstanceValid(_koTabMap)) _koTabMap.QueueRedraw();
        if (_cpWinMap != null && IsInstanceValid(_cpWinMap)) _cpWinMap.QueueRedraw();
    }
}
