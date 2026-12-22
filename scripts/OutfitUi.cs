using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// Preferences ▸ Appearance: how you look to the other co-op editors and in play mode's third person — body (male /
// female), face, hair, beard, hair colour and one wearable per slot (searchable list of every wearable of the client,
// with its approved skins), the game's wear rules (items whose covered areas overlap replace each other, 8 items at
// most), an animated preview you can turn by dragging. Saved in the preferences; co-op sends the change at once.
public partial class Main
{
    sealed class OfUi
    {
        public SubViewport Vp; public SubViewportContainer Box; public Node3D Turn; public AnimAvatar Av; public string Built; public float Yaw = 0.5f; public Label Note;
        public OptionButton Gender, Face, Hair, Beard, Dye; public readonly Dictionary<string, (Button item, OptionButton skin, Button clear)> Rows = new();
        public PopupPanel Pick; public LineEdit Search; public CheckBox All; public ItemList List; public string PickSlot; public List<OfItem> Shown = new(); public Label PickNote;
        public bool Sync;
    }
    OfUi _ofUi;
    readonly Dictionary<string, Texture2D> _ofIcons = new();

    Outfit OfMine() => OfFromSpec(_coopAvatar);

    void OfSetMine(Outfit o)
    {
        _coopAvatar = OfFormat(o);
        SavePrefs();
        OfUiRefresh();
    }

    Texture2D OfIcon(string shortname)
    {
        if (string.IsNullOrEmpty(shortname)) return null;
        if (_ofIcons.TryGetValue(shortname, out var t)) return t;
        Texture2D tex = null;
        try
        {
            var f = System.IO.Path.Combine(ClientRoot ?? "", "Bundles", "items", shortname + ".png");
            if (System.IO.File.Exists(f)) { var img = Image.LoadFromFile(f); img.Resize(40, 40, Image.Interpolation.Bilinear); tex = ImageTexture.CreateFromImage(img); }
            else if (FerriteReady && OfIconImageF(shortname) is Image fi) tex = ImageTexture.CreateFromImage(fi);   // OutfitFerrite.cs
        }
        catch { }
        _ofIcons[shortname] = tex;
        return tex;
    }

    void OutfitSettingsPage(TabContainer tabs)
    {
        var p = SettingsPage(tabs, "Appearance");
        var u = _ofUi = new OfUi();
        SHead(p, "Your player");
        SNote(p, "How the other co-op editors see you and how you look in play mode's third person (V): the Rust player model in the clothes you pick here.");
        var top = new HBoxContainer(); top.AddThemeConstantOverride("separation", 10);
        var box = new SubViewportContainer { Stretch = true, CustomMinimumSize = new Vector2(150, 250), TooltipText = "Drag to turn" };
        u.Vp = new SubViewport { OwnWorld3D = true, TransparentBg = true, Size = new Vector2I(150, 250), RenderTargetUpdateMode = SubViewport.UpdateMode.WhenVisible };
        var cam = new Camera3D { Fov = 30f, Current = true };
        cam.Transform = new GTransform(Basis.Identity, new Vector3(0, 1.0f, -3.3f)).LookingAt(new Vector3(0, 0.9f, 0), Vector3.Up);
        u.Vp.AddChild(cam);
        u.Vp.AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-35, 25, 0), LightEnergy = 1.4f });
        u.Vp.AddChild(new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.ClearColor, AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.78f, 0.8f, 0.86f), AmbientLightEnergy = 0.85f } });
        u.Turn = new Node3D { Name = "Turn" };
        u.Vp.AddChild(u.Turn);
        var tick = new ServerSpawnsTicker { Name = "Tick" };
        tick.OnTick = dt => OfPreviewTick((float)dt);
        u.Vp.AddChild(tick);
        box.AddChild(u.Vp); u.Box = box;
        box.GuiInput += ev => { if (ev is InputEventMouseMotion mm && (mm.ButtonMask & MouseButtonMask.Left) != 0) u.Yaw += mm.Relative.X * 0.01f; };
        top.AddChild(box);
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; right.AddThemeConstantOverride("separation", 4);
        OptionButton Opt(string label, Action<int> on)
        {
            var hb = new HBoxContainer();
            hb.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(78, 0) });
            var ob = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FitToLongestItem = false, ClipText = true, FocusMode = Control.FocusModeEnum.None };
            ob.ItemSelected += ix => { if (!u.Sync && !_setSync) on((int)ix); };
            hb.AddChild(ob); right.AddChild(hb);
            return ob;
        }
        u.Gender = Opt("Body", ix => { var o = OfMine(); o.Female = ix == 1; o.Head = ""; o.Hair = o.Beard = o.Dye = -1; OfSetMine(o); });
        u.Face = Opt("Face", ix => { var o = OfMine(); var faces = OfFaces(o.Female); if (ix >= 0 && ix < faces.Count) o.Head = faces[ix].Name; o.Hair = o.Beard = o.Dye = -1; OfSetMine(o); });
        u.Hair = Opt("Hair", ix => { var o = OfMine(); o.Hair = ix; o.Dye = -1; OfSetMine(o); });
        u.Beard = Opt("Beard", ix => { var o = OfMine(); o.Beard = ix; OfSetMine(o); });
        u.Dye = Opt("Hair colour", ix => { var o = OfMine(); o.Dye = ix; OfSetMine(o); });
        var btns = new HBoxContainer();
        var def = new Button { Text = "Default", TooltipText = "Hoodie, pants and boots" }; def.Pressed += () => { _coopAvatar = OutfitDefaultSpec; SavePrefs(); OfUiRefresh(); };
        var none = new Button { Text = "Take all off" }; none.Pressed += () => { var o = OfMine(); o.Wear.Clear(); OfSetMine(o); };
        btns.AddChild(def); btns.AddChild(none);
        right.AddChild(btns);
        u.Note = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.7f), CustomMinimumSize = new Vector2(200, 0) };
        u.Note.AddThemeFontSizeOverride("font_size", 12);
        right.AddChild(u.Note);
        top.AddChild(right);
        p.AddChild(top);
        SHead(p, "Clothing");
        foreach (var slot in OfSlots)
        {
            var hb = new HBoxContainer();
            hb.AddChild(new Label { Text = slot, CustomMinimumSize = new Vector2(96, 0) });
            var item = new Button { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, Alignment = HorizontalAlignment.Left, ClipText = true, ExpandIcon = false, TooltipText = "Choose from every " + slot.ToLowerInvariant() + " item (search all wearables in the list)" };
            item.AddThemeConstantOverride("icon_max_width", 22);
            string sl = slot;
            item.Pressed += () => OfOpenPicker(sl);
            var skin = new OptionButton { CustomMinimumSize = new Vector2(120, 0), FitToLongestItem = false, ClipText = true, FocusMode = Control.FocusModeEnum.None, TooltipText = "Skin" };
            skin.ItemSelected += ix => { if (u.Sync || _setSync) return; OfSetSkin(sl, (int)ix); };
            var clear = new Button { Text = "×", TooltipText = "Take it off", CustomMinimumSize = new Vector2(26, 0) };
            clear.Pressed += () => { var o = OfMine(); o.Wear.RemoveAll(w => OfCatalog()?.GetValueOrDefault(w.item)?.Slot == sl); OfSetMine(o); };
            hb.AddChild(item); hb.AddChild(skin); hb.AddChild(clear);
            p.AddChild(hb);
            u.Rows[slot] = (item, skin, clear);
        }
        SNote(p, "Like in the game, items that cover the same part of the body replace each other, and you can wear 8 items. Demos and server saves show each player in the clothes they wore.");
        // item picker
        u.Pick = new PopupPanel { Size = new Vector2I(380, 460) };
        var pv = new VBoxContainer(); pv.AddThemeConstantOverride("separation", 4);
        var sh = new HBoxContainer();
        u.Search = new LineEdit { PlaceholderText = "Search wearables…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClearButtonEnabled = true };
        u.Search.TextChanged += _ => OfFillPicker();
        u.All = new CheckBox { Text = "All slots" };
        u.All.Toggled += _ => OfFillPicker();
        sh.AddChild(u.Search); sh.AddChild(u.All);
        pv.AddChild(sh);
        u.List = new ItemList { CustomMinimumSize = new Vector2(360, 380), SizeFlagsVertical = Control.SizeFlags.ExpandFill, FixedIconSize = new Vector2I(32, 32) };
        u.List.ItemActivated += ix => OfPickItem((int)ix);
        u.List.ItemClicked += (ix, _, btn) => { if (btn == (long)MouseButton.Left) OfPickItem((int)ix); };
        pv.AddChild(u.List);
        u.PickNote = new Label { Modulate = new Color(1, 1, 1, 0.7f) };
        pv.AddChild(u.PickNote);
        var bg = new PanelContainer();
        bg.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.12f, 0.13f, 0.15f, 0.98f), ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 8, ContentMarginBottom = 8 });
        bg.AddChild(pv);
        u.Pick.AddChild(bg);
        p.AddChild(u.Pick);
        _setRefresh.Add(OfUiRefresh);
    }

    void OfUiRefresh()
    {
        var u = _ofUi; if (u == null || !GodotObject.IsInstanceValid(u.Vp)) return;
        var cat = OfCatalog();
        var o = OfMine();
        u.Sync = true;
        try
        {
            u.Gender.Clear(); u.Gender.AddItem("Male"); u.Gender.AddItem("Female"); u.Gender.Select(o.Female ? 1 : 0);
            u.Face.Clear(); u.Hair.Clear(); u.Beard.Clear(); u.Dye.Clear();
            var lk = bundles != null ? OfResolveLook(o) : null;
            if (lk != null)
            {
                var faces = OfFaces(o.Female);
                foreach (var f in faces) u.Face.AddItem(f.Label);
                u.Face.Select(Math.Max(0, faces.FindIndex(f => f.Name == lk.Set.Name)));
                var hl = lk.Set.Hair[0];
                for (int i = 0; i < hl.Count; i++) u.Hair.AddItem(OfHairName(hl[i].Prefab, i));
                u.Hair.Select(Math.Max(0, hl.IndexOf(lk.HeadHair)));
                var bl = lk.Set.Hair[2];
                for (int i = 0; i < bl.Count; i++) u.Beard.AddItem(OfHairName(bl[i].Prefab, i));
                u.Beard.Select(Math.Max(0, bl.IndexOf(lk.Beard)));
                u.Beard.Disabled = o.Female || bl.Count < 2;
                var dyes = lk.HeadHair?.Dyes ?? new List<Color>();
                for (int i = 0; i < dyes.Count; i++) u.Dye.AddItem($"Colour {i + 1}");
                if (dyes.Count > 0) u.Dye.Select(Math.Max(0, dyes.IndexOf(lk.Dye ?? dyes[0])));
                u.Dye.Disabled = dyes.Count < 2;
            }
            foreach (var slot in OfSlots)
            {
                var (btn, skin, clear) = u.Rows[slot];
                var w = cat == null ? default : o.Wear.FirstOrDefault(x => cat.TryGetValue(x.item, out var it) && it.Slot == slot);
                var item = w.item != 0 && cat != null ? cat.GetValueOrDefault(w.item) : null;
                btn.Text = item?.Name ?? "—"; btn.Icon = item != null ? OfIcon(item.Short) : null;
                skin.Clear(); skin.AddItem("No skin");
                if (item != null) foreach (var s in item.Skins) skin.AddItem(OfSkinLabel(s.name));
                int si = item == null ? 0 : item.Skins.FindIndex(s => s.id == w.skin) + 1;
                skin.Select(Math.Max(0, si)); skin.Disabled = item == null || item.Skins.Count == 0;
                clear.Disabled = item == null;
            }
            u.Note.Text = bundles == null ? "The preview appears once the Rust client is loaded." : CoopActive ? "The other editors see the change right away." : "Shown to the other editors in a co-op session.";
        }
        finally { u.Sync = false; }
    }

    static string OfHairName(string prefab, int i)
    {
        if (string.IsNullOrEmpty(prefab)) return i == 0 ? "None" : $"Style {i + 1}";
        var n = System.IO.Path.GetFileNameWithoutExtension(prefab).ToLowerInvariant();
        foreach (var cut in new[] { "playerhair_", "playerbeard_", "hair_", "_male", "_female", "male_", "female_" }) n = n.Replace(cut, "");
        n = n.Replace('_', ' ').Trim();
        return n.Length == 0 ? $"Style {i + 1}" : char.ToUpperInvariant(n[0]) + n[1..];
    }

    static string OfSkinLabel(string asset)
    {
        var n = asset; int k = n.IndexOf("skin.", StringComparison.Ordinal); if (k == 0) n = n[5..];
        n = n.Replace('.', ' ').Replace('_', ' ');
        return n.Length == 0 ? asset : char.ToUpperInvariant(n[0]) + n[1..];
    }

    void OfSetSkin(string slot, int ix)
    {
        var cat = OfCatalog(); if (cat == null) return;
        var o = OfMine();
        int k = o.Wear.FindIndex(x => cat.TryGetValue(x.item, out var it) && it.Slot == slot);
        if (k < 0) return;
        var item = cat[o.Wear[k].item];
        o.Wear[k] = (item.Id, ix <= 0 || ix > item.Skins.Count ? 0UL : item.Skins[ix - 1].id);
        OfSetMine(o);
    }

    void OfOpenPicker(string slot)
    {
        var u = _ofUi; if (u == null) return;
        if (OfCatalog() == null) { u.Note.Text = "The clothes list needs the Rust client to be loaded."; return; }
        u.PickSlot = slot; u.Search.Text = ""; u.All.ButtonPressed = false;
        OfFillPicker();
        u.Pick.PopupCentered();
        u.Search.GrabFocus();
    }

    void OfFillPicker()
    {
        var u = _ofUi; var cat = OfCatalog(); if (u == null || cat == null) return;
        string q = u.Search.Text.Trim();
        u.Shown = cat.Values.Where(i => (u.All.ButtonPressed || q.Length > 0 || i.Slot == u.PickSlot) && (q.Length == 0 || i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Short.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        u.List.Clear();
        var dup = cat.Values.GroupBy(i => i.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var it in u.Shown) { int ix = u.List.AddItem(dup.Contains(it.Name) ? $"{it.Name} ({it.Short})" : it.Name, OfIcon(it.Short)); u.List.SetItemTooltip(ix, $"{it.Slot} · {it.Short}"); }
        u.PickNote.Text = $"{u.Shown.Count} item(s){(q.Length > 0 || u.All.ButtonPressed ? "" : " for " + u.PickSlot.ToLowerInvariant())}";
    }

    void OfPickItem(int ix)
    {
        var u = _ofUi; if (u == null || ix < 0 || ix >= u.Shown.Count) return;
        var r = OfWearItem(OfMine(), u.Shown[ix]);
        u.Pick.Hide();
        if (r.o != null) OfSetMine(r.o);
        u.Note.Text = r.msg;
    }

    // the game's wear rules: one item per slot here, overlapping covered areas replace each other (ItemModWearable.CanExistWith), 8 at most
    (Outfit o, string msg) OfWearItem(Outfit o, OfItem it)
    {
        var cat = OfCatalog(); var w = OfWearOf(it);
        var removed = new List<string>();
        o.Wear.RemoveAll(x =>
        {
            if (!cat.TryGetValue(x.item, out var other)) return true;
            var ow = OfWearOf(other);
            bool clash = other.Id == it.Id || (other.Slot == it.Slot && it.Slot != "Other") || (w != null && ow != null && ((w.Over & ow.Over) != 0 || (w.Under & ow.Under) != 0));
            if (clash && other.Id != it.Id) removed.Add(other.Name);
            return clash;
        });
        if (o.Wear.Count >= 8) return (null, "You are wearing 8 items already: take one off first.");
        o.Wear.Add((it.Id, 0));
        return (o, removed.Count > 0 ? $"{it.Name} replaces {string.Join(", ", removed)}." : $"Wearing {it.Name}.");
    }

    void OfPreviewTick(float dt)
    {
        var u = _ofUi; if (u == null || !GodotObject.IsInstanceValid(u.Vp) || !u.Box.IsVisibleInTree() || bundles == null) return;
        if (u.Built != _coopAvatar)
        {
            u.Built = _coopAvatar;
            if (u.Av?.Root != null && GodotObject.IsInstanceValid(u.Av.Root)) u.Av.Root.QueueFree();
            u.Av = BuildPlayerAvatar(_coopAvatar);
            u.Turn.AddChild(u.Av.Root);
        }
        u.Turn.Rotation = new Vector3(0, u.Yaw, 0);
        if (u.Av != null) AnimAvatarTick(u.Av, new AnimIn { Grounded = true }, dt);
    }
}
