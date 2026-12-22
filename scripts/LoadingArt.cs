using Godot;

namespace RustBuild;

// The loading screen keeps the splash art up behind its progress bar: the finished splash pose (logo, "Rust Build", embers, a light
// sweep every few seconds) fills the screen and the progress panel sits along the bottom. The startup splash fades into
// the same picture, so the hand-over is seamless; map loads that show the full loading screen get it too.
public partial class Main
{
    SplashScreen _loadArt;

    // EnsureLoadingOverlay hook.
    void LoadingBackdrop(ColorRect bg, CenterContainer center, Label title)
    {
        bg.Color = SplashScreen.BootBg;
        _loadArt = new SplashScreen { Name = "LoadingArt", Backdrop = true };
        _loadLayer.AddChild(_loadArt);
        _loadArt.MoveVisualsTo(_loadLayer, 1);   // above the background, under the progress panel
        center.SetAnchorsPreset(Control.LayoutPreset.BottomWide);
        center.OffsetLeft = 0; center.OffsetRight = 0; center.OffsetTop = -175; center.OffsetBottom = -24;
        title.Visible = false;   // the art carries the name
        LoadOverlayExtras(bg, center);   // MapLoadingView.cs: map picture, Cancel, Esc
        if (center.GetChildCount() > 0 && center.GetChild(0) is PanelContainer panel)
        {
            ClientBadgeBuild(panel);   // ClientBadge.cs: Unity / Ferrite logo
            panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color(0.05f, 0.06f, 0.075f, 0.82f), BorderColor = new Color(0.86f, 0.27f, 0.15f, 0.55f), BorderWidthTop = 2,
                ContentMarginLeft = 20, ContentMarginRight = 20, ContentMarginTop = 12, ContentMarginBottom = 12,
                CornerRadiusTopLeft = 5, CornerRadiusTopRight = 5, CornerRadiusBottomLeft = 5, CornerRadiusBottomRight = 5,
            });
        }
    }

}
