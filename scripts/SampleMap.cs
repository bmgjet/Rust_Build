using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// sample29: builds the "every server plugin feature" sample map on a generated map.
//   DebugSampleMapGen(png, seed)        procedural 4000 m map from a heightmap PNG (multi island, every monument, cargo path)
//   DebugSampleBuild(outDir, signDir) flattens a "feature park" near the Outpost and adds one of every RustBuildHelper feature,
//                                      saves the map + RustBuildHelper.cs for main / staging + README.txt into outDir
//   DebugSampleState()               result of the async steps
//   DebugSample(op)                  verifier on the open map: "check" = every Server Plugin feature in use (window scan too)
public partial class Main
{
    string _sampleState = "";
    readonly List<(string Feature, Vector3 G, string Where, string Test)> _sampleMapNotes = new();




    async Task SampleMapGen(string png, int seed, int size, int smooth)
    {
        if (_genValues.Count == 0) LoadGenSettings();
        var keep = GenCurrentValues();
        try
        {
            GenSetValues(null);
            var v = _genValues;
            v["map.size"] = size.ToString(); v["map.seed"] = seed.ToString(); v["map.name"] = "RustBuild_Sample";
            v["hm.path"] = png; v["hm.mode"] = "0"; v["hm.min"] = "-2"; v["hm.max"] = "150"; v["hm.smooth"] = smooth.ToString(); v["hm.edge"] = "8";
            v["island.multi"] = "true"; v["gen.ignoreminsize"] = "true"; v["island.minarea"] = "0.05";
            v["mon.every"] = "true";
            v["cargo.on"] = "true"; v["cargo.shore"] = "200";
            v["cp.enabled"] = "false"; v["x28.link"] = "false";
            await RunProcGen();
            _sampleState = "gen done: " + _genLastStatus;
        }
        catch (Exception ex) { _sampleState = "gen failed " + ex.Message; }
        finally { GenSetValues(keep); }
    }


    async Task SampleMapLink(float depth, float slope, bool removeBlockers)
    {
        var log = new List<string>();
        try
        {
            for (int tryN = 0; tryN < 6; tryN++)
            {
                var isl = NzFindIslands();
                if (isl.Count < 2) { _sampleState = "link FAIL fewer than 2 islands"; return; }
                var s = _nz.Clone(); s.Mode = 2; s.IslandA = 0; s.IslandB = 1; s.Depth = depth; s.Slope = slope;
                _nzLastPath = null;
                string r = await NzRun(s, true, true);
                log.Add(r);
                if (_nzLastPath != null && !r.StartsWith("not possible")) { NzClearPreview(); _sampleState = "link ok | " + string.Join(" | ", log); return; }
                var m = System.Text.RegularExpressions.Regex.Match(r, @"a prefab is in the way \(([^)]+)\)");
                if (!m.Success || !removeBlockers) break;
                string name = m.Groups[1].Value;
                // the strait: closest shore points of the two islands (Unity coords)
                Vector2 best = Vector2.Zero; float bd = float.MaxValue;
                foreach (var a in isl[0].Shore.Where((_, k) => k % 3 == 0)) foreach (var b in isl[1].Shore.Where((_, k) => k % 3 == 0)) { float d = a.DistanceSquaredTo(b); if (d < bd) { bd = d; best = (a + b) * 0.5f; } }
                var g = new Vector2(best.X, -best.Y);
                var victim = instances.Where(i => InstAlive(i) && System.IO.Path.GetFileNameWithoutExtension(InstPath(i) ?? "") == name && XZ(i.Node.GlobalPosition).DistanceTo(g) < 1300f)
                    .OrderBy(i => XZ(i.Node.GlobalPosition).DistanceTo(g)).FirstOrDefault();
                if (victim == null || !(InstPath(victim) ?? "").Contains("/autospawn/monument/")) { log.Add("blocker " + name + " not removable"); break; }
                var vp = victim.Node.GlobalPosition;
                var parent = victim.Node.GetParent() as Node3D;
                victim.Deleted = true; deletedMapIndices.Add(victim.MapIndex);
                if (parent != null && victim.Node.IsInsideTree()) parent.RemoveChild(victim.Node);
                if (parent != null) Push(new DeleteOp(this, victim, parent));
                log.Add($"removed {name} at game X {vp.X:0} Z {-vp.Z:0}");
            }
            {   // no rail tunnel fits: zip lines alone
                var s1 = _nz.Clone(); s1.Mode = 1; s1.IslandA = 0; s1.IslandB = 1;
                string r1 = await NzRun(s1, true, true);
                NzClearPreview();
                _sampleState = (r1.StartsWith("not possible") ? "link FAIL | " : "link zip only | ") + string.Join(" | ", log) + " | zip: " + r1;
            }
        }
        catch (Exception ex) { _sampleState = "link FAIL exception " + ex; }
    }


    // ---------------------------------------------------------------- helpers
    static readonly Dictionary<string, string> SampleMapMonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["compound"] = "Outpost", ["bandit_town"] = "Bandit Camp", ["satellite_dish"] = "Satellite Dish", ["sphere_tank"] = "Dome",
        ["harbor_1"] = "Harbor", ["harbor_2"] = "Harbor", ["airfield_1"] = "Airfield", ["powerplant_1"] = "Power Plant",
        ["military_tunnel_1"] = "Military Tunnel", ["trainyard_1"] = "Train Yard", ["water_treatment_plant_1"] = "Water Treatment Plant",
        ["launch_site_1"] = "Launch Site", ["excavator_1"] = "Giant Excavator", ["junkyard_1"] = "Junkyard", ["lighthouse"] = "Lighthouse",
        ["gas_station_1"] = "Oxum's Gas Station", ["supermarket_1"] = "Abandoned Supermarket", ["warehouse"] = "Mining Outpost",
        ["mining_quarry_a"] = "Stone Quarry", ["mining_quarry_b"] = "Sulfur Quarry", ["mining_quarry_c"] = "HQM Quarry",
        ["radtown_small_3"] = "Sewer Branch", ["nuclear_missile_silo"] = "Missile Silo", ["ferry_terminal_1"] = "Ferry Terminal",
        ["arctic_research_base_a"] = "Arctic Research Base", ["fishing_village_a"] = "Fishing Village", ["fishing_village_b"] = "Fishing Village",
        ["fishing_village_c"] = "Fishing Village", ["stables_a"] = "Ranch", ["stables_b"] = "Large Barn", ["oilrig_1"] = "Large Oil Rig", ["oilrig_2"] = "Oil Rig",
    };
    static string SampleMapNice(string path)
    {
        string n = System.IO.Path.GetFileNameWithoutExtension(path ?? "");
        if (SampleMapMonNames.TryGetValue(n, out var s)) return s;
        n = n.Replace('_', ' ');
        return n.Length > 0 ? char.ToUpper(n[0]) + n[1..] : n;
    }
    List<Inst> SampleMapMonuments() => instances.Where(i => InstAlive(i) && (InstPath(i) ?? "").Contains("/autospawn/monument/")).ToList();
    string SampleMapWhere(Vector3 g)
    {
        var m = SampleMapMonuments().Where(i => !(InstPath(i) ?? "").Contains("/monument/offshore/") || true)
            .OrderBy(i => XZ(i.Node.GlobalPosition).DistanceTo(XZ(g))).FirstOrDefault();
        if (m == null) return "";
        float d = XZ(m.Node.GlobalPosition).DistanceTo(XZ(g));
        var dv = XZ(g) - XZ(m.Node.GlobalPosition);
        string dir = d < 1f ? "" : SampleMapDir(dv.X, -dv.Y);
        return d < 60f ? "at " + SampleMapNice(InstPath(m)) : $"{d:0} m {dir} of {SampleMapNice(InstPath(m))}";
    }
    static string SampleMapDir(float dx, float dz)   // game axes: +Z north, +X east
    {
        string[] n = { "east", "north-east", "north", "north-west", "west", "south-west", "south", "south-east" };
        int k = (int)Mathf.PosMod(Mathf.Round(Mathf.Atan2(dz, dx) / (Mathf.Pi / 4f)), 8f);
        return n[k];
    }
    void SampleMapNote(string feature, Vector3 g, string test, string where = null) => _sampleMapNotes.Add((feature, g, where ?? SampleMapWhere(g), test));

    bool SampleMapNearPath(Vector2 p, float r) => _world.paths.Any(pd => pd.nodes != null && pd.nodes.Any(n => new Vector2(n.x - p.X, -n.z - p.Y).Length() < r));

    // flattest dry spot (radius r) between dMin and dMax from c, away from monuments and paths
    Vector2? SampleMapFindSpot(Vector2 c, float dMin, float dMax, float r, float monClear, float pathClear)
    {
        float half = _heightSize * 0.5f - r - 80f;
        var mons = SampleMapMonuments().Select(i => XZ(i.Node.GlobalPosition)).ToList();
        Vector2? best = null; float bestS = float.MaxValue;
        for (float d = dMin; d <= dMax; d += 25f)
            for (int k = 0, n = Math.Max(8, (int)(Mathf.Tau * d / 25f)); k < n; k++)
            {
                float a = Mathf.Tau * k / n; var p = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * d;
                if (Mathf.Abs(p.X) > half || Mathf.Abs(p.Y) > half) continue;
                if (mons.Any(m => m.DistanceTo(p) < monClear)) continue;
                float mn = float.MaxValue, mx = float.MinValue;
                for (float dx = -r; dx <= r; dx += r / 4f)
                    for (float dz = -r; dz <= r; dz += r / 4f)
                    {
                        if (dx * dx + dz * dz > r * r * 1.01f) continue;
                        float h = HeightAt(p.X + dx, p.Y + dz); mn = Mathf.Min(mn, h); mx = Mathf.Max(mx, h);
                    }
                if (mn < 4f) continue;
                float s = (mx - mn) + d * 0.004f;
                if (s >= bestS) continue;
                if (SampleMapNearPath(p, pathClear)) continue;
                bestS = s; best = p;
            }
        return best;
    }

    // flat pad (radius r, blend b) at its median height; prefabs (not monuments) on it removed
    float SampleMapFlatten(Vector2 c, float r, float b)
    {
        var hs = new List<float>();
        for (float dx = -r; dx <= r; dx += 8f) for (float dz = -r; dz <= r; dz += 8f) if (dx * dx + dz * dz <= r * r) hs.Add(HeightAt(c.X + dx, c.Y + dz));
        hs.Sort(); float target = Mathf.Max(hs[hs.Count / 2], 5f);
        int res = _heightRes; float mps = _heightSize / (res - 1f), half = _heightSize * 0.5f;
        short tRaw = (short)Math.Clamp(Math.Round((target - YOff) / MaxH * 32766f), 0, 32766);
        var before = (short[])_heightRaw.Clone();
        int i0 = Math.Max(0, (int)((c.Y - r - b + half) / mps)), i1 = Math.Min(res - 1, (int)((c.Y + r + b + half) / mps) + 1);
        int j0 = Math.Max(0, (int)((c.X - r - b + half) / mps)), j1 = Math.Min(res - 1, (int)((c.X + r + b + half) / mps) + 1);
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                float x = -half + j * mps, z = -half + i * mps, d = new Vector2(x - c.X, z - c.Y).Length();
                if (d >= r + b) continue;
                float w = d <= r ? 1f : 1f - (d - r) / b; w = w * w * (3f - 2f * w);
                int idx = i * res + j;
                _heightRaw[idx] = (short)Mathf.Round(Mathf.Lerp(_heightRaw[idx], tRaw, w));
            }
        RecomputeDecimated();
        RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
        Push(new HeightmapOp(this, before, (short[])_heightRaw.Clone()));
        // decor on the pad and its slope
        var ops = new List<IUndoable>();
        foreach (var ins in instances.Where(i => InstAlive(i) && XZ(i.Node.GlobalPosition).DistanceTo(c) < r + b + 5f).ToList())
        {
            string p = InstPath(ins) ?? "";
            if (p.Contains("/monument/")) continue;
            var parent = ins.Node.GetParent() as Node3D;
            ins.Deleted = true; deletedMapIndices.Add(ins.MapIndex);
            if (parent != null && ins.Node.IsInsideTree()) parent.RemoveChild(ins.Node);
            if (parent != null) ops.Add(new DeleteOp(this, ins, parent));
        }
        if (ops.Count > 0) Push(new CompositeOp("sample pad", ops));
        return target;
    }

    Inst SampleMapPlace(string path, Vector2 p, float yawDeg, float lift = 0.02f)
    {
        var go = ResolveDataGo(path);
        if (go == null) { _sampleMapFails.Add("unresolved " + path); return null; }
        var node = PlacePrefabXf(go, path, new GTransform(Basis.FromEuler(new Vector3(0, Mathf.DegToRad(yawDeg), 0)), new Vector3(p.X, HeightAt(p.X, p.Y) + lift, p.Y)));
        if (node == null) { _sampleMapFails.Add("place " + path); return null; }
        world.AddChild(node);
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        Push(new PlaceOp(this, ins, world));
        return ins;
    }
    static float SampleMapFace(Vector2 from, Vector2 to) { var d = to - from; return Mathf.RadToDeg(Mathf.Atan2(d.X, d.Y)) + 180f; }   // yaw that turns a sign's painted side (-Z) towards `to`

    void SampleMapScale(Inst ins, float s)
    {
        var b = ins.Node.GlobalTransform;
        var a = new GTransform(b.Basis.ScaledLocal(new Vector3(s, s, s)), b.Origin);
        ins.Node.GlobalTransform = a; ins.Modified = true;
        Push(new TransformOp(this, ins, b, a));
    }

    readonly List<string> _sampleMapFails = new();


    async Task SampleMapBuildAsync(string outDir, string signDir)
    {
        _sampleMapNotes.Clear(); _sampleMapFails.Clear();
        var log = new List<string>();
        try
        {
            if (_playMode) ExitPlayMode();
            if (_pathPanel == null) BuildPathPanel();
            if (_extWin == null) BuildExtWindow();
            string Sign(string n) => System.IO.Path.Combine(signDir, n);
            var mons = SampleMapMonuments();
            Inst MonWith(Func<MonumentSettingsInfo, bool> f, params string[] prefer)
            {
                foreach (var p in prefer) { var m = mons.FirstOrDefault(i => InstPath(i).Contains("/" + p + ".prefab") && MonumentServerSettingsOf(i) is MonumentSettingsInfo si && f(si)); if (m != null) return m; }
                return mons.FirstOrDefault(i => MonumentServerSettingsOf(i) is MonumentSettingsInfo si && f(si));
            }
            // 1. the feature park near the Outpost (or the middle of the biggest land)
            var outpost = MonWith(i => i.Zones.Count > 0, "compound", "bandit_town", "stables_a", "fishing_village_a");
            Vector2 anchor = outpost != null ? XZ(outpost.Node.GlobalPosition) : Vector2.Zero;
            var spot = SampleMapFindSpot(anchor, 260f, 900f, 85f, 230f, 115f) ?? SampleMapFindSpot(anchor, 200f, 1600f, 70f, 180f, 90f);
            if (spot == null) { _sampleState = "FAIL no flat spot for the feature park"; return; }
            var P = spot.Value;
            float padY = SampleMapFlatten(P, 85f, 45f);
            log.Add($"park at game X {P.X:0} Z {-P.Y:0} (h {padY:0.0}), {SampleMapWhere(new Vector3(P.X, 0, P.Y))}");
            Vector2 At(float dx, float dz) => P + new Vector2(dx, dz);
            void Label(string img, Vector2 at)
            {
                var s = SampleMapPlace("assets/prefabs/deployable/signs/sign.large.wood.prefab", at, SampleMapFace(at, P));
                if (s == null) return;
                string r = ExtSetImageFromFile(s, 0, Sign(img));
                if (!r.StartsWith("[mapext] image")) _sampleMapFails.Add("label " + img + ": " + r);
            }
            Vector3 G(Vector2 p) => new(p.X, HeightAt(p.X, p.Y), p.Y);

            // 2. signs, skins, scale, managed deployable (core + ext-vehicles)
            {
                var c = At(0, -45);
                Label("label_signs.png", c + new Vector2(0, 8));
                _extFit.Select(0); _extSpread.ButtonPressed = false;
                var big = SampleMapPlace("assets/prefabs/deployable/signs/sign.huge.wood.prefab", c + new Vector2(-14, 0), SampleMapFace(c, P));
                _extFit.Select(2);   // stretch: the whole banner on the wide sign
                if (big != null) { var r = ExtSetImageFromFile(big, 0, Sign("sample_banner.png")); if (!r.StartsWith("[mapext] image")) _sampleMapFails.Add("banner: " + r); }
                _extFit.Select(0);
                var frame = SampleMapPlace("assets/prefabs/deployable/signs/sign.pictureframe.landscape.prefab", c + new Vector2(-4, 0), SampleMapFace(c, P), 1.2f);
                if (frame != null) { var r = ExtSetImageFromFile(frame, 0, Sign("sample_anim.gif")); if (!r.StartsWith("[mapext] image")) _sampleMapFails.Add("gif frame: " + r); }
                var large = SampleMapPlace("assets/prefabs/deployable/signs/sign.large.wood.prefab", c + new Vector2(3, 0), SampleMapFace(c, P));
                if (large != null) { var r = ExtSetImageFromFile(large, 0, Sign("sample_anim.gif")); if (!r.StartsWith("[mapext] image")) _sampleMapFails.Add("gif sign: " + r); }
                _extSpread.ButtonPressed = true; _extFit.Select(2);
                var neon = SampleMapPlace("assets/prefabs/misc/xmas/neon_sign/sign.neon.xl.animated.prefab", c + new Vector2(10, 0), SampleMapFace(c, P));
                if (neon != null) { var r = ExtSetImageFromFile(neon, 0, Sign("sample_anim.gif")); if (!r.StartsWith("[mapext] image")) _sampleMapFails.Add("neon: " + r); }
                _extSpread.ButtonPressed = false; _extFit.Select(0);
                var box = SampleMapPlace("assets/prefabs/deployable/large wood storage/box.wooden.large.prefab", c + new Vector2(16, 2), 0);
                if (box != null) ExtSetSkin(box, ExtensionDataBoxSkin);   // ext32: real workshop skins (the old ids were prefab ids)
                var door = SampleMapPlace("assets/prefabs/building/door.hinged/door.hinged.wood.prefab", c + new Vector2(20, 2), 0);
                if (door != null) ExtSetSkin(door, ExtensionDataDoorSkin);
                var furnace = SampleMapPlace("assets/prefabs/deployable/furnace/furnace.prefab", c + new Vector2(16, -4), 0);
                if (furnace != null) SampleMapScale(furnace, 1.6f);
                var small = SampleMapPlace("assets/prefabs/deployable/signs/sign.small.wood.prefab", c + new Vector2(22, -4), SampleMapFace(c, P));
                SampleMapNote("Sign images (still PNG banner on a huge wooden sign)", G(c + new Vector2(-14, 0)), "Look at the huge wooden sign: the Rust Build banner is painted on it (still image). Players cannot repaint it, admins can. Console: rustbuild.status.");
                SampleMapNote("Animated GIF signs (picture frame, large wooden sign, neon sign with the GIF spread over its frames)", G(c), "The picture frame and the large wooden sign play the animation (server switches frames); the neon sign animates by itself and is powered by the plugin.");
                SampleMapNote("Skin IDs (large wood box, wooden door)", G(c + new Vector2(18, 2)), "The large box and the wooden door show their workshop skins.");
                SampleMapNote("Scale (furnace at 1.6x)", G(c + new Vector2(16, -4)), "The furnace is drawn 1.6 times its normal size.");
                SampleMapNote("Managed deployable (small wooden sign: respawns, cannot be damaged or picked up)", G(c + new Vector2(22, -4)), "Hit or pick up the small wooden sign: it is protected; destroy it as admin (ent kill) and it comes back within 12 minutes.");
                if (small == null) _sampleMapFails.Add("small sign");
            }

            // 3. IO: generator -> switch -> light; generator -> button -> door controller on a key-locked door
            {
                var c = At(48, -22);
                Label("label_io.png", c + new Vector2(-8, 8));
                string Ty(string n) => IoTypePaths[Array.IndexOf(IoTypeNames, n)];
                var gen = SampleMapPlace(Ty("Generator (static)"), c, 0); var sw = SampleMapPlace(Ty("SimpleSwitch"), c + new Vector2(2, 0), 0); var light = SampleMapPlace(Ty("SimpleLight"), c + new Vector2(4, 0), 0);
                var gen2 = SampleMapPlace(Ty("Generator (static)"), c + new Vector2(0, -5), 0); var btn = SampleMapPlace(Ty("PressButton"), c + new Vector2(2, -5), 0);
                var door = SampleMapPlace("assets/prefabs/building/door.hinged/door.hinged.metal.prefab", c + new Vector2(7, -5), 0);
                var dc = SampleMapPlace(Ty("DoorController"), c + new Vector2(7.3f, -5), 0);
                int R(Inst i) { if (i == null) return -1; bool d = _ioDirty; int r = EnsureRec(i); _ioDirty = d; return r; }
                int rg = R(gen), rs = R(sw), rl = R(light), rg2 = R(gen2), rb = R(btn), rd = R(dc);
                if (new[] { rg, rs, rl, rg2, rb, rd }.Any(x => x < 0)) _sampleMapFails.Add($"io records {rg} {rs} {rl} {rg2} {rb} {rd}");
                else
                {
                    if (!IOConnect(rg, 0, rs, 0, -1, -1)) _sampleMapFails.Add("wire gen->switch");
                    if (!IOConnect(rs, 0, rl, 0, -1, -1)) _sampleMapFails.Add("wire switch->light");
                    if (!IOConnect(rg2, 0, rb, 0, -1, -1)) _sampleMapFails.Add("wire gen2->button");
                    if (!IOConnect(rb, 0, rd, 0, -1, -1)) _sampleMapFails.Add("wire button->door controller");
                }
                if (door != null)
                {
                    var dl = LkDoorsNear(door.Node.GlobalPosition, 2f).FirstOrDefault(d => d.Ent == door.Node);
                    var kl = dl != null ? SampleMapPlace(LockKeyPath, XZ(dl.Anchor.Origin), 0) : null;
                    if (kl != null) { var r = LockSnapToDoor(kl); if (!r.StartsWith("snapped")) _sampleMapFails.Add("key lock: " + r); }
                    else _sampleMapFails.Add("key lock not placed");
                }
                SampleMapNote("IO / electricity (static generator -> switch -> light)", G(c + new Vector2(2, 0)), "Turn the switch on: the light comes on. Map IO cannot be damaged, looted or rewired (admin: /showiowires).");
                SampleMapNote("Door controller + key lock (generator -> press button -> door controller on a key-locked metal door)", G(c + new Vector2(7, -5)), "The door has a key lock nobody has the key for. Press the button next to the generator: the door controller opens the door. Console: rustbuild.locks.");
            }

            // 4. code lock
            {
                var c = At(48, 14);
                Label("label_codelock.png", c + new Vector2(-6, 4));
                var door = SampleMapPlace("assets/prefabs/building/door.hinged/door.hinged.metal.prefab", c, SampleMapFace(c, P));
                var dl = door != null ? LkDoorsNear(door.Node.GlobalPosition, 2f).FirstOrDefault(d => d.Ent == door.Node) : null;
                var cl = dl != null ? SampleMapPlace(LockCodePath, XZ(dl.Anchor.Origin), 0) : null;
                if (cl != null) { var r = LockSnapToDoor(cl); if (!r.StartsWith("snapped")) _sampleMapFails.Add("code lock: " + r); var r2 = LockSetCode(cl, "1234"); if (!r2.StartsWith("code set")) _sampleMapFails.Add("code: " + r2); }
                else _sampleMapFails.Add("code lock not placed");
                SampleMapNote("Code lock (code 1234)", G(c), "The metal door is locked with a code lock. Enter 1234 to open it.");
                // a lockable storage box with a code lock (Add Locks Automatically)
                var lbox = SampleMapPlace("assets/prefabs/deployable/large wood storage/box.wooden.large.prefab", c + new Vector2(5, 0), SampleMapFace(c, P) + 180f);
                if (lbox != null)
                {
                    var r3 = LocksAuto(new[] { lbox }, 2, "2929");
                    if (!instances.Any(i => InstAlive(i) && LockKind(InstPath(i)) == 2 && LockCode(i) == "2929")) _sampleMapFails.Add("box lock: " + r3);
                    SampleMapNote("Code lock on a storage box (code 2929)", G(c + new Vector2(5, 0)), "The large wood box next to the door has a code lock: enter 2929 to open it.");
                }
            }

            // 5. teleport doors: park door <-> door on a lookout 300-700 m away (two-way), button -> lookout door (one-way)
            {
                var c = At(-48, -22);
                Label("label_tpdoor.png", c + new Vector2(0, 8));
                var far = SampleMapFindSpot(P, 350f, 800f, 14f, 120f, 30f) ?? At(-250, 0);
                SampleMapFlatten(far, 12f, 14f);
                Label("label_tpdoor.png", far + new Vector2(0, 6));
                const string TpDoor = "assets/bundled/prefabs/static/door.hinged.industrial_a_a.prefab";
                var a = SampleMapPlace(TpDoor, c, SampleMapFace(c, P)); var b = SampleMapPlace(TpDoor, far, SampleMapFace(far, P));
                var btn = SampleMapPlace("assets/prefabs/io/electric/switches/pressbutton/pressbutton.prefab", c + new Vector2(5, 0), SampleMapFace(c, P));
                if (a != null && b != null)
                {
                    var r = TpLinkTo(a, b, true); if (r != "ok") _sampleMapFails.Add("tp a-b: " + _tpMsg);
                    else TpChange(a, "name", (x, _) => x.Name = "Lookout");
                    if (btn != null && TpLinkTo(btn, b, false) != "ok") _sampleMapFails.Add("tp button: " + _tpMsg);
                }
                SampleMapNote("Teleport doors (two-way: park door <-> lookout door)", G(c), "Open the industrial door: you arrive in front of the lookout door. Open that one to come back. Console: rustbuild.tpdoors.");
                SampleMapNote("Teleport doors: lookout end", G(far), "The other end of the teleport door (opening it brings you back to the park).");
                SampleMapNote("Teleport button (one-way to the lookout)", G(c + new Vector2(5, 0)), "Press the button next to the park door: it takes you to the lookout.");
            }

            // 6. boombox stations
            {
                var c = At(-48, 14);
                Label("label_boombox.png", c + new Vector2(0, 6));
                var sts = BbStations();
                var st = SampleMapPlace("assets/prefabs/voiceaudio/boombox/boombox.static.prefab", c, SampleMapFace(c, P));
                var dep = SampleMapPlace("assets/prefabs/voiceaudio/boombox/boombox.deployed.prefab", c + new Vector2(4, 0), SampleMapFace(c, P));
                if (st != null && sts.Count > 0) { BbSetStation(st, sts[0].Url, ""); BbSetAlways(st, true); BbSetVol(st, 0.6f); }
                if (dep != null && sts.Count > 1) { BbSetStation(dep, sts[1].Url, ""); BbSetAlways(dep, true); BbSetVol(dep, 1f); }
                if (BbOf(st) == null) _sampleMapFails.Add("boombox setting");
                SampleMapNote($"Boombox stations ({(sts.Count > 1 ? sts[0].Name + " / " + sts[1].Name : "radio")}, always powered)", G(c), "Walk up to the two boomboxes: they play their stations without wiring. Console: rustbuild.boombox (play / stop).");
            }

            // 7. loot profile, loot box respawn, vending profile, keycard desk
            {
                var c = At(0, 42);
                Label("label_loot.png", c + new Vector2(0, 8));
                if (_lootEd == null) _lootEd = BuildProfileEditor(false);
                ProfNew(_lootEd); _lootEd.Name.Text = "rustbuild_sample_loot"; ProfAddItem(_lootEd, "scrap"); ProfAddItem(_lootEd, "rifle.ak");
                _lootEd.Loot.items[0].minimum = 50; _lootEd.Loot.items[0].maximum = 100; _lootEd.RespMin.Text = "60"; _lootEd.RespMax.Text = "120"; _lootEd.AmtMin.Text = "2"; _lootEd.AmtMax.Text = "2";
                var e1 = ProfSave(_lootEd); if (e1 != null) _sampleMapFails.Add("loot profile: " + e1);
                if (_vendEd == null) _vendEd = BuildProfileEditor(true);
                ProfNew(_vendEd); _vendEd.Name.Text = "rustbuild_sample_vending"; ProfAddItem(_vendEd, "rifle.ak");
                _vendEd.Vending.items[0].currency = "scrap"; _vendEd.Vending.items[0].currencyAmount = 100;
                var e2 = ProfSave(_vendEd); if (e2 != null) _sampleMapFails.Add("vending profile: " + e2);
                var crate = SampleMapPlace("assets/bundled/prefabs/radtown/crate_normal.prefab", c + new Vector2(-8, 0), 0);
                var dm = SampleMapPlace("assets/bundled/prefabs/radtown/dmloot/dm tier1 lootbox.prefab", c + new Vector2(-4, 0), 0);
                var vm = SampleMapPlace("assets/prefabs/deployable/vendingmachine/npcvendingmachines/npcvendingmachine_attire.prefab", c + new Vector2(3, 0), 180f + SampleMapFace(c, P));
                var desk = SampleMapPlace("assets/bundled/prefabs/radtown/desk_greencard.prefab", c + new Vector2(9, 0), 0);
                if (crate == null || AssignProfile(new List<Inst> { crate }, false, "rustbuild_sample_loot") != 1) _sampleMapFails.Add("assign loot");
                if (vm == null || AssignProfile(new List<Inst> { vm }, true, "rustbuild_sample_vending") != 1) _sampleMapFails.Add("assign vending");
                foreach (var (dir, ext, n) in new[] { (LootPresetDir, LootExt, "rustbuild_sample_loot"), (VendPresetDir, VendExt, "rustbuild_sample_vending") })
                    try { System.IO.File.Delete(System.IO.Path.Combine(dir, n + ext)); } catch { }
                SampleMapNote("Loot profile (crate: 50-100 scrap + an AK, respawns after 1-2 min)", G(c + new Vector2(-8, 0)), "Open the crate: scrap and an AK. Loot it empty, wait 1-2 minutes: it refills. Admin: /showlootspawns.");
                SampleMapNote("Loot box respawn (tier 1 loot box)", G(c + new Vector2(-4, 0)), "Break the loot box: a new one appears after a few minutes.");
                SampleMapNote("Vending profile (AK for 100 scrap)", G(c + new Vector2(3, 0)), "Use the vending machine: it sells an AK for 100 scrap. Admin: /showvendingspawns.");
                SampleMapNote("Keycard desk (green card)", G(c + new Vector2(9, 0)), "A green keycard lies on the desk and respawns after it is taken.");
            }

            // 8. NPC spawners + NPC patrol
            {
                var c = At(42, 52);
                Label("label_npc.png", c + new Vector2(-14, -6));
                int t0 = _npcType; var mn = _npcRespawnMin; var mx = _npcRespawnMax;
                _npcType = 0; _npcRespawnMin = 60; _npcRespawnMax = 120; PlaceNpcAtWorld(c.X, c.Y);
                _npcType = 2; PlaceNpcAtWorld(c.X + 6, c.Y);
                _npcType = t0; _npcRespawnMin = mn; _npcRespawnMax = mx;
                VD N(float dx, float dz) { var p = c + new Vector2(dx, dz); return new VD(p.X, HeightAt(p.X, p.Y), -p.Y); }
                _npNew = new NpCfg();
                NpAdd(new[] { N(-15, -15), N(15, -15), N(15, 15), N(-15, 15) }, "sample patrol");
                NpCfgEdit("sample patrol", q => { q.Route = 0; q.Count = 2; q.Type = NpTypes[0].Prefab; q.Respawn = 120; q.Aggro = 30; q.Wait = 3; q.Speed = 1; });
                SampleMapNote("NPC spawners (scientist + another NPC type, respawn 1-2 min)", G(c), "Two NPCs stand here (spawned by the plugin when no server extension is installed); kill one: it comes back after 1-2 min when nobody is within 30 m.");
                SampleMapNote("NPC patrol (2 scientists walking a 30 m square, needs the server extension)", G(c), "Two scientists walk the square loop round the spawners (the server extension runs patrols; the plugin leaves them to it).");
            }

            // 9. animals + vehicles
            {
                var c = At(-42, 52);
                Label("label_animals.png", c + new Vector2(14, -6));
                SampleMapPlace("assets/rust.ai/agents/bear/bear.prefab", c, 0);
                SampleMapPlace("assets/rust.ai/agents/wolf/wolf2.prefab", c + new Vector2(-6, 4), 90);
                SampleMapPlace("assets/rust.ai/agents/wolf/wolf2.prefab", c + new Vector2(-8, -3), 200);
                LibPlaceAtPoint("assets/content/vehicles/minicopter/minicopter.entity.prefab", G(c + new Vector2(8, 10)));
                LibPlaceAtPoint("assets/content/vehicles/horse/ridablehorse.prefab", G(c + new Vector2(10, -2)));
                CancelPlace(); Select(null);
                SampleMapNote("Respawning animals (bear, 2 wolves)", G(c), "The animals spawn at server start; kill one and it comes back 5 minutes later once nobody is within 100 m. Admin: /showanimalspawns.");
                SampleMapNote("Vehicle spawns (minicopter, horse)", G(c + new Vector2(9, 4)), "A minicopter and a horse wait here; take one away or destroy it: a new one spawns (checked every 12 min, nobody within 80 m).");
            }

            // 10. building skins + wallpaper (a 1x1 hut: adobe foundation, container walls with colour, wallpaper inside)
            {
                var c = At(-20, -62);
                Label("label_bskins.png", c + new Vector2(8, 6));
                float y = HeightAt(c.X, c.Y) + 0.1f;
                Inst Block(string p, int grade, Vector2 at, float yaw, float yy)
                {
                    var go = ResolveDataGo(p); uint id = pool.TryGetId(p) ?? 0u;
                    if (go == null || id == 0) { _sampleMapFails.Add("block " + p); return null; }
                    return SpawnBlock(go, new PrefabData { category = "Decor", id = id, position = new VectorData(at.X, yy, -at.Y), rotation = new VectorData(0, yaw, 0), scale = new VectorData(1, 1, 1) }, p, grade, true);
                }
                const string Found = "assets/prefabs/building core/foundation/foundation.prefab", Wall = "assets/prefabs/building core/wall/wall.prefab", Floor = "assets/prefabs/building core/floor/floor.prefab", Doorway = "assets/prefabs/building core/wall.doorway/wall.doorway.prefab";
                var fo = Block(Found, 2, c, 0, y);
                var w1 = Block(Wall, 3, c + new Vector2(0, 1.5f), 0, y);
                var w2 = Block(Wall, 3, c + new Vector2(1.5f, 0), 90, y);
                var w3 = Block(Wall, 2, c + new Vector2(-1.5f, 0), 270, y);
                var w4 = Block(Doorway, 2, c + new Vector2(0, -1.5f), 180, y);
                var roof = Block(Floor, 2, c, 0, y + 3f);
                var wp = BsWallpapers(1).Skip(1).FirstOrDefault();
                if (fo != null) BsEdit(new[] { fo }, (i, r) => r.Skin = 10220, "sample");
                foreach (var (w, col) in new[] { (w1, 3u), (w2, 5u) }) if (w != null) BsEdit(new[] { w }, (i, r) => { r.Skin = 10221; r.Colour = col; r.W0 = (long)(wp?.Id ?? 0); }, "sample");
                foreach (var w in new[] { w3, w4 }) if (w != null) BsEdit(new[] { w }, (i, r) => { r.Skin = 10223; r.W0 = (long)(wp?.Id ?? 0); r.W1 = (long)(wp?.Id ?? 0); }, "sample");
                if (roof != null) BsEdit(new[] { roof }, (i, r) => r.Skin = 10220, "sample");
                SampleMapNote("Building skins, container colours, wallpaper (adobe foundation + roof, shipping-container walls in two colours, brick walls, wallpaper inside)", G(c), "Look at the hut: adobe foundation and roof, coloured container walls, brick walls; walk in to see the wallpaper. Console: rustbuild.bskins.");
            }

            // 10b. resource entities + junk piles (ext32: the server extension respawns them)
            {
                var c = At(20, 70);
                Label("label_resources.png", c + new Vector2(0, 7));
                foreach (var (rp, dx) in new[] { ("assets/bundled/prefabs/autospawn/resource/ores/metal-ore.prefab", -9f), ("assets/bundled/prefabs/autospawn/resource/ores/sulfur-ore.prefab", -5f), ("assets/bundled/prefabs/autospawn/resource/ores/stone-ore.prefab", -1f), ("assets/prefabs/misc/junkpile/junkpile_a.prefab", 4f), ("assets/prefabs/misc/junkpile/junkpile_c.prefab", 10f) })
                    if (SampleMapPlace(rp, c + new Vector2(dx, 0), 0) == null) _sampleMapFails.Add("place " + rp);
                SampleMapNote("Resource entities (metal, sulfur and stone ore)", G(c + new Vector2(-5, 0)), "Mine the three ore nodes: they come back after the respawn time (the server extension's resource respawn; its log says '3 resource entities processed').");
                SampleMapNote("Junk piles (two)", G(c + new Vector2(7, 0)), "Search the junk piles: they come back later (the server extension's log says '2 junkpiles processed').");
            }

            // 11. crate event
            {
                var c = At(58, -58);
                Label("label_crate.png", c + new Vector2(-6, 6));
                var crate = SampleMapPlace("assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate.prefab", c, 0);
                if (crate != null) { var r = CevCreate(crate); if (r != "ok") _sampleMapFails.Add("crate event: " + r); else { var ev = CevOf(crate); if (ev != null) log.Add("crate event warnings: " + string.Join("; ", CevWarnings(ev))); } }
                SampleMapNote("Crate event (hackable crate: CH47 brings heavy scientists)", G(c), "Start hacking the locked crate: a CH47 flies in, lands next to it and heavy scientists guard it. Console: rustbuild.crate (now 1 / reset).");
                SampleMapNote("Hack alarm (server extension feature)", G(c), "Hacking the crate also sounds the hack alarm (part of the map extension features).");
            }

            // 12. pump jack (quarry settings), dig area
            {
                var c = At(-66, -40);
                Label("label_pumpjack.png", c + new Vector2(8, 8));
                var pj = SampleMapPlace("assets/bundled/prefabs/static/pumpjack-static.prefab", c, 30);
                if (pj != null) { var r = MonumentServerSettingsSetQuarry(pj, "", -1, -1, new Dictionary<string, float> { ["crude.oil"] = 100 }); if (r != "ok") _sampleMapFails.Add("pump jack: " + r); }
                SampleMapNote("Pump jack settings (runs without fuel, 100 crude oil per cycle)", G(c), "Switch the pump jack on: it needs no fuel and makes 100 crude oil per cycle. Console: rustbuild.quarries.");
                var dc = At(0, 0);
                Label("label_dig.png", dc + new Vector2(0, 26));
                DigMapReset();
                if (_digWin == null || !_digWin.Visible) ToggleDigWindow();
                DigAddArea("Sample park");
                DebugDigShape(4, dc.X, dc.Y, dc.X + 24f, dc.Y, false);
                foreach (var (sn, a, b, w) in new[] { ("scrap", 20, 60, 50), ("metal.refined", 5, 15, 20), ("keycard_green", 1, 1, 5) })
                {
                    DigAddItem(sn); int ix = DigSelArea.Items.Count - 1;
                    DigSet("Dig loot", null, q => { q.Items[ix].Min = a; q.Items[ix].Max = b; q.Items[ix].Weight = w; });
                }
                DigSet("Dig chance of nothing", null, q => { q.Nothing = 10; q.Density = 30; });
                if (_digWin != null && _digWin.Visible) ToggleDigWindow();
                SampleMapNote("Dig loot area (24 m circle in the middle of the park)", G(dc), "Use a metal detector inside the circle: finds come from the area's table (scrap, HQM, green keycard). Console: rustbuild.dig test.");
            }

            // 13. CH47 route round the park
            {
                var r = Ch47CreateAtView(new Vector3(P.X, 0, P.Y));
                if (r != "ok") _sampleMapFails.Add("ch47: " + r);
                Ch47CfgEdit("sample ch47", q => { q.Respawn = 30f; q.Crates = 2; });
                SampleMapNote("CH47 route (300 m circle round the park, drops 2 crates in the park)", G(P), "A CH47 flies the circle 30 minutes after start and drops crates in the park. Console: rustbuild.ch47 now.");
            }

            // 13b. APC (Bradley) path: a stretch of the road nearest to the park
            {
                PathData road = null; int k = -1; float bd = float.MaxValue;
                foreach (var pd in _world.paths.Where(q => (q.name ?? "").StartsWith("Road") && q.nodes?.Length >= 8))
                    for (int i = 0; i < pd.nodes.Length; i++) { float d = new Vector2(pd.nodes[i].x - P.X, -pd.nodes[i].z - P.Y).Length(); if (d < bd) { bd = d; road = pd; k = i; } }
                if (road == null) _sampleMapFails.Add("no road for the APC path");
                else
                {
                    int a = Math.Max(0, k - 12), b = Math.Min(road.nodes.Length - 1, k + 12);
                    var nodes = road.nodes.Skip(a).Take(b - a + 1).Select(n => new VD(n.x, n.y, n.z)).ToArray();
                    var mid = nodes[nodes.Length / 2];
                    var apd = new PathData { name = $"APC path {_apcVizes.Count}", spline = true, width = 3f, nodes = nodes };
                    var apv = AddBlobPathViz(apd, 2, new XElement("interestNodes", VdEl(new VD(mid.x, mid.y, mid.z))), _apcVizes.Count);
                    _apcVizes.Add(apv); _apcDirty = true;
                    Push(new BlobPathOp(this, apv, 2));
                    DeselectPath();
                    SampleMapNote($"APC path: a Bradley patrols {nodes.Length} nodes of {road.name} (back and forth)", new Vector3(mid.x, 0, -mid.z), "A Bradley APC drives this stretch of road and fights players (the plugin runs it on this map). Stay clear unless you want to test it.");
                }
            }

            // 14. monuments: safe zone removed, quarry, puzzle reset
            {
                if (outpost != null)
                {
                    var r = MonumentServerSettingsSetNoSafe(outpost, true); if (r != "ok") _sampleMapFails.Add("safe zone: " + r);
                    SampleMapNote($"Safe zone removed ({SampleMapNice(InstPath(outpost))})", outpost.Node.GlobalPosition, "Walk into the monument: no safe zone and no turrets. Console: rustbuild.safezones (restore).", "at " + SampleMapNice(InstPath(outpost)));
                }
                else _sampleMapFails.Add("no safe-zone monument");
                var q = MonWith(i => i.Quarries.Count > 0 && i.Quarries.Any(x => x.Solid), "mining_quarry_c", "mining_quarry_b", "mining_quarry_a");
                if (q != null)
                {
                    var r = MonumentServerSettingsSetQuarry(q, "lowgradefuel", 2000, -1, null); if (r != "ok") _sampleMapFails.Add("quarry: " + r);
                    SampleMapNote($"Quarry settings ({SampleMapNice(InstPath(q))}: runs on low grade fuel, 2000 work per fuel)", q.Node.GlobalPosition, "Put low grade fuel in the quarry's fuel box and switch it on (diesel is refused). Console: rustbuild.quarries.", "at " + SampleMapNice(InstPath(q)));
                }
                else _sampleMapFails.Add("no quarry monument");
                var pz = MonWith(i => i.Puzzles.Count > 0, "satellite_dish", "sphere_tank", "radtown_small_3", "powerplant_1", "military_tunnel_1", "water_treatment_plant_1", "trainyard_1", "airfield_1");
                if (pz != null)
                {
                    var r = MonumentServerSettingsSetPuzzle(pz, 600f, 45f, 0); if (r != "ok") _sampleMapFails.Add("puzzle: " + r);
                    SampleMapNote($"Puzzle reset ({SampleMapNice(InstPath(pz))}: 10 min, 45 m player radius, no population scaling)", pz.Node.GlobalPosition, "Do the monument's card puzzle; it resets 10 minutes later unless a player is within 45 m. Console: rustbuild.puzzles.", "at " + SampleMapNice(InstPath(pz)));
                }
                else _sampleMapFails.Add("no puzzle monument");
                // spawn30: Outpost / Bandit Camp respawn points, the beach spawn area the generator painted
                foreach (var mp in new[] { "compound", "bandit_town" })
                {
                    var m = mons.FirstOrDefault(i => InstPath(i).Contains("/" + mp + ".prefab"));
                    if (m == null) { _sampleMapFails.Add("no " + mp); continue; }
                    var r = SpawnMonumentsMonSet(m, true); if (r != "ok") _sampleMapFails.Add("monument spawn: " + r);
                    SampleMapNote($"Players can spawn here ({SampleMapNice(InstPath(m))})", m.Node.GlobalPosition, "Die (F1 console: kill): the death screen offers the monument as a respawn point for everyone. Console: rustbuild.spawn.", "at " + SampleMapNice(InstPath(m)));
                }
                var sps = SpawnBeachesCheck(true);
                if (sps == null || sps.Low) _sampleMapFails.Add("beach spawn area low: " + SpawnBeachesText(sps));
                else SampleMapNote($"Beach spawn areas ({SpawnBeachesText(sps)})", SpawnBeachesAnySpot(), "A new player (no bag) wakes up on one of these beaches (View > Overlays > Beach Spawn Areas shows them). Console: rustbuild.spawn test 500 (none at the map centre or inside the ground).", "one of them; all are spread along the coast");
            }

            // 15. cargo ship: stops, no-leave area, sinking
            {
                if (_oceanViz == null) { var r = GenerateCargoPath(200f, false, 100000); log.Add("cargo path: " + r); }
                var nd = _oceanViz?.Data?.nodes;
                if (nd == null || nd.Length < 8) _sampleMapFails.Add("no cargo path");
                else
                {
                    var c = new Vector2(P.X, -P.Y);
                    int near = Enumerable.Range(0, nd.Length).OrderBy(i => new Vector2(nd[i].x, nd[i].z).DistanceTo(c)).First();
                    var a = nd[near]; var b = nd[(near + nd.Length / 2) % nd.Length]; var ar = nd[(near + nd.Length / 4) % nd.Length];
                    CaEdit("sample cargo", q => { q.On = true; q.Sink = true; q.Run = 50f; q.Stops.Clear(); q.Areas.Clear(); q.Stops.Add(new CaStop { X = a.x, Z = a.z, Secs = 300f }); q.Stops.Add(new CaStop { X = b.x, Z = b.z, Secs = 300f }); q.Areas.Add(new CaArea { X = ar.x, Z = ar.z, R = 300f }); });
                    SampleMapNote("Cargo ship stop 1 (waits 5 min)", new Vector3(a.x, 0, -a.z), "rustbuild.cargo spawn starts a cargo ship; it waits 5 minutes here. rustbuild.cargo shows where it is.");
                    SampleMapNote("Cargo ship stop 2 (waits 5 min)", new Vector3(b.x, 0, -b.z), "The second stop on the other side of the map.");
                    SampleMapNote("Cargo no-leave area (300 m)", new Vector3(ar.x, 0, -ar.z), "The cargo ship never starts leaving inside this circle. After 50 min it sinks instead of sailing away (rustbuild.cargo sink to test now).");
                    SampleMapNote("Cargo ship path (the map's own path)", new Vector3(nd[0].x, 0, -nd[0].z), "Admin: /showcargopath draws the path.");
                }
            }

            // 16. player boat near the park's coast
            {
                Vector2? sea = null; float bd = float.MaxValue;
                for (float d = 150f; d < 1400f && sea == null; d += 30f)
                    for (int k = 0; k < 48; k++)
                    {
                        var p = P + new Vector2(Mathf.Cos(Mathf.Tau * k / 48), Mathf.Sin(Mathf.Tau * k / 48)) * d;
                        if (Mathf.Abs(p.X) > _heightSize * 0.45f || Mathf.Abs(p.Y) > _heightSize * 0.45f) continue;
                        float h = HeightAt(p.X, p.Y);
                        if (h > -4f || h < -15f) continue;
                        bool clear = true;
                        for (int t = 0; t < 8 && clear; t++) { var q = p + new Vector2(Mathf.Cos(t * 0.785f), Mathf.Sin(t * 0.785f)) * 25f; if (HeightAt(q.X, q.Y) > -2.5f) clear = false; }
                        if (!clear || SampleMapMonuments().Any(m => XZ(m.Node.GlobalPosition).DistanceTo(p) < 150f)) continue;
                        if (d < bd) { bd = d; sea = p; }
                    }
                if (sea == null) _sampleMapFails.Add("no boat water");
                else
                {
                    var r = BoatDbgBuild("", sea.Value.X, sea.Value.Y);
                    if (_bpMode) ToggleBoatPlanner();
                    if (!r.StartsWith("ok")) log.Add("boat: " + r);
                    if (_boats.Keys.Count(k => BoatParts(k).Any()) == 0) _sampleMapFails.Add("boat not built: " + r);
                    SampleMapNote("Player boat (built in the Boat Building Planner)", new Vector3(sea.Value.X, 0, sea.Value.Y), "On the first start of a save the plugin launches this boat as a real floating player boat (wheel, sail, engine). Console: rustbuild.boats.");
                }
            }

            // 17. underwater lab with loot crates off
            {
                var s = new UwSettings { AutoCount = 1, Seed = 2929, Loot = false, Npcs = true };
                var labs = UwPlanNow(s, true);
                if (labs.Count == 0) _sampleMapFails.Add("no underwater lab spot");
                else
                {
                    var r = await UwBuild(s, labs, false);
                    var mon = _uwLastBuilt.FirstOrDefault(i => _uwRecs.ContainsKey(i));
                    if (mon == null) _sampleMapFails.Add("underwater lab: " + r);
                    else SampleMapNote("Underwater lab with its loot crates switched off (dwellers kept)", mon.Node.GlobalPosition, "Dive into the lab: no loot crates spawn in it, the dwellers do. Console: rustbuild.uwlabs.");
                }
            }

            // 18. island link (built in the procedural / Island Link step): note where it is
            {
                var rail = _world.paths.FirstOrDefault(p => (p.name ?? "").StartsWith("Rail") && _nzLastPath == p) ?? _nzLastPath;
                var zips = (_nzZipInsts ?? new List<Inst>()).Where(InstAlive).ToList();
                if (rail == null && zips.Count >= 2)
                    SampleMapNote("Island link: zip lines across the strait between the North and South Island", (zips[0].Node.GlobalPosition + zips[1].Node.GlobalPosition) * 0.5f, $"Zip line platforms on both shores (X {zips[0].Node.GlobalPosition.X:0}, Z {-zips[0].Node.GlobalPosition.Z:0} and X {zips[1].Node.GlobalPosition.X:0}, Z {-zips[1].Node.GlobalPosition.Z:0}): ride the zip line across.");
                if (rail != null && rail.nodes?.Length > 2)
                {
                    var m = rail.nodes[rail.nodes.Length / 2];
                    SampleMapNote("Island link: rail tunnel under the strait between the North and South Island (+ zip lines)", new Vector3(m.x, 0, -m.z), "Ride a train through the tunnel under the sea, or use the zip line platforms on both shores.");
                }
            }

            // save + plugin + readme
            System.IO.Directory.CreateDirectory(outDir);
            string mapPath = System.IO.Path.Combine(outDir, "RustBuild_Sample_AllFeatures.map");
            Select(null);
            if (!SaveTo(mapPath)) { _sampleState = "FAIL save " + mapPath; return; }
            var counts = PbScan();
            log.Add("plugin scan: " + string.Join(" ", counts.Select(kv => kv.Key + "=" + kv.Value)));
            var missing = ServerPluginBuilder.Features.Where(f => counts.GetValueOrDefault(f.Id) == 0).Select(f => f.Id).ToList();
            if (missing.Count > 0) _sampleMapFails.Add("features not used: " + string.Join(",", missing));
            string src = PbSource();
            var all = ServerPluginBuilder.Features.Select(f => f.Id).ToList();
            foreach (var br in ServerPluginBuilder.Branches)
            {
                string d = System.IO.Path.Combine(outDir, "plugin_" + br);
                System.IO.Directory.CreateDirectory(d);
                System.IO.File.WriteAllText(System.IO.Path.Combine(d, "RustBuildHelper.cs"), ServerPluginBuilder.Build(src, all, $"Built by Rust Build for the {br} game branch with these features: " + string.Join(", ", all), br));
            }
            SampleMapReadme(System.IO.Path.Combine(outDir, "README.txt"), P);
            _sampleState = (_sampleMapFails.Count == 0 ? "ok" : "FAIL " + string.Join("; ", _sampleMapFails)) + " | " + string.Join(" | ", log) + $" | {_sampleMapNotes.Count} notes, saved {mapPath}";
        }
        catch (Exception ex) { _sampleState = "FAIL exception " + ex; }
    }

    void SampleMapReadme(string path, Vector2 park)
    {
        string C(Vector3 g) => $"X {g.X:0}, Z {-g.Z:0}";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Rust Build sample map: every RustBuildHelper server plugin feature");
        sb.AppendLine("=================================================================");
        sb.AppendLine();
        sb.AppendLine($"Map: RustBuild_Sample_AllFeatures.map, {_heightSize:0} m, New Zealand shaped (North and South Island), made with the");
        sb.AppendLine("procedural generator (heightmap step from the New Zealand shape): terrain, rivers, roads, rails and every");
        bool rail = _nzLastPath != null && _world.paths.Contains(_nzLastPath);
        sb.AppendLine("monument that fits, " + (rail ? "a rail tunnel under the strait + zip lines" : "zip lines across the strait") + " between the islands (Island Link), and one of every");
        sb.AppendLine("RustBuildHelper feature.");
        sb.AppendLine();
        sb.AppendLine("Positions are game coordinates (what the game's F1 console 'printpos' shows; X east, Z north).");
        sb.AppendLine($"Most features are in the FEATURE PARK, a flat area at {C(new Vector3(park.X, 0, park.Y))} ({SampleMapWhere(new Vector3(park.X, 0, park.Y))}).");
        sb.AppendLine("Each station in the park has a wooden sign with its name. Teleport there with: teleportpos <x> <height> <z>");
        sb.AppendLine("(e.g. teleportpos " + $"{park.X:0} {HeightAt(park.X, park.Y) + 2f:0} {-park.Y:0}" + ").");
        sb.AppendLine();
        sb.AppendLine("Installing on a test server");
        sb.AppendLine("---------------------------");
        sb.AppendLine("1. Copy plugin_main/RustBuildHelper.cs (normal game) or plugin_staging/RustBuildHelper.cs (staging branch) into");
        sb.AppendLine("   the server's oxide/plugins (or carbon/plugins) folder. Both have every feature switched on.");
        sb.AppendLine("2. Start the server with +server.levelurl (or +server.level with the local file) pointing at the map.");
        sb.AppendLine("3. The console shows what was applied; 'rustbuild.status' shows it again, 'rustbuild.reapply' applies it again.");
        sb.AppendLine("   This map has NPC patrols, so it carries the protected map data block. Rust Build saves all the map's server");
        sb.AppendLine("   extension data there (IO wires, vending / loot profiles, NPC spawners, vehicle spawns, cargo path, APC path), so");
        sb.AppendLine("   with the server extension (Oxide / Carbon) installed the extension runs them and its log lists what it found");
        sb.AppendLine("   (Map entities, Loot profiles, Vending profiles, IO wires, APC Bradleys, NPC spawners, Cargo ship patrol,");
        sb.AppendLine("   resource entities, junkpiles). Without the extension the plugin runs them itself (not the NPC patrol).");
        sb.AppendLine("   Animals respawning, the hack alarm and CH47 landing on map landing zones are plugin features that only run");
        sb.AppendLine("   when no server extension is installed.");
        sb.AppendLine("4. The sign images are in signs/ (sample_banner.png still, sample_anim.gif animated, label_*.png station signs).");
        sb.AppendLine();
        sb.AppendLine("Features");
        sb.AppendLine("--------");
        int n = 0;
        foreach (var (f, g, w, t) in _sampleMapNotes)
        {
            n++;
            sb.AppendLine($"{n,2}. {f}");
            sb.AppendLine($"    Where: {C(g)}{(string.IsNullOrEmpty(w) ? "" : ", " + w)}");
            sb.AppendLine($"    Test:  {t}");
        }
        n++;
        sb.AppendLine($"{n,2}. Map size override");
        sb.AppendLine($"    Where: the whole map ({_heightSize:0} m is inside the game's 1000-6000 m range, so nothing changes here; maps outside it need the plugin before the server starts).");
        sb.AppendLine("    Test:  the console line at start shows the map size the plugin used.");
        System.IO.File.WriteAllText(path, sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n"));
    }

}
