using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Specialized;
using GTransform = Godot.Transform3D;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;

namespace RustBuild;

// Play mode world rules taken from the game: only colliders on the client PlayerMovement layers block the player,
// TerrainCollisionTrigger volumes switch terrain collision off (tunnel entrances, caves, bunkers) and TriggerLadder
// volumes let the player climb (PlayerWalkMovement ladder movement: W = camera forward + up, no gravity, Space lets go).
public partial class Main
{
    // Rust.Layers.Client.PlayerMovement: Default, Deployed, Vehicle_Detailed, World, Construction, Terrain, Transparent,
    // Clutter, Vehicle_Large, Prevent_Movement, Tree. Prevent_Building / Trigger / Invisible / Vehicle_World / AI … do not block.
    const int PlayMoveMask = 1537286401;
    const int TagTerrainIgnore = 1, TagLadder = 2;
    readonly HashSet<VolSpec> _noMeshCols = new();                  // MeshCollider with no mesh: collides with nothing in Unity
    readonly Dictionary<VolSpec, int> _specTags = new();
    readonly Dictionary<(SerializedFile, long), (int tag, bool hasVol, Vector3 c, Vector3 s)> _goTagCache = new();
    readonly List<(VolSpec s, int tag)> _playTrigs = new(), _playTrigsNear = new();
    VolSpec _playLadder;
    bool _playTerrainOff;
    double _playTrigRefresh;
    int _playSkippedLayer, _playSkippedNoMesh;

    void PlayTagsClear() { _noMeshCols.Clear(); _specTags.Clear(); _animHosts.Clear(); _animDoors.Clear(); _animActive.Clear(); _ioEmb.Clear(); }

    bool PlayCollides(VolSpec s)
    {
        if (!_playMode) return true;   // BuildSpecGrid is shared with the zip-line checks
        if (((PlayMoveMask >> s.Layer) & 1) == 0) { _playSkippedLayer++; return false; }
        if (_noMeshCols.Contains(s)) { _playSkippedNoMesh++; return false; }
        return true;
    }

    // Recurse hook: after CollectColliders added this GameObject's specs [vs0, Count).
    void PlayTagGo(GameObject go, Node3D host, int vs0)
    {
        if (host == null) return;
        PlayIOTagGo(go, host);   // IOSim.cs
        SimTagGo(go, host);   // Sim.cs: computer stations, CCTV cameras, harbor parts
        EnvTagGo(go, host);   // EnvFx.cs: environment / water trigger volumes
        for (int i = vs0; i < _volSpecs.Count; i++) if (_volSpecs[i].Kind == 3 && _volSpecs[i].ColMesh == null) _noMeshCols.Add(_volSpecs[i]);
        if (go.m_Animator != null) _animHosts.Add((host, go));
        var key = (go.assetsFile, go.m_PathID);
        if (!_goTagCache.TryGetValue(key, out var info)) _goTagCache[key] = info = ScanPlayTag(go);
        if (info.tag == 0) return;
        if (info.tag == TagTerrainIgnore && info.hasVol)
        {
            // EnvironmentVolume.UpdateTrigger: the volume's Center/Size become the (box) trigger
            var s = new VolSpec { Host = host, Center = info.c, Size = info.s, Kind = 0, Trigger = true, Layer = go.m_Layer };
            _volSpecs.Add(s); _specTags[s] = info.tag;
            return;
        }
        for (int i = vs0; i < _volSpecs.Count; i++) if (_volSpecs[i].Trigger) _specTags[_volSpecs[i]] = info.tag;
    }

    (int, bool, Vector3, Vector3) ScanPlayTag(GameObject go)
    {
        int tag = 0; OrderedDictionary vol = null;
        foreach (var cp in go.m_Components)
        {
            if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
            var n = ms.m_ClassName;
            if (n == "TerrainCollisionTrigger") tag = TagTerrainIgnore;
            else if (n == "TriggerLadder") tag = TagLadder;
            else if (n == "EnvironmentVolume" || (n == "EnvironmentVolumeTrigger" && vol == null)) { try { vol = mb.ToType(); } catch { } }
        }
        if (tag == 0 || vol == null || !vol.Contains("Center") || !vol.Contains("Size")) return (tag, false, default, default);
        var ctr = VolVec3(vol["Center"]); ctr.Z = -ctr.Z;
        var size = VolVec3(vol["Size"]).Abs();
        return (tag, true, ctr, size);
    }

    // EnterPlayMode hook
    void PlayExtrasEnter()
    {
        _playTrigs.Clear(); _playTrigsNear.Clear(); _playLadder = null; _playTerrainOff = false; _playTrigRefresh = 0;
        foreach (var kv in _specTags)
            if (GodotObject.IsInstanceValid(kv.Key.Host) && kv.Key.Host.IsInsideTree() && kv.Key.Host.IsVisibleInTree()) _playTrigs.Add((kv.Key, kv.Value));
        foreach (var d in _animDoors.Values) { d.Open = false; d.Playing = false; }
        _animActive.Clear();
        _blockedHosts.Clear();
        if (_zipPhysRoot != null) _zipPhysRoot.ProcessMode = ProcessModeEnum.Disabled;   // zip-line test bodies (stale on doors) out of the physics space
        GD.Print($"[play] triggers terrain={_playTrigs.Count(t => t.tag == TagTerrainIgnore)} ladder={_playTrigs.Count(t => t.tag == TagLadder)} skippedColliders layer={_playSkippedLayer} noMesh={_playSkippedNoMesh} animators={_animHosts.Count}");
        _playSkippedLayer = _playSkippedNoMesh = 0;
        PlayItemsEnter();   // PlayItems.cs
        PlayOverlaysEnter();   // PlayOverlays.cs: editor-only overlays hidden while playing
        PlaySpawnLiftStart();   // PlaySpawnLift.cs: not inside a cliff / rock
        ElevatorPlayEnter();   // ElevatorPlay.cs: monument / train tunnel elevators run
    }

    static bool InsideSpec(VolSpec s, Vector3 p, float margin)
    {
        var l = s.Host.GlobalTransform.AffineInverse() * p - s.Center;
        var sc = s.Host.GlobalTransform.Basis.Scale.Abs();
        var h = s.Size * 0.5f + new Vector3(margin / Mathf.Max(sc.X, 1e-3f), margin / Mathf.Max(sc.Y, 1e-3f), margin / Mathf.Max(sc.Z, 1e-3f));
        return Mathf.Abs(l.X) <= h.X && Mathf.Abs(l.Y) <= h.Y && Mathf.Abs(l.Z) <= h.Z;
    }

    // PlayProcess hook (before movement): terrain-ignore + ladder state, door animations, disabled blocker bodies.
    void PlayExtrasTick(float dt)
    {
        var p = _player.GlobalPosition;
        _playTrigRefresh -= dt;
        if (_playTrigRefresh <= 0)
        {
            _playTrigRefresh = 0.25;
            _playTrigsNear.Clear();
            foreach (var t in _playTrigs)
            {
                if (!GodotObject.IsInstanceValid(t.s.Host)) continue;
                var gt = t.s.Host.GlobalTransform;
                float r = (t.s.Size * gt.Basis.Scale.Abs()).Length() * 0.5f;
                if ((gt * t.s.Center).DistanceTo(p) < r + 8f) _playTrigsNear.Add(t);
            }
            PlayEnforceBlockers();
        }
        bool terr = false; VolSpec ladder = null;
        var feet = p + new Vector3(0, 0.25f, 0); var mid = p + new Vector3(0, 0.9f, 0); var head = p + new Vector3(0, 1.75f, 0);
        foreach (var t in _playTrigsNear)
        {
            if (!GodotObject.IsInstanceValid(t.s.Host)) continue;
            if (t.tag == TagTerrainIgnore) { if (!terr && (InsideSpec(t.s, feet, 0.35f) || InsideSpec(t.s, mid, 0.35f) || InsideSpec(t.s, head, 0.35f))) terr = true; }
            else if (ladder == null && (InsideSpec(t.s, feet, 0.3f) || InsideSpec(t.s, mid, 0.3f) || InsideSpec(t.s, head, 0.3f))) ladder = t.s;
        }
        if (terr != _playTerrainOff) { _playTerrainOff = terr; GD.Print($"[play] terrain collision {(terr ? "off (underground trigger)" : "on")}"); }
        if (_terrainBody != null) _terrainBody.CollisionLayer = terr || _playNoclip ? 0u : 1u;
        // ladder: grab when inside a ladder volume and pressing a move key (not Space); Space or leaving lets go
        bool moveKey = KBHeld("play.fwd") || KBHeld("play.back") || KBHeld("play.left") || KBHeld("play.right");
        if (ladder == null || _playNoclip || KBHeld("play.jump")) { if (_playLadder != null) GD.Print("[play] off ladder"); _playLadder = null; }
        else if (_playLadder == null && moveKey) { _playLadder = ladder; GD.Print("[play] on ladder"); }
        else if (_playLadder != null) _playLadder = ladder;
        DoorAnimTick(dt);
        PlayItemsTick(dt);   // PlayItems.cs
    }

    void PlayLadderMove(ref Vector3 v, float dt)
    {
        var cb = _cam.GlobalTransform.Basis;
        var fwd = -cb.Z; var right = cb.X;
        var up = fwd.Dot(Vector3.Up) > -0.5f ? Vector3.Up : Vector3.Zero;
        var m = Vector3.Zero;
        if (KBHeld("play.fwd")) m += fwd + up;
        if (KBHeld("play.back")) m -= fwd;
        if (KBHeld("play.left")) m -= right;
        if (KBHeld("play.right")) m += right;
        float speed = KBHeld("play.sprint") ? 3.4f : 2.4f;
        var target = m.LengthSquared() > 1e-6f ? m.Normalized() * speed : Vector3.Zero;
        v = v.Lerp(target, Mathf.Min(1f, 12f * dt));
    }

    bool PlayUnderground(Vector3 p) => _playTerrainOff || p.Y < SampleTerrain(p.X, p.Z) - 1.5f;

    // "never fall through the world" only when nothing solid is below (tunnels / caves under the terrain are fine)
    bool PlayRescueOk()
    {
        if (_playTerrainOff || _playLadder != null) return false;
        var from = _player.GlobalPosition + Vector3.Up;
        var q = PhysicsRayQueryParameters3D.Create(from, from + Vector3.Down * 300f);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        if (_terrainBody != null) q.Exclude.Add(_terrainBody.GetRid());
        return GetWorld3D().DirectSpaceState.IntersectRay(q).Count == 0;
    }



    // Test helper (eval): place one prefab at (x, z) on the terrain, yaw in degrees.
    public string DebugPlacePrefabAt(string path, float x, float z, float yawDeg)
    {
        if (world == null) return "no map";
        var go = ResolveDataGo(path);
        if (go == null) return "unresolved";
        var node = PlacePrefabXf(go, path, new GTransform(new Basis(Vector3.Up, Mathf.DegToRad(yawDeg)), new Vector3(x, SampleTerrain(x, z), z)));
        if (node == null) return "place failed";
        world.AddChild(node);
        uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
        var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        Push(new PlaceOp(this, ins, world));
        return $"placed {path} at {node.GlobalPosition} meshes={CountMeshes(node)}";
    }





}
