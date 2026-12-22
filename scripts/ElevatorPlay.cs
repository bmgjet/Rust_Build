using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;

namespace RustBuild;

// Play mode elevators.
// The game's static elevators (ElevatorStatic: apartment complex, missile silo, office lifts, train tunnel stations and their
// surface bunkers, tunnel stairwells) are a stack of floor entities; the top one (StaticTop) spawns the car
// (ElevatorLiftStatic, ServerEntities.cs builds it at the top floor's LiftRoot) and the car travels between the floors of
// the stack at LiftSpeedPerMetre, after LiftMoveDelay. A train tunnel shaft spans two monuments (the surface bunker holds the
// top, the station or stairwell under it the lower floors), so floors are grouped by position, not by prefab. Static
// elevators need no wiring in the game: they are always powered (IOSim.cs KElev).
//  - E inside the car: one floor up when looking up, one down when looking down, else on to the next floor (down until the
//    bottom, then up). E at a floor (near the shaft door): calls the car there. The IO sim's elevator node does the same.
//  - The car carries the player, its colliders move with it, and the shaft doors (door.hinged.elevator_door*) open on the
//    floor where it stops and close before it leaves.
//  - Everything goes back to the top floor when play mode ends.
public partial class Main
{
    sealed class ElevShaft
    {
        public List<(Transform3D xf, float y)> Floors = new();   // bottom → top (world pose of each floor entity)
        public Node3D Top, Car; public Transform3D CarLocal, CarRest;
        public Aabb CarBox;                                     // car-local bounds of the car's meshes
        public int At, Target; public float Wait, Speed = 3.5f, MoveDelay = 1f, EndDelay = 1f, Y;   // Y = car height above its floor-0 pose
        public bool Moving;
        public List<List<AnimDoor>> Doors = new();             // per floor
        public bool PlayerInside;
    }
    readonly List<ElevShaft> _elev = new();
    bool _elevTickOn;

    // PlayExtrasEnter hook (after the colliders exist): find the shafts. The floors are invisible entities the monument builder
    // skips (ServerEntities.cs builds only what draws, i.e. the top with its car), so they come from the monuments' entity table:
    // every elevator.static* entry of every placed monument / tunnel piece, at its place in the world.
    void ElevatorPlayEnter()
    {
        _elev.Clear();
        var table = ServerEntityTable();
        var floors = new List<(Transform3D xf, bool top, Node3D node, string path)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !ins.Node.IsVisibleInTree()) continue;
            string ip = InstPath(ins);
            if (ip == null || !table.TryGetValue(ip, out var list)) continue;
            Node3D holder = null;
            foreach (var e in list)
            {
                string p = e.Path ?? (e.Pid != 0 ? pool?.TryGet(e.Pid) : null);
                if (p == null || !p.Contains("/elevator/static/", StringComparison.OrdinalIgnoreCase)) continue;
                bool top = p.Contains(".top", StringComparison.OrdinalIgnoreCase);
                Node3D node = null;
                if (top)
                {
                    holder ??= ins.Node.GetNodeOrNull<Node3D>("ServerEntities");
                    if (holder != null)
                        foreach (var c in holder.GetChildren())
                            if (c is Node3D n3 && n3.Transform.Origin.DistanceTo(e.Xf.Origin) < 0.05f && n3.GetNodeOrNull("Lift") != null) { node = n3; break; }
                }
                floors.Add((ins.Node.GlobalTransform * e.Xf, top, node, p));
            }
        }
        // group by position on the ground plane (a shaft is one column, across monuments), bottom to top
        var groups = new List<List<(Transform3D xf, bool top, Node3D node, string path)>>();
        foreach (var f in floors.OrderBy(f => f.xf.Origin.Y))
        {
            var p = f.xf.Origin;
            var g = groups.FirstOrDefault(gr => new Vector2(gr[0].xf.Origin.X - p.X, gr[0].xf.Origin.Z - p.Z).Length() < 0.75f && gr.All(x => Mathf.Abs(x.xf.Origin.Y - p.Y) > 0.5f));
            if (g == null) groups.Add(g = new());
            g.Add(f);
        }
        foreach (var g in groups)
        {
            // a stack ends at its top (StaticTop); anything above starts another shaft in the same column
            int start = 0;
            for (int k = 0; k < g.Count; k++)
            {
                if (!g[k].top) continue;
                var stack = g.Skip(start).Take(k - start + 1).ToList();
                start = k + 1;
                var top = stack[^1];
                if (stack.Count < 2 || top.node == null) continue;
                var car = top.node.GetNodeOrNull<Node3D>("Lift");
                if (car == null) continue;
                var s = new ElevShaft { Top = top.node, Car = car, CarRest = car.Transform };
                foreach (var f in stack) s.Floors.Add((f.xf, f.xf.Origin.Y));
                var mb = ResolveDataGo(top.path) is GameObject tgo ? RootBehaviours(tgo).FirstOrDefault(x => x.cls == "ElevatorStatic").mb : null;
                if (mb != null)
                {
                    float sp = ElevField(mb, "LiftSpeedPerMetre"), md = ElevField(mb, "LiftMoveDelay"), ed = ElevField(mb, "LiftEndMoveDelay");
                    if (sp > 0.01f) s.Speed = sp;
                    if (md > 0f) s.MoveDelay = md;
                    if (ed > 0f) s.EndDelay = ed;
                }
                s.CarLocal = top.xf.AffineInverse() * car.GlobalTransform;
                s.CarBox = ElevLocalBox(car);
                s.At = s.Target = stack.Count - 1;   // the server spawns the car at the top
                foreach (var (xf, _) in s.Floors) s.Doors.Add(ElevDoorsAt(xf * s.CarLocal));
                _elev.Add(s);
            }
        }
        foreach (var s in _elev) ElevSetDoors(s, s.At, true);
        if (_elev.Count > 0 && !_elevTickOn) { _elevTickOn = true; GetTree().PhysicsFrame += ElevTick; }
        GD.Print($"[elevator] {_elev.Count} elevator(s) in play: " + string.Join(", ", _elev.Select(s => $"{s.Floors.Count} floors, {s.Doors.Sum(d => d.Count)} doors")));
    }

    // PlayExtrasExit hook: cars back at the top, built cars removed
    void ElevatorPlayExit()
    {
        if (_elevTickOn) { _elevTickOn = false; GetTree().PhysicsFrame -= ElevTick; }
        foreach (var s in _elev)
        {
            if (s.Car == null || !GodotObject.IsInstanceValid(s.Car)) continue;
            s.Car.Transform = s.CarRest;
        }
        _elev.Clear();
    }

    static float ElevField(MonoBehaviour mb, string k)
    {
        try { if (mb.ToType() is System.Collections.IDictionary t && t.Contains(k)) return Convert.ToSingle(t[k]); } catch { }
        return 0f;
    }

    static Node3D ElevFindCar(Node3D host)
    {
        for (Node n = host; n != null && n is Node3D && n.GetParent() is not null; n = n.GetParent())
        {
            if (n.GetNodeOrNull<Node3D>("Lift") is { } c) return c;
            if (n.Name.ToString() == "ServerEntities") break;
        }
        return host.FindChild("Lift", true, false) as Node3D;
    }

    static Aabb ElevLocalBox(Node3D car)
    {
        Aabb? b = null; var inv = car.GlobalTransform.AffineInverse();
        foreach (var c in car.FindChildren("*", "MeshInstance3D", true, false))
            if (c is MeshInstance3D mi && mi.Mesh != null) { var a = (inv * mi.GlobalTransform) * mi.GetAabb(); b = b == null ? a : b.Value.Merge(a); }
        var r = b ?? new Aabb(new Vector3(-1.2f, 0f, -1.2f), new Vector3(2.4f, 2.6f, 2.4f));
        return new Aabb(r.Position - new Vector3(0.1f, 0.3f, 0.1f), r.Size + new Vector3(0.2f, 0.6f, 0.2f));
    }

    // shaft doors at a floor: elevator door entities within the car's footprint + 2.6 m, from the floor to 2.5 m above it
    List<AnimDoor> ElevDoorsAt(Transform3D carAt)
    {
        var l = new List<AnimDoor>();
        var c = carAt.Origin;
        foreach (var (host, go) in _animHosts)
        {
            if (host == null || !GodotObject.IsInstanceValid(host) || !host.IsInsideTree()) continue;
            var p = host.GlobalPosition;
            if (new Vector2(p.X - c.X, p.Z - c.Z).Length() > 3.2f || p.Y < c.Y - 2f || p.Y > c.Y + 2f) continue;
            bool elevDoor = (go?.m_Name ?? "").Contains("elevator_door", StringComparison.OrdinalIgnoreCase);
            for (Node n = host; !elevDoor && n != null && n != world; n = n.GetParent()) if (n.Name.ToString().Contains("elevator_door", StringComparison.OrdinalIgnoreCase)) elevDoor = true;
            if (!elevDoor) foreach (var ch in host.GetChildren()) if (ch.Name.ToString().Contains("elevator_door", StringComparison.OrdinalIgnoreCase)) { elevDoor = true; break; }
            if (!elevDoor) continue;
            var d = FindAnimDoor(host);
            if (d != null && !l.Contains(d)) l.Add(d);
        }
        return l;
    }

    void ElevSetDoors(ElevShaft s, int floor, bool open)
    {
        if (floor < 0 || floor >= s.Doors.Count) return;
        foreach (var d in s.Doors[floor])
        {
            bool isOpen = d.Open || (d.Playing && !d.Closing);
            if (isOpen != open) ToggleAnimDoor(d);
        }
    }

    Transform3D ElevCarAt(ElevShaft s, float y)
    {
        // between floors the car slides straight up / down the shaft from the bottom floor's pose
        var f0 = s.Floors[0].xf * s.CarLocal;
        return new Transform3D(f0.Basis, f0.Origin + Vector3.Up * y);
    }
    float ElevFloorY(ElevShaft s, int i) => (s.Floors[i].xf * s.CarLocal).Origin.Y - (s.Floors[0].xf * s.CarLocal).Origin.Y;

    bool ElevInside(ElevShaft s, Vector3 p)
    {
        if (s.Car == null || !GodotObject.IsInstanceValid(s.Car)) return false;
        return s.CarBox.HasPoint(s.Car.GlobalTransform.AffineInverse() * (p + Vector3.Up * 0.3f));
    }

    void ElevGo(ElevShaft s, int floor)
    {
        floor = Math.Clamp(floor, 0, s.Floors.Count - 1);
        if (s.Moving || floor == s.At) { if (!s.Moving) ElevSetDoors(s, s.At, true); return; }
        s.Target = floor; s.Moving = true; s.Wait = s.MoveDelay;
        s.Y = ElevFloorY(s, s.At);
        ElevSetDoors(s, s.At, false);
    }

    // physics frame while playing: move cars, keep their colliders on them, carry the player
    void ElevTick()
    {
        if (!_playMode || _player == null || !GodotObject.IsInstanceValid(_player)) return;
        float dt = (float)GetPhysicsProcessDeltaTime();
        foreach (var s in _elev)
        {
            if (s.Car == null || !GodotObject.IsInstanceValid(s.Car)) continue;
            bool inside = ElevInside(s, _player.GlobalPosition);
            if (inside && !s.PlayerInside) PiToast($"Elevator ({s.Floors.Count} floors) · E: next floor · look up + E: up · look down + E: down");
            s.PlayerInside = inside;
            if (!s.Moving) continue;
            if (s.Wait > 0f) { s.Wait -= dt; continue; }   // the doors close first
            float goal = ElevFloorY(s, s.Target), step = dt * Mathf.Max(0.2f, s.Speed);   // LiftSpeedPerMetre: metres per second (3.5 in the game's lifts)
            float ny = Mathf.MoveToward(s.Y, goal, step), dy = ny - s.Y;
            s.Y = ny;
            s.Car.GlobalTransform = ElevCarAt(s, s.Y);
            SyncBodiesUnder(s.Car);
            if (inside) _player.GlobalPosition += Vector3.Up * dy;
            if (Mathf.IsEqualApprox(ny, goal))
            {
                s.Moving = false; s.At = s.Target;
                s.Car.GlobalTransform = s.Floors[s.At].xf * s.CarLocal;
                SyncBodiesUnder(s.Car);
                ElevSetDoors(s, s.At, true);
                if (inside) PiToast($"Floor {s.At + 1} of {s.Floors.Count}");
            }
        }
    }

    // PiUse hook (E): riding / calling a lift; null = not at an elevator
    string ElevatorUse()
    {
        if (_elev.Count == 0 || _player == null) return null;
        var p = _player.GlobalPosition;
        foreach (var s in _elev)
        {
            if (!ElevInside(s, p)) continue;
            if (s.Moving) return "The elevator is moving";
            int to = _pPitch > 0.35f ? s.At + 1 : _pPitch < -0.35f ? s.At - 1 : s.At > 0 ? s.At - 1 : s.Floors.Count - 1;
            if (to < 0 || to >= s.Floors.Count) return to < 0 ? "Already at the bottom floor" : "Already at the top floor";
            ElevGo(s, to);
            return $"Going {(to > s.At ? "up" : "down")} to floor {to + 1} of {s.Floors.Count}";
        }
        // at a floor, near the shaft: call the car
        foreach (var s in _elev)
            for (int i = 0; i < s.Floors.Count; i++)
            {
                var c = (s.Floors[i].xf * s.CarLocal).Origin;
                if (new Vector2(p.X - c.X, p.Z - c.Z).Length() > 4f || p.Y < c.Y - 1f || p.Y > c.Y + 2.5f) continue;
                if (s.Moving) return "The elevator is moving";
                if (s.At == i) { ElevSetDoors(s, i, true); return null; }   // already here: E opens / closes the doors as usual
                ElevGo(s, i);
                return $"Elevator called to floor {i + 1} of {s.Floors.Count}";
            }
        return null;
    }

    // IOSim.cs: E on the elevator's IO node calls the car to that floor
    string ElevCallAt(Node3D host)
    {
        foreach (var s in _elev)
        {
            int i = s.Floors.FindIndex(f => f.xf.Origin.DistanceTo(host.GlobalPosition) < 2f);
            if (i < 0) continue;
            if (s.Moving) return "The elevator is moving";
            if (s.At == i) return "The elevator is here";
            ElevGo(s, i);
            return $"Elevator called to floor {i + 1} of {s.Floors.Count}";
        }
        return "elevator (powered)";
    }


}
