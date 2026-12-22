using Godot;
using System;
using System.IO;
using System.Linq;

namespace RustBuild;

// coop48: a joined editor that closed while loading the host's map.
//  • Memory: a big frame (the map snapshot, a joined editor's upload) was held up to four times while it arrived: the read
//    buffer grew by doubling (up to 2 × the map), the frame was copied out of it, then the map bytes were copied again
//    before being written to disk; the read buffer then stayed that big for the whole session. Now a frame ≥ 4 MB is read
//    straight into its own array (one copy), the map is written to disk from it, the read buffer shrinks back, and the
//    host builds its snapshot frame in one buffer read straight from the saved file.
//  • A received map that cannot be written or opened ended nowhere (the joined editor sat on the start screen still
//    "joining"); now the session ends with a message saying why. Join failures before the map is in show a dialog.
//  • An error in background work after the start showed "RustBuild hit an unhandled error" whose only button quit the
//    editor; now it is a message and the editor keeps running.
//  • The host sees why a player left (their reason, or "while downloading / loading the map: their editor closed or the
//    connection dropped") and each joined editor's memory and graphics engine (Sys48, older editors ignore it).
public partial class Main
{
    const int CoopBigMin = 4 << 20;
    int _coopJoinMemoryBigFrames, _coopJoinMemorySnapFails, _coopJoinMemoryLoadFails, _coopJoinMemoryTaskErrors; long _coopJoinMemoryBigMax, _coopJoinMemoryInMax; string _coopJoinMemoryLastFail = "";
    bool _coopJoinMemoryCorruptNext;

    // ---------------------------------------------------------------- big frames (CoopPump hooks)
    // Incomplete frame of ≥ 4 MB at pos: its bytes so far go into its own array; the read buffer is consumed.
    bool CoopBigStart(CoopPeer p, int len, ref int pos)
    {
        if (len < CoopBigMin || p.Big != null || p.InLen - pos < 5) return false;
        p.Big = new byte[len - 1];
        p.BigT = (CoopMsg)p.In[pos + 4];
        int have = p.InLen - pos - 5;
        System.Buffer.BlockCopy(p.In, pos + 5, p.Big, 0, have);
        p.BigOff = have;
        pos = p.InLen;
        _coopJoinMemoryBigFrames++; _coopJoinMemoryBigMax = Math.Max(_coopJoinMemoryBigMax, len);
        return true;
    }

    // Bytes read while a big frame is open: true = all of them went into it; false = data is what follows it.
    bool CoopBigFeed(CoopPeer p, ref byte[] data)
    {
        int need = p.Big.Length - p.BigOff, n = Math.Min(need, data.Length);
        System.Buffer.BlockCopy(data, 0, p.Big, p.BigOff, n);
        p.BigOff += n; p.BytesIn += n;
        if (p == _coopLink) _coopRecvTotal += n;
        if (n == data.Length) return true;
        data = data.AsSpan(n).ToArray();
        return false;
    }

    // The big frame is complete: handled like any other. false = the session ended in it.
    bool CoopBigDispatch(CoopPeer p, System.Action<CoopPeer, CoopMsg, byte[]> handle)
    {
        var pl = p.Big; var t = p.BigT;
        p.Big = null; p.BigOff = 0;
        if (_coopTrace) CoopTraceMsg(p, true, (byte)t, pl.Length + 1);
        try { handle(p, t, pl); } catch (Exception ex) { GD.PrintErr($"[coop] {t} failed: {ex.Message}"); }
        pl = null;
        GC.Collect(2, GCCollectionMode.Optimized, false);   // the message is on disk now: its memory back before the map load needs it
        return CoopActive && p.Tcp != null;
    }

    void CoopInShrink(CoopPeer p)
    {
        if (p.In.Length > _coopJoinMemoryInMax) _coopJoinMemoryInMax = p.In.Length;
        if (p.In.Length > (1 << 22) && p.InLen < (1 << 20)) { var a = new byte[Math.Max(64 * 1024, p.InLen * 2)]; System.Buffer.BlockCopy(p.In, 0, a, 0, p.InLen); p.In = a; }
    }

    // Host: the snapshot frame in one buffer, the map read straight from the saved file into it.
    static byte[] CoopSnapFrame(string name, byte[] ids, string mapFile, long mapLen, byte[] items)
    {
        if (mapLen > int.MaxValue - (1 << 24)) throw new IOException("the map is too big to send");
        byte[] head; using (var ms = new MemoryStream()) { using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) { w.Write(name); w.Write(ids.Length); w.Write(ids); w.Write((int)mapLen); } head = ms.ToArray(); }
        long payload = head.Length + mapLen + 4 + items.Length;
        var f = new byte[5 + payload];
        System.BitConverter.TryWriteBytes(new System.Span<byte>(f, 0, 4), (int)payload + 1);
        f[4] = (byte)CoopMsg.Snapshot;
        int at = 5;
        System.Buffer.BlockCopy(head, 0, f, at, head.Length); at += head.Length;
        using (var fs = File.OpenRead(mapFile)) { int got, left = (int)mapLen; while (left > 0 && (got = fs.Read(f, at, left)) > 0) { at += got; left -= got; } if (left != 0) throw new IOException("the saved map changed while it was read"); }
        System.BitConverter.TryWriteBytes(new System.Span<byte>(f, at, 4), items.Length); at += 4;
        System.Buffer.BlockCopy(items, 0, f, at, items.Length);
        return f;
    }

    // ---------------------------------------------------------------- joined editor: the received map
    void CoopWriteSnapMap(string path, byte[] pl, int at, int len)
    {
        if (_coopJoinMemoryCorruptNext) { _coopJoinMemoryCorruptNext = false; Array.Clear(pl, at, Math.Min(len, 4096)); GD.Print("[coopmemory] test: the received map was damaged on purpose"); }
        using var fs = new FileStream(path, FileMode.Create, System.IO.FileAccess.Write, FileShare.Read);
        fs.Write(pl, at, len);
    }

    void CoopSnapshotFailed(Exception e)
    {
        _coopJoinMemorySnapFails++; _coopJoinMemoryLastFail = e.Message;
        WriteCrashLog("co-op snapshot", e);
        GD.PrintErr("[coop] the received map could not be used: " + e);
        string why = e is IOException && e is not InvalidDataException && e is not EndOfStreamException ? $"the map from the host could not be saved on this PC ({e.Message})" : $"the map from the host arrived damaged ({e.Message})";
        _coopLoading = false;
        CoopStop(why);
        CoopAdminDialog("Could not join", $"The session ended: {why}.\nCheck the free disk space, then join again.", true);
    }

    // Snapshot written, the load starts: free memory check (logged; a warning when it looks too little) + crash marker step.
    void CoopMapLoadStarts(int bytes)
    {
        var (avail, total) = Win32Native.PhysicalMemory();
        double needGb = 1.0 + bytes / 1048576.0 * 0.43;   // measured: 6000 m NZ map (21.7 MB file) +10.3 GB at the peak, 2500 m procedural (14.5 MB) +8 GB
        long priv = MemPrivateBytes();
        double freeGb = ((double)avail + Math.Max(0, priv - (4L << 30))) / 1073741824.0;   // the open map's memory is freed first
        GD.Print($"[coopmemory] loading the host's map: {bytes / 1048576.0:F1} MB file, needs about {needGb:F1} GB more, RAM free {avail / 1073741824.0:F1} of {total / 1073741824.0:F1} GB, engine {RenderingServer.GetCurrentRenderingDriverName()}, private {priv / 1073741824.0:F1} GB");
        if (total > 0 && freeGb < needGb)
            CoopNotify($"This map needs about {needGb:0} GB of memory and this PC has {freeGb:0.#} GB free. If loading fails, close other programs or lower Preferences ▸ Graphics.", new Color(1f, 0.75f, 0.35f));
        CrashMarkStepNow();   // CrashDetection.cs
    }

    // ReloadMapAsync error path: the session's map could not be opened here.
    void CoopMapLoadFailed(string path, string err)
    {
        if (!_coopClient || path != _coopSnapPath) return;
        _coopJoinMemoryLoadFails++; _coopJoinMemoryLastFail = err;
        bool mem = err != null && (err.Contains("memory", StringComparison.OrdinalIgnoreCase) || err.Contains("OutOfMemory"));
        _coopLoading = false;
        CoopStop("the map from the host could not be opened here");
        CoopAdminDialog("Could not join", $"The host's map could not be opened on this PC:\n{err}\n\n" + (mem ? "This PC ran out of memory. Close other programs or lower Preferences ▸ Graphics, then join again." : "Join again, or ask the host to send the map file."), true);
    }

    // CoopStop hook: a join that ends before the map is in gets a dialog (a toast is easy to miss on the start screen).
    void CoopJoinFailNotice(string why)
    {
        if (!_coopClient || _coopAutoRe || why is "left" or "restarting" or "you opened another map" || why.StartsWith("the map from the host")) return;
        if (_coopSnapIds != null && !_coopLoading) return;   // already joined: the usual toast
        if (why == "Wrong password.") return;   // the password box asks again
        Callable.From(() => CoopAdminDialog("Could not join", $"The co-op session ended before the map was loaded:\n{why}", true)).CallDeferred();
    }

    // ---------------------------------------------------------------- host: why a player left, their PC
    static string CoopByeText(byte[] pl) { try { using var r = new BinaryReader(new MemoryStream(pl)); return r.ReadString(); } catch { return ""; } }

    string CoopLeftText(CoopPeer p)
    {
        string stage = p.Loaded ? "" : p.SnapTo == 0 ? " while joining" : p.BytesOut < p.SnapTo ? " while downloading the map" : " while loading the map";
        string sys = string.IsNullOrEmpty(p.Sys) ? "" : $" [{p.Sys}]";
        string s;
        bool plain = p.ByeWhy is "left" or "restarting";
        if (plain && p.Loaded) s = $"{p.Name} left the session.";
        else if (plain) s = $"{p.Name} left{stage}.";
        else if (!string.IsNullOrEmpty(p.ByeWhy)) s = $"{p.Name} left{stage} ({p.ByeWhy}).";
        else if (p.Gone != null) s = $"{p.Name} disconnected{stage}: their editor closed or the connection dropped.";
        else s = $"{p.Name} stopped responding{stage} and was dropped.";
        GD.Print($"[coopmemory] {s}{sys} bytes sent {p.BytesOut / 1048576.0:F1} MB of {p.SnapTo / 1048576.0:F1} MB");
        if (!p.Loaded && !plain) CoopNotify(s + (p.Sys != null ? $" Their PC: {p.Sys}." : ""), new Color(1f, 0.6f, 0.4f));
        return s;
    }

    // CoopStop (joined editor): the Bye goes after whatever frame is half on the wire, then the socket drains until the host
    // hangs up (closing at once reset the link and the host never read why: it showed "disconnected").
    void CoopClientBye(string why)
    {
        var p = _coopLink;
        try
        {
            lock (p)   // the heartbeat thread writes on this socket too
            {
                p.Tcp.Poll();
                if (p.Tcp.GetStatus() != StreamPeerTcp.Status.Connected) { p.Tcp.DisconnectFromHost(); return; }
                if (_coopHb.TryGetValue(p, out var h) && h.Pending != null) { p.Tcp.PutData(h.Pending.AsSpan(h.PendingOff).ToArray()); h.Pending = null; h.PendingOff = 0; }
                if (p.OutOff > 0 && p.Out.Count > 0) p.Tcp.PutData(p.Out.Peek().AsSpan(p.OutOff).ToArray());
                p.Out.Clear(); p.OutOff = 0;
                p.Tcp.PutData(Frame(CoopMsg.Bye, Bytes(w => w.Write(why))));
            }
            CoopLinger(p.Tcp);   // CoopItems.cs: closed once the host hangs up (3 s at most)
        }
        catch { try { p.Tcp.DisconnectFromHost(); } catch { } }
    }

    void CoopSendSysInfo()
    {
        try
        {
            var (avail, total) = Win32Native.PhysicalMemory();
            string gpu = ""; try { gpu = RenderingServer.GetVideoAdapterName(); } catch { }
            string s = $"{OS.GetName()}, {total / 1073741824.0:0.#} GB RAM ({avail / 1073741824.0:0.#} GB free), {DrvName(DrvNorm(RenderingServer.GetCurrentRenderingDriverName()))}, {gpu}, version {AppVersion}";
            CoopSend(_coopLink, CoopMsg.SysInfo, Bytes(w => w.Write(s)));
        }
        catch (Exception e) { GD.Print("[coopmemory] system info: " + e.Message); }
    }

    void CoopHostSysInfo(CoopPeer p, byte[] pl)
    {
        string s = CoopByeText(pl);
        if (s.Length > 300) s = s[..300];
        p.Sys = s;
        GD.Print($"[coopmemory] {p.Name}'s PC: {s}");
    }

    // ---------------------------------------------------------------- background errors after the start
    void ShowTaskError(string where, string detail)
    {
        if (_startLayer == null && _world == null) { ShowBootError(where, detail); return; }   // still starting: the old fatal dialog
        _coopJoinMemoryTaskErrors++;
        GD.PrintErr("[coopmemory] background error (editor keeps running): " + detail.Split('\n')[0]);
        Notify("Rust Build hit an error in background work (details in rustbuild.log). Save your map if something looks wrong.", LogWarn);
    }

    // ---------------------------------------------------------------- verifier
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void CoopJoinMemoryThrow() => System.Threading.Tasks.Task.Run(() => throw new InvalidOperationException("coop48 test error"));   // never observed: the finalizer reports it

}
