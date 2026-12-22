using Godot;
using AssetStudio;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Particle materials of Rust's screen-distortion shaders (heat shimmer above engines, exhausts, fires, lava): they bend the
// picture behind them (grab pass + _BumpMap) and add no colour. The editor drew their soft round sprite with a white tint
// (tint16 dropped the undeclared leftover _Color (0,0,0,0) that had hidden them) — an opaque black square with a white
// blob over the boat engine smoke and the lava cubes. They are skipped like Rust's distance-only flares.
public partial class Main
{
    static readonly string[] DistortProps = { "_RefractionColor", "_BumpAmt", "_DistortionStrength", "_Distortion", "_RefractionStrength", "_HeatHaze" };
    static readonly string[] DistortNames = { "shimmer", "distort", "refract", "heathaze", "heat_haze" };

    static bool DistortionParticlesFxOn = true;   // DebugVis "fxfix" 0/1: before/after comparison

    static bool FxIsDistortion(ASMMat um)
    {
        if (um == null || !DistortionParticlesFxOn) return false;
        string n = um.m_Name ?? "";
        if (DistortNames.Any(k => n.Contains(k, System.StringComparison.OrdinalIgnoreCase))) return true;
        var si = MatShaderInfo(um);
        return si != null && DistortProps.Any(si.Declares);
    }

    // Two more sprite kinds that drew as squares (DebugVis "fxscan" over every prefab):
    //  • sprites on a black background whose alpha is opaque everywhere (BC7 flares, sparks, embers, candle / torch flames,
    //    fuse-box sparks, Jacob's ladder arcs, ore glow): the material keeps no blend floats, so the alpha-blend default
    //    drew the black around them — Rust's additive particle shaders add them (black = nothing).
    //  • mesh particles with an albedo texture (falling scrap / boulders / shards, "_bc" = base colour): a DXT1 albedo has
    //    no alpha, which made the sprite rule above draw them additively (glowing rocks); they are solid objects.
    readonly Dictionary<(SerializedFile, long), (float a, float rgb)> _fxBorder = new();

    string FxBlendFix(string blend, FxSpec s, ASMMat um, bool noAlpha)
    {
        var t2 = MatTex2D(um, "_MainTex") ?? MatTex2D(um, "_BaseMap") ?? MatTex2D(um, "_BaseColorMap");
        if (t2 == null || !DistortionParticlesFxOn) return blend;
        bool meshAlbedo = s.Align == 6 && (t2.m_Name ?? "").EndsWith("_bc", System.StringComparison.OrdinalIgnoreCase);
        if (meshAlbedo) return blend == "blend_add" && noAlpha ? "blend_mix" : blend;
        if (blend is not ("blend_mix" or "blend_premul_alpha")) return blend;
        var key = (t2.assetsFile, t2.m_PathID);
        if (!_fxBorder.TryGetValue(key, out var b)) _fxBorder[key] = b = DistortionParticlesBorder(t2);
        return b.a > 0.9f && b.rgb >= 0f && b.rgb < 0.35f ? "blend_add" : blend;
    }

    // Modding "tiled" cubes (Unity's default cube + _BASEMAPS): Rust maps their textures in world space, _BaseScale repeats
    // per metre (plaster 0.3, wood panels 0.24, lava_01 0.1, lava_02 0.01 = one 4096 px lava tile per 100 m), so a scaled
    // cube keeps its texel density. Drawn with the cube's 0–1 UVs the whole texture was squeezed onto every face.
    static bool DistortionParticlesBaseMapsOn = true;
    static void ApplyBaseMaps(StandardMaterial3D m, ASMMat um)
    {
        if (!DistortionParticlesBaseMapsOn || um.m_ValidKeywords == null || !um.m_ValidKeywords.Any(k => k.Equals("_BASEMAPS", System.StringComparison.OrdinalIgnoreCase))) return;
        if (!MatColor(um, "_BaseScale", out var bs) || bs.R <= 0f || bs.G <= 0f || bs.B <= 0f) return;
        m.Uv1Triplanar = true;
        m.Uv1WorldTriplanar = true;
        m.Uv1TriplanarSharpness = 8f;
        m.Uv1Scale = new Vector3(bs.R, bs.G, bs.B);
        m.Uv1Offset = Vector3.Zero;
    }

    static string DistortionParticlesMat(ASMMat um)
    {
        if (um == null) return "null";
        var sb = new System.Text.StringBuilder();
        var si = MatShaderInfo(um);
        sb.Append($"{um.m_Name} shader={si?.Name ?? "?"} q={um.m_CustomRenderQueue} kw=[{string.Join(",", um.m_ValidKeywords ?? System.Array.Empty<string>())}]");
        var te = um.m_SavedProperties?.m_TexEnvs;
        if (te != null)
            foreach (var kv in te)
                if (kv.Value.m_Texture.m_PathID != 0 && kv.Value.m_Texture.TryGet(out AssetStudio.Texture t))
                    sb.Append($" {kv.Key}={t.m_Name}" + (t is AssetStudio.Texture2D t2 ? $"({t2.m_TextureFormat} {t2.m_Width}x{t2.m_Height})" : "") + (kv.Value.m_Scale.X != 1 || kv.Value.m_Offset.X != 0 ? $"st={kv.Value.m_Scale.X},{kv.Value.m_Scale.Y},{kv.Value.m_Offset.X},{kv.Value.m_Offset.Y}" : ""));
        var cs = um.m_SavedProperties?.m_Colors;
        if (cs != null) foreach (var kv in cs) sb.Append($" {kv.Key}{(si != null && !si.Declares(kv.Key) ? "*" : "")}=({kv.Value.R:0.##},{kv.Value.G:0.##},{kv.Value.B:0.##},{kv.Value.A:0.##})");
        var fs = um.m_SavedProperties?.m_Floats;
        if (fs != null) foreach (var kv in fs) if (kv.Key is "_SrcBlend" or "_DstBlend" or "_ZWrite" or "_Mode" or "_ColorMultiplier" or "_InvFade" or "_Cutoff" or "_EmissionScale" or "_EmissionStrength" || kv.Key.Contains("Blend") || kv.Key.Contains("Emis")) sb.Append($" {kv.Key}{(si != null && !si.Declares(kv.Key) ? "*" : "")}={kv.Value:0.###}");
        return sb.ToString();
    }

    // GameObject tree of a prefab including inactive objects / disabled renderers (marked), optional name filter
    string DistortionParticlesTree(string path, string filter, int maxDepth)
    {
        var go = ResolveDataGo(path);
        if (go == null) return "unresolved " + path;
        var sb = new System.Text.StringBuilder();
        void Dump(GameObject g, int d, bool parentOff)
        {
            if (g == null || d > maxDepth || sb.Length > 120000) return;
            g.EnsureLinks();
            bool off = parentOff || !g.m_IsActive;
            bool show = string.IsNullOrEmpty(filter) || (g.m_Name ?? "").Contains(filter, System.StringComparison.OrdinalIgnoreCase);
            if (show)
            {
                sb.Append(' ', d * 2).Append(g.m_Name).Append(g.m_IsActive ? "" : " [INACTIVE]").Append(" L").Append(g.m_Layer);
                var lp = g.m_Transform?.m_LocalPosition;
                if (lp != null) sb.Append($" p=({lp.Value.X:0.##},{lp.Value.Y:0.##},{lp.Value.Z:0.##})");
                foreach (var cp in g.m_Components)
                {
                    if (!cp.TryGet(out var c)) continue;
                    if (c is MonoBehaviour mb) sb.Append(" MB:").Append(mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : "?").Append(mb.m_Enabled == 0 ? "(off)" : "");
                    else if (c is not AssetStudio.Transform) sb.Append(' ').Append(c.type);
                }
                Renderer mr = g.m_MeshRenderer ?? (Renderer)g.m_SkinnedMeshRenderer;
                var mref = g.m_MeshFilter?.m_Mesh ?? g.m_SkinnedMeshRenderer?.m_Mesh;
                if (mref != null) sb.Append(mref.TryGet(out var m) ? $" mesh={m.m_Name}" : " mesh=?");
                if (mr != null && !mr.m_Enabled) sb.Append(" [RENDERER OFF]");
                if (mr?.m_Materials != null) sb.Append(" mats=[").Append(string.Join(",", mr.m_Materials.Select(p => p.TryGet(out var mt) ? mt.m_Name : "?"))).Append(']');
                sb.Append('\n');
            }
            if (g.m_Transform != null)
                foreach (var cr in g.m_Transform.m_Children)
                    if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Dump(cg, d + 1, off);
        }
        Dump(go, 0, false);
        return sb.ToString();
    }

    // particle systems of a prefab: blend used, material dump
    string DistortionParticlesFx(string path)
    {
        var go = ResolveDataGo(path);
        if (go == null) return "unresolved " + path;
        var sb = new System.Text.StringBuilder();
        var seen = new HashSet<long>();
        void Walk(GameObject g, int depth)
        {
            g.EnsureLinks();
            if (g.m_Transform == null || !seen.Add(g.m_Transform.m_PathID)) return;
            AssetStudio.Object ps = null, psr = null;
            foreach (var cp in g.m_Components)
                if (cp.TryGet<AssetStudio.Object>(out var c)) { if (c.type == ClassIDType.ParticleSystem) ps = c; else if (c.type == ClassIDType.ParticleSystemRenderer) psr = c; }
            if (ps != null && psr != null)
            {
                var sp = FxSpecFor(new FxMarker { Ps = ps, Psr = psr });
                ASMMat mat = null;
                if (!string.IsNullOrEmpty(sp.MatName) && bundles.FindByName(ClassIDType.Material, new HashSet<string> { sp.MatName }).TryGetValue(sp.MatName, out var e)) mat = bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) as ASMMat;
                sb.Append($"{g.m_Name}{(g.m_IsActive ? "" : "[INACTIVE]")} ok={sp.Ok} why={sp.Why} blend={sp.BlendUsed} texFallback={sp.TexFallback} align={sp.Align} | {DistortionParticlesMat(mat)}\n");
            }
            foreach (var ch in g.m_Transform.m_Children)
                if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, depth + 1);
        }
        Walk(go, 0);
        return sb.ToString();
    }

    string DistortionParticlesMats(string path)
    {
        var go = ResolveDataGo(path);
        if (go == null) return "unresolved " + path;
        var sb = new System.Text.StringBuilder(); var seen = new HashSet<string>();
        void Walk(GameObject g)
        {
            g.EnsureLinks();
            Renderer mr = g.m_MeshRenderer ?? (Renderer)g.m_SkinnedMeshRenderer;
            if (mr?.m_Materials != null) foreach (var p in mr.m_Materials) if (p.TryGet(out var mt) && mt != null && seen.Add(mt.m_Name)) sb.Append(g.m_Name).Append(": ").Append(DistortionParticlesMat(mt)).Append('\n');
            if (g.m_Transform != null)
                foreach (var ch in g.m_Transform.m_Children)
                    if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg);
        }
        Walk(go);
        return sb.ToString();
    }

    // border of a sprite (small mip): mean alpha and mean max(rgb) of the outer ring — an opaque or bright border draws a square
    (float a, float rgb) DistortionParticlesBorder(AssetStudio.Texture2D t2)
    {
        try
        {
            byte[] data = t2.image_data?.GetData();
            int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = System.Math.Max(1, t2.m_MipCount);
            if (data == null) return (-1, -1);
            Image img = new Image();
            if (DdsBuilder.Classify(fmt) == DdsBuilder.Kind.Compressed)
            {
                DdsBuilder.SkipMipsTo(64, fmt, ref w, ref h, ref mips, ref data);
                var dds = DdsBuilder.BuildCompressed(w, h, 1, fmt, data);
                if (dds == null || DdsLoad(img, dds) != Error.Ok) return (-1, -1);
            }
            else
            {
                var gt = GetGodotTexture(new PPtr<AssetStudio.Texture>(0, t2.m_PathID, t2.assetsFile), out _);
                if (gt == null) return (-1, -1);
                img = gt.GetImage(); if (img == null) return (-1, -1);
                w = img.GetWidth(); h = img.GetHeight();
            }
            if (img.IsCompressed()) img.Decompress();
            if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
            w = img.GetWidth(); h = img.GetHeight();
            double a = 0, c = 0; int n = 0;
            for (int x = 0; x < w; x++) foreach (int y in new[] { 0, h - 1 }) { var p = img.GetPixel(x, y); a += p.A; c += System.Math.Max(p.R, System.Math.Max(p.G, p.B)); n++; }
            for (int y = 1; y < h - 1; y++) foreach (int x in new[] { 0, w - 1 }) { var p = img.GetPixel(x, y); a += p.A; c += System.Math.Max(p.R, System.Math.Max(p.G, p.B)); n++; }
            return n == 0 ? (-1, -1) : ((float)(a / n), (float)(c / n));
        }
        catch { return (-1, -1); }
    }

    // every particle material used by the pool prefabs whose path contains filter: blend, distortion, tint before/after
    // tint16, sprite border → "square risk" (opaque/bright border with a visible tint)
    string DistortionParticlesFxScan(string filter, int maxPrefabs)
    {
        var mats = new Dictionary<string, (string line, bool risk)>();
        int prefabs = 0, systems = 0, distort = 0;
        foreach (var p in pool.Paths.Where(x => x.EndsWith(".prefab") && x.Contains(filter, System.StringComparison.OrdinalIgnoreCase)).Take(maxPrefabs))
        {
            var go = ResolveDataGo(p);
            if (go == null) continue;
            prefabs++;
            var seen = new HashSet<long>();
            void Walk(GameObject g, int depth)
            {
                g.EnsureLinks();
                if (g.m_Transform == null || !seen.Add(g.m_Transform.m_PathID) || seen.Count > 5000) return;
                if (depth > 0 && (!g.m_IsActive || IsDamageStateGo(g))) return;
                AssetStudio.Object ps = null, psr = null;
                foreach (var cp in g.m_Components)
                    if (cp.TryGet<AssetStudio.Object>(out var c)) { if (c.type == ClassIDType.ParticleSystem) ps = c; else if (c.type == ClassIDType.ParticleSystemRenderer) psr = c; }
                if (ps != null && psr != null)
                {
                    systems++;
                    var sp = FxSpecFor(new FxMarker { Ps = ps, Psr = psr });
                    if (sp.Why == "distortion") distort++;
                    string key = sp.MatName ?? "";
                    if (key.Length > 0 && !mats.ContainsKey(key))
                    {
                        ASMMat um = null;
                        if (bundles.FindByName(ClassIDType.Material, new HashSet<string> { key }).TryGetValue(key, out var e)) um = bundles.Manager.LoadObjectByPathID(e.sf, e.pathID) as ASMMat;
                        if (um != null)
                        {
                            MatColor(um, "_Color", out var rc); bool hasRt = MatColor(um, "_TintColor", out var rt);
                            MatColorUsed(um, "_Color", out var nc); bool hasNt = MatColorUsed(um, "_TintColor", out var nt);
                            Color Eff(Color b, bool ht, Color t) { float tk = ht && System.Math.Max(t.R, System.Math.Max(t.G, t.B)) <= 0.51f ? 2f : 1f, ta = ht && t.A <= 0.51f ? 2f : 1f; var tc = ht ? new Color(t.R * tk, t.G * tk, t.B * tk, t.A * ta) : Colors.White; return new Color(b.R * tc.R, b.G * tc.G, b.B * tc.B, b.A * tc.A); }
                            var oldT = Eff(rc, hasRt, rt); var newT = Eff(nc, hasNt, nt);
                            var tex = MatTex2D(um, "_MainTex") ?? MatTex2D(um, "_BaseMap") ?? MatTex2D(um, "_EmissionMap");
                            var (ba, brgb) = tex != null ? DistortionParticlesBorder(tex) : (-1f, -1f);
                            bool changed = ColDiff(oldT, newT) > 0.02f || System.Math.Abs(oldT.A - newT.A) > 0.02f;
                            bool vis = sp.Ok && newT.A > 0.05f;
                            bool risk = vis && sp.Align != 6 && (sp.BlendUsed is "blend_mix" or "blend_premul_alpha" ? ba > 0.35f : sp.BlendUsed == "blend_add" ? brgb > 0.25f && ba > 0.35f : false);
                            mats[key] = ($"{(risk ? "RISK " : "     ")}{(changed ? "T16 " : "    ")}{key} ok={sp.Ok}/{sp.Why} blend={sp.BlendUsed} tex={tex?.m_Name}({tex?.m_TextureFormat}) border a={ba:0.00} rgb={brgb:0.00} tint old={C3(oldT)}a{oldT.A:0.00} new={C3(newT)}a{newT.A:0.00} in={System.IO.Path.GetFileNameWithoutExtension(p)}/{g.m_Name}", risk);
                        }
                    }
                }
                foreach (var ch in g.m_Transform.m_Children)
                    if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, depth + 1);
            }
            Walk(go, 0);
        }
        var risky = mats.Values.Count(v => v.risk);
        return $"[fxscan] prefabs={prefabs} systems={systems} materials={mats.Count} distortionSkipped={distort} squareRisk={risky}\n" + string.Join("\n", mats.Values.OrderByDescending(v => v.risk).ThenBy(v => v.line).Select(v => v.line));
    }

    FxSpec DistortionParticlesSpec(string path, string goName)
    {
        var go = ResolveDataGo(path);
        if (go == null) return null;
        var seen = new HashSet<long>(); FxSpec found = null;
        void Walk(GameObject g)
        {
            if (found != null) return;
            g.EnsureLinks();
            if (g.m_Transform == null || !seen.Add(g.m_Transform.m_PathID)) return;
            if (g.m_Name == goName)
            {
                AssetStudio.Object ps = null, psr = null;
                foreach (var cp in g.m_Components)
                    if (cp.TryGet<AssetStudio.Object>(out var c)) { if (c.type == ClassIDType.ParticleSystem) ps = c; else if (c.type == ClassIDType.ParticleSystemRenderer) psr = c; }
                if (ps != null && psr != null) { found = FxSpecFor(new FxMarker { Ps = ps, Psr = psr }); return; }
            }
            foreach (var ch in g.m_Transform.m_Children)
                if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg);
        }
        Walk(go);
        return found;
    }

    // particle / material checks: (prefab, particle GameObject, expected: "skip" | blend name)
    string DistortionParticlesFxCheck()
    {
        var fails = new List<string>(); var info = new List<string>();
        var want = new (string path, string go, string exp)[]
        {
            ("assets/prefabs/deployable/boatbuilding/smallengine/smallengine.deployed.prefab", "Shimmer", "skip"),
            ("assets/prefabs/deployable/boatbuilding/smallengine/smallengine.deployed.prefab", "Exhaust", "blend_mix"),
            ("assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_lava_02_w_fx_dmg.prefab", "Shimmer", "skip"),
            ("assets/content/nature/crystals/crystal_sparkle.prefab", "assets/content/nature/crystals/crystal_sparkle.prefab", "blend_add"),
            ("assets/content/nature/ores/highyield_fx.prefab", "assets/content/nature/ores/highyield_fx.prefab", "blend_add"),
            ("assets/bundled/prefabs/autospawn/monument/medium/junkyard_1.prefab", "Particle System", "blend_mix"),
            ("assets/bundled/prefabs/static/hobobarrel_static.prefab", "Flame Lick", "blend_add"),
            ("assets/bundled/prefabs/static/campfire_on.static.prefab", "Smoke", "blend_mix"),
        };
        foreach (var (path, go, exp) in want)
        {
            var sp = DistortionParticlesSpec(path, go);
            string got = sp == null ? "missing" : !sp.Ok ? (sp.Why == "distortion" ? "skip" : "notok:" + sp.Why) : sp.BlendUsed;
            if (got != exp) fails.Add($"{System.IO.Path.GetFileNameWithoutExtension(path)}/{go}={got}≠{exp}");
            else info.Add($"{System.IO.Path.GetFileNameWithoutExtension(path)}/{go}={got}");
        }
        // tiled cube: world-space triplanar at _BaseScale, emission kept
        var lavaGo = ResolveDataGo("assets/bundled/prefabs/modding/cubes/tiled/cube_tiled_lava_02_w_fx_dmg.prefab");
        lavaGo?.EnsureLinks();
        var mr = lavaGo?.m_MeshRenderer;
        if (mr?.m_Materials != null && mr.m_Materials.Length > 0 && mr.m_Materials[0].TryGet(out ASMMat lm) && lm != null)
        {
            var gm = GetMaterial(mr.m_Materials[0]) as StandardMaterial3D;
            if (gm == null || !gm.Uv1Triplanar || !gm.Uv1WorldTriplanar || System.Math.Abs(gm.Uv1Scale.X - 0.01f) > 1e-4f || !gm.EmissionEnabled || gm.EmissionTexture == null)
                fails.Add($"lava material triplanar={gm?.Uv1Triplanar} world={gm?.Uv1WorldTriplanar} scale={gm?.Uv1Scale} emission={gm?.EmissionEnabled}/{gm?.EmissionTexture != null}");
            else info.Add($"lava uv1 world triplanar ×{gm.Uv1Scale.X} emission {gm.Emission} ×{gm.EmissionEnergyMultiplier:0.00}");
        }
        else fails.Add("lava material missing");
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ") + string.Join(", ", info);
    }

    // moved monument origins on the open map: detection, fix (one undo step), re-check, undo; wantN = expected count (-1 = any)
    string DistortionParticlesMoved(int wantN, bool keepFixed)
    {
        var fails = new List<string>(); var info = new List<string>();
        if (_genValues.Count == 0) LoadGenSettings();
        var list = FindMovedOrigins();
        info.Add($"found {list.Count}: " + string.Join(", ", list.Select(m => $"{System.IO.Path.GetFileNameWithoutExtension(InstPath(m.ins))} ground {m.ground:F2} shift {m.shift:F0}")));
        if (wantN >= 0 && list.Count != wantN) fails.Add($"count {list.Count}≠{wantN}");
        // every re-pivoted monument on the map: ground above origin (old maps ≈ new − shift, new maps ≈ new)
        foreach (var ins in instances.Where(i => InstAlive(i) && InstPath(i) != null && RepivotedMonuments.ContainsKey(InstPath(i))))
            info.Add($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(ins))} y={ins.Node.GlobalPosition.Y:F2} groundAbove={MoGroundAboveOrigin(ins):F2}");
        // Double Check lists them as their own kind
        var dc = DcCheckPrefabs().Where(d => d.Kind == "moved origin").ToList();
        if (dc.Count != list.Count) fails.Add($"doublecheck {dc.Count}≠{list.Count}");
        if (list.Count > 0)
        {
            int undo0 = _undoTop;
            var y0 = list.Select(m => m.ins.Node.GlobalPosition.Y).ToList();
            int fixedN = FixMovedOrigins(list);
            if (fixedN != list.Count || _undoTop != undo0 + 1) fails.Add($"fixed {fixedN} undo {_undoTop - undo0}");
            for (int k = 0; k < list.Count; k++)
            {
                var m = list[k]; float dy = y0[k] - m.ins.Node.GlobalPosition.Y;
                float g = MoGroundAboveOrigin(m.ins);
                var rp = RepivotedMonuments[InstPath(m.ins)];
                if (System.Math.Abs(dy - m.shift) > 0.01f) fails.Add($"moved {dy:F2}≠{m.shift}");
                if (System.Math.Abs(g - rp.NewGround) > 3f) fails.Add($"{System.IO.Path.GetFileNameWithoutExtension(InstPath(m.ins))} ground after {g:F2} vs new-map {rp.NewGround}");
                info.Add($"after fix ground {g:F2} (new maps {rp.NewGround})");
            }
            if (FindMovedOrigins().Count != 0) fails.Add("still found after fix");
            if (!keepFixed)
            {
                Undo();
                for (int k = 0; k < list.Count; k++) if (System.Math.Abs(list[k].ins.Node.GlobalPosition.Y - y0[k]) > 0.01f) fails.Add("undo");
                if (FindMovedOrigins().Count != list.Count) fails.Add("undo recheck");
            }
        }
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ") + string.Join(" | ", info);
    }

    // snap buttons on the open map: land prop raised 6 m → Snap to ground; prop over the sea → water / sea bed buttons
    // (through the Inspector buttons), undo; multi-selection
    string DistortionParticlesSnap()
    {
        var fails = new List<string>(); var info = new List<string>();
        const string prop = "assets/bundled/prefabs/static/hobobarrel_static.prefab";
        var go = ResolveDataGo(prop);
        if (go == null) return "FAIL no prop";
        float half = _heightSize * 0.5f - 20f;
        Vector3? land = null, sea = null;
        for (float x = -half; x <= half && (land == null || sea == null); x += 10f)
            for (float z = -half; z <= half && (land == null || sea == null); z += 10f)
            {
                float t = HeightAt(x, z);
                if (land == null && t > 3f && System.Math.Abs(HeightAt(x + 2, z) - t) < 0.3f) land = new Vector3(x, t, z);
                if (sea == null && t < -4f) sea = new Vector3(x, t, z);
            }
        if (land == null) return "FAIL no flat land";
        Inst Place(Vector3 p)
        {
            var node = PlacePrefab(go, prop, p, 0f); world.AddChild(node);
            var ins = new Inst { Node = node, Id = pathToId.TryGetValue(prop, out var pid) ? pid : 0u, MapIndex = -1, IsNew = true, NewPath = prop, Modified = true };
            instances.Add(ins); _newPlacements.Add(prop);
            return ins;
        }
        var placed = new List<Inst>();
        int undo0 = _undoTop;
        try
        {
            var a = Place(land.Value + new Vector3(0, 6f, 0)); placed.Add(a);
            InstanceBottomY(a, out float b0);
            Select(a); _selection.Clear(); _selection.Add(a);
            SnapRowTick(a); _snapKey = null; SnapRowTick(a);
            if (_snapRow == null || !_snapRow.Visible || _snapGroundBtn.Text != "Snap to ground" || _snapWaterBtn.Visible) fails.Add($"land row visible={_snapRow?.Visible} text='{_snapGroundBtn?.Text}' water={_snapWaterBtn?.Visible}");
            _snapGroundBtn.EmitSignal(BaseButton.SignalName.Pressed);
            float b1 = a.Node.GlobalPosition.Y;   // the origin is the snap anchor
            float t1 = SampleTerrain(a.Node.GlobalPosition.X, a.Node.GlobalPosition.Z);
            if (System.Math.Abs(b1 - t1) > 0.05f) fails.Add($"ground: origin {b1:F2} terrain {t1:F2}");
            info.Add($"land: bottom {b0:F2}, origin → {b1:F2} (terrain {t1:F2})");
            if (_undoTop != undo0 + 1) fails.Add("ground undo step");
            Undo();
            InstanceBottomY(a, out float b2);
            if (System.Math.Abs(b2 - b0) > 0.01f) fails.Add("ground undo");
            // rocks / monuments: origin on the terrain, not lifted by the lowest mesh point or sunk by the anchor fit
            foreach (var mp in new[] { "assets/bundled/prefabs/autospawn/decor/hill_cliffs_small/rock_formation_small_a.prefab", "assets/bundled/prefabs/autospawn/monument/large/launch_site_1.prefab", "assets/bundled/prefabs/autospawn/monument/small/sphere_tank.prefab" })
            {
                var mg = ResolveDataGo(mp);
                if (mg == null) { info.Add($"{System.IO.Path.GetFileNameWithoutExtension(mp)}: not found"); continue; }
                var node = PlacePrefab(mg, mp, land.Value + new Vector3(0, 3f, 0), 0f); world.AddChild(node);
                var mi = new Inst { Node = node, Id = pathToId.TryGetValue(mp, out var mid) ? mid : 0u, MapIndex = -1, IsNew = true, NewPath = mp, Modified = true };
                instances.Add(mi); placed.Add(mi);
                Select(mi); _selection.Clear(); _selection.Add(mi);
                SnapSelection(0);
                float my = mi.Node.GlobalPosition.Y, mt = SampleTerrain(mi.Node.GlobalPosition.X, mi.Node.GlobalPosition.Z);
                if (System.Math.Abs(my - mt) > 0.05f) fails.Add($"{System.IO.Path.GetFileNameWithoutExtension(mp)}: origin {my:F2} terrain {mt:F2}");
                info.Add($"{System.IO.Path.GetFileNameWithoutExtension(mp)}: origin {my:F2} terrain {mt:F2}");
                Undo();
            }
            if (sea != null)
            {
                var w = Place(sea.Value + new Vector3(0, 9f, 0)); placed.Add(w);
                Select(w); _selection.Clear(); _selection.Add(w);
                _snapKey = null; SnapRowTick(w);
                if (_snapGroundBtn.Text != "Snap to sea bed" || !_snapWaterBtn.Visible) fails.Add($"sea row text='{_snapGroundBtn.Text}' water={_snapWaterBtn.Visible}");
                float surf = WaterSurfaceAt(w.Node.GlobalPosition.X, w.Node.GlobalPosition.Z, out bool over);
                if (!over || System.Math.Abs(surf) > 0.01f) fails.Add($"sea surface {surf:F2} over={over}");
                int u1 = _undoTop;
                _snapWaterBtn.EmitSignal(BaseButton.SignalName.Pressed);
                float yW = w.Node.GlobalPosition.Y;
                if (System.Math.Abs(yW - surf) > 0.01f) fails.Add($"water: y {yW:F2} surface {surf:F2}");
                _snapGroundBtn.EmitSignal(BaseButton.SignalName.Pressed);
                float bw = w.Node.GlobalPosition.Y;
                float tw = SampleTerrain(w.Node.GlobalPosition.X, w.Node.GlobalPosition.Z);
                if (System.Math.Abs(bw - tw) > 0.05f) fails.Add($"sea bed: origin {bw:F2} terrain {tw:F2}");
                if (_undoTop != u1 + 2) fails.Add($"sea undo steps {_undoTop - u1}");
                info.Add($"sea at ({sea.Value.X:F0},{-sea.Value.Z:F0}) depth {sea.Value.Y:F1}: water y {yW:F2}, sea bed origin {bw:F2} (terrain {tw:F2})");
                Undo(); Undo();
                // multi: both raised, one press snaps both to the ground; water press moves only the one over water
                var a2 = a.Node.GlobalTransform; a2.Origin += new Vector3(0, 4f, 0); a.Node.GlobalTransform = a2;
                _selection.Clear(); _selection.Add(a); _selection.Add(w); Select(a); _selection.Add(w);
                _snapKey = null; SnapRowTick(a);
                if (!_snapWaterBtn.Visible) fails.Add("multi: water button hidden (one is over water)");
                int u2 = _undoTop;
                var ya = a.Node.GlobalPosition.Y;
                SnapSelection(1);
                if (System.Math.Abs(a.Node.GlobalPosition.Y - ya) > 0.001f) fails.Add("multi water moved the land prop");
                SnapSelection(0);
                float ba = a.Node.GlobalPosition.Y, bw2 = w.Node.GlobalPosition.Y;
                float ta = SampleTerrain(a.Node.GlobalPosition.X, a.Node.GlobalPosition.Z), tw2 = SampleTerrain(w.Node.GlobalPosition.X, w.Node.GlobalPosition.Z);
                if (System.Math.Abs(ba - ta) > 0.05f || System.Math.Abs(bw2 - tw2) > 0.05f) fails.Add($"multi ground a {ba:F2}/{ta:F2} w {bw2:F2}/{tw2:F2} sel={_selection.Count} active={ActiveSelection().Count}");
                if (_undoTop != u2 + 2) fails.Add($"multi undo steps {_undoTop - u2}");
                Undo(); Undo();
            }
            else info.Add("no sea on this map");
        }
        catch (System.Exception e) { fails.Add("EXC " + e.Message); }
        finally
        {
            while (_undoTop > undo0) Undo();
            Select(null); _selection.Clear();
            foreach (var p in placed) { instances.Remove(p); _newPlacements.Remove(prop); p.Node.GetParent()?.RemoveChild(p.Node); p.Node.QueueFree(); }
        }
        return (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ") + string.Join(" | ", info);
    }

}
