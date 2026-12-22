using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Monument marker names are shown by the game as rich text (TextMeshPro): <size=N>, <color=red|#rrggbb[aa]>, <b>, <i>
// (nested, closed with </size> </color> </b> </i>; an open tag runs to the end), <br> / a line break; any other tag
// stays in the text as typed. <size=N> is a font size in the game's units against its default label size (14): sizes
// are drawn relative to each view's own label size. Plain-text places (lists, search, tooltips) use RtStrip.
public partial class Main
{
    const float RtGameBaseSize = 14f;

    sealed class RtRun
    {
        public string Text = "";
        public float Scale = 1f;   // font size relative to the label's default size
        public Color? Col;
        public bool Bold, Italic, Break;   // Break: a line break before this run
    }

    static readonly Dictionary<string, Color> RtNamed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = new Color(0, 0, 0), ["blue"] = new Color(0, 0, 1), ["green"] = new Color(0, 0.5f, 0), ["orange"] = new Color(1, 0.5f, 0),
        ["purple"] = new Color(0.63f, 0.13f, 0.94f), ["red"] = new Color(1, 0, 0), ["white"] = new Color(1, 1, 1), ["yellow"] = new Color(1, 1, 0),
        ["aqua"] = new Color(0, 1, 1), ["cyan"] = new Color(0, 1, 1), ["brown"] = new Color(0.65f, 0.16f, 0.16f), ["darkblue"] = new Color(0, 0, 0.63f),
        ["fuchsia"] = new Color(1, 0, 1), ["magenta"] = new Color(1, 0, 1), ["grey"] = new Color(0.5f, 0.5f, 0.5f), ["gray"] = new Color(0.5f, 0.5f, 0.5f),
        ["lightblue"] = new Color(0.68f, 0.85f, 0.9f), ["lime"] = new Color(0, 1, 0), ["maroon"] = new Color(0.5f, 0, 0), ["navy"] = new Color(0, 0, 0.5f),
        ["olive"] = new Color(0.5f, 0.5f, 0), ["silver"] = new Color(0.75f, 0.75f, 0.75f), ["teal"] = new Color(0, 0.5f, 0.5f),
    };

    static string RtUnquote(string v) { v = v.Trim(); return v.Length >= 2 && (v[0] == '"' || v[0] == '\'') && v[^1] == v[0] ? v[1..^1] : v; }

    static bool RtColor(string v, out Color c)
    {
        v = RtUnquote(v);
        c = default;
        if (RtNamed.TryGetValue(v, out c)) return true;
        if (v.Length is 4 or 5 or 7 or 9 && v[0] == '#' && v.Skip(1).All(Uri.IsHexDigit))
        {
            string h = v[1..];
            if (h.Length <= 4) h = string.Concat(h.Select(ch => new string(ch, 2)));
            byte B(int i) => Convert.ToByte(h.Substring(i, 2), 16);
            c = new Color(B(0) / 255f, B(2) / 255f, B(4) / 255f, h.Length == 8 ? B(6) / 255f : 1f);
            return true;
        }
        return false;
    }

    // TMP size values: 13 / 13px (points), 150% (of the default), +4 / -2 (relative to the default), 1.5em.
    static bool RtSize(string v, out float scale)
    {
        v = RtUnquote(v).ToLowerInvariant();
        scale = 1f;
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        float n;
        if (v.EndsWith("%") && float.TryParse(v[..^1], System.Globalization.NumberStyles.Float, ic, out n)) scale = n / 100f;
        else if (v.EndsWith("em") && float.TryParse(v[..^2], System.Globalization.NumberStyles.Float, ic, out n)) scale = n;
        else if ((v.StartsWith("+") || v.StartsWith("-")) && float.TryParse(v, System.Globalization.NumberStyles.Float, ic, out n)) scale = (RtGameBaseSize + n) / RtGameBaseSize;
        else if (float.TryParse(v.EndsWith("px") ? v[..^2] : v, System.Globalization.NumberStyles.Float, ic, out n)) scale = n / RtGameBaseSize;
        else return false;
        scale = Math.Clamp(scale, 0.05f, 20f);
        return true;
    }

    static List<RtRun> RtParse(string s)
    {
        var runs = new List<RtRun>();
        if (string.IsNullOrEmpty(s)) return runs;
        var sizes = new List<float>(); var cols = new List<Color>();
        int bold = 0, ital = 0; bool brk = false;
        var cur = new System.Text.StringBuilder();
        void Flush()
        {
            if (cur.Length == 0 && !brk) return;
            runs.Add(new RtRun { Text = cur.ToString(), Scale = sizes.Count > 0 ? sizes[^1] : 1f, Col = cols.Count > 0 ? cols[^1] : null, Bold = bold > 0, Italic = ital > 0, Break = brk });
            cur.Clear(); brk = false;
        }
        int i = 0;
        while (i < s.Length)
        {
            char ch = s[i];
            if (ch == '\n') { Flush(); brk = true; i++; continue; }
            if (ch == '\r') { i++; continue; }
            if (ch == '<')
            {
                int end = s.IndexOf('>', i + 1);
                if (end > i)
                {
                    string tag = s.Substring(i + 1, end - i - 1).Trim();
                    string low = tag.ToLowerInvariant();
                    int eq = tag.IndexOf('=');
                    string name = (eq >= 0 ? low[..eq] : low).Trim(), val = eq >= 0 ? tag[(eq + 1)..] : null;
                    bool known = true;
                    switch (name)
                    {
                        case "b" when val == null: Flush(); bold++; break;
                        case "/b": Flush(); if (bold > 0) bold--; break;
                        case "i" when val == null: Flush(); ital++; break;
                        case "/i": Flush(); if (ital > 0) ital--; break;
                        case "br" or "br/" or "br /" when val == null: Flush(); brk = true; break;
                        case "size" when val != null && RtSize(val, out float sc): Flush(); sizes.Add(sc); break;
                        case "/size": Flush(); if (sizes.Count > 0) sizes.RemoveAt(sizes.Count - 1); break;
                        case "color" when val != null && RtColor(val, out var c): Flush(); cols.Add(c); break;
                        case "/color": Flush(); if (cols.Count > 0) cols.RemoveAt(cols.Count - 1); break;
                        default:
                            if (val == null && name.StartsWith("#") && RtColor(name, out var c2)) { Flush(); cols.Add(c2); }   // <#ff0000>
                            else known = false;
                            break;
                    }
                    if (known) { i = end + 1; continue; }
                }
            }
            cur.Append(ch); i++;
        }
        Flush();
        return runs;
    }

    static bool RtHasMarkup(string s) => !string.IsNullOrEmpty(s) && (s.IndexOf('<') >= 0 || s.IndexOf('\n') >= 0) && RtParse(s) is var r && (r.Count != 1 || r[0].Text != s);
    static string RtStrip(string s)
    {
        if (string.IsNullOrEmpty(s) || (s.IndexOf('<') < 0 && s.IndexOf('\n') < 0)) return s;
        var sb = new System.Text.StringBuilder();
        foreach (var r in RtParse(s)) { if (r.Break && sb.Length > 0) sb.Append(' '); sb.Append(r.Text); }
        return sb.ToString().Trim();
    }

    // ---- layout shared by the 3D label, the 2D overlay labels and the minimap -------------------------------------
    readonly Dictionary<(Font, bool, bool), Font> _rtFonts = new();
    Font RtFont(Font baseFont, bool bold, bool italic)
    {
        baseFont ??= ThemeDB.FallbackFont;
        if (!bold && !italic) return baseFont;
        if (_rtFonts.TryGetValue((baseFont, bold, italic), out var f)) return f;
        var v = new FontVariation { BaseFont = baseFont };
        if (bold) v.VariationEmbolden = 0.9f;
        if (italic) v.VariationTransform = new Transform2D(new Vector2(1, 0), new Vector2(0.22f, 1), Vector2.Zero);
        return _rtFonts[(baseFont, bold, italic)] = v;
    }

    struct RtPlaced { public RtRun Run; public int Size; public Font Font; public float X, Base; }   // X from the left edge, Base = baseline from the top

    // Lines centred on the widest; returns the block size in pixels.
    Vector2 RtLayout(List<RtRun> runs, Font baseFont, int baseSize, List<RtPlaced> outRuns)
    {
        var lines = new List<List<RtRun>> { new() };
        foreach (var r in runs) { if (r.Break) lines.Add(new()); if (r.Text.Length > 0) lines[^1].Add(r); }
        float y = 0f, wMax = 0f;
        var widths = new List<float>();
        var tmp = new List<List<RtPlaced>>();
        foreach (var line in lines)
        {
            float asc = 0f, desc = 0f, x = 0f;
            var lp = new List<RtPlaced>();
            foreach (var r in line)
            {
                int sz = Math.Max(1, (int)Math.Round(baseSize * r.Scale));
                var f = RtFont(baseFont, r.Bold, r.Italic);
                asc = Math.Max(asc, f.GetAscent(sz)); desc = Math.Max(desc, f.GetDescent(sz));
                lp.Add(new RtPlaced { Run = r, Size = sz, Font = f, X = x });
                x += f.GetStringSize(r.Text, HorizontalAlignment.Left, -1, sz).X;
            }
            if (line.Count == 0) { var f0 = baseFont ?? ThemeDB.FallbackFont; asc = f0.GetAscent(baseSize); desc = f0.GetDescent(baseSize); }
            for (int k = 0; k < lp.Count; k++) { var q = lp[k]; q.Base = y + asc; lp[k] = q; }
            y += asc + desc;
            widths.Add(x); wMax = Math.Max(wMax, x); tmp.Add(lp);
        }
        for (int li = 0; li < tmp.Count; li++)
            foreach (var q0 in tmp[li]) { var q = q0; q.X += (wMax - widths[li]) * 0.5f; outRuns.Add(q); }
        return new Vector2(wMax, y);
    }

    // ---- 3D: one Label3D per styled run (Label3D draws one size and colour) -----------------------------------------
    // `proto` is the plain label (kept for plain text); runs are laid out with pixel offsets so FixedSize labels stay
    // together at any distance. Returns true when the rich holder is in use.
    bool RtSync3D(Label3D proto, string text)
    {
        var parent = proto.GetParent<Node3D>();
        var holder = parent.GetNodeOrNull<Node3D>(proto.Name + "Rich");
        if (!RtHasMarkup(text))
        {
            if (holder != null) { holder.QueueFree(); parent.RemoveChild(holder); }
            if (proto.Text != text) proto.Text = text;
            return false;
        }
        if (holder != null && (string)holder.GetMeta("rt", "") == text) return true;
        if (holder != null) { holder.QueueFree(); parent.RemoveChild(holder); }
        holder = new Node3D { Name = proto.Name + "Rich", Position = proto.Position };
        holder.SetMeta("rt", text);
        parent.AddChild(holder);
        var placed = new List<RtPlaced>();
        var size = RtLayout(RtParse(text), proto.Font, proto.FontSize, placed);
        int n = 0;
        foreach (var q in placed)
        {
            var l = new Label3D
            {
                Name = "Run" + n++, Text = q.Run.Text, Font = q.Font, FontSize = q.Size,
                OutlineSize = Math.Max(1, (int)Math.Round(proto.OutlineSize * q.Size / (float)Math.Max(1, proto.FontSize))),
                PixelSize = proto.PixelSize, FixedSize = proto.FixedSize, NoDepthTest = proto.NoDepthTest, Billboard = proto.Billboard,
                Modulate = q.Run.Col is Color c ? new Color(c.R, c.G, c.B, c.A * proto.Modulate.A) : proto.Modulate, OutlineModulate = proto.OutlineModulate,
                VisibilityRangeEnd = proto.VisibilityRangeEnd, RenderPriority = proto.RenderPriority, OutlineRenderPriority = proto.OutlineRenderPriority,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                // block centred horizontally, its bottom on the anchor (like the plain label); offset y is up
                Offset = new Vector2(q.X - size.X * 0.5f, size.Y - (q.Base - q.Font.GetAscent(q.Size))),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            holder.AddChild(l);
        }
        return true;
    }

    // ---- 2D: BBCode for a RichTextLabel ---------------------------------------------------------------------------
    static string RtBbcode(string text, int baseSize)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var r in RtParse(text))
        {
            if (r.Break) sb.Append('\n');
            if (r.Text.Length == 0) continue;
            string t = r.Text.Replace("[", "[lb]");
            sb.Append($"[font_size={Math.Max(1, (int)Math.Round(baseSize * r.Scale))}]");
            if (r.Col is Color c) sb.Append($"[color=#{c.ToHtml(true)}]");
            if (r.Bold) sb.Append("[b]");
            if (r.Italic) sb.Append("[i]");
            sb.Append(t);
            if (r.Italic) sb.Append("[/i]");
            if (r.Bold) sb.Append("[/b]");
            if (r.Col != null) sb.Append("[/color]");
            sb.Append("[/font_size]");
        }
        return sb.ToString();
    }

    // Minimap / any CanvasItem: size of a rich string, and drawing it with its top-left at `pos`.
    Vector2 RtMeasure2D(string text, Font font, int fs) => RtLayout(RtParse(text), font, fs, new List<RtPlaced>());
    void RtDraw2D(CanvasItem ci, string text, Font font, int fs, Vector2 pos, Color baseCol, int outline, Color outlineCol)
    {
        var placed = new List<RtPlaced>();
        RtLayout(RtParse(text), font, fs, placed);
        foreach (var q in placed)
        {
            var at = pos + new Vector2(q.X, q.Base);
            var col = q.Run.Col is Color c ? new Color(c.R, c.G, c.B, c.A * baseCol.A) : baseCol;
            if (outline > 0) ci.DrawStringOutline(q.Font, at, q.Run.Text, HorizontalAlignment.Left, -1, q.Size, Math.Max(1, (int)Math.Round(outline * q.Size / (float)fs)), outlineCol);
            ci.DrawString(q.Font, at, q.Run.Text, HorizontalAlignment.Left, -1, q.Size, col);
        }
    }
}

// Render Map / map image: monument_marker names (the game's map shows them with their rich text).
public partial class Main
{
    sealed class RmMarkerSet
    {
        public readonly List<(Vector2 p, List<RtRun> runs)> Items = new();
        public readonly Dictionary<int, RmFont> Fonts = new();
        public int BaseSize;
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RmSnap, RmMarkerSet> RmMarkerSets = new();

    // RmSnapshot hook (main thread): marker positions, parsed names and glyphs for every size used.
    void RmMarkersSnap(RmSnap s, RmOpts o, int px)
    {
        if (!o.Names) return;
        var set = new RmMarkerSet { BaseSize = (int)Math.Clamp(px / 75f, 9f, 96f) };
        var chars = new Dictionary<int, System.Text.StringBuilder>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree() || !IsMonumentMarker(InstPath(ins))) continue;
            var runs = RtParse(MarkerName(ins));
            if (runs.Count == 0) continue;
            var gp = ins.Node.GlobalPosition;
            set.Items.Add((new Vector2(gp.X, -gp.Z), runs));
            foreach (var r in runs)
            {
                int sz = Math.Clamp((int)Math.Round(set.BaseSize * r.Scale), 4, 240);
                if (!chars.TryGetValue(sz, out var sb)) chars[sz] = sb = new System.Text.StringBuilder(" ");
                sb.Append(r.Text);
            }
        }
        if (set.Items.Count == 0) return;
        foreach (var kv in chars) set.Fonts[kv.Key] = RmBuildFont(kv.Key, kv.Value.ToString());
        RmMarkerSets.AddOrUpdate(s, set);
    }

    static float RmRunWidth(RmFont f, string t)
    {
        float w = 0f;
        foreach (char ch in t) w += f.G.TryGetValue(ch, out var g) ? g.Adv : f.G.TryGetValue(' ', out var sp) ? sp.Adv : f.Ascent * 0.3f;
        return w;
    }

    // RmRender hook (worker thread): names centred on the marker, line by line; bold drawn twice 1 px apart (italic is
    // drawn upright in the image).
    static void RmMarkersDraw(RmSnap s, RmOpts o, RmCanvas cv, Func<float, float> ix, Func<float, float> iy)
    {
        if (!o.Names || !RmMarkerSets.TryGetValue(s, out var set)) return;
        var textCol = o.LightOverlay ? o.V(11, 1) : o.V(11, 0); var outCol = o.LightOverlay ? o.V(11, 0) : o.V(11, 1);
        foreach (var (p, runs) in set.Items)
        {
            var lines = new List<List<(RtRun r, RmFont f)>> { new() };
            foreach (var r in runs)
            {
                if (r.Break) lines.Add(new());
                if (r.Text.Length > 0 && set.Fonts.TryGetValue(Math.Clamp((int)Math.Round(set.BaseSize * r.Scale), 4, 240), out var f)) lines[^1].Add((r, f));
            }
            var heights = lines.Select(l => l.Count == 0 ? set.BaseSize : l.Max(q => q.f.Ascent + q.f.Descent)).ToList();
            float y = iy(p.Y) - heights.Sum() * 0.5f;
            for (int li = 0; li < lines.Count; li++)
            {
                var line = lines[li];
                float asc = line.Count == 0 ? 0f : line.Max(q => q.f.Ascent);
                float x = ix(p.X) - line.Sum(q => RmRunWidth(q.f, q.r.Text)) * 0.5f;
                foreach (var (r, f) in line)
                {
                    var col = r.Col is Color c ? new Vector3(c.R, c.G, c.B) : textCol;
                    float a = r.Col is Color c2 ? c2.A : 1f;
                    int ow = Math.Max(1, (int)(f.Ascent / 9f));
                    float top = y + asc - f.Ascent;
                    cv.Text(f, r.Text, x, top, false, col, a, outCol, 0.85f * a, ow);
                    if (r.Bold) cv.Text(f, r.Text, x + 1f, top, false, col, a, outCol, 0f, 0);
                    x += RmRunWidth(f, r.Text);
                }
                y += heights[li];
            }
        }
    }
}

public partial class Main
{
    // 2D monument label button with a rich marker name: a RichTextLabel child draws "prefix + name + suffix"; the button
    // keeps its own (empty) text and is sized to the content. raw == null restores the plain button.
    void RtButton(Button b, string prefix, string raw, string suffix, int fs)
    {
        var rl = b.GetNodeOrNull<RichTextLabel>("Rich");
        if (raw == null)
        {
            if (rl != null && rl.Visible) { rl.Visible = false; b.CustomMinimumSize = Vector2.Zero; }
            return;
        }
        if (rl == null)
        {
            rl = new RichTextLabel { Name = "Rich", BbcodeEnabled = true, ScrollActive = false, AutowrapMode = TextServer.AutowrapMode.Off, MouseFilter = Control.MouseFilterEnum.Ignore, ClipContents = false };
            rl.AddThemeConstantOverride("outline_size", 3);
            rl.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.8f));
            rl.AddThemeColorOverride("default_color", new Color(0.55f, 0.8f, 1f));
            b.AddChild(rl);
        }
        string key = prefix + "\u0001" + raw + "\u0001" + suffix;
        if (rl.Visible && (string)rl.GetMeta("rt", "") == key) return;
        rl.SetMeta("rt", key);
        var runs = new List<RtRun> { new RtRun { Text = prefix } };
        runs.AddRange(RtParse(raw));
        runs.Add(new RtRun { Text = suffix });
        var size = RtLayout(runs, null, fs, new List<RtPlaced>());
        string Plain(string t) => $"[font_size={fs}]{t.Replace("[", "[lb]")}[/font_size]";
        bool multi = runs.Any(r => r.Break);
        rl.Text = (multi ? "[center]" : "") + Plain(prefix) + RtBbcode(raw, fs) + Plain(suffix) + (multi ? "[/center]" : "");
        if (b.Text.Length > 0) b.Text = "";
        b.CustomMinimumSize = size + new Vector2(14, 4);
        rl.Position = new Vector2(7, 2);
        rl.Size = size + new Vector2(4, 2);
        rl.Visible = true;
    }
}

public partial class Main
{
}
