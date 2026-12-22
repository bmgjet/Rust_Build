using K4os.Compression.LZ4;

namespace RustBuild.MapIO;

/// <summary>
/// lz4net LZ4Stream framing (as used by Rust .map files):
/// repeated chunks until EOF: varint flags | varint uncompressedSize | [varint compressedSize if flags&amp;1] | payload bytes.
/// flags bit0 = Compressed (raw LZ4 block), bit1 = HighCompression (decode identical). Payload when compressed is a
/// raw LZ4 block with known output length. Block size on write: 1 MiB.
/// </summary>
public static class Lz4NetFraming
{
    public static byte[] DecompressAll(Stream s)
    {
        using var output = new MemoryStream();
        DecompressAll(s, output);
        return output.ToArray();
    }

    public static void DecompressAll(Stream s, Stream output)
    {
        byte[] one = new byte[1];
        while (true)
        {
            if (!TryReadVarInt(s, one, out ulong flagsRaw))
                break; // clean EOF at chunk boundary
            bool compressed = (flagsRaw & 1) != 0;
            int uncompressed = (int)ReadVarInt(s, one);
            int payloadLen = compressed ? (int)ReadVarInt(s, one) : uncompressed;
            if (payloadLen > uncompressed)
                throw new InvalidDataException($"lz4net chunk: payload {payloadLen} > uncompressed {uncompressed}");
            byte[] payload = ReadExact(s, payloadLen);
            if (!compressed)
            {
                output.Write(payload, 0, payloadLen);
            }
            else
            {
                byte[] decoded = new byte[uncompressed];
                int n = LZ4Codec.Decode(payload, 0, payloadLen, decoded, 0, uncompressed);
                if (n != uncompressed)
                    throw new InvalidDataException($"LZ4 block decode failed ({n}/{uncompressed})");
                output.Write(decoded, 0, n);
            }
        }
    }

    /// <summary>
    /// Blocks are independent, so a batch of them is encoded on worker threads and written in order (same bytes as one
    /// at a time). highCompression = what the game writes (LZ4StreamFlags.HighCompression): ~25 % smaller maps.
    /// </summary>
    public static void CompressAll(Stream input, Stream output, int blockSize = 1048576, bool highCompression = false)
    {
        int batch = Math.Clamp(Environment.ProcessorCount, 1, 32);
        var blocks = new byte[batch][];
        var comps = new byte[batch][];
        var lens = new int[batch];
        var clens = new int[batch];
        LZ4Level level = highCompression ? LZ4Level.L06_HC : LZ4Level.L00_FAST;
        while (true)
        {
            int n = 0;
            while (n < batch)
            {
                blocks[n] ??= new byte[blockSize];
                if ((lens[n] = Fill(input, blocks[n], blockSize)) == 0) break;
                n++;
            }
            if (n == 0) break;
            void Encode(int b)
            {
                comps[b] ??= new byte[LZ4Codec.MaximumOutputSize(blockSize)];
                clens[b] = LZ4Codec.Encode(blocks[b], 0, lens[b], comps[b], 0, comps[b].Length, level);
            }
            if (n == 1) Encode(0); else Parallel.For(0, n, Encode);
            for (int b = 0; b < n; b++)
            {
                int read = lens[b], c = clens[b];
                bool useCompressed = c > 0 && c < read;
                ulong flags = 0;
                if (useCompressed) flags |= 1;
                if (highCompression) flags |= 2;
                WriteVarInt(output, flags);
                WriteVarInt(output, (ulong)read);
                if (useCompressed)
                {
                    WriteVarInt(output, (ulong)c);
                    output.Write(comps[b], 0, c);
                }
                else
                {
                    output.Write(blocks[b], 0, read);
                }
            }
            if (lens[n - 1] < blockSize) break;
        }
    }

    private static int Fill(Stream s, byte[] buf, int max)
    {
        int total = 0;
        while (total < max)
        {
            int n = s.Read(buf, total, max - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static byte[] ReadExact(Stream s, int count)
    {
        byte[] b = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = s.Read(b, got, count - got);
            if (n == 0) throw new EndOfStreamException("Unexpected end of lz4net stream");
            got += n;
        }
        return b;
    }

    private static bool TryReadVarInt(Stream s, byte[] one, out ulong result)
    {
        result = 0; int shift = 0;
        while (true)
        {
            int r = s.Read(one, 0, 1);
            if (r == 0)
            {
                if (shift == 0) return false;
                throw new EndOfStreamException("Truncated varint");
            }
            byte b = one[0];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
            if (shift >= 64) throw new InvalidDataException("Varint too long");
        }
    }

    private static ulong ReadVarInt(Stream s, byte[] one)
        => TryReadVarInt(s, one, out ulong v) ? v : throw new EndOfStreamException("Unexpected end of lz4net stream");

    private static void WriteVarInt(Stream s, ulong value)
    {
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            s.WriteByte(b);
        }
        while (value != 0);
    }
}
