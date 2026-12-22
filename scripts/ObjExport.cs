using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// File ▸ Export ▸ 3D Model of Selection (.obj): the selected monument, custom prefab or prefabs as a Wavefront OBJ
//.
// The meshes are collected like the web view (WebPrefabExport.cs WpCollect: the game's LODs, Full … Lowest), then:
//   • Blender: metres, Y up (Blender's OBJ import turns it Z up), .mtl materials with the game's textures as PNG next to
//     it (colour, cut-out / see-through alpha, normal maps), objects per prefab / per mesh / one, and the ground round
//     it (height patch with its terrain colours baked into one texture, holes left open) plus the roads crossing it.
//   • 3D printing: one welded mesh, millimetres, Z up, standing on z = 0, sized to a longest side; no textures; glass,
//     water, decals and cut-out leaves / fences left out; a solid base under it: the terrain as a closed block, a flat
//     plate, or nothing.
public partial class Main
{
    PanelContainer _objPanel; OptionButton _objUse, _objDetail, _objTex, _objObjects, _objBase;
    CheckBox _objSee, _objGround, _objNormals; SpinBox _objSize, _objThick; Label _objSel, _objEst;
    Control _objBlenderBox, _objPrintBox; FileDialog _objDlg;
    string _objEstKey; double _objEstAt; (long tris, long verts, int mats, int texs, Aabb box) _objEstVal;

    void OpenObjExport()
    {
        if (_world == null) { Notify("Open a map first", LogWarn); return; }
        if (_objPanel == null) ObjBuildPanel();
        _objEstKey = null; ObjRefresh(true);
        _objPanel.Visible = true; _objPanel.MoveToFront();
    }

    bool ObjPrint => _objUse != null && _objUse.Selected == 1;

    void ObjBuildPanel()
    {
        _objPanel = new PanelContainer { Name = "ObjExport", Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _objPanel.Position = new Vector2(Mathf.Max(0, vs.X * 0.5f - 220), 110);
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        Label L(string t, float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(420, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        HBoxContainer Row(string t, Control c, string tip) { var r = new HBoxContainer(); var l = new Label { Text = t, CustomMinimumSize = new Vector2(150, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }; r.AddChild(l); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; r.AddChild(c); return r; }
        OptionButton Opt(params string[] items) { var o = new OptionButton { FocusMode = Control.FocusModeEnum.None }; foreach (var i in items) o.AddItem(i); o.Selected = 0; return o; }
        v.AddChild(L("The selected monument, custom prefab or prefabs as a 3D model (.obj) for Blender or a 3D printer.", 0.8f));
        _objSel = L("", 0.9f); _objSel.AutowrapMode = TextServer.AutowrapMode.Off; _objSel.ClipText = true; _objSel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis; v.AddChild(_objSel);
        _objUse = Opt("Blender (textured)", "3D printing (solid, no textures)");
        v.AddChild(Row("Use", _objUse, "Blender: materials and textures, metres, Y up. 3D printing: one closed-off mesh in millimetres, Z up, standing on a base, no textures."));
        _objDetail = Opt("Full (closest LOD)", "High", "Medium", "Low", "Lowest (HLOD stand-ins)");
        v.AddChild(Row("Model detail", _objDetail, "Which level of detail of the game's meshes to use, as the editor shows them from close by (Full) to far away (Lowest); Medium and Low also leave out small props."));
        _objSee = new CheckBox { Text = "Leave out see-through parts (glass, water, decals, leaves, fences)", FocusMode = Control.FocusModeEnum.None, TooltipText = "Parts with see-through or cut-out materials: a printer can't print them (flat planes) and in Blender you may not want them" };
        v.AddChild(_objSee);

        var bl = new VBoxContainer(); bl.AddThemeConstantOverride("separation", 6);
        _objGround = new CheckBox { Text = "Ground around it (terrain colours baked, holes open, roads)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The terrain round the selection as its own object with one texture of its splat colours (like the web view), and the roads and rails crossing it" };
        bl.AddChild(_objGround);
        _objTex = Opt("512 px", "1024 px", "2048 px", "Full size (up to 4096 px)"); _objTex.Selected = 1;
        bl.AddChild(Row("Textures up to", _objTex, "The game's textures are saved as PNG files in a folder next to the .obj, at most this size"));
        _objNormals = new CheckBox { Text = "Normal maps (surface detail)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The materials' normal maps (map_Bump: Blender connects them as normal maps)" };
        bl.AddChild(_objNormals);
        _objObjects = Opt("One per prefab", "One per mesh", "One object");
        bl.AddChild(Row("Objects", _objObjects, "How the model is split into objects in Blender's outliner"));
        _objBlenderBox = bl; v.AddChild(bl);

        var pr = new VBoxContainer { Visible = false }; pr.AddThemeConstantOverride("separation", 6);
        _objSize = new SpinBox { MinValue = 20, MaxValue = 2000, Step = 5, Value = 150, Suffix = "mm", SelectAllOnFocus = true };
        pr.AddChild(Row("Longest side", _objSize, "The printed model is scaled so its longest side (base included) is this long"));
        _objBase = Opt("Terrain block", "Flat plate", "None");
        pr.AddChild(Row("Base", _objBase, "Terrain block: the ground under the selection as a solid block (prefabs stand on it as in the game). Flat plate: a plate under its footprint. None: the model only."));
        _objThick = new SpinBox { MinValue = 0.4, MaxValue = 50, Step = 0.2, Value = 3, Suffix = "mm", SelectAllOnFocus = true };
        pr.AddChild(Row("Base thickness", _objThick, "Under the lowest point of the ground (terrain block) or the model (flat plate)"));
        var pad = new Control { CustomMinimumSize = new Vector2(0, 34) }; pr.AddChild(pad);   // same height as the Blender options: the window does not jump
        _objPrintBox = pr; v.AddChild(pr);

        _objEst = L("", 0.75f); _objEst.AutowrapMode = TextServer.AutowrapMode.Off; _objEst.CustomMinimumSize = new Vector2(420, 40); v.AddChild(_objEst);
        var b = new Button { Text = "Export…", FocusMode = Control.FocusModeEnum.None };
        b.Pressed += ObjExportDialog;
        v.AddChild(b);
        _objPanel.AddChild(v);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_objPanel);
        _objUse.ItemSelected += i =>
        {
            bool p = i == 1;
            _objBlenderBox.Visible = !p; _objPrintBox.Visible = p; _objSee.ButtonPressed = p;
            ObjRefresh(true);
        };
        _objDetail.ItemSelected += _ => ObjRefresh(true);
        _objSee.Toggled += _ => ObjRefresh(true);
        _objSize.ValueChanged += _ => ObjRefresh(false);
        _objBase.ItemSelected += _ => ObjRefresh(false);
        _objThick.ValueChanged += _ => ObjRefresh(false);
        _objTex.ItemSelected += _ => ObjRefresh(false);
        _objGround.Toggled += _ => ObjRefresh(false);
        var tm = new Godot.Timer { WaitTime = 0.5, Autostart = true };
        tm.Timeout += () => { if (_objPanel.Visible) ObjRefresh(false); };
        _objPanel.AddChild(tm);
        MakeFloating(_objPanel, "Export 3D Model of Selection (.obj)", 440, 0);
    }

    // The selection line and the estimate (two fixed lines); the meshes are collected again only when the selection,
    // detail or see-through choice changed.
    void ObjRefresh(bool force)
    {
        if (_objSel == null) return;
        var t = WpTargets();
        _objSel.Text = t.Count == 0 ? "Nothing selected: select a monument or prefabs (box select or a group)." : $"Selection: {WpName(t)}";
        if (t.Count == 0) { _objEst.Text = "\n"; _objEstKey = null; return; }
        string key = string.Join(",", t.Select(i => i.Node.GetInstanceId())) + $"|{_objDetail.Selected}|{_objSee.ButtonPressed}|" + string.Join(",", t.Select(i => i.Node.GlobalPosition.Round()));
        if (key != _objEstKey)
        {
            double now = Time.GetTicksMsec() / 1000.0;
            if (!force && now - _objEstAt < 1.0) return;
            _objEstAt = now; _objEstKey = key;
            try
            {
                var sc = WpCollect(t, _objDetail.Selected, false);
                long tris = 0, verts = 0; var mats = new HashSet<int>();
                for (int k = 0; k < sc.Insts.Count; k++)
                {
                    var (g, m, _, _) = sc.Insts[k];
                    if (_objSee.ButtonPressed && sc.Mats[m].Alpha != 0) continue;
                    tris += sc.Geos[g].I.Length / 3; verts += sc.Geos[g].P.Length; mats.Add(m);
                }
                _objEstVal = (tris, verts, mats.Count, mats.Select(m => sc.Mats[m].Tex).Where(x => x >= 0).Distinct().Count(), sc.Box);
            }
            catch (Exception e) { _objEstVal = default; GD.PrintErr("[obj] estimate: " + e.Message); }
        }
        var (tr, vt, mc, tc, box) = _objEstVal;
        if (tr == 0) { _objEst.Text = "Nothing to export in the selection (no meshes loaded for it).\n"; return; }
        if (ObjPrint)
        {
            float s = ObjPrintScale(box), m2 = _objBase.Selected == 0 ? ObjPrintMargin(box) * 2f : 0f;
            long mb = (vt * 30 + tr * 26) / 1048576;
            _objEst.Text = $"{tr:N0} triangles · about {Math.Max(1, mb)} MB\nabout {(box.Size.X + m2) * s:0} × {(box.Size.Z + m2) * s:0} mm{(_objBase.Selected == 2 ? "" : " with its base")}, scale 1:{1000f / s:0}";
        }
        else
        {
            long mb = (vt * 74 + tr * 40) / 1048576;
            int cap = new[] { 512, 1024, 2048, 4096 }[Math.Clamp(_objTex.Selected, 0, 3)];
            _objEst.Text = $"{tr:N0} triangles · {mc} materials · about {Math.Max(1, mb)} MB of .obj\n{tc} textures at up to {cap} px{(_objGround.ButtonPressed ? " · ground" : "")} · {box.Size.X:0} × {box.Size.Z:0} × {box.Size.Y:0} m";
        }
    }

    // millimetres per metre: the longest side of the model with its base fits the size wanted
    float ObjPrintScale(Aabb box)
    {
        float m = _objBase.Selected == 0 ? ObjPrintMargin(box) * 2f : 0f;
        float ext = Mathf.Max(Mathf.Max(box.Size.X, box.Size.Z) + m, box.Size.Y);
        return (float)_objSize.Value / Mathf.Max(ext, 0.01f);
    }
    static float ObjPrintMargin(Aabb box) => Mathf.Max(1f, Mathf.Max(box.Size.X, box.Size.Z) * 0.03f);

    void ObjExportDialog()
    {
        var t = WpTargets();
        if (t.Count == 0) { ObjRefresh(true); Notify("Select a monument or prefabs first", LogWarn); return; }
        if (_objDlg == null)
        {
            _objDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export 3D model of the selection (.obj)", OkButtonText = "Export", Filters = new[] { "*.obj ; Wavefront OBJ" } };
            _objDlg.FileSelected += f => ObjExportUi(f.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ? f : f + ".obj");
            AddChild(_objDlg);
        }
        string nm = new string(WpName(t).Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()).Trim('_');
        _objDlg.CurrentFile = (nm.Length == 0 ? "prefab" : nm.ToLowerInvariant()) + (ObjPrint ? "_print.obj" : ".obj");
        _objDlg.PopupCenteredRatio(0.7f);
    }

    async void ObjExportUi(string path)
    {
        if (_world == null || BusyActive) return;
        var b = BusyBegin("Exporting 3D model of the selection", cancellable: true);
        string r;
        try
        {
            BusyReport(b, -1f, "meshes…"); await BusyFrames(2);
            var o = new ObjOpts
            {
                Print = ObjPrint, Detail = Math.Clamp(_objDetail.Selected, 0, 4), SkipSee = _objSee.ButtonPressed,
                Ground = _objGround.ButtonPressed, TexCap = new[] { 512, 1024, 2048, 4096 }[Math.Clamp(_objTex.Selected, 0, 3)], Normals = _objNormals.ButtonPressed,
                Objects = _objObjects.Selected, SizeMm = (float)_objSize.Value, Base = _objBase.Selected, ThickMm = (float)_objThick.Value,
            };
            r = await ObjExport(path, WpTargets(), o, b.Token, s => BusyReport(b, -1f, s));
        }
        catch (OperationCanceledException) { r = "export cancelled"; }
        catch (Exception e) { r = "export failed: " + e.Message; GD.PrintErr(e); }
        finally { BusyEnd(b); }
        Notify(r, r.StartsWith("saved") ? LogNotice : LogWarn);
        GD.Print("[obj] " + r);
    }

    public sealed class ObjOpts
    {
        public bool Print, SkipSee, Ground = true, Normals = true; public int Detail, TexCap = 1024, Objects, Base; public float SizeMm = 150f, ThickMm = 3f;
    }

    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>Writes the .obj (and for Blender the .mtl and the textures folder). Returns "saved …" or why not.</summary>
    async Task<string> ObjExport(string path, List<Inst> targets, ObjOpts o, System.Threading.CancellationToken ct = default, Action<string> report = null)
    {
        if (_world == null) return "no map";
        if (targets == null || targets.Count == 0) return "nothing selected";
        report?.Invoke("meshes"); await ToSignal(GetTree(), "process_frame");
        var sc = WpCollect(targets, o.Detail, !o.Print && o.Normals, false, null, !o.Print && o.Ground);
        var keep = Enumerable.Range(0, sc.Insts.Count).Where(k => !(o.SkipSee && sc.Mats[sc.Insts[k].m].Alpha != 0)).ToList();
        if (keep.Count == 0) return "nothing to export in the selection (no meshes loaded for it" + (o.SkipSee ? ", or only see-through parts" : "") + ")";
        // the box of what is written (see-through parts left out)
        Aabb box = default; bool hasBox = false;
        foreach (int k in keep)
        {
            var (g, _, xf, _) = sc.Insts[k];
            if (sc.Tag[k].owner < 0) continue;   // roads do not make the box bigger
            var gb = xf * ObjGeoBox(sc.Geos[g]);
            if (!hasBox) { box = gb; hasBox = true; } else box = box.Merge(gb);
        }
        if (!hasBox) box = sc.Box;
        string name = WpName(targets);
        return o.Print ? await ObjWritePrint(path, sc, keep, box, o, name, ct, report) : await ObjWriteBlender(path, sc, keep, box, o, targets, name, ct, report);
    }

    // Area-weighted vertex normals for meshes stored without them (Low / Lowest detail, roads).
    static Vector3[] ObjSmoothNormals(WpGeo g)
    {
        var n = new Vector3[g.P.Length];
        for (int t = 0; t + 2 < g.I.Length; t += 3)
        {
            int a = g.I[t], b = g.I[t + 1], c = g.I[t + 2];
            var f = (g.P[b] - g.P[a]).Cross(g.P[c] - g.P[a]);
            n[a] += f; n[b] += f; n[c] += f;
        }
        for (int i = 0; i < n.Length; i++) n[i] = n[i].LengthSquared() > 1e-20f ? n[i].Normalized() : Vector3.Up;
        return n;
    }

    static Aabb ObjGeoBox(WpGeo g)
    {
        var mn = g.P[0]; var mx = g.P[0];
        foreach (var p in g.P) { mn = mn.Min(p); mx = mx.Max(p); }
        return new Aabb(mn, mx - mn);
    }

    // ---------------------------------------------------------------- Blender

    async Task<string> ObjWriteBlender(string path, WpScene sc, List<int> keep, Aabb box, ObjOpts o, List<Inst> targets, string name, System.Threading.CancellationToken ct, Action<string> report)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? ".", stem = System.IO.Path.GetFileNameWithoutExtension(path);
        string texDirName = stem + "_textures", texDir = System.IO.Path.Combine(dir, texDirName), mtlName = stem + ".mtl";
        var c = box.GetCenter(); var org = new Vector3(MathF.Round(c.X), MathF.Floor(box.Position.Y), MathF.Round(c.Z));
        // textures used by what is written
        var usedMats = keep.Select(k => sc.Insts[k].m).Distinct().OrderBy(x => x).ToList();
        var usedTex = new SortedSet<int>(usedMats.SelectMany(m => new[] { sc.Mats[m].Tex, sc.Mats[m].Nrm }).Where(x => x >= 0));
        var alphaTex = new HashSet<int>(usedMats.Where(m => sc.Mats[m].Alpha != 0 && sc.Mats[m].Tex >= 0).Select(m => sc.Mats[m].Tex));
        var texFile = new Dictionary<int, string>();
        if (usedTex.Count > 0)
        {
            System.IO.Directory.CreateDirectory(texDir);
            var texSrc = WpTexSources();
            var todo = new List<(int i, WpRaw raw)>(); var direct = new Dictionary<int, Image>();
            int n = 0;
            foreach (int i in usedTex)
            {
                var (t, nrm) = sc.Texs[i];
                var raw = WpReadSource(texSrc, t);
                if (raw != null) todo.Add((i, raw)); else direct[i] = WpTexImage(t, nrm, o.TexCap);
                if ((++n & 15) == 0) { ct.ThrowIfCancellationRequested(); report?.Invoke($"reading textures {n * 100 / usedTex.Count} %"); await ToSignal(GetTree(), "process_frame"); }
            }
            report?.Invoke($"saving {usedTex.Count} textures");
            var texNames = usedTex.ToDictionary(i => i, i => $"{(sc.Texs[i].normal ? "nrm" : "tex")}_{i:000}.png");
            int cap = o.TexCap;
            await Task.Run(() => Parallel.ForEach(usedTex, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount - 1) }, i =>
            {
                Image img = null;
                try
                {
                    var tdo = todo.FirstOrDefault(x => x.i == i);
                    img = tdo.raw != null ? WpDecodeSource(tdo.raw, sc.Texs[i].normal, cap) : direct.GetValueOrDefault(i);
                    if (img == null) return;
                    if (!alphaTex.Contains(i)) img.Convert(Image.Format.Rgb8);
                    if (img.SavePng(System.IO.Path.Combine(texDir, texNames[i])) == Error.Ok) lock (texFile) texFile[i] = texDirName + "/" + texNames[i];
                }
                catch { }
                finally { img?.Dispose(); }
            }), ct);
        }
        // ground: heights, holes, the terrain colours baked into one texture
        float[] gh = null; bool[] ghole = null; int gn = 0; Rect2 garea = default; string gtex = null;
        if (o.Ground && _heightRaw != null)
        {
            report?.Invoke("ground"); await ToSignal(GetTree(), "process_frame");
            garea = WpGroundArea(box);
            float half = _heightSize * 0.5f;
            garea = garea.Intersection(new Rect2(-half, -half, _heightSize, _heightSize));
            if (garea.Size.X > 1f && garea.Size.Y > 1f)
            {
                gn = Math.Clamp((int)MathF.Ceiling(Mathf.Max(garea.Size.X, garea.Size.Y)), 32, 512) + 1;
                gh = new float[gn * gn]; ghole = new bool[(gn - 1) * (gn - 1)];
                float cx = garea.Size.X / (gn - 1), cz = garea.Size.Y / (gn - 1);
                for (int i = 0; i < gn; i++) for (int j = 0; j < gn; j++) gh[i * gn + j] = HeightAt(garea.Position.X + j * cx, garea.Position.Y + i * cz);
                for (int i = 0; i < gn - 1; i++) for (int j = 0; j < gn - 1; j++) ghole[i * (gn - 1) + j] = AlphaAt(garea.Position.X + (j + 0.5f) * cx, garea.Position.Y + (i + 0.5f) * cz) < 128;
                int res = Math.Clamp((int)(Mathf.Max(garea.Size.X, garea.Size.Y) / 0.15f), 256, Math.Max(256, o.TexCap));
                var ga = garea;
                using var gimg = await Task.Run(() => ObjBakeGround(ga, res), ct);
                if (gimg != null)
                {
                    System.IO.Directory.CreateDirectory(texDir);
                    if (gimg.SavePng(System.IO.Path.Combine(texDir, "ground.png")) == Error.Ok) gtex = texDirName + "/ground.png";
                }
            }
            else gh = null;
        }
        ct.ThrowIfCancellationRequested();
        // .mtl
        var mtl = new System.Text.StringBuilder();
        mtl.Append($"# {name} — Rust Build {AppVersionDefault}\n");
        string F(float v) => v.ToString("0.####", Ci);
        foreach (int m in usedMats)
        {
            var w = sc.Mats[m]; var lc = w.Col.SrgbToLinear();
            mtl.Append($"\nnewmtl mat_{m}\nKd {F(lc.R)} {F(lc.G)} {F(lc.B)}\nKs 0.04 0.04 0.04\nNs {F(Mathf.Clamp((1f - w.Rough) * 900f, 2f, 900f))}\nPr {F(w.Rough)}\nillum 2\n");
            float d = w.Alpha == 2 ? Mathf.Clamp(w.Col.A, 0.05f, 1f) : 1f;
            mtl.Append($"d {F(d)}\n");
            if (w.EmitE > 0f && (w.Emit.R + w.Emit.G + w.Emit.B) > 0.01f) { var le = w.Emit.SrgbToLinear(); mtl.Append($"Ke {F(le.R * w.EmitE)} {F(le.G * w.EmitE)} {F(le.B * w.EmitE)}\n"); }
            if (w.Tex >= 0 && texFile.TryGetValue(w.Tex, out var tf)) { mtl.Append($"map_Kd {tf}\n"); if (w.Alpha != 0) mtl.Append($"map_d {tf}\n"); }
            if (w.Nrm >= 0 && texFile.TryGetValue(w.Nrm, out var nf)) mtl.Append($"map_Bump -bm {F(w.NScale)} {nf}\n");
        }
        if (gh != null) mtl.Append($"\nnewmtl ground\nKd 0.5 0.5 0.5\nKs 0 0 0\nNs 4\nPr 0.95\nillum 1\nd 1\n" + (gtex != null ? $"map_Kd {gtex}\n" : ""));
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(dir, mtlName), mtl.ToString(), new System.Text.UTF8Encoding(false), ct);
        // .obj: objects in order, every instance its own v / vt / vn
        string ObjName(int k)
        {
            var tg = sc.Tag[k];
            if (tg.owner < 0) return "Road";
            string Short(Inst i) { string p = WpPath(i); return MonumentMapName(p) ?? (string.IsNullOrEmpty(p) ? "prefab" : System.IO.Path.GetFileNameWithoutExtension(p)); }
            return o.Objects switch
            {
                2 => name,
                1 => $"{tg.mesh}",
                _ => targets.Count == 1 ? Short(targets[0]) : $"{Short(targets[tg.owner])}_{tg.owner + 1}",
            };
        }
        object GroupKey(int k) => sc.Tag[k].owner < 0 ? (object)("~road", sc.Tag[k].id) : o.Objects switch { 2 => 0, 1 => (sc.Tag[k].owner, sc.Tag[k].id), _ => sc.Tag[k].owner };
        var order = keep.GroupBy(GroupKey).ToList();
        var names = order.Select(gp => Clean(ObjName(gp.First()))).ToList();
        static string Clean(string s) => new string((s ?? "obj").Select(ch => char.IsWhiteSpace(ch) ? '_' : ch).ToArray());
        report?.Invoke("writing the .obj");
        long tris = 0; int objects = 0;
        await Task.Run(() =>
        {
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 1 << 20);
            using var w = new System.IO.StreamWriter(fs, new System.Text.UTF8Encoding(false), 1 << 20);
            w.Write($"# {name} — exported by Rust Build {AppVersionDefault}\n# metres, Y up; origin {org.X:0} {org.Y:0} {org.Z:0} in the map\nmtllib {mtlName}\n");
            long vBase = 1, tBase = 1, nBase = 1;
            for (int gi = 0; gi < order.Count; gi++)
            {
                ct.ThrowIfCancellationRequested();
                w.Write($"o {names[gi]}\n"); objects++;
                int lastMat = -1;
                foreach (int k in order[gi])
                {
                    var (g, m, xf, _) = sc.Insts[k]; var geo = sc.Geos[g]; var mat = sc.Mats[m];
                    var nb = xf.Basis.Inverse().Transposed(); bool flip = xf.Basis.Determinant() < 0f;
                    foreach (var p in geo.P) { var q = xf * p - org; w.Write("v "); w.Write(F(q.X)); w.Write(' '); w.Write(F(q.Y)); w.Write(' '); w.Write(F(q.Z)); w.Write('\n'); }
                    // every vertex gets a vt and a vn: importers fail on surfaces without them (Godot builds tangents from both)
                    var gN = geo.N ?? ObjSmoothNormals(geo);
                    if (geo.UV == null) foreach (var _ in geo.P) w.Write("vt 0 0\n");
                    else foreach (var uv in geo.UV) { float u = uv.X * mat.S.X + mat.O.X, vv = uv.Y * mat.S.Y + mat.O.Y; w.Write("vt "); w.Write(F(u)); w.Write(' '); w.Write(F(1f - vv)); w.Write('\n'); }
                    foreach (var nn in gN) { var q = (nb * nn).Normalized(); w.Write("vn "); w.Write(q.X.ToString("0.###", Ci)); w.Write(' '); w.Write(q.Y.ToString("0.###", Ci)); w.Write(' '); w.Write(q.Z.ToString("0.###", Ci)); w.Write('\n'); }
                    if (m != lastMat) { w.Write($"usemtl mat_{m}\n"); lastMat = m; }
                    for (int t = 0; t + 2 < geo.I.Length; t += 3)
                    {
                        int a = geo.I[t], b = flip ? geo.I[t + 2] : geo.I[t + 1], cc = flip ? geo.I[t + 1] : geo.I[t + 2];
                        w.Write('f');
                        foreach (int ix in new[] { a, b, cc })
                        {
                            w.Write(' '); w.Write(vBase + ix);
                            w.Write('/'); w.Write(tBase + ix); w.Write('/'); w.Write(nBase + ix);
                        }
                        w.Write('\n'); tris++;
                    }
                    vBase += geo.P.Length; tBase += geo.P.Length; nBase += geo.P.Length;
                }
            }
            if (gh != null)
            {
                w.Write("o Ground\nusemtl ground\n"); objects++;
                float cx = garea.Size.X / (gn - 1), cz = garea.Size.Y / (gn - 1);
                for (int i = 0; i < gn; i++)
                    for (int j = 0; j < gn; j++)
                    {
                        float x = garea.Position.X + j * cx - org.X, z = garea.Position.Y + i * cz - org.Z;
                        w.Write("v "); w.Write(F(x)); w.Write(' '); w.Write(F(gh[i * gn + j] - org.Y)); w.Write(' '); w.Write(F(z)); w.Write('\n');
                        w.Write("vt "); w.Write(F(j / (float)(gn - 1))); w.Write(' '); w.Write(F(1f - i / (float)(gn - 1))); w.Write('\n');
                        int j0 = Math.Max(j - 1, 0), j1 = Math.Min(j + 1, gn - 1), i0 = Math.Max(i - 1, 0), i1 = Math.Min(i + 1, gn - 1);
                        var gv = new Vector3(-(gh[i * gn + j1] - gh[i * gn + j0]) / ((j1 - j0) * cx), 1f, -(gh[i1 * gn + j] - gh[i0 * gn + j]) / ((i1 - i0) * cz)).Normalized();
                        w.Write("vn "); w.Write(gv.X.ToString("0.###", Ci)); w.Write(' '); w.Write(gv.Y.ToString("0.###", Ci)); w.Write(' '); w.Write(gv.Z.ToString("0.###", Ci)); w.Write('\n');
                    }
                for (int i = 0; i < gn - 1; i++)
                    for (int j = 0; j < gn - 1; j++)
                    {
                        if (ghole[i * (gn - 1) + j]) continue;
                        long a = vBase + i * gn + j, bb = a + 1, cc = a + gn, dd = cc + 1, ta = tBase + i * gn + j, tb = ta + 1, tc = ta + gn, td = tc + 1;
                        long na = nBase + i * gn + j, nb2 = na + 1, nc = na + gn, nd = nc + 1;
                        w.Write($"f {a}/{ta}/{na} {cc}/{tc}/{nc} {bb}/{tb}/{nb2}\nf {bb}/{tb}/{nb2} {cc}/{tc}/{nc} {dd}/{td}/{nd}\n"); tris += 2;
                    }
            }
        }, ct);
        long bytes = new System.IO.FileInfo(path).Length;
        return $"saved {System.IO.Path.GetFileName(path)}: {bytes / 1048576.0:0.0} MB, {objects} objects, {tris:N0} triangles, {usedMats.Count} materials, {texFile.Count + (gtex != null ? 1 : 0)} textures in {texDirName}/ (+ {mtlName}); metres, Y up, origin at {org.X:0} {org.Y:0} {org.Z:0}";
    }

    // The terrain's colours over an area (the web view's ground shader on the CPU): splat-weighted layer textures with
    // their tiling and biome tints, linear blend, back to sRGB.
    Image ObjBakeGround(Rect2 area, int res)
    {
        if (_splat == null || _splatRes < 2 || _layerAlbedo == null || _layerAlbedoSize == null) return null;
        int sr = _splatRes, plane = sr * sr; float half = _heightSize * 0.5f, cs = (float)_heightSize / sr;
        var bio = _biomeMap?.data; int br = _biomeRes, bch = Math.Min(5, _biomeChannels); bool jungle = _biomeChannels >= 5;
        var lin = new float[256]; for (int i = 0; i < 256; i++) lin[i] = SrgbToLin(i / 255f);
        var tint = new float[8, 5, 3];
        for (int l = 0; l < 8; l++) for (int b = 0; b < 5; b++) for (int k = 0; k < 3; k++) tint[l, b, k] = TintLin(BiomeTint[l][b][k]);
        for (int l = 0; l < 8; l++) if (_layerAlbedo[l] == null || _layerAlbedoSize[l] < 2) return null;
        var data = new byte[res * res * 3];
        float px = area.Size.X / res, pz = area.Size.Y / res;
        Parallel.For(0, res, row =>
        {
            Span<float> wgt = stackalloc float[8]; Span<float> bw = stackalloc float[5];
            float wz = area.Position.Y + (row + 0.5f) * pz;
            for (int col = 0; col < res; col++)
            {
                float wx = area.Position.X + (col + 0.5f) * px;
                // splat, bilinear
                float fx = (wx + half) / cs - 0.5f, fy = (wz + half) / cs - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sr - 1), y0 = Math.Clamp((int)MathF.Floor(fy), 0, sr - 1), x1 = Math.Min(x0 + 1, sr - 1), y1 = Math.Min(y0 + 1, sr - 1);
                float tx = Math.Clamp(fx - MathF.Floor(fx), 0f, 1f), ty = Math.Clamp(fy - MathF.Floor(fy), 0f, 1f), sum = 0f;
                for (int l = 0; l < 8; l++)
                {
                    int p = l * plane;
                    float a = _splat[p + y0 * sr + x0] + (_splat[p + y0 * sr + x1] - _splat[p + y0 * sr + x0]) * tx;
                    float b = _splat[p + y1 * sr + x0] + (_splat[p + y1 * sr + x1] - _splat[p + y1 * sr + x0]) * tx;
                    wgt[l] = (a + (b - a) * ty) / 255f; sum += wgt[l];
                }
                // biome
                bw.Clear(); float bs = 0f;
                if (bio != null && br >= 2)
                {
                    int bi = Math.Clamp((int)((wz + half) / _heightSize * br), 0, br - 1) * br + Math.Clamp((int)((wx + half) / _heightSize * br), 0, br - 1);
                    for (int k = 0; k < Math.Min(4, bch); k++) { bw[k] = bio[k * br * br + bi] / 255f; bs += bw[k]; }
                }
                if (bs < 0.001f) { if (jungle) bw[4] = 1f; else bw[1] = 1f; } else if (jungle) bw[4] = MathF.Max(0f, 1f - bs);
                float r = 0, g = 0, bl = 0;
                if (sum < 0.001f) r = g = bl = 0.106f;
                else
                    for (int l = 0; l < 8; l++)
                    {
                        if (wgt[l] < 0.002f) continue;
                        int sz = _layerAlbedoSize[l]; var ld = _layerAlbedo[l];
                        float u = wx / LayerTiling[l], v = -wz / LayerTiling[l];
                        int ix = (int)((u - MathF.Floor(u)) * sz) % sz, iy = (int)((v - MathF.Floor(v)) * sz) % sz, o = (iy * sz + ix) * 4;
                        float tr = 0, tg = 0, tb = 0;
                        for (int b = 0; b < 5; b++) { if (bw[b] <= 0f) continue; tr += tint[l, b, 0] * bw[b]; tg += tint[l, b, 1] * bw[b]; tb += tint[l, b, 2] * bw[b]; }
                        r += lin[ld[o]] * tr * wgt[l]; g += lin[ld[o + 1]] * tg * wgt[l]; bl += lin[ld[o + 2]] * tb * wgt[l];
                    }
                int q = (row * res + col) * 3;
                data[q] = ToSrgb8(MathF.Min(r, 0.9f)); data[q + 1] = ToSrgb8(MathF.Min(g, 0.9f)); data[q + 2] = ToSrgb8(MathF.Min(bl, 0.9f));
            }
        });
        return Image.CreateFromData(res, res, false, Image.Format.Rgb8, data);
    }
    static byte ToSrgb8(float c) { c = Math.Clamp(c, 0f, 1f); float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f; return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255); }

    // ---------------------------------------------------------------- 3D printing

    async Task<string> ObjWritePrint(string path, WpScene sc, List<int> keep, Aabb box, ObjOpts o, string name, System.Threading.CancellationToken ct, Action<string> report)
    {
        // base: a closed block (terrain heights or flat on top), in world coordinates
        var bp = new List<Vector3>(); var bt = new List<int>();
        float margin = o.Base == 0 ? ObjPrintMargin(box) : 0f;
        var area = new Rect2(box.Position.X - margin, box.Position.Z - margin, box.Size.X + margin * 2f, box.Size.Z + margin * 2f);
        float ext = Mathf.Max(Mathf.Max(area.Size.X, area.Size.Y), box.Size.Y);
        float s = o.SizeMm / Mathf.Max(ext, 0.01f);   // mm per metre
        float thick = o.ThickMm / s;
        float bottom = box.Position.Y;
        if (o.Base != 2)
        {
            report?.Invoke("base"); await ToSignal(GetTree(), "process_frame");
            int n = o.Base == 0 && _heightRaw != null ? Math.Clamp((int)MathF.Ceiling(Mathf.Max(area.Size.X, area.Size.Y) / 1f), 16, 300) + 1 : 2;
            var h = new float[n * n]; float lo = float.MaxValue;
            float cx = area.Size.X / (n - 1), cz = area.Size.Y / (n - 1);
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++)
            {
                float y = o.Base == 0 && _heightRaw != null ? HeightAt(area.Position.X + j * cx, area.Position.Y + i * cz) : box.Position.Y;
                h[i * n + j] = y; lo = MathF.Min(lo, y);
            }
            bottom = MathF.Min(lo, box.Position.Y) - thick;
            ObjBlock(bp, bt, area, n, h, bottom);
        }
        // everything into one welded mesh in printer coordinates: millimetres, Z up, on z = 0
        var org = new Vector3(area.GetCenter().X, bottom, area.GetCenter().Y);
        Vector3 Out(Vector3 w) => new((w.X - org.X) * s, -(w.Z - org.Z) * s, (w.Y - org.Y) * s);
        report?.Invoke("welding the mesh");
        var verts = new List<Vector3>(); var faces = new List<int>();
        int skippedLow = 0;
        await Task.Run(() =>
        {
            var weld = new Dictionary<(long, long, long), int>();
            int V(Vector3 w)
            {
                var p = Out(w);
                var key = ((long)MathF.Round(p.X * 1000f), (long)MathF.Round(p.Y * 1000f), (long)MathF.Round(p.Z * 1000f));   // 1 µm
                if (!weld.TryGetValue(key, out int i)) { i = verts.Count; verts.Add(p); weld[key] = i; }
                return i;
            }
            void Tri(int a, int b, int c) { if (a == b || b == c || a == c) return; faces.Add(a); faces.Add(b); faces.Add(c); }
            foreach (int k in keep)
            {
                ct.ThrowIfCancellationRequested();
                var (g, _, xf, _) = sc.Insts[k]; var geo = sc.Geos[g]; bool flip = xf.Basis.Determinant() < 0f;
                var map = new int[geo.P.Length];
                for (int i = 0; i < geo.P.Length; i++) map[i] = V(xf * geo.P[i]);
                for (int t = 0; t + 2 < geo.I.Length; t += 3)
                {
                    int a = map[geo.I[t]], b = map[geo.I[t + 1]], c = map[geo.I[t + 2]];
                    if (flip) Tri(a, c, b); else Tri(a, b, c);
                }
                if (geo.I.Length < 3) skippedLow++;
            }
            var bm = bp.Select(V).ToArray();
            for (int t = 0; t + 2 < bt.Count; t += 3) Tri(bm[bt[t]], bm[bt[t + 1]], bm[bt[t + 2]]);
        }, ct);
        report?.Invoke("writing the .obj");
        Vector3 mn = verts[0], mx = verts[0];
        foreach (var p in verts) { mn = mn.Min(p); mx = mx.Max(p); }
        await Task.Run(() =>
        {
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 1 << 20);
            using var w = new System.IO.StreamWriter(fs, new System.Text.UTF8Encoding(false), 1 << 20);
            w.Write($"# {name} — exported by Rust Build {AppVersionDefault} for 3D printing\n# millimetres, Z up, standing on z = 0; scale 1:{1000f / s:0}; {mx.X - mn.X:0.#} x {mx.Y - mn.Y:0.#} x {mx.Z - mn.Z:0.#} mm\n");
            w.Write($"o {new string(name.Select(ch => char.IsWhiteSpace(ch) ? '_' : ch).ToArray())}\n");
            foreach (var p in verts) { w.Write("v "); w.Write(p.X.ToString("0.###", Ci)); w.Write(' '); w.Write(p.Y.ToString("0.###", Ci)); w.Write(' '); w.Write(p.Z.ToString("0.###", Ci)); w.Write('\n'); }
            for (int t = 0; t + 2 < faces.Count; t += 3) { ct.ThrowIfCancellationRequested(); w.Write("f "); w.Write(faces[t] + 1); w.Write(' '); w.Write(faces[t + 1] + 1); w.Write(' '); w.Write(faces[t + 2] + 1); w.Write('\n'); }
        }, ct);
        long bytes = new System.IO.FileInfo(path).Length;
        string baseTxt = o.Base switch { 0 => $"terrain block {o.ThickMm:0.#} mm under its lowest point", 1 => $"flat plate {o.ThickMm:0.#} mm", _ => "no base" };
        return $"saved {System.IO.Path.GetFileName(path)}: {bytes / 1048576.0:0.0} MB, {faces.Count / 3:N0} triangles, {mx.X - mn.X:0} × {mx.Y - mn.Y:0} × {mx.Z - mn.Z:0} mm (scale 1:{1000f / s:0}), {baseTxt}; millimetres, Z up";
    }

    // A closed block: the top follows h (n × n over area), straight sides down to y = bottom, a flat bottom.
    // Every face points out (the slicer sees a solid).
    static void ObjBlock(List<Vector3> p, List<int> t, Rect2 area, int n, float[] h, float bottom)
    {
        float cx = area.Size.X / (n - 1), cz = area.Size.Y / (n - 1);
        int top = p.Count;
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) p.Add(new Vector3(area.Position.X + j * cx, h[i * n + j], area.Position.Y + i * cz));
        int T(int i, int j) => top + i * n + j;
        void Add(int a, int b, int c, Vector3 outward)
        {
            var nn = (p[b] - p[a]).Cross(p[c] - p[a]);
            if (nn.Dot(outward) < 0f) (b, c) = (c, b);
            t.Add(a); t.Add(b); t.Add(c);
        }
        for (int i = 0; i < n - 1; i++)
            for (int j = 0; j < n - 1; j++)
            {
                Add(T(i, j), T(i + 1, j), T(i, j + 1), Vector3.Up);
                Add(T(i + 1, j), T(i + 1, j + 1), T(i, j + 1), Vector3.Up);
            }
        // the rim, round the edge in order, and a bottom vertex under each rim vertex
        var rim = new List<(int i, int j)>();
        for (int j = 0; j < n - 1; j++) rim.Add((0, j));
        for (int i = 0; i < n - 1; i++) rim.Add((i, n - 1));
        for (int j = n - 1; j > 0; j--) rim.Add((n - 1, j));
        for (int i = n - 1; i > 0; i--) rim.Add((i, 0));
        int bot = p.Count;
        foreach (var (i, j) in rim) { var q = p[T(i, j)]; p.Add(new Vector3(q.X, bottom, q.Z)); }
        var ctr = area.GetCenter(); int bc = p.Count; p.Add(new Vector3(ctr.X, bottom, ctr.Y));
        int R = rim.Count;
        for (int k = 0; k < R; k++)
        {
            int k1 = (k + 1) % R;
            var a = T(rim[k].i, rim[k].j); var b = T(rim[k1].i, rim[k1].j);
            var mid = (p[a] + p[b]) * 0.5f; var outward = new Vector3(mid.X - ctr.X, 0f, mid.Z - ctr.Y);
            Add(a, b, bot + k1, outward); Add(a, bot + k1, bot + k, outward);
            Add(bc, bot + k, bot + k1, Vector3.Down);
        }
    }
}
