namespace RustWorldGen.Data;

// usings inside the namespace: they take precedence over global-namespace types of the ported game code (e.g. its Enum, StringPool)
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using AssetStudio;

// TypeTree-driven field reader. Same walk as AssetStudio's TypeTreeHelper.ReadValue, but it
//   • produces Dictionary<string, object> / List<object> (the PrefabComponent contract),
//   • knows each node's declared type, so PPtr fields can be rewritten (node index path / texture key),
//   • adds "path" to every {guid} struct (GameObjectRef / ResourceRef / Texture2DRef …),
//   • resolves [SerializeReference] data (ManagedReferencesRegistry → the file's ref types),
//   • can skip fields cheaply (fixed-size subtrees / primitive arrays are seeked over).
public sealed partial class ServerPrefabSource
{
    /// <summary>Precomputed per-TypeTree tables: subtree end index and fixed byte size (-1 = variable).</summary>
    sealed class TreeInfo
    {
        public List<TypeTreeNode> Nodes;
        public int[] End;
        public int[] Fixed;
    }

    readonly ConditionalWeakTable<TypeTree, TreeInfo> _treeInfo = new();

    TreeInfo Info(TypeTree tt)
    {
        if (_treeInfo.TryGetValue(tt, out var ti)) return ti;
        var nodes = tt.m_Nodes;
        int n = nodes.Count;
        var end = new int[n];
        var fix = new int[n];
        for (int i = n - 1; i >= 0; i--)
        {
            int lvl = nodes[i].m_Level, j = i + 1;
            while (j < n && nodes[j].m_Level > lvl) j = end[j];
            end[i] = j;
        }
        for (int i = 0; i < n; i++)
        {
            var nd = nodes[i];
            bool ok = nd.m_ByteSize >= 0 && nd.m_Type != "string" && nd.m_Type != "TypelessData" && nd.m_Type != "map"
                      && nd.m_Type != "ReferencedObjectData" && nd.m_Type != "ManagedReferencesRegistry";
            for (int k = i + 1; ok && k < end[i]; k++)
                if ((nodes[k].m_MetaFlag & 0x4000) != 0 || nodes[k].m_Type == "Array" || nodes[k].m_ByteSize < 0) ok = false;
            fix[i] = ok ? nd.m_ByteSize : -1;
        }
        ti = new TreeInfo { Nodes = nodes, End = end, Fixed = fix };
        _treeInfo.AddOrUpdate(tt, ti);
        return ti;
    }

    /// <summary>Reads one serialized object with its TypeTree.</summary>
    sealed class FieldReader
    {
        readonly ServerPrefabSource _src;
        readonly SerializedFile _sf;
        readonly ObjectReader _r;
        readonly ConvertContext _ctx;
        public bool Mismatch;

        public FieldReader(ServerPrefabSource src, SerializedFile sf, ObjectInfo info, ConvertContext ctx)
        {
            _src = src; _sf = sf; _ctx = ctx;
            _r = new ObjectReader(sf.reader, sf, info);
        }

        /// <summary>Reads every root field (or only those <paramref name="want"/> accepts; others are skipped;
        /// <paramref name="stopAfter"/> ends the read once that field is read).</summary>
        public Dictionary<string, object> ReadRoot(TypeTree tt, Func<string, bool> want = null, string stopAfter = null)
        {
            var ti = _src.Info(tt);
            _r.Reset();
            var obj = new Dictionary<string, object>(StringComparer.Ordinal);
            bool stopped = false;
            for (int i = 1; i < ti.Nodes.Count; i = ti.End[i])
            {
                string name = ti.Nodes[i].m_Name;
                if (want == null || want(name)) obj[name] = Read(ti, i);
                else Skip(ti, i);
                if (stopAfter != null && name == stopAfter) { stopped = true; break; }
            }
            if (!stopped && want == null && _r.Position - _r.byteStart != _r.byteSize) Mismatch = true;
            return obj;
        }

        void Align(TypeTreeNode n)
        {
            if ((n.m_MetaFlag & 0x4000) != 0) _r.AlignStream();
        }

        object Read(TreeInfo ti, int i)
        {
            var nodes = ti.Nodes;
            var node = nodes[i];
            object value;
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            switch (node.m_Type)
            {
                case "SInt8": value = _r.ReadSByte(); break;
                case "UInt8": value = _r.ReadByte(); break;
                case "char": value = BitConverter.ToChar(_r.ReadBytes(2), 0); break;
                case "short": case "SInt16": value = _r.ReadInt16(); break;
                case "UInt16": case "unsigned short": value = _r.ReadUInt16(); break;
                case "int": case "SInt32": value = _r.ReadInt32(); break;
                case "UInt32": case "unsigned int": case "Type*": value = _r.ReadUInt32(); break;
                case "long long": case "SInt64": value = _r.ReadInt64(); break;
                case "UInt64": case "unsigned long long": case "FileSize": value = _r.ReadUInt64(); break;
                case "float": value = _r.ReadSingle(); break;
                case "double": value = _r.ReadDouble(); break;
                case "bool": value = _r.ReadBoolean(); break;
                case "string": value = _r.ReadAlignedString(); break;
                case "TypelessData":
                    {
                        int size = _r.ReadInt32();
                        value = _r.ReadBytes(size);
                        break;
                    }
                case "map":
                    {
                        // map → Array(i+1) → size(i+2), pair data(i+3) → first(i+4), second(End[i+4])
                        if (i + 1 < nodes.Count && (nodes[i + 1].m_MetaFlag & 0x4000) != 0) align = true;
                        int size = _r.ReadInt32();
                        int first = i + 4, second = ti.End[i + 4];
                        var list = new List<object>(Math.Max(0, Math.Min(size, 4096)));
                        for (int j = 0; j < size; j++)
                        {
                            var pair = new Dictionary<string, object>(2, StringComparer.Ordinal);
                            pair["first"] = Read(ti, first);
                            pair["second"] = Read(ti, second);
                            list.Add(pair);
                        }
                        value = list;
                        break;
                    }
                default:
                    if (i + 1 < ti.End[i] && nodes[i + 1].m_Type == "Array")
                    {
                        if ((nodes[i + 1].m_MetaFlag & 0x4000) != 0) align = true;
                        int size = _r.ReadInt32();
                        int elem = i + 3;
                        var list = new List<object>(Math.Max(0, Math.Min(size, 4096)));
                        for (int j = 0; j < size; j++) list.Add(Read(ti, elem));
                        value = list;
                    }
                    else value = ReadClass(ti, i);
                    break;
            }
            if (align) _r.AlignStream();
            return value;
        }

        object ReadClass(TreeInfo ti, int i)
        {
            var nodes = ti.Nodes;
            var node = nodes[i];
            var obj = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int c = i + 1; c < ti.End[i]; c = ti.End[c])
            {
                var cn = nodes[c];
                if (cn.m_Type == "ReferencedObjectData")
                {
                    obj[cn.m_Name] = ReadReferencedData(obj.TryGetValue("type", out var t) ? t as Dictionary<string, object> : null);
                    Align(cn);
                }
                else obj[cn.m_Name] = Read(ti, c);
            }
            if (node.m_Type.StartsWith("PPtr<", StringComparison.Ordinal)) _src.RewritePPtr(_sf, _ctx, obj);
            else if (obj.Count <= 4 && obj.TryGetValue("guid", out var g) && g is string guid)
                obj["path"] = guid.Length > 0 ? _src.GuidToPath(guid) : null;
            return obj;
        }

        /// <summary>[SerializeReference] payload: layout comes from the file's ref-type table (class/ns/asm).</summary>
        object ReadReferencedData(Dictionary<string, object> type)
        {
            if (type == null || type["class"] is not string cls || cls.Length == 0) return null;
            string ns = type.TryGetValue("ns", out var n) ? n as string ?? "" : "";
            string asm = type.TryGetValue("asm", out var a) ? a as string ?? "" : "";
            var refTypes = _sf.m_RefTypes;
            if (refTypes == null) { Mismatch = true; return null; }
            foreach (var rt in refTypes)
            {
                if (rt.m_KlassName != cls || (rt.m_NameSpace ?? "") != ns || (rt.m_AsmName ?? "") != asm || rt.m_Type == null) continue;
                var ti = _src.Info(rt.m_Type);
                var obj = new Dictionary<string, object>(StringComparer.Ordinal) { ["$type"] = cls };
                for (int c = 1; c < ti.Nodes.Count; c = ti.End[c]) obj[ti.Nodes[c].m_Name] = Read(ti, c);
                return obj;
            }
            Mismatch = true;
            return null;
        }

        void Skip(TreeInfo ti, int i)
        {
            var nodes = ti.Nodes;
            var node = nodes[i];
            int fx = ti.Fixed[i];
            if (fx >= 0) { _r.Position += fx; Align(node); return; }
            bool align = (node.m_MetaFlag & 0x4000) != 0;
            switch (node.m_Type)
            {
                case "string":
                case "TypelessData":
                    {
                        int size = _r.ReadInt32();
                        _r.Position += size;
                        if (node.m_Type == "string") _r.AlignStream();
                        break;
                    }
                case "map":
                    {
                        if ((nodes[i + 1].m_MetaFlag & 0x4000) != 0) align = true;
                        int size = _r.ReadInt32();
                        int first = i + 4, second = ti.End[i + 4];
                        for (int j = 0; j < size; j++) { Skip(ti, first); Skip(ti, second); }
                        break;
                    }
                default:
                    if (i + 1 < ti.End[i] && nodes[i + 1].m_Type == "Array")
                    {
                        if ((nodes[i + 1].m_MetaFlag & 0x4000) != 0) align = true;
                        int size = _r.ReadInt32();
                        int elem = i + 3;
                        int efx = ti.Fixed[elem];
                        if (efx >= 0 && (nodes[elem].m_MetaFlag & 0x4000) == 0) _r.Position += (long)efx * size;
                        else for (int j = 0; j < size; j++) Skip(ti, elem);
                    }
                    else
                    {
                        bool hasRefData = false;   // [SerializeReference] payload: layout not in this tree, read for real
                        for (int c = i + 1; c < ti.End[i]; c = ti.End[c])
                            if (nodes[c].m_Type == "ReferencedObjectData") { hasRefData = true; break; }
                        if (hasRefData) ReadClass(ti, i);
                        else for (int c = i + 1; c < ti.End[i]; c = ti.End[c]) Skip(ti, c);
                    }
                    break;
            }
            if (align) _r.AlignStream();
        }
    }
}
