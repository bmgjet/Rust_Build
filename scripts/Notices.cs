using Godot;
using System;
using System.Linq;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Help ▸ About ▸ Third-party notices: THIRD_PARTY_NOTICES.txt (embedded in the assembly, so the single exe carries it;
// the same file goes into the download zip and onto the website). Its Godot section is generated from the engine
// (DebugEngineLicenses), and the window falls back to the engine's live lists if the resource were missing.
public partial class Main
{
    PanelContainer _noticesWin;

    static string ThirdPartyNotices()
    {
        try
        {
            using var s = typeof(Main).Assembly.GetManifestResourceStream("RustBuild.THIRD_PARTY_NOTICES.txt");
            if (s != null) { using var r = new System.IO.StreamReader(s); return r.ReadToEnd(); }
        }
        catch { }
        return "RustBuild - third-party notices (resource missing)\n\n" + EngineLicenseSection();
    }

    // Godot's own licence plus every component built into the engine, as the engine reports them.
    static string EngineLicenseSection()
    {
        var sb = new System.Text.StringBuilder();
        string ver = "?";
        try { ver = Engine.GetVersionInfo()["string"].AsString(); } catch { }
        sb.Append($"==== GODOT ENGINE BEGIN (generated from the engine {ver}: Main.DebugEngineLicenses) ====\n");
        sb.Append("Godot Engine\nhttps://godotengine.org/license\n\n").Append(Engine.GetLicenseText().TrimEnd()).Append("\n\n");
        sb.Append("Components built into the Godot engine:\n\n");
        foreach (var c in Engine.GetCopyrightInfo())
        {
            sb.Append("- ").Append(c["name"].AsString()).Append('\n');
            foreach (var part in c["parts"].AsGodotArray())
            {
                var pd = part.AsGodotDictionary();
                foreach (var cr in pd["copyright"].AsGodotArray()) sb.Append("    (c) ").Append(cr.AsString()).Append('\n');
                sb.Append("    License: ").Append(pd["license"].AsString()).Append('\n');
            }
        }
        sb.Append("\nLicence texts of the components above:\n");
        var lic = Engine.GetLicenseInfo();
        foreach (var k in lic.Keys.Select(k => k.AsString()).OrderBy(k => k, StringComparer.Ordinal))
            sb.Append("\n---- ").Append(k).Append(" ----\n").Append(lic[k].AsString().TrimEnd()).Append('\n');
        sb.Append("==== GODOT ENGINE END ====\n");
        return sb.ToString();
    }


    void ToggleThirdPartyNotices()
    {
        if (_noticesWin == null)
        {
            if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
            var vs = GetViewport().GetVisibleRect().Size;
            _noticesWin = new PanelContainer { Name = "ThirdPartyNotices", Visible = false, Position = new Vector2(Mathf.Max(8, vs.X * 0.5f - 380), 70) };
            var v = new VBoxContainer();
            var te = new TextEdit
            {
                Name = "NoticesText", Text = ThirdPartyNotices(), Editable = false, WrapMode = TextEdit.LineWrappingMode.Boundary,
                CustomMinimumSize = new Vector2(740, Mathf.Clamp(vs.Y - 220, 300, 640)), SizeFlagsVertical = Control.SizeFlags.ExpandFill,
                ContextMenuEnabled = true, SelectingEnabled = true,
            };
            te.AddThemeFontSizeOverride("font_size", 13);
            v.AddChild(te);
            var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
            var copy = new Button { Text = "Copy all" };
            copy.Pressed += () => DisplayServer.ClipboardSet(te.Text);
            row.AddChild(copy);
            v.AddChild(row);
            _noticesWin.AddChild(v);
            MakeFloating(_noticesWin, "Third-party notices", 760, 0);
        }
        _noticesWin.Visible = !_noticesWin.Visible;
        if (_noticesWin.Visible) _noticesWin.MoveToFront();
    }

    // Hook (BuildAboutPanel): buttons under the About text. Synchronous (the text goes straight into the window's padding), so the buttons exist as soon as BuildAboutPanel returns.
    void AboutAddButtons(RichTextLabel rt)
    {
        var host = (Node)_aboutPanel.GetNodeOrNull("FloatRoot/Pad") ?? _aboutPanel;
        var body = new VBoxContainer { Name = "AboutBody", SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        host.AddChild(body);
        body.AddChild(rt);
        rt.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        var notices = new Button { Text = "Third-party notices…", TooltipText = "Licences of the software RustBuild is built with" };
        notices.Pressed += ToggleThirdPartyNotices;
        var log = new Button { Text = "Open log folder", TooltipText = "rustbuild.log (send it with a bug report)" };
        log.Pressed += () => AboutMetaClicked("openlog");
        row.AddChild(notices); row.AddChild(log);
        body.AddChild(row);
    }

}
