using System.Linq;
using System.Text;
using RustWorldGen.Data;
using UnityEngine;

namespace RustWorldGen
{
    /// <summary>
    /// Debug helper for porting work: builds a prefab template exactly as generation does and describes the
    /// bound components (ported vs raw SerializedComponent) and the pre-processed PrefabAttributes.
    /// </summary>
    public static class PrefabInspector
    {
        public static string Describe(IPrefabSource src, string path)
        {
            WorldGenContext.Source = src;
            StringPool.Clear();
            GameManager.server = new GameManager();
            PrefabAttribute.server = new PrefabAttribute.Library(false, true);
            var sb = new StringBuilder();
            GameObject go = GameManager.server.FindPrefab(path);
            if (go == null) return "prefab not found: " + path;
            uint id = StringPool.Get(path);
            sb.AppendLine($"{path} (id {id})");
            Dump(go.transform, 1, sb);
            sb.AppendLine("attributes:");
            foreach (var a in PrefabAttribute.server.Find(id, warmup: false).All())
            {
                sb.AppendLine($"  {a.GetType().Name} @ {a.hierachyName}: worldPos {a.worldPosition.ToString("0.##")} worldRot {a.worldRotation.eulerAngles.ToString("0.#")}");
                sb.AppendLine("      " + Fields(a));
            }
            foreach (var c in go.GetComponentsInChildren<Component>(true))
                if (!(c is Transform) && !(c is SerializedComponent) && !(c is Collider))
                    sb.AppendLine($"  component {c.GetType().Name} @ {c.name}: {Fields(c)}");
            return sb.ToString();
        }

        /// <summary>Bound serialized field values (short form).</summary>
        public static string Fields(object o)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var kv in FieldBinder.SerializableFields(o.GetType()))
            {
                object v = kv.Value.GetValue(o);
                string s = v switch
                {
                    null => "null",
                    IResourceRefShim r => (string)r.GetType().GetField("guid").GetValue(r) is string g && g.Length > 0 ? "ref(" + (r.GetType().GetField("path").GetValue(r) ?? g) + ")" : "ref()",
                    System.Collections.ICollection col => $"[{col.Count}]",
                    UnityEngine.Object uo => uo.GetType().Name + ":" + uo.name,
                    _ => System.Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
                };
                if (s.Length > 60) s = s.Substring(0, 60) + "…";
                parts.Add(kv.Key + "=" + s);
            }
            return string.Join("; ", parts);
        }

        static void Dump(Transform t, int depth, StringBuilder sb)
        {
            if (depth > 6) return;
            var comps = t.gameObject.GetComponents<Component>().Where(c => !(c is Transform))
                .Select(c => c is SerializedComponent s ? "~" + s.Type : c.GetType().Name);
            string line = string.Join(", ", comps);
            if (line.Length > 0 || depth <= 2)
                sb.AppendLine($"{new string(' ', depth * 2)}{t.name} [{line}]");
            for (int i = 0; i < t.childCount; i++) Dump(t.GetChild(i), depth + 1, sb);
        }
    }
}
