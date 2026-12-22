using RustBuild.MapIO;

if (args.Length == 0)
{
    Console.WriteLine("usage: mapio <file.map|dir> [--roundtrip <outdir>]");
    return 1;
}

string target = args[0];
string roundtripDir = args.Length >= 3 && args[1] == "--roundtrip" ? args[2] : null;
var files = Directory.Exists(target)
    ? Directory.GetFiles(target, "*.map", SearchOption.AllDirectories)
    : new[] { target };

int ok = 0, fail = 0;
foreach (var f in files)
{
    try
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var w = WorldFile.Load(f, out uint ver, out long ts);
        sw.Stop();
        Console.WriteLine($"OK  {Path.GetFileName(f)}");
        Console.WriteLine($"    v{ver} ts={ts} size={w.size} maps={w.maps.Count} prefabs={w.prefabs.Count} paths={w.paths.Count}  ({sw.ElapsedMilliseconds} ms)");
        foreach (var m in w.maps)
            Console.WriteLine($"    map[{m.name}] {m.data?.Length ?? 0} bytes");
        foreach (var p in w.paths.Take(3))
            Console.WriteLine($"    path[{p.name}] nodes={p.nodes?.Length ?? 0} width={p.width}");
        var sample = w.prefabs.Take(3);
        foreach (var p in sample)
            Console.WriteLine($"    prefab cat={p.category} id={p.id} pos={p.position} rot={p.rotation} scl={p.scale}");

        if (roundtripDir != null)
        {
            Directory.CreateDirectory(roundtripDir);
            string outPath = Path.Combine(roundtripDir, Path.GetFileName(f));
            WorldFile.Save(outPath, w, WorldFile.CurrentVersion, ts);
            var w2 = WorldFile.Load(outPath, out _, out long ts2);
            bool same = w2.size == w.size && w2.maps.Count == w.maps.Count && w2.prefabs.Count == w.prefabs.Count
                        && w2.paths.Count == w.paths.Count && ts2 == ts
                        && w2.prefabs.Zip(w.prefabs).All(x => Eq(x.First, x.Second));
            static bool Eq(PrefabData a, PrefabData b)
            {
                if (a.id != b.id || a.category != b.category) return false;
                return VEq(a.position, b.position) && VEq(a.rotation, b.rotation) && VEq(a.scale, b.scale);
            }
            static bool VEq(VectorData a, VectorData b)
                => a == null ? b == null : b != null && a.x == b.x && a.y == b.y && a.z == b.z;
            Console.WriteLine($"    roundtrip: {outPath} ({new FileInfo(outPath).Length} bytes) identical={same}");
            if (!same) fail++; else ok++;
        }
        else ok++;
    }
    catch (Exception ex)
    {
        fail++;
        Console.WriteLine($"FAIL {Path.GetFileName(f)}: {ex.GetType().Name}: {ex.Message}");
    }
}
Console.WriteLine($"\n{ok} ok, {fail} failed, {files.Length} total");
return fail == 0 ? 0 : 2;
