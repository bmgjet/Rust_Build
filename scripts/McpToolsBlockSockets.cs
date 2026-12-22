using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tools (Mcp.cs): building block sockets from the building planner, and attaching a new block to one.
// block_sockets lists a placed block's sockets (BpDef.Socks, BuildingPlanner.cs) in world space with what uses them
// (BpCanConnect, as BpComputeLinks finds links) and which blocks can attach (BpTestTarget). block_attach aims the planner at
// one socket as its verifier does (BpAimSocket), solves the placement with the planner's own rules (BpUpdatePlacement:
// occupancy, socket mods, deploy volumes, proximity), builds the block like BpCreate and re-joins it and its neighbours
// (BpRefreshSkins, BuildingJoins.cs). Planner maths is Unity space, which is what MCP positions are already.
public partial class Main
{
    static readonly string[] McpCompass = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };

    static string McpSockShort(BpSock s) { var parts = s.Name.Split('/'); return parts.Length > 2 ? string.Join("/", parts.Skip(2)) : s.Name; }

    // where a socket sits on its block: a compass side from the block's centre, or top / bottom / centre above or below it
    static string McpSockSide(Vector3 w, Vector3 centre)
    {
        var d = w - centre;
        if (new Vector2(d.X, d.Z).Length() < 0.4f) return d.Y > 0.3f ? "top" : d.Y < -0.3f ? "bottom" : "centre";
        float ang = Mathf.PosMod(Mathf.RadToDeg(Mathf.Atan2(d.X, d.Z)), 360f);
        return McpCompass[(int)Mathf.Round(ang / 45f) % 8];
    }

    BpDef McpBlockDefOf(Inst ins, out string err)
    {
        err = null;
        string p = InstPath(ins);
        var def = p != null && p.StartsWith(BpRoot, StringComparison.OrdinalIgnoreCase) ? BpDefFor(p) : null;
        if (def == null) err = $"{NetIdOf(ins)}: {Path.GetFileName(p)} is not a building block with sockets (prefab_sockets covers modular prefabs)";
        return def;
    }

    BpDef McpBlockDefNamed(string s)
    {
        s = (s ?? "").Trim().Replace('\\', '/').ToLowerInvariant();
        if (s.Length == 0) return null;
        string file = s.EndsWith(".prefab") ? s : s + ".prefab";
        if (s.Contains('/')) return file.StartsWith(BpRoot, StringComparison.OrdinalIgnoreCase) ? BpDefFor(file) : null;
        string f = Path.GetFileName(file);
        return BpCatalog().FirstOrDefault(d => Path.GetFileName(d.Path).Equals(f, StringComparison.OrdinalIgnoreCase))
            ?? _allPaths.Where(p => p.StartsWith(BpRoot, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(p).Equals(f, StringComparison.OrdinalIgnoreCase)).Select(BpDefFor).FirstOrDefault(d => d != null);
    }

    // socket by index (number) or name (full or the short part after "<block>/sockets/"); ambiguous names are refused
    static int McpSockIndex(BpDef def, JsonNode n)
    {
        string v = n is JsonValue jv && jv.TryGetValue(out string sv) ? sv.Trim() : n?.ToJsonString() ?? "";
        if (int.TryParse(v, out int i))
        {
            if (i < 0 || i >= def.Socks.Count) throw new McpArgException($"socket {i} does not exist ({def.Name} has sockets 0-{def.Socks.Count - 1}; block_sockets lists them)");
            return i;
        }
        var hits = Enumerable.Range(0, def.Socks.Count).Where(k => def.Socks[k].Name.Equals(v, StringComparison.OrdinalIgnoreCase) || McpSockShort(def.Socks[k]).Equals(v, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1) throw new McpArgException($"socket name '{v}' is used by sockets {string.Join(", ", hits)}: give the index");
        throw new McpArgException($"{def.Name} has no socket '{v}' (block_sockets lists them)");
    }

    // blocks (file names) with a male socket the planner would try on this female socket
    List<string> McpSockAttachable(BpSock s)
    {
        var probe = new BpTarget { Sock = s, Valid = true };
        return BpCatalog().Concat(_bpDefs.Values.Where(d => d != null && d.Path.StartsWith(BpRoot, StringComparison.OrdinalIgnoreCase))).Distinct()
            .Where(d => d.Socks.Any(m => m.Male && !m.MaleDummy && BpTestTarget(m, probe)))
            .Select(d => Path.GetFileNameWithoutExtension(d.Path)).Distinct().OrderBy(x => x).ToList();
    }

    void McpToolsBlockSockets()
    {
        McpRegSync("block_sockets", "buildings", "Building block sockets",
            "Sockets of a placed building block, from the building planner: index, name, kind (socket class), male / female, world position x, y, z and forward direction, " +
            "side (compass side of the block it sits on, or top / bottom / centre), used (another block joins there) with used_by ids, free (a new block can go there: a female " +
            "attach point that is not taken) and attachable (the blocks the planner can put there). Default: only the attach points (female sockets); all true lists every socket " +
            "(male ones, neighbour / stability sockets). Use the index or name with block_attach. Example: {\"id\": \"0:12\"}.",
            McpS.Obj(new[] { "id" }, ("id", McpS.Str("Placed building block id.")), ("all", McpS.Bool("List every socket, not only attach points (default false).", false)),
                ("attachable", McpS.Bool("List the blocks that fit each attach point (default true).", true))), "map", a =>
            {
                string id = a.Str("id");
                if (!McpInstById().TryGetValue(id, out var ins)) throw new McpArgException($"{id}: no such prefab");
                var def = McpBlockDefOf(ins, out string derr) ?? throw new McpArgException(derr);
                bool all = a.Bool("all", false), att = a.Bool("attachable", true);
                var (p, q) = BpU(ins.Node.GlobalTransform);
                var centre = p + q * def.BoundsC;
                var near = BpNear(p, 14f).Where(i => i != ins).Select(i => (i, d: BpDefFor(InstPath(i)), t: BpU(i.Node.GlobalTransform))).ToList();
                var arr = new JsonArray();
                for (int k = 0; k < def.Socks.Count; k++)
                {
                    var s = def.Socks[k];
                    bool fem = s.Female && !s.FemaleDummy;
                    if (!all && !fem) continue;
                    var users = new List<Inst>();
                    foreach (var (oi, od, (op, oq)) in near)
                        if (od.Socks.Any(os => BpCanConnect(s, p, q, os, op, oq) || BpCanConnect(os, op, oq, s, p, q))) users.Add(oi);
                    var w = p + q * s.Pos; var f = (q * s.Rot * BpFwd).Normalized();
                    var o = new JsonObject
                    {
                        ["index"] = k, ["name"] = McpSockShort(s), ["kind"] = s.Cls, ["male"] = s.Male && !s.MaleDummy, ["female"] = fem,
                        ["x"] = R2(w.X), ["y"] = R2(w.Y), ["z"] = R2(w.Z), ["forward"] = new JsonObject { ["x"] = R2(f.X), ["y"] = R2(f.Y), ["z"] = R2(f.Z) },
                        ["side"] = McpSockSide(w, centre), ["used"] = users.Count > 0,
                    };
                    if (users.Count > 0) o["used_by"] = McpJArr(users.Distinct().Select(NetIdOf));
                    if (fem)
                    {
                        var t = new BpTarget { Valid = true, Ent = ins, EntDef = def, EntPos = p, EntRot = q, Sock = s };
                        o["free"] = !BpOccupied(t, BpNear(t.WorldPos(), 14f));
                        if (att) o["attachable"] = McpJArr(McpSockAttachable(s));
                    }
                    arr.Add(o);
                }
                return McpResult.Of(new JsonObject { ["id"] = id, ["path"] = InstPath(ins), ["block"] = def.Name, ["grade"] = GradeNames[Math.Clamp(BlockGrade(ins), 0, 4)].ToLowerInvariant(), ["sockets"] = arr });
            });

        McpRegSync("block_attach", "buildings", "Attach a building block",
            "Build a new block on a socket of a placed building block with the building planner's own placement, as clicking that socket in the planner does: the block " +
            "joins exactly (no offsets to work out), then it and its neighbours are re-joined (trims, corner caps, roof joins). One undo step. to_id = the placed block, " +
            "socket = index or name from block_sockets, path = the block to build (\"wall\", \"floor\", \"block.stair.lshape\" or a full assets/prefabs/building core/… path), " +
            "grade (default: the grade of to_id), skin (as block_set). Refused with the planner's reason when the socket is taken or the block does not fit (\"Socket occupied\", " +
            "\"Not enough space (…)\", \"Not in terrain\"…). Options: rotate (degrees about the vertical, for blocks the planner turns with R), from {x, y, z} (where the " +
            "builder stands: decides which way a block faces where the planner picks by the aim; default 2 m above the socket, towards to_id's centre), ignore_rules (snap only, " +
            "as the panel's Ignore placement rules: e.g. foundations off the ground; a taken socket is still refused). A locked to_id refuses. " +
            "Example: {\"to_id\": \"0:12\", \"socket\": \"wall-female/1\", \"path\": \"wall\", \"grade\": \"stone\"}.",
            McpS.Obj(new[] { "to_id", "socket", "path" }, ("to_id", McpS.Str("Placed building block to attach to.")),
                ("socket", new JsonObject { ["description"] = "Socket index or name (block_sockets).", ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "integer", ["minimum"] = 0 }, new JsonObject { ["type"] = "string" }) }),
                ("path", McpS.Str("Block to build: file name (wall, floor, foundation.triangle…) or full path.")), ("grade", McpGradeSchema), ("skin", McpSkinSchema),
                ("rotate", McpS.Num("Degrees about the vertical (blocks the planner can turn with R).")),
                ("from", McpS.Obj(("x", McpS.Num(null)), ("y", McpS.Num(null)), ("z", McpS.Num(null))).Desc("Where the builder stands (m).")),
                ("ignore_rules", McpS.Bool("Snap only, skip the placement rules (default false).", false))), "edit map", a =>
            {
                string id = a.Str("to_id");
                if (!McpInstById().TryGetValue(id, out var host)) throw new McpArgException($"{id}: no such prefab");
                var errs = new JsonArray();
                if (McpLockedRefuse(host, errs)) return McpResult.Err((string)errs[0]);
                var hdef = McpBlockDefOf(host, out string derr) ?? throw new McpArgException(derr);
                int si = McpSockIndex(hdef, a.O["socket"]);
                var s = hdef.Socks[si];
                if (!s.Female || s.FemaleDummy) throw new McpArgException($"socket {si} ({McpSockShort(s)}) is not an attach point (block_sockets lists the female ones)");
                var def = McpBlockDefNamed(a.Str("path")) ?? throw new McpArgException($"'{a.Str("path")}' is not a building block the planner can build (block_sockets attachable lists what fits)");
                var probe = new BpTarget { Sock = s, Valid = true };
                if (!def.Socks.Any(m => m.Male && !m.MaleDummy && BpTestTarget(m, probe)))
                    throw new McpArgException($"{Path.GetFileNameWithoutExtension(def.Path)} can't go on socket {si} ({McpSockShort(s)}); it takes: {string.Join(", ", McpSockAttachable(s))}");
                int grade = a.Has("grade") ? McpGradeOf(a.O["grade"]) : Math.Clamp(BlockGrade(host), 0, 4);
                ulong skin = 0;
                if (a.Has("skin"))
                {
                    skin = McpSkinOf(a.O["skin"], grade);
                    if (skin != 0 && !(BlockInfoFor(null, def.Path)?.Grades.Any(x => x.type == grade && x.skin == skin) ?? false))
                        throw new McpArgException($"{BsSkinName(skin)} is not a {GradeNames[grade]} skin of {Path.GetFileName(def.Path)} (block_skins lists the skins of each grade).");
                }
                float rot = a.F("rotate", 0);
                if (Mathf.Abs(rot) > 1e-3f && !def.CanRotate) throw new McpArgException($"{def.Name} can't be turned before placing (the planner's R does nothing for it)");

                var (hp, hq) = BpU(host.Node.GlobalTransform);
                var c = BpSelectBounds(s, hp, hq).C;
                Vector3 eye;
                if (a.Obj("from") is JsonObject fo) { var f = new McpArgs(fo); eye = new Vector3(f.F("x", c.X), f.F("y", c.Y + 2f), f.F("z", c.Z)); }
                else
                {
                    var hc = hp + hq * hdef.BoundsC; var back = new Vector3(hc.X - c.X, 0f, hc.Z - c.Z);
                    eye = c + Vector3.Up * 2f + (back.LengthSquared() > 0.04f ? back.Normalized() * 2f : Vector3.Zero);
                }
                var dir = c - eye; dir = dir.LengthSquared() < 1e-6f ? Vector3.Down : dir.Normalized();
                var t = new BpTarget { Valid = true, RayO = eye, RayD = dir, Rot = new Vector3(0f, rot, 0f), Ent = host, EntDef = hdef, EntPos = hp, EntRot = hq, Sock = s, Pos = c };
                var near = BpNear(t.WorldPos(), 14f);
                string sname = $"socket {si} ({McpSockShort(s)}) of {id}";
                if (BpOccupied(t, near)) return McpResult.Err($"Can't build {def.Name} on {sname}: Socket occupied");
                bool free = a.Bool("ignore_rules", false);
                if (!BpUpdatePlacement(def, t, free, out var pl, out _, out string perr)) return McpResult.Err($"Can't build {def.Name} on {sname}: {perr}");
                bool joined = def.Socks.Any(m => m.Male && (BpCanConnect(m, pl.Pos, pl.Rot, s, hp, hq) || BpCanConnect(s, hp, hq, m, pl.Pos, pl.Rot)));

                // BpCreate without its own undo step and the panel's skin picks
                var go = ResolveDataGo(def.Path);
                if (go == null) return McpResult.Err($"{def.Path} is not in the bundles");
                Node3D node;
                _blockBuildGrade = grade;
                try { node = PlacePrefabXf(go, def.Path, BpXf(pl.Pos, pl.Rot)); } finally { _blockBuildGrade = 0; }
                if (node == null) return McpResult.Err($"{def.Path} could not be built");
                world.AddChild(node);
                var ins = new Inst { Node = node, Id = def.Id, MapIndex = -1, IsNew = true, NewPath = def.Path, Modified = true };
                instances.Add(ins); _newPlacements.Add(def.Path); _blockGrade[ins] = grade;
                if (skin != 0 && BsBlock(ins)) BsSetRaw(ins, new BsRec { Skin = skin }, false);
                _bpBlocksStamp = -1;
                var nb = BpLinkedBlocks(ins).ToList();
                BpRefreshSkins(nb.Append(ins));
                Push(new CompositeOp($"AI: attach {Path.GetFileNameWithoutExtension(def.Path)}", new List<IUndoable> { new BpPlaceOp(this, new PlaceOp(this, ins, world), ins, nb) }));

                var o = McpInstJson(ins);
                o["attached_to"] = new JsonObject { ["id"] = id, ["socket"] = si, ["name"] = McpSockShort(s) };
                o["joined"] = joined;
                o["neighbours_rejoined"] = nb.Count;
                if (free) o["rules"] = "ignored (snap only)";
                return McpResult.Of(o);
            });
    }
}
