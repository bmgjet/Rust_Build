using Godot;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// fix27: the outer foot of a portal's side walls (x = ±20.1 m in the exit piece's frame) must never float. The front fit
// fades out towards the headwall (the apron pass shapes the front, but leaves the wing ends alone), and the drawn ground
// between height vertices is bilinear, so on steep sides a vertex just in front of the headwall or just inside the wall
// pulled the ground at the foot below the floor (up to 2.3 m on a 4000 m map). Last pass of RtlHeightOp: every foot
// point from the slab's front edge to the headwall is lifted to floor + 0.15 m by raising the vertices of its cell that
// lie outside the wall (inside ones only up to just under the floor, hidden by the piece).
public partial class Main
{
    void RtlWallFeet(List<RtlPlaced> portals, Dictionary<int, float> want, System.Func<int, float> cur)   // Hook (RtlHeightOp)
    {
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float Get(int i) => want.TryGetValue(i, out var v) ? v : cur(i);
        foreach (var it in portals)
        {
            float F = it.Pos.Y, need = F + 0.15f;
            for (int pass = 0; pass < 3; pass++)
            {
                bool changed = false;
                foreach (int sd in new[] { -1, 1 })
                    foreach (float x in new[] { 20.1f, 20.4f })
                        for (float z = RtlSplitZ + RtlBlockFront; z <= -0.3f; z += 0.25f)
                        {
                            var w = RtlWorld(it, new Vector3(sd * x, 0, z));
                            float fj = (w.X + half) / mps, fi = (-w.Z + half) / mps;
                            int j = (int)fj, i = (int)fi;
                            if (j < 0 || i < 0 || j >= res - 1 || i >= res - 1) continue;
                            float u = fj - j, v = fi - i;
                            int[] id = { i * res + j, i * res + j + 1, (i + 1) * res + j, (i + 1) * res + j + 1 };
                            float[] wt = { (1 - u) * (1 - v), u * (1 - v), (1 - u) * v, u * v };
                            float h = 0f; for (int k = 0; k < 4; k++) h += Get(id[k]) * wt[k];
                            if (h >= need) continue;
                            // outside the wall: free to rise; inside it (under the wing): only up to just under the floor
                            float wOut = 0f; var outer = new bool[4];
                            for (int k = 0; k < 4; k++)
                            {
                                int r = id[k] / res, c = id[k] % res;
                                var l = RtlLocal(it, -half + c * mps, -(-half + r * mps));
                                outer[k] = Mathf.Abs(l.X) >= 19.6f;
                                if (!outer[k]) { float hv = Get(id[k]); if (hv < F - 0.1f) { h += (F - 0.1f - hv) * wt[k]; want[id[k]] = F - 0.1f; } }
                                else wOut += wt[k];
                            }
                            if (h >= need || wOut < 1e-3f) continue;
                            float up = (need - h) / wOut + 0.02f;
                            for (int k = 0; k < 4; k++) if (outer[k]) want[id[k]] = Get(id[k]) + up;
                            changed = true;
                        }
                if (!changed) break;
            }
        }
    }
}
