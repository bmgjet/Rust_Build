using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main
{
    // ---- load / save ----
    static readonly XNamespace XsiNs = "http://www.w3.org/2001/XMLSchema-instance";
    static bool IsXsiNil(XElement e) => e.Attribute(XsiNs + "nil")?.Value == "true";
    static int XI(XElement e, string n, int def) => int.TryParse(e.Element(n)?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;
    static bool XB(XElement e, string n) => e.Element(n)?.Value == "true";

    void LoadIOData(WorldData w)
    {
        _ioMapData = null; _io.Clear(); _ioDirty = false; _wireSource = -1; _wireSlot = -1;
        foreach (var m in w.maps)
        {
            if (m.data == null) continue;
            string id = BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
            if (id != "ioentitydata") continue;
            XDocument doc;
            try { doc = XDocument.Parse(System.Text.Encoding.UTF8.GetString(m.data)); } catch { continue; }
            foreach (var e in doc.Root?.Element("entities")?.Elements("SerializedIOEntity") ?? Enumerable.Empty<XElement>())
            {
                var pos = e.Element("position");
                var rec = new IOEntityRec
                {
                    fullPath = e.Element("fullPath")?.Value ?? "",
                    ux = ParseF(pos?.Element("x")?.Value), uy = ParseF(pos?.Element("y")?.Value), uz = ParseF(pos?.Element("z")?.Value),
                    rcIdentifier = e.Element("rcIdentifier")?.Value ?? "",
                    accessLevel = XI(e, "accessLevel", 0), doorEffect = XI(e, "doorEffect", -1), timerLength = ParseF(e.Element("timerLength")?.Value),
                    frequency = XI(e, "frequency", 0), unlimitedAmmo = XB(e, "unlimitedAmmo"), peaceKeeper = XB(e, "peaceKeeper"),
                    autoTurretWeapon = e.Element("autoTurretWeapon")?.Value ?? "", branchAmount = XI(e, "branchAmount", 0),
                    targetCounterNumber = XI(e, "targetCounterNumber", 0), counterPassthrough = XB(e, "counterPassthrough"),
                    floors = XI(e, "floors", 1), phoneName = e.Element("phoneName")?.Value ?? "",
                    pressPowerTime = ParseF(e.Element("rbPressPowerTime")?.Value), pressPowerAmount = XI(e, "rbPressPowerAmount", 0), bookmarks = e.Element("rbBookmarks")?.Value ?? "",
                    isStatic = e.Element("rbStatic") == null ? -1 : XB(e, "rbStatic") ? 1 : 0, door = e.Element("rbDoor")?.Value ?? "",
                };
                foreach (var c in e.Element("inputs")?.Elements("SerializedConnectionData") ?? Enumerable.Empty<XElement>()) rec.inputs.Add(IsXsiNil(c) ? null : ParseIOConn(c));
                foreach (var c in e.Element("outputs")?.Elements("SerializedConnectionData") ?? Enumerable.Empty<XElement>()) rec.outputs.Add(IsXsiNil(c) ? null : ParseIOConn(c));
                _io.Add(rec);
            }
            _ioMapData = m;
            // CardReaderLevels.cs: card reader levels of a Rust Build map saved before 0.19 were Rust's own 1..3
            bool marked = (string)doc.Root?.Attribute(IoAccessMarker) == "0";
            bool rbData = FindExtBlob(w, _loadedPrefabCount) != null || FindExtBlob(w, w.prefabs.Count) != null;
            if (IoLevelsOneBased(_io.Select(r => (IoIsCardReader(r.fullPath), r.accessLevel)), marked, rbData))
            {
                int cv = IoLevelsConvert(_io);
                _ioDirty = true;
                GD.Print($"[io] card reader levels: an older Rust Build save (1 green … 3 red); {cv} card reader(s) read as 0 green … 2 red. Saving the map stores them the new way.");
                Notify($"This map was saved by an older Rust Build, which saved card reader levels one too high for servers. {cv} card reader(s) were read correctly; save the map to fix the file.", LogNotice);
            }
            GD.Print($"[io] loaded {_io.Count} entity(ies)");
            break;
        }
        // prefabs are placed after this runs; BuildWorldAsync calls LinkIO + RebuildIOVisuals once they exist
        RefreshIOPanel();
    }
    static IOConn ParseIOConn(XElement c)
    {
        var p = c.Element("position");
        return new IOConn
        {
            fullPath = c.Element("fullPath")?.Value ?? "",
            x = ParseF(p?.Element("x")?.Value), y = ParseF(p?.Element("y")?.Value), z = ParseF(p?.Element("z")?.Value),
            input = c.Element("input")?.Value == "true",
            connectedTo = (int)ParseF(c.Element("connectedTo")?.Value),
            type = (int)ParseF(c.Element("type")?.Value),
        };
    }
    static XElement IOVecElt(string name, float x, float y, float z)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return new XElement(name, new XElement("x", x.ToString(ci)), new XElement("y", y.ToString(ci)), new XElement("z", z.ToString(ci)));
    }
    static XElement IOConnElt(IOConn c)
    {
        if (c == null) return new XElement("SerializedConnectionData", new XAttribute(XsiNs + "nil", "true"));
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return new XElement("SerializedConnectionData",
            new XElement("fullPath", c.fullPath ?? ""),
            IOVecElt("position", c.x, c.y, c.z),
            new XElement("input", c.input ? "true" : "false"),
            new XElement("connectedTo", c.connectedTo.ToString(ci)),
            new XElement("type", c.type.ToString(ci)));
    }
    byte[] BuildIOXml()
    {
        SyncIOPositions();
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        // records whose prefab was deleted are dropped, and connections that pointed at them are cleared
        var dead = _io.Where(r => !RecLive(r)).ToList();
        bool PointsAtDead(IOConn c) => c != null && dead.Any(d => d.fullPath == c.fullPath && d.ux == c.x && d.uy == c.y && d.uz == c.z);
        var root = new XElement("SerializedIOData",
            new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
            new XAttribute(XNamespace.Xmlns + "xsi", XsiNs.NamespaceName),
            new XAttribute(IoAccessMarker, "0"));   // CardReaderLevels.cs: card reader levels are 0-based (0 green … 2 red)
        var ents = new XElement("entities");
        foreach (var e in _io)
        {
            if (!RecLive(e)) continue;
            var inputsEl = new XElement("inputs");
            foreach (var c in e.inputs) inputsEl.Add(IOConnElt(PointsAtDead(c) ? null : c));
            var outputsEl = new XElement("outputs");
            foreach (var c in e.outputs) outputsEl.Add(IOConnElt(PointsAtDead(c) ? null : c));
            ents.Add(new XElement("SerializedIOEntity",
                new XElement("fullPath", e.fullPath ?? ""),
                IOVecElt("position", e.ux, e.uy, e.uz),
                inputsEl, outputsEl,
                new XElement("accessLevel", e.accessLevel.ToString(ci)),
                new XElement("doorEffect", e.doorEffect.ToString(ci)),
                new XElement("timerLength", e.timerLength.ToString(ci)),
                new XElement("frequency", e.frequency.ToString(ci)),
                new XElement("unlimitedAmmo", e.unlimitedAmmo ? "true" : "false"),
                new XElement("peaceKeeper", e.peaceKeeper ? "true" : "false"),
                new XElement("autoTurretWeapon", e.autoTurretWeapon ?? ""),
                new XElement("branchAmount", e.branchAmount.ToString(ci)),
                new XElement("targetCounterNumber", e.targetCounterNumber.ToString(ci)),
                new XElement("rcIdentifier", e.rcIdentifier ?? ""),
                new XElement("counterPassthrough", e.counterPassthrough ? "true" : "false"),
                new XElement("floors", e.floors.ToString(ci)),
                new XElement("phoneName", e.phoneName ?? ""),
                e.pressPowerTime > 0f ? new XElement("rbPressPowerTime", e.pressPowerTime.ToString(ci)) : null,
                e.pressPowerAmount > 0 ? new XElement("rbPressPowerAmount", e.pressPowerAmount.ToString(ci)) : null,
                string.IsNullOrWhiteSpace(e.bookmarks) ? null : new XElement("rbBookmarks", e.bookmarks),
                e.isStatic >= 0 ? new XElement("rbStatic", e.isStatic == 1 ? "true" : "false") : null,
                string.IsNullOrEmpty(e.door) ? null : new XElement("rbDoor", e.door)));
        }
        root.Add(ents);
        var doc = new XDocument(new XDeclaration("1.0", null, null), root);
        var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = true, IndentChars = "  ", CloseOutput = false };
        using var ms = new System.IO.MemoryStream();
        using (var xw = System.Xml.XmlWriter.Create(ms, settings)) doc.Save(xw);
        return ms.ToArray();
    }

    string IoNameOf(IOEntityRec rec)
    {
        int ix = Array.FindIndex(IoTypePaths, p => p == rec.fullPath);
        return ix >= 0 ? IoTypeNames[ix] : System.IO.Path.GetFileNameWithoutExtension(rec.fullPath ?? "");
    }

    // ---- visuals: wires (sagging tubes from output handle to input handle), slot handles, orphan markers ----
    void EnsureIORoots()
    {
        if (_ioMarkerRoot == null) { _ioMarkerRoot = new Node3D { Name = "IOMarkers" }; world.AddChild(_ioMarkerRoot); }
        if (_ioLineRoot == null) { _ioLineRoot = new Node3D { Name = "IOLines" }; world.AddChild(_ioLineRoot); _ioLineRoot.Visible = _ioConnectionsVisible; }
    }
    void RebuildIOVisuals() { RebuildIOMarkers(); RebuildIOLines(); RebuildIOHandles(); }

    // Orange boxes only for records whose prefab could not be found (so they can still be picked/edited).
    void RebuildIOMarkers()
    {
        _ioMarkers.Clear(); _ioMarkerRec.Clear();
        if (_ioMarkerRoot != null) { _ioMarkerRoot.QueueFree(); _ioMarkerRoot = null; }
        if (_io.Count == 0) return;
        EnsureIORoots();
        var mat = new StandardMaterial3D { AlbedoColor = new Color(1f, 0.55f, 0.1f), EmissionEnabled = true, Emission = new Color(1f, 0.55f, 0.1f) };
        for (int i = 0; i < _io.Count; i++)
        {
            var e = _io[i];
            if (e.Inst != null) continue;
            var mi = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.8f, 0.8f, 0.8f) }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            _ioMarkerRoot.AddChild(mi);
            mi.GlobalPosition = new Vector3(e.ux, e.uy + 0.4f, -e.uz);
            _ioMarkers.Add(mi); _ioMarkerRec.Add(i);
        }
    }

    Vector3 SlotWorld(IOEntityRec r, bool input, int slot)
    {
        var def = GetIODef(r.fullPath);
        IOEnsureLayout(def, r.Inst);   // static/puzzle IO prefabs ship without handle positions (IOEdit.cs)
        var list = def == null ? null : (input ? def.Inputs : def.Outputs);
        Vector3 local = list != null && slot >= 0 && slot < list.Count ? list[slot].Handle : Vector3.Zero;
        if (local.LengthSquared() < 1e-6f) local = new Vector3(0f, 0.5f, 0f);   // prefab without handle data
        if (IOInTree(r.Inst)) return r.Inst.Node.GlobalTransform * local;
        return new Vector3(r.ux, r.uy, -r.uz) + local;
    }

    void RebuildIOLines()
    {
        _ioDrawnLines = 0;
        if (_ioLineRoot != null) { _ioLineRoot.QueueFree(); _ioLineRoot = null; }
        SyncIOPositions();
        _ioVisWires = null;   // IOWireLook.cs
        int sel = _ioSelectedOnly ? IOSelected : -1;
        if (_ioSelectedOnly && sel < 0) return;
        var verts = new List<Vector3>(); var norms = new List<Vector3>(); var cols = new List<Color>(); var idx = new List<int>();
        for (int i = 0; i < _io.Count; i++)
        {
            var e = _io[i];
            if (!RecLive(e)) continue;
            for (int s = 0; s < e.outputs.Count; s++)
            {
                var c = e.outputs[s];
                if (c == null || (_ioDrag && i == _ioDragSrc && s == _ioDragSlot)) continue;   // wire being re-routed is drawn by the drag
                int ti = FindRecAt(c.fullPath, c.x, c.y, c.z);
                if (ti >= 0 && !RecLive(_io[ti])) continue;
                if (sel >= 0 && i != sel && ti != sel) continue;
                var a = SlotWorld(e, false, s);
                var b = ti >= 0 ? SlotWorld(_io[ti], true, c.connectedTo) : new Vector3(c.x, c.y + 0.5f, -c.z);
                IOAddLine(verts, norms, cols, idx, a, b, IOTypeColor(c.type));   // IOWireLook.cs: thin sagging cable
                _ioDrawnLines++;
            }
        }
        if (verts.Count == 0) return;
        EnsureIORoots();
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arr[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arr[(int)Mesh.ArrayType.Color] = cols.ToArray();
        arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh();
        am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        _ioLineRoot.AddChild(new MeshInstance3D
        {
            Name = "Wires",
            Mesh = am,
            MaterialOverride = IOLineMaterial(false),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
    }

    // Catenary-ish sagging cable as a thin 6-sided tube.
    static void AddWireTube(List<Vector3> v, List<Vector3> n, List<Color> col, List<int> idx, Vector3 a, Vector3 b, Color c)
    {
        const int Segs = 18, Sides = 6;
        const float R = 0.025f;
        float len = a.DistanceTo(b);
        float sag = 0.06f * len + 0.08f;
        int baseV = v.Count;
        for (int i = 0; i <= Segs; i++)
        {
            float t = i / (float)Segs;
            var p = a.Lerp(b, t) + Vector3.Down * (sag * 4f * t * (1f - t));
            float t2 = Mathf.Min(1f, t + 1f / Segs), t1 = Mathf.Max(0f, t - 1f / Segs);
            var p2 = a.Lerp(b, t2) + Vector3.Down * (sag * 4f * t2 * (1f - t2));
            var p1 = a.Lerp(b, t1) + Vector3.Down * (sag * 4f * t1 * (1f - t1));
            var dir = (p2 - p1).Normalized();
            if (dir.LengthSquared() < 1e-6f) dir = Vector3.Forward;
            var side = dir.Cross(Vector3.Up);
            if (side.LengthSquared() < 1e-6f) side = dir.Cross(Vector3.Right);
            side = side.Normalized();
            var up = side.Cross(dir).Normalized();
            for (int k = 0; k < Sides; k++)
            {
                float ang = Mathf.Tau * k / Sides;
                var off = side * Mathf.Cos(ang) + up * Mathf.Sin(ang);
                v.Add(p + off * R); n.Add(off); col.Add(c);
            }
        }
        for (int i = 0; i < Segs; i++)
            for (int k = 0; k < Sides; k++)
            {
                int k2 = (k + 1) % Sides;
                int r0 = baseV + i * Sides, r1 = r0 + Sides;
                idx.Add(r0 + k); idx.Add(r1 + k); idx.Add(r1 + k2);
                idx.Add(r0 + k); idx.Add(r1 + k2); idx.Add(r0 + k2);
            }
    }

    // Slot handles of the selected entity: green spheres = inputs, orange = outputs, with their names.
    void RebuildIOHandles() => RebuildIOHandlesEx();
    void RebuildIOHandlesOld()
    {
        if (_ioHandleRoot != null) { _ioHandleRoot.QueueFree(); _ioHandleRoot = null; }
        int sel = IOSelected;
        if (!_ioMode || sel < 0) return;
        var r = _io[sel];
        var def = GetIODef(r.fullPath);
        if (def == null) return;
        _ioHandleRoot = new Node3D { Name = "IOHandles" };
        world.AddChild(_ioHandleRoot);
        void Add(bool input, int i, IOSlotDef s)
        {
            var conn = (input ? r.inputs : r.outputs);
            bool used = i < conn.Count && conn[i] != null;
            var col = input ? new Color(0.3f, 1f, 0.4f) : new Color(1f, 0.6f, 0.2f);
            var mi = new MeshInstance3D
            {
                Mesh = new SphereMesh { Radius = 0.07f, Height = 0.14f },
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = used ? col : col.Darkened(0.5f), NoDepthTest = true },
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            _ioHandleRoot.AddChild(mi);
            mi.GlobalPosition = SlotWorld(r, input, i);
            var lbl = new Label3D { Text = $"{(input ? "in" : "out")}{i} {s.Name}", FontSize = 28, PixelSize = 0.004f, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true, Modulate = col, OutlineSize = 6 };
            _ioHandleRoot.AddChild(lbl);
            lbl.GlobalPosition = mi.GlobalPosition + new Vector3(0, 0.15f, 0);
        }
        for (int i = 0; i < def.Inputs.Count; i++) Add(true, i, def.Inputs[i]);
        for (int i = 0; i < def.Outputs.Count; i++) Add(false, i, def.Outputs[i]);
    }

    // ---- picking / editing ----
    // IO record under the cursor: a placed IO-capable prefab (record created on demand) or an orphan marker.
    int PickIO(Vector2 mouse)
    {
        if (_cam == null) return -1;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        float best = float.MaxValue; int bi = -1;
        for (int i = 0; i < _ioMarkers.Count; i++)
        {
            var mi = _ioMarkers[i];
            if (!GodotObject.IsInstanceValid(mi) || !mi.IsInsideTree()) continue;
            var box = new GAABB(mi.GlobalPosition - new Vector3(0.6f, 0.6f, 0.6f), new Vector3(1.2f, 1.2f, 1.2f));
            if (RayAabb(o, d, box, out float t) && t > 0 && t < best) { best = t; bi = _ioMarkerRec[i]; }
        }
        foreach (var (ins, t) in PickAll(mouse))
        {
            if (t >= best) break;
            if (GetIODef(InstPath(ins)) == null) continue;
            return EnsureRec(ins);
        }
        return bi;
    }

    void SelectIO(int ix)
    {
        if (_ioPanel == null) BuildIOPanel();
        RefreshIOPanel();
        if (_ioEditI != null && ix >= 0 && ix < _io.Count) _ioEditI.Selected = ix;
        RefreshIOPanel();
        RebuildIOLines(); RebuildIOHandles();
        if (_ioPanel != null) _ioPanel.Visible = true;
    }

    void PlaceIO(Vector3 hit)
    {
        string path = IoTypePaths[_ioType];
        var go = bundles.ResolveGameObject(path);
        if (go == null) { GD.Print($"[io] cannot resolve {path}"); return; }
        hit += Vector3.Up * HangLift(path);   // TopPivotItems.cs: hanging lights / IO parts below the pivot stay above the ground
        var node = PlacePrefab(go, path, hit, Mathf.RadToDeg(_yaw));
        if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); GD.Print($"[io] {path} produced no mesh"); return; }
        world.AddChild(node);
        var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
        instances.Add(ins); _newPlacements.Add(path);
        Push(new PlaceOp(this, ins, world));
        int ix = EnsureRec(ins);
        SelectIO(ix);
        GD.Print($"[io] placed {IoTypeNames[_ioType]} at Unity ({hit.X:F1},{hit.Y:F1},{-hit.Z:F1}) rec=#{ix} total={_io.Count}");
    }
    void PlaceIOAtScreen(Vector2 mouse)
    {
        if (_cam == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[io] no terrain under cursor"); return; }
        PlaceIO(hit);
    }
    void PlaceIOAtWorld(float x, float z) { float y = SampleTerrain(x, z); PlaceIO(new Vector3(x, y, z)); }

    // Clear one slot and the back-reference stored on the other entity.
    void ClearIOSlot(int i, bool input, int slot)
    {
        var r = _io[i];
        var list = input ? r.inputs : r.outputs;
        if (slot < 0 || slot >= list.Count || list[slot] == null) return;
        var c = list[slot];
        list[slot] = null;
        int o = FindRecAt(c.fullPath, c.x, c.y, c.z);
        if (o < 0) return;
        var back = input ? _io[o].outputs : _io[o].inputs;
        int k = c.connectedTo;
        if (k >= 0 && k < back.Count && back[k] != null && back[k].fullPath == r.fullPath && back[k].x == r.ux && back[k].y == r.uy && back[k].z == r.uz)
            back[k] = null;
    }

    // Connect output slot `outSlot` of record `from` to input slot `inSlot` of record `to`.
    bool WireSlots(int from, int outSlot, int to, int inSlot)
    {
        if (from < 0 || to < 0 || from >= _io.Count || to >= _io.Count || from == to) return false;
        var before = _io.Select(x => x.Clone()).ToList();
        var a = _io[from]; var b = _io[to];
        var ad = GetIODef(a.fullPath); var bd = GetIODef(b.fullPath);
        EnsureSlotCount(a, ad); EnsureSlotCount(b, bd);
        if (outSlot < 0 || outSlot >= a.outputs.Count || inSlot < 0 || inSlot >= b.inputs.Count) return false;
        ClearIOSlot(from, false, outSlot);
        ClearIOSlot(to, true, inSlot);
        int type = bd != null && inSlot < bd.Inputs.Count ? bd.Inputs[inSlot].Type : (ad != null && outSlot < ad.Outputs.Count ? ad.Outputs[outSlot].Type : 0);
        a.outputs[outSlot] = new IOConn { fullPath = b.fullPath, x = b.ux, y = b.uy, z = b.uz, input = false, connectedTo = inSlot, type = type };
        b.inputs[inSlot] = new IOConn { fullPath = a.fullPath, x = a.ux, y = a.uy, z = a.uz, input = true, connectedTo = outSlot, type = type };
        _ioDirty = true;
        RebuildIOVisuals(); RefreshIOPanel();
        Push(new EntityOp<IOEntityRec>("io wire", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        GD.Print($"[io] wired #{from} {IoNameOf(a)} out{outSlot} -> #{to} {IoNameOf(b)} in{inSlot} ({IOTypeName(type)})");
        return true;
    }
    // Legacy entry point (debug keys / old callers): first free output -> first free compatible input.
    void WireIO(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _io.Count || to >= _io.Count) return;
        var ad = GetIODef(_io[from].fullPath); var bd = GetIODef(_io[to].fullPath);
        EnsureSlotCount(_io[from], ad); EnsureSlotCount(_io[to], bd);
        int o = _io[from].outputs.FindIndex(c => c == null); if (o < 0) o = 0;
        int type = ad != null && o < ad.Outputs.Count ? ad.Outputs[o].Type : 0;
        int i = -1;
        for (int k = 0; k < _io[to].inputs.Count; k++)
            if (_io[to].inputs[k] == null && (bd == null || k >= bd.Inputs.Count || bd.Inputs[k].Type == type)) { i = k; break; }
        if (i < 0) i = 0;
        if (_io[from].outputs.Count == 0) _io[from].outputs.Add(null);
        if (_io[to].inputs.Count == 0) _io[to].inputs.Add(null);
        WireSlots(from, o, to, i);
    }

    void DisconnectAllIO(int i)
    {
        if (i < 0 || i >= _io.Count) return;
        var before = _io.Select(x => x.Clone()).ToList();
        for (int s = 0; s < _io[i].inputs.Count; s++) ClearIOSlot(i, true, s);
        for (int s = 0; s < _io[i].outputs.Count; s++) ClearIOSlot(i, false, s);
        _ioDirty = true;
        RebuildIOVisuals(); RefreshIOPanel();
        Push(new EntityOp<IOEntityRec>("io disconnect", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        GD.Print($"[io] disconnected all wires of #{i} {IoNameOf(_io[i])}");
    }

    // Removes the IO record (and its wires). The prefab itself is deleted with the normal Delete tool.
    void DeleteIO(int i)
    {
        if (i < 0 || i >= _io.Count) return;
        var before = _io.Select(x => x.Clone()).ToList();
        for (int s = 0; s < _io[i].inputs.Count; s++) ClearIOSlot(i, true, s);
        for (int s = 0; s < _io[i].outputs.Count; s++) ClearIOSlot(i, false, s);
        var e = _io[i];
        _io.RemoveAt(i);
        if (_wireSource == i) { _wireSource = -1; _wireSlot = -1; } else if (_wireSource > i) _wireSource--;
        _ioDirty = true;
        RebuildIOVisuals(); RefreshIOPanel();
        Push(new EntityOp<IOEntityRec>("io delete", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        GD.Print($"[io] deleted record #{i} {IoNameOf(e)} total={_io.Count}");
    }

    // Wire flow: pick an output on the panel (or click the source then a target) -> popup lists the
    // target's input slots; compatible free slots first, incompatible types disabled.
    void BeginWireFrom(int src, int outSlot)
    {
        IOStartWire(src, outSlot);   // connect mode: the wire follows the mouse until a target is clicked (IOWire.cs)
    }

    void ShowInputSlotMenu(int target, Vector2 at)
    {
        if (_wireSource < 0 || _wireSlot < 0) return;
        var src = _io[_wireSource];
        var sd = GetIODef(src.fullPath);
        var td = GetIODef(_io[target].fullPath);
        int type = sd != null && _wireSlot < sd.Outputs.Count ? sd.Outputs[_wireSlot].Type : 0;
        if (td == null || td.Inputs.Count == 0) { GD.Print("[io] target has no inputs"); return; }
        if (_ioSlotMenu == null)
        {
            _ioSlotMenu = new PopupMenu { Name = "IOSlotMenu" };
            _ioSlotMenu.IdPressed += id => { if (_wireTarget >= 0 && _wireSource >= 0) WireSlots(_wireSource, _wireSlot, _wireTarget, (int)id); _wireSource = -1; _wireSlot = -1; _wireTarget = -1; RefreshIOPanel(); };
            AddChild(_ioSlotMenu);
        }
        _wireTarget = target;
        _ioSlotMenu.Clear();
        EnsureSlotCount(_io[target], td);
        for (int i = 0; i < td.Inputs.Count; i++)
        {
            var s = td.Inputs[i];
            bool used = _io[target].inputs[i] != null;
            _ioSlotMenu.AddItem($"in{i}  {s.Name}  [{IOTypeName(s.Type)}]{(used ? "  (connected)" : "")}", i);
            _ioSlotMenu.SetItemDisabled(_ioSlotMenu.ItemCount - 1, s.Type != type || used);   // occupied inputs can't be wired over
        }
        _ioSlotMenu.Position = new Vector2I((int)at.X, (int)at.Y);
        _ioSlotMenu.Popup();
    }

    // LMB in IO mode (E): click IO prefab = select / finish a pending wire; click ground = place the
    // current IO type as a real prefab; Alt+click = disconnect all of its wires.
    void IOClick(Vector2 mouse)
    {
        int hit = PickIO(mouse);
        if (Input.IsKeyPressed(Key.Alt)) { if (hit >= 0) DisconnectAllIO(hit); return; }
        if (hit >= 0)
        {
            if (_wireSource >= 0 && _wireSlot >= 0 && hit != _wireSource) { IOFinishClickWire(hit, mouse); return; }
            if (_wireSource >= 0 && hit == _wireSource) { _wireSource = -1; _wireSlot = -1; }
            SelectIO(hit);
            return;
        }
        if (_wireSource >= 0) { _wireSource = -1; _wireSlot = -1; RefreshIOPanel(); GD.Print("[io] wire cancelled"); return; }
        PlaceIOAtScreen(mouse);
    }

    void DebugIOPlace()
    {
        PlaceIOAtWorld(-1000, -1000); PlaceIOAtWorld(-997, -1000);
        if (_io.Count >= 2) WireIO(_io.Count - 2, _io.Count - 1);
        GD.Print($"[io] DEBUG placed 2 + wired type={IoTypeNames[_ioType]} total={_io.Count} dirty={_ioDirty} mapData={(_ioMapData == null ? "new" : "existing")}");
    }
    void DebugIODelete()
    {
        if (_io.Count == 0) DebugIOPlace();
        DeleteIO(0);
        GD.Print($"[io] DEBUG -> total={_io.Count} wires={_io.Sum(x => x.outputs.Count(c => c != null))} dirty={_ioDirty}");
    }
    void DebugCctv()
    {
        if (_io.Count == 0) DebugIOPlace();
        EditIOField(0, "rcIdentifier", "cctv1");
        if (_io.Count > 1) EditIOField(1, "rcIdentifier", "cctv2");
        int n = _io.Count(e => !string.IsNullOrEmpty(e.rcIdentifier));
        GD.Print($"[cctv] DEBUG ids={n} (F5 -> sidecar <savedMapPath>_cctv_ids.txt)");
    }


    // Generic marker pick: root's children are MeshInstance3D markers in entity-list order (all marker
    // rebuilds append in order; placements append one). Returns entity index or -1.
    int PickMarker(Node3D root, Vector2 mouse)
    {
        if (_cam == null || root == null) return -1;
        var kids = root.GetChildren();
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        float best = float.MaxValue; int bi = -1;
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i] is not MeshInstance3D mi) continue;
            if (!GodotObject.IsInstanceValid(mi) || !mi.IsInsideTree()) continue;
            var la = mi.GetAabb(); var gt = mi.GlobalTransform;
            var c = gt.Origin; var h = new Vector3(gt.Basis.X.Length() * la.Size.X * 0.5f + 0.5f, gt.Basis.Y.Length() * la.Size.Y * 0.5f + 0.5f, gt.Basis.Z.Length() * la.Size.Z * 0.5f + 0.5f);
            var box = new GAABB(c - h, h * 2);
            if (RayAabb(o, d, box, out float t) && t > 0 && t < best) { best = t; bi = i; }
        }
        return bi;
    }
    void BuildIOPanel()
    {
        if (_uiLayer == null) _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 };
        var vs = GetViewport().GetVisibleRect().Size;
        _ioPanel = new PanelContainer { Name = "IO", Position = new Vector2(vs.X - 760, vs.Y - 470), CustomMinimumSize = new Vector2(400, 420), Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(400, 420) };
        var v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddChild(new Label { Text = "Select an IO prefab, click an orange output (or Connect…)\nand click another IO prefab: the wire follows the\nmouse; several free inputs → pick one. Click a wired\nend to move it, click empty space to disconnect.\nRMB/Esc cancels. Place mode: click ground = place." });
        _ioLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Off };
        v.AddChild(_ioLabel);
        IOBuildPlaceRow(v);
        var erow = new HBoxContainer();
        erow.AddChild(new Label { Text = "Entity" });
        _ioEditI = new OptionButton { CustomMinimumSize = new Vector2(250, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _ioEditI.ItemSelected += (long _) => { RefreshIOSlots(); RebuildIOLines(); RebuildIOHandles(); };
        erow.AddChild(_ioEditI);
        var del = new Button { Text = "Remove IO", TooltipText = "Remove this IO record and its wires (the prefab stays)" };
        del.Pressed += () => { int s = IOSelected; if (s >= 0) DeleteIO(s); };
        erow.AddChild(del);
        var simb = new Button { Text = "Simulate…", TooltipText = "Circuit Simulator: step through the circuit from this entity, forwards or back to its power source" };
        simb.Pressed += () => CircOpen(true);   // CircuitSim.cs
        erow.AddChild(simb);
        v.AddChild(erow);
        v.AddChild(new HSeparator());
        _ioSlotBox = new VBoxContainer();
        v.AddChild(_ioSlotBox);
        v.AddChild(new HSeparator());
        var irow = new HBoxContainer();
        _ioEditF = new OptionButton { CustomMinimumSize = new Vector2(150, 0) };
        foreach (var f in IoEditFields) _ioEditF.AddItem(f);
        _ioEditVal = new LineEdit { CustomMinimumSize = new Vector2(110, 0), PlaceholderText = "value", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _ioEditF.ItemSelected += (long _) => { int s = IOSelected; if (s >= 0) _ioEditVal.Text = GetIOField(_io[s], IoEditFields[(int)_ioEditF.Selected]); };
        var iapply = new Button { Text = "Set" };
        iapply.Pressed += () => { int s = IOSelected; if (s >= 0) EditIOField(s, IoEditFields[(int)_ioEditF.Selected], _ioEditVal.Text); };
        irow.AddChild(_ioEditF); irow.AddChild(_ioEditVal); irow.AddChild(iapply);
        v.AddChild(irow);
        scroll.AddChild(v);
        _ioPanel.AddChild(scroll);
        _ioWin = MakeFloating(_ioPanel, "IO Entity", 400, 440);
        RefreshIOPanel();
    }

    void RefreshIOPanel()
    {
        if (_ioLabel == null) return;
        int wires = _io.Where(RecLive).Sum(e => e.outputs.Count(c => c != null));
        if (_ioPlaceOb != null && GodotObject.IsInstanceValid(_ioPlaceOb)) _ioPlaceOb.Selected = _ioType;
        _ioLabel.Text = $"place type: {IoTypeNames[_ioType]}   ·   {_io.Count(RecLive)} IO record(s), {wires} wire(s)"
                        + (_wireSource >= 0 && _wireSource < _io.Count ? $"\nwiring from #{_wireSource} {IoNameOf(_io[_wireSource])} out{_wireSlot} → click the target" : "");
        if (_ioEditI != null)
        {
            int sel = (int)_ioEditI.Selected;
            _ioEditI.Clear();
            for (int n = 0; n < _io.Count; n++)
                _ioEditI.AddItem($"#{n} {IoNameOf(_io[n])}{(_io[n].Inst == null ? " (no prefab)" : "")}{(RecLive(_io[n]) ? "" : " (deleted)")}");
            _ioEditI.Selected = sel >= 0 && sel < _io.Count ? sel : (_io.Count > 0 ? 0 : -1);
        }
        RefreshIOSlots();
    }

    void RefreshIOSlots()
    {
        if (_ioSlotBox == null) return;
        foreach (var c in _ioSlotBox.GetChildren()) c.QueueFree();
        int sel = IOSelected;
        if (sel < 0) { _ioSlotBox.AddChild(new Label { Text = "(no IO entity selected)" }); return; }
        var r = _io[sel];
        var def = GetIODef(r.fullPath);
        EnsureSlotCount(r, def);
        _ioSlotBox.AddChild(new Label { Text = r.fullPath, TooltipText = r.fullPath, Modulate = new Color(1, 1, 1, 0.6f), AutowrapMode = TextServer.AutowrapMode.Arbitrary, CustomMinimumSize = new Vector2(370, 0), MouseFilter = Control.MouseFilterEnum.Pass });   // wraps (was cut off)
        if (def == null) _ioSlotBox.AddChild(new Label { Text = "slot data unavailable (prefab not in bundles)" });
        void Row(bool input, int i)
        {
            var conns = input ? r.inputs : r.outputs;
            var c = i < conns.Count ? conns[i] : null;
            var slots = def == null ? null : (input ? def.Inputs : def.Outputs);
            string sname = slots != null && i < slots.Count ? slots[i].Name : "slot";
            int stype = slots != null && i < slots.Count ? slots[i].Type : (c?.type ?? 0);
            string target = "—";
            if (c != null)
            {
                int o = FindRecAt(c.fullPath, c.x, c.y, c.z);
                target = (o >= 0 ? $"#{o} {IoNameOf(_io[o])}" : System.IO.Path.GetFileNameWithoutExtension(c.fullPath)) + $" {(input ? "out" : "in")}{c.connectedTo}";
            }
            var h = new HBoxContainer();
            var l = new Label { Text = $"{(input ? "in " : "out")}{i}  {sname} [{IOTypeName(stype)}]  {(input ? "←" : "→")} {target}", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(180, 0) };
            l.AddThemeColorOverride("font_color", IOTypeColor(stype));
            h.AddChild(l);
            if (!input)
            {
                var w = new Button { Text = "Connect…", TooltipText = "Creates a new outgoing IO connection. LEFT CLICK on another IO entity to make a connection or RIGHT CLICK to cancel" };
                int slot = i;
                w.Pressed += () => BeginWireFrom(sel, slot);
                h.AddChild(w);
            }
            if (c != null)
            {
                var x = new Button { Text = "✕", TooltipText = "Disconnect" };
                int slot = i; bool inp = input;
                x.Pressed += () =>
                {
                    IODisconnectSlot(sel, inp, slot);   // also removes its visible wire (IOWire.cs)
                };
                h.AddChild(x);
            }
            _ioSlotBox.AddChild(h);
        }
        int ni = System.Math.Max(r.inputs.Count, def?.Inputs.Count ?? 0), no = System.Math.Max(r.outputs.Count, def?.Outputs.Count ?? 0);
        IOBuildSettings(_ioSlotBox, sel, r, def);
        if (ni > 0) IOSectionHeader(_ioSlotBox, "Input Connections", sel, true);
        for (int i = 0; i < ni; i++) Row(true, i);
        if (no > 0) IOSectionHeader(_ioSlotBox, "Output Connections", sel, false);
        for (int i = 0; i < no; i++) Row(false, i);
        if (ni + no == 0) _ioSlotBox.AddChild(new Label { Text = "(no slots)" });
        if (_ioEditVal != null && _ioEditF != null && _ioEditF.Selected >= 0) _ioEditVal.Text = GetIOField(r, IoEditFields[(int)_ioEditF.Selected]);
    }

    // Per-entity settings written to SerializedIOEntity.
    static readonly string[] IoEditFields = { "rcIdentifier", "timerLength", "frequency", "accessLevel", "doorEffect", "branchAmount", "targetCounterNumber", "counterPassthrough", "floors", "phoneName", "autoTurretWeapon", "unlimitedAmmo", "peaceKeeper", "pressPowerTime", "pressPowerAmount", "bookmarks", "static" };
    // "cam1, cam2 ,cam1" → "cam1,cam2"
    static string IoBookmarksClean(string s) => string.Join(",", (s ?? "").Split(',', ';', '\n').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct());
    static string GetIOField(IOEntityRec e, string f)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return f switch
        {
            "rcIdentifier" => e.rcIdentifier ?? "", "timerLength" => e.timerLength.ToString(ci), "frequency" => e.frequency.ToString(ci),
            "accessLevel" => e.accessLevel.ToString(ci), "doorEffect" => e.doorEffect.ToString(ci), "branchAmount" => e.branchAmount.ToString(ci),
            "targetCounterNumber" => e.targetCounterNumber.ToString(ci), "counterPassthrough" => e.counterPassthrough ? "true" : "false",
            "floors" => e.floors.ToString(ci), "phoneName" => e.phoneName ?? "", "autoTurretWeapon" => e.autoTurretWeapon ?? "",
            "unlimitedAmmo" => e.unlimitedAmmo ? "true" : "false", "peaceKeeper" => e.peaceKeeper ? "true" : "false",
            "pressPowerTime" => e.pressPowerTime.ToString(ci), "pressPowerAmount" => e.pressPowerAmount.ToString(ci), "bookmarks" => e.bookmarks ?? "",
            "static" => e.isStatic < 0 ? "" : e.isStatic == 1 ? "true" : "false",
            "x" => e.ux.ToString(ci), "y" => e.uy.ToString(ci), "z" => e.uz.ToString(ci), _ => "",
        };
    }
    bool EditIOField(int i, string field, string val)
    {
        if (i < 0 || i >= _io.Count) return false;
        var before = _io.Select(x => x.Clone()).ToList();
        var e = _io[i];
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        string old = GetIOField(e, field);
        bool ok = true;
        int IntV() { if (int.TryParse(val, System.Globalization.NumberStyles.Integer, ci, out var v)) return v; ok = false; return 0; }
        float FltV() { if (float.TryParse(val, System.Globalization.NumberStyles.Float, ci, out var v)) return v; ok = false; return 0; }
        bool BoolV() => val?.Trim().ToLowerInvariant() is "true" or "1" or "yes";
        switch (field)
        {
            case "rcIdentifier": e.rcIdentifier = val ?? ""; break;   // CCTV_RC name (saved to <map>_cctv_ids.txt sidecar too)
            case "timerLength": { var v = FltV(); if (ok) e.timerLength = v; break; }
            case "frequency": { var v = IntV(); if (ok) e.frequency = v; break; }
            case "accessLevel": { var v = IntV(); if (ok) e.accessLevel = v; break; }
            case "doorEffect": { var v = IntV(); if (ok) e.doorEffect = v; break; }
            case "branchAmount": { var v = IntV(); if (ok) e.branchAmount = v; break; }
            case "targetCounterNumber": { var v = IntV(); if (ok) e.targetCounterNumber = v; break; }
            case "floors": { var v = IntV(); if (ok) e.floors = v; break; }
            case "counterPassthrough": e.counterPassthrough = BoolV(); break;
            case "unlimitedAmmo": e.unlimitedAmmo = BoolV(); break;
            case "peaceKeeper": e.peaceKeeper = BoolV(); break;
            case "phoneName": e.phoneName = val ?? ""; break;
            case "autoTurretWeapon": e.autoTurretWeapon = val ?? ""; break;
            case "pressPowerTime": { var v = FltV(); if (ok) e.pressPowerTime = Mathf.Max(0f, v); break; }
            case "pressPowerAmount": { var v = IntV(); if (ok) e.pressPowerAmount = Mathf.Max(0, v); break; }
            case "bookmarks": e.bookmarks = IoBookmarksClean(val); break;
            case "static": e.isStatic = string.IsNullOrWhiteSpace(val) ? -1 : BoolV() ? 1 : 0; break;
            // position edits only apply to orphan records (linked records follow their prefab)
            case "x": { var v = FltV(); if (ok && e.Inst == null) e.ux = v; break; }
            case "y": { var v = FltV(); if (ok && e.Inst == null) e.uy = v; break; }
            case "z": { var v = FltV(); if (ok && e.Inst == null) e.uz = v; break; }
            default: return false;
        }
        if (!ok) { GD.Print($"[io] '{val}' is not a valid {field}"); return false; }
        _ioDirty = true;
        RebuildIOVisuals(); RefreshIOPanel();
        Push(new EntityOp<IOEntityRec>("io edit", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        GD.Print($"[io] #{i} {field}: {old} -> {val}");
        return true;
    }

    void DebugVehIoFieldEdit()
    {
        if (_vehicle.Count == 0) DebugVehiclePlace();
        EditVehicleField(0, "rotY", "123");
        EditVehicleField(0, "type", "6");
        if (_io.Count == 0) DebugIOPlace();
        EditIOField(0, "x", "-999");
    }

    List<Vector3> ParseVectorDataList(XElement container)
    {
        var list = new List<Vector3>();
        foreach (var v in container.Elements("VectorData"))
        {
            float x = ParseF(v.Element("x")?.Value), y = ParseF(v.Element("y")?.Value), z = ParseF(v.Element("z")?.Value);
            list.Add(new Vector3(x, y, -z)); // Unity → Godot Z-mirror
        }
        return list;
    }
    static float ParseF(string s) { float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r); return r; }

    bool AddBlobRibbon(List<Vector3> pts, float width, bool terrainSnap, float fixedY, Color col)
    {
        var am = BuildBlobRibbon(pts, width, terrainSnap, fixedY, out _);
        if (am == null) return false;
        var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col };
        mat.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        var mi = new MeshInstance3D { Mesh = am, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        _pathsRoot.AddChild(mi);
        return true;
    }

    ArrayMesh BuildBlobRibbon(List<Vector3> pts, float width, bool terrainSnap, float fixedY, out GAABB bounds)
    {
        bounds = default;
        var cl = new List<Vector3>(pts.Count * 2);
        float step = BlobRibbonStep(pts);   // BlobPathDrawing.cs: no point cap (it cut long cargo loops short)
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var ga = pts[i]; var gb = pts[i + 1];
            float len = new Vector2(gb.X - ga.X, gb.Z - ga.Z).Length();
            int sub = Mathf.CeilToInt(len / step); if (sub < 1) sub = 1;
            for (int s = 0; s < sub; s++) { float t = s / (float)sub; cl.Add(new Vector3(Mathf.Lerp(ga.X, gb.X, t), 0f, Mathf.Lerp(ga.Z, gb.Z, t))); }
        }
        if (cl.Count < 2) return null;
        var last = pts[^1]; cl.Add(new Vector3(last.X, 0f, last.Z));
        for (int i = 0; i < cl.Count; i++) { float y = terrainSnap ? TerrainSurfaceY(cl[i].X, cl[i].Z) + 0.4f : fixedY; cl[i] = new Vector3(cl[i].X, y, cl[i].Z); }
        float half = Mathf.Max(0.5f, width * 0.5f);
        var verts = new Vector3[cl.Count * 2];
        var idx = new List<int>((cl.Count - 1) * 6);
        bool any = false; Vector3 lo = default, hi = default;
        for (int i = 0; i < cl.Count; i++)
        {
            Vector3 fwd = i == 0 ? cl[1] - cl[0] : (i == cl.Count - 1 ? cl[i] - cl[i - 1] : cl[i + 1] - cl[i - 1]);
            fwd.Y = 0f; fwd = fwd.LengthSquared() > 1e-6f ? fwd.Normalized() : Vector3.Right;
            Vector3 perp = Vector3.Up.Cross(fwd) * half;
            verts[i * 2] = cl[i] + perp; verts[i * 2 + 1] = cl[i] - perp;
            foreach (var v in new[] { verts[i * 2], verts[i * 2 + 1] }) { if (!any) { lo = v; hi = v; any = true; } else { lo = VMin(lo, v); hi = VMax(hi, v); } }
        }
        for (int i = 0; i < cl.Count - 1; i++) { int l0 = i * 2, r0 = i * 2 + 1, l1 = (i + 1) * 2, r1 = (i + 1) * 2 + 1; idx.Add(l0); idx.Add(l1); idx.Add(r1); idx.Add(l0); idx.Add(r1); idx.Add(r0); }
        var arr = new Godot.Collections.Array(); arr.Resize((int)Mesh.ArrayType.Max);
        arr[(int)Mesh.ArrayType.Vertex] = verts; arr[(int)Mesh.ArrayType.Index] = idx.ToArray();
        var am = new ArrayMesh(); am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arr);
        bounds = new GAABB(lo, hi - lo);
        return am;
    }

    void RebuildPathViz(PathViz pv)
    {
        ArrayMesh am; GAABB bounds;
        if (PathRecut(pv)) return;   // PathPieces.cs
        if (pv.BlobKind == 1) { am = BuildBlobRibbon(OceanLoopPts(pv.Data), 6f, false, 0.6f, out bounds); }   // cargo ship loops back to node 0
        else if (pv.BlobKind == 2) { am = BuildBlobRibbon(BlobPts(pv.Data), 3f, true, 0f, out bounds); }
        else if (pv.BlobKind == 3) { am = Ch47RouteMesh(pv, out bounds); }   // Ch47Route.cs
        else if (pv.BlobKind == 4) { am = CevMesh(pv, out bounds); }   // CrateEvent.cs
        else if (pv.BlobKind == 5) { am = NpMesh(pv, out bounds); }   // NpcPatrols.cs
        else
        {
            am = BuildPathMesh(pv.Data, out bounds, out var pmat);
            if (am != null) pv.Mesh.MaterialOverride = pmat ?? (pv.Mesh.MaterialOverride is ShaderMaterial || IsPathMeshMaterial(pv.Mesh.MaterialOverride) ? RibbonMaterial(pv.Data) : pv.Mesh.MaterialOverride);
        }
        if (am != null) { MeshSwap(pv.Mesh, am); pv.Bounds = bounds; PathDropPieces(pv.Mesh); }
    }

    static List<Vector3> BlobPts(RustBuild.MapIO.PathData pd)
    {
        var l = new List<Vector3>(pd.nodes.Length);
        foreach (var n in pd.nodes) l.Add(new Vector3(n.x, n.y, -n.z)); // Unity→Godot Z-mirror (y overwritten by ribbon builder)
        return l;
    }

    // ---- path node selection / editing -----------------------------------------------------
    Vector3 NodeWorldPos(PathViz pv, RustBuild.MapIO.VectorData n)
    {
        float gx = n.x, gz = -n.z;
        if (pv.BlobKind == 1) return new Vector3(gx, 0.6f, gz); // ocean lane ribbon floats above water at fixedY
        if (pv.BlobKind == 2) return new Vector3(gx, TerrainSurfaceY(gx, gz) + 0.4f, gz);
        if (pv.BlobKind is 3 or 4) return new Vector3(gx, n.y, gz);   // CH47 route / crate event path: nodes at their flight height
        if (PathUsesNodeY(pv.Data)) return new Vector3(gx, n.y + 0.4f, gz);   // rails/rivers follow their node heights
        return new Vector3(gx, TerrainSurfaceY(gx, gz) + 0.4f + pv.Data.meshOffset, gz);
    }

    void SelectPath(PathViz pv)
    {
        DeselectPath();
        if (pv == null) return;
        _selPath = pv;
        Select(null); // a path selection supersedes a prefab selection
        // highlight with an overlay (works for every path material: textured road/rail meshes, water, flat ribbons)
        PathWhole(pv);   // PathPieces.cs
        pv.Mesh.MaterialOverlay = PathSelOverlay();
        // build node handles (MultiMesh = one draw call even for 2000+ nodes)
        _nodeWorld.Clear();
        var nodes = pv.Data.nodes;
        _handleSize = Mathf.Clamp(pv.Data.width * 0.18f, 1.2f, 2.5f);   // gen60: small see-through handles (a 12 m road had 7 m solid boxes every 7.5 m: the road was hidden)
        _handlePick = Mathf.Max(3f, pv.Data.width * 0.6f);   // still grabbed from as far as before
        var box = new BoxMesh { Size = new Vector3(_handleSize, _handleSize, _handleSize) };
        var mm = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, InstanceCount = nodes.Length, Mesh = box };
        for (int i = 0; i < nodes.Length; i++)
        {
            var wp = NodeWorldPos(pv, nodes[i]);
            _nodeWorld.Add(wp);
            mm.SetInstanceTransform(i, new GTransform(Basis.Identity, wp));
        }
        _handleMM = new MultiMeshInstance3D
        {
            Multimesh = mm,
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(1f, 0.85f, 0.2f, 0.45f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, NoDepthTest = true },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _pathsRoot.AddChild(_handleMM);
        GD.Print($"[pathedit] selected '{pv.Data.name}' nodes={nodes.Length} width={pv.Data.width}");
        UpdatePathStatus();
    }

    void DeselectPath()
    {
        if (_selPath != null && GodotObject.IsInstanceValid(_selPath.Mesh)) _selPath.Mesh.MaterialOverlay = null;
        if (_handleMM != null) { _handleMM.QueueFree(); _handleMM = null; }
        _nodeWorld.Clear();
        var was = _selPath;
        _selPath = null; _selNode = -1; _nodeDragging = false;
        if (was?.Mesh != null && GodotObject.IsInstanceValid(was.Mesh) && was.Mesh.IsInsideTree() && was.Mesh.Mesh != null) PathRecut(was);   // PathPieces.cs: drawn in pieces again
        UpdatePathStatus();
    }

    // ---- road/river segment PREVIEW along the selected path --------------------------------
    // Rust generates roads at RUNTIME from PathData (they are not saved as PrefabData), so this is
    // a faithful non-saved preview: place road_18x15 segments along the path polyline, oriented to
    // the local tangent and snapped to terrain. Reuses the proven PlacePrefab/Recurse pipeline.
    void EnsureRoadPrefab()
    {
        if (_roadGo != null || _roadPath != null) return; // already tried (may be null if unresolved)
        _roadPath = "assets/content/structures/roads/road_18x15.prefab";
        _roadGo = bundles.ResolveGameObject(_roadPath);
        if (_roadGo == null) GD.Print("[road] could not resolve road_18x15 prefab");
    }

    void EnsureRoadBendPrefab()
    {
        if (_roadBendGo != null || _roadBendPath != null) return;
        _roadBendPath = "assets/content/structures/roads/road_bend_15x15.prefab";
        _roadBendGo = bundles.ResolveGameObject(_roadBendPath);
        if (_roadBendGo == null) GD.Print("[road] could not resolve road_bend_15x15 prefab");
    }

    void EnsureRoadJunctionPrefab()
    {
        if (_roadJunctionGo != null || _roadJunctionPath != null) return;
        _roadJunctionPath = "assets/content/structures/roads/road_junction_15x15.prefab";
        _roadJunctionGo = bundles.ResolveGameObject(_roadJunctionPath);
        if (_roadJunctionGo == null) GD.Print("[road] could not resolve road_junction_15x15 prefab");
    }

    void EnsureRoadEndPrefab()
    {
        if (_roadEndGo != null || _roadEndPath != null) return;
        _roadEndPath = "assets/content/structures/roads/road_9x15_end.prefab";
        _roadEndGo = bundles.ResolveGameObject(_roadEndPath);
        if (_roadEndGo == null) GD.Print("[road] could not resolve road_9x15_end prefab");
    }

    void ClearRoadPreview()
    {
        if (_roadPreviewRoot != null) { _roadPreviewRoot.QueueFree(); _roadPreviewRoot = null; }
        _roadPreviewOn = false;
    }

    void ToggleRoadPreview()
    {
        if (_roadPreviewOn) { ClearRoadPreview(); GD.Print("[road] preview off"); return; }
        if (_selPath == null) { GD.Print("[road] select a path first (click a road ribbon, or press J)"); return; }
        EnsureRoadPrefab();
        if (_roadGo == null) return;
        ClearRoadPreview();
        _roadPreviewRoot = new Node3D { Name = "RoadPreview" };
        _pathsRoot.AddChild(_roadPreviewRoot);
        int placed = SpawnRoadSegments(_selPath.Data);
        _roadPreviewOn = true;
        GD.Print($"[road] preview '{_selPath.Data.name}' segments={placed}");
    }

    int SpawnRoadSegments(RustBuild.MapIO.PathData pd)
    {
        // Densify control nodes into a world polyline (XZ), then walk it emitting a road segment
        // every RoadSegLen metres, oriented to the local tangent, snapped to terrain height.
        // Control nodes where the path turns > BendCornerAngle get a road_bend_15x15 stamp instead
        // (the bend mesh occupies a 15×15 square: entry along local -Z, exit along local +X).
        var cl = new List<Vector3>();
        for (int i = 0; i < pd.nodes.Length - 1; i++)
        {
            var a = pd.nodes[i]; var b = pd.nodes[i + 1];
            var ga = new Vector3(a.x, 0f, -a.z); var gb = new Vector3(b.x, 0f, -b.z);
            float len = new Vector2(gb.X - ga.X, gb.Z - ga.Z).Length();
            int sub = Mathf.CeilToInt(len / 4f); if (sub < 1) sub = 1;
            for (int s = 0; s < sub; s++)
            {
                float t = s / (float)sub;
                cl.Add(new Vector3(Mathf.Lerp(ga.X, gb.X, t), 0f, Mathf.Lerp(ga.Z, gb.Z, t)));
                if (cl.Count >= 6000) break;
            }
            if (cl.Count >= 6000) break;
        }
        if (cl.Count < 2) return 0;
        cl.Add(new Vector3(pd.nodes[^1].x, 0f, -pd.nodes[^1].z));

        // cumulative arc length along the polyline (shared by corner + junction detection)
        var cum = new float[cl.Count];
        for (int i = 1; i < cl.Count; i++)
        {
            Vector3 d = cl[i] - cl[i - 1]; d.Y = 0f;
            cum[i] = cum[i - 1] + d.Length();
        }

        // Corner detection on the ORIGINAL control nodes (densified polyline is collinear
        // between them). Index k → polyline position via cumulative segment lengths.
        EnsureRoadBendPrefab();
        var cornerPos = new List<Vector3>();
        var cornerYaw = new List<float>();
        if (_roadBendGo != null && pd.nodes.Length >= 3)
        {
            float lastStamp = -1e9f;
            for (int k = 1; k < pd.nodes.Length - 1; k++)
            {
                var pk = pd.nodes[k];
                var gp = new Vector3(pk.x, 0f, -pk.z);
                // nearest polyline point + cumulative distance
                int best = 0; float bd = float.MaxValue;
                for (int i = 0; i < cl.Count; i++)
                {
                    float dx = cl[i].X - gp.X, dz = cl[i].Z - gp.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < bd) { bd = d2; best = i; }
                }
                var prev = pd.nodes[k - 1]; var next = pd.nodes[k + 1];
                var vin = new Vector2(gp.X - (-prev.x), gp.Z - prev.z);   // travel dir into corner (Godot XZ)
                var vout = new Vector2(-next.x - gp.X, next.z - gp.Z);    // travel dir out of corner
                if (vin.LengthSquared() < 1e-6f || vout.LengthSquared() < 1e-6f) continue;
                vin = vin.Normalized(); vout = vout.Normalized();
                float ang = Mathf.Abs(Mathf.Atan2(vin.X * vout.Y - vin.Y * vout.X, vin.X * vout.X + vin.Y * vout.Y));
                if (ang < BendCornerAngle) continue;
                if (cum[best] - lastStamp < BendMinSpacing) continue;
                // bend local -Z must align with incoming travel dir vin → yaw = atan2(dir.X, dir.Z)+180
                cornerPos.Add(cl[best]);
                cornerYaw.Add(Mathf.RadToDeg(Mathf.Atan2(vin.X, vin.Y)) + 180f);
                lastStamp = cum[best];
            }
        }

        // Junction + endpoint-cap detection (Road paths only, preview only). A junction is where
        // ANOTHER Road path passes within JunctionNearDist of our polyline; caps close both ends.
        bool isRoad = pd.name != null && pd.name.StartsWith("Road");
        var junctionPos = new List<Vector3>();
        var junctionYaw = new List<float>();
        if (isRoad)
        {
            EnsureRoadJunctionPrefab();
            EnsureRoadEndPrefab();
            if (_roadJunctionGo != null)
            {
                // spatial hash of other Road paths' points (Godot XZ), 16 m cells
                var grid = new Dictionary<(int, int), List<Vector2>>();
                foreach (var op in _pathVizes)
                {
                    var od = op.Data;
                    if (ReferenceEquals(od, pd) || od.name == null || !od.name.StartsWith("Road") || od.nodes == null || od.nodes.Length < 2) continue;
                    for (int i = 0; i < od.nodes.Length - 1; i++)
                    {
                        var a = od.nodes[i]; var b = od.nodes[i + 1];
                        var ga = new Vector2(a.x, -a.z); var gb = new Vector2(b.x, -b.z);
                        float len = (gb - ga).Length();
                        int sub = Mathf.CeilToInt(len / 8f); if (sub < 1) sub = 1;
                        for (int s = 0; s <= sub; s++)
                        {
                            float t = s / (float)sub;
                            var p = ga + (gb - ga) * t;
                            var key = ((int)(p.X / 16f), (int)(p.Y / 16f));
                            if (!grid.TryGetValue(key, out var lst)) { lst = new List<Vector2>(); grid[key] = lst; }
                            lst.Add(p);
                        }
                    }
                }
                float lastJunction = -1e9f;
                for (int i = 1; i < cl.Count - 1; i++)
                {
                    var p = new Vector2(cl[i].X, cl[i].Z);
                    var cell = ((int)(p.X / 16f), (int)(p.Y / 16f));
                    bool near = false;
                    for (int ox = -1; ox <= 1 && !near; ox++)
                        for (int oy = -1; oy <= 1 && !near; oy++)
                        {
                            if (!grid.TryGetValue((cell.Item1 + ox, cell.Item2 + oy), out var lst)) continue;
                            foreach (var q in lst)
                                if ((q - p).LengthSquared() < JunctionNearDist * JunctionNearDist) { near = true; break; }
                        }
                    if (!near) continue;
                    if (cum[i] - lastJunction < JunctionMinSpacing) continue;
                    bool nearCorner = false;
                    foreach (var cp2 in cornerPos)
                        if (new Vector2(cp2.X - p.X, cp2.Z - p.Y).LengthSquared() < 100f) { nearCorner = true; break; }
                    if (nearCorner) continue;
                    Vector3 t3 = cl[i + 1] - cl[i - 1]; t3.Y = 0f;
                    if (t3.LengthSquared() < 1e-6f) continue;
                    t3 = t3.Normalized();
                    junctionPos.Add(cl[i]);
                    junctionYaw.Add(Mathf.RadToDeg(Mathf.Atan2(t3.X, t3.Z)));
                    lastJunction = cum[i];
                }
            }
        }

        int placed = 0; float acc = RoadSegLen * 0.5f; // start half a segment in
        int nextCorner = 0;
        for (int i = 1; i < cl.Count; i++)
        {
            // stamp any corners passed within this polyline segment
            while (nextCorner < cornerPos.Count && CornerPassed(cl[i - 1], cl[i], cornerPos[nextCorner]))
            {
                var cp = cornerPos[nextCorner];
                float gy = SampleTerrain(cp.X, cp.Z);
                var bn = PlacePrefab(_roadBendGo, _roadBendPath, new Vector3(cp.X, gy + 0.05f, cp.Z), cornerYaw[nextCorner]);
                if (bn != null) { _roadPreviewRoot.AddChild(bn); placed++; }
                nextCorner++;
            }
            Vector3 seg = cl[i] - cl[i - 1]; seg.Y = 0f;
            float sl = seg.Length(); if (sl < 1e-4f) continue;
            Vector3 dir = seg / sl;
            while (acc <= sl)
            {
                Vector3 p = cl[i - 1] + dir * acc;
                float yaw = Mathf.RadToDeg(Mathf.Atan2(dir.X, dir.Z)) + RoadYawFix;
                float gy = SampleTerrain(p.X, p.Z);
                var node = PlacePrefab(_roadGo, _roadPath, new Vector3(p.X, gy + 0.05f, p.Z), yaw);
                if (node != null) { _roadPreviewRoot.AddChild(node); placed++; }
                acc += RoadSegLen;
            }
            acc -= sl;
        }
        while (nextCorner < cornerPos.Count)
        {
            var cp = cornerPos[nextCorner];
            float gy = SampleTerrain(cp.X, cp.Z);
            var bn = PlacePrefab(_roadBendGo, _roadBendPath, new Vector3(cp.X, gy + 0.05f, cp.Z), cornerYaw[nextCorner]);
            if (bn != null) { _roadPreviewRoot.AddChild(bn); placed++; }
            nextCorner++;
        }
        // junction stamps (4-way cross; yaw follows our local travel dir)
        for (int j = 0; j < junctionPos.Count; j++)
        {
            var jp = junctionPos[j];
            float gy = SampleTerrain(jp.X, jp.Z);
            var jn = PlacePrefab(_roadJunctionGo, _roadJunctionPath, new Vector3(jp.X, gy + 0.05f, jp.Z), junctionYaw[j]);
            if (jn != null) { _roadPreviewRoot.AddChild(jn); placed++; }
        }
        // endpoint caps: rounded end faces outward, joint side (-Z local) faces the road
        int caps = 0;
        if (isRoad && _roadEndGo != null && cl.Count >= 3)
        {
            Vector3 dEnd = cl[^1] - cl[^2]; dEnd.Y = 0f;
            if (dEnd.LengthSquared() > 1e-6f)
            {
                dEnd = dEnd.Normalized();
                float gy = SampleTerrain(cl[^1].X, cl[^1].Z);
                var n1 = PlacePrefab(_roadEndGo, _roadEndPath, new Vector3(cl[^1].X, gy + 0.05f, cl[^1].Z), Mathf.RadToDeg(Mathf.Atan2(dEnd.X, dEnd.Z)));
                if (n1 != null) { _roadPreviewRoot.AddChild(n1); placed++; caps++; }
            }
            Vector3 d0 = cl[1] - cl[0]; d0.Y = 0f;
            if (d0.LengthSquared() > 1e-6f)
            {
                d0 = d0.Normalized();
                float gy = SampleTerrain(cl[0].X, cl[0].Z);
                var n0 = PlacePrefab(_roadEndGo, _roadEndPath, new Vector3(cl[0].X, gy + 0.05f, cl[0].Z), Mathf.RadToDeg(Mathf.Atan2(-d0.X, -d0.Z)));
                if (n0 != null) { _roadPreviewRoot.AddChild(n0); placed++; caps++; }
            }
        }
        GD.Print($"[road] '{pd.name}' corners={cornerPos.Count} junctions={junctionPos.Count} caps={caps}");
        return placed;
    }

    static bool CornerPassed(Vector3 a, Vector3 b, Vector3 c)
    {
        // true if c's projection along a→b lies within [a,b] (XZ)
        Vector3 ab = b - a; ab.Y = 0f;
        float l2 = ab.LengthSquared();
        if (l2 < 1e-6f) return false;
        float t = ((c.X - a.X) * ab.X + (c.Z - a.Z) * ab.Z) / l2;
        return t >= 0f && t <= 1f;
    }

    // Densify a path's control nodes into a world-space XZ polyline (Godot coords, Y=0).
    List<Vector3> DensifyPath(RustBuild.MapIO.PathData pd, float step, int cap)
    {
        var cl = new List<Vector3>();
        for (int i = 0; i < pd.nodes.Length - 1; i++)
        {
            var a = pd.nodes[i]; var b = pd.nodes[i + 1];
            var ga = new Vector3(a.x, 0f, -a.z); var gb = new Vector3(b.x, 0f, -b.z);
            float len = new Vector2(gb.X - ga.X, gb.Z - ga.Z).Length();
            int sub = Mathf.CeilToInt(len / step); if (sub < 1) sub = 1;
            for (int s = 0; s < sub; s++)
            {
                float t = s / (float)sub;
                cl.Add(new Vector3(Mathf.Lerp(ga.X, gb.X, t), 0f, Mathf.Lerp(ga.Z, gb.Z, t)));
                if (cl.Count >= cap) return cl;
            }
        }
        cl.Add(new Vector3(pd.nodes[^1].x, 0f, -pd.nodes[^1].z));
        return cl;
    }

    // Flatten terrain into a level bed along a path (road/rail/river prep). One undoable op via CommitSculpt.
    // Two-pass: (1) per polyline point, a cross-section-average level target; (2) assign each band texel to its
    // NEAREST polyline point (clean bed, no last-write-wins noise from overlapping discs), blend by distance falloff.
    void FlattenAlongPath(RustBuild.MapIO.PathData pd)
    {
        if (_heightRaw == null || pd?.nodes == null || pd.nodes.Length < 2) return;
        var cl = DensifyPath(pd, 4f, 3000);
        if (cl.Count < 2) return;
        int res = _heightRes;
        float mPerSample = _heightSize / (float)(res - 1);
        float width = pd.width > 1f ? pd.width : 12f;
        float flatR = width * 0.5f;          // full-flatten radius (the actual road bed)
        float half = flatR + 2f;             // outer radius; soft blend across the 2 m margin only
        int r = (int)System.Math.Ceiling(half / mPerSample);
        // Pass 1: per-point cross-section average target
        var target = new float[cl.Count];
        var valid = new bool[cl.Count];
        for (int k = 0; k < cl.Count; k++)
        {
            Vector3 p = cl[k];
            Vector3 dir = (k < cl.Count - 1 ? cl[k + 1] - p : p - cl[k - 1]); dir.Y = 0f;
            float dl = dir.Length(); if (dl < 1e-4f) continue; dir /= dl;
            Vector3 perp = new Vector3(dir.Z, 0f, -dir.X);
            float sum = 0f; int cnt = 0;
            for (int s = -2; s <= 2; s++) { Vector3 sp = p + perp * (half * (s / 2f)); sum += SampleTerrain(sp.X, sp.Z); cnt++; }
            target[k] = sum / cnt; valid[k] = true;
        }
        // Pass 2: assign each band texel to its nearest polyline point (smallest squared distance wins)
        var bestDist = new Dictionary<int, float>();
        var bestTgt = new Dictionary<int, float>();
        for (int k = 0; k < cl.Count; k++)
        {
            if (!valid[k]) continue;
            Vector3 p = cl[k];
            int ci = (int)System.Math.Round((p.Z + _heightSize * 0.5f) / mPerSample);
            int cj = (int)System.Math.Round((p.X + _heightSize * 0.5f) / mPerSample);
            for (int i = ci - r; i <= ci + r; i++)
            {
                if (i < 0 || i >= res) continue;
                for (int j = cj - r; j <= cj + r; j++)
                {
                    if (j < 0 || j >= res) continue;
                    float dx = (j - cj) * mPerSample, dz = (i - ci) * mPerSample;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > half * half) continue;
                    int idx = i * res + j;
                    if (bestDist.TryGetValue(idx, out float bd) && bd <= d2) continue;
                    bestDist[idx] = d2; bestTgt[idx] = target[k];
                }
            }
        }
        if (bestDist.Count == 0) return;
        if (_sculptTouched == null) _sculptTouched = new();
        int mini = int.MaxValue, maxi = int.MinValue, minj = int.MaxValue, maxj = int.MinValue;
        foreach (var kv in bestDist)
        {
            int idx = kv.Key;
            float d = Mathf.Sqrt(kv.Value);
            float fall = d <= flatR ? 1f : 1f - (d - flatR) / (half - flatR);   // 1 across the road bed → 0 across the 2 m margin
            float blend = _pathFlattenStrength * fall;
            if (blend <= 0f) continue;
            if (!_sculptTouched.ContainsKey(idx)) _sculptTouched[idx] = _heightRaw[idx];
            float cur = YOff + _heightRaw[idx] / 32766f * MaxH;
            cur += (bestTgt[idx] - cur) * blend;
            cur = System.Math.Clamp(cur, YOff, YOff + MaxH);
            _heightRaw[idx] = (short)System.Math.Clamp((cur - YOff) / MaxH * 32766f, short.MinValue, short.MaxValue);
            int i = idx / res, j = idx % res;
            if (i < mini) mini = i; if (i > maxi) maxi = i;
            if (j < minj) minj = j; if (j > maxj) maxj = j;
        }
        if (_sculptTouched.Count == 0) { _sculptTouched = null; return; }
        int touched = _sculptTouched.Count;
        int sc = Step * Chunk;
        int jmin = System.Math.Clamp(minj / sc, 0, _chunksX - 1), jmax = System.Math.Clamp(maxj / sc, 0, _chunksX - 1);
        int imin = System.Math.Clamp(mini / sc, 0, _chunksX - 1), imax = System.Math.Clamp(maxi / sc, 0, _chunksX - 1);
        RebuildHeightRegion(imin, imax, jmin, jmax);
        CommitSculpt();   // pushes SculptOp (undo) + auto-adjusts prefabs riding the flattened bed
        GD.Print($"[flatten] flattened '{pd.name}' width={width:0} texels={touched}");
    }

    // Debug: flatten the selected (or densest) path and show a cross-section height spread before/after.
    void DebugFlattenPath()
    {
        if (_selPath == null)
        {
            PathViz dense = null; int best = -1;
            foreach (var pv in _pathVizes) if (pv.Data.nodes?.Length > best) { best = pv.Data.nodes.Length; dense = pv; }
            if (dense == null) { GD.Print("[flatten] no paths"); return; }
            SelectPath(dense);
        }
        var pd = _selPath.Data;
        var cl = DensifyPath(pd, 4f, 3000);
        if (cl.Count < 2) { GD.Print("[flatten] path too short"); return; }
        float width = pd.width > 1f ? pd.width : 12f; float half = width * 0.5f + 2f;
        // Pick the polyline point with the MOST relief across its cross-section (so the test is meaningful —
        // the midpoint of a naval map's road is often over flat seabed where there is nothing to flatten).
        int mid = cl.Count / 2; float bestSpread = -1f;
        for (int k = 1; k < cl.Count - 1; k++)
        {
            Vector3 q = cl[k];
            Vector3 d2v = cl[k + 1] - cl[k - 1]; d2v.Y = 0f; if (d2v.Length() < 1e-4f) continue; d2v = d2v.Normalized();
            Vector3 pp = new Vector3(d2v.Z, 0f, -d2v.X);
            float mn = 1e9f, mx = -1e9f;
            for (int s = -2; s <= 2; s++) { Vector3 sp = q + pp * (half * (s / 2f)); float h = SampleTerrain(sp.X, sp.Z); if (h < mn) mn = h; if (h > mx) mx = h; }
            if (mx - mn > bestSpread) { bestSpread = mx - mn; mid = k; }
        }
        Vector3 p = cl[mid];
        Vector3 dir = (mid < cl.Count - 1 ? cl[mid + 1] - p : p - cl[mid - 1]); dir.Y = 0f;
        float dl = dir.Length(); if (dl < 1e-4f) dl = 1f; dir /= dl;
        Vector3 perp = new Vector3(dir.Z, 0f, -dir.X);
        string Cross()
        {
            // Read FULL-RES _heightRaw directly (the ground truth the flatten edits) — the decimated SampleTerrain
            // grid is 8m-spaced and interpolates, which muddies a ±4m cross-section measurement.
            float mps = _heightSize / (float)(_heightRes - 1);
            var sb = new System.Text.StringBuilder(); float mn = 1e9f, mx = -1e9f;
            for (int s = -4; s <= 4; s++)
            {
                Vector3 sp = p + perp * (half * (s / 4f));
                int ci = (int)System.Math.Round((sp.Z + _heightSize * 0.5f) / mps);
                int cj = (int)System.Math.Round((sp.X + _heightSize * 0.5f) / mps);
                if (ci < 0 || ci >= _heightRes || cj < 0 || cj >= _heightRes) continue;
                float h = YOff + _heightRaw[ci * _heightRes + cj] / 32766f * MaxH;
                if (s >= -2 && s <= 2) { if (h < mn) mn = h; if (h > mx) mx = h; }   // BED = inner ±half/2
                sb.Append(h.ToString("0.0")).Append(' ');
            }
            return $"[{sb}] bedSpread={(mx - mn):0.0}";
        }
        GD.Print($"[flatten] '{pd.name}' mid=({p.X:0},{p.Z:0}) BEFORE {Cross()}");
        FlattenAlongPath(pd);
        GD.Print($"[flatten] AFTER {Cross()}");
    }

    PathViz PickPath(Vector2 mouse)
    {
        if (_cam == null) return null;
        if (PathEdPick(mouse, out var precise)) return precise;   // PathEditor.cs: pick by drawn centre line
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        PathViz best = null; float bestT = float.MaxValue;
        foreach (var pv in _pathVizes)
            if (!PowerPathHidden(pv) && RayAabb(from, dir, pv.Bounds, out float t) && t > 0f && t < bestT) { bestT = t; best = pv; }
        return best;
    }

    int PickPathNode(Vector2 mouse)
    {
        if (_cam == null || _selPath == null) return -1;
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        int best = -1; float bestT = float.MaxValue;
        float h = _handlePick * 1.5f;
        for (int i = 0; i < _nodeWorld.Count; i++)
        {
            var b = new GAABB(_nodeWorld[i] - new Vector3(h, h, h) * 0.5f, new Vector3(h, h, h));
            if (RayAabb(from, dir, b, out float t) && t > 0f && t < bestT) { bestT = t; best = i; }
        }
        return best;
    }

    void BeginNodeDrag(Vector2 mouse)
    {
        var n = _selPath.Data.nodes[_selNode];
        _nodeBefore = new RustBuild.MapIO.VectorData { x = n.x, y = n.y, z = n.z }; // copy (nodes are mutated in place)
        _nodeDragY = _nodeWorld[_selNode].Y;
        _nodeDragging = true;
    }

    void MovePathNodeTo(Vector2 mouse)
    {
        if (PathEdMoveNode(mouse)) return;   // PathEditor.cs: terrain-follow / gizmo-axis drag with throttled live mesh
        if (_selPath == null || _selNode < 0 || _cam == null) return;
        var from = _cam.ProjectRayOrigin(mouse);
        var dir = _cam.ProjectRayNormal(mouse);
        if (!RayPlane(from, dir, _nodeDragY, out var p)) return;
        var n = _selPath.Data.nodes[_selNode];
        n.x = p.X; n.z = -p.Z; // keep y; ribbon re-snaps Y to terrain on rebuild
        RebuildPathViz(_selPath);
        // refresh handle position
        var wp = NodeWorldPos(_selPath, n);
        _nodeWorld[_selNode] = wp;
        _handleMM.Multimesh.SetInstanceTransform(_selNode, new GTransform(Basis.Identity, wp));
    }

    void CommitNodeDrag()
    {
        PathEdDragEnd();   // PathEditor.cs: one undo step for multi-node / interest-node drags
        if (_selPath == null || _selNode < 0 || _nodeBefore == null) { _nodeDragging = false; return; }
        var after = _selPath.Data.nodes[_selNode];
        if (after.x != _nodeBefore.x || after.z != _nodeBefore.z || after.y != _nodeBefore.y)
            Push(new PathNodeOp(this, _selPath, _selNode, _nodeBefore, new RustBuild.MapIO.VectorData { x = after.x, y = after.y, z = after.z }));
        _nodeDragging = false; _nodeBefore = null;
    }

}
