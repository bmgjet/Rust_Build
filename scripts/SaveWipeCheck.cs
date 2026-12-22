using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.Save;

namespace RustBuild;

// Library-level check of one wipe (no Godot: DebugWipe and a headless harness use it). On a fresh load of savPath:
// preview leaves the file untouched and matches Apply; the result reloads byte-consistently; removed entities are gone
// and nothing left points at them; every other entity is either byte-identical or changed only in fields the options
// allow (SaveScan.Diff); undo restores the original bytes exactly, redo the wiped ones.
public static class WipeCheck
{
    static readonly string[] EditFields =
    {
        "buildingBlock.grade", "baseEntity.skinid", "baseCombat.health", "decayEntity.", "buildingPrivilege.users", "autoturret.users", "codeLock.", "keyLock.code",
        "baseEntity.flags", "basePlayer.metabolism", "basePlayer.health", "basePlayer.currentTeam", "basePlayer.clanId", "basePlayer.playerFlags", "basePlayer.mounted",
        "baseEntity.pos", "parent.", "relationshipManager.teamList", "baseOven.cookingItems",
    };

    static bool Allowed(string line)
    {
        string p = line.Length > 2 ? line[2..] : line; int eq = p.IndexOf(" = ", StringComparison.Ordinal); if (eq > 0) p = p[..eq];
        if (p.Contains("contents") || p.Contains("Container") || p.Contains("inventory.inv") || p.Contains("privateData.container")) return true;
        return EditFields.Any(p.StartsWith);
    }

    public static string Run(string savPath, Func<uint, string> prefabPath, SaveWipeOptions o, string outFile, SaveWipeContext ctx = null)
    {
        var fails = new List<string>();
        var orig = SavFile.Load(savPath);
        var f = SavFile.Load(savPath); f.PrefabPath = prefabPath;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var prev = SaveWipe.Preview(f, o, ctx);
        long tPrev = sw.ElapsedMilliseconds;
        if (!f.ToBytes().AsSpan().SequenceEqual(orig.Data)) fails.Add("preview changed the file");
        sw.Restart();
        var rep = SaveWipe.Apply(f, o, ctx);
        long tApply = sw.ElapsedMilliseconds;
        string Counts(SaveWipeReport r) => string.Join(";", r.Removed.Select(k => $"{k.Key}={k.Value.roots}/{k.Value.total}")) + "|" + string.Join(";", r.Items.Select(k => $"{k.Key}={k.Value.stacks}/{k.Value.amount}")) + "|" + string.Join(";", r.Changed.Select(k => $"{k.Key}={k.Value}"));
        if (Counts(prev) != Counts(rep)) fails.Add("preview counts differ from apply: " + Counts(prev) + " vs " + Counts(rep));
        var bytes = f.ToBytes();
        if (outFile != null) System.IO.File.WriteAllBytes(outFile, bytes);
        var re = SavFile.Parse(bytes);
        if (!re.ToBytes().AsSpan().SequenceEqual(bytes)) fails.Add("saved result does not re-write identically");
        if (re.Entities.Count != rep.EntitiesAfter) fails.Add($"reloaded {re.Entities.Count} entities, report says {rep.EntitiesAfter}");
        if (re.Entities.Any(e => e.ParseError != null)) fails.Add($"{re.Entities.Count(e => e.ParseError != null)} unreadable entities after the wipe");
        var undo = rep.Undo;
        var del = new HashSet<ulong>(undo.DeletedEntities.Select(e => e.Uid));
        var edited = new HashSet<ulong>(undo.EditedEntities.Select(e => e.Uid));
        int same = 0, changed = 0, badDiff = 0; var badEx = new List<string>();
        foreach (var e in orig.Entities)
        {
            var r = re.ByUid(e.Uid);
            if (del.Contains(e.Uid)) { if (r != null) fails.Add($"removed {e.Uid} still saved"); continue; }
            if (r == null) { fails.Add($"{e.Uid} lost (not in the removed list)"); continue; }
            if (r.OriginalBytes.SequenceEqual(e.OriginalBytes)) { same++; continue; }
            changed++;
            if (!edited.Contains(e.Uid)) fails.Add($"{e.Uid} changed but not in the edit list");
            var bad = SaveScan.Diff(e.Tree, r.Tree).Where(x => !Allowed(x)).ToList();
            if (bad.Count > 0) { badDiff++; if (badEx.Count < 3) badEx.Add($"{e.Uid} {System.IO.Path.GetFileNameWithoutExtension(prefabPath?.Invoke(e.PrefabId) ?? "?")}: {string.Join(" / ", bad.Take(3))}"); }
        }
        if (badDiff > 0) fails.Add($"{badDiff} entities changed in unexpected fields ({string.Join("; ", badEx)})");
        if (orig.Entities.Count - del.Count != re.Entities.Count) fails.Add($"count {re.Entities.Count} != {orig.Entities.Count} - {del.Count}");
        // nothing left points at a removed entity (parents, items' held / sub entities)
        int orphan = 0, dangling = 0;
        foreach (var e in re.Entities)
        {
            if (e.ParentUid != 0 && del.Contains(e.ParentUid)) orphan++;
            foreach (var uid in SaveScan.ItemEntityRefs(e)) if (del.Contains(uid)) dangling++;
        }
        if (orphan > 0) fails.Add($"{orphan} entities parented to removed ones");
        if (dangling > 0) fails.Add($"{dangling} item references to removed entities");
        // header
        if (o.NewWipeId == (re.WipeId == orig.WipeId)) fails.Add($"wipe id {orig.WipeId} -> {re.WipeId}");
        if (re.Version != orig.Version) fails.Add("save version changed");
        if (!o.NewWipeId && !o.ResetSaveDate && !re.HeaderBytes().AsSpan().SequenceEqual(orig.HeaderBytes())) fails.Add("header changed");
        // undo / redo
        undo.Undo();
        bool back = f.ToBytes().AsSpan().SequenceEqual(orig.Data);
        if (!back) fails.Add("undo does not restore the original bytes");
        undo.Redo();
        if (!f.ToBytes().AsSpan().SequenceEqual(bytes)) fails.Add("redo differs from the wipe");
        undo.Undo();
        string res = (fails.Count == 0 ? "ok " : "FAIL " + string.Join("; ", fails) + " | ")
            + $"{o.Preset}: {rep.Summary()}; {same} identical, {changed} changed (all allowed fields: {badDiff == 0}), undo exact {back}, preview {tPrev} ms, apply {tApply} ms"
            + " | removed: " + string.Join(", ", rep.Removed.Select(k => $"{k.Key} {k.Value.roots} ({k.Value.total})"))
            + " | items: " + string.Join(", ", rep.Items.Select(k => $"{k.Key} {k.Value.stacks}/{k.Value.amount}"))
            + " | changed: " + string.Join(", ", rep.Changed.Select(k => $"{k.Key} {k.Value}"))
            + (rep.Warnings.Count > 0 ? " | warnings: " + string.Join("; ", rep.Warnings) : "");
        return res;
    }
}
