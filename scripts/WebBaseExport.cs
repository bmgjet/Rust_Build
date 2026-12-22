using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// File ▸ Export ▸ Web View of Player Bases (3D HTML)…: the player bases of a server save (.sav, SaveEdit.cs) on the open map,
// each as a web page of the Web View of Selection exporter (WebPrefabExport.cs) you can walk through:
//   • the bases: entities sharing a building id (decayEntity.buildingID) with at least one building block, their children
//     (locks, attachments) and the player-owned entities without a building id that stand inside them (signs, lights…),
//     listed biggest first (or by owner: the most common owner steam id, with the name from the server's databases);
//   • each one is promoted to real editor nodes (SavPromote) so it draws as in the editor: blocks in their grade with the
//     building skin (baseEntity.skinid) and wallpapers (buildingBlock.wallpaperID / wallpaperID2) through BuildingSkins.cs,
//     sign and photo pictures from the server's sv.files through the sign preview (MapExt.cs);
//   • what it is built in: an iceberg it touches is exported whole; a base under the ground takes the map prefabs it is
//     built into and everything joined to them (the dungeon, its manhole / entrance) and the ground patch;
//   • doors open and close in the page (the game's own open animation, DoorClips.cs).
public partial class Main
{
    string _wbLast;
    sealed class WbBase
    {
        public uint Id; public readonly List<SavView> Roots = new(); public int Blocks, Ents; public ulong Owner; public string OwnerName;
        public Aabb Box; public bool Underground, Iceberg; public CheckBox Check;
        public string Label => (string.IsNullOrEmpty(OwnerName) ? (Owner != 0 ? Owner.ToString() : "no owner") : $"{OwnerName} ({Owner})");
    }

    Button _wbExportBtn;
    PanelContainer _wbPanel; VBoxContainer _wbList; OptionButton _wbSort, _wbDetail; HSlider _wbSize; Label _wbSizeLbl, _wbStatus, _wbInfo; CheckBox _wbNormals;
    FileDialog _wbFileDlg, _wbDirDlg; readonly List<WbBase> _wbBases = new(); SavFile _wbScanned; Godot.Timer _wbPoll;

    void OpenWebBaseExport()
    {
        if (_world == null) { Notify("Open a map first", LogWarn); return; }
        if (_wbPanel == null) WbBuildPanel();
        _wbPanel.Visible = true; _wbPanel.MoveToFront();
        WbRefresh();
    }

    void WbBuildPanel()
    {
        _wbPanel = new PanelContainer { Name = "WebBaseExport", Visible = false };
        var vs = GetViewport().GetVisibleRect().Size;
        _wbPanel.Position = new Vector2(Mathf.Max(0, vs.X * 0.5f - 260), 100);
        var v = new VBoxContainer(); v.AddThemeConstantOverride("separation", 6);
        Label L(string t, float a = 1f) { var l = new Label { Text = t, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(500, 0) }; if (a < 1f) l.Modulate = new Color(1, 1, 1, a); return l; }
        v.AddChild(L("Player bases from the server's save file (.sav) as 3D web pages you can walk through: blocks in their grade, skins and wallpapers, doors that open, signs, turrets and everything inside. A base on an iceberg takes the iceberg, one under the ground takes the dungeon and its entrance.", 0.8f));
        _wbInfo = L("", 0.9f); v.AddChild(_wbInfo);
        var top = new HBoxContainer();
        var open = new Button { Text = "Open .sav…", FocusMode = Control.FocusModeEnum.None, TooltipText = "The save of the server that uses the open map (File ▸ Server Save opens it the same way)" };
        open.Pressed += SavOpenDialog;
        top.AddChild(open);
        top.AddChild(new Label { Text = "  Order:" });
        _wbSort = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wbSort.AddItem("Biggest first"); _wbSort.AddItem("By owner");
        _wbSort.ItemSelected += _ => WbFillList();
        top.AddChild(_wbSort);
        var all = new Button { Text = "All", FocusMode = Control.FocusModeEnum.None }; all.Pressed += () => { foreach (var b in _wbBases) if (b.Check != null) b.Check.ButtonPressed = true; WbCount(); };
        var none = new Button { Text = "None", FocusMode = Control.FocusModeEnum.None }; none.Pressed += () => { foreach (var b in _wbBases) if (b.Check != null) b.Check.ButtonPressed = false; WbCount(); };
        top.AddChild(all); top.AddChild(none);
        v.AddChild(top);
        var sc = new ScrollContainer { CustomMinimumSize = new Vector2(500, 260), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _wbList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sc.AddChild(_wbList); v.AddChild(sc);
        HBoxContainer Row(string t, Control c, string tip) { var r = new HBoxContainer(); r.AddChild(new Label { Text = t, CustomMinimumSize = new Vector2(130, 0), TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill; c.TooltipText = tip; r.AddChild(c); return r; }
        var sr = new HBoxContainer();
        _wbSize = new HSlider { MinValue = 1, MaxValue = 20, Step = 0.5, Value = 20, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(150, 0) };
        _wbSizeLbl = new Label { Text = "20 MB", CustomMinimumSize = new Vector2(50, 0) };
        _wbSize.ValueChanged += x => _wbSizeLbl.Text = $"{x:0.#} MB";
        sr.AddChild(_wbSize); sr.AddChild(_wbSizeLbl);
        v.AddChild(Row("Size limit", sr, "Each page is made to fit this: the textures are made smaller (and, if that is not enough, the model less detailed) until it does."));
        _wbDetail = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _wbDetail.AddItem("Full (closest LOD)"); _wbDetail.AddItem("High"); _wbDetail.AddItem("Medium"); _wbDetail.AddItem("Low"); _wbDetail.Selected = 0;
        v.AddChild(Row("Model detail", _wbDetail, "Which level of detail of the game's meshes to use (Full: as the editor shows them from close by)."));
        _wbNormals = new CheckBox { Text = "Normal maps (surface detail)", ButtonPressed = true, FocusMode = Control.FocusModeEnum.None };
        v.AddChild(_wbNormals);
        _wbStatus = L("", 0.75f); v.AddChild(_wbStatus);
        var bx = new HBoxContainer(); bx.AddThemeConstantOverride("separation", 6);
        var b = _wbExportBtn = new Button { Text = "Export…", FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        b.Pressed += WbExportDialog;
        bx.AddChild(b); bx.AddChild(WebEmbedButton(() => _wbLast));
        v.AddChild(bx);
        _wbPanel.AddChild(v);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_wbPanel);
        MakeFloating(_wbPanel, "Export Web View of Player Bases (3D HTML)", 520, 0);
        // a save opened from the button (or File ▸ Server Save) is scanned as soon as it is there
        _wbPoll = new Godot.Timer { WaitTime = 0.5, Autostart = true };
        _wbPoll.Timeout += () => { if (_wbPanel.Visible && _sav != _wbScanned) WbRefresh(); };
        _wbPanel.AddChild(_wbPoll);
    }

    void WbRefresh()
    {
        if (_wbInfo == null) return;
        if (_sav == null) { _wbScanned = null; _wbBases.Clear(); WbFillList(); _wbInfo.Text = "No server save open: click Open .sav… and pick the save of the server that uses this map."; return; }
        if (_sav != _wbScanned) { _wbScanned = _sav; WbScan(); }
        WbFillList();
    }

    // ---- the bases of the save ----

    static bool WbSkip(SaveEntity e) => e.Deleted || e.IsPlayer || e.Category is SaveCategory.Corpse or SaveCategory.System or SaveCategory.Player or SaveCategory.Npc or SaveCategory.Animal;

    void WbScan()
    {
        _wbBases.Clear();
        var byId = new Dictionary<uint, WbBase>();
        foreach (var v in _savV)
        {
            var e = v.E;
            if (e.Parent != null || e.BuildingId == 0 || WbSkip(e)) continue;
            if (!byId.TryGetValue(e.BuildingId, out var b)) byId[e.BuildingId] = b = new WbBase { Id = e.BuildingId };
            b.Roots.Add(v);
        }
        foreach (var b in byId.Values)
        {
            var blocks = b.Roots.Where(r => r.E.IsBlock).ToList();
            if (blocks.Count == 0) continue;
            b.Blocks = blocks.Count;
            var box = new Aabb(blocks[0].World.Origin, Vector3.Zero);
            foreach (var r in blocks) box = box.Expand(r.World.Origin);
            b.Box = box.Grow(3f);
            _wbBases.Add(b);
        }
        // player-owned entities without a building id inside a base (signs, lights, deployables placed outside building privilege)
        const float Cell = 32f;
        var grid = new Dictionary<(int, int), List<WbBase>>();
        foreach (var b in _wbBases)
            for (int x = (int)MathF.Floor(b.Box.Position.X / Cell); x <= (int)MathF.Floor(b.Box.End.X / Cell); x++)
                for (int z = (int)MathF.Floor(b.Box.Position.Z / Cell); z <= (int)MathF.Floor(b.Box.End.Z / Cell); z++)
                {
                    if (!grid.TryGetValue((x, z), out var l)) grid[(x, z)] = l = new List<WbBase>();
                    l.Add(b);
                }
        foreach (var v in _savV)
        {
            var e = v.E;
            if (e.Parent != null || e.BuildingId != 0 || WbSkip(e) || e.Ownership != SaveOwnership.Player) continue;
            var o = v.World.Origin;
            if (!grid.TryGetValue(((int)MathF.Floor(o.X / Cell), (int)MathF.Floor(o.Z / Cell)), out var l)) continue;
            var b = l.FirstOrDefault(x => x.Box.Grow(1f).HasPoint(o));
            b?.Roots.Add(v);
        }
        var icebergs = instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").Contains("iceberg", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var b in _wbBases)
        {
            int n = 0; void Count(SaveEntity e) { n++; foreach (var c in e.Children) if (!c.Deleted) Count(c); }
            foreach (var r in b.Roots) Count(r.E);
            b.Ents = n;
            var owners = new Dictionary<ulong, int>();
            void Own(SaveEntity e) { if (SaveClassify.IsSteamId(e.OwnerId)) owners[e.OwnerId] = owners.GetValueOrDefault(e.OwnerId) + 1; foreach (var c in e.Children) Own(c); }
            foreach (var r in b.Roots) Own(r.E);
            b.Owner = owners.Count > 0 ? owners.OrderByDescending(k => k.Value).First().Key : 0;
            b.OwnerName = SavPlayerName(b.Owner);
            var c = b.Box.GetCenter();
            b.Underground = _heightRaw != null && b.Box.End.Y < HeightAt(c.X, c.Z) + 1f;
            b.Iceberg = icebergs.Any(i => i.Node.GlobalPosition.DistanceTo(c) < 400f && WbInstBox(i) is Aabb ib && ib.Grow(5f).Intersects(b.Box));
        }
        if (_wbInfo != null) _wbInfo.Text = $"{System.IO.Path.GetFileName(_savPath)}: {_wbBases.Count} bases ({_wbBases.Sum(b => b.Blocks):N0} building blocks).";
    }

    void WbFillList()
    {
        if (_wbList == null) return;
        var keep = new HashSet<uint>(_wbBases.Where(b => b.Check != null && b.Check.ButtonPressed).Select(b => b.Id));
        foreach (var c in _wbList.GetChildren()) { _wbList.RemoveChild(c); c.QueueFree(); }
        IEnumerable<WbBase> list = _wbSort != null && _wbSort.Selected == 1
            ? _wbBases.OrderBy(b => b.Owner == 0 ? 1 : 0).ThenBy(b => b.OwnerName ?? "~").ThenBy(b => b.Owner).ThenByDescending(b => b.Blocks)
            : _wbBases.OrderByDescending(b => b.Blocks).ThenByDescending(b => b.Ents);
        foreach (var b in list)
        {
            var c = b.Box.GetCenter();
            string where = b.Iceberg ? " · on an iceberg" : b.Underground ? " · underground" : "";
            b.Check = new CheckBox { Text = $"{b.Blocks:N0} blocks, {b.Ents:N0} parts · {b.Label} · {GridRef(c.X, c.Z)}{where}", ButtonPressed = keep.Contains(b.Id), FocusMode = Control.FocusModeEnum.None,
                TooltipText = $"Building {b.Id} at {c.X:0}, {-c.Z:0} (game x, z), {b.Box.Size.X:0} × {b.Box.Size.Z:0} m" };
            b.Check.Toggled += _ => WbCount();
            _wbList.AddChild(b.Check);
        }
        WbCount();
    }

    string GridRef(float x, float z)
    {
        int cells = Math.Max(1, (int)Math.Floor(_heightSize / RmGridCell + 0.001f)); float cs = _heightSize / cells, half = _heightSize * 0.5f;
        int gx = (int)MathF.Floor((x + half) / cs), gy = (int)MathF.Floor((z + half) / cs);
        if (gx < 0 || gy < 0 || gx >= cells || gy >= cells) return "outside";
        string t = ""; int k = gx + 1; while (k > 0) { k--; t = (char)('A' + k % 26) + t; k /= 26; }
        return t + gy;
    }

    void WbCount() { int ticked = _wbBases.Count(x => x.Check != null && x.Check.ButtonPressed); if (_wbExportBtn != null) _wbExportBtn.Text = ticked <= 1 ? "Export…" : $"Export {ticked} bases…"; if (_wbStatus != null) { int n = _wbBases.Count(b => b.Check != null && b.Check.ButtonPressed); _wbStatus.Text = n == 0 ? "Tick the bases to export." : $"{n} base{(n == 1 ? "" : "s")} ticked: one .html file each."; } }

    // world bounds of a map prefab (its drawn meshes)
    readonly Dictionary<Inst, Aabb?> _wbBoxCache = new();
    Aabb? WbInstBox(Inst i)
    {
        if (_wbBoxCache.TryGetValue(i, out var c)) return c;
        Aabb? box = null;
        if (InstAlive(i) && i.Node.IsInsideTree())
            foreach (var mi in i.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(i.Node as MeshInstance3D))
            {
                if (mi?.Mesh == null || (mi.Layers & 1u) == 0) continue;
                var ab = mi.GlobalTransform * mi.Mesh.GetAabb();
                box = box is Aabb b0 ? b0.Merge(ab) : ab;
            }
        _wbBoxCache[i] = box;
        return box;
    }

    // map prefabs a base is built in: the iceberg it touches, or (under the ground) the prefabs it is in and all joined to them
    List<Inst> WbContext(WbBase b)
    {
        var res = new List<Inst>();
        var c = b.Box.GetCenter();
        var near = instances.Where(i => InstAlive(i) && i.Node.IsInsideTree() && i.Node.GlobalPosition.DistanceTo(c) < 450f).ToList();
        if (b.Iceberg)
            res.AddRange(near.Where(i => (InstPath(i) ?? "").Contains("iceberg", StringComparison.OrdinalIgnoreCase) && WbInstBox(i) is Aabb ib && ib.Grow(5f).Intersects(b.Box)));
        if (b.Underground)
        {
            var cand = new List<(Inst i, Aabb box)>();
            foreach (var i in near)
            {
                string ip = (InstPath(i) ?? "").ToLowerInvariant();
                if (ip.Contains("/autospawn/resource/") || ip.Contains("/autospawn/collectable/") || ip.Contains("/autospawn/decor/") || ip.Contains("/foliage/") || ip.Contains("/trees/")) continue;   // vegetation and rocks on the ground above it
                if (WbInstBox(i) is not Aabb ib || ib.Size.Length() > 700f) continue;
                var ic = ib.GetCenter();
                if (ib.Position.Y > HeightAt(ic.X, ic.Z) - 0.5f) continue;   // only what reaches under the ground (dungeon cells, the entrance shaft)
                cand.Add((i, ib));
            }
            var inSet = new HashSet<Inst>(); var queue = new Queue<Aabb>();
            foreach (var (i, ib) in cand) if (ib.Grow(4f).Intersects(b.Box) && inSet.Add(i)) { res.Add(i); queue.Enqueue(ib); }
            while (queue.Count > 0 && res.Count < 2500)
            {
                var q = queue.Dequeue().Grow(1.5f);
                foreach (var (i, ib) in cand) if (!inSet.Contains(i) && ib.Intersects(q) && inSet.Add(i)) { res.Add(i); queue.Enqueue(ib); }
            }
        }
        return res;
    }

    // ---- export ----

    void WbExportDialog()
    {
        var sel = _wbBases.Where(b => b.Check != null && b.Check.ButtonPressed).ToList();
        if (sel.Count == 0) { WbCount(); Notify("Tick a base first", LogWarn); return; }
        if (sel.Count == 1)
        {
            if (_wbFileDlg == null)
            {
                _wbFileDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Export web view of the base (HTML)", OkButtonText = "Export", Filters = new[] { "*.html ; Web page" } };
                _wbFileDlg.FileSelected += f => WbExportUi(_wbBases.Where(b => b.Check != null && b.Check.ButtonPressed).Take(1).ToList(), f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? f : f + ".html", null);
                AddChild(_wbFileDlg);
            }
            _wbFileDlg.CurrentFile = WbFileName(sel[0]);
            _wbFileDlg.PopupCenteredRatio(0.7f);
            return;
        }
        if (_wbDirDlg == null)
        {
            _wbDirDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, Title = "Folder for the base pages", OkButtonText = "Export here" };
            _wbDirDlg.DirSelected += d => WbExportUi(_wbBases.Where(b => b.Check != null && b.Check.ButtonPressed).ToList(), null, d);
            AddChild(_wbDirDlg);
        }
        _wbDirDlg.PopupCenteredRatio(0.7f);
    }

    static string WbSafe(string s) => new string((s ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_').ToArray()).Trim('_');
    string WbFileName(WbBase b) { string o = WbSafe(b.OwnerName); return $"base_{(o.Length > 0 ? o.ToLowerInvariant() + "_" : b.Owner != 0 ? b.Owner + "_" : "")}{b.Id}_3d.html"; }

    async void WbExportUi(List<WbBase> sel, string file, string dir)
    {
        if (_world == null || _sav == null || BusyActive || sel.Count == 0) return;
        var bz = BusyBegin("Exporting player bases", cancellable: true);
        var done = new List<string>(); string last = "";
        try
        {
            for (int k = 0; k < sel.Count; k++)
            {
                bz.Token.ThrowIfCancellationRequested();
                var b = sel[k];
                string path = file ?? System.IO.Path.Combine(dir, WbFileName(b));
                string pre = sel.Count > 1 ? $"base {k + 1} of {sel.Count}: " : "";
                last = await WbExportOne(b, path, (float)_wbSize.Value, Mathf.Clamp(_wbDetail.Selected, 0, 3), _wbNormals.ButtonPressed, bz.Token, s => BusyReport(bz, (k + 0.5f) / sel.Count, pre + s));
                done.Add(last); if (last.StartsWith("saved")) _wbLast = path;
                GD.Print("[webbase] " + last);
            }
        }
        catch (OperationCanceledException) { last = "export cancelled"; }
        catch (Exception e) { last = "export failed: " + e.Message; GD.PrintErr(e); }
        finally { BusyEnd(bz); }
        string r = done.Count > 1 ? $"saved {done.Count} base pages in {dir}" + (last.StartsWith("saved") ? "" : "; " + last) : last;
        if (_wbStatus != null) _wbStatus.Text = done.Count > 1 ? r + "\n" + string.Join("\n", done.Select(x => x.Split(" (")[0])) : r;
        Notify(r, r.StartsWith("saved") ? LogNotice : LogWarn);
    }

    /// <summary>One base: promoted to editor nodes with skins, wallpapers and sign pictures, then written like a selection.</summary>
    async Task<string> WbExportOne(WbBase b, string path, float limitMb, int detail, bool normals, System.Threading.CancellationToken ct, Action<string> report)
    {
        report?.Invoke("building the base"); await ToSignal(GetTree(), "process_frame");
        var all = new List<SavView>();
        void Gather(SavView v) { all.Add(v); foreach (var c in v.E.Children) if (!c.Deleted && _savOf.TryGetValue(c, out var cv)) Gather(cv); }
        int n = 0;
        foreach (var r in b.Roots)
        {
            if (!r.Promoted) SavPromote(r);
            Gather(r);
            if (++n % 40 == 0) { ct.ThrowIfCancellationRequested(); report?.Invoke($"building the base {n * 100 / b.Roots.Count} %"); await ToSignal(GetTree(), "process_frame"); }
        }
        foreach (var v in all) if (v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot)) v.Pivot.Visible = true;
        // building skins and wallpapers (BuildingSkins.cs) and sign pictures (MapExt.cs) as the server has them
        int skins = 0, pics = 0;
        foreach (var v in all)
        {
            if (v.Pivot == null || !GodotObject.IsInstanceValid(v.Pivot)) continue;
            try
            {
                if (v.E.IsBlock && WbSkinRec(v.E) is BsRec rec && !rec.Empty && v.Pivot.GetChildren().OfType<Node3D>().FirstOrDefault(x => x.HasMeta("sav_grade")) is Node3D vis && !vis.HasMeta("wb_skin"))
                {
                    var go = v.E.Path != null ? ResolveDataGo(v.E.Path) : null;
                    if (go != null)
                    {
                        var old = vis.GetNodeOrNull("BlockSkin");
                        if (old != null) { vis.RemoveChild(old); old.QueueFree(); }
                        _bsByNode[vis] = rec;
                        var gp = vis.GlobalPosition; BeginInstanceBiome(gp.X, gp.Z);
                        AddBlockSkin(vis, go, v.E.Path, v.E.Grade);
                        _bsByNode.Remove(vis);
                        vis.SetMeta("wb_skin", true); skins++;
                    }
                }
                if (_savSrv != null && v.Ins != null && !v.Pivot.HasMeta("wb_pics"))
                {
                    var files = _savSrv.FilesOf(v.E.Uid).Where(f => f.type <= 1).ToList();
                    var pi = files.Count > 0 && v.E.Path != null ? PaintableInfo(v.E.Path) : null;
                    if (pi != null && pi.Sources.Count > 0)
                    {
                        var er = new ExtRec();
                        foreach (var (_, _, part, data) in files)
                        {
                            var src = pi.Sources[Math.Clamp(part, 0, pi.Sources.Count - 1)];
                            var t = ExtImportImage(data, "sign", Math.Max(16, src.W), Math.Max(16, src.H), "stretch", out _);
                            if (t != null) { t.Slot = part; er.Textures.Add(t); }
                        }
                        if (er.Textures.Count > 0)
                        {
                            _ext[v.Ins] = er; ExtApplyPreview(v.Ins); _ext.Remove(v.Ins);   // the preview only: never written to the map
                            v.Pivot.SetMeta("wb_pics", true); pics++;
                        }
                    }
                }
            }
            catch (Exception ex) { GD.PrintErr($"[webbase] {v.E.Path}: {ex.Message}"); }
        }
        // textures still decoding (normal maps): a moment for them
        for (int w = 0; w < 300 && _normalPending > 0; w++) await ToSignal(GetTree(), "process_frame");
        for (int w = 0; w < 4; w++) await ToSignal(GetTree(), "process_frame");
        var ctx = WbContext(b);
        var targets = all.Where(v => v.Ins != null && v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot) && v.E.Parent == null).Select(v => v.Ins).Concat(ctx).ToList();
        string title = "Base of " + (string.IsNullOrEmpty(b.OwnerName) ? (b.Owner != 0 ? b.Owner.ToString() : $"building {b.Id}") : b.OwnerName);
        string sub = $"{b.Blocks:N0} blocks · {GridRef(b.Box.GetCenter().X, b.Box.GetCenter().Z)}" + (b.Iceberg ? " · iceberg" : b.Underground ? " · underground" : "");
        string r2 = await WpExport(path, targets, limitMb, detail, normals, true, ct, report, title, true, sub, b.Box, b.Underground);   // orbit the base itself; under the ground: ground hidden at first
        return r2.StartsWith("saved") ? r2.Replace(" MB (", $" MB ({b.Ents:N0} parts, {skins} skinned blocks, {pics} pictures{(ctx.Count > 0 ? $", {ctx.Count} map prefabs it is built in" : "")}; ") : r2;
    }

    // building skin + wallpapers of a saved block (BsRec: W0 / W1 = wallpaper skin of the soft / hard side, -1 = none)
    static BsRec WbSkinRec(SaveEntity e)
    {
        var r = new BsRec { Skin = e.SkinId };
        try
        {
            var bb = e.Tree.Sub("buildingBlock");
            if (bb != null)
            {
                long Side(string id, string hp) { ulong w = bb.GetU64(id); float h = bb.GetFloat(hp, -1f); return w != 0 || h > 0f ? (long)w : -1; }
                r.W0 = Side("wallpaperID", "wallpaperHealth"); r.W1 = Side("wallpaperID2", "wallpaperHealth2");
            }
        }
        catch { }
        return r;
    }
}
