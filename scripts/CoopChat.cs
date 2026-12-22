using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Co-op private messages (coopadmin13). A message goes to the host, which passes it to the one recipient only (other
// players never get it; the host's own window doesn't show it unless the host is the sender or recipient). Same limits as
// the public chat: 500 characters, a few messages per 10 s per player (GCRA, one per 2 s, bursts of 5). Threads (one tab
// per player) last for the session, unread counts on the tabs, the Session window's Message button and a notice.
public partial class Main
{
    sealed class DmLine { public int From; public string Text = ""; public bool Sys; public string At = ""; }
    readonly Dictionary<int, List<DmLine>> _dmThreads = new();
    readonly Dictionary<int, int> _dmUnread = new();
    readonly Dictionary<int, (double at, int burst)> _dmRate = new();   // host: per sender
    readonly Dictionary<int, string> _dmNames = new();   // names of players who left, so their thread keeps a title
    int _dmRelayed, _dmLimited;

    void CoopDmAdd(int thread, DmLine l)
    {
        if (!_dmThreads.TryGetValue(thread, out var t)) _dmThreads[thread] = t = new List<DmLine>();
        l.At = System.DateTime.Now.ToString("HH:mm");
        t.Add(l); if (t.Count > 300) t.RemoveAt(0);
        if (_coopNames.TryGetValue(thread, out var n)) _dmNames[thread] = n;
    }

    void CoopSendDm(int to, string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || !CoopActive || !_coopReady || to == _coopPeerId || to < 0) return;
        if (text.Length > 500) text = text[..500];
        if (!_coopNames.ContainsKey(to)) { CoopDmAdd(to, new DmLine { Sys = true, Text = "Not delivered: that player is not in the session." }); CoopDmPanelRefresh(); return; }
        if (_coopHost)
        {
            var p = _coopPeers.FirstOrDefault(q => q.Authed && !q.Closing && q.Id == to);
            if (p != null) CoopSend(p, CoopMsg.Dm, Bytes(w => { w.Write(0); w.Write(to); w.Write(text); }));
        }
        else CoopSend(_coopLink, CoopMsg.Dm, Bytes(w => { w.Write(to); w.Write(text); }));
        CoopDmAdd(to, new DmLine { From = _coopPeerId, Text = text });
        GD.Print($"[coop] dm to {CoopNameOf(to)}: {text}");
        CoopDmPanelRefresh();
    }

    bool CoopDmAllowed(CoopPeer p)
    {
        double now = CoopNow;
        var (at, burst) = _dmRate.GetValueOrDefault(p.Id);
        double tat = System.Math.Max(at, now) + 2.0;
        if (tat - now > 10.0) { _dmRate[p.Id] = (at, burst + 1); return false; }
        _dmRate[p.Id] = (tat, burst);
        return true;
    }

    // Host: [to][text] from a player → only the recipient gets [from][to][text].
    void CoopHostDm(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int to = r.ReadInt32(); string text = r.ReadString();
        if (text.Length > 500) text = text[..500];
        text = text.Trim();
        if (text.Length == 0 || to == p.Id) return;
        void Back(string why) => CoopSend(p, CoopMsg.Dm, Bytes(w => { w.Write(-1); w.Write(to); w.Write(why); }));
        if (!CoopDmAllowed(p)) { _dmLimited++; Back("Not sent: message limit (a few messages per 10 seconds)."); return; }
        if (to == 0) { CoopDmIn(p.Id, text); _dmRelayed++; return; }
        var q = _coopPeers.FirstOrDefault(x => x.Authed && !x.Closing && x.Id == to);
        if (q == null) { Back("Not delivered: that player is not in the session."); return; }
        CoopSend(q, CoopMsg.Dm, Bytes(w => { w.Write(p.Id); w.Write(to); w.Write(text); }));
        _dmRelayed++;
    }

    void CoopClientDm(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int from = r.ReadInt32(), to = r.ReadInt32(); string text = r.ReadString();
        if (from == -1) { CoopDmAdd(to, new DmLine { Sys = true, Text = text }); CoopDmPanelRefresh(); return; }
        if (to != _coopPeerId) return;
        CoopDmIn(from, text);
    }

    void CoopDmIn(int from, string text)
    {
        CoopDmAdd(from, new DmLine { From = from, Text = text });
        GD.Print($"[coop] dm from {CoopNameOf(from)}: {text}");
        bool reading = _dmPanel != null && GodotObject.IsInstanceValid(_dmPanel) && _dmPanel.Visible && _dmCurrent == from;
        if (!reading)
        {
            _dmUnread[from] = _dmUnread.GetValueOrDefault(from) + 1;
            CoopNotify($"Private message from {CoopNameOf(from)}: {(text.Length > 80 ? text[..80] + "…" : text)}  (File ▸ Co-op ▸ Private Messages)", CoopPeerColor(from));
        }
        CoopDmPanelRefresh();
        CoopAdminRowsRefresh();
    }

    string CoopDmDebugLog() => string.Join(" | ", _dmThreads.Select(kv => $"{kv.Key}({_dmUnread.GetValueOrDefault(kv.Key)} unread): " + string.Join(";", kv.Value.Select(l => (l.Sys ? "!" : l.From + ">") + l.Text)))) + $" relayed={_dmRelayed} limited={_dmLimited}";

    // ---------------------------------------------------------------- window: one tab per conversation
    PanelContainer _dmPanel; TabContainer _dmTabs; OptionButton _dmTo; int _dmCurrent = -1; bool _dmBuilding;
    readonly Dictionary<int, (RichTextLabel log, LineEdit edit, int shown)> _dmViews = new();

    void CoopDmShow(int with)
    {
        if (!CoopActive) { CoopStatus("Private messages need a co-op session."); if (_status != null) _status.Text = "Private messages need a co-op session."; return; }
        if (_dmPanel == null || !GodotObject.IsInstanceValid(_dmPanel)) CoopDmBuild();
        _dmPanel.Visible = true;
        if (with >= 0 && with != _coopPeerId && _coopNames.ContainsKey(with) && !_dmThreads.ContainsKey(with)) _dmThreads[with] = new List<DmLine>();
        if (with >= 0) _dmCurrent = with;
        CoopDmPanelRefresh();
    }

    void CoopDmBuild()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _dmPanel = new PanelContainer { Name = "CoopDmPanel", Position = new Vector2(vs.X * 0.5f + 210, 90), Size = new Vector2(420, 460) };
        var box = new VBoxContainer();
        box.AddChild(new Label
        {
            Text = "Private: only you and the other player see these messages.\nThe host's computer relays them (like all co-op traffic).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(400, 0), Modulate = new Color(0.82f, 0.85f, 0.9f),
        });
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "New conversation with" });
        _dmTo = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _dmTo.ItemSelected += ix => { if (_dmBuilding) return; int id = _dmTo.GetItemId((int)ix); if (id >= 0) CoopDmShow(id); };
        row.AddChild(_dmTo);
        box.AddChild(row);
        _dmTabs = new TabContainer { CustomMinimumSize = new Vector2(400, 330), SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        _dmTabs.TabChanged += ix => { if (_dmBuilding) return; var c = _dmTabs.GetTabControl((int)ix); if (c != null && c.HasMeta("peer")) { _dmCurrent = c.GetMeta("peer").AsInt32(); _dmUnread.Remove(_dmCurrent); CoopDmPanelRefresh(); CoopAdminRowsRefresh(); } };
        box.AddChild(_dmTabs);
        _dmPanel.AddChild(box);
        _uiLayer.AddChild(_dmPanel);
        MakeFloating(_dmPanel, "Private Messages", 420, 460);
        _dmPanel.VisibilityChanged += () => { if (_dmPanel.Visible) CoopDmPanelRefresh(); };
    }

    void CoopDmPanelRefresh()
    {
        if (_dmPanel == null || !GodotObject.IsInstanceValid(_dmPanel) || !_dmPanel.Visible) return;
        _dmBuilding = true;
        try
        {
            _dmTo.Clear(); _dmTo.AddItem("(pick a player)", -1);
            foreach (var kv in _coopNames.Where(kv => kv.Key != _coopPeerId).OrderBy(kv => kv.Value, System.StringComparer.OrdinalIgnoreCase)) _dmTo.AddItem(kv.Value, kv.Key);
            _dmTo.Select(0);
            foreach (var id in _dmViews.Keys.Where(k => !_dmThreads.ContainsKey(k)).ToList()) { var v = _dmViews[id]; v.log.GetParent()?.QueueFree(); _dmViews.Remove(id); }
            foreach (var (id, lines) in _dmThreads)
            {
                if (!_dmViews.TryGetValue(id, out var v))
                {
                    var page = new VBoxContainer();
                    page.SetMeta("peer", id);
                    var log = new RichTextLabel { BbcodeEnabled = true, ScrollFollowing = true, SelectionEnabled = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(390, 240) };
                    var edit = new LineEdit { PlaceholderText = "Private message… (Enter)", MaxLength = 500 };
                    int pid = id;
                    edit.TextSubmitted += t => { CoopSendDm(pid, t); edit.Text = ""; };
                    page.AddChild(log); page.AddChild(edit);
                    _dmTabs.AddChild(page);
                    v = (log, edit, 0);
                }
                for (int i = v.shown; i < lines.Count; i++)
                {
                    var l = lines[i];
                    if (l.Sys) v.log.AppendText($"[color=#ffb060]{EscapeBB(l.Text)}[/color]\n");
                    else
                    {
                        string who = l.From == _coopPeerId ? "You" : CoopDmName(l.From);
                        v.log.AppendText($"[color=#8a93a3]{l.At}[/color] [color=#{CoopPeerColor(l.From).Lightened(0.2f).ToHtml(false)}]{EscapeBB(who)}:[/color] {EscapeBB(l.Text)}\n");
                    }
                }
                v.shown = lines.Count;
                _dmViews[id] = v;
                int ix = v.log.GetParent<Control>().GetIndex();
                int un = _dmUnread.GetValueOrDefault(id);
                _dmTabs.SetTabTitle(ix, CoopDmName(id) + (un > 0 ? $" ({un})" : "") + (_coopNames.ContainsKey(id) ? "" : " (left)"));
                v.edit.Editable = _coopNames.ContainsKey(id) && CoopActive;
            }
            if (_dmCurrent >= 0 && _dmViews.TryGetValue(_dmCurrent, out var cur))
            {
                int ix = cur.log.GetParent<Control>().GetIndex();
                if (_dmTabs.CurrentTab != ix) _dmTabs.CurrentTab = ix;
                _dmUnread.Remove(_dmCurrent);
                int un = 0; _dmTabs.SetTabTitle(ix, CoopDmName(_dmCurrent) + (un > 0 ? $" ({un})" : "") + (_coopNames.ContainsKey(_dmCurrent) ? "" : " (left)"));
            }
        }
        finally { _dmBuilding = false; }
    }

    string CoopDmName(int id) => _coopNames.TryGetValue(id, out var n) ? n : _dmNames.TryGetValue(id, out var o) ? o : $"player {id}";

    double _dmTickAt;
    void CoopDmTick()
    {
        double now = CoopNow;
        if (now < _dmTickAt) return;
        _dmTickAt = now + 1.0;
        if (_dmPanel != null && GodotObject.IsInstanceValid(_dmPanel) && _dmPanel.Visible) CoopDmPanelRefresh();   // players joining / leaving
    }

    // ---------------------------------------------------------------- load-test bots: what a bot received (verifier)
    readonly Dictionary<CoopBot, List<string>> _botDms = new();
    // CoopBots.cs CoopBotHandle hook.
    void CoopAdminBotMsg(CoopBot b, CoopMsg t, byte[] pl)
    {
        if (t != CoopMsg.Dm) return;
        using var r = new BinaryReader(new MemoryStream(pl));
        int from = r.ReadInt32(), to = r.ReadInt32(); string text = r.ReadString();
        if (!_botDms.TryGetValue(b, out var l)) _botDms[b] = l = new List<string>();
        l.Add($"{from}>{to}:{text}");
    }
}
