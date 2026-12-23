using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// File ▸ Export ▸ Web View of Selection (3D HTML)…: the selected monument, custom prefab or placed prefabs as one
// self-contained .html file with a textured three.js model you can look around or walk through in first person.
//   • the meshes the editor draws (the LOD for the chosen detail), each mesh stored once and placed by its transforms
//     (monuments reuse the same pipes, walls and crates many times), positions / UVs 16-bit in the mesh's bounds,
//     octahedral normals, indices against the high-water mark, gzip;
//   • the editor's materials: albedo texture and colour, cut-out and blended alpha, cull mode, roughness, UV scale /
//     offset, normal map (optional), emission; every texture as WebP, sized down until the page fits the size limit;
//   • the ground around it the way the editor's terrain shader draws it: heights, the splat / biome / alpha (holes)
//     cells of the patch and the 8 terrain layer textures with their tiling, distance mix and biome tints;
//   • three.js, its OrbitControls / RoomEnvironment and three-mesh-bvh (first person collision) from the jsDelivr CDN.
public partial class Main
{
    PanelContainer _wpPanel; OptionButton _wpDetail; CheckBox _wpGround, _wpNormals; HSlider _wpSize; Label _wpSizeLbl, _wpStatus, _wpSel;
    FileDialog _wpDlg; string _wpLast;
    static readonly float[] WpLodDist = { 0f, 20f, 60f, 150f, 320f }, WpMinSize = { 0f, 0.1f, 0.3f, 0.6f, 1.2f };   // [4]: only when Low does not fit
    static readonly int[] WpTexCaps = { 1024, 512, 256, 128, 64, 32 };
    const long WpMaxTris = 3_000_000;   // drawn triangles a phone still turns smoothly
    static readonly float[] WpMapCluster = { 0.1f, 0.15f, 0.3f, 0.5f, 0.9f };   // whole map: corners merged on this grid per detail

    sealed class WpMat { public int Tex = -1, Nrm = -1, Alpha, Side; public Color Col = new(1, 1, 1, 1); public float Cut = 0.5f, Rough = 0.8f, NScale = 1f, EmitE; public Vector2 S = Vector2.One, O = Vector2.Zero; public Color Emit = new(0, 0, 0); public bool Off; }   // Off: drawn over the ground (roads)
    sealed class WpGeo { public Vector3[] P, N; public Vector2[] UV; public int[] I; public float Area, UvArea; public byte[] B, W; }   // B / W: 4 bone indices / weights per vertex (skinned)
    sealed class WpScene
    {
        public readonly List<WpMat> Mats = new(); public readonly List<(Texture2D t, bool normal)> Texs = new();
        public readonly List<WpGeo> Geos = new(); public readonly List<(int g, int m, Transform3D xf, int a)> Insts = new();   // a: moving part (-1 = static)
        public readonly List<float> Doors = new();             // door open time (s)
        public readonly List<WpAnim> Anims = new();            // moving door parts: the game's open animation sampled
        public Aabb Box; public bool HasBox; public long Tris; public int Meshes;
        public readonly List<WpSkinned> Skins = new(); public WpExtra Extra;
        public readonly List<(int owner, string mesh, ulong id)> Tag = new();   // per Insts entry: which target (-1: a road), the mesh node (ObjExport.cs objects)
        public readonly List<WpSpawn> Spawn = new();   // whole map: the Server Spawns layer (trees, resources, loot)
        public readonly Dictionary<int, WpTint> TexTint = new();   // texture index → the editor's detail-slot tint, baked into the picture
    }
    // The editor's masked tints live in the material's detail slot (a solid colour × mask): the biome tint of _BIOMELAYER_ON
    // gravel / coal (railway gravel, gravel piles at monuments such as the large excavator) and masked _DETAILLAYER_ON colours.
    // The page has no detail slot, so the tint is baked into a copy of the albedo texture.
    int _wpLastTints;   // tinted textures in the last export (check)
    sealed class WpTint { public Texture2D Mask; public Color C; public bool Mix; public (Color r, Color g, Color b)? Cz; }   // Cz: clothing colours per mask channel
    // One spawned model: its mesh parts (in the model's own space) and every place it stands. Cat: 0 trees and bushes,
    // 1 resources (ore, collectables, logs), 2 loot and junk piles. The page draws them instanced, per map cell.
    sealed class WpSpawn { public int Cat; public readonly List<(int g, int m, Transform3D local)> Parts = new(); public readonly List<Transform3D> Inst = new(); }
    sealed class WpAnim { public int Door; public Node3D Node; public readonly List<Transform3D> Samples = new(); }   // Door -1: a part on the demo timeline
    // Demo web view (WebDemoExport.cs): moving parts sampled on the timeline, players' skeletons, eyes, shots
    sealed class WpExtra
    {
        public readonly List<(Node3D node, List<Transform3D> samples)> Parts = new();   // world transform per sample (zero basis: not there)
        public readonly List<WpRigSrc> Rigs = new();
    }
    sealed class WpRigSrc { public Skeleton3D Skel; public int[] Bones, Parents;   // Pose: each bone relative to its parent (Parents[b] < b, -1 = skeleton)
        public readonly List<Transform3D> Root = new(); public readonly List<Transform3D[]> Pose = new(); public readonly List<bool> Vis = new(); }
    sealed class WpSkinned { public int G, M, Rig; public int[] BindBone; public Transform3D[] Bind; }

    void OpenWebPrefabExport()
    {
        if (_world == null) { Notify("Open a map first", LogWarn); return; }
        if (_wpPanel == null) WpBuildPanel();
        WpSelInfo();
        _wpPanel.Visible = true; _wpPanel.MoveToFront();
    }

    void WpBuildPanel()
    {
        _wpPanel = new PanelContainer { Name = "WebPrefabExport", Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _wpPanel.Position = new Vector2(Mathf.Max(0, vs.X * 0.5f - 210), 120);
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        Label L(string t, float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        v.AddChild(L("The selected monument, custom prefab or prefabs as a textured 3D model in one .html file for a website: look around it or walk through it in first person. three.js is loaded from a CDN, so the page needs internet the first time it opens.", 0.8f));
        _wpSel = L("", 0.9f); v.AddChild(_wpSel);
        HBoxContainer Row(string t, Control c, string tip) { var r = new HBoxContainer(); var l = new Label { Text = t, CustomMinimumSize = new Vector2(130, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }; r.AddChild(l); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; r.AddChild(c); return r; }
        var sr = new HBoxContainer();
        _wpSize = new HSlider { MinValue = 1, MaxValue = 20, Step = 0.5, Value = 20, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        _wpSizeLbl = new Label { Text = "20 MB", CustomMinimumSize = new Vector2(50, 0) };
        _wpSize.ValueChanged += x => _wpSizeLbl.Text = $"{x:0.#} MB";
        sr.AddChild(_wpSize); sr.AddChild(_wpSizeLbl);
        v.AddChild(Row("Size limit", sr, "The page is made to fit this: the textures are made smaller (and, if that is not enough, the model less detailed) until it does."));
        _wpDetail = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wpDetail.AddItem("Full (closest LOD)"); _wpDetail.AddItem("High"); _wpDetail.AddItem("Medium"); _wpDetail.AddItem("Low"); _wpDetail.Selected = 0;
        v.AddChild(Row("Model detail", _wpDetail, "Which level of detail of the game's meshes to use, as the editor shows them from close by (Full) to further away (Low); Low and Medium also leave out small props."));
        _wpNormals = new CheckBox { Text = "Normal maps (surface detail)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "The materials' normal maps, at half the size of the colour textures" };
        v.AddChild(_wpNormals);
        _wpGround = new CheckBox { Text = "Ground around it (terrain textures, holes, sea)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        v.AddChild(_wpGround);
        _wpStatus = L("", 0.75f); v.AddChild(_wpStatus);
        var bx = new HBoxContainer(); bx.AddThemeConstantOverride("separation", 6);
        var b = new Button { Text = "Export…", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        b.Pressed += WpExportDialog;
        bx.AddChild(b); bx.AddChild(WebEmbedButton(() => _wpLast));
        v.AddChild(bx);
        _wpPanel.AddChild(v);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_wpPanel);
        _wpPanel.VisibilityChanged += () => { if (_wpPanel.Visible) WpSelInfo(); };
        MakeFloating(_wpPanel, "Export Web View of Selection (3D HTML)", 420, 0);
    }

    List<Inst> WpTargets() => _selection.Where(i => InstAlive(i) && i.Node != null && i.Node.IsInsideTree() && i.Node.IsVisibleInTree()).Distinct().ToList();

    string WpPath(Inst i) => i.IsNew ? i.NewPath : pool.TryGet(i.Id);

    string WpName(List<Inst> t)
    {
        if (t.Count == 0) return "Selection";
        string Short(Inst i) { string p = WpPath(i); return MonumentMapName(p) ?? (string.IsNullOrEmpty(p) ? "prefab" : System.IO.Path.GetFileNameWithoutExtension(p)); }
        if (t.Count == 1) return Short(t[0]);
        var mon = t.Select(WpPath).Select(MonumentMapName).FirstOrDefault(n => n != null);
        return mon != null ? mon + $" + {t.Count - 1} prefabs" : $"Custom prefab ({t.Count} prefabs)";
    }

    void WpSelInfo()
    {
        if (_wpSel == null) return;
        var t = WpTargets();
        _wpSel.Text = t.Count == 0 ? "Nothing selected: select a monument, or the prefabs of a custom prefab (box select or a group), then export." : $"Selection: {WpName(t)}";
    }

    void WpExportDialog()
    {
        var t = WpTargets();
        if (t.Count == 0) { WpSelInfo(); Notify("Select a monument or prefabs first", LogWarn); return; }
        if (_wpDlg == null)
        {
            _wpDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export web view of the selection (HTML)", OkButtonText = "Export", Filters = new[] { "*.html ; Web page" } };
            _wpDlg.FileSelected += f => WpExportUi(f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? f : f + ".html");
            AddChild(_wpDlg);
        }
        string nm = new string(WpName(t).Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()).Trim('_');
        _wpDlg.CurrentFile = (nm.Length == 0 ? "prefab" : nm.ToLowerInvariant()) + "_3d.html";
        _wpDlg.PopupCenteredRatio(0.7f);
    }

    async void WpExportUi(string path)
    {
        if (_world == null || BusyActive) return;
        var b = BusyBegin("Exporting web view of the selection", cancellable: true);
        var targets = WpTargets();
        string fileTitle = System.IO.Path.GetFileNameWithoutExtension(path);
        string title = string.IsNullOrWhiteSpace(fileTitle) ? null : targets.Count > 1 ? $"{fileTitle} ({targets.Count} prefabs)" : fileTitle;
        string r;
        try
        {
            BusyReport(b, -1f, "meshes…"); await BusyFrames(2);
            r = await WpExport(path, targets, (float)_wpSize.Value, Mathf.Clamp(_wpDetail.Selected, 0, 3), _wpNormals.ButtonPressed, _wpGround.ButtonPressed, b.Token, s => BusyReport(b, -1f, s), title);
        }
        catch (OperationCanceledException) { r = "export cancelled"; }
        catch (Exception e) { r = "export failed: " + e.Message; GD.PrintErr(e); }
        finally { BusyEnd(b); }
        if (r.StartsWith("saved")) _wpLast = path;
        if (_wpStatus != null) _wpStatus.Text = r;
        Notify(r, r.StartsWith("saved") ? LogNotice : LogWarn);
        GD.Print("[webprefab] " + r);
    }

    // ---- collect the meshes and materials as the editor draws them ----

    // The game's LOD for distance d (Lod.cs metas, not the editor's draw distances): no HLOD proxies (MonumentHlod.cs), and a last
    // LOD the game culls further away is kept, so walking through the model nothing is missing; LOD copies are hidden while
    // Graphics ▸ LOD is off, so their parent's visibility counts.
    static bool WpLodShown(MeshInstance3D mi, float d, bool hlod)
    {
        // lowest detail: the monument's baked HLOD proxies stand in for the meshes they replace in game
        bool underProxy = !mi.VisibilityParent.IsEmpty && mi.GetNodeOrNull(mi.VisibilityParent) is MeshInstance3D vp && vp.HasMeta("lodmin");
        if (mi.HasMeta("lodmin")) return hlod && mi.GetParent() is Node3D pp && pp.IsVisibleInTree();
        if (hlod && underProxy) return false;
        bool lods = mi.HasMeta("lods");
        if (lods ? !(mi.GetParent() is Node3D p && p.IsVisibleInTree()) : !mi.IsVisibleInTree()) return false;
        if (!mi.HasMeta("lodr")) return !lods;
        var r = (Vector2)mi.GetMeta("lodr");
        if (r.X > d) return false;
        return r.Y <= 0f || d < r.Y || mi.HasMeta("lodc");
    }

    // The square of ground round a box (WpBuildGround), also where roads and rails are taken from.
    Rect2 WpGroundArea(Aabb box)
    {
        float ext = Mathf.Max(box.Size.X, box.Size.Z), margin = Mathf.Clamp(ext * 0.2f, 25f, 90f);
        float side = Mathf.Min(ext + margin * 2f, _heightSize > 0 ? _heightSize : 1e9f);
        var c = box.GetCenter();
        return new Rect2(c.X - side * 0.5f, c.Z - side * 0.5f, side, side);
    }

    WpScene WpCollect(List<Inst> targets, int detail, bool normals, bool doors = false, WpExtra extra = null, bool paths = false, Rect2? pathArea = null, bool cullUnder = false, float cluster = 0f,
        Dictionary<(ulong, int), (Vector3[] vs, Vector3[] ns, Vector2[] uv, int[] ix)> rawCache = null, Func<float, float, float> groundY = null, bool spawns = false)   // rawCache: surfaces already read back (an export tries several levels of detail)
    {
        var sc = new WpScene { Extra = extra };
        var swAll = System.Diagnostics.Stopwatch.StartNew(); long tRead = 0, tFind = 0, tMat = 0; int nRead = 0;
        var rigOf = new Dictionary<ulong, int>();
        if (extra != null)
        {
            foreach (var (node, samples) in extra.Parts)
            {
                if (!GodotObject.IsInstanceValid(node)) continue;
                var an = new WpAnim { Door = -1, Node = node }; an.Samples.AddRange(samples);
                sc.Anims.Add(an);
            }
            for (int r = 0; r < extra.Rigs.Count; r++) if (GodotObject.IsInstanceValid(extra.Rigs[r].Skel)) rigOf[extra.Rigs[r].Skel.GetInstanceId()] = r;
        }
        // doors (DoorClips.cs): the open clip sampled at 9 points, every animated node of it a moving part in the page
        var animOf = new Dictionary<ulong, int>();
        for (int a = 0; a < sc.Anims.Count; a++) animOf[sc.Anims[a].Node.GetInstanceId()] = a;
        if (doors)
            foreach (var (host, _) in _animHosts.ToList())
            {
                if (!GodotObject.IsInstanceValid(host) || !host.IsInsideTree() || !targets.Any(t => t.Node == host || t.Node.IsAncestorOf(host))) continue;
                AnimDoor d;
                try { d = FindAnimDoor(host); } catch { continue; }
                if (d == null || d.Host != host || d.OpenClip == null || d.Playing || d.Open) continue;
                var nodes = d.OpenClip.Binds.Select(b => b.node).Where(n => GodotObject.IsInstanceValid(n) && n.IsInsideTree()).Distinct().ToList();
                if (nodes.Count == 0 || nodes.Any(n => animOf.ContainsKey(n.GetInstanceId()))) continue;
                int di = sc.Doors.Count; sc.Doors.Add(MathF.Max(0.6f, (d.OpenClip.Stop - d.OpenClip.Start) / MathF.Max(1f, d.Speed)));
                var idx = new Dictionary<Node3D, int>();
                foreach (var n in nodes) { idx[n] = sc.Anims.Count; animOf[n.GetInstanceId()] = sc.Anims.Count; sc.Anims.Add(new WpAnim { Door = di, Node = n }); }
                const int K = 9;
                try
                {
                    for (int k = 0; k < K; k++)
                    {
                        ApplyAnimPose(d.OpenClip, d.OpenClip.Start + (d.OpenClip.Stop - d.OpenClip.Start) * k / (K - 1), d.Rest);
                        foreach (var n in nodes) sc.Anims[idx[n]].Samples.Add(n.GlobalTransform);
                    }
                }
                finally { foreach (var kv in d.Rest) if (GodotObject.IsInstanceValid(kv.Key)) kv.Key.Transform = kv.Value; }
            }
        int AnimOf(Node n, Node stop)
        {
            for (int g = 0; n != null && g < 40; n = n.GetParent(), g++)
            {
                if (animOf.TryGetValue(n.GetInstanceId(), out int a)) return a;
                if (n == stop) break;
            }
            return -1;
        }
        float dist = WpLodDist[detail], minSize = WpMinSize[detail] * (cluster > 0f ? 3f : 1f);   // whole map: small props left out sooner
        var geoKey = new Dictionary<(ulong, int), int>(); var matKey = new Dictionary<ulong, int>(); var texKey = new Dictionary<(ulong, bool), int>();
        var done = new HashSet<ulong>();
        int TexOf(Texture2D t, bool normal)
        {
            if (t == null) return -1;
            var k = (t.GetInstanceId(), normal);
            if (texKey.TryGetValue(k, out int i)) return i;
            i = sc.Texs.Count; sc.Texs.Add((t, normal)); texKey[k] = i; return i;
        }
        var tintKey = new Dictionary<(ulong, ulong, uint, bool), int>();
        int TexTinted(Texture2D t, WpTint tint)
        {
            var k = (t.GetInstanceId(), tint.Mask?.GetInstanceId() ?? 0UL, tint.C.ToRgba32() ^ (tint.Cz is { } cz ? cz.r.ToRgba32() * 31u ^ cz.g.ToRgba32() * 131u ^ cz.b.ToRgba32() * 1031u : 0u), tint.Mix);
            if (tintKey.TryGetValue(k, out int i)) return i;
            i = sc.Texs.Count; sc.Texs.Add((t, false)); sc.TexTint[i] = tint; tintKey[k] = i; return i;
        }
        int MatOf(Material m, Vector3? at = null)
        {
            if (m == NoDrawMat) return -1;
            ulong k = m == null ? 0UL : m.GetInstanceId();
            // a material painted with the ground (terrain layer pass): its colour depends on where it stands (64 m cells)
            if (m is StandardMaterial3D tsm && at is Vector3 ap) for (var np = tsm.NextPass; np != null; np = np.NextPass)
                if (WpIsTerrainPass(np)) { k ^= (ulong)HashCode.Combine(Mathf.FloorToInt(ap.X / 64f), Mathf.FloorToInt(ap.Z / 64f)) << 20; break; }
            if (matKey.TryGetValue(k, out int i)) return i;
            var w = new WpMat();
            if (m is StandardMaterial3D sm)
            {
                if (sm.BlendMode == BaseMaterial3D.BlendModeEnum.Add || sm.BlendMode == BaseMaterial3D.BlendModeEnum.Mul || (sm.ShadingMode == BaseMaterial3D.ShadingModeEnum.Unshaded && sm.NoDepthTest)) { matKey[k] = -1; return -1; }
                w.Col = sm.AlbedoColor;
                w.Tex = TexOf(sm.AlbedoTexture, false);
                if (sm.DetailEnabled && WpDetailTint(sm) is { } tint)
                {
                    if (w.Tex >= 0) w.Tex = TexTinted(sm.AlbedoTexture, tint);
                    else if (tint.Mask == null) w.Col = WpTintColor(w.Col, tint, 1f);   // no texture: the colour takes the whole tint
                    else w.Col = WpTintColor(w.Col, tint, 0.75f);                       // (mask unknown without UVs: most of it)
                }
                if (sm.NextPass != null) w.Col = WpFoldPasses(sm, w.Col, at);   // WebExportPasses.cs: detail / layer / terrain passes
                if (normals && sm.NormalEnabled && sm.NormalTexture != null) { w.Nrm = TexOf(sm.NormalTexture, true); w.NScale = sm.NormalScale; }
                w.Alpha = sm.Transparency switch
                {
                    BaseMaterial3D.TransparencyEnum.Disabled => 0,
                    BaseMaterial3D.TransparencyEnum.AlphaScissor or BaseMaterial3D.TransparencyEnum.AlphaHash => 1,
                    _ => 2,
                };
                if (w.Alpha == 1) w.Cut = sm.Transparency == BaseMaterial3D.TransparencyEnum.AlphaScissor ? sm.AlphaScissorThreshold : 0.5f;
                if (w.Alpha == 2 && w.Col.A < 0.02f) { matKey[k] = -1; return -1; }
                w.Side = sm.CullMode switch { BaseMaterial3D.CullModeEnum.Disabled => 1, BaseMaterial3D.CullModeEnum.Front => 2, _ => 0 };
                w.Rough = sm.Roughness;
                w.S = new Vector2(sm.Uv1Scale.X, sm.Uv1Scale.Y); w.O = new Vector2(sm.Uv1Offset.X, sm.Uv1Offset.Y);
                if (sm.EmissionEnabled) { w.Emit = sm.Emission; w.EmitE = sm.EmissionEnergyMultiplier; }
                if (sm.ShadingMode == BaseMaterial3D.ShadingModeEnum.Unshaded) { w.Emit = w.Col; w.EmitE = 0.6f; }
            }
            else if (m is ShaderMaterial shm)
            {
                if (shm.Shader != null && shm.Shader == _extShader)
                {
                    // sign / photo pictures (MapExt.cs decal overlay): blended, v flipped like its shader
                    w.Tex = shm.GetShaderParameter("img").Obj is Texture2D st ? TexOf(st, false) : -1;
                    if (w.Tex < 0) { matKey[k] = -1; return -1; }
                    w.Alpha = 2; w.S = new Vector2(1, -1); w.O = new Vector2(0, 1); w.Rough = 0.85f;
                    float em = shm.GetShaderParameter("emission").AsSingle(); if (em > 0f) { w.Emit = new Color(1, 1, 1); w.EmitE = em; }
                    i = sc.Mats.Count; sc.Mats.Add(w); matKey[k] = i; return i;
                }
                if (shm.Shader != null && (shm.Shader.ResourcePath ?? "").EndsWith("water.gdshader", StringComparison.OrdinalIgnoreCase))
                {
                    // prefab WaterBody surfaces (WaterFixes.cs: swamp, toxic and pool water): the editor's water colours, see-through,
                    // both sides (the disc faces down; it showed white or not at all)
                    var sc0 = shm.GetShaderParameter("shallow_color"); var dc0 = shm.GetShaderParameter("deep_color");
                    Color sh = sc0.VariantType == Variant.Type.Color ? sc0.AsColor() : new Color(0.10f, 0.36f, 0.33f, 0.66f);
                    Color dp = dc0.VariantType == Variant.Type.Color ? dc0.AsColor() : new Color(0.03f, 0.15f, 0.16f, 0.88f);
                    var c = sh.Lerp(dp, 0.3f);
                    w.Col = new Color(c.R, c.G, c.B, Mathf.Clamp(c.A, 0.55f, 0.85f)); w.Alpha = 2; w.Side = 1; w.Rough = 0.3f;
                    w.Emit = new Color(c.R, c.G, c.B); w.EmitE = 0.35f;   // the editor's water is lit by the sky: not near black
                    i = sc.Mats.Count; sc.Mats.Add(w); matKey[k] = i; return i;
                }
                if (shm.Shader != null && _ofColorizeShader.Contains(shm.Shader) && shm.GetShaderParameter("albedo_tex").Obj is Texture2D ca && shm.GetShaderParameter("mask_tex").Obj is Texture2D cm)
                {
                    // clothing recoloured by R/G/B areas (Outfit.cs OfClothMat: the red hoodie is a grey one with a red area)
                    Color Cp(string n) => shm.GetShaderParameter(n) is var cv && cv.VariantType == Variant.Type.Color ? cv.AsColor() : new Color(0.7354f, 0.7354f, 0.7354f);
                    w.Tex = TexTinted(ca, new WpTint { Mask = cm, C = Colors.White, Cz = (Cp("col_r"), Cp("col_g"), Cp("col_b")) });
                    w.Col = Cp("albedo_color");
                    var us = shm.GetShaderParameter("uv_scale"); var uo = shm.GetShaderParameter("uv_offset");
                    if (us.VariantType == Variant.Type.Vector3) w.S = new Vector2(us.AsVector3().X, us.AsVector3().Y);
                    if (uo.VariantType == Variant.Type.Vector3) w.O = new Vector2(uo.AsVector3().X, uo.AsVector3().Y);
                    w.Rough = shm.GetShaderParameter("rough").AsSingle();
                    if (normals && shm.GetShaderParameter("normal_tex").Obj is Texture2D cn) { w.Nrm = TexOf(cn, true); w.NScale = shm.GetShaderParameter("normal_scale").AsSingle(); }
                    float cut = shm.GetShaderParameter("alpha_cut").AsSingle(); if (cut > 0f) { w.Alpha = 1; w.Cut = cut; }
                    if (shm.Shader == _ofColorizeShader[0]) w.Side = 1;
                    i = sc.Mats.Count; sc.Mats.Add(w); matKey[k] = i; return i;
                }
                foreach (var nm in new[] { "albedo_tex", "albedo_texture", "tex", "albedo", "main_tex", "texture_albedo" })
                    if (shm.GetShaderParameter(nm).Obj is Texture2D t2) { w.Tex = TexOf(t2, false); break; }
                foreach (var nm in new[] { "albedo_color", "color", "tint" })
                    if (shm.GetShaderParameter(nm).VariantType == Variant.Type.Color) { w.Col = shm.GetShaderParameter(nm).AsColor(); break; }
                if (w.Tex < 0 && w.Col == new Color(1, 1, 1, 1)) w.Col = new Color(0.6f, 0.6f, 0.6f);
            }
            else w.Col = new Color(0.6f, 0.6f, 0.6f);
            i = sc.Mats.Count; sc.Mats.Add(w); matKey[k] = i; return i;
        }
        // a surface's arrays are read here (this thread); welding, renumbering and clustering wait for every core (below)
        var geoRaw = new Dictionary<int, (Vector3[] vs, Vector3[] ns, Vector2[] uv, int[] ix)>();
        var geoPlain = new HashSet<int>();   // never clustered (spawned models: leaf cards would collapse)
        int GeoOf(Mesh am, int s, bool plain = false)
        {
            var k = (am.GetInstanceId(), plain ? s + 200000 : s);
            if (geoKey.TryGetValue(k, out int gi)) return gi;
            gi = -1;
            try
            {
                if (rawCache != null && rawCache.TryGetValue(k, out var rc)) { gi = sc.Geos.Count; sc.Geos.Add(null); geoRaw[gi] = rc; geoKey[k] = gi; if (plain) geoPlain.Add(gi); return gi; }
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var arr = am.SurfaceGetArrays(s);
                var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                if (vs != null && vs.Length >= 3)
                {
                    var ns = arr[(int)Mesh.ArrayType.Normal].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Normal].AsVector3Array();
                    var uv = arr[(int)Mesh.ArrayType.TexUV].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.TexUV].AsVector2Array();
                    var ix = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Index].AsInt32Array();
                    gi = sc.Geos.Count; sc.Geos.Add(null); geoRaw[gi] = (vs, ns, uv, ix);
                    if (plain) geoPlain.Add(gi);
                    if (rawCache != null) rawCache[k] = (vs, ns, uv, ix);
                }
                tRead += System.Diagnostics.Stopwatch.GetTimestamp() - t0; nRead++;
            }
            catch (Exception e) { GD.Print($"[webprefab] mesh skipped: {e.Message}"); }
            geoKey[k] = gi; return gi;
        }
        int GeoOfSkinned(Mesh am, int s)
        {
            var k = (am.GetInstanceId(), s + 100000);
            if (geoKey.TryGetValue(k, out int gi)) return gi;
            gi = -1;
            try
            {
                var arr = am.SurfaceGetArrays(s);
                var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                var ns = arr[(int)Mesh.ArrayType.Normal].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Normal].AsVector3Array();
                var uv = arr[(int)Mesh.ArrayType.TexUV].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.TexUV].AsVector2Array();
                var bo = arr[(int)Mesh.ArrayType.Bones].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Bones].AsInt32Array();
                var we = arr[(int)Mesh.ArrayType.Weights].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Weights].AsFloat32Array();
                var ix = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Index].AsInt32Array();
                if (vs != null && vs.Length >= 3 && bo != null && we != null && bo.Length >= vs.Length * 4 && we.Length == bo.Length)
                {
                    int per = bo.Length / vs.Length;   // 4 or 8 influences
                    if (ix == null || ix.Length < 3) ix = Enumerable.Range(0, vs.Length / 3 * 3).ToArray();
                    var map = new int[vs.Length]; Array.Fill(map, -1); var order = new List<int>(vs.Length); var idx = new List<int>(ix.Length);
                    for (int t = 0; t + 2 < ix.Length; t += 3)
                    {
                        int a = ix[t], b = ix[t + 2], c = ix[t + 1];
                        if (a == b || b == c || a == c || (uint)a >= vs.Length || (uint)b >= vs.Length || (uint)c >= vs.Length) continue;
                        foreach (int vv in new[] { a, b, c }) { if (map[vv] < 0) { map[vv] = order.Count; order.Add(vv); } idx.Add(map[vv]); }
                    }
                    if (idx.Count >= 3)
                    {
                        int V = order.Count; var B = new byte[V * 4]; var W = new byte[V * 4];
                        for (int i = 0; i < V; i++)
                        {
                            int o = order[i]; float sum = 0; for (int q = 0; q < 4; q++) sum += we[o * per + q];
                            if (sum <= 0) sum = 1;
                            int left = 255;
                            for (int q = 0; q < 4; q++)
                            {
                                B[i * 4 + q] = (byte)Math.Clamp(bo[o * per + q], 0, 255);
                                int wq = q == 3 ? left : Math.Clamp((int)MathF.Round(we[o * per + q] / sum * 255f), 0, left); W[i * 4 + q] = (byte)wq; left -= wq;
                            }
                        }
                        var g = new WpGeo { P = order.Select(o => vs[o]).ToArray(), N = ns != null && ns.Length == vs.Length ? order.Select(o => ns[o]).ToArray() : null, UV = uv != null && uv.Length == vs.Length ? order.Select(o => uv[o]).ToArray() : null, I = idx.ToArray(), B = B, W = W };
                        for (int t = 0; t + 2 < g.I.Length; t += 3)
                        {
                            int a = g.I[t], b = g.I[t + 1], c = g.I[t + 2];
                            g.Area += (g.P[b] - g.P[a]).Cross(g.P[c] - g.P[a]).Length() * 0.5f;
                            if (g.UV != null) { var e1 = g.UV[b] - g.UV[a]; var e2 = g.UV[c] - g.UV[a]; g.UvArea += MathF.Abs(e1.X * e2.Y - e1.Y * e2.X) * 0.5f; }
                        }
                        gi = sc.Geos.Count; sc.Geos.Add(g);
                    }
                }
            }
            catch (Exception e) { GD.Print($"[webprefab] skinned mesh skipped: {e.Message}"); }
            geoKey[k] = gi; return gi;
        }
        for (int oi = 0; oi < targets.Count; oi++)
        {
            var ins = targets[oi];
            long tf0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var list = ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().ToList();
            tFind += System.Diagnostics.Stopwatch.GetTimestamp() - tf0;
            if (ins.Node is MeshInstance3D self) list.Insert(0, self);
            foreach (var mi in list)
            {
                if (!done.Add(mi.GetInstanceId())) continue;
                if (IsEditorHelperMesh(mi)) continue;   // CaptureRegionAndDrop.cs: safe zone of the selection, volume gizmos
                if (mi.Skin != null && rigOf.Count > 0 && mi.Mesh is Mesh skm && mi.GetNodeOrNull<Skeleton3D>(mi.Skeleton) is Skeleton3D skel && rigOf.TryGetValue(skel.GetInstanceId(), out int rig))
                {
                    var rs = extra.Rigs[rig]; int nb = mi.Skin.GetBindCount();
                    var bb = new int[nb]; var bx = new Transform3D[nb];
                    for (int k = 0; k < nb; k++) { int bone = mi.Skin.GetBindBone(k); int li = Array.IndexOf(rs.Bones, bone); bb[k] = Math.Max(0, li); bx[k] = mi.Skin.GetBindPose(k); }
                    for (int s = 0; s < skm.GetSurfaceCount(); s++)
                    {
                        int m = MatOf(mi.GetActiveMaterial(s), mi.GlobalPosition); if (m < 0) continue;
                        int g = GeoOfSkinned(skm, s); if (g < 0) continue;
                        sc.Skins.Add(new WpSkinned { G = g, M = m, Rig = rig, BindBone = bb, Bind = bx }); sc.Tris += sc.Geos[g].I.Length / 3;
                    }
                    continue;
                }
                if (mi.Mesh is not Mesh am || (mi.Layers & 1u) == 0 || !WpLodShown(mi, dist, detail == 4)) continue;
                if (mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;   // shadow proxies: never drawn
                var xf = mi.GlobalTransform;
                var ab = xf * am.GetAabb();
                if (minSize > 0f && ab.Size.Length() < minSize) continue;
                // whole map: meshes all under the ground (road / rail tunnels, basements) are never seen from outside
                if (cullUnder && _heightRaw != null)
                {
                    var cc = ab.GetCenter();
                    float gmin = Mathf.Min(HeightAt(cc.X, cc.Z), Mathf.Min(Mathf.Min(HeightAt(ab.Position.X, ab.Position.Z), HeightAt(ab.End.X, ab.Position.Z)), Mathf.Min(HeightAt(ab.Position.X, ab.End.Z), HeightAt(ab.End.X, ab.End.Z))));
                    if (ab.End.Y < gmin - 0.3f) continue;
                }
                int anim = sc.Anims.Count > 0 ? AnimOf(mi, ins.Node.GetParent()) : -1;
                var ixf = xf;
                if (anim >= 0) ixf = sc.Anims[anim].Node.GlobalTransform.AffineInverse() * xf;   // in the moving part's own frame
                bool any = false;
                for (int s = 0; s < am.GetSurfaceCount(); s++)
                {
                    if (am is ArrayMesh arm && arm.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles) continue;
                    long tm0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    int m = MatOf(mi.GetActiveMaterial(s), mi.GlobalPosition);
                    tMat += System.Diagnostics.Stopwatch.GetTimestamp() - tm0;
                    if (m < 0) continue;
                    int g = GeoOf(am, s); if (g < 0) continue;
                    sc.Insts.Add((g, m, ixf, anim)); sc.Tag.Add((oi, mi.Name, mi.GetInstanceId())); any = true;
                }
                if (!any) continue;
                sc.Meshes++;
                if (!sc.HasBox) { sc.Box = ab; sc.HasBox = true; } else sc.Box = sc.Box.Merge(ab);
            }
        }
        // roads and rails on the ground patch (the map's paths are not part of the selection): their triangles inside it
        if (paths && (sc.HasBox || pathArea != null))
        {
            var area = pathArea ?? WpGroundArea(sc.Box);
            foreach (var pv in _pathVizes)
            foreach (var pmi in PathDrawn(pv.Mesh))   // PathPieces.cs: roads and rails are drawn in pieces
            {
                string pn = pv.Data?.name ?? "";
                if (pmi?.Mesh is not Mesh pm || !GodotObject.IsInstanceValid(pmi) || !pmi.IsVisibleInTree() || !(pn.StartsWith("Road") || pn.StartsWith("Rail"))) continue;
                var pxf = pmi.GlobalTransform; var pb = pxf * pm.GetAabb();
                if (!area.Intersects(new Rect2(pb.Position.X, pb.Position.Z, pb.Size.X, pb.Size.Z))) continue;
                for (int s = 0; s < pm.GetSurfaceCount(); s++)
                {
                    var pmat = pmi.MaterialOverride ?? pmi.GetActiveMaterial(s);
                    if (pmat is not StandardMaterial3D psm || psm.AlbedoTexture == null || psm.ShadingMode == BaseMaterial3D.ShadingModeEnum.Unshaded) continue;   // textured roads / rails only, not the editor's coloured path lines
                    int m = MatOf(pmat, pb.GetCenter()); if (m < 0) continue;
                    sc.Mats[m].Off = true;   // on the ground: pulled in front of it (the page's coarser ground cut through the roads)
                    try
                    {
                        var arr = pm.SurfaceGetArrays(s);
                        var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array(); if (vs == null || vs.Length < 3) continue;
                        var ns = arr[(int)Mesh.ArrayType.Normal].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Normal].AsVector3Array();
                        var uv = arr[(int)Mesh.ArrayType.TexUV].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.TexUV].AsVector2Array();
                        var ix = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Index].AsInt32Array();
                        if (ix == null || ix.Length < 3) ix = Enumerable.Range(0, vs.Length / 3 * 3).ToArray();
                        if (ns != null && ns.Length != vs.Length) ns = null;
                        if (uv != null && uv.Length != vs.Length) uv = null;
                        var map = new int[vs.Length]; Array.Fill(map, -1); var order = new List<int>(); var idx = new List<int>();
                        for (int t = 0; t + 2 < ix.Length; t += 3)
                        {
                            int a = ix[t], b = ix[t + 2], c = ix[t + 1];
                            if ((uint)a >= vs.Length || (uint)b >= vs.Length || (uint)c >= vs.Length) continue;
                            var cen = pxf * ((vs[a] + vs[b] + vs[c]) / 3f);
                            if (!area.HasPoint(new Vector2(cen.X, cen.Z))) continue;
                            foreach (int vv in new[] { a, b, c }) { if (map[vv] < 0) { map[vv] = order.Count; order.Add(vv); } idx.Add(map[vv]); }
                        }
                        if (idx.Count < 3) continue;
                        var g = new WpGeo { P = order.Select(o => vs[o]).ToArray(), N = ns == null ? null : order.Select(o => ns[o]).ToArray(), UV = uv == null ? null : order.Select(o => uv[o]).ToArray(), I = idx.ToArray() };
                        for (int t = 0; t + 2 < g.I.Length; t += 3)
                        {
                            int a = g.I[t], b = g.I[t + 1], c = g.I[t + 2];
                            g.Area += (g.P[b] - g.P[a]).Cross(g.P[c] - g.P[a]).Length() * 0.5f;
                            if (g.UV != null) { var e1 = g.UV[b] - g.UV[a]; var e2 = g.UV[c] - g.UV[a]; g.UvArea += MathF.Abs(e1.X * e2.Y - e1.Y * e2.X) * 0.5f; }
                        }
                        if (cluster > 0f) { g = WpCluster(g, 2.5f); if (g == null) continue; }   // whole map: the roads' fine tessellation merged on 2.5 m
                        // whole map: the page's ground is a coarser grid than the editor's terrain, so every road and rail
                        // point is laid on that grid (a road on the editor's heights cut in and out of the page's ground)
                        if (groundY != null && pn.StartsWith("Road"))
                        {
                            var inv = pxf.AffineInverse();
                            for (int i = 0; i < g.P.Length; i++) { var wp = pxf * g.P[i]; wp.Y = groundY(wp.X, wp.Z) + 0.08f; g.P[i] = inv * wp; }
                        }
                        int gi = sc.Geos.Count; sc.Geos.Add(g);
                        sc.Insts.Add((gi, m, pxf, -1)); sc.Tag.Add((-1, pn, pmi.GetInstanceId())); sc.Tris += g.I.Length / 3; sc.Meshes++;
                    }
                    catch (Exception e) { GD.Print($"[webprefab] path skipped: {e.Message}"); }
                }
            }
        }
        // the Server Spawns layer, when it has been generated (View ▸ Overlays ▸ Server Spawns): every model's lowest
        // level of detail once, and where each one stands
        if (spawns && _spReady && _spInst != null && _spTpls.Count > 0)
        {
            var byTpl = new SortedDictionary<int, List<int>>();
            for (int i = 0; i < _spInst.Length; i++)
            {
                if (_spInst[i].Cat > SpCatLoot || _spInst[i].Tpl < 0 || _spInst[i].Tpl >= _spTpls.Count) continue;
                if (!byTpl.TryGetValue(_spInst[i].Tpl, out var l)) byTpl[_spInst[i].Tpl] = l = new List<int>();
                l.Add(i);
            }
            foreach (var (t, list) in byTpl)
            {
                int c = _spInst[list[0]].Cat;
                var st = new WpSpawn { Cat = c <= SpCatBushes ? 0 : c <= SpCatLogs ? 1 : 2 };
                foreach (var part in _spTpls[t].Lod[2])
                {
                    if (part.Am == null || part.Mats == null || part.Mats.Length == 0 || !GodotObject.IsInstanceValid(part.Am)) continue;
                    for (int s = 0; s < part.Am.GetSurfaceCount(); s++)
                    {
                        if (part.Am.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles) continue;
                        int m = MatOf(part.Mats[Math.Min(s, part.Mats.Length - 1)]); if (m < 0) continue;
                        int g = GeoOf(part.Am, s, true); if (g < 0) continue;
                        st.Parts.Add((g, m, part.Local));
                    }
                }
                foreach (int i in list) st.Inst.Add(_spInst[i].Xf);
                sc.Spawn.Add(st);
            }
        }
        double tf = 1000.0 / System.Diagnostics.Stopwatch.Frequency; long tWalk = swAll.ElapsedMilliseconds;
        if (geoRaw.Count > 0)
        {
            var ids = geoRaw.Keys.ToArray(); var built = new WpGeo[ids.Length];
            Parallel.For(0, ids.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount - 1) }, n =>
            {
                var r = geoRaw[ids[n]];
                try { built[n] = WpBuildGeo(r.vs, r.ns, r.uv, r.ix, geoPlain.Contains(ids[n]) ? 0f : cluster); } catch (Exception e) { GD.Print($"[webprefab] mesh skipped: {e.Message}"); }
            });
            for (int n = 0; n < ids.Length; n++) sc.Geos[ids[n]] = built[n];
            // meshes that came to nothing (every triangle degenerate, or merged away) leave; the rest are renumbered
            if (sc.Geos.Contains(null))
            {
                var map = new int[sc.Geos.Count]; var keep = new List<WpGeo>(sc.Geos.Count);
                for (int i = 0; i < map.Length; i++) { map[i] = sc.Geos[i] == null ? -1 : keep.Count; if (sc.Geos[i] != null) keep.Add(sc.Geos[i]); }
                var insts = new List<(int g, int m, Transform3D xf, int a)>(sc.Insts.Count); var tags = new List<(int owner, string mesh, ulong id)>(sc.Tag.Count);
                for (int i = 0; i < sc.Insts.Count; i++)
                {
                    var it = sc.Insts[i];
                    if (map[it.g] < 0) continue;
                    insts.Add((map[it.g], it.m, it.xf, it.a)); tags.Add(sc.Tag[i]);
                }
                sc.Insts.Clear(); sc.Insts.AddRange(insts); sc.Tag.Clear(); sc.Tag.AddRange(tags);
                foreach (var sk in sc.Skins) sk.G = map[sk.G];
                foreach (var st in sc.Spawn)
                {
                    var keepParts = st.Parts.Where(x => map[x.g] >= 0).Select(x => (map[x.g], x.m, x.local)).ToList();
                    st.Parts.Clear(); st.Parts.AddRange(keepParts);
                }
                sc.Geos.Clear(); sc.Geos.AddRange(keep);
            }
        }
        sc.Tris = 0;
        foreach (var it in sc.Insts) sc.Tris += sc.Geos[it.g].I.Length / 3;
        foreach (var sk in sc.Skins) sc.Tris += sc.Geos[sk.G].I.Length / 3;
        GD.Print($"[webtime] collect: {swAll.ElapsedMilliseconds} ms = walk {tWalk} (find {tFind * tf:F0}, materials {tMat * tf:F0}, read {nRead} surfaces {tRead * tf:F0}) + build {swAll.ElapsedMilliseconds - tWalk}");
        return sc;
    }

    // One surface for the page (any thread): identical corners welded (the importer splits some meshes per triangle),
    // vertices renumbered by first use (the page decodes indices against the high-water mark), Godot's clockwise front faces
    // turned to three.js's counter-clockwise ones, degenerate triangles dropped; whole map: clustered. null = nothing left.
    static WpGeo WpBuildGeo(Vector3[] vs, Vector3[] ns, Vector2[] uv, int[] ix, float cluster)
    {
        if (ix == null || ix.Length < 3) { ix = new int[vs.Length / 3 * 3]; for (int i = 0; i < ix.Length; i++) ix[i] = i; }
        if (ns != null && ns.Length != vs.Length) ns = null;
        if (uv != null && uv.Length != vs.Length) uv = null;
        var weld = new int[vs.Length]; var seen = new Dictionary<(Vector3, Vector3, Vector2), int>(vs.Length);
        for (int i = 0; i < vs.Length; i++)
        {
            var key = (vs[i], ns != null ? ns[i] : Vector3.Zero, uv != null ? uv[i] : Vector2.Zero);
            if (!seen.TryGetValue(key, out int w)) { w = i; seen[key] = i; }
            weld[i] = w;
        }
        var map = new int[vs.Length]; Array.Fill(map, -1); var order = new List<int>(vs.Length); var idx = new List<int>(ix.Length);
        void Use(int vv) { if (map[vv] < 0) { map[vv] = order.Count; order.Add(vv); } idx.Add(map[vv]); }
        for (int t = 0; t + 2 < ix.Length; t += 3)
        {
            if ((uint)ix[t] >= vs.Length || (uint)ix[t + 1] >= vs.Length || (uint)ix[t + 2] >= vs.Length) continue;
            int a = weld[ix[t]], b = weld[ix[t + 2]], c = weld[ix[t + 1]];
            if (a == b || b == c || a == c) continue;
            Use(a); Use(b); Use(c);
        }
        if (idx.Count < 3) return null;
        int V = order.Count;
        var g = new WpGeo { P = new Vector3[V], N = ns == null ? null : new Vector3[V], UV = uv == null ? null : new Vector2[V], I = idx.ToArray() };
        for (int i = 0; i < V; i++) { int o = order[i]; g.P[i] = vs[o]; if (ns != null) g.N[i] = ns[o]; if (uv != null) g.UV[i] = uv[o]; }
        for (int t = 0; t + 2 < g.I.Length; t += 3)
        {
            int a = g.I[t], b = g.I[t + 1], c = g.I[t + 2];
            g.Area += (g.P[b] - g.P[a]).Cross(g.P[c] - g.P[a]).Length() * 0.5f;
            if (g.UV != null) { var e1 = g.UV[b] - g.UV[a]; var e2 = g.UV[c] - g.UV[a]; g.UvArea += MathF.Abs(e1.X * e2.Y - e1.Y * e2.X) * 0.5f; }
        }
        return cluster > 0f ? WpCluster(g, cluster) : g;
    }

    // Whole map: fewer triangles by vertex clustering — corners in the same cell (and facing the same main direction, so
    // box edges and UV seams stay) merged into the first of them, triangles that collapse or repeat dropped.
    static WpGeo WpCluster(WpGeo g, float cell)
    {
        int V = g.P.Length; var rep = new Dictionary<(int, int, int, int), int>(V); var map = new int[V];
        for (int i = 0; i < V; i++)
        {
            var p = g.P[i]; int dir = 0;
            if (g.N != null) { var n = g.N[i]; var a = n.Abs(); dir = a.X >= a.Y && a.X >= a.Z ? (n.X > 0 ? 1 : 2) : a.Y >= a.Z ? (n.Y > 0 ? 3 : 4) : (n.Z > 0 ? 5 : 6); }
            var k = ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell), dir);
            if (!rep.TryGetValue(k, out int r)) { r = i; rep[k] = i; }
            map[i] = r;
        }
        var nid = new int[V]; Array.Fill(nid, -1); var order = new List<int>(); var idx = new List<int>(g.I.Length); var seen = new HashSet<(int, int, int)>();
        for (int t = 0; t + 2 < g.I.Length; t += 3)
        {
            int a = map[g.I[t]], b = map[g.I[t + 1]], c = map[g.I[t + 2]];
            if (a == b || b == c || a == c) continue;
            int lo = Math.Min(a, Math.Min(b, c)), hi = Math.Max(a, Math.Max(b, c));
            if (!seen.Add((lo, a + b + c - lo - hi, hi))) continue;
            foreach (int v in new[] { a, b, c }) { if (nid[v] < 0) { nid[v] = order.Count; order.Add(v); } idx.Add(nid[v]); }
        }
        if (idx.Count < 3) return null;
        var o = new WpGeo { P = order.Select(i => g.P[i]).ToArray(), N = g.N == null ? null : order.Select(i => g.N[i]).ToArray(), UV = g.UV == null ? null : order.Select(i => g.UV[i]).ToArray(), I = idx.ToArray() };
        for (int t = 0; t + 2 < o.I.Length; t += 3)
        {
            int a = o.I[t], b = o.I[t + 1], c = o.I[t + 2];
            o.Area += (o.P[b] - o.P[a]).Cross(o.P[c] - o.P[a]).Length() * 0.5f;
            if (o.UV != null) { var e1 = o.UV[b] - o.UV[a]; var e2 = o.UV[c] - o.UV[a]; o.UvArea += MathF.Abs(e1.X * e2.Y - e1.Y * e2.X) * 0.5f; }
        }
        return o;
    }

    // Logs how long each stage of an export took ("[webtime] …"): a stage is the report text up to its first digit.
    static Action<string> WpStageTimer(Action<string> inner, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); var all = System.Diagnostics.Stopwatch.StartNew(); string stage = "start";
        static string Key(string s) { int i = 0; while (i < s.Length && !char.IsDigit(s[i])) i++; return s.Substring(0, i).Trim(); }
        return s =>
        {
            string k = Key(s);
            if (k != stage) { GD.Print($"[webtime] {what}: {stage} {sw.ElapsedMilliseconds} ms (at {all.ElapsedMilliseconds} ms)"); stage = k; sw.Restart(); }
            inner?.Invoke(s);
        };
    }

    // ---- binary packing ----

    static void WpVu(System.IO.Stream s, uint u) { while (u >= 0x80) { s.WriteByte((byte)(u | 0x80)); u >>= 7; } s.WriteByte((byte)u); }

    static byte[] WpGzip(byte[] raw)
    {
        using var ms = new System.IO.MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, true)) gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    static byte[] WpPackScene(WpScene sc, Vector3 org, float posStep, bool withNormals)
    {
        using var raw = new System.IO.MemoryStream(); var bw = new System.IO.BinaryWriter(raw);
        WpVu(raw, (uint)sc.Geos.Count);
        foreach (var g in sc.Geos)
        {
            int V = g.P.Length, T = g.I.Length / 3;
            Vector3 mn = g.P[0], mx = g.P[0];
            foreach (var p in g.P) { mn = mn.Min(p); mx = mx.Max(p); }
            var ext = mx - mn; float step = MathF.Max(MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z)) / 65535f, posStep);
            Vector2 umn = Vector2.Zero; float ustep = 1f / 4096f;
            if (g.UV != null) { Vector2 a = g.UV[0], b = g.UV[0]; foreach (var u in g.UV) { a = a.Min(u); b = b.Max(u); } umn = a; ustep = MathF.Max(MathF.Max(b.X - a.X, b.Y - a.Y) / 65535f, 1f / 4096f); }
            WpVu(raw, (uint)V); WpVu(raw, (uint)T);
            bool wn = withNormals && g.N != null;
            raw.WriteByte((byte)((g.UV != null ? 1 : 0) | (wn ? 2 : 0) | (g.B != null ? 4 : 0)));
            bw.Write(mn.X); bw.Write(mn.Y); bw.Write(mn.Z); bw.Write(step);
            if (g.UV != null) { bw.Write(umn.X); bw.Write(umn.Y); bw.Write(ustep); }
            bw.Flush();
            // vertices are in first-use order, so neighbours are close: 16-bit wrapped deltas, zig-zag, low / high byte planes
            void Planes(int count, int comps, Func<int, int, int> q)
            {
                var lo = new byte[count * comps]; var hi = new byte[count * comps]; var prev = new int[comps];
                for (int i = 0; i < count; i++)
                    for (int k = 0; k < comps; k++)
                    {
                        int v = q(i, k), d = (short)(v - prev[k]); prev[k] = v; int z = (d << 1) ^ (d >> 31);
                        lo[i * comps + k] = (byte)z; hi[i * comps + k] = (byte)(z >> 8);
                    }
                raw.Write(lo); raw.Write(hi);
            }
            Planes(V, 3, (i, k) => Math.Clamp((int)MathF.Round((g.P[i][k] - mn[k]) / step), 0, 65535));
            if (wn)
            {
                var oct = new byte[V * 2]; var pv = new byte[2];
                for (int i = 0; i < V; i++)
                {
                    var n = g.N[i]; float l1 = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z); if (l1 < 1e-9f) { n = Vector3.Up; l1 = 1f; }
                    float x = n.X / l1, y = n.Y / l1;
                    if (n.Z < 0) { float tx = (1 - MathF.Abs(y)) * (x >= 0 ? 1 : -1), ty = (1 - MathF.Abs(x)) * (y >= 0 ? 1 : -1); x = tx; y = ty; }
                    byte bx = (byte)Math.Clamp((int)MathF.Round((x * 0.5f + 0.5f) * 255f), 0, 255), by = (byte)Math.Clamp((int)MathF.Round((y * 0.5f + 0.5f) * 255f), 0, 255);
                    oct[i] = (byte)(bx - pv[0]); oct[V + i] = (byte)(by - pv[1]); pv[0] = bx; pv[1] = by;   // 8-bit wrapped deltas
                }
                raw.Write(oct);
            }
            if (g.UV != null) Planes(V, 2, (i, k) => Math.Clamp((int)MathF.Round((g.UV[i][k] - umn[k]) / ustep), 0, 65535));
            if (g.B != null) { raw.Write(g.B); raw.Write(g.W); }
            int hw = 0;
            foreach (int v in g.I) { if (v == hw) { raw.WriteByte(0); hw++; } else WpVu(raw, (uint)(hw - v)); }
        }
        WpVu(raw, (uint)sc.Insts.Count);
        foreach (var (g, m, xf, a) in sc.Insts)
        {
            WpVu(raw, (uint)g); WpVu(raw, (uint)m); WpVu(raw, (uint)(a + 1));
            var b = xf.Basis; var o = a >= 0 ? xf.Origin : xf.Origin - org;   // moving parts: relative to their part
            foreach (var c in new[] { b.Column0, b.Column1, b.Column2, o }) { bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); }
            bw.Flush();
        }
        // doors: open time, then every moving part with its sampled transforms
        WpVu(raw, (uint)sc.Doors.Count);
        foreach (float t in sc.Doors) bw.Write(t);
        bw.Flush();
        WpVu(raw, (uint)sc.Anims.Count);
        foreach (var an in sc.Anims)
        {
            WpVu(raw, (uint)(an.Door + 1)); WpVu(raw, (uint)an.Samples.Count);   // 0: a part on the timeline
            foreach (var xf in an.Samples)
            {
                var b = xf.Basis; var o = xf.Origin - org;
                foreach (var c in new[] { b.Column0, b.Column1, b.Column2, o }) { bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); }
            }
            bw.Flush();
        }
        bw.Flush();
        // players: skeleton poses on the timeline (per bone and channel: 16-bit deltas over time, low / high byte planes)
        var rigs = sc.Extra?.Rigs ?? new List<WpRigSrc>();
        WpVu(raw, (uint)rigs.Count);
        foreach (var rg in rigs)
        {
            int S = rg.Root.Count, NB = rg.Bones.Length;
            WpVu(raw, (uint)NB); WpVu(raw, (uint)S);
            for (int b = 0; b < NB; b++) WpVu(raw, (uint)((rg.Parents != null ? rg.Parents[b] : -1) + 1));
            for (int k = 0; k < S; k++)
            {
                raw.WriteByte((byte)(rg.Vis[k] ? 1 : 0));
                var o = rg.Root[k].Origin - org; var q = rg.Root[k].Basis.Orthonormalized().GetRotationQuaternion();
                bw.Write(o.X); bw.Write(o.Y); bw.Write(o.Z); bw.Write(q.X); bw.Write(q.Y); bw.Write(q.Z); bw.Write(q.W); bw.Flush();
            }
            var lo = new byte[S]; var hi = new byte[S];
            for (int b = 0; b < NB; b++)
                for (int c = 0; c < 7; c++)
                {
                    int prev = 0; Quaternion pq = Quaternion.Identity;
                    for (int k = 0; k < S; k++)
                    {
                        var xf = rg.Pose[k][b]; var q = xf.Basis.Orthonormalized().GetRotationQuaternion();
                        if (k > 0 && q.Dot(pq) < 0) q = -q;   // same hemisphere as the last sample: smooth deltas
                        pq = q;
                        float v = c switch { 0 => xf.Origin.X * 5000f, 1 => xf.Origin.Y * 5000f, 2 => xf.Origin.Z * 5000f, 3 => q.X * 32767f, 4 => q.Y * 32767f, 5 => q.Z * 32767f, _ => q.W * 32767f };   // 0.2 mm
                        int iv = Math.Clamp((int)MathF.Round(v), -32767, 32767), d = (short)(iv - prev), z = (d << 1) ^ (d >> 31); prev = iv;
                        lo[k] = (byte)z; hi[k] = (byte)(z >> 8);
                    }
                    raw.Write(lo); raw.Write(hi);
                }
        }
        WpVu(raw, (uint)sc.Skins.Count);
        foreach (var sk in sc.Skins)
        {
            WpVu(raw, (uint)sk.G); WpVu(raw, (uint)sk.M); WpVu(raw, (uint)sk.Rig); WpVu(raw, (uint)sk.Bind.Length);
            for (int k = 0; k < sk.Bind.Length; k++)
            {
                WpVu(raw, (uint)sk.BindBone[k]);
                var b = sk.Bind[k].Basis; var o = sk.Bind[k].Origin;
                foreach (var c in new[] { b.Column0, b.Column1, b.Column2, o }) { bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); }
                bw.Flush();
            }
        }
        bw.Flush();
        // server spawns: per model its parts (geometry, material, place in the model), then every place the model stands
        // (position, rotation as four 16-bit numbers, size)
        WpVu(raw, (uint)sc.Spawn.Count);
        foreach (var st in sc.Spawn)
        {
            raw.WriteByte((byte)st.Cat); WpVu(raw, (uint)st.Parts.Count);
            foreach (var (g, m, local) in st.Parts)
            {
                WpVu(raw, (uint)g); WpVu(raw, (uint)m);
                foreach (var c in new[] { local.Basis.Column0, local.Basis.Column1, local.Basis.Column2, local.Origin }) { bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); }
                bw.Flush();
            }
            WpVu(raw, (uint)st.Inst.Count);
            foreach (var xf in st.Inst)
            {
                var p = xf.Origin - org; var q = xf.Basis.Orthonormalized().GetRotationQuaternion();
                bw.Write(p.X); bw.Write(p.Y); bw.Write(p.Z);
                bw.Write((short)MathF.Round(q.X * 32767f)); bw.Write((short)MathF.Round(q.Y * 32767f)); bw.Write((short)MathF.Round(q.Z * 32767f)); bw.Write((short)MathF.Round(q.W * 32767f));
                bw.Write(xf.Basis.Scale.X);
            }
            bw.Flush();
        }
        return WpGzip(raw.ToArray());
    }

    // The game's own texture at up to 1024 px, whatever the editor's texture size / video memory cap: the editor's texture
    // (or normal map) traced back to its bundle object. Bundle reads on the main thread, decode on workers (WpDecodeSource).
    Dictionary<ulong, (AssetStudio.SerializedFile sf, long id)> WpTexSources()
    {
        var d = new Dictionary<ulong, (AssetStudio.SerializedFile, long)>();
        foreach (var kv in godotTexCache) if (kv.Value != null) d[kv.Value.GetInstanceId()] = kv.Key;
        foreach (var kv in normalTexCache) if (kv.Value != null) d[kv.Value.GetInstanceId()] = kv.Key;
        return d;
    }

    sealed class WpRaw { public byte[] Data; public int W, H, Fmt, Mips, Swz; }

    static WpRaw WpReadSource(Dictionary<ulong, (AssetStudio.SerializedFile sf, long id)> src, Texture2D t)
    {
        if (!src.TryGetValue(t.GetInstanceId(), out var k)) return null;
        try
        {
            if (k.sf.assetsManager.LoadObjectByPathID(k.sf, k.id) is not AssetStudio.Texture2D t2) return null;
            var data = t2.image_data?.GetData();
            if (data == null || data.Length == 0 || t2.m_Width <= 0 || t2.m_Height <= 0 || t2.m_Width > 8192 || t2.m_Height > 8192) return null;
            return new WpRaw { Data = data, W = t2.m_Width, H = t2.m_Height, Fmt = (int)t2.m_TextureFormat, Mips = Math.Max(1, t2.m_MipCount), Swz = t2.m_Swizzle };
        }
        catch { return null; }
    }

    static Image WpDecodeSource(WpRaw r, bool normal, int cap = 1024)
    {
        int w = r.W, h = r.H, mips = r.Mips; var data = r.Data; Image img;
        switch (DdsBuilder.Classify(r.Fmt))
        {
            case DdsBuilder.Kind.Compressed:
                try { DdsBuilder.SkipMipsTo(cap, r.Fmt, ref w, ref h, ref mips, ref data); } catch { }
                var dds = DdsBuilder.BuildCompressed(w, h, 1, r.Fmt, data);
                if (dds == null) return null;
                img = new Image();
                if (DdsLoad(img, dds) != Error.Ok) return null;
                break;
            case DdsBuilder.Kind.Rgba:
                data = (byte[])data.Clone();
                if (r.Fmt == 5) DdsBuilder.SwizzleBgraToRgba(data);
                img = CreateUncompressed(w, h, 4, Image.Format.Rgba8, data, mips);
                break;
            case DdsBuilder.Kind.Rgb:
                img = CreateUncompressed(w, h, 3, Image.Format.Rgb8, data, mips);
                break;
            default: return null;
        }
        if (img == null) return null;
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        img.Convert(Image.Format.Rgba8);
        if (!normal && r.Swz == 1 && r.Fmt == 12) UnpackDxt5nm(img);
        w = img.GetWidth(); h = img.GetHeight(); int m = Math.Max(w, h);
        if (m > cap) { img.Resize(Math.Max(1, w * cap / m), Math.Max(1, h * cap / m), Image.Interpolation.Cubic); w = img.GetWidth(); h = img.GetHeight(); }
        if (normal)
        {
            // Unity's UnpackNormalmapRGorAG: x = R*A, y = G; z rebuilt for three.js (RGB normal maps)
            var d = img.GetData();
            for (int i = 0; i + 3 < d.Length; i += 4)
            {
                float x = d[i] * d[i + 3] / 65025f * 2f - 1f, y = d[i + 1] / 255f * 2f - 1f, z = MathF.Sqrt(MathF.Max(0f, 1f - x * x - y * y));
                d[i] = (byte)Math.Clamp((int)MathF.Round((x * 0.5f + 0.5f) * 255f), 0, 255);
                d[i + 2] = (byte)Math.Clamp((int)MathF.Round((z * 0.5f + 0.5f) * 255f), 0, 255); d[i + 3] = 255;
            }
            var o = Image.CreateFromData(w, h, false, Image.Format.Rgba8, d); img.Dispose(); img = o;
        }
        return img;
    }

    // ---- textures ----

    // The material's detail slot as a tint: a 1×1 detail albedo (the editor's SolidTex) with Mul or Mix blending.
    static WpTint WpDetailTint(StandardMaterial3D sm)
    {
        if (sm.DetailAlbedo is not Texture2D da || da.GetWidth() > 2 || da.GetHeight() > 2) return null;
        if (sm.DetailBlendMode != BaseMaterial3D.BlendModeEnum.Mul && sm.DetailBlendMode != BaseMaterial3D.BlendModeEnum.Mix) return null;
        Color c;
        try { var im = da.GetImage(); if (im == null || im.IsEmpty()) return null; if (im.IsCompressed()) im.Decompress(); c = im.GetPixel(0, 0); }
        catch { return null; }
        return new WpTint { Mask = sm.DetailMask, C = c, Mix = sm.DetailBlendMode == BaseMaterial3D.BlendModeEnum.Mix };
    }

    static readonly float[] WpSrgbLut = Enumerable.Range(0, 256).Select(i => SrgbToLin(i / 255f)).ToArray();
    static byte WpToSrgb(float lin) => (byte)Math.Clamp((int)MathF.Round(LinToSrgb(Math.Clamp(lin, 0f, 1f)) * 255f), 0, 255);

    // Godot's detail blend in linear colour: Mul  albedo = mix(a, a × d, mask × d.a); Mix  albedo = mix(a, d, mask × d.a)
    static Image WpTintImage(Image src, Image mask, WpTint t)
    {
        int w = src.GetWidth(), h = src.GetHeight();
        var px = src.GetData();
        byte[] mp = null;
        if (mask != null)
        {
            var m = (Image)mask.Duplicate();
            if (m.IsCompressed()) m.Decompress();
            m.ClearMipmaps(); m.Convert(Image.Format.Rgba8);
            if (m.GetWidth() != w || m.GetHeight() != h) m.Resize(w, h, Image.Interpolation.Bilinear);
            mp = m.GetData(); m.Dispose();
        }
        float dr = SrgbToLin(t.C.R), dg = SrgbToLin(t.C.G), db = SrgbToLin(t.C.B), da = Math.Clamp(t.C.A, 0f, 1f);
        var o = new byte[px.Length];
        if (t.Cz is { } z && mp != null)   // clothing: each mask channel multiplies by twice its colour
        {
            float[] F(Color c) => new[] { 2f * SrgbToLin(c.R) - 1f, 2f * SrgbToLin(c.G) - 1f, 2f * SrgbToLin(c.B) - 1f };
            float[] zr = F(z.r), zg = F(z.g), zb = F(z.b);
            for (int i = 0; i + 3 < px.Length; i += 4)
            {
                float mr = mp[i] / 255f, mg = mp[i + 1] / 255f, mb = mp[i + 2] / 255f;
                for (int c = 0; c < 3; c++) o[i + c] = WpToSrgb(WpSrgbLut[px[i + c]] * (1f + zr[c] * mr) * (1f + zg[c] * mg) * (1f + zb[c] * mb));
                o[i + 3] = px[i + 3];
            }
            return Image.CreateFromData(w, h, false, Image.Format.Rgba8, o);
        }
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            float k = da * (mp != null ? mp[i] / 255f : 1f);
            float r = WpSrgbLut[px[i]], g = WpSrgbLut[px[i + 1]], b = WpSrgbLut[px[i + 2]];
            float tr = t.Mix ? dr : r * dr, tg = t.Mix ? dg : g * dg, tb = t.Mix ? db : b * db;
            o[i] = WpToSrgb(r + (tr - r) * k); o[i + 1] = WpToSrgb(g + (tg - g) * k); o[i + 2] = WpToSrgb(b + (tb - b) * k); o[i + 3] = px[i + 3];
        }
        return Image.CreateFromData(w, h, false, Image.Format.Rgba8, o);
    }

    // a material with no texture: its colour times the tint (weighted)
    static Color WpTintColor(Color a, WpTint t, float weight)
    {
        float k = Math.Clamp(t.C.A, 0f, 1f) * weight;
        float F(float x, float d) { float l = SrgbToLin(x), dl = SrgbToLin(d); return LinToSrgb(l + ((t.Mix ? dl : l * dl) - l) * k); }
        return new Color(F(a.R, t.C.R), F(a.G, t.C.G), F(a.B, t.C.B), a.A);
    }

    static Image WpTexImage(Texture2D t, bool normal, int cap = 1024)
    {
        Image img = null;
        try { img = t.GetImage(); } catch { }
        if (img == null || img.GetWidth() < 1 || img.GetHeight() < 1) return null;
        var gpu = img; img = (Image)gpu.Duplicate(); gpu.Dispose();
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        img.Convert(Image.Format.Rgba8);
        int w = img.GetWidth(), h = img.GetHeight(), m = Math.Max(w, h);
        if (m > cap) { img.Resize(Math.Max(1, w * cap / m), Math.Max(1, h * cap / m), Image.Interpolation.Cubic); w = img.GetWidth(); h = img.GetHeight(); }
        if (normal)
        {
            // the editor's normal maps are RG (x, y): three.js wants RGB, z rebuilt
            var d = img.GetData();
            for (int k = 0; k + 3 < d.Length; k += 4)
            {
                float x = d[k] / 255f * 2f - 1f, y = d[k + 1] / 255f * 2f - 1f, z = MathF.Sqrt(MathF.Max(0f, 1f - x * x - y * y));
                d[k + 2] = (byte)Math.Clamp((int)MathF.Round((z * 0.5f + 0.5f) * 255f), 0, 255); d[k + 3] = 255;
            }
            var o = Image.CreateFromData(w, h, false, Image.Format.Rgba8, d); img.Dispose(); img = o;
        }
        return img;
    }

    static byte[] WpEncode(Image src, int cap, bool alpha, float q)
    {
        using var img = (Image)src.Duplicate();   // native memory: freed now, not when the GC gets round to it
        int w = img.GetWidth(), h = img.GetHeight(), m = Math.Max(w, h);
        if (m > cap) img.Resize(Math.Max(1, w * cap / m), Math.Max(1, h * cap / m), Image.Interpolation.Lanczos);
        if (!alpha) img.Convert(Image.Format.Rgb8);
        return img.SaveWebpToBuffer(true, q);
    }

    // ---- ground ----

    sealed class WpGround
    {
        public byte[] H; public float HStep, HBase; public int N; public float X0, Z0, Cell;
        public byte[] Cells; public int SW, SH; public float[] Rect; public Image[] Layers; public bool Sea;
        public byte[] W; public float WStep, WBase; public int Wet, Ocean;   // water heights over the patch (dry points under the ground)
    }

    WpGround WpBuildGround(Aabb box, Vector3 org)
    {
        if (_heightRaw == null) return null;
        float half = _heightSize * 0.5f;
        if (box.End.X < -half || box.Position.X > half || box.End.Z < -half || box.Position.Z > half) return null;   // off the map (a demo at sea): no ground patch
        float ext = Mathf.Max(box.Size.X, box.Size.Z), margin = Mathf.Clamp(ext * 0.2f, 25f, 90f);
        float side = Mathf.Min(ext + margin * 2f, _heightSize);
        var c = box.GetCenter();
        float x0 = Mathf.Clamp(c.X - side * 0.5f, -half, half - side), z0 = Mathf.Clamp(c.Z - side * 0.5f, -half, half - side);
        var gr = new WpGround();
        int n = Math.Clamp((int)MathF.Ceiling(side / 1f), 32, 512) + 1; float cell = side / (n - 1);
        var (h, w) = WvSampleGrid(x0, z0, cell, n);
        float lo = float.MaxValue, hi = float.MinValue, wlo = float.MaxValue, whi = float.MinValue;
        foreach (float y in h) { lo = Mathf.Min(lo, y); hi = Mathf.Max(hi, y); }
        (gr.H, gr.HStep, gr.HBase) = WvPack(h, n, lo, Mathf.Max(hi, lo + 1f));
        gr.N = n; gr.X0 = x0 - org.X; gr.Z0 = z0 - org.Z; gr.Cell = cell;
        // water: where the editor has it (lakes, rivers, swamps; the sea only on ocean topology), not everything below 0
        for (int k = 0; k < w.Length; k++)
        {
            float wv = w[k];
            if (float.IsNaN(wv)) continue;
            gr.Wet++; if (wv == 0f && h[k] < 0f) gr.Ocean++;
            wlo = Mathf.Min(wlo, wv); whi = Mathf.Max(whi, wv);
        }
        if (gr.Wet > 0)
        {
            float dry = Mathf.Min(lo, wlo) - 5f;
            for (int k = 0; k < w.Length; k++) if (float.IsNaN(w[k])) w[k] = dry;
            (gr.W, gr.WStep, gr.WBase) = WvPack(w, n, dry, Mathf.Max(whi, dry + 1f));
        }
        // the open sea round the patch only when the patch reaches the ocean (else an inland canyon got a sea all round it)
        gr.Sea = gr.Ocean > 0;
        if (_splat != null && _splatRes >= 2 && _layerAlbedo != null && _layerAlbedoSize != null)
        {
            int sr = _splatRes, plane = sr * sr; float cs = (float)_heightSize / sr;   // float: 6000 / 2048 in ints was 2 m, the splat read from the wrong place
            int c0 = Math.Clamp((int)MathF.Floor((x0 + half) / cs) - 1, 0, sr - 1), c1 = Math.Clamp((int)MathF.Ceiling((x0 + side + half) / cs) + 1, 0, sr - 1);
            int r0 = Math.Clamp((int)MathF.Floor((z0 + half) / cs) - 1, 0, sr - 1), r1 = Math.Clamp((int)MathF.Ceiling((z0 + side + half) / cs) + 1, 0, sr - 1);
            int sw = c1 - c0 + 1, sh = r1 - r0 + 1, A = sw * sh;
            var d = new byte[A * 13];
            var bio = _biomeMap?.data; int br = _biomeRes, bch = Math.Min(4, _biomeChannels);
            var alp = _alphaMap?.data; int ar = _alphaRes;
            for (int r = 0; r < sh; r++)
                for (int col = 0; col < sw; col++)
                {
                    int si = (r0 + r) * sr + (c0 + col), o = r * sw + col;
                    for (int k = 0; k < 4; k++) { d[o * 4 + k] = _splat[k * plane + si]; d[A * 4 + o * 4 + k] = _splat[(k + 4) * plane + si]; }
                    float u = (c0 + col + 0.5f) / sr, vv = (r0 + r + 0.5f) / sr;
                    if (bio != null && br >= 2)
                    {
                        int bi = Math.Clamp((int)(vv * br), 0, br - 1) * br + Math.Clamp((int)(u * br), 0, br - 1);
                        for (int k = 0; k < bch; k++) d[A * 8 + o * 4 + k] = bio[k * br * br + bi];
                    }
                    else d[A * 8 + o * 4 + 1] = 255;
                    d[A * 12 + o] = alp != null && ar >= 2 ? alp[Math.Clamp((int)(vv * ar), 0, ar - 1) * ar + Math.Clamp((int)(u * ar), 0, ar - 1)] : (byte)255;
                }
            gr.Cells = WpGzip(d); gr.SW = sw; gr.SH = sh;
            gr.Rect = new[] { c0 * cs - half - org.X, r0 * cs - half - org.Z, (c1 + 1) * cs - half - org.X, (r1 + 1) * cs - half - org.Z };
            gr.Layers = new Image[8];
            for (int j = 0; j < 8; j++)
            {
                int sz = _layerAlbedoSize[j]; var ld = _layerAlbedo[j];
                if (sz < 2 || ld == null) { gr.Layers = null; break; }
                if (ld.Length > sz * sz * 4) ld = ld[..(sz * sz * 4)];
                var img = Image.CreateFromData(sz, sz, false, Image.Format.Rgba8, ld);
                img.Convert(Image.Format.Rgb8);
                if (sz > 1024) img.Resize(1024, 1024, Image.Interpolation.Cubic);
                gr.Layers[j] = img;
            }
            if (gr.Layers == null) gr.Cells = null;
        }
        return gr;
    }

    // ---- export ----

    /// <summary>Writes the web view of the selection. Returns "saved …" with the sizes, or why not.</summary>
    async Task<string> WpExport(string path, List<Inst> targets, float limitMb, int detail, bool normals, bool ground, System.Threading.CancellationToken ct = default, Action<string> report = null, string title = null, bool doors = false, string sub = null, Aabb? focus = null, bool groundHidden = false, WpExtra extra = null, Func<Vector3, Dictionary<string, object>> metaExtra = null, WvMapData map = null)
    {
        if (_world == null) return "no map";
        if (targets == null || (targets.Count == 0 && map == null)) return "nothing selected";
        if (map == null) report = WpStageTimer(report, "selection");
        extra ??= map?.Extra;   // whole map: the cargo ship, CH47 and Bradley on their paths (WebViewExport.cs)
        if (map?.ExtraTargets != null) { targets = new List<Inst>(targets); targets.AddRange(map.ExtraTargets); }
        long budget = (long)(limitMb * 1048576.0 / 1.335) - 48 * 1024;   // base64 of the binary parts + the page itself
        var tintImgs = new Dictionary<int, Image>(); var tintMasks = new Dictionary<ulong, Image>();
        var imgs = new Dictionary<(ulong, bool), Image>(); var encCache = new Dictionary<((ulong, bool), int), byte[]>(); var layerCache = new Dictionary<int, byte[]>();
        static ParallelOptions Par(System.Threading.CancellationToken c) => new() { CancellationToken = c, MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount - 1) };
        static string DetailName(int l) => new[] { "full", "high", "medium", "low", "lowest" }[l]; Dictionary<ulong, (AssetStudio.SerializedFile sf, long id)> texSrc = null;
        WpScene sc = null; byte[] geo = null; Vector3 org = default; WpGround gr = null; byte[] layerWebp = null;
        List<byte[]> tex = null; int cap = 0, usedDetail = detail;
        string why = "";
        var rawGeo = new Dictionary<(ulong, int), (Vector3[] vs, Vector3[] ns, Vector2[] uv, int[] ix)>();
        var raws = new Dictionary<(ulong, bool), WpRaw>(); var plain = new HashSet<(ulong, bool)>(); int decCap = 0;   // bundle sources, textures without one, the size the pictures were decoded at
        bool orgSet = false;
        try {
        for (int lod = detail; lod < 5; lod++)
        {
            ct.ThrowIfCancellationRequested();
            report?.Invoke($"meshes ({DetailName(lod)} detail)"); await ToSignal(GetTree(), "process_frame");
            sc = WpCollect(targets, lod, normals, doors, extra, ground, map?.Area, map != null, map != null ? WpMapCluster[lod] : 0f, rawGeo, map?.GroundY, map?.Spawns == true);
            if (map != null) { sc.Box = map.Box; sc.HasBox = true; org = Vector3.Zero; }   // the whole map, in game coordinates
            else
            {
                if (sc.Insts.Count == 0) return "nothing to draw in the selection (no meshes loaded for it)";
                // the origin of the first pass stays: the ground patch is built once, and a lower detail drops small props (another box)
                if (!orgSet) { var c = sc.Box.GetCenter(); org = new Vector3(MathF.Round(c.X), MathF.Floor(sc.Box.Position.Y), MathF.Round(c.Z)); orgSet = true; }
            }
            var scc = sc; var orgc = org;
            var swPack = System.Diagnostics.Stopwatch.StartNew();
            int lodc = lod; geo = await Task.Run(() => WpPackScene(scc, orgc, lodc == 0 ? 0.001f : 0.002f, lodc < 3), ct);
            GD.Print($"[webtime] pack: {swPack.ElapsedMilliseconds} ms, {geo.Length / 1024} KB");   // Low / lowest: the page rebuilds the normals
            if (ground && gr == null && map == null)
            {
                report?.Invoke("ground"); await ToSignal(GetTree(), "process_frame");
                gr = WpBuildGround(sc.Box, org);
            }
            long fixedBytes = geo.Length + (gr != null ? gr.H.Length + (gr.Cells?.Length ?? 0) + (gr.W?.Length ?? 0) : 0) + (map?.Bytes ?? 0);
            if (fixedBytes > budget * (lod == 3 ? 0.92 : 0.75) && lod < 4) { why = $"; {DetailName(lod)} detail was {fixedBytes / 1048576.0 * 1.335:0.0} MB of meshes, so less detail"; continue; }
            if (sc.Tris > WpMaxTris && lod < 4) { why = $"; {DetailName(lod)} detail was {sc.Tris / 1e6:0.0} million triangles (too heavy for phones), so less detail"; continue; }
            // the size each texture needs: about 256 texels per metre on the largest surface it covers
            var need = new float[sc.Texs.Count];
            foreach (var (gi, mi, xf, _) in sc.Insts)
            {
                var g = sc.Geos[gi]; var m = sc.Mats[mi];
                float A = g.Area * MathF.Pow(MathF.Abs(xf.Basis.Determinant()), 2f / 3f), U = g.UvArea * MathF.Abs(m.S.X * m.S.Y);
                if (A < 1e-6f) continue;
                float want = U > 1e-9f ? 256f * MathF.Sqrt(A / U) : 1024f;
                if (m.Tex >= 0) need[m.Tex] = MathF.Max(need[m.Tex], want);
                if (m.Nrm >= 0) need[m.Nrm] = MathF.Max(need[m.Nrm], want);
            }
            foreach (var st in sc.Spawn)   // spawned models: seen from a few metres like anything else
                foreach (var (sg, sm, _) in st.Parts)
                {
                    var g = sc.Geos[sg]; var m = sc.Mats[sm];
                    float U = g.UvArea * MathF.Abs(m.S.X * m.S.Y), want = g.Area > 1e-6f && U > 1e-9f ? 256f * MathF.Sqrt(g.Area / U) : 512f;
                    if (m.Tex >= 0) need[m.Tex] = MathF.Max(need[m.Tex], want);
                    if (m.Nrm >= 0) need[m.Nrm] = MathF.Max(need[m.Nrm], want);
                }
            foreach (var sk in sc.Skins)   // players (demo pages): their textures are only on skinned meshes
            {
                var g = sc.Geos[sk.G]; var m = sc.Mats[sk.M];
                float U = g.UvArea * MathF.Abs(m.S.X * m.S.Y), want = g.Area > 1e-6f && U > 1e-9f ? 256f * MathF.Sqrt(g.Area / U) : 1024f;
                if (m.Tex >= 0) need[m.Tex] = MathF.Max(need[m.Tex], want);
                if (m.Nrm >= 0) need[m.Nrm] = MathF.Max(need[m.Nrm], want);
            }
            // tinted pictures are kept by texture number, and the numbers are this detail level's own
            foreach (var im in tintImgs.Values) im?.Dispose();
            tintImgs.Clear();
            // the game's own textures: their bundle data is read here (this thread), nothing is decoded yet
            texSrc ??= WpTexSources();
            var keys = sc.Texs.Select(tt => (tt.t.GetInstanceId(), tt.normal)).ToList();
            var srcSize = new int[sc.Texs.Count];
            long tick = System.Diagnostics.Stopwatch.Frequency / 10, yieldAt = System.Diagnostics.Stopwatch.GetTimestamp() + tick;
            for (int i = 0; i < sc.Texs.Count; i++)
            {
                var k = keys[i]; var t = sc.Texs[i].t;
                if (!raws.ContainsKey(k) && !plain.Contains(k)) { var raw = WpReadSource(texSrc, t); if (raw != null) raws[k] = raw; else plain.Add(k); }
                srcSize[i] = Math.Min(1024, raws.TryGetValue(k, out var rw) ? Math.Max(rw.W, rw.H) : Math.Max(t.GetWidth(), t.GetHeight()));
                if (System.Diagnostics.Stopwatch.GetTimestamp() < yieldAt) continue;
                ct.ThrowIfCancellationRequested(); report?.Invoke($"reading textures {i * 100 / sc.Texs.Count} %"); await ToSignal(GetTree(), "process_frame");
                yieldAt = System.Diagnostics.Stopwatch.GetTimestamp() + tick;
            }
            var alphaTex = new HashSet<int>(sc.Mats.Where(m => m.Alpha != 0 && m.Tex >= 0).Select(m => m.Tex));
            int SizeFor(int i, int cp)
            {
                int s0 = srcSize[i]; if (s0 <= 0) return 0;
                int lim = sc.Texs[i].normal ? Math.Max(16, cp / 2) : cp, n = 16;
                while (n < need[i] && n < 1024) n <<= 1;
                return Math.Min(s0, Math.Min(lim, n));
            }
            var layers = gr?.Layers;
            long rest = budget - fixedBytes;
            // Which size limit to try first. Every texture used to be decoded at 1024 px and encoded at 1024, 512, 256… until
            // the page fitted; on a whole map that was 15 of the export's 30 seconds for sizes that were thrown away. A guess
            // of the encoded size (about 0.2 bytes a pixel, 0.3 with alpha) skips the limits that are far too big; when the
            // guess turns out too careful, the next size up is tried as well (below), so the result is what it was before.
            double Est(int cp)
            {
                int ls0 = Math.Clamp(cp, 128, 512); double b = layers != null ? 8.0 * ls0 * ls0 * 0.2 : 0;
                for (int i = 0; i < srcSize.Length; i++) { int s = SizeFor(i, cp); b += (double)s * s * (alphaTex.Contains(i) ? 0.3 : 0.2); }
                return b;
            }
            int start = WpTexCaps[^1];
            foreach (int cp in WpTexCaps) if (Est(cp) <= rest * 2.2) { start = cp; break; }
            List<(Image img, (ulong, bool) key, bool normal, bool alpha)> srcs = null;
            async Task Decode(int dc)
            {
                if (dc > decCap)
                {
                    foreach (var im in imgs.Values) im?.Dispose();
                    foreach (var im in tintImgs.Values) im?.Dispose();
                    imgs.Clear(); tintImgs.Clear(); decCap = dc;
                }
                int dcc = decCap;
                var todo = keys.Distinct().Where(k => !imgs.ContainsKey(k)).ToList();
                var fromBundle = todo.Where(raws.ContainsKey).ToList();
                if (fromBundle.Count > 0)
                {
                    report?.Invoke($"decoding {fromBundle.Count} textures");
                    var dec = await Task.Run(() => { var o = new Image[fromBundle.Count]; Parallel.For(0, fromBundle.Count, Par(ct), j => { try { o[j] = WpDecodeSource(raws[fromBundle[j]], fromBundle[j].Item2, dcc); } catch { } }); return o; }, ct);
                    for (int j = 0; j < fromBundle.Count; j++) imgs[fromBundle[j]] = dec[j];
                }
                long ya = System.Diagnostics.Stopwatch.GetTimestamp() + tick;
                foreach (var k in todo)
                {
                    if (imgs.TryGetValue(k, out var have) && have != null) continue;
                    imgs[k] = WpTexImage(sc.Texs[keys.IndexOf(k)].t, k.Item2, dcc);   // not from a bundle (or it did not decode): the editor's copy
                    if (System.Diagnostics.Stopwatch.GetTimestamp() < ya) continue;
                    ct.ThrowIfCancellationRequested(); await ToSignal(GetTree(), "process_frame"); ya = System.Diagnostics.Stopwatch.GetTimestamp() + tick;
                }
                srcs = sc.Texs.Select((tt, i) => (img: imgs[keys[i]], key: keys[i], normal: tt.normal, alpha: alphaTex.Contains(i))).ToList();
                // detail-slot tints (gravel): a tinted copy of the albedo, keyed apart so it is encoded on its own
                foreach (var (ti, tint) in sc.TexTint)
                {
                    if (ti >= srcs.Count || srcs[ti].img == null) continue;
                    Image mask = null;
                    if (tint.Mask != null)
                    {
                        ulong mk = tint.Mask.GetInstanceId();
                        if (!tintMasks.TryGetValue(mk, out mask))
                        {
                            var mr = WpReadSource(texSrc, tint.Mask);
                            mask = (mr != null ? WpDecodeSource(mr, false) : null) ?? WpTexImage(tint.Mask, false);
                            tintMasks[mk] = mask;
                        }
                    }
                    ulong tk = srcs[ti].key.Item1 ^ (0xA5A5UL << 48) ^ ((ulong)(uint)ti << 24);
                    if (!tintImgs.TryGetValue(ti, out var timg)) tintImgs[ti] = timg = WpTintImage(srcs[ti].img, mask, tint);
                    srcs[ti] = (timg, (tk, false), false, srcs[ti].alpha);
                }
                _wpLastTints = sc.TexTint.Count;
            }
            async Task<(List<byte[]> enc, byte[] lay, long total)> TryCap(int cp)
            {
                ct.ThrowIfCancellationRequested();
                report?.Invoke($"textures at up to {cp} px");
                var list = srcs;
                var sizes = Enumerable.Range(0, list.Count).Select(i => SizeFor(i, cp)).ToArray();
                var enc = await Task.Run(() =>
                {
                    var e = new byte[list.Count][];
                    Parallel.For(0, list.Count, Par(ct), i =>
                    {
                        var s = list[i]; if (s.img == null || sizes[i] == 0) { e[i] = Array.Empty<byte>(); return; }
                        var k = (s.key, sizes[i]);
                        lock (encCache) if (encCache.TryGetValue(k, out var hit)) { e[i] = hit; return; }
                        var b = WpEncode(s.img, sizes[i], s.alpha, s.normal ? 0.85f : sizes[i] >= 256 ? 0.78f : 0.85f);
                        lock (encCache) encCache[k] = b; e[i] = b;
                    });
                    return e.ToList();
                }, ct);
                int ls = Math.Clamp(cp, 128, 512);
                if (layers != null && !layerCache.ContainsKey(ls))
                    layerCache[ls] = await Task.Run(() => { using var ms = new System.IO.MemoryStream(); foreach (var li in layers) ms.Write(WpEncode(li, ls, false, 0.8f)); return ms.ToArray(); }, ct);
                byte[] lay = layers != null ? layerCache[ls] : null;
                return (enc, lay, enc.Sum(x => (long)x.Length) + (lay?.Length ?? 0));
            }
            await Decode(start);
            // the largest size limit that fits what is left
            List<byte[]> best = null; int bestCap = 0; byte[] bestLayers = null; long bestTotal = 0;
            foreach (int cp in WpTexCaps)
            {
                if (cp > start) continue;
                var r = await TryCap(cp);
                if (r.total <= rest || cp == WpTexCaps[^1]) { best = r.enc; bestCap = cp; bestLayers = r.lay; bestTotal = r.total; break; }
            }
            while (bestCap == start && start < WpTexCaps[0] && bestTotal * 3 <= rest)   // room for the next size up after all
            {
                start *= 2;
                await Decode(start);
                var r = await TryCap(start);
                if (r.total > rest) break;
                best = r.enc; bestCap = start; bestLayers = r.lay; bestTotal = r.total;
            }
            tex = best; cap = bestCap; layerWebp = bestLayers; usedDetail = lod;
            // sharp textures matter more than small props: less mesh detail rather than textures under 256 px; the HLOD stand-ins
            // (lowest) only when Low does not fit at all
            bool fits = fixedBytes + bestTotal <= budget;
            if ((fits && bestCap >= (lod >= 3 ? 64 : 256)) || lod == 4) break;
            why = $"; at {DetailName(lod)} detail the textures were only {bestCap} px, so less detail";
        }
        }
        catch
        {
            // cancelled or failed half way: the decoded pictures (hundreds of MB) go now, not when the collector gets to them
            foreach (var im in imgs.Values) im?.Dispose();
            foreach (var im in tintImgs.Values) im?.Dispose();
            foreach (var im in tintMasks.Values) im?.Dispose();
            if (gr?.Layers != null) foreach (var li in gr.Layers) li?.Dispose();
            imgs.Clear(); tintImgs.Clear(); tintMasks.Clear();
            throw;
        }
        foreach (var im in imgs.Values) im?.Dispose();
        foreach (var im in tintImgs.Values) im?.Dispose();
        foreach (var im in tintMasks.Values) im?.Dispose();
        tintImgs.Clear(); tintMasks.Clear();
        if (gr?.Layers != null) foreach (var li in gr.Layers) li?.Dispose();
        imgs.Clear(); encCache.Clear(); layerCache.Clear(); rawGeo.Clear(); raws.Clear();
        ct.ThrowIfCancellationRequested();
        // texture blob: the materials' textures, then the 8 ground layers
        using var tb = new System.IO.MemoryStream();
        var texMeta = new List<object>();
        for (int i = 0; i < tex.Count; i++) { texMeta.Add(new object[] { (int)tb.Position, tex[i].Length, sc.Texs[i].normal ? 1 : 0 }); tb.Write(tex[i]); }
        int[] layIdx = null;
        if (gr?.Cells != null && layerWebp != null)
        {
            // re-split the concatenated layers (each WebP is a RIFF: length at bytes 4..7)
            layIdx = new int[8]; int p = 0;
            for (int j = 0; j < 8; j++)
            {
                int len = BitConverter.ToInt32(layerWebp, p + 4) + 8;
                layIdx[j] = texMeta.Count; texMeta.Add(new object[] { (int)tb.Position, len, 0 }); tb.Write(layerWebp, p, len); p += len;
            }
        }
        int mapTi = -1;
        if (map != null) { mapTi = texMeta.Count; texMeta.Add(new object[] { (int)tb.Position, map.Tex.Length, 0 }); tb.Write(map.Tex); }
        var box = sc.Box; float rad = Mathf.Max(box.Size.Length() * 0.5f, 4f);
        object[] markerLabels = null;
        if (map == null)
        {
            List<object[]> labels = null; var seen = new HashSet<ulong>();
            float labelRadius = MathF.Round(Mathf.Clamp(box.Size.Length() * 0.5f, 40f, 300f));
            foreach (var ins in targets)
            {
                if (!InstAlive(ins) || ins.Node == null || !IsMonumentMarker(WpPath(ins))) continue;
                if (!seen.Add(ins.Node.GetInstanceId())) continue;
                string mn = RtStrip(MarkerName(ins)).Trim();
                if (mn.Length == 0) continue;
                var p = ins.Node.GlobalPosition;
                (labels ??= new List<object[]>()).Add(new object[] { mn, MathF.Round(p.X, 1), MathF.Round(p.Y, 1), MathF.Round(p.Z, 1), labelRadius, 2 });
            }
            markerLabels = labels?.ToArray();
        }
        var mats = sc.Mats.Select(m => new object[]
        {
            m.Tex, m.Nrm, R3(m.Col.R), R3(m.Col.G), R3(m.Col.B), R3(m.Col.A), m.Alpha, R3(m.Cut), m.Side, R3(m.Rough), R3(m.NScale),
            R3(m.S.X), R3(m.S.Y), R3(m.O.X), R3(m.O.Y), R3(m.Emit.R), R3(m.Emit.G), R3(m.Emit.B), R3(m.EmitE), m.Off ? 1 : 0,
        }).ToArray();
        static float R3(float v) => MathF.Round(v, 4);
        string name = title ?? WpName(targets);
        var meta = new Dictionary<string, object>
        {
            ["name"] = name,
            ["sub"] = (sub != null ? sub + " · " : "") + (string.IsNullOrEmpty(MapFile) ? "" : System.IO.Path.GetFileNameWithoutExtension(MapFile) + " · ") + $"{MathF.Round(box.Size.X)} × {MathF.Round(box.Size.Z)} m",
            ["o"] = new[] { org.X, org.Y, org.Z },
            ["box"] = new[] { R3(box.Position.X - org.X), R3(box.Position.Y - org.Y), R3(box.Position.Z - org.Z), R3(box.End.X - org.X), R3(box.End.Y - org.Y), R3(box.End.Z - org.Z) },
            ["r"] = R3(rad), ["tex"] = texMeta, ["mat"] = mats,
            ["focus"] = focus is Aabb fb ? new[] { R3(fb.Position.X - org.X), R3(fb.Position.Y - org.Y), R3(fb.Position.Z - org.Z), R3(fb.End.X - org.X), R3(fb.End.Y - org.Y), R3(fb.End.Z - org.Z) } : null,
            ["g0"] = groundHidden,
            ["sea"] = gr != null ? gr.Sea : box.Position.Y < 4f,   // the sea plane, round the model (also off the map)
        };
        if (markerLabels != null) meta["mon"] = markerLabels;
        if (map != null) { var mm = new Dictionary<string, object>(map.Meta) { ["ti"] = mapTi }; meta["map"] = mm; meta["sea"] = true; meta["sub"] = map.Sub; }
        if (map?.Sim != null && map.Sim.Count > 0) meta["sim"] = map.Sim;
        if (gr != null)
        {
            var g = new Dictionary<string, object> { ["n"] = gr.N, ["x0"] = R3(gr.X0), ["z0"] = R3(gr.Z0), ["c"] = R3(gr.Cell), ["h"] = new[] { gr.HBase, gr.HStep }, ["sea"] = gr.Sea };
            if (gr.W != null) { g["w"] = new[] { gr.WBase, gr.WStep }; g["wet"] = true; }
            if (layIdx != null)
            {
                g["sw"] = gr.SW; g["sh"] = gr.SH; g["rect"] = gr.Rect.Select(R3).ToArray(); g["lay"] = layIdx;
                g["til"] = LayerTiling; g["mix"] = LayerUvMix; g["jun"] = _biomeChannels >= 5;
                var tints = new List<float[]>();
                for (int l = 0; l < 8; l++) for (int bb = 0; bb < 5; bb++) tints.Add(new[] { R3(TintLin(BiomeTint[l][bb][0])), R3(TintLin(BiomeTint[l][bb][1])), R3(TintLin(BiomeTint[l][bb][2])) });
                g["tint"] = tints;
            }
            meta["g"] = g;
        }
        if (metaExtra != null) foreach (var kv in metaExtra(org)) meta[kv.Key] = kv.Value;   // WebDemoExport.cs: timeline, players, shots
        string json = System.Text.Json.JsonSerializer.Serialize(meta).Replace("</", "<\\/");
        var texBytes = tb.ToArray();
        string html = WpHtml.Replace("%TITLE%", System.Net.WebUtility.HtmlEncode(name + " – 3D view"))
            .Replace("%META%", json)
            .Replace("%GEO%", Convert.ToBase64String(geo)).Replace("%TEX%", Convert.ToBase64String(texBytes))
            .Replace("%HEIGHTS%", map != null ? Convert.ToBase64String(map.H) : gr != null ? Convert.ToBase64String(gr.H) : "").Replace("%WATER%", map?.W != null ? Convert.ToBase64String(map.W) : gr?.W != null ? Convert.ToBase64String(gr.W) : "").Replace("%CELLS%", gr?.Cells != null && layIdx != null ? Convert.ToBase64String(gr.Cells) : "");
        await System.IO.File.WriteAllTextAsync(path, html, new System.Text.UTF8Encoding(false), ct);
        long bytes = new System.IO.FileInfo(path).Length;
        report?.Invoke("done");
        string over = bytes > limitMb * 1048576.0 ? $" (over the {limitMb:0.#} MB limit even at the smallest textures and the lowest detail)" : "";
        return $"saved {System.IO.Path.GetFileName(path)}: {bytes / 1048576.0:0.00} MB{over} (meshes {geo.Length / 1024} KB: {sc.Geos.Count:N0} meshes placed {sc.Insts.Count:N0} times, {sc.Tris:N0} triangles, {DetailName(usedDetail)} detail{why}; textures {texBytes.Length / 1024} KB: {sc.Texs.Count} at up to {cap} px; {sc.Mats.Count} materials{(gr != null ? $"; ground {(gr.H.Length + (gr.Cells?.Length ?? 0)) / 1024} KB" : "")}{(map != null ? $"; ground {map.Bytes / 1024} KB, {map.Labels} names" : "")}{(map?.Sim != null && map.Sim.Count > 0 ? $"; {map.Sim.Count} moving on paths" : "")}{(sc.Spawn.Count > 0 ? $"; {sc.Spawn.Sum(x => x.Inst.Count):N0} server spawns of {sc.Spawn.Count} models" : "")})";
    }
}
