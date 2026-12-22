using Godot;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;

namespace RustBuild;

// Undo depth (Preferences ▸ Editing ▸ Undo): "Automatic" keeps up to UndoAutoMaxSteps steps while the history's memory
// stays under a budget taken from the RAM cap (MemCap.cs, 12 % of it, 0.25–4 GB); a fixed number keeps exactly that many.
// Oldest steps are dropped first, at the end of the frame and never while a progress window is up (multi-step commands
// fold their own pushes by index). Each step's size is estimated once (arrays it holds that the live map does not) and
// shown in the Undo History window and the preferences. Over the RAM cap, MemCap may drop the oldest steps too.
public partial class Main
{
    const int UndoAutoMaxSteps = 1000, UndoMinKeep = 10;
    int _undoStepsPref;   // 0 = automatic
    bool _undoTrimQueued;
    long _undoBytes; int _undoBytesN = -1; IUndoable _undoBytesFirst, _undoBytesLast;
    readonly ConditionalWeakTable<IUndoable, object> _undoSizes = new();
    HashSet<object> _undoLive; ulong _undoLiveMs;
    Label _undoPrefLbl;
    int _undoTrimmedTotal;

    long _undoBudgetTest;   // verifier override
    long UndoBudgetBytes => _undoBudgetTest > 0 ? _undoBudgetTest : (long)(Math.Clamp(MemCapGb * 0.12, 0.25, 4.0) * 1073741824.0);
    int UndoMaxSteps => _undoStepsPref > 0 ? _undoStepsPref : UndoAutoMaxSteps;

    void UndoLoadPrefs(ConfigFile cf) { _undoStepsPref = Math.Clamp((int)(long)cf.GetValue("editing", "undoSteps", 0L), 0, 10000); LoadPrefsUndo(cf); }
    void UndoSavePrefs(ConfigFile cf) { cf.SetValue("editing", "undoSteps", (long)_undoStepsPref); SavePrefsUndo(cf); }

    // Hook: Main.Push.
    void UndoAfterPush()
    {
        if (_undoTrimQueued) return;
        _undoTrimQueued = true;
        Callable.From(UndoTrimNow).CallDeferred();
    }

    void UndoTrimNow()
    {
        _undoTrimQueued = false;
        if (BusyActive || MapLoading) { UndoRetryLater(); return; }
        int n = UndoTrim(UndoMaxSteps, _undoStepsPref > 0 ? long.MaxValue : UndoBudgetBytes, UndoMinKeep);
        if (n > 0 && _undoPanel != null && _undoPanel.Visible) RefreshUndoHistory();
    }

    async void UndoRetryLater()
    {
        if (_undoTrimQueued) return;
        _undoTrimQueued = true;
        await ToSignal(GetTree().CreateTimer(1.0), SceneTreeTimer.SignalName.Timeout);
        if (!IsInsideTree()) return;
        UndoTrimNow();
    }

    // Drops the oldest applied steps while there are more than maxSteps or they hold more than maxBytes (keeping at least
    // minKeep). Never drops redo steps or the step about to be undone first. Returns how many were dropped.
    int UndoTrim(int maxSteps, long maxBytes, int minKeep)
    {
        int dropped = 0;
        long bytes = UndoTotalBytes();
        while (_undoTop > 0 && _undoStack.Count > 0)
        {
            bool overN = _undoStack.Count > maxSteps;
            bool overB = bytes > maxBytes && _undoStack.Count > minKeep;
            if (!overN && !overB) break;
            var op = _undoStack[0];
            bytes -= UndoOpBytes(op);
            _undoStack.RemoveAt(0); _undoTop--; dropped++;
        }
        if (dropped > 0)
        {
            _undoTrimmedTotal += dropped; _unsavedTrimmed = true;   // UnsavedChanges.cs
            _undoBytesN = -1;
            GD.Print($"[undo] dropped {dropped} oldest step(s) (now {_undoTop}/{_undoStack.Count}, {UndoTotalBytes() / 1048576.0:0.0} MB, limit {(_undoStepsPref > 0 ? _undoStepsPref + " steps" : $"auto {UndoAutoMaxSteps} steps / {UndoBudgetBytes / 1048576} MB")})");
        }
        return dropped;
    }

    // Hook: MemCap eviction, after the caches — still over the cap: drop the oldest half of the history's memory.
    int UndoEvictForMemory()
    {
        long total = UndoTotalBytes();
        if (total < 64L << 20 || _undoStack.Count <= UndoMinKeep) return 0;
        return UndoTrim(int.MaxValue, total / 2, UndoMinKeep);
    }

    long UndoTotalBytes()
    {
        int n = _undoStack.Count;
        if (n == _undoBytesN && (n == 0 || (_undoStack[0] == _undoBytesFirst && _undoStack[^1] == _undoBytesLast))) return _undoBytes;
        long s = 0;
        foreach (var op in _undoStack) s += UndoOpBytes(op);
        _undoBytes = s; _undoBytesN = n;
        _undoBytesFirst = n > 0 ? _undoStack[0] : null; _undoBytesLast = n > 0 ? _undoStack[^1] : null;
        return s;
    }

    long UndoOpBytes(IUndoable op)
    {
        if (op == null) return 0;
        if (_undoSizes.TryGetValue(op, out var b)) return (long)b;
        long s;
        try { s = UndoEstimate(op); } catch (Exception e) { GD.PrintErr("[undo] size: " + e.Message); s = 256; }
        _undoSizes.AddOrUpdate(op, s);
        return s;
    }

    // Objects the live editor state references directly (map arrays, entity lists, MapData blobs): an op that points at
    // them (to restore into) does not own that memory.
    HashSet<object> UndoLiveSet()
    {
        ulong now = Time.GetTicksMsec();
        if (_undoLive != null && now - _undoLiveMs < 2000) return _undoLive;
        var live = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var f in typeof(Main).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            var ft = f.FieldType;
            if (ft.IsValueType || ft == typeof(string) || typeof(GodotObject).IsAssignableFrom(ft) || typeof(Delegate).IsAssignableFrom(ft)) continue;
            object v; try { v = f.GetValue(this); } catch { continue; }
            if (v == null) continue;
            if (v is Array || v is ICollection) live.Add(v);
            if (v is MapData md && md.data != null) { live.Add(md); live.Add(md.data); }
        }
        if (_world?.maps != null) foreach (var md in _world.maps) if (md?.data != null) { live.Add(md); live.Add(md.data); }
        _undoLive = live; _undoLiveMs = now;
        return live;
    }

    static readonly Dictionary<Type, FieldInfo[]> _undoFields = new();
    static FieldInfo[] UndoFieldsOf(Type t)
    {
        if (_undoFields.TryGetValue(t, out var fs)) return fs;
        var l = new List<FieldInfo>();
        for (var x = t; x != null && x != typeof(object); x = x.BaseType)
            l.AddRange(x.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly));
        return _undoFields[t] = l.ToArray();
    }
    static int UndoPrimSize(Type t) => t == typeof(bool) || t == typeof(byte) || t == typeof(sbyte) ? 1 : t == typeof(short) || t == typeof(ushort) || t == typeof(char) ? 2
        : t == typeof(long) || t == typeof(ulong) || t == typeof(double) ? 8 : t.IsEnum ? 4 : t.IsPrimitive ? 4 : 8;

    long UndoEstimate(object root)
    {
        var live = UndoLiveSet();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        long Walk(object o, int depth)
        {
            if (o == null) return 0;
            var t = o.GetType();
            if (t.IsPrimitive || t.IsEnum || o is Main || o is GodotObject || o is MemberInfo || o is Type) return 0;
            if (o is Delegate dg) { long ds = 0; foreach (var x in dg.GetInvocationList()) if (x.Target != null && seen.Add(x)) ds += 64 + Walk(x.Target, depth + 1); return ds; }   // closures: captured copies
            if (!t.IsValueType && (live.Contains(o) || !seen.Add(o))) return 0;
            if (o is string s) return 24 + 2L * s.Length;
            if (depth > 14) return 16;
            if (o is Array a)
            {
                var et = t.GetElementType();
                if (et.IsPrimitive || et.IsEnum) return 24 + (long)a.Length * UndoPrimSize(et);
                long sum = 24 + 8L * a.Length;
                if (et.IsValueType && et.Namespace == "Godot") return 24 + (long)a.Length * System.Runtime.InteropServices.Marshal.SizeOf(et);
                foreach (var x in a) sum += Walk(x, depth + 1);
                return sum;
            }
            if (o is IDictionary d)
            {
                long sum = 64 + 24L * d.Count;
                foreach (DictionaryEntry e in d) sum += Walk(e.Key, depth + 1) + Walk(e.Value, depth + 1);
                return sum;
            }
            if (o is IEnumerable en && (o is ICollection || t.IsGenericType && t.Namespace == "System.Collections.Generic"))
            {
                long sum = 48;
                var ga = t.IsGenericType ? t.GetGenericArguments() : Type.EmptyTypes;
                var et = ga.Length == 1 ? ga[0] : null;
                int cnt = o is ICollection c ? c.Count : 0;
                if (et != null && (et.IsPrimitive || et.IsEnum)) return sum + (long)cnt * UndoPrimSize(et);
                if (et != null && et.IsValueType && et.Namespace == "Godot") return sum + (long)cnt * System.Runtime.InteropServices.Marshal.SizeOf(et);
                foreach (var x in en) sum += 8 + Walk(x, depth + 1);
                return sum;
            }
            long size = t.IsValueType ? 0 : 16;
            foreach (var f in UndoFieldsOf(t))
            {
                var ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum) { size += UndoPrimSize(ft); continue; }
                if (ft.IsValueType && ft.Namespace == "Godot") { size += System.Runtime.InteropServices.Marshal.SizeOf(ft); continue; }
                size += ft.IsValueType ? 0 : 8;
                object v; try { v = f.GetValue(o); } catch { continue; }
                size += Walk(v, depth + 1);
            }
            return size;
        }
        return Walk(root, 0);
    }

    static string UndoFmtBytes(long b) => b >= 1L << 30 ? $"{b / 1073741824.0:0.00} GB" : b >= 1L << 20 ? $"{b / 1048576.0:0.0} MB" : $"{Math.Max(0, b) / 1024.0:0} KB";

    string UndoMemText()
    {
        long b = UndoTotalBytes();
        string lim = _undoStepsPref > 0 ? $"limit {_undoStepsPref} steps" : $"auto: up to {UndoAutoMaxSteps} steps within {UndoFmtBytes(UndoBudgetBytes)}";
        return $"{_undoStack.Count} step(s) in memory, {UndoFmtBytes(b)} ({lim})";
    }

    // Editing tab rows (Settings.cs).
    void UndoSettingsRows(VBoxContainer e)
    {
        SHead(e, "Undo");
        SCheck(e, "Automatic undo depth (by RAM)", () => _undoStepsPref == 0, on => { _undoStepsPref = on ? 0 : 300; RefreshSettings(); UndoAfterPush(); },
            $"Keep up to {UndoAutoMaxSteps} steps while the undo history fits in 12 % of the Max RAM setting (General ▸ Memory). Big steps (heightmap imports, large brush strokes) count more.");
        var sp = new SpinBox { MinValue = 10, MaxValue = 10000, Step = 10, Suffix = " steps", CustomMinimumSize = new Vector2(110, 0) };
        sp.ValueChanged += v => { if (_setSync) return; _undoStepsPref = (int)v; SavePrefs(); UndoAfterPush(); if (_undoPrefLbl != null) _undoPrefLbl.Text = UndoMemText(); };
        _setRefresh.Add(() => { sp.Editable = _undoStepsPref > 0; sp.Value = _undoStepsPref > 0 ? _undoStepsPref : UndoAutoMaxSteps; });
        SRow(e, "Undo steps", sp, "How many steps Undo can go back. The oldest step is dropped when a new one is added.");
        _undoPrefLbl = SNote(e, "");
        _setRefresh.Add(() => _undoPrefLbl.Text = UndoMemText());
        SCheck(e, "Ask before undoing a big step", () => UndoSafetyEnabled, on => { UndoSafetyEnabled = on; SavePrefs(); },
            "Undo / Redo of a whole procedural run, Set Up the Terrain, a generator with hundreds of prefabs or a whole-map terrain change asks first. Small steps never ask.");
    }

}
