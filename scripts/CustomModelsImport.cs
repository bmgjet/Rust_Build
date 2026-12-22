using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Import side of the 3D models (CustomModels.cs): readers for every format, normalising to one GLB, the import dialog.
//   glTF / GLB      Godot's GLTFDocument (meshes, materials, textures, node tree)
//   FBX             Godot's FBXDocument (ufbx: units → metres, axes → Y up)
//   OBJ + MTL       own reader: v / vt / vn / f (any polygon, negative indices), usemtl → one surface per material;
//                   MTL Kd, d / Tr, map_Kd, map_d, map_Bump / bump / norm, map_Ke / Ke
//   STL             own reader: binary and ASCII (usually millimetres and Z up: choose Scale 0.001 and Z up)
//   PLY             own reader: ASCII and binary little / big endian; positions, normals, colours, UVs, polygon faces
//   anything else   Blender, when it is installed (.blend, .dae, .usd / .usda / .usdc / .usdz, .abc, .x3d / .wrl, .3ds,
//                   .ply / .stl / .obj too): it is run in the background to convert the file to GLB, then read as glTF.
// The options turn the model into what the map gets: Scale, Z up → Y up, pivot at the bottom centre (sits on the ground
// where it is placed), textures no bigger than Max texture size, stored as PNG (lossless, every glTF loader) or WebP
// (smaller; needs EXT_texture_webp).
public partial class Main
{
    sealed class CmOpts { public float Scale = 1f; public bool ZUp; public bool BottomPivot = true; public int MaxTex = 2048; public string Format = "PNG"; public float LossyQuality = 0.85f; }

    static readonly string[] CmNative = { ".glb", ".gltf", ".fbx", ".obj", ".stl", ".ply" };
    static readonly string[] CmViaBlender = { ".blend", ".dae", ".usd", ".usda", ".usdc", ".usdz", ".abc", ".x3d", ".wrl", ".3ds", ".dxf" };

    // Synchronous import of a file Godot or the editor reads itself (Blender formats go through CmImportAsync).
    CmModel CmImportFile(string file, CmOpts o, out string err)
    {
        err = null;
        try
        {
            string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            if (CmRawFormats.Contains(ext))
            {
                var p = CmRawPipeline(file, o, null);
                if (_cmModels.TryGetValue(p.Id, out var have)) return have;
                var b = new CmBuilder(p.Raw.Surfs, p.Raw.Name, CmMaterialMaker(p.Raw));
                while (b.Step()) { }
                var made = CmAdd(p.Glb, b.Root, p.Raw.Name, System.IO.Path.GetFileName(file), true, p.Id);
                made.Deflated = p.Deflated; made.Crc = p.Crc;
                return made;
            }
            Node3D scene = ext switch
            {
                ".glb" or ".gltf" => CmLoadGltf(file, false),
                ".fbx" => CmLoadGltf(file, true),
                _ => throw new Exception($"{ext} files need Blender to convert them"),
            };
            if (scene == null) throw new Exception("the file could not be read");
            var glb = CmNormalise(scene, o);
            return CmRegister(glb, System.IO.Path.GetFileNameWithoutExtension(file), System.IO.Path.GetFileName(file), true);
        }
        catch (Exception ex) { err = ex.Message; GD.Print($"[models] import {file}: {ex.Message}"); return null; }
    }

    static Node3D CmLoadGltf(string file, bool fbx)
    {
        GltfDocument doc = fbx ? new FbxDocument() : new GltfDocument();
        GltfState st = fbx ? new FbxState() : new GltfState();
        var e = doc.AppendFromFile(file, st);
        if (e != Error.Ok) throw new Exception($"{(fbx ? "FBX" : "glTF")} reader: {e}");
        return doc.GenerateScene(st) as Node3D;
    }

    // Scale / up axis / pivot, cap textures, then one GLB. The scene is put in the tree for the export and freed after.
    byte[] CmNormalise(Node3D scene, CmOpts o)
    {
        var root = new Node3D { Name = "Model" };
        var holder = new Node3D { Name = "Import" };
        root.AddChild(holder); holder.AddChild(scene);
        var b = Basis.Identity.Scaled(Vector3.One * Mathf.Max(o.Scale, 1e-5f));
        if (o.ZUp) b = new Basis(Vector3.Right, -Mathf.Pi / 2f) * b;   // Z up (Blender, CAD, 3D printing) → Y up
        holder.Transform = new Transform3D(b, Vector3.Zero);
        var box = CmBounds(root, out int tris);
        if (tris == 0) { root.Free(); throw new Exception("the file has no meshes"); }
        if (o.BottomPivot) holder.Position = -new Vector3(box.GetCenter().X, box.Position.Y, box.GetCenter().Z);
        foreach (var m in CmMaterials(root))
            foreach (var p in CmTexParams)
            {
                if (p == BaseMaterial3D.TextureParam.Max || m.GetTexture(p) is not Texture2D t) continue;
                var img = t.GetImage();
                if (img == null) continue;
                img = (Image)img.Duplicate();
                if (img.IsCompressed()) img.Decompress();
                int w = img.GetWidth(), h = img.GetHeight(), mx = Math.Max(w, h);
                if (o.MaxTex > 0 && mx > o.MaxTex) img.Resize(Math.Max(1, w * o.MaxTex / mx), Math.Max(1, h * o.MaxTex / mx), Image.Interpolation.Lanczos);
                img.ClearMipmaps();
                m.SetTexture(p, ImageTexture.CreateFromImage(img));
            }
        AddChild(root);   // GLTFDocument export reads global transforms
        try
        {
            var doc = new GltfDocument { ImageFormat = o.Format, LossyQuality = 0.85f };
            var st = new GltfState();
            var e = doc.AppendFromScene(root, st);
            if (e != Error.Ok) throw new Exception("glTF export: " + e);
            var glb = doc.GenerateBuffer(st);
            if (glb == null || glb.Length < 20) throw new Exception("glTF export produced nothing");
            return glb;
        }
        finally { RemoveChild(root); root.QueueFree(); }
    }

    static float Pf(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ Blender (other formats)
    static string CmFindBlender()
    {
        var env = System.Environment.GetEnvironmentVariable("BLENDER");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        foreach (var pf in new[] { System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86) })
        {
            var root = System.IO.Path.Combine(pf ?? "", "Blender Foundation");
            if (!Directory.Exists(root)) continue;
            var exe = Directory.GetDirectories(root).OrderByDescending(x => x).Select(x => System.IO.Path.Combine(x, "blender.exe")).FirstOrDefault(File.Exists);
            if (exe != null) return exe;
        }
        var steam = @"C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe";
        if (File.Exists(steam)) return steam;
        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try { var p = System.IO.Path.Combine(dir.Trim(), OS.GetName() == "Windows" ? "blender.exe" : "blender"); if (File.Exists(p)) return p; } catch { }
        }
        foreach (var p in new[] { "/usr/bin/blender", "/usr/local/bin/blender", "/snap/bin/blender", "/Applications/Blender.app/Contents/MacOS/Blender" }) if (File.Exists(p)) return p;
        return null;
    }

    // Blender in the background: open / import the file, export GLB. Runs on a worker thread.
    static string CmBlenderToGlb(string blender, string file, string outGlb, System.Threading.CancellationToken ct = default)
    {
        string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
        // as Python string literals: forward slashes (no escapes to worry about), apostrophes escaped
        string f = file.Replace("\\", "/").Replace("'", "\\'"), o = outGlb.Replace("\\", "/").Replace("'", "\\'");
        string imp = ext switch
        {
            ".dae" => $"bpy.ops.wm.collada_import(filepath='{f}')",
            ".usd" or ".usda" or ".usdc" or ".usdz" => $"bpy.ops.wm.usd_import(filepath='{f}')",
            ".abc" => $"bpy.ops.wm.alembic_import(filepath='{f}')",
            ".x3d" or ".wrl" => $"bpy.ops.import_scene.x3d(filepath='{f}')",
            ".3ds" => $"bpy.ops.import_scene.max3ds(filepath='{f}')",
            ".dxf" => $"bpy.ops.import_scene.dxf(filepath='{f}')",
            ".obj" => $"bpy.ops.wm.obj_import(filepath='{f}')",
            ".stl" => $"bpy.ops.wm.stl_import(filepath='{f}')",
            ".ply" => $"bpy.ops.wm.ply_import(filepath='{f}')",
            ".fbx" => $"bpy.ops.import_scene.fbx(filepath='{f}')",
            _ => "",
        };
        string py = "import bpy\n" + (ext == ".blend" ? "" : "bpy.ops.wm.read_factory_settings(use_empty=True)\n" + imp + "\n")
            + $"bpy.ops.export_scene.gltf(filepath='{o}', export_format='GLB', export_apply=True, export_yup=True)\n";
        var script = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_blender_" + Guid.NewGuid().ToString("N") + ".py");
        File.WriteAllText(script, py);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(blender) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-b");
            if (ext == ".blend") psi.ArgumentList.Add(file);
            psi.ArgumentList.Add("--python"); psi.ArgumentList.Add(script);
            using var pr = System.Diagnostics.Process.Start(psi);
            var outT = pr.StandardOutput.ReadToEndAsync(); var errT = pr.StandardError.ReadToEndAsync();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!pr.WaitForExit(200))
            {
                if (ct.IsCancellationRequested) { try { pr.Kill(true); } catch (Exception) { } ct.ThrowIfCancellationRequested(); }
                if (sw.ElapsedMilliseconds > 300000) { try { pr.Kill(true); } catch (Exception) { } return "Blender took more than 5 minutes"; }
            }
            if (!File.Exists(outGlb)) { var log = (outT.Result + errT.Result).Split('\n').Where(l => l.Contains("Error") || l.Contains("error")).Take(3); return "Blender could not convert it: " + string.Join(" ", log); }
            return null;
        }
        finally { try { File.Delete(script); } catch { } }
    }

    // Any file, with the progress window. done(model, error) runs on the main thread; nothing is called when it is cancelled.
    async void CmImportAsync(string file, CmOpts o, Action<CmModel, string> done)
    {
        if (_cmjJob != null) { Notify("Another model is still being processed. Wait for it or cancel it first.", LogWarn); return; }
        string ext = System.IO.Path.GetExtension(file).ToLowerInvariant(), shortName = System.IO.Path.GetFileName(file);
        bool big = false; try { big = new FileInfo(file).Length > 64L << 20; } catch (Exception) { }
        var job = CmJobBegin("Importing " + shortName);
        CmModel made = null; string error = null; bool cancelled = false;
        try
        {
            made = CmRawFormats.Contains(ext) ? await CmImportRaw(file, o, job) : await CmImportEngine(file, ext, o, job);
        }
        catch (Exception ex)
        {
            cancelled = job.Cts.IsCancellationRequested;
            if (!cancelled) { error = ex is OutOfMemoryException ? "there is not enough memory for a model this big" : (ex as AggregateException)?.InnerException?.Message ?? ex.Message; GD.Print($"[models] import {file}: {ex}"); }
        }
        CmJobEnd(job, big);
        if (cancelled) { Notify($"Cancelled the import of {shortName}.", LogInfo); return; }
        done(made, error);
    }

    async Task<CmModel> CmImportRaw(string file, CmOpts o, CmJob job) => await CmFinishPrepared(await Task.Run(() => CmRawPipeline(file, o, job)), file, job);

    // Main thread: the arrays go to the renderer a few surfaces per frame.
    async Task<CmModel> CmFinishPrepared(CmPrepared p, string file, CmJob job)
    {
        if (_cmModels.TryGetValue(p.Id, out var have)) return have;
        job.Report(0.96f, "Sending the model to the graphics card");
        var b = new CmBuilder(p.Raw.Surfs, p.Raw.Name, CmMaterialMaker(p.Raw));
        try
        {
            ulong t = Time.GetTicksMsec();
            while (b.Step())
            {
                job.Report(0.96f + 0.03f * b.Done);
                if (Time.GetTicksMsec() - t < 12) continue;
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                t = Time.GetTicksMsec();
            }
            job.Report(0.99f, "Saving to the library");
        }
        catch { b.Root.Free(); throw; }   // cancelled: the meshes already on the graphics card are released
        var m = CmAdd(p.Glb, b.Root, p.Raw.Name, System.IO.Path.GetFileName(file), true, p.Id);
        m.Deflated = p.Deflated; m.Crc = p.Crc;
        return m;
    }

    // Deletes a temporary file; when a reader that was left behind (Cancel) still has it open, tries again for a few minutes.
    static void CmDeleteLater(string file)
    {
        try { File.Delete(file); return; } catch (Exception) { }
        Task.Run(async () =>
        {
            for (int i = 0; i < 90 && File.Exists(file); i++)
            {
                await Task.Delay(2000);
                try { File.Delete(file); } catch (Exception) { }
            }
        });
    }

    // glTF, FBX and what Blender converts: the engine's reader parses the file (it cannot report progress or stop half way, so
    // Cancel leaves it behind), then the parsed meshes take the same worker-thread path as OBJ. Skinned models and models made of
    // millions of triangles of repeated parts stay on the engine's exporter, whose last step has to run on the main thread.
    async Task<CmModel> CmImportEngine(string file, string ext, CmOpts o, CmJob job)
    {
        string load = file, tmp = null; bool fbx = ext == ".fbx";
        string name = System.IO.Path.GetFileNameWithoutExtension(file);
        try
        {
            job.Indeterminate = true;
            if (!CmNative.Contains(ext))
            {
                var blender = CmFindBlender() ?? throw new Exception($"{ext} files are converted with Blender, which was not found. Install Blender (blender.org), or export the model from your 3D program as glTF / GLB, FBX or OBJ.");
                tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_import_" + Guid.NewGuid().ToString("N") + ".glb");
                job.Stage = "Converting with Blender";
                string src = file, dst = tmp; var ct = job.Cts.Token;
                var err = await Task.Run(() => CmBlenderToGlb(blender, src, dst, ct));
                if (err != null) throw new Exception(err);
                load = tmp;
            }
            job.Stage = "Reading the file";
            string path = load;
            var (prep, doc, st) = await CmLeavable(Task.Run(() =>
            {
                GltfDocument d = fbx ? new FbxDocument() : new GltfDocument();
                GltfState s = fbx ? new FbxState() : new GltfState();
                var e = d.AppendFromFile(path, s);
                if (e != Error.Ok) throw new Exception($"{(fbx ? "FBX" : "glTF")} reader: {e}");
                job.Check();
                job.Indeterminate = false;
                job.Report(0.3f, "Reading meshes");
                var raw = CmGltfToRaw(s, name, job);
                if (raw != null) return (CmRawFinish(raw, o, job), d, s);
                job.Indeterminate = true;
                return ((CmPrepared)null, d, s);
            }), job);
            if (prep != null) return await CmFinishPrepared(prep, file, job);

            job.Stage = "Building the scene";
            var scene = await CmLeavable(Task.Run(() => doc.GenerateScene(st) as Node3D), job, n => n?.Free());
            if (scene == null) throw new Exception("the file could not be read");
            job.Stage = "Packing the model (this step cannot be cancelled)";
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // the bar shows this step before it starts
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (job.Cts.IsCancellationRequested) { scene.Free(); job.Check(); }
            var glb = CmNormalise(scene, o);
            string id = CmHash(glb);
            if (_cmModels.TryGetValue(id, out var have)) return have;
            job.Stage = "Loading the packed model";
            var back = await CmLeavable(Task.Run(() => CmSceneFromGlb(glb)), job, n => n?.Free());
            if (back == null) throw new Exception("the GLB could not be read");
            return CmAdd(glb, back, name, System.IO.Path.GetFileName(file), true, id);
        }
        finally { if (tmp != null) CmDeleteLater(tmp); }
    }

    // ------------------------------------------------------------------ dialog
    FileDialog _cmFileDlg; AcceptDialog _cmOptDlg; SpinBox _cmScale; OptionButton _cmUp, _cmTex, _cmFmt; CheckBox _cmPivot; Label _cmInfo; Button _cmFixBtn;
    string _cmImpFile;

    void CmImportDialog()
    {
        if (world == null) { Notify("Open or create a map first.", LogWarn); return; }
        if (_cmFileDlg == null)
        {
            _cmFileDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Import 3D model" };
            _cmFileDlg.Filters = new[]
            {
                "*.glb, *.gltf, *.fbx, *.obj, *.stl, *.ply, *.blend, *.dae, *.usd, *.usda, *.usdc, *.usdz, *.abc, *.x3d, *.wrl, *.3ds ; 3D models",
                "*.glb, *.gltf ; glTF", "*.fbx ; FBX", "*.obj ; Wavefront OBJ", "*.stl ; STL", "*.ply ; PLY",
                "*.blend, *.dae, *.usd, *.usda, *.usdc, *.usdz, *.abc, *.x3d, *.wrl, *.3ds ; Through Blender",
            };
            _cmFileDlg.FileSelected += f => { _cmFileDlg.Hide(); _cmImpFile = f; CmOptions(); };
            AddChild(_cmFileDlg);
        }
        _cmFileDlg.PopupCenteredRatio(0.7f);
    }

    // The import window asks first what the model is for: Rust itself (the game can only show its own prefabs, so the model
    // is rebuilt from the game's cubes, CubeModel.cs) or another game / tool (the real model, in the map's data).
    Button _cmUseRust, _cmUseOther; Label _cmUseText; SpinBox _cmCubes; HSlider _cmCubesSl; OptionButton _cmCubeKind; int _cmUse = -1;
    readonly List<Control> _cmRowsRust = new(), _cmRowsOther = new(), _cmRowsBoth = new(); List<string> _cmCubePaths = new(), _cmRockPaths = new(); CheckBox _cmRocks, _cmFlat; OptionButton _cmRockKind; SpinBox _cmFlatTol, _cmMinLen;

    void CmOptions()
    {
        if (_cmOptDlg == null)
        {
            _cmOptDlg = new AcceptDialog { Title = "Import 3D model", OkButtonText = "Import", DialogHideOnOk = true };
            _cmOptDlg.AddCancelButton("Cancel");
            var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 8);
            _cmOptDlg.AddChild(vb);
            var q = new Label { Text = "What is this model for?" };
            q.AddThemeFontSizeOverride("font_size", 16);
            vb.AddChild(q);
            var hb = new HBoxContainer(); hb.AddThemeConstantOverride("separation", 8);
            _cmUseRust = new Button { Text = "Rust (the game)", ToggleMode = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 40), TooltipText = "For a Rust server and its players: the model is rebuilt from the game's own cube prefabs" };
            _cmUseOther = new Button { Text = "Another game or tool", ToggleMode = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 40), TooltipText = "For your own game, viewer or tool that reads the map file: the real model, which Rust itself does not show" };
            _cmUseRust.Pressed += () => CmSetUse(0); _cmUseOther.Pressed += () => CmSetUse(1);
            hb.AddChild(_cmUseRust); hb.AddChild(_cmUseOther);
            vb.AddChild(hb);
            _cmUseText = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(540, 0) };
            _cmUseText.AddThemeColorOverride("font_color", new Color(0.8f, 0.85f, 0.92f));
            vb.AddChild(_cmUseText);
            var g = new GridContainer { Columns = 2 }; g.AddThemeConstantOverride("h_separation", 10); g.AddThemeConstantOverride("v_separation", 6);
            vb.AddChild(g);
            // use: -1 both, 0 only for Rust, 1 only for another game or tool
            void Row(string l, Control c, string tip, int use = -1)
            {
                var lab = new Label { Text = l, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass };
                g.AddChild(lab); c.TooltipText = tip; c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; g.AddChild(c);
                var rows = use == 0 ? _cmRowsRust : use == 1 ? _cmRowsOther : _cmRowsBoth;
                rows.Add(lab); rows.Add(c);
            }
            _cmScale = new SpinBox { MinValue = 0.0001, MaxValue = 10000, Step = 0.0001, Value = 1, CustomMinimumSize = new Vector2(160, 0) };
            Row("Scale", _cmScale, "Size multiplier: 1 = the file's units are metres. Centimetres: 0.01, millimetres (STL, CAD): 0.001. For a statue 10 times the file's size: 10");
            _cmUp = new OptionButton(); _cmUp.AddItem("Y up (glTF, FBX, OBJ from Blender)"); _cmUp.AddItem("Z up (CAD, 3D printing, some OBJ)");
            Row("Up axis", _cmUp, "Which axis of the file points up");
            _cmPivot = new CheckBox { Text = "Bottom centre", ButtonPressed = true };
            Row("Pivot", _cmPivot, "On: the model stands on the ground where you place it (its pivot is moved to the bottom centre). Off: the file's own origin");
            var cr = new HBoxContainer(); cr.AddThemeConstantOverride("separation", 8);
            _cmCubesSl = new HSlider { MinValue = 20, MaxValue = CubeMax, Step = 10, Value = 300, ExpEdit = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(220, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            _cmCubes = new SpinBox { MinValue = 20, MaxValue = CubeMax, Step = 10, Value = 300, CustomMinimumSize = new Vector2(100, 0) };
            _cmCubesSl.ValueChanged += v => _cmCubes.SetValueNoSignal(v);
            _cmCubes.ValueChanged += v => _cmCubesSl.SetValueNoSignal(v);
            cr.AddChild(_cmCubesSl); cr.AddChild(_cmCubes);
            Row("Number of cubes", cr, "How many cubes the model is built from. More cubes follow the shape more closely, and each one is a prefab on the map: 100 is a rough shape, 300 a good likeness, 1000 and more for large or detailed models, up to 20,000 for the smoothest result (about as many as one area of a map takes)", 0);
            _cmCubeKind = new OptionButton { FitToLongestItem = false };
            Row("Cube", _cmCubeKind, "Which of the game's cube prefabs to build it from: it gives the model its material", 0);
            var rr = new HBoxContainer(); rr.AddThemeConstantOverride("separation", 8);
            _cmRocks = new CheckBox { Text = "On rounded parts" };
            _cmRockKind = new OptionButton { FitToLongestItem = false, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Disabled = true };
            _cmRocks.Toggled += on =>
            {
                _cmRockKind.Disabled = !on;
                // the rock cube has the rocks' own texture
                int rc = _cmCubePaths.FindIndex(c => c.EndsWith("/cube_tiled_rock_03.prefab", StringComparison.OrdinalIgnoreCase));
                if (on && rc >= 0) _cmCubeKind.Selected = rc;
                if (_cmUse == 0) _cmOptDlg.GetOkButton().Text = on ? "Build from cubes and rocks" : "Build from cubes";
            };
            rr.AddChild(_cmRocks); rr.AddChild(_cmRockKind);
            Row("Rocks", rr, "On: the rounded parts of the model (domes: a head, a shoulder, a boulder) are made of one of the game's small rocks, stretched to fit, and the rest of cubes. A rock is round where a cube is flat, so curved shapes come out smoother with the same number of prefabs. Turning it on picks the Rock 03 (tiled) cube, which has the rocks' texture; choose another cube if you like. Flat models get no rocks.", 0);
            var fr = new HBoxContainer(); fr.AddThemeConstantOverride("separation", 8);
            _cmFlat = new CheckBox { Text = "One cube each, flat within", ButtonPressed = true };
            _cmFlatTol = new SpinBox { MinValue = 0.02, MaxValue = 5, Step = 0.02, Value = 0.3, Suffix = "%", CustomMinimumSize = new Vector2(110, 0) };
            _cmFlat.Toggled += on => _cmFlatTol.Editable = on;
            fr.AddChild(_cmFlat); fr.AddChild(_cmFlatTol);
            Row("Flat faces", fr, "On: a flat face of the model (a base slab, a wall, a table top) is one cube, however many cubes you ask for, and those cubes go to the rest of the model instead. A face is flat when it stays within this share of the model's longest side from a plane: 0.3 % of a 10 m model is 3 cm. Only large faces count: 0.4 % of the model's surface when truly flat, 2 % when only just within the tolerance. Raise it to take slightly uneven faces as flat too; off cuts flat faces into many cubes like everything else.", 0);
            _cmMinLen = new SpinBox { MinValue = 0, MaxValue = 100, Step = 0.5, Value = 0, Suffix = " m", CustomMinimumSize = new Vector2(110, 0) };
            Row("Cube length (LOD)", _cmMinLen, "The game shows a cube in less detail, and stops showing it, from a distance that depends on its longest edge. Above 0: a cube whose longest edge is shorter than this is pushed deeper into the model, where it is not seen, until it is this long or the model ends there, so small cubes stay visible from further away. 0 leaves the cubes as they are. Rocks are not changed.", 0);
            _cmTex = new OptionButton(); foreach (var t in new[] { "512 px", "1024 px", "2048 px", "4096 px", "As in the file" }) _cmTex.AddItem(t); _cmTex.Selected = 2;
            Row("Max texture size", _cmTex, "Bigger textures are scaled down: the textures are stored in the map, so smaller means a smaller map file", 1);
            _cmFmt = new OptionButton(); _cmFmt.AddItem("PNG (lossless, any glTF loader)"); _cmFmt.AddItem("WebP (much smaller, needs EXT_texture_webp)"); _cmFmt.AddItem("JPEG (small, no transparency)");
            Row("Textures as", _cmFmt, "How the textures are stored in the model's GLB", 1);
            _cmInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(540, 0) };
            _cmInfo.AddThemeColorOverride("font_color", new Color(0.8f, 0.85f, 0.92f));
            vb.AddChild(_cmInfo);
            _cmOptDlg.Confirmed += CmDoImport;
            _cmFixBtn = _cmOptDlg.AddButton("Fix in OBJ Editor…", false, "objedit");
            _cmFixBtn.TooltipText = "Open this OBJ in the OBJ Editor to give it the materials and textures it is missing";
            _cmOptDlg.CustomAction += a => { if (a == "objedit") { _cmOptDlg.Hide(); ObjEditorOpen(_cmImpFile); } };
            AddChild(_cmOptDlg);
        }
        string ext = System.IO.Path.GetExtension(_cmImpFile).ToLowerInvariant();
        _cmUp.Selected = ext == ".stl" ? 1 : 0;
        _cmScale.Value = 1;
        var cubes = CubePrefabs();   // CubeModel.cs
        if (cubes.Count != _cmCubePaths.Count)
        {
            _cmCubePaths = cubes; _cmCubeKind.Clear();
            foreach (var c in cubes) _cmCubeKind.AddItem(CubeName(c));
            int def = cubes.FindIndex(c => c.EndsWith("/concrete_cube.prefab", StringComparison.OrdinalIgnoreCase));
            if (cubes.Count > 0) _cmCubeKind.Selected = Math.Max(0, def);
        }
        var rocks = CubeRockPrefabs();   // CubeModel.cs
        if (rocks.Count != _cmRockPaths.Count)
        {
            _cmRockPaths = rocks; _cmRockKind.Clear();
            foreach (var c in rocks) _cmRockKind.AddItem(CubeRockName(c));
            int def = rocks.FindIndex(c => c.EndsWith("/v3_arctic_rocks_small/clutter_medium_a.prefab", StringComparison.OrdinalIgnoreCase));
            if (rocks.Count > 0) _cmRockKind.Selected = Math.Max(0, def);
        }
        _cmRocks.Disabled = rocks.Count == 0; if (rocks.Count == 0) _cmRocks.ButtonPressed = false;
        CmSetUse(-1);
        _cmOptDlg.PopupCentered(new Vector2I(600, 440));
    }

    void CmSetUse(int use)
    {
        _cmUse = use;
        _cmUseRust.SetPressedNoSignal(use == 0); _cmUseOther.SetPressedNoSignal(use == 1);
        foreach (var c in _cmRowsBoth) c.Visible = use >= 0;
        foreach (var c in _cmRowsRust) c.Visible = use == 0;
        foreach (var c in _cmRowsOther) c.Visible = use == 1;
        string ext = System.IO.Path.GetExtension(_cmImpFile ?? "").ToLowerInvariant(), fileName = System.IO.Path.GetFileName(_cmImpFile ?? "");
        var ok = _cmOptDlg.GetOkButton();
        ok.Disabled = use < 0 || (use == 0 && _cmCubePaths.Count == 0);
        ok.Text = use == 0 ? (_cmRocks.ButtonPressed ? "Build from cubes and rocks" : "Build from cubes") : "Import";
        _cmUseText.Text = use switch
        {
            0 => "Rust and its servers can only show prefabs the game already has. The model is rebuilt from the game's cube prefabs, each one stretched and turned to lie on the model's surface, and saved as a custom prefab. It works on any Rust server, for every player.",
            1 => "The real model with its own meshes and textures. It is saved in the map's data, not its prefab list: Rust servers and players do not see it, and your own game or tool can load it from the map file.",
            _ => "Choose one. Rust itself can only show what is already in the game, so a model for a Rust server is rebuilt from the game's own cubes.",
        };
        string blender = CmViaBlender.Contains(ext) ? (CmFindBlender() is { } b ? $"\nConverted with Blender ({b})." : "\nThis format needs Blender, which was not found.") : "";
        string problem = use == 1 && ext == ".obj" ? CmObjQuickCheck(_cmImpFile) : null;
        _cmInfo.Text = fileName + blender
            + (use == 0 && _cmCubePaths.Count == 0 ? "\n⚠ The game's cube prefabs were not found in its prefab list." : "")
            + (problem != null ? "\n⚠ " + problem + " Fix it in the OBJ Editor, or import it as it is." : "");
        _cmFixBtn.Visible = use == 1 && ext == ".obj";
        _cmOptDlg.ResetSize();
    }

    void CmDoImport()
    {
        if (_cmUse < 0) return;
        var o = new CmOpts
        {
            Scale = (float)_cmScale.Value, ZUp = _cmUp.Selected == 1, BottomPivot = _cmPivot.ButtonPressed,
            MaxTex = new[] { 512, 1024, 2048, 4096, 0 }[_cmTex.Selected], Format = new[] { "PNG", "Lossy WebP", "JPEG" }[_cmFmt.Selected],
        };
        string file = _cmImpFile;
        if (_cmUse == 0)
        {
            if (_cmCubePaths.Count == 0 || _cmCubeKind.Selected < 0) return;
            string rock = _cmRocks.ButtonPressed && _cmRockKind.Selected >= 0 && _cmRockKind.Selected < _cmRockPaths.Count ? _cmRockPaths[_cmRockKind.Selected] : null;
            CubeImport(file, o, (int)_cmCubes.Value, _cmCubePaths[_cmCubeKind.Selected], rock, _cmFlat.ButtonPressed ? (float)_cmFlatTol.Value / 100f : 0f, (float)_cmMinLen.Value);   // CubeModel.cs
            return;
        }
        CmImportAsync(file, o, (m, err) =>
        {
            if (m == null) { Notify($"Could not import {System.IO.Path.GetFileName(file)}: {err}", LogWarn); return; }
            long adds = m.Deflated?.Length ?? m.Glb.Length;
            Notify($"Imported {m.Name}: {m.Tris:N0} triangles, {m.Textures} texture(s), {m.Box.Size.X:0.#} × {m.Box.Size.Y:0.#} × {m.Box.Size.Z:0.#} m; it adds about {adds / 1048576.0:0.#} MB to the map file. Click on the map to place it.", adds > 50L << 20 ? LogWarn : LogInfo);
            RebuildPrefabTree(_search?.Text ?? "");
            BeginPlace(m.Path); RecordRecentPrefab(m.Path);
        });
    }
}
public partial class Main
{
}
