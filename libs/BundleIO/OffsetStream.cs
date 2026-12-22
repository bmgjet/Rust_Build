using System;
using System.IO;

namespace AssetStudio
{
    /// <summary>Read-only stream over a byte range copied out of a larger file: Position/Length are absolute
    /// file offsets (origin = file offset of buffer[0]).</summary>
    public sealed class OffsetStream : Stream
    {
        private readonly byte[] buf;
        private readonly long origin;
        private long pos;

        public OffsetStream(byte[] buffer, long origin) { buf = buffer; this.origin = origin; pos = origin; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => origin + buf.Length;
        public override long Position { get => pos; set => pos = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long rel = pos - origin;
            if (rel < 0 || rel >= buf.Length) return 0;
            int n = (int)Math.Min(count, buf.Length - rel);
            Buffer.BlockCopy(buf, (int)rel, buffer, offset, n);
            pos += n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            long rel = pos - origin;
            if (rel < 0 || rel >= buf.Length) return 0;
            int n = (int)Math.Min(buffer.Length, buf.Length - rel);
            new ReadOnlySpan<byte>(buf, (int)rel, n).CopyTo(buffer);
            pos += n;
            return n;
        }

        public override int ReadByte()
        {
            long rel = pos - origin;
            if (rel < 0 || rel >= buf.Length) return -1;
            pos++;
            return buf[rel];
        }

        public override long Seek(long offset, SeekOrigin o)
        {
            pos = o switch { SeekOrigin.Begin => offset, SeekOrigin.Current => pos + offset, _ => Length + offset };
            return pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
