using System;
using System.Globalization;

namespace UnityEngine
{
    /// <summary>Unity Matrix4x4 (column-major mRC fields; MultiplyPoint3x4 etc. as in the C# reference source).</summary>
    [Serializable]
    public struct Matrix4x4 : IEquatable<Matrix4x4>
    {
        public float m00, m10, m20, m30;
        public float m01, m11, m21, m31;
        public float m02, m12, m22, m32;
        public float m03, m13, m23, m33;

        public Matrix4x4(Vector4 c0, Vector4 c1, Vector4 c2, Vector4 c3)
        {
            m00 = c0.x; m01 = c1.x; m02 = c2.x; m03 = c3.x;
            m10 = c0.y; m11 = c1.y; m12 = c2.y; m13 = c3.y;
            m20 = c0.z; m21 = c1.z; m22 = c2.z; m23 = c3.z;
            m30 = c0.w; m31 = c1.w; m32 = c2.w; m33 = c3.w;
        }

        public float this[int row, int column]
        {
            get => this[row + column * 4];
            set => this[row + column * 4] = value;
        }
        public float this[int index]
        {
            get => index switch
            {
                0 => m00, 1 => m10, 2 => m20, 3 => m30, 4 => m01, 5 => m11, 6 => m21, 7 => m31,
                8 => m02, 9 => m12, 10 => m22, 11 => m32, 12 => m03, 13 => m13, 14 => m23, 15 => m33,
                _ => throw new IndexOutOfRangeException()
            };
            set
            {
                switch (index)
                {
                    case 0: m00 = value; break; case 1: m10 = value; break; case 2: m20 = value; break; case 3: m30 = value; break;
                    case 4: m01 = value; break; case 5: m11 = value; break; case 6: m21 = value; break; case 7: m31 = value; break;
                    case 8: m02 = value; break; case 9: m12 = value; break; case 10: m22 = value; break; case 11: m32 = value; break;
                    case 12: m03 = value; break; case 13: m13 = value; break; case 14: m23 = value; break; case 15: m33 = value; break;
                    default: throw new IndexOutOfRangeException();
                }
            }
        }

        public static Matrix4x4 zero => default;
        public static Matrix4x4 identity => new Matrix4x4 { m00 = 1f, m11 = 1f, m22 = 1f, m33 = 1f };

        public Vector4 GetColumn(int i) => new Vector4(this[0, i], this[1, i], this[2, i], this[3, i]);
        public Vector4 GetRow(int i) => new Vector4(this[i, 0], this[i, 1], this[i, 2], this[i, 3]);
        public void SetColumn(int i, Vector4 c) { this[0, i] = c.x; this[1, i] = c.y; this[2, i] = c.z; this[3, i] = c.w; }
        public void SetRow(int i, Vector4 r) { this[i, 0] = r.x; this[i, 1] = r.y; this[i, 2] = r.z; this[i, 3] = r.w; }

        public static Matrix4x4 Translate(Vector3 v) { var m = identity; m.m03 = v.x; m.m13 = v.y; m.m23 = v.z; return m; }
        public static Matrix4x4 Scale(Vector3 v) => new Matrix4x4 { m00 = v.x, m11 = v.y, m22 = v.z, m33 = 1f };
        public static Matrix4x4 Rotate(Quaternion q) => TRS(Vector3.zero, q, Vector3.one);

        public static Matrix4x4 TRS(Vector3 pos, Quaternion q, Vector3 s)
        {
            Matrix3 r = Quaternion.QuaternionToMatrix(q);
            var m = new Matrix4x4();
            m.m00 = r[0, 0] * s.x; m.m01 = r[0, 1] * s.y; m.m02 = r[0, 2] * s.z; m.m03 = pos.x;
            m.m10 = r[1, 0] * s.x; m.m11 = r[1, 1] * s.y; m.m12 = r[1, 2] * s.z; m.m13 = pos.y;
            m.m20 = r[2, 0] * s.x; m.m21 = r[2, 1] * s.y; m.m22 = r[2, 2] * s.z; m.m23 = pos.z;
            m.m33 = 1f;
            return m;
        }
        public void SetTRS(Vector3 pos, Quaternion q, Vector3 s) { this = TRS(pos, q, s); }

        public static Matrix4x4 operator *(Matrix4x4 l, Matrix4x4 r)
        {
            Matrix4x4 res = default;
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    res[i, j] = l[i, 0] * r[0, j] + l[i, 1] * r[1, j] + l[i, 2] * r[2, j] + l[i, 3] * r[3, j];
            return res;
        }
        public static Vector4 operator *(Matrix4x4 l, Vector4 v) => new Vector4(
            l.m00 * v.x + l.m01 * v.y + l.m02 * v.z + l.m03 * v.w,
            l.m10 * v.x + l.m11 * v.y + l.m12 * v.z + l.m13 * v.w,
            l.m20 * v.x + l.m21 * v.y + l.m22 * v.z + l.m23 * v.w,
            l.m30 * v.x + l.m31 * v.y + l.m32 * v.z + l.m33 * v.w);

        public Vector3 MultiplyPoint(Vector3 p)
        {
            Vector3 r;
            r.x = m00 * p.x + m01 * p.y + m02 * p.z + m03;
            r.y = m10 * p.x + m11 * p.y + m12 * p.z + m13;
            r.z = m20 * p.x + m21 * p.y + m22 * p.z + m23;
            float w = 1f / (m30 * p.x + m31 * p.y + m32 * p.z + m33);
            r.x *= w; r.y *= w; r.z *= w;
            return r;
        }
        public Vector3 MultiplyPoint3x4(Vector3 p)
        {
            Vector3 r;
            r.x = m00 * p.x + m01 * p.y + m02 * p.z + m03;
            r.y = m10 * p.x + m11 * p.y + m12 * p.z + m13;
            r.z = m20 * p.x + m21 * p.y + m22 * p.z + m23;
            return r;
        }
        public Vector3 MultiplyVector(Vector3 v)
        {
            Vector3 r;
            r.x = m00 * v.x + m01 * v.y + m02 * v.z;
            r.y = m10 * v.x + m11 * v.y + m12 * v.z;
            r.z = m20 * v.x + m21 * v.y + m22 * v.z;
            return r;
        }

        public Vector3 lossyScale => new Vector3(new Vector3(m00, m10, m20).magnitude, new Vector3(m01, m11, m21).magnitude, new Vector3(m02, m12, m22).magnitude);
        public Quaternion rotation
        {
            get
            {
                Vector3 s = lossyScale;
                var r = Matrix3.FromBasis(new Vector3(m00, m10, m20) / s.x, new Vector3(m01, m11, m21) / s.y, new Vector3(m02, m12, m22) / s.z);
                return Quaternion.MatrixToQuaternion(r);
            }
        }

        public Matrix4x4 transpose
        {
            get { Matrix4x4 t = default; for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) t[i, j] = this[j, i]; return t; }
        }

        /// <summary>Full 4x4 inverse (Unity Matrix4x4f::Invert_Full); returns zero matrix if singular.</summary>
        public Matrix4x4 inverse
        {
            get
            {
                double[] a = new double[16];
                for (int i = 0; i < 16; i++) a[i] = this[i % 4, i / 4];
                double[] inv = new double[16];
                // cofactor expansion on row-major copy a[r*4+c]
                double[] m = new double[16];
                for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) m[r * 4 + c] = this[r, c];
                inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
                inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
                inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
                inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
                inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
                inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
                inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
                inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
                inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
                inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
                inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
                inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
                inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
                inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
                inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
                inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];
                double det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
                if (det == 0) return zero;
                det = 1.0 / det;
                Matrix4x4 res = default;
                for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) res[r, c] = (float)(inv[r * 4 + c] * det);
                return res;
            }
        }

        public bool Equals(Matrix4x4 o) { for (int i = 0; i < 16; i++) if (this[i] != o[i]) return false; return true; }
        public override bool Equals(object o) => o is Matrix4x4 m && Equals(m);
        public override int GetHashCode() => m00.GetHashCode() ^ m11.GetHashCode() ^ m22.GetHashCode() ^ m03.GetHashCode();
        public static bool operator ==(Matrix4x4 a, Matrix4x4 b) => a.Equals(b);
        public static bool operator !=(Matrix4x4 a, Matrix4x4 b) => !a.Equals(b);
    }

    [Serializable]
    public struct Bounds : IEquatable<Bounds>
    {
        Vector3 m_Center, m_Extents;
        public Bounds(Vector3 center, Vector3 size) { m_Center = center; m_Extents = size * 0.5f; }
        public Vector3 center { get => m_Center; set => m_Center = value; }
        public Vector3 extents { get => m_Extents; set => m_Extents = value; }
        public Vector3 size { get => m_Extents * 2f; set => m_Extents = value * 0.5f; }
        public Vector3 min { get => m_Center - m_Extents; set => SetMinMax(value, max); }
        public Vector3 max { get => m_Center + m_Extents; set => SetMinMax(min, value); }
        public void SetMinMax(Vector3 min, Vector3 max) { m_Extents = (max - min) * 0.5f; m_Center = min + m_Extents; }
        public void Encapsulate(Vector3 p) => SetMinMax(Vector3.Min(min, p), Vector3.Max(max, p));
        public void Encapsulate(Bounds b) { Encapsulate(b.center - b.extents); Encapsulate(b.center + b.extents); }
        public void Expand(float amount) { amount *= 0.5f; m_Extents += new Vector3(amount, amount, amount); }
        public void Expand(Vector3 amount) { m_Extents += amount * 0.5f; }
        public bool Contains(Vector3 p)
        {
            Vector3 mn = min, mx = max;
            return p.x >= mn.x && p.x <= mx.x && p.y >= mn.y && p.y <= mx.y && p.z >= mn.z && p.z <= mx.z;
        }
        public bool Intersects(Bounds b)
        {
            Vector3 a0 = min, a1 = max, b0 = b.min, b1 = b.max;
            return a0.x <= b1.x && a1.x >= b0.x && a0.y <= b1.y && a1.y >= b0.y && a0.z <= b1.z && a1.z >= b0.z;
        }
        public Vector3 ClosestPoint(Vector3 p) => Vector3.Min(Vector3.Max(p, min), max);
        public float SqrDistance(Vector3 p) => (ClosestPoint(p) - p).sqrMagnitude;
        public bool IntersectRay(Ray ray) => IntersectRay(ray, out _);
        public bool IntersectRay(Ray ray, out float distance)
        {
            // slab test
            float tmin = float.NegativeInfinity, tmax = float.PositiveInfinity;
            Vector3 mn = min, mx = max;
            for (int i = 0; i < 3; i++)
            {
                float o = ray.origin[i], d = ray.direction[i];
                if (Math.Abs(d) < 1e-12f)
                {
                    if (o < mn[i] || o > mx[i]) { distance = 0f; return false; }
                }
                else
                {
                    float t1 = (mn[i] - o) / d, t2 = (mx[i] - o) / d;
                    if (t1 > t2) (t1, t2) = (t2, t1);
                    if (t1 > tmin) tmin = t1;
                    if (t2 < tmax) tmax = t2;
                    if (tmin > tmax) { distance = 0f; return false; }
                }
            }
            if (tmax < 0f) { distance = 0f; return false; }
            distance = tmin < 0f ? 0f : tmin;
            return true;
        }
        public bool Equals(Bounds o) => m_Center.Equals(o.m_Center) && m_Extents.Equals(o.m_Extents);
        public override bool Equals(object o) => o is Bounds b && Equals(b);
        public override int GetHashCode() => m_Center.GetHashCode() ^ (m_Extents.GetHashCode() << 2);
        public static bool operator ==(Bounds a, Bounds b) => a.center == b.center && a.extents == b.extents;
        public static bool operator !=(Bounds a, Bounds b) => !(a == b);
        public override string ToString() => $"Center: {m_Center}, Extents: {m_Extents}";
    }

    public struct Ray
    {
        Vector3 m_Origin, m_Direction;
        public Ray(Vector3 origin, Vector3 direction) { m_Origin = origin; m_Direction = direction.normalized; }
        public Vector3 origin { get => m_Origin; set => m_Origin = value; }
        public Vector3 direction { get => m_Direction; set => m_Direction = value.normalized; }
        public Vector3 GetPoint(float d) => m_Origin + m_Direction * d;
    }

    public struct RaycastHit
    {
        public Vector3 point;
        public Vector3 normal;
        public float distance;
        public Collider collider { get; set; }
        public Transform transform => collider != null ? collider.transform : null;
    }

    [Serializable]
    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float width, float height) { this.x = x; this.y = y; this.width = width; this.height = height; }
        public Rect(Vector2 position, Vector2 size) { x = position.x; y = position.y; width = size.x; height = size.y; }
        public float xMin { get => x; set { float xm = xMax; x = value; width = xm - x; } }
        public float yMin { get => y; set { float ym = yMax; y = value; height = ym - y; } }
        public float xMax { get => x + width; set => width = value - x; }
        public float yMax { get => y + height; set => height = value - y; }
        public Vector2 min => new Vector2(xMin, yMin);
        public Vector2 max => new Vector2(xMax, yMax);
        public Vector2 center => new Vector2(x + width / 2f, y + height / 2f);
        public Vector2 size => new Vector2(width, height);
        public Vector2 position => new Vector2(x, y);
        public bool Contains(Vector2 p) => p.x >= xMin && p.x < xMax && p.y >= yMin && p.y < yMax;
        public bool Contains(Vector3 p) => Contains(new Vector2(p.x, p.y));
        public bool Overlaps(Rect o) => o.xMax > xMin && o.xMin < xMax && o.yMax > yMin && o.yMin < yMax;
    }

    [Serializable]
    public struct Color : IEquatable<Color>
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public Color(float r, float g, float b) { this.r = r; this.g = g; this.b = b; a = 1f; }
        public static Color white => new Color(1f, 1f, 1f, 1f);
        public static Color black => new Color(0f, 0f, 0f, 1f);
        public static Color clear => new Color(0f, 0f, 0f, 0f);
        public static Color red => new Color(1f, 0f, 0f, 1f);
        public static Color green => new Color(0f, 1f, 0f, 1f);
        public static Color blue => new Color(0f, 0f, 1f, 1f);
        public static Color yellow => new Color(1f, 0.92156863f, 0.015686275f, 1f);
        public static Color gray => new Color(0.5f, 0.5f, 0.5f, 1f);
        public static Color grey => gray;
        public static Color magenta => new Color(1f, 0f, 1f, 1f);
        public static Color cyan => new Color(0f, 1f, 1f, 1f);
        public static Color Lerp(Color a, Color b, float t) { t = Mathf.Clamp01(t); return new Color(a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t, a.a + (b.a - a.a) * t); }
        public static Color operator *(Color c, float f) => new Color(c.r * f, c.g * f, c.b * f, c.a * f);
        public static Color operator *(float f, Color c) => new Color(c.r * f, c.g * f, c.b * f, c.a * f);
        public static Color operator *(Color a, Color b) => new Color(a.r * b.r, a.g * b.g, a.b * b.b, a.a * b.a);
        public static Color operator -(Color a, Color b) => new Color(a.r - b.r, a.g - b.g, a.b - b.b, a.a - b.a);
        public static Color operator /(Color c, float f) => new Color(c.r / f, c.g / f, c.b / f, c.a / f);
        public static Color operator +(Color a, Color b) => new Color(a.r + b.r, a.g + b.g, a.b + b.b, a.a + b.a);
        public static implicit operator Vector4(Color c) => new Vector4(c.r, c.g, c.b, c.a);
        public static implicit operator Color(Vector4 v) => new Color(v.x, v.y, v.z, v.w);
        public float this[int i] => i switch { 0 => r, 1 => g, 2 => b, 3 => a, _ => throw new IndexOutOfRangeException() };
        public bool Equals(Color o) => r == o.r && g == o.g && b == o.b && a == o.a;
        public override bool Equals(object o) => o is Color c && Equals(c);
        public override int GetHashCode() => r.GetHashCode() ^ (g.GetHashCode() << 2) ^ (b.GetHashCode() >> 2) ^ (a.GetHashCode() >> 1);
        public static bool operator ==(Color a, Color b) => (Vector4)a == (Vector4)b;
        public static bool operator !=(Color a, Color b) => !(a == b);
        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "RGBA({0:F3}, {1:F3}, {2:F3}, {3:F3})", r, g, b, a);
    }

    [Serializable]
    public struct Color32
    {
        public byte r, g, b, a;
        public Color32(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
        // Unity: (byte)Mathf.Round(Mathf.Clamp01(c) * 255f)
        public static implicit operator Color32(Color c) => new Color32(
            (byte)Mathf.Round(Mathf.Clamp01(c.r) * 255f), (byte)Mathf.Round(Mathf.Clamp01(c.g) * 255f),
            (byte)Mathf.Round(Mathf.Clamp01(c.b) * 255f), (byte)Mathf.Round(Mathf.Clamp01(c.a) * 255f));
        public static implicit operator Color(Color32 c) => new Color(c.r / 255f, c.g / 255f, c.b / 255f, c.a / 255f);
        public override string ToString() => $"RGBA({r}, {g}, {b}, {a})";
    }

    public struct Plane
    {
        public Vector3 normal; public float distance;
        public Plane(Vector3 inNormal, Vector3 inPoint) { normal = inNormal.normalized; distance = -Vector3.Dot(normal, inPoint); }
        public float GetDistanceToPoint(Vector3 p) => Vector3.Dot(normal, p) + distance;
        public bool GetSide(Vector3 p) => GetDistanceToPoint(p) > 0f;
        public bool Raycast(Ray ray, out float enter)
        {
            float vdot = Vector3.Dot(ray.direction, normal), ndot = -Vector3.Dot(ray.origin, normal) - distance;
            if (Mathf.Approximately(vdot, 0f)) { enter = 0f; return false; }
            enter = ndot / vdot; return enter > 0f;
        }
    }
}
