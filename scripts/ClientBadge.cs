using Godot;
using RustBuild.Core;

namespace RustBuild;

// Which kind of Rust client the editor reads from, as a small logo left of the loading screen's progress bar:
// a shaded cube for a Unity client (Bundles\*.bundle), a wound ferrite ring for a Ferrite client (data\content\*.fpack).
// Boot sets it as soon as the client folder is recognised; map loads use the same screen and keep it. Both are drawn here
// (own drawings, not Unity's or Facepunch's logos), so they stay sharp at any interface scale.
public partial class ClientBadge : Control
{
    public enum Kind { None, Unity, Ferrite }
    Kind _kind;
    public Kind Client { get => _kind; set { _kind = value; QueueRedraw(); } }

    public override void _Draw()
    {
        var c = Size * 0.5f; float r = Mathf.Min(Size.X, Size.Y) * 0.46f;
        if (_kind == Kind.Unity) Cube(c, r);
        else if (_kind == Kind.Ferrite) Ring(c, r);
    }

    void Cube(Vector2 c, float r)
    {
        var p = new Vector2[6];   // the hexagon outline, from the top corner clockwise
        for (int i = 0; i < 6; i++) p[i] = c + Vector2.FromAngle(Mathf.DegToRad(-90f + 60f * i)) * r;
        DrawColoredPolygon(new[] { p[0], p[1], c, p[5] }, new Color(0.96f, 0.97f, 0.98f));
        DrawColoredPolygon(new[] { p[1], p[2], p[3], c }, new Color(0.42f, 0.46f, 0.52f));
        DrawColoredPolygon(new[] { p[5], c, p[3], p[4] }, new Color(0.68f, 0.72f, 0.77f));
        var line = new Color(0.08f, 0.09f, 0.11f); float w = Mathf.Max(2f, r * 0.11f);
        foreach (int i in new[] { 1, 3, 5 }) DrawLine(c, p[i], line, w, true);
        DrawPolyline(new[] { p[0], p[1], p[2], p[3], p[4], p[5], p[0] }, new Color(0.96f, 0.97f, 0.98f), Mathf.Max(1.5f, r * 0.05f), true);
    }

    void Ring(Vector2 c, float r)
    {
        float mid = r * 0.68f, band = r * 0.42f;
        DrawArc(c, mid, 0f, Mathf.Tau, 64, new Color(0.24f, 0.26f, 0.3f), band, true);
        DrawArc(c, mid - band * 0.18f, 0f, Mathf.Tau, 64, new Color(0.36f, 0.39f, 0.44f), band * 0.22f, true);
        const int turns = 14;   // copper wire round the core, each turn slightly slanted
        float w = Mathf.Max(2f, r * 0.15f);
        for (int i = 0; i < turns; i++)
        {
            float a = Mathf.Tau * i / turns;
            var a0 = c + Vector2.FromAngle(a - 0.07f) * (mid - band * 0.66f);
            var a1 = c + Vector2.FromAngle(a + 0.07f) * (mid + band * 0.66f);
            DrawLine(a0, a1, new Color(0.72f, 0.33f, 0.12f), w, true);
            DrawLine(a0.Lerp(a1, 0.12f), a0.Lerp(a1, 0.88f), new Color(0.98f, 0.62f, 0.3f), w * 0.4f, true);
        }
    }
}

public partial class Main
{
    ClientBadge _clientBadge; Label _clientBadgeName; Control _clientBadgeBox;

    // LoadingBackdrop hook (LoadingArt.cs): the progress panel's content moves into a row, right of the logo.
    void ClientBadgeBuild(PanelContainer panel)
    {
        if (panel.GetChildCount() == 0 || panel.GetChild(0) is not Control content) return;
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 18);
        var box = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, Visible = false };
        _clientBadge = new ClientBadge { CustomMinimumSize = new Vector2(72, 64), MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddChild(_clientBadge);
        _clientBadgeName = new Label { HorizontalAlignment = HorizontalAlignment.Center };
        _clientBadgeName.AddThemeFontSizeOverride("font_size", 15);
        box.AddChild(_clientBadgeName);
        panel.RemoveChild(content);
        row.AddChild(box); row.AddChild(content);
        panel.AddChild(row);
        _clientBadgeBox = box;
        ClientBadgeRefresh();
    }

    // The client folder's kind (nothing is shown while no folder is known). Boot calls it again after another folder is chosen.
    void ClientBadgeRefresh()
    {
        if (_clientBadge == null) return;
        var k = string.IsNullOrEmpty(ClientRoot) ? ClientBadge.Kind.None
            : ClientLayout.IsFerrite(ClientRoot) ? ClientBadge.Kind.Ferrite
            : ClientLayout.IsUnity(ClientRoot) ? ClientBadge.Kind.Unity : ClientBadge.Kind.None;
        _clientBadge.Client = k;
        _clientBadgeName.Text = k == ClientBadge.Kind.Ferrite ? "Ferrite" : "Unity";
        _clientBadgeBox.Visible = k != ClientBadge.Kind.None;
    }
}
