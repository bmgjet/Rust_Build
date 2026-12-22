using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace RustBuild;

// First autoload (project.godot): decides before anything prints whether this process runs a command-line job
// (--job / --job-base64 / --validate / --schema / --sample / --help / --version, CommandLine.cs). In that mode stdout carries
// only JSON lines for bots: the original stdout is duplicated into a private channel and file descriptor 1 (C runtime
// and the Windows standard handle) is pointed at stderr, so engine and editor prints land on stderr + rustbuild.log.
// Ctrl-C / SIGTERM / --cancel-file request a clean cancel (exit 5); a second Ctrl-C ends the process at once.
public partial class CliBoot : Node
{
    public CliBoot() { Main.DataWipeAtStart(); Cli.Init(); }   // DataReset.cs: a requested clear runs before anything opens the data folders
}

public static class Cli
{
    public const int ExitOk = 0, ExitBadJob = 2, ExitInput = 3, ExitFailed = 4, ExitCancelled = 5;
    // flags that start command-line mode; the engine owns --help / -h / --version, so those count only after `--` / `++`
    static readonly string[] Starters = { "--job", "--job-base64", "--validate", "--schema", "--sample" };
    static readonly string[] UserStarters = { "--help", "-h", "--version" };

    public static bool Active { get; private set; }
    public static List<string> Args { get; private set; } = new();
    public static volatile bool CancelRequested;
    public static string CancelFile;
    static bool _inited;
    static Stream _out;
    static readonly object _lock = new();
    static int _sigints;
    static PosixSignalRegistration _sigInt, _sigTerm, _sigQuit;

    public static void Init()
    {
        if (_inited) return;
        _inited = true;
        try
        {
            var user = OS.GetCmdlineUserArgs();
            var all = OS.GetCmdlineArgs();
            // our arguments: everything after `--` / `++`; without a separator the engine passes unknown flags through
            Args = user.Length > 0 ? user.ToList() : all.ToList();
            if (user.Length > 0) foreach (var a in all) if (Starters.Contains(a) && !Args.Contains(a)) { Args = all.ToList(); break; }
            Active = Args.Any(a => Starters.Contains(a)) || user.Any(a => UserStarters.Contains(a));
        }
        catch { Active = false; }
        if (!Active) return;
        RedirectStdout();
        try { Console.SetOut(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
        try
        {
            _sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
            _sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            _sigQuit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, OnSignal);   // Windows: Ctrl-Break
        }
        catch { }
    }

    static void OnSignal(PosixSignalContext c)
    {
        c.Cancel = true;
        if (Interlocked.Increment(ref _sigints) >= 2) { Emit(new JsonObject { ["event"] = "error", ["code"] = ExitCancelled, ["msg"] = "cancelled (second interrupt: stopped at once)" }); HardExit(ExitCancelled); }
        CancelRequested = true;
    }

    /// <summary>Cancel asked for by signal or by the cancel file (polled by the runner).</summary>
    public static bool PollCancel()
    {
        if (CancelRequested) return true;
        if (!string.IsNullOrEmpty(CancelFile) && File.Exists(CancelFile)) CancelRequested = true;
        return CancelRequested;
    }

    // ---------------------------------------------------------------- stdout channel
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] static extern int _dup(int fd);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] static extern int _dup2(int fd, int fd2);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr _get_osfhandle(int fd);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool SetStdHandle(int n, IntPtr h);
    [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
    // Linux / macOS C library through function pointers: "libc" alone does not resolve on every distribution
    delegate int IntInt(int a); delegate int IntInt2(int a, int b); delegate void VoidInt(int a);
    static IntPtr _libc;
    static T Libc<T>(string name) where T : Delegate
    {
        if (_libc == IntPtr.Zero && !NativeLibrary.TryLoad("libc.so.6", out _libc) && !NativeLibrary.TryLoad("libc", out _libc) && !NativeLibrary.TryLoad("libSystem.dylib", out _libc)) throw new DllNotFoundException("libc");
        return Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_libc, name));
    }
    static int unix_dup(int fd) => Libc<IntInt>("dup")(fd);
    static int unix_dup2(int fd, int fd2) => Libc<IntInt2>("dup2")(fd, fd2);
    static void unix_exit(int code) => Libc<VoidInt>("_exit")(code);

    static void RedirectStdout()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                IntPtr h = GetStdHandle(-11), e = GetStdHandle(-12), cur = GetCurrentProcess();
                if (h != IntPtr.Zero && h != new IntPtr(-1) && DuplicateHandle(cur, h, cur, out IntPtr mine, 0, false, 2))
                    _out = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(mine, true), System.IO.FileAccess.Write, 1);
                try
                {
                    int ef = _dup(2);   // C runtime fd 1 → stderr (closes the runtime's copy of the original handle)
                    if (ef >= 0) _dup2(ef, 1);
                }
                catch { }
                if (e != IntPtr.Zero && e != new IntPtr(-1)) SetStdHandle(-11, e);
            }
            else
            {
                int fd = unix_dup(1);
                if (fd >= 0)
                {
                    _out = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true), System.IO.FileAccess.Write, 1);
                    unix_dup2(2, 1);
                }
            }
        }
        catch (Exception ex) { try { Console.Error.WriteLine("[cli] stdout channel: " + ex.Message); } catch { } }
    }

    static readonly System.Text.Json.JsonSerializerOptions LineOpts = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>One JSON event line on the stdout channel (thread-safe).</summary>
    public static void Emit(JsonObject o) => WriteLine(o.ToJsonString(LineOpts));

    public static void WriteLine(string s)
    {
        if (_out == null) return;
        var b = Encoding.UTF8.GetBytes(s.Replace("\r", "").Replace("\n", " ") + "\n");
        lock (_lock) { try { _out.Write(b, 0, b.Length); _out.Flush(); } catch { } }
    }

    /// <summary>Text for people (--help, pretty schema): written as is.</summary>
    public static void WriteText(string s)
    {
        if (_out == null) return;
        var b = Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n").Replace("\n", System.Environment.NewLine));
        lock (_lock) { try { _out.Write(b, 0, b.Length); _out.Flush(); } catch { } }
    }

    /// <summary>Ends the process with the exit code at once (no scene teardown; the OS reclaims everything).</summary>
    public static void HardExit(int code)
    {
        lock (_lock) { try { _out?.Flush(); } catch { } }
        try { Console.Error.Flush(); } catch { }
        try
        {
            if (OperatingSystem.IsWindows()) TerminateProcess(GetCurrentProcess(), (uint)code);
            else unix_exit(code);
        }
        catch { }
        System.Environment.Exit(code);
    }
}
