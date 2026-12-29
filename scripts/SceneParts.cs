// Copied from Rust Royale (libs/RoyaleCore/Bench), so the Scene Creator reads and checks a file the way the game does: change it there.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustBuild.Scene;

// The parts of a cut scene that make it anything at all: places at any height, scenery out of any Rust prefab or plain shapes, lights, a sky of its own,
// faces, mouths, looks, moves, hands, bones, shots at whatever there is, and things that happen because something else did. cutscene.md explains them.

/// <summary>A stage. In the file: [x, z, degrees it looks, trees cleared in so many metres, that many metres ahead], or { "x", "z", "y", "turn", "clear", "clear_ahead", "heights" }.</summary>
[JsonConverter(typeof(CutSpotReader))]
public sealed class CutSpot
{
    public float X { get; set; } public float Z { get; set; } /// <summary>The height over the sea the stage hangs at (left out: on the ground).</summary>
    public float? Y { get; set; } public float Turn { get; set; } public float Clear { get; set; } public float ClearAhead { get; set; }
    /// <summary>What "up" is measured from: ground (under each point), stage (one level: the stage's own height), sea. Empty: ground, or stage where there is a y.</summary>
    public string Heights { get; set; } = "";
    [JsonIgnore] public string Up => Heights.Length > 0 ? Heights : Y != null ? "stage" : "ground"; [JsonIgnore] public bool Bad;
}
sealed class CutSpotReader : JsonConverter<CutSpot>
{
    public override CutSpot Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var s = new CutSpot(); if (r.TokenType == JsonTokenType.StartArray) { var v = JsonSerializer.Deserialize<float[]>(ref r, o); float At(int i) => v.Length > i ? v[i] : 0; s.X = At(0); s.Z = At(1); s.Turn = At(2); s.Clear = At(3); s.ClearAhead = At(4); s.Bad = v.Length < 2; return s; }
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("a place is [x, z, degrees] or { \"x\", \"z\", \"y\", \"turn\" }"); bool x = false, z = false;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            string k = r.GetString().ToLowerInvariant(); r.Read(); switch (k) { case "x": s.X = r.GetSingle(); x = true; break; case "z": s.Z = r.GetSingle(); z = true; break; case "y": s.Y = r.GetSingle(); break; case "turn": s.Turn = r.GetSingle(); break; case "clear": s.Clear = r.GetSingle(); break; case "clear_ahead": s.ClearAhead = r.GetSingle(); break; case "heights": s.Heights = r.GetString() ?? ""; break; default: throw new JsonException($"a place has no \"{k}\""); }
        }
        s.Bad = !x || !z; return s;
    }
    public override void Write(Utf8JsonWriter w, CutSpot s, JsonSerializerOptions o) { w.WriteStartObject(); w.WriteNumber("x", s.X); w.WriteNumber("z", s.Z); if (s.Y is { } y) w.WriteNumber("y", y); if (s.Turn != 0) w.WriteNumber("turn", s.Turn); if (s.Clear != 0) w.WriteNumber("clear", s.Clear); if (s.ClearAhead != 0) w.WriteNumber("clear_ahead", s.ClearAhead); if (s.Heights.Length > 0) w.WriteString("heights", s.Heights); w.WriteEndObject(); }
}

/// <summary>What somebody of the cast looks like under what they wear.</summary>
public sealed class CutFaceLook { public bool Female { get; set; } /// <summary>A head's name (George, Hazel ...); empty: by their name in the cast.</summary>
    public string Head { get; set; } = ""; public int Hair { get; set; } = -1; public int Beard { get; set; } = -1; public int Dye { get; set; } = -1; }

/// <summary>A thing of the scenery: a Rust prefab, an item, or a plain shape. It stands, moves along a path, turns, rides on something, breaks.</summary>
public sealed class CutProp
{
    public string Name { get; set; } = ""; /// <summary>A prefab's path, or the end of it ("rowboat", "launch_site_1"); or box, ball, cylinder, plane.</summary>
    public string Prefab { get; set; } = ""; /// <summary>Instead: an item of the game as it lies in the world.</summary>
    public string Item { get; set; } = ""; /// <summary>A building block's grade (twig, wood, stone, metal, armored).</summary>
    public string Grade { get; set; } = "";
    public float[] At { get; set; } = { 10, 0, 0 }; /// <summary>[degrees clockwise, nose up, lean right].</summary>
    public float[] Turn { get; set; } = Array.Empty<float>(); /// <summary>One number, or [wide, high, deep]; of a plain shape: metres.</summary>
    [JsonConverter(typeof(CutSizeReader))] public float[] Size { get; set; } = { 1 };
    /// <summary>A plain shape's colour and how much light it gives off itself; metal 0..1.</summary>
    public string Colour { get; set; } = ""; public float Glow { get; set; } public float Metal { get; set; }
    /// <summary>[seconds, ahead, right, up] and [seconds, degrees, nose up, lean]; spin: degrees a second.</summary>
    public float[][] Path { get; set; } = Array.Empty<float[]>(); public float[][] Turns { get; set; } = Array.Empty<float[]>(); public float Spin { get; set; } public bool Smooth { get; set; } = true;
    /// <summary>It goes with this one (a person, a machine, another thing); "at" is then from there. bone: held to that bone of a person.</summary>
    public string On { get; set; } = ""; public string Bone { get; set; } = "";
    /// <summary>The same again: [how many ahead, right, up, metres apart ahead, right, up].</summary>
    public float[] Repeat { get; set; } = Array.Empty<float>();
    /// <summary>People stand on it and shots stop at it. hits: so many shots break it (0: it lasts), and how: boom, vanish, fall.</summary>
    public bool Solid { get; set; } = true; public int Hits { get; set; } public string Breaks { get; set; } = "boom"; public float From { get; set; } public float Until { get; set; } = 1e6f;
}
sealed class CutSizeReader : JsonConverter<float[]>
{
    public override float[] Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType == JsonTokenType.Number ? new[] { r.GetSingle() } : JsonSerializer.Deserialize<float[]>(ref r);
    public override void Write(Utf8JsonWriter w, float[] v, JsonSerializerOptions o) { if (v.Length == 1) w.WriteNumberValue(v[0]); else { w.WriteStartArray(); foreach (var x in v) w.WriteNumberValue(x); w.WriteEndArray(); } }
}

public sealed class CutLight { public string Name { get; set; } = ""; public float[] At { get; set; } = { 5, 0, 3 }; /// <summary>A spotlight's aim: [ahead, right, up] or the name of somebody or something.</summary>
    public float[] To { get; set; } = Array.Empty<float>(); public string Aim { get; set; } = ""; public string On { get; set; } = ""; public string Colour { get; set; } = "#ffe2b8"; public float Power { get; set; } = 2; public float Reach { get; set; } = 12; /// <summary>Degrees of a spotlight's cone (0: it shines all round).</summary>
    public float Cone { get; set; } public float Flicker { get; set; } public bool Shadow { get; set; } public float From { get; set; } public float Until { get; set; } = 1e6f; }

/// <summary>The sky and the land of a shot, where the hour and the weather are not enough.</summary>
public sealed class CutSky { /// <summary>0 none .. 1 closed (-1: as the weather has it); fog: times the weather's own.</summary>
    public float Clouds { get; set; } = -1; public float Fog { get; set; } = 1; public string Top { get; set; } = ""; public string Horizon { get; set; } = ""; /// <summary>Space: black above and all round, stars everywhere, no land, no clouds, no fog.</summary>
    public bool Space { get; set; } public bool Land { get; set; } = true; public bool Water { get; set; } = true; public float Ambient { get; set; } = 1; public float Sun { get; set; } = 1; }

/// <summary>A face from this second on: a named expression, or parts of a face by name (or both); secs: how long it takes to come.</summary>
public sealed class CutFeel { public float At { get; set; } public string How { get; set; } = "neutral"; public float Power { get; set; } = 1; public float Secs { get; set; } = 0.4f; public Dictionary<string, float> Parts { get; set; } = new(); }
/// <summary>A mouth shape by hand from this second on; it lasts until the next one, or for secs.</summary>
public sealed class CutMouth { public float At { get; set; } public string How { get; set; } = "rest"; public float Power { get; set; } = 1; public float Secs { get; set; } = 0.12f; }
/// <summary>Where the eyes and the head go from this second on: a name, "camera", a place, or neither (straight on).</summary>
public sealed class CutLook { public float At { get; set; } public string To { get; set; } = ""; public float[] Where { get; set; } = Array.Empty<float>(); /// <summary>How much of it the head does (0: only the eyes).</summary>
    public float Head { get; set; } = 0.8f; public float Secs { get; set; } = 0.35f; }
/// <summary>One of the game's animations over what the body does.</summary>
public sealed class CutBody { public float At { get; set; } public string Clip { get; set; } = ""; /// <summary>0: once through.</summary>
    public float Secs { get; set; } public bool Loop { get; set; } /// <summary>The legs and hips too (sitting, lying, dancing), not only from the waist up.</summary>
    public bool Full { get; set; } public float Speed { get; set; } = 1; public float Power { get; set; } = 1; public float Fade { get; set; } = 0.25f; /// <summary>Seconds into the clip it begins.</summary>
    public float Skip { get; set; } }
/// <summary>A hand led to a place, a person (a bone of theirs), a thing, or a place on their own body ("me" and a bone).</summary>
public sealed class CutHand { public float At { get; set; } public float Until { get; set; } = 1e6f; public string Hand { get; set; } = "right"; public float[] Where { get; set; } = Array.Empty<float>(); public string To { get; set; } = ""; public string Bone { get; set; } = ""; public float Power { get; set; } = 1; public float Fade { get; set; } = 0.3f; public bool Fist { get; set; } }
/// <summary>A bone turned over whatever moves it: [degrees to the right, back / up, leaning right], swinging by sway degrees, rate times a second.</summary>
public sealed class CutBone { public float At { get; set; } public float Until { get; set; } = 1e6f; public string Bone { get; set; } = "head"; public float[] Turn { get; set; } = { 0, 0, 0 }; public float[] Sway { get; set; } = Array.Empty<float>(); public float Rate { get; set; } = 1; public float Fade { get; set; } = 0.3f; }
/// <summary>Shooting at one thing for a while: a person, a machine, a thing, "zombies", "camera" or a place.</summary>
public sealed class CutShoot { public float At { get; set; } public float Until { get; set; } = 1e6f; public string To { get; set; } = ""; public float[] Where { get; set; } = Array.Empty<float>(); /// <summary>How often a shot hits, and how often a hit kills.</summary>
    public float Hits { get; set; } = 0.6f; public float Kills { get; set; } = 0.15f; /// <summary>Seconds between shots (0: as the gun fires, in bursts).</summary>
    public float Every { get; set; } }

public sealed class CutAnimal { public string Name { get; set; } = ""; public string Type { get; set; } = "wolf"; public float[][] Path { get; set; } = Array.Empty<float[]>(); public string Anim { get; set; } = ""; public int Count { get; set; } = 1; public float Spread { get; set; } = 3; public float From { get; set; } public float Until { get; set; } = 1e6f; }

/// <summary>What the format knows by name, for whoever checks or edits a scene.</summary>
public static class CutWords
{
    /// <summary>A voice that needs nobody in the shot: over the radio, over the picture.</summary>
    public static bool OffScreen(CutAct a) => a.What == "say" && (a.How is "radio" or "over" or "flat");
    public static readonly string[] Heights = { "", "ground", "stage", "sea" }, Shapes = { "box", "ball", "cylinder", "plane" }, Breaks = { "boom", "vanish", "fall" }, Hands = { "right", "left", "both" };
    /// <summary>What an action can wait for: "dead:ana", "broken:generator", "hit:tank:5" (so many shots), "near:ana:ben:3" (metres), "said:ana" (they finished their line), "zombies:10" (so many killed).</summary>
    public static readonly string[] When = { "dead", "broken", "hit", "near", "said", "zombies" };
    public static readonly string[] Bones = { "head", "neck", "spine1", "spine2", "spine3", "spine4", "pelvis", "l_clavicle", "l_upperarm", "l_forearm", "l_hand", "r_clavicle", "r_upperarm", "r_forearm", "r_hand", "l_hip", "l_knee", "l_foot", "l_toe", "r_hip", "r_knee", "r_foot", "r_toe", "jaw" };
    /// <summary>Rust's heads.</summary>
    public static readonly string[] Men = { "Adam", "Brian", "Carl", "David", "Edward", "Frank", "George", "Howard", "Ian", "James", "Mike", "Nick", "Oliver" }, Women = { "Amy", "Barbara", "Clem", "Daisy", "Emma", "Fiona", "Grace", "Hazel", "Imogen", "Jessica", "Karen", "Lucia", "Margaret" };
    /// <summary>Moves with a short name: (name, the game's clip, legs too, over and over).</summary>
    public static readonly (string name, string clip, bool full, bool loop)[] Moves =
    {
        ("wave", "3p_npc_wave_01", false, false), ("hello", "3p_npc_hi_01", false, false), ("bye", "3p_npc_bye_01", false, false), ("clap", "3p_gesture_clap", false, true), ("point", "3p_point", false, false), ("shrug", "3p_gesture_shrug", false, false), ("thumbs_up", "3p_gesture_thumbsup", false, false), ("thumbs_down", "3p_gesture_thumbsdown", false, false),
        ("ok", "3p_gesture_ok", false, false), ("hurry", "3p_gesture_hurry", false, false), ("victory", "3p_gesture_victory", false, false), ("no_no", "3p_gesture_nono_01", false, false), ("nod", "3p_npc_yes_01", false, false), ("shake_head", "3p_npc_no_01", false, false), ("shush", "3p_gesture_shush", false, false), ("throat", "3p_gesture_throatslit_01", false, false),
        ("watching_you", "3p_gesture_watchingyou_01", false, false), ("finger_gun", "3p_gesture_fingergun_03", false, false), ("beat_chest", "3p_gesture_beatchest", false, false), ("knuckles", "3p_gesture_knucklescrack_01", false, false), ("scratch", "3p_gesture_scratch", false, false), ("loser", "3p_gesture_loser_01", false, false), ("surrender", "3p_surrender", false, false),
        ("talk", "3p_npc_talk_01", false, true), ("talk_2", "3p_npc_talk_02", false, true), ("talk_3", "3p_npc_talk_03", false, true), ("listen", "3p_npc_listen_01", false, true), ("angry_talk", "3p_npc_angry_01", false, false), ("angry_talk_2", "3p_npc_angry_02", false, false), ("angry_talk_3", "3p_npc_angry_03", false, false), ("idle", "3p_npc_idle_02", false, true), ("idle_2", "3p_npc_idle_05", false, true),
        ("dance", "3p_hip_hop_dance", true, true), ("dance_2", "3p_silly_dance", true, true), ("dance_3", "3p_silly_dance_2", true, true), ("sit", "3p_sit_generic", true, true), ("sit_stool", "3p_sit_barstool_01", true, true), ("sit_throne", "3p_sit_throne", true, true), ("sit_beanbag", "3p_sit_beanbag", true, true), ("sit_beach", "3p_sit_beach_chair", true, true), ("sleep", "3p_gesture_sleeping", true, true), ("handcuffed", "idle_stand_handcuff", false, true),
    };
    /// <summary>An animation by its short name or its own: the clip and how it is played.</summary>
    public static (string clip, bool full, bool loop) Move(string name) { foreach (var m in Moves) if (m.name.Equals(name, StringComparison.OrdinalIgnoreCase)) return (m.clip, m.full, m.loop); return (name, false, false); }
}
