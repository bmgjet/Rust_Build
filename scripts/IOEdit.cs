using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;

namespace RustBuild;

// Standard map-editor IO editing (IO tool panel, connection manager and connection menu):
//   • Selecting any placed prefab that carries an IOEntity shows the IO panel (type-specific settings + input/output
//     connection lists) and slot handles in the viewport: green = inputs, orange = outputs, bright = connected.
//   • Drag from an output handle → a rubber-band wire follows the cursor and snaps to the input handles of the IO
//     prefab under it; release on an input handle (or on the prefab body → slot menu when ambiguous) wires it.
//     Dragging the end of an existing wire (either handle) re-routes it; dropping it on nothing removes it.
//     RMB / Esc cancels. Validation + messages follow the standard editor (IO.* messages): not an IO entity, no inputs, no
//     compatible slots, no free input slots, already connected to the target, plus self/occupied/type mismatch.
//   • The ioentitydata format (SerializedConnectionData) has no bend points or wire colours, so wires are drawn
//     from slot to slot and coloured by IO type like the standard connection materials.
public partial class Main
{
    sealed class IOHandle { public int Rec; public bool Input; public int Slot; public MeshInstance3D Mi; public Label3D Lbl; public StandardMaterial3D Mat; public Color Col; }
    readonly List<IOHandle> _ioHandles = new();      // selected entity, all slots
    readonly List<IOHandle> _ioTgtHandles = new();   // drag target, inputs only
    Node3D _ioTgtRoot; int _ioTgtFor = -1;
    bool _ioDrag; int _ioDragSrc = -1, _ioDragSlot = -1, _ioDragType;
    int _ioDragOldRec = -1, _ioDragOldSlot = -1;     // re-route: input end being moved (-1 = new wire)
    int _ioHoverRec = -1, _ioHoverSlot = -1; bool _ioHoverNonIO;
    Vector2 _ioMouse; Transform3D _ioRubberCam;
    MeshInstance3D _ioRubber; ImmediateMesh _ioRubberMesh;
    Inst _ioLastSel; bool _ioAutoShown;
    double _ioSyncT; readonly Dictionary<IOEntityRec, Vector3> _ioLastPos = new();
    PanelContainer _ioToastPanel; Label _ioToastLbl; double _ioToastT;
    string _ioLastMsg = "";
    const float IOHandlePx = 13f;

    // IO records need their prefab in the scene: undone placements keep Deleted=false but leave the tree
    static bool IOInTree(Inst ins) => InstAlive(ins) && ins.Node.IsInsideTree();

    void IOEditReset()
    {
        _ioDrag = false; _ioDragSrc = _ioDragSlot = -1; _ioDragOldRec = _ioDragOldSlot = -1;
        _ioHandles.Clear(); _ioTgtHandles.Clear(); _ioTgtRoot = null; _ioTgtFor = -1; _ioRubber = null; _ioRubberMesh = null;
        _ioLastSel = null; _ioLastPos.Clear(); _ioLaidOut.Clear();
        if (_ioToastPanel != null && GodotObject.IsInstanceValid(_ioToastPanel)) _ioToastPanel.Visible = false;
    }

    // ---- defaults for a new record, read from the prefab's IOEntity fields (what the standard SerializedIOEntity copies) ----
    void IOApplyDefaults(IOEntityRec r, IODef d)
    {
        if (d?.Fields == null) return;
        var f = d.Fields; string cls = d.Class ?? "";
        int I(string k, int def) { try { return f.Contains(k) ? System.Convert.ToInt32(f[k]) : def; } catch { return def; } }
        float F(string k, float def) { try { return f.Contains(k) ? System.Convert.ToSingle(f[k]) : def; } catch { return def; } }
        bool B(string k) { try { return f.Contains(k) && System.Convert.ToBoolean(f[k]); } catch { return false; } }
        string S(string k) => f.Contains(k) ? f[k] as string ?? "" : "";
        if (IOIs(cls, "CardReader")) { r.accessLevel = System.Math.Clamp(I("accessLevel", r.accessLevel + 1) - 1, 0, 2); r.timerLength = F("accessDuration", r.timerLength); }   // the prefab has Rust's 1..3, the record 0..2 (CardReaderLevels.cs)
        if (IOIs(cls, "DoorManipulator")) r.doorEffect = I("powerAction", 0);
        if (IOIs(cls, "TimerSwitch")) r.timerLength = F("timerLength", r.timerLength);
        if (IOIs(cls, "PressButton")) r.timerLength = F("pressDuration", r.timerLength);   // tp31: the button's field (5 s); 0 = 0.25 s on servers
        if (IOIs(cls, "RFBroadcaster") || IOIs(cls, "RFReceiver")) r.frequency = I("frequency", r.frequency);
        if (IOIs(cls, "ElectricalBranch")) r.branchAmount = I("branchAmount", r.branchAmount);
        if (IOIs(cls, "PowerCounter")) { r.targetCounterNumber = I("targetCounterNumber", r.targetCounterNumber); r.counterPassthrough = B("showPassthrough"); }
        if (IOIs(cls, "AutoTurret")) { r.unlimitedAmmo = B("unlimitedAmmo"); r.peaceKeeper = B("peaceKeeper"); }
        if (IOIs(cls, "CCTV_RC")) r.rcIdentifier = S("rcIdentifier");
        if (IOIs(cls, "Elevator")) r.floors = System.Math.Max(1, I("floors", 1));
        if (IOIs(cls, "Telephone")) r.phoneName = S("phoneName");
    }
    // class family test (NPCAutoTurret is an AutoTurret, ElevatorStatic an Elevator, CCTV_RC subclasses …)
    static bool IOIs(string cls, string fam) => !string.IsNullOrEmpty(cls) && (cls == fam || cls.EndsWith(fam) || cls.StartsWith(fam));

    // ---- selection: a selected IO prefab shows the IO panel + its slot handles (standard IO tool panel behaviour) ----
    void IOOnPrimarySelect(Inst ins)
    {
        if (ins == _ioLastSel) return;
        _ioLastSel = ins;
        if (_ioDrag) IOCancelDrag();
        int ix = -1;
        if (IOInTree(ins) && bundles != null && GetIODef(InstPath(ins)) != null)
        {
            bool dirty = _ioDirty;
            ix = EnsureRec(ins);
            _ioDirty = dirty;   // selecting alone must not rewrite the blob
        }
        if (ix >= 0)
        {
            bool wasVisible = _ioPanel != null && _ioPanel.Visible;
            SelectIO(ix);
            if (!wasVisible) _ioAutoShown = true;
            IOKeepPanelClear();
        }
        else
        {
            if (_ioAutoShown && !_ioMode && _ioPanel != null) _ioPanel.Visible = false;
            _ioAutoShown = false;
            RebuildIOHandles();
            if (_ioSelectedOnly) RebuildIOLines();
        }
    }

    bool IOOtherToolActive => _playMode || _sculptMode || _paintMode || _tunnelMode || _brushMode || _npcMode || _vehicleMode || _newPathMode || _fillMode || _scatterMode || _wireMode || _customMode || _autoTexMode;

    // ---- slot handles ----
    void RebuildIOHandlesEx()
    {
        if (_ioHandleRoot != null) { _ioHandleRoot.QueueFree(); _ioHandleRoot = null; }
        _ioHandles.Clear();
        int sel = IOSelected;
        if (sel < 0 || world == null) return;
        bool show = _ioMode || (!IOOtherToolActive && _selected != null && _io[sel].Inst == _selected);
        if (!show) return;
        _ioHandleRoot = new Node3D { Name = "IOHandles" };
        world.AddChild(_ioHandleRoot);
        AddIOHandles(_ioHandleRoot, _ioHandles, sel, true, true);
    }

    void AddIOHandles(Node3D root, List<IOHandle> list, int ri, bool inputs, bool outputs)
    {
        var r = _io[ri];
        var def = GetIODef(r.fullPath);
        if (def == null) return;
        void Add(bool input, int i, IOSlotDef s)
        {
            var conn = input ? r.inputs : r.outputs;
            bool used = i < conn.Count && conn[i] != null;
            var baseCol = input ? new Color(0.3f, 1f, 0.4f) : new Color(1f, 0.6f, 0.2f);
            var col = used ? baseCol : baseCol.Darkened(0.55f);
            var mat = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = col, NoDepthTest = true, RenderPriority = 2 };
            var mi = new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.5f, Height = 1f, RadialSegments = 12, Rings = 6 }, MaterialOverride = mat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
            root.AddChild(mi);
            mi.GlobalPosition = SlotWorld(r, input, i);
            string tn = s.Type != 0 ? $" [{IOTypeName(s.Type)}]" : "";
            var lbl = new Label3D
            {
                Text = $"{IOSlotLabel(input ? def.Inputs : def.Outputs, i)}{tn}", FontSize = 30, PixelSize = 0.0007f, FixedSize = true, Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
                NoDepthTest = true, Modulate = baseCol, OutlineSize = 8, RenderPriority = 3,
                HorizontalAlignment = input ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Offset = new Vector2(input ? -22f : 22f, 0f),
            };
            root.AddChild(lbl);
            lbl.GlobalPosition = mi.GlobalPosition;
            list.Add(new IOHandle { Rec = ri, Input = input, Slot = i, Mi = mi, Lbl = lbl, Mat = mat, Col = col });
        }
        if (inputs) for (int i = 0; i < def.Inputs.Count; i++) Add(true, i, def.Inputs[i]);
        if (outputs) for (int i = 0; i < def.Outputs.Count; i++) Add(false, i, def.Outputs[i]);
    }

    void SetTargetHandles(int ri)
    {
        if (ri == _ioTgtFor) return;
        _ioTgtFor = ri;
        if (_ioTgtRoot != null && GodotObject.IsInstanceValid(_ioTgtRoot)) _ioTgtRoot.QueueFree();
        _ioTgtRoot = null; _ioTgtHandles.Clear();
        if (ri < 0 || world == null || _ioHandles.Any(h => h.Rec == ri)) return;
        _ioTgtRoot = new Node3D { Name = "IOTargetHandles" };
        world.AddChild(_ioTgtRoot);
        AddIOHandles(_ioTgtRoot, _ioTgtHandles, ri, true, false);
    }

    IEnumerable<IOHandle> AllHandles() => _ioHandles.Concat(_ioTgtHandles);

    // Monument/puzzle IO prefabs (io/electric/switches/*, static generators…) serialize every handlePosition as zero, so all
    // slots would sit on one point. Other editors wire to the first renderer's bounds centre; here the slots are fanned
    // out beside the prefab's local mesh bounds instead (inputs on -X, outputs on +X, stacked vertically) so each one can be
    // grabbed. Computed once per prefab path from the first live instance; prefabs with real handles are left alone.
    readonly HashSet<IODef> _ioLaidOut = new();
    void IOEnsureLayout(IODef def, Inst ins)
    {
        if (def == null || _ioLaidOut.Contains(def) || !IOInTree(ins)) return;
        _ioLaidOut.Add(def);
        var all = def.Inputs.Concat(def.Outputs).ToList();
        if (all.Count == 0) return;
        bool degenerate = all.Count(s => s.Handle.LengthSquared() < 1e-6f) > 0
            || all.Select(s => s.Handle).Distinct().Count() < all.Count;
        if (!degenerate) return;
        var inv = ins.Node.GlobalTransform.AffineInverse();
        bool any = false; Vector3 lo = default, hi = default;
        foreach (var n in ins.Node.FindChildren("*", "MeshInstance3D", true, false))
        {
            if (n is not MeshInstance3D mi || !mi.Visible || mi.Mesh == null || mi.CastShadow == GeometryInstance3D.ShadowCastingSetting.ShadowsOnly) continue;
            var b = mi.GetAabb(); var x = inv * mi.GlobalTransform;
            for (int c = 0; c < 8; c++)
            {
                var w = x * (b.Position + new Vector3((c & 1) != 0 ? b.Size.X : 0, (c & 2) != 0 ? b.Size.Y : 0, (c & 4) != 0 ? b.Size.Z : 0));
                if (!any) { lo = hi = w; any = true; }
                else { lo = new Vector3(Mathf.Min(lo.X, w.X), Mathf.Min(lo.Y, w.Y), Mathf.Min(lo.Z, w.Z)); hi = new Vector3(Mathf.Max(hi.X, w.X), Mathf.Max(hi.Y, w.Y), Mathf.Max(hi.Z, w.Z)); }
            }
        }
        if (!any || (hi - lo).Length() > 40f) { lo = new Vector3(-0.2f, 0f, -0.2f); hi = new Vector3(0.2f, 0.6f, 0.2f); }
        var ctr = (lo + hi) * 0.5f; var size = hi - lo;
        void Fan(List<IOSlotDef> slots, float side)
        {
            int n = slots.Count; if (n == 0) return;
            float step = Mathf.Clamp(size.Y * 0.9f / n, 0.07f, 0.25f);
            float x = side < 0 ? lo.X - 0.06f : hi.X + 0.06f;
            for (int k = 0; k < n; k++) slots[k].Handle = new Vector3(x, ctr.Y + ((n - 1) * 0.5f - k) * step, ctr.Z);
        }
        Fan(def.Inputs, -1f); Fan(def.Outputs, 1f);
    }

    static string IOSlotLabel(List<IOSlotDef> slots, int i)
    {
        var s = slots[i];
        bool dup = slots.Count(o => o.Name == s.Name) > 1;
        return dup ? $"{s.Name} {i + 1}" : s.Name;
    }

    bool HandleScreen(IOHandle h, out Vector2 sp)
    {
        sp = default;
        if (_cam == null || h.Mi == null || !GodotObject.IsInstanceValid(h.Mi) || !h.Mi.IsInsideTree()) return false;
        var p = h.Mi.GlobalPosition;
        if (_cam.IsPositionBehind(p)) return false;
        sp = _cam.UnprojectPosition(p);
        return true;
    }

    IOHandle HandleAt(Vector2 mouse, IEnumerable<IOHandle> set)
    {
        IOHandle best = null; float bd = IOHandlePx * IOHandlePx;
        foreach (var h in set)
        {
            if (!HandleScreen(h, out var sp)) continue;
            float d = sp.DistanceSquaredTo(mouse);
            if (d <= bd) { bd = d; best = h; }
        }
        return best;
    }

    // ---- per frame: keep handles on their slots at a constant screen size, hover tint, follow moved prefabs ----
    void IOEditTick(double delta)
    {
        if (_cam == null) return;
        DcCheckTick(delta);   // DoorControllerCheck.cs: door controller placement check
        if (_ioToastPanel != null && _ioToastPanel.Visible && (_ioToastT -= delta) <= 0) _ioToastPanel.Visible = false;
        if (_io.Count == 0) return;
        if (_ioDrag && _ioDragSrc >= 0 && _ioDragSrc < _io.Count && _cam.GlobalTransform != _ioRubberCam) { _ioRubberCam = _cam.GlobalTransform; IOUpdateDrag(_ioMouse); }
        if (_ioHandles.Count == 0 && _ioTgtHandles.Count == 0) { Pf2IoSweepTick(delta); return; }   // no handles: nothing to place, tint or declutter
        var vp = GetViewport().GetVisibleRect().Size;
        float pxWorld = 2f * Mathf.Tan(Mathf.DegToRad(_cam.Fov) * 0.5f) / Mathf.Max(1f, vp.Y);
        var mouse = GetViewport().GetMousePosition();
        var hot = _ioDrag ? null : HandleAt(mouse, _ioHandles);
        foreach (var h in AllHandles())
        {
            if (h.Mi == null || !GodotObject.IsInstanceValid(h.Mi)) continue;
            if (h.Rec < 0 || h.Rec >= _io.Count) continue;
            var p = SlotWorld(_io[h.Rec], h.Input, h.Slot);
            h.Mi.GlobalPosition = p; h.Lbl.GlobalPosition = p;
            float d = Mathf.Max(0.05f, _cam.GlobalPosition.DistanceTo(p));
            bool hl = h == hot || (_ioDrag && h.Rec == _ioHoverRec && h.Slot == _ioHoverSlot && h.Input) || (_ioDrag && !h.Input && h.Rec == _ioDragSrc && h.Slot == _ioDragSlot);
            h.Mi.Scale = Vector3.One * d * pxWorld * (hl ? 1.6f : 1f) * IOHandlePx;
            h.Mat.AlbedoColor = hl ? new Color(1f, 1f, 1f) : h.Col;
        }
        // declutter: a slot's name is shown only when its handle is apart from the others on screen, or hovered/targeted
        var hs = AllHandles().Where(h => h.Lbl != null && GodotObject.IsInstanceValid(h.Lbl)).ToList();
        var sps = hs.Select(h => HandleScreen(h, out var sp) ? sp : new Vector2(float.NaN, float.NaN)).ToList();
        for (int i = 0; i < hs.Count; i++)
        {
            bool apart = true;
            for (int j = 0; j < hs.Count && apart; j++)
            {
                if (j == i) continue;
                if (hs[j].Input == hs[i].Input) { if (sps[i].DistanceSquaredTo(sps[j]) < 15f * 15f) apart = false; continue; }
                // input labels extend left of their handle, output labels right: they collide when an input sits right of an output
                Vector2 pi = hs[i].Input ? sps[i] : sps[j], po = hs[i].Input ? sps[j] : sps[i];
                if (Mathf.Abs(pi.Y - po.Y) < 14f && pi.X > po.X - 10f && pi.X - po.X < 260f) apart = false;
            }
            bool hl = hs[i] == hot || (_ioDrag && hs[i].Input && hs[i].Rec == _ioHoverRec && hs[i].Slot == _ioHoverSlot);
            hs[i].Lbl.Visible = apart || hl;
        }
        Pf2IoSweepTick(delta);
    }

    // Follow moved prefabs: every 0.2 s a pass over _io compares each record's position with the last one seen; any
    // change redraws the wires once, at the end of the pass. Up to 64 records the pass is one frame (as it always was);
    // a bigger map spreads it over about 0.1 s (SweepCount, BackgroundSaver.cs) instead of one long frame.
    int _pf2IoSweep = -1; bool _pf2IoMoved;
    void Pf2IoSweepTick(double delta)
    {
        _ioSyncT -= delta;
        if (_pf2IoSweep < 0 && _ioSyncT <= 0) { _ioSyncT = 0.2; _pf2IoSweep = 0; _pf2IoMoved = false; }
        if (_pf2IoSweep < 0) return;
        int end = Mathf.Min(_io.Count, _pf2IoSweep + SweepCount(_io.Count, delta, 0.1, 64, Mathf.Max(64, _io.Count)));
        for (; _pf2IoSweep < end; _pf2IoSweep++)
        {
            var r = _io[_pf2IoSweep];
            Vector3 p = IOInTree(r.Inst) ? r.Inst.Node.GlobalTransform.Origin : new Vector3(float.NaN, 0, 0);
            if (!_ioLastPos.TryGetValue(r, out var q) || !(q == p || (float.IsNaN(q.X) && float.IsNaN(p.X)))) { _ioLastPos[r] = p; _pf2IoMoved = true; }
        }
        if (_pf2IoSweep < _io.Count) return;   // the rest of the pass next frame
        _pf2IoSweep = -1;
        if (_ioLastPos.Count > _io.Count * 2 + 16) _ioLastPos.Clear();
        if (_pf2IoMoved && !_ioDrag) RebuildIOLines();
    }

    // ---- input: handle press starts a wire drag; motion/release/cancel while dragging ----
    bool IOEditInput(InputEvent e)
    {
        if (e is InputEventMouse em) _ioMouse = em.Position;
        if (!_ioDrag && e is InputEventMouseButton ep && ep.Pressed && ep.ButtonIndex == MouseButton.Left) _ioEatRelease = false;
        if (_ioEatRelease && e is InputEventMouseButton er && er.ButtonIndex == MouseButton.Left && !er.Pressed) { _ioEatRelease = false; return true; }
        if (_ioDrag)
        {
            if (e is InputEventMouseMotion mm)
            {
                if (!_ioPressMoved && mm.Position.DistanceTo(_ioPressPos) > 6f) _ioPressMoved = true;
                IOUpdateDrag(mm.Position); return true;
            }
            if (e is InputEventMouseButton b && b.Pressed && b.ButtonIndex == MouseButton.Right) { IOCancelDrag(); IOToast("wire cancelled", false); return true; }
            if (e is InputEventKey k && k.Pressed && KB("edit.escape", k)) { IOCancelDrag(); IOToast("wire cancelled", false); return true; }
            if (e is InputEventKey kd && kd.Pressed && KB("edit.delete", kd) && _ioClickMode)
            {
                int s0 = _ioDragSrc, o0 = _ioDragSlot, r0 = _ioDragOldRec;
                IOCancelDrag();
                if (r0 >= 0) { IODisconnectSlot(s0, false, o0); IOToast("wire disconnected", false); }
                return true;
            }
            if (e is InputEventMouseButton lb && lb.ButtonIndex == MouseButton.Left)
            {
                if (!_ioClickMode && !lb.Pressed)
                {
                    // press + release on the handle without moving = click: keep the wire on the mouse (connect mode)
                    if (!_ioPressMoved && lb.Position.DistanceTo(_ioPressPos) <= 6f)
                    {
                        _ioClickMode = true;
                        if (_status != null) _status.Text = _ioDragOldRec >= 0 ? "wire picked up: LEFT CLICK an input to re-route · click empty space / Del disconnects · RIGHT CLICK / Esc cancels"
                                                                              : "LEFT CLICK another IO entity to connect · RIGHT CLICK / Esc cancels";
                        return true;
                    }
                    IOUpdateDrag(lb.Position); IOFinishDrag(lb.Position); return true;
                }
                if (_ioClickMode && lb.Pressed) { _ioEatRelease = true; IOUpdateDrag(lb.Position); IOFinishDrag(lb.Position); return true; }
                return true;
            }
            return e is InputEventMouseButton;
        }
        if (_captured || e is not InputEventMouseButton p || p.ButtonIndex != MouseButton.Left || !p.Pressed || BoxModHeld()) return false;
        if (_ioHandles.Count == 0) return false;
        var h = HandleAt(p.Position, _ioHandles);
        if (h == null) return false;
        _ioPressPos = p.Position; _ioPressMoved = false; _ioClickMode = false;
        return IOBeginDrag(h, p.Position);
    }

    bool IOBeginDrag(IOHandle h, Vector2 mouse)
    {
        var r = _io[h.Rec];
        int src = h.Rec, slot = h.Slot; int oldRec = -1, oldSlot = -1;
        if (h.Input)
        {
            var c = h.Slot < r.inputs.Count ? r.inputs[h.Slot] : null;
            if (c == null) { IOToast("Drag from an output slot (orange) to an input", false); return true; }
            src = FindRecAt(c.fullPath, c.x, c.y, c.z);
            if (src < 0) { IOToast("the connected source entity is not on the map", true); return true; }
            slot = c.connectedTo; oldRec = h.Rec; oldSlot = h.Slot;
        }
        else
        {
            var c = h.Slot < r.outputs.Count ? r.outputs[h.Slot] : null;
            if (c != null) { oldRec = FindRecAt(c.fullPath, c.x, c.y, c.z); oldSlot = oldRec >= 0 ? c.connectedTo : -1; }
        }
        var sd = GetIODef(_io[src].fullPath);
        _ioDragType = sd != null && slot >= 0 && slot < sd.Outputs.Count ? sd.Outputs[slot].Type : 0;
        _ioDrag = true; _ioDragSrc = src; _ioDragSlot = slot; _ioDragOldRec = oldRec; _ioDragOldSlot = oldSlot;
        _wireSource = -1; _wireSlot = -1;
        RebuildIOLines();
        IOUpdateDrag(mouse);
        GD.Print($"[io] drag {(oldRec >= 0 ? "re-route" : "new wire")} from #{src} {IoNameOf(_io[src])} out{slot} ({IOTypeName(_ioDragType)})");
        return true;
    }

    // IO record under the cursor: input handles of nearby IO entities first, then the first IO prefab hit by the ray.
    void IOUpdateDrag(Vector2 mouse)
    {
        _ioMouse = mouse;
        _ioHoverRec = -1; _ioHoverSlot = -1; _ioHoverNonIO = false;
        var h = HandleAt(mouse, _ioTgtHandles.Where(x => x.Input)) ?? HandleAt(mouse, _ioHandles.Where(x => x.Input && x.Rec != _ioDragSrc));
        if (h != null) { _ioHoverRec = h.Rec; _ioHoverSlot = h.Slot; }
        else
        {
            // nearby IO entities: their handles may stick out of the mesh AABB
            int near = -1; float nd = 260f * 260f;
            for (int i = 0; i < _io.Count; i++)
            {
                var r = _io[i];
                if (i == _ioDragSrc || !IOInTree(r.Inst)) continue;
                var o = r.Inst.Node.GlobalTransform.Origin;
                if (_cam.IsPositionBehind(o)) continue;
                float d = _cam.UnprojectPosition(o).DistanceSquaredTo(mouse);
                if (d < nd && _cam.GlobalPosition.DistanceTo(o) < 120f) { nd = d; near = i; }
            }
            foreach (var (ins, _) in PickAll(mouse))
            {
                if (GetIODef(InstPath(ins)) == null) { _ioHoverNonIO = true; continue; }
                bool dirty = _ioDirty; int ri = EnsureRec(ins); _ioDirty = dirty;
                if (ri >= 0) { _ioHoverRec = ri; _ioHoverNonIO = false; }
                break;
            }
            int show = _ioHoverRec >= 0 ? _ioHoverRec : near;
            if (show >= 0 && show != _ioDragSrc) SetTargetHandles(show);
            var h2 = HandleAt(mouse, _ioTgtHandles);
            if (h2 != null) { _ioHoverRec = h2.Rec; _ioHoverSlot = h2.Slot; }
        }
        if (_ioHoverRec >= 0 && _ioHoverRec != _ioDragSrc) SetTargetHandles(_ioHoverRec);
        DrawRubber();
    }

    void DrawRubber()
    {
        if (world == null || _cam == null) return;
        if (_ioRubber == null || !GodotObject.IsInstanceValid(_ioRubber))
        {
            _ioRubberMesh = new ImmediateMesh();
            _ioRubber = new MeshInstance3D
            {
                Name = "IORubberWire", Mesh = _ioRubberMesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                MaterialOverride = IOLineMaterial(true),
            };
            world.AddChild(_ioRubber);
        }
        var a = SlotWorld(_io[_ioDragSrc], false, _ioDragSlot);
        Vector3 b;
        string err = IOValidate(_ioDragSrc, _ioDragSlot, _ioHoverRec, _ioHoverSlot, _ioHoverNonIO, out int chosen);
        if (_ioHoverRec >= 0 && (_ioHoverSlot >= 0 || chosen >= 0)) b = SlotWorld(_io[_ioHoverRec], true, _ioHoverSlot >= 0 ? _ioHoverSlot : chosen);
        else if (_ioHoverRec >= 0 && IOInTree(_io[_ioHoverRec].Inst)) b = _io[_ioHoverRec].Inst.Node.GlobalTransform.Origin + Vector3.Up * 0.5f;
        else
        {
            var o = _cam.ProjectRayOrigin(_ioMouse); var d = _cam.ProjectRayNormal(_ioMouse);
            float dist = Mathf.Clamp(_cam.GlobalPosition.DistanceTo(a), 2f, 60f);
            b = RayTerrain(o, d, out var hit) && hit.DistanceTo(o) < dist * 1.6f ? hit : o + d * dist;
        }
        var col = _ioHoverRec < 0 && !_ioHoverNonIO ? IOTypeColor(_ioDragType) : (err == null ? new Color(0.3f, 1f, 0.35f) : new Color(1f, 0.25f, 0.2f));
        IODrawRubberTube(_ioRubberMesh, a, b, col);   // IOWireLook.cs: same thin sagging cable as the finished wire, drawn on top
        _ioRubber.Visible = true;
        if (_status != null) _status.Text = err ?? (_ioHoverRec >= 0 ? $"release to connect to {IoNameOf(_io[_ioHoverRec])}" : (_ioDragOldRec >= 0 ? "release on nothing to remove the wire · RMB/Esc cancels" : "drag onto an IO prefab input · RMB/Esc cancels"));
    }

    void IOEndDragVisuals()
    {
        _ioDrag = false; _ioClickMode = false;
        if (_ioRubber != null && GodotObject.IsInstanceValid(_ioRubber)) _ioRubber.Visible = false;
        SetTargetHandles(-1);
    }

    void IOCancelDrag()
    {
        IOEndDragVisuals();
        _ioDragSrc = _ioDragSlot = -1; _ioDragOldRec = _ioDragOldSlot = -1;
        RebuildIOLines();
    }

    // Standard check order: NoIOComponent, NoInput, NoCompatibleSlots, InputLimit, AlreadyConnected;
    // plus a specific slot: type mismatch / occupied. chosen = the input slot to wire (-2 = several free → ask).
    string IOValidate(int src, int srcSlot, int tgt, int tgtSlot, bool nonIO, out int chosen)
    {
        chosen = -1;
        if (tgt < 0) return nonIO ? "This object is not a IO entity" : null;
        if (tgt == src) return "You can not connect an IO entity to itself";
        var tr = _io[tgt]; var td = GetIODef(tr.fullPath);
        if (td == null || td.Inputs.Count == 0) return "This object does not accept incoming connections";
        EnsureSlotCount(tr, td);
        var sd = GetIODef(_io[src].fullPath);
        int type = sd != null && srcSlot >= 0 && srcSlot < sd.Outputs.Count ? sd.Outputs[srcSlot].Type : 0;
        if (!td.Inputs.Any(s => s.Type == type)) return $"The selected IO entity does not allow {IOTypeName(type)} type connections";
        bool Moving(int k) => _ioDrag && _ioDragOldRec == tgt && _ioDragOldSlot == k && _ioDragSrc == src && _ioDragSlot == srcSlot;
        bool Occupied(int k) => k < tr.inputs.Count && tr.inputs[k] != null && !Moving(k);
        var free = Enumerable.Range(0, td.Inputs.Count).Where(k => td.Inputs[k].Type == type && !Occupied(k)).ToList();
        if (tgtSlot >= 0)
        {
            if (td.Inputs[tgtSlot].Type != type) return $"You can not connect a {IOTypeName(type)} IO type to a {IOTypeName(td.Inputs[tgtSlot].Type)} IO type";
            if (Occupied(tgtSlot)) return $"Input '{td.Inputs[tgtSlot].Name}' is already connected (drag its wire off first)";
        }
        else if (free.Count == 0) return "This object has no free input slots";
        var s0 = _io[src];
        for (int k = 0; k < tr.inputs.Count; k++)
        {
            var c = tr.inputs[k];
            if (c != null && !Moving(k) && c.fullPath == s0.fullPath && c.x == s0.ux && c.y == s0.uy && c.z == s0.uz)
                return "The selected object is already connected to the target entity";
        }
        chosen = tgtSlot >= 0 ? tgtSlot : (free.Count == 1 ? free[0] : -2);
        return null;
    }

    void IOFinishDrag(Vector2 mouse)
    {
        int src = _ioDragSrc, slot = _ioDragSlot, oldRec = _ioDragOldRec, oldSlot = _ioDragOldSlot;
        int tgt = _ioHoverRec, tslot = _ioHoverSlot; bool nonIO = _ioHoverNonIO, click = _ioClickMode;
        string err = IOValidate(src, slot, tgt, tslot, nonIO, out int chosen);
        // connect mode: an invalid target shows the message and the wire stays on the mouse
        if (click && err != null && (tgt >= 0 || nonIO)) { IOToast(err, true); return; }
        IOEndDragVisuals();
        _ioDragSrc = _ioDragSlot = -1; _ioDragOldRec = _ioDragOldSlot = -1;
        if (tgt < 0 && !nonIO)
        {
            if (oldRec >= 0)
            {
                IODisconnectSlot(src, false, slot);
                IOToast($"removed wire #{src} out{slot} -> #{oldRec} in{oldSlot}", false);
            }
            else { RebuildIOLines(); if (click) IOToast("wire cancelled", false); }
            return;
        }
        if (err != null) { IOToast(err, true); RebuildIOLines(); return; }
        if (oldRec == tgt && oldSlot == chosen) { RebuildIOLines(); return; }   // dropped back where it was
        if (chosen == -2)
        {
            IOSlotPopup(src, slot, tgt, oldRec, oldSlot, mouse);
            RebuildIOLines();
            return;
        }
        IOConnect(src, slot, tgt, chosen, oldRec, oldSlot);
    }

    // Old click flow (panel → button, then click the target): same validation before the slot menu.
    void IOFinishClickWire(int hit, Vector2 mouse)
    {
        string err = IOValidate(_wireSource, _wireSlot, hit, -1, false, out int chosen);
        if (err != null) { IOToast(err, true); _wireSource = -1; _wireSlot = -1; RefreshIOPanel(); return; }
        if (chosen >= 0) { int s = _wireSource, o = _wireSlot; _wireSource = -1; _wireSlot = -1; WireSlots(s, o, hit, chosen); return; }
        ShowInputSlotMenu(hit, mouse);
    }

    void IOToast(string msg, bool error)
    {
        _ioLastMsg = msg;
        GD.Print($"[io] {(error ? "! " : "")}{msg}");
        if (_status != null) _status.Text = msg;
        if (_uiLayer == null) return;
        if (_ioToastPanel == null)
        {
            FloatSkip.Add("IOToast");   // transient tooltip, not a window (UiPolish wraps every other UI-layer panel)
            _ioToastPanel = new PanelContainer { Name = "IOToast", MouseFilter = Control.MouseFilterEnum.Ignore };
            _ioToastLbl = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
            _ioToastPanel.AddChild(_ioToastLbl);
            _uiLayer.AddChild(_ioToastPanel);
        }
        var sb = new StyleBoxFlat { BgColor = error ? new Color(0.45f, 0.08f, 0.06f, 0.92f) : new Color(0.08f, 0.2f, 0.1f, 0.92f), ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 5, ContentMarginBottom = 5, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4, CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4 };
        _ioToastPanel.AddThemeStyleboxOverride("panel", sb);
        _ioToastLbl.Text = msg;
        _ioToastPanel.ResetSize();
        var vs = GetViewport().GetVisibleRect().Size;
        var m = GetViewport().GetMousePosition();
        _ioToastPanel.Position = new Vector2(Mathf.Clamp(m.X + 16, 8, vs.X - 420), Mathf.Clamp(m.Y + 18, 8, vs.Y - 40));
        _ioToastPanel.Visible = true; _ioToastPanel.MoveToFront();
        _ioToastT = 3.0;
    }

    // ---- panel: place-type row, type-specific settings (IOEntityToolPanel sub-panels), section headers ----
    CheckBox _ioModeCb; OptionButton _ioPlaceOb;
    void IOBuildPlaceRow(VBoxContainer v)
    {
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 6);
        row.AddChild(new Label { Text = "Place" });
        var ob = _ioPlaceOb = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None };
        foreach (var n in IoTypeNames) ob.AddItem(n);
        ob.Selected = _ioType;
        ob.ItemSelected += ix => { _ioType = (int)ix; RefreshIOPanel(); };
        row.AddChild(ob);
        _ioModeCb = new CheckBox { Text = "place mode (E)", ButtonPressed = _ioMode, FocusMode = Control.FocusModeEnum.None, TooltipText = "LMB on terrain places the chosen IO prefab" };
        _ioModeCb.Toggled += on => IOSetMode(on);
        row.AddChild(_ioModeCb);
        v.AddChild(row);
        _ioVisibleCb = new CheckBox { Text = "Visible wire (place a wire prefab along new connections)", ButtonPressed = _ioVisibleWire, FocusMode = Control.FocusModeEnum.None,
            TooltipText = "IO connections are saved without a wire path, so they are invisible in game. On: each new connection also lays wire_prefab segments from the output to the input (removed again when the connection is removed). Off: hidden wire." };
        _ioVisibleCb.Toggled += on => _ioVisibleWire = on;
        v.AddChild(_ioVisibleCb);
        LockIoPlaceRow(v);   // DoorLocks.cs: place key / code locks
    }

    void IOSetMode(bool on)
    {
        if (_ioMode == on) return;
        _ioMode = on; _wireSource = -1;
        if (on) { _npcMode = false; _vehicleMode = false; _sculptMode = false; _paintMode = false; _scatterMode = false; _fillMode = false; if (_newPathMode) CancelNewPath(); CancelPlace(); if (_ioPanel == null) BuildIOPanel(); _ioPanel.Visible = true; }
        if (_ioModeCb != null) _ioModeCb.SetPressedNoSignal(on);
        if (_status != null) _status.Text = on ? $"IO place mode: LMB on the ground places a {IoTypeNames[_ioType]} (IO window \u25b8 Place) \u00b7 E ends it" : "IO place mode off";
        RebuildIOHandles();
        GD.Print($"[io] mode={_ioMode} type={IoTypeNames[_ioType]}");
    }

    void IOSectionHeader(VBoxContainer box, string title, int sel, bool input)
    {
        var h = new HBoxContainer();
        var l = new Label { Text = title, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        l.AddThemeColorOverride("font_color", new Color(0.78f, 0.87f, 1f));
        h.AddChild(l);
        var conns = input ? _io[sel].inputs : _io[sel].outputs;
        if (!input && conns.Count > 0)
        {
            var c = new Button { Text = "Connect Output To…", FocusMode = Control.FocusModeEnum.None, TooltipText = "Creates a new outgoing IO connection from the first free output. LEFT CLICK on another IO entity to make a connection or RIGHT CLICK to cancel" };
            c.Pressed += () => IOStartWire(sel, -1);
            h.AddChild(c);
        }
        if (conns.Any(c => c != null))
        {
            var b = new Button { Text = "Disconnect all", FocusMode = Control.FocusModeEnum.None, TooltipText = input ? "Disconnects all incoming IO connections to the selected prefab" : "Disconnects all outgoing IO connections from the selected prefab" };
            b.Pressed += () => IODisconnectSide(sel, input);
            h.AddChild(b);
        }
        box.AddChild(h);
    }

    void IODisconnectSide(int i, bool input)
    {
        if (i < 0 || i >= _io.Count) return;
        var before = _io.Select(x => x.Clone()).ToList();
        var list = input ? _io[i].inputs : _io[i].outputs;
        var extra = new List<IUndoable>();
        for (int s = 0; s < list.Count; s++) { extra.AddRange(IORemoveVisibleWires(IOConnEnds(i, input, s))); ClearIOSlot(i, input, s); }
        IOPushWithIO("io disconnect", before, extra);
    }

    void IOBuildSettings(VBoxContainer box, int sel, IOEntityRec r, IODef def)
    {
        string cls = def?.Class ?? "";
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 8);
        int rows = 0;
        void Lbl(string t, string tip) { grid.AddChild(new Label { Text = t, TooltipText = tip ?? "", MouseFilter = Control.MouseFilterEnum.Pass }); rows++; }
        void Text(string t, string field, string tip, System.Func<string, string> check = null)
        {
            Lbl(t, tip);
            var le = new LineEdit { Text = GetIOField(r, field), CustomMinimumSize = new Vector2(150, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = tip ?? "" };
            void Commit() { if (le.Text == GetIOField(r, field)) return; string err = check?.Invoke(le.Text); if (err != null) { IOToast(err, true); le.Text = GetIOField(r, field); return; } EditIOField(sel, field, le.Text); }
            le.TextSubmitted += _ => Commit(); le.FocusExited += Commit;
            grid.AddChild(le);
        }
        void Drop(string t, string field, string tip, string[] names, string[] vals)
        {
            Lbl(t, tip);
            var ob = new OptionButton { FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "" };
            string cur = GetIOField(r, field);
            for (int k = 0; k < names.Length; k++) ob.AddItem(names[k]);
            int ix = System.Array.IndexOf(vals, cur);
            if (ix < 0) { ob.AddItem($"({cur})"); ix = names.Length; }
            ob.Selected = ix;
            ob.ItemSelected += k => { if (k < vals.Length) EditIOField(sel, field, vals[k]); };
            grid.AddChild(ob);
        }
        void Check(string t, string field, string tip)
        {
            Lbl(t, tip);
            var cb = new CheckBox { ButtonPressed = GetIOField(r, field) == "true", FocusMode = Control.FocusModeEnum.None, TooltipText = tip ?? "" };
            cb.Toggled += on => EditIOField(sel, field, on ? "true" : "false");
            grid.AddChild(cb);
        }
        string Num(string s) => float.TryParse(s, System.Globalization.NumberStyles.Float, ci, out _) ? null : $"'{s}' is not a number";
        string Int(string s) => int.TryParse(s, System.Globalization.NumberStyles.Integer, ci, out _) ? null : $"'{s}' is not a whole number";
        if (IOIs(cls, "CardReader"))
        {
            Drop("Access Level", "accessLevel", "Determines which colored card is required to activate the card reader", new[] { "Green", "Blue", "Red" }, new[] { "0", "1", "2" });   // stored 0-based, as the other editor and the servers expect (CardReaderLevels.cs)
            Text("Access Duration", "timerLength", "The amount of time the card reader will maintain power to the door (seconds)", Num);
        }
        if (IOIs(cls, "DoorManipulator"))
        {
            Lbl("Is Valid Placement", "A door controller links to the nearest door within 1 m when the server spawns it");
            grid.AddChild(_dcPanelLbl = new Label { Text = "…" }); _dcT = 0;
        }
        if (IOIs(cls, "DoorManipulator"))
            Drop("Power Action", "doorEffect", "Close - can only close the door\nOpen - can only open the door\nToggle - closes if open, opens if closed", new[] { "Close", "Open", "Toggle" }, new[] { "0", "1", "2" });
        if (IOIs(cls, "TimerSwitch") || IOIs(cls, "PressButton")) Text("Timer Length", "timerLength", "The amount of time the timer will run for in seconds", Num);
        if (IOIs(cls, "RFBroadcaster") || IOIs(cls, "RFReceiver")) Text("Frequency", "frequency", "The channel this RF device uses", Int);
        if (IOIs(cls, "ElectricalBranch")) Text("Branch Amount", "branchAmount", "The amount of power being branched", Int);
        if (IOIs(cls, "PowerCounter"))
        {
            Text("Counter Target", "targetCounterNumber", "The target count to allow passthrough", Int);
            Drop("Display Mode", "counterPassthrough", "Set the default display mode", new[] { "Counter", "Passthrough" }, new[] { "false", "true" });
        }
        if (IOIs(cls, "AutoTurret"))
        {
            Check("Unlimited Ammo", "unlimitedAmmo", "Provide the auto turret with unlimited ammo");
            Check("Peacekeeper Mode", "peaceKeeper", "Only target hostile players");
            Text("Weapon Shortname", "autoTurretWeapon", "Item shortname of the turret weapon, e.g. rifle.ak");
        }
        if (IOIs(cls, "CCTV_RC") || cls.Contains("CCTV"))
            Text("RC Identifier", "rcIdentifier", "The unique ID used to find this camera on the computer station",
                s => !string.IsNullOrEmpty(s) && _io.Where((x, k) => k != sel && RecLive(x)).Any(x => x.rcIdentifier == s) ? "That CCTV identifier is already in use" : null);
        if (IOIs(cls, "Elevator")) Text("Elevator Floors", "floors", "The number of floors for this elevator", s => int.TryParse(s, out var n) && n >= 1 ? null : "floors must be a whole number >= 1");
        if (IOIs(cls, "Telephone")) Text("Phone Name", "phoneName", "The name of this phone shown in the phone directory");
        if (IOIs(cls, "PressButton"))
        {
            Text("Power Time", "pressPowerTime", "Seconds the button gives power after it was pressed (0 = the game's). Used by the server extension on maps saved with its data.", Num);
            Text("Power Amount", "pressPowerAmount", "Power the button gives while pressed (0 = the game's). Used by the server extension on maps saved with its data.", Int);
        }
        if (IOIs(cls, "ComputerStation"))
        {
            Text("Camera Bookmarks", "bookmarks", "RC identifiers of the cameras this station starts with, separated by commas (for example cam1,cam2). Used by the server extension (2.0.8 or newer) on maps saved with its data.");
            Drop("Static", "static", "A static computer station is like a monument's: players cannot add or remove cameras, and it takes the static cameras near it by itself.\nAs the prefab is - nothing is changed.\nUsed by the server extension (2.0.10 or newer) on maps saved with its data, and by the RustBuildHelper plugin.",
                new[] { "As the prefab is", "On", "Off" }, new[] { "", "true", "false" });
        }
        if (IOIs(cls, "SamSite"))
            Drop("Static", "static", "A static SAM site is like a monument's: always powered, never out of ammo, and it repairs itself after it is destroyed.\nOn (default) - what a SAM site with IO data has always been on servers with the plugin or the older extension.\nOff - a normal SAM site that needs power and ammo.\nOn the server extension this needs its 2.0.10 or newer (older ones leave the SAM site as its prefab is).",
                new[] { "On (default)", "On", "Off" }, new[] { "", "true", "false" });
        var title = new Label { Text = string.IsNullOrEmpty(cls) ? "IO entity" : cls };
        title.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        box.AddChild(title);
        if (rows > 0) box.AddChild(grid); else grid.QueueFree();
    }

    // ---- duplicate / copy-paste keep the wiring inside the copied set (standard duplicate behaviour: GetSerializedIOData
    // of the selection, then LoadIOData onto the copies; wires to prefabs outside the selection are not carried over) ----
    sealed class IOClipData
    {
        public readonly Dictionary<object, IOEntityRec> Settings = new();
        public readonly List<(object a, int aSlot, object b, int bSlot)> Links = new();
    }
    IOClipData _ioClip;

    IOClipData IOCapture(IEnumerable<(object key, Inst src)> members)
    {
        var data = new IOClipData();
        var byInst = new Dictionary<Inst, object>();
        foreach (var (k, s) in members) if (s != null && !byInst.ContainsKey(s)) byInst[s] = k;
        foreach (var r in _io)
        {
            if (r.Inst == null || !RecLive(r) || !byInst.TryGetValue(r.Inst, out var ka)) continue;
            data.Settings[ka] = r.Clone();
            for (int s = 0; s < r.outputs.Count; s++)
            {
                var c = r.outputs[s]; if (c == null) continue;
                int ti = FindRecAt(c.fullPath, c.x, c.y, c.z);
                if (ti >= 0 && _io[ti].Inst != null && byInst.TryGetValue(_io[ti].Inst, out var kb)) data.Links.Add((ka, s, kb, c.connectedTo));
            }
        }
        return data.Settings.Count == 0 ? null : data;
    }

    // Creates records for the placed copies (settings copied) and re-wires the captured links. Adds one undo op to ops.
    void IOApplyClip(IOClipData data, Dictionary<object, Inst> placed, List<IUndoable> ops)
    {
        if (data == null || placed.Count == 0) return;
        var before = _io.Select(x => x.Clone()).ToList();
        bool dirty = _ioDirty, any = false;
        var rec = new Dictionary<object, int>();
        foreach (var (k, src) in data.Settings)
        {
            if (!placed.TryGetValue(k, out var ins) || !IOInTree(ins)) continue;
            int ri = EnsureRec(ins); if (ri < 0) continue;
            var r = _io[ri];
            r.accessLevel = src.accessLevel; r.doorEffect = src.doorEffect; r.timerLength = src.timerLength; r.frequency = src.frequency;
            r.unlimitedAmmo = src.unlimitedAmmo; r.peaceKeeper = src.peaceKeeper; r.autoTurretWeapon = src.autoTurretWeapon;
            r.branchAmount = src.branchAmount; r.targetCounterNumber = src.targetCounterNumber; r.counterPassthrough = src.counterPassthrough;
            r.floors = src.floors; r.phoneName = src.phoneName;
            // These four were added for the server extension's own data and were never copied here, so a duplicated or pasted
            // button lost its power time and amount, a computer station lost its camera bookmarks, and a SAM site or station
            // lost its "static" setting. door is left out on purpose: it names one particular door, and a copy pointing at
            // the source's door would be wrong.
            r.pressPowerTime = src.pressPowerTime; r.pressPowerAmount = src.pressPowerAmount; r.bookmarks = src.bookmarks; r.isStatic = src.isStatic;
            r.rcIdentifier = "";   // CCTV identifiers must stay unique
            rec[k] = ri; any = true;
        }
        int wired = 0;
        foreach (var (a, aSlot, b, bSlot) in data.Links)
        {
            if (!rec.TryGetValue(a, out int ia) || !rec.TryGetValue(b, out int ib)) continue;
            var A = _io[ia]; var B = _io[ib];
            if (aSlot >= A.outputs.Count || bSlot < 0 || bSlot >= B.inputs.Count) continue;
            var bd = GetIODef(B.fullPath);
            int type = bd != null && bSlot < bd.Inputs.Count ? bd.Inputs[bSlot].Type : 0;
            A.outputs[aSlot] = new IOConn { fullPath = B.fullPath, x = B.ux, y = B.uy, z = B.uz, input = false, connectedTo = bSlot, type = type };
            B.inputs[bSlot] = new IOConn { fullPath = A.fullPath, x = A.ux, y = A.uy, z = A.uz, input = true, connectedTo = aSlot, type = type };
            wired++;
        }
        if (!any) { _ioDirty = dirty; return; }
        _ioDirty = true;
        RebuildIOVisuals(); RefreshIOPanel();
        ops.Add(new EntityOp<IOEntityRec>("io copy", _io, before, _io.Select(x => x.Clone()).ToList(), () => { _ioDirty = true; RebuildIOVisuals(); RefreshIOPanel(); }));
        GD.Print($"[io] copied {rec.Count} IO record(s), {wired} wire(s) onto the copies");
    }

    // Main.cs hooks: CopySelected → IOClipCopy(targets); PasteClipboard → IOClipPaste(member→inst, ops); DuplicateSelected → IODupWires.
    readonly Dictionary<object, Inst> _ioClipSrc = new();
    void IOClipCopy(object member, Inst src) { if (member == null) { _ioClipSrc.Clear(); _ioClip = null; return; } _ioClipSrc[member] = src; }
    void IOClipCopyDone() { _ioClip = IOCapture(_ioClipSrc.Select(kv => (kv.Key, kv.Value))); _ioClipSrc.Clear(); }
    void IOClipPaste(Dictionary<object, Inst> placed, List<IUndoable> ops) => IOApplyClip(_ioClip, placed, ops);
    void IODupWires(Dictionary<object, Inst> srcToCopy, List<IUndoable> ops) => IOApplyClip(IOCapture(srcToCopy.Keys.Select(k => (k, (Inst)k))), srcToCopy, ops);

    string _ioDbgPath;
    public void IOFocusClose(Vector3 center, float dist)
    {
        if (_cam == null) return;
        var eye = center + new Vector3(0f, dist * 0.55f, dist);
        var fwd = (center + Vector3.Up * 0.4f - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z);
        _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _cam.GlobalRotation = new Vector3(_pitch, _yaw, 0f);
        _moveSpeed = 15f;
    }
}
