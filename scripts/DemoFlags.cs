using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Specialized;
using Node = Godot.Node;

namespace RustBuild;

// Demo playback follows the entities' recorded flags (DemEnt.Flags, DemoReader.cs), like the game client:
//   • EntityFlag_Toggle (runClientside): its onFlagEnabled / onFlagDisabled UnityEvents — SetActive(bool) on a
//     GameObject, Play / Stop on a ParticleSystem — switch the built nodes when its flag goes on / off (campfire and
//     furnace fire and smoke, lights, lit lanterns…);
//   • Cannon: the fuse effects (fuseEffect, fusePoof, the "Wick …" children of the muzzle) only while the fuse is lit
//     (flag 16384, the flag its own EntityFlag_Toggle plays the fuse sound on) — not burning all the time.
// Models without recorded flags keep what they were built with.
public partial class Main
{
    sealed class DemToggle { public int Mask; public bool Not; public Node3D Node; public bool? On, Off; }
    readonly Dictionary<Node3D, List<DemToggle>> _demToggles = new();
    const int CannonFuseFlag = 16384;

    List<DemToggle> DemTogglesFor(DemEnt e, Node3D root)
    {
        if (_demToggles.TryGetValue(root, out var l)) return l;
        l = new List<DemToggle>();
        _demToggles[root] = l;
        try
        {
            var go = string.IsNullOrEmpty(e.Path) ? null : ResolveDataGo(e.Path);
            if (go == null) return l;
            var pairs = new List<(GameObject go, Node3D node)>();
            AnimNodeMap(go, root, pairs);
            var byGo = new Dictionary<long, Node3D>();
            foreach (var (g, n) in pairs) byGo.TryAdd(g.m_PathID, n);
            Node3D NodeOf(SerializedFile f, long pid)
            {
                if (pid == 0) return null;
                if (byGo.TryGetValue(pid, out var n)) return n;
                var p = new PPtr<AssetStudio.Object>(0, pid, f);
                if (p.TryGet(out var o) && o is Component c && c.m_GameObject.TryGet(out GameObject cg) && byGo.TryGetValue(cg.m_PathID, out n)) return n;
                return null;
            }
            static long Pid(object o) => o is OrderedDictionary d && d["m_PathID"] != null ? Convert.ToInt64(d["m_PathID"]) : 0;
            foreach (var (g, n) in pairs)
            {
                g.EnsureLinks();
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                    OrderedDictionary t; try { t = mb.ToType() as OrderedDictionary; } catch { continue; }
                    if (t == null) continue;
                    if (ms.m_ClassName == "EntityFlag_Toggle")
                    {
                        if (Convert.ToInt32(t["runClientside"] ?? 1) == 0) continue;
                        int mask = Convert.ToInt32(t["flag"] ?? 0); bool not = Convert.ToInt32(t["notFlag"] ?? 0) != 0;
                        if (mask == 0) continue;
                        void Calls(object ev, bool enabled)
                        {
                            if (ev is not OrderedDictionary ed || ed["m_PersistentCalls"] is not OrderedDictionary pc || pc["m_Calls"] is not System.Collections.IList calls) return;
                            foreach (OrderedDictionary call in calls)
                            {
                                string m = call["m_MethodName"]?.ToString() ?? "";
                                bool? state = m switch
                                {
                                    "SetActive" => call["m_Arguments"] is OrderedDictionary a && Convert.ToInt32(a["m_BoolArgument"] ?? 0) != 0,
                                    "Play" => true, "Stop" => false, _ => null,
                                };
                                if (state == null) continue;
                                var tn = NodeOf(mb.assetsFile, Pid(call["m_Target"]));
                                if (tn == null || tn == root) continue;
                                var tg = l.FirstOrDefault(x => x.Node == tn && x.Mask == mask && x.Not == not) ?? new DemToggle { Mask = mask, Not = not, Node = tn };
                                if (!l.Contains(tg)) l.Add(tg);
                                if (enabled) tg.On = state; else tg.Off = state;
                            }
                        }
                        Calls(t["onFlagEnabled"], true); Calls(t["onFlagDisabled"], false);
                    }
                    else if (ms.m_ClassName == "Cannon")
                    {
                        var fuse = new List<Node3D>();
                        foreach (var k in new[] { "fuseEffect", "fusePoof" }) if (NodeOf(mb.assetsFile, Pid(t[k])) is Node3D fn) fuse.Add(fn);
                        foreach (var (cg, cn) in pairs) if ((cg.m_Name ?? "").StartsWith("Wick", StringComparison.OrdinalIgnoreCase)) fuse.Add(cn);
                        foreach (var fn in fuse.Distinct()) l.Add(new DemToggle { Mask = CannonFuseFlag, Node = fn, On = true, Off = false });
                    }
                }
            }
            if (l.Count > 0) GD.Print($"[demo] {System.IO.Path.GetFileName(e.Path)}: {l.Count} flag-driven part(s)");
        }
        catch (Exception ex) { GD.PrintErr($"[demo] flag toggles {e.Path}: {ex.Message}"); }
        return l;
    }

    // DemUpdate hook: every shown model with recorded flags.
    void DemFlagsApply(int t)
    {
        var s = _dem; if (s == null) return;
        foreach (var e in s.Alive)
        {
            if (e.Flags.Count == 0 || !s.Viz.TryGetValue(e.Ix, out var v) || v.Empty || v.Node == null || !IsInstanceValid(v.Node) || !v.Node.Visible) continue;
            var tg = DemTogglesFor(e, v.Node);
            if (tg.Count == 0) continue;
            int f = e.Flags.At(t, 0);
            foreach (var x in tg)
            {
                if (!IsInstanceValid(x.Node)) continue;
                bool has = (f & x.Mask) != 0; if (x.Not) has = !has;
                bool? want = has ? x.On : x.Off;
                if (want is bool w && x.Node.Visible != w) x.Node.Visible = w;
            }
        }
    }
}
