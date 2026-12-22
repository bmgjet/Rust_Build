using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Map password (standard map data, compatible map editors read it). Kept in the entity blob named AES("mappassword",
// prefabs.Count) (BlobCrypto), payload = ASCII(ROT13(password)): letters rotated by 13, digits and other ASCII kept,
// non-ASCII becomes '?' (the load dialog compares the typed text with ROT13 of the stored string). Opening a protected
// map asks for it first (wrong = keep asking, Cancel = the map is not loaded). The password is only known after the user
// typed it; File > Map Password… then shows it and can set, change or remove it (written on the next save).
public partial class Main
{
    const string PasswordBlobId = "mappassword";
    string _mapPassword;                  // unlocked / set password of the open map (null = none)
    bool _mapPasswordLocked;              // world built without its password being entered (internal reloads only): blob kept as is
    WorldData _pwGateWorld; string _pwGatePath, _pwGatePw; uint _pwGateVer; long _pwGateTs;   // file read + unlocked by the gate
    WorldData _pwBuildWorld; string _pwBuildPw;                                             // world handed to BuildWorldAsync with its password
    readonly Dictionary<string, string> _pwMergeUnlocked = new(System.StringComparer.OrdinalIgnoreCase);   // merge sources unlocked this session

    static string Rot13(string s) => new string(s.Select(c => c >= 'a' && c <= 'z' ? (char)((c - 'a' + 13) % 26 + 'a')
                                                         : c >= 'A' && c <= 'Z' ? (char)((c - 'A' + 13) % 26 + 'A') : c).ToArray());
    static byte[] EncodeMapPassword(string pw) => System.Text.Encoding.ASCII.GetBytes(Rot13(pw ?? ""));
    static string DecodeMapPassword(byte[] data) => data == null ? null : Rot13(System.Text.Encoding.ASCII.GetString(data));
    static bool ValidPasswordText(string pw) => !string.IsNullOrEmpty(pw) && pw.All(c => c >= 32 && c <= 126);

    static MapData FindPasswordBlob(WorldData w)
    {
        if (w?.maps == null) return null;
        int n = w.prefabs?.Count ?? 0;
        return w.maps.FirstOrDefault(m => m.data != null && !string.IsNullOrEmpty(m.name) && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, n) == PasswordBlobId);
    }
    static string WorldPassword(WorldData w) { var s = DecodeMapPassword(FindPasswordBlob(w)?.data); return string.IsNullOrEmpty(s) ? null : s; }
    static bool SamePath(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try { return string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), System.StringComparison.OrdinalIgnoreCase); } catch { return a == b; }
    }

    // Hook (ReloadMapAsync, first line): read the map, ask for its password when it has one. false = do not load.
    async Task<bool> MapPasswordGateAsync(string path)
    {
        _pwGateWorld = null;
        if (IsScenePath(path)) return await SceneGateAsync(path);   // SceneImport.cs
        WorldData w = null; uint ver = 0; long ts = 0;
        bool loadingShown = _loadLayer != null && _loadLayer.Visible;
        if (!loadingShown) ShowLoading("Reading map file…", System.IO.Path.GetFileName(path));
        try { w = await Task.Run(() => WorldFile.Load(path, out ver, out ts)); }
        catch { if (!loadingShown) HideLoading(); return true; }   // unreadable: the normal load path reports it
        string pw = WorldPassword(w);
        if (pw != null && !CoopTrustedLoad(path) && !(pw == _mapPassword && !_mapPasswordLocked && SamePath(path, MapFile)))   // reloading the unlocked open map does not ask again; co-op session copies: CoopItems.cs
        {
            if (!loadingShown) HideLoading();
            string fh = await PwRemHashAsync(path);   // MapPasswordRemember.cs
            bool remembered = MapPasswordRemembered(fh);
            if (remembered) GD.Print($"[password] '{System.IO.Path.GetFileName(path)}' remembered on this PC: opened without asking");
            bool ok = remembered || await AskMapPasswordAsync(System.IO.Path.GetFileName(path), pw, fh);
            _pwRememberOpen = ok && (remembered || MapPasswordRemembered(fh));
            if (!ok)
            {
                GD.Print($"[password] '{System.IO.Path.GetFileName(path)}' not opened (password not entered)");
                if (_coopClient && _coopLoading) CoopStop("map password not entered");
                return false;
            }
            if (!loadingShown) ShowLoading("Loading map…", System.IO.Path.GetFileName(path));
        }
        else if (!loadingShown) HideLoading();
        if (!await PdGateAsync(w, path, loadingShown, pw)) return false;   // ProtectedData.cs: protected prefab / entity data asks for its own password
        _pwGateWorld = w; _pwGatePath = path; _pwGatePw = pw; _pwGateVer = ver; _pwGateTs = ts;
        return true;
    }

    // Hook (LoadAndBuildMapAsync, replaces WorldFile.Load): the world the gate read, or a fresh read that must not be protected.
    WorldData LoadMapFileChecked(string path, out uint ver, out long ts)
    {
        WorldData w; string pw;
        if (_pwGateWorld != null && _pwGatePath == path) { w = _pwGateWorld; ver = _pwGateVer; ts = _pwGateTs; pw = _pwGatePw; }
        else
        {
            w = IsScenePath(path) ? SceneLoadSync(path, out ver, out ts) : WorldFile.Load(path, out ver, out ts);   // SceneImport.cs
            pw = WorldPassword(w);
            if (pw != null && !(pw == _mapPassword && !_mapPasswordLocked && SamePath(path, MapFile)))
                throw new System.IO.InvalidDataException("the map is password protected (open it from File > Open Map to enter the password)");
        }
        _pwGateWorld = null;
        _pwBuildWorld = w; _pwBuildPw = pw;
        return w;
    }

    // Hook (BuildWorldAsync start): password state of the world being built.
    void MapPasswordOnBuild(WorldData w)
    {
        if (ReferenceEquals(w, _pwBuildWorld)) { _mapPassword = _pwBuildPw; _mapPasswordLocked = false; }
        else
        {
            string pw = WorldPassword(w);   // generated worlds have none; internal reloads (rotate…) carry the open map's own blob
            if (pw == null) { _mapPassword = null; _mapPasswordLocked = false; }
            else if (pw != _mapPassword || _mapPasswordLocked) { _mapPassword = null; _mapPasswordLocked = true; }
        }
        _pwBuildWorld = null; _pwBuildPw = null;
        PdOnBuild(w);   // ProtectedData.cs
        if (_pwWin != null) { _pwMsg.Text = ""; _pwNew.Text = ""; _pwConfirm.Text = ""; RefreshMapPasswordWindow(); }   // another map: no stale message
    }

    // Hook (SaveTo, after blob names are re-encrypted for finalCount): write / drop the password blob.
    List<MapData> WriteMapPasswordBlob(List<MapData> maps, int count)
    {
        if (_mapPasswordLocked) return maps;   // never unlocked here: keep what the file had
        var outMaps = maps.Where(m => !(m.data != null && !string.IsNullOrEmpty(m.name) && m.name.Length >= 24 && BlobCrypto.DecryptName(m.name, count) == PasswordBlobId)).ToList();
        if (!string.IsNullOrEmpty(_mapPassword)) outMaps.Add(new MapData { name = BlobCrypto.EncryptName(PasswordBlobId, count), data = EncodeMapPassword(_mapPassword) });
        return outMaps;
    }

    // Hook (MergeMapRegion after reading the source): a protected source must have been unlocked first.
    bool MergeSourceAllowed(string path, WorldData src)
    {
        string pw = WorldPassword(src);
        if (pw == null) return true;
        if (SamePath(path, MapFile) && pw == _mapPassword && !_mapPasswordLocked) return true;
        if (_pwMergeUnlocked.TryGetValue(System.IO.Path.GetFullPath(path), out var u) && u == pw) return true;
        GD.Print($"[merge] '{System.IO.Path.GetFileName(path)}' is password protected — not merged");
        return false;
    }

    // Hook (merge panel button): ask for a protected source's password, then merge.
    async void MergeWithPasswordAsync(MergeSettings st)
    {
        string path = st.sourcePath;
        WorldData src = null;
        try { src = await Task.Run(() => WorldFile.Load(path, out _, out _)); } catch { }
        string pw = src != null ? WorldPassword(src) : null;
        src = null;
        if (pw != null && !(SamePath(path, MapFile) && pw == _mapPassword && !_mapPasswordLocked))
        {
            string full = System.IO.Path.GetFullPath(path);
            if (!(_pwMergeUnlocked.TryGetValue(full, out var u) && u == pw))
            {
                string fh = await PwRemHashAsync(path);   // MapPasswordRemember.cs
                if (!MapPasswordRemembered(fh) && !await AskMapPasswordAsync(System.IO.Path.GetFileName(path), pw, fh)) { GD.Print("[merge] cancelled (password not entered)"); return; }
                _pwMergeUnlocked[full] = pw;
            }
        }
        MergeMapRegion(st);
    }

    // ---------------------------------------------------------------- password prompt (modal)
    CanvasLayer _pwPromptLayer; LineEdit _pwPromptEdit; Label _pwPromptInvalid, _pwPromptTitle; TaskCompletionSource<bool> _pwPromptTcs; string _pwPromptWant; System.Func<string, bool> _pwPromptCheck;

    // rememberHash: SHA-256 of the map file; shows "Remember password on this PC" (MapPasswordRemember.cs), null = hidden
    Task<bool> AskMapPasswordAsync(string fileName, string want, string rememberHash = null)
    {
        _pwPromptTcs?.TrySetResult(false);
        if (_pwPromptLayer == null) BuildPasswordPrompt();
        _pwPromptWant = want; _pwPromptCheck = null;
        _pwPromptHash = rememberHash;
        _pwPromptRemember.Visible = rememberHash != null; _pwPromptRemember.ButtonPressed = false;
        _pwPromptTitle.Text = $"\"{fileName}\" is protected with a map password.\nEnter the password to open it.";
        _pwPromptEdit.Text = "";
        _pwPromptInvalid.Visible = false;
        _pwPromptLayer.Visible = true;
        _pwPromptEdit.CallDeferred(Control.MethodName.GrabFocus);
        _pwPromptTcs = new TaskCompletionSource<bool>();
        return _pwPromptTcs.Task;
    }

    // Same prompt, for a password the editor cannot read back: `check` says whether the typed text is right.
    Task<bool> AskPasswordCheckedAsync(string title, System.Func<string, bool> check)
    {
        var t = AskMapPasswordAsync("", null);
        _pwPromptCheck = check;
        _pwPromptTitle.Text = title;
        return t;
    }

    void BuildPasswordPrompt()
    {
        _pwPromptLayer = new CanvasLayer { Name = "MapPasswordPrompt", Layer = 12, Visible = false };   // above start screen (9), loading (10), notices (11)
        AddChild(_pwPromptLayer);
        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.55f), MouseFilter = Control.MouseFilterEnum.Stop };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _pwPromptLayer.AddChild(dim);
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _pwPromptLayer.AddChild(center);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(420, 0) };
        var sb = new StyleBoxFlat { BgColor = new Color(0.12f, 0.13f, 0.15f), BorderColor = new Color(0.45f, 0.55f, 0.7f), ContentMarginLeft = 16, ContentMarginRight = 16, ContentMarginTop = 12, ContentMarginBottom = 12 };
        sb.SetBorderWidthAll(1); sb.SetCornerRadiusAll(4);
        panel.AddThemeStyleboxOverride("panel", sb);
        center.AddChild(panel);
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 8);
        panel.AddChild(v);
        var head = new Label { Text = "Map Password" };
        head.AddThemeFontSizeOverride("font_size", 16);
        v.AddChild(head);
        _pwPromptTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(388, 0) };
        v.AddChild(_pwPromptTitle);
        _pwPromptEdit = new LineEdit { Secret = true, PlaceholderText = "Password" };
        _pwPromptEdit.TextSubmitted += _ => SubmitPasswordPrompt();
        v.AddChild(_pwPromptEdit);
        var show = new CheckBox { Text = "Show characters" };
        show.Toggled += on => _pwPromptEdit.Secret = !on;
        v.AddChild(show);
        PwRemBuild(v);   // MapPasswordRemember.cs
        _pwPromptInvalid = new Label { Text = "Wrong password.", Visible = false };
        _pwPromptInvalid.AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.4f));
        v.AddChild(_pwPromptInvalid);
        var hb = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        var ok = new Button { Text = "Open", CustomMinimumSize = new Vector2(90, 0) };
        ok.Pressed += SubmitPasswordPrompt;
        var cancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(90, 0) };
        cancel.Pressed += () => ClosePasswordPrompt(false);
        hb.AddChild(ok); hb.AddChild(cancel);
        v.AddChild(hb);
    }

    void SubmitPasswordPrompt()
    {
        if (_pwPromptTcs == null) return;
        if (_pwPromptCheck != null ? _pwPromptCheck(_pwPromptEdit.Text) : _pwPromptEdit.Text == _pwPromptWant)
        {
            if (_pwPromptHash != null && _pwPromptRemember.ButtonPressed) MapPasswordRemember(_pwPromptHash);   // MapPasswordRemember.cs
            ClosePasswordPrompt(true); return;
        }
        _pwPromptInvalid.Visible = true;
        _pwPromptEdit.SelectAll();
        GD.Print("[password] wrong password");
    }

    void ClosePasswordPrompt(bool ok)
    {
        _pwPromptLayer.Visible = false;
        _pwPromptEdit.Text = "";
        _pwPromptWant = null; _pwPromptCheck = null; _pwPromptHash = null;
        var t = _pwPromptTcs; _pwPromptTcs = null;
        t?.TrySetResult(ok);
    }


    // ---------------------------------------------------------------- File > Map Password… window
    const bool MapPasswordEditable = true;
    PanelContainer _pwWin; Label _pwStatus, _pwMsg; LineEdit _pwNew, _pwConfirm; Button _pwSetBtn, _pwRemoveBtn;

    void OpenMapPasswordWindow()
    {
        if (_pwWin == null) BuildMapPasswordWindow();
        RefreshMapPasswordWindow();
        _pwMsg.Text = "";
        _pwNew.Text = ""; _pwConfirm.Text = "";
        _pwWin.Visible = true;
        _pwWin.MoveToFront();
    }

    void BuildMapPasswordWindow()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _pwWin = new PanelContainer { Name = "MapPassword", Position = new Vector2(vs.X * 0.5f - 170, 120), CustomMinimumSize = new Vector2(340, 0), Visible = false };
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 6);
        _pwStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        v.AddChild(_pwStatus);
        _pwNew = new LineEdit { PlaceholderText = "New password", Secret = true };
        _pwConfirm = new LineEdit { PlaceholderText = "Repeat new password", Secret = true };
        _pwConfirm.TextSubmitted += _ => SetMapPasswordFromWindow();
        v.AddChild(_pwNew); v.AddChild(_pwConfirm);
        var show = new CheckBox { Text = "Show characters" };
        show.Toggled += on => { _pwNew.Secret = !on; _pwConfirm.Secret = !on; };
        v.AddChild(show);
        var hb = new HBoxContainer();
        _pwSetBtn = new Button { Text = "Set Password", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _pwSetBtn.Pressed += SetMapPasswordFromWindow;
        _pwRemoveBtn = new Button { Text = "Remove Password", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _pwRemoveBtn.Pressed += RemoveMapPasswordFromWindow;
        hb.AddChild(_pwSetBtn); hb.AddChild(_pwRemoveBtn);
        v.AddChild(hb);
        foreach (var c in new Control[] { _pwNew, _pwConfirm, show, hb }) c.Visible = MapPasswordEditable;
        _pwMsg = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        v.AddChild(_pwMsg);
        const string noteText = "Standard map password: compatible map editors ask for it before opening the map. Saved with the map on the next save (letters, digits and ASCII symbols).";
        var note = new Label { Name = "EditionNote", Text = noteText, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0), Modulate = new Color(1, 1, 1, 0.6f) };
        v.AddChild(note);
        PwRemWindowRow(v);   // MapPasswordRemember.cs: forget remembered map files
        PdBuildPasswordSection(v);   // ProtectedData.cs: protected prefab / entity data
        _pwWin.AddChild(v);
        MakeFloating(_pwWin, "Map Password", 340, 0);
    }

    void RefreshMapPasswordWindow()
    {
        if (_pwWin == null) return;
        bool map = _world != null, editable = MapPasswordEditable && map && !_mapPasswordLocked && !_coopClient;
        _pwStatus.Text = !map ? "No map is open."
            : _coopClient ? "Only the co-op host saves the map, so only the host can change its password."
            : _mapPasswordLocked ? "This map has a password that was not entered in this session. Reopen the map (File > Open Map) to unlock it."
            : _mapPassword == null ? "This map has no password."
            : $"Current password: {_mapPassword}";
        _pwSetBtn.Text = _mapPassword == null ? "Set Password" : "Change Password";
        _pwSetBtn.Disabled = !editable; _pwNew.Editable = editable; _pwConfirm.Editable = editable;
        _pwRemoveBtn.Disabled = !editable || _mapPassword == null;
        PdRefreshPasswordSection();   // ProtectedData.cs
    }

    void SetMapPasswordFromWindow()
    {
        if (_world == null || _mapPasswordLocked || _coopClient) return;
        string a = _pwNew.Text, b = _pwConfirm.Text;
        if (string.IsNullOrEmpty(a)) { _pwMsg.Text = "Type the new password."; return; }
        if (!ValidPasswordText(a)) { _pwMsg.Text = "Use letters, digits and ASCII symbols only (map files store the password as ASCII)."; return; }
        if (a != b) { _pwMsg.Text = "The two passwords do not match."; return; }
        bool changed = _mapPassword != null;
        _mapPassword = a;
        _pwNew.Text = ""; _pwConfirm.Text = "";
        _pwMsg.Text = (changed ? "Password changed." : "Password set.") + " Save the map to keep it.";
        GD.Print($"[password] {(changed ? "changed" : "set")} (saved with the map on the next save)");
        RefreshMapPasswordWindow();
    }

    void RemoveMapPasswordFromWindow()
    {
        if (_world == null || _mapPasswordLocked || _coopClient || _mapPassword == null) return;
        _mapPassword = null;
        _pwMsg.Text = "Password removed. Save the map to keep the change.";
        GD.Print("[password] removed (on the next save)");
        RefreshMapPasswordWindow();
    }

}
