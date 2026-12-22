using Godot;
using System.Collections.Generic;
using System.Linq;
using AssetStudio;
using ASMMat = AssetStudio.Material;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Node = Godot.Node;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Unity materials keep the saved properties of every shader they were ever switched from; only the active shader decides
// which are read. The colour pickers used to take whichever of _Color / _TintColor / _BaseColor / _AlbedoColor came last,
// so a Standard-shader material with a leftover particle _TintColor was tinted by it (red hoodie drawn blue). The colour
// now follows the shader's declared properties (ShaderInfo reads them without loading the compiled programs); materials
// whose shader can't be resolved keep the old pick.
public partial class Main
{
    static int MaterialTintMode = 3;   // bit 1: generic material colour follows the shader, bit 2: particle / flare tint, bit 4: foliage untinted
    static readonly string[] BaseColorProps = { "_color", "_tintcolor", "_basecolor", "_albedocolor" };

    static ShaderInfo MatShaderInfo(ASMMat um) => um == null ? null : FerriteShaderInfo(um) ?? (um.m_Shader == null ? null : ShaderInfo.Get(um.m_Shader));   // FerriteAssets.cs: bridged materials declare the RenderMaterial's properties

    // Rust's foliage shader (_BaseColorMap + _TintColor1/2 tint system): its _BaseColor is not a plain albedo multiplier —
    // multiplied in, tree LOD3 / billboard cards came out 3x darker than LOD0 and grass near black.
    static bool IsFoliageShader(ShaderInfo si) => si.Declares("_TintColor1") && si.Declares("_BaseColor");

    // GetMaterial: is this saved colour (lower-case key) the base colour the shader multiplies in? Rust's decal shader
    // tints with _DiffuseTint (its _Color is a leftover).
    static bool BaseColorUsed(ASMMat um, string key)
    {
        bool legacy = System.Array.IndexOf(BaseColorProps, key) >= 0;
        if ((MaterialTintMode & 1) == 0) return legacy;
        var si = MatShaderInfo(um);
        if (si == null) return legacy;
        if (IsFoliageShader(si)) return (MaterialTintMode & 4) == 0 && legacy;
        return (legacy || key == "_diffusetint") && si.Declares(key);
    }

    // MatColor for particle / flare materials, ignoring a property the shader doesn't declare.
    static bool MatColorUsed(ASMMat um, string key, out Color c)
    {
        if (!MatColor(um, key, out c)) return false;
        if ((MaterialTintMode & 2) == 0) return true;
        var si = MatShaderInfo(um);
        if (si == null || si.Declares(key)) return true;
        c = Colors.White;
        return false;
    }

    // old (last of the four) vs new (last declared) pick for the report
    static (string oldP, Color oldC, string newP, Color newC, ShaderInfo si) MaterialTintPick(ASMMat um)
    {
        string oldP = null, newP = null; Color oldC = Colors.White, newC = Colors.White;
        var si = MatShaderInfo(um);
        var cs = um.m_SavedProperties?.m_Colors;
        if (cs != null)
            foreach (var kv in cs)
            {
                string n = kv.Key.ToLowerInvariant();
                var c = new Color(kv.Value.R, kv.Value.G, kv.Value.B, 1f);
                if (System.Array.IndexOf(BaseColorProps, n) >= 0) { oldP = kv.Key; oldC = c; }
                if (BaseColorUsed(um, n)) { newP = kv.Key; newC = c; }
            }
        return (oldP, oldC, newP, newC, si);
    }

    static float ColDiff(Color a, Color b) => System.Math.Max(System.Math.Abs(a.R - b.R), System.Math.Max(System.Math.Abs(a.G - b.G), System.Math.Abs(a.B - b.B)));
    static string C3(Color c) => $"({c.R:0.##},{c.G:0.##},{c.B:0.##})";

    readonly List<(string path, Vector3 pos, float radius, Node3D node, Inst ins)> _materialTintItems = new();

    // mean sRGB colour of the pixels with alpha > 0.5 (leaf cards: the transparent background is arbitrary), small mip
    Vector3 MaterialTintOpaqueMean(AssetStudio.Texture2D t2)
    {
        try
        {
            byte[] data = t2.image_data?.GetData();
            int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = System.Math.Max(1, t2.m_MipCount);
            if (data == null || DdsBuilder.Classify(fmt) != DdsBuilder.Kind.Compressed) return new Vector3(-1, -1, -1);
            DdsBuilder.SkipMipsTo(64, fmt, ref w, ref h, ref mips, ref data);
            var dds = DdsBuilder.BuildCompressed(w, h, 1, fmt, data);
            var img = new Image();
            if (dds == null || DdsLoad(img, dds) != Error.Ok) return new Vector3(-1, -1, -1);
            if (img.IsCompressed()) img.Decompress();
            if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
            var px = img.GetData();
            double r = 0, g = 0, b = 0; int n = 0;
            for (int i = 0; i + 3 < px.Length && i < w * h * 4; i += 4)
                if (px[i + 3] > 127) { r += SrgbToLin(px[i] / 255f); g += SrgbToLin(px[i + 1] / 255f); b += SrgbToLin(px[i + 2] / 255f); n++; }
            return n == 0 ? new Vector3(-1, -1, -1) : new Vector3(LinToSrgb((float)(r / n)), LinToSrgb((float)(g / n)), LinToSrgb((float)(b / n)));
        }
        catch { return new Vector3(-1, -1, -1); }
    }

    void MaterialTintClearCaches()
    {
        matCache.Clear(); _biomeMatCache.Clear(); _fxSpecs.Clear(); _ofClothCache.Clear(); _foliageBackMats.Clear(); _bodyMatByUnity.Clear();
    }

    // Prefab paths that use a material: walks the placed test items' meshes (StandardMaterial3D → _matSrc, others by name).
    Dictionary<string, HashSet<string>> MaterialTintMatUsers()
    {
        var users = new Dictionary<string, HashSet<string>>();
        void Walk(Node n, string path)
        {
            if (n is MeshInstance3D mi && mi.Mesh != null)
                for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
                {
                    var m = mi.GetSurfaceOverrideMaterial(s) ?? mi.Mesh.SurfaceGetMaterial(s);
                    if (m == null) continue;
                    string name = m is StandardMaterial3D sm && _matSrc.TryGetValue(sm, out var um) ? um.m_Name : m.ResourceName;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!users.TryGetValue(name, out var set)) users[name] = set = new HashSet<string>();
                    set.Add(System.IO.Path.GetFileNameWithoutExtension(path));
                }
            foreach (var c in n.GetChildren()) Walk(c, path);
        }
        foreach (var it in _materialTintItems) if (GodotObject.IsInstanceValid(it.node)) Walk(it.node, it.path);
        return users;
    }

    string MaterialTintPlace(List<string> paths)
    {
        float half = _heightSize * 0.5f, margin = 30f, gap = 6f, x = -half + margin, z = -half + margin, rowDepth = 0f;
        int placed = 0;
        foreach (var path in paths)
        {
            var go = ResolveDataGo(path);
            Node3D node = go != null ? PlacePrefabXf(go, path, GTransform.Identity) : null;
            if (node == null) continue;
            var bb = LocalBounds(node);
            float w = System.Math.Clamp(bb.Size.X, 3f, 400f), d = System.Math.Clamp(bb.Size.Z, 3f, 400f);
            if (x + w > half - margin) { x = -half + margin; z += rowDepth + gap; rowDepth = 0f; }
            if (z + d > half - margin) { node.QueueFree(); break; }
            float cx = x - bb.Position.X, cz = z - bb.Position.Z;
            node.Transform = new GTransform(Basis.Identity, new Vector3(cx, SampleTerrain(cx, cz), cz));
            world.AddChild(node);
            uint id = pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u);
            var ins = new Inst { Node = node, Id = id, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins); _newPlacements.Add(path);
            var center = node.Transform * (bb.Position + bb.Size * 0.5f);
            _materialTintItems.Add((path, center, System.Math.Max(4f, bb.Size.Length() * 0.5f), node, ins));
            x += w + gap; rowDepth = System.Math.Max(rowDepth, d);
            placed++;
        }
        return $"placed={placed} of {paths.Count}";
    }

    void MaterialTintRemove()
    {
        foreach (var it in _materialTintItems)
        {
            instances.Remove(it.ins); _newPlacements.Remove(it.path);
            if (GodotObject.IsInstanceValid(it.node)) { it.node.GetParent()?.RemoveChild(it.node); it.node.QueueFree(); }
        }
        _materialTintItems.Clear();
    }

}
