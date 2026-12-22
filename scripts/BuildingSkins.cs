using Godot;
using AssetStudio;
using Ferrite.Content;
using Ferrite.Content.Format;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using ASMMat = AssetStudio.Material;
using Texture2D = Godot.Texture2D;
using Sprite = AssetStudio.Sprite;
using Image = Godot.Image;
using Color = Godot.Color;
using Material = Godot.Material;

namespace RustBuild;

// Building skins + wallpapers on building blocks (branch bskin23).
//  • Skins: the game's DLC building skins are extra ConstructionGrade entries on a block entity (gradeBase = BuildingGrade
//    {type, skin}, skinObject = skin prefab): Wood → Frontier / Gingerbread, Stone → Adobe / Brick / Brutalist / Jungle /
//    Crypt, Metal → Shipping Container (with a detail colour from its ConstructionSkin_CustomDetail colour lookup), Top Tier
//    → Space Station. A block draws the skin prefab of (grade, skin) like Construction.GetGrade; a skin that the block's
//    grade doesn't have falls back to the normal one, as in the game.
//  • Wallpapers: a skin's ConditionalModelWallpaper children (soft side = side 0 = BuildingBlock.wallpaperID, hard side =
//    side 1 = wallpaperID2) instantiate the wallpaper model prefab; its material is swapped by the wallpaper item's skin
//    (ItemDefinition.skins → ItemSkin: Skinnable.Groups[i].Material → Materials[i]) like SkinHelpers.SetSkin. The item
//    (wallpaper.wall / wallpaper.flooring / wallpaper.ceiling) of a side comes from "wallpaper settings.asset"
//    (WallpaperSettings: Wallpapers, Ceilings, Floorings with BuildingBlock + Soft/Hard side flags, first match wins).
//    ModelConditionTest_Wallpaper answers from the block's wallpapers (wall corner trims go when the hard side has one).
//  • Data: NOT in the buildingblocks blob (that stays exactly as before) but in the RustBuild data blob as
//    <bskins><b id x y z skin colour w0 w1/></bskins> (Unity world position of the block; w0/w1 = wallpaper skin of the
//    side, 0 = the plain wallpaper, missing = none). RustBuildHelper applies it on the server (ChangeGradeAndSkin /
//    SetCustomColour / SetWallpaper). Undo per change, co-op item kind "bskin".
//  • UI: Building Planner panel ▸ "Skins & wallpaper" (choices per grade for new blocks, Apply / Clear on the selection,
//    Paint mode: click blocks), Inspector rows for one selected block.
public partial class Main
{
    sealed class BsRec
    {
        public ulong Skin; public uint Colour; public long W0 = -1, W1 = -1;
        public bool Empty => Skin == 0 && Colour == 0 && W0 < 0 && W1 < 0;
        public bool HasWp => W0 >= 0 || W1 >= 0;
        public BsRec Clone() => (BsRec)MemberwiseClone();
        public bool Same(BsRec o) => o != null && o.Skin == Skin && o.Colour == Colour && o.W0 == W0 && o.W1 == W1;
        public long W(int side) => side == 0 ? W0 : W1;
        public void SetW(int side, long v) { if (side == 0) W0 = v; else W1 = v; }
    }
    sealed class BsSkin { public ulong Id; public int Grade; public string Key = "", Name = ""; public bool Colour; public Sprite IconSp; Texture2D _icon; public bool IconTried; public Texture2D Icon { get => _icon; set => _icon = value; } }
    sealed class BsWp { public ulong Id; public string Name = "", Asset = ""; public Sprite IconSp; public Texture2D Icon; public bool IconTried; }

    readonly Dictionary<Inst, BsRec> _bs = new();
    readonly Dictionary<Node3D, BsRec> _bsByNode = new();
    readonly List<XElement> _bsUnmatched = new();
    BsRec _bsCtx;                                   // record of the block AddBlockSkin is drawing (null = none)
    string _bsCtxTint;                              // skin path that takes _bsCtx's container colour (null = no colour)
    string _bsLoadInfo = "";

    public static readonly string[] BsCatNames = { "", "Wall", "Flooring", "Ceiling" };
    static readonly string[] BsWpItems = { "", "assets/prefabs/wallpaper/wallpaper.wall.item.prefab", "assets/prefabs/wallpaper/wallpaper.flooring.item.prefab", "assets/prefabs/wallpaper/wallpaper.ceiling.item.prefab" };
    const string BsSettingsAsset = "assets/prefabs/wallpaper/wallpaper settings.asset";

    BsRec BsOf(Inst ins) => ins != null && _bs.TryGetValue(ins, out var r) ? r : null;
    bool BsBlock(Inst ins) => InstAlive(ins) && IsBlockInst(ins) && !IsBoatBlockPath(InstPath(ins));

    // ---------------------------------------------------------------- catalogues
    Dictionary<ulong, BsSkin> _bsSkins; List<Color> _bsColours;

    Dictionary<ulong, BsSkin> BsSkins()
    {
        if (_bsSkins != null) return _bsSkins;
        if (bundles == null) return new();
        if (FerriteReady) return BsSkinsFerrite();   // FerriteAssets.cs: the cooked graph carries the same fields
        var d = new Dictionary<ulong, BsSkin>();
        _bsColours = new List<Color>();
        foreach (var p in new[] { "assets/prefabs/building core/wall/wall.prefab", "assets/prefabs/building core/foundation/foundation.prefab", "assets/prefabs/building core/floor/floor.prefab", "assets/prefabs/building core/roof/roof.prefab" })
        {
            var go = ResolveDataGo(p);
            if (go == null) continue;
            foreach (var (cls, mb) in RootBehaviours(go))
            {
                if (cls != "ConstructionGrade") continue;
                try
                {
                    var t = mb.ToType();
                    if (PPtrOf<AssetStudio.Object>(t["gradeBase"], mb.assetsFile) is not { } gp || !gp.TryGet(out var o) || o is not MonoBehaviour gb || gb.ToType() is not { } gt) continue;
                    ulong id = Convert.ToUInt64(gt["skin"]);
                    if (id == 0 || d.ContainsKey(id)) continue;
                    var s = new BsSkin { Id = id, Grade = Convert.ToInt32(gt["type"]), Key = gb.m_Name ?? "", Colour = Convert.ToInt32(gt["supportsColourChange"]) != 0 };
                    s.Name = string.Join(" ", s.Key.Split('_', ' ', '.').Where(x => x.Length > 0).Select(x => char.ToUpperInvariant(x[0]) + x[1..]));
                    if (AsDict(gt["upgradeMenu"]) is { } um && PPtrOf<Sprite>(um["icon"], gb.assetsFile) is { } ip && ip.TryGet(out Sprite sp)) s.IconSp = sp;
                    d[id] = s;
                    if (s.Colour && _bsColours.Count == 0 && RefPath(t["skinObject"]) is string skp && ResolveDataGo(skp) is { } sgo)
                        foreach (var (c2, m2) in RootBehaviours(sgo))
                            if (c2 == "ConstructionSkin_CustomDetail" && PPtrOf<MonoBehaviour>(m2.ToType()["ColourLookup"], m2.assetsFile) is { } lp && lp.TryGet(out MonoBehaviour lk) && lk.ToType()?["AllColours"] is System.Collections.IList cl)
                                foreach (var c in cl) if (AsDict(c) is { } cd) _bsColours.Add(new Color(Convert.ToSingle(cd["r"]), Convert.ToSingle(cd["g"]), Convert.ToSingle(cd["b"])));
                }
                catch (Exception ex) { GD.PrintErr($"[bskin] grade of {p}: {ex.Message}"); }
            }
        }
        _bsSkins = d;
        GD.Print($"[bskin] {d.Count} building skins ({string.Join(", ", d.Values.Select(s => $"{GradeNames[Math.Clamp(s.Grade, 0, 4)]}:{s.Name}={s.Id}"))}), {_bsColours.Count} container colours");
        return d;
    }
    List<BsSkin> BsSkinsFor(int grade) => BsSkins().Values.Where(s => s.Grade == grade).OrderBy(s => s.Name).ToList();
    string BsSkinName(ulong id) => id == 0 ? "Default" : BsSkins().TryGetValue(id, out var s) ? s.Name : "skin " + id;

    // ---- ferrite catalogue (FerriteAssets.cs helpers) ----
    // The Unity catalogue reads AssetStudio MonoBehaviour fields; the cooked graph carries the same
    // data: ConstructionGrade.gradeBase -> BuildingGrade .asset (skin/type/supportsColourChange/m_Name),
    // and the first colour skin's prefab -> ConstructionSkin_CustomDetail -> ColourLookup -> AllColours.
    // Sprites are not cooked, so the option icons stay empty (the UI falls back to names).

    Dictionary<ulong, BsSkin> BsSkinsFerrite()
    {
        var d = new Dictionary<ulong, BsSkin>();
        _bsColours = new List<Color>();
        foreach (var p in new[] { "assets/prefabs/building core/wall/wall.prefab", "assets/prefabs/building core/foundation/foundation.prefab", "assets/prefabs/building core/floor/floor.prefab", "assets/prefabs/building core/roof/roof.prefab" })
        {
            string bp = p;
            if (!_ferrite.TryFindPath(bp, out _, out _))
            {
                // ferrite stores the Unity paths with its own casing — match by suffix
                string found = null;
                foreach (var q in _ferrite.ListPaths(CookedKind.Prefab))
                    if (q.EndsWith(p, StringComparison.OrdinalIgnoreCase)) { found = q; break; }
                if (found == null) continue;
                bp = found;
            }
            if (FerriteBlobByPath(bp) is not { } blob) continue;
            try { BsSkinsScanBlock(blob, d); }
            catch (Exception ex) { GD.PrintErr($"[bskin] grade of {p}: {ex.Message}"); }
        }
        _bsSkins = d;
        GD.Print($"[bskin] (ferrite) {d.Count} building skins ({string.Join(", ", d.Values.Select(s => $"{GradeNames[Math.Clamp(s.Grade, 0, 4)]}:{s.Name}={s.Id}"))}), {_bsColours.Count} container colours");
        return d;
    }

    unsafe void BsSkinsScanBlock(PinnedBlob blob, Dictionary<ulong, BsSkin> d)
    {
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return;
        ScriptIndexView si = default;
        bool siOk = false;
        if (_ferriteSi != null) { si = FerriteSiView(); siOk = si.IsValid; }
        for (int o = 0; o < ca.ObjectCount; o++)
        {
            if (FerriteClassAt(ca, o, si, siOk) != "ConstructionGrade") continue;
            var gf = ca.FieldsOf(o);
            if (!gf.TryGet("gradeBase"u8, out var gb) || !FerriteTryRef(gb, out var bguid, out _)) continue;
            if (!FerriteBsGrade(bguid, out ulong id, out int type, out bool colour, out string key)) continue;
            if (id == 0 || d.ContainsKey(id)) continue;
            var s = new BsSkin { Id = id, Grade = type, Key = key ?? "", Colour = colour };
            s.Name = string.Join(" ", s.Key.Split('_', ' ', '.').Where(x => x.Length > 0).Select(x => char.ToUpperInvariant(x[0]) + x[1..]));
            d[id] = s;
            if (colour && _bsColours.Count == 0 && gf.TryGet("skinObject"u8, out var so))
            {
                string skp = FerriteRefPathValue(ca, so);
                if (skp != null) BsColoursFromSkin(skp);
            }
        }
    }

    // gradeBase target: BuildingGrade .asset (Data) — skin/type/supportsColourChange/m_Name.
    unsafe bool FerriteBsGrade(AssetGuid guid, out ulong skin, out int type, out bool colour, out string key)
    {
        skin = 0; type = 0; colour = false; key = "";
        if (!FerriteOpenDataRef(guid, out CookedAsset ca)) return false;
        int o = FerriteFirstMb(ca);
        if (o < 0) return false;
        var gf = ca.FieldsOf(o);
        if (gf.TryGet("skin"u8, out var sv)) skin = FerriteULong(sv);
        if (gf.TryGet("type"u8, out var tv))
        {
            if (FerriteInt(tv, out int t)) type = t;
            else if (FerriteSingle(tv, out float f)) type = (int)f;
        }
        colour = FerriteFieldBool(ca, gf, "supportsColourChange"u8, false);
        key = FerriteText(ca, gf, "m_Name"u8) ?? "";
        return skin != 0 || type != 0;
    }

    // ConstructionSkin_CustomDetail on the skin prefab -> ColourLookup .asset -> AllColours {r,g,b}.
    unsafe void BsColoursFromSkin(string skinPath)
    {
        if (FerriteBlobByPath(skinPath) is not { } blob) return;
        if (!CookedAsset.TryOpen(blob.Pointer, blob.Length, out CookedAsset ca)) return;
        ScriptIndexView si = default;
        bool siOk = false;
        if (_ferriteSi != null) { si = FerriteSiView(); siOk = si.IsValid; }
        for (int o = 0; o < ca.ObjectCount; o++)
        {
            if (FerriteClassAt(ca, o, si, siOk) != "ConstructionSkin_CustomDetail") continue;
            var gf = ca.FieldsOf(o);
            if (!gf.TryGet("ColourLookup"u8, out var cv) || !FerriteTryRef(cv, out var lg, out _)) continue;
            if (!FerriteOpenDataRef(lg, out CookedAsset lca)) continue;
            int lo = FerriteFirstMb(lca);
            if (lo < 0) continue;
            var lgf = lca.FieldsOf(lo);
            if (!lgf.TryGet("AllColours"u8, out var av) || av.Kind != CookedValueKind.List || !av.TryGetBlock(out var cols)) continue;
            for (int i = 0; i < cols.Count; i++)
            {
                var c = cols[i];
                if (c.Kind != CookedValueKind.Map || !c.TryGetBlock(out var cm)) continue;
                if (cm.TryGet("r"u8, out var rv) && cm.TryGet("g"u8, out var gv) && cm.TryGet("b"u8, out var bv)
                    && FerriteSingle(rv, out float cr) && FerriteSingle(gv, out float cg) && FerriteSingle(bv, out float cb))
                    _bsColours.Add(new Color(cr, cg, cb));
            }
        }
    }

    readonly List<BsWp>[] _bsWp = new List<BsWp>[4];
    List<BsWp> BsWallpapers(int cat)
    {
        if (cat < 1 || cat > 3) return new();
        if (_bsWp[cat] != null) return _bsWp[cat];
        var l = new List<BsWp> { new BsWp { Id = 0, Name = "Plain" } };
        if (bundles == null) return l;
        try
        {
            var go = ResolveDataGo(BsWpItems[cat]);
            if (go != null)
                foreach (var (cls, mb) in RootBehaviours(go))
                {
                    if (cls != "ItemDefinition" || ItemSkinList(mb.ToType()) is not System.Collections.IList sl) continue;
                    foreach (var s in sl)
                    {
                        if (AsDict(s) is not { } sd || sd["name"] is not string an || an.Length == 0) continue;
                        var w = new BsWp { Id = Convert.ToUInt64(Convert.ToInt64(sd["id"])), Asset = an, Name = System.IO.Path.GetFileNameWithoutExtension(an).Replace(".skin", "") };
                        try
                        {
                            if (OfAsset(an)?.ToType() is { } st)
                            {
                                if (PhraseText(st["displayName"]) is string dn && dn.Trim().Length > 0) w.Name = dn.Trim();
                                if (PPtrOf<Sprite>(st["icon"], OfAsset(an).assetsFile) is { } ip && ip.TryGet(out Sprite sp)) w.IconSp = sp;
                            }
                        }
                        catch { }
                        l.Add(w);
                    }
                }
        }
        catch (Exception ex) { GD.PrintErr($"[bskin] wallpapers {BsCatNames[cat]}: {ex.Message}"); }
        var dup = l.GroupBy(w => w.Name).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1));
        foreach (var w in dup) w.Name += $" ({w.Id})";
        l = l.Take(1).Concat(l.Skip(1).OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        GD.Print($"[bskin] {l.Count - 1} {BsCatNames[cat]} wallpapers");
        return _bsWp[cat] = l;
    }
    string BsWpName(int cat, long id) => id < 0 ? "None" : BsWallpapers(cat).FirstOrDefault(w => w.Id == (ulong)id)?.Name ?? "Custom " + id;

    // WallpaperSettings: block prefab path → wallpaper category per side (0 = none)
    Dictionary<string, int[]> _bsCats;
    int BsCategory(string blockPath, int side)
    {
        if (blockPath == null) return 0;
        if (_bsCats == null)
        {
            _bsCats = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                var a = OfAsset(BsSettingsAsset); var t = a?.ToType();
                // the game's order: Wallpapers, Ceilings, Floorings (first match wins)
                foreach (var (field, cat) in new[] { ("Wallpapers", 1), ("Ceilings", 3), ("Floorings", 2) })
                {
                    if (t?[field] is not System.Collections.IList list) continue;
                    foreach (var e in list)
                    {
                        if (AsDict(e) is not { } ed || PPtrOf<MonoBehaviour>(ed["BuildingBlock"], a.assetsFile) is not { } bp || !bp.TryGet(out MonoBehaviour bb) || !bb.m_GameObject.TryGet(out var bgo)) continue;
                        int flags = Convert.ToInt32(ed["side"]);
                        string path = BsBlockPathOf(bgo.m_Name);
                        if (path == null) continue;
                        if (!_bsCats.TryGetValue(path, out var arr)) _bsCats[path] = arr = new int[2];
                        for (int s = 0; s < 2; s++) if ((flags & (s + 1)) != 0 && arr[s] == 0) arr[s] = cat;
                    }
                }
            }
            catch (Exception ex) { GD.PrintErr($"[bskin] wallpaper settings: {ex.Message}"); }
            GD.Print($"[bskin] wallpaper settings: {string.Join(", ", _bsCats.Select(kv => $"{System.IO.Path.GetFileNameWithoutExtension(kv.Key)}={BsCatNames[kv.Value[0]]}/{BsCatNames[kv.Value[1]]}"))}");
        }
        return _bsCats.TryGetValue(blockPath, out var c) ? c[Math.Clamp(side, 0, 1)] : 0;
    }
    string BsBlockPathOf(string goName)
    {
        if (string.IsNullOrEmpty(goName)) return null;
        if (goName.Contains('/')) return goName.ToLowerInvariant();
        string tail = "/" + goName + ".prefab";
        return _allPaths.FirstOrDefault(p => p.StartsWith("assets/prefabs/building core/", StringComparison.OrdinalIgnoreCase) && p.EndsWith(tail, StringComparison.OrdinalIgnoreCase));
    }

    // small option icons (sprites can share an atlas: each texture is decoded once)
    readonly Dictionary<(string, long), Image> _bsAtlas = new();
    Texture2D BsIcon(Sprite sp)
    {
        if (sp == null) return null;
        try
        {
            var texPtr = sp.m_RD?.texture; var rect = sp.m_RD?.textureRect;
            if (sp.m_SpriteAtlas != null && sp.m_SpriteAtlas.TryGet(out var atlas) && atlas.m_RenderDataMap != null && atlas.m_RenderDataMap.TryGetValue(sp.m_RenderDataKey, out var ad)) { texPtr = ad.texture; rect = ad.textureRect; }
            if (texPtr == null || rect == null || !texPtr.TryGet(out var t2)) return null;
            var key = (t2.assetsFile?.fileName ?? "", t2.m_PathID);
            if (!_bsAtlas.TryGetValue(key, out var full)) _bsAtlas[key] = full = SmallMip(t2, t2.m_Width);
            if (full == null) return null;
            int x = Mathf.Clamp(Mathf.FloorToInt(rect.x), 0, full.GetWidth() - 1), y = Mathf.Clamp(Mathf.FloorToInt(rect.y), 0, full.GetHeight() - 1);
            int w = Mathf.Clamp(Mathf.CeilToInt(rect.width), 1, full.GetWidth() - x), h = Mathf.Clamp(Mathf.CeilToInt(rect.height), 1, full.GetHeight() - y);
            var img = full.GetRegion(new Rect2I(x, y, w, h));
            img.FlipY();
            img.Resize(22, 22, Image.Interpolation.Bilinear);
            return ImageTexture.CreateFromImage(img);
        }
        catch { return null; }
    }
    Texture2D BsSkinIcon(BsSkin s) { if (!s.IconTried) { s.IconTried = true; s.Icon = BsIcon(s.IconSp); } return s.Icon; }
    Texture2D BsWpIcon(BsWp w) { if (!w.IconTried) { w.IconTried = true; w.Icon = BsIcon(w.IconSp); } return w.Icon; }
    static Texture2D BsSwatch(Color c)
    {
        var img = Image.CreateEmpty(22, 22, false, Image.Format.Rgba8);
        img.Fill(c); for (int i = 0; i < 22; i++) { img.SetPixel(i, 0, Colors.Black); img.SetPixel(i, 21, Colors.Black); img.SetPixel(0, i, Colors.Black); img.SetPixel(21, i, Colors.Black); }
        return ImageTexture.CreateFromImage(img);
    }

    // ---------------------------------------------------------------- rendering hooks (AddBlockSkin)
    // Skin prefab for a block's (grade, skin) when it has a skin record; null = the normal one. Also arms the wallpaper context.
    string BuildingSkinsSkinPath(Node3D root, BlockInfo bi, string path, int grade)
    {
        _bsCtx = root != null && _bsByNode.TryGetValue(root, out var r) && !r.Empty ? r : null;
        if (_bsCtx == null) return null;
        string sp = _bsCtx.Skin != 0 ? bi.Grades.FirstOrDefault(g => g.type == grade && g.skin == _bsCtx.Skin && g.path != null).path : null;
        _bsCtxTint = sp != null && _bsCtx.Colour > 0 && BsSkins().TryGetValue(_bsCtx.Skin, out var sk) && sk.Colour ? sp : null;   // colour only on its own skin
        if (_bsCtx.HasWp) _skinScan.Remove(sp ?? BlockSkinPath(bi, path, grade));   // conditionals depend on the wallpapers: scan again
        return sp;
    }

    // ModelConditionTest_Wallpaper with the block's wallpapers (null = no record: the isolated answer)
    bool? BuildingSkinsWallTest(System.Collections.IDictionary t)
    {
        if (_bsCtx == null) return null;
        bool F(string f) { try { return t != null && t.Contains(f) && Convert.ToInt32(t[f]) != 0; } catch { return false; } }
        bool has = _bsCtx.W(F("softSide") ? 0 : 1) >= 0;
        return F("wantsWallpaper") ? has : !has;
    }

    // After the skin is drawn: container colour + wallpaper models of the sides that have one.
    void BuildingSkinsAfterSkin(Node3D root, Node3D holder, GameObject sgo, string sp, string blockPath)
    {
        var rec = _bsCtx;
        if (rec == null) return;
        try
        {
            if (rec.Colour > 0 && _bsCtxTint != null && _bsCtxTint == sp) BsTint(holder, rec.Colour);   // not when the grade has no such skin (normal look)
            if (rec.HasWp) BsAddWallpapers(blockPath, holder, sgo, rec);
        }
        catch (Exception ex) { GD.PrintErr($"[bskin] {ex.Message}"); }
        finally { _bsCtx = null; _bsCtxTint = null; if (rec.HasWp) _skinScan.Remove(sp); }
    }

    // Container colour = the detail blend layer's _DetailColor (ConstructionSkin_CustomDetail): the paint on the outside. The
    // layer is the NextPass LayerBlend.cs builds (col[0]); a tinted copy of the base material + pass per (material, colour).
    // Without any layer pass (no detail layer read) the base albedo is tinted instead.
    readonly Dictionary<(Material, uint), Material> _bsTintMats = new();
    int BsTint(Node3D holder, uint colour)
    {
        BsSkins();
        if (_bsColours == null || colour < 1 || colour > _bsColours.Count) return 0;
        var c = _bsColours[(int)colour - 1];
        var surfs = new List<(MeshInstance3D mi, int k, StandardMaterial3D sm)>();
        foreach (var n in holder.FindChildren("*", "MeshInstance3D", true, false))
            if (n is MeshInstance3D mi && mi.Mesh != null)
                for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++)
                    if ((mi.GetSurfaceOverrideMaterial(k) ?? mi.Mesh.SurfaceGetMaterial(k)) is StandardMaterial3D sm && !_bsTintMats.ContainsValue(sm)) surfs.Add((mi, k, sm));
        bool layered = surfs.Any(s => IsLayerPass(s.sm.NextPass));
        int done = 0;
        foreach (var (mi, k, sm) in surfs)
        {
            if (layered && !IsLayerPass(sm.NextPass)) continue;
            if (!_bsTintMats.TryGetValue((sm, colour), out var tm))
            {
                var d = (StandardMaterial3D)sm.Duplicate();
                if (layered)
                {
                    var p = (ShaderMaterial)sm.NextPass.Duplicate();
                    var col = new Godot.Collections.Array(p.GetShaderParameter("col").AsGodotArray());
                    var c0 = col.Count > 0 ? col[0].AsVector4() : Godot.Vector4.Zero;
                    if (col.Count == 0) col.Add(c0);
                    col[0] = new Godot.Vector4(SrgbToLin(c.R), SrgbToLin(c.G), SrgbToLin(c.B), c0.W);
                    p.SetShaderParameter("col", col);
                    p.SetMeta("bskin_colour", (int)colour);
                    d.NextPass = p;
                }
                else d.AlbedoColor = new Color(sm.AlbedoColor.R * c.R, sm.AlbedoColor.G * c.G, sm.AlbedoColor.B * c.B, sm.AlbedoColor.A);
                _bsTintMats[(sm, colour)] = tm = d;
            }
            mi.SetSurfaceOverrideMaterial(k, tm);
            done++;
        }
        return done;
    }
    // record's colour shows on this block: a colour skin that exists for the block's current grade
    bool BsColourApplies(Inst ins, BsRec r)
    {
        if (r == null || r.Colour == 0 || r.Skin == 0 || !BsSkins().TryGetValue(r.Skin, out var sk) || !sk.Colour) return false;
        int g = BlockGrade(ins);
        return BlockInfoFor(null, InstPath(ins))?.Grades.Any(x => x.type == g && x.skin == r.Skin) == true;
    }

    sealed class BsWpModel { public string Prefab; public bool Soft; public Transform3D Xf; public List<(string cls, System.Collections.IDictionary t, MonoBehaviour mb)> Tests = new(); }
    readonly Dictionary<string, List<BsWpModel>> _bsWpModels = new(StringComparer.OrdinalIgnoreCase);
    List<BsWpModel> BsWpModels(GameObject sgo, string skinPath)
    {
        if (_bsWpModels.TryGetValue(skinPath ?? "", out var l)) return l;
        l = new List<BsWpModel>();
        void Walk(GameObject go, Transform3D xf, int depth)
        {
            go.EnsureLinks();
            if (go.m_Transform == null || depth > 12) return;
            foreach (var cr in go.m_Transform.m_Children)
            {
                if (!cr.TryGet(out AssetStudio.Transform ct) || !ct.m_GameObject.TryGet<GameObject>(out var cgo)) continue;
                cgo.EnsureLinks();
                var cxf = xf * LocalTransform(ct);
                BsWpModel m = null; var tests = new List<(string, System.Collections.IDictionary, MonoBehaviour)>();
                foreach (var (cls, mb) in RootBehaviours(cgo))
                {
                    System.Collections.IDictionary t = null; try { t = mb.ToType(); } catch { }
                    if (cls == "ConditionalModelWallpaper" && t != null) m = new BsWpModel { Prefab = RefPath(t["prefab"]), Soft = Convert.ToInt32(t["softSide"]) != 0, Xf = cxf };
                    else if (cls.StartsWith("ModelConditionTest_", StringComparison.Ordinal)) tests.Add((cls, t, mb));
                }
                if (m != null && m.Prefab != null) { m.Tests = tests; l.Add(m); continue; }
                Walk(cgo, cxf, depth + 1);
            }
        }
        if (sgo != null) Walk(sgo, Transform3D.Identity, 0);
        return _bsWpModels[skinPath ?? ""] = l;
    }

    void BsAddWallpapers(string blockPath, Node3D holder, GameObject sgo, BsRec rec)
    {
        if (FerriteReady) sgo = ResolveDataGo(holder.GetMeta("rb_block_path", "").AsString()) ?? sgo;   // the build's stand-in object has no children: the shim's graph does
        foreach (var m in BsWpModels(sgo, holder.GetMeta("rb_block_path", "").AsString()))
        {
            int side = m.Soft ? 0 : 1;
            long wp = rec.W(side);
            if (wp < 0) continue;
            if (!m.Tests.All(x => CondTestPassesRef(x.cls, x.t, x.mb))) continue;   // e.g. triangle-wall wallpapers only on triangle walls
            var wgo = ResolveDataGo(m.Prefab);
            if (wgo == null) continue;
            var cn = new Node3D { Name = $"BlockWallpaper{side}", Transform = m.Xf };
            cn.SetMeta("rb_wallpaper", $"{side}:{wp}");
            holder.AddChild(cn);
            bool was = _blockSkinBuild; _blockSkinBuild = true;
            try { int budget = MaxPrefabGameObjects; Recurse(wgo, cn, true, ref budget, new HashSet<long>()); }
            finally { _blockSkinBuild = was; }
            int cat = BsCategory(blockPath, side);
            if (wp > 0 && cat > 0) BsSkinWallpaper(cn, cat, (ulong)wp);
        }
    }

    readonly Dictionary<(int, ulong), List<(string from, PPtr<ASMMat> to)>> _bsWpSwaps = new();
    List<(string from, PPtr<ASMMat> to)> BsWpSwaps(int cat, ulong id)
    {
        if (_bsWpSwaps.TryGetValue((cat, id), out var l)) return l;
        l = new();
        try
        {
            var w = BsWallpapers(cat).FirstOrDefault(x => x.Id == id);
            var sk = w != null && w.Asset != "" ? OfAsset(w.Asset) : null; var d = sk?.ToType();
            if (d != null && PPtrOf<MonoBehaviour>(d["Skinnable"], sk.assetsFile) is { } spp && spp.TryGet(out var skn) && skn.ToType()?["Groups"] is System.Collections.IList groups && d["Materials"] is System.Collections.IList mats)
                for (int i = 0; i < groups.Count && i < mats.Count; i++)
                    if (PPtrOf<ASMMat>(AsDict(groups[i])?["Material"], skn.assetsFile) is { } fp && fp.TryGet(out ASMMat from) && PPtrOf<ASMMat>(mats[i], sk.assetsFile) is { } tp)
                        l.Add((from.m_Name ?? "", tp));
        }
        catch (Exception ex) { GD.PrintErr($"[bskin] wallpaper skin {id}: {ex.Message}"); }
        return _bsWpSwaps[(cat, id)] = l;
    }

    int BsSkinWallpaper(Node3D n, int cat, ulong id)
    {
        var swaps = BsWpSwaps(cat, id);
        int done = 0;
        if (swaps.Count == 0) return CustomImagesWallpaper(n, cat, id);   // CustomImages.cs: custom picture with this workshop id
        foreach (var c in n.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (c is not MeshInstance3D mi || mi.Mesh == null) continue;
            for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++)
            {
                var m = mi.GetSurfaceOverrideMaterial(k) ?? mi.Mesh.SurfaceGetMaterial(k);
                string nm = m?.ResourceName ?? "";
                foreach (var (from, to) in swaps)
                    if (nm == from || (swaps.Count == 1 && from.Length > 0)) { if (GetMaterial(to) is { } tm) { mi.SetSurfaceOverrideMaterial(k, tm); done++; } break; }
            }
        }
        return done;
    }

    // ---------------------------------------------------------------- records (undoable)
    void BsSetRaw(Inst ins, BsRec rec, bool rebuild = true)
    {
        if (ins == null) return;
        if (rec == null || rec.Empty) { _bs.Remove(ins); if (ins.Node != null) _bsByNode.Remove(ins.Node); }
        else { _bs[ins] = rec; if (ins.Node != null) _bsByNode[ins.Node] = rec; }
        if (rebuild) BsRebuild(ins);
    }

    void BsRebuild(Inst ins)
    {
        if (!InstAlive(ins)) return;
        if (ins.Node.IsInsideTree() && BpDefFor(InstPath(ins)) != null) BpRefreshSkins(new[] { ins });   // keeps its joins
        else ApplyBlockGrade(ins, BlockGrade(ins));
        ins.Modified = true;
        if (_selected == ins) BuildingSkinsSyncInsp();
    }

    sealed class BsOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly BsRec before, after;
        public string Label => "building skin";
        public BsOp(Main m, Inst ins, BsRec b, BsRec a) { this.m = m; this.ins = ins; before = b?.Clone(); after = a?.Clone(); }
        public void DoUndo() => m.BsSetRaw(ins, before?.Clone());
        public void DoRedo() => m.BsSetRaw(ins, after?.Clone());
    }

    // change blocks' records with `edit` (one undo step); returns the number changed
    int BsEdit(IEnumerable<Inst> blocks, Action<Inst, BsRec> edit, string what)
    {
        if (CoopViewOnly) { if (_status != null) _status.Text = "View only: you can't change building skins"; return 0; }
        var ops = new List<IUndoable>();
        foreach (var ins in blocks.Distinct().ToList())
        {
            if (!BsBlock(ins)) continue;
            var before = BsOf(ins)?.Clone(); var after = before?.Clone() ?? new BsRec();
            edit(ins, after);
            if (after.Same(before ?? new BsRec())) continue;
            BsSetRaw(ins, after);
            ops.Add(new BsOp(this, ins, before, after));
        }
        if (ops.Count == 1) Push(ops[0]); else if (ops.Count > 1) Push(new CompositeOp($"{what} x{ops.Count}", ops));
        GD.Print($"[bskin] {what}: {ops.Count} block(s)");
        return ops.Count;
    }

    // ---------------------------------------------------------------- choices (planner): per grade skin, colour, wallpaper per kind
    // skin: -1 = leave as is, 0 = default, else skin id. Wallpaper picks [wall soft, wall hard, flooring, ceiling]:
    // -2 = leave as is, -1 = none (remove), 0 = plain, else skin id. Colour: -1 leave, 0 random, 1..N.
    readonly long[] _bsPickSkin = { -1, -1, -1, -1, -1 };
    long _bsPickColour = -1;
    readonly long[] _bsPickWp = { -2, -2, -2, -2 };
    bool _bsPaint;

    // wallpaper pick slot of a block side: 0/1 wall soft/hard, 2 flooring, 3 ceiling, -1 none
    int BsSlot(string blockPath, int side) => BsCategory(blockPath, side) switch { 1 => side, 2 => 2, 3 => 3, _ => -1 };

    // apply the current choices to a record ("leave as is" keeps the record's value; new blocks start empty)
    void BsApplyPicks(Inst ins, BsRec r)
    {
        int g = Math.Clamp(BlockGrade(ins), 0, 4);
        long s = _bsPickSkin[g];
        if (s >= 0)
        {
            bool has = s == 0 || (BlockInfoFor(null, InstPath(ins))?.Grades.Any(x => x.type == g && x.skin == (ulong)s) ?? false);
            if (has) r.Skin = (ulong)s;
        }
        bool colourSkin = r.Skin != 0 && BsSkins().TryGetValue(r.Skin, out var sk) && sk.Colour;
        if (!colourSkin) r.Colour = 0; else if (_bsPickColour >= 0) r.Colour = (uint)_bsPickColour;
        string path = InstPath(ins);
        for (int side = 0; side < 2; side++)
        {
            int slot = BsSlot(path, side);
            if (slot < 0) { r.SetW(side, -1); continue; }
            long w = _bsPickWp[slot];
            if (w >= -1) r.SetW(side, w);
        }
    }

    // Hook (BpCreate): a block built with the planner takes the current choices (part of its placement undo step)
    void BuildingSkinsOnBuilt(Inst ins, int grade)
    {
        if (!BsBlock(ins)) return;
        var r = new BsRec();
        BsApplyPicks(ins, r);
        if (!r.Empty) BsSetRaw(ins, r, false);
    }

    // ---------------------------------------------------------------- load / save (RustBuild data blob)
    void BuildingSkinsReset() { _bs.Clear(); _bsByNode.Clear(); _bsUnmatched.Clear(); _bsLoadInfo = ""; }

    void BuildingSkinsLoadXml(XElement root)
    {
        BuildingSkinsReset();
        var el = root?.Element("bskins");
        if (el == null) return;
        var cands = new Dictionary<uint, List<Inst>>();
        foreach (var ins in instances) if (BsBlock(ins)) { if (!cands.TryGetValue(ins.Id, out var l)) cands[ins.Id] = l = new(); l.Add(ins); }
        int ok = 0;
        var redo = new List<Inst>();
        foreach (var b in el.Elements("b"))
        {
            uint id = uint.TryParse((string)b.Attribute("id"), out var u) ? u : 0;
            var pos = new Vector3(PF(b.Attribute("x")), PF(b.Attribute("y")), PF(b.Attribute("z")));
            var rec = BsRecFrom(b);
            Inst hit = null; float best = 0.05f;
            if (cands.TryGetValue(id, out var l)) foreach (var c in l) { if (_bs.ContainsKey(c)) continue; float d = UnityPos(c.Node).DistanceTo(pos); if (d < best) { best = d; hit = c; } }
            if (hit == null || rec.Empty) { if (!rec.Empty) _bsUnmatched.Add(new XElement(b)); continue; }
            _bs[hit] = rec; _bsByNode[hit.Node] = rec; redo.Add(hit); ok++;
        }
        foreach (var ins in redo) { bool m = ins.Modified; ApplyBlockGrade(ins, BlockGrade(ins)); ins.Modified = m; }
        _bsLoadInfo = $"{ok} block(s) with skins / wallpapers, {_bsUnmatched.Count} kept for blocks not shown";
        GD.Print($"[bskin] {_bsLoadInfo}");
    }

    static BsRec BsRecFrom(XElement b)
    {
        var r = new BsRec();
        if (ulong.TryParse((string)b.Attribute("skin"), out var s)) r.Skin = s;
        if (uint.TryParse((string)b.Attribute("colour"), out var c)) r.Colour = c;
        if (long.TryParse((string)b.Attribute("w0"), out var w0) && w0 >= 0) r.W0 = w0;
        if (long.TryParse((string)b.Attribute("w1"), out var w1) && w1 >= 0) r.W1 = w1;
        return r;
    }

    XElement BsXml(Inst ins, BsRec r)
    {
        var rootXf = ins.Node.IsInsideTree() ? ins.Node.GlobalTransform : ins.Node.Transform;
        string path = InstPath(ins);
        uint id = ins.Id != 0 ? ins.Id : (pathToId.TryGetValue(path, out var pid) ? pid : (pool.TryGetId(path) ?? 0u));
        var pd = !ins.Modified && ins.Orig != null ? ins.Orig : UnityPd(rootXf, id, "Decor");   // the position SaveBlockInst writes
        var e = new XElement("b", new XAttribute("id", id), new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)));
        if (r.Skin != 0) e.Add(new XAttribute("skin", r.Skin));
        if (BsColourApplies(ins, r)) e.Add(new XAttribute("colour", r.Colour));   // only on a colour skin of the block's grade
        if (r.W0 >= 0) e.Add(new XAttribute("w0", r.W0));
        if (r.W1 >= 0) e.Add(new XAttribute("w1", r.W1));
        e.Add(new XAttribute("prefab", path ?? ""));
        if (LiveServerBlocksIsEntityBlock(ins)) e.Add(new XAttribute("grade", BlockGrade(ins)));   // LiveServerBlocks.cs: written as an entity, the plugin sets this grade
        return e;
    }

    // Hook (WriteMapExtBlob): <bskins> into the RustBuild data; returns the number written
    int BuildingSkinsWriteXml(XElement root)
    {
        var el = new XElement("bskins");
        foreach (var (ins, r) in _bs) if (BsBlock(ins) && ins.Node.IsInsideTree() && !r.Empty) el.Add(BsXml(ins, r));
        foreach (var u in _bsUnmatched) el.Add(new XElement(u));
        if (!el.HasElements) return 0;
        root.Add(el);
        GD.Print($"[bskin] wrote {el.Elements().Count()} building skin record(s)");
        return el.Elements().Count();
    }

    // ---------------------------------------------------------------- co-op: item kind "bskin" (one item per block with a record)
    List<(object, byte[])> CoopBskinItems()
    {
        var l = new List<(object, byte[])>();
        foreach (var (ins, r) in _bs.Where(kv => !kv.Value.Empty && CoopLive(kv.Key)).OrderBy(kv => NetIdOf(kv.Key), StringComparer.Ordinal))
        {
            var e = new XElement("b");
            if (r.Skin != 0) e.Add(new XAttribute("skin", r.Skin));
            if (r.Colour != 0) e.Add(new XAttribute("colour", r.Colour));
            if (r.W0 >= 0) e.Add(new XAttribute("w0", r.W0));
            if (r.W1 >= 0) e.Add(new XAttribute("w1", r.W1));
            l.Add((ins, Utf8(e.ToString(SaveOptions.DisableFormatting))));
        }
        return l;
    }
    string CoopBskinId(object o) => o is Inst ins ? "bs:" + NetIdOf(ins) : null;
    Inst CoopBskinInst(string id) => id != null && id.StartsWith("bs:") && _coopById.TryGetValue(id[3..], out var ins) && InstAlive(ins) ? ins : null;

    void CoopRebuildBskin(List<CoopMerge> merged, List<CoopMerge> removed)
    {
        foreach (var m in removed) { var ins = CoopBskinInst(m.Id); if (ins != null) BsSetRaw(ins, null); }
        foreach (var m in merged)
        {
            if (!m.Changed) continue;
            var ins = CoopBskinInst(m.Id);
            if (ins == null) { GD.Print($"[coop] bskin: no block for {m.Id}"); continue; }
            BsSetRaw(ins, BsRecFrom(XElement.Parse(Utf8s(m.D)))); m.O = ins;
        }
    }
}
