using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace RustBuild;

// "Remember password on this PC" in the map password prompt. What is kept is only the SHA-256 of map files whose password was entered
// with the tick on, one per line in the user data folder (map_passwords_remembered.txt): a remembered file opens (and
// merges) without asking. No password is stored: the map file carries its own. Saving a remembered map remembers the
// saved file too (its hash changes with every save). File ▸ Map Password… ▸ Forget remembered passwords clears the list.
public partial class Main
{
    HashSet<string> _pwRem;
    bool _pwRememberOpen;   // the open map was remembered / unlocked with the tick: its saves stay remembered
    CheckBox _pwPromptRemember;
    string _pwPromptHash;
    static string PwRemPath => UserFile("map_passwords_remembered.txt");

    HashSet<string> PwRem()
    {
        if (_pwRem != null) return _pwRem;
        _pwRem = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        try { if (File.Exists(PwRemPath)) foreach (var l in File.ReadAllLines(PwRemPath)) { var t = l.Trim(); if (t.Length == 64) _pwRem.Add(t); } }
        catch (System.Exception e) { GD.Print($"[password] remembered list unreadable: {e.Message}"); }
        return _pwRem;
    }

    void PwRemSave()
    {
        try { File.WriteAllLines(PwRemPath, PwRem().OrderBy(x => x)); }
        catch (System.Exception e) { GD.Print($"[password] could not save the remembered list: {e.Message}"); }
    }

    static string MapFileHash(string path)
    {
        try { using var f = File.OpenRead(path); return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)); }
        catch { return null; }
    }

    bool MapPasswordRemembered(string hash) => hash != null && PwRem().Contains(hash);

    void MapPasswordRemember(string hash)
    {
        if (hash == null || !PwRem().Add(hash)) return;
        PwRemSave();
        GD.Print($"[password] remembered on this PC ({PwRem().Count} map file(s))");
    }

    // Prompt hook (BuildPasswordPrompt): the tick under "Show characters".
    void PwRemBuild(VBoxContainer v)
    {
        _pwPromptRemember = new CheckBox { Text = "Remember password on this PC", TooltipText = "This map file then opens without asking. Only a fingerprint of the file is kept (no password); saving the map keeps it remembered. File > Map Password > Forget remembered passwords clears the list." };
        v.AddChild(_pwPromptRemember);
    }

    // Gate hook: hash of the file being opened / merged (null = no remembering, e.g. other passwords).
    async Task<string> PwRemHashAsync(string path) => await Task.Run(() => MapFileHash(path));

    // Save hook (after WorldFile.Save): a remembered map stays remembered after it is saved.
    void PwRemSaved(string outPath, string savedPassword)
    {
        if (!_pwRememberOpen || string.IsNullOrEmpty(savedPassword)) return;
        MapPasswordRemember(MapFileHash(outPath));
    }

    // Map Password window hook: forget every remembered map.
    void PwRemWindowRow(VBoxContainer v)
    {
        var b = new Button { Text = "Forget remembered passwords", FocusMode = Control.FocusModeEnum.None, TooltipText = "Every map file opened with \"Remember password on this PC\" asks for its password again." };
        b.Pressed += () =>
        {
            int n = PwRem().Count; PwRem().Clear(); PwRemSave(); _pwRememberOpen = false;
            if (_pwMsg != null) _pwMsg.Text = n == 0 ? "No map passwords were remembered." : $"Forgot {n} remembered map file(s).";
            GD.Print($"[password] forgot {n} remembered map file(s)");
        };
        v.AddChild(b);
    }
}
