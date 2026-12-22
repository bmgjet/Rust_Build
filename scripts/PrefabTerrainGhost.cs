extern alias wg;
using Godot;
using System.Threading.Tasks;
using WGen = wg::RustWorldGen;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Prefab terrain ghost: while a monument / mountain with a terrain stamp is selected or being placed, the height
// it would stamp is computed off the main thread (TerrainStamper on a copy of the height map — the game's own
// placement code) and drawn as a translucent overlay: orange where the stamp raises the terrain, blue where it
// lowers it (drawn on the current surface there). Recomputed when the prefab moves / rotates / scales (debounced); hidden when it matches the terrain.
public partial class Main
{
    bool _pftGhostOn = true;   // pref prefabTerrain/ghost
    MeshInstance3D _pgMesh;
    StandardMaterial3D _pgMat;
    string _pgKey, _pgPendingKey;   // key of the shown ghost / of the last seen target
    double _pgChangedAt;
    bool _pgBusy;
    int _pgGen;
    public string PgLast = "";   // last result (verifier / eval)
    bool _pgHold;                 // debug ghost: keep it until DebugPrefabTerrainGhostRelease

    void PftGhostClear()
    {
        if (_pgMesh != null && GodotObject.IsInstanceValid(_pgMesh)) _pgMesh.QueueFree();
        _pgMesh = null; _pgKey = null; _pgGen++;
    }
    void PftGhostInvalidate() { _pgKey = null; _pgPendingKey = null; }

    static bool PgCandidate(string path) => path != null && (path.Contains("/autospawn/", System.StringComparison.OrdinalIgnoreCase)
        || path.Contains("monument", System.StringComparison.OrdinalIgnoreCase) || path.Contains("mountain", System.StringComparison.OrdinalIgnoreCase));

    bool PgTarget(out string path, out GTransform xf)
    {
        path = null; xf = default;
        if (_placePath != null)
        {
            if (_ghostNode == null || !_ghostNode.Visible) return false;
            path = _placePath; xf = _ghostNode.GlobalTransform; return true;
        }
        if (!InstAlive(_selected) || _selection.Count > 1) return false;
        path = InstPath(_selected); xf = _selected.Node.GlobalTransform;
        return path != null;
    }

    // per-frame (_Process)
    void PftGhostTick()
    {
        if (_pgHold) return;
        if (!_pftGhostOn || _heightRaw == null || _genRunning || _pftBusy || !PgTarget(out string path, out var xf) || !PgCandidate(path)
            || (_pftHasStamp.TryGetValue(path, out bool has) && !has))
        {
            if (_pgMesh != null) PftGhostClear();
            _pgPendingKey = null;
            return;
        }
        var o = xf.Origin; var e = xf.Basis.GetEuler();
        string key = $"{path}|{o.X:F1}|{o.Y:F1}|{o.Z:F1}|{e.X:F2}|{e.Y:F2}|{e.Z:F2}|{xf.Basis.X.Length():F2}|{xf.Basis.Z.Length():F2}|{_undoTop}|{_undoStack.Count}";
        if (key == _pgKey) return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (key != _pgPendingKey) { _pgPendingKey = key; _pgChangedAt = now; return; }
        if (_pgBusy || now - _pgChangedAt < 0.15) return;
        if (!GenSourceValid) return;
        _ = PftGhostComputeAsync(path, xf, key);
    }

    async Task PftGhostComputeAsync(string path, GTransform xf, string key)
    {
        _pgBusy = true;
        int gen = ++_pgGen;
        var item = new PftItem { Path = path, Category = "Monument" };
        var b = xf.Basis; var eu = GodotQuatToUnityEuler(b.Orthonormalized().GetRotationQuaternion());
        item.Pos = new System.Numerics.Vector3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z);
        item.Euler = new System.Numerics.Vector3(eu.X, eu.Y, eu.Z);
        item.Scale = new System.Numerics.Vector3(b.X.Length(), b.Y.Length(), b.Z.Length());
        var heightRef = _heightRaw; int res = _heightRes;
        var lib = new WGen.TerrainStampMaps { WorldSize = _heightSize, BaseY = YOff, HeightRange = MaxH, HeightRes = res, Height = PftRev(_heightRaw, res, 1) };
        var sa = PftSourceArgs();
        WGen.TerrainStampResult r = null;
        try
        {
            r = await Task.Run(() =>
            {
                var src = PftSource(sa);
                if (src == null || !PftHasStamp(src, path)) return null;
                return WGen.TerrainStamper.Apply(lib, src, item.Path, item.Pos, item.Euler, item.Scale, item.Category);
            });
        }
        catch (System.Exception ex) { GD.PrintErr("[pftghost] " + ex.Message); }
        finally { _pgBusy = false; }
        _pgKey = key;
        if (gen != _pgGen || heightRef != _heightRaw) { _pgKey = null; return; }   // cleared / map replaced meanwhile
        if (_pgMesh != null && GodotObject.IsInstanceValid(_pgMesh)) _pgMesh.QueueFree();
        _pgMesh = null;
        if (r == null || !r.Applied || r.Height.IsEmpty) { PgLast = $"none ({r?.Message ?? "no stamp"})"; return; }
        _pgMesh = PgBuildMesh(lib.Height, r.Height, res, out int changed, out float maxUp, out float maxDown);
        PgLast = $"{System.IO.Path.GetFileNameWithoutExtension(path)}: {changed} height texels differ (up {maxUp:F1} m, down {maxDown:F1} m), rect {r.Height}";
        if (_pgMesh != null) AddChild(_pgMesh);
    }

    // Overlay of the stamped heights over the affected rect (library layout rect → editor rows res-1-z),
    // decimated to ≤ 200 cells a side; only quads touching a changed texel are emitted.
    MeshInstance3D PgBuildMesh(short[] libH, WGen.StampRect rc, int res, out int changed, out float maxUp, out float maxDown)
    {
        changed = 0; maxUp = 0f; maxDown = 0f;
        float mps = (float)_heightSize / (res - 1), half = _heightSize * 0.5f;
        int r0 = res - 1 - rc.Z1, r1 = res - 1 - rc.Z0, c0 = rc.X0, c1 = rc.X1;   // editor rows / cols
        int step = System.Math.Max(1, (int)System.Math.Ceiling(System.Math.Max(r1 - r0, c1 - c0) / 200.0));
        int nr = (r1 - r0) / step + 1, nc = (c1 - c0) / step + 1;
        if (nr < 2 || nc < 2) return null;
        var hNew = new float[nr * nc]; var dif = new float[nr * nc];
        for (int a = 0; a < nr; a++)
            for (int c = 0; c < nc; c++)
            {
                int er = r0 + a * step, ec = c0 + c * step;
                // max |delta| over the decimated cell so thin changes are not skipped
                float best = 0f, hn = 0f;
                for (int da = 0; da < step && er + da <= r1; da++)
                    for (int dc = 0; dc < step && ec + dc <= c1; dc++)
                    {
                        int i = (er + da) * res + ec + dc;
                        short nv = libH[(res - 1 - er - da) * res + ec + dc], ov = _heightRaw[i];
                        float d = (nv - ov) / 32766f * MaxH;
                        if (da == 0 && dc == 0) hn = YOff + System.Math.Max(nv, ov) / 32766f * MaxH;   // lowered parts sit on the current surface
                        if (System.Math.Abs(d) > System.Math.Abs(best)) best = d;
                        if (nv != ov) changed++;
                        if (d > maxUp) maxUp = d; if (-d > maxDown) maxDown = -d;
                    }
                hNew[a * nc + c] = hn; dif[a * nc + c] = best;
            }
        if (changed == 0) return null;
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var idxMap = new int[nr * nc]; System.Array.Fill(idxMap, -1);
        int nv2 = 0;
        float cell = mps * step;
        int V(int a, int c)
        {
            int k = a * nc + c;
            if (idxMap[k] >= 0) return idxMap[k];
            float h = hNew[k], d = dif[k];
            float hx = hNew[a * nc + System.Math.Min(c + 1, nc - 1)] - hNew[a * nc + System.Math.Max(c - 1, 0)];
            float hz = hNew[System.Math.Min(a + 1, nr - 1) * nc + c] - hNew[System.Math.Max(a - 1, 0) * nc + c];
            st.SetNormal(new Vector3(-hx / (2f * cell), 1f, -hz / (2f * cell)).Normalized());
            float t = Mathf.Clamp(System.Math.Abs(d) / 4f, 0f, 1f);
            var col = d >= 0 ? new Color(1f, 0.55f, 0.15f) : new Color(0.25f, 0.6f, 1f);
            col.A = System.Math.Abs(d) < 0.05f ? 0.1f : 0.2f + 0.25f * t;
            st.SetColor(col);
            st.AddVertex(new Vector3(-half + (c0 + c * step) * mps, h + 0.25f, -half + (r0 + a * step) * mps));
            return idxMap[k] = nv2++;
        }
        for (int a = 0; a + 1 < nr; a++)
            for (int c = 0; c + 1 < nc; c++)
            {
                bool any = false;
                for (int q = 0; q < 4 && !any; q++) any = System.Math.Abs(dif[(a + (q >> 1)) * nc + c + (q & 1)]) >= 0.05f;
                if (!any) continue;
                int i00 = V(a, c), i01 = V(a, c + 1), i10 = V(a + 1, c), i11 = V(a + 1, c + 1);
                // clockwise seen from above (Godot front face), like the terrain chunks
                st.AddIndex(i00); st.AddIndex(i01); st.AddIndex(i10);
                st.AddIndex(i01); st.AddIndex(i11); st.AddIndex(i10);
            }
        if (nv2 == 0) return null;
        _pgMat ??= new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Roughness = 0.9f,
            NoDepthTest = false,
        };
        return new MeshInstance3D { Name = "PrefabTerrainGhost", Mesh = st.Commit(), MaterialOverride = _pgMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
    }

}
