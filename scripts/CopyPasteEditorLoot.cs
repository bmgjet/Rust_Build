using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// CopyPaste Editor (v0.14): loot for the boxes of a raidable base and the guns / ammo of its turrets and traps, by difficulty.
// The loot tiers follow Raidable Bases II's starter loot catalogue (common / uncommon / rare, weighted, amounts that grow
// with the raid's difficulty; building resources go to the tool cupboard), widened for the higher tiers.
public partial class Main
{
    // shortname, tier (0 common, 1 uncommon, 2 rare), min, max, weight, stack size (0 = no stacking)
    static readonly (string sn, int tier, int min, int max, int w, int stack)[] CbeLoot =
    {
        ("scrap", 0, 15, 45, 14, 1000), ("cloth", 0, 80, 220, 10, 1000), ("lowgradefuel", 0, 35, 100, 8, 500), ("gunpowder", 0, 90, 240, 10, 1000),
        ("ammo.pistol", 0, 24, 64, 8, 128), ("syringe.medical", 0, 2, 5, 7, 2), ("bandage", 0, 2, 5, 5, 3), ("metal.fragments", 0, 180, 500, 8, 1000),
        ("charcoal", 0, 200, 600, 5, 1000), ("sulfur", 0, 150, 500, 6, 1000), ("leather", 0, 30, 90, 4, 1000), ("rope", 0, 1, 4, 4, 50), ("tarp", 0, 1, 3, 4, 20),
        ("ammo.rifle", 1, 32, 96, 10, 128), ("ammo.shotgun", 1, 12, 36, 6, 64), ("gears", 1, 2, 5, 8, 20), ("metalpipe", 1, 2, 5, 8, 20), ("roadsigns", 1, 2, 5, 7, 20),
        ("techparts", 1, 1, 3, 6, 50), ("semibody", 1, 1, 2, 5, 10), ("metal.refined", 1, 8, 20, 7, 100), ("sewingkit", 1, 2, 5, 5, 20), ("metalspring", 1, 1, 3, 6, 20),
        ("largemedkit", 1, 1, 2, 4, 1), ("rifle.semiauto", 1, 1, 1, 3, 1), ("pistol.python", 1, 1, 1, 3, 1), ("smg.thompson", 1, 1, 1, 3, 1), ("coffeecan.helmet", 1, 1, 1, 3, 1),
        ("roadsign.jacket", 1, 1, 1, 3, 1), ("grenade.f1", 1, 1, 3, 3, 10),
        ("explosives", 2, 1, 3, 8, 100), ("riflebody", 2, 1, 1, 7, 10), ("smgbody", 2, 1, 1, 7, 10), ("targeting.computer", 2, 1, 1, 5, 5), ("cctv.camera", 2, 1, 2, 5, 64),
        ("supply.signal", 2, 1, 1, 2, 1), ("explosive.timed", 2, 1, 2, 3, 10), ("ammo.rifle.explosive", 2, 16, 48, 3, 128), ("rifle.ak", 2, 1, 1, 3, 1), ("rifle.lr300", 2, 1, 1, 2, 1),
        ("smg.mp5", 2, 1, 1, 3, 1), ("metal.facemask", 2, 1, 1, 3, 1), ("metal.plate.torso", 2, 1, 1, 3, 1), ("rocket.launcher", 2, 1, 1, 1, 1), ("ammo.rocket.basic", 2, 1, 3, 2, 3),
        ("lmg.m249", 2, 1, 1, 1, 1), ("weapon.mod.holosight", 2, 1, 1, 2, 1), ("weapon.mod.small.scope", 2, 1, 1, 1, 1), ("explosive.satchel", 2, 2, 4, 3, 10),
    };
    // per difficulty: common / uncommon / rare weights, stacks per large box (min, max), amount multiplier, rare items allowed from index
    static readonly (int c, int u, int r, int smin, int smax, float mult)[] CbeLootTier =
    {
        (75, 22, 3, 4, 6, 1f), (60, 32, 8, 6, 9, 1.5f), (45, 38, 17, 8, 12, 2f), (35, 40, 25, 10, 16, 3f), (25, 40, 35, 14, 24, 4f),
    };
    static readonly string[] CbeTcRes = { "wood", "stones", "metal.fragments", "metal.refined" };
    static readonly int[] CbeTcBase = { 1500, 1500, 600, 40 };

    // name, gun, ammo, magazine
    internal static readonly (string name, string gun, string ammo, int mag)[] CbeTurretGuns =
    {
        ("AK-47 (rifle ammo)", "rifle.ak", "ammo.rifle", 30), ("LR-300 (rifle ammo)", "rifle.lr300", "ammo.rifle", 30), ("M249 (rifle ammo)", "lmg.m249", "ammo.rifle", 100),
        ("Semi-auto rifle", "rifle.semiauto", "ammo.rifle", 16), ("MP5 (pistol ammo)", "smg.mp5", "ammo.pistol", 30), ("Thompson (pistol ammo)", "smg.thompson", "ammo.pistol", 20),
        ("Python (pistol ammo)", "pistol.python", "ammo.pistol", 6), ("Pump shotgun", "shotgun.pump", "ammo.shotgun", 6),
    };
    static readonly int[] CbeTurretAmmo = { 128, 256, 384, 512, 768 };

    string CbeFillLoot(int diff, Random rng)
    {
        var boxes = instances.Where(i => InstAlive(i) && (CbeIsLootBox(InstPath(i) ?? "") && !(InstPath(i) ?? "").Contains("vendingmachine") || (InstPath(i) ?? "").Contains("cupboard.tool"))).ToList();
        return boxes.Count == 0 ? "No boxes or tool cupboard in the base." : CbeFillLootOn(boxes, diff, rng);
    }

    string CbeFillLootOn(IEnumerable<Inst> targets, int diff, Random rng)
    {
        if (ItemCatalog().Count == 0) return "No item list: the Rust client folder is needed.";
        int stacks = 0;
        int n = CbeEdit(targets, (ins, o) =>
        {
            var l = CbeRollLoot(InstPath(ins) ?? "", diff, rng);
            stacks += l.Count;
            CbeSetItems(o, l);
            return true;
        }, $"loot ({CbeDiffNames[Math.Clamp(diff, 0, 4)]})");
        return n == 0 ? "Nothing changed." : $"{n} container(s) filled with {stacks} stacks of {CbeDiffNames[Math.Clamp(diff, 0, 4)]} loot.";
    }

    List<CbeItem> CbeRollLoot(string path, int diff, Random rng)
    {
        diff = Math.Clamp(diff, 0, 4);
        var t = CbeLootTier[diff];
        var l = new List<CbeItem>();
        if (path.Contains("cupboard.tool"))
        {
            for (int k = 0; k < CbeTcRes.Length; k++)
            {
                var d = CbeDef(CbeTcRes[k]); if (d == null) continue;
                int amt = (int)(CbeTcBase[k] * t.mult * (0.75 + rng.NextDouble() * 0.5));
                CbeAddStacks(l, d.Id, amt, CbeTcRes[k] == "metal.refined" ? 100 : 1000, 24);
            }
            return l;
        }
        int slots = path.Contains("box.wooden.large") || path.Contains("coffin") || path.Contains("fridge") ? 48 : path.Contains("locker") ? 36 : 18;
        float scale = slots >= 48 ? 1f : slots >= 36 ? 0.8f : 0.5f;
        int want = Math.Max(2, (int)Math.Round(rng.Next(t.smin, t.smax + 1) * scale));
        var used = new HashSet<string>();
        for (int tries = 0; l.Count < want && tries < want * 8; tries++)
        {
            int roll = rng.Next(t.c + t.u + t.r);
            int tier = roll < t.c ? 0 : roll < t.c + t.u ? 1 : 2;
            var pool = CbeLoot.Where(x => x.tier == tier && !used.Contains(x.sn) && (x.sn != "lmg.m249" || diff >= 3) && (x.sn != "rocket.launcher" || diff >= 2)).ToList();
            if (pool.Count == 0) continue;
            int tw = pool.Sum(x => x.w), pick = rng.Next(tw);
            var e = pool[0];
            foreach (var x in pool) { if (pick < x.w) { e = x; break; } pick -= x.w; }
            var d = CbeDef(e.sn); if (d == null) { used.Add(e.sn); continue; }
            used.Add(e.sn);
            float m = e.stack <= 1 ? 1f : e.max <= 5 ? 1f + (t.mult - 1f) * 0.5f : t.mult;
            int amt = Math.Max(1, (int)Math.Round(rng.Next(e.min, e.max + 1) * m));
            CbeAddStacks(l, d.Id, amt, e.stack <= 0 ? amt : e.stack, slots);
        }
        return l;
    }

    static void CbeAddStacks(List<CbeItem> l, int id, int amount, int stack, int slots)
    {
        stack = Math.Max(1, stack);
        while (amount > 0 && l.Count < slots)
        {
            int a = Math.Min(stack, amount);
            l.Add(new CbeItem { Id = id, Amount = a, Pos = CbeFreeSlot(l) });
            amount -= a;
        }
    }

    string CbeClearLoot()
    {
        int n = CbeEdit(instances.Where(i => InstAlive(i) && (CbeIsLootBox(InstPath(i) ?? "") || (InstPath(i) ?? "").Contains("cupboard.tool"))), (ins, o) => { if (o["items"] is JsonArray { Count: 0 }) return false; o["items"] = new JsonArray(); return true; }, "clear loot");
        return n == 0 ? "The boxes are already empty." : $"{n} container(s) emptied.";
    }

    string CbeArmAll(int gun, int diff) => CbeArm(instances.Where(i => InstAlive(i)).ToList(), gun, diff);

    // auto turrets: gun in slot 0 with a full magazine + ammo; shotgun traps: handmade shells; flame turrets: low grade fuel;
    // SAM sites: rockets; small generators: low grade fuel
    string CbeArm(IEnumerable<Inst> targets, int gun, int diff)
    {
        if (ItemCatalog().Count == 0) return "No item list: the Rust client folder is needed.";
        var g = CbeTurretGuns[Math.Clamp(gun, 0, CbeTurretGuns.Length - 1)];
        var n = new int[5];
        int changed = CbeEdit(targets, (ins, o) =>
        {
            var l = new List<CbeItem>();
            int kind = CbeArmItems(InstPath(ins) ?? "", gun, diff, l);
            if (kind < 0) return false;
            n[kind]++;
            CbeSetItems(o, l);
            return true;
        }, "arm turrets");
        return changed == 0 ? "No turrets, traps or generators to arm." : $"Armed {n[0]} turret(s) ({g.name}), {n[1]} shotgun trap(s) with shells, {n[2]} flame turret(s) with fuel, {n[3]} SAM site(s), {n[4]} generator(s) with fuel.";
    }

    // what an armable entity holds; returns its kind (0 turret, 1 shotgun trap, 2 flame turret, 3 SAM, 4 generator) or −1
    int CbeArmItems(string p, int gun, int diff, List<CbeItem> l)
    {
        diff = Math.Clamp(diff, 0, 4);
        var g = CbeTurretGuns[Math.Clamp(gun, 0, CbeTurretGuns.Length - 1)];
        if (p.Contains("autoturret"))
        {
            var gd = CbeDef(g.gun); var ad = CbeDef(g.ammo);
            if (gd == null || ad == null) return -1;
            l.Add(new CbeItem { Id = gd.Id, Amount = 1, Pos = 0, Mag = (ad.Id, g.mag) });
            CbeAddStacks(l, ad.Id, CbeTurretAmmo[diff], g.ammo == "ammo.shotgun" ? 64 : 128, 12);
            return 0;
        }
        string sn = p.Contains("guntrap") ? "ammo.handmade.shell" : p.Contains("flameturret") ? "lowgradefuel" : p.Contains("sam_site") ? "ammo.rocket.sam" : p.Contains("generator.small") ? "lowgradefuel" : null;
        if (sn == null || CbeDef(sn) is not { } d) return -1;
        if (p.Contains("guntrap")) { CbeAddStacks(l, d.Id, 32 + diff * 24, 64, 6); return 1; }
        if (p.Contains("flameturret")) { CbeAddStacks(l, d.Id, 200 + diff * 200, 500, 6); return 2; }
        if (p.Contains("sam_site")) { CbeAddStacks(l, d.Id, 12 + diff * 12, 12, 6); return 3; }
        CbeAddStacks(l, d.Id, 250 + diff * 250, 500, 1); return 4;   // small generator: one fuel slot
    }
}
