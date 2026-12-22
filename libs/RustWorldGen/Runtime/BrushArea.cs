// The editor's Cliff brush: limits the cliff and decor placement steps (PlaceCliffs, PlaceCliffsUniform, PlaceDecorUniform)
// to the cells painted with the brush. Off (null mask) for normal generation, so those steps run on the whole map as before.
// The mask is over the normalised map (row 0 = south, as TerrainMeta.NormalizeZ), Res × Res cells.
using UnityEngine;

namespace RustWorldGen
{
    public static class BrushArea
    {
        static bool[] _mask; static int _res;
        static float _nx0, _nz0, _nx1, _nz1;   // painted bounds, normalised

        public static bool On => _mask != null;

        public static void Set(bool[] mask, int res)
        {
            if (mask == null || res < 2 || mask.Length != res * res) { Clear(); return; }
            int c0 = res, c1 = -1, r0 = res, r1 = -1;
            for (int r = 0; r < res; r++) for (int c = 0; c < res; c++)
                if (mask[r * res + c]) { if (c < c0) c0 = c; if (c > c1) c1 = c; if (r < r0) r0 = r; if (r > r1) r1 = r; }
            if (c1 < 0) { Clear(); return; }
            _mask = mask; _res = res;
            _nx0 = c0 / (float)res; _nx1 = (c1 + 1) / (float)res; _nz0 = r0 / (float)res; _nz1 = (r1 + 1) / (float)res;
        }

        public static void Clear() { _mask = null; _res = 0; }

        /// <summary>True when brush mode is off, or the world point (x, z) is on a painted cell.</summary>
        public static bool Inside(float x, float z)
        {
            var m = _mask; if (m == null) return true;
            float nx = TerrainMeta.NormalizeX(x), nz = TerrainMeta.NormalizeZ(z);
            if (nx < 0f || nz < 0f || nx >= 1f || nz >= 1f) return false;
            return m[(int)(nz * _res) * _res + (int)(nx * _res)];
        }

        /// <summary>Shrinks a step's world bounds to the painted area (with a little margin); no change when off.</summary>
        public static void Clip(ref float x0, ref float z0, ref float x1, ref float z1)
        {
            if (_mask == null) return;
            Vector3 p = TerrainMeta.Position, s = TerrainMeta.Size;
            float m = 4f;
            x0 = Mathf.Max(x0, p.x + _nx0 * s.x - m); x1 = Mathf.Min(x1, p.x + _nx1 * s.x + m);
            z0 = Mathf.Max(z0, p.z + _nz0 * s.z - m); z1 = Mathf.Min(z1, p.z + _nz1 * s.z + m);
        }
    }
}
