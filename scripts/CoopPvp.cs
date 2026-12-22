using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AssetStudio;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Node = Godot.Node;
using NV = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;

namespace RustBuild;

// PvP in co-op play mode (batch 13). Every swing and shot goes to everyone (PvpFx, stamped by the host): the attacker's
// avatar plays the game's 3p attack clip with the held world model in its r_prop bone, everyone hears the swing / shot.
// Hits are decided by the host (CoopPlay.cs CoopHostPlayHit: PvP setting, roles, reach / range, the weapon's repeat delay,
// nobody dead) with the game's weapon numbers; the host's Health event carries the weapon, hit point and damage, so all
// editors show the same blood, damage number and hit reaction, the attacker a hit marker. At 0 the victim plays a death
// clip, the host sends a kill (feed for everyone, "killed by" screen for the victim), and after 5 s the victim stands up
// on the floor near where they died (away from the killer). PvpState (host → all) carries the PvP setting, health,
// deaths, held items and scores: once to every editor that finished loading (late joiners), on changes and every 10 s.
public partial class Main
{
    const int ToolRevolver = 7;
    const float PvpRespawnDelay = 5f, PvpBodyRange = 160f;
    enum PvpFxKind : byte { Swing = 1, Shot = 2, Held = 3, Kill = 4 }

    // The game's numbers (client bundles): BaseMelee / BaseProjectile on the weapons' .entity prefabs — damage = sum of
    // damageTypes, reach = maxDistance + attackRadius, delay = repeatDelay; revolver = pistolbullet 50 bullet × damageScale
    // 0.7, ×1 → ×0.8 from 10 to 60 m (damageDistances / damageMultipliers), 8 rounds, reload 3.4 s, aim cone 0.75°.
    // Bare hands can't attack in the game; here they do 5.
    readonly record struct PvpWeapon(string Name, float Dmg, float Reach, float Radius, float Delay, string Clip, string Sound, bool Ranged);
    static PvpWeapon PvpW(int tool) => tool switch
    {
        ToolRock => new("Rock", 10f, 1.25f, 0.2f, 1.3f, "3p_hatchet_attack", "hatchet", false),
        ToolHatchet => new("Hatchet", 25f, 1.5f, 0.3f, 0.9f, "3p_hatchet_attack", "hatchet", false),
        ToolPickaxe => new("Pickaxe", 30f, 1.5f, 0.3f, 1.5f, "3p_pickaxe_attack", "pickaxe", false),
        ToolTorch => new("Torch", 5f, 1.5f, 0.2f, 1.3f, "3p_torch_attack", "torch", false),
        ToolFlashlight => new("Flashlight", 15f, 1.5f, 0.3f, 1.0f, "3p_flashlight_attack", "hatchet", false),
        ToolRevolver => new("Revolver", 35f, 300f, 0f, 0.175f, "3p_revolver_attack", "revolver", true),
        ToolPlanner => new("Building Plan", 0f, 0f, 0f, 0.45f, null, null, false),
        _ => new("Hand", 5f, 1.25f, 0.2f, 0.6f, "3p_hatchet_attack", "hatchet", false),
    };
    static float PvpRevolverFalloff(float d) => Mathf.Lerp(1f, 0.8f, Mathf.Clamp((d - 10f) / 50f, 0f, 1f));
    float PvpRepeatDelay(int tool) => PvpW(tool).Delay;
    int PvpMode => !_coopPvp ? 0 : _coopViewerAttack ? 2 : 1;   // 0 off, 1 on (viewers can't attack), 2 on for everyone
    static string PvpModeName(int m) => m switch { 0 => "off", 1 => "on (not viewers)", _ => "on" };

    readonly Dictionary<int, byte> _pvpHeld = new();          // peer → held hotbar slot (255: not in play mode)
    readonly Dictionary<int, double> _pvpDeadAt = new();      // peer → when it died (this editor's clock)
    readonly Dictionary<int, (int k, int d)> _pvpScore = new();
    readonly HashSet<int> _pvpStateSent = new();
    readonly Dictionary<int, (double t, int n)> _pvpRate = new();
    readonly List<(string text, double at, Color col)> _pvpFeed = new();
    int _pvpAmmo = 8, _pvpModeSent = -1, _pvpKiller = -1; double _pvpReloadAt, _pvpNextState, _pvpHitMarkAt = -9, _pvpHurtAt = -9, _pvpRespawnAskAt; bool _pvpTeleported;
    byte _pvpHeldSent = 254; float _pvpRecoil; Vector3 _pvpDeathPos; string _pvpKillHow = "";
    int _pvpSwingsSent, _pvpSwingsSeen, _pvpShotsSeen, _pvpKillsSeen, _pvpRespawns, _pvpStatesIn, _pvpFxShown; ulong _pvpTickFrame;
    CanvasLayer _pvpHud; VBoxContainer _pvpFeedBox; Label _pvpDeathLbl, _pvpMarker, _pvpAmmoLbl; ColorRect _pvpFlash;
    sealed class PvpTemp { public Node3D Node; public double Until, Born; public Vector3 Vel; public bool Fade; }
    readonly List<PvpTemp> _pvpTemp = new();

    // ---------------------------------------------------------------- messages
    byte[] PvpFxBytes(PvpFxKind k, int tool, System.Action<BinaryWriter> rest) => Bytes(w => { w.Write((byte)k); w.Write(_coopPeerId); w.Write((byte)tool); rest?.Invoke(w); });
    void PvpSendFx(byte[] pl) { if (!CoopActive || !_coopReady) return; if (_coopClient) CoopSend(_coopLink, CoopMsg.PvpFx, pl); else CoopBroadcast(CoopMsg.PvpFx, pl); }

    // Host: a player's swing / shot / held item. The host stamps the sender, limits the rate and passes it on.
    void CoopPvpHostIn(CoopPeer p, CoopMsg t, byte[] pl)
    {
        if (t != CoopMsg.PvpFx || pl.Length < 6) return;
        var kind = (PvpFxKind)pl[0];
        if (kind is not (PvpFxKind.Swing or PvpFxKind.Shot or PvpFxKind.Held)) return;   // kills only come from the host
        double now = CoopNow;
        var (t0, n) = _pvpRate.GetValueOrDefault(p.Id, (now, 0));
        if (now - t0 > 1.0) { t0 = now; n = 0; }
        _pvpRate[p.Id] = (t0, ++n);
        if (n > 12) return;   // more than 12 a second: dropped
        System.BitConverter.TryWriteBytes(new System.Span<byte>(pl, 1, 4), p.Id);
        CoopBroadcast(CoopMsg.PvpFx, pl, p);
        PvpFxIn(pl);
    }

    void CoopPvpClientIn(CoopMsg t, byte[] pl)
    {
        if (t == CoopMsg.PvpFx) PvpFxIn(pl);
        else if (t == CoopMsg.PvpState) PvpStateIn(pl);
    }

    // Everyone: show a swing / shot, note a held item, add a kill to the feed.
    void PvpFxIn(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var kind = (PvpFxKind)r.ReadByte(); int id = r.ReadInt32(); int tool = r.ReadByte();
        switch (kind)
        {
            case PvpFxKind.Held: _pvpHeld[id] = (byte)tool; return;
            case PvpFxKind.Swing:
            {
                var from = CoopRV(r); var dir = CoopRV(r);
                _pvpSwingsSeen++;
                if (id == _coopPeerId) return;
                var w = PvpW(tool);
                PvpSound(w.Sound, from + dir * 0.5f, -4f);
                var av = PvpAvatarOf(id); if (av != null) PvpAnimPlay(av, w.Clip, 0);
                _pvpHeld[id] = (byte)tool;
                return;
            }
            case PvpFxKind.Shot:
            {
                var muzzle = CoopRV(r); var at = CoopRV(r); byte hk = r.ReadByte();
                _pvpShotsSeen++;
                if (id == _coopPeerId) return;
                var av = PvpAvatarOf(id);
                if (av != null) { PvpAnimPlay(av, PvpW(tool).Clip, 0); var hand = PvpHandPos(av); if (hand != null) muzzle = hand.Value; }
                PvpShotFx(muzzle, at, hk, false);
                _pvpHeld[id] = (byte)tool;
                return;
            }
            case PvpFxKind.Kill:
            {
                int victim = r.ReadInt32(); float dist = r.ReadSingle();
                _pvpKillsSeen++;
                string kn = _coopNames.GetValueOrDefault(id, "someone"), vn = _coopNames.GetValueOrDefault(victim, "someone"), how = $"{PvpW(tool).Name}, {dist:0.0} m";
                var sk = _pvpScore.GetValueOrDefault(id); _pvpScore[id] = (sk.k + 1, sk.d);
                var sv = _pvpScore.GetValueOrDefault(victim); _pvpScore[victim] = (sv.k, sv.d + 1);
                if (victim == _coopPeerId) { _pvpKiller = id; _pvpKillHow = how; }
                PvpFeedAdd($"{kn}  killed  {vn}   ({how})", id == _coopPeerId ? new Color(1f, 0.85f, 0.4f) : victim == _coopPeerId ? new Color(1f, 0.45f, 0.4f) : Colors.White);
                GD.Print($"[pvp] {kn} killed {vn} ({how})");
                return;
            }
        }
    }

    // Host: someone died (CoopHostPlayHit).
    void PvpHostKill(int killer, int victim, int tool, float dist)
    {
        _pvpDeadAt[victim] = CoopNow;
        var pl = Bytes(w => { w.Write((byte)PvpFxKind.Kill); w.Write(killer); w.Write((byte)tool); w.Write(victim); w.Write(dist); });
        CoopBroadcast(CoopMsg.PvpFx, pl);
        PvpFxIn(pl);
    }

    // Host: PvP setting + per-player state (health, dead for how much longer, held item, kills / deaths).
    byte[] PvpStateBytes()
    {
        double now = CoopNow;
        var ids = _coopNames.Keys.ToList();
        return Bytes(w =>
        {
            w.Write((byte)PvpMode); w.Write(PvpRespawnDelay); w.Write(ids.Count);
            foreach (var id in ids)
            {
                w.Write(id); w.Write(id == _coopPeerId ? _coopMyHp : CoopHpOf(id));
                w.Write(_pvpDeadAt.TryGetValue(id, out var d) ? (float)System.Math.Max(0.0, d + PvpRespawnDelay - now) : -1f);
                w.Write(_pvpHeld.GetValueOrDefault(id, (byte)255));
                var s = _pvpScore.GetValueOrDefault(id); w.Write(s.k); w.Write(s.d);
            }
        });
    }

    void PvpBroadcastState() { if (_coopHost) CoopBroadcast(CoopMsg.PvpState, PvpStateBytes()); }

    void PvpStateIn(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int mode = r.ReadByte(); r.ReadSingle(); int n = r.ReadInt32();
        _coopPvp = mode != 0; _coopViewerAttack = mode != 1; _pvpStatesIn++;
        double now = CoopNow;
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadInt32(); float hp = r.ReadSingle(); float dead = r.ReadSingle(); byte held = r.ReadByte(); int k = r.ReadInt32(), d = r.ReadInt32();
            _pvpHeld[id] = held; _pvpScore[id] = (k, d);
            if (id == _coopPeerId) continue;   // own health comes from the Health events
            _coopHp[id] = hp;
            if (dead >= 0f)
            {
                if (!_pvpDeadAt.ContainsKey(id)) { _pvpDeadAt[id] = now - (PvpRespawnDelay - dead); var av = PvpAvatarOf(id); if (av != null) PvpAnimPlay(av, "devanim_death_stand_front1", 3); }
            }
            else if (_pvpDeadAt.Remove(id)) { var av = PvpAvatarOf(id); if (av != null) PvpAnimStop(av); }
        }
    }

    // ---------------------------------------------------------------- local actions (PlayItems.cs PiAttack hooks)
    bool PvpBlocked() => CoopActive && _coopPlayDead;

    void PvpSwing(int tool)
    {
        PiRay(out var from, out var dir);
        var w = PvpW(tool);
        PvpSound(w.Sound, from + dir * 0.4f, -6f);
        if (_playAvatar != null) PvpAnimPlay(_playAvatar, w.Clip, 0);
        if (CoopActive && _coopReady) { _pvpSwingsSent++; PvpSendFx(PvpFxBytes(PvpFxKind.Swing, tool, x => { CoopWV(x, from); CoopWV(x, dir); })); }
    }

    // LMB with the revolver: ammo, the game's aim cone, a ray to 300 m; players → the host, animals → hunting.
    bool PvpFire()
    {
        if (_piSlot != ToolRevolver || _player == null) return false;
        double now = CoopNow;
        if (now < _pvpReloadAt) return true;
        if (_pvpAmmo <= 0) { PvpReload(); return true; }
        _pvpAmmo--; _piCooldown = PvpW(ToolRevolver).Delay; _pvpRecoil = 1f;
        PiRay(out var from, out var dir);
        var rng = new System.Random(System.Environment.TickCount);
        float cone = Mathf.DegToRad(0.75f) * Mathf.Sqrt((float)rng.NextDouble()), ca = (float)rng.NextDouble() * Mathf.Tau;
        var side = dir.Cross(Vector3.Up).LengthSquared() > 1e-4f ? dir.Cross(Vector3.Up).Normalized() : Vector3.Right;
        var upv = side.Cross(dir).Normalized();
        dir = (dir + (side * Mathf.Cos(ca) + upv * Mathf.Sin(ca)) * Mathf.Tan(cone)).Normalized();
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * 300f, 0xFFFFFFFF);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        Vector3 at = from + dir * 300f; byte hk = 0; int target = -1, sp = -1;
        if (hit.Count > 0)
        {
            at = (Vector3)hit["position"]; hk = 1;
            if (hit["collider"].AsGodotObject() is Node col)
            {
                if (col.HasMeta("coopPeer")) { target = col.GetMeta("coopPeer").AsInt32(); hk = 2; }
                else if (col.HasMeta("sp")) sp = col.GetMeta("sp").AsInt32();
            }
        }
        else if (RayTerrain(from, dir, out var th) && th.DistanceTo(from) < 300f) { at = th; hk = 1; }
        var muzzle = _piHand != null && GodotObject.IsInstanceValid(_piHand) ? _piHand.GlobalPosition + dir * 0.25f + Vector3.Up * 0.06f : from + dir * 0.5f;
        PvpShotFx(muzzle, at, hk, true);
        if (_playAvatar != null) PvpAnimPlay(_playAvatar, PvpW(ToolRevolver).Clip, 0);
        if (CoopActive && _coopReady) PvpSendFx(PvpFxBytes(PvpFxKind.Shot, ToolRevolver, x => { CoopWV(x, muzzle); CoopWV(x, at); x.Write(hk); }));
        NpShot(from, hit, at);   // NpcPatrolsPlay.cs: a scientist hit, the others hear it
        if (target >= 0) CoopPlaySendHit(target, ToolRevolver, at);
        else if (sp >= 0 && _spInst != null && sp < _spInst.Length && !_psGone.Contains(sp) && PsKind(sp) == PsAnimal) { var m = PsHit(sp, ToolRevolver, at); if (m != null) PiToast(m); }
        if (_pvpAmmo == 0) PiToast("Revolver empty — R to reload");
        return true;
    }

    void PvpReload()
    {
        if (_pvpAmmo >= 8 || CoopNow < _pvpReloadAt) return;
        _pvpReloadAt = CoopNow + 3.4; _pvpAmmo = 8;
        PvpSound("reload", _cam.GlobalPosition, -8f);
        PiToast("Reloading… (3.4 s)");
    }

    // PlayItemsInput hook: R reloads the held revolver.
    bool PvpInput(InputEvent e)
    {
        if (_piSlot != ToolRevolver || e is not InputEventKey k || !k.Pressed || k.Echo || k.Keycode != Key.R) return false;
        PvpReload(); return true;
    }

    // ---------------------------------------------------------------- Health events (CoopPlay.cs CoopPlayEvent hook)
    void PvpOnHealth(int target, float hp, int attacker, int tool, Vector3 at, float dmg)
    {
        double now = CoopNow;
        if (attacker < 0)   // respawned
        {
            if (_pvpDeadAt.Remove(target)) { _pvpRespawns++; var ra = PvpAvatarOf(target); if (ra != null) PvpAnimStop(ra); }
            if (target == _coopPeerId) { _pvpTeleported = false; _pvpKiller = -1; }
            return;
        }
        if (dmg <= 0f) return;
        var feet = CoopPeerFeet(target);
        if (at == Vector3.Zero || at.DistanceTo(feet) > 4f) at = feet + Vector3.Up * 1.25f;
        _pvpFxShown++;
        PvpBlood(at, hp <= 0f ? 12 : 5);
        PvpSound(tool == ToolRevolver ? "fleshbullet" : "flesh", at, -2f);
        PvpNumber(at + Vector3.Up * 0.35f, dmg, attacker == _coopPeerId ? new Color(1f, 0.9f, 0.35f) : target == _coopPeerId ? new Color(1f, 0.4f, 0.35f) : Colors.White);
        var av = PvpAvatarOf(target);
        var src = CoopPeerFeet(attacker);
        if (hp <= 0f)
        {
            _pvpDeadAt[target] = now;
            if (av != null) PvpAnimPlay(av, PvpDeathClip(target, src), 2);
        }
        else if (av != null) PvpAnimPlay(av, at.Y - feet.Y > 1.45f ? "3p_hit_reaction_head" : "3p_hit_reaction_chest", 1);
        if (attacker == _coopPeerId) { _pvpHitMarkAt = now; PvpSound("hitmarker", _cam.GlobalPosition, -6f); }
        if (target == _coopPeerId)
        {
            _pvpHurtAt = now;
            if (hp <= 0f) { _pvpDeathPos = _player != null ? _player.GlobalPosition : feet; _pvpKiller = attacker; _pvpKillHow = $"{PvpW(tool).Name}, {src.DistanceTo(feet):0.0} m"; _pvpTeleported = false; _pvpRespawnAskAt = 0; }
        }
    }

    // Falls away from the attacker: hit in front → the "front" death (falls back), from behind → "back".
    string PvpDeathClip(int target, Vector3 from)
    {
        float yaw = target == _coopPeerId ? _pYaw : _coopAnim.TryGetValue(target, out var s) ? s.Yaw : 0f;
        var fwd = new Vector3(-Mathf.Sin(yaw), 0, -Mathf.Cos(yaw)); var to = from - CoopPeerFeet(target); to.Y = 0;
        return to.LengthSquared() < 1e-4f || fwd.Dot(to) >= 0f ? "devanim_death_stand_front1" : "devanim_death_stand_back1";
    }

    // ---------------------------------------------------------------- respawn (CoopPlay.cs CoopPlayTick hook)
    void PvpRespawnTick()
    {
        if (!_coopPlayDead) return;
        double now = CoopNow;
        if (now < _coopRespawnAt || now < _pvpRespawnAskAt) return;
        _pvpRespawnAskAt = now + 1.0;   // the host may still be short of the delay: ask again each second
        if (_player != null && !_pvpTeleported)
        {
            _pvpTeleported = true;
            var spot = PvpRespawnSpot();
            _player.GlobalPosition = spot + Vector3.Up * 0.05f; _player.Velocity = Vector3.Zero;
            UpdateTerrainPatch(true); RefreshPlayBodies(true);
        }
        if (_coopHost) CoopHostRespawn(0);
        else CoopSend(_coopLink, CoopMsg.PlayHit, Bytes(w => w.Write((byte)CoopPlayKind.Respawn)));
    }

    // On the floor 4 m from where they died, on the side away from the killer (PlayStart.cs floor / shore search).
    Vector3 PvpRespawnSpot()
    {
        var at = _pvpDeathPos == Vector3.Zero && _player != null ? _player.GlobalPosition : _pvpDeathPos;
        var away = _pvpKiller >= 0 ? at - CoopPeerFeet(_pvpKiller) : new Vector3(1, 0, 0); away.Y = 0;
        away = away.LengthSquared() > 1e-4f ? away.Normalized() : new Vector3(1, 0, 0);
        var spot = PlayStartSpot(at + away * 4f + Vector3.Up * 2.5f, out var why);
        if (Mathf.Abs(spot.Y - at.Y) > 6f) spot = PlayStartSpot(at + Vector3.Up * 2.5f, out why);   // a cliff or a roof in the way: where they fell
        GD.Print($"[pvp] respawn on {why} at {spot}");
        return spot;
    }

    // ---------------------------------------------------------------- per frame
    // CoopPlay.cs CoopPlayTick hook (co-op running): state to late joiners / on changes, held item, scale-test bots.
    void PvpCoopTick()
    {
        double now = CoopNow;
        PvpTempTick();
        foreach (var id in _pvpDeadAt.Keys.Concat(_pvpHeld.Keys).Concat(_pvpScore.Keys).Where(k => !_coopNames.ContainsKey(k)).Distinct().ToList()) { _pvpDeadAt.Remove(id); _pvpHeld.Remove(id); _pvpScore.Remove(id); _pvpStateSent.Remove(id); _coopHp.Remove(id); }
        if (_coopHost)
        {
            foreach (var p in _coopPeers) if (p.Authed && p.Loaded && !p.Closing && _pvpStateSent.Add(p.Id)) CoopSend(p, CoopMsg.PvpState, PvpStateBytes());
            if (PvpMode != _pvpModeSent || now >= _pvpNextState)
            {
                bool changed = PvpMode != _pvpModeSent;
                _pvpModeSent = PvpMode; _pvpNextState = now + 10.0;
                if (changed || _coopAnim.Values.Any(s => s.Has && s.Mode == 1) || _playMode) PvpBroadcastState();
            }
            PvpBotsTick(now);
        }
        byte held = (byte)(_playMode && _player != null && !_coopPlayDead ? _piSlot : 255);
        if (held != _pvpHeldSent && _coopReady)
        {
            _pvpHeldSent = held; _pvpHeld[_coopPeerId] = held;
            PvpSendFx(PvpFxBytes(PvpFxKind.Held, held, null));
        }
        foreach (var (id, s) in _coopAnim)
        {
            if (s.Av?.Skel == null || !GodotObject.IsInstanceValid(s.Av.Skel)) continue;
            bool play = s.Has && s.Mode == 1;
            int h = _pvpHeld.TryGetValue(id, out var hb) && hb != 255 ? hb : -1;
            PvpHeldSet(s.Av, play && !_pvpDeadAt.ContainsKey(id) ? h : -1);
        }
        PvpHud();
    }

    // PlayAnim.cs PlayAvatarTick hook (play mode, after the camera): own avatar's held item, dead view, revolver kick, jump.
    void PvpPlayTick(float dt)
    {
        PvpTempTick();
        if (_player == null) return;
        if (_playAvatar?.Skel != null && GodotObject.IsInstanceValid(_playAvatar.Skel)) PvpHeldSet(_playAvatar, _playThird && !_coopPlayDead ? _piSlot : -1);
        if (CoopActive && _coopPlayDead)
        {
            if (_pvpDeathPos != Vector3.Zero && !_pvpTeleported) { _player.GlobalPosition = _pvpDeathPos; _player.Velocity = Vector3.Zero; }
            if (!_playThird) { float k = Mathf.Clamp((float)(CoopNow - _pvpHurtAt) / 0.6f, 0f, 1f); _cam.GlobalPosition = _player.GlobalPosition + Vector3.Up * Mathf.Lerp(PlayEye, 0.35f, k); _cam.GlobalRotation = new Vector3(Mathf.Lerp(_pPitch, 0.5f, k), _pYaw, 1.2f * k); }
        }
        if (_piSlot == ToolRevolver && _piHeld[ToolRevolver] is Node3D rv && GodotObject.IsInstanceValid(rv))
        {
            _pvpRecoil = Mathf.Max(0f, _pvpRecoil - dt * 8f);
            float reload = CoopNow < _pvpReloadAt ? Mathf.Sin((float)(_pvpReloadAt - CoopNow) / 3.4f * Mathf.Pi) : 0f;
            rv.Transform = new Transform3D(new Basis(Vector3.Right, 0.35f * _pvpRecoil - 0.9f * reload), new Vector3(-0.07f, 0.17f + 0.02f * _pvpRecoil, 0.1f + 0.06f * _pvpRecoil));   // barrel along -Z, raised into view
        }
        PlayJumpTrack();
        if (!CoopActive) PvpHud();
    }

    // ---------------------------------------------------------------- avatar: held item, attack / hit / death clips
    sealed class PvpHeldViz { public BoneAttachment3D Att; public int Tool = -1; }
    sealed class PvpAnim { public HumanClip Clip; public float T; public int Kind; }   // 0 attack, 1 hit reaction, 2 death, 3 death already over (late join)
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<AnimAvatar, PvpHeldViz> _pvpHeldViz = new();
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<AnimAvatar, PvpAnim> _pvpAnims = new();
    readonly Dictionary<string, HumanClip> _pvpClips = new();
    readonly HumanPose _pvpPose = new();
    bool _pvpClipsLoaded;

    AnimAvatar PvpAvatarOf(int id) => id == _coopPeerId ? _playAvatar : _coopAnim.TryGetValue(id, out var s) ? s.Av : null;

    void PvpHeldSet(AnimAvatar a, int tool)
    {
        if (a?.Skel == null || !GodotObject.IsInstanceValid(a.Skel)) return;
        var hv = _pvpHeldViz.GetOrCreateValue(a);
        bool valid = hv.Att != null && GodotObject.IsInstanceValid(hv.Att);
        if (hv.Tool == tool && (valid || tool < 0 || tool >= PiTools.Length || PiTools[tool].Model == null)) return;
        if (valid) hv.Att.QueueFree();
        hv.Att = null; hv.Tool = tool;
        if (tool < 0 || tool >= PiTools.Length || PiTools[tool].Model == null) return;
        int bone = a.Skel.FindBone("r_prop"); if (bone < 0) bone = a.Skel.FindBone("r_hand");
        if (bone < 0) return;
        var att = new BoneAttachment3D { Name = "Held", BoneName = a.Skel.GetBoneName(bone) };
        a.Skel.AddChild(att);
        var m = PvpEntityModel(tool) ?? PiBuildModel(PiTools[tool].Model, Transform3D.Identity);
        if (m != null)
        {
            foreach (var gi in m.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) { gi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off; gi.VisibilityRangeBegin = 0; gi.VisibilityRangeEnd = 0; gi.ExtraCullMargin = 1f; }
            if (tool == ToolRevolver) m.Transform = new Transform3D(new Basis(PvpPropFix), Vector3.Zero);
            att.AddChild(m);
            if (tool == ToolTorch) att.AddChild(new OmniLight3D { LightColor = new Color(1f, 0.62f, 0.3f), LightEnergy = 1.4f, OmniRange = 7f, Position = new Vector3(0, 0.45f, 0) });
        }
        hv.Att = att;
    }

    // In the game the held ENTITY prefab (not the dropped world model) is parented to r_prop with no offset; its mesh child
    // carries the grip offset and turn. World model prefabs are for dropped items and sit differently in the hand.
    // Melee items sit on r_prop as in the game. The revolver's clips expect the game's holdInfo.CustomSpineOffset (4.7, −57,
    // −101°: the upper body twists into a pistol stance), which these avatars don't apply: solved without it the barrel points
    // 65° inward. This turn (measured on the revolver attack clip: barrel onto the body's forward, top up) stands in for it.
    static readonly Godot.Quaternion PvpPropFix = new Godot.Quaternion(-0.53122276f, -0.04493406f, 0.14795636f, 0.833002f).Normalized();
    static readonly string[] PvpEntityPaths = { null, "assets/prefabs/weapons/rock/rock.entity.prefab", "assets/prefabs/weapons/hatchet/hatchet.entity.prefab",
        "assets/prefabs/weapons/pickaxe/pickaxe.entity.prefab", "assets/prefabs/weapons/torch/torch.entity.prefab", "assets/prefabs/tools/flashlight/flashlight.entity.prefab",
        "assets/prefabs/tools/planner/planner.entity.prefab", "assets/prefabs/weapons/revolver/pistol_revolver.entity.prefab" };
    Node3D PvpEntityModel(int tool)
    {
        string p = tool >= 0 && tool < PvpEntityPaths.Length ? PvpEntityPaths[tool] : null;
        if (p == null || ResolveDataGo(p) == null) return null;
        var n = PiBuildModel(p, Transform3D.Identity);
        if (n != null && !n.FindChildren("*", "MeshInstance3D", true, false).Any(x => x.Name != "Gizmo")) { n.QueueFree(); return null; }
        return n;
    }

    Vector3? PvpHandPos(AnimAvatar a) => _pvpHeldViz.TryGetValue(a, out var hv) && hv.Att != null && GodotObject.IsInstanceValid(hv.Att) && hv.Att.IsInsideTree() ? hv.Att.GlobalPosition : null;

    // Attack / reaction / death clips are not in the base player controller (weapon sub-controllers): found by name once.
    void PvpLoadClips()
    {
        if (_pvpClipsLoaded || bundles == null) return;
        _pvpClipsLoaded = true;
        HumanAnimReady();   // the clips must fit the avatar
        var names = new HashSet<string> { "3p_hatchet_attack", "3p_pickaxe_attack", "3p_torch_attack", "3p_flashlight_attack", "3p_revolver_attack", "3p_hit_reaction_chest", "3p_hit_reaction_head", "devanim_death_stand_front1", "devanim_death_stand_back1" };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (FerriteReady) FaPvpClips(names);   // FerriteAnims.cs
        else try
        {
            var found = bundles.FindByName(ClassIDType.AnimationClip, names);
            foreach (var (n, r) in found)
                try { var hc = HumanClip.Parse(r.sf.assetsManager.LoadObjectByPathID(r.sf, r.pathID).ToType()); if (hc != null && hc.Fits(_humAv)) _pvpClips[n] = hc; } catch (System.Exception e) { GD.Print($"[pvp] clip {n}: {e.Message}"); }
        }
        catch (System.Exception e) { GD.PrintErr("[pvp] clips: " + e.Message); }
        GD.Print($"[pvp] {_pvpClips.Count}/{names.Count} attack / reaction / death clips in {sw.ElapsedMilliseconds} ms");
    }

    void PvpAnimPlay(AnimAvatar a, string clip, int kind)
    {
        if (a == null || clip == null) return;
        PvpLoadClips();
        if (!_pvpClips.TryGetValue(clip, out var c)) return;
        if (_pvpAnims.TryGetValue(a, out var cur) && cur.Kind >= 2 && kind < 2) return;   // the dead don't swing
        _pvpAnims.AddOrUpdate(a, new PvpAnim { Clip = c, Kind = kind == 3 ? 2 : kind, T = kind == 3 ? c.Length : 0f });
    }
    void PvpAnimStop(AnimAvatar a) => _pvpAnims.Remove(a);
    bool PvpDeathAnimated(AnimAvatar a) => a != null && _pvpAnims.TryGetValue(a, out var p) && p.Kind == 2;

    // PlayAnim.cs AnimAvatarTick hook, after the base pose: attack / hit reaction over the upper body (spine, head, arms,
    // fingers: Unity muscles 0–20 and 37–94), death over the whole body (held on its last frame until the respawn).
    void PvpPoseOverlay(AnimAvatar a, float dt)
    {
        if (!_pvpAnims.TryGetValue(a, out var p)) return;
        p.T += dt;
        float len = p.Clip.Length;
        if (p.Kind != 2 && p.T >= len) { _pvpAnims.Remove(a); return; }
        float t = Mathf.Min(p.T, len - 1e-3f);
        float w = p.Kind == 2 ? Mathf.Clamp(p.T / 0.12f, 0f, 1f) : Mathf.Clamp(Mathf.Min(p.T / 0.08f, (len - p.T) / 0.2f), 0f, 1f) * (p.Kind == 1 ? 0.85f : 1f);
        _pvpPose.Begin(); _pvpPose.Add(p.Clip, t, 1f); _pvpPose.End();
        if (_humAv?.Bones == true)
        {
            a.Pose.BlendBones(_pvpPose, w, p.Kind == 2 ? null : _humAv.Upper);
            if (p.Kind == 2) a.State = "dead";
            return;
        }
        var M = a.Pose.M; var O = _pvpPose.M;
        if (p.Kind == 2)
        {
            for (int i = 0; i < M.Length; i++) M[i] += (O[i] - M[i]) * w;
            a.Pose.RootT = NV.Lerp(a.Pose.RootT, _pvpPose.RootT, w); a.Pose.RootQ = NQ.Slerp(a.Pose.RootQ, _pvpPose.RootQ, w);
            a.State = "dead";
            return;
        }
        for (int i = 0; i < M.Length; i++) if (i <= 20 || i >= 37) M[i] += (O[i] - M[i]) * w;
    }

    // ---------------------------------------------------------------- effects
    void PvpTempTick()
    {
        if (_pvpTickFrame == Engine.GetProcessFrames()) return;
        _pvpTickFrame = Engine.GetProcessFrames();
        double now = CoopNow; float dt = (float)GetProcessDeltaTime();
        for (int i = _pvpTemp.Count - 1; i >= 0; i--)
        {
            var e = _pvpTemp[i];
            if (e.Node == null || !GodotObject.IsInstanceValid(e.Node) || now >= e.Until) { if (e.Node != null && GodotObject.IsInstanceValid(e.Node)) e.Node.QueueFree(); _pvpTemp.RemoveAt(i); continue; }
            if (e.Vel != Vector3.Zero) e.Node.GlobalPosition += e.Vel * dt;
            if (e.Fade && e.Node is Label3D l) { float a = Mathf.Clamp((float)((e.Until - now) / (e.Until - e.Born)) * 1.6f, 0f, 1f); l.Modulate = new Color(l.Modulate, a); l.OutlineModulate = new Color(0, 0, 0, a * 0.9f); }
        }
    }

    void PvpTempAdd(Node3D n, double life, Vector3 vel = default, bool fade = false) { double now = CoopNow; _pvpTemp.Add(new PvpTemp { Node = n, Born = now, Until = now + life, Vel = vel, Fade = fade }); }

    void PvpBlood(Vector3 at, int n)
    {
        var root = new Node3D { Name = "PvpBlood" }; AddChild(root);
        var mat = new StandardMaterial3D { AlbedoColor = new Color(0.5f, 0.03f, 0.03f), Roughness = 0.4f };
        var rng = new System.Random(System.Environment.TickCount);
        for (int k = 0; k < n; k++)
        {
            float s = 0.03f + (float)rng.NextDouble() * 0.04f;
            var rb = new RigidBody3D { Mass = 0.03f, CollisionLayer = 0, CollisionMask = 1 };
            rb.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = s * 0.5f } });
            rb.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = s * 0.5f, Height = s, RadialSegments = 6, Rings = 3 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            root.AddChild(rb);
            rb.GlobalPosition = at + new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f) * 0.15f;
            rb.LinearVelocity = new Vector3((float)rng.NextDouble() * 2 - 1, 0.5f + (float)rng.NextDouble() * 1.5f, (float)rng.NextDouble() * 2 - 1) * 1.8f;
        }
        PvpTempAdd(root, 1.6);
    }

    void PvpNumber(Vector3 at, float dmg, Color col)
    {
        var l = new Label3D { Name = "PvpDamage", Text = $"-{dmg:0}", FontSize = 44, PixelSize = 0.0015f, FixedSize = true, NoDepthTest = true, RenderPriority = 110, OutlineRenderPriority = 109, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, Modulate = col, OutlineSize = 10, OutlineModulate = new Color(0, 0, 0, 0.9f) };
        AddChild(l); l.GlobalPosition = at;
        PvpTempAdd(l, 1.1, new Vector3(0, 0.9f, 0), true);
    }

    // Shot: muzzle flash + tracer to the hit point, impact (dust or blood is shown by the Health event), sound.
    void PvpShotFx(Vector3 muzzle, Vector3 at, byte hk, bool own)
    {
        var d = at - muzzle; float len = d.Length();
        if (len > 0.3f)
        {
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.85f, 0.45f, 0.85f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = BaseMaterial3D.BlendModeEnum.Add };
            var tr = new MeshInstance3D { Name = "PvpTracer", Mesh = new CylinderMesh { TopRadius = 0.012f, BottomRadius = 0.012f, Height = len, RadialSegments = 5, Rings = 1 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            AddChild(tr);
            var y = d / len; var x = y.Cross(Vector3.Up).LengthSquared() > 1e-4f ? y.Cross(Vector3.Up).Normalized() : Vector3.Right; var z = x.Cross(y);
            tr.GlobalTransform = new Transform3D(new Basis(x, y, z), muzzle + d * 0.5f);
            PvpTempAdd(tr, 0.07);
        }
        var fl = new OmniLight3D { Name = "PvpMuzzle", LightColor = new Color(1f, 0.75f, 0.4f), LightEnergy = 4f, OmniRange = 7f };
        AddChild(fl); fl.GlobalPosition = muzzle; PvpTempAdd(fl, 0.06);
        if (hk == 1)
        {
            var root = new Node3D { Name = "PvpImpact" }; AddChild(root);
            var mat = new StandardMaterial3D { AlbedoColor = new Color(0.45f, 0.42f, 0.38f), Roughness = 1f };
            var rng = new System.Random(System.Environment.TickCount);
            for (int k = 0; k < 4; k++)
            {
                var rb = new RigidBody3D { Mass = 0.02f, CollisionLayer = 0, CollisionMask = 1 };
                rb.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = Vector3.One * 0.03f } });
                rb.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = Vector3.One * 0.03f }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
                root.AddChild(rb); rb.GlobalPosition = at - d.Normalized() * 0.05f;
                rb.LinearVelocity = (-d.Normalized() + new Vector3((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble(), (float)rng.NextDouble() - 0.5f)) * 2.5f;
            }
            PvpTempAdd(root, 1.2);
        }
        PvpSound("revolver", muzzle, own ? -4f : 0f);
    }

    // ---------------------------------------------------------------- sounds (the game's clips by name, FxSound.cs decoding)
    static readonly Dictionary<string, string[]> PvpSoundNames = new()
    {
        ["hatchet"] = new[] { "hatchet-attack-3p" }, ["pickaxe"] = new[] { "pickaxe-attack-3p" }, ["torch"] = new[] { "torch-attack-3p" },
        ["revolver"] = new[] { "revolver-attack" }, ["reload"] = new[] { "revolver-insert-shells" },
        ["flesh"] = new[] { "flesh-1", "flesh-2", "flesh-3", "flesh-4" },
        ["fleshbullet"] = new[] { "flesh_bullet_impact-1", "flesh_bullet_impact-2", "flesh_bullet_impact-3", "flesh_bullet_impact-4" },
        ["hitmarker"] = new[] { "hit_indicator-1" },
    };
    Dictionary<string, Task<AudioStream>> _pvpSounds; int _pvpSoundsPlayed;

    void PvpLoadSounds()
    {
        if (_pvpSounds != null || bundles == null) return;
        _pvpSounds = new();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var want = new HashSet<string>(PvpSoundNames.Values.SelectMany(x => x));
            if (FerriteReady) FaSoundClips(want);   // FerriteAnims.cs
            else foreach (var (n, r) in bundles.FindByName(ClassIDType.AudioClip, want))
                if (r.sf.assetsManager.LoadObjectByPathID(r.sf, r.pathID) is AudioClip ac) _pvpSounds[n] = FxClip(ac);
        }
        catch (System.Exception e) { GD.PrintErr("[pvp] sounds: " + e.Message); }
        GD.Print($"[pvp] {_pvpSounds.Count} sounds found in {sw.ElapsedMilliseconds} ms");
    }

    void PvpSound(string key, Vector3 at, float db)
    {
        if (key == null || !PvpSoundNames.TryGetValue(key, out var names)) return;
        PvpLoadSounds();
        var ready = names.Where(n => _pvpSounds.TryGetValue(n, out var t) && t.IsCompletedSuccessfully && t.Result != null).ToList();
        if (ready.Count == 0) return;   // still decoding (first use): silent this once
        var st = _pvpSounds[ready[System.Environment.TickCount % ready.Count]].Result;
        var pl = new AudioStreamPlayer3D { Name = "PvpSound", Stream = st, VolumeDb = db, UnitSize = key == "revolver" ? 12f : 4f, MaxDistance = key == "revolver" ? 300f : 60f };
        AddChild(pl); pl.GlobalPosition = at; pl.Play();
        PvpTempAdd(pl, System.Math.Min(4.0, st.GetLength() > 0 ? st.GetLength() : 1.5));
        _pvpSoundsPlayed++;
    }

    // ---------------------------------------------------------------- HUD: kill feed, hit marker, hurt flash, death screen, ammo
    void PvpFeedAdd(string text, Color col)
    {
        _pvpFeed.Add((text, CoopNow, col)); if (_pvpFeed.Count > 6) _pvpFeed.RemoveAt(0);
        PvpHud(); if (_pvpFeedBox == null) return;
        foreach (var c in _pvpFeedBox.GetChildren()) c.QueueFree();
        foreach (var (t, _, c) in _pvpFeed)
        {
            var l = new Label { Text = t, Modulate = c, HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = Control.MouseFilterEnum.Ignore };
            l.AddThemeFontSizeOverride("font_size", 16); l.AddThemeConstantOverride("outline_size", 5); l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _pvpFeedBox.AddChild(l);
        }
    }

    void PvpHud()
    {
        if (_pvpHud == null || !GodotObject.IsInstanceValid(_pvpHud))
        {
            _pvpHud = new CanvasLayer { Name = "PvpHud", Layer = 9 }; AddChild(_pvpHud);
            _pvpFlash = new ColorRect { Color = new Color(0.7f, 0f, 0f, 0f), MouseFilter = Control.MouseFilterEnum.Ignore }; _pvpFlash.SetAnchorsPreset(Control.LayoutPreset.FullRect); _pvpHud.AddChild(_pvpFlash);
            _pvpFeedBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Begin };
            _pvpFeedBox.SetAnchorsPreset(Control.LayoutPreset.TopRight); _pvpFeedBox.GrowHorizontal = Control.GrowDirection.Begin;
            _pvpFeedBox.OffsetRight = -16; _pvpFeedBox.OffsetTop = 70; _pvpFeedBox.OffsetLeft = -620; _pvpHud.AddChild(_pvpFeedBox);
            Label L(int size) { var l = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }; l.AddThemeFontSizeOverride("font_size", size); l.AddThemeConstantOverride("outline_size", 7); l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.9f)); return l; }
            _pvpMarker = L(30); _pvpMarker.Text = "✕"; _pvpMarker.Modulate = new Color(1f, 0.9f, 0.4f); _pvpMarker.SetAnchorsPreset(Control.LayoutPreset.FullRect); _pvpMarker.Visible = false; _pvpHud.AddChild(_pvpMarker);
            _pvpDeathLbl = L(30); _pvpDeathLbl.SetAnchorsPreset(Control.LayoutPreset.FullRect); _pvpDeathLbl.OffsetTop = -120; _pvpDeathLbl.Modulate = new Color(1f, 0.82f, 0.78f); _pvpDeathLbl.Visible = false; _pvpHud.AddChild(_pvpDeathLbl);
            _pvpAmmoLbl = L(18); _pvpAmmoLbl.SetAnchorsPreset(Control.LayoutPreset.BottomRight); _pvpAmmoLbl.GrowHorizontal = Control.GrowDirection.Begin; _pvpAmmoLbl.GrowVertical = Control.GrowDirection.Begin;
            _pvpAmmoLbl.OffsetRight = -24; _pvpAmmoLbl.OffsetBottom = -96; _pvpAmmoLbl.HorizontalAlignment = HorizontalAlignment.Right; _pvpHud.AddChild(_pvpAmmoLbl);
        }
        double now = CoopNow;
        _pvpHud.Visible = CoopActive || _playMode;
        // the feed fades 10 s after the last kill
        bool feed = _pvpFeed.Count > 0 && now - _pvpFeed[^1].at < 10.0;
        if (_pvpFeedBox.Visible != feed) _pvpFeedBox.Visible = feed;
        bool mark = now - _pvpHitMarkAt < 0.22; if (_pvpMarker.Visible != mark) _pvpMarker.Visible = mark;
        bool dead = CoopActive && _coopPlayDead && _playMode;
        float hurt = (float)System.Math.Max(0.0, 1.0 - (now - _pvpHurtAt) / 0.45);
        _pvpFlash.Color = new Color(0.6f, 0f, 0f, dead ? 0.35f : 0.28f * hurt);
        _pvpDeathLbl.Visible = dead;
        if (dead)
        {
            string who = _pvpKiller >= 0 ? _coopNames.GetValueOrDefault(_pvpKiller, "someone") : "someone";
            double left = System.Math.Max(0.0, _coopRespawnAt - now);
            string t = $"Killed by {who}\n{_pvpKillHow}\n\n" + (left > 0.05 ? $"Respawning in {System.Math.Ceiling(left):0} s" : "Respawning…");
            if (_pvpDeathLbl.Text != t) _pvpDeathLbl.Text = t;
        }
        bool ammo = _playMode && _piSlot == ToolRevolver;
        _pvpAmmoLbl.Visible = ammo;
        if (ammo) { string t = now < _pvpReloadAt ? "Revolver  reloading…" : $"Revolver  {_pvpAmmo} / 8   (R reload)"; if (_pvpAmmoLbl.Text != t) _pvpAmmoLbl.Text = t; }
    }

    void PvpPlayExit() { _pvpRecoil = 0f; if (_pvpHud != null && GodotObject.IsInstanceValid(_pvpHud)) { _pvpAmmoLbl.Visible = false; _pvpDeathLbl.Visible = false; _pvpFlash.Color = new Color(0.6f, 0f, 0f, 0f); _pvpHud.Visible = CoopActive; } }

    string PvpHudTag() => CoopActive ? $"   ·   PvP {PvpModeName(PvpMode)}" + (_pvpScore.TryGetValue(_coopPeerId, out var s) && s.k + s.d > 0 ? $"   ·   {s.k} kills / {s.d} deaths" : "") : "";

    // ---------------------------------------------------------------- session panel (CoopRoles.cs hooks): one PvP setting
    OptionButton _pvpOpt;
    HBoxContainer CoopPvpBuildRow()
    {
        var row = new HBoxContainer { Name = "CoopPvp" };
        row.AddChild(new Label { Text = "PvP in play mode" });
        _pvpOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Players walking the map in play mode can kill each other (the host keeps everyone's health). Viewers can also hunt animals unless set to \"not viewers\"." };
        _pvpOpt.AddItem("off"); _pvpOpt.AddItem("on, not viewers"); _pvpOpt.AddItem("on, everyone");
        _pvpOpt.ItemSelected += ix => { PvpSetMode((int)ix); CoopStatus(ix == 0 ? "PvP is off: players can't hurt each other." : ix == 1 ? "PvP is on (viewers can't attack)." : "PvP is on for everyone."); };
        row.AddChild(_pvpOpt);
        return row;
    }
    void CoopPvpRowSync() { if (_pvpOpt != null && GodotObject.IsInstanceValid(_pvpOpt) && _pvpOpt.Selected != PvpMode) _pvpOpt.Select(PvpMode); }
    void PvpSetMode(int mode) { mode = Mathf.Clamp(mode, 0, 2); _coopPvp = mode != 0; _coopViewerAttack = mode != 1; CoopPvpRowSync(); if (_coopHost) { _pvpModeSent = -1; } }

    // ---------------------------------------------------------------- scale test: bots fighting through the real protocol
    sealed class PvpBot { public double NextAtk, RespawnAt; public bool Fight = false, Ghost = false; public int Kills, Swings, Hits, States, Feed; }
    readonly Dictionary<CoopBot, PvpBot> _pvpBots = new();
    PvpBot PvpBotOf(CoopBot b) { if (!_pvpBots.TryGetValue(b, out var s)) _pvpBots[b] = s = new PvpBot(); return s; }

    // CoopBots.cs hook: a bot was killed → asks to respawn after the delay (the host refuses earlier requests).
    void CoopBotDown(CoopBot b, double now) { PvpBotOf(b).RespawnAt = now + PvpRespawnDelay + 0.1; }

    // CoopBots.cs hook: PvpFx / PvpState reaching a bot.
    void CoopBotPvpIn(CoopBot b, CoopMsg t, byte[] pl)
    {
        var s = PvpBotOf(b);
        if (t == CoopMsg.PvpState) s.States++;
        else if (pl.Length > 0 && pl[0] == (byte)PvpFxKind.Kill) { s.Feed++; if (System.BitConverter.ToInt32(pl, 1) == b.Id) s.Kills++; }
    }

    // CoopBots.cs hook: the tool part of a bot's presence (a moving foundation ghost for the tool-ghost scale test).
    void CoopBotTool(CoopBot b, BinaryWriter w, Vector3 p, double now)
    {
        if (!_pvpBots.TryGetValue(b, out var s) || !s.Ghost || BpCatalog().Count == 0) { w.Write((byte)0); return; }
        var def = BpDefNamed("foundation.prefab") ?? _bpCatalog[0];
        w.Write((byte)5); w.Write(def.Path); w.Write((int)(now / 3) % GradeNames.Length);
        CoopWX(w, new Transform3D(new Basis(Vector3.Up, (float)now * 0.5f), p + new Vector3(3f, 0, 0)));
        w.Write(((int)now & 1) == 0);
    }

    void PvpBotsTick(double now)
    {
        if (_pvpBots.Count == 0) return;
        var live = _coopBots.Where(b => b.Gone == null && b.SnapAt > 0 && b.Play).ToList();
        foreach (var b in live)
        {
            if (!_pvpBots.TryGetValue(b, out var s)) continue;
            if (s.RespawnAt > 0 && now >= s.RespawnAt) { s.RespawnAt = now + 1.0; CoopBotSend(b, CoopMsg.PlayHit, new byte[] { (byte)CoopPlayKind.Respawn }); if (b.Hp > 0f) s.RespawnAt = 0; }
            if (b.Hp > 0f) s.RespawnAt = 0;
            if (!s.Fight || b.Hp <= 0f || now < s.NextAtk) continue;
            s.NextAtk = now + PvpW(ToolHatchet).Delay + 0.05 + (b.Ix % 5) * 0.03;
            var foe = live.Where(o => o != b && o.Hp > 0f && o.Center.DistanceTo(b.Center) < 2.5f).OrderBy(o => (o.Ix * 7 + (int)(now * 3)) % 11).FirstOrDefault();
            if (foe == null) continue;
            s.Swings++;
            CoopBotSend(b, CoopMsg.PvpFx, Bytes(w => { w.Write((byte)PvpFxKind.Swing); w.Write(b.Id); w.Write((byte)ToolHatchet); CoopWV(w, b.Center + Vector3.Up * 1.6f); CoopWV(w, (foe.Center - b.Center).Normalized()); }));
            CoopBotSend(b, CoopMsg.PlayHit, Bytes(w => { w.Write((byte)CoopPlayKind.Hit); w.Write(foe.Id); w.Write((byte)ToolHatchet); }));
            s.Hits++;
        }
    }
}
