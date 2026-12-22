using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// File dialogs remember their settings per purpose ("map", "heightmap", "demo", "sav", "video", …): last folder, last
// saved file name, sort order, list/thumbnail view, chosen filter, show-hidden, window size + position. Every FileDialog
// that enters the scene tree is hooked automatically (SceneTree.NodeAdded), so new dialogs need no code. Values live in
// the prefs file's [filedialogs] section (one dictionary per purpose, plus Godot's shared recent / favourite folders).
// A purpose with nothing remembered keeps whatever the opening code set (map folder, save folder, …).
// All dialogs use Godot's in-app dialog: the native Windows dialog would remember view/sort only per folder, its window
// can't be placed by us, Linux/Android behave differently, and Godot always hands it a start folder anyway.
// Godot 4.7 has no sort API: the sort MenuButton inside the dialog is read (checked radio item) and set (id_pressed).
public partial class Main
{
    readonly Dictionary<string, Godot.Collections.Dictionary> _fdMem = new();
    string[] _fdRecent, _fdFavs;
    bool _fdHooked;

    void FdHook()
    {
        if (_fdHooked) return;
        _fdHooked = true;
        GetTree().NodeAdded += n => { if (n is FileDialog fd) FdAttach(fd); };
        foreach (var n in FdDescendants(GetTree().Root)) if (n is FileDialog fd) FdAttach(fd);
        if (_fdRecent != null) FileDialog.SetRecentList(_fdRecent);
        if (_fdFavs != null) FileDialog.SetFavoriteList(_fdFavs);
    }

    void FdAttach(FileDialog fd)
    {
        if (fd.HasMeta("fd_hooked")) return;
        fd.SetMeta("fd_hooked", true);
        fd.UseNativeDialog = false;
        fd.AboutToPopup += () => { fd.SetMeta("fd_picked", false); FdApply(fd); ImgPrevAttach(fd); };   // ImagePreviewDialogs.cs: picture previews
        fd.VisibilityChanged += () => { if (fd.Visible) Callable.From(() => FdApplyRect(fd)).CallDeferred(); else FdCapture(fd, null); };
        fd.FileSelected += p => FdCapture(fd, p);
        fd.FilesSelected += ps => FdCapture(fd, ps.Length > 0 ? ps[0] : null);
        fd.DirSelected += p => FdCapture(fd, p);
    }

    // Purpose key: fd_key meta if the opening code set one, else from the file type / title.
    public static string FdKey(FileDialog fd)
    {
        if (fd.HasMeta("fd_key")) return fd.GetMeta("fd_key").AsString();
        string t = (fd.Title ?? "").ToLowerInvariant();
        var exts = new List<string>();
        foreach (var f in fd.Filters ?? Array.Empty<string>())
            foreach (var p in f.Split(';')[0].Split(','))
            { string e = p.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant(); if (e.Length > 0 && e != "*") exts.Add(e); }
        bool Has(string e) => exts.Contains(e);
        if (t.Contains("heightmap")) return "heightmap";
        if (Has("map")) return "map";
        if (Has("dem")) return "demo";
        if (Has("sav") || t.Contains(".sav") || t.Contains("server save")) return "sav";
        if (Has("mp4")) return "video";
        if (Has("prefab")) return "prefab";
        if (Has("redata")) return "mapdata";
        if (t.Contains("copypaste")) return "copypaste";
        if (t.Contains("job")) return "job";
        if (Has("png") || Has("jpg")) return t.Contains("screenshot") ? "screenshot" : "image";
        if (fd.FileMode == FileDialog.FileModeEnum.OpenDir) return "folder-" + FdSlug(t);
        if (exts.Count > 0) return exts[0];
        return FdSlug(t);
    }

    static string FdSlug(string t)
    {
        var w = new string(t.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return w.Length == 0 ? "other" : string.Join("-", w.Take(3));
    }

    void FdApply(FileDialog fd)
    {
        if (!_fdMem.TryGetValue(FdKey(fd), out var m)) return;
        try
        {
            string file = fd.CurrentFile;
            if (m.TryGetValue("filter", out var flt)) FdSetFilter(fd, flt.AsString());   // before the name: a filter change swaps the extension
            if (m.TryGetValue("dir", out var dv) && System.IO.Directory.Exists(dv.AsString())) fd.CurrentDir = dv.AsString();
            if (fd.FileMode == FileDialog.FileModeEnum.SaveFile)
                fd.CurrentFile = string.IsNullOrEmpty(file) && m.TryGetValue("file", out var fv) ? fv.AsString() : file;
            if (m.TryGetValue("hidden", out var hv)) fd.ShowHiddenFiles = hv.AsBool();
            if (m.TryGetValue("view", out var vv)) fd.DisplayMode = (FileDialog.DisplayModeEnum)vv.AsInt32();
            if (m.TryGetValue("sort", out var sv)) FdSetSort(fd, sv.AsInt32());
        }
        catch (Exception e) { GD.Print("[filedialog] apply: " + e.Message); }
    }

    void FdApplyRect(FileDialog fd)
    {
        if (!IsInstanceValid(fd) || !fd.Visible) return;
        Rect2I bounds = fd.IsEmbedded() ? new Rect2I(Vector2I.Zero, GetTree().Root.Size) : DisplayServer.ScreenGetUsableRect(fd.CurrentScreen);
        int maxW = Math.Min(920, Math.Max(360, (int)(bounds.Size.X * 0.90f)));
        int maxH = Math.Min(600, Math.Max(280, (int)(bounds.Size.Y * 0.84f)));
        var size = fd.Size;
        var pos = fd.Position;
        if (size.X <= 0 || size.Y <= 0) size = new Vector2I(800, 540);
        if (_fdMem.TryGetValue(FdKey(fd), out var m) && m.TryGetValue("rect", out var rv))
        {
            var r = rv.AsRect2I();
            size = r.Size; pos = r.Position;
        }
        size = new Vector2I(Math.Clamp(size.X, 300, maxW), Math.Clamp(size.Y, 200, maxH));
        pos = new Vector2I(Math.Clamp(pos.X, bounds.Position.X, Math.Max(bounds.Position.X, bounds.End.X - size.X)),
                           Math.Clamp(pos.Y, bounds.Position.Y, Math.Max(bounds.Position.Y, bounds.End.Y - size.Y)));
        fd.Size = size; fd.Position = pos;
    }

    void FdCapture(FileDialog fd, string picked)
    {
        if (!IsInstanceValid(fd)) return;
        string key = FdKey(fd);
        if (!_fdMem.TryGetValue(key, out var m)) _fdMem[key] = m = new Godot.Collections.Dictionary();
        try
        {
            if (picked != null) fd.SetMeta("fd_picked", true);
            string dir = picked == null ? (fd.HasMeta("fd_picked") && fd.GetMeta("fd_picked").AsBool() ? null : fd.CurrentDir)
                : fd.FileMode == FileDialog.FileModeEnum.OpenDir ? picked : System.IO.Path.GetDirectoryName(picked);
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir)) m["dir"] = dir;
            if (picked != null && fd.FileMode == FileDialog.FileModeEnum.SaveFile) m["file"] = System.IO.Path.GetFileName(picked);
            m["hidden"] = fd.ShowHiddenFiles;
            m["view"] = (int)fd.DisplayMode;
            int s = FdGetSort(fd); if (s >= 0) m["sort"] = s;
            string flt = FdGetFilter(fd); if (flt != null) m["filter"] = flt;
            if (fd.Size.X > 0 && fd.Size.Y > 0) m["rect"] = new Rect2I(fd.Position, fd.Size);
        }
        catch (Exception e) { GD.Print("[filedialog] capture: " + e.Message); }
        _fdRecent = FileDialog.GetRecentList(); _fdFavs = FileDialog.GetFavoriteList();
        if (picked == null) SavePrefs();   // hidden; a pick is followed by the hide
    }

    static IEnumerable<Node> FdDescendants(Node n)
    {
        foreach (var c in n.GetChildren(true)) { yield return c; foreach (var d in FdDescendants(c)) yield return d; }
    }

    static PopupMenu FdSortMenu(FileDialog fd)
    {
        foreach (var n in FdDescendants(fd))
            if (n is MenuButton mb)
            {
                var p = mb.GetPopup();
                if (p.ItemCount >= 2 && p.GetItemText(0).StartsWith("Sort", StringComparison.OrdinalIgnoreCase)) return p;
            }
        return null;
    }

    static int FdGetSort(FileDialog fd)
    {
        var p = FdSortMenu(fd); if (p == null) return -1;
        for (int i = 0; i < p.ItemCount; i++) if (p.IsItemChecked(i)) return p.GetItemId(i);
        return -1;
    }

    static void FdSetSort(FileDialog fd, int id)
    {
        var p = FdSortMenu(fd); if (p == null || p.GetItemIndex(id) < 0 || FdGetSort(fd) == id) return;
        p.EmitSignal(PopupMenu.SignalName.IdPressed, (long)id);
    }

    // The filter drop-down is the OptionButton whose items include the dialog's filter descriptions.
    static OptionButton FdFilterBox(FileDialog fd)
    {
        var descs = (fd.Filters ?? Array.Empty<string>()).Select(f => f.Contains(';') ? f.Split(';')[1].Trim() : "").Where(s => s.Length > 0).ToList();
        if (descs.Count == 0) return null;
        foreach (var n in FdDescendants(fd))
            if (n is OptionButton ob)
                for (int i = 0; i < ob.ItemCount; i++)
                    if (ob.GetItemText(i).StartsWith(descs[0], StringComparison.Ordinal)) return ob;
        return null;
    }

    static string FdGetFilter(FileDialog fd)
    {
        var ob = FdFilterBox(fd);
        return ob == null || ob.Selected < 0 ? null : ob.GetItemText(ob.Selected);
    }

    static void FdSetFilter(FileDialog fd, string text)
    {
        var ob = FdFilterBox(fd); if (ob == null) return;
        for (int i = 0; i < ob.ItemCount; i++)
            if (ob.GetItemText(i) == text) { if (ob.Selected != i) { ob.Select(i); ob.EmitSignal(OptionButton.SignalName.ItemSelected, (long)i); } return; }
    }

    void FdLoadPrefs(ConfigFile cf)
    {
        if (!cf.HasSection("filedialogs")) return;
        _fdMem.Clear();
        foreach (var k in cf.GetSectionKeys("filedialogs"))
        {
            var v = cf.GetValue("filedialogs", k);
            if (k == "_recent") _fdRecent = v.AsStringArray();
            else if (k == "_favorites") _fdFavs = v.AsStringArray();
            else if (v.VariantType == Variant.Type.Dictionary) _fdMem[k] = v.AsGodotDictionary();
        }
        if (_fdHooked) { if (_fdRecent != null) FileDialog.SetRecentList(_fdRecent); if (_fdFavs != null) FileDialog.SetFavoriteList(_fdFavs); }
    }

    void FdSavePrefs(ConfigFile cf)
    {
        foreach (var kv in _fdMem) cf.SetValue("filedialogs", kv.Key, kv.Value);
        if (_fdRecent != null) cf.SetValue("filedialogs", "_recent", _fdRecent);
        if (_fdFavs != null) cf.SetValue("filedialogs", "_favorites", _fdFavs);
    }

    // Verifier. "set": change folder/sort/view/hidden/filter/size of a test dialog, close it, open a NEW one with the same
    // purpose; "reopen": just open a new one (after a restart); "check": the open one shows the remembered values and the
    // prefs file holds them; "keys": purpose keys of the editor's dialog kinds; "close": close the test dialog.
    FileDialog _fdDbg;
    static readonly Rect2I FdDbgRect = new(60, 40, 720, 460);
    FileDialog FdDbgNew()
    {
        var d = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.SaveFile, Title = "Debug dialog", Filters = new[] { "*.txt ; Text", "*.json ; JSON" } };
        d.SetMeta("fd_key", "debugtest");
        AddChild(d); d.PopupCenteredRatio(0.5f);
        return d;
    }
}
