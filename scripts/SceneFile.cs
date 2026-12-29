// Copied from Rust Royale (libs/RoyaleCore/Bench), so the Scene Creator reads and checks a file the way the game does: change it there.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustBuild.Scene;

/// <summary>
/// A cut scene as somebody writes it: a JSON file of shots, played by the game with "--cutscene file.json" (play_cutscene.bat; GameView.Cutscene.cs
/// draws it). docs/CUTSCENES.md explains every word. Every place in a shot is [ahead, right, up] in metres, seen from the shot's stage; up is from the ground.
/// Read here, and checked: what is spelled wrong is named with the shot it is in.
/// </summary>
public sealed partial class CutsceneFile
{
    public string Name { get; set; } = "";
    /// <summary>The map to play it on: a file beside the JSON or a full path; empty: the map built into the game.</summary>
    public string Map { get; set; } = "";
    /// <summary>Black bars above and below (a share of the picture's height, each); 0: none.</summary>
    public float Bars { get; set; } = 0.11f;
    public Dictionary<string, CutCast> Cast { get; set; } = new();
    /// <summary>Named stages: [x, z, degrees the stage looks (0 = north, clockwise)], or one at any height (CutSpot).</summary>
    public Dictionary<string, CutSpot> Places { get; set; } = new();
    /// <summary>Scenery with a name, put up in any shot that lists it under "sets" (a space station, a camp).</summary>
    public Dictionary<string, List<CutProp>> Sets { get; set; } = new();
    public List<CutShot> Shots { get; set; } = new();
    [JsonIgnore] public float Seconds => Shots.Sum(s => s.Seconds);

    /// <summary>What an action may be.</summary>
    public static readonly string[] Whats =
    {
        "title", "text", "black", "flash", "shake", "sting", "music", "sound", "hour", "weather",
        "boom", "rocket", "kill", "caught", "kill_zombies", "remove", "finisher", "feast", "use", "radio",
        "house", "upgrade", "blast_house", "put", "take", "fire", "smoke", "extraction", "wreck", "zone", "hit",
        "say", "shoot", "stop", "throw", "hold", "effect", "break", "time", "feel", "move", "look", "light",
    };
    public static readonly string[] Modes = { "walk", "fall", "chute", "down", "dead", "swim", "ride" };
    public static readonly string[] Weathers = { "", "auto", "clear", "overcast", "fog", "rain", "storm" };
    static readonly JsonSerializerOptions Opt = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>Reads one. Null: not readable; wrong says what is the matter (also with one that can be played all the same).</summary>
    public static CutsceneFile Read(string json, out List<string> wrongs)
    {
        var wrong = wrongs = new List<string>(); CutsceneFile f;
        try { f = JsonSerializer.Deserialize<CutsceneFile>(json, Opt); } catch (JsonException e) { wrong.Add($"line {(e.LineNumber ?? 0) + 1}: {e.Message}"); return null; }
        if (f == null || f.Shots.Count == 0) { wrong.Add("no shots in it"); return null; }
        for (int i = 0; i < f.Shots.Count; i++)
        {
            var s = f.Shots[i]; string at = $"shot {i + 1} ({(s.Name.Length > 0 ? s.Name : "no name")})"; void Bad(string w, List<string> to) => to.Add($"{at}: {w}");
            if (s.Seconds <= 0 || s.Seconds > 600) { Bad($"seconds is {s.Seconds}", wrong); s.Seconds = 5; }
            if (s.Speed <= 0) { Bad("speed must be more than 0", wrong); s.Speed = 1; }
            if (!Weathers.Contains(s.Weather)) Bad($"weather \"{s.Weather}\" (one of {string.Join(", ", Weathers.Skip(1))})", wrong);
            Free(f, s, w => Bad(w, wrong));
            if (s.Camera.Length == 0 && s.Follow == null && s.Cabin == null) Bad("no camera, follow or cabin: nothing to look from", wrong);
            foreach (var c in s.Camera) if (c.Length < 7) Bad("a camera key is [seconds, ahead, right, up, look ahead, look right, look up] and maybe a field of view", wrong);
            s.Camera = s.Camera.Where(c => c.Length >= 7).OrderBy(c => c[0]).ToArray(); var who = new HashSet<string>(s.People.Select(p => p.Who)); var things = Things(f, s); if (s.Keep && i > 0) foreach (var t in Things(f, f.Shots[i - 1])) things.Add(t);
            if (s.Zombies is { Who.Length: > 0 } hz && !who.Contains(hz.Who)) Bad($"zombies: nobody called \"{hz.Who}\" is in this shot", wrong);
            if (s.Follow != null && !who.Contains(s.Follow.Who) && !things.Contains(s.Follow.Who)) Bad($"follow: nobody called \"{s.Follow.Who}\" is in this shot", wrong);
            foreach (var p in s.People)
            {
                if (p.Who.Length == 0) Bad("one of the people has no \"who\"", wrong); if (!Modes.Contains(p.Mode)) Bad($"{p.Who}: mode \"{p.Mode}\" (one of {string.Join(", ", Modes)})", wrong);
                if (p.Path.Length == 0 || p.Path.Any(k => k.Length < 3)) { Bad($"{p.Who}: its path is a list of [seconds, ahead, right] and maybe up", wrong); p.Path = p.Path.Where(k => k.Length >= 3).ToArray(); if (p.Path.Length == 0) p.Path = new[] { new float[] { 0, 5, 0 } }; }
                foreach (var g in new[] { p.Gun, f.Cast.GetValueOrDefault(p.Who)?.Gun ?? "" }) if (g.Length > 0 && g != "radio" && Items.ItemDefs.Get(g) == null) Bad($"{p.Who}: no item \"{g}\"", wrong);
            }
            foreach (var a in s.Do)
            {
                if (!Whats.Contains(a.What)) Bad($"at {a.At}: \"{a.What}\" is nothing I know (one of {string.Join(", ", Whats)})", wrong);
                if (a.What is "finisher" && !Enum.TryParse<Combat.Finishers.Move>(a.How, true, out _)) Bad($"no finisher \"{a.How}\" (one of {string.Join(", ", Enum.GetNames<Combat.Finishers.Move>())})", wrong);
                if (a.What is "feast" or "caught" && !(a.What == "caught" && a.How.Length == 0) && !Enum.TryParse<Combat.Finishers.Feast>(a.How, true, out _)) Bad($"no feast \"{a.How}\" (one of {string.Join(", ", Enum.GetNames<Combat.Finishers.Feast>())})", wrong);
                if (a.What is "put" && Items.ItemDefs.Get(a.Item) == null) Bad($"put: no item \"{a.Item}\"", wrong); foreach (var name in new[] { a.Who, a.On }) if (name.Length > 0 && !who.Contains(name) && !(name == a.Who && CutWords.OffScreen(a)) && !(name == a.On && a.What != "finisher" && things.Contains(name)) && !(name == "zombies" && a.What == "shoot") && !(name == "camera" && a.What is "shoot" or "look")) Bad($"{a.What}: nobody called \"{name}\" is in this shot", wrong); if (a.What is "caught" && a.Who.Length == 0) Bad("caught: \"who\" is missing", wrong); if (a.What is "finisher" && (a.Who.Length > 0) != (a.On.Length > 0)) Bad("finisher: \"who\" does it and \"on\" whom: both or neither", wrong);
            }
        }
        foreach (var (k, c) in f.Cast) foreach (var w in c.Wear) if (Items.ItemDefs.Get(w.Split(':')[0]) == null && !RustWear(w)) wrong.Add($"cast {k}: no item \"{w}\"");
        foreach (var (k, c) in f.Cast) if (c.Look is { Head.Length: > 0 } l && !l.Head.Contains('.') && !(l.Female ? CutWords.Women : CutWords.Men).Contains(l.Head)) wrong.Add($"cast {k}: no {(l.Female ? "woman's" : "man's")} head \"{l.Head}\" (one of {string.Join(", ", l.Female ? CutWords.Women : CutWords.Men)})");
        foreach (var (k, p) in f.Places) { if (p.Bad) wrong.Add($"place \"{k}\": it wants at least x and z"); if (!CutWords.Heights.Contains(p.Heights)) wrong.Add($"place \"{k}\": heights \"{p.Heights}\" (ground, stage or sea)"); }
        foreach (var (k, l) in f.Sets) foreach (var p in l) Prop(p, w => wrong.Add($"set {k}: {w}"));
        return f;
    }
}

public sealed class CutCast { public string[] Wear { get; set; } = Array.Empty<string>(); public string Gun { get; set; } = ""; public string[] Carry { get; set; } = Array.Empty<string>(); public CutFaceLook Look { get; set; } }

public sealed class CutShot
{
    public string Name { get; set; } = ""; public float Seconds { get; set; } = 10;
    /// <summary>A name of "places", a town or monument of the map, "open" (a level, open place), "open near Queenstown" or "" (where the last shot was).</summary>
    public string Place { get; set; } = "";
    /// <summary>The scene's clock runs this many times as fast (building a base in half a minute). The camera's clock does not.</summary>
    public float Speed { get; set; } = 1;
    public float Hour { get; set; } = -1; public string Weather { get; set; } = "";
    public float FadeIn { get; set; } = 0.4f; public float FadeOut { get; set; } = 0.4f;
    /// <summary>Seconds of black before it, for the land there to load (a new place far away wants 4 or more).</summary>
    public float Wait { get; set; }
    /// <summary>How unsteady the hand is that holds the camera (0..1), and the field of view.</summary>
    public float Handheld { get; set; } = 0.15f; public float Fov { get; set; } = 60;
    /// <summary>How bright the picture is developed (1: as the game shows it; a night wants 2 to 4).</summary>
    public float Exposure { get; set; } = 1;
    /// <summary>[seconds, ahead, right, up, look ahead, look right, look up, (field of view)]</summary>
    public float[][] Camera { get; set; } = Array.Empty<float[]>();
    public CutFollow Follow { get; set; } public CutCabin Cabin { get; set; }
    public List<CutActor> People { get; set; } = new(); public CutZombies Zombies { get; set; } public List<CutMachine> Machines { get; set; } = new(); public List<CutAct> Do { get; set; } = new();
    /// <summary>What "up" is measured from in this shot (as a place's "heights"); empty: as the place has it.</summary>
    public string Heights { get; set; } = "";
    /// <summary>The camera's places are from this one (a person, a machine, a thing) and go and turn with it; look_at: it looks at this one, wherever it goes (the key's look is then from there).</summary>
    public string CameraOn { get; set; } = ""; public string LookAt { get; set; } = ""; /// <summary>Metres that are sharp, and how soft the rest is (0: all of it sharp); focus_on: whoever is kept sharp.</summary>
    public float Focus { get; set; } public float Blur { get; set; } public string FocusOn { get; set; } = "";
    public string[] Sets { get; set; } = Array.Empty<string>(); public List<CutProp> Props { get; set; } = new(); public List<CutLight> Lights { get; set; } = new(); public List<CutAnimal> Animals { get; set; } = new(); public CutSky Sky { get; set; }
    /// <summary>Keep the houses, things and craters of the shot before (the same place).</summary>
    public bool Keep { get; set; }
}

/// <summary>The camera goes with somebody: so far behind, to the right and above, looking so far ahead of them.</summary>
public sealed class CutFollow { public string Who { get; set; } = ""; public float Behind { get; set; } = 4; public float Right { get; set; } = 0.8f; public float Up { get; set; } = 1.6f; public float Ahead { get; set; } = 8; public float LookUp { get; set; } = 1.2f; /// <summary>Degrees it goes round them in the shot.</summary>
    public float Turn { get; set; } public bool Eyes { get; set; } }

/// <summary>The cargo plane's hold before the jump. Times are seconds of the shot.</summary>
public sealed class CutCabin
{
    public int People { get; set; } = 24;
    /// <summary>Somebody opposite looks at you and draws a thumb across the throat; the engine blows up; everything goes dark (-1: not).</summary>
    public float Gesture { get; set; } = -1; public float Explode { get; set; } = -1; public float Dark { get; set; } = -1;
    /// <summary>Where your eyes go: [seconds, degrees to the right, degrees up]; empty: they wander.</summary>
    public float[][] Look { get; set; } = Array.Empty<float[]>(); public float Rough { get; set; } = 0.6f;
}

public sealed class CutActor
{
    public string Who { get; set; } = ""; public string Gun { get; set; } = "";
    /// <summary>[seconds, ahead, right, (up)]: they walk or run from one to the next.</summary>
    public float[][] Path { get; set; } = Array.Empty<float[]>();
    public string Mode { get; set; } = "walk";
    /// <summary>"zombies" (the nearest), "who:name", or "" (the way they go); face: [ahead, right, up] to look at while nothing is aimed at.</summary>
    public string Aim { get; set; } = ""; public float[] Face { get; set; } = Array.Empty<float>();
    /// <summary>[from, to] seconds.</summary>
    public float[][] Fire { get; set; } = Array.Empty<float[]>(); public float[][] Crouch { get; set; } = Array.Empty<float[]>();
    /// <summary>How often a shot kills what it is aimed at (0..1).</summary>
    public float Kills { get; set; } = 0.25f;
    /// <summary>So many alike round that path, each this far apart at most.</summary>
    public int Count { get; set; } = 1; public float Spread { get; set; } = 3; /// <summary>Floor: on this floor of the last house built (1: its ground floor); with "face" they shoot only out of that side.</summary>
    /// <summary>They stand on whatever is solid there (a roof, a bridge, scenery): the path's up is from the ground or the stage, and they go down to what is under it.</summary>
    public bool Stand { get; set; } /// <summary>A curve through the path's places, not straight from one to the next.</summary>
    public bool Smooth { get; set; } /// <summary>[seconds, degrees]: which way they face, whatever else.</summary>
    public float[][] Turns { get; set; } = Array.Empty<float[]>(); public float[][] Prone { get; set; } = Array.Empty<float[]>();
    /// <summary>In a seat of this machine (0: at the controls), or along with this machine, thing or person: the path is then from there.</summary>
    public string Seat { get; set; } = ""; public int SeatNo { get; set; } public string On { get; set; } = "";
    public List<CutFeel> Feel { get; set; } = new(); public List<CutMouth> Mouth { get; set; } = new(); public List<CutLook> Look { get; set; } = new(); public List<CutBody> Body { get; set; } = new(); public List<CutHand> Hands { get; set; } = new(); public List<CutBone> Bones { get; set; } = new(); public List<CutShoot> Shoot { get; set; } = new();
    public bool Blink { get; set; } = true;
    public int Floor { get; set; } public float From { get; set; } public float Until { get; set; } = 1e6f;
}

public sealed class CutZombies
{
    public int Count { get; set; } = 40; /// <summary>They come at this place [ahead, right] and stop so far from it.</summary>
    public float[] Goal { get; set; } = { 0, 0 }; /// <summary>Or after this one of the people, wherever they run.</summary>
    public string Who { get; set; } = ""; public float Stop { get; set; } = 3; public float Near { get; set; } = 20; public float Far { get; set; } = 60; /// <summary>Degrees they come from (0: from ahead), and how wide.</summary>
    public float Way { get; set; } public float Wide { get; set; } = 90; public float[] Speed { get; set; } = { 3, 7 }; public float From { get; set; } public float Until { get; set; } = 1e6f; public bool Refill { get; set; } = true;
}

/// <summary>Something that drives or flies: motorbike, horse, minicopter, scrap_heli, patrol_heli, chinook, tank, rhib ... or plane (with "burning").</summary>
public sealed class CutMachine { public string Type { get; set; } = "minicopter"; public float[][] Path { get; set; } = Array.Empty<float[]>(); public bool Rider { get; set; } = true; public bool Burning { get; set; } /// <summary>Up is above the sea, not the ground under it (a level flight).</summary>
    public bool Level { get; set; } /// <summary>A plane: the last place of its path is on the ground, where it hits.</summary>
    public bool Crash { get; set; } public string Name { get; set; } = ""; /// <summary>[seconds, degrees, nose up, lean right]: how it is turned, whatever its path says.</summary>
    public float[][] Turns { get; set; } = Array.Empty<float[]>(); /// <summary>A curve through its places, and up measured as the shot measures it.</summary>
    public bool Smooth { get; set; } /// <summary>So many shots blow it up (0: it lasts).</summary>
    public int Hits { get; set; } public float From { get; set; } public float Until { get; set; } = 1e6f; }

public sealed class CutAct
{
    /// <summary>It waits for something (CutWords.When); "at" is then so many seconds after it.</summary>
    public string When { get; set; } = "";
    public float At { get; set; } public string What { get; set; } = "";
    public float[] Where { get => _where ?? new float[] { 10, 0, 0 }; set => _where = value; } float[] _where; /// <summary>A place was written.</summary>
    [JsonIgnore] public bool HasWhere => _where != null; public float[] To { get; set; } = Array.Empty<float>();
    public string Who { get; set; } = ""; /// <summary>A finisher: on whom ("who" does it).</summary>
    public string On { get; set; } = ""; public string How { get; set; } = ""; public string Item { get; set; } = ""; public string Text { get; set; } = ""; public string About { get; set; } = "";
    public float Secs { get; set; } = 3; public float Reach { get; set; } = 6; public float Power { get; set; } = 1; public float Yaw { get; set; }
    /// <summary>So many times, this long after one another, each up to spread metres off.</summary>
    public int Times { get; set; } = 1; public float Every { get; set; } = 0.5f; public float Spread { get; set; }
    /// <summary>A house: wide, deep, floors, what of (twig, wood, stone, metal, armored).</summary>
    public int[] Size { get; set; } = { 2, 2, 1 }; public string Grade { get; set; } = "wood";
}
