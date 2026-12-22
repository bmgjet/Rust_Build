using System;
using System.Collections.Generic;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// The ring search shared by GenerateRoadRing / GenerateRailRing (the game duplicates it in both). Nodes start on a
    /// square (the game's layout) or, for an island, on rays from the island centre to its coast, walk inwards until the
    /// ground is usable, get joined by A* and the joins are trimmed into one closed loop. The search itself is the
    /// game's code; only the node layout and the tunable limits are new.
    /// </summary>
    public static class RingBuilder
    {
        /// <summary>Why the last Build gave up (diagnostics).</summary>
        public static string LastFail = "";

        public sealed class RingNode
        {
            public int attempts;
            public float px, py, dx, dy;
            public RingNode next, prev;
            public PathFinder.Node path;
            public RingNode(float pos_x, float pos_y, float dir_x, float dir_y, int stepcount) { px = pos_x; py = pos_y; dx = dir_x; dy = dir_y; attempts = stepcount; }
            public PathFinder.Point position => new PathFinder.Point((int)MathF.Round(px), (int)MathF.Round(py));
            public void Step(int len) { px = Mathf.Clamp(px + dx, 1, len - 2); py = Mathf.Clamp(py + dy, 1, len - 2); attempts--; }
        }

        /// <summary>The game's layout: 4 corners (8 with the edge midpoints on maps ≥ 5000) of the square inset from the map edge, walking towards the centre.</summary>
        public static List<RingNode> GameNodes(int length, float inset, int count)
        {
            int num = (int)(length * inset);
            if (num < 1) num = 1;
            int stepcount = num;
            int num3 = length / 2;
            int pos_x = num, pos_x2 = length - num, pos_y = num, pos_y2 = length - num;
            if (count <= 0) count = World.Size >= 5000 ? 8 : 4;
            if (count == 8)
                return new List<RingNode>
                {
                    new RingNode(num3, pos_y2, 0, -1, stepcount),
                    new RingNode(pos_x2, pos_y2, -1, -1, stepcount),
                    new RingNode(pos_x2, num3, -1, 0, stepcount),
                    new RingNode(pos_x2, pos_y, -1, 1, stepcount),
                    new RingNode(num3, pos_y, 0, 1, stepcount),
                    new RingNode(pos_x, pos_y, 1, 1, stepcount),
                    new RingNode(pos_x, num3, 1, 0, stepcount),
                    new RingNode(pos_x, pos_y2, 1, -1, stepcount)
                };
            if (count == 4)
                return new List<RingNode>
                {
                    new RingNode(pos_x2, pos_y2, -1, -1, stepcount),
                    new RingNode(pos_x2, pos_y, -1, 1, stepcount),
                    new RingNode(pos_x, pos_y, 1, 1, stepcount),
                    new RingNode(pos_x, pos_y2, 1, -1, stepcount)
                };
            // any other count: points on the inset square, clockwise from the top, walking straight to the centre
            var list = new List<RingNode>();
            float half = num3 - num;
            for (int k = 0; k < count; k++)
            {
                float a = (90f - k * 360f / count) * Mathf.Deg2Rad;
                float cx = Mathf.Cos(a), cy = Mathf.Sin(a);
                float t = half / Mathf.Max(Mathf.Abs(cx), Mathf.Abs(cy));
                list.Add(new RingNode(num3 + cx * t, num3 + cy * t, -cx, -cy, Mathf.CeilToInt(t)));
            }
            return list;
        }

        /// <summary>
        /// Ring around one island. The game's ring starts on a square around the map centre; an island can be any
        /// shape, so the nodes go on an ellipse fitted to the island's biggest connected patch of usable ground
        /// (principal axes, <c>island.ringradius</c> × its extent), each snapped to the nearest usable cell and walking
        /// towards the patch centre when the search needs it. Tries the configured radius / node count first, then a
        /// few nearby layouts, and only accepts a loop that goes around the centre.
        /// </summary>
        public static (PathFinder.Node first, PathFinder.Node last) BuildIsland(PathFinder pathFinder, int length, Island isl, Func<PathFinder.Point, bool> walkable, int maxDepth)
        {
            float r = Tune.F("island.ringradius");
            int n = Tune.I("island.ringnodes"); if (n <= 0) n = 8;
            // biggest connected patch of usable ground (nodes on separate patches can never be joined)
            var comp = new int[length * length];
            int best = 0, bestSize = 0, id = 0;
            var queue = new int[length * length];
            for (int s = 0; s < comp.Length; s++)
            {
                if (comp[s] != 0) continue;
                var sp = new PathFinder.Point(s % length, s / length);
                if (sp.x < 1 || sp.y < 1 || sp.x > length - 2 || sp.y > length - 2 || !walkable(sp)) { comp[s] = -1; continue; }
                id++;
                int qh = 0, qt = 0; comp[s] = id; queue[qt++] = s;
                while (qh < qt)
                {
                    int c = queue[qh++], x = c % length, y = c / length;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx, ny = y + dy, o = ny * length + nx;
                            if ((dx | dy) == 0 || nx < 1 || ny < 1 || nx > length - 2 || ny > length - 2 || comp[o] != 0) continue;
                            if (!walkable(new PathFinder.Point(nx, ny))) { comp[o] = -1; continue; }
                            comp[o] = id; queue[qt++] = o;
                        }
                }
                if (qt > bestSize) { bestSize = qt; best = id; }
            }
            if (bestSize < 16) { LastFail = "no usable ground"; Debug.Log($"[ring] island {isl.Index}: no usable ground"); return (null, null); }
            var cells = new List<int>(bestSize);
            double mx = 0, my = 0;
            for (int s = 0; s < comp.Length; s++) if (comp[s] == best) { cells.Add(s); mx += s % length; my += s / length; }
            float cx = (float)(mx / cells.Count), cy = (float)(my / cells.Count);
            double sxx = 0, sxy = 0, syy = 0;
            foreach (int c in cells) { double dx = c % length - cx, dy = c / length - cy; sxx += dx * dx; sxy += dx * dy; syy += dy * dy; }
            float ang = 0.5f * (float)Math.Atan2(2 * sxy, sxx - syy);
            float ux = Mathf.Cos(ang), uy = Mathf.Sin(ang);
            var pu = new float[cells.Count]; var pv = new float[cells.Count];
            for (int i = 0; i < cells.Count; i++) { float dx = cells[i] % length - cx, dy = cells[i] / length - cy; pu[i] = Mathf.Abs(dx * ux + dy * uy); pv[i] = Mathf.Abs(-dx * uy + dy * ux); }
            Array.Sort(pu); Array.Sort(pv);
            float ea = Mathf.Max(2f, pu[(int)(pu.Length * 0.97f)]), eb = Mathf.Max(2f, pv[(int)(pv.Length * 0.97f)]);
            Func<PathFinder.Point, bool> main = pt => comp[pt.y * length + pt.x] == best;
            var tries = new List<(float, int)> { (r, n), (r * 0.8f, n), (Mathf.Min(1f, r * 1.2f), n), (r, Math.Max(4, n / 2)), (r * 0.6f, Math.Max(4, n / 2)), (Mathf.Min(1f, r * 1.3f), Math.Max(3, n * 3 / 2)), (r, n * 2), (r * 0.8f, n * 2), (Mathf.Min(1f, r * 1.15f), n * 2) };
            (PathFinder.Node, PathFinder.Node) bestRes = (null, null);
            double bestFrac = 0;
            foreach (var (rad, cnt) in tries)
            {
                var nodes = new List<RingNode>();
                var used = new HashSet<int>();
                for (int k = 0; k < cnt; k++)
                {
                    float t = -k * 2f * Mathf.PI / cnt;
                    float ex = ea * rad * Mathf.Cos(t), ey = eb * rad * Mathf.Sin(t);
                    float tx = cx + ux * ex - uy * ey, ty = cy + uy * ex + ux * ey;
                    int bc = cells[0]; float bd = float.MaxValue;
                    foreach (int c in cells) { float dx = c % length - tx, dy = c / length - ty, d = dx * dx + dy * dy; if (d < bd) { bd = d; bc = c; } }
                    if (!used.Add(bc)) continue;
                    float px = bc % length, py = bc / length, dcx = cx - px, dcy = cy - py, dl = Mathf.Sqrt(dcx * dcx + dcy * dcy);
                    nodes.Add(dl < 1f ? new RingNode(px, py, 0, 0, 0) : new RingNode(px, py, dcx / dl, dcy / dl, Mathf.CeilToInt(dl)));
                }
                if (nodes.Count < 3) continue;
                var res = Build(pathFinder, length, nodes, main, maxDepth);
                double frac = res.first != null ? Enclosed(res.first) / (Mathf.PI * ea * eb * rad * rad) : 0;
                if (frac >= 0.15) return res;
                if (frac > bestFrac) { bestFrac = frac; bestRes = res; }
                Debug.Log($"[ring] island {isl.Index}: radius {rad:F2}, {nodes.Count}/{cnt} nodes: {(res.first == null ? LastFail : $"loop encloses only {frac:P0} of the planned ellipse")}");
            }
            // nothing closed a proper loop: take the widest one that still encloses something
            return bestFrac >= 0.05 ? bestRes : (null, null);
        }

        /// <summary>Area (cells²) enclosed by a closed node chain; 0 for chains under 8 nodes (paths that run out and back enclose nothing).</summary>
        static double Enclosed(PathFinder.Node first)
        {
            double area = 0;
            int n = 0;
            for (var p = first; p != null && p.next != null; p = p.next, n++) area += (double)p.point.x * p.next.point.y - (double)p.next.point.x * p.point.y;
            return n >= 8 ? Math.Abs(area) * 0.5 : 0;
        }

        /// <summary>The game's ring search. Returns the closed loop's first and last node, or nulls when no ring fits.</summary>
        public static (PathFinder.Node first, PathFinder.Node last) Build(PathFinder pathFinder, int length, List<RingNode> list, Func<PathFinder.Point, bool> walkable, int maxDepth)
        {
            if (list.Count < 2) return (null, null);
            for (int i = 0; i < list.Count; i++)
            {
                RingNode ringNode = list[i];
                ringNode.next = list[(i + 1) % list.Count];
                ringNode.prev = list[(i - 1 + list.Count) % list.Count];
                while (!walkable(ringNode.position))
                {
                    if (ringNode.attempts <= 0) { LastFail = "start"; return (null, null); }
                    ringNode.Step(length);
                }
            }
            foreach (RingNode item in list)
                item.path = pathFinder.FindPath(item.position, item.next.position, maxDepth);
            bool flag = false;
            while (!flag)
            {
                flag = true;
                PathFinder.Point point = new PathFinder.Point(0, 0);
                foreach (RingNode item2 in list) point += item2.position;
                point /= list.Count;
                float num5 = float.MinValue;
                RingNode ringNode2 = null;
                foreach (RingNode item3 in list)
                {
                    if (item3.path == null)
                    {
                        float num6 = new Vector2(item3.position.x - point.x, item3.position.y - point.y).magnitude;
                        if (item3.prev.path == null) num6 *= 1.5f;
                        if (num6 > num5) { num5 = num6; ringNode2 = item3; }
                    }
                }
                if (ringNode2 == null) continue;
                do
                {
                    if (ringNode2.attempts <= 0) { LastFail = "attempts"; return (null, null); }
                    ringNode2.Step(length);
                }
                while (!walkable(ringNode2.position));
                ringNode2.path = pathFinder.FindPath(ringNode2.position, ringNode2.next.position, maxDepth);
                ringNode2.prev.path = pathFinder.FindPath(ringNode2.prev.position, ringNode2.position, maxDepth);
                flag = false;
            }
            for (int j = 0; j < list.Count; j++)
            {
                RingNode ringNode3 = list[j];
                RingNode ringNode4 = list[(j + 1) % list.Count];
                PathFinder.Node node = null, node2 = null;
                for (PathFinder.Node node3 = ringNode3.path; node3 != null; node3 = node3.next)
                    for (PathFinder.Node node4 = ringNode4.path; node4 != null; node4 = node4.next)
                        if (Mathf.Abs(node3.point.x - node4.point.x) <= 15 && Mathf.Abs(node3.point.y - node4.point.y) <= 15)
                        {
                            if (node == null || node3.cost > node.cost) node = node3;
                            if (node2 == null || node4.cost < node2.cost) node2 = node4;
                        }
                if (node != null && node2 != null)
                {
                    PathFinder.Node node5 = pathFinder.FindPath(node.point, node2.point, maxDepth);
                    if (node5 != null && node5.next != null)
                    {
                        node.next = node5.next;
                        ringNode4.path = node2;
                    }
                }
            }
            for (int k = 0; k < list.Count; k++)
            {
                RingNode ringNode5 = list[k];
                RingNode ringNode6 = list[(k + 1) % list.Count];
                PathFinder.Node node6 = null, node7 = null;
                for (PathFinder.Node node8 = ringNode5.path; node8 != null; node8 = node8.next)
                    for (PathFinder.Node node9 = ringNode6.path; node9 != null; node9 = node9.next)
                        if (Mathf.Abs(node8.point.x - node9.point.x) <= 1 && Mathf.Abs(node8.point.y - node9.point.y) <= 1)
                        {
                            if (node6 == null || node8.cost > node6.cost) node6 = node8;
                            if (node7 == null || node9.cost < node7.cost) node7 = node9;
                        }
                if (node6 != null && node7 != null)
                {
                    node6.next = null;
                    ringNode6.path = node7;
                }
            }
            PathFinder.Node node10 = null, node11 = null;
            foreach (RingNode item4 in list)
            {
                if (node10 == null) { node10 = item4.path; node11 = item4.path; }
                else node11.next = item4.path;
                if (node11 == null) { LastFail = "gap"; return (null, null); }
                while (node11.next != null) node11 = node11.next;
            }
            if (node10 == null) { LastFail = "empty"; return (null, null); }
            node11.next = new PathFinder.Node(node10.point, node10.cost, node10.heuristic);
            return (node10, node11);
        }

        public static List<Vector3> Points(PathFinder.Node first, int length)
        {
            var list2 = new List<Vector3>();
            for (PathFinder.Node node12 = first; node12 != null; node12 = node12.next)
            {
                float normX = ((float)node12.point.x + 0.5f) / (float)length;
                float normZ = ((float)node12.point.y + 0.5f) / (float)length;
                list2.Add(new Vector3(TerrainMeta.DenormalizeX(normX), Mathf.Max(TerrainMeta.HeightMap.GetHeight(normX, normZ), 1f), TerrainMeta.DenormalizeZ(normZ)));
            }
            return list2;
        }
    }
}
