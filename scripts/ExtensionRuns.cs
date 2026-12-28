using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using RustBuild.MapIO;

namespace RustBuild;

// "The server extension runs everything it can" (Tools > Utilities > Server Plugin…, saved with the map): from its 2.0.19 the
// extension has parts that only the server plugin did before. A map with this on gets the prefab / entity data block on every
// save (as NPC patrols do) and in it, next to what ExtensionData.cs always writes:
//   signs            a paintable or neon sign whose pictures are all still → an entity record with "Signage" (one PNG per
//                    texture; a picture that is only a link is written as the link). GIFs, photo frames and pumpkins stay with
//                    the plugin: the extension has no animation and paints the Signage class only.
//   building blocks  blocks with a building skin → "BuildingBlock" (grade, skin). Container colour and wallpaper stay with the
//                    plugin, it adds them to the block the extension spawned.
//   cargo stops      → ServerPaths cargo stops: the ship leaves the map's cargo path, docks at the stop for the server's
//                    cargoship.dock_time and goes on (once per stop, like a harbour). The time per stop, no-leave areas and
//                    sinking stay with the plugin.
// Entity sizes need nothing: the extension takes them from the map's prefab list.
// Block "rustbuild.ext" (its name is readable in a locked map too) lists the parts, so the plugin does not do them again. On a
// server without the extension the plugin puts the records back into the prefab list before the world is made and does it all.
public partial class Main
{
    bool _extensionRuns;

    sealed class ExtensionRunsOp : IUndoable
    {
        readonly Main m; readonly bool on;
        public string Label => on ? "server extension runs signs, skins, stops" : "server plugin runs signs, skins, stops";
        public ExtensionRunsOp(Main m, bool on) { this.m = m; this.on = on; }
        public void DoUndo() => m.ExtensionRunsApply(!on);
        public void DoRedo() => m.ExtensionRunsApply(on);
    }
    void ExtensionRunsApply(bool on) { _extensionRuns = on; _pbRuns?.SetPressedNoSignal(on); }
    public string ExtensionRunsSet(bool on)
    {
        if (_world == null) return "fail no map";
        if (_extensionRuns == on) return "ok";
        var op = new ExtensionRunsOp(this, on); op.DoRedo(); Push(op);
        return "ok";
    }

    // Hook (PdWriteBlob, first)
    void ExtensionRunsBeforeWrite()
    {
        if (!_extensionRuns || _pd != null || _pdCreate) return;
        _pdCreate = true;
        foreach (var c in _customTopo) if (c?.name != null) _pdTopoPlain.Add(c.name);
        GD.Print("[extdata] the map gets a prefab / entity data block: the server extension runs everything it can");
    }

    // record(path, position) = the Data of the entity record that replaces the prefab there (null: it stays a prefab)
    int ExtensionRunsSigns(System.Func<string, VectorData, JsonObject> record)
    {
        int n = 0;
        foreach (var (ins, rec) in _ext)
        {
            if (rec.Textures.Count == 0 || !InstAlive(ins) || !ins.Node.IsInsideTree() || !IsExtInst(ins)) continue;
            string path = InstPath(ins); var pi = PaintableInfo(path);
            if (pi == null || ExtKind(pi) is not ("signage" or "neon")) continue;
            if (rec.Textures.Any(t => t.Pending ? string.IsNullOrEmpty(t.Url) || t.Rot != 0f : t.Frames.Count != 1)) continue;
            int slots = System.Math.Max(pi.Sources.Count, rec.Textures.Max(t => t.Slot) + 1);
            if (record(path, ExtSavedPd(ins).position) is not JsonObject d) continue;
            JsonArray urls = new(), images = new(), names = new();
            for (int s = 0; s < slots; s++)
            {
                var t = rec.Tex(s);
                urls.Add(t != null && t.Pending ? t.Url : null);
                images.Add(t != null && !t.Pending ? System.Convert.ToBase64String(t.Frames[0].Png) : null);
                names.Add(t?.Source ?? "");
            }
            d["Signage"] = new JsonObject { ["FrameCount"] = slots, ["Frames"] = urls, ["Images"] = images, ["ImageNames"] = names };
            n++;
        }
        return n;
    }

    int ExtensionRunsBlocks(System.Func<string, VectorData, JsonObject> record)
    {
        int n = 0;
        foreach (var (ins, r) in _bs)
        {
            if (!LiveServerBlocksIsEntityBlock(ins) || !ins.Node.IsInsideTree()) continue;
            if (record(InstPath(ins), ExtSavedPd(ins).position) is not JsonObject d) continue;
            d["BuildingBlock"] = new JsonObject { ["Grade"] = BlockGrade(ins), ["Skin"] = r.Skin };
            n++;
        }
        return n;
    }

    // Each stop as an approach: off the path 160 m before it, straight in, the dock, straight out. The ship sails the path from
    // its last point to its first.
    List<byte[]> ExtensionRunsStops(List<VectorData> path)
    {
        var res = new List<byte[]>();
        if (!_ca.On || path == null || path.Count < 3) return res;
        var p = path.Select(v => new Vector2(v.x, v.z)).Reverse().ToList();   // in sailing order, a loop
        int n = p.Count;
        Vector2 Walk(int seg, Vector2 at, float dist)   // along the loop from `at` on segment seg → seg + 1 (dist < 0: back)
        {
            for (int guard = 0; guard < n * 2; guard++)
            {
                var to = dist >= 0f ? p[(seg + 1) % n] : p[seg]; float d = at.DistanceTo(to);
                if (d >= Mathf.Abs(dist)) return d < 1e-3f ? at : at.MoveToward(to, Mathf.Abs(dist));
                at = to; dist -= Mathf.Sign(dist) * d; seg = ((dist >= 0f ? seg + 1 : seg - 1) + n) % n;
            }
            return at;
        }
        foreach (var s in _ca.Stops)
        {
            var at = new Vector2(s.X, s.Z); int best = -1; float bd = float.MaxValue; Vector2 on = at;
            for (int i = 0; i < n; i++)
            {
                var c = Geometry2D.GetClosestPointToSegment(at, p[i], p[(i + 1) % n]); float d = c.DistanceSquaredTo(at);
                if (d < bd) { bd = d; best = i; on = c; }
            }
            var dir = Walk(best, on, 60f) - Walk(best, on, -60f);
            if (dir.Length() < 1f) continue;
            dir = dir.Normalized();
            PdCargoNode Node(Vector2 v, float speed = -1f) => new() { Position = new VectorData(v.X, 0f, v.Y), MaxVelocity = speed };
            res.Add(PdProto.Write(new PdCargoStop
            {
                Nodes = { Node(Walk(best, on, -160f), 1f), Node(at - dir * 70f, 0.5f), Node(at, 0f), Node(at + dir * 100f, 1f) },   // speeds: part of the ship's 5 m/s on an approach
                DockPosition = new VectorData(at.X, 0f, at.Y), DockYaw = Mathf.PosMod(Mathf.RadToDeg(Mathf.Atan2(dir.X, dir.Y)), 360f),
            }));
        }
        return res;
    }
}
