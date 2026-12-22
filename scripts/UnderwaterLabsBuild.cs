extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Xml.Linq;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;
using UV3 = wg::UnityEngine.Vector3;
using UQ = wg::UnityEngine.Quaternion;

namespace RustBuild;

// Underwater Lab Generator: placing a plan (one undo step: monument + modules + the lab record), and the per-lab
// record "game spawners off" (crates / dwellers inside the modules are part of the game's module prefabs; a map can't
// leave them out, so the record tells RustBuildHelper to switch those spawn groups off on the server).
// Saved in the RustBuild data: <uwlabs><lab id x y z loot npc x0 y0 z0 x1 y1 z1 lx0 … lz1/></uwlabs> (monument prefab id +
// Unity position; world box of the lab for the plugin; the same box in the monument's own space for the editor).
// Co-op kind "uwlab" (one item per lab monument with a record).
public partial class Main
{
    sealed class UwRec { public bool Loot = true, Npcs = true; public UV3 LMin, LMax; public UwRec Clone() => (UwRec)MemberwiseClone(); }
    readonly Dictionary<Inst, UwRec> _uwRecs = new();
    readonly List<XElement> _uwUnmatched = new();
    IUndoable _uwLastOp; List<Inst> _uwLastBuilt = new();

    void UwSetRec(Inst ins, UwRec r) { if (ins == null) return; if (r == null || (r.Loot && r.Npcs)) _uwRecs.Remove(ins); else _uwRecs[ins] = r.Clone(); }

    sealed class UwRecOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly UwRec before, after;
        public string Label => "lab spawners";
        public UwRecOp(Main m, Inst ins, UwRec b, UwRec a) { this.m = m; this.ins = ins; before = b?.Clone(); after = a?.Clone(); }
        public void DoUndo() => m.UwSetRec(ins, before);
        public void DoRedo() => m.UwSetRec(ins, after);
    }

    // Places the labs (Unity poses) as one undo step. Returns a summary.
    async Task<string> UwBuild(UwSettings s, List<UwLab> labs, bool ui)
    {
        if (world == null || bundles == null) return "no map";
        if (CoopViewOnly) return "view only: you can't place prefabs";
        var items = new List<(string path, UV3 pos, UQ rot, int lab, bool mon)>();
        for (int li = 0; li < labs.Count; li++)
        {
            var lab = labs[li];
            items.Add((lab.Mon.Path, lab.RootPos, lab.RootRot, li, true));
            foreach (var sg in lab.Segs) if (!sg.Start && sg.Path != null) items.Add((sg.Path, sg.Pos, sg.Rot, li, false));
        }
        if (items.Count == 0) return "nothing to place";
        var ops = new List<IUndoable>(); var made = new List<Inst>();
        var mons = new Inst[labs.Count];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Busy b = ui ? BusyBegin($"Building underwater lab{(labs.Count > 1 ? "s" : "")} ({items.Count} prefabs)", true) : null;
        try
        {
            if (ui) { await BusyFrames(2); await GridWarmAsync(b, items.Select(i => i.path).Distinct().ToList(), 0, items.Count); }
            var gids = labs.Select(_ => s.Group ? ++_groupCounter : 0).ToArray();
            int done = 0;
            foreach (var it in items)
            {
                if (b?.Cancelled ?? false) break;
                done++;
                var go = ResolveDataGo(it.path);
                if (go == null) continue;
                var xf = UnityToGodotXf(new Vector3(it.pos.x, it.pos.y, it.pos.z), new GQuat(it.rot.x, it.rot.y, it.rot.z, it.rot.w));
                var node = PlacePrefabXf(go, it.path, xf);
                if (node == null) continue;
                world.AddChild(node);
                uint id = pathToId.TryGetValue(it.path, out var pid) ? pid : (pool.TryGetId(it.path) ?? 0u);
                var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = it.path, Modified = true, GroupId = gids[it.lab] };
                instances.Add(ins); _newPlacements.Add(it.path); made.Add(ins);
                ops.Add(new PlaceOp(this, ins, world));
                if (it.mon) mons[it.lab] = ins;
                if (ui && (done & 7) == 0) { BusyReport(b, done / (float)items.Count, $"{done} / {items.Count}"); await BusyYield(b); }
            }
            if (b?.Cancelled ?? false)
            {
                foreach (var ins in made) { instances.Remove(ins); _newPlacements.Remove(ins.NewPath); if (GodotObject.IsInstanceValid(ins.Node)) { ins.Node.GetParent()?.RemoveChild(ins.Node); ins.Node.QueueFree(); } }
                return "cancelled — nothing placed";
            }
            for (int li = 0; li < labs.Count; li++)
            {
                if (gids[li] != 0) _customGroupNames[gids[li]] = "underwater lab";
                if (mons[li] == null || (s.Loot && s.Npcs)) continue;
                var (mn, mx) = UwLabLocalBox(labs[li]);
                var rec = new UwRec { Loot = s.Loot, Npcs = s.Npcs, LMin = mn, LMax = mx };
                UwSetRec(mons[li], rec);
                ops.Add(new UwRecOp(this, mons[li], null, rec));
            }
            if (ops.Count > 0) { var op = new CompositeOp($"underwater lab ({made.Count} prefabs)", ops); Push(op); _uwLastOp = op; }
            _uwLastBuilt = made;
        }
        finally { if (ui) { PerfWarmDone(); BusyEnd(b); } }
        int mods = labs.Sum(l => l.Modules), probs = labs.Sum(l => l.Problems.Count);
        string r = $"placed {labs.Count} lab(s), {made.Count} prefabs ({mods} modules) in {sw.ElapsedMilliseconds} ms" + (probs > 0 ? $"; {probs} warning(s)" : "");
        GD.Print("[uwlab] " + r);
        return r;
    }

    // The lab's box in the monument's own space (Unity)
    (UV3 min, UV3 max) UwLabLocalBox(UwLab lab)
    {
        UV3 mn = UV3.positiveInfinity, mx = UV3.negativeInfinity;
        var inv = UQ.Inverse(lab.RootRot);
        foreach (var sg in lab.Segs)
        {
            var (a, b) = UwSegBox(sg);
            for (int c = 0; c < 8; c++)
            {
                var p = new UV3((c & 1) != 0 ? b.x : a.x, (c & 2) != 0 ? b.y : a.y, (c & 4) != 0 ? b.z : a.z);
                var l = inv * (p - lab.RootPos);
                mn = UV3.Min(mn, l); mx = UV3.Max(mx, l);
            }
        }
        return (mn, mx);
    }

    // World (Unity) box of a record on its monument as it stands now
    (UV3 min, UV3 max) UwRecWorldBox(Inst ins, UwRec r)
    {
        var xf = ins.Node.IsInsideTree() ? ins.Node.GlobalTransform : ins.Node.Transform;
        UV3 mn = UV3.positiveInfinity, mx = UV3.negativeInfinity;
        for (int c = 0; c < 8; c++)
        {
            var l = new Vector3((c & 1) != 0 ? r.LMax.x : r.LMin.x, (c & 2) != 0 ? r.LMax.y : r.LMin.y, -((c & 4) != 0 ? r.LMax.z : r.LMin.z));
            var g = xf * l;
            var u = new UV3(g.X, g.Y, -g.Z);
            mn = UV3.Min(mn, u); mx = UV3.Max(mx, u);
        }
        return (mn, mx);
    }

    // ---------------------------------------------------------------- RustBuild data
    void UnderwaterLabsBuildReset() { _uwRecs.Clear(); _uwUnmatched.Clear(); }

    void UnderwaterLabsBuildLoadXml(XElement root)
    {
        UnderwaterLabsBuildReset();
        var el = root?.Element("uwlabs");
        if (el == null) return;
        int ok = 0;
        foreach (var e in el.Elements("lab"))
        {
            uint id = uint.TryParse((string)e.Attribute("id"), out var u) ? u : 0;
            var pos = new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), PF(e.Attribute("z")));
            Inst hit = null; float best = 0.05f;
            foreach (var c in instances)
            {
                if (!InstAlive(c) || c.Id != id || _uwRecs.ContainsKey(c)) continue;
                float d = UnityPos(c.Node).DistanceTo(pos);
                if (d < best) { best = d; hit = c; }
            }
            var r = new UwRec
            {
                Loot = (string)e.Attribute("loot") != "0", Npcs = (string)e.Attribute("npc") != "0",
                LMin = new UV3(PF(e.Attribute("lx0")), PF(e.Attribute("ly0")), PF(e.Attribute("lz0"))), LMax = new UV3(PF(e.Attribute("lx1")), PF(e.Attribute("ly1")), PF(e.Attribute("lz1"))),
            };
            if (hit == null) { _uwUnmatched.Add(new XElement(e)); continue; }
            UwSetRec(hit, r); ok++;
        }
        GD.Print($"[uwlab] {ok} lab record(s), {_uwUnmatched.Count} kept unmatched");
    }

    XElement UwXml(Inst ins, UwRec r)
    {
        var rootXf = ins.Node.IsInsideTree() ? ins.Node.GlobalTransform : ins.Node.Transform;
        string path = InstPath(ins);
        uint id = ins.Id != 0 ? ins.Id : (pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u));
        var pd = !ins.Modified && ins.Orig != null ? ins.Orig : UnityPd(rootXf, id, "Monument");
        var (mn, mx) = UwRecWorldBox(ins, r);
        var e = new XElement("lab", new XAttribute("id", id), new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)),
            new XAttribute("loot", r.Loot ? 1 : 0), new XAttribute("npc", r.Npcs ? 1 : 0),
            new XAttribute("x0", F(mn.x)), new XAttribute("y0", F(mn.y)), new XAttribute("z0", F(mn.z)), new XAttribute("x1", F(mx.x)), new XAttribute("y1", F(mx.y)), new XAttribute("z1", F(mx.z)),
            new XAttribute("lx0", F(r.LMin.x)), new XAttribute("ly0", F(r.LMin.y)), new XAttribute("lz0", F(r.LMin.z)), new XAttribute("lx1", F(r.LMax.x)), new XAttribute("ly1", F(r.LMax.y)), new XAttribute("lz1", F(r.LMax.z)));
        e.Add(new XAttribute("prefab", path ?? ""));
        return e;
    }

    // Hook (WriteMapExtBlob): <uwlabs> into the RustBuild data; returns the number written
    int UnderwaterLabsBuildWriteXml(XElement root)
    {
        var el = new XElement("uwlabs");
        foreach (var (ins, r) in _uwRecs) if (InstAlive(ins) && ins.Node.IsInsideTree()) el.Add(UwXml(ins, r));
        foreach (var u in _uwUnmatched) el.Add(new XElement(u));
        if (!el.HasElements) return 0;
        root.Add(el);
        GD.Print($"[uwlab] wrote {el.Elements().Count()} lab record(s)");
        return el.Elements().Count();
    }

    // ---------------------------------------------------------------- co-op: item kind "uwlab"
    List<(object, byte[])> CoopUwItems()
    {
        var l = new List<(object, byte[])>();
        foreach (var (ins, r) in _uwRecs.Where(kv => CoopLive(kv.Key)).OrderBy(kv => NetIdOf(kv.Key), StringComparer.Ordinal))
        {
            var e = new XElement("lab", new XAttribute("loot", r.Loot ? 1 : 0), new XAttribute("npc", r.Npcs ? 1 : 0),
                new XAttribute("lx0", F(r.LMin.x)), new XAttribute("ly0", F(r.LMin.y)), new XAttribute("lz0", F(r.LMin.z)), new XAttribute("lx1", F(r.LMax.x)), new XAttribute("ly1", F(r.LMax.y)), new XAttribute("lz1", F(r.LMax.z)));
            l.Add((ins, Utf8(e.ToString(SaveOptions.DisableFormatting))));
        }
        return l;
    }
    string CoopUwId(object o) => o is Inst ins ? "uw:" + NetIdOf(ins) : null;
    Inst CoopUwInst(string id) => id != null && id.StartsWith("uw:") && _coopById.TryGetValue(id[3..], out var ins) && InstAlive(ins) ? ins : null;

    void CoopRebuildUw(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed) { var ins = CoopUwInst(m.Id); if (ins != null) _uwRecs.Remove(ins); }
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            var ins = CoopUwInst(m.Id);
            if (ins == null) { GD.Print($"[coop] uwlab: no monument for {m.Id}"); continue; }
            var e = XElement.Parse(Utf8s(m.D));
            UwSetRec(ins, new UwRec
            {
                Loot = (string)e.Attribute("loot") != "0", Npcs = (string)e.Attribute("npc") != "0",
                LMin = new UV3(PF(e.Attribute("lx0")), PF(e.Attribute("ly0")), PF(e.Attribute("lz0"))), LMax = new UV3(PF(e.Attribute("lx1")), PF(e.Attribute("ly1")), PF(e.Attribute("lz1"))),
            });
            m.O = ins;
        }
    }
}
