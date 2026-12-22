using Godot;
using System.Linq;
using RustBuild.Save;

namespace RustBuild;

// Where player models are used (Outfit.cs builds them): Demo Player players (worn items from their BasePlayer snapshots,
// rebuilt when they change; held item = the active belt item's held entity), save editor players / sleepers (their wear
// container), co-op avatars + play mode third person (the spec from Preferences ▸ Co-op, OutfitUi.cs).
public partial class Main
{
    const ulong OfFirstSteamId = 76561197960265728UL;

    // ---------------------------------------------------------------- Demo Player
    // worn items at t (before the first inventory snapshot: the first one seen; null: the demo never carried any)
    static string DemWear(DemPlayer p, int t) => p.Wear.Count == 0 ? null : p.Wear.At(t, p.Wear.V[0]);

    void DemSetAvatar(DemAv av, DemPlayer p, int t)
    {
        if (av.A?.Root != null && IsInstanceValid(av.A.Root)) av.A.Root.QueueFree();
        av.Att = null; av.Held = null; av.HeldPath = "";
        av.Wear = DemWear(p, t);
        AnimAvatar a = null;
        if (av.Wear != null || !p.Npc) a = BuildOutfitAvatar(OfForSteam(p.SteamId, av.Wear));
        a ??= BuildAnimAvatar(p.Npc ? CoopSuits[1].path : CoopSuits[0].path);   // NPCs without clothes data stay scientists
        av.A = a;
        a.Root.Name = $"Player_{p.Ix}";
        _dem.AvRoot.AddChild(a.Root);
        a.Root.TopLevel = true;
    }

    // BasePlayer.heldEntity is the active item's uid: its belt item names the held entity (or at least the item)
    string DemHeldPath(DemPlayer p, ulong held)
    {
        if (held == 0 || _dem == null) return "";
        var d = _dem.D;
        if (p.Items.TryGetValue(held, out var it))
        {
            if (it.ent != 0 && d.ByUid.TryGetValue(it.ent, out var he) && he.Path.Length > 0) return he.Path;
            return OfHeldPrefab(it.item) ?? "";
        }
        return d.ByUid.TryGetValue(held, out var e) ? e.Path : "";
    }

    // ---------------------------------------------------------------- save editor
    Node3D SavPlayerModel(SaveEntity e)
    {
        var wc = e.Containers().FirstOrDefault(c => c.label == "Wear").container;
        var items = SaveItems.Items(wc).OrderBy(i => i.Slot).ToList();
        string wear = string.Join(",", items.Select(i => $"{i.ItemId}.{i.Skin}"));
        AnimAvatar a = null;
        if (items.Count > 0 || e.UserId >= OfFirstSteamId) a = BuildOutfitAvatar(OfForSteam(e.UserId, wear));
        if (a == null && e.UserId < OfFirstSteamId) a = BuildAnimAvatar(CoopSuits[12].path);   // unclothed NPC: scientist
        if (a == null) return CoopBuildSuit("");
        OfPoseIdle(a);
        a.Root.SetMeta("outfit", a.Suit);
        return a.Root;
    }
}
