using System.IO;

namespace AssetStudio
{
    public class ResourceReader
    {
        private bool needSearch;
        private string path;
        private SerializedFile assetsFile;
        private long offset;
        private long size;
        private BinaryReader reader;

        public int Size { get => (int)size; }
        public static long ProfTicks;
        // Inline data is read through an object's reader, which may share its file's stream: lock the file.
        private static object LockFor(BinaryReader r) => r is ObjectReader or ? (object)or.assetsFile.Sync : r;

        public ResourceReader(string path, SerializedFile assetsFile, long offset, long size)
        {
            needSearch = true;
            this.path = path;
            this.assetsFile = assetsFile;
            this.offset = offset;
            this.size = size;
        }

        public ResourceReader(BinaryReader reader, long offset, long size)
        {
            this.reader = reader;
            this.offset = offset;
            this.size = size;
        }

        private BinaryReader GetReader()
        {
            if (needSearch && AssetsManager.Concurrent)
                lock (assetsFile.assetsManager.Sync) return GetReaderCore();
            return GetReaderCore();
        }

        private BinaryReader GetReaderCore()
        {
            if (needSearch)
            {
                var resourceFileName = Path.GetFileName(path);
                // Demand-load first: the resource may be a lazy node inside an already-opened bundle. A node in the real
                // bundle must win over a name registered from disk, because Asset Studio / an older client can leave a stale
                // .resS (same CAB name, old offset data) in a *_unpacked dir next to the full bundle; textures then come out as noise.
                if (assetsFile.assetsManager.TryLoadResource(resourceFileName))
                {
                    needSearch = false;
                    reader = assetsFile.assetsManager.resourceFileReaders[resourceFileName];
                    return reader;
                }
                if (assetsFile.assetsManager.resourceFileReaders.TryGetValue(resourceFileName, out reader))
                {
                    needSearch = false;
                    return reader;
                }
                var assetsFileDirectory = Path.GetDirectoryName(assetsFile.fullName);
                // CAB assets parsed from inside a .bundle have a fake fullName (bundle dir + CAB name).
                // Rust ships unpacked bundles: the .resS sibling sits in the bundle's *_unpacked dir next
                // to the .bundle file (TryLoadUnpackedBundle sets fullName = unpackedDir + CAB name, so the
                // plain sibling join below already hits). Also try <pseudoDir>_unpacked for CABs parsed
                // from the packed path, then the registered bundle dirs.
                if (!string.IsNullOrEmpty(assetsFileDirectory))
                {
                    var pseudoDir = Path.GetFileName(assetsFileDirectory);
                    var parentDir = Path.GetDirectoryName(assetsFileDirectory);
                    if (!string.IsNullOrEmpty(pseudoDir) && !string.IsNullOrEmpty(parentDir))
                    {
                        var up = Path.Combine(parentDir, pseudoDir + "_unpacked", resourceFileName);
                        if (File.Exists(up) && AssetsManager.IsLiveUnpackedDir(Path.GetDirectoryName(up)))
                        {
                            needSearch = false;
                            reader = new BinaryReader(File.OpenRead(up));
                            assetsFile.assetsManager.resourceFileReaders.Add(resourceFileName, reader);
                            return reader;
                        }
                    }
                }
                if (assetsFile.assetsManager?.BundleDirFor(assetsFile.fullName) is string bd && !string.IsNullOrEmpty(bd))
                {
                    var cand = Path.Combine(bd, resourceFileName);
                    if (File.Exists(cand))
                    {
                        needSearch = false;
                        reader = new BinaryReader(File.OpenRead(cand));
                        assetsFile.assetsManager.resourceFileReaders.Add(resourceFileName, reader);
                        return reader;
                    }
                    var up2 = Path.Combine(bd, Path.GetFileName(bd) + "_unpacked", resourceFileName);
                    if (File.Exists(up2) && AssetsManager.IsLiveUnpackedDir(Path.GetDirectoryName(up2)))
                    {
                        needSearch = false;
                        reader = new BinaryReader(File.OpenRead(up2));
                        assetsFile.assetsManager.resourceFileReaders.Add(resourceFileName, reader);
                        return reader;
                    }
                }
                // Last resort: scan every registered bundle/*_unpacked dir for the resource by name.
                if (assetsFile.assetsManager != null)
                {
                    foreach (var d in assetsFile.assetsManager.BundleDirs)
                    {
                        try
                        {
                            var hit = Path.Combine(d, resourceFileName);
                            if (File.Exists(hit) && AssetsManager.IsLiveUnpackedDir(d))
                            {
                                needSearch = false;
                                reader = new BinaryReader(File.OpenRead(hit));
                                assetsFile.assetsManager.resourceFileReaders.Add(resourceFileName, reader);
                                return reader;
                            }
                        }
                        catch { }
                    }
                }
                var resourceFilePath = Path.Combine(assetsFileDirectory, resourceFileName);
                if (!File.Exists(resourceFilePath))
                {
                    var findFiles = Directory.GetFiles(assetsFileDirectory, resourceFileName, SearchOption.AllDirectories);
                    foreach (var ff in findFiles)
                    {
                        if (!AssetsManager.IsLiveUnpackedDir(Path.GetDirectoryName(ff))) continue;
                        resourceFilePath = ff;
                        break;
                    }
                }
                if (File.Exists(resourceFilePath))
                {
                    needSearch = false;
                    reader = new BinaryReader(File.OpenRead(resourceFilePath));
                    assetsFile.assetsManager.resourceFileReaders.Add(resourceFileName, reader);
                    return reader;
                }
                throw new FileNotFoundException($"Can't find the resource file {resourceFileName}");
            }
            else
            {
                return reader;
            }
        }

        public byte[] GetData()
        {
            return GetData(0, (int)size);
        }

        /// <summary>Bytes [skip, skip+count) of the resource (e.g. only the small mips of a texture). Thread-safe.</summary>
        public byte[] GetData(long skip, int count)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var binaryReader = GetReader();
            byte[] r;
            lock (LockFor(binaryReader))
            {
                binaryReader.BaseStream.Position = offset + skip;
                r = binaryReader.ReadBytes(count);
            }
            System.Threading.Interlocked.Add(ref ProfTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            return r;
        }

        /// <summary>Bytes [skip, skip+count) of the resource into dst at dstOffset, without a new array (the editor's texture
        /// loading reads a DDS straight into one pooled buffer). Thread-safe. False: the resource is shorter.</summary>
        public bool ReadInto(long skip, byte[] dst, int dstOffset, int count)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var binaryReader = GetReader();
            int got = 0;
            lock (LockFor(binaryReader))
            {
                binaryReader.BaseStream.Position = offset + skip;
                while (got < count) { int r = binaryReader.BaseStream.Read(dst, dstOffset + got, count - got); if (r <= 0) break; got += r; }
            }
            System.Threading.Interlocked.Add(ref ProfTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            return got == count;
        }

        public void GetData(byte[] buff)
        {
            var binaryReader = GetReader();
            lock (LockFor(binaryReader))
            {
                binaryReader.BaseStream.Position = offset;
                binaryReader.Read(buff, 0, (int)size);
            }
        }

        public void WriteData(string path)
        {
            var binaryReader = GetReader();
            binaryReader.BaseStream.Position = offset;
            using (var writer = File.OpenWrite(path))
            {
                binaryReader.BaseStream.CopyTo(writer, size);
            }
        }
    }
}
