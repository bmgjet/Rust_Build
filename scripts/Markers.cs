using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using RustBuild.MapIO;

namespace RustBuild;

// Named prefabs and markers (B9 of the MCP wishlist): points a layout tool outside the editor can read, such as a
// DungeonCrawler converter's player starts, NPC waypoints and spawn spots, and "the boss door".
//
// Why: the editor had group names but no way to name one prefab and no points that aren't prefabs. A placeholder prefab
// used as a point ends up in the real map, so it has to be one the game neither spawns nor draws.
//
// How it is kept, following RustEdit, which keeps object names and its empty objects in its own scene file and leaves the
// game map alone:
//  - Names: <names><n index="12" id="72949757">boss_door</n></names> in the RustBuild data blob, keyed like <group>
//    (the prefab's index in the saved prefab list plus its prefab id), so any prefab can be named, static or entity, and
//    two prefabs at one spot stay apart.
//  - Markers: <markers><m id name tag x y z rx ry rz/></markers> in the same blob, in Unity space, like <digareas> and the
//    CH47 points. Nothing goes into the game's prefab list.
// Names are not unique: waypoint chains share a prefix (wp_1, wp_2), so a repeated name is allowed and the tools warn about
// it. Not synced in co-op yet and not drawn in the hierarchy: the AI assistant's tools are the way to make and move them.
public partial class Main
{
    sealed class MarkerRec
    {
        public int Id; public string Name = "", Tag = ""; public float X, Y, Z, Rx, Ry, Rz;   // Unity space, euler degrees
        public MarkerRec Clone() => (MarkerRec)MemberwiseClone();
    }

    readonly List<MarkerRec> _markers = new();
    readonly Dictionary<Inst, string> _prefabNames = new();
    Node3D _markersRoot;

    // Map clear hook: names and markers belong to one map.
    void MarkersReset()
    {
        _markers.Clear(); _prefabNames.Clear();
        if (_markersRoot != null && IsInstanceValid(_markersRoot)) _markersRoot.QueueFree();
        _markersRoot = null;
    }

    int MarkerNextId() => _markers.Count == 0 ? 1 : _markers.Max(m => m.Id) + 1;

    string PrefabName(Inst ins) => ins != null && _prefabNames.TryGetValue(ins, out var n) ? n : null;

    // ---------------------------------------------------------------- undo
    sealed class PrefabNameOp : IUndoable
    {
        readonly Main m; readonly List<(Inst ins, string before, string after)> edits; readonly string label;
        public string Label => label;
        public PrefabNameOp(Main m, List<(Inst, string, string)> edits, string label) { this.m = m; this.edits = edits; this.label = label; }
        public void DoUndo() { foreach (var (i, b, _) in edits) m.PrefabNameSet(i, b); }
        public void DoRedo() { foreach (var (i, _, a) in edits) m.PrefabNameSet(i, a); }
    }

    void PrefabNameSet(Inst ins, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) _prefabNames.Remove(ins); else _prefabNames[ins] = name.Trim();
    }

    // One undo step for a change to the marker list: a snapshot before and after, as vehicles and NPC spawners do.
    void MarkersPush(string label, List<MarkerRec> before)
    {
        Push(new EntityOp<MarkerRec>(label, _markers, before, _markers.Select(x => x.Clone()).ToList(), MarkersRedraw));
        MarkersRedraw();
    }

    List<MarkerRec> MarkersSnapshot() => _markers.Select(x => x.Clone()).ToList();

    // ---------------------------------------------------------------- drawing
    // A small diamond with an arrow along the marker's facing and its name above, coloured by tag. They are on the gizmo
    // render layer, so View ▸ Show Gizmos hides them, as it hides the other editor overlays.
    static Color MkColor(string tag)
    {
        switch ((tag ?? "").Trim().ToLowerInvariant())
        {
            case "spawn": return new Color(0.35f, 0.95f, 0.4f);
            case "waypoint": return new Color(0.35f, 0.7f, 1f);
            case "npc": return new Color(1f, 0.4f, 0.35f);
            case "": return new Color(0.95f, 0.85f, 0.3f);
        }
        uint h = 2166136261;
        foreach (char ch in tag.ToLowerInvariant()) h = (h ^ ch) * 16777619;
        return Color.FromHsv((h % 360) / 360f, 0.6f, 0.95f);
    }

    void MarkersRedraw()
    {
        if (world == null || !IsInstanceValid(world)) return;
        if (_markersRoot == null || !IsInstanceValid(_markersRoot) || _markersRoot.GetParent() != world)
        {
            if (_markersRoot != null && IsInstanceValid(_markersRoot)) _markersRoot.QueueFree();
            _markersRoot = new Node3D { Name = "Markers" };
            world.AddChild(_markersRoot);
        }
        foreach (var c in _markersRoot.GetChildren()) { _markersRoot.RemoveChild(c); c.QueueFree(); }
        foreach (var m in _markers)
        {
            var col = MkColor(m.Tag);
            var mat = new StandardMaterial3D { AlbedoColor = col, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
            var n = new Node3D { Name = "Marker" + m.Id, Transform = new Transform3D(new Basis(UnityEulerToGodot(m.Rx, m.Ry, m.Rz)), McpG(m.X, m.Y, m.Z)) };
            var diamond = new MeshInstance3D { Mesh = new BoxMesh { Size = Vector3.One * 0.45f, Material = mat }, Position = new Vector3(0, 0.45f, 0), Layers = GizmoLayer, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            diamond.Rotation = new Vector3(Mathf.Pi / 4f, 0f, Mathf.Pi / 4f);
            var arrow = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.08f, 0.08f, 0.9f), Material = mat }, Position = new Vector3(0, 0.45f, -0.6f), Layers = GizmoLayer, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            var label = new Label3D
            {
                Text = string.IsNullOrEmpty(m.Tag) ? m.Name : $"{m.Name} ({m.Tag})", Position = new Vector3(0, 1.2f, 0), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
                FixedSize = true, PixelSize = 0.0012f, FontSize = 28, OutlineSize = 6, Modulate = col, NoDepthTest = true, Layers = GizmoLayer,
            };
            n.AddChild(diamond); n.AddChild(arrow); n.AddChild(label);
            _markersRoot.AddChild(n);
        }
    }

    // ---------------------------------------------------------------- saved with the map (RustBuild data blob)
    // WriteMapExtBlob hook. indexOf: a saved prefab's index in the saved prefab list (as groups use).
    int MarkersWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        int n = 0;
        var names = new XElement("names");
        foreach (var (ins, name) in _prefabNames)
        {
            if (!InstAlive(ins) || string.IsNullOrWhiteSpace(name)) continue;
            int k = indexOf(ExtSavedPd(ins));
            if (k < 0) continue;
            names.Add(new XElement("n", new XAttribute("index", k), new XAttribute("id", ins.Id), name));
        }
        if (names.HasElements) { root.Add(names); n++; }
        if (_markers.Count > 0)
        {
            var ms = new XElement("markers");
            foreach (var m in _markers)
                ms.Add(new XElement("m", new XAttribute("id", m.Id), new XAttribute("name", m.Name ?? ""), new XAttribute("tag", m.Tag ?? ""),
                    new XAttribute("x", F(m.X)), new XAttribute("y", F(m.Y)), new XAttribute("z", F(m.Z)),
                    new XAttribute("rx", F(m.Rx)), new XAttribute("ry", F(m.Ry)), new XAttribute("rz", F(m.Rz))));
            root.Add(ms); n++;
        }
        if (n > 0) GD.Print($"[markers] wrote {names.Elements().Count()} prefab name(s), {_markers.Count} marker(s)");
        return n;
    }

    // LoadMapExt hook (byIndex = map index → placed instance).
    void MarkersLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        _markers.Clear(); _prefabNames.Clear();
        int names = 0;
        foreach (var e in root?.Element("names")?.Elements("n") ?? Enumerable.Empty<XElement>())
        {
            int k = (int)PF(e.Attribute("index"), -1);
            if (!byIndex.TryGetValue(k, out var ins)) continue;
            if (uint.TryParse((string)e.Attribute("id"), out uint id) && id != ins.Id) continue;
            string nm = ((string)e ?? "").Trim();
            if (nm.Length == 0) continue;
            _prefabNames[ins] = nm; names++;
        }
        foreach (var e in root?.Element("markers")?.Elements("m") ?? Enumerable.Empty<XElement>())
            _markers.Add(new MarkerRec
            {
                Id = (int)PF(e.Attribute("id"), MarkerNextId()), Name = (string)e.Attribute("name") ?? "", Tag = (string)e.Attribute("tag") ?? "",
                X = PF(e.Attribute("x")), Y = PF(e.Attribute("y")), Z = PF(e.Attribute("z")), Rx = PF(e.Attribute("rx")), Ry = PF(e.Attribute("ry")), Rz = PF(e.Attribute("rz")),
            });
        MarkersRedraw();
        if (names > 0 || _markers.Count > 0) GD.Print($"[markers] loaded {names} prefab name(s), {_markers.Count} marker(s)");
    }
}
