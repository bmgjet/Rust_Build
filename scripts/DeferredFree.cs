// GPU resources released a few frames late (prevents a c0000005 crash in
// RenderingDevice::_uniform_set_update_shared, a draw or compute dispatch reading a uniform set that was freed under it).
// Used where the editor frees multimeshes / meshes while frames are still in flight: the server spawn layer's cells as the
// camera moves (ServerSpawns.cs).
using Godot;
using System.Collections.Generic;

namespace RustBuild;

/// <summary>
/// Releases rendering objects only after the frames that may still use them have been drawn. Freeing a multimesh, mesh
/// buffer or texture takes its uniform sets with it at once; when that happens between the frame's culling / render list
/// and its draws (or while the previous frame is still in flight on a fast GPU with several frames queued), the draw binds
/// a uniform set that no longer exists: the release build reads a null pointer, the debug build reports "Uniforms were
/// never supplied". Everything queued here is kept alive (a reference held, a RID not yet freed) for FramesLate drawn
/// frames, then freed on the main thread after a frame's draw (RenderingServer.FramePostDraw).
/// </summary>
public static class DeferredFree
{
    public const int FramesLate = 4;
    static readonly Queue<(ulong frame, Rid rid, GodotObject keep, System.Action then)> _q = new();
    static ulong _drawn;
    static bool _hooked;
    public static long Freed;
    public static int Pending => _q.Count;

    static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        RenderingServer.FramePostDraw += Drain;
    }

    /// <summary>The RID is freed (RenderingServer.FreeRid) after FramesLate more frames are drawn.</summary>
    public static void FreeRid(Rid rid) { if (!rid.IsValid) return; Hook(); _q.Enqueue((_drawn + FramesLate, rid, null, null)); }

    /// <summary>A reference to the object is held for FramesLate more frames (then dropped, or then runs first).</summary>
    public static void Keep(GodotObject o, System.Action then = null) { if (o == null && then == null) return; Hook(); _q.Enqueue((_drawn + FramesLate, default, o, then)); }

    /// <summary>A reference held for FramesLate more frames, then dropped (not disposed: the wrapper may be shared).</summary>
    public static void Hold(object o) { if (o == null) return; Keep(null, () => System.GC.KeepAlive(o)); }

    static void Drain()
    {
        _drawn++;
        if (_drawn % 1800 == 0) GD.Print($"[deferredfree] {Freed} released late so far, {_q.Count} waiting");
        while (_q.Count > 0 && _q.Peek().frame <= _drawn)
        {
            var (_, rid, keep, then) = _q.Dequeue();
            try
            {
                then?.Invoke();
                if (rid.IsValid) RenderingServer.FreeRid(rid);
                if (keep is RefCounted rc && GodotObject.IsInstanceValid(rc)) rc.Dispose();   // our reference only: freed when nothing else holds it
            }
            catch (System.Exception e) { GD.PrintErr($"[deferredfree] {e.Message}"); }
            Freed++;
        }
    }

    /// <summary>Everything queued freed now (the map is gone, or the engine shuts down).</summary>
    public static void FlushAll()
    {
        while (_q.Count > 0)
        {
            var (_, rid, keep, then) = _q.Dequeue();
            try { then?.Invoke(); if (rid.IsValid) RenderingServer.FreeRid(rid); if (keep is RefCounted rc && GodotObject.IsInstanceValid(rc)) rc.Dispose(); } catch { }
        }
    }
}
