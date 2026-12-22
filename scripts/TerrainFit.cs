using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Monument terrain fit. Monuments carry TerrainAnchor points (an 8 m grid for most monuments) that mark where the
// game expects the ground: terrain height at the anchor should be anchorY + Offset, within ±Extents (both scaled by
// the prefab's Y scale). That band is the game's limit for where a monument may be put, not the finished ground: the
// monument's own height stamp makes that (PrefabTerrain.cs).
//   • Tools ▸ Find Buried / Floating Prefabs lists every prefab whose anchors are out of range.
//   • Tools ▸ Fit Terrain to Selected Prefab applies the prefab's height stamp when it has one. Otherwise it moves
//     the terrain into the anchors' band, no further than its edge: the height change measured at
//     each anchor is spread by inverse-distance weighting, applied fully under the anchor grid and faded out over
//     a 20 m margin, so local relief between anchors is kept. One undo step; prefabs are not moved.
public partial class Main
{
    sealed class AnchorDef { public Vector3 Local; public float Offset, Extents; }
    readonly Dictionary<string, List<AnchorDef>> _anchorDefs = new(System.StringComparer.OrdinalIgnoreCase);
    const float FitMargin = 20f;

    List<AnchorDef> AnchorsFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_anchorDefs.TryGetValue(path, out var l)) return l;
        l = null;
        var go = ResolveDataGo(path);
        if (go != null)
        {
            go.EnsureLinks();
            long rootId = go.m_Transform?.m_PathID ?? 0;
            var list = new List<AnchorDef>();
            void Walk(GameObject g, int depth)
            {
                if (g == null || depth > 24) return;
                g.EnsureLinks();
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb) continue;
                    if (!mb.m_Script.TryGet(out var ms) || ms.m_ClassName != "TerrainAnchor") continue;
                    System.Collections.IDictionary f;
                    try { f = mb.ToType() as System.Collections.IDictionary; } catch { continue; }
                    float F(string k, float d) { try { return f != null && f.Contains(k) ? System.Convert.ToSingle(f[k]) : d; } catch { return d; } }
                    list.Add(new AnchorDef { Local = ChainToRoot(g.m_Transform, rootId).Origin, Offset = F("Offset", 0f), Extents = F("Extents", 1f) });
                }
                var ut = g.m_Transform;
                if (ut != null)
                    foreach (var cr in ut.m_Children)
                        if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo, depth + 1);
            }
            Walk(go, 0);
            if (list.Count > 0) l = list;
        }
        _anchorDefs[path] = l;
        return l;
    }

    // Bilinear height from the full-resolution heightmap (the cached render grid is coarser).
    float HeightAt(float x, float z)
    {
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((z + half) / mps, 0f, res - 1.001f);
        int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
        float H(int ii, int jj) => YOff + _heightRaw[ii * res + jj] / 32766f * MaxH;
        return Mathf.Lerp(Mathf.Lerp(H(i, j), H(i, j + 1), u), Mathf.Lerp(H(i + 1, j), H(i + 1, j + 1), u), v);
    }

    // World anchors: (x, z, target ground height, tolerance)
    List<(float x, float z, float h, float tol)> WorldAnchors(Inst ins)
    {
        var defs = AnchorsFor(InstPath(ins));
        if (defs == null) return null;
        var xf = ins.Node.GlobalTransform;
        float sy = xf.Basis.Y.Length();
        return defs.Select(a => { var p = xf * a.Local; return (p.X, p.Z, p.Y + a.Offset * sy, a.Extents * sy); }).ToList();
    }

    // How far the terrain is outside the anchors' accepted band: (max metres out of range, mean signed: + = buried).
    (float worst, float meanSigned, int n) AnchorFit(Inst ins)
    {
        var an = WorldAnchors(ins);
        if (an == null || an.Count == 0) return (0f, 0f, 0);
        float worst = 0f, sum = 0f;
        foreach (var a in an)
        {
            float d = HeightAt(a.x, a.z) - a.h;
            sum += d;
            worst = Mathf.Max(worst, Mathf.Abs(d) - a.tol);
        }
        return (worst, sum / an.Count, an.Count);
    }

    // The nearest ground height inside the anchor's band (10 cm in from its edge).
    static float AnchorGround((float x, float z, float h, float tol) a, float now)
    {
        float t = Mathf.Max(0f, a.tol - 0.1f);
        return Mathf.Clamp(now, a.h - t, a.h + t);
    }

    readonly Dictionary<Inst, (Godot.Transform3D xf, float ground)> _fitStamped = new();   // stamped: the ground is the monument's own now, whatever its anchors say
    bool FitIsStamped(Inst ins) => _fitStamped.TryGetValue(ins, out var s) && s.xf.IsEqualApprox(ins.Node.GlobalTransform)
        && Mathf.Abs(HeightAt(s.xf.Origin.X, s.xf.Origin.Z) - s.ground) < 0.05f;

    // Menu / window action.
    async System.Threading.Tasks.Task FitTerrainOrStampAsync(Inst ins)
    {
        if (_heightRaw == null || !InstAlive(ins) || _pftBusy) return;
        bool stamp = false; string path = InstPath(ins);
        if (GenSourceValid && !string.IsNullOrEmpty(path))
        {
            var sa = PftSourceArgs();
            if (_status != null) _status.Text = "Fit terrain: reading the prefab's terrain…";
            try { stamp = await System.Threading.Tasks.Task.Run(() => PftSource(sa) is { } src && PftHasStamp(src, path)); }
            catch (System.Exception ex) { GD.PrintErr("[fit] " + ex.Message); }
            if (_heightRaw == null || !InstAlive(ins)) return;
        }
        if (!stamp) { if (FitTerrainToPrefab(ins) == 0 && AnchorsFor(path) != null && _status != null) _status.Text = "Fit terrain: the ground already fits."; return; }
        int undo = _undoTop;
        await ApplyPrefabTerrainAsync(new List<Inst> { ins }, null, PftHeight, false);
        if (InstAlive(ins) && _undoTop != undo) FitNoteStamped(ins);
    }
    void FitNoteStamped(Inst ins) { var xf = ins.Node.GlobalTransform; _fitStamped[ins] = (xf, HeightAt(xf.Origin.X, xf.Origin.Z)); }

    int FitTerrainToPrefab(Inst ins)
    {
        if (_heightRaw == null || !InstAlive(ins)) return 0;
        var an = WorldAnchors(ins);
        if (an == null || an.Count == 0) { GD.Print($"[fit] {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))} has no terrain anchors"); if (_status != null) _status.Text = "Fit terrain: the selected prefab has no terrain anchors (only monuments have them)."; return 0; }
        // height change wanted at each anchor (to the edge of its band)
        var dl = an.Select(a => { float now = HeightAt(a.x, a.z); return AnchorGround(a, now) - now; }).ToArray();
        // anchor spacing → how far from the nearest anchor still counts as "under the monument"
        float spacing = 8f;
        if (an.Count > 1)
        {
            var nn = new List<float>();
            for (int i = 0; i < an.Count; i++)
            {
                float best = float.MaxValue;
                for (int j = 0; j < an.Count; j++) if (i != j) best = Mathf.Min(best, new Vector2(an[i].x - an[j].x, an[i].z - an[j].z).Length());
                nn.Add(best);
            }
            nn.Sort(); spacing = Mathf.Clamp(nn[nn.Count / 2], 2f, 64f);
        }
        float inner = spacing * 0.75f;
        float minX = an.Min(a => a.x) - inner - FitMargin, maxX = an.Max(a => a.x) + inner + FitMargin;
        float minZ = an.Min(a => a.z) - inner - FitMargin, maxZ = an.Max(a => a.z) + inner + FitMargin;
        int res = _heightRes;
        float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        int j0 = Mathf.Clamp(Mathf.FloorToInt((minX + half) / mps), 0, res - 1), j1 = Mathf.Clamp(Mathf.CeilToInt((maxX + half) / mps), 0, res - 1);
        int i0 = Mathf.Clamp(Mathf.FloorToInt((minZ + half) / mps), 0, res - 1), i1 = Mathf.Clamp(Mathf.CeilToInt((maxZ + half) / mps), 0, res - 1);
        bool savedAuto = _autoAdjustPrefab; _autoAdjustPrefab = false;   // the monument is the reference: never move prefabs here
        _sculptTouched = new();
        int changed = 0;
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                float wx = j * mps - half, wz = i * mps - half;
                float wsum = 0f, dsum = 0f, nearest = float.MaxValue;
                for (int k = 0; k < an.Count; k++)
                {
                    float dx = wx - an[k].x, dz = wz - an[k].z, d2 = dx * dx + dz * dz;
                    nearest = Mathf.Min(nearest, d2);
                    float w = 1f / (d2 + 1f);
                    wsum += w; dsum += w * dl[k];
                }
                nearest = Mathf.Sqrt(nearest);
                float fade = nearest <= inner ? 1f : 1f - Mathf.SmoothStep(0f, FitMargin, nearest - inner);
                if (fade <= 0f) continue;
                float delta = dsum / wsum * fade;
                if (Mathf.Abs(delta) < 0.01f) continue;
                int idx = i * res + j;
                if (!_sculptTouched.ContainsKey(idx)) _sculptTouched[idx] = _heightRaw[idx];
                float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
                _heightRaw[idx] = (short)Mathf.Clamp(Mathf.RoundToInt((cur + delta - YOff) / MaxH * 32766f), 0, 32766);
                changed++;
            }
        { int sc = Step * Chunk; RebuildHeightRegion(Mathf.Clamp(i0 / sc, 0, _chunksX - 1), Mathf.Clamp(i1 / sc, 0, _chunksX - 1), Mathf.Clamp(j0 / sc, 0, _chunksX - 1), Mathf.Clamp(j1 / sc, 0, _chunksX - 1)); }
        CommitSculpt();
        _autoAdjustPrefab = savedAuto;
        var (worst, mean, n) = AnchorFit(ins);
        GD.Print($"[fit] {System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))}: {n} anchors, {changed} height texels changed, now worst={worst:F2} m mean={mean:F2} m");
        return changed;
    }

    // ---- Find buried / floating prefabs ----
    PanelContainer _fitPanel; ItemList _fitList; Label _fitStatus;
    readonly List<Inst> _fitFound = new();

    void ScanBuriedPrefabs()
    {
        _fitFound.Clear();
        foreach (var k in _fitStamped.Keys.Where(k => !GodotObject.IsInstanceValid(k.Node)).ToList()) _fitStamped.Remove(k);
        var rows = new List<(Inst ins, float worst, float mean)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || FitIsStamped(ins)) continue;
            string p = InstPath(ins);
            if (p == null || !(p.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase) || p.Contains("/tunnel-entrance/", System.StringComparison.OrdinalIgnoreCase) || p.Contains("powerline", System.StringComparison.OrdinalIgnoreCase))) continue;
            var (worst, mean, n) = AnchorFit(ins);
            if (n > 0 && worst > 1f) rows.Add((ins, worst, mean));
        }
        rows.Sort((a, b) => b.worst.CompareTo(a.worst));
        if (_fitPanel == null) BuildFitPanel();
        _fitList.Clear();
        foreach (var (ins, worst, mean) in rows)
        {
            _fitFound.Add(ins);
            _fitList.AddItem($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))}  —  {(mean > 0 ? "buried" : "floating")} by up to {worst:F1} m");
        }
        _fitStatus.Text = rows.Count == 0 ? "All anchored prefabs sit on the terrain." : $"{rows.Count} prefab(s) don't match the terrain. Click one to go to it.";
        _fitPanel.Visible = true;
        GD.Print($"[fit] scan: {rows.Count} prefab(s) out of anchor range");
    }

    void BuildFitPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _fitPanel = new PanelContainer { Name = "FitPanel", Position = new Vector2(Mathf.Max(300f, vs.X - 760f), 120), Size = new Vector2(420, 360) };
        var box = new VBoxContainer();
        box.AddChild(new Label { Text = "Monuments whose terrain anchors are off the ground.\nFit moves the terrain to the monument (undoable).", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0) });
        _fitList = new ItemList { CustomMinimumSize = new Vector2(400, 220) };
        _fitList.ItemSelected += i => { if (i >= 0 && i < _fitFound.Count && InstAlive(_fitFound[(int)i])) { Select(_fitFound[(int)i]); FocusEntity(_fitFound[(int)i].Node.GlobalPosition, 60f); } };
        box.AddChild(_fitList);
        _fitStatus = new Label();
        box.AddChild(_fitStatus);
        var row = new HBoxContainer();
        var fitSel = new Button { Text = "Fit terrain to selected" };
        fitSel.Pressed += async () => { if (_selected == null) { _fitStatus.Text = "Click a prefab in the list first."; return; } await FitTerrainOrStampAsync(_selected); ScanBuriedPrefabs(); };
        var rescan = new Button { Text = "Rescan" };
        rescan.Pressed += ScanBuriedPrefabs;
        row.AddChild(fitSel); row.AddChild(rescan);
        box.AddChild(row);
        _fitPanel.AddChild(box);
        _uiLayer.AddChild(_fitPanel);
        MakeFloating(_fitPanel, "Buried / Floating Prefabs", 420, 360);
        _fitPanel.Visible = false;
    }

}
