extern alias wg;
using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Collections;
using System.Globalization;
using System.Text;
using WGData = wg::RustWorldGen.Data;

namespace RustBuild;

public partial class Main
{
    // World generation over a ferrite install: IPrefabSource on the ferrite packs. The generator
    // consumes plain data — a PrefabNode tree plus PrefabComponent field dictionaries in Unity
    // ToType() shape, which FieldBinder converts (it accepts every boxed form) — and ferrite cooks
    // the same Unity serialization, so this is a cooked-graph walk with the same field names.
    // Unity-only leftovers: custom GameObject tags (m_Tag is not cooked — everything reads
    // "Untagged"), builtin-primitive colliders (unity default resources are not cooked) and the
    // disk cache (the store already caches blobs). Textures decode top-down; TextureData wants
    // row 0 = bottom (Unity order), so the rows flip.
    public sealed class FerritePrefabSource : WGData.IPrefabSource
    {
        const int ClassTransform = 4, ClassRectTransform = 224, ClassMonoBehaviour = 114,
                  ClassMeshCollider = 64, ClassBoxCollider = 65, ClassSphereCollider = 135,
                  ClassCapsuleCollider = 136, ClassMeshRenderer = 23;
        const string AutospawnRoot = "assets/bundled/prefabs/autospawn/";

        readonly Main _m;
        readonly FerriteStore _store;
        readonly Action<string> _log;
        readonly Dictionary<string, string> _keyToPath = new(StringComparer.Ordinal);   // lowercased -> canonical ferrite path
        string[] _sortedKeys = System.Array.Empty<string>();
        readonly Dictionary<string, WGData.PrefabAsset> _prefabCache = new(StringComparer.Ordinal);
        readonly Dictionary<string, WGData.TextureData> _texCache = new(StringComparer.Ordinal);
        readonly Dictionary<string, uint> _idCache = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> _guidToPath = new(StringComparer.OrdinalIgnoreCase);
        readonly object _sync = new();
        PinnedBlob _poolPin;

        public FerritePrefabSource(Main owner, Action<string> log)
        {
            _m = owner ?? throw new ArgumentNullException(nameof(owner));
            _store = owner._ferrite ?? throw new ArgumentNullException(nameof(owner._ferrite));
            _log = log ?? (_ => { });
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var p in _store.ListPaths(CookedKind.Prefab))
                _keyToPath[p.ToLowerInvariant()] = p;
            var keys = new List<string>(_keyToPath.Keys);
            keys.Sort(StringComparer.Ordinal);
            _sortedKeys = keys.ToArray();
            try
            {
                if (_store.TryFindById(AssetId.StringPool, out var pp, out int pe))
                {
                    byte[] pb = _store.ReadBlob(pp, pe);
                    if (pb != null) _poolPin = _store.Pin(pb);
                }
            }
            catch (Exception ex) { _log($"[prefabs] string pool unreadable: {ex.Message}"); }
            _log($"[prefabs] ferrite source: {_keyToPath.Count} prefabs in {sw.ElapsedMilliseconds} ms");
        }

        // ---------------------------------------------------------------- IPrefabSource

        public IReadOnlyList<string> PrefabsInFolder(string folder)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(folder)) return result;
            foreach (var raw in folder.Split(','))
            {
                string f = raw.Trim().Replace('\\', '/').Trim('/').ToLowerInvariant();
                if (f.Length == 0) continue;
                string prefix = f.StartsWith("assets/", StringComparison.Ordinal) ? f + "/" : AutospawnRoot + f + "/";
                // _sortedKeys is ordinal-sorted: binary search the first key >= prefix, then walk while it matches
                int lo = System.Array.BinarySearch(_sortedKeys, prefix, StringComparer.Ordinal);
                if (lo < 0) lo = ~lo;
                for (int i = lo; i < _sortedKeys.Length && _sortedKeys[i].StartsWith(prefix, StringComparison.Ordinal); i++)
                    result.Add(_sortedKeys[i]);
            }
            return result;
        }

        public WGData.PrefabAsset Load(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string key = NormalizePath(path);
            lock (_sync) { if (_prefabCache.TryGetValue(key, out var cached)) return cached; }
            WGData.PrefabAsset asset = null;
            if (_keyToPath.TryGetValue(key, out var fp))
            {
                try { asset = ConvertPrefab(key, fp); }
                catch (Exception ex) { _log($"[prefabs] {path}: {ex.Message}"); }
            }
            lock (_sync) _prefabCache[key] = asset;
            return asset;
        }

        public WGData.TextureData LoadTexture(object textureField)
        {
            string key = TextureKey(textureField);
            if (key == null) return null;
            lock (_sync) { if (_texCache.TryGetValue(key, out var cached)) return cached; }
            WGData.TextureData tex = null;
            try { tex = DecodeTexture(key); }
            catch (Exception ex) { _log($"[prefabs] texture {key}: {ex.Message}"); }
            lock (_sync) _texCache[key] = tex;
            return tex;
        }

        public unsafe uint Id(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            uint id = 0;
            lock (_sync) { if (_idCache.TryGetValue(path, out id)) return id; }
            var pin = _poolPin;
            if (pin != null)
            {
                try
                {
                    if (StringPoolView.TryOpen(pin.Pointer, pin.Length, out var pool) && pool.IsValid)
                    {
                        // the generator passes lowercased keys; the pool stores canonical ferrite casing
                        if (!pool.TryGetId(path, out id) && _keyToPath.TryGetValue(path.ToLowerInvariant(), out var canon))
                            pool.TryGetId(canon, out id);
                    }
                }
                catch { }
            }
            lock (_sync) _idCache[path] = id;
            return id;
        }

        public string GuidToPath(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            string p;
            lock (_sync) { if (_guidToPath.TryGetValue(guid, out p)) return p; }
            if (AssetGuid.TryParse(guid, out var g) && !g.IsEmpty)
                p = _m.FerritePathByGuid(g);
            lock (_sync) _guidToPath[guid] = p;
            return p;
        }

        static string NormalizePath(string p) => p.Trim().Replace('\\', '/').ToLowerInvariant();

        // ---------------------------------------------------------------- conversion

        sealed class Fctx
        {
            public readonly Dictionary<int, string> NodePaths = new();        // GameObject object index -> node path
            public readonly Dictionary<int, string> TransformNodes = new();   // Transform object index -> its GameObject's node path
            public readonly Dictionary<int, (string node, int index)> Components = new();
            public readonly List<(WGData.PrefabNode node, List<int> comps)> Pending = new();
        }

        unsafe WGData.PrefabAsset ConvertPrefab(string key, string path)
        {
            if (!_store.TryFindPath(path, out var pack, out int entry)) return null;
            byte[] blob = _store.ReadBlob(pack, entry);
            if (blob == null) return null;
            using var pin = _store.Pin(blob);
            if (!CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) return null;
            var ctx = new Fctx();
            var roots = ca.Roots;
            WGData.PrefabNode root = null;
            for (int r = 0; r < roots.Length; r++)
            {
                int go = roots[r];
                if ((ca.Object(go).Flags & CookedObjectFlags.GameObject) == 0) continue;
                root = BuildNode(ca, ctx, go, "");
                break;   // prefabs build from their first root (the engine's BuildPlan does the same)
            }
            if (root == null) return null;
            // some prefabs (harbours, …) keep the place they were edited at; the game spawns a prefab from its origin
            root.LocalPosition = new float[3]; root.LocalRotation = new float[] { 0f, 0f, 0f, 1f };
            foreach (var (node, comps) in ctx.Pending)
                foreach (int co in comps)
                    node.Components.Add(ConvertComponent(ca, ctx, co));
            return new WGData.PrefabAsset { Path = key, Id = Id(path), Root = root };
        }

        unsafe WGData.PrefabNode BuildNode(CookedAsset ca, Fctx ctx, int go, string nodePath)
        {
            var gf = ca.FieldsOf(go);
            var node = new WGData.PrefabNode
            {
                Name = Main.FerriteText(ca, gf, "m_Name"u8) ?? "",
                Layer = FieldInt(gf, "m_Layer"u8),
                Tag = "Untagged",   // m_Tag is not cooked
                Active = Main.FerriteFieldBool(ca, gf, "m_IsActive"u8, true),
            };
            ctx.NodePaths[go] = nodePath;
            var comps = ca.ComponentsOf(go);
            var pending = new List<int>();
            int transformObj = -1;
            for (int c = 0; c < comps.Length; c++)
            {
                int co = comps[c];
                var ob = ca.Object(co);
                if ((ob.Flags & CookedObjectFlags.Transform) != 0 && (ob.ClassId is ClassTransform or ClassRectTransform))
                {
                    if (transformObj < 0) { transformObj = co; ctx.TransformNodes[co] = nodePath; }
                    continue;
                }
                ctx.Components[co] = (nodePath, pending.Count);
                pending.Add(co);
            }
            ctx.Pending.Add((node, pending));
            if (transformObj >= 0)
            {
                var tf = ca.FieldsOf(transformObj);
                node.LocalPosition = VecF(ca, tf, "m_LocalPosition"u8, 3, 0f, 0f, 0f);
                node.LocalRotation = VecF(ca, tf, "m_LocalRotation"u8, 4, 0f, 0f, 0f, 1f);
                node.LocalScale = VecF(ca, tf, "m_LocalScale"u8, 3, 1f, 1f, 1f);
            }
            var kids = ca.ChildrenOf(go);
            for (int k = 0; k < kids.Length; k++)
            {
                int child = kids[k];
                if ((ca.Object(child).Flags & CookedObjectFlags.GameObject) == 0) continue;
                int ci = node.Children.Count;
                string childPath = nodePath.Length == 0 ? ci.ToString() : nodePath + "/" + ci;
                node.Children.Add(BuildNode(ca, ctx, child, childPath));
            }
            return node;
        }

        unsafe WGData.PrefabComponent ConvertComponent(CookedAsset ca, Fctx ctx, int co)
        {
            var ob = ca.Object(co);
            var comp = new WGData.PrefabComponent
            {
                Type = ob.ClassId switch
                {
                    ClassMeshCollider => "MeshCollider",
                    ClassBoxCollider => "BoxCollider",
                    ClassSphereCollider => "SphereCollider",
                    ClassCapsuleCollider => "CapsuleCollider",
                    ClassMeshRenderer => "MeshRenderer",
                    ClassMonoBehaviour => "MonoBehaviour",
                    _ => "Class" + ob.ClassId,
                },
            };
            try
            {
                var gf = ca.FieldsOf(co);
                switch (ob.ClassId)
                {
                    case ClassMonoBehaviour:
                        {
                            var si = _m.FerriteSiView();
                            comp.Type = _m.FerriteClassAt(ca, co, si, si.IsValid) ?? "MonoBehaviour";
                            var raw = ProjectFields(ca, gf, ctx);
                            raw.Remove("m_GameObject");
                            raw.Remove("m_Script");
                            raw.Remove("m_Name");
                            comp.Fields = raw;
                            break;
                        }
                    case ClassMeshRenderer:
                        comp.Fields = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["enabled"] = Main.FerriteFieldBool(ca, gf, "m_Enabled"u8, true),
                        };
                        break;
                    case ClassBoxCollider:
                    case ClassSphereCollider:
                    case ClassCapsuleCollider:
                    case ClassMeshCollider:
                        comp.Fields = ColliderFields(ca, gf, ob.ClassId, ctx);
                        break;
                }
            }
            catch { }
            return comp;
        }

        // ColliderFields parity (ServerPrefabSource.Convert.cs): the generator's collider keys.
        unsafe Dictionary<string, object> ColliderFields(CookedAsset ca, CookedBlock gf, int classId, Fctx ctx)
        {
            var f = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["enabled"] = Main.FerriteFieldBool(ca, gf, "m_Enabled"u8, true),
                ["isTrigger"] = Main.FerriteFieldBool(ca, gf, "m_IsTrigger"u8, false),
            };
            if (gf.TryGet("m_Center"u8, out var cv)) f["center"] = ProjectValue(ca, cv, ctx, 0);
            switch (classId)
            {
                case ClassBoxCollider:
                    if (gf.TryGet("m_Size"u8, out var sv)) f["size"] = ProjectValue(ca, sv, ctx, 0);
                    break;
                case ClassSphereCollider:
                    if (gf.TryGet("m_Radius"u8, out var rv)) f["radius"] = ProjectValue(ca, rv, ctx, 0);
                    break;
                case ClassCapsuleCollider:
                    if (gf.TryGet("m_Radius"u8, out var rv2)) f["radius"] = ProjectValue(ca, rv2, ctx, 0);
                    if (gf.TryGet("m_Height"u8, out var hv)) f["height"] = ProjectValue(ca, hv, ctx, 0);
                    if (gf.TryGet("m_Direction"u8, out var dv)) f["direction"] = ProjectValue(ca, dv, ctx, 0);
                    break;
                case ClassMeshCollider:
                    f["convex"] = Main.FerriteFieldBool(ca, gf, "m_Convex"u8, false);
                    if (gf.TryGet("m_Mesh"u8, out var mv) && Main.FerriteTryRef(mv, out var mguid, out var mfid))
                    {
                        var (name, bounds) = MeshBounds(mguid, mfid);
                        f["mesh"] = name;
                        f["bounds"] = bounds;
                        // builtin primitives (unity default resources) are not cooked — no "builtin" key
                    }
                    break;
            }
            if (gf.TryGet("m_Material"u8, out var matV)
                && matV.Kind is CookedValueKind.Ref or CookedValueKind.LocalRef
                && Main.FerriteTryRef(matV, out var matg, out _) && !matg.IsEmpty)
                f["material"] = ProjectValue(ca, matV, ctx, 0);
            return f;
        }

        // Mesh name + local AABB (half extents, like Unity's m_Extent) of a MeshCollider's mesh.
        unsafe (string name, Dictionary<string, object> bounds) MeshBounds(AssetGuid guid, long fileId)
        {
            string name = null;
            Dictionary<string, object> bounds = null;
            using var blob = _m.FerriteReadRefUncached(guid, fileId);   // read + released: mesh blobs are not kept pinned
            if (blob == null) return (null, null);
            try
            {
                if (CookedMesh.TryOpen(blob.Pointer, blob.Length, out CookedMesh mesh) && mesh.IsValid)
                {
                    name = Encoding.UTF8.GetString(mesh.Name.ToArray());
                    var c = mesh.BoundsCenter; var e = mesh.BoundsExtents;
                    bounds = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["center"] = Vec3Dict(c.X, c.Y, c.Z),
                        ["extents"] = Vec3Dict(e.X, e.Y, e.Z),
                    };
                }
            }
            catch { }
            return (name, bounds);
        }

        static Dictionary<string, object> Vec3Dict(float x, float y, float z) => new(StringComparer.Ordinal)
        {
            ["x"] = x, ["y"] = y, ["z"] = z,
        };

        // ---------------------------------------------------------------- projection (ToType-shaped dictionaries)

        unsafe Dictionary<string, object> ProjectFields(CookedAsset ca, CookedBlock block, Fctx ctx)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i < block.Count; i++)
                d[Encoding.UTF8.GetString(block.KeyAt(i).ToArray())] = ProjectValue(ca, block[i], ctx, 0);
            return d;
        }

        // Cooked value -> ToType()-shaped object; references rewrite like RewritePPtr: same-asset
        // LocalRef -> {"m_FileID":0,"m_PathID",…,"node"(+"component")}; guid ref -> {"guid","path"(,"texture")};
        // numbers box by form (FieldBinder converts every boxed form).
        unsafe object ProjectValue(CookedAsset ca, CookedValueRef v, Fctx ctx, int depth)
        {
            if (depth > 8) return null;
            switch (v.Kind)
            {
                case CookedValueKind.Map:
                    if (!v.TryGetBlock(out var mb)) return null;
                    var d = new Dictionary<string, object>();
                    for (int i = 0; i < mb.Count; i++)
                        d[Encoding.UTF8.GetString(mb.KeyAt(i).ToArray())] = ProjectValue(ca, mb[i], ctx, depth + 1);
                    if (d.Count == 0 && v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color
                        && v.TryGetBlock(out var vb))
                    {
                        string[] names = v.Form == CookedValueForm.Vector2 ? new[] { "x", "y" }
                            : v.Form == CookedValueForm.Color ? new[] { "r", "g", "b", "a" }
                            : v.Form == CookedValueForm.Vector4 ? new[] { "x", "y", "z", "w" }
                            : new[] { "x", "y", "z" };
                        for (int i = 0; i < names.Length && i < vb.Count; i++) d[names[i]] = ProjectNum(ca, vb[i]);
                    }
                    return d;
                case CookedValueKind.List:
                    if (!v.TryGetBlock(out var lb)) return null;
                    var l = new List<object>(lb.Count);
                    for (int i = 0; i < lb.Count; i++) l.Add(ProjectValue(ca, lb[i], ctx, depth + 1));
                    return l;
                case CookedValueKind.Ref:
                case CookedValueKind.LocalRef:
                    return ProjectRef(ca, v, ctx);
                default:
                    return ProjectNum(ca, v);
            }
        }

        unsafe object ProjectRef(CookedAsset ca, CookedValueRef v, Fctx ctx)
        {
            if (!v.TryGetReference(out long fileId, out var guid, out _)) return null;
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            if (v.Kind == CookedValueKind.LocalRef)
            {
                int lo = v.LocalObject;
                d["m_FileID"] = 0;
                d["m_PathID"] = fileId;
                if (lo > 0)
                {
                    if (ctx.Components.TryGetValue(lo, out var cp)) { d["node"] = cp.node; d["component"] = cp.index; }
                    else if (ctx.NodePaths.TryGetValue(lo, out var np)) d["node"] = np;
                    else if (ctx.TransformNodes.TryGetValue(lo, out var tp)) d["node"] = tp;
                }
                return d;
            }
            if (!guid.IsEmpty)
            {
                string hex = guid.ToString();
                string p = _m.FerritePathByGuid(guid);
                d["guid"] = hex;
                d["path"] = p;
                d["m_FileID"] = 0;
                d["m_PathID"] = 0L;
                if (_store.TryFindById(new AssetId(guid, 0L), out var tp, out int te)
                    && _store.KindOf(tp, te) is CookedKind.GpuTexture or CookedKind.Texture)
                    d["texture"] = p ?? hex;
                return d;
            }
            d["m_FileID"] = 0;
            d["m_PathID"] = fileId;
            return d;
        }

        static unsafe object ProjectNum(CookedAsset ca, CookedValueRef v)
        {
            if (v.Kind == CookedValueKind.String)
            {
                var t = v.Text;
                if (t.IsEmpty) return "";
                string s = Encoding.UTF8.GetString(t.ToArray());
                switch (v.Form)
                {
                    case CookedValueForm.Int32: return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? i : s;
                    case CookedValueForm.UInt32: return uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u) ? (long)u : s;
                    case CookedValueForm.Single:
                    case CookedValueForm.ExactSingle: return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : s;
                    default: return s;
                }
            }
            if (CookedNumbers.IsNumber(v.Form)) return (double)CookedNumbers.Single(in v.Record);
            return null;
        }

        static int FieldInt(CookedBlock block, ReadOnlySpan<byte> key)
            => block.TryGet(key, out var v) && FerriteInt(v, out int i) ? i : 0;

        static unsafe float[] VecF(CookedAsset ca, CookedBlock block, ReadOnlySpan<byte> key, int dim, params float[] def)
        {
            var r = (float[])def.Clone();
            if (!block.TryGet(key, out var v)) return r;
            if (FerriteVec(v, dim, out float x, out float y, out float z, out float w))
            {
                r[0] = x;
                if (dim >= 2) r[1] = y;
                if (dim >= 3) r[2] = z;
                if (dim >= 4) r[3] = w;
            }
            return r;
        }

        // ---------------------------------------------------------------- textures

        // TextureKey parity (ServerPrefabSource.Texture.cs): "file:pid" keys, lowercased asset paths,
        // or a reference dictionary's "texture"/"path"/"guid".
        string TextureKey(object field)
        {
            switch (field)
            {
                case null: return null;
                case string s: return s.Length == 0 ? null : (s.Contains(':') ? s : s.ToLowerInvariant());
                case IDictionary d:
                    if (d.Contains("texture") && d["texture"] is string t && t.Length > 0) return TextureKey(t);
                    if (d.Contains("path") && d["path"] is string p && p.Length > 0) return p.ToLowerInvariant();
                    if (d.Contains("guid") && d["guid"] is string g && g.Length > 0) return g;
                    return null;
            }
            return null;
        }

        unsafe WGData.TextureData DecodeTexture(string key)
        {
            ContentPack pack; int entry;
            if (key.Length == 32 && AssetGuid.TryParse(key, out var g) && !g.IsEmpty)
            {
                if (!_store.TryFindById(new AssetId(g, 0L), out pack, out entry) && !_store.TryFindByGuidOnly(g, out pack, out entry)) return null;
            }
            else
            {
                if (!_store.TryFindPath(key, out pack, out entry)) return null;
            }
            byte[] blob = _store.ReadBlob(pack, entry);
            if (blob == null) return null;
            using var pin = _store.Pin(blob);
            // monument stamps (height, blend, splat, alpha, biome, topology) are source textures: RGBA pixels, not a GPU format
            if (CookedTexture.TryOpen(pin.Pointer, pin.Length, out CookedTexture st))
            {
                if ((long)st.Width * st.Height > 64_000_000) return null;
                var raw = new byte[st.Width * st.Height * 4];
                st.DecodePixels(raw);
                return TextureFromRgba(raw, st.Width, st.Height, topDown: false);
            }
            if (!CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture t) || t.MipCount <= 0) return null;
            var mip0 = t.Mips[0];
            int w = mip0.Width, h = mip0.Height;
            if (w <= 0 || h <= 0 || (long)w * h > 64_000_000) return null;
            ReadOnlySpan<byte> src = (t.IsArray || t.IsCube || t.IsVolume) ? t.Layer(0, 0) : t.Level(0);
            byte[] rgba = GpuTexturePixels.Decode(src, w, h, t.Format);
            return TextureFromRgba(rgba, w, h, topDown: true);
        }

        // TextureData: row 0 = bottom (Unity order); ferrite's GPU rows are top-down -> flip, its source textures are bottom-up already
        static WGData.TextureData TextureFromRgba(byte[] rgba, int w, int h, bool topDown)
        {
            var px = new float[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int sy = topDown ? h - 1 - y : y;
                for (int x = 0; x < w; x++)
                {
                    int si = (sy * w + x) * 4, di = (y * w + x) * 4;
                    px[di] = rgba[si] / 255f;
                    px[di + 1] = rgba[si + 1] / 255f;
                    px[di + 2] = rgba[si + 2] / 255f;
                    px[di + 3] = rgba[si + 3] / 255f;
                }
            }
            return new WGData.TextureData { Width = w, Height = h, Channels = 4, Pixels = px };
        }
    }

    // Dev worldgen smoke (env RUSTBUILD_WG_SMOKE=1): the ferrite IPrefabSource — folder listings,
    // prefab conversion (nodes/components/fields), pool ids. Never runs unless the env var is set.
    void FerriteWgSmoke()
    {
        var src = new FerritePrefabSource(this, s => GD.Print($"[wg-smoke] {s}"));
        foreach (var folder in new[] { "monument", "rocks", "trees" })
        {
            var paths = src.PrefabsInFolder(folder);
            GD.Print($"[wg-smoke] folder '{folder}': {paths.Count} prefabs ({string.Join(", ", paths.Take(2).Select(System.IO.Path.GetFileName))})");
        }
        var mons = src.PrefabsInFolder("monument");
        int shown = 0;
        foreach (var p in mons)
        {
            if (shown >= 2) break;
            var asset = src.Load(p);
            if (asset == null) { GD.Print($"[wg-smoke] load '{p}': null"); continue; }
            shown++;
            int nodes = 0, comps = 0;
            var types = new List<string>();
            void CountNodes(WGData.PrefabNode n, int depth)
            {
                nodes++;
                foreach (var c in n.Components)
                {
                    comps++;
                    if (types.Count < 14 && c.Type != "MeshRenderer" && !types.Contains(c.Type)) types.Add(c.Type);
                }
                if (depth < 6) foreach (var ch in n.Children) CountNodes(ch, depth + 1);
            }
            CountNodes(asset.Root, 0);
            GD.Print($"[wg-smoke] load '{System.IO.Path.GetFileName(p)}': id={asset.Id} nodes={nodes} comps={comps} types=[{string.Join(", ", types)}]");
            foreach (var c in asset.Root.Components)
                if (c.Fields.Count > 0) { GD.Print($"[wg-smoke]   comp '{c.Type}': {c.Fields.Count} fields"); break; }
        }
        if (mons.Count > 0) GD.Print($"[wg-smoke] Id(first monument): {src.Id(mons[0])}");
    }
}