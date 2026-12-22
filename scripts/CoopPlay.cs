using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op in play mode (protocol 9): players who are walking collide with each other, can hit each other with the held item
// and can hunt the animals of the Server Spawns layer. The host owns health: an attack goes to the host, which checks it
// (PvP setting, roles, both walking, the weapon's reach / range and repeat delay, nobody dead) and tells everyone the new
// health. 100 health; the game's weapon damage (CoopPvp.cs PvpW). At 0 the player dies (death clip, kill feed) and stands
// up again near where they died after 5 s with full health (CoopPvp.cs). A killed animal is removed for
// everyone who has the same Server Spawns (matched by prefab + position) and leaves meat in the hunter's inventory.
public partial class Main
{
    enum CoopPlayKind : byte { Hit = 1, Respawn = 2, AnimalKill = 3 }
    enum CoopPlayEvt : byte { Health = 1, AnimalKill = 2, Refused = 3 }
    bool _coopPvp = true, _coopViewerAttack = true;   // host settings (session panel)
    readonly Dictionary<int, float> _coopHp = new();     // host: health per player; everyone: last known
    readonly Dictionary<int, double> _coopSwingAt = new();
    float _coopMyHp = 100f; bool _coopPlayDead; double _coopRespawnAt; Vector3 _coopPlaySpawn;
    readonly Dictionary<int, StaticBody3D> _coopPlayBodies = new();
    Label _coopHpLabel; double _coopHurtUntil;
    int _coopHitsSent, _coopHitsApplied, _coopHitsRefused, _coopAnimalKills;

    bool CoopPeerWalking(int id) => id == _coopPeerId ? _playMode && _player != null : _coopAnim.TryGetValue(id, out var s) && s.Has && s.Mode == 1;
    Vector3 CoopPeerFeet(int id) => id == _coopPeerId && _player != null ? _player.GlobalPosition : _coopAnim.TryGetValue(id, out var s) ? s.Feet : Vector3.Zero;
    float CoopHpOf(int id) => _coopHp.TryGetValue(id, out var h) ? h : 100f;

    void CoopPlayReset() { _coopHp.Clear(); _coopSwingAt.Clear(); _coopMyHp = 100f; _coopPlayDead = false; CoopPlayBodiesClear(); _pvpDeadAt.Clear(); _pvpHeld.Clear(); _pvpScore.Clear(); _pvpStateSent.Clear(); _pvpFeed.Clear(); _pvpModeSent = -1; _pvpHeldSent = 254; }

    // ---------------------------------------------------------------- attacking (PlayItems.cs PiAttack hook)
    // LMB in play mode: a remote walking player under the crosshair within the weapon's reach (the game's maxDistance +
    // attackRadius, from the eyes) → the attack goes to the host.
    bool CoopPlayAttack(int tool)
    {
        if (!CoopActive || !_coopReady || _player == null || _coopPlayBodies.Count == 0 || tool == ToolPlanner) return false;
        var wp = PvpW(tool);
        PiRay(out var from, out var dir);
        var q = PhysicsRayQueryParameters3D.Create(from, from + dir * (wp.Reach + wp.Radius + 0.35f), 1u);
        q.Exclude = new Godot.Collections.Array<Rid> { _player.GetRid() };
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(q);
        if (hit.Count == 0 || hit["collider"].AsGodotObject() is not Node col || !col.HasMeta("coopPeer")) return false;
        CoopPlaySendHit(col.GetMeta("coopPeer").AsInt32(), tool, (Vector3)hit["position"]);
        return true;
    }

    void CoopPlaySendHit(int target, int tool, Vector3 at)
    {
        _coopHitsSent++;
        if (_coopHost) CoopHostPlayHit(0, target, tool, at);
        else CoopSend(_coopLink, CoopMsg.PlayHit, Bytes(w => { w.Write((byte)CoopPlayKind.Hit); w.Write(target); w.Write((byte)tool); CoopWV(w, at); }));
    }

    // Host: one attack. Refusals go back to the attacker as a short note.
    void CoopHostPlayHit(int attacker, int target, int tool, Vector3 at)
    {
        string why = null; double now = CoopNow;
        var wp = PvpW(tool);
        var fa = CoopPeerFeet(attacker); var ft = CoopPeerFeet(target);
        float flat = new Vector2(fa.X - ft.X, fa.Z - ft.Z).Length(), rise = Mathf.Abs(fa.Y - ft.Y);
        if (!_coopPvp) why = "PvP is off in this session";
        else if (!_coopViewerAttack && CoopRoleOf(attacker) == CoopRole.Viewer) why = "viewers can't attack in this session";
        else if (target == attacker || !_coopNames.ContainsKey(target)) why = "no such player";
        else if (tool < 0 || tool >= PiTools.Length || wp.Dmg <= 0f) why = "that item can't hurt anyone";
        else if (!CoopPeerWalking(attacker) || !CoopPeerWalking(target)) why = "both players must be in play mode";
        else if (CoopHpOf(attacker) <= 0f || CoopHpOf(target) <= 0f) why = "already dead";
        else if (wp.Ranged ? fa.DistanceTo(ft) > wp.Reach : flat > wp.Reach + wp.Radius + 0.35f + 1.0f || rise > 2.4f) why = "out of reach";   // 1 m for movement between the two views
        else if (now - _coopSwingAt.GetValueOrDefault(attacker, -9) < wp.Delay * 0.8) why = "too fast";
        if (why != null)
        {
            _coopHitsRefused++;
            if (attacker == 0) PiToast("Not hit: " + why);
            else { var p = _coopPeers.FirstOrDefault(x => x.Authed && x.Id == attacker); if (p != null) CoopSend(p, CoopMsg.PlayEvent, Bytes(w => { w.Write((byte)CoopPlayEvt.Refused); w.Write(why); })); }
            return;
        }
        _coopSwingAt[attacker] = now; _coopHitsApplied++;
        float dmg = wp.Ranged ? wp.Dmg * PvpRevolverFalloff(fa.DistanceTo(ft)) : wp.Dmg;
        float old = target == _coopPeerId ? _coopMyHp : CoopHpOf(target), hp = System.Math.Max(0f, old - dmg);
        _coopHp[target] = hp;
        if (at == Vector3.Zero || at.DistanceTo(ft) > 3f) at = ft + Vector3.Up * 1.25f;
        // [Health][target][hp][attacker][attacker feet] + coopplay13: [weapon][hit point][damage]
        var pl = Bytes(w => { w.Write((byte)CoopPlayEvt.Health); w.Write(target); w.Write(hp); w.Write(attacker); CoopWV(w, fa); w.Write((byte)tool); CoopWV(w, at); w.Write(old - hp); });
        CoopBroadcast(CoopMsg.PlayEvent, pl);
        CoopPlayEvent(pl);
        if (hp <= 0f) PvpHostKill(attacker, target, tool, fa.DistanceTo(ft));
    }

    void CoopHostPlayIn(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var kind = (CoopPlayKind)r.ReadByte();
        if (kind == CoopPlayKind.Hit) { int tg = r.ReadInt32(); int tool = r.ReadByte(); CoopHostPlayHit(p.Id, tg, tool, r.BaseStream.Length - r.BaseStream.Position >= 12 ? CoopRV(r) : Vector3.Zero); }
        else if (kind == CoopPlayKind.Respawn) CoopHostRespawn(p.Id);
        else if (kind == CoopPlayKind.AnimalKill)
        {
            if (!_coopViewerAttack && CoopRoleOf(p.Id) == CoopRole.Viewer) return;
            string path = r.ReadString(); var pos = CoopRV(r);
            var ev = Bytes(w => { w.Write((byte)CoopPlayEvt.AnimalKill); w.Write(p.Id); w.Write(path); CoopWV(w, pos); });
            CoopBroadcast(CoopMsg.PlayEvent, ev, p); CoopPlayEvent(ev);
        }
    }

    void CoopHostRespawn(int id)
    {
        if ((id == _coopPeerId ? _coopMyHp : CoopHpOf(id)) > 0f) return;
        if (_pvpDeadAt.TryGetValue(id, out var died) && CoopNow - died < PvpRespawnDelay - 0.5) return;   // CoopPvp.cs: not before the delay
        _coopHp[id] = 100f;
        var ev = Bytes(w => { w.Write((byte)CoopPlayEvt.Health); w.Write(id); w.Write(100f); w.Write(-1); CoopWV(w, Vector3.Zero); });
        CoopBroadcast(CoopMsg.PlayEvent, ev); CoopPlayEvent(ev);
    }

    // Everyone (the host too): health changes, refusals, animals killed by others.
    void CoopPlayEvent(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var kind = (CoopPlayEvt)r.ReadByte();
        if (kind == CoopPlayEvt.Refused) { PiToast("Not hit: " + r.ReadString()); return; }
        if (kind == CoopPlayEvt.AnimalKill)
        {
            int by = r.ReadInt32(); string path = r.ReadString(); var pos = CoopRV(r);
            if (by != _coopPeerId) CoopRemoveAnimalNear(path, pos);
            return;
        }
        int target = r.ReadInt32(); float hp = r.ReadSingle(); int attacker = r.ReadInt32(); var from = CoopRV(r);
        bool more = r.BaseStream.Length - r.BaseStream.Position >= 17;   // coopplay13: weapon, hit point, damage
        int tool = more ? r.ReadByte() : -1; var at = more ? CoopRV(r) : Vector3.Zero; float dmg = more ? r.ReadSingle() : 0f;
        float old = target == _coopPeerId ? _coopMyHp : CoopHpOf(target);   // the host already wrote its table (dmg is in the event)
        if (!more && hp < old) dmg = old - hp;
        _coopHp[target] = hp;
        if (_coopViz.TryGetValue(target, out var v)) v.NameAt = 0;   // name tag shows the health
        PvpOnHealth(target, hp, attacker, tool, at, dmg);   // CoopPvp.cs: blood, damage number, hit reaction, death
        if (target != _coopPeerId) return;
        _coopMyHp = hp;
        if (attacker >= 0 && dmg > 0f)
        {
            _coopHurtUntil = CoopNow + 0.35;
            string who = _coopNames.GetValueOrDefault(attacker, "someone");
            if (hp <= 0f) { _coopPlayDead = true; _coopRespawnAt = CoopNow + PvpRespawnDelay; PiToast($"{who} killed you"); }
            else PiToast($"Hit by {who} ({PvpW(tool).Name}) — health {hp:0}");
        }
        else if (hp >= 100f) _coopPlayDead = false;
        CoopHpHud();
    }

    // ---------------------------------------------------------------- animals
    static float CoopAnimalDamage(int tool) => tool switch { ToolRevolver => 0.35f, ToolHatchet or ToolPickaxe => 0.34f, ToolRock or ToolTorch => 0.2f, ToolFlashlight => 0.05f, _ => 0.1f };

    // PlaySpawns.cs PsHit: an animal of the Server Spawns layer; killed animals leave meat and vanish for everyone.
    string CoopAnimalHit(int i, int tool, Vector3 at)
    {
        if (CoopActive && !_coopViewerAttack && CoopViewOnly) return "viewers can't hunt in this session";
        float hp = (_psHp.TryGetValue(i, out var h) ? h : 1f) - CoopAnimalDamage(tool);
        _psHp[i] = hp;
        PsChips(at, new Color(0.55f, 0.07f, 0.05f), 4);
        string name = PsName(i);
        if (hp > 0f) return $"{name} {Mathf.CeilToInt(hp * 100)}%";
        var xf = _spInst[i].Xf; string path = _spPrefabs[_spInst[i].Prefab];
        PsRemove(i);
        PsChips(xf.Origin + Vector3.Up * 0.5f, new Color(0.55f, 0.07f, 0.05f), 12);
        _coopAnimalKills++;
        if (CoopActive && _coopReady)
        {
            var pl = Bytes(w => { w.Write((byte)CoopPlayKind.AnimalKill); w.Write(path); CoopWV(w, xf.Origin); });
            if (_coopClient) CoopSend(_coopLink, CoopMsg.PlayHit, pl);
            else { var ev = Bytes(w => { w.Write((byte)CoopPlayEvt.AnimalKill); w.Write(0); w.Write(path); CoopWV(w, xf.Origin); }); CoopBroadcast(CoopMsg.PlayEvent, ev); }
        }
        return $"{name} killed — " + PiGive("Raw Meat", 2 + (int)(xf.Basis.Scale.Y * 3)) + ", " + PiGive("Animal Fat", 4);
    }

    // PlaySpawns.cs PsMakeBodies: one blocking (layer 1) capsule per animal, sized by kind, aimed at like any spawn.
    StaticBody3D CoopAnimalBody(int i)
    {
        var xf = _spInst[i].Xf; string p = _spPrefabs[_spInst[i].Prefab].ToLowerInvariant();
        var (r, h) = p.Contains("bear") ? (0.9f, 1.7f) : p.Contains("chicken") ? (0.25f, 0.6f) : p.Contains("stag") || p.Contains("horse") ? (0.55f, 1.8f) : (0.5f, 1.1f);
        float s = Mathf.Clamp(xf.Basis.Scale.Y, 0.5f, 2f); r *= s; h = Mathf.Max(h * s, 2f * r + 0.05f);
        var b = PsNewBody(i, 1);
        b.AddChild(new CollisionShape3D { Shape = new CapsuleShape3D { Radius = r, Height = h }, Position = xf.Origin + Vector3.Up * (h * 0.5f) });
        return b;
    }

    void CoopRemoveAnimalNear(string path, Vector3 pos)
    {
        if (_spInst == null || _spPrefabs == null || _spByPrefab == null) return;
        int p = System.Array.FindIndex(_spPrefabs, x => string.Equals(x, path, System.StringComparison.OrdinalIgnoreCase));
        if (p < 0 || _spByPrefab[p] == null) return;
        int best = -1; float bd = 4f;
        foreach (int i in _spByPrefab[p]) { if (_psGone.Contains(i)) continue; float d = _spInst[i].Xf.Origin.DistanceSquaredTo(pos); if (d < bd) { bd = d; best = i; } }
        if (best >= 0) { PsRemove(best); _coopAnimalKills++; }
    }

    // ---------------------------------------------------------------- per frame (CoopVisualsTick): bodies, respawn, HUD
    void CoopPlayTick()
    {
        PvpCoopTick();   // CoopPvp.cs: state for late joiners, held item, bots, kill feed HUD
        PvpRespawnTick();
        if (!_playMode || _player == null || _playRoot == null) { if (_coopPlayBodies.Count > 0) CoopPlayBodiesClear(); if (_coopHpLabel != null && GodotObject.IsInstanceValid(_coopHpLabel)) _coopHpLabel.Visible = false; return; }
        if (_coopPlaySpawn == Vector3.Zero) _coopPlaySpawn = _player.GlobalPosition;
        var me = _player.GlobalPosition;
        foreach (var (id, v) in _coopViz)
        {
            bool want = CoopPeerWalking(id) && CoopHpOf(id) > 0f && _coopAnim.TryGetValue(id, out var s) && s.SmFeet.DistanceTo(me) < PvpBodyRange;   // revolver range
            _coopPlayBodies.TryGetValue(id, out var b);
            if (b != null && !GodotObject.IsInstanceValid(b)) { _coopPlayBodies.Remove(id); b = null; }
            if (!want) { if (b != null) { b.QueueFree(); _coopPlayBodies.Remove(id); } continue; }
            if (b == null)
            {
                b = new StaticBody3D { Name = $"CoopPlayer{id}", CollisionLayer = 1, CollisionMask = 0, TopLevel = true };
                b.SetMeta("coopPeer", id);
                b.AddChild(new CollisionShape3D { Shape = new CapsuleShape3D { Radius = 0.35f, Height = 1.8f }, Position = new Vector3(0, 0.9f, 0) });
                _playRoot.AddChild(b); _coopPlayBodies[id] = b;
            }
            b.GlobalPosition = _coopAnim[id].SmFeet;
        }
        foreach (var id in _coopPlayBodies.Keys.Where(k => !_coopViz.ContainsKey(k)).ToList()) { if (GodotObject.IsInstanceValid(_coopPlayBodies[id])) _coopPlayBodies[id].QueueFree(); _coopPlayBodies.Remove(id); }
        CoopHpHud();
    }

    void CoopPlayBodiesClear()
    {
        foreach (var b in _coopPlayBodies.Values) if (GodotObject.IsInstanceValid(b)) b.QueueFree();
        _coopPlayBodies.Clear(); _coopPlaySpawn = Vector3.Zero;
    }

    void CoopHpHud()
    {
        if (_playHud == null || !GodotObject.IsInstanceValid(_playHud)) return;
        if (_coopHpLabel == null || !GodotObject.IsInstanceValid(_coopHpLabel))
        {
            _coopHpLabel = new Label { Name = "CoopHealth" };
            _coopHpLabel.AddThemeFontSizeOverride("font_size", 20);
            _coopHpLabel.AddThemeConstantOverride("outline_size", 6);
            _coopHpLabel.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
            _coopHpLabel.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
            _coopHpLabel.OffsetLeft = 18; _coopHpLabel.OffsetTop = -120; _coopHpLabel.OffsetBottom = -96;
            _playHud.AddChild(_coopHpLabel);
        }
        _coopHpLabel.Visible = CoopActive && _playMode;
        string t = (_coopPlayDead ? "DEAD — respawning…" : $"Health {_coopMyHp:0}") + PvpHudTag();
        if (_coopHpLabel.Text != t) _coopHpLabel.Text = t;
        _coopHpLabel.Modulate = CoopNow < _coopHurtUntil || _coopPlayDead ? new Color(1f, 0.35f, 0.3f) : _coopMyHp < 40f ? new Color(1f, 0.75f, 0.4f) : Colors.White;
    }

    // Name tag addition: health of a walking player once hurt.
    string CoopHpTag(int id) => CoopActive && CoopPeerWalking(id) && CoopHpOf(id) < 100f ? (CoopHpOf(id) <= 0f ? "  · dead" : $"  · ♥{CoopHpOf(id):0}") : "";
    bool CoopPeerDown(int id) => CoopHpOf(id) <= 0f && CoopPeerWalking(id);

}
