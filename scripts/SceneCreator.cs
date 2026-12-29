using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using RustBuild.Scene;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Scene Creator (Tools ▸ Entities ▸ Scene Creator…): cut scenes for Rust Royale, made on the open map and played here as they are made.
//
// A scene is one JSON file: a cast (clothes, heads, guns), places (stages on the map or at any height), sets (scenery out of shapes and Rust prefabs) and
// shots. A shot has a camera, people with walking paths, faces, looks, gestures, hands and shooting, machines, scenery, lights, a sky, and a list of what
// happens and when: voice clips (the lips follow the sound), explosions, titles, triggers. The game plays the file ("--cutscene file.json").
//   SceneCreator.cs          the scene as JSON, what every part of it can hold (SceKinds), the window: tree, form, files, undo
//   SceneCreatorTimeline.cs  the timeline under it
//   SceneCreatorMap.cs       clicking places and paths on the map, the lines and handles drawn there
//   SceneCreatorPlay.cs      the preview: animated people with moving faces, vehicles, scenery, camera, voices
//   SceneFace.cs, SceneFile.cs, SceneParts.cs, SceneFileCheck.cs   the game's own reader and checks (copies)
// Keys of the file this window does not know are kept as they were. The scene is not part of the map and stays open when another map is opened.
public partial class Main
{
    /// <summary>One value of a part of a scene. Key: a name, "#3" a number of a key (a list), "@name" the name it is listed under.</summary>
    sealed record SceF(string Key, string Label, string Type, string Tip = "", object Def = null, double Min = 0, double Max = 100000, double Step = 0.1, string Opt = "");
    /// <summary>Lists inside a part: the property, what is in it, and what the tree calls it.</summary>
    sealed record SceKid(string Key, string Kind, string Title, bool Always = false);
    sealed class SceKind { public string One = "", Tip = ""; public SceF[] F = Array.Empty<SceF>(); public SceKid[] Kids = Array.Empty<SceKid>(); public Func<Main, JsonNode> New; public Func<JsonNode, string> Label = _ => ""; }

    static string SceS(JsonNode n, string key) => n is JsonObject o ? MisStr(o[key]) ?? "" : "";
    static double SceN(JsonNode n, string key, double def = 0) => SceGet(n, key) is { } v ? MisNum(v) ?? def : def;
    static JsonNode SceGet(JsonNode n, string key) => n switch { JsonArray a when key.StartsWith('#') => int.Parse(key[1..]) is var i && i < a.Count ? a[i] : null, JsonObject o => o[key], _ => null };
    static string SceSec(JsonNode n, string key) => SceN(n, key).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s";

    static readonly SceF SceAtF = new("at", "At", "num", "Seconds from the start of the shot", 0.0, 0, 600, 0.05), SceFromF = new("from", "From", "num", "When it is there at all (seconds)", 0.0, 0, 600), SceUntil = new("until", "Until", "num", "When it ends (seconds; left at the end: never)", 1e6, 0, 1e6);
    static SceF[] SceSeq(params object[] l) => l.SelectMany(x => x is SceF f ? new[] { f } : (SceF[])x).ToArray();

    static readonly Dictionary<string, SceKind> SceKinds = new()
    {
        ["scene"] = new()
        {
            One = "Scene", Tip = "The whole film. Its parts are on the left.", Label = n => SceS(n, "name"),
            F = new SceF[] { new("name", "Name", "text", "Shown in the game's log only"), new("map", "Map", "text", "Empty: the game's own map, New Zealand. Else the name of a .map file beside the scene"), new("bars", "Black bars", "num", "Above and below, each a share of the picture's height", 0.11, 0, 0.3, 0.01) },
            Kids = new SceKid[] { new("cast", "cast", "Cast", true), new("places", "place", "Places", true), new("sets", "set", "Scenery sets", true), new("shots", "shot", "Shots", true) },
        },
        ["cast"] = new()
        {
            One = "Player", Tip = "Somebody who can be in any shot, always looking the same.", New = _ => new JsonObject { ["wear"] = new JsonArray("hoodie", "pants", "shoes.boots"), ["look"] = new JsonObject { ["head"] = "George", ["hair"] = 2 } },
            F = new SceF[] { new("@name", "Name", "text", "What the shots call them"), new("wear", "Clothes", "list", "Item names. Any Rust clothes work; what the player's Rust files do not have is replaced by the nearest", Opt: "wear"), new("gun", "In the hands", "combo", "A weapon", "", Opt: "gun"), new("carry", "Carried", "list", "Guns on their back and hip", Opt: "gun"),
                new("look/female", "Woman", "bool", "", false), new("look/head", "Head", "combo", "Empty: one by their name", "", Opt: "heads"), new("look/hair", "Hair", "int", "Women: 0 none, 1 grey, 2 shaved, 3 short, 4 cropped, 5 and 6 tied back. Men: 0 none, 1 shaved, 2 short, 3 tied back. -1: by their name", -1.0, -1, 8, 1), new("look/beard", "Beard", "int", "0 none, 1 short, 2 long, -1: by their name", -1.0, -1, 4, 1) },
        },
        ["place"] = new()
        {
            One = "Place", Tip = "A stage: everything in a shot is measured from it, ahead, to the right and up.", New = m => m.SceHere(),
            F = new SceF[] { new("@name", "Name", "text", "What the shots call it"), new("#world", "Position", "place", "x and z on the map, and the height over the sea. Pick it on the map, or put it where you look"), new("turn", "Looks", "num", "The way the stage looks: degrees, 0 north, 90 east", 0.0, -360, 360, 1),
                new("heights", "Up is from", "choice", "ground: the ground under each point. stage: the stage's own height. sea: the sea. Use stage or sea on towers, bridges and in the air", "", Opt: ",ground,stage,sea"), new("clear", "Trees cleared", "num", "Within so many metres", 0.0, 0, 200, 1), new("clear_ahead", "…so far ahead", "num", "Of a point so far ahead of the stage", 0.0, -100, 200, 1) },
        },
        ["set"] = new() { One = "Scenery set", Tip = "Scenery for any shot that lists it. Add things to it.", New = _ => new JsonArray(), F = new SceF[] { new("@name", "Name", "text", "What the shots call it") }, Kids = new SceKid[] { new("", "prop", "Things", true) } },
        ["prop"] = new()
        {
            One = "Thing", Tip = "Scenery: a plain shape, any Rust prefab, or an item.", New = m => new JsonObject { ["prefab"] = "box", ["at"] = m.SceAhead(8), ["size"] = new JsonArray(2, 1, 2), ["colour"] = "#7a8088" }, Label = n => (SceS(n, "name") is { Length: > 0 } s ? s + ": " : "") + System.IO.Path.GetFileNameWithoutExtension(SceS(n, "prefab") + SceS(n, "item")),
            F = new SceF[] { new("name", "Name", "text", "Needed when somebody is to shoot at it, look at it or ride on it", ""), new("prefab", "What", "combo", "box, ball, cylinder, plane, or a Rust prefab: its path, or its last part", "", Opt: "prefab"), new("item", "…or an item", "combo", "An item as it lies in the world", "", Opt: "item"), new("at", "Where", "vec", "Metres ahead, right and up of the stage"), new("turn", "Turned", "deg3", "Degrees clockwise, nose up, leaning right"), new("size", "Size", "size", "Metres wide (left to right), high and deep for a shape; how many times its size for a prefab"),
                new("colour", "Colour", "colour", "Shapes", ""), new("metal", "Metal", "num", "Shapes: 0 to 1", 0.0, 0, 1, 0.05), new("glow", "Glows", "num", "Shapes: 4 is a lamp", 0.0, 0, 20, 0.1), new("grade", "Grade", "choice", "Building blocks", "", Opt: ",twig,wood,stone,metal,armored"),
                new("repeat", "Repeated", "six", "How many ahead, right and up, and how many metres apart: a floor out of one tile"), new("solid", "Solid", "bool", "People can stand on it, shots stop at it", true), new("hits", "Breaks after", "int", "So many shots (0: it lasts)", 0.0, 0, 1000, 1), new("breaks", "…and then", "choice", "", "boom", Opt: "boom,vanish,fall"),
                new("on", "Rides on", "combo", "A person, a machine or another thing: Where is then from there", "", Opt: "names"), new("bone", "…held to", "combo", "A bone of that person", "", Opt: "bones"), new("spin", "Spins", "num", "Degrees a second", 0.0, -3600, 3600, 5), new("smooth", "Smooth path", "bool", "A curve through the points of its path", true), SceFromF, SceUntil },
            Kids = new SceKid[] { new("path", "path3", "Path"), new("turns", "turns", "Turning") },
        },
        ["shot"] = new()
        {
            One = "Shot", Tip = "One uninterrupted picture. Add a camera, people and what happens.", New = m => new JsonObject { ["name"] = "shot" + (m.SceShots().Count + 1), ["seconds"] = 8, ["camera"] = new JsonArray { m.SceCamKey(0) }, ["people"] = new JsonArray(), ["do"] = new JsonArray() }, Label = n => SceS(n, "name") + "  " + SceN(n, "seconds", 10).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s",
            F = new SceF[] { new("name", "Name", "text", "Short, and its own"), new("place", "Place", "combo", "One of your places, a town or monument of the map, \"open\". Empty: where the last shot was", "", Opt: "places"), new("seconds", "Seconds", "num", "4 to 12 is a good shot", 10.0, 0.5, 600, 0.5), new("wait", "Loading time", "num", "Seconds of black before it at most: 5 to 7 at a place not used before", 0.0, 0, 30, 0.5), new("sets", "Scenery sets", "list", "Put up in this shot", Opt: "sets"),
                new("hour", "Hour", "num", "0 to 24; -1: as the shot before", -1.0, -1, 24, 0.25), new("weather", "Weather", "choice", "Empty: as the shot before", "", Opt: ",clear,overcast,fog,rain,storm,auto"), new("exposure", "Brightness", "num", "Dusk 1.8 to 2.2, night 2 to 4", 1.0, 0.1, 10, 0.1), new("fov", "Field of view", "num", "24 to 35 a close-up, 50 to 60 normal, 70 wide", 60.0, 5, 120, 1), new("handheld", "Unsteady", "num", "0 a tripod, 1 in the middle of a fight", 0.15, 0, 2, 0.05),
                new("fade_in", "Fade in", "num", "0: a hard cut", 0.4, 0, 10, 0.1), new("fade_out", "Fade out", "num", "0: a hard cut", 0.4, 0, 10, 0.1), new("speed", "Scene runs", "num", "Times as fast as the camera and the texts", 1.0, 0.05, 20, 0.05), new("keep", "Keep what stands", "bool", "Houses, fires and craters of the shot before", false), new("heights", "Up is from", "choice", "Empty: as the place says", "", Opt: ",ground,stage,sea"),
                new("camera_on", "Camera rides on", "combo", "The camera's places are from this one and turn with it", "", Opt: "names"), new("look_at", "Camera looks at", "combo", "Always at this one", "", Opt: "names"), new("focus_on", "Sharp", "combo", "This one is sharp, the rest soft", "", Opt: "names"), new("blur", "…how soft", "num", "0.2 to 0.5", 0.0, 0, 1, 0.05) },
            Kids = new SceKid[] { new("camera", "camkey", "Camera", true), new("follow", "follow", "Camera follows"), new("people", "person", "People", true), new("do", "act", "What happens", true), new("machines", "machine", "Machines"), new("props", "prop", "Scenery"), new("lights", "light", "Lights"), new("animals", "animal", "Animals"), new("zombies", "zombies", "Zombies"), new("sky", "sky", "Sky") },
        },
        ["camkey"] = new() { One = "Camera key", Tip = "Where the camera is at this second, and what it looks at. It glides through all of them.", New = m => m.SceCamKey(m._sceT), Label = n => SceSec(n, "#0"),
            F = new SceF[] { new("#0", "At", "num", "Seconds", 0.0, 0, 600, 0.05), new("#1", "Camera", "vec", "Ahead, right, up"), new("#4", "Looks at", "vec", "Ahead, right, up"), new("#7", "Field of view", "num", "0: the shot's", 0.0, 0, 120, 1), new("#8", "Roll", "num", "Degrees", 0.0, -180, 180, 1), new("", "Take the view", "camview", "This key becomes what you see now") } },
        ["follow"] = new() { One = "Camera follows", Tip = "Instead of camera keys: it goes with somebody.", New = m => new JsonObject { ["who"] = m.SceNames(true).FirstOrDefault() ?? "" }, Label = n => SceS(n, "who"),
            F = new SceF[] { new("who", "Whom", "combo", "", "", Opt: "names"), new("behind", "Behind", "num", "Metres; less than 0: in front of them", 4.0, -50, 50), new("right", "Right", "num", "", 0.8, -50, 50), new("up", "Up", "num", "", 1.6, -50, 50), new("ahead", "Looks ahead", "num", "At a point so far ahead of them", 8.0, -100, 100), new("look_up", "…so high", "num", "", 1.2, -50, 50), new("turn", "Goes round", "num", "Degrees in the shot", 0.0, -720, 720, 5), new("eyes", "Their eyes", "bool", "Through their eyes", false) } },
        ["person"] = new()
        {
            One = "Person", Tip = "Somebody in this shot. Give them a path, then faces, looks, moves and shooting.", New = m => new JsonObject { ["who"] = m.SceNewWho(), ["path"] = new JsonArray { m.SceKeyAhead(5) } }, Label = n => SceS(n, "who"),
            F = new SceF[] { new("who", "Who", "combo", "A name of the cast, or any other name for an extra", "", Opt: "cast"), new("mode", "Moves", "choice", "", "walk", Opt: "walk,fall,chute,swim,down,dead"), new("gun", "In the hands", "combo", "Empty: as the cast says", "", Opt: "gun"), new("stand", "Stands on things", "bool", "On whatever is solid under the point: a roof, a bridge, your scenery", false), new("smooth", "Curved path", "bool", "", false), new("seat", "Sits in", "combo", "A machine of this shot (by its name)", "", Opt: "machinenames"), new("seat_no", "…seat", "int", "0 at the controls", 0.0, 0, 20, 1), new("on", "Goes with", "combo", "A machine or thing that carries them: the path is then from there", "", Opt: "names"),
                new("aim", "Aims at", "combo", "zombies (the nearest), or who:name", "", Opt: "aim"), new("fire", "Fires", "spans", "Seconds from-to, as 1-4, 6-8 (needs Aims at). Shooting at one thing: add Shooting"), new("kills", "Kills", "num", "How often a shot kills what they aim at", 0.25, 0, 1, 0.05), new("face", "Faces", "vec", "A point they look at while they stand"), new("crouch", "Crouches", "spans", "Seconds from-to, as 1-4, 6-8"), new("prone", "Lies down", "spans", "Seconds from-to"), new("count", "How many", "int", "So many alike; only the first wears the cast's clothes", 1.0, 1, 60, 1), new("spread", "…spread", "num", "Metres off the path at most", 3.0, 0, 50), new("floor", "On floor", "int", "Of the last house built: 1 is the ground floor", 0.0, 0, 10, 1), new("blink", "Blinks", "bool", "", true), SceFromF, SceUntil },
            Kids = new SceKid[] { new("path", "path3", "Path", true), new("feel", "feel", "Face"), new("look", "look", "Looks at"), new("body", "move", "Moves"), new("shoot", "shoot", "Shooting"), new("hands", "hand", "Hands"), new("turns", "turns", "Facing"), new("bones", "bone", "Bones"), new("mouth", "mouth", "Mouth by hand") },
        },
        ["path3"] = new() { One = "Point", Tip = "Where it is at this second. Walking is 1.5 to 2.8 m/s, running 4 to 5.5.", New = m => m.SceKeyAhead(5), Label = n => SceSec(n, "#0"), F = new SceF[] { new("#0", "At", "num", "Seconds", 0.0, 0, 6000, 0.05), new("#1", "Where", "vec", "Ahead, right, up") } },
        ["turns"] = new() { One = "Turn", Tip = "Which way it faces from this second on.", New = m => new JsonArray { MisR(m._sceT), 0 }, Label = n => SceSec(n, "#0"), F = new SceF[] { new("#0", "At", "num", "Seconds", 0.0, 0, 6000, 0.05), new("#1", "Degrees", "num", "Clockwise from the way the stage looks", 0.0, -3600, 3600, 5), new("#2", "Nose up", "num", "", 0.0, -360, 360, 1), new("#3", "Leans right", "num", "", 0.0, -360, 360, 1) } },
        ["feel"] = new() { One = "Face", Tip = "Their face from this second on, until the next.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["how"] = "happy" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "how"),
            F = new SceF[] { SceAtF, new("how", "Expression", "choice", "", "neutral", Opt: "expressions"), new("power", "How much", "num", "", 1.0, 0, 1.5, 0.05), new("secs", "Comes in", "num", "Seconds", 0.4, 0, 10, 0.05), new("parts", "Parts", "parts", "Single parts of the face on top of it") } },
        ["mouth"] = new() { One = "Mouth", Tip = "A mouth shape by hand. A voice clip moves the lips by itself.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["how"] = "aa" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "how"), F = new SceF[] { SceAtF, new("how", "Shape", "choice", "", "rest", Opt: "mouths"), new("power", "How much", "num", "", 1.0, 0, 1.5, 0.05), new("secs", "Seconds", "num", "", 0.12, 0, 10, 0.02) } },
        ["look"] = new() { One = "Look", Tip = "Where their eyes and head go from this second on.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["to"] = "camera" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "to"), F = new SceF[] { SceAtF, new("to", "At whom", "combo", "Somebody, something, or camera", "", Opt: "namescam"), new("where", "…or where", "vec", "A point"), new("head", "Head turns", "num", "0: only the eyes", 0.8, 0, 1, 0.05), new("secs", "Takes", "num", "Seconds", 0.35, 0, 10, 0.05) } },
        ["move"] = new() { One = "Move", Tip = "A gesture, a dance, sitting: any of the game's animations over what they do.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["clip"] = "wave" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "clip"), F = new SceF[] { SceAtF, new("clip", "Animation", "combo", "One of the list, or any animation name of the game (3p_…)", "", Opt: "moves"), new("secs", "Seconds", "num", "0: once through", 0.0, 0, 600), new("loop", "Again and again", "bool", "", false), new("full", "Whole body", "bool", "The legs too", false), new("speed", "Speed", "num", "", 1.0, 0.05, 10, 0.05), new("power", "How much", "num", "", 1.0, 0, 1, 0.05), new("fade", "Fades", "num", "Seconds in and out", 0.25, 0, 5, 0.05), new("skip", "Begins at", "num", "Seconds into the animation", 0.0, 0, 60) } },
        ["hand"] = new() { One = "Hand", Tip = "A hand goes somewhere: to a place, to somebody, to their own head.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["until"] = MisR(m._sceT + 2), ["hand"] = "right", ["to"] = "me", ["bone"] = "head" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "hand"),
            F = new SceF[] { SceAtF, SceUntil, new("hand", "Hand", "choice", "", "right", Opt: "right,left,both"), new("to", "To whom", "combo", "Somebody, something, or me: their own body", "", Opt: "namesme"), new("bone", "…which part", "combo", "", "", Opt: "bones"), new("where", "Where", "vec", "From their feet; with To whom: so far beside it"), new("fist", "Fist", "bool", "", false), new("power", "How far", "num", "", 1.0, 0, 1, 0.05), new("fade", "Takes", "num", "Seconds", 0.3, 0, 5, 0.05) } },
        ["bone"] = new() { One = "Bone", Tip = "One bone turned by hand, over whatever moves it.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["bone"] = "head", ["turn"] = new JsonArray(20, 0, 0) }, Label = n => SceSec(n, "at") + "  " + SceS(n, "bone"), F = new SceF[] { SceAtF, SceUntil, new("bone", "Bone", "choice", "", "head", Opt: "bones"), new("turn", "Turned", "deg3", "Degrees to the right, up, leaning right"), new("sway", "Sways", "deg3", "Degrees it swings by"), new("rate", "…a second", "num", "Times", 1.0, 0, 20), new("fade", "Takes", "num", "Seconds", 0.3, 0, 5, 0.05) } },
        ["shoot"] = new() { One = "Shooting", Tip = "They shoot at one thing for a while. They need a gun.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["until"] = MisR(m._sceT + 2), ["to"] = "" }, Label = n => SceSec(n, "at") + "  " + SceS(n, "to"), F = new SceF[] { SceAtF, SceUntil, new("to", "At whom", "combo", "Somebody, a machine, a thing, zombies or camera", "", Opt: "namesshoot"), new("where", "…or where", "vec", "A point"), new("hits", "Hits", "num", "How often a shot hits", 0.6, 0, 1, 0.05), new("kills", "Kills", "num", "How often a hit kills. 0: you decide who dies", 0.15, 0, 1, 0.05), new("every", "Every", "num", "Seconds between shots (0: as the gun fires, in bursts)", 0.0, 0, 10, 0.05) } },
        ["machine"] = new()
        {
            One = "Machine", Tip = "Something that drives or flies. Give it a name and people can sit in it.", New = m => new JsonObject { ["type"] = "minicopter", ["name"] = "mini", ["rider"] = false, ["smooth"] = true, ["path"] = new JsonArray { m.SceKeyAhead(12, 4) } }, Label = n => SceS(n, "type") + (SceS(n, "name").Length > 0 ? " " + SceS(n, "name") : ""),
            F = new SceF[] { new("type", "What", "choice", "", "minicopter", Opt: "machines"), new("name", "Name", "text", "For people to sit in it, or the camera to ride on it", ""), new("rider", "Has a driver", "bool", "A stranger at the wheel. Off when your own people sit in it", true), new("smooth", "Smooth path", "bool", "A curve, with up as the shot measures it", false), new("level", "Level", "bool", "Up is from the stage's own height", false), new("burning", "Burning", "bool", "A plane", false), new("crash", "Crashes", "bool", "A plane: the last point is where it hits", false), new("hits", "Blows up after", "int", "So many shots (0: it lasts)", 0.0, 0, 1000, 1), SceFromF, SceUntil },
            Kids = new SceKid[] { new("path", "path3", "Path", true), new("turns", "turns", "Turning") },
        },
        ["light"] = new() { One = "Light", Tip = "A lamp, or a spotlight when it has a cone.", New = m => new JsonObject { ["at"] = m.SceAhead(5, 3) }, Label = n => SceS(n, "name") is { Length: > 0 } s ? s : SceS(n, "colour"), F = new SceF[] { new("name", "Name", "text", "", ""), new("at", "Where", "vec", ""), new("colour", "Colour", "colour", "", "#ffe2b8"), new("power", "Power", "num", "", 2.0, 0, 100, 0.1), new("reach", "Reach", "num", "Metres", 12.0, 0.5, 300, 0.5), new("flicker", "Flickers", "num", "", 0.0, 0, 1, 0.05), new("cone", "Cone", "num", "Degrees; 0: it shines all round", 0.0, 0, 170, 1), new("to", "Shines at", "vec", "A spotlight"), new("aim", "…or at whom", "combo", "", "", Opt: "names"), new("on", "Goes with", "combo", "", "", Opt: "names"), new("shadow", "Shadows", "bool", "", false), SceFromF, SceUntil } },
        ["animal"] = new() { One = "Animal", New = m => new JsonObject { ["type"] = "wolf", ["path"] = new JsonArray { m.SceKeyAhead(10) } }, Label = n => SceS(n, "type"), F = new SceF[] { new("type", "What", "choice", "", "wolf", Opt: "animals"), new("name", "Name", "text", "", ""), new("count", "How many", "int", "", 1.0, 1, 40, 1), new("spread", "…spread", "num", "Metres", 3.0, 0, 50), new("anim", "Does", "choice", "Empty: walks or runs along its path", "", Opt: ",idle,walk,run,attack,dead,lie,swim"), SceFromF, SceUntil }, Kids = new SceKid[] { new("path", "path3", "Path", true) } },
        ["zombies"] = new() { One = "Zombies", Tip = "One horde a shot. They run at the goal, or after somebody.", New = m => new JsonObject { ["count"] = 40, ["goal"] = new JsonArray(20, 0) }, Label = n => SceN(n, "count", 40).ToString(), F = new SceF[] { new("count", "How many", "int", "At once. More than 150 is slow", 40.0, 1, 400, 1), new("goal", "Goal", "vec2", "Where they run to"), new("who", "…or after", "combo", "Somebody", "", Opt: "cast"), new("stop", "Stop at", "num", "Metres from the goal", 3.0, 0, 100), new("near", "Start from", "num", "Metres from the goal", 20.0, 0, 500, 1), new("far", "…to", "num", "Metres", 60.0, 0, 500, 1), new("way", "Come from", "num", "Degrees clockwise: 0 from ahead", 0.0, -360, 360, 5), new("wide", "…how wide", "num", "360: from all round", 90.0, 0, 360, 5), new("speed", "Speed", "pair", "Slowest and fastest, m/s"), new("refill", "New ones come", "bool", "For the dead ones", true), SceFromF, SceUntil } },
        ["sky"] = new() { One = "Sky", Tip = "For this shot only.", New = _ => new JsonObject { ["space"] = true }, Label = n => "", F = new SceF[] { new("space", "Space", "bool", "Black, stars all round, no land", false), new("land", "Land", "bool", "", true), new("water", "Sea", "bool", "", true), new("clouds", "Clouds", "num", "0 none, 1 closed, -1: as the weather has it", -1.0, -1, 1, 0.05), new("fog", "Fog", "num", "Times the weather's own", 1.0, 0, 20, 0.1), new("top", "Above", "colour", "", ""), new("horizon", "Horizon", "colour", "", ""), new("ambient", "Shade", "num", "How bright the shade is", 1.0, 0, 10, 0.1), new("sun", "Sun", "num", "How strong", 1.0, 0, 10, 0.1) } },
        ["act"] = new() { One = "Action", Tip = "Something that happens.", New = m => new JsonObject { ["at"] = MisR(m._sceT), ["what"] = "say", ["who"] = m.SceNames(true).FirstOrDefault() ?? "", ["text"] = "" }, Label = n => (SceS(n, "when").Length > 0 ? "⚡ " : "") + SceSec(n, "at") + "  " + SceS(n, "what") + " " + (SceS(n, "text") is { Length: > 0 } t ? "“" + (t.Length > 22 ? t[..22] + "…" : t) + "”" : SceS(n, "who")) },
    };

    // What an action is called and which values it uses.
    static readonly SceF SceWho = new("who", "Who", "combo", "", "", Opt: "names"), SceOn = new("on", "At whom", "combo", "", "", Opt: "namesshoot"), SceWhere = new("where", "Where", "vec", "Ahead, right, up"), SceSecs = new("secs", "Seconds", "num", "3 counts as not set", 3.0, 0, 600, 0.1), ScePower = new("power", "Power", "num", "", 1.0, 0, 100, 0.05), SceReachF = new("reach", "Reach", "num", "Metres", 6.0, 0, 5000, 0.5), SceYaw = new("yaw", "Turned", "num", "Degrees", 0.0, -360, 360, 5);
    static SceF SceHow(string label, string opt, string tip = "") => new("how", label, "choice", tip, "", Opt: opt);
    static SceF SceText(string label, string tip = "") => new("text", label, "text", tip, "");
    static SceF SceItem(string label, string opt, string tip = "") => new("item", label, "combo", tip, "", Opt: opt);
    static readonly (string what, string title, string tip, SceF[] f)[] SceActs =
    {
        ("say", "Say something (voice clip)", "Somebody speaks. The lips follow the sound; with the words written out they follow it better.", new[] { SceWho, new SceF("item", "Voice clip", "sound", "A .wav, .ogg or .mp3 file. It is copied beside the scene when you save. Empty: only the lips move", ""), SceText("Words", "What is said: the subtitle, and the lips"), new SceF("about", "Subtitle", "choice", "", "", Opt: ",no subtitle"), SceHow("Sounds", ",flat,radio,over", "Empty: from their mouth. flat: loud everywhere. radio: over a radio. over: a voice over the picture, no lips"), new SceF("power", "Loudness", "num", "", 1.0, 0, 8, 0.05), new SceF("secs", "Seconds", "num", "Without a sound file: how long it takes (3: by the words)", 3.0, 0, 60, 0.1) }),
        ("shoot", "Start shooting", "They shoot at it from now on.", new[] { SceWho, SceOn, SceWhere, SceSecs, new SceF("reach", "Hits", "num", "How often a shot hits, 0 to 1 (6: not set, 0.7)", 6.0, 0, 6, 0.05), new SceF("power", "Kills", "num", "How often a hit kills, 0 to 0.99 (1: not set, 0.15)", 1.0, 0, 1, 0.01) }),
        ("stop", "Stop shooting and talking", "", new[] { SceWho }), ("throw", "Throw something", "A grenade goes off.", new[] { SceWho, SceItem("What", "gun"), SceOn, SceWhere }), ("hold", "Take into the hands", "Empty: nothing.", new[] { SceWho, SceItem("What", "gun") }),
        ("feel", "Change a face", "", new[] { SceWho, SceHow("Expression", "expressions"), ScePower }), ("look", "Look at", "", new[] { SceWho, new SceF("on", "At whom", "combo", "", "", Opt: "namescam"), SceWhere }), ("move", "Make a move", "", new[] { SceWho, SceItem("Animation", "moves"), SceHow("Body", ",full", "full: the legs too"), SceSecs, new SceF("power", "Speed", "num", "", 1.0, 0.05, 10, 0.05) }),
        ("break", "Break a thing", "", new[] { new SceF("on", "Which", "combo", "", "", Opt: "names"), SceHow("How", ",boom,vanish,fall") }), ("light", "Change a light", "", new[] { new SceF("on", "Which", "combo", "", "", Opt: "names"), ScePower, new SceF("text", "Colour", "colour", "", "") }), ("time", "Slow motion", "", new[] { new SceF("power", "Speed", "num", "0.25: a quarter as fast. 1: normal", 1.0, 0.05, 5, 0.05) }), ("effect", "Rust effect", "", new[] { SceItem("Effect prefab", "effects"), SceWhere, SceYaw, ScePower }),
        ("title", "Title", "Big words in the middle.", new[] { SceText("Words"), new SceF("about", "Below", "text", "", ""), SceSecs }), ("text", "Line of text", "One line at the bottom.", new[] { SceText("Words"), SceSecs }), ("black", "Black", "", new[] { SceSecs }), ("flash", "Flash", "", new[] { ScePower, new SceF("text", "Colour", "colour", "", "") }), ("shake", "Shake the camera", "", new[] { ScePower }),
        ("sting", "Film sound", "", new[] { SceHow("Which", "hit,riser,heart,drone", "A riser swells for 3.2 s"), ScePower }), ("music", "Music", "Empty: it fades out.", new[] { new SceF("item", "Sound file", "sound", "Copied beside the scene when you save", ""), ScePower }), ("sound", "Rust sound", "", new[] { SceItem("Which", "sounds"), SceHow("From", ",flat", "Empty: from the place. flat: the same everywhere"), SceWhere, SceReachF, ScePower }),
        ("hour", "Change the hour", "", new[] { new SceF("power", "Hour", "num", "", 1.0, 0, 24, 0.25) }), ("weather", "Change the weather", "", new[] { SceHow("Weather", "clear,overcast,fog,rain,storm") }),
        ("boom", "Explosion", "People within three quarters of the reach die.", new[] { SceWhere, SceReachF, SceHow("But", ",spare,no crater", "spare: people live. no crater: the ground stays whole") }), ("rocket", "Rocket", "Flies from To and hits Where.", new[] { SceWhere, new SceF("to", "From", "vec", ""), SceSecs, SceReachF }), ("kill", "Somebody dies", "", new[] { SceWho, SceHow("How", ",head,blown") }), ("hit", "Blood", "Nothing more.", new[] { SceWho }), ("kill_zombies", "Zombies die", "", new[] { SceWhere, SceReachF, SceHow("How", ",blown") }), ("caught", "Eaten by zombies", "The nearest zombie pulls them down.", new[] { SceWho, SceHow("How", "feasts") }), ("finisher", "Takedown", "Who finishes At whom. They must be near each other.", new[] { SceWho, new SceF("on", "Whom", "combo", "", "", Opt: "names"), SceHow("How", "finishers") }), ("feast", "A stranger is eaten", "", new[] { SceWhere, SceYaw, SceHow("How", "feasts") }), ("remove", "Take somebody away", "", new[] { SceWho }),
        ("house", "Build a house", "", new[] { SceWhere, new SceF("size", "Size", "int3", "Blocks wide and deep, floors"), new SceF("grade", "Grade", "choice", "", "wood", Opt: "twig,wood,stone,metal,armored"), new SceF("secs", "Takes", "num", "Seconds; 0: it stands there", 3.0, 0, 600), SceHow("How", ",ruin") }), ("upgrade", "Upgrade the house", "", new[] { new SceF("grade", "Grade", "choice", "", "wood", Opt: "twig,wood,stone,metal,armored"), SceSecs }), ("blast_house", "Blast the house", "", new[] { SceWhere, SceReachF }), ("put", "Put a thing down", "", new[] { SceItem("What", "put"), SceWhere, SceYaw }), ("take", "Take a thing away", "The nearest.", new[] { SceWhere }), ("use", "Work on something", "", new[] { SceWho, SceWhere, SceSecs, SceItem("With", "item", "bandage: they bandage themselves") }), ("radio", "Extraction radio", "", new[] { SceWho, SceHow("How", ",drop") }),
        ("fire", "Fire", "", new[] { SceWhere, new SceF("power", "Size", "num", "1 a campfire, 5 a car, 20 a plane", 1.0, 0, 50, 0.1), SceSecs }), ("smoke", "Smoke", "", new[] { SceWhere, ScePower, new SceF("text", "Colour", "colour", "", "") }), ("wreck", "Crashed plane", "", new[] { SceWhere, SceYaw }), ("extraction", "Extraction point", "", new[] { SceWhere, SceReachF }), ("zone", "The zone closes", "", new[] { SceWhere, SceReachF, new SceF("power", "To a tenth of", "num", "", 1.0, 0, 500), SceSecs }),
    };
    static SceF[] SceActFields(JsonNode n)
    {
        string what = SceS(n, "what"); var a = SceActs.FirstOrDefault(x => x.what == what).f ?? Array.Empty<SceF>(); bool put = a.Any(f => f.Key == "where");
        return SceSeq(new SceF("what", "What", "act", ""), SceAtF, a, new SceF("when", "Waits for", "combo", "dead:who, broken:thing, hit:thing:times, near:who:whom:metres, said:who, zombies:number. At is then the seconds after it", "", Opt: "when"), new SceF("times", "Times", "int", "", 1.0, 1, 200, 1), new SceF("every", "…every", "num", "Seconds", 0.5, 0.02, 60, 0.05), put ? new[] { new SceF("spread", "…spread", "num", "Each somewhere else within so many metres", 0.0, 0, 200) } : Array.Empty<SceF>());
    }

    // ================================================================ the scene as JSON
    JsonObject _sce; string _sceFile; bool _sceDirty; readonly Dictionary<string, string> _sceSounds = new();   // sound file name → where it is now (copied beside the scene on Save)
    readonly List<string> _sceUndo = new(); int _sceUndoAt = -1; ulong _sceUndoDue; int _sceShot; float _sceT; CutsceneFile _scf; List<string> _sceWrong = new(); ulong _sceCompileAt = 1;
    JsonNode _sceSel; string _sceSelKind = "scene"; readonly HashSet<JsonNode> _sceOpen = new(ReferenceEqualityComparer.Instance);

    JsonObject SceObj(string key) { if (_sce[key] is JsonObject o) return o; o = new JsonObject(); _sce[key] = o; return o; }
    JsonArray SceShots() { if (_sce["shots"] is JsonArray a) return a; a = new JsonArray(); _sce["shots"] = a; return a; }
    JsonObject SceShot => _sceShot >= 0 && _sceShot < SceShots().Count ? SceShots()[_sceShot] as JsonObject : null;
    static JsonArray SceKeys(JsonNode n, string key) { if (n is JsonArray self && key.Length == 0) return self; if (n is not JsonObject o) return null; if (o[key] is JsonArray a) return a; a = new JsonArray(); o[key] = a; return a; }
    string SceNewWho() { var inShot = (SceShot?["people"] as JsonArray)?.Select(p => SceS(p, "who")).ToHashSet() ?? new(); foreach (var c in SceObj("cast")) if (!inShot.Contains(c.Key)) return c.Key; for (int i = 1; ; i++) if (!inShot.Contains("extra" + i)) return "extra" + i; }
    /// <summary>Who and what has a name in the shot.</summary>
    IEnumerable<string> SceNames(bool people = false, bool machines = false)
    {
        var s = SceShot; if (s == null) yield break; var seen = new HashSet<string>(); if (!machines) foreach (var p in s["people"] as JsonArray ?? new()) if (SceS(p, "who") is { Length: > 0 } w && seen.Add(w)) yield return w; if (people) yield break;
        foreach (var k in machines ? new[] { "machines" } : new[] { "machines", "props", "lights", "animals" }) foreach (var p in s[k] as JsonArray ?? new()) if (SceS(p, "name") is { Length: > 0 } w && seen.Add(w)) yield return w;
        if (!machines) foreach (var n in s["sets"] as JsonArray ?? new()) if (MisStr(n) is { } set && SceObj("sets")[set] is JsonArray l) foreach (var p in l) if (SceS(p, "name") is { Length: > 0 } w && seen.Add(w)) yield return w;
    }

    static JsonObject ScePlaceOf(Vector3 at, float turn, bool hangs) { var o = new JsonObject { ["x"] = MisR(at.X, 1), ["z"] = MisR(at.Z, 1) }; if (hangs) o["y"] = MisR(at.Y, 1); o["turn"] = MisR(turn, 0); return o; }
    void SceNew(int which)
    {
        if (_sceCam && _sceCamBox != null) _sceCamBox.ButtonPressed = false;   // (it starts where the editor looks, not where the last scene did)
        if (which == 9) { SceLoadText(SceStation); _sceFile = null; _sceDirty = true; SceSay("A gun fight on a space station, out of plain shapes. Press ▶."); return; }
        var here = SceHere(); _sce = new JsonObject { ["name"] = "My scene", ["bars"] = 0.11, ["cast"] = new JsonObject { ["ana"] = new JsonObject { ["wear"] = new JsonArray("jacket", "pants", "shoes.boots"), ["look"] = new JsonObject { ["female"] = true, ["head"] = "Hazel", ["hair"] = 3 } }, ["ben"] = new JsonObject { ["wear"] = new JsonArray("hoodie", "pants", "shoes.boots"), ["look"] = new JsonObject { ["head"] = "George", ["hair"] = 2, ["beard"] = 1 } } }, ["places"] = new JsonObject { ["here"] = here }, ["sets"] = new JsonObject(), ["shots"] = new JsonArray() };
        JsonNode J(string t) => JsonNode.Parse(t); var shots = SceShots(); string wait = "\"place\": \"here\", \"wait\": 6, \"hour\": 10, \"weather\": \"clear\"", stand = here["y"] != null ? ", \"stand\": true" : "";
        if (which == 0) shots.Add(J($$"""{ "name": "shot1", {{wait}}, "seconds": 8, "camera": [[0, 0, 0, 1.7, 8, 0, 1.2]], "people": [], "do": [] }"""));
        if (which == 1)
        {
            shots.Add(J($$"""{ "name": "wide", {{wait}}, "seconds": 7, "fov": 50, "camera": [[0, -3, -4, 1.9, 6, 0, 1.4], [7, 0, -3.4, 1.7, 6, 0, 1.4]], "people": [ { "who": "ana", "path": [[0, 6, -4], [2.6, 6, -0.7], [7, 6, -0.7]]{{stand}}, "turns": [[2.6, 90]], "look": [{ "at": 1.5, "to": "ben" }], "feel": [{ "at": 0, "how": "determined" }] }, { "who": "ben", "path": [[0, 6, 0.9]]{{stand}}, "turns": [[0, -90]], "look": [{ "at": 0, "to": "ana" }], "body": [{ "at": 1.2, "clip": "wave" }] } ], "do": [ { "at": 3.2, "what": "say", "who": "ana", "text": "We have to talk." } ] }"""));
            shots.Add(J($$"""{ "name": "ben answers", "seconds": 5, "fov": 26, "fade_in": 0, "focus_on": "ben", "blur": 0.35, "camera": [[0, 5.6, -1.6, 1.65, 6, 0.9, 1.6]], "people": [ { "who": "ana", "path": [[0, 6, -0.7]]{{stand}}, "turns": [[0, 90]], "look": [{ "at": 0, "to": "ben" }] }, { "who": "ben", "path": [[0, 6, 0.9]]{{stand}}, "turns": [[0, -90]], "look": [{ "at": 0, "to": "ana" }], "feel": [{ "at": 0, "how": "neutral" }, { "at": 1, "how": "scared", "power": 0.7 }, { "at": 3.4, "how": "smirk" }] } ], "do": [ { "at": 0.8, "what": "say", "who": "ben", "text": "Not here. They are listening." } ] }"""));
        }
        if (which == 2)
        {
            here["heights"] = "stage"; here["y"] = MisR(ScePlaceWorld(here).Y, 1);
            shots.Add(J($$"""{ "name": "the edge", {{wait}}, "seconds": 5, "fov": 45, "camera": [[0, 3.4, 1.6, 1.8, 0, 0, 1.4], [5, 2.8, 1.0, 1.7, 0, 0, 1.45]], "people": [ { "who": "ana", "path": [[0, 0, 0]], "stand": true, "look": [{ "at": 2, "to": "camera" }], "feel": [{ "at": 0, "how": "determined" }, { "at": 2, "how": "grin" }] } ], "do": [ { "at": 2.2, "what": "say", "who": "ana", "text": "See you at the bottom!" } ] }"""));
            { var pw = ScePlaceWorld(here); float yw = -Mathf.DegToRad((float)SceN(here, "turn")); float drop = Mathf.Clamp(pw.Y - SceGround(pw.X - Mathf.Sin(yw) * 40f, pw.Z - Mathf.Cos(yw) * 40f) - 3f, 4f, 60f); shots.Add(J($$"""{ "name": "falling", "seconds": 5, "fade_in": 0, "fov": 60, "camera_on": "ana", "look_at": "ana", "camera": [[0, 2.8, 1.4, 1.4, 0, 0, 0], [5, 2.4, -1.6, 0.8, 0, 0, 0]], "people": [ { "who": "ana", "mode": "fall", "path": [[0, 4, 0, 0], [5, 40, 0, {{-(int)drop}}]], "feel": [{ "at": 0, "how": "laugh" }] } ], "do": [] }""")); }
        }
        if (which == 3) shots.Add(J($$"""{ "name": "fly by", {{wait}}, "seconds": 8, "fov": 60, "camera_on": "mini", "camera": [[0, -8, 3, 3, 20, 0, 1], [8, -7, -3, 2.4, 20, 0, 1]], "machines": [ { "type": "minicopter", "name": "mini", "rider": false, "smooth": true, "path": [[0, -80, 0, 25], [4, 0, 0, 8], [8, 90, 10, 20]] } ], "people": [ { "who": "ana", "seat": "mini" }, { "who": "ben", "seat": "mini", "seat_no": 1 } ], "do": [] }"""));
        _sceFile = null; _sceDirty = true; _sceSounds.Clear(); SceOpened(); SceSay(world != null && SceGround((float)SceN(here, "x"), (float)SceN(here, "z")) < -0.5f && here["y"] == null ? "The stage is under water: look at the land and press Places ▸ here ▸ Where I look, or give it a height." : which == 0 ? "A new scene. The place \"here\" is where you look. Add people to the shot." : "Press ▶ to play it.");
    }
    void SceLoadText(string text) { _sce = MisParseObj(text); _sceSounds.Clear(); SceOpened(); }
    void SceOpened() { _sceShot = 0; _sceT = 0; _scePlaying = false; _sceUndo.Clear(); _sceUndoAt = -1; _sceSel = SceShots().Count > 0 ? SceShots()[0] : _sce; _sceSelKind = SceShots().Count > 0 ? "shot" : "scene"; _sceOpen.Clear(); _sceOpen.Add(SceShots()); if (SceShot != null) _sceOpen.Add(SceShot); SceUndoTake(); _sceCompileAt = 1; SceTreeFill(); SceForm(); SceBarFill(); }

    /// <summary>Something in the scene is different now: checked, played and drawn again a moment later.</summary>
    void SceChanged(bool tree = false) { _sceDirty = true; _sceCompileAt = Time.GetTicksMsec() + 200; _sceUndoDue = Time.GetTicksMsec() + 700; _sceVizSig = null; if (tree) SceTreeFill(); else SceTreeLabels(); _sceLine?.QueueRedraw(); }
    void SceUndoTake() { _sceUndoDue = 0; string now = _sce.ToJsonString(MisJson); if (_sceUndoAt >= 0 && _sceUndo[_sceUndoAt] == now) return; if (_sceUndoAt + 1 < _sceUndo.Count) _sceUndo.RemoveRange(_sceUndoAt + 1, _sceUndo.Count - _sceUndoAt - 1); _sceUndo.Add(now); if (_sceUndo.Count > 200) _sceUndo.RemoveAt(0); _sceUndoAt = _sceUndo.Count - 1; }
    void SceUndoGo(int by)
    {
        if (_sceUndoDue != 0) SceUndoTake(); int to = _sceUndoAt + by; if (to < 0 || to >= _sceUndo.Count) { SceSay(by < 0 ? "Nothing to undo." : "Nothing to redo."); return; } var way = SceWay(_sceSel); _sceUndoAt = to; var open = _sceOpen.Select(SceWay).Where(w => w != null).ToList(); _sce = MisParseObj(_sceUndo[to]); _sceOpen.Clear(); foreach (var w in open) if (SceFollow(w) is { } n) _sceOpen.Add(n); _sceSel = SceFollow(way) ?? _sce; if (_sceSel == _sce) _sceSelKind = "scene"; _sceShot = Math.Clamp(_sceShot, 0, Math.Max(0, SceShots().Count - 1)); _sceDirty = true; _sceCompileAt = 1; _sceVizSig = null; SceTreeFill(); SceForm(); SceBarFill();
    }
    // Where a part is in the scene, so the same one is found again after undo.
    static string SceWay(JsonNode n) { try { return n?.GetPath(); } catch { return null; } }
    JsonNode SceFollow(string way)
    {
        if (way == null) return null; JsonNode n = _sce; int i = 1; while (n != null && i < way.Length)
        {
            if (way[i] == '.') { int e = way.IndexOfAny(new[] { '.', '[' }, i + 1); if (e < 0) e = way.Length; n = (n as JsonObject)?[way[(i + 1)..e]]; i = e; }
            else { int e = way.IndexOf(']', i); if (e < 0) return null; string k = way[(i + 1)..e]; if (k.StartsWith('\'')) { n = (n as JsonObject)?[k.Trim('\'')]; } else n = n is JsonArray a && int.TryParse(k, out int x) && x < a.Count ? a[x] : null; i = e + 1; }
        }
        return n;
    }

    /// <summary>Writes one value; the same as when it is left out: taken out of the file.</summary>
    static void ScePut(JsonNode n, string key, JsonNode v, object def = null)
    {
        bool same = v == null || def switch { double d => MisNum(v) is { } x && Math.Abs(x - d) < 1e-6, bool b => v is JsonValue bv && bv.TryGetValue(out bool y) && y == b, string s => MisStr(v) == s, _ => false };
        if (key.Contains('/')) { var p = key.Split('/'); var o = n as JsonObject; if (o == null) return; if (o[p[0]] is not JsonObject inner) { if (same) return; inner = new JsonObject(); o[p[0]] = inner; } ScePut(inner, p[1], v, def); if (inner.Count == 0) o.Remove(p[0]); return; }
        if (n is JsonArray a) { int i = int.Parse(key[1..]); if (same && i >= a.Count) return; while (a.Count <= i) a.Add((JsonNode)0); if (same && i == a.Count - 1 && i > 3) a.RemoveAt(i); else a[i] = v ?? 0; return; }
        if (n is JsonObject ob) { if (same) ob.Remove(key); else ob[key] = v; }
    }
    static JsonNode SceRead(JsonNode n, string key) { int i = key.IndexOf('/'); return i > 0 ? SceGet(SceGet(n, key[..i]), key[(i + 1)..]) : SceGet(n, key); }

    /// <summary>A person, place, set or thing gets another name everywhere it is used.</summary>
    void SceRename(JsonObject owner, string from, string to, string kind)
    {
        to = to.Trim(); if (to.Length == 0 || to == from) return; if (owner.ContainsKey(to)) { SceSay($"There is already a {to}."); return; }
        var items = owner.ToList(); owner.Clear(); foreach (var kv in items) owner[kv.Key == from ? to : kv.Key] = kv.Value;
        foreach (var s in SceShots().OfType<JsonObject>())
        {
            if (kind == "place") { if (SceS(s, "place") == from) s["place"] = to; continue; }
            if (kind == "set") { if (s["sets"] is JsonArray l) for (int i = 0; i < l.Count; i++) if (MisStr(l[i]) == from) l[i] = to; continue; }
            SceRefs(s, from, to);
        }
        SceChanged(true);
    }
    static void SceRefs(JsonNode n, string from, string to)
    {
        if (n is JsonArray a) { foreach (var x in a) SceRefs(x, from, to); return; } if (n is not JsonObject o) return;
        foreach (var kv in o.ToList())
        {
            if (kv.Value is JsonObject or JsonArray) { SceRefs(kv.Value, from, to); continue; } if (MisStr(kv.Value) is not { } s) continue;
            if (kv.Key is "who" or "on" or "to" or "camera_on" or "look_at" or "focus_on" or "seat" or "aim") { if (s == from) o[kv.Key] = to; else if (s == "who:" + from) o[kv.Key] = "who:" + to; }
            else if (kv.Key == "when") o[kv.Key] = string.Join(":", s.Split(':').Select((p, i) => i > 0 && p == from ? to : p));
        }
    }

    // ================================================================ the lists behind the menus
    IEnumerable<string> SceOptions(string opt)
    {
        IEnumerable<string> Extra(IEnumerable<string> l, params string[] more) => more.Concat(l);
        return opt switch
        {
            "wear" => SceneWords.Wear.Concat(new[] { "hazmatsuit.spacesuit", "hazmatsuit.nomadsuit", "hazmatsuit.arcticsuit", "attire.ninja.suit", "ghostsheet", "scarecrow.suit" }), "gun" => SceneWords.Guns, "item" => SceneWords.Items.OrderBy(x => x), "put" => SceneWords.Put, "heads" => SceS(SceGet(_sceSel, "look"), "x") is var _ && SceRead(_sceSel, "look/female") is JsonValue v && v.TryGetValue(out bool f) && f ? CutWords.Women : CutWords.Men,
            "bones" => CutWords.Bones, "expressions" => SceneFace.Expressions.Keys, "mouths" => SceneFace.Mouths.Keys, "moves" => CutWords.Moves.Select(m => m.name), "machines" => SceneWords.Machines.Select(m => m.type), "animals" => SceneWords.Animals.Select(a => a.type).Where(a => a != "zombie"), "sounds" => SceneWords.Sounds,
            "finishers" => Enum.GetNames<Combat.Finishers.Move>(), "feasts" => Extra(Enum.GetNames<Combat.Finishers.Feast>(), ""), "sets" => SceObj("sets").Select(k => k.Key), "cast" => SceObj("cast").Select(k => k.Key), "places" => SceObj("places").Select(k => k.Key).Concat(new[] { "open" }).Concat(MisMonuments().Select(m => m.name).Distinct().OrderBy(x => x)),
            "names" => SceNames(), "machinenames" => SceNames(false, true), "namescam" => Extra(SceNames(), "camera"), "namesme" => Extra(SceNames(), "me", "camera"), "namesshoot" => Extra(SceNames(), "zombies", "camera"), "aim" => Extra(SceNames().Select(n => "who:" + n), "zombies"), "prefab" => CutWords.Shapes,
            "when" => SceNames(true).SelectMany(n => new[] { "dead:" + n, "said:" + n }).Concat(SceNames().Except(SceNames(true)).SelectMany(n => new[] { "broken:" + n, "hit:" + n + ":3" })).Concat(new[] { "zombies:20" }), _ => opt.Length == 0 ? Array.Empty<string>() : opt.Split(','),
        };
    }
}
