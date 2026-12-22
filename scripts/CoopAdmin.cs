using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Co-op admin tools (coopadmin13), in the Session window:
//   • Admins: the host, plus players the host makes admins (role Admin, "Make admin"). Admins teleport players to
//     themselves, go to a player, draw zones (CoopZones.cs) and kick / ban; only the host changes roles and the ban list.
//   • Teleport: the host sends Teleport to each target (spread on a small ring round the admin, kept inside the target's
//     confine zones); in play mode the target lands on the floor below that point (PlayStart.cs), otherwise its camera moves.
//   • Kick / Ban with an optional message: the player sees it in a dialog and its editor unloads the shared map (back to the
//     start screen, nothing kept). A ban also blocks rejoining: by the install id every editor sends on join (and the
//     address for editors without one), for this session, a time or permanently (permanent / timed bans are saved in the
//     host's user data, coop_bans.cfg). Banned joins are refused before the password. A lost connection keeps the map and
//     offers Reconnect.
public partial class Main
{
    bool CoopAmAdmin => _coopHost || (_coopClient && _coopMyRole == CoopRole.Admin);

    // ---------------------------------------------------------------- late tick (after movement, before drawing)
    ServerSpawnsTicker _admTicker; bool _admWasHost, _admWasClient; int _admRemovedKind; CoopRole _admLastRole;
    void CoopAdminEnsureTicker()
    {
        if (_admTicker != null && GodotObject.IsInstanceValid(_admTicker)) return;
        _admTicker = new ServerSpawnsTicker { Name = "CoopAdminTicker", ProcessPriority = 100 };
        _admTicker.OnTick = _ => CoopAdminLate();
        AddChild(_admTicker);
    }

    void CoopAdminLate()
    {
        double now = CoopNow;
        if (_coopHost && !_admWasHost) CoopAdminSessionStart();
        if (_coopClient && !_admWasClient) CoopAdminSessionStart();
        if (_admWasClient && !CoopActive) CoopAdminClientEnded();
        _admWasHost = _coopHost; _admWasClient = _coopClient;
        if (_coopClient && _coopMyRole != _admLastRole)
        {
            if (_coopMyRole == CoopRole.Admin) CoopNotify("The host made you an admin: Session window ▸ Teleport to me, Kick…, Ban…, Zones…", new Color(0.6f, 0.85f, 1f));
            else if (_admLastRole == CoopRole.Admin) CoopNotify("You are no longer an admin.", new Color(1f, 0.75f, 0.4f));
            _admLastRole = _coopMyRole; CoopAdminRowsRefresh();
        }
        else if (!_coopClient) _admLastRole = CoopRole.Viewer;
        if (CoopActive && !_coopFrozen)
        {
            if (_coopHost) CoopZonesHostTick(now);
            CoopZonesClientLate();
        }
        CoopZoneBannerTick();
        CoopZonesVizTick(now);
        CoopDmTick();
    }

    void CoopAdminSessionStart()
    {
        _coopZoneSent.Clear(); _confineOut.Clear(); _confineNext.Clear(); _dmRate.Clear();
        _dmThreads.Clear(); _dmUnread.Clear(); _admRemovedKind = 0; _zoneNoticeSig = "|";
        if (_coopClient) { _coopZones.Clear(); _coopZoneVer = -1; }
        if (_coopHost) { CoopBansLoad(); _coopBans.RemoveAll(b => b.Session); _coopHostZonesVerBump(); }
        _admSessionCid.Clear();
        CoopDmPanelRefresh();
    }
    void _coopHostZonesVerBump() { _coopZoneVer++; CoopZonesChangedLocal(); }

    // A joined editor's session ended: kicked / banned → handled already (map unloaded); lost link → keep the map, offer Reconnect.
    void CoopAdminClientEnded()
    {
        _coopZones.Clear(); CoopZonesChangedLocal();
        if (_admRemovedKind != 0 || CoopAutoReconnecting) return;   // CoopLinkRobustness.cs: reconnecting by itself (dialog only if that fails)
        string s = _coopLastStatus ?? "";
        if (s.Contains("lost connection") || s.Contains("stopped responding"))
            CoopAdminDialog("Connection lost", "The connection to the host was lost. The map stays open here (File ▸ Save Map As keeps a copy).\nReconnect joins the session again.", true);
    }

    // ---------------------------------------------------------------- messages
    // CoopRoles.cs CoopHostHandleExtra hook.
    bool CoopAdminHostMsg(CoopPeer p, CoopMsg t, byte[] pl)
    {
        switch (t)
        {
            case CoopMsg.AdminOp: CoopHostAdminOp(p, pl); return true;
            case CoopMsg.Dm: CoopHostDm(p, pl); return true;   // CoopChat.cs
        }
        return false;
    }

    // CoopRoles.cs CoopClientHandleExtra hook.
    bool CoopAdminClientMsg(CoopPeer p, CoopMsg t, byte[] pl)
    {
        switch (t)
        {
            case CoopMsg.Teleport: CoopOnTeleport(pl); return true;
            case CoopMsg.Zones: CoopClientZones(pl); return true;
            case CoopMsg.ZoneDenied: CoopClientZoneDenied(pl); return true;
            case CoopMsg.Dm: CoopClientDm(pl); return true;
            case CoopMsg.Removed: CoopOnRemoved(pl); return true;
        }
        return false;
    }

    void CoopHostAdminOp(CoopPeer p, byte[] pl)
    {
        if (CoopRoleOf(p.Id) != CoopRole.Admin || pl.Length < 1) { GD.Print($"[coop] admin request from non-admin {p.Name} ignored"); return; }
        using var r = new BinaryReader(new MemoryStream(pl));
        byte op = r.ReadByte();
        switch (op)
        {
            case 1:
            {
                int n = System.Math.Clamp(r.ReadInt32(), 0, 256); var ids = new List<int>();
                for (int i = 0; i < n; i++) ids.Add(r.ReadInt32());
                var pos = CoopRV(r); float yaw = r.ReadSingle();
                if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)) return;
                CoopHostTeleport(ids.Where(id => id != 0 && id != p.Id).ToList(), pos, yaw, p.Name);
                return;
            }
            case 2: { var z = ZoneRead(r); int id = CoopZoneUpsert(z); if (id > 0) GD.Print($"[coop] {p.Name} changed zone {id} ({z.Name})"); return; }
            case 3: CoopZoneDelete(r.ReadInt32()); return;
            case 4:
            {
                int n = System.Math.Clamp(r.ReadInt32(), 0, 256); var ids = new List<int>();
                for (int i = 0; i < n; i++) ids.Add(r.ReadInt32());
                bool ban = r.ReadBoolean(); string msg = r.ReadString(); int minutes = r.ReadInt32();
                foreach (var id in ids) if (id != 0 && CoopRoleOf(id) != CoopRole.Admin) CoopRemovePlayer(id, ban, msg, minutes, p.Name);   // admins can't remove the host or other admins
                return;
            }
        }
    }

    // ---------------------------------------------------------------- teleport
    // Where an admin "is": the play-mode character's feet, else the camera.
    Vector3 CoopMyPos(out float yaw, out bool feet)
    {
        feet = _playMode && _player != null && GodotObject.IsInstanceValid(_player);
        yaw = feet ? _pYaw : _yaw;
        return feet ? _player.GlobalPosition : _cam?.GlobalPosition ?? Vector3.Zero;
    }

    void CoopTeleportToMe(List<int> ids)
    {
        ids = ids.Where(id => id > 0 && id != _coopPeerId && _coopNames.ContainsKey(id)).Distinct().ToList();
        if (ids.Count == 0) { CoopStatus("Select one or more players in the list first."); return; }
        if (!CoopAmAdmin) { CoopStatus("Only admins can teleport players."); return; }
        var pos = CoopMyPos(out float yaw, out bool feet);
        if (feet) pos += Vector3.Up * PlayEye;   // a target in the editor gets its camera at eye height
        if (_coopHost) CoopHostTeleport(ids, pos, yaw, _coopName);
        else CoopSend(_coopLink, CoopMsg.AdminOp, Bytes(w => { w.Write((byte)1); w.Write(ids.Count); foreach (var id in ids) w.Write(id); CoopWV(w, pos); w.Write(yaw); }));
        CoopStatus($"Teleporting {string.Join(", ", ids.Select(CoopNameOf))} to you.");
    }

    void CoopHostTeleport(List<int> ids, Vector3 pos, float yaw, string by)
    {
        int k = 0;
        foreach (var id in ids)
        {
            var p = _coopPeers.FirstOrDefault(q => q.Authed && !q.Closing && q.Id == id);
            if (p == null) continue;
            float a = 2.4f * k, rad = 2.5f + 1.2f * (k / 6); k++;   // spread round the admin, never on top of each other
            var dest = pos + new Vector3(Mathf.Cos(a) * rad, 0, Mathf.Sin(a) * rad);
            var conf = ZonesOfPeer(id, ZoneConfine);
            if (conf.Count > 0 && !ZonesContain(conf, dest)) { var q = ZonesClamp(conf, new Vector2(dest.X, dest.Z), 2f); dest = new Vector3(q.X, dest.Y, q.Y); CoopStatus($"{p.Name} is confined: placed at the nearest point of its zone."); }
            CoopSend(p, CoopMsg.Teleport, Bytes(w => { CoopWV(w, dest); w.Write(yaw); w.Write((byte)1); w.Write(by ?? ""); }));
            _admTeleportsSent++;
        }
    }
    int _admTeleportsSent, _admTeleportsIn;

    // Client: flags 1 = admin teleport (face the admin's way), 2 = moved back into the confine zone.
    void CoopOnTeleport(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        var pos = CoopRV(r); float yaw = r.ReadSingle(); byte flags = r.ReadByte(); string by = r.ReadString();
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z) || _cam == null) return;
        _admTeleportsIn++;
        CoopMoveSelfTo(pos, (flags & 1) != 0 ? yaw : (float?)null);
        if ((flags & 2) != 0) CoopZoneFlash("You were outside your confine zone and were moved back.");
        else CoopNotify($"{(string.IsNullOrEmpty(by) ? "An admin" : by)} teleported you.", new Color(0.6f, 0.85f, 1f));
    }

    // Camera (editor) or play-mode character (on the floor below the point) to pos.
    void CoopMoveSelfTo(Vector3 pos, float? yaw)
    {
        if (_playMode && _player != null && GodotObject.IsInstanceValid(_player))
        {
            var spot = PlayStartSpot(pos + Vector3.Up * 2f, out var why);
            _player.GlobalPosition = spot + Vector3.Up * 0.02f; _player.Velocity = Vector3.Zero;
            if (yaw is float y) _pYaw = y;
            UpdateTerrainPatch(true); RefreshPlayBodies(true);
            _playCamPos = pos + Vector3.Up * 2f;   // leaving play mode puts the camera here, not back where it was
            GD.Print($"[coop] moved to {spot} ({why})");
        }
        else
        {
            float ground = SampleTerrain(pos.X, pos.Z);
            _cam.GlobalPosition = new Vector3(pos.X, Mathf.Max(pos.Y, ground + 1.5f), pos.Z);
            if (yaw is float y) _yaw = y;
            GD.Print($"[coop] camera moved to {_cam.GlobalPosition}");
        }
    }

    // Where a player is as this editor knows it (host: its last presence; others: the avatar).
    Vector3? CoopPeerPos(int id)
    {
        if (_coopHost && _coopPres.TryGetValue(id, out var s)) return s.Pos;
        if (_coopViz.TryGetValue(id, out var v) && v.Has) return v.Target;
        return null;
    }

    void CoopGoToPlayer(int id)
    {
        if (id == _coopPeerId || !_coopNames.ContainsKey(id)) { CoopStatus("Select another player in the list first."); return; }
        var p = CoopPeerPos(id);
        if (p == null) { CoopStatus($"{CoopNameOf(id)}'s position isn't known yet (still loading the map?)."); return; }
        var cam = _cam.GlobalPosition; var back = new Vector3(cam.X - p.Value.X, 0, cam.Z - p.Value.Z);
        back = back.LengthSquared() > 1e-4f ? back.Normalized() * 4f : new Vector3(0, 0, 4f);   // stop a few metres short, looking at them
        var dest = p.Value + back + Vector3.Up * 1.5f;
        var conf = MyZones(ZoneConfine);
        if (conf.Count > 0 && !ZonesContain(conf, dest)) { CoopZoneFlash("That player is outside your confine zone."); return; }
        CoopMoveSelfTo(dest, Mathf.Atan2(back.X, back.Z));
        CoopStatus($"Went to {CoopNameOf(id)}.");
    }

    // ---------------------------------------------------------------- kick / ban
    sealed class CoopBan { public string Cid = "", Addr = "", Name = "", Msg = "", By = ""; public long Until; public bool Session; public long At; }
    readonly List<CoopBan> _coopBans = new(); bool _coopBansLoaded;
    readonly Dictionary<CoopPeer, string> _admSessionCid = new();
    static string CoopBansFile => UserFile("coop_bans.cfg");
    static long UnixNow => System.DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // Stable id of this install (sent on join, used for bans instead of the name).
    static string _coopCid;
    static string CoopClientId
    {
        get
        {
            if (_coopCid != null) return _coopCid;
            string f = UserFile("coop_client_id.txt");
            try { if (File.Exists(f)) _coopCid = File.ReadAllText(f).Trim(); } catch { }
            if (string.IsNullOrEmpty(_coopCid) || _coopCid.Length > 64)
            {
                _coopCid = System.Guid.NewGuid().ToString("N");
                try { Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, _coopCid); } catch { }
            }
            return _coopCid;
        }
    }

    void CoopBansLoad()
    {
        if (_coopBansLoaded) return;
        _coopBansLoaded = true;
        var cf = new ConfigFile();
        if (cf.Load(CoopBansFile) != Error.Ok) return;
        foreach (var sec in cf.GetSections())
        {
            var b = new CoopBan
            {
                Cid = (string)cf.GetValue(sec, "cid", ""), Addr = (string)cf.GetValue(sec, "addr", ""), Name = (string)cf.GetValue(sec, "name", ""),
                Msg = (string)cf.GetValue(sec, "msg", ""), By = (string)cf.GetValue(sec, "by", ""), Until = (long)cf.GetValue(sec, "until", 0L), At = (long)cf.GetValue(sec, "at", 0L),
            };
            if (b.Until == 0 || b.Until > UnixNow) _coopBans.Add(b);
        }
    }

    void CoopBansSave()
    {
        var cf = new ConfigFile(); int i = 0;
        foreach (var b in _coopBans.Where(b => !b.Session && (b.Until == 0 || b.Until > UnixNow)))
        {
            string sec = $"ban{i++}";
            cf.SetValue(sec, "cid", b.Cid); cf.SetValue(sec, "addr", b.Addr); cf.SetValue(sec, "name", b.Name); cf.SetValue(sec, "msg", b.Msg);
            cf.SetValue(sec, "by", b.By); cf.SetValue(sec, "until", b.Until); cf.SetValue(sec, "at", b.At);
        }
        try { Directory.CreateDirectory(Path.GetDirectoryName(CoopBansFile)); cf.Save(CoopBansFile); } catch (System.Exception ex) { GD.PrintErr($"[coop] bans not saved: {ex.Message}"); }
    }

    CoopBan CoopBanFor(string cid, string addr)
    {
        CoopBansLoad();
        _coopBans.RemoveAll(b => b.Until != 0 && b.Until <= UnixNow);
        string host = CoopAddrHost(addr);
        return _coopBans.FirstOrDefault(b => (b.Cid != "" && b.Cid == cid) || ((b.Cid == "" || cid == "") && b.Addr != "" && b.Addr == host));
    }

    static string CoopBanText(CoopBan b) => "You are banned from this session" + (b.Until > 0 ? $" until {System.DateTimeOffset.FromUnixTimeSeconds(b.Until).ToLocalTime():yyyy-MM-dd HH:mm}" : b.Session ? " (until the host restarts it)" : "") + "." + (string.IsNullOrWhiteSpace(b.Msg) ? "" : "\n\n" + b.Msg);

    // Coop.cs Hello hook: reads the joiner's install id; a banned joiner is refused before the password.
    bool CoopBanRefused(CoopPeer p, BinaryReader r)
    {
        string cid = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : "";
        if (cid.Length > 64) cid = cid[..64];
        _admSessionCid[p] = cid;
        var b = CoopBanFor(cid, p.Addr);
        if (b == null) return false;
        GD.Print($"[coop] refused banned player '{p.Name}' from {p.Addr}");
        CoopStatus($"Refused {p.Name}: banned ({b.Name}).");
        CoopSend(p, CoopMsg.Removed, Bytes(w => { w.Write((byte)3); w.Write(CoopBanText(b)); w.Write(b.By ?? ""); }));
        CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write(CoopBanText(b).Replace("\n\n", " "))));
        p.Closing = true;
        _admBanRefusals++;
        return true;
    }
    int _admBanRefusals;

    // minutes: 0 = this session, -1 = permanent, else that long.
    void CoopRemovePlayer(int id, bool ban, string msg, int minutes, string by = null)
    {
        if (!_coopHost) { CoopSend(_coopLink, CoopMsg.AdminOp, Bytes(w => { w.Write((byte)4); w.Write(1); w.Write(id); w.Write(ban); w.Write(msg ?? ""); w.Write(minutes); })); return; }
        var p = _coopPeers.FirstOrDefault(q => q.Authed && q.Id == id && !q.Closing);
        if (p == null) return;
        by ??= _coopName;
        msg = (msg ?? "").Trim(); if (msg.Length > 300) msg = msg[..300];
        CoopRequestRemove(id);
        _coopRoleMemory.Remove(CoopRoleKey(p));
        string text = (ban ? "You were banned from the session" : "You were removed from the session") + $" by {by}." + (msg.Length > 0 ? "\n\n" + msg : ban ? "" : "\n\nYou can join again.");
        if (ban)
        {
            var b = new CoopBan { Cid = _admSessionCid.GetValueOrDefault(p, ""), Addr = CoopAddrHost(p.Addr), Name = p.Name, Msg = msg, By = by, At = UnixNow, Session = minutes == 0, Until = minutes > 0 ? UnixNow + minutes * 60L : 0 };
            CoopBansLoad(); _coopBans.Add(b);
            if (!b.Session) CoopBansSave();
            CoopBansPanelRefresh();
        }
        CoopSend(p, CoopMsg.Removed, Bytes(w => { w.Write((byte)(ban ? 2 : 1)); w.Write(text); w.Write(by); }));
        CoopSend(p, CoopMsg.Reject, Bytes(w => w.Write(ban ? "The host banned you from the session." : "The host removed you from the session.")));   // older editors read this one
        p.Closing = true;
        CoopStatus(ban ? $"Banned {p.Name}{(minutes == 0 ? " for this session" : minutes < 0 ? " permanently" : $" for {CoopDurText(minutes)}")}." : $"Removed {p.Name} from the session.");
    }

    static string CoopDurText(int minutes) => minutes >= 1440 ? $"{minutes / 1440} day(s)" : minutes >= 60 ? $"{minutes / 60} hour(s)" : $"{minutes} minute(s)";

    void CoopUnban(CoopBan b)
    {
        if (!_coopBans.Remove(b)) return;
        CoopBansSave();
        CoopStatus($"Unbanned {b.Name}.");
        CoopBansPanelRefresh();
    }

    // Joined editor: kicked / banned → session over, the shared map unloaded, the message in a dialog. 3 = refused join.
    void CoopOnRemoved(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        byte kind = r.ReadByte(); string text = r.ReadString();
        _admRemovedKind = kind;
        if (kind == 3) { CoopAdminDialog("Can't join", text, false); return; }   // the Reject that follows ends the attempt; this editor's own map stays
        CoopStop(kind == 2 ? "banned by the host" : "removed by the host");
        CoopUnloadSessionMap();
        CoopAdminDialog(kind == 2 ? "Banned" : "Removed from the session", text, false);
    }

    int _admUnloads;
    async void CoopUnloadSessionMap()
    {
        string f = MapFile;
        try { await ResetToBlankWorldAsync(); } catch (System.Exception ex) { GD.PrintErr($"[coop] unload: {ex.Message}"); }
        ShowStartMenu();
        if (!string.IsNullOrEmpty(f) && IsCoopTempMap(f)) { try { File.Delete(f); } catch { } }
        _admUnloads++;
        GD.Print("[coop] the shared map was unloaded");
    }

    AcceptDialog _admDialog; string _admLastDialog = "";
    void CoopAdminDialog(string title, string text, bool reconnect)
    {
        _admLastDialog = $"{title}: {text}";
        GD.Print($"[coop] dialog {_admLastDialog.Replace('\n', ' ')}");
        if (_admDialog != null && GodotObject.IsInstanceValid(_admDialog)) _admDialog.QueueFree();
        _admDialog = new AcceptDialog { Title = title, DialogText = text, OkButtonText = reconnect ? "Close" : "OK", DialogAutowrap = true, MinSize = new Vector2I(420, 0) };
        if (reconnect)
        {
            _admDialog.AddButton("Reconnect", true, "reconnect");
            _admDialog.CustomAction += a => { if (a == "reconnect") { _admDialog.Hide(); CoopReconnect(); ShowCoopPanel(2); } };
        }
        AddChild(_admDialog);
        _admDialog.PopupCentered(new Vector2I(440, 160));
    }

    // ---------------------------------------------------------------- admin role
    void CoopSetAdmin(int id, bool admin)
    {
        if (!_coopHost || id == 0 || !_coopNames.TryGetValue(id, out var name)) return;
        var role = admin ? CoopRole.Admin : CoopRole.Editor;
        var peer = _coopPeers.FirstOrDefault(q => q.Authed && q.Id == id);
        if (peer != null) _coopRoleMemory[CoopRoleKey(peer)] = role;
        if (CoopRoleOf(id) == role) return;
        CoopRequestRemove(id);
        _coopRoles[id] = role;
        CoopSendRoles();
        CoopSendMapPw(peer);
        CoopStatus(admin ? $"{name} is now an admin (teleport, zones, kick / ban)." : $"{name} is no longer an admin (still an editor).");
        RefreshCoopPanel();
    }

    // ---------------------------------------------------------------- session window rows
    HBoxContainer _admRow1, _admRow2, _admRow3; Button _admMsgBtn, _admAdminBtn, _admBansBtn;
    List<int> CoopSelPlayers() => _coopListSelIds.Where(id => id != _coopPeerId && _coopNames.ContainsKey(id)).ToList();

    // Coop.cs RefreshCoopPanel hook (after the roles list).
    void CoopAdminPanel()
    {
        CoopAdminEnsureTicker();
        Callable.From(CoopAdminPanelRows).CallDeferred();   // after RefreshCoopPanel rebuilt the roles rows
    }

    void CoopAdminPanelRows()
    {
        if (_coopUserList == null || _coopPvpRow == null || !GodotObject.IsInstanceValid(_coopPvpRow)) return;
        if (_admRow1 == null || !GodotObject.IsInstanceValid(_admRow1))
        {
            Button B(HBoxContainer row, string text, string tip, System.Action a)
            {
                var b = new Button { Text = text, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                b.Pressed += a; row.AddChild(b); return b;
            }
            _admRow1 = new HBoxContainer { Name = "CoopPlayerRow" };
            _admMsgBtn = B(_admRow1, "Message", "Private message to the selected player (only the two of you see it)", () => { var s = CoopSelPlayers(); CoopDmShow(s.Count > 0 ? s[0] : -1); });
            B(_admRow1, "Go to player", "Move your camera (or your character in play mode) next to the selected player", () => { var s = CoopSelPlayers(); if (s.Count == 0) CoopStatus("Select a player in the list first."); else CoopGoToPlayer(s[0]); });
            _admRow2 = new HBoxContainer { Name = "CoopAdminRow2" };
            B(_admRow2, "Teleport to me", "Move the selected players to you (editor camera, or onto the ground in play mode)", () => CoopTeleportToMe(CoopSelPlayers()));
            B(_admRow2, "Kick…", "Disconnect the selected players with a message; they can join again", () => CoopKickBanAsk(false));
            B(_admRow2, "Ban…", "Disconnect the selected players and stop them joining again", () => CoopKickBanAsk(true));
            _admRow3 = new HBoxContainer { Name = "CoopAdminRow3" };
            B(_admRow3, "Zones…", "Draw edit / confine zones and give them to players", CoopZonesShow);
            _admAdminBtn = B(_admRow3, "Make admin", "Admins can teleport players, draw zones and kick / ban (not the host or other admins)", () =>
            {
                var s = CoopSelPlayers().Where(id => id != 0).ToList();
                if (s.Count == 0) { CoopStatus("Select one or more players in the list first."); return; }
                bool make = s.Any(id => CoopRoleOf(id) != CoopRole.Admin);
                foreach (var id in s) CoopSetAdmin(id, make);
            });
            _admBansBtn = B(_admRow3, "Bans…", "Banned players; unban them here", CoopBansShow);
            var parent = _coopUserList.GetParent();
            int at = _coopPvpRow.GetIndex() + 1;
            foreach (var row in new[] { _admRow1, _admRow2, _admRow3 }) { parent.AddChild(row); parent.MoveChild(row, at++); }
            _coopUserList.MultiSelected += (ix, on) => CoopAdminRowsRefresh();
            _coopUserList.ItemSelected += ix => CoopAdminRowsRefresh();
        }
        CoopAdminRowsRefresh();
    }

    void CoopAdminRowsRefresh()
    {
        if (_admRow1 == null || !GodotObject.IsInstanceValid(_admRow1)) return;
        _admRow1.Visible = CoopActive; _admRow2.Visible = CoopActive && CoopAmAdmin; _admRow3.Visible = CoopActive && CoopAmAdmin;
        _admAdminBtn.Visible = _coopHost; _admBansBtn.Visible = _coopHost;
        var s = CoopSelPlayers().Where(id => id != 0).ToList();
        _admAdminBtn.Text = s.Count > 0 && s.All(id => CoopRoleOf(id) == CoopRole.Admin) ? "Remove admin" : "Make admin";
        int unread = _dmUnread.Values.Sum();
        _admMsgBtn.Text = unread > 0 ? $"Message ({unread} unread)" : "Message";
    }

    // One dialog for every selected player: message (optional) and, for a ban, how long.
    void CoopKickBanAsk(bool ban)
    {
        var ids = CoopSelPlayers().Where(id => id != 0 && (_coopHost || CoopRoleOf(id) != CoopRole.Admin)).ToList();
        if (ids.Count == 0) { CoopStatus("Select one or more players in the list first (not the host" + (_coopHost ? "" : " or an admin") + ")."); return; }
        var dlg = new ConfirmationDialog { Title = ban ? "Ban players" : "Kick players", OkButtonText = ban ? "Ban" : "Kick" };
        var vb = new VBoxContainer();
        vb.AddChild(new Label { Text = $"{(ban ? "Ban" : "Kick")} {string.Join(", ", ids.Select(CoopNameOf))}?" });
        vb.AddChild(new Label { Text = "Message they will see (optional):" });
        var msg = new LineEdit { PlaceholderText = ban ? "e.g. Griefing is not allowed here" : "e.g. Please rejoin with your real name", CustomMinimumSize = new Vector2(360, 0), MaxLength = 300 };
        vb.AddChild(msg);
        OptionButton dur = null;
        int[] mins = { 0, 60, 1440, 10080, -1 };
        if (ban)
        {
            var row = new HBoxContainer();
            row.AddChild(new Label { Text = "Ban for" });
            dur = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            foreach (var t in new[] { "this session", "1 hour", "1 day", "1 week", "permanently" }) dur.AddItem(t);
            if (!_coopHost) { dur.Select(0); dur.Disabled = true; dur.TooltipText = "Admins ban for this session; the host can ban for longer"; }
            row.AddChild(dur); vb.AddChild(row);
        }
        dlg.AddChild(vb);
        dlg.Confirmed += () => { int m = ban ? mins[System.Math.Max(0, dur.Selected)] : 0; foreach (var id in ids) CoopRemovePlayer(id, ban, msg.Text, m); dlg.QueueFree(); };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered(new Vector2I(400, ban ? 190 : 150));
        msg.CallDeferred(Control.MethodName.GrabFocus);
    }

    // ---------------------------------------------------------------- ban list window (host)
    PanelContainer _bansPanel; VBoxContainer _bansBox;
    void CoopBansShow()
    {
        if (_bansPanel == null || !GodotObject.IsInstanceValid(_bansPanel))
        {
            var vs = GetViewport().GetVisibleRect().Size;
            _bansPanel = new PanelContainer { Name = "CoopBansPanel", Position = new Vector2(vs.X * 0.5f + 220, 120), Size = new Vector2(420, 300) };
            var root = new VBoxContainer();
            root.AddChild(new Label { Text = "Banned players can't join your sessions. Bans for a time or permanent are kept\nafter you close Rust Build; \"this session\" bans end when you stop hosting.", Modulate = new Color(0.82f, 0.85f, 0.9f) });
            var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(400, 220), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            _bansBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            scroll.AddChild(_bansBox); root.AddChild(scroll);
            _bansPanel.AddChild(root);
            _uiLayer.AddChild(_bansPanel);
            MakeFloating(_bansPanel, "Co-op Bans", 420, 300);
        }
        _bansPanel.Visible = true;
        CoopBansPanelRefresh();
    }

    void CoopBansPanelRefresh()
    {
        if (_bansPanel == null || !GodotObject.IsInstanceValid(_bansPanel) || !_bansPanel.Visible) return;
        CoopBansLoad();
        foreach (var c in _bansBox.GetChildren()) c.QueueFree();
        _coopBans.RemoveAll(b => b.Until != 0 && b.Until <= UnixNow);
        if (_coopBans.Count == 0) _bansBox.AddChild(new Label { Text = "Nobody is banned.", Modulate = new Color(0.7f, 0.72f, 0.76f) });
        foreach (var b in _coopBans.ToList())
        {
            var row = new HBoxContainer();
            string until = b.Session ? "this session" : b.Until == 0 ? "permanent" : $"until {System.DateTimeOffset.FromUnixTimeSeconds(b.Until).ToLocalTime():yyyy-MM-dd HH:mm}";
            row.AddChild(new Label { Text = $"{b.Name}  ({b.Addr}) — {until}", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = string.IsNullOrEmpty(b.Msg) ? "No message" : b.Msg, ClipText = true });
            var un = new Button { Text = "Unban" };
            un.Pressed += () => CoopUnban(b);
            row.AddChild(un);
            _bansBox.AddChild(row);
        }
    }

    // ---------------------------------------------------------------- viewport input
    // Main.cs _UnhandledInput hook: zone drawing (admins).
    bool CoopAdminInput(InputEvent e) => CoopZoneDrawInput(e);

}
