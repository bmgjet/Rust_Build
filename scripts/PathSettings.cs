using Godot;
using System.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using PD = RustBuild.MapIO.PathData;

namespace RustBuild;

// ui46: one settings block for the selected path (Path Tools ▸ Settings tab, was "Props"). A heading names the path and its
// kind; a Tier list replaces the bare Hierarchy number (rails: ring / branch / siding, roads: ring road / road / trail, as the
// generator sets them); rows that the path type doesn't use are hidden (powerlines have no footprint); "Game defaults" writes
// the generator's own values for the type (GenerateRail* / GenerateRoad* / GenerateRiverLayout). The header of the window
// shows a one-line summary of the selected path with a Settings button. Every edit goes through PedEdit / SetPathProp
// (undo, co-op path sync, saved in the map's PathData).
public partial class Main
{
    Label _pathSettingsHead, _pathSettingsSum; OptionButton _pathSettingsTier; Control _pathSettingsTierRow, _pathSettingsSumRow; Button _pathSettingsDef; bool _pathSettingsSync;
    int _pathSettingsTab = -1;

    static string[] PathSettingsTierNames(string type) => type switch
    {
        "Rail" => new[] { "Ring (main line)", "Branch", "Siding" },
        "Road" => new[] { "Ring road", "Road", "Trail" },
        _ => null
    };

    void PathSettingsBuild(VBoxContainer v)
    {
        _pathSettingsTab = _ppTabs.GetChildCount() - 1;
        _pathSettingsHead = PPLabel("", 13f, new Color(0.85f, 1f, 0.85f));
        v.AddChild(_pathSettingsHead); v.MoveChild(_pathSettingsHead, 0);
        var tr = new HBoxContainer(); tr.AddThemeConstantOverride("separation", 4);
        tr.AddChild(PPSmall("Tier"));
        _pathSettingsTier = PP("Tier", new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "The path's hierarchy as the generator sets it. Rails: 0 ring, 1 branch (lines to monuments), 2 siding. Roads: 0 ring road, 1 road, 2 trail (dirt, no mesh)." });
        _pathSettingsTier.ItemSelected += i => { if (!_pathSettingsSync) PedEdit("path tier", p => p.hierarchy = (int)i); };
        tr.AddChild(_pathSettingsTier);
        _pathSettingsDef = PPBtn(tr, "PathDefaults", "Game defaults", "Set width, padding, fade, random scale, offsets, splat and topology to the generator's values for this kind of path (one undo step)", () => PathSettingsDefaults());
        _pathSettingsDef.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        v.AddChild(tr); v.MoveChild(tr, 1);
        _pathSettingsTierRow = tr;
        foreach (var cb in new[] { _pedSiding }) cb.Visible = false;   // the Tier list has Siding
        PathSettingsGridRow(_pedHier, false);
        _pathTerrainEditProps[5].Step = 0.005; _pathTerrainEditProps[5].CustomArrowStep = 0.05;   // terrain offset: the generator's −0.125 m (a 0.05 step showed −0.1 and re-synced every poll)
        // header summary (always visible above the tabs)
        if (_pathStatus?.GetParent() is VBoxContainer root)
        {
            var sr = new HBoxContainer(); sr.AddThemeConstantOverride("separation", 4);
            _pathSettingsSum = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
            _pathSettingsSum.AddThemeFontSizeOverride("font_size", 12); _pathSettingsSum.Modulate = new Color(0.8f, 0.9f, 1f);
            sr.AddChild(_pathSettingsSum);
            var b = PPBtn(sr, "PathSettingsBtn", "Settings", "Show this path's settings (Settings tab)", () => { if (_ppTabs != null && _pathSettingsTab >= 0) _ppTabs.CurrentTab = _pathSettingsTab; });
            b.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
            root.AddChild(sr); root.MoveChild(sr, _pathStatus.GetIndex() + 1);
            _pathSettingsSumRow = sr;
        }
    }

    // a grid row = the label before the control + the control
    static void PathSettingsGridRow(Control c, bool show)
    {
        if (c == null) return;
        c.Visible = show;
        if (c.GetParent() is GridContainer g && c.GetIndex() > 0 && g.GetChild(c.GetIndex() - 1) is Label l) l.Visible = show;
    }

    void PathSettingsRefresh()
    {
        if (_pathSettingsHead == null || !IsInstanceValid(_pathSettingsHead)) return;
        var pv = _selPath; var pd = pv?.Data;
        bool normal = pd != null && pv.BlobKind == 0;
        string type = PathTypeOf(pv);
        bool trail = normal && type == "Road" && IsTrailPath(pd);
        bool power = normal && type == "Powerline";
        var tiers = normal ? PathSettingsTierNames(type) : null;
        _pathSettingsSync = true;
        if (tiers != null)
        {
            if (_pathSettingsTier.ItemCount != tiers.Length || _pathSettingsTier.GetItemText(0) != tiers[0]) { _pathSettingsTier.Clear(); foreach (var t in tiers) _pathSettingsTier.AddItem(t); }
            _pathSettingsTier.Selected = System.Math.Clamp(pd.hierarchy, 0, tiers.Length - 1);
        }
        _pathSettingsSync = false;
        _pathSettingsTier.Visible = tiers != null; _pathSettingsTierRow.GetChild<Control>(0).Visible = tiers != null;
        _pathSettingsDef.Visible = normal && !power; _pathSettingsDef.Disabled = !normal || power;
        string kind = !normal ? "" : tiers != null ? tiers[System.Math.Clamp(pd.hierarchy, 0, tiers.Length - 1)].ToLowerInvariant() : type.ToLowerInvariant();
        _pathSettingsHead.Text = pd == null ? $"Select a path to see its settings (type: {PathTypeLabels[System.Math.Clamp(_newPathTypeIx, 0, PathTypeLabels.Length - 1)]})."
            : !normal ? $"{type} '{pd.name}': this kind of path has no settings here (see its own tab)."
            : power ? $"{type} '{pd.name}' — saved with the map. The game uses only the poles and Start / End."
            : $"{type} '{pd.name}' ({kind}) — saved with the map. 0 = the editor's default for {(trail ? "trails" : type.ToLowerInvariant() + "s")}.";
        // rows the type doesn't use
        foreach (var sb in _pathTerrainEditProps) PathSettingsGridRow(sb, !power);
        PathSettingsGridRow(_pedRand, !power); PathSettingsGridRow(_pedMeshOff, !power); PathSettingsGridRow(_pedSplatOpt, !power);
        if (_pedTopoOpt?.GetParent() is Control tr) tr.Visible = !power;
        if (_ppCtl.TryGetValue("PowerWires", out var w)) w.Visible = pd == null || power;
        _pedSpline.TooltipText = power ? "Curve the wires' route through the poles (the game's powerlines are not splines)" : "Cubic hermite curve through the nodes (off = straight segments)";
        if (_pathSettingsSum != null && IsInstanceValid(_pathSettingsSum))
        {
            _pathSettingsSumRow.Visible = normal;
            if (normal)
            {
                var (wd, _, _, _, _, to, sp, tp, _) = PathApplyParams(pd);
                string sn = sp == 0 ? "none" : SplatLayerNames[System.Math.Clamp(System.Numerics.BitOperations.TrailingZeroCount(sp), 0, 7)];
                _pathSettingsSum.Text = power ? $"{type} · {pd.nodes.Length} poles{(pd.start ? " · start" : "")}{(pd.end ? " · end" : "")}"
                    : $"{kind} · width {wd:0.##} m · terrain {to:0.###} m · {sn} · {TopoBitNames(tp)}{(pd.spline ? " · spline" : "")}{(pd.start ? " · start" : "")}{(pd.end ? " · end" : "")}";
                _pathSettingsSum.TooltipText = _pathSettingsSum.Text;
            }
        }
    }

    // the generator's values for this path's kind (and tier)
    static bool PathSettingsDefaultsFor(string type, int tier, PD p)
    {
        switch (type)
        {
            case "Rail": p.spline = true; p.width = 4f; p.innerPadding = 1f; p.outerPadding = 1f; p.innerFade = 1f; p.outerFade = 32f; p.randomScale = 1f; p.meshOffset = 0f; p.terrainOffset = -0.125f; p.splat = 128; p.topology = 524288; return true;
            case "River": p.spline = true; p.width = 8f; p.innerPadding = 1f; p.outerPadding = 1f; p.innerFade = 16f; p.outerFade = 64f; p.randomScale = 0.75f; p.meshOffset = -0.5f; p.terrainOffset = -1.5f; p.splat = 128; p.topology = 16384; return true;
            case "Road":
                p.spline = true; p.innerPadding = 1f; p.outerPadding = 1f; p.innerFade = 1f; p.outerFade = 8f; p.randomScale = 0.75f; p.meshOffset = 0f; p.terrainOffset = -0.125f; p.topology = 2048;
                p.width = tier == 0 ? 12f : tier == 1 ? 10f : 4f; p.splat = tier >= 2 ? 1 : 128; return true;
            default: return false;
        }
    }

    public string PathSettingsDefaults()
    {
        var pv = _selPath; if (pv == null || pv.BlobKind != 0) return PedFail("select a road, rail or river first");
        string type = PathTypeOf(pv); int tier = pv.Data.hierarchy;
        var probe = new PD(); if (!PathSettingsDefaultsFor(type, tier, probe)) return PedFail($"{type.ToLowerInvariant()}s have no generator defaults to set");
        PedEdit("path game defaults", p => PathSettingsDefaultsFor(type, tier, p));
        PedMsg($"'{pv.Data.name}': the generator's {type.ToLowerInvariant()} settings");
        return "ok";
    }
}
