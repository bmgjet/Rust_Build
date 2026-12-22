using Godot;
using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace RustBuild;

// skin37: publish a spray / wallpaper to the Steam Workshop like the game's own creator tools: through the RUNNING Steam
// client's session (Facepunch.Steamworks, SteamClient.Init(252490 = Rust)); no Steam login is asked for or stored. Windows x64
// only: the managed library and steam_api64.dll are embedded in Windows builds and extracted + loaded by reflection the first
// time you publish, so nothing touches Steam at start-up and other platforms (Windows ARM64, Linux, Android) build and run
// without them — they show why publishing is off. Workshop item = folder with manifest.txt (Version 3, ItemType "Spray Can
// Decal" / "Wallpaper Wall|Flooring|Ceiling", AuthorId, Title, Description, Tags, Groups[0].Textures._MainTex = _MainTex0.png),
// _MainTex0.png, icon.png and icon_background.png (512², the preview); tag = the ItemType. New items are created first
// (Editor.NewCommunityFile) to get the ID, then the content is submitted with the chosen visibility.
public partial class Main
{
    const uint SkRustAppId = 252490;
    static Assembly _skSteam;
    static IntPtr _skSteamNative;

    // "" = supported here, else the reason it is off
    static string SkSteamWhyNot()
    {
        if (!OperatingSystem.IsWindows()) return OperatingSystem.IsAndroid() ? "Publishing to the Steam Workshop needs Rust Build on a Windows PC with Steam (not on Android)."
                : "Publishing to the Steam Workshop is only available in the Windows (x64) version of Rust Build. You can still make the picture here, save it as a PNG and enter the Workshop ID once it is published.";
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return "Publishing to the Steam Workshop needs the Windows x64 version of Rust Build (Steam's library has no Windows ARM64 build).";
        if (typeof(Main).Assembly.GetManifestResourceInfo("RustBuild.steam.steam_api64.dll") == null) return "This build of Rust Build has no Steam Workshop support.";
        return "";
    }

    static bool SkSteamLoad(out string err)
    {
        err = SkSteamWhyNot();
        if (err != "") return false;
        if (_skSteam != null) return true;
        try
        {
            string dir = UserFile("steam");
            System.IO.Directory.CreateDirectory(dir);
            string Extract(string name)
            {
                using var s = typeof(Main).Assembly.GetManifestResourceStream("RustBuild.steam." + name);
                using var ms = new System.IO.MemoryStream(); s.CopyTo(ms);
                var bytes = ms.ToArray(); string f = System.IO.Path.Combine(dir, name);
                if (!System.IO.File.Exists(f) || new System.IO.FileInfo(f).Length != bytes.Length) System.IO.File.WriteAllBytes(f, bytes);
                return f;
            }
            string native = Extract("steam_api64.dll"), managed = Extract("Facepunch.Steamworks.Win64.dll");
            _skSteamNative = System.Runtime.InteropServices.NativeLibrary.Load(native);
            var asm = Assembly.LoadFrom(managed);
            System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(asm, (name, a, p) => name.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase) ? _skSteamNative : IntPtr.Zero);
            if (asm.GetType("Steamworks.SteamClient") == null || asm.GetType("Steamworks.Ugc.Editor") == null) { err = "the Steam library is incomplete"; return false; }
            _skSteam = asm;
            return true;
        }
        catch (Exception ex) { err = "could not load Steam's library: " + ex.Message; return false; }
    }

    static Type SkT(string n) => _skSteam.GetType(n, true);
    static object SkCall(object target, string name, params object[] args)
    {
        var t = target as Type ?? target.GetType();
        var m = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .First(x => x.Name == name && x.GetParameters().Length == args.Length && x.GetParameters().Zip(args).All(p => p.Second == null || p.First.ParameterType.IsInstanceOfType(p.Second)));
        return m.Invoke(target is Type ? null : target, args);
    }
    static object SkFileId(ulong id)
    {
        var t = SkT("Steamworks.Data.PublishedFileId");
        object v = Activator.CreateInstance(t);
        t.GetField("Value").SetValue(v, id);
        return v;
    }
    static async Task<(bool ok, ulong id, string msg, bool agree)> SkSubmit(object editor)
    {
        var task = (Task)SkCall(editor, "SubmitAsync", null, null);
        await task;
        var r = task.GetType().GetProperty("Result").GetValue(task);
        var rt = r.GetType();
        bool ok = (bool)rt.GetProperty("Success").GetValue(r);
        var fid = rt.GetField("FileId").GetValue(r);
        ulong id = (ulong)fid.GetType().GetField("Value").GetValue(fid);
        string res = rt.GetField("Result").GetValue(r)?.ToString() ?? "";
        bool agree = (bool)rt.GetField("NeedsWorkshopAgreement").GetValue(r);
        return (ok, id, res, agree);
    }

    // Writes the workshop folder for an image (also used without Steam: Save Workshop Folder…).
    static string SkWriteWorkshopFolder(string dir, int type, byte[] png, string title, string desc, ulong author, int perm)
    {
        System.IO.Directory.CreateDirectory(dir);
        foreach (var f in System.IO.Directory.GetFiles(dir)) System.IO.File.Delete(f);
        var im = new Image(); im.LoadPngFromBuffer(png);
        int size = type == SkSpray ? 1024 : Math.Clamp(Math.Max(im.GetWidth(), im.GetHeight()), 512, 2048);
        var main = (Image)im.Duplicate(); main.Resize(size, size, Image.Interpolation.Cubic);
        main.SavePng(System.IO.Path.Combine(dir, "_MainTex0.png"));
        var icon = (Image)im.Duplicate(); icon.Resize(512, 512, Image.Interpolation.Cubic);
        icon.SavePng(System.IO.Path.Combine(dir, "icon.png"));
        icon.SavePng(System.IO.Path.Combine(dir, "icon_background.png"));
        string J(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
        string manifest = "{\r\n  \"Version\": 3,\r\n  \"ItemType\": \"" + SkWsTypes[type] + "\",\r\n  \"AuthorId\": " + author + ",\r\n  \"PublishDate\": \""
            + DateTime.UtcNow.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'") + "\",\r\n  \"Title\": \"" + J(title) + "\",\r\n  \"Description\": \"" + J(desc)
            + "\",\r\n  \"Tags\": \"" + SkWsTypes[type] + "\",\r\n  \"Perm\": \"" + perm + "\",\r\n  \"Groups\": [\r\n    {\r\n      \"Textures\": {\r\n        \"_MainTex\": \"_MainTex0.png\"\r\n      },\r\n"
            + "      \"Floats\": {\r\n        \"_Cutoff\": 1.0,\r\n        \"_Glossiness\": 2.0,\r\n        \"_OcclusionStrength\": 1.0\r\n      },\r\n      \"Colors\": {\r\n        \"_Color\": {\r\n          \"r\": 1.0,\r\n          \"g\": 1.0,\r\n          \"b\": 1.0\r\n        }\r\n      }\r\n    }\r\n  ]\r\n}";
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "manifest.txt"), manifest);
        return dir;
    }

    // perm: 0 private, 1 public, 2 friends only (the reference tool's order). existing = 0 → a new item.
    static async Task<(bool ok, ulong id, string msg)> SkSteamPublish(int type, byte[] png, string title, string desc, int perm, ulong existing, string workDir)
    {
        if (!SkSteamLoad(out var err)) return (false, 0, err);
        if (SkWsTypes[type] == null) return (false, 0, "Item icons can't be published to the Workshop (the game builds item skins from 3D models).");
        var client = SkT("Steamworks.SteamClient");
        try { SkCall(client, "Init", SkRustAppId, true); }
        catch (Exception ex) { return (false, 0, "Steam is not running or you are not signed in (" + (ex.InnerException ?? ex).Message + ")."); }
        try
        {
            if (!(bool)client.GetProperty("IsLoggedOn").GetValue(null)) return (false, 0, "Steam is running but not signed in.");
            var sid = client.GetProperty("SteamId").GetValue(null);
            ulong author = (ulong)sid.GetType().GetField("Value").GetValue(sid);
            var et = SkT("Steamworks.Ugc.Editor");
            ulong id = existing;
            if (id == 0)
            {
                var ed = et.GetProperty("NewCommunityFile").GetValue(null);
                ed = SkCall(ed, "WithTitle", title); ed = SkCall(ed, "WithDescription", desc ?? ""); ed = SkCall(ed, "WithTag", SkWsTypes[type]);
                var (ok, nid, res, agree) = await SkSubmit(ed);
                if (!ok || nid == 0) return (false, 0, "Steam did not create the item: " + res + (agree ? " (accept the Steam Workshop terms on the Workshop page first)" : ""));
                id = nid;
            }
            string dir = SkWriteWorkshopFolder(System.IO.Path.Combine(workDir, id.ToString()), type, png, title, desc, author, perm);
            var up = Activator.CreateInstance(et, SkFileId(id));
            up = SkCall(up, "WithTitle", title); up = SkCall(up, "WithDescription", desc ?? "");
            up = SkCall(up, "WithPreviewFile", System.IO.Path.Combine(dir, "icon_background.png"));
            up = SkCall(up, perm == 1 ? "WithPublicVisibility" : perm == 2 ? "WithFriendsOnlyVisibility" : "WithPrivateVisibility");
            up = SkCall(up, "WithTag", SkWsTypes[type]);
            up = SkCall(up, "WithContent", dir + System.IO.Path.DirectorySeparatorChar);
            var (ok2, _, res2, agree2) = await SkSubmit(up);
            if (!ok2) return (false, id, $"Item {id} was created but the upload failed: {res2}" + (agree2 ? " (accept the Steam Workshop terms on the Workshop page)" : ""));
            return (true, id, $"Published to the Steam Workshop as item {id}" + (agree2 ? " — accept the Steam Workshop terms on its page so others can see it." : "."));
        }
        catch (Exception ex) { return (false, existing, "Publishing failed: " + (ex.InnerException ?? ex).Message); }
        finally { try { SkCall(client, "Shutdown"); } catch { } }
    }

}
