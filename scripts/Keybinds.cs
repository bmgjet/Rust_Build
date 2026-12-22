using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Color = Godot.Color;

namespace RustBuild;

// Rebindable keys. One table of every key action; the editor's
// key handlers (_UnhandledInput, play mode, camera, tool files) ask KB(id, event) / KBHeld(id) instead of comparing key
// codes. Combos use the menu accelerator encoding (Key | KeyModifierMask). Matching: Ctrl / Alt exact; a binding with Shift
// needs Shift; one without Shift also fires with Shift held (Shift+R = rotate the other way, Shift+arrows = ×10) unless
// another binding of the same scope family claims that Shift combo or typed character ({ } ) !).
// Overrides are saved in prefs [keys] (only the ones that differ from the defaults); menu accelerators, Help ▸ Keyboard
// Shortcuts and the info text follow the bindings. Edit ▸ Preferences ▸ Keybindings: click a key to rebind.
public partial class Main
{
    sealed class KeyBind
    {
        public string Id, Group, Scope, Label; public Key Default, Cur; public bool Held;
    }

    static KeyBind KBD(string id, string group, string scope, string label, Key def, bool held = false) =>
        new() { Id = id, Group = group, Scope = scope, Label = label, Default = def, Cur = def, Held = held };
    static Key KCtrl(Key k) => (Key)((long)KeyModifierMask.MaskCtrl | (long)k);
    static Key KShift(Key k) => (Key)((long)KeyModifierMask.MaskShift | (long)k);
    static Key KAlt(Key k) => (Key)((long)KeyModifierMask.MaskAlt | (long)k);
    static Key KCtrlShift(Key k) => (Key)((long)KeyModifierMask.MaskCtrl | (long)KeyModifierMask.MaskShift | (long)k);

    const string ScEditor = "Editor", ScSel = "Editor (something selected)", ScNewPath = "Drawing a new path", ScCustom = "Placing a custom prefab",
        ScFly = "Flying (right mouse held)", ScCamera = "Camera (always)", ScGizmo = "Dragging the gizmo", ScSculpt = "Terrain Tool", ScPaint = "Terrain Painter",
        ScPlanner = "Building Planner", ScPlay = "Play mode";

    static List<KeyBind> KeyBindSpec()
    {
        var l = new List<KeyBind>
        {
            // camera
            KBD("cam.fwd", "Camera", ScFly, "Fly forward", Key.W, true),
            KBD("cam.back", "Camera", ScFly, "Fly back", Key.S, true),
            KBD("cam.left", "Camera", ScFly, "Fly left", Key.A, true),
            KBD("cam.right", "Camera", ScFly, "Fly right", Key.D, true),
            KBD("cam.flyup", "Camera", ScFly, "Fly up", Key.E, true),
            KBD("cam.flydown", "Camera", ScFly, "Fly down", Key.Q, true),
            KBD("cam.fast", "Camera", ScCamera, "Move fast (hold)", Key.Shift, true),
            KBD("cam.up", "Camera", ScFly, "Camera up (hold)", Key.Space, true),
            KBD("cam.down", "Camera", ScFly, "Camera down (hold)", Key.C, true),
            KBD("cam.focus", "Camera", ScEditor, "Focus on the selection", Key.F),
            // file / edit
            KBD("file.save", "File & Edit", ScEditor, "Save map", Key.F5),
            KBD("edit.undo", "File & Edit", ScEditor, "Undo", KCtrl(Key.Z)),
            KBD("edit.redo", "File & Edit", ScEditor, "Redo", KCtrl(Key.Y)),
            KBD("edit.redo2", "File & Edit", ScEditor, "Redo (second key)", KCtrlShift(Key.Z)),
            KBD("edit.cut", "File & Edit", ScEditor, "Cut", KCtrl(Key.X)),
            KBD("edit.copy", "File & Edit", ScEditor, "Copy", KCtrl(Key.C)),
            KBD("edit.paste", "File & Edit", ScEditor, "Paste", KCtrl(Key.V)),
            KBD("edit.duplicate", "File & Edit", ScEditor, "Duplicate", KCtrl(Key.D)),
            KBD("edit.delete", "File & Edit", ScEditor, "Delete", Key.Delete),
            KBD("edit.escape", "File & Edit", ScEditor, "Cancel / select mode / clear selection", Key.Escape),
            KBD("edit.savecustom", "File & Edit", ScEditor, "Save selection as custom prefab / place group", Key.Insert),
            // selection
            KBD("sel.hide", "Selection", ScSel, "Hide selected", Key.H),
            KBD("sel.unhide", "Selection", ScEditor, "Unhide all", KAlt(Key.H)),
            KBD("sel.boxmod", "Selection", ScEditor, "Box select over prefabs (hold, then drag; click = next prefab under the cursor)", Key.Alt, true),
            KBD("edit.selectall", "Selection", ScEditor, "Select all", KCtrl(Key.A)),
            KBD("edit.selecttype", "Selection", ScEditor, "Select all of type", Key.F3),
            KBD("edit.invert", "Selection", ScEditor, "Invert selection", KCtrl(Key.I)),
            KBD("edit.group", "Selection", ScEditor, "Group selection", KCtrl(Key.G)),
            KBD("edit.ungroup", "Selection", ScEditor, "Ungroup selection", KCtrlShift(Key.G)),
            KBD("edit.drop", "Selection", ScEditor, "Drop to ground", KShift(Key.G)),
            KBD("sel.tocursor", "Selection", ScEditor, "Move selection to the cursor", KCtrlShift(Key.T)),
            KBD("edit.rotate", "Selection", ScEditor, "Rotate +45° (with Shift −45°) about the axis picked in the Inspector", Key.R),
            KBD("edit.nudge.n", "Selection", ScEditor, "Nudge north (Shift ×10)", Key.Up),
            KBD("edit.nudge.s", "Selection", ScEditor, "Nudge south (Shift ×10)", Key.Down),
            KBD("edit.nudge.w", "Selection", ScEditor, "Nudge west (Shift ×10)", Key.Left),
            KBD("edit.nudge.e", "Selection", ScEditor, "Nudge east (Shift ×10)", Key.Right),
            KBD("edit.nudge.up", "Selection", ScEditor, "Nudge up (Shift ×10)", Key.Pageup),
            KBD("edit.nudge.down", "Selection", ScEditor, "Nudge down (Shift ×10)", Key.Pagedown),
            KBD("view.pickcycle", "Selection", ScEditor, "Cycle the pick list", Key.Menu),
            KBD("custom.rotate", "Selection", ScCustom, "Rotate the custom prefab 15° (Shift −15°)", Key.R),
            // gizmo
            KBD("gizmo.move", "Gizmo", ScEditor, "Move gizmo", Key.Key1),
            KBD("gizmo.rotate", "Gizmo", ScEditor, "Rotate gizmo", Key.Key2),
            KBD("gizmo.scale", "Gizmo", ScEditor, "Scale gizmo", Key.Key3),
            KBD("gizmo.space", "Gizmo", ScEditor, "Global / local axes", Key.Key4),
            KBD("gizmo.select", "Gizmo", ScEditor, "Select mode (no gizmo: a drag draws a selection box)", Key.Key5),
            KBD("gizmo.snap", "Gizmo", ScGizmo, "Snap while dragging (hold)", Key.Ctrl, true),
            KBD("gizmo.ground", "Gizmo", ScGizmo, "Follow the terrain while moving (hold)", Key.Alt, true),
            // tools
            KBD("tool.sculpt", "Tools", ScEditor, "Terrain Tool", Key.T),
            KBD("tool.paint", "Tools", ScEditor, "Terrain Painter", Key.G),
            KBD("tool.sampler", "Tools", ScEditor, "Terrain Sampler", Key.I),
            KBD("tool.brush", "Tools", ScEditor, "Prefab Brush", Key.F18),
            KBD("tool.wire", "Tools", ScEditor, "Wire / Stretch", Key.F19),
            KBD("tool.autotex", "Tools", ScEditor, "Auto-Texture Brush", Key.F20),
            KBD("tool.scatter", "Tools", ScEditor, "Scatter brush", Key.F9),
            KBD("tool.fill", "Tools", ScEditor, "Fill region", Key.Home),
            KBD("tool.fillalgo", "Tools", ScEditor, "Cycle the fill algorithm", Key.A),
            KBD("tool.brushrot", "Tools", ScEditor, "Rotate the brush 15°", Key.W),
            KBD("brush.smaller", "Tools", ScEditor, "Brush smaller", Key.Bracketleft),
            KBD("brush.larger", "Tools", ScEditor, "Brush larger", Key.Bracketright),
            KBD("brush.fainter", "Tools", ScEditor, "Brush opacity down", Key.Semicolon),
            KBD("brush.stronger", "Tools", ScEditor, "Brush opacity up", Key.Apostrophe),
            KBD("tool.play", "Tools", ScEditor, "Play mode (walk the map)", KCtrl(Key.P)),
            KBD("tool.planner", "Tools", ScEditor, "Building Planner", Key.None),
            KBD("tool.boatplanner", "Tools", ScEditor, "Boat Building Planner", Key.None),
            KBD("tool.paths", "Tools", ScEditor, "Path Tools window", Key.None),
            // entities / paths
            KBD("ent.npc", "Entities & Paths", ScEditor, "NPC spawners", Key.Z),
            KBD("ent.vehicle", "Entities & Paths", ScEditor, "Vehicles", Key.Q),
            KBD("ent.io", "Entities & Paths", ScEditor, "Place / wire IO entities", Key.E),
            KBD("ent.cycletype", "Entities & Paths", ScEditor, "Cycle NPC / vehicle / IO type", Key.Minus),
            KBD("ent.vending", "Entities & Paths", ScEditor, "Vending profiles", Key.Quoteleft),
            KBD("ent.data", "Entities & Paths", ScEditor, "Entity Data window (sign image, skin, scale)", Key.None),
            KBD("ent.plugin", "Entities & Paths", ScEditor, "Server plugin window", Key.None),
            KBD("view.ioconn", "Entities & Paths", ScEditor, "IO connection lines", Key.Braceright),
            KBD("path.new", "Entities & Paths", ScEditor, "New path", Key.F7),
            KBD("path.preview", "Entities & Paths", ScEditor, "Road / river segment preview", Key.F11),
            KBD("path.finish", "Entities & Paths", ScNewPath, "Finish the new path", Key.Enter),
            KBD("path.type", "Entities & Paths", ScNewPath, "Cycle the new path's type", Key.N),
            // view
            KBD("view.library", "View & Windows", ScEditor, "Prefab library", Key.Tab),
            KBD("view.hierarchy", "View & Windows", ScEditor, "Scene hierarchy (over a window or menu item: its how-to)", Key.F1),
            KBD("help.howto", "View & Windows", ScEditor, "How To (the help of the window under the mouse)", KShift(Key.F1)),
            KBD("view.paths", "View & Windows", ScEditor, "Show paths", Key.V),
            KBD("view.sockets", "View & Windows", ScEditor, "Show sockets", Key.None),
            KBD("view.flashlight", "View & Windows", ScEditor, "Flashlight", KCtrl(Key.L)),
            KBD("view.fullscreen", "View & Windows", ScEditor, "Fullscreen", KAlt(Key.Enter)),
            KBD("view.keys", "View & Windows", ScEditor, "Keyboard shortcuts", Key.F16),
            KBD("view.find", "View & Windows", ScEditor, "Find a feature, menu item, window or setting", KCtrl(Key.F)),
            KBD("view.cinema", "View & Windows", ScEditor, "Cinematic mode window", KCtrlShift(Key.C)),
            KBD("view.timeweather", "View & Windows", ScEditor, "Time / weather window", Key.Braceleft),
            KBD("view.merge", "View & Windows", ScEditor, "Merge map window", Key.Parenright),
            KBD("view.dataio", "View & Windows", ScEditor, "Terrain data window", Key.Exclam),
            KBD("time.earlier", "Time & Weather", ScEditor, "Time −30 min", Key.Comma),
            KBD("time.later", "Time & Weather", ScEditor, "Time +30 min", Key.Period),
            KBD("time.weather", "Time & Weather", ScEditor, "Cycle weather", Key.M),
            KBD("time.night", "Time & Weather", ScEditor, "Night", Key.N),
            KBD("time.golden", "Time & Weather", ScEditor, "Golden hour", Key.H),
            KBD("time.noon", "Time & Weather", ScEditor, "Noon", Key.B),
            KBD("time.progress", "Time & Weather", ScEditor, "Run time on / off", Key.Capslock),
        };
        // Terrain Tool ops: 1–9, 0 (and Alt+1) = ops 1–10, Alt+2..Alt+5 = ops 11–14; E / − = Clone Stamp, Q = Bridge
        for (int i = 0; i < SculptOpNames.Length; i++)
        {
            Key d = i < 9 ? Key.Key1 + i : i == 9 ? Key.Key0 : i <= 13 ? KAlt(Key.Key2 + (i - 10)) : Key.None;
            l.Add(KBD($"sculpt.op{i}", "Terrain Tool", ScSculpt, $"Op: {SculptOpNames[i]}", d));
        }
        l.Add(KBD("sculpt.op9b", "Terrain Tool", ScSculpt, $"Op: {SculptOpNames[9]} (second key)", KAlt(Key.Key1)));
        l.Add(KBD("sculpt.clone", "Terrain Tool", ScSculpt, "Op: Clone Stamp (E)", Key.E));
        l.Add(KBD("sculpt.clone2", "Terrain Tool", ScSculpt, "Op: Clone Stamp (second key)", Key.Minus));
        l.Add(KBD("sculpt.bridge", "Terrain Tool", ScSculpt, "Op: Bridge", Key.Q));
        for (int i = 0; i < 8; i++) l.Add(KBD($"paint.ch{i}", "Terrain Painter", ScPaint, $"Paint layer {i + 1}", Key.Key1 + i));
        l.AddRange(new[]
        {
            KBD("bp.exit", "Building Planner", ScPlanner, "Leave the planner", Key.Escape),
            KBD("bp.rotate", "Building Planner", ScPlanner, "Rotate (Shift: other way)", Key.R),
            KBD("bp.prev", "Building Planner", ScPlanner, "Previous block", Key.Bracketleft),
            KBD("bp.next", "Building Planner", ScPlanner, "Next block", Key.Bracketright),
            KBD("bp.up", "Building Planner", ScPlanner, "Raise (Shift ×3)", Key.Pageup),
            KBD("bp.down", "Building Planner", ScPlanner, "Lower (Shift ×3)", Key.Pagedown),
            KBD("bp.remove", "Building Planner", ScPlanner, "Boat planner: remove the part under the cursor", Key.X),
        });
        for (int i = 0; i < 5; i++) l.Add(KBD($"bp.grade{i}", "Building Planner", ScPlanner, $"Grade: {new[] { "Twig", "Wood", "Stone", "Metal", "Armored" }[i]}", Key.Key1 + i));
        l.AddRange(new[]
        {
            KBD("play.fwd", "Play Mode", ScPlay, "Walk forward", Key.W, true),
            KBD("play.back", "Play Mode", ScPlay, "Walk back", Key.S, true),
            KBD("play.left", "Play Mode", ScPlay, "Walk left", Key.A, true),
            KBD("play.right", "Play Mode", ScPlay, "Walk right", Key.D, true),
            KBD("play.jump", "Play Mode", ScPlay, "Jump / swim up / noclip up", Key.Space, true),
            KBD("play.crouch", "Play Mode", ScPlay, "Crouch / noclip down", Key.C, true),
            KBD("play.crouch2", "Play Mode", ScPlay, "Crouch (second key)", Key.Ctrl, true),
            KBD("play.sprint", "Play Mode", ScPlay, "Sprint (double tap: noclip)", Key.Shift, true),
            KBD("play.interact", "Play Mode", ScPlay, "Use / open", Key.E),
            KBD("play.flashlight", "Play Mode", ScPlay, "Flashlight", Key.F),
            KBD("play.time", "Play Mode", ScPlay, "Time +1 h", Key.T),
            KBD("play.noclip", "Play Mode", ScPlay, "Noclip fly", Key.N),
            KBD("play.thirdperson", "Play Mode", ScPlay, "First / third person", Key.V),
            KBD("play.wires", "Play Mode", ScPlay, "Show powered IO wires", Key.O),
            KBD("play.exit", "Play Mode", ScPlay, "Leave play mode (also the Play mode key)", Key.Escape),
            KBD("coop.talk", "Co-op", ScVoice, "Push to talk (hold; voice chat)", Key.V, true),   // CoopVoice.cs
        });
        return l;
    }

    List<KeyBind> _kbList;
    Dictionary<string, KeyBind> _kbMap;
    void KBEnsure()
    {
        if (_kbMap != null) return;
        _kbList = KeyBindSpec();
        _kbMap = _kbList.ToDictionary(b => b.Id);
    }

    const long KModMask = (long)KeyModifierMask.MaskShift | (long)KeyModifierMask.MaskCtrl | (long)KeyModifierMask.MaskAlt | (long)KeyModifierMask.MaskMeta | (long)KeyModifierMask.MaskCmdOrCtrl;
    static Key KCode(Key combo) => (Key)((long)combo & ~KModMask);
    static bool KHas(Key combo, KeyModifierMask m) => ((long)combo & (long)m) != 0;
    static bool KIsModifier(Key code) => code is Key.Shift or Key.Ctrl or Key.Alt or Key.Meta;
    static bool KIsTypedChar(Key code) { long c = (long)code; return c >= 33 && c <= 126 && !char.IsLetterOrDigit((char)c) && code is not (Key.Bracketleft or Key.Bracketright or Key.Comma or Key.Period or Key.Minus or Key.Quoteleft or Key.Slash or Key.Semicolon or Key.Apostrophe or Key.Backslash or Key.Equal); }
    static string ScopeFamily(string scope) => scope is ScEditor or ScSel or ScNewPath or ScCustom ? ScEditor : scope;

    Key KBKey(string id) { KBEnsure(); return _kbMap.TryGetValue(id, out var b) ? b.Cur : Key.None; }

    // Does this key press trigger the action?
    bool KB(string id, InputEventKey k)
    {
        KBEnsure();
        return k != null && _kbMap.TryGetValue(id, out var b) && KBMatch(b, k);
    }
    bool KBAny(InputEventKey k, params string[] ids) { foreach (var id in ids) if (KB(id, k)) return true; return false; }
    int? KBSculptOp(InputEventKey k)
    {
        if (KB("sculpt.op9b", k)) return 9;
        for (int i = 0; i < SculptOpNames.Length; i++) if (KB($"sculpt.op{i}", k)) return i;
        return null;
    }
    // _UnhandledInput hook (start of the key branch): actions that only had a menu entry / toolbar button (no default key).
    bool KBExtraKey(InputEventKey k)
    {
        if (KB("tool.planner", k)) { ToggleBuildPlanner(); return true; }
        if (KB("tool.boatplanner", k)) { ToggleBoatPlanner(); return true; }
        if (KB("tool.paths", k)) { OnMenuTools(11); return true; }
        if (KB("view.sockets", k)) { ToggleSocketsView(); return true; }
        if (KB("view.cinema", k)) { ToggleCinemaWindow(); return true; }
        if (KB("ent.data", k)) { OpenExtWindow(); return true; }
        if (KB("ent.plugin", k)) { TogglePluginBuildWindow(); return true; }
        if (KB("view.find", k)) { ToggleFind(); return true; }   // FindMenu.cs
        return false;
    }
    int? KBPaintCh(InputEventKey k) { for (int i = 0; i < 8; i++) if (KB($"paint.ch{i}", k)) return i; return null; }

    bool KBMatch(KeyBind b, InputEventKey k)
    {
        var combo = b.Cur;
        if (combo == Key.None) return false;
        var code = KCode(combo);
        bool typed = KIsTypedChar(code) && (k.Unicode == (long)code || k.Keycode == code);
        if (!typed && k.Keycode != code) return false;
        if (KIsModifier(code)) return true;
        if (k.CtrlPressed != KHas(combo, KeyModifierMask.MaskCtrl) || k.AltPressed != KHas(combo, KeyModifierMask.MaskAlt)) return false;
        if (typed) return true;   // Shift is part of the typed character
        if (KHas(combo, KeyModifierMask.MaskShift)) return k.ShiftPressed;
        if (!k.ShiftPressed) return true;
        string fam = ScopeFamily(b.Scope);   // Shift held on a binding without Shift: give way to a Shift combo / typed character of the same family
        foreach (var o in _kbList)
        {
            if (o == b || o.Cur == Key.None || ScopeFamily(o.Scope) != fam) continue;
            var oc = KCode(o.Cur);
            if (oc == code && KHas(o.Cur, KeyModifierMask.MaskShift) && KHas(o.Cur, KeyModifierMask.MaskCtrl) == k.CtrlPressed && KHas(o.Cur, KeyModifierMask.MaskAlt) == k.AltPressed) return false;
            if (KIsTypedChar(oc) && k.Unicode == (long)oc) return false;
        }
        return true;
    }

    // Is the action's key held down right now (camera / walking / snap)?
    bool KBHeld(string id)
    {
        KBEnsure();
        if (!_kbMap.TryGetValue(id, out var b) || b.Cur == Key.None) return false;
        var code = KCode(b.Cur);
        if (!Input.IsKeyPressed(code)) return false;
        if (KHas(b.Cur, KeyModifierMask.MaskCtrl) && !Input.IsKeyPressed(Key.Ctrl)) return false;
        if (KHas(b.Cur, KeyModifierMask.MaskAlt) && !Input.IsKeyPressed(Key.Alt)) return false;
        if (KHas(b.Cur, KeyModifierMask.MaskShift) && !Input.IsKeyPressed(Key.Shift)) return false;
        return true;
    }

    // ---------------- names ----------------
    static readonly Dictionary<Key, string> KeyNiceNames = new()
    {
        [Key.Quoteleft] = "`", [Key.Braceleft] = "{", [Key.Braceright] = "}", [Key.Parenright] = ")", [Key.Exclam] = "!", [Key.Bracketleft] = "[",
        [Key.Bracketright] = "]", [Key.Comma] = ",", [Key.Period] = ".", [Key.Minus] = "−", [Key.Pageup] = "Page Up", [Key.Pagedown] = "Page Down",
        [Key.Escape] = "Esc", [Key.Delete] = "Del", [Key.Capslock] = "Caps Lock", [Key.Menu] = "Menu key", [Key.Up] = "↑", [Key.Down] = "↓",
        [Key.Left] = "←", [Key.Right] = "→", [Key.Ctrl] = "Ctrl", [Key.Shift] = "Shift", [Key.Alt] = "Alt", [Key.Space] = "Space", [Key.Equal] = "=",
        [Key.Slash] = "/", [Key.Backslash] = "\\", [Key.Semicolon] = ";", [Key.Apostrophe] = "'",
    };
    static string KeyText(Key combo)
    {
        if (combo == Key.None) return "—";
        var code = KCode(combo);
        string s = "";
        if (KHas(combo, KeyModifierMask.MaskCtrl)) s += "Ctrl+";
        if (KHas(combo, KeyModifierMask.MaskAlt)) s += "Alt+";
        if (KHas(combo, KeyModifierMask.MaskShift)) s += "Shift+";
        if (KHas(combo, KeyModifierMask.MaskMeta)) s += "Meta+";
        return s + (KeyNiceNames.TryGetValue(code, out var n) ? n : OS.GetKeycodeString(code));
    }
    string KBText(string id) => KeyText(KBKey(id));

    // ---------------- conflicts ----------------
    List<(KeyBind a, KeyBind b)> KBConflicts()
    {
        KBEnsure();
        var res = new List<(KeyBind, KeyBind)>();
        for (int i = 0; i < _kbList.Count; i++)
            for (int j = i + 1; j < _kbList.Count; j++)
            {
                var a = _kbList[i]; var b = _kbList[j];
                if (a.Cur != Key.None && a.Cur == b.Cur && a.Scope == b.Scope) res.Add((a, b));
            }
        return res;
    }
    List<KeyBind> KBConflictsOf(KeyBind b) => b.Cur == Key.None ? new() : _kbList.Where(o => o != b && o.Cur == b.Cur && o.Scope == b.Scope).ToList();

    void KBSet(string id, Key combo)
    {
        KBEnsure();
        if (!_kbMap.TryGetValue(id, out var b)) return;
        b.Cur = combo;
        GD.Print($"[keys] {id} = {KeyText(combo)}");
        KBChanged();
    }
    void KBResetAll()
    {
        KBEnsure();
        foreach (var b in _kbList) b.Cur = b.Default;
        GD.Print("[keys] all keys reset to the defaults");
        KBChanged();
    }
    void KBChanged()
    {
        _kbVersion++;
        SavePrefs();
        RefreshMenuAccels();
        if (_keysPanel != null && GodotObject.IsInstanceValid(_keysPanel) && _keysPanel.FindChildren("*", "RichTextLabel", true, false).OfType<RichTextLabel>().FirstOrDefault() is RichTextLabel rt) rt.Text = KeysHelpText2();
        KBRefreshRows();
    }

    // ---------------- prefs ----------------
    void LoadPrefsKeys(ConfigFile cf)
    {
        KBEnsure();
        foreach (var b in _kbList) b.Cur = b.Default;
        _kbVersion++;
        if (!cf.HasSection("keys")) return;
        int n = 0;
        foreach (var k in cf.GetSectionKeys("keys"))
            if (_kbMap.TryGetValue(k, out var b)) { var v = cf.GetValue("keys", k); if (v.VariantType == Variant.Type.Int) { b.Cur = (Key)v.AsInt64(); n++; } }
        if (n > 0) GD.Print($"[keys] {n} rebound key(s) loaded");
    }
    void SavePrefsKeys(ConfigFile cf)
    {
        KBEnsure();
        foreach (var b in _kbList) if (b.Cur != b.Default) cf.SetValue("keys", b.Id, (long)b.Cur);
    }

    // ---------------- menus ----------------
    // Menu entries with a shortcut get the binding whose default is that shortcut (first in table order).
    readonly Dictionary<MenuEntry, string> _menuKb = new();
    string MenuKbId(MenuEntry e)
    {
        if (_menuKb.TryGetValue(e, out var id)) return id;
        KBEnsure();
        id = e.Kb ?? (e.Accel == Key.None ? null : _kbList.FirstOrDefault(b => b.Default == e.Accel && ScopeFamily(b.Scope) == ScEditor)?.Id);
        _menuKb[e] = id;
        return id;
    }
    void RefreshMenuAccels()
    {
        foreach (var (pm, map) in _menuMap)
        {
            if (!GodotObject.IsInstanceValid(pm)) continue;
            foreach (var (mid, e) in map)
            {
                string id = MenuKbId(e);
                if (id == null) continue;
                int ix = pm.GetItemIndex((int)mid);
                if (ix >= 0 && pm.GetItemAccelerator(ix) != KBKey(id)) pm.SetItemAccelerator(ix, KBKey(id));
            }
        }
    }

    // ---------------- Help ▸ Keyboard Shortcuts ----------------
    string KeysHelpText2()
    {
        KBEnsure();
        var sb = new System.Text.StringBuilder();
        void H(string s) => sb.Append($"\n[b][color=#8fd1ff]{s}[/color][/b]\n");
        void K(string key, string act) => sb.Append($"  [color=#ffd479]{key}[/color]  —  {act}\n");
        sb.Append($"[b][font_size=18]KEYBOARD SHORTCUTS[/font_size][/b]  [color=#999999]({KBText("view.keys")} closes)[/color]\n");
        sb.Append("[color=#b9c7d6]Change any key in Edit ▸ Preferences ▸ Keybindings.[/color]\n");
        H("Mouse");
        K("Right mouse (hold)", $"look around; {KBText("cam.fwd")} {KBText("cam.left")} {KBText("cam.back")} {KBText("cam.right")} fly, {KBText("cam.flyup")} / {KBText("cam.flydown")} or {KBText("cam.up")} / {KBText("cam.down")} up / down, wheel = speed");
        K("Left click / drag", "select / move (drag on empty ground: box select)");
        K("Ctrl + click", "add to / remove from the selection");
        K($"{KBText("sel.boxmod")} + drag", "box select, also when it starts on a prefab (Shift adds to the selection, Ctrl removes)");
        K($"{KBText("sel.boxmod")} + click", "cycle the prefabs under the cursor");
        K($"{KBText("gizmo.ground")} + drag a selected prefab or move arrow", "move along the terrain: the moved prefabs stay on the ground (a group keeps its shape)");
        K("Middle click", "list the prefabs under the cursor");
        K("Library: double-click / drag", "place at the view centre / drop into the view");
        foreach (var g in _kbList.GroupBy(b => b.Group))
        {
            H(g.Key);
            foreach (var b in g) if (b.Cur != Key.None) K(KeyText(b.Cur), b.Label + (b.Scope is ScEditor or ScCamera ? "" : $" [color=#888888]({b.Scope})[/color]"));
        }
        return sb.ToString();
    }

    int _kbVersion; string _hudKeys; int _hudKeysVer = -1; float _hudKeysSpeed = -1;
    string HudKeysText()
    {
        if (_hudKeys != null && _hudKeysVer == _kbVersion && _hudKeysSpeed == _moveSpeed) return _hudKeys;
        _hudKeysVer = _kbVersion; _hudKeysSpeed = _moveSpeed;
        return _hudKeys = HudKeysBuild();
    }
    string HudKeysBuild() =>
        $"RustBuild  |  RMB look  {KBText("cam.fwd")}{KBText("cam.left")}{KBText("cam.back")}{KBText("cam.right")}  {KBText("cam.flydown")}/{KBText("cam.flyup")}  {KBText("cam.fast")} fast  wheel={_moveSpeed:F0} m/s  |  EDIT: LMB select/drag  Ctrl+click multi  {KBText("sel.boxmod")}+drag box (Move: on a prefab = along the terrain)  {KBText("gizmo.select")} select mode  {KBText("edit.selecttype")} all-of-type  {KBText("edit.rotate")} rotate  arrows/PgUp-Dn nudge  {KBText("cam.focus")} focus  {KBText("edit.duplicate")} duplicate  {KBText("edit.copy")}/{KBText("edit.paste")} copy-paste  {KBText("edit.savecustom")} custom prefab  {KBText("edit.delete")} delete\n" +
        $"TOOLS: {KBText("tool.sculpt")} sculpt  {KBText("tool.paint")} paint  {KBText("tool.scatter")} scatter  {KBText("tool.fill")} fill  {KBText("ent.npc")} npc  {KBText("ent.vehicle")} vehicle  {KBText("ent.io")} io  {KBText("view.paths")} paths  {KBText("path.new")} new path  click road→drag nodes  {KBText("path.preview")} road preview  {KBText("view.merge")} merge  |  {KBText("edit.undo")}/{KBText("edit.redo")} undo/redo  {KBText("gizmo.move")}/{KBText("gizmo.rotate")}/{KBText("gizmo.scale")} gizmo  {KBText("time.earlier")} {KBText("time.later")} time  {KBText("time.weather")} weather  {KBText("view.keys")} all keys\n";

    // ---------------- Preferences ▸ Keybindings ----------------
    readonly List<(KeyBind b, Label name, Button key, Button reset, Control row)> _kbRows = new();
    Label _kbConflictLabel;
    LineEdit _kbFilter;
    readonly List<(string group, Control sep, Control label)> _kbHeads = new();
    string _kbCapture;          // binding id waiting for a key
    KeyCaptureNode _kbCapNode;

    void BuildKeybindsPage(TabContainer tabs)
    {
        KBEnsure();
        _kbRows.Clear();
        var vb = SettingsPage(tabs, "Keybindings");
        SNote(vb, "Click a key to change it, then press the new key or combination (Esc cancels; ✕ removes the key, ↺ restores the default). Keys only clash inside the same situation: the Terrain Tool, the planner, flying and play mode have their own keys.");
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 6);
        _kbFilter = new LineEdit { PlaceholderText = "filter actions / keys", ClearButtonEnabled = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _kbFilter.TextChanged += _ => KBRefreshRows();
        top.AddChild(_kbFilter);
        var resetAll = new Button { Text = "Reset all to defaults", FocusMode = Control.FocusModeEnum.None };
        resetAll.Pressed += () => { KBCancelCapture(); KBResetAll(); };
        top.AddChild(resetAll);
        vb.AddChild(top);
        _kbConflictLabel = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(SettingsPageW - 30, 0), Visible = false };
        _kbConflictLabel.AddThemeColorOverride("font_color", new Color(1f, 0.5f, 0.4f));
        vb.AddChild(_kbConflictLabel);
        _kbHeads.Clear();
        foreach (var g in _kbList.GroupBy(b => b.Group))
        {
            var sep = new HSeparator(); vb.AddChild(sep);
            var hl = new Label { Text = g.Key }; hl.AddThemeColorOverride("font_color", new Color(0.56f, 0.82f, 1f)); vb.AddChild(hl);
            _kbHeads.Add((g.Key, sep, hl));
            foreach (var b in g)
            {
                var row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 4);
                var name = new Label { Text = b.Label, CustomMinimumSize = new Vector2(220, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = Control.MouseFilterEnum.Pass, TooltipText = b.Scope == ScEditor ? "" : "Only " + b.Scope.ToLowerInvariant() };
                var key = new Button { CustomMinimumSize = new Vector2(130, 0), FocusMode = Control.FocusModeEnum.None, TooltipText = "Click, then press the new key" };
                var id = b.Id;
                key.Pressed += () => KBBeginCapture(id);
                var reset = new Button { Text = "↺", FocusMode = Control.FocusModeEnum.None, TooltipText = $"Default: {KeyText(b.Default)}" };
                reset.Pressed += () => { KBCancelCapture(); KBSet(id, b.Default); };
                var clear = new Button { Text = "✕", FocusMode = Control.FocusModeEnum.None, TooltipText = "No key" };
                clear.Pressed += () => { KBCancelCapture(); KBSet(id, Key.None); };
                row.AddChild(name); row.AddChild(key); row.AddChild(reset); row.AddChild(clear);
                vb.AddChild(row);
                _kbRows.Add((b, name, key, reset, row));
            }
        }
        KBRefreshRows();
    }

    void KBRefreshRows()
    {
        if (_kbRows.Count == 0) return;
        string f = _kbFilter?.Text.Trim() ?? "";
        foreach (var (b, name, key, reset, row) in _kbRows)
        {
            if (!GodotObject.IsInstanceValid(row)) continue;
            key.Text = _kbCapture == b.Id ? "press a key…" : KeyText(b.Cur);
            var clash = KBConflictsOf(b);
            name.AddThemeColorOverride("font_color", clash.Count > 0 ? new Color(1f, 0.5f, 0.4f) : b.Cur != b.Default ? new Color(1f, 0.85f, 0.45f) : new Color(0.88f, 0.9f, 0.93f));
            key.TooltipText = clash.Count > 0 ? "Also used by: " + string.Join(", ", clash.Select(c => c.Label)) : "Click, then press the new key";
            reset.Disabled = b.Cur == b.Default;
            row.Visible = f.Length == 0 || b.Label.Contains(f, StringComparison.OrdinalIgnoreCase) || KeyText(b.Cur).Contains(f, StringComparison.OrdinalIgnoreCase) || b.Group.Contains(f, StringComparison.OrdinalIgnoreCase);
        }
        foreach (var (grp, sep, hl) in _kbHeads)
        {
            if (!GodotObject.IsInstanceValid(hl)) continue;
            bool any = _kbRows.Any(r => r.b.Group == grp && r.row.Visible);
            sep.Visible = any; hl.Visible = any;
        }
        var cs = KBConflicts();
        if (_kbConflictLabel != null)
        {
            _kbConflictLabel.Visible = cs.Count > 0;
            _kbConflictLabel.Text = cs.Count == 0 ? "" : "⚠ Same key twice: " + string.Join("; ", cs.Take(6).Select(c => $"{KeyText(c.a.Cur)} = {c.a.Label} / {c.b.Label}")) + (cs.Count > 6 ? $" … (+{cs.Count - 6})" : "");
        }
    }

    void KBBeginCapture(string id)
    {
        if (_kbCapNode == null) { _kbCapNode = new KeyCaptureNode { Name = "KeyCapture", M = this }; AddChild(_kbCapNode); }
        _kbCapture = id;
        _kbCapNode.Reset();
        KBRefreshRows();
    }
    void KBCancelCapture() { if (_kbCapture == null) return; _kbCapture = null; KBRefreshRows(); }
    internal void KBCaptured(Key combo)
    {
        string id = _kbCapture;
        _kbCapture = null;
        if (id == null) return;
        KBSet(id, combo);
        var b = _kbMap[id];
        var clash = KBConflictsOf(b);
        if (clash.Count > 0) GD.Print($"[keys] warning: {KeyText(combo)} is also used by {string.Join(", ", clash.Select(c => c.Id))}");
    }
    internal bool KBCapturing => _kbCapture != null;
    internal void KBCaptureCancelled() => KBCancelCapture();

    // ---------------- verifier ----------------
    // DebugKeybinds() starts the test (real input events through Input.ParseInputEvent, the whole input pipeline);
    // DebugKeybinds() again returns the result.
    string _kbTest; bool _kbTestRunning;

    async System.Threading.Tasks.Task KBTest()
    {
        var fails = new List<string>(); var notes = new List<string>();
        var saved = _kbList.ToDictionary(b => b.Id, b => b.Cur);
        try
        {
            KBResetAll();
            var dc = KBConflicts();
            if (dc.Count > 0) fails.Add("defaultConflicts:" + string.Join(",", dc.Select(c => c.a.Id + "=" + c.b.Id)));
            // menu accelerators = bindings
            int menuChecked = 0;
            foreach (var (pm, map) in _menuMap)
                foreach (var (mid, e) in map)
                {
                    if (e.Accel == Key.None && e.Kb == null) continue;
                    string id = MenuKbId(e);
                    if (id == null) { fails.Add("menuNoBinding:" + e.Label); continue; }
                    int ix = pm.GetItemIndex((int)mid);
                    if (ix >= 0 && pm.GetItemAccelerator(ix) != KBKey(id)) fails.Add($"menuAccel:{e.Label}");
                    menuChecked++;
                }
            notes.Add($"menuAccels={menuChecked} bindings={_kbList.Count}");
            // matching rules on the defaults
            InputEventKey Ev(Key c, bool ctrl = false, bool shift = false, bool alt = false, long uni = 0) => new() { Keycode = c, PhysicalKeycode = c, CtrlPressed = ctrl, ShiftPressed = shift, AltPressed = alt, Unicode = uni, Pressed = true };
            (string what, bool got, bool want)[] rules =
            {
                ("Ctrl+Z undo", KB("edit.undo", Ev(Key.Z, true)), true), ("Z not undo", KB("edit.undo", Ev(Key.Z)), false),
                ("Ctrl+Shift+Z not undo", KB("edit.undo", Ev(Key.Z, true, true)), false), ("Ctrl+Shift+Z redo2", KB("edit.redo2", Ev(Key.Z, true, true)), true),
                ("Shift+R rotate", KB("edit.rotate", Ev(Key.R, shift: true)), true), ("Shift+G not paint", KB("tool.paint", Ev(Key.G, shift: true)), false),
                ("Shift+G drop", KB("edit.drop", Ev(Key.G, shift: true)), true), ("{ timeweather", KB("view.timeweather", Ev(Key.Bracketleft, shift: true, uni: '{')), true),
                ("Shift+[ not brush", KB("brush.smaller", Ev(Key.Bracketleft, shift: true, uni: '{')), false), ("Shift+1 not gizmo", KB("gizmo.move", Ev(Key.Key1, shift: true, uni: '!')), false),
                ("Shift+Up nudge", KB("edit.nudge.n", Ev(Key.Up, shift: true)), true), ("Alt+Enter not finish", KB("path.finish", Ev(Key.Enter, alt: true)), false),
            };
            foreach (var (what, got, want) in rules) if (got != want) fails.Add("rule:" + what);
            // rebind a key and use it with real input
            GetViewport().GuiReleaseFocus();
            ClearSelection(); SetSelectMode();
            bool p0 = _pathsVisible;
            KBSet("view.paths", Key.J);
            await KBPress(Key.V);
            bool afterOld = _pathsVisible;
            await KBPress(Key.J);
            bool afterNew = _pathsVisible;
            if (afterOld != p0) fails.Add("oldKeyStillWorks");
            if (afterNew == p0) fails.Add("newKeyDoesNothing");
            if (afterNew != p0) await KBPress(Key.J);   // back
            int pathsIx = -1; PopupMenu viewPm = null;
            foreach (var (pm, map) in _menuMap) foreach (var (mid, e) in map) if (e.Label == "Show Paths") { viewPm = pm; pathsIx = pm.GetItemIndex((int)mid); }
            if (viewPm == null || pathsIx < 0 || viewPm.GetItemAccelerator(pathsIx) != Key.J) fails.Add("menuLabelNotUpdated");
            if (!KeysHelpText2().Contains("[color=#ffd479]J[/color]  —  Show paths")) fails.Add("helpNotUpdated");
            notes.Add($"paths {p0}->V:{afterOld}->J:{afterNew}");
            // held key: camera up rebound to U
            KBSet("cam.up", Key.U);
            CamTestRmb(true); for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);   // CameraInput.cs: raise / lower need RMB
            float y0 = _cam.GlobalPosition.Y;
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.U, PhysicalKeycode = Key.U, Pressed = true });
            for (int i = 0; i < 20; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.U, PhysicalKeycode = Key.U, Pressed = false });
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            float y1 = _cam.GlobalPosition.Y;
            CamTestRmb(false);
            if (y1 <= y0 + 0.01f) fails.Add($"heldKeyCameraUp {y0:F2}->{y1:F2}");
            notes.Add($"camY {y0:F1}->{y1:F1} with U");
            // conflict detection
            KBSet("edit.copy", KCtrl(Key.Z));
            if (!KBConflicts().Any(c => (c.a.Id == "edit.undo" && c.b.Id == "edit.copy") || (c.b.Id == "edit.undo" && c.a.Id == "edit.copy"))) fails.Add("conflictNotFound");
            if (_kbConflictLabel != null && !_kbConflictLabel.Visible) fails.Add("conflictLabelHidden");
            // prefs round trip
            KBSet("edit.copy", KCtrl(Key.K));
            var cf = new ConfigFile(); cf.Load(PrefsPath);
            KBEnsure(); foreach (var b in _kbList) b.Cur = b.Default;
            LoadPrefsKeys(cf);
            if (KBKey("edit.copy") != KCtrl(Key.K) || KBKey("view.paths") != Key.J || KBKey("cam.up") != Key.U) fails.Add("prefsRoundTrip");
            // capture node: Ctrl+K pressed while capturing
            KBBeginCapture("time.noon");
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.Ctrl, PhysicalKeycode = Key.Ctrl, CtrlPressed = true, Pressed = true });
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.N, PhysicalKeycode = Key.N, CtrlPressed = true, Pressed = true });
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.N, PhysicalKeycode = Key.N, CtrlPressed = true, Pressed = false });
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.Ctrl, PhysicalKeycode = Key.Ctrl, Pressed = false });
            for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (KBKey("time.noon") != KCtrl(Key.N) || _kbCapture != null) fails.Add($"capture got {KeyText(KBKey("time.noon"))}");
            KBResetAll();
            if (_kbList.Any(b => b.Cur != b.Default)) fails.Add("resetAll");
        }
        catch (Exception ex) { fails.Add("EXC " + ex.Message); }
        finally
        {
            foreach (var b in _kbList) b.Cur = saved[b.Id];
            KBChanged();
            _kbTest = (fails.Count == 0 ? "ok " : "FAIL " + string.Join(" ", fails) + " | ") + string.Join(" ", notes);
            GD.Print("[keys] " + _kbTest);
            _kbTestRunning = false;
        }
    }

    async System.Threading.Tasks.Task KBPress(Key k)
    {
        Input.ParseInputEvent(new InputEventKey { Keycode = k, PhysicalKeycode = k, Pressed = true });
        Input.ParseInputEvent(new InputEventKey { Keycode = k, PhysicalKeycode = k, Pressed = false });
        for (int i = 0; i < 3; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }
}

// Sees keys before the GUI while Preferences ▸ Keybindings waits for a new key. A modifier pressed and released alone
// binds that modifier (hold actions: camera down, snap); Esc or a mouse click cancels.
public partial class KeyCaptureNode : Node
{
    internal Main M;
    Key _mods; bool _modOnly;
    public override void _Ready() => ProcessMode = ProcessModeEnum.Always;
    internal void Reset() { _mods = Key.None; _modOnly = false; }
    public override void _Input(InputEvent e)
    {
        if (M == null || !M.KBCapturing) return;
        if (e is InputEventMouseButton mb && mb.Pressed) { M.KBCaptureCancelled(); return; }
        if (e is not InputEventKey k) return;
        GetViewport().SetInputAsHandled();
        var code = k.Keycode;
        bool isMod = code is Key.Shift or Key.Ctrl or Key.Alt or Key.Meta;
        if (k.Pressed)
        {
            if (k.Echo) return;
            if (isMod) { _modOnly = true; _mods = code; return; }
            _modOnly = false;
            if (code == Key.Escape && !k.CtrlPressed && !k.AltPressed && !k.ShiftPressed) { M.KBCaptureCancelled(); return; }
            long combo = (long)code;
            if (k.CtrlPressed) combo |= (long)KeyModifierMask.MaskCtrl;
            if (k.AltPressed) combo |= (long)KeyModifierMask.MaskAlt;
            if (k.ShiftPressed) combo |= (long)KeyModifierMask.MaskShift;
            M.KBCaptured((Key)combo);
        }
        else if (isMod && _modOnly && code == _mods) { _modOnly = false; M.KBCaptured(code); }
    }
}
