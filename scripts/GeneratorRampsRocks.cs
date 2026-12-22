using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;
using GAABB = Godot.Aabb;
using GTransform = Godot.Transform3D;
using Node = Godot.Node;

namespace RustBuild;

// gen39: generator fixes.
//   • Bridge ramps: prefabs standing on ground a ramp raised move up with it.
//   • "Every monument" warns that its flattening can break canyons, rivers and coastlines (and keeps away from canyons).
//   • A removed rail siding gives its river crossing back: the channel is cut back to the river's cross-section
//     upstream / downstream over the embankment, with River topology, river-bed splat and the water layer (no ramps).
//   • Last generator step "Ground floating rocks" (x39.float, on by default): rocks, cliffs and other generated prefabs
//     whose whole mesh hangs more than 1.5 m over the ground (not resting on another prefab) are lowered onto it.
public partial class Main
{
    const float GeneratorRampsRocksTol = 1.5f;
    public string GeneratorRampsRocksLast = "";

    static bool GeneratorRampsRocksNoLiftPath(string p) => p.Contains("/unique_environment/", System.StringComparison.OrdinalIgnoreCase) || p.Contains("/monument/", System.StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- removed siding: the river channel back
    public readonly List<(Vector2 p, string river, string siding)> GeneratorRampsRocksRestored = new();
    void GeneratorRampsRocksRestoreChannel(PD w, List<PD> rivers, List<IUndoable> ops)
    {
        var wp = BrPts(w); var wc = BrCum(wp);
        foreach (var r in rivers)
        {
            var rp = BrPts(r); var rc = BrCum(rp);
            var hits = new List<BrCross>();
            for (int i = 0; i + 1 < wp.Count; i++)
                for (int j = 0; j + 1 < rp.Count; j++)
                {
                    var a = XZ(wp[i]); var b = XZ(wp[i + 1]); var c = XZ(rp[j]); var d = XZ(rp[j + 1]);
                    if (!RoadClearSegCross(a, b, c, d)) continue;
                    var e = b - a; var f = d - c; float den = e.X * f.Y - e.Y * f.X;
                    if (Mathf.Abs(den) < 1e-6f) continue;
                    float t = ((c.X - a.X) * f.Y - (c.Y - a.Y) * f.X) / den, u = ((c.X - a.X) * e.Y - (c.Y - a.Y) * e.X) / den;
                    float sw = wc[i] + t * e.Length();
                    if (hits.Any(h => Mathf.Abs(h.SWay - sw) < 30f)) continue;
                    hits.Add(new BrCross { Way = w, River = r, Rail = true, SWay = sw, SRiv = rc[j] + u * f.Length(), P = a + e * t });
                }
            foreach (var x in hits)
            {
                float riverY = BrAt(rp, rc, x.SRiv).Y, water = BrWaterAt(x.P, riverY);
                var sec = BrSection(x, rp, rc, water);
                var dir = BrTan(wp, wc, x.SWay); var rt = BrTan(rp, rc, x.SRiv);
                float sin = Mathf.Max(0.3f, Mathf.Abs(dir.X * rt.Y - dir.Y * rt.X));
                float len = Mathf.Min(260f, 2f * (sec.bank + BrBank) / sin + 10f);
                var A2 = x.P - dir * (len * 0.5f); var B2 = x.P + dir * (len * 0.5f);
                var plan = new BrPlan { X = x, A = new Vector3(A2.X, water, A2.Y), B = new Vector3(B2.X, water, B2.Y), Dir = dir, Right = new Vector2(dir.Y, -dir.X), Len = len, YA = water, YB = water,
                                        DeckW = Mathf.Max(4f, w.width) + 2f * 16f, Depth = 0f, WaterY = water, Rw = sec.wet, Bank = sec.bank, NoRamps = true, Info = new BrBuilt() };
                var settleSnap = TsBeginAround(new[] { plan.A, plan.B }, plan.DeckW * 0.5f + 30f);   // gen45: rocks the restored channel leaves hanging
                RoadEndsGuardWays(plan, null); BrTerrain(plan, ops); RoadEndsGuardEnd();   // RoadEnds.cs: never dig out a road / rail running in the river
                TsSettle(settleSnap, null, ops);
                GeneratorRampsRocksRestored.Add((x.P, r.name, w.name));
                GD.Print($"[bridges] {w.name}: river channel of {r.name} restored at ({x.P.X:0}, {x.P.Y:0}) over {len:0} m (wet ±{sec.wet:0} m)");
            }
        }
    }

    // bridge ramps: prefabs standing on ground the ramp raised move up with it (rocks, road signs, boxes were buried)
    void GeneratorRampsRocksLiftOnRamps(int[] idx, short[] olds, short[] news, List<IUndoable> ops)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var d = new Dictionary<int, float>(idx.Length);
        for (int k = 0; k < idx.Length; k++) { float dy = (news[k] - olds[k]) / 32766f * MaxH; if (dy > 0.3f) d[idx[k]] = dy; }
        if (d.Count == 0) return;
        int moved = 0;
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string p = InstPath(ins) ?? "";
            if (GeneratorRampsRocksNoLiftPath(p) || p.Contains("bridge", System.StringComparison.OrdinalIgnoreCase)) continue;
            var o = ins.Node.GlobalPosition;
            int c = Mathf.RoundToInt((o.X + half) / mps), r = Mathf.RoundToInt((o.Z + half) / mps);
            if (c < 0 || r < 0 || c >= res || r >= res || !d.TryGetValue(r * res + c, out float dy)) continue;
            float g0 = -500f + (_heightRaw[r * res + c] - (short)System.Math.Round(dy / MaxH * 32766f)) / 32766f * 1000f;
            if (Mathf.Abs(o.Y - g0) > 6f) continue;   // only what stood on the old ground
            if (DcIsRock(p) && (dy = BridgeRailRampsRockLift(ins, d)) < 0.3f) continue;   // gen45 (BridgeRailRamps.cs): a rock rises only as much as all of its footprint
            var t0 = ins.Node.GlobalTransform; var t1 = t0; t1.Origin += new Vector3(0, dy, 0);
            ins.Node.GlobalTransform = t1; ins.Modified = true; ops.Add(new TransformOp(this, ins, t0, t1)); moved++;
        }
        if (moved > 0) GD.Print($"[bridges] {moved} prefab(s) on the ramps moved up with the ground");
    }

    // ---------------------------------------------------------------- "Every monument" warning
    const string GeneratorRampsRocksEveryText = "Every monument forces at least one of each monument onto the map. Where there is no room, it flattens land to make room, which can break terrain features nearby, such as canyons, rivers and coastlines. Leave it off for maps like the game makes.";
    void GeneratorRampsRocksEveryWarnHook(CheckBox c)
    {
        c.Toggled += on =>
        {
            if (!on) return;
            Notify("Every monument is on: " + GeneratorRampsRocksEveryText, LogWarn);
            var dlg = new AcceptDialog { Title = "Every monument", DialogText = GeneratorRampsRocksEveryText, DialogAutowrap = true, MinSize = new Vector2I(440, 0) };
            dlg.Confirmed += dlg.QueueFree; dlg.Canceled += dlg.QueueFree;
            AddChild(dlg); dlg.PopupCentered();
        };
    }

    // ---------------------------------------------------------------- generator step: floating rocks / prefabs grounded
    bool GeneratorRampsRocksFloatOn() => GenS("x39.float") != "false";
    void GeneratorRampsRocksStepRow(VBoxContainer list)   // Hook (GeneratorStepsStepRows)
    {
        var cb = new CheckBox { Text = "Ground floating rocks", ButtonPressed = GeneratorRampsRocksFloatOn(), Name = "P39_float", TooltipText = "Very last step: rocks, cliffs and other generated prefabs left hanging in the air by a step that changed the ground after they were placed are lowered onto the ground. Rocks and cliffs are judged by their mesh (underside or open bottom edge) and lowered up to 2 m, else removed. The result lists how many." };
        cb.Toggled += on => GeneratorStepsSet("x39.float", on ? "true" : "false");
        list.AddChild(cb);
    }

    // floating rocks / generated prefabs (Double Check's rule: the whole mesh over the highest ground under its middle, not resting on another prefab)
    List<DcIssue> GeneratorRampsRocksFloating(bool buriedToo = false)
    {
        var keys = new[] { "dc.monuments", "dc.rocks", "dc.other", "dc.all", "dc.tolabove", "dc.tolbelow", "dc.ignore" };
        var saved = keys.ToDictionary(k => k, k => _genValues.TryGetValue(k, out var v) ? v : null);
        _genValues["dc.monuments"] = "false"; _genValues["dc.rocks"] = "true"; _genValues["dc.other"] = "true"; _genValues["dc.all"] = "false";
        _genValues["dc.tolabove"] = GeneratorRampsRocksTol.ToString(GenInv); _genValues["dc.tolbelow"] = buriedToo ? "3" : "100000";
        string ig = saved.TryGetValue("dc.ignore", out var ig0) && ig0 != null ? ig0 : DcFields.First(f => f.Key == "dc.ignore").Def;
        _genValues["dc.ignore"] = ig + ",sound-emitter,/sound";   // invisible sound emitters follow the river path height
        try { return DcCheckPrefabs().Where(i => i.Kind == "floating" || (buriedToo && i.Kind == "buried")).ToList(); }
        finally { foreach (var kv in saved) { if (kv.Value == null) _genValues.Remove(kv.Key); else _genValues[kv.Key] = kv.Value; } }
    }

    async Task<string> GeneratorRampsRocksFloatStepAsync()
    {
        await BusyFrames(1);
        if (_heightRaw == null) return "";
        var all = GeneratorRampsRocksFloating(true);
        var fl = all.Where(i => i.Kind == "floating").ToList();
        // props (signs, boxes, barrels …) a later step buried under raised ground: back on top of it (rocks may be sunk on purpose)
        var bu = all.Where(i => i.Kind == "buried" && !DcIsRock(InstPath(i.Ins) ?? "")).ToList();
        if (fl.Count == 0 && bu.Count == 0) return GeneratorRampsRocksLast = "floating rocks: none";
        int mark = _undoTop, n = 0, nb = 0;
        foreach (var i in fl) n += DcFixPrefab(i, false);
        foreach (var i in bu)
        {
            if (!InstAlive(i.Ins) || !DcWorldAabb(i.Ins, out var box)) continue;
            var t0 = i.Ins.Node.GlobalTransform; var t1 = t0; t1.Origin += new Vector3(0, i.Amount + box.Size.Y - 0.05f, 0);
            i.Ins.Node.GlobalTransform = t1; i.Ins.Modified = true; Push(new TransformOp(this, i.Ins, t0, t1)); nb++;
        }
        UndoFold(mark, "ground floating rocks");
        GeneratorRampsRocksLast = (fl.Count > 0 ? $"floating rocks: {n} of {fl.Count} lowered onto the ground (worst {fl.Max(i => i.Amount):0.0} m: {fl.OrderByDescending(i => i.Amount).First().Name})" : "floating rocks: none") + (nb > 0 ? $"; {nb} buried prop(s) raised onto the ground" : "");
        GD.Print("[rerun] " + GeneratorRampsRocksLast + " | " + string.Join("; ", fl.Take(12).Select(i => $"{i.Name} {i.Amount:0.0} m at ({i.At.X:0}, {-i.At.Z:0})")));
        return GeneratorRampsRocksLast;
    }

    GAABB? GeneratorRampsRocksPrefabBox(string path)
    {
        if (_generatorFixesBox.TryGetValue(path, out var c)) return c;
        GAABB? res = null;
        var go = ResolveDataGo(path);
        var node = go == null ? null : PlacePrefabXf(go, path, GTransform.Identity);
        if (node != null)
        {
            GAABB b = default; bool any = false;
            void Walk(Node nd, GTransform xf)
            {
                foreach (var ch in nd.GetChildren())
                {
                    if (ch is not Node3D c3) continue;
                    var cxf = xf * c3.Transform;
                    string nm = c3.Name.ToString();
                    if (c3 is MeshInstance3D mi && mi.Mesh != null && c3.Visible && nm.IndexOf("LOD1") < 0 && nm.IndexOf("LOD2") < 0 && nm.IndexOf("LOD3") < 0)
                    { var w = cxf * mi.Mesh.GetAabb(); b = any ? b.Merge(w) : w; any = true; }
                    Walk(c3, cxf);
                }
            }
            Walk(node, GTransform.Identity);
            node.QueueFree();
            if (any) res = b;
        }
        return _generatorFixesBox[path] = res;
    }

    bool _generatorFixesNoSiteCheck;

    // Godot-space bounds (identity placement) of a prefab's LOD0 meshes, cached
    readonly Dictionary<string, GAABB?> _generatorFixesBox = new();
}
