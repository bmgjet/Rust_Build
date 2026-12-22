using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector3 = Godot.Vector3;
using PD = RustBuild.MapIO.PathData;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Per-map state that lives outside the World node (TeardownMap frees World, but these hang off Main or are plain
// collections): zip-line cables + their collider bodies, path-editor caches keyed by the old map's paths, the path
// draft of "Create New Path". Called from TeardownMap; zip lines are recomputed once the next map has finished loading.
public partial class Main
{
    ulong _zipBuiltWorld;

    void PathsMapReset()
    {
        if (_zipRoot != null && IsInstanceValid(_zipRoot)) _zipRoot.QueueFree();
        _zipRoot = null;
        if (_zipPhysRoot != null && IsInstanceValid(_zipPhysRoot)) _zipPhysRoot.QueueFree();
        _zipPhysRoot = null; _zipBodies.Clear(); _zipResults.Clear(); _zipDirty = false; _zipBuiltWorld = 0;
        _pedInterestNodes.Clear(); _pedSel.Clear(); _pedSelPath = null; _pedInterest = -1; _pedIntPath = null; _pedLabelPath = null; _pedMarkPath = null;
        _pedBefore = null; _pedDrag = false; _pedInterestBefore = null; _pedLastOp = null; _pathTerrainEditLastProp = null;
        if (_pedGizmo != null && IsInstanceValid(_pedGizmo)) _pedGizmo.Visible = false;
        if (_newPathMode) { _newPathMode = false; _draftMesh = null; _draftNodes = null; }   // the draft mesh lived under World
        _wiresRoot = null; _wiresHash = 0; _wiresSig = null; _cableMats.Clear(); _cableParams.Clear();   // materials were purged with the map
        if (_pedMsg != null && IsInstanceValid(_pedMsg)) _pedMsg.Text = "";
        CargoAdvMapReset();   // CargoAdvanced.cs
    }

    // Zip lines are per map: rebuild them for the new map once loading has finished (TeardownMap dropped the old cables).
    void PathsMapTick()
    {
        if (!_zipOn || world == null || !IsInstanceValid(world) || MapLoading) return;
        ulong id = world.GetInstanceId();
        if (_zipBuiltWorld == id) return;
        _zipBuiltWorld = id;
        if (instances.Count > 0) ZipRefresh();
    }


    // "Create New Path" (click mode) finish for every type: standard defaults, next free "<Type> N" name, the real
    // road/rail/river mesh, cargo nodes at sea level (y = 0), an APC route gets an interest node at its centre (the game
    // needs ≥ 1). Returns false when there is no draft (the stock code then reports it).
    bool PathEdFinishDraft()
    {
        if (_draftNodes == null || _draftNodes.Count < 2 || _world == null) return false;
        string type = _newPathType;
        var nodes = _draftNodes.Select(n => new VD(n.x, type == "Ocean" ? 0f : n.y, n.z)).ToArray();
        if (_draftMesh != null && IsInstanceValid(_draftMesh)) _draftMesh.QueueFree();
        _draftMesh = null; _draftNodes = null; _newPathMode = false;
        if (type == "Ocean")
        {
            if (_oceanViz != null) { PedMsg("the map already has a cargo ship path (only one allowed) — selected it"); SelectPath(_oceanViz); UpdatePathStatus(); return true; }
            var opv = AddBlobPathViz(new PD { name = "Ocean path", spline = true, width = 6f, nodes = nodes }, 1, null, -1);
            _oceanViz = opv; _oceanDirty = true;
            Push(new BlobPathOp(this, opv, 1));
            SelectPath(opv);
            PedMsg($"created the cargo ship path ({nodes.Length} nodes at sea level)");
            return true;
        }
        if (type == "CH47") return Ch47FromDraft(nodes);   // Ch47Route.cs
        if (type == "NPC") return NpFromDraft(nodes);   // NpcPatrols.cs
        if (type == "APC")
        {
            float cx = nodes.Average(n => n.x), cz = nodes.Average(n => n.z);
            var near = nodes.OrderBy(n => (n.x - cx) * (n.x - cx) + (n.z - cz) * (n.z - cz)).First();
            var ip = new VD(near.x, HeightAt(near.x, -near.z), near.z);   // on the route, so it is inside the 10 m rule
            var apv = AddBlobPathViz(new PD { name = $"APC path {_apcVizes.Count}", spline = true, width = 3f, nodes = nodes }, 2, new System.Xml.Linq.XElement("interestNodes", VdEl(ip)), _apcVizes.Count);
            _apcVizes.Add(apv); _apcDirty = true;
            Push(new BlobPathOp(this, apv, 2));
            SelectPath(apv);
            PedMsg($"created '{apv.Data.name}' ({nodes.Length} nodes + 1 interest node)");
            return true;
        }
        var pd = PedDefaultPath(type);
        pd.nodes = nodes; pd.name = PedNextName(type);
        _world.paths.Add(pd);
        var pv = MakePathViz(pd, _world.paths.Count - 1);
        Push(new NewPathOp(this, pv));
        SelectPath(pv);
        PedMsg($"created '{pd.name}' ({nodes.Length} nodes)");
        UpdatePathStatus();
        return true;
    }
}
