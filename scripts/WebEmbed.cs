using Godot;
using System;

namespace RustBuild;

// The web views are made to be put on another website: "Copy embed code" next to Export copies an iframe for the last exported page. The page itself (WebPrefabPage.cs)
// knows when it is in an iframe: until the viewer takes control it lets the page round it scroll (wheel, swipe), and it has a
// full screen button.
public partial class Main
{
    static string WebEmbedCode(string path)
    {
        string file = Uri.EscapeDataString(System.IO.Path.GetFileName(path ?? "map_3d.html")).Replace("%2F", "/");
        string title = System.Net.WebUtility.HtmlEncode(System.IO.Path.GetFileNameWithoutExtension(path ?? "3D view").Replace('_', ' '));
        return $"<iframe src=\"{file}\" title=\"{title}\" style=\"width:100%;aspect-ratio:16/9;min-height:320px;border:0;border-radius:8px\" allow=\"fullscreen\" allowfullscreen loading=\"lazy\"></iframe>";
    }

    Button WebEmbedButton(Func<string> lastPath)
    {
        var b = new Button { Text = "Copy embed code", FocusMode = Control.FocusModeEnum.None, TooltipText = "Copies an <iframe> for the page you exported last, to paste into your website's HTML. Upload the .html file next to that page (or change src to where you put it)." };
        b.Pressed += () =>
        {
            string p = lastPath();
            if (string.IsNullOrEmpty(p)) { Notify("Export the page first, then copy its embed code", LogWarn); return; }
            DisplayServer.ClipboardSet(WebEmbedCode(p));
            Notify($"Embed code for {System.IO.Path.GetFileName(p)} copied", LogNotice);
        };
        return b;
    }
}
