using System.Reflection;
using ProtoBuf;
using ProtoBuf.Meta;

namespace RustBuild.MapIO;

/// <summary>
/// The one door to protobuf-net for the map formats. protobuf-net builds its model of a type the first time the type is
/// used, under a lock with a time limit (5 s): two threads making their first use at the same moment (the game reads a
/// map on one worker thread for its own world while the renderer reads the same file on another) wait on each other
/// there, and a join once hung with "Timeout while inspecting metadata". Every read or write of this library calls
/// Warm() first: the first caller builds and compiles the model of every contract type here, alone, under our own lock;
/// the others wait for it outside protobuf-net and then find a finished model, which is only read from then on.
/// </summary>
public static class MapProto
{
    static readonly object Gate = new();
    static volatile bool _ready;

    /// <summary>How many contract types the warm-up prepared, how long it took, and what went wrong with any (null: nothing).</summary>
    public static int Types { get; private set; }
    public static double Milliseconds { get; private set; }
    public static string Error { get; private set; }

    /// <summary>Test hook (stress tests): MAPPROTO_NOWARM=1 leaves the first use to protobuf-net as it was;
    /// MAPPROTO_TIMEOUT_MS sets protobuf-net's metadata time limit (to show the contention the warm-up removes).</summary>
    static readonly bool Off = Environment.GetEnvironmentVariable("MAPPROTO_NOWARM") == "1";

    /// <summary>Builds protobuf-net's model for every map type, once, on the calling thread. Safe from any thread, cheap after the first call.</summary>
    public static void Warm()
    {
        if (_ready) return;
        lock (Gate)
        {
            if (_ready) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var model = RuntimeTypeModel.Default;
            // the limit itself: generous (a loaded machine at start-up is slow, not deadlocked)
            int limit = int.TryParse(Environment.GetEnvironmentVariable("MAPPROTO_TIMEOUT_MS"), out int ms) && ms > 0 ? ms : 120_000;
            try { model.MetadataTimeoutMilliseconds = limit; } catch (Exception e) { Error = e.Message; }
            if (!Off)
            {
                int n = 0;
                Type[] all;
                try { all = typeof(MapProto).Assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { all = e.Types.Where(t => t != null).ToArray(); }
                foreach (var t in all)
                {
                    if (t.IsGenericTypeDefinition || !t.IsDefined(typeof(ProtoContractAttribute), false)) continue;
                    try { model[t].CompileInPlace(); n++; }
                    catch (Exception e) { Error = $"{t.Name}: {e.Message}"; }
                }
                // (the root types by name too: a build that trims the attributes' reflection still gets the ones every load uses)
                foreach (var t in new[] { typeof(WorldData), typeof(PrefabBrushFile), typeof(ProtectedContainer), typeof(LayerLookup) })
                    try { model[t].CompileInPlace(); } catch (Exception e) { Error = $"{t.Name}: {e.Message}"; }
                try { model.CompileInPlace(); } catch (Exception e) { Error = e.Message; }
                Types = n;
            }
            Milliseconds = sw.Elapsed.TotalMilliseconds;
            _ready = true;
        }
    }
}
