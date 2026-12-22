using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System.Collections.Generic;
using System.Text;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Ferrite: Rust's road / rail / river path templates and materials. Main.Paths.cs finds them by object name in the
// Unity bundles (road_9x18_asphalt_LOD0 + road_asphalt, train_track_3x18_procgen_LOD0 + train_track_procgen,
// river_mesh_LOD2, hapis_road_asphalt for ribbons). In the Ferrite packs the template meshes are RenderMesh
// sub-assets of their .fbx (named like the Unity mesh) and the materials are .mat Data assets: one pass over the
// pack entries finds both, the meshes are decoded back to Unity space and the materials go through the same
// Unity material rules (GetFerriteMaterial). Without this the paths fell back to flat-coloured ribbons (brown roads).
public partial class Main
{
    Dictionary<string, AssetGuid> _fPathMats;   // .mat base name (lower case) -> guid
    List<(ContentPack pack, int entry)> _fPathMeshEntries;

    void FerritePathScan()
    {
        if (_fPathMats != null || !FerriteReady) return;
        _fPathMats = new Dictionary<string, AssetGuid>();
        _fPathMeshEntries = new List<(ContentPack, int)>();
        var fbx = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var n in PathMeshNames) fbx.Add(System.Text.RegularExpressions.Regex.Replace(n, "_LOD\\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        var mats = new HashSet<string>(PathMatNames, System.StringComparer.OrdinalIgnoreCase) { "hapis_road_asphalt" };
        foreach (var p in _ferrite.Packs)
        {
            var entries = p.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                var k = entries[i].Kind;
                if (entries[i].IsTombstone || (k != CookedKind.RenderMesh && k != CookedKind.Data)) continue;
                string path = _ferrite.PathOf(p, i);
                if (string.IsNullOrEmpty(path)) continue;
                string ext = System.IO.Path.GetExtension(path), stem = System.IO.Path.GetFileNameWithoutExtension(path);
                if (k == CookedKind.RenderMesh && ext.Equals(".fbx", System.StringComparison.OrdinalIgnoreCase) && fbx.Contains(stem)) _fPathMeshEntries.Add((p, i));
                else if (k == CookedKind.Data && ext.Equals(".mat", System.StringComparison.OrdinalIgnoreCase) && mats.Contains(stem)) _fPathMats.TryAdd(stem.ToLowerInvariant(), entries[i].Id.Guid);
            }
        }
    }

    /// <summary>A path material's Unity-style Material bridged from Ferrite (null when not in the packs).</summary>
    ASMMat FerritePathMat(string name)
    {
        FerritePathScan();
        return _fPathMats != null && _fPathMats.TryGetValue(name.ToLowerInvariant(), out var g) ? GetFerriteMatRaw(g) : null;
    }

    unsafe void FerriteLoadPathAssets()
    {
        FerritePathScan();
        var want = new HashSet<string>(PathMeshNames, System.StringComparer.OrdinalIgnoreCase);
        foreach (var (p, e) in _fPathMeshEntries)
        {
            byte[] blob = _ferrite.ReadBlob(p, e);
            if (blob == null) continue;
            using var pin = _ferrite.Pin(blob);
            if (!CookedRenderMesh.TryOpen(pin.Pointer, pin.Length, out CookedRenderMesh rm) || rm.SharesVertices) continue;
            string name = Encoding.UTF8.GetString(rm.Name);
            string key = null;
            foreach (var w in want) if (w.Equals(name, System.StringComparison.OrdinalIgnoreCase)) { key = w; break; }
            if (key == null || _pathTemplates.ContainsKey(key)) continue;
            var raw = DecodeFerriteRenderMeshRaw(pin);
            if (raw == null) continue;
            _pathTemplatesRaw[key] = PathTemplateFromFerrite(raw);   // PathMesh.cs: standard meshes use the template as-is
            var tpl = PathTemplateFromFerrite(raw);
            if (!key.StartsWith("train_track")) SubdividePathTemplate(tpl, 2.25f);
            _pathTemplates[key] = tpl;
        }
        foreach (var n in PathMatNames)
        {
            var um = FerritePathMat(n);
            if (um == null) continue;
            var gm = GetMaterialFrom(um);
            if (gm != null) { gm.CullMode = BaseMaterial3D.CullModeEnum.Back; _pathMaterials[n] = gm; }
        }
    }

    // Decoded arrays are Godot space (z negated); templates are built in Unity space like MakePathTemplate.
    static PathTemplate PathTemplateFromFerrite(FerriteMeshRaw r)
    {
        int n = r.Pos.Length;
        var t = new PathTemplate { V = new Vector3[n], N = new Vector3[n], UV = new Vector2[n] };
        var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); var hi = -lo;
        for (int i = 0; i < n; i++)
        {
            var v = new Vector3(r.Pos[i].X, r.Pos[i].Y, -r.Pos[i].Z);
            t.V[i] = v;
            lo = lo.Min(v); hi = hi.Max(v);
            t.N[i] = r.Nrm != null ? new Vector3(r.Nrm[i].X, r.Nrm[i].Y, -r.Nrm[i].Z) : Vector3.Up;
            if (r.Uv != null) t.UV[i] = r.Uv[i];
        }
        var tri = new List<int>();
        foreach (var s in r.Subs) tri.AddRange(s);
        t.Tri = tri.ToArray();
        t.Min = lo; t.Size = hi - lo;
        return t;
    }
}
