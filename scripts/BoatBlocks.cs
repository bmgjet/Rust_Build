using Godot;
using AssetStudio;
using System.Linq;
using GameObject = AssetStudio.GameObject;
using Node = Godot.Node;
using System;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Quaternion = Godot.Quaternion;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Boat building blocks (assets/prefabs/building boat/…): BoatBuildingBlock entities on layer 27 (not 21 like core blocks).
// Like core blocks the entity only carries a grey "dev.world.Grey" placeholder mesh (ConstructionPlaceholder) and the visible
// model is the grade skin (…/floor.wood.prefab, BoatConstructionSkin, material mboat_wood). The core-block code recognised only
// the BuildingBlock class and blanked only layer-21 placeholders, so boat blocks drew the checker placeholder everywhere
// (demo player, server save, editor).
public partial class Main
{
    const string BoatRoot = "assets/prefabs/building boat/";

    static bool IsBoatBlockPath(string p) => p != null && p.StartsWith(BoatRoot, System.StringComparison.OrdinalIgnoreCase);

    // Hook (AddBlockSkin, after the skin is drawn): the entity's own renderer when it is a ConstructionPlaceholder.
    void BlankBoatPlaceholder(Node3D root, GameObject rootGo, Node3D holder)
    {
        if (FerriteReady)   // the cooked root has no component list here: the placeholder is the mesh with the grey dev material
        {
            foreach (var n in root.FindChildren("*", "MeshInstance3D", true, false))
                if (n is MeshInstance3D mi && mi.Mesh != null && !holder.IsAncestorOf(mi) && mi.Mesh.GetSurfaceCount() > 0 && ((mi.GetSurfaceOverrideMaterial(0) ?? mi.Mesh.SurfaceGetMaterial(0))?.ResourceName ?? "") is var dm && (dm.StartsWith("dev.world") || dm.StartsWith("devGrey"))) mi.Mesh = null;
            return;
        }
        if (rootGo == null) return;
        rootGo.EnsureLinks();
        bool placeholder = false;
        foreach (var cp in rootGo.m_Components)
            if (cp.TryGet(out var c) && c is MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "ConstructionPlaceholder") { placeholder = true; break; }
        if (!placeholder || rootGo.m_MeshFilter == null || !rootGo.m_MeshFilter.m_Mesh.TryGet(out AssetStudio.Mesh pm)) return;
        string name = pm.m_Name ?? "";
        foreach (var n in root.FindChildren("*", "MeshInstance3D", true, false))
            if (n is MeshInstance3D mi && mi.Mesh != null && !holder.IsAncestorOf(mi) && mi.Mesh.ResourceName == name) mi.Mesh = null;
    }

    List<(string path, Vector3 p, Quaternion q)> _boatDbgExpect = new();
    // Builds a small boat with the planner's own aim + placement (water hull, socket blocks, deck parts, anchor socket), checks
    // grouping / textures / the game's finish rules / undo / redo / remove, saves and reads the file back.
    string BoatDbgBuild(string savePath, float gx, float gz)
    {
        if (bundles == null || world == null) return "FAIL no map";
        var sb = new System.Text.StringBuilder();
        int fails = 0;
        void Fail(string m) { fails++; sb.Append(" FAIL:").Append(m); }
        if (!(_bpMode && _bpBoatMode)) ToggleBoatPlanner();
        if (!_bpBoatMode) return "FAIL planner did not open";
        bool free0 = _bpFree; _bpFree = false;
        BpDef D(string file) => _bpCatalog.FirstOrDefault(d => System.IO.Path.GetFileName(d.Path).Equals(file, StringComparison.OrdinalIgnoreCase));
        var down = new Vector3(0.2f, -1f, 0.3f).Normalized();   // Unity-space aim direction for socket targets
        Inst Place(string file, Func<BpDef, bool> aim, string label)
        {
            var def = D(file);
            if (def == null) { Fail(label + " not in catalogue: " + file); return null; }
            BoatSelect(_bpCatalog.IndexOf(def)); BpEnsureGhost(def);
            if (!aim(def) || !_bpLastOk) { Fail($"{label} blocked: {_bpLastErr}"); return null; }
            var ins = BoatPlaceNow();
            if (ins == null) { Fail(label + " not built"); return null; }
            sb.Append($" {label}:ok");
            return ins;
        }
        // a socket of `ent` (type, first free one that the solver accepts), through the same BpShow the mouse path ends in
        bool AimSock(BpDef def, Inst ent, int type)
        {
            for (int n = 0; n < 6; n++)
            {
                var t = BpAimSocket(ent, type, n, down);
                if (t.Sock == null) break;
                BpShow(def, t); _boatAimGid = BoatOf(t.Ent);
                if (_bpLastOk) return true;
            }
            return false;
        }
        bool AimRay(BpDef def, Vector3 target, Vector3 from) { BoatAim(def, from, (target - from).Normalized()); return _bpLastOk; }
        var sea = new Vector3(gx, BoatSea, gz);
        // refusals first: land and too far
        {
            var hd = D("hull_square.prefab");
            BoatSelect(_bpCatalog.IndexOf(hd));
            BoatAim(hd, sea + new Vector3(0, 300, 300), (sea - (sea + new Vector3(0, 300, 300))).Normalized());
            if (_bpLastOk) Fail("hull 420 m away was accepted"); else sb.Append($" far:refused({_bpLastErr})");
        }
        var h1 = Place("hull_square.prefab", d => AimRay(d, sea, sea + new Vector3(0, 10, 7)), "hull1");
        if (h1 == null) { _bpFree = free0; return "FAIL" + sb; }
        int gid = h1.GroupId;
        var h2 = Place("hull_square.prefab", d => AimSock(d, h1, 1), "hull2");
        var h3 = h2 != null ? Place("hull.triangle.prefab", d => AimSock(d, h2, 1), "hullTri") : null;
        var w1 = Place("wall.low.prefab", d => AimSock(d, h1, 5), "lowWall");
        var w2 = h2 != null ? Place("wall.prefab", d => AimSock(d, h2, 5), "wall") : null;
        var f1 = w2 != null ? Place("floor.prefab", d => AimSock(d, w2, 2), "floor") : null;
        var dw = h3 != null ? Place("wall.doorway.prefab", d => AimSock(d, h3, 5), "doorway") : null;
        var door = dw != null && D("door.hinged.mboat.wood.prefab") != null ? Place("door.hinged.mboat.wood.prefab", d => AimSock(d, dw, 4), "door") : null;
        // a new boat's hull on the sea where it would overlap this boat is refused (the ray path would snap to a socket)
        {
            var hd = D("hull_square.prefab");
            var (hp, hq) = BpU(h1.Node.GlobalTransform);
            string ov = BoatHullCheck(hd, new BpPlace { Ok = true, Pos = hp + new Vector3(1f, 0f, 0.5f), Rot = hq });
            if (ov == null) Fail("overlapping hull accepted"); else sb.Append($" overlap:refused({ov})");
            string sh = BoatHullCheck(hd, new BpPlace { Ok = true, Pos = new Vector3(hp.X, 0.5f, hp.Z) with { X = 0f, Z = 0f } + new Vector3(_terrHalf + 50f, 0f, 0f), Rot = hq });
            if (sh == null) Fail("hull outside the map accepted"); else sb.Append($" outside:refused({sh})");
        }
        // deck parts by mouse ray: wheel on hull1, sail + engine on hull2, anchor on a hull anchor socket
        var h1top = h1.Node.GlobalPosition;
        var wheel = Place(BoatWheelFile, d => AimRay(d, h1top + new Vector3(0.4f, 0, 0.4f), h1top + new Vector3(0.4f, 6, 4.4f)), "wheel");
        Inst sail = null, engine = null;
        if (h2 != null)
        {
            var h2top = h2.Node.GlobalPosition;
            sail = Place("sail.deployed.prefab", d => AimRay(d, h2top + new Vector3(-0.5f, 0, 0), h2top + new Vector3(-0.5f, 6, 4f)), "sail");
            engine = Place("smallengine.deployed.prefab", d => AimRay(d, h2top + new Vector3(0.7f, 0, 0.7f), h2top + new Vector3(0.7f, 6, 4.7f)), "engine");
        }
        // a deck part aimed at the sea is refused
        {
            var wd = D(BoatWheelFile); BoatSelect(_bpCatalog.IndexOf(wd));
            BoatAim(wd, sea + new Vector3(30, 6, 30), Vector3.Down);
            if (_bpLastOk) Fail("wheel on the sea accepted"); else sb.Append($" wheelSea:refused({_bpLastErr})");
        }
        Inst anchor = null;
        if (D("anchor.deployed.prefab") is BpDef ad)
        {
            var od = BpDefFor(InstPath(h1)); var (hp, hq) = BpU(h1.Node.GlobalTransform);
            foreach (var s in od.Socks.Where(s => s.Cls == "Socket_Specific_Female" && s.Allowed.Contains("anchor")))
            {
                var c = BpMirror(BpSelectBounds(s, hp, hq).C);
                BoatSelect(_bpCatalog.IndexOf(ad)); BpEnsureGhost(ad);
                if (AimRay(ad, c, c + new Vector3(0, 4, 0.01f))) { anchor = BoatPlaceNow(); if (anchor != null) { sb.Append(" anchor:ok"); break; } }
            }
            if (anchor == null) sb.Append($" anchor:blocked({_bpLastErr})");
        }
        var parts = BoatParts(gid).ToList();
        int boats = _boats.Keys.Count(k => BoatParts(k).Any());
        sb.Append($" | boats={boats} parts={parts.Count}");
        if (boats != 1) Fail($"{boats} boats");
        if (parts.Any(p => p.GroupId != gid)) Fail("parts in different groups");
        // textures: blocks draw their wood skin, no placeholder / dev material
        foreach (var p in parts.Where(p => IsBoatBlockPath(InstPath(p))))
        {
            var bad = BpPlaceholderMeshes(p.Node);
            if (p.Node.GetNodeOrNull("BlockSkin") == null) Fail("no skin on " + InstPath(p));
            foreach (var bm in bad) Fail($"{System.IO.Path.GetFileName(InstPath(p))} draws {bm}");
        }
        var probs = BoatProblems(gid, out int nb, out int np);
        sb.Append($" blocks={nb} parts={np} problems=[{string.Join(", ", probs)}]");
        if (probs.Count > 0) Fail("finish rules: " + string.Join(", ", probs));
        // undo / redo / remove
        int c0 = parts.Count;
        Undo(); int cu = BoatParts(gid).Count(); Redo(); int cr = BoatParts(gid).Count();
        if (cu != c0 - 1 || cr != c0) Fail($"undo/redo {c0}->{cu}->{cr}");
        var victim = w1 ?? parts.Last();
        BoatRemovePart(victim); int cx = BoatParts(gid).Count(); Undo(); int cx2 = BoatParts(gid).Count();
        if (cx != c0 - 1 || cx2 != c0) Fail($"remove/undo {c0}->{cx}->{cx2}");
        sb.Append($" undo {c0}->{cu}->{cr} remove {c0}->{cx}->{cx2}");
        // a second boat elsewhere on the sea, then deleted as a whole (one undo step)
        {
            var sea2 = sea + new Vector3(-25f, 0f, -25f);
            var b2 = Place("hull_square.prefab", d => AimRay(d, sea2, sea2 + new Vector3(0, 10, 7)), "boat2");
            int nBoats = _boats.Keys.Count(k => BoatParts(k).Any());
            if (b2 != null && (b2.GroupId == gid || nBoats != 2)) Fail($"second boat: group {b2.GroupId} boats {nBoats}");
            if (b2 != null) { BoatDelete(b2.GroupId); int after = _boats.Keys.Count(k => BoatParts(k).Any()); Undo(); int undone = _boats.Keys.Count(k => BoatParts(k).Any()); Redo(); sb.Append($" boat2 boats {nBoats}->delete {after}->undo {undone}"); if (after != 1 || undone != 2) Fail("boat delete/undo"); }
        }
        // selecting one part selects the whole boat
        Select(parts[0]); int selN = _selection.Count; Select(null);
        if (selN != c0) Fail($"click selects {selN}/{c0}");
        _boatDbgExpect = BoatParts(gid).Select(p => { var (pu, qu) = BpU(p.Node.GlobalTransform); return (InstPath(p), pu, qu); }).ToList();
        // save → the file: boats in the RustBuild data, nothing of them in world.prefabs or the buildingblocks blob
        if (!string.IsNullOrEmpty(savePath))
        {
            if (!SaveTo(savePath)) Fail("save");
            else
            {
                var wf = WorldFile.Load(savePath, out _, out _);
                var blob = FindExtBlob(wf, wf.prefabs.Count);
                var doc = blob != null ? XDocument.Parse(ExtDecompress(blob.data)) : null;
                var pe = doc?.Root?.Elements("boat").SelectMany(e => e.Elements("part")).ToList() ?? new();
                int match = _boatDbgExpect.Count(ex => pe.Any(e => (string)e.Attribute("prefab") == ex.path && new Vector3(PF(e.Attribute("x")), PF(e.Attribute("y")), PF(e.Attribute("z"))).DistanceTo(ex.p) < 0.01f));
                var ids = new HashSet<uint>(_boatDbgExpect.Select(e => pool.TryGetId(e.path) ?? 0u));
                int inPrefabs = wf.prefabs.Count(p => ids.Contains(p.id));
                var bb = wf.maps.Find(m => m.name == BlocksBlobName);
                int inBlob = bb != null ? ParseBlocksXml(bb.data).Count(e => ids.Contains(e.pd.id)) : 0;
                sb.Append($" | saved boats={doc?.Root?.Elements("boat").Count() ?? 0} parts {match}/{_boatDbgExpect.Count} inPrefabs={inPrefabs} inBlocksBlob={inBlob}");
                if (match != _boatDbgExpect.Count || inPrefabs != 0 || inBlob != 0) Fail("saved data");
            }
        }
        _bpFree = free0;
        string r = $"{(fails == 0 ? "ok" : "FAIL")}{sb}";
        GD.Print("[boatdbg] " + r);
        return r;
    }
}
