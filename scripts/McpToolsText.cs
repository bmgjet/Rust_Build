using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// AI assistant tools (Mcp.cs): signs. Same letters as Tools > Create Text (TextGen.cs), at a place, size and facing of choice, with
// a dark board behind them (the letters are white and one-sided) and a second copy for readers on the other side.
public partial class Main
{
    const string McpTextBoard = "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_charcoal_01.prefab";   // 1 m cube, pivot in the middle

    void McpToolsText()
    {
        McpRegSync("text_place", "prefabs", "Place text (signs)",
            "Write text with Rust's sign letter prefabs (A-Z, 0-9, one prefab per character, one undo step). The letters are white and can be read from one side only, " +
            "so the call puts a dark board behind them unless board is false, and both_sides adds a second copy for readers on the other side. x, y, z is the middle of " +
            "the text block; facing is the direction the text looks, towards the reader (degrees clockwise from north: 180 = read by someone standing south of it). " +
            "On a wall, give a point on the wall and the wall's outward direction. A new line starts a second row. Returns the ids and the size of the sign. " +
            "Example: {\"text\": \"HARBOUR\\nTOWN\", \"x\": 10, \"y\": 14.5, \"z\": -20, \"facing\": 180, \"letter_height\": 0.8, \"both_sides\": true}.",
            McpS.Obj(new[] { "text", "x", "y", "z", "facing" }, ("text", McpS.Str("Letters, digits and spaces; a new line starts a new row. Other characters are left as a space.")),
                ("x", McpS.Num("x (m, east +)")), ("y", McpS.Num("Height of the middle of the text (m).")), ("z", McpS.Num("z (m, north +)")),
                ("facing", McpS.Num("Direction the text looks, towards the reader (degrees clockwise from north).")),
                ("letter_height", McpS.Num("Height of a letter (m, 0.1-20, default 0.6).")), ("both_sides", McpS.Bool("Second copy on the back (default false).", false)),
                ("board", McpS.Bool("Dark board behind the text (default true).", true)), ("board_depth", McpS.Num("Thickness of the board (m, 0.02-5, default 0.12)."))), "edit map", a =>
            {
                string text = a.Str("text").Replace("\r", "");
                if (text.Length > 200) throw new McpArgException("text is longer than 200 characters");
                float x = a.F("x"), y = a.F("y"), z = a.F("z"), high = a.F("letter_height", 0.6f), depth = a.F("board_depth", 0.12f);
                McpInMap(x, z, "text");
                if (!(high >= 0.1f && high <= 20f)) throw new McpArgException("letter_height must be 0.1 to 20 m");
                if (!(depth >= 0.02f && depth <= 5f)) throw new McpArgException("board_depth must be 0.02 to 5 m");
                bool board = a.Bool("board", true), both = a.Bool("both_sides", false);
                var lines = text.Split('\n').Select(l => l.Trim()).ToList();
                while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
                while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
                if (!lines.Any(l => l.Any(c => TextGenPath(c) != null))) throw new McpArgException("text has no letters or digits");
                const float glyph = 0.2f;   // height of a letter at scale 1
                float s = high / glyph, wide = lines.Max(l => l.Sum(TextGenAdv)) * s, pitch = high * TextGenLineGap;
                float bw = wide + high, bh = (lines.Count - 1) * pitch + high * 1.7f;
                var mid = McpG(x, y, z); var placed = new List<Inst>(); var ids = new JsonArray();

                bool Put(string path, Func<Node3D, Transform3D> at)
                {
                    var go = bundles?.ResolveGameObject(path);
                    var node = go == null ? null : PlacePrefab(go, path, mid, 0f);
                    if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); return false; }
                    world.AddChild(node);
                    node.Transform = at(node);
                    var ins = new Inst { Node = node, Id = pool.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
                    instances.Add(ins); _newPlacements.Add(path); placed.Add(ins); ids.Add((JsonNode)NetIdOf(ins));
                    return true;
                }

                float yaw = Mathf.DegToRad(a.F("facing")); int missing = 0;
                var front = new Vector3(Mathf.Sin(yaw), 0, -Mathf.Cos(yaw));   // towards the reader, z mirrored
                if (board && !Put(McpTextBoard, _ => new Transform3D(new Basis(Vector3.Up, Mathf.Atan2(-front.X, -front.Z)).ScaledLocal(new Vector3(bw, bh, depth)), mid))) missing++;
                foreach (var look in both ? new[] { front, -front } : new[] { front })
                {
                    // a glyph's face is its local -Z and it reads along its local -X (TextGen.cs)
                    var basis = new Basis(Vector3.Up, Mathf.Atan2(-look.X, -look.Z)); var right = -basis.X;
                    var face = mid + look * ((board ? depth / 2f : 0f) + 0.02f);
                    for (int li = 0; li < lines.Count; li++)
                    {
                        float u = -lines[li].Sum(TextGenAdv) * s / 2f, v = ((lines.Count - 1) / 2f - li) * pitch;
                        foreach (char c in lines[li])
                        {
                            float adv = TextGenAdv(c) * s; string path = TextGenPath(c); float cu = u + adv / 2f; u += adv;
                            if (path == null) continue;
                            if (!Put(path, node =>
                                {
                                    node.Transform = Transform3D.Identity;
                                    var ce = TextGenLocalBounds(node, out var bb) ? bb.GetCenter() : Vector3.Zero;
                                    return new Transform3D(basis.ScaledLocal(Vector3.One * s), face + right * cu + Vector3.Up * v - basis * new Vector3(ce.X, ce.Y, 0f) * s);
                                })) missing++;
                        }
                    }
                }
                if (placed.Count > 0) Push(new CompositeOp("AI: place text", new List<IUndoable> { new ScatterOp(this, placed, world) }));
                var o = new JsonObject { ["placed"] = ids.Count, ["ids"] = ids, ["width_m"] = Math.Round(board ? bw : wide, 2), ["height_m"] = Math.Round(board ? bh : (lines.Count - 1) * pitch + high, 2) };
                if (missing > 0) o["not_placed"] = missing;
                int blank = text.Count(c => !char.IsWhiteSpace(c) && TextGenPath(c) == null);
                if (blank > 0) o["left_as_space"] = blank;
                var r = McpResult.Of(o); if (ids.Count == 0) r.IsError = true;
                return r;
            });
    }
}
