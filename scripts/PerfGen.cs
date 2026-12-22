extern alias wg;
using Godot;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// Batch 9 perf pass (procedural generation, terrain ops, save, import/export, simulations): timings of the operations on
// the open map, plus a background generation with a content hash (the serialized WorldData, independent of the file's
// compression) so a seed can be checked for the same map before and after a change.
public partial class Main
{
    string _perfGenResult = "";


    // Terrain layer PNGs (one per channel plane) encoded / decoded on all cores: each job touches its own plane. Returns the count done.
    static int GrayPngsParallel(List<(string path, byte[] data, int offset, int res)> jobs, bool write)
    {
        int n = 0;
        System.Threading.Tasks.Parallel.ForEach(jobs, j =>
        {
            if (write ? WriteGrayPng(j.path, j.data, j.offset, j.res) : ReadGrayPng(j.path, j.data, j.offset, j.res)) System.Threading.Interlocked.Increment(ref n);
        });
        return n;
    }

    // SHA-256 (first 16 hex) of the serialized WorldData: the same for the same content whatever the file compression
    static string PerfGenHash(RustBuild.MapIO.WorldData w)
    {
        using var ms = new System.IO.MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, w);
        return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length)))[..16];
    }
}
