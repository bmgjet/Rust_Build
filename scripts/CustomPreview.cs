using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using GTransform = Godot.Transform3D;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;

namespace RustBuild;

public partial class Main
{


    // ---- what a custom prefab brings besides its prefabs: captured terrain patch and paths ----
    // Library preview and placement ghost showed the member prefabs only (and the first 300 of them), so a region prefab
    // looked like a few specks in mid-air: the stamped terrain and the roads/rivers it carries were missing. The patch is
    // drawn from the file's height + splat samples relative to the brush centre (the group origin lands on the centre
    // height, as StampBrushTerrain does) and turns with the group yaw like the stamp (StampYaw.cs).
    static readonly Color CustPathRoad = new(0.85f, 0.75f, 0.45f), CustPathRiver = new(0.3f, 0.6f, 1f), CustPathRail = new(0.75f, 0.75f, 0.8f), CustPathPower = new(1f, 0.85f, 0.2f);

    Node3D CustomExtrasNode(PrefabBrushFile b, bool ghost)
    {
        if (b == null) return null;
        var root = new Node3D { Name = "CustomExtras" };
        if (b.HasTerrain && b.terrSide >= 3)
        {
            int side = b.terrSide, R = (side - 1) / 2;
            float sp = b.terrMeters / (side - 1), radius = b.terrMeters * 0.5f;
            float H(int r, int c) { int o = (r * side + c) * 2; return YOff + (short)(b.terrHeight[o] | (b.terrHeight[o + 1] << 8)) / 32766f * MaxH; }
            float h0 = H(R, R);
            bool splat = b.terrSplat != null && b.terrSplat.Length == side * side * 8;
            int stepN = System.Math.Max(1, side / 160);   // keep the preview mesh small
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            Vector3 V(int r, int c) => new((c - R) * sp, H(r, c) - h0, (r - R) * sp);
            Color Col(int r, int c)
            {
                if (!splat) return new Color(0.45f, 0.5f, 0.35f);
                int o = (r * side + c) * 8; float s = 0f; var acc = new Color(0, 0, 0);
                for (int j = 0; j < 8; j++) { float w = b.terrSplat[o + j]; s += w; acc += SplatLayerColors[j] * w; }
                return s > 0 ? new Color(acc.R / s, acc.G / s, acc.B / s) : new Color(0.45f, 0.5f, 0.35f);
            }
            if (ghost)
            {
                // placement ghost: a height grid + the stamp's rim as lines (a filled patch hid the view and z-fought the ground)
                var im = new ImmediateMesh(); int k = System.Math.Max(1, side / 24);
                bool In(int r, int c) { float dx = (c - R) * sp, dz = (r - R) * sp; return dx * dx + dz * dz <= radius * radius; }
                void Strip(System.Func<int, (int r, int c)> at, int n)
                {
                    var run = new List<Vector3>();
                    void Flush() { if (run.Count >= 2) { im.SurfaceBegin(Mesh.PrimitiveType.LineStrip); im.SurfaceSetColor(new Color(0.55f, 1f, 0.6f, 0.7f)); foreach (var q in run) im.SurfaceAddVertex(q); im.SurfaceEnd(); } run.Clear(); }
                    for (int i = 0; i < n; i++)
                    {
                        var (r, c) = at(i);
                        if (!In(r, c)) { Flush(); continue; }
                        run.Add(V(r, c) + Vector3.Up * 0.3f);
                    }
                    Flush();
                }
                for (int r = 0; r < side; r += k) { int rr = r; Strip(i => (rr, i), side); }
                for (int c = 0; c < side; c += k) { int cc = c; Strip(i => (i, cc), side); }
                im.SurfaceBegin(Mesh.PrimitiveType.LineStrip); im.SurfaceSetColor(new Color(1f, 0.9f, 0.3f, 0.9f));
                for (int a = 0; a <= 96; a++)
                {
                    float t = a / 96f * Mathf.Tau, rx = Mathf.Cos(t) * radius, rz = Mathf.Sin(t) * radius;
                    int c = System.Math.Clamp((int)System.Math.Round(rx / sp) + R, 0, side - 1), r = System.Math.Clamp((int)System.Math.Round(rz / sp) + R, 0, side - 1);
                    im.SurfaceAddVertex(new Vector3(rx, H(r, c) - h0 + 0.3f, rz));
                }
                im.SurfaceEnd();
                root.AddChild(new MeshInstance3D { Name = "TerrainPatch", Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } });
                stepN = side;   // no filled surface
            }
            int tris = 0;
            for (int r = 0; r + stepN < side; r += stepN)
                for (int c = 0; c + stepN < side; c += stepN)
                {
                    float dx = (c + stepN * 0.5f - R) * sp, dz = (r + stepN * 0.5f - R) * sp;
                    if (dx * dx + dz * dz > radius * radius) continue;
                    int r1 = r + stepN, c1 = c + stepN;
                    // clockwise from above like the terrain chunks
                    foreach (var (rr, cc) in new[] { (r, c), (r, c1), (r1, c), (r, c1), (r1, c1), (r1, c) })
                    { var col = Col(rr, cc); if (ghost) col.A = 0.35f; st.SetColor(col); st.AddVertex(V(rr, cc)); }
                    tris += 2;
                }
            if (tris > 0)
            {
                st.GenerateNormals();
                var mat = new StandardMaterial3D { VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Roughness = 1f };
                if (ghost) { mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha; mat.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded; }
                root.AddChild(new MeshInstance3D { Name = "TerrainPatch", Mesh = st.Commit(), MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            }
        }
        if (b.HasLayers && b.terrSide < 3) CustomPrefabCreatePatchNode(b, ghost, root);   // CustomPrefabCreate.cs: per-layer region captures
        if (b.paths != null && b.paths.Count > 0)
        {
            var im = new ImmediateMesh(); int lines = 0;
            foreach (var p in b.paths)
            {
                if (p?.nodes == null || p.nodes.Length < 2) continue;
                string n = (p.name ?? "").ToLowerInvariant();
                var col = n.Contains("river") ? CustPathRiver : n.Contains("rail") ? CustPathRail : n.Contains("power") ? CustPathPower : CustPathRoad;
                im.SurfaceBegin(Mesh.PrimitiveType.LineStrip);
                im.SurfaceSetColor(col);
                foreach (var v in p.nodes) im.SurfaceAddVertex(new Vector3(v.x, v.y + 0.5f, -v.z));
                im.SurfaceEnd(); lines++;
            }
            if (lines > 0)
                root.AddChild(new MeshInstance3D { Name = "Paths", Mesh = im, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = ghost } });
        }
        return root.GetChildCount() > 0 ? root : null;
    }

    // Ghost hooks (Main.UpdateCustomGhost): extras after the green override.
    void CustomGhostExtras(Node3D ghost)
    {
        var x = CustomExtrasNode(_customBrushFile, true);
        if (x != null) ghost.AddChild(x);
        foreach (var c in ghost.GetChildren()) if (c is Node3D n) HideGizmoBits(n);
    }
    void CustomGhostAfterMove(Node3D ghost)
    {
        // paths and the terrain patch turn with the group (the stamp follows the group yaw, StampYaw.cs)
    }
    static void HideGizmoBits(Node n)
    {
        if (n is Node3D g && (g.Name == "GizmoLabel" || g is Label3D)) g.Visible = false;
        foreach (var c in n.GetChildren()) HideGizmoBits(c);
    }
    static bool IsGizmoNode(Node n) { string s = n.Name; return s == "Gizmo" || s == "GizmoLabel" || s == "VolumeGizmo" || s.StartsWith("Vol25"); }

}
