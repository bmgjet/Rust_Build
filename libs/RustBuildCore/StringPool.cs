namespace RustBuild.Core;

// id -> path table. Sources: stringpool.txt ("HASH - string" per line) or the
// GameManifest.pooledStrings table shipped inside the client bundles (preferred — always current).
public sealed class StringPool
{
    private readonly Dictionary<uint, string> _idToPath = new();

    public StringPool() { }

    public StringPool(string path) : this()
    {
        foreach (var line in File.ReadLines(path))
        {
            int dash = line.IndexOf(" - ", StringComparison.Ordinal);
            if (dash <= 0) continue;
            if (!uint.TryParse(line.AsSpan(0, dash), out uint id)) continue;
            _idToPath[id] = line[(dash + 3)..];
        }
    }

    public void Add(uint id, string path) => _idToPath[id] = path;

    public int Count => _idToPath.Count;
    public string TryGet(uint id) => _idToPath.TryGetValue(id, out var s) ? s : null;
    public IEnumerable<string> Paths => _idToPath.Values;
    public IEnumerable<KeyValuePair<uint, string>> Entries => _idToPath;

    /// <summary>Writes the table as "HASH - path" lines (same format the constructor reads), sorted by path.</summary>
    public void Save(string path)
    {
        // Unity editor-only non-prefab assets (assets/editor/... .uss/.asset) are never in a map: not written (the file ships
        // with the source); prefabs are all kept (the prefab id history compares them)
        var lines = _idToPath.Where(kv => !(kv.Value.StartsWith("assets/editor/", StringComparison.Ordinal) && !kv.Value.EndsWith(".prefab", StringComparison.Ordinal)))
            .OrderBy(kv => kv.Value, StringComparer.Ordinal).Select(kv => $"{kv.Key} - {kv.Value}");
        string tmp = path + ".tmp";
        File.WriteAllLines(tmp, lines);
        File.Move(tmp, path, true);
    }

    private Dictionary<string, uint> _pathToId;
    /// <summary>Reverse lookup (path -> id), built lazily. Returns null if the path is not in the pool.</summary>
    public uint? TryGetId(string path)
    {
        if (_pathToId == null)
        {
            _pathToId = new Dictionary<string, uint>(_idToPath.Count, StringComparer.Ordinal);
            foreach (var kv in _idToPath) _pathToId[kv.Value] = kv.Key; // last wins on dup paths
        }
        return _pathToId.TryGetValue(path, out var id) ? id : null;
    }
}
