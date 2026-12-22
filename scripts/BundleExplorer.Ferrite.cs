using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using RustBuild.Core;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Color = Godot.Color;

namespace RustBuild;

// Bundle Explorer on a Ferrite client (data\content\*.fpack instead of Bundles\*.bundle). Same window, same flow:
//   pack (client.fpack / server.fpack) ▸ Assets (by path): folders of source paths ▸ a path (one asset, or a
//     source file holding several: an .fbx = Model + Mesh + RenderMesh entries)
//   pack ▸ Assets by kind: Prefab (17,588) ▸ every entry of that kind
// Search, the type list (cooked kinds) and CUI images work across the packs. Preview: GPU textures and PNG
// textures as pictures, render meshes / meshes as counts, sounds play, text as text, prefabs as a tree of their
// GameObjects and components, data assets (.asset / .mat …) as their fields, render materials as their shader
// parameters. Extract… writes PNG / OBJ / OGG / WAV / text / JSON; Extract Raw… writes the cooked blobs as stored.
public partial class Main
{
    // One pack's entries sorted by source path (case ignored), tombstones left out.
    sealed class BxFPack { public ContentPack Pack; public string Name; public long Size; public int[] Order; public string[] Paths; public Dictionary<CookedKind, int> Kinds = new(); }
    List<BxFPack> _bxFPacks;
    const int BxFKindBase = 1000;   // type list ids for cooked kinds: 1000 + CookedKind

    bool BxFerrite => FerriteReady && ClientLayout.IsFerrite(ClientRoot);

    // Worker thread: index the packs' paths (the store is open since boot; its packs are memory-mapped and read-only).
    List<BxFPack> BxFerriteScan()
    {
        var list = new List<BxFPack>();
        var store = _ferrite;
        if (store == null) return list;
        foreach (var p in store.Packs)
        {
            var f = new BxFPack { Pack = p, Name = System.IO.Path.GetFileName(p.Path) };
            try { f.Size = new System.IO.FileInfo(p.Path).Length; } catch { }
            var entries = p.Entries;
            var byStr = new Dictionary<int, string>();
            var paths = new string[entries.Length];
            var live = new List<int>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].IsTombstone) continue;
                int si = entries[i].Path;
                if (!byStr.TryGetValue(si, out var s)) byStr[si] = s = store.PathOf(p, i);
                paths[i] = s;
                live.Add(i);
                f.Kinds[entries[i].Kind] = f.Kinds.GetValueOrDefault(entries[i].Kind) + 1;
            }
            var kinds = new CookedKind[entries.Length];
            for (int i = 0; i < entries.Length; i++) kinds[i] = entries[i].Kind;
            live.Sort((a, b) =>
            {
                int c = string.Compare(paths[a], paths[b], System.StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                c = kinds[a].CompareTo(kinds[b]);
                return c != 0 ? c : a.CompareTo(b);
            });
            f.Order = live.ToArray();
            f.Paths = paths;
            list.Add(f);
        }
        return list;
    }

    string BxFPathOf(BxFPack f, int entry) => f.Paths[entry] ?? "";
    CookedKind BxFKindOf(BxFPack f, int entry) => f.Pack.Entries[entry].Kind;
    AssetId BxFIdOf(BxFPack f, int entry) => f.Pack.Entries[entry].Id;
    long BxFSizeOf(BxFPack f, int entry) => f.Pack.Entries[entry].BlobLength;

    string BxFLabel(BxFPack f, int entry)
    {
        var p = BxFPathOf(f, entry);
        return string.IsNullOrEmpty(p) ? $"({BxFKindOf(f, entry)} {BxFIdOf(f, entry)})" : p;
    }

    // A row for one entry of a path that holds several: its kind, and the sub-asset id when there is one.
    string BxFSubLabel(BxFPack f, int entry)
    {
        var id = BxFIdOf(f, entry);
        string fid = id.ObjectId != 0 ? $" #{id.ObjectId}" : "";
        return $"{BxFKindOf(f, entry)}{fid}";
    }

    // ------------------------------------------------------------------ tree
    void BxFillFerrite(TreeItem root, string q)
    {
        BxBuildFerriteTypes();
        if (_bxCui?.ButtonPressed == true)
        {
            var hits = new List<BxAsset>();
            foreach (var f in _bxFPacks)
                foreach (int e in f.Order)
                {
                    var k = BxFKindOf(f, e);
                    if (k is not CookedKind.GpuTexture and not CookedKind.Texture) continue;
                    var p = BxFPathOf(f, e);
                    if (!BxCuiImagePath(p) || (q.Length > 0 && p.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) < 0)) continue;
                    hits.Add(new BxAsset { Path = p, F = f, Entry = e, Size = BxFSizeOf(f, e) });
                }
            BxFillList(root, q.Length == 0 ? "CUI images (image textures)" : $"CUI images for \"{q}\"", hits, "(no image texture paths found)");
            return;
        }
        int type = BxSelectedType();
        if (type != int.MaxValue && type >= BxFKindBase)
        {
            var kind = (CookedKind)(type - BxFKindBase);
            var hits = new List<BxAsset>();
            foreach (var f in _bxFPacks)
                foreach (int e in f.Order)
                {
                    if (BxFKindOf(f, e) != kind) continue;
                    var p = BxFPathOf(f, e);
                    if (q.Length > 0 && p.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                    hits.Add(new BxAsset { Path = p, F = f, Entry = e, Size = BxFSizeOf(f, e) });
                }
            BxFillList(root, q.Length == 0 ? $"{kind} assets" : $"{kind} assets for \"{q}\"", hits, $"(no {kind} assets found)");
            return;
        }
        if (q.Length > 0)
        {
            var hr = BxAdd(root, new BxItem { Kind = 3 }, $"Search results for \"{q}\"", "");
            hr.SetSelectable(0, false); hr.SetSelectable(1, false); hr.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
            int rows = 0; bool more = false;
            foreach (var f in _bxFPacks)
            {
                var order = f.Order;
                for (int i = 0; i < order.Length;)
                {
                    var p = BxFPathOf(f, order[i]);
                    int j = i + 1;
                    while (j < order.Length && string.Equals(BxFPathOf(f, order[j]), p, System.StringComparison.OrdinalIgnoreCase)) j++;
                    if (p.IndexOf(q, System.StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (rows >= 3000) { more = true; break; }
                        BxFAddPathRow(hr, f, order, i, j, _bxFPacks.Count > 1 ? $"{p}   [{f.Name}]" : p);
                        rows++;
                    }
                    i = j;
                }
                if (more) break;
            }
            hr.SetText(1, $"{rows}{(more ? "+" : "")}");
            if (rows == 0) { var e = _bxTree.CreateItem(hr); e.SetText(0, "(nothing found)"); }
            return;
        }
        foreach (var f in _bxFPacks)
        {
            var it = BxAdd(root, new BxItem { Kind = 20, F = f, Size = f.Size }, f.Name, BxSize(f.Size), true);
            it.SetTooltipText(0, f.Pack.Path);
        }
    }

    // A path's rows order[i..j): one entry → an entry row; several → an expandable row of them.
    void BxFAddPathRow(TreeItem parent, BxFPack f, int[] order, int i, int j, string text)
    {
        if (string.IsNullOrEmpty(text)) text = "(no source path: engine tables, LOD chains)";
        if (j - i == 1)
        {
            int e = order[i];
            BxAdd(parent, new BxItem { Kind = 23, F = f, Entry = e, Path = BxFPathOf(f, e), Size = BxFSizeOf(f, e) }, text, BxFKindOf(f, e).ToString());
            return;
        }
        long bytes = 0;
        for (int k = i; k < j; k++) bytes += BxFSizeOf(f, order[k]);
        var it = BxAdd(parent, new BxItem { Kind = 24, F = f, Path = BxFPathOf(f, order[i]), Offset = i, ClassId = j, Size = bytes }, text, $"{j - i} assets", true);
        it.SetTooltipText(0, string.Join(", ", Enumerable.Range(i, j - i).Select(k => BxFKindOf(f, order[k])).GroupBy(x => x).Select(g => g.Count() > 1 ? $"{g.Count()} × {g.Key}" : g.Key.ToString())));
    }

    static int BxFLowerBound(BxFPack f, string pre)
    {
        int a = 0, b = f.Order.Length;
        while (a < b) { int mid = (a + b) / 2; if (string.Compare(f.Paths[f.Order[mid]], pre, System.StringComparison.OrdinalIgnoreCase) < 0) a = mid + 1; else b = mid; }
        return a;
    }

    void BxExpandFerrite(TreeItem it, BxItem m)
    {
        var f = m.F;
        switch (m.Kind)
        {
            case 20:
            {
                BxAdd(it, new BxItem { Kind = 21, F = f, Folder = "" }, "Assets (by path)", $"{f.Order.Length:N0}", true);
                var ti = BxAdd(it, new BxItem { Kind = 21, F = f, Folder = null }, "Assets by kind", $"{f.Kinds.Count}");
                ti.SetSelectable(0, false);
                foreach (var kv in f.Kinds.OrderByDescending(x => x.Value))
                    BxAdd(ti, new BxItem { Kind = 22, F = f, FKind = kv.Key }, $"{kv.Key} ({kv.Value:N0})", "", true);
                break;
            }
            case 21:
            {
                if (m.Folder == null) break;
                string pre = m.Folder;
                var dirs = new SortedDictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
                var files = new List<(int i, int j)>();
                var order = f.Order;
                int lo = BxFLowerBound(f, pre);
                for (int i = lo; i < order.Length;)
                {
                    var p = BxFPathOf(f, order[i]);
                    if (!p.StartsWith(pre, System.StringComparison.OrdinalIgnoreCase)) break;
                    int j = i + 1;
                    while (j < order.Length && string.Equals(BxFPathOf(f, order[j]), p, System.StringComparison.OrdinalIgnoreCase)) j++;
                    var rest = p.Substring(pre.Length);
                    int sl = rest.IndexOf('/');
                    if (sl >= 0) { var d = rest.Substring(0, sl); dirs[d] = dirs.GetValueOrDefault(d) + (j - i); }
                    else files.Add((i, j));
                    i = j;
                }
                foreach (var (d, n) in dirs)
                {
                    var di = BxAdd(it, new BxItem { Kind = 21, F = f, Folder = pre + d + "/" }, d + "/", $"{n:N0}", true);
                    di.SetCustomColor(0, new Color(1f, 0.85f, 0.45f));
                }
                foreach (var (i, j) in files.Take(5000))
                {
                    var p = BxFPathOf(f, order[i]);
                    BxFAddPathRow(it, f, order, i, j, p.Length > pre.Length ? p.Substring(pre.Length) : p);
                }
                if (files.Count > 5000) { var e = _bxTree.CreateItem(it); e.SetText(0, $"… {files.Count - 5000:N0} more (use Search)"); }
                break;
            }
            case 22: BxFListKind(it, f, m.FKind, 0); break;
            case 24:
                for (int k = m.Offset; k < m.ClassId; k++)
                {
                    int e = f.Order[k];
                    BxAdd(it, new BxItem { Kind = 23, F = f, Entry = e, Path = BxFPathOf(f, e), Size = BxFSizeOf(f, e) }, BxFSubLabel(f, e), BxSize(BxFSizeOf(f, e)));
                }
                break;
        }
    }

    void BxFListKind(TreeItem it, BxFPack f, CookedKind kind, int offset)
    {
        int seen = 0, added = 0;
        foreach (int e in f.Order)
        {
            if (BxFKindOf(f, e) != kind) continue;
            if (seen++ < offset) continue;
            if (added == BxPage) { BxAdd(it, new BxItem { Kind = 25, F = f, FKind = kind, Offset = offset + BxPage }, $"Show the next {BxPage:N0}…"); return; }
            var id = BxFIdOf(f, e);
            BxAdd(it, new BxItem { Kind = 23, F = f, Entry = e, Path = BxFPathOf(f, e), Size = BxFSizeOf(f, e) },
                BxFLabel(f, e) + (id.ObjectId != 0 && kind is CookedKind.Mesh or CookedKind.RenderMesh or CookedKind.Clip or CookedKind.ConvexMesh ? $"  #{id.ObjectId}" : ""), BxSize(BxFSizeOf(f, e)));
            added++;
        }
    }

    void BxBuildFerriteTypes()
    {
        if (_bxAssetsBuilt || _bxFPacks == null) return;
        _bxAssetsBuilt = true;
        var tot = new Dictionary<CookedKind, int>();
        foreach (var f in _bxFPacks) foreach (var kv in f.Kinds) tot[kv.Key] = tot.GetValueOrDefault(kv.Key) + kv.Value;
        if (_bxType != null)
            foreach (var kv in tot.OrderBy(x => x.Key.ToString(), System.StringComparer.Ordinal))
                _bxType.AddItem($"{kv.Key} ({kv.Value:N0})", BxFKindBase + (int)kv.Key);
        if (_bxCui != null) _bxCui.TooltipText = "Show every image texture (PNG, TGA, JPG, PSD …) path in the packs";
        if (_bxSearch != null) _bxSearch.PlaceholderText = "Search asset paths in every pack (e.g. sedan, c4, rock_formation)…";
    }

    static bool BxCuiImagePath(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is ".png" or ".tga" or ".jpg" or ".jpeg" or ".psd" or ".bmp" or ".tif" or ".tiff" or ".exr" or ".gif" or ".dds" or ".webp";

    static string BxFPathText(BxItem m) => m.Kind switch
    {
        20 => m.F?.Pack.Path,
        21 => m.F == null || m.Folder == null ? null : string.IsNullOrEmpty(m.Folder) ? m.F.Name : m.Folder,
        22 => m.F == null ? null : m.F.Name + " :: " + m.FKind,
        23 or 24 => m.Path,
        _ => null,
    };

    void BxSelectFerrite(BxItem m)
    {
        var f = m.F;
        switch (m.Kind)
        {
            case 20:
                _bxInfo.Text = $"{f.Name}\n{BxSize(f.Size)} pack, {f.Order.Length:N0} assets ({f.Pack.Realm}). Most asset data lives in the bucket files under data\\content\\store. Expand it to browse.";
                break;
            case 21: _bxInfo.Text = $"Folder {(string.IsNullOrEmpty(m.Folder) ? "(all assets)" : m.Folder)} in {f.Name}. Extract… saves every asset in it."; break;
            case 22: _bxInfo.Text = $"Every {m.FKind} in {f.Name}: {f.Kinds.GetValueOrDefault(m.FKind):N0} assets. Extract… saves them all."; break;
            case 24:
                _bxInfo.Text = $"{m.Path}\n{m.ClassId - m.Offset} assets from one source file in {f.Name}, {BxSize(m.Size)}. Expand it to see each one.";
                try { BxPreviewFerriteGroup(m); } catch (System.Exception ex) { GD.PrintErr($"[bx] preview {m.Path}: {ex.Message}"); }   // BundleExplorer.Preview.cs
                break;
            case 23: BxShowFerrite(m); break;
        }
    }

    // ------------------------------------------------------------------ preview
    unsafe void BxShowFerrite(BxItem m)
    {
        var f = m.F; int e = m.Entry;
        var kind = BxFKindOf(f, e);
        var id = BxFIdOf(f, e);
        var sb = new StringBuilder($"{kind}, {BxSize(BxFSizeOf(f, e))}, id {id}, in {f.Name}");
        byte[] blob;
        try { blob = _ferrite.ReadBlob(f.Pack, e); }
        catch (System.Exception ex) { _bxInfo.Text = sb + "\nCannot read this asset: " + ex.Message; return; }
        if (blob == null) { _bxInfo.Text = sb + "\n(no data: the bucket file holding it is missing)"; return; }
        using var pin = _ferrite.Pin(blob);
        try
        {
            switch (kind)
            {
                case CookedKind.GpuTexture:
                {
                    if (!CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture t)) break;
                    sb.Append($"\n{t.Width} × {t.Height}, {t.Format}, {t.MipCount} mips{(t.Srgb ? ", sRGB" : "")}{(t.IsCube ? ", cube" : "")}{(t.IsArray ? $", {t.LayerCount} layers" : "")}");
                    var hd = t.Header;
                    sb.Append($", swizzle {hd.SwizzleR}{hd.SwizzleG}{hd.SwizzleB}{hd.SwizzleA}");
                    var img = BxFerriteImage(pin, kind, 1024);
                    if (img != null) _bxPrev.Texture = ImageTexture.CreateFromImage(img);
                    _bxText.Text = "(GPU texture)";
                    break;
                }
                case CookedKind.Texture:
                {
                    if (!CookedTexture.TryOpen(pin.Pointer, pin.Length, out CookedTexture t)) break;
                    sb.Append($"\n{t.Width} × {t.Height}, RGBA8{(t.Linear ? ", linear" : "")}");
                    var img = BxFerriteImage(pin, kind, 1024);
                    if (img != null) _bxPrev.Texture = ImageTexture.CreateFromImage(img);
                    _bxText.Text = "(texture: map data such as splat, biome, height or alpha)";
                    break;
                }
                case CookedKind.RenderMesh:
                case CookedKind.Mesh:
                {
                    bool shared = kind == CookedKind.RenderMesh && CookedRenderMesh.TryOpen(pin.Pointer, pin.Length, out CookedRenderMesh rm) && rm.SharesVertices;
                    if (shared) sb.Append($"\nGenerated LOD {rm.Header.LodLevel} over the vertices of {BxFRefPath(rm.Header.Mesh)}");
                    var raw = BxFDecodeMesh(pin, kind);
                    if (raw == null) { sb.Append("\n(not a mesh this editor can read)"); break; }
                    int tris = raw.Subs.Sum(s => s.Length / 3);
                    sb.Append($"\n{raw.Pos.Length:N0} vertices, {tris:N0} triangles, {raw.Subs.Count} part{(raw.Subs.Count == 1 ? "" : "s")}");
                    sb.Append(raw.Nrm != null ? ", normals" : "").Append(raw.Uv != null ? ", UVs" : "");
                    if (kind == CookedKind.Mesh && raw.Uv == null) sb.Append("\n(server / physics profile: the client draws the RenderMesh of the same model)");
                    if (raw.Pos.Length > 0)
                    {
                        var aabb = new Aabb(raw.Pos[0], Vector3.Zero);
                        foreach (var v in raw.Pos) aabb = aabb.Expand(v);
                        sb.Append($"\nSize {aabb.Size.X:0.##} × {aabb.Size.Y:0.##} × {aabb.Size.Z:0.##} m");
                    }
                    var am = BuildFerriteArrayMesh(raw);
                    var shot = BxMeshThumb(am);
                    if (shot != null) _bxPrev.Texture = shot;
                    _bxText.Text = "Extract… saves it as OBJ.";
                    break;
                }
                case CookedKind.AudioClip:
                {
                    if (!CookedAudioClip.TryOpen(pin.Pointer, pin.Length, out CookedAudioClip ac)) break;
                    var h = ac.Header;
                    double len = h.Frequency > 0 ? (double)h.Frames / h.Frequency : 0;
                    sb.Append($"\n{len:F1} s, {h.Channels} channel{(h.Channels == 1 ? "" : "s")}, {h.Frequency} Hz, {h.Encoding}");
                    _bxPlay.Visible = true;
                    break;
                }
                case CookedKind.Text:
                {
                    if (!CookedText.TryOpen(pin.Pointer, pin.Length, out CookedText tx)) break;
                    _bxText.Text = BxTextOf(tx.Data.ToArray(), 20000);
                    break;
                }
                case CookedKind.RenderMaterial:
                {
                    if (!CookedRenderMaterial.TryOpen(pin.Pointer, pin.Length, out CookedRenderMaterial rmat)) { sb.Append("\n(render material of another version)"); break; }
                    sb.Append($"\nShader family {rmat.Family}, {rmat.Textures.Length} textures, {rmat.Constants.Length} constants");
                    _bxText.Text = BxJson(BxFerriteMaterial(rmat), 0, 60000);
                    break;
                }
                case CookedKind.ConvexMesh:
                case CookedKind.TriangleMeshBvh33:
                case CookedKind.TriangleMeshBvh34:
                {
                    if (!CookedCollisionMesh.TryOpen(pin.Pointer, pin.Length, kind, out CookedCollisionMesh cm)) break;
                    var h = cm.Header;
                    sb.Append($"\nCollision {h.Shape}, {h.VertexCount:N0} vertices, {h.TriangleCount:N0} triangles, PhysX {h.PhysXVersion >> 24}.{(h.PhysXVersion >> 16) & 0xff}.{(h.PhysXVersion >> 8) & 0xff} cooked data {BxSize(cm.Data.Length)}");
                    sb.Append($"\nSize {h.BoundsExtents.X * 2:0.##} × {h.BoundsExtents.Y * 2:0.##} × {h.BoundsExtents.Z * 2:0.##} m, from mesh {BxFRefPath(h.Mesh)}");
                    var raw = BxFCollisionSource(in h);
                    if (raw != null) { var shot = BxMeshThumb(BuildFerriteArrayMesh(raw)); if (shot != null) _bxPrev.Texture = shot; }
                    _bxText.Text = "PhysX cooked collision. Extract… saves the source mesh it was cooked from as OBJ, with the header as JSON (raw keeps the PhysX bytes).";
                    break;
                }
                case CookedKind.Clip:
                {
                    if (!CookedClip.TryOpen(pin.Pointer, pin.Length, out CookedClip clip)) break;
                    sb.Append($"\nAnimation '{Encoding.UTF8.GetString(clip.Name)}', {clip.Length:0.###} s at {clip.FrameRate:0.##} fps, {clip.Curves.Length} curves, {clip.Events.Length} events{(clip.LoopTime ? ", loops" : "")}{(clip.Legacy ? ", legacy" : "")}");
                    _bxText.Text = BxJson(BxFerriteClip(clip, 200), 0, 60000);
                    break;
                }
                case CookedKind.VideoClip:
                {
                    if (!BxFVideo(pin, out var data, out string name, out string orig)) break;
                    sb.Append($"\nVideo '{name}', {BxSize(data.Length)} ({BxVideoExt(data, orig).TrimStart('.')}){(orig.Length > 0 ? ", source " + orig : "")}");
                    _bxText.Text = "Play Video shows it here. Extract… saves the video file as it was cooked.";
                    _bxPlay.Text = "Play Video"; _bxPlay.Visible = true;
                    break;
                }
                case CookedKind.TerrainData:
                {
                    if (!CookedTerrainData.TryOpen(pin.Pointer, pin.Length, out CookedTerrainData td)) break;
                    var h = td.Header;
                    sb.Append($"\nTerrain '{Encoding.UTF8.GetString(td.Name)}', {h.SizeX:0.#} × {h.SizeZ:0.#} m, height {h.SizeY:0.#} m, heightmap {h.HeightmapResolution}², splat {h.AlphamapResolution}² × {h.AlphamapLayers}, {td.Trees.Length:N0} trees");
                    var img = BxFTerrainHeights(td, 1024);
                    if (img != null) _bxPrev.Texture = ImageTexture.CreateFromImage(img);
                    _bxText.Text = BxJson(BxFerriteTerrain(td, 50), 0, 60000);
                    break;
                }
                case CookedKind.StringPool:
                {
                    string txt = BxStringPoolText(pin, out int n);   // BundleExplorer.Preview.cs
                    if (txt == null) goto default;
                    sb.Append($"\nString pool: {n:N0} strings (the names every prefab and asset path is known by)");
                    BxTextMono(); _bxText.Text = txt;
                    break;
                }
                case CookedKind.ScriptIndex:
                {
                    string txt = BxScriptIndexText(pin, out int n);
                    if (txt == null) goto default;
                    sb.Append($"\nScript index: {n:N0} scripts");
                    BxTextMono(); _bxText.Text = txt;
                    break;
                }
                default:
                {
                    if (!CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) { _bxText.Text = BxTextOf(blob, 4096); break; }
                    if (kind is CookedKind.Prefab or CookedKind.Model)
                        try { BxPreviewFerriteNode(m.Path, pin); } catch (System.Exception ex) { GD.PrintErr($"[bx] preview {m.Path}: {ex.Message}"); }
                    sb.Append($"\n{ca.ObjectCount:N0} objects");
                    _bxText.Text = BxJson(BxFerriteAssetTree(ca, kind == CookedKind.Prefab || kind == CookedKind.Scene ? 2 : 1, kind == CookedKind.Scene ? 4 : 40), 0, 60000);
                    break;
                }
            }
        }
        catch (System.Exception ex) { sb.Append("\nCannot decode this asset: " + ex.Message); }
        _bxInfo.Text = sb.ToString();
    }

    // Texture entry -> an upright RGBA8 picture no larger than max (largest side).
    unsafe Image BxFerriteImage(PinnedBlob pin, CookedKind kind, int max)
    {
        Image img = null;
        if (kind == CookedKind.GpuTexture)
        {
            bool bc5 = CookedGpuTexture.TryOpen(pin.Pointer, pin.Length, out CookedGpuTexture gh) && gh.Format == GpuPixelFormat.Bc5;
            var raw = ConvertFerriteTexture(pin, bc5 ? FTexData : FTexColor, max);   // colour path applies the channel swizzles (BC4 masks); BC5 normals stay RG
            if (raw == null) return null;
            img = Image.CreateFromData(raw.W, raw.H, raw.Mips, raw.Fmt, raw.Data);
        }
        else if (CookedTexture.TryOpen(pin.Pointer, pin.Length, out CookedTexture t) && t.Width > 0 && t.Height > 0)
        {
            var px = new byte[t.Width * t.Height * 4];
            t.DecodePixels(px);
            img = Image.CreateFromData(t.Width, t.Height, false, Image.Format.Rgba8, px);
            if (Mathf.Max(t.Width, t.Height) > max)
            {
                float s = (float)max / Mathf.Max(t.Width, t.Height);
                img.Resize(Mathf.Max(1, (int)(t.Width * s)), Mathf.Max(1, (int)(t.Height * s)));
            }
        }
        if (img == null) return null;
        if (img.IsCompressed()) img.Decompress();
        img.ClearMipmaps();
        if (img.GetFormat() == Image.Format.Rg8) { var rg = img; img = BxRgToNormalPicture(rg); }
        if (img.GetFormat() != Image.Format.Rgba8 && img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgba8);
        img.FlipY();   // cooked rows run bottom-up (Unity order, like BxUprightImage on the bundle path)
        return img;
    }

    // RG normal map -> a viewable RGB picture (blue rebuilt from x, y).
    static Image BxRgToNormalPicture(Image rg)
    {
        int w = rg.GetWidth(), h = rg.GetHeight();
        var src = rg.GetData();
        var dst = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            float x = src[i * 2] / 127.5f - 1f, y = src[i * 2 + 1] / 127.5f - 1f;
            float z = Mathf.Sqrt(Mathf.Max(0f, 1f - x * x - y * y));
            dst[i * 3] = src[i * 2]; dst[i * 3 + 1] = src[i * 2 + 1]; dst[i * 3 + 2] = (byte)Mathf.Clamp((z * 0.5f + 0.5f) * 255f, 0, 255);
        }
        return Image.CreateFromData(w, h, false, Image.Format.Rgb8, dst);
    }

    // A small orthographic wireframe-ish silhouette of a mesh (front view, x/y), drawn on the CPU.
    static ImageTexture BxMeshThumb(ArrayMesh am)
    {
        if (am == null || am.GetSurfaceCount() == 0) return null;
        const int S = 320;
        var aabb = am.GetAabb();
        float span = Mathf.Max(aabb.Size.X, Mathf.Max(aabb.Size.Y, aabb.Size.Z));
        if (span <= 0) return null;
        var buf = new float[S * S];
        for (int i = 0; i < buf.Length; i++) buf[i] = float.NegativeInfinity;
        var shade = new byte[S * S];
        var light = new Vector3(-0.4f, 0.7f, 0.6f).Normalized();
        // 3/4 view: yaw 35°, pitch 25°
        var basis = new Basis(Vector3.Up, Mathf.DegToRad(35f)) * new Basis(Vector3.Right, Mathf.DegToRad(-25f));
        basis = basis.Inverse();
        var c = aabb.GetCenter();
        float sc = (S - 16) / (span * 1.25f);
        for (int s = 0; s < am.GetSurfaceCount(); s++)
        {
            var a = am.SurfaceGetArrays(s);
            var v = a[(int)Godot.Mesh.ArrayType.Vertex].AsVector3Array();
            var idx = a[(int)Godot.Mesh.ArrayType.Index].VariantType == Variant.Type.Nil ? null : a[(int)Godot.Mesh.ArrayType.Index].AsInt32Array();
            int cnt = idx?.Length ?? v.Length;
            for (int i = 0; i + 2 < cnt; i += 3)
            {
                var p0 = basis * (v[idx?[i] ?? i] - c); var p1 = basis * (v[idx?[i + 1] ?? i + 1] - c); var p2 = basis * (v[idx?[i + 2] ?? i + 2] - c);
                var nrm = (p1 - p0).Cross(p2 - p0);
                if (nrm.LengthSquared() < 1e-20f) continue;
                nrm = nrm.Normalized();
                byte lum = (byte)(60 + 180 * Mathf.Clamp(Mathf.Abs(nrm.Dot(light)), 0f, 1f));
                Vector2 s0 = new(S / 2 + p0.X * sc, S / 2 - p0.Y * sc), s1 = new(S / 2 + p1.X * sc, S / 2 - p1.Y * sc), s2 = new(S / 2 + p2.X * sc, S / 2 - p2.Y * sc);
                int x0 = Mathf.Max(0, (int)Mathf.Min(s0.X, Mathf.Min(s1.X, s2.X))), x1 = Mathf.Min(S - 1, (int)Mathf.Max(s0.X, Mathf.Max(s1.X, s2.X)) + 1);
                int y0 = Mathf.Max(0, (int)Mathf.Min(s0.Y, Mathf.Min(s1.Y, s2.Y))), y1 = Mathf.Min(S - 1, (int)Mathf.Max(s0.Y, Mathf.Max(s1.Y, s2.Y)) + 1);
                float area = (s1.X - s0.X) * (s2.Y - s0.Y) - (s2.X - s0.X) * (s1.Y - s0.Y);
                if (Mathf.Abs(area) < 1e-6f) continue;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float w0 = ((s1.X - px) * (s2.Y - py) - (s2.X - px) * (s1.Y - py)) / area;
                        float w1 = ((s2.X - px) * (s0.Y - py) - (s0.X - px) * (s2.Y - py)) / area;
                        float w2 = 1f - w0 - w1;
                        if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                        float z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z;
                        int o = y * S + x;
                        if (z > buf[o]) { buf[o] = z; shade[o] = lum; }
                    }
            }
        }
        var px2 = new byte[S * S * 3];
        for (int i = 0; i < S * S; i++)
        {
            byte l = shade[i];
            if (float.IsNegativeInfinity(buf[i])) { px2[i * 3] = 18; px2[i * 3 + 1] = 20; px2[i * 3 + 2] = 26; continue; }
            px2[i * 3] = (byte)(l * 0.85f); px2[i * 3 + 1] = (byte)(l * 0.9f); px2[i * 3 + 2] = l;
        }
        return ImageTexture.CreateFromImage(Image.CreateFromData(S, S, false, Image.Format.Rgb8, px2));
    }

    // ------------------------------------------------------------------ cooked fields → JSON-able objects
    // A cooked asset (prefab, scene, data asset) as a tree: root GameObjects with their components and children,
    // or for a non-GameObject asset its objects' fields. fieldDepth 0: component types only.
    object BxFerriteAssetTree(CookedAsset ca, int fieldDepth, int maxDepth)
    {
        var si = _ferriteSi != null ? FerriteSiView() : default;
        bool siOk = _ferriteSi != null && si.IsValid;
        var roots = new List<object>();
        bool anyGo = false;
        foreach (int r in ca.Roots)
            if ((ca.Object(r).Flags & CookedObjectFlags.GameObject) != 0) { anyGo = true; roots.Add(BxFGo(ca, r, 0, fieldDepth, maxDepth, si, siOk)); }
        if (anyGo) return roots.Count == 1 ? roots[0] : roots;
        var objs = new List<object>();
        for (int o = 0; o < ca.ObjectCount && o < 200; o++)
        {
            var d = new System.Collections.Specialized.OrderedDictionary { ["type"] = BxFTypeName(ca, o, si, siOk) };
            if (fieldDepth > 0) d["fields"] = BxFBlock(ca, ca.FieldsOf(o), 0);
            objs.Add(d);
        }
        return objs.Count == 1 ? objs[0] : objs;
    }

    string BxFTypeName(CookedAsset ca, int o, ScriptIndexView si, bool siOk)
    {
        var cls = FerriteClassAt(ca, o, si, siOk);
        if (!string.IsNullOrEmpty(cls)) return cls;
        var tn = ca.TypeNameOf(o);
        if (!tn.IsEmpty) return Encoding.UTF8.GetString(tn);
        int id = ca.Object(o).ClassId;
        return System.Enum.IsDefined(typeof(AssetStudio.ClassIDType), id) ? ((AssetStudio.ClassIDType)id).ToString() : $"class {id}";
    }

    object BxFGo(CookedAsset ca, int go, int depth, int fieldDepth, int maxDepth, ScriptIndexView si, bool siOk)
    {
        var gf = ca.FieldsOf(go);
        var d = new System.Collections.Specialized.OrderedDictionary
        {
            ["name"] = gf.TryGet("m_Name"u8, out var nv) ? BxFValue(ca, nv, 0) : "",
            ["active"] = gf.TryGet("m_IsActive"u8, out var av) ? BxFValue(ca, av, 0) : null,
        };
        var comps = new List<object>();
        foreach (int c in ca.ComponentsOf(go))
        {
            var cd = new System.Collections.Specialized.OrderedDictionary { ["type"] = BxFTypeName(ca, c, si, siOk) };
            if (fieldDepth > 1 || (fieldDepth == 1 && ca.Object(c).ClassId != 4)) cd["fields"] = BxFBlock(ca, ca.FieldsOf(c), 0);
            comps.Add(cd);
        }
        d["components"] = comps;
        if (depth < maxDepth)
        {
            var kids = new List<object>();
            foreach (int k in ca.ChildrenOf(go)) kids.Add(BxFGo(ca, k, depth + 1, fieldDepth, maxDepth, si, siOk));
            if (kids.Count > 0) d["children"] = kids;
        }
        else if (ca.ChildrenOf(go).Length > 0) d["children"] = $"({ca.ChildrenOf(go).Length} more)";
        return d;
    }

    object BxFBlock(CookedAsset ca, CookedBlock b, int depth)
    {
        var d = new System.Collections.Specialized.OrderedDictionary();
        for (int i = 0; i < b.Count; i++) d[Encoding.UTF8.GetString(b.KeyAt(i))] = BxFValue(ca, b[i], depth + 1);
        return d;
    }

    object BxFValue(CookedAsset ca, CookedValueRef v, int depth)
    {
        if (depth > 12) return "…";
        switch (v.Kind)
        {
            case CookedValueKind.Map:
            {
                if (!v.TryGetBlock(out var mb)) return null;
                if (mb.Count == 0 && v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color) return BxFVec(v);
                return BxFBlock(ca, mb, depth);
            }
            case CookedValueKind.List:
            {
                if (!v.TryGetBlock(out var lb)) return null;
                var l = new List<object>(lb.Count);
                for (int i = 0; i < lb.Count && i < 4096; i++) l.Add(BxFValue(ca, lb[i], depth + 1));
                return l;
            }
            case CookedValueKind.Ref:
            case CookedValueKind.LocalRef:
            {
                if (!v.TryGetReference(out long fileId, out var guid, out _)) return null;
                if (v.Kind == CookedValueKind.LocalRef || guid.IsEmpty) return fileId == 0 ? null : $"#{fileId}";
                string p = FerritePathByGuid(guid);
                return p != null ? $"{p}{(fileId != 0 ? $" #{fileId}" : "")}" : $"{guid}:{fileId}";
            }
            case CookedValueKind.String:
            {
                var t = v.Text;
                return t.IsEmpty ? "" : Encoding.UTF8.GetString(t);
            }
            default:
                if (FerriteVec(v, 4, out float x, out float y, out float z, out float w) && v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color)
                    return BxFVec(v);
                if (CookedNumbers.IsNumber(v.Form)) return (double)CookedNumbers.Single(in v.Record);
                return null;
        }
    }

    static object BxFVec(CookedValueRef v)
    {
        int dim = v.Form switch { CookedValueForm.Vector2 => 2, CookedValueForm.Vector3 => 3, _ => 4 };
        if (!FerriteVec(v, dim, out float x, out float y, out float z, out float w)) return null;
        var ci = CultureInfo.InvariantCulture;
        return dim switch
        {
            2 => string.Format(ci, "{0:0.####}, {1:0.####}", x, y),
            3 => string.Format(ci, "{0:0.####}, {1:0.####}, {2:0.####}", x, y, z),
            _ => string.Format(ci, "{0:0.####}, {1:0.####}, {2:0.####}, {3:0.####}", x, y, z, w),
        };
    }

    // An asset id -> its source path (exact sub-asset entry first, then the guid's main asset).
    string BxFRefPath(AssetId id)
    {
        if (_ferrite.TryFindById(id, out var p, out int e) || _ferrite.TryFindById(new AssetId(id.Guid, 0L), out p, out e))
        {
            var s = _ferrite.PathOf(p, e);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return FerritePathByGuid(id.Guid);
    }

    object BxFerriteMaterial(CookedRenderMaterial m)
    {
        var d = new System.Collections.Specialized.OrderedDictionary
        {
            ["name"] = Encoding.UTF8.GetString(m.Name),
            ["family"] = m.Family.ToString(),
            ["flags"] = m.Flags.ToString(),
        };
        var tex = new System.Collections.Specialized.OrderedDictionary();
        foreach (var t in m.Textures)
        {
            string n = Encoding.UTF8.GetString(m.String(t.Name));
            var id = t.Texture.Guid.IsEmpty ? t.Reference : t.Texture;
            string p = id.Guid.IsEmpty ? null : BxFRefPath(id);
            tex[n] = $"{p ?? id.ToString()}  ({t.Source}, scale/offset {t.ScaleOffset.X:0.###}, {t.ScaleOffset.Y:0.###}, {t.ScaleOffset.Z:0.###}, {t.ScaleOffset.W:0.###})";
        }
        d["textures"] = tex;
        var cs = new System.Collections.Specialized.OrderedDictionary();
        foreach (var c in m.Constants)
            cs[Encoding.UTF8.GetString(m.String(c.Name))] = string.Format(CultureInfo.InvariantCulture, "{0:0.####}, {1:0.####}, {2:0.####}, {3:0.####}  ({4})", c.Value.X, c.Value.Y, c.Value.Z, c.Value.W, c.Kind);
        d["constants"] = cs;
        var kw = new List<object>();
        foreach (int k in m.Keywords) kw.Add(Encoding.UTF8.GetString(m.String(k)));
        d["keywords"] = kw;
        return d;
    }

    // ------------------------------------------------------------------ sound
    unsafe void BxPlayFerrite(BxItem m)
    {
        byte[] blob = _ferrite?.ReadBlob(m.F.Pack, m.Entry);
        if (blob == null) return;
        using var pin = _ferrite.Pin(blob);
        if (!CookedAudioClip.TryOpen(pin.Pointer, pin.Length, out CookedAudioClip clip)) { BxProgress("This sound cannot be read."); return; }
        var h = clip.Header;
        var data = clip.Data.ToArray();
        AudioStream st = null;
        if (h.Encoding == AudioClipEncoding.Vorbis) st = AudioStreamOggVorbis.LoadFromBuffer(data);
        else if (h.Encoding == AudioClipEncoding.Pcm16 && h.Channels > 0)
            st = new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = h.Frequency > 0 ? h.Frequency : 44100, Stereo = h.Channels == 2, Data = data };
        if (st == null) { BxProgress($"This sound cannot be decoded ({h.Encoding})."); return; }
        _bxAudio.Stream = st; _bxAudio.Play();
        BxProgress($"Playing {System.IO.Path.GetFileName(m.Path)}.");
    }

    // ------------------------------------------------------------------ extraction
    static readonly HashSet<CookedKind> BxFAssetKinds = new()
    {
        CookedKind.Prefab, CookedKind.Data, CookedKind.GpuTexture, CookedKind.Texture, CookedKind.RenderMesh, CookedKind.Text,
        CookedKind.AudioClip, CookedKind.RenderMaterial, CookedKind.VideoClip, CookedKind.TerrainData,
    };

    // Queue entries for the selected Ferrite rows; false when none of them is a Ferrite row.
    bool BxFerriteQueue(List<BxItem> items, BxJob job)
    {
        bool any = false;
        bool all = _bxAllTypes?.ButtonPressed == true;
        var seen = new HashSet<(BxFPack, int)>();
        void Add(BxFPack f, int e, bool explicitRow)
        {
            if (!explicitRow && !all && !BxFAssetKinds.Contains(BxFKindOf(f, e))) return;
            if (seen.Add((f, e))) job.FWork.Add((f, e));
        }
        foreach (var m in items)
        {
            if (m == null || m.F == null) continue;
            any = true;
            var f = m.F;
            switch (m.Kind)
            {
                case 20: foreach (int e in f.Order) Add(f, e, false); break;
                case 21:
                    if (m.Folder == null) { foreach (int e in f.Order) Add(f, e, false); break; }
                    for (int i = BxFLowerBound(f, m.Folder); i < f.Order.Length && BxFPathOf(f, f.Order[i]).StartsWith(m.Folder, System.StringComparison.OrdinalIgnoreCase); i++) Add(f, f.Order[i], false);
                    break;
                case 22: foreach (int e in f.Order) if (BxFKindOf(f, e) == m.FKind) Add(f, e, true); break;
                case 23: Add(f, m.Entry, true); break;
                case 24: for (int k = m.Offset; k < m.ClassId; k++) Add(f, f.Order[k], true); break;
            }
        }
        return any;
    }

    // One entry to file(s) under its source path. Returns files written.
    unsafe int BxExportFerrite(BxFPack f, int e, string dir, bool raw)
    {
        var kind = BxFKindOf(f, e);
        var id = BxFIdOf(f, e);
        string path = BxFPathOf(f, e);
        string sub = dir, stem;
        if (!string.IsNullOrEmpty(path))
        {
            var parts = path.Split('/');
            sub = System.IO.Path.Combine(new[] { dir }.Concat(parts.Take(parts.Length - 1).Select(BxSafe)).ToArray());
            stem = BxSafe(System.IO.Path.GetFileNameWithoutExtension(parts[^1]));
        }
        else { sub = System.IO.Path.Combine(dir, kind.ToString()); stem = BxSafe(id.ToString().Replace(':', '_')); }
        bool subAsset = id.ObjectId != 0 && kind is CookedKind.Mesh or CookedKind.RenderMesh or CookedKind.Clip or CookedKind.ConvexMesh or CookedKind.TriangleMeshBvh33 or CookedKind.TriangleMeshBvh34;
        if (subAsset) stem += "." + id.ObjectId.ToString(CultureInfo.InvariantCulture);
        System.IO.Directory.CreateDirectory(sub);
        string F(string ext)
        {
            var p = System.IO.Path.Combine(sub, stem + ext);
            for (int k = 2; System.IO.File.Exists(p); k++) p = System.IO.Path.Combine(sub, $"{stem}_{k}{ext}");
            return p;
        }
        byte[] blob = _ferrite.ReadBlob(f.Pack, e);
        if (blob == null) return 0;
        if (raw) { System.IO.File.WriteAllBytes(F($".{kind}.bin"), blob); return 1; }
        using var pin = _ferrite.Pin(blob);
        switch (kind)
        {
            case CookedKind.GpuTexture:
            case CookedKind.Texture:
            {
                var img = BxFerriteImage(pin, kind, 16384);
                if (img == null) break;
                img.SavePng(F(".png"));
                return 1;
            }
            case CookedKind.RenderMesh:
            case CookedKind.Mesh:
            {
                var mr = BxFDecodeMesh(pin, kind);
                if (mr == null) break;
                var am = BuildFerriteArrayMesh(mr);
                if (am == null || am.GetSurfaceCount() == 0) break;
                System.IO.File.WriteAllText(F(kind == CookedKind.Mesh ? ".server.obj" : ".obj"), BxObj(am, stem));
                return 1;
            }
            case CookedKind.AudioClip:
            {
                if (!CookedAudioClip.TryOpen(pin.Pointer, pin.Length, out CookedAudioClip ac)) break;
                var h = ac.Header;
                var data = ac.Data.ToArray();
                if (h.Encoding == AudioClipEncoding.Vorbis) { System.IO.File.WriteAllBytes(F(".ogg"), data); return 1; }
                if (h.Encoding == AudioClipEncoding.Pcm16) { BxWriteWav(F(".wav"), data, h.Frequency > 0 ? h.Frequency : 44100, System.Math.Max(1, h.Channels)); return 1; }
                break;
            }
            case CookedKind.Text:
            {
                if (!CookedText.TryOpen(pin.Pointer, pin.Length, out CookedText tx)) break;
                string ext = System.IO.Path.GetExtension(path);
                System.IO.File.WriteAllBytes(F(string.IsNullOrEmpty(ext) ? ".txt" : ext), tx.Data.ToArray());
                return 1;
            }
            case CookedKind.RenderMaterial:
            {
                if (!CookedRenderMaterial.TryOpen(pin.Pointer, pin.Length, out CookedRenderMaterial rm)) break;
                System.IO.File.WriteAllText(F(".rendermaterial.json"), BxJson(BxFerriteMaterial(rm), 0, 64 << 20));
                return 1;
            }
            case CookedKind.ConvexMesh:
            case CookedKind.TriangleMeshBvh33:
            case CookedKind.TriangleMeshBvh34:
            {
                if (!CookedCollisionMesh.TryOpen(pin.Pointer, pin.Length, kind, out CookedCollisionMesh cm)) break;
                var h = cm.Header;
                int n = 0;
                var src = BxFCollisionSource(in h);
                var am = src != null ? BuildFerriteArrayMesh(src) : null;
                if (am != null && am.GetSurfaceCount() > 0) { System.IO.File.WriteAllText(F(".collision.obj"), BxObj(am, stem)); n++; }
                var info = new Dictionary<string, object>
                {
                    ["kind"] = kind.ToString(), ["shape"] = h.Shape.ToString(), ["midphase"] = h.Midphase.ToString(),
                    ["vertices"] = h.VertexCount, ["triangles"] = h.TriangleCount, ["cookingOptions"] = h.CookingOptions,
                    ["physxVersion"] = $"{h.PhysXVersion >> 24}.{(h.PhysXVersion >> 16) & 0xff}.{(h.PhysXVersion >> 8) & 0xff}",
                    ["sourceMesh"] = BxFRefPath(h.Mesh), ["sourceMeshId"] = h.Mesh.ToString(),
                    ["boundsCenter"] = new List<object> { h.BoundsCenter.X, h.BoundsCenter.Y, h.BoundsCenter.Z },
                    ["boundsExtents"] = new List<object> { h.BoundsExtents.X, h.BoundsExtents.Y, h.BoundsExtents.Z },
                    ["cookedBytes"] = cm.Data.Length,
                };
                System.IO.File.WriteAllText(F(".collision.json"), BxJson(info, 0, 1 << 20));
                return n + 1;
            }
            case CookedKind.Clip:
            {
                if (!CookedClip.TryOpen(pin.Pointer, pin.Length, out CookedClip clip)) break;
                System.IO.File.WriteAllText(F(".anim.json"), BxJson(BxFerriteClip(clip, int.MaxValue), 0, 256 << 20));
                return 1;
            }
            case CookedKind.VideoClip:
            {
                if (!BxFVideo(pin, out var data, out _, out string orig)) break;
                System.IO.File.WriteAllBytes(F(BxVideoExt(data, orig)), data);
                return 1;
            }
            case CookedKind.TerrainData:
            {
                if (!CookedTerrainData.TryOpen(pin.Pointer, pin.Length, out CookedTerrainData td)) break;
                var h = td.Header;
                int res = h.HeightmapResolution;
                var hs = td.Heights;
                if (res > 0 && hs.Length >= res * res)
                {
                    var r16 = new byte[res * res * 2];   // 16-bit little-endian, rows as stored (Unity: z rows, x columns)
                    for (int i = 0; i < res * res; i++) { ushort v = (ushort)System.Math.Clamp(hs[i] * 65535f + 0.5f, 0f, 65535f); r16[i * 2] = (byte)v; r16[i * 2 + 1] = (byte)(v >> 8); }
                    System.IO.File.WriteAllBytes(F($".height{res}.r16"), r16);
                    BxFTerrainHeights(td, res)?.SavePng(F(".height.png"));
                }
                System.IO.File.WriteAllText(F(".terrain.json"), BxJson(BxFerriteTerrain(td, int.MaxValue), 0, 256 << 20));
                return 3;
            }
            default:
            {
                if (!CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca)) break;
                string ext = kind switch { CookedKind.Prefab => ".prefab.json", CookedKind.Scene => ".scene.json", CookedKind.Model => ".model.json", _ => System.IO.Path.GetExtension(path) is { Length: > 0 } x ? x + ".json" : ".json" };
                System.IO.File.WriteAllText(F(ext), BxJson(BxFerriteAssetTree(ca, kind == CookedKind.Scene ? 1 : 2, 40), 0, 64 << 20));
                return 1;
            }
        }
        System.IO.File.WriteAllBytes(F($".{kind}.bin"), blob);   // nothing readable: keep the cooked bytes
        return 1;
    }

    // ---- decoders for the engine-only kinds ----

    // RenderMesh (plain or generated LOD over a base mesh's vertices) / Mesh -> raw arrays.
    unsafe FerriteMeshRaw BxFDecodeMesh(PinnedBlob pin, CookedKind kind)
    {
        if (kind != CookedKind.RenderMesh) return DecodeFerriteMeshRaw(pin);
        return DecodeFerriteRenderMeshRaw(pin) ?? DecodeFerriteSharedLodRaw(pin);
    }

    // The mesh a collision shape was cooked from (its render mesh, else the server profile). The PhysX bytes themselves
    // are an opaque PhysX serialization; the cooked hull / BVH triangles are a function of this source.
    unsafe FerriteMeshRaw BxFCollisionSource(in CollisionMeshHeader h)
    {
        if (h.Mesh.Guid.IsEmpty) return null;
        if (_ferrite.TryFindById(RenderMeshFormat.Id(h.Mesh), out var rp, out int re) && _ferrite.ReadBlob(rp, re) is { } rb)
        { using var p = _ferrite.Pin(rb); var r = DecodeFerriteRenderMeshRaw(p); if (r != null) return r; }
        if (_ferrite.TryFindById(h.Mesh, out var mp, out int me) && _ferrite.KindOf(mp, me) == CookedKind.Mesh && _ferrite.ReadBlob(mp, me) is { } mb)
        { using var p = _ferrite.Pin(mb); return DecodeFerriteMeshRaw(p); }
        return null;
    }

    // Animation clip -> curves (bone path, target, channel count, sample/key values) and events.
    static Dictionary<string, object> BxFerriteClip(CookedClip clip, int maxCurves)
    {
        var vals = clip.Values;
        var curves = new List<object>();
        foreach (var c in clip.Curves)
        {
            if (curves.Count >= maxCurves) { curves.Add($"… {clip.Curves.Length - maxCurves} more"); break; }
            int per = c.Form == ClipCurveForm.Keys ? c.Channels + 1 : c.Channels;   // keys carry their time first
            int count = c.Samples * System.Math.Max(1, per);
            var v = new List<object>();
            for (int i = 0; i < count && c.ValueIndex + i < vals.Length; i++) v.Add(vals[c.ValueIndex + i]);
            curves.Add(new Dictionary<string, object>
            {
                ["path"] = Encoding.UTF8.GetString(clip.String(c.PathOffset, c.PathLength)),
                ["target"] = c.Target.ToString(), ["channels"] = (int)c.Channels, ["form"] = c.Form.ToString(),
                ["flags"] = c.Flags.ToString(), ["samples"] = c.Samples, ["values"] = v,
            });
        }
        var events = new List<object>();
        foreach (var ev in clip.Events)
            events.Add(new Dictionary<string, object>
            {
                ["time"] = ev.Time, ["function"] = Encoding.UTF8.GetString(clip.String(ev.FunctionOffset, ev.FunctionLength)),
                ["string"] = Encoding.UTF8.GetString(clip.String(ev.StringOffset, ev.StringLength)),
                ["float"] = ev.FloatParameter, ["int"] = ev.IntParameter,
            });
        var d = new Dictionary<string, object>
        {
            ["name"] = Encoding.UTF8.GetString(clip.Name), ["length"] = clip.Length, ["frameRate"] = clip.FrameRate,
            ["frames"] = clip.Frames, ["loop"] = clip.LoopTime, ["wrapMode"] = clip.WrapMode, ["legacy"] = clip.Legacy,
            ["curves"] = curves, ["events"] = events,
        };
        if (clip.TryGetSourceFrames(out double s0, out double s1)) { d["sourceStart"] = s0; d["sourceEnd"] = s1; }
        return d;
    }

    // VideoClip: header + the encoded file (webm / mp4 …) as cooked.
    static unsafe bool BxFVideo(PinnedBlob pin, out byte[] data, out string name, out string orig)
    {
        data = null; name = orig = "";
        if (pin.Length < sizeof(VideoClipFormatHeader)) return false;
        var h = *(VideoClipFormatHeader*)pin.Pointer;
        if (h.Magic != VideoClipFormatInfo.Magic) return false;
        bool In(in CookedSection c) => c.Offset >= 0 && c.Count >= 0 && c.Offset + c.Count <= pin.Length;
        if (!In(h.Data) || !In(h.Name) || !In(h.OriginalPath)) return false;
        data = new System.ReadOnlySpan<byte>(pin.Pointer + h.Data.Offset, (int)h.Data.Count).ToArray();
        name = Encoding.UTF8.GetString(new System.ReadOnlySpan<byte>(pin.Pointer + h.Name.Offset, (int)h.Name.Count));
        orig = Encoding.UTF8.GetString(new System.ReadOnlySpan<byte>(pin.Pointer + h.OriginalPath.Offset, (int)h.OriginalPath.Count));
        return true;
    }

    static string BxVideoExt(byte[] d, string orig)
    {
        if (d.Length >= 4 && d[0] == 0x1A && d[1] == 0x45 && d[2] == 0xDF && d[3] == 0xA3) return ".webm";   // EBML (webm / mkv)
        if (d.Length >= 8 && d[4] == (byte)'f' && d[5] == (byte)'t' && d[6] == (byte)'y' && d[7] == (byte)'p') return ".mp4";
        if (d.Length >= 4 && d[0] == (byte)'O' && d[1] == (byte)'g' && d[2] == (byte)'g' && d[3] == (byte)'S') return ".ogv";
        string e = System.IO.Path.GetExtension(orig);
        return string.IsNullOrEmpty(e) ? ".video.bin" : e;
    }

    // TerrainData heights (0..1) -> an upright greyscale picture, largest side <= max.
    static Image BxFTerrainHeights(CookedTerrainData td, int max)
    {
        int res = td.Header.HeightmapResolution;
        var hs = td.Heights;
        if (res <= 0 || hs.Length < res * res) return null;
        var px = new byte[res * res];
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < res * res; i++) { lo = System.Math.Min(lo, hs[i]); hi = System.Math.Max(hi, hs[i]); }
        float k = hi > lo ? 255f / (hi - lo) : 0f;
        for (int z = 0; z < res; z++)
            for (int x = 0; x < res; x++)
                px[(res - 1 - z) * res + x] = (byte)((hs[z * res + x] - lo) * k);   // Unity rows run south -> north
        var img = Image.CreateFromData(res, res, false, Image.Format.L8, px);
        if (res > max) img.Resize(max, max);
        img.Convert(Image.Format.Rgba8);
        return img;
    }

    Dictionary<string, object> BxFerriteTerrain(CookedTerrainData td, int maxTrees)
    {
        var h = td.Header;
        var refIds = new List<AssetId>();
        foreach (var r in td.Refs) refIds.Add(new AssetId(r.Guid, r.FileId));
        string Ref(int i) => i < 0 || i >= refIds.Count ? null : BxFRefPath(refIds[i]);
        var layers = new List<object>();
        foreach (var l in td.Layers)
            layers.Add(new Dictionary<string, object>
            {
                ["name"] = Encoding.UTF8.GetString(td.String(l.NameOffset, l.NameLength)), ["asset"] = Ref(l.Asset),
                ["diffuse"] = Ref(l.DiffuseTexture), ["normal"] = Ref(l.NormalMapTexture), ["mask"] = Ref(l.MaskMapTexture),
                ["tileSize"] = new List<object> { l.TileSizeX, l.TileSizeY }, ["tileOffset"] = new List<object> { l.TileOffsetX, l.TileOffsetY },
                ["metallic"] = l.Metallic, ["smoothness"] = l.Smoothness, ["normalScale"] = l.NormalScale,
            });
        var protos = new List<object>();
        foreach (var p in td.TreePrototypes) protos.Add(new Dictionary<string, object> { ["prefab"] = Ref(p.Prefab), ["bendFactor"] = p.BendFactor });
        var details = new List<object>();
        foreach (var p in td.DetailPrototypes)
            details.Add(new Dictionary<string, object>
            {
                ["prototype"] = Ref(p.Prototype), ["texture"] = Ref(p.PrototypeTexture), ["useMesh"] = p.UsePrototypeMesh != 0,
                ["width"] = new List<object> { p.MinWidth, p.MaxWidth }, ["height"] = new List<object> { p.MinHeight, p.MaxHeight }, ["density"] = p.Density,
            });
        var trees = new List<object>();
        foreach (var t in td.Trees)
        {
            if (trees.Count >= maxTrees) { trees.Add($"… {td.Trees.Length - maxTrees} more"); break; }
            trees.Add(new List<object> { t.PrototypeIndex, t.X * h.SizeX, t.Y * h.SizeY, t.Z * h.SizeZ, t.WidthScale, t.HeightScale, t.Rotation });
        }
        return new Dictionary<string, object>
        {
            ["name"] = Encoding.UTF8.GetString(td.Name), ["size"] = new List<object> { h.SizeX, h.SizeY, h.SizeZ },
            ["heightmapResolution"] = h.HeightmapResolution, ["holesResolution"] = h.HolesResolution,
            ["alphamapResolution"] = h.AlphamapResolution, ["alphamapLayers"] = h.AlphamapLayers,
            ["detailResolution"] = h.DetailResolution, ["layers"] = layers, ["treePrototypes"] = protos, ["detailPrototypes"] = details,
            ["trees (prototype, x, y, z m, width, height, rotation)"] = trees,
        };
    }
}
