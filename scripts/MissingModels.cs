using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using GAABB = Godot.Aabb;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Prefabs that rendered nothing / only their magenta label: diagnostics + fixes.
public partial class Main
{





    static GAABB WorldBounds(Node3D root, out int meshes)
    {
        GAABB acc = default; bool any = false; int n = 0;
        void Walk(Node nd)
        {
            if (nd is MeshInstance3D mi && mi.Mesh != null && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
            {
                var b = mi.GlobalTransform * mi.Mesh.GetAabb();
                acc = any ? acc.Merge(b) : b; any = true; n++;
            }
            foreach (var c in nd.GetChildren()) Walk(c);
        }
        Walk(root);
        meshes = n;
        return any ? acc : new GAABB(root.GlobalPosition - Vector3.One, Vector3.One * 2);
    }
}

public partial class Main
{

}

public partial class Main
{
}

public partial class Main
{
}

public partial class Main
{
    // Without the server's spawner table (File ▸ Server Folder) spawner prefabs are empty client-side and only showed
    // their name. Guess the spawned prefab from the name the way Rust names them: "<x>spawner" / "<x>_spawner" spawns
    // "<x>" (trainbarricadespawner → trainbarricade, door_barricade_a_spawner → door_barricade_a, mine_cart_spawner →
    // minecart) and modding destructibles "barricade_door_a" spawn "door_barricade_a". Only unambiguous matches.
    Dictionary<string, List<string>> _poolByBase;
    string ClientSpawnerGuess(string path)
    {
        if (string.IsNullOrEmpty(path) || pool == null) return null;
        if (_poolByBase == null)
        {
            _poolByBase = new Dictionary<string, List<string>>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var p in pool.Paths)
            {
                if (!p.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase)) continue;
                string k = System.IO.Path.GetFileNameWithoutExtension(p).Trim();
                if (!_poolByBase.TryGetValue(k, out var l)) _poolByBase[k] = l = new List<string>();
                l.Add(p);
            }
        }
        string b = System.IO.Path.GetFileNameWithoutExtension(path).Trim(), dir = System.IO.Path.GetDirectoryName(path)?.Replace(System.IO.Path.DirectorySeparatorChar, '/');
        var cands = new List<string>();
        if (b.EndsWith("spawner", System.StringComparison.OrdinalIgnoreCase))
        {
            string s = b[..^7].TrimEnd('_', ' ', '-');
            if (s.Length > 2) { cands.Add(s); cands.Add(s.Replace("_", "")); }
        }
        else if (b.StartsWith("ai_spawner_", System.StringComparison.OrdinalIgnoreCase))   // modding/ai: ai_spawner_bear -> bear, ai_spawner_npc_full_lr300 -> scientistnpc_full_lr300
        {
            string s = b[11..];
            cands.Add(s); cands.Add("scientistnpc_" + s.Replace("npc_", "")); cands.Add("scientistnpc_" + s.Replace("scientist", ""));
        }
        else if (path.Contains("/modding/destructibles/", System.StringComparison.OrdinalIgnoreCase))
        {
            var t = b.Split('_');
            if (t.Length >= 2) { (t[0], t[1]) = (t[1], t[0]); cands.Add(string.Join("_", t)); }
        }
        foreach (var c in cands)
        {
            if (!_poolByBase.TryGetValue(c, out var hits)) continue;
            var ok = hits.Where(h => !h.Equals(path, System.StringComparison.OrdinalIgnoreCase) && !h.Contains(".item.", System.StringComparison.OrdinalIgnoreCase)).ToList();
            var same = ok.Where(h => System.IO.Path.GetDirectoryName(h)?.Replace(System.IO.Path.DirectorySeparatorChar, '/') == dir).ToList();
            if (same.Count == 1) return same[0];
            if (ok.Count == 1) return ok[0];
            var live = ok.Where(h => !h.Contains("static", System.StringComparison.OrdinalIgnoreCase)).ToList();   // entity over static prop copy
            if (live.Count == 1) return live[0];
        }
        return null;
    }


}
