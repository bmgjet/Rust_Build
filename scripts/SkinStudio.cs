using Godot;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Linq;
using ASMMat = AssetStudio.Material;
using GameObject = AssetStudio.GameObject;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using Texture2D = Godot.Texture2D;
using Image = Godot.Image;
using Material = Godot.Material;
using Sprite = AssetStudio.Sprite;

namespace RustBuild;

// Skin Editor mode. Start screen tile / Tools ▸ Skin Editor (Items)…:
//  - like the game's skin screen: the items by category (Weapon, Construction, Items, Attire, Tool, …) with their icons, the
//    item's model turning in the middle (drag = turn, wheel = zoom), and its skins on the right — Default, every approved skin
//    the client ships (ItemDefinition.skins → ItemSkin: the Skinnable's materials swapped like Skin.Apply), any Steam Workshop
//    skin by ID (its Workshop picture and name; the game downloads the model's textures, so the model shows the default look),
//  - fully custom skins: a picture of your own on any of the model's materials, seen on the model at once, and Save Workshop
//    Folder… writes a Rust Workshop item (manifest.txt Version 3 with the item's ItemType and one group per Skinnable group,
//    _MainTex<n>.png, icon.png) for the game's Workshop uploader,
//  - Sprays, Wallpapers & Icons… opens the picture editor (SkinEditor.cs) for sprays / wallpapers / item icons.
public partial class Main
{
    sealed class SsItem
    {
        public int Id, Cat; public string Short, Name, ItemPath, Model;
        public readonly List<(ulong id, string name, string asset)> Skins = new();
    }
    static readonly string[] SsCatNames = { "Weapon", "Construction", "Items", "Resources", "Attire", "Tool", "Medical", "Food", "Ammunition", "Traps", "Misc", "All", "Common", "Component", "Search", "Favourite", "Electrical", "Fun" };
    List<SsItem> _stItems; string _stWhy = "";
    PanelContainer _stWin; ItemList _stList, _stSkins; LineEdit _stSearch, _stWs; OptionButton _stCat, _stMat; Label _stTitle, _stInfo, _stNote;
    SubViewport _stVp; Node3D _stTurn, _stModel; Camera3D _stCam; SubViewportContainer _stBox;
    SsItem _stSel; ulong _stSkin; float _stYaw = 30f, _stPitch = -12f, _stDist = 1f, _stFit = 1f; bool _stDrag;
    readonly List<SsItem> _stShown = new();
    readonly List<(ulong id, string name)> _stSkinRows = new();
    readonly Dictionary<string, Texture2D> _stSkinIcons = new();
    readonly Dictionary<string, (Image img, byte[] png)> _stCustom = new();
    readonly Dictionary<(MeshInstance3D, int), Material> _stOrig = new();   // material name → custom picture
    FileDialog _stDlg;

    // ================================================================ start
    void SkinStudioStart()
    {
        HideStartMenu();
        if (_world != null) { SkinStudioShow(); return; }
        _ = SkinStudioBlank();
    }
    async System.Threading.Tasks.Task SkinStudioBlank()
    {
        if (await StartScreenBlank(1000, 20f, "Opening the Skin Editor…")) SkinStudioShow();
    }

    public void SkinStudioShow()
    {
        if (_stWin == null || !IsInstanceValid(_stWin)) SsBuild();
        _stWin.Visible = true; _stWin.MoveToFront();
        if (_stItems == null) { _stInfo.Text = "Reading the client's items…"; Callable.From(() => { SsCatalog(); SsFill(); }).CallDeferred(); }
        else SsFill();
    }

    // ================================================================ catalogue: every item with a model and its approved skins
    List<SsItem> SsCatalog()
    {
        if (_stItems != null) return _stItems;
        var list = new List<SsItem>();
        if (bundles == null || pool == null) { _stWhy = "The Rust client is not loaded."; return list; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var p in pool.Paths.Where(p => p.EndsWith(".item.prefab")))
        {
            GameObject go = null; try { go = ResolveDataGo(p); } catch { }
            if (go == null) continue;
            try
            {
                System.Collections.IDictionary def = null, held = null, dep = null, wear = null;
                foreach (var (cls, mb) in RootBehaviours(go))
                    if (cls == "ItemDefinition") def = mb.ToType(); else if (cls == "ItemModEntity") held = mb.ToType(); else if (cls == "ItemModDeployable") dep = mb.ToType(); else if (cls == "ItemModWearable") wear = mb.ToType();
                if (def == null || def["shortname"] is not string sn || sn.Length == 0) continue;
                var it = new SsItem { Short = sn, ItemPath = p, Name = PhraseText(def["displayName"]) ?? sn };
                try { it.Id = Convert.ToInt32(def["itemid"]); it.Cat = Convert.ToInt32(def["category"]); } catch { }
                // the model the skin screen shows: the deployed entity, else the dropped world model, else the held / worn one
                it.Model = (dep != null ? RefPath(dep["entityPrefab"]) : null) ?? RefPath(def["worldModelPrefab"]) ?? (held != null ? RefPath(held["entityPrefab"]) : null) ?? (wear != null ? RefPath(wear["entityPrefab"]) : null);
                if (ItemSkinList(def) is System.Collections.IList sl)   // FerriteSkins.cs
                    foreach (var s in sl)
                        if (AsDict(s) is { } sd && sd["name"] is string an && an.Length > 0)
                            it.Skins.Add((Convert.ToUInt64(Convert.ToInt64(sd["id"])), System.IO.Path.GetFileNameWithoutExtension(an).Replace(".itemskin", ""), an));
                if (it.Model == null && it.Skins.Count == 0) continue;
                list.Add(it);
            }
            catch (Exception ex) { GD.PrintErr($"[skins] {p}: {ex.Message}"); }
        }
        _stItems = list.GroupBy(i => i.Short).Select(g => g.First()).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _stWhy = $"{_stItems.Count} items ({_stItems.Count(i => i.Skins.Count > 0)} with approved skins, {_stItems.Sum(i => i.Skins.Count)} skins) in {sw.ElapsedMilliseconds} ms";
        GD.Print("[skins] " + _stWhy);
        return _stItems;
    }

    // ================================================================ window
    void SsBuild()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        _stWin = new PanelContainer { Name = "SkinStudio", Visible = false };
        var outer = new VBoxContainer(); outer.AddThemeConstantOverride("separation", 6);
        _stWin.AddChild(outer);
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 10);
        outer.AddChild(top);
        Button B(Container parent, string t, string tip, Action a) { var b = new Button { Text = t, TooltipText = tip, FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(0, 30) }; b.Pressed += a; parent.AddChild(b); return b; }

        // left: categories + items
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(250, 0) }; left.AddThemeConstantOverride("separation", 4);
        _stCat = new OptionButton { FocusMode = Control.FocusModeEnum.None };
        _stCat.AddItem("All items", -1); _stCat.AddItem("Items with skins", -2);
        foreach (int c in new[] { 0, 1, 2, 4, 5, 6, 8, 9, 10, 13, 16, 17, 3, 7 }) _stCat.AddItem(SsCatNames[c], c);
        _stCat.Selected = 1;
        _stCat.ItemSelected += _ => SsFill();
        left.AddChild(_stCat);
        _stSearch = new LineEdit { PlaceholderText = "Search items…", ClearButtonEnabled = true };
        _stSearch.TextChanged += _ => SsFill();
        left.AddChild(_stSearch);
        _stList = new ItemList { CustomMinimumSize = new Vector2(250, 440), SizeFlagsVertical = Control.SizeFlags.ExpandFill, FixedIconSize = new Vector2I(36, 36), FocusMode = Control.FocusModeEnum.Click };
        _stList.ItemSelected += ix => { if (ix >= 0 && ix < _stShown.Count) SsSelect(_stShown[(int)ix], 0); };
        left.AddChild(_stList);
        top.AddChild(left);

        // centre: the model
        var mid = new VBoxContainer { CustomMinimumSize = new Vector2(440, 0) }; mid.AddThemeConstantOverride("separation", 4);
        _stTitle = new Label { Text = "Pick an item", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) };
        _stTitle.AddThemeFontSizeOverride("font_size", 17);
        mid.AddChild(_stTitle);
        _stBox = new SubViewportContainer { Stretch = true, CustomMinimumSize = new Vector2(440, 420), TooltipText = "Drag to turn · wheel to zoom · double-click to reset" };
        _stVp = new SubViewport { OwnWorld3D = true, Size = new Vector2I(440, 420), RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible, Msaa3D = Viewport.Msaa.Msaa4X };
        _stBox.AddChild(_stVp);
        _stBox.GuiInput += SsViewInput;
        mid.AddChild(_stBox);
        var env = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.16f, 0.18f, 0.2f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.75f, 0.76f, 0.8f), AmbientLightEnergy = 0.75f, TonemapMode = Godot.Environment.ToneMapper.Filmic };
        _stVp.AddChild(new WorldEnvironment { Environment = env });
        var sun = new DirectionalLight3D { LightEnergy = 1.3f, ShadowEnabled = false }; sun.RotationDegrees = new Vector3(-40, 35, 0); _stVp.AddChild(sun);
        var fill = new DirectionalLight3D { LightEnergy = 0.45f }; fill.RotationDegrees = new Vector3(-20, -150, 0); _stVp.AddChild(fill);
        _stTurn = new Node3D { Name = "Turn" }; _stVp.AddChild(_stTurn);
        _stCam = new Camera3D { Fov = 35f, Current = true, Near = 0.01f, Far = 200f }; _stVp.AddChild(_stCam);
        _stInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0), Modulate = new Color(0.75f, 0.9f, 1f) };
        mid.AddChild(_stInfo);
        top.AddChild(mid);

        // right: skins + custom
        var right = new VBoxContainer { CustomMinimumSize = new Vector2(300, 0) }; right.AddThemeConstantOverride("separation", 5);
        right.AddChild(SectionLabel("Skins"));
        _stSkins = new ItemList { CustomMinimumSize = new Vector2(300, 250), MaxColumns = 0, IconMode = ItemList.IconModeEnum.Top, FixedIconSize = new Vector2I(64, 64), FixedColumnWidth = 92, SameColumnWidth = true, MaxTextLines = 2, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, FocusMode = Control.FocusModeEnum.Click };
        _stSkins.ItemSelected += ix => { if (ix >= 0 && ix < _stSkinRows.Count) SsSetSkin(_stSkinRows[(int)ix].id); };
        right.AddChild(_stSkins);
        var wr = new HBoxContainer(); wr.AddThemeConstantOverride("separation", 4);
        wr.AddChild(new Label { Text = "Workshop", TooltipText = "Any Steam Workshop skin of this item: ID or link" });
        _stWs = new LineEdit { PlaceholderText = "skin ID or Workshop link", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _stWs.TextSubmitted += t => { ulong v = WsParse(t); if (v != 0) SsSetSkin(v); };
        wr.AddChild(_stWs);
        right.AddChild(wr);
        WsWatchEdit(_stWs, false);   // WorkshopSkins.cs: the item's picture + name
        SkinPickerEdit(_stWs, SkKItem, () => _stSel?.Short, true);   // SkinPicker.cs: saved / recent item skins
        var cr = new HBoxContainer(); cr.AddThemeConstantOverride("separation", 4);
        B(cr, "Copy Skin ID", "Copy the selected skin's ID (for loot, kits, the CopyPaste Editor…)", () => { DisplayServer.ClipboardSet(_stSkin.ToString()); SsMsg($"Copied {_stSkin}"); });
        right.AddChild(cr);
        right.AddChild(new HSeparator());
        right.AddChild(SectionLabel("Fully custom skin"));
        right.AddChild(new Label { Text = "Put your own picture on a part of the model (one picture per material). Save Workshop Folder writes the files the game's Workshop uploader takes.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(1, 1, 1, 0.6f) });
        _stMat = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = "Which part (material) of the model gets the picture" };
        right.AddChild(_stMat);
        var cb = new HBoxContainer(); cb.AddThemeConstantOverride("separation", 4);
        B(cb, "Picture…", "PNG / JPG / WebP for the selected part", SsPickPicture);
        B(cb, "Clear", "Back to the skin's own texture for this part", () => { if (_stMat.ItemCount > 0) { _stCustom.Remove(_stMat.GetItemText(_stMat.Selected)); SsApplySkin(); } });
        B(cb, "Save Workshop Folder…", "manifest.txt + textures + icon for the Workshop uploader", SsSaveWorkshop);
        right.AddChild(cb);
        _stNote = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 0), Modulate = new Color(0.85f, 0.85f, 0.7f) };
        right.AddChild(_stNote);
        top.AddChild(right);

        var bottom = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End }; bottom.AddThemeConstantOverride("separation", 6);
        B(bottom, "Sprays, Wallpapers & Icons…", "The picture editor: sprays, wallpapers and item icons from your own pictures, published to the Workshop", () => { if (_skWin == null || !_skWin.Visible) ToggleSkinEditor(); });
        B(bottom, "Start Screen", "Back to the start screen", () => { _stWin.Visible = false; ShowStartMenu(); });
        B(bottom, "Close", "Close the Skin Editor", () => _stWin.Visible = false);
        outer.AddChild(bottom);
        _uiLayer.AddChild(_stWin);
        MakeFloating(_stWin, "Skin Editor", 1030, 0);
        var vs = GetViewport().GetVisibleRect().Size;
        _stWin.Position = new Vector2(Mathf.Max(8, (vs.X - 1030) * 0.5f), 60);
        GetTree().ProcessFrame += SsTick;
    }

    void SsMsg(string t) { if (_stNote != null) _stNote.Text = t; GD.Print("[skins] " + t); }

    void SsFill()
    {
        if (_stList == null) return;
        var cat = SsCatalog();
        _stList.Clear(); _stShown.Clear();
        int c = _stCat.GetItemId(_stCat.Selected);
        var w = (_stSearch.Text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var it in cat)
        {
            if (c == -2 && it.Skins.Count == 0) continue;
            if (c >= 0 && it.Cat != c) continue;
            string k = (it.Name + " " + it.Short).ToLowerInvariant();
            if (!w.All(k.Contains)) continue;
            _stShown.Add(it);
            int i = _stList.AddItem(it.Name + (it.Skins.Count > 0 ? $"  ({it.Skins.Count})" : ""), OfIcon(it.Short));
            _stList.SetItemTooltip(i, $"{it.Short} · {SsCatNames[Math.Clamp(it.Cat, 0, SsCatNames.Length - 1)]}");
            if (it == _stSel) _stList.Select(i);
        }
        _stInfo.Text = _stSel == null ? (cat.Count == 0 ? _stWhy : $"{_stShown.Count} items · {_stWhy}") : _stInfo.Text;
        if (_stSel == null && _stShown.Count > 0) { _stList.Select(0); SsSelect(_stShown[0], 0); }
    }

    // ================================================================ selection + model
    void SsSelect(SsItem it, ulong skin)
    {
        _stSel = it; _stCustom.Clear();
        _stTitle.Text = it.Name;
        _stModel?.QueueFree(); _stModel = null;
        if (it.Model != null && ResolveDataGo(it.Model) is GameObject go)
        {
            try { _stModel = PlacePrefab(go, it.Model, Vector3.Zero, 0f); }
            catch (Exception ex) { GD.PrintErr("[skins] model: " + ex.Message); }
        }
        if (_stModel != null)
        {
            foreach (var n in _stModel.FindChildren("*", "", true, false)) if (n is Node3D n3 && (n3.Name.ToString().Contains("Collider") || n3.Name.ToString().StartsWith("VolView"))) n3.Visible = false;
            _stTurn.AddChild(_stModel);
            // the materials the editor gave the model (per surface; a whole-mesh override is spread over its surfaces) are what
            // skins are swapped against and what Default goes back to
            _stOrig.Clear();
            foreach (var c in _stModel.FindChildren("*", "MeshInstance3D", true, false))
            {
                if (c is not MeshInstance3D mi || mi.Mesh == null) continue;
                var whole = mi.MaterialOverride;
                for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++) _stOrig[(mi, k)] = whole ?? mi.GetActiveMaterial(k);
                if (whole != null) { mi.MaterialOverride = null; for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++) mi.SetSurfaceOverrideMaterial(k, whole); }
            }
            // centre the model's box on the turn point; the camera stands back by its size
            var box = SsBounds(_stModel);
            _stModel.Position = -box.GetCenter();
            _stFit = Mathf.Max(0.15f, box.Size.Length()) / (2f * Mathf.Tan(Mathf.DegToRad(_stCam.Fov * 0.5f))) * 1.35f;   // the whole model in view, turning
            _stDist = 1f; _stYaw = 30f; _stPitch = -12f;
        }
        // materials of the model, for the custom picture
        _stMat.Clear();
        foreach (var m in SsMaterials().Select(m => m.ResourceName).Where(n => !string.IsNullOrEmpty(n)).Distinct()) _stMat.AddItem(m);
        // skins
        _stSkinRows.Clear(); _stSkins.Clear();
        _stSkinRows.Add((0, "Default")); _stSkins.AddItem("Default", OfIcon(it.Short));
        foreach (var (id, name, asset) in it.Skins)
        {
            string nice = SsSkinName(asset, name);
            _stSkinRows.Add((id, nice));
            int i = _stSkins.AddItem(nice, SsSkinIcon(asset));
            _stSkins.SetItemTooltip(i, $"{nice}\nskin {id}");
        }
        _stSkins.Select(0);
        SsSetSkin(skin);
        _stInfo.Text = $"{it.Short} · item {it.Id} · {SsCatNames[Math.Clamp(it.Cat, 0, SsCatNames.Length - 1)]} · {it.Skins.Count} approved skins" + (it.Model == null ? " · no model in the client" : "");
    }

    void SsSetSkin(ulong skin)
    {
        _stSkin = skin;
        int row = _stSkinRows.FindIndex(r => r.id == skin);
        if (row >= 0 && !_stSkins.IsSelected(row)) _stSkins.Select(row);
        if (row < 0) _stSkins.DeselectAll();
        SsApplySkin();
        string nm = row >= 0 ? _stSkinRows[row].name : _ws.TryGetValue(skin, out var wi) && wi.State == 2 && wi.Title != "" ? wi.Title : "Workshop " + skin;
        if (skin != 0 && row < 0) { WsRequest(skin); _stWs.Text = skin.ToString(); }
        SsMsg(skin == 0 ? "Default skin." : row >= 0 ? $"{nm} — skin {skin}" : $"{nm} — skin {skin}: a Workshop skin's textures come from Steam in the game, so the model shows its default look here (the picture is the Workshop's).");
    }

    // approved skin: the ItemSkin's materials over the Skinnable groups (as the game's Skin.Apply), then custom pictures
    void SsApplySkin()
    {
        if (_stModel == null || _stSel == null) return;
        List<(ASMMat from, PPtr<ASMMat> to)> swaps = null;
        if (_stSkin != 0 && _stSel.Skins.Any(s => s.id == _stSkin))
        {
            var of = new OfItem { Id = _stSel.Id, Short = _stSel.Short };
            foreach (var s in _stSel.Skins) of.Skins.Add(s);
            swaps = OfSkinSwaps(of, _stSkin);   // Outfit.cs
        }
        foreach (var c in _stModel.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (c is not MeshInstance3D mi || mi.Mesh == null) continue;
            for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++)
            {
                var baseMat = _stOrig.TryGetValue((mi, k), out var om) ? om : mi.Mesh.SurfaceGetMaterial(k);
                string nm = baseMat?.ResourceName ?? "";
                Material use = null;
                if (swaps != null)
                    foreach (var (from, to) in swaps)
                        if (from != null && (from.m_Name == nm || swaps.Count == 1)) { use = GetMaterial(to); break; }
                if (_stCustom.TryGetValue(nm, out var cu))
                {
                    var src = (use ?? baseMat) as StandardMaterial3D;
                    var dm = src != null ? (StandardMaterial3D)src.Duplicate() : new StandardMaterial3D();
                    dm.AlbedoTexture = ImageTexture.CreateFromImage(cu.img); dm.AlbedoColor = Colors.White;
                    use = dm;
                }
                mi.SetSurfaceOverrideMaterial(k, use ?? baseMat);
            }
        }
    }

    IEnumerable<Material> SsMaterials()
    {
        if (_stModel == null) yield break;
        foreach (var c in _stModel.FindChildren("*", "MeshInstance3D", true, false))
            if (c is MeshInstance3D mi && mi.Mesh != null && mi.Visible)
                for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++) if ((_stOrig.TryGetValue((mi, k), out var om) ? om : mi.Mesh.SurfaceGetMaterial(k)) is { } m) yield return m;
    }

    static Aabb SsBounds(Node3D root)
    {
        Aabb? b = null;
        var inv = root.GlobalTransform.AffineInverse();
        foreach (var c in root.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (c is not MeshInstance3D mi || mi.Mesh == null || !mi.Visible) continue;
            var a = (inv * mi.GlobalTransform) * mi.GetAabb();
            b = b == null ? a : b.Value.Merge(a);
        }
        return b ?? new Aabb(new Vector3(-0.5f, 0, -0.5f), Vector3.One);
    }

    string SsSkinName(string asset, string fallback)
    {
        try { var d = OfAsset(asset)?.ToType(); if (d != null && PhraseText(d["displayName"]) is string n && n.Trim().Length > 0) return n.Trim(); } catch { }
        return SkNiceName(fallback);
    }
    Texture2D SsSkinIcon(string asset)
    {
        if (_stSkinIcons.TryGetValue(asset, out var t)) return t;
        t = null;
        try
        {
            var sk = OfAsset(asset); var d = sk?.ToType();
            if (FerriteReady && FerriteAssetSprite(asset, "icon"u8, 64) is Image fi) t = ImageTexture.CreateFromImage(fi);
            else if (d != null && d["icon"] is System.Collections.IDictionary ip && FxRef(sk, ip) is Sprite sp && SpriteImage(sp) is Image im) { im.Resize(64, 64, Image.Interpolation.Bilinear); t = ImageTexture.CreateFromImage(im); }
        }
        catch { }
        return _stSkinIcons[asset] = t;
    }

    // ================================================================ view
    void SsViewInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left) { _stDrag = mb.Pressed; if (mb.DoubleClick) { _stYaw = 30f; _stPitch = -12f; _stDist = 1f; } }
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp) _stDist = Mathf.Max(0.25f, _stDist / 1.12f);
            if (mb.Pressed && mb.ButtonIndex == MouseButton.WheelDown) _stDist = Mathf.Min(4f, _stDist * 1.12f);
            _stBox.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _stDrag)
        {
            _stYaw += mm.Relative.X * 0.4f; _stPitch = Mathf.Clamp(_stPitch - mm.Relative.Y * 0.3f, -80f, 80f);
            _stBox.AcceptEvent();
        }
    }

    void SsTick()
    {
        if (_stWin == null || !IsInstanceValid(_stWin) || !_stWin.Visible || _stCam == null) return;
        if (!_stDrag) _stYaw += (float)GetProcessDeltaTime() * 12f;   // turns slowly like the game's preview
        float d = _stFit * _stDist;
        var dir = new Vector3(Mathf.Sin(Mathf.DegToRad(_stYaw)) * Mathf.Cos(Mathf.DegToRad(_stPitch)), -Mathf.Sin(Mathf.DegToRad(_stPitch)), Mathf.Cos(Mathf.DegToRad(_stYaw)) * Mathf.Cos(Mathf.DegToRad(_stPitch)));
        _stCam.Position = dir * d;
        _stCam.LookAt(Vector3.Zero, Vector3.Up);
        _stCam.Far = Mathf.Max(50f, d * 4f);
    }

    // ================================================================ custom pictures + workshop folder
    void SsPickPicture()
    {
        if (_stMat.ItemCount == 0) { SsMsg("This model has no material to put a picture on."); return; }
        _stDlg?.QueueFree();
        _stDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenFile, Title = "Picture for " + _stMat.GetItemText(_stMat.Selected), OkButtonText = "Use" };
        _stDlg.AddFilter("*.png, *.jpg, *.jpeg, *.webp, *.bmp", "Pictures");
        _stDlg.SetMeta("fd_key", "skinpicture");
        _stDlg.FileSelected += f =>
        {
            _stDlg.Hide();
            try
            {
                var img = Image.LoadFromFile(f);
                if (img == null || img.IsEmpty()) { SsMsg("Can't read " + f); return; }
                if (img.GetWidth() > 2048 || img.GetHeight() > 2048) img.Resize(Math.Min(2048, img.GetWidth()), Math.Min(2048, img.GetHeight()), Image.Interpolation.Cubic);
                var png = img.SavePngToBuffer();
                var show = (Image)img.Duplicate(); show.FlipY(); show.GenerateMipmaps();   // the game's meshes read textures bottom row first
                _stCustom[_stMat.GetItemText(_stMat.Selected)] = (show, png);
                SsApplySkin();
                SsMsg($"Custom picture on {_stMat.GetItemText(_stMat.Selected)} ({img.GetWidth()}×{img.GetHeight()}).");
            }
            catch (Exception ex) { SsMsg("Can't read the picture: " + ex.Message); }
        };
        AddChild(_stDlg);
        _stDlg.PopupCenteredRatio(0.7f);
    }

    // Skinnable of the item: from an approved skin, else the client's skinnable assets with this ItemName
    (string itemType, List<string> groups) SsSkinnable(SsItem it)
    {
        try
        {
            foreach (var (_, _, asset) in it.Skins)
            {
                var sk = OfAsset(asset); var d = sk?.ToType();
                if (d != null && PPtrOf<MonoBehaviour>(d["Skinnable"], sk.assetsFile) is { } spp && spp.TryGet(out var skn) && skn.ToType() is { } sd)
                    return (sd["Name"] as string ?? it.Name, SsGroupNames(sd, skn.assetsFile));
            }
            if (bundles?.GuidToPath != null)
                foreach (var p in bundles.GuidToPath.Values.Where(p => p.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) && p.Contains("skinnable", StringComparison.OrdinalIgnoreCase)))
                {
                    var mb = OfAsset(p); var d = mb?.ToType();
                    if (d != null && (d["ItemName"] as string) == it.Short) return (d["Name"] as string ?? it.Name, SsGroupNames(d, mb.assetsFile));
                }
        }
        catch (Exception ex) { GD.PrintErr("[skins] skinnable: " + ex.Message); }
        return (null, null);
    }
    List<string> SsGroupNames(System.Collections.IDictionary sd, SerializedFile file)
    {
        var l = new List<string>();
        if (sd["Groups"] is System.Collections.IList g)
            foreach (var x in g) { var gd = AsDict(x); string mat = null; try { if (PPtrOf<ASMMat>(gd?["Material"], file) is { } mp && mp.TryGet(out ASMMat m)) mat = m.m_Name; } catch { } l.Add(mat ?? gd?["Name"] as string ?? ""); }
        return l;
    }

    void SsSaveWorkshop()
    {
        if (_stSel == null) return;
        if (_stCustom.Count == 0) { SsMsg("Put a picture on a part of the model first (Picture…)."); return; }
        var (itemType, groups) = SsSkinnable(_stSel);
        _stDlg?.QueueFree();
        _stDlg = new FileDialog { Access = FileDialog.AccessEnum.Filesystem, FileMode = FileDialog.FileModeEnum.OpenDir, Title = "Folder for the Workshop item files", OkButtonText = "Save" };
        _stDlg.SetMeta("fd_key", "skinpicture");
        _stDlg.DirSelected += dir0 =>
        {
            _stDlg.Hide();
            try
            {
                string dir = System.IO.Path.Combine(dir0, string.Concat(_stSel.Short.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)) + "_skin");
                System.IO.Directory.CreateDirectory(dir);
                var gl = groups ?? _stCustom.Keys.ToList();
                var sb = new System.Text.StringBuilder();
                sb.Append("{\r\n  \"Version\": 3,\r\n  \"ItemType\": \"").Append((itemType ?? _stSel.Name).Replace("\"", "'")).Append("\",\r\n  \"AuthorId\": 0,\r\n  \"PublishDate\": \"")
                  .Append(DateTime.UtcNow.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'")).Append("\",\r\n  \"Groups\": [\r\n");
                byte[] first = null;
                for (int g = 0; g < gl.Count; g++)
                {
                    sb.Append("    {\r\n      \"Textures\": {");
                    if (_stCustom.TryGetValue(gl[g], out var cu) || (gl.Count == 1 && _stCustom.Count > 0 && (cu = _stCustom.Values.First()).png != null))
                    {
                        string fn = $"_MainTex{g}.png";
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, fn), cu.png);
                        sb.Append("\r\n        \"_MainTex\": \"").Append(fn).Append("\"\r\n      ");
                        first ??= cu.png;
                    }
                    sb.Append("},\r\n      \"Floats\": {},\r\n      \"Colors\": {\r\n        \"_Color\": { \"r\": 1.0, \"g\": 1.0, \"b\": 1.0, \"a\": 1.0 }\r\n      }\r\n    }").Append(g + 1 < gl.Count ? ",\r\n" : "\r\n");
                }
                sb.Append("  ]\r\n}");
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "manifest.txt"), sb.ToString());
                // icon: the model as it is in the preview
                var shot = _stVp.GetTexture()?.GetImage();
                if (shot != null && !shot.IsEmpty()) { shot.Resize(512, 512, Image.Interpolation.Cubic); shot.SavePng(System.IO.Path.Combine(dir, "icon.png")); shot.SavePng(System.IO.Path.Combine(dir, "icon_background.png")); }
                SsMsg($"Workshop files written to {dir}" + (itemType == null ? " (ItemType guessed from the item name: no Skinnable found for it in the client)" : $" (ItemType {itemType}, {gl.Count} group(s))"));
            }
            catch (Exception ex) { SsMsg("Could not write the files: " + ex.Message); }
        };
        AddChild(_stDlg);
        _stDlg.PopupCenteredRatio(0.7f);
    }

}
