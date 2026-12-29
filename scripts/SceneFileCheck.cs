// Copied from Rust Royale (libs/RoyaleCore/Bench), so the Scene Creator reads and checks a file the way the game does: change it there.
namespace RustBuild.Scene;

// What is spelled wrong in the free parts of a cut scene (CutsceneParts.cs), named.
public sealed partial class CutsceneFile
{
    /// <summary>Clothes Rust has and the game does not hand out: a scene may wear them where the player's Rust files have them (else what comes nearest).</summary>
    public static bool RustWear(string w) => w.StartsWith("hazmatsuit") || w.StartsWith("hat.") || w.StartsWith("mask.") || w.StartsWith("attire.") || w.StartsWith("burlap.") || w.StartsWith("jacket") || w.StartsWith("halloween.") || w.StartsWith("scarecrow") || w.StartsWith("knightsarmour.") || w.StartsWith("jumpsuit.") || w.StartsWith("ghostsheet") || w.StartsWith("horse.") || w.StartsWith("santa") || w.StartsWith("frankensteins.") || w.StartsWith("apron") || w.StartsWith("partyhat") || w.StartsWith("gloweyes") || w.StartsWith("draculamask") || w.StartsWith("wolfmask") || w.StartsWith("ninja") || w.StartsWith("gingerbreadsuit") || w.StartsWith("sunglasses") || w.StartsWith("movember") || w.StartsWith("cratecostume") || w.StartsWith("barrelcostume") || w.StartsWith("clatter.helmet") || w.StartsWith("prisonerhood") || w.StartsWith("deer.") || w.StartsWith("bone.") || w.StartsWith("largebackpack") || w.StartsWith("ammo.") == false && w.Contains("suit");

    /// <summary>What has a name in a shot besides its people.</summary>
    public static HashSet<string> Things(CutsceneFile f, CutShot s)
    {
        var l = new HashSet<string>(); foreach (var m in s.Machines) if (m.Name.Length > 0) l.Add(m.Name); foreach (var p in s.Props) if (p.Name.Length > 0) l.Add(p.Name); foreach (var a in s.Animals) if (a.Name.Length > 0) l.Add(a.Name); foreach (var x in s.Lights) if (x.Name.Length > 0) l.Add(x.Name);
        foreach (var n in s.Sets) if (f.Sets.TryGetValue(n, out var set)) foreach (var p in set) if (p.Name.Length > 0) l.Add(p.Name); return l;
    }
    static void Prop(CutProp p, Action<string> bad)
    {
        string n = p.Name.Length > 0 ? p.Name : p.Prefab.Length > 0 ? p.Prefab : p.Item; if (p.Prefab.Length == 0 && p.Item.Length == 0) bad($"thing {n}: it wants a \"prefab\" (a path, or box, ball, cylinder, plane) or an \"item\""); if (p.Item.Length > 0 && Items.ItemDefs.Get(p.Item) == null) bad($"thing {n}: no item \"{p.Item}\"");
        if (p.At.Length < 2) bad($"thing {n}: \"at\" is [ahead, right, up]"); if (p.Size.Length is 0 or 2) bad($"thing {n}: \"size\" is one number or [wide, high, deep]"); if (p.Path.Any(k => k.Length < 3)) bad($"thing {n}: its path is a list of [seconds, ahead, right, up]"); if (p.Turns.Any(k => k.Length < 2)) bad($"thing {n}: turns are [seconds, degrees, nose up, lean]");
        if (!CutWords.Breaks.Contains(p.Breaks)) bad($"thing {n}: breaks \"{p.Breaks}\" (one of {string.Join(", ", CutWords.Breaks)})"); if (p.Repeat.Length is > 0 and < 6) bad($"thing {n}: repeat is [how many ahead, right, up, metres apart ahead, right, up]"); if (p.Colour.Length > 0 && !Colour(p.Colour)) bad($"thing {n}: \"{p.Colour}\" is no colour (\"#rrggbb\")"); if (p.Path.Length > 0) p.Path = p.Path.Where(k => k.Length >= 3).ToArray(); p.Turns = p.Turns.Where(k => k.Length >= 2).ToArray();
    }
    static bool Colour(string c) => c.Length is 7 or 9 && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit) || c.Length > 0 && c.All(char.IsLetter);

    static void Free(CutsceneFile f, CutShot s, Action<string> bad)
    {
        var people = new HashSet<string>(s.People.Select(p => p.Who)); var things = Things(f, s); if (s.Keep) foreach (var o in f.Shots) foreach (var t in Things(f, o)) things.Add(t); bool Any(string n) => people.Contains(n) || things.Contains(n);
        if (!CutWords.Heights.Contains(s.Heights)) bad($"heights \"{s.Heights}\" (ground, stage or sea)"); foreach (var n in s.Sets) if (!f.Sets.ContainsKey(n)) bad($"no set called \"{n}\" in \"sets\"");
        foreach (var (what, n) in new[] { ("camera_on", s.CameraOn), ("look_at", s.LookAt), ("focus_on", s.FocusOn) }) if (n.Length > 0 && !Any(n)) bad($"{what}: nothing called \"{n}\" is in this shot");
        foreach (var p in s.Props) { Prop(p, bad); if (p.On.Length > 0 && !Any(p.On)) bad($"thing {p.Name}: on \"{p.On}\", which is not in this shot"); }
        foreach (var l in s.Lights) { if (l.At.Length < 2) bad("a light's \"at\" is [ahead, right, up]"); if (!Colour(l.Colour)) bad($"light: \"{l.Colour}\" is no colour (\"#rrggbb\")"); foreach (var n in new[] { l.On, l.Aim }) if (n.Length > 0 && !Any(n)) bad($"light: nothing called \"{n}\" is in this shot"); }
        foreach (var a in s.Animals) { if (!Enum.TryParse<Animals.AnimalType>(a.Type.Replace("_", ""), true, out var t) || t == Animals.AnimalType.None) bad($"no animal \"{a.Type}\" (one of {string.Join(", ", Enum.GetNames<Animals.AnimalType>().Skip(1)).ToLowerInvariant()})"); if (a.Path.Length == 0 || a.Path.Any(k => k.Length < 3)) { bad($"animal {a.Type}: its path is a list of [seconds, ahead, right]"); a.Path = a.Path.Where(k => k.Length >= 3).ToArray(); } if (a.Anim.Length > 0 && !Enum.TryParse<Animals.AnimalAnim>(a.Anim, true, out _)) bad($"animal {a.Type}: anim \"{a.Anim}\" (one of {string.Join(", ", Enum.GetNames<Animals.AnimalAnim>()).ToLowerInvariant()})"); }
        if (s.Sky is { } sky) foreach (var c in new[] { sky.Top, sky.Horizon }) if (c.Length > 0 && !Colour(c)) bad($"sky: \"{c}\" is no colour (\"#rrggbb\")");
        foreach (var p in s.People)
        {
            if (p.Seat.Length > 0 && !s.Machines.Any(m => m.Name == p.Seat)) bad($"{p.Who}: no machine called \"{p.Seat}\" to sit in (give the machine that \"name\")"); if (p.On.Length > 0 && !Any(p.On)) bad($"{p.Who}: on \"{p.On}\", which is not in this shot"); if (p.Turns.Any(k => k.Length < 2)) { bad($"{p.Who}: turns are [seconds, degrees]"); p.Turns = p.Turns.Where(k => k.Length >= 2).ToArray(); }
            if (p.Seat.Length > 0 && p.Path.Length == 0) p.Path = new[] { new float[] { 0, 0, 0 } };
            if (p.Aim.Length > 0 && p.Aim is not ("zombies" or "camera") && !Any(p.Aim.StartsWith("who:") ? p.Aim[4..] : p.Aim)) bad($"{p.Who}: aims at \"{p.Aim}\", which is not in this shot");
            foreach (var e in p.Feel) { if (!SceneFace.Expressions.ContainsKey(e.How)) bad($"{p.Who}: feel \"{e.How}\" (one of {string.Join(", ", SceneFace.Expressions.Keys)})"); foreach (var part in e.Parts.Keys) if (!SceneFace.Set(new float[SceneFace.Count], part, 0)) bad($"{p.Who}: a face has no \"{part}\" (one of smile, brow_up, {string.Join(", ", SceneFace.Parts)})"); }
            foreach (var m in p.Mouth) if (!SceneFace.Mouths.ContainsKey(m.How)) bad($"{p.Who}: mouth \"{m.How}\" (one of {string.Join(", ", SceneFace.Mouths.Keys)})"); foreach (var l in p.Look) if (l.To.Length > 0 && l.To != "camera" && !Any(l.To)) bad($"{p.Who}: looks at \"{l.To}\", which is not in this shot");
            foreach (var b in p.Body) if (b.Clip.Length == 0) bad($"{p.Who}: a body move without a \"clip\""); foreach (var h in p.Hands) { if (!CutWords.Hands.Contains(h.Hand)) bad($"{p.Who}: hand \"{h.Hand}\" (right, left or both)"); if (h.To.Length == 0 && h.Where.Length < 2 && !h.Fist) bad($"{p.Who}: a hand wants a \"where\" or a \"to\""); if (h.To.Length > 0 && h.To is not ("me" or "camera") && !Any(h.To)) bad($"{p.Who}: a hand to \"{h.To}\", which is not in this shot"); if (h.Bone.Length > 0 && !CutWords.Bones.Contains(h.Bone)) bad($"{p.Who}: no bone \"{h.Bone}\" (one of {string.Join(", ", CutWords.Bones)})"); }
            foreach (var b in p.Bones) { if (!CutWords.Bones.Contains(b.Bone)) bad($"{p.Who}: no bone \"{b.Bone}\" (one of {string.Join(", ", CutWords.Bones)})"); if (b.Turn.Length < 3 || b.Sway.Length is 1 or 2) { bad($"{p.Who}: a bone's turn and sway are [right, up, lean] in degrees"); if (b.Turn.Length < 3) b.Turn = new float[3]; if (b.Sway.Length is 1 or 2) b.Sway = Array.Empty<float>(); } }
            foreach (var x in p.Shoot) { if (x.To.Length == 0 && x.Where.Length < 2) bad($"{p.Who}: shoots at nothing (\"to\" or \"where\")"); if (x.To.Length > 0 && x.To is not ("zombies" or "camera") && !Any(x.To)) bad($"{p.Who}: shoots at \"{x.To}\", which is not in this shot"); if (p.Gun.Length == 0 && !(f.Cast.GetValueOrDefault(p.Who)?.Gun.Length > 0)) bad($"{p.Who}: shoots without a gun"); }
        }
        foreach (var a in s.Do)
        {
            if (a.When.Length > 0) { var w = a.When.Split(':'); if (!CutWords.When.Contains(w[0]) || w.Length < 2) bad($"{a.What}: when \"{a.When}\" (one of dead:who, broken:thing, hit:who:times, near:who:whom:metres, said:who, zombies:number)"); else if (w[0] != "zombies") foreach (var n in w.Skip(1).Take(w[0] == "near" ? 2 : 1)) if (!Any(n) && !(w[0] == "said" && s.Do.Any(d => d.What == "say" && d.Who == n))) bad($"{a.What}: when \"{a.When}\": nothing called \"{n}\" is in this shot"); if (w[0] == "near" && w.Length < 4) bad($"{a.What}: when \"{a.When}\": near:who:whom:metres"); }
            if (a.What is "say" && a.Item.Length == 0 && a.Text.Length == 0) bad("say: it wants a sound file (\"item\") or words (\"text\")"); if (a.What is "say" or "shoot" or "stop" or "throw" or "hold" or "feel" or "move" or "look" && a.Who.Length == 0 && !CutWords.OffScreen(a)) bad($"{a.What}: \"who\" is missing"); if (a.What is "effect" && a.Item.Length == 0) bad("effect: \"item\" is the path of a Rust effect prefab"); if (a.What is "break" or "light" && a.On.Length == 0) bad($"{a.What}: \"on\" is missing (the thing's name)");
            if (a.What is "hold" or "throw" && a.Item.Length > 0 && Items.ItemDefs.Get(a.Item) == null) bad($"{a.What}: no item \"{a.Item}\""); if (a.What is "feel" && !SceneFace.Expressions.ContainsKey(a.How)) bad($"feel \"{a.How}\" (one of {string.Join(", ", SceneFace.Expressions.Keys)})"); if (a.What == "time" && a.Power <= 0) bad("time: \"power\" is how fast the scene runs (more than 0)");
        }
    }
}
