using System;
using System.Globalization;

namespace UnityEngine
{
    /// <summary>Unity quaternion. Euler order ZXY (q = qY * qX * qZ), eulerAngles via Unity's MatrixToEuler + MakePositive.</summary>
    [Serializable]
    public struct Quaternion : IEquatable<Quaternion>
    {
        public const float kEpsilon = 1E-06f;
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }

        public static Quaternion identity => new Quaternion(0f, 0f, 0f, 1f);

        public float this[int i]
        {
            get => i switch { 0 => x, 1 => y, 2 => z, 3 => w, _ => throw new IndexOutOfRangeException() };
            set { switch (i) { case 0: x = value; break; case 1: y = value; break; case 2: z = value; break; case 3: w = value; break; default: throw new IndexOutOfRangeException(); } }
        }

        public void Set(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }

        public static Quaternion operator *(Quaternion l, Quaternion r) => new Quaternion(
            l.w * r.x + l.x * r.w + l.y * r.z - l.z * r.y,
            l.w * r.y + l.y * r.w + l.z * r.x - l.x * r.z,
            l.w * r.z + l.z * r.w + l.x * r.y - l.y * r.x,
            l.w * r.w - l.x * r.x - l.y * r.y - l.z * r.z);

        public static Vector3 operator *(Quaternion q, Vector3 p)
        {
            float num = q.x * 2f, num2 = q.y * 2f, num3 = q.z * 2f;
            float num4 = q.x * num, num5 = q.y * num2, num6 = q.z * num3;
            float num7 = q.x * num2, num8 = q.x * num3, num9 = q.y * num3;
            float num10 = q.w * num, num11 = q.w * num2, num12 = q.w * num3;
            Vector3 r;
            r.x = (1f - (num5 + num6)) * p.x + (num7 - num12) * p.y + (num8 + num11) * p.z;
            r.y = (num7 + num12) * p.x + (1f - (num4 + num6)) * p.y + (num9 - num10) * p.z;
            r.z = (num8 - num11) * p.x + (num9 + num10) * p.y + (1f - (num4 + num5)) * p.z;
            return r;
        }

        public static float Dot(Quaternion a, Quaternion b) => a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        static bool IsEqualUsingDot(float dot) => dot > 0.999999f;
        public static bool operator ==(Quaternion a, Quaternion b) => IsEqualUsingDot(Dot(a, b));
        public static bool operator !=(Quaternion a, Quaternion b) => !(a == b);

        public static float Angle(Quaternion a, Quaternion b)
        {
            float dot = Math.Min(Math.Abs(Dot(a, b)), 1f);
            return IsEqualUsingDot(dot) ? 0f : (float)Math.Acos(dot) * 2f * 57.29578f;
        }

        public static Quaternion Inverse(Quaternion q) => new Quaternion(-q.x, -q.y, -q.z, q.w);   // Unity: conjugate

        public static Quaternion Normalize(Quaternion q)
        {
            float m = (float)Math.Sqrt(Dot(q, q));
            return m < Mathf.Epsilon ? identity : new Quaternion(q.x / m, q.y / m, q.z / m, q.w / m);
        }
        public Quaternion normalized => Normalize(this);
        public void Normalize() { this = Normalize(this); }

        // --- construction -------------------------------------------------------------------------------------
        public static Quaternion Euler(float x, float y, float z) => EulerRad(x * 0.017453292f, y * 0.017453292f, z * 0.017453292f);
        public static Quaternion Euler(Vector3 e) => Euler(e.x, e.y, e.z);

        static Quaternion EulerRad(float ex, float ey, float ez)
        {
            float cX = (float)Math.Cos(ex / 2f), sX = (float)Math.Sin(ex / 2f);
            float cY = (float)Math.Cos(ey / 2f), sY = (float)Math.Sin(ey / 2f);
            float cZ = (float)Math.Cos(ez / 2f), sZ = (float)Math.Sin(ez / 2f);
            var qX = new Quaternion(sX, 0f, 0f, cX);
            var qY = new Quaternion(0f, sY, 0f, cY);
            var qZ = new Quaternion(0f, 0f, sZ, cZ);
            return (qY * qX) * qZ;
        }

        public static Quaternion AngleAxis(float angleDeg, Vector3 axis) => AngleAxisRad(axis, angleDeg * 0.017453292f);

        internal static Quaternion AngleAxisRad(Vector3 axis, float angle)
        {
            float mag = axis.magnitude;
            if (mag > 1E-06f)
            {
                float half = angle * 0.5f;
                float s = (float)Math.Sin(half) / mag;
                return new Quaternion(s * axis.x, s * axis.y, s * axis.z, (float)Math.Cos(half));
            }
            return identity;
        }

        public void ToAngleAxis(out float angle, out Vector3 axis)
        {
            var q = Normalize(this);
            angle = 2f * (float)Math.Acos(Mathf.Clamp(q.w, -1f, 1f)) * 57.29578f;
            float s = (float)Math.Sqrt(1f - q.w * q.w);
            axis = s > 1E-05f ? new Vector3(q.x / s, q.y / s, q.z / s) : Vector3.right;
        }

        public static Quaternion LookRotation(Vector3 forward) => LookRotation(forward, Vector3.up);

        public static Quaternion LookRotation(Vector3 forward, Vector3 upwards)
        {
            if (LookRotationToMatrix(forward, upwards, out Matrix3 m)) return MatrixToQuaternion(m);
            float mag = forward.magnitude;
            if (mag > 1E-05f) return FromToRotation(Vector3.forward, forward / mag);
            Debug.Log("Look rotation viewing vector is zero");
            return identity;
        }

        public static Quaternion FromToRotation(Vector3 from, Vector3 to)
        {
            Matrix3 m = Matrix3.FromToRotation(Vector3.Normalize(from), Vector3.Normalize(to));
            return MatrixToQuaternion(m);
        }

        public static Quaternion RotateTowards(Quaternion from, Quaternion to, float maxDegrees)
        {
            float a = Angle(from, to);
            return a == 0f ? to : SlerpUnclamped(from, to, Math.Min(1f, maxDegrees / a));
        }

        public static Quaternion Slerp(Quaternion a, Quaternion b, float t) => SlerpUnclamped(a, b, Mathf.Clamp01(t));
        public static Quaternion SlerpUnclamped(Quaternion q1, Quaternion q2, float t)
        {
            float dot = Dot(q1, q2);
            Quaternion tmp = q2;
            if (dot < 0f) { dot = -dot; tmp = new Quaternion(-q2.x, -q2.y, -q2.z, -q2.w); }
            if (dot < 0.95f)
            {
                float angle = (float)Math.Acos(dot);
                float sinadiv = 1f / (float)Math.Sin(angle);
                float sinat = (float)Math.Sin(angle * t);
                float sinaomt = (float)Math.Sin(angle * (1f - t));
                return new Quaternion((q1.x * sinaomt + tmp.x * sinat) * sinadiv, (q1.y * sinaomt + tmp.y * sinat) * sinadiv,
                                      (q1.z * sinaomt + tmp.z * sinat) * sinadiv, (q1.w * sinaomt + tmp.w * sinat) * sinadiv);
            }
            return Lerp(q1, tmp, t);
        }
        public static Quaternion Lerp(Quaternion a, Quaternion b, float t)
        {
            Quaternion r = Dot(a, b) < 0f
                ? new Quaternion(a.x + t * (-b.x - a.x), a.y + t * (-b.y - a.y), a.z + t * (-b.z - a.z), a.w + t * (-b.w - a.w))
                : new Quaternion(a.x + t * (b.x - a.x), a.y + t * (b.y - a.y), a.z + t * (b.z - a.z), a.w + t * (b.w - a.w));
            return Normalize(r);
        }

        // --- euler extraction (Unity QuaternionToEuler: quaternion -> 3x3 -> MatrixToEuler, YXZ) ---------------
        public Vector3 eulerAngles
        {
            get
            {
                Matrix3 m = QuaternionToMatrix(this);
                Vector3 v = MatrixToEulerRad(m) * 57.29578f;
                return MakePositive(v);
            }
            set => this = Euler(value);
        }

        static Vector3 MakePositive(Vector3 euler)
        {
            const float negativeFlip = -0.0057295775f;   // -0.0001 rad in degrees
            const float positiveFlip = 360f + negativeFlip;
            if (euler.x < negativeFlip) euler.x += 360f; else if (euler.x > positiveFlip) euler.x -= 360f;
            if (euler.y < negativeFlip) euler.y += 360f; else if (euler.y > positiveFlip) euler.y -= 360f;
            if (euler.z < negativeFlip) euler.z += 360f; else if (euler.z > positiveFlip) euler.z -= 360f;
            return euler;
        }

        static Vector3 MatrixToEulerRad(Matrix3 m)
        {
            Vector3 v;
            if (m[1, 2] < 0.999f)
            {
                if (m[1, 2] > -0.999f)
                {
                    v.x = (float)Math.Asin(-m[1, 2]);
                    v.y = (float)Math.Atan2(m[0, 2], m[2, 2]);
                    v.z = (float)Math.Atan2(m[1, 0], m[1, 1]);
                }
                else
                {
                    v.x = (float)Math.PI * 0.5f;
                    v.y = (float)Math.Atan2(m[0, 1], m[0, 0]);
                    v.z = 0f;
                }
            }
            else
            {
                v.x = -(float)Math.PI * 0.5f;
                v.y = (float)Math.Atan2(-m[0, 1], m[0, 0]);
                v.z = 0f;
            }
            return v;
        }

        internal static Matrix3 QuaternionToMatrix(Quaternion q)
        {
            float x = q.x * 2f, y = q.y * 2f, z = q.z * 2f;
            float xx = q.x * x, yy = q.y * y, zz = q.z * z;
            float xy = q.x * y, xz = q.x * z, yz = q.y * z;
            float wx = q.w * x, wy = q.w * y, wz = q.w * z;
            var m = new Matrix3();
            m.d[0] = 1f - (yy + zz); m.d[1] = xy + wz; m.d[2] = xz - wy;
            m.d[3] = xy - wz; m.d[4] = 1f - (xx + zz); m.d[5] = yz + wx;
            m.d[6] = xz + wy; m.d[7] = yz - wx; m.d[8] = 1f - (xx + yy);
            return m;
        }

        internal static Quaternion MatrixToQuaternion(Matrix3 k)
        {
            Quaternion q = default;
            float trace = k[0, 0] + k[1, 1] + k[2, 2];
            if (trace > 0f)
            {
                float root = (float)Math.Sqrt(trace + 1f);
                q.w = 0.5f * root;
                root = 0.5f / root;
                q.x = (k[2, 1] - k[1, 2]) * root;
                q.y = (k[0, 2] - k[2, 0]) * root;
                q.z = (k[1, 0] - k[0, 1]) * root;
            }
            else
            {
                int[] next = { 1, 2, 0 };
                int i = 0;
                if (k[1, 1] > k[0, 0]) i = 1;
                if (k[2, 2] > k[i, i]) i = 2;
                int j = next[i], kk = next[j];
                float root = (float)Math.Sqrt(k[i, i] - k[j, j] - k[kk, kk] + 1f);
                float[] a = new float[3];
                a[i] = 0.5f * root;
                root = 0.5f / root;
                q.w = (k[kk, j] - k[j, kk]) * root;
                a[j] = (k[j, i] + k[i, j]) * root;
                a[kk] = (k[kk, i] + k[i, kk]) * root;
                q.x = a[0]; q.y = a[1]; q.z = a[2];
            }
            return Normalize(q);
        }

        static bool LookRotationToMatrix(Vector3 view, Vector3 up, out Matrix3 m)
        {
            m = Matrix3.Identity;
            Vector3 z = view;
            float mag = z.magnitude;
            if (mag < 1E-05f) return false;
            z /= mag;
            Vector3 x = Vector3.Cross(up, z);
            mag = x.magnitude;
            if (mag < 1E-05f) return false;
            x /= mag;
            Vector3 y = Vector3.Cross(z, x);
            if (!Mathf.CompareApproximately(y.sqrMagnitude, 1f)) return false;
            m = Matrix3.FromBasis(x, y, z);
            return true;
        }

        public bool Equals(Quaternion o) => x == o.x && y == o.y && z == o.z && w == o.w;
        public override bool Equals(object o) => o is Quaternion q && Equals(q);
        public override int GetHashCode() => x.GetHashCode() ^ (y.GetHashCode() << 2) ^ (z.GetHashCode() >> 2) ^ (w.GetHashCode() >> 1);
        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "({0:F5}, {1:F5}, {2:F5}, {3:F5})", x, y, z, w);
    }

    /// <summary>Column-major 3x3 matching Unity's Matrix3x3f (Get(row,col) = d[row + col*3]).</summary>
    internal sealed class Matrix3
    {
        public readonly float[] d = new float[9];
        public float this[int row, int col] { get => d[row + col * 3]; set => d[row + col * 3] = value; }
        public static Matrix3 Identity { get { var m = new Matrix3(); m.d[0] = m.d[4] = m.d[8] = 1f; return m; } }
        public static Matrix3 FromBasis(Vector3 x, Vector3 y, Vector3 z)
        {
            var m = new Matrix3();
            m[0, 0] = x.x; m[1, 0] = x.y; m[2, 0] = x.z;
            m[0, 1] = y.x; m[1, 1] = y.y; m[2, 1] = y.z;
            m[0, 2] = z.x; m[1, 2] = z.y; m[2, 2] = z.z;
            return m;
        }
        // Unity Matrix3x3f::SetFromToRotation (Moller & Hughes)
        public static Matrix3 FromToRotation(Vector3 from, Vector3 to)
        {
            var mtx = new Matrix3();
            Vector3 v = Vector3.Cross(from, to);
            float e = Vector3.Dot(from, to);
            const float EPSILON = 1E-06f;
            if (e > 1f - EPSILON) return Identity;
            if (e < -1f + EPSILON)
            {
                Vector3 left = new Vector3(0f, from.z, -from.y);
                if (Vector3.Dot(left, left) < EPSILON) left = new Vector3(-from.z, 0f, from.x);
                float invlen = 1f / (float)Math.Sqrt(Vector3.Dot(left, left));
                left *= invlen;
                Vector3 up = Vector3.Cross(left, from);
                float fxx = -from.x * from.x, fyy = -from.y * from.y, fzz = -from.z * from.z;
                float fxy = -from.x * from.y, fxz = -from.x * from.z, fyz = -from.y * from.z;
                float uxx = up.x * up.x, uyy = up.y * up.y, uzz = up.z * up.z;
                float uxy = up.x * up.y, uxz = up.x * up.z, uyz = up.y * up.z;
                float lxx = -left.x * left.x, lyy = -left.y * left.y, lzz = -left.z * left.z;
                float lxy = -left.x * left.y, lxz = -left.x * left.z, lyz = -left.y * left.z;
                mtx[0, 0] = fxx + uxx + lxx; mtx[0, 1] = fxy + uxy + lxy; mtx[0, 2] = fxz + uxz + lxz;
                mtx[1, 0] = mtx[0, 1]; mtx[1, 1] = fyy + uyy + lyy; mtx[1, 2] = fyz + uyz + lyz;
                mtx[2, 0] = mtx[0, 2]; mtx[2, 1] = mtx[1, 2]; mtx[2, 2] = fzz + uzz + lzz;
                return mtx;
            }
            float hvx, hvz, hvxy, hvxz, hvyz;
            float h = (1f - e) / Vector3.Dot(v, v);
            hvx = h * v.x; hvz = h * v.z; hvxy = hvx * v.y; hvxz = hvx * v.z; hvyz = hvz * v.y;
            mtx[0, 0] = e + hvx * v.x; mtx[0, 1] = hvxy - v.z; mtx[0, 2] = hvxz + v.y;
            mtx[1, 0] = hvxy + v.z; mtx[1, 1] = e + h * v.y * v.y; mtx[1, 2] = hvyz - v.x;
            mtx[2, 0] = hvxz - v.y; mtx[2, 1] = hvyz + v.x; mtx[2, 2] = e + hvz * v.z;
            return mtx;
        }
    }
}
