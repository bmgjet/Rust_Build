using System;

namespace AssetStudio
{
    public sealed class PPtr<T> where T : Object
    {
        public int m_FileID;
        public long m_PathID;

        private SerializedFile assetsFile;
        private int index = -2; //-2 - Prepare, -1 - Missing

        // PPtr rebuilt from a TypeTree dictionary (m_FileID/m_PathID) read out of an object in `file`.
        public PPtr(int fileID, long pathID, SerializedFile file)
        {
            m_FileID = fileID;
            m_PathID = pathID;
            assetsFile = file;
        }

        public PPtr(ObjectReader reader)
        {
            m_FileID = reader.ReadInt32();
            m_PathID = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? reader.ReadInt32() : reader.ReadInt64();
            assetsFile = reader.assetsFile;
        }

        private SerializedFile resolvedFile;   // concurrent mode: cached resolution (external or fallback scan)

        public bool TryGetFile(out SerializedFile result) => TryGetAssetsFile(out result);   // resolve without instantiating

        private bool TryGetAssetsFile(out SerializedFile result)
        {
            result = null;
            if (m_FileID == 0)
            {
                result = assetsFile;
                return assetsFile != null;   // a PPtr made outside any file (RustBuild's Ferrite material bridge) resolves to nothing
            }
            if (AssetsManager.Concurrent)
            {
                if ((result = resolvedFile) != null) return true;
                lock (assetsFile.assetsManager.Sync)
                {
                    if (!TryGetAssetsFileCore(out result)) return false;
                    resolvedFile = result;
                    return true;
                }
            }
            return TryGetAssetsFileCore(out result);
        }

        private bool TryGetAssetsFileCore(out SerializedFile result)
        {
            result = null;

            if (m_FileID > 0 && m_FileID - 1 < assetsFile.m_Externals.Count)
            {
                var assetsManager = assetsFile.assetsManager;
                var assetsFileList = assetsManager.assetsFileList;
                var assetsFileIndexCache = assetsManager.assetsFileIndexCache;

                if (index == -2)
                {
                    var m_External = assetsFile.m_Externals[m_FileID - 1];
                    var name = m_External.fileName;
                    if (!assetsFileIndexCache.TryGetValue(name, out index))
                    {
                        index = assetsFileList.FindIndex(x => x.fileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (index < 0)
                        {
                            // demand-load: the external may be a lazy bundle node (e.g. a CAB file)
                            assetsManager.TryLoadNode(name);
                            index = assetsFileList.FindIndex(x => x.fileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        }
                        assetsFileIndexCache.Add(name, index);
                    }
                    else if (index < 0)
                    {
                        assetsManager.TryLoadNode(name);
                        index = assetsFileList.FindIndex(x => x.fileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (index >= 0) assetsFileIndexCache[name] = index;
                    }
                }

                if (index >= 0)
                {
                    result = assetsFileList[index];
                    return true;
                }
            }

            // Fallback: Rust's unpacked layout splits prefabs (in one CAB) from their meshes (in another
            // CAB) whose externals table is often empty — the referenced CAB is simply not registered.
            // Search every loaded assets file for the pathID instead.
            if (assetsFile.m_Externals.Count == 0)
            {
                foreach (var sf in assetsFile.assetsManager.assetsFileList)
                {
                    if (ReferenceEquals(sf, assetsFile)) continue;
                    if (sf.HasObjectInfo(m_PathID))
                    {
                        result = sf;
                        return true;
                    }
                }
            }

            return false;
        }

        private bool TryGet(out T result, bool demand)
        {
            result = null;
            if (AssetsManager.Concurrent)
            {
                if (!TryGetAssetsFile(out var sf)) return false;
                Object o;
                if (demand) o = sf.TryInstantiate(m_PathID);
                else lock (sf.Sync) sf.ObjectsDic.TryGetValue(m_PathID, out o);
                if (o is T tv) { result = tv; return true; }
                return false;
            }
            if (TryGetAssetsFile(out var sourceFile))
            {
                if (sourceFile.ObjectsDic.TryGetValue(m_PathID, out var obj))
                {
                    if (obj is T variable)
                    {
                        result = variable;
                        return true;
                    }
                }
                else if (demand)
                {
                    var instantiated = sourceFile.TryInstantiate(m_PathID);
                    if (instantiated is T v2)
                    {
                        result = v2;
                        return true;
                    }
                }
            }
            return false;
        }

        public bool TryGet(out T result) => TryGet(out result, demand: true);

        public bool TryGet<T2>(out T2 result) where T2 : Object
        {
            result = null;
            if (AssetsManager.Concurrent)
            {
                if (TryGetAssetsFile(out var sf) && sf.TryInstantiate(m_PathID) is T2 tv) { result = tv; return true; }
                return false;
            }
            if (TryGetAssetsFile(out var sourceFile))
            {
                if (sourceFile.ObjectsDic.TryGetValue(m_PathID, out var obj))
                {
                    if (obj is T2 variable)
                    {
                        result = variable;
                        return true;
                    }
                }
                else
                {
                    var instantiated = sourceFile.TryInstantiate(m_PathID);
                    if (instantiated is T2 v2)
                    {
                        result = v2;
                        return true;
                    }
                }
            }
            return false;
        }

        public void Set(T m_Object)
        {
            var name = m_Object.assetsFile.fileName;
            if (string.Equals(assetsFile.fileName, name, StringComparison.OrdinalIgnoreCase))
            {
                m_FileID = 0;
            }
            else
            {
                m_FileID = assetsFile.m_Externals.FindIndex(x => string.Equals(x.fileName, name, StringComparison.OrdinalIgnoreCase));
                if (m_FileID == -1)
                {
                    assetsFile.m_Externals.Add(new FileIdentifier
                    {
                        fileName = m_Object.assetsFile.fileName
                    });
                    m_FileID = assetsFile.m_Externals.Count;
                }
                else
                {
                    m_FileID += 1;
                }
            }

            var assetsManager = assetsFile.assetsManager;
            var assetsFileList = assetsManager.assetsFileList;
            var assetsFileIndexCache = assetsManager.assetsFileIndexCache;

            if (!assetsFileIndexCache.TryGetValue(name, out index))
            {
                index = assetsFileList.FindIndex(x => x.fileName.Equals(name, StringComparison.OrdinalIgnoreCase));
                assetsFileIndexCache.Add(name, index);
            }

            m_PathID = m_Object.m_PathID;
        }

        public bool IsNull => m_PathID == 0 || m_FileID < 0;
    }
}
