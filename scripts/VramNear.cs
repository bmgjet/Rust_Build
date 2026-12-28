using AssetStudio;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using ASM2D = AssetStudio.Texture2D;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Near the camera, textures the video memory limit made smaller (load plan / monitor) are read again at the
// Texture size setting while there is room under the limit; when the camera has moved away they go back to the
// planned size. Albedo-type textures only (normal maps stay at their 1024 cap).
public partial class Main
{
    const float VnRadius = 160f;
    readonly Dictionary<ImageTexture, (SerializedFile sf, long id)> _vnKey = new();
    readonly Dictionary<ImageTexture, string> _vnFKey = new();
    int _vnKeyCount = -1;
    readonly Dictionary<ImageTexture, (int baseMax, double seen)> _vnUp = new();   // upgraded → size before, last time near
    readonly Dictionary<Inst, ImageTexture[]> _vnInstTex = new();
    double _vnNext;
    int _vnUpgrades, _vnDowngrades;

    void VramNearReset() { _vnKey.Clear(); _vnFKey.Clear(); _vnKeyCount = -1; _vnUp.Clear(); _vnInstTex.Clear(); }

    // From VramTick (1 s) when idle and under the limit.
    void VramNearTick(long used, long limit)
    {
        double now = NowS;
        if (now < _vnNext || _cam == null || instances.Count == 0) return;
        _vnNext = now + 2;
        int user = Math.Clamp(_gfx.MaxTex, 64, 8192);
        if (_vnUp.Count == 0 && _vramTexCap >= user && _vramFloor >= 128 && string.IsNullOrEmpty(_vramAct)) return;   // nothing was lowered
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (_vnKeyCount != godotTexCache.Count + _ferriteTextures.Count)
        {
            _vnKey.Clear(); _vnFKey.Clear();
            foreach (var kv in _ferriteTextures) if (kv.Value is ImageTexture ft && GodotObject.IsInstanceValid(ft)) _vnFKey[ft] = kv.Key;   // FerriteMem.cs
            foreach (var kv in godotTexCache) if (kv.Value is ImageTexture it && GodotObject.IsInstanceValid(it)) _vnKey[it] = kv.Key;
            _vnKeyCount = godotTexCache.Count + _ferriteTextures.Count;
        }
        var cp = _cam.GlobalPosition;
        // textures of the prefabs near the camera, nearest first
        var near = new List<(float d, Inst ins)>();
        foreach (var ins in instances)
        {
            if (!InstAlive(ins) || !ins.Node.IsInsideTree()) continue;
            float d = ins.Node.GlobalPosition.DistanceTo(cp);
            if (d < VnRadius + 350f) near.Add((d, ins));
        }
        near.Sort((a, b) => a.d.CompareTo(b.d));
        var want = new List<ImageTexture>(); var seenSet = new HashSet<ImageTexture>();
        foreach (var (d0, ins) in near)
        {
            if (sw.ElapsedMilliseconds > 6) break;
            var g = InstGeoOf(ins);
            if (g == null || !g.Any) continue;
            var b = g.All; var q = new Vector3(Math.Clamp(cp.X, b.Position.X, b.End.X), Math.Clamp(cp.Y, b.Position.Y, b.End.Y), Math.Clamp(cp.Z, b.Position.Z, b.End.Z));
            if (q.DistanceTo(cp) > VnRadius) continue;
            if (!_vnInstTex.TryGetValue(ins, out var tx)) _vnInstTex[ins] = tx = VnTexturesOf(g.Meshes);
            foreach (var t in tx) if (GodotObject.IsInstanceValid(t) && seenSet.Add(t)) { want.Add(t); if (_vnUp.ContainsKey(t)) _vnUp[t] = (_vnUp[t].baseMax, now); }
        }
        // back to the planned size: upgraded textures not near for 20 s (also frees room for the new spot)
        foreach (var kv in _vnUp.ToList())
        {
            if (!GodotObject.IsInstanceValid(kv.Key)) { _vnUp.Remove(kv.Key); continue; }
            if (now - kv.Value.seen < 20 && used < limit * 85 / 100) continue;
            if (seenSet.Contains(kv.Key) && used < limit * 85 / 100) continue;
            int cur = Math.Max(kv.Key.GetWidth(), kv.Key.GetHeight()), n = 0;
            while ((cur >> n) > kv.Value.baseMax) n++;
            Image small = null;
            if (n > 0)   // from the client's files: read back from the graphics card it stopped the editor for a frame or more
            {
                if (_vnFKey.TryGetValue(kv.Key, out var fk)) small = FerriteTexAt(fk, kv.Value.baseMax, 0);
                else if (_vnKey.TryGetValue(kv.Key, out var uk) && uk.sf != null && bundles.Manager.LoadObjectByPathID(uk.sf, uk.id) is ASM2D ut) small = VnDecode(ut, kv.Value.baseMax);
                if (small == null || Math.Max(small.GetWidth(), small.GetHeight()) > kv.Value.baseMax) small = VramDropLevels(kv.Key.GetImage(), n);
            }
            if (small != null) { long b0 = VramTexBytes(kv.Key); kv.Key.SetImage(small); used -= b0 - VramTexBytes(kv.Key); _vnDowngrades++; }
            _vnUp.Remove(kv.Key);
            if (sw.ElapsedMilliseconds > 12) return;
        }
        long room = limit * 82 / 100 - used;
        foreach (var t in want)
        {
            if (room < (4L << 20) || sw.ElapsedMilliseconds > 14) break;
            int cur = Math.Max(t.GetWidth(), t.GetHeight());
            if (cur >= user || _vnUp.ContainsKey(t)) continue;
            Image img;
            if (_vnFKey.TryGetValue(t, out var fkey)) img = FerriteTexAt(fkey, user, cur);
            else
            {
                if (!_vnKey.TryGetValue(t, out var key) || key.sf == null || bundles.Manager.LoadObjectByPathID(key.sf, key.id) is not ASM2D src) continue;
                if (Math.Max(src.m_Width, src.m_Height) <= cur) continue;
                img = VnDecode(src, user);
            }
            if (img == null || Math.Max(img.GetWidth(), img.GetHeight()) <= cur) continue;
            long cost = VramTexBytes(img.GetWidth(), img.GetHeight(), img.GetFormat(), img.HasMipmaps()) - VramTexBytes(t);
            if (cost > room) continue;
            t.SetImage(img);
            _vnUp[t] = (cur, now);
            room -= cost; _vnUpgrades++;
        }
    }

    static ImageTexture[] VnTexturesOf(MeshInstance3D[] meshes)
    {
        var set = new HashSet<ImageTexture>();
        void Add(Godot.Texture2D t) { if (t is ImageTexture it) set.Add(it); }
        foreach (var mi in meshes)
        {
            if (!GodotObject.IsInstanceValid(mi) || mi.Mesh == null) continue;
            int n = mi.GetSurfaceOverrideMaterialCount();
            for (int s = 0; s < n; s++)
                if (mi.GetActiveMaterial(s) is StandardMaterial3D m)
                { Add(m.AlbedoTexture); Add(m.MetallicTexture); Add(m.RoughnessTexture); Add(m.AOTexture); Add(m.EmissionTexture); }
        }
        return set.ToArray();
    }

    // BuildTexture at a given size cap (main thread: bundle reads).
    static Image VnDecode(ASM2D t2, int cap)
    {
        int w = t2.m_Width, h = t2.m_Height, fmt = (int)t2.m_TextureFormat, mips = Math.Max(1, t2.m_MipCount);
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192 || DdsBuilder.Classify(fmt) != DdsBuilder.Kind.Compressed) return null;
        var data = PerfReadMips(t2, cap, ref w, ref h, ref mips, fmt);
        if (data == null || data.Length == 0) return null;
        var dds = DdsBuilder.BuildCompressed(w, h, mips, fmt, data);
        if (dds == null) return null;
        var img = new Image();
        if (DdsLoad(img, dds) != Error.Ok) return null;
        if (t2.m_Swizzle == 1 && fmt == 12) { img.Decompress(); UnpackDxt5nm(img); }
        return img;
    }
}
