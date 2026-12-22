using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Timer = Godot.Timer;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// MapGenny (bmgjet) tools ported into the editor:
//  * Break Prefab — MapGenny's "BreakPrefab" spawns a prefab on an empty server and records every scene GameObject
//    whose name is a pooled prefab (name match against the StringPool file names) with its world transform, minus
//    the root (its "garbage collection" filter), bad prefabs and exact duplicates, swapping IO props for their
//    placeable entities. Here the same match runs over the prefab's bundle hierarchy; the selected prefab is replaced
//    by its parts (grouped, one undo step). Matched children are not descended into (placing them brings their own
//    sub-parts) unless "deep" is on, which is MapGenny's every-level behaviour.
//  * Create Prefabs from PNG — MapGenny's "Png2Cubes": rotate the image 90°, resize, optional smoothing, snap each
//    pixel to the nearest of 13 cube colours, take the corner colour as a single background cube, then greedily
//    merge same-colour pixels into rectangles (likeness = RGB tolerance), one scaled modding cube per rectangle.
public partial class Main
{
    const int MgMenuBreak = 71, MgMenuPng = 72;

    bool OnMenuToolsMg(long id)
    {
        if (id == MgMenuBreak) { BreakSelectedPrefabUi(_breakDeep); return true; }   // PrefabBreakUi.cs: progress window
        if (id == MgMenuPng) { TogglePngPanel(); return true; }
        return false;
    }

    bool _breakDeep;
    void BuildInspectorMgTools(VBoxContainer vb)
    {
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
        var b = new Button { Text = "Break prefab", FocusMode = Control.FocusModeEnum.None, TooltipText = "Replace the selected prefab with the individual prefabs it is built from Parts are grouped; one undo step." };
        b.Pressed += () => BreakSelectedPrefabUi(_breakDeep);
        row.AddChild(b);
        var deep = new CheckBox { Text = "deep", ButtonPressed = _breakDeep, FocusMode = Control.FocusModeEnum.None, TooltipText = "Also emit prefabs nested inside matched parts (every level; can duplicate geometry)" };
        deep.Toggled += on => _breakDeep = on;
        row.AddChild(deep);
        var scan = new CheckBox { Text = "meshes", ButtonPressed = _breakScan, FocusMode = Control.FocusModeEnum.None, TooltipText = "Also scan the meshes the prefab really contains and match them to pooled prefabs that use the same mesh" };
        scan.Toggled += on => _breakScan = on;
        row.AddChild(scan);
        var ask = new CheckBox { Text = "ask", ButtonPressed = _breakAsk, FocusMode = Control.FocusModeEnum.None, TooltipText = "When a mesh has no exact prefab match, ask which prefab to use (choices are remembered for this session); off = skip those parts" };
        ask.Toggled += on => _breakAsk = on;
        row.AddChild(ask);
        vb.AddChild(row);
    }

    // ---------------------------------------------------------------- Break prefab
    // MapGenny Library.badprefabs: helpers that break a map when placed on their own.
    static readonly HashSet<uint> BreakBadPrefabs = new() { 1691933837, 3016326660, 2258718098, 3602497669, 2143994463, 2753681398, 3883410568, 3102475981, 3961989670, 160023459, 3795442096, 3602562162, 2454147154, 2474674518, 3719018361, 859761354, 372348104, 2783201446, 4104640998, 1513347380, 3211242734, 2750475248, 348641088, 4288410176, 846665030, 3618221308, 878416551, 3036094912, 100799181, 483472417, 2168906204, 2018367643, 667569163, 1405372227, 610633799, 1916601365, 3286143640, 2817586779, 1241454585, 1555276165, 563716251, 1872469913, 2932091640, 798408797, 4041251023, 48768000, 733090214, 1139321003, 3727457272, 473932413, 2973722650, 1772634106, 4233295113, 2378432813, 3301012968, 3742716325, 167040888, 3240254756, 4112119478, 2317641213, 78591592, 3917524877, 710316454, 4024461339 };
    // MapGenny ReplacePrefab: IO props → the placeable entity prefabs edited maps use.
    static readonly Dictionary<string, string> BreakReplace = new()
    {
        ["assets/content/props/big_button/big_button.prefab"] = "assets/prefabs/io/electric/switches/pressbutton/pressbutton.prefab",
        ["assets/content/props/fusebox/fusebox.prefab"] = "assets/prefabs/io/electric/switches/fusebox/fusebox.prefab",
        ["assets/prefabs/io/electric/switches/xorswitch.prefab"] = "assets/prefabs/deployable/playerioents/gates/xorswitch/xorswitch.entity.prefab",
    };
    static readonly System.Text.RegularExpressions.Regex DupCounterRx = new(@" \(\d+\)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    Dictionary<string, List<string>> _prefabNameIndex;
    readonly Dictionary<string, bool> _resolvable = new();
    static string BreakKey(string n) => n.ToLowerInvariant().Replace('_', ' ').Trim();

    bool Resolvable(string path)
    {
        if (!_resolvable.TryGetValue(path, out bool ok)) _resolvable[path] = ok = ResolveDataGo(path) != null;
        return ok;
    }

    // GameObject name → pooled prefab path (exact file-name match like MapGenny's Find; ties → longest shared folder prefix).
    // `mesh`: what the object itself draws; of several prefabs with the name, one that draws the same mesh wins.
    string BreakMatch(string goName, string rootPath, string mesh = null, string meshId = null)
    {
        if (string.IsNullOrEmpty(goName) || pool == null) return null;
        if (_prefabNameIndex == null)
        {
            _prefabNameIndex = new();
            foreach (var p in pool.Paths)
            {
                if (!p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)) continue;
                string k = BreakKey(System.IO.Path.GetFileNameWithoutExtension(p));
                if (!_prefabNameIndex.TryGetValue(k, out var l)) _prefabNameIndex[k] = l = new List<string>();
                l.Add(p);
            }
        }
        string n = DupCounterRx.Replace(goName, "");
        if (!_prefabNameIndex.TryGetValue(BreakKey(n), out var cands))
        {
            int sp = n.IndexOf(' ');
            if (sp <= 0 || !_prefabNameIndex.TryGetValue(BreakKey(n.Substring(0, sp)), out cands)) return BreakSpecial(goName);
        }
        string best = null; int bestScore = -1;
        foreach (var c in cands)
        {
            if (c == rootPath || !Resolvable(c)) continue;
            int s = 0; while (s < c.Length && s < rootPath.Length && c[s] == rootPath[s]) s++;
            if (mesh != null && cands.Count > 1 && BreakPrefabMeshes(c) is { } cm && cm.Any(x => x.mesh == mesh)) s += cm.Any(x => x.id == meshId) ? 200000 : 100000;
            if (s > bestScore) { bestScore = s; best = c; }
        }
        return best;
    }

    // MapGenny Find() step 2/3: strip room prefixes, then name-contains rules for IO / doors / ladders.
    static readonly (string key, string path)[] BreakSpecialRules =
    {
        ("ladder", "assets/bundled/prefabs/modding/volumes_and_triggers/ladder_trigger.prefab"),
        ("xorswitch", "assets/prefabs/deployable/playerioents/gates/xorswitch/xorswitch.entity.prefab"),
        ("cardreader", "assets/prefabs/io/electric/switches/cardreader.prefab"),
        ("simpleswitch", "assets/prefabs/io/electric/switches/simpleswitch/simpleswitch.prefab"),
        ("lightswitch", "assets/prefabs/io/electric/switches/simpleswitch_lightswitch/simpleswitch_lightswitch.prefab"),
        ("simplelight", "assets/prefabs/io/electric/lights/simplelight.prefab"),
        ("pressbutton", "assets/prefabs/io/electric/switches/pressbutton/pressbutton.prefab"),
        ("door.hinged.security.green", "assets/bundled/prefabs/static/door.hinged.security.green.prefab"),
        ("door.hinged.security.blue", "assets/bundled/prefabs/static/door.hinged.security.blue.prefab"),
        ("door.hinged.security.red", "assets/bundled/prefabs/static/door.hinged.security.red.prefab"),
    };
    string BreakSpecial(string goName)
    {
        string f = goName.ToLowerInvariant();
        foreach (var pre in new[] { "rcd_a_", "rcd_b_", "rcd_c_", "rcd_d_", "gcd_a_", "gcd_b_", "_upstairs", "_downstairs" }) f = f.Replace(pre, "");
        f = f.Replace('_', ' ').Split(' ')[0];
        foreach (var (key, path) in BreakSpecialRules)
            if (f.Contains(key)) return pool.TryGetId(path) != null && Resolvable(path) ? path : null;
        return null;
    }

    void BreakWalk(GameObject go, GTransform xf, bool isRoot, string rootPath, bool deep, List<(string path, GTransform xf)> parts, ref int unmatchedMeshes, HashSet<long> visited, List<BreakItem> items = null)
    {
        if (go == null || parts.Count > 20000) return;
        go.EnsureLinks();
        var ut = go.m_Transform;
        if (ut == null || !visited.Add(ut.m_PathID)) return;
        if (!isRoot && !go.m_IsActive && !_biomeVisKeep.Contains(go.m_PathID)) return;
        if (_biomeVisSkip.Count > 0 && _biomeVisSkip.Contains(go.m_PathID)) return;
        bool bioHolder = ApplyBiomeVisuals(go);
        if (bioHolder && !isRoot && ut.m_Children.Length == 0 && go.m_MeshFilter == null && BreakShimMesh(go) == null) return;   // only carries BiomeVisuals: its variants are siblings
        var here = isRoot ? GTransform.Identity : xf * LocalTransform(ut);
        if (!isRoot)
        {
            string path = BreakMatch(go.m_Name, rootPath, BreakMeshName(go), BreakMeshId(go));
            if (path != null)
            {
                parts.Add((path, here));
                if (!deep) return;
            }
            else if ((go.m_MeshFilter != null && go.m_MeshRenderer != null) || BreakShimMesh(go) != null)
            {
                unmatchedMeshes++;
                string mn = BreakMeshName(go);
                if (items != null && mn != null) items.Add(new BreakItem { Go = go, Xf = here, Mesh = mn });
            }
        }
        var kids = new List<GameObject>(ut.m_Children.Length);
        foreach (var cr in ut.m_Children)
            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) kids.Add(cgo);
        var biomeSkip = kids.Count > 1 ? BiomeVariantSkips(kids) : null;
        foreach (var k in kids)
        {
            if (biomeSkip != null && biomeSkip.Contains(k)) continue;
            if (_skipLowerLODs && IsLowerLOD(k.m_Name)) continue;
            BreakWalk(k, here, false, rootPath, deep, parts, ref unmatchedMeshes, visited, items);
        }
    }

    // Parts of a prefab path (relative transforms, Godot space), filtered like MapGenny.
    List<(string path, GTransform xf)> BreakParts(string path, Vector3 at, bool deep, out int unmatched, out int dropped, List<BreakItem> items = null)
    {
        unmatched = 0; dropped = 0;
        var parts = new List<(string path, GTransform xf)>();
        var go = ResolveDataGo(path);
        if (go == null) return parts;
        BeginInstanceBiome(at.X, at.Z);
        BreakWalk(go, GTransform.Identity, true, path, deep, parts, ref unmatched, new HashSet<long>(), items);
        return BreakClean(parts, ref dropped);
    }

    List<(string path, GTransform xf)> BreakClean(List<(string path, GTransform xf)> parts, ref int dropped)
    {
        var clean = new List<(string path, GTransform xf)>();
        var seen = new HashSet<string>();
        foreach (var (p0, xf) in parts)
        {
            string p = BreakReplace.TryGetValue(p0, out var r) && pool.TryGetId(r) != null ? r : p0;
            uint? id = pool.TryGetId(p);
            if (id != null && BreakBadPrefabs.Contains(id.Value)) { dropped++; continue; }
            var o = xf.Origin; var e = xf.Basis.GetEuler();
            // MapGenny GarbageCollection: parts left at the spawn origin (0, 0 | -0.5, 0) unrotated are script holders
            if (o.X == 0f && o.Z == 0f && (o.Y == 0f || o.Y == -0.5f) && xf.Basis.GetRotationQuaternion().IsEqualApprox(Godot.Quaternion.Identity)) { dropped++; continue; }
            string key = $"{p}|{o.X:F3}|{o.Y:F3}|{o.Z:F3}|{e.X:F3}|{e.Y:F3}|{e.Z:F3}";
            if (!seen.Add(key)) { dropped++; continue; }
            clean.Add((p, xf));
        }
        return clean;
    }

    // Replace the selected prefab with its parts. Returns a status line ("ok …" on success; "asking …" while the
    // uncertain-match dialog is open — the break is committed when it closes). Custom prefabs / PNG results /
    // other groups break back into their members (PrefabBreakExtras.cs).
    public string BreakSelectedPrefab(bool deep = false)
    {
        var ins = _selected;
        if (ins == null || ins.Deleted || ins.Node == null) return "select a prefab first";
        if (ins.GroupId != 0 && _customGroupNames.ContainsKey(ins.GroupId)) return BreakGroup(ins.GroupId);
        string path = ins.IsNew ? ins.NewPath : pool.TryGet(ins.Id);
        if (string.IsNullOrEmpty(path)) return ins.GroupId != 0 ? BreakGroup(ins.GroupId) : "selected prefab has no path";
        var rootXf = ins.Node.GlobalTransform;
        var items = new List<BreakItem>();
        var parts = BreakParts(path, rootXf.Origin, deep, out int unmatched, out int dropped, items);
        var job = new BreakJob { Ins = ins, Path = path, Parts = parts, Unmatched = unmatched, Dropped = dropped };
        if (_breakScan && items.Count > 0) BreakScanMeshes(job, items, rootXf.Origin);
        if (job.Parts.Count == 0 && job.Questions.Count == 0)
            return ins.GroupId != 0 ? BreakGroup(ins.GroupId) : $"'{System.IO.Path.GetFileName(path)}' has no child prefabs to break into ({unmatched} unique meshes)";
        if (job.Questions.Count > 0 && _breakAsk) { BreakAskThenCommit(job); return $"asking: {job.Questions.Count} part type(s) of '{System.IO.Path.GetFileName(path)}' have no exact prefab match — choose in the dialog"; }
        job.Skipped += job.Questions.Sum(q => q.Items.Count);
        return BreakCommit(job);
    }

    string BreakCommit(BreakJob job)
    {
        string res = null;
        foreach (var _ in BreakCommitSteps(job, r => res = r)) { }
        return res;
    }

    // BreakCommit as steps (yields every 64 placed parts) so the Break progress window can repaint (PrefabBreakUi.cs).
    IEnumerable<int> BreakCommitSteps(BreakJob job, System.Action<string> done)
    {
        var ins = job.Ins; string path = job.Path;
        if (!InstAlive(ins) || !ins.Node.IsInsideTree()) { done("the prefab being broken is gone"); yield break; }
        int dropped = job.Dropped, unmatched = job.Unmatched - job.MeshMatched - job.Chosen;
        var parts = BreakClean(job.Parts, ref dropped);
        if (parts.Count == 0) { done($"'{System.IO.Path.GetFileName(path)}' has no child prefabs to break into ({unmatched} unique meshes)"); yield break; }
        var rootXf = ins.Node.GlobalTransform;
        var ops = new List<IUndoable>();
        var placedIns = new List<Inst>();
        int gid = ++_groupCounter;
        foreach (var (p, xf) in parts)
        {
            var go = ResolveDataGo(p);
            if (go == null) continue;
            var node = PlacePrefab(go, p, Vector3.Zero, 0f);
            if (node == null) continue;
            if (CountMeshes(node) == 0) AddPrefabGizmo(node, p);
            world.AddChild(node);
            node.GlobalTransform = rootXf * xf;
            var ni = new Inst { Node = node, Id = pool.TryGetId(p) ?? 0, MapIndex = -1, IsNew = true, NewPath = p, Modified = true, GroupId = gid };
            instances.Add(ni);
            _newPlacements.Add(p);
            placedIns.Add(ni);
            ops.Add(new PlaceOp(this, ni, world));
            if ((placedIns.Count & 63) == 0) { _breakStep = (placedIns.Count, parts.Count); yield return placedIns.Count; }
        }
        if (placedIns.Count == 0) { done("no parts could be placed"); yield break; }
        var parent = ins.Node.GetParent() as Node3D;
        if (parent != null)
        {
            ins.Deleted = true;
            deletedMapIndices.Add(ins.MapIndex);
            parent.RemoveChild(ins.Node);
            ops.Insert(0, new DeleteOp(this, ins, parent));
        }
        Push(new CompositeOp("break prefab", ops));
        Select(placedIns[0]);
        _breakLast = job; job.Placed = placedIns.Count;
        string r = $"ok broke '{System.IO.Path.GetFileName(path)}' into {placedIns.Count} prefabs (group #{gid}, {job.MeshMatched} matched by mesh, {job.Chosen} chosen, {job.Skipped} skipped, {dropped} dropped as bad/duplicate, {unmatched} unique meshes not covered by a prefab)";
        if (_status != null) _status.Text = r.Substring(3);
        GD.Print("[break] " + r);
        done(r);
    }


    // ---------------------------------------------------------------- PNG → prefabs
    // MapGenny Library.GetPredefinedColors (colour → modding cube); default selection matches its Png2Cubes page.
    static readonly (string name, Color c, string path, bool on)[] PngPalette =
    {
        ("White", Color.Color8(255, 255, 255), "assets/bundled/prefabs/modding/cubes/white_cube.prefab", true),
        ("Black", Color.Color8(0, 0, 0), "assets/bundled/prefabs/modding/cubes/black_cube.prefab", true),
        ("Brown", Color.Color8(118, 76, 34), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_06.prefab", true),
        ("Light Gray", Color.Color8(185, 174, 166), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_01.prefab", true),
        ("Gray", Color.Color8(120, 123, 123), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_plaster_07.prefab", true),
        ("Dark Gray", Color.Color8(97, 87, 79), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_02.prefab", true),
        ("Red", Color.Color8(209, 36, 28), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_07.prefab", true),
        ("Orange", Color.Color8(247, 145, 5), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_03.prefab", true),
        ("Yellow", Color.Color8(231, 207, 124), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_woodpanels_yellow_02.prefab", false),
        ("Lime Green", Color.Color8(174, 205, 6), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_05.prefab", true),
        ("Olive Green", Color.Color8(130, 133, 77), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_plaster_02.prefab", true),
        ("Purple", Color.Color8(62, 10, 85), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_08.prefab", true),
        ("Light Blue", Color.Color8(156, 186, 231), "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_dev_04.prefab", true),
    };

    const int PngMaxCubes = 20000;
    sealed class PngOpts
    {
        public int Width, Height, Likeness = 20; public float Smoothing = 1f;
        public bool[] Colors = PngPalette.Select(p => p.on).ToArray();
        public Vector3 Scale = new(0.01f, 1f, 0.01f);   // Unity x/y/z, MapGenny defaults
        public bool Optimise = true, Angled = true; public int AngleTol = 10;   // PngPrefabs.cs
    }
    sealed class PngCube { public int pal; public float ux, uy, uz, sx, sy, sz, ry; public bool bg; public double pxCx, pxCy, pxA, pxB; }
    sealed class PngResult { public List<PngCube> cubes = new(); public Image preview; public int w, h; public string error, warn; public int before, angled; public double differs; }

    static int Rgb(Color c) => ((int)(c.R8) << 16) | ((int)c.G8 << 8) | c.B8;
    static bool ColorsMatch(int a, int b, int tol)
    {
        int dr = ((a >> 16) & 255) - ((b >> 16) & 255), dg = ((a >> 8) & 255) - ((b >> 8) & 255), db = (a & 255) - (b & 255);
        return dr * dr + dg * dg + db * db <= tol * tol;
    }

    // MapGenny ProcessImage + PopulatePrefabs. Pure CPU work on a copy of the source image (safe off the main thread).
    static PngResult PngProcess(Image src, PngOpts o)
    {
        var res = new PngResult();
        var pal = Enumerable.Range(0, PngPalette.Length).Where(i => o.Colors[i]).ToArray();
        if (pal.Length < 2) { res.error = "select at least 2 colours"; return res; }
        var img = (Image)src.Duplicate();
        if (img.IsCompressed()) img.Decompress();
        img.Convert(Image.Format.Rgba8);
        img.Rotate90(ClockDirection.Clockwise);                       // RotateFlipType.Rotate90FlipNone
        int tw = o.Height > 0 ? o.Height : img.GetWidth(), th = o.Width > 0 ? o.Width : img.GetHeight();   // MapGenny swaps the fields to undo the rotation
        if (tw != img.GetWidth() || th != img.GetHeight()) img.Resize(tw, th, Image.Interpolation.Cubic);
        if (img.GetWidth() > 1024 || img.GetHeight() > 1024)
        {
            double s = System.Math.Min(1024.0 / img.GetWidth(), 1024.0 / img.GetHeight());
            img.Resize(System.Math.Max(1, (int)(img.GetWidth() * s)), System.Math.Max(1, (int)(img.GetHeight() * s)), Image.Interpolation.Cubic);
        }
        int W = img.GetWidth(), H = img.GetHeight();
        var px = img.GetData();
        if (o.Smoothing > 0.5f)
        {
            int passes = System.Math.Max(1, (int)System.Math.Round(o.Smoothing / 2f));
            var tmp = new byte[px.Length];
            for (int p = 0; p < passes; p++)
            {
                for (int pass = 0; pass < 2; pass++)   // separable [1 2 1]
                {
                    for (int y = 0; y < H; y++)
                        for (int x = 0; x < W; x++)
                        {
                            int i0 = (y * W + x) * 4;
                            int xa = pass == 0 ? System.Math.Max(0, x - 1) : x, xb = pass == 0 ? System.Math.Min(W - 1, x + 1) : x;
                            int ya = pass == 1 ? System.Math.Max(0, y - 1) : y, yb = pass == 1 ? System.Math.Min(H - 1, y + 1) : y;
                            int ia = (ya * W + xa) * 4, ib = (yb * W + xb) * 4;
                            for (int c = 0; c < 4; c++) tmp[i0 + c] = (byte)((px[ia + c] + 2 * px[i0 + c] + px[ib + c] + 2) >> 2);
                        }
                    (px, tmp) = (tmp, px);
                }
            }
        }
        // nearest palette colour (alpha < 100 → transparent = -1)
        var palRgb = pal.Select(i => Rgb(PngPalette[i].c)).ToArray();
        var map = new int[W * H];   // palette slot index into pal[], -1 transparent
        for (int i = 0; i < W * H; i++)
        {
            if (px[i * 4 + 3] < 100) { map[i] = -1; continue; }
            int r = px[i * 4], g = px[i * 4 + 1], b = px[i * 4 + 2], best = 0, bd = int.MaxValue;
            for (int k = 0; k < palRgb.Length; k++)
            {
                int dr = r - ((palRgb[k] >> 16) & 255), dg = g - ((palRgb[k] >> 8) & 255), db = b - (palRgb[k] & 255);
                int d = dr * dr + dg * dg + db * db;
                if (d < bd) { bd = d; best = k; }
            }
            map[i] = best;
        }
        int At(int x, int y) => map[y * W + x];
        int C(int slot) => slot < 0 ? -1 : palRgb[slot];
        // background = the corner colour when all four corners agree (tolerance 25)
        int bg = -1;
        int c0 = At(0, 0), c1 = At(W - 1, 0), c2 = At(0, H - 1), c3 = At(W - 1, H - 1);
        if (c0 >= 0 && c1 >= 0 && c2 >= 0 && c3 >= 0 && ColorsMatch(C(c0), C(c1), 25) && ColorsMatch(C(c0), C(c2), 25) && ColorsMatch(C(c0), C(c3), 25)) bg = c0;
        var done = new bool[W * H];
        var sc = o.Scale;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                if (done[y * W + x]) continue;
                int slot = At(x, y);
                if (slot < 0 || slot == bg) continue;
                int target = C(slot);
                // ExpandRectangle: grow right, then down while the whole row matches
                int mw = 1, mh = 1;
                while (x + mw < W && !done[y * W + x + mw] && At(x + mw, y) >= 0 && ColorsMatch(C(At(x + mw, y)), target, o.Likeness)) mw++;
                bool grow = true;
                while (y + mh < H && grow)
                {
                    for (int i = 0; i < mw; i++)
                    {
                        int s2 = At(x + i, y + mh);
                        if (done[(y + mh) * W + x + i] || s2 < 0 || !ColorsMatch(C(s2), target, o.Likeness)) { grow = false; break; }
                    }
                    if (grow) mh++;
                }
                for (int j = 0; j < mh; j++) for (int i = 0; i < mw; i++) done[(y + j) * W + x + i] = true;
                float cx = x + mw / 2f, cy = y + mh / 2f;
                res.cubes.Add(new PngCube { pal = pal[slot], ux = (float)System.Math.Round(cy * sc.X, 3), uy = 1f, uz = (float)System.Math.Round(cx * sc.Z, 3), sx = mh * sc.X, sy = sc.Y, sz = mw * sc.Z, pxCx = cx, pxCy = cy, pxA = mw / 2.0, pxB = mh / 2.0 });
            }
        PngOptimise(res, map, W, H, bg, palRgb, pal, o);   // PngPrefabs.cs: fewer, bigger and turned cubes
        if (bg >= 0)
            res.cubes.Add(new PngCube { pal = pal[bg], bg = true, ux = (float)System.Math.Round(H / 2f * sc.X, 3), uy = 0.99f, uz = (float)System.Math.Round(W / 2f * sc.Z, 3), sx = H * sc.X, sy = sc.Y, sz = W * sc.Z, pxCx = W / 2.0, pxCy = H / 2.0, pxA = W / 2.0, pxB = H / 2.0 });
        // preview: the cubes themselves, in the image's original (unrotated) orientation, as it reads from above (north up)
        res.preview = PngRender(res, map, W, H, bg, pal, System.Math.Clamp(720 / System.Math.Max(W, H), 1, 4), out res.differs);
        res.w = W; res.h = H;
        return res;
    }

    // Place the cubes centred on a Godot-space anchor, grouped, one undo step.
    int PlacePngCubes(PngResult r, Vector3 anchor)
    {
        if (r?.cubes == null || r.cubes.Count == 0 || bundles == null) return 0;
        float cxU = 0f, czU = 0f; int n = 0;
        foreach (var c in r.cubes) if (c.bg || r.cubes.Count == 1) { cxU = c.ux; czU = c.uz; n = 1; }
        if (n == 0) { foreach (var c in r.cubes) { cxU += c.ux; czU += c.uz; } cxU /= r.cubes.Count; czU /= r.cubes.Count; }
        var gos = new Dictionary<int, GameObject>();
        var ops = new List<IUndoable>();
        int gid = ++_groupCounter, placedN = 0;
        Inst first = null;
        foreach (var c in r.cubes)
        {
            if (!gos.TryGetValue(c.pal, out var go)) gos[c.pal] = go = ResolveDataGo(PngPalette[c.pal].path);
            if (go == null) continue;
            string path = PngPalette[c.pal].path;
            var pos = anchor + new Vector3(c.ux - cxU, c.uy, -(c.uz - czU));
            var node = PlacePrefab(go, path, pos, 0f);
            if (node == null) continue;
            node.Transform = new GTransform(new Basis(Vector3.Up, -Mathf.DegToRad(c.ry)).ScaledLocal(new Vector3(c.sx, c.sy, c.sz)), pos);   // Unity yaw → Godot (z flipped)
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true, GroupId = gid };
            instances.Add(ins); _newPlacements.Add(path);
            ops.Add(new PlaceOp(this, ins, world));
            first ??= ins; placedN++;
        }
        if (placedN == 0) return 0;
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("png prefabs", ops));
        _customGroupNames[gid] = "PNG " + (string.IsNullOrEmpty(_pngPath) ? "image" : System.IO.Path.GetFileName(_pngPath));
        Select(first);
        GD.Print($"[png] placed {placedN} cubes ({r.w}x{r.h} px) group #{gid}");
        return placedN;
    }

    // Save the cubes as a custom prefab (.prefab in the custom prefab library), origin at the image centre
    // (background cube centre when there is one) — MapGenny's Cubes.map, loadable as a prefab. arm → LMB places it.
    string PngSaveCustom(PngResult r, bool arm)
    {
        if (PngBlock() is string why && r == _pngLast) return why;
        if (r?.cubes == null || r.cubes.Count == 0) return "nothing to save";
        if (r.cubes.Count > PngMaxCubes) return $"{r.cubes.Count} prefabs is too many (max {PngMaxCubes}) — lower Width/Height or raise Likeness";
        float cxU = 0f, czU = 0f; bool hasBg = false;
        foreach (var c in r.cubes) if (c.bg) { cxU = c.ux; czU = c.uz; hasBg = true; }
        if (!hasBg) { foreach (var c in r.cubes) { cxU += c.ux; czU += c.uz; } cxU /= r.cubes.Count; czU /= r.cubes.Count; }
        var file = new PrefabBrushFile();
        foreach (var c in r.cubes)
        {
            uint? id = pool.TryGetId(PngPalette[c.pal].path);
            if (id == null) continue;
            file.prefabs.Add(new PrefabData { category = c.bg ? "background" : "Decor", id = id.Value, position = new VectorData(c.ux - cxU, c.uy, c.uz - czU), rotation = new VectorData(0, c.ry, 0), scale = new VectorData(c.sx, c.sy, c.sz) });
        }
        if (file.prefabs.Count == 0) return "no cube prefab ids in the string pool";
        string stem = string.IsNullOrEmpty(_pngPath) ? "png" : System.Text.RegularExpressions.Regex.Replace(System.IO.Path.GetFileNameWithoutExtension(_pngPath), @"[^\w\-]+", "_");
        System.IO.Directory.CreateDirectory(CustomPrefabDir);
        string path = System.IO.Path.Combine(CustomPrefabDir, $"png_{stem}_{System.DateTime.Now:yyyyMMdd_HHmmss}.prefab");
        PrefabFile.Save(path, file);
        string armed = "";
        if (arm && LoadCustomGroup(path)) { _customMode = true; armed = " — armed: LMB places, Esc cancels"; }
        RebuildPrefabTree(_search?.Text ?? "");
        GD.Print($"[png] saved {file.prefabs.Count} cubes as custom prefab {path}{armed}");
        return $"ok saved {file.prefabs.Count} cubes → {System.IO.Path.GetFileName(path)}{armed}";
    }

    // ---- PNG panel ----
    PanelContainer _pngPanel;
    Image _pngSrc; string _pngPath;
    readonly PngOpts _pngOpts = new();
    PngResult _pngLast;
    TextureRect _pngPreview; Label _pngStatus; SpinBox _pngW, _pngH, _pngSmooth, _pngLike; LineEdit _pngSX, _pngSY, _pngSZ;
    CheckBox[] _pngColorCb;
    FileDialog _pngDlg;
    Timer _pngTimer; bool _pngBusy, _pngAgain; bool _pngAspectLock;

    void TogglePngPanel()
    {
        if (_pngPanel == null) BuildPngPanel();
        _pngPanel.Visible = !_pngPanel.Visible;
        if (_pngPanel.Visible) _pngPanel.MoveToFront();
    }

    void BuildPngPanel()
    {
        _pngPanel = new PanelContainer { Name = "PngPanel", Position = new Vector2(420, 70) };
        var root = new HBoxContainer(); root.AddThemeConstantOverride("separation", 10);
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(300, 0) };
        root.AddChild(left);
        var open = new Button { Text = "Select PNG…" };
        open.Pressed += () =>
        {
            if (_pngDlg == null)
            {
                _pngDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Select image", Filters = new[] { "*.png, *.jpg, *.jpeg, *.webp, *.bmp ; Images" } };
                _pngDlg.FileSelected += f => PngLoad(f);
                AddChild(_pngDlg);
            }
            _pngDlg.PopupCenteredRatio(0.6f);
        };
        left.AddChild(open);
        var g = new GridContainer { Columns = 4 };
        g.AddThemeConstantOverride("h_separation", 6);
        SpinBox Sb(double min, double max, double step, double v) { var s = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = v, CustomMinimumSize = new Vector2(80, 0) }; s.ValueChanged += _ => PngChanged(); return s; }
        _pngW = Sb(1, 1024, 1, 16); _pngH = Sb(1, 1024, 1, 16); _pngSmooth = Sb(0, 10, 0.5, 1); _pngLike = Sb(10, 30, 1, 20);
        _pngW.ValueChanged += v => PngAspect(true); _pngH.ValueChanged += v => PngAspect(false);
        g.AddChild(new Label { Text = "Width" }); g.AddChild(_pngW); g.AddChild(new Label { Text = "Height" }); g.AddChild(_pngH);
        g.AddChild(new Label { Text = "Smoothing", TooltipText = "Blur before colour matching (0 = off)" }); g.AddChild(_pngSmooth);
        g.AddChild(new Label { Text = "Likeness", TooltipText = "RGB tolerance when merging neighbouring pixels into one cube (10–30)" }); g.AddChild(_pngLike);
        left.AddChild(g);
        PngOptRows(left);   // PngPrefabsUi.cs: merge / turned cubes / tolerance
        left.AddChild(new Label { Text = "Colours" });
        var cg = new GridContainer { Columns = 2 };
        _pngColorCb = new CheckBox[PngPalette.Length];
        for (int i = 0; i < PngPalette.Length; i++)
        {
            var hb = new HBoxContainer();
            hb.AddChild(new ColorRect { Color = PngPalette[i].c, CustomMinimumSize = new Vector2(14, 14), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter });
            var cb = new CheckBox { Text = PngPalette[i].name, ButtonPressed = _pngOpts.Colors[i], FocusMode = Control.FocusModeEnum.None };
            cb.Toggled += _ => PngChanged();
            _pngColorCb[i] = cb; hb.AddChild(cb); cg.AddChild(hb);
        }
        left.AddChild(cg);
        var sg = new HBoxContainer();
        LineEdit Le(string t) { var l = new LineEdit { Text = t, CustomMinimumSize = new Vector2(60, 0) }; l.TextChanged += _ => PngChanged(); return l; }
        _pngSX = Le("0.01"); _pngSY = Le("1"); _pngSZ = Le("0.01");
        sg.AddChild(new Label { Text = "Scale X" }); sg.AddChild(_pngSX); sg.AddChild(new Label { Text = "Y" }); sg.AddChild(_pngSY); sg.AddChild(new Label { Text = "Z" }); sg.AddChild(_pngSZ);
        left.AddChild(sg);
        left.AddChild(new Label { Text = "Scale = metres per pixel (X/Z) and cube thickness (Y).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) });
        _pngStatus = new Label { Text = "Select an image.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0) };
        left.AddChild(_pngStatus);
        left.AddChild(PngWarnLabel());   // PngPrefabsUi.cs: red, why the buttons below can't be used
        var place = new Button { Text = "Place at screen centre" };
        place.Pressed += () =>
        {
            if (PngBlock() is string why) { PngSay(why, true); return; }
            var vp = GetViewport().GetVisibleRect().Size * 0.5f;
            var o = _cam.ProjectRayOrigin(vp); var d = _cam.ProjectRayNormal(vp);
            if (!RayTerrain(o, d, out var hit)) { PngSay("The screen centre is not on the terrain: look at the ground first.", true); return; }
            int n = PlacePngCubes(_pngLast, new Vector3(hit.X, SampleTerrain(hit.X, hit.Z), hit.Z));
            PngSay($"placed {n} prefabs (grouped — Ctrl+Z undoes)", n == 0);
        };
        left.AddChild(place); _pngBtns.Add(place);
        var saveRow = new HBoxContainer();
        var save = new Button { Text = "Save as custom prefab", TooltipText = "Write the cubes to the custom prefab library" };
        save.Pressed += () => { var t = PngSaveCustom(_pngLast, false); PngSay(t, !t.StartsWith("ok")); };
        var arm = new Button { Text = "Save + place with mouse", TooltipText = "Save as a custom prefab and arm it: left-click places it (R rotates), Esc cancels" };
        arm.Pressed += () => { var t = PngSaveCustom(_pngLast, true); PngSay(t, !t.StartsWith("ok")); };
        saveRow.AddChild(save); saveRow.AddChild(arm); _pngBtns.Add(save); _pngBtns.Add(arm);
        left.AddChild(saveRow);
        _pngPreview = new TextureRect { CustomMinimumSize = new Vector2(360, 360), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, TextureFilter = CanvasItem.TextureFilterEnum.Nearest };
        var pvBox = new PanelContainer();
        pvBox.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.12f, 0.14f, 0.12f) });
        pvBox.AddChild(_pngPreview);
        root.AddChild(pvBox);
        _pngPanel.AddChild(root);
        _pngTimer = new Timer { OneShot = true, WaitTime = 0.25 };
        _pngTimer.Timeout += PngRun;
        AddChild(_pngTimer);
        MakeFloating(_pngPanel, "Create Prefabs from PNG", 680, 0);
        _pngPanel.Visible = false;
    }

    void PngAspect(bool fromW)
    {
        if (_pngAspectLock || _pngSrc == null) return;
        _pngAspectLock = true;
        float ar = _pngSrc.GetHeight() / (float)_pngSrc.GetWidth();
        if (fromW) _pngH.Value = System.Math.Clamp(System.Math.Round(_pngW.Value * ar), 1, 1024);
        else _pngW.Value = System.Math.Clamp(System.Math.Round(_pngH.Value / ar), 1, 1024);
        _pngAspectLock = false;
    }

    public string PngLoad(string path)
    {
        var img = Image.LoadFromFile(path);
        if (img == null || img.IsEmpty()) { if (_pngStatus != null) PngSay("Could not load " + path, true); return "load failed"; }
        _pngSrc = img; _pngPath = path;
        if (_pngPanel == null) BuildPngPanel();
        _pngAspectLock = true;
        double s = System.Math.Min(1.0, 128.0 / System.Math.Max(img.GetWidth(), img.GetHeight()));   // start small: cubes grow with pixels²
        _pngW.Value = System.Math.Max(1, (int)(img.GetWidth() * s)); _pngH.Value = System.Math.Max(1, (int)(img.GetHeight() * s));
        _pngAspectLock = false;
        PngChanged();
        return "ok";
    }

    float PngF(LineEdit l, float def) => float.TryParse(l.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : def;

    void PngSyncOpts()
    {
        _pngOpts.Width = (int)_pngW.Value; _pngOpts.Height = (int)_pngH.Value;
        _pngOpts.Smoothing = (float)_pngSmooth.Value; _pngOpts.Likeness = (int)_pngLike.Value;
        for (int i = 0; i < PngPalette.Length; i++) _pngOpts.Colors[i] = _pngColorCb[i].ButtonPressed;
        _pngOpts.Scale = new Vector3(PngF(_pngSX, 0.01f), PngF(_pngSY, 1f), PngF(_pngSZ, 0.01f));
        PngPrefabsPngSyncOpts();   // PngPrefabsUi.cs
    }

    void PngChanged() { if (_pngTimer != null && _pngSrc != null) _pngTimer.Start(); }

    async void PngRun()
    {
        if (_pngSrc == null) return;
        if (_pngBusy) { _pngAgain = true; return; }
        _pngBusy = true;
        PngSyncOpts();
        var o = new PngOpts { Width = _pngOpts.Width, Height = _pngOpts.Height, Smoothing = _pngOpts.Smoothing, Likeness = _pngOpts.Likeness, Colors = (bool[])_pngOpts.Colors.Clone(), Scale = _pngOpts.Scale,
            Optimise = _pngOpts.Optimise, Angled = _pngOpts.Angled, AngleTol = _pngOpts.AngleTol };
        var src = _pngSrc;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await System.Threading.Tasks.Task.Run(() => PngProcess(src, o));
        _pngBusy = false;
        if (r.error != null) { _pngLast = null; PngSay(r.error, true); }
        else
        {
            _pngLast = r;
            _pngPreview.Texture = ImageTexture.CreateFromImage(r.preview);
            PngSay(PngSummary(r, o, sw.ElapsedMilliseconds), false);   // PngPrefabsUi.cs
        }
        PngWarnSync();
        if (_pngAgain) { _pngAgain = false; PngRun(); }
    }

}
