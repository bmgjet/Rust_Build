using Godot;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Co-op state sync, protocol 4 (Coop.cs has the session / transport):
//   • Edit messages (Prefabs, Terrain, Paths, Entity, CustomTopo) carry [origin peer][sequence]. The host stamps the
//     origin, applies and relays to everyone in its order. An editor skips the echo of its own edits, and when another
//     editor's change arrives it keeps whatever it changed itself but has not sent yet (that goes to the host after it
//     and wins there too) — so live strokes and drags never jitter back.
//   • Prefab records: path, prefab id, transform, category, building-block grade, group (network key), hidden / locked.
//   • Terrain: 64×64-cell tiles of each layer; a message lists, per changed tile, a bitmask of the changed cells and
//     their new values, so two people sculpting the same rows of the map don't overwrite each other's areas.
//   • Streaming: gizmo / mouse drags send the dragged prefabs at 15 Hz, sculpt / paint strokes the touched layer at
//     10 Hz, prefab-brush strokes the new prefabs at 5 Hz; the release commits the final state as before.
//   • Map size / layer resolution changes: the host re-sends the whole map to everyone; a joined editor uploads its map
//     to the host (MapUpload), which reloads it and re-sends it to all.
//   • Anti-entropy: every 10 s the host sends hashes of every part of its state; an idle joined editor with nothing in
//     flight compares and asks for a resync of whatever differs. DebugCoopSync() runs the same check on demand.
public partial class Main
{
    const int CoopTile = 64;
    int _coopSentSeq, _coopEchoSeq, _coopHostSeq;   // client: edits sent / echoed back by the host (in flight = sent > echoed)
    string _coopMetaSig = ""; bool _coopAwaitSnap;  // waiting for the host's map after a structural change
    GTransform? _coopKeepCam;
    int _coopApplied, _coopResyncs, _coopTilesSent, _coopKeptCells, _coopSyncToken;
    double _coopNextLive, _coopNextSync;
    string _coopSyncLast = "(not checked yet)";
    readonly Dictionary<int, string> _coopSyncReports = new();
    readonly Dictionary<int, string> _coopGroupNet = new();
    readonly Dictionary<string, int> _coopGroupLocal = new();
    int _coopHi0 = int.MaxValue, _coopHi1 = -1, _coopHj0 = int.MaxValue, _coopHj1 = -1;
    float _coopTx0 = float.MaxValue, _coopTx1 = float.MinValue, _coopTz0 = float.MaxValue, _coopTz1 = float.MinValue;
    bool _coopTopoDirty;

    void CoopSyncReset()
    {
        _coopSentSeq = _coopEchoSeq = _coopHostSeq = 0; _coopMetaSig = ""; _coopAwaitSnap = false; _coopKeepCam = null;
        CoopInReset();   // CoopLoadingBar.cs
        _coopSyncReports.Clear(); _coopGroupNet.Clear(); _coopGroupLocal.Clear(); _coopSyncLast = "(not checked yet)";
        _coopHi1 = _coopHj1 = -1; _coopHi0 = _coopHj0 = int.MaxValue; _coopTx0 = _coopTz0 = float.MaxValue; _coopTx1 = _coopTz1 = float.MinValue;
    }

    // ---------------------------------------------------------------- prefab records
    sealed class CoopPrefRec
    {
        public string Path = "", Cat = "Decor", Group = ""; public uint Pid; public GTransform Xf; public int Grade = -1; public byte Flags;
        public ulong H; public string HId;   // CoopProtocol.cs: cached state hash of (HId, this) — records are never changed once made
        public bool Same(CoopPrefRec o) => o != null && Path == o.Path && Cat == o.Cat && Grade == o.Grade && Group == o.Group && Flags == o.Flags && Xf.IsEqualApprox(o.Xf);
    }

    CoopPrefRec CoopRecOf(Inst ins) => new()
    {
        Path = InstPath(ins) ?? "", Pid = ins.Id, Xf = ins.Node.GlobalTransform, Cat = CoopCatOf(ins), Grade = IsBlockInst(ins) ? BlockGrade(ins) : -1,
        Group = CoopGroupKey(ins.GroupId), Flags = (byte)((_selHidden.Contains(ins) ? 1 : 0) | (_selLocked.Contains(ins) ? 2 : 0)),
    };

    // The category SaveTo would write (blocks live in their own blob: ""); new placements keep a category they carry
    // in Orig (monument_marker names, generator prefabs).
    string CoopCatOf(Inst ins)
    {
        if (IsBlockInst(ins)) return "";
        string c = !ins.Modified && ins.Orig != null ? ins.Orig.category
            : ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category;
        return string.IsNullOrEmpty(c) ? "Decor" : c;
    }

    void CoopSetCat(Inst ins, string cat)
    {
        if (string.IsNullOrEmpty(cat) || CoopCatOf(ins) == cat || IsBlockInst(ins)) return;
        if (ins.MapIndex >= 0 && _world != null && ins.MapIndex < _world.prefabs.Count) _world.prefabs[ins.MapIndex].category = cat;
        if (ins.Orig == null) { ins.Modified = true; ins.Orig = new PrefabData { id = ins.Id }; }   // category carrier only (SaveTo builds the transform)
        ins.Orig.category = cat;
        _mmOverlay?.QueueRedraw();   // monument_marker names on the minimap
    }

    // Groups are session-only local numbers; on the wire a group is "<creator peer>:<its local number>".
    string CoopGroupKey(int gid)
    {
        if (gid == 0) return "";
        if (!_coopGroupNet.TryGetValue(gid, out var k)) { k = $"{_coopPeerId}:{gid}"; _coopGroupNet[gid] = k; _coopGroupLocal[k] = gid; }
        return k;
    }
    int CoopGroupLocal(string key)
    {
        if (string.IsNullOrEmpty(key)) return 0;
        if (!_coopGroupLocal.TryGetValue(key, out var g)) { g = ++_groupCounter; _coopGroupLocal[key] = g; _coopGroupNet[g] = key; }
        return g;
    }

    // [flags: 1 full list (remove everything else), 2 deflated] then records + removed ids.
    static byte[] CoopEncodePrefabs(List<(string id, CoopPrefRec r)> up, List<string> rm, bool full)
    {
        var body = Bytes(w =>
        {
            w.Write(up.Count);
            foreach (var (id, r) in up)
            {
                w.Write(id); w.Write(r.Path); w.Write(r.Pid);
                var b = r.Xf.Basis;
                foreach (var v in new[] { b.X, b.Y, b.Z, r.Xf.Origin }) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
                w.Write(r.Cat ?? ""); w.Write((sbyte)System.Math.Clamp(r.Grade, -1, 100)); w.Write(r.Group ?? ""); w.Write(r.Flags);
            }
            w.Write(rm.Count);
            foreach (var id in rm) w.Write(id);
        });
        bool z = body.Length > 16 * 1024;
        if (z) body = Deflate(body);
        var o = new byte[body.Length + 1];
        o[0] = (byte)((full ? 1 : 0) | (z ? 2 : 0));
        System.Buffer.BlockCopy(body, 0, o, 1, body.Length);
        return o;
    }

    static (bool full, List<(string id, CoopPrefRec r)> up, List<string> rm) CoopDecodePrefabs(byte[] pl)
    {
        byte f = pl[0];
        var body = pl.AsSpan(1).ToArray();
        if ((f & 2) != 0) body = Inflate(body);
        using var r = new BinaryReader(new MemoryStream(body));
        int nu = r.ReadInt32();
        var up = new List<(string, CoopPrefRec)>(nu);
        Vector3 V() => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        for (int k = 0; k < nu; k++)
        {
            string id = r.ReadString();
            var rec = new CoopPrefRec { Path = r.ReadString(), Pid = r.ReadUInt32() };
            var bx = V(); var by = V(); var bz = V(); var o = V();
            rec.Xf = new GTransform(new Basis(bx, by, bz), o);
            rec.Cat = r.ReadString(); rec.Grade = r.ReadSByte(); rec.Group = r.ReadString(); rec.Flags = r.ReadByte();
            up.Add((id, rec));
        }
        int nr = r.ReadInt32(); var rm = new List<string>(nr);
        for (int k = 0; k < nr; k++) rm.Add(r.ReadString());
        return ((f & 1) != 0, up, rm);
    }

    // ---------------------------------------------------------------- edit framing
    static byte[] CoopEditFrame(int origin, int seq, byte[] body)
    {
        var o = new byte[body.Length + 8];
        System.BitConverter.TryWriteBytes(new System.Span<byte>(o, 0, 4), origin);
        System.BitConverter.TryWriteBytes(new System.Span<byte>(o, 4, 4), seq);
        System.Buffer.BlockCopy(body, 0, o, 8, body.Length);
        return o;
    }

    void CoopBroadcastEdit(CoopMsg t, byte[] body)
    {
        if (_coopClient) CoopSend(_coopLink, t, CoopEditFrame(_coopPeerId, ++_coopSentSeq, body));
        else CoopBroadcast(t, CoopEditFrame(0, ++_coopHostSeq, body));
    }

    // Joined editor: an edit relayed by the host (or a host-originated restore / resync).
    void CoopClientApplyEdit(CoopMsg t, byte[] pl)
    {
        if (pl.Length < 8) return;
        int origin = System.BitConverter.ToInt32(pl, 0), seq = System.BitConverter.ToInt32(pl, 4);
        if (origin == _coopPeerId && origin != 0) { if (seq > _coopEchoSeq) _coopEchoSeq = seq; return; }   // our own edit coming back
        CoopInEnqueue(t, pl.AsSpan(8).ToArray(), origin);   // CoopLoadingBar.cs
    }

    // ---------------------------------------------------------------- live streaming
    bool CoopLocalBusy => _sculpting || _painting || _dragging || _gzDrag != GzPart.None || _brushing;

    HashSet<Inst> CoopDragSet()
    {
        var s = new HashSet<Inst>();
        if (_gzDrag != GzPart.None) foreach (var i in _gzBefore.Keys) s.Add(i);
        if (_dragging) foreach (var i in _dragBefore.Keys) s.Add(i);
        return s;
    }

    void CoopStreamLive(double now)
    {
        if (now < _coopNextLive || CoopMapLoading || _coopAwaitSnap || _world == null) return;
        if (_gzDrag != GzPart.None || _dragging) { _coopNextLive = now + 1.0 / 15.0; CoopScanPrefabs(CoopDragSet(), false); }
        else if (_brushing) { _coopNextLive = now + 0.2; CoopScanPrefabs(instances, true); }
        else if (_sculpting || _painting)
        {
            _coopNextLive = now + 0.1;
            foreach (var (key, get, res, elem) in CoopLayers())
            {
                bool want = _sculpting ? key == "height" : _paintLayerType switch { 0 => key == "splat", 1 => key == "biome", 2 => key == "alpha", 3 => key == "topo", WaterLayer => key == "water", _ => key.StartsWith("c:") };
                if (want) CoopDiffLayer(key, get(), res, elem);
            }
        }
    }

    // ---------------------------------------------------------------- terrain tiles
    // Changed tiles of one layer vs its shadow → Terrain messages; the shadow is updated to what was sent.
    void CoopDiffLayer(string key, System.Span<byte> span, int res, int elem)
    {
        if (!_coopLayerShadow.TryGetValue(key, out var sh) || sh.Length != span.Length) { _coopLayerShadow[key] = span.ToArray(); CoopLayerTouched(key); return; }
        CoopZoneClipLayer(key, span, sh, res, elem);   // CoopZones.cs: cells outside the player's edit zones go back
        int rowB = res * elem;
        if (res <= 0 || span.Length == 0 || span.Length % rowB != 0 || (span.Length / rowB) % res != 0) return;
        int rows = span.Length / rowB, tN = (res + CoopTile - 1) / CoopTile, perPlane = tN * tN;
        bool[] mark = null; List<int> dirty = null;
        for (int r = 0; r < rows; r++)
        {
            var a = span.Slice(r * rowB, rowB); var b = sh.AsSpan(r * rowB, rowB);
            if (a.SequenceEqual(b)) continue;
            mark ??= new bool[rows / res * perPlane]; dirty ??= new List<int>();
            int tb = (r / res) * perPlane + (r % res / CoopTile) * tN;
            for (int tx = 0; tx < tN; tx++)
            {
                if (mark[tb + tx]) continue;
                int c0 = tx * CoopTile * elem, n = System.Math.Min(CoopTile * elem, rowB - c0);
                if (!a.Slice(c0, n).SequenceEqual(b.Slice(c0, n))) { mark[tb + tx] = true; dirty.Add(tb + tx); }
            }
        }
        if (dirty == null) return;
        CoopLayerTouched(key);   // CoopProtocol.cs: cached state hash of this layer is stale
        int total = span.Length;
        for (int k0 = 0; k0 < dirty.Count; k0 += 256)
        {
            int cnt = System.Math.Min(256, dirty.Count - k0);
            var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
                for (int k = 0; k < cnt; k++) { bw.Write(dirty[k0 + k]); CoopWriteTile(bw, span, sh, res, elem, dirty[k0 + k], false); }
            var z = Deflate(ms.ToArray());
            CoopBroadcastEdit(CoopMsg.Terrain, Bytes(w => { w.Write(key); w.Write(total); w.Write(res); w.Write(elem); w.Write((byte)0); w.Write(cnt); w.Write(z.Length); w.Write(z); }));
        }
        _coopTilesSent += dirty.Count;
    }

    static (int p, int i0, int j0, int w, int h) CoopTileRect(int t, int res)
    {
        int tN = (res + CoopTile - 1) / CoopTile, perPlane = tN * tN, rem = t % perPlane;
        int i0 = rem % tN * CoopTile, j0 = rem / tN * CoopTile;
        return (t / perPlane, i0, j0, System.Math.Min(CoopTile, res - i0), System.Math.Min(CoopTile, res - j0));
    }

    // Mask of the cells that differ from sh (all = every cell) + their values; sh (if given) takes the new values.
    static void CoopWriteTile(BinaryWriter bw, System.ReadOnlySpan<byte> src, byte[] sh, int res, int elem, int t, bool all)
    {
        var (p, i0, j0, w, h) = CoopTileRect(t, res);
        var mask = new byte[CoopTile * CoopTile / 8];
        var vals = new MemoryStream();
        int rowB = res * elem;
        for (int jj = 0; jj < h; jj++)
        {
            int rowOff = (p * res + j0 + jj) * rowB + i0 * elem;
            for (int ii = 0; ii < w; ii++)
            {
                int off = rowOff + ii * elem;
                var cur = src.Slice(off, elem);
                if (!all && cur.SequenceEqual(sh.AsSpan(off, elem))) continue;
                int bit = jj * CoopTile + ii;
                mask[bit >> 3] |= (byte)(1 << (bit & 7));
                vals.Write(cur);
                if (sh != null) cur.CopyTo(sh.AsSpan(off, elem));
            }
        }
        bw.Write(mask); bw.Write(vals.GetBuffer(), 0, (int)vals.Length);
    }

    // Terrain body: key, total, res, elem, mode (0 = tiles of changed cells, 1 = whole layer).
    void CoopApplyTerrain(byte[] pl, byte[] tiles = null)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        string key = r.ReadString(); int total = r.ReadInt32(), res = r.ReadInt32(), elem = r.ReadInt32(); byte mode = r.ReadByte();
        CoopLayerTouched(key);
        foreach (var (k, get, lres, lelem) in CoopLayers())
        {
            if (k != key) continue;
            var span = get();
            if (span.Length != total || lres != res || lelem != elem)
            {
                GD.PrintErr($"[coop] terrain {key} size mismatch ({span.Length} vs {total})");
                if (_coopClient) CoopRequestResync("meta");
                return;
            }
            if (!_coopLayerShadow.TryGetValue(key, out var sh) || sh.Length != total) _coopLayerShadow[key] = sh = span.ToArray();
            if (mode == 1)
            {
                int zl0 = r.ReadInt32(); var raw = tiles ?? Inflate(r.ReadBytes(zl0));
                if (raw.Length != total) return;
                raw.CopyTo(span); System.Buffer.BlockCopy(raw, 0, sh, 0, total);
                CoopMarkTerrainRefresh(key, res, 0, res - 1, 0, res - 1);
                _coopApplied++;
                return;
            }
            int cnt = r.ReadInt32(), zl = r.ReadInt32();
            using var tr = new BinaryReader(new MemoryStream(tiles ?? Inflate(r.ReadBytes(zl))));   // tiles: inflated on a worker (CoopLoadingBar.cs)
            int rowB = res * elem, kept = 0;
            var v = new byte[elem];
            for (int n = 0; n < cnt; n++)
            {
                int t = tr.ReadInt32(); var mask = tr.ReadBytes(CoopTile * CoopTile / 8);
                var (p, i0, j0, w, h) = CoopTileRect(t, res);
                for (int bit = 0; bit < CoopTile * CoopTile; bit++)
                {
                    if ((mask[bit >> 3] & (1 << (bit & 7))) == 0) continue;
                    tr.Read(v, 0, elem);
                    int jj = bit / CoopTile, ii = bit % CoopTile;
                    if (ii >= w || jj >= h) continue;
                    int off = (p * res + j0 + jj) * rowB + (i0 + ii) * elem;
                    if (off < 0 || off + elem > total) continue;
                    if (span.Slice(off, elem).SequenceEqual(sh.AsSpan(off, elem))) v.CopyTo(span.Slice(off, elem));
                    else kept++;   // changed here and not sent yet: ours follows
                    System.Buffer.BlockCopy(v, 0, sh, off, elem);
                }
                CoopMarkTerrainRefresh(key, res, i0, i0 + w - 1, j0, j0 + h - 1);
            }
            _coopKeptCells += kept; _coopApplied++;
            return;
        }
        if (_coopClient && !key.StartsWith("c:")) CoopRequestResync("meta");   // a layer the host has and we don't
    }

    void CoopMarkTerrainRefresh(string key, int res, int i0, int i1, int j0, int j1)
    {
        if (key == "height") { _coopHi0 = System.Math.Min(_coopHi0, i0); _coopHi1 = System.Math.Max(_coopHi1, i1); _coopHj0 = System.Math.Min(_coopHj0, j0); _coopHj1 = System.Math.Max(_coopHj1, j1); }
        else if (key == "topo") _coopTopoDirty = true;
        else if (key.StartsWith("c:")) _customTopoDirty = true;
        else
        {
            float half = _heightSize * 0.5f, s = _heightSize / (float)System.Math.Max(1, res);
            _coopTx0 = System.Math.Min(_coopTx0, -half + (i0 - 1) * s); _coopTx1 = System.Math.Max(_coopTx1, -half + (i1 + 2) * s);
            _coopTz0 = System.Math.Min(_coopTz0, -half + (j0 - 1) * s); _coopTz1 = System.Math.Max(_coopTz1, -half + (j1 + 2) * s);
        }
    }

    // Refresh visuals once per frame after remote terrain changes (only the touched chunks / texture rect).
    void CoopFlushRefresh()
    {
        if (_coopHi1 >= 0 && _chunksX > 0)
        {
            int sc = Step * Chunk;
            int cz0 = System.Math.Clamp((_coopHj0 - 3) / sc, 0, _chunksX - 1), cz1 = System.Math.Clamp((_coopHj1 + 3) / sc, 0, _chunksX - 1);
            int cx0 = System.Math.Clamp((_coopHi0 - 3) / sc, 0, _chunksX - 1), cx1 = System.Math.Clamp((_coopHi1 + 3) / sc, 0, _chunksX - 1);
            RebuildHeightRegion(cz0, cz1, cx0, cx1);
            UpdateMinimapChunks(cz0, cz1, cx0, cx1);
            _coopHi0 = _coopHj0 = int.MaxValue; _coopHi1 = _coopHj1 = -1;
            ZipMarkDirty();
        }
        if (_coopTx1 > _coopTx0 && CoopTexFlushDue())   // CoopProtocol.cs: remote strokes re-upload the terrain textures ≤ 5×/s
        {
            float x0 = _coopTx0, x1 = _coopTx1, z0 = _coopTz0, z1 = _coopTz1;
            _coopTx0 = _coopTz0 = float.MaxValue; _coopTx1 = _coopTz1 = float.MinValue;
            if (_terrainSplatMat != null || _realTerrainTex) RebakeAlbedoRect(x0, x1, z0, z1);
            else if (_chunks != null && _heightSize > 0)
            {
                float half = _heightSize * 0.5f, cw = _heightSize / (float)_chunksX;
                int a0 = System.Math.Clamp((int)((x0 + half) / cw), 0, _chunksX - 1), a1 = System.Math.Clamp((int)((x1 + half) / cw), 0, _chunksX - 1);
                int b0 = System.Math.Clamp((int)((z0 + half) / cw), 0, _chunksX - 1), b1 = System.Math.Clamp((int)((z1 + half) / cw), 0, _chunksX - 1);
                RebuildChunkRect(b0, b1, a0, a1);
            }
        }
        if (_coopTopoDirty)
        {
            _coopTopoDirty = false;
            if (_topo != null && _topoMap?.data != null && _topoMap.data.Length == _topo.Length * 4) MemoryMarshal.AsBytes(_topo.AsSpan()).CopyTo(_topoMap.data);
            CoopTopologyWaterTopoReceived();   // CoopTopologyWater.cs: water + overlay follow received topology
        }
        CoopTopologyWaterTick();
    }

    // View-only editor painted: send back the host's tiles (as everyone has them) for what it touched.
    void CoopDenyTerrain(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        string key = r.ReadString(); int total = r.ReadInt32(), res = r.ReadInt32(), elem = r.ReadInt32(); byte mode = r.ReadByte();
        byte[] src = _coopLayerShadow.TryGetValue(key, out var sh) && sh.Length == total ? sh : null;
        if (src == null) foreach (var (k, get, _, _) in CoopLayers()) if (k == key) { var sp = get(); if (sp.Length == total) src = sp.ToArray(); }
        if (src == null) return;
        if (mode == 1) { CoopSendFullLayer(p, key); return; }
        int cnt = r.ReadInt32(), zl = r.ReadInt32();
        using var tr = new BinaryReader(new MemoryStream(Inflate(r.ReadBytes(zl))));
        var tiles = new List<int>();
        for (int n = 0; n < cnt; n++)
        {
            tiles.Add(tr.ReadInt32()); var mask = tr.ReadBytes(CoopTile * CoopTile / 8);
            int bits = 0; foreach (var b in mask) bits += System.Numerics.BitOperations.PopCount(b);
            tr.BaseStream.Seek((long)bits * elem, SeekOrigin.Current);
        }
        var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) foreach (var t in tiles) { bw.Write(t); CoopWriteTile(bw, src, null, res, elem, t, true); }
        var z = Deflate(ms.ToArray());
        CoopSend(p, CoopMsg.Terrain, CoopEditFrame(0, 0, Bytes(w => { w.Write(key); w.Write(total); w.Write(res); w.Write(elem); w.Write((byte)0); w.Write(tiles.Count); w.Write(z.Length); w.Write(z); })));
    }

    void CoopSendFullLayer(CoopPeer p, string key)
    {
        foreach (var (k, get, res, elem) in CoopLayers())
        {
            if (k != key) continue;
            var raw = get().ToArray();
            CoopSend(p, CoopMsg.Terrain, CoopEditFrame(0, 0, Bytes(w => { w.Write(key); w.Write(raw.Length); w.Write(res); w.Write(elem); w.Write((byte)1); var z = Deflate(raw); w.Write(z.Length); w.Write(z); })));
            return;
        }
    }

    // ---------------------------------------------------------------- structural changes (map size, resolutions)
    string CoopMetaSig() => _world == null ? "" :
        $"{_world.size}|{_heightSize}|" + string.Join(",", CoopLayers().Where(l => !l.key.StartsWith("c:")).Select(l => $"{l.key}:{l.res}:{l.get().Length}"));

    void CoopStructuralChange(string meta)
    {
        if (_coopHost)
        {
            GD.Print($"[coop] map structure changed ({_coopMetaSig} → {meta}): re-sending the map");
            CoopInitShadows();
            foreach (var p in _coopPeers.Where(p => p.Authed && !p.Closing)) CoopSendSnapshot(p);
            CoopNotify("The map size changed — sent the map to everyone again.", new Color(0.6f, 0.85f, 1f));
        }
        else CoopUploadOrRevert();
    }

    // Joined editor changed the whole map (size, resolution, rotate): upload it; a viewer gets the host's map back.
    void CoopUploadOrRevert()
    {
        if (!_coopClient || _coopLink == null) return;
        _coopAwaitSnap = true;   // no diffs until the host's map arrives
        if (CoopViewOnly) { CoopRequestResync("meta"); CoopViewOnlyFlash("Map-wide change not applied: you are view-only."); return; }
        string tmp = System.IO.Path.Combine(CoopDir, "client_upload.map");
        System.IO.Directory.CreateDirectory(CoopDir);
        if (!SaveTo(tmp)) { CoopRequestResync("meta"); return; }
        var map = File.ReadAllBytes(tmp);
        CoopSend(_coopLink, CoopMsg.MapUpload, Bytes(w => { w.Write(map.Length); w.Write(map); }));
        CoopStatus($"Sent the changed map to the host ({map.Length / 1048576.0:F1} MB)…");
    }

    void CoopHostMapUpload(CoopPeer p, byte[] pl)
    {
        if (!CoopMayEdit(p)) { _coopDenied++; CoopSend(p, CoopMsg.Denied, Bytes(w => { w.Write((byte)CoopMsg.MapUpload); w.Write(0); })); if (CoopMapLoading) p.NeedSnap = true; else CoopSendSnapshot(p); return; }
        if (CoopMapLoading) { _coopUploadQueued = (p, pl); GD.Print($"[coop] map upload from {p.Name} waits for the current load"); return; }   // CoopProtocol.cs: never two reloads at once
        using var r = new BinaryReader(new MemoryStream(pl));
        var map = r.ReadBytes(r.ReadInt32());
        string tmp = System.IO.Path.Combine(CoopDir, "upload_" + p.Id + ".map");
        System.IO.Directory.CreateDirectory(CoopDir);
        File.WriteAllBytes(tmp, map);
        CoopStatus($"{p.Name} changed the whole map — reloading it for everyone…");
        CoopNotify($"{p.Name} changed the whole map (size / rotation) — reloading.", CoopPeerColor(p.Id));
        _ = CoopHostReloadUpload(tmp, MapFile);
    }

    async Task CoopHostReloadUpload(string tmp, string keep)
    {
        var cam = _cam?.GlobalTransform;
        string pw = _mapPassword; bool locked = _mapPasswordLocked; var blob = locked ? CoopFindBlob(PasswordBlobId)?.data : null;
        await ReloadMapAsync(tmp);   // CoopOnMapLoaded sends the new map to every editor
        CoopRestoreHostPassword(pw, locked, blob);   // an editor's upload never changes the host's password
        if (!string.IsNullOrEmpty(keep)) MapFile = keep;   // the host keeps saving to its own file
        if (cam is GTransform c && _cam != null) _cam.GlobalTransform = c;
    }

    void CoopRequestResync(params string[] keys)
    {
        if (!_coopClient || _coopLink == null) return;
        if (keys.Contains("meta")) _coopAwaitSnap = true;
        CoopSend(_coopLink, CoopMsg.Resync, Bytes(w => { w.Write(keys.Length); foreach (var k in keys) w.Write(k); }));
    }

    // ---------------------------------------------------------------- snapshot id matching
    // Network ids of the host's prefabs onto the instances loaded from its snapshot: same path, nearest position + rotation.
    int CoopMatchSnapshotIds()
    {
        if (_coopSnapIds == null) return 0;
        static (int, int, int) Q(Vector3 p) => ((int)System.Math.Floor(p.X * 20), (int)System.Math.Floor(p.Y * 20), (int)System.Math.Floor(p.Z * 20));
        var buckets = new Dictionary<(string, int, int, int), List<int>>();
        for (int i = 0; i < _coopSnapIds.Count; i++)
        {
            var e = _coopSnapIds[i]; var (a, b, c) = Q(e.pos);
            if (!buckets.TryGetValue((e.path, a, b, c), out var l)) buckets[(e.path, a, b, c)] = l = new List<int>();
            l.Add(i);
        }
        var used = new bool[_coopSnapIds.Count];
        int matched = 0, local = 0;
        foreach (var ins in instances)
        {
            if (!CoopLive(ins)) continue;
            var xf = ins.Node.GlobalTransform; string path = (InstPath(ins) ?? "").ToLowerInvariant();
            var (qa, qb, qc) = Q(xf.Origin);
            int best = -1; float bestD = float.MaxValue;
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) for (int dz = -1; dz <= 1; dz++)
            {
                if (!buckets.TryGetValue((path, qa + dx, qb + dy, qc + dz), out var l)) continue;
                foreach (int k in l)
                {
                    if (used[k]) continue;
                    var e = _coopSnapIds[k];
                    float d = (e.pos - xf.Origin).LengthSquared() + (e.b.X - xf.Basis.X).LengthSquared() + (e.b.Y - xf.Basis.Y).LengthSquared() + (e.b.Z - xf.Basis.Z).LengthSquared();
                    if (d < bestD) { bestD = d; best = k; }
                }
            }
            if (best >= 0) { used[best] = true; ins.NetId = _coopSnapIds[best].id; matched++; }
            else { ins.NetId = $"{_coopPeerId}:u{++_coopNetCounter}"; local++; }   // never "m<index>": that names a host prefab
        }
        int loose = CoopMatchLoose(used);   // CoopProtocol.cs: same prefab nearby (e.g. a different height) → the host's id + transform
        matched += loose; local -= loose;
        if (local > 0 || matched != _coopSnapIds.Count) GD.Print($"[coop] snapshot ids: {matched}/{_coopSnapIds.Count} matched, {local} local-only instance(s)");
        return matched;
    }

    // ---------------------------------------------------------------- state hashes (anti-entropy, DebugCoopSync)
    static ulong CoopHash64(System.ReadOnlySpan<byte> b)
    {
        const ulong P1 = 0x9E3779B185EBCA87UL, P2 = 0xC2B2AE3D27D4EB4FUL;
        ulong h0 = P1, h1 = P2, h2 = 0x165667B19E3779F9UL, h3 = 0x85EBCA77C2B2AE63UL;
        var u = MemoryMarshal.Cast<byte, ulong>(b);
        int i = 0;
        for (; i + 4 <= u.Length; i += 4)
        {
            h0 = System.Numerics.BitOperations.RotateLeft(h0 + u[i] * P2, 31) * P1;
            h1 = System.Numerics.BitOperations.RotateLeft(h1 + u[i + 1] * P2, 31) * P1;
            h2 = System.Numerics.BitOperations.RotateLeft(h2 + u[i + 2] * P2, 31) * P1;
            h3 = System.Numerics.BitOperations.RotateLeft(h3 + u[i + 3] * P2, 31) * P1;
        }
        for (; i < u.Length; i++) h0 = System.Numerics.BitOperations.RotateLeft(h0 + u[i] * P2, 31) * P1;
        for (int k = u.Length * 8; k < b.Length; k++) h1 = (h1 ^ b[k]) * P1;
        ulong h = System.Numerics.BitOperations.RotateLeft(h0, 1) + System.Numerics.BitOperations.RotateLeft(h1, 7) + System.Numerics.BitOperations.RotateLeft(h2, 12) + System.Numerics.BitOperations.RotateLeft(h3, 18);
        h ^= (ulong)b.Length; h ^= h >> 33; h *= P2; h ^= h >> 29;
        return h;
    }
    static ulong CoopHashStr(string s) => CoopHash64(System.Text.Encoding.UTF8.GetBytes(s ?? ""));

    Dictionary<string, ulong> CoopStateHashes()
    {
        var d = new Dictionary<string, ulong>();
        if (_world == null) return d;
        d["meta"] = CoopHashStr(CoopMetaSig());
        d["prefabs"] = CoopPrefabsHash(out int count);   // CoopProtocol.cs: order-free sum of per-record hashes (no sort, no text)
        d["prefabs.count"] = (ulong)count;
        foreach (var (key, get, _, _) in CoopLayers()) d[key] = CoopLayerHash(key, get);   // CoopProtocol.cs: re-hashed only after the layer changed
        foreach (var k in CoopItemKinds) d["i:" + k] = CoopItemsHash(k);
        d["e:orph"] = CoopHash64(CoopEntityBytes("orph"));
        d["custop"] = CoopHashStr(CoopCustomTopoSig());
        return d;
    }

    void CoopSyncTick(double now)
    {
        CoopPwTick();   // CoopItems.cs
        if (!_coopHost || now < _coopNextSync) return;
        _coopNextSync = now + 10.0;
        if (!_coopPeers.Any(p => p.Authed && !p.Closing)) return;
        if (CoopLocalBusy || CoopMapLoading || CoopInBusy) { _coopNextSync = now + 2.0; return; }
        CoopSendSyncHash(null, false, 0);
    }

    void CoopSendSyncHash(CoopPeer only, bool report, int token)
    {
        if (!CoopLocalBusy) CoopScanLocal(true);   // flush first: the hashes describe what everyone was sent
        var h = CoopStateHashes();
        var pl = Bytes(w => { w.Write(token); w.Write(report); w.Write(h.Count); foreach (var kv in h) { w.Write(kv.Key); w.Write(kv.Value); } });
        if (only != null) CoopSend(only, CoopMsg.SyncHash, pl);
        else CoopBroadcast(CoopMsg.SyncHash, pl);
    }

    void CoopClientSyncHash(byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int token = r.ReadInt32(); bool report = r.ReadBoolean(); int n = r.ReadInt32();
        var host = new Dictionary<string, ulong>();
        for (int i = 0; i < n; i++) host[r.ReadString()] = r.ReadUInt64();
        string res;
        if (_coopLoading || !_coopReady || _coopAwaitSnap || CoopLocalBusy || CoopMapLoading || CoopInBusy) res = "busy (editing / loading)";
        else
        {
            CoopScanLocal(true);   // our unsent edits go first; the host orders them after this check
            if (_coopSentSeq > _coopEchoSeq) res = $"busy ({_coopSentSeq - _coopEchoSeq} edit(s) in flight)";
            else
            {
                var mine = CoopStateHashes();
                var bad = host.Keys.Union(mine.Keys).Where(k => !host.TryGetValue(k, out var a) || !mine.TryGetValue(k, out var b) || a != b).OrderBy(k => k).ToList();
                if (bad.Count == 0) res = $"ok {host.Count} parts equal ({mine.GetValueOrDefault("prefabs.count")} prefabs)";
                else
                {
                    res = "MISMATCH " + string.Join(", ", bad.Select(k => k == "prefabs.count" ? $"prefab count host {host.GetValueOrDefault(k)} / here {mine.GetValueOrDefault(k)}" : k));
                    var keys = bad.Select(k => k == "prefabs.count" ? "prefabs" : k).Distinct().ToList();
                    if (keys.Contains("meta")) keys = new List<string> { "meta" };
                    _coopResyncs += keys.Count;
                    CoopRequestResync(keys.ToArray());
                }
            }
        }
        if (report || res.StartsWith("MISMATCH")) { _coopSyncLast = res; GD.Print($"[coop] sync check: {res}"); }
        if (report) CoopSend(_coopLink, CoopMsg.SyncReport, Bytes(w => { w.Write(token); w.Write(res); }));
    }

    void CoopHostSyncReport(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        r.ReadInt32(); string text = r.ReadString();
        _coopSyncReports[p.Id] = text;
        GD.Print($"[coop] sync report from {p.Name}: {text}");
    }

    // A joined editor asks for parts of the host's state ("?" = run a hash check now and report).
    void CoopHostResync(CoopPeer p, byte[] pl)
    {
        using var r = new BinaryReader(new MemoryStream(pl));
        int n = r.ReadInt32(); var keys = new List<string>();
        for (int i = 0; i < n; i++) keys.Add(r.ReadString());
        if (keys.Contains("meta")) { GD.Print($"[coop] resync {p.Name}: whole map"); if (CoopMapLoading) p.NeedSnap = true; else CoopSendSnapshot(p); return; }
        if (keys.Any(k => k != "?") && !CoopLocalBusy) CoopScanLocal(true);
        foreach (var key in keys)
        {
            if (key == "?") { CoopSendSyncHash(p, true, 0); continue; }
            GD.Print($"[coop] resync {p.Name}: {key}");
            if (key == "prefabs")
            {
                var all = instances.Where(CoopLive).Select(i => (NetIdOf(i), CoopRecOf(i))).ToList();
                CoopSend(p, CoopMsg.Prefabs, CoopEditFrame(0, 0, CoopEncodePrefabs(all, new List<string>(), true)));
            }
            else if (key.StartsWith("i:") && CoopItemKinds.Contains(key[2..])) CoopSendFullItems(p, key[2..]);
            else if (key == "custop") CoopSend(p, CoopMsg.CustomTopo, CoopEditFrame(0, 0, CoopEncodeCustomTopoFull()));
            else if (key == "e:orph") CoopSend(p, CoopMsg.Entity, CoopEditFrame(0, 0, Bytes(w => { w.Write("orph"); var z = Deflate(CoopEntityBytes("orph")); w.Write(z.Length); w.Write(z); })));
            else CoopSendFullLayer(p, key);
        }
    }


    // ---------------------------------------------------------------- map prefabs without an instance
    // Entries of world.prefabs that no instance draws (unresolvable / model-less prefabs the Procedural Manager adds,
    // or loaded ones that failed to build). SaveTo keeps them, so they are part of the shared map: synced as entity
    // kind "orph" (sorted list); applying drops local ones the sender lacks and appends the missing ones.
    List<int> CoopOrphanIdx()
    {
        var l = new List<int>();
        if (_world?.prefabs == null) return l;
        var placed = new HashSet<int>();
        foreach (var ins in instances) if (!ins.Deleted && ins.MapIndex >= 0) placed.Add(ins.MapIndex);
        for (int i = 0; i < _world.prefabs.Count; i++)
            if (!deletedMapIndices.Contains(i) && !placed.Contains(i) && !IsBlockGenerated(_world.prefabs[i])) l.Add(i);
        return l;
    }

    static string CoopOrphanKey(PrefabData p) => FormattableString.Invariant($"{p.id}|{p.category}|{p.position?.x:F2}|{p.position?.y:F2}|{p.position?.z:F2}|{p.rotation?.x:F1}|{p.rotation?.y:F1}|{p.rotation?.z:F1}");

    byte[] CoopOrphanBytes()
    {
        var l = CoopOrphanIdx().Select(i => _world.prefabs[i]).OrderBy(CoopOrphanKey, System.StringComparer.Ordinal).ToList();
        if (l.Count == 0) return System.Array.Empty<byte>();
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, l);
        return ms.ToArray();
    }

    void CoopApplyOrphans(byte[] b)
    {
        List<PrefabData> recv;
        if (b.Length == 0) recv = new List<PrefabData>();
        else using (var ms = new MemoryStream(b)) recv = ProtoBuf.Serializer.Deserialize<List<PrefabData>>(ms) ?? new List<PrefabData>();
        var want = new Dictionary<string, int>();
        foreach (var p in recv) { var k = CoopOrphanKey(p); want[k] = want.GetValueOrDefault(k) + 1; }
        int dropped = 0, added = 0;
        foreach (int i in CoopOrphanIdx())
        {
            var k = CoopOrphanKey(_world.prefabs[i]);
            if (want.TryGetValue(k, out int n) && n > 0) want[k] = n - 1;
            else { deletedMapIndices.Add(i); dropped++; }
        }
        foreach (var p in recv)
        {
            var k = CoopOrphanKey(p);
            if (want.TryGetValue(k, out int n) && n > 0) { want[k] = n - 1; _world.prefabs.Add(p); added++; }
        }
        if (dropped + added > 0) GD.Print($"[coop] model-less map prefabs: +{added} -{dropped}");
    }


}
