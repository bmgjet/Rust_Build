using Godot;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Map data fixes (batch 4 mapdata):
// - Loading no longer stops at 20000 prefabs (MaxInstances): edited maps run far past that (ThemePark Island 38450 —
//   the last 18400 cliffs, cubes and rides were never placed; saves kept them, the view did not show them).
// - Custom monuments: a placed custom prefab is saved as world.prefabs entries whose category is
//   ":<dir>\<name>:<uid>:" (loot/vending members append their contents), its building blocks go to the buildingblocks
//   XML with that category, plus an XML blob named after the category (CustomMonumentData: name, position, rotation,
//   scale, uid, checksum — CustomPrefab.Serialize). Members load as ordinary prefabs and keep their category; a monument
//   blob whose members were all deleted is dropped on save (a custom prefab with no children is skipped).
// - The buildingblocks XML is written exactly like Mono's XmlSerializer writes it, on every save (BuildingBlocks.cs).
public partial class Main
{
    static bool IsCustomMonumentBlob(MapData m) => m?.name != null && (m.name.StartsWith("CustomMonument_", System.StringComparison.Ordinal) || m.name.StartsWith(":", System.StringComparison.Ordinal));

    // Hook (SaveTo, after blob renames, before WriteBlocksBlob): password blob + custom monument blobs.
    List<MapData> WriteMapExtraBlobs(List<MapData> maps, int count, List<PrefabData> newPrefabs)
    {
        maps = WriteMapPasswordBlob(maps, count);
        if (!maps.Any(IsCustomMonumentBlob)) return maps;
        var cats = new HashSet<string>(newPrefabs.Select(p => p.category ?? ""));
        foreach (var e in _saveBlocks.Concat(_blockUnresolved)) cats.Add(e.Element("prefabData")?.Element("category")?.Value ?? "");
        bool Used(string name) => cats.Contains(name) || cats.Any(c => c.StartsWith(name, System.StringComparison.Ordinal));
        var outMaps = new List<MapData>(maps.Count);
        int dropped = 0;
        foreach (var m in maps)
        {
            if (IsCustomMonumentBlob(m) && !Used(m.name)) { dropped++; continue; }
            outMaps.Add(m);
        }
        if (dropped > 0) GD.Print($"[custommonument] dropped {dropped} custom monument blob(s) with no members left");
        return outMaps;
    }


    // ---------------------------------------------------------------- verifier
    // The standard reader for the blob (XmlSerializer.Deserialize of SerializedBlockList); mirror types.
    [System.Xml.Serialization.XmlRoot("SerializedBlockList")]
    public class XSerializedBlockList { [System.Xml.Serialization.XmlArray("list"), System.Xml.Serialization.XmlArrayItem("BlockData")] public List<XBlockData> list = new(); }
    public class XBlockData { public XPrefabData prefabData; public int grade; }
    public class XPrefabData { public string category; public uint id; public XVec position, rotation, scale; }
    public class XVec { public float x, y, z; }

    const string StandardEmptyBlocksXml = "<?xml version=\"1.0\"?>\r\n<SerializedBlockList xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n  <list />\r\n</SerializedBlockList>";   // 179 bytes, as found in edited maps (ThemePark, NZMAP 3.0)
    static string MapDataTmp(string tag) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rustbuild_mapdata_{tag}.map");
    const string TestMonument = ":\\rbtest\\house:77:", TestMonumentGone = ":\\rbtest\\gone:78:";


}
