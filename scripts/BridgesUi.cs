using Godot;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// gen28: the Bridges step row and the roads-clear row on the generator's steps tab (both modes), under the other
// Rust Build generators. Settings are generator settings (x26.bridges.*, x26.roadclear): presets and saved values.
public partial class Main
{
    bool BridgesRoadClearOn => GenS("x26.roadclear") != "false";

    void BridgesStepRows(VBoxContainer list)   // Hook (GeneratorStepsStepRows)
    {
        var row = new HBoxContainer();
        var cb = new CheckBox { Text = "Bridges", ButtonPressed = GeneratorStepsBool("x26.bridges"), Name = "P26_x26_bridges",
            TooltipText = "Where a river crosses a road or a rail line, replaces the crossing with a bridge: deck and piers from the game's own bridge parts, high enough for boats to pass under, ramps up to the deck, the river channel, its water and textures put back under it. Runs at the end, after the other generators." };
        cb.Toggled += on => GeneratorStepsSet("x26.bridges", on ? "true" : "false");
        row.AddChild(cb);
        list.AddChild(row);
        var sub = new HBoxContainer();
        sub.AddChild(new Control { CustomMinimumSize = new Vector2(28, 0) });
        sub.AddChild(new Label { Text = "clearance", TooltipText = "Free height between the water and the underside of the deck (boats pass underneath)", MouseFilter = Control.MouseFilterEnum.Pass });
        var clr = new SpinBox { MinValue = 2, MaxValue = 40, Step = 0.5, Value = Mathf.Clamp(GenF("x26.bridges.clear", 8f), 2f, 40f), Suffix = "m", CustomMinimumSize = new Vector2(80, 0), TooltipText = "Free height between the water and the underside of the deck (boats pass underneath)" };
        clr.ValueChanged += v => GeneratorStepsSet("x26.bridges.clear", v.ToString("0.#", GenInv));
        sub.AddChild(clr);
        var style = new OptionButton { TooltipText = "Girder deck on piers: concrete girder deck with piers on the banks and railings. Viaduct: the launch site's long spans, each with its own pillars." };
        foreach (var s in BrStyles) style.AddItem(s);
        style.Selected = System.Math.Clamp(GeneratorStepsInt("x26.bridges.style", 0), 0, BrStyles.Length - 1);
        style.ItemSelected += i => GeneratorStepsSet("x26.bridges.style", ((int)i).ToString(GenInv));
        sub.AddChild(style);
        var roads = new CheckBox { Text = "roads", ButtonPressed = GenS("x26.bridges.roads") != "false", TooltipText = "Bridge roads over rivers" };
        roads.Toggled += on => GeneratorStepsSet("x26.bridges.roads", on ? "true" : "false");
        sub.AddChild(roads);
        var rails = new CheckBox { Text = "rails", ButtonPressed = GenS("x26.bridges.rails") != "false", TooltipText = "Bridge rail lines over rivers (the rail stays one line, so trains keep running)" };
        rails.Toggled += on => GeneratorStepsSet("x26.bridges.rails", on ? "true" : "false");
        sub.AddChild(rails);
        list.AddChild(sub);
        var rc = new CheckBox { Text = "Keep roads and rails clear", ButtonPressed = BridgesRoadClearOn, Name = "P26_x26_roadclear",
            TooltipText = "Last of all: props left standing on a road or rail line are moved to the side of it, trees, rocks and other natural decor on it are removed. The generator itself already keeps its decor off roads and rails." };
        rc.Toggled += on => GeneratorStepsSet("x26.roadclear", on ? "true" : "false");
        list.AddChild(rc);
    }
}
