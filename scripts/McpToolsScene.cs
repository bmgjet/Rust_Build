using Godot;
using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// Cut scenes for Rust Royale through the Scene Creator (SceneCreator.cs): opened, read, written, looked at.
public partial class Main
{
    JsonObject SceMcpState() => new() { ["file"] = _sceFile ?? "", ["unsaved"] = _sceDirty, ["shot"] = _sceShot, ["shots"] = new JsonArray(SceShots().Select(s => (JsonNode)$"{SceS(s, "name")} ({SceN(s, "seconds", 10):0.0} s)").ToArray()), ["second"] = MisR(_sceT), ["wrong"] = new JsonArray(_sceWrong.Select(w => (JsonNode)w).ToArray()) };
    void SceMcpShow() { if (_sceWin == null || !_sceWin.Visible) ToggleSceneCreator(); }

    void McpToolsScene()
    {
        McpRegSync("scene_open", "scenes", "Open a cut scene",
            "Opens a Rust Royale cut scene (a .json file) in the Scene Creator, or starts a new one at what the view shows (new: empty, talk, jump, flight, station). Returns the shots and what is wrong in the file.",
            McpS.Obj(("path", McpS.Str("The scene file.")), ("new", McpS.Str("Start a new one instead.", null, "empty", "talk", "jump", "flight", "station"))), "read", a =>
            {
                SceMcpShow(); if (a.Has("new")) SceNew(a.Str("new") switch { "talk" => 1, "jump" => 2, "flight" => 3, "station" => 9, _ => 0 }); else { string r = SceOpen(a.Str("path")); if (r != "ok") return McpResult.Err(r); } SceCompile(); return McpResult.Of(SceMcpState());
            });
        McpRegSync("scene_get", "scenes", "Read the open cut scene", "The JSON of the scene that is open in the Scene Creator, the shot and second that are shown, and what the game would find wrong in it.",
            McpS.Obj(), "read", a => { if (SceNone) return McpResult.Err("No scene is open: scene_open."); var o = SceMcpState(); o["scene"] = SceTidy(_sce); return McpResult.Of(o); });
        McpRegSync("scene_set", "scenes", "Change the open cut scene", "Replaces the whole scene, or the part at path ($.shots[0].camera; the path must exist) with value. One undo step. Returns what is wrong in it now. The words of the file: Help ▸ Scene Creator, and Rust Royale's cutscene.md.",
            McpS.Obj(new[] { "value" }, ("path", McpS.Str("Where, as a JSON path. Left out: everything.")), ("value", new JsonObject { ["description"] = "The new JSON." })), "read", a =>
            {
                SceMcpShow(); var v = a.O["value"]?.DeepClone(); if (v is JsonValue jv && jv.TryGetValue(out string text)) try { v = JsonNode.Parse(text, null, MisDocOpts); } catch { } string path = a.Has("path") ? a.Str("path") : "$";
                if (path is "$" or "") { if (v is not JsonObject whole || whole["shots"] is not JsonArray) return McpResult.Err("A scene is an object with \"shots\"."); int shot = _sceShot; _sce = whole; _sceSel = _sce; _sceSelKind = "scene"; _sceShot = Math.Clamp(shot, 0, Math.Max(0, SceShots().Count - 1)); }
                else { if (SceFollow(path) is not { Parent: { } par } old) return McpResult.Err($"There is nothing at {path}."); if (par is JsonArray l) l[l.IndexOf(old)] = v; else if (par is JsonObject o) o[o.First(k => ReferenceEquals(k.Value, old)).Key] = v; _sceSel = _sce; _sceSelKind = "scene"; }
                SceChanged(true); SceForm(); SceCompile(); SceUndoTake(); return McpResult.Of(SceMcpState());
            });
        McpRegSync("scene_save", "scenes", "Save the open cut scene", "Writes the scene (.json), and copies the sounds it uses beside it. Refuses to overwrite another file unless overwrite is true.", McpS.Obj(("path", McpS.Str("The file. Left out: where it was opened from.")), ("overwrite", McpS.Bool("Overwrite an existing file (default false).", false))), "read", a => { string p = a.Has("path") ? a.Str("path") : _sceFile; if (string.IsNullOrEmpty(p)) return McpResult.Err("Give a path."); if (!p.EndsWith(".json", System.StringComparison.OrdinalIgnoreCase)) p += ".json"; if (System.IO.File.Exists(p) && !(!string.IsNullOrEmpty(_sceFile) && SamePath(p, _sceFile)) && !a.Bool("overwrite", false)) return McpResult.Err(p + " exists: pass overwrite true to replace it."); SceCompile(); var o = SceMcpState(); o["saved"] = SceSaveTo(p); return McpResult.Of(o); });
        McpRegSync("scene_preview", "scenes", "Show a second of the cut scene", "Shows this shot at this second on the map, through the scene's camera or not, or plays it. Then take a screenshot. select marks a part in the window ($.shots[0].people[1]).",
            McpS.Obj(("shot", McpS.Int("Which shot, from 0.", 0)), ("second", McpS.Num("Second of the shot.", 0)), ("camera", McpS.Bool("Through the scene's camera.")), ("play", McpS.Bool("Play on from there.")), ("select", McpS.Str("JSON path of the part to select."))), "read", a =>
            {
                SceMcpShow(); if (_scePlaying) ScePlayPause(); if (a.Has("shot")) SceGoShot(a.Int("shot")); if (a.Has("select")) { if (SceFollow(a.Str("select")) is not { } n) return McpResult.Err("There is nothing at " + a.Str("select")); if (_sceItems.TryGetValue(n, out var it) && _sceRows.TryGetValue(it.GetInstanceId(), out var r)) SceSelect(n, r.kind); else return McpResult.Err("That is not a part that can be selected."); } if (a.Has("second")) SceSeek((float)a.Num("second")); if (a.Has("camera")) _sceCamBox.ButtonPressed = a.Bool("camera", false); if (a.Has("play") && a.Bool("play", false)) ScePlayPause(); return McpResult.Of(SceMcpState());
            });
    }
    bool SceNone => _sce == null;
}
