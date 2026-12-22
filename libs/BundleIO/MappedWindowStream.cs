using System;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace AssetStudio
{
    /// <summary>Read-only window on a memory-mapped bundle file. ReadAt copies without touching the stream position, so
    /// any number of threads read objects of the same file without a lock (no seek + read syscall under a shared lock).
    /// Big reads (inline texture data) go through the bundle's ordinary node stream: page faults per 4 KB made multi-MB
    /// copies about twice as slow as ReadFile.</summary>
    public sealed unsafe class MappedWindowStream : Stream
    {
        readonly MemoryMappedViewAccessor view;   // kept alive by every window of the file
        readonly byte* basePtr;
        readonly long start, length;
        readonly Stream bulk;
        long position;
        const int BulkMin = 64 * 1024;

        public MappedWindowStream(MemoryMappedViewAccessor view, byte* basePtr, long start, long length, Stream bulk)
        { this.view = view; this.basePtr = basePtr; this.start = start; this.length = length; this.bulk = bulk; }

        public int ReadAt(long pos, byte[] buffer, int offset, int count)
        {
            if (pos < 0 || pos >= length) return 0;
            if (count > length - pos) count = (int)(length - pos);
            if (count >= BulkMin && bulk != null)
                lock (bulk)
                {
                    bulk.Position = pos;
                    int got = 0;
                    while (got < count) { int r = bulk.Read(buffer, offset + got, count - got); if (r <= 0) break; got += r; }
                    return got;
                }
            new ReadOnlySpan<byte>(basePtr + start + pos, count).CopyTo(new Span<byte>(buffer, offset, count));
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) { int n = ReadAt(position, buffer, offset, count); position += n; return n; }
        public override int Read(Span<byte> buffer)
        {
            if (position >= length) return 0;
            int n = (int)Math.Min(buffer.Length, length - position);
            if (n >= BulkMin && bulk != null)
            {
                var tmp = new byte[n];
                n = ReadAt(position, tmp, 0, n);
                tmp.AsSpan(0, n).CopyTo(buffer);
            }
            else new ReadOnlySpan<byte>(basePtr + start + position, n).CopyTo(buffer);
            position += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set { if (value < 0 || value > length) throw new IOException("Seek past window end"); position = value; } }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
