using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Co-op roles (protocol 3). The host is the admin. Joiners start view-only; the host lets them edit from the
// bottom-left join popup or from the Co-op panel (Allow editing / View only / Kick). Enforced by the host: an edit
// message from a view-only editor is not applied or forwarded — the host answers Denied plus its own state for
// whatever the message touched, so the viewer's copy snaps back. The viewer's editor blocks edit input and shows a
// VIEW ONLY banner with an "Ask to edit" button (RequestEdit → the host's popup again).
public partial class Main
{
    enum CoopRole : byte { Viewer = 0, Editor = 1, Admin = 2 }
    readonly Dictionary<int, CoopRole> _coopRoles = new();
    CoopRole _coopMyRole = CoopRole.Viewer;
    int _coopDenied;   // edit messages the host rejected (host: sent, client: received)

    bool CoopViewOnly => _coopClient && _coopMyRole == CoopRole.Viewer;
    CoopRole CoopRoleOf(int id) => id == 0 ? CoopRole.Admin : _coopRoles.GetValueOrDefault(id, CoopRole.Viewer);
    bool CoopMayEdit(CoopPeer p) => CoopRoleOf(p.Id) != CoopRole.Viewer;
    static string CoopRoleName(CoopRole r) => r switch { CoopRole.Admin => "admin", CoopRole.Editor => "editor", _ => "view only" };

    // ---------------------------------------------------------------- host
    // Protocol 8: the host picks the role of new players (view-only by default); an optional second password lets people
    // join as editors directly. Roles are remembered for the session by name + address, so a dropped player who reconnects
    // gets the same role back (a kick forgets it).
    CoopRole _coopDefaultRole = CoopRole.Viewer; string _coopEditPassword = "";
    readonly Dictionary<string, CoopRole> _coopRoleMemory = new();
    static string CoopRoleKey(CoopPeer p) => (p.Name ?? "").Trim().ToLowerInvariant() + "@" + CoopAddrHost(p.Addr);

    CoopRole? CoopCheckPassword(CoopPeer p, byte[] mac)
    {
        bool Match(string pw)
        {
            var want = System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pw), p.Nonce);
            return mac.Length == want.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(mac, want);
        }
        if (!string.IsNullOrEmpty(_coopEditPassword) && Match(_coopEditPassword)) return CoopRole.Editor;
        if (Match(_coopPassword)) return _coopDefaultRole;
        return null;
    }

    void CoopOnPeerAuthed(CoopPeer p, CoopRole role)
    {
        if (_coopRoleMemory.TryGetValue(CoopRoleKey(p), out var mem)) role = mem;   // reconnect: the role the host gave last time
        _coopRoles[p.Id] = role;
        if (role == CoopRole.Viewer && _coopPeers.Count(q => q.Authed && !q.Closing) <= 4 && !CoopKnownRejoin(p)) CoopRequestAdd(p.Id, false);   // few players: the join popup; many: the session panel; a player who reconnects gets none (CoopLinkRobustness.cs)
    }

    static string CoopRoleTag(CoopRole r) => r switch { CoopRole.Admin => "host", CoopRole.Editor => "editor", _ => "viewer" };
    string CoopRoleTag(int id) => CoopRoleTag(CoopRoleOf(id));

    void CoopSendRoles()
    {
        if (!_coopHost) return;
        foreach (var id in _coopRoles.Keys.Where(k => !_coopNames.ContainsKey(k)).ToList()) { _coopRoles.Remove(id); CoopRequestRemove(id); }
        var ids = _coopNames.Keys.OrderBy(k => k).ToList();
        CoopBroadcast(CoopMsg.Roles, Bytes(w => { w.Write(ids.Count); foreach (var id in ids) { w.Write(id); w.Write((byte)CoopRoleOf(id)); } }));
    }

    void CoopSetRole(int id, CoopRole role)
    {
        if (!_coopHost || id == 0 || !_coopNames.TryGetValue(id, out var name)) return;
        CoopRequestRemove(id);
        var peer = _coopPeers.FirstOrDefault(q => q.Authed && q.Id == id);
        if (peer != null) _coopRoleMemory[CoopRoleKey(peer)] = role;
        if (CoopRoleOf(id) == role) { RefreshCoopPanel(); return; }
        _coopRoles[id] = role;
        CoopSendRoles();
        if (role == CoopRole.Editor) CoopSendMapPw(_coopPeers.FirstOrDefault(q => q.Authed && q.Id == id));   // editors keep the host's password protection (CoopItems.cs)
        CoopStatus(role == CoopRole.Editor ? $"{name} can now edit." : $"{name} is now view-only.");
        RefreshCoopPanel();
    }

    void CoopKick(int id)
    {
        if (_coopHost) CoopRemovePlayer(id, false, "", 0);   // CoopAdmin.cs: Removed (the player's editor unloads the map) + Reject
    }

    void CoopHostHandleExtra(CoopPeer p, CoopMsg t, byte[] pl)
    {
        if (CoopAdminHostMsg(p, t, pl)) return;   // CoopAdmin.cs
        if (VcHostMsg(p, t, pl)) return;   // CoopVoice.cs
        if (t == CoopMsg.Massive) { CoopBigChangesHostMsg(p, pl); return; }   // CoopBigChanges.cs
        if (t == CoopMsg.SysInfo) { CoopHostSysInfo(p, pl); return; }   // CoopJoinMemory.cs
        if (t == CoopMsg.SimSync) { CsHostIn(p, pl); return; } if (t == CoopMsg.WorldSync) { WsHostIn(p, pl); return; }   // coopsync13
        if (t == CoopMsg.RequestEdit && CoopRoleOf(p.Id) == CoopRole.Viewer && !_coopAsked.Contains(p.Id))   // one open request per player (no popup spam)
        {
            CoopRequestAdd(p.Id, true);
            CoopStatus($"{p.Name} asks for edit access.");
        }
    }

    // A view-only editor sent an edit: don't apply it; send back what everyone else has for the parts it touched.
    // Denied carries the rejected message's sequence so the viewer stops waiting for its echo; the restore messages are
    // host-originated (origin 0), so the viewer applies them over its rejected change.
    void CoopDenyEdit(CoopPeer p, CoopMsg t, int seq, byte[] pl)
    {
        _coopDenied++;
        GD.Print($"[coop] denied {t} from view-only {p.Name}");
        CoopSend(p, CoopMsg.Denied, Bytes(w => { w.Write((byte)t); w.Write(seq); }));
        using var r = new BinaryReader(new MemoryStream(pl));
        switch (t)
        {
            case CoopMsg.Prefabs:
            {
                var (_, upIn, rmIn) = CoopDecodePrefabs(pl);
                var up = new List<(string id, CoopPrefRec r)>(); var rm = new List<string>();
                foreach (var id in upIn.Select(u => u.id).Concat(rmIn).Distinct())
                    if (_coopPrefShadow.TryGetValue(id, out var s)) up.Add((id, s)); else rm.Add(id);
                CoopSend(p, CoopMsg.Prefabs, CoopEditFrame(0, 0, CoopEncodePrefabs(up, rm, false)));
                break;
            }
            case CoopMsg.Terrain: CoopDenyTerrain(p, pl); break;
            case CoopMsg.Paths: case CoopMsg.Entity:
            {
                string kind = r.ReadString();   // per-item kinds: the host's full list of that kind (CoopItems.cs)
                if (CoopItemKinds.Contains(kind)) CoopSendFullItems(p, kind);
                else if (kind == "orph") CoopSend(p, CoopMsg.Entity, CoopEditFrame(0, 0, Bytes(w => { w.Write(kind); var z = Deflate(CoopEntityBytes(kind)); w.Write(z.Length); w.Write(z); })));
                break;
            }
            case CoopMsg.CustomTopo: CoopSend(p, CoopMsg.CustomTopo, CoopEditFrame(0, 0, CoopEncodeCustomTopoFull())); break;
        }
    }

    // ---------------------------------------------------------------- client
    void CoopClientHandleExtra(CoopPeer p, CoopMsg t, byte[] pl)
    {
        if (CoopAdminClientMsg(p, t, pl)) return;   // CoopAdmin.cs
        if (t is CoopMsg.Voice or CoopMsg.VoiceCtl) { VcClientMsg(t, pl); return; }   // CoopVoice.cs
        if (t == CoopMsg.Massive) { CoopBigChangesClientMsg(pl); return; }   // CoopBigChanges.cs
        if (t == CoopMsg.SimSync) { if (!_coopLoading) CsClientIn(pl); return; } if (t == CoopMsg.WorldSync) { WsClientIn(pl); return; }   // coopsync13
        if (t == CoopMsg.Roles)
        {
            using var r = new BinaryReader(new MemoryStream(pl));
            int n = r.ReadInt32(); _coopRoles.Clear();
            for (int i = 0; i < n; i++) { int id = r.ReadInt32(); _coopRoles[id] = (CoopRole)r.ReadByte(); }
            var mine = CoopRoleOf(_coopPeerId);
            if (mine != _coopMyRole)
            {
                _coopMyRole = mine;
                if (mine == CoopRole.Viewer) { SetSelectMode(); CancelPlace(); _dragging = false; CoopStatus("The host made you view-only."); }
                else CoopStatus("The host gave you edit access. Your edits now sync to everyone.");
            }
            RefreshCoopPanel();
        }
        else if (t == CoopMsg.MapPw) CoopClientMapPw(pl);   // CoopItems.cs
        else if (t == CoopMsg.Denied)
        {
            _coopDenied++;
            if (pl.Length >= 5) _coopEchoSeq = System.Math.Max(_coopEchoSeq, System.BitConverter.ToInt32(pl, 1));
            CoopViewOnlyFlash("Not applied: you are view-only. The host's version was restored.");
        }
    }

    void CoopAskToEdit()
    {
        double now = Time.GetTicksMsec() / 1000.0;
        if (!CoopViewOnly || now < _coopNextAsk) return;
        _coopNextAsk = now + 10.0;
        CoopSend(_coopLink, CoopMsg.RequestEdit, null);
        CoopViewOnlyFlash("Asked the host for edit access…");
    }
    double _coopNextAsk;

    bool CoopEditModeActive() => _tunnelMode || _cpArmed || _newPathMode || _fillMode || _wireMode || _scatterMode || _brushMode || _customMode
        || _npcMode || _vehicleMode || _ioMode || _autoTexMode || _paintMode || _sculptMode || _placePath != null || _mtcArmed;

    // Viewport input of a view-only editor: selecting, looking and flying work; everything that edits is swallowed.
    bool CoopViewOnlyInput(InputEvent e)
    {
        if (!CoopViewOnly) return false;
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && !_captured)
        {
            if (!mb.Pressed) { if (_marquee) return false; _dragging = false; _nodeDragging = false; return true; }
            if (CoopEditModeActive())
            {
                SetSelectMode(); CancelPlace(); _mtcArmed = false; _cpArmed = false; if (_newPathMode) CancelNewPath(); _customMode = false;
                CoopViewOnlyFlash("Editing tools are off: you are view-only.");
                return true;
            }
            if (BoxModHeld()) return false;   // Alt+drag marquee / Alt+click cycle only select (AltBoxSelect.cs)
            var hit = GzClickHit(PickAllFast(mb.Position, true), mb.Position);
            if (hit != null)
            {
                DeselectPath();
                if (mb.CtrlPressed)
                {
                    if (_selection.Contains(hit)) { _selection.Remove(hit); SetPrimaryBox(_selection.Count > 0 ? _selection[^1] : null); }
                    else { _selection.Add(hit); ExpandGroup(hit); SetPrimaryBox(hit); }
                }
                else Select(hit);
            }
            else
            {
                var pv = PickPath(mb.Position);
                if (pv != null && pv != _selPath) SelectPath(pv);
                else if (pv == null) MarqueePressEmpty(mb.Position);   // BoxSelect.cs: deselect + box selection (selecting is allowed)
            }
            return true;
        }
        if (e is InputEventKey k && k.Pressed && !k.Echo && CoopEditKey(k)) { CoopViewOnlyFlash($"{k.AsTextKeycode()} edits the map: you are view-only."); return true; }
        return false;
    }

    bool CoopEditKey(InputEventKey k)
    {
        if (KBAny(k, "edit.undo", "edit.redo", "edit.redo2", "edit.paste", "edit.cut", "edit.group", "edit.ungroup", "sel.tocursor", "edit.delete", "edit.savecustom",
                "path.new", "tool.scatter", "tool.brush", "tool.wire", "tool.autotex", "tool.fill", "tool.sculpt", "tool.paint", "edit.drop", "edit.rotate", "ent.npc",
                "edit.nudge.n", "edit.nudge.s", "edit.nudge.w", "edit.nudge.e", "edit.nudge.up", "edit.nudge.down",
                "sel.hide", "sel.unhide", "tool.paths", "tool.planner", "ent.data", "ent.vending", "view.merge")) return true;   // Keybinds.cs (hide / lock are shared state)
        return !_captured && KBAny(k, "edit.duplicate", "ent.vehicle", "ent.io");
    }

    // ---------------------------------------------------------------- UI: viewer banner
    PanelContainer _coopViewBanner; Label _coopViewHint; int _coopFlashGen;
    const string CoopViewHintText = "You can look around, select and chat. The host decides who may edit.";

    static StyleBoxFlat CoopBox(Color bg, Color border) => new StyleBoxFlat
    {
        BgColor = bg, BorderColor = border, BorderWidthLeft = 2, BorderWidthTop = 2, BorderWidthRight = 2, BorderWidthBottom = 2,
        CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
        ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 6, ContentMarginBottom = 6,
    };

    void CoopEnsureBanner()
    {
        if (_coopViewBanner != null && GodotObject.IsInstanceValid(_coopViewBanner)) return;
        FloatSkip.Add("CoopViewOnly");
        _coopViewBanner = new PanelContainer { Name = "CoopViewOnly", MouseFilter = Control.MouseFilterEnum.Stop };
        _coopViewBanner.AddThemeStyleboxOverride("panel", CoopBox(new Color(0.16f, 0.07f, 0.05f, 0.92f), new Color(1f, 0.45f, 0.2f)));
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        var tag = new Label { Text = "VIEW ONLY", VerticalAlignment = VerticalAlignment.Center };
        tag.AddThemeColorOverride("font_color", new Color(1f, 0.55f, 0.3f));
        tag.AddThemeFontSizeOverride("font_size", 18);
        row.AddChild(tag);
        _coopViewHint = new Label { Text = CoopViewHintText, VerticalAlignment = VerticalAlignment.Center };
        row.AddChild(_coopViewHint);
        var ask = new Button { Text = "Ask to edit", TooltipText = "Ask the host to let you edit" };
        ask.Pressed += CoopAskToEdit;
        row.AddChild(ask);
        _coopViewBanner.AddChild(row);
        _coopViewBanner.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        _coopViewBanner.GrowHorizontal = Control.GrowDirection.Both;
        _coopViewBanner.OffsetTop = 64;
        _uiLayer.AddChild(_coopViewBanner);
    }

    void CoopViewOnlyFlash(string msg)
    {
        GD.Print("[coop] " + msg);
        if (_coopViewHint == null || !GodotObject.IsInstanceValid(_coopViewHint)) return;
        _coopViewHint.Text = msg;
        _coopViewHint.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.35f));
        int gen = ++_coopFlashGen;
        GetTree().CreateTimer(3.0).Timeout += () =>
        {
            if (gen != _coopFlashGen || !GodotObject.IsInstanceValid(_coopViewHint)) return;
            _coopViewHint.Text = CoopViewHintText; _coopViewHint.RemoveThemeColorOverride("font_color");
        };
    }

    // ---------------------------------------------------------------- UI: host join / edit-request popup (bottom left)
    PanelContainer _coopReqPanel; VBoxContainer _coopReqBox;
    readonly Dictionary<int, Control> _coopReqRows = new();

    void CoopRequestAdd(int id, bool asked)
    {
        if (_uiLayer == null || !_coopNames.TryGetValue(id, out var name)) return;
        if (asked) _coopAsked.Add(id);
        if (_coopReqRows.Count >= 4 && !_coopReqRows.ContainsKey(id))   // many players: no wall of popups, the session panel lists them
        {
            CoopNotify(asked ? $"{name} asks for edit access (File ▸ Co-op ▸ Session Panel)" : $"{name} joined (view only)", CoopPeerColor(id));
            RefreshCoopPanel();
            return;
        }
        if (_coopReqPanel == null || !GodotObject.IsInstanceValid(_coopReqPanel))
        {
            FloatSkip.Add("CoopRequests");
            _coopReqPanel = new PanelContainer { Name = "CoopRequests", MouseFilter = Control.MouseFilterEnum.Stop };
            _coopReqPanel.AddThemeStyleboxOverride("panel", CoopBox(new Color(0.08f, 0.1f, 0.14f, 0.94f), new Color(0.35f, 0.65f, 1f)));
            _coopReqBox = new VBoxContainer();
            _coopReqBox.AddThemeConstantOverride("separation", 8);
            _coopReqPanel.AddChild(_coopReqBox);
            _coopReqPanel.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
            _coopReqPanel.GrowVertical = Control.GrowDirection.Begin;
            _coopReqPanel.OffsetLeft = 16; _coopReqPanel.OffsetBottom = -56;
            _uiLayer.AddChild(_coopReqPanel);
        }
        CoopRequestRemove(id);
        if (asked) _coopAsked.Add(id);
        var row = new VBoxContainer { Name = $"Req{id}" };
        row.AddChild(new Label { Text = asked ? $"{name} asks for edit access." : $"{name} joined (view only)." });
        var btns = new HBoxContainer();
        Button B(string text, string tip, System.Action a) { var b = new Button { Text = text, TooltipText = tip }; b.Pressed += a; btns.AddChild(b); return b; }
        B("Allow editing", $"{name} can place, move and delete prefabs and edit terrain", () => CoopSetRole(id, CoopRole.Editor));
        B("Keep view-only", $"{name} can only look and chat", () => CoopSetRole(id, CoopRole.Viewer));
        B("Kick", $"Disconnect {name}", () => CoopKick(id));
        row.AddChild(btns);
        _coopReqBox.AddChild(row);
        _coopReqRows[id] = row;
        _coopReqPanel.Visible = true;
        _coopReqPanel.ResetSize();
        RefreshCoopPanel();
    }

    readonly HashSet<int> _coopAsked = new();   // host: players waiting for an answer to "Ask to edit"
    void CoopRequestRemove(int id)
    {
        _coopAsked.Remove(id);
        if (_coopReqRows.Remove(id, out var row) && GodotObject.IsInstanceValid(row)) { row.GetParent()?.RemoveChild(row); row.QueueFree(); }
        if (_coopReqPanel != null && GodotObject.IsInstanceValid(_coopReqPanel)) { _coopReqPanel.Visible = _coopReqRows.Count > 0; _coopReqPanel.ResetSize(); }
    }

    // ---------------------------------------------------------------- UI: Co-op panel (roles in the list, admin buttons)
    HBoxContainer _coopAdminRow; int _coopListSel = -1;

    // Called first in RefreshCoopPanel: session state → banner / popup.
    void CoopRolesRefresh()
    {
        if (!CoopActive)
        {
            _coopRoles.Clear(); _coopMyRole = CoopRole.Viewer;
            foreach (var id in _coopReqRows.Keys.ToList()) CoopRequestRemove(id);
        }
        if (_coopHost) _coopMyRole = CoopRole.Admin;
        else if (_coopClient && _coopPeerId > 0 && _coopRoles.ContainsKey(_coopPeerId)) _coopMyRole = _coopRoles[_coopPeerId];
        if (CoopViewOnly && _uiLayer != null) CoopEnsureBanner();
        if (_coopViewBanner != null && GodotObject.IsInstanceValid(_coopViewBanner)) _coopViewBanner.Visible = CoopViewOnly;
        // Edit-menu edit items are greyed out for viewers when the menu opens (Menus.cs MenuEntry.EditOp).
    }

    // Called last in RefreshCoopPanel, after the user list was rebuilt.
    void CoopRolesPanel()
    {
        if (_coopUserList == null) return;
        if (_coopAdminRow == null || !GodotObject.IsInstanceValid(_coopAdminRow))
        {
            _coopAdminRow = new HBoxContainer { Name = "CoopAdmin" };
            Button B(string text, string tip, System.Action<int> a)
            {
                var b = new Button { Text = text, TooltipText = tip, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                b.Pressed += () =>
                {
                    var sel = _coopListSelIds.Where(id => id > 0 && _coopNames.ContainsKey(id)).ToList();
                    if (sel.Count == 0) { CoopStatus("Select one or more players in the list first."); return; }
                    foreach (var id in sel) a(id);
                };
                _coopAdminRow.AddChild(b); return b;
            }
            B("Allow editing", "The selected players may change the map", id => CoopSetRole(id, CoopRole.Editor));
            B("View only", "The selected players can only look around and chat", id => CoopSetRole(id, CoopRole.Viewer));
            _coopDefRow = new HBoxContainer { Name = "CoopDefault" };
            _coopDefRow.AddChild(new Label { Text = "New players join" });
            _coopDefOpt = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Role of people who join with the normal password from now on" };
            _coopDefOpt.AddItem("view-only"); _coopDefOpt.AddItem("as editors");
            _coopDefOpt.ItemSelected += ix => { _coopDefaultRole = ix == 1 ? CoopRole.Editor : CoopRole.Viewer; CoopStatus($"New players now join {(ix == 1 ? "as editors" : "view-only")}."); };
            _coopDefRow.AddChild(_coopDefOpt);
            var parent = _coopUserList.GetParent();
            parent.AddChild(_coopAdminRow);
            parent.MoveChild(_coopAdminRow, _coopUserList.GetIndex() + 1);
            parent.AddChild(_coopDefRow);
            parent.MoveChild(_coopDefRow, _coopAdminRow.GetIndex() + 1);
            _coopPvpRow = CoopPvpBuildRow();   // CoopPvp.cs: PvP off / on, not viewers / on, everyone
            parent.AddChild(_coopPvpRow);
            parent.MoveChild(_coopPvpRow, _coopDefRow.GetIndex() + 1);
            _coopUserList.MultiSelected += (ix, on) => CoopListSelSync();
            _coopUserList.ItemSelected += ix => CoopListSelSync();
        }
        _coopAdminRow.Visible = _coopHost; _coopDefRow.Visible = _coopHost; _coopPvpRow.Visible = _coopHost;
        CoopPvpRowSync();
        if (_coopHost && _coopDefOpt.Selected != (_coopDefaultRole == CoopRole.Editor ? 1 : 0)) _coopDefOpt.Select(_coopDefaultRole == CoopRole.Editor ? 1 : 0);
        // host first, then editors, then viewers; each line: name (you) · ping · role · map download / loading state
        var ids = _coopNames.Keys.OrderBy(id => id == 0 ? 0 : CoopRoleOf(id) != CoopRole.Viewer ? 1 : 2).ThenBy(id => _coopNames[id], System.StringComparer.OrdinalIgnoreCase).ToList();
        _coopUserList.Clear();
        foreach (var id in ids)
        {
            var role = CoopRoleOf(id);
            string mark = id == 0 ? "★ " : role == CoopRole.Admin ? "♦ " : role == CoopRole.Editor ? "✎ " : "• ";
            int ix = _coopUserList.AddItem(mark + _coopNames[id] + (id == _coopPeerId ? "  (you)" : "") + CoopPingSuffix(id) + "  — " + CoopRoleName(role) + CoopJoinState(id));
            _coopUserList.SetItemMetadata(ix, id);
            _coopUserList.SetItemTooltip(ix, id == 0 ? "Host: saves the map and decides who may edit" : role == CoopRole.Editor ? "Editor: may change the map" : "Viewer: looks around, sees every change live, can chat");
            if (role == CoopRole.Viewer && id != 0) _coopUserList.SetItemCustomFgColor(ix, new Color(0.78f, 0.8f, 0.84f));
            if (_coopListSelIds.Contains(id)) _coopUserList.Select(ix, false);
        }
        _coopListSelIds.RemoveWhere(id => !_coopNames.ContainsKey(id));
        int ed = ids.Count(id => id != 0 && CoopRoleOf(id) == CoopRole.Editor), vw = ids.Count(id => id != 0 && CoopRoleOf(id) == CoopRole.Viewer);
        if (_coopListHead != null) _coopListHead.Text = CoopActive ? $"Players in this session: {ids.Count}  (host, {ed} editor{(ed == 1 ? "" : "s")}, {vw} viewer{(vw == 1 ? "" : "s")})" : "Players in this session:";
    }

    HBoxContainer _coopDefRow, _coopPvpRow; OptionButton _coopDefOpt; Label _coopListHead;
    readonly HashSet<int> _coopListSelIds = new();
    void CoopListSelSync()
    {
        _coopListSelIds.Clear();
        foreach (int ix in _coopUserList.GetSelectedItems()) _coopListSelIds.Add(_coopUserList.GetItemMetadata(ix).AsInt32());
        _coopListSel = _coopListSelIds.Count > 0 ? _coopListSelIds.First() : -1;
    }

    // ---------------------------------------------------------------- viewers: menus and committed edits
    // Menu items that change the shared map are greyed out for viewers (and refused if clicked anyway): every Tools entry
    // except looking / measuring ones, the Import submenu, Verify Map, Hide / Lock (synced state), Transform Selection and
    // Prefab Groups. Called once on the menu spec (Menus.cs BuildMenuBar).
    static readonly HashSet<string> CoopViewerToolsOk = new()
    {
        "Select / Move", "Play Mode (walk the map)", "Prefab Terrain Ghost", "Find Buried / Floating Prefabs…", "Prefabs Near Camera…",
        "Entities Overview (NPC / vehicle / IO)…", "Server Plugin…", "Map Statistics…", "Go To Coordinate…",
        "Cargo Ship Test…", "CH47 Assault (nearest oil rig)…", "CH47 Clearance Check (nearest oil rig)…", "Oil Rig Locked Crates",
        "Compare Bundles (main vs staging)…", "Prefab ID History…",
    };
    List<(string title, List<MenuEntry> items)> CoopMarkViewerMenus(List<(string title, List<MenuEntry> items)> spec)
    {
        void All(IEnumerable<MenuEntry> l, System.Func<MenuEntry, bool> block)
        {
            foreach (var e in l)
            {
                if (e.IsSep) continue;
                if (e.Sub != null) { All(e.Sub, block); continue; }
                if (block(e)) e.EditOp = true;
            }
        }
        foreach (var (title, items) in spec)
        {
            if (title == "Tools") All(items, e => !CoopViewerToolsOk.Contains(e.Label));
            else if (title == "File")
            {
                foreach (var e in items) { if (e.Label == "Import" && e.Sub != null) All(e.Sub, _ => true); else if (e.Label == "Verify Map (save + reload check)") e.EditOp = true; }
            }
            else if (title == "Edit")
            {
                foreach (var e in items)
                    if (e.Label == "Hide / Lock" && e.Sub != null) All(e.Sub, _ => true);
                    else if (e.Sub != null) All(e.Sub, x => x.Label is "Transform Selection…" or "Prefab Groups…");
            }
        }
        return spec;
    }

    // Menus.cs: a greyed-out item clicked anyway (or a role change while the menu was open).
    bool CoopMenuRefused(MenuEntry e)
    {
        if (!e.EditOp || !CoopViewOnly) return false;
        CoopViewOnlyFlash($"{e.Label.TrimEnd('…')} changes the map: you are view-only.");
        return true;
    }

    // Main.cs Push: an edit a viewer committed through any window or tool is undone at once (the host would refuse it
    // anyway). Camera paths of Cinematic Mode are this editor's own and stay.
    bool CoopViewOnlyPush(IUndoable op)
    {
        if (!CoopViewOnly || op is CinOp) return false;
        try { WaterBatch(op.DoUndo); } catch (System.Exception ex) { GD.PrintErr($"[coop] undo of a viewer edit failed: {ex.Message}"); }
        _coopViewerUndone++;
        CoopViewOnlyFlash($"Not applied: \"{op.Label}\" changes the map and you are view-only.");
        return true;
    }
    int _coopViewerUndone;

}
