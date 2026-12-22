using AssetStudio;

namespace RustBuild.Core;

// Engine-independent string-pool comparison between two game builds (e.g. main vs staging Bundles folders)
// plus a persistent history of every prefab id ever seen. Used by the editor's Tools ▸ Compare Bundles window
// and by the startup / map-load "prefab id removed from the game" warnings.

/// <summary>One build's id↔path table (GameManifest.pooledStrings) and guid↔path map (guidPaths + prefabProperties).</summary>
public sealed class PoolSnapshot
{
    public string Label = "", Source = "", Build = "", Branch = "";
    public DateTime Date;
    public readonly Dictionary<uint, string> IdToPath = new();
    public readonly Dictionary<string, uint> PathToId = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, string> PathToGuid = new(StringComparer.OrdinalIgnoreCase);

    public int Count => IdToPath.Count;
    public string BuildLabel => (Build.Length > 0 ? Build : "?") + (Branch.Length > 0 ? " (" + Branch + ")" : "");

    public void Add(uint id, string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        IdToPath[id] = path;
        PathToId[path] = id;
    }

    public void AddGuids(IEnumerable<KeyValuePair<string, string>> guidToPath)
    {
        if (guidToPath == null) return;
        foreach (var kv in guidToPath)
            if (!string.IsNullOrEmpty(kv.Value)) PathToGuid.TryAdd(kv.Value, kv.Key);
    }

    public static PoolSnapshot FromPool(StringPool pool, IEnumerable<KeyValuePair<string, string>> guidToPath)
    {
        var s = new PoolSnapshot();
        foreach (var kv in pool.Entries) s.Add(kv.Key, kv.Value);
        s.AddGuids(guidToPath);
        return s;
    }

    /// <summary>"id - path" text (stringpool.txt format) with optional "# key: value" header and a "&lt;file&gt;.guids" sibling.</summary>
    public static PoolSnapshot LoadFile(string file)
    {
        var s = new PoolSnapshot { Source = file, Label = Path.GetFileNameWithoutExtension(file), Date = File.GetLastWriteTimeUtc(file) };
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith("# "))
            {
                int c = line.IndexOf(": ", StringComparison.Ordinal);
                if (c < 0) continue;
                string k = line[2..c], v = line[(c + 2)..];
                if (k == "label") s.Label = v; else if (k == "build") s.Build = v; else if (k == "branch") s.Branch = v;
                else if (k == "source") s.Source = v;
                else if (k == "date" && DateTime.TryParse(v, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)) s.Date = d;
                continue;
            }
            int dash = line.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && uint.TryParse(line.AsSpan(0, dash), out uint id)) s.Add(id, line[(dash + 3)..]);
        }
        string g = file + ".guids";
        if (File.Exists(g))
            foreach (var line in File.ReadLines(g))
            {
                int sp = line.IndexOf(' ');
                if (sp > 0) s.PathToGuid.TryAdd(line[(sp + 1)..], line[..sp]);
            }
        return s;
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));
        var lines = new List<string>
        {
            "# label: " + Label, "# build: " + Build, "# branch: " + Branch, "# source: " + Source,
            "# date: " + Date.ToString("o"),
        };
        lines.AddRange(IdToPath.OrderBy(kv => kv.Value, StringComparer.Ordinal).Select(kv => $"{kv.Key} - {kv.Value}"));
        File.WriteAllLines(file + ".tmp", lines);
        File.Move(file + ".tmp", file, true);
        File.WriteAllLines(file + ".guids", PathToGuid.Select(kv => kv.Value + " " + kv.Key));
    }

    /// <summary>The Bundles directory for a picked folder (a Rust install root, its Bundles\ dir, or a dir below it).
    /// Unity installs only: a Ferrite install (data\content\*.fpack — see ClientLayout) has no readable GameManifest,
    /// so it resolves to null and callers explain that instead.</summary>
    public static string ResolveBundlesDir(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        folder = folder.TrimEnd('\\', '/');
        if (Directory.Exists(Path.Combine(folder, "Bundles", "shared"))) return Path.Combine(folder, "Bundles");
        if (Directory.Exists(Path.Combine(folder, "shared"))) return folder;
        var up = Path.GetDirectoryName(folder);
        if (up != null && Path.GetFileName(folder).Equals("shared", StringComparison.OrdinalIgnoreCase)) return up;
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.bundle", SearchOption.AllDirectories).Any() ? folder : null;
    }

    /// <summary>Steam build id + beta branch from an appmanifest_*.acf near the install, else the content.bundle date.</summary>
    public static (string build, string branch, DateTime date) DetectBuild(string bundlesDir)
    {
        string root = Path.GetDirectoryName(bundlesDir.TrimEnd('\\', '/'));
        var content = Path.Combine(bundlesDir, "shared", "content.bundle");
        DateTime date = File.Exists(content) ? File.GetLastWriteTimeUtc(content) : Directory.GetLastWriteTimeUtc(bundlesDir);
        var dirs = new List<string>();
        if (root != null)
        {
            dirs.Add(Path.Combine(root, "steamapps"));                                  // steamcmd force_install_dir
            var common = Path.GetDirectoryName(root);                                   // <lib>\steamapps\common\Rust
            if (common != null && Path.GetFileName(common).Equals("common", StringComparison.OrdinalIgnoreCase))
                dirs.Add(Path.GetDirectoryName(common));
        }
        string installName = root != null ? Path.GetFileName(root) : "";
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            foreach (var acf in Directory.EnumerateFiles(d, "appmanifest_*.acf"))
            {
                string txt;
                try { txt = File.ReadAllText(acf); } catch { continue; }
                string app = AcfValue(txt, "appid"), dir = AcfValue(txt, "installdir");
                if (app != "252490" && app != "258550" && !dir.Equals(installName, StringComparison.OrdinalIgnoreCase)) continue;
                string b = AcfValue(txt, "buildid");
                if (b.Length == 0) continue;
                return ("build " + b, AcfValue(txt, "BetaKey"), date);
            }
        }
        return ("bundles " + date.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), "", date);
    }

    static string AcfValue(string txt, string key)
    {
        var m = System.Text.RegularExpressions.Regex.Match(txt, "\"" + key + "\"\\s+\"([^\"]*)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }

    /// <summary>Signature of the bundle files the manifest lives in (name, size, timestamp) — cache key.</summary>
    public static string BundleSignature(string bundlesDir)
    {
        var sb = new System.Text.StringBuilder(bundlesDir.ToLowerInvariant()).Append(';');
        foreach (var f in Directory.EnumerateFiles(Path.Combine(bundlesDir, "shared"), "content.bundle*", SearchOption.TopDirectoryOnly).Append(Path.Combine(bundlesDir, "Bundles")))
            if (File.Exists(f)) { var fi = new FileInfo(f); sb.Append(fi.Name).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';'); }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())))[..24];
    }

    /// <summary>Reads the GameManifest from a Bundles folder (shared\content.bundle first, all non-texture bundles as fallback).
    /// With a cacheDir the result is cached per bundle signature, so a re-compare is instant.</summary>
    public static PoolSnapshot ReadFromBundles(string folder, string cacheDir = null, Action<string> log = null)
    {
        string dir = ResolveBundlesDir(folder) ?? throw new DirectoryNotFoundException($"no Rust Bundles folder at {folder}");
        var (build, branch, date) = DetectBuild(dir);
        string cache = null;
        if (cacheDir != null)
        {
            cache = Path.Combine(cacheDir, BundleSignature(dir) + ".txt");
            if (File.Exists(cache))
                try { var c = LoadFile(cache); if (c.Count > 0) { log?.Invoke($"[pooldiff] cached manifest {cache}"); return c; } } catch { }
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var am = new AssetsManager();
        System.Collections.Specialized.OrderedDictionary d = null;
        string content = Path.Combine(dir, "shared", "content.bundle");
        if (File.Exists(content)) { am.LoadFile(content); d = FindManifest(am); }
        if (d == null)
        {
            log?.Invoke("[pooldiff] GameManifest not in shared\\content.bundle — scanning every non-texture bundle");
            foreach (var b in Directory.EnumerateFiles(dir, "*.bundle", SearchOption.AllDirectories))
            {
                if (b.Contains("textures", StringComparison.OrdinalIgnoreCase) || b.Contains("audio", StringComparison.OrdinalIgnoreCase) || b.Equals(content, StringComparison.OrdinalIgnoreCase)) continue;
                try { am = new AssetsManager(); am.LoadFile(b); d = FindManifest(am); } catch { }
                if (d != null) break;
            }
        }
        if (d == null) throw new InvalidDataException($"no GameManifest found in {dir}");
        var s = FromManifest(d);
        s.Source = dir; s.Build = build; s.Branch = branch; s.Date = date;
        s.Label = Path.GetFileName(Path.GetDirectoryName(dir)) ?? dir;
        log?.Invoke($"[pooldiff] read GameManifest of {dir}: {s.Count} strings, {s.PathToGuid.Count} guids, {s.BuildLabel} in {sw.ElapsedMilliseconds} ms");
        if (cache != null) try { s.Save(cache); } catch (Exception ex) { log?.Invoke($"[pooldiff] cache write failed: {ex.Message}"); }
        return s;
    }

    /// <summary>The MonoBehaviour named "manifest" (GameManifest), found by peeking at names only.</summary>
    static System.Collections.Specialized.OrderedDictionary FindManifest(AssetsManager am)
    {
        foreach (var sf in am.assetsFileList)
        {
            if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != 114) continue;
                string nm;
                try
                {
                    var r = new ObjectReader(sf.reader, sf, info);
                    r.Reset();
                    r.Position += 28;   // m_GameObject(12) m_Enabled(1+3) m_Script(12)
                    nm = r.ReadAlignedString();
                }
                catch { continue; }
                if (nm != "manifest") continue;
                if (am.LoadObjectByPathID(sf, info.m_PathID) is not MonoBehaviour mb) continue;
                try { var d = mb.ToType(); if (d != null && d.Contains("pooledStrings")) return d; } catch { }
            }
        }
        return null;
    }

    static PoolSnapshot FromManifest(System.Collections.Specialized.OrderedDictionary d)
    {
        var s = new PoolSnapshot();
        if (d["pooledStrings"] is System.Collections.IList pooled)
            foreach (var o in pooled)
            {
                if (o is not System.Collections.Specialized.OrderedDictionary e || e["str"] is not string str || str.Length == 0) continue;
                try { s.Add(Convert.ToUInt32(e["hash"]), str); } catch { }
            }
        foreach (var key in new[] { "prefabProperties", "guidPaths" })
            if (d[key] is System.Collections.IList gp)
                foreach (var o in gp)
                    if (o is System.Collections.Specialized.OrderedDictionary g && g["guid"] is string gid && g["name"] is string gname && gid.Length > 0)
                        s.PathToGuid.TryAdd(gname, gid);
        return s;
    }
}

public enum PoolChange { Added, Removed, Moved, PathChanged, IdChanged }

/// <summary>One difference A→B. Moved = a prefab that disappeared from A and reappeared in B under a new path (and so a new id),
/// matched by its Unity guid (or a unique file name). PathChanged = same id, different path. IdChanged = same path, different id.</summary>
public sealed record PoolDiffEntry(PoolChange Kind, uint OldId, string OldPath, uint NewId, string NewPath, string Note);

public sealed class PoolDiff
{
    public PoolSnapshot A, B;
    public bool PrefabsOnly;
    public readonly List<PoolDiffEntry> Entries = new();
    public int CountOf(PoolChange k) => Entries.Count(e => e.Kind == k);
    public int Unchanged;

    public static bool IsPrefab(string p) => p != null && p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);

    public static PoolDiff Compare(PoolSnapshot a, PoolSnapshot b, bool prefabsOnly = true)
    {
        var diff = new PoolDiff { A = a, B = b, PrefabsOnly = prefabsOnly };
        bool Keep(string p) => !prefabsOnly || IsPrefab(p);
        var removed = new List<(uint id, string path)>();
        var added = new List<(uint id, string path)>();
        var pathHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, pa) in a.IdToPath)
        {
            if (!Keep(pa)) continue;
            if (b.IdToPath.TryGetValue(id, out var pb))
            {
                if (string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase)) { diff.Unchanged++; continue; }
                diff.Entries.Add(new(PoolChange.PathChanged, id, pa, id, pb, "same id, new path"));
                continue;
            }
            if (b.PathToId.TryGetValue(pa, out var nid))
            {
                diff.Entries.Add(new(PoolChange.IdChanged, id, pa, nid, b.IdToPath[nid], "same path, new id"));
                pathHandled.Add(pa);
                continue;
            }
            removed.Add((id, pa));
        }
        foreach (var (id, pb) in b.IdToPath)
        {
            if (!Keep(pb) || a.IdToPath.ContainsKey(id) || pathHandled.Contains(pb) || a.PathToId.ContainsKey(pb)) continue;
            added.Add((id, pb));
        }
        // Moved: removed-in-A + added-in-B pairs sharing a Unity guid (Unity keeps the guid when an asset is moved/renamed),
        // else a file name that is unique among both the removed and the added sets.
        var addedByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < added.Count; i++)
            if (b.PathToGuid.TryGetValue(added[i].path, out var g)) addedByGuid.TryAdd(g, i);
        var used = new bool[added.Count];
        var stillRemoved = new List<(uint id, string path)>();
        foreach (var r in removed)
        {
            if (a.PathToGuid.TryGetValue(r.path, out var g) && addedByGuid.TryGetValue(g, out int i) && !used[i])
            {
                used[i] = true;
                diff.Entries.Add(new(PoolChange.Moved, r.id, r.path, added[i].id, added[i].path, "same guid"));
            }
            else stillRemoved.Add(r);
        }
        static string Name(string p) => Path.GetFileName(p).ToLowerInvariant();
        var remByName = stillRemoved.GroupBy(r => Name(r.path)).Where(gr => gr.Count() == 1).ToDictionary(gr => gr.Key, gr => gr.First());
        var addByName = Enumerable.Range(0, added.Count).Where(i => !used[i]).GroupBy(i => Name(added[i].path))
            .Where(gr => gr.Count() == 1).ToDictionary(gr => gr.Key, gr => gr.First());
        foreach (var r in stillRemoved)
        {
            if (remByName.ContainsKey(Name(r.path)) && addByName.TryGetValue(Name(r.path), out int i))
            {
                used[i] = true;
                diff.Entries.Add(new(PoolChange.Moved, r.id, r.path, added[i].id, added[i].path, "same file name"));
            }
            else diff.Entries.Add(new(PoolChange.Removed, r.id, r.path, 0, "", ""));
        }
        for (int i = 0; i < added.Count; i++)
            if (!used[i]) diff.Entries.Add(new(PoolChange.Added, 0, "", added[i].id, added[i].path, ""));
        diff.Entries.Sort((x, y) => x.Kind != y.Kind ? x.Kind.CompareTo(y.Kind)
            : string.Compare(x.OldPath.Length > 0 ? x.OldPath : x.NewPath, y.OldPath.Length > 0 ? y.OldPath : y.NewPath, StringComparison.OrdinalIgnoreCase));
        return diff;
    }

    /// <summary>Entries touching any of the given (map) prefab ids, on either side.</summary>
    public IEnumerable<PoolDiffEntry> Touching(ISet<uint> ids) =>
        Entries.Where(e => (e.Kind != PoolChange.Added && ids.Contains(e.OldId)) || (e.Kind != PoolChange.Removed && ids.Contains(e.NewId)));

    public string Summary() =>
        $"{A.Label} [{A.BuildLabel}] {A.Count} → {B.Label} [{B.BuildLabel}] {B.Count}: +{CountOf(PoolChange.Added)} added, " +
        $"-{CountOf(PoolChange.Removed)} removed, {CountOf(PoolChange.Moved)} moved, {CountOf(PoolChange.PathChanged)} same-id/new-path, " +
        $"{CountOf(PoolChange.IdChanged)} same-path/new-id, {Unchanged} unchanged" + (PrefabsOnly ? " (prefabs)" : " (all pooled strings)");

    static string Csv(string s) => s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    public static string ToCsv(IEnumerable<PoolDiffEntry> rows, ISet<uint> mapIds = null)
    {
        var sb = new System.Text.StringBuilder("change,old_id,old_path,new_id,new_path,note" + (mapIds != null ? ",used_by_map" : "") + "\n");
        foreach (var e in rows)
        {
            sb.Append(e.Kind).Append(',').Append(e.OldId == 0 && e.Kind == PoolChange.Added ? "" : e.OldId.ToString()).Append(',').Append(Csv(e.OldPath)).Append(',')
              .Append(e.Kind == PoolChange.Removed ? "" : e.NewId.ToString()).Append(',').Append(Csv(e.NewPath)).Append(',').Append(Csv(e.Note));
            if (mapIds != null) sb.Append(',').Append(mapIds.Contains(e.OldId) || mapIds.Contains(e.NewId) ? "yes" : "");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string ToText(IEnumerable<PoolDiffEntry> rows, string header, ISet<uint> mapIds = null)
    {
        var sb = new System.Text.StringBuilder(header).Append('\n');
        foreach (var grp in rows.GroupBy(e => e.Kind))
        {
            sb.Append('\n').Append("== ").Append(grp.Key).Append(" (").Append(grp.Count()).Append(") ==\n");
            foreach (var e in grp) sb.Append(Line(e, mapIds)).Append('\n');
        }
        return sb.ToString();
    }

    public static string Line(PoolDiffEntry e, ISet<uint> mapIds = null)
    {
        string map = mapIds != null && (mapIds.Contains(e.OldId) || mapIds.Contains(e.NewId)) ? " [MAP]" : "";
        return e.Kind switch
        {
            PoolChange.Added => $"+ {e.NewId}  {e.NewPath}{map}",
            PoolChange.Removed => $"- {e.OldId}  {e.OldPath}{map}",
            _ => $"~ {e.OldId}  {e.OldPath}\n     → {e.NewId}  {e.NewPath}  ({e.Note}){map}",
        };
    }
}

/// <summary>Persistent record of every prefab id → path ever seen (first/last seen build), so the editor can warn
/// when the current game no longer has an id (removed / moved) or an id's path changed.
/// File: tab-separated "id path firstBuild firstDate lastBuild lastDate removedBuild removedDate previousPaths".</summary>
public sealed class PrefabIdHistory
{
    public sealed class Entry
    {
        public uint Id; public string Path = "";
        public string FirstBuild = "", LastBuild = "", RemovedBuild = "";
        public DateTime FirstDate, LastDate, RemovedDate;
        public List<string> PrevPaths = new();
        public bool Removed => RemovedBuild.Length > 0;
    }

    public sealed class UpdateResult
    {
        public bool FirstRun; public string Build = "";
        public readonly List<Entry> NewlyRemoved = new(), Returned = new();
        public readonly List<(Entry e, string oldPath)> PathChanged = new();
        public int Added;
        public bool HasWarnings => NewlyRemoved.Count > 0 || PathChanged.Count > 0;
        public override string ToString() => FirstRun ? $"history started ({Added} prefab ids, {Build})"
            : $"{Build}: +{Added} new, {NewlyRemoved.Count} removed, {PathChanged.Count} path changed, {Returned.Count} returned";
    }

    public readonly Dictionary<uint, Entry> Entries = new();
    public string CurrentBuild = "";
    public readonly List<string> Builds = new();   // "build<TAB>date<TAB>count" log, one line per distinct build seen
    public int Count => Entries.Count;
    public Entry Get(uint id) => Entries.TryGetValue(id, out var e) ? e : null;

    static string D(DateTime d) => d == default ? "" : d.ToString("yyyy-MM-dd");
    static DateTime P(string s) => DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) ? d : default;

    public static PrefabIdHistory Load(string file)
    {
        var h = new PrefabIdHistory();
        if (!File.Exists(file)) return h;
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith("#build\t")) { h.Builds.Add(line[7..]); continue; }
            if (line.StartsWith("#current\t")) { h.CurrentBuild = line[9..]; continue; }
            if (line.Length == 0 || line[0] == '#') continue;
            var f = line.Split('\t');
            if (f.Length < 6 || !uint.TryParse(f[0], out uint id)) continue;
            var e = new Entry { Id = id, Path = f[1], FirstBuild = f[2], FirstDate = P(f[3]), LastBuild = f[4], LastDate = P(f[5]) };
            if (f.Length > 7) { e.RemovedBuild = f[6]; e.RemovedDate = P(f[7]); }
            if (f.Length > 8 && f[8].Length > 0) e.PrevPaths.AddRange(f[8].Split('|'));
            h.Entries[id] = e;
        }
        return h;
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file)));
        var lines = new List<string> { "# RustBuild prefab id history: id, path, first seen build/date, last seen build/date, removed build/date, previous paths",
            "#current\t" + CurrentBuild };
        lines.AddRange(Builds.Select(b => "#build\t" + b));
        foreach (var e in Entries.Values.OrderBy(e => e.Path, StringComparer.Ordinal))
            lines.Add($"{e.Id}\t{e.Path}\t{e.FirstBuild}\t{D(e.FirstDate)}\t{e.LastBuild}\t{D(e.LastDate)}\t{e.RemovedBuild}\t{D(e.RemovedDate)}\t{string.Join("|", e.PrevPaths)}");
        File.WriteAllLines(file + ".tmp", lines);
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>Merge the current build's prefab ids. Returns what changed since the previously recorded build;
    /// Changed is false when nothing needs saving (same build re-opened).</summary>
    public UpdateResult Update(PoolSnapshot cur, DateTime now, out bool changed)
    {
        var r = new UpdateResult { FirstRun = Entries.Count == 0, Build = cur.BuildLabel };
        changed = false;
        string build = cur.BuildLabel;
        bool newBuild = build != CurrentBuild;
        var seen = new HashSet<uint>();
        foreach (var (id, path) in cur.IdToPath)
        {
            if (!PoolDiff.IsPrefab(path)) continue;
            seen.Add(id);
            if (!Entries.TryGetValue(id, out var e))
            {
                Entries[id] = new Entry { Id = id, Path = path, FirstBuild = build, FirstDate = now, LastBuild = build, LastDate = now };
                r.Added++; changed = true;
                continue;
            }
            if (e.Removed) { e.RemovedBuild = ""; e.RemovedDate = default; r.Returned.Add(e); changed = true; }
            if (!string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                r.PathChanged.Add((e, e.Path));
                e.PrevPaths.Remove(path);
                e.PrevPaths.Add(e.Path);
                e.Path = path; changed = true;
            }
            if (e.LastBuild != build) { e.LastBuild = build; e.LastDate = now; changed = true; }
        }
        foreach (var e in Entries.Values)
            if (!e.Removed && !seen.Contains(e.Id)) { e.RemovedBuild = build; e.RemovedDate = now; r.NewlyRemoved.Add(e); changed = true; }
        if (newBuild) { CurrentBuild = build; Builds.Add($"{build}\t{D(now)}\t{seen.Count}"); changed = true; }
        return r;
    }

    public static string NameOf(string path) => string.IsNullOrEmpty(path) ? "unknown_name" : System.IO.Path.GetFileNameWithoutExtension(path);

    /// <summary>Human-readable status of an id the current game does not have: what it was and when it was last seen.</summary>
    public string Describe(uint id)
    {
        var e = Get(id);
        if (e == null) return $"{id}  unknown_name  (never seen in any recorded game build)";
        string s = $"{id}  {NameOf(e.Path)}  {e.Path}  — last seen {e.LastBuild} {D(e.LastDate)}";
        if (e.Removed) s += $", gone since {e.RemovedBuild} {D(e.RemovedDate)}";
        if (e.PrevPaths.Count > 0) s += $", earlier paths: {string.Join(", ", e.PrevPaths)}";
        return s;
    }
}
