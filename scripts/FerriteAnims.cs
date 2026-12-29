using Ferrite.Content;
using Ferrite.Content.Format;
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NQ = System.Numerics.Quaternion;
using NV = System.Numerics.Vector3;
using NV4 = System.Numerics.Vector4;

namespace RustBuild;

// Player animations on a Ferrite client. Its cooked clips are not humanoid muscle curves: they hold every bone's local
// position / rotation, sampled per frame on Rust's own player skeleton (pelvis/spine1/…). So no retargeting is needed:
// the avatar is that skeleton (from the idle clip) and a clip's bone tracks go through HumanPose's transform channel (Xf).
public partial class Main
{
    const string FaRoot = "Assets/Content/Player/Animations/PlayerUpdateAnims/";
    static readonly Dictionary<string, string> FaFiles = new()
    {
        ["3p_freefall"] = FaRoot + "unarmed/3p_skydiving.fbx",
        ["3p_hatchet_attack"] = FaRoot + "v4 Hold Types/hatchet/3p_hatchet_anims.fbx",
        ["3p_pickaxe_attack"] = FaRoot + "v4 Hold Types/pickaxe/3p_pickaxe_anims.fbx",
        ["3p_torch_attack"] = FaRoot + "v4 Hold Types/torch/3p_torch_anims.fbx",
        ["3p_flashlight_attack"] = FaRoot + "v4 Hold Types/flashlight/3p_flashlight_anims.fbx",
        ["3p_revolver_attack"] = FaRoot + "v4 Hold Types/revolver/3p_revolver_anims.fbx",
        ["3p_hit_reaction_chest"] = FaRoot + "unarmed/3p_hit_reactions.fbx",
        ["3p_hit_reaction_head"] = FaRoot + "unarmed/3p_hit_reactions.fbx",
        ["scientist_death_chest_front_01"] = "Assets/Rust.Ai/Agents/NPCPlayer/HumanNPC/Scientist/Gen2/scientist_deaths.fbx",
        ["scientist_death_head_left_01"] = "Assets/Rust.Ai/Agents/NPCPlayer/HumanNPC/Scientist/Gen2/scientist_deaths.fbx",
    };
    // the Unity death clips are cooked on another skeleton here: the scientists' deaths are on the player's
    static readonly Dictionary<string, string> FaAlias = new() { ["devanim_death_stand_front1"] = "scientist_death_chest_front_01", ["devanim_death_stand_back1"] = "scientist_death_head_left_01" };

    sealed class FaClip { public string Name; public float Length; public bool Loop; public List<(string path, int attr, float[] v)> Tracks = new(); }

    /// <summary>Clips by name from the packs.</summary>
    unsafe Dictionary<string, FaClip> FaRead(IEnumerable<string> names, bool everywhere = false)   // everywhere: in any of the player's files, not only those known here
    {
        var res = new Dictionary<string, FaClip>(StringComparer.Ordinal);
        var guids = new HashSet<AssetGuid>(); var want = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n0 in names)
        {
            string n = FaAlias.TryGetValue(n0, out var al) ? al : n0;
            want.Add(n);
            if (_ferrite.TryFindPath(FaFiles.TryGetValue(n, out var f) ? f : FaRoot + "unarmed/" + n + ".fbx", out var p, out int e)) guids.Add(p.Entries[e].Id.Guid);
        }
        foreach (var p in _ferrite.Packs)
        {
            var entries = p.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].Kind != CookedKind.Clip || entries[i].IsTombstone || !guids.Contains(entries[i].Id.Guid) && !(everywhere && (_ferrite.PathOf(p, i) ?? "").Contains("/Player/", StringComparison.OrdinalIgnoreCase))) continue;
                var blob = _ferrite.ReadBlob(p, i);
                if (blob == null) continue;
                using var pin = _ferrite.Pin(blob);
                if (!CookedClip.TryOpen(pin.Pointer, pin.Length, out var cc)) continue;
                string name = Encoding.UTF8.GetString(cc.Name);
                if (!want.Contains(name) || res.ContainsKey(name)) continue;
                var c = new FaClip { Name = name, Length = Math.Max(1e-3f, cc.Length), Loop = cc.LoopTime };
                var curves = cc.Curves; var values = cc.Values;
                for (int k = 0; k < curves.Length; k++)
                {
                    ref readonly var cr = ref curves[k];
                    int attr = cr.Target switch { ClipCurveTarget.Position => 1, ClipCurveTarget.Rotation => 2, _ => 0 };   // the skeleton never scales
                    if (attr == 0 || cr.Form != ClipCurveForm.Samples || cr.Samples < 1 || cr.PathLength == 0 || cr.Channels != (attr == 2 ? 4 : 3)) continue;
                    c.Tracks.Add((Encoding.UTF8.GetString(cc.String(cr.PathOffset, cr.PathLength)), attr, values.Slice(cr.ValueIndex, cr.Samples * cr.Channels).ToArray()));
                }
                if (c.Tracks.Count > 0) res[name] = c;
            }
        }
        foreach (var (n, al) in FaAlias) if (res.TryGetValue(al, out var c)) res[n] = c;
        return res;
    }

    // HumanAnimReady on Ferrite
    bool FaReady()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var names = HumClipNames().ToList();
            var clips = FaRead(names);
            if (!clips.TryGetValue("3p_idle_unarmed", out var idle)) { _humWhy = "no idle clip in the Ferrite packs"; GD.PrintErr("[anim] " + _humWhy); return false; }
            var av = HumanAvatar.FromBones(idle.Tracks.Select(t => (t.path, t.attr, t.v)), Crc32);
            foreach (var (n, c) in clips) _humClips[n] = HumanClip.FromBones(n, c.Length, c.Loop, c.Tracks, av, Crc32);
            _humAv = av;
            _humWhy = $"ferrite skeleton bones={av.N} clips={_humClips.Count}/{names.Count} in {sw.ElapsedMilliseconds} ms";
            GD.Print("[anim] " + _humWhy);
            return true;
        }
        catch (Exception ex) { _humWhy = "EX " + ex.Message; GD.PrintErr("[anim] " + ex); return false; }
    }

    // attack / hit / death clips of PvP and the scientists (CoopPvp.cs)
    void FaPvpClips(HashSet<string> names)
    {
        if (!HumanAnimReady()) return;
        foreach (var (n, c) in FaRead(names)) if (names.Contains(n)) _pvpClips[n] = HumanClip.FromBones(n, c.Length, false, c.Tracks, _humAv, Crc32);
    }

    // the weapon / hit sounds by their file names
    void FaSoundClips(HashSet<string> want)
    {
        foreach (var p in _ferrite.Packs)
        {
            var entries = p.Entries;
            for (int i = 0; i < entries.Length && _pvpSounds.Count < want.Count; i++)
            {
                if (entries[i].Kind != CookedKind.AudioClip || entries[i].IsTombstone) continue;
                string n = System.IO.Path.GetFileNameWithoutExtension(_ferrite.PathOf(p, i) ?? "");
                if (want.Contains(n) && !_pvpSounds.ContainsKey(n) && FxClipF(entries[i].Id.Guid) is { } st) _pvpSounds[n] = System.Threading.Tasks.Task.FromResult(FxOnceF(st));
            }
        }
    }

    // A suit prefab as an animated avatar (BuildAnimAvatar on Ferrite); null when it can't be read.
    AnimAvatar FaSuitAvatar(string suitPath)
    {
        if (!FerriteReady || !suitPath.StartsWith("assets/prefabs/clothes/", StringComparison.OrdinalIgnoreCase) || !HumanAnimReady()) return null;
        if (OfPartOf(suitPath) is not { } part || part.Meshes.Count == 0) return null;
        var a = OfAssemble(new List<OfUse> { new OfUse { Part = part } }, null, null, suitPath);
        return a.Skins > 0 ? a : null;
    }
}
