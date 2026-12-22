using Godot;
using System;
using System.Threading;
using System.Threading.Tasks;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Shared progress window for anything that takes more than a moment (cargo path, Break, Double Check, save, big deletes,
// undo of big steps, imports/exports…): title, step text, percentage bar (or a moving bar when the amount is unknown),
// elapsed time and Cancel when the operation supports it. While it is up the editor below is dimmed and takes no clicks
// or keys (Esc = Cancel); the camera still flies (RMB look, WASD/Q/E, wheel speed — ProgressCam.cs). A soft window
// (map loading) sits at the bottom without the dim.
//   var b = BusyBegin("Generating cargo ship path", cancellable: true);
//   BusyReport(b, 0.4f, "pass 1200");          // any thread
//   await BusyYield(b);                         // main-thread loops: lets the window repaint every ~40 ms
//   var r = await BusyWorker(b, ct => Work(ct)); // pure data work on a worker thread
//   BusyEnd(b);
//   await BusyRunSync("Saving map", () => SaveTo(path));   // a synchronous step: window painted first, then the step
public partial class Main
{
    public sealed class Busy
    {
        public string Title, Text = "";
        public volatile float Frac = -1f;   // < 0 = unknown amount
        public CancellationTokenSource Cts;
        public bool Soft;
        public bool Cancelled => Cts != null && Cts.IsCancellationRequested;
        public CancellationToken Token => Cts?.Token ?? CancellationToken.None;
        internal ulong StartMs, LastYieldMs;
    }

    CanvasLayer _busyLayer; Label _busyTitle, _busyText, _busyTime; ProgressBar _busyBar; Button _busyCancel;
    Busy _busy;
    int _busyDepth;
    public bool BusyActive => _busy != null;

    public Busy BusyBegin(string title, bool cancellable = false, bool soft = false)
    {
        if (_busy != null)   // nested step (e.g. Double Check after Generate): reuse the open window, new title
        {
            _busyDepth++;
            _busy.Title = title; _busy.Text = ""; _busy.Frac = -1f;
            if (cancellable && _busy.Cts == null) _busy.Cts = new CancellationTokenSource();
            BusyTick();
            return _busy;
        }
        BusyEnsureUi();
        _busy = new Busy { Title = title, Cts = cancellable ? new CancellationTokenSource() : null, StartMs = Time.GetTicksMsec(), Soft = soft };
        _busy.LastYieldMs = _busy.StartMs;
        _busyDepth = 0;
        BusyLayout(soft);
        _busyLayer.Visible = true;
        GetTree().ProcessFrame += BusyTick;
        BusyTick();
        GD.Print($"[busy] {title}");
        return _busy;
    }

    public void BusyReport(Busy b, float frac, string text = null)
    {
        if (b == null) return;
        b.Frac = frac;
        if (text != null) b.Text = text;
    }

    public void BusyEnd(Busy b)
    {
        if (b == null || b != _busy) return;
        if (_busyDepth > 0) { _busyDepth--; return; }
        GD.Print($"[busy] {b.Title} done in {Time.GetTicksMsec() - b.StartMs} ms{(b.Cancelled ? " (cancelled)" : "")}");
        _busy = null;
        GetTree().ProcessFrame -= BusyTick;
        if (_busyLayer != null) _busyLayer.Visible = false;
    }

    // Main-thread loops call this often; it returns a frame (window repaint, Cancel click) about every 40 ms.
    public async Task BusyYield(Busy b)
    {
        if (b == null) return;
        ulong now = Time.GetTicksMsec();
        if (now - b.LastYieldMs < 40) return;
        BusyTick();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        b.LastYieldMs = Time.GetTicksMsec();
    }

    public async Task BusyFrames(int n)
    {
        for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (_busy != null) _busy.LastYieldMs = Time.GetTicksMsec();
    }

    // Pure data work (no nodes / RenderingServer) on a worker thread; continues on the main thread.
    public async Task<T> BusyWorker<T>(Busy b, Func<CancellationToken, T> work)
    {
        var tok = b?.Token ?? CancellationToken.None;
        var r = await Task.Run(() => work(tok));
        if (b != null) b.LastYieldMs = Time.GetTicksMsec();
        return r;
    }

    // A step that reads only bundle / map data (no nodes) but was written for the main thread (shared caches): it runs on a
    // worker while the editor's own per-frame work is paused (Main._Process returns early), so only the progress window
    // and rendering run on the main thread meanwhile.
    bool _busyExclusive;
    public async Task<T> BusyExclusive<T>(Busy b, Func<T> work)
    {
        _busyExclusive = true;
        try { var r = await Task.Run(work); if (b != null) b.LastYieldMs = Time.GetTicksMsec(); return r; }
        finally { _busyExclusive = false; }
    }

    // A synchronous step that cannot report progress: the window (moving bar) is painted first, then the step runs.
    public async Task BusyRunSync(string title, Action step, string text = null)
    {
        var b = BusyBegin(title);
        try
        {
            if (text != null) b.Text = text;
            await BusyFrames(2);
            step();
        }
        finally { BusyEnd(b); }
    }

    void BusyTick()
    {
        var b = _busy;
        if (b == null || _busyLayer == null) return;
        _busyTitle.Text = b.Title;
        _busyText.Text = b.Cancelled ? "cancelling…" : b.Text ?? "";
        float f = b.Frac;
        bool known = f >= 0f;
        _busyBar.Indeterminate = !known;
        _busyBar.ShowPercentage = known;
        if (known) _busyBar.Value = Mathf.Clamp(f, 0f, 1f) * 100.0;
        double s = (Time.GetTicksMsec() - b.StartMs) / 1000.0;
        _busyTime.Text = s >= 1.0 ? $"{s:0} s" : "";
        _busyCancel.Visible = b.Cts != null;
        _busyCancel.Disabled = b.Cancelled;
        BusyAutoCancelTick();   // MapLoadingView.cs: verifier
    }

    // _UnhandledInput hook: nothing reaches the editor while busy; Esc cancels.
    bool BusyBlocksInput(InputEvent e)
    {
        if (_busy == null) return false;
        if (e is InputEventKey k && k.Pressed && k.Keycode == Key.Escape) _busy.Cts?.Cancel();
        BusyCameraInput(e);
        GetViewport().SetInputAsHandled();
        return true;
    }

    void BusyEnsureUi()
    {
        if (_busyLayer != null) return;
        _busyLayer = new CanvasLayer { Name = "Busy", Layer = 20, Visible = false };
        AddChild(_busyLayer);
        var dim = _busyDim = new ColorRect { Color = new Color(0f, 0f, 0f, 0.28f), MouseFilter = Control.MouseFilterEnum.Stop };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dim.GuiInput += e => { if (BusyCameraInput(e)) dim.AcceptEvent(); };
        _busyLayer.AddChild(dim);
        var center = _busyCenter = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _busyLayer.AddChild(center);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(700, 0) };   // wide, fixed: one-line text never re-wraps
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.125f, 0.15f, 0.97f), BorderColor = new Color(0.35f, 0.42f, 0.52f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 18, ContentMarginRight = 18, ContentMarginTop = 14, ContentMarginBottom = 14,
        });
        center.AddChild(panel);
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 8);
        panel.AddChild(vb);
        var top = new HBoxContainer();
        _busyTitle = new Label { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _busyTitle.AddThemeFontSizeOverride("font_size", 16);
        _busyTime = new Label { Modulate = new Color(1, 1, 1, 0.6f) };
        top.AddChild(_busyTitle); top.AddChild(_busyTime);
        vb.AddChild(top);
        _busyBar = new ProgressBar { MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(660, 22) };
        _busyBar.AddThemeStyleboxOverride("fill", new StyleBoxFlat { BgColor = new Color(0.86f, 0.42f, 0.18f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        _busyBar.AddThemeStyleboxOverride("background", new StyleBoxFlat { BgColor = new Color(0.06f, 0.07f, 0.09f), CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3 });
        vb.AddChild(_busyBar);
        _busyText = new Label { AutowrapMode = TextServer.AutowrapMode.Off, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(660, 0), Modulate = new Color(1, 1, 1, 0.75f) };   // single line: long text ends in …
        vb.AddChild(_busyText);
        var bb = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        _busyCancel = new Button { Text = "Cancel", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stop (Esc); nothing is changed" };
        _busyCancel.Pressed += () => _busy?.Cts?.Cancel();
        bb.AddChild(_busyCancel);
        vb.AddChild(bb);
    }

}
