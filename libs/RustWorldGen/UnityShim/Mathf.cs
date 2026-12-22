using System;

namespace UnityEngine
{
    /// <summary>UnityEngine.Mathf with Unity's exact semantics (float math via System.Math, banker's RoundToInt, etc.).</summary>
    public static class Mathf
    {
        public const float PI = 3.1415927f;
        public const float Infinity = float.PositiveInfinity;
        public const float NegativeInfinity = float.NegativeInfinity;
        public const float Deg2Rad = 0.017453292f;
        public const float Rad2Deg = 57.29578f;
        public static readonly float Epsilon = 1.401298E-45f;

        public static float Sin(float f) => (float)Math.Sin(f);
        public static float Cos(float f) => (float)Math.Cos(f);
        public static float Tan(float f) => (float)Math.Tan(f);
        public static float Asin(float f) => (float)Math.Asin(f);
        public static float Acos(float f) => (float)Math.Acos(f);
        public static float Atan(float f) => (float)Math.Atan(f);
        public static float Atan2(float y, float x) => (float)Math.Atan2(y, x);
        public static float Sqrt(float f) => (float)Math.Sqrt(f);
        public static float Abs(float f) => Math.Abs(f);
        public static int Abs(int v) => Math.Abs(v);
        public static float Pow(float f, float p) => (float)Math.Pow(f, p);
        public static float Exp(float p) => (float)Math.Exp(p);
        public static float Log(float f, float p) => (float)Math.Log(f, p);
        public static float Log(float f) => (float)Math.Log(f);
        public static float Log10(float f) => (float)Math.Log10(f);
        public static float Ceil(float f) => (float)Math.Ceiling(f);
        public static float Floor(float f) => (float)Math.Floor(f);
        public static float Round(float f) => (float)Math.Round(f);
        public static int CeilToInt(float f) => (int)Math.Ceiling(f);
        public static int FloorToInt(float f) => (int)Math.Floor(f);
        public static int RoundToInt(float f) => (int)Math.Round(f);
        public static float Sign(float f) => f >= 0f ? 1f : -1f;

        public static float Min(float a, float b) => a < b ? a : b;
        public static float Max(float a, float b) => a > b ? a : b;
        public static int Min(int a, int b) => a < b ? a : b;
        public static int Max(int a, int b) => a > b ? a : b;
        public static float Min(params float[] v) { if (v.Length == 0) return 0f; float m = v[0]; for (int i = 1; i < v.Length; i++) if (v[i] < m) m = v[i]; return m; }
        public static float Max(params float[] v) { if (v.Length == 0) return 0f; float m = v[0]; for (int i = 1; i < v.Length; i++) if (v[i] > m) m = v[i]; return m; }
        public static int Min(params int[] v) { if (v.Length == 0) return 0; int m = v[0]; for (int i = 1; i < v.Length; i++) if (v[i] < m) m = v[i]; return m; }
        public static int Max(params int[] v) { if (v.Length == 0) return 0; int m = v[0]; for (int i = 1; i < v.Length; i++) if (v[i] > m) m = v[i]; return m; }

        public static float Clamp(float v, float min, float max) { if (v < min) v = min; else if (v > max) v = max; return v; }
        public static int Clamp(int v, int min, int max) { if (v < min) v = min; else if (v > max) v = max; return v; }
        public static float Clamp01(float v) { if (v < 0f) return 0f; if (v > 1f) return 1f; return v; }

        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);
        public static float LerpUnclamped(float a, float b, float t) => a + (b - a) * t;
        public static float LerpAngle(float a, float b, float t)
        {
            float d = Repeat(b - a, 360f);
            if (d > 180f) d -= 360f;
            return a + d * Clamp01(t);
        }
        public static float InverseLerp(float a, float b, float value) => a != b ? Clamp01((value - a) / (b - a)) : 0f;
        public static float MoveTowards(float current, float target, float maxDelta) => Math.Abs(target - current) <= maxDelta ? target : current + Sign(target - current) * maxDelta;
        public static float SmoothStep(float from, float to, float t)
        {
            t = Clamp01(t);
            t = -2f * t * t * t + 3f * t * t;
            return to * t + from * (1f - t);
        }
        public static bool Approximately(float a, float b) => Math.Abs(b - a) < Math.Max(1E-06f * Math.Max(Math.Abs(a), Math.Abs(b)), Epsilon * 8f);
        internal static bool CompareApproximately(float a, float b, float eps = 1E-06f) => Math.Abs(a - b) <= eps;

        public static float Repeat(float t, float length) => Clamp(t - Floor(t / length) * length, 0f, length);
        public static float PingPong(float t, float length) { t = Repeat(t, length * 2f); return length - Abs(t - length); }
        public static float DeltaAngle(float current, float target) { float d = Repeat(target - current, 360f); if (d > 180f) d -= 360f; return d; }

        public static bool IsPowerOfTwo(int v) => (v & (v - 1)) == 0;
        public static int NextPowerOfTwo(int v)
        {
            v -= 1; v |= v >> 16; v |= v >> 8; v |= v >> 4; v |= v >> 2; v |= v >> 1;
            return v + 1;
        }
        public static int ClosestPowerOfTwo(int v)
        {
            int next = NextPowerOfTwo(v), prev = next >> 1;
            return v - prev < next - v ? prev : next;
        }

        // Unity's Mathf.PerlinNoise: Ken Perlin's improved noise (2D slice), normalised as (n + 0.69) / 1.493, clamped.
        public static float PerlinNoise(float x, float y)
        {
            float v = (Perlin.Noise(x, y) + 0.69f) / 1.493f;
            return Clamp01(v);
        }

        static class Perlin
        {
            static readonly int[] perm = BuildPerm();
            static int[] BuildPerm()
            {
                int[] p = {151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,140,36,103,30,69,142,8,99,37,240,21,10,23,
                    190,6,148,247,120,234,75,0,26,197,62,94,252,219,203,117,35,11,32,57,177,33,88,237,149,56,87,174,20,125,136,171,168,68,175,
                    74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,60,211,133,230,220,105,92,41,55,46,245,40,244,102,143,54,65,25,63,161,
                    1,216,80,73,209,76,132,187,208,89,18,169,200,196,135,130,116,188,159,86,164,100,109,198,173,186,3,64,52,217,226,250,124,123,
                    5,202,38,147,118,126,255,82,85,212,207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,119,248,152,2,44,154,163,70,221,
                    153,101,155,167,43,172,9,129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,218,246,97,228,251,34,242,193,238,210,144,12,
                    191,179,162,241,81,51,145,235,249,14,239,107,49,192,214,31,181,199,106,157,184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,
                    93,222,114,67,29,24,72,243,141,128,195,78,66,215,61,156,180};
                int[] r = new int[512];
                for (int i = 0; i < 512; i++) r[i] = p[i & 255];
                return r;
            }
            static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
            static float L(float t, float a, float b) => a + t * (b - a);
            static float Grad(int hash, float x, float y)
            {
                int h = hash & 15;
                float u = h < 8 ? x : y;
                float v = h < 4 ? y : (h == 12 || h == 14 ? x : 0f);
                return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
            }
            public static float Noise(float x, float y)
            {
                int fx = (int)Math.Floor(x), fy = (int)Math.Floor(y);
                int X = fx & 255, Y = fy & 255;
                x -= fx; y -= fy;
                float u = Fade(x), v = Fade(y);
                int A = perm[X] + Y, AA = perm[A], AB = perm[A + 1], B = perm[X + 1] + Y, BA = perm[B], BB = perm[B + 1];
                return L(v, L(u, Grad(perm[AA], x, y), Grad(perm[BA], x - 1f, y)),
                            L(u, Grad(perm[AB], x, y - 1f), Grad(perm[BB], x - 1f, y - 1f)));
            }
        }
    }
}
