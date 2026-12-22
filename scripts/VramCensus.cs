using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Where the video memory goes: every mesh, material and texture the open map's nodes use (unique), with the D3D12
// placement rounding (each buffer / texture a multiple of 64 KB) next to the raw sizes. DebugVramCensus().
public partial class Main
{
    const long D3d12Align = 64 * 1024;
    static long VramAlign(long b) => b <= 0 ? 0 : (b + D3d12Align - 1) / D3d12Align * D3d12Align;

    // Buffers of a mesh: (raw bytes, buffer count, bytes with every buffer rounded to 64 KB).
    static (long raw, int n, long aligned) VramMeshBuffers(Mesh m)
    {
        long raw = 0, al = 0; int n = 0;
        if (m == null || !GodotObject.IsInstanceValid(m)) return (0, 0, 0);
        int sc = m.GetSurfaceCount();
        for (int s = 0; s < sc; s++)
        {
            Mesh.ArrayFormat f; long vc, ic;
            if (m is ArrayMesh am) { f = am.SurfaceGetFormat(s); vc = am.SurfaceGetArrayLen(s); ic = am.SurfaceGetArrayIndexLen(s); }
            else { var a = m.SurfaceGetArrays(s); if (a.Count < (int)Mesh.ArrayType.Max) continue; vc = a[0].AsVector3Array().Length; ic = a[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? 0 : a[(int)Mesh.ArrayType.Index].AsInt32Array().Length; f = Mesh.ArrayFormat.FormatNormal | Mesh.ArrayFormat.FormatTexUV; }
            bool c = (f & Mesh.ArrayFormat.FlagCompressAttributes) != 0;
            long vs = vc * ((c ? 8 : 12) + ((f & Mesh.ArrayFormat.FormatNormal) != 0 ? 4 : 0) + ((f & Mesh.ArrayFormat.FormatTangent) != 0 && !c ? 4 : 0));
            long at = vc * (((f & Mesh.ArrayFormat.FormatColor) != 0 ? 4 : 0) + ((f & Mesh.ArrayFormat.FormatTexUV) != 0 ? (c ? 4 : 8) : 0) + ((f & Mesh.ArrayFormat.FormatTexUV2) != 0 ? (c ? 4 : 8) : 0));
            long sk = (f & Mesh.ArrayFormat.FormatBones) != 0 ? vc * 16 : 0;
            long ib = ic * (vc <= 65535 ? 2 : 4);
            foreach (long b in new[] { vs, at, sk, ib }) if (b > 0) { raw += b; al += VramAlign(b); n++; }
        }
        return (raw, n, al);
    }

    static void VramMatTextures(Material m, HashSet<Texture2D> into)
    {
        if (m is BaseMaterial3D bm)
        {
            foreach (var t in new[] { bm.AlbedoTexture, bm.NormalTexture, bm.MetallicTexture, bm.RoughnessTexture, bm.EmissionTexture, bm.AOTexture, bm.DetailAlbedo, bm.DetailNormal, bm.DetailMask, bm.HeightmapTexture, bm.RimTexture, bm.ClearcoatTexture, bm.SubsurfScatterTexture, bm.BacklightTexture, bm.RefractionTexture, bm.AnisotropyFlowmap })
                if (t != null) into.Add(t);
        }
        else if (m is ShaderMaterial sm && sm.Shader != null)
        {
            foreach (var u in sm.Shader.GetShaderUniformList())
            {
                var name = u.AsGodotDictionary()["name"].AsString();
                var v = sm.GetShaderParameter(name);
                if (v.VariantType == Variant.Type.Object && v.AsGodotObject() is Texture2D t) into.Add(t);
            }
        }
        if (m?.NextPass != null) VramMatTextures(m.NextPass, into);
    }



}
