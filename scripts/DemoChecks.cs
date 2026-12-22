using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using GameObject = AssetStudio.GameObject;

namespace RustBuild;

// Demo Player checks for the cargo ship, NPC outfits and riders (DebugDemoChecks(op, a, b, x, y, z); pass every parameter):
//   "parse", demo        read a demo (no map needed): cargo ships, what is parented to them, NPCs and their worn items
//   "ship", mode, "", t  (mode "plain" / "layout": rebuild the ship without / with its deck layout) seek the open demo to t (0: when a cargo ship is in view), camera on the ship: per prefab under
//                        the ship alive / drawn / how; ship model meshes
//   "npc", "", "", n     NPC players near the time: prefab, worn items, avatar
//   "item", shortname    a wearable's part: meshes, Godot material per surface, Unity material (keywords, colours, textures)
//   "view", "", b, x y z  camera at target + (x,y,z) looking at b ("player:ix" / "ent:<name part>" / "ship" / "x,y,z"),
//                        demo window rolled up, overlays off
//   "corpses", mode      corpse entities, whose they are, how drawn (mode "plain" / "dressed": rebuild them the old / new way)
//   "riders", "", b, t   (b "old": world-space velocity as before, for comparison) players standing on a moving parent at t: parent speed, own speed relative to it, animation state
public partial class Main
{

    static bool DemoChecksIsShip(DemEnt e) => e.Name.StartsWith("cargoshiptest", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("cargo_ship", StringComparison.OrdinalIgnoreCase);

    // everything parented (directly or through others) to the ship at some time
    static List<DemEnt> DemoChecksUnder(DemoFile d, DemEnt ship)
    {
        var res = new List<DemEnt>(); var set = new HashSet<ulong> { ship.Uid };
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var e in d.Ents) if (!set.Contains(e.Uid) && e.Xf.Par.Any(p => set.Contains(p))) { set.Add(e.Uid); res.Add(e); grew = true; }
        }
        return res;
    }

    string DemoChecksDbg(string op, string a, string b, float x, float y, float z)
    {
        var s = _dem;
        switch (op)
        {
            case "parse":
            {
                var d = DemoFile.Load(a, id => pool.TryGet(id), DemProjParams);
                var o = new List<string> { d.Summary() };
                var cat = OfCatalog();
                foreach (var ship in d.Ents.Where(DemoChecksIsShip))
                {
                    var under = DemoChecksUnder(d, ship);
                    o.Add($"SHIP {ship.Path} uid {ship.Uid} life {string.Join(",", ship.Life.Select(v => v == int.MaxValue ? "end" : (v / 1000).ToString()))} s, {under.Count} under it: "
                        + string.Join(", ", under.GroupBy(e => $"{e.Name}[{e.Kind}]").OrderByDescending(g => g.Count()).Select(g => $"{g.Key}×{g.Count()}")));
                }
                foreach (var p in d.Players.Where(p => p.Npc).GroupBy(p => p.Ent.Name))
                {
                    var f = p.First();
                    o.Add($"NPC {p.Key} ×{p.Count()} ({f.Ent.Path}) wear data {p.Count(q => q.Wear.Count > 0)}: " + DemoChecksWearNames(f.Wear.Count > 0 ? f.Wear.V[0] : "", cat));
                }
                return "ok " + string.Join(" | ", o);
            }
            case "ship":
            {
                if (s == null) return "no demo";
                var ship = s.D.Ents.Where(DemoChecksIsShip).OrderBy(e => e.FirstSeen).FirstOrDefault();
                if (ship == null) return "FAIL no cargo ship in this demo";
                int t = x > 0 ? (int)(x * 1000) : ship.FirstSeen + 3000;
                if (s.Cam != DemCamFree) DemSetCam(DemCamFree);
                DemSeek(t);
                if (!DemWorldXf(ship, s.Ms, out var sx)) return "FAIL ship not placed";
                if (a is "plain" or "layout")   // rebuild the ship without / with its deck layout (comparison)
                {
                    _demNoLayout = a == "plain";
                    if (s.Viz.TryGetValue(ship.Ix, out var old)) { if (IsInstanceValid(old.Node)) old.Node.QueueFree(); s.Viz.Remove(ship.Ix); }
                }
                for (int i = 0; i < 400 && DemUpdate(0f, true, 200) > 0; i++) { }
                return "ok " + DemoChecksShipReport(ship);
            }
            case "npc":
            {
                if (s == null) return "no demo";
                var cat = OfCatalog(); int t = (int)s.Ms;
                var o = new List<string>();
                foreach (var p in s.D.Players.Where(p => p.Npc && p.Ent.Alive(t)).Take(Math.Max(1, (int)x)))
                {
                    s.Avs.TryGetValue(p.Ix, out var av);
                    o.Add($"{p.Name} {p.Ent.Name}: wear [{DemoChecksWearNames(DemWear(p, t) ?? "", cat)}] avatar={(av == null ? "-" : av.A?.Suit?.StartsWith(OfPrefix) == true ? "outfit " + OfDesc(av.A) : av.A?.Suit)}");
                }
                return "ok " + o.Count + " | " + string.Join(" | ", o);
            }
            case "item":
            {
                var it = OfCatalog()?.Values.FirstOrDefault(i => i.Short == a);
                if (it == null) return "FAIL no item " + a;
                var pt = OfPartOf(it.Prefab);
                if (pt == null) return "FAIL no part " + it.Prefab;
                var o = new List<string> { $"{it.Short} {it.Id} → {it.Prefab} (female {it.PrefabF}) slot {it.Slot}" };
                foreach (var m in pt.Meshes)
                    for (int k = 0; k < m.Mats.Length; k++)
                    {
                        var gm = m.Mats[k]; var um = m.UMats[k];
                        string g = gm is StandardMaterial3D sm ? $"Standard albedo {sm.AlbedoColor} tex {sm.AlbedoTexture?.ResourceName}" : gm is ShaderMaterial shm ? $"Shader {shm.ResourceName} col {shm.GetShaderParameter("albedo_color")} r {shm.GetShaderParameter("col_r")} g {shm.GetShaderParameter("col_g")} b {shm.GetShaderParameter("col_b")}" : gm?.GetType().Name ?? "null";
                        string u = um == null ? "-" : $"{um.m_Name} shader {(um.m_Shader.TryGet(out var ush) ? ush.m_Name : "?")} kw [{string.Join(",", um.m_ValidKeywords ?? Array.Empty<string>())}] cols [{string.Join(",", um.m_SavedProperties?.m_Colors?.Select(kv => $"{kv.Key}=({kv.Value.R:F2},{kv.Value.G:F2},{kv.Value.B:F2})") ?? Array.Empty<string>())}] tex [{string.Join(",", um.m_SavedProperties?.m_TexEnvs?.Select(kv => kv.Key + "=" + (kv.Value.m_Texture.TryGet(out var tt) ? tt.m_Name : "-")) ?? Array.Empty<string>())}]";
                        o.Add($"{m.Mesh.ResourceName}[{k}]: {g} || {u}");
                    }
                return "ok " + string.Join(" | ", o);
            }
            case "corpses":
            {
                if (s == null) return "no demo";
                if (a is "plain" or "dressed")
                {
                    DemPlainCorpses = a == "plain";
                    foreach (var kv in s.Viz.Where(kv => s.D.Ents[kv.Key].Kind == DemKind.Corpse).ToList()) { if (IsInstanceValid(kv.Value.Node)) kv.Value.Node.QueueFree(); s.Viz.Remove(kv.Key); }
                    for (int i = 0; i < 100 && DemUpdate(0f, true, 200) > 0; i++) { }
                }
                var o = s.D.Ents.Where(e => e.Kind == DemKind.Corpse).Select(e =>
                {
                    s.Viz.TryGetValue(e.Ix, out var v);
                    var who = e.CorpseOf != 0 && s.D.BySteam.TryGetValue(e.CorpseOf, out var cp) ? cp : null;
                    return $"{e.Name} ix {e.Ix} of {e.CorpseOf} {who?.Name}{(who?.Npc == true ? " (npc " + who.Ent.Name + ")" : "")} '{e.CorpseName}' life {string.Join(",", e.Life.Select(t => t == int.MaxValue ? "end" : (t / 1000.0).ToString("F1")))} wear [{DemoChecksWearNames(e.BoxWear ?? "", OfCatalog())}] drawn={v?.How ?? "-"}";
                });
                return "ok " + string.Join(" | ", o);
            }
            case "view":
            {
                if (s == null) return "no demo";
                Vector3 target;
                if (b.StartsWith("player:") && int.TryParse(b[7..], out int pi) && s.Avs.TryGetValue(pi, out var pav) && pav.A?.Root != null) target = pav.A.Root.GlobalPosition + Vector3.Up * 1f;
                else if (b.StartsWith("ent:") && s.Alive.FirstOrDefault(e => e.Name.Contains(b[4..]) && DemWorldXf(e, s.Ms, out _)) is { } en && DemWorldXf(en, s.Ms, out var enx)) target = enx.Origin + Vector3.Up * 0.4f;
                else if (b == "ship" && s.D.Ents.FirstOrDefault(DemoChecksIsShip) is { } sh && DemWorldXf(sh, s.Ms, out var shx)) target = shx.Origin + Vector3.Up * 12f;
                else { var p = b.Split(','); target = p.Length == 3 ? new Vector3(float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture)) : Vector3.Zero; }
                if (s.Cam != DemCamFree) DemSetCam(DemCamFree);
                if (_demWin != null && IsInstanceValid(_demWin) && _rollable.Contains(_demWin)) RollSet(_demWin, true);   // hiding it would close the demo
                s.Aim = s.Wire = s.Labels = false;
                if (target == Vector3.Zero) return "FAIL no target " + b;
                var eye = target + new Vector3(x, y, z);
                var fwd = (target - eye).Normalized();
                _yaw = Mathf.Atan2(-fwd.X, -fwd.Z); _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
                _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
                for (int i = 0; i < 100 && DemUpdate(0f, true, 200) > 0; i++) { }
                return $"ok camera {eye} → {target}";
            }
            case "riders":
            {
                if (s == null) return "no demo";
                _demWorldVel = b == "old";
                if (x > 0) DemSeek(x * 1000);
                // let the animation settle (smoothed velocity) by stepping 1 s of demo time in 30 frames
                double t0 = s.Ms;
                for (int i = 1; i <= 30; i++) { s.Ms = t0 + i * 33.3; DemUpdate(0.0333f, false); }
                _demWorldVel = false;
                int t = (int)s.Ms; var o = new List<string>();
                int bad = 0, n = 0;
                foreach (var p in s.D.Players)
                {
                    if (!DemPlayerShown(p, t) || !s.Avs.TryGetValue(p.Ix, out var av) || av.A == null) continue;
                    s.D.Sample(p.Ent, t, out _, out _, out var par);
                    if (par == 0 || !s.D.ByUid.TryGetValue(par, out var pe)) continue;
                    var w1 = DemPlayerPos(p, s.Ms, out _); var w0 = DemPlayerPos(p, s.Ms - 150, out _);
                    DemWorldXf(pe, s.Ms, out var q1); DemWorldXf(pe, s.Ms - 150, out var q0);
                    float parSpeed = (q1.Origin - q0.Origin).Length() / 0.15f, world = (w1 - w0).Length() / 0.15f;
                    var rel = DemRelVel(p, s.Ms);
                    n++;
                    bool still = rel.Length() < 0.3f, moving = parSpeed > 1f;
                    if (still && moving && av.A.State is "run" or "walk" or "sprint" or "crouch-walk") bad++;
                    o.Add($"{p.Name}{(p.Npc ? " (npc)" : "")} on {pe.Name}: ship {parSpeed:F1} m/s, world {world:F1} m/s, on deck {rel.Length():F2} m/s → {av.A.State}");
                }
                return (bad == 0 ? "ok " : "FAIL ") + $"{n} riders at {DemTime(t)}, {bad} animated as moving while still on a moving parent | " + string.Join(" | ", o);
            }
        }
        return "unknown op " + op;
    }

    // Cargo ship deck layout: CargoShip.layouts (ship_style_1 / ship_style_2: the deck containers, crates, barrels, vats,
    // covered vehicles…) are saved inactive and the client turns on the one the server chose (CargoShip.layout in the
    // snapshot). The prefab builder skips inactive objects, so the chosen one is built here under the ship model.
    readonly Dictionary<long, List<GameObject>> _demLayouts = new();
    List<GameObject> DemLayoutGos(GameObject go)
    {
        if (_demLayouts.TryGetValue(go.m_PathID, out var l)) return l;
        l = new List<GameObject>();
        try
        {
            go.EnsureLinks();
            foreach (var (cls, mb) in RootBehaviours(go))
                if (cls == "CargoShip" && mb.ToType()?["layouts"] is System.Collections.IList list)
                    foreach (var o in list) l.Add(PPtrOf<GameObject>(o, mb.assetsFile) is { } pp && pp.TryGet(out GameObject g) ? g : null);
        }
        catch (Exception ex) { GD.Print($"[demo] layouts {go.m_Name}: {ex.Message}"); }
        _demLayouts[go.m_PathID] = l;
        return l;
    }

    bool _demNoLayout;   // verifier: as before (comparison)
    void DemLayout(DemEnt e, GameObject go, Node3D n, DemViz v)
    {
        if (n == null || e.Layout < 0 || _demNoLayout) return;
        var gos = DemLayoutGos(go);
        if (e.Layout >= gos.Count || gos[e.Layout] is not { } lay) return;
        lay.EnsureLinks();
        var rel = Transform3D.Identity;   // the layout's transform relative to the prefab root (the root's own is not applied)
        for (var t = lay.m_Transform; t != null && t.m_Father != null && t.m_Father.TryGet(out AssetStudio.Transform f); t = f) rel = LocalTransform(t) * rel;
        var holder = new Node3D { Name = "Layout_" + lay.m_Name, Transform = rel };
        int vs0 = _volSpecs.Count, ah = _animHosts.Count, ie = _ioEmb.Count, budget = MaxPrefabGameObjects;
        try { BeginInstanceBiome(0f, 0f); Recurse(lay, holder, true, ref budget, new HashSet<long>()); DedupeOverlaps(holder); }
        catch (Exception ex) { GD.Print($"[demo] layout {lay.m_Name}: {ex.Message}"); }
        if (_volSpecs.Count > vs0) { (v.Cols ??= new List<VolSpec>()).AddRange(_volSpecs.GetRange(vs0, _volSpecs.Count - vs0)); _volSpecs.RemoveRange(vs0, _volSpecs.Count - vs0); }
        if (_animHosts.Count > ah) _animHosts.RemoveRange(ah, _animHosts.Count - ah);
        if (_ioEmb.Count > ie) _ioEmb.RemoveRange(ie, _ioEmb.Count - ie);
        n.AddChild(holder);
    }

    // Player / NPC corpses (player_corpse, scientist_corpse…): the prefab only has a static stand-in suit; the game dresses
    // the ragdoll from the corpse's wear container (PlayerCorpse.Save → storageBox.contents). Built as the outfit lying
    // where the corpse is, like a downed player.
    public bool DemPlainCorpses;   // verifier: the corpse prefab as before (comparison)
    Node3D DemCorpseModel(DemEnt e)
    {
        if (DemPlainCorpses || e.Kind != DemKind.Corpse || e.Name.StartsWith("item_drop", StringComparison.OrdinalIgnoreCase)) return null;
        var d = _dem.D;
        var who = e.CorpseOf != 0 && d.BySteam.TryGetValue(e.CorpseOf, out var cp) ? cp : null;
        string wear = e.BoxWear ?? (who != null ? DemWear(who, Math.Max(0, e.FirstSeen - 1)) : null);
        if (string.IsNullOrEmpty(wear) && who == null) return null;   // animal corpses, unknown remains
        AnimAvatar a = null;
        try { a = BuildOutfitAvatar(OfForSteam(e.CorpseOf, wear)); } catch (Exception ex) { GD.Print($"[demo] corpse {e.Name}: {ex.Message}"); }
        if (a?.Root == null) return null;
        OfPoseIdle(a);
        var root = new Node3D();
        root.AddChild(a.Root);
        a.Root.Transform = new Transform3D(new Basis(Vector3.Right, -Mathf.Pi * 0.5f), Vector3.Up * 0.25f);
        foreach (var gi in root.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) gi.ExtraCullMargin = 1f;
        return root;
    }

    // A player's velocity over the last 150 ms of demo time (deterministic whatever the playback speed). Standing on a
    // boat / the cargo ship the position is local to it: the change of the local position, turned by the parent's
    // current rotation — a rider standing still on a sailing ship idles, walking on deck walks.
    bool _demWorldVel;   // verifier: the old world-space velocity (comparison)
    Vector3 DemRelVel(DemPlayer p, double ms)
    {
        double ms0 = Math.Max(0, ms - 150);
        if (!DemLocal(p.Ent, ms, out var l1, out _, out _, out var par1) || !DemLocal(p.Ent, ms0, out var l0, out _, out _, out var par0)) return Vector3.Zero;
        Vector3 vel;
        if (!_demWorldVel && par1 != 0 && par1 == par0 && _dem.D.ByUid.TryGetValue(par1, out var pe) && DemWorldU(pe, ms, out _, out var q))
            vel = DG(System.Numerics.Vector3.Transform(l1 - l0, q)) / 0.15f;
        else
        {
            var w1 = DemPlayerPos(p, ms, out bool ok1); var w0 = DemPlayerPos(p, ms0, out bool ok0);
            vel = ok1 && ok0 ? (w1 - w0) / 0.15f : Vector3.Zero;
        }
        return vel.LengthSquared() > 900f ? Vector3.Zero : vel;   // teleport / respawn / parent change
    }

    static string DemoChecksWearNames(string w, Dictionary<int, OfItem> cat) => string.Join(",", w.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(e =>
    {
        int k = e.LastIndexOf('.');
        return k > 0 && int.TryParse(e[..k], out var id) && cat != null && cat.TryGetValue(id, out var it) ? it.Short : e;
    }));

    string DemoChecksShipReport(DemEnt ship)
    {
        var s = _dem; int t = (int)s.Ms;
        var under = DemoChecksUnder(s.D, ship).Where(e => e.Alive(t)).ToList();
        var rows = new List<string>(); int drawn = 0, nothing = 0, missing = 0;
        foreach (var g in under.GroupBy(e => e.Name).OrderBy(g => g.Key))
        {
            int gd = 0, ge = 0, gm = 0; var how = new HashSet<string>();
            foreach (var e in g)
            {
                if (!DemRenders(e)) { how.Add("not rendered (" + e.Kind + ")"); continue; }
                if (!s.Viz.TryGetValue(e.Ix, out var v)) { gm++; how.Add("not built"); continue; }
                how.Add(v.How ?? "?");
                if (v.Empty) ge++;
                else if (IsInstanceValid(v.Node) && v.Node.IsVisibleInTree()) gd++;
                else { gm++; how.Add("hidden"); }
            }
            drawn += gd; nothing += ge; missing += gm;
            rows.Add($"{g.Key}[{g.First().Kind}] {g.Count()}: drawn {gd}, empty {ge}, missing {gm} ({string.Join("/", how)})");
        }
        string shipModel = s.Viz.TryGetValue(ship.Ix, out var sv) && !sv.Empty && IsInstanceValid(sv.Node) ? $"{sv.Node.FindChildren("*", "MeshInstance3D", true, false).Count} meshes, {sv.How}" : "not drawn";
        return $"t={DemTime(t)} ship {ship.Name} model: {shipModel}; under it alive {under.Count}: drawn {drawn}, nothing to draw {nothing}, missing {missing} | " + string.Join(" | ", rows);
    }
}

public sealed partial class DemoFile
{
    // ItemContainer → worn items "itemid.skin,…" in slot order (as BasePlayer inventory wear)
    static string WearOf(PB c)
    {
        var worn = new List<(int slot, int item, ulong skin)>();
        while (c.More)
        {
            var (g, gw) = c.Key();
            if (g != 100) { c.Skip(gw); continue; }
            var it = c.Sub(); int item = 0, slot = 0; ulong skin = 0;
            while (it.More) { var (h, hw) = it.Key(); if (h == 2) item = (int)(long)it.Var(); else if (h == 3) slot = (int)it.Var(); else if (h == 16) skin = it.Var(); else it.Skip(hw); }
            if (item != 0) worn.Add((slot, item, skin));
        }
        return string.Join(",", worn.OrderBy(x => x.slot).Select(x => $"{x.item}.{x.skin}"));
    }
}
