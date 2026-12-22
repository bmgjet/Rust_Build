using System;
using System.IO;

namespace AssetStudio
{
    // LZMA path removed: Rust bundles are UnityFS/LZ4. If an LZMA-compressed block is ever
    // encountered, wire in a managed LZMA decoder here (both signatures kept for BundleFile).
    public static class SevenZipHelper
    {
        public static MemoryStream StreamDecompress(MemoryStream inStream)
            => throw new NotSupportedException("LZMA-compressed bundles are not supported (Rust uses LZ4).");

        public static void StreamDecompress(Stream compressedStream, Stream decompressedStream, long compressedSize, long decompressedSize)
            => throw new NotSupportedException("LZMA-compressed bundles are not supported (Rust uses LZ4).");
    }
}
