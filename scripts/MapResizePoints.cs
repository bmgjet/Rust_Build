using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Resize (Scale) and Crop: everything with a place on the map that ResizeMap itself does not move. The routes kept in the
// map's data (cargo, Bradley, CH47, patrols, crate events and their landing points), camera paths, cargo stops, markers,
// co-op zones, dig areas, prefabs that are not shown and the records kept as read.
// u = the new Unity x, z of an old one. Result: sets the new (true) or the old (false) state; one undo step with the resize.
public partial class Main
{
    Action<bool> MapResizePoints(Func<float, float, (float x, float z)> u, int newSize)
    {
        var set = new List<Action<bool>>();
        VD V(VD v) { if (v == null) return null; var (x, z) = u(v.x, v.z); return new VD(x, v.y, z); }
        Vector3 G(Vector3 p) { var (x, z) = u(p.X, -p.Z); return new Vector3(x, p.Y, -z); }

        // prefabs of the file without a live instance
        if (_world.prefabs != null)
        {
            var live = new HashSet<int>(instances.Select(i => i.MapIndex));
            for (int i = 0; i < _world.prefabs.Count; i++)
            {
                var p = _world.prefabs[i];
                if (p?.position == null || live.Contains(i)) continue;
                VD old = p.position, now = V(old);
                set.Add(n => p.position = n ? now : old);
                float h = newSize * 0.5f + 0.001f; int ix = i;
                if (Mathf.Abs(now.x) > h || Mathf.Abs(now.z) > h) set.Add(n => { if (n) deletedMapIndices.Add(ix); });   // cut off (undo puts the whole set back)
            }
        }

        // routes of the map's data (the plain paths are moved by ResizeMap)
        var plain = new HashSet<object>(_world.paths ?? new(), ReferenceEqualityComparer.Instance);
        var vizes = new HashSet<PathViz>(_pathVizes.Concat(_apcVizes)); if (_oceanViz != null) vizes.Add(_oceanViz);
        foreach (var pv in vizes)
        {
            if (pv?.Data?.nodes == null || plain.Contains(pv.Data)) continue;
            var d = pv.Data; var old = d.nodes; var now = old.Select(V).ToArray();
            set.Add(n => d.nodes = n ? now : old);
            if (pv.InterestNodesRaw == null) continue;
            var iOld = PedInterest(pv).Select(x => new VD(x.x, x.y, x.z)).ToList(); var iNew = iOld.Select(V).ToList();
            set.Add(n =>
            {
                var l = PedInterest(pv); l.Clear(); l.AddRange((n ? iNew : iOld).Select(x => new VD(x.x, x.y, x.z)));
                pv.InterestNodesRaw = new XElement("interestNodes", l.Select(VdEl));
            });
        }
        foreach (var e in _cev.Values)
        {
            VD old = e.CratePos, now = V(old);
            set.Add(n => { e.CratePos = n ? now : old; e.Sig = null; });
        }
        foreach (var r in _io)   // the door a card reader opens is named by its place
        {
            var d = (r.door ?? "").Split('|');
            if (d.Length != 4 || !float.TryParse(d[1], System.Globalization.NumberStyles.Float, InvCulture, out float dx) || !float.TryParse(d[3], System.Globalization.NumberStyles.Float, InvCulture, out float dz)) continue;
            var (nx, nz) = u(dx, dz);
            string old = r.door, now = $"{d[0]}|{nx.ToString("R", InvCulture)}|{d[2]}|{nz.ToString("R", InvCulture)}";
            set.Add(n => { foreach (var x in _io) if (x.door == (n ? old : now)) x.door = n ? now : old; });
        }

        // Rust Build data
        if (_cinPaths.Count > 0)
        {
            var old = CinSnap(); var now = CinSnap(); int cur = _cinCur;
            foreach (var p in now)
            {
                p.Target = G(p.Target);
                foreach (var x in p.Nodes) { x.Pos = G(x.Pos); x.LookPt = G(x.LookPt); }
            }
            set.Add(n => CinRestore(n ? now : old, cur));
        }
        if (_ca.Stops.Count + _ca.Areas.Count > 0)
        {
            var old = _ca.Clone(); var now = _ca.Clone();
            foreach (var s in now.Stops) (s.X, s.Z) = u(s.X, s.Z);
            foreach (var a in now.Areas) (a.X, a.Z) = u(a.X, a.Z);
            set.Add(n => CaSet(n ? now : old));
        }
        foreach (var m in _markers)
        {
            int id = m.Id; var old = (x: m.X, z: m.Z); var now = u(m.X, m.Z);
            set.Add(n => { foreach (var k in _markers) if (k.Id == id) (k.X, k.Z) = n ? now : old; });
        }
        // markers on the part that is cut off go (camera paths, cargo stops and co-op zones may lie outside the map)
        var gone = _markers.Select((m, at) => (m, at)).Where(t => { var (x, z) = u(t.m.X, t.m.Z); return Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) > newSize * 0.5f + 0.001f; }).Select(t => (m: t.m.Clone(), t.at)).ToList();
        if (gone.Count > 0) set.Add(n =>
        {
            if (n) _markers.RemoveAll(k => gone.Any(g => g.m.Id == k.Id));
            else foreach (var (m, at) in gone) _markers.Insert(Math.Min(at, _markers.Count), m.Clone());
        });
        if (_markers.Count > 0) set.Add(_ => MarkersRedraw());
        foreach (var z in _coopZones)
        {
            int id = z.Id; var old = z.Pts.ToList(); var now = old.Select(p => { var (x, y) = u(p.X, -p.Y); return new Vector2(x, -y); }).ToList();
            set.Add(n => { foreach (var k in _coopZones) if (k.Id == id) k.SetPts(n ? now : old); });
        }
        if (_coopZones.Count > 0) set.Add(_ => { _coopZoneVer++; CoopZonesChangedLocal(); });
        if (_digAreas.Any(a => a.Mask != null) && _digRes > 1)
        {
            int or = _digRes, nr = Math.Clamp((int)Math.Round(newSize / 4f), 64, 1024); float os = _digSize;
            // where the new cells come from: u is linear, so two points give its inverse
            var (x0, z0) = u(0f, 0f); float k = u(1000f, 0f).x / 1000f - x0 / 1000f, nc = newSize / (float)nr, oc = os / or;
            int From(int i, float o) => (int)Math.Floor(((-newSize * 0.5f + (i + 0.5f) * nc - o) / k + os * 0.5f) / oc);
            var masks = new Dictionary<int, (byte[] old, byte[] now)>();
            foreach (var a in _digAreas.Where(a => a.Mask != null))
            {
                var nm = new byte[nr * nr];
                for (int r = 0; r < nr; r++)
                {
                    int sr = From(r, z0); if (sr < 0 || sr >= or) continue;
                    for (int c = 0; c < nr; c++) { int sc = From(c, x0); if (sc >= 0 && sc < or) nm[r * nr + c] = a.Mask[sr * or + sc]; }
                }
                masks[a.Id] = (a.Mask, nm);
            }
            set.Add(n =>
            {
                foreach (var a in _digAreas) a.Mask = masks.TryGetValue(a.Id, out var m) ? (n ? m.now : m.old) : null;
                _digRes = n ? nr : or; _digSize = n ? newSize : os; _digVer++; _digUiDirty = true;
            });
        }

        // records whose prefab is not on this PC
        void Attr(XElement e, string name, string now) { string old = (string)e.Attribute(name); set.Add(n => e.SetAttributeValue(name, n ? now : old)); }
        foreach (var e in _extUnmatched.Concat(_bsUnmatched).Concat(_uwUnmatched).Concat(_boats.Values.SelectMany(b => b.Unresolved)))
        {
            if (e.Attribute("x") is not XAttribute ax || e.Attribute("z") is not XAttribute az) continue;
            var (nx, nz) = u(PF(ax), PF(az));
            Attr(e, "x", nx.ToString("R", InvCulture)); Attr(e, "z", nz.ToString("R", InvCulture));
            if (e.Attribute("hash") != null && uint.TryParse((string)e.Attribute("id"), out uint id)) Attr(e, "hash", ExtHash(id, nx, PF(e.Attribute("y")), nz).ToString());
        }
        foreach (var p in _blockUnresolved.Select(b => b.Element("prefabData")?.Element("position")).Where(p => p != null))
        {
            float F1(string n) => float.TryParse(p.Element(n)?.Value, System.Globalization.NumberStyles.Float, InvCulture, out float f) ? f : 0f;
            var (nx, nz) = u(F1("x"), F1("z")); string ox = p.Element("x")?.Value, oz = p.Element("z")?.Value;
            set.Add(n => { p.SetElementValue("x", n ? MonoFloat(nx) : ox); p.SetElementValue("z", n ? MonoFloat(nz) : oz); });
        }

        return now =>
        {
            foreach (var s in set) s(now);
            _oceanDirty = _apcDirty = true;
            foreach (var pv in vizes) if (pv?.Data?.nodes != null && pv.Mesh != null && GodotObject.IsInstanceValid(pv.Mesh)) RebuildPathViz(pv);
        };
    }
}
