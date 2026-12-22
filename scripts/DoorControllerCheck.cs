using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;
using Vector2 = Godot.Vector2;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Door controller placement check (DoorManipulator.FindDoor: the nearest Door entity within 1 m, the other editor's
// "Is Valid Placement"), and the kinetic part of the play mode IO simulation: wheel switches (WheelSwitch) feed the
// sliding blast door (SlidingProgressDoor: stored energy 0..energyForOpen lerps doorObject between closedPosition
// and openPosition; without energy for 0.333 s it rolls back at energyForOpen / secondsToClose and turns the wheel back).
public partial class Main
{
    sealed class SimKin
    {
        public Node3D DoorObj; public Vector3 Closed, Open; public float Stored, EnergyForOpen = 1f, SecToClose = 1f, LastEnergy = -9f;
        public bool Manual; public float ManualTarget;
        public float Rot, HoldT, RotSpeed = 90f, KPerSec = 1f; public bool Turning;
        public Node3D Wheel, Cog; public Transform3D WheelRest, CogRest; public AnimDoor Skin;
    }

    readonly List<(Node3D host, GameObject go)> _ioWheels = new();
    readonly List<Node3D> _simBoneNodes = new();
    static readonly HashSet<string> WheelGoNames = new(StringComparer.OrdinalIgnoreCase) { "interactive_wheel", "wtp_interactive_wheel" };
    float _simTime;

    // The wheel switch's IOEntity is not in the client bundles (its components don't load): give it the server's slots.
    IODef IOFallbackDef(string path)
    {
        var f = System.IO.Path.GetFileNameWithoutExtension(path ?? "");
        // A computer station is no IO entity (its power socket is a sub-entity the server spawns), but it has IO settings: the
        // cameras it starts with and Static. A definition without slots lets it have an IO record for them.
        if (f.StartsWith("computerstation.", StringComparison.OrdinalIgnoreCase) && (f.EndsWith(".deployed", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".static", StringComparison.OrdinalIgnoreCase)))
            return new IODef { Class = "ComputerStation", Fields = new System.Collections.Specialized.OrderedDictionary() };
        if (!WheelGoNames.Contains(f)) return null;
        var d = new IODef { Class = "WheelSwitch", Fields = new System.Collections.Specialized.OrderedDictionary { ["rotateSpeed"] = 90f, ["kineticEnergyPerSec"] = 1f } };
        d.Inputs.Add(new IOSlotDef { Name = "Kinetic In", Type = 2, Handle = new Vector3(-0.35f, 0.9f, -0.1f) });
        d.Inputs.Add(new IOSlotDef { Name = "Power In", Type = 0, Handle = new Vector3(-0.35f, 0.6f, -0.1f) });
        d.Outputs.Add(new IOSlotDef { Name = "Kinetic Out", Type = 2, Handle = new Vector3(0.35f, 0.9f, -0.1f) });
        return d;
    }

    IOProto _wheelProto;
    IOProto WheelProto()
    {
        if (_wheelProto != null) return _wheelProto;
        var d = IOFallbackDef("interactive_wheel.prefab");
        return _wheelProto = new IOProto { Cls = d.Class, Kind = KWheel, F = d.Fields, InName = d.Inputs.Select(x => x.Name).ToArray(), InType = d.Inputs.Select(x => x.Type).ToArray(),
            OutName = d.Outputs.Select(x => x.Name).ToArray(), OutType = d.Outputs.Select(x => x.Type).ToArray(), Links = new (long, int)[d.Outputs.Count], InLinks = new (long, int)[d.Inputs.Count] };
    }

    // IOSimBuild hook: wheel switches are found by their animated GameObject; the door's IOSlot references point at
    // the wheel's (unloadable) IOEntity component, so every unresolved component id of the wheel maps to its node.
    void SimAddWheels(Dictionary<(Node3D, long), IOSimNode> byRoot, Dictionary<Node3D, IOSimNode> rootNodes)
    {
        _ioWheels.RemoveAll(e => !GodotObject.IsInstanceValid(e.host));
        var cand = _ioWheels.ToList();
        foreach (var ins in instances)   // wheels placed on the map (their root GameObject is not tagged)
            if (InstAlive(ins) && WheelGoNames.Contains(System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? "")) && !cand.Any(c => c.host == ins.Node || ins.Node.IsAncestorOf(c.host)))
                if (ResolveDataGo(InstPath(ins)) is GameObject wg) cand.Add((ins.Node, wg));
        foreach (var (host, go) in cand)
        {
            if (!host.IsInsideTree() || !host.IsVisibleInTree() || _simByHost.ContainsKey(host)) continue;
            var root = SimRootOf(host); if (root == null) continue;
            // monument wheels: the WheelSwitch sits on a parent GameObject and loads there — just rig its wheel
            IOSimNode up = null;
            for (Node q = host.GetParent(); q != null && q != world && up == null; q = q.GetParent())
                if (q is Node3D q3 && _simByHost.TryGetValue(q3, out var un) && un.Kind == KWheel) up = un;
            if (up != null) { if (up.K == null) SimWheelRig(up, host, go); continue; }
            var n = SimMake(WheelProto(), host, root);
            go.EnsureLinks();
            foreach (var cp in go.m_Components) if (!cp.TryGet<AssetStudio.Object>(out _)) byRoot[(root, cp.m_PathID)] = n;
            int d = 0; for (Node q = host; q != root && q != null; q = q.GetParent()) d++;
            if (d <= 1 && !rootNodes.ContainsKey(root)) rootNodes[root] = n;
            SimWheelRig(n, host, go);
        }
    }

    void SimWheelRig(IOSimNode n, Node3D host, GameObject go)
    {
        n.K = new SimKin { RotSpeed = IOF(n.P.F, "rotateSpeed", 90f), KPerSec = IOF(n.P.F, "kineticEnergyPerSec", 1f) };
        // the wheel's bones are empty transforms the prefab builder skips: add them so the skinned wheel can turn
        void Bones(GameObject g, Node3D nd)
        {
            foreach (var cg in GoChildren(g))
            {
                var nm = (cg.m_Name ?? "").ValidateNodeName();
                var cn = nd.GetNodeOrNull<Node3D>(nm);
                if (cn == null && cg.m_SkinnedMeshRenderer == null && cg.m_MeshFilter == null && cg.m_Transform != null)
                {
                    var t = cg.m_Transform; var lp = t.m_LocalPosition; var lr = t.m_LocalRotation; var ls = t.m_LocalScale;
                    var basis = new Basis(new Godot.Quaternion(-lr.X, -lr.Y, lr.Z, lr.W).Normalized()).ScaledLocal(new Vector3(ls.X, ls.Y, ls.Z));
                    cn = new Node3D { Name = nm, Transform = new Transform3D(basis, new Vector3(lp.X, lp.Y, -lp.Z)) };
                    nd.AddChild(cn); _simBoneNodes.Add(cn);
                }
                if (cn != null) Bones(cg, cn);
            }
        }
        try { Bones(go, host); } catch (Exception e) { GD.Print($"[iosim] wheel bones: {e.Message}"); }
        {
            var pairs = new List<(GameObject go, Node3D node)>();
            var map = AnimNodeMap(go, host, pairs);
            foreach (var (g, nd) in pairs)
            {
                if (g.m_Name == "wheel" && n.K.Wheel == null && nd != host) { n.K.Wheel = nd; n.K.WheelRest = nd.Transform; }
                else if (g.m_Name == "cog" && n.K.Cog == null) { n.K.Cog = nd; n.K.CogRest = nd.Transform; }
            }
            var skin = new AnimDoor { Host = host, Go = go, Loaded = true };
            BuildDoorSkins(skin, pairs);
            if (skin.Skins.Count > 0) n.K.Skin = skin;
            if (n.K.Wheel != null) _doorClosed.TryAdd(n.K.Wheel, n.K.WheelRest);
            if (n.K.Cog != null) _doorClosed.TryAdd(n.K.Cog, n.K.CogRest);
        }
    }

    // IOSimBuild hook: sliding doors read their prefab fields and find the moving part.
    void SimKinSetup()
    {
        _simTime = 0f;
        foreach (var n in _sim)
            if (n.Kind == KWheel && n.K == null && n.Host != null)
            {
                var go = n.Ins != null ? ResolveDataGo(InstPath(n.Ins)) : null;
                if (go != null) SimWheelRig(n, n.Host, go); else n.K = new SimKin();
            }
        foreach (var n in _sim)
        {
            if (n.Kind != KSlide || n.Host == null) continue;
            var k = n.K = new SimKin { EnergyForOpen = Mathf.Max(0.01f, IOF(n.P.F, "energyForOpen", 1f)), SecToClose = Mathf.Max(0.05f, IOF(n.P.F, "secondsToClose", 1f)) };
            var op = GetVec3(n.P.F, "openPosition", Vector3.Zero); var cl = GetVec3(n.P.F, "closedPosition", Vector3.Zero);
            k.Open = new Vector3(op.X, op.Y, -op.Z); k.Closed = new Vector3(cl.X, cl.Y, -cl.Z);
            string objName = null;
            try
            {
                if (n.P.MbObj != null && n.P.F?["doorObject"] is System.Collections.IDictionary dp)
                {
                    var pp = new PPtr<GameObject>(Convert.ToInt32(dp["m_FileID"]), Convert.ToInt64(dp["m_PathID"]), n.P.MbObj.assetsFile);
                    if (pp.TryGet(out var dgo)) objName = dgo.m_Name;
                }
            }
            catch { }
            objName ??= "interactive_garagedoor_static";
            k.DoorObj = n.Host.FindChild(objName.ValidateNodeName(), true, false) as Node3D;
            if (k.DoorObj == null)
                foreach (var ch in n.Host.GetChildren()) if (ch is Node3D c3 && c3.FindChildren("*", "MeshInstance3D", true, false).Count > 0) { k.DoorObj = c3; break; }
            if (k.DoorObj != null) _doorClosed.TryAdd(k.DoorObj, k.DoorObj.Transform);
        }
    }

    void SimKinClear()
    {
        foreach (var n in _sim)
            if (n.K?.Skin != null)
                foreach (var sk in n.K.Skin.Skins) if (GodotObject.IsInstanceValid(sk.Mi) && sk.Original != null) sk.Mi.Mesh = sk.Original;
        _simTime = 0f;
        foreach (var b in _simBoneNodes) if (GodotObject.IsInstanceValid(b)) b.QueueFree();
        _simBoneNodes.Clear();
        if (_simWireMi != null && GodotObject.IsInstanceValid(_simWireMi)) _simWireMi.QueueFree();
        _simWireMi = null;
    }

    IOSimNode SimWheelOf(IOSimNode door)
    {
        if (door.To.Length > 0 && door.To[0].n?.Kind == KWheel) return door.To[0].n;
        foreach (var f in door.From) if (f.n?.Kind == KWheel) return f.n;
        return null;
    }

    // ProgressDoor.IOInput: energy in; returns what is left over (all of it once the door is fully open)
    static float SimSlideAdd(IOSimNode door, float amount, float now)
    {
        var k = door.K; if (k == null || amount <= 0f) return amount;
        k.LastEnergy = now; k.Manual = false;
        k.Stored = Mathf.Clamp(k.Stored + amount, 0f, k.EnergyForOpen);
        return k.Stored >= k.EnergyForOpen ? amount : 0f;
    }

    // IOSimTick hook (10 Hz): WheelSwitch.RotateProgress / Powered and SlidingProgressDoor.ServerUpdate.
    void SimKinTick(float step)
    {
        _simTime += step;
        Vector3 pl = _player != null ? _player.GlobalPosition : _cam.GlobalPosition;
        foreach (var w in _sim)
        {
            if (w.Kind != KWheel || w.K == null) continue;
            var k = w.K;
            if (k.HoldT > 0f)
            {
                var wp = w.Pos;
                bool near = new Vector2(pl.X - wp.X, pl.Z - wp.Z).Length() <= 2.5f;
                if (KBHeld("play.interact") && near) k.HoldT = Mathf.Max(k.HoldT, 0.25f);
                k.HoldT -= step;
                if (!near) k.HoldT = 0f;
            }
            k.Turning = k.HoldT > 0f || (w.In.Length > 1 && w.In[1] > 0);
            if (!k.Turning) continue;
            float left = k.KPerSec * step;
            var door = w.To.Length > 0 ? w.To[0].n : null;
            if (door != null && door.Kind == KSlide) left = SimSlideAdd(door, left, _simTime);
            if (left <= 0f) k.Rot += step;
        }
        foreach (var d in _sim)
        {
            if (d.Kind != KSlide || d.K == null) continue;
            var k = d.K;
            if (k.Manual)
            {
                float rate = k.EnergyForOpen * step / k.SecToClose;
                k.Stored = Mathf.MoveToward(k.Stored, k.ManualTarget, rate);
                if (k.Stored == k.ManualTarget) k.Manual = false;
                k.LastEnergy = k.ManualTarget > 0f ? float.MaxValue : -9f;   // a manually opened door stays open
            }
            else if (_simTime > k.LastEnergy + 0.333f)
            {
                float b = k.EnergyForOpen * step / k.SecToClose, rem = Mathf.Min(k.Stored, b);
                k.Stored = Mathf.Clamp(k.Stored - rem, 0f, k.EnergyForOpen);
                if (rem > 0f) { var w = SimWheelOf(d); if (w?.K != null) w.K.Rot = Mathf.Max(0f, w.K.Rot - rem); }
            }
            if (k.DoorObj != null && GodotObject.IsInstanceValid(k.DoorObj))
            {
                var t = k.DoorObj.Transform;
                k.DoorObj.Transform = new Transform3D(t.Basis, k.Closed.Lerp(k.Open, k.Stored / k.EnergyForOpen));
                SyncBodiesUnder(k.DoorObj);
            }
        }
        foreach (var w in _sim)
        {
            if (w.Kind != KWheel || w.K == null) continue;
            var k = w.K;
            float ang = Mathf.DegToRad(k.Rot * k.RotSpeed);
            if (k.Wheel != null && GodotObject.IsInstanceValid(k.Wheel)) k.Wheel.Transform = k.WheelRest * new Transform3D(new Basis(Vector3.Up, ang), Vector3.Zero);
            if (k.Cog != null && GodotObject.IsInstanceValid(k.Cog)) k.Cog.Transform = k.CogRest * new Transform3D(new Basis(Vector3.Up, -ang * 2f), Vector3.Zero);
            if (k.Skin != null) { bool moved = k.Rot > 0f; k.Skin.Open = moved; ReskinDoor(k.Skin, !moved); }
        }
        // sirens / flashers / strobes pulse while powered
        foreach (var n in _sim)
            if (n.Kind == KLight && n.On && n.Light != null && GodotObject.IsInstanceValid(n.Light) && n.Light.Visible && n.Cls is "SirenLight" or "FlasherLight" or "StrobeLight")
                n.Light.LightEnergy = n.Cls == "StrobeLight" ? ((int)(_simTime * 8f) % 2 == 0 ? 4f : 0f) : 2.5f * (0.25f + 0.75f * Mathf.Abs(Mathf.Sin(_simTime * (n.Cls == "SirenLight" ? 4f : 7f))));
        if (_simWires) SimWiresDraw();
    }

    // ---- play mode overlay: every simulated wire, green while it carries power (kinetic: while the wheel turns) ----
    bool _simWires; MeshInstance3D _simWireMi; int _simWiresLit, _simWiresAll;
    void SimToggleWires()
    {
        _simWires = !_simWires;
        if (_simWires) SimWiresDraw(); else if (_simWireMi != null && GodotObject.IsInstanceValid(_simWireMi)) _simWireMi.Visible = false;
        PiToast(_simWires ? "Powered wires: on (green = power, red = none)" : "Powered wires: off");
    }

    void SimWiresDraw()
    {
        if (_simWireMi == null || !GodotObject.IsInstanceValid(_simWireMi))
        {
            _simWireMi = new MeshInstance3D { Name = "IOSimWires", Mesh = new ImmediateMesh(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, RenderPriority = 9 } };
            (_playRoot ?? (Node)world).AddChild(_simWireMi);
        }
        var im = (ImmediateMesh)_simWireMi.Mesh; im.ClearSurfaces();
        var cp = _cam.GlobalPosition; int lit = 0, all = 0;
        bool begun = false;
        foreach (var a in _sim)
        {
            if (a.Host == null || !GodotObject.IsInstanceValid(a.Host) || !a.Host.IsInsideTree()) continue;
            for (int s = 0; s < a.To.Length; s++)
            {
                var b = a.To[s].n; if (b == null || b.Host == null || !GodotObject.IsInstanceValid(b.Host) || !b.Host.IsInsideTree()) continue;
                if (!a.LightPosSet) { a.LightPos = SimBulbPos(a); a.LightPosSet = true; }
                if (!b.LightPosSet) { b.LightPos = SimBulbPos(b); b.LightPosSet = true; }
                if (a.LightPos.DistanceTo(cp) > 80f && b.LightPos.DistanceTo(cp) > 80f) continue;
                bool on = a.P.OutType[s] == 2 ? a.K?.Turning == true || (b.K != null && b.K.Stored > 0f && b.K.Stored < b.K.EnergyForOpen) : a.Out[s] > 0;
                var col = on ? new Color(0.2f, 1f, 0.3f) : new Color(0.9f, 0.2f, 0.15f);
                if (!begun) { im.SurfaceBegin(Mesh.PrimitiveType.Lines); begun = true; }
                // a few segments with the cable's sag
                var p0 = a.LightPos; var p1 = b.LightPos; float sag = Mathf.Min(0.03f * p0.DistanceTo(p1), 1f);
                for (int i = 0; i < 8; i++)
                {
                    float t0 = i / 8f, t1 = (i + 1) / 8f;
                    im.SurfaceSetColor(col); im.SurfaceAddVertex(p0.Lerp(p1, t0) + Vector3.Down * sag * 4f * t0 * (1 - t0));
                    im.SurfaceSetColor(col); im.SurfaceAddVertex(p0.Lerp(p1, t1) + Vector3.Down * sag * 4f * t1 * (1 - t1));
                }
                all++; if (on) lit++;
            }
        }
        if (begun) im.SurfaceEnd();
        _simWiresLit = lit; _simWiresAll = all;
        _simWireMi.Visible = true;
    }

    string SimKinState(IOSimNode n)
    {
        if (n.K == null) return "";
        if (n.Kind == KWheel)
        {
            var door = n.To.Length > 0 ? n.To[0].n : null;
            string d = door?.K != null ? $"door {100f * door.K.Stored / door.K.EnergyForOpen:F0}% open" : "not linked to a door";
            return (n.K.Turning ? "turning, " : "") + d;
        }
        float pct = 100f * n.K.Stored / n.K.EnergyForOpen;
        return pct <= 0.5f ? "closed" : pct >= 99.5f ? "open" : $"{pct:F0}% open";
    }

    string SimKinUseHint(IOSimNode n) => n.Kind == KSlide && SimWheelOf(n) == null ? (n.K != null && n.K.Stored > 0f ? "E: close (no wheel linked)" : "E: open (no wheel linked)") : n.Kind == KSlide ? "turn its wheel to open" : "";

    string SimKinUse(IOSimNode n)
    {
        if (n.K == null) return null;
        if (n.Kind == KWheel)
        {
            n.K.HoldT = 0.35f;
            var door = n.To.Length > 0 ? n.To[0].n : null;
            return door?.Kind == KSlide ? "turning the wheel (hold E)" : "the wheel isn't linked to a blast door";
        }
        if (SimWheelOf(n) != null) return "this blast door opens with its wheel";
        n.K.Manual = true; n.K.ManualTarget = n.K.Stored > 0f ? 0f : n.K.EnergyForOpen;
        return n.K.ManualTarget > 0f ? "blast door opening" : "blast door closing";
    }

    // ---- door controller: DoorManipulator.FindDoor (Vis.Entities within 1 m, nearest Door) ----
    readonly Dictionary<(SerializedFile, long), int> _doorLevel = new();
    int DoorLevelOf(GameObject go)
    {
        if (go == null) return -1;
        var key = (go.assetsFile, go.m_PathID);
        if (_doorLevel.TryGetValue(key, out int lv)) return lv;
        lv = -1;
        try
        {
            var g = go;
            for (int i = 0; i < 3 && g != null; i++, g = GoFather(g)) if (GoHasScript(g, "Door")) { lv = i; break; }
        }
        catch { }
        return _doorLevel[key] = lv;
    }

    struct DcHit { public Node3D Door, Anim; public float Dist; public string Name; }

    DcHit DcFindDoor(Vector3 p, Node3D exclude)
    {
        var best = new DcHit { Dist = float.MaxValue };
        if (world == null) return best;
        foreach (var (host, go) in _animHosts)
        {
            if (!GodotObject.IsInstanceValid(host) || !host.IsInsideTree() || !host.IsVisibleInTree()) continue;
            if (host.GlobalPosition.DistanceSquaredTo(p) > 64f) continue;
            if (exclude != null && (host == exclude || exclude.IsAncestorOf(host))) continue;
            if (!world.IsAncestorOf(host)) continue;
            int lv = DoorLevelOf(go); if (lv < 0) continue;
            Node3D ent = host;
            for (int i = 0; i < lv && ent?.GetParent() is Node3D par; i++) ent = par;
            if (ent == null) continue;
            float piv = ent.GlobalPosition.DistanceTo(p);
            bool inRange = piv <= 1f;
            if (!inRange)
                foreach (var mi in ent.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(ent as MeshInstance3D).Take(24))
                {
                    if (mi == null || !mi.IsVisibleInTree()) continue;
                    var box = mi.GlobalTransform * mi.GetAabb();
                    var c = new Vector3(Mathf.Clamp(p.X, box.Position.X, box.End.X), Mathf.Clamp(p.Y, box.Position.Y, box.End.Y), Mathf.Clamp(p.Z, box.Position.Z, box.End.Z));
                    if (c.DistanceTo(p) <= 1f) { inRange = true; break; }
                }
            if (!inRange || piv >= best.Dist) continue;
            best = new DcHit { Door = ent, Anim = host, Dist = piv, Name = DcDoorName(ent) };
        }
        return best;
    }

    string DcDoorName(Node3D ent)
    {
        foreach (var ins in instances) if (ins.Node == ent && InstAlive(ins)) return System.IO.Path.GetFileNameWithoutExtension(InstPath(ins) ?? ent.Name);
        return ent.Name.ToString().Split(' ')[0];
    }

    readonly Dictionary<string, bool> _dcIsCtrl = new(StringComparer.OrdinalIgnoreCase);
    bool DcIsController(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return false;
        if (_dcIsCtrl.TryGetValue(path, out var b)) return b;
        var c = GetIODef(path)?.Class ?? "";
        return _dcIsCtrl[path] = c is "DoorManipulator" or "CustomDoorManipulator";
    }

    double _dcT; CanvasLayer _dcLayer; Label _dcLbl, _dcPanelLbl; MeshInstance3D _dcBox; string _dcText = "";

    // IOEditTick hook: placing or moving a door controller shows the door it will link to (or that none is in range).
    void DcCheckTick(double dt)
    {
        LockFrame(dt);   // DoorLocks.cs: keypad, play-mode locks
        if ((_dcT -= dt) > 0) return;
        _dcT = 0.15;
        Vector3 at = default; Node3D self = null;
        if (!_playMode && world != null)
        {
            if (_ghostNode != null && GodotObject.IsInstanceValid(_ghostNode) && _ghostNode.Visible && DcIsController(_placePath)) { at = _ghostNode.GlobalPosition; self = _ghostNode; }
            else if (InstAlive(_selected) && DcIsController(InstPath(_selected))) { at = _selected.Node.GlobalPosition; self = _selected.Node; }
        }
        if (self == null) { if (LockCheck()) return; DcShow(null, default, default); return; }   // DoorLocks.cs: key / code lock check
        var hit = DcFindDoor(at, self);
        DcShow(hit.Door != null ? hit : (DcHit?)null, at, self == _ghostNode);
        if (hit.Door == null) DcShowText($"Door controller: no door within 1 m — it won't link to a door", false);
        else DcShowText($"Door controller: links to {hit.Name} ({hit.Dist:F1} m)", true);
    }

    void DcShowText(string t, bool ok)
    {
        _dcText = t;
        if (_dcLayer == null)
        {
            _dcLayer = new CanvasLayer { Layer = 4, Name = "DoorCtrlCheck" };
            AddChild(_dcLayer);
            _dcLbl = new Label { HorizontalAlignment = HorizontalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
            _dcLbl.SetAnchorsPreset(Control.LayoutPreset.CenterTop); _dcLbl.GrowHorizontal = Control.GrowDirection.Both;
            _dcLbl.OffsetTop = 64; _dcLbl.OffsetLeft = -320; _dcLbl.OffsetRight = 320;
            _dcLbl.AddThemeFontSizeOverride("font_size", 16);
            _dcLbl.AddThemeConstantOverride("outline_size", 5);
            _dcLbl.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _dcLayer.AddChild(_dcLbl);
        }
        _dcLbl.Visible = t.Length > 0;
        _dcLbl.Text = t;
        var col = ok ? new Color(0.18f, 0.93f, 0.3f) : new Color(0.95f, 0.35f, 0.25f);
        _dcLbl.AddThemeColorOverride("font_color", col);
        if (_dcPanelLbl != null && GodotObject.IsInstanceValid(_dcPanelLbl))
        {
            _dcPanelLbl.Text = ok ? "True" : "False";
            _dcPanelLbl.TooltipText = t;
            _dcPanelLbl.AddThemeColorOverride("font_color", col);
        }
    }

    // green box around the door it will link to + a line to it
    void DcShow(DcHit? hit, Vector3 from, bool ghost)
    {
        if (hit == null)
        {
            if (_dcBox != null && GodotObject.IsInstanceValid(_dcBox)) _dcBox.Visible = false;
            if (_dcLbl != null && _dcText.Length > 0) { _dcText = ""; _dcLbl.Visible = false; }
            return;
        }
        if (_dcBox == null || !GodotObject.IsInstanceValid(_dcBox))
        {
            _dcBox = new MeshInstance3D { Name = "DoorCtrlTarget", Mesh = new ImmediateMesh(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.2f, 1f, 0.35f), NoDepthTest = true, RenderPriority = 10 } };
            AddChild(_dcBox);
        }
        var ent = hit.Value.Door;
        var inv = ent.GlobalTransform.AffineInverse();
        bool any = false; Aabb box = default;
        foreach (var mi in ent.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().Prepend(ent as MeshInstance3D))
        {
            if (mi == null || !mi.IsVisibleInTree() || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
            var b = (inv * mi.GlobalTransform) * mi.GetAabb(); box = any ? box.Merge(b) : b; any = true;
        }
        if (!any) box = new Aabb(new Vector3(-0.5f, 0, -0.1f), new Vector3(1, 2, 0.2f));
        box = box.Grow(0.03f);
        var im = (ImmediateMesh)_dcBox.Mesh; im.ClearSurfaces(); im.SurfaceBegin(Mesh.PrimitiveType.Lines);
        Vector3 C(int i) => box.Position + new Vector3((i & 1) != 0 ? box.Size.X : 0, (i & 2) != 0 ? box.Size.Y : 0, (i & 4) != 0 ? box.Size.Z : 0);
        foreach (var (a, b) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) }) { im.SurfaceAddVertex(C(a)); im.SurfaceAddVertex(C(b)); }
        im.SurfaceAddVertex(inv * from); im.SurfaceAddVertex(Vector3.Zero);
        im.SurfaceEnd();
        _dcBox.GlobalTransform = ent.GlobalTransform;
        _dcBox.Visible = true;
    }







    string IOPuzzleRun(float x, float z, System.Text.StringBuilder log)
    {
        if (world == null) return "no map";
        var fails = new List<string>();
        void Check(bool ok, string what) { if (!ok) fails.Add(what); log.Append(ok ? "✓ " : "✗ ").Append(what).Append('\n'); }
        if (_playMode) ExitPlayMode();
        Inst P(string path, float px, float pz, float yaw) { log.Append(DebugPlacePrefabAt(path, px, pz, yaw)).Append('\n'); return instances[^1]; }
        int Rec(Inst i) { bool d = _ioDirty; int r = EnsureRec(i); _ioDirty = d; return r; }
        string Ty(string n) => IoTypePaths[Array.IndexOf(IoTypeNames, n)];
        var gen = P(Ty("Generator (static)"), x, z, 0);
        var fuse = P(Ty("Fusebox"), x + 2, z, 0);
        var sw = P(Ty("SimpleSwitch"), x + 4, z, 0);
        var gen2 = P(Ty("Generator (static)"), x, z + 3, 0);
        var btn = P(Ty("PressButton"), x + 4, z + 3, 0);
        var and = P(Ty("AndSwitch"), x + 6, z + 1.5f, 0);
        var door = P("assets/prefabs/building/door.hinged/door.hinged.metal.prefab", x + 9, z + 1.5f, 0);
        var dc = P(Ty("DoorController"), x + 9.3f, z + 1.5f, 0);
        var wheel = P("assets/content/structures/interactive_garage_door/interactive_wheel.prefab", x - 4, z + 8, 0);
        var blast = P("assets/content/structures/interactive_garage_door/sliding_blast_door.prefab", x + 2, z + 10, 0);
        int rg = Rec(gen), rf = Rec(fuse), rs = Rec(sw), rg2 = Rec(gen2), rb = Rec(btn), ra = Rec(and), rd = Rec(dc), rw = Rec(wheel), rbl = Rec(blast);
        Check(rg >= 0 && rf >= 0 && rs >= 0 && rg2 >= 0 && rb >= 0 && ra >= 0 && rd >= 0 && rw >= 0 && rbl >= 0, $"IO records gen {rg} fuse {rf} switch {rs} gen2 {rg2} button {rb} AND {ra} dc {rd} wheel {rw} blast {rbl}");
        if (fails.Count > 0) return "FAIL " + string.Join("; ", fails) + "\n" + log;
        Check(IOConnect(rg, 0, rf, 0, -1, -1), "wire generator → fuse box");
        Check(IOConnect(rf, 0, rs, 0, -1, -1), "wire fuse box → switch");
        Check(IOConnect(rs, 0, ra, 0, -1, -1), "wire switch → AND in 1");
        Check(IOConnect(rg2, 0, rb, 0, -1, -1), "wire generator 2 → button");
        Check(IOConnect(rb, 0, ra, 1, -1, -1), "wire button → AND in 2");
        Check(IOConnect(ra, 0, rd, 0, -1, -1), "wire AND → door controller");
        Check(IOConnect(rw, 0, rbl, 0, -1, -1), "wire wheel → blast door (kinetic)");
        Select(dc); _dcT = 0; DcCheckTick(0.2);
        Check(_dcText.Contains("links to door.hinged.metal"), "placement check: " + _dcText);
        Select(null);
        DebugEnterPlayAt(x + 2, z - 1.6f, Mathf.Pi);   // facing +Z toward the fuse box / switch
        IOSimNode N(Inst i) => _sim.FirstOrDefault(n => n.Ins == i) ?? _sim.FirstOrDefault(n => n.Root == i.Node);
        var nF = N(fuse); var nS = N(sw); var nB = N(btn); var nA = N(and); var nD = N(dc); var nW = N(wheel); var nBl = N(blast);
        Check(nF != null && nS != null && nB != null && nA != null && nD != null && nW != null && nBl != null, $"sim nodes ({_sim.Count})");
        if (fails.Count > 0) { ExitPlayMode(); return "FAIL " + string.Join("; ", fails) + "\n" + log; }
        Check(nF.Kind == KRestrict && nW.Kind == KWheel && nBl.Kind == KSlide && nD.Kind == KDoor, $"kinds fuse={nF.Cls} wheel={nW.Cls} blast={nBl.Cls}");
        Check(nW.To[0].n == nBl, "wheel linked to the blast door");
        void Aim(IOSimNode n, Vector3 stand)
        {
            _player.GlobalPosition = stand; _player.Velocity = Vector3.Zero;
            var eye = _player.GlobalPosition + Vector3.Up * PlayEye; var dir = (SimBulbPos(n) - eye).Normalized();
            _pYaw = Mathf.Atan2(-dir.X, -dir.Z); _pPitch = Mathf.Asin(Mathf.Clamp(dir.Y, -1f, 1f));
            _cam.GlobalPosition = eye; _cam.GlobalRotation = new Vector3(_pPitch, _pYaw, 0f);
        }
        void E() => PlayInput(new InputEventKey { Keycode = Key.E, Pressed = true });
        bool DoorOpen() => nD.Door != null && (nD.Door.Open || nD.Door.Playing && !nD.Door.Closing);
        float Gy(float px, float pz) => SampleTerrain(px, pz) + 0.05f;
        Check(!nF.Fuse && nF.Out[0] == 0 && nS.In[0] == 0, $"no fuse: fuse box out {nF.Out[0]}");
        Aim(nF, new Vector3(x + 2, Gy(x + 2, z - 1.4f), z - 1.4f));
        var tgt = PiTargetAt(3.5f);
        Check(tgt.Io == nF && PiDescribe(tgt).Contains("E: insert fuse"), "fuse box prompt: " + PiDescribe(tgt).Replace("\n", " | "));
        E();
        Check(nF.Fuse && nF.Out[0] > 0 && nS.In[0] > 0, $"E: fuse in → fuse box out {nF.Out[0]}, switch in {nS.In[0]}");
        Aim(nS, new Vector3(x + 4, Gy(x + 4, z - 1.4f), z - 1.4f));
        tgt = PiTargetAt(3.5f);
        Check(tgt.Io == nS && PiDescribe(tgt).Contains("E: turn on"), "switch prompt: " + PiDescribe(tgt).Replace("\n", " | "));
        E();
        Check(nS.On && nA.In[0] > 0 && nA.Out[0] == 0 && !nD.Powered && !DoorOpen(), $"switch on: AND in {nA.In[0]}/{nA.In[1]} out {nA.Out[0]}, door closed");
        Aim(nB, new Vector3(x + 4, Gy(x + 4, z + 1.6f), z + 1.6f));
        tgt = PiTargetAt(3.5f);
        Check(tgt.Io == nB && PiDescribe(tgt).Contains("E: press button"), "button prompt: " + PiDescribe(tgt).Replace("\n", " | "));
        E();
        Check(nB.On && nA.Out[0] > 0 && nD.Powered && nD.Door != null && DoorOpen(), $"button pressed: AND out {nA.Out[0]}, door controller powered, door open={DoorOpen()}");
        for (int i = 0; i < (int)(nB.TimerLen * 10) + 3; i++) IOSimTick(0.1f);
        Check(!nB.On && nA.Out[0] == 0 && !nD.Powered && !DoorOpen(), $"after {nB.TimerLen:F0} s the button releases: AND out {nA.Out[0]}, door closing={nD.Door?.Closing}");
        Aim(nF, new Vector3(x + 2, Gy(x + 2, z - 1.4f), z - 1.4f)); E();
        Check(!nF.Fuse && nS.In[0] == 0 && nA.In[0] == 0, $"E: fuse out → switch in {nS.In[0]}");
        // wheel → blast door
        var k = nBl.K;
        Check(k != null && k.DoorObj != null, $"blast door moving part {(k?.DoorObj?.Name.ToString() ?? "none")} energyForOpen={k?.EnergyForOpen} secondsToClose={k?.SecToClose} open={k?.Open} closed={k?.Closed}");
        if (k?.DoorObj == null) { ExitPlayMode(); return "FAIL " + string.Join("; ", fails) + "\n" + log; }
        var p0 = k.DoorObj.Position;
        Aim(nW, new Vector3(x - 4, Gy(x - 4, z + 9.3f), z + 9.3f));
        tgt = PiTargetAt(3.5f);
        Check(tgt.Io == nW && PiDescribe(tgt).Contains("Hold E: turn wheel"), "wheel prompt: " + PiDescribe(tgt).Replace("\n", " | "));
        E();
        float hold = Mathf.Min(k.EnergyForOpen * 0.5f, 3f);
        for (float t = 0; t < hold; t += 0.1f) { nW.K.HoldT = 0.3f; IOSimTick(0.1f); }
        var p1 = k.DoorObj.Position; float frac = k.Stored / k.EnergyForOpen;
        var move = p1 - p0; var dirOpen = (k.Open - k.Closed).Normalized();
        Check(frac > 0.05f && move.Length() > 0.05f && move.Normalized().Dot(dirOpen) > 0.95f, $"turning {hold:F1} s: door {frac * 100:F0}% open, moved {move} along open dir {dirOpen}, wheel {nW.K.Rot * nW.K.RotSpeed:F0}°");
        Check(dirOpen.IsEqualApprox(Vector3.Up) && Mathf.IsEqualApprox((k.Open - k.Closed).Length(), 3f) && k.EnergyForOpen == 8f && k.SecToClose == 3f, $"blast door follows the prefab's SlidingProgressDoor data: rises {(k.Open - k.Closed).Length():F1} m, 8 energy to open, 3 s to close");
        log.Append("wheel hover: ").Append(SimDescribe(nW).Replace("\n", " | ")).Append('\n');
        nW.K.HoldT = 0f;
        float before = k.Stored, rot0 = nW.K.Rot;
        for (int i = 0; i < 10; i++) IOSimTick(0.1f);
        Check(k.Stored < before && nW.K.Rot < rot0, $"let go: door closes again ({before:F2} → {k.Stored:F2}), wheel turns back ({rot0:F2} → {nW.K.Rot:F2})");
        SimToggleWires();
        Check(_simWires && _simWireMi != null && _simWiresAll >= 7, $"powered wire overlay: {_simWiresLit}/{_simWiresAll} wires lit");
        SimToggleWires();
        ExitPlayMode();
        Check(k.DoorObj.Position.IsEqualApprox(p0), $"leaving play mode: blast door back at {k.DoorObj.Position}");
        Check(_sim.Count == 0, "sim cleared");
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + "\n") + log;
    }
}
