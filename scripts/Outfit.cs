using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using ASM = AssetStudio.Mesh;
using ASMMat = AssetStudio.Material;
using UTransform = AssetStudio.Transform;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Node = Godot.Node;
using Material = Godot.Material;
using Color = Godot.Color;
using Shader = Godot.Shader;
using Texture2D = Godot.Texture2D;
using RustBuild.Save;

namespace RustBuild;

// Player models like the game's (branch outfit16): the naked player body of a SkinSet (head / torso / legs / feet / hands
// prefabs of Player.SkinSet.Male|Female, underwear variants, hair + beard of its hair collection, skin / head / eye
// materials) plus every worn item's wearable prefab (ItemModWearable.entityPrefab / entityPrefabFemale), all skinned to
// one Skeleton3D (bones merged by path; the game's SkeletonSkin rebinds every part to player_skeleton the same way) and
// animated by PlayAnim.cs. Only the LOD0 renderers of a part (Wearable.RenderersLod0), the first of each random-part
// group; worn items' removeSkin / removeHair hide body parts / hair; follow-bone wearables (backpacks, jiggly hats) hang
// on their bone. Approved item skins (ItemDefinition.skins → ItemSkin: id or workshop id) swap the Skinnable's source
// materials like Skin.Apply. Gender is the server's Underwear.IsFemale(SteamID); head / hair / dye numbers come from the
// SteamID too (the client's seeds are compiled, so the face can differ from the game).
// An outfit travels as a short spec string ("outfit:g=m;h=…;w=itemid.skin,…") — co-op avatar, preferences, demo / save
// players. Part templates (skinned meshes + materials + bone paths) are built once per prefab and shared.
public partial class Main
{
    public const string OfPrefix = "outfit:";
    public const string OutfitDefaultSpec = "outfit:g=m;w=1751045826.0,237239288.0,-1549739227.0";   // hoodie, pants, boots

    sealed class Outfit
    {
        public bool Female; public string Head = ""; public int Hair = -1, Beard = -1, Dye = -1; public ulong Seed;
        public readonly List<(int item, ulong skin)> Wear = new();
    }

    // ---------------------------------------------------------------- spec string
    static string OfFormat(Outfit o)
    {
        var s = $"{OfPrefix}g={(o.Female ? "f" : "m")}";
        if (o.Head.Length > 0) s += ";h=" + o.Head;
        if (o.Hair >= 0) s += ";hr=" + o.Hair;
        if (o.Beard >= 0) s += ";bd=" + o.Beard;
        if (o.Dye >= 0) s += ";dy=" + o.Dye;
        if (o.Seed != 0) s += ";s=" + o.Seed;
        if (o.Wear.Count > 0) s += ";w=" + string.Join(",", o.Wear.Select(x => $"{x.item}.{x.skin}"));
        return s;
    }

    static bool OfParse(string spec, out Outfit o)
    {
        o = new Outfit();
        if (spec == null || !spec.StartsWith(OfPrefix) || spec.Length > 700) return false;
        foreach (var kv in spec[OfPrefix.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('='); if (eq <= 0) return false;
            string k = kv[..eq], v = kv[(eq + 1)..];
            switch (k)
            {
                case "g": o.Female = v == "f"; break;
                case "h": if (v.Length > 64 || v.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))) return false; o.Head = v; break;
                case "hr": if (!int.TryParse(v, out o.Hair)) return false; break;
                case "bd": if (!int.TryParse(v, out o.Beard)) return false; break;
                case "dy": if (!int.TryParse(v, out o.Dye)) return false; break;
                case "s": if (!ulong.TryParse(v, out o.Seed)) return false; break;
                case "w":
                    foreach (var it in v.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int dot = it.LastIndexOf('.');
                        if (dot <= 0 || !int.TryParse(it[..dot], out int id) || !ulong.TryParse(it[(dot + 1)..], out ulong sk)) return false;
                        o.Wear.Add((id, sk));
                    }
                    break;
            }
        }
        return o.Wear.Count <= 12;
    }

    // co-op / preferences avatar strings: an outfit spec, or (older editors / bots) a suit prefab of CoopSuits
    bool CoopAvatarOk(string av)
    {
        if (string.IsNullOrEmpty(av) || Array.Exists(CoopSuits, s => s.path == av)) return true;
        if (!OfParse(av, out var o)) return false;
        if (OfCatalog() is not { } cat) return true;
        return o.Wear.All(w => cat.ContainsKey(w.item));
    }

    // any avatar string → an outfit (a suit path becomes that suit worn over the player body)
    Outfit OfFromSpec(string spec)
    {
        if (OfParse(spec, out var o)) return o;
        o = new Outfit();
        if (!string.IsNullOrEmpty(spec) && OfCatalog() is { } cat)
        {
            var it = cat.Values.FirstOrDefault(i => string.Equals(i.Prefab, spec, StringComparison.OrdinalIgnoreCase));
            if (it != null) o.Wear.Add((it.Id, 0));
        }
        return o;
    }

    // ---------------------------------------------------------------- SteamID → body (Underwear.IsFemale; Unity Random)
    static float UnityRange01(ulong seed, ulong id)
    {
        uint s0 = (uint)(int)(seed + id), s1 = s0 * 1812433253u + 1u, s2 = s1 * 1812433253u + 1u, s3 = s2 * 1812433253u + 1u;
        uint t = s0 ^ (s0 << 11);
        uint r = (s3 ^ (s3 >> 19)) ^ (t ^ (t >> 8));
        float f = (r & 0x7FFFFFu) * (1f / 8388607f);
        return 1f - f;   // Random.Range(0, 1) = min·t + (1 − t)·max
    }
    static bool OfIsFemale(ulong steamId) => UnityRange01(4332, steamId) > 0.5f;
    static Outfit OfForSteam(ulong steamId, string wear)
    {
        var o = new Outfit { Female = OfIsFemale(steamId), Seed = steamId };
        foreach (var it in (wear ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int dot = it.LastIndexOf('.');
            if (dot > 0 && int.TryParse(it[..dot], out int id) && ulong.TryParse(it[(dot + 1)..], out ulong sk)) o.Wear.Add((id, sk));
        }
        return o;
    }

    // ---------------------------------------------------------------- catalogs
    public sealed class OfItem
    {
        public int Id; public string Short, Name, Prefab, PrefabF; public readonly List<(ulong id, string name, string asset)> Skins = new();
        public OfWear W; public bool WTried; public string Slot = "Other";
    }
    public sealed class OfWear
    {
        public int RemoveSkin, RemoveHair, Over, Under; public bool Backpack; public string Follow = "";
        public readonly HashSet<long> Lod0 = new(), Hidden = new();
    }
    sealed class OfHair { public string Prefab; public readonly List<Color> Dyes = new(); }
    sealed class OfSkinSet
    {
        public string Name, Label; public bool Female; public string Head, Torso, Legs, Feet, Hands;
        public PPtr<ASMMat> HeadMat, BodyMat, EyeMat; public readonly List<OfHair>[] Hair = { new(), new(), new() };   // head, eyebrow, facial
        public Ferrite.Content.AssetGuid HeadMatF, BodyMatF, EyeMatF;   // OutfitFerrite.cs: the same materials on Ferrite content
    }

    Dictionary<int, OfItem> _ofItems; Dictionary<int, string> _ofHeld; bool _ofItemsTried; string _ofWhy = "";
    readonly List<List<OfSkinSet>>[] _ofColl = { null, null };
    readonly Dictionary<(string, long), OfSkinSet> _ofSets = new();

    static readonly string[] OfSlots = { "Head", "Face", "Shirt / jacket", "Chest armour", "Pants", "Leg armour", "Hands", "Feet", "Back", "Suit", "Other" };

    static string OfSlotOf(OfWear w)
    {
        if (w == null) return "Other";
        int o = (w.Over | w.Under) & 0x3FFFFF, over = w.Over & 0x3FFFFF;
        const int torso = 0x8 | 0x10, legs = 0x8000 | 0x10000 | 0x800, head = 0x1 | 0x4, face = 0x2 | 0x80000 | 0x100000, feet = 0x20000 | 0x40000, hands = 0x200 | 0x400;
        if (w.Backpack) return "Back";
        if ((o & torso) != 0 && (o & legs) != 0) return "Suit";
        if ((o & head) != 0) return "Head";
        if ((o & face) != 0) return "Face";
        if ((o & torso) != 0) return (over & torso) != 0 ? "Chest armour" : "Shirt / jacket";
        if ((o & legs) != 0) return (over & legs) != 0 ? "Leg armour" : "Pants";
        if ((o & hands) != 0) return "Hands";
        if ((o & feet) != 0) return "Feet";
        if ((o & 0x200000) != 0) return "Back";
        return "Other";
    }

    // every wearable item of the client (ItemDefinition + ItemModWearable) and the held entity of every item (ItemModEntity)
    Dictionary<int, OfItem> OfCatalog()
    {
        if (_ofItems != null) return _ofItems;
        if (FerriteReady) return OfCatalogF();   // OutfitFerrite.cs
        if (_ofItemsTried || bundles == null || pool == null || pool.Count == 0 || bundles.FileCount == 0 || bundles.GuidToPath == null) return null;   // not before the client is loaded (LoadPrefs checks the saved outfit at boot: the list stayed empty)
        _ofItemsTried = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = new Dictionary<int, OfItem>(); var held = new Dictionary<int, string>();
        foreach (var p in pool.Paths.Where(p => p.EndsWith(".item.prefab")))
        {
            GameObject go = null; try { go = bundles.ResolveGameObject(p); } catch { }
            if (go == null) continue;
            try
            {
                System.Collections.IDictionary def = null, wear = null, ent = null;
                foreach (var (cls, mb) in RootBehaviours(go))
                    if (cls == "ItemDefinition") def = mb.ToType(); else if (cls == "ItemModWearable") wear = mb.ToType(); else if (cls == "ItemModEntity") ent = mb.ToType();
                if (def == null) continue;
                int id = Convert.ToInt32(def["itemid"]);
                if (ent != null && RefPath(ent["entityPrefab"]) is string hp) held.TryAdd(id, hp);
                if (wear == null || RefPath(wear["entityPrefab"]) is not string ep) continue;
                var it = new OfItem { Id = id, Short = def["shortname"] as string ?? "", Prefab = ep, PrefabF = RefPath(wear["entityPrefabFemale"]) };
                it.Name = PhraseText(def["displayName"]) ?? it.Short;
                if (ItemSkinList(def) is System.Collections.IList sl)
                    foreach (var s in sl)
                        if (AsDict(s) is { } sd && sd["name"] is string an && an.Length > 0)
                            it.Skins.Add((Convert.ToUInt64(Convert.ToInt64(sd["id"])), System.IO.Path.GetFileNameWithoutExtension(an).Replace(".itemskin", ""), an));
                items.TryAdd(id, it);
            }
            catch (Exception ex) { GD.PrintErr($"[outfit] {p}: {ex.Message}"); }
        }
        foreach (var it in items.Values) { OfWearOf(it); it.Slot = OfSlotOf(it.W); }
        _ofItems = items; _ofHeld = held;
        _ofWhy = $"{items.Count} wearables, {held.Count} held items in {sw.ElapsedMilliseconds} ms";
        GD.Print("[outfit] " + _ofWhy);
        return items;
    }

    OfWear OfWearOf(OfItem it)
    {
        if (it.WTried) return it.W;
        it.WTried = true;
        it.W = FerriteReady ? OfFWearOf(it.Prefab) : OfReadWear(OfResolve(it.Prefab));
        return it.W;
    }

    OfWear OfReadWear(GameObject go)
    {
        if (go == null) return null;
        foreach (var (cls, mb) in RootBehaviours(go))
        {
            if (cls != "Wearable" || mb.ToType() is not { } d) continue;
            var w = new OfWear
            {
                RemoveSkin = Convert.ToInt32(d["removeSkin"]), RemoveHair = Convert.ToInt32(d["removeHair"]), Over = Convert.ToInt32(d["occupationOver"]), Under = Convert.ToInt32(d["occupationUnder"]),
                Backpack = Convert.ToInt32(d["IsBackpack"]) != 0, Follow = d["followBone"] as string ?? "",
            };
            if (d["RenderersLod0"] is System.Collections.IList l0) foreach (var e in l0) if (AsDict(e) is { } pd && Convert.ToInt64(pd["m_PathID"]) is long pid && pid != 0) w.Lod0.Add(pid);
            // random parts: the game turns on one part per group; the first one here
            if (d["randomParts"] is System.Collections.IList rp)
                foreach (var g in rp)
                    if (AsDict(g)?["groups"] is System.Collections.IList groups)
                        foreach (var grp in groups)
                            if (AsDict(grp)?["parts"] is System.Collections.IList parts)
                                for (int i = 1; i < parts.Count; i++) if (AsDict(parts[i]) is { } pp) w.Hidden.Add(Convert.ToInt64(pp["m_PathID"]));
            return w;
        }
        return new OfWear();
    }

    // clothing prefab roots are named by their full path in the asset scenes; the container key without the extension can
    // be a model of the same name (hazmat_suit.fbx = every scientist-suit variant stacked: the old "scientist" players)
    GameObject OfResolve(string path)
    {
        if (bundles == null || string.IsNullOrEmpty(path)) return null;
        GameObject best = null;
        foreach (var g in bundles.ResolveAllGameObjects(path))
        {
            if (!string.Equals(g.m_Name, path, StringComparison.OrdinalIgnoreCase)) continue;
            if (g.assetsFile?.fileName?.StartsWith("BuildPlayer-AssetScene-", StringComparison.OrdinalIgnoreCase) == true) return g;
            best ??= g;
        }
        return best ?? bundles.ResolveGameObject(path);
    }

    MonoBehaviour OfAsset(string path)
    {
        if (bundles == null || !bundles.TryResolve(path, out var sf, out var pid)) return null;
        return bundles.Manager.LoadObjectByPathID(sf, pid) as MonoBehaviour;
    }

    // Player.SkinSet.Male / Female: Skins[] → SkinSetSubSet.SubSkins[] → SkinSet
    List<List<OfSkinSet>> OfCollection(bool female)
    {
        int g = female ? 1 : 0;
        if (_ofColl[g] != null) return _ofColl[g];
        var res = new List<List<OfSkinSet>>();
        _ofColl[g] = res;
        if (FerriteReady)
        {
            try { OfCollectionF(female, res); }   // OutfitFerrite.cs
            catch (Exception ex) { GD.PrintErr("[outfit] ferrite skin sets: " + ex.Message); }
            return res;
        }
        try
        {
            var coll = OfAsset(female ? "assets/content/player/clothing/skin/player.skinset.female.asset" : "assets/content/player/clothing/skin/player.skinset.male.asset");
            if (coll?.ToType()?["Skins"] is not System.Collections.IList skins) { GD.PrintErr("[outfit] no skin set collection"); return res; }
            foreach (var e in skins)
            {
                var sub = new List<OfSkinSet>();
                if (PPtrOf<MonoBehaviour>(e, coll.assetsFile) is { } sp && sp.TryGet(out var smb) && smb.ToType()?["SubSkins"] is System.Collections.IList subs)
                    foreach (var s in subs) if (PPtrOf<MonoBehaviour>(s, smb.assetsFile) is { } ssp && ssp.TryGet(out var ss) && OfReadSkinSet(ss, female) is { } set) sub.Add(set);
                if (sub.Count > 0) res.Add(sub);
            }
        }
        catch (Exception ex) { GD.PrintErr("[outfit] skin sets: " + ex.Message); }
        return res;
    }

    OfSkinSet OfReadSkinSet(MonoBehaviour mb, bool female)
    {
        var key = (mb.assetsFile.fileName, mb.m_PathID);
        if (_ofSets.TryGetValue(key, out var c)) return c;
        var d = mb.ToType(); if (d == null) return null;
        var s = new OfSkinSet
        {
            Name = mb.m_Name, Label = (d["Label"] as string ?? mb.m_Name).Replace('_', ' '), Female = female, Head = RefPath(d["Head"]),
            Torso = RefPath(d["CensoredTorso"]) ?? RefPath(d["Torso"]), Legs = RefPath(d["CensoredLegs"]) ?? RefPath(d["Legs"]), Feet = RefPath(d["Feet"]), Hands = RefPath(d["Hands"]),
            HeadMat = PPtrOf<ASMMat>(d["HeadMaterial"], mb.assetsFile), BodyMat = PPtrOf<ASMMat>(d["BodyMaterial"], mb.assetsFile), EyeMat = PPtrOf<ASMMat>(d["EyeMaterial"], mb.assetsFile),
        };
        if (PPtrOf<MonoBehaviour>(d["HairCollection"], mb.assetsFile) is { } hp && hp.TryGet(out var hc) && hc.ToType() is { } hd)
        {
            string[] lists = { "Head", "Eyebrow", "Facial" };
            for (int k = 0; k < 3; k++)
                if (hd[lists[k]] is System.Collections.IList l)
                    foreach (var e in l)
                    {
                        var ed = AsDict(e); if (ed == null) continue;
                        var h = new OfHair { Prefab = RefPath(ed["HairPrefab"]) };
                        if (PPtrOf<MonoBehaviour>(ed["HairDyeCollection"], hc.assetsFile) is { } dp && dp.TryGet(out var dc) && dc.ToType()?["Variations"] is System.Collections.IList vars)
                            foreach (var v in vars)
                                if (PPtrOf<ASMMat>(AsDict(v)?["sourceMaterial"], dc.assetsFile) is { } mp && mp.TryGet(out ASMMat um) && OfMatColor(um, "_Color") is Color col) h.Dyes.Add(col);
                        s.Hair[k].Add(h);
                    }
        }
        _ofSets[key] = s;
        return s;
    }

    static Color? OfMatColor(ASMMat um, string key)
    {
        var cs = um?.m_SavedProperties?.m_Colors; if (cs == null) return null;
        foreach (var kv in cs) if (kv.Key == key) return new Color(kv.Value.R, kv.Value.G, kv.Value.B, 1f);
        return null;
    }

    // distinct faces of a gender (preferences)
    List<OfSkinSet> OfFaces(bool female)
    {
        var l = OfCollection(female).SelectMany(x => x).GroupBy(s => s.Name).Select(g => g.First()).ToList();
        // the game's labels repeat (nine times "Female Amy"): those get the last part of the asset's name (Player.Female.Hazel)
        foreach (var s in l.GroupBy(s => s.Label).Where(g => g.Count() > 1).SelectMany(g => g).ToList())
            if (s.Name?.Split('.', '_', ' ')[^1] is { Length: > 1 } last) s.Label = (female ? "Female " : "Male ") + char.ToUpperInvariant(last[0]) + last[1..];
        return l.OrderBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // the concrete body of an outfit: skin set, hair entries, dye colour
    sealed class OfLook { public OfSkinSet Set; public OfHair HeadHair, Brow, Beard; public Color? Dye; public bool Female; }

    OfLook OfResolveLook(Outfit o)
    {
        var coll = OfCollection(o.Female);
        if (coll.Count == 0) return null;
        var lk = new OfLook { Female = o.Female };
        float meshN = o.Seed != 0 ? UnityRange01(4728, o.Seed) : 0.3f, subN = o.Seed != 0 ? UnityRange01(5977, o.Seed) : 0.2f;
        float hairN = o.Seed != 0 ? UnityRange01(8923, o.Seed) : 0.5f, dyeN = o.Seed != 0 ? UnityRange01(3847, o.Seed) : 0.4f;
        static int Ix(float n, int len) => Math.Clamp((int)Math.Floor(n * len), 0, Math.Max(0, len - 1));
        lk.Set = o.Head.Length > 0 ? coll.SelectMany(x => x).FirstOrDefault(s => s.Name == o.Head) : null;
        lk.Set ??= coll[Ix(meshN, coll.Count)] is var sub && sub.Count > 0 ? sub[Ix(subN, sub.Count)] : null;
        if (lk.Set == null) return null;
        OfHair Pick(int k, int over)
        {
            var l = lk.Set.Hair[k]; if (l.Count == 0) return null;
            int i = over >= 0 ? Math.Min(over, l.Count - 1) : Ix(UnityRange01((ulong)(long)(Math.Floor(hairN * 100000f) + k), 0), l.Count);
            return l[i];
        }
        lk.HeadHair = Pick(0, o.Hair); lk.Brow = Pick(1, -1); lk.Beard = o.Female ? null : Pick(2, o.Beard);
        var dyes = lk.HeadHair?.Dyes;
        if (dyes is { Count: > 0 }) lk.Dye = dyes[o.Dye >= 0 ? Math.Min(o.Dye, dyes.Count - 1) : Ix(dyeN, dyes.Count)];
        return lk;
    }

    // ---------------------------------------------------------------- part templates
    sealed class OfBone { public string Path, Parent, Name; public Transform3D Rest; }
    sealed class OfMesh
    {
        public ArrayMesh Mesh; public Material[] Mats; public ASMMat[] UMats; public string[] BonePaths; public string[] BoneNames; public Transform3D[] Binds;
        public int SkinType = -1; public bool Shadow = true; public bool Static; public string Bone;
    }
    sealed class OfPart { public string Path; public OfWear W; public readonly List<OfBone> Bones = new(); public readonly List<OfMesh> Meshes = new(); }
    sealed class OfDefBone { public string Name; public int Parent; public Transform3D Rest; }
    sealed class OfSkel { public string Key; public List<OfDefBone> Bones; }
    readonly Dictionary<string, OfPart> _ofParts = new();
    readonly Dictionary<string, OfSkel> _ofSkel = new();
    int _ofPartBuilds, _ofAvatarBuilds;

    OfPart OfPartOf(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_ofParts.TryGetValue(path, out var c)) return c;
        OfPart part = null;
        try { part = OfBuildPart(path); }
        catch (Exception ex) { GD.PrintErr($"[outfit] part {path}: {ex}"); }
        _ofParts[path] = part;
        return part;
    }

    static System.Collections.IList OfList(object o) => o as System.Collections.IList ?? System.Array.Empty<object>();

    OfSkel OfSkeletonOf(MonoBehaviour skin)
    {
        var t = skin.ToType();
        if (t == null || !t.Contains("SkeletonDefinition")) return null;
        if (PPtrOf<AssetStudio.Object>(t["SkeletonDefinition"], skin.assetsFile) is not { } pp || !pp.TryGet(out var o) || o is not MonoBehaviour def) return null;
        string key = (def.assetsFile?.fileName ?? "") + ":" + def.m_PathID;
        if (_ofSkel.TryGetValue(key, out var c)) return c;
        var l = new List<OfDefBone>();
        if (def.ToType()?["Bones"] is System.Collections.IList bones)
            foreach (var e in bones)
            {
                var d = AsDict(e); if (d == null) continue;
                int parent = d.Contains("Parent") ? Convert.ToInt32(d["Parent"]) : -1;
                string nm = d["Name"] as string ?? "";
                Transform3D rest = Transform3D.Identity;
                if (d.Contains("Target") && PPtrOf<GameObject>(d["Target"], def.assetsFile) is { } tp && tp.TryGet(out var tg))
                {
                    tg.EnsureLinks();
                    if (tg.m_Transform != null) rest = LocalTransform(tg.m_Transform);
                }
                l.Add(new OfDefBone { Name = nm, Parent = parent, Rest = rest });
            }
        var sk = new OfSkel { Key = key, Bones = l };
        _ofSkel[key] = sk;
        return sk;
    }

    OfSkel OfSkinSkeleton(GameObject g, out string[] target)
    {
        target = null;
        foreach (var (cls, mb) in RootBehaviours(g))
        {
            if (cls != "SkeletonSkin") continue;
            var sk = OfSkeletonOf(mb);
            if (sk == null || sk.Bones.Count == 0) continue;
            var tb = OfList(mb.ToType()?["TargetBones"]);
            if (tb.Count == 0) target = sk.Bones.Select(b => b.Name).ToArray();
            else target = tb.Cast<object>().Select(x =>
            {
                int i = Convert.ToInt32(x);
                return i >= 0 && i < sk.Bones.Count ? sk.Bones[i].Name : null;
            }).ToArray();
            return sk;
        }
        return null;
    }

    void OfAddAvatarBones(OfPart part)
    {
        if (_humAv == null) return;
        var have = new HashSet<string>(part.Bones.Select(b => b.Path), StringComparer.Ordinal);
        var path = new string[_humAv.N];
        for (int i = 0; i < _humAv.N; i++)
        {
            string nm = _humAv.Path[i] ?? "";
            path[i] = !string.IsNullOrEmpty(nm) ? nm : i == 0 ? "root" : "av_" + i;
            if (!have.Add(path[i])) continue;
            var q = _humAv.DefQ[i];
            var t = _humAv.DefT[i];
            var s = _humAv.DefS[i];
            var basis = new Basis(new Godot.Quaternion(-q.X, -q.Y, q.Z, q.W).Normalized());
            var scl = new Vector3(s.X, s.Y, s.Z);
            if (scl != Vector3.One) basis = basis.ScaledLocal(scl);
            var rest = new Transform3D(basis, new Vector3(t.X, t.Y, -t.Z));
            int pp = _humAv.Parent[i];
            part.Bones.Add(new OfBone
            {
                Path = path[i],
                Parent = pp >= 0 && pp < i && path[pp] != null ? path[pp] : null,
                Name = path[i][(path[i].LastIndexOf('/') + 1)..],
                Rest = rest,
            });
        }
    }

    void OfAddSkeletonBones(OfPart part, OfSkel sk)
    {
        var have = new HashSet<string>(part.Bones.Select(b => b.Path), StringComparer.Ordinal);
        var path = new string[sk.Bones.Count];
        for (int i = 0; i < sk.Bones.Count; i++)
        {
            var b = sk.Bones[i];
            path[i] = b.Parent >= 0 && b.Parent < i && path[b.Parent] != null ? path[b.Parent] + "/" + b.Name : b.Name;
            if (!have.Add(path[i])) continue;
            part.Bones.Add(new OfBone
            {
                Path = path[i],
                Parent = b.Parent >= 0 && b.Parent < i && path[b.Parent] != null ? path[b.Parent] : null,
                Name = b.Name,
                Rest = b.Rest,
            });
        }
    }

    OfPart OfBuildPart(string path)
    {
        if (FerriteReady) return OfBuildPartF(path);   // OutfitFerrite.cs
        var go = OfResolve(path);
        if (go == null) return null;
        var part = new OfPart { Path = path, W = OfReadWear(go) ?? new OfWear() };
        var pathOf = new Dictionary<long, string>();
        var smrs = new List<(GameObject g, AssetStudio.SkinnedMeshRenderer smr, string path)>();
        var statics = new List<(GameObject g, string path)>();
        var seen = new HashSet<long>();
        void Walk(GameObject g, string parent, bool root)
        {
            g.EnsureLinks();
            var ut = g.m_Transform; if (ut == null || !seen.Add(ut.m_PathID)) return;
            string me = null;
            if (!root)
            {
                if (!g.m_IsActive || part.W.Hidden.Contains(g.m_PathID)) return;
                me = parent == null ? g.m_Name : parent + "/" + g.m_Name;
                part.Bones.Add(new OfBone { Path = me, Parent = parent, Name = g.m_Name, Rest = LocalTransform(ut) });
                pathOf[ut.m_PathID] = me;
                if (g.m_SkinnedMeshRenderer is { } smr) smrs.Add((g, smr, me));
                else if (g.m_MeshFilter != null && g.m_MeshRenderer != null) statics.Add((g, me));
            }
            foreach (var cr in ut.m_Children) if (cr.TryGet(out UTransform ct) && ct.m_GameObject.TryGet(out GameObject cg)) Walk(cg, me, false);
        }
        Walk(go, null, true);
        OfAddAvatarBones(part);
        var addedSkel = new HashSet<string>();
        foreach (var (g, _, _) in smrs)
        {
            var sk = OfSkinSkeleton(g, out _);
            if (sk != null && addedSkel.Add(sk.Key)) OfAddSkeletonBones(part, sk);
        }
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in part.Bones) if (!byName.ContainsKey(b.Name)) byName[b.Name] = b.Path;
        foreach (var (g, smr, mePath) in smrs)
        {
            int skinType = -1; foreach (var (cls, mb) in RootBehaviours(g)) if (cls == "PlayerModelSkin" && mb.ToType() is { } pd) skinType = Convert.ToInt32(pd["MaterialType"]);
            bool skinPart = !IsLowerLOD(g.m_Name) && RootBehaviours(g).Any(b => b.cls == "PlayerModelSkin");
            if (!smr.m_Enabled || (part.W.Lod0.Count > 0 ? !part.W.Lod0.Contains(smr.m_PathID) && !skinPart : IsLowerLOD(g.m_Name))) continue;
            if (!smr.m_Mesh.TryGet(out var mesh) || mesh.m_BindPose == null) continue;
            var am = SkinnedArrayMesh(mesh);
            if (am == null || am.GetSurfaceCount() == 0) continue;
            var sk = OfSkinSkeleton(g, out var target);
            int slots = Math.Max(smr.m_Bones?.Length ?? 0, Math.Max(mesh.m_BindPose.Length, target?.Length ?? 0));
            if (slots == 0) continue;
            var m = new OfMesh { Mesh = am, BonePaths = new string[slots], BoneNames = new string[slots], Binds = new Transform3D[slots], Shadow = g.m_Name.IndexOf("noshadow", StringComparison.OrdinalIgnoreCase) < 0 };
            for (int b = 0; b < slots; b++)
            {
                if (smr.m_Bones != null && b < smr.m_Bones.Length && smr.m_Bones[b].TryGet(out UTransform bt) && pathOf.TryGetValue(bt.m_PathID, out var bp)) m.BonePaths[b] = bp;
                if (target != null && b < target.Length && target[b] != null && byName.TryGetValue(target[b], out var np)) { m.BoneNames[b] = target[b]; m.BonePaths[b] ??= np; }
                m.Binds[b] = Transform3D.Identity;
                if (b < mesh.m_BindPose.Length)
                {
                    var bp2 = mesh.m_BindPose[b];   // AssetStudio Matrix4x4 names are transposed (see SkinnedBake)
                    m.Binds[b] = ZFlip(new Transform3D(new Basis(new Vector3(bp2.M00, bp2.M01, bp2.M02), new Vector3(bp2.M10, bp2.M11, bp2.M12), new Vector3(bp2.M20, bp2.M21, bp2.M22)), new Vector3(bp2.M30, bp2.M31, bp2.M32)));
                }
            }
            OfMats(m, am, smr, mesh);
            m.SkinType = skinType;
            part.Meshes.Add(m);
        }
        foreach (var (g, mePath) in statics)
        {
            var mr = g.m_MeshRenderer;
            if (!mr.m_Enabled || IsLowerLOD(g.m_Name) || !g.m_MeshFilter.m_Mesh.TryGet(out var mesh)) continue;
            var am = GetArrayMesh(mesh);
            if (am == null || am.GetSurfaceCount() == 0) continue;
            var m = new OfMesh { Mesh = am, Static = true, Bone = mePath, Shadow = mr.m_CastShadows != 0 };
            OfMats(m, am, mr, mesh);
            part.Meshes.Add(m);
        }
        _ofPartBuilds++;
        return part;
    }

    void OfMats(OfMesh m, ArrayMesh am, Renderer r, ASM mesh)
    {
        var mi = new MeshInstance3D { Mesh = am };
        ApplyMaterials(mi, r, mesh.assetsFile, mesh.m_PathID);
        int sc = am.GetSurfaceCount();
        m.Mats = new Material[sc]; m.UMats = new ASMMat[sc];
        for (int s = 0; s < sc; s++)
        {
            m.Mats[s] = mi.GetSurfaceOverrideMaterial(s) ?? mi.MaterialOverride ?? debugMat;
            if (m.Mats[s] == NoDrawMat) continue;
            if (r.m_Materials != null && r.m_Materials.Length > 0 && r.m_Materials[Math.Min(s, r.m_Materials.Length - 1)].TryGet(out ASMMat um)) m.UMats[s] = um;
            m.Mats[s] = OfClothMat(m.Mats[s], m.UMats[s]);
        }
        mi.Free();
    }

    // Clothing materials: the base colour is _Color (the generic converter lets a leftover particle _TintColor win: blue
    // hoodies), and Rust's colorize layer (_COLORIZELAYER_ON: _ColorizeMask R/G/B areas tinted by _ColorizeColorR/G/B — the
    // red hoodie is a grey hoodie with a red R area) needs its own shader.
    readonly Dictionary<(ulong, string), Material> _ofClothCache = new();
    readonly Shader[] _ofColorizeShader = new Shader[2];

    Material OfClothMat(Material gm, ASMMat um)
    {
        if (gm is not StandardMaterial3D sm || um == null) return gm;
        var key = (sm.GetInstanceId(), um.assetsFile?.fileName + ":" + um.m_PathID);
        if (_ofClothCache.TryGetValue(key, out var c)) return c;
        Material res = sm;
        bool tintStale = MatColor(um, "_TintColor", out _) && MatColor(um, "_Color", out var baseCol);
        Color col = tintStale && MatColor(um, "_Color", out var bc) ? new Color(bc.R, bc.G, bc.B, 1f) : sm.AlbedoColor;
        if (MatKw(um, "_COLORIZELAYER_ON") && sm.AlbedoTexture != null && um.m_SavedProperties?.m_TexEnvs is { } tex)
        {
            Texture2D mask = null;
            foreach (var kv in tex) if (kv.Key == "_ColorizeMask") mask = GetGodotTexture(kv.Value.m_Texture);
            if (mask != null)
            {
                bool cull = sm.CullMode != BaseMaterial3D.CullModeEnum.Disabled;
                var sh = _ofColorizeShader[cull ? 1 : 0] ??= new Shader { Code = OfColorizeCode(cull) };
                var x = new ShaderMaterial { Shader = sh, ResourceName = sm.ResourceName };
                x.SetShaderParameter("albedo_tex", sm.AlbedoTexture);
                x.SetShaderParameter("mask_tex", mask);
                x.SetShaderParameter("albedo_color", col);
                foreach (var ch in new[] { "R", "G", "B" })
                    x.SetShaderParameter("col_" + ch.ToLowerInvariant(), MatColor(um, "_ColorizeColor" + ch, out var cc) ? new Color(cc.R, cc.G, cc.B, 1f) : Colors.White);
                x.SetShaderParameter("has_normal", sm.NormalTexture != null);
                if (sm.NormalTexture != null) x.SetShaderParameter("normal_tex", sm.NormalTexture);
                x.SetShaderParameter("normal_scale", sm.NormalScale);
                x.SetShaderParameter("rough", sm.Roughness);
                x.SetShaderParameter("metal", sm.Metallic);
                x.SetShaderParameter("uv_scale", sm.Uv1Scale);
                x.SetShaderParameter("uv_offset", sm.Uv1Offset);
                x.SetShaderParameter("alpha_cut", sm.Transparency == BaseMaterial3D.TransparencyEnum.AlphaScissor ? sm.AlphaScissorThreshold : 0f);
                res = x;
            }
        }
        if (res == sm && tintStale && col != sm.AlbedoColor)
        {
            var d = (StandardMaterial3D)sm.Duplicate();
            d.AlbedoColor = col;
            res = d;
        }
        _ofClothCache[key] = res;
        return res;
    }

    static string OfColorizeCode(bool cull) => @"shader_type spatial;
render_mode " + (cull ? "cull_back" : "cull_disabled") + @";
uniform sampler2D albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D mask_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform bool has_normal;
uniform vec4 albedo_color : source_color = vec4(1.0);
uniform vec4 col_r : source_color = vec4(1.0);
uniform vec4 col_g : source_color = vec4(1.0);
uniform vec4 col_b : source_color = vec4(1.0);
uniform float normal_scale = 1.0;
uniform float rough = 0.8;
uniform float metal = 0.0;
uniform vec3 uv_scale = vec3(1.0);
uniform vec3 uv_offset = vec3(0.0);
uniform float alpha_cut = 0.0;
void fragment() {
	vec2 uv = UV * uv_scale.xy + uv_offset.xy;
	vec4 a = texture(albedo_tex, uv) * albedo_color;
	vec3 m = texture(mask_tex, uv).rgb;
	vec3 c = a.rgb;
	c *= mix(vec3(1.0), 2.0 * col_r.rgb, m.r);
	c *= mix(vec3(1.0), 2.0 * col_g.rgb, m.g);
	c *= mix(vec3(1.0), 2.0 * col_b.rgb, m.b);
	ALBEDO = c;
	ROUGHNESS = rough;
	METALLIC = metal;
	if (has_normal) { NORMAL_MAP = texture(normal_tex, uv).rgb; NORMAL_MAP_DEPTH = normal_scale; }
	if (alpha_cut > 0.0) { ALPHA = a.a; ALPHA_SCISSOR_THRESHOLD = alpha_cut; }
}
";

    // ---------------------------------------------------------------- item skins (ItemSkin.Materials over Skinnable.Groups[].Material)
    readonly Dictionary<(int, ulong), List<(ASMMat from, PPtr<ASMMat> to)>> _ofSkinMap = new();

    List<(ASMMat from, PPtr<ASMMat> to)> OfSkinSwaps(OfItem it, ulong skin)
    {
        if (skin == 0 || it == null) return null;
        if (_ofSkinMap.TryGetValue((it.Id, skin), out var c)) return c;
        List<(ASMMat, PPtr<ASMMat>)> res = null;
        try
        {
            foreach (var (sid, _, asset) in it.Skins)
            {
                var sk = OfAsset(asset); var d = sk?.ToType(); if (d == null) continue;
                ulong ws = 0; try { ws = Convert.ToUInt64(d["workshopID"]); } catch { }
                if (sid != skin && ws != skin) continue;
                if (PPtrOf<MonoBehaviour>(d["Skinnable"], sk.assetsFile) is not { } spp || !spp.TryGet(out var skn) || skn.ToType()?["Groups"] is not System.Collections.IList groups || d["Materials"] is not System.Collections.IList mats) break;
                res = new();
                for (int i = 0; i < groups.Count && i < mats.Count; i++)
                    if (PPtrOf<ASMMat>(AsDict(groups[i])?["Material"], skn.assetsFile) is { } fp && fp.TryGet(out ASMMat from) && PPtrOf<ASMMat>(mats[i], sk.assetsFile) is { } tp)
                        res.Add((from, tp));
                break;
            }
        }
        catch (Exception ex) { GD.PrintErr($"[outfit] skin {skin} of {it.Short}: {ex.Message}"); }
        _ofSkinMap[(it.Id, skin)] = res;
        return res;
    }

    static bool OfSameMat(ASMMat a, ASMMat b) => a != null && b != null && (ReferenceEquals(a, b) || (a.m_PathID == b.m_PathID && a.assetsFile?.fileName == b.assetsFile?.fileName) || (a.m_Name == b.m_Name && !string.IsNullOrEmpty(a.m_Name)));

    // ---------------------------------------------------------------- avatar
    sealed class OfUse { public OfPart Part; public List<(ASMMat from, PPtr<ASMMat> to)> Swaps; public bool Body, Hair; }

    string _ofLastInfo = "";

    // any co-op / preferences avatar string → an animated player (falls back to the old suit avatar without bundles)
    AnimAvatar BuildPlayerAvatar(string spec)
    {
        var a = BuildOutfitAvatar(OfFromSpec(spec));
        if (a == null) return BuildAnimAvatar(spec != null && spec.StartsWith("assets/prefabs/clothes/") ? spec : "");
        a.Suit = spec;
        return a;
    }

    AnimAvatar BuildOutfitAvatar(Outfit o)
    {
        if (bundles == null || o == null) return null;
        HumanAnimReady();   // before the parts are read: they take the avatar's bones
        var cat = OfCatalog();
        var lk = OfResolveLook(o);
        if (lk == null || cat == null) return null;
        var uses = new List<OfUse>();
        int removeSkin = 0, removeHair = 0;
        var worn = new List<(OfItem it, ulong skin)>();
        foreach (var (id, skin) in o.Wear) if (cat.TryGetValue(id, out var it) && worn.Count < 12) { worn.Add((it, skin)); var w = OfWearOf(it); if (w != null) { removeSkin |= w.RemoveSkin; removeHair |= w.RemoveHair; } }
        var s = lk.Set;
        void Body(string p, int flag) { if ((removeSkin & flag) == 0 && OfPartOf(p) is { } pt) uses.Add(new OfUse { Part = pt, Body = true }); }
        Body(s.Torso, 1); Body(s.Legs, 8); Body(s.Feet, 2); Body(s.Hands, 4); Body(s.Head, 0x10);
        void Hair(OfHair h, int flag) { if (h?.Prefab != null && (removeHair & flag) == 0 && (removeSkin & 0x10) == 0 && OfPartOf(h.Prefab) is { } pt) uses.Add(new OfUse { Part = pt, Hair = true }); }
        Hair(lk.HeadHair, 1); Hair(lk.Brow, 2); Hair(lk.Beard, 4);
        foreach (var (it, skin) in worn)
        {
            var p = lk.Female && !string.IsNullOrEmpty(it.PrefabF) ? it.PrefabF : it.Prefab;
            if (OfPartOf(p) is { } pt) uses.Add(new OfUse { Part = pt, Swaps = OfSkinSwaps(it, skin) });
        }
        if (uses.Count == 0 || uses.All(u => u.Part.Meshes.Count == 0)) return null;
        var av = OfAssemble(uses, s, lk, OfFormat(o));
        _ofLastInfo += $" worn={worn.Count}/{o.Wear.Count}";
        return av;
    }

    // parts → one skeleton with skinned meshes (s, lk: the body's skin set and look; null for a suit prefab alone)
    AnimAvatar OfAssemble(List<OfUse> uses, OfSkinSet s, OfLook lk, string suit)
    {
        var a = new AnimAvatar { Suit = suit };
        var root = new Node3D { Name = "Avatar" };
        var skel = new Skeleton3D { Name = "Skeleton" };
        root.AddChild(skel);
        var byPath = new Dictionary<string, int>(StringComparer.Ordinal); var byName = new Dictionary<string, int>(StringComparer.Ordinal); var names = new HashSet<string>();
        foreach (var u in uses)
            foreach (var b in u.Part.Bones)
            {
                if (byPath.ContainsKey(b.Path)) continue;
                int parent = b.Parent != null && byPath.TryGetValue(b.Parent, out var pb) ? pb : -1;
                if (b.Parent == null && u.Part.W.Follow.Length > 0) parent = skel.FindBone(u.Part.W.Follow);   // follow-bone wearables hang on that bone
                string nm = b.Name; if (!names.Add(nm)) { nm = b.Name + "_" + skel.GetBoneCount(); names.Add(nm); }
                int bi = skel.GetBoneCount();
                skel.AddBone(nm);
                if (parent >= 0) skel.SetBoneParent(bi, parent);
                skel.SetBoneRest(bi, b.Rest);
                byPath[b.Path] = bi;
                if (!byName.ContainsKey(b.Name)) byName[b.Name] = bi;
            }
        skel.ResetBonePoses();
        int skins = 0;
        foreach (var u in uses)
            foreach (var m in u.Part.Meshes)
            {
                var mats = (Material[])m.Mats.Clone();
                if (u.Swaps != null)
                    for (int k = 0; k < mats.Length; k++)
                        foreach (var (from, to) in u.Swaps) if (OfSameMat(m.UMats[k], from)) { if (GetMaterial(to) is { } tm && to.TryGet(out ASMMat tum)) mats[k] = OfClothMat(tm, tum); break; }
                if (s != null && m.SkinType >= 0 && mats.Length > 0)
                {
                    if (OfSkinMat(s, m.SkinType) is { } sm) mats[0] = sm;   // OutfitFerrite.cs: Unity PPtr or Ferrite guid
                }
                if (u.Hair && lk?.Dye is Color dye) for (int k = 0; k < mats.Length; k++) mats[k] = OfDyed(mats[k], dye);
                var mi = new MeshInstance3D { Name = m.Mesh.ResourceName, Mesh = m.Mesh, CastShadow = m.Shadow ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off, ExtraCullMargin = 1.5f };
                string tattooSlot = s == null ? null : !u.Hair && m.SkinType != 1 && u.Part.Path == s.Head ? "head"
                    : !u.Hair && (u.Part.Path == s.Torso || u.Part.Path == s.Legs || u.Part.Path == s.Feet || u.Part.Path == s.Hands) ? "body" : null;
                if (tattooSlot != null) mi.SetMeta("tattoo_slot", tattooSlot);
                if (u.Hair || tattooSlot == "head") mi.SetMeta("face", 1);   // SceneFaceRig.cs: what moves with the face
                for (int k = 0; k < mats.Length; k++) mi.SetSurfaceOverrideMaterial(k, mats[k]);
                if (m.Static)
                {
                    if (m.Bone == null || !byPath.TryGetValue(m.Bone, out var bi)) continue;
                    var att = new BoneAttachment3D { Name = "Att_" + skel.GetBoneName(bi), BoneName = skel.GetBoneName(bi) };
                    skel.AddChild(att); att.AddChild(mi);
                    continue;
                }
                var skin = new Skin();
                for (int b = 0; b < m.BonePaths.Length; b++)
                {
                    int bi = 0;
                    if (m.BonePaths[b] != null && byPath.TryGetValue(m.BonePaths[b], out var bp)) bi = bp;
                    else if (m.BoneNames != null && b < m.BoneNames.Length && m.BoneNames[b] != null && byName.TryGetValue(m.BoneNames[b], out var bn)) bi = bn;
                    skin.AddBind(bi, m.Binds[b]);
                }
                skel.AddChild(mi);
                mi.Skin = skin; mi.Skeleton = new NodePath("..");
                skins++;
            }
        a.Root = root; a.Skel = skel; a.Bones = skel.GetBoneCount(); a.Skins = skins;
        if (_humAv != null)
        {
            a.AvToBone = new int[_humAv.N];
            for (int i = 0; i < _humAv.N; i++)
            {
                int b = -1;
                if (byPath.TryGetValue(_humAv.Path[i], out var bp)) b = bp;
                else
                {
                    string nm = _humAv.Path[i] ?? "";
                    int slash = nm.LastIndexOf('/');
                    if (slash >= 0) nm = nm[(slash + 1)..];
                    if (byName.TryGetValue(nm, out var bn)) b = bn;
                }
                a.AvToBone[i] = b;
                if (b >= 0) a.Mapped++;
            }
            a.Lt = new System.Numerics.Vector3[_humAv.N]; a.Lq = new System.Numerics.Quaternion[_humAv.N]; a.Ls = new System.Numerics.Vector3[_humAv.N];
        }
        else a.AvToBone = Array.Empty<int>();
        _ofAvatarBuilds++;
        _ofLastInfo = $"{s?.Name} {(lk?.Female == true ? "female" : "male")} parts={uses.Count} ({string.Join(",", uses.Select(u => System.IO.Path.GetFileNameWithoutExtension(u.Part.Path)))}) meshes={skins} bones={a.Bones} mapped={a.Mapped}";
        return a;
    }

    readonly Dictionary<(ulong, Color), Material> _ofDyeCache = new();
    Material OfDyed(Material m, Color dye)
    {
        if (m is not StandardMaterial3D sm) return m;
        var key = (sm.GetInstanceId(), dye);
        if (_ofDyeCache.TryGetValue(key, out var c)) return c;
        var d = (StandardMaterial3D)sm.Duplicate();
        d.AlbedoColor = new Color(sm.AlbedoColor.R * dye.R, sm.AlbedoColor.G * dye.G, sm.AlbedoColor.B * dye.B, sm.AlbedoColor.A);
        _ofDyeCache[key] = d;
        return d;
    }

    // one idle frame (static avatars: save editor sleepers, previews before they tick)
    void OfPoseIdle(AnimAvatar a)
    {
        if (a?.Skel == null || _humAv == null) return;
        AnimAvatarTick(a, new AnimIn { Grounded = true }, 0.016f);
    }

    // ---------------------------------------------------------------- held items: belt item → its held entity prefab
    string OfHeldPrefab(int itemId) { OfCatalog(); return _ofHeld != null && _ofHeld.TryGetValue(itemId, out var p) ? p : null; }

    string OfDesc(AnimAvatar av)
    {
        if (av?.Root == null) return "none";
        var mis = av.Root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>().ToList();
        int skinned = mis.Count(m => m.Skin != null);
        var mats = mis.SelectMany(m => Enumerable.Range(0, m.Mesh?.GetSurfaceCount() ?? 0).Select(i => m.GetSurfaceOverrideMaterial(i)?.ResourceName ?? "?")).Distinct().Take(14);
        return $"meshes={mis.Count} skinned={skinned} bones={av.Bones} mapped={av.Mapped} r_prop={(av.Skel?.FindBone("r_prop") ?? -1) >= 0} mats=[{string.Join(",", mats)}]";
    }
}
