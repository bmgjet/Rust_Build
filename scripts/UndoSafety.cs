using Godot;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RustBuild.MapIO;

namespace RustBuild;

// Undo safety (ui41): Ctrl+Z / Ctrl+Y, Edit ▸ Undo / Redo and the Undo History window ask before they revert or re-apply a
// massive step: "Undo <step>? This reverts <summary>." with Undo / Cancel. Co-op undo is local (it produces a change that
// syncs), so a co-op player gets the same prompt. Small steps never ask. Scripted undo (generators, verifiers, AI tools)
// does not ask. A step is massive when it holds ≥ 500 prefabs, ≥ 25 paths, terrain over ≥ 25 % of the map, or is a whole-map
// step by kind (procedural map / steps, Set Up the Terrain, heightmap import). Sizes are measured from the step's own data
// (prefab records, paths, and changed texels in its before/after layer arrays), once per step.
public partial class Main
{
    const int UndoSafetyBigPrefabs = 500, UndoSafetyBigPaths = 25; const double UndoSafetyBigTerrain = 0.25;
    sealed class UndoSize { public int Prefabs, Paths; public double Terrain; public bool Kind; public string Label; }
    readonly ConditionalWeakTable<IUndoable, UndoSize> _undoSafetyCache = new();
    ConfirmationDialog _undoSafetyDlg;
    public bool UndoSafetyEnabled = true;   // prefs [editing] confirmBigUndo
    int _undoSafetyAsked; string _undoSafetyLastAsk = "";

    static readonly string[] UndoSafetyKindWords = { "procedural map", "procedural steps", "set up the terrain", "terrain setup", "heightmap import", "height map import" };

    bool UndoSafetyIsBig(UndoSize s) => s.Kind || s.Prefabs >= UndoSafetyBigPrefabs || s.Paths >= UndoSafetyBigPaths || s.Terrain >= UndoSafetyBigTerrain;

    string UndoSafetySummary(UndoSize s)
    {
        var parts = new List<string>();
        if (s.Prefabs > 0) parts.Add($"{s.Prefabs:N0} prefab{(s.Prefabs == 1 ? "" : "s")}");
        if (s.Paths > 0) parts.Add($"{s.Paths:N0} path{(s.Paths == 1 ? "" : "s")}");
        if (s.Terrain >= 0.9) parts.Add("terrain across the whole map");
        else if (s.Terrain >= 0.01) parts.Add($"terrain over {s.Terrain * 100:0}% of the map");
        if (parts.Count == 0) return "a whole-map step";
        return parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }

    UndoSize UndoSafetyMeasure(IUndoable op)
    {
        if (op == null) return new UndoSize();
        if (_undoSafetyCache.TryGetValue(op, out var c)) return c;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var w = new UndoWalk(this);
        try { w.Walk(op, 0); } catch (Exception e) { GD.PrintErr("[undo] measure: " + e.Message); }
        string lab = (op.Label ?? "").ToLowerInvariant();
        var s = new UndoSize { Prefabs = w.Insts.Count + w.Records, Paths = w.Paths.Count, Terrain = w.TerrainShare(), Label = op.Label ?? "step" };
        s.Kind = UndoSafetyKindWords.Any(lab.Contains);
        _undoSafetyCache.Add(op, s);
        GD.Print($"[undo] size of '{s.Label}': {s.Prefabs} prefabs, {s.Paths} paths, terrain {s.Terrain * 100:0.#}%, kind={s.Kind} ({sw.ElapsedMilliseconds} ms, {w.Visited} objects)");
        return s;
    }

    // Reflection walk over a step's data: counts distinct prefab instances / prefab records / paths and collects big layer arrays.
    sealed class UndoWalk
    {
        readonly Main m; public int Visited, Records;
        public readonly HashSet<object> Insts = new(ReferenceEqualityComparer.Instance), Paths = new(ReferenceEqualityComparer.Instance);
        readonly HashSet<object> seen = new(ReferenceEqualityComparer.Instance), recs = new(ReferenceEqualityComparer.Instance);
        readonly List<Array> arrays = new();
        readonly int minArr; readonly long baseTexels; readonly HashSet<long> layerLens = new(); readonly long splatLen, splatPlane;
        public UndoWalk(Main m)
        {
            this.m = m;
            long h = m._heightRaw?.Length ?? 0, s = (long)m._splatRes * m._splatRes;
            baseTexels = Math.Max(1, h > 0 && s > 0 ? Math.Min(h, s) : Math.Max(h, s));
            minArr = (int)Math.Max(4096, baseTexels / 50);
            foreach (long n in new[] { h, s, (long)(m._splat?.Length ?? 0) }) if (n > 0) layerLens.Add(n);
            splatLen = m._splat?.Length ?? -1; splatPlane = s;
        }
        static readonly Dictionary<Type, FieldInfo[]> Fields = new();
        static FieldInfo[] FieldsOf(Type t)
        {
            lock (Fields)
            {
                if (Fields.TryGetValue(t, out var f)) return f;
                var l = new List<FieldInfo>();
                for (var b = t; b != null && b != typeof(object); b = b.BaseType)
                    l.AddRange(b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(x => !x.FieldType.IsPointer));
                return Fields[t] = l.ToArray();
            }
        }
        static bool Ours(Type t)
        {
            string ns = t.Namespace ?? "";
            if (ns.StartsWith("RustBuild")) return true;
            if (t.Name.StartsWith("ValueTuple") || t.Name.StartsWith("Tuple") || t.Name.StartsWith("KeyValuePair")) return true;
            return t.IsDefined(typeof(CompilerGeneratedAttribute), false);
        }
        public void Walk(object o, int depth)
        {
            if (o == null || depth > 8 || Visited > 3_000_000) return;
            var t = o.GetType();
            if (t.IsPrimitive || t.IsEnum || o is string || o is Main || o is GodotObject || o is decimal) return;
            Visited++;
            if (o is Inst ins) { Insts.Add(ins); return; }
            if (o is PrefabData) { if (recs.Add(o)) Records++; return; }
            if (o is PathData pd) { Paths.Add(pd); return; }
            if (o is WorldData) return;   // the live map (an op that keeps a reference to it is not a whole-map step)
            if (o is Array arr && t.GetElementType() is Type et && (et.IsPrimitive))
            {
                if (arr.Length >= minArr && seen.Add(arr)) arrays.Add(arr);
                return;
            }
            if (o is Delegate d) { foreach (var dd in d.GetInvocationList()) Walk(dd.Target, depth + 1); return; }
            if (!t.IsValueType && !seen.Add(o)) return;
            if (o is IEnumerable e && (Ours(t) || t.Namespace?.StartsWith("System") == true))
            {
                if (o is IDictionary dict) { foreach (DictionaryEntry de in dict) { Walk(de.Key, depth + 1); Walk(de.Value, depth + 1); } return; }
                foreach (var x in e) Walk(x, depth + 1);
                return;
            }
            if (!Ours(t)) return;
            foreach (var f in FieldsOf(t)) { var ft = f.FieldType; if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string)) continue; Walk(f.GetValue(o), depth + 1); }
        }
        // Share of the map's terrain the step changes: same-size arrays are before/after pairs (changed elements counted), a lone
        // array (changed-texel index list) counts in full.
        public double TerrainShare()
        {
            double best = 0;
            foreach (var g in arrays.GroupBy(a => (a.GetType(), a.Length)))
            {
                var l = g.ToList(); long len = g.Key.Length, changed = 0;
                if (l.Count == 1) { if (g.Key.Item1 != typeof(int[]) && !layerLens.Contains(len)) continue; changed = len; }   // lone: index list or a full layer
                else for (int i = 0; i < l.Count; i++) for (int j = i + 1; j < l.Count; j++) changed = Math.Max(changed, Diff(l[i], l[j]));
                if (len == splatLen && splatPlane > 0 && l.Count > 1 && l[0] is byte[])   // planar splat: a texel counts once when any layer changed
                {
                    changed = 0;
                    for (int i = 0; i < l.Count; i++) for (int j = i + 1; j < l.Count; j++) changed = Math.Max(changed, PlanarDiff((byte[])l[i], (byte[])l[j], splatPlane));
                    len = splatPlane;
                }
                best = Math.Max(best, Math.Min(1.0, changed / (double)Math.Max(len, baseTexels)));
            }
            return best;
        }
        static long PlanarDiff(byte[] a, byte[] b, long plane)
        {
            int planes = (int)(a.Length / plane); long n = 0, st = Math.Max(1, plane / 1_000_000);   // sampled: ≤ 1M texels
            for (long t = 0; t < plane; t += st) for (int p = 0; p < planes; p++) { long i = p * plane + t; if (a[i] != b[i]) { n++; break; } }
            return n * st;
        }
        static long Diff(Array a, Array b)
        {
            long n = 0; int st = Math.Max(1, a.Length / 2_000_000);   // sampled: ≤ 2M elements
            switch (a)
            {
                case short[] x: { var y = (short[])b; for (int i = 0; i < x.Length; i += st) if (x[i] != y[i]) n++; break; }
                case byte[] x: { var y = (byte[])b; for (int i = 0; i < x.Length; i += st) if (x[i] != y[i]) n++; break; }
                case int[] x: { var y = (int[])b; for (int i = 0; i < x.Length; i += st) if (x[i] != y[i]) n++; break; }
                case float[] x: { var y = (float[])b; for (int i = 0; i < x.Length; i += st) if (x[i] != y[i]) n++; break; }
                case ushort[] x: { var y = (ushort[])b; for (int i = 0; i < x.Length; i += st) if (x[i] != y[i]) n++; break; }
                default: return a.Length;
            }
            return n * st;
        }
    }

    // ---------------------------------------------------------------- user-facing undo / redo (keys, Edit menu, history)
    void UserUndo() => UndoSafetyAsk(false, () => Undo());
    void UserRedo() => UndoSafetyAsk(true, () => Redo());

    void UndoSafetyAsk(bool redo, Action go)
    {
        if (_undoSafetyDlg != null && IsInstanceValid(_undoSafetyDlg) && _undoSafetyDlg.Visible) return;   // a prompt is already up
        var op = redo ? (_undoTop < _undoStack.Count ? _undoStack[_undoTop] : null) : (_undoTop > 0 ? _undoStack[_undoTop - 1] : null);
        if (op == null || !UndoSafetyEnabled) { go(); return; }
        var s = UndoSafetyMeasure(op);
        if (!UndoSafetyIsBig(s)) { go(); return; }
        string verb = redo ? "Redo" : "Undo";
        UndoSafetyPrompt($"{verb} a big step", $"{verb} {s.Label}? This {(redo ? "re-applies" : "reverts")} {UndoSafetySummary(s)}.", verb, go);
    }

    // Undo History click: ask when a massive step lies between here and the target.
    void UndoSafetyRevertToDepth(int target, Action go)
    {
        target = Mathf.Clamp(target, 0, _undoStack.Count);
        if (!UndoSafetyEnabled || target == _undoTop) { go(); return; }
        int a = Math.Min(target, _undoTop), b = Math.Max(target, _undoTop);
        var big = new List<UndoSize>();
        for (int i = a; i < b; i++) { var s = UndoSafetyMeasure(_undoStack[i]); if (UndoSafetyIsBig(s)) big.Add(s); }
        if (big.Count == 0) { go(); return; }
        bool redo = target > _undoTop; string verb = redo ? "Redo" : "Undo";
        string what = big.Count == 1 ? big[0].Label : $"{big.Count} big steps";
        string text = $"{verb} {what}? This {(redo ? "re-applies" : "reverts")} {(big.Count == 1 ? UndoSafetySummary(big[0]) : string.Join("; ", big.Select(x => $"{x.Label}: {UndoSafetySummary(x)}")))}.";
        UndoSafetyPrompt($"{verb} a big step", text, verb, go, () => RefreshUndoHistory());
    }

    void UndoSafetyPrompt(string title, string text, string ok, Action go, Action cancel = null)
    {
        if (_undoSafetyDlg != null && IsInstanceValid(_undoSafetyDlg)) { _undoSafetyDlg.Hide(); _undoSafetyDlg.QueueFree(); }
        var dlg = _undoSafetyDlg = new ConfirmationDialog { Title = title, DialogText = text, OkButtonText = ok, Exclusive = true };
        dlg.CancelButtonText = "Cancel";
        dlg.GetLabel().AutowrapMode = TextServer.AutowrapMode.WordSmart;
        dlg.GetLabel().CustomMinimumSize = new Vector2(420, 0);
        dlg.Confirmed += () => { dlg.QueueFree(); _undoSafetyDlg = null; GD.Print($"[undo] confirmed: {text}"); go(); };
        dlg.Canceled += () => { dlg.QueueFree(); _undoSafetyDlg = null; GD.Print($"[undo] cancelled: {text}"); cancel?.Invoke(); };
        AddChild(dlg);
        dlg.PopupCentered();
        _undoSafetyAsked++; _undoSafetyLastAsk = text;
        GD.Print($"[undo] ask: {text}");
    }

    void LoadPrefsUndo(ConfigFile cf) => UndoSafetyEnabled = (bool)cf.GetValue("editing", "confirmBigUndo", true);
    void SavePrefsUndo(ConfigFile cf) => cf.SetValue("editing", "confirmBigUndo", UndoSafetyEnabled);


}
