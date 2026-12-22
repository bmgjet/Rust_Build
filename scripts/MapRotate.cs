using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Rotate Map 90°. Everything with a place on the map is turned in the open map first (prefabs, models, boats, blocks, paths,
// NPCs, vehicles, IO, AI zones, patrols, routes, crate events, dig areas, camera paths, cargo stops, markers, co-op zones,
// custom topology, the records kept as read), then the normal save writes it to a temporary file. So the data that finds
// its prefab by place (signs, skins, groups…) still finds it. Only the terrain grids are turned in that file, and the map
// is built again from it. Not undoable (rotate back instead).
public partial class Main
{
    void RotateMap(bool cw)
    {
        if (_world == null) { GD.Print("[rotate] no map loaded"); return; }
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rustbuild_rotate_{System.Environment.ProcessId}.map");
        ShowLoading("Rotating map…");
        MapRotateObjects(cw);
        WorldData w = null;
        try { if (SaveTo(tmp)) w = WorldFile.Load(tmp, out _, out _); }
        catch (Exception e) { GD.PrintErr($"[rotate] {e.Message}"); }
        foreach (var f in new[] { tmp, tmp + "_cctv_ids.txt" }) try { System.IO.File.Delete(f); } catch { }
        if (w == null)
        {
            MapRotateObjects(!cw);   // as it was
            HideLoading();
            Notify("The map could not be rotated (see the log). Nothing was changed.", LogError);
            return;
        }
        RotateWorldData(w, cw);
        ReloadFromWorld(w, MapFile);
        HideLoading();
        GD.Print($"[rotate] map rotated {(cw ? "CW" : "CCW")} 90°");
    }

    void MapRotateObjects(bool cw)
    {
        var turn = new Basis(Vector3.Up, cw ? -Mathf.Pi * 0.5f : Mathf.Pi * 0.5f);
        (float x, float z) U(float x, float z) => cw ? (z, -x) : (-z, x);   // Unity x, z
        Vector3 G(Vector3 p) => cw ? new Vector3(-p.Z, p.Y, p.X) : new Vector3(p.Z, p.Y, -p.X);
        Vector3 Euler(float x, float y, float z) => GodotQuatToUnityEuler(new Quaternion(turn) * UnityEulerToGodot(x, y, z));
        var seen = new HashSet<VD>(ReferenceEqualityComparer.Instance);
        void Pos(VD v) { if (v != null && seen.Add(v)) (v.x, v.z) = U(v.x, v.z); }
        void Rot(VD v) { if (v != null && seen.Add(v)) { var e = Euler(v.x, v.y, v.z); v.x = e.X; v.y = e.Y; v.z = e.Z; } }
        void Pd(PrefabData p) { if (p != null) { Pos(p.position); Rot(p.rotation); } }

        // stored and placed prefabs
        if (_world.prefabs != null) foreach (var p in _world.prefabs) Pd(p);
        foreach (var i in instances) Pd(i.Orig);
        foreach (var (i, xf) in instances.Where(i => InstAlive(i) && i.Node.IsInsideTree()).Select(i => (i, i.Node.GlobalTransform)).ToList())
        {
            i.Node.GlobalTransform = new Transform3D(turn * xf.Basis, G(xf.Origin));
            if (_blockSrcXml.ContainsKey(i)) i.Modified = true;   // building blocks: not written as read
        }

        // paths and routes with their extra points
        if (_world.paths != null) foreach (var p in _world.paths) if (p?.nodes != null) foreach (var n in p.nodes) Pos(n);
        var vizes = new HashSet<PathViz>(_pathVizes.Concat(_apcVizes)); if (_oceanViz != null) vizes.Add(_oceanViz);
        foreach (var pv in vizes)
        {
            if (pv?.Data?.nodes != null) foreach (var n in pv.Data.nodes) Pos(n);
            if (pv?.InterestNodesRaw == null) continue;
            var pts = PedInterest(pv);
            foreach (var n in pts) Pos(n);
            pv.InterestNodesRaw = new XElement("interestNodes", pts.Select(VdEl));
        }
        foreach (var e in _cev.Values) { Pos(e.CratePos); Rot(e.CrateRot); }
        _oceanDirty = _apcDirty = true;

        // entities
        foreach (var n in _npc) (n.ux, n.uz) = U(n.ux, n.uz);
        foreach (var v in _vehicle)
        {
            (v.ux, v.uz) = U(v.ux, v.uz);
            var e = Euler(v.rotX, v.rotY, v.rotZ); v.rotX = e.X; v.rotY = e.Y; v.rotZ = e.Z;
        }
        foreach (var r in _io)
        {
            (r.ux, r.uz) = U(r.ux, r.uz);
            foreach (var c in r.inputs.Concat(r.outputs)) if (c != null) (c.x, c.z) = U(c.x, c.z);
            var d = (r.door ?? "").Split('|');
            if (d.Length == 4 && float.TryParse(d[1], System.Globalization.NumberStyles.Float, InvCulture, out float dx) && float.TryParse(d[3], System.Globalization.NumberStyles.Float, InvCulture, out float dz))
            {
                var (nx, nz) = U(dx, dz);
                r.door = $"{d[0]}|{nx.ToString("R", InvCulture)}|{d[2]}|{nz.ToString("R", InvCulture)}";
            }
        }
        if (_npc.Count > 0) _npcDirty = true;
        if (_vehicle.Count > 0) _vehicleDirty = true;
        if (_io.Count > 0) _ioDirty = true;

        // AI zones (Godot yaw)
        float yaw = cw ? -90f : 90f;
        foreach (var z in _az)
        {
            z.Pos = G(z.Pos); z.Yaw = Mathf.Wrap(z.Yaw + yaw, -180f, 180f);
            foreach (var p in z.Moves.Concat(z.Covers)) { p.P = G(p.P); p.Yaw = Mathf.Wrap(p.Yaw + yaw, -180f, 180f); }
        }
        MapRotateRecords(U, Euler);

        // Rust Build data
        foreach (var p in _cinPaths)
        {
            p.Target = G(p.Target);
            foreach (var n in p.Nodes) { n.Pos = G(n.Pos); n.LookPt = G(n.LookPt); n.Dir = G(n.Dir); }
        }
        foreach (var s in _ca.Stops) (s.X, s.Z) = U(s.X, s.Z);
        foreach (var a in _ca.Areas) (a.X, a.Z) = U(a.X, a.Z);
        foreach (var m in _markers)
        {
            (m.X, m.Z) = U(m.X, m.Z);
            var e = Euler(m.Rx, m.Ry, m.Rz); m.Rx = e.X; m.Ry = e.Y; m.Rz = e.Z;
        }
        foreach (var z in _coopZones) for (int i = 0; i < z.Pts.Count; i++) { var p = z.Pts[i]; z.Pts[i] = cw ? new Vector2(-p.Y, p.X) : new Vector2(p.Y, -p.X); }
        if (_digRes > 1) foreach (var a in _digAreas) if (a.Mask != null) a.Mask = RotateBlob(a.Mask, _digRes, 1, cw);   // rows from the south, like the map file

        // custom topology is held with its rows from the north: the other way round
        foreach (var t in _customTopo)
        {
            var b = new byte[t.grid.Length * 4];
            Buffer.BlockCopy(t.grid, 0, b, 0, b.Length);
            b = RotateBlob(b, t.res, 4, !cw);
            Buffer.BlockCopy(b, 0, t.grid, 0, b.Length);
        }
        if (_customTopo.Count > 0) _customTopoDirty = true;

        // records whose prefab is not on this PC
        foreach (var e in _extUnmatched.Concat(_bsUnmatched).Concat(_uwUnmatched).Concat(_boats.Values.SelectMany(b => b.Unresolved)))
        {
            if (e.Attribute("x") is not XAttribute ax || e.Attribute("z") is not XAttribute az) continue;
            var (nx, nz) = U(PF(ax), PF(az));
            ax.Value = nx.ToString("R", InvCulture); az.Value = nz.ToString("R", InvCulture);
            if (e.Attribute("hash") != null && uint.TryParse((string)e.Attribute("id"), out uint id)) e.SetAttributeValue("hash", ExtHash(id, nx, PF(e.Attribute("y")), nz));
            if (e.Attribute("qw") == null) continue;
            var q = new Quaternion(-PF(e.Attribute("qx")), -PF(e.Attribute("qy")), PF(e.Attribute("qz")), PF(e.Attribute("qw")));   // Unity → Godot
            q = new Quaternion(turn) * q;
            e.SetAttributeValue("qx", (-q.X).ToString("R", InvCulture)); e.SetAttributeValue("qy", (-q.Y).ToString("R", InvCulture));
            e.SetAttributeValue("qz", q.Z.ToString("R", InvCulture)); e.SetAttributeValue("qw", q.W.ToString("R", InvCulture));
        }
        foreach (var p in _blockUnresolved.Select(b => b.Element("prefabData")).Where(p => p != null))
        {
            float V(XElement v, string n) => float.TryParse(v?.Element(n)?.Value, System.Globalization.NumberStyles.Float, InvCulture, out float f) ? f : 0f;
            void Set(XElement v, float x, float y, float z) { v.SetElementValue("x", MonoFloat(x)); v.SetElementValue("y", MonoFloat(y)); v.SetElementValue("z", MonoFloat(z)); }
            if (p.Element("position") is XElement pe) { var (nx, nz) = U(V(pe, "x"), V(pe, "z")); Set(pe, nx, V(pe, "y"), nz); }
            if (p.Element("rotation") is XElement re) { var e = Euler(V(re, "x"), V(re, "y"), V(re, "z")); Set(re, e.X, e.Y, e.Z); }
        }
    }

    // The entity records of the prefab / entity data block that are kept as read (MapShiftWindow.cs: the same records).
    void MapRotateRecords(Func<float, float, (float x, float z)> u, Func<float, float, float, Vector3> euler)
    {
        if (_pd?.Plain == null || _pd.Get(ProtectedData.Entities) is not byte[] before) return;
        try
        {
            var arr = PdJsonArray(before, out bool wrapped);
            if (arr == null) return;
            void Walk(JsonNode node)
            {
                if (node is not JsonObject o) return;
                if (PdProp(o, "Position") is JsonObject jp) { var p = PdVec(jp); var (x, z) = u(p.X, p.Z); PdSetProp(o, "Position", NpxVec(x, p.Y, z)); }
                if (PdProp(o, "Rotation") is JsonObject jr) { var r = PdVec(jr); var e = euler(r.X, r.Y, r.Z); PdSetProp(o, "Rotation", NpxVec(e.X, e.Y, e.Z)); }
                foreach (var list in new[] { "Children", "MovePoints", "CoverPoints" }) if (PdProp(o, list) is JsonArray ch) foreach (var c in ch) Walk(c);
            }
            foreach (var n in arr) Walk(n);
            string json = arr.ToJsonString(PdJsonOpts);
            if (wrapped) json = JsonValue.Create(json).ToJsonString(PdJsonOpts);
            PdSetBlock(_pd.Plain, ProtectedData.Entities, System.Text.Encoding.UTF8.GetBytes(json));
        }
        catch (Exception e) { GD.PrintErr($"[rotate] entity records not turned: {e.Message}"); }
    }
}
