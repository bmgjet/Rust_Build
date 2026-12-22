using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using RustBuild.MapIO;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// spawn30: "Players can spawn here" on the Outpost (compound) and Bandit Camp (bandit_town), Inspector ▸ Server settings.
// The game has respawn points for these monuments: StaticRespawnArea entities (a SleepingBag kind every player sees on the
// death screen, BasePlayer.GetRespawnOptionsForPlayer; spawn transforms inside the monument), used by the softcore game mode
// (assets/prefabs/gamemodes/softcore/staticrespawnzone{compound,bandit}.prefab) and the vanilla Outpost one
// (assets/prefabs/misc/playerspawn/staticrespawnzonecompound_vanilla.prefab). A normal server spawns none; RustBuildHelper
// (feature spawn) spawns one at each ticked monument with the monument's transform, open to everyone, and removes it on unload.
// Saved as <monspawn id index x y z rx ry rz prefab/> in the RustBuild data blob; undo.
public partial class Main
{
    readonly List<Inst> _spawnMonumentsMons = new();
    static bool SpawnMonumentsMonEligible(string path) => path != null && (path.EndsWith("/monument/medium/compound.prefab", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/monument/medium/bandit_town.prefab", StringComparison.OrdinalIgnoreCase));
    bool SpawnMonumentsMonOn(Inst ins) => ins != null && _spawnMonumentsMons.Contains(ins);

    sealed class SpawnMonumentOp : IUndoable
    {
        readonly Main m; readonly Inst ins; readonly bool on;
        public string Label => on ? "players can spawn here" : "no player spawns here";
        public SpawnMonumentOp(Main m, Inst ins, bool on) { this.m = m; this.ins = ins; this.on = on; }
        void Set(bool v) { m._spawnMonumentsMons.Remove(ins); if (v) m._spawnMonumentsMons.Add(ins); m._spawnMonumentsMonSig = null; }
        public void DoUndo() => Set(!on);
        public void DoRedo() => Set(on);
    }

    string SpawnMonumentsMonSet(Inst ins, bool on)
    {
        if (!InstAlive(ins) || !SpawnMonumentsMonEligible(InstPath(ins))) return "fail not the Outpost or Bandit Camp";
        if (SpawnMonumentsMonOn(ins) == on) return "ok";
        var op = new SpawnMonumentOp(this, ins, on); op.DoRedo(); Push(op);
        return "ok";
    }

    // ---------------------------------------------------------------- Inspector row (inside the Server settings box)
    VBoxContainer _spawnMonumentsMonBox; CheckBox _spawnMonumentsMonCb; Label _spawnMonumentsMonInfo; Inst _spawnMonumentsMonFor; string _spawnMonumentsMonSig; bool _spawnMonumentsMonSetting;

    void SpawnMonumentsMonRow(VBoxContainer box)   // Hook (ServerSet26.BuildServerSetRow)
    {
        _spawnMonumentsMonBox = new VBoxContainer { Visible = false };
        _spawnMonumentsMonCb = new CheckBox { Text = "Players can spawn here", FocusMode = Control.FocusModeEnum.None, TooltipText = "The server adds this monument to every player's respawn choices (like a sleeping bag everyone has), the game's own Outpost / Bandit Camp respawn point. Applied by the Server Plugin; removing the plugin takes it away." };
        _spawnMonumentsMonCb.Toggled += on => { if (!_spawnMonumentsMonSetting && _spawnMonumentsMonFor != null) SpawnMonumentsMonSet(_spawnMonumentsMonFor, on); };
        _spawnMonumentsMonBox.AddChild(_spawnMonumentsMonCb);
        _spawnMonumentsMonInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(InspW - 24, 0), Modulate = new Color(1, 1, 1, 0.75f) };
        _spawnMonumentsMonInfo.AddThemeFontSizeOverride("font_size", 12);
        _spawnMonumentsMonBox.AddChild(_spawnMonumentsMonInfo);
        box.AddChild(_spawnMonumentsMonBox);
    }

    void SpawnMonumentsMonTick(Inst sel)   // Hook (ServerSet26.MonumentServerSettingsTick)
    {
        if (_spawnMonumentsMonBox == null || !IsInstanceValid(_spawnMonumentsMonBox)) return;
        bool show = sel != null && SpawnMonumentsMonEligible(InstPath(sel));
        string sig = show ? $"{sel.GetHashCode()}|{SpawnMonumentsMonOn(sel)}" : "-";
        if (sig == _spawnMonumentsMonSig) return;
        _spawnMonumentsMonSig = sig;
        _spawnMonumentsMonBox.Visible = show;
        _spawnMonumentsMonFor = show ? sel : null;
        if (!show) return;
        _spawnMonumentsMonSetting = true;
        bool on = SpawnMonumentsMonOn(sel);
        _spawnMonumentsMonCb.ButtonPressed = on;
        string name = (InstPath(sel) ?? "").Contains("bandit_town") ? "the Bandit Camp" : "the Outpost";
        _spawnMonumentsMonInfo.Text = on ? $"Every player can respawn at {name} from the death screen (not while hostile, like the game's own respawn points)."
                               : $"Tick to offer {name} as a respawn point to every player on the server.";
        _spawnMonumentsMonSetting = false;
    }

    void SpawnMonumentsMonReset() { _spawnMonumentsMons.Clear(); _spawnMonumentsMonSig = null; }   // Hook (map reset)

    // ---------------------------------------------------------------- map data
    int SpawnMonumentsMonWriteXml(XElement root, Func<PrefabData, int> indexOf)   // Hook (WriteMapExtBlob)
    {
        int n = 0;
        foreach (var ins in _spawnMonumentsMons)
        {
            if (!InstAlive(ins)) continue;
            var pd = ExtSavedPd(ins); int idx = indexOf(pd);
            if (idx < 0) continue;
            root.Add(new XElement("monspawn", new XAttribute("id", pd.id), new XAttribute("index", idx),
                new XAttribute("x", F(pd.position.x)), new XAttribute("y", F(pd.position.y)), new XAttribute("z", F(pd.position.z)),
                new XAttribute("rx", F(pd.rotation?.x ?? 0)), new XAttribute("ry", F(pd.rotation?.y ?? 0)), new XAttribute("rz", F(pd.rotation?.z ?? 0)),
                new XAttribute("prefab", InstPath(ins) ?? "")));
            n++;
        }
        return n;
    }

    void SpawnMonumentsMonLoadXml(XElement root, Dictionary<int, Inst> byIndex)   // Hook (LoadMapExt)
    {
        SpawnMonumentsMonReset();
        if (root == null) return;
        foreach (var e in root.Elements("monspawn"))
        {
            uint id = uint.TryParse((string)e.Attribute("id"), out var u) ? u : 0;
            if (byIndex.TryGetValue((int)PF(e.Attribute("index"), -1), out var hit) && hit.Id == id && !_spawnMonumentsMons.Contains(hit)) _spawnMonumentsMons.Add(hit);
        }
        if (_spawnMonumentsMons.Count > 0) GD.Print($"[spawns] {_spawnMonumentsMons.Count} monument spawn point(s)");
    }

    // Server Plugin window count: monument spawn points + 1 when the map has too little beach spawn area
    int SpawnMonumentsPluginCount() { int n = _spawnMonumentsMons.Count(InstAlive); try { if (SpawnBeachesCheck()?.Low ?? false) n++; } catch { } return n; }

    string SpawnMonumentsMonVerify()
    {
        var cands = instances.Where(i => InstAlive(i) && SpawnMonumentsMonEligible(InstPath(i))).ToList();
        if (cands.Count == 0) return "no outpost / bandit camp in the map";
        var fails = new List<string>();
        var a = cands[0];
        bool loaded = SpawnMonumentsMonOn(a);   // a map saved with the tick: it came back on load
        if (loaded) SpawnMonumentsMonSet(a, false);
        int u0 = _undoTop;
        SpawnMonumentsMonSet(a, true);
        if (!SpawnMonumentsMonOn(a) || _undoTop != u0 + 1) fails.Add("set");
        var root = new XElement("RustBuildData");
        int n = SpawnMonumentsMonWriteXml(root, pd => a.MapIndex >= 0 ? a.MapIndex : 0);
        if (n != _spawnMonumentsMons.Count(InstAlive) || !root.Elements("monspawn").Any(e => (string)e.Attribute("prefab") == InstPath(a))) fails.Add("write");
        Undo();
        if (SpawnMonumentsMonOn(a)) fails.Add("undo");
        Redo();
        if (!SpawnMonumentsMonOn(a)) fails.Add("redo");
        _spawnMonumentsMonSig = null; SpawnMonumentsMonTick(a);
        if (!_spawnMonumentsMonBox?.Visible ?? true) fails.Add("ui hidden"); else if (!_spawnMonumentsMonCb.ButtonPressed) fails.Add("ui unticked");
        return (fails.Count == 0 ? "ok" : "FAIL " + string.Join(",", fails)) + $" loadedTicked={loaded} {InstPath(a)} xml={root.Element("monspawn")}";
    }
}
