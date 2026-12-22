using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using NV = System.Numerics.Vector3;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Name labels in the Relay Server live world and the Demo Player, by category: players, NPCs, animals, ores, loot,
// vehicles, other. Each category has an on/off (View ▸ Overlays ▸ Relay / Demo Player Labels, Preferences ▸ General)
// and a distance from the camera; saved in the prefs ([demolabels]). Player / NPC labels are the ones in DemoOverlay.cs;
// the others are one Label3D per drawn entity, made when it first comes in range and hidden past the distance.
// The category of each entity is worked out once (cached by entity index, again only when its kind changes).
public partial class Main
{
    public const int DlPlayers = 0, DlNpcs = 1, DlAnimals = 2, DlOres = 3, DlLoot = 4, DlVehicles = 5, DlOther = 6, DlCount = 7;
    static readonly string[] DlNames = { "Players", "NPCs", "Animals", "Ores", "Loot", "Vehicles", "Other" };
    static readonly string[] DlKeys = { "players", "npcs", "animals", "ores", "loot", "vehicles", "other" };
    static readonly string[] DlTips =
    {
        "Name, health, held item and distance over each player.",
        "Scientists, murderers and other NPC players.",
        "Bears, wolves, boars, deer, chickens, sharks and other animals.",
        "Stone, metal, sulfur and HQM ore nodes and their pickups.",
        "Crates, barrels, supply drops, dropped items and bodies.",
        "Boats, helicopters, cars, horses, trains and the like.",
        "Everything else that is drawn (deployables, players' boxes…). Trees, bushes and building blocks never get labels.",
    };
    static readonly bool[] DlOnDef = { true, true, true, true, true, true, false };
    static readonly float[] DlDistDef = { 1000f, 150f, 100f, 100f, 100f, 300f, 50f };
    static readonly Color[] DlCol =
    {
        default, default, new(0.95f, 0.78f, 0.55f), new(0.8f, 0.85f, 0.9f), new(1f, 0.85f, 0.35f), new(0.55f, 0.8f, 1f), new(0.85f, 0.85f, 0.85f),
    };
    readonly bool[] _dlOn = (bool[])DlOnDef.Clone();
    readonly float[] _dlDist = (float[])DlDistDef.Clone();

    sealed class DlLbl { public Label3D L; public int Seen; }
    readonly Dictionary<int, DlLbl> _dlLbls = new();
    readonly List<(DemKind kind, sbyte cat)> _dlCat = new();
    readonly HashSet<int> _demShownLbl = new();
    DemoFile _dlFor; int _dlFrame;

    void DemLabelLoadPrefs(ConfigFile cf)
    {
        for (int i = 0; i < DlCount; i++)
        {
            _dlOn[i] = (bool)cf.GetValue("demolabels", DlKeys[i], DlOnDef[i]);
            _dlDist[i] = Mathf.Clamp((float)(double)cf.GetValue("demolabels", DlKeys[i] + "Dist", (double)DlDistDef[i]), 5f, 10000f);
        }
    }
    void DemLabelSavePrefs(ConfigFile cf)
    {
        for (int i = 0; i < DlCount; i++) { cf.SetValue("demolabels", DlKeys[i], _dlOn[i]); cf.SetValue("demolabels", DlKeys[i] + "Dist", (double)_dlDist[i]); }
    }

    public void SetDemoLabelShown(int cat, bool on)
    {
        if (cat < 0 || cat >= DlCount) return;
        _dlOn[cat] = on;
        SavePrefs();
        GD.Print($"[demolabels] {DlNames[cat]} {(on ? "ON" : "OFF")}");
    }
    public void SetDemoLabelDistance(int cat, float m)
    {
        if (cat < 0 || cat >= DlCount) return;
        _dlDist[cat] = Mathf.Clamp(m, 5f, 10000f);
        SavePrefs();
    }

    // Preferences ▸ General: on/off + distance per category
    void DemLabelSettingsRows(VBoxContainer g)
    {
        SHead(g, "Relay Server / Demo Player labels");
        _dlHead = g.GetChild(g.GetChildCount() - 1) as Control;
        SNote(g, "Names over players, NPCs and things in the Relay Server live world and the Demo Player, up to a distance from the camera. Also View ▸ Overlays ▸ Relay / Demo Player Labels.");
        for (int i = 0; i < DlCount; i++)
        {
            int c = i;
            var hb = new HBoxContainer();
            var chk = new CheckBox { FocusMode = Control.FocusModeEnum.None, TooltipText = DlTips[c] };
            var sp = new SpinBox { MinValue = 5, MaxValue = 10000, Step = 5, Suffix = "m", CustomMinimumSize = new Vector2(110, 0), TooltipText = "Labels further from the camera than this are hidden." };
            chk.Toggled += on => { if (_setSync) return; SetDemoLabelShown(c, on); };
            sp.ValueChanged += v => { if (_setSync) return; SetDemoLabelDistance(c, (float)v); };
            _setRefresh.Add(() => { chk.ButtonPressed = _dlOn[c]; sp.Value = _dlDist[c]; });
            hb.AddChild(chk); hb.AddChild(new Label { Text = "up to" }); hb.AddChild(sp);
            SRow(g, DlNames[c], hb, DlTips[c]);
        }
        SButton(g, "Default label settings", () =>
        {
            Array.Copy(DlOnDef, _dlOn, DlCount); Array.Copy(DlDistDef, _dlDist, DlCount);
            SavePrefs(); RefreshSettings();
        });
    }

    // Preferences ▸ General scrolled to the label settings (View ▸ Overlays ▸ … ▸ Label Distances…, the relay window's Labels…)
    Control _dlHead;
    public void DemLabelOpenSettings()
    {
        if (!(_prefsPanel != null && _prefsPanel.Visible && SettingsTabName() == "General")) OpenSettings("General");
        GetTree().CreateTimer(0.05).Timeout += () =>
        {
            if (_dlHead == null || !IsInstanceValid(_dlHead)) return;
            for (Node p = _dlHead.GetParent(); p != null; p = p.GetParent()) if (p is ScrollContainer sc) { sc.ScrollVertical = (int)_dlHead.Position.Y - 20; break; }
        };
    }

    // player / NPC label wanted (DemoOverlay.cs); the watched player only needs its category on
    bool DemPlayerLabelWanted(DemPlayer p, Vector3 feet, Vector3 cam)
    {
        int c = p.Npc ? DlNpcs : DlPlayers;
        if (!_dlOn[c]) return false;
        if (_dem != null && p.Ix == _dem.Watch) return true;
        float d = _dlDist[c];
        return feet.DistanceSquaredTo(cam) <= d * d;
    }

    int DemLabelCat(DemEnt e)
    {
        while (_dlCat.Count <= e.Ix) _dlCat.Add(((DemKind)255, -1));
        var (k, c) = _dlCat[e.Ix];
        if (k == e.Kind) return c;
        c = (sbyte)DemLabelClassify(e);
        _dlCat[e.Ix] = (e.Kind, c);
        return c;
    }

    // -1 = never labelled
    static int DemLabelClassify(DemEnt e)
    {
        switch (e.Kind)
        {
            case DemKind.Player: return e.Player?.Npc == true ? DlNpcs : DlPlayers;
            case DemKind.Building: case DemKind.Marker: case DemKind.Held: case DemKind.Projectile: return -1;
            case DemKind.Corpse: return DlLoot;
        }
        string p = (e.Path ?? "").ToLowerInvariant(), f = (e.Name ?? "").ToLowerInvariant();
        if (p.Contains("/rust.ai/") && !p.Contains("npcplayer") && !p.Contains("scenttrail") && !f.Contains("ragdoll") && !f.Contains("visualonly")) return DlAnimals;
        if (p.Contains("/resource/ore") || p.Contains("/radtown/ore_") || p.Contains("/collectable/stone/")) return DlOres;
        if (e.Kind == DemKind.Resource) return p.Contains("/resource/loot") ? DlLoot : -1;   // trees, bushes, logs, food pickups
        bool deployed = p.Contains("/deployable/") && !p.Contains("lockedcrate");
        if (p.Contains("/radtown/") || p.Contains("/lootables/") || p.Contains("lockedcrate") || p.Contains("/supply drop/") || p.Contains("/item drop/")
            || f.Contains("lootbox") || f.Contains("foodbox") || !deployed && (f.Contains("crate") || f.Contains("barrel"))) return DlLoot;
        if (e.Kind == DemKind.Vehicle || p.Contains("/vehicles/")) return DlVehicles;
        return DlOther;
    }

    // where an entity's label goes: its drawn model; a model that had nothing to draw (no meshes in this client) still
    // gets a label where the entity is; one not drawn (beyond the draw distance, trees / ores hidden) gets none
    bool DemLabelPos(DemSession s, DemEnt e, out Vector3 at)
    {
        at = default;
        if (!s.Viz.TryGetValue(e.Ix, out var v)) return false;
        if (v.Empty) { if (!DemWorldXf(e, s.Ms, out var xf)) return false; at = xf.Origin; return true; }
        if (v.Node == null || !IsInstanceValid(v.Node) || !v.Node.Visible) return false;
        at = v.Node.GlobalPosition;
        return true;
    }

    static string DemLabelText(DemEnt e) =>
        e.Kind == DemKind.Corpse && !string.IsNullOrEmpty(e.CorpseName) ? e.CorpseName : DemoFile.Pretty(string.IsNullOrEmpty(e.Name) ? $"prefab {e.Prefab}" : e.Name);

    // after the player labels (DemoOverlay.cs DemFxUpdate)
    void DemEntLabels(Vector3 cam)
    {
        var s = _dem;
        _dlFrame++;
        if (s != null && _dlFor != s.D) { DemEntLabelsFree(); _dlFor = s.D; }
        bool any = false;
        for (int i = DlAnimals; i < DlCount; i++) any |= _dlOn[i];
        if (s != null && s.Labels && any && _demFxMi != null)
            foreach (var e in s.Alive)
            {
                int c = DemLabelCat(e);
                if (c < DlAnimals || !_dlOn[c]) continue;
                if (!DemLabelPos(s, e, out var at)) continue;
                float dd = _dlDist[c];
                if (at.DistanceSquaredTo(cam) > dd * dd) continue;
                if (!_dlLbls.TryGetValue(e.Ix, out var l) || !IsInstanceValid(l.L))
                {
                    l = new DlLbl
                    {
                        L = new Label3D
                        {
                            Text = DemLabelText(e), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0008f, FontSize = 24, OutlineSize = 8, NoDepthTest = true,
                            Shaded = false, DoubleSided = true, OutlineModulate = new Color(0, 0, 0, 0.85f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, RenderPriority = 18,
                            OutlineRenderPriority = 17, VerticalAlignment = VerticalAlignment.Bottom, Modulate = DlCol[c], TopLevel = true,
                        },
                    };
                    _demFxMi.AddChild(l.L);
                    _dlLbls[e.Ix] = l;
                }
                l.L.GlobalPosition = at + Vector3.Up * (c == DlVehicles ? 2.5f : 1.2f);
                l.L.Visible = true;
                l.Seen = _dlFrame;
            }
        foreach (var l in _dlLbls.Values) if (l.Seen != _dlFrame && IsInstanceValid(l.L) && l.L.Visible) l.L.Visible = false;
    }

    void DemEntLabelsFree()
    {
        foreach (var l in _dlLbls.Values) if (IsInstanceValid(l.L)) l.L.QueueFree();
        _dlLbls.Clear(); _dlCat.Clear(); _dlFor = null;
    }


    string DemLabelCounts()
    {
        var s = _dem;
        if (s == null) return "FAIL no demo / live world";
        var cam = _cam.GlobalPosition;
        int t = (int)s.Ms;
        var shown = new int[DlCount]; var want = new int[DlCount];
        foreach (var p in s.D.Players)
        {
            if (!DemPlayerShown(p, t) || p.Ent.Xf.Count == 0) continue;
            var feet = DemPlayerPos(p, s.Ms, out bool ok); if (!ok) continue;
            int c = p.Npc ? DlNpcs : DlPlayers;
            bool fp = p.Ix == s.Watch && _demCamEff is DemCamFirst or DemCamBarrel;
            if (s.Labels && !fp && _dlOn[c] && (p.Ix == s.Watch || feet.DistanceTo(cam) <= _dlDist[c])) want[c]++;
            if (_demLabels.TryGetValue(p.Ix, out var l) && IsInstanceValid(l) && l.Visible) shown[c]++;
        }
        foreach (var e in s.Alive)
        {
            int c = DemLabelCat(e);
            if (c < DlAnimals) continue;
            if (s.Labels && _dlOn[c] && DemLabelPos(s, e, out var at) && at.DistanceTo(cam) <= _dlDist[c]) want[c]++;
            if (_dlLbls.TryGetValue(e.Ix, out var l) && IsInstanceValid(l.L) && l.L.Visible) shown[c]++;
        }
        var parts = Enumerable.Range(0, DlCount).Select(i => $"{DlKeys[i]}={shown[i]}/{want[i]}{(_dlOn[i] ? "" : "(off)")}@{_dlDist[i]:0}");
        bool same = Enumerable.Range(0, DlCount).All(i => shown[i] == want[i]);
        return (same ? "ok " : "FAIL ") + string.Join(" ", parts) + $" cam=({cam.X:0},{cam.Y:0},{cam.Z:0}) labelNodes={_dlLbls.Count}";
    }

    string DemLabelCrowd(int n)
    {
        var live = _rlLive;
        if (live == null) return "FAIL no relay live world";
        uint? sci = pool?.TryGetId("assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_roam.prefab"), crate = pool?.TryGetId("assets/bundled/prefabs/radtown/crate_normal.prefab"),
            ore = pool?.TryGetId("assets/bundled/prefabs/autospawn/resource/ores/metal-ore.prefab");
        if (sci == null || crate == null || ore == null) return "FAIL prefab ids";
        var cam = _cam.GlobalPosition; var fwd = -_cam.GlobalBasis.Z; fwd.Y = 0; fwd = fwd.Normalized(); var right = fwd.Cross(Vector3.Up);
        var rng = new Random(18); ulong uid = 890000; float half = _heightSize * 0.5f - 5f;
        for (int i = 0; i < n; i++)
        {
            float d = 30f + (float)rng.NextDouble() * 470f, side = ((float)rng.NextDouble() - 0.5f) * d * 1.2f;
            var g = cam + fwd * d + right * side;
            g.X = Mathf.Clamp(g.X, -half, half); g.Z = Mathf.Clamp(g.Z, -half, half);
            int kind = i % 3;
            var r = new RelayLive.Rec { K = RelayLive.RK.Snap, T = live.NowMs, Uid = uid++, Prefab = kind == 0 ? sci.Value : kind == 1 ? crate.Value : ore.Value, Pos = new NV(g.X, HeightAt(g.X, g.Z), -g.Z), HasPos = true, Group = 1, Raw = Array.Empty<byte>() };
            if (kind == 0) { r.HasPlayer = true; r.Name = "Scientist"; r.Steam = 910000UL + (ulong)i; r.Health = 150f; }
            live.Queue.Enqueue(r);
        }
        return $"ok queued {n} (scientists, crates, ores)";
    }

    string DemLabelSpawn(float scale)
    {
        var live = _rlLive;
        if (live == null) return "FAIL no relay live world";
        if (scale <= 0) scale = 1f;
        string[] paths =
        {
            "assets/prefabs/player/player.prefab",
            "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_roam.prefab",
            "assets/rust.ai/agents/bear/bear.prefab",
            "assets/bundled/prefabs/autospawn/resource/ores/metal-ore.prefab",
            "assets/bundled/prefabs/radtown/crate_normal.prefab",
            "assets/content/vehicles/minicopter/minicopter.entity.prefab",
            "assets/prefabs/deployable/woodenbox/woodbox_deployed.prefab",
        };
        float[] dists = { 20f, 80f, 140f, 250f, 600f };
        var cam = _cam.GlobalPosition;
        int made = 0; var missing = new List<string>();
        ulong uid = 880000;
        for (int c = 0; c < DlCount; c++)
        {
            uint? id = pool?.TryGetId(paths[c]);
            if (id == null) { missing.Add(paths[c]); continue; }
            for (int k = 0; k < dists.Length; k++)
            {
                // a row per category, side by side (1.5 m apart) so all are about the same distance from the camera
                float gx = cam.X + dists[k] * scale, gz = cam.Z + (c - 3) * 1.5f;
                float gy = HeightAt(gx, gz);
                var r = new RelayLive.Rec { K = RelayLive.RK.Snap, T = live.NowMs, Uid = uid++, Prefab = id.Value, Pos = new NV(gx, gy, -gz), HasPos = true, Group = 1, Raw = Array.Empty<byte>() };
                if (c <= DlNpcs) { r.HasPlayer = true; r.Name = (c == DlPlayers ? "TestPlayer" : "Scientist") + k; r.Steam = c == DlPlayers ? 76561198000001000UL + (ulong)k : 900000UL + (ulong)k; r.Health = 100f; }
                live.Queue.Enqueue(r);
                made++;
            }
        }
        return (missing.Count == 0 ? "ok " : "FAIL missing ids " + string.Join(", ", missing) + " · ") + $"queued {made} test entities from ({cam.X:0},{cam.Z:0}) eastwards at {string.Join("/", dists.Select(d => (d * scale).ToString("0")))} m";
    }
}
