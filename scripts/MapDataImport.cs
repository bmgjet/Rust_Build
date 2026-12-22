using Godot;
using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Map Data ▸ Import…: add your own data blob to the map. You give the field name and the data (a file, or text pasted in —
// optionally already base64); it is stored as the map's MapData { name, data } entry, which a map file's JSON shows as the
// base64 of the data field. By default the name is stored the way other map editors store theirs (encrypted with the
// prefab count, which the save re-encrypts when the count changes), so the entry lists under "Other map editors' data"
// and server plugins that read map editor data find it by its name. An entry with the same name is replaced. Undoable.
// Names the editor writes itself (terrain layers, IO / loot / vending / NPC / vehicle data, building blocks, Rust Build
// data) are refused: those are rebuilt from the editor on save.
public partial class Main
{
    AcceptDialog _miDlg; LineEdit _miName; TextEdit _miText; CheckBox _miB64, _miEnc; Label _miInfo; FileDialog _miFile;
    byte[] _miFileData; string _miFileName;

    static readonly string[] MiReserved = { "vendingdata", "npcspawnpoints", "vehiclespawnpoints", "lootcontainerdata", "ioentitydata", "buildingblocks", "rustbuilddata",
        "oceanpathpoints", "bradleypathpoints", "anchorpaths" };

    void MdImportOpen()
    {
        if (MdSource == null || _world == null) { MdStatus("Open a map first."); return; }
        if (_miDlg == null) MiBuild();
        _miFileData = null; _miFileName = null;
        MiUpdate();
        _miDlg.PopupCentered(new Vector2I(560, 460));
    }

    void MiBuild()
    {
        _miDlg = new AcceptDialog { Title = "Import map data", OkButtonText = "Import", DialogHideOnOk = false };
        _miDlg.AddCancelButton("Cancel");
        var vb = new VBoxContainer(); vb.AddThemeConstantOverride("separation", 6);
        _miDlg.AddChild(vb);
        vb.AddChild(new Label { Text = "Field name (the data entry's name, e.g. what a plugin reads)", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) });
        _miName = new LineEdit { PlaceholderText = "my_plugin_data" };
        _miName.TextChanged += _ => MiUpdate();
        vb.AddChild(_miName);
        var fileRow = new HBoxContainer(); fileRow.AddThemeConstantOverride("separation", 6);
        var pick = new Button { Text = "Choose File…", TooltipText = "Use a file's bytes as the data" };
        pick.Pressed += () =>
        {
            if (_miFile == null)
            {
                _miFile = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Data file" };
                _miFile.Filters = new[] { "* ; Any file" };
                _miFile.FileSelected += f =>
                {
                    try { _miFileData = System.IO.File.ReadAllBytes(f); _miFileName = System.IO.Path.GetFileName(f); if (string.IsNullOrWhiteSpace(_miName.Text)) _miName.Text = System.IO.Path.GetFileNameWithoutExtension(f); }
                    catch (System.Exception ex) { _miFileData = null; _miInfo.Text = "Cannot read the file: " + ex.Message; return; }
                    _miText.Text = ""; MiUpdate();
                };
                AddChild(_miFile);
            }
            _miFile.PopupCenteredRatio(0.7f);
        };
        fileRow.AddChild(pick);
        var clear = new Button { Text = "Clear" };
        clear.Pressed += () => { _miFileData = null; _miFileName = null; _miText.Text = ""; MiUpdate(); };
        fileRow.AddChild(clear);
        fileRow.AddChild(new Label { Text = "or paste the data below", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        vb.AddChild(fileRow);
        _miText = new TextEdit { CustomMinimumSize = new Vector2(520, 160), PlaceholderText = "Paste text (XML, JSON, …) or base64 here", WrapMode = TextEdit.LineWrappingMode.Boundary };
        _miText.TextChanged += () => { if (_miText.Text.Length > 0) { _miFileData = null; _miFileName = null; } MiUpdate(); };
        vb.AddChild(_miText);
        _miB64 = new CheckBox { Text = "The pasted text is base64 (store the bytes it stands for)", TooltipText = "Off: the text itself (UTF-8) is the data. On: the text is decoded from base64 first, e.g. a data field copied from a map's JSON" };
        _miB64.Toggled += _ => MiUpdate();
        vb.AddChild(_miB64);
        _miEnc = new CheckBox { Text = "Store the name like other map editors (encrypted with the prefab count)", ButtonPressed = true, TooltipText = "On: listed under Other map editors' data; plugins that read map editor data by name find it. Off: the name is stored as typed (listed under Unknown data)" };
        _miEnc.Toggled += _ => MiUpdate();
        vb.AddChild(_miEnc);
        _miInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(520, 0) };
        _miInfo.AddThemeColorOverride("font_color", new Color(0.82f, 0.86f, 0.93f));
        vb.AddChild(_miInfo);
        _miDlg.Confirmed += () => { var r = MiImport(); MdStatus(r); if (r.StartsWith("Imported")) _miDlg.Hide(); else _miInfo.Text = r; };
        AddChild(_miDlg);
    }

    // The bytes the data field gets (null + why when there is nothing usable).
    byte[] MiData(out string why)
    {
        why = null;
        if (_miFileData != null) return _miFileData;
        string t = _miText?.Text ?? "";
        if (t.Length == 0) { why = "Choose a file or paste the data."; return null; }
        if (_miB64?.ButtonPressed == true)
        {
            try { return System.Convert.FromBase64String(new string(t.Where(c => !char.IsWhiteSpace(c)).ToArray())); }
            catch { why = "The pasted text is not valid base64."; return null; }
        }
        return System.Text.Encoding.UTF8.GetBytes(t);
    }

    void MiUpdate()
    {
        if (_miInfo == null) return;
        var d = MiData(out var why);
        string name = (_miName.Text ?? "").Trim();
        var sb = new System.Text.StringBuilder();
        if (d == null) sb.Append(why);
        else
        {
            string b64 = System.Convert.ToBase64String(d, 0, System.Math.Min(d.Length, 60));
            sb.Append($"{(_miFileName != null ? _miFileName + ": " : "")}{d.Length:N0} bytes. Data field (base64): {b64}{(d.Length > 60 ? "…" : "")}");
        }
        if (name.Length > 0 && MiExisting(name) != null) sb.Append($"\nThe map already has \"{name}\": importing replaces it.");
        if (MiRefused(name) is { } r) sb.Append("\n" + r);
        _miInfo.Text = sb.ToString();
        _miDlg.GetOkButton().Disabled = d == null || name.Length == 0 || MiRefused(name) != null;
    }

    static string MiRefused(string name)
    {
        string n = name.ToLowerInvariant();
        if (System.Array.IndexOf(MdTerrainNames, n) >= 0) return $"\"{name}\" is the map's own terrain layer: it cannot be replaced here (use the terrain import tools).";
        if (System.Array.IndexOf(MiReserved, n) >= 0) return $"\"{name}\" is written by the editor itself on save (from its own windows), so it cannot be imported.";
        return null;
    }

    MapData MiExisting(string name)
    {
        if (_world?.maps == null) return null;
        foreach (var m in _world.maps)
        {
            if (m == null) continue;
            if (m.name == name) return m;
            if ((m.name?.Length ?? 0) >= 24 && BlobCrypto.DecryptName(m.name, _loadedPrefabCount) == name) return m;
        }
        return null;
    }

    sealed class MiOp : IUndoable
    {
        readonly Main m; readonly MapData added, replaced; readonly int index;
        public string Label => "import map data";
        public MiOp(Main m, MapData added, MapData replaced, int index) { this.m = m; this.added = added; this.replaced = replaced; this.index = index; }
        public void DoUndo() { var l = m._world.maps; int i = l.IndexOf(added); if (i >= 0) { if (replaced != null) l[i] = replaced; else l.RemoveAt(i); } m.MiAfter(); }
        public void DoRedo() { var l = m._world.maps; if (replaced != null) { int i = l.IndexOf(replaced); if (i >= 0) l[i] = added; else l.Add(added); } else l.Insert(System.Math.Min(index, l.Count), added); m.MiAfter(); }
    }

    void MiAfter()
    {
        _mdSaved = null;   // the window shows the open map (with the import), not the last saved copy
        if (_mdWin != null && _mdWin.Visible) MdRefresh(true);
    }

    // Import (also the verifier's entry): adds or replaces the entry. Returns the status line.
    string MiImport()
    {
        string name = (_miName?.Text ?? "").Trim();
        var data = MiData(out var why);
        if (data == null) return why;
        if (name.Length == 0) return "Give the field a name.";
        if (MiRefused(name) is { } r) return r;
        return MiImportData(name, data, _miEnc?.ButtonPressed ?? true);
    }

    string MiImportData(string name, byte[] data, bool encrypt)
    {
        if (_world == null) return "Open a map first.";
        var old = MiExisting(name);
        string stored = encrypt ? BlobCrypto.EncryptName(name, _loadedPrefabCount) : name;
        var md = new MapData { name = stored, data = data };
        int idx;
        if (old != null) { idx = _world.maps.IndexOf(old); _world.maps[idx] = md; }
        else { idx = _world.maps.Count; _world.maps.Add(md); }
        Push(new MiOp(this, md, old, idx));
        MiAfter();
        string key = encrypt ? name : "?" + name;
        if (_mdWin != null && _mdWin.Visible) MdSelectBlob(key);
        return $"Imported \"{name}\" ({data.Length:N0} bytes){(old != null ? ", replacing the old one" : "")}. It is saved with the map (Ctrl+Z undoes).";
    }

}
public partial class Main
{
}
