using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// View ▸ Overlays ▸ Beach Spawn Areas: where a vanilla server puts a fresh player (no bag / bed). The rule is the game's
// SpawnHandler.GetSpawnPointStandard on the procedural map scene (custom maps load it too):
//   CharacterSpawn filter (read from the server's "Procedural Map" scene): TopologyAny = Tier0 | Tier1,
//   TopologyAll = Mainland + Beach + Oceanside, TopologyNot = Cliff, Monument, Road, Swamp, River, Riverside, Lake, Rail,
//   Cliffside; BiomeType = Temperate | Tundra (the biome with the highest weight at the spot); cutoff 0;
//   then the spot is refused within 50 m of any monument's bounds (MonumentInfo.Distance) and when the ray from 50 m
//   up hits a collider before the terrain (rocks, buildings) — that last part is not modelled here.
// fix27: checked on a 4000 m generated map (game topology from the native generator): beach 0.30 km² of land, but beach
// that is also Oceanside on land only 0.09 km² (the Oceanside band lies mostly over the water and meets the beach at the
// waterline), Mainland 0.055, tier 0/1 0.026, temperate/tundra and 50 m from monuments → ~0.005 km² in 16 spots. That is the
// game's rule, not a bug. Monuments come from the map records while the prefabs are still being placed.
// Drawn through the layer overlay (LayerOverlay.cs mode 6): green = spawn area, orange = beach the game will not use
// (wrong biome or tier, near a monument, road/river…). Totals in the legend panel.
public partial class Main
{
    const int BsAny = (1 << 26) | (1 << 27), BsAll = (1 << 29) | (1 << 4) | (1 << 8), BsNot = 4844546, BsBeach = 1 << 4;
    const float BsMonDist = 50f;
    bool _bsOn;
    ImageTexture _bsTex; string _bsSig, _bsOvSig; double _bsAt;
    PanelContainer _bsLegend; Label _bsLegendText;
    public float BsAreaKm2, BsLandKm2, BsBeachKm2; public int BsMonuments, BsSpots, BsMonRecords;
    readonly int[] _bsWhy = new int[6];   // refused beach texels: tier, mainland, oceanside, cliff/road/river/…, biome, monument
    static readonly string[] BsWhyNames = { "not tier 0 / 1", "not mainland", "not next to the ocean", "cliff, road, rail, river, lake or swamp", "arid, arctic or jungle biome", "within 50 m of a monument" };
    readonly Dictionary<string, (Vector3 c, Vector3 e)?> _bsBounds = new();

    bool BsOverlayWanted() => _bsOn && _topo != null && _topoRes >= 2 && _heightSize > 0;   // Hook (LayerOverlay.DesiredOverlayMode)
    string BsOverlaySig()   // Hook (LayerOverlay.UpdateLayerOverlay): repaint after edits, at most twice a second
    {
        double now = Time.GetTicksMsec() / 1000.0;
        string s = $"{_editRev}:{_undoTop}:{_undoStack.Count}:{_topoRes}:{_biomeRes}:{instances.Count}:{_heightSize}";
        if (s != _bsSig && now - _bsAt > 0.5) { _bsSig = s; _bsAt = now; }
        return _bsSig;
    }

    // The false-colour layer view replaces the terrain material, so nothing can be drawn over it.
    void LayerViewOffFor(bool on, string what)
    {
        if (!on || !_layerViewOn) return;
        SetLayerView(0);
        Notify($"{what}: Terrain Layer View switched off to show it.");
    }

    void SetBeachSpawnOverlay(bool on)
    {
        _bsOn = on;
        LayerViewOffFor(on, "Beach spawn areas");
        _ovDirty = true;
        if (on && _topo == null) Notify("Beach spawn areas: open a map with a topology layer first.");
        BsLegendSync();
    }

    // monument bounds (Godot local box of MonumentInfo.Bounds), cached per prefab path
    (Vector3 c, Vector3 e)? BsMonBounds(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_bsBounds.TryGetValue(path, out var have)) return have;
        (Vector3, Vector3)? r = null;
        try
        {
            var go = ResolveDataGo(path);
            var mi = go == null ? null : FindMB(go, "MonumentInfo", 0);
            if (mi?.fields?["Bounds"] is System.Collections.IDictionary b)
            {
                var c = GetVec3(b, "m_Center", Vector3.Zero); var e = GetVec3(b, "m_Extent", Vector3.Zero);
                if (e.LengthSquared() > 0.01f) r = (new Vector3(c.X, c.Y, -c.Z), e);
            }
        }
        catch (System.Exception ex) { GD.Print($"[beachspawn] bounds {path}: {ex.Message}"); }
        return _bsBounds[path] = r;
    }

    /// <summary>Spawn mask in runtime topology layout (1 = spawn, 2 = beach but refused); totals into Bs* fields.</summary>
    byte[] BsComputeMask()
    {
        int tr = _topoRes; float size = _heightSize, half = size * 0.5f, cell = size / tr;
        var mask = new byte[tr * tr];
        // monuments: world → local transform + box
        var mons = new List<(Transform3D inv, Vector3 c, Vector3 e)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins)) continue;
            string p = InstPath(ins);
            if (p == null || p.IndexOf("/monument/", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
            var bb = BsMonBounds(p);
            if (bb == null) continue;
            mons.Add((ins.Node.GlobalTransform.AffineInverse(), bb.Value.c, bb.Value.e));
        }
        // fix27: a map still placing its prefabs (or loaded without them) has no monument instances yet: use its records
        BsMonRecords = 0;
        if (mons.Count == 0 && _world?.prefabs != null)
            foreach (var pd in _world.prefabs)
            {
                string p = pool.TryGet(pd.id);
                if (p == null || p.IndexOf("/monument/", System.StringComparison.OrdinalIgnoreCase) < 0 || pd.position == null) continue;
                var bb = BsMonBounds(p);
                if (bb == null) continue;
                mons.Add((MapTransform(pd).AffineInverse(), bb.Value.c, bb.Value.e)); BsMonRecords++;
            }
        BsMonuments = mons.Count;
        int br = _biomeRes, bch = _biomeChannels; var bio = _biomeMap?.data;
        int land = 0, spawn = 0, beach = 0;
        var landRows = new int[tr]; var spawnRows = new int[tr]; var beachRows = new int[tr]; var why = new int[tr * 6];
        System.Threading.Tasks.Parallel.For(0, tr, r =>
        {
            float gz = -half + (r + 0.5f) * cell;
            int nl = 0, ns = 0, nb = 0;
            for (int c = 0; c < tr; c++)
            {
                float gx = -half + (c + 0.5f) * cell;
                float h = SampleTerrain(gx, gz);
                if (h > 0f) nl++;
                int t = _topo[r * tr + c];
                if ((t & BsBeach) == 0) continue;
                nb++;
                bool ok = (t & BsAny) != 0 && (t & BsAll) == BsAll && (t & BsNot) == 0;
                int w = (t & BsAny) == 0 ? 0 : (t & (1 << 29)) == 0 ? 1 : (t & (1 << 8)) == 0 ? 2 : (t & BsNot) != 0 ? 3 : -1;
                if (w >= 0) why[r * 6 + w]++;
                if (ok && bio != null && br >= 2)
                {
                    int bi = System.Math.Clamp((int)((gz + half) / size * br), 0, br - 1) * br + System.Math.Clamp((int)((gx + half) / size * br), 0, br - 1);
                    int plane = br * br, best = 0; byte bv = 0; int sum = 0;
                    for (int k = 0; k < bch; k++) { byte v = bio[k * plane + bi]; sum += v; if (v >= bv) { bv = v; best = k; } }
                    if (bch == 4 && 255 - sum >= bv) best = 4;   // jungle = what the four channels leave
                    ok = best == 1 || best == 2;   // temperate, tundra
                    if (!ok) why[r * 6 + 4]++;
                }
                if (ok)
                {
                    var P = new Vector3(gx, h, gz);
                    foreach (var m in mons)
                    {
                        var l = m.inv * P - m.c;
                        var d = new Vector3(Mathf.Max(Mathf.Abs(l.X) - m.e.X, 0), Mathf.Max(Mathf.Abs(l.Y) - m.e.Y, 0), Mathf.Max(Mathf.Abs(l.Z) - m.e.Z, 0));
                        if (d.LengthSquared() < BsMonDist * BsMonDist) { ok = false; why[r * 6 + 5]++; break; }
                    }
                }
                mask[r * tr + c] = (byte)(ok ? 1 : 2);
                if (ok) ns++;
            }
            landRows[r] = nl; spawnRows[r] = ns; beachRows[r] = nb;
        });
        land = landRows.Sum(); spawn = spawnRows.Sum(); beach = beachRows.Sum();
        for (int k = 0; k < 6; k++) { int sum = 0; for (int r = 0; r < tr; r++) sum += why[r * 6 + k]; _bsWhy[k] = sum; }
        BsSpots = BsCountSpots(mask, tr, (int)Mathf.Ceil(30f / cell));
        float km2 = cell * cell / 1e6f;
        BsAreaKm2 = spawn * km2; BsLandKm2 = land * km2; BsBeachKm2 = beach * km2;
        return mask;
    }

    // separate spawn spots: groups of spawn texels, texels closer than gap apart count as one spot
    static int BsCountSpots(byte[] mask, int tr, int gap)
    {
        int n = System.Math.Max(1, gap), cr = (tr + n - 1) / n;
        var cellOn = new bool[cr * cr];
        for (int r = 0; r < tr; r++) for (int c = 0; c < tr; c++) if (mask[r * tr + c] == 1) cellOn[r / n * cr + c / n] = true;
        var seen = new bool[cr * cr]; var q = new Stack<int>(); int spots = 0;
        for (int s = 0; s < cellOn.Length; s++)
        {
            if (!cellOn[s] || seen[s]) continue;
            spots++; seen[s] = true; q.Push(s);
            while (q.Count > 0)
            {
                int i = q.Pop(), x = i % cr, z = i / cr;
                for (int dz = -1; dz <= 1; dz++) for (int dx = -1; dx <= 1; dx++)
                {
                    int xx = x + dx, zz = z + dz;
                    if (xx < 0 || zz < 0 || xx >= cr || zz >= cr) continue;
                    int j = zz * cr + xx;
                    if (cellOn[j] && !seen[j]) { seen[j] = true; q.Push(j); }
                }
            }
        }
        return spots;
    }

    void BsRefreshOverlay()   // Hook (LayerOverlay.UpdateLayerOverlay)
    {
        if (_ovMat == null || _topo == null) return;
        int tr = _topoRes;
        var mask = BsComputeMask();
        var px = new byte[tr * tr * 4];
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0) continue;
            int o = i * 4;
            if (mask[i] == 1) { px[o] = 40; px[o + 1] = 235; px[o + 2] = 90; px[o + 3] = 230; }
            else { px[o] = 255; px[o + 1] = 140; px[o + 2] = 30; px[o + 3] = 120; }
        }
        var img = Image.CreateFromData(tr, tr, false, Image.Format.Rgba8, px);   // runtime rows = Godot +Z rows, like the topology overlay
        if (_bsTex != null && _bsTex.GetWidth() == tr) _bsTex.Update(img); else _bsTex = ImageTexture.CreateFromImage(img); img.Dispose();
        _ovMat.SetShaderParameter("ctopo_tex", _bsTex);
        _ovCtSig = null; _digOvSig = null;
        BsLegendSync();
    }

    string BsSummary() => $"{(BsAreaKm2 < 0.01f ? $"{BsAreaKm2 * 1e6f:0} m²" : $"{BsAreaKm2:0.####} km² ({BsAreaKm2 * 1e6f:0} m²)")} of beach spawn area in {BsSpots} spot{(BsSpots == 1 ? "" : "s")} ({(BsLandKm2 > 0 ? BsAreaKm2 / BsLandKm2 * 100f : 0):0.###} % of the {BsLandKm2:0.##} km² of land)";

    void BsLegendSync()
    {
        bool show = _bsOn && _topo != null;
        if (!show) { if (_bsLegend != null && IsInstanceValid(_bsLegend)) _bsLegend.Visible = false; return; }
        if (_bsLegend == null || !IsInstanceValid(_bsLegend))
        {
            if (_uiLayer == null) return;
            _bsLegend = new PanelContainer { Name = "BeachSpawnLegend", MouseFilter = Control.MouseFilterEnum.Ignore };
            var vb = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            var head = new Label { Text = "Beach spawn areas" }; head.AddThemeFontSizeOverride("font_size", 14);
            vb.AddChild(head);
            _bsLegendText = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
            _bsLegendText.AddThemeFontSizeOverride("font_size", 12);
            vb.AddChild(_bsLegendText);
            HBoxContainer Key(Color col, string text)
            {
                var hb = new HBoxContainer();
                hb.AddChild(new ColorRect { Color = col, CustomMinimumSize = new Vector2(14, 14) });
                var l = new Label { Text = text }; l.AddThemeFontSizeOverride("font_size", 12); hb.AddChild(l);
                return hb;
            }
            vb.AddChild(Key(new Color(0.16f, 0.92f, 0.35f), "new players spawn here"));
            vb.AddChild(Key(new Color(1f, 0.55f, 0.12f, 0.7f), "beach the game does not use (biome, tier, monument, road…)"));
            SpawnBeachesLegendButton(vb);   // SpawnBeaches.cs: Fix Spawn Areas
            _bsLegend.AddChild(vb);
            _uiLayer.AddChild(_bsLegend);
        }
        _bsLegend.Visible = true;
        var vs = GetViewport().GetVisibleRect().Size;
        _bsLegendText.Text = BsSummary() + $". Beach topology: {BsBeachKm2:0.###} km². Rule: mainland beach next to the ocean in tier 0 or 1, temperate or tundra biome, not on cliffs, roads, rails, rivers, lakes or swamps, at least 50 m from monuments. The ocean-side strip meets the beach only at the water's edge, so a few thousand m² is normal." + BsWhyText() + SpawnBeachesLegendText();   // SpawnBeaches.cs
        _bsLegend.ResetSize();
        _bsLegend.Position = new Vector2(12, vs.Y - _bsLegend.GetCombinedMinimumSize().Y - 44);
    }

    string BsWhyText()
    {
        int tot = _bsWhy.Sum();
        if (tot == 0) return "";
        return " Beach not used: " + string.Join(", ", Enumerable.Range(0, 6).Where(k => _bsWhy[k] > 0).OrderByDescending(k => _bsWhy[k]).Take(3).Select(k => $"{BsWhyNames[k]} {_bsWhy[k] * 100f / tot:0}%")) + ".";
    }

}
