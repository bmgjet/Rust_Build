using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RustBuild;

// AI assistant tool (Mcp.cs): prefab_duplicate copies placed prefabs as an array (count copies, each one offset and turned
// further about the set's pivot) or as a mirror image across a north-south or east-west line. Copies are built like
// prefab_place (PlacePrefab + Inst + one ScatterOp) and carry what Duplicate (Ctrl+D) carries: block grade, skin, colour and
// wallpapers (BuildingSkinsCopyDup), IO settings and the wires inside the copied set (IODupWires, the editor's duplicate
// wiring), plus entity settings (ExtRec + ExtOp). A whole group's copies form a new group. Building blocks are re-joined
// (BpRefreshSkins) with their new neighbours. One undo step; locked sources are skipped.
public partial class Main
{
    const int McpDupMax = 5000;

    // A file name that names a hand (left / right) or a turning stair: its mirror image is the other hand, which turning the
    // same prefab can't make.
    static readonly Regex McpHandedRx = new(@"(^|[._\-\s])(l|r|left|right|lh|rh|mirror|mirrored)([._\-\s]|$)|lshape|l_shape|ushape|u_shape|spiral", RegexOptions.IgnoreCase);

    // Undo / redo of the copies, then the joins of the building blocks around them (as BpPlaceOp does for one block).
    sealed class McpRejoinOp : IUndoable
    {
        readonly Main m; readonly IUndoable inner; readonly List<Inst> copies, nb;
        public string Label => inner.Label;
        public McpRejoinOp(Main m, IUndoable inner, List<Inst> copies, List<Inst> nb) { this.m = m; this.inner = inner; this.copies = copies; this.nb = nb; }
        public void DoUndo() { inner.DoUndo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb); }
        public void DoRedo() { inner.DoRedo(); m._bpBlocksStamp = -1; m.BpRefreshSkins(nb.Concat(copies)); }
    }

    // The game's other-hand twin of a building piece: stairs.l/block.stair.lshape.prefab <-> stairs.l/mirrored/block.stair.lshape.mirrored.prefab.
    string McpOtherHand(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string dir = path[..(path.LastIndexOf('/') + 1)], fn = Path.GetFileNameWithoutExtension(path), cand;
        if (dir.EndsWith("/mirrored/", StringComparison.OrdinalIgnoreCase) && fn.Contains(".mirrored", StringComparison.OrdinalIgnoreCase))
            cand = dir[..^"mirrored/".Length] + fn.Replace(".mirrored", "", StringComparison.OrdinalIgnoreCase) + ".prefab";
        else cand = dir + "mirrored/" + fn + ".mirrored.prefab";
        return pool.TryGetId(cand) != null || _allPaths.Contains(cand) ? cand : null;
    }

    void McpToolsDuplicate()
    {
        McpRegSync("prefab_duplicate", "prefabs", "Duplicate / array / mirror prefabs",
            "Copy placed prefabs, one undo step; returns the new ids. ids (default: the selection) or group (number from group_list: all its members). " +
            "Array: count copies (default 1), copy k moved by k × (dx, dy, dz) m and turned by k × rotate_by degrees (clockwise) about the set's pivot (the mean of the " +
            "origins). Mirror: mirror {axis, at} makes one reflected copy: axis \"x\" flips east-west across the line x = at (yaw becomes −yaw), axis \"z\" flips north-south " +
            "across z = at (yaw becomes 180 − yaw); pitch and roll are reflected too and the scale stays positive. A piece that has a hand (left / right stairs, L / U / spiral " +
            "stairs) can't be mirrored by turning it: the copy is the same piece turned, and notes says which ones. " +
            "Copies keep grade, skin, colour and wallpapers (building blocks), entity settings (skin, code, respawn, sign images), IO settings and the IO wires between copied " +
            "prefabs (wires to prefabs outside the set are not copied). The copies of a whole group form a new group \"<name> copy\" (one per array copy). " +
            "Locked prefabs are skipped. Example: {\"ids\": [\"0:12\"], \"count\": 3, \"dx\": 3} or {\"group\": 2, \"mirror\": {\"axis\": \"x\", \"at\": 100}}.",
            McpS.Obj(("ids", McpIdsSchema()), ("group", McpS.Int("Group number (group_list) to copy instead of ids.")),
                ("count", McpS.Int("Array: number of copies (1-500, default 1).", 1, 500, 1)),
                ("dx", McpS.Num("Array: east offset per copy (m).")), ("dy", McpS.Num("Array: height offset per copy (m).")), ("dz", McpS.Num("Array: north offset per copy (m).")),
                ("rotate_by", McpS.Num("Array: yaw per copy (deg clockwise) about the set's pivot.")),
                ("mirror", McpS.Obj(new[] { "axis", "at" }, ("axis", McpS.Str("x: flip east-west across x = at; z: flip north-south across z = at.", null, "x", "z")),
                    ("at", McpS.Num("Coordinate of the mirror line (m)."))).Desc("One reflected copy instead of an array."))), "edit map", a =>
            {
                var errs = new JsonArray(); var notes = new JsonArray();
                List<Inst> src;
                if (a.Has("group"))
                {
                    if (a.Has("ids")) throw new McpArgException("Give ids or group, not both.");
                    int g = a.Int("group");
                    src = instances.Where(i => g != 0 && i.GroupId == g && InstAlive(i) && i.Node.IsInsideTree()).ToList();
                    if (src.Count == 0) throw new McpArgException($"No group {g} (group_list lists them).");
                }
                else src = McpIdsOrSelection(a, out errs);
                src = McpDropLocked(src.Where(i => InstAlive(i) && i.Node.IsInsideTree()).Distinct().ToList(), errs);
                src = src.Where(i =>
                {
                    string p = InstPath(i), who = NetIdOf(i);
                    string why = string.IsNullOrEmpty(p) ? "unknown prefab"
                        : p == NpcSpawnerPath || IsVehiclePath(p) ? "an entity record: use npc_spawner_add / vehicle_add"
                        : SavProxySet.Contains(i) ? "a server save entity"
                        : IsMonumentMarker(p) ? "a monument marker: place another with prefab_place"
                        : bundles?.ResolveGameObject(p) == null ? "not in the prefab library" : null;
                    if (why != null) errs.Add((JsonNode)$"{who}: {why}");
                    return why == null;
                }).ToList();
                if (src.Count == 0) { var e = McpResult.Of(new JsonObject { ["copies"] = 0, ["ids"] = new JsonArray(), ["errors"] = errs }); e.IsError = true; return e; }

                bool mir = a.Obj("mirror") is JsonObject;
                int count = a.Int("count", 1);
                var off = new Vector3(a.F("dx", 0), a.F("dy", 0), -a.F("dz", 0));
                float rb = a.F("rotate_by", 0);
                Basis mR = Basis.Identity; float at = 0f; string axis = null;
                if (mir)
                {
                    if (a.Has("count") || a.Has("dx") || a.Has("dy") || a.Has("dz") || a.Has("rotate_by"))
                        throw new McpArgException("mirror makes one reflected copy: leave out count, dx / dy / dz and rotate_by.");
                    var m = new McpArgs(a.Obj("mirror"));
                    axis = m.Str("axis").Trim().ToLowerInvariant();
                    if (axis != "x" && axis != "z") throw new McpArgException("mirror axis must be \"x\" (flip east-west) or \"z\" (flip north-south).");
                    at = m.F("at");
                    mR = axis == "x" ? new Basis(new Vector3(-1, 0, 0), Vector3.Up, new Vector3(0, 0, 1)) : new Basis(Vector3.Right, Vector3.Up, new Vector3(0, 0, -1));
                    count = 1;
                }
                else
                {
                    if (count < 1 || count > 500) throw new McpArgException("count must be 1-500.");
                    if (off.LengthSquared() < 1e-8f && Mathf.Abs(rb) < 1e-4f) throw new McpArgException("Give dx / dy / dz, rotate_by or mirror: the copies would sit exactly on the prefabs they copy.");
                }
                if (src.Count * count > McpDupMax) throw new McpArgException($"{src.Count} prefabs × {count} copies is more than {McpDupMax} per call.");
                var flipX = new Basis(new Vector3(-1, 0, 0), Vector3.Up, new Vector3(0, 0, 1));
                Vector3 Reflect(Vector3 g) => axis == "x" ? new Vector3(2f * at - g.X, g.Y, g.Z) : new Vector3(g.X, g.Y, -2f * at - g.Z);   // Godot z = -north

                // transforms first: every copy must land on the map
                var piv = EditGroupTransformsPivot(src);
                var plan = new List<(int k, Inst s, Transform3D xf)>();
                for (int k = 1; k <= count; k++)
                {
                    var rot = new Basis(UnityEulerToGodot(0f, rb * k, 0f));
                    foreach (var s in src)
                    {
                        var g = s.Node.GlobalTransform;
                        Transform3D xf;
                        if (mir)
                        {
                            var b = mR * g.Basis * flipX;   // reflected axes, then the left-right axis turned back: a proper rotation, scale kept
                            if (b.Determinant() <= 0f) throw new McpArgException("mirror: internal error (left-handed basis)");
                            xf = new Transform3D(b, Reflect(g.Origin));
                        }
                        else xf = new Transform3D(rot * g.Basis, piv + rot * (g.Origin - piv) + off * k);
                        if (Math.Abs(xf.Origin.X) > McpHalf + 0.01f || Math.Abs(xf.Origin.Z) > McpHalf + 0.01f)
                            throw new McpArgException($"copy {k} of {NetIdOf(s)} would land at ({xf.Origin.X:F1}, {-xf.Origin.Z:F1}), off the map (±{McpHalf:F0} m). Nothing was copied.");
                        plan.Add((k, s, xf));
                    }
                }
                if (mir)
                    foreach (var s in src)
                    {
                        string fn = Path.GetFileNameWithoutExtension(InstPath(s));
                        if (!McpHandedRx.IsMatch(fn)) continue;
                        string other = McpOtherHand(InstPath(s));
                        notes.Add((JsonNode)($"{NetIdOf(s)} ({fn}) looks like a handed piece (left / right, L / U / spiral stairs): its copy is the same piece turned, not the other hand. " +
                            (other != null ? $"The other hand is {other}: replace the copy with it yourself if you want a true mirror image." : "Swap it for the other-hand prefab yourself if there is one.")));
                    }

                // whole groups among the sources: their copies form new groups
                var srcSet = src.ToHashSet();
                var whole = src.Where(i => i.GroupId != 0).Select(i => i.GroupId).Distinct()
                    .Where(g => instances.Where(i => i.GroupId == g && InstAlive(i) && i.Node.IsInsideTree()).All(srcSet.Contains) && src.Count(i => i.GroupId == g) >= 2).ToHashSet();

                var placed = new List<Inst>(); var ops = new List<IUndoable>(); var ioOps = new List<IUndoable>();
                var ioBefore = _io.Select(x => x.Clone()).ToList();
                var sets = new JsonArray(); var newGroups = new JsonArray();
                var copyOf = new Dictionary<Inst, Inst>();
                bool vol = false, urls = false;
                for (int k = 1; k <= count; k++)
                {
                    var map = new Dictionary<object, Inst>();
                    var gidMap = new Dictionary<int, int>();
                    var ids = new JsonArray();
                    foreach (var (_, s, xf) in plan.Where(p => p.k == k))
                    {
                        string path = InstPath(s);
                        var go = bundles.ResolveGameObject(path);
                        Node3D node;
                        if (IsTriggerVolume(path))
                        {
                            node = BuildVolumeGizmo(new Vector3(xf.Basis.X.Length(), xf.Basis.Y.Length(), xf.Basis.Z.Length()));
                            vol = true;
                        }
                        else
                        {
                            node = PlacePrefab(go, path, xf.Origin, 0f);
                            if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, path);   // mesh-less prefabs copy too, as Duplicate does
                            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); errs.Add((JsonNode)$"{NetIdOf(s)}: {path} has no model to place"); continue; }
                        }
                        if (IceLakePath(path)) vol = true;   // WaterBuild.cs
                        node.Transform = xf;
                        world.AddChild(node);
                        var ins = new Inst { Node = node, Id = s.Id != 0 ? s.Id : pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
                        if (whole.Contains(s.GroupId))
                        {
                            if (!gidMap.TryGetValue(s.GroupId, out int ng))
                            {
                                ng = gidMap[s.GroupId] = ++_groupCounter;
                                string nm = _customGroupNames.TryGetValue(s.GroupId, out var gn) && !string.IsNullOrWhiteSpace(gn) ? gn : "group";
                                _customGroupNames[ng] = nm + " copy";
                                newGroups.Add((JsonNode)new JsonObject { ["group"] = ng, ["name"] = nm + " copy", ["copy_of"] = s.GroupId });
                            }
                            ins.GroupId = ng;
                        }
                        instances.Add(ins); _newPlacements.Add(path); placed.Add(ins);
                        map[s] = ins; copyOf[ins] = s;
                        ids.Add((JsonNode)NetIdOf(ins));
                        if (_ext.TryGetValue(s, out var er) && er != null && !er.Empty && IsExtInst(ins))
                        {
                            var rec = er.Clone();
                            ExtSet(ins, rec.Clone());
                            ops.Add(new ExtOp(this, ins, null, rec, "AI: duplicate"));
                            if (rec.Textures.Any(t => t.Pending)) urls = true;
                        }
                    }
                    if (map.Count == 0) continue;
                    BuildingSkinsCopyDup(map);   // grade, skin, colour, wallpapers (BuildingSkinsCopy.cs)
                    IODupWires(map, ioOps);      // IO settings + the wires inside this copy (IOEdit.cs)
                    sets.Add(ids);
                }
                if (placed.Count == 0) { var e = McpResult.Of(new JsonObject { ["copies"] = 0, ["ids"] = new JsonArray(), ["errors"] = errs }); e.IsError = true; return e; }

                // the settings the editor's duplicate leaves out (server extension fields), then one IO undo step for the whole call
                int wires = 0;
                foreach (var r in _io)
                {
                    if (r.Inst == null || !copyOf.TryGetValue(r.Inst, out var s)) continue;
                    var sr = McpIoRecOf(s);
                    if (sr != null) { r.pressPowerTime = sr.pressPowerTime; r.pressPowerAmount = sr.pressPowerAmount; r.bookmarks = sr.bookmarks; r.isStatic = sr.isStatic; }
                    foreach (var c in r.outputs) if (c != null) { int ti = FindRecAt(c.fullPath, c.x, c.y, c.z); if (ti >= 0 && _io[ti].Inst != null && copyOf.ContainsKey(_io[ti].Inst)) wires++; }
                }
                if (ioOps.Count > 0)
                {
                    _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel();
                    ops.Add(new EntityOp<IOEntityRec>("AI: duplicate io", _io, ioBefore, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
                }
                ops.Insert(0, new ScatterOp(this, placed, world));

                // re-join building blocks with their new neighbours (trims, corner caps), on undo / redo too
                IUndoable step = new CompositeOp("AI: duplicate", ops);
                var blocks = placed.Where(i => BpDefFor(InstPath(i)) != null).ToList();
                if (blocks.Count > 0)
                {
                    _bpBlocksStamp = -1;
                    var copySet = blocks.ToHashSet();
                    var nb = blocks.SelectMany(BpLinkedBlocks).Where(i => !copySet.Contains(i)).Distinct().ToList();
                    BpRefreshSkins(blocks.Concat(nb));
                    step = new McpRejoinOp(this, step, blocks, nb);
                }
                Push(new CompositeOp($"AI: duplicate ({placed.Count})", new List<IUndoable> { step }));
                if (vol) { RebuildWaterCullVolumes(); BuildWaterMesh(); }
                if (urls) SignImageUrlEnsureTick();

                var o = new JsonObject { ["copies"] = placed.Count, ["ids"] = McpJArr(placed.Select(i => (JsonNode)NetIdOf(i))) };
                if (count > 1) o["sets"] = sets;
                if (newGroups.Count > 0) o["groups"] = newGroups;
                if (wires > 0) o["wires"] = wires;
                if (notes.Count > 0) o["notes"] = notes;
                if (errs.Count > 0) o["errors"] = errs;
                return McpResult.Of(o);
            });
    }
}
