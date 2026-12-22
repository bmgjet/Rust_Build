using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    /// <summary>A shader's name and declared properties, read without instantiating the Shader object (its compiled
    /// program blob can be tens of MB; only the leading parsed form is read and nothing is kept in ObjectsDic).</summary>
    public sealed class ShaderInfo
    {
        public string Name = "";
        public HashSet<string> Props = new(StringComparer.OrdinalIgnoreCase);

        public bool Declares(string prop) => Props.Contains(prop);

        static readonly ConcurrentDictionary<(SerializedFile, long), ShaderInfo> cache = new();

        // NamedObject name + the parsed form's leading property table only: the sub-shader tables after it are large and
        // version-specific, a misread there allocates garbage-sized arrays.
        sealed class Head : NamedObject
        {
            public SerializedProperties Props;
            public Head(ObjectReader r) : base(r) { Props = new SerializedProperties(r); }
        }

        // A prefix copy of the object that reports the object's full length (so string reads take their normal path) and
        // throws past the copied bytes instead of returning short reads.
        sealed class PrefixStream : Stream
        {
            readonly byte[] buf; readonly long origin, full; long pos;
            public PrefixStream(byte[] b, long origin, long fullLen) { buf = b; this.origin = origin; full = fullLen; pos = origin; }
            public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
            public override long Length => origin + full;
            public override long Position { get => pos; set => pos = value; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count == 0) return 0;
                long rel = pos - origin;
                if (rel < 0 || rel + count > buf.Length) throw new EndOfStreamException("prefix");
                Buffer.BlockCopy(buf, (int)rel, buffer, offset, count); pos += count; return count;
            }
            public override int Read(Span<byte> buffer)
            {
                if (buffer.Length == 0) return 0;
                long rel = pos - origin;
                if (rel < 0 || rel + buffer.Length > buf.Length) throw new EndOfStreamException("prefix");
                new ReadOnlySpan<byte>(buf, (int)rel, buffer.Length).CopyTo(buffer); pos += buffer.Length; return buffer.Length;
            }
            public override int ReadByte() { long rel = pos - origin; if (rel < 0 || rel >= buf.Length) throw new EndOfStreamException("prefix"); pos++; return buf[rel]; }
            public override long Seek(long offset, SeekOrigin o) => pos = o == SeekOrigin.Begin ? offset : o == SeekOrigin.Current ? pos + offset : Length + offset;
            public override void Flush() { }
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }

        /// <summary>Null when the shader can't be resolved (missing bundle, Unity built-in, pre-5.5 format).</summary>
        public static ShaderInfo Get(PPtr<Shader> p)
        {
            if (p == null || p.m_PathID == 0 || !p.TryGetFile(out var sf) || sf == null) return null;
            var key = (sf, p.m_PathID);
            if (cache.TryGetValue(key, out var hit)) return hit;
            ShaderInfo si = null;
            try { si = Read(sf, p.m_PathID); } catch (Exception) { si = null; }
            cache[key] = si;
            return si;
        }

        public static int CacheCount => cache.Count;

        static ShaderInfo Read(SerializedFile sf, long pathID)
        {
            SerializedProperties form = null; string name = null;
            ObjectInfo info;
            lock (sf.Sync)
            {
                if (sf.ObjectsDic.TryGetValue(pathID, out var o) && o is Shader loaded && loaded.m_ParsedForm != null) { form = loaded.m_ParsedForm.m_PropInfo; name = loaded.m_ParsedForm.m_Name; }
                if (sf.m_ObjectsDic == null) sf.BuildObjectInfoIndex();
                if (!sf.m_ObjectsDic.TryGetValue(pathID, out info)) return null;
            }
            if (form == null)
            {
                if (info.classID != (int)ClassIDType.Shader) return null;
                var v = sf.version;
                if (!(v[0] == 5 && v[1] >= 5 || v[0] > 5)) return null;
                // the parsed form comes first; grow the copied prefix until it parses
                for (long len = Math.Min(info.byteSize, 64 * 1024); ; len = Math.Min(info.byteSize, len * 4))
                {
                    var buf = new byte[len];
                    if (sf.reader.BaseStream is MappedWindowStream mw) { if (mw.ReadAt(info.byteStart, buf, 0, buf.Length) < buf.Length) return null; }
                    else lock (sf.Sync)
                        {
                            var bs = sf.reader.BaseStream; long keep = bs.Position;
                            bs.Position = info.byteStart;
                            int got = 0;
                            while (got < buf.Length) { int r = bs.Read(buf, got, buf.Length - got); if (r <= 0) break; got += r; }
                            bs.Position = keep;
                            if (got < buf.Length) return null;
                        }
                    var er = new EndianBinaryReader(new PrefixStream(buf, info.byteStart, info.byteSize), sf.reader.Endian);
                    try { var h = new Head(new ObjectReader(er, sf, info)); form = h.Props; name = h.m_Name; break; }
                    catch (EndOfStreamException) { if (len >= info.byteSize) return null; }
                }
            }
            if (form == null) return null;
            var si = new ShaderInfo { Name = name ?? "" };
            if (form.m_Props != null) foreach (var pr in form.m_Props) if (pr?.m_Name != null) si.Props.Add(pr.m_Name);
            return si;
        }
    }
}
