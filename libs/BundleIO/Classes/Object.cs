using System.Collections.Specialized;

namespace AssetStudio
{
    public class Object
    {
        public SerializedFile assetsFile;
        public ObjectReader reader;
        public long m_PathID;
        public int[] version;
        protected BuildType buildType;
        public BuildTarget platform;
        public ClassIDType type;
        public SerializedType serializedType;
        public uint byteSize;

        /// <summary>An object not read from any file (stand-ins such as RustBuild's imported 3D models).</summary>
        protected Object() { }

        public Object(ObjectReader reader)
        {
            this.reader = reader;
            reader.Reset();
            assetsFile = reader.assetsFile;
            type = reader.type;
            m_PathID = reader.m_PathID;
            version = reader.version;
            buildType = reader.buildType;
            platform = reader.platform;
            serializedType = reader.serializedType;
            byteSize = reader.byteSize;

            if (platform == BuildTarget.NoTarget)
            {
                var m_ObjectHideFlags = reader.ReadUInt32();
            }
        }

        public string Dump()
        {
            if (serializedType?.m_Type != null)
            {
                return TypeTreeHelper.ReadTypeString(serializedType.m_Type, reader);
            }
            return null;
        }

        public string Dump(TypeTree m_Type)
        {
            if (m_Type != null)
            {
                return TypeTreeHelper.ReadTypeString(m_Type, reader);
            }
            return null;
        }

        /// <summary>Fields of an object not read from a file (RustBuild's Ferrite shim): returned by ToType as they are.</summary>
        public OrderedDictionary VirtualFields;
        /// <summary>Makes <see cref="VirtualFields"/> on the first ToType (the shim converts fields only when read).</summary>
        public System.Func<Object, OrderedDictionary> VirtualFill;

        public OrderedDictionary ToType()
        {
            if (VirtualFields != null || VirtualFill != null) return VirtualFields ??= VirtualFill(this);
            if (serializedType?.m_Type != null)
            {
                if (AssetsManager.Concurrent) lock (assetsFile.Sync) return TypeTreeHelper.ReadType(serializedType.m_Type, reader);   // reader shares the file stream
                return TypeTreeHelper.ReadType(serializedType.m_Type, reader);
            }
            return null;
        }

        public OrderedDictionary ToType(TypeTree m_Type)
        {
            if (VirtualFields != null || VirtualFill != null) return VirtualFields ??= VirtualFill(this);
            if (m_Type != null)
            {
                if (AssetsManager.Concurrent) lock (assetsFile.Sync) return TypeTreeHelper.ReadType(m_Type, reader);
                return TypeTreeHelper.ReadType(m_Type, reader);
            }
            return null;
        }

        public byte[] GetRawData()
        {
            if (AssetsManager.Concurrent) lock (assetsFile.Sync) { reader.Reset(); return reader.ReadBytes((int)byteSize); }
            reader.Reset();
            return reader.ReadBytes((int)byteSize);
        }
    }
}
