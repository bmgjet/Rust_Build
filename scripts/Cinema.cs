using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Cinematic mode, part 1: camera paths, their timeline and the "look" (time of day, weather, grading, rain, lightning).
// A path is a list of nodes floating in the air (created at the camera). Position = centripetal Catmull-Rom through the
// nodes, re-parametrised by arc length so the camera moves at a constant speed; stops (start, end, nodes with a pause)
// ease in / out with a C2 velocity ramp. The camera looks at the path's target (monument / custom prefab centre) unless a
// node says otherwise (picked point, along the path, the direction the camera had when the node was made); between nodes
// the look rotations are slerped with smootherstep, a paused node can turn to its look during the pause. Orbit rotates
// the whole shot around the target, roll / bank tilt the camera. Paths are saved in the map's RustBuild data blob
// (<cinema> inside <RustBuildData>, Unity coordinates); nothing else in the map changes.
public partial class Main
{
    sealed class CinNode
    {
        public Vector3 Pos, LookPt, Dir = Vector3.Forward;
        public float Pause, Fov;            // Fov 0 = the path's FOV
        public int Look;                    // 0 target, 1 picked point, 2 along the path, 3 node direction
        public bool Turn = true;            // with a pause: turn to this node's look during the pause
        public CinNode Clone() => (CinNode)MemberwiseClone();
    }
    static readonly string[] CinLookNames = { "Look at target", "Look at picked point", "Look along the path", "Keep node direction" };

    sealed class CinLook
    {
        public string Preset = "Clear Day";
        public float Time = 13f; public int Weather;
        public float Exposure = 1.2f, Saturation = 1f, Contrast = 1f, Glow = 0.3f, Fog = 1f, Clouds = -1f, Rain, Lightning;
        public bool Snow;
        public Color SunTint = Colors.White; public float SunMul = 1f, AmbMul = 1f, SkyDay = -1f, Haze = -1f;
        public CinLook Clone() => (CinLook)MemberwiseClone();
    }

    sealed class CinPath
    {
        public string Name = "Path";
        public List<CinNode> Nodes = new();
        public float Speed = 12f, Fov = 60f, Roll, Bank = 0.3f, Orbit, Ease = 1.5f;
        public bool Loop, HasTarget;
        public string TargetName = "";
        public Vector3 Target;
        public CinLook Look = new();
        public CinPath Clone() { var c = (CinPath)MemberwiseClone(); c.Nodes = Nodes.Select(n => n.Clone()).ToList(); c.Look = Look.Clone(); return c; }
    }

    readonly List<CinPath> _cinPaths = new();
    int _cinCur = -1, _cinSelNode = -1;
    CinPath CinCurPath => _cinCur >= 0 && _cinCur < _cinPaths.Count ? _cinPaths[_cinCur] : null;

    // ------------------------------------------------------------------ presets
    static CinLook CL(string name, float time, int weather, float exp, float sat, float con, float glow, float fog = 1f, float clouds = -1f, float rain = 0f,
        float lightning = 0f, bool snow = false, Color? tint = null, float sunMul = 1f, float ambMul = 1f, float skyDay = -1f, float haze = -1f) =>
        new() { Preset = name, Time = time, Weather = weather, Exposure = exp, Saturation = sat, Contrast = con, Glow = glow, Fog = fog, Clouds = clouds, Rain = rain,
            Lightning = lightning, Snow = snow, SunTint = tint ?? Colors.White, SunMul = sunMul, AmbMul = ambMul, SkyDay = skyDay, Haze = haze };

    // weather: 0 Clear, 1 Overcast, 2 Storm, 3 Dust, 4 Fog, 5 Rain (Main.WeatherNames)
    static readonly CinLook[] CinPresets =
    {
        CL("Clear Day", 13f, 0, 1.2f, 1.08f, 1.04f, 0.25f, clouds: 0.25f),
        CL("Bright Noon", 12f, 0, 1.15f, 1.15f, 1.08f, 0.2f, fog: 0.5f, clouds: 0.12f),
        CL("Golden Hour", 16.9f, 0, 1.7f, 1.12f, 1.05f, 0.6f, clouds: 0.3f, tint: new Color(1f, 0.9f, 0.74f), sunMul: 1.6f, skyDay: 0.62f),
        CL("Sunset", 17.72f, 0, 1.95f, 1.15f, 1.05f, 0.9f, fog: 1.5f, clouds: 0.36f, tint: new Color(1f, 0.85f, 0.7f), sunMul: 2.2f, ambMul: 1.2f, skyDay: 0.45f),
        CL("Dawn", 6.3f, 0, 1.95f, 1.05f, 1.02f, 0.7f, fog: 5f, clouds: 0.28f, tint: new Color(1f, 0.86f, 0.82f), sunMul: 2.2f, ambMul: 1.2f, skyDay: 0.4f, haze: 0.22f),
        CL("Dusk (blue hour)", 18.3f, 0, 2.8f, 0.95f, 1.04f, 0.8f, fog: 3f, clouds: 0.3f, tint: new Color(0.62f, 0.66f, 1f), sunMul: 3f, ambMul: 1.5f, skyDay: 0.2f),
        CL("Moonlit Night", 0f, 0, 4.2f, 0.85f, 1.06f, 1.0f, fog: 2f, clouds: 0.2f, tint: new Color(0.8f, 0.88f, 1.1f), sunMul: 6f, ambMul: 1.6f, skyDay: 0.06f),
        CL("Overcast", 13f, 1, 1.25f, 0.92f, 1.04f, 0.15f),
        CL("Raining", 14f, 5, 1.15f, 0.85f, 1.06f, 0.25f, fog: 1.6f, rain: 0.65f),
        CL("Storm", 15f, 2, 0.95f, 0.75f, 1.12f, 0.5f, fog: 1.3f, rain: 1f, lightning: 9f, ambMul: 0.7f, sunMul: 0.7f),
        CL("Foggy Morning", 7.6f, 4, 1.35f, 0.9f, 1.0f, 0.5f, fog: 1.6f, tint: new Color(1f, 0.92f, 0.85f)),
        CL("Dusty Desert", 15.5f, 3, 1.25f, 1.05f, 1.06f, 0.35f, tint: new Color(1f, 0.92f, 0.78f)),
        CL("Snowfall", 11f, 1, 1.3f, 0.9f, 1.02f, 0.25f, fog: 2.5f, rain: 0.7f, snow: true),
        CL("Dramatic", 16.4f, 0, 1.4f, 1.22f, 1.16f, 0.55f, clouds: 0.55f, tint: new Color(1f, 0.92f, 0.82f), sunMul: 1.4f),
    };

    // ------------------------------------------------------------------ timeline
    struct CinSpan { public float T0, Dur, S0, S1, Ta, V; public bool Hold; public int Node; }

    sealed class CinTimeline
    {
        public CinPath P; public int N, Segs; public bool Loop;
        public Vector3[] Pts;
        public float[] Cum; public float Length;
        public float[] NodeS;
        public readonly List<CinSpan> Spans = new();
        public float Total;
        public Vector3 Pivot;
        const int K = 48;

        public CinTimeline(CinPath p)
        {
            P = p; N = p.Nodes.Count; Loop = p.Loop && N >= 3;
            Pts = p.Nodes.Select(n => n.Pos).ToArray();
            Segs = N < 2 ? 0 : Loop ? N : N - 1;
            Pivot = p.HasTarget ? p.Target : N > 0 ? Pts.Aggregate(Vector3.Zero, (a, b) => a + b) / N : Vector3.Zero;
            int samples = Segs * K + 1;
            Cum = new float[Math.Max(1, samples)];
            Vector3 prev = N > 0 ? Pts[0] : Vector3.Zero;
            for (int j = 1; j < samples; j++)
            {
                var q = SegPos(Math.Min(j / K, Segs - 1), j / K >= Segs ? 1f : (j % K) / (float)K);
                Cum[j] = Cum[j - 1] + q.DistanceTo(prev); prev = q;
            }
            Length = Cum[^1];
            NodeS = new float[N + 1];
            for (int k = 0; k < N; k++) NodeS[k] = Segs == 0 ? 0f : Cum[Math.Min(k * K, samples - 1)];
            NodeS[N] = Length;
            float speed = Math.Max(0.1f, p.Speed), ease = Math.Max(0f, p.Ease);
            if (N == 1)
            {
                float d = p.Nodes[0].Pause > 0 ? p.Nodes[0].Pause : Math.Abs(p.Orbit) > 0.01f ? 360f / Math.Abs(p.Orbit) : 5f;
                Spans.Add(new CinSpan { T0 = 0, Dur = d, Hold = true, Node = 0 });
                Total = d; return;
            }
            if (N == 0) return;
            var stops = new List<int> { 0 };
            for (int k = 1; k < N; k++) if (p.Nodes[k].Pause > 0f) stops.Add(k);
            int last = Loop ? N : N - 1;
            if (stops[^1] != last) stops.Add(last);
            float t = 0f;
            for (int a = 0; a < stops.Count; a++)
            {
                int k = stops[a];
                float pause = k < N ? p.Nodes[k].Pause : 0f;
                if (pause > 0f) { Spans.Add(new CinSpan { T0 = t, Dur = pause, S0 = NodeS[k], S1 = NodeS[k], Hold = true, Node = k }); t += pause; }
                if (a + 1 >= stops.Count) break;
                float s0 = NodeS[k], s1 = NodeS[stops[a + 1]], L = s1 - s0;
                if (L < 1e-4f) continue;
                float ta = ease > 0f ? Math.Min(ease, L / speed) : 0f;
                float dur = L / speed + ta;
                Spans.Add(new CinSpan { T0 = t, Dur = dur, S0 = s0, S1 = s1, Ta = ta, V = speed, Node = k });
                t += dur;
            }
            Total = t;
        }

        Vector3 PtAt(int i)
        {
            if (Loop) return Pts[((i % N) + N) % N];
            if (i < 0) return 2f * Pts[0] - Pts[1];
            if (i >= N) return 2f * Pts[N - 1] - Pts[N - 2];
            return Pts[i];
        }

        // centripetal Catmull-Rom (Barry-Goldman), segment seg between node seg and seg+1, u in [0,1]
        public Vector3 SegPos(int seg, float u)
        {
            if (N == 0) return Vector3.Zero;
            if (N == 1 || Segs == 0) return Pts[0];
            var p0 = PtAt(seg - 1); var p1 = PtAt(seg); var p2 = PtAt(seg + 1); var p3 = PtAt(seg + 2);
            float t0 = 0f, t1 = t0 + Mathf.Max(Mathf.Sqrt(p0.DistanceTo(p1)), 1e-3f), t2 = t1 + Mathf.Max(Mathf.Sqrt(p1.DistanceTo(p2)), 1e-3f), t3 = t2 + Mathf.Max(Mathf.Sqrt(p2.DistanceTo(p3)), 1e-3f);
            float t = Mathf.Lerp(t1, t2, u);
            var a1 = (t1 - t) / (t1 - t0) * p0 + (t - t0) / (t1 - t0) * p1;
            var a2 = (t2 - t) / (t2 - t1) * p1 + (t - t1) / (t2 - t1) * p2;
            var a3 = (t3 - t) / (t3 - t2) * p2 + (t - t2) / (t3 - t2) * p3;
            var b1 = (t2 - t) / (t2 - t0) * a1 + (t - t0) / (t2 - t0) * a2;
            var b2 = (t3 - t) / (t3 - t1) * a2 + (t - t1) / (t3 - t1) * a3;
            return (t2 - t) / (t2 - t1) * b1 + (t - t1) / (t2 - t1) * b2;
        }

        public void SegU(float s, out int seg, out float u)
        {
            if (Segs == 0) { seg = 0; u = 0f; return; }
            s = Mathf.Clamp(s, 0f, Length);
            int lo = 0, hi = Cum.Length - 1;
            while (hi - lo > 1) { int m = (lo + hi) >> 1; if (Cum[m] <= s) lo = m; else hi = m; }
            float f = Cum[hi] - Cum[lo] < 1e-6f ? 0f : (s - Cum[lo]) / (Cum[hi] - Cum[lo]);
            seg = Math.Min(lo / K, Segs - 1);
            float u0 = (lo - seg * K) / (float)K, u1 = (hi - seg * K) / (float)K;
            u = Mathf.Clamp(Mathf.Lerp(u0, u1, f), 0f, 1f);
        }

        public Vector3 PosAt(float s) { SegU(s, out int seg, out float u); return SegPos(seg, u); }

        // arc length at time t; hold = node index while paused (frac = progress of the pause)
        public float SAt(float t, out int hold, out float frac)
        {
            hold = -1; frac = 0f;
            if (Spans.Count == 0) return 0f;
            t = Mathf.Clamp(t, 0f, Total);
            for (int i = 0; i < Spans.Count; i++)
            {
                var sp = Spans[i];
                if (t > sp.T0 + sp.Dur && i < Spans.Count - 1) continue;
                float tau = Mathf.Clamp(t - sp.T0, 0f, sp.Dur);
                if (sp.Hold) { hold = sp.Node; frac = sp.Dur > 0 ? tau / sp.Dur : 1f; return sp.S0; }
                float L = sp.S1 - sp.S0, v = sp.V, ta = sp.Ta, d;
                if (ta <= 0f) d = v * tau;
                else if (tau < ta) d = v * (tau * 0.5f - ta / (2f * Mathf.Pi) * Mathf.Sin(Mathf.Pi * tau / ta));
                else if (tau <= sp.Dur - ta) d = v * ta * 0.5f + v * (tau - ta);
                else { float r = sp.Dur - tau; d = L - v * (r * 0.5f - ta / (2f * Mathf.Pi) * Mathf.Sin(Mathf.Pi * r / ta)); }
                return sp.S0 + Mathf.Clamp(d, 0f, L);
            }
            return Length;
        }

        public Vector3 Tangent(float s)
        {
            float h = Mathf.Min(4f, Mathf.Max(0.05f, Length * 0.25f));
            var d = PosAt(Mathf.Min(Length, s + h)) - PosAt(Mathf.Max(0f, s - h));
            return d.LengthSquared() > 1e-8f ? d.Normalized() : Vector3.Forward;
        }

        Vector3 LookPoint(int k, Vector3 pos, float s)
        {
            if (N == 0) return pos + Vector3.Forward;
            var n = P.Nodes[((k % N) + N) % N];
            return n.Look switch
            {
                1 => n.LookPt,
                2 => pos + Tangent(s) * 30f,
                3 => pos + (n.Dir.LengthSquared() > 1e-6f ? n.Dir.Normalized() : Vector3.Forward) * 30f,
                _ => P.HasTarget ? P.Target : pos + Tangent(s) * 30f,
            };
        }

        static Quaternion LookQ(Vector3 from, Vector3 to)
        {
            var d = to - from;
            if (d.LengthSquared() < 1e-6f) d = Vector3.Forward;
            d = d.Normalized();
            var up = Mathf.Abs(d.Y) > 0.999f ? Vector3.Forward : Vector3.Up;
            return Basis.LookingAt(d, up).GetRotationQuaternion();
        }
        static float Smoother(float x) { x = Mathf.Clamp(x, 0f, 1f); return x * x * x * (x * (x * 6f - 15f) + 10f); }

        bool TurnsAt(int k) { k = ((k % N) + N) % N; var n = P.Nodes[k]; return n.Pause > 0f && n.Turn && (k > 0 || Loop); }

        public void Eval(float t, out Vector3 pos, out Basis basis, out float fov)
        {
            fov = P.Fov;
            if (N == 0) { pos = Vector3.Zero; basis = Basis.Identity; return; }
            float s = SAt(t, out int hold, out float frac);
            Quaternion q;
            if (hold >= 0)
            {
                pos = Pts[hold % N];
                var to = LookQ(pos, LookPoint(hold, pos, s));
                q = TurnsAt(hold) ? LookQ(pos, LookPoint(hold - 1, pos, s)).Slerp(to, Smoother(frac)) : to;
                var hn = P.Nodes[hold % N];
                fov = hn.Fov > 0 ? hn.Fov : P.Fov;
            }
            else
            {
                SegU(s, out int seg, out float u);
                pos = Segs == 0 ? Pts[0] : SegPos(seg, u);
                int b = seg + 1;
                var qa = LookQ(pos, LookPoint(seg, pos, s));
                var qb = TurnsAt(b) ? qa : LookQ(pos, LookPoint(b, pos, s));
                q = qa.Slerp(qb, Smoother(u));
                var na = P.Nodes[seg % N]; var nb = P.Nodes[b % N];
                fov = Mathf.Lerp(na.Fov > 0 ? na.Fov : P.Fov, nb.Fov > 0 ? nb.Fov : P.Fov, Smoother(u));
            }
            basis = new Basis(q);
            // orbit: the whole shot turns around the target (or the path centre)
            if (Mathf.Abs(P.Orbit) > 1e-4f)
            {
                var r = new Basis(Vector3.Up, Mathf.DegToRad(P.Orbit * t));
                pos = Pivot + r * (pos - Pivot);
                basis = r * basis;
            }
            float roll = P.Roll;
            if (P.Bank > 0f && Total > 0f)
            {
                // bank into turns: yaw rate of the path direction over ±0.3 s
                float dt = 0.3f;
                var t0 = Tangent(SAt(t - dt, out _, out _)); var t1 = Tangent(SAt(t + dt, out _, out _));
                float y0 = Mathf.Atan2(-t0.X, -t0.Z), y1 = Mathf.Atan2(-t1.X, -t1.Z);
                float rate = Mathf.RadToDeg(Mathf.Wrap(y1 - y0, -Mathf.Pi, Mathf.Pi)) / (2f * dt);   // deg/s, + = turning left
                roll += Mathf.Clamp(rate * 0.6f * P.Bank, -35f, 35f);
            }
            if (Mathf.Abs(roll) > 1e-3f) basis = new Basis(basis.Z.Normalized(), Mathf.DegToRad(roll)) * basis;
        }
    }

    CinTimeline _cinTl; int _cinTlSig;
    CinTimeline CinTl(CinPath p)
    {
        int sig = CinSig(p);
        if (_cinTl == null || _cinTl.P != p || sig != _cinTlSig) { _cinTl = new CinTimeline(p); _cinTlSig = sig; }
        return _cinTl;
    }
    static int CinSig(CinPath p)
    {
        var h = new HashCode();
        h.Add(p.Speed); h.Add(p.Fov); h.Add(p.Roll); h.Add(p.Bank); h.Add(p.Orbit); h.Add(p.Ease); h.Add(p.Loop); h.Add(p.HasTarget); h.Add(p.Target); h.Add(p.Nodes.Count);
        foreach (var n in p.Nodes) { h.Add(n.Pos); h.Add(n.Pause); h.Add(n.Look); h.Add(n.LookPt); h.Add(n.Dir); h.Add(n.Fov); h.Add(n.Turn); }
        return h.ToHashCode();
    }

    // ------------------------------------------------------------------ map data (<cinema> in the RustBuild data blob)
    static string FV(Vector3 v) => $"{F(v.X)},{F(v.Y)},{F(-v.Z)}";   // Godot → Unity
    static Vector3 PV(string s, Vector3 def)
    {
        if (string.IsNullOrEmpty(s)) return def;
        var a = s.Split(',');
        if (a.Length != 3) return def;
        float P(string x) => float.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0f;
        return new Vector3(P(a[0]), P(a[1]), -P(a[2]));
    }
    static string FC(Color c) => $"{F(c.R)},{F(c.G)},{F(c.B)}";
    static Color PC(string s)
    {
        var v = PV(s, new Vector3(1, 1, -1));
        return new Color(v.X, v.Y, -v.Z);
    }

    // MapExt.cs WriteMapExtBlob hook: returns the number of paths written
    int CinemaWriteXml(XElement root)
    {
        if (!_cinPaths.Any(p => p.Nodes.Count > 0)) return 0;
        var cin = new XElement("cinema", new XAttribute("version", 1));
        int written = 0;
        foreach (var p in _cinPaths.Where(p => p.Nodes.Count > 0))   // empty paths are not saved
        {
            written++;
            var pe = new XElement("path", new XAttribute("name", p.Name ?? ""), new XAttribute("speed", F(p.Speed)), new XAttribute("fov", F(p.Fov)),
                new XAttribute("roll", F(p.Roll)), new XAttribute("bank", F(p.Bank)), new XAttribute("orbit", F(p.Orbit)), new XAttribute("ease", F(p.Ease)),
                new XAttribute("loop", p.Loop ? 1 : 0), new XAttribute("target", p.TargetName ?? ""), new XAttribute("hasTarget", p.HasTarget ? 1 : 0), new XAttribute("targetPos", FV(p.Target)));
            var l = p.Look;
            pe.Add(new XElement("look", new XAttribute("preset", l.Preset ?? ""), new XAttribute("time", F(l.Time)), new XAttribute("weather", l.Weather),
                new XAttribute("exposure", F(l.Exposure)), new XAttribute("saturation", F(l.Saturation)), new XAttribute("contrast", F(l.Contrast)), new XAttribute("glow", F(l.Glow)),
                new XAttribute("fog", F(l.Fog)), new XAttribute("clouds", F(l.Clouds)), new XAttribute("rain", F(l.Rain)), new XAttribute("lightning", F(l.Lightning)),
                new XAttribute("snow", l.Snow ? 1 : 0), new XAttribute("sunTint", FC(l.SunTint)), new XAttribute("sunMul", F(l.SunMul)), new XAttribute("ambMul", F(l.AmbMul)),
                new XAttribute("skyDay", F(l.SkyDay)), new XAttribute("haze", F(l.Haze))));
            foreach (var n in p.Nodes)
                pe.Add(new XElement("node", new XAttribute("pos", FV(n.Pos)), new XAttribute("pause", F(n.Pause)), new XAttribute("look", n.Look), new XAttribute("lookAt", FV(n.LookPt)),
                    new XAttribute("dir", FV(n.Dir)), new XAttribute("fov", F(n.Fov)), new XAttribute("turn", n.Turn ? 1 : 0)));
            cin.Add(pe);
        }
        root.Add(cin);
        GD.Print($"[cinema] saved {written} camera path(s) in the map");
        return written;
    }

    // MapExt.cs LoadMapExt hook (after the blob parsed)
    void CinemaLoadXml(XElement root)
    {
        _cinPaths.Clear(); _cinCur = -1; _cinSelNode = -1;
        var cin = root?.Element("cinema");
        if (cin == null) { CinUiRefresh(); return; }
        foreach (var pe in cin.Elements("path"))
        {
            var p = new CinPath
            {
                Name = (string)pe.Attribute("name") ?? "Path", Speed = PF(pe.Attribute("speed"), 12f), Fov = PF(pe.Attribute("fov"), 60f), Roll = PF(pe.Attribute("roll")),
                Bank = PF(pe.Attribute("bank"), 0.3f), Orbit = PF(pe.Attribute("orbit")), Ease = PF(pe.Attribute("ease"), 1.5f), Loop = PF(pe.Attribute("loop")) > 0.5f,
                TargetName = (string)pe.Attribute("target") ?? "", HasTarget = PF(pe.Attribute("hasTarget")) > 0.5f, Target = PV((string)pe.Attribute("targetPos"), Vector3.Zero),
            };
            if (pe.Element("look") is XElement le)
            {
                var l = p.Look;
                l.Preset = (string)le.Attribute("preset") ?? ""; l.Time = PF(le.Attribute("time"), 13f); l.Weather = Math.Clamp((int)PF(le.Attribute("weather")), 0, WeatherNames.Length - 1);
                l.Exposure = PF(le.Attribute("exposure"), 1.2f); l.Saturation = PF(le.Attribute("saturation"), 1f); l.Contrast = PF(le.Attribute("contrast"), 1f); l.Glow = PF(le.Attribute("glow"), 0.3f);
                l.Fog = PF(le.Attribute("fog"), 1f); l.Clouds = PF(le.Attribute("clouds"), -1f); l.Rain = PF(le.Attribute("rain")); l.Lightning = PF(le.Attribute("lightning"));
                l.Snow = PF(le.Attribute("snow")) > 0.5f; l.SunTint = PC((string)le.Attribute("sunTint")); l.SunMul = PF(le.Attribute("sunMul"), 1f); l.AmbMul = PF(le.Attribute("ambMul"), 1f);
                l.SkyDay = PF(le.Attribute("skyDay"), -1f); l.Haze = PF(le.Attribute("haze"), -1f);
            }
            foreach (var ne in pe.Elements("node"))
                p.Nodes.Add(new CinNode
                {
                    Pos = PV((string)ne.Attribute("pos"), Vector3.Zero), Pause = Math.Max(0f, PF(ne.Attribute("pause"))), Look = Math.Clamp((int)PF(ne.Attribute("look")), 0, 3),
                    LookPt = PV((string)ne.Attribute("lookAt"), Vector3.Zero), Dir = PV((string)ne.Attribute("dir"), Vector3.Forward), Fov = PF(ne.Attribute("fov")), Turn = PF(ne.Attribute("turn"), 1f) > 0.5f,
                });
            _cinPaths.Add(p);
        }
        _cinCur = _cinPaths.Count > 0 ? 0 : -1;
        GD.Print($"[cinema] loaded {_cinPaths.Count} camera path(s) from the map");
        CinUiRefresh();
    }

    // Main.cs world teardown hook (new map / open / reload)
    void CinemaMapReset()
    {
        if (_cinPlaying) CinStop();
        _cinPaths.Clear(); _cinCur = -1; _cinSelNode = -1; _cinTl = null;
        CinUiRefresh();
    }

    // ------------------------------------------------------------------ undo
    sealed class CinOp : IUndoable
    {
        readonly Main m; readonly List<CinPath> before, after; readonly int curB, curA;
        public string Label { get; }
        public CinOp(Main m, string label, List<CinPath> b, int cb, List<CinPath> a, int ca) { this.m = m; Label = label; before = b; after = a; curB = cb; curA = ca; }
        public void DoUndo() => m.CinRestore(before, curB);
        public void DoRedo() => m.CinRestore(after, curA);
    }
    List<CinPath> CinSnap() => _cinPaths.Select(p => p.Clone()).ToList();
    void CinRestore(List<CinPath> s, int cur)
    {
        _cinPaths.Clear(); _cinPaths.AddRange(s.Select(p => p.Clone()));
        _cinCur = Math.Clamp(cur, -1, _cinPaths.Count - 1);
        if (CinCurPath == null || _cinSelNode >= CinCurPath.Nodes.Count) _cinSelNode = -1;
        _cinVizDirty = true;
        CinUiRefresh();
    }
    // runs `change`, one undo step
    void CinEdit(string label, Action change)
    {
        var b = CinSnap(); int cb = _cinCur;
        change();
        Push(new CinOp(this, "camera path: " + label, b, cb, CinSnap(), _cinCur));
        _cinVizDirty = true;
        CinUiRefresh();
    }

    // ------------------------------------------------------------------ look (environment) apply / restore
    bool _cinLookOn; float _cinFlash;
    (float tod, int weather, float exp, bool glow, float glowI, float glowS, float glowB, Godot.Environment.GlowBlendModeEnum glowMode, float glowThr,
        bool adj, float bri, float con, float sat, float skyExp) _cinEnvSnap;
    float _cinBaseSunE, _cinBaseAmbE, _cinBaseExp, _cinBaseSkyExp;
    DirectionalLight3D _cinBoltLight;

    void CinLookSnapshot()
    {
        if (_cinLookOn || _env == null) return;
        _cinEnvSnap = (_timeOfDay, _weather, _env.TonemapExposure, _env.GlowEnabled, _env.GlowIntensity, _env.GlowStrength, _env.GlowBloom, _env.GlowBlendMode, _env.GlowHdrThreshold,
            _env.AdjustmentEnabled, _env.AdjustmentBrightness, _env.AdjustmentContrast, _env.AdjustmentSaturation, CinSkyExposure());
        _cinLookOn = true;
    }

    // the sky shader's exposure uniform reads back as nil until something sets it (default 1)
    float CinSkyExposure() { var v = _skyMat?.GetShaderParameter("exposure") ?? default; return v.VariantType is Variant.Type.Float or Variant.Type.Int ? (float)v.AsDouble() : 1f; }

    void CinApplyLook(CinLook l)
    {
        if (_env == null || _sun == null || l == null) return;
        CinLookSnapshot();
        _timeOfDay = l.Time; _weather = Math.Clamp(l.Weather, 0, WeatherNames.Length - 1);
        ApplyTimeOfDay();
        // night: the editor's light sits below the horizon; for a video the moonlight comes from above (the sky draws its disc there)
        float dayT = Mathf.Sin(Mathf.Pi * (l.Time - 6f) / 12f);
        if (dayT < -0.05f)
        {
            _sun.RotationDegrees = new Vector3(-Mathf.Lerp(12f, 40f, Mathf.Clamp(-dayT * 1.5f, 0f, 1f)), l.Time / 24f * 360f + 270f, 0f);
            _sun.ShadowEnabled = _gfxShadows;
        }
        _sun.LightColor = new Color(_sun.LightColor.R * l.SunTint.R, _sun.LightColor.G * l.SunTint.G, _sun.LightColor.B * l.SunTint.B);
        _sun.LightEnergy *= l.SunMul;
        _env.AmbientLightEnergy *= l.AmbMul;
        if (l.SkyDay >= 0f) _skyMat.SetShaderParameter("day", l.SkyDay);
        if (l.Clouds >= 0f) _skyMat.SetShaderParameter("cloud_cover", l.Clouds);
        if (l.Haze >= 0f) _skyMat.SetShaderParameter("haze", l.Haze);
        _env.FogDensity *= Math.Max(0f, l.Fog);
        _env.TonemapExposure = l.Exposure;
        _env.GlowEnabled = l.Glow > 0.01f;
        _env.GlowIntensity = 0.6f + l.Glow; _env.GlowStrength = 1f; _env.GlowBloom = 0.04f * l.Glow; _env.GlowHdrThreshold = 1.1f - 0.25f * l.Glow;
        _env.GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Softlight;
        _env.AdjustmentEnabled = true; _env.AdjustmentBrightness = 1f; _env.AdjustmentContrast = l.Contrast; _env.AdjustmentSaturation = l.Saturation;
        _cinBaseSunE = _sun.LightEnergy; _cinBaseAmbE = _env.AmbientLightEnergy; _cinBaseExp = l.Exposure; _cinBaseSkyExp = _cinEnvSnap.skyExp;
        EnvFxBase();
        CinPrecipSetup(l);
    }

    // per frame while the look is on: lightning flash on top of the base look
    void CinLookFrame(CinLook l, float t)
    {
        if (!_cinLookOn || l == null || _env == null) return;
        float f = l.Lightning > 0f ? CinFlash(l.Lightning, t, out var bolt) : 0f;
        if (f > 0f || _cinFlash > 0f)
        {
            _sun.LightEnergy = _cinBaseSunE; _env.AmbientLightEnergy = _cinBaseAmbE + f * 1.4f;
            _env.TonemapExposure = _cinBaseExp * (1f + 0.35f * f);
            _skyMat.SetShaderParameter("exposure", _cinBaseSkyExp * (1f + 3.5f * f));
            EnvFxBase();
        }
        _cinFlash = f;
        CinBoltFrame(l, t, f);
        CinPrecipFrame(t);
    }

    void CinRestoreLook()
    {
        if (!_cinLookOn || _env == null) return;
        var s = _cinEnvSnap;
        _timeOfDay = s.tod; _weather = s.weather;
        _skyMat?.SetShaderParameter("exposure", s.skyExp);
        ApplyTimeOfDay();
        _env.TonemapExposure = s.exp; _env.GlowEnabled = s.glow; _env.GlowIntensity = s.glowI; _env.GlowStrength = s.glowS; _env.GlowBloom = s.glowB; _env.GlowBlendMode = s.glowMode; _env.GlowHdrThreshold = s.glowThr;
        _env.AdjustmentEnabled = s.adj; _env.AdjustmentBrightness = s.bri; _env.AdjustmentContrast = s.con; _env.AdjustmentSaturation = s.sat;
        _cinLookOn = false; _cinFlash = 0f;
        CinPrecipFree();
        if (_cinBoltLight != null && IsInstanceValid(_cinBoltLight)) { _cinBoltLight.QueueFree(); _cinBoltLight = null; }
        if (_cinBolt != null && IsInstanceValid(_cinBolt)) { _cinBolt.QueueFree(); _cinBolt = null; }
    }

    // ------------------------------------------------------------------ lightning
    static float CinHash(int k, int salt) { uint h = (uint)(k * 73856093) ^ (uint)(salt * 19349663) ^ 0x9E3779B9u; h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15; return (h & 0xFFFFFF) / 16777215f; }
    // flash brightness 0..1 at time t for `perMin` flashes a minute (deterministic in t); bolt = event index or -1
    static float CinFlash(float perMin, float t, out int bolt)
    {
        bolt = -1;
        if (perMin <= 0f) return 0f;
        float mean = 60f / perMin, ev = 0.8f + mean * 0.3f * CinHash(0, 7);
        for (int k = 0; k < 10000 && ev <= t; k++)
        {
            float tau = t - ev;
            if (tau < 0.9f)
            {
                float amp = 0.7f + 0.3f * CinHash(k, 1), f = 0f;
                for (int p = 0; p < 3; p++)
                {
                    float at = p * (0.07f + 0.08f * CinHash(k, 10 + p)), a = p == 0 ? 1f : 0.35f + 0.6f * CinHash(k, 20 + p);
                    if (tau >= at) f = Mathf.Max(f, a * Mathf.Exp(-(tau - at) * 14f));
                }
                bolt = k;
                return Mathf.Clamp(f * amp, 0f, 1f);
            }
            ev += mean * (0.35f + 1.3f * CinHash(k, 3));
        }
        return 0f;
    }

    MeshInstance3D _cinBolt; int _cinBoltIx = -1;
    void CinBoltFrame(CinLook l, float t, float f)
    {
        int k = -1;
        float ff = l.Lightning > 0f ? CinFlash(l.Lightning, t, out k) : 0f;
        if (ff <= 0.02f || k < 0)
        {
            if (_cinBolt != null) _cinBolt.Visible = false;
            if (_cinBoltLight != null) _cinBoltLight.Visible = false;
            return;
        }
        var cam = CinActiveCam();
        if (cam == null) return;
        if (_cinBolt == null || !IsInstanceValid(_cinBolt))
        {
            _cinBolt = new MeshInstance3D { Name = "CinemaBolt", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _cinBolt.MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(0.85f, 0.9f, 1f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BlendMode = BaseMaterial3D.BlendModeEnum.Add, CullMode = BaseMaterial3D.CullModeEnum.Disabled, DisableFog = true, EmissionEnabled = true, Emission = new Color(0.8f, 0.86f, 1f), EmissionEnergyMultiplier = 6f };
            AddChild(_cinBolt);
            _cinBoltLight = new DirectionalLight3D { Name = "CinemaLightning", LightColor = new Color(0.82f, 0.88f, 1f), ShadowEnabled = false };
            AddChild(_cinBoltLight);
        }
        if (_cinBoltIx != k)
        {
            _cinBoltIx = k;
            // bolt in front of the camera, 500–1500 m away, ±70° off the view direction
            var fwd = -cam.GlobalTransform.Basis.Z; fwd.Y = 0; fwd = fwd.LengthSquared() < 1e-4f ? Vector3.Forward : fwd.Normalized();
            float yaw = Mathf.DegToRad((CinHash(k, 40) - 0.5f) * 140f), dist = 500f + 1000f * CinHash(k, 41);
            var dir = new Basis(Vector3.Up, yaw) * fwd;
            var g = cam.GlobalPosition + dir * dist;
            g.Y = Mathf.Max(0f, SampleTerrain(g.X, g.Z));
            var top = g + new Vector3((CinHash(k, 42) - 0.5f) * 120f, 380f + 120f * CinHash(k, 43), (CinHash(k, 44) - 0.5f) * 120f);
            var im = new ImmediateMesh();
            im.SurfaceBegin(Mesh.PrimitiveType.Triangles);
            void Seg(Vector3 a, Vector3 b, float w)
            {
                foreach (var side in new[] { Vector3.Right, Vector3.Back })
                {
                    var o = side * w;
                    im.SurfaceAddVertex(a - o); im.SurfaceAddVertex(a + o); im.SurfaceAddVertex(b + o);
                    im.SurfaceAddVertex(a - o); im.SurfaceAddVertex(b + o); im.SurfaceAddVertex(b - o);
                }
            }
            void Bolt(Vector3 a, Vector3 b, float w, int depth, int salt)
            {
                int n = 14; var prev = a;
                for (int i = 1; i <= n; i++)
                {
                    float u = i / (float)n;
                    var p = a.Lerp(b, u);
                    if (i < n) p += new Vector3((CinHash(salt, i * 3) - 0.5f), 0f, (CinHash(salt, i * 3 + 1) - 0.5f)) * (a.DistanceTo(b) * 0.09f);
                    Seg(prev, p, w);
                    if (depth > 0 && i < n - 2 && CinHash(salt, i * 7 + 5) > 0.72f)
                    {
                        var e = p + new Vector3((CinHash(salt, i * 9) - 0.5f) * 140f, -60f - 80f * CinHash(salt, i * 9 + 1), (CinHash(salt, i * 9 + 2) - 0.5f) * 140f);
                        Bolt(p, e, w * 0.5f, depth - 1, salt * 31 + i);
                    }
                    prev = p;
                }
            }
            Bolt(top, g, 1.6f, 2, k + 101);
            im.SurfaceEnd();
            _cinBolt.Mesh = im;
            _cinBoltLight.LookAtFromPosition(top, g, Vector3.Forward);
        }
        _cinBolt.Visible = ff > 0.12f;
        ((StandardMaterial3D)_cinBolt.MaterialOverride).AlbedoColor = new Color(0.85f, 0.9f, 1f, Mathf.Clamp(ff * 1.5f, 0f, 1f));
        _cinBoltLight.Visible = true;
        _cinBoltLight.LightEnergy = ff * 2.2f;
    }

    // ------------------------------------------------------------------ rain / snow (deterministic in the uniform time)
    const string CinPrecipShader = @"shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, shadows_disabled, world_vertex_coords, fog_disabled;
uniform float t = 0.0;
uniform float amount = 1.0;
uniform float box = 44.0;
uniform float fall = 9.0;
uniform float len = 0.7;
uniform float width = 0.014;
uniform vec3 wind = vec3(1.2, 0.0, 0.5);
uniform vec4 tint : source_color = vec4(0.7, 0.75, 0.82, 0.35);
uniform float snow = 0.0;
varying float v_a;
varying vec2 v_uv;
void vertex() {
	vec4 sd = COLOR;
	v_uv = UV;
	v_a = step(sd.a, amount);
	float sp = 0.8 + 0.4 * fract(sd.a * 7.13);
	vec3 p = sd.rgb * box;
	p.y -= t * fall * sp;
	p.xz += wind.xz * t * sp;
	p.x += snow * sin(t * 1.3 + sd.a * 40.0) * 0.6;
	p.z += snow * cos(t * 1.1 + sd.r * 40.0) * 0.6;
	vec3 c = CAMERA_POSITION_WORLD;
	p = mod(p - c + box * 0.5, vec3(box)) - box * 0.5 + c;
	vec3 vel = normalize(vec3(wind.x, -fall, wind.z));
	vec3 tc = normalize(c - p);
	vec3 side = normalize(cross(vel, tc));
	float d = length(c - p);
	vec3 along = mix(vel, normalize(cross(side, tc)), snow);
	float l = mix(len, width * 1.0, snow);
	VERTEX = p + along * (UV.y - 0.5) * l + side * (UV.x - 0.5) * width * (1.0 + d * 0.03);
	v_a *= smoothstep(box * 0.5, box * 0.2, d) * smoothstep(0.6, 2.0, d);
}
void fragment() {
	float edge = 1.0 - abs(v_uv.x - 0.5) * 2.0;
	float ends = sin(v_uv.y * 3.14159);
	float dotm = 1.0 - smoothstep(0.2, 0.5, length(v_uv - 0.5));
	float a = mix(edge * ends, dotm, snow);
	ALBEDO = tint.rgb;
	ALPHA = clamp(a * tint.a * v_a, 0.0, 1.0);
}";

    MeshInstance3D _cinPrecip; ShaderMaterial _cinPrecipMat; float _cinPrecipT;
    void CinPrecipSetup(CinLook l)
    {
        if (l == null || l.Rain <= 0.001f) { CinPrecipFree(); return; }
        if (_cinPrecip == null || !IsInstanceValid(_cinPrecip))
        {
            const int count = 14000;
            var verts = new Vector3[count * 4]; var uvs = new Vector2[count * 4]; var cols = new Color[count * 4]; var idx = new int[count * 6];
            var rng = new RandomNumberGenerator { Seed = 12345 };
            for (int i = 0; i < count; i++)
            {
                var c = new Color(rng.Randf(), rng.Randf(), rng.Randf(), rng.Randf());
                for (int v = 0; v < 4; v++) { verts[i * 4 + v] = Vector3.Zero; cols[i * 4 + v] = c; uvs[i * 4 + v] = new Vector2(v == 1 || v == 2 ? 1 : 0, v >= 2 ? 1 : 0); }
                int b = i * 4, o = i * 6;
                idx[o] = b; idx[o + 1] = b + 1; idx[o + 2] = b + 2; idx[o + 3] = b; idx[o + 4] = b + 2; idx[o + 5] = b + 3;
            }
            var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
            arr[(int)Mesh.ArrayType.Vertex] = verts; arr[(int)Mesh.ArrayType.TexUV] = uvs; arr[(int)Mesh.ArrayType.Color] = cols; arr[(int)Mesh.ArrayType.Index] = idx;
            var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
            _cinPrecipMat = new ShaderMaterial { Shader = new Godot.Shader { Code = CinPrecipShader } };
            _cinPrecip = new MeshInstance3D { Name = "CinemaPrecipitation", Mesh = am, MaterialOverride = _cinPrecipMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                CustomAabb = new Aabb(new Vector3(-1e5f, -1e4f, -1e5f), new Vector3(2e5f, 2e4f, 2e5f)), ExtraCullMargin = 16384f };
            AddChild(_cinPrecip);
        }
        float night = Mathf.Clamp(Mathf.Sin(Mathf.Pi * (l.Time - 6f) / 12f), 0f, 1f);
        _cinPrecipMat.SetShaderParameter("amount", Mathf.Clamp(l.Rain, 0f, 1f));
        _cinPrecipMat.SetShaderParameter("snow", l.Snow ? 1f : 0f);
        _cinPrecipMat.SetShaderParameter("fall", l.Snow ? 1.4f : 9f + 4f * l.Rain);
        _cinPrecipMat.SetShaderParameter("box", l.Snow ? 36f : 44f);
        _cinPrecipMat.SetShaderParameter("width", l.Snow ? 0.06f : 0.014f);
        _cinPrecipMat.SetShaderParameter("wind", l.Snow ? new Vector3(0.6f, 0f, 0.3f) : new Vector3(1.2f + 2f * l.Rain, 0f, 0.5f + l.Rain));
        var tint = l.Snow ? new Color(0.95f, 0.96f, 1f, 0.85f) : new Color(0.72f, 0.76f, 0.84f, 0.28f + 0.12f * l.Rain);
        tint = new Color(tint.R * (0.25f + 0.75f * night), tint.G * (0.25f + 0.75f * night), tint.B * (0.3f + 0.7f * night), tint.A);
        _cinPrecipMat.SetShaderParameter("tint", tint);
        _cinPrecip.Visible = true;
    }
    void CinPrecipFrame(float t) { if (_cinPrecipMat != null && _cinPrecip != null && IsInstanceValid(_cinPrecip)) { _cinPrecipT = t; _cinPrecipMat.SetShaderParameter("t", t); } }
    void CinPrecipFree() { if (_cinPrecip != null && IsInstanceValid(_cinPrecip)) _cinPrecip.QueueFree(); _cinPrecip = null; _cinPrecipMat = null; }

    Camera3D CinActiveCam() => _recCam != null && IsInstanceValid(_recCam) ? _recCam : _cam;

    // ------------------------------------------------------------------ targets: monuments + custom prefabs
    sealed class CinTarget { public string Name, Kind; public Vector3 Centre; public float Radius; }
    List<CinTarget> CinTargets()
    {
        var list = new List<CinTarget>();
        try { ScanMonuments(); } catch (Exception e) { GD.PrintErr("[cinema] monuments: " + e.Message); }
        foreach (var en in _monEntries)
        {
            if (!MonEntryLive(en)) continue;
            var c = en.Ins.Node.GlobalPosition; float r = 30f;
            if (InstanceAabb(en.Ins, out var bb)) { c = bb.GetCenter(); r = Mathf.Clamp(bb.Size.Length() * 0.5f, 10f, 400f); }
            list.Add(new CinTarget { Name = MonEntryName(en.Ins), Kind = en.Marker ? "Marker" : "Monument", Centre = c, Radius = r });
        }
        var groups = new Dictionary<int, (Aabb box, bool any)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || ins.GroupId == 0 || !_customGroupNames.ContainsKey(ins.GroupId)) continue;
            Aabb b = InstanceAabb(ins, out var ib) ? ib : new Aabb(ins.Node.GlobalPosition, Vector3.Zero);
            groups[ins.GroupId] = groups.TryGetValue(ins.GroupId, out var g) && g.any ? (g.box.Merge(b), true) : (b, true);
        }
        foreach (var (gid, g) in groups)
            list.Add(new CinTarget { Name = _customGroupNames[gid], Kind = "Custom prefab", Centre = g.box.GetCenter(), Radius = Mathf.Clamp(g.box.Size.Length() * 0.5f, 5f, 400f) });
        return list.OrderBy(t => t.Kind == "Custom prefab" ? 1 : 0).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    string _cinLastEnc = "";
}
