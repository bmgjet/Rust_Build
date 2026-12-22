using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using GAABB = Godot.Aabb;
using System.Threading.Tasks;

namespace RustBuild;

// gen41: "after a terrain change: remove floating / buried prefabs in this area". A generator step takes a snapshot of the
// heights it is about to change (TsBegin, Godot XZ rectangle), changes the terrain, then calls TsSettle: every prefab whose
// footprint (grown by the margin) touches a height point that changed is measured against the ground before and after.
//   • rocks, cliffs and other big pieces: the change left the base hanging (bottom above every ground sample under the
//     footprint while it touched the ground before) or swallowed it (ground over 85 % of its height, was not) → deleted.
//   • small things (trees, bushes, logs, decor, collectables…): moved up / down with the ground under their origin, or
//     deleted when they now stand in a terrain hole or inside the step's own new prefabs.
// Monuments, grouped prefabs (caves, sewers, user groups), the step's own prefabs and path / IO / tunnel pieces are never
// touched. The ops go into the step's undo list (one undo restores terrain and prefabs together).
public partial class Main
{
    sealed class TsSnap { public int R0, R1, C0, C1; public short[] H; }
    public string TsLast = "";

    TsSnap TsBegin(float x0, float z0, float x1, float z1)
    {
        if (_heightRaw == null) return null;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        var s = new TsSnap
        {
            C0 = System.Math.Clamp((int)((Mathf.Min(x0, x1) + half) / mps) - 1, 0, res - 1), C1 = System.Math.Clamp((int)((Mathf.Max(x0, x1) + half) / mps) + 2, 0, res - 1),
            R0 = System.Math.Clamp((int)((Mathf.Min(z0, z1) + half) / mps) - 1, 0, res - 1), R1 = System.Math.Clamp((int)((Mathf.Max(z0, z1) + half) / mps) + 2, 0, res - 1),
        };
        int w = s.C1 - s.C0 + 1, h = s.R1 - s.R0 + 1;
        s.H = new short[w * h];
        for (int r = 0; r < h; r++) System.Array.Copy(_heightRaw, (s.R0 + r) * res + s.C0, s.H, r * w, w);
        return s;
    }

    // Unity-space points (x, z) → snapshot of their bounding box grown by pad metres
    TsSnap TsBeginAround(IEnumerable<Vector3> unityPts, float pad)
    {
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        foreach (var p in unityPts) { x0 = Mathf.Min(x0, p.X); x1 = Mathf.Max(x1, p.X); z0 = Mathf.Min(z0, -p.Z); z1 = Mathf.Max(z1, -p.Z); }
        return x0 > x1 ? null : TsBegin(x0 - pad, z0 - pad, x1 + pad, z1 + pad);
    }

    // snapshot of a change already applied: height indices + their old values (e.g. a SculptOp's arrays)
    TsSnap TsSnapFromChange(IList<int> idx, IList<short> olds)
    {
        if (_heightRaw == null || idx == null || idx.Count == 0) return null;
        int res = _heightRes, r0 = int.MaxValue, r1 = int.MinValue, c0 = int.MaxValue, c1 = int.MinValue;
        foreach (int i in idx) { int r = i / res, c = i % res; r0 = System.Math.Min(r0, r); r1 = System.Math.Max(r1, r); c0 = System.Math.Min(c0, c); c1 = System.Math.Max(c1, c); }
        var s = new TsSnap { R0 = r0, R1 = r1, C0 = c0, C1 = c1 };
        int w = c1 - c0 + 1, h = r1 - r0 + 1;
        s.H = new short[w * h];
        for (int r = 0; r < h; r++) System.Array.Copy(_heightRaw, (r0 + r) * res + c0, s.H, r * w, w);
        for (int k = 0; k < idx.Count; k++) s.H[(idx[k] / res - r0) * w + idx[k] % res - c0] = olds[k];
        return s;
    }

    static bool TsTouchable(string p)
    {
        if (string.IsNullOrEmpty(p)) return false;
        string l = p.ToLowerInvariant();
        if (l.Contains("/monument/") || l.Contains("/caves/") || l.Contains("/dungeon") || l.Contains("sewer") || l.Contains("tunnel") || l.Contains("bridge")
            || l.Contains("/modding/") || l.Contains("/io/") || l.Contains("ladder") || l.Contains("zipline") || l.Contains("powerline") || l.Contains("water_treatment_pipe")
            || l.Contains("/sound/") || l.Contains("/effect") || l.Contains("oilrig") || l.Contains("iceberg") || l.Contains("ice_sheet") || l.Contains("unique_environment")) return false;
        return l.Contains("/autospawn/") || DcIsRock(l) || l.Contains("/nature/") || l.Contains("/foliage") || l.Contains("/decor") || l.Contains("/tree") || l.Contains("/bush")
            || l.Contains("/clutter") || l.Contains("/resource") || l.Contains("/collectable") || l.Contains("/props/");
    }

    /// <summary>After the terrain inside snap changed: settle / delete the prefabs it left floating or buried. keep = the step's own
    /// prefabs. Ops are applied and appended to ops. Returns how many were deleted / moved.</summary>
    (int deleted, int moved) TsSettle(TsSnap snap, ICollection<Inst> keep, List<IUndoable> ops, float margin = 3f)
    {
        TsLast = "";
        if (snap == null || _heightRaw == null || _tsDisabled) return (0, 0);
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        int w = snap.C1 - snap.C0 + 1, h = snap.R1 - snap.R0 + 1;
        // changed points (≥ 5 cm) as a prefix sum for box queries
        const short Eps = 2;   // 2 / 32766 × 1000 m ≈ 6 cm
        var sum = new int[(w + 1) * (h + 1)]; int changed = 0;
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                int d = System.Math.Abs(_heightRaw[(snap.R0 + r) * res + snap.C0 + c] - snap.H[r * w + c]) >= Eps ? 1 : 0; changed += d;
                sum[(r + 1) * (w + 1) + c + 1] = sum[r * (w + 1) + c + 1] + sum[(r + 1) * (w + 1) + c] - sum[r * (w + 1) + c] + d;
            }
        if (changed == 0) return (0, 0);
        bool Touches(float x0, float z0, float x1, float z1)
        {
            int c0 = System.Math.Clamp((int)Mathf.Floor((x0 + half) / mps) - snap.C0, 0, w), c1 = System.Math.Clamp((int)Mathf.Ceil((x1 + half) / mps) - snap.C0 + 1, 0, w);
            int r0 = System.Math.Clamp((int)Mathf.Floor((z0 + half) / mps) - snap.R0, 0, h), r1 = System.Math.Clamp((int)Mathf.Ceil((z1 + half) / mps) - snap.R0 + 1, 0, h);
            if (c1 <= c0 || r1 <= r0) return false;
            return sum[r1 * (w + 1) + c1] - sum[r0 * (w + 1) + c1] - sum[r1 * (w + 1) + c0] + sum[r0 * (w + 1) + c0] > 0;
        }
        float Old(float x, float z)
        {
            float fj = Mathf.Clamp((x + half) / mps, 0f, res - 1.001f), fi = Mathf.Clamp((z + half) / mps, 0f, res - 1.001f);
            int j = (int)fj, i = (int)fi; float u = fj - j, v = fi - i;
            float H(int ii, int jj)
            {
                int rr = ii - snap.R0, cc = jj - snap.C0;
                short raw = rr >= 0 && rr < h && cc >= 0 && cc < w ? snap.H[rr * w + cc] : _heightRaw[ii * res + jj];
                return YOff + raw / 32766f * MaxH;
            }
            return Mathf.Lerp(Mathf.Lerp(H(i, j), H(i, j + 1), u), Mathf.Lerp(H(i + 1, j), H(i + 1, j + 1), u), v);
        }
        float ax0 = -half + snap.C0 * mps - margin, ax1 = -half + snap.C1 * mps + margin, az0 = -half + snap.R0 * mps - margin, az1 = -half + snap.R1 * mps + margin;
        var keepSet = keep as HashSet<Inst> ?? new HashSet<Inst>(keep ?? (ICollection<Inst>)System.Array.Empty<Inst>());
        var keepBoxes = new List<GAABB>();
        foreach (var k in keepSet)
            if (InstAlive(k) && !IsTriggerVolume(InstPath(k) ?? "") && DcWorldAabb(k, out var kb) && kb.End.X >= ax0 - 50 && kb.Position.X <= ax1 + 50 && kb.End.Z >= az0 - 50 && kb.Position.Z <= az1 + 50)
            {   // only the parts above the ground count (buried tunnels may pass under rocks and cliffs, the generators keep them apart)
                var kc = kb.GetCenter(); float g = Mathf.Min(HeightAt(kc.X, kc.Z), Mathf.Min(HeightAt(kb.Position.X, kb.Position.Z), HeightAt(kb.End.X, kb.End.Z)));
                if (kb.End.Y < g + 0.3f) continue;
                if (kb.Position.Y < g - 0.5f) kb = new GAABB(new Vector3(kb.Position.X, g - 0.5f, kb.Position.Z), new Vector3(kb.Size.X, kb.End.Y - (g - 0.5f), kb.Size.Z));
                keepBoxes.Add(kb.Grow(0.25f));
            }
        int del = 0, mov = 0; var notes = new List<string>();
        foreach (var ins in instances.ToList())
        {
            if (!InstAlive(ins) || keepSet.Contains(ins) || ins.GroupId != 0 || !ins.Node.IsInsideTree()) continue;
            var o = ins.Node.GlobalPosition;
            if (o.X < ax0 - 60 || o.X > ax1 + 60 || o.Z < az0 - 60 || o.Z > az1 + 60) continue;
            string p = InstPath(ins);
            if (!TsTouchable(p) || !DcWorldAabb(ins, out var box)) continue;
            if (!Touches(box.Position.X - margin, box.Position.Z - margin, box.End.X + margin, box.End.Z + margin)) continue;
            bool rock = DcIsRock(p.ToLowerInvariant());
            float foot = Mathf.Max(box.Size.X, box.Size.Z);
            string why = null; float dy = 0;
            // small things whose middle stands inside the step's new prefabs (rocks overlapping rocks are left: they blend)
            var core = new GAABB(box.GetCenter() - new Vector3(box.Size.X * 0.15f, box.Size.Y * 0.5f, box.Size.Z * 0.15f), new Vector3(box.Size.X * 0.3f, box.Size.Y * 0.6f, box.Size.Z * 0.3f));
            bool inKeep = keepBoxes.Any(kb => kb.Intersects(core));
            if (!rock && foot <= 16f)
            {   // small: follow the ground under the origin
                float g0 = Old(o.X, o.Z), g1 = HeightAt(o.X, o.Z);
                if (Mathf.Abs(g1 - g0) < 0.15f && !inKeep) continue;
                if (inKeep) why = "inside the new prefabs";
                else if (DgAlphaBilinear(o.X, -o.Z) < 0.5f) why = "over a terrain hole";
                else dy = g1 - g0;
            }
            else
            {   // rocks / big pieces: base against the ground under the footprint (5 × 5 over its middle 70 %)
                string rockWhy = null; int? rockResult = rock ? FloatingRocksSettleRock(ins, Old, ops, out rockWhy) : null;   // rocks51 (FloatingRocks.cs): rocks by their mesh / rim, lowered ≤ 2 m or removed
                if (rockResult > 0) { if (rockResult == 2) del++; else mov++; if (notes.Count < 6) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} ({rockWhy})"); continue; }
                float tMax0 = float.MinValue, tMax1 = float.MinValue, tMin0 = float.MaxValue, tMin1 = float.MaxValue;
                var cc = box.GetCenter(); float hx = box.Size.X * 0.35f, hz = box.Size.Z * 0.35f; int hang = 0;
                for (int a = -2; a <= 2; a++)
                    for (int b = -2; b <= 2; b++)
                    {
                        float x = cc.X + a * hx * 0.5f, z = cc.Z + b * hz * 0.5f, t0 = Old(x, z), t1 = HeightAt(x, z);
                        tMax0 = Mathf.Max(tMax0, t0); tMax1 = Mathf.Max(tMax1, t1); tMin0 = Mathf.Min(tMin0, t0); tMin1 = Mathf.Min(tMin1, t1);
                        if (box.Position.Y > t1 + 0.5f && box.Position.Y <= t0 + 0.5f) hang++;   // ground pulled away from under it here
                    }
                float bot = box.Position.Y, sz = Mathf.Max(0.5f, box.Size.Y);
                float gap0 = bot - tMax0, gap1 = bot - tMax1, bur0 = (tMin0 - bot) / sz, bur1 = (tMin1 - bot) / sz;
                if (rockResult == null && gap1 > 0.3f && gap1 > gap0 + 0.25f) why = $"floating {gap1:0.0} m";
                else if (rockResult == null && hang >= 10) why = $"hanging over the lowered ground ({hang * 4} %)";
                else if (bur1 > 0.85f && bur1 > bur0 + 0.15f) why = $"buried {bur1 * 100:0} %";
                else continue;
            }
            if (why == null)
            {
                var before = ins.Node.GlobalTransform; var after = before; after.Origin += new Vector3(0, dy, 0);
                var top = new TransformOp(this, ins, before, after); top.DoRedo(); ops.Add(top); mov++;
            }
            else
            {
                var dop = new DeleteOp(this, ins, ins.Node.GetParent() as Node3D ?? world); dop.DoRedo(); ops.Add(dop); del++;
                if (notes.Count < 6) notes.Add($"{System.IO.Path.GetFileNameWithoutExtension(p)} ({why})");
            }
        }
        TsLast = $"{del} deleted, {mov} moved with the ground" + (notes.Count > 0 ? ": " + string.Join(", ", notes) : "");
        if (del + mov > 0) GD.Print("[settle] " + TsLast);
        return (del, mov);
    }

    // Prefabs in the snapshot area (grown by margin) whose base is not on the ground now (independent check for the verifiers):
    // touchable prefabs only, rocks by footprint, small ones by origin (> 0.6 m above / 2.5 m under the ground).
    Dictionary<Inst, string> TsCheckArea(TsSnap snap, float margin, ICollection<Inst> keep)
    {
        var bad = new Dictionary<Inst, string>();
        if (snap == null) return bad;
        int res = _heightRes; float half = _heightSize * 0.5f, mps = _heightSize / (float)(res - 1);
        float ax0 = -half + snap.C0 * mps - margin, ax1 = -half + snap.C1 * mps + margin, az0 = -half + snap.R0 * mps - margin, az1 = -half + snap.R1 * mps + margin;
        var keepSet = keep as HashSet<Inst> ?? new HashSet<Inst>(keep ?? (ICollection<Inst>)System.Array.Empty<Inst>());
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || keepSet.Contains(ins) || ins.GroupId != 0 || !ins.Node.IsInsideTree()) continue;
            var o = ins.Node.GlobalPosition;
            if (o.X < ax0 || o.X > ax1 || o.Z < az0 || o.Z > az1) continue;
            string p = InstPath(ins);
            if (!TsTouchable(p) || !DcWorldAabb(ins, out var box)) continue;
            bool rock = DcIsRock(p.ToLowerInvariant());
            if (!rock && Mathf.Max(box.Size.X, box.Size.Z) <= 16f)
            {
                float g = HeightAt(o.X, o.Z);
                if (o.Y > g + 0.6f || o.Y < g - 2.5f || DgAlphaBilinear(o.X, -o.Z) < 0.5f) bad[ins] = ($"{System.IO.Path.GetFileNameWithoutExtension(p)} at ({o.X:0}, {-o.Z:0}) origin {o.Y - g:+0.0;-0.0} m");
                continue;
            }
            var cc = box.GetCenter(); float hx = box.Size.X * 0.35f, hz = box.Size.Z * 0.35f, tMax = float.MinValue, tMin = float.MaxValue;
            for (int a = -2; a <= 2; a++) for (int b = -2; b <= 2; b++) { float t = HeightAt(cc.X + a * hx * 0.5f, cc.Z + b * hz * 0.5f); tMax = Mathf.Max(tMax, t); tMin = Mathf.Min(tMin, t); }
            if (box.Position.Y - tMax > 0.6f) bad[ins] = $"{System.IO.Path.GetFileNameWithoutExtension(p)} at ({o.X:0}, {-o.Z:0}) floating {box.Position.Y - tMax:0.0} m";
            else if (box.End.Y < tMin - 0.2f) bad[ins] = $"{System.IO.Path.GetFileNameWithoutExtension(p)} at ({o.X:0}, {-o.Z:0}) buried";
        }
        return bad;
    }

    bool _tsDisabled;
}
