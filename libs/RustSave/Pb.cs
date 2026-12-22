using System.Buffers.Binary;
using System.Text;

namespace RustBuild.Save;

public enum Wire : byte { Varint = 0, Fixed64 = 1, Len = 2, Fixed32 = 5 }

// Protocol-buffer wire primitives (the server's SilentOrbit ProtocolParser format).
public static class PbWire
{
    public static ulong ReadVarint(byte[] b, ref int i, int end)
    {
        ulong r = 0; int s = 0;
        while (true)
        {
            if (i >= end) throw new FormatException("varint past end");
            byte c = b[i++];
            if (s < 64) r |= (ulong)(c & 0x7F) << s;
            if (c < 0x80) return r;
            s += 7;
            if (s > 70) throw new FormatException("varint too long");
        }
    }

    public static void WriteVarint(Stream o, ulong v)
    {
        while (v >= 0x80) { o.WriteByte((byte)(v | 0x80)); v >>= 7; }
        o.WriteByte((byte)v);
    }

    public static int VarintSize(ulong v) { int n = 1; while (v >= 0x80) { v >>= 7; n++; } return n; }

    // Length prefix in the width the server used: wider than canonical = its padded form (canonical bytes with the
    // continuation bit set, 0x80 fill, final 0x00 — BufferStream.GetRange(n) reservations); otherwise canonical.
    public static void WriteLength(Stream o, uint len, int width)
    {
        Span<byte> s = stackalloc byte[10];
        int n = 0; uint v = len;
        while (v >= 0x80) { s[n++] = (byte)(v | 0x80); v >>= 7; }
        s[n++] = (byte)v;
        if (width > n && width <= 10) { s[n - 1] |= 0x80; while (n < width - 1) s[n++] = 0x80; s[n++] = 0; }
        o.Write(s[..n]);
    }
}

// One field occurrence. Unchanged fields keep their original bytes (Src slice) and are written back verbatim.
public sealed class PbField
{
    public uint Num; public Wire Wire; public FieldDef Def;
    internal ulong _raw;                      // varint value or fixed32 / fixed64 bits
    internal byte[] Src; internal int SrcOff, SrcLen;   // original encoding (key … end); null = new / edited
    internal byte[] PSrc; internal int POff, PLen;      // length-delimited payload (original or replaced)
    internal int LenWidth;                    // original length-prefix width
    PbMessage _msg;

    public bool IsDirty => Src == null || (_msg != null && _msg.IsDirty);
    public bool IsMessage => Wire == Wire.Len && Def?.Kind == K.Msg;
    public string Name => Def?.Name ?? $"#{Num}";

    // Sub-message (parsed on first access; unknown length-delimited fields can be read as one with asMessage).
    public PbMessage Msg => _msg ??= IsMessage ? PbMessage.Parse(PSrc, POff, PLen, Def.Sub) : null;
    public PbMessage AsMessage(MessageDef def = null) => _msg ??= Wire == Wire.Len ? PbMessage.Parse(PSrc, POff, PLen, def ?? Def?.Sub) : null;
    internal bool MsgParsed => _msg != null;

    public ulong Raw => _raw;
    public float Float => BitConverter.Int32BitsToSingle((int)(uint)_raw);
    public double Double => BitConverter.Int64BitsToDouble((long)_raw);
    public long Long => (long)_raw;
    public int Int => (int)(long)_raw;
    public uint UInt => (uint)_raw;
    public bool Bool => _raw != 0;
    public ReadOnlySpan<byte> Payload => PSrc == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(PSrc, POff, PLen);
    public byte[] Bytes => Payload.ToArray();
    public string String => Encoding.UTF8.GetString(Payload);

    void Touch() { Src = null; }
    public void SetRaw(ulong v) { if (Src != null && _raw == v) return; _raw = v; Touch(); }
    public void SetFloat(float v) { if (Wire == Wire.Fixed32) SetRaw((uint)BitConverter.SingleToInt32Bits(v)); }
    public void SetDouble(double v) => SetRaw((ulong)BitConverter.DoubleToInt64Bits(v));
    public void SetInt(long v) => SetRaw(Def?.Kind == K.ZInt32 ? (ulong)(uint)(((int)v << 1) ^ ((int)v >> 31)) : (ulong)v);
    public void SetBool(bool v) => SetRaw(v ? 1u : 0u);
    public void SetBytes(byte[] b) { _msg = null; PSrc = b ?? Array.Empty<byte>(); POff = 0; PLen = PSrc.Length; Touch(); }
    public void SetString(string s) => SetBytes(Encoding.UTF8.GetBytes(s ?? ""));
    // Replace the sub-message (new / copied tree).
    public void SetMessage(PbMessage m) { _msg = m; PSrc = null; POff = PLen = 0; Touch(); }

    public long Signed => Def?.Kind == K.ZInt32 ? (long)(((uint)_raw >> 1) ^ (uint)-(int)((uint)_raw & 1)) : Def?.Signed == true ? (long)_raw : (long)_raw;

    // Display value of a scalar (message fields return their type name).
    public string Display()
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        switch (Wire)
        {
            case Wire.Fixed32: return Def?.Kind == K.Float || Def == null ? Float.ToString("0.#######", ci) : UInt.ToString(ci);
            case Wire.Fixed64: return Def?.Kind == K.Double || Def == null ? Double.ToString("0.###############", ci) : _raw.ToString(ci);
            case Wire.Varint:
                if (Def == null) return _raw.ToString(ci);
                return Def.Kind switch
                {
                    K.Bool => Bool ? "true" : "false",
                    K.ZInt32 => Signed.ToString(ci),
                    K.U32 => UInt.ToString(ci),
                    _ => Def.Cast == "int" ? Int.ToString(ci) : Def.Cast == "long" ? Long.ToString(ci) : _raw.ToString(ci),
                };
            default:
                if (Def?.Kind == K.String) return String;
                if (Def?.Kind == K.Msg) return Def.Sub?.Short ?? Def.SubName;
                return PLen <= 48 ? Convert.ToHexString(Payload) : $"{PLen} bytes";
        }
    }

    public PbField Clone()
    {
        var c = (PbField)MemberwiseClone();
        if (_msg != null) c._msg = _msg.Clone();
        return c;
    }

    internal void WriteTo(Stream o)
    {
        if (!IsDirty) { o.Write(Src, SrcOff, SrcLen); return; }
        PbWire.WriteVarint(o, ((ulong)Num << 3) | (byte)Wire);
        switch (Wire)
        {
            case Wire.Varint: PbWire.WriteVarint(o, _raw); break;
            case Wire.Fixed32: { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)_raw); o.Write(s); break; }
            case Wire.Fixed64: { Span<byte> s = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(s, _raw); o.Write(s); break; }
            case Wire.Len:
                if (_msg != null && (_msg.IsDirty || PSrc == null))
                {
                    var body = _msg.ToBytes();
                    PbWire.WriteLength(o, (uint)body.Length, LenWidth > 0 ? LenWidth : (IsMessage ? 5 : 1));
                    o.Write(body);
                }
                else
                {
                    PbWire.WriteLength(o, (uint)PLen, LenWidth > 0 ? LenWidth : 1);
                    if (PLen > 0) o.Write(PSrc, POff, PLen);
                }
                break;
        }
    }
}

// A message: its fields in file order. Clean messages are re-emitted from their original bytes.
public sealed class PbMessage
{
    public MessageDef Def;
    public readonly List<PbField> Fields = new();
    internal byte[] Src; internal int Off, Len;
    internal bool Changed;

    public bool IsDirty { get { if (Changed || Src == null) return true; foreach (var f in Fields) if (f.IsDirty) return true; return false; } }
    public string TypeName => Def?.Name ?? "?";

    public static PbMessage Parse(byte[] b, int off, int len, MessageDef def)
    {
        var m = new PbMessage { Def = def, Src = b, Off = off, Len = len };
        int i = off, end = off + len;
        while (i < end)
        {
            int start = i;
            ulong key = PbWire.ReadVarint(b, ref i, end);
            var f = new PbField { Num = (uint)(key >> 3), Wire = (Wire)(key & 7) };
            f.Def = def?.Get(f.Num);
            switch (f.Wire)
            {
                case Wire.Varint: f._raw = PbWire.ReadVarint(b, ref i, end); break;
                case Wire.Fixed32: if (i + 4 > end) throw new FormatException("fixed32 past end"); f._raw = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i)); i += 4; break;
                case Wire.Fixed64: if (i + 8 > end) throw new FormatException("fixed64 past end"); f._raw = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(i)); i += 8; break;
                case Wire.Len:
                    int ls = i;
                    ulong n = PbWire.ReadVarint(b, ref i, end);
                    f.LenWidth = i - ls;
                    if (n > (ulong)(end - i)) throw new FormatException("length past end");
                    f.PSrc = b; f.POff = i; f.PLen = (int)n; i += (int)n;
                    break;
                default: throw new FormatException($"wire type {(int)f.Wire} (field {f.Num})");
            }
            if (f.Def != null && f.Def.Wire != f.Wire) f.Def = null;   // the server skips a field with the wrong wire type
            f.Src = b; f.SrcOff = start; f.SrcLen = i - start;
            m.Fields.Add(f);
        }
        return m;
    }

    // Drop every original byte slice (parses all known sub-messages): the next write re-encodes the whole tree.
    // Verifier use: a re-encoded unmodified entity must equal the server's bytes.
    public void ForceReencode(int depth = 0)
    {
        Changed = true;
        foreach (var f in Fields)
        {
            if (f.IsMessage && depth < 40) { PbMessage s = null; try { s = f.Msg; } catch { } s?.ForceReencode(depth + 1); }
            f.Src = null;
        }
    }

    public static PbMessage New(MessageDef def) => new() { Def = def, Changed = true };

    public byte[] ToBytes()
    {
        if (!IsDirty) return Src.AsSpan(Off, Len).ToArray();
        using var ms = new MemoryStream();
        WriteTo(ms);
        return ms.ToArray();
    }

    public void WriteTo(Stream o)
    {
        if (!IsDirty) { o.Write(Src, Off, Len); return; }
        foreach (var f in Fields) f.WriteTo(o);
    }

    public PbMessage Clone()
    {
        var c = new PbMessage { Def = Def, Src = Src, Off = Off, Len = Len, Changed = Changed };
        foreach (var f in Fields) c.Fields.Add(f.Clone());
        return c;
    }

    // ---- access by field name / number
    public PbField Get(uint num) { foreach (var f in Fields) if (f.Num == num) return f; return null; }
    public PbField Get(string name) { var d = Def?[name]; return d == null ? null : Get(d.Num); }
    public IEnumerable<PbField> All(string name) { var d = Def?[name]; return d == null ? Enumerable.Empty<PbField>() : Fields.Where(f => f.Num == d.Num); }
    public PbMessage Sub(string name) => Get(name)?.Msg;

    // Field by name, created (with its default value) when missing; ascending field order is kept (the server checks it).
    public PbField Ensure(string name)
    {
        var d = Def?[name] ?? throw new ArgumentException($"{TypeName} has no field '{name}'");
        var f = Get(d.Num);
        if (f != null && !d.Repeated) return f;
        return Insert(d);
    }

    public PbField Insert(FieldDef d)
    {
        var f = new PbField { Num = d.Num, Wire = d.Wire, Def = d };
        if (d.Kind == K.Msg) f.SetMessage(New(d.Sub));
        else if (d.Wire == Wire.Len) f.SetBytes(Array.Empty<byte>());
        int at = Fields.Count;
        for (int i = 0; i < Fields.Count; i++) if (Fields[i].Num > d.Num) { at = i; break; }
        Fields.Insert(at, f);
        Changed = true;
        return f;
    }

    public PbMessage EnsureSub(string name) => Ensure(name).Msg;
    public void Remove(PbField f) { if (Fields.Remove(f)) Changed = true; }
    public void RemoveAll(string name) { var d = Def?[name]; if (d != null && Fields.RemoveAll(f => f.Num == d.Num) > 0) Changed = true; }

    // Typed reads with defaults (proto3-style: a missing field is its default).
    public float GetFloat(string name, float def = 0f) { var f = Get(name); return f != null && f.Wire == Wire.Fixed32 ? f.Float : def; }
    public long GetInt(string name, long def = 0) { var f = Get(name); return f != null && f.Wire == Wire.Varint ? f.Signed : def; }
    public ulong GetU64(string name, ulong def = 0) { var f = Get(name); return f != null && f.Wire == Wire.Varint ? f.Raw : def; }
    public bool GetBool(string name) { var f = Get(name); return f != null && f.Wire == Wire.Varint && f.Raw != 0; }
    public string GetString(string name) { var f = Get(name); return f != null && f.Wire == Wire.Len ? f.String : null; }

    // Writes keep a missing field missing when the new value is the default (like the server's serializer).
    public void SetFloat(string name, float v) { var f = Get(name); if (f == null) { if (v == 0f) return; f = Ensure(name); } f.SetFloat(v); }
    public void SetInt(string name, long v) { var f = Get(name); if (f == null) { if (v == 0) return; f = Ensure(name); } f.SetInt(v); }
    public void SetU64(string name, ulong v) { var f = Get(name); if (f == null) { if (v == 0) return; f = Ensure(name); } f.SetRaw(v); }
    public void SetBool(string name, bool v) { var f = Get(name); if (f == null) { if (!v) return; f = Ensure(name); } f.SetBool(v); }
    public void SetString(string name, string v) { var f = Get(name); if (f == null) { if (v == null) return; f = Ensure(name); } if (v == null) Remove(f); else f.SetString(v); }
}
