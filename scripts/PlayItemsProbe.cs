using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Verifier helper (eval): what a prefab carries for play-mode interaction — root scripts, loot fields, colliders, IO entities
// and their in-prefab wiring (IORef.ioEnt) — read straight from the bundles.
public partial class Main
{

    static string Fmt(object o)
    {
        if (o == null) return "null";
        if (o is System.Collections.IDictionary d) return "{" + string.Join(",", d.Keys.Cast<object>().Select(k => $"{k}={Fmt(d[k])}")) + "}";
        if (o is System.Collections.IList l) return "[" + string.Join(",", l.Cast<object>().Take(8).Select(Fmt)) + (l.Count > 8 ? $",…{l.Count}" : "") + "]";
        return o.ToString();
    }
}
