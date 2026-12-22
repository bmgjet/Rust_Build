using System.Linq;
using System.Collections.Generic;
using RustBuild.MapIO;

namespace RustBuild;

// live29: what a live server needs from the map file.
//  • Building blocks with a building skin, container colour or wallpaper are written as the block ENTITY prefab (marker
//    category, skipped on load like the generated skin copies) instead of the static skin model: the static copies are not
//    entities, so the plugin had nothing to put the skin / wallpaper on. The server spawns them as Twigs; RustBuildHelper sets
//    the grade from the record's "grade" attribute, then the skin and wallpaper, and keeps them from collapsing / decaying.
//    Blocks without a record stay static models (look the same on every server, plugin or not).
//  • Entity records (sign images, skins, lock codes) of entities placed this session (Id 0: IO window, Add Locks…) were
//    dropped on their first save: the record looked the prefab up by id 0.
//  • A map with the other editor's protected data block makes the server extension read only that block: the plugin builder
//    then keeps the IO / APC / spawner features, which the extension leaves alone on such maps.
public partial class Main
{
    bool LiveServerBlocksIsEntityBlock(Inst ins) => BsBlock(ins) && BsOf(ins) is { Empty: false };

    bool LiveServerBlocksEntityBlock(Inst ins, PrefabData pd, List<PrefabData> newPrefabs)
    {
        if (!LiveServerBlocksIsEntityBlock(ins)) return false;
        newPrefabs.Add(new PrefabData { category = BlockGenCat, id = pd.id, position = pd.position, rotation = pd.rotation, scale = pd.scale });
        return true;
    }

    uint LiveServerBlocksExtId(Inst ins)
    {
        if (ins.Id != 0) return ins.Id;
        string p = InstPath(ins);
        if (p == null) return 0;
        return p != null && pathToId.TryGetValue(p, out var id) ? id : (pool.TryGetId(p) ?? 0u);
    }

    // the saved map will carry the other editor's protected data block. ext32: saving writes all the map's extension data into
    // that block (ExtensionData.cs), so the server extension runs it there too: such maps need nothing extra from the plugin.
    bool PbRe2Map29() => false;
}
