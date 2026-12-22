using Godot;
using System;
using System.Threading.Tasks;

namespace RustBuild;

// Progress window for the remaining slow one-shot operations (save / save as / autosave, heightmap / layer / .redata /
// CopyPaste / map image / Render Map export + import, merge, resize, map size, large pastes, building re-join, applying
// procedural steps, multi-prefab terrain stamps): the window is painted before the step starts so the editor never just
// stops; nested inside another progress window the step runs directly.
public partial class Main
{
    void SlowOp(string title, Action step, string text = null)
    {
        if (BusyActive) { step(); return; }
        _ = BusyRunSync(title, step, text);
    }

    async Task<T> SlowStep<T>(string title, Func<T> step, string text = null)
    {
        if (BusyActive) return step();
        var b = BusyBegin(title);
        try { if (text != null) b.Text = text; await BusyFrames(2); return step(); }
        finally { BusyEnd(b); }
    }

    // `using var x = new BusyScope(this, BusyBegin(...))`: the window closes when the method returns (null = no window).
    sealed class BusyScope : IDisposable
    {
        readonly Main _m; public readonly Busy B;
        public BusyScope(Main m, Busy b) { _m = m; B = b; }
        public void Dispose() { if (B != null) _m.BusyEnd(B); }
    }
}
