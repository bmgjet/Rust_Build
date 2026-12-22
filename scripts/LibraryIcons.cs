using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefab Library ▸ View as Icons: one tile per prefab, custom prefab and imported 3D model. Pictures are rendered in an
// isolated viewport on demand (one at a time, cached in user://prefab_icons) so the library opens instantly the second
// time. Cached PNGs are read in small background batches, so a library full of cached pictures never stalls the frame
// while it decodes them. The item text is empty: the name is the tooltip. Icon size is a preference; preview rotation is
// per prefab.
public partial class Main
{
    const int LibIconRenderedPx = 160;
    const int LibIconDiskBatch = 8;
    const int LibIconTexMax = 512;   // keep icon VRAM bounded when the user scrolls a large library
    int _libIconSize = 72;
    ItemList _libIcons;
    bool _libIconsHooked;
    readonly List<(string path, string label)> _libIconRows = new();

    SubViewport _libIconVp;
    Node3D _libIconRoot;
    Camera3D _libIconCam;
    Texture2D _libIconPlaceholder;
    readonly Dictionary<string, Texture2D> _libIconTex = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _libIconTexPath = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> _libIconUse = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _libIconVisible = new(StringComparer.OrdinalIgnoreCase);
    long _libIconUseClock;
    readonly HashSet<string> _libIconDiskTried = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _libIconFailed = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _libIconQueued = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> _libIconQueue = new();
    bool _libIconRunning;
    readonly Queue<(string path, string key)> _libIconDiskQueue = new();
    readonly HashSet<string> _libIconDiskQueued = new(StringComparer.OrdinalIgnoreCase);
    bool _libIconDiskRunning;
    string _libIconCacheNs;

    readonly Dictionary<string, int> _libRot = new(StringComparer.OrdinalIgnoreCase);
    Button _previewRotBtn;

    static string LibIconCacheDir => System.IO.Path.Combine(UserDataDir, "prefab_icons");

    // ------------------------------------------------------------------ icons grid

    void LibIconHook()
    {
        if (_libIcons == null || _libIconsHooked) return;
        _libIconsHooked = true;
        _libIcons.GuiInput += LibIconInput;
        var vs = _libIcons.GetVScrollBar();
        if (vs != null) vs.ValueChanged += _ => LibIconVisibleRefresh();
        _libIcons.Resized += LibIconVisibleRefresh;
        _libIcons.ItemSelected += ix =>
        {
            int i = (int)ix;
            if (i >= 0 && i < _libIconRows.Count) LibPickPath(_libIconRows[i].path);
        };
        _libIcons.ItemActivated += ix =>
        {
            int i = (int)ix;
            if (i < 0 || i >= _libIconRows.Count) return;
            LibEndDrag(false);
            LibPlaceAtView(_libIconRows[i].path);
        };
    }

    string LibIconPathAt(Vector2 pos)
    {
        int ix = _libIcons.GetItemAtPosition(pos);
        return ix >= 0 && ix < _libIconRows.Count ? _libIconRows[ix].path : null;
    }

    void LibIconInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left && mb.Pressed)
            {
                _libPressPath = LibIconPathAt(mb.Position);
                _libPressPos = mb.GlobalPosition; _libDragMouse = mb.GlobalPosition;
                return;   // the ItemList selects the item (ItemSelected → preview / arm)
            }
            if (mb.ButtonIndex == MouseButton.Left && !mb.Pressed)
            {
                if (_libDragging) { _libIcons.AcceptEvent(); _libDragMouse = mb.GlobalPosition; LibDrop(); }
                _libPressPath = null;
                return;
            }
            if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                _libIcons.AcceptEvent();
                if (_libDragging) { LibEndDrag(true); _status.Text = "drag cancelled"; return; }
                string p = LibIconPathAt(mb.Position);
                if (p != null) LibShowMenu(p, mb.GlobalPosition);
                return;
            }
        }
        else if (ev is InputEventMouseMotion mm)
        {
            if (_libPressPath == null || (mm.ButtonMask & MouseButtonMask.Left) == 0) return;
            _libDragMouse = mm.GlobalPosition;
            if (!_libDragging && (_libDragMouse - _libPressPos).Length() >= LibDragStartPx && !_libIcons.GetGlobalRect().HasPoint(_libDragMouse))
                LibBeginDrag(_libPressPath);
            if (_libDragging) _libIcons.AcceptEvent();
        }
        else if (ev is InputEventKey k && k.Pressed && KB("edit.escape", k) && _libDragging)
        {
            _libIcons.AcceptEvent();
            LibEndDrag(true);
            _status.Text = "drag cancelled";
        }
        else if (ev is InputEventKey rk && LibHandleRotateKey(_libIcons, rk)) { }
    }

    void RebuildPrefabIcons(string filter)
    {
        if (_libIcons == null) return;
        _libIcons.Clear();
        _libIconRows.Clear();
        _libIconVisible.Clear();
        _libIconQueue.Clear();
        _libIconQueued.Clear();
        _libIconDiskQueue.Clear();
        _libIconDiskQueued.Clear();

        filter = (filter ?? "").Trim().ToLowerInvariant();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path, string label, string extra = null)
        {
            if (string.IsNullOrEmpty(path) || !seen.Add(path)) return;
            var rot = LibRotOf(path);
            string tip = (string.IsNullOrEmpty(label) ? System.IO.Path.GetFileName(path) : label)
                         + (extra == null ? "" : "\n" + extra)
                         + "\n" + (path.StartsWith("custom:") ? path.Substring(7) : path)
                         + (rot != 0 ? $"\npreview rotation {rot * 90}°" : "");
            int ix = _libIcons.AddItem("", LibIconPlaceholder());   // only the visible tiles are rendered, lazily
            _libIcons.SetItemMetadata(ix, path);
            _libIcons.SetItemTooltip(ix, tip);
            _libIconRows.Add((path, label));
        }

        foreach (var p in _recentPrefabs)
            if (LibMatch(p, filter)) Add(p, System.IO.Path.GetFileName(p), "Recent");

        try
        {
            string dir = CustomPrefabDir;
            if (System.IO.Directory.Exists(dir))
                foreach (var f in System.IO.Directory.GetFiles(dir, "*.prefab", System.IO.SearchOption.AllDirectories).OrderBy(s => s))
                {
                    string name = System.IO.Path.GetRelativePath(dir, f).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                    if (LibMatchCustom(name, filter)) Add("custom:" + f, name, "Custom prefab");
                }
        }
        catch { }

        CmScanDir();
        var cm = _cmModels.Values.Select(m => (m.Name, m.Path)).ToList();
        cm.AddRange(_cmLib.Where(kv => !_cmModels.ContainsKey(kv.Key)).Select(kv => (kv.Value.Name, kv.Value.Path)));
        foreach (var (name, path) in cm.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            if (LibMatchCustom(name, filter) || LibMatchCustom(path, filter)) Add(path, name, "3D model");

        LibEnsureSorted();
        foreach (var n in _libSorted ?? new())
            if (LibMatch(n.path, filter)) Add(n.path, System.IO.Path.GetFileName(n.path));

        if (_libSelPath != null)
            for (int i = 0; i < _libIconRows.Count; i++)
                if (string.Equals(_libIconRows[i].path, _libSelPath, StringComparison.OrdinalIgnoreCase)) { _libIcons.Select(i); break; }

        _libIcons.ForceUpdateListSize();
        int warm = (filter.Length > 0 || LibTypesActive) ? LibIconTexMax : 0;
        if (warm > 0 && _libIconRows.Count <= warm) LibIconWarmRows(_libIconRows.Count);   // search/type results: show every hit
        else LibIconVisibleRefresh();   // full library: only the tiles on screen
        Callable.From(LibIconLayoutRefresh).CallDeferred();   // ItemList has its final size after layout
    }

    void LibIconLayoutRefresh()
    {
        if (_libIcons == null || !GodotObject.IsInstanceValid(_libIcons)) return;
        _libIcons.ForceUpdateListSize();
        LibIconVisibleRefresh();
    }

    void LibIconWarmRows(int n)
    {
        n = Math.Min(n, _libIconRows.Count);
        int sel = -1;
        if (_libSelPath != null)
            for (int i = 0; i < n; i++)
                if (string.Equals(_libIconRows[i].path, _libSelPath, StringComparison.OrdinalIgnoreCase)) { sel = i; break; }
        void One(int i)
        {
            if (i < 0 || i >= n) return;
            _libIcons.SetItemIcon(i, LibIconFor(_libIconRows[i].path));
        }
        One(sel);
        for (int i = 0; i < n; i++) if (i != sel) One(i);
        LibIconKick();
    }

    void LibIconSizeChanged()
    {
        if (_libIcons == null) return;
        int s = Math.Clamp(_libIconSize, 48, 160);
        _libIcons.FixedIconSize = new Vector2I(s, s);
        _libIcons.FixedColumnWidth = s + 12;
        _libIcons.ForceUpdateListSize();
        _libIcons.QueueRedraw();
        LibIconVisibleRefresh();
    }

    // Render / load only the tiles that are on screen. The icon grid can hold thousands of prefabs; making every
    // picture at once both stalls the editor and keeps a texture per prefab in VRAM. Scrolling loads the next tiles.
    void LibIconVisibleRefresh()
    {
        if (_libView != 2 || _libIcons == null || !GodotObject.IsInstanceValid(_libIcons) || !_libIcons.Visible || _libIconRows.Count == 0) return;
        if (_libSelPath != null) LibIconFor(_libSelPath);   // the previewed prefab's tile first
        int n = Math.Min(_libIconRows.Count, _libIcons.ItemCount);
        if (n <= 0) return;
        var sz = _libIcons.Size;
        int At(float x, float y) => _libIcons.GetItemAtPosition(new Vector2(x, y));
        int first = -1, last = -1;
        for (float y = 4f; y < sz.Y && first < 0; y += 8f)
            for (float x = 4f; x < sz.X; x += 8f) { int i = At(x, y); if (i >= 0) { first = i; break; } }
        for (float y = sz.Y - 4f; y >= 0f && last < 0; y -= 8f)
            for (float x = sz.X - 4f; x >= 0f; x -= 8f) { int i = At(x, y); if (i >= 0) { last = i; break; } }
        if (first < 0) first = 0;
        if (last < first) last = first;
        first = Math.Clamp(first, 0, n - 1);
        last = Math.Clamp(last, 0, n - 1);
        _libIconVisible.Clear();
        for (int i = first; i <= last; i++)
        {
            string p = _libIconRows[i].path;
            _libIconVisible.Add(p);
            _libIcons.SetItemIcon(i, LibIconFor(p));
        }
        LibIconKick();
    }

    Texture2D LibIconFor(string path)
    {
        string key = LibIconKey(path);
        if (_libIconTex.TryGetValue(key, out var tex)) { _libIconUse[key] = ++_libIconUseClock; return tex; }
        if (_libIconFailed.Contains(key)) return LibIconPlaceholder();
        if (!_libIconDiskTried.Contains(key))
        {
            if (_libIconDiskQueued.Add(key)) _libIconDiskQueue.Enqueue((path, key));
            LibIconDiskKick();
        }
        else LibIconQueueRender(path);
        return LibIconPlaceholder();
    }

    void LibIconQueueRender(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string key = LibIconKey(path);
        if (_libIconTex.ContainsKey(key) || _libIconFailed.Contains(key) || !_libIconQueued.Add(path)) return;
        _libIconQueue.Enqueue(path);
        LibIconKick();
    }

    void LibIconDiskKick()
    {
        if (_libIconDiskRunning || _libIconDiskQueue.Count == 0 || _libView != 2 || _libIcons == null) return;
        _ = LibIconDiskPump();
    }

    async Task LibIconDiskPump()
    {
        if (_libIconDiskRunning) return;
        _libIconDiskRunning = true;
        try
        {
            while (_libIconDiskQueue.Count > 0)
            {
                if (_libView != 2 || _libIcons == null || !GodotObject.IsInstanceValid(_libIcons)) break;
                var batch = new List<(string path, string key)>();
                while (batch.Count < LibIconDiskBatch && _libIconDiskQueue.Count > 0)
                {
                    var item = _libIconDiskQueue.Dequeue();
                    _libIconDiskQueued.Remove(item.key);
                    if (_libIconTex.ContainsKey(item.key) || _libIconDiskTried.Contains(item.key)) continue;
                    batch.Add(item);
                }
                if (batch.Count == 0) break;

                Image[] imgs;
                try
                {
                    imgs = await Task.Run(() =>
                    {
                        var a = new Image[batch.Count];
                        Parallel.For(0, batch.Count, i => a[i] = LibIconReadCache(batch[i].key));
                        return a;
                    });
                }
                catch (Exception ex)
                {
                    GD.Print($"[library] icon cache read: {ex.Message}");
                    imgs = new Image[batch.Count];
                }

                if (_libView != 2 || _libIcons == null || !GodotObject.IsInstanceValid(_libIcons)) break;   // left Icons view while reading
                for (int i = 0; i < batch.Count; i++)
                {
                    string path = batch[i].path, key = batch[i].key;
                    _libIconDiskTried.Add(key);
                    var img = imgs[i];
                    if (img != null && !img.IsEmpty())
                    {
                        LibIconStore(key, path, img);
                        LibIconApply(path);
                    }
                    else if (!_libIconTex.ContainsKey(key) && !_libIconFailed.Contains(key)) LibIconQueueRender(path);
                }

                var tree = GetTree();
                if (tree != null) await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
        }
        finally
        {
            _libIconDiskRunning = false;
            if (_libView == 2 && _libIconDiskQueue.Count > 0) LibIconDiskKick();
        }
    }

    static Image LibIconReadCache(string key)
    {
        try
        {
            string f = LibIconCacheFile(key);
            if (!File.Exists(f)) return null;
            var img = new Image();
            if (img.LoadPngFromBuffer(File.ReadAllBytes(f)) != Error.Ok || img.IsEmpty()) return null;
            return img;
        }
        catch { return null; }
    }

    Texture2D LibIconPlaceholder()
    {
        if (_libIconPlaceholder != null) return _libIconPlaceholder;
        var img = Image.CreateEmpty(64, 64, false, Image.Format.Rgba8);
        img.Fill(new Color(0.12f, 0.14f, 0.17f, 0.55f));
        var edge = new Color(0.35f, 0.42f, 0.5f, 0.8f);
        for (int x = 7; x < 57; x++) { img.SetPixel(x, 7, edge); img.SetPixel(x, 56, edge); }
        for (int y = 7; y < 57; y++) { img.SetPixel(7, y, edge); img.SetPixel(56, y, edge); }
        _libIconPlaceholder = ImageTexture.CreateFromImage(img);
        return _libIconPlaceholder;
    }

    string LibIconCacheNamespace => _libIconCacheNs ??= $"v2|{AppVersion}";

    string LibIconKey(string path)
    {
        int rot = LibRotOf(path);
        string extra = "";
        if (path.StartsWith("custom:"))
        {
            try { extra = "|" + File.GetLastWriteTimeUtc(path.Substring(7)).Ticks; } catch { }
        }
        return $"{LibIconCacheNamespace}|{rot}|{path}{extra}";
    }

    static string LibIconCacheFile(string key)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return System.IO.Path.Combine(LibIconCacheDir, Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + ".png");
    }

    void LibIconSetItem(string path, Texture2D tex)
    {
        if (_libIcons == null || !GodotObject.IsInstanceValid(_libIcons)) return;
        for (int i = 0; i < _libIconRows.Count && i < _libIcons.ItemCount; i++)
            if (string.Equals(_libIconRows[i].path, path, StringComparison.OrdinalIgnoreCase)) _libIcons.SetItemIcon(i, tex);
    }

    void LibIconApply(string path)
    {
        if (_libIcons == null || !_libIcons.Visible) return;
        string key = LibIconKey(path);
        if (!_libIconTex.TryGetValue(key, out var tex)) return;
        _libIconUse[key] = ++_libIconUseClock;
        LibIconSetItem(path, tex);
    }

    void LibIconRefresh(string path)
    {
        if (_libView != 2 || _libIcons == null || path == null) return;
        var tex = LibIconFor(path);
        LibIconSetItem(path, tex);
    }

    // Store an icon texture, keeping the total under LibIconTexMax. The grid can contain thousands of prefabs; leaving
    // every texture alive is what filled VRAM. Visible tiles are never evicted, so the user never sees a hole.
    Texture2D LibIconStore(string key, string path, Image img)
    {
        var tex = ImageTexture.CreateFromImage(img);
        _libIconTex[key] = tex;
        _libIconTexPath[key] = path;
        _libIconUse[key] = ++_libIconUseClock;
        LibIconTrimToBudget();
        return tex;
    }

    void LibIconTrimToBudget()
    {
        int over = _libIconTex.Count - LibIconTexMax;
        if (over <= 0) return;
        var drop = new List<string>();
        foreach (var kv in _libIconTex)
        {
            string p = _libIconTexPath.TryGetValue(kv.Key, out var pp) ? pp : null;
            if (p != null && _libIconVisible.Contains(p)) continue;
            drop.Add(kv.Key);
        }
        drop.Sort((a, b) => (_libIconUse.TryGetValue(a, out var ua) ? ua : 0).CompareTo(_libIconUse.TryGetValue(b, out var ub) ? ub : 0));
        for (int i = 0; i < over && i < drop.Count; i++) LibIconForget(drop[i]);
    }

    void LibIconForget(string key)
    {
        if (!_libIconTex.Remove(key)) return;
        _libIconUse.Remove(key);
        string path = _libIconTexPath.TryGetValue(key, out var p) ? p : null;
        _libIconTexPath.Remove(key);
        _libIconDiskTried.Remove(key);   // let a later scroll read it from the disk cache again
        if (path != null) LibIconSetItem(path, LibIconPlaceholder());
    }

    // Leave Icons view / hide the library: keep the disk cache, drop every icon texture and pending load.
    void LibIconTrimAll()
    {
        _libIconQueue.Clear();
        _libIconQueued.Clear();
        _libIconDiskQueue.Clear();
        _libIconDiskQueued.Clear();
        _libIconVisible.Clear();
        if (_libIcons != null && GodotObject.IsInstanceValid(_libIcons))
            for (int i = 0; i < _libIcons.ItemCount; i++) _libIcons.SetItemIcon(i, LibIconPlaceholder());
        _libIconTex.Clear();
        _libIconTexPath.Clear();
        _libIconUse.Clear();
        _libIconDiskTried.Clear();
    }

    void LibIconKick()
    {
        if (_libIconRunning || _libIconQueue.Count == 0 || _libView != 2 || _libIcons == null) return;
        _ = LibIconPump();
    }

    async Task LibIconPump()
    {
        if (_libIconRunning) return;
        _libIconRunning = true;
        try
        {
            while (_libIconQueue.Count > 0)
            {
                if (_libView != 2 || _libIcons == null || !GodotObject.IsInstanceValid(_libIcons)) break;
                string path = _libIconQueue.Dequeue();
                _libIconQueued.Remove(path);
                string key = LibIconKey(path);
                if (_libIconTex.ContainsKey(key) || _libIconFailed.Contains(key)) continue;

                Image img = null;
                try { img = await LibRenderIcon(path); }
                catch (Exception ex) { GD.Print($"[library] icon {path}: {ex.Message}"); }
                if (img != null && !img.IsEmpty())
                {
                    try
                    {
                        System.IO.Directory.CreateDirectory(LibIconCacheDir);
                        if (img.SavePng(LibIconCacheFile(key)) != Error.Ok) GD.Print($"[library] icon cache write failed for {path}");
                    }
                    catch (Exception ex) { GD.Print($"[library] icon cache: {ex.Message}"); }
                    if (_libView == 2 && _libIcons != null && GodotObject.IsInstanceValid(_libIcons))
                    {
                        LibIconStore(key, path, img);
                        LibIconApply(path);
                    }
                }
                else _libIconFailed.Add(key);

                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }
        finally
        {
            _libIconRunning = false;
            if (_libView == 2 && _libIconQueue.Count > 0) LibIconKick();
        }
    }

    async Task<Image> LibRenderIcon(string path)
    {
        if (_libIconVp == null) LibIconViewportBuild();
        if (_libIconVp == null || _libIconRoot == null || bundles == null) return null;
        LibIconClearRoot();
        _libIconRoot.RotationDegrees = new Vector3(0f, LibRotOf(path) * 90f, 0f);

        if (path.StartsWith("custom:"))
        {
            string file = path.Substring(7);
            var f = LoadCustomFile(file);
            if (f == null) return null;
            // Rendering another custom prefab's icon must not steal the block grades of the group the user has armed:
            // CustomGroupMembers fills _customGrades (CustomBlocks.cs), so snapshot it for the build and put it back.
            var savedGrades = _customGrades.ToDictionary(kv => kv.Key, kv => kv.Value);
            try
            {
                var members = CustomGroupMembers(f);   // CustomBlocks.cs: prefabs + building blocks
                CbeFilterGroup(members, System.IO.Path.GetFileNameWithoutExtension(file));
                PlaceWarmPaths(members.Select(e => pool?.TryGet(e.id)));
                var holder = new Node3D { Name = "IconCustom" };
                _libIconRoot.AddChild(holder);
                foreach (var e in members)
                {
                    string p = pool?.TryGet(e.id);
                    var go = p == null ? null : bundles.ResolveGameObject(p);
                    if (go == null) continue;
                    var node = PlaceCustomMember(go, p, CustomMemberLocal(e), e);
                    if (node != null) holder.AddChild(node);
                }
                var extras = CustomExtrasNode(f, false);   // CustomPreview.cs
                if (extras != null) holder.AddChild(extras);
                HideGizmoBits(holder);
            }
            finally
            {
                _customGrades.Clear();
                foreach (var kv in savedGrades) _customGrades[kv.Key] = kv.Value;
            }
        }
        else
        {
            var go = bundles.ResolveGameObject(path);
            if (go == null) return null;
            var node = PlacePrefab(go, path, Vector3.Zero, 0f);
            if (node == null) return null;
            _libIconRoot.AddChild(node);
        }

        if (_libIconRoot.GetChildCount() == 0) return null;
        if (!LibIconFrame()) { LibIconClearRoot(); return null; }
        Image img = null;
        for (int i = 0; i < 2; i++)
        {
            _libIconVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        }
        try { img = _libIconVp.GetTexture()?.GetImage(); } catch (Exception ex) { GD.Print($"[library] icon capture: {ex.Message}"); }
        LibIconClearRoot();
        if (img == null || img.IsEmpty()) return null;
        img.Convert(Image.Format.Rgba8);
        return img;
    }

    void LibIconViewportBuild()
    {
        if (_libIconVp != null) return;
        _libIconVp = new SubViewport
        {
            Name = "LibraryIconVp", Size = new Vector2I(LibIconRenderedPx, LibIconRenderedPx), TransparentBg = true, OwnWorld3D = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled, Msaa3D = Viewport.Msaa.Msaa2X, UseDebanding = true,
            HandleInputLocally = false, GuiDisableInput = true,
        };
        AddChild(_libIconVp);
        var penv = new WorldEnvironment();
        penv.Environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0f, 0f, 0f, 0f),
            AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.72f, 0.75f, 0.8f), AmbientLightEnergy = 0.8f,
        };
        _libIconVp.AddChild(penv);
        _libIconVp.AddChild(new DirectionalLight3D { Name = "Sun", RotationDegrees = new Vector3(-55f, 30f, 0f), LightEnergy = 1.0f });
        _libIconVp.AddChild(new DirectionalLight3D { Name = "Fill", RotationDegrees = new Vector3(-20f, -140f, 0f), LightEnergy = 0.4f });
        _libIconRoot = new Node3D { Name = "IconRoot" };
        _libIconVp.AddChild(_libIconRoot);
        _libIconCam = new Camera3D { Name = "IconCam", Current = true, Near = 0.02f, Far = 20000f, Fov = 40f };
        _libIconVp.AddChild(_libIconCam);
    }

    void LibIconClearRoot()
    {
        if (_libIconRoot == null) return;
        foreach (var c in _libIconRoot.GetChildren().ToList()) { _libIconRoot.RemoveChild(c); c.Free(); }
    }

    bool LibIconFrame()
    {
        var pts = new List<Vector3>();
        void Collect(Node n)
        {
            if (IsGizmoNode(n)) return;
            if (n is MeshInstance3D mi && mi.Mesh != null)
            {
                var b = mi.Mesh.GetAabb();
                for (int k = 0; k < 8; k++) pts.Add(mi.GlobalTransform * b.GetEndpoint(k));
            }
            foreach (var ch in n.GetChildren()) Collect(ch);
        }
        Collect(_libIconRoot);
        if (pts.Count == 0) return false;

        var lo = pts.Aggregate((a, p) => a.Min(p));
        var hi = pts.Aggregate((a, p) => a.Max(p));
        var c = (lo + hi) * 0.5f;
        var dir = new Vector3(0.5f, 0.65f, 0.5f).Normalized();
        var basis = Basis.LookingAt(-dir, Vector3.Up);
        float t = Mathf.Tan(Mathf.DegToRad(_libIconCam.Fov * 0.5f)) * 0.80f;
        float d = 0.2f;
        foreach (var p in pts)
        {
            var q = basis.Inverse() * (p - c);
            d = Mathf.Max(d, Mathf.Max(q.Z + Mathf.Abs(q.X) / t, q.Z + Mathf.Abs(q.Y) / t));
        }
        _libIconCam.GlobalTransform = new Transform3D(basis, c + dir * (d * 1.03f));
        return true;
    }

    // ------------------------------------------------------------------ preview rotation

    static string LibRotKey(string path) => path ?? "";

    int LibRotOf(string path)
    {
        if (string.IsNullOrEmpty(path) || !_libRot.TryGetValue(LibRotKey(path), out int r)) return 0;
        return ((r % 4) + 4) % 4;
    }

    void LibRotatePreview()
    {
        string p = _previewPath;
        if (string.IsNullOrEmpty(p)) { if (_status != null) _status.Text = "Select a prefab to rotate its preview."; return; }
        int r = (LibRotOf(p) + 1) % 4;
        _libRot[LibRotKey(p)] = r;
        SavePrefs();
        if (p.StartsWith("custom:")) UpdateCustomPreview();
        else UpdatePreview(p);
        LibIconRefresh(p);
        LibPreviewRotSync();
        if (_status != null) _status.Text = $"preview rotation {r * 90}° — remembered for this prefab (also used by its icon)";
        GD.Print($"[library] preview rotation {p} = {r * 90}°");
    }

    void LibPreviewRotSync()
    {
        if (_previewRotBtn == null) return;
        int r = LibRotOf(_previewPath);
        _previewRotBtn.Disabled = string.IsNullOrEmpty(_previewPath);
        _previewRotBtn.TooltipText = string.IsNullOrEmpty(_previewPath)
            ? "Select a prefab to rotate its preview."
            : $"Rotate the preview 90° clockwise (now {r * 90}°). The rotation is remembered for this prefab and used by its icon.";
    }

    void LibRotLoadPrefs(ConfigFile cf)
    {
        _libRot.Clear();
        try
        {
            using var doc = JsonDocument.Parse((string)cf.GetValue("library", "previewRotations", "{}"));
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.TryGetInt32(out int r)) _libRot[p.Name] = ((r % 4) + 4) % 4;
        }
        catch (Exception) { }
    }

    void LibRotSavePrefs(ConfigFile cf) => cf.SetValue("library", "previewRotations", JsonSerializer.Serialize(_libRot));
}
