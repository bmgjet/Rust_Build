using System;
using System.Collections.Generic;

namespace RustBuild;

// Network groups of parented entities (boats, ships, bases on vehicles). The server moves a child into its parent's
// group without telling the client (BaseNetworkable.OnNetworkGroupChange → child.net.SwitchGroup, no GroupChange
// message): the client switches the children itself when the parent's GroupChange arrives. Without that, a boat's blocks
// kept the group of the grid cell where they were first sent, and when the recorded player sailed out of that cell the
// GroupLeave / GroupDestroy for it closed them — the boat (and anything else carried) vanished further from the start.
// Children that never inherit (players, corpses, dropped items, drones, fireballs, debris, cargo ship containers) get
// their own GroupChange from the server.
public sealed partial class DemoFile
{
    public static bool NoGroupInherit;   // verifier: the old behaviour (comparison)
    public int GroupChanges, GroupInherited, GroupClosed, GroupClosedParentKept;
    readonly Dictionary<ulong, HashSet<DemEnt>> _kids = new();

    void DemKid(DemEnt e, ulong par)
    {
        if (par == 0 || par == e.Uid) return;
        if (!_kids.TryGetValue(par, out var set)) _kids[par] = set = new HashSet<DemEnt>();
        set.Add(e);
    }

    void OnGroupChange(ulong uid, uint group)
    {
        var e = Ent(uid, false);
        if (e == null) return;
        GroupChanges++;
        e.Group = group;
        if (!NoGroupInherit) InheritGroup(e, group, 0);
    }

    void InheritGroup(DemEnt e, uint group, int depth)
    {
        if (depth > 8 || !_kids.TryGetValue(e.Uid, out var set)) return;
        foreach (var c in set)
        {
            if (c.Xf.Count == 0 || c.Xf.Par[^1] != e.Uid || !InheritsGroup(c)) continue;
            if (c.Group != group) { c.Group = group; GroupInherited++; }
            InheritGroup(c, group, depth + 1);
        }
    }

    // BaseEntity.ShouldInheritNetworkGroup is false for these (BasePlayer, BaseCorpse, DroppedItem(Container), Drone,
    // FireBall, HelicopterDebris, CargoShipContainer)
    static bool InheritsGroup(DemEnt c)
    {
        if (c.Player != null || c.CorpseOf != 0) return false;
        string p = c.Path;
        if (string.IsNullOrEmpty(p)) return true;
        foreach (var k in NoInheritKeys) if (p.Contains(k, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
    static readonly string[] NoInheritKeys = { "corpse", "item_drop", "generic_world", "droppeditem", "drone", "fireball", "servergibs", "debris", "cargoshipcontainer", "cargo_container", "shipping_container" };
}
