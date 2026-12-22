namespace RustBuild.Save;

// Field kinds as the server's ProtocolParser reads them (U64 also carries int / long / enum / id casts, see FieldDef.Cast).
public enum K : byte { U64, U32, Bool, Float, Double, String, Bytes, ZInt32, Msg }

public sealed class FieldDef
{
    public uint Num; public string Name; public K Kind; public bool Repeated; public string SubName; public string Cast;
    public MessageDef Sub;
    public Wire Wire => Kind switch { K.Float => Wire.Fixed32, K.Double => Wire.Fixed64, K.String or K.Bytes or K.Msg => Wire.Len, _ => Wire.Varint };
    public bool Signed => Cast is "int" or "long";
    public override string ToString() => $"{Num}:{Name}";
}

public sealed class MessageDef
{
    public string Name; public readonly Dictionary<uint, FieldDef> ByNum = new(); public readonly Dictionary<string, FieldDef> ByName = new();
    public string Short => Name[(Name.LastIndexOf('.') + 1)..];
    public FieldDef this[string name] => ByName.TryGetValue(name, out var f) ? f : null;
    public FieldDef Get(uint num) => ByNum.TryGetValue(num, out var f) ? f : null;
    public override string ToString() => Name;
}

// Every message of ProtoBuf.Entity's tree, generated from the server's Rust.Data.dll (SaveSchema.g.cs, tools/gen_schema.py).
public static partial class SaveSchema
{
    static readonly Dictionary<string, MessageDef> _byName = new();
    static SaveSchema()
    {
        Fill();
        foreach (var m in _byName.Values)
            foreach (var f in m.ByNum.Values)
                if (f.Kind == K.Msg && f.SubName != "") f.Sub = _byName.TryGetValue(f.SubName, out var s) ? s : null;
        Entity = _byName["ProtoBuf.Entity"];
    }
    public static readonly MessageDef Entity;
    public static MessageDef Find(string name) => name != null && (_byName.TryGetValue(name, out var m) || _byName.TryGetValue("ProtoBuf." + name, out m)) ? m : null;
    public static IEnumerable<MessageDef> All => _byName.Values;

    static FieldDef F(uint num, string name, K kind, bool rep, string sub, string cast) => new() { Num = num, Name = name, Kind = kind, Repeated = rep, SubName = sub, Cast = cast };
    static void M(string name, params FieldDef[] fields)
    {
        var m = new MessageDef { Name = name };
        foreach (var f in fields) { m.ByNum[f.Num] = f; m.ByName[f.Name] = f; }
        _byName[name] = m;
    }
}
