using System;
using System.Collections.Generic;

namespace UnityEngine
{
    // ---- colliders: bounds + analytic raycasts (enough for AddToHeightMap/AddToWaterMap style code) -------------

    public abstract class Collider : Component
    {
        public bool enabled = true;
        public bool isTrigger;
        public PhysicsMaterial sharedMaterial;
        public PhysicsMaterial material { get => sharedMaterial; set => sharedMaterial = value; }
        public abstract Bounds bounds { get; }
        public abstract bool Raycast(Ray ray, out RaycastHit hit, float maxDistance);
        public Vector3 ClosestPoint(Vector3 p) => bounds.ClosestPoint(p);

        // world AABB of a local box under this transform
        protected Bounds LocalBoxToWorld(Vector3 center, Vector3 size)
        {
            Matrix4x4 m = transform.localToWorldMatrix;
            Vector3 e = size * 0.5f;
            Vector3 c = m.MultiplyPoint3x4(center);
            Vector3 ax = m.MultiplyVector(new Vector3(e.x, 0f, 0f)), ay = m.MultiplyVector(new Vector3(0f, e.y, 0f)), az = m.MultiplyVector(new Vector3(0f, 0f, e.z));
            Vector3 ext = new Vector3(Math.Abs(ax.x) + Math.Abs(ay.x) + Math.Abs(az.x), Math.Abs(ax.y) + Math.Abs(ay.y) + Math.Abs(az.y), Math.Abs(ax.z) + Math.Abs(ay.z) + Math.Abs(az.z));
            return new Bounds(c, ext * 2f);
        }

        // ray vs local box: transform the ray into local space, slab test, map the hit back
        protected bool RaycastLocalBox(Ray ray, Vector3 center, Vector3 size, out RaycastHit hit, float maxDistance)
        {
            hit = default;
            Matrix4x4 l2w = transform.localToWorldMatrix, w2l = l2w.inverse;
            Vector3 o = w2l.MultiplyPoint3x4(ray.origin);
            Vector3 dEnd = w2l.MultiplyPoint3x4(ray.origin + ray.direction);
            Vector3 d = dEnd - o;
            var box = new Bounds(center, size);
            var lr = new Ray(o, d);
            if (!box.IntersectRay(lr, out float tl)) return false;
            Vector3 lp = o + lr.direction * tl;
            Vector3 wp = l2w.MultiplyPoint3x4(lp);
            float dist = Vector3.Distance(ray.origin, wp);
            if (dist > maxDistance) return false;
            hit.point = wp; hit.distance = dist; hit.collider = this; hit.normal = -ray.direction;
            return true;
        }
    }

    public class BoxCollider : Collider
    {
        public Vector3 center = Vector3.zero;
        public Vector3 size = Vector3.one;
        public override Bounds bounds => LocalBoxToWorld(center, size);
        public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance) => RaycastLocalBox(ray, center, size, out hit, maxDistance);
    }

    public class SphereCollider : Collider
    {
        public Vector3 center = Vector3.zero;
        public float radius = 0.5f;
        float WorldRadius { get { Vector3 s = transform.lossyScale; return radius * Math.Max(Math.Abs(s.x), Math.Max(Math.Abs(s.y), Math.Abs(s.z))); } }
        public override Bounds bounds => new Bounds(transform.TransformPoint(center), Vector3.one * (WorldRadius * 2f));
        public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance)
        {
            hit = default;
            Vector3 c = transform.TransformPoint(center); float r = WorldRadius;
            Vector3 oc = ray.origin - c;
            float b = Vector3.Dot(oc, ray.direction), cc = oc.sqrMagnitude - r * r;
            float disc = b * b - cc;
            if (disc < 0f) return false;
            float t = -b - (float)Math.Sqrt(disc);
            if (t < 0f) t = -b + (float)Math.Sqrt(disc);
            if (t < 0f || t > maxDistance) return false;
            hit.point = ray.GetPoint(t); hit.distance = t; hit.collider = this; hit.normal = (hit.point - c).normalized;
            return true;
        }
    }

    public class CapsuleCollider : Collider
    {
        public Vector3 center = Vector3.zero;
        public float radius = 0.5f, height = 2f;
        public int direction = 1;
        Vector3 LocalSize { get { var s = new Vector3(radius * 2f, radius * 2f, radius * 2f); s[direction] = Math.Max(height, radius * 2f); return s; } }
        public override Bounds bounds => LocalBoxToWorld(center, LocalSize);
        // approximated by its bounding box (capsules are rare in placement-relevant colliders)
        public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance) => RaycastLocalBox(ray, center, LocalSize, out hit, maxDistance);
    }

    /// <summary>Mesh collider. Raycasts need sharedMesh vertex/triangle data (procedurally built meshes); prefab
    /// mesh colliders only carry local bounds (localBounds) and never report a hit, except Unity's built-in
    /// primitives (builtin = "Cube", "Cylinder", "Plane", …: lake / oasis / swamp WaterBody colliders), which are
    /// raycast analytically.</summary>
    public class MeshCollider : Collider
    {
        public Mesh sharedMesh;
        public bool convex;
        public Bounds localBounds;
        public string builtin;
        public override Bounds bounds
        {
            get
            {
                if (sharedMesh != null && sharedMesh.vertexCount > 0) { var b = sharedMesh.bounds; return LocalBoxToWorld(b.center, b.size); }
                return LocalBoxToWorld(localBounds.center, localBounds.size);
            }
        }
        public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance)
        {
            hit = default;
            if ((sharedMesh == null || sharedMesh.vertexCount == 0) && builtin != null) return RaycastBuiltin(ray, out hit, maxDistance);
            if (sharedMesh == null || sharedMesh.vertexCount == 0) return false;
            Matrix4x4 l2w = transform.localToWorldMatrix;
            Vector3[] v = sharedMesh.vertices; int[] tri = sharedMesh.triangles;
            float best = maxDistance; bool any = false;
            for (int i = 0; i + 2 < tri.Length; i += 3)
            {
                Vector3 a = l2w.MultiplyPoint3x4(v[tri[i]]), b = l2w.MultiplyPoint3x4(v[tri[i + 1]]), c = l2w.MultiplyPoint3x4(v[tri[i + 2]]);
                if (RayTriangle(ray, a, b, c, out float t) && t <= best) { best = t; any = true; hit.normal = Vector3.Cross(b - a, c - a).normalized; }
            }
            if (!any) return false;
            hit.distance = best; hit.point = ray.GetPoint(best); hit.collider = this;
            return true;
        }
        // built-in primitive in local space: Cube/Plane/Quad = their box (a plane has zero height), Cylinder/Capsule
        // = their box with the hit kept inside the radius (exact for the vertical rays AddToWaterMap casts), Sphere
        // = radius 0.5
        bool RaycastBuiltin(Ray ray, out RaycastHit hit, float maxDistance)
        {
            hit = default;
            Matrix4x4 l2w = transform.localToWorldMatrix, w2l = l2w.inverse;
            Vector3 o = w2l.MultiplyPoint3x4(ray.origin);
            Vector3 d = (w2l.MultiplyPoint3x4(ray.origin + ray.direction) - o).normalized;
            Vector3 lp;
            if (builtin == "Sphere")
            {
                float b = Vector3.Dot(o, d), cc = o.sqrMagnitude - 0.25f, disc = b * b - cc;
                if (disc < 0f) return false;
                float t = -b - (float)Math.Sqrt(disc);
                if (t < 0f) t = -b + (float)Math.Sqrt(disc);
                if (t < 0f) return false;
                lp = o + d * t;
            }
            else
            {
                Vector3 size = localBounds.size;
                if (size.y <= 0f) size.y = 1e-4f;
                if (size.z <= 0f) size.z = 1e-4f;
                if (!new Bounds(localBounds.center, size).IntersectRay(new Ray(o, d), out float t)) return false;
                lp = o + d * t;
                if ((builtin == "Cylinder" || builtin == "Capsule") && lp.x * lp.x + lp.z * lp.z > 0.25f + 1e-4f) return false;
            }
            Vector3 wp = l2w.MultiplyPoint3x4(lp);
            float dist = Vector3.Distance(ray.origin, wp);
            if (dist > maxDistance) return false;
            hit.point = wp; hit.distance = dist; hit.collider = this; hit.normal = -ray.direction;
            return true;
        }

        static bool RayTriangle(Ray r, Vector3 a, Vector3 b, Vector3 c, out float t)
        {
            t = 0f;
            Vector3 e1 = b - a, e2 = c - a, p = Vector3.Cross(r.direction, e2);
            float det = Vector3.Dot(e1, p);
            if (Math.Abs(det) < 1e-9f) return false;
            float inv = 1f / det; Vector3 s = r.origin - a;
            float u = Vector3.Dot(s, p) * inv; if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(s, e1);
            float vv = Vector3.Dot(r.direction, q) * inv; if (vv < 0f || u + vv > 1f) return false;
            t = Vector3.Dot(e2, q) * inv;
            return t >= 0f;
        }
    }

    public class TerrainCollider : Collider
    {
        public override Bounds bounds => default;
        public override bool Raycast(Ray ray, out RaycastHit hit, float maxDistance) { hit = default; return false; }
    }

    public class Rigidbody : Component { public bool isKinematic; public bool useGravity; }
    public class Renderer : Component { public bool enabled = true; public Material sharedMaterial; public Bounds bounds; }
    public class MeshRenderer : Renderer { }
    public class MeshFilter : Component { public Mesh sharedMesh; public Mesh mesh { get => sharedMesh; set => sharedMesh = value; } }
    public class LODGroup : Component { }

    public class PhysicsMaterial : Object { }
    public class PhysicMaterial : PhysicsMaterial { }
    public class Material : Object
    {
        public bool IsKeywordEnabled(string k) => false;
        public void EnableKeyword(string k) { }
        public void DisableKeyword(string k) { }
    }
    public class Shader : Object
    {
        public static void SetGlobalTexture(string n, Texture t) { }
        public static void SetGlobalVector(string n, Vector4 v) { }
        public static void SetGlobalFloat(string n, float v) { }
        public static void EnableKeyword(string k) { }
        public static void DisableKeyword(string k) { }
        public static int PropertyToID(string n) => n.GetHashCode();
    }

    /// <summary>Plain mesh container (no GPU upload); used for procedurally built collision meshes.</summary>
    public class Mesh : Object
    {
        public Vector3[] vertices = Array.Empty<Vector3>();
        public Vector3[] normals = Array.Empty<Vector3>();
        public Vector4[] tangents = Array.Empty<Vector4>();
        public Vector2[] uv = Array.Empty<Vector2>();
        public Color32[] colors32 = Array.Empty<Color32>();
        public int[] triangles = Array.Empty<int>();
        public Bounds bounds;
        public int vertexCount => vertices.Length;
        public void SetVertices(List<Vector3> v) => vertices = v.ToArray();
        public void SetNormals(List<Vector3> v) => normals = v.ToArray();
        public void SetTangents(List<Vector4> v) => tangents = v.ToArray();
        public void SetUVs(int ch, List<Vector2> v) { if (ch == 0) uv = v.ToArray(); }
        public void SetUVs(int ch, List<Vector3> v) { }
        public void SetUVs(int ch, List<Vector4> v) { }
        public void SetColors(List<Color32> c) => colors32 = c.ToArray();
        public void SetTriangles(List<int> t, int sub) => triangles = t.ToArray();
        public void SetTriangles(int[] t, int sub) => triangles = t;
        public void SetIndices(int[] t, MeshTopology topo, int sub) => triangles = t;
        public void Clear() { vertices = Array.Empty<Vector3>(); triangles = Array.Empty<int>(); normals = Array.Empty<Vector3>(); uv = Array.Empty<Vector2>(); }
        public void RecalculateBounds()
        {
            if (vertices.Length == 0) { bounds = default; return; }
            Vector3 mn = vertices[0], mx = vertices[0];
            foreach (var v in vertices) { mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v); }
            bounds = new Bounds((mn + mx) * 0.5f, mx - mn);
        }
        public void RecalculateNormals() { }
        public void RecalculateTangents() { }
        public void RecalculateUVDistributionMetrics() { }
        public void MarkDynamic() { }
        public void UploadMeshData(bool noLongerReadable) { }
        public IndexFormat indexFormat { get; set; }
    }
    public enum MeshTopology { Triangles = 0, Quads = 2, Lines = 3, LineStrip = 4, Points = 5 }
    public enum IndexFormat { UInt16, UInt32 }

    public enum TextureFormat { Alpha8 = 1, RGB24 = 3, RGBA32 = 4, ARGB32 = 5, R16 = 9, RGBAHalf = 17, RGBAFloat = 20, R8 = 63 }
    public enum TextureWrapMode { Repeat, Clamp, Mirror, MirrorOnce }
    public enum FilterMode { Point, Bilinear, Trilinear }

    public class Texture : Object
    {
        public virtual int width { get; protected set; }
        public virtual int height { get; protected set; }
        public TextureWrapMode wrapMode { get; set; }
        public FilterMode filterMode { get; set; }
    }

    /// <summary>
    /// Read-only texture over decoded pixels (RustWorldGen.Data.TextureData: float channels, row 0 = bottom).
    /// GetPixels32 converts to bytes the way Unity does for 8-bit formats; 1-channel textures map to (r, r, r, r)
    /// for "R" data so both GetPixel(..).r and .a style reads see the value.
    /// </summary>
    public class Texture2D : Texture
    {
        readonly RustWorldGen.Data.TextureData data;
        Color32[] cache32;

        public Texture2D(RustWorldGen.Data.TextureData data)
        {
            this.data = data ?? throw new ArgumentNullException(nameof(data));
            width = data.Width; height = data.Height;
        }
        public Texture2D(int width, int height) { this.width = width; this.height = height; data = new RustWorldGen.Data.TextureData { Width = width, Height = height, Channels = 4, Pixels = new float[width * height * 4] }; }
        public Texture2D(int width, int height, TextureFormat fmt, bool mipChain, bool linear = false) : this(width, height) { }

        public RustWorldGen.Data.TextureData Data => data;

        public Color GetPixel(int x, int y)
        {
            x = Mathf.Clamp(x, 0, width - 1); y = Mathf.Clamp(y, 0, height - 1);
            int ch = data.Channels, i = (y * width + x) * ch;
            float[] p = data.Pixels;
            switch (ch)
            {
                case 1: return new Color(p[i], p[i], p[i], p[i]);
                case 2: return new Color(p[i], p[i + 1], 0f, 1f);
                case 3: return new Color(p[i], p[i + 1], p[i + 2], 1f);
                default: return new Color(p[i], p[i + 1], p[i + 2], p[i + 3]);
            }
        }
        public Color GetPixelBilinear(float u, float v)
        {
            // Unity: texel centres at (i + 0.5) / size, clamp addressing
            float fx = u * width - 0.5f, fy = v * height - 0.5f;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            Color a = Color.Lerp(GetPixel(x0, y0), GetPixel(x0 + 1, y0), tx);
            Color b = Color.Lerp(GetPixel(x0, y0 + 1), GetPixel(x0 + 1, y0 + 1), tx);
            return Color.Lerp(a, b, ty);
        }
        public Color[] GetPixels()
        {
            var r = new Color[width * height];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) r[y * width + x] = GetPixel(x, y);
            return r;
        }
        public Color32[] GetPixels32()
        {
            if (cache32 != null) return (Color32[])cache32.Clone();
            var r = new Color32[width * height];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) r[y * width + x] = GetPixel(x, y);
            cache32 = r;
            return (Color32[])r.Clone();
        }
        public void SetPixel(int x, int y, Color c)
        {
            int ch = data.Channels, i = (y * width + x) * ch;
            data.Pixels[i] = c.r;
            if (ch > 1) data.Pixels[i + 1] = c.g;
            if (ch > 2) data.Pixels[i + 2] = c.b;
            if (ch > 3) data.Pixels[i + 3] = c.a;
            cache32 = null;
        }
        public void Apply(bool updateMipmaps = true, bool makeNoLongerReadable = false) { }
    }

    public class TerrainData : Object
    {
        public int heightmapResolution, alphamapResolution, baseMapResolution;
        public Vector3 size;
    }
}
