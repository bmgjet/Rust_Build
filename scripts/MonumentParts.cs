using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Monument part fidelity: diagnostics for prefab subtrees (inactive / disabled / LOD-skipped parts).
public partial class Main
{
    // Biome variants chosen for the instance being built that the prefab ships inactive (Rust enables them at runtime).
    readonly HashSet<long> _biomeVisKeep = new();
    int _debugForceBiome = -1;
















    static bool RayAabb(Godot.Aabb b, Vector3 o, Vector3 d, out float t)
    {
        float t0 = 0f, t1 = 1e9f; t = 0;
        for (int a = 0; a < 3; a++)
        {
            float inv = 1f / (System.Math.Abs(d[a]) < 1e-9f ? 1e-9f : d[a]);
            float n = (b.Position[a] - o[a]) * inv, f = (b.End[a] - o[a]) * inv;
            if (n > f) (n, f) = (f, n);
            t0 = System.Math.Max(t0, n); t1 = System.Math.Min(t1, f);
            if (t0 > t1) return false;
        }
        t = t0; return true;
    }


    static void DumpObj(object o, System.Text.StringBuilder sb, int d, MonoBehaviour mb)
    {
        if (d > 8 || sb.Length > 200000) return;
        if (o is System.Collections.IDictionary dict)
        {
            if (dict.Contains("m_PathID") && dict.Contains("m_FileID"))
            {
                long pid = System.Convert.ToInt64(dict["m_PathID"]); int fid = System.Convert.ToInt32(dict["m_FileID"]);
                string nm = "";
                if (pid != 0 && new PPtr<AssetStudio.Object>(fid, pid, mb.assetsFile).TryGet(out var obj))
                    nm = obj is GameObject g ? "GO " + g.m_Name : obj is Component cc && cc.m_GameObject.TryGet(out var cg) ? obj.GetType().Name + " of " + cg.m_Name : obj is NamedObject no ? obj.GetType().Name + " " + no.m_Name : obj.GetType().Name;
                sb.Append($" -> {fid}:{pid} {nm}\n");
                return;
            }
            sb.Append('\n');
            foreach (System.Collections.DictionaryEntry kv in dict)
            {
                string k = kv.Key.ToString();
                if (k == "m_GameObject" || k == "m_Script") continue;
                sb.Append(' ', d * 2).Append(k).Append(':');
                DumpObj(kv.Value, sb, d + 1, mb);
            }
        }
        else if (o is System.Collections.IList list && o is not string)
        {
            sb.Append($" [{list.Count}]\n");
            int i = 0;
            foreach (var e in list) { if (i >= 24) { sb.Append(' ', d * 2).Append("...\n"); break; } sb.Append(' ', d * 2).Append('#').Append(i++).Append(':'); DumpObj(e, sb, d + 1, mb); }
        }
        else sb.Append(' ').Append(o).Append('\n');
    }
}
