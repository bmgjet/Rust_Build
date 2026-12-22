using Godot;
using System.Linq;
using System.Collections.Generic;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using GTransform = Godot.Transform3D;
using GAABB = Godot.Aabb;

namespace RustBuild;

// Create Text (Tools menu): spells the text with the military-tunnel signage glyph prefabs (letter_a…z, number0…9).
// Spacing follows bmgjet's TextTool (server\TextTool.cs): every character has its own advance (0.16–0.20 m, space and
// anything unknown 0.17 m), glyphs are spaced along the line, the line is centred on the anchor, scale 1, upper case only.
// The glyphs are one-sided decals: the text is turned to face the camera (yaw only) and laid out to the camera's right,
// 5 m in front of the view. Each glyph is centred in its advance cell from its own mesh bounds (the old version read
// the picking cache, which is filled on idle frames, so every glyph got width 0 and they all landed on one spot).
// Several lines (Enter in the text box) go downwards, the block centred on the anchor. One undo step, all selected.
public partial class Main
{
    const float TextGenSpace = 0.17f;
    static readonly Dictionary<char, float> TextGenAdvance = new()
    {
        { 'A', 0.175f }, { 'B', 0.175f }, { 'C', 0.175f }, { 'D', 0.175f }, { 'E', 0.175f }, { 'F', 0.165f }, { 'G', 0.180f },
        { 'H', 0.195f }, { 'I', 0.160f }, { 'J', 0.170f }, { 'K', 0.180f }, { 'L', 0.175f }, { 'M', 0.200f }, { 'N', 0.175f },
        { 'O', 0.180f }, { 'P', 0.175f }, { 'Q', 0.185f }, { 'R', 0.185f }, { 'S', 0.170f }, { 'T', 0.170f }, { 'U', 0.180f },
        { 'V', 0.175f }, { 'W', 0.195f }, { 'X', 0.175f }, { 'Y', 0.175f }, { 'Z', 0.170f },
        { '0', 0.170f }, { '1', 0.160f }, { '2', 0.175f }, { '3', 0.175f }, { '4', 0.175f }, { '5', 0.175f }, { '6', 0.165f },
        { '7', 0.165f }, { '8', 0.175f }, { '9', 0.175f },
    };
    const float TextGenLineGap = 1.3f;   // line pitch = tallest glyph × this
    Label _textGenMsg;
    TextEdit _textMulti;
    readonly List<string> _textGenLast = new();   // verifier: "c u v w" per glyph in text space (right, up, toward camera)

    float _textGenTrack;   // extra space between letters (m), Create Text panel
    float TextGenAdvT(char c) => TextGenAdv(c) + _textGenTrack;
    static float TextGenAdv(char c) => TextGenAdvance.TryGetValue(char.ToUpperInvariant(c), out var a) ? a : TextGenSpace;
    static string TextGenPath(char c)
    {
        c = char.ToLowerInvariant(c);
        if (c >= '0' && c <= '9') return $"assets/content/structures/military_tunnels_signage/number{c}.prefab";
        if (c >= 'a' && c <= 'z') return $"assets/content/structures/military_tunnels_signage/letter_{c}.prefab";
        return null;
    }

    void BuildTextGenPanel()
    {
        _textPanel = new PanelContainer { Name = "TextPanel", Position = new Vector2(600, 90), CustomMinimumSize = new Vector2(380, 0), Visible = false };
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        box.AddChild(new Label { Text = "Type the text (letters, digits and spaces; Enter starts a new line) and press Generate. It is placed 5 m in front of the camera, facing it.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) });
        _textMulti = new TextEdit { PlaceholderText = "Enter text...", CustomMinimumSize = new Vector2(360, 72), WrapMode = TextEdit.LineWrappingMode.None };
        _textMulti.GuiInput += ev => { if (ev is InputEventKey k && k.Pressed && k.Keycode == Key.Enter && k.CtrlPressed) { TextGenGenerate(); _textMulti.AcceptEvent(); } };
        box.AddChild(_textMulti);
        var tr = new HBoxContainer();
        tr.AddChild(new Label { Text = "Extra letter spacing" });
        var trs = new SpinBox { MinValue = -0.05, MaxValue = 0.5, Step = 0.005, Value = _textGenTrack, Suffix = " m", CustomMinimumSize = new Vector2(120, 0), TooltipText = "0 = the sign letters' own spacing" };
        trs.ValueChanged += v => _textGenTrack = (float)v;
        tr.AddChild(trs);
        box.AddChild(tr);
        _textGenMsg = new Label { Text = "", Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(360, 0) };
        _textGenMsg.AddThemeColorOverride("font_color", new Color(1f, 0.6f, 0.45f));
        box.AddChild(_textGenMsg);
        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        row.AddThemeConstantOverride("separation", 8);
        var gen = new Button { Text = "Generate", CustomMinimumSize = new Vector2(110, 0), TooltipText = "Ctrl+Enter" };
        gen.Pressed += TextGenGenerate;
        var cancel = new Button { Text = "Cancel", CustomMinimumSize = new Vector2(110, 0) };
        cancel.Pressed += () => _textPanel.Visible = false;
        row.AddChild(gen); row.AddChild(cancel);
        box.AddChild(row);
        _textPanel.AddChild(box);
        MakeFloating(_textPanel, "Create Text", 380, 200);
        _textPanel.VisibilityChanged += () => { if (_textPanel.Visible) { _textGenMsg.Visible = false; _textMulti.CallDeferred(Control.MethodName.GrabFocus); } };
    }

    void TextGenGenerate()
    {
        string t = _textMulti?.Text ?? "";
        if (string.IsNullOrWhiteSpace(t)) return;
        int n = GenerateTextPrefabs(t);
        if (n == 0) { _textGenMsg.Text = "No glyph prefabs could be spawned (letters and digits only)."; _textGenMsg.Visible = true; return; }
        int bad = t.Count(c => !char.IsWhiteSpace(c) && TextGenPath(c) == null);
        if (bad > 0) { _textGenMsg.Text = $"{bad} character(s) have no sign letter and were left as spaces."; _textGenMsg.Visible = true; return; }
        _textPanel.Visible = false;
    }

    // Glyph mesh bounds in the glyph's own space (root transform removed), from the built meshes.
    static bool TextGenLocalBounds(Node3D root, out GAABB box)
    {
        GAABB acc = default; bool any = false;
        var inv = root.GlobalTransform.AffineInverse();
        void Walk(Node n)
        {
            if (n is MeshInstance3D mi && mi.Mesh != null && mi.Visible && mi.CastShadow != GeometryInstance3D.ShadowCastingSetting.ShadowsOnly)
            {
                var a = mi.Mesh.GetAabb(); var x = inv * mi.GlobalTransform;
                for (int i = 0; i < 8; i++)
                {
                    var p = x * (a.Position + new Vector3((i & 1) != 0 ? a.Size.X : 0, (i & 2) != 0 ? a.Size.Y : 0, (i & 4) != 0 ? a.Size.Z : 0));
                    if (!any) { acc = new GAABB(p, Vector3.Zero); any = true; } else acc = acc.Expand(p);
                }
            }
            foreach (var c in n.GetChildren()) Walk(c);
        }
        Walk(root);
        box = acc;
        return any;
    }

    // Returns the number of glyph prefabs spawned (all selected, one undo step).
    public int GenerateTextPrefabs(string input)
    {
        _textGenLast.Clear();
        if (string.IsNullOrWhiteSpace(input) || bundles == null || _cam == null || world == null) return 0;
        Select(null);
        var camFwd = -_cam.GlobalTransform.Basis.Z.Normalized();
        var anchor = _cam.GlobalPosition + camFwd * 5f;
        var flat = new Vector3(camFwd.X, 0f, camFwd.Z);
        if (flat.LengthSquared() < 1e-4f) { var up = _cam.GlobalTransform.Basis.Y; flat = new Vector3(up.X, 0f, up.Z); }   // looking straight down: top of the screen
        if (flat.LengthSquared() < 1e-4f) flat = new Vector3(0f, 0f, -1f);
        flat = flat.Normalized();
        // glyph face = its local −Z (Unity +Z) and it reads along its local −X: basis Z = view direction faces the camera
        var basis = new Basis(Vector3.Up, Mathf.Atan2(flat.X, flat.Z));
        var right = -basis.X; var toCam = -flat;
        var lines = input.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        // build every glyph first (bounds give the line pitch), then lay them out
        var built = new List<(int line, float cx, Node3D node, string path, char c, GAABB box)>();
        var lineW = new float[lines.Count];
        float tallest = 0f;
        for (int li = 0; li < lines.Count; li++)
        {
            float x = 0f;
            foreach (char c in lines[li])
            {
                float adv = TextGenAdvT(c);
                string path = char.IsWhiteSpace(c) ? null : TextGenPath(c);
                var go = path != null ? ResolveDataGo(path) : null;
                if (go != null)
                {
                    var node = PlacePrefab(go, path, anchor, 0f);
                    if (node != null && CountMeshes(node) > 0)
                    {
                        world.AddChild(node);
                        node.GlobalTransform = new GTransform(basis, anchor);
                        TextGenLocalBounds(node, out var bb);
                        tallest = Mathf.Max(tallest, bb.Size.Y);
                        built.Add((li, x + adv * 0.5f, node, path, c, bb));
                    }
                    else node?.QueueFree();
                }
                x += adv;
            }
            lineW[li] = x;
        }
        if (built.Count == 0) return 0;
        float pitch = (tallest > 0.01f ? tallest : 0.2f) * TextGenLineGap;
        float block = (lines.Count - 1) * pitch;
        var ops = new List<IUndoable>();
        var placed = new List<Inst>();
        foreach (var (li, cx, node, path, c, bb) in built)
        {
            // cell centre on the line (line centred on the anchor); the glyph's visual centre goes on it
            float u = cx - lineW[li] * 0.5f;
            float v = block * 0.5f - li * pitch;
            var centreLocal = bb.GetCenter();
            var p = anchor + right * u + Vector3.Up * v - basis * new Vector3(centreLocal.X, centreLocal.Y, 0f);
            node.GlobalTransform = new GTransform(basis, p);
            var ins = new Inst { Node = node, Id = pool?.TryGetId(path) ?? 0u, MapIndex = -1, IsNew = true, NewPath = path, Modified = true };
            instances.Add(ins);
            _newPlacements.Add(path);
            placed.Add(ins);
            ops.Add(new PlaceOp(this, ins, world));
            var vis = node.GlobalTransform * centreLocal - anchor;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            _textGenLast.Add(string.Format(ci, "{0} {1:F4} {2:F4} {3:F4} {4:F4}", char.ToUpperInvariant(c), vis.Dot(right), vis.Dot(Vector3.Up), vis.Dot(toCam), bb.Size.X));
        }
        foreach (var p in placed) _selection.Add(p);
        SetPrimaryBox(placed[^1]);
        Push(ops.Count == 1 ? ops[0] : new CompositeOp("create text", ops));
        string one = input.Replace("\r", "").Replace("\n", " / ");
        if (_status != null) _status.Text = $"Created text '{one}': {placed.Count} letter(s), selected";
        GD.Print($"[text] '{one}' -> {placed.Count} glyph(s) in {lines.Count} line(s) at ({anchor.X:F1},{anchor.Y:F1},{anchor.Z:F1}) width={lineW.DefaultIfEmpty(0).Max():F3} pitch={pitch:F3} glyph w/h={built.Average(b => b.box.Size.X):F3}/{tallest:F3}");
        return placed.Count;
    }

}
