using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Color = Godot.Color;

namespace RustBuild;

// loot49: item details on every chosen item (loot profiles, vending stock, spawn loadout, dig loot): workshop skin, custom name,
// condition, note text, liquid (water jugs, bottles, buckets…), magazine ammo, weapon attachments (each with a skin), contents
// of items that hold items (fuel in tools, …), cassette audio (.ogg) and photo pictures. Stored as one compact JSON string per
// entry: <rbItem> inside LootableItemData / VendingItemData (XmlSerializer readers skip unknown elements, so other editors and
// the server extension read the profiles unchanged), field 20 of the .lprof / .vprof preset files, attribute x on loadout /
// dig items. Audio / pictures live once in the RustBuild data (<itemmedia id kind name>base64</itemmedia>, only the ones an
// entry uses) and in the user's ItemMedia folder (presets used on another map find them there). The server plugin
// (RustBuildHelper feature "items") creates the items with all of it.
public partial class Main
{
    public sealed class ItemX
    {
        [JsonPropertyName("item")] public string Item { get; set; }          // sub-items only (attachments, contents)
        [JsonPropertyName("amount")] public int Amount { get; set; }
        [JsonPropertyName("skin")] public ulong Skin { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("text")] public string Text { get; set; }
        [JsonPropertyName("cond")] public int Cond { get; set; }             // condition % (0 = the game's)
        [JsonPropertyName("liquid")] public string Liquid { get; set; }
        [JsonPropertyName("liquidAmount")] public int LiquidAmount { get; set; }
        [JsonPropertyName("ammo")] public string Ammo { get; set; }
        [JsonPropertyName("ammoAmount")] public int AmmoAmount { get; set; }
        [JsonPropertyName("mods")] public List<ItemX> Mods { get; set; }
        [JsonPropertyName("contents")] public List<ItemX> Contents { get; set; }
        [JsonPropertyName("audio")] public string Audio { get; set; }        // media id (.ogg)
        [JsonPropertyName("photo")] public string Photo { get; set; }        // media id (.jpg)
        // Settings of the server extension's own profiles that the older loot / vending data has no field for. Read from a
        // map made in the other editor and written back to its profiles (ExtensionData.cs); no editor fields yet.
        [JsonPropertyName("weight")] public float? Weight { get; set; }      // loot: pick weight (the extension's default 1)
        [JsonPropertyName("condMin")] public int CondMin { get; set; }       // loot: lowest condition % (0 = same as cond)
        [JsonPropertyName("stock")] public int? Stock { get; set; }          // vending: max stock (−1 = no limit)
        [JsonPropertyName("refill")] public int? Refill { get; set; }        // vending: refill amount
        [JsonPropertyName("refillDelay")] public float? RefillDelay { get; set; }
        [JsonPropertyName("rndPrice")] public bool RndPrice { get; set; }    // vending: random price between priceMin and priceMax
        [JsonPropertyName("priceMin")] public int PriceMin { get; set; }
        [JsonPropertyName("priceMax")] public int PriceMax { get; set; }
        [JsonPropertyName("lowChance")] public float LowChance { get; set; } // vending: chance of a low price between lowMin and lowMax
        [JsonPropertyName("lowMin")] public int LowMin { get; set; }
        [JsonPropertyName("lowMax")] public int LowMax { get; set; }
        [JsonIgnore] public bool HasProfileExtras => Weight != null || CondMin > 0 || Stock != null || Refill != null || RefillDelay != null || RndPrice || PriceMin != 0 || PriceMax != 0 || LowChance != 0f || LowMin != 0 || LowMax != 0;

        public bool IsEmpty => !HasProfileExtras && Skin == 0 && string.IsNullOrEmpty(Name) && string.IsNullOrEmpty(Text) && Cond <= 0 && string.IsNullOrEmpty(Liquid)
            && string.IsNullOrEmpty(Ammo) && AmmoAmount <= 0 && (Mods == null || Mods.Count == 0) && (Contents == null || Contents.Count == 0) && string.IsNullOrEmpty(Audio) && string.IsNullOrEmpty(Photo);
        public ItemX Clone()
        {
            var c = (ItemX)MemberwiseClone();
            c.Mods = Mods?.Select(m => m.Clone()).ToList(); c.Contents = Contents?.Select(m => m.Clone()).ToList();
            return c;
        }
        public void Normalize()
        {
            if (string.IsNullOrWhiteSpace(Name)) Name = null;
            if (string.IsNullOrEmpty(Text)) Text = null;
            if (string.IsNullOrEmpty(Liquid) || LiquidAmount <= 0) { Liquid = null; LiquidAmount = 0; }
            if (string.IsNullOrEmpty(Audio)) Audio = null;
            if (string.IsNullOrEmpty(Photo)) Photo = null;
            if (string.IsNullOrEmpty(Ammo)) Ammo = null;
            if (Cond < 0 || Cond > 100) Cond = Math.Clamp(Cond, 0, 100);
            foreach (var l in new[] { Mods, Contents }) if (l != null) { l.RemoveAll(m => string.IsNullOrEmpty(m.Item)); foreach (var m in l) m.Normalize(); }
            if (Mods != null && Mods.Count == 0) Mods = null;
            if (Contents != null && Contents.Count == 0) Contents = null;
        }
    }

    static readonly JsonSerializerOptions LootItemDetailsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static ItemX LootItemDetailsParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ItemX>(json, LootItemDetailsJson); } catch (Exception ex) { GD.PrintErr($"[lootitems] unreadable item details: {ex.Message}"); return null; }
    }
    // canonical string (null = nothing set)
    static string LootItemDetailsStr(ItemX x)
    {
        if (x == null) return null;
        x = x.Clone(); x.Normalize();
        if (x.IsEmpty && x.Item == null) return null;
        return JsonSerializer.Serialize(x, LootItemDetailsJson);
    }
    // the <rbItem> element of a loot / vending entry (null = none: XElement skips it)
    static XElement LootItemDetailsXmlEl(string json) => string.IsNullOrEmpty(json) ? null : new XElement("rbItem", json);
    static string LootItemDetailsFromXml(XElement it) { var v = it?.Element("rbItem")?.Value; return string.IsNullOrWhiteSpace(v) ? null : v.Trim(); }

    // short summary for lists: "skin · 2 attachments · water 1000 ml"
    string LootItemDetailsSummary(string json)
    {
        var x = LootItemDetailsParse(json);
        if (x == null) return "";
        var p = new List<string>();
        if (x.Skin != 0) p.Add("skin");
        if (!string.IsNullOrEmpty(x.Name)) p.Add($"\"{x.Name}\"");
        if (x.Cond > 0) p.Add($"{x.Cond}%");
        if (!string.IsNullOrEmpty(x.Text)) p.Add("text");
        if (!string.IsNullOrEmpty(x.Liquid)) p.Add($"{ItemName(x.Liquid)} {x.LiquidAmount}");
        if (!string.IsNullOrEmpty(x.Ammo) || x.AmmoAmount > 0) p.Add($"{x.AmmoAmount} {(string.IsNullOrEmpty(x.Ammo) ? "rounds" : ItemName(x.Ammo))}");
        if (x.Mods?.Count > 0) p.Add(x.Mods.Count == 1 ? "1 attachment" : $"{x.Mods.Count} attachments");
        if (x.Contents?.Count > 0) p.Add(x.Contents.Count == 1 ? $"{ItemName(x.Contents[0].Item)} inside" : $"{x.Contents.Count} items inside");
        if (!string.IsNullOrEmpty(x.Audio)) p.Add("audio");
        if (!string.IsNullOrEmpty(x.Photo)) p.Add("photo");
        return string.Join(" · ", p);
    }

    // ---------------------------------------------------------------- media (cassette audio, photos)
    public sealed class ItemMediaFile { public string Kind = "", Name = ""; public byte[] Data; }
    readonly Dictionary<string, ItemMediaFile> _lootItemDetailsMedia = new();
    const int LootItemDetailsMaxOgg = 5 * 1024 * 1024 - 1024, LootItemDetailsPhotoSide = 1024;   // the game refuses cassette files of 5 MB and more
    static string LootItemDetailsMediaDir => UserFile("ItemMedia");

    static string LootItemDetailsMediaId(byte[] d) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(d)).Substring(0, 16).ToLowerInvariant();

    string LootItemDetailsAddMedia(byte[] data, string kind, string name)
    {
        string id = LootItemDetailsMediaId(data);
        _lootItemDetailsMedia[id] = new ItemMediaFile { Kind = kind, Name = name ?? "", Data = data };
        try { System.IO.Directory.CreateDirectory(LootItemDetailsMediaDir); string f = System.IO.Path.Combine(LootItemDetailsMediaDir, id + "." + kind); if (!System.IO.File.Exists(f)) System.IO.File.WriteAllBytes(f, data); } catch (Exception ex) { GD.PrintErr($"[lootitems] media cache: {ex.Message}"); }
        return id;
    }

    ItemMediaFile LootItemDetailsGetMedia(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (_lootItemDetailsMedia.TryGetValue(id, out var m)) return m;
        foreach (var k in new[] { "ogg", "jpg" })
        {
            string f = System.IO.Path.Combine(LootItemDetailsMediaDir, id + "." + k);
            try { if (System.IO.File.Exists(f)) return _lootItemDetailsMedia[id] = new ItemMediaFile { Kind = k, Name = id + "." + k, Data = System.IO.File.ReadAllBytes(f) }; } catch { }
        }
        return null;
    }

    // every item-details string of the map (loot / vending profiles, loadout, dig loot)
    IEnumerable<string> LootItemDetailsAllJson()
    {
        foreach (var c in _loot ?? new()) foreach (var i in c.items) if (i.x != null) yield return i.x;
        foreach (var c in _vending ?? new()) foreach (var i in c.items) if (i.x != null) yield return i.x;
        foreach (var i in _lo.Items) if (!string.IsNullOrEmpty(i.X)) yield return i.X;
        foreach (var a in _digAreas) foreach (var i in a.Items) if (!string.IsNullOrEmpty(i.X)) yield return i.X;
    }
    static IEnumerable<string> LootItemDetailsMediaRefs(ItemX x)
    {
        if (x == null) yield break;
        if (!string.IsNullOrEmpty(x.Audio)) yield return x.Audio;
        if (!string.IsNullOrEmpty(x.Photo)) yield return x.Photo;
        foreach (var s in (x.Mods ?? new()).Concat(x.Contents ?? new())) foreach (var r in LootItemDetailsMediaRefs(s)) yield return r;
    }

    // MapExt hooks: write the media the map's entries use; read them back (null = reset)
    int LootItemDetailsWriteXml(XElement root)
    {
        int n = 0;
        foreach (var id in LootItemDetailsAllJson().SelectMany(j => LootItemDetailsMediaRefs(LootItemDetailsParse(j))).Distinct())
        {
            var m = LootItemDetailsGetMedia(id);
            if (m?.Data == null) { GD.PrintErr($"[lootitems] media {id} is missing (not saved)"); continue; }
            root.Add(new XElement("itemmedia", new XAttribute("id", id), new XAttribute("kind", m.Kind), new XAttribute("name", m.Name ?? ""), Convert.ToBase64String(m.Data)));
            n++;
        }
        return n;
    }
    void LootItemDetailsLoadXml(XElement root)
    {
        _lootItemDetailsMedia.Clear();
        if (root == null) return;
        foreach (var e in root.Elements("itemmedia"))
        {
            string id = (string)e.Attribute("id"); if (string.IsNullOrEmpty(id)) continue;
            try { _lootItemDetailsMedia[id] = new ItemMediaFile { Kind = (string)e.Attribute("kind") ?? "", Name = (string)e.Attribute("name") ?? "", Data = Convert.FromBase64String(e.Value.Trim()) }; } catch { }
        }
        if (_lootItemDetailsMedia.Count > 0) GD.Print($"[lootitems] {_lootItemDetailsMedia.Count} item audio / picture file(s) in the map");
    }

    // length of an Ogg Vorbis file in seconds (last page granule / sample rate, as the game checks it), -1 = not Ogg Vorbis
    static double LootItemDetailsOggSeconds(byte[] t)
    {
        if (t == null || t.Length < 64 || t[0] != 'O' || t[1] != 'g' || t[2] != 'g' || t[3] != 'S') return -1;
        long gran = -1; int rate = -1;
        for (int i = t.Length - 14; i >= 0; i--) if (t[i] == 'O' && t[i + 1] == 'g' && t[i + 2] == 'g' && t[i + 3] == 'S') { gran = BitConverter.ToInt64(t, i + 6); break; }
        for (int i = 0; i < t.Length - 16; i++) if (t[i] == 'v' && t[i + 1] == 'o' && t[i + 2] == 'r' && t[i + 3] == 'b' && t[i + 4] == 'i' && t[i + 5] == 's') { rate = BitConverter.ToInt32(t, i + 11); break; }
        return gran < 0 || rate <= 0 ? -1 : gran / (double)rate;
    }

    // any picture → JPG, longest side ≤ 1024 (photos are stored as JPG by the game)
    static byte[] LootItemDetailsToJpg(byte[] file, out int w, out int h, out string err)
    {
        w = h = 0; err = null;
        var img = new Image();
        Error e = file.Length > 3 && file[0] == 0x89 && file[1] == 'P' ? img.LoadPngFromBuffer(file)
                : file.Length > 2 && file[0] == 0xFF && file[1] == 0xD8 ? img.LoadJpgFromBuffer(file)
                : file.Length > 12 && file[8] == 'W' && file[9] == 'E' ? img.LoadWebpFromBuffer(file)
                : file.Length > 2 && file[0] == 'B' && file[1] == 'M' ? img.LoadBmpFromBuffer(file)
                : img.LoadPngFromBuffer(file);
        if (e != Error.Ok || img.IsEmpty()) { err = "not a PNG, JPG, WebP or BMP picture"; return null; }
        if (img.GetFormat() != Image.Format.Rgb8) img.Convert(Image.Format.Rgb8);
        int sw = img.GetWidth(), sh = img.GetHeight();
        float s = Mathf.Min(1f, LootItemDetailsPhotoSide / (float)Mathf.Max(sw, sh));
        if (s < 1f) img.Resize(Mathf.Max(1, Mathf.RoundToInt(sw * s)), Mathf.Max(1, Mathf.RoundToInt(sh * s)), Image.Interpolation.Cubic);
        w = img.GetWidth(); h = img.GetHeight();
        return img.SaveJpgToBuffer(0.85f);
    }

    // ---------------------------------------------------------------- what an item supports (read from its item prefab)
    public sealed class ItemTreeRow
    {
        public string Short = ""; public int Cat, Stack = 1, ItemType = 1, Occupy = 1, AmmoType;   // light: every item
        public bool Full, Cond, Text, Photo; public float MaxCond, Cassette;
        public int LiquidMax, ModCap, ModSlots, ContCap, MagSize, AmmoFlags; public string ContOnly, AmmoDefault;
        public bool Any => Cond || Text || Photo || Cassette > 0 || LiquidMax > 0 || ModCap > 0 || ContCap > 0 || MagSize > 0;
    }
    Dictionary<string, ItemTreeRow> _lootItemDetailsTr; Dictionary<string, string> _lootItemDetailsPath;

    static System.Collections.IDictionary LootItemDetailsDict(object o) => o as System.Collections.IDictionary;
    static int LootItemDetailsInt(object o, int d = 0) { try { return o == null ? d : Convert.ToInt32(o); } catch { return d; } }
    static string LootItemDetailsCls(MonoBehaviour mb) => mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : null;
    static IEnumerable<MonoBehaviour> LootItemDetailsBehaviours(GameObject go)
    {
        go.EnsureLinks();
        foreach (var cp in go.m_Components) if (cp.TryGet<AssetStudio.Object>(out var c) && c is MonoBehaviour mb) yield return mb;
    }
    static string LootItemDetailsPPtrShort(object pp, MonoBehaviour from)
    {
        if (LootItemDetailsDict(pp) is not { } d) return null;
        try
        {
            long pid = Convert.ToInt64(d["m_PathID"]);
            if (pid != 0 && new PPtr<AssetStudio.Object>(Convert.ToInt32(d["m_FileID"]), pid, from.assetsFile).TryGet(out var o) && o is MonoBehaviour im && LootItemDetailsDict(im.ToType()) is { } t)
                return t["shortname"] as string;
        }
        catch { }
        return null;
    }

    // light traits of every item (ItemDefinition + ItemModProjectile), once
    Dictionary<string, ItemTreeRow> LootItemDetailsTraits()
    {
        if (_lootItemDetailsTr != null) return _lootItemDetailsTr;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = new Dictionary<string, ItemTreeRow>(); var paths = new Dictionary<string, string>();
        if (bundles != null && pool != null)
            foreach (var p in pool.Paths.Where(p => p.EndsWith(".item.prefab")))
            {
                GameObject go = null; try { go = ResolveDataGo(p); } catch { }
                if (go == null) continue;
                try
                {
                    var tr = new ItemTreeRow(); int proj = 0;
                    foreach (var mb in LootItemDetailsBehaviours(go))
                    {
                        string c = LootItemDetailsCls(mb);
                        if (c == "ItemDefinition" && LootItemDetailsDict(mb.ToType()) is { } t)
                        {
                            tr.Short = t["shortname"] as string ?? ""; tr.Cat = LootItemDetailsInt(t["category"]); tr.Stack = Math.Max(1, LootItemDetailsInt(t["stackable"], 1));
                            tr.ItemType = LootItemDetailsInt(t["itemType"], 1); tr.Occupy = LootItemDetailsInt(t["occupySlots"], 1);
                        }
                        else if (c == "ItemModProjectile" && LootItemDetailsDict(mb.ToType()) is { } pj) proj = LootItemDetailsInt(pj["ammoType"]);
                    }
                    tr.AmmoType = proj;
                    if (tr.Short.Length > 0 && !r.ContainsKey(tr.Short)) { r[tr.Short] = tr; paths[tr.Short] = p; }
                }
                catch (Exception ex) { GD.PrintErr($"[lootitems] {p}: {ex.Message}"); }
            }
        _lootItemDetailsTr = r; _lootItemDetailsPath = paths;
        GD.Print($"[lootitems] item traits: {r.Count} items in {sw.ElapsedMilliseconds} ms");
        return r;
    }

    // full traits of one item (containers, held entity magazine, cassette, photo)
    ItemTreeRow LootItemDetailsTraitsOf(string sn)
    {
        if (string.IsNullOrEmpty(sn)) return new ItemTreeRow();
        var all = LootItemDetailsTraits();
        if (!all.TryGetValue(sn, out var tr)) return new ItemTreeRow { Short = sn, Full = true };
        if (tr.Full) return tr;
        tr.Full = true;
        tr.Text = sn == "note";
        try
        {
            var go = _lootItemDetailsPath.TryGetValue(sn, out var p) ? ResolveDataGo(p) : null;
            if (go == null) return tr;
            foreach (var mb in LootItemDetailsBehaviours(go))
            {
                string c = LootItemDetailsCls(mb);
                if (LootItemDetailsDict(mb.ToType()) is not { } t) continue;
                if (c == "ItemDefinition")
                {
                    if (LootItemDetailsDict(t["condition"]) is { } cd && (cd["enabled"] is bool en ? en : LootItemDetailsInt(cd["enabled"]) != 0)) { tr.Cond = true; try { tr.MaxCond = Convert.ToSingle(cd["max"]); } catch { } }
                }
                else if (t.Contains("availableSlots") && t.Contains("capacity") && t.Contains("onlyAllowedContents"))
                {   // ItemModContainer (+ subclasses)
                    int cap = LootItemDetailsInt(t["capacity"]), allowed = LootItemDetailsInt(t["onlyAllowedContents"], 1);
                    int slots = 0; if (t["availableSlots"] is System.Collections.IEnumerable sl) foreach (var s in sl) slots |= LootItemDetailsInt(s);
                    if ((allowed & 2) != 0) tr.LiquidMax = Math.Max(1, LootItemDetailsInt(t["maxStackSize"]));
                    else if (slots != 0 && (slots & ~1) != 0) { tr.ModCap = Math.Max(tr.ModCap, cap); tr.ModSlots |= slots; }
                    else if (cap > 0 && tr.ContCap == 0) { tr.ContCap = cap; tr.ContOnly = LootItemDetailsPPtrShort(t["onlyAllowedItemType"], mb); }
                }
                else if (c == "ItemModEntity" || c == "ItemModEntityReference")
                {
                    var hp = RefPath(t["entityPrefab"]);
                    var held = hp != null ? ResolveDataGo(hp) : null;
                    if (held != null)
                        foreach (var hb in LootItemDetailsBehaviours(held))
                            if (LootItemDetailsDict(hb.ToType()) is { } h && LootItemDetailsDict(h["primaryMagazine"]) is { } mag)
                            {
                                var def = LootItemDetailsDict(mag["definition"]);
                                tr.MagSize = def != null ? LootItemDetailsInt(def["builtInSize"]) : LootItemDetailsInt(mag["capacity"]);
                                tr.AmmoFlags = def != null ? LootItemDetailsInt(def["ammoTypes"]) : 0;
                                tr.AmmoDefault = LootItemDetailsPPtrShort(mag["ammoType"], hb);
                                break;
                            }
                }
                else if (c == "ItemModCassette")
                {
                    tr.Cassette = 15f;
                    var ep = RefPath(t["entityPrefab"]);
                    var eg = ep != null ? ResolveDataGo(ep) : null;
                    if (eg != null) foreach (var eb in LootItemDetailsBehaviours(eg)) if (LootItemDetailsDict(eb.ToType()) is { } ct && ct.Contains("MaxCassetteLength")) { try { tr.Cassette = Convert.ToSingle(ct["MaxCassetteLength"]); } catch { } break; }
                }
                else if (c == "ItemModPhoto") tr.Photo = true;
            }
        }
        catch (Exception ex) { GD.PrintErr($"[lootitems] traits {sn}: {ex.Message}"); }
        return tr;
    }

    // choices for the details editor
    List<string> LootItemDetailsLiquids() => LootItemDetailsTraits().Values.Where(t => t.ItemType == 2).Select(t => t.Short).OrderBy(s => s).ToList();
    List<string> LootItemDetailsAmmoFor(ItemTreeRow w) => w.AmmoFlags == 0 ? new() : LootItemDetailsTraits().Values.Where(t => (t.AmmoType & w.AmmoFlags) != 0).Select(t => t.Short).OrderBy(ItemName).ToList();
    List<string> LootItemDetailsModsFor(ItemTreeRow w) => w.ModSlots == 0 ? new() : LootItemDetailsTraits().Values.Where(t => t.Occupy > 1 && (t.Occupy & w.ModSlots) != 0 && (t.Occupy & ~w.ModSlots) == 0 && t.Short != w.Short).Select(t => t.Short).OrderBy(ItemName).ToList();
}
