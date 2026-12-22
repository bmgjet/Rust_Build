using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Godot;

namespace RustBuild;

// P/Invoke bindings to the Rust client's native terrain generator (RustClient_Data\Plugins\x86_64\RustNative.dll,
// exports generate_height / generate_biome / generate_topology / generate_splat). The DLL is loaded on first use
// from the Rust client folder the editor already reads the bundles from, so nothing extra has to be shipped.
public static unsafe class RustNative
{
    public static string ClientRoot;   // set by Main once the client folder is known
    static bool _tried;

    static System.Collections.Generic.IEnumerable<string> DllCandidates() => Main.RustNativeCandidates(null, ClientRoot);   // per-OS names (Platform.cs)

    public static bool Available { get; private set; }

    #pragma warning disable CA2255   // application code: intended use
    [ModuleInitializer]   // the DLL resolver must be in place before the first RustNative call
    internal static void Init() => NativeLibrary.SetDllImportResolver(typeof(RustNative).Assembly, Resolver);
    #pragma warning restore CA2255

    // Load on demand (procedural generation only); returns whether the generator is usable.
    public static bool EnsureLoaded()
    {
        if (Available) return true;
        _tried = false;
        Resolver("RustNative", typeof(RustNative).Assembly, null);
        return Available;
    }

    static IntPtr _handle;
    static IntPtr Resolver(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != "RustNative") return IntPtr.Zero;
        if (Available) return _handle;
        if (_tried) return IntPtr.Zero;
        _tried = true;
        foreach (var dllPath in DllCandidates())
        {
            if (!System.IO.File.Exists(dllPath)) continue;
            if (NativeLibrary.TryLoad(dllPath, assembly, searchPath, out var handle))
            {
                Available = true; _handle = handle;
                GD.Print($"[gen] terrain generator loaded from {dllPath}");
                return handle;
            }
            // surface the real reason once (missing native dependencies vs bad file)
            try { NativeLibrary.Load(dllPath); }
            catch (Exception e) { GD.Print($"[gen] RustNative load failed ({dllPath}): {e.GetType().Name}: {e.Message}"); }
        }
        GD.Print("[gen] RustNative.dll not found in the Rust client folder — procedural generation disabled");
        return IntPtr.Zero;
    }

    // Unity Vector3 marshals as 3 sequential floats
    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3F
    {
        public float X, Y, Z;
        public Vec3F(float x, float y, float z) { X = x; Y = y; Z = z; }
    }

    [DllImport("RustNative", EntryPoint = "generate_height")]
    public static extern void GenerateHeight(short* buffer, int res, Vec3F position, Vec3F size, uint seed,
        float minHeight, float tier1, float tier2, float tier3, float maxHeight,
        float arid, float temperate, float tundra, float arctic);

    [DllImport("RustNative", EntryPoint = "generate_biome")]
    public static extern void GenerateBiome(byte* biome, int biomeRes, Vec3F position, Vec3F size, uint seed,
        float minHeight, float tier1, float tier2, float tier3, float maxHeight,
        float arid, float temperate, float tundra, float arctic, float jungle,
        short* height, int heightRes);

    [DllImport("RustNative", EntryPoint = "generate_topology")]
    public static extern void GenerateTopology(int* topology, int topologyRes, Vec3F position, Vec3F size, uint seed,
        float minHeight, float tier1, float tier2, float tier3, float maxHeight,
        float arid, float temperate, float tundra, float arctic,
        short* height, int heightRes, byte* biome, int biomeRes);

    [DllImport("RustNative", EntryPoint = "generate_splat")]
    public static extern void GenerateSplat(byte* splat, int splatRes, Vec3F position, Vec3F size, uint seed,
        float minHeight, float maxHeight,
        short* height, int heightRes, byte* biome, int biomeRes, int* topology, int topologyRes);
}
