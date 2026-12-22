using Godot;
using System.Linq;
using System.Xml.Linq;
using RustBuild.MapIO;
using Color = Godot.Color;

namespace RustBuild;

// loot49: respawn timer on loot boxes / crates / loot containers / vending machines. Entity Data window ▸ Respawn: minutes
// min–max (0 = the game's own time, or the loot profile's respawn rate). Saved per entity in the RustBuild data
// (<entity …><respawn min max/></entity>); the server plugin respawns the entity at its spot that long after it is gone
// (destroyed, or a loot box emptied). On maps with the protected data block it is also written as the entity's respawn delay.
public partial class Main
{
    VBoxContainer _lootRespawnRespBox; SpinBox _lootRespawnRespMin, _lootItemDetailsRespMax; Label _lootRespawnRespInfo; bool _lootRespawnRespFill;

    bool LootRespawnRespOk(Inst ins) => ins != null && IsExtInst(ins) && EntKind(InstPath(ins)) is 1 or 2;

    void LootRespawnRespRow(VBoxContainer vb)
    {
        _lootRespawnRespBox = new VBoxContainer { Visible = false }; _lootRespawnRespBox.AddThemeConstantOverride("separation", 4);
        _lootRespawnRespBox.AddChild(new HSeparator());
        var h = new Label { Text = "Respawn" }; h.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.45f));
        _lootRespawnRespBox.AddChild(h);
        var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6);
        r.AddChild(new Label { Text = "Minutes" });
        _lootRespawnRespMin = new SpinBox { MinValue = 0, MaxValue = 100000, Step = 1, CustomMinimumSize = new Vector2(84, 0), TooltipText = "Shortest time after it is gone before it comes back (0 = the game's time)" };
        _lootItemDetailsRespMax = new SpinBox { MinValue = 0, MaxValue = 100000, Step = 1, CustomMinimumSize = new Vector2(84, 0), TooltipText = "Longest time (a random time between the two is used)" };
        r.AddChild(_lootRespawnRespMin); r.AddChild(new Label { Text = "to" }); r.AddChild(_lootItemDetailsRespMax);
        var def = new Button { Text = "Default", TooltipText = "The game's own respawn time (or the loot profile's)" };
        def.Pressed += () => LootRespawnRespSet(0, 0);
        r.AddChild(def);
        _lootRespawnRespBox.AddChild(r);
        _lootRespawnRespMin.ValueChanged += v => { if (!_lootRespawnRespFill) LootRespawnRespSet((int)v, System.Math.Max((int)v, (int)_lootItemDetailsRespMax.Value)); };
        _lootItemDetailsRespMax.ValueChanged += v => { if (!_lootRespawnRespFill) LootRespawnRespSet(System.Math.Min((int)_lootRespawnRespMin.Value, (int)v), (int)v); };
        _lootRespawnRespInfo = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(330, 0) };
        _lootRespawnRespInfo.AddThemeColorOverride("font_color", new Color(0.75f, 0.8f, 0.88f));
        _lootRespawnRespBox.AddChild(_lootRespawnRespInfo);
        vb.AddChild(_lootRespawnRespBox);
    }

    void LootRespawnRespSync(Inst ins, ExtRec rec)
    {
        if (_lootRespawnRespBox == null) return;
        bool ok = LootRespawnRespOk(ins);
        _lootRespawnRespBox.Visible = ok;
        if (!ok) return;
        bool vend = EntKind(InstPath(ins)) == 2;
        _lootRespawnRespFill = true;
        _lootRespawnRespMin.Value = rec?.RespMin ?? 0; _lootItemDetailsRespMax.Value = rec?.RespMax ?? 0;
        _lootRespawnRespFill = false;
        int a = rec?.RespMin ?? 0, b = rec?.RespMax ?? 0;
        _lootRespawnRespInfo.Text = a <= 0 && b <= 0
            ? $"Default: the {(vend ? "vending machine" : "box")} comes back after the game's own time{(vend ? "" : " (or the loot profile's respawn rate)")}."
            : $"The server plugin puts the {(vend ? "vending machine" : "box")} back {(a == b ? $"{a} minute{(a == 1 ? "" : "s")}" : $"{a}–{b} minutes")} after it is {(vend ? "destroyed" : "destroyed or emptied")}.";
    }

    void LootRespawnRespSet(int min, int max)
    {
        var ins = _extWinFor;
        if (!LootRespawnRespOk(ins)) return;
        min = System.Math.Max(0, min); max = System.Math.Max(min, max);
        _ext.TryGetValue(ins, out var cur);
        if ((cur?.RespMin ?? 0) == min && (cur?.RespMax ?? 0) == max) { ExtWinRefresh(); return; }
        ExtEdit(ins, "respawn time", r => { r.RespMin = min; r.RespMax = max; });
    }

    static XElement LootRespawnRespXml(ExtRec r) => r.RespMin > 0 || r.RespMax > 0 ? new XElement("respawn", new XAttribute("min", r.RespMin), new XAttribute("max", System.Math.Max(r.RespMin, r.RespMax))) : null;
    static void LootRespawnRespRead(XElement e, ExtRec rec)
    {
        var r = e.Element("respawn"); if (r == null) return;
        rec.RespMin = System.Math.Max(0, (int)PF(r.Attribute("min"))); rec.RespMax = System.Math.Max(rec.RespMin, (int)PF(r.Attribute("max")));
    }

    // Ext32 hook: the respawn delay (seconds, 0 = default) of the entity a saved prefab record stands for
    int LootRespawnExtResp(PrefabData pd, bool max)
    {
        if (pd?.position == null) return 0;
        foreach (var kv in _ext)
        {
            if (kv.Value.RespMin <= 0 && kv.Value.RespMax <= 0 || !InstAlive(kv.Key)) continue;
            var sp = ExtSavedPd(kv.Key);
            if (sp.id != pd.id || Mathf.Abs(sp.position.x - pd.position.x) > 1e-2f || Mathf.Abs(sp.position.y - pd.position.y) > 1e-2f || Mathf.Abs(sp.position.z - pd.position.z) > 1e-2f) continue;
            return (max ? System.Math.Max(kv.Value.RespMin, kv.Value.RespMax) : kv.Value.RespMin) * 60;
        }
        return 0;
    }
}
