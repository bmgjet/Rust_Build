using Godot;
using AssetStudio;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Mesh = Godot.Mesh;

namespace RustBuild;

// Water rendering (replaces the topology-only BuildWaterMeshLegacy in Main.cs; worked out in WaterBuild.cs):
//  • OCEAN: Ocean|Oceanside|Offshore topology, dilated by OceanBufferM so the coast has no dry gaps where the seabed
//    is below 0 just outside the painted topology (buffer texels only where the terrain there dips below 0). Always
//    at y = 0; the shader fades the surface out where it meets the ground (no z-fighting, no raised water).
//  • INLAND: only Lake/River topology that is real standing water. Swamp topology alone is not water (bandit town /
//    swamps draw their water from the prefab's WaterBody), texels under a prefab WaterBody or a river path mesh are
//    skipped (no double surfaces / moving intersection blobs), ocean texels are skipped and blobs smaller than
//    MinInlandAreaM2 are dropped (stray monument-stamp texels = "random bits of water on the terrain").
//  • Prefab WaterBody renderers (Unity built-in cylinders/cubes scaled to the pool; water level = top) are drawn as
//    their top surface with the editor water shader instead of the cylinder with a lit Lake/Swamp material.
public partial class Main
{
    const float OceanBufferM = 12f;
    const float MinInlandAreaM2 = 300f, RiverBankM = 10f;
    const int RiverBit = 16384, LakeBit = 65536;
    bool[] _oceanFinal, _inlandFinal;   // last water masks at topology res (minimap + verifier)
    readonly List<MeshInstance3D> _waterBodies = new();
    ShaderMaterial _bodyWaterMat;

    static bool TopoTouchesWater(int[] olds, int[] news)
    {
        const int m = OceanMask | RiverBit | LakeBit;
        for (int k = 0; k < olds.Length; k++) if (((olds[k] ^ news[k]) & m) != 0) return true;
        return false;
    }

    static void AddWaterSurface(ArrayMesh mesh, (List<Vector3> v, List<int> idx) q)
    {
        if (q.v.Count == 0) return;
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = q.v.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = Enumerable.Repeat(Vector3.Up, q.v.Count).ToArray();
        arr[(int)Mesh.ArrayType.Index] = q.idx.ToArray();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
    }

    // ---- prefab WaterBody renderers -------------------------------------------------------------------------------
    readonly Dictionary<(SerializedFile, long), bool> _waterBodyGo = new();
    bool IsWaterBodyGo(GameObject go, MeshInstance3D mi)
    {
        if (go == null || mi?.Mesh == null) return false;
        string rn = mi.Mesh.ResourceName ?? "", nm = go.m_Name ?? "";
        if (rn != "Cylinder" && rn != "Cube" && rn != "Plane" && rn != "Quad" && nm.IndexOf("water", System.StringComparison.OrdinalIgnoreCase) < 0 && nm.IndexOf("lake", System.StringComparison.OrdinalIgnoreCase) < 0) return false;
        var key = (go.assetsFile, go.m_PathID);
        if (_waterBodyGo.TryGetValue(key, out bool yes)) return yes;
        yes = false;
        foreach (var cp in go.m_Components)
            if (cp.TryGet(out var c) && c is AssetStudio.MonoBehaviour mb && mb.m_Script.TryGet(out var ms) && ms.m_ClassName == "WaterBody") { yes = true; break; }
        _waterBodyGo[key] = yes;
        return yes;
    }

    // Hook (Main.cs Recurse): a WaterBody's renderer becomes its water surface. Built-in cylinder/cube → top cap.
    void ConvertWaterBody(GameObject go, MeshInstance3D mi)
    {
        if (!IsWaterBodyGo(go, mi)) return;
        string rn = mi.Mesh.ResourceName ?? "";
        if (rn == "Cylinder") mi.Mesh = WaterDisc(0.5f, 1f);
        else if (rn == "Cube") mi.Mesh = WaterTopQuad(0.5f, 0.5f);
        mi.MaterialOverride = BodyWaterMatFor(go) ?? BodyWaterMat();   // MaterialsFoliageWater.cs: colours from the body's Unity material
        mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        mi.SetMeta("water_body", rn);
        _waterBodies.Add(mi);
    }

    static ArrayMesh _discMesh, _quadMesh;
    static ArrayMesh WaterDisc(float r, float y)
    {
        if (_discMesh != null) return _discMesh;
        const int seg = 64;
        var v = new List<Vector3> { new Vector3(0, y, 0) }; var idx = new List<int>();
        for (int i = 0; i < seg; i++) { float a = i * Mathf.Tau / seg; v.Add(new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r)); }
        for (int i = 0; i < seg; i++) { idx.Add(0); idx.Add(1 + (i + 1) % seg); idx.Add(1 + i); }
        _discMesh = new ArrayMesh(); AddWaterSurface(_discMesh, (v, idx)); _discMesh.ResourceName = "WaterDisc";
        return _discMesh;
    }
    static ArrayMesh WaterTopQuad(float h, float y)
    {
        if (_quadMesh != null) return _quadMesh;
        var v = new List<Vector3> { new(-h, y, -h), new(h, y, -h), new(h, y, h), new(-h, y, h) };
        _quadMesh = new ArrayMesh(); AddWaterSurface(_quadMesh, (v, new List<int> { 0, 2, 1, 0, 3, 2 })); _quadMesh.ResourceName = "WaterQuad";
        return _quadMesh;
    }

    ShaderMaterial BodyWaterMat()
    {
        if (_bodyWaterMat != null) return _bodyWaterMat;
        var m = new ShaderMaterial { Shader = GD.Load<Godot.Shader>("res://shaders/water.gdshader") };
        m.SetShaderParameter("water_depth", BlackTex());
        m.SetShaderParameter("map_half", 1e6f); m.SetShaderParameter("map_size", 2e6f);
        m.SetShaderParameter("shore_fade", 0.0f);
        m.SetShaderParameter("shallow_color", new Color(0.10f, 0.36f, 0.33f, 0.66f));
        m.SetShaderParameter("deep_color", new Color(0.03f, 0.15f, 0.16f, 0.88f));
        m.SetShaderParameter("depth_fade", 6.0f);
        m.SetShaderParameter("wave_speed", 0.35f);
        m.SetShaderParameter("wave_scale", 0.06f);
        m.SetShaderParameter("wave_strength", 0.16f);
        m.SetShaderParameter("roughness_val", 0.16f);
        m.SetShaderParameter("bob", 0.0f);
        m.SetShaderParameter("foam_amount", 0.0f);
        return _bodyWaterMat = m;
    }

    // A WaterBody whose surface sits at sea level over the ocean would be a second transparent sheet on the ocean plane
    // (sorting flicker): the ocean already draws it, the body is hidden (WaterBuild.cs). Also follows View ▸ Water.
    bool _bodiesShownFor = true;
    void SyncWaterBodyVisibility()
    {
        bool on = !GodotObject.IsInstanceValid(_waterNode) || _waterNode.Visible;
        if (on == _bodiesShownFor) return;
        _bodiesShownFor = on;
        _waterBodies.RemoveAll(b => !GodotObject.IsInstanceValid(b));
        foreach (var b in _waterBodies) b.Visible = on && !(bool)b.GetMeta("ocean_covered", false);
    }

    // XZ footprint (bodies are only ever yawed, so the probe height does not matter)
    static bool InsideWaterBody(List<(Transform3D inv, bool disc, Godot.Aabb aabb)> bodies, float x, float z)
    {
        foreach (var (inv, disc, aabb) in bodies)
        {
            var lp = inv * new Vector3(x, 0, z);
            if (disc ? lp.X * lp.X + lp.Z * lp.Z <= 0.255f : lp.X >= aabb.Position.X && lp.X <= aabb.End.X && lp.Z >= aabb.Position.Z && lp.Z <= aabb.End.Z) return true;
        }
        return false;
    }

    // ---- minimap: water only where the 3D view draws water ---------------------------------------------------------
    Color MinimapColorAt(float wx, float wz) => MinimapColorOf(wx, wz, _oceanFinal, _inlandFinal, _topoRes);
    Color MinimapColorOf(float wx, float wz, bool[] ocean, bool[] inland, int tr)
    {
        float h = SampleTerrain(wx, wz);
        if (ocean == null || tr < 2) return h < 0f ? new Color(0.40f, 0.38f, 0.30f) : MinimapColor(h);
        float mps = (float)_heightSize / tr, half = _heightSize * 0.5f;
        int col = System.Math.Clamp((int)((wx + half) / mps), 0, tr - 1), row = System.Math.Clamp((int)((wz + half) / mps), 0, tr - 1);
        int i = row * tr + col;
        if (ocean[i] && h < 0f) return MinimapColor(h);
        if (inland != null && inland[i]) return new Color(0.28f, 0.52f, 0.70f);
        return h < 0f ? new Color(0.40f, 0.38f, 0.30f) : MinimapColor(h);
    }
}
