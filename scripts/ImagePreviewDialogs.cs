using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// Picture previews in file dialogs. Every in-app file dialog that opens pictures (its filters name png / jpg / jpeg / webp / bmp / tga / gif) gets a
// strip under the file list: a large preview of the chosen file with its size, and thumbnails of every picture in the
// folder (decoded on worker threads, cached by path + time). Click a thumbnail to choose it, double-click to open it.
// Hooked from FileDialogMemory.cs (every FileDialog), so new dialogs need no code.
// Map files too: a
// dialog that opens .map files shows each map drawn like the fast loading picture (MapRender.cs), with its name under it
// and its size, prefab count and file size under the large preview. The maps are read on worker threads two at a time
// and the pictures kept in user://map_previews (by path + time), so a folder opens instantly the second time.
public partial class Main
{
    static readonly string[] ImgPrevExts = { "png", "jpg", "jpeg", "webp", "bmp", "tga", "gif", "map" };
    static bool IsMapPrev(string path) => path != null && path.EndsWith(".map", StringComparison.OrdinalIgnoreCase);
    static readonly System.Threading.SemaphoreSlim _mapPrevGate = new(2, 2);   // a 4K map holds a few hundred MB while it is read
    readonly ConcurrentDictionary<string, string> _mapPrevInfo = new();         // path|mtime → "4500 m · 31 245 prefabs"
    const int ImgThumb = 96, ImgBig = 176, ImgMaxThumbs = 240, MapThumb = 160;
    readonly ConcurrentDictionary<string, Image> _imgThumbDone = new();   // path|mtime → thumbnail (worker → main)
    readonly Dictionary<string, ImageTexture> _imgThumbTex = new();

    static bool ImgPrevWanted(FileDialog fd)
    {
        if (fd.FileMode is not (FileDialog.FileModeEnum.OpenFile or FileDialog.FileModeEnum.OpenFiles or FileDialog.FileModeEnum.OpenAny)) return false;
        foreach (var f in fd.Filters ?? Array.Empty<string>())
            foreach (var p in f.Split(';')[0].Split(','))
                if (ImgPrevExts.Contains(p.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant())) return true;
        return false;
    }

    // The previewable extensions this dialog's own filters name ("*.png, *.jpg ; Pictures" → png, jpg).
    static HashSet<string> ImgPrevDialogExts(FileDialog fd)
    {
        var res = new HashSet<string>();
        foreach (var f in fd.Filters ?? Array.Empty<string>())
            foreach (var p in f.Split(';')[0].Split(','))
            {
                string e = p.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
                if (ImgPrevExts.Contains(e)) res.Add(e);
            }
        return res;
    }

    sealed class ImgPrev { public FileDialog Fd; public VBoxContainer Box; public TextureRect Big; public Label Info; public HFlowContainer Flow; public string Dir, File; public readonly Dictionary<string, TextureRect> Cells = new(); }

    // FileDialogMemory.FdAttach hook (AboutToPopup): add / refresh the strip.
    void ImgPrevAttach(FileDialog fd)
    {
        var ip = fd.HasMeta("imgprev") ? fd.GetMeta("imgprev").Obj as ImgPrevHolder : null;
        if (!ImgPrevWanted(fd)) { if (ip != null) ip.P.Box.Visible = false; return; }
        if (ip == null)
        {
            var p = new ImgPrev { Fd = fd };
            p.Box = new VBoxContainer { Name = "ImagePreview" };
            var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 10);
            var left = new VBoxContainer { CustomMinimumSize = new Vector2(ImgBig, 0) };
            p.Big = new TextureRect { CustomMinimumSize = new Vector2(ImgBig, ImgBig), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
            p.Info = new Label { HorizontalAlignment = HorizontalAlignment.Center, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(ImgBig, 0) };
            p.Info.AddThemeFontSizeOverride("font_size", 12);
            left.AddChild(p.Big); left.AddChild(p.Info);
            var sc = new ScrollContainer { CustomMinimumSize = new Vector2(380, Math.Max(ImgBig + 22, MapThumb + 26)), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            p.Flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            p.Flow.AddThemeConstantOverride("h_separation", 6); p.Flow.AddThemeConstantOverride("v_separation", 6);
            sc.AddChild(p.Flow);
            row.AddChild(left); row.AddChild(sc);
            p.Box.AddChild(new HSeparator()); p.Box.AddChild(row);
            fd.GetVBox().AddChild(p.Box);
            var tm = new Godot.Timer { WaitTime = 0.2, Autostart = true };
            tm.Timeout += () => ImgPrevTick(p);
            p.Box.AddChild(tm);
            ip = new ImgPrevHolder { P = p };
            fd.SetMeta("imgprev", ip);
            var mn = fd.MinSize; fd.MinSize = new Vector2I(Math.Max(mn.X, 720), Math.Max(mn.Y, 560));
        }
        ip.P.Box.Visible = true; ip.P.Dir = null; ip.P.File = null;
    }
    sealed partial class ImgPrevHolder : GodotObject { public ImgPrev P; }

    void ImgPrevTick(ImgPrev p)
    {
        if (!IsInstanceValid(p.Fd) || !p.Fd.Visible || !p.Box.Visible) return;
        string dir = p.Fd.CurrentDir ?? "";
        if (dir != p.Dir) { p.Dir = dir; ImgPrevFolder(p); }
        // thumbnails decoded meanwhile
        foreach (var (path, cell) in p.Cells)
            if (cell.Texture == null && ImgThumbFor(path) is ImageTexture t) { cell.Texture = t; if (string.Equals(path, p.File, StringComparison.OrdinalIgnoreCase)) ImgPrevBig(p, path); }
        string file = p.Fd.CurrentPath ?? "";
        if (file != p.File)
        {
            p.File = file;
            foreach (var (path, cell) in p.Cells) cell.Modulate = string.Equals(path, file, StringComparison.OrdinalIgnoreCase) ? new Color(1.25f, 1.25f, 1.25f) : new Color(1, 1, 1, 0.92f);
            ImgPrevBig(p, file);
        }
    }

    void ImgPrevFolder(ImgPrev p)
    {
        foreach (var c in p.Flow.GetChildren()) { p.Flow.RemoveChild(c); c.QueueFree(); }
        p.Cells.Clear();
        string[] files;
        try { files = System.IO.Directory.Exists(p.Dir) ? System.IO.Directory.GetFiles(p.Dir) : Array.Empty<string>(); } catch { files = Array.Empty<string>(); }
        var want = ImgPrevDialogExts(p.Fd);   // only what this dialog opens: maps in Open Map, pictures in Load Height Map
        var imgs = files.Where(f => want.Contains(System.IO.Path.GetExtension(f).TrimStart('.').ToLowerInvariant()))
            .OrderByDescending(f => { try { return System.IO.File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } }).Take(ImgMaxThumbs).ToList();
        bool maps = imgs.Any(IsMapPrev);
        if (imgs.Count == 0) { p.Flow.AddChild(new Label { Text = want.Contains("map") && want.Count == 1 ? "No maps in this folder." : want.Contains("map") ? "No pictures or maps in this folder." : "No pictures in this folder.", Modulate = new Color(1, 1, 1, 0.6f) }); return; }
        foreach (var f in imgs)
        {
            string path = f.Replace('\\', '/');
            var cell = new TextureRect { CustomMinimumSize = new Vector2(ImgThumb, ImgThumb), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, TooltipText = System.IO.Path.GetFileName(path), MouseFilter = Control.MouseFilterEnum.Stop, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
            cell.Texture = ImgThumbFor(path);
            cell.GuiInput += ev =>
            {
                if (ev is not InputEventMouseButton mb || !mb.Pressed || mb.ButtonIndex != MouseButton.Left) return;
                p.Fd.CurrentPath = path;
                if (mb.DoubleClick) { var fd = p.Fd; fd.Hide(); if (fd.FileMode == FileDialog.FileModeEnum.OpenFiles) fd.EmitSignal(FileDialog.SignalName.FilesSelected, new[] { path }); else fd.EmitSignal(FileDialog.SignalName.FileSelected, path); }
            };
            if (IsMapPrev(path))
            {
                // a map: its picture with the name under it (maps look alike at thumbnail size)
                var col = new VBoxContainer { CustomMinimumSize = new Vector2(MapThumb, 0), TooltipText = cell.TooltipText };
                col.AddThemeConstantOverride("separation", 2);
                cell.CustomMinimumSize = new Vector2(MapThumb, MapThumb);
                var nm = new Label { Text = System.IO.Path.GetFileNameWithoutExtension(path), HorizontalAlignment = HorizontalAlignment.Center, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, CustomMinimumSize = new Vector2(MapThumb, 0), MouseFilter = Control.MouseFilterEnum.Ignore };
                nm.AddThemeFontSizeOverride("font_size", 11);
                col.AddChild(cell); col.AddChild(nm);
                p.Flow.AddChild(col);
            }
            else p.Flow.AddChild(cell);
            p.Cells[path] = cell;
        }
    }

    // Thumbnail of a picture (null while it is being decoded on a worker).
    ImageTexture ImgThumbFor(string path)
    {
        string key;
        try { key = path + "|" + System.IO.File.GetLastWriteTimeUtc(path).Ticks; } catch { return null; }
        if (_imgThumbTex.TryGetValue(key, out var t)) return t;
        if (_imgThumbDone.TryRemove(key, out var img)) { t = img == null ? null : ImageTexture.CreateFromImage(img); _imgThumbTex[key] = t; return t; }
        if (_imgThumbDone.ContainsKey(key + "|busy")) return null;
        _imgThumbDone[key + "|busy"] = null;
        if (IsMapPrev(path)) { MapPrevStart(path, key); return null; }
        Task.Run(() =>
        {
            Image im = null;
            try
            {
                im = Image.LoadFromFile(path);
                if (im != null && !im.IsEmpty())
                {
                    if (im.IsCompressed()) im.Decompress();
                    int w = im.GetWidth(), h = im.GetHeight(), m = Math.Max(w, h);
                    if (m > ImgThumb * 2) im.Resize(Math.Max(1, w * ImgThumb * 2 / m), Math.Max(1, h * ImgThumb * 2 / m), Image.Interpolation.Bilinear);
                }
                else im = null;
            }
            catch { im = null; }
            _imgThumbDone[key] = im;
            _imgThumbDone.TryRemove(key + "|busy", out _);
        });
        return null;
    }

    void ImgPrevBig(ImgPrev p, string path)
    {
        p.Big.Texture = null; p.Info.Text = "";
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path) || !ImgPrevDialogExts(p.Fd).Contains(System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant())) return;
        if (IsMapPrev(path))
        {
            // the map picture is already big enough for the large preview; it fills in when its worker is done
            long mb = 0; try { mb = new System.IO.FileInfo(path).Length; } catch { }
            p.Big.Texture = ImgThumbFor(path);
            string key = ""; try { key = path + "|" + System.IO.File.GetLastWriteTimeUtc(path).Ticks; } catch { }
            p.Info.Text = (_mapPrevInfo.TryGetValue(key, out var inf) ? inf + "\n" : p.Big.Texture == null ? "reading the map…\n" : "") + $"{mb / 1048576.0:0.0} MB";
            p.Info.TooltipText = System.IO.Path.GetFileName(path);
            return;
        }
        try
        {
            var im = Image.LoadFromFile(path);
            if (im == null || im.IsEmpty()) { p.Info.Text = "can't read this picture"; return; }
            int w = im.GetWidth(), h = im.GetHeight();
            long bytes = new System.IO.FileInfo(path).Length;
            int m = Math.Max(w, h);
            if (m > ImgBig * 2) im.Resize(Math.Max(1, w * ImgBig * 2 / m), Math.Max(1, h * ImgBig * 2 / m), Image.Interpolation.Bilinear);
            p.Big.Texture = ImageTexture.CreateFromImage(im);
            p.Info.Text = $"{w} × {h} · {(bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" : $"{bytes / 1024} KB")}";
            p.Info.TooltipText = System.IO.Path.GetFileName(path);
        }
        catch (Exception e) { p.Info.Text = "can't read: " + e.Message; }
    }

    // Worker: the map read and drawn like the fast loading picture, or the copy kept from last time.
    void MapPrevStart(string path, string key)
    {
        string cache = UserFile("map_previews");
        string file = System.IO.Path.Combine(cache, $"{Fnv(key):x8}_{key.Length}.png");
        string infoFile = file + ".txt";
        Task.Run(async () =>
        {
            Image im = null;
            try
            {
                if (System.IO.File.Exists(file))
                {
                    im = Image.LoadFromFile(file);
                    if (System.IO.File.Exists(infoFile)) _mapPrevInfo[key] = System.IO.File.ReadAllText(infoFile);
                }
                else
                {
                    await _mapPrevGate.WaitAsync();
                    try
                    {
                        var w = RustBuild.MapIO.WorldFile.Load(path, out _, out _);
                        var src = LoadPicSrcFrom(w, ImgBig * 2);
                        string info = $"{(int)w.size} m · {w.prefabs?.Count ?? 0:N0} prefabs";
                        w = null;
                        if (src != null)
                        {
                            var pic = LoadPicBuild(src);
                            im = pic?.Img;
                        }
                        _mapPrevInfo[key] = info;
                        if (im != null)
                        {
                            System.IO.Directory.CreateDirectory(cache);
                            im.SavePng(file);
                            System.IO.File.WriteAllText(infoFile, info);
                            foreach (var o in new System.IO.DirectoryInfo(cache).GetFiles("*.png").OrderByDescending(f => f.LastWriteTimeUtc).Skip(200))
                                try { o.Delete(); System.IO.File.Delete(o.FullName + ".txt"); } catch { }
                        }
                    }
                    finally { _mapPrevGate.Release(); }
                }
            }
            catch (Exception e) { im = null; _mapPrevInfo[key] = "can't read this map (" + e.Message + ")"; }
            _imgThumbDone[key] = im;
            _imgThumbDone.TryRemove(key + "|busy", out _);
        });
    }
}
