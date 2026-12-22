using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RustWorldGen
{
    /// <summary>
    /// Resolves [DllImport("RustNative")] (terrain generators + noise) to the game's RustNative.dll:
    /// RustDedicated_Data/Plugins/x86_64/RustNative.dll (server) or RustClient_Data/Plugins/x86_64/RustNative.dll
    /// (client). Set <see cref="DllPath"/> (file or game root folder) before the first native call.
    /// </summary>
    public static class RustNativeLoader
    {
        static IntPtr handle;
        static bool registered;

        /// <summary>Path to RustNative.dll, or a Rust server/client install folder containing it.</summary>
        public static string DllPath { get; set; }

        public static bool IsLoaded => handle != IntPtr.Zero;

        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void ModuleInit() => Register();

        public static void Register()
        {
            lock (typeof(RustNativeLoader))
            {
                if (registered) return;
                registered = true;
                NativeLibrary.SetDllImportResolver(typeof(RustNativeLoader).Assembly, Resolve);
            }
        }

        /// <summary>Loads the DLL now (throws with a clear message if it can't be found).</summary>
        public static void EnsureLoaded()
        {
            Register();
            if (handle != IntPtr.Zero) return;
            foreach (string p in Candidates())
            {
                if (!File.Exists(p)) continue;
                handle = NativeLibrary.Load(p);
                return;
            }
            throw new DllNotFoundException("RustNative.dll not found. Set RustNativeLoader.DllPath (tried: " + string.Join("; ", Candidates()) + ")");
        }

        static IEnumerable<string> Candidates()
        {
            if (!string.IsNullOrEmpty(DllPath))
            {
                if (DllPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || DllPath.EndsWith(".so", StringComparison.OrdinalIgnoreCase) || File.Exists(DllPath)) yield return DllPath;   // libRustNative.so on Linux
                else
                {
                    yield return Path.Combine(DllPath, "RustNative.dll");
                    yield return Path.Combine(DllPath, "RustDedicated_Data", "Plugins", "x86_64", "RustNative.dll");
                    yield return Path.Combine(DllPath, "RustClient_Data", "Plugins", "x86_64", "RustNative.dll");
                }
            }
            yield return Path.Combine(AppContext.BaseDirectory, "RustNative.dll");
        }

        static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
        {
            if (name != "RustNative") return IntPtr.Zero;
            EnsureLoaded();
            return handle;
        }
    }
}
