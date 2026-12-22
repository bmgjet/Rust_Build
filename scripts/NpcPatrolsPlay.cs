using Godot;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Play mode: the map's NPC patrols (NpcPatrols.cs) come alive. Every scientist is the animated player model in its
// scientist suit (BuildAnimAvatar, as the CH47 sim's heavies) holding a gun, walking the path at 1.6 m/s like the
// plugin's scientists (AIMovePointPath rule: loop wraps, back and forth turns round, waits at nodes).
//   • Detect: the player within the aggro range in front of it (75° each side) with a clear line of sight, or within a
//     third of it all round (hearing); a revolver shot heard within twice the range; being hit (any range). Scientists of
//     the same patrol within 20 m join in.
//   • Chase / fight: runs towards where it last saw the player (4 m/s) until in its weapon's range with a clear line,
//     then stands and fires bursts (weapon by scientist type; hit chance falls with distance and when the player runs).
//   • Return: the player died, or was not seen for 10 s, or is 2.5 × the aggro range away → jogs to the nearest node and
//     patrols on.
//   • The player's attacks use the play mode PvP weapons (CoopPvp.cs PvpW: hatchet 25, revolver 35 with fall-off…):
//     blood, damage number, hit marker, hit reaction and death clips; a killed scientist lies there until it respawns
//     at its start after the patrol's respawn time. The player has 100 health against them; at 0 the death screen shows
//     for 5 s and the player stands up again where play mode started.
// Everything runs on a sim clock (NpStep) so the verifier can step it headless. Scientists further than 220 m from the
// camera keep walking without a model (built one per frame when they come near, freed beyond 260 m).
public partial class Main
{
    sealed class NpBot
    {
        public NpPatrol P; public int K, Ix; public Vector3 Pos, Vel, From; public float Yaw, WaitT, Hp, MaxHp;
        public int Next, Dir = 1, Mode, Burst;   // Mode: 0 patrol, 1 fight, 2 return, 3 dead
        public double LastSeen = -99, RespawnAt, NextShot, LosAt; public bool LosOk; public Vector3 LastKnown; public string Why = "";
        public AnimAvatar Av; public StaticBody3D Body; public Label3D Tag; public string TagText;
        public float Walked; public int Shots, Hits, Aggros, Returns, Turns, Deaths; public bool Stopped;
    }
    readonly List<NpBot> _npBots = new();
    bool _npActive, _npDead; float _npHp = 100f; double _npT, _npRespawnAt; Vector3 _npDeathPos, _npSpawn; string _npKiller = "";
    System.Random _npRng = new(24);
    Node3D _npRoot; Label _npHpLbl, _npDeathLbl; CanvasLayer _npHud; int _npKills, _npPlayerDeaths;
    readonly List<(PathViz pv, bool vis)> _npHidden = new();
    bool NpPlayerDead => _npDead;
    const float NpWalk = 1.6f, NpJog = 3f, NpRun = 4f, NpLoseTime = 10f, NpEye = 1.6f;

    // weapons of the simulation: damage per hit, effective range, shots per burst, time between shots / bursts
    static readonly (string Name, float Dmg, float Range, int Burst, float Gap, float Pause)[] NpWeapons =
    {
        ("MP5", 9f, 40f, 4, 0.11f, 1.1f), ("LR-300", 12f, 60f, 3, 0.13f, 1.2f), ("shotgun", 28f, 15f, 1, 1f, 1.1f), ("pistol", 15f, 30f, 1, 0.5f, 0.4f), ("M249", 11f, 55f, 6, 0.1f, 1.4f),
    };

    // ---------------------------------------------------------------- start / stop
    void NpPlayEnter()
    {
        NpPlayClear();
        _npActive = true; _npT = 0; _npRng = new System.Random(24);
        _npHp = 100f; _npDead = false; _npKills = 0; _npPlayerDeaths = 0;
        _npSpawn = _player != null ? _player.GlobalPosition : Vector3.Zero;
        _npRoot = new Node3D { Name = "NpcPatrols" };
        (_playRoot ?? (Node)this).AddChild(_npRoot);
        foreach (var p in NpLive)
        {
            if (p.Pv.Mesh != null && IsInstanceValid(p.Pv.Mesh)) { _npHidden.Add((p.Pv, p.Pv.Mesh.Visible)); p.Pv.Mesh.Visible = false; }
            var nodes = p.Pv.Data.nodes; if (!p.Cfg.Enabled || nodes == null || nodes.Length < 2) continue;
            var t = NpTypes[NpTypeIx(p.Cfg.Type)];
            for (int k = 0; k < p.Cfg.Count; k++)
            {
                var b = new NpBot { P = p, K = k, Ix = _npBots.Count, MaxHp = p.Cfg.Health > 0f ? p.Cfg.Health : t.Hp };
                NpReset(b);
                var body = new StaticBody3D { Name = "Scientist" + b.Ix, CollisionLayer = 1, CollisionMask = 0 };
                body.AddChild(new CollisionShape3D { Shape = new CapsuleShape3D { Radius = 0.35f, Height = 1.8f }, Position = new Vector3(0, 0.9f, 0) });
                body.SetMeta("npcp", b.Ix);
                _npRoot.AddChild(body); body.GlobalPosition = b.Pos;
                b.Body = body;
                _npBots.Add(b);
            }
        }
        if (_npBots.Count > 0) GD.Print($"[npcpatrol] play mode: {_npBots.Count} scientist(s) on {NpLive.Count(p => p.Cfg.Enabled)} patrol(s)");
    }

    // a scientist at its start, full health, patrolling
    void NpReset(NpBot b)
    {
        var p = b.P; var g = p.Pv.Data.nodes.Select(NpG).ToList();
        b.Pos = NpStartAt(g, p.Cfg.Loop && g.Count >= 3, b.K, p.Cfg.Count, out b.Next, out b.Dir);
        b.Pos.Y = NpGroundY(b.Pos.X, b.Pos.Z, b.Pos.Y);
        b.Next = NpNearestNode(b); b.Dir = 1; b.Stopped = false;   // the server extension: nearest node first, then forwards
        b.From = b.Pos; b.Hp = b.MaxHp; b.Mode = 0; b.WaitT = 0f; b.Vel = Vector3.Zero; b.Burst = 0; b.LastSeen = -99; b.Why = "";
        var to = g[b.Next] - b.Pos; b.Yaw = to.LengthSquared() > 1e-4f ? Mathf.Atan2(-to.X, -to.Z) : 0f;
    }

    void NpPlayClear()
    {
        foreach (var b in _npBots) { if (b.Av?.Root != null && IsInstanceValid(b.Av.Root)) b.Av.Root.QueueFree(); }
        _npBots.Clear();
        if (_npRoot != null && IsInstanceValid(_npRoot)) _npRoot.QueueFree();
        _npRoot = null;
        foreach (var (pv, vis) in _npHidden) if (pv.Mesh != null && IsInstanceValid(pv.Mesh)) pv.Mesh.Visible = vis;
        _npHidden.Clear();
        _npActive = false; _npDead = false;
        if (_npHud != null && IsInstanceValid(_npHud)) _npHud.Visible = false;
    }

    // PlayItemsExit hook
    void NpPlayExit() { NpPlayClear(); if (_npHpLbl != null && IsInstanceValid(_npHpLbl)) _npHpLbl.Visible = false; }

    // ---------------------------------------------------------------- per frame (PlayAvatarTick hook)
    void NpPlayTick(float dt)
    {
        if (!_playMode || _player == null) return;
        if (!_npActive) NpPlayEnter();
        if (_npBots.Count == 0) { NpHud(); return; }
        NpStep(Mathf.Min(dt, 0.1f));
        NpVisuals(dt);
        if (_npDead)
        {
            _player.GlobalPosition = _npDeathPos; _player.Velocity = Vector3.Zero;
            if (!_playThird) { float k = Mathf.Clamp((float)(_npT - (_npRespawnAt - 5.0)) / 0.6f, 0f, 1f); _cam.GlobalPosition = _npDeathPos + Vector3.Up * Mathf.Lerp(PlayEye, 0.35f, k); _cam.GlobalRotation = new Vector3(Mathf.Lerp(_pPitch, 0.5f, k), _pYaw, 1.2f * k); }
        }
        NpHud();
    }

    Vector3 NpPlayerFeet => _player != null ? _player.GlobalPosition : Vector3.Zero;
    float NpPlayerEye => _playCrouch ? 1.1f : NpEye;

    // ground under a scientist: the floor near refY (prefab colliders exist near the player), else the terrain when refY
    // is near it, else refY (a node off the ground, e.g. a monument floor without colliders here)
    float NpGroundY(float x, float z, float refY)
    {
        if (_playMode && _player != null && new Vector2(x - _player.GlobalPosition.X, z - _player.GlobalPosition.Z).Length() < 110f)
        {
            var q = PhysicsRayQueryParameters3D.Create(new Vector3(x, refY + 1.2f, z), new Vector3(x, refY - 2.5f, z), 1u);
            q.Exclude = NpExclude();
            var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
            if (hit.Count > 0) return ((Vector3)hit["position"]).Y;
        }
        float h = HeightAt(x, z);
        return Mathf.Abs(refY - h) < 2f || refY < h ? h : refY;
    }

    Godot.Collections.Array<Rid> NpExclude()
    {
        var a = new Godot.Collections.Array<Rid>();
        if (_player != null) a.Add(_player.GetRid());
        foreach (var b in _npBots) if (b.Body != null && IsInstanceValid(b.Body)) a.Add(b.Body.GetRid());
        return a;
    }

    // clear line from a scientist's eyes to the player's head (terrain + prefab colliders)
    bool NpLos(Vector3 from, Vector3 to)
    {
        var q = PhysicsRayQueryParameters3D.Create(from, to, 1u);
        q.Exclude = NpExclude();
        if (GetWorld3D().DirectSpaceState.IntersectRay(q).Count > 0) return false;
        var d = to - from; float len = d.Length();
        return !(RayTerrain(from, d / Mathf.Max(len, 1e-3f), out var th) && th.DistanceTo(from) < len - 0.3f);
    }

    // ---------------------------------------------------------------- simulation step
    void NpStep(float dt)
    {
        _npT += dt;
        if (_npDead && _npT >= _npRespawnAt) NpPlayerRespawn();
        var pp = NpPlayerFeet; var head = pp + Vector3.Up * NpPlayerEye;
        float pSpeed = _player != null ? new Vector2(_player.Velocity.X, _player.Velocity.Z).Length() : 0f;
        foreach (var b in _npBots)
        {
            var c = b.P.Cfg; var nodes = b.P.Pv.Data.nodes; int n = nodes.Length;
            bool loop = c.Loop && n >= 3;
            if (b.Mode == 3)
            {
                if (_npT >= b.RespawnAt) { NpReset(b); if (b.Av != null) PvpAnimStop(b.Av); if (b.Body != null && IsInstanceValid(b.Body)) b.Body.CollisionLayer = 1; }
                continue;
            }
            var old = b.Pos;
            float d = _npDead || _player == null ? float.MaxValue : b.Pos.DistanceTo(pp);
            // sight / hearing (line of sight at most 5 times a second)
            bool see = false;
            if (d <= c.Aggro * (b.Mode == 1 ? 2.5f : 1f))
            {
                var fw = new Vector3(-Mathf.Sin(b.Yaw), 0f, -Mathf.Cos(b.Yaw)); var to = (pp - b.Pos) with { Y = 0f };
                bool cone = b.Mode == 1 || d < c.Aggro / 3f || (to.LengthSquared() > 1e-4f && fw.Dot(to.Normalized()) > 0.26f);
                if (cone)
                {
                    if (_npT >= b.LosAt) { b.LosAt = _npT + 0.2; b.LosOk = NpLos(b.Pos + Vector3.Up * NpEye, head); }
                    see = b.LosOk;
                }
            }
            if (see) { b.LastSeen = _npT; b.LastKnown = pp; if (b.Mode != 1) NpAggro(b, d < c.Aggro / 3f ? "heard you" : "saw you"); }
            if (b.Mode == 1)
            {
                if (_npDead || _npT - b.LastSeen > NpLoseTime || d > c.Aggro * 2.5f)
                {
                    b.Mode = 2; b.Returns++; b.Why = _npDead ? "you died" : d > c.Aggro * 2.5f ? "you got away" : "lost sight of you";
                    b.Next = NpNearestNode(b); b.From = b.Pos;
                }
                else
                {
                    var w = NpWeapons[NpTypes[NpTypeIx(c.Type)].Weapon];
                    if (see && d <= w.Range)
                    {
                        b.Yaw = NpFace(b.Pos, pp, b.Yaw);
                        if (_npT >= b.NextShot) NpFire(b, w, d, pSpeed, head);
                    }
                    else
                    {
                        var tgt = see ? pp : b.LastKnown;
                        if (new Vector2(tgt.X - b.Pos.X, tgt.Z - b.Pos.Z).Length() > 1.2f) NpMove(b, tgt, NpRun * dt, b.Pos.Y);
                    }
                }
            }
            if (b.Mode == 2)
            {
                var tgt = NpG(nodes[b.Next]);
                if (NpMove(b, tgt, NpJog * dt, NpSegY(b, tgt))) { b.Mode = 0; b.Why = ""; b.Stopped = false; NpAdvance(b, n, loop); }
            }
            else if (b.Mode == 0)
            {
                var tgt = NpG(nodes[b.Next]);
                if (b.Stopped) { }
                else if (b.WaitT > 0f) { b.WaitT -= dt; if (b.WaitT <= 0f) NpAdvance(b, n, loop); }
                else if (NpMove(b, tgt, NpSpeedAt(b.P, b.Next) * dt, NpSegY(b, tgt)))
                {
                    float w = NpWaitAt(b.P, b.Next);
                    if (w > 0f) b.WaitT = w; else NpAdvance(b, n, loop);
                }
            }
            if (b.Mode is 1 or 2)   // fighting / going back: don't run into the same spot as another scientist
                foreach (var o in _npBots)
                {
                    if (o == b || o.Mode == 3) continue;
                    var dd = new Vector2(b.Pos.X - o.Pos.X, b.Pos.Z - o.Pos.Z); float l = dd.Length();
                    if (l >= 0.9f) continue;
                    var push = (l > 1e-3f ? dd / l : new Vector2(b.Ix < o.Ix ? 1f : -1f, 0f)) * (0.9f - l) * 0.5f;
                    b.Pos.X += push.X; b.Pos.Z += push.Y;
                }
            b.Vel = dt > 0f ? (b.Pos - old) / dt : Vector3.Zero;
            b.Walked += new Vector2(b.Pos.X - old.X, b.Pos.Z - old.Z).Length();
        }
    }

    void NpAdvance(NpBot b, int n, bool loop)
    {
        b.From = NpG(b.P.Pv.Data.nodes[b.Next]); int dir0 = b.Dir;
        if (b.P.Cfg.Route == 2 && b.Next + b.Dir >= n) { b.Stopped = true; return; }   // once: stays at the last node
        b.Next = NpNext(b.Next, ref b.Dir, n, loop);
        if (b.Dir != dir0) b.Turns++;
    }

    int NpNearestNode(NpBot b)
    {
        var nodes = b.P.Pv.Data.nodes; int best = 0; float bd = float.MaxValue;
        for (int i = 0; i < nodes.Length; i++) { float d = NpG(nodes[i]).DistanceSquaredTo(b.Pos); if (d < bd) { bd = d; best = i; } }
        return best;
    }

    // height while walking to a node: between the last node and it (on the ground when both are near it)
    float NpSegY(NpBot b, Vector3 tgt)
    {
        float total = new Vector2(tgt.X - b.From.X, tgt.Z - b.From.Z).Length(), left = new Vector2(tgt.X - b.Pos.X, tgt.Z - b.Pos.Z).Length();
        float t = total > 1e-3f ? Mathf.Clamp(1f - left / total, 0f, 1f) : 1f;
        return Mathf.Lerp(b.From.Y, tgt.Y, t);
    }

    static float NpFace(Vector3 from, Vector3 to, float cur) { var d = to - from; return d.X * d.X + d.Z * d.Z > 1e-4f ? Mathf.Atan2(-d.X, -d.Z) : cur; }

    // a step towards tgt (flat), on the ground; true when there
    bool NpMove(NpBot b, Vector3 tgt, float step, float refY)
    {
        var d = new Vector2(tgt.X - b.Pos.X, tgt.Z - b.Pos.Z); float len = d.Length();
        if (len <= Mathf.Max(step, 0.05f)) { b.Pos = new Vector3(tgt.X, NpGroundY(tgt.X, tgt.Z, refY), tgt.Z); return true; }
        var m = d / len * step;
        float x = b.Pos.X + m.X, z = b.Pos.Z + m.Y;
        b.Pos = new Vector3(x, NpGroundY(x, z, refY), z);
        b.Yaw = Mathf.Atan2(-m.X, -m.Y);
        return false;
    }

    void NpAggro(NpBot b, string why)
    {
        if (b.Mode == 3 || _npDead) return;
        bool was = b.Mode == 1;
        b.Mode = 1; b.Why = why; b.LastKnown = NpPlayerFeet;
        if (b.LastSeen < _npT - 0.01) b.LastSeen = _npT;
        if (was) return;
        b.Aggros++; b.NextShot = _npT + 0.6; b.Burst = 0; b.WaitT = 0f;
        foreach (var o in _npBots)   // the rest of the patrol close by joins in
            if (o != b && o.P == b.P && o.Mode is 0 or 2 && o.Pos.DistanceTo(b.Pos) < 20f) NpAggro(o, "helps");
    }

    void NpFire(NpBot b, (string Name, float Dmg, float Range, int Burst, float Gap, float Pause) w, float d, float pSpeed, Vector3 head)
    {
        if (b.Burst <= 0) b.Burst = w.Burst;
        b.Burst--; b.Shots++;
        b.NextShot = _npT + (b.Burst > 0 ? w.Gap : w.Pause + _npRng.NextDouble() * 0.4);
        float p = Mathf.Clamp(0.7f - d / w.Range * 0.5f, 0.15f, 0.7f) * (pSpeed > 4f ? 0.6f : pSpeed > 1f ? 0.8f : 1f);
        if (b.P.Cfg.Aim > 0f) p = Mathf.Clamp(p / b.P.Cfg.Aim, 0.05f, 0.95f);   // the patrol's Aim cone ×: narrower hits more
        bool hit = _npRng.NextDouble() < p;
        var muzzle = (b.Av != null ? PvpHandPos(b.Av) : null) ?? b.Pos + Vector3.Up * 1.45f;
        var at = hit ? head + Vector3.Down * 0.45f : head + new Vector3((float)_npRng.NextDouble() - 0.5f, (float)_npRng.NextDouble() * 0.8f - 0.2f, (float)_npRng.NextDouble() - 0.5f) * 2.5f;
        if (b.Av != null && IsInstanceValid(b.Av.Root)) { PvpAnimPlay(b.Av, "3p_revolver_attack", 0); PvpShotFx(muzzle, at, 0, false); }
        if (!hit) return;
        b.Hits++;
        float dmg = w.Range > 20f ? w.Dmg * Mathf.Lerp(1f, 0.8f, Mathf.Clamp((d - 10f) / 50f, 0f, 1f)) : w.Dmg * Mathf.Clamp(1.3f - d / w.Range, 0.3f, 1f);
        if (b.P.Cfg.Damage > 0f) dmg *= b.P.Cfg.Damage;   // the patrol's Damage ×
        NpHurtPlayer(dmg, b, at);
    }

    void NpHurtPlayer(float dmg, NpBot b, Vector3 at)
    {
        if (_npDead || _player == null) return;
        _npHp = Mathf.Max(0f, _npHp - dmg);
        _pvpHurtAt = CoopNow;
        if (IsInsideTree() && _playMode) { PvpBlood(at, _npHp <= 0f ? 10 : 3); PvpSound("fleshbullet", at, -2f); }
        if (_npHp > 0f) return;
        _npDead = true; _npRespawnAt = _npT + PvpRespawnDelay; _npDeathPos = _player.GlobalPosition; _npPlayerDeaths++;
        _npKiller = $"{NpTypes[NpTypeIx(b.P.Cfg.Type)].Name} ({NpWeapons[NpTypes[NpTypeIx(b.P.Cfg.Type)].Weapon].Name}, {b.Pos.DistanceTo(_npDeathPos):0} m)";
        if (_playAvatar != null) PvpAnimPlay(_playAvatar, "devanim_death_stand_front1", 2);
        PiToast("Killed by a scientist");
        GD.Print($"[npcpatrol] the player was killed by scientist {b.Ix} ({_npKiller})");
    }

    void NpPlayerRespawn()
    {
        _npDead = false; _npHp = 100f;
        if (_player != null)
        {
            _player.GlobalPosition = _npSpawn + Vector3.Up * 0.05f; _player.Velocity = Vector3.Zero;
            UpdateTerrainPatch(true); RefreshPlayBodies(true);
        }
        if (_playAvatar != null) PvpAnimStop(_playAvatar);
        GD.Print("[npcpatrol] the player respawned where play mode started");
    }

    // ---------------------------------------------------------------- the player's attacks (PvP weapons)
    // PlayItems.cs PiAttack hook: a scientist under the crosshair within the held item's reach
    bool NpMelee(int tool)
    {
        if (_npBots.Count == 0 || _player == null || tool == ToolPlanner) return false;
        var wp = PvpW(tool);
        PiRay(out var from, out var dir);
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * (wp.Reach + wp.Radius + 0.35f), 1u);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        if (hit.Count == 0 || hit["collider"].AsGodotObject() is not Node col || !col.HasMeta("npcp")) return false;
        NpHitBot(col.GetMeta("npcp").AsInt32(), tool, (Vector3)hit["position"], from.DistanceTo((Vector3)hit["position"]));
        return true;
    }

    // CoopPvp.cs PvpFire hook: every revolver shot; a scientist hit takes damage, the others within twice their range hear it
    void NpShot(Vector3 from, Godot.Collections.Dictionary hit, Vector3 at)
    {
        if (_npBots.Count == 0) return;
        if (hit != null && hit.Count > 0 && hit["collider"].AsGodotObject() is Node col && col.HasMeta("npcp")) NpHitBot(col.GetMeta("npcp").AsInt32(), ToolRevolver, at, from.DistanceTo(at));
        foreach (var b in _npBots) if (b.Mode is 0 or 2 && b.Pos.DistanceTo(from) < b.P.Cfg.Aggro * 2f) NpAggro(b, "heard a shot");
    }

    // public for the verifier too: damage with the PvP weapon numbers
    string NpHitBot(int i, int tool, Vector3 at, float dist)
    {
        if (i < 0 || i >= _npBots.Count) return "no such scientist";
        var b = _npBots[i]; if (b.Mode == 3) return "already dead";
        var w = PvpW(tool);
        float dmg = w.Ranged ? w.Dmg * PvpRevolverFalloff(dist) : w.Dmg;
        b.Hp = Mathf.Max(0f, b.Hp - dmg);
        if (at == Vector3.Zero || at.DistanceTo(b.Pos) > 3f) at = b.Pos + Vector3.Up * 1.25f;
        if (IsInsideTree() && _playMode)
        {
            PvpBlood(at, b.Hp <= 0f ? 12 : 5);
            PvpSound(tool == ToolRevolver ? "fleshbullet" : "flesh", at, -2f);
            PvpNumber(at + Vector3.Up * 0.35f, dmg, new Color(1f, 0.9f, 0.35f));
            _pvpHitMarkAt = CoopNow; PvpSound("hitmarker", _cam.GlobalPosition, -6f);
        }
        if (b.Hp <= 0f)
        {
            b.Mode = 3; b.Deaths++; b.RespawnAt = _npT + b.P.Cfg.Respawn; b.Why = "dead"; b.Vel = Vector3.Zero; _npKills++;
            if (b.Av != null) { var to = NpPlayerFeet - b.Pos; var fw = new Vector3(-Mathf.Sin(b.Yaw), 0, -Mathf.Cos(b.Yaw)); PvpAnimPlay(b.Av, fw.Dot(to) >= 0f ? "devanim_death_stand_front1" : "devanim_death_stand_back1", 2); }
            if (b.Body != null && IsInstanceValid(b.Body)) b.Body.CollisionLayer = 0;
            if (_playMode) PiToast($"Killed a scientist — it comes back in {b.P.Cfg.Respawn:0} s");
            return "killed";
        }
        if (b.Av != null) PvpAnimPlay(b.Av, at.Y - b.Pos.Y > 1.45f ? "3p_hit_reaction_head" : "3p_hit_reaction_chest", 1);
        NpAggro(b, "was shot");
        b.LastSeen = _npT; b.LastKnown = NpPlayerFeet;
        return $"hit {dmg:0}, {b.Hp:0} left";
    }

    // ---------------------------------------------------------------- models, labels, HUD
    void NpVisuals(float dt)
    {
        if (_npRoot == null || !IsInstanceValid(_npRoot)) return;
        var cam = _cam.GlobalPosition; bool built = false;
        foreach (var b in _npBots)
        {
            if (b.Body != null && IsInstanceValid(b.Body)) b.Body.GlobalPosition = b.Pos;
            float d = cam.DistanceTo(b.Pos);
            if (b.Av == null && d < 220f && !built)
            {
                built = true;
                b.Av = SimAvatar(HumanNpcSuit(b.P.Cfg.Type));
                if (b.Av?.Root != null) { b.Av.Root.Name = "Scientist"; _npRoot.AddChild(b.Av.Root); PvpHeldSet(b.Av, ToolRevolver); if (b.Mode == 3) PvpAnimPlay(b.Av, "devanim_death_stand_front1", 3); }
                b.Tag = new Label3D { Name = "ScientistTag", FontSize = 26, PixelSize = 0.0015f, FixedSize = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = false, OutlineSize = 8, OutlineModulate = new Color(0, 0, 0, 0.85f), Modulate = new Color(1f, 0.85f, 0.8f) };
                _npRoot.AddChild(b.Tag);
            }
            else if (b.Av != null && d > 260f)
            {
                if (b.Av.Root != null && IsInstanceValid(b.Av.Root)) b.Av.Root.QueueFree();
                if (b.Tag != null && IsInstanceValid(b.Tag)) b.Tag.QueueFree();
                b.Av = null; b.Tag = null; continue;
            }
            if (b.Av?.Root == null || !IsInstanceValid(b.Av.Root)) continue;
            AnimAvatarTick(b.Av, new AnimIn { Vel = b.Mode == 3 ? Vector3.Zero : b.Vel, Yaw = b.Yaw, Grounded = true }, dt);
            b.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, b.Av.BodyYaw), b.Pos);
            if (b.Tag != null && IsInstanceValid(b.Tag))
            {
                string t = b.Mode == 3 ? "" : (b.Mode == 1 ? "! " : "") + (b.Hp < b.MaxHp ? $"♥{b.Hp:0}" : "");
                if (t != b.TagText) { b.TagText = t; b.Tag.Text = t; b.Tag.Modulate = b.Mode == 1 ? new Color(1f, 0.45f, 0.35f) : new Color(1f, 0.85f, 0.8f); }
                b.Tag.Visible = t != "" && d < 80f;
                b.Tag.GlobalPosition = b.Pos + Vector3.Up * 2.05f;
            }
        }
    }

    void NpHud()
    {
        bool show = _playMode && _npBots.Count > 0;
        if (_playHud != null && IsInstanceValid(_playHud) && (_npHpLbl == null || !IsInstanceValid(_npHpLbl)))
        {
            _npHpLbl = new Label { Name = "NpcHealth" };
            _npHpLbl.AddThemeFontSizeOverride("font_size", 20); _npHpLbl.AddThemeConstantOverride("outline_size", 6); _npHpLbl.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _npHpLbl.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
            _npHpLbl.OffsetLeft = 18; _npHpLbl.OffsetTop = -152; _npHpLbl.OffsetBottom = -126;
            _playHud.AddChild(_npHpLbl);
        }
        if (_npHpLbl != null && IsInstanceValid(_npHpLbl))
        {
            _npHpLbl.Visible = show;
            int fighting = _npBots.Count(b => b.Mode == 1);
            string t = (_npDead ? "DEAD" : $"Health {_npHp:0}") + (fighting > 0 ? $"   ·   {fighting} scientist(s) attacking" : "");
            if (_npHpLbl.Text != t) _npHpLbl.Text = t;
            _npHpLbl.Modulate = _npDead || CoopNow - _pvpHurtAt < 0.35 ? new Color(1f, 0.35f, 0.3f) : _npHp < 40f ? new Color(1f, 0.75f, 0.4f) : Colors.White;
        }
        if (_npHud == null || !IsInstanceValid(_npHud))
        {
            _npHud = new CanvasLayer { Name = "NpcDeathHud", Layer = 9 }; AddChild(_npHud);
            _npDeathLbl = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Modulate = new Color(1f, 0.82f, 0.78f) };
            _npDeathLbl.AddThemeFontSizeOverride("font_size", 30); _npDeathLbl.AddThemeConstantOverride("outline_size", 7); _npDeathLbl.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.9f));
            _npDeathLbl.SetAnchorsPreset(Control.LayoutPreset.FullRect); _npDeathLbl.OffsetTop = -120;
            _npHud.AddChild(_npDeathLbl);
        }
        _npHud.Visible = show && _npDead;
        if (_npDead)
        {
            double left = System.Math.Max(0.0, _npRespawnAt - _npT);
            string t = $"Killed by a {_npKiller}\n\n" + (left > 0.05 ? $"Respawning in {System.Math.Ceiling(left):0} s" : "Respawning…");
            if (_npDeathLbl.Text != t) _npDeathLbl.Text = t;
            if (_pvpFlash != null && IsInstanceValid(_pvpFlash)) _pvpFlash.Color = new Color(0.6f, 0f, 0f, 0.35f);
        }
    }
}
