using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.Save;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Server Save ▸ Check against map: what the map edits broke for the save — entities now inside the terrain, under water,
// floating, player buildings inside a monument, outside the map, prefabs the game no longer has, children whose parent
// is gone. Select / focus / drop to ground / delete from the list (undoable).
public partial class Main
{
    sealed class SavIssue { public SavView V; public string Kind, Detail; }
    readonly List<SavIssue> _savIssues = new();
    PanelContainer _savCheckPanel; ItemList _savCheckList; Label _savCheckInfo;
    Func<SavView, bool> _savCheckOnly;   // SaveRegenUi: check only these entities

    static readonly HashSet<SaveCategory> SavGroundCats = new() { SaveCategory.Tree, SaveCategory.Bush, SaveCategory.Ore, SaveCategory.Log, SaveCategory.Collectible, SaveCategory.Plant };

    public List<string> SavCheck()
    {
        _savIssues.Clear();
        if (_sav == null) return new List<string>();
        SavSyncTransforms();
        float half = _heightSize * 0.5f;
        // boxes of the map's prefabs (rocks, cliffs, monuments) on a 64 m grid: things resting on them are not floating
        var grid = new Dictionary<(int, int), List<(Aabb box, bool monument)>>();
        var monMeshes = new Dictionary<(int, int), List<Aabb>>();   // monuments: their mesh boxes (the whole box has lots of open ground)
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !InstanceAabb(ins, out var bb) || bb.Size.LengthSquared() < 1f) continue;
            string ip = InstPath(ins) ?? "";
            bool mon = ip.Contains("/monument/", StringComparison.OrdinalIgnoreCase) && !ip.Contains("cave", StringComparison.OrdinalIgnoreCase);   // players may build in caves
            if (mon && InstGeoOf(ins) is InstGeo g && g.Box != null)
                for (int bi = 0; bi < g.Box.Length; bi++)
                {
                    if (g.NoPick != null && g.NoPick[bi]) continue;
                    var mb = g.Box[bi];
                    if (!mb.HasVolume() || mb.Size.X > 400f || mb.Size.Z > 400f) continue;   // terrain-sized blend meshes are not buildings
                    for (int gx = (int)Mathf.Floor(mb.Position.X / 64f); gx <= (int)Mathf.Floor(mb.End.X / 64f); gx++)
                        for (int gz = (int)Mathf.Floor(mb.Position.Z / 64f); gz <= (int)Mathf.Floor(mb.End.Z / 64f); gz++)
                        { if (!monMeshes.TryGetValue((gx, gz), out var ml)) monMeshes[(gx, gz)] = ml = new(); ml.Add(mb); }
                }
            for (int gx = (int)Mathf.Floor(bb.Position.X / 64f); gx <= (int)Mathf.Floor(bb.End.X / 64f); gx++)
                for (int gz = (int)Mathf.Floor(bb.Position.Z / 64f); gz <= (int)Mathf.Floor(bb.End.Z / 64f); gz++)
                {
                    if (!grid.TryGetValue((gx, gz), out var l)) grid[(gx, gz)] = l = new();
                    l.Add((bb, mon));
                }
        }
        bool InMapPrefab(Vector3 p, out bool monument)
        {
            monument = false; bool any = false;
            if (!grid.TryGetValue(((int)Mathf.Floor(p.X / 64f), (int)Mathf.Floor(p.Z / 64f)), out var l)) return false;
            foreach (var (b, mon) in l) if (b.Grow(1f).HasPoint(p)) any = true;
            if (any && monMeshes.TryGetValue(((int)Mathf.Floor(p.X / 64f), (int)Mathf.Floor(p.Z / 64f)), out var ml))
                foreach (var mb in ml) if (mb.Grow(0.25f).HasPoint(p)) { monument = true; break; }
            return any;
        }
        var monBuildings = new HashSet<uint>();   // one row per building
        void Add(SavView v, string kind, string detail) => _savIssues.Add(new SavIssue { V = v, Kind = kind, Detail = detail });
        foreach (var v in _savV)
        {
            var e = v.E;
            if (e.Deleted || e.Category == SaveCategory.System) continue;
            if (_savCheckOnly != null && !_savCheckOnly(v)) continue;
            if (e.Path == null) Add(v, "Prefab no longer in the game", $"prefab id {e.PrefabId}");
            if (e.ParentUid != 0 && (e.Parent == null || e.Parent.Deleted)) Add(v, "Orphaned child", $"parent {e.ParentUid} is not in the save");
            if (e.Parent != null || e.ParentUid != 0 || e.Category is SaveCategory.HeldItem) continue;
            var p = v.Pivot != null && GodotObject.IsInstanceValid(v.Pivot) ? v.Pivot.GlobalPosition : v.World.Origin;
            if (Mathf.Abs(p.X) > half || Mathf.Abs(p.Z) > half)
            {   // the deep sea (islands, palms, ghost ships) lies outside the map on purpose; players' things there usually do not
                if (e.Ownership == SaveOwnership.Player && e.Category is not (SaveCategory.Vehicle or SaveCategory.Player or SaveCategory.Corpse)) Add(v, "Outside the map", $"at {p.X:F0}, {-p.Z:F0}");
                continue;
            }
            float h = SavGround(p.X, p.Z), up = p.Y - h;
            bool onMap = InMapPrefab(p, out bool inMon);
            bool player = e.Ownership == SaveOwnership.Player;
            bool foundation = e.IsBlock && (e.Path ?? "").Contains("foundation");
            if (player && inMon && (e.IsBlock || e.Category is SaveCategory.Deployable or SaveCategory.Storage or SaveCategory.Electrical) && (e.BuildingId == 0 || monBuildings.Add(e.BuildingId)))
                Add(v, "Inside a monument", e.BuildingId != 0 ? $"building {e.BuildingId}: {_savV.Count(x => !x.E.Deleted && x.E.BuildingId == e.BuildingId)} parts" : "deployable");
            if (e.Category == SaveCategory.MapEntity && !onMap && up > 200f) continue;   // dungeons the server builds high in the sky
            if (e.Category == SaveCategory.MapEntity && !onMap) { Add(v, "Monument part without a monument", "no map prefab around it"); continue; }
            if (e.Category == SaveCategory.MapEntity || onMap) continue;   // monument parts, things on rocks / in tunnels
            bool ground = SavGroundCats.Contains(e.Category);
            bool free = e.BuildingId == 0 && e.Category is SaveCategory.Deployable or SaveCategory.Storage or SaveCategory.Loot or SaveCategory.Corpse or SaveCategory.DroppedItem;
            // far below the ground = tunnels, labs, bunkers (built by the server at start, not map prefabs): not buried by an edit
            if ((ground || foundation || free || e.IsPlayer) && up > -25f)
            {
                float buried = foundation ? -0.5f : ground ? -1.5f : -1f;
                if (up < buried) Add(v, "Inside the terrain", $"{-up:F1} m under the ground");
                else if ((ground && up > 2f || foundation && up > 3.5f || free && up > 3f) && !(h < -1f && Mathf.Abs(p.Y) < 2f)) Add(v, "Floating", $"{up:F1} m above the ground");   // on the water surface is fine
            }
            if (ground && h < -1f && p.Y < -1f) Add(v, "Under water", $"{-p.Y:F1} m under the sea");
        }
        var order = new[] { "Inside the terrain", "Floating", "Under water", "Inside a monument", "Monument part without a monument", "Outside the map", "Prefab no longer in the game", "Orphaned child" };
        var sorted = _savIssues.OrderBy(i => Array.IndexOf(order, i.Kind)).ThenBy(i => i.V.E.BuildingId).ThenBy(i => i.V.E.Uid).ToList();
        _savIssues.Clear(); _savIssues.AddRange(sorted);
        var res = _savIssues.GroupBy(i => i.Kind).Select(g => $"{g.Key}: {g.Count()}").ToList();
        SavMsg(_savIssues.Count == 0 ? "check against map: no problems found" : "check against map: " + string.Join(", ", res));
        return res;
    }

    // Full-resolution bilinear terrain height (SampleTerrain reads the coarser render grid).
    float SavGround(float x, float z) => _heightRaw != null && _heightRes > 1 ? HeightAt(x, z) : SampleTerrain(x, z);

    public void SavCheckShow()
    {
        if (_sav == null) { ShowNotice("Server Save", "No server save is open."); return; }
        if (_savCheckPanel == null || !GodotObject.IsInstanceValid(_savCheckPanel)) SavBuildCheckPanel();
        _savCheckPanel.Visible = true; _savCheckPanel.MoveToFront();
        SavCheck();
        SavCheckFill();
    }

    void SavCheckHide() { if (_savCheckPanel != null && GodotObject.IsInstanceValid(_savCheckPanel)) _savCheckPanel.Visible = false; _savIssues.Clear(); }

    void SavBuildCheckPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _savCheckPanel = new PanelContainer { Name = "SaveCheckPanel", Position = new Vector2(40, 120) };
        var box = new VBoxContainer();
        _savCheckInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(600, 0) };
        box.AddChild(_savCheckInfo);
        _savCheckList = new ItemList { CustomMinimumSize = new Vector2(620, Mathf.Min(420f, vs.Y * 0.5f)), SelectMode = ItemList.SelectModeEnum.Multi };
        _savCheckList.ItemActivated += ix => SavCheckSelect(new[] { (int)ix }, true);
        _savCheckList.ItemClicked += (ix, pos, btn) => { if (btn == (long)MouseButton.Left) SavCheckSelect(_savCheckList.GetSelectedItems(), false); };
        box.AddChild(_savCheckList);
        var bh = new HBoxContainer();
        Button B(string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip }; b.Pressed += a; bh.AddChild(b); return b; }
        B("Select all", "Select every listed entity", () => { for (int i = 0; i < _savCheckList.ItemCount; i++) _savCheckList.Select(i, false); SavCheckSelect(_savCheckList.GetSelectedItems(), false); });
        B("Drop to ground", "Put the selected rows' entities (whole buildings) on the terrain", () => { SavDropToGround(SavCheckRows().Select(i => i.V).ToList()); SavCheck(); SavCheckFill(); });
        B("Delete", "Remove the selected rows' entities from the save", () => { var rows = SavCheckRows(); if (rows.Count == 0) return; SavSelectViews(rows.Select(i => i.V).Distinct().ToList()); SavDeleteSelected(); SavCheck(); SavCheckFill(); });
        B("Check again", "", () => { SavCheck(); SavCheckFill(); });
        box.AddChild(bh);
        _savCheckPanel.AddChild(box);
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _uiLayer.AddChild(_savCheckPanel);
        MakeFloating(_savCheckPanel, "Check Server Save Against Map", 640, 0);
    }

    List<SavIssue> SavCheckRows() => _savCheckList == null ? new() : _savCheckList.GetSelectedItems().Where(i => i < _savIssues.Count).Select(i => _savIssues[i]).Where(i => !i.V.E.Deleted).ToList();

    void SavCheckFill()
    {
        if (_savCheckList == null) return;
        _savCheckList.Clear();
        foreach (var i in _savIssues)
        {
            var e = i.V.E;
            int ix = _savCheckList.AddItem($"{i.Kind} — {System.IO.Path.GetFileNameWithoutExtension(e.Path ?? $"prefab {e.PrefabId}")} #{e.Uid} ({i.Detail})");
            _savCheckList.SetItemCustomFgColor(ix, i.Kind.StartsWith("Inside a monument") || i.Kind.StartsWith("Prefab") ? new Color(1f, 0.6f, 0.5f) : new Color(1f, 0.9f, 0.6f));
        }
        _savCheckInfo.Text = _savIssues.Count == 0 ? "No problems found: every entity sits on the map as it should." :
            $"{_savIssues.Count} problem(s): {string.Join(", ", _savIssues.GroupBy(i => i.Kind).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}"))}.\nClick a row to select it (double-click flies there). Ctrl / Shift pick several rows.";
    }

    void SavCheckSelect(int[] rows, bool focus)
    {
        var vs = rows.Where(r => r < _savIssues.Count).Select(r => _savIssues[r].V).Where(v => !v.E.Deleted).Distinct().ToList();
        if (vs.Count == 0) return;
        foreach (var v in vs) if (!_savCatOn[v.Cat]) SavSetCategoryVisible(v.Cat, true);
        SavSelectViews(vs);
        if (focus || vs.Count == 1) FocusEntity(vs[0].Pivot != null ? vs[0].Pivot.GlobalPosition : vs[0].World.Origin, 20f);
    }
}
