using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;

namespace RustBuild;

// IO connection flow (standard map-editor behaviour):
//   • "Connect…" on an output (IO panel) or a CLICK on an output handle starts a wire that follows the mouse (no button
//     held); LEFT CLICK another IO prefab (or one of its input handles) connects it — several free compatible inputs
//     open a small slot menu at the cursor, like the standard connection menu; RIGHT CLICK / Esc cancels. Clicking a
//     non-IO object or an invalid target shows the standard message and keeps the wire on the mouse.
//   • Click a connected handle to pick that wire end up: click another input to re-route it, click empty space (or Del)
//     to disconnect it. Dragging (press-move-release) still works as before.
//   • Visible wire option: the ioentitydata format has no wire path (wires are invisible in game), so optionally a
//     wire_prefab is laid along each new connection (sagging segments, grouped) and removed again with the connection.
public partial class Main
{
    bool _ioClickMode;                 // wire follows the mouse with no button held (connection mode)
    Vector2 _ioPressPos; bool _ioPressMoved, _ioEatRelease;
    bool _ioVisibleWire;
    CheckBox _ioVisibleCb;
    PopupMenu _ioSlotPop; (int src, int slot, int tgt, int oldRec, int oldSlot) _ioPopArgs;
    const int IOPopVisibleId = 1000;
    const float IOWireMatchTol = 0.15f;

    // Main.cs BeginWireFrom / IO panel "Connect…": start a wire from an output that follows the mouse.
    void IOStartWire(int src, int slot)
    {
        if (src < 0 || src >= _io.Count) return;
        if (_ioDrag) IOCancelDrag();
        var d = GetIODef(_io[src].fullPath);
        EnsureSlotCount(_io[src], d);
        if (slot < 0) slot = _io[src].outputs.FindIndex(c => c == null);
        if (slot < 0) slot = 0;
        if (d == null || slot >= d.Outputs.Count) { IOToast("This object has no outputs", true); return; }
        _ioDragType = d.Outputs[slot].Type;
        _ioDrag = true; _ioClickMode = true; _ioPressMoved = true;
        _ioDragSrc = src; _ioDragSlot = slot; _ioDragOldRec = -1; _ioDragOldSlot = -1;
        _wireSource = -1; _wireSlot = -1;
        RebuildIOLines();
        IOUpdateDrag(_ioMouse == Vector2.Zero ? GetViewport().GetVisibleRect().Size * 0.5f : _ioMouse);
        if (_status != null) _status.Text = $"Connect {IOTypeName(_ioDragType)} output '{d.Outputs[slot].Name}' to… LEFT CLICK another IO entity · RIGHT CLICK / Esc cancels";
        GD.Print($"[io] connect mode from #{src} {IoNameOf(_io[src])} out{slot} ({IOTypeName(_ioDragType)})");
    }

    // Wire ends (world) of the connection stored in one slot, or null when the slot is empty / the other end is unknown.
    (Vector3 a, Vector3 b)? IOConnEnds(int rec, bool input, int slot)
    {
        if (rec < 0 || rec >= _io.Count) return null;
        var list = input ? _io[rec].inputs : _io[rec].outputs;
        if (slot < 0 || slot >= list.Count || list[slot] == null) return null;
        var c = list[slot];
        int o = FindRecAt(c.fullPath, c.x, c.y, c.z);
        if (o < 0) return null;
        return input ? (SlotWorld(_io[o], false, c.connectedTo), SlotWorld(_io[rec], true, slot)) : (SlotWorld(_io[rec], false, slot), SlotWorld(_io[o], true, c.connectedTo));
    }

    // ---- visible wires (wire_prefab: unit connector along local Z [-0.5, 0.5], stretched by z scale) ----
    static List<Vector3> IOWirePoints(Vector3 a, Vector3 b)
    {
        float len = a.DistanceTo(b);
        int n = Mathf.Clamp(Mathf.CeilToInt(len / 1.5f), 1, 12);
        var l = new List<Vector3>(n + 1);
        for (int i = 0; i <= n; i++) l.Add(IOSagPoint(a, b, i / (float)n));   // IOWireLook.cs: same curve as the drawn connection
        return l;
    }

    static float DistToPolyline(Vector3 p, List<Vector3> pts)
    {
        float best = float.MaxValue;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i]; var ab = pts[i + 1] - a;
            float t = ab.LengthSquared() < 1e-8f ? 0f : Mathf.Clamp((p - a).Dot(ab) / ab.LengthSquared(), 0f, 1f);
            best = Mathf.Min(best, p.DistanceTo(a + ab * t));
        }
        return best;
    }

    List<Inst> IOFindVisibleWires(Vector3 a, Vector3 b)
    {
        var pts = IOWirePoints(a, b);
        var res = new List<Inst>();
        foreach (var ins in instances)
        {
            if (!IOInTree(ins) || !string.Equals(InstPath(ins), WirePrefabPath, System.StringComparison.OrdinalIgnoreCase)) continue;
            var x = ins.Node.GlobalTransform; var hz = x.Basis.Z * 0.5f;
            if (DistToPolyline(x.Origin - hz, pts) < IOWireMatchTol && DistToPolyline(x.Origin + hz, pts) < IOWireMatchTol) res.Add(ins);
        }
        return res;
    }

    // The game's wire shader sags every piece by 1.1 m × Y-scale (WireThin.cs); the pieces already follow the sag curve, so a
    // small Y-scale keeps each one straight (how mappers straighten wires in the game too).
    const float IOWireSagScale = 0.05f;

    // Lays a visible wire a→b (one group); returns the place ops (already applied).
    List<IUndoable> IOPlaceVisibleWire(Vector3 a, Vector3 b)
    {
        var ops = new List<IUndoable>();
        var go = ResolveDataGo(WirePrefabPath);
        if (go == null) { IOToast("wire_prefab is not in the bundles — no visible wire", true); return ops; }
        var pts = IOWirePoints(a, b);
        int gid = pts.Count > 2 ? ++_groupCounter : 0;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var p0 = pts[i]; var p1 = pts[i + 1]; var dir = p1 - p0; float dist = dir.Length();
            if (dist < 0.01f) continue;
            var z = dir / dist;
            var xa = Vector3.Up.Cross(z); if (xa.LengthSquared() < 1e-4f) xa = Vector3.Right; xa = xa.Normalized();
            var ya = z.Cross(xa).Normalized();
            var mid = (p0 + p1) * 0.5f;
            var node = PlacePrefabXf(go, WirePrefabPath, new GTransform(new Basis(xa, ya, z).ScaledLocal(new Vector3(1f, IOWireSagScale, dist)), mid));
            if (node == null) continue;
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = pool.TryGetId(WirePrefabPath) ?? 0u, MapIndex = -1, IsNew = true, NewPath = WirePrefabPath, Modified = true, GroupId = gid };
            instances.Add(ins); _newPlacements.Add(WirePrefabPath);
            ops.Add(new PlaceOp(this, ins, world));
        }
        if (gid != 0 && ops.Count > 0) _customGroupNames[gid] = "visible IO wire";
        return ops;
    }

    List<IUndoable> IORemoveVisibleWires((Vector3 a, Vector3 b)? ends)
    {
        var ops = new List<IUndoable>();
        if (ends == null) return ops;
        foreach (var w in IOFindVisibleWires(ends.Value.a, ends.Value.b))
        {
            var parent = w.Node.GetParent() as Node3D;
            if (parent == null) continue;
            w.Deleted = true; deletedMapIndices.Add(w.MapIndex);
            parent.RemoveChild(w.Node);
            ops.Add(new DeleteOp(this, w, parent));
        }
        return ops;
    }

    void IOPushWithIO(string label, List<IOEntityRec> before, List<IUndoable> extra)
    {
        _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel();
        var eop = new EntityOp<IOEntityRec>(label, _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); });
        if (extra.Count == 0) Push(eop);
        else { var all = new List<IUndoable> { eop }; all.AddRange(extra); Push(new CompositeOp(label, all)); }
    }

    // Connect src output → tgt input (re-route: the input end that was picked up is freed first). One undo step,
    // including the visible wire prefabs laid / removed.
    bool IOConnect(int src, int slot, int tgt, int tslot, int oldRec, int oldSlot)
    {
        if (src < 0 || tgt < 0 || src >= _io.Count || tgt >= _io.Count || src == tgt) return false;
        var a = _io[src]; var b = _io[tgt];
        var ad = GetIODef(a.fullPath); var bd = GetIODef(b.fullPath);
        EnsureSlotCount(a, ad); EnsureSlotCount(b, bd);
        if (slot < 0 || slot >= a.outputs.Count || tslot < 0 || tslot >= b.inputs.Count) return false;
        var before = _io.Select(x => x.Clone()).ToList();
        var extra = new List<IUndoable>();
        var gone = new List<(Vector3, Vector3)?> { IOConnEnds(src, false, slot), IOConnEnds(tgt, true, tslot) };
        if (oldRec >= 0 && oldSlot >= 0) gone.Add(IOConnEnds(oldRec, true, oldSlot));
        foreach (var g in gone) extra.AddRange(IORemoveVisibleWires(g));
        if (oldRec >= 0 && oldSlot >= 0) ClearIOSlot(oldRec, true, oldSlot);
        ClearIOSlot(src, false, slot);
        ClearIOSlot(tgt, true, tslot);
        int type = bd != null && tslot < bd.Inputs.Count ? bd.Inputs[tslot].Type : (ad != null && slot < ad.Outputs.Count ? ad.Outputs[slot].Type : 0);
        a.outputs[slot] = new IOConn { fullPath = b.fullPath, x = b.ux, y = b.uy, z = b.uz, input = false, connectedTo = tslot, type = type };
        b.inputs[tslot] = new IOConn { fullPath = a.fullPath, x = a.ux, y = a.uy, z = a.uz, input = true, connectedTo = slot, type = type };
        if (_ioVisibleWire) extra.AddRange(IOPlaceVisibleWire(SlotWorld(a, false, slot), SlotWorld(b, true, tslot)));
        IOPushWithIO(oldRec >= 0 ? "io re-route" : "io wire", before, extra);
        GD.Print($"[io] wired #{src} {IoNameOf(a)} out{slot} -> #{tgt} {IoNameOf(b)} in{tslot} ({IOTypeName(type)}){(_ioVisibleWire ? " +visible wire" : "")}");
        IOToast($"connected {IoNameOf(a)} {IOSlotLabel(ad.Outputs, slot)} → {IoNameOf(b)} {IOSlotLabel(bd.Inputs, tslot)}", false);
        return true;
    }

    // Disconnect one slot (IO panel ✕, picked-up wire dropped on nothing). One undo step incl. visible wire removal.
    void IODisconnectSlot(int rec, bool input, int slot)
    {
        if (rec < 0 || rec >= _io.Count) return;
        var before = _io.Select(x => x.Clone()).ToList();
        var extra = IORemoveVisibleWires(IOConnEnds(rec, input, slot));
        ClearIOSlot(rec, input, slot);
        IOPushWithIO("io disconnect", before, extra);
    }

    // Slot menu at the cursor: the target's free inputs of the wire's type (standard connection menu), plus the
    // visible-wire toggle.
    void IOSlotPopup(int src, int slot, int tgt, int oldRec, int oldSlot, Vector2 at)
    {
        var td = GetIODef(_io[tgt].fullPath); var sd = GetIODef(_io[src].fullPath);
        if (td == null || sd == null) return;
        if (_ioSlotPop == null)
        {
            _ioSlotPop = new PopupMenu { Name = "IOSlotPopup", HideOnCheckableItemSelection = false };
            _ioSlotPop.IdPressed += id =>
            {
                if (id == IOPopVisibleId) { IOSetVisibleWire(!_ioVisibleWire); _ioSlotPop.SetItemChecked(_ioSlotPop.GetItemIndex(IOPopVisibleId), _ioVisibleWire); return; }
                var (s, o, t, orec, oslot) = _ioPopArgs;
                if (s >= 0 && t >= 0 && s < _io.Count && t < _io.Count) IOConnect(s, o, t, (int)id, orec, oslot);
                _ioPopArgs = (-1, -1, -1, -1, -1);
            };
            AddChild(_ioSlotPop);
        }
        int type = sd.Outputs[slot].Type;
        var tr = _io[tgt];
        EnsureSlotCount(tr, td);
        _ioSlotPop.Clear();
        _ioSlotPop.AddItem($"{IoNameOf(tr)} — connect to input:", 2000);
        _ioSlotPop.SetItemDisabled(0, true);
        _ioSlotPop.AddSeparator();
        int n = 0;
        for (int k = 0; k < td.Inputs.Count; k++)
        {
            bool moving = oldRec == tgt && oldSlot == k;
            if (td.Inputs[k].Type != type || (tr.inputs[k] != null && !moving)) continue;
            _ioSlotPop.AddItem($"{IOSlotLabel(td.Inputs, k)}   [{IOTypeName(type)}]", k); n++;
        }
        _ioSlotPop.AddSeparator();
        _ioSlotPop.AddCheckItem("Visible wire (place wire prefab)", IOPopVisibleId);
        _ioSlotPop.SetItemChecked(_ioSlotPop.GetItemIndex(IOPopVisibleId), _ioVisibleWire);
        _ioPopArgs = (src, slot, tgt, oldRec, oldSlot);
        _ioSlotPop.ResetSize();
        _ioSlotPop.Position = new Vector2I((int)at.X + 6, (int)at.Y + 6);
        _ioSlotPop.Popup();
        if (_status != null) _status.Text = $"choose the input of {IoNameOf(tr)} ({n} free)";
        GD.Print($"[io] slot menu for #{tgt} {IoNameOf(tr)}: {n} free {IOTypeName(type)} input(s)");
    }

    // The IO panel pops up for every IO selection; when it covers the entity's slot handles on screen it moves to the
    // other side of the view (or the top) so the handles stay clickable.
    void IOKeepPanelClear()
    {
        if (_ioPanel == null || !_ioPanel.Visible || _cam == null || _ioHandles.Count == 0) return;
        var pts = _ioHandles.Select(h => HandleScreen(h, out var sp) ? sp : new Vector2(float.NaN, 0)).Where(p => !float.IsNaN(p.X)).ToList();
        if (pts.Count == 0) return;
        var r = new Rect2(pts[0], Vector2.Zero); foreach (var p in pts) r = r.Expand(p);
        r = r.Grow(60f);
        var pr = _ioPanel.GetGlobalRect();
        if (!pr.Intersects(r)) return;
        var vs = GetViewport().GetVisibleRect().Size;
        float left = 8f, right = vs.X - pr.Size.X - 8f;
        var cand = new[] { new Vector2(r.GetCenter().X > vs.X * 0.5f ? left : right, pr.Position.Y), new Vector2(r.GetCenter().X > vs.X * 0.5f ? right : left, pr.Position.Y), new Vector2(pr.Position.X, 44f), new Vector2(r.GetCenter().X > vs.X * 0.5f ? left : right, 44f) };
        foreach (var c in cand)
            if (!new Rect2(c, pr.Size).Intersects(r)) { _ioPanel.Position = c; GD.Print($"[io] IO panel moved to {c} (was covering the slot handles)"); return; }
    }

    void IOSetVisibleWire(bool on)
    {
        _ioVisibleWire = on;
        if (_ioVisibleCb != null && GodotObject.IsInstanceValid(_ioVisibleCb)) _ioVisibleCb.SetPressedNoSignal(on);
    }


}
