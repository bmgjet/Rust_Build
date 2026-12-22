using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Tools ▸ Utilities ▸ Effects Tester…: every effect prefab of the game (impacts, explosions, muzzle flashes, fire, weather,
// vehicles, doors, footsteps…) in a searchable tree. Picking one plays it where the screen centre meets the ground (facing
// the surface like the game's Effect.Run, or upright) with its particles, sounds, lights, decals and — when Camera Shake is on
// — its screen shake (FxShot.cs). Repeat replays it every few seconds; the sound list plays single clips. Place on Map adds
// it to the map as an ordinary (undoable) prefab. The tester's effect is not part of the map and is never saved.
public partial class Main
{
    PanelContainer _ftWin; Tree _ftTree, _ftSnd; LineEdit _ftFilter; OptionButton _ftCat; Label _ftInfo, _ftWhat;
    CheckBox _ftRepeat, _ftShake, _ftSurface; HSlider _ftVol;
    List<string> _ftAll;
    string _fxTestPath = ""; bool _fxTestRepeat = true;
    Vector3 _ftSpot; Vector3 _ftNormal = Vector3.Up;

    static readonly (string name, string[] keys)[] FtCats =
    {
        ("All", null),
        ("Impacts", new[] { "/impacts/", "impact" }),
        ("Explosions", new[] { "explosion", "/explosions/", "rocket", "c4", "grenade", "satchel", "landmine", "beancan" }),
        ("Weapons (attack, reload)", new[] { "/weapons/" }),
        ("Muzzle flashes", new[] { "muzzleflash", "muzzle" }),
        ("Fire and smoke", new[] { "fire", "smoke", "flame", "burn", "ember" }),
        ("Decals", new[] { "/decals/", "decal" }),
        ("Vehicles", new[] { "vehicle", "/cars/", "boat", "heli", "minicopter", "train", "horse", "bike", "siege" }),
        ("Building and doors", new[] { "/building", "door", "gib", "/build/" }),
        ("Player and footsteps", new[] { "/player", "footstep", "gestures", "/voice" }),
        ("Weather and ambience", new[] { "weather", "rain", "snow", "lightning", "ambience", "wind", "fog", "sandstorm" }),
        ("Deployables and entities", new[] { "/deployable", "/entities/", "/entity", "/npc", "/io/" }),
    };

    public void ToggleFxTester()
    {
        if (_ftWin == null) FtBuild();
        _ftWin.Visible = !_ftWin.Visible;
        if (_ftWin.Visible) { _ftWin.MoveToFront(); FtFill(); }
        else FtStop();
    }

    void FtBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        float w = Mathf.Min(560, MaxWinW()), h = Mathf.Min(720, MaxWinH() - 20);
        _ftWin = new PanelContainer { Name = "EffectsTester", Position = new Vector2(60, 100), Visible = false, Size = new Vector2(w, h) };
        var vb = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill }; vb.AddThemeConstantOverride("separation", 5);
        _ftWin.AddChild(vb);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 6);
        _ftFilter = new LineEdit { PlaceholderText = "Search effects (name or folder)…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        _ftFilter.TextChanged += _ => FtFill();
        top.AddChild(_ftFilter);
        _ftCat = new OptionButton { TooltipText = "Show one kind of effect" };
        foreach (var c in FtCats) _ftCat.AddItem(c.name);
        _ftCat.ItemSelected += _ => FtFill();
        top.AddChild(_ftCat);
        vb.AddChild(top);
        var split = new VSplitContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vb.AddChild(split);
        _ftTree = new Tree { HideRoot = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 220), SelectMode = Tree.SelectModeEnum.Row };
        _ftTree.ItemSelected += () => { if (_ftTree.GetSelected()?.GetMetadata(0).AsString() is { Length: > 0 } p) FtPlay(p); };
        _ftTree.ItemActivated += () => { if (_ftTree.GetSelected()?.GetMetadata(0).AsString() is { Length: > 0 } p) FtPlay(p); };
        split.AddChild(_ftTree);
        var lower = new VBoxContainer { CustomMinimumSize = new Vector2(0, 190) }; lower.AddThemeConstantOverride("separation", 4);
        split.AddChild(lower);
        _ftWhat = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Text = "Pick an effect to play it in front of the camera." };
        _ftWhat.AddThemeColorOverride("font_color", new Color(0.8f, 0.85f, 0.92f));
        lower.AddChild(_ftWhat);
        _ftSnd = new Tree { HideRoot = true, Columns = 2, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 90), SelectMode = Tree.SelectModeEnum.Row, TooltipText = "Click a clip to hear it" };
        _ftSnd.SetColumnExpand(1, false); _ftSnd.SetColumnCustomMinimumWidth(1, 90);
        _ftSnd.ItemSelected += FtSoundClicked;
        lower.AddChild(_ftSnd);
        var opts = new HBoxContainer(); opts.AddThemeConstantOverride("separation", 10);
        _ftRepeat = new CheckBox { Text = "Repeat", ButtonPressed = true, TooltipText = "Play the effect again every few seconds" };
        _ftRepeat.Toggled += on => { _fxTestRepeat = on; foreach (var s in _fxShots) if (s.Root == _fxTestRoot) s.Repeat = on; };
        opts.AddChild(_ftRepeat);
        _ftShake = new CheckBox { Text = "Camera Shake", TooltipText = "Shake the camera like the game does near explosions and gunfire (screen bounce, rotate, FOV kick)" };
        _ftShake.Toggled += on => _fxShakeOn = on;
        opts.AddChild(_ftShake);
        _ftSurface = new CheckBox { Text = "Face the surface", ButtonPressed = true, TooltipText = "Orient the effect along the ground's normal, like the game's impacts and explosions (off: upright, facing away from the camera)" };
        _ftSurface.Toggled += _ => { if (_fxTestPath.Length > 0) FtPlay(_fxTestPath); };
        opts.AddChild(_ftSurface);
        opts.AddChild(new Label { Text = "Volume" });
        _ftVol = new HSlider { MinValue = 0, MaxValue = 2, Step = 0.05, Value = 1, CustomMinimumSize = new Vector2(90, 0), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        _ftVol.ValueChanged += v => _fxShotVolume = (float)v;
        opts.AddChild(_ftVol);
        lower.AddChild(opts);
        var bar = new HBoxContainer(); bar.AddThemeConstantOverride("separation", 6);
        var play = new Button { Text = "Play Again", TooltipText = "Play the effect again now" };
        play.Pressed += () => { foreach (var s in _fxShots.Where(s => s.Root == _fxTestRoot)) s.T = 999f; };
        bar.AddChild(play);
        var here = new Button { Text = "Move Here", TooltipText = "Move the effect to where the screen centre meets the ground" };
        here.Pressed += () => { if (_fxTestPath.Length > 0) FtPlay(_fxTestPath); };
        bar.AddChild(here);
        var stop = new Button { Text = "Stop" };
        stop.Pressed += FtStop;
        bar.AddChild(stop);
        var place = new Button { Text = "Place on Map", TooltipText = "Add this effect prefab to the map at the same spot (undoable)" };
        place.Pressed += FtPlaceOnMap;
        bar.AddChild(place);
        _ftInfo = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, HorizontalAlignment = HorizontalAlignment.Right, ClipText = true, MouseFilter = Control.MouseFilterEnum.Pass };
        _ftInfo.AddThemeColorOverride("font_color", new Color(0.65f, 0.7f, 0.78f));
        bar.AddChild(_ftInfo);
        vb.AddChild(bar);
        _uiLayer.AddChild(_ftWin);
        MakeFloating(_ftWin, "Effects Tester", (int)w, (int)h);
        _ftWin.Size = new Vector2(w, h);
    }

    List<string> FtPaths() => _ftAll ??= pool.Paths.Where(p => p.EndsWith(".prefab") && FxIsEffectPath(p)).Distinct().OrderBy(p => p).ToList();

    void FtFill()
    {
        if (_ftTree == null) return;
        _ftTree.Clear();
        var root = _ftTree.CreateItem();
        string f = (_ftFilter.Text ?? "").Trim().ToLowerInvariant();
        var keys = FtCats[System.Math.Clamp(_ftCat.Selected, 0, FtCats.Length - 1)].keys;
        var folders = new Dictionary<string, TreeItem>();
        int n = 0;
        foreach (var p in FtPaths())
        {
            if (f.Length > 0 && !p.Contains(f)) continue;
            if (keys != null && !keys.Any(k => p.Contains(k))) continue;
            string dir = System.IO.Path.GetDirectoryName(p)?.Replace('\\', '/') ?? "";
            if (dir.StartsWith("assets/")) dir = dir.Substring(7);
            if (!folders.TryGetValue(dir, out var fi))
            {
                fi = _ftTree.CreateItem(root); fi.SetText(0, dir); fi.SetSelectable(0, false); fi.Collapsed = f.Length == 0 && keys == null;
                fi.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
                folders[dir] = fi;
            }
            var it = _ftTree.CreateItem(fi);
            it.SetText(0, System.IO.Path.GetFileNameWithoutExtension(p)); it.SetMetadata(0, p); it.SetTooltipText(0, p);
            n++;
        }
        foreach (var fi in folders.Values) fi.SetText(0, $"{fi.GetText(0)} ({fi.GetChildCount()})");
        int all = FtPaths().Count;
        _ftInfo.Text = n == all ? $"{all:N0} effects" : $"{n:N0} of {all:N0}";
        _ftInfo.TooltipText = $"{n:N0} of {all:N0} effects";
    }

    // The spot the effect plays at: screen centre on the ground (or 12 m ahead), with the ground's normal.
    bool FtSpot()
    {
        if (_cam == null || world == null) return false;
        var c = GetViewport().GetVisibleRect().Size * 0.5f;
        var o = _cam.ProjectRayOrigin(c); var d = _cam.ProjectRayNormal(c);
        if (RayTerrain(o, d, out var hit) && hit.DistanceTo(o) < 250f)
        {
            _ftSpot = hit;
            float e = 1f, hx = SampleTerrain(hit.X - e, hit.Z) - SampleTerrain(hit.X + e, hit.Z), hz = SampleTerrain(hit.X, hit.Z - e) - SampleTerrain(hit.X, hit.Z + e);
            _ftNormal = new Vector3(hx, 2f * e, hz).Normalized();
        }
        else { _ftSpot = o + d * 12f; _ftNormal = Vector3.Up; }
        return true;
    }

    Transform3D FtXf()
    {
        Basis b;
        if (_ftSurface?.ButtonPressed ?? true)
        {
            var n = _ftNormal.LengthSquared() > 0.1f ? _ftNormal.Normalized() : Vector3.Up;
            var up = System.Math.Abs(n.Dot(Vector3.Up)) > 0.98f ? Vector3.Back : Vector3.Up;
            b = Basis.LookingAt(n, up);   // Godot -Z = Unity +Z = the surface normal (Quaternion.LookRotation(normal))
        }
        else
        {
            var fw = _cam != null ? -_cam.GlobalBasis.Z : Vector3.Forward; fw.Y = 0f;
            b = fw.LengthSquared() > 1e-4f ? Basis.LookingAt(fw.Normalized(), Vector3.Up) : Basis.Identity;
        }
        return new Transform3D(b, _ftSpot);
    }

    void FtPlay(string path)
    {
        if (world == null) { Notify("Open or create a map first: effects play in the 3D view.", LogWarn); return; }
        FtStop();
        if (!FtSpot()) return;
        var go = ResolveDataGo(path);
        if (go == null) { _ftWhat.Text = "This effect is not in the game's files."; return; }
        var node = PlacePrefabXf(go, path, FtXf());
        if (node == null) { _ftWhat.Text = "This effect could not be built."; return; }
        node.Name = "EffectsTester";
        foreach (var c in node.GetChildren())   // the editor's marker / name tag / grab handle for model-less prefabs: not part of the effect
            if (c is Node3D n3 && (string)n3.Name is "Gizmo" or "GizmoLabel" or "FxHandle" or "VolumeGizmo") n3.Visible = false;
        world.AddChild(node);
        _fxTestRoot = node; _fxTestPath = path;
        _fxForce = true; FxTick(0f);   // selection roots + shot (FxShot.cs) now, so the info below is complete
        FtDescribe();
    }

    void FtStop()
    {
        if (_fxTestRoot != null && GodotObject.IsInstanceValid(_fxTestRoot)) { foreach (var s in _fxShots.Where(s => s.Root == _fxTestRoot).ToList()) FxShotStop(s); _fxTestRoot.QueueFree(); }
        _fxTestRoot = null;
        _fxForce = true;
        FxShakeApply(Vector2.Zero, 0f);
    }

    void FtDescribe()
    {
        var sh = _fxShots.FirstOrDefault(s => s.Root == _fxTestRoot);
        _ftSnd.Clear();
        if (sh == null) { _ftWhat.Text = "Nothing to play."; return; }
        int ok = 0, distort = 0, script = 0; var why = new Dictionary<string, int>();
        foreach (var m in sh.Ps) { var s = m.Spec ??= FxSpecFor(m); if (s.Ok) { ok++; if (s.Distort) distort++; if (s.ScriptEmit) script++; } else why[s.Why] = why.GetValueOrDefault(s.Why) + 1; }
        var parts = new List<string>();
        if (sh.Ps.Count > 0) parts.Add($"{ok} of {sh.Ps.Count} particle system{(sh.Ps.Count == 1 ? "" : "s")}" + (distort > 0 ? $" ({distort} heat shimmer)" : "") + (script > 0 ? $" ({script} filled by game code, shown as a burst)" : "")
            + (why.Count > 0 ? " — not drawn: " + string.Join(", ", why.Select(k => $"{FtWhy(k.Key)} {k.Value}")) : ""));
        int once = 0, loop = 0;
        var root = _ftSnd.CreateItem();
        foreach (var sm in sh.Snd)
        {
            FxSndDef d = sm.Kind == 1 ? FxOneShotDef(sm) : null;
            bool looping = d == null;
            if (looping) { loop++; d = FxLoopDefInfo(sm); } else once++;
            if (d == null) continue;
            var di = _ftSnd.CreateItem(root);
            di.SetText(0, $"{(d.Name.Length > 0 ? d.Name : sm.Node.Name)}{(looping ? " (loop)" : "")}"); di.SetText(1, $"{d.Clips.Count} clip{(d.Clips.Count == 1 ? "" : "s")}");
            di.SetSelectable(1, false);
            di.SetMetadata(0, -1);
            int k = 0;
            foreach (var (ac, wgt) in d.Clips)
            {
                var ci = _ftSnd.CreateItem(di);
                ci.SetText(0, ac.Name); ci.SetText(1, $"{ac.Len:F1} s");
                ci.SetMetadata(0, k++);
            }
            di.Collapsed = d.Clips.Count > 6;
            _ftSndRows[di] = (sm, d);
        }
        if (once + loop > 0) parts.Add($"{once + loop} sound{(once + loop == 1 ? "" : "s")}" + (loop > 0 ? $" ({loop} looping)" : ""));
        int lights = sh.Ex.Count(x => x.Kind == FxXLight), decals = sh.Ex.Count(x => x.Kind == FxXDecal), shakes = sh.Ex.Count(x => x.Kind == FxXShake);
        if (lights > 0) parts.Add($"{lights} light{(lights == 1 ? "" : "s")}");
        if (decals > 0) parts.Add($"{decals} decal{(decals == 1 ? "" : "s")}");
        if (shakes > 0) parts.Add("screen shake" + (_fxShakeOn ? "" : " (turn on Camera Shake)"));
        _ftWhat.Text = $"{System.IO.Path.GetFileNameWithoutExtension(_fxTestPath)}: " + (parts.Count == 0 ? "no particles, sounds, lights or decals (a script-only effect)." : string.Join(", ", parts) + $". Plays every {sh.Period:F1} s.");
    }
    readonly Dictionary<TreeItem, (FxSoundMarker sm, FxSndDef d)> _ftSndRows = new();

    static string FtWhy(string w) => w switch
    {
        "renderer disabled" => "switched off", "render mode none" => "no renderer", "emits nothing" => "never emits", "no material" => "no material", "distortion" => "shimmer without a texture", _ => w,
    };

    // A looping SoundPlayer / AmbienceEmitter shown in the clip list (FxSound.cs plays it).
    FxSndDef FxLoopDefInfo(FxSoundMarker sm)
    {
        if (sm.Mb == null) return FxLoopDefInfoF(sm);   // FerriteFx.cs
        try
        {
            var t = sm.Mb.ToType();
            if (sm.Kind == 1) return FxSoundDefOf(sm.Mb, FxD(t, "soundDefinition"));
        }
        catch { }
        var d = new FxSndDef { Name = sm.Node.Name, Loop = true };
        foreach (var (ac, v) in FxSoundDefsFor(sm)) d.Clips.Add((FxSndClipOf(ac), 1f));
        return d.Clips.Count == 0 ? null : d;
    }

    void FtSoundClicked()
    {
        var it = _ftSnd.GetSelected();
        if (it == null) return;
        var parent = it.GetParent();
        if (it.GetMetadata(0).AsInt32() < 0) { if (_ftSndRows.TryGetValue(it, out var r0)) FxPlayOneShot(_fxShots.FirstOrDefault(s => s.Root == _fxTestRoot), r0.sm.Node, r0.d); return; }
        if (parent == null || !_ftSndRows.TryGetValue(parent, out var r)) return;
        int k = it.GetMetadata(0).AsInt32();
        if (k >= 0 && k < r.d.Clips.Count) FxPlayOneShot(_fxShots.FirstOrDefault(s => s.Root == _fxTestRoot), r.sm.Node, r.d, r.d.Clips[k].clip);
    }

    void FtPlaceOnMap()
    {
        if (_fxTestPath.Length == 0 || world == null) return;
        var go = ResolveDataGo(_fxTestPath);
        if (go == null) return;
        var xf = _fxTestRoot != null && GodotObject.IsInstanceValid(_fxTestRoot) ? _fxTestRoot.GlobalTransform : FtXf();
        var node = PlacePrefabXf(go, _fxTestPath, xf);
        if (node == null) return;
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = pool.TryGetId(_fxTestPath) ?? 0u, MapIndex = -1, IsNew = true, NewPath = _fxTestPath, Modified = true };
        instances.Add(ins); _newPlacements.Add(_fxTestPath);
        Push(new PlaceOp(this, ins, world));
        FtStop();
        Select(ins);
        Notify($"Placed {System.IO.Path.GetFileNameWithoutExtension(_fxTestPath)} on the map. Selected effects replay every few seconds.", LogInfo);
    }


}
public partial class Main
{
}
