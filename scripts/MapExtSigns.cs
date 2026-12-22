using Godot;
using AssetStudio;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;
using UTransform = AssetStudio.Transform;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Node = Godot.Node;
using Vector4 = Godot.Vector4;

namespace RustBuild;

// What the game lets a player paint (ISignage): Signage (+ NeonSign, SpinnerWheel, ReactiveTarget…), PhotoFrame (+ frames) and
// CarvablePumpkin. Each lists MeshPaintableSource components (client side): texWidth/texHeight = the texture the game makes
// (multi-texture signs copy source 0's size to the others, Signage.PreProcess), replacementTextureName = the material slot the
// texture goes into (_DecalTexture), applyToAllRenderers = every renderer under the entity, else the source's own renderers +
// extraRenderers. Read from the client bundles, so every size is the game's own.
public partial class Main
{
    static readonly HashSet<string> SignageClasses = new() { "Signage", "NeonSign", "SpinnerWheel", "BigWheelGame", "ReactiveTarget", "PaintableReactiveTarget", "CarvablePumpkin" };
    static readonly HashSet<string> PhotoFrameClasses = new() { "PhotoFrame", "FlagTogglePhotoFrame", "OrnateFrame", "ShutterFrame" };

    sealed class PaintSource { public GameObject Go; public int W, H; public string Prop = "_DecalTexture"; public Vector4 UvRange = new(0, 0, 1, 1); public bool All = true; public List<long> Extra = new(); public List<long> Ignore = new(); public string Cls; }
    sealed class PaintInfo { public string Cls; public List<PaintSource> Sources = new(); public int W => Sources.Count > 0 ? Sources[0].W : 0; public int H => Sources.Count > 0 ? Sources[0].H : 0; public bool Neon => Cls == "NeonSign"; public bool Frame => PhotoFrameClasses.Contains(Cls); }
    readonly Dictionary<string, PaintInfo> _paintInfoCache = new();

    static IDictionary MbFields(MonoBehaviour mb) { try { return mb.ToType() as IDictionary; } catch { return null; } }
    static T PPtrGet<T>(object o, SerializedFile sf) where T : AssetStudio.Object
    {
        if (o is not IDictionary d || !d.Contains("m_PathID")) return null;
        long pid = System.Convert.ToInt64(d["m_PathID"]); if (pid == 0) return null;
        return new PPtr<AssetStudio.Object>(System.Convert.ToInt32(d["m_FileID"]), pid, sf).TryGet(out var obj) ? obj as T : null;
    }
    static long PPtrId(object o) => o is IDictionary d && d.Contains("m_PathID") ? System.Convert.ToInt64(d["m_PathID"]) : 0;
    static string MbClass(MonoBehaviour mb) => mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : null;
    static float DF(IDictionary d, string k, float def) { try { return d != null && d.Contains(k) ? System.Convert.ToSingle(d[k]) : def; } catch { return def; } }

    // Paintable info of a prefab, null when the game does not let players paint it.
    PaintInfo PaintableInfo(string path)
    {
        if (string.IsNullOrEmpty(path) || bundles == null) return null;
        if (_paintInfoCache.TryGetValue(path, out var pi)) return pi;
        pi = null;
        try
        {
            var go = ResolveDataGo(path);
            go?.EnsureLinks();
            foreach (var cp in go?.m_Components ?? System.Array.Empty<PPtr<Component>>())
            {
                if (!cp.TryGet<AssetStudio.Object>(out var c) || c is not MonoBehaviour mb) continue;
                string cls = MbClass(mb);
                bool sg = cls != null && SignageClasses.Contains(cls), pf = cls != null && PhotoFrameClasses.Contains(cls);
                if (!sg && !pf) continue;
                var f = MbFields(mb);
                var refs = new List<object>();
                if (sg && f?["paintableSources"] is IList l) foreach (var x in l) refs.Add(x);
                if (pf && f != null && f.Contains("PaintableSource")) refs.Add(f["PaintableSource"]);
                pi = new PaintInfo { Cls = cls };
                foreach (var r in refs)
                {
                    var src = PPtrGet<MonoBehaviour>(r, mb.assetsFile);
                    var sf = src != null ? MbFields(src) : null;
                    if (sf == null) continue;
                    var ps = new PaintSource { Cls = MbClass(src), W = (int)DF(sf, "texWidth", 256), H = (int)DF(sf, "texHeight", 128) };
                    src.m_GameObject.TryGet(out ps.Go);
                    if (sf["replacementTextureName"] is string rn && rn.Length > 0) ps.Prop = rn;
                    if (sf["uvRange"] is IDictionary uv) ps.UvRange = new Vector4(DF(uv, "x", 0), DF(uv, "y", 0), DF(uv, "z", 1), DF(uv, "w", 1));
                    if (sf.Contains("applyToAllRenderers")) ps.All = System.Convert.ToBoolean(sf["applyToAllRenderers"]);
                    if (sf["extraRenderers"] is IList ex) foreach (var e in ex) { long id = PPtrId(e); if (id != 0) ps.Extra.Add(id); }
                    if (sf["ignoreRenderers"] is IList ig) foreach (var e in ig) { long id = PPtrId(e); if (id != 0) ps.Ignore.Add(id); }
                    pi.Sources.Add(ps);
                }
                for (int i = 1; i < pi.Sources.Count; i++) { pi.Sources[i].W = pi.Sources[0].W; pi.Sources[i].H = pi.Sources[0].H; }   // Signage.PreProcess
                if (pi.Sources.Count == 0) pi = null;
                break;
            }
        }
        catch (System.Exception ex) { GD.PrintErr($"[mapext] paint info failed {path}: {ex.Message}"); pi = null; }
        _paintInfoCache[path] = pi;
        return pi;
    }

}
