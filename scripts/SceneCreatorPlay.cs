using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.Scene;
using Basis = Godot.Basis;
using Color = Godot.Color;
using JsonArrayAlias = System.Text.Json.Nodes.JsonArray;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Scene Creator (SceneCreator.cs): the shot, played on the open map. It follows the game (GameView.Cutscene.cs, CutPeople.cs, CutFree.cs there) for everything that is
// placed or timed: who is where, how they are turned, their faces, lips, hands and moves, machines, scenery, lights and the camera. What the game does with its own
// server (houses, takedowns, eating, damage to the ground) is only marked here.
// The shot runs in steps from its start, so any second of it can be shown: going back starts it again and runs up to there without sound.
public partial class Main
{
    sealed class SceMan
    {
        public CutActor A; public CutCast C; public AnimAvatar Av; public Vector3 At, Off; public float Yaw, Pitch, LookY, LookP, Speed; public bool Placed, Dead, Gone, Aims, Crouch, Seated; public float DeadAt, Next, Phase, FloorY; public Vector3 AimAt, FloorAt = new(1e9f, 0, 0);
        public readonly List<CutFeel> Feel = new(); public readonly List<CutLook> Look = new(); public readonly List<CutBody> Body = new(); public readonly List<CutShoot> Shoot = new(); public readonly float[] Face = new float[SceneFace.Count], Said = new float[SceneFace.Count];
        public LipTrack Lips; public float LipsAt, BlinkAt = 1f, DartAt; public Vector2 Eyes, Dart; public CutAct Saying; public Node Voice; public string Gun = "", GunShown = "-"; public BoneAttachment3D Held; public Node3D Chute; public Vector3[] Pts; public string Sit;
    }
    sealed class SceThing { public CutProp P; public Node3D N; public Vector3 Off, Vel; public Transform3D At = Transform3D.Identity; public bool Gone, Falling; public Aabb Box; public List<(MeshInstance3D n, TriangleMesh m)> Solid; }
    sealed class SceZom { public AnimAvatar Av; public Vector3 At; public float Yaw, Speed, Side, Dead = -1; public bool There; }
    sealed class SceCar { public CutMachine M; public Node3D N; public bool Broken; }

    Node3D _sceRoot; bool _scePlaying, _sceCam; float _sceSim, _sceShown; CutShot _sceS; int _sceBuilt = -1; bool _sceSnap; Random _sceRnd = new(1); Vector3 _sceStage; float _sceYaw; string _sceUp = "ground";
    readonly List<SceMan> _sceMen = new(); readonly List<SceThing> _sceThings = new(); readonly List<SceCar> _sceCars = new(); readonly List<SceZom> _sceZoms = new(); readonly List<(CutLight l, Light3D n)> _sceLamps = new(); readonly List<(CutAnimal a, int nth, Node3D n)> _sceBeasts = new(); readonly List<(Node3D n, float until)> _sceBits = new();
    readonly Dictionary<string, Transform3D> _sceFrames = new(); readonly Dictionary<string, (float power, Color? c)> _sceLampSet = new(); readonly Dictionary<string, int> _sceHits = new(); readonly HashSet<string> _sceBroken = new(), _sceSaid = new(); int _sceKilled;
    readonly List<(float at, CutAct a, int nth)> _sceDo = new(); readonly List<(CutAct a, float at)> _sceWaits = new(); int _sceDid; readonly List<(string who, float at)> _sceSpoken = new();
    readonly Dictionary<string, List<Node3D>> _sceShelf = new(); readonly Dictionary<string, List<AnimAvatar>> _sceActors = new();   // models and people of earlier builds, used again

    // ================================================================ the stage
    Vector3 SceFwd => new(-Mathf.Sin(_sceYaw), 0, -Mathf.Cos(_sceYaw)); Vector3 SceRight => new(Mathf.Cos(_sceYaw), 0, -Mathf.Sin(_sceYaw));
    float SceGround(float x, float z) { try { return _heightRaw != null ? SampleTerrain(x, z) : 0f; } catch { return 0f; } }
    float SceLevel(float x, float z) => _sceUp == "stage" ? _sceStage.Y : _sceUp == "sea" ? 0f : SceGround(x, z);
    Vector3 SceTo(float ahead, float right, float up = 0) { var p = _sceStage + SceFwd * ahead + SceRight * right; p.Y = SceLevel(p.X, p.Z) + up; return p; }
    Vector3 SceTo(float[] v, int from = 0) => SceTo(v.Length > from ? v[from] : 0, v.Length > from + 1 ? v[from + 1] : 0, v.Length > from + 2 ? v[from + 2] : 0);
    /// <summary>[ahead, right, up] of a place in the world.</summary>
    Vector3 SceFrom(Vector3 p) { var d = p - _sceStage; return new Vector3(d.Dot(SceFwd), d.Dot(SceRight), p.Y - SceLevel(p.X, p.Z)); }
    static Vector3 SceIn(float[] v, int from = 0) => new(v.Length > from + 1 ? v[from + 1] : 0f, v.Length > from + 2 ? v[from + 2] : 0f, -(v.Length > from ? v[from] : 0f));
    static float SceYawOf(Vector3 d) => Mathf.Atan2(-d.X, -d.Z);

    /// <summary>The stage of a shot: the place it names, else the last one named before it.</summary>
    void SceStageFor(int shot)
    {
        string name = "", up = ""; for (int i = shot; i >= 0; i--) if (SceS(SceShots()[i], "place") is { Length: > 0 } p) { name = p; break; } _sceStage = new Vector3(0, SceGround(0, 0), 0); _sceYaw = 0; _sceUp = "ground";
        var o = SceObj("places").FirstOrDefault(k => k.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value; if (o != null) { var w = ScePlaceWorld(o); _sceStage = w; _sceYaw = -Mathf.DegToRad((float)(o is JsonArrayAlias a ? a.Count > 2 ? MisNum(a[2]) ?? 0 : 0 : SceN(o, "turn"))); up = SceS(o, "heights"); _sceUp = up.Length > 0 ? up : SceGet(o, "y") != null ? "stage" : "ground"; }
        else if (name.Length > 0 && MisFindMon(MisMonuments(), name) is { } mon && IsInstanceValid(mon.ins?.Node)) { _sceStage = mon.ins.Node.GlobalPosition; _sceStage.Y = SceGround(_sceStage.X, _sceStage.Z); }
        if (SceS(SceShots()[shot], "heights") is { Length: > 0 } own) _sceUp = own;
    }
    Vector3 ScePlaceWorld(System.Text.Json.Nodes.JsonNode o)
    {
        float x, z; double? y = null; if (o is JsonArrayAlias a) { x = (float)(a.Count > 0 ? MisNum(a[0]) ?? 0 : 0); z = (float)(a.Count > 1 ? MisNum(a[1]) ?? 0 : 0); } else { x = (float)SceN(o, "x"); z = (float)SceN(o, "z"); if (SceGet(o, "y") is { } v) y = MisNum(v); } return new Vector3(x, y is { } h ? (float)h : SceGround(x, z), z);
    }

    // ================================================================ building the shot
    void SceCompile()
    {
        _sceCompileAt = 0; string text = SceTidy(_sce).ToJsonString(MisJson); try { _scf = CutsceneFile.Read(text, out _sceWrong); } catch (Exception e) { _scf = null; _sceWrong = new() { e.Message }; }
        foreach (var s in SceShots()) foreach (var a in s?["do"] as JsonArrayAlias ?? new()) if (SceS(a, "what") is "say" or "music" && SceS(a, "item") is { Length: > 0 } f && SceSoundPath(f) == null) _sceWrong.Add($"{SceS(s, "name")}: no sound file \"{f}\"");
        SceShowCheck(); _sceBuilt = -1;
    }

    Node3D SceTake(string key, Func<Node3D> make)
    {
        if (_sceShelf.TryGetValue(key, out var l)) while (l.Count > 0) { var n = l[^1]; l.RemoveAt(l.Count - 1); if (IsInstanceValid(n)) { n.Visible = true; return n; } } var m = make(); if (m == null) return null; m.SetMeta("sc", key); _sceRoot.AddChild(m); return m;
    }
    void SceBack(Node3D n) { if (n == null || !IsInstanceValid(n)) return; string key = n.HasMeta("sc") ? n.GetMeta("sc").AsString() : null; if (key == null) { n.QueueFree(); return; } n.Visible = false; if (!_sceShelf.TryGetValue(key, out var l)) _sceShelf[key] = l = new(); if (l.Count >= 60) n.QueueFree(); else l.Add(n); }

    void SceStrike()
    {
        SceStopVoices(); foreach (var m in _sceMen) { if (m.Av?.Root == null || !IsInstanceValid(m.Av.Root)) continue; m.Av.Root.Visible = false; _scePoses.Remove(m.Av); string k = m.Av.Suit; if (!_sceActors.TryGetValue(k, out var l)) _sceActors[k] = l = new(); l.Add(m.Av); if (m.Held != null && IsInstanceValid(m.Held)) m.Held.QueueFree(); SceBack(m.Chute); } _sceMen.Clear();
        foreach (var t in _sceThings) SceBack(t.N); _sceThings.Clear(); foreach (var c in _sceCars) SceBack(c.N); _sceCars.Clear(); foreach (var (_, n) in _sceLamps) if (IsInstanceValid(n)) n.QueueFree(); _sceLamps.Clear(); foreach (var (_, _, n) in _sceBeasts) SceBack(n); _sceBeasts.Clear(); foreach (var (n, _) in _sceBits) if (IsInstanceValid(n)) n.QueueFree(); _sceBits.Clear();
        foreach (var z in _sceZoms) if (z.Av?.Root != null && IsInstanceValid(z.Av.Root)) { z.Av.Root.Visible = false; if (!_sceActors.TryGetValue(z.Av.Suit, out var l)) _sceActors[z.Av.Suit] = l = new(); l.Add(z.Av); } _sceZoms.Clear();
    }

    void SceBuildShot()
    {
        _sceBuilt = _sceShot; if (_sceRoot == null || !IsInstanceValid(_sceRoot)) { _sceRoot = new Node3D { Name = "SceneStage" }; AddChild(_sceRoot); _sceShelf.Clear(); _sceActors.Clear(); _sceMen.Clear(); _sceThings.Clear(); _sceCars.Clear(); _sceZoms.Clear(); _sceLamps.Clear(); _sceBeasts.Clear(); _sceBits.Clear(); }
        SceStrike(); _sceS = _scf != null && _sceShot < _scf.Shots.Count ? _scf.Shots[_sceShot] : null; if (SceShot == null) return; SceStageFor(_sceShot); if (_sceS == null || world == null) return; ulong t0 = Time.GetTicksMsec(); var s = _sceS;
        foreach (var c in s.Camera) if (c.Length < 7) return;
        foreach (var p in s.Sets.SelectMany(n => _scf.Sets.GetValueOrDefault(n) ?? new()).Concat(s.Props))
        {
            int[] many = { 1, 1, 1 }; if (p.Repeat.Length >= 6) for (int i = 0; i < 3; i++) many[i] = Math.Clamp((int)p.Repeat[i], 1, 200); for (int a = 0; a < many[0]; a++) for (int r = 0; r < many[1]; r++) for (int u = 0; u < many[2]; u++) { if (_sceThings.Count >= 3000) goto enough; var n = SceModel(p); if (n == null) goto next; _sceThings.Add(new SceThing { P = p, N = n, Off = p.Repeat.Length >= 6 ? new Vector3(a * p.Repeat[3], r * p.Repeat[4], u * p.Repeat[5]) : Vector3.Zero }); } next: ;
        }
        enough:
        foreach (var m in s.Machines) if (m.Path.Length > 0 && m.Path.All(k => k.Length >= 3)) { string prefab = SceneWords.Machines.FirstOrDefault(x => x.type == m.Type).prefab; _sceCars.Add(new SceCar { M = m, N = string.IsNullOrEmpty(prefab) ? null : SceTake("m:" + prefab, () => ScePrefabModel(prefab) ?? SceBoxNode(m.Type, new Vector3(2, 1.5f, 4))) }); }
        var clips = new HashSet<string> { "3p_freefall", "devanim_death_stand_front1", "3p_chute_freefall", "3p_swim_N" }; foreach (var p in s.People) { foreach (var b in p.Body) clips.Add(CutWords.Move(b.Clip).clip); foreach (var g in new[] { p.Gun, _scf.Cast.GetValueOrDefault(p.Who)?.Gun }) { var (i, a) = SceHold(g); clips.Add(i); clips.Add(a); } } foreach (var a in s.Do) { if (a.What == "move") clips.Add(CutWords.Move(a.Item).clip); if (a.What == "hold") { var (i, b) = SceHold(a.Item); clips.Add(i); clips.Add(b); } } foreach (var m in s.Machines) foreach (var x in SceneWords.Machines.FirstOrDefault(k => k.type == m.Type).seats ?? Array.Empty<SceneWords.Seat>()) clips.Add(x.Clip); clips.Remove(null); SceClipsRead(clips);
        var rnd = new Random(500 + _sceShot); foreach (var p in s.People) for (int i = 0; i < Math.Clamp(p.Count, 1, 30); i++) { var c = i == 0 ? _scf.Cast.GetValueOrDefault(p.Who) : null; _sceMen.Add(new SceMan { A = p, C = _scf.Cast.GetValueOrDefault(p.Who), Av = SceActor(p.Who + (i > 0 ? "#" + i : ""), c), Off = i == 0 ? Vector3.Zero : new Vector3(rnd.NextSingle() * 2 - 1, 0, rnd.NextSingle() * 2 - 1) * p.Spread, Phase = rnd.NextSingle() * 6.28f }); }
        foreach (var l in s.Lights) { Light3D n = l.Cone > 0 ? new SpotLight3D { SpotRange = l.Reach, SpotAngle = Mathf.Clamp(l.Cone / 2f, 1f, 89f), SpotAttenuation = 0.8f } : new OmniLight3D { OmniRange = l.Reach, OmniAttenuation = 0.9f }; n.LightColor = SceCol(l.Colour, Colors.White); n.LightEnergy = l.Power; n.ShadowEnabled = l.Shadow; _sceRoot.AddChild(n); _sceLamps.Add((l, n)); }
        foreach (var a in s.Animals) for (int i = 0; i < Math.Clamp(a.Count, 1, 20); i++) { string prefab = SceneWords.Animals.FirstOrDefault(x => x.type == a.Type.Replace("_", "").ToLowerInvariant()).prefab; _sceBeasts.Add((a, i, SceTake("a:" + a.Type, () => (string.IsNullOrEmpty(prefab) ? null : ScePrefabModel(prefab)) ?? SceBoxNode(a.Type, new Vector3(0.6f, 0.9f, 1.4f))))); }
        foreach (var a in s.Do) if (a.What == "say") SceVoice(a.Item, a.Text, a.Secs == 3f ? 0f : a.Secs);
        ulong ms = Time.GetTicksMsec() - t0; if (ms > 60) GD.Print($"[scene] {s.Name}: {_sceMen.Count} people, {_sceThings.Count} things, {_sceCars.Count} machines in {ms} ms"); SceRestart();
    }

    static Color SceCol(string s, Color def) { try { return string.IsNullOrEmpty(s) ? def : new Color(s); } catch { return def; } }
    string ScePrefab(string name)
    {
        name = name.Trim().ToLowerInvariant(); if (name.StartsWith("assets/") && name.EndsWith(".prefab")) return name; if (name.EndsWith(".prefab")) name = name[..^7]; if (pool == null || name.Length == 0) return null; string end = "/" + name.TrimStart('/') + ".prefab"; return pool.Paths.Where(p => p.EndsWith(end, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Contains("/viewmodel") || p.Contains("/effects/") || p.Contains("/gibs/") ? 1 : 0).ThenBy(p => p.Length).FirstOrDefault();
    }
    Node3D ScePrefabModel(string path) { if (string.IsNullOrEmpty(path)) return null; try { var n = PiBuildModel(path, Transform3D.Identity); if (n == null || !SceHasMesh(n)) { n?.QueueFree(); return null; } var h = new Node3D(); h.AddChild(n); return h; } catch (Exception e) { GD.PrintErr($"[scene] {path}: {e.Message}"); return null; } }
    static bool SceHasMesh(Node n) => n is GeometryInstance3D || n.GetChildren().Any(SceHasMesh);
    static Node3D SceBoxNode(string label, Vector3 size) { var h = new Node3D(); h.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = size }, Position = Vector3.Up * size.Y / 2f, MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.95f, 0.75f, 0.3f, 0.45f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha } }); h.AddChild(new Label3D { Text = label, Position = Vector3.Up * (size.Y + 0.3f), Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FixedSize = true, PixelSize = 0.0008f, FontSize = 28, OutlineSize = 8 }); return h; }
    Node3D SceModel(CutProp p)
    {
        var size = p.Size.Length >= 3 ? new Vector3(p.Size[0], p.Size[1], p.Size[2]) : Vector3.One * (p.Size.Length > 0 ? p.Size[0] : 1f); Node3D hold;
        if (CutWords.Shapes.Contains(p.Prefab) && p.Item.Length == 0) hold = SceTake($"s:{p.Prefab}:{p.Colour}:{p.Metal}:{p.Glow}", () =>
        {
            Mesh m = p.Prefab switch { "ball" => new SphereMesh { Radius = 0.5f, Height = 1f, RadialSegments = 48, Rings = 24 }, "cylinder" => new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1f, RadialSegments = 40 }, "plane" => new BoxMesh { Size = new Vector3(1, 0.02f, 1) }, _ => new BoxMesh() }; var c = SceCol(p.Colour, new Color(0.6f, 0.62f, 0.65f)); var h = new Node3D(); var n = new Node3D(); h.AddChild(n);
            n.AddChild(new MeshInstance3D { Mesh = m, Position = p.Prefab == "plane" ? Vector3.Zero : Vector3.Up * 0.5f, MaterialOverride = new StandardMaterial3D { AlbedoColor = c, Metallic = p.Metal, Roughness = p.Metal > 0 ? 0.35f : 0.75f, EmissionEnabled = p.Glow > 0, Emission = c, EmissionEnergyMultiplier = p.Glow, Transparency = c.A < 1 ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled } }); return h;
        });
        else { string name = p.Item.Length > 0 ? p.Item : p.Prefab; hold = SceTake("p:" + name, () => ScePrefabModel(p.Item.Length > 0 ? SceItemModel(p.Item) : ScePrefab(p.Prefab)) ?? SceBoxNode(name.Length > 0 ? name.Split('/')[^1] : "?", Vector3.One)); }
        if (hold?.GetChildOrNull<Node3D>(0) is { } inner) inner.Scale = size; return hold;
    }
    string SceItemModel(string item) { ItemCatalog(); return _itemByShort != null && _itemByShort.TryGetValue(item, out var d) ? OfHeldPrefab(d.Id) ?? ScePrefab(item + ".worldmodel") ?? ScePrefab(item.Replace('.', '_') + ".worldmodel") : null; }

    AnimAvatar SceActor(string who, CutCast c)
    {
        ItemCatalog(); var l = c?.Look ?? new CutFaceLook { Female = (SceHash(who) & 3) == 0 }; var o = new Outfit { Female = l.Female, Hair = l.Hair, Beard = l.Beard, Dye = l.Dye, Seed = c?.Look != null ? 0 : 76561198000000000UL + SceHash(who), Head = l.Head.Length == 0 ? "" : l.Head.Contains('.') ? l.Head : $"Player.{(l.Female ? "Female" : "Male")}.{l.Head}" };
        foreach (var w in c?.Wear is { Length: > 0 } wear ? wear : new[] { "hoodie", "pants", "shoes.boots" }) { var p = w.Split(':'); string n = p[0]; ItemDef d = null; while (_itemByShort != null && !_itemByShort.TryGetValue(n, out d) && n.LastIndexOf('.') is > 0 and var i) n = n[..i]; if (d != null) o.Wear.Add((d.Id, p.Length > 1 && ulong.TryParse(p[1], out var sk) ? sk : 0)); }
        return SceAvatar(o);
    }
    AnimAvatar SceAvatar(Outfit o)
    {
        string key = "scene:" + OfFormat(o); if (_sceActors.TryGetValue(key, out var free)) while (free.Count > 0) { var a = free[^1]; free.RemoveAt(free.Count - 1); if (IsInstanceValid(a.Root)) { a.Root.Visible = true; return a; } }
        AnimAvatar av = null; try { av = BuildOutfitAvatar(o) ?? BuildAnimAvatar(null); } catch (Exception e) { GD.PrintErr("[scene] person: " + e.Message); } av ??= new AnimAvatar { Root = SceBoxNode("person", new Vector3(0.5f, 1.8f, 0.4f)) }; av.Suit = key; if (av.Root.GetParent() == null) _sceRoot.AddChild(av.Root); return av;
    }
    static uint SceHash(string s) { uint h = 2166136261; foreach (char c in s) h = (h ^ c) * 16777619; return h; }

    // ================================================================ running it
    void SceRestart()
    {
        SceStopVoices(); _sceSim = 0; _sceDid = 0; _sceRnd = new Random(500 + _sceShot); _sceSnap = true; _sceFrames.Clear(); _sceLampSet.Clear(); _sceHits.Clear(); _sceBroken.Clear(); _sceSaid.Clear(); _sceSpoken.Clear(); _sceKilled = 0; _sceWaits.Clear(); _sceDo.Clear(); SceTextClear(); foreach (var (n, _) in _sceBits) if (IsInstanceValid(n)) n.QueueFree(); _sceBits.Clear();
        if (_sceS == null) return; foreach (var a in _sceS.Do) if (a.When.Length > 0) _sceWaits.Add((a, -1f)); else for (int i = 0; i < Math.Clamp(a.Times, 1, 200); i++) _sceDo.Add((a.At + i * a.Every, a, i)); _sceDo.Sort((a, b) => a.at.CompareTo(b.at));
        foreach (var t in _sceThings) { t.Gone = t.Falling = false; t.Vel = default; t.N.Visible = true; } foreach (var c in _sceCars) { c.Broken = false; if (c.N != null) c.N.Visible = true; }
        foreach (var z in _sceZoms) if (z.Av?.Root != null && IsInstanceValid(z.Av.Root)) { z.Av.Root.Visible = false; if (!_sceActors.TryGetValue(z.Av.Suit, out var l)) _sceActors[z.Av.Suit] = l = new(); l.Add(z.Av); } _sceZoms.Clear();
        foreach (var m in _sceMen)
        {
            var a = m.A; m.Placed = m.Dead = m.Gone = m.Aims = false; m.Next = 0; m.Lips = null; m.Saying = null; m.LookY = m.LookP = 0; m.Eyes = m.Dart = default; m.BlinkAt = 0.5f + _sceRnd.NextSingle() * 2.5f; m.DartAt = 0; m.FloorAt = new(1e9f, 0, 0); m.Pts = null; m.Gun = a.Gun.Length > 0 ? a.Gun : m.C?.Gun ?? ""; m.Yaw = _sceYaw; void Take<T>(List<T> to, List<T> from, Func<T, float> at) { to.Clear(); to.AddRange(from.OrderBy(at)); }
            Take(m.Feel, a.Feel, x => x.At); Take(m.Look, a.Look, x => x.At); Take(m.Body, a.Body, x => x.At); Take(m.Shoot, a.Shoot, x => x.At);
        }
    }

    /// <summary>Shows the shot at this second.</summary>
    void SceSeek(float t) { _sceT = Mathf.Clamp(t, 0f, Mathf.Max(0.05f, (float)SceN(SceShot, "seconds", 10))); if (_sceT < _sceSim || _sceT > _sceSim + 0.5f) SceStopVoices(); _sceLine?.QueueRedraw(); }
    void ScePlayPause()
    {
        if (_scePlaying) { _scePlaying = false; SceStopVoices(); } else { if (world == null) { SceSay("Open a map first: the scene plays on it.", true); return; } if (_sceT >= SceN(SceShot, "seconds", 10) - 0.05) _sceT = 0; _scePlaying = true; if (_sceSim > _sceT) _sceBuilt = _sceBuilt == _sceShot ? _sceBuilt : -1; SceVoicesOn(); } if (_scePlayBtn != null) _scePlayBtn.Text = _scePlaying ? "⏸ Pause" : "▶ Play";
    }
    void SceHide() { if (_scePlaying) ScePlayPause(); if (_sceCamBox != null) _sceCamBox.ButtonPressed = false; SceCamera(false); _scePick = null; _scePathNode = null; if (_sceRoot != null && IsInstanceValid(_sceRoot)) _sceRoot.Visible = false; if (_sceViz != null && IsInstanceValid(_sceViz)) _sceViz.Visible = false; SceTextClear(); if (_sceLayer != null) _sceLayer.Visible = false; }

    void SceTick()
    {
        if (_sceWin == null || !IsInstanceValid(_sceWin) || !_sceWin.Visible || _sce == null) return; float dt = Mathf.Min((float)GetProcessDeltaTime(), 0.25f); ulong now = Time.GetTicksMsec();
        try
        {
            if (_sceCompileAt != 0 && now >= _sceCompileAt && !_sceDragging) SceCompile(); if (_sceUndoDue != 0 && now >= _sceUndoDue && !_sceDragging) { SceUndoTake(); SceBarFill(); }
            if (_playMode || _busyExclusive || StartMenuVisible) { if (_sceRoot != null && IsInstanceValid(_sceRoot)) _sceRoot.Visible = false; if (_scePlaying) ScePlayPause(); return; }
            if (_sceRoot != null && IsInstanceValid(_sceRoot)) _sceRoot.Visible = true; if (_sceBuilt != _sceShot) SceBuildShot(); float len = (float)SceN(SceShot, "seconds", 10);
            if (_scePlaying)
            {
                _sceT += dt; if (_sceT >= len) { if (_sceAllBox.ButtonPressed && _sceShot + 1 < SceShots().Count) { SceStopVoices(false); _sceShot++; _sceT = 0; _sceShotPick.Selected = _sceShot; SceBuildShot(); } else if (_sceAllBox.ButtonPressed) { _sceT = len; ScePlayPause(); } else { _sceT = 0; SceRestart(); } }
                _sceLine?.QueueRedraw();
            }
            _sceTimeLbl.Text = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_sceT:0.00} / {len:0.0} s"); if (_sceS == null || world == null) { SceVizTick(); return; }
            if (_sceT < _sceSim - 1e-4f) SceRestart(); bool jump = _sceT - _sceSim > 0.4f; while (_sceT - _sceSim > 0.12f) SceStep(0.1f, true); SceStep(Mathf.Max(0f, _sceT - _sceSim), !_scePlaying || jump); if (jump && _scePlaying) SceVoicesOn();
            SceShow(dt, jump); SceVizTick();
        }
        catch (Exception e) { if (_sceErr != e.Message) { _sceErr = e.Message; GD.PrintErr("[scene] " + e); SceSay("The preview stopped at: " + e.Message, true); } }
    }
    string _sceErr;

    // One step of the shot's clock: where all are, what happens. quiet: running up to a second that was asked for, without sounds and sparks.
    void SceStep(float dt, bool quiet)
    {
        _sceSim += dt; float t = _sceSim * _sceS.Speed, sdt = dt * _sceS.Speed; foreach (var c in _sceCars) SceCarAt(c, t); SceThingsAt(t, sdt); foreach (var m in _sceMen) SceManAt(m, t, dt, quiet); if (_sceS.Zombies != null) SceZombies(_sceS.Zombies, t, sdt);
        for (int i = 0; i < _sceSpoken.Count; i++) if (_sceSim >= _sceSpoken[i].at) { _sceSaid.Add(_sceSpoken[i].who); _sceSpoken.RemoveAt(i--); }
        while (_sceDid < _sceDo.Count && _sceDo[_sceDid].at <= _sceSim) { var x = _sceDo[_sceDid++]; SceAct(x.a, quiet); }
        for (int i = 0; i < _sceWaits.Count; i++) { var (a, at) = _sceWaits[i]; if (at < 0) { if (!SceWhen(a.When)) continue; at = _sceSim + Mathf.Max(0f, a.At); _sceWaits[i] = (a, at); } if (_sceSim < at) continue; _sceWaits.RemoveAt(i--); for (int k = 0; k < Math.Clamp(a.Times, 1, 200); k++) _sceDo.Add((_sceSim + k * a.Every, a, k)); _sceDo.Sort(_sceDid, _sceDo.Count - _sceDid, Comparer<(float at, CutAct a, int nth)>.Create((x, y) => x.at.CompareTo(y.at))); }
    }
    bool SceWhen(string when)
    {
        var w = when.Split(':'); string a = w.Length > 1 ? w[1] : ""; float N(int i, float d) => w.Length > i && float.TryParse(w[i], System.Globalization.CultureInfo.InvariantCulture, out float x) ? x : d;
        return w[0] switch { "dead" => _sceMen.Any(m => m.A.Who == a) && _sceMen.Where(m => m.A.Who == a).All(m => m.Dead || m.Gone), "broken" => _sceBroken.Contains(a), "hit" => _sceHits.GetValueOrDefault(a) >= Math.Max(1, (int)N(2, 1)), "said" => _sceSaid.Contains(a), "zombies" => _sceKilled >= N(1, 1), "near" => w.Length > 3 && SceFrame(a, out var p) && SceFrame(w[2], out var q) && p.Origin.DistanceTo(q.Origin) <= N(3, 3), _ => false };
    }

    // ---------------------------------------------------------------- paths
    static Vector3 SceCurve(Vector3[] pts, float[][] keys, float t)
    {
        int n = pts.Length; if (n == 0) return Vector3.Zero; if (n == 1 || t <= keys[0][0]) return pts[0]; if (t >= keys[n - 1][0]) return pts[n - 1];
        int i = 0; while (i + 2 < n && keys[i + 1][0] <= t) i++; float a = keys[i][0], b = keys[i + 1][0], k = b > a ? (t - a) / (b - a) : 1f; if (n == 2) k = Mathf.SmoothStep(0, 1, k);
        Vector3 p1 = pts[i], p2 = pts[i + 1], m1 = i > 0 ? (p2 - pts[i - 1]) / Mathf.Max(0.01f, b - keys[i - 1][0]) * (b - a) : (p2 - p1) * 0.6f, m2 = i + 2 < n ? (pts[i + 2] - p1) / Mathf.Max(0.01f, keys[i + 2][0] - a) * (b - a) : (p2 - p1) * 0.6f; float k2 = k * k, k3 = k2 * k;
        return p1 * (2 * k3 - 3 * k2 + 1) + m1 * (k3 - 2 * k2 + k) + p2 * (-2 * k3 + 3 * k2) + m2 * (k3 - k2);
    }
    static (int i, int j, float k) SceBetween(float[][] p, float t) { int i = 0; while (i + 1 < p.Length && p[i + 1][0] <= t) i++; int j = Math.Min(i + 1, p.Length - 1); return (i, j, p[j][0] > p[i][0] ? Mathf.Clamp((t - p[i][0]) / (p[j][0] - p[i][0]), 0f, 1f) : 0f); }
    static float SceUpOf(float[] q) => q.Length > 3 ? q[3] : 0f;
    Vector3 SceWalk(float[][] path, float t, bool ground, out float up)
    {
        var (i, j, k) = SceBetween(path, t); var a = path[i]; var b = path[j]; up = Mathf.Lerp(SceUpOf(a), SceUpOf(b), k); return ground ? SceTo(Mathf.Lerp(a[1], b[1], k), Mathf.Lerp(a[2], b[2], k), up) : SceTo(a[1], a[2], SceUpOf(a)).Lerp(SceTo(b[1], b[2], SceUpOf(b)), k);
    }
    static Vector3 SceTurnKeys(float[][] keys, float t) { var (i, j, k) = SceBetween(keys, t); k = Mathf.SmoothStep(0f, 1f, k); float V(float[] q, int n) => q.Length > n ? q[n] : 0f; return new Vector3(Mathf.Lerp(V(keys[i], 1), V(keys[j], 1), k), Mathf.Lerp(V(keys[i], 2), V(keys[j], 2), k), Mathf.Lerp(V(keys[i], 3), V(keys[j], 3), k)); }
    static Basis SceTurned(float deg, float up, float lean) => new Basis(Vector3.Up, -Mathf.DegToRad(deg)) * new Basis(Vector3.Right, Mathf.DegToRad(up)) * new Basis(Vector3.Back, -Mathf.DegToRad(lean));

    bool SceFrame(string name, out Transform3D at) { if (_sceFrames.TryGetValue(name, out at)) return true; if (SceManOf(name) is { Placed: true } m) { at = new Transform3D(new Basis(Vector3.Up, m.Yaw), m.At); return true; } at = Transform3D.Identity; return false; }
    SceMan SceManOf(string name) { SceMan any = null; float t = _sceS != null ? _sceSim * _sceS.Speed : 0; foreach (var m in _sceMen) if (m.A.Who == name) { if (!m.Gone && t >= m.A.From && t <= m.A.Until) return m; any ??= m; } return any; }
    Vector3? SceTarget(string name, string bone = "")
    {
        if (name == "camera") return SceCamAt(_sceSim, out var at, out _, out _, out _) ? at : _cam?.GlobalPosition; if (name == "zombies") return _sceZoms.Where(z => z.Dead < 0).Select(z => (Vector3?)(z.At + Vector3.Up * 1.25f)).FirstOrDefault(); if (name.StartsWith("who:")) name = name[4..];
        if (SceManOf(name) is { Placed: true } m) return (m.Av.Root.Visible && !_sceSnap ? SceBone(m.Av, bone.Length > 0 ? bone : "head")?.Origin : null) ?? m.At + Vector3.Up * 1.55f; if (_sceThings.FirstOrDefault(o => o.P.Name == name && !o.Gone) is { } t) { SceSolid(t); return t.At * t.Box.GetCenter(); } return _sceFrames.TryGetValue(name, out var f) ? f.Origin + f.Basis.Y.Normalized() * 0.9f : null;
    }

    // ---------------------------------------------------------------- machines, scenery
    void SceCarAt(SceCar c, float t)
    {
        var m = c.M; bool there = t >= m.From && t <= m.Until && !c.Broken; if (c.N != null && c.N.Visible != there) c.N.Visible = there; if (!there) { if (m.Name.Length > 0) _sceFrames.Remove(m.Name); return; }
        Vector3 Key(float[] k) { var q = SceTo(k[1], k[2], SceUpOf(k)); if (m.Level) q.Y = _sceStage.Y + SceUpOf(k); return q; } bool air = m.Type is "plane" or "chinook" or "airdrop" || m.Type.EndsWith("heli") || m.Type.EndsWith("copter"); var pts = m.Smooth || m.Type == "plane" ? m.Path.Select(Key).ToArray() : null;
        Vector3 P(float u) { if (pts != null) return SceCurve(pts, m.Path, u); var q = SceWalk(m.Path, u, !m.Level && !air, out float up); if (m.Level) q.Y = _sceStage.Y + up; return q; }
        var at = P(t); var way = P(t + 0.35f) - P(t - 0.35f); bool goes = way.Length() > 0.05f; float yaw = goes ? SceYawOf(way) : _sceYaw; var was = P(t - 0.7f); float bend = goes && at.DistanceTo(was) > 0.01f ? Mathf.AngleDifference(SceYawOf(at - was), yaw) : 0, roll = 0, nose = 0;
        if (m.Type == "plane") { nose = goes ? Mathf.Atan2(way.Y, new Vector2(way.X, way.Z).Length()) : 0; roll = Mathf.Clamp(bend * 0.9f, -0.5f, 0.5f); } else if (m.Type is "chinook" or "patrol_heli" or "minicopter" or "scrap_heli") { roll = Mathf.Clamp(bend * 0.7f, -0.45f, 0.45f); nose = -Mathf.Min(0.2f, way.Length() / 0.7f * 0.008f); }
        if (m.Turns.Length > 0) { var k = SceTurnKeys(m.Turns, t); yaw = _sceYaw - Mathf.DegToRad(k.X); nose = Mathf.DegToRad(k.Y); roll = -Mathf.DegToRad(k.Z); } var x = new Transform3D(new Basis(Vector3.Up, yaw) * new Basis(Vector3.Right, nose) * new Basis(Vector3.Back, roll), at); if (c.N != null) c.N.GlobalTransform = x; if (m.Name.Length > 0) _sceFrames[m.Name] = x;
    }
    void SceThingsAt(float t, float dt)
    {
        foreach (var o in _sceThings)
        {
            var p = o.P; bool there = !o.Gone && _sceSim >= p.From && _sceSim <= p.Until; if (o.N.Visible != there) o.N.Visible = there; if (!there) continue;
            if (o.Falling) { if (dt > 0) { o.Vel += Vector3.Down * 9.8f * dt; var to = o.At.Origin + o.Vel * dt; float g = SceGround(to.X, to.Z); if (to.Y <= g) { to.Y = g; o.Vel = default; } o.At = new Transform3D(o.Vel.LengthSquared() > 0 ? new Basis(Vector3.Right, dt * 0.7f) * o.At.Basis : o.At.Basis, to); o.N.GlobalTransform = o.At; } if (p.Name.Length > 0) _sceFrames[p.Name] = o.At; continue; }
            var turn = p.Turns.Length > 0 ? SceTurnKeys(p.Turns, t) : p.Turn.Length > 0 ? new Vector3(p.Turn[0], p.Turn.Length > 1 ? p.Turn[1] : 0, p.Turn.Length > 2 ? p.Turn[2] : 0) : Vector3.Zero; turn.X += p.Spin * t; var own = SceTurned(turn.X, turn.Y, turn.Z); Transform3D at;
            if (p.On.Length > 0) { var place = p.Path.Length > 0 ? SceCurve(p.Path.Select(k => SceIn(k, 1)).ToArray(), p.Path, t) : SceIn(p.At); if (p.Bone.Length > 0 && SceManOf(p.On) is { } man && SceBone(man.Av, p.Bone) is { } bone) at = bone * new Transform3D(own, place); else { if (!SceFrame(p.On, out var f)) continue; at = f * new Transform3D(own, place); } }
            else { Vector3 pos; if (p.Path.Length > 0) { var pts = p.Path.Select(k => SceTo(k[1] + o.Off.X, k[2] + o.Off.Y, SceUpOf(k) + o.Off.Z)).ToArray(); if (p.Smooth) pos = SceCurve(pts, p.Path, t); else { var (i, j, k) = SceBetween(p.Path, t); pos = pts[i].Lerp(pts[j], k); } } else pos = SceTo(p.At[0] + o.Off.X, (p.At.Length > 1 ? p.At[1] : 0) + o.Off.Y, (p.At.Length > 2 ? p.At[2] : 0) + o.Off.Z); at = new Transform3D(new Basis(Vector3.Up, _sceYaw) * own, pos); }
            if (at != o.At) { o.At = at; o.N.GlobalTransform = at; } if (p.Name.Length > 0) _sceFrames[p.Name] = at;
        }
    }
    void SceSolid(SceThing o)
    {
        if (o.Solid != null) return; o.Solid = new(); var inv = o.N.GlobalTransform.AffineInverse(); bool any = false; foreach (var mi in o.N.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>()) { if (mi.Mesh == null || mi.VisibilityRangeBegin > 0.01f) continue; var box = inv * mi.GlobalTransform * mi.GetAabb(); o.Box = any ? o.Box.Merge(box) : box; any = true; if (mi.Mesh.GenerateTriangleMesh() is { } tm) o.Solid.Add((mi, tm)); }
    }
    /// <summary>What is solid along a line: the scenery and the map.</summary>
    bool SceRay(Vector3 from, Vector3 to, out Vector3 hit, out string thing)
    {
        hit = to; thing = null; bool any = false; float len = from.DistanceTo(to); if (len < 0.01f) return false; if (BpRaySolid(from, (to - from) / len, len, out _, out var h, out _, out _, out _, -1)) { hit = h; any = true; }
        foreach (var o in _sceThings) { if (o.Gone || !o.P.Solid) continue; SceSolid(o); if (!(o.At * o.Box).Grow(0.05f).IntersectsSegment(from, hit) && !(o.At * o.Box).HasPoint(from)) continue; foreach (var (n, m) in o.Solid) { var inv = n.GlobalTransform.AffineInverse(); var r = m.IntersectSegment(inv * from, inv * hit); if (r.Count == 0) continue; hit = n.GlobalTransform * r["position"].AsVector3(); thing = o.P.Name; any = true; } } return any;
    }
    float SceFloor(SceMan m, float x, float z, float near)
    {
        if (new Vector2(m.FloorAt.X, m.FloorAt.Z).DistanceTo(new Vector2(x, z)) < 0.03f && Mathf.Abs(m.FloorAt.Y - near) < 0.03f) return m.FloorY; m.FloorAt = new Vector3(x, near, z); m.FloorY = SceRay(new Vector3(x, near + 0.9f, z), new Vector3(x, Mathf.Min(near - 60f, SceGround(x, z) - 1f), z), out var h, out _) ? h.Y : SceGround(x, z); return m.FloorY;
    }

    // ---------------------------------------------------------------- people
    CutShoot SceShootNow(SceMan m) { CutShoot now = null; foreach (var x in m.Shoot) if (_sceSim >= x.At && _sceSim < x.Until) now = x; return now; }
    void SceManAt(SceMan m, float t, float dt, bool quiet)
    {
        var a = m.A; bool there = !m.Gone && t >= a.From && t <= a.Until && a.Path.Length + a.Seat.Length > 0; if (m.Av.Root.Visible != there) m.Av.Root.Visible = there; if (!there || m.Dead) return; bool air = a.Mode is "fall" or "chute"; m.Seated = false; bool In(float[][] spans) => spans.Any(f => f.Length > 1 && _sceSim >= f[0] && _sceSim < f[1]); var shoot = SceShootNow(m); m.AimAt = default; m.Aims = false; Vector3 at; bool moves = false; Vector3 way = default; float want;
        if (a.Seat.Length > 0)
        {
            if (!_sceFrames.TryGetValue(a.Seat, out var f)) { m.Av.Root.Visible = false; return; } var seats = SceneWords.Machines.FirstOrDefault(x => x.type == _sceCars.FirstOrDefault(c => c.M.Name == a.Seat)?.M.Type).seats; var seat = seats is { Length: > 0 } ? seats[Math.Clamp(a.SeatNo, 0, seats.Length - 1)] : new SceneWords.Seat(new(0, 0.6f, 0), "3p_sit_generic", 0f);
            m.Sit = seat.Clip.Length > 0 ? seat.Clip : "3p_sit_generic"; m.Seated = true; var x = f * new Transform3D(new Basis(Vector3.Up, seat.Yaw), new Vector3(seat.Pos.X, seat.Pos.Y, seat.Pos.Z)); at = x.Origin; want = x.Basis.GetEuler().Y; m.Av.Root.GlobalTransform = x; m.At = at; m.Yaw = want; m.Placed = true; m.Speed = 0;
        }
        else
        {
            Vector3 Way(float q, out float up)
            {
                if (a.On.Length > 0 && SceFrame(a.On, out var fr)) { up = 0; var pts = a.Path.Select(k => SceIn(k, 1)).ToArray(); var (i, j, k2) = SceBetween(a.Path, q); return fr.Orthonormalized() * (a.Smooth ? SceCurve(pts, a.Path, q) : pts[i].Lerp(pts[j], k2)); } if (a.Smooth) { m.Pts ??= a.Path.Select(k => SceTo(k[1], k[2], SceUpOf(k))).ToArray(); SceWalk(a.Path, q, true, out up); return SceCurve(m.Pts, a.Path, q); } return SceWalk(a.Path, q, !air, out up);
            }
            if (a.On.Length > 0 && !SceFrame(a.On, out _)) return; at = Way(t, out float u) + m.Off; if (!air && a.On.Length == 0) { if (a.Stand) at.Y = SceFloor(m, at.X, at.Z, SceLevel(at.X, at.Z) + u); else if (_sceUp != "ground") { if (!a.Smooth) at.Y = SceLevel(at.X, at.Z) + u; } else at.Y = SceGround(at.X, at.Z) + u; }
            way = Way(t + 0.25f, out _) + m.Off - at; way.Y = 0; moves = way.Length() > 0.05f; if (!m.Placed) m.Yaw = _sceYaw; m.At = at; want = m.Yaw; m.Speed = moves ? way.Length() / 0.25f : 0;
        }
        bool fire = In(a.Fire); m.Crouch = In(a.Crouch) || In(a.Prone); Vector3 aim = default; SceMan foe = null; SceZom prey = null; string thing = null; string on = shoot != null ? shoot.To : a.Aim.StartsWith("who:") ? a.Aim[4..] : a.Aim;
        if (shoot != null) fire = true; if (on == "zombies") { prey = _sceZoms.Where(z => z.Dead < 0).OrderBy(z => z.At.DistanceTo(at)).FirstOrDefault(); if (prey != null) { aim = prey.At + Vector3.Up * 1.25f; m.Aims = true; } } else if (on.Length > 0) { foe = _sceMen.Where(o => o.A.Who == on && !o.Dead && !o.Gone && o != m).OrderBy(o => o.At.DistanceTo(at)).FirstOrDefault(); if (foe != null) { aim = foe.At + Vector3.Up * 1.2f; m.Aims = true; } else if (!_sceBroken.Contains(on) && !_sceMen.Any(o => o.A.Who == on) && SceTarget(on) is { } q) { aim = q; m.Aims = true; thing = on == "camera" ? null : on; } } else if (shoot != null && shoot.Where.Length >= 2) { aim = SceTo(shoot.Where); m.Aims = true; }
        bool gunUp = m.Aims; if (!m.Aims && a.Face.Length >= 2 && !(moves && !fire)) { aim = SceTo(a.Face[0], a.Face[1], a.Face.Length > 2 ? a.Face[2] : 1.2f); m.Aims = true; } m.Pitch = 0;
        if (m.Aims) { var d = aim - (at + Vector3.Up * 1.6f); if (!m.Seated) want = SceYawOf(d); m.Pitch = Mathf.Atan2(d.Y, new Vector2(d.X, d.Z).Length()); m.AimAt = aim; } else if (moves) want = SceYawOf(way); if (!m.Seated && a.Turns.Length > 0 && shoot == null) want = _sceYaw - Mathf.DegToRad(SceTurnKeys(a.Turns, t).X); m.Aims = gunUp && m.Gun.Length > 0 && (a.Fire.Length > 0 || shoot != null);
        if (SceLookAt(m, out float hs, out float lw) is { } seen && hs > 0) { var d = seen - (at + Vector3.Up * 1.6f); if (d.LengthSquared() > 0.01f) { float k = _sceSim < 0.02f ? 1f : 1f - Mathf.Exp(-dt * 8f); m.LookY = Mathf.Lerp(m.LookY, Mathf.Clamp(Mathf.AngleDifference(m.Yaw, SceYawOf(d)), -1.25f, 1.25f) * hs * lw, k); m.LookP = Mathf.Lerp(m.LookP, Mathf.Clamp(Mathf.Atan2(d.Y, new Vector2(d.X, d.Z).Length()), -0.78f, 0.78f) * hs * lw, k); } } else { float k = 1f - Mathf.Exp(-dt * 6f); m.LookY = Mathf.Lerp(m.LookY, 0, k); m.LookP = Mathf.Lerp(m.LookP, 0, k); }
        if (!m.Seated) { m.Yaw = !m.Placed || _sceSim < 0.02f ? want : m.Yaw + Mathf.AngleDifference(m.Yaw, want) * (1f - Mathf.Exp(-dt * 9f)); m.Placed = true; m.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, m.Yaw), at); }
        if (!fire || !gunUp || m.Gun.Length == 0 || _sceSim < m.Next) return; if (shoot is not { Every: > 0 } && Mathf.Sin(_sceSim * 1.9f + m.Phase) < -0.72f) { m.Next = _sceSim + 0.05f; return; } float every = shoot is { Every: > 0 } ? shoot.Every : SceEvery(m.Gun); m.Next = Mathf.Max(m.Next + every, _sceSim - every); float hits = shoot?.Hits ?? 0.7f, kills = shoot?.Kills ?? a.Kills; bool hit = _sceRnd.NextSingle() < hits; var eye = at + Vector3.Up * (m.Crouch ? 1.1f : 1.6f);
        var to2 = hit ? aim : aim + new Vector3(_sceRnd.NextSingle() * 2 - 1, _sceRnd.NextSingle(), _sceRnd.NextSingle() * 2 - 1) * Mathf.Min(1.5f, eye.DistanceTo(aim) * 0.06f); if (!hit) to2 = eye + (to2 - eye).Normalized() * 80f; if (!quiet) SceShotSeen(m, eye, to2); if (!hit) return;
        if (foe != null) { _sceHits[foe.A.Who] = _sceHits.GetValueOrDefault(foe.A.Who) + 1; if (_sceRnd.NextSingle() < kills) SceKill(foe); } else if (prey != null) { if (_sceRnd.NextSingle() < kills) { prey.Dead = _sceSim; _sceKilled++; } }
        else if (thing != null) { _sceHits[thing] = _sceHits.GetValueOrDefault(thing) + 1; int most = _sceThings.FirstOrDefault(o => o.P.Name == thing)?.P.Hits ?? _sceCars.FirstOrDefault(c => c.M.Name == thing)?.M.Hits ?? 0; if (most > 0 && _sceHits[thing] >= most) SceBreak(thing, _sceThings.FirstOrDefault(o => o.P.Name == thing)?.P.Breaks ?? "boom", quiet); }
    }
    void SceKill(SceMan m) { if (m.Dead) return; m.Dead = true; m.DeadAt = _sceSim; m.Aims = false; if (m.Voice != null) SceHush(m); m.Lips = null; }
    Vector3? SceLookAt(SceMan m, out float head, out float w) { head = 0; w = 0; CutLook l = null; foreach (var x in m.Look) if (x.At <= _sceSim) l = x; if (l == null || l.To.Length == 0 && l.Where.Length < 2) return null; head = l.Head; w = Mathf.Clamp((_sceSim - l.At) / Mathf.Max(0.05f, l.Secs), 0f, 1f); return l.To.Length > 0 ? SceTarget(l.To) : SceTo(l.Where[0], l.Where[1], l.Where.Length > 2 ? l.Where[2] : 1.6f); }
    void SceBreak(string name, string how, bool quiet)
    {
        if (!_sceBroken.Add(name)) return; foreach (var o in _sceThings.Where(o => o.P.Name == name && !o.Gone)) { if (how == "fall") { o.Falling = true; o.Vel = Vector3.Up; continue; } SceSolid(o); o.Gone = true; o.N.Visible = false; if (how != "vanish" && !quiet) SceBoom(o.At * o.Box.GetCenter(), Mathf.Clamp(o.Box.Size.Length() * 0.6f, 3f, 14f)); }
        foreach (var c in _sceCars.Where(c => c.M.Name == name)) { c.Broken = true; if (_sceFrames.TryGetValue(name, out var f) && how != "vanish" && !quiet) SceBoom(f.Origin, 7f); foreach (var m in _sceMen.Where(m => m.A.Seat == name)) SceKill(m); }
    }

    // ---------------------------------------------------------------- zombies: up to a dozen stand for the horde
    void SceZombies(CutZombies h, float t, float dt)
    {
        var goal = h.Goal.Length > 1 ? SceTo(h.Goal[0], h.Goal[1]) : SceTo(0, 0); if (h.Who.Length > 0 && SceManOf(h.Who) is { Placed: true } hunted) goal = hunted.At; int most = Math.Min(12, h.Count); if (t >= h.From && t <= h.Until) while (_sceZoms.Count(z => z.Dead < 0) < most && _sceZoms.Count < 40 && (h.Refill || _sceZoms.Count < most))
        {
            float R(float a, float b) => a + (b - a) * _sceRnd.NextSingle(); float ang = _sceYaw - Mathf.DegToRad(h.Way + R(-0.5f, 0.5f) * h.Wide), r = t < h.From + 0.3f ? R(h.Near, h.Far) : R(h.Far * 0.85f, h.Far * 1.1f); ItemCatalog(); var o = new Outfit { Seed = 76561198000000000UL + (ulong)_sceZoms.Count * 7919, Female = _sceZoms.Count % 3 == 0 }; foreach (var n in new[] { "burlap.shirt", "burlap.trousers" }) if (_itemByShort != null && _itemByShort.TryGetValue(n, out var d)) o.Wear.Add((d.Id, 0));
            var p = goal + new Vector3(-Mathf.Sin(ang), 0, -Mathf.Cos(ang)) * r; p.Y = _sceUp == "ground" ? SceGround(p.X, p.Z) : goal.Y; _sceZoms.Add(new SceZom { Av = SceAvatar(o), At = p, Speed = R(h.Speed[0], h.Speed[^1]), Side = R(-1, 1) });
        }
        foreach (var z in _sceZoms)
        {
            z.Av.Root.Visible = z.Dead < 0 || _sceSim - z.Dead < 9; if (z.Dead < 0) { var d = goal - z.At; d.Y = 0; float l = d.Length(); if (l > 0.01f) z.Yaw = SceYawOf(d); z.There = l < h.Stop * (0.8f + 0.3f * Mathf.Abs(z.Side)); if (!z.There) { var side = new Vector3(-d.Z, 0, d.X) / l * (Mathf.Sin(t * 0.8f + z.Side * 9f) * 0.25f + z.Side * 0.2f); z.At += (d / l + side) * z.Speed * dt; z.At.Y = _sceUp == "ground" ? SceGround(z.At.X, z.At.Z) : goal.Y; } }
        }
    }

    // ================================================================ what happens
    void SceAct(CutAct a, bool quiet)
    {
        IEnumerable<SceMan> Who() => SceManOf(a.Who) is { } one ? _sceMen.Where(m => ReferenceEquals(m.A, one.A)) : Enumerable.Empty<SceMan>(); Vector3 at; if (a.On.Length > 0 && a.What is not ("finisher" or "caught") && SceFrame(a.On, out var fr)) at = fr.Orthonormalized() * SceIn(a.HasWhere ? a.Where : new float[3]); else { at = SceTo(a.Where); if (a.Spread > 0) { float up = a.Where.Length > 2 ? a.Where[2] : 0; at += new Vector3(_sceRnd.NextSingle() * 2 - 1, 0, _sceRnd.NextSingle() * 2 - 1) * a.Spread; at.Y = SceLevel(at.X, at.Z) + up; } }
        switch (a.What)
        {
            case "say": if (SceManOf(a.Who) is { } sp) SceTalk(sp, a, quiet); else if (Scene.CutWords.OffScreen(a)) SceTalkOff(a, quiet); else if (a.Text.Length > 0 && a.About != "no subtitle") SceLineOf(a.Text, SceVoice(a.Item, a.Text, a.Secs == 3f ? 0f : a.Secs).lips.Seconds + 0.6f); break;
            case "shoot": foreach (var m in Who()) m.Shoot.Add(new CutShoot { At = _sceSim, Until = a.Secs == 3f ? 1e6f : _sceSim + a.Secs, To = a.On, Where = a.On.Length == 0 ? a.Where : Array.Empty<float>(), Hits = a.Reach is > 0 and <= 1 ? a.Reach : 0.7f, Kills = a.Power >= 1f ? 0.15f : a.Power }); break;
            case "stop": foreach (var m in Who()) { foreach (var x in m.Shoot) if (x.Until > _sceSim && x.At <= _sceSim) m.Shoot.Remove(x); break; } foreach (var m in Who()) { m.Shoot.RemoveAll(x => x.At <= _sceSim); SceHush(m); m.Lips = null; } break;
            case "hold": foreach (var m in Who()) m.Gun = a.Item; break; case "feel": foreach (var m in Who()) m.Feel.Add(new CutFeel { At = _sceSim, How = a.How.Length > 0 ? a.How : "neutral", Power = a.Power }); break;
            case "look": foreach (var m in Who()) m.Look.Add(new CutLook { At = _sceSim, To = a.On, Where = a.On.Length == 0 && a.HasWhere ? a.Where : Array.Empty<float>() }); break; case "move": foreach (var m in Who()) m.Body.Add(new CutBody { At = _sceSim, Clip = a.Item, Secs = a.Secs == 3f ? 0f : a.Secs, Full = a.How == "full", Speed = a.Power }); break;
            case "break": SceBreak(a.On, a.How.Length > 0 ? a.How : "boom", quiet); break; case "light": _sceLampSet[a.On] = (a.Power, a.Text.Length > 0 ? SceCol(a.Text, Colors.White) : null); break;
            case "kill": foreach (var m in Who().ToList()) SceKill(m); break; case "caught": foreach (var m in Who().ToList()) SceKill(m); break; case "finisher": if (SceManOf(a.On) is { } v) SceKill(v); break; case "remove": foreach (var m in Who()) m.Gone = true; break; case "kill_zombies": foreach (var z in _sceZoms) if (z.Dead < 0 && z.At.DistanceTo(at) < a.Reach) { z.Dead = _sceSim; _sceKilled++; } break;
            case "boom" or "rocket" or "throw" or "blast_house": if (a.How != "spare" && a.What != "blast_house") { foreach (var m in _sceMen) if (m.Placed && !m.Dead && !m.Seated && m.At.DistanceTo(at) < a.Reach * 0.75f && a.What != "throw") SceKill(m); foreach (var z in _sceZoms) if (z.Dead < 0 && z.At.DistanceTo(at) < a.Reach) { z.Dead = _sceSim; _sceKilled++; } } if (a.What == "throw" && a.On.Length > 0 && SceTarget(a.On) is { } tt) at = tt; if (!quiet) SceBoom(at, a.Reach); break;
            case "title": _sceTitle = (a.Text, a.About, _sceSim, a.Secs); break; case "text": SceLineOf(a.Text, a.Secs); break; case "black": _sceBlackTo = _sceSim + a.Secs; break; case "flash": _sceFlash = (_sceSim, a.Power, SceCol(a.Text, Colors.White)); break; case "shake": _sceShake = (_sceSim, Mathf.Min(1f, a.Power)); break;
            case "hour": if (_sceCam) { _timeOfDay = a.Power; ApplyTimeOfDay(); } break; case "weather": if (_sceCam) { _weather = SceWeather(a.How, _weather); ApplyTimeOfDay(); } break; case "music": if (!quiet) SceListen(a.Item, a.Power); break;
            case "fire" or "smoke": SceBit(ScePuffs(a.What == "fire", a.What == "fire" ? Mathf.Sqrt(Mathf.Max(0.1f, a.Power)) : a.Power * 1.5f, a.Text), at, a.Secs == 3f ? 1e6f : a.Secs); break;
            case "effect": if (!quiet) SceFx(a.Item, at, _sceYaw - Mathf.DegToRad(a.Yaw)); break;
            case "house": SceBit(SceBoxNode($"house {a.Size[0]}×{(a.Size.Length > 1 ? a.Size[1] : 1)}, {(a.Size.Length > 2 ? a.Size[2] : 1)} floors, {a.Grade}", new Vector3(a.Size[0] * 3f, (a.Size.Length > 2 ? a.Size[2] : 1) * 3f, (a.Size.Length > 1 ? a.Size[1] : 1) * 3f)), at, 1e6f); break;
            case "put": SceBit(SceTake("p:" + a.Item, () => ScePrefabModel(ScePrefab(a.Item + ".deployed") ?? ScePrefab(a.Item.Replace('.', '_') + ".deployed") ?? ScePrefab(a.Item)) ?? SceBoxNode(a.Item, Vector3.One)), at, 1e6f, _sceYaw - Mathf.DegToRad(a.Yaw)); break;
            case "wreck": SceBit(SceTake("m:wreck", () => ScePrefabModel("assets/prefabs/npc/cargo plane/cargo_plane.prefab") ?? SceBoxNode("crashed plane", new Vector3(30, 8, 40))), at, 1e6f, _sceYaw - Mathf.DegToRad(a.Yaw)); break;
            case "extraction" or "zone" or "feast": SceBit(SceBoxNode(a.What, new Vector3(a.Reach, 0.1f, a.Reach)), at, a.What == "zone" ? a.Secs : 1e6f); break;
        }
    }
    static int SceWeather(string w, int def) => w switch { "clear" => 0, "overcast" => 1, "storm" => 2, "fog" => 4, "rain" => 5, _ => def };
    void SceBit(Node3D n, Vector3 at, float secs, float yaw = 0) { if (n == null) return; if (n.GetParent() == null) _sceRoot.AddChild(n); if (n.HasMeta("sc")) n.RemoveMeta("sc"); n.GlobalTransform = new Transform3D(new Basis(Vector3.Up, yaw), at); _sceBits.Add((n, _sceSim + secs)); }
    void SceFx(string prefab, Vector3 at, float yaw) { if (ScePrefab(prefab) is not { } path) return; var go = ResolveDataGo(path); if (go == null) return; Node3D n; try { n = PlacePrefabXf(go, path, Transform3D.Identity); } catch { return; } if (n == null) return; if (n.GetParent() == null) _sceRoot.AddChild(n); n.GlobalTransform = new Transform3D(new Basis(Vector3.Up, yaw), at); _sceBits.Add((n, _sceSim + 6f)); try { FxShotFire(FxShotStart(n, path, false)); } catch (Exception e) { GD.Print($"[scene] effect {path}: {e.Message}"); } }
    void SceBoom(Vector3 at, float reach)
    {
        var n = new Node3D(); var glow = new OmniLight3D { LightColor = new Color(1f, 0.7f, 0.35f), LightEnergy = 12f, OmniRange = reach * 3f }; n.AddChild(glow); var p = ScePuffs(true, reach * 0.45f, ""); if (p is GpuParticles3D g) { g.OneShot = true; g.Explosiveness = 0.95f; } n.AddChild(p); var s = ScePuffs(false, reach * 0.4f, "#3a3632"); if (s is GpuParticles3D g2) { g2.OneShot = true; g2.Explosiveness = 0.8f; } n.AddChild(s); SceBit(n, at, 4f); CreateTween().TweenProperty(glow, "light_energy", 0f, 0.7f); float d = _cam.GlobalPosition.DistanceTo(at); if (d < reach * 8f) _sceShake = (_sceSim, Mathf.Clamp(reach * 1.5f / Mathf.Max(4f, d), 0.1f, 1f));
    }
    static Node3D ScePuffs(bool fire, float size, string colour)
    {
        var c = colour is { Length: > 0 } ? SceCol(colour, Colors.Gray) : fire ? new Color(1f, 0.55f, 0.16f) : new Color(0.5f, 0.5f, 0.5f); var ramp = new Gradient(); ramp.SetColor(0, c with { A = fire ? 0.85f : 0.5f }); ramp.SetColor(1, (fire ? new Color(0.5f, 0.1f, 0.02f) : c) with { A = 0f });
        var soft = new Gradient(); soft.SetColor(0, Colors.White); soft.SetColor(1, new Color(1, 1, 1, 0)); var tex = new GradientTexture2D { Gradient = soft, Fill = GradientTexture2D.FillEnum.Radial, FillFrom = new Vector2(0.5f, 0.5f), FillTo = new Vector2(1f, 0.5f), Width = 64, Height = 64 };
        return new GpuParticles3D { Amount = fire ? 40 : 30, Lifetime = fire ? 0.9f : 3.5f, VisibilityAabb = new Aabb(Vector3.One * -size * 6f, Vector3.One * size * 12f), ProcessMaterial = new ParticleProcessMaterial { EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere, EmissionSphereRadius = size * 0.35f, Direction = Vector3.Up, Spread = 25f, InitialVelocityMin = size * 0.8f, InitialVelocityMax = size * 1.8f, Gravity = Vector3.Zero, ScaleMin = size * 0.5f, ScaleMax = size, ColorRamp = new GradientTexture1D { Gradient = ramp } }, DrawPass1 = new QuadMesh { Size = Vector2.One, Material = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, AlbedoTexture = tex, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BlendMode = fire ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix, BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles, BillboardKeepScale = true } } };
    }
    readonly Dictionary<string, AudioStream> _sceGunSounds = new();
    void SceShotSeen(SceMan m, Vector3 eye, Vector3 to)
    {
        var hand = SceBone(m.Av, "r_prop") ?? SceBone(m.Av, "r_hand"); var d = (to - eye).Normalized(); var from = (hand?.Origin ?? eye) + d * 0.6f; if (SceRay(eye + d * 0.8f, eye + d * Mathf.Min(200f, eye.DistanceTo(to) + 1f), out var hit, out _)) to = hit; float len = from.DistanceTo(to); if (len < 0.3f) return; var n = new Node3D();
        n.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.025f, 0.025f, Mathf.Min(len, 14f)) }, Position = new Vector3(0, 0, -Mathf.Min(len, 14f) / 2f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.85f, 0.45f, 0.75f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha } });
        n.AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.09f, Height = 0.2f, RadialSegments = 8, Rings = 4 }, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(1f, 0.9f, 0.6f) } }); n.AddChild(new OmniLight3D { LightColor = new Color(1f, 0.75f, 0.4f), LightEnergy = 3f, OmniRange = 6f }); _sceRoot.AddChild(n); n.GlobalTransform = new Transform3D(Basis.LookingAt(to - from, Mathf.Abs(d.Y) > 0.99f ? Vector3.Forward : Vector3.Up), from); _sceBits.Add((n, _sceSim + 0.06f));
        if (!_sceGunSounds.TryGetValue("shot", out var st)) _sceGunSounds["shot"] = st = SceCrack(); var au = new AudioStreamPlayer3D { Stream = st, VolumeDb = -4f, UnitSize = 14f, MaxDistance = 400f, PitchScale = 0.9f + _sceRnd.NextSingle() * 0.2f }; _sceRoot.AddChild(au); au.GlobalPosition = from; au.Finished += au.QueueFree; au.Play();
    }
    // A plain crack that stands for every gun here; the game plays the gun's own sound.
    static AudioStream SceCrack() { const int rate = 22050; int n = rate * 35 / 100; var b = new byte[n * 2]; var r = new Random(7); float low = 0; for (int i = 0; i < n; i++) { float t = i / (float)rate, x = r.NextSingle() * 2 - 1; low += (x - low) * 0.12f; short s = (short)(Mathf.Clamp(x * Mathf.Exp(-t * 90f) * 0.8f + low * Mathf.Exp(-t * 14f) * 1.6f, -1f, 1f) * 26000); b[i * 2] = (byte)s; b[i * 2 + 1] = (byte)(s >> 8); } return new AudioStreamWav { Data = b, Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = rate }; }

    // ================================================================ voices and lips
    readonly Dictionary<string, (AudioStream s, LipTrack lips)> _sceVoices = new(); AudioStreamPlayer _sceListen;
    string SceSoundPath(string item) { if (item.Length == 0) return null; if (_sceSounds.TryGetValue(item, out var p) && System.IO.File.Exists(p)) return p; if (System.IO.Path.IsPathRooted(item)) return System.IO.File.Exists(item) ? item : null; if (_sceFile == null) return null; p = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_sceFile) ?? "", item); return System.IO.File.Exists(p) ? p : null; }
    static AudioStream SceLoadSound(string f) { try { return System.IO.Path.GetExtension(f).ToLowerInvariant() switch { ".ogg" => AudioStreamOggVorbis.LoadFromFile(f), ".mp3" => new AudioStreamMP3 { Data = System.IO.File.ReadAllBytes(f) }, ".wav" => AudioStreamWav.LoadFromFile(f), _ => null }; } catch (Exception e) { GD.PrintErr($"[scene] {f}: {e.Message}"); return null; } }
    /// <summary>A sound file as one channel of numbers (whatever it is packed as).</summary>
    static float[] SceSamples(AudioStream s, out int rate) { rate = (int)AudioServer.GetMixRate(); double len = s.GetLength(); var pb = s.InstantiatePlayback(); if (pb == null || len <= 0) return Array.Empty<float>(); pb.Start(0); int n = (int)(Math.Min(len, 600) * rate), at = 0; var o = new float[n]; while (at < n) { var b = pb.MixAudio(1f, Math.Min(4096, n - at)); if (b.Length == 0) break; for (int i = 0; i < b.Length && at < n; i++) o[at++] = (b[i].X + b[i].Y) * 0.5f; } pb.Stop(); return o; }
    (AudioStream s, LipTrack lips) SceVoice(string item, string text, float secs)
    {
        var f = SceSoundPath(item); string key = $"{f}|{(f != null ? System.IO.File.GetLastWriteTimeUtc(f).Ticks : 0)}|{text}|{secs}"; if (_sceVoices.TryGetValue(key, out var v)) return v; var st = f != null ? SceLoadSound(f) : null; LipTrack lips; if (st != null) { var pcm = SceSamples(st, out int rate); lips = LipTrack.OfSound(pcm, rate, text); } else lips = LipTrack.OfText(text, secs); if (_sceVoices.Count > 200) _sceVoices.Clear(); return _sceVoices[key] = (st, lips);
    }
    float SceVoiceSeconds(string item, string text, float secs) { try { return SceVoice(item, text, secs == 3f ? 0f : secs).lips.Seconds; } catch { return 0; } }
    void SceTalk(SceMan m, CutAct a, bool quiet)
    {
        SceHush(m); var (_, lips) = SceVoice(a.Item, a.Text, a.Secs == 3f ? 0f : a.Secs); m.LipsAt = _sceSim; m.Saying = a; m.Lips = a.How == "over" ? null : lips; if (a.Text.Length > 0 && a.About != "no subtitle") SceLineOf(a.Text, lips.Seconds + 0.6f); string who = m.A.Who; _sceSpoken.RemoveAll(x => x.who == who); _sceSpoken.Add((who, _sceSim + lips.Seconds)); if (!quiet) SceVoiceOn(m);
    }
    readonly Dictionary<string, AudioStreamPlayer> _sceOff = new();   // voices of nobody in the shot: a narrator, somebody on the radio
    void SceTalkOff(CutAct a, bool quiet)
    {
        SceHushOff(a.Who); var (st, lips) = SceVoice(a.Item, a.Text, a.Secs == 3f ? 0f : a.Secs); if (a.Text.Length > 0 && a.About != "no subtitle") SceLineOf(a.Text, lips.Seconds + 0.6f); _sceSpoken.RemoveAll(x => x.who == a.Who); _sceSpoken.Add((a.Who, _sceSim + lips.Seconds));
        if (quiet || st == null) return; var p = new AudioStreamPlayer { Stream = st, VolumeDb = Mathf.LinearToDb(Mathf.Max(0.02f, a.Power)) }; AddChild(p); p.Play(); _sceOff[a.Who] = p;
    }
    void SceHushOff(string who) { if (_sceOff.Remove(who, out var p) && IsInstanceValid(p)) p.QueueFree(); }
    void SceVoiceOn(SceMan m)
    {
        if (m.Saying is not { } a || m.Dead || m.Voice != null && IsInstanceValid(m.Voice)) return; var (st, lips) = SceVoice(a.Item, a.Text, a.Secs == 3f ? 0f : a.Secs); float into = _sceSim - m.LipsAt; if (st == null || into > st.GetLength() - 0.05) return; float db = Mathf.LinearToDb(Mathf.Max(0.02f, a.Power));
        if (a.How is "flat" or "radio" or "over") { var p = new AudioStreamPlayer { Stream = st, VolumeDb = db }; AddChild(p); p.Play(into); m.Voice = p; } else { var p = new AudioStreamPlayer3D { Stream = st, VolumeDb = db + 4f, UnitSize = 6f, MaxDistance = a.Reach == 6f ? 90f : a.Reach, AttenuationFilterCutoffHz = 20500 }; AddChild(p); p.GlobalPosition = m.At + Vector3.Up * 1.6f; p.Play(into); m.Voice = p; }
    }
    void SceVoicesOn() { foreach (var m in _sceMen) SceVoiceOn(m); }
    void SceHush(SceMan m) { if (m.Voice != null && IsInstanceValid(m.Voice)) m.Voice.QueueFree(); m.Voice = null; }
    void SceStopVoices(bool all = true) { foreach (var m in _sceMen) if (all || m.Voice is AudioStreamPlayer3D) SceHush(m); if (all) foreach (var k in _sceOff.Keys.ToList()) SceHushOff(k); if (all && _sceListen != null && IsInstanceValid(_sceListen)) _sceListen.Stop(); }
    void SceListen(string item, float power = 1f) { if (SceSoundPath(item) is not { } f) { if (item.Length > 0) SceSay($"There is no sound file \"{item}\".", true); return; } if (_sceListen == null || !IsInstanceValid(_sceListen)) { _sceListen = new AudioStreamPlayer(); AddChild(_sceListen); } _sceListen.Stream = SceLoadSound(f); _sceListen.VolumeDb = Mathf.LinearToDb(Mathf.Max(0.02f, power)); _sceListen.Play(); }

    // ================================================================ what is seen of it
    void SceShow(float dt, bool jump)
    {
        bool snap = _sceSnap || jump || !_scePlaying; _sceSnap = false; foreach (var m in _sceMen) if (m.Av.Root.Visible && m.Placed) { try { ScePosed(m, dt, snap); } catch (Exception e) { if (_sceErr != e.Message) { _sceErr = e.Message; GD.PrintErr("[scene] " + m.A.Who + ": " + e); } } if (m.Voice is AudioStreamPlayer3D v && IsInstanceValid(v)) v.GlobalPosition = SceBone(m.Av, "head")?.Origin ?? m.At + Vector3.Up * 1.6f; }
        foreach (var z in _sceZoms) if (z.Av.Root.Visible) { z.Av.Root.GlobalTransform = new Transform3D(new Basis(Vector3.Up, z.Yaw), z.At); var l = _scePoses.GetOrCreateValue(z.Av); l.Clear(); if (z.Dead >= 0 && SceClip("devanim_death_stand_front1") is { } dc) l.Add(new ScePose(dc, _sceSim - z.Dead, 1f, true)); var vel = z.Dead < 0 && !z.There && _scePlaying ? new Vector3(-Mathf.Sin(z.Yaw), 0, -Mathf.Cos(z.Yaw)) * z.Speed : Vector3.Zero; AnimAvatarTick(z.Av, new AnimIn { Vel = vel, Yaw = z.Yaw, Grounded = true }, dt); }
        float t = _sceSim * _sceS.Speed; foreach (var (a, nth, n) in _sceBeasts) { bool there = n != null && _sceSim >= a.From && _sceSim <= a.Until && a.Path.Length > 0 && a.Path.All(k => k.Length >= 3); if (n == null) continue; n.Visible = there; if (!there) continue; var off = nth == 0 ? Vector3.Zero : new Vector3(Mathf.Sin(nth * 2.4f), 0, Mathf.Cos(nth * 2.4f)) * a.Spread * Mathf.Sqrt(nth / (float)a.Count); var p = SceWalk(a.Path, t, true, out float up) + off; if (_sceUp == "ground") p.Y = SceGround(p.X, p.Z) + up; var w = SceWalk(a.Path, t + 0.3f, true, out _) + off - p; w.Y = 0; float yaw = w.Length() > 0.06f ? SceYawOf(w) : _sceYaw; n.GlobalTransform = new Transform3D(new Basis(Vector3.Up, yaw), p); if (nth == 0 && a.Name.Length > 0) _sceFrames[a.Name] = n.GlobalTransform; }
        foreach (var (l, n) in _sceLamps)
        {
            bool there = _sceSim >= l.From && _sceSim <= l.Until; n.Visible = there; if (!there) continue; var at = l.On.Length > 0 && SceFrame(l.On, out var f) ? f * SceIn(l.At) : SceTo(l.At); var set = _sceLampSet.GetValueOrDefault(l.Name, (l.Power, null)); if (set.Item2 is { } c) n.LightColor = c; float k = 1f; if (l.Flicker > 0) { float q = Mathf.Sin(_sceSim * 23f + at.X) * Mathf.Sin(_sceSim * 37f + at.Z) + Mathf.Sin(_sceSim * 61f) * 0.3f; k = Mathf.Clamp(1f - l.Flicker * Mathf.Max(0f, q), 0f, 1f); } n.LightEnergy = set.Item1 * k;
            if (l.Cone > 0) { var d = ((l.Aim.Length > 0 ? SceTarget(l.Aim, "spine4") : l.To.Length >= 2 ? SceTo(l.To) : null) ?? at + Vector3.Down) - at; if (d.LengthSquared() > 1e-4f) { n.GlobalTransform = new Transform3D(Basis.LookingAt(d, Mathf.Abs(d.Normalized().Y) > 0.99f ? Vector3.Forward : Vector3.Up), at); continue; } } n.GlobalPosition = at;
        }
        for (int i = _sceBits.Count - 1; i >= 0; i--) if (_sceSim >= _sceBits[i].until || !IsInstanceValid(_sceBits[i].n)) { if (IsInstanceValid(_sceBits[i].n)) _sceBits[i].n.QueueFree(); _sceBits.RemoveAt(i); } _sceShown = _sceSim; SceOverlay();
    }

    void ScePosed(SceMan m, float dt, bool snap)
    {
        var a = m.A; var av = m.Av; if (av.Skel == null || !IsInstanceValid(av.Skel)) return; var l = _scePoses.GetOrCreateValue(av); l.Clear(); bool fall = a.Mode == "fall", chute = a.Mode == "chute"; void Put(string clip, float t, float w, bool full, bool loop = true) { if (SceClip(clip) is not { } c || w <= 0) return; l.Add(new ScePose(c, loop ? Mathf.PosMod(t, c.Length) : Mathf.Min(t, c.Length - 0.002f), w, full)); }
        if (m.GunShown != m.Gun) SceGunInto(m); if (chute && m.Chute == null) m.Chute = SceTake("m:chute", SceCanopy); if (m.Chute != null && IsInstanceValid(m.Chute)) { m.Chute.Visible = chute; m.Chute.GlobalTransform = new Transform3D(new Basis(Vector3.Up, m.Yaw), (SceBone(av, "spine4")?.Origin ?? m.At + Vector3.Up * 1.4f)); }
        if (m.Dead || a.Mode == "dead") Put("devanim_death_stand_front1", m.Dead ? _sceSim - m.DeadAt : 99f, 1f, true, false); else if (a.Mode == "down") Put("devanim_death_stand_front1", 99f, 1f, true, false); else if (m.Seated) Put(m.Sit, _sceSim, 1f, true); else if (fall) Put("3p_freefall", _sceSim, 1f, true); else if (chute) Put("3p_chute_freefall", _sceSim, 1f, true);
        bool alive = !m.Dead && a.Mode is not ("dead" or "down"); if (alive && !m.Seated && !fall && !chute && SceHold(m.Gun) is { idle: not null } h) Put(m.Aims ? h.aim : h.idle, _sceSim, 1f, false); if (alive && m.Seated && m.Aims && SceHold(m.Gun) is { aim: not null } h2) Put(h2.aim, _sceSim, 1f, false);
        CutBody b = null; foreach (var x in m.Body) if (x.At <= _sceSim) b = x; if (b != null && alive)
        {
            var (clip, full, loop) = CutWords.Move(b.Clip); full |= b.Full; loop |= b.Loop; if (!_sceClips.ContainsKey(clip)) SceClipsRead(new[] { clip }); if (SceClip(clip) is { } c) { float t = (_sceSim - b.At) * b.Speed + b.Skip, last = b.Secs > 0 ? b.Secs : loop ? 1e6f : (c.Length - b.Skip) / Mathf.Max(0.01f, b.Speed), into = _sceSim - b.At; if (into <= last) { float w = Mathf.Min(1f, Mathf.Min(b.At <= 0f ? 1f : into / Mathf.Max(0.01f, b.Fade), (last - into) / Mathf.Max(0.01f, b.Fade))) * b.Power; Put(clip, t, Mathf.SmoothStep(0f, 1f, w), full, loop); } }
        }
        var vel = alive && !m.Seated && !fall && !chute ? new Vector3(-Mathf.Sin(m.Yaw), 0, -Mathf.Cos(m.Yaw)) * m.Speed : Vector3.Zero; if (vel != Vector3.Zero && a.Path.Length > 1) { float t = _sceSim * _sceS.Speed; var d = a.Smooth || a.On.Length > 0 ? Vector3.Zero : SceWalk(a.Path, t + 0.25f, true, out _) - SceWalk(a.Path, t, true, out _); d.Y = 0; if (d.Length() > 0.05f) vel = d / 0.25f; } if (_sceS.Speed != 0) vel *= Mathf.Min(1f, _sceS.Speed);
        bool swim = a.Mode == "swim"; if (snap) { av.YawInit = false; av.SmVel = vel; for (int i = 0; i < 5; i++) av.StateW[i] = i == (swim ? 2 : 0) ? 1f : 0f; av.CrouchW = m.Crouch ? 1f : 0f; av.WasGrounded = true; } if (snap || !_scePlaying) LookOf(av).Init = false; float step = _scePlaying ? dt : Mathf.Clamp(_sceSim - _sceShown, 0f, 0.1f); bool look = alive && (Mathf.Abs(m.LookY) > 0.01f || Mathf.Abs(m.LookP) > 0.01f || m.Aims);
        var keep = av.Root.GlobalTransform; av.BodyYaw = m.Yaw; av.YawInit = true; AnimAvatarTick(av, new AnimIn { Vel = vel, Yaw = m.Yaw, Grounded = !swim, Swim = swim, Crouch = m.Crouch && alive, Look = look && !m.Seated, LookYaw = m.Yaw + (m.Aims ? 0f : m.LookY), LookPitch = m.Aims ? m.Pitch : m.LookP }, step); av.BodyYaw = m.Yaw; av.Root.GlobalTransform = keep;
        var sk = av.Skel; var body = keep.Basis.Orthonormalized(); if (alive)
        {
            if (m.Seated && (Mathf.Abs(m.LookY) > 0.01f || Mathf.Abs(m.LookP) > 0.01f)) { SceBend(sk, "neck", body.Y, m.LookY * 0.4f); SceBend(sk, "head", body.Y, m.LookY * 0.6f); SceBend(sk, "head", body.X, m.LookP * 0.8f); }
            foreach (var x in a.Bones) { float w = SceSpan(x.At, x.Until, x.Fade); if (w <= 0f || x.Turn.Length < 3) continue; float s = Mathf.Sin((_sceSim - x.At) * Mathf.Tau * x.Rate); float D(int i) => Mathf.DegToRad(x.Turn[i] + (x.Sway.Length > i ? x.Sway[i] * s : 0f)) * w; if (D(0) != 0) SceBend(sk, x.Bone, body.Y, -D(0)); if (D(1) != 0) SceBend(sk, x.Bone, body.X, D(1)); if (D(2) != 0) SceBend(sk, x.Bone, body.Z, -D(2)); }
            foreach (var x in a.Hands) { float w = SceSpan(x.At, x.Until, x.Fade) * x.Power; if (w <= 0f) continue; foreach (bool right in x.Hand == "both" ? new[] { true, false } : new[] { x.Hand != "left" })
            {
                Vector3? to = null; if (x.To == "me" && SceBone(av, x.Bone.Length > 0 ? x.Bone : "spine4") is { } own) to = own.Origin + body * (x.Where.Length >= 2 ? SceIn(x.Where) : Vector3.Forward * 0.12f); else if (x.To.Length > 0 && SceTarget(x.To, x.Bone.Length > 0 ? x.Bone : "spine4") is { } q) to = q + body * (x.Where.Length >= 2 ? SceIn(x.Where) : Vector3.Zero); else if (x.Where.Length >= 2) to = m.At + body * SceIn(x.Where);
                string s = right ? "r_" : "l_"; if (to is { } at) { if (x.Hand == "both") at += body.X * (right ? 0.08f : -0.08f); if (SceBone(av, s + "upperarm") is { } sh) at = sh.Origin + (at - sh.Origin).LimitLength(0.60f); SceReach(sk, s + "upperarm", s + "forearm", s + "hand", at, w); } if (x.Fist) SceFist(sk, right, w);
            } }
        }
        if (alive && chute) foreach (bool right in new[] { true, false }) if (SceBone(av, right ? "r_upperarm" : "l_upperarm") is { } sh) { string q = right ? "r_" : "l_"; SceReach(sk, q + "upperarm", q + "forearm", q + "hand", sh.Origin + body * new Vector3(right ? 0.12f : -0.12f, 0.46f, -0.12f), 1f); SceFist(sk, right, 1f); }
        SceFaceOf(m, dt, snap);
    }
    // A canopy that stands for the parachute; the game shows Rust's own, opening and folding.
    static Node3D SceCanopy()
    {
        var st = new SurfaceTool(); st.Begin(Mesh.PrimitiveType.Triangles); const int N = 14; Vector3 P(int i, int j) { float a = Mathf.Lerp(-1.05f, 1.05f, i / (float)N), c = Mathf.Lerp(-1.5f, 1.3f, j / 4f); return new Vector3(Mathf.Sin(a) * 4.4f, 1.6f + Mathf.Cos(a) * 3.9f + 0.35f * Mathf.Sin(j / 4f * Mathf.Pi) - (i % 2) * 0.1f, c); }
        for (int i = 0; i < N; i++) for (int j = 0; j < 4; j++) { st.SetColor(i / 2 % 2 == 0 ? new Color(0.62f, 0.2f, 0.12f) : new Color(0.78f, 0.74f, 0.66f)); foreach (var v in new[] { P(i, j), P(i + 1, j), P(i + 1, j + 1), P(i, j), P(i + 1, j + 1), P(i, j + 1) }) st.AddVertex(v); }
        st.GenerateNormals(); var h = new Node3D(); h.AddChild(new MeshInstance3D { Mesh = st.Commit(), MaterialOverride = new StandardMaterial3D { VertexColorUseAsAlbedo = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Roughness = 0.9f } });
        var im = new ImmediateMesh(); im.SurfaceBegin(Mesh.PrimitiveType.Lines); for (int i = 0; i <= N; i += 2) foreach (int j in new[] { 0, 4 }) { im.SurfaceAddVertex(P(i, j)); im.SurfaceAddVertex(new Vector3(i < N / 2 ? -0.2f : 0.2f, 0.35f, 0f)); } im.SurfaceEnd(); h.AddChild(new MeshInstance3D { Mesh = im, MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.12f, 0.12f, 0.12f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded } }); return h;
    }
    float SceSpan(float from, float until, float fade) => _sceSim < from || _sceSim > until ? 0f : Mathf.SmoothStep(0f, 1f, Mathf.Clamp(Mathf.Min(from <= 0f ? 1f : (_sceSim - from) / Mathf.Max(0.01f, fade), (until - _sceSim) / Mathf.Max(0.01f, fade)), 0f, 1f));
    void SceGunInto(SceMan m)
    {
        m.GunShown = m.Gun; if (m.Held != null && IsInstanceValid(m.Held)) m.Held.QueueFree(); m.Held = null; if (m.Gun.Length == 0) return; int bone = m.Av.Skel.FindBone("r_prop"); if (bone < 0) bone = m.Av.Skel.FindBone("r_hand"); if (bone < 0 || ScePrefabModel(SceItemModel(m.Gun)) is not { } n) return; foreach (var gi in n.FindChildren("*", "GeometryInstance3D", true, false).OfType<GeometryInstance3D>()) { gi.VisibilityRangeBegin = 0; gi.VisibilityRangeEnd = 0; } m.Held = new BoneAttachment3D { Name = "SceneHeld", BoneName = m.Av.Skel.GetBoneName(bone) }; m.Av.Skel.AddChild(m.Held); m.Held.AddChild(n);
    }

    void SceFaceOf(SceMan m, float dt, bool snap)
    {
        var face = m.Face; float now = _sceSim; Array.Clear(face); void Put(CutFeel f, float w) { if (f == null || w <= 0) return; if (SceneFace.Expressions.TryGetValue(f.How, out var e)) SceneFace.Add(face, e, f.Power * w); foreach (var (p, v) in f.Parts) SceneFace.Add(face, new[] { (p, v) }, w); }
        CutFeel is1 = null, was = null; foreach (var f in m.Feel) if (f.At <= now) { was = is1; is1 = f; } if (is1 != null) { float w = is1.At <= 0f ? 1f : Mathf.SmoothStep(0f, 1f, Mathf.Clamp((now - is1.At) / Mathf.Max(0.02f, is1.Secs), 0f, 1f)); Put(was, 1f - w); Put(is1, w); } bool dead = m.Dead || m.A.Mode == "dead"; if (dead) { Array.Clear(face); SceneFace.Add(face, SceneFace.Expressions["dead"], 1f); }
        if (m.Lips != null && now - m.LipsAt <= m.Lips.Seconds + 0.2f) { Array.Clear(m.Said); m.Lips.At(now - m.LipsAt, m.Said); float talk = Mathf.Clamp(Mathf.Min((now - m.LipsAt) / 0.12f, (m.Lips.Seconds + 0.2f - (now - m.LipsAt)) / 0.2f), 0f, 1f); for (int p = 0; p < LipTrack.Parts; p++) face[p] = face[p] * (1f - 0.8f * talk) + m.Said[p]; face[SceneFace.BrowUpL] += 0.14f * m.Said[SceneFace.Jaw]; face[SceneFace.BrowUpR] += 0.14f * m.Said[SceneFace.Jaw]; }
        CutMouth mk = null, before = null; foreach (var x in m.A.Mouth) if (x.At <= now) { before = mk; mk = x; } if (mk != null && now < mk.At + 6f && SceneFace.Mouths.ContainsKey(mk.How)) { float w = Mathf.Clamp((now - mk.At) / 0.09f, 0f, 1f); Array.Clear(m.Said); if (before != null && SceneFace.Mouths.TryGetValue(before.How, out var bm)) SceneFace.Add(m.Said, bm, before.Power * (1 - w)); SceneFace.Add(m.Said, SceneFace.Mouths[mk.How], mk.Power * w); if (mk.How != "rest" || w < 1f) for (int p = 0; p < LipTrack.Parts; p++) face[p] = m.Said[p]; }
        float R(float a, float b) => a + (b - a) * Random.Shared.NextSingle(); float blink = 0f; if (m.A.Blink && !dead) { float b = now - m.BlinkAt; if (b > 0.22f) m.BlinkAt = now + (Random.Shared.NextDouble() < 0.15 ? 0.12f : R(1.6f, 5.2f)); else if (b > 0) blink = b < 0.07f ? b / 0.07f : b < 0.11f ? 1f : 1f - (b - 0.11f) / 0.11f; }
        var sk = m.Av.Skel; float ey = 0, ep = 0; int h = sk.FindBone("head"), le = sk.FindBone("l_eye"), re = sk.FindBone("r_eye"); if (h >= 0 && le >= 0 && re >= 0 && !dead)
        {
            var g = sk.GlobalTransform * sk.GetBoneGlobalPose(h); var turned = (g.Basis.Orthonormalized() * sk.GetBoneGlobalRest(h).Basis.Orthonormalized().Inverse()).Orthonormalized(); var eye = (sk.GlobalTransform * sk.GetBoneGlobalPose(le).Origin + sk.GlobalTransform * sk.GetBoneGlobalPose(re).Origin) / 2f; Vector3? look = SceLookAt(m, out _, out _) ?? (m.AimAt != Vector3.Zero ? m.AimAt : null);
            if (look is { } to) { var d = turned.Inverse() * (to - eye); if (d.Z < 0.2f * d.Length()) { ey = Mathf.Atan2(d.X, -d.Z); ep = Mathf.Atan2(d.Y, new Vector2(d.X, d.Z).Length()); } } if (now > m.DartAt || now < m.DartAt - 4f) { m.DartAt = now + R(0.35f, look != null ? 1.6f : 2.6f); float r = look != null ? 0.025f : 0.12f; m.Dart = new Vector2(R(-r, r), R(-r, r) * 0.6f); } ey += m.Dart.X; ep += m.Dart.Y;
        }
        m.Eyes = m.Eyes.Lerp(new Vector2(Mathf.Clamp(ey, -0.6f, 0.6f), Mathf.Clamp(ep, -0.42f, 0.36f)), snap ? 1f : 1f - Mathf.Exp(-dt * 28f)); SceFace(m.Av, face, m.Eyes.X, m.Eyes.Y, blink, blink);
    }

    // ================================================================ the camera
    /// <summary>The camera of the shot at this second. False: it has none.</summary>
    bool SceCamAt(float t, out Vector3 at, out Vector3 look, out float fov, out float roll)
    {
        at = look = default; fov = 60; roll = 0; if (_sceS is not { } s) return false; fov = s.Fov;
        if (s.Follow is { } f) { if (!SceFrame(f.Who, out var x)) return false; float own = x.Basis.GetEuler().Y, yaw = own + Mathf.DegToRad(f.Turn * (t / s.Seconds)); var b = new Basis(Vector3.Up, yaw); at = x.Origin + b * new Vector3(f.Right, f.Up, f.Behind); look = x.Origin + Vector3.Up * f.LookUp + new Basis(Vector3.Up, own) * Vector3.Forward * f.Ahead; if (f.Eyes) { at = x.Origin + Vector3.Up * 1.62f + new Basis(Vector3.Up, own) * Vector3.Forward * 0.22f; look = at + new Basis(Vector3.Up, own) * Vector3.Forward; } return true; }
        if (s.Camera.Length == 0) return false; bool on = s.CameraOn.Length > 0, to = s.LookAt.Length > 0; at = SceCurve(s.Camera.Select(k => on ? SceIn(k, 1) : SceTo(k, 1)).ToArray(), s.Camera, t); look = SceCurve(s.Camera.Select(k => on || to ? SceIn(k, 4) : SceTo(k, 4)).ToArray(), s.Camera, t); if (on) { if (!SceFrame(s.CameraOn, out var cf)) return false; cf = cf.Orthonormalized(); at = cf * at; if (!to) look = cf * look; } if (to) { if (s.LookAt == "camera" || SceTarget(s.LookAt) is not { } p) return false; look = p + new Basis(Vector3.Up, _sceYaw) * look; }
        var rk = s.Camera.Where(k => k.Length > 8).ToArray(); if (rk.Length > 0) roll = SceCurve(rk.Select(k => new Vector3(k[8], 0, 0)).ToArray(), rk, t).X; var fk = s.Camera.Where(k => k.Length > 7 && k[7] > 0).ToArray(); if (fk.Length > 0) fov = SceCurve(fk.Select(k => new Vector3(k[7], 0, 0)).ToArray(), fk, t).X; return true;
    }
    (Transform3D cam, float yaw, float pitch, float fov, float hour, int weather, float exposure, CameraAttributes lens, uint mask) _sceWas; float _sceHourSet = -2; string _sceSkySet; CameraAttributesPractical _sceLens;
    bool _sceGizmos;   // the names of the places and the markers were on: they are not in the film
    void SceGizmos(bool on) { if (!_sceGizmos) return; _gizmosShown = on; FxGizmoApplyVisible(); FxGizmoLayers(); FxGizmoTick(); }   // (SetGizmosShown would also save it as the user's choice)
    void SceCamera(bool on)
    {
        if (on == _sceCam || _cam == null) return; if (on && (_playMode || _cinPlaying)) { _sceCamBox.SetPressedNoSignal(false); return; }
        if (on) { _sceWas = (_cam.GlobalTransform, _yaw, _pitch, _cam.Fov, _timeOfDay, _weather, _env?.TonemapExposure ?? 1f, _cam.Attributes, _cam.CullMask); _cam.CullMask &= ~GizmoLayer & ~CinVizLayer; _sceHourSet = -2; _sceSkySet = null; _sceCam = true; _sceGizmos = _gizmosShown; SceGizmos(false); if (_captured) { _captured = false; Input.MouseMode = Input.MouseModeEnum.Visible; } }
        else { _sceCam = false; SceGizmos(true); SceLand(false); _cam.GlobalTransform = _sceWas.cam; _yaw = _sceWas.yaw; _pitch = _sceWas.pitch; _cam.Fov = _sceWas.fov; _cam.Attributes = _sceWas.lens; _cam.CullMask = _sceWas.mask; _sceLens = null; if (_env != null) _env.TonemapExposure = _sceWas.exposure; _timeOfDay = _sceWas.hour; _weather = _sceWas.weather; ApplyTimeOfDay(); if (_sceLayer != null) _sceLayer.Visible = false; }
    }
    // Main._Process hook: true = the scene's camera has the view, and the editor's own camera and tools rest
    bool SceneCamTick()
    {
        if (!_sceCam) return false; if (_sceWin?.Visible != true || _playMode || _busyExclusive) { _sceCamBox.ButtonPressed = false; SceCamera(false); return false; } if (_sceS == null) return false; SceHourSky();
        if (SceCamAt(_sceSim, out var at, out var look, out float fov, out float roll) && at.DistanceTo(look) > 0.01f)
        {
            _cam.CullMask &= ~GizmoLayer & ~CinVizLayer; float t = _sceSim, hh = _sceS.Handheld * 0.011f, k = _sceSim >= _sceShake.at ? Mathf.Max(0f, _sceShake.power - (_sceSim - _sceShake.at) * 0.9f) : 0f, sh = k * k * 0.05f; var drift = new Vector3(Mathf.Sin(t * 0.9f) + Mathf.Sin(t * 2.3f + 1f) * 0.5f, Mathf.Sin(t * 1.1f + 2f) + Mathf.Sin(t * 2.9f) * 0.4f, Mathf.Sin(t * 0.7f + 4f) * 0.6f) * hh + new Vector3(Mathf.Sin(t * 57f), Mathf.Sin(t * 71f + 1f), Mathf.Sin(t * 49f + 2f)) * sh;
            var d = (look - at).Normalized(); _cam.GlobalTransform = new Transform3D(Basis.LookingAt(d, Mathf.Abs(d.Y) > 0.999f ? Vector3.Forward : Vector3.Up), at); _cam.Rotation += drift; if (roll != 0) _cam.RotateObjectLocal(Vector3.Back, Mathf.DegToRad(roll)); _cam.Fov = Mathf.Clamp(fov, 2f, 170f); _yaw = _cam.GlobalRotation.Y; _pitch = _cam.GlobalRotation.X;
            if (_sceS.Blur > 0) { float far = _sceS.FocusOn.Length > 0 && SceTarget(_sceS.FocusOn) is { } fo ? fo.DistanceTo(at) : _sceS.Focus > 0 ? _sceS.Focus : 4f; _sceLens ??= new CameraAttributesPractical { DofBlurFarEnabled = true, DofBlurNearEnabled = true }; _cam.Attributes = _sceLens; _sceLens.DofBlurAmount = Mathf.Clamp(_sceS.Blur, 0f, 1f) * 0.16f; _sceLens.DofBlurFarDistance = far * 1.12f + 0.4f; _sceLens.DofBlurFarTransition = far * 0.8f + 1f; _sceLens.DofBlurNearDistance = Mathf.Max(0.05f, far * 0.88f - 0.4f); _sceLens.DofBlurNearTransition = Mathf.Max(0.1f, far * 0.4f); } else if (_cam.Attributes != _sceWas.lens) _cam.Attributes = _sceWas.lens;
        }
        return true;
    }
    // the hour, the weather and the sky of the shot (or of the last one before it that says), while seeing through its camera
    void SceHourSky()
    {
        float hour = -1; string weather = ""; for (int i = 0; i <= _sceShot && _scf != null && i < _scf.Shots.Count; i++) { if (_scf.Shots[i].Hour >= 0) hour = _scf.Shots[i].Hour; if (_scf.Shots[i].Weather.Length > 0) weather = _scf.Shots[i].Weather; } if (hour < 0) hour = _sceS.Sky != null ? 12f : _sceWas.hour; int w = SceWeather(weather, _sceS.Sky != null ? 0 : _sceWas.weather); string sig = $"{hour}|{w}|{_sceShot}|{_sceS.Exposure}|{System.Text.Json.JsonSerializer.Serialize(_sceS.Sky)}"; if (_sceSkySet == sig) { if (_sceLandHidden) SceLand(true); return; } _sceSkySet = sig; _timeOfDay = hour; _weather = w; ApplyTimeOfDay(); if (_env != null) _env.TonemapExposure = _sceWas.exposure * _sceS.Exposure;
        SceLand(_sceS.Sky is { Space: true } or { Land: false }); if (_sceStars != null) _sceStars.Visible = _sceS.Sky?.Space == true; if (_sceS.Sky is { } k && !k.Space && _env != null) { _sun.LightEnergy *= k.Sun; _env.AmbientLightEnergy *= k.Ambient; _env.FogDensity *= k.Fog; if (k.Clouds >= 0) _skyMat.SetShaderParameter("cloud_cover", k.Clouds); }
        if (_sceS.Sky?.Space == true && _env != null) { _sceBg ??= (_env.BackgroundMode, _env.FogEnabled); _env.BackgroundMode = Godot.Environment.BGMode.Color; _env.BackgroundColor = Colors.Black; _env.FogEnabled = false; _env.AmbientLightEnergy *= _sceS.Sky.Ambient; _sun.LightEnergy *= _sceS.Sky.Sun; } else SceSpaceOff();
    }
    (Godot.Environment.BGMode mode, bool fog)? _sceBg; bool _sceLandHidden; MultiMeshInstance3D _sceStars; readonly List<Node3D> _sceHidden = new();
    void SceSpaceOff() { if (_sceBg is { } b && _env != null) { _env.BackgroundMode = b.mode; _env.FogEnabled = b.fog; } _sceBg = null; if (_sceStars != null && IsInstanceValid(_sceStars)) _sceStars.Visible = false; }
    void SceLand(bool hide)
    {
        if (!hide) { foreach (var n in _sceHidden) if (IsInstanceValid(n)) n.Visible = true; _sceHidden.Clear(); _sceLandHidden = false; if (!_sceCam) SceSpaceOff(); return; }
        _sceLandHidden = true; foreach (var n in new Node3D[] { world, _terrainRoot, _waterNode }) if (n != null && IsInstanceValid(n) && n.Visible) { n.Visible = false; if (!_sceHidden.Contains(n)) _sceHidden.Add(n); } if (_sceS.Sky?.Space != true) return;
        if (_sceStars == null || !IsInstanceValid(_sceStars)) { var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true, Mesh = new QuadMesh { Size = Vector2.One, Material = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true, BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled, BillboardKeepScale = true } }, InstanceCount = 2500 }; var r = new Random(3); for (int i = 0; i < 2500; i++) { float z = r.NextSingle() * 2 - 1, a = r.NextSingle() * Mathf.Tau, q = Mathf.Sqrt(1 - z * z); mm.SetInstanceTransform(i, new Transform3D(Basis.FromScale(Vector3.One * (2f + 4f * r.NextSingle() * r.NextSingle())), new Vector3(q * Mathf.Cos(a), z, q * Mathf.Sin(a)) * 3000f)); mm.SetInstanceColor(i, new Color(0.8f + 0.2f * r.NextSingle(), 0.85f, 0.8f + 0.2f * r.NextSingle()) * (0.4f + 0.6f * r.NextSingle())); } _sceStars = new MultiMeshInstance3D { Multimesh = mm, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, CustomAabb = new Aabb(Vector3.One * -3100f, Vector3.One * 6200f) }; AddChild(_sceStars); } _sceStars.GlobalPosition = _cam.GlobalPosition;
    }

    // ---------------------------------------------------------------- bars, titles, subtitles
    CanvasLayer _sceLayer; ColorRect _sceBarA, _sceBarB, _sceBlackR, _sceFlashR; Label _sceTitleL, _sceAboutL, _sceTextL; (string text, string about, float at, float secs) _sceTitle; (string text, float at, float secs) _sceLineT; (float at, float power, Color c) _sceFlash = (-9, 0, Colors.White); (float at, float power) _sceShake = (-9, 0); float _sceBlackTo = -1;
    void SceLineOf(string text, float secs) => _sceLineT = (text, _sceSim, secs); void SceTextClear() { _sceTitle = default; _sceLineT = default; _sceFlash = (-9, 0, Colors.White); _sceShake = (-9, 0); _sceBlackTo = -1; }
    void SceOverlay()
    {
        if (_sceLayer == null || !IsInstanceValid(_sceLayer))
        {
            _sceLayer = new CanvasLayer { Name = "SceneOverlay", Layer = 2 }; AddChild(_sceLayer); ColorRect Rect(Color c) { var r = new ColorRect { Color = c, MouseFilter = Control.MouseFilterEnum.Ignore }; _sceLayer.AddChild(r); return r; } Label Text(int size) { var l = new Label { HorizontalAlignment = HorizontalAlignment.Center, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = Control.MouseFilterEnum.Ignore }; l.AddThemeFontSizeOverride("font_size", size); l.AddThemeColorOverride("font_outline_color", Colors.Black); l.AddThemeConstantOverride("outline_size", 7); _sceLayer.AddChild(l); return l; } _sceFlashR = Rect(Colors.White); _sceBlackR = Rect(Colors.Black); _sceBarA = Rect(Colors.Black); _sceBarB = Rect(Colors.Black); _sceTextL = Text(24); _sceTitleL = Text(58); _sceAboutL = Text(24);
        }
        bool any = _sceCam || _scePlaying; _sceLayer.Visible = any; if (!any) return; var v = GetViewport().GetVisibleRect().Size; float bar = _sceCam ? (float)SceN(_sce, "bars", 0.11) * v.Y : 0, len = _sceS.Seconds; void Put(Control c, float x, float y, float w, float h) { c.Position = new Vector2(x, y); c.Size = new Vector2(w, h); } Put(_sceBarA, 0, 0, v.X, bar); Put(_sceBarB, 0, v.Y - bar, v.X, bar); Put(_sceBlackR, 0, 0, v.X, v.Y); Put(_sceFlashR, 0, 0, v.X, v.Y);
        float black = _sceSim < _sceBlackTo ? 1f : 0f; if (_sceCam) { if (_sceS.FadeIn > 0) black = Mathf.Max(black, 1f - _sceSim / _sceS.FadeIn); if (_sceS.FadeOut > 0 && _scePlaying) black = Mathf.Max(black, 1f - (len - _sceSim) / _sceS.FadeOut); } _sceBlackR.Color = new Color(0, 0, 0, Mathf.Clamp(black, 0f, 1f)); _sceBlackR.Visible = black > 0.01f && (_scePlaying || _sceSim < _sceBlackTo); float fl = Mathf.Clamp(_sceFlash.power * (1f - (_sceSim - _sceFlash.at) / 0.5f), 0f, 1f); _sceFlashR.Visible = fl > 0.01f && _sceSim >= _sceFlash.at; _sceFlashR.Color = _sceFlash.c with { A = fl };
        float Shown(float at, float secs) => Mathf.Clamp(Mathf.Min((_sceSim - at) / 0.25f, (at + secs - _sceSim) / 0.4f), 0f, 1f); float a = _sceLineT.text == null ? 0 : Shown(_sceLineT.at - 0.25f, _sceLineT.secs + 0.25f); _sceTextL.Visible = a > 0.01f; _sceTextL.Text = _sceLineT.text ?? ""; _sceTextL.Modulate = new Color(1, 1, 1, a); Put(_sceTextL, v.X * 0.15f, v.Y - Mathf.Max(bar, 60f) - 74f, v.X * 0.7f, 60f); a = _sceTitle.text == null ? 0 : Shown(_sceTitle.at, _sceTitle.secs); _sceTitleL.Visible = _sceAboutL.Visible = a > 0.01f; _sceTitleL.Text = _sceTitle.text ?? ""; _sceAboutL.Text = _sceTitle.about ?? ""; _sceTitleL.Modulate = _sceAboutL.Modulate = new Color(1, 1, 1, a); Put(_sceTitleL, 0, v.Y * 0.4f, v.X, 80f); Put(_sceAboutL, 0, v.Y * 0.4f + 84f, v.X, 40f);
    }
}
