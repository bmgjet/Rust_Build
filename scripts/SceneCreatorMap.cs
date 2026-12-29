using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Color = Godot.Color;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Scene Creator (SceneCreator.cs) on the map: clicking places and walking paths, taking the camera from the view, and the lines and handles of the shot,
// which can be dragged (Shift: up and down).
public partial class Main
{
    Func<Vector3, float, bool, bool> _scePick; JsonNode _scePathNode; bool _sceDragging; SceDot _sceDrag; Node3D _sceViz; ImmediateMesh _sceLines; string _sceVizSig; readonly List<SceDot> _sceDots = new(); readonly List<Label3D> _sceNames = new();
    /// <summary>A point of the shot in the world. First: where its three numbers begin in a list (-1: they are the list under Key).</summary>
    sealed record SceDot(JsonNode Node, string Kind, string Key, int First, Vector3 At, string Text, Color Col);

    // ================================================================ places out of the view
    Vector3 SceEye() => _cam != null && IsInstanceValid(_cam) && _cam.IsInsideTree() ? _cam.GlobalPosition : Vector3.Up * 2f; Vector3 SceGaze() => _cam != null && IsInstanceValid(_cam) && _cam.IsInsideTree() ? -_cam.GlobalBasis.Z : Vector3.Forward;
    /// <summary>What the middle of the picture shows, or a point ahead.</summary>
    Vector3 SceLooksAt(float far = 3000f, float else_ = 20f) { var o = SceEye(); var d = SceGaze(); if (world != null) try { if (BpRaySolid(o, d, far, out _, out var h, out _, out _, out _, -1)) return h; } catch { } return o + d * else_; }
    JsonObject SceHere() { var p = SceLooksAt(); var d = SceGaze(); bool hangs = world != null && Mathf.Abs(p.Y - SceGround(p.X, p.Z)) > 1.2f; return ScePlaceOf(p, Mathf.PosMod(Mathf.RadToDeg(Mathf.Atan2(d.X, -d.Z)), 360f), hangs); }
    void ScePutPlace(JsonObject o, Vector3 p, float yaw) { bool hangs = o["y"] != null || Mathf.Abs(p.Y - SceGround(p.X, p.Z)) > 1.2f; foreach (var (k, v) in ScePlaceOf(p, Mathf.PosMod(yaw, 360f), hangs).ToList()) o[k] = v?.DeepClone(); SceChanged(); SceForm(); }
    static JsonArray SceVecJ(Vector3 v) => new() { MisR(v.X), MisR(v.Y), MisR(v.Z) };
    void SceStageNow() { if (SceShot != null && _sceBuilt != _sceShot) SceStageFor(_sceShot); }
    /// <summary>A spot so far ahead of the view, on what is there, seen from the stage.</summary>
    JsonArray SceAhead(float far, float up = 0) { SceStageNow(); return SceVecJ(SceSpot(far, up)); }
    Vector3 SceSpot(float far, float up)
    {
        var p = SceLooksAt(80f, far); if (p.DistanceTo(SceEye()) > far * 6f || SceShot == null || p.DistanceTo(_sceStage) > 400f) { p = _sceStage + SceFwd * far; p.Y = SceLevel(p.X, p.Z); } p.Y += up; return SceFrom(p);
    }
    JsonArray SceKeyAhead(float far, float up = 0) { SceStageNow(); var p = SceSpot(far, up); var a = new JsonArray { 0, MisR(p.X), MisR(p.Y) }; if (Mathf.Abs(p.Z) > 0.05f) a.Add((JsonNode)MisR(p.Z)); return a; }
    /// <summary>The point after the last one of a path: as far on as somebody walks in two seconds.</summary>
    JsonNode SceNextKey(JsonArray l)
    {
        var n = l[^1].DeepClone(); double t = SceN(n, "#0"), dx = 3, dz = 0; if (l.Count > 1) { var b = l[^2]; double s = Math.Max(0.1, t - SceN(b, "#0")); dx = (SceN(n, "#1") - SceN(b, "#1")) / s * 2; dz = (SceN(n, "#2") - SceN(b, "#2")) / s * 2; } ScePut(n, "#0", MisR(t + 2)); ScePut(n, "#1", MisR(SceN(n, "#1") + dx)); ScePut(n, "#2", MisR(SceN(n, "#2") + dz)); return n;
    }
    JsonArray SceCamKey(double t)
    {
        SceStageNow(); var eye = SceEye(); var look = eye + SceGaze() * 8f; if (SceShot == null || eye.DistanceTo(_sceStage) > 1500f) return new JsonArray { MisR(t), 0, 0, 1.7, 8, 0, 1.2 }; bool on = SceS(SceShot, "camera_on") is { Length: > 0 } c && SceFrame(c, out _), at = SceS(SceShot, "look_at").Length > 0; Vector3 a, b;
        if (on) { SceFrame(SceS(SceShot, "camera_on"), out var f); var inv = f.Orthonormalized().AffineInverse(); Vector3 L(Vector3 p) { var q = inv * p; return new Vector3(-q.Z, q.X, q.Y); } a = L(eye); b = at ? Vector3.Zero : L(look); } else { a = SceFrom(eye); b = at ? Vector3.Zero : SceFrom(look); } return new JsonArray { MisR(t), MisR(a.X), MisR(a.Y), MisR(a.Z), MisR(b.X), MisR(b.Y), MisR(b.Z) };
    }
    (Vector3 at, Vector3 look) SceCamOf(JsonArray k) { float V(int i) => (float)SceN(k, "#" + i); Vector3 a = new(V(1), V(2), V(3)), b = new(V(4), V(5), V(6)); string on = SceS(SceShot, "camera_on"), to = SceS(SceShot, "look_at"); if (on.Length > 0 && SceFrame(on, out var f)) { f = f.Orthonormalized(); a = f * new Vector3(a.Y, a.Z, -a.X); b = to.Length > 0 && SceTarget(to) is { } q ? q : f * new Vector3(b.Y, b.Z, -b.X); } else { a = SceTo(a.X, a.Y, a.Z); b = to.Length > 0 && SceTarget(to) is { } q ? q : SceTo(b.X, b.Y, b.Z); } return (a, b); }
    void SceFly(Vector3 at, Vector3 look) { if (_cam == null) return; if (_sceCam) _sceCamBox.ButtonPressed = false; var d = (look - at).Normalized(); if (d.LengthSquared() < 0.5f) d = Vector3.Forward; _cam.GlobalPosition = at; _yaw = Mathf.Atan2(-d.X, -d.Z); _pitch = Mathf.Asin(Mathf.Clamp(d.Y, -1f, 1f)); _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0); }
    void SceGoTo(Vector3 p, float turn) { float y = -Mathf.DegToRad(turn); var f = new Vector3(-Mathf.Sin(y), 0, -Mathf.Cos(y)); SceFly(p - f * 9f + Vector3.Up * 5f, p + Vector3.Up * 1.2f); }

    // ================================================================ picking
    void ScePick(string say, Func<Vector3, float, bool, bool> then) { if (world == null) { SceSay("Open a map first.", true); return; } if (_sceCam) _sceCamBox.ButtonPressed = false; _scePathNode = null; _scePick = then; SceSay(say); }
    void ScePickInto(JsonNode n, string key, int count) => ScePick("Click the spot (Esc cancels).", (p, _, _) =>
    {
        var v = SceFromOf(n, key, p); if (n is JsonArray) { int f = int.Parse(key[1..]); ScePut(n, "#" + f, MisR(v.X)); ScePut(n, "#" + (f + 1), MisR(v.Y)); if (f != 4 && SceN(n, "#" + (f + 2)) == 0 && Mathf.Abs(v.Z) < 0.1f) { } else ScePut(n, "#" + (f + 2), MisR(f == 4 && _sceSelKind == "camkey" ? v.Z + 1.2f : _sceSelKind == "camkey" ? v.Z + 1.7f : v.Z)); } else { var a = new JsonArray { MisR(v.X), MisR(v.Y) }; if (count > 2 && (Mathf.Abs(v.Z) > 0.05f || key is "at" or "to")) a.Add((JsonNode)MisR(v.Z)); ScePut(n, key, a); } SceChanged(); SceForm(); return false;
    });
    static JsonArray ScePathOf(JsonNode n) => n is JsonObject ? SceKeys(n, "path") : n as JsonArray;
    void ScePathClicks()
    {
        if (_scePathNode != null) { _scePathNode = null; SceSay("The path is done."); return; } var node = _sceSel; if (world == null) { SceSay("Open a map first.", true); return; } if (_sceCam) _sceCamBox.ButtonPressed = false; _scePick = null; _scePathNode = node; bool fresh = ScePathOf(node).Count <= 1; if (fresh) ScePathOf(node).Clear();
        SceSay(fresh ? "Click where they start, then every place they go to. Esc ends the path." : "Click the next places. Esc ends the path.");
    }
    // a click on the map while a path is drawn: the next point, at the pace chosen
    void ScePathPoint(Vector3 hit)
    {
        var l = ScePathOf(_scePathNode); if (_scePathNode.Parent == null) { _scePathNode = null; return; } var v = SceFromOf(_scePathNode, "path", hit); bool flies = SceS(_scePathNode, "type") is { } ty && (ty.EndsWith("copter") || ty.EndsWith("heli") || ty is "plane" or "chinook"); double t = 0; if (l.Count > 0) { var b = l[^1]; double dx = v.X - SceN(b, "#1"), dy = v.Y - SceN(b, "#2"); double pace = _scePace.GetSelectedId() / 10.0; t = SceN(b, "#0") + Math.Max(0.1, Math.Sqrt(dx * dx + dy * dy) / pace); if (flies) v.Z = Math.Max(v.Z, (float)SceN(b, "#3")); } else if (flies) v.Z += 12f;
        var k = new JsonArray { MisR(t), MisR(v.X), MisR(v.Y) }; if (Mathf.Abs(v.Z) > 0.15f) { k.Add((JsonNode)MisR(v.Z)); if (_sceSelKind == "person" && _sceUp == "ground") ScePut(_scePathNode, "stand", true); } l.Add(k); double s = t / Math.Max(0.05, SceN(SceShot, "speed", 1)); if (s > SceN(SceShot, "seconds", 10)) { ScePut(SceShot, "seconds", Math.Ceiling(s * 2) / 2); } SceChanged(true); SceSay($"{l.Count} points, {t:0.0} s. Esc ends the path.");
    }
    /// <summary>What the numbers of a part are measured from: the stage, or what it rides on.</summary>
    Vector3 SceFromOf(JsonNode n, string key, Vector3 p) { SceStageNow(); string on = n is JsonArray ? key == "#4" || key == "#1" && n.Parent?.Parent is JsonObject s && ReferenceEquals(s["camera"], n.Parent) ? SceS(SceShot, "camera_on") : SceS(n.Parent?.Parent, "on") : key is "at" or "path" ? SceS(n, "on") : ""; if (on.Length > 0 && SceFrame(on, out var f)) { var q = f.Orthonormalized().AffineInverse() * p; return new Vector3(-q.Z, q.X, q.Y); } return SceFrom(p); }

    // Main._UnhandledInput hook
    bool SceInput(InputEvent e)
    {
        if (_sceWin?.Visible != true || _sce == null) return false;
        if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape && (_scePick != null || _scePathNode != null)) { if (_scePathNode is { } pn && ScePathOf(pn).Count == 0) { ScePathOf(pn).Add((JsonNode)SceKeyAhead(5)); SceChanged(true); } _scePick = null; _scePathNode = null; SceSay("Done."); return true; }
        if (_sceDrag != null) { if (e is InputEventMouseMotion mm) { SceDragTo(mm.Position, mm.ShiftPressed); return true; } if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false }) { _sceDrag = null; _sceDragging = false; SceChanged(); SceForm(); return true; } }
        if (e is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } mb || _captured || _cam == null || _sceCam || world == null) return false; var o = _cam.ProjectRayOrigin(mb.Position); var d = _cam.ProjectRayNormal(mb.Position);
        if (_scePick != null || _scePathNode != null) { if (!SceRay(o, o + d * 6000f, out var hit, out _)) { SceSay("Nothing there to click on."); return true; } if (_scePathNode != null) { ScePathPoint(hit); return true; } var f = _scePick; if (!f(hit, Mathf.RadToDeg(Mathf.Atan2(d.X, -d.Z)), false)) { _scePick = null; SceSay("Set."); } return true; }
        SceDot best = null; float near = 13f; foreach (var q in _sceDots) if (!_cam.IsPositionBehind(q.At) && _cam.UnprojectPosition(q.At).DistanceTo(mb.Position) is var w && w < near) { near = w; best = q; } if (best == null) return false; SceSelect(best.Node, best.Kind); _sceDrag = best; _sceDragging = true; return true;
    }
    void SceDragTo(Vector2 mouse, bool upDown)
    {
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse); var was = _sceDrag.At; Vector3 to; var v0 = SceFromOf(_sceDrag.Node, _sceDrag.First >= 0 ? "#" + _sceDrag.First : _sceDrag.Key, was);
        if (upDown) { var n = new Vector3(d.X, 0, d.Z).Normalized(); float den = d.Dot(n); if (den < 0.05f) return; to = was with { Y = (o + d * ((was - o).Dot(n) / den)).Y }; } else if (_sceUp == "ground" && Mathf.Abs(v0.Z) < 3f && RayTerrain(o, d, out var g)) to = g with { Y = g.Y + v0.Z }; else { if (Mathf.Abs(d.Y) < 0.01f) return; float s = (was.Y - o.Y) / d.Y; if (s is < 0 or > 5000) return; to = o + d * s; }
        SceDotPut(_sceDrag, to); _sceDrag = _sceDrag with { At = to }; SceChanged();
    }
    void SceDotPut(SceDot q, Vector3 to)
    {
        if (q.Kind == "place") { ScePut(q.Node, "x", MisR(to.X)); ScePut(q.Node, "z", MisR(to.Z)); if (SceGet(q.Node, "y") != null) ScePut(q.Node, "y", MisR(to.Y)); return; } var v = SceFromOf(q.Node, q.First >= 0 ? "#" + q.First : q.Key, to);
        if (q.First >= 0) { ScePut(q.Node, "#" + q.First, MisR(v.X)); ScePut(q.Node, "#" + (q.First + 1), MisR(v.Y)); if (Mathf.Abs(v.Z) > 0.02f || ((JsonArray)q.Node).Count > q.First + 2) ScePut(q.Node, "#" + (q.First + 2), MisR(v.Z)); }
        else { var a = new JsonArray { MisR(v.X), MisR(v.Y) }; if (Mathf.Abs(v.Z) > 0.02f || q.Kind != "zombies") a.Add((JsonNode)MisR(v.Z)); ScePut(q.Node, q.Key, a); }
    }

    // ================================================================ lines and handles
    static readonly Color[] SceColours = { new(1f, 0.75f, 0.3f), new(0.45f, 0.85f, 1f), new(0.65f, 1f, 0.5f), new(1f, 0.55f, 0.75f), new(0.8f, 0.65f, 1f), new(1f, 0.95f, 0.5f) }; static readonly Color SceCamCol = new(0.4f, 1f, 0.95f);
    Vector3 SceAtOf(JsonNode n, string key, int first, string on) { double V(int i) => first >= 0 ? SceN(n, "#" + (first + i)) : SceGet(n, key) is JsonArray a && i < a.Count ? MisNum(a[i]) ?? 0 : 0; var v = new Vector3((float)V(0), (float)V(1), (float)V(2)); return on.Length > 0 && SceFrame(on, out var f) ? f.Orthonormalized() * new Vector3(v.Y, v.Z, -v.X) : SceTo(v.X, v.Y, v.Z); }
    void SceVizTick()
    {
        if (world == null) return; if (_sceViz == null || !IsInstanceValid(_sceViz)) { _sceViz = new Node3D { Name = "SceneLines" }; AddChild(_sceViz); _sceLines = new ImmediateMesh(); _sceViz.AddChild(new MeshInstance3D { Mesh = _sceLines, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, CustomAabb = new Aabb(Vector3.One * -10000f, Vector3.One * 20000f), MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, NoDepthTest = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha } }); _sceNames.Clear(); _sceVizSig = null; } _sceViz.Visible = !_sceCam; if (_sceCam) return;
        bool rides = SceS(SceShot, "camera_on").Length > 0 || SceS(SceShot, "look_at").Length > 0; string sig = $"{_sceShot}|{_sceBuilt}|{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_sceSel)}|{_sceUndoAt}" + (rides ? _sceT.ToString("0.0") : ""); if (sig == _sceVizSig) return; _sceVizSig = sig; _sceDots.Clear(); _sceLines.ClearSurfaces(); if (SceShot is not { } shot) return; if (_sceBuilt != _sceShot) SceStageFor(_sceShot); bool begun = false; int names = 0;
        void Line(Vector3 a, Vector3 b, Color c) { if (!begun) { _sceLines.SurfaceBegin(Mesh.PrimitiveType.Lines); begun = true; } _sceLines.SurfaceSetColor(c); _sceLines.SurfaceAddVertex(a); _sceLines.SurfaceSetColor(c); _sceLines.SurfaceAddVertex(b); }
        void Mark(SceDot q, float r = 0.12f) { _sceDots.Add(q); bool sel = ReferenceEquals(q.Node, _sceSel); var c = sel ? MisSelCol : q.Col; if (sel) r *= 1.8f; Vector3 x = Vector3.Right * r, y = Vector3.Up * r, z = Vector3.Back * r; foreach (var (a, b) in new[] { (x, y), (y, -x), (-x, -y), (-y, x), (z, y), (y, -z), (-z, -y), (-y, z), (x, z), (z, -x), (-x, -z), (-z, x) }) Line(q.At + a, q.At + b, c); if (q.Text.Length > 0) Name(q.Text, q.At + Vector3.Up * (r + 0.12f), c); }
        void Name(string t, Vector3 at, Color c) { if (names >= _sceNames.Count) { var n = new Label3D { Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0007f, FontSize = 26, OutlineSize = 8, NoDepthTest = true, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off }; _sceViz.AddChild(n); _sceNames.Add(n); } var l = _sceNames[names++]; l.Text = t; l.Modulate = c; l.Position = at; l.Visible = true; }
        void Path(JsonNode n, string title, Color c, bool smooth, string on)
        {
            if (SceGet(n, "path") is not JsonArray { Count: > 0 } p) return; var pts = p.Select(k => SceAtOf(k, "", 1, on)).ToArray(); var keys = p.Select(k => new[] { (float)SceN(k, "#0") }).ToArray(); if (smooth) { var was = pts[0]; for (int i = 1; i <= pts.Length * 12; i++) { var q = SceCurve(pts, keys, Mathf.Lerp(keys[0][0], keys[^1][0], i / (pts.Length * 12f))); Line(was, q, c); was = q; } } else for (int i = 1; i < pts.Length; i++) { int steps = on.Length > 0 ? 1 : Math.Clamp((int)(pts[i].DistanceTo(pts[i - 1]) / 2f), 1, 40); var was = pts[i - 1]; for (int s = 1; s <= steps; s++) { var a = p[i - 1]; var b = p[i]; float w = s / (float)steps; float L(int q) => Mathf.Lerp((float)SceN(a, "#" + q), (float)SceN(b, "#" + q), w); var q2 = on.Length > 0 ? pts[i] : SceTo(L(1), L(2), L(3)); Line(was + Vector3.Up * 0.04f, q2 + Vector3.Up * 0.04f, c); was = q2; } }
            for (int i = 0; i < pts.Length; i++) Mark(new SceDot(p[i], "path3", "", 1, pts[i], i == 0 ? title : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{keys[i][0]:0.#} s"), c));
        }
        // the stage: a cross with an arrow the way it looks
        { var s = _sceStage + Vector3.Up * 0.03f; var c = new Color(1, 1, 1, 0.7f); Line(s - SceFwd * 0.6f, s + SceFwd * 2.4f, c); Line(s + SceFwd * 2.4f, s + SceFwd * 1.9f + SceRight * 0.35f, c); Line(s + SceFwd * 2.4f, s + SceFwd * 1.9f - SceRight * 0.35f, c); Line(s - SceRight * 0.6f, s + SceRight * 0.6f, c); string nm = ""; for (int i = _sceShot; i >= 0 && nm.Length == 0; i--) nm = SceS(SceShots()[i], "place"); if (SceGet(_sce["places"], nm) is JsonObject po) Mark(new SceDot(po, "place", "", -1, s, nm, new Color(1, 1, 1, 0.9f))); if (_sceSelKind == "place" && !ReferenceEquals(SceGet(_sce["places"], nm), _sceSel) && _sceSel is JsonObject other) Mark(new SceDot(other, "place", "", -1, ScePlaceWorld(other), "place", new Color(1, 1, 1, 0.9f)), 0.4f); }
        int n1 = 0; foreach (var p in shot["people"] as JsonArray ?? new()) Path(p, SceS(p, "who"), SceColours[n1++ % SceColours.Length], SceGet(p, "smooth") is JsonValue v && v.TryGetValue(out bool sm) && sm, SceS(p, "on")); foreach (var p in shot["machines"] as JsonArray ?? new()) Path(p, SceS(p, "type"), SceColours[n1++ % SceColours.Length], SceGet(p, "smooth") is JsonValue v && v.TryGetValue(out bool sm) && sm, ""); foreach (var p in shot["animals"] as JsonArray ?? new()) Path(p, SceS(p, "type"), SceColours[n1++ % SceColours.Length], false, "");
        void Things(JsonArray l) { foreach (var p in l ?? new()) { var at = SceGet(p, "path") is JsonArray { Count: > 0 } ? default : SceAtOf(p, "at", -1, SceS(p, "on")); if (SceGet(p, "path") is JsonArray { Count: > 0 }) Path(p, SceS(p, "name"), new Color(0.8f, 0.8f, 0.75f), true, SceS(p, "on")); else Mark(new SceDot(p, "prop", "at", -1, at, ReferenceEquals(p, _sceSel) ? SceLabel(p, "prop") : "", new Color(0.8f, 0.8f, 0.75f, 0.7f)), 0.09f); } }
        Things(shot["props"] as JsonArray); foreach (var s in shot["sets"] as JsonArray ?? new()) if (MisStr(s) is { } set) Things(SceGet(_sce["sets"], set) as JsonArray); foreach (var l in shot["lights"] as JsonArray ?? new()) Mark(new SceDot(l, "light", "at", -1, SceAtOf(l, "at", -1, SceS(l, "on")), "☀", new Color(1f, 0.95f, 0.5f)));
        foreach (var a in shot["do"] as JsonArray ?? new()) if (SceGet(a, "where") is JsonArray && SceS(a, "on").Length == 0) Mark(new SceDot(a, "act", "where", -1, SceAtOf(a, "where", -1, ""), SceS(a, "what"), new Color(1f, 0.45f, 0.35f))); if (SceGet(shot, "zombies") is { } zo && SceGet(zo, "goal") is JsonArray) Mark(new SceDot(zo, "zombies", "goal", -1, SceAtOf(zo, "goal", -1, ""), "zombies", new Color(0.6f, 0.9f, 0.4f)), 0.3f);
        if (shot["camera"] is JsonArray { Count: > 0 } cam) { var ks = cam.OfType<JsonArray>().Where(k => k.Count >= 7).ToList(); Vector3? was = null; foreach (var k in ks) { var (at, look) = SceCamOf(k); if (was is { } w) Line(w, at, SceCamCol); was = at; var d = (look - at).Normalized(); if (d.LengthSquared() < 0.5f) d = Vector3.Forward; var r = d.Cross(Vector3.Up).Normalized(); if (r.LengthSquared() < 0.5f) r = Vector3.Right; var u = r.Cross(d); var c = at + d * 0.9f; var q = new[] { c + r * 0.5f + u * 0.28f, c + r * 0.5f - u * 0.28f, c - r * 0.5f - u * 0.28f, c - r * 0.5f + u * 0.28f }; for (int i = 0; i < 4; i++) { Line(at, q[i], SceCamCol); Line(q[i], q[(i + 1) % 4], SceCamCol); } bool rel = SceS(shot, "camera_on").Length > 0; Mark(new SceDot(k, "camkey", "", 1, at, $"cam {SceSec(k, "#0")}", SceCamCol)); if (ReferenceEquals(k, _sceSel) && SceS(shot, "look_at").Length == 0) { Line(at, look, SceCamCol with { A = 0.4f }); Mark(new SceDot(k, "camkey", "", 4, look, "looks at", SceCamCol)); } } }
        if (begun) _sceLines.SurfaceEnd(); for (int i = names; i < _sceNames.Count; i++) _sceNames[i].Visible = false;
    }
}
