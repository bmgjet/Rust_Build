using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// AI Zones (Tools ▸ Entities ▸ AI Zones…): the server extension's "AIZone" entity records (its 2.0.10), drawn and edited
// here. A zone is a box with the places scientists may walk to (move points) and hide at (cover points, each facing what
// it hides behind). A scientist standing in a zone uses its points, and the zone puts its scientists to sleep while no
// player is within its wake distance. Without a zone of the map, the extension makes one itself round every scientist
// spawner (40 m, points worked out on the server): a zone drawn here replaces that one for the spawners in it.
//   record   Type "AIZone", UniqueId, NameOverride, Position / Rotation (Unity space, euler), Size (the box), SleepWhenEmpty,
//            WakeDistance, SleepDelay, LinkedOnly (only spawners that name it use it), MovePoints [{Position, Radius,
//            WaitTime}], CoverPoints [{Position, Rotation, CoverDot}]; at most 4000 points are used.
//            Data.RustBuildZone.LinkInside: NPC spawn points inside the box are saved with "AIZone" = this zone's id.
// Zones live in the map's prefab / entity data block (created on save when a map without one has zones). Opening a map: every
// AIZone record that is not an NPC patrol's own (NpcPatrolsExtension.cs) becomes a zone here, other editors' ones included; a
// zone nobody changed is written back exactly as it was read. Generate Points samples the box from above: flat, dry
// surfaces (terrain and the tops of prefabs) become move points, places next to something at least a metre high become
// cover points. Floors under a roof are not found: add those points by hand (Add Move / Add Cover, then click).
// Not synced in co-op (each side keeps its own zones; the host's are saved).
public partial class Main
{
    sealed class AzPoint
    {
        public Vector3 P; public float R = 1f, Wait, Yaw, Dot = 0.5f; public float TiltX, TiltZ;
        public AzPoint Clone() => (AzPoint)MemberwiseClone();
    }
    sealed class AzZone
    {
        public uint Id; public string Name = ""; public Vector3 Pos, Size = new(60, 30, 60); public float Yaw, TiltX, TiltZ;
        public bool Sleep = true, LinkedOnly, Link = true; public float Wake = 100f, Delay = 30f;
        public List<AzPoint> Moves = new(), Covers = new();
        public JsonObject Src; public string SrcSig;
        public AzZone Clone() { var z = (AzZone)MemberwiseClone(); z.Moves = Moves.Select(p => p.Clone()).ToList(); z.Covers = Covers.Select(p => p.Clone()).ToList(); return z; }
        public string Sig()
        {
            var h = new HashCode();
            h.Add(Name); h.Add(Pos); h.Add(Size); h.Add(Yaw); h.Add(Sleep); h.Add(LinkedOnly); h.Add(Link); h.Add(Wake); h.Add(Delay); h.Add(Moves.Count); h.Add(Covers.Count);
            foreach (var p in Moves) { h.Add(p.P); h.Add(p.R); h.Add(p.Wait); }
            foreach (var p in Covers) { h.Add(p.P); h.Add(p.Yaw); h.Add(p.Dot); }
            return h.ToHashCode().ToString();
        }
    }
    const int AzMaxPoints = 4000;
    readonly List<AzZone> _az = new(); readonly HashSet<uint> _azOwned = new();
    int _azSel = -1, _azTool; bool _azVizDirty = true, _azUiDirty = true, _azUiSync;
    PanelContainer _azWin; ItemList _azList; Label _azInfo; Node3D _azRoot; CheckBox _azShow;
    LineEdit _azName; SpinBox[] _azNum = new SpinBox[10]; CheckBox _azSleep, _azLinked, _azLink; SpinBox _azSpacing; Button[] _azToolBtn = new Button[4];
    public string AzLast = "";

    AzZone AzSelZone => _azSel >= 0 && _azSel < _az.Count ? _az[_azSel] : null;
    void AzMapReset() { _az.Clear(); _azOwned.Clear(); _azSel = -1; _azTool = 0; _azVizDirty = _azUiDirty = true; }
    void AzChanged() { _azVizDirty = _azUiDirty = true; _azSel = Math.Clamp(_azSel, _az.Count > 0 ? 0 : -1, _az.Count - 1); }
    void AzPush(string label, List<AzZone> before) => Push(new EntityOp<AzZone>(label, _az, before, _az.Select(z => z.Clone()).ToList(), AzChanged));
    List<AzZone> AzSnap() => _az.Select(z => z.Clone()).ToList();

    // ---------------------------------------------------------------- load (LoadMapExt, after NpxLoadBlock)
    void AzLoadBlock()
    {
        _az.Clear(); _azOwned.Clear(); _azSel = -1; _azVizDirty = _azUiDirty = true;
        if (_pd?.Plain == null) return;
        foreach (var e in _pdEnts.Where(e => PdStr(e, "Type") == "AIZone").ToList())
        {
            uint id = (uint)PdNum(PdProp(e, "UniqueId"));
            if (id == 0 || _azOwned.Contains(id)) continue;
            var z = new AzZone { Id = id, Name = PdStr(e, "NameOverride") ?? "", Src = (JsonObject)e.DeepClone() };
            var p = PdVec(PdProp(e, "Position")); var r = PdProp(e, "Rotation") is JsonObject ? PdVec(PdProp(e, "Rotation")) : Vector3.Zero;
            z.Pos = new Vector3(p.X, p.Y, -p.Z); z.Yaw = Mathf.Wrap(-r.Y, -180f, 180f); z.TiltX = r.X; z.TiltZ = r.Z;
            if (PdProp(e, "Size") is JsonObject) { var s = PdVec(PdProp(e, "Size")); z.Size = new Vector3(Math.Max(1f, Math.Abs(s.X)), Math.Max(1f, Math.Abs(s.Y)), Math.Max(1f, Math.Abs(s.Z))); }
            z.Sleep = PdProp(e, "SleepWhenEmpty") == null || ExtensionDataRecoverBool(e, "SleepWhenEmpty");
            z.Wake = (float)PdNum(PdProp(e, "WakeDistance"), 100); z.Delay = (float)PdNum(PdProp(e, "SleepDelay"), 30);
            z.LinkedOnly = ExtensionDataRecoverBool(e, "LinkedOnly");
            z.Link = PdProp(e, "Data") is JsonObject d && PdProp(d, "RustBuildZone") is JsonObject rb && ExtensionDataRecoverBool(rb, "LinkInside");
            foreach (var n in PdProp(e, "MovePoints") as JsonArray ?? new JsonArray())
                if (n is JsonObject m) { var q = PdVec(PdProp(m, "Position")); z.Moves.Add(new AzPoint { P = new Vector3(q.X, q.Y, -q.Z), R = (float)PdNum(PdProp(m, "Radius"), 1), Wait = (float)PdNum(PdProp(m, "WaitTime")) }); }
            foreach (var n in PdProp(e, "CoverPoints") as JsonArray ?? new JsonArray())
                if (n is JsonObject m)
                {
                    var q = PdVec(PdProp(m, "Position")); var cr = PdProp(m, "Rotation") is JsonObject ? PdVec(PdProp(m, "Rotation")) : Vector3.Zero;
                    z.Covers.Add(new AzPoint { P = new Vector3(q.X, q.Y, -q.Z), Yaw = Mathf.Wrap(-cr.Y, -180f, 180f), TiltX = cr.X, TiltZ = cr.Z, Dot = (float)PdNum(PdProp(m, "CoverDot"), 0.5) });
                }
            z.SrcSig = z.Sig();
            _az.Add(z); _azOwned.Add(id);
        }
        if (_azOwned.Count > 0) { _pdEnts.RemoveAll(e => _azOwned.Contains((uint)PdNum(PdProp(e, "UniqueId")))); _pdOverlayDirty = true; }
        if (_az.Count > 0) _azSel = 0;
        if (_az.Count > 0) GD.Print($"[aizone] {_az.Count} AI zone(s) of the entity data ({_az.Sum(z => z.Moves.Count)} move points, {_az.Sum(z => z.Covers.Count)} cover points)");
    }

    // ---------------------------------------------------------------- save (PdWriteBlob)
    void AzBeforeWrite()
    {
        if (_pd != null || _pdCreate || _az.Count == 0) return;
        _pdCreate = true;
        foreach (var c in _customTopo) if (c?.name != null) _pdTopoPlain.Add(c.name);   // custom topology stays where it is
        GD.Print("[aizone] the map gets a prefab / entity data block for its AI zones");
    }

    void AzWrite(List<ProtectedEntry> plain)
    {
        if (_az.Count == 0 && _azOwned.Count == 0) return;
        byte[] entsOld = plain.LastOrDefault(e => e.name == ProtectedData.Entities)?.data;
        JsonArray ents; bool wrapped = false;
        try { ents = entsOld != null ? PdJsonArray(entsOld, out wrapped) ?? new JsonArray() : new JsonArray(); }
        catch (Exception ex) { GD.PrintErr($"[aizone] entity list unreadable ({ex.Message}): AI zones not saved"); return; }
        void Drop(JsonArray a)
        {
            for (int i = a.Count - 1; i >= 0; i--)
            {
                if (a[i] is not JsonObject o) continue;
                if (_azOwned.Contains((uint)PdNum(PdProp(o, "UniqueId")))) { a.RemoveAt(i); continue; }
                if (PdProp(o, "Children") is JsonArray ch) Drop(ch);
            }
        }
        Drop(ents);
        var used = new HashSet<uint>(); NpxCollectIds(ents, used);
        foreach (uint id in _npxOwned) used.Add(id);
        uint nextId = Math.Max(2000u, used.Count == 0 ? 0u : used.Max() + 1u);
        var taken = new HashSet<uint>();
        foreach (var z in _az)
        {
            if (z.Id == 0 || used.Contains(z.Id) || !taken.Add(z.Id)) { while (used.Contains(nextId) || taken.Contains(nextId)) nextId++; z.Id = nextId; taken.Add(nextId); z.Src = null; }
            ents.Add(AzRecord(z)); _azOwned.Add(z.Id);
        }
        string json = ents.ToJsonString(PdJsonOpts);
        if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
        PdSetBlock(plain, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));
        GD.Print($"[aizone] wrote {_az.Count} AI zone(s)");
    }

    JsonObject AzRecord(AzZone z)
    {
        if (z.Src != null && z.SrcSig == z.Sig()) { var same = (JsonObject)z.Src.DeepClone(); PdSetProp(same, "UniqueId", JsonValue.Create(z.Id)); return same; }
        var o = z.Src != null ? (JsonObject)z.Src.DeepClone() : new JsonObject { ["Type"] = "AIZone" };
        float Y(float yaw) => ((-yaw % 360f) + 360f) % 360f;
        PdSetProp(o, "Type", JsonValue.Create("AIZone")); PdSetProp(o, "UniqueId", JsonValue.Create(z.Id));
        if (!string.IsNullOrEmpty(z.Name) || PdProp(o, "NameOverride") != null) PdSetProp(o, "NameOverride", JsonValue.Create(z.Name ?? ""));
        PdSetProp(o, "Position", NpxVec(z.Pos.X, z.Pos.Y, -z.Pos.Z)); PdSetProp(o, "Rotation", NpxVec(z.TiltX, Y(z.Yaw), z.TiltZ)); PdSetProp(o, "Scale", NpxVec(1, 1, 1));
        PdSetProp(o, "Size", NpxVec(z.Size.X, z.Size.Y, z.Size.Z));
        PdSetProp(o, "SleepWhenEmpty", JsonValue.Create(z.Sleep)); PdSetProp(o, "WakeDistance", JsonValue.Create(z.Wake)); PdSetProp(o, "SleepDelay", JsonValue.Create(z.Delay));
        PdSetProp(o, "LinkedOnly", JsonValue.Create(z.LinkedOnly));
        var mv = new JsonArray(); foreach (var p in z.Moves) mv.Add(new JsonObject { ["Position"] = NpxVec(p.P.X, p.P.Y, -p.P.Z), ["Radius"] = p.R, ["WaitTime"] = p.Wait });
        var cv = new JsonArray(); foreach (var p in z.Covers) cv.Add(new JsonObject { ["Position"] = NpxVec(p.P.X, p.P.Y, -p.P.Z), ["Rotation"] = NpxVec(p.TiltX, Y(p.Yaw), p.TiltZ), ["CoverDot"] = p.Dot });
        PdSetProp(o, "MovePoints", mv); PdSetProp(o, "CoverPoints", cv);
        if (PdProp(o, "Data") is not JsonObject data) { data = new JsonObject(); PdSetProp(o, "Data", data); }
        PdSetProp(data, "RustBuildZone", new JsonObject { ["LinkInside"] = z.Link });
        return o;
    }

    // is the point (Godot space) inside the zone's box
    static bool AzInside(AzZone z, Vector3 g)
    {
        var d = g - z.Pos; float a = Mathf.DegToRad(z.Yaw), cs = Mathf.Cos(a), sn = Mathf.Sin(a);
        float lx = d.X * cs - d.Z * sn, lz = d.X * sn + d.Z * cs;
        return Mathf.Abs(lx) <= z.Size.X * 0.5f && Mathf.Abs(d.Y) <= z.Size.Y * 0.5f && Mathf.Abs(lz) <= z.Size.Z * 0.5f;
    }
    // ExtensionDataFill: the zone an NPC spawn point (Unity position) is saved with (0 = none: the extension decides)
    uint AzZoneFor(VectorData unity)
    {
        var g = new Vector3(unity.x, unity.y, -unity.z);
        foreach (var z in _az) if (z.Link && z.Id != 0 && AzInside(z, g)) return z.Id;
        return 0;
    }

    // ---------------------------------------------------------------- editing
    string AzAdd(Vector3 at, Vector3 size)
    {
        if (_world == null) return "fail: no map";
        var before = AzSnap();
        int n = 1; while (_az.Any(z => z.Name == "AI zone " + n)) n++;
        _az.Add(new AzZone { Name = "AI zone " + n, Pos = at, Size = size });
        _azSel = _az.Count - 1;
        AzPush("add AI zone", before); AzChanged();
        return "ok " + _az[^1].Name;
    }
    void AzDelete() { if (AzSelZone == null) return; var before = AzSnap(); _az.RemoveAt(_azSel); AzPush("delete AI zone", before); AzChanged(); }
    void AzDuplicate()
    {
        var z = AzSelZone; if (z == null) return;
        var before = AzSnap(); var c = z.Clone();
        c.Id = 0; c.Src = null; c.SrcSig = null; c.Name = z.Name + " copy"; var off = new Vector3(z.Size.X + 5f, 0, 0).Rotated(Vector3.Up, Mathf.DegToRad(z.Yaw));
        c.Pos += off; foreach (var p in c.Moves) p.P += off; foreach (var p in c.Covers) p.P += off;
        _az.Add(c); _azSel = _az.Count - 1;
        AzPush("duplicate AI zone", before); AzChanged();
    }
    // the ground point at the middle of the view (or under the camera)
    Vector3 AzViewPoint()
    {
        if (_cam == null) return Vector3.Zero;
        var vs = GetViewport().GetVisibleRect().Size;
        if (RayTerrain(_cam.ProjectRayOrigin(vs * 0.5f), _cam.ProjectRayNormal(vs * 0.5f), out var hit)) return hit;
        var c = _cam.GlobalPosition; return new Vector3(c.X, HeightAt(c.X, c.Z), c.Z);
    }

    // First solid surface below (x, top, z) down to bottom: terrain or a prefab's top. flat = a place to stand.
    bool AzFloor(float x, float z, float top, float bottom, out Vector3 hit, out bool flat)
    {
        flat = false;
        if (!BpRaySolid(new Vector3(x, top, z), Vector3.Down, top - bottom, out _, out hit, out _, out _, out _, -1)) return false;
        float y = hit.Y; int ok = 0;
        foreach (var (dx, dz) in new[] { (0.5f, 0f), (-0.5f, 0f), (0f, 0.5f), (0f, -0.5f) })
            if (BpRaySolid(new Vector3(x + dx, y + 1.2f, z + dz), Vector3.Down, 2.4f, out _, out var h2, out _, out _, out _, -1) && Mathf.Abs(h2.Y - y) <= 0.35f) ok++;
        float w = WaterSurfaceAt(x, z, out bool over);
        flat = ok == 4 && !(over && w > y + 0.3f);
        return true;
    }
    // Nearest thing at least a metre high within reach of a standing place: the way a cover point there faces (yaw, degrees)
    bool AzCoverAt(Vector3 floor, float reach, out float yaw, out float dist)
    {
        yaw = 0; dist = float.MaxValue;
        for (int k = 0; k < 8; k++)
        {
            float a = k * Mathf.Pi / 4f; var d = new Vector3(Mathf.Sin(a), 0, Mathf.Cos(a));
            if (!BpRaySolid(floor + Vector3.Up * 1.0f, d, reach, out float t1, out _, out _, out _, out _, -1) || !BpRaySolid(floor + Vector3.Up * 0.5f, d, reach + 0.5f, out _, out _, out _, out _, out _, -1)) continue;
            if (t1 < dist) { dist = t1; yaw = Mathf.RadToDeg(Mathf.Atan2(d.X, d.Z)); }
        }
        return dist < float.MaxValue;
    }

    // Generate Points: move points on a grid of `spacing` metres, cover points next to obstacles on a grid half as wide.
    string AzGenerate(float spacing)
    {
        var z = AzSelZone; if (z == null) return "fail: no zone selected";
        spacing = Mathf.Clamp(spacing, 2f, 32f);
        var before = AzSnap();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        float a = Mathf.DegToRad(z.Yaw), cs = Mathf.Cos(a), sn = Mathf.Sin(a), top = z.Pos.Y + z.Size.Y * 0.5f, bottom = z.Pos.Y - z.Size.Y * 0.5f;
        Vector3 World(float lx, float lz) => new(z.Pos.X + lx * cs + lz * sn, 0, z.Pos.Z - lx * sn + lz * cs);
        var moves = new List<AzPoint>(); var covers = new List<AzPoint>();
        float step = Math.Max(2f, spacing * 0.5f);
        int nx = Math.Max(1, (int)(z.Size.X / step)), nz = Math.Max(1, (int)(z.Size.Z / step));
        if ((long)nx * nz > 40000) { step = Mathf.Sqrt(z.Size.X * z.Size.Z / 40000f); nx = Math.Max(1, (int)(z.Size.X / step)); nz = Math.Max(1, (int)(z.Size.Z / step)); }
        int every = Math.Max(1, Mathf.RoundToInt(spacing / step));
        for (int i = 0; i <= nx; i++)
            for (int j = 0; j <= nz; j++)
            {
                var w = World(-z.Size.X * 0.5f + i * z.Size.X / nx, -z.Size.Z * 0.5f + j * z.Size.Z / nz);
                if (!AzFloor(w.X, w.Z, top, bottom, out var hit, out bool flat) || !flat) continue;
                bool hasCover = AzCoverAt(hit, 3f, out float yaw, out float dist);
                if (hasCover && dist < 0.45f) continue;   // inside or against a wall: no place to stand
                if (hasCover && dist <= 1.6f && moves.Count + covers.Count < AzMaxPoints && !covers.Any(c => c.P.DistanceSquaredTo(hit) < 2.25f && Mathf.Abs(Mathf.AngleDifference(Mathf.DegToRad(c.Yaw), Mathf.DegToRad(yaw))) < 1.2f))
                    covers.Add(new AzPoint { P = hit + Vector3.Up * 0.1f, Yaw = yaw });
                if (i % every == 0 && j % every == 0 && moves.Count + covers.Count < AzMaxPoints) moves.Add(new AzPoint { P = hit + Vector3.Up * 0.1f });
            }
        z.Moves = moves; z.Covers = covers;
        AzPush("generate AI zone points", before); AzChanged();
        return AzLast = $"ok {moves.Count} move points, {covers.Count} cover points in {sw.ElapsedMilliseconds} ms";
    }

    // Select-mode click while a point tool is on (Main.cs, before the path / prefab picks).
    bool AzClickFirst(Vector2 mouse)
    {
        if (_azWin?.Visible != true || _azTool == 0 || _cam == null || AzSelZone == null) return false;
        var z = AzSelZone; var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (_azTool == 3)
        {
            // the point nearest the cursor on screen (within 14 px)
            float best = 14f; int bi = -1; bool cover = false;
            void Scan(List<AzPoint> l, bool cv) { for (int i = 0; i < l.Count; i++) { if (_cam.IsPositionBehind(l[i].P)) continue; float px = _cam.UnprojectPosition(l[i].P).DistanceTo(mouse); if (px < best) { best = px; bi = i; cover = cv; } } }
            Scan(z.Moves, false); Scan(z.Covers, true);
            if (bi < 0) return true;
            var before = AzSnap();
            (cover ? z.Covers : z.Moves).RemoveAt(bi);
            AzPush("remove AI zone point", before); AzChanged();
            return true;
        }
        if (!BpRaySolid(o, d, 4000f, out _, out var hit, out _, out _, out _, -1)) return true;
        if (z.Moves.Count + z.Covers.Count >= AzMaxPoints) { Notify($"A zone uses {AzMaxPoints} points at most.", LogWarn); return true; }
        var b4 = AzSnap();
        if (_azTool == 1) z.Moves.Add(new AzPoint { P = hit + Vector3.Up * 0.1f });
        else
        {
            float yaw = AzCoverAt(hit, 3f, out float y2, out _) ? y2 : Mathf.RadToDeg(Mathf.Atan2(d.X, d.Z));   // nothing near: the way you look
            z.Covers.Add(new AzPoint { P = hit + Vector3.Up * 0.1f, Yaw = yaw });
        }
        if (!AzInside(z, hit)) Notify("That point is outside the zone's box: scientists only use points inside it.", LogWarn);
        AzPush("add AI zone point", b4); AzChanged();
        return true;
    }

    // ---------------------------------------------------------------- view: boxes and points
    void AzBuildViz()
    {
        _azVizDirty = false;
        if (_azRoot != null && IsInstanceValid(_azRoot)) _azRoot.QueueFree();
        _azRoot = null;
        bool show = world != null && _az.Count > 0 && (_azWin?.Visible == true || _azShow?.ButtonPressed == true);
        if (!show) return;
        _azRoot = new Node3D { Name = "AiZones" };
        world.AddChild(_azRoot);
        StandardMaterial3D Mat(Color c) => new() { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, AlbedoColor = c, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, NoDepthTest = false };
        var lines = new ImmediateMesh(); bool any = false;
        var sphere = new SphereMesh { Radius = 0.22f, Height = 0.44f, RadialSegments = 8, Rings = 4 };
        var box = new BoxMesh { Size = new Vector3(0.35f, 0.9f, 0.35f) };
        lines.SurfaceBegin(Mesh.PrimitiveType.Lines);
        for (int zi = 0; zi < _az.Count; zi++)
        {
            var z = _az[zi]; bool sel = zi == _azSel;
            var col = sel ? new Color(0.35f, 1f, 0.55f) : z.LinkedOnly ? new Color(0.7f, 0.6f, 1f, 0.7f) : new Color(0.3f, 0.75f, 1f, 0.7f);
            var basis = new Basis(Vector3.Up, Mathf.DegToRad(z.Yaw)); var h = z.Size * 0.5f;
            Vector3 C(int k) => z.Pos + basis * new Vector3((k & 1) != 0 ? h.X : -h.X, (k & 2) != 0 ? h.Y : -h.Y, (k & 4) != 0 ? h.Z : -h.Z);
            foreach (var (p, q) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) })
            { lines.SurfaceSetColor(col); lines.SurfaceAddVertex(C(p)); lines.SurfaceSetColor(col); lines.SurfaceAddVertex(C(q)); any = true; }
            foreach (var cp in z.Covers)
            {
                var f = new Vector3(Mathf.Sin(Mathf.DegToRad(cp.Yaw)), 0, Mathf.Cos(Mathf.DegToRad(cp.Yaw)));
                var cc = new Color(1f, 0.6f, 0.2f);
                lines.SurfaceSetColor(cc); lines.SurfaceAddVertex(cp.P + Vector3.Up * 0.8f); lines.SurfaceSetColor(cc); lines.SurfaceAddVertex(cp.P + Vector3.Up * 0.8f + f * 1.2f);
            }
            void Points(List<AzPoint> l, Mesh mesh, Color c, float lift)
            {
                if (l.Count == 0) return;
                var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = mesh, InstanceCount = l.Count };
                for (int i = 0; i < l.Count; i++) mm.SetInstanceTransform(i, new Transform3D(Basis.Identity, l[i].P + Vector3.Up * lift));
                var mi = new MultiMeshInstance3D { Multimesh = mm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = sel ? c : c.Darkened(0.35f) } };
                _azRoot.AddChild(mi);
            }
            Points(z.Moves, sphere, new Color(0.35f, 1f, 0.45f), 0.2f);
            Points(z.Covers, box, new Color(1f, 0.6f, 0.2f), 0.45f);
        }
        if (any)
        {
            lines.SurfaceEnd();
            _azRoot.AddChild(new MeshInstance3D { Mesh = lines, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = Mat(Colors.White) });
        }
    }

    // ---------------------------------------------------------------- window
    public void ToggleAiZones()
    {
        if (_azWin == null) AzBuildWindow();
        _azWin.Visible = !_azWin.Visible;
        if (_azWin.Visible) { _azWin.MoveToFront(); if (_azSel < 0 && _az.Count > 0) _azSel = 0; }
        else AzSetTool(0);
        _azVizDirty = _azUiDirty = true;
    }

    void AzSetTool(int t)
    {
        _azTool = _azTool == t ? 0 : t;
        for (int i = 1; i < 4; i++) if (_azToolBtn[i] != null) _azToolBtn[i].ButtonPressed = _azTool == i;
        if (_status != null && _azTool != 0) _status.Text = _azTool == 1 ? "AI zone: click where scientists may walk" : _azTool == 2 ? "AI zone: click where scientists may take cover" : "AI zone: click a point to remove it";
    }

    void AzBuildWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _azWin = new PanelContainer { Name = "AiZonesWin", Position = new Vector2(70, 90), Visible = false };
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 5);
        vb.AddChild(new Label { Text = "Zones: where scientists walk, hide and sleep (server extension 2.0.10 or newer)" });
        _azList = new ItemList { CustomMinimumSize = new Vector2(0, 110), FocusMode = Control.FocusModeEnum.None, TooltipText = "Click a zone to edit it" };
        _azList.ItemSelected += ix => { if (_azUiSync) return; _azSel = (int)ix; _azVizDirty = _azUiDirty = true; };
        vb.AddChild(_azList);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 4);
        Button B(Container to, string t, string tip, Action act, bool toggle = false) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, ToggleMode = toggle }; b.Pressed += act; to.AddChild(b); return b; }
        B(row, "New Zone", "Add a 60 × 30 × 60 m zone at the middle of the view", () => { var r = AzAdd(AzViewPoint() + Vector3.Up * 5f, new Vector3(60, 30, 60)); if (r.StartsWith("fail")) Notify("Open a map first.", LogWarn); });
        B(row, "Duplicate", "A copy of the selected zone next to it, with its points", AzDuplicate);
        B(row, "Delete", "Delete the selected zone", AzDelete);
        B(row, "Go To", "Fly to the selected zone", () => { if (AzSelZone is AzZone z) FocusEntity(z.Pos, Math.Max(z.Size.X, z.Size.Z)); });
        B(row, "Move Here", "Move the selected zone (and its points) to the middle of the view", () =>
        {
            if (AzSelZone is not AzZone z) return;
            var before = AzSnap(); var to = AzViewPoint() + Vector3.Up * 5f; var d = to - z.Pos;
            z.Pos = to; foreach (var p in z.Moves) p.P += d; foreach (var p in z.Covers) p.P += d;
            AzPush("move AI zone", before); AzChanged();
        });
        vb.AddChild(row);

        var grid = new GridContainer { Columns = 2 }; grid.AddThemeConstantOverride("h_separation", 8);
        void Row(string t, Control c, string tip) { grid.AddChild(new Label { Text = t, TooltipText = tip, MouseFilter = Control.MouseFilterEnum.Pass }); c.TooltipText = tip; grid.AddChild(c); }
        _azName = new LineEdit { CustomMinimumSize = new Vector2(220, 0) };
        void NameCommit() { if (_azUiSync || AzSelZone is not AzZone z || z.Name == _azName.Text) return; var before = AzSnap(); z.Name = _azName.Text; AzPush("rename AI zone", before); AzChanged(); }
        _azName.TextSubmitted += _ => NameCommit(); _azName.FocusExited += NameCommit;
        Row("Name", _azName, "A name for the list (saved with the zone)");
        SpinBox Num(int k, double min, double max, double step, string suffix)
        {
            var s = new SpinBox { MinValue = min, MaxValue = max, Step = step, Suffix = suffix, CustomMinimumSize = new Vector2(96, 0) };
            s.ValueChanged += v =>
            {
                if (_azUiSync || AzSelZone is not AzZone z) return;
                var before = AzSnap(); float f = (float)v; Vector3 moved = Vector3.Zero;
                switch (k)
                {
                    case 0: moved = new Vector3(f - z.Pos.X, 0, 0); break; case 1: moved = new Vector3(0, f - z.Pos.Y, 0); break; case 2: moved = new Vector3(0, 0, -f - z.Pos.Z); break;   // Z shown as in the game
                    case 3: z.Size.X = f; break; case 4: z.Size.Y = f; break; case 5: z.Size.Z = f; break;
                    case 6: z.Yaw = -f; break; case 7: z.Wake = f; break; case 8: z.Delay = f; break;
                }
                if (moved != Vector3.Zero) { z.Pos += moved; foreach (var p in z.Moves) p.P += moved; foreach (var p in z.Covers) p.P += moved; }
                AzPush("edit AI zone", before); _azVizDirty = true; _azUiDirty = true;
            };
            return _azNum[k] = s;
        }
        HBoxContainer Three(int k0, double min, double max, double step, string suffix) { var h = new HBoxContainer(); for (int k = k0; k < k0 + 3; k++) h.AddChild(Num(k, min, max, step, suffix)); return h; }
        Row("Position (x, y, z)", Three(0, -20000, 20000, 0.5, ""), "The middle of the box, in the game's coordinates. The points move with it");
        Row("Size (x, y, z)", Three(3, 1, 4000, 1, " m"), "The box: scientists standing inside use this zone's points. 60 × 30 × 60 m is the extension's default");
        Row("Turn", Num(6, -360, 360, 1, "°"), "Turns the box about its middle (the points stay where they are)");
        _azSleep = new CheckBox { Text = "Scientists sleep while no player is near" };
        _azSleep.Toggled += on => { if (_azUiSync || AzSelZone is not AzZone z) return; var before = AzSnap(); z.Sleep = on; AzPush("edit AI zone", before); _azUiDirty = true; };
        Row("Sleep", _azSleep, "On: the zone's scientists are paused while no player is within the wake distance of the box, which saves server time. Off: they are always awake");
        Row("Wake distance", Num(7, 0, 2000, 5, " m"), "How far outside the box a player wakes the zone (100 m is the extension's default)");
        Row("Sleep delay", Num(8, 0, 3600, 5, " s"), "How long the wake area has to be empty before the zone sleeps (30 s by default)");
        _azLink = new CheckBox { Text = "NPC spawn points inside use this zone" };
        _azLink.Toggled += on => { if (_azUiSync || AzSelZone is not AzZone z) return; var before = AzSnap(); z.Link = on; AzPush("edit AI zone", before); _azUiDirty = true; };
        Row("Spawners", _azLink, "On: every NPC spawn point inside the box is saved with this zone, so its scientist uses these points and sleeps with the zone. Off: only where it stands decides");
        _azLinked = new CheckBox { Text = "Only for its own spawners" };
        _azLinked.Toggled += on => { if (_azUiSync || AzSelZone is not AzZone z) return; var before = AzSnap(); z.LinkedOnly = on; AzPush("edit AI zone", before); _azVizDirty = _azUiDirty = true; };
        Row("Linked only", _azLinked, "On: scientists that merely stand in the box do not use the zone, only the spawn points saved with it do (keep \"NPC spawn points inside use this zone\" on). Other spawners in the box still get a zone made by the server");
        vb.AddChild(grid);

        vb.AddChild(new HSeparator());
        _azInfo = new Label { Text = "" };
        vb.AddChild(_azInfo);
        var pr = new HBoxContainer(); pr.AddThemeConstantOverride("separation", 4);
        _azSpacing = new SpinBox { MinValue = 2, MaxValue = 32, Step = 1, Value = 8, Suffix = " m", CustomMinimumSize = new Vector2(90, 0), TooltipText = "Distance between generated move points (8 m is what the extension uses for its own zones)" };
        pr.AddChild(new Label { Text = "Spacing" }); pr.AddChild(_azSpacing);
        B(pr, "Generate Points", "Replace the zone's points: move points on flat, dry ground and on the tops of prefabs inside the box, cover points next to things at least 1 m high. Floors under a roof are not found: add those by hand", () =>
        {
            string r = AzGenerate((float)_azSpacing.Value);
            Notify(r.StartsWith("ok") ? "AI zone: " + r.Substring(3) + "." : "Select a zone first.", r.StartsWith("ok") ? LogInfo : LogWarn);
        });
        B(pr, "Clear Points", "Remove all points of the zone", () => { if (AzSelZone is not AzZone z || z.Moves.Count + z.Covers.Count == 0) return; var before = AzSnap(); z.Moves.Clear(); z.Covers.Clear(); AzPush("clear AI zone points", before); AzChanged(); });
        vb.AddChild(pr);
        var tr = new HBoxContainer(); tr.AddThemeConstantOverride("separation", 4);
        _azToolBtn[1] = B(tr, "Add Move", "Then click in the map: a place scientists may walk to (also on floors inside buildings)", () => AzSetTool(1), true);
        _azToolBtn[2] = B(tr, "Add Cover", "Then click in the map: a place to hide. It faces the nearest wall or rock within 3 m, else the way you look", () => AzSetTool(2), true);
        _azToolBtn[3] = B(tr, "Remove", "Then click a point to remove it", () => AzSetTool(3), true);
        _azShow = new CheckBox { Text = "Show when this window is closed", TooltipText = "Keep the zones and their points drawn in the map" };
        _azShow.Toggled += _ => _azVizDirty = true;
        tr.AddChild(_azShow);
        vb.AddChild(tr);
        _azWin.AddChild(vb);
        _uiLayer.AddChild(_azWin);
        MakeFloating(_azWin, "AI Zones", 560, 0);
        _azWin.VisibilityChanged += () => { if (!_azWin.Visible) AzSetTool(0); _azVizDirty = true; };
        GetTree().ProcessFrame += AzTick;
    }

    void AzTick()
    {
        if (!IsInsideTree()) return;
        if (_azVizDirty) AzBuildViz();
        if (_azWin == null || !_azWin.Visible || !_azUiDirty) return;
        _azUiDirty = false; _azUiSync = true;
        _azList.Clear();
        for (int i = 0; i < _az.Count; i++)
        {
            var z = _az[i];
            _azList.AddItem($"{(string.IsNullOrEmpty(z.Name) ? "AI zone" : z.Name)}   {z.Size.X:0}×{z.Size.Y:0}×{z.Size.Z:0} m   {z.Moves.Count} move, {z.Covers.Count} cover{(z.Sleep ? "" : "   never sleeps")}{(z.LinkedOnly ? "   linked only" : "")}");
        }
        var s = AzSelZone;
        if (s != null) _azList.Select(_azSel);
        foreach (var c in new Control[] { _azName, _azSleep, _azLink, _azLinked }.Concat(_azNum.Where(n => n != null)))
        { if (c is LineEdit le) le.Editable = s != null; else if (c is SpinBox sb) sb.Editable = s != null; else if (c is BaseButton bb) bb.Disabled = s == null; }
        if (s != null)
        {
            if (!_azName.HasFocus()) _azName.Text = s.Name;
            double[] v = { s.Pos.X, s.Pos.Y, -s.Pos.Z, s.Size.X, s.Size.Y, s.Size.Z, -s.Yaw, s.Wake, s.Delay };
            for (int k = 0; k < 9; k++) _azNum[k].SetValueNoSignal(v[k]);
            _azSleep.SetPressedNoSignal(s.Sleep); _azLink.SetPressedNoSignal(s.Link); _azLinked.SetPressedNoSignal(s.LinkedOnly);
            _azNum[7].Editable = _azNum[8].Editable = s.Sleep;
            int inside = _npc.Count(n => AzInside(s, new Vector3(n.ux, n.uy, -n.uz)));
            int outside = s.Moves.Count(p => !AzInside(s, p.P)) + s.Covers.Count(p => !AzInside(s, p.P));
            _azInfo.Text = $"{s.Moves.Count} move points, {s.Covers.Count} cover points" + (outside > 0 ? $" ({outside} outside the box)" : "") + $"; {inside} NPC spawn point{(inside == 1 ? "" : "s")} inside"
                + (s.Moves.Count + s.Covers.Count == 0 ? "\nNo points yet: scientists in this zone would stand still. Generate or add some." : "");
        }
        else _azInfo.Text = _az.Count == 0 ? "No zones. Without one, the server makes a zone round every scientist spawner by itself." : "Select a zone.";
        _azUiSync = false;
    }

    // ---------------------------------------------------------------- verifier
    // DebugAiZones("make"): on a small new map: prefabs to hide behind, two NPC spawn points, a zone with generated points and
    //   one of each hand-made point, a second linked-only zone; saves az_a.map and reads the block back the way the extension does.
    // DebugAiZones("check"): after DebugOpenMap(az_a.map): the zones are back as saved; saves az_b.map: blocks identical.
    static string AzTmp(string n) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_aizones", n);

    // the saved file as the server extension reads it
    List<string> AzFileCheck(string path, out string info)
    {
        var f = new List<string>(); info = "";
        var w = WorldFile.Load(path, out _, out _);
        var blob = ProtectedData.FindBlob(w);
        if (blob == null) { f.Add("no protected block"); return f; }
        var plain = ProtectedData.Decrypt(ProtectedData.Parse(blob.data), null);
        var ents = PdJsonArray(plain.LastOrDefault(e => e.name == ProtectedData.Entities)?.data, out _).OfType<JsonObject>().ToList();
        var zones = ents.Where(o => PdStr(o, "Type") == "AIZone").ToList();
        if (zones.Count != 2) { f.Add($"{zones.Count} AIZone records (want 2)"); return f; }
        var ids = ents.Select(o => (uint)PdNum(PdProp(o, "UniqueId"))).Where(i => i != 0).ToList();
        if (ids.Count != ids.Distinct().Count()) f.Add("entity ids used twice");
        var z = zones.First(o => PdStr(o, "NameOverride") == "dbg zone"); var z2 = zones.First(o => o != z);
        var size = PdVec(PdProp(z, "Size")); var rot = PdVec(PdProp(z, "Rotation")); var pos = PdVec(PdProp(z, "Position"));
        if (size != new Vector3(40, 30, 40) || Mathf.Abs(rot.Y - 330f) > 0.01f || Mathf.Abs(pos.Z - 30f) > 0.01f) f.Add($"zone record size {size} rotation {rot} position {pos}");
        if (!ExtensionDataRecoverBool(z, "SleepWhenEmpty") || PdNum(PdProp(z, "WakeDistance")) != 60 || PdNum(PdProp(z, "SleepDelay")) != 10 || ExtensionDataRecoverBool(z, "LinkedOnly")) f.Add("zone record flags");
        var mv = PdProp(z, "MovePoints") as JsonArray; var cv = PdProp(z, "CoverPoints") as JsonArray;
        if (mv == null || cv == null || mv.Count < 21 || cv.Count < 4 || mv.Count + cv.Count > AzMaxPoints) f.Add($"points {mv?.Count}/{cv?.Count}");
        else
        {
            if (!mv.OfType<JsonObject>().All(m => PdProp(m, "Position") is JsonObject && PdProp(m, "Radius") != null && PdProp(m, "WaitTime") != null)) f.Add("move point fields");
            if (!cv.OfType<JsonObject>().All(m => PdProp(m, "Position") is JsonObject && PdProp(m, "Rotation") is JsonObject && PdProp(m, "CoverDot") != null)) f.Add("cover point fields");
            if (!cv.OfType<JsonObject>().Any(m => Mathf.Abs(PdVec(PdProp(m, "Rotation")).Y - 270f) < 0.01f && Mathf.Abs((float)PdNum(PdProp(m, "CoverDot")) - 0.8f) < 1e-4f)) f.Add("hand-made cover point (yaw 90 → 270 in the game's turn)");
        }
        if (!ExtensionDataRecoverBool(z2, "LinkedOnly") || ExtensionDataRecoverBool(z2, "SleepWhenEmpty")) f.Add("zone 2 record flags");
        // the spawn point inside zone 1 names it, the far one names none
        var sp = ents.Where(o => PdStr(o, "Type") == "NPCSpawner" && (uint)PdNum(PdProp(o, "WalkPathEntity")) == 0).ToList();
        uint zid = (uint)PdNum(PdProp(z, "UniqueId"));
        if (sp.Count != 2 || sp.Count(o => (uint)PdNum(PdProp(o, "AIZone")) == zid) != 1 || sp.Count(o => (uint)PdNum(PdProp(o, "AIZone")) == 0) != 1) f.Add($"spawner links: {string.Join(",", sp.Select(o => PdNum(PdProp(o, "AIZone"))))} (zone {zid})");
        info = $"file: {zones.Count} zones, zone 1 {mv?.Count} move / {cv?.Count} cover points, {sp.Count} spawner records";
        return f;
    }
}
