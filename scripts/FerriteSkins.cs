using Godot;
using Ferrite.Content.Format;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

namespace RustBuild;

// Item skins on Ferrite: ItemDefinition.skins is gone from the cooked items; every approved skin is its own ItemSkin
// asset (*.itemskin.asset: itemname = the item's shortname, id, workshopID, Materials, Skinnable). This index gives the
// skin lists the shape ItemDefinition.skins had ({ id, name = asset path }), so the skin editor, sprays and outfits read
// them unchanged (the assets themselves resolve through the Ferrite shim).
public partial class Main
{
    Dictionary<string, List<object>> _fItemSkins;

    Dictionary<string, List<object>> FerriteItemSkins()
    {
        if (_fItemSkins != null) return _fItemSkins;
        var d = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
        if (!FerriteReady) return d;
        var paths = new List<string>();
        _ferrite.ForEachEntry((p, i, path, k) => { if (k == CookedKind.Data && path.EndsWith(".itemskin.asset", StringComparison.OrdinalIgnoreCase)) paths.Add(path); });
        // the client and the server pack both hold them
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var t = OfAsset(path)?.ToType();
                if (t?["itemname"] is not string item || item.Length == 0) continue;
                long id = t["id"] is null ? 0 : Convert.ToInt64(t["id"], System.Globalization.CultureInfo.InvariantCulture);
                if (!d.TryGetValue(item, out var l)) d[item] = l = new List<object>();
                l.Add(new OrderedDictionary { ["id"] = id, ["name"] = path });
            }
            catch (Exception ex) { GD.PrintErr($"[skins] {path}: {ex.Message}"); }
        }
        GD.Print($"[skins] ferrite: {paths.Count} item skins for {d.Count} items");
        return _fItemSkins = d;
    }

    /// <summary>ItemDefinition.skins, or on Ferrite the item's ItemSkin assets in the same shape.</summary>
    System.Collections.IList ItemSkinList(System.Collections.IDictionary def)
    {
        if (def?["skins"] is System.Collections.IList sl && sl.Count > 0) return sl;
        if (FerriteReady && def?["shortname"] is string sn && FerriteItemSkins().TryGetValue(sn, out var fl)) return fl;
        return def?["skins"] as System.Collections.IList;
    }

    // A material texture read now (UI pictures): Ferrite textures decode on workers and bind a placeholder first.
    Texture2D TexNow(AssetStudio.PPtr<AssetStudio.Texture> p)
    {
        if (p != null && FerriteSynthTex(p.m_PathID, out var g) && FerriteSmallImage(g, 1024) is Image img) return ImageTexture.CreateFromImage(img);
        return GetGodotTexture(p);
    }
}
