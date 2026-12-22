using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// gen35: Island Link island detection. The old search (8–10 m cells, land = ground > 0.5 m) saw two islands joined by a
// beach or a shallow sand strip as one island, and in "Rail tunnel + zip lines" refused every pair without rails on
// both (maps without rails: "only 0 islands have a rail"), so the user's islands were never offered.
//   • Land = ground above the sea (0.5 m) on a ~4 m grid (narrow straits stay water); Ocean topology on low ground is water.
//   • Islands joined by land narrower than "Split at necks" (default 150 m) or only by beach / sand (< 2.5 m over the sea)
//     are separate: solid ground (> 2.5 m) is shrunk by half the neck width, the cores left are the islands, every land
//     cell joins the core it reaches first over land; parts smaller than 30 ha (or 10 % of their land mass) merge back.
//   • Every island is listed with its size, rail, "at the map edge" and "joined by land to …"; islands can be picked by
//     clicking on the map (Pick buttons); numbers float over the islands while the window is open.
//   • The window falls back to zip lines alone when the rail tunnel can't be built (as the procedural step does) and says
//     why a pair can't be linked.
public partial class Main
{
    float _nzNeck = 150f;
    int _nzPick;   // 0 off, 1 first island, 2 second island
    SpinBox _nzNeckSpin; Label _nzList; Button _nzPickA, _nzPickB;
    Node3D _nzLabels;
    readonly Dictionary<int, HashSet<int>> _nzJoined = new();   // island index → islands it touches over land (split at a neck)

    List<NzIsland> IslandLinkNzFindIslands()
    {
        float size = _heightSize, half = size * 0.5f;
        int res = System.Math.Clamp((int)(size / 4f), 64, 2048);
        float cell = size / res;
        int N = res * res;
        var hgt = new float[N]; var land = new bool[N];
        int tn = _topoRes; float tm = tn > 0 ? size / tn : 1f;
        System.Threading.Tasks.Parallel.For(0, res, i =>
        {
            float gz = -half + (i + 0.5f) * cell;
            for (int j = 0; j < res; j++)
            {
                float gx = -half + (j + 0.5f) * cell, h = HeightAt(gx, gz);
                hgt[i * res + j] = h;
                bool l = h > 0.5f;
                if (l && h < 3f && _topo != null && tn >= 2)
                {
                    int c = System.Math.Clamp((int)((gx + half) / tm), 0, tn - 1), r = System.Math.Clamp((int)((gz + half) / tm), 0, tn - 1);
                    if ((_topo[r * tn + c] & 128) != 0) l = false;   // Ocean
                }
                land[i * res + j] = l;
            }
        });
        // land masses (4-neighbour)
        var baseC = new int[N]; System.Array.Fill(baseC, -1);
        var baseArea = new List<int>(); var q = new Queue<int>();
        for (int s0 = 0; s0 < N; s0++)
        {
            if (!land[s0] || baseC[s0] >= 0) continue;
            int k = baseArea.Count, n = 0; baseC[s0] = k; q.Enqueue(s0);
            while (q.Count > 0)
            {
                int c = q.Dequeue(); n++; int ci = c / res, cj = c % res;
                if (cj > 0 && land[c - 1] && baseC[c - 1] < 0) { baseC[c - 1] = k; q.Enqueue(c - 1); }
                if (cj < res - 1 && land[c + 1] && baseC[c + 1] < 0) { baseC[c + 1] = k; q.Enqueue(c + 1); }
                if (ci > 0 && land[c - res] && baseC[c - res] < 0) { baseC[c - res] = k; q.Enqueue(c - res); }
                if (ci < res - 1 && land[c + res] && baseC[c + res] < 0) { baseC[c + res] = k; q.Enqueue(c + res); }
            }
            baseArea.Add(n);
        }
        var lab = baseC;
        if (_nzNeck > 0f)
        {
            // distance (m) from each solid cell to the nearest non-solid one (chamfer 3-4); off the map counts as solid
            var dist = new float[N];
            for (int c = 0; c < N; c++) dist[c] = land[c] && hgt[c] > 2.5f ? 1e9f : 0f;
            float a = cell, d2 = cell * 1.4142f;
            for (int i = 0; i < res; i++) for (int j = 0; j < res; j++)
            {
                int c = i * res + j; if (dist[c] == 0) continue;
                float v = dist[c];
                if (j > 0) v = Mathf.Min(v, dist[c - 1] + a);
                if (i > 0) { v = Mathf.Min(v, dist[c - res] + a); if (j > 0) v = Mathf.Min(v, dist[c - res - 1] + d2); if (j < res - 1) v = Mathf.Min(v, dist[c - res + 1] + d2); }
                dist[c] = v;
            }
            for (int i = res - 1; i >= 0; i--) for (int j = res - 1; j >= 0; j--)
            {
                int c = i * res + j; if (dist[c] == 0) continue;
                float v = dist[c];
                if (j < res - 1) v = Mathf.Min(v, dist[c + 1] + a);
                if (i < res - 1) { v = Mathf.Min(v, dist[c + res] + a); if (j < res - 1) v = Mathf.Min(v, dist[c + res + 1] + d2); if (j > 0) v = Mathf.Min(v, dist[c + res - 1] + d2); }
                dist[c] = v;
            }
            float r0 = _nzNeck * 0.5f;
            // cores: solid cells deeper than half the neck, labelled; then every land cell takes the core it reaches first
            lab = new int[N]; System.Array.Fill(lab, -1);
            int nl = 0;
            var front = new Queue<int>();
            for (int s0 = 0; s0 < N; s0++)
            {
                if (dist[s0] < r0 || lab[s0] >= 0) continue;
                int k = nl++; lab[s0] = k; q.Enqueue(s0);
                while (q.Count > 0)
                {
                    int c = q.Dequeue(); front.Enqueue(c); int ci = c / res, cj = c % res;
                    void V(int o) { if (dist[o] >= r0 && lab[o] < 0) { lab[o] = k; q.Enqueue(o); } }
                    if (cj > 0) V(c - 1); if (cj < res - 1) V(c + 1); if (ci > 0) V(c - res); if (ci < res - 1) V(c + res);
                }
            }
            while (front.Count > 0)
            {
                int c = front.Dequeue(); int ci = c / res, cj = c % res, k = lab[c];
                void V(int o) { if (land[o] && lab[o] < 0) { lab[o] = k; front.Enqueue(o); } }
                if (cj > 0) V(c - 1); if (cj < res - 1) V(c + 1); if (ci > 0) V(c - res); if (ci < res - 1) V(c + res);
            }
            // land no core reached (small islets): its own label
            for (int s0 = 0; s0 < N; s0++)
            {
                if (!land[s0] || lab[s0] >= 0) continue;
                int k = nl++; lab[s0] = k; q.Enqueue(s0);
                while (q.Count > 0)
                {
                    int c = q.Dequeue(); int ci = c / res, cj = c % res;
                    void V(int o) { if (land[o] && lab[o] < 0) { lab[o] = k; q.Enqueue(o); } }
                    if (cj > 0) V(c - 1); if (cj < res - 1) V(c + 1); if (ci > 0) V(c - res); if (ci < res - 1) V(c + res);
                }
            }
            // small parts of a land mass merge into the neighbour they share the longest border with
            var area = new int[nl]; var baseOf = new int[nl];
            for (int c = 0; c < N; c++) if (lab[c] >= 0) { area[lab[c]]++; baseOf[lab[c]] = baseC[c]; }
            var par = Enumerable.Range(0, nl).ToArray();
            int F(int x) { while (par[x] != x) { par[x] = par[par[x]]; x = par[x]; } return x; }
            float ha = 10000f / (cell * cell);
            for (int pass = 0; pass < 8; pass++)
            {
                var border = new Dictionary<(int, int), int>();
                for (int i = 0; i < res; i++) for (int j = 0; j < res; j++)
                {
                    int c = i * res + j; if (lab[c] < 0) continue;
                    int x = F(lab[c]);
                    if (j < res - 1 && lab[c + 1] >= 0) { int y = F(lab[c + 1]); if (x != y) { var key = x < y ? (x, y) : (y, x); border[key] = border.GetValueOrDefault(key) + 1; } }
                    if (i < res - 1 && lab[c + res] >= 0) { int y = F(lab[c + res]); if (x != y) { var key = x < y ? (x, y) : (y, x); border[key] = border.GetValueOrDefault(key) + 1; } }
                }
                var ar = new Dictionary<int, int>();
                for (int k = 0; k < nl; k++) ar[F(k)] = ar.GetValueOrDefault(F(k)) + area[k];
                bool any = false;
                foreach (var x in ar.Keys.OrderBy(k => ar[k]).ToList())
                {
                    if (F(x) != x) continue;
                    float lim = Mathf.Max(30f * ha, 0.1f * baseArea[baseOf[x]]);
                    if (ar[x] >= lim) continue;
                    var nb = border.Where(kv => (kv.Key.Item1 == x || kv.Key.Item2 == x)).Select(kv => (o: kv.Key.Item1 == x ? kv.Key.Item2 : kv.Key.Item1, n: kv.Value)).Where(t => F(t.o) != x).OrderByDescending(t => t.n).FirstOrDefault();
                    if (nb.n == 0) continue;
                    par[x] = F(nb.o); any = true;
                }
                if (!any) break;
            }
            for (int c = 0; c < N; c++) if (lab[c] >= 0) lab[c] = F(lab[c]);
        }
        // islands from the labels
        var acc = new Dictionary<int, NzIsland>(); var sx = new Dictionary<int, double>(); var sz = new Dictionary<int, double>();
        var touch = new HashSet<(int, int)>();
        for (int i = 0; i < res; i++)
            for (int j = 0; j < res; j++)
            {
                int c = i * res + j, k = lab[c]; if (k < 0) continue;
                if (!acc.TryGetValue(k, out var isl)) { isl = new NzIsland { Raw = k }; acc[k] = isl; sx[k] = 0; sz[k] = 0; }
                float ux = -half + (j + 0.5f) * cell, uz = -(-half + (i + 0.5f) * cell);
                isl.Area += cell * cell; sx[k] += ux; sz[k] += uz;
                bool shore = false, edge = i == 0 || j == 0 || i == res - 1 || j == res - 1;
                void V(int o) { if (!land[o]) shore = true; else if (lab[o] != k && lab[o] >= 0) touch.Add(k < lab[o] ? (k, lab[o]) : (lab[o], k)); }
                if (j > 0) V(c - 1); if (j < res - 1) V(c + 1); if (i > 0) V(c - res); if (i < res - 1) V(c + res);
                if (edge) isl.Edge = true;
                if (shore || edge) isl.Shore.Add(new Vector2(ux, uz));
            }
        foreach (var kv in acc) { int n = (int)(kv.Value.Area / (cell * cell)); kv.Value.Centre = new Vector2((float)(sx[kv.Key] / n), (float)(sz[kv.Key] / n)); }
        var list = acc.Values.Where(i => i.Area >= 20000f).OrderByDescending(i => i.Area).ToList();
        var map = new Dictionary<int, int>();
        for (int k = 0; k < list.Count; k++) { list[k].Index = k; map[list[k].Raw] = k; }
        var comp = new int[N];
        for (int c = 0; c < N; c++) comp[c] = lab[c] >= 0 && map.TryGetValue(lab[c], out var m) ? m : -1;
        _nzComp = comp; _nzRes = res; _nzCell = cell;
        _nzJoined.Clear();
        foreach (var (x, y) in touch)
            if (map.TryGetValue(x, out var a) && map.TryGetValue(y, out var b))
            {
                if (!_nzJoined.TryGetValue(a, out var sa)) _nzJoined[a] = sa = new HashSet<int>(); sa.Add(b);
                if (!_nzJoined.TryGetValue(b, out var sb)) _nzJoined[b] = sb = new HashSet<int>(); sb.Add(a);
            }
        foreach (var pd in NzRailPaths())
            foreach (var g in pd.nodes.Select(n => NzIslandAt(n.x, n.z)).Where(k => k >= 0).Distinct()) list[g].Rails++;
        return list;
    }

    string NzIslandText(NzIsland i)
    {
        var bits = new List<string> { $"{i.Area / 1e6f:0.00} km² at ({i.Centre.X:0}, {i.Centre.Y:0})" };
        if (i.Rails > 0) bits.Add("rail");
        if (i.Edge) bits.Add("at the map edge");
        if (_nzJoined.TryGetValue(i.Index, out var j) && j.Count > 0) bits.Add("joined by land to " + string.Join(", ", j.OrderBy(v => v).Select(v => v + 1)));
        return $"{i.Index + 1}: " + string.Join(", ", bits);
    }

    // why a pair can't be linked (before the search): no islands, same island, rails missing for a rail-only link
    string NzPairNote(NzSettings s, int a, int b)
    {
        if (a < 0 || b < 0 || a >= _nzIslands.Count || b >= _nzIslands.Count) return "";
        var notes = new List<string>();
        if (_nzJoined.TryGetValue(a, out var j) && j.Contains(b)) notes.Add($"islands {a + 1} and {b + 1} are joined by land (a beach or a strip narrower than {_nzNeck:0} m)");
        if (s.Mode == 0) foreach (var k in new[] { a, b }) if (_nzIslands[k].Rails == 0) notes.Add($"island {k + 1} has no rail (use Zip lines, or add a rail first)");
        return string.Join("; ", notes);
    }

    // ---------------------------------------------------------------- window extras (hooks in IslandLinkUi.cs)
    void NzRows(System.Action<string, Control, string> row)
    {
        var pick = new HBoxContainer();
        _nzPickA = new Button { Text = "Pick first", FocusMode = Control.FocusModeEnum.None, TooltipText = "Then click an island in the view: it becomes the first island (Esc cancels)" };
        _nzPickB = new Button { Text = "Pick second", FocusMode = Control.FocusModeEnum.None, TooltipText = "Then click an island in the view: it becomes the second island (Esc cancels)" };
        _nzPickA.Pressed += () => NzStartPick(1); _nzPickB.Pressed += () => NzStartPick(2);
        pick.AddChild(_nzPickA); pick.AddChild(_nzPickB);
        row("Pick on map", pick, "Click a button, then click an island in the view");
        _nzNeckSpin = new SpinBox { MinValue = 0, MaxValue = 1000, Step = 10, Suffix = "m", Value = _nzNeck, CustomMinimumSize = new Vector2(130, 0), SelectAllOnFocus = true };
        _nzNeckSpin.ValueChanged += v => { _nzNeck = (float)v; NzSaveCfg(); NzFillIslands(); };
        row("Split at necks", _nzNeckSpin, "Land joined only by a beach, a sand strip or a neck of land narrower than this counts as two islands. 0 = only water separates islands.");
    }

    void NzStartPick(int which)
    {
        _nzPick = _nzPick == which ? 0 : which;
        NzPickButtons();
        if (_nzStatus != null) _nzStatus.Text = _nzPick == 0 ? "" : $"Click the {(which == 1 ? "first" : "second")} island in the view (Esc cancels).";
    }

    void NzPickButtons()
    {
        if (_nzPickA != null) _nzPickA.Text = _nzPick == 1 ? "Click an island…" : "Pick first";
        if (_nzPickB != null) _nzPickB.Text = _nzPick == 2 ? "Click an island…" : "Pick second";
    }

    // hook (_UnhandledInput): a click on an island while picking
    bool NzPickInput(InputEvent e)
    {
        if (_nzPick == 0) return false;
        if (_nzWin == null || !_nzWin.Visible) { _nzPick = 0; return false; }
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape) { _nzPick = 0; NzPickButtons(); _nzStatus.Text = "pick cancelled"; return true; }
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed && !_captured && _cam != null)
        {
            if (!RayTerrain(_cam.ProjectRayOrigin(mb.Position), _cam.ProjectRayNormal(mb.Position), out var hit)) { _nzStatus.Text = "No ground under the cursor: click an island."; return true; }
            NzPickAt(hit.X, -hit.Z);
            return true;
        }
        return false;
    }

    // picks the island under a Unity point for the island slot being picked
    public string NzPickAt(float ux, float uz)
    {
        int which = _nzPick == 0 ? 1 : _nzPick;
        int idx = NzIslandAt(ux, uz);
        if (idx < 0) { _nzStatus.Text = $"({ux:0}, {uz:0}) is water or an islet smaller than 2 ha: click an island."; return "water"; }
        var ob = which == 1 ? _nzA : _nzB;
        if (ob != null && idx + 1 < ob.ItemCount) { ob.Selected = idx + 1; NzFromUiValues(); }
        _nzPick = 0; NzPickButtons();
        _nzStatus.Text = $"{(which == 1 ? "First" : "Second")} island: {NzIslandText(_nzIslands[idx])}";
        string note = NzPairNote(_nz, _nz.IslandA, _nz.IslandB);
        if (note.Length > 0) _nzStatus.Text += ". " + note;
        return "island " + (idx + 1);
    }

    // hook (NzFillIslands): list every island, numbers over them
    void NzListIslands()
    {
        if (_nzList == null && _nzStatus?.GetParent() is VBoxContainer vb)
        {
            _nzList = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0), Modulate = new Color(1, 1, 1, 0.8f) };
            _nzList.AddThemeFontSizeOverride("font_size", 12);
            vb.AddChild(_nzList); vb.MoveChild(_nzList, _nzStatus.GetIndex());
        }
        if (_nzList != null)
            _nzList.Text = _nzIslands.Count == 0 ? "No islands found (land above the sea, at least 2 ha)."
                : $"{_nzIslands.Count} island{(_nzIslands.Count == 1 ? "" : "s")}:\n" + string.Join("\n", _nzIslands.Take(12).Select(NzIslandText)) + (_nzIslands.Count > 12 ? $"\n… and {_nzIslands.Count - 12} smaller ones" : "");
        NzLabelsClear();
        if (_nzWin == null || !_nzWin.Visible) return;
        _nzLabels = new Node3D { Name = "IslandLinkLabels" };
        AddChild(_nzLabels);
        foreach (var i in _nzIslands.Take(30))
        {
            var c = i.Shore.Count > 0 && NzIslandAt(i.Centre.X, i.Centre.Y) != i.Index ? i.Shore.OrderBy(p => p.DistanceSquaredTo(i.Centre)).First() : i.Centre;   // a crescent's centre is off the island
            float y = Mathf.Max(0f, HeightAt(c.X, -c.Y)) + 40f;
            _nzLabels.AddChild(new Label3D { Text = (i.Index + 1).ToString(), Position = new Vector3(c.X, y, -c.Y), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, FixedSize = true, PixelSize = 0.002f, FontSize = 40, OutlineSize = 10, Modulate = new Color(1f, 0.95f, 0.4f) });
        }
    }

    void NzLabelsClear()
    {
        if (_nzLabels != null && GodotObject.IsInstanceValid(_nzLabels)) _nzLabels.QueueFree();
        _nzLabels = null;
    }

    // the window: rail first, zip lines alone when the rail can't be built (as the procedural step)
    async Task<string> NzRunWithFallback(NzSettings s, bool ui, bool build)
    {
        string pre = NzPairNote(s, s.IslandA, s.IslandB);
        string r = await NzRun(s, ui, build);
        if (r.StartsWith("not possible") && s.Mode == 2)
        {
            var z = s.Clone(); z.Mode = 1;
            string r2 = await NzRun(z, ui, build);
            r = r2.StartsWith("not possible") ? r + " — zip lines alone: " + r2 : $"rail tunnel {r} — built zip lines instead: {r2}";
            if (!build && !r2.StartsWith("not possible")) r = r.Replace("built zip lines instead", "zip lines alone");
        }
        return pre.Length > 0 && r.StartsWith("not possible") ? r + " (" + pre + ")" : r;
    }
}
