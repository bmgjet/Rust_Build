using Godot;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Full-resolution terrain around the camera. The terrain chunks are drawn from every 4th height-map texel (5.9 m cells on
// 3000 / 6000 m maps), so the drawn ground sagged or bulged up to ~2.5 m (0.25 m+ on 5 % of monument ground) away from the
// height map the game uses: monuments looked like they floated over dips or sank into bumps, and roads disappeared under
// it. A camera-following patch (±TdHalf texels, one vertex per height-map texel) is drawn with the same terrain material;
// the chunks discard their pixels inside it (instance uniform detail_self / material uniform detail_rect). The rectangle
// sits on chunk grid lines and its outer ring fades to the chunk surface, so the seam has no crack. Off when the camera
// is high above the ground (the difference is sub-pixel there), in layer views and for the baked-texture fallback.
public partial class Main
{
    const int TdHalf = 256;          // patch half size in height-map texels (513² vertices)
    const float TdMaxAltitude = 450f;
    MeshInstance3D _tdMesh;
    int _tdI0 = int.MinValue, _tdJ0 = int.MinValue, _tdI1, _tdJ1;
    bool _tdDirty, _tdShown;
    ulong _tdBuiltMs;
    Task<TdOut> _tdTask; int _tdTaskI0, _tdTaskJ0, _tdTaskI1, _tdTaskJ1;
    public bool TerrainDetailEnabled = true;

    const string TerrainDetailGlsl = @"
uniform vec4 detail_rect = vec4(1.0, 1.0, 0.0, 0.0);   // full-res patch (xmin, zmin, xmax, zmax): chunks discard inside (TerrainDetail.cs)
instance uniform float detail_self = 0.0;
bool detail_cut(vec3 p) { return detail_self < 0.5 && p.x > detail_rect.x && p.x < detail_rect.z && p.z > detail_rect.y && p.z < detail_rect.w; }
";

    // Hook in TerrLodTick (every frame).
    void TerrainDetailTick()
    {
        var mat = _terrainSplatMat;
        bool can = TerrainDetailEnabled && mat != null && !_layerViewOn && _cam != null && _heightRaw != null && _terrainRoot != null
                   && GodotObject.IsInstanceValid(_terrainRoot) && Step > 1 && _heightRes > TdHalf * 2;
        float cx = 0, cz = 0;
        if (can)
        {
            var c = _cam.GlobalPosition;
            float alt = c.Y - HeightAt(c.X, c.Z);
            can = alt < TdMaxAltitude;
            var f = -_cam.GlobalBasis.Z; var fh = new Vector2(f.X, f.Z);
            float ahead = 0f;
            if (fh.LengthSquared() > 1e-6f) { ahead = f.Y < -0.05f ? Mathf.Min(Mathf.Max(alt, 0f) / -f.Y * fh.Length(), 200f) : 200f; fh = fh.Normalized(); }
            cx = c.X + fh.X * ahead; cz = c.Z + fh.Y * ahead;
        }
        if (!can) { TdHide(); return; }
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        int snap = Step * 16;
        int cj = Mathf.Clamp((int)Mathf.Round((cx + half) / mps / snap) * snap, 0, res - 1), ci = Mathf.Clamp((int)Mathf.Round((cz + half) / mps / snap) * snap, 0, res - 1);
        int j0 = Mathf.Clamp(cj - TdHalf, 0, res - 1), j1 = Mathf.Clamp(cj + TdHalf, 0, res - 1), i0 = Mathf.Clamp(ci - TdHalf, 0, res - 1), i1 = Mathf.Clamp(ci + TdHalf, 0, res - 1);
        j0 -= j0 % Step; i0 -= i0 % Step; j1 -= j1 % Step; i1 -= i1 % Step;   // on chunk grid lines: the seam follows the chunk surface exactly
        if (_tdTask != null)
        {
            if (!_tdTask.IsCompleted) return;
            var t = _tdTask; _tdTask = null;
            if (t.IsCompletedSuccessfully && t.Result != null && !(t.Result.Patch && TdPatch(t.Result)))
            {
                if (t.Result.Arr != null) TdApply(t.Result.Arr, mat); else { _tdPos = null; _tdI0 = int.MinValue; }   // TerrainStrokeMesh.cs
            }
        }
        bool moved = i0 != _tdI0 || j0 != _tdJ0 || i1 != _tdI1 || j1 != _tdJ1;
        if (!moved && !(_tdDirty && Time.GetTicksMsec() - _tdBuiltMs > 80)) { if (!_tdShown) TdShow(mat); return; }
        _tdDirty = false; _tdBuiltMs = Time.GetTicksMsec();
        _tdTaskI0 = i0; _tdTaskJ0 = j0; _tdTaskI1 = i1; _tdTaskJ1 = j1;
        _tdI0 = i0; _tdJ0 = j0; _tdI1 = i1; _tdJ1 = j1;
        bool patch = !moved && _tdMesh?.Mesh != null && _smFmtOk >= 0 && !StrokeMeshOff;
        _tdTask = Task.Run(() => TdMake(i0, j0, i1, j1, patch));
    }

    // Hook in TerrLodQueue (chunk rebuilt = terrain edited).
    void TerrainDetailDirty() => _tdDirty = true;

    // Surface the patch draws at a height-map texel: the height map, faded to the chunk surface over the outer ring.
    Godot.Collections.Array TdBuild(int i0, int j0, int i1, int j1)
    {
        int res = _heightRes, nx = j1 - j0, nz = i1 - i0;
        if (nx < 2 || nz < 2) return null;
        var raw = _heightRaw;
        float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        int ring = Step * 2;
        int vs = (nx + 1) * (nz + 1);
        TdBufs(vs, out var verts, out var norms, out var hs);   // SmoothBrushHitch.cs: reused (no 14 MB of garbage per rebuild)
        float H(int i, int j) => YOff + raw[Mathf.Clamp(i, 0, res - 1) * res + Mathf.Clamp(j, 0, res - 1)] / 32766f * MaxH;
        Parallel.For(0, nz + 1, ii =>
        {
            int i = i0 + ii;
            for (int jj = 0; jj <= nx; jj++)
            {
                int j = j0 + jj;
                float wx = -half + j * mps, wz = -half + i * mps;
                int edge = System.Math.Min(System.Math.Min(ii, nz - ii), System.Math.Min(jj, nx - jj));
                float t = edge >= ring ? 1f : Mathf.SmoothStep(0f, 1f, edge / (float)ring);
                float h = H(i, j);
                if (t < 1f) h = Mathf.Lerp(TerrainSurfaceY(wx, wz), h, t);
                hs[ii * (nx + 1) + jj] = h;
                verts[ii * (nx + 1) + jj] = new Vector3(wx, h, wz);
            }
        });
        int s2 = Step * 2;
        Parallel.For(0, nz + 1, ii =>
        {
            int i = i0 + ii;
            for (int jj = 0; jj <= nx; jj++)
            {
                int j = j0 + jj, k = ii * (nx + 1) + jj;
                float hl = hs[ii * (nx + 1) + System.Math.Max(0, jj - 1)], hr = hs[ii * (nx + 1) + System.Math.Min(nx, jj + 1)];
                float hd = hs[System.Math.Max(0, ii - 1) * (nx + 1) + jj], hu = hs[System.Math.Min(nz, ii + 1) * (nx + 1) + jj];
                var n = new Vector3((hl - hr) / (2 * mps), 1f, (hd - hu) / (2 * mps));
                // chunk-style normal (±2 grid cells) toward the seam, so the lighting doesn't change at the patch border
                var nc = new Vector3((H(i, j - s2) - H(i, j + s2)) / (2 * s2 * mps), 1f, (H(i - s2, j) - H(i + s2, j)) / (2 * s2 * mps));
                int edge = System.Math.Min(System.Math.Min(ii, nz - ii), System.Math.Min(jj, nx - jj));
                float t = Mathf.Clamp((edge - ring) / (float)(ring * 2), 0f, 1f);
                norms[k] = nc.Normalized().Lerp(n.Normalized(), t).Normalized();
            }
        });
        var idx = TdIdx(nx, nz);   // SmoothBrushHitch.cs: the same for every patch of this size
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts;
        arr[(int)Mesh.ArrayType.Normal] = norms;
        arr[(int)Mesh.ArrayType.Index] = idx;
        return arr;
    }

    void TdApply(Godot.Collections.Array arr, ShaderMaterial mat)
    {
        if (_tdMesh == null || !GodotObject.IsInstanceValid(_tdMesh) || _tdMesh.GetParent() != _terrainRoot)
        {
            _tdMesh = new MeshInstance3D { Name = "TerrainDetail" };
            _terrainRoot.AddChild(_tdMesh);
        }
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        MeshSwap(_tdMesh, am);   // PathTerrainFollow.cs
        int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        _tdRect = new Vector4(-half + _tdTaskJ0 * mps, -half + _tdTaskI0 * mps, -half + _tdTaskJ1 * mps, -half + _tdTaskI1 * mps);
        TdShow(mat);
    }
    Vector4 _tdRect = new(1, 1, 0, 0);

    void TdShow(ShaderMaterial mat)
    {
        if (_tdMesh == null || !GodotObject.IsInstanceValid(_tdMesh) || _tdMesh.Mesh == null) return;
        if (_tdMesh.MaterialOverride != mat) _tdMesh.MaterialOverride = mat;
        _tdMesh.SetInstanceShaderParameter("detail_self", 1f);
        if (_chunks != null && _chunks.Length > 0 && _chunks[0, 0] != null) _tdMesh.CastShadow = _chunks[0, 0].CastShadow;
        _tdMesh.Visible = true;
        mat.SetShaderParameter("detail_rect", _tdRect);
        _tdShown = true;
    }

    void TdHide()
    {
        if (!_tdShown) return;
        _tdShown = false;
        if (_tdMesh != null && GodotObject.IsInstanceValid(_tdMesh)) _tdMesh.Visible = false;
        _terrainSplatMat?.SetShaderParameter("detail_rect", new Vector4(1, 1, 0, 0));
        _tdI0 = int.MinValue;   // rebuild where the camera is when it comes back
    }

    // Height the terrain is drawn at (Godot x, z): the full-res patch where it is shown, else the chunk grid.
    float DrawnTerrainY(float x, float z)
    {
        if (_tdShown && x > _tdRect.X && x < _tdRect.Z && z > _tdRect.Y && z < _tdRect.W)
        {
            int res = _heightRes; float mps = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
            float fj = (x + half) / mps, fi = (z + half) / mps;
            float edge = Mathf.Min(Mathf.Min(fj - _tdJ0, _tdJ1 - fj), Mathf.Min(fi - _tdI0, _tdI1 - fi));
            float t = edge >= Step * 2 ? 1f : Mathf.SmoothStep(0f, 1f, edge / (Step * 2f));
            return Mathf.Lerp(TerrainSurfaceY(x, z), HeightAt(x, z), t);
        }
        return TerrainSurfaceY(x, z);
    }
}
