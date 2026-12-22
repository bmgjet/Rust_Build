using System.Collections.Generic;

namespace RustBuild;

// Per-prefab answers for the timers that look at every placed prefab (boombox labels, monument list, animal labels, locks).
// A loaded map has 20,000-60,000 instances but only a few thousand different prefab paths, and the path strings come from
// the string pool, so the same string objects recur: each answer is cached per path STRING OBJECT (reference identity, no
// hashing of a 70-character path per instance). An answer depends only on the text of the path, never on the instance, so
// an entry never goes stale; a second string object with the same text only gets its own entry. The scans ask the path
// first and touch the Godot node (interop) only for the few instances that match.
public partial class Main
{
    sealed class IkRefCmp : IEqualityComparer<string>
    {
        public bool Equals(string a, string b) => ReferenceEquals(a, b);
        public int GetHashCode(string s) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(s);
    }
    const int IkCacheMax = 100000;   // new placements may each carry their own path string: start over rather than grow without end
    static readonly IkRefCmp IkCmp = new();
    readonly Dictionary<string, byte> _ikLock = new(IkCmp), _ikAni = new(IkCmp), _ikMon = new(IkCmp), _ikBb = new(IkCmp);

    static void IkPut(Dictionary<string, byte> d, string p, byte v) { if (d.Count >= IkCacheMax) d.Clear(); d[p] = v; }

    // DoorLocks.cs LockKind: 0 = not a lock, 1 = key lock, 2 = code lock
    int IkLockKind(string p)
    {
        if (p == null) return 0;
        if (_ikLock.TryGetValue(p, out var k)) return k;
        k = (byte)LockKind(p);
        IkPut(_ikLock, p, k);
        return k;
    }

    // Animals.cs IsAniPath
    bool IkIsAni(string p)
    {
        if (p == null) return false;
        if (_ikAni.TryGetValue(p, out var k)) return k != 0;
        k = IsAniPath(p) ? (byte)1 : (byte)0;
        IkPut(_ikAni, p, k);
        return k != 0;
    }

    // MonumentMap.cs ScanMonuments: 1 = monument marker, 2 = monument with a map name (MapRender.cs MonumentMapName, which
    // keeps its answer per path for the whole session), 0 = neither
    int IkMonKind(string p)
    {
        if (p == null) return 0;
        if (_ikMon.TryGetValue(p, out var k)) return k;
        k = IsMonumentMarker(p) ? (byte)1 : MonumentMapName(p) != null ? (byte)2 : (byte)0;
        IkPut(_ikMon, p, k);
        return k;
    }

    // BoomboxStations.cs BbKindOfPath(p).kind: 1 = boombox, 2 = connected speaker, 0 = other. The first look at a prefab
    // reads its components from the bundles, so the caller hands in how many first looks it allows:
    // -1 = not known yet and none left (the caller then tests the node first, as before, and asks BbKind only if it must).
    int IkBbKind(string p, ref int firstLooks)
    {
        if (string.IsNullOrEmpty(p) || bundles == null) return 0;   // BbKindOfPath answers 0 for these and keeps nothing
        if (_ikBb.TryGetValue(p, out var k)) return k;
        if (_bbKindCache.TryGetValue(p, out var t)) k = (byte)t.kind;   // known by its text: no bundle work
        else
        {
            if (firstLooks <= 0) return -1;
            firstLooks--;
            k = (byte)BbKindOfPath(p).kind;
        }
        IkPut(_ikBb, p, k);
        return k;
    }
}
