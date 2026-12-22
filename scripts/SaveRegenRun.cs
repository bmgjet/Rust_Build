using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace RustBuild;

// Server Save ▸ Regenerate World: runs the user's Rust dedicated server once for a FIRST start of the edited map and keeps
// the save it writes (SaveRegen.cs merges it with the open save). The server runs in a throw-away identity inside its own
// install (server/rustbuild_regen_<n>/), bound to 127.0.0.1 on free ports, with no companion app and web RCON on a random
// password; the map is copied in under the name the server derives from +server.levelurl (World.MapFileName =
// "<name>_<MurmurHash(url)>.map"), so it loads from disk and nothing is downloaded. Once the log says "Server startup
// complete" the editor sends server.save + quit over RCON, waits for the .sav, copies it out and deletes the identity.
public partial class Main
{
    sealed class RegenRun
    {
        public string Root, Exe, Identity, Dir, MapName, LogPath, Url, RconPw, FreshCopy, Error, Phase = "Starting";
        public int Port, QueryPort, RconPort;
        public float Progress; public long RamNow, RamPeak; public int SavedEnts = -1;
        public int LoadedFromSave = -1; public readonly List<string> LoadIssues = new();   // when the identity holds a save
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public volatile bool Cancel, Done;
        public Process Proc;
        public readonly List<string> Tail = new();
        public readonly object Lock = new();
        public double PhaseStart; public float PhaseFrom, PhaseTo; public double PhaseSecs;
        public void SetPhase(string p, float from, float to, double expectSecs)
        {
            lock (Lock) { Phase = p; PhaseFrom = Math.Max(from, Progress); PhaseTo = to; PhaseStart = Clock.Elapsed.TotalSeconds; PhaseSecs = expectSecs; Progress = PhaseFrom; }
        }
        public void Tick()
        {
            lock (Lock)
            {
                double t = (Clock.Elapsed.TotalSeconds - PhaseStart) / Math.Max(1, PhaseSecs);
                Progress = PhaseFrom + (PhaseTo - PhaseFrom) * (float)(1 - Math.Exp(-t));   // eases towards the phase end, never past it
            }
        }
    }

    const string RegenIdentityPrefix = "rustbuild_regen_";
    static int RegenTimeoutMin = 90;   // a big map's first start (navmesh, monuments) can take a long time on a slow PC

    static string RegenServerExe(string root)
    {
        if (string.IsNullOrEmpty(root)) return null;
        foreach (var n in OperatingSystem.IsWindows() ? new[] { "RustDedicated.exe" } : new[] { "RustDedicated", "RustDedicated.x86_64" })
        {
            var p = Path.Combine(root, n);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // The configured server folder, else a Steam "Rust Dedicated Server" install (steamapps/common/rust_dedicated).
    string RegenServerRoot()
    {
        if (RegenServerExe(_serverRoot) != null) return _serverRoot;
        try
        {
            foreach (var c in PlatformClientRootCandidates())
            {
                var d = Path.Combine(Path.GetDirectoryName(c) ?? "", "rust_dedicated");
                if (RegenServerExe(d) != null) return d;
            }
        }
        catch { }
        return null;
    }

    // Mods in the install also run during the first start (they can change or block it).
    static List<string> RegenServerMods(string root)
    {
        var l = new List<string>();
        if (string.IsNullOrEmpty(root)) return l;
        try
        {
            var hm = Path.Combine(root, "HarmonyMods");
            if (Directory.Exists(hm)) l.AddRange(Directory.GetFiles(hm, "*.dll").Select(f => "HarmonyMods/" + Path.GetFileName(f)));
            foreach (var d in new[] { "oxide", "carbon" })
                if (Directory.Exists(Path.Combine(root, d)) || File.Exists(Path.Combine(root, "RustDedicated_Data", "Managed", d == "oxide" ? "Oxide.Rust.dll" : "Carbon.dll"))) l.Add(d == "oxide" ? "Oxide / uMod" : "Carbon");
        }
        catch { }
        return l;
    }

    // Facepunch MurmurHashUnsigned (seed 1337) of the UTF-8 string: the server's map file name hash for a level url.
    static uint RegenMurmur(string s)
    {
        var d = Encoding.UTF8.GetBytes(s ?? "");
        uint h = 1337, n = (uint)d.Length;
        static uint Rot(uint x, int r) => (x << r) | (x >> (32 - r));
        for (int i = 0; i < d.Length; i += 4)
        {
            int len = Math.Min(4, d.Length - i);
            uint k = 0; for (int j = 0; j < len; j++) k |= (uint)d[i + j] << (8 * j);
            k *= 3432918353u; k = Rot(k, 15); k *= 461845907u; h ^= k;
            if (len == 4) { h = Rot(h, 13); h = h * 5 + 3864292196u; }
        }
        h ^= n; h ^= h >> 16; h *= 2246822507u; h ^= h >> 13; h *= 3266489909u; h ^= h >> 16;
        return h;
    }

    static int RegenFreePort(HashSet<int> taken)
    {
        var rnd = new Random();
        for (int a = 0; a < 200; a++)
        {
            int p = rnd.Next(29100, 31900);
            if (taken.Contains(p)) continue;
            try
            {
                var t = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, p); t.Start(); t.Stop();
                using var u = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, p));
                taken.Add(p); return p;
            }
            catch { }
        }
        throw new IOException("no free network port found on 127.0.0.1");
    }

    // Main thread: identity folder + the map (written by the editor's save pipeline, or copied from mapFile).
    RegenRun RegenPrepare(string root, string mapFile)
    {
        var run = new RegenRun { Root = root, Exe = RegenServerExe(root) };
        if (run.Exe == null) throw new IOException("no RustDedicated in " + root);
        run.Identity = RegenIdentityPrefix + DateTime.Now.ToString("yyyyMMddHHmmss");
        run.Dir = Path.Combine(root, "server", run.Identity);
        Directory.CreateDirectory(run.Dir);
        run.Url = "http://127.0.0.1/rustbuildregen.map";
        run.MapName = $"rustbuildregen_{RegenMurmur(run.Url)}.map";
        string mapDst = Path.Combine(run.Dir, run.MapName);
        if (mapFile != null) File.Copy(mapFile, mapDst, true);
        else if (!SaveTo(mapDst)) throw new IOException("the map could not be written to " + mapDst);
        run.LogPath = Path.Combine(run.Dir, "regen_server.log");
        var taken = new HashSet<int>();
        run.Port = RegenFreePort(taken); run.QueryPort = RegenFreePort(taken); run.RconPort = RegenFreePort(taken);
        run.RconPw = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
        return run;
    }

    // Background thread.
    void RegenServerThread(RegenRun run)
    {
        try { RegenServerRun(run); }
        catch (Exception ex) { run.Error ??= ex.Message; }
        finally
        {
            RegenKill(run);
            RegenDeleteIdentity(run);
            run.Done = true;
        }
    }

    void RegenServerRun(RegenRun run)
    {
        var psi = new ProcessStartInfo(run.Exe) { WorkingDirectory = run.Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[]
        {
            "-batchmode", "-nographics", "-silent-crashes", "-logfile", run.LogPath,
            "+server.identity", run.Identity, "+server.levelurl", run.Url,
            "+server.ip", "127.0.0.1", "+server.port", run.Port.ToString(), "+server.queryport", run.QueryPort.ToString(),
            "+rcon.ip", "127.0.0.1", "+rcon.port", run.RconPort.ToString(), "+rcon.web", "1", "+rcon.password", run.RconPw,
            "+app.port", "-1", "+server.maxplayers", "1", "+server.saveinterval", "100000", "+baseboat.generate_paths", "false",   // patrol paths are runtime-only (a .dat cache); on a map without open sea their search never ends
            "+server.hostname", "Rust Build world regeneration (local only)", "+server.description", "Temporary local server",
        }) psi.ArgumentList.Add(a);
        if (!OperatingSystem.IsWindows())
        {
            string plug = Path.Combine(run.Root, "RustDedicated_Data", "Plugins", "x86_64"), plug2 = Path.Combine(run.Root, "RustDedicated_Data", "Plugins");
            string old = System.Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
            psi.Environment["LD_LIBRARY_PATH"] = string.Join(":", new[] { run.Root, plug, plug2, old }.Where(s => s != ""));
        }
        run.SetPhase("Starting the server", 0f, 0.08f, 20);
        run.Proc = Process.Start(psi) ?? throw new IOException("the server did not start");
        run.Proc.OutputDataReceived += (_, __) => { }; run.Proc.ErrorDataReceived += (_, __) => { };
        run.Proc.BeginOutputReadLine(); run.Proc.BeginErrorReadLine();
        GD.Print($"[regen] server pid {run.Proc.Id}: identity {run.Identity}, ports {run.Port}/{run.QueryPort}/{run.RconPort}");
        long logPos = 0; var partial = new StringBuilder();
        bool started = false, saveSent = false, quitSent = false;
        double saveAt = 0, quitAt = 0;
        while (true)
        {
            Thread.Sleep(400);
            run.Tick();
            try { run.Proc.Refresh(); run.RamNow = run.Proc.WorkingSet64; run.RamPeak = Math.Max(run.RamPeak, run.RamNow); } catch { }
            foreach (var line in RegenReadLog(run.LogPath, ref logPos, partial))
            {
                lock (run.Lock) { run.Tail.Add(line); if (run.Tail.Count > 40) run.Tail.RemoveAt(0); }
                RegenOnLine(run, line, ref started);
                if (run.Error != null) return;
            }
            if (run.Cancel) { run.Error = "Cancelled."; return; }
            if (run.Clock.Elapsed.TotalMinutes > RegenTimeoutMin) { run.Error = $"The server did not finish its first start within {RegenTimeoutMin} minutes."; return; }
            bool exited = false; try { exited = run.Proc.HasExited; } catch { exited = true; }
            if (exited)
            {
                if (quitSent && run.SavedEnts >= 0) break;
                run.Error = RegenExitReason(run);
                return;
            }
            if (started && !saveSent)
            {
                run.SetPhase("Saving the new world", 0.86f, 0.95f, 15);
                RegenRcon(run, "server.save"); saveSent = true; saveAt = run.Clock.Elapsed.TotalSeconds;
            }
            if (saveSent && !quitSent && run.SavedEnts >= 0)
            {
                run.SetPhase("Stopping the server", 0.95f, 0.99f, 10);
                RegenRcon(run, "quit"); quitSent = true; quitAt = run.Clock.Elapsed.TotalSeconds;
            }
            if (saveSent && run.SavedEnts < 0 && run.Clock.Elapsed.TotalSeconds - saveAt > 300) { run.Error = "The server did not write its save within 5 minutes."; return; }
            if (quitSent && run.Clock.Elapsed.TotalSeconds - quitAt > 60) { RegenKill(run); break; }
        }
        var sav = Directory.GetFiles(run.Dir, "*.sav").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (sav == null) { run.Error = "The server stopped without writing a .sav file."; return; }
        var outDir = UserFile("sav_regen"); Directory.CreateDirectory(outDir);
        foreach (var old in Directory.GetFiles(outDir, "firststart_*.sav").OrderByDescending(File.GetLastWriteTimeUtc).Skip(3)) try { File.Delete(old); } catch { }
        run.FreshCopy = Path.Combine(outDir, $"firststart_{DateTime.Now:yyyyMMdd-HHmmss}.{Path.GetFileNameWithoutExtension(sav).Split('.').Last()}.sav");
        File.Copy(sav, run.FreshCopy, true);
        lock (run.Lock) { run.Progress = 1f; run.Phase = "First start done"; }
        GD.Print($"[regen] first start done in {run.Clock.Elapsed.TotalSeconds:F0} s, {run.SavedEnts} entities, server RAM peak {run.RamPeak / 1073741824.0:F1} GB → {run.FreshCopy}");
    }

    static IEnumerable<string> RegenReadLog(string path, ref long pos, StringBuilder partial)
    {
        var lines = new List<string>();
        try
        {
            if (!File.Exists(path)) return lines;
            using var fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < pos) pos = 0;
            fs.Position = pos;
            var buf = new byte[Math.Min(fs.Length - pos, 4 << 20)];
            int n = fs.Read(buf, 0, buf.Length); pos += n;
            partial.Append(Encoding.UTF8.GetString(buf, 0, n));
            var s = partial.ToString(); int last = s.LastIndexOf('\n');
            if (last >= 0)
            {
                foreach (var l in s[..last].Split('\n')) { var t = System.Text.RegularExpressions.Regex.Replace(l, @"\x1b\[[0-9;]*m", "").TrimEnd('\r'); if (t.Trim().Length > 0) lines.Add(t); }
                partial.Clear(); partial.Append(s[(last + 1)..]);
            }
        }
        catch { }
        return lines;
    }

    static void RegenOnLine(RegenRun run, string l, ref bool started)
    {
        if (l.StartsWith("[Bootstrap]") && !l.Contains(" done in ")) run.SetPhase("Starting the server: " + l[11..].Trim().ToLowerInvariant(), 0.01f, 0.08f, 15);
        else if (l.Contains("Loading custom map from")) run.SetPhase("Loading the map", 0.08f, 0.12f, 10);
        else if (l.Contains("] Spawning World")) run.SetPhase("Placing the map's prefabs", 0.12f, 0.45f, 60);
        else if (l.Contains("Spawning ") && l.Contains(" entities from map")) run.SetPhase("Creating monument entities and spawn populations", 0.45f, 0.75f, 45);
        else if (l.StartsWith("Initializing ") && l.Contains("entity links")) run.SetPhase("Linking entities", 0.75f, 0.85f, 20);
        else if (l.Contains("Server startup complete")) { started = true; run.SetPhase("World created", 0.85f, 0.86f, 5); }
        var ls = System.Text.RegularExpressions.Regex.Match(l, @"Spawning (\d+) entities from save");
        if (ls.Success) run.LoadedFromSave = int.Parse(ls.Groups[1].Value);
        if (l.Contains("Skipping entity") || l.Contains("Error loading save") || l.Contains("Invalid save") || l.Contains("could not be deserialized") || l.Contains("older version"))
            lock (run.Lock) if (run.LoadIssues.Count < 50) run.LoadIssues.Add(l.Trim());
        var m = System.Text.RegularExpressions.Regex.Match(l, @"Saved ([0-9,\.]+) ents");
        if (m.Success && int.TryParse(m.Groups[1].Value.Replace(",", "").Replace(".", ""), out int ents)) run.SavedEnts = ents;
        if (l.Contains("World File Outdated")) run.Error = "This server can't read the map: the map file format is newer or older than this server understands. Update the server (or the map) so both are the same Rust version.";
        else if (l.Contains("World File Mismatch") || l.Contains("Couldn't Download Level")) run.Error = "The server did not find the map copy it was given (" + l.Trim() + ").";
        else if (l.Contains("Couldn't Start Server")) run.Error = "The server could not open its network ports on 127.0.0.1 (another program uses them?). Try again.";
        else if (l.Contains("Nexus server failed to start")) run.Error = "The server stopped: " + l.Trim();
    }

    static string RegenExitReason(RegenRun run)
    {
        string tail; lock (run.Lock) tail = string.Join("\n", run.Tail.TakeLast(8));
        int code = -1; try { code = run.Proc.ExitCode; } catch { }
        return $"The server stopped before the world was created (exit code {code}). Its last log lines:\n{tail}";
    }

    // Web RCON (Facepunch.Rcon over a WebSocket at ws://127.0.0.1:<port>/<password>): one command per connection.
    static void RegenRcon(RegenRun run, string cmd)
    {
        try
        {
            using var ws = new ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{run.RconPort}/{run.RconPw}"), cts.Token).Wait();
            var msg = System.Text.Json.JsonSerializer.Serialize(new { Identifier = 7311, Message = cmd, Name = "RustBuild" });
            ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, cts.Token).Wait();
            var buf = new byte[8192];
            RegenWait(ws.ReceiveAsync(buf, cts.Token), 15000);   // the command's first reply (quit closes the socket)
            RegenWait(ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token), 2000);
        }
        catch (Exception ex) { GD.Print($"[regen] rcon '{cmd}': {ex.GetBaseException().Message}"); }
    }

    // Waits up to ms; a task still running (or failing later) has its exception observed, so it never reaches the
    // unobserved-task handler (which shows the fatal error dialog).
    static void RegenWait(System.Threading.Tasks.Task t, int ms)
    {
        try { if (t.Wait(ms)) return; } catch { return; }
        t.ContinueWith(x => _ = x.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
    }

    static void RegenKill(RegenRun run)
    {
        try
        {
            if (run.Proc == null || run.Proc.HasExited) return;
            RegenRcon(run, "quit");
            if (!run.Proc.WaitForExit(run.Cancel ? 5000 : 20000)) run.Proc.Kill(true);
            run.Proc.WaitForExit(10000);
        }
        catch { try { run.Proc?.Kill(true); } catch { } }
    }

    static void RegenDeleteIdentity(RegenRun run)
    {
        if (string.IsNullOrEmpty(run.Dir) || !Path.GetFileName(run.Dir).StartsWith(RegenIdentityPrefix)) return;
        for (int a = 0; a < 10; a++)
        {
            try { if (Directory.Exists(run.Dir)) Directory.Delete(run.Dir, true); return; }
            catch { Thread.Sleep(500); }
        }
        GD.Print("[regen] could not delete " + run.Dir);
    }
}
