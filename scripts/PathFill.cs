using System.Collections.Generic;
using VD = RustBuild.MapIO.VectorData;

namespace RustBuild;

// Standard anchor-node fill (linear anchors): what compatible editors
// writes as PathData.nodes for roads (incl. trails), rivers and rails. Each segment of length d gets n = ceil(d / 7.5)
// and points at t = j·(d / (n − 1)) / d, j = 1..n−1, the last replaced by the end anchor — so a segment is cut into n − 1
// equal steps (the standard off-by-one: steps reach 15 m for d ≤ 15, 10 m for d = 30). Zero-length segments are dropped.
// Unity.Mathematics float maths kept literally (distance, lerp = a + t·(b − a), clamp). No Godot types (offline harness).
public static class PathFill
{
    public const float Spacing = 7.5f;

    public static bool FillsOnSave(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        int sp = name.IndexOf(' '); string t = sp < 0 ? name : name.Substring(0, sp);
        return t == "Road" || t == "River" || t == "Rail";   // BasePath.ShouldSerializeAnchorNodes: RoadPath / RiverPath / RailPath
    }

    static float Dist(VD a, VD b)
    {
        float x = b.x - a.x, y = b.y - a.y, z = b.z - a.z;
        return System.MathF.Sqrt(x * x + y * y + z * z);
    }

    static float Lerp(float a, float b, float t) => a + t * (b - a);

    public static VD[] Fill(VD[] src)
    {
        if (src == null || src.Length == 0) return src;
        var o = new List<VD>(src.Length * 2) { new VD(src[0].x, src[0].y, src[0].z) };
        for (int i = 0; i < src.Length - 1; i++)
        {
            var a = src[i]; var b = src[i + 1];
            float d = Dist(a, b);
            if (d == 0f) continue;
            int n = (int)System.MathF.Ceiling(d / Spacing);
            if (n <= 1) { o.Add(new VD(b.x, b.y, b.z)); continue; }
            float step = d / (float)(n - 1);
            for (int j = 1; j < n; j++)
            {
                float t = System.Math.Clamp(step * (float)j / d, 0f, 1f);
                o.Add(new VD(Lerp(a.x, b.x, t), Lerp(a.y, b.y, t), Lerp(a.z, b.z, t)));
            }
            o[o.Count - 1] = new VD(b.x, b.y, b.z);
        }
        return o.ToArray();
    }

    // Exact (bitwise float) equality of two node arrays.
    public static bool Same(VD[] a, VD[] b)
    {
        if (a == null || b == null) return a == b;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i].x != b[i].x || a[i].y != b[i].y || a[i].z != b[i].z) return false;
        return true;
    }

    // Largest distance between corresponding nodes (∞ when the counts differ).
    public static float MaxDev(VD[] a, VD[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return float.PositiveInfinity;
        float m = 0f; for (int i = 0; i < a.Length; i++) m = System.Math.Max(m, Dist(a[i], b[i]));
        return m;
    }

    // AnchoredPathList blob ("anchorpaths", AES-named like the other entity blobs) exactly as Mono's XmlSerializer
    // writes it: '<?xml version="1.0"?>', xsd then xsi namespaces, two-space indent, CRLF, floats as float "R", no BOM.
    public sealed class Anchor { public int Mode; public VD Pos, Pre, Post; public bool Align; }

    // Mono float "R": G7 when it parses back to the same float, else G9 — Mono rounds the exact decimal value half away from
    // zero (512.6640625 → "512.664063"; .NET's G9 gives "512.664062"), -0 prints "0".
    static string F(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return System.Xml.XmlConvert.ToString(v);
        string s = MonoG(v, 7);
        return float.Parse(s, System.Globalization.CultureInfo.InvariantCulture) == v ? s : MonoG(v, 9);
    }

    static string MonoG(float v, int prec)
    {
        if (v == 0f) return "0";
        int bits = System.BitConverter.SingleToInt32Bits(v);
        bool neg = bits < 0; int ex = (bits >> 23) & 0xFF; long man = bits & 0x7FFFFF;
        if (ex == 0) ex = 1; else man |= 0x800000;
        ex -= 150;                                                       // v = man · 2^ex exactly
        System.Numerics.BigInteger num = man; int dec = 0;               // v = num · 10^-dec
        if (ex >= 0) num <<= ex; else { num *= System.Numerics.BigInteger.Pow(5, -ex); dec = -ex; }
        string d = num.ToString(System.Globalization.CultureInfo.InvariantCulture);
        int sci = d.Length - 1 - dec;                                    // decimal exponent of the first digit
        if (d.Length > prec)
        {
            bool up = d[prec] >= '5';
            var r = System.Numerics.BigInteger.Parse(d.Substring(0, prec), System.Globalization.CultureInfo.InvariantCulture);
            if (up) r += 1;
            string rd = r.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (rd.Length > prec) { sci++; rd = rd.Substring(0, prec); }
            d = rd;
        }
        d = d.TrimEnd('0'); if (d.Length == 0) d = "0";
        string body;
        if (sci > -5 && sci < prec)
        {
            if (sci >= 0) body = d.Length <= sci + 1 ? d + new string('0', sci + 1 - d.Length) : d.Substring(0, sci + 1) + "." + d.Substring(sci + 1);
            else body = "0." + new string('0', -sci - 1) + d;
        }
        else body = (d.Length > 1 ? d.Substring(0, 1) + "." + d.Substring(1) : d) + "E" + (sci < 0 ? "-" : "+") + System.Math.Abs(sci).ToString("00");
        return neg ? "-" + body : body;
    }

    public static byte[] AnchorXml(IEnumerable<(string name, IList<Anchor> nodes)> paths)
    {
        var sb = new System.Text.StringBuilder(1 << 16);
        sb.Append("<?xml version=\"1.0\"?>\r\n<AnchoredPathList xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n  <paths>");
        void V(string ind, string tag, VD v) => sb.Append($"\r\n{ind}<{tag}>\r\n{ind}  <x>{F(v?.x ?? 0f)}</x>\r\n{ind}  <y>{F(v?.y ?? 0f)}</y>\r\n{ind}  <z>{F(v?.z ?? 0f)}</z>\r\n{ind}</{tag}>");
        foreach (var (name, nodes) in paths)
        {
            sb.Append("\r\n    <AnchoredPath>\r\n      <name>").Append(System.Security.SecurityElement.Escape(name ?? "")).Append("</name>\r\n      <nodes>");
            foreach (var a in nodes)
            {
                sb.Append($"\r\n        <AnchoredNode>\r\n          <mode>{a.Mode}</mode>");
                V("          ", "anchorPosition", a.Pos); V("          ", "preControlNodePosition", a.Pre); V("          ", "postControlNodePosition", a.Post);
                sb.Append($"\r\n          <alignControlNodes>{(a.Align ? "true" : "false")}</alignControlNodes>\r\n        </AnchoredNode>");
            }
            sb.Append("\r\n      </nodes>\r\n    </AnchoredPath>");
        }
        sb.Append("\r\n  </paths>\r\n</AnchoredPathList>");
        return new System.Text.UTF8Encoding(false).GetBytes(sb.ToString());
    }

    // name → anchors (first entry wins, like AnchoredPathList's lookup); null when the data is not an AnchoredPathList.
    public static Dictionary<string, List<Anchor>> ParseAnchorXml(byte[] data)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(data));
            if (doc.Root?.Name.LocalName != "AnchoredPathList") return null;
            static float P(System.Xml.Linq.XElement e, string k) { var c = e?.Element(k); return c == null ? 0f : System.Xml.XmlConvert.ToSingle(c.Value.Trim()); }
            static VD Vd(System.Xml.Linq.XElement e) => e == null ? new VD() : new VD(P(e, "x"), P(e, "y"), P(e, "z"));
            var none = System.Linq.Enumerable.Empty<System.Xml.Linq.XElement>();
            var res = new Dictionary<string, List<Anchor>>();
            foreach (var p in doc.Root.Element("paths")?.Elements("AnchoredPath") ?? none)
            {
                string name = p.Element("name")?.Value ?? "";
                if (res.ContainsKey(name)) continue;
                var list = new List<Anchor>();
                foreach (var n in p.Element("nodes")?.Elements("AnchoredNode") ?? none)
                    list.Add(new Anchor { Mode = int.TryParse(n.Element("mode")?.Value, out int md) ? md : 0, Pos = Vd(n.Element("anchorPosition")), Pre = Vd(n.Element("preControlNodePosition")),
                        Post = Vd(n.Element("postControlNodePosition")), Align = (n.Element("alignControlNodes")?.Value ?? "").Trim() == "true" });
                res[name] = list;
            }
            return res;
        }
        catch { return null; }
    }
}
