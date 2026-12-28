using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op zones (coopadmin13). The host (and players it made admins) draw named areas on the map — rectangle, polygon or
// circle — and give them to players (by name) or to every editor / viewer:
//   • Edit zone: the player may change the map only inside its edit zones; outside is view-only. The host checks every
//     edit message (prefab pivots before and after, path / entity positions, terrain cells) and applies only what is
//     inside; the rest goes back to the sender as the host's state (ZoneDenied tells it why). The player's own editor
//     undoes such edits at once, cancels drags that leave the zone and clips terrain brushes to it.
//   • Confine zone: the player's camera / play-mode character can't leave it (clamped to the edge each frame); the host
//     also checks presence and moves anyone who stays outside back in.
// Admins are never limited. Zones live in the session (late joiners get them in the Zones message) and can be saved with
// the map's Rust Build data.
public partial class Main
{
    sealed class CoopZone
    {
        public int Id; public string Name = "Zone"; public byte Shape, Mode; public Color Col = new(0.3f, 0.8f, 1f);
        public List<Vector2> Pts = new(); public float Radius;   // Godot X/Z; rect: two corners, circle: centre + Radius, polygon: points
        public bool Editors, Viewers; public HashSet<string> Names = new();
        Vector2[] _outline;
        public void SetPts(List<Vector2> p) { Pts = p.ToList(); _outline = null; }
        public Vector2[] Outline()
        {
            if (_outline != null) return _outline;
            if (Shape == ZoneRect && Pts.Count >= 2)
            {
                float x0 = Mathf.Min(Pts[0].X, Pts[1].X), x1 = Mathf.Max(Pts[0].X, Pts[1].X), z0 = Mathf.Min(Pts[0].Y, Pts[1].Y), z1 = Mathf.Max(Pts[0].Y, Pts[1].Y);
                _outline = new[] { new Vector2(x0, z0), new Vector2(x1, z0), new Vector2(x1, z1), new Vector2(x0, z1) };
            }
            else if (Shape == ZoneCircle && Pts.Count >= 1)
            {
                int n = Mathf.Clamp((int)(Radius * Mathf.Tau / 6f), 24, 160);
                _outline = new Vector2[n];
                for (int i = 0; i < n; i++) { float a = Mathf.Tau * i / n; _outline[i] = Pts[0] + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * Radius; }
            }
            else _outline = Pts.ToArray();
            return _outline;
        }
        public Vector2 Centre() => Shape == ZoneCircle && Pts.Count > 0 ? Pts[0] : Outline().Length > 0 ? Outline().Aggregate(Vector2.Zero, (a, b) => a + b) / Outline().Length : Vector2.Zero;
        public CoopZone Clone() => new() { Id = Id, Name = Name, Shape = Shape, Mode = Mode, Col = Col, Pts = Pts.ToList(), Radius = Radius, Editors = Editors, Viewers = Viewers, Names = new HashSet<string>(Names) };
    }
    const byte ZoneRect = 0, ZonePoly = 1, ZoneCircle = 2, ZoneEdit = 0, ZoneConfine = 1;
    static readonly string[] ZoneShapeNames = { "rectangle", "polygon", "circle" };
    readonly List<CoopZone> _coopZones = new();
    int _coopZoneVer, _coopZoneNext = 1; bool _coopZonesSave = true, _coopZonesShow = true;
    readonly Dictionary<int, int> _coopZoneSent = new();   // host: zone version each player has
    int _zoneDeniedHost, _zoneDeniedClient, _zoneUndone, _zoneClipped, _zoneDragCancels, _zoneConfineMoves, _zoneClamps;

    // ---------------------------------------------------------------- geometry
    static bool ZoneContains(CoopZone z, Vector2 p)
    {
        if (z.Shape == ZoneCircle) return z.Pts.Count > 0 && p.DistanceSquaredTo(z.Pts[0]) <= z.Radius * z.Radius;
        var o = z.Outline();
        if (z.Shape == ZoneRect) return o.Length == 4 && p.X >= o[0].X && p.X <= o[2].X && p.Y >= o[0].Y && p.Y <= o[2].Y;
        return o.Length >= 3 && Geometry2D.IsPointInPolygon(p, o);
    }

    static Vector2 ZoneEdgePoint(CoopZone z, Vector2 p)
    {
        var o = z.Outline(); Vector2 best = p; float bd = float.MaxValue;
        for (int i = 0; i < o.Length; i++)
        {
            var q = Geometry2D.GetClosestPointToSegment(p, o[i], o[(i + 1) % o.Length]);
            float d = q.DistanceSquaredTo(p); if (d < bd) { bd = d; best = q; }
        }
        return best;
    }

    // Nearest point inside the zone, `inset` metres in from the edge (p itself when inside).
    static Vector2 ZoneClampInto(CoopZone z, Vector2 p, float inset)
    {
        if (ZoneContains(z, p)) return p;
        if (z.Shape == ZoneCircle)
        {
            var d = p - z.Pts[0]; float r = Mathf.Max(0f, z.Radius - inset);
            return d.LengthSquared() < 1e-6f ? z.Pts[0] : z.Pts[0] + d.Normalized() * r;
        }
        var q = ZoneEdgePoint(z, p);
        var dir = q - p;
        var inP = dir.LengthSquared() > 1e-8f ? q + dir.Normalized() * inset : q;
        return ZoneContains(z, inP) ? inP : q.Lerp(z.Centre(), Mathf.Min(1f, inset / Mathf.Max(0.01f, q.DistanceTo(z.Centre()))));
    }

    static bool ZonesContain(List<CoopZone> zs, Vector2 p) { foreach (var z in zs) if (ZoneContains(z, p)) return true; return false; }
    static bool ZonesContain(List<CoopZone> zs, Vector3 p) => ZonesContain(zs, new Vector2(p.X, p.Z));

    static Vector2 ZonesClamp(List<CoopZone> zs, Vector2 p, float inset)
    {
        Vector2 best = p; float bd = float.MaxValue;
        foreach (var z in zs) { var q = ZoneClampInto(z, p, inset); float d = q.DistanceSquaredTo(p); if (d < bd) { bd = d; best = q; } }
        return best;
    }

    // ---------------------------------------------------------------- who has which zones
    List<CoopZone> ZonesFor(string name, CoopRole role, byte mode)
    {
        var l = new List<CoopZone>();
        if (role == CoopRole.Admin) return l;
        string n = (name ?? "").Trim().ToLowerInvariant();
        foreach (var z in _coopZones)
            if (z.Mode == mode && (z.Names.Contains(n) || (role == CoopRole.Editor && z.Editors) || (role == CoopRole.Viewer && z.Viewers))) l.Add(z);
        return l;
    }
    string CoopNameOf(int id) => _coopNames.TryGetValue(id, out var n) ? n : "";
    List<CoopZone> ZonesOfPeer(int id, byte mode) => id == 0 ? new List<CoopZone>() : ZonesFor(CoopNameOf(id), CoopRoleOf(id), mode);

    string _myZonesKey; List<CoopZone> _myEdit = new(), _myConfine = new();
    List<CoopZone> MyZones(byte mode)
    {
        if (!_coopClient || _coopPeerId <= 0) { _myEdit.Clear(); _myConfine.Clear(); _myZonesKey = null; return _myEdit; }
        string key = $"{_coopZoneVer}|{_coopMyRole}|{CoopNameOf(_coopPeerId)}|{_coopZones.Count}";
        if (key != _myZonesKey)
        {
            _myZonesKey = key;
            _myEdit = ZonesFor(CoopNameOf(_coopPeerId), _coopMyRole, ZoneEdit);
            _myConfine = ZonesFor(CoopNameOf(_coopPeerId), _coopMyRole, ZoneConfine);
            _zoneCellMasks.Clear();
        }
        return mode == ZoneEdit ? _myEdit : _myConfine;
    }

    // ---------------------------------------------------------------- wire format
    static void ZoneWrite(BinaryWriter w, CoopZone z)
    {
        w.Write(z.Id); w.Write(z.Name ?? ""); w.Write(z.Shape); w.Write(z.Mode); w.Write(z.Col.R); w.Write(z.Col.G); w.Write(z.Col.B); w.Write(z.Radius);
        w.Write(z.Pts.Count); foreach (var p in z.Pts) { w.Write(p.X); w.Write(p.Y); }
        w.Write((byte)((z.Editors ? 1 : 0) | (z.Viewers ? 2 : 0)));
        w.Write(z.Names.Count); foreach (var n in z.Names) w.Write(n);
    }

    static CoopZone ZoneRead(BinaryReader r)
    {
        var z = new CoopZone { Id = r.ReadInt32(), Name = r.ReadString(), Shape = r.ReadByte(), Mode = r.ReadByte() };
        z.Col = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); z.Radius = r.ReadSingle();
        int n = r.ReadInt32(); if (n < 0 || n > 512) throw new InvalidDataException("zone points");
        for (int i = 0; i < n; i++) z.Pts.Add(new Vector2(r.ReadSingle(), r.ReadSingle()));
        byte f = r.ReadByte(); z.Editors = (f & 1) != 0; z.Viewers = (f & 2) != 0;
        int nn = r.ReadInt32(); if (nn < 0 || nn > 256) throw new InvalidDataException("zone names");
        for (int i = 0; i < nn; i++) z.Names.Add(r.ReadString().Trim().ToLowerInvariant());
        return z;
    }

    static bool ZoneValid(CoopZone z)
    {
        if (z.Shape > ZoneCircle || z.Mode > ZoneConfine) return false;
        if (z.Pts.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y)) || !float.IsFinite(z.Radius)) return false;
        z.Name = new string((z.Name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (z.Name.Length == 0) z.Name = "Zone"; if (z.Name.Length > 40) z.Name = z.Name[..40];
        return z.Shape switch { ZoneRect => z.Pts.Count == 2 && Mathf.Abs(z.Pts[0].X - z.Pts[1].X) >= 1f && Mathf.Abs(z.Pts[0].Y - z.Pts[1].Y) >= 1f, ZoneCircle => z.Pts.Count == 1 && z.Radius >= 1f, _ => z.Pts.Count >= 3 };
    }

    byte[] CoopZonesPayload() => Bytes(w => { w.Write(_coopZoneVer); w.Write(_coopZonesSave); w.Write(_coopZones.Count); foreach (var z in _coopZones) ZoneWrite(w, z); });

    void CoopClientZones(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int ver = r.ReadInt32(); bool save = r.ReadBoolean(); int n = r.ReadInt32();
        var l = new List<CoopZone>();
        for (int i = 0; i < n; i++) l.Add(ZoneRead(r));
        _coopZones.Clear(); _coopZones.AddRange(l); _coopZonesSave = save;
        _coopZoneVer = ver; _myZonesKey = null;
        CoopZonesChangedLocal();
        var e = MyZones(ZoneEdit); var c = MyZones(ZoneConfine);
        string sig = string.Join(",", e.Select(z => z.Id)) + "|" + string.Join(",", c.Select(z => z.Id));
        if (sig != _zoneNoticeSig)
        {
            _zoneNoticeSig = sig;
            if (e.Count > 0) CoopNotify($"You can edit only inside: {string.Join(", ", e.Select(z => z.Name))}. Outside is view-only.", new Color(0.5f, 0.9f, 1f));
            if (c.Count > 0) CoopNotify($"You are confined to: {string.Join(", ", c.Select(z => z.Name))}.", new Color(1f, 0.75f, 0.4f));
            if (e.Count == 0 && c.Count == 0 && sig != "|") CoopNotify("Your zone limits were removed.", new Color(0.6f, 1f, 0.6f));
        }
    }
    string _zoneNoticeSig = "|";

    // ---------------------------------------------------------------- host: changes
    void CoopZonesChangedLocal()
    {
        _zoneVizSig = null; _zoneCellMasks.Clear(); _myZonesKey = null;
        _mmOverlay?.QueueRedraw();
        CoopZonesPanelRefresh();   // CoopZonesUi.cs
    }

    void CoopHostZonesChanged()
    {
        _coopZoneVer++;
        CoopZonesChangedLocal();
    }

    // Host: add or replace a zone (id 0 = new); returns the zone id or 0 when invalid.
    int CoopZoneUpsert(CoopZone z)
    {
        if (!ZoneValid(z)) return 0;
        if (z.Id <= 0 || !_coopZones.Any(q => q.Id == z.Id)) { if (z.Id <= 0) z.Id = _coopZoneNext; _coopZoneNext = System.Math.Max(_coopZoneNext, z.Id + 1); _coopZones.Add(z); }
        else _coopZones[_coopZones.FindIndex(q => q.Id == z.Id)] = z;
        CoopHostZonesChanged();
        return z.Id;
    }

    void CoopZoneDelete(int id) { if (_coopZones.RemoveAll(z => z.Id == id || id == -1) > 0) CoopHostZonesChanged(); }

    // Admin UI: host applies, an admin client sends it to the host.
    int CoopZoneSubmit(CoopZone z)
    {
        if (_coopHost || !CoopActive) return CoopZoneUpsert(z);
        if (!CoopAmAdmin) return 0;
        CoopSend(_coopLink, CoopMsg.AdminOp, Bytes(w => { w.Write((byte)2); ZoneWrite(w, z); }));
        return z.Id;
    }
    void CoopZoneRemove(int id)
    {
        if (_coopHost || !CoopActive) CoopZoneDelete(id);
        else if (CoopAmAdmin) CoopSend(_coopLink, CoopMsg.AdminOp, Bytes(w => { w.Write((byte)3); w.Write(id); }));
    }

    // Host tick: zone list to everyone who hasn't got this version; players outside their confine zones moved back.
    readonly Dictionary<int, double> _confineOut = new(), _confineNext = new();
    void CoopZonesHostTick(double now)
    {
        byte[] pl = null;
        foreach (var p in _coopPeers)
        {
            if (!p.Authed || p.Closing) continue;
            if (_coopZoneSent.TryGetValue(p.Id, out var v) && v == _coopZoneVer) continue;
            pl ??= CoopZonesPayload();
            CoopSend(p, CoopMsg.Zones, pl); _coopZoneSent[p.Id] = _coopZoneVer;
        }
        if (_coopZones.Count == 0) return;
        foreach (var p in _coopPeers)
        {
            if (!p.Authed || p.Closing || !p.Loaded || !_coopPres.TryGetValue(p.Id, out var s)) continue;
            var zs = ZonesOfPeer(p.Id, ZoneConfine);
            var p2 = new Vector2(s.Pos.X, s.Pos.Z);
            if (zs.Count == 0 || ZonesContain(zs, p2) || zs.Any(z => ZoneEdgePoint(z, p2).DistanceTo(p2) < 2f)) { _confineOut.Remove(p.Id); continue; }
            if (!_confineOut.TryGetValue(p.Id, out var since)) { _confineOut[p.Id] = now; continue; }
            if (now - since < 1.5 || now < _confineNext.GetValueOrDefault(p.Id)) continue;
            _confineNext[p.Id] = now + 3.0;
            var q = ZonesClamp(zs, p2, 3f);
            CoopSend(p, CoopMsg.Teleport, Bytes(w => { CoopWV(w, new Vector3(q.X, s.Pos.Y, q.Y)); w.Write(0f); w.Write((byte)2); w.Write(""); }));
            _zoneConfineMoves++;
            GD.Print($"[coop] {p.Name} was outside its confine zone: moved back to ({q.X:F0}, {q.Y:F0})");
        }
    }

    // ---------------------------------------------------------------- host: edit checks
    // Coop.cs hook, after the role check. false = nothing left to apply (the sender got ZoneDenied + the host's state);
    // body / pl are replaced by the allowed part when only some of the message was inside.
    bool CoopZoneFilterEdit(CoopPeer p, CoopMsg t, int seq, ref byte[] body, ref byte[] pl)
    {
        var zs = ZonesOfPeer(p.Id, ZoneEdit);
        if (zs.Count == 0) return true;
        int denied = 0; byte[] keep = null; bool all = false;
        try
        {
            switch (t)
            {
                case CoopMsg.Prefabs: (keep, denied, all) = CoopZoneFilterPrefabs(p, zs, body); break;
                case CoopMsg.Terrain: (keep, denied, all) = CoopZoneFilterTerrain(p, zs, body); break;
                case CoopMsg.Paths: case CoopMsg.Entity: (keep, denied, all) = CoopZoneFilterItems(p, t, zs, body); break;
                case CoopMsg.CustomTopo: CoopSend(p, CoopMsg.CustomTopo, CoopEditFrame(0, 0, CoopEncodeCustomTopoFull())); denied = 1; all = true; break;
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[coop] zone check {t}: {ex.Message}"); denied = 1; all = true; }
        if (denied == 0) return true;
        _zoneDeniedHost += denied;
        GD.Print($"[coop] zone: {denied} {t} change(s) from {p.Name} outside its edit zone{(all ? "" : " (rest applied)")}");
        CoopSend(p, CoopMsg.ZoneDenied, Bytes(w => { w.Write((byte)t); w.Write(all ? seq : -1); w.Write(denied); }));
        if (all) return false;
        body = keep; pl = CoopEditFrame(p.Id, seq, keep);
        return true;
    }

    (byte[] keep, int denied, bool all) CoopZoneFilterPrefabs(CoopPeer p, List<CoopZone> zs, byte[] body)
    {
        var (full, up, rm) = CoopDecodePrefabs(body);
        Vector3? Old(string id) => _coopById.TryGetValue(id, out var ins) && CoopLive(ins) ? ins.Node.GlobalPosition : _coopPrefShadow.TryGetValue(id, out var s) ? s.Xf.Origin : null;
        var okUp = new List<(string id, CoopPrefRec r)>(); var okRm = new List<string>(); var bad = new List<string>();
        foreach (var u in up) { var o = Old(u.id); if (!full && ZonesContain(zs, u.r.Xf.Origin) && (o == null || ZonesContain(zs, o.Value))) okUp.Add(u); else bad.Add(u.id); }
        foreach (var id in rm) { var o = Old(id); if (!full && (o == null || ZonesContain(zs, o.Value))) okRm.Add(id); else bad.Add(id); }
        if (bad.Count == 0) return (body, 0, false);
        var rUp = new List<(string id, CoopPrefRec r)>(); var rRm = new List<string>();
        foreach (var id in bad.Distinct())
            if (_coopById.TryGetValue(id, out var ins) && CoopLive(ins)) rUp.Add((id, CoopRecOf(ins)));
            else if (_coopPrefShadow.TryGetValue(id, out var s)) rUp.Add((id, s));
            else rRm.Add(id);
        CoopSend(p, CoopMsg.Prefabs, CoopEditFrame(0, 0, CoopEncodePrefabs(rUp, rRm, false)));
        bool all = okUp.Count == 0 && okRm.Count == 0;
        return (all ? null : CoopEncodePrefabs(okUp, okRm, false), bad.Count, all);
    }

    // World position (Godot X/Z) of a terrain cell: heights are grid vertices, the other layers cell centres.
    Vector2 CoopCellWorld(string key, int res, int i, int j)
    {
        float half = _heightSize * 0.5f;
        if (key == "height") { float s = _heightSize / (float)System.Math.Max(1, res - 1); return new Vector2(-half + i * s, -half + j * s); }
        float c = _heightSize / (float)System.Math.Max(1, res);
        return new Vector2(-half + (i + 0.5f) * c, -half + (j + 0.5f) * c);
    }

    // inside-mask of a layer's cells for a set of zones (cached per zone set + resolution)
    readonly Dictionary<string, bool[]> _zoneCellMasks = new();
    bool[] ZoneCellMask(string key, int res, List<CoopZone> zs)
    {
        string k = $"{(key == "height" ? "h" : "c")}|{res}|{_coopZoneVer}|{_heightSize}|{string.Join(",", zs.Select(z => z.Id))}";
        if (_zoneCellMasks.TryGetValue(k, out var m)) return m;
        if (_zoneCellMasks.Count > 16) _zoneCellMasks.Clear();
        m = new bool[res * res];
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        foreach (var z in zs) foreach (var o in z.Outline()) { x0 = Mathf.Min(x0, o.X); x1 = Mathf.Max(x1, o.X); z0 = Mathf.Min(z0, o.Y); z1 = Mathf.Max(z1, o.Y); }
        System.Threading.Tasks.Parallel.For(0, res, j =>
        {
            for (int i = 0; i < res; i++)
            {
                var w = CoopCellWorld(key, res, i, j);
                if (w.X < x0 || w.X > x1 || w.Y < z0 || w.Y > z1) continue;
                m[j * res + i] = ZonesContain(zs, w);
            }
        });
        _zoneCellMasks[k] = m;
        return m;
    }

    (byte[] keep, int denied, bool all) CoopZoneFilterTerrain(CoopPeer p, List<CoopZone> zs, byte[] body)
    {
        using var r = new BinaryReader(new MemoryStream(body));
        string key = r.ReadString(); int total = r.ReadInt32(), res = r.ReadInt32(), elem = r.ReadInt32(); byte mode = r.ReadByte();
        System.Span<byte> cur = default; bool found = false;
        foreach (var (k, get, lres, lelem) in CoopLayers()) if (k == key && lres == res && lelem == elem) { cur = get(); found = cur.Length == total; break; }
        if (mode == 1 || !found) { CoopSendFullLayer(p, key); return (null, 1, true); }
        int cnt = r.ReadInt32(), zl = r.ReadInt32();
        using var tr = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(zl))));
        var mask = ZoneCellMask(key, res, zs);
        int rowB = res * elem, droppedCells = 0, keptTiles = 0;
        var keepMs = new MemoryStream(); var restMs = new MemoryStream();
        var keepW = new BinaryWriter(keepMs); var restW = new BinaryWriter(restMs);
        int restTiles = 0;
        var v = new byte[elem];
        for (int n = 0; n < cnt; n++)
        {
            int t = tr.ReadInt32(); var m = tr.ReadBytes(CoopTile * CoopTile / 8);
            var (pl, i0, j0, w, h) = CoopTileRect(t, res);
            var km = new byte[m.Length]; var dm = new byte[m.Length];
            var kv = new MemoryStream(); var dv = new MemoryStream();
            for (int bit = 0; bit < CoopTile * CoopTile; bit++)
            {
                if ((m[bit >> 3] & (1 << (bit & 7))) == 0) continue;
                tr.Read(v, 0, elem);
                int jj = bit / CoopTile, ii = bit % CoopTile;
                if (ii >= w || jj >= h) continue;
                int i = i0 + ii, j = j0 + jj;
                if (mask[j * res + i]) { km[bit >> 3] |= (byte)(1 << (bit & 7)); kv.Write(v); }
                else
                {
                    dm[bit >> 3] |= (byte)(1 << (bit & 7));
                    int off = (pl * res + j) * rowB + i * elem;
                    dv.Write(cur.Slice(off, elem)); droppedCells++;
                }
            }
            if (kv.Length > 0) { keepW.Write(t); keepW.Write(km); keepW.Write(kv.GetBuffer(), 0, (int)kv.Length); keptTiles++; }
            if (dv.Length > 0) { restW.Write(t); restW.Write(dm); restW.Write(dv.GetBuffer(), 0, (int)dv.Length); restTiles++; }
        }
        if (droppedCells == 0) return (body, 0, false);
        keepW.Flush(); restW.Flush();
        var rz = Deflate(restMs.ToArray());
        CoopSend(p, CoopMsg.Terrain, CoopEditFrame(0, 0, Bytes(w => { w.Write(key); w.Write(total); w.Write(res); w.Write(elem); w.Write((byte)0); w.Write(restTiles); w.Write(rz.Length); w.Write(rz); })));
        if (keptTiles == 0) return (null, droppedCells, true);
        var kz = Deflate(keepMs.ToArray());
        return (Bytes(w => { w.Write(key); w.Write(total); w.Write(res); w.Write(elem); w.Write((byte)0); w.Write(keptTiles); w.Write(kz.Length); w.Write(kz); }), droppedCells, false);
    }

    // Positions (Godot X/Z) in an item: path nodes, or every x/z pair in an entity record.
    static List<Vector2> CoopItemPositions(string kind, byte[] d)
    {
        var l = new List<Vector2>();
        if (d == null || d.Length == 0) return l;
        if (kind == "paths")
        {
            PathData pd; using (var ms = new MemoryStream(d)) pd = ProtoBuf.Serializer.Deserialize<PathData>(ms);
            foreach (var n in pd.nodes ?? System.Array.Empty<VectorData>()) l.Add(new Vector2(n.x, -n.z));
            return l;
        }
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var root = XElement.Parse(Utf8s(d));
        foreach (var e in root.DescendantsAndSelf())
        {
            string xs = (string)e.Element("x") ?? (string)e.Attribute("x"), zs = (string)e.Element("z") ?? (string)e.Attribute("z");
            if (xs != null && zs != null && float.TryParse(xs, System.Globalization.NumberStyles.Float, ci, out var x) && float.TryParse(zs, System.Globalization.NumberStyles.Float, ci, out var z)) l.Add(new Vector2(x, -z));
        }
        return l;
    }

    (byte[] keep, int denied, bool all) CoopZoneFilterItems(CoopPeer p, CoopMsg t, List<CoopZone> zs, byte[] body)
    {
        string kind; bool full; var up = new List<(string id, byte[] d)>(); var rm = new List<string>();
        using (var r = new BinaryReader(new MemoryStream(body)))
        {
            kind = r.ReadString(); full = (r.ReadByte() & 1) != 0;
            if (CoopItemKinds.Contains(kind))
            {
                int zl = r.ReadInt32();
                using var rr = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(zl))));
                int nu = rr.ReadInt32(); for (int i = 0; i < nu; i++) { string id = rr.ReadString(); up.Add((id, rr.ReadBytes(rr.ReadInt32()))); }
                int nr = rr.ReadInt32(); for (int i = 0; i < nr; i++) rm.Add(rr.ReadString());
            }
        }
        if (!CoopItemKinds.Contains(kind) || full)
        {
            if (CoopItemKinds.Contains(kind)) CoopSendFullItems(p, kind);
            else if (kind == "orph") CoopSend(p, CoopMsg.Entity, CoopEditFrame(0, 0, Bytes(w => { w.Write(kind); var z = Deflate(CoopEntityBytes(kind)); w.Write(z.Length); w.Write(z); })));
            return (null, 1, true);
        }
        var host = CoopItems(kind).ToDictionary(c => c.Id, c => c.D);
        bool Inside(List<Vector2> ps) => ps.Count > 0 && ps.All(q => ZonesContain(zs, q));
        var okUp = new List<(string id, byte[] d)>(); var okRm = new List<string>(); var bad = new List<string>();
        foreach (var (id, d) in up)
        {
            bool ok = Inside(CoopItemPositions(kind, d)) && (!host.TryGetValue(id, out var hd) || Inside(CoopItemPositions(kind, hd)));
            if (ok) okUp.Add((id, d)); else bad.Add(id);
        }
        foreach (var id in rm) { if (!host.TryGetValue(id, out var hd) || Inside(CoopItemPositions(kind, hd))) okRm.Add(id); else bad.Add(id); }
        if (bad.Count == 0) return (body, 0, false);
        var rUp = bad.Where(host.ContainsKey).Distinct().Select(id => (id, host[id])).ToList();
        var rRm = bad.Where(id => !host.ContainsKey(id)).Distinct().ToList();
        CoopSend(p, t, CoopEditFrame(0, 0, CoopEncodeItems(kind, rUp, rRm, false)));
        bool all = okUp.Count == 0 && okRm.Count == 0;
        return (all ? null : CoopEncodeItems(kind, okUp, okRm, false), bad.Count, all);
    }

    // ---------------------------------------------------------------- client: own enforcement
    bool _zoneNoLocal;   // verifier: skip this editor's own checks so the host's are tested
    bool CoopZoneLimited => !_zoneNoLocal && _coopClient && _coopReady && !_coopLoading && !CoopViewOnly && MyZones(ZoneEdit).Count > 0;

    // Main.cs Push hook: an edit with prefab changes outside the player's edit zones is undone at once.
    bool CoopZonePush(IUndoable op)
    {
        if (!CoopZoneLimited || op is CinOp) return false;
        int bad = CoopZoneLocalBad(MyZones(ZoneEdit));
        if (bad == 0) return false;
        try { WaterBatch(op.DoUndo); } catch (System.Exception ex) { GD.PrintErr($"[coop] undo of an out-of-zone edit failed: {ex.Message}"); }
        _zoneUndone++;
        CoopZoneFlash($"Not applied: \"{op.Label}\" changes {bad} prefab(s) outside your edit zone.");
        return true;
    }

    // Prefabs changed here (vs the last synced state) whose pivot was or is outside the zones.
    int CoopZoneLocalBad(List<CoopZone> zs)
    {
        int bad = 0; var seen = new HashSet<string>();
        foreach (var ins in instances)
        {
            if (!CoopLive(ins)) continue;
            string id = NetIdOf(ins); seen.Add(id);
            if (_coopPrefShadow.TryGetValue(id, out var s))
            {
                if (CoopRecUnchanged(ins, s)) continue;
                if (!ZonesContain(zs, s.Xf.Origin) || !ZonesContain(zs, ins.Node.GlobalPosition)) bad++;
            }
            else if (!ZonesContain(zs, ins.Node.GlobalPosition)) bad++;
        }
        foreach (var (id, s) in _coopPrefShadow) if (!seen.Contains(id) && !ZonesContain(zs, s.Xf.Origin)) bad++;
        return bad;
    }

    // CoopSync.cs CoopDiffLayer hook (and every frame of a stroke): cells outside the edit zones go back to the synced values.
    void CoopZoneClipLayer(string key, System.Span<byte> span, byte[] sh, int res, int elem)
    {
        if (!CoopZoneLimited || sh == null || sh.Length != span.Length || res <= 0) return;
        int rowB = res * elem;
        if (span.Length % rowB != 0) return;
        var mask = ZoneCellMask(key, res, MyZones(ZoneEdit));
        int rows = span.Length / rowB, clipped = 0, i0 = int.MaxValue, i1 = -1, j0 = int.MaxValue, j1 = -1;
        for (int r = 0; r < rows; r++)
        {
            var a = span.Slice(r * rowB, rowB); var b = sh.AsSpan(r * rowB, rowB);
            if (a.SequenceEqual(b)) continue;
            int j = r % res;
            for (int i = 0; i < res; i++)
            {
                if (mask[j * res + i]) continue;
                int off = i * elem;
                if (a.Slice(off, elem).SequenceEqual(b.Slice(off, elem))) continue;
                b.Slice(off, elem).CopyTo(a.Slice(off, elem)); clipped++;
                i0 = System.Math.Min(i0, i); i1 = System.Math.Max(i1, i); j0 = System.Math.Min(j0, j); j1 = System.Math.Max(j1, j);
            }
        }
        if (clipped == 0) return;
        _zoneClipped += clipped;
        CoopMarkTerrainRefresh(key, res, i0, i1, j0, j1);
        CoopZoneFlash("Outside your edit zone the terrain is not changed.");
    }

    // Per frame (after movement): confine clamp, drags leaving the edit zone cancelled, live strokes clipped.
    bool _zoneNoClamp;   // verifier: test the host's own confine check
    double _zoneClampNoteAt;
    void CoopZonesClientLate()
    {
        if (!_coopClient || !_coopReady || _coopLoading || _cam == null) return;
        var conf = MyZones(ZoneConfine);
        if (conf.Count > 0 && !_zoneNoClamp)
        {
            if (_playMode && _player != null && GodotObject.IsInstanceValid(_player))
            {
                var pp = _player.GlobalPosition; var p2 = new Vector2(pp.X, pp.Z);
                if (!ZonesContain(conf, p2))
                {
                    var q = ZonesClamp(conf, p2, 0.3f);
                    var d = new Vector3(q.X - pp.X, 0, q.Y - pp.Z);
                    _player.GlobalPosition = pp + d; _cam.GlobalPosition += d;
                    var v = _player.Velocity; _player.Velocity = new Vector3(0, v.Y, 0);
                    CoopZoneClampNote(conf);
                }
            }
            else
            {
                var cp = _cam.GlobalPosition; var c2 = new Vector2(cp.X, cp.Z);
                if (!ZonesContain(conf, c2)) { var q = ZonesClamp(conf, c2, 0.3f); _cam.GlobalPosition = new Vector3(q.X, cp.Y, q.Y); CoopZoneClampNote(conf); }
            }
        }
        if (!CoopZoneLimited) return;
        var ed = MyZones(ZoneEdit);
        if (_gzDrag != GzPart.None && _gzBefore.Any(kv => InstAlive(kv.Key) && (!ZonesContain(ed, kv.Value.Origin) || !ZonesContain(ed, kv.Key.Node.GlobalPosition))))
        {
            GizmoCancel(); _zoneDragCancels++;
            CoopZoneFlash("That would move prefabs outside your edit zone.");
        }
        if (_dragging && _dragBefore.Any(kv => InstAlive(kv.Key) && (!ZonesContain(ed, kv.Value.Origin) || !ZonesContain(ed, kv.Key.Node.GlobalPosition))))
        {
            foreach (var kv in _dragBefore) if (InstAlive(kv.Key)) kv.Key.Node.GlobalTransform = kv.Value;
            _dragBefore.Clear(); _dragging = false; _zoneDragCancels++;
            if (_selected != null && InstAlive(_selected)) SetPrimaryBox(_selected);
            CoopZoneFlash("That would move prefabs outside your edit zone.");
        }
        if (_sculpting || _painting)
            foreach (var (key, get, res, elem) in CoopLayers())
            {
                bool want = _sculpting ? key == "height" : _paintLayerType switch { 0 => key == "splat", 1 => key == "biome", 2 => key == "alpha", 3 => key == "topo", WaterLayer => key == "water", _ => key.StartsWith("c:") };
                if (want && _coopLayerShadow.TryGetValue(key, out var sh)) CoopZoneClipLayer(key, get(), sh, res, elem);
            }
    }

    void CoopZoneClampNote(List<CoopZone> conf)
    {
        _zoneClamps++;
        double now = CoopNow;
        if (now < _zoneClampNoteAt) return;
        _zoneClampNoteAt = now + 4.0;
        CoopZoneFlash($"You can't leave {string.Join(" / ", conf.Select(z => z.Name))}.");
    }

    // ---------------------------------------------------------------- zone banner (limited players)
    PanelContainer _zoneBanner; Label _zoneBannerText; int _zoneFlashGen; string _zoneBannerBase = "";
    void CoopZoneBannerTick()
    {
        var e = MyZones(ZoneEdit); var c = MyZones(ZoneConfine);
        bool show = _coopClient && _coopReady && !_playMode && ((e.Count > 0 && !CoopViewOnly) || c.Count > 0);
        if (!show) { if (_zoneBanner != null && GodotObject.IsInstanceValid(_zoneBanner)) _zoneBanner.Visible = false; return; }
        if (_zoneBanner == null || !GodotObject.IsInstanceValid(_zoneBanner))
        {
            if (_uiLayer == null) return;
            FloatSkip.Add("CoopZoneBanner");
            _zoneBanner = new PanelContainer { Name = "CoopZoneBanner", MouseFilter = Control.MouseFilterEnum.Ignore };
            _zoneBanner.AddThemeStyleboxOverride("panel", CoopBox(new Color(0.04f, 0.1f, 0.14f, 0.9f), new Color(0.3f, 0.8f, 1f)));
            _zoneBannerText = new Label { VerticalAlignment = VerticalAlignment.Center };
            _zoneBanner.AddChild(_zoneBannerText);
            _zoneBanner.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
            _zoneBanner.GrowHorizontal = Control.GrowDirection.Both;
            _zoneBanner.OffsetTop = 64;
            _uiLayer.AddChild(_zoneBanner);
        }
        string b = (e.Count > 0 && !CoopViewOnly ? $"EDIT ZONE: {string.Join(", ", e.Select(z => z.Name))} (outside is view-only)" : "") + (c.Count > 0 ? (e.Count > 0 && !CoopViewOnly ? "   ·   " : "") + $"CONFINED: {string.Join(", ", c.Select(z => z.Name))}" : "");
        if (b != _zoneBannerBase) { _zoneBannerBase = b; if (_zoneFlashGen == _zoneFlashShown) _zoneBannerText.Text = b; }
        _zoneBanner.OffsetTop = CoopViewOnly ? 112 : 64;   // under the VIEW ONLY banner
        _zoneBanner.Visible = true;
    }
    int _zoneFlashShown;

    void CoopZoneFlash(string msg)
    {
        GD.Print("[coop] zone: " + msg);
        _zoneLastFlash = msg;
        if (_zoneBannerText == null || !GodotObject.IsInstanceValid(_zoneBannerText)) { CoopNotify(msg, new Color(1f, 0.8f, 0.35f)); return; }
        _zoneBannerText.Text = msg;
        _zoneBannerText.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.35f));
        int gen = ++_zoneFlashGen;
        GetTree().CreateTimer(3.0).Timeout += () =>
        {
            if (gen != _zoneFlashGen || !GodotObject.IsInstanceValid(_zoneBannerText)) return;
            _zoneFlashShown = gen; _zoneBannerText.Text = _zoneBannerBase; _zoneBannerText.RemoveThemeColorOverride("font_color");
        };
    }
    string _zoneLastFlash = "";

    void CoopClientZoneDenied(byte[] pl)
    {
        if (pl.Length < 9) return;
        int seq = System.BitConverter.ToInt32(pl, 1), n = System.BitConverter.ToInt32(pl, 5);
        if (seq > 0) _coopEchoSeq = System.Math.Max(_coopEchoSeq, seq);
        _zoneDeniedClient += n;
        CoopZoneFlash($"Not applied: {n} change(s) outside your edit zone. The host's version was restored.");
    }

    // ---------------------------------------------------------------- visuals: walls in the 3D view, outlines on the minimap
    Node3D _zoneRoot, _zonePreviewRoot; string _zoneVizSig, _zonePreviewSig; double _zoneVizAt; bool _zoneMmHooked;
    void CoopZonesVizTick(double now)
    {
        if (!_zoneMmHooked && _mmOverlay != null) { _zoneMmHooked = true; _mmOverlay.Draw += CoopZonesDrawMinimap; _mmOverlay.QueueRedraw(); }
        bool show = CoopActive && _coopZonesShow && _world != null && _coopZones.Count > 0;
        if (!show) { if (_zoneRoot != null && GodotObject.IsInstanceValid(_zoneRoot)) { _zoneRoot.QueueFree(); _zoneRoot = null; _zoneVizSig = null; _mmOverlay?.QueueRedraw(); } }
        else
        {
            string sig = $"{_coopZoneVer}|{_coopZones.Count}|{MapFile}|{_heightSize}";
            if (sig != _zoneVizSig || now >= _zoneVizAt)
            {
                _zoneVizSig = sig; _zoneVizAt = now + 3.0;   // walls follow terrain edits every few seconds
                if (_zoneRoot == null || !GodotObject.IsInstanceValid(_zoneRoot)) { _zoneRoot = new Node3D { Name = "CoopZones" }; AddChild(_zoneRoot); }
                foreach (var c in _zoneRoot.GetChildren()) c.QueueFree();
                foreach (var z in _coopZones) CoopZoneBuildViz(z, false, _zoneRoot);
                _mmOverlay?.QueueRedraw();
            }
        }
        if (_zoneDrawSig != _zonePreviewSig)
        {
            _zonePreviewSig = _zoneDrawSig;
            if (_zonePreviewRoot == null || !GodotObject.IsInstanceValid(_zonePreviewRoot)) { _zonePreviewRoot = new Node3D { Name = "CoopZonePreview" }; AddChild(_zonePreviewRoot); }
            foreach (var c in _zonePreviewRoot.GetChildren()) c.QueueFree();
            var pv = CoopZoneDrawPreview();
            if (pv != null) CoopZoneBuildViz(pv, true, _zonePreviewRoot);
            _mmOverlay?.QueueRedraw();
        }
    }

    void CoopZoneBuildViz(CoopZone z, bool preview, Node3D root)
    {
        var o = z.Outline();
        if (o.Length < 2) return;
        var samples = new List<Vector2>();
        float per = 0; for (int i = 0; i < o.Length; i++) per += o[i].DistanceTo(o[(i + 1) % o.Length]);
        float step = Mathf.Clamp(per / 800f, 2f, 25f);
        int segs = z.Shape == ZonePoly && preview ? o.Length - 1 : o.Length;
        for (int i = 0; i < segs; i++)
        {
            var a = o[i]; var b = o[(i + 1) % o.Length]; int n = System.Math.Max(1, (int)(a.DistanceTo(b) / step));
            for (int k = 0; k < n; k++) samples.Add(a.Lerp(b, k / (float)n));
        }
        samples.Add(preview && z.Shape == ZonePoly ? o[^1] : o[0]);
        const float below = 2f, above = 12f;
        var wall = new List<Vector3>(); var top = new List<Vector3>(); var bottom = new List<Vector3>();
        float maxH = float.MinValue;
        foreach (var s in samples) { float h = SampleTerrain(s.X, s.Y); maxH = Mathf.Max(maxH, h); top.Add(new Vector3(s.X, h + above, s.Y)); bottom.Add(new Vector3(s.X, h + 0.4f, s.Y)); }
        for (int i = 0; i + 1 < samples.Count; i++)
        {
            var b0 = top[i] - Vector3.Up * (above + below); var b1 = top[i + 1] - Vector3.Up * (above + below);
            wall.Add(b0); wall.Add(top[i]); wall.Add(top[i + 1]); wall.Add(b0); wall.Add(top[i + 1]); wall.Add(b1);
        }
        var col = preview ? new Color(1f, 1f, 1f) : z.Col;
        Mesh M(Mesh.PrimitiveType pt, List<Vector3> v)
        {
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max); arr[(int)Mesh.ArrayType.Vertex] = v.ToArray();
            var m = new ArrayMesh(); m.AddSurfaceFromArrays(pt, arr); return m;
        }
        if (wall.Count > 0)
            root.AddChild(new MeshInstance3D
            {
                Mesh = M(Mesh.PrimitiveType.Triangles, wall), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(col, z.Mode == ZoneConfine ? 0.22f : 0.14f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled },
            });
        var lineMat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col };
        root.AddChild(new MeshInstance3D { Mesh = M(Mesh.PrimitiveType.LineStrip, top), MaterialOverride = lineMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        root.AddChild(new MeshInstance3D { Mesh = M(Mesh.PrimitiveType.LineStrip, bottom), MaterialOverride = lineMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        if (!preview)
        {
            var c = z.Centre();
            root.AddChild(new Label3D
            {
                Text = $"{z.Name}\n{(z.Mode == ZoneConfine ? "confine zone" : "edit zone")}", Position = new Vector3(c.X, Mathf.Max(maxH, SampleTerrain(c.X, c.Y)) + above + 6f, c.Y),
                FontSize = 36, PixelSize = 0.0012f, FixedSize = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = col, OutlineSize = 8, NoDepthTest = true, RenderPriority = 110, OutlineRenderPriority = 109,
            });
        }
    }

    void CoopZonesDrawMinimap()
    {
        if (!CoopActive || !_coopZonesShow || _heightSize <= 0 || _mmOverlay == null) return;
        var font = ThemeDB.FallbackFont;
        void One(CoopZone z, bool preview)
        {
            var o = z.Outline();
            if (o.Length < 2) return;
            var px = o.Select(q => MmPx(new Vector3(q.X, 0, q.Y))).ToList();
            if (!(preview && z.Shape == ZonePoly)) px.Add(px[0]);
            var col = preview ? Colors.White : z.Col;
            if (!preview && z.Shape != ZonePoly) _mmOverlay.DrawColoredPolygon(px.Take(px.Count - 1).ToArray(), new Color(col, 0.13f));
            _mmOverlay.DrawPolyline(px.ToArray(), col, 2f);
            if (preview) return;
            var c = MmPx(new Vector3(z.Centre().X, 0, z.Centre().Y));
            _mmOverlay.DrawStringOutline(font, c + new Vector2(-30, 4), z.Name, HorizontalAlignment.Left, -1, 11, 3, new Color(0, 0, 0, 0.9f));
            _mmOverlay.DrawString(font, c + new Vector2(-30, 4), z.Name, HorizontalAlignment.Left, -1, 11, col);
        }
        foreach (var z in _coopZones) One(z, false);
        var pv = CoopZoneDrawPreview();
        if (pv != null) One(pv, true);
    }

    // ---------------------------------------------------------------- saved with the map (Rust Build data)
    // MapExt.cs hooks: <coopZones> with every zone (players by name, roles) when "Save zones with the map" is on.
    int CoopZonesWriteXml(XElement root)
    {
        if (!_coopZonesSave || _coopZones.Count == 0 || _coopClient) return 0;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var e = new XElement("coopZones");
        foreach (var z in _coopZones)
        {
            var ze = new XElement("zone", new XAttribute("id", z.Id), new XAttribute("name", z.Name), new XAttribute("shape", ZoneShapeNames[z.Shape]), new XAttribute("mode", z.Mode == ZoneConfine ? "confine" : "edit"),
                new XAttribute("color", z.Col.ToHtml(false)), new XAttribute("radius", z.Radius.ToString(ci)), new XAttribute("editors", z.Editors), new XAttribute("viewers", z.Viewers));
            foreach (var p in z.Pts) ze.Add(new XElement("p", new XAttribute("x", p.X.ToString(ci)), new XAttribute("z", (-p.Y).ToString(ci))));   // Unity x/z like the rest of the file
            foreach (var n in z.Names) ze.Add(new XElement("player", n));
            e.Add(ze);
        }
        root.Add(e);
        return 1;
    }

    void CoopZonesLoadXml(XElement root)
    {
        if (_coopClient) return;   // a joined editor gets the host's zones in the Zones message
        _coopZones.Clear();
        var e = root?.Element("coopZones");
        if (e != null)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            float F(XAttribute a) => a != null && float.TryParse(a.Value, System.Globalization.NumberStyles.Float, ci, out var f) ? f : 0f;
            foreach (var ze in e.Elements("zone"))
            {
                var z = new CoopZone
                {
                    Id = (int)F(ze.Attribute("id")), Name = (string)ze.Attribute("name") ?? "Zone", Shape = (byte)System.Math.Max(0, System.Array.IndexOf(ZoneShapeNames, (string)ze.Attribute("shape"))),
                    Mode = (string)ze.Attribute("mode") == "confine" ? ZoneConfine : ZoneEdit, Radius = F(ze.Attribute("radius")),
                    Editors = (string)ze.Attribute("editors") == "true", Viewers = (string)ze.Attribute("viewers") == "true",
                };
                try { z.Col = Color.FromHtml((string)ze.Attribute("color") ?? "4dccff"); } catch { }
                foreach (var p in ze.Elements("p")) z.Pts.Add(new Vector2(F(p.Attribute("x")), -F(p.Attribute("z"))));
                foreach (var n in ze.Elements("player")) z.Names.Add(n.Value.Trim().ToLowerInvariant());
                if (ZoneValid(z) && !_coopZones.Any(q => q.Id == z.Id)) _coopZones.Add(z);
            }
            _coopZonesSave = true;
        }
        _coopZoneNext = _coopZones.Count > 0 ? _coopZones.Max(z => z.Id) + 1 : 1;
        if (_coopHost) CoopHostZonesChanged(); else CoopZonesChangedLocal();
        if (_coopZones.Count > 0) GD.Print($"[coop] {_coopZones.Count} zone(s) loaded with the map");
    }
}
