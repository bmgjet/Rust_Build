using Godot;
using AssetStudio;
using System;
using System.Linq;
using System.Collections.Generic;
using GameObject = AssetStudio.GameObject;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using ASM = AssetStudio.Mesh;

namespace RustBuild;

// Inspector "Copy name" (full prefab path; Shift = short name) and a selectable Components window: the node / component
// tree is a Tree (Ctrl / Shift add to the selection); every selected row is shown on the prefab in the selection colour:
// a box (mesh bounds, collider shape, or the node's whole subtree) plus a see-through tint over the meshes it draws.
// Double-click or "Frame" flies the camera to it. Cleared when the window closes or the selection changes.
public partial class Main
{
    static readonly Color ComponentsWindowColor = new(0.25f, 1f, 0.45f, 1f);
    sealed class ComponentRow { public GameObject Go; public int Comp = -1; public string Kind = "node", Label = ""; public int Collider = -1; }
    Tree _componentsWindowTree; Button _componentsWindowFrame; Label _componentsWindowHint;
    readonly List<ComponentRow> _componentsWindowRows = new();
    string _componentsWindowFor; Inst _componentsWindowIns;
    Node3D _componentsWindowRoot; StandardMaterial3D _componentsWindowTintMat, _componentsWindowLineMat;
    readonly List<(MeshInstance3D hi, MeshInstance3D src)> _componentsWindowTints = new();
    readonly List<(MeshInstance3D box, Transform3D local)> _componentsWindowBoxes = new();
    bool _componentsWindowDirty;

    // ---------------------------------------------------------------- Copy name (InspectorCompact hook)
    Button _componentsWindowCopy;
    void ComponentsWindowCopyNameInit()
    {
        if (_inspSummary == null || _componentsWindowCopy != null || _inspSummary.GetParent() is not VBoxContainer vb) return;
        int at = _inspSummary.GetIndex();
        var row = new HBoxContainer { Name = "InspNameRow" };
        row.AddThemeConstantOverride("separation", 4);
        vb.AddChild(row); vb.MoveChild(row, at);
        _inspSummary.Reparent(row);
        _inspSummary.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _inspSummary.CustomMinimumSize = new Vector2(InspW - 24 - 96, 0);
        _componentsWindowCopy = new Button { Text = "Copy name", FocusMode = Control.FocusModeEnum.None, SizeFlagsVertical = Control.SizeFlags.ShrinkBegin,
            TooltipText = "Copy the prefab's full path to the clipboard.\nShift+click copies only its short name." };
        _componentsWindowCopy.Pressed += () => ComponentsWindowCopyName(Input.IsKeyPressed(Key.Shift));
        row.AddChild(_componentsWindowCopy);
    }

    public string ComponentsWindowCopyName(bool shortName)
    {
        var s = InstAlive(_selected) ? _selected : null;
        string p = s == null ? null : InstPath(s);
        if (string.IsNullOrEmpty(p)) { Notify("Select a prefab first."); return ""; }
        string t = shortName ? System.IO.Path.GetFileNameWithoutExtension(p) : p;
        DisplayServer.ClipboardSet(t);
        Notify($"Copied {(shortName ? "name" : "prefab path")}: {t}");
        return t;
    }

    // ---------------------------------------------------------------- Components window (BuildComponentsWindow hook)
    void ComponentsWindowCompInit(VBoxContainer vb, ScrollContainer textScroll)
    {
        if (_componentsWindowTree != null) return;
        textScroll.Visible = false;   // the plain text stays (Copy, older checks) but the tree is what is shown
        _componentsWindowHint = new Label { Text = "Click a node or component to show it on the prefab. Ctrl+click selects more, double-click frames it.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(460, 0) };
        _componentsWindowHint.AddThemeFontSizeOverride("font_size", 12);
        _componentsWindowHint.AddThemeColorOverride("font_color", new Color(0.7f, 0.72f, 0.76f));
        vb.AddChild(_componentsWindowHint); vb.MoveChild(_componentsWindowHint, textScroll.GetIndex());
        _componentsWindowTree = new Tree { Name = "CompTree", HideRoot = true, SelectMode = Tree.SelectModeEnum.Multi, FocusMode = Control.FocusModeEnum.Click,
            CustomMinimumSize = textScroll.CustomMinimumSize, SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _componentsWindowTree.AddThemeFontSizeOverride("font_size", 13);
        _componentsWindowTree.MultiSelected += (item, col, sel) => _componentsWindowDirty = true;
        _componentsWindowTree.ItemSelected += () => _componentsWindowDirty = true;
        _componentsWindowTree.ItemActivated += () => { _componentsWindowDirty = true; ComponentsWindowCompApply(); ComponentsWindowCompFrame(); };
        _componentsWindowTree.NothingSelected += () => { _componentsWindowTree.DeselectAll(); _componentsWindowDirty = true; };
        vb.AddChild(_componentsWindowTree); vb.MoveChild(_componentsWindowTree, textScroll.GetIndex());
        _compPanel.VisibilityChanged += () => { if (!_compPanel.Visible) ComponentsWindowCompClear(true); };
    }

    // Copy row (built by BuildComponentsWindow): Frame + Clear buttons.
    void ComponentsWindowCompButtons(HBoxContainer row)
    {
        _componentsWindowFrame = new Button { Text = "Frame", FocusMode = Control.FocusModeEnum.None, Disabled = true, TooltipText = "Fly the camera to the selected rows" };
        _componentsWindowFrame.Pressed += ComponentsWindowCompFrame;
        var clr = new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None, TooltipText = "Clear the row selection and the highlight" };
        clr.Pressed += () => { _componentsWindowTree?.DeselectAll(); _componentsWindowDirty = true; };
        row.AddChild(_componentsWindowFrame); row.AddChild(clr);
        row.MoveChild(_componentsWindowFrame, 1); row.MoveChild(clr, 2);
    }

    // InspWinTick hook (every UI pass): clear when hidden, apply a changed row selection, keep the highlight on the prefab.
    void ComponentsWindowCompTick()
    {
        if (_compPanel == null || !_compPanel.Visible) { if (_componentsWindowRoot != null || _componentsWindowRows.Count > 0) ComponentsWindowCompClear(true); return; }
        if (_componentsWindowIns != null && (!InstAlive(_componentsWindowIns) || _componentsWindowIns != _selected)) { ComponentsWindowCompClear(true); _compShownFor = null; return; }
        if (_componentsWindowDirty) ComponentsWindowCompApply();
        ComponentsWindowCompFollow();
    }

    // InspWinTick hook after the text changed: rebuild the tree for the selected prefab.
    void ComponentsWindowCompRebuild(Inst s)
    {
        if (_componentsWindowTree == null) return;
        string path = s == null ? null : InstPath(s);
        string key = s == null ? "" : $"{s.GetHashCode()}|{path}|{_compGoCap}|{_compLineCap}";
        if (key == _componentsWindowFor) return;
        ComponentsWindowCompClear(true);
        _componentsWindowFor = key; _componentsWindowIns = s;
        var root = _componentsWindowTree.CreateItem();
        var go = string.IsNullOrEmpty(path) || bundles == null ? null : ResolveDataGo(path);
        if (go == null) { _componentsWindowTree.CreateItem(root).SetText(0, s == null ? "Select a prefab to see its components." : "(no components)"); return; }
        int cap = Math.Max(1, Math.Min(_compGoCap, _compLineCap)), used = 0;
        void Walk(GameObject g, TreeItem parent, int depth)
        {
            if (g == null || used >= cap) return;
            used++;
            g.EnsureLinks();
            var it = _componentsWindowTree.CreateItem(parent);
            string nm = string.IsNullOrEmpty(g.m_Name) ? "(node)" : depth == 0 ? System.IO.Path.GetFileNameWithoutExtension(g.m_Name) : g.m_Name;
            bool off = depth > 0 && !g.m_IsActive;   // prefab roots are stored inactive
            it.SetText(0, off ? nm + "  (inactive)" : nm);
            if (off) it.SetCustomColor(0, new Color(0.6f, 0.62f, 0.66f));
            it.SetMetadata(0, _componentsWindowRows.Count);
            it.SetTooltipText(0, $"{nm}: the node and everything under it");
            _componentsWindowRows.Add(new ComponentRow { Go = g, Label = nm });
            int ci = 0, coll = 0;
            foreach (var pc in g.m_Components)
            {
                int idx = ci++;
                if (!pc.TryGet<AssetStudio.Object>(out var o)) continue;
                string cn, kind;
                var t = o.type;
                if (o is MonoBehaviour mb) { cn = mb.m_Script.TryGet(out var ms) ? ms.m_ClassName : "MonoBehaviour"; kind = "script"; }
                else cn = t.ToString();
                int collider = -1;
                if (t == ClassIDType.Transform || t == ClassIDType.RectTransform) kind = "transform";
                else if (t == ClassIDType.MeshFilter || t == ClassIDType.MeshRenderer || t == ClassIDType.SkinnedMeshRenderer) kind = "mesh";
                else if (t == ClassIDType.BoxCollider || t == ClassIDType.SphereCollider || t == ClassIDType.CapsuleCollider || t == ClassIDType.MeshCollider) { kind = "collider"; collider = coll++; }
                else if (o is not MonoBehaviour) kind = "other";
                else kind = "script";
                var ct = _componentsWindowTree.CreateItem(it);
                string extra = "";
                if (kind == "script" && depth == 0 && o is MonoBehaviour mb2) extra = FirstScalars(mb2) ?? "";
                ct.SetText(0, cn);
                ct.SetCustomColor(0, kind == "collider" ? new Color(1f, 0.8f, 0.45f) : kind == "mesh" ? new Color(0.6f, 0.85f, 1f) : kind == "script" ? new Color(0.8f, 0.75f, 1f) : new Color(0.75f, 0.78f, 0.82f));
                ct.SetMetadata(0, _componentsWindowRows.Count);
                ct.SetTooltipText(0, $"{cn} on {nm}{(extra.Length > 0 ? "\n" + extra.Trim() : "")}\n" + kind switch
                {
                    "mesh" => "Shows the mesh it draws",
                    "collider" => "Shows the collider shape",
                    "transform" => "Shows the node's position and everything under it",
                    _ => "Shows the node it sits on",
                });
                _componentsWindowRows.Add(new ComponentRow { Go = g, Comp = idx, Kind = kind, Label = $"{nm} ▸ {cn}", Collider = collider });
            }
            if (g.m_Transform != null)
                foreach (var ch in g.m_Transform.m_Children)
                    if (ch.TryGet(out AssetStudio.Transform tr) && tr.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, it, depth + 1);
            if (depth > 1) it.Collapsed = true;
        }
        Walk(go, root, 0);
    }

    List<ComponentRow> ComponentsWindowCompSelected()
    {
        var l = new List<ComponentRow>();
        if (_componentsWindowTree == null) return l;
        for (var it = _componentsWindowTree.GetNextSelected(null); it != null; it = _componentsWindowTree.GetNextSelected(it))
        {
            var md = it.GetMetadata(0);
            if (md.VariantType == Variant.Type.Int && (int)md >= 0 && (int)md < _componentsWindowRows.Count) l.Add(_componentsWindowRows[(int)md]);
        }
        return l;
    }

    // The selected rows as boxes (prefab-root space) + the Godot meshes they draw.
    void ComponentsWindowCompApply()
    {
        _componentsWindowDirty = false;
        ComponentsWindowCompClear(false);
        var sel = ComponentsWindowCompSelected();
        if (_componentsWindowFrame != null) _componentsWindowFrame.Disabled = sel.Count == 0;
        var ins = _componentsWindowIns;
        if (sel.Count == 0 || !InstAlive(ins)) return;
        _componentsWindowRoot = new Node3D { Name = "ComponentHighlight" };
        AddChild(_componentsWindowRoot);
        _componentsWindowTintMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = new Color(ComponentsWindowColor, 0.32f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            NoDepthTest = true, CullMode = BaseMaterial3D.CullModeEnum.Disabled, DisableFog = true, RenderPriority = 119, DisableReceiveShadows = true };
        _componentsWindowLineMat ??= SelLineMat(new Color(ComponentsWindowColor, 0.95f));
        var meshes = ins.Node.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>()
            .Where(m => m.Mesh != null && !IsOverlayMesh(m) && !m.Name.ToString().EndsWith("_HLOD")).ToList();
        var inv = ins.Node.GlobalTransform.AffineInverse();
        var rel = meshes.Select(m => inv * m.GlobalTransform).ToList();
        var used = new HashSet<MeshInstance3D>();
        foreach (var r in sel)
        {
            var local = SimRootXf(r.Go);
            foreach (var (box, xf) in ComponentsWindowCompBoxes(r, local)) ComponentsWindowCompAddBox(box, xf);
            foreach (var mi in ComponentsWindowCompMeshes(r, meshes, rel))
            {
                if (!used.Add(mi)) continue;
                var hi = new MeshInstance3D { Mesh = mi.Mesh, MaterialOverride = _componentsWindowTintMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Layers = GizmoLayer, Name = "Tint" };
                _componentsWindowRoot.AddChild(hi);
                _componentsWindowTints.Add((hi, mi));
            }
        }
        ComponentsWindowCompFollow();
        GD.Print($"[components] {sel.Count} row(s): {_componentsWindowBoxes.Count} box(es), {_componentsWindowTints.Count} mesh(es) tinted — {string.Join(", ", sel.Take(4).Select(x => x.Label))}");
    }

    // Boxes for one row in prefab-root space (Transform3D maps the unit box).
    List<(Aabb box, Transform3D xf)> ComponentsWindowCompBoxes(ComponentRow r, Transform3D local)
    {
        var l = new List<(Aabb, Transform3D)>();
        var g = r.Go;
        if (r.Kind == "mesh")
        {
            if (ComponentsWindowGoMeshAabb(g, out var a)) l.Add((a, local));
        }
        else if (r.Kind == "collider")
        {
            var cols = ReadColliderTemplates(g);
            if (r.Collider >= 0 && r.Collider < cols.Count)
            {
                var c = cols[r.Collider];
                if (c.Kind == 3)
                {
                    if (ColMeshOf(c.ColMesh) is { } am) l.Add((am.GetAabb(), local));
                    else if (ComponentsWindowGoMeshAabb(g, out var a)) l.Add((a, local));
                }
                else l.Add((new Aabb(c.Center - c.Size * 0.5f, c.Size), local));
            }
        }
        if (l.Count == 0)
        {
            // node / transform / script: the node's subtree (meshes), or a small marker at its pivot
            Aabb acc = default; bool any = false;
            void Walk(GameObject q, Transform3D x, int depth)
            {
                if (q == null || depth > 24) return;
                q.EnsureLinks();
                if (ComponentsWindowGoMeshAabb(q, out var a)) { var w = x * a; acc = any ? acc.Merge(w) : w; any = true; }
                if (q.m_Transform != null)
                    foreach (var ch in q.m_Transform.m_Children)
                        if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, x * LocalTransform(ct), depth + 1);
            }
            Walk(g, Transform3D.Identity, 0);
            l.Add(any ? (acc, local) : (new Aabb(new Vector3(-0.25f, -0.25f, -0.25f), new Vector3(0.5f, 0.5f, 0.5f)), local));
        }
        return l;
    }

    bool ComponentsWindowGoMeshAabb(GameObject g, out Aabb a)
    {
        a = default;
        if (BreakShimMesh(g) is { } fs) { if (GetFerriteMesh(fs.guid, fs.fid) is not { } fm) return false; a = fm.GetAabb(); return a.Size.LengthSquared() > 0f; }   // Ferrite
        var mref = g.m_MeshFilter?.m_Mesh ?? g.m_SkinnedMeshRenderer?.m_Mesh;
        if (mref == null) return false;
        ArrayMesh am = null;
        if (mref.TryGet(out ASM m)) am = GetArrayMesh(m); else am = BuiltinMesh(mref, g);
        if (am == null) return false;
        a = am.GetAabb();
        return a.Size.LengthSquared() > 0f;
    }

    // Godot meshes built from the row's node (mesh / collider rows: the node itself; node rows: the node and below),
    // matched by name and by their place in the prefab.
    List<MeshInstance3D> ComponentsWindowCompMeshes(ComponentRow r, List<MeshInstance3D> meshes, List<Transform3D> rel)
    {
        var res = new List<MeshInstance3D>();
        void Match(GameObject g, Transform3D local)
        {
            if (g.m_MeshFilter == null && g.m_SkinnedMeshRenderer == null && BreakShimMesh(g) == null) return;
            string nm = g.m_Name ?? "";
            int best = -1; float bd = 0.06f;
            var cand = new List<int>();
            for (int i = 0; i < meshes.Count; i++)
            {
                if (!ComponentsWindowNameIs(meshes[i].Name, nm)) continue;
                cand.Add(i);
                float d = rel[i].Origin.DistanceTo(local.Origin);
                if (d < bd) { bd = d; best = i; }
            }
            if (best < 0 && cand.Count == 1) best = cand[0];
            if (best >= 0) res.Add(meshes[best]);
        }
        bool subtree = r.Kind != "mesh" && r.Kind != "collider";
        void Walk(GameObject g, Transform3D x, int depth)
        {
            if (g == null || depth > 24) return;
            g.EnsureLinks();
            Match(g, x);
            if (!subtree || g.m_Transform == null) return;
            foreach (var ch in g.m_Transform.m_Children)
                if (ch.TryGet(out AssetStudio.Transform ct) && ct.m_GameObject.TryGet<GameObject>(out var cg)) Walk(cg, x * LocalTransform(ct), depth + 1);
        }
        Walk(r.Go, SimRootXf(r.Go), 0);
        return res;
    }

    // Godot renames clashing siblings ("name2", "@name@3"): compare without those additions.
    static bool ComponentsWindowNameIs(StringName godotName, string unity)
    {
        string n = godotName.ToString();
        if (n == unity) return true;
        if (n.StartsWith('@')) { n = n.Substring(1); int k = n.IndexOf('@'); if (k >= 0) n = n.Substring(0, k); }
        if (n == unity) return true;
        if (n.StartsWith(unity) && n.Length > unity.Length && n.Substring(unity.Length).All(char.IsDigit)) return true;
        return unity.Length == 0 && n.StartsWith("go_");
    }

    void ComponentsWindowCompAddBox(Aabb box, Transform3D local)
    {
        var size = box.Size.Max(Vector3.One * 0.05f);
        var unit = new Transform3D(Basis.Identity.Scaled(size), box.Position + box.Size * 0.5f);
        var mi = new MeshInstance3D { Mesh = SelLineBoxMesh(), MaterialOverride = _componentsWindowLineMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Layers = GizmoLayer, Name = "Box" };
        _componentsWindowRoot.AddChild(mi);
        _componentsWindowBoxes.Add((mi, local * unit));
    }

    void ComponentsWindowCompFollow()
    {
        if (_componentsWindowRoot == null || !InstAlive(_componentsWindowIns)) return;
        var gx = _componentsWindowIns.Node.GlobalTransform;
        foreach (var (box, local) in _componentsWindowBoxes) if (GodotObject.IsInstanceValid(box)) box.GlobalTransform = gx * local;
        foreach (var (hi, src) in _componentsWindowTints)
            if (GodotObject.IsInstanceValid(hi)) { bool ok = GodotObject.IsInstanceValid(src) && src.IsInsideTree(); hi.Visible = ok; if (ok) hi.GlobalTransform = src.GlobalTransform; }
    }

    void ComponentsWindowCompClear(bool rows)
    {
        if (_componentsWindowRoot != null && GodotObject.IsInstanceValid(_componentsWindowRoot)) _componentsWindowRoot.QueueFree();
        _componentsWindowRoot = null; _componentsWindowTints.Clear(); _componentsWindowBoxes.Clear();
        if (!rows) return;
        _componentsWindowRows.Clear(); _componentsWindowFor = null; _componentsWindowIns = null; _componentsWindowDirty = false;
        if (_componentsWindowTree != null) _componentsWindowTree.Clear();
        if (_componentsWindowFrame != null) _componentsWindowFrame.Disabled = true;
    }

    // World box around everything highlighted.
    bool ComponentsWindowCompWorldBox(out Aabb w)
    {
        w = default; bool any = false;
        if (!InstAlive(_componentsWindowIns)) return false;
        var gx = _componentsWindowIns.Node.GlobalTransform;
        foreach (var (_, local) in _componentsWindowBoxes)
        {
            var b = (gx * local) * new Aabb(new Vector3(-0.5f, -0.5f, -0.5f), Vector3.One);
            w = any ? w.Merge(b) : b; any = true;
        }
        return any;
    }

    public void ComponentsWindowCompFrame()
    {
        if (_componentsWindowDirty) ComponentsWindowCompApply();
        if (!ComponentsWindowCompWorldBox(out var w)) return;
        // close up (FocusEntity keeps at least 45 m away: a small part would be a few pixels)
        var c = w.Position + w.Size * 0.5f;
        float dist = Mathf.Clamp(w.Size.Length() * 1.6f, 2.5f, 600f);
        var eye = c + new Vector3(0.55f, 0.5f, 0.55f).Normalized() * dist;
        eye.Y = Mathf.Max(eye.Y, SampleTerrain(eye.X, eye.Z) + 1.5f);
        var fwd = (c - eye).Normalized();
        _yaw = Mathf.Atan2(-fwd.X, -fwd.Z); _pitch = Mathf.Asin(Mathf.Clamp(fwd.Y, -1f, 1f));
        _cam.GlobalPosition = eye;
        _moveSpeed = Mathf.Clamp(dist * 0.5f, 5f, 400f);
    }
}
