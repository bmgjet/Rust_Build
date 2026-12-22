using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// skin37: custom images (sprays, wallpapers, item icons) kept in the map, and spray decals placed on surfaces.
//  - Images: Tools ▸ Skin Editor (SkinEditor.cs): PNG / JPG / WebP / BMP, cropped / scaled / rotated to the game's size (spray 512²,
//    wallpaper 1024², icon 512²), stored as PNG in the RustBuild data (<skin37><image id name type ws w h>base64</image>), one
//    undo step per change, co-op kind "skin37". An image with a Steam Workshop ID (published from the editor, WorkshopPublish.cs, or
//    typed in) is what the game shows; without one it is a Rust Build preview only (sprays then show the game's default spray).
//  - Sprays: the game's spray can decal entity (assets/prefabs/tools/spraycan/sprays/spray.decal.prefab, SprayCanSpray_Decal) placed
//    as a map entity like SprayCan.CreateSpray does: position on the surface, rotation LookRotation(up in the surface, normal) ·
//    Euler(0,0,90) (local X = surface normal, image up = local +Z, right = local −Y; the DeferredDecal child projects a 1 m box),
//    scale (1, s, s) (SprayScale; networked: networkEntityScale). Skin = entity skin ID in the entity record (ExtRec.Skin: built-in
//    ids from spray.decal.item.prefab ItemDefinition.skins, or a workshop id), a custom image link in <skin37><spray …/>. The
//    editor draws the picture on a quad ("RBSpray"); RustBuildHelper (region skin37) networks the scale and keeps map sprays
//    from rain / decay.
public partial class Main
{
    public const string SkSprayPath = "assets/prefabs/tools/spraycan/sprays/spray.decal.prefab";
    const string SkSprayItem = "assets/prefabs/tools/spraycan/sprays/spray.decal.item.prefab";
    public const int SkSpray = 0, SkWall = 1, SkFloor = 2, SkCeil = 3, SkIcon = 4;
    static readonly string[] SkTypeNames = { "Spray decal", "Wallpaper (wall)", "Wallpaper (floor)", "Wallpaper (ceiling)", "Item icon" };
    static readonly string[] SkWsTypes = { "Spray Can Decal", "Wallpaper Wall", "Wallpaper Flooring", "Wallpaper Ceiling", null };   // workshop manifest ItemType / tag
    static readonly int[] SkSizes = { 512, 1024, 1024, 1024, 512 };
    const int SkMaxPng = 2_500_000;          // one image (PNG bytes)
    const int SkMaxLib = 24_000_000;         // all images of a map

    sealed class SkImg
    {
        public int Id, Type, W, H; public string Name = ""; public ulong Ws; public byte[] Png; public ImageTexture Tex;
        public SkImg Clone() => (SkImg)MemberwiseClone();
    }
    sealed class SkState { public List<SkImg> Lib; public Dictionary<Inst, int> Sprays; }

    List<SkImg> _skLib = new();
    Dictionary<Inst, int> _skSprayImg = new();
    int _skVer, _skNextId = 1;
    string _skLoadInfo = "";
    readonly List<(string net, int img)> _skPending = new();   // co-op: spray links whose prefab has not arrived yet

    SkImg SkById(int id) => id <= 0 ? null : _skLib.FirstOrDefault(i => i.Id == id);
    static bool SkIsWallpaper(int t) => t is SkWall or SkFloor or SkCeil;

    ImageTexture SkTex(SkImg i)
    {
        if (i == null) return null;
        if (i.Tex != null) return i.Tex;
        var im = new Image();
        if (i.Png == null || im.LoadPngFromBuffer(i.Png) != Error.Ok || im.IsEmpty()) return null;
        im.GenerateMipmaps();
        return i.Tex = ImageTexture.CreateFromImage(im);
    }

    // bottom row first, for the game's meshes (wallpaper models keep the game's UVs)
    readonly Dictionary<int, (int ver, ImageTexture t)> _skFlipped = new();
    ImageTexture SkTexFlipped(SkImg i)
    {
        if (i == null || i.Png == null) return null;
        int key = i.Png.GetHashCode();
        if (_skFlipped.TryGetValue(i.Id, out var c) && c.ver == key) return c.t;
        var im = new Image();
        if (im.LoadPngFromBuffer(i.Png) != Error.Ok) return null;
        im.FlipY(); im.GenerateMipmaps();
        var t = ImageTexture.CreateFromImage(im);
        _skFlipped[i.Id] = (key, t);
        return t;
    }

    // ---------------------------------------------------------------- state + undo
    SkState SkSnap() => new() { Lib = _skLib.Select(i => i.Clone()).ToList(), Sprays = new Dictionary<Inst, int>(_skSprayImg) };
    void SkRestore(SkState s)
    {
        _skLib = s.Lib.Select(i => i.Clone()).ToList(); _skSprayImg = new Dictionary<Inst, int>(s.Sprays);
        _skNextId = Math.Max(_skNextId, _skLib.Count == 0 ? 1 : _skLib.Max(i => i.Id) + 1);
        SkChanged();
    }
    sealed class SkOp : IUndoable
    {
        readonly Main m; readonly SkState before, after; readonly string label;
        public string Label => label;
        public SkOp(Main m, SkState b, SkState a, string label) { this.m = m; before = b; after = a; this.label = label; }
        public void DoUndo() => m.SkRestore(before);
        public void DoRedo() => m.SkRestore(after);
    }
    // change the library / spray links as one undo step
    void SkEdit(string label, Action change, List<IUndoable> into = null)
    {
        var b = SkSnap();
        change();
        var a = SkSnap();
        SkChanged();
        var op = new SkOp(this, b, a, label);
        if (into != null) into.Add(op); else Push(op);
    }
    void SkChanged()
    {
        _skVer++;
        foreach (var i in _skLib) if (i.Ws != 0 && SkIsWallpaper(i.Type)) _bsCustomWp.Add((long)i.Ws);   // CustomWallpaper.cs: listed as "Custom <id>"
        SkUiRefresh(); SprUiRefresh();
    }

    // ---------------------------------------------------------------- built-in sprays (ItemDefinition.skins of the spray decal item)
    sealed class SkBuiltin { public ulong Id; public string Name; public Texture2D Tex; Texture2D _icon; public Texture2D Icon => _icon ??= SkUprightIcon(Tex); }
    // game textures are stored bottom row first (they render right on the game's UVs): an upright 64² copy for lists
    static Texture2D SkUprightIcon(Texture2D t)
    {
        try
        {
            var im = t?.GetImage(); if (im == null || im.IsEmpty()) return t;
            im = (Image)im.Duplicate(); if (im.IsCompressed()) im.Decompress(); im.ClearMipmaps();
            im.FlipY(); im.Resize(64, 64, Image.Interpolation.Bilinear);
            return ImageTexture.CreateFromImage(im);
        }
        catch { return t; }
    }
    List<SkBuiltin> _skBuiltins;
    List<SkBuiltin> SkBuiltins()
    {
        if (_skBuiltins != null) return _skBuiltins;
        if (bundles == null || pool == null || pool.Count == 0) return new List<SkBuiltin>();
        var l = new List<SkBuiltin>();
        try
        {
            // skin 0: the decal's own material (SprayCanSpray_Decal.DefaultMaterial)
            Texture2D def = null;
            var dgo = ResolveDataGo(SkSprayPath);
            if (dgo != null) foreach (var (cls, mb) in RootBehaviours(dgo))
                    if (cls == "SprayCanSpray_Decal" && PPtrOf<ASMMat>(mb.ToType()?["DefaultMaterial"], mb.assetsFile) is { } dp && dp.TryGet(out ASMMat dm)) def = SkMainTex(dm);
            l.Add(new SkBuiltin { Id = 0, Name = "Default (Rust logo)", Tex = def });
            var igo = ResolveDataGo(SkSprayItem);
            if (igo != null) foreach (var (cls, mb) in RootBehaviours(igo))
                {
                    if (cls != "ItemDefinition" || ItemSkinList(mb.ToType()) is not System.Collections.IList sl) continue;   // FerriteSkins.cs
                    foreach (var s in sl)
                    {
                        if (AsDict(s) is not { } sd || sd["name"] is not string an || an.Length == 0) continue;
                        var b = new SkBuiltin { Id = Convert.ToUInt64(Convert.ToInt64(sd["id"])), Name = System.IO.Path.GetFileNameWithoutExtension(an).Replace(".itemskin", "") };
                        var sk = OfAsset(an); var d = sk?.ToType();
                        if (d != null)
                        {
                            // the game copied "Jungle Skull" into several DLC sprays: a repeated name takes the asset's name instead
                            if (PhraseText(d["displayName"]) is string dn && dn.Trim().Length > 0 && l.All(o => o.Name != dn.Trim())) b.Name = dn.Trim();
                            else b.Name = SkNiceName(b.Name);
                            if (d["Materials"] is System.Collections.IList mats && mats.Count > 0 && PPtrOf<ASMMat>(mats[0], sk.assetsFile) is { } mp && mp.TryGet(out ASMMat um)) b.Tex = SkMainTex(um);
                        }
                        l.Add(b);
                    }
                }
        }
        catch (Exception ex) { GD.PrintErr("[skins] built-in sprays: " + ex.Message); }
        foreach (var b in l) b.Tex?.SetMeta("rb_unity", true);   // SkDecalMat: game texture, flip v on the quad
        GD.Print($"[skins] {l.Count} built-in sprays ({l.Count(b => b.Tex != null)} with pictures)");
        return _skBuiltins = l;
    }
    static string SkNiceName(string asset)
    {
        string n = System.Text.RegularExpressions.Regex.Replace(asset, @"^spray[._]decal[._]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Replace('_', ' ').Replace('.', ' ');
        return string.Join(" ", n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }
    Texture2D SkMainTex(ASMMat um)
    {
        var te = um?.m_SavedProperties?.m_TexEnvs;
        if (te == null) return null;
        foreach (var kv in te) if (kv.Key == "_MainTex") return TexNow(kv.Value.m_Texture);   // FerriteSkins.cs: decoded now, not the placeholder
        return null;
    }
    string SkSkinName(ulong skin, int img)
    {
        if (SkById(img) is { } i) return i.Name;
        if (SkBuiltins().FirstOrDefault(b => b.Id == skin) is { } b) return b.Name;
        if (_skLib.FirstOrDefault(x => x.Ws == skin && skin != 0) is { } w) return w.Name;
        return _ws.TryGetValue(skin, out var wi) && wi.State == 2 && wi.Title != "" ? wi.Title : "Workshop " + skin;
    }

    // Picture of a spray: custom image > built-in > a local image with that workshop id > the workshop item's picture > default.
    Texture2D SkSprayTex(ulong skin, int img, out string state)
    {
        state = "";
        if (SkById(img) is { } i && SkTex(i) is { } t) { state = "img" + i.Id + "." + _skVer; return t; }
        var bl = SkBuiltins();
        if (bl.FirstOrDefault(b => b.Id == skin) is { } b && b.Tex != null) return b.Tex;
        if (skin != 0 && _skLib.FirstOrDefault(x => x.Ws == skin) is { } w && SkTex(w) is { } wt) { state = "ws" + w.Id + "." + _skVer; return wt; }
        if (skin != 0) { WsRequest(skin); return WorkshopSpraysTex(skin, out state); }   // WorkshopSprays.cs: the item's full picture, placeholder while loading, "no image" offline
        return bl.FirstOrDefault(x => x.Id == 0)?.Tex;
    }

    // ---------------------------------------------------------------- spray instances + their picture
    uint _skSprayId;
    bool SkIsSpray(Inst ins)
    {
        if (!InstAlive(ins)) return false;
        if (ins.IsNew) return ins.NewPath == SkSprayPath;
        if (_skSprayId == 0) _skSprayId = pool?.TryGetId(SkSprayPath) ?? 0;
        return _skSprayId != 0 && ins.Id == _skSprayId;
    }
    ulong SkSkinOf(Inst ins) => _ext.TryGetValue(ins, out var r) ? r.Skin : 0;
    int SkImgOf(Inst ins) => _skSprayImg.TryGetValue(ins, out var i) && SkById(i) != null ? i : 0;
    IEnumerable<Inst> SkSprays() => instances.Where(SkIsSpray);

    static readonly ArrayMesh SkQuad = SkMakeQuad();
    static ArrayMesh SkMakeQuad()
    {
        const float e = 0.02f;   // above the surface (the game projects a box; this is a flat stand-in)
        var v = new[] { new Vector3(e, 0.5f, -0.5f), new Vector3(e, -0.5f, -0.5f), new Vector3(e, -0.5f, 0.5f), new Vector3(e, 0.5f, 0.5f) };
        var uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = v; arr[(int)Mesh.ArrayType.TexUV] = uv;
        arr[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Right, Vector3.Right, Vector3.Right, Vector3.Right };
        arr[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2, 0, 2, 3 };
        var m = new ArrayMesh(); m.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        return m;
    }
    static StandardMaterial3D SkDecalMat(Texture2D tex, float alpha = 1f) => new()
    {
        Uv1Scale = tex != null && tex.HasMeta("rb_unity") ? new Vector3(1, -1, 1) : Vector3.One, Uv1Offset = tex != null && tex.HasMeta("rb_unity") ? new Vector3(0, 1, 0) : Vector3.Zero,
        AlbedoTexture = tex, AlbedoColor = new Color(1, 1, 1, alpha), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        Roughness = 0.9f, TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic, RenderPriority = 1,
    };

    // Draws (or updates) the picture of one spray; hides the prefab's own stand-in meshes.
    // v0.14: the game's spray is a DeferredDecal (SprayCanSpray_Decal: a 1 m box projected onto the G-buffer), so the paint
    // follows whatever it was sprayed on — the bend of a rock, the edge of a wall and the floor next to it, a door frame.
    // Here a Godot Decal does the same (Forward+ / Mobile); the flat quad "RBSpray" stays as the pick / selection shape
    // (on no render layer) and is drawn only on the OpenGL renderer, which has no decals.
    void SkApplyVisual(Inst ins)
    {
        if (!InstAlive(ins)) return;
        var tex = SkSprayTex(SkSkinOf(ins), SkImgOf(ins), out var st);
        string key = $"{SkSkinOf(ins)}:{SkImgOf(ins)}:{st}:{tex?.GetInstanceId()}";
        var q = ins.Node.GetNodeOrNull<MeshInstance3D>("RBSpray");
        if (q != null && q.GetMeta("rb_spray_key", "").AsString() == key) return;
        if (q == null)
        {
            foreach (var n in ins.Node.GetChildren()) if (n is Node3D c) c.Visible = false;   // stand-in box, spray particles (ParticleFx skips hidden markers)
            q = new MeshInstance3D { Name = "RBSpray", Mesh = SkQuad, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            ins.Node.AddChild(q);
            InstGeoDirty(ins);
        }
        q.MaterialOverride = SkDecalMat(tex);
        q.SetMeta("rb_spray_key", key);
        if (SkDecalsOk)
        {
            q.Layers = 0;   // not drawn: the decal paints the surfaces; still pickable (PickCache only checks visibility)
            var d = q.GetNodeOrNull<Decal>("RBSprayDecal");
            if (d == null) { d = SkMakeDecal(); d.Name = "RBSprayDecal"; q.AddChild(d); }
            SkDecalSet(d, tex, 1f);
        }
    }

    // ---------------------------------------------------------------- projected spray decals (v0.14)
    static bool? _skDecalsOk;
    static bool SkDecalsOk => _skDecalsOk ??= RenderingServer.GetCurrentRenderingMethod() != "gl_compatibility";
    // Under a spray node (X = surface normal, image up = −Z, right = −Y, scale (1, s, s)): the decal projects down its −Y, so its
    // Y = node +X (out of the surface), X = node −Y (image right), Z = node +Z (image down). The game's box is 1 m deep, centred
    // on the hit point; surfaces turned away (the back of a thin wall) fade out by their normal.
    static readonly Basis SkDecalBasis = new(new Vector3(0, -1, 0), new Vector3(1, 0, 0), new Vector3(0, 0, 1));
    const float SkDecalDepth = 1f;
    static Decal SkMakeDecal() => new()
    {
        Transform = new Transform3D(SkDecalBasis, Vector3.Zero), Size = new Vector3(1f, SkDecalDepth, 1f),
        NormalFade = 0.35f, UpperFade = 0.15f, LowerFade = 0.15f,
        DistanceFadeEnabled = true, DistanceFadeBegin = 400f, DistanceFadeLength = 100f,
    };
    // Godot decals have no UV transform: the game's own pictures (stored bottom row first, "rb_unity") get an upright copy.
    static readonly Dictionary<ulong, Texture2D> _skDecalTex = new();
    static Texture2D SkDecalTexOf(Texture2D t)
    {
        if (t == null || !t.HasMeta("rb_unity")) return t;
        ulong k = t.GetInstanceId();
        if (_skDecalTex.TryGetValue(k, out var c) && GodotObject.IsInstanceValid(c)) return c;
        try
        {
            var im = t.GetImage();
            if (im == null || im.IsEmpty()) return t;
            im = (Image)im.Duplicate(); if (im.IsCompressed()) im.Decompress();
            im.ClearMipmaps(); im.FlipY(); im.GenerateMipmaps();
            c = ImageTexture.CreateFromImage(im);
        }
        catch { c = t; }
        return _skDecalTex[k] = c;
    }
    static void SkDecalSet(Decal d, Texture2D tex, float alpha)
    {
        d.TextureAlbedo = SkDecalTexOf(tex);
        d.Modulate = new Color(1, 1, 1, alpha);
        d.AlbedoMix = 1f;
    }

    double _skTickT;
    bool _skTickOn;
    void SkEnsureTick() { if (_skTickOn) return; _skTickOn = true; GetTree().ProcessFrame += SkTick; }
    void SkTick()
    {
        SprTick();   // SprayDecals.cs: ghost under the cursor
        WorkshopSpraysPump();   // WorkshopSprays.cs: finished picture downloads
        if ((_skTickT -= GetProcessDeltaTime()) > 0) return;
        _skTickT = 0.3;
        if (_sprWin?.Visible == true) SprNote();   // SprayPicker.cs: picture / title state
        if (_skPending.Count > 0)
            for (int k = _skPending.Count - 1; k >= 0; k--)
                if (SkByNet(_skPending[k].net) is { } pi) { _skSprayImg[pi] = _skPending[k].img; _skPending.RemoveAt(k); }
        foreach (var ins in instances) if (SkIsSpray(ins)) SkApplyVisual(ins);
    }

    // Spray basis (Godot): X = surface normal, image up = −Z, right = −Y; scale (1, s, s).
    static Basis SkSprayBasis(Vector3 normal, Vector3 upHint, float rotDeg, float size)
    {
        var n = normal.Normalized();
        var u = upHint - n * upHint.Dot(n);
        if (u.LengthSquared() < 1e-4f) { u = Vector3.Forward - n * Vector3.Forward.Dot(n); if (u.LengthSquared() < 1e-4f) u = Vector3.Right - n * Vector3.Right.Dot(n); }
        u = u.Normalized().Rotated(n, Mathf.DegToRad(-rotDeg));
        var z = -u; var y = z.Cross(n);
        return new Basis(n, y.Normalized(), z).ScaledLocal(new Vector3(1f, size, size));
    }

    // Places one spray entity (ops get the place / skin / link steps; caller pushes them).
    Inst SkPlaceSpray(Vector3 pos, Vector3 normal, Vector3 upHint, float rotDeg, float size, ulong skin, int img, List<IUndoable> ops)
    {
        var go = ResolveDataGo(SkSprayPath);
        if (go == null || world == null) return null;
        var node = PlacePrefab(go, SkSprayPath, pos, 0f);
        if (node == null) return null;
        world.AddChild(node);
        node.GlobalTransform = new Transform3D(SkSprayBasis(normal, upHint, rotDeg, Mathf.Clamp(size, 0.1f, 10f)), pos);
        var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = SkSprayPath, Modified = true };
        instances.Add(ins); _newPlacements.Add(SkSprayPath);
        ops.Add(new PlaceOp(this, ins, world));
        SkSetSprayRaw(ins, skin, img, ops);
        SkApplyVisual(ins);
        SkEnsureTick();
        return ins;
    }
    // skin + image link of a spray, as undo steps in ops
    void SkSetSprayRaw(Inst ins, ulong skin, int img, List<IUndoable> ops)
    {
        _ext.TryGetValue(ins, out var cur);
        var before = cur?.Clone(); var after = cur?.Clone() ?? new ExtRec();
        after.Skin = skin;
        ExtSet(ins, after.Clone());
        ops.Add(new ExtOp(this, ins, before, after, "spray skin"));
        SkEdit("spray picture", () => { if (img > 0) _skSprayImg[ins] = img; else _skSprayImg.Remove(ins); }, ops);
    }

    // Surface under a screen point: hit + normal (two neighbour rays give the plane; works on terrain and prefab triangles alike).
    bool SkSurfaceAt(Vector2 at, out Vector3 hit, out Vector3 normal)
    {
        normal = Vector3.Up;
        var o = _cam.ProjectRayOrigin(at); var d = _cam.ProjectRayNormal(at);
        if (!LibRayHit(o, d, out hit)) return false;
        const float px = 1.5f;
        if (LibRayHit(_cam.ProjectRayOrigin(at + new Vector2(px, 0)), _cam.ProjectRayNormal(at + new Vector2(px, 0)), out var h1)
            && LibRayHit(_cam.ProjectRayOrigin(at + new Vector2(0, px)), _cam.ProjectRayNormal(at + new Vector2(0, px)), out var h2))
        {
            var n = (h1 - hit).Cross(h2 - hit);
            if (n.LengthSquared() > 1e-10f && (h1 - hit).Length() < 2f && (h2 - hit).Length() < 2f) normal = n.Normalized();
        }
        if (normal.Dot(d) > 0) normal = -normal;
        return true;
    }
    bool SkSurfaceRay(Vector3 o, Vector3 d, out Vector3 hit, out Vector3 normal)
    {
        normal = Vector3.Up;
        if (!LibRayHit(o, d, out hit)) return false;
        var side = d.Cross(Vector3.Up); if (side.LengthSquared() < 1e-4f) side = d.Cross(Vector3.Right);
        side = side.Normalized(); var up = side.Cross(d).Normalized();
        float k = 0.004f;
        if (LibRayHit(o, (d + side * k).Normalized(), out var h1) && LibRayHit(o, (d + up * k).Normalized(), out var h2))
        {
            var n = (h1 - hit).Cross(h2 - hit);
            if (n.LengthSquared() > 1e-10f && (h1 - hit).Length() < 2f && (h2 - hit).Length() < 2f) normal = n.Normalized();
        }
        if (normal.Dot(d) > 0) normal = -normal;
        return true;
    }

    // ---------------------------------------------------------------- map data (RustBuild data <skin37>)
    void CustomImagesReset() { _skLib = new(); _skSprayImg = new(); _skPending.Clear(); _skNextId = 1; _skLoadInfo = ""; _skVer++; SkUiRefresh(); SprUiRefresh(); }

    XElement SkLibXml(bool withSprays, Func<PrefabData, int> indexOf)
    {
        var e = new XElement("skin37", new XAttribute("version", 1));
        foreach (var i in _skLib)
            e.Add(new XElement("image", new XAttribute("id", i.Id), new XAttribute("name", i.Name ?? ""), new XAttribute("type", i.Type), new XAttribute("ws", i.Ws),
                new XAttribute("width", i.W), new XAttribute("height", i.H), Convert.ToBase64String(i.Png ?? Array.Empty<byte>())));
        if (!withSprays) return e;
        foreach (var (ins, img) in _skSprayImg)
        {
            if (!SkIsSpray(ins) || SkById(img) == null) continue;
            if (indexOf == null) { e.Add(new XElement("spray", new XAttribute("net", NetIdOf(ins)), new XAttribute("img", img))); continue; }
            var pd = ExtSavedPd(ins); int idx = indexOf(pd);
            if (idx < 0) continue;
            e.Add(new XElement("spray", new XAttribute("id", pd.id), new XAttribute("index", idx), new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)), new XAttribute("img", img)));
        }
        return e;
    }
    static List<SkImg> SkLibFrom(XElement e)
    {
        var l = new List<SkImg>();
        foreach (var x in e?.Elements("image") ?? Enumerable.Empty<XElement>())
        {
            try
            {
                var i = new SkImg { Id = (int)PF(x.Attribute("id")), Name = (string)x.Attribute("name") ?? "", Type = Math.Clamp((int)PF(x.Attribute("type")), 0, SkIcon),
                    Ws = ulong.TryParse((string)x.Attribute("ws"), out var w) ? w : 0, W = (int)PF(x.Attribute("width")), H = (int)PF(x.Attribute("height")), Png = Convert.FromBase64String(x.Value.Trim()) };
                if (i.Id > 0 && i.Png.Length > 8 && l.All(o => o.Id != i.Id)) l.Add(i);
            }
            catch { }
        }
        return l;
    }

    // Hook (LoadMapExt, after the entity records)
    void CustomImagesLoadXml(XElement root, Dictionary<int, Inst> byIndex)
    {
        var e = root?.Element("skin37");
        _skLib = SkLibFrom(e); _skSprayImg = new();
        _skNextId = _skLib.Count == 0 ? 1 : _skLib.Max(i => i.Id) + 1;
        int lost = 0;
        foreach (var s in e?.Elements("spray") ?? Enumerable.Empty<XElement>())
        {
            uint id = uint.TryParse((string)s.Attribute("id"), out var u) ? u : 0;
            int index = (int)PF(s.Attribute("index"), -1), img = (int)PF(s.Attribute("img"));
            var pos = new Vector3(PF(s.Attribute("x")), PF(s.Attribute("y")), PF(s.Attribute("z")));
            Inst hit = null;
            if (byIndex.TryGetValue(index, out var hi) && hi.Id == id && UnityPos(hi.Node).DistanceTo(pos) < 0.05f) hit = hi;
            else
            {
                float bd = ExtMatchTol;
                foreach (var c in instances) { if (!InstAlive(c) || c.Id != id) continue; float d = UnityPos(c.Node).DistanceTo(pos); if (d < bd) { bd = d; hit = c; } }
            }
            if (hit == null || SkById(img) == null) { lost++; continue; }
            _skSprayImg[hit] = img;
        }
        int sprays = SkSprays().Count();
        _skLoadInfo = $"{_skLib.Count} image(s), {sprays} spray(s), {_skSprayImg.Count} with a custom picture{(lost > 0 ? $", {lost} link(s) lost" : "")}";
        if (_skLib.Count > 0 || sprays > 0) GD.Print("[skins] " + _skLoadInfo);
        SkChanged();
        if (sprays > 0) { SkEnsureTick(); foreach (var s in SkSprays()) SkApplyVisual(s); }
    }

    // Hook (WriteMapExtBlob)
    int CustomImagesWriteXml(XElement root, Func<PrefabData, int> indexOf)
    {
        if (_skLib.Count == 0) return 0;
        var e = SkLibXml(true, indexOf);
        root.Add(e);
        GD.Print($"[skins] wrote {_skLib.Count} image(s) ({_skLib.Sum(i => i.Png?.Length ?? 0) / 1024} KB), {e.Elements("spray").Count()} spray link(s)");
        return 1;
    }

    // ---------------------------------------------------------------- co-op (one item: the image library + spray links by net id + spray skins)
    byte[] _skCoopBytes; int _skCoopVer = -1; string _skCoopSprayKey;
    byte[] CustomImagesBytes()
    {
        var sprays = SkSprays().ToList();
        if (_skLib.Count == 0 && sprays.Count == 0) return null;
        string sk = string.Join(";", sprays.Select(s => NetIdOf(s) + "=" + SkSkinOf(s) + "/" + SkImgOf(s)));
        if (_skCoopVer != _skVer || _skCoopBytes == null || sk != _skCoopSprayKey)
        {
            var e = SkLibXml(true, null);
            foreach (var s in sprays) if (SkSkinOf(s) != 0) e.Add(new XElement("skin", new XAttribute("net", NetIdOf(s)), new XAttribute("v", SkSkinOf(s))));
            _skCoopBytes = Utf8(e.ToString(SaveOptions.DisableFormatting)); _skCoopVer = _skVer; _skCoopSprayKey = sk;
        }
        return _skCoopBytes;
    }
    Inst SkByNet(string net) => _coopById.TryGetValue(net, out var i) && InstAlive(i) ? i : instances.FirstOrDefault(x => x.NetId == net && InstAlive(x));
    void CoopRebuildSkin(List<CoopMerge> merged)
    {
        var m = merged.FirstOrDefault();
        var e = m == null ? null : XElement.Parse(Utf8s(m.D));
        _skLib = SkLibFrom(e);
        _skNextId = Math.Max(_skNextId, _skLib.Count == 0 ? 1 : _skLib.Max(i => i.Id) + 1);
        _skSprayImg = new(); _skPending.Clear();
        foreach (var s in e?.Elements("spray") ?? Enumerable.Empty<XElement>())
        {
            string net = (string)s.Attribute("net") ?? ""; int img = (int)PF(s.Attribute("img"));
            if (SkByNet(net) is { } ins) _skSprayImg[ins] = img; else _skPending.Add((net, img));
        }
        var skins = (e?.Elements("skin") ?? Enumerable.Empty<XElement>()).ToDictionary(x => (string)x.Attribute("net") ?? "", x => ulong.TryParse((string)x.Attribute("v"), out var v) ? v : 0);
        foreach (var s in SkSprays().ToList())
        {
            skins.TryGetValue(NetIdOf(s), out var want);
            if (SkSkinOf(s) == want) continue;
            _ext.TryGetValue(s, out var cur); var r = cur?.Clone() ?? new ExtRec(); r.Skin = want; ExtSet(s, r);
        }
        SkChanged();
        _skCoopBytes = m?.D; _skCoopVer = _skVer;
        SkEnsureTick();
    }

    // ---------------------------------------------------------------- custom wallpapers on building blocks (hook: BsSkinWallpaper, no game skin for the id)
    int CustomImagesWallpaper(Node3D n, int cat, ulong id)
    {
        var img = _skLib.FirstOrDefault(i => i.Ws == id && SkIsWallpaper(i.Type) && (cat <= 0 || i.Type == cat)) ?? _skLib.FirstOrDefault(i => i.Ws == id && SkIsWallpaper(i.Type));
        var tex = SkTexFlipped(img);
        if (tex == null) return 0;
        int done = 0;
        foreach (var c in n.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (c is not MeshInstance3D mi || mi.Mesh == null) continue;
            for (int k = 0; k < mi.Mesh.GetSurfaceCount(); k++)
            {
                var src = mi.GetSurfaceOverrideMaterial(k) ?? mi.Mesh.SurfaceGetMaterial(k);
                var m = src is StandardMaterial3D sm ? (StandardMaterial3D)sm.Duplicate() : new StandardMaterial3D { Roughness = 0.9f };
                m.AlbedoTexture = tex; m.AlbedoColor = Colors.White; m.SetMeta("rb_custom_wallpaper", (long)id);
                mi.SetSurfaceOverrideMaterial(k, m); done++;
            }
        }
        return done;
    }
}
