using System;
using System.Collections.Generic;
using System.Linq;

namespace RustBuild;

// Card reader levels.
// The IO data stores the editors' 0-based choice: 0 green, 1 blue, 2 red; the server sets Rust's CardReader.accessLevel to
// that + 1. That is what the other editor writes (Theme Park Island: card readers at 0, 1 and 2, never 3), what the plugin
// applies and what the server extension expects (its SerializedIOEntity.accessLevel and CardReader.Level are 0-based; its
// CardReader.AccessLevel is Rust's own 1..3 and wins when above 0). Rust Build before 0.19 stored Rust's own 1..3, so every
// card reader it saved asked for the next colour on a server (green → blue, blue → red, red → invalid 4, clamped to red).
//   Files written since carry rbAccess="0" on <SerializedIOData>. A file without it is read as Rust Build's old 1-based
//   levels when a card reader has 3, or, with no card reader at 0, when the map has Rust Build data or every other IO
//   record has 1 (Rust Build wrote 1 there, the other editor 0). Custom prefab files have no marker: only the record rules.
//   The same rule is in the plugin (XiOneBased).
public partial class Main
{
    public const string IoAccessMarker = "rbAccess";

    // records: (is a card reader, stored level). marked: the file says 0-based. rbData: the map has Rust Build data.
    public static bool IoLevelsOneBased(IEnumerable<(bool card, int lvl)> records, bool marked, bool rbData)
    {
        if (marked) return false;
        var l = records.ToList();
        var cards = l.Where(x => x.card).Select(x => x.lvl).ToList();
        if (cards.Count == 0) return false;
        if (cards.Any(v => v <= 0)) return false;
        if (cards.Any(v => v >= 3)) return true;
        if (rbData) return true;
        var others = l.Where(x => !x.card).Select(x => x.lvl).ToList();
        return others.Count > 0 && others.All(v => v == 1);
    }

    public static bool IoIsCardReader(string path) => path != null && path.Contains("cardreader", StringComparison.OrdinalIgnoreCase);

    // Stored level → Rust's level and back; names for messages.
    public static int IoCardGameLevel(int stored) => Math.Clamp(stored + 1, 1, 3);
    public static string IoCardColour(int stored) => Math.Clamp(stored, 0, 2) switch { 0 => "green", 1 => "blue", _ => "red" };

    // Old 1-based records → 0-based, in place. Returns how many card readers were changed.
    static int IoLevelsConvert(IEnumerable<IOEntityRec> recs)
    {
        int n = 0;
        foreach (var r in recs)
        {
            if (IoIsCardReader(r.fullPath)) { r.accessLevel = Math.Clamp(r.accessLevel - 1, 0, 2); n++; }
            else r.accessLevel = 0;
        }
        return n;
    }
}
