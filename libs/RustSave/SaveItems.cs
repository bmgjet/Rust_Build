namespace RustBuild.Save;

// ProtoBuf.Item inside a ProtoBuf.ItemContainer (Item.Load: a missing conditionData = the definition's full condition).
public sealed class SaveItem
{
    public readonly PbMessage Msg; public readonly PbMessage Container;
    public SaveItem(PbMessage msg, PbMessage container) { Msg = msg; Container = container; }
    public ulong Uid => Msg.GetU64("UID");
    public int ItemId { get => (int)Msg.GetInt("itemid"); set => Msg.SetInt("itemid", value); }
    public int Amount { get => (int)Msg.GetInt("amount"); set => Msg.SetInt("amount", value); }
    public int Slot { get => (int)Msg.GetInt("slot"); set => Msg.SetInt("slot", value); }
    public ulong Skin { get => Msg.GetU64("skinid"); set => Msg.SetU64("skinid", value); }
    public string Name { get => Msg.GetString("name"); set => Msg.SetString("name", string.IsNullOrEmpty(value) ? null : value); }
    public bool HasCondition => Msg.Sub("conditionData") != null;
    public float Condition => Msg.Sub("conditionData")?.GetFloat("condition") ?? float.NaN;
    public float MaxCondition => Msg.Sub("conditionData")?.GetFloat("maxCondition") ?? float.NaN;
    public bool IsBlueprint => Msg.Sub("instanceData")?.GetInt("blueprintTarget") is long b && b != 0;
    public int BlueprintTarget => (int)(Msg.Sub("instanceData")?.GetInt("blueprintTarget") ?? 0);
    public PbMessage Contents => Msg.Sub("contents");

    public void SetCondition(float cond, float max)
    {
        var c = Msg.EnsureSub("conditionData");
        c.SetFloat("condition", cond);
        if (max > 0f) c.SetFloat("maxCondition", max);
    }
}

public static class SaveItems
{
    public static int Slots(PbMessage container) => (int)container.GetInt("slots");

    public static List<SaveItem> Items(PbMessage container)
    {
        var l = new List<SaveItem>();
        if (container == null) return l;
        foreach (var f in container.All("contents")) if (f.Msg != null) l.Add(new SaveItem(f.Msg, container));
        return l;
    }

    // Every item inside the container, nested contents (weapon attachments, backpacks) included.
    public static IEnumerable<SaveItem> AllItems(PbMessage container, int depth = 0)
    {
        if (container == null || depth > 8) yield break;
        foreach (var it in Items(container))
        {
            yield return it;
            foreach (var sub in AllItems(it.Contents, depth + 1)) yield return sub;
        }
    }

    public static int FreeSlot(PbMessage container)
    {
        var used = new HashSet<int>(Items(container).Select(i => i.Slot));
        int n = Math.Max(Slots(container), 1);
        for (int s = 0; s < n; s++) if (!used.Contains(s)) return s;
        return -1;
    }

    // New item in the first free slot (fresh item uid). Returns null when the container is full.
    public static SaveItem Add(SavFile file, PbMessage container, int itemId, int amount, ulong skin = 0, int slot = -1)
    {
        if (slot < 0) slot = FreeSlot(container);
        if (slot < 0) return null;
        var f = container.Insert(container.Def["contents"]);
        var m = f.Msg;
        m.SetU64("UID", file.NewUid());
        m.SetInt("itemid", itemId);
        m.SetInt("slot", slot);
        m.SetInt("amount", Math.Max(1, amount));
        if (skin != 0) m.SetU64("skinid", skin);
        return new SaveItem(m, container);
    }

    public static bool Remove(SaveItem it)
    {
        var f = it.Container.Fields.FirstOrDefault(x => x.MsgParsed && ReferenceEquals(x.Msg, it.Msg));
        if (f == null) return false;
        it.Container.Remove(f);
        return true;
    }

    public static void Clear(PbMessage container) => container.RemoveAll("contents");
}
