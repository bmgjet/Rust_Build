extern alias wg;
using Godot;
using System.Linq;
using System.Collections.Generic;
using WGen = wg::RustWorldGen;

namespace RustBuild;

// procui20: ONE window for Rust's generator with two modes, so there is only ever one "go" button on screen:
//   New Procedural Map      (Tools ▸ Generation ▸ New Procedural Map…, start screen) — settings → "Generate New Map";
//                           the "Included Steps" tab picks which steps a new map runs.
//   Rerun Generation Steps  (Tools ▸ Generation ▸ Rerun Generation Steps…, was the Procedural Manager) — the same
//                           settings; the "Steps to Run" tab picks steps to run on the OPEN map → "Run N Checked Steps".
// The settings tabs, presets and saved values are shared by both modes (they always were: the manager's Settings…
// opened the generate window). Step tooltips say what each step does and which steps it needs; every setting has a tooltip.
public partial class Main
{
    bool _genRerun;   // window mode: false = New Procedural Map, true = Rerun Generation Steps (open map)
    const string GenTitleNew = "New Procedural Map", GenTitleRerun = "Rerun Generation Steps";
    const string GenStepsTabNew = "Included Steps", GenStepsTabRerun = "Steps to Run";
    const string GenDescNew = "Makes a whole new map from the settings below. It replaces the open map (unsaved changes are lost).";

    string GenDescRerun() => _heightRaw == null ? "Open or create a map first: this mode changes the open map."
        : $"Changes the open {PmMapSize} m map: runs only the steps ticked on Steps to Run, with the settings on the other tabs. One undo step.";

    /// <summary>Shows the generator window in a mode (rebuilt when the mode changes).</summary>
    void GenSetMode(bool rerun)
    {
        if (rerun && _heightRaw == null) { rerun = false; GenStatus("Rerun Generation Steps needs an open map: open or create one first."); }
        bool changed = _genRerun != rerun;
        _genRerun = rerun;
        if (_genPanel == null) BuildGenPanel();
        else if (changed) RebuildGenPanel();
        if (rerun) PmSyncSize();   // ProcConfirm.cs
        _genPanel.Visible = true;
        _genPanel.MoveToFront();
        RefreshGenPanel();
        if (changed || rerun) GenSelectTab(rerun ? GenStepsTabRerun : "Map");
    }

    /// <summary>Opens the window on a settings tab without changing its mode (Double Check ▸ Settings…).</summary>
    void GenShowTab(string tab)
    {
        if (_genPanel == null) BuildGenPanel();
        _genPanel.Visible = true; _genPanel.MoveToFront();
        RefreshGenPanel();
        GenSelectTab(tab);
    }

    void GenSelectTab(string tab)
    {
        if (_genPanel?.FindChild("GenTabs", true, false) is not TabContainer tc) return;
        for (int i = 0; i < tc.GetTabCount(); i++) if (tc.GetTabTitle(i) == tab) { tc.CurrentTab = i; return; }
    }

    // the two mode buttons + the description under them
    Control GenModeRow()
    {
        var v = new VBoxContainer();
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        var grp = new ButtonGroup();
        Button M(string text, bool rerun, string tip)
        {
            var b = new Button { Text = text, ToggleMode = true, ButtonGroup = grp, ButtonPressed = _genRerun == rerun, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip, Name = rerun ? "ModeRerun" : "ModeNew" };
            b.Pressed += () => { if (_genRerun != rerun) Callable.From(() => GenSetMode(rerun)).CallDeferred(); };
            GenAccent(b, "pressed"); GenAccent(b, "hover_pressed");
            row.AddChild(b); return b;
        }
        M(GenTitleNew, false, "Make a whole new map with Rust's generator. Replaces the open map.");
        var rr = M(GenTitleRerun + " (open map)", true, "Run chosen generator steps on the map that is open now, for example add rivers, roads, monuments or rocks to a hand-made map. One undo step.");
        if (_heightRaw == null) { rr.Disabled = true; rr.TooltipText += "\nOpen or create a map first."; }
        v.AddChild(row);
        var desc = new Label { Name = "ModeDesc", Text = _genRerun ? GenDescRerun() : GenDescNew, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        v.AddChild(desc);
        return v;
    }

    // ---------------------------------------------------------------- the action button (one per mode)
    void GenUpdateGoText()
    {
        if (_genGo == null || !IsInstanceValid(_genGo)) return;
        SbsSyncButton();   // StepByStep.cs
        bool idle = !_genRunning && !_pmBusy && GenSourceValid && !_sbsActive;
        if (!_genRerun) _genGo.Disabled = !idle;
        if (!_genRerun) { _genGo.Text = "Generate New Map"; _genGo.TooltipText = "Generate a new map with these settings. It replaces the open map (unsaved changes are lost) and is saved in the newmaps folder of your Rust Build data."; return; }
        int n = _pmSelected.Count(i => _pmChecks.Any(c => c.index == i));
        _genGo.Disabled = !idle || _heightRaw == null || (n == 0 && !PmAnyExtra());   // nothing to run = greyed out
        _genGo.Text = n > 0 ? $"Run {n} Checked Step{(n == 1 ? "" : "s")}" : PmAnyExtra() ? "Run the Extras Only" : "Run Checked Steps";
        _genGo.TooltipText = n > 0 ? "Run the ticked steps on the open map (one undo step), then the ticked extras."
            : PmAnyExtra() ? "No steps ticked: runs only the ticked extras (custom prefabs / cargo path / double check) on the open map." : "Tick at least one step on the Steps to Run tab.";
    }

    // accent fill (the selected mode, the action button)
    static void GenAccent(Button b, string state)
    {
        var sb = new StyleBoxFlat { BgColor = new Color(0.16f, 0.36f, 0.6f), BorderColor = new Color(0.55f, 0.75f, 0.95f), ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 4, ContentMarginBottom = 4 };
        sb.SetBorderWidthAll(1); sb.SetCornerRadiusAll(3);
        if (state == "hover") sb.BgColor = new Color(0.2f, 0.43f, 0.7f);
        if (state == "disabled") { sb.BgColor = new Color(0.2f, 0.24f, 0.3f); sb.BorderColor = new Color(0.35f, 0.4f, 0.48f); }
        b.AddThemeStyleboxOverride(state, sb);
        b.AddThemeColorOverride("font_color", Colors.White); b.AddThemeColorOverride("font_pressed_color", Colors.White); b.AddThemeColorOverride("font_hover_color", Colors.White);
    }

    void GenGoPressed() { if (_genRerun) PmStartConfirmed(); else GenStartConfirmed(); }   // ProcConfirm.cs

    // ---------------------------------------------------------------- "Included Steps" tab (New Procedural Map)
    Control GenIncludedStepsTab()
    {
        var root = new VBoxContainer { Name = GenStepsTabNew };
        root.AddChild(new Label { Text = "The steps a new map runs, in the game's order. Untick one to leave it out of new maps (for example no rocks). This list never changes the open map.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(580, 0) });
        root.AddChild(PmExtrasRow());   // ProcGenExtras.cs
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, CustomMinimumSize = new Vector2(580, 180) };
        var steps = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        List<WGen.PipelineEntry> pipeline = null;
        try { pipeline = WGen.WorldSetupPipeline.LoadEmbedded(); } catch { }
        var ported = new HashSet<string>(System.StringComparer.Ordinal);
        try { foreach (var k in WGen.WorldGenerator.ComponentTypes.Keys) ported.Add(k); } catch { }
        if (pipeline != null)
            for (int i = 0; i < pipeline.Count; i++)
            {
                int idx = i;
                var e = pipeline[i];
                bool can = ported.Contains(e.Type);
                var cb = new CheckBox { Text = $"{i,2}. {e.Description}{(can ? "" : "  (not available)")}", ButtonPressed = can && !_genDisabledSteps.Contains(i), Disabled = !can, TooltipText = GenStepTip(i, e) };
                cb.Toggled += on => { if (on) _genDisabledSteps.Remove(idx); else _genDisabledSteps.Add(idx); SaveGenSettings(); };
                steps.AddChild(cb);
            }
        GeneratorStepsStepRows(steps);   // GeneratorSteps.cs: road tunnels, caves, dungeons
        steps.AddChild(CpStepRow());   // CustomPrefabsProcWindow.cs: Custom Prefabs step
        scroll.AddChild(steps);
        root.AddChild(scroll);
        return root;
    }

    // ---------------------------------------------------------------- step tooltips: what a step does, what it needs
    static string GenStepTip(int i, WGen.PipelineEntry e)
    {
        string d = e.Description, t = e.Type;
        string what = t switch
        {
            "ProcessProceduralObjects" => i < 40 ? "Applies the terrain changes queued by prefabs placed before it." : "Bakes the road, rail and river meshes and the placed prefabs into the height and water maps (the game runs it near the end). Run it after Road / Rail / River Meshes.",
            "GenerateHeight" => "Makes the height map from the seed. Replaces the whole terrain shape; every later step builds on it.",
            "GenerateBiome" => "Biome map (arid, temperate, tundra, arctic, jungle) from the height map and seed. Run Splat Map after it: the ground textures follow the biomes.",
            "GenerateTopology" => "Topology map (beach, ocean, field, forest…) from the height map. Run Cliff Topology after it: this step does not write cliff bits.",
            "GenerateSplat" => "Ground textures (splat map) from the height, biome and topology maps. Needs Biome Map and Topology Map (this run or already on the map).",
            "GenerateErosion" => "Erodes the height map (the slowest step). Runs after the terrain features (mountains, canyons, lakes…).",
            "GenerateErosionSplat" => "Erosion ground textures. Needs Terrain Erosion and the splat map.",
            "GenerateRiverLayout" => "Plans rivers down the height map and adds the river paths.",
            "GenerateRoadRing" => "The ring road around the island (Multi Island: per island, see the Multi Island tab).",
            "GenerateRoadLayout" => (d.Contains("Trail") ? "Trails" : "Roads") + " between the monuments placed before it (and those already on the map).",
            "GenerateRailRing" => "The ring rail around the island (Multi Island: on the largest islands only).",
            "GenerateRailLayout" => "Rails between the monuments and tunnel entrances placed before it.",
            "GenerateRailBranching" => "Branch lines off the rails. Needs the rail paths.",
            "GenerateRailSiding" => "Sidings next to the rails. Needs the rail paths.",
            "GenerateDungeonGrid" => "The train tunnel network under the map. Needs the tunnel entrances.",
            "GenerateDungeonBase" => "Builds the modules of the underwater labs placed by the step before it.",
            "GeneratePowerlineLayout" => "Plans power lines between monuments.",
            "GenerateOceanTopology" => "Marks ocean and offshore topology from the height map.",
            "GenerateCliffTopology" => "Marks steep slopes as cliff topology. Run it after Topology Map; the cliff and rock steps read it.",
            "GenerateClutterTopology" => "Marks clutter topology (small decor areas).",
            "GenerateTextures" => "Final terrain texture pass of the game.",
            "GenerateTerrainMesh" => "Game-side terrain mesh step; the map file is not changed by it.",
            "CollateTrainTracks" => "Links the train track pieces at run time; nothing reaches the map file.",
            "GenerateWireMeshes" => "Power line wires; purely visual (nothing reaches the map file).",
            "PlaceWaterTreatmentPipes" => "Pipes around the water treatment plant. Needs that monument.",
            "PlaceMonumentsRoadside" => $"Places {d.ToLowerInvariant()} along the roads. Needs roads (Road Layout, or roads on the map).",
            "PlaceMonumentsOffshore" => $"Places {d.ToLowerInvariant()} (oil rigs…) in the sea.",
            "PlaceJungleVines" => "Places swinging vine trees in the jungle biome.",
            "PlaceRiverObjects" => "Places river objects along the rivers.",
            _ => null,
        };
        if (what == null)
        {
            if (t.StartsWith("PlaceMonuments")) what = i <= 9 ? $"Places {d.ToLowerInvariant()} and stamps their terrain. Best before Terrain Erosion." : $"Places {d.ToLowerInvariant()}. Monuments already on the map are kept clear of (and count for Don't double up monuments).";
            else if (t.StartsWith("PlaceCliffs") || t.StartsWith("PlaceDecor")) what = $"Places {d.ToLowerInvariant()}. Reads Cliff Topology and the biome map; prefabs already on the map block spots.";
            else if (t.StartsWith("GenerateRiver")) what = $"{d} for the rivers. Needs rivers: River Layout in the same run, or rivers already on the map.";
            else if (t.StartsWith("GenerateRoad")) what = $"{d} for the roads. Needs roads: Road Layout in the same run, or roads already on the map.";
            else if (t.StartsWith("GenerateRail")) what = $"{d} for the rails. Needs rails: Rail Layout in the same run, or rails already on the map.";
            else if (t.StartsWith("GeneratePowerline") || t == "PlacePowerlineObjects") what = $"{d}. Needs power lines: Power Line Layout in the same run, or power lines on the map.";
            else if (t == "PlaceRoadObjects") what = $"{d} along the roads. Needs roads (Road Layout, or roads on the map).";
            else what = d + ".";
        }
        return $"{what}\n({t}, step {i}: seed + {i})";
    }

    // ---------------------------------------------------------------- setting tooltips
    // Fields that came without a tip get one here; every tip ends with the default (and range).
    static readonly Dictionary<string, string> GenTipText = new()
    {
        ["map.size"] = "Width of the new map in metres. Rerun Generation Steps always uses the size of the open map.",
        ["map.seed"] = "The same size and seed give the same map as the game. 0 = a random seed for each new map.",
        ["wc.tier0"] = "Share of the map (from the centre outwards) that counts as monument tier 0 (the outer ring, small monuments).",
        ["wc.tier1"] = "Share of the map that counts as monument tier 1 (middle ring).",
        ["wc.tier2"] = "Share of the map that counts as monument tier 2 (the centre, big monuments).",
        ["wc.biome.arid"] = "How much of the map is arid (desert). The biome shares are weights, like the game's server settings.",
        ["wc.biome.temperate"] = "How much of the map is temperate (grass, forest).",
        ["wc.biome.tundra"] = "How much of the map is tundra.",
        ["wc.biome.arctic"] = "How much of the map is arctic (snow).",
        ["wc.biome.jungle"] = "How much of the map is jungle.",
        ["wc.mainroads"] = "Main roads (asphalt, between the big monuments).",
        ["wc.sideroads"] = "Side roads (gravel).",
        ["wc.trails"] = "Dirt trails.",
        ["wc.rivers"] = "Rivers.",
        ["wc.powerlines"] = "Power lines with transmission towers.",
        ["wc.aboverails"] = "Rails above ground (ring rail and rail lines).",
        ["wc.belowrails"] = "Train tunnels under the map.",
        ["wc.underwaterlabs"] = "Underwater labs.",
        ["wc.prefabblacklist"] = "Prefabs the generator never places: parts of prefab paths or names, comma separated (e.g. oilrig, lighthouse).",
        ["wc.prefabwhitelist"] = "If not empty, the generator places only prefabs matching these names (comma separated).",
        ["hm.min"] = "Height the darkest land in the image becomes.",
        ["hm.max"] = "Height the brightest part of the image becomes.",
        ["hm.smooth"] = "How many smoothing passes run over the image heights.",
        ["hm.cuts"] = "How far the ocean cuts into the land at the image edges.",
        ["hm.offshore"] = "Depth of the water just off the coast.",
        ["hm.floor"] = "Depth of the sea bed.",
        ["hm.water"] = "Height in the image that becomes the water line.",
        ["hm.coastblur"] = "Blur the coastline so beaches slope gently.",
        ["hm.invert"] = "Dark = high instead of bright = high.",
        ["hm.flipv"] = "Flip the image top to bottom.",
        ["hm.normalize"] = "Stretch the image's grey values to use the whole range from Lowest to Highest land height.",
        ["cargo.fast"] = "The cargo path goes corner to corner instead of following the coast all the way.",
        ["cargo.shore"] = "How far from the shore the cargo ship path runs.",
        ["ads.gate1"] = "Letter prefabs on the first compound gate; <br> = new line, <size=N> = size (10 = normal).",
        ["ads.gate2"] = "Letter prefabs on the second compound gate; <br> = new line, <size=N> = size (10 = normal).",
        ["ads.bandit"] = "Letter prefabs at bandit camp; <br> = new line, <size=N> = size (10 = normal).",
        ["cp.seed"] = "Seed for the custom prefab spots. 0 = use the map seed.",
        ["cp.attempts"] = "How many random spots are tried for each copy before it is skipped.",
        ["dc.autofix"] = "Fix what the check finds straight away (one undo step). Off: only list it in the Double Check window.",
        ["dc.tolabove"] = "A prefab counts as floating when it is this far above the ground.",
        ["dc.tolbelow"] = "A prefab counts as buried when it is this far below the ground.",
        ["dc.monuments"] = "Check monuments by their terrain anchors.",
        ["dc.rocks"] = "Check rocks and cliffs by their mesh.",
        ["dc.other"] = "Check other generated prefabs (autospawn).",
        ["dc.all"] = "Also check prefabs you placed, building parts and everything else.",
        ["dc.alpha"] = "Check the terrain hole map: resolution and the holes monuments need.",
        ["dc.filluser"] = "Fill holes that no prefab explains. Off: keep them as your own holes.",
        ["dc.ignore"] = "Prefabs whose path contains any of these words are never checked (comma separated).",
    };

    static string GenFieldTip(GenField f, string prevLabel)
    {
        string tip = !string.IsNullOrEmpty(f.Tip) ? f.Tip : GenTipText.TryGetValue(f.Key, out var t) ? t : null;
        if (tip == null)
        {
            string l = f.Label;
            if (l.StartsWith("…") && prevLabel != null) l = prevLabel + " " + l;   // "…radius (m)" → "Cover the green circle …radius (m)"
            tip = l + ".";
        }
        string def = f.Kind switch
        {
            GenKind.Bool => f.Def == "true" ? "on" : "off",
            GenKind.Text => f.Def.Length == 0 ? "empty" : f.Def.Length > 60 ? null : f.Def,
            _ => f.Def,
        };
        if (def != null && !tip.Contains("Default", System.StringComparison.OrdinalIgnoreCase))
            tip += $"\nDefault: {def}" + (f.Kind is GenKind.Int or GenKind.Float && f.Max > f.Min ? $" (usual range {f.Min.ToString(GenInv)} – {f.Max.ToString(GenInv)}{(f.Unbounded ? ", any value allowed" : "")})" : "");
        return tip;
    }

}
