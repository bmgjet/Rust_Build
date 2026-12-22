using Godot;
using AssetStudio;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using Node = Godot.Node;

namespace RustBuild;

// Powerline wires between poles, as the game builds them (TerrainPath.AddWire / CreateWires, PowerLineWire.Create,
// PowerLineWireSpan.Init — server decompile):
//   • every spawned prefab with a PowerlineNode component registers under its root name (= prefab path), in spawn order
//     (= map prefab order);
//   • consecutive poles form one wire run until the wire prefab or the PowerLineWireConnectionHelper connection count
//     changes or the gap exceeds PowerlineNode.MaxDistance (50 m); runs with < 3 poles get no wire;
//   • each span draws one wire per connection j from start.TransformPoint(start.connections[j].outOffset) to
//     end.TransformPoint(end.connections[j].inOffset), skipped when either side marks it hidden;
//   • the wire itself is wire_prefab stretched along the span (scale z = length; its cable shader thins/bends it);
//     drawn here as a thin tube with a small sag and the prefab's cable material. Rebuilt (debounced) after any undoable edit, load or co-op change.
public partial class Main
{
    sealed class WireConn { public Vector3 In, Out; public bool Hidden; }
    sealed class WireDef { public string WirePrefab; public float MaxDist = 50f; public GTransform Local = GTransform.Identity; public readonly List<WireConn> Conn = new(); }
    readonly Dictionary<string, WireDef> _wireDefs = new(System.StringComparer.OrdinalIgnoreCase);
    bool _wiresOn = true; Node3D _wiresRoot; int _wiresHash; string _wiresSig; ulong _wiresDueMs; int _wiresSpans, _wiresRuns, _wiresPoles;
    StandardMaterial3D _wireMat;

    WireDef WireDefFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_wireDefs.TryGetValue(path, out var d)) return d;
        d = null;
        try
        {
            var go = ResolveDataGo(path);
            if (go != null)
            {
                go.EnsureLinks();
                long rootId = go.m_Transform?.m_PathID ?? 0;
                WireDef found = null; int budget = 600;
                void Walk(GameObject g, int depth)
                {
                    if (g == null || found != null || depth > 24 || budget-- <= 0) return;
                    g.EnsureLinks();
                    System.Collections.IDictionary node = null, helper = null;
                    foreach (var cp in g.m_Components)
                    {
                        if (!cp.TryGet(out var comp) || comp is not MonoBehaviour mb || !mb.m_Script.TryGet(out var ms)) continue;
                        if (ms.m_ClassName != "PowerlineNode" && ms.m_ClassName != "PowerLineWireConnectionHelper") continue;
                        System.Collections.IDictionary f;
                        try { f = mb.ToType() as System.Collections.IDictionary; } catch { continue; }
                        if (ms.m_ClassName == "PowerlineNode") node = f; else helper = f;
                    }
                    if (node != null)
                    {
                        found = new WireDef { WirePrefab = node.Contains("WirePrefab") ? RefPath(node["WirePrefab"]) : null, Local = ChainToRoot(g.m_Transform, rootId) };
                        try { if (node.Contains("MaxDistance")) found.MaxDist = System.Convert.ToSingle(node["MaxDistance"]); } catch { }
                        if (helper != null && helper.Contains("connections") && helper["connections"] is System.Collections.IList cl)
                            foreach (var o in cl)
                                if (o is System.Collections.IDictionary c)
                                {
                                    var i = GetVec3(c, "inOffset", Vector3.Zero); var u = GetVec3(c, "outOffset", Vector3.Zero);
                                    bool hid = false; try { hid = c.Contains("hidden") && System.Convert.ToInt32(c["hidden"]) != 0; } catch { }
                                    found.Conn.Add(new WireConn { In = new Vector3(i.X, i.Y, -i.Z), Out = new Vector3(u.X, u.Y, -u.Z), Hidden = hid });
                                }
                        if (helper == null) found = null;   // CreateWires skips nodes without a connection helper
                        return;
                    }
                    var ut = g.m_Transform;
                    if (ut != null)
                        foreach (var cr in ut.m_Children)
                            if (cr.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cgo)) Walk(cgo, depth + 1);
                }
                Walk(go, 0);
                d = found;
            }
        }
        catch (System.Exception ex) { GD.Print($"[wires] read failed {path}: {ex.Message}"); }
        _wireDefs[path] = d;
        return d;
    }

    void SetPowerWires(bool on)
    {
        _wiresOn = on;
        if (!on) { if (_wiresRoot != null && IsInstanceValid(_wiresRoot)) _wiresRoot.QueueFree(); _wiresRoot = null; _wiresSig = null; }
        else { _wiresSig = null; _wiresDueMs = 0; }
        GD.Print($"[wires] powerline wires={on}");
    }

    void PowerWiresTick()
    {
        if (!_wiresOn || world == null || !IsInstanceValid(world) || bundles == null) return;
        string sig = $"{world.GetInstanceId()}:{instances.Count}:{_undoTop}:{_undoStack.Count}:{(_undoStack.Count > 0 ? _undoStack[^1].GetHashCode() : 0)}";
        ulong now = Time.GetTicksMsec();
        if (sig != _wiresSig) { _wiresSig = sig; _wiresDueMs = now + 500; return; }
        if (_wiresDueMs != 0 && now >= _wiresDueMs) { _wiresDueMs = 0; RebuildPowerWires(false); }
    }

    public string RebuildPowerWires(bool force = true)
    {
        if (world == null || !IsInstanceValid(world)) return "no map";
        // skip the mesh rebuild when no pole moved / appeared / vanished (most edits don't touch powerlines)
        var hc = new System.HashCode();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string path = InstPath(ins);
            if (path == null || path.IndexOf("powerline", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
            hc.Add(path); hc.Add(ins.Node.GlobalTransform);
        }
        int hash = hc.ToHashCode();
        bool rootOk = _wiresRoot != null && IsInstanceValid(_wiresRoot);
        if (!force && rootOk && hash == _wiresHash) return "unchanged";
        _wiresHash = hash;
        if (rootOk) _wiresRoot.QueueFree();
        _wiresRoot = null; _wiresSpans = 0; _wiresRuns = 0; _wiresPoles = 0;
        var groups = new Dictionary<string, List<(Vector3 pos, GTransform xf, WireDef def)>>(System.StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            string path = InstPath(ins);
            if (path == null || path.IndexOf("powerline", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
            var def = WireDefFor(path);
            if (def == null) continue;
            var xf = ins.Node.GlobalTransform * def.Local;
            if (!groups.TryGetValue(path, out var l)) { groups[path] = l = new(); order.Add(path); }
            l.Add((xf.Origin, xf, def));
            _wiresPoles++;
        }
        if (_wiresPoles == 0) return "ok no poles";
        _wireMat ??= new StandardMaterial3D { AlbedoColor = new Color(0.06f, 0.06f, 0.065f), Roughness = 0.6f, Metallic = 0.3f };
        var st = new TubeBuf(); st.Begin(Godot.Mesh.PrimitiveType.Triangles);   // PerfEdit.cs: C# arrays, one upload
        bool tubes = false; Godot.Material wireMat = null; float wireRadius = 0.02f;
        var wireChunks = new Dictionary<(int, int), WireChunk>();
        var run = new List<(Vector3 pos, GTransform xf, WireDef def)>();
        void Flush()
        {
            if (run.Count >= 3 && run[0].def.WirePrefab != null)
            {
                _wiresRuns++;
                for (int i = 0; i < run.Count - 1; i++)
                {
                    var a = run[i]; var b = run[i + 1];
                    for (int j = 0; j < a.def.Conn.Count && j < b.def.Conn.Count; j++)
                    {
                        if (a.def.Conn[j].Hidden || b.def.Conn[j].Hidden) continue;
                        var p0 = a.xf * a.def.Conn[j].Out; var p1 = b.xf * b.def.Conn[j].In;
                        if (wireMat == null) (wireRadius, wireMat) = CableLook(WireProto(run[0].def.WirePrefab).mat);
                        var sag = WireSag(p0, p1);
                        if (_wiresChunkOff) AddTube(st, sag, wireRadius); else WireSpanAdd(wireChunks, sag, wireRadius);   // PerfWires.cs
                        tubes = true;
                        _wiresSpans++;
                    }
                }
            }
            run.Clear();
        }
        foreach (var key in order)
        {
            foreach (var p in groups[key])
            {
                if (run.Count > 0)
                {
                    var last = run[^1];
                    if (p.def.WirePrefab != run[0].def.WirePrefab || p.def.Conn.Count != run[0].def.Conn.Count || (last.pos - p.pos).LengthSquared() > p.def.MaxDist * p.def.MaxDist) Flush();
                }
                run.Add(p);
            }
            Flush();
        }
        _wiresRoot = new Node3D { Name = "PowerlineWires" };
        world.AddChild(_wiresRoot);
        if (tubes && _wiresChunkOff) _wiresRoot.AddChild(new MeshInstance3D { Name = "Wires", Mesh = st.Commit(), MaterialOverride = wireMat ?? _wireMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        else if (tubes) WireChunksAdd(_wiresRoot, wireChunks, wireMat ?? _wireMat);   // PerfWires.cs: one mesh per 256 m cell with LODs
        string r = $"ok poles={_wiresPoles} runs={_wiresRuns} wires={_wiresSpans}";
        GD.Print("[wires] " + r);
        return r;
    }

    // The game stretches wire_prefab (1x1_tube_uvs: a unit tube with rings along its length, thinned and bent by the
    // cable shader to _WireThickness + 2·_Radius = 6 cm) from the start to the end point; drawn here as a tube of that width with a
// parabolic sag of 2 % of the span.
    static List<Vector3> WireSag(Vector3 a, Vector3 b)
    {
        var l = new List<Vector3>(13);
        float sag = a.DistanceTo(b) * 0.02f;
        for (int i = 0; i <= 12; i++) { float t = i / 12f; l.Add(a.Lerp(b, t) + Vector3.Down * (4f * sag * t * (1f - t))); }
        return l;
    }

    // Mesh + material + mesh-local transform of the wire prefab (wire_prefab = 1x1_tube_uvs / cable), built once.
    readonly Dictionary<string, (Godot.Mesh mesh, Godot.Material mat, GTransform local)> _wireProtos = new(System.StringComparer.OrdinalIgnoreCase);
    (Godot.Mesh mesh, Godot.Material mat, GTransform local) WireProto(string path)
    {
        if (_wireProtos.TryGetValue(path, out var p)) return p;
        p = (null, null, GTransform.Identity);
        try
        {
            var go = ResolveDataGo(path);
            var node = go != null ? PlacePrefab(go, path, Vector3.Zero, 0f) : null;
            if (node != null)
            {
                MeshInstance3D Find(Node n) { if (n is MeshInstance3D mi && mi.Mesh != null) return mi; foreach (var c in n.GetChildren()) { var r = Find(c); if (r != null) return r; } return null; }
                var m = Find(node);
                if (m != null)
                {
                    var local = GTransform.Identity; Node cur = m;
                    while (cur != null && cur != node) { if (cur is Node3D n3) local = n3.Transform * local; cur = cur.GetParent(); }
                    p = (m.Mesh, m.MaterialOverride ?? m.GetActiveMaterial(0), local);
                }
                node.QueueFree();
            }
        }
        catch (System.Exception ex) { GD.Print($"[wires] wire prefab {path}: {ex.Message}"); }
        GD.Print($"[wires] wire prefab {path}: mesh={(p.mesh != null ? p.mesh.GetAabb().ToString() : "none")}");
        _wireProtos[path] = p;
        return p;
    }


    // ---- cable shader ------------------------------------------------------------------------------------
    // Rust's "cable" material (shader Custom/Wire; wire_prefab = 1x1_tube_uvs, a 1 m wide unit tube along local Z, also
    // hanging cables in monuments). The game's vertex program (compiled DX11, same in the ShadowCaster pass), object space:
    //   t = z + 0.5;  p = (x·_WireThickness, y·_WireThickness − _Drop·t·(1−t), z);  e = max(_Radius, clip.w·_PixelScale)
    //   p += normal·e;  alpha = saturate(_Radius·_Color.a / e);  uv.y = |object Z axis|·t   (blended: SrcAlpha / 1−SrcAlpha)
    // so the tube is _WireThickness + 2·_Radius wide up close and grows with distance (≥ ~1 mrad) while fading by the same
    // ratio: far wires keep their thin look. The old version here sized the tube by the distance to CAMERA_POSITION_WORLD
    // and a pixel rule from PROJECTION_MATRIX, which in the directional shadow pass (orthographic light camera far away)
    // blew every wire up to metres wide: huge fat shadow tubes along each wire. clip.w is 1 in an orthographic shadow pass,
    // exactly as in the game. Extra: never thinner than 1.5 rendered px (no dotted far wires), alpha lowered to match (the
    // old pixel rule never worked: PROJECTION_MATRIX[1][1] is negative here).
    sealed class CableP { public float Wt, Drop, Radius, Pix, Alpha = 1f; public float Width => Wt + 2f * Radius; }
    readonly Dictionary<string, CableP> _cableParams = new();
    readonly Dictionary<Godot.Material, ShaderMaterial> _cableMats = new();
    static Godot.Shader _cableShader;
    const string CableShaderCode = @"shader_type spatial;
render_mode cull_disabled, blend_mix, depth_draw_opaque;
uniform vec4 albedo : source_color = vec4(0.32, 0.27, 0.27, 1.0);
uniform sampler2D tex : source_color, filter_linear_mipmap, repeat_enable;
uniform bool has_tex = false;
uniform vec4 uv_st = vec4(1.0, 1.0, 0.0, 0.0);
uniform float thickness = 0.06;
uniform float wire_thickness = 0.04;
uniform float drop = 0.0;
uniform float radius = 0.01;
uniform float pixel_scale = 0.0005;
varying float fade;
void vertex() {
    float t = VERTEX.z + 0.5;
    vec3 p = vec3(VERTEX.xy * wire_thickness, VERTEX.z);
    p.y -= drop * t * (1.0 - t);
    vec4 clip = PROJECTION_MATRIX * (MODELVIEW_MATRIX * vec4(p, 1.0));
    float e = max(radius, clip.w * pixel_scale);
    fade = clamp(radius * albedo.a / e, 0.0, 1.0);
    if (distance(CAMERA_POSITION_WORLD, MAIN_CAM_INV_VIEW_MATRIX[3].xyz) < 0.01 && PROJECTION_MATRIX[3][3] == 0.0) {
        float s = max(length(MODEL_MATRIX[0].xyz), 1e-4);
        float px = 1.5 * clip.w / (abs(PROJECTION_MATRIX[1][1]) * VIEWPORT_SIZE.y) / s;   // 0.75 px radius in object units ([1][1] is negative: flipped Y)
        float r = 0.5 * wire_thickness + e;
        if (r < px) { e += px - r; fade *= r / px; }
    }
    VERTEX = p + NORMAL * e;
    UV = vec2(UV.x, length(MODEL_MATRIX[2].xyz) * t) * uv_st.xy + uv_st.zw;
}
void fragment() {
    vec4 c = has_tex ? texture(tex, UV) : vec4(1.0);
    ALBEDO = albedo.rgb * c.rgb;
    ALPHA = fade;
    ROUGHNESS = 0.75;
    METALLIC = 0.0;
}";

    CableP CableParams(Godot.Material m)
    {
        string name = m?.ResourceName;
        if (string.IsNullOrEmpty(name) || m is not StandardMaterial3D) return null;
        if (m.HasMeta(CableMetaKey)) return CableTagged(m);   // WireMaterialLookup.cs: decided from the material's own Unity source
        if (_cableParams.TryGetValue(name, out var p)) return p;
        bool other = false;   // untagged copy: by name only when no same-named material is a plain one (the first name hit used to decide)
        foreach (var kv in matCache)
            if (kv.Value.ResourceName == name && kv.Key.Item1.TryInstantiate(kv.Key.Item2) is AssetStudio.Material um)
            {
                var cp = CableFromUnity(um);
                if (cp == null) other = true; else p ??= cp;
            }
        if (other) p = null;
        _cableParams[name] = p;
        return p;
    }

    ShaderMaterial CableMaterial(Godot.Material src, CableP p)
    {
        if (_cableMats.TryGetValue(src, out var sm)) return sm;
        _cableShader ??= new Godot.Shader { Code = CableShaderCode };
        sm = new ShaderMaterial { Shader = _cableShader, ResourceName = src.ResourceName };
        var alb = new Color(0.32f, 0.27f, 0.27f, 1f);
        if (src is StandardMaterial3D st)
        {
            alb = st.AlbedoColor;
            if (st.AlbedoTexture != null) { sm.SetShaderParameter("tex", st.AlbedoTexture); sm.SetShaderParameter("has_tex", true); }
            sm.SetShaderParameter("uv_st", new Godot.Vector4(st.Uv1Scale.X, st.Uv1Scale.Y, st.Uv1Offset.X, st.Uv1Offset.Y));
        }
        sm.SetShaderParameter("albedo", new Color(alb.R, alb.G, alb.B, Mathf.Clamp(p.Alpha, 0f, 1f)));
        sm.SetShaderParameter("thickness", p.Width);
        sm.SetShaderParameter("wire_thickness", p.Wt);
        sm.SetShaderParameter("drop", p.Drop);
        sm.SetShaderParameter("radius", p.Radius);
        sm.SetShaderParameter("pixel_scale", p.Pix);
        sm.SetMeta("cable_src", src);
        _cableMats[src] = sm;
        return sm;
    }

    // Hooked after DedupeOverlaps in every prefab build (map load, placement, custom prefabs).
    void FixCableMeshes(Node3D root)
    {
        if (root == null) return;
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh != null)
            {
                if (mi.MaterialOverride != null && CableParams(mi.MaterialOverride) is CableP po) mi.MaterialOverride = CableMaterial(mi.MaterialOverride, po);
                for (int i = 0; i < mi.Mesh.GetSurfaceCount(); i++)
                {
                    var m = mi.GetSurfaceOverrideMaterial(i) ?? mi.Mesh.SurfaceGetMaterial(i);
                    if (CableParams(m) is CableP p) mi.SetSurfaceOverrideMaterial(i, CableMaterial(m, p));
                }
            }
            foreach (var c in n.GetChildren()) Walk(c);
        }
        Walk(root);
    }

    // World-space radius and colour of the cable for the powerline spans (tubes built here, so the plain material):
    // the game's close-up width (_WireThickness + 2·_Radius).
    (float radius, Godot.Material mat) CableLook(Godot.Material m)
    {
        if (m != null && m.HasMeta("cable_src")) m = (Godot.Material)m.GetMeta("cable_src");
        var p = CableParams(m);
        return (p != null ? p.Width * 0.5f : 0.02f, m);
    }



}
