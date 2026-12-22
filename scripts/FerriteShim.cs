using Godot;
using Ferrite.Content;
using Ferrite.Content.Format;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using AssetStudio;
using ASMGo = AssetStudio.GameObject;
using UTransform = AssetStudio.Transform;
using UObject = AssetStudio.Object;
using ASMMat = AssetStudio.Material;

namespace RustBuild;

// Ferrite shim: cooked prefabs and ScriptableObject .assets as AssetStudio objects, so the tools that read game data the
// Unity way (building / boat planner, sockets, ziplines, tunnels, monument labels, spawn populations, skins …) work on
// Ferrite content unchanged. One virtual SerializedFile holds them; objects are made per asset on first use:
//   GameObject (components, name, active, layer), Transform (local TRS, father, children), MonoBehaviour (MonoScript class
//   name from the ScriptIndex, fields), every other component as VirtualComponent (Unity class id + fields), .mat as the
//   bridged Material. Fields become the TypeTree dictionaries ToType would give: maps → OrderedDictionary, lists → List,
//   vectors → {x,y,z,w} / colours → {r,g,b,a}, numbers as int / float, refs → {m_FileID = 0, m_PathID = shim id}
//   (an external ref resolves lazily to that asset's object), GameObjectRef stays {guid}.
// The placement path keeps its empty stand-in GameObject (FerriteSentinelGo): only tools that ask for data get this graph
// (ResolveDataGo), so nothing is built twice.
public partial class Main
{
    SerializedFile _fShimFile;
    readonly Dictionary<(AssetGuid, long), long> _fShimIds = new();
    readonly Dictionary<long, (AssetGuid guid, long fid)> _fShimKeys = new();
    readonly Dictionary<string, MonoScript> _fShimScripts = new(StringComparer.Ordinal);
    readonly object _fShimLock = new();
    long _fShimNext = 1;
    List<string> _fShimDataKeys;

    SerializedFile FShimFile
    {
        get
        {
            if (_fShimFile != null) return _fShimFile;
            lock (_fShimLock) return _fShimFile ??= new SerializedFile("ferrite-shim", bundles.Manager, FShimResolve);
        }
    }

    long FShimId(AssetGuid g, long fid)
    {
        lock (_fShimLock)
        {
            if (_fShimIds.TryGetValue((g, fid), out long id)) return id;
            id = _fShimNext++;
            _fShimIds[(g, fid)] = id; _fShimKeys[id] = (g, fid);
            return id;
        }
    }

    UObject FShimResolve(long id)
    {
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(id, out key)) return null;
        var f = FShimFile;
        lock (f.Sync) if (f.ObjectsDic.TryGetValue(id, out var have)) return have;
        var a = FShimAssetOf(key.guid);
        if (a == null) return null;
        if (a.Material != null) { lock (f.Sync) f.ObjectsDic[id] = a.Material; return a.Material; }
        int idx = key.fid != 0 && a.ObjByFid.TryGetValue(key.fid, out int ix) ? ix : a.MainIdx;
        if (idx < 0) return null;
        var o = FShimMake(a, idx);
        if (o != null) lock (f.Sync) f.ObjectsDic[id] = o;
        return o;
    }

    /// <summary>A prefab as a full AssetStudio GameObject graph: the Unity bundles' copy, else the Ferrite shim.</summary>
    ASMGo ResolveDataGo(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (FerriteReady && FerriteHasPrefab(path)) return FShimGo(path);
        return bundles?.ResolveGameObject(path);
    }

    /// <summary>The prefab path when <paramref name="go"/> is the root GameObject of a Ferrite prefab in the shim, else null.
    /// The shim carries data only (no meshes): Recurse hands such roots to the Ferrite builder.</summary>
    string FShimPrefabPathOf(ASMGo go)
    {
        if (go == null || _fShimFile == null || go.assetsFile != _fShimFile) return null;
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(go.m_PathID, out key)) return null;
        var a = FShimAssetOf(key.guid);
        return a != null && a.Kind == CookedKind.Prefab && a.MainId == go.m_PathID ? a.Path : null;
    }

    /// <summary>A mesh reference read from shim fields ({m_FileID, m_PathID}) as a Godot mesh (Ferrite RenderMesh), else null.</summary>
    ArrayMesh FShimMesh(SerializedFile sf, long pathId)
    {
        if (pathId == 0 || _fShimFile == null || sf != _fShimFile) return null;
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(pathId, out key)) return null;
        return GetFerriteMesh(key.guid, key.fid);
    }

    ASMGo FShimGo(string path)
    {
        if (!FerriteReady || bundles == null || !_ferrite.TryFindPath(path, out var pack, out int entry)) return null;
        var a = FShimAssetOf(pack.Entries[entry].Id.Guid);
        if (a == null || a.MainIdx < 0) return null;
        return FShimResolve(a.MainId) as ASMGo;
    }

    // BundleIndex hooks: Ferrite ScriptableObject .assets resolve like bundle assets (TryResolve / AllKeys).
    void FShimHook()
    {
        if (bundles == null || !FerriteReady) return;
        bundles.VirtualResolve = FShimTryResolve;
        bundles.VirtualKeys = () =>
        {
            if (_fShimDataKeys == null)
            {
                var keys = new List<string>();
                _ferrite.ForEachEntry((p, i, path, k) =>
                {
                    if (k != CookedKind.Data || !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) return;
                    keys.Add(path[..^6].ToLowerInvariant());
                });
                _fShimDataKeys = keys;
            }
            return _fShimDataKeys;
        };
    }

    bool FShimTryResolve(string path, out SerializedFile sf, out long pathID)
    {
        sf = null; pathID = 0;
        if (!FerriteReady || string.IsNullOrEmpty(path)) return false;
        if (!_ferrite.TryFindPath(path, out var pack, out int entry))
        {
            if (path.Contains('.') || !_ferrite.TryFindPath(path + ".asset", out pack, out entry)) return false;
        }
        var k = pack.Entries[entry].Kind;
        if (k != CookedKind.Data && k != CookedKind.Prefab) return false;
        var a = FShimAssetOf(pack.Entries[entry].Id.Guid);
        if (a == null || a.MainIdx < 0) return false;
        pathID = a.MainId;
        sf = FShimFile;
        return true;
    }

    // ---------------------------------------------------------------- per-asset index + on-demand objects
    sealed class FShimAsset
    {
        public AssetGuid Guid; public string Path; public CookedKind Kind; public ASMMat Material;
        public readonly Dictionary<long, int> ObjByFid = new();
        public long[] Ids; public int[] XfOf; public int MainIdx = -1; public long MainId;
    }
    readonly Dictionary<AssetGuid, FShimAsset> _fShimAssets = new();
    readonly LinkedList<(AssetGuid g, PinnedBlob pin)> _fShimBlobs = new();   // small LRU: objects are made one at a time

    unsafe FShimAsset FShimAssetOf(AssetGuid guid)
    {
        lock (_fShimLock) if (_fShimAssets.TryGetValue(guid, out var c)) return c;
        FShimAsset a = null;
        try
        {
            string path = FerritePathByGuid(guid);
            if (path != null && _ferrite.TryFindPath(path, out var pack, out int entry))
            {
                var kind = pack.Entries[entry].Kind;
                a = new FShimAsset { Guid = guid, Path = path, Kind = kind };
                if (kind == CookedKind.Data && path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) { a.Material = GetFerriteMatRaw(guid); a.MainId = FShimId(guid, 0); }
                else if (kind is CookedKind.Data or CookedKind.Prefab or CookedKind.Scene)
                {
                    var pin = FShimBlob(a);
                    if (pin != null && CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca))
                    {
                        int n = ca.ObjectCount;
                        a.Ids = new long[n]; a.XfOf = new int[n]; Array.Fill(a.XfOf, -1);
                        for (int o = 0; o < n; o++)
                        {
                            var ob = ca.Object(o);
                            a.Ids[o] = FShimId(guid, ob.FileId);
                            a.ObjByFid.TryAdd(ob.FileId, o);
                            if ((ob.Flags & CookedObjectFlags.GameObject) != 0)
                            {
                                foreach (int co in ca.ComponentsOf(o)) if ((ca.Object(co).Flags & CookedObjectFlags.Transform) != 0) { a.XfOf[o] = co; break; }
                                if (a.MainIdx < 0 && ob.Parent < 0) a.MainIdx = o;
                            }
                        }
                        if (a.MainIdx < 0) for (int o = 0; o < n && a.MainIdx < 0; o++) if (ca.Object(o).Owner < 0) a.MainIdx = o;
                        if (a.MainIdx < 0 && n > 0) a.MainIdx = 0;
                        if (a.MainIdx >= 0) a.MainId = a.Ids[a.MainIdx];
                    }
                }
            }
        }
        catch (Exception ex) { GD.PrintErr($"[ferrite-shim] {guid}: {ex.Message}"); a = null; }
        lock (_fShimLock) _fShimAssets[guid] = a;
        return a;
    }

    PinnedBlob FShimBlob(FShimAsset a)
    {
        lock (_fShimLock)
        {
            for (var nd = _fShimBlobs.First; nd != null; nd = nd.Next)
                if (nd.Value.g.Equals(a.Guid)) { _fShimBlobs.Remove(nd); _fShimBlobs.AddFirst(nd); return nd.Value.pin; }
        }
        var pin = OfFPin(a.Path);
        if (pin == null) return null;
        lock (_fShimLock)
        {
            _fShimBlobs.AddFirst((a.Guid, pin));
            while (_fShimBlobs.Count > 8) { var last = _fShimBlobs.Last; _fShimBlobs.RemoveLast(); last.Value.pin.Dispose(); }
        }
        return pin;
    }

    unsafe UObject FShimMake(FShimAsset a, int o)
    {
        var pin = FShimBlob(a);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca) || o >= ca.ObjectCount) return null;
        var file = FShimFile;
        var ids = a.Ids;
        var ob = ca.Object(o);
        var fields = ca.FieldsOf(o);
        var guid = a.Guid;
        try
        {
            if ((ob.Flags & CookedObjectFlags.GameObject) != 0)
            {
                var go = new ASMGo(FerriteText(ca, fields, "m_Name"u8) ?? "", ids[o]) { assetsFile = file };
                var comps = ca.ComponentsOf(o);
                go.m_Components = new PPtr<Component>[comps.Length];
                for (int c = 0; c < comps.Length; c++) go.m_Components[c] = new PPtr<Component>(0, ids[comps[c]], file);
                go.m_IsActive = FerriteFieldBool(ca, fields, "m_IsActive"u8, true);
                if (FerriteFieldInt(fields, "m_Layer"u8, out int layer)) go.m_Layer = layer;
                if (FerriteFieldInt(fields, "m_Tag"u8, out int tag)) go.m_Tag = (ushort)tag;
                return go;
            }
            if ((ob.Flags & CookedObjectFlags.Transform) != 0 && ob.ClassId is ClTransform or ClRectTransform)
            {
                var t = FShimNew<UTransform>(ids[o], (ClassIDType)ob.ClassId);
                Godot.Vector3 pos = Godot.Vector3.Zero, scl = Godot.Vector3.One; Godot.Quaternion q = Godot.Quaternion.Identity;
                if (fields.TryGet("m_LocalPosition"u8, out var pv)) FerriteVec3(pv, out pos);
                if (fields.TryGet("m_LocalRotation"u8, out var rv)) FerriteQuat(rv, out q);
                if (fields.TryGet("m_LocalScale"u8, out var sv)) FerriteVec3(sv, out scl);
                t.m_LocalPosition = new AssetStudio.Vector3(pos.X, pos.Y, pos.Z);
                t.m_LocalRotation = new AssetStudio.Quaternion(q.X, q.Y, q.Z, q.W);
                t.m_LocalScale = new AssetStudio.Vector3(scl.X, scl.Y, scl.Z);
                int owner = ob.Owner;
                t.m_GameObject = new PPtr<ASMGo>(0, owner >= 0 ? ids[owner] : 0, file);
                var ch = new List<PPtr<UTransform>>();
                if (owner >= 0) foreach (int k in ca.ChildrenOf(owner)) if (a.XfOf[k] >= 0) ch.Add(new PPtr<UTransform>(0, ids[a.XfOf[k]], file));
                t.m_Children = ch.ToArray();
                int parentGo = owner >= 0 ? ca.Object(owner).Parent : -1;
                t.m_Father = new PPtr<UTransform>(0, parentGo >= 0 && a.XfOf[parentGo] >= 0 ? ids[a.XfOf[parentGo]] : 0, file);
                return t;
            }
            if (ob.ClassId == ClMonoBehaviour)
            {
                var si = FerriteSiView(); bool siOk = _ferriteSi != null && si.IsValid;
                var mb = FShimNew<MonoBehaviour>(ids[o], ClassIDType.MonoBehaviour);
                string cls = FerriteClassAt(ca, o, si, siOk) ?? "";
                mb.m_Script = new PPtr<MonoScript>(0, FShimScriptId(cls), file);
                mb.m_Name = FerriteText(ca, fields, "m_Name"u8) ?? "";
                mb.m_Enabled = (byte)(FerriteFieldBool(ca, fields, "m_Enabled"u8, true) ? 1 : 0);
                mb.m_GameObject = new PPtr<ASMGo>(0, ob.Owner >= 0 ? ids[ob.Owner] : 0, file);
                mb.VirtualFill = _fShimFill ??= FShimFill;
                return mb;
            }
            if (ob.ClassId == ClAnimator) return FShimAnimator(fields, ids[o], ob.Owner >= 0 ? ids[ob.Owner] : 0);   // FerritePlay.cs: doors
            var vc = FShimNew<VirtualComponent>(ids[o], (ClassIDType)ob.ClassId);
            vc.m_GameObject = new PPtr<ASMGo>(0, ob.Owner >= 0 ? ids[ob.Owner] : 0, file);
            vc.VirtualFill = _fShimFill ??= FShimFill;
            return vc;
        }
        catch (Exception ex) { GD.PrintErr($"[ferrite-shim] {a.Path} #{o}: {ex.Message}"); return null; }
    }

    Func<UObject, OrderedDictionary> _fShimFill;

    // Fields of a shim object, converted on first ToType (most walkers only look at classes and transforms).
    unsafe OrderedDictionary FShimFill(UObject o)
    {
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(o.m_PathID, out key)) return new OrderedDictionary();
        var a = FShimAssetOf(key.guid);
        if (a == null || !a.ObjByFid.TryGetValue(key.fid, out int idx)) return new OrderedDictionary();
        var pin = FShimBlob(a);
        if (pin == null || !CookedAsset.TryOpen(pin.Pointer, pin.Length, out CookedAsset ca) || idx >= ca.ObjectCount) return new OrderedDictionary();
        return FShimFields(ca, ca.FieldsOf(idx), a.Guid);
    }

    T FShimNew<T>(long id, ClassIDType type) where T : UObject
    {
        var o = (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
        o.assetsFile = FShimFile; o.m_PathID = id; o.type = type; o.version = new[] { 2022, 3, 0, 0 };
        return o;
    }

    long FShimScriptId(string cls)
    {
        lock (_fShimLock)
        {
            if (!_fShimScripts.TryGetValue(cls, out var ms))
            {
                var key = (new AssetGuid(0xFE11u, (ulong)(uint)cls.GetHashCode()), (long)_fShimScripts.Count + 1);
                long id = _fShimNext++;
                _fShimIds[key] = id; _fShimKeys[id] = key;
                ms = FShimNew<MonoScript>(id, ClassIDType.MonoScript);
                int dot = cls.LastIndexOf('.');
                ms.m_ClassName = dot >= 0 ? cls[(dot + 1)..] : cls; ms.m_Namespace = dot >= 0 ? cls[..dot] : ""; ms.m_AssemblyName = "Assembly-CSharp.dll"; ms.m_Name = ms.m_ClassName;
                _fShimScripts[cls] = ms;
                lock (FShimFile.Sync) FShimFile.ObjectsDic[id] = ms;
            }
            return ms.m_PathID;
        }
    }

    // ---------------------------------------------------------------- field conversion (TypeTree shapes)
    OrderedDictionary FShimFields(CookedAsset ca, CookedBlock b, AssetGuid self)
    {
        var d = new OrderedDictionary(b.Count);
        for (int i = 0; i < b.Count; i++)
        {
            string key = Encoding.UTF8.GetString(b.KeyAt(i));
            if (!d.Contains(key)) d[key] = FShimValue(ca, b[i], self, 0);
        }
        return d;
    }

    object FShimValue(CookedAsset ca, CookedValueRef v, AssetGuid self, int depth)
    {
        if (depth > 32) return null;
        switch (v.Kind)
        {
            case CookedValueKind.Null: return null;
            case CookedValueKind.NullRef: return FShimPPtr(0);
            case CookedValueKind.LocalRef:
            {
                int lo = v.LocalObject;
                if (lo >= 0 && lo < ca.ObjectCount) return FShimPPtr(FShimId(self, ca.Object(lo).FileId));
                return v.TryGetReference(out long lf, out _, out _) ? FShimPPtr(FShimId(self, lf)) : FShimPPtr(0);
            }
            case CookedValueKind.Ref:
            {
                if (!v.TryGetReference(out long fid, out var g, out _)) return FShimPPtr(0);
                if (g.IsEmpty) return FShimPPtr(FShimId(self, fid));
                return FShimPPtr(FShimId(g, fid));
            }
            case CookedValueKind.String:
            {
                if (CookedNumbers.IsNumber(v.Form))
                {
                    if (v.Form == CookedValueForm.Int32) return v.Record.B;
                    if (v.Form == CookedValueForm.UInt32) return (long)(uint)v.Record.B;
                    return CookedNumbers.Single(in v.Record);
                }
                return v.TryGetText(out var t) ? Encoding.UTF8.GetString(t) : "";
            }
            case CookedValueKind.Map:
            case CookedValueKind.List:
            {
                if (!v.TryGetBlock(out var blk)) return null;
                if (v.Form is CookedValueForm.Vector2 or CookedValueForm.Vector3 or CookedValueForm.Vector4 or CookedValueForm.Color)
                {
                    string[] names = v.Form == CookedValueForm.Color ? new[] { "r", "g", "b", "a" } : new[] { "x", "y", "z", "w" };
                    var vd = new OrderedDictionary();
                    for (int i = 0; i < blk.Count && i < 4; i++) vd[names[i]] = CookedNumbers.IsNumber(blk[i].Form) ? CookedNumbers.Single(in blk.ValueAt(i)) : 0f;
                    return vd;
                }
                if (v.Kind == CookedValueKind.Map)
                {
                    var md = new OrderedDictionary(blk.Count);
                    for (int i = 0; i < blk.Count; i++)
                    {
                        string key = Encoding.UTF8.GetString(blk.KeyAt(i));
                        if (!md.Contains(key)) md[key] = FShimValue(ca, blk[i], self, depth + 1);
                    }
                    return md;
                }
                var l = new List<object>(blk.Count);
                for (int i = 0; i < blk.Count; i++) l.Add(FShimValue(ca, blk[i], self, depth + 1));
                return l;
            }
        }
        return null;
    }

    /// <summary>A shim PPtr dictionary that points at a texture / sprite → its picture, upright (UI icons).</summary>
    Image FShimRefImage(System.Collections.IDictionary pp, int size)
    {
        if (pp == null || !pp.Contains("m_PathID")) return null;
        long id = Convert.ToInt64(pp["m_PathID"]);
        (AssetGuid guid, long fid) key;
        lock (_fShimLock) if (!_fShimKeys.TryGetValue(id, out key)) return null;
        var img = FerriteSmallImage(key.guid, size);
        img?.FlipY();   // cooked rows run bottom-up
        return img;
    }

    static OrderedDictionary FShimPPtr(long id) => new() { ["m_FileID"] = 0, ["m_PathID"] = id };
}
