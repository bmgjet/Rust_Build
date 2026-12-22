using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// How IO connections look: a thin round cable (1.6 cm, never thinner than ~2 px so far wires stay visible), coloured by
// IO type, sagging like the game's wire slack (Bezier.ApplyLineSlack: control point lowered by the slack, ≤ 2 m → ≤ 1 m
// at mid-span). The drawn connection, the wire that follows the mouse while connecting and the visible-wire wire_prefab
// segments all use the same curve. Tubes are built with zero radius (every vertex on the centre line, NORMAL = radial
// direction) and the shader pushes them out to max(radius, min_px pixels) — no flat ribbons, no fat pipes up close.
public partial class Main
{
    const float IOCableRadius = 0.008f;
    List<(Vector3 a, Vector3 b)> _ioVisWires;   // wire_prefab segment ends, rebuilt with the IO lines

    static float IOSagMid(float len) => len <= 1.5f ? 0f : Mathf.Min(len * 0.03f, 1f);
    static Vector3 IOSagPoint(Vector3 a, Vector3 b, float t) => a.Lerp(b, t) + Vector3.Down * (4f * IOSagMid(a.DistanceTo(b)) * t * (1f - t));

    static List<Vector3> IOCurve(Vector3 a, Vector3 b)
    {
        float len = a.DistanceTo(b);
        int n = IOSagMid(len) <= 0f ? 1 : Mathf.Clamp(Mathf.CeilToInt(len * 3f), 8, 40);
        var l = new List<Vector3>(n + 1);
        for (int i = 0; i <= n; i++) l.Add(IOSagPoint(a, b, i / (float)n));
        return l;
    }

    const int IOTubeSides = 8;
    static (Vector3 p, Vector3 n)[][] IOTubeRings(List<Vector3> pts)
    {
        var rings = new (Vector3, Vector3)[pts.Count][];
        for (int i = 0; i < pts.Count; i++)
        {
            var dir = pts[System.Math.Min(i + 1, pts.Count - 1)] - pts[System.Math.Max(i - 1, 0)];
            dir = dir.LengthSquared() < 1e-10f ? Vector3.Forward : dir.Normalized();
            var side = dir.Cross(Vector3.Up);
            if (side.LengthSquared() < 1e-6f) side = dir.Cross(Vector3.Right);
            side = side.Normalized();
            var up = side.Cross(dir).Normalized();
            var r = rings[i] = new (Vector3, Vector3)[IOTubeSides];
            for (int k = 0; k < IOTubeSides; k++)
            {
                float ang = Mathf.Tau * k / IOTubeSides;
                r[k] = (pts[i], side * Mathf.Cos(ang) + up * Mathf.Sin(ang));
            }
        }
        return rings;
    }

    // RebuildIOLines: one connection. Connections that have a visible wire (wire_prefab) are drawn by that wire.
    void IOAddLine(List<Vector3> v, List<Vector3> n, List<Color> col, List<int> idx, Vector3 a, Vector3 b, Color c)
    {
        if (IOHasVisibleWire(a, b)) return;
        var rings = IOTubeRings(IOCurve(a, b));
        int baseV = v.Count;
        foreach (var r in rings) foreach (var (p, nn) in r) { v.Add(p); n.Add(nn); col.Add(c); }
        for (int i = 0; i + 1 < rings.Length; i++)
            for (int k = 0; k < IOTubeSides; k++)
            {
                int k2 = (k + 1) % IOTubeSides, r0 = baseV + i * IOTubeSides, r1 = r0 + IOTubeSides;
                idx.Add(r0 + k); idx.Add(r1 + k); idx.Add(r1 + k2);
                idx.Add(r0 + k); idx.Add(r1 + k2); idx.Add(r0 + k2);
            }
    }

    bool IOHasVisibleWire(Vector3 a, Vector3 b)
    {
        if (_ioVisWires == null)
        {
            _ioVisWires = new();
            foreach (var ins in instances)
            {
                if (!IOInTree(ins) || !string.Equals(InstPath(ins), WirePrefabPath, System.StringComparison.OrdinalIgnoreCase)) continue;
                var x = ins.Node.GlobalTransform; var hz = x.Basis.Z * 0.5f;
                _ioVisWires.Add((x.Origin - hz, x.Origin + hz));
            }
        }
        if (_ioVisWires.Count == 0) return false;
        var pts = IOWirePoints(a, b);
        foreach (var (e0, e1) in _ioVisWires)
            if (DistToPolyline(e0, pts) < IOWireMatchTol && DistToPolyline(e1, pts) < IOWireMatchTol) return true;
        return false;
    }

    // Wire on the mouse while connecting: same cable, drawn on top of everything. The last vertex is the wire end (b).
    static void IODrawRubberTube(ImmediateMesh m, Vector3 a, Vector3 b, Color col)
    {
        var rings = IOTubeRings(IOCurve(a, b));
        m.ClearSurfaces();
        m.SurfaceBegin(Mesh.PrimitiveType.Triangles);
        void V((Vector3 p, Vector3 n) q) { m.SurfaceSetColor(col); m.SurfaceSetNormal(q.n); m.SurfaceAddVertex(q.p); }
        for (int i = 0; i + 1 < rings.Length; i++)
            for (int k = 0; k < IOTubeSides; k++)
            {
                int k2 = (k + 1) % IOTubeSides;
                V(rings[i][k]); V(rings[i + 1][k]); V(rings[i + 1][k2]);
                V(rings[i][k2]); V(rings[i][k]); V(rings[i + 1][k2]);
            }
        m.SurfaceEnd();
    }

    const string IOCableShaderCode = @"shader_type spatial;
render_mode cull_back{0};
uniform float radius = 0.008;
uniform float min_px = 1.0;
uniform float glow = 0.15;
void vertex() {{
    vec3 wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    float px = 2.0 * length(wp - CAMERA_POSITION_WORLD) / (PROJECTION_MATRIX[1][1] * VIEWPORT_SIZE.y);
    VERTEX += NORMAL * max(radius, min_px * px);
}}
void fragment() {{
    float rim = mix(0.5, 1.0, clamp(dot(NORMAL, VIEW), 0.0, 1.0));   // round, not a flat band
    ALBEDO = COLOR.rgb * rim;
    EMISSION = COLOR.rgb * glow * rim;
    ROUGHNESS = 0.55;
}}";
    static Shader _ioCableShader, _ioCableShaderTop;
    ShaderMaterial _ioLineMat, _ioRubberMat;
    ShaderMaterial IOLineMaterial(bool onTop)
    {
        if (onTop)
        {
            _ioCableShaderTop ??= new Shader { Code = string.Format(IOCableShaderCode, ", depth_test_disabled") };
            if (_ioRubberMat == null) { _ioRubberMat = new ShaderMaterial { Shader = _ioCableShaderTop, RenderPriority = 1 }; _ioRubberMat.SetShaderParameter("radius", IOCableRadius); _ioRubberMat.SetShaderParameter("min_px", 1.1f); _ioRubberMat.SetShaderParameter("glow", 0.45f); }
            return _ioRubberMat;
        }
        _ioCableShader ??= new Shader { Code = string.Format(IOCableShaderCode, "") };
        if (_ioLineMat == null) { _ioLineMat = new ShaderMaterial { Shader = _ioCableShader }; _ioLineMat.SetShaderParameter("radius", IOCableRadius); }
        return _ioLineMat;
    }

    // BeginPlace (a prefab armed from the library / prefab list): the IO / NPC / vehicle place modes take the left click
    // before an armed prefab, so with IO place mode left on (E) the armed prefab was replaced by the IO place type
    // (TimerSwitch by default) — "generator.static turns into a timer switch". Arming a prefab ends those modes.
    void IOEndModesForPlace()
    {
        if (_ioMode) IOSetMode(false);
        if (_npcMode) { _npcMode = false; GD.Print("[npc] place mode off (prefab armed)"); }
        if (_vehicleMode) { _vehicleMode = false; GD.Print("[vehicle] place mode off (prefab armed)"); }
    }
}
