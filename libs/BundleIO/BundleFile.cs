using K4os.Compression.LZ4;
using System;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    [Flags]
    public enum ArchiveFlags
    {
        CompressionTypeMask = 0x3f,
        BlocksAndDirectoryInfoCombined = 0x40,
        BlocksInfoAtTheEnd = 0x80,
        OldWebPluginCompatibility = 0x100,
        BlockInfoNeedPaddingAtStart = 0x200
    }

    [Flags]
    public enum StorageBlockFlags
    {
        CompressionTypeMask = 0x3f,
        Streamed = 0x40
    }

    public enum CompressionType
    {
        None,
        Lzma,
        Lz4,
        Lz4HC,
        Lzham
    }

    public class BundleFile
    {
        public class Header
        {
            public string signature;
            public uint version;
            public string unityVersion;
            public string unityRevision;
            public long size;
            public uint compressedBlocksInfoSize;
            public uint uncompressedBlocksInfoSize;
            public ArchiveFlags flags;
        }

        public class StorageBlock
        {
            public uint compressedSize;
            public uint uncompressedSize;
            public StorageBlockFlags flags;
        }

        public class Node
        {
            public long offset;
            public long size;
            public uint flags;
            public string path;
        }

        public Header m_Header;
        public StorageBlock[] m_BlocksInfo;
        internal Node[] m_DirectoryInfo;
        internal EndianBinaryReader sourceReader;   // kept open for lazy UnityFS node extraction
        internal long dataOffset;

        public Node[] Nodes => m_DirectoryInfo;

        public StreamFile[] fileList;

        public BundleFile(FileReader reader)
        {
            m_Header = new Header();
            m_Header.signature = reader.ReadStringToNull();
            m_Header.version = reader.ReadUInt32();
            m_Header.unityVersion = reader.ReadStringToNull();
            m_Header.unityRevision = reader.ReadStringToNull();
            switch (m_Header.signature)
            {
                case "UnityArchive":
                    break; //TODO
                case "UnityWeb":
                case "UnityRaw":
                    if (m_Header.version == 6)
                    {
                        goto case "UnityFS";
                    }
                    ReadHeaderAndBlocksInfo(reader);
                    using (var blocksStream = CreateBlocksStream(reader.FullPath))
                    {
                        ReadBlocksAndDirectory(reader, blocksStream);
                        ReadFiles(blocksStream, reader.FullPath);
                    }
                    break;
                case "UnityFS":
                    ReadHeader(reader);
                    ReadBlocksInfoAndDirectory(reader);
                    // LAZY: keep source open, record data offset; nodes decompressed on demand.
                    sourceReader = reader;
                    dataOffset = reader.Position;
                    fileList = new StreamFile[m_DirectoryInfo.Length];
                    for (int i = 0; i < m_DirectoryInfo.Length; i++)
                    {
                        fileList[i] = new StreamFile
                        {
                            path = m_DirectoryInfo[i].path,
                            fileName = Path.GetFileName(m_DirectoryInfo[i].path),
                            stream = null, // lazy
                        };
                    }
                    break;
            }
        }

        /// <summary>
        /// Seekable window over a region of the source stream. Used when all blocks are stored
        /// uncompressed, so node bytes map 1:1 to a file region — no copy, true random access.
        /// </summary>
        private sealed class WindowStream : Stream
        {
            private readonly Stream baseStream;
            private readonly long start;
            private readonly long length;
            private long position;

            public WindowStream(Stream baseStream, long start, long length)
            {
                this.baseStream = baseStream;
                this.start = start;
                this.length = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position
            {
                get => position;
                set { if (value < 0 || value > length) throw new IOException("Seek past window end"); position = value; }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (position >= length) return 0;
                if (count > length - position) count = (int)(length - position);
                int read;
                lock (baseStream)   // every node window of the bundle shares this stream (AssetsManager.Concurrent)
                {
                    baseStream.Position = start + position;
                    read = baseStream.Read(buffer, offset, count);
                }
                position += read;
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin) => origin switch
            {
                SeekOrigin.Begin => Position = offset,
                SeekOrigin.Current => Position = position + offset,
                SeekOrigin.End => Position = length + offset,
                _ => position,
            };

            public override void Flush() { }
            public override void SetLength(long value) => throw new IOException();
            public override void Write(byte[] buffer, int offset, int count) => throw new IOException();
        }

        /// <summary>Stream for a node: zero-copy window if blocks are raw, else decompress node blocks.</summary>
        public Stream GetNodeStream(Node node)
        {
            bool allRaw = m_BlocksInfo.All(b => (CompressionType)(b.flags & StorageBlockFlags.CompressionTypeMask) == CompressionType.None);
            if (allRaw)
                return new WindowStream(sourceReader.BaseStream, dataOffset + node.offset, node.size);
            return new MemoryStream(GetNodeBytes(node));
        }

        // Uncompressed bundles are memory-mapped once (read-only) for the node streams: object reads become a memory copy
        // without a seek + read under the lock every node window of the bundle shares (12 load threads were slower than 1).
        System.IO.MemoryMappedFiles.MemoryMappedFile mmf;
        System.IO.MemoryMappedFiles.MemoryMappedViewAccessor mmView;
        unsafe byte* mmPtr;
        public static bool MapDisabled;

        /// <summary>Like GetNodeStream; an uncompressed node is a window on the memory-mapped bundle file.</summary>
        public unsafe Stream OpenNodeStream(Node node)
        {
            bool allRaw = m_BlocksInfo.All(b => (CompressionType)(b.flags & StorageBlockFlags.CompressionTypeMask) == CompressionType.None);
            // only bundles that are mostly objects (asset scenes, prefabs): in texture / audio bundles the streamed data
            // dominates and bulk reads of a mapped file measured ~2x slower than through the stream
            long res = m_DirectoryInfo.Where(n => n.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) || n.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)).Sum(n => n.size);
            long all = m_DirectoryInfo.Sum(n => n.size);
            if (!MapDisabled && allRaw && res * 2 < all && sourceReader is FileReader fr && !string.IsNullOrEmpty(fr.FullPath) && File.Exists(fr.FullPath))
            {
                try
                {
                    lock (this)
                    {
                        if (mmView == null)
                        {
                            var fs = new FileStream(fr.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(fs, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, false);
                            var view = mmf.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
                            byte* p = null; view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                            mmPtr = p + view.PointerOffset;
                            mmView = view;
                        }
                    }
                    if (dataOffset + node.offset + node.size <= mmView.Capacity)
                        return new MappedWindowStream(mmView, mmPtr, dataOffset + node.offset, node.size, GetNodeStream(node));
                }
                catch (Exception) { }   // no mapping (empty file, out of address space): the shared stream
            }
            return GetNodeStream(node);
        }

        public Stream GetNodeStream(string fileName)
        {
            var node = FindNode(fileName);
            if (node == null) throw new FileNotFoundException($"Node {fileName} not found in bundle");
            return GetNodeStream(node);
        }

        /// <summary>Decompress only the blocks covering the given node and return its bytes.</summary>
        public byte[] GetNodeBytes(Node node)
        {
            var result = new byte[node.size];
            long written = 0;
            long blockUncompressedOffset = 0;
            var blockFileOffset = dataOffset;
            foreach (var blockInfo in m_BlocksInfo)
            {
                var blockEnd = blockUncompressedOffset + blockInfo.uncompressedSize;
                if (blockEnd > node.offset && written < node.size)
                {
                    sourceReader.Position = blockFileOffset;
                    var compressed = sourceReader.ReadBytes((int)blockInfo.compressedSize);
                    byte[] uncompressed;
                    var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                    switch (compressionType)
                    {
                        case CompressionType.None:
                            uncompressed = compressed;
                            break;
                        case CompressionType.Lz4:
                        case CompressionType.Lz4HC:
                            uncompressed = new byte[blockInfo.uncompressedSize];
                            var numWrite = LZ4Codec.Decode(compressed, 0, compressed.Length, uncompressed, 0, uncompressed.Length);
                            if (numWrite != blockInfo.uncompressedSize)
                                throw new IOException($"Lz4 decompression error in node {node.path}: wrote {numWrite} of {blockInfo.uncompressedSize}");
                            break;
                        default:
                            throw new IOException($"Unsupported block compression {compressionType}");
                    }
                    // copy the overlap between [blockUncompressedOffset, blockEnd) and [node.offset, node.offset+node.size)
                    var copyStartInBlock = Math.Max(0, node.offset - blockUncompressedOffset);
                    var copyLen = Math.Min(blockInfo.uncompressedSize - copyStartInBlock, node.size - written);
                    Buffer.BlockCopy(uncompressed, (int)copyStartInBlock, result, (int)written, (int)copyLen);
                    written += copyLen;
                }
                blockUncompressedOffset += blockInfo.uncompressedSize;
                blockFileOffset += blockInfo.compressedSize;
                if (written >= node.size) break;
            }
            if (written != node.size)
                throw new IOException($"Node {node.path}: decompressed {written} of {node.size} bytes");
            return result;
        }

        public byte[] GetNodeBytes(string fileName)
        {
            var node = m_DirectoryInfo.FirstOrDefault(x => Path.GetFileName(x.path).Equals(fileName, StringComparison.OrdinalIgnoreCase)
                                                       || x.path.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (node == null) throw new FileNotFoundException($"Node {fileName} not found in bundle");
            return GetNodeBytes(node);
        }

        public Node FindNode(string fileName) =>
            m_DirectoryInfo.FirstOrDefault(x => Path.GetFileName(x.path).Equals(fileName, StringComparison.OrdinalIgnoreCase)
                                             || x.path.Equals(fileName, StringComparison.OrdinalIgnoreCase));

        private void ReadHeaderAndBlocksInfo(EndianBinaryReader reader)
        {
            if (m_Header.version >= 4)
            {
                var hash = reader.ReadBytes(16);
                var crc = reader.ReadUInt32();
            }
            var minimumStreamedBytes = reader.ReadUInt32();
            m_Header.size = reader.ReadUInt32();
            var numberOfLevelsToDownloadBeforeStreaming = reader.ReadUInt32();
            var levelCount = reader.ReadInt32();
            m_BlocksInfo = new StorageBlock[1];
            for (int i = 0; i < levelCount; i++)
            {
                var storageBlock = new StorageBlock()
                {
                    compressedSize = reader.ReadUInt32(),
                    uncompressedSize = reader.ReadUInt32(),
                };
                if (i == levelCount - 1)
                {
                    m_BlocksInfo[0] = storageBlock;
                }
            }
            if (m_Header.version >= 2)
            {
                var completeFileSize = reader.ReadUInt32();
            }
            if (m_Header.version >= 3)
            {
                var fileInfoHeaderSize = reader.ReadUInt32();
            }
            reader.Position = m_Header.size;
        }

        private Stream CreateBlocksStream(string path)
        {
            Stream blocksStream;
            var uncompressedSizeSum = m_BlocksInfo.Sum(x => x.uncompressedSize);
            if (uncompressedSizeSum >= int.MaxValue)
            {
                /*var memoryMappedFile = MemoryMappedFile.CreateNew(null, uncompressedSizeSum);
                assetsDataStream = memoryMappedFile.CreateViewStream();*/
                blocksStream = new FileStream(path + ".temp", FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            }
            else
            {
                blocksStream = new MemoryStream((int)uncompressedSizeSum);
            }
            return blocksStream;
        }

        private void ReadBlocksAndDirectory(EndianBinaryReader reader, Stream blocksStream)
        {
            var isCompressed = m_Header.signature == "UnityWeb";
            foreach (var blockInfo in m_BlocksInfo)
            {
                var uncompressedBytes = reader.ReadBytes((int)blockInfo.compressedSize);
                if (isCompressed)
                {
                    using (var memoryStream = new MemoryStream(uncompressedBytes))
                    {
                        using (var decompressStream = SevenZipHelper.StreamDecompress(memoryStream))
                        {
                            uncompressedBytes = decompressStream.ToArray();
                        }
                    }
                }
                blocksStream.Write(uncompressedBytes, 0, uncompressedBytes.Length);
            }
            blocksStream.Position = 0;
            var blocksReader = new EndianBinaryReader(blocksStream);
            var nodesCount = blocksReader.ReadInt32();
            m_DirectoryInfo = new Node[nodesCount];
            for (int i = 0; i < nodesCount; i++)
            {
                m_DirectoryInfo[i] = new Node
                {
                    path = blocksReader.ReadStringToNull(),
                    offset = blocksReader.ReadUInt32(),
                    size = blocksReader.ReadUInt32()
                };
            }
        }

        public void ReadFiles(Stream blocksStream, string path)
        {
            fileList = new StreamFile[m_DirectoryInfo.Length];
            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                var node = m_DirectoryInfo[i];
                var file = new StreamFile();
                fileList[i] = file;
                file.path = node.path;
                file.fileName = Path.GetFileName(node.path);
                if (node.size >= int.MaxValue)
                {
                    /*var memoryMappedFile = MemoryMappedFile.CreateNew(null, entryinfo_size);
                    file.stream = memoryMappedFile.CreateViewStream();*/
                    var extractPath = path + "_unpacked" + Path.DirectorySeparatorChar;
                    Directory.CreateDirectory(extractPath);
                    file.stream = new FileStream(extractPath + file.fileName, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
                }
                else
                {
                    file.stream = new MemoryStream((int)node.size);
                }
                blocksStream.Position = node.offset;
                blocksStream.CopyTo(file.stream, node.size);
                file.stream.Position = 0;
            }
        }

        private void ReadHeader(EndianBinaryReader reader)
        {
            m_Header.size = reader.ReadInt64();
            m_Header.compressedBlocksInfoSize = reader.ReadUInt32();
            m_Header.uncompressedBlocksInfoSize = reader.ReadUInt32();
            m_Header.flags = (ArchiveFlags)reader.ReadUInt32();
            if (m_Header.signature != "UnityFS")
            {
                reader.ReadByte();
            }
        }

        private void ReadBlocksInfoAndDirectory(EndianBinaryReader reader)
        {
            byte[] blocksInfoBytes;
            if (m_Header.version >= 7)
            {
                reader.AlignStream(16);
            }
            if ((m_Header.flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0)
            {
                var position = reader.Position;
                reader.Position = reader.BaseStream.Length - m_Header.compressedBlocksInfoSize;
                blocksInfoBytes = reader.ReadBytes((int)m_Header.compressedBlocksInfoSize);
                reader.Position = position;
            }
            else //0x40 BlocksAndDirectoryInfoCombined
            {
                blocksInfoBytes = reader.ReadBytes((int)m_Header.compressedBlocksInfoSize);
            }
            MemoryStream blocksInfoUncompresseddStream;
            var uncompressedSize = m_Header.uncompressedBlocksInfoSize;
            var compressionType = (CompressionType)(m_Header.flags & ArchiveFlags.CompressionTypeMask);
            switch (compressionType)
            {
                case CompressionType.None:
                    {
                        blocksInfoUncompresseddStream = new MemoryStream(blocksInfoBytes);
                        break;
                    }
                case CompressionType.Lzma:
                    {
                        blocksInfoUncompresseddStream = new MemoryStream((int)(uncompressedSize));
                        using (var blocksInfoCompressedStream = new MemoryStream(blocksInfoBytes))
                        {
                            SevenZipHelper.StreamDecompress(blocksInfoCompressedStream, blocksInfoUncompresseddStream, m_Header.compressedBlocksInfoSize, m_Header.uncompressedBlocksInfoSize);
                        }
                        blocksInfoUncompresseddStream.Position = 0;
                        break;
                    }
                case CompressionType.Lz4:
                case CompressionType.Lz4HC:
                    {
                        var uncompressedBytes = new byte[uncompressedSize];
                        var numWrite = LZ4Codec.Decode(blocksInfoBytes, uncompressedBytes);
                        if (numWrite != uncompressedSize)
                        {
                            throw new IOException($"Lz4 decompression error, write {numWrite} bytes but expected {uncompressedSize} bytes");
                        }
                        blocksInfoUncompresseddStream = new MemoryStream(uncompressedBytes);
                        break;
                    }
                default:
                    throw new IOException($"Unsupported compression type {compressionType}");
            }
            using (var blocksInfoReader = new EndianBinaryReader(blocksInfoUncompresseddStream))
            {
                var uncompressedDataHash = blocksInfoReader.ReadBytes(16);
                var blocksInfoCount = blocksInfoReader.ReadInt32();
                m_BlocksInfo = new StorageBlock[blocksInfoCount];
                for (int i = 0; i < blocksInfoCount; i++)
                {
                    m_BlocksInfo[i] = new StorageBlock
                    {
                        uncompressedSize = blocksInfoReader.ReadUInt32(),
                        compressedSize = blocksInfoReader.ReadUInt32(),
                        flags = (StorageBlockFlags)blocksInfoReader.ReadUInt16()
                    };
                }

                var nodesCount = blocksInfoReader.ReadInt32();
                m_DirectoryInfo = new Node[nodesCount];
                for (int i = 0; i < nodesCount; i++)
                {
                    m_DirectoryInfo[i] = new Node
                    {
                        offset = blocksInfoReader.ReadInt64(),
                        size = blocksInfoReader.ReadInt64(),
                        flags = blocksInfoReader.ReadUInt32(),
                        path = blocksInfoReader.ReadStringToNull(),
                    };
                }
            }
            if ((m_Header.flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
            {
                reader.AlignStream(16);
            }
        }

        private void ReadBlocks(EndianBinaryReader reader, Stream blocksStream)
        {
            foreach (var blockInfo in m_BlocksInfo)
            {
                var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                switch (compressionType)
                {
                    case CompressionType.None:
                        {
                            reader.BaseStream.CopyTo(blocksStream, blockInfo.compressedSize);
                            break;
                        }
                    case CompressionType.Lzma:
                        {
                            SevenZipHelper.StreamDecompress(reader.BaseStream, blocksStream, blockInfo.compressedSize, blockInfo.uncompressedSize);
                            break;
                        }
                    case CompressionType.Lz4:
                    case CompressionType.Lz4HC:
                        {
                            var compressedSize = (int)blockInfo.compressedSize;
                            var compressedBytes = BigArrayPool<byte>.Shared.Rent(compressedSize);
                            reader.Read(compressedBytes, 0, compressedSize);
                            var uncompressedSize = (int)blockInfo.uncompressedSize;
                            var uncompressedBytes = BigArrayPool<byte>.Shared.Rent(uncompressedSize);
                            var numWrite = LZ4Codec.Decode(compressedBytes, 0, compressedSize, uncompressedBytes, 0, uncompressedSize);
                            if (numWrite != uncompressedSize)
                            {
                                throw new IOException($"Lz4 decompression error, write {numWrite} bytes but expected {uncompressedSize} bytes");
                            }
                            blocksStream.Write(uncompressedBytes, 0, uncompressedSize);
                            BigArrayPool<byte>.Shared.Return(compressedBytes);
                            BigArrayPool<byte>.Shared.Return(uncompressedBytes);
                            break;
                        }
                    default:
                        throw new IOException($"Unsupported compression type {compressionType}");
                }
            }
            blocksStream.Position = 0;
        }
    }
}
