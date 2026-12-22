using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Co-op loading bar for big incoming changes.
//   • Incoming edits (host: from a joined editor; joined editor: relayed by the host) go through one ordered queue. A small edit
//     with nothing queued applies at once as before; a big one (≥ 64 KB) is decoded on a worker thread (prefab records,
//     terrain tiles inflated) and applied on the main thread a few milliseconds per frame, so the editor keeps drawing and
//     flying. Everything that arrives meanwhile waits behind it in order.
//   • While the queue runs: our own edits are not scanned / sent (they go after, still protected as unsent changes), the host's
//     hash check and snapshots for joiners wait, the terrain is rebuilt once at the end instead of every frame.
//   • A bar at the top shows who / what: receiving a big message (MB), applying it (prefabs n / N, terrain, paths …), and
//     sending our own big changes (MB) — host → joiners and joiner → host alike.
public partial class Main
{
    const int CoopInQueueMin = 64 * 1024, CoopInPrefabMin = 4 * 1024;
    sealed class CoopInJob
    {
        public CoopMsg T; public byte[] Body; public int Origin; public string Who, What = "";
        public Task<object> Decode; public object Data; public int Next, Count, Frames, New; public long W; public double At;
    }
    readonly Queue<CoopInJob> _coopInQ = new();
    int _coopInHold; long _coopInTotal, _coopInDone, _coopInWTotal, _coopInWDone; double _coopInStart; string _coopInWho = "";   // W: progress weight (bytes + 16 KB per new prefab: model loads are the slow part)
    int _coopInJobs, _coopInBig; double _coopInMaxMs, _coopInLastMs; long _coopTxTotal; double _coopLoadShownAt;
    bool _coopInOff;   // verifier: old behaviour (everything applied on arrival) for comparison
    bool CoopInBusy => _coopInQ.Count > 0 || _coopInHold > 0;

    void CoopInReset() { _coopInQ.Clear(); _coopInHold = 0; _coopInTotal = _coopInDone = _coopInWTotal = _coopInWDone = 0; }

    string CoopLoadWho(int id) => id == _coopPeerId && id != 0 ? _coopName : _coopNames.TryGetValue(id, out var n) ? n : id == 0 ? "the host" : $"player {id}";

    void CoopInEnqueue(CoopMsg t, byte[] body, int origin)
    {
        bool idle = _coopInQ.Count == 0 && _coopInHold == 0;
        if (_coopInOff || (idle && body.Length < (t == CoopMsg.Prefabs ? CoopInPrefabMin : CoopInQueueMin))) { CoopApply(t, body); return; }
        var j = new CoopInJob { T = t, Body = body, Origin = origin, Who = CoopLoadWho(origin), At = CoopNow };
        if (t == CoopMsg.Prefabs && body.Length < CoopInQueueMin)
        {
            // a few KB: decode here; moves (a remote drag of many prefabs) apply at once, ≥ 10 new prefabs (models to load) queue with the bar
            var d = CoopDecodePrefabs(body);
            j.Data = d; j.Count = d.up.Count; j.New = d.up.Count(u => !_coopById.ContainsKey(u.id));
            if (idle && j.New < 10) { CoopApplyPrefabsRange(d.full, d.up, d.rm, 0, long.MaxValue); return; }
        }
        else if (body.Length >= CoopInQueueMin)
        {
            if (t == CoopMsg.Prefabs) j.Decode = Task.Run(() => (object)CoopDecodePrefabs(body));
            else if (t == CoopMsg.Terrain) j.Decode = Task.Run(() => (object)CoopInflateTerrain(body));
            _coopInBig++;
        }
        if (_coopInQ.Count == 0 && _coopInHold == 0) { _coopInTotal = _coopInDone = _coopInWTotal = _coopInWDone = 0; _coopInStart = CoopNow; }
        j.W = body.Length + j.New * 16384L; _coopInTotal += body.Length; _coopInWTotal += j.W; _coopInWho = j.Who;
        _coopInQ.Enqueue(j);
    }

    // Worker: the terrain message header + its tiles inflated (what CoopApplyTerrain would inflate on the main thread).
    static (string key, byte[] tiles) CoopInflateTerrain(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        string key = r.ReadString(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); byte mode = r.ReadByte();
        if (mode != 1) r.ReadInt32();
        int zl = r.ReadInt32();
        return (key, Inflate(r.ReadBytes(zl)));
    }

    // Per frame (CoopTick): apply queued edits within ~8 ms, then the loading bar.
    void CoopLoadTick(double now)
    {
        now = CoopNow;
        ulong us = Time.GetTicksUsec(); if (_coopLoadingBarLastUs > 0) _coopLoadingBarMaxFrame = System.Math.Max(_coopLoadingBarMaxFrame, (us - _coopLoadingBarLastUs) / 1000.0); _coopLoadingBarLastUs = us;
        if (_coopInQ.Count == 0 && _coopInHold > 0) _coopInHold--;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), deadline = t0 + System.Diagnostics.Stopwatch.Frequency / 125;
        while (_coopInQ.Count > 0 && !_coopLoading && !CoopMapLoading)
        {
            var j = _coopInQ.Peek();
            if (j.T == CoopMsg.Prefabs && j.New >= 10 && j.Frames++ < 2) break;   // the bar is drawn before the first model load
            if (j.Decode != null) { if (!j.Decode.IsCompleted) break; try { j.Data = j.Decode.Result; } catch (System.Exception ex) { GD.PrintErr($"[coop] decode {j.T}: {ex.Message}"); j.Data = null; j.T = 0; } j.Decode = null; }
            bool done = true; long s0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                switch (j.T)
                {
                    case CoopMsg.Prefabs when j.Data is System.ValueTuple<bool, List<(string id, CoopPrefRec r)>, List<string>> pd:
                        var (full, up, rm) = pd;
                        if (j.Count == 0 && up.Count > 0 && j.New == 0) { j.New = up.Count(u => !_coopById.ContainsKey(u.id)); j.W += j.New * 16384L; _coopInWTotal += j.New * 16384L; }   // worker-decoded
                        j.Count = up.Count; j.What = $"prefabs {j.Next:N0} / {up.Count:N0}";
                        j.Next = CoopApplyPrefabsRange(full, up, rm, j.Next, deadline);
                        done = j.Next >= up.Count;
                        break;
                    case CoopMsg.Terrain when j.Data is System.ValueTuple<string, byte[]> td:
                        var (key, tiles) = td;
                        j.What = "terrain (" + CoopLayerLabel(key) + ")";
                        CoopApplyTerrain(j.Body, tiles);
                        break;
                    case 0: break;   // failed decode
                    default: CoopApply(j.T, j.Body); break;
                }
            }
            catch (System.Exception ex) { GD.PrintErr($"[coop] queued {j.T} failed: {ex.Message}"); done = true; }
            double sms = (System.Diagnostics.Stopwatch.GetTimestamp() - s0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (sms > 250) GD.Print($"[coop] slow queued step: {j.T} {j.What} {sms:F0} ms");
            if (done)
            {
                _coopInQ.Dequeue(); _coopInDone += j.Body.Length; _coopInWDone += j.W; _coopInJobs++;
                if (_coopInQ.Count == 0)
                {
                    double secs = now - _coopInStart;
                    if (_coopInTotal >= CoopInQueueMin) GD.Print($"[coop] applied {_coopInTotal / 1048576.0:F1} MB of changes from {_coopInWho} in {secs:F1} s");
                    if (_coopHi1 >= 0 || _coopTx1 > _coopTx0 || _coopTopoDirty) _coopInHold = 2;   // bar says "rebuilding the terrain" for a frame, then one rebuild
                }
            }
            if (System.Diagnostics.Stopwatch.GetTimestamp() > deadline) break;
        }
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _coopInLastMs = ms; if (_coopInQ.Count > 0) _coopInMaxMs = System.Math.Max(_coopInMaxMs, ms);
        CoopLoadUi(now);
    }

    void CoopFlushRefreshTimed()
    {
        long s0 = System.Diagnostics.Stopwatch.GetTimestamp();
        CoopFlushRefresh();
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - s0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (ms > 250) GD.Print($"[coop] terrain refresh after received changes: {ms:F0} ms");
    }

    static string CoopLayerLabel(string key) => key switch { "height" => "height", "splat" => "ground textures", "biome" => "biomes", "alpha" => "alpha", "topo" => "topology", "water" => "water", _ => key.StartsWith("c:") ? "custom topology " + key[2..] : key };
    static string CoopKindLabel(CoopMsg t) => t switch { CoopMsg.Prefabs => "prefabs", CoopMsg.Terrain => "terrain", CoopMsg.Paths => "paths", CoopMsg.Entity => "entity data", CoopMsg.CustomTopo => "custom topology", _ => "changes" };

    // ---------------------------------------------------------------- loading bar
    CanvasLayer _coopLoadLayer; PanelContainer _coopLoadPanel; Label _coopLoadTitle, _coopLoadText; ProgressBar _coopLoadBar;

    void CoopLoadEnsureUi()
    {
        if (_coopLoadLayer != null) return;
        _coopLoadLayer = new CanvasLayer { Name = "CoopLoad", Layer = 15 };
        AddChild(_coopLoadLayer);
        var root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.SetAnchorsPreset(Control.LayoutPreset.TopWide);
        _coopLoadLayer.AddChild(root);
        _coopLoadPanel = new PanelContainer { Name = "CoopLoadPanel", MouseFilter = Control.MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(480, 0), Visible = false };
        _coopLoadPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.125f, 0.15f, 0.94f), BorderColor = new Color(0.35f, 0.42f, 0.52f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 8, ContentMarginBottom = 10,
        });
        root.AddChild(_coopLoadPanel);
        var vb = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vb.AddThemeConstantOverride("separation", 5);
        _coopLoadPanel.AddChild(vb);
        _coopLoadTitle = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(452, 0) };
        _coopLoadTitle.AddThemeFontSizeOverride("font_size", 15);
        vb.AddChild(_coopLoadTitle);
        _coopLoadBar = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(452, 16), MouseFilter = Control.MouseFilterEnum.Ignore };
        _coopLoadBar.AddThemeStyleboxOverride("fill", new StyleBoxFlat { BgColor = new Color(0.86f, 0.42f, 0.18f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        _coopLoadBar.AddThemeStyleboxOverride("background", new StyleBoxFlat { BgColor = new Color(0.06f, 0.07f, 0.09f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        vb.AddChild(_coopLoadBar);
        _coopLoadText = new Label { ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(452, 0), Modulate = new Color(1, 1, 1, 0.78f) };
        vb.AddChild(_coopLoadText);
    }

    // (title, text, fraction < 0 = unknown) of what is going on, or null.
    (string title, string text, float frac)? CoopLoadState(double now)
    {
        // 1. applying received changes
        if (CoopInBusy && (_coopInTotal >= 512 * 1024 || now - _coopInStart > 0.3 || _coopInQ.Any(q => q.T == CoopMsg.Prefabs && (q.New >= 10 || q.Body.Length >= CoopInQueueMin))))
        {
            if (_coopInQ.Count == 0) return ($"Loading {_coopInWho}'s changes", "Rebuilding the terrain…", 1f);
            var j = _coopInQ.Peek();
            float jf = j.T == CoopMsg.Prefabs && j.Count > 0 ? j.Next / (float)j.Count : 0f;
            float f = _coopInWTotal > 0 ? (float)((_coopInWDone + jf * j.W) / (double)_coopInWTotal) : -1f;
            string what = j.Decode != null && !j.Decode.IsCompleted ? $"decoding {CoopKindLabel(j.T)} ({j.Body.Length / 1048576.0:F1} MB)…" : j.What.Length > 0 ? j.What : CoopKindLabel(j.T);
            return ($"Loading {j.Who}'s changes", $"{what} · {_coopInQ.Count} part(s) left · {now - _coopInStart:F0} s · you can keep looking around", f);
        }
        // 2. a big message still arriving
        foreach (var p in _coopClient ? (_coopLink != null ? new[] { _coopLink } : System.Array.Empty<CoopPeer>()) : _coopPeers.ToArray())
        {
            if (p.InLen < 5 || !p.Authed) continue;
            int len = System.BitConverter.ToInt32(p.In, 0);
            if (len < 512 * 1024 || len + 4 <= p.InLen) continue;
            var t = (CoopMsg)p.In[4];
            float f = (p.InLen - 4) / (float)len;
            string mb = $"{(p.InLen - 4) / 1048576.0:F1} / {len / 1048576.0:F1} MB";
            if (t == CoopMsg.Snapshot) return (_coopSnapIds == null ? "Downloading the map" : "Downloading the map again from the host", mb, f);
            if (t == CoopMsg.MapUpload) return ($"Receiving {p.Name}'s map", mb, f);
            int origin = _coopClient && p.InLen >= 9 ? System.BitConverter.ToInt32(p.In, 5) : p.Id;
            return ($"Receiving {CoopLoadWho(origin)}'s changes", $"{CoopKindLabel(t)} · {mb}", f);
        }
        // 3. our own big changes going out
        long outB = 0; int peers = 0; bool map = false;
        foreach (var p in _coopClient ? (_coopLink != null ? new[] { _coopLink } : System.Array.Empty<CoopPeer>()) : _coopPeers.ToArray())
        {
            if (p.Closing || !p.Authed) continue;
            long b = -p.OutOff; foreach (var f in p.Out) b += f.Length;
            if (b > 0) { peers++; outB = System.Math.Max(outB, b); var h = p.Out.Peek(); map |= h.Length > 4 && (h[4] == (byte)CoopMsg.Snapshot || h[4] == (byte)CoopMsg.MapUpload); }
        }
        if (outB <= 0) { _coopTxTotal = 0; return null; }
        if (outB > _coopTxTotal) _coopTxTotal = outB;
        if (_coopTxTotal < 1024 * 1024) return null;
        string tt = map ? (_coopClient ? "Sending your map to the host" : $"Sending the map to {peers} player(s)") : _coopClient ? "Sending your changes to the host" : $"Sending changes to {peers} player(s)";
        return (tt, $"{(_coopTxTotal - outB) / 1048576.0:F1} / {_coopTxTotal / 1048576.0:F1} MB", (_coopTxTotal - outB) / (float)_coopTxTotal);
    }

    void CoopLoadUi(double now)
    {
        var st = CoopActive ? CoopLoadState(now) : null;
        if (st == null)
        {
            if (_coopLoadPanel != null && _coopLoadPanel.Visible && now - _coopLoadShownAt > 0.25) _coopLoadPanel.Visible = false;   // no flicker between parts
            return;
        }
        CoopLoadEnsureUi();
        var (title, text, frac) = st.Value;
        _coopLoadShownAt = now;
        _coopLoadTitle.Text = "Co-op: " + title;
        _coopLoadText.Text = text;
        _coopLoadBar.Indeterminate = frac < 0f;
        _coopLoadBar.ShowPercentage = frac >= 0f;
        if (frac >= 0f) _coopLoadBar.Value = Mathf.Clamp(frac, 0f, 1f) * 100.0;
        if (!_coopLoadPanel.Visible) { _coopLoadPanel.Visible = true; _coopLoadPanel.ResetSize(); }
        var vs = GetViewport().GetVisibleRect().Size;
        _coopLoadPanel.Position = new Vector2(Mathf.Round((vs.X - _coopLoadPanel.Size.X) * 0.5f), 64);
    }

    double _coopLoadingBarMaxFrame; ulong _coopLoadingBarLastUs;
}
