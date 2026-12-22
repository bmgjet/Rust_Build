using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GQuat = Godot.Quaternion;

namespace RustBuild;

// ice28: underwater build rooms under icebergs. Every iceberg body (the game's iceberg_a … iceberg_f, placed on their own
// or nested in the decor iceberg_1 … iceberg_5 the generator places) has a flat underside. That flat section (downward
// faces within 1.2 m of the lowest point, rasterised on a 1 m grid in the mesh's own space) is searched for the
// rectangle that best fits the asked room size; the room is never larger than it. The room hangs under the ice:
// cube_tiled_ice_02 walls and ceiling (ceiling pushed 0.25 m into the iceberg), an ice floor with an optional entrance
// hole to swim up through, and the two pieces the game's building rules need (server code):
//   - water_trigger (WaterVisibilityTrigger, layer 18) over the inside: WaterLevel.GetWaterInfo → WaterCollision.GetIgnore
//     says "no water" there, so SocketMod_InWater passes and players breathe / stand dry;
//   - invisible_collider (layer 16 = Terrain) on the floor: SocketMod_TerrainCheck casts 3 m down for the Terrain layer,
//     so foundations can be placed.
// All normal prefabs, one undo step (co-op picks it up from the undo stack), optional group per room.
public partial class Main
{
    const string IcePathCube = "assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_ice_02.prefab";
    const string IcePathWater = "assets/bundled/prefabs/modding/volumes_and_triggers/water_trigger.prefab";
    const string IcePathFloor = "assets/bundled/prefabs/modding/volumes_and_triggers/invisible_collider.prefab";
    const float IceMargin = 0.5f, IceMinRoom = 3f, IceMinHeight = 2.5f;

    sealed class IceSettings
    {
        public float W = 12f, L = 16f, H = 5f, Wall = 1f, Hole = 3f;
        public bool Ceiling = true, Floor = true, Entrance = true, Group = true, SelectedOnly;
        public IceSettings Clone() => (IceSettings)MemberwiseClone();
    }

    // flat underside of one iceberg mesh, in the mesh's own space (1 m cells; NaN = not part of the flat section)
    sealed class IceBot { public float X0, Z0, Cs = 1f, MinY; public int Nx, Nz; public float[] Y; public int Cells; }

    sealed class IceRoom
    {
        public Inst Ins; public MeshInstance3D Mi; public string Name;
        public Vector3 C, Ax, Az; public float W, L, H, Wall, CeilTop, FloorTop, MaxW, MaxL;
        public string Skip, Note; public List<DgItem> Items = new();
        public Vector3 Corner(float x, float y, float z) => C + Ax * x + Vector3.Up * y + Az * z;
    }

    readonly Dictionary<ulong, IceBot> _iceBotCache = new();

    static bool IceIsIcebergPath(string p) => p != null && (p.Contains("/nature/ice/iceberg_") || p.Contains("/decor/iceberg/iceberg_"));

    // iceberg bodies under an instance: per parent node the iceberg mesh with the most vertices (LOD0; LODs / shadow proxies skipped)
    List<MeshInstance3D> IceBodies(Inst ins)
    {
        var best = new Dictionary<Node, (MeshInstance3D mi, int v)>();
        void Walk(Node n)
        {
            foreach (var c in n.GetChildren())
            {
                if (c is MeshInstance3D mi && mi.Mesh is ArrayMesh m && m.GetSurfaceCount() > 0 && IceIsBodyMesh(mi, m))
                {
                    int v = 0; for (int s = 0; s < m.GetSurfaceCount(); s++) v += m.SurfaceGetArrayLen(s);
                    var par = mi.GetParent();
                    if (!best.TryGetValue(par, out var cur) || v > cur.v) best[par] = (mi, v);
                }
                if (c is Node3D) Walk(c);
            }
        }
        Walk(ins.Node);
        return best.Values.Select(b => b.mi).ToList();
    }

    static bool IceIsBodyMesh(MeshInstance3D mi, Mesh m)
    {
        string mn = m.ResourceName ?? "", nn = mi.Name.ToString();
        if (nn.StartsWith("shadow_proxy") || mn.Contains("ice_sheet")) return false;
        if (mn.StartsWith("iceberg_") || nn.StartsWith("iceberg_")) return true;
        for (int s = 0; s < m.GetSurfaceCount(); s++)
        {
            string mat = (mi.GetActiveMaterial(s) ?? m.SurfaceGetMaterial(s))?.ResourceName ?? "";
            if (mat.StartsWith("iceberg")) return true;
        }
        return false;
    }

    IceBot IceBottom(Mesh m)
    {
        ulong key = m.GetInstanceId();
        if (_iceBotCache.TryGetValue(key, out var cached)) return cached;
        var tris = new List<(Vector3 a, Vector3 b, Vector3 c)>();
        float minY = float.MaxValue;
        for (int s = 0; s < m.GetSurfaceCount(); s++)
        {
            var arr = MeshArrays(m, s);
            if (arr.Count < (int)Mesh.ArrayType.Max) continue;   // GPU refused buffers (Vram.cs MeshArrays)
            var vs = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var ix = arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : arr[(int)Mesh.ArrayType.Index].AsInt32Array();
            if (ix == null || ix.Length == 0) ix = Enumerable.Range(0, vs.Length).ToArray();
            foreach (var v in vs) minY = Mathf.Min(minY, v.Y);
            for (int k = 0; k + 2 < ix.Length; k += 3) tris.Add((vs[ix[k]], vs[ix[k + 1]], vs[ix[k + 2]]));
        }
        var bot = new IceBot { MinY = minY };
        var flat = new List<(Vector3 a, Vector3 b, Vector3 c)>();
        foreach (var t in tris)
        {
            if (Mathf.Max(t.a.Y, Mathf.Max(t.b.Y, t.c.Y)) > minY + 1.2f) continue;
            var cr = (t.b - t.a).Cross(t.c - t.a); float l = cr.Length();
            if (l < 1e-5f || Mathf.Abs(cr.Y / l) < 0.97f) continue;
            flat.Add(t);
        }
        if (flat.Count == 0) { bot.Nx = bot.Nz = 0; bot.Y = System.Array.Empty<float>(); return _iceBotCache[key] = bot; }
        float x0 = flat.Min(t => Mathf.Min(t.a.X, Mathf.Min(t.b.X, t.c.X))), x1 = flat.Max(t => Mathf.Max(t.a.X, Mathf.Max(t.b.X, t.c.X)));
        float z0 = flat.Min(t => Mathf.Min(t.a.Z, Mathf.Min(t.b.Z, t.c.Z))), z1 = flat.Max(t => Mathf.Max(t.a.Z, Mathf.Max(t.b.Z, t.c.Z)));
        bot.X0 = Mathf.Floor(x0); bot.Z0 = Mathf.Floor(z0);
        bot.Nx = (int)Mathf.Ceil(x1 - bot.X0) + 1; bot.Nz = (int)Mathf.Ceil(z1 - bot.Z0) + 1;
        bot.Y = Enumerable.Repeat(float.NaN, bot.Nx * bot.Nz).ToArray();
        foreach (var t in flat)
        {
            float tx0 = Mathf.Min(t.a.X, Mathf.Min(t.b.X, t.c.X)), tx1 = Mathf.Max(t.a.X, Mathf.Max(t.b.X, t.c.X));
            float tz0 = Mathf.Min(t.a.Z, Mathf.Min(t.b.Z, t.c.Z)), tz1 = Mathf.Max(t.a.Z, Mathf.Max(t.b.Z, t.c.Z));
            int j0 = System.Math.Max(0, (int)Mathf.Floor(tx0 - bot.X0 - 0.5f)), j1 = System.Math.Min(bot.Nx - 1, (int)Mathf.Ceil(tx1 - bot.X0 - 0.5f));
            int i0 = System.Math.Max(0, (int)Mathf.Floor(tz0 - bot.Z0 - 0.5f)), i1 = System.Math.Min(bot.Nz - 1, (int)Mathf.Ceil(tz1 - bot.Z0 - 0.5f));
            var a = new Vector2(t.a.X, t.a.Z); var b = new Vector2(t.b.X, t.b.Z); var c = new Vector2(t.c.X, t.c.Z);
            float den = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
            if (Mathf.Abs(den) < 1e-8f) continue;
            for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    var p = new Vector2(bot.X0 + j + 0.5f, bot.Z0 + i + 0.5f);
                    float w1 = ((b.Y - c.Y) * (p.X - c.X) + (c.X - b.X) * (p.Y - c.Y)) / den, w2 = ((c.Y - a.Y) * (p.X - c.X) + (a.X - c.X) * (p.Y - c.Y)) / den, w3 = 1f - w1 - w2;
                    if (w1 < -1e-4f || w2 < -1e-4f || w3 < -1e-4f) continue;
                    float y = w1 * t.a.Y + w2 * t.b.Y + w3 * t.c.Y;
                    int k = i * bot.Nx + j;
                    if (float.IsNaN(bot.Y[k]) || y > bot.Y[k]) bot.Y[k] = y;
                }
        }
        bot.Cells = bot.Y.Count(v => !float.IsNaN(v));
        return _iceBotCache[key] = bot;
    }

    // best rectangle of flat cells for the asked room: (j0, i0, w, h cells), swapped = room width along the mesh's Z
    (int j0, int i0, int w, int h, bool swap, float aX, float aZ) IceFit(IceBot bot, float sx, float sz, IceSettings s)
    {
        var res = (j0: -1, i0: -1, w: 0, h: 0, swap: false, aX: 0f, aZ: 0f);
        if (bot.Nx == 0) return res;
        int nx = bot.Nx, nz = bot.Nz;
        var hgt = new int[nx];
        float bestScore = -1f, bestArea = -1f;
        float pad = 2f * IceMargin + 2f * s.Wall;
        for (int i = 0; i < nz; i++)
        {
            for (int j = 0; j < nx; j++) hgt[j] = float.IsNaN(bot.Y[i * nx + j]) ? 0 : hgt[j] + 1;
            for (int j = 0; j < nx; j++)
            {
                int h = hgt[j]; if (h == 0) continue;
                int l = j, r = j;
                while (l > 0 && hgt[l - 1] >= h) l--;
                while (r < nx - 1 && hgt[r + 1] >= h) r++;
                int w = r - l + 1;
                float aX = w * bot.Cs * sx - pad, aZ = h * bot.Cs * sz - pad;
                foreach (bool sw in new[] { false, true })
                {
                    float rw = Mathf.Min(s.W, sw ? aZ : aX), rl = Mathf.Min(s.L, sw ? aX : aZ);
                    if (rw < IceMinRoom || rl < IceMinRoom) continue;
                    float score = rw * rl, area = aX * aZ;
                    if (score > bestScore + 1e-3f || (Mathf.Abs(score - bestScore) <= 1e-3f && area > bestArea))
                    { bestScore = score; bestArea = area; res = (l, i - h + 1, w, h, sw, aX, aZ); }
                }
            }
        }
        return res;
    }

    IceRoom IcePlanRoom(Inst ins, MeshInstance3D mi, IceSettings s)
    {
        var room = new IceRoom { Ins = ins, Mi = mi, Name = System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? "iceberg") + (mi.GetParent() != ins.Node ? "/" + mi.GetParent().Name : ""), Wall = s.Wall };
        var g = mi.GlobalTransform;
        var bot = IceBottom(mi.Mesh);
        var up = g.Basis.Y.Normalized();
        room.C = g.Origin;
        if (bot.Cells < 9) { room.Skip = "no flat underside"; return room; }
        if (up.Dot(Vector3.Up) < Mathf.Cos(Mathf.DegToRad(10f))) { room.Skip = $"tilted {Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(up.Dot(Vector3.Up), -1f, 1f))):0}°"; return room; }
        float sx = g.Basis.X.Length(), sz = g.Basis.Z.Length();
        var fit = IceFit(bot, sx, sz, s);
        if (fit.j0 < 0) { room.Skip = "flat underside too small"; return room; }
        room.MaxW = fit.swap ? fit.aZ : fit.aX; room.MaxL = fit.swap ? fit.aX : fit.aZ;
        room.W = Mathf.Min(s.W, room.MaxW); room.L = Mathf.Min(s.L, room.MaxL);
        // the rectangle in world space; ceiling = lowest point of the ice over it
        float ceil = float.MaxValue, ceilHi = float.MinValue;
        for (int i = fit.i0; i < fit.i0 + fit.h; i++)
            for (int j = fit.j0; j < fit.j0 + fit.w; j++)
            {
                float y = bot.Y[i * bot.Nx + j]; if (float.IsNaN(y)) continue;
                float wy = (g * new Vector3(bot.X0 + j + 0.5f, y, bot.Z0 + i + 0.5f)).Y;
                ceil = Mathf.Min(ceil, wy); ceilHi = Mathf.Max(ceilHi, wy);
            }
        var lc = new Vector3(bot.X0 + fit.j0 + fit.w * 0.5f, 0, bot.Z0 + fit.i0 + fit.h * 0.5f);
        var wc = g * lc;
        var gx = new Vector3(g.Basis.X.X, 0, g.Basis.X.Z).Normalized(); var gz = new Vector3(g.Basis.Z.X, 0, g.Basis.Z.Z).Normalized();
        room.Ax = fit.swap ? gz : gx;
        float psi = Mathf.Atan2(room.Ax.Z, room.Ax.X);
        room.Az = new Vector3(Mathf.Sin(psi), 0, -Mathf.Cos(psi));
        room.CeilTop = ceil;
        float interiorTop = ceil + (s.Ceiling ? 0.25f - s.Wall : 0f);
        float floorT = s.Floor ? s.Wall : 0.3f;
        room.H = s.H;
        room.C = new Vector3(wc.X, interiorTop - room.H, wc.Z);
        if (ceil > -1f) { room.Skip = "the underside is not under water"; return room; }
        // sea floor: keep the floor (and the entrance below it) clear of the terrain
        float tMax = float.MinValue, hw = room.W * 0.5f + s.Wall, hl = room.L * 0.5f + s.Wall;
        for (int a = -2; a <= 2; a++) for (int b = -2; b <= 2; b++) { var p = room.Corner(hw * a / 2f, 0, hl * b / 2f); tMax = Mathf.Max(tMax, SampleTerrain(p.X, p.Z)); }
        float clear = s.Entrance && s.Floor ? 2.5f : 0.5f;
        float need = tMax + clear + floorT;   // lowest allowed floor top
        if (room.C.Y < need)
        {
            float h2 = interiorTop - need;
            if (h2 < IceMinHeight) { room.Skip = tMax > interiorTop ? "the iceberg sits on the sea floor" : $"the sea floor is too close ({interiorTop - tMax:0.0} m under the ice)"; return room; }
            room.Note = $"height lowered to {h2:0.0} m (sea floor)"; room.H = h2; room.C = new Vector3(wc.X, interiorTop - h2, wc.Z);
        }
        room.FloorTop = room.C.Y;
        if (ceilHi - ceil > 0.6f) room.Note = (room.Note == null ? "" : room.Note + "; ") + $"underside uneven by {ceilHi - ceil:0.0} m";
        IcePieces(room, s);
        return room;
    }

    // the room's prefabs (room-local x along Ax, z along Az, y up from the floor top)
    void IcePieces(IceRoom r, IceSettings s)
    {
        float W = r.W, L = r.L, H = r.H, T = s.Wall;
        float top = r.CeilTop + 0.25f - r.FloorTop;   // walls / ceiling reach 0.25 m into the ice
        float inTop = s.Ceiling ? top - T : top;
        float bottom = s.Floor ? -T : -0.5f;
        float psi = Mathf.Atan2(r.Ax.Z, r.Ax.X);
        var uq = new GQuat(0, Mathf.Sin(psi * 0.5f), 0, Mathf.Cos(psi * 0.5f));
        void Box(string path, float x0, float x1, float y0, float y1, float z0, float z1)
        {
            if (x1 - x0 < 0.05f || y1 - y0 < 0.05f || z1 - z0 < 0.05f) return;
            var p = r.Corner((x0 + x1) * 0.5f, (y0 + y1) * 0.5f, (z0 + z1) * 0.5f);
            r.Items.Add(new DgItem { Path = path, Pos = new Vector3(p.X, p.Y, -p.Z), URot = uq, Scale = new Vector3(x1 - x0, y1 - y0, z1 - z0) });
        }
        // floor with the entrance hole near the -z wall
        float hs = Mathf.Min(s.Hole, Mathf.Min(W, L) - 1f);
        bool hole = s.Entrance && hs >= 1.5f;
        float hx0 = -hs * 0.5f, hx1 = hs * 0.5f, hz0 = -L * 0.5f + 1f, hz1 = hz0 + hs;
        void Slab(string path, float y0, float y1)
        {
            if (!hole) { Box(path, -W * 0.5f, W * 0.5f, y0, y1, -L * 0.5f, L * 0.5f); return; }
            Box(path, -W * 0.5f, W * 0.5f, y0, y1, hz1, L * 0.5f);
            Box(path, -W * 0.5f, W * 0.5f, y0, y1, -L * 0.5f, hz0);
            Box(path, -W * 0.5f, hx0, y0, y1, hz0, hz1);
            Box(path, hx1, W * 0.5f, y0, y1, hz0, hz1);
        }
        if (s.Floor) Slab(IcePathCube, -T, 0f);
        Slab(IcePathFloor, -0.3f, 0f);
        // walls (long sides run the full length incl. the corners)
        Box(IcePathCube, -W * 0.5f - T, -W * 0.5f, bottom, top, -L * 0.5f - T, L * 0.5f + T);
        Box(IcePathCube, W * 0.5f, W * 0.5f + T, bottom, top, -L * 0.5f - T, L * 0.5f + T);
        Box(IcePathCube, -W * 0.5f, W * 0.5f, bottom, top, -L * 0.5f - T, -L * 0.5f);
        Box(IcePathCube, -W * 0.5f, W * 0.5f, bottom, top, L * 0.5f, L * 0.5f + T);
        if (s.Ceiling) Box(IcePathCube, -W * 0.5f - T, W * 0.5f + T, inTop, top, -L * 0.5f - T, L * 0.5f + T);
        // dry air inside (reaches 0.5 m under the floor top so the game's in-water test 0.1 m under a foundation says dry)
        Box(IcePathWater, -W * 0.5f, W * 0.5f, -0.5f, inTop + 0.25f, -L * 0.5f, L * 0.5f);
    }

    // a room is already there: a water trigger inside the footprint, between the floor and the ice
    bool IceHasRoom(IceRoom r, List<IceRoom> planned)
    {
        float hw = r.W * 0.5f + r.Wall, hl = r.L * 0.5f + r.Wall;
        bool Inside(Vector3 p) { var d = p - r.C; return Mathf.Abs(d.Dot(r.Ax)) <= hw && Mathf.Abs(d.Dot(r.Az)) <= hl && p.Y >= r.FloorTop - 8f && p.Y <= r.CeilTop + 1f; }
        foreach (var ins in instances)
            if (InstAlive(ins) && InstPath(ins) == IcePathWater && Inside(ins.Node.GlobalPosition)) return true;
        foreach (var o in planned)
            if (o.Skip == null && (o.C - r.C).Length() < new Vector2(hw, hl).Length() + new Vector2(o.W * 0.5f + o.Wall, o.L * 0.5f + o.Wall).Length() && Mathf.Abs(o.FloorTop - r.FloorTop) < 15f) return true;
        return false;
    }

    List<Inst> IceSources(IceSettings s)
    {
        var src = s.SelectedOnly ? _selection.ToList() : instances.ToList();
        return src.Where(i => InstAlive(i) && IceIsIcebergPath(InstPath(i))).ToList();
    }

    List<IceRoom> IcePlan(IceSettings s, List<Inst> src = null)
    {
        var rooms = new List<IceRoom>();
        foreach (var ins in src ?? IceSources(s))
            foreach (var mi in IceBodies(ins))
            {
                var r = IcePlanRoom(ins, mi, s);
                if (r.Skip == null && IceHasRoom(r, rooms)) { r.Skip = "already has a room"; r.Items.Clear(); }
                rooms.Add(r);
            }
        return rooms;
    }

    List<Inst> IceLastBuilt = new();

    async Task<string> IceBuild(IceSettings s, bool ui, List<Inst> src = null, int max = 0, float spacing = 0f)
    {
        if (world == null || bundles == null) return "no map";
        foreach (var p in new[] { IcePathCube, IcePathWater, IcePathFloor }) if (ResolveDataGo(p) == null) return "the ice cube or trigger prefabs were not found in the game files";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rooms = IcePlan(s, src);
        var todo = rooms.Where(r => r.Skip == null).ToList();
        if (spacing > 0f)
        {   // gen58: icebergs come in clusters, so the rooms stood side by side: the largest first, none within spacing of another
            var keep = new List<IceRoom>(); int near = 0;
            foreach (var r in todo.OrderByDescending(r => r.W * r.L))
            {
                if (keep.Any(k => new Vector2(k.C.X - r.C.X, k.C.Z - r.C.Z).Length() < spacing)) { near++; continue; }
                keep.Add(r);
            }
            if (near > 0) GD.Print($"[iceberg] {near} iceberg(s) left without a room: within {spacing:0} m of a bigger room");
            todo = keep;
        }
        if (max > 0 && todo.Count > max) todo = todo.OrderByDescending(r => r.W * r.L).Take(max).ToList();
        if (rooms.Count == 0) return "no icebergs" + (s.SelectedOnly ? " selected" : " on the map");
        string skipped = string.Join(", ", rooms.Where(r => r.Skip != null).GroupBy(r => r.Skip).Select(gr => $"{gr.Count()} {gr.Key}"));
        if (todo.Count == 0) return $"no room built: {skipped}";
        var items = todo.SelectMany(r => r.Items).ToList();
        var ops = new List<IUndoable>(); var made = new List<Inst>();
        Busy b = ui ? BusyBegin($"Building {todo.Count} ice room(s) ({items.Count} prefabs)", true) : null;
        try
        {
            if (!await DgPlaceItems(items, 0, b, ui, ops, made)) return "cancelled — nothing placed";
            if (s.Group && made.Count == items.Count)
            {
                int k = 0;
                foreach (var r in todo)
                {
                    int gid = ++_groupCounter;
                    for (int n = 0; n < r.Items.Count; n++) made[k++].GroupId = gid;
                    _customGroupNames[gid] = "ice room";
                }
            }
            RebuildWaterCullVolumes(); BuildWaterMesh();
            if (ops.Count > 0) Push(new CompositeOp($"ice rooms ({made.Count} prefabs)", ops));
            IceLastBuilt = made;
        }
        finally { if (ui) { PerfWarmDone(); BusyEnd(b); } }
        string notes = string.Join("; ", todo.Where(r => r.Note != null).Select(r => r.Note).Distinct().Take(3));
        string res = $"placed {made.Count} prefabs: {todo.Count} ice room(s) ({string.Join(", ", todo.Take(6).Select(r => $"{r.W:0.#}×{r.L:0.#}×{r.H:0.#} m"))}{(todo.Count > 6 ? ", …" : "")})"
                     + (skipped.Length > 0 ? $"; skipped {skipped}" : "") + (notes.Length > 0 ? "; " + notes : "") + $" in {sw.ElapsedMilliseconds} ms";
        GD.Print("[iceberg] " + res);
        return res;
    }
}
