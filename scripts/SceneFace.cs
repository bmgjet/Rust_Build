// Copied from Rust Royale (libs/RoyaleCore/Bench), so the Scene Creator reads and checks a file the way the game does: change it there.
namespace RustBuild.Scene;

// A face in a scene, as numbers: what the mouth, the eyes and the brows do (SceneFace), the expressions that have names, the shapes of a
// mouth that speaks, and a mouth read out of a sound file (LipTrack). Plain arithmetic, no engine: the game plays it (GameView.CutPeople.cs,
// render/RW_Face.cs) and RustBuild's Scene Creator draws the same from a copy of this file.

/// <summary>What a face does, every part 0 (at rest) to 1; more or less than that is allowed, and looks it.</summary>
public struct SceneFace
{
    /// <summary>The parts by name, in the order of the values. "smile" and "brow_up" are the two sides together (Set).</summary>
    public static readonly string[] Parts =
    {
        "jaw", "wide", "round", "press", "tuck", "lip_up", "lip_down", "smile_l", "smile_r", "frown", "brow_up_l", "brow_up_r", "brow_down", "brow_sad", "squint", "sneer", "lids", "jaw_side",
    };
    public const int Jaw = 0, Wide = 1, Round = 2, Press = 3, Tuck = 4, LipUp = 5, LipDown = 6, SmileL = 7, SmileR = 8, Frown = 9, BrowUpL = 10, BrowUpR = 11, BrowDown = 12, BrowSad = 13, Squint = 14, Sneer = 15, Lids = 16, JawSide = 17, Count = 18;

    /// <summary>Sets a part of an array of Count values by its name; false: no such part.</summary>
    public static bool Set(float[] v, string part, float to)
    {
        if (part == "smile") { v[SmileL] = v[SmileR] = to; return true; } if (part == "brow_up") { v[BrowUpL] = v[BrowUpR] = to; return true; }
        int i = Array.IndexOf(Parts, part); if (i < 0) return false; v[i] = to; return true;
    }

    /// <summary>The expressions with a name.</summary>
    public static readonly Dictionary<string, (string part, float v)[]> Expressions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["neutral"] = Array.Empty<(string, float)>(),
        ["happy"] = new[] { ("smile", 0.8f), ("squint", 0.45f), ("brow_up", 0.2f) },
        ["grin"] = new[] { ("smile", 1f), ("lip_up", 0.6f), ("lip_down", 0.35f), ("jaw", 0.08f), ("squint", 0.6f) },
        ["laugh"] = new[] { ("smile", 1f), ("lip_up", 0.7f), ("jaw", 0.55f), ("squint", 0.9f), ("lids", 0.45f), ("brow_up", 0.3f) },
        ["smirk"] = new[] { ("smile_l", 0.9f), ("smile_r", 0.05f), ("brow_up_r", 0.45f), ("squint", 0.3f) },
        ["sad"] = new[] { ("frown", 0.75f), ("brow_sad", 0.9f), ("lids", 0.22f), ("lip_down", 0.1f) },
        ["crying"] = new[] { ("frown", 1f), ("brow_sad", 1.1f), ("lids", 0.55f), ("squint", 0.8f), ("lip_down", 0.6f), ("jaw", 0.2f) },
        ["angry"] = new[] { ("brow_down", 0.95f), ("squint", 0.5f), ("press", 0.6f), ("frown", 0.45f), ("sneer", 0.25f) },
        ["furious"] = new[] { ("brow_down", 1.2f), ("squint", 0.4f), ("sneer", 1f), ("lip_up", 0.8f), ("lip_down", 0.8f), ("wide", 0.5f), ("jaw", 0.12f), ("lids", -0.35f) },
        ["scared"] = new[] { ("brow_up", 0.75f), ("brow_sad", 0.85f), ("lids", -0.8f), ("wide", 0.45f), ("lip_down", 0.45f), ("jaw", 0.2f) },
        ["terrified"] = new[] { ("brow_up", 1f), ("brow_sad", 1.1f), ("lids", -1f), ("wide", 0.55f), ("lip_down", 0.8f), ("jaw", 0.65f) },
        ["surprised"] = new[] { ("brow_up", 1f), ("lids", -0.8f), ("jaw", 0.42f), ("round", 0.25f) },
        ["pain"] = new[] { ("brow_down", 0.8f), ("brow_sad", 0.6f), ("lids", 0.8f), ("squint", 1f), ("wide", 0.8f), ("lip_up", 0.7f), ("lip_down", 0.7f), ("sneer", 0.6f), ("jaw", 0.1f) },
        ["disgust"] = new[] { ("sneer", 1f), ("lip_up", 0.55f), ("brow_down", 0.5f), ("squint", 0.6f), ("frown", 0.5f) },
        ["tired"] = new[] { ("lids", 0.5f), ("frown", 0.2f), ("brow_sad", 0.3f) },
        ["suspicious"] = new[] { ("squint", 0.9f), ("lids", 0.32f), ("brow_down", 0.45f), ("brow_up_l", 0.4f), ("press", 0.3f) },
        ["determined"] = new[] { ("brow_down", 0.65f), ("press", 0.7f), ("squint", 0.3f) },
        ["thinking"] = new[] { ("brow_up_l", 0.6f), ("brow_down", 0.25f), ("press", 0.4f), ("jaw_side", 0.3f) },
        ["shout"] = new[] { ("jaw", 0.9f), ("brow_down", 0.9f), ("lip_up", 0.5f), ("lip_down", 0.6f), ("squint", 0.4f), ("wide", 0.25f) },
        ["dead"] = new[] { ("jaw", 0.28f), ("lids", 0.4f) },
        ["asleep"] = new[] { ("lids", 1f), ("jaw", 0.06f) },
    };

    /// <summary>The shapes a speaking mouth goes through, by the sounds they are for.</summary>
    public static readonly Dictionary<string, (string part, float v)[]> Mouths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rest"] = Array.Empty<(string, float)>(),
        ["aa"] = new[] { ("jaw", 0.72f), ("lip_down", 0.2f), ("wide", 0.1f) },                        // father, cut
        ["eh"] = new[] { ("jaw", 0.45f), ("wide", 0.4f), ("lip_down", 0.2f) },                        // bed, bad
        ["ee"] = new[] { ("jaw", 0.18f), ("wide", 0.85f), ("lip_down", 0.3f), ("lip_up", 0.25f) },    // see, day
        ["ih"] = new[] { ("jaw", 0.26f), ("wide", 0.45f), ("lip_down", 0.2f) },                       // sit
        ["oh"] = new[] { ("jaw", 0.5f), ("round", 0.65f) },                                           // go, saw
        ["oo"] = new[] { ("jaw", 0.2f), ("round", 1f) },                                              // you, w
        ["mbp"] = new[] { ("press", 1f) },                                                            // m, b, p: shut
        ["fv"] = new[] { ("tuck", 1f), ("jaw", 0.08f), ("lip_up", 0.2f) },                            // f, v: the lower lip under the teeth
        ["ss"] = new[] { ("jaw", 0.08f), ("wide", 0.5f), ("lip_down", 0.35f), ("lip_up", 0.2f) },     // s, z, t, d, n
        ["sh"] = new[] { ("jaw", 0.14f), ("round", 0.6f), ("lip_down", 0.3f) },                       // sh, ch, j
        ["th"] = new[] { ("jaw", 0.2f), ("wide", 0.15f), ("lip_down", 0.15f) },                       // th
        ["ll"] = new[] { ("jaw", 0.3f), ("wide", 0.2f), ("lip_down", 0.15f) },                        // l, k, g
        ["rr"] = new[] { ("jaw", 0.2f), ("round", 0.45f) },                                           // r
    };
    public static void Add(float[] to, (string part, float v)[] what, float w)
    {
        foreach (var (p, v) in what) { if (p == "smile") { to[SmileL] += v * w; to[SmileR] += v * w; } else if (p == "brow_up") { to[BrowUpL] += v * w; to[BrowUpR] += v * w; } else { int i = Array.IndexOf(Parts, p); if (i >= 0) to[i] += v * w; } }
    }

    /// <summary>English spelling to mouth shapes, roughly: (shape, how long beside the others, seconds of silence after it).</summary>
    public static List<(string shape, float len)> Spell(string text)
    {
        var l = new List<(string, float)>(); string s = (text ?? "").ToLowerInvariant(); int i = 0;
        bool At(string q) => string.CompareOrdinal(s, i, q, 0, q.Length) == 0;
        void Put(string shape, float len, int eat) { if (l.Count > 0 && l[^1].Item1 == shape && shape != "rest") l[^1] = (shape, l[^1].Item2 + len * 0.5f); else l.Add((shape, len)); i += eat; }
        while (i < s.Length)
        {
            char c = s[i];
            if (At("tch")) Put("sh", 1f, 3); else if (At("sh") || At("ch")) Put("sh", 1f, 2); else if (At("th")) Put("th", 0.8f, 2); else if (At("ph")) Put("fv", 0.9f, 2); else if (At("wh")) Put("oo", 0.7f, 2); else if (At("igh")) { Put("aa", 0.9f, 0); Put("ee", 0.7f, 3); } else if (At("ght")) Put("ss", 0.6f, 3); else if (At("ck") || At("ng") || At("qu")) Put(At("qu") ? "oo" : "ll", 0.7f, 2);
            else if (At("oo") || At("ou") && !At("out") || At("ew") || At("ue")) Put("oo", 1.5f, 2); else if (At("out") || At("ow")) { Put("aa", 0.9f, 0); Put("oo", 0.8f, 2); } else if (At("ee") || At("ea") || At("ie") || At("ei")) Put("ee", 1.5f, 2); else if (At("ai") || At("ay") || At("ey")) { Put("eh", 0.8f, 0); Put("ee", 0.8f, 2); } else if (At("oa") || At("aw") || At("au") || At("oi") || At("oy")) Put("oh", 1.5f, 2);
            else switch (c)
            {
                case 'a': Put(i == 0 || !char.IsLetter(s[Math.Max(0, i - 1)]) || i + 1 >= s.Length || "rlsf".IndexOf(s[i + 1]) >= 0 ? "aa" : "eh", 1.2f, 1); break;
                case 'e': if (i + 1 >= s.Length || !char.IsLetter(s[i + 1])) { if (i > 0 && l.Count > 0 && i > 2 && char.IsLetter(s[i - 1]) && char.IsLetter(s[i - 2])) { i++; break; } Put("ee", 1.2f, 1); } else Put("eh", 1f, 1); break;   // (a last e is not spoken)
                case 'i': Put(i + 1 >= s.Length || !char.IsLetter(s[i + 1]) || i == 0 && s.Length > 1 && !char.IsLetter(s[1]) ? "aa" : "ih", 1f, 1); break; case 'y': Put(i == 0 || !char.IsLetter(s[i - 1]) ? "ih" : "ee", 0.9f, 1); break;
                case 'o': Put("oh", 1.2f, 1); break; case 'u': Put(i > 0 && s[i - 1] == 'j' ? "oo" : "aa", 0.9f, 1); break; case 'w': Put("oo", 0.7f, 1); break; case 'm' or 'b' or 'p': Put("mbp", 0.8f, 1); break; case 'f' or 'v': Put("fv", 0.9f, 1); break;
                case 's' or 'z' or 'x' or 't' or 'd' or 'n' or 'c': Put(c == 'c' && i + 1 < s.Length && "eiy".IndexOf(s[i + 1]) < 0 ? "ll" : "ss", 0.65f, 1); break; case 'j': Put("sh", 0.9f, 1); break; case 'l' or 'k' or 'g' or 'q': Put("ll", 0.6f, 1); break; case 'r': Put("rr", 0.7f, 1); break;
                case ',' or ';' or ':' or '-': Put("rest", 1.6f, 1); break; case '.' or '!' or '?': Put("rest", 2.6f, 1); break; default: if (char.IsDigit(c)) Put("eh", 2f, 1); else i++; break;
            }
        }
        return l;
    }
}

/// <summary>A mouth through a line that is spoken: Rate frames a second of the first seven parts of a face (jaw .. lip_down).</summary>
public sealed class LipTrack
{
    public const int Rate = 60, Parts = 7; public float Seconds; public float[] V = Array.Empty<float>();
    public int Frames => V.Length / Parts;
    /// <summary>Adds the mouth at t seconds to a face, times w.</summary>
    public void At(float t, float[] face, float w = 1f)
    {
        if (Frames == 0 || t < 0 || t > Seconds + 0.2f) return; float f = t * Rate; int i = Math.Clamp((int)f, 0, Frames - 1), j = Math.Min(i + 1, Frames - 1); float k = Math.Clamp(f - i, 0f, 1f); for (int p = 0; p < Parts; p++) face[p] += (V[i * Parts + p] * (1 - k) + V[j * Parts + p] * k) * w;
    }

    /// <summary>A line without a sound: the mouth shapes its text at the pace of speech, or in so many seconds.</summary>
    public static LipTrack OfText(string text, float seconds = 0)
    {
        var sp = SceneFace.Spell(text); float sum = sp.Sum(x => x.len); if (seconds <= 0) seconds = MathF.Max(0.3f, sum * 0.075f); int n = (int)(seconds * Rate) + 1; var open = new float[n]; Array.Fill(open, 1f); return Shape(n, seconds, open, null, null, null, sp);
    }

    /// <summary>
    /// The mouth out of the sound: how loud it is opens it, where its loudness lies (the vowel's two resonances, the hiss of an s) shapes it. With the
    /// words beside it their shapes are laid along the parts that are spoken, so an m shuts the mouth and an oo rounds it.
    /// </summary>
    public static LipTrack OfSound(float[] mono, int rate, string text = "")
    {
        if (mono == null || mono.Length < rate / 20) return new LipTrack(); float secs = mono.Length / (float)rate; int n = (int)(secs * Rate) + 1; const int N = 1024; int win = Math.Min(N, Math.Max(256, rate / 32));
        var loud = new float[n]; var f1 = new float[n]; var f2 = new float[n]; var hiss = new float[n]; var re = new float[N]; var im = new float[N];
        for (int f = 0; f < n; f++)
        {
            int c = (int)((long)f * rate / Rate), a = c - win / 2; float e = 0, was = 0; Array.Clear(re); Array.Clear(im);
            for (int i = 0; i < win; i++) { int q = a + i; float x = q >= 0 && q < mono.Length ? mono[q] : 0f; e += x * x; float hi = x - was * 0.9f; was = x; re[i] = hi * (0.5f - 0.5f * MathF.Cos(MathF.Tau * i / (win - 1))); }   // (the highs lifted, as the ear has them)
            loud[f] = MathF.Sqrt(e / win); if (loud[f] < 1e-4f) continue; Fft(re, im); float B(float lo, float hi, out float mid) { float s = 0, m = 0; for (int b = Math.Max(1, (int)(lo * N / rate)); b <= Math.Min(N / 2 - 1, (int)(hi * N / rate)); b++) { float p = re[b] * re[b] + im[b] * im[b]; s += p; m += p * b; } mid = s > 0 ? m / s * rate / N : (lo + hi) / 2; return s; }
            float low = B(220, 1000, out float m1), high = B(1000, 2900, out float m2), top = B(3600, MathF.Min(9000, rate * 0.48f), out _), all = low + high + top + 1e-9f; f1[f] = Math.Clamp((m1 - 330f) / 380f, 0f, 1f); f2[f] = Math.Clamp((m2 - 1150f) / 900f, 0f, 1f) * Math.Clamp(high / (low * 0.25f + 1e-9f), 0f, 1f); hiss[f] = Math.Clamp((top / all - 0.35f) * 2.5f, 0f, 1f);
        }
        var sorted = loud.OrderBy(x => x).ToArray(); float floor = sorted[(int)(n * 0.08f)], peak = MathF.Max(sorted[Math.Min(n - 1, (int)(n * 0.95f))], 0.004f), gate = MathF.Max(floor * 1.8f, peak * 0.07f); var open = new float[n]; for (int f = 0; f < n; f++) open[f] = loud[f] <= gate ? 0f : MathF.Pow(Math.Clamp((loud[f] - gate) / (peak - gate + 1e-6f), 0f, 1.15f), 0.55f);
        return Shape(n, secs, open, f1, f2, hiss, string.IsNullOrWhiteSpace(text) ? null : SceneFace.Spell(text));
    }

    static LipTrack Shape(int n, float secs, float[] open, float[] f1, float[] f2, float[] hiss, List<(string shape, float len)> words)
    {
        var o = new LipTrack { Seconds = secs, V = new float[n * Parts] }; var face = new float[SceneFace.Count]; float spoken = 0; bool sound = f1 != null; for (int f = 0; f < n; f++) if (open[f] > 0.02f) spoken++;
        // the words' shapes along the spoken frames (their pauses only where there is no sound to say where the pauses are)
        var said = words?.Where(w => !sound || w.shape != "rest").ToList(); float sum = said?.Sum(w => w.len) ?? 0, done = 0, upto = 0; int at = -1;
        for (int f = 0; f < n; f++)
        {
            Array.Clear(face); float op = open[f]; bool text = sum > 0;
            if (text) { if (op > 0.02f) done++; float here = done / MathF.Max(1f, spoken) * sum; while (at + 1 < said.Count && (at < 0 || here > upto)) { at++; upto += said[at].len; } SceneFace.Add(face, SceneFace.Mouths[said[Math.Max(0, at)].shape], sound ? 0.35f + 0.65f * MathF.Min(1f, op) : 1f); if (op <= 0.02f && sound) Array.Clear(face); }
            if (sound)
            {
                float w = text ? 0.35f : 1f, h = hiss[f]; for (int p = 0; p < Parts; p++) face[p] *= text ? 0.8f : 1f; bool shut = text && at >= 0 && said[at].shape is "mbp" or "fv";
                if (!shut) { face[SceneFace.Jaw] += w * op * (1 - h) * (0.22f + 0.62f * f1[f]); face[SceneFace.Wide] += w * op * (0.75f * f2[f] + 0.3f * h); face[SceneFace.Round] += w * op * (1 - h) * MathF.Max(0f, 0.75f - f2[f] * 1.6f) * (1f - f1[f] * 0.6f); face[SceneFace.LipDown] += w * op * (0.18f + 0.25f * h); face[SceneFace.LipUp] += w * op * 0.12f; } else face[SceneFace.Jaw] *= 0.4f;
            }
            for (int p = 0; p < Parts; p++) o.V[f * Parts + p] = Math.Clamp(face[p], 0f, 1.1f);
        }
        // a mouth is quick, not instant: it is on its way before the sound (the shapes smoothed over 5 frames, 2 of them ahead)
        var v = (float[])o.V.Clone(); float[] k = { 0.12f, 0.22f, 0.3f, 0.22f, 0.14f }; for (int f = 0; f < n; f++) for (int p = 0; p < Parts; p++) { float s = 0; for (int j = 0; j < 5; j++) s += k[j] * v[Math.Clamp(f + j - 1, 0, n - 1) * Parts + p]; o.V[f * Parts + p] = s; }
        return o;
    }

    static void Fft(float[] re, float[] im)
    {
        int n = re.Length; for (int i = 1, j = 0; i < n; i++) { int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); } }
        for (int len = 2; len <= n; len <<= 1) { float ang = -MathF.Tau / len, wr = MathF.Cos(ang), wi = MathF.Sin(ang); for (int i = 0; i < n; i += len) { float cr = 1, ci = 0; for (int j = 0; j < len / 2; j++) { int a = i + j, b = a + len / 2; float xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr; re[b] = re[a] - xr; im[b] = im[a] - xi; re[a] += xr; im[a] += xi; (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr); } } }
    }
}
