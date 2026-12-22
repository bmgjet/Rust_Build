using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Mesh Stamp: last used settings kept in the prefs ([stamp]), custom stamps from a 3D model file (.obj / .glb / .gltf)
// or a prefab (the selected one) besides PNG heightmaps, and a Recent list of the custom stamps the user stamped with
// (most recent first, up to 12, thumbnail of the height image, settings per entry, remove, kept across restarts).
// Models and prefabs are turned into a top-down height image (highest surface per cell) and stamped like a PNG,
// sized to their footprint and height when loaded.
public partial class Main
{
    sealed class MeshStampSettings { public string Kind = "image", Src = "", Name = ""; public float Height = 20f, Rot; public int Size = 20; public bool Sub, Fade = true; public long Time; }
    const int MeshStampMax = 12, MeshStampRes = 256;
    readonly List<MeshStampSettings> _meshStampRecent = new();
    string _meshStampKind = "image", _meshStampSrc;        // source of the loaded custom stamp (_stampImg)
    MeshStampSettings _meshStampPending;                            // last custom stamp to reload once the panel is used
    ItemList _meshStampList; Button _meshStampRemove; Label _meshStampEmpty;
    FileDialog _meshStampModelDlg;

    string MeshStampDir => System.IO.Path.Combine(UserDataDir, "stamp_recent");

    // ---------------------------------------------------------------- prefs (EnvFx prefs hook)
    void LoadPrefsStamp(ConfigFile cf)
    {
        _stampShape = Math.Clamp((int)(long)cf.GetValue("stamp", "shape", (long)_stampShape), 0, StampShapeNames.Length - 1);
        _stampHeight = (float)(double)cf.GetValue("stamp", "height", (double)_stampHeight);
        _stampSubtract = (bool)cf.GetValue("stamp", "subtract", _stampSubtract);
        _stampFade = (bool)cf.GetValue("stamp", "fade", _stampFade);
        bool custom = (bool)cf.GetValue("stamp", "custom", false);
        _meshStampRecent.Clear();
        try
        {
            var arr = Json.ParseString((string)cf.GetValue("stamp", "recent", "[]"));
            if (arr.VariantType == Variant.Type.Array)
                foreach (var v in arr.AsGodotArray())
                {
                    if (v.VariantType != Variant.Type.Dictionary) continue;
                    var d = v.AsGodotDictionary();
                    string G(string k, string def) => d.ContainsKey(k) ? d[k].ToString() : def;
                    float F(string k, float def) => d.ContainsKey(k) ? (float)d[k].AsDouble() : def;
                    var e = new MeshStampSettings { Kind = G("kind", "image"), Src = G("src", ""), Name = G("name", ""), Height = F("height", 20f), Rot = F("rot", 0f), Size = (int)F("size", 20f),
                        Sub = G("sub", "false") == "true" || G("sub", "") == "True", Fade = G("fade", "true") != "false" && G("fade", "") != "False", Time = (long)F("time", 0f) };
                    if (e.Src.Length > 0 && _meshStampRecent.Count < MeshStampMax) _meshStampRecent.Add(e);
                }
        }
        catch (Exception ex) { GD.Print("[stamp] recent list: " + ex.Message); }
        _meshStampPending = custom && _meshStampRecent.Count > 0 ? _meshStampRecent[0] : null;
        if (!custom) _stampImgOn = false;
        MeshStampRefresh();
    }

    void SavePrefsStamp(ConfigFile cf)
    {
        cf.SetValue("stamp", "shape", (long)_stampShape);
        cf.SetValue("stamp", "height", (double)_stampHeight);
        cf.SetValue("stamp", "subtract", _stampSubtract);
        cf.SetValue("stamp", "fade", _stampFade);
        cf.SetValue("stamp", "custom", (_stampImgOn && _stampImg != null) || (_meshStampPending != null && _stampImg == null));
        var arr = new Godot.Collections.Array();
        foreach (var e in _meshStampRecent)
            arr.Add(new Godot.Collections.Dictionary { ["kind"] = e.Kind, ["src"] = e.Src, ["name"] = e.Name, ["height"] = e.Height, ["rot"] = e.Rot, ["size"] = e.Size, ["sub"] = e.Sub, ["fade"] = e.Fade, ["time"] = e.Time });
        cf.SetValue("stamp", "recent", Json.Stringify(arr));
    }

    // ---------------------------------------------------------------- UI (BuildTerrainTools3Section hook)
    void MeshStampUi(VBoxContainer stamp)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        var model = new Button { Text = "Load model…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stamp the shape of a 3D model (.obj, .glb or .gltf): its top surface seen from above, at its own size and height" };
        model.Pressed += MeshStampModelDialog;
        var pre = new Button { Text = "Selected prefab", FocusMode = Control.FocusModeEnum.None, TooltipText = "Stamp the shape of the prefab selected on the map (or in the Prefab Library), at its own size and height" };
        pre.Pressed += () =>
        {
            string p = InstAlive(_selected) ? InstPath(_selected) : _placePath;
            if (string.IsNullOrEmpty(p)) { Notify("Select a prefab on the map or in the Prefab Library first.", LogWarn); return; }
            string err = MeshStampPrefab(p, true);
            if (err != null) Notify(err, LogWarn);
        };
        row.AddChild(model); row.AddChild(pre);
        stamp.AddChild(row);
        var hr = new HBoxContainer();
        var hl = new Label { Text = "RECENT STAMPS", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        hl.AddThemeFontSizeOverride("font_size", 12);
        hl.AddThemeColorOverride("font_color", new Color(0.65f, 0.75f, 0.9f));
        _meshStampRemove = new Button { Text = "Remove", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Remove the chosen stamp from the list (right-click an entry does the same)" };
        _meshStampRemove.Pressed += () => { var s = _meshStampList.GetSelectedItems(); if (s.Length > 0) MeshStampRemoveAt(s[0]); };
        hr.AddChild(hl); hr.AddChild(_meshStampRemove);
        stamp.AddChild(hr);
        _meshStampEmpty = new Label { Text = "Custom stamps you stamp with (PNG, models, prefabs) are listed here.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(320, 0) };
        _meshStampEmpty.AddThemeColorOverride("font_color", new Color(0.6f, 0.62f, 0.66f));
        stamp.AddChild(_meshStampEmpty);
        _meshStampList = new ItemList { Name = "StampRecent", IconMode = ItemList.IconModeEnum.Top, MaxColumns = 4, SameColumnWidth = true, FixedColumnWidth = 74, FixedIconSize = new Vector2I(56, 56),
            AutoHeight = true, MaxTextLines = 2, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, FocusMode = Control.FocusModeEnum.None, AllowRmbSelect = true, CustomMinimumSize = new Vector2(320, 0) };
        _meshStampList.AddThemeFontSizeOverride("font_size", 11);
        _meshStampList.ItemClicked += (idx, pos, btn) =>
        {
            if (btn == (long)MouseButton.Right) { MeshStampRemoveAt((int)idx); return; }
            if (btn == (long)MouseButton.Left) MeshStampUse((int)idx);
        };
        _meshStampList.ItemSelected += _ => { if (_meshStampRemove != null) _meshStampRemove.Disabled = false; };
        stamp.AddChild(_meshStampList);
        MeshStampRefresh();
    }

    // SyncTerrainTools3 hook: reload the last custom stamp the first time the stamp options are shown.
    void MeshStampSync()
    {
        if (_meshStampPending == null || _sculptOp != 15 || _stampImg != null) return;
        var e = _meshStampPending; _meshStampPending = null;
        string err = MeshStampLoad(e, false);
        if (err != null) GD.Print("[stamp] last stamp not reloaded: " + err);
    }

    void MeshStampRefresh()
    {
        if (_meshStampList == null || !GodotObject.IsInstanceValid(_meshStampList)) return;
        _meshStampList.Clear();
        foreach (var e in _meshStampRecent)
        {
            var tex = MeshStampThumb(e);
            int i = tex != null ? _meshStampList.AddItem(e.Name, tex) : _meshStampList.AddItem(e.Name);
            string kind = e.Kind == "prefab" ? "Prefab" : e.Kind == "model" ? "3D model" : "PNG heightmap";
            _meshStampList.SetItemTooltip(i, $"{e.Name}\n{kind}: {e.Src}\nHeight {e.Height:0.#} m · size {e.Size} · rotation {e.Rot:0}°{(e.Sub ? " · subtract" : "")}\nClick to stamp with it again (with these settings). Right-click removes it.");
        }
        _meshStampList.Visible = _meshStampRecent.Count > 0;
        if (_meshStampEmpty != null) _meshStampEmpty.Visible = _meshStampRecent.Count == 0;
        if (_meshStampRemove != null) _meshStampRemove.Disabled = true;
    }

    string MeshStampKey(MeshStampSettings e) => $"{e.Kind}|{e.Src}".ToLowerInvariant();
    string MeshStampThumbPath(MeshStampSettings e) => System.IO.Path.Combine(MeshStampDir, $"{(uint)MeshStampKey(e).GetHashCode():x8}.png");

    Texture2D MeshStampThumb(MeshStampSettings e)
    {
        try
        {
            string p = MeshStampThumbPath(e);
            if (!System.IO.File.Exists(p)) return null;
            var img = Image.LoadFromFile(p);
            return img == null ? null : ImageTexture.CreateFromImage(img);
        }
        catch { return null; }
    }

    // StampImageAt hook: a custom stamp was stamped → to the top of the Recent list (with the settings used).
    void MeshStampUsed()
    {
        if (_stampImg == null || string.IsNullOrEmpty(_stampImgPath)) return;
        if (_meshStampSrc != _stampImgPath) { _meshStampKind = "image"; _meshStampSrc = _stampImgPath; }   // loaded with Load PNG…
        if (_meshStampKind != "prefab" && !System.IO.File.Exists(_meshStampSrc)) return;   // temporary files
        var e = new MeshStampSettings { Kind = _meshStampKind, Src = _meshStampSrc, Height = _stampHeight, Rot = _brushRotation, Size = _sculptSizeTex, Sub = _stampSubtract, Fade = _stampFade, Time = (long)Time.GetUnixTimeFromSystem() };
        e.Name = e.Kind == "prefab" ? System.IO.Path.GetFileNameWithoutExtension(e.Src) : System.IO.Path.GetFileName(e.Src);
        string key = MeshStampKey(e);
        _meshStampRecent.RemoveAll(x => MeshStampKey(x) == key);
        _meshStampRecent.Insert(0, e);
        while (_meshStampRecent.Count > MeshStampMax)
        {
            var old = _meshStampRecent[^1]; _meshStampRecent.RemoveAt(_meshStampRecent.Count - 1);
            try { System.IO.File.Delete(MeshStampThumbPath(old)); } catch { }
        }
        MeshStampSaveThumb(e);
        MeshStampRefresh();
        SavePrefs();
    }

    void MeshStampSaveThumb(MeshStampSettings e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(MeshStampDir);
            const int T = 64;
            var img = Image.CreateEmpty(T, T, false, Image.Format.Rgb8);
            for (int y = 0; y < T; y++)
                for (int x = 0; x < T; x++)
                {
                    float v = StampImgSample(x / (float)(T - 1), y / (float)(T - 1));
                    img.SetPixel(x, y, new Color(0.1f + 0.85f * v, 0.14f + 0.8f * v, 0.18f + 0.7f * v));
                }
            img.SavePng(MeshStampThumbPath(e));
        }
        catch (Exception ex) { GD.Print("[stamp] thumbnail: " + ex.Message); }
    }

    void MeshStampRemoveAt(int i)
    {
        if (i < 0 || i >= _meshStampRecent.Count) return;
        var e = _meshStampRecent[i];
        _meshStampRecent.RemoveAt(i);
        try { System.IO.File.Delete(MeshStampThumbPath(e)); } catch { }
        MeshStampRefresh();
        SavePrefs();
        Notify($"Removed {e.Name} from the recent stamps.");
    }

    public string MeshStampUse(int i)
    {
        if (i < 0 || i >= _meshStampRecent.Count) return "no entry";
        var e = _meshStampRecent[i];
        string err = MeshStampLoad(e, true);
        if (err != null) { Notify(err + " (right-click the entry to remove it)", LogWarn); return err; }
        return null;
    }

    // Load a recent entry and its settings.
    string MeshStampLoad(MeshStampSettings e, bool select)
    {
        string err = e.Kind switch
        {
            "prefab" => MeshStampPrefab(e.Src, false),
            "model" => MeshStampModel(e.Src, false),
            _ => System.IO.File.Exists(e.Src) ? LoadStampPng(e.Src) : $"{e.Name}: file not found",
        };
        if (err != null) return err;
        _meshStampKind = e.Kind; _meshStampSrc = e.Src;
        _stampHeight = e.Height; _brushRotation = e.Rot; _stampSubtract = e.Sub; _stampFade = e.Fade;
        MeshStampSetSize(e.Size);
        if (select) { _sculptOp = 15; }
        MeshStampSyncPanel();
        return null;
    }

    void MeshStampSetSize(int tex)
    {
        tex = Math.Clamp(tex, 1, MaxBrushTex);
        _sculptSizeTex = tex; ApplySculptSize();
        bool was = _panelSync; _panelSync = true;
        if (_ttSize != null) _ttSize.SetValueNoSignal(tex);
        if (_ttSizeBox != null) _ttSizeBox.SetValueNoSignal(tex);
        if (_ttRot != null) _ttRot.SetValueNoSignal(_brushRotation);
        if (_ttRotBox != null) _ttRotBox.SetValueNoSignal(_brushRotation);
        _panelSync = was;
    }

    void MeshStampSyncPanel() { if (_ttPanel != null) SyncTerrainPanels(); else SyncTerrainTools3(); }

    // ---------------------------------------------------------------- models and prefabs → height image
    void MeshStampModelDialog()
    {
        if (_meshStampModelDlg == null)
        {
            _meshStampModelDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Stamp a 3D model", OkButtonText = "Load" };
            _meshStampModelDlg.AddFilter("*.obj, *.glb, *.gltf", "3D model");
            _meshStampModelDlg.FileSelected += f => { _meshStampModelDlg.Hide(); string err = MeshStampModel(f, true); if (err != null) Notify(err, LogWarn); };
            AddChild(_meshStampModelDlg);
        }
        _meshStampModelDlg.PopupCenteredRatio(0.7f);
    }

    public string MeshStampModel(string path, bool fit)
    {
        if (!System.IO.File.Exists(path)) return $"{System.IO.Path.GetFileName(path)}: file not found";
        List<Vector3> tris;
        try { tris = path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ? MeshStampObj(path) : MeshStampGltf(path); }
        catch (Exception ex) { return $"{System.IO.Path.GetFileName(path)}: {ex.Message}"; }
        string err = MeshStampFromTris(tris, path, fit);
        if (err == null) { _meshStampKind = "model"; _meshStampSrc = path; MeshStampSyncPanel(); }
        return err;
    }

    public string MeshStampPrefab(string path, bool fit)
    {
        if (bundles == null) return "The game files are not loaded yet.";
        var n = PiBuildModel(path, Transform3D.Identity);
        if (n == null) return $"{System.IO.Path.GetFileName(path)}: prefab not found";
        var tris = new List<Vector3>();
        try
        {
            foreach (var mi in n.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly || mi.VisibilityRangeBegin > 0f || IsOverlayMesh(mi) || mi.Name.ToString().EndsWith("_HLOD")) continue;
                bool hidden = false; var xf = Transform3D.Identity;
                for (Node q = mi; q != null && q != n; q = q.GetParent()) { if (q is Node3D q3) { if (!q3.Visible) hidden = true; xf = q3.Transform * xf; } }
                if (hidden) continue;
                foreach (var f in mi.Mesh.GetFaces()) tris.Add(xf * f);
            }
        }
        finally { n.Free(); }
        string err = MeshStampFromTris(tris, path, fit);
        if (err == null) { _meshStampKind = "prefab"; _meshStampSrc = path; MeshStampSyncPanel(); }
        return err;
    }

    static List<Vector3> MeshStampObj(string path)
    {
        var v = new List<Vector3>(); var tris = new List<Vector3>();
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var raw in System.IO.File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("v "))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4) v.Add(new Vector3(float.Parse(p[1], ci), float.Parse(p[2], ci), float.Parse(p[3], ci)));
            }
            else if (line.StartsWith("f "))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var ix = new List<int>();
                for (int k = 1; k < p.Length; k++)
                {
                    int s = p[k].IndexOf('/');
                    if (!int.TryParse(s < 0 ? p[k] : p[k].Substring(0, s), out int i)) continue;
                    ix.Add(i < 0 ? v.Count + i : i - 1);
                }
                for (int k = 1; k + 1 < ix.Count; k++)
                {
                    if (ix[0] < 0 || ix[k] < 0 || ix[k + 1] < 0 || ix[0] >= v.Count || ix[k] >= v.Count || ix[k + 1] >= v.Count) continue;
                    tris.Add(v[ix[0]]); tris.Add(v[ix[k]]); tris.Add(v[ix[k + 1]]);
                }
            }
        }
        return tris;
    }

    static List<Vector3> MeshStampGltf(string path)
    {
        var doc = new GltfDocument(); var st = new GltfState();
        if (doc.AppendFromFile(path, st) != Error.Ok) throw new Exception("could not read the model");
        var root = doc.GenerateScene(st) as Node;
        if (root == null) throw new Exception("the model has no meshes");
        var tris = new List<Vector3>();
        try
        {
            foreach (var mi in root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mi.Mesh == null) continue;
                var xf = Transform3D.Identity;
                for (Node q = mi; q != null; q = q.GetParent()) if (q is Node3D q3) xf = q3.Transform * xf;
                foreach (var f in mi.Mesh.GetFaces()) tris.Add(xf * f);
            }
        }
        finally { root.Free(); }
        return tris;
    }

    // Top-down height image: highest surface per cell over the square footprint; image top = north (−Z).
    string MeshStampFromTris(List<Vector3> tris, string src, bool fit)
    {
        if (tris == null || tris.Count < 3) return $"{System.IO.Path.GetFileName(src)}: no surfaces to stamp";
        Vector3 lo = tris[0], hi = tris[0];
        foreach (var p in tris) { lo = lo.Min(p); hi = hi.Max(p); }
        float side = Mathf.Max(hi.X - lo.X, hi.Z - lo.Z), hgt = hi.Y - lo.Y;
        if (side < 0.05f || hgt < 0.01f) return $"{System.IO.Path.GetFileName(src)}: the shape is flat or tiny";
        int N = MeshStampRes;
        float cx = (lo.X + hi.X) * 0.5f, cz = (lo.Z + hi.Z) * 0.5f, x0 = cx - side * 0.5f, z0 = cz - side * 0.5f, cell = side / (N - 1);
        var top = new float[N * N];
        Array.Fill(top, float.NegativeInfinity);
        for (int t = 0; t + 2 < tris.Count; t += 3)
        {
            Vector3 a = tris[t], b = tris[t + 1], c = tris[t + 2];
            float ax = (a.X - x0) / cell, az = (a.Z - z0) / cell, bx = (b.X - x0) / cell, bz = (b.Z - z0) / cell, qx = (c.X - x0) / cell, qz = (c.Z - z0) / cell;
            float den = (bz - qz) * (ax - qx) + (qx - bx) * (az - qz);
            int minx = Math.Max(0, (int)Mathf.Floor(Mathf.Min(ax, Mathf.Min(bx, qx)))), maxx = Math.Min(N - 1, (int)Mathf.Ceil(Mathf.Max(ax, Mathf.Max(bx, qx))));
            int minz = Math.Max(0, (int)Mathf.Floor(Mathf.Min(az, Mathf.Min(bz, qz)))), maxz = Math.Min(N - 1, (int)Mathf.Ceil(Mathf.Max(az, Mathf.Max(bz, qz))));
            if (Mathf.Abs(den) < 1e-9f)
            {   // seen edge-on: its highest point on the cells it covers
                float m = Mathf.Max(a.Y, Mathf.Max(b.Y, c.Y));
                for (int z = minz; z <= maxz; z++) for (int x = minx; x <= maxx; x++)
                    if (Mathf.Abs(x - ax) + Mathf.Abs(z - az) < 1.5f || Mathf.Abs(x - bx) + Mathf.Abs(z - bz) < 1.5f || Mathf.Abs(x - qx) + Mathf.Abs(z - qz) < 1.5f) top[z * N + x] = Mathf.Max(top[z * N + x], m);
                continue;
            }
            for (int z = minz; z <= maxz; z++)
                for (int x = minx; x <= maxx; x++)
                {
                    float w1 = ((bz - qz) * (x - qx) + (qx - bx) * (z - qz)) / den, w2 = ((qz - az) * (x - qx) + (ax - qx) * (z - qz)) / den, w3 = 1f - w1 - w2;
                    const float e = -0.02f;
                    if (w1 < e || w2 < e || w3 < e) continue;
                    float y = w1 * a.Y + w2 * b.Y + w3 * c.Y;
                    if (y > top[z * N + x]) top[z * N + x] = y;
                }
        }
        var f = new float[N * N];
        for (int k = 0; k < f.Length; k++) f[k] = float.IsNegativeInfinity(top[k]) ? 0f : Mathf.Clamp((top[k] - lo.Y) / hgt, 0f, 1f);
        _stampImg = f; _stampImgW = N; _stampImgH = N; _stampImgPath = src; _stampImgOn = true;
        if (fit)
        {
            _stampHeight = Mathf.Clamp(Mathf.Snapped(hgt, 0.5f), 0.5f, 500f);
            _brushRotation = 0f;
            MeshStampSetSize((int)Mathf.Round(side / HeightTexel));
        }
        string s = $"stamp: {System.IO.Path.GetFileName(src)} ({side:0.#} × {hgt:0.#} m)";
        GD.Print("[stamp] " + s + $", {tris.Count / 3} triangles");
        if (_status != null) _status.Text = s;
        return null;
    }
}
