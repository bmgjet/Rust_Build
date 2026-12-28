// RustBuildHelper — Oxide (uMod) plugin for Rust servers running a map made with RustBuild.
//
// RustBuild stores extra entity data inside the map file (a "RustBuild data" blob, the same way compatible map editors store their
// entity data): images and animated GIFs painted on signs / picture frames / neon signs, workshop skin IDs, and the scale of
// scaled entities. The game itself ignores that data; this plugin reads it from the loaded map when the server starts and
// applies it to the matching entities.
//
// Install: copy this file to oxide/plugins. Config: oxide/config/RustBuildHelper.json. Commands (server console / RCON, or chat
// for players with the rustbuildhelper.admin permission): rustbuild.reapply, rustbuild.status (chat: /rustbuild reapply|status).
//
// Player boats: boats built in RustBuild's Boat Building Planner are stored in the same data (<boat><part …/></boat>). On the
// server's first start with a save (marker per save WipeId + map in oxide/data/RustBuildHelper_boats.json) the plugin builds each
// one the way the game finishes a boat at a Boat Building Station: the blocks and parts are created like the planner creates them
// (Planner.SpawnConstruction: block definition, grade, health, one building for the whole boat, owner), then a PlayerBoat is
// spawned at the blocks' centre on the sea, facing the steering wheel (BoatBuildingStation.CreateBoat), and PlayerBoat.Init
// parents the blocks + parts to it and turns on its buoyancy, mass, health and drag. The boats are then normal player boats
// saved with the server; later restarts of the same save do not spawn them again.
//
// Data format (schema 1): map blob named base64(AES-CBC(UTF-16 "rustbuilddata")), key/IV = PBKDF2-SHA1(prefab count,
// "Ivan Medvedev", 1000) — the standard entity-blob naming — payload = gzip(UTF-8 XML):
//   <RustBuildData version="1"><entity id="prefabID" index="i" x y z hash prefab="path">
//     <skin>workshopId</skin> <scale x y z/>
//     <sign kind="signage|photoframe|neon|pumpkin" width height slots><texture slot="0"><frame delay="cs">base64 PNG</frame>…
//   <boat id name x z yaw><part prefab id grade kind="block|deploy" x y z qx qy qz qw/>…</boat>   (world position + rotation)
// Images are already sized to the sign's texture by the editor, so the plugin needs no image library (works on Linux).
//
// Map size override: the game clamps the world size to 1000–6000 m in World.InitSize(uint) — called by WorldSetup with the
// size stored in the loaded map file (World.Serialization.world.size) — and TerrainGenerator.CreateTerrain builds the
// terrain World.Size wide, so a 7000 m map would be squeezed into 6000 m (prefabs past the edge). A Harmony prefix on
// World.InitSize lets a map file's own size (or a forced size) through, and sets ConVar.Server.worldsize like the
// original. Generated (procedural) worlds keep the game's limits. The prefix must be in place before the map loads, so the
// plugin warns when it was loaded later (reload during a running server: restart the server).
//
// CH47 route (<ch47 respawn patrol leave crates height after stopEvent><node x y z/>…<drop x y z/>…</ch47>, Unity world space):
// a CH47 (the game's ch47scientists prefab) is spawned every `respawn` minutes like the game's CH47 event (random offshore
// point), its AI brain is switched off and the plugin steers it with the controller's own SetMoveTarget (the game's flight
// model, altitude hold and obstacle climbing stay on): fly to the route, follow the loop (last node → node 0) for `patrol`
// minutes, fly to `crates` drop points (picked at random when there are more; all of them in random order, then again,
// when there are fewer) and drop the game's locked crate at each (CH47HelicopterAIController.DropCrate: hackable crate
// with its parachute, 5 m under the CH47 hovering 30 m above the point), then circle the last drop point (or keep flying
// the route) for `leave` minutes and fly off the map like the game's egress (DelayedKill past the edge). A route with
// fewer than 3 nodes or a loop shorter than 800 m is "too short": the CH47 patrols random monuments instead (the game's
// CH47PathFinder pick). `stopEvent` (or the config) cancels the game's own CH47 event (Oxide hook OnEventTrigger).
//
// Crate events (<crateEvent index id x y z rx ry rz enabled respawn npcs hack height><node x y z/>...<land x y z/></crateEvent>,
// Unity world space, one per hackable locked crate placed in RustBuild): like the oil rig. The crate entity is found at its
// map position (or spawned there when missing). When a player starts hacking it (Oxide hook OnCrateHack) a CH47
// (ch47scientists) is spawned at node 0 with the landing point as its landing target (CH47HelicopterAIController
// .SetLandingTarget before Spawn, so it carries the game's dismountable heavy scientists: floor((seats - 2) * dropoffScale)
// + 1 of them, dropoffScale set from `npcs` on a CH47LandingZone the plugin puts on the landing point). Its AI brain is off
// while the plugin steers it along the path (the controller's own SetMoveTarget, as for the CH47 route); near the end the
// brain is switched back on and the game's LandState lands it on the zone (min hover height 0 there, so it can come down on
// land), dismounts the scientists one by one and the EgressState flies it off the map. The scientists are put on the navmesh,
// their home is the crate, and every 2 s they are sent after players near the crate (guard radius) or back to the crate.
// `hack` > 0 makes the hack take that many minutes (hackSeconds advanced / held back; otherwise the server's
// HackableLockedCrate.requiredHackSeconds). When the crate is looted (emptied) or destroyed, a new locked crate is spawned at
// the same spot `respawn` minutes later and the scientists despawn after the configured time. Console: rustbuild.crate
// [list | now <n> | reset [n] | reload]. Everything the plugin spawned for it (CH47s, landing zones, scientists) goes on unload.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using HarmonyLib;
using Oxide.Core;
using ProtoBuf;
using UnityEngine;
#if FERRITE
// Ferrite (Rust's new engine): the engine types are in Ferrite; UnityEngine keeps only Rust's own extension classes. Ferrite's
// plugin compiler defines FERRITE, so this one file builds on Unity and Ferrite servers.
using Ferrite;
using URandom = Ferrite.Random;
using UObject = Ferrite.Object;
#else
using URandom = UnityEngine.Random;
using UObject = UnityEngine.Object;
#endif

namespace Oxide.Plugins
{
    [Info("RustBuildHelper", "RustBuild", "1.30.0")]
    [Description("Applies RustBuild map data (sign images and GIFs, skin IDs, entity scale, player boats, CH47 route, key / code locks, crate events, building skins and wallpapers, dig loot areas, boombox stations, NPC patrols, safe zones off, quarry settings, puzzle resets, safe player spawns and Outpost / Bandit Camp respawn points, map extension features when no server extension is installed, underwater lab spawners, player spawn loadout, spawn populations and full-grown trees, map spray decals) to the map on server start")]
    public class RustBuildHelper : RustPlugin
    {
        #region Config
        private Configuration config;

        private class Configuration
        {
            [JsonProperty("Apply sign images")] public bool Signs = true;
            [JsonProperty("Animate GIFs (cycle the frames on the server)")] public bool Animate = true;
            [JsonProperty("Lock painted signs (only admins can repaint them)")] public bool LockSigns = true;
            [JsonProperty("Give neon signs power so the image shows")] public bool PowerNeon = true;
            [JsonProperty("Apply skin IDs")] public bool Skins = true;
            [JsonProperty("Apply entity scale")] public bool Scale = true;
            [JsonProperty("Match distance (m) between the map position and the entity")] public float MatchDistance = 0.5f;
            [JsonProperty("Seconds to wait after the server started")] public float StartDelay = 5f;
            [JsonProperty("Log every entity")] public bool Verbose = false;
            [JsonProperty("Map size override: allow map files outside 1000-6000 m")] public bool AllowAnySize = true;
            [JsonProperty("Map size override: force this size (m, 0 = the size stored in the map file)")] public int ForceSize = 0;
            [JsonProperty("Boats: launch the map's player boats on the first start of a save")] public bool Boats = true;   //#only boats
            [JsonProperty("Boats: owner SteamID (0 = no owner)")] public ulong BoatOwner = 0;   //#only boats
            [JsonProperty("CH47 route: fly the map's CH47 route")] public bool Ch47 = true;   //#only ch47
            [JsonProperty("CH47 route: minutes after the server started before the first flight (-1 = the map's respawn time)")] public float Ch47First = -1f;   //#only ch47
            [JsonProperty("CH47 route: replace the game's CH47 event (-1 = as set in the map, 0 = no, 1 = yes)")] public int Ch47StopEvent = -1;   //#only ch47
            [JsonProperty("Building skins: apply the map's building skins and wallpapers")] public bool Bskins = true;   //#only bskins
            [JsonProperty("Building skins: keep wallpaper on sides that are outside")] public bool BskinKeepOutside = true;   //#only bskins
            [JsonProperty("Underwater labs: switch off the crate / NPC spawners of labs marked so in the map")] public bool UwLabSpawners = true;   //#only uwlab
            [JsonProperty("Safe zones: switch off the safe zones of monuments marked so in the map (turrets removed)")] public bool SafeZonesOff = true;   //#only safezone
            [JsonProperty("Quarries: apply the map's quarry / pump jack fuel and output settings")] public bool Quarries = true;   //#only quarry
            [JsonProperty("Puzzle resets: apply the map's monument puzzle reset settings")] public bool Puzzles = true;   //#only puzzle
            [JsonProperty("Spawns: give new players a safe spot when the game finds no beach spawn point")] public bool SpawnSafety = true;   //#only spawn
            [JsonProperty("Spawns: Outpost / Bandit Camp respawn points from the map")] public bool MonSpawns = true;   //#only spawn
            [JsonProperty("Spawns: monument respawn points can be used while hostile")] public bool MonSpawnHostile = false;   //#only spawn
            [JsonProperty("Spawns: when the game finds no beach spot, new players start at those monument respawn points")] public bool MonSpawnNew = true;   //#only spawn
            [JsonProperty("Crate events: run the map's crate events (CH47 + heavy scientists when a crate is hacked)")] public bool CrateEvents = true;   //#only crate
            [JsonProperty("Crate events: spawn a missing crate at server start")] public bool CevSpawnMissing = true;   //#only crate
            [JsonProperty("Crate events: leave them to the server extension when it runs the map's CH47 landing zones (its 2.0.8 or newer)")] public bool CevLeaveToExt = true;   //#only crate
            [JsonProperty("Crate events: mute the game's own CH47 caller within 20.5 m of an event crate (one CH47 comes, not two)")] public bool CevMuteRust = true;   //#only crate
            [JsonProperty("Crate events: match distance (m) between the map position and the crate")] public float CevMatch = 2f;   //#only crate
            [JsonProperty("Crate events: heavy scientist health (0 = the game's)")] public float CevNpcHealth = 0f;   //#only crate
            [JsonProperty("Crate events: scientists guard this radius around the crate (m)")] public float CevGuard = 50f;   //#only crate
            [JsonProperty("Crate events: scientists despawn this many minutes after the crate was looted or destroyed")] public float CevNpcAfter = 5f;   //#only crate
            [JsonProperty("Crate events: scientists despawn after (min, 0 = only with the crate)")] public float CevNpcLife = 30f;   //#only crate
            [JsonProperty("Crate events: minutes the CH47 may try to land before it gives up")] public float CevLandTimeout = 4f;   //#only crate
            [JsonProperty("Cargo ship (advanced cargo settings)")] public CargoConfig Cargo = new CargoConfig();   //#only cargo
            [JsonProperty("Map extension features (NPC spawners, animals, vehicles, loot, vending, keycards, IO, cargo path) when no server extension is installed")] public ExtConfig Ext = new ExtConfig();   // animals23   //#only ext
            // plug36: every feature can be switched off here; the teleport door / dig / boombox settings moved in from oxide/data
            [JsonProperty("Key and code locks: fit the map's locks to their doors and boxes")] public bool Locks = true;   //#only locks
            [JsonProperty("Tropical map: turn on the game's tropical look on tropical maps")] public bool Tropical = true;   //#only tropical
            [JsonProperty("Map sprays: keep the map's spray decals (size, no rain / decay)")] public bool Sprays = true;   //#only sprays
            [JsonProperty("Teleport doors")] public TpConfig TeleportDoors = new TpConfig();   //#only tpdoor
            [JsonProperty("Dig loot areas")] public DigConfig DigAreas = new DigConfig();   //#only dig
            [JsonProperty("Boombox stations")] public BbConfig Boombox = new BbConfig();   //#only boombox
            [JsonProperty("Player spawn loadout")] public LoadoutConfig Loadout = new LoadoutConfig();   //#only loadout
            [JsonProperty("Spawn populations and full-grown trees")] public SpawnPopConfig SpawnPop = new SpawnPopConfig();   //#only spawnpop
            [JsonProperty("Item details and respawn timers")] public ItemsConfig Items = new ItemsConfig();   //#only items
            [JsonProperty("Seconds after the start delay before each feature starts")] public DelayConfig Delays = new DelayConfig();
            [JsonProperty("Messages")] public MsgConfig Messages = new MsgConfig();
            [JsonProperty("Config version (set by the plugin)")] public string Version = "";
        }

        // plug36: seconds after "Seconds to wait after the server started" (a reload uses 1 s instead of that wait)
        private class DelayConfig
        {
            [JsonProperty("Locks, player spawns, map extension features")] public float Early = 1f;
            [JsonProperty("Building skins, teleport doors")] public float Skins = 2f;
            [JsonProperty("Boomboxes, dig areas, underwater labs")] public float Middle = 3f;
            [JsonProperty("Safe zones, quarries, puzzles")] public float Monuments = 4f;
            [JsonProperty("Tropical map (seconds after the server started)")] public float Tropical = 0.5f;
        }

        private class MsgConfig
        {
            [JsonProperty("Chat prefix")] public string Prefix = "[RustBuild] ";
            [JsonProperty("No permission for /rustbuild")] public string NoPermission = "You don't have permission to use this command.";
        }

        public const string ConfigVersion = "1.30.0";   // plug36: bump with [Info] when the config changes
        protected override void LoadDefaultConfig() => config = new Configuration { Version = ConfigVersion };

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<Configuration>();
                if (config == null) throw new JsonException();
                if (VersionOlder(config.Version, ConfigVersion)) UpgradeConfig();
            }
            catch
            {
                PrintWarning("Configuration file is invalid; using defaults");
                LoadDefaultConfig();
            }
            if (config.Delays == null) config.Delays = new DelayConfig();
            if (config.Messages == null) config.Messages = new MsgConfig();
            SaveConfig();
        }

        public static bool VersionOlder(string have, string want)
        {
            System.Version a, b;
            if (!System.Version.TryParse(have ?? "", out a)) return true;
            return System.Version.TryParse(want, out b) && a < b;
        }

        // an older config file: settings that lived elsewhere are moved in, new keys get their defaults (ReadObject)
        private void UpgradeConfig()
        {
            string from = string.IsNullOrEmpty(config.Version) ? "before 1.25.0" : config.Version;
            if (VersionOlder(config.Version, "1.25.0"))
            {
                config.TeleportDoors = OldDataConfig<TpConfig>("RustBuildHelper_TeleportDoors") ?? config.TeleportDoors;   //#only tpdoor
                config.DigAreas = OldDataConfig<DigConfig>("RustBuildHelper_DigAreas") ?? config.DigAreas;   //#only dig
                config.Boombox = OldDataConfig<BbConfig>("RustBuildHelper_Boombox") ?? config.Boombox;   //#only boombox
            }
            config.Version = ConfigVersion;
            PrintWarning($"Configuration updated from {from} to {ConfigVersion}");
        }

        private T OldDataConfig<T>(string name) where T : class
        {
            try
            {
                if (!Interface.Oxide.DataFileSystem.ExistsDatafile(name)) return null;
                var v = Interface.Oxide.DataFileSystem.ReadObject<T>(name);
                if (v != null) Puts($"Settings from oxide/data/{name}.json moved into the config (that file is no longer read)");
                return v;
            }
            catch { return null; }
        }

        private static float Dly(float d) => Math.Max(0f, d);

        protected override void SaveConfig() => Config.WriteObject(config, true);
        #endregion

        #region Data model + parser (no game types: also used by the RustBuild test harness)
        public const string BlobId = "rustbuilddata";
        public const int MaxSchema = 1;

        public class RbTexture
        {
            public int Slot;
            public List<byte[]> Frames = new List<byte[]>();
            public List<int> Delays = new List<int>();   // 1/100 s per frame
            public string Url = "", Fit = "crop"; public float Rot;   // sign47: image URL (downloaded on the server when no frames are stored)
        }

        public class RbRecord
        {
            public uint PrefabId; public int Index = -1; public float X, Y, Z; public string Prefab = "";
            public ulong Skin;
            public bool HasScale; public float SX = 1f, SY = 1f, SZ = 1f;
            public string Kind = ""; public int Width, Height, Slots;
            public List<RbTexture> Textures = new List<RbTexture>();
            public float UniformScale => (float)Math.Pow(Math.Abs((double)SX * SY * SZ), 1.0 / 3.0);
        }

        private static readonly byte[] Salt = { 73, 118, 97, 110, 32, 77, 101, 100, 118, 101, 100, 101, 118 };   // "Ivan Medvedev"

        public static string EncryptName(string id, int count)
        {
            using (var kdf = new Rfc2898DeriveBytes(count.ToString(CultureInfo.InvariantCulture), Salt, 1000))
            using (var aes = new RijndaelManaged { Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            {
                aes.Key = kdf.GetBytes(32); aes.IV = kdf.GetBytes(16);
                byte[] b = Encoding.Unicode.GetBytes(id);
                using (var enc = aes.CreateEncryptor()) return Convert.ToBase64String(enc.TransformFinalBlock(b, 0, b.Length));
            }
        }

        // The RustBuild blob of a map: by its encrypted name, else any gzip blob whose XML root is <RustBuildData> (the prefab
        // count was changed by another tool after RustBuild saved).
        public static byte[] FindBlob(List<MapData> maps, int prefabCount, out string how)
        {
            how = "none";
            if (maps == null) return null;
            string name = null;
            try { name = EncryptName(BlobId, prefabCount); } catch { }
            foreach (var m in maps)
                if (m != null && m.data != null && name != null && m.name == name) { how = "name"; return m.data; }
            foreach (var m in maps)
            {
                if (m == null || m.data == null || m.data.Length < 20 || m.data[0] != 0x1F || m.data[1] != 0x8B) continue;
                string head = Gunzip(m.data, 4096);
                if (head != null && head.Contains("<RustBuildData")) { how = "scan"; return m.data; }
            }
            return null;
        }

        // Map size override rule (no game types: tested by the harness). requested = what the game passes to World.InitSize,
        // mapLoaded = a map file was loaded (WorldSetup's call with World.Serialization.world.size). Returns the size to use,
        // or 0 to let the game clamp as usual.
        // 8000 m is the limit: the same one the server extension uses, so both give the same world whichever patch runs last
        // (a bigger map is run at 8000 m, as the extension does)
        public const uint MinOverrideSize = 250, MaxOverrideSize = 8000;
        public static uint OverrideSize(uint requested, bool mapLoaded, bool allow, int force, out string why)
        {
            why = null;
            if (!mapLoaded || (!allow && force <= 0)) return 0;
            uint want = force > 0 ? (uint)force : requested;
            if (want == 0) return 0;
            if (want < MinOverrideSize) { why = $"map size {want} m is under {MinOverrideSize} m; the game's limit is used"; return 0; }
            uint asked = want;
            if (want > MaxOverrideSize) want = MaxOverrideSize;
            if (force <= 0 && asked == want && want >= 1000 && want <= 6000) return 0;   // inside the game's range: nothing to do
            why = asked != want ? $"map size {asked} m is over the {MaxOverrideSize} m limit: the world is {want} m"
                : force > 0 && want != requested ? $"map size forced to {want} m (map file: {requested} m)" : $"map size {want} m (outside the game's 1000-6000 m)";
            return want;
        }

        public static string Gunzip(byte[] data, int maxChars = int.MaxValue)
        {
            try
            {
                using (var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
                using (var outp = new MemoryStream())
                {
                    var buf = new byte[81920]; int n;
                    while ((n = gz.Read(buf, 0, buf.Length)) > 0) { outp.Write(buf, 0, n); if (outp.Length >= maxChars) break; }
                    return Encoding.UTF8.GetString(outp.ToArray());
                }
            }
            catch { return null; }
        }

        public static List<RbRecord> ParseData(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbRecord>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            int ver = (int)Num(root.Attr("version"), 1);
            if (ver > MaxSchema) error = $"data schema {ver} is newer than this plugin ({MaxSchema}); update RustBuildHelper — reading what it knows";
            foreach (var e in root.Kids)
            {
                if (e.Name != "entity") continue;
                var r = new RbRecord
                {
                    PrefabId = (uint)Num(e.Attr("id")), Index = (int)Num(e.Attr("index"), -1),
                    X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")), Prefab = e.Attr("prefab") ?? ""
                };
                foreach (var c in e.Kids)
                {
                    if (c.Name == "skin") ulong.TryParse(c.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Skin);
                    else if (c.Name == "scale") { r.HasScale = true; r.SX = (float)Num(c.Attr("x"), 1); r.SY = (float)Num(c.Attr("y"), 1); r.SZ = (float)Num(c.Attr("z"), 1); }
                    else if (c.Name == "sign")
                    {
                        r.Kind = c.Attr("kind") ?? ""; r.Width = (int)Num(c.Attr("width")); r.Height = (int)Num(c.Attr("height")); r.Slots = (int)Num(c.Attr("slots"), 1);
                        foreach (var t in c.Kids)
                        {
                            if (t.Name != "texture") continue;
                            var tx = new RbTexture { Slot = (int)Num(t.Attr("slot")), Url = (t.Attr("url") ?? "").Trim(), Fit = t.Attr("fit") ?? "crop", Rot = (float)Num(t.Attr("rot")) };
                            foreach (var f in t.Kids)
                            {
                                if (f.Name != "frame") continue;
                                try { tx.Frames.Add(Convert.FromBase64String(f.Text.Trim())); tx.Delays.Add(Math.Max(2, (int)Num(f.Attr("delay"), 10))); } catch { }
                            }
                            if (tx.Frames.Count > 0 || tx.Url.Length > 0) r.Textures.Add(tx);
                        }
                    }
                }
                list.Add(r);
            }
            return list;
        }

        //#feature boats
        public class RbBoatPart
        {
            public string Prefab = ""; public uint PrefabId; public int Grade; public bool Block;
            public float X, Y, Z, QX, QY, QZ, QW = 1f;
        }

        public class RbBoat
        {
            public int Id; public string Name = ""; public float X, Z, Yaw;
            public List<RbBoatPart> Parts = new List<RbBoatPart>();
            // identifies a boat of the map between restarts (the first-start marker)
            public string Key => string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2:0}|{3:0}", Name, Parts.Count, X, Z);
        }

        public static List<RbBoat> ParseBoats(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbBoat>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "boat") continue;
                var b = new RbBoat { Id = (int)Num(e.Attr("id")), Name = e.Attr("name") ?? "", X = (float)Num(e.Attr("x")), Z = (float)Num(e.Attr("z")), Yaw = (float)Num(e.Attr("yaw")) };
                foreach (var c in e.Kids)
                {
                    if (c.Name != "part") continue;
                    b.Parts.Add(new RbBoatPart
                    {
                        Prefab = c.Attr("prefab") ?? "", PrefabId = (uint)Num(c.Attr("id")), Grade = (int)Num(c.Attr("grade")), Block = c.Attr("kind") == "block",
                        X = (float)Num(c.Attr("x")), Y = (float)Num(c.Attr("y")), Z = (float)Num(c.Attr("z")),
                        QX = (float)Num(c.Attr("qx")), QY = (float)Num(c.Attr("qy")), QZ = (float)Num(c.Attr("qz")), QW = (float)Num(c.Attr("qw"), 1)
                    });
                }
                if (b.Parts.Count > 0) list.Add(b);
            }
            return list;
        }

        //#endfeature
        //#feature ch47
        // ------------------------------------------------------------------ CH47 route (no game types: tested by the harness)
        public const float Ch47MinLoop = 800f;

        public class RbCh47
        {
            public string Name = "CH47 route";
            public float Respawn = 60f, Patrol = 20f, Leave = 10f, Height = 50f;
            public int Crates = 1; public bool AfterRoute, StopEvent = true;
            public List<float[]> Nodes = new List<float[]>(), Drops = new List<float[]>();
        }

        public static RbCh47 ParseCh47(byte[] blob, out string error)
        {
            error = null;
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return null; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return null; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return null; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "ch47") continue;
                var r = new RbCh47
                {
                    Name = e.Attr("name") ?? "CH47 route",
                    Respawn = (float)Math.Max(1, Num(e.Attr("respawn"), 60)), Patrol = (float)Math.Max(0, Num(e.Attr("patrol"), 20)), Leave = (float)Math.Max(0, Num(e.Attr("leave"), 10)),
                    Height = (float)Num(e.Attr("height"), 50), Crates = Math.Max(1, (int)Num(e.Attr("crates"), 1)),
                    AfterRoute = e.Attr("after") == "route", StopEvent = Num(e.Attr("stopEvent"), 1) != 0
                };
                foreach (var c in e.Kids)
                {
                    var p = new[] { (float)Num(c.Attr("x")), (float)Num(c.Attr("y")), (float)Num(c.Attr("z")) };
                    if (c.Name == "node") r.Nodes.Add(p); else if (c.Name == "drop") r.Drops.Add(p);
                }
                return r.Nodes.Count >= 2 ? r : null;
            }
            return null;
        }

        // The route as a polyline in arc length; closed (last node → node 0) with 3+ nodes.
        public class RouteGeo
        {
            public List<float[]> P = new List<float[]>(); public float[] Cum; public float Length;
            public float[] At(float s)
            {
                if (Length <= 0f) return P[0];
                s %= Length; if (s < 0f) s += Length;
                int i = Array.BinarySearch(Cum, s); if (i < 0) i = ~i - 1;
                i = Math.Max(0, Math.Min(i, P.Count - 2));
                float seg = Cum[i + 1] - Cum[i], t = seg > 1e-4f ? (s - Cum[i]) / seg : 0f;
                var a = P[i]; var b = P[i + 1];
                return new[] { a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t };
            }
            // arc length of the point nearest (x, z) (2D) within [hint - back, hint + ahead]; hint < 0 = the whole loop
            public float Project(float x, float z, float hint, float back, float ahead)
            {
                float best = float.MaxValue, bestS = Math.Max(0f, hint);
                for (int i = 0; i + 1 < P.Count; i++)
                {
                    var a = P[i]; var b = P[i + 1];
                    float dx = b[0] - a[0], dz = b[2] - a[2], l2 = dx * dx + dz * dz;
                    float t = l2 > 1e-6f ? Math.Max(0f, Math.Min(1f, ((x - a[0]) * dx + (z - a[2]) * dz) / l2)) : 0f;
                    float s = Cum[i] + (Cum[i + 1] - Cum[i]) * t;
                    if (hint >= 0f)
                    {
                        float rel = s - hint;
                        if (Length > 0f) { rel %= Length; if (rel > Length * 0.5f) rel -= Length; if (rel < -Length * 0.5f) rel += Length; }
                        if (rel < -back || rel > ahead) continue;
                        s = hint + rel;
                    }
                    float px = a[0] + dx * t - x, pz = a[2] + dz * t - z, d = px * px + pz * pz;
                    if (d < best) { best = d; bestS = s; }
                }
                return bestS;
            }
        }

        public static RouteGeo BuildRoute(List<float[]> nodes)
        {
            var g = new RouteGeo();
            foreach (var n in nodes) g.P.Add(n);
            if (nodes.Count >= 3) g.P.Add(nodes[0]);
            g.Cum = new float[g.P.Count];
            for (int i = 1; i < g.P.Count; i++)
            {
                float dx = g.P[i][0] - g.P[i - 1][0], dz = g.P[i][2] - g.P[i - 1][2];
                g.Cum[i] = g.Cum[i - 1] + (float)Math.Sqrt(dx * dx + dz * dz);
            }
            g.Length = g.Cum.Length > 0 ? g.Cum[g.Cum.Length - 1] : 0f;
            return g;
        }

        // too short to follow: fewer than 3 nodes or a loop under 800 m (about 20 s of flight) → random monuments
        public static bool RouteTooShort(RbCh47 r, RouteGeo g) => r == null || r.Nodes.Count < 3 || g == null || g.Length < Ch47MinLoop;

        // Drop point visit order for `crates` crates: more points than crates = a random subset; fewer = every point in
        // random order, then again; none = empty (drop where the CH47 is).
        public static List<int> PickDrops(int points, int crates, System.Random rnd)
        {
            var res = new List<int>();
            if (points <= 0 || crates <= 0) return res;
            while (res.Count < crates)
            {
                var order = new List<int>(); for (int i = 0; i < points; i++) order.Add(i);
                for (int i = order.Count - 1; i > 0; i--) { int j = rnd.Next(i + 1); int t = order[i]; order[i] = order[j]; order[j] = t; }
                foreach (int i in order) { if (res.Count >= crates) break; res.Add(i); }
            }
            return res;
        }

        //#endfeature
        // index of the nearest position within maxDist (null entries = already taken), -1 when none
        public static int Nearest(List<float[]> pos, float x, float y, float z, float maxDist)
        {
            int hit = -1; double best = maxDist * (double)maxDist;
            for (int i = 0; i < pos.Count; i++)
            {
                var p = pos[i]; if (p == null) continue;
                double dx = p[0] - x, dy = p[1] - y, dz = p[2] - z, d = dx * dx + dy * dy + dz * dz;
                if (d <= best) { best = d; hit = i; }
            }
            return hit;
        }

        //#feature crate
        #region crateevent22 (crate events: data, no game types: tested by the harness)
        // ------------------------------------------------------------------ Crate events (crateevent22; no game types: tested by the harness)
        public const float CevLookahead = 70f, CevLandSwitch = 120f;

        public class RbCrateEvent
        {
            public int Index = -1; public uint PrefabId; public float X, Y, Z, RX, RY, RZ;
            public bool Enabled = true; public float Respawn = 30f, Hack = 0f, Height = 60f; public int Npcs = 6;
            public List<float[]> Nodes = new List<float[]>(); public float[] Land;
        }

        public static List<RbCrateEvent> ParseCrateEvents(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbCrateEvent>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "crateEvent") continue;
                uint id; uint.TryParse(e.Attr("id") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
                var r = new RbCrateEvent
                {
                    Index = (int)Num(e.Attr("index"), -1), PrefabId = id,
                    X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")), RX = (float)Num(e.Attr("rx")), RY = (float)Num(e.Attr("ry")), RZ = (float)Num(e.Attr("rz")),
                    Enabled = Num(e.Attr("enabled"), 1) != 0, Respawn = (float)Math.Max(1, Num(e.Attr("respawn"), 30)), Hack = (float)Math.Max(0, Num(e.Attr("hack"), 0)),
                    Height = (float)Num(e.Attr("height"), 60), Npcs = Math.Max(1, Math.Min(11, (int)Num(e.Attr("npcs"), 6)))
                };
                foreach (var c in e.Kids)
                {
                    var p = new[] { (float)Num(c.Attr("x")), (float)Num(c.Attr("y")), (float)Num(c.Attr("z")) };
                    if (c.Name == "node") r.Nodes.Add(p); else if (c.Name == "land") r.Land = p;
                }
                if (r.Nodes.Count >= 1 && r.Land != null) list.Add(r);
            }
            return list;
        }

        // The CH47 seats floor((seats - 2) * dropoffScale) + 1 dismountable scientists (CH47HelicopterAIController.SpawnScientists):
        // the scale that gives `npcs` of them (1 .. seats - 1).
        public static float CevDropoffScale(int npcs, int seats)
        {
            int free = Math.Max(1, seats - 2);
            npcs = Math.Max(1, Math.Min(free + 1, npcs));
            return (npcs - 1 + 0.25f) / free;
        }
        public static int CevPassengers(int seats, float scale) => (int)Math.Floor(Math.Max(1, seats - 2) * scale) + 1;

        // the open flight path (node 0 -> last node) in arc length
        public static float[] CevCum(List<float[]> n)
        {
            var cum = new float[n.Count];
            for (int i = 1; i < n.Count; i++) { float dx = n[i][0] - n[i - 1][0], dz = n[i][2] - n[i - 1][2]; cum[i] = cum[i - 1] + (float)Math.Sqrt(dx * dx + dz * dz); }
            return cum;
        }
        public static float[] CevAt(List<float[]> n, float[] cum, float s)
        {
            if (n.Count == 1) return n[0];
            s = Math.Max(0f, Math.Min(cum[cum.Length - 1], s));
            int i = Array.BinarySearch(cum, s); if (i < 0) i = ~i - 1;
            i = Math.Max(0, Math.Min(i, n.Count - 2));
            float seg = cum[i + 1] - cum[i], t = seg > 1e-4f ? (s - cum[i]) / seg : 0f;
            var a = n[i]; var b = n[i + 1];
            return new[] { a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t };
        }
        // arc length of the path point nearest (x, z) within [hint - back, hint + ahead] (hint < 0 = anywhere)
        public static float CevProject(List<float[]> n, float[] cum, float x, float z, float hint, float back, float ahead)
        {
            float best = float.MaxValue, bestS = Math.Max(0f, hint);
            for (int i = 0; i + 1 < n.Count; i++)
            {
                var a = n[i]; var b = n[i + 1];
                float dx = b[0] - a[0], dz = b[2] - a[2], l2 = dx * dx + dz * dz;
                float t = l2 > 1e-6f ? Math.Max(0f, Math.Min(1f, ((x - a[0]) * dx + (z - a[2]) * dz) / l2)) : 0f;
                float s = cum[i] + (cum[i + 1] - cum[i]) * t;
                if (hint >= 0f && (s < hint - back || s > hint + ahead)) continue;
                float px = a[0] + dx * t - x, pz = a[2] + dz * t - z, d = px * px + pz * pz;
                if (d < best) { best = d; bestS = s; }
            }
            return bestS;
        }
        // hand over to the game's landing: at the end of the path, or within CevLandSwitch m of the landing point on its second half
        public static bool CevAtEnd(RbCrateEvent e, float[] cum, float s, float x, float z)
        {
            float len = cum[cum.Length - 1], dx = e.Land[0] - x, dz = e.Land[2] - z;
            return s >= len - 25f || (s >= len * 0.5f && dx * dx + dz * dz < CevLandSwitch * CevLandSwitch);
        }
        // hack time: extra hackSeconds per real second so the hack takes `minutes` instead of `required` seconds (negative = slower)
        public static float CevHackExtra(float minutes, float required) => minutes <= 0f || required <= 0f ? 0f : required / (minutes * 60f) - 1f;

        // Rust Build also writes every crate event as a CH47 landing zone of the server extension (a "CH47LandingZone" record
        // at the landing point that names the crate; the block CevZoneBlock in the map's protected data says they are there).
        // The extension runs landing zones from its version 2.0.8: on such a server it calls the CH47 when the crate is hacked
        // and respawns the crate, so the plugin leaves the events to it (two CH47s would come otherwise). An older extension,
        // or none, does nothing with the records: the plugin runs the events as before.
        public const string CevZoneBlock = "rustbuild.ch47";
        public static bool CevExtTakesOver(int[] extVersion, List<string> blockNames)
        {
            if (extVersion == null || extVersion.Length < 3 || blockNames == null || !blockNames.Contains(CevZoneBlock)) return false;
            if (extVersion[0] != 2) return extVersion[0] > 2;
            if (extVersion[1] != 0) return extVersion[1] > 0;
            return extVersion[2] >= 8;
        }
        // block names of the protected data container (protobuf: field 4 = entries, entry field 1 = name; names are never encrypted)
        public static List<string> CevBlockNames(byte[] b)
        {
            var r = new List<string>();
            try
            {
                int i = 0;
                while (i < b.Length)
                {
                    ulong key = CevVarint(b, ref i); int wt = (int)(key & 7);
                    if (wt == 0) { CevVarint(b, ref i); continue; }
                    if (wt == 1) { i += 8; continue; }
                    if (wt == 5) { i += 4; continue; }
                    if (wt != 2) break;
                    int len = (int)CevVarint(b, ref i);
                    if ((key >> 3) == 4)
                    {
                        int j = i, end = i + len;
                        while (j < end)
                        {
                            ulong k2 = CevVarint(b, ref j); int w2 = (int)(k2 & 7);
                            if (w2 == 0) { CevVarint(b, ref j); continue; }
                            if (w2 != 2) break;
                            int l2 = (int)CevVarint(b, ref j);
                            if ((k2 >> 3) == 1) { r.Add(Encoding.UTF8.GetString(b, j, l2)); break; }
                            j += l2;
                        }
                    }
                    i += len;
                }
            }
            catch { }
            return r;
        }
        private static ulong CevVarint(byte[] b, ref int i) { ulong v = 0; int sh = 0; while (true) { byte x = b[i++]; v |= (ulong)(x & 0x7f) << sh; if ((x & 0x80) == 0) return v; sh += 7; } }
        // Major, Minor, Patch of a version object (Oxide's VersionNumber: fields; anything with those members works)
        public static int[] CevVersionOf(object v)
        {
            if (v == null) return null;
            var t = v.GetType(); var r = new int[3]; var names = new[] { "Major", "Minor", "Patch" };
            for (int k = 0; k < 3; k++)
            {
                object o = null;
                var f = t.GetField(names[k]); if (f != null) o = f.GetValue(v);
                else { var p = t.GetProperty(names[k]); if (p == null) return null; o = p.GetValue(v, null); }
                try { r[k] = Convert.ToInt32(o, CultureInfo.InvariantCulture); } catch { return null; }
            }
            return r;
        }
        #endregion
        //#endfeature

        private static double Num(string s, double def = 0)
        {
            double v;
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        // Tiny XML reader for the RustBuild data format (elements, attributes, text, entities): no System.Xml dependency.
        public class XNodeLite
        {
            public string Name; public string Text = "";
            public List<KeyValuePair<string, string>> Attrs = new List<KeyValuePair<string, string>>();
            public List<XNodeLite> Kids = new List<XNodeLite>();
            public string Attr(string n) { foreach (var a in Attrs) if (a.Key == n) return a.Value; return null; }

            public static XNodeLite Parse(string s)
            {
                int p = 0;
                while (true)
                {
                    p = s.IndexOf('<', p);
                    if (p < 0) return null;
                    if (Starts(s, p, "<?")) { p = s.IndexOf("?>", p, StringComparison.Ordinal) + 2; continue; }
                    if (Starts(s, p, "<!--")) { p = s.IndexOf("-->", p, StringComparison.Ordinal) + 3; continue; }
                    if (Starts(s, p, "<!")) { p = s.IndexOf('>', p) + 1; continue; }
                    return Element(s, ref p);
                }
            }
            private static bool Starts(string s, int p, string t) => string.CompareOrdinal(s, p, t, 0, t.Length) == 0;
            private static XNodeLite Element(string s, ref int p)
            {
                p++;   // '<'
                int st = p;
                while (p < s.Length && !char.IsWhiteSpace(s[p]) && s[p] != '>' && s[p] != '/') p++;
                var n = new XNodeLite { Name = s.Substring(st, p - st) };
                while (true)
                {
                    while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
                    if (p >= s.Length) throw new FormatException("unexpected end in <" + n.Name + ">");
                    if (s[p] == '/') { p = s.IndexOf('>', p) + 1; return n; }
                    if (s[p] == '>') { p++; break; }
                    int ks = p;
                    while (p < s.Length && s[p] != '=' && !char.IsWhiteSpace(s[p])) p++;
                    string key = s.Substring(ks, p - ks);
                    p = s.IndexOf('=', p) + 1;
                    while (char.IsWhiteSpace(s[p])) p++;
                    char q = s[p++];
                    int vs = p; p = s.IndexOf(q, p);
                    n.Attrs.Add(new KeyValuePair<string, string>(key, Unescape(s.Substring(vs, p - vs))));
                    p++;
                }
                var text = new StringBuilder();
                while (true)
                {
                    int lt = s.IndexOf('<', p);
                    if (lt < 0) throw new FormatException("unclosed <" + n.Name + ">");
                    if (lt > p) text.Append(s, p, lt - p);
                    p = lt;
                    if (Starts(s, p, "</")) { p = s.IndexOf('>', p) + 1; n.Text = Unescape(text.ToString()); return n; }
                    if (Starts(s, p, "<!--")) { p = s.IndexOf("-->", p, StringComparison.Ordinal) + 3; continue; }
                    if (Starts(s, p, "<![CDATA[")) { int e = s.IndexOf("]]>", p, StringComparison.Ordinal); text.Append(s, p + 9, e - p - 9); p = e + 3; continue; }
                    n.Kids.Add(Element(s, ref p));
                }
            }
            private static string Unescape(string v)
            {
                if (v.IndexOf('&') < 0) return v;
                return v.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");
            }
        }
        #endregion

        //#feature locks
        #region Key and code locks on doors
        // Key locks (lock.key.prefab) and code locks (lock.code.prefab) placed in RustBuild spawn as loose map entities. On server
        // start each one is attached to its door the way the game deploys a lock (Deployer.DoDeploy_Slot / CodeLock.Reskin_Restore:
        // door.SetSlot(Slot.Lock, lock), parent to the door at GetSlotAnchorName(Slot.Lock) = the "lock" bone) and locked:
        //  • its door: a Door that takes a lock (canTakeLock → HasSlot(Slot.Lock)) with a free lock slot whose lock anchor (Model
        //    bone "lock", else the door's pivot) is within LockRange of the lock; nearest pairs first, one lock per door
        //    (AssignLocks — the editor's placement check uses the same rule);
        //  • code locks: the code saved in the map (<entity …><code>1234</code></entity>), nobody authorised, no guest code, so
        //    players have to enter it. Without a code the lock stays unlocked, as in the game. Map locks can't be picked up and
        //    their code can't be changed by players (CanChangeCode);
        //  • key locks: a key code no key matches (keys get 1-99999), locked for good: nobody opens them by hand. Door controllers
        //    still do: DoorManipulator.DoAction calls Door.SetOpen, which doesn't ask the lock, and FindDoor pairs with locked doors.
        // Locks already on a door (plugin reload; restarts with a save keep the parenting, code and lock flag) are left alone;
        // a lock with no door in range is left where it is with a warning. rustbuild.locks [attach]: status / attach again.
        public const float LockRange = 1f;

        public class RbLockCode { public uint PrefabId; public float X, Y, Z; public string Code = ""; }

        public static bool ValidLockCode(string c)
        {
            if (c == null || c.Length != 4) return false;
            foreach (char ch in c) if (ch < '0' || ch > '9') return false;
            return true;
        }

        // <entity id x y z …><code>1234</code></entity> records (Unity world position as placed in the map)
        public static List<RbLockCode> ParseLockCodes(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbLockCode>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "entity") continue;
                foreach (var c in e.Kids)
                    if (c.Name == "code" && ValidLockCode(c.Text.Trim()))
                        list.Add(new RbLockCode { PrefabId = (uint)Num(e.Attr("id")), X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")), Code = c.Text.Trim() });
            }
            return list;
        }

        // Door index per lock (-1 = none in range): every lock-anchor pair within range, nearest first; one door per lock and one
        // lock per door (a lock that loses its nearest door to a closer lock takes its next one in range).
        public static int[] AssignLocks(List<float[]> locks, List<float[]> anchors, float range)
        {
            var res = new int[locks.Count];
            for (int i = 0; i < res.Length; i++) res[i] = -1;
            var pairs = new List<KeyValuePair<double, long>>();
            double r2 = (double)range * range;
            for (int i = 0; i < locks.Count; i++)
                for (int k = 0; k < anchors.Count; k++)
                {
                    var a = locks[i]; var b = anchors[k];
                    double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2], d = dx * dx + dy * dy + dz * dz;
                    if (d <= r2) pairs.Add(new KeyValuePair<double, long>(d, (long)i << 32 | (uint)k));
                }
            pairs.Sort((p, q) => p.Key != q.Key ? p.Key.CompareTo(q.Key) : p.Value.CompareTo(q.Value));
            var taken = new HashSet<int>();
            foreach (var p in pairs)
            {
                int i = (int)(p.Value >> 32), k = (int)(p.Value & 0xFFFFFFFF);
                if (res[i] >= 0 || taken.Contains(k)) continue;
                res[i] = k; taken.Add(k);
            }
            return res;
        }

        private readonly HashSet<ulong> mapLocks = new HashSet<ulong>();
        private string lockStatus = "not run yet";

        private void LocksLoad(BasePlayer caller)
        {
            if (!config.Locks) { lockStatus = "off (config)"; Reply(caller, "locks: " + lockStatus); return; }   // plug36
            var codes = new List<RbLockCode>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; codes = ParseLockCodes(blob, out err); if (err != null) PrintWarning("Locks: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the lock codes failed: " + ex.Message); }
            var loose = new List<BaseLock>(); var doors = new List<BaseEntity>(); int onDoor = 0;
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var d = bn as Door;
                if (d != null && !d.IsDestroyed && d.HasSlot(BaseEntity.Slot.Lock) && d.GetSlot(BaseEntity.Slot.Lock) == null && !d.IsOnMovingObject()) doors.Add(d);
                // misc29: storage boxes with a lock slot and a "lock" bone (StorageContainer / ContainerIOEntity isLockable), map-placed
                var box = bn as BaseEntity;
                if (d == null && box != null && (box is StorageContainer || box is ContainerIOEntity) && !(box is LootContainer) && box.OwnerID == 0 && !box.IsDestroyed
                    && box.HasSlot(BaseEntity.Slot.Lock) && box.GetSlot(BaseEntity.Slot.Lock) == null && !box.IsOnMovingObject())
                {
                    Transform bb = box.FindBone(box.GetSlotAnchorName(BaseEntity.Slot.Lock));
                    if (bb != null && bb != box.transform) doors.Add(box);
                }
                var lk = bn as BaseLock;
                if (lk == null || lk.IsDestroyed || lk.net == null || !(lk is KeyLock || lk is CodeLock)) continue;
                var par = lk.GetParentEntity();
                if (par == null) loose.Add(lk);
                else if (par.GetSlot(BaseEntity.Slot.Lock) == lk && lk.OwnerID == 0) { mapLocks.Add(lk.net.ID.Value); onDoor++; }
            }
            var lockPos = new List<float[]>(); var anchors = new List<float[]>();
            foreach (var lk in loose) { var p = lk.transform.position; lockPos.Add(new[] { p.x, p.y, p.z }); }
            foreach (var d in doors)
            {
                Transform bone = d.FindBone(d.GetSlotAnchorName(BaseEntity.Slot.Lock));
                var p = bone != null ? bone.position : d.transform.position;
                anchors.Add(new[] { p.x, p.y, p.z });
            }
            int[] pick = AssignLocks(lockPos, anchors, LockRange);
            var codeUsed = new bool[codes.Count];
            var rnd = new System.Random();
            int keyed = 0, coded = 0, open = 0, none = 0;
            for (int i = 0; i < loose.Count; i++)
            {
                var lk = loose[i]; var at = lk.transform.position;
                if (pick[i] < 0) { none++; PrintWarning($"{lk.ShortPrefabName} at {at}: no door that takes a lock within {LockRange} m of it (or a closer lock has it); not attached"); continue; }
                var door = doors[pick[i]];
                string code = "";
                var cl = lk as CodeLock;
                if (cl != null)
                {
                    var cand = new List<float[]>();
                    for (int k = 0; k < codes.Count; k++) cand.Add(codeUsed[k] || codes[k].PrefabId != lk.prefabID ? null : new[] { codes[k].X, codes[k].Y, codes[k].Z });
                    int ci = Nearest(cand, at.x, at.y, at.z, Math.Max(0.05f, config.MatchDistance));
                    if (ci >= 0) { code = codes[ci].Code; codeUsed[ci] = true; }
                }
                try
                {
                    door.SetSlot(BaseEntity.Slot.Lock, lk);
                    lk.SetParent(door, door.GetSlotAnchorName(BaseEntity.Slot.Lock), false, true);
                    lk.transform.localPosition = Vector3.zero;
                    lk.transform.localRotation = Quaternion.identity;
                    lk.CanRemove = false;
                    if (cl != null)
                    {
                        bool has = ValidLockCode(code);
                        cl.code = has ? code : ""; cl.guestCode = "";
                        cl.whitelistPlayers.Clear(); cl.guestPlayers.Clear();
                        ((IReskinCallback)cl).OnReskinned(null);   // refreshes hasCode / hasGuestCode
                        cl.SetFlagLocal(BaseEntity.Flags.Locked, has);
                        if (has) coded++; else open++;
                    }
                    var kl = lk as KeyLock;
                    if (kl != null)
                    {
                        kl.LoadKeylockData(new ProtoBuf.KeyLock { code = rnd.Next(100000, int.MaxValue) });
                        kl.SetFlagLocal(BaseEntity.Flags.Locked, true);
                        keyed++;
                    }
                    lk.SendNetworkUpdateImmediate();
                    mapLocks.Add(lk.net.ID.Value);
                    if (config.Verbose) Puts($"{lk.ShortPrefabName} at {at} → {door.ShortPrefabName} {door.net.ID.Value}{(cl != null ? (code != "" ? " code " + code : " (no code: unlocked)") : " (locked, door controllers only)")}");
                }
                catch (Exception ex) { PrintError($"Attaching {lk.ShortPrefabName} at {at} failed: {ex.Message}"); }
            }
            lockStatus = loose.Count + onDoor == 0 ? "the map has no key or code locks" :
                $"{keyed + coded + open} lock(s) attached ({coded} code locks with a code, {open} without a code, {keyed} key locks), {none} with no door, {onDoor} already on their door";
            Puts("Locks: " + lockStatus);
            Reply(caller, "locks: " + lockStatus);
        }

        // players can't re-code a map's code lock (one without a code is unlocked and would otherwise be claimable)
        private object CanChangeCode(BasePlayer player, CodeLock codeLock, string newCode, bool isGuestCode)
        {
            if (codeLock == null || codeLock.net == null || !mapLocks.Contains(codeLock.net.ID.Value) || (player != null && player.IsAdmin)) return null;
            return false;
        }

        // rustbuild.locks [attach]: status, or attach the loose map locks again
        [ConsoleCommand("rustbuild.locks")]
        private void CmdLocks(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "attach") LocksLoad(null);
            arg.ReplyWith("RustBuildHelper locks: " + lockStatus);
        }
        #endregion
        //#endfeature

        //#feature cargo
        #region cargo22: advanced cargo ship (stops, no-leave areas, sink mode)
        // RustBuild's Path Tools ▸ Cargo ▸ Advanced saves <cargo on sink spawn run explode sinkSpeed rads markers><stop x z time/>…
        // <noleave x z r/>…</cargo> (Unity world x/z) in the RustBuild data; the map's cargo path itself (oceanpathpoints) stays standard.
        //  • stops: when a cargo ship passes a stop (closest approach within CargoStopRadius) it glides to a halt and waits `time`
        //    seconds (a Harmony prefix skips CargoShip.UpdateMovement while it waits), then speeds up again from a standstill;
        //  • no-leave areas: egress (Oxide hook OnCargoShipEgress) is put off while the ship is inside a circle or would sail out
        //    across one (the game steers it straight away from the map centre), and tried again after the retry delay;
        //  • run: minutes after spawning before the ship leaves (0 = the server's cargoship.event_duration_minutes);
        //  • sink (bmgjet's CargoSinks): instead of sailing off it stops, blasts go off at the bow and along the deck, the
        //    scientists die, it sinks where it is (radiation rising) and is removed once no player is near;
        //  • spawn="path": a new cargo ship is moved to a random node of the cargo path, facing the way it sails (towards node - 1);
        //  • markers: the stops are also saved as cargomarker prefabs for another server extension; a server without it spawns them
        //    as loose map-marker entities, which are removed here. A map with markers but no <cargo> stops at them for the
        //    server's cargoship.dock_time.
        // rustbuild.cargo [status|spawn|egress|sink|go|reload].
        public const float CargoStopRadius = 100f;
        public const uint CargoMarkerId = 843218194;   // assets/prefabs/tools/map/cargomarker.prefab

        public class CargoConfig
        {
            [JsonProperty("Use the map's advanced cargo settings")] public bool Enabled = true;
            [JsonProperty("Stop at the stop markers of maps without cargo settings")] public bool Markers = true;
            [JsonProperty("Remove the stop markers' map icons")] public bool RemoveMarkers = true;
            [JsonProperty("Leave the stops to the Harmony mod of the server extension when it is installed (it stops at the markers; avoids stopping twice)")] public bool ExtStops = true;
            [JsonProperty("Leave the stops to the server extension when the map has them for it (its 2.0.19 or newer; every stop then lasts cargoship.dock_time)")] public bool ExtDocks = true;
            [JsonProperty("Seconds before trying to leave again when a no-leave area blocks it")] public float RetryDelay = 30f;
            [JsonProperty("Sink mode: seconds after it sank before it is removed")] public float SunkRemove = 80f;
            [JsonProperty("Sink mode: no player within this many metres before it is removed")] public float KillCheckRadius = 100f;
        }

        public class RbCargo
        {
            public bool On = true, Sink, SpawnPath = true, Rads = true, Markers = true;
            public float Run, Explode = 80f, SinkSpeed = 0.85f;
            public List<float[]> Stops = new List<float[]>();   // x, z, seconds
            public List<float[]> Areas = new List<float[]>();   // x, z, radius
        }

        public static RbCargo ParseCargo(byte[] blob, out string error)
        {
            error = null;
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return null; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return null; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return null; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "cargo") continue;
                var c = new RbCargo
                {
                    On = Num(e.Attr("on"), 1) != 0, Sink = Num(e.Attr("sink")) != 0, SpawnPath = e.Attr("spawn") != "edge", Rads = Num(e.Attr("rads"), 1) != 0, Markers = Num(e.Attr("markers"), 1) != 0,
                    Run = (float)Math.Max(0, Num(e.Attr("run"))), Explode = (float)Math.Max(0, Num(e.Attr("explode"), 80)), SinkSpeed = (float)Math.Max(0.05, Num(e.Attr("sinkSpeed"), 0.85))
                };
                foreach (var k in e.Kids)
                {
                    if (k.Name == "stop") c.Stops.Add(new[] { (float)Num(k.Attr("x")), (float)Num(k.Attr("z")), (float)Math.Max(1, Num(k.Attr("time"), 60)) });
                    else if (k.Name == "noleave") c.Areas.Add(new[] { (float)Num(k.Attr("x")), (float)Num(k.Attr("z")), (float)Math.Max(1, Num(k.Attr("r"), 300)) });
                }
                return c;
            }
            return null;
        }

        // egress is blocked when (x, z) is inside an area or the line straight out from the map centre through (x, z) crosses one
        public static bool CargoEgressBlocked(List<float[]> areas, float x, float z)
        {
            double len = Math.Sqrt(x * (double)x + z * (double)z), dx = len > 1 ? x / len : 1, dz = len > 1 ? z / len : 0;
            foreach (var a in areas)
            {
                double wx = a[0] - x, wz = a[1] - z, r = a[2];
                if (wx * wx + wz * wz <= r * r) return true;
                double t = wx * dx + wz * dz; if (t <= 0) continue;
                double px = wx - dx * t, pz = wz - dz * t;
                if (px * px + pz * pz <= r * r) return true;
            }
            return false;
        }

        // Stop trigger for one ship step: prev = distances at the last check, done = stops it waited at on this pass (cleared
        // once it is 2 x radius away); both updated. Returns the stop to wait at now (closest approach within the radius, or
        // within 25 m), else -1.
        public static int CargoStopStep(List<float[]> stops, float x, float z, float[] prev, bool[] done)
        {
            int hit = -1;
            for (int i = 0; i < stops.Count; i++)
            {
                float dx = stops[i][0] - x, dz = stops[i][1] - z, d = (float)Math.Sqrt(dx * dx + dz * dz);
                if (done[i] && d > CargoStopRadius * 2f) done[i] = false;
                if (hit < 0 && !done[i] && d <= CargoStopRadius && (d < 25f || (prev[i] > 0f && d > prev[i] + 0.01f))) hit = i;
                prev[i] = d;
            }
            if (hit >= 0) done[hit] = true;
            return hit;
        }

        private const string CargoPrefab = "assets/content/vehicles/boats/cargoship/cargoshiptest.prefab";
        private const string CargoC4 = "assets/prefabs/tools/c4/effects/c4_explosion.prefab";
        private const string CargoDebris = "assets/content/vehicles/attackhelicopter/debris_effect.prefab";
        private static readonly Vector3[] CargoSubEntities = { new Vector3(0.55f, 9.58f, -61.38f), new Vector3(0.01f, 24.5f, -38.64f), new Vector3(9.62f, 9.14f, -16.50f), new Vector3(-9.62f, 9.14f, -16.50f), new Vector3(9.62f, 9.14f, 10.50f), new Vector3(-9.62f, 9.14f, 10.50f), new Vector3(9.62f, 9.14f, 37.50f), new Vector3(-9.62f, 9.14f, 37.50f) };

        private class CargoRun
        {
            public CargoShip Ship; public float Spawned, HoldUntil, NextEgress; public int Stop = -1; public float[] Prev = new float[0]; public bool[] Done = new bool[0];
            public bool Holding, WantEgress, Force, Sinking;
        }

        private static readonly Dictionary<CargoShip, float> cargoHeld = new Dictionary<CargoShip, float>();   // ship -> glide speed (m/s)
        private RbCargo cargo; private string cargoStatus = "not loaded yet"; private Timer cargoTimer; private Harmony cargoHarmony;
        private readonly List<CargoRun> cargoRuns = new List<CargoRun>();
        private readonly System.Random cargoRnd = new System.Random();
        private static System.Reflection.FieldInfo cfThrottle, cfEgressing, cfDocking, cfLifetime, cfPatrol;
        private CargoConfig CargoCfg => config.Cargo ?? (config.Cargo = new CargoConfig());

        private static T CargoGet<T>(System.Reflection.FieldInfo f, object o, T def) { try { return f != null ? (T)f.GetValue(o) : def; } catch { return def; } }
        private static void CargoSet(System.Reflection.FieldInfo f, object o, object v) { try { f?.SetValue(o, v); } catch { } }
        private static List<Vector3> CargoPatrolPath() => cfPatrol != null && TerrainMeta.Path != null ? cfPatrol.GetValue(TerrainMeta.Path) as List<Vector3> : null;

        // the Harmony mod that stops cargo ships at cargomarker prefabs (loaded, or in HarmonyMods)
        private static bool CargoExtStops()
        {
            string file = "Harmony." + "Rust" + "Edit" + ".Extension.dll";   // the server extension's Harmony mod (name built from parts)
            try { foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) if (string.Equals(a.GetName().Name, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase)) return true; } catch { }
            try { return File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "HarmonyMods", file)); } catch { return false; }
        }

        private void CargoLoad()
        {
            cargo = null;
            if (!CargoCfg.Enabled) { cargoStatus = "switched off in the config"; return; }
            cfThrottle = AccessTools.Field(typeof(CargoShip), "currentThrottle"); cfEgressing = AccessTools.Field(typeof(CargoShip), "egressing");
            cfDocking = AccessTools.Field(typeof(CargoShip), "isDoingHarborApproach"); cfLifetime = AccessTools.Field(typeof(CargoShip), "lifetime");
            cfPatrol = AccessTools.Field(typeof(TerrainPath), "OceanPatrolFar");
            List<PrefabData> prefabs = World.Serialization?.world?.prefabs;
            bool fromMarkers = false;
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; cargo = ParseCargo(blob, out err); if (err != null) PrintWarning("Cargo: " + err); }
                if (prefabs == null || prefabs.Count == 0) prefabs = RbPrefabs();   // spawn30: the map file is read once
            }
            catch (Exception ex) { PrintError("Reading the cargo settings failed: " + ex.Message); }
            var markers = new List<Vector3>();
            if (prefabs != null) foreach (var p in prefabs) if (p.id == CargoMarkerId) markers.Add(new Vector3(p.position.x, p.position.y, p.position.z));
            bool extStops = CargoCfg.ExtStops && markers.Count > 0 && CargoExtStops();   // the mod stops at the markers itself
            if (CargoCfg.RemoveMarkers && markers.Count > 0 && !extStops) CargoRemoveMarkers(markers);
            if (cargo == null && markers.Count > 0 && CargoCfg.Markers)
            {
                cargo = new RbCargo(); fromMarkers = true;
                foreach (var m in markers) cargo.Stops.Add(new[] { m.x, m.z, CargoShip.dock_time });
            }
            if (extStops && cargo != null && cargo.Stops.Count > 0) { cargo.Stops.Clear(); fromMarkers = false; Puts("Cargo: the server extension's Harmony mod stops at the map's stop markers; the plugin's own stops are off"); }
            bool extDocks = CargoCfg.ExtDocks && cargo != null && cargo.On && cargo.Stops.Count > 0 && RbExtDoes("stops");   // ext40
            if (extDocks) { Puts($"Cargo: {cargo.Stops.Count} stop(s) left to the server extension: the ship docks there for cargoship.dock_time ({CargoShip.dock_time:0} s)"); cargo.Stops.Clear(); fromMarkers = false; }
            if (cargo == null || !cargo.On) { cargoStatus = cargo == null ? "the map has no advanced cargo settings" : "advanced cargo settings are off in the map"; cargo = null; return; }
            try
            {
                cargoHarmony = new Harmony("rustbuildhelper.cargo");
                cargoHarmony.Patch(AccessTools.Method(typeof(CargoShip), nameof(CargoShip.UpdateMovement)), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(CargoMovePrefix)));
            }
            catch (Exception ex) { PrintError("Cargo stops unavailable (needs Harmony support in Oxide/Carbon): " + ex.Message); cargoHarmony = null; }
            foreach (var bn in BaseNetworkable.serverEntities) if (bn is CargoShip cs && !cs.IsDestroyed) CargoTrack(cs, false);
            cargoTimer?.Destroy();
            cargoTimer = timer.Every(0.5f, CargoTick);
            cargoStatus = $"{(extDocks ? "stops run by the server extension" : cargo.Stops.Count + " stop(s)")}, {cargo.Areas.Count} no-leave area(s), {(cargo.Sink ? "sinks" : "leaves")} after {(cargo.Run > 0 ? cargo.Run.ToString("0.#") + " min" : "the server's run time")}{(cargo.SpawnPath ? ", spawns on the path" : "")}{(fromMarkers ? " (from the map's stop markers)" : "")}";
            Puts("Cargo: " + cargoStatus);
        }

        private void CargoRemoveMarkers(List<Vector3> markers)
        {
            int n = 0;
            foreach (var bn in new List<BaseNetworkable>(BaseNetworkable.serverEntities))
            {
                var be = bn as BaseEntity;
                if (be == null || be.IsDestroyed || be.prefabID != CargoMarkerId || be.GetParentEntity() != null) continue;
                var p = be.transform.position;
                foreach (var m in markers) if (Math.Abs(m.x - p.x) < 1f && Math.Abs(m.z - p.z) < 1f) { be.Kill(); n++; break; }
            }
            if (n > 0) Puts($"Cargo: removed {n} stop marker entit{(n == 1 ? "y" : "ies")} spawned from the map");
        }

        private void CargoUnload()
        {
            cargoTimer?.Destroy(); cargoTimer = null;
            foreach (var r in cargoRuns)
            {
                if (r.Ship == null || r.Ship.IsDestroyed) continue;
                if (r.Sinking) r.Ship.Kill();   // a half-sunk ship can't sail on
                else if (r.Holding) CargoSet(cfThrottle, r.Ship, 0f);
            }
            cargoHeld.Clear(); cargoRuns.Clear();
            cargoHarmony?.UnpatchAll("rustbuildhelper.cargo"); cargoHarmony = null;
        }

        // CargoShip.UpdateMovement prefix: false while the ship waits at a stop (it glides to a halt)
        private static bool CargoMovePrefix(CargoShip __instance)
        {
            float g;
            if (!cargoHeld.TryGetValue(__instance, out g)) return true;
            if (g > 0f)
            {
                g = Math.Max(0f, g - 0.5f * Time.deltaTime);
                cargoHeld[__instance] = g;
                __instance.transform.position += __instance.transform.forward * g * Time.deltaTime;
            }
            return false;
        }

        private CargoRun CargoTrack(CargoShip cs, bool fresh)
        {
            foreach (var r in cargoRuns) if (r.Ship == cs) return r;
            var run = new CargoRun { Ship = cs, Spawned = Time.realtimeSinceStartup - (fresh ? 0f : CargoGet(cfLifetime, cs, 0f)), Prev = new float[cargo?.Stops.Count ?? 0], Done = new bool[cargo?.Stops.Count ?? 0] };
            cargoRuns.Add(run);
            return run;
        }

        private void OnEntitySpawned(CargoShip cs)
        {
            if (cs == null || cargo == null) return;
            CargoTrack(cs, true);
            if (!cargo.SpawnPath || Rust.Application.isLoadingSave) return;
            var path = CargoPatrolPath();
            if (path == null || path.Count < 2) return;
            int i = cargoRnd.Next(path.Count);
            var pos = path[i]; pos.y = cs.transform.position.y;
            cs.transform.position = pos;
            var next = path[(i - 1 + path.Count) % path.Count]; next.y = pos.y;
            cs.transform.LookAt(next);
            cs.SendNetworkUpdateImmediate();
            Puts($"Cargo: cargo ship spawned on the path at node {i} ({MapHelper.PositionToString(pos)})");
            timer.Once(5f, () =>
            {
                if (cs == null || cs.IsDestroyed) return;
                int k = 2;
                foreach (var pe in cs.children)
                {
                    if (pe == null) continue;
                    try
                    {
                        if (pe is RHIB) pe.transform.localPosition = CargoSubEntities[0];
                        else if (pe is MicrophoneStand) pe.transform.localPosition = CargoSubEntities[1];
                        else if (pe is ConnectedSpeaker && k < CargoSubEntities.Length) pe.transform.localPosition = CargoSubEntities[k++];
                    }
                    catch { }
                }
            });
        }

        private object OnCargoShipEgress(CargoShip cs)
        {
            if (cs == null || cargo == null) return null;
            if (CargoGet(cfDocking, cs, false) || CargoGet(cfEgressing, cs, false)) return null;   // the game ignores the call then
            var run = CargoTrack(cs, false);
            if (run.Sinking) return true;
            float now = Time.realtimeSinceStartup;
            if (!run.Force && cargo.Run > 0f && now - run.Spawned < cargo.Run * 60f) { run.WantEgress = false; return true; }   // its run is not over: CargoTick starts it later
            if (run.Holding) { run.WantEgress = true; run.NextEgress = run.HoldUntil; return true; }
            var p = cs.transform.position;
            if (!run.Force && CargoEgressBlocked(cargo.Areas, p.x, p.z))
            {
                if (!run.WantEgress || now >= run.NextEgress) Puts($"Cargo: no leaving here ({MapHelper.PositionToString(p)}): a no-leave area is in the way, trying again in {CargoCfg.RetryDelay:0} s");
                run.WantEgress = true; run.NextEgress = now + Math.Max(5f, CargoCfg.RetryDelay);
                return true;
            }
            run.WantEgress = false; run.Force = false;
            if (cargo.Sink) { CargoStartSink(run); return null; }   // the game still flags it as leaving (radiation, removal after cargoship.egress_duration_minutes)
            Puts($"Cargo: the cargo ship leaves from {MapHelper.PositionToString(p)}");
            return null;
        }

        private void CargoTick()
        {
            if (cargo == null) return;
            float now = Time.realtimeSinceStartup;
            for (int k = cargoRuns.Count - 1; k >= 0; k--)
            {
                var r = cargoRuns[k]; var cs = r.Ship;
                if (cs == null || cs.IsDestroyed) { if (cs != null) cargoHeld.Remove(cs); cargoRuns.RemoveAt(k); continue; }
                if (r.Sinking) continue;
                bool docking = CargoGet(cfDocking, cs, false);
                if (r.Holding)
                {
                    if (now < r.HoldUntil) continue;
                    r.Holding = false; cargoHeld.Remove(cs); CargoSet(cfThrottle, cs, 0f); cs.PlayHorn();
                    Puts($"Cargo: the cargo ship sails on from stop {r.Stop + 1}");
                }
                if (CargoGet(cfEgressing, cs, false)) continue;
                bool runOver = cargo.Run > 0f && now - r.Spawned >= cargo.Run * 60f;
                if (!docking && ((runOver && !r.WantEgress) || (r.WantEgress && now >= r.NextEgress)))
                {
                    r.WantEgress = false;
                    cs.StartEgress();   // goes through OnCargoShipEgress (no-leave areas, sink)
                    if (CargoGet(cfEgressing, cs, false) || r.Sinking) continue;
                    if (!r.WantEgress) { r.WantEgress = true; r.NextEgress = now + 5f; }
                }
                if (docking || cargo.Stops.Count == 0 || cs.targetNodeIndex < 0) continue;
                if (r.Prev.Length != cargo.Stops.Count) { r.Prev = new float[cargo.Stops.Count]; r.Done = new bool[cargo.Stops.Count]; }
                var p = cs.transform.position;
                int hit = CargoStopStep(cargo.Stops, p.x, p.z, r.Prev, r.Done);
                if (hit < 0) continue;
                r.Holding = true; r.Stop = hit; r.HoldUntil = now + cargo.Stops[hit][2];
                cargoHeld[cs] = 8f * CargoGet(cfThrottle, cs, 0.5f);
                Puts($"Cargo: the cargo ship stops at stop {hit + 1} for {cargo.Stops[hit][2]:0} s ({MapHelper.PositionToString(p)})");
            }
        }

        // ---- sinking (bmgjet's CargoSinks)
        private void CargoStartSink(CargoRun run)
        {
            var cs = run.Ship;
            run.Sinking = true; run.Holding = false; cargoHeld.Remove(cs);
            Puts($"Cargo: the cargo ship is sinking at {MapHelper.PositionToString(cs.transform.position)}");
            var t = cs.transform;
            Vector3 bow = t.position + t.forward * 81f + t.up * 1f;
            using (var fs = cs.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate)) fs.Set(BaseEntity.Flags.Reserved8, true);
            cs.targetNodeIndex = -1;
            CargoSet(cfThrottle, cs, 0f);
            cs.SendNetworkUpdateImmediate();
            var blasts = new List<Vector3>();
            for (int i = 0; i < 9; i++)
            {
                blasts.Add(bow + t.forward * -32f + t.forward * (-10f * i) + t.right * 6f);
                blasts.Add(bow + t.forward * -32f + t.forward * (-10f * i) + t.right * -6f);
            }
            foreach (float side in new[] { 2f, -2f })
            {
                Effect.server.Run(CargoC4, bow + t.forward * -7f + t.right * side, Vector3.up, null, true);
                Effect.server.Run(CargoDebris, bow + t.forward * -7f + t.right * side, Vector3.up, null, true);
            }
            timer.Once(cargo?.Explode ?? 80f, () => CargoBlast(blasts, cs));
        }

        private void CargoBlast(List<Vector3> blasts, CargoShip cs)
        {
            if (cs == null || cs.IsDestroyed) return;
            if (blasts.Count > 1)
            {
                Effect.server.Run(CargoC4, blasts[0], Vector3.up, null, true);
                Effect.server.Run(CargoDebris, blasts[1], Vector3.up, null, true);
                blasts.RemoveRange(0, 2);
                timer.Once(1f, () => CargoBlast(blasts, cs));
                return;
            }
            for (int i = cs.children.Count - 1; i >= 0; i--)
                if (cs.children[i] is ScientistNPC npc && !npc.IsDestroyed && npc.IsAlive()) npc.Kill();
            float speed = cargo?.SinkSpeed ?? 0.85f; bool rads = cargo?.Rads ?? true;
            Timer sink = null;
            sink = timer.Every(0.05f, () =>
            {
                if (cs == null || cs.IsDestroyed) { sink?.Destroy(); return; }
                cs.transform.position += cs.transform.up * -speed * 0.05f;
                if (cs.transform.position.y > -45f) return;
                sink.Destroy();
                if (rads) cs.InvokeRepeating(cs.UpdateRadiation, 10f, 5f);
                Puts("Cargo: the cargo ship has sunk");
                timer.Once(CargoCfg.SunkRemove, () => CargoRemoveSunk(cs));
            });
        }

        private void CargoRemoveSunk(CargoShip cs)
        {
            if (cs == null || cs.IsDestroyed) return;
            if (BaseNetworkable.HasCloseConnections(cs.transform.position, CargoCfg.KillCheckRadius)) { timer.Once(60f, () => CargoRemoveSunk(cs)); return; }
            foreach (var b in cs.children.ToArray())
            {
                if (b == null || b.IsDestroyed) continue;
                if (b is BasePlayer || b is BaseCorpse) { b.SetParent(null, true, true); continue; }
                b.Kill();
            }
            timer.Once(0.05f, () => { if (cs != null && !cs.IsDestroyed) cs.Kill(); });
        }

        private string CargoStatusText()
        {
            if (cargo == null) return "Cargo: " + cargoStatus;
            float now = Time.realtimeSinceStartup;
            var sb = new StringBuilder("Cargo: " + cargoStatus + ".");
            foreach (var r in cargoRuns)
            {
                if (r.Ship == null || r.Ship.IsDestroyed) continue;
                var p = r.Ship.transform.position;
                string what = r.Sinking ? "sinking" : CargoGet(cfEgressing, r.Ship, false) ? "leaving" : r.Holding ? $"waiting at stop {r.Stop + 1} ({Math.Max(0f, r.HoldUntil - now):0} s left)" : CargoGet(cfDocking, r.Ship, false) ? "docking" : "sailing";
                sb.Append($"\n  cargo ship at {MapHelper.PositionToString(p)} ({p.x:0}, {p.z:0}): {what}, {(now - r.Spawned) / 60f:0.0} min old{(cargo.Run > 0 ? $" of {cargo.Run:0.#}" : "")}{(r.WantEgress ? ", waiting to leave" : "")}{(CargoEgressBlocked(cargo.Areas, p.x, p.z) ? ", in / behind a no-leave area" : "")}");
            }
            return sb.ToString();
        }

        // status · spawn: a cargo ship event now · egress: end the run now (leave / sink as set, no-leave areas still apply) ·
        // sink: sink now · go: sail on from a stop · reload: read the settings again
        private string CargoCommand(string a)
        {
            switch (a)
            {
                case "spawn":
                {
                    var e = GameManager.server.CreateEntity(CargoPrefab);
                    if (e == null) return "Cargo: this server has no cargo ship";
                    e.SendMessage("TriggeredEventSpawn", SendMessageOptions.DontRequireReceiver);
                    e.Spawn();
                    return "Cargo: a cargo ship is on its way. " + CargoStatusText();
                }
                case "egress": case "sink":
                {
                    if (cargo == null) return "Cargo: " + cargoStatus;
                    int n = 0;
                    foreach (var r in cargoRuns.ToArray())
                    {
                        if (r.Ship == null || r.Ship.IsDestroyed || r.Sinking) continue;
                        if (r.Holding) { r.Holding = false; cargoHeld.Remove(r.Ship); CargoSet(cfThrottle, r.Ship, 0f); }
                        if (a == "sink") { CargoStartSink(r); r.Ship.StartEgress(); }
                        else { r.Force = cargo.Run > 0f; r.WantEgress = false; r.Ship.StartEgress(); }
                        n++;
                    }
                    return n == 0 ? "Cargo: no cargo ship" : $"Cargo: {n} cargo ship(s) {(a == "sink" ? "sinking" : "told to leave")}. " + CargoStatusText();
                }
                case "go":
                    foreach (var r in cargoRuns) if (r.Holding) r.HoldUntil = 0f;
                    return "Cargo: waiting ships sail on";
                case "reload": CargoUnload(); CargoLoad(); return CargoStatusText();
            }
            return CargoStatusText();
        }

        [ConsoleCommand("rustbuild.cargo")]
        private void CmdCargo(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && a != "status" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            arg.ReplyWith(CargoCommand(a));
        }
        #endregion
        //#endfeature

        //#feature tpdoor
        #region tpdoor22 — teleport doors
        // Doors (Door entities) and buttons (PressButton) linked in RustBuild: opening / pressing one moves the player to the
        // other one's arrival point with the game's own portal sequence (BasePortal.UsePortal, used by the Halloween / Easter
        // dungeon portals: quick loading screen, move, face the arrival direction, network group update); optional effect where
        // they leave, a message and a server command when they arrive; the door closes again). tp31: no sleeping and no raw
        // "Message" packet any more: the current client reads more from that packet than older plugins sent and kicks the
        // player ("Attempted to read past the end of the BufferStream"). Map data: <tpdoor twoway up name sfx cmd><end role="a|b" id index x y z
        // prefab dist ax ay az yaw/>…</tpdoor> (Unity world space; ax/ay/az/yaw = arrival point at that end): a → b, and
        // b → a when two-way. Older maps that use the TeleportDoors prefab category "…:TELEPORT=x,y,z=Name=SFX=CMD" also work.
        // Map entities only (OwnerID 0). Config: "Teleport doors" in oxide/config/RustBuildHelper.json. Command: rustbuild.tpdoors [reload].
        public class RbTpTrigger
        {
            public uint PrefabId; public float X, Y, Z;            // the door / button that teleports (as placed in the map)
            public float TX, TY, TZ, Yaw; public bool HasYaw;      // where it takes the player (Unity world space, yaw in degrees)
            public string Name = "", Sfx = "", Cmd = "", From = "", To = "";
        }

        // <tpdoor> links → triggers (no game types: tested by the harness)
        public static List<RbTpTrigger> ParseTpDoors(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbTpTrigger>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "tpdoor") continue;
                XNodeLite a = null, b = null;
                foreach (var c in e.Kids) if (c.Name == "end") { if (c.Attr("role") == "a") a = c; else if (c.Attr("role") == "b") b = c; }
                if (a == null || b == null) continue;
                list.Add(TpTrigger(e, a, b));
                if (Num(e.Attr("twoway"), 1) != 0) list.Add(TpTrigger(e, b, a));
            }
            return list;
        }

        private static RbTpTrigger TpTrigger(XNodeLite e, XNodeLite from, XNodeLite to) => new RbTpTrigger
        {
            PrefabId = (uint)Num(from.Attr("id")), X = (float)Num(from.Attr("x")), Y = (float)Num(from.Attr("y")), Z = (float)Num(from.Attr("z")),
            TX = (float)Num(to.Attr("ax")), TY = (float)Num(to.Attr("ay")), TZ = (float)Num(to.Attr("az")), Yaw = (float)Num(to.Attr("yaw")), HasYaw = true,
            Name = e.Attr("name") ?? "", Sfx = e.Attr("sfx") ?? "", Cmd = e.Attr("cmd") ?? "", From = from.Attr("prefab") ?? "", To = to.Attr("prefab") ?? ""
        };

        // TeleportDoors prefab category "…:TELEPORT=x,y,z=Name=SFX=CMD" (SFX = StringPool id); null when not one
        public static RbTpTrigger ParseTpCategory(string category, uint id, float x, float y, float z)
        {
            if (string.IsNullOrEmpty(category) || category.IndexOf("TELEPORT=", StringComparison.OrdinalIgnoreCase) < 0) return null;
            int colon = category.IndexOf(':');
            string s = (colon >= 0 ? category.Substring(colon + 1) : category).Replace("\\", "");
            string[] p = s.Split('=');
            if (p.Length < 2) return null;
            string[] v = p[1].Split(',');
            float tx, ty, tz;
            if (v.Length != 3 || !float.TryParse(v[0], NumberStyles.Float, CultureInfo.InvariantCulture, out tx) || !float.TryParse(v[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ty)
                || !float.TryParse(v[2], NumberStyles.Float, CultureInfo.InvariantCulture, out tz)) return null;
            return new RbTpTrigger { PrefabId = id, X = x, Y = y, Z = z, TX = tx, TY = ty, TZ = tz, Name = p.Length > 2 ? p[2] : "", Sfx = p.Length > 3 ? p[3] : "", Cmd = p.Length > 4 ? p[4] : "" };
        }

        private class TpConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Require the rustbuildhelper.teleport permission")] public bool RequirePermission = false;
            [JsonProperty("Also read TELEPORT= prefab categories (TeleportDoors maps)")] public bool Legacy = true;
            [JsonProperty("Seconds between opening and teleporting")] public float Delay = 0.5f;
            [JsonProperty("Close the door after teleporting")] public bool CloseDoor = true;
            [JsonProperty("Default loading screen text")] public string Text = "Going To New Zone";   // tp31: shown as a message on arrival
            [JsonProperty("Match distance (m) between the map position and the door")] public float MatchDistance = 0.5f;
        }
        private const string PermTeleport = "rustbuildhelper.teleport";
        private TpConfig tpConfig = new TpConfig();
        private readonly Dictionary<ulong, RbTpTrigger> tpByEntity = new Dictionary<ulong, RbTpTrigger>();
        private readonly HashSet<ulong> tpBusy = new HashSet<ulong>();
        private string tpStatus = "not loaded yet";

        private void TpLoad()
        {
            tpConfig = config.TeleportDoors ?? (config.TeleportDoors = new TpConfig());   // plug36: in the main config
            permission.RegisterPermission(PermTeleport, this);
            tpByEntity.Clear();
            if (!tpConfig.Enabled) { tpStatus = "off (config)"; return; }
            var trig = new List<RbTpTrigger>();
            string info;
            byte[] blob = null;
            try { blob = LoadBlob(out info); } catch (Exception ex) { PrintError("Teleport doors: reading the RustBuild data failed: " + ex.Message); }
            if (blob != null) { string err; trig.AddRange(ParseTpDoors(blob, out err)); if (err != null) PrintWarning("Teleport doors: " + err); }
            int legacy = 0;
            if (tpConfig.Legacy && World.Serialization?.world?.prefabs != null)
                foreach (var pd in World.Serialization.world.prefabs)
                {
                    var t = ParseTpCategory(pd.category, pd.id, pd.position.x, pd.position.y, pd.position.z);
                    if (t != null) { trig.Add(t); legacy++; }
                }
            var byPrefab = new Dictionary<uint, List<BaseEntity>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var be = bn as BaseEntity;
                if (be == null || be.IsDestroyed || be.net == null || be.OwnerID != 0 || !(be is Door || be is PressButton)) continue;
                List<BaseEntity> l;
                if (!byPrefab.TryGetValue(be.prefabID, out l)) byPrefab[be.prefabID] = l = new List<BaseEntity>();
                l.Add(be);
            }
            int missing = 0;
            foreach (var t in trig)
            {
                BaseEntity hit = null; List<BaseEntity> cands;
                if (byPrefab.TryGetValue(t.PrefabId, out cands))
                {
                    var pos = new List<float[]>(cands.Count);
                    foreach (var c in cands) { var p = c.transform.position; pos.Add(tpByEntity.ContainsKey(c.net.ID.Value) ? null : new[] { p.x, p.y, p.z }); }
                    int k = Nearest(pos, t.X, t.Y, t.Z, tpConfig.MatchDistance);
                    if (k >= 0) hit = cands[k];
                }
                if (hit == null) { missing++; PrintWarning($"Teleport doors: no door / button {t.From} at ({t.X:0.0}, {t.Y:0.0}, {t.Z:0.0})"); continue; }
                tpByEntity[hit.net.ID.Value] = t;
            }
            tpStatus = $"{tpByEntity.Count} teleport door(s) / button(s){(legacy > 0 ? $" ({legacy} from TELEPORT= categories)" : "")}{(missing > 0 ? $", {missing} not found" : "")}";
            Puts("Teleport doors: " + tpStatus);
        }

        private bool TpAllowed(BasePlayer player) => !tpConfig.RequirePermission || permission.UserHasPermission(player.UserIDString, PermTeleport);

        private void OnDoorOpened(Door door, BasePlayer player)
        {
            RbTpTrigger t;
            if (door == null || player == null || door.net == null || door.OwnerID != 0 || !tpByEntity.TryGetValue(door.net.ID.Value, out t)) return;
            if (!TpAllowed(player)) { door.CloseRequest(); return; }
            TpTeleport(player, t, door);
            if (tpConfig.CloseDoor) door.Invoke(door.CloseRequest, Math.Max(0.5f, tpConfig.Delay));
        }

        private void OnButtonPress(PressButton button, BasePlayer player)
        {
            RbTpTrigger t;
            if (button == null || player == null || button.net == null || button.OwnerID != 0 || !tpByEntity.TryGetValue(button.net.ID.Value, out t) || !TpAllowed(player)) return;
            TpTeleport(player, t, button);
            button.pressDuration = 0.1f;
        }

        private void TpTeleport(BasePlayer player, RbTpTrigger t, BaseEntity via)
        {
            var to = new Vector3(t.TX, t.TY, t.TZ);
            if (!player.IsValid() || to.sqrMagnitude < 1f) return;
            ulong uid = player.userID;
            if (!tpBusy.Add(uid)) return;
            string sfx = t.Sfx;
            uint sid;
            if (uint.TryParse(sfx, out sid)) sfx = StringPool.Get(sid) ?? "";
            if (!string.IsNullOrEmpty(sfx)) Effect.server.Run(sfx, player.transform.position);
            timer.Once(Math.Max(0f, tpConfig.Delay), () =>
            {
                bool moved = false;
                try
                {
                    if (player == null || !player.IsValid() || player.IsDead()) return;
                    player.EnsureDismounted();
                    player.EndLooting();
                    if (player.IsSleeping()) player.EndSleeping();
                    // BasePortal.UsePortal, call for call (the target portal's exit rotation = the arrival yaw)
                    player.PauseFlyHackDetection();
                    player.PauseSpeedHackDetection();
                    player.ApplyStallProtection(4f);
                    var dir = t.HasYaw ? Quaternion.Euler(0f, t.Yaw, 0f) * Vector3.forward : player.eyes.BodyForward();
                    TpRpc(player, "StartLoading_Quick", typeof(bool), true);
                    player.SetParent(null, true);
                    player.Teleport(to);
                    TpRpc(player, "ForceViewAnglesTo", typeof(Vector3), dir);
                    player.UpdateNetworkGroup();
                    player.SetPlayerFlag(BasePlayer.PlayerFlags.ReceivingSnapshot, true);
                    if (via != null && !via.IsDestroyed) via.SendNetworkUpdateImmediate();
                    moved = true;
                }
                catch (Exception ex) { PrintError("Teleport doors: " + ex.Message); }
                finally
                {
                    if (!moved) tpBusy.Remove(uid);
                    else timer.Once(1f, () => TpArrived(player, uid, t, 0));
                }
            });
        }

        // BaseEntity.ClientRPC(RpcTarget, T) by reflection: the call is the same, but the RustBuild test harness (net8 against the
        // server's net48 assemblies) cannot resolve ClientRPC's span overloads at compile time. Exact parameter types only, so it
        // binds the same non-generic overload the game's portal code calls.
        private static void TpRpc(BasePlayer player, string rpc, Type argType, object arg)
        {
            var m = typeof(BaseEntity).GetMethod("ClientRPC", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, null, new[] { typeof(RpcTarget), argType }, null);
            m?.Invoke(player, new object[] { RpcTarget.Player(rpc, player), arg });
        }

        // the server ends ReceivingSnapshot itself (BasePlayer.EnterGame → FinishLoading) once the client has the new area
        private void TpArrived(BasePlayer player, ulong uid, RbTpTrigger t, int tries)
        {
            if (player == null || player.IsDestroyed || !player.IsConnected) { tpBusy.Remove(uid); return; }
            if (player.IsReceivingSnapshot && tries < 30) { timer.Once(1f, () => TpArrived(player, uid, t, tries + 1)); return; }
            player.ForceUpdateTriggers();
            string msg = t.Name.Length > 0 ? t.Name : tpConfig.Text;
            if (!string.IsNullOrEmpty(msg)) player.ShowToast(GameTip.Styles.Blue_Normal, new Translate.Phrase("rustbuild.tpdoor", msg));
            if (!string.IsNullOrEmpty(t.Cmd)) ConsoleSystem.Run(ConsoleSystem.Option.Server, t.Cmd.Replace("$player", player.displayName).Replace("$steamid", player.UserIDString));
            timer.Once(1f, () => tpBusy.Remove(uid));
        }

        [ConsoleCommand("rustbuild.tpdoors")]
        private void CmdTpDoors(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "reload") { LoadConfig(); TpLoad(); }
            var sb = new StringBuilder("RustBuildHelper teleport doors: " + tpStatus);
            foreach (var kv in tpByEntity)
            {
                var ent = BaseNetworkable.serverEntities.Find(new NetworkableId(kv.Key)) as BaseEntity;
                var t = kv.Value;
                sb.Append($"\n  {(ent != null ? ent.ShortPrefabName : t.From)} {kv.Key} at {(ent != null ? ent.transform.position.ToString("0") : "?")} -> ({t.TX:0.0}, {t.TY:0.0}, {t.TZ:0.0}){(t.HasYaw ? $" yaw {t.Yaw:0}" : "")}{(t.Name.Length > 0 ? " \"" + t.Name + "\"" : "")}{(t.Cmd.Length > 0 ? " cmd: " + t.Cmd : "")}");
            }
            arg.ReplyWith(sb.ToString());
        }
        #endregion
        //#endfeature

        //#feature bskins
        #region Building skins and wallpapers (bskin23)
        // Building blocks of the map (buildingblocks data, spawned by the map's entity extension) keep their normal look in the game.
        // RustBuild stores the building skin (Adobe, Brick, Shipping Container…), the container colour and the wallpaper of each side
        // in its own entry of the RustBuild data: <bskins><b id x y z skin colour w0 w1/></bskins> (prefab id + Unity world position
        // of the block, w0 = soft side / wallpaperID, w1 = hard side / wallpaperID2, 0 = plain wallpaper, missing = none). On server
        // start each record is matched to the nearest BuildingBlock with that prefab id (Match distance) and:
        //  • skin: BuildingBlock.ChangeGradeAndSkin(grade, skin) like the BuildingSkins plugin, only when the block's Construction
        //    has that (grade, skin) (Construction.GetGrade) — a skin of another grade is skipped; container colour via SetColorId
        //    (older servers: SetCustomColour), only when that skin takes a colour (Shipping Container on metal), never on other grades;
        //  • wallpaper: BuildingBlock.SetWallpaper(id, side) like WallPaperTool, only on sides the game's WallpaperSettings allow.
        // The game removes wallpaper from a side that is outside (BuildingBlock.CheckWallpaper on stability / decay); map buildings
        // are often open, so "keep wallpaper outside" (default on) skips that check for the map's blocks (Harmony prefix).
        // rustbuild.bskins [apply]: status / apply again.
        public class RbBskin { public uint PrefabId; public float X, Y, Z; public ulong Skin; public uint Colour; public long W0 = -1, W1 = -1; public int Grade = -1; }

        public static List<RbBskin> ParseBskins(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbBskin>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "bskins") continue;
                foreach (var b in e.Kids)
                {
                    if (b.Name != "b") continue;
                    var r = new RbBskin { PrefabId = (uint)Num(b.Attr("id")), X = (float)Num(b.Attr("x")), Y = (float)Num(b.Attr("y")), Z = (float)Num(b.Attr("z")) };
                    ulong.TryParse(b.Attr("skin") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Skin);
                    uint.TryParse(b.Attr("colour") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Colour);
                    long w;
                    if (b.Attr("w0") != null && long.TryParse(b.Attr("w0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out w) && w >= 0) r.W0 = w;
                    if (b.Attr("w1") != null && long.TryParse(b.Attr("w1"), NumberStyles.Integer, CultureInfo.InvariantCulture, out w) && w >= 0) r.W1 = w;
                    if (b.Attr("grade") != null) r.Grade = Math.Max(-1, Math.Min(4, (int)Num(b.Attr("grade"))));   // live29: the block is a real entity in the map
                    if (r.PrefabId != 0 && (r.Skin != 0 || r.Colour != 0 || r.W0 >= 0 || r.W1 >= 0)) list.Add(r);
                }
            }
            return list;
        }

        private static readonly HashSet<ulong> bskinKeep = new HashSet<ulong>();
        private Harmony bskinHarmony;
        private string bskinStatus = "not run yet";

        private void BskinInit()
        {
            if (!config.BskinKeepOutside) return;
            try
            {
                bskinHarmony = new Harmony("rustbuildhelper.bskin");
                bskinHarmony.Patch(AccessTools.Method(typeof(BuildingBlock), "CheckWallpaper"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(CheckWallpaperPrefix)));
            }
            catch (Exception ex) { PrintWarning("Keeping wallpaper on outside walls is unavailable (needs Harmony support in Oxide/Carbon): " + ex.Message); bskinHarmony = null; }
        }

        private void BskinUnload()
        {
            bskinHarmony?.UnpatchAll("rustbuildhelper.bskin");
            bskinHarmony = null;
            bskinKeep.Clear();
            bskinAt = null;
        }

        // BuildingBlock.CheckWallpaper prefix: false = the map's blocks keep their wallpaper when a side is outside
        private static bool CheckWallpaperPrefix(BuildingBlock __instance) => __instance == null || __instance.net == null || !bskinKeep.Contains(__instance.net.ID.Value);

        private void BskinApply(BasePlayer caller)
        {
            if (!config.Bskins) { bskinStatus = "off in the config"; return; }
            var recs = new List<RbBskin>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; recs = ParseBskins(blob, out err); if (err != null) PrintWarning("Building skins: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the building skins failed: " + ex.Message); }
            if (recs.Count == 0) { bskinStatus = "the map has no building skins or wallpapers"; Puts("Building skins: " + bskinStatus); Reply(caller, "bskins: " + bskinStatus); return; }
            var byId = new Dictionary<uint, List<BuildingBlock>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var b = bn as BuildingBlock;
                if (b == null || b.IsDestroyed || b.net == null) continue;
                List<BuildingBlock> l;
                if (!byId.TryGetValue(b.prefabID, out l)) byId[b.prefabID] = l = new List<BuildingBlock>();
                l.Add(b);
            }
            int found = 0, missing = 0, skinned = 0, badSkin = 0, badColour = 0, papered = 0, badSide = 0;
            var used = new HashSet<ulong>();
            foreach (var r in recs)
            {
                List<BuildingBlock> cands;
                BuildingBlock hit = null;
                if (byId.TryGetValue(r.PrefabId, out cands))
                {
                    var pos = new List<float[]>();
                    foreach (var c in cands) { var p = c.transform.position; pos.Add(used.Contains(c.net.ID.Value) ? null : new[] { p.x, p.y, p.z }); }
                    int i = Nearest(pos, r.X, r.Y, r.Z, Math.Max(0.05f, config.MatchDistance));
                    if (i >= 0) hit = cands[i];
                }
                if (hit == null) { missing++; if (config.Verbose) PrintWarning($"Building skins: no block {r.PrefabId} at ({r.X:0.00}, {r.Y:0.00}, {r.Z:0.00})"); continue; }
                used.Add(hit.net.ID.Value); found++;
                try
                {
                    var grade = r.Grade >= 0 ? (BuildingGrade.Enum)r.Grade : hit.grade;
                    if (r.Grade >= 0) BskinProtect(hit);
                    if (r.Skin != 0 || r.Colour != 0 || hit.grade != grade)
                    {
                        var cg = hit.blockDefinition != null ? hit.blockDefinition.GetGrade(grade, r.Skin) : null;
                        if (r.Skin != 0 && (cg == null || cg.gradeBase == null || cg.gradeBase.skin != r.Skin)) { badSkin++; if (hit.grade != grade) hit.ChangeGradeAndSkin(grade, 0, false, true, null); }
                        else
                        {
                            // container colour only on a skin of the block's grade that takes one (Shipping Container on metal)
                            if (hit.skinID != r.Skin || hit.grade != grade) hit.ChangeGradeAndSkin(grade, r.Skin, false, true, null);
                            bool colourOk = r.Skin != 0 && cg != null && cg.gradeBase != null && BskinColourOk(hit, cg.gradeBase, r.Colour);
                            if (r.Colour != 0 && !colourOk) badColour++;
                            if (colourOk && r.Colour != 0) BskinSetColour(hit, r.Colour);
                            skinned++;
                        }
                    }
                    for (int side = 0; side < 2; side++)
                    {
                        long w = side == 0 ? r.W0 : r.W1;
                        if (w < 0) continue;
                        if (WallpaperPlanner.Settings == null || WallpaperPlanner.Settings.GetWallpaperPrefab(hit, side) == null) { badSide++; continue; }
                        hit.SetWallpaper((ulong)w, side);
                        papered++;
                    }
                    if (r.W0 >= 0 || r.W1 >= 0) bskinKeep.Add(hit.net.ID.Value);
                    if (config.Verbose) Puts($"Building skins: {hit.ShortPrefabName} {hit.net.ID.Value} skin {r.Skin} colour {r.Colour} wallpaper {r.W0}/{r.W1}");
                }
                catch (Exception ex) { PrintError($"Building skins: {hit.ShortPrefabName} at {hit.transform.position} failed: {ex.Message}"); }
            }
            bskinStatus = $"{recs.Count} record(s): {found} blocks found, {missing} not found; {skinned} skinned{(badSkin > 0 ? $", {badSkin} skin(s) not for the block's grade" : "")}{(badColour > 0 ? $", {badColour} colour(s) skipped (not a Shipping Container block)" : "")}, {papered} wallpaper side(s){(badSide > 0 ? $", {badSide} side(s) that take no wallpaper" : "")}";
            Puts("Building skins: " + bskinStatus);
            Reply(caller, "bskins: " + bskinStatus);
        }

        // live29: blocks with a skin / wallpaper record are real BuildingBlock entities in the map (spawned by the server at the
        // Twigs grade; the record's grade is set above). Map buildings are often open or unsupported: like the server extension
        // does for map entities, they never fail stability, never miss their ground and do not decay. Found by prefab id and
        // position (also while the world spawns, before the records were applied, and after a restart from the save).
        private static Dictionary<string, RbBskin> bskinAt;
        private static string BskinKey(uint id, float x, float y, float z) => id + ":" + Mathf.RoundToInt(x * 10f) + ":" + Mathf.RoundToInt(y * 10f) + ":" + Mathf.RoundToInt(z * 10f);
        private bool BskinMapBlock(BaseEntity e)
        {
            if (e == null || !(e is BuildingBlock) || e is BoatBuildingBlock || !config.Bskins) return false;
            if (bskinAt == null)
            {
                bskinAt = new Dictionary<string, RbBskin>();
                try
                {
                    string info; var maps = World.Serialization?.world?.maps;
                    bool known = maps != null && maps.Count > 0 || !string.IsNullOrEmpty(World.MapFileName);
                    byte[] blob = known ? LoadBlob(out info) : null;
                    if (blob == null) { if (!known) bskinAt = null; return false; }
                    string err; foreach (var r in ParseBskins(blob, out err)) if (r.Grade >= 0) bskinAt[BskinKey(r.PrefabId, r.X, r.Y, r.Z)] = r;
                }
                catch (Exception ex) { PrintWarning("Building skins: " + ex.Message); }
            }
            var p = e.transform.position;
            return bskinAt.ContainsKey(BskinKey(e.prefabID, p.x, p.y, p.z));
        }
        // Container colour across game versions: older servers have BuildingGrade.supportsColourChange + BuildingBlock.customColour /
        // SetCustomColour(uint); newer ones (main branch since December 2026, and Ferrite) have BuildingBlock.colorDataset (the skin's
        // colour set, null when it takes none) + colorId / SetColorId(uint). Reflection, so one file compiles on both.
        private static readonly System.Reflection.MethodInfo bbSetColorId = typeof(BuildingBlock).GetMethod("SetColorId", new[] { typeof(uint) });
        private static readonly System.Reflection.PropertyInfo bbColorDataset = typeof(BuildingBlock).GetProperty("colorDataset");
        private static readonly System.Reflection.PropertyInfo bbColorId = typeof(BuildingBlock).GetProperty("colorId");
        private static readonly System.Reflection.MethodInfo bbSetCustomColour = typeof(BuildingBlock).GetMethod("SetCustomColour", new[] { typeof(uint) });
        private static readonly System.Reflection.FieldInfo bbCustomColour = typeof(BuildingBlock).GetField("customColour");
        private static readonly System.Reflection.FieldInfo bgSupportsColour = typeof(BuildingGrade).GetField("supportsColourChange");
        private static bool BskinColourOk(BuildingBlock b, BuildingGrade gradeBase, uint colour)
        {
            try
            {
                if (bbSetColorId != null)
                {
                    var ds = bbColorDataset?.GetValue(b, null);
                    if (ds == null) return false;
                    var valid = ds.GetType().GetMethod("IsValidId", new[] { typeof(uint) });
                    return colour == 0 || valid == null || (bool)valid.Invoke(ds, new object[] { colour });
                }
                return bgSupportsColour != null && (bool)bgSupportsColour.GetValue(gradeBase);
            }
            catch { return false; }
        }
        private static void BskinSetColour(BuildingBlock b, uint colour)
        {
            try
            {
                if (bbSetColorId != null) { if (bbColorId == null || (uint)bbColorId.GetValue(b, null) != colour) bbSetColorId.Invoke(b, new object[] { colour }); }
                else if (bbSetCustomColour != null && (bbCustomColour == null || (uint)bbCustomColour.GetValue(b) != colour)) bbSetCustomColour.Invoke(b, new object[] { colour });
            }
            catch { }
        }
        private static void BskinProtect(BuildingBlock b) { b.grounded = true; b.cachedStability = 1f; b.cachedDistanceFromGround = 1; }
        private object OnDecayDamage(DecayEntity e) => BskinMapBlock(e) ? (object)true : null;

        // rustbuild.bskins [apply]: status, or apply the building skins and wallpapers again
        [ConsoleCommand("rustbuild.bskins")]
        private void CmdBskins(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "apply") BskinApply(null);
            arg.ReplyWith("RustBuildHelper building skins: " + bskinStatus);
        }
        #endregion
        //#endfeature

        //#feature dig
        #region dig23 — dig loot areas
        // Areas painted in RustBuild's Dig Loot Areas window, each with its own loot table: when a player digs up a metal
        // detector flag (MetalDetectorFlag, the spot a metal detector finds) inside an area, the item comes from that area's
        // table instead of the game's DiggableEntityLoot lists (like bmgjet's CanYouDigIt, but per area). Areas higher in the
        // list win where they overlap. Each area: chance of nothing (%), weighted items (amount min-max, skin, custom name)
        // and optional extra dig spots (the game's metal_detector_source entities kept at N per km² inside the area).
        // An area without items keeps the game's own loot (only its chance of nothing applies).
        // Map data: <digareas res size><area id name col on nothing density><item s min max w skin name/>…<mask>runs</mask>
        // </area></digareas>; mask = res × res cells over the map (row 0 = south edge, Unity world space, cell = size / res),
        // run lengths of empty / painted cells in turn, starting with empty. Config: "Dig loot areas" in oxide/config/RustBuildHelper.json.
        // Harmony prefix on MetalDetectorFlag.OnFullyDug (no other plugin needed). Command: rustbuild.dig [list|test x z|reload|spawn].
        public class RbDigItem { public string Short = ""; public int Min = 1, Max = 1, Weight = 1; public ulong Skin; public string Name = ""; public string X = ""; }   // X: loot49 item details
        public class RbDigArea
        {
            public int Id; public string Name = ""; public bool On = true; public float Nothing, Density;
            public List<RbDigItem> Items = new List<RbDigItem>(); public byte[] Mask; public int Cells;
        }
        public class RbDigMap { public int Res; public float Size; public List<RbDigArea> Areas = new List<RbDigArea>(); }

        // <digareas> → areas in list order (index 0 = top) (no game types: tested by the harness)
        public static RbDigMap ParseDigAreas(byte[] blob, out string error)
        {
            error = null;
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return null; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return null; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return null; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "digareas") continue;
                var m = new RbDigMap { Res = (int)Num(e.Attr("res")), Size = (float)Num(e.Attr("size")) };
                if (m.Res < 2 || m.Res > 8192 || m.Size <= 0f) { error = "bad dig area grid"; return null; }
                foreach (var a in e.Kids)
                {
                    if (a.Name != "area") continue;
                    var ar = new RbDigArea { Id = (int)Num(a.Attr("id")), Name = a.Attr("name") ?? "", On = Num(a.Attr("on"), 1) != 0, Nothing = (float)Math.Max(0, Math.Min(100, Num(a.Attr("nothing")))), Density = (float)Math.Max(0, Num(a.Attr("density"))) };
                    foreach (var c in a.Kids)
                    {
                        if (c.Name == "item")
                        {
                            var it = new RbDigItem { Short = c.Attr("s") ?? "", Min = Math.Max(1, (int)Num(c.Attr("min"), 1)), Max = (int)Num(c.Attr("max"), 1), Weight = (int)Num(c.Attr("w"), 1), Name = c.Attr("name") ?? "", X = c.Attr("x") ?? "" };
                            ulong.TryParse(c.Attr("skin") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out it.Skin);
                            if (it.Max < it.Min) it.Max = it.Min;
                            if (it.Short.Length > 0) ar.Items.Add(it);
                        }
                        else if (c.Name == "mask") ar.Mask = DigDecodeRuns(c.Text, m.Res * m.Res, out ar.Cells);
                    }
                    if (ar.Mask == null) ar.Mask = new byte[m.Res * m.Res];
                    m.Areas.Add(ar);
                }
                return m;
            }
            return null;
        }

        public static byte[] DigDecodeRuns(string runs, int n, out int cells)
        {
            var mask = new byte[n]; cells = 0;
            int p = 0; byte v = 0; int i = 0, len = runs?.Length ?? 0;
            while (i < len && p < n)
            {
                while (i < len && (runs[i] < '0' || runs[i] > '9')) i++;
                if (i >= len) break;
                long r = 0;
                while (i < len && runs[i] >= '0' && runs[i] <= '9') { r = r * 10 + (runs[i] - '0'); i++; }
                int end = (int)Math.Min(n, p + r);
                if (v == 1) { for (int k = p; k < end; k++) mask[k] = 1; cells += end - p; }
                p = end; v ^= 1;
            }
            return mask;
        }

        // index of the area that owns Unity world (x, z): the first one in list order that is on and painted there; -1 none
        public static int DigAreaAt(RbDigMap m, float x, float z)
        {
            if (m == null || m.Res < 2) return -1;
            float half = m.Size * 0.5f, cell = m.Size / m.Res;
            int cx = (int)Math.Floor((x + half) / cell), rz = (int)Math.Floor((z + half) / cell);
            if (cx < 0 || rz < 0 || cx >= m.Res || rz >= m.Res) return -1;
            int ix = rz * m.Res + cx;
            for (int i = 0; i < m.Areas.Count; i++) { var a = m.Areas[i]; if (a.On && a.Mask != null && a.Mask[ix] != 0) return i; }
            return -1;
        }

        // what a dig in area a gives: -2 = nothing, -1 = the game's own loot (no items), else the item index.
        // u1 decides "nothing" (u1 * 100 < Nothing), u2 the weighted item (weights ≤ 0 never picked); both in [0, 1)
        public static int DigRoll(RbDigArea a, double u1, double u2)
        {
            if (a.Nothing > 0f && u1 * 100.0 < a.Nothing) return -2;
            long total = 0;
            foreach (var it in a.Items) if (it.Weight > 0) total += it.Weight;
            if (total <= 0) return -1;
            long roll = (long)Math.Floor(u2 * total);
            for (int i = 0; i < a.Items.Count; i++)
            {
                int w = a.Items[i].Weight; if (w <= 0) continue;
                if (roll < w) return i;
                roll -= w;
            }
            return a.Items.Count - 1;
        }

        // random painted cell of an area (Unity world x, z), false when the area is empty
        public static bool DigRandomSpot(RbDigMap m, RbDigArea a, List<int> cellsCache, System.Random rnd, out float x, out float z)
        {
            x = z = 0f;
            if (cellsCache.Count == 0) for (int i = 0; i < a.Mask.Length; i++) if (a.Mask[i] != 0) cellsCache.Add(i);
            if (cellsCache.Count == 0) return false;
            int c = cellsCache[rnd.Next(cellsCache.Count)];
            float cell = m.Size / m.Res, half = m.Size * 0.5f;
            x = -half + (c % m.Res + (float)rnd.NextDouble()) * cell;
            z = -half + (c / m.Res + (float)rnd.NextDouble()) * cell;
            return true;
        }

        public static double DigAreaKm2(RbDigMap m, RbDigArea a) { double cell = m.Size / m.Res; return a.Cells * cell * cell / 1e6; }

        private class DigConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Require the rustbuildhelper.dig permission (players without it get the game's loot)")] public bool RequirePermission = false;
            [JsonProperty("Extra dig spots: spawn the areas' extra metal detector spots")] public bool ExtraSpots = true;
            [JsonProperty("Extra dig spots: minutes between top-ups")] public float SpotMinutes = 5f;
            [JsonProperty("Extra dig spots: most per area")] public int MaxSpotsPerArea = 200;
            [JsonProperty("Extra dig spots: prefab")] public string SpotPrefab = "assets/prefabs/tools/metaldetector/metal_detector_source.entity.prefab";
            [JsonProperty("Log every dig")] public bool Debug = false;
        }
        private const string PermDig = "rustbuildhelper.dig";
        private DigConfig digConfig = new DigConfig();
        private RbDigMap digMap;
        private string digStatus = "not loaded yet";
        private readonly Dictionary<int, List<BaseEntity>> digSpots = new Dictionary<int, List<BaseEntity>>();
        private readonly Dictionary<int, List<int>> digCells = new Dictionary<int, List<int>>();
        private readonly System.Random digRnd = new System.Random();
        private Timer digTimer;
        private Harmony digHarmony;
        private static RustBuildHelper digOwner;

        private void DigLoad()
        {
            digConfig = config.DigAreas ?? (config.DigAreas = new DigConfig());   // plug36: in the main config
            permission.RegisterPermission(PermDig, this);
            digMap = null; digCells.Clear();
            if (!digConfig.Enabled) { digStatus = "off (config)"; DigUnpatch(); return; }
            string info, err = null;
            byte[] blob = null;
            try { blob = LoadBlob(out info); } catch (Exception ex) { PrintError("Dig areas: reading the RustBuild data failed: " + ex.Message); }
            if (blob != null) digMap = ParseDigAreas(blob, out err);
            if (err != null) PrintWarning("Dig areas: " + err);
            if (digMap == null || digMap.Areas.Count == 0) { digStatus = "this map has no dig areas"; digMap = null; DigUnpatch(); Puts("Dig areas: " + digStatus); return; }
            foreach (var a in digMap.Areas)
                foreach (var it in a.Items)
                    if (ItemManager.FindItemDefinition(it.Short) == null) PrintWarning($"Dig areas: '{a.Name}' has an unknown item '{it.Short}' (skipped when picked)");
            DigPatch();
            digTimer?.Destroy();
            if (digConfig.ExtraSpots && digMap.Areas.Exists(a => a.Density > 0f)) { DigTopUp(); digTimer = timer.Every(Math.Max(0.5f, digConfig.SpotMinutes) * 60f, DigTopUp); }
            digStatus = $"{digMap.Areas.Count} dig area(s): " + string.Join(", ", digMap.Areas.ConvertAll(a => $"{a.Name} ({DigAreaKm2(digMap, a):0.###} km², {a.Items.Count} item(s){(a.On ? "" : ", off")})"));
            Puts("Dig areas: " + digStatus);
        }

        private void DigPatch()
        {
            digOwner = this;
            if (digHarmony != null) return;
            try
            {
                var original = AccessTools.Method(typeof(MetalDetectorFlag), nameof(MetalDetectorFlag.OnFullyDug), new[] { typeof(BasePlayer) });
                digHarmony = new Harmony("rustbuildhelper.dig");
                digHarmony.Patch(original, prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(DigFullyDugPrefix)));
            }
            catch (Exception ex) { PrintError("Dig areas unavailable (needs Harmony support in Oxide/Carbon): " + ex.Message); digHarmony = null; }
        }

        private void DigUnpatch() { digHarmony?.UnpatchAll("rustbuildhelper.dig"); digHarmony = null; }

        private void DigUnload()
        {
            DigUnpatch(); digOwner = null;
            digTimer?.Destroy(); digTimer = null;
            foreach (var l in digSpots.Values) foreach (var e in l) if (e != null && !e.IsDestroyed) e.Kill();
            digSpots.Clear();
        }

        // MetalDetectorFlag.OnFullyDug(player) prefix: false = the area's table gave the loot (or nothing)
        private static bool DigFullyDugPrefix(MetalDetectorFlag __instance, BasePlayer player)
        {
            try { return digOwner == null || !digOwner.DigFlag(__instance, player); }
            catch (Exception ex) { digOwner?.PrintError("Dig areas: " + ex.Message); return true; }
        }

        private bool DigFlag(MetalDetectorFlag flag, BasePlayer player)
        {
            if (digMap == null || flag == null || player == null) return false;
            if (digConfig.RequirePermission && !permission.UserHasPermission(player.UserIDString, PermDig)) return false;
            var pos = flag.transform.position;
            int ai = DigAreaAt(digMap, pos.x, pos.z);
            if (ai < 0) return false;
            var a = digMap.Areas[ai];
            int pick = DigRoll(a, digRnd.NextDouble(), digRnd.NextDouble());
            if (pick == -1) return false;   // no items: the game's loot
            if (flag.Collision != null) flag.Collision.enabled = false;
            DroppedItem dropped = null;
            if (pick >= 0)
            {
                var e = a.Items[pick];
                var item = ItemManager.CreateByName(e.Short, digRnd.Next(e.Min, e.Max + 1), e.Skin);
                if (item == null) { if (flag.Collision != null) flag.Collision.enabled = true; return false; }
                if (!string.IsNullOrEmpty(e.Name)) { item.name = e.Name; item.MarkDirty(); }
                LxApply(item, e.X);   // loot49: item details   //#only items
                item.AddItemOwnership(player, ItemOwnershipPhrases.MetalDetector);
                if (item.hasCondition) item.condition = URandom.Range(item.info.condition.foundCondition.fractionMin, item.info.condition.foundCondition.fractionMax) * item.info.condition.max;
                dropped = item.Drop(flag.transform.position + flag.DropOffset, flag.DropVelocity) as DroppedItem;
                if (dropped != null)
                {
                    dropped.NeverCombine = true;
                    dropped.SetAngularVelocity(new Vector3(URandom.Range(-1f, 1f), URandom.Range(-1f, 1f), URandom.Range(-1f, 1f)) * 720f);
                }
            }
            player.ProcessMissionEvent(BaseMission.MissionEventType.METAL_DETECTOR_FIND, new BaseMission.MissionEventPayload
            {
                NetworkIdentifier = dropped != null ? dropped.net.ID : default(NetworkableId), UintIdentifier = dropped != null ? dropped.prefabID : 0u, WorldPosition = pos
            }, 1f);
            if (digConfig.Debug) Puts($"Dig areas: {player.displayName} dug in '{a.Name}' at {pos:0}: {(pick >= 0 ? a.Items[pick].Short + (dropped?.item != null ? " x" + dropped.item.amount : "") : "nothing")}");
            return true;
        }

        // keeps density × km² of the game's metal detector spots alive inside each area
        private void DigTopUp()
        {
            if (digMap == null || !digConfig.ExtraSpots) return;
            int made = 0;
            foreach (var a in digMap.Areas)
            {
                if (!a.On || a.Density <= 0f || a.Cells == 0) continue;
                List<BaseEntity> l;
                if (!digSpots.TryGetValue(a.Id, out l)) digSpots[a.Id] = l = new List<BaseEntity>();
                l.RemoveAll(e => e == null || e.IsDestroyed);
                int want = Math.Min(Math.Max(0, digConfig.MaxSpotsPerArea), (int)Math.Round(a.Density * DigAreaKm2(digMap, a)));
                List<int> cells;
                if (!digCells.TryGetValue(a.Id, out cells)) digCells[a.Id] = cells = new List<int>();
                for (int tries = 0; l.Count < want && tries < (want - l.Count) * 4 + 8; tries++)
                {
                    float x, z;
                    if (!DigRandomSpot(digMap, a, cells, digRnd, out x, out z)) break;
                    var p = new Vector3(x, 0f, z);
                    p.y = TerrainMeta.HeightMap != null ? TerrainMeta.HeightMap.GetHeight(p) : 0f;
                    if (TerrainMeta.WaterMap != null && TerrainMeta.WaterMap.GetHeight(p) > p.y + 0.2f) continue;   // under water
                    var ent = GameManager.server.CreateEntity(digConfig.SpotPrefab, p, Quaternion.identity);
                    if (ent == null) { PrintWarning("Dig areas: cannot create " + digConfig.SpotPrefab); return; }
                    ent.Spawn();
                    l.Add(ent); made++;
                }
            }
            if (made > 0 && digConfig.Debug) Puts($"Dig areas: {made} extra dig spot(s) spawned");
        }

        [ConsoleCommand("rustbuild.dig")]
        private void CmdDig(ConsoleSystem.Arg arg)
        {
            string a0 = arg.GetString(0, "list");
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a0 == "reload") { LoadConfig(); DigLoad(); }
            else if (a0 == "spawn") DigTopUp();
            else if (a0 == "test")
            {
                float x = arg.GetFloat(1, float.NaN), z = arg.GetFloat(2, float.NaN);
                if (float.IsNaN(x) || float.IsNaN(z)) { var pl = arg.Player(); if (pl == null) { arg.ReplyWith("usage: rustbuild.dig test <x> <z>"); return; } x = pl.transform.position.x; z = pl.transform.position.z; }
                int ai = DigAreaAt(digMap, x, z);
                if (ai < 0) { arg.ReplyWith($"({x:0}, {z:0}) is in no dig area: the game's loot"); return; }
                var ar = digMap.Areas[ai];
                var count = new Dictionary<string, int>();
                for (int i = 0; i < 1000; i++)
                {
                    int r = DigRoll(ar, digRnd.NextDouble(), digRnd.NextDouble());
                    string k = r == -2 ? "(nothing)" : r == -1 ? "(game loot)" : ar.Items[r].Short;
                    int c; count.TryGetValue(k, out c); count[k] = c + 1;
                }
                var sb = new StringBuilder($"({x:0}, {z:0}) is in '{ar.Name}' — 1000 test digs:");
                foreach (var kv in count) sb.Append($"\n  {kv.Key}: {kv.Value / 10.0:0.0} %");
                arg.ReplyWith(sb.ToString()); return;
            }
            var s = new StringBuilder("RustBuildHelper dig areas: " + digStatus);
            if (digMap != null)
                foreach (var ar in digMap.Areas)
                {
                    List<BaseEntity> l; int spots = 0; if (digSpots.TryGetValue(ar.Id, out l)) foreach (var e in l) if (e != null && !e.IsDestroyed) spots++;
                    s.Append($"\n  {ar.Name}: {DigAreaKm2(digMap, ar):0.###} km², nothing {ar.Nothing:0.#} %, {ar.Items.Count} item(s), extra spots {spots}{(ar.On ? "" : " (off)")}");
                    foreach (var it in ar.Items) s.Append($"\n    {it.Short} {it.Min}-{it.Max} weight {it.Weight}{(it.Skin != 0 ? " skin " + it.Skin : "")}{(it.Name.Length > 0 ? " \"" + it.Name + "\"" : "")}");
                }
            arg.ReplyWith(s.ToString());
        }
        #endregion
        //#endfeature

        //#feature ext
        #region ext-detect (animals23): map extension check, settings, shared map-blob reader for the ext-* regions
        // Maps made for the other map editors keep NPC spawners, vehicle spawns, loot / vending profiles, IO wiring, the cargo
        // path, animals and managed deployables in their own map data. Servers usually run a server extension for that (the
        // extension's Harmony mod in HarmonyMods or its Oxide/Carbon extension DLL). When
        // neither is installed, the ext-* regions below do the same from the map data; when one is installed they stay off.
        // Each ext-* region is self-contained (own load/unload, own Harmony id). Console: rustbuild.ext [status|reload].
        private const string ExtWord = "Rust" + "Edit";   // the extension's file names, built from parts
        public const string ExtHarmonyFile = "Harmony." + ExtWord + ".Extension.dll", ExtOxideFile = "Oxide.Ext." + ExtWord + ".dll";

        public class ExtConfig
        {
            [JsonProperty("Mode (0 = only when no server extension is installed, 1 = always, -1 = never)")] public int Mode = 0;
            [JsonProperty("NPC spawners")] public bool Npc = true;   //#only ext-npc
            [JsonProperty("NPC: seconds between thinks per spawner")] public float NpcTick = 2f;   //#only ext-npc
            [JsonProperty("NPC: no respawn while a player is within (m)")] public float NpcBlock = 30f;   //#only ext-npc
            [JsonProperty("NPC: sleep while no player is within (m, 0 = never sleep)")] public float NpcSleep = 140f;   //#only ext-npc
            [JsonProperty("NPC: use the game's loadouts and AI")] public bool NpcRustLoadouts = false;   //#only ext-npc
            [JsonProperty("NPC: Bradley ignores spawner NPCs")] public bool NpcBradleyIgnores = true;   //#only ext-npc
            [JsonProperty("NPC: monument turrets ignore spawner NPCs")] public bool NpcTurretsIgnore = true;   //#only ext-npc
            [JsonProperty("NPC: scientist grenade chance (0-1)")] public float NpcGrenade = 0.25f;   //#only ext-npc
            [JsonProperty("NPC: stop at closed doors and settle on floors (movement hook)")] public bool NpcMoveHook = true;   //#only ext-npc
            [JsonProperty("Animals (respawning animal prefabs)")] public bool Animals = true;   //#only ext-animals
            [JsonProperty("Animals: seconds after death before a respawn")] public float AnimalDelay = 300f;   //#only ext-animals
            [JsonProperty("Animals: no respawn while a player is within (m)")] public float AnimalBlock = 100f;   //#only ext-animals
            [JsonProperty("Animals: also wolves, panthers, tigers, crocodiles, snakes")] public bool AnimalExtra = true;   //#only ext-animals
            [JsonProperty("Vehicles and managed deployables")] public bool Managed = true;   //#only ext-vehicles
            [JsonProperty("Managed: seconds between checks")] public float ManagedRecheck = 720f;   //#only ext-vehicles
            [JsonProperty("Managed: no respawn while a player is within (m)")] public float ManagedBlock = 80f;   //#only ext-vehicles
            [JsonProperty("Managed: deployables cannot be damaged or picked up")] public bool ManagedProtect = true;   //#only ext-vehicles
            [JsonProperty("Loot profiles and loot box respawns")] public bool Loot = true;   //#only ext-loot
            [JsonProperty("Vending profiles")] public bool Vending = true;   //#only ext-vending
            [JsonProperty("Keycard spawners")] public bool Keycards = true;   //#only ext-keycards
            [JsonProperty("Keycard: seconds before a taken item respawns")] public float KeycardRespawn = 1200f;   //#only ext-keycards
            [JsonProperty("IO entities and wires")] public bool Io = true;   //#only ext-io
            [JsonProperty("IO: protect map IO entities (no damage, pickup, looting or rewiring)")] public bool IoProtect = true;   //#only ext-io
            [JsonProperty("IO: monument loot spawn groups use the tuned respawn times")] public bool IoTuneSpawns = true;   //#only ext-io
            [JsonProperty("Cargo path from the map")] public bool CargoPath = true;   //#only ext-cargo-path
            [JsonProperty("APC (Bradley) patrol paths from the map")] public bool Apc = true;   //#only ext-apc
            [JsonProperty("Hack alarm on locked crates")] public bool HackAlarm = true;   //#only ext-extras
            [JsonProperty("CH47 lands on map landing zones (min hover lowered near the target)")] public bool Ch47Landing = true;   //#only ext-extras
            [JsonProperty("Admin chat commands (/showanimalspawns, /showlootspawns, /showvendingspawns, /showentityspawns, /showiowires, /showcargopath)")] public bool AdminChat = true;
        }

        private string extFound;          // null = no extension, else what was found
        private string extStatus = "not loaded yet";
        private ExtConfig Xc => config.Ext ?? (config.Ext = new ExtConfig());
        private bool ExtRuns => Xc.Mode == 1 || (Xc.Mode == 0 && (extFound == null || ExtRe2));
        // A map with the protected data block makes the server extension read only that block. Rust Build (ext32 on) writes
        // all of the map's extension data into it (marker block "rustbuild"): the extension runs everything itself. Maps saved
        // by an older Rust Build have only NPC patrols there: the plugin then runs the older data (IO wires, APC paths, NPC
        // spawners, vehicle spawns, loot / vending profiles, cargo path) the extension skips on such maps.
        private static int extRe2State = -1;   // 0 no block, 1 block without the marker (older Rust Build), 2 complete block
        private static bool ExtRe2 => ExtRe2State == 1;
        private static int ExtRe2State
        {
            get
            {
                if (extRe2State >= 0) return extRe2State;
                int n; bool f;
                var maps = RbMaps(out n, out f);   // spawn30: read once (not known yet: asked again later)
                if (maps == null) return 0;
                int st = 0; foreach (var m in maps) if (m?.name == ExtRe2Block && m.data != null) { st = ExtBlockNames(m.data).Contains("rustbuild") ? 2 : 1; break; }
                extRe2State = st; return st;
            }
        }
        private const string ExtRe2Block = "rust" + "edit";
        // block names of the protected data container (protobuf: field 4 = entries, entry field 1 = name; names are never encrypted)
        public static List<string> ExtBlockNames(byte[] b)
        {
            var r = new List<string>();
            try
            {
                int i = 0;
                while (i < b.Length)
                {
                    ulong key = XVarint(b, ref i); int wt = (int)(key & 7);
                    if (wt == 0) { XVarint(b, ref i); continue; }
                    if (wt == 1) { i += 8; continue; }
                    if (wt == 5) { i += 4; continue; }
                    if (wt != 2) break;
                    int len = (int)XVarint(b, ref i);
                    if ((key >> 3) == 4)
                    {
                        int j = i, end = i + len;
                        while (j < end)
                        {
                            ulong k2 = XVarint(b, ref j); int w2 = (int)(k2 & 7);
                            if (w2 == 0) { XVarint(b, ref j); continue; }
                            if (w2 != 2) break;
                            int l2 = (int)XVarint(b, ref j);
                            if ((k2 >> 3) == 1) { r.Add(Encoding.UTF8.GetString(b, j, l2)); break; }
                            j += l2;
                        }
                    }
                    i += len;
                }
            }
            catch { }
            return r;
        }
        private static ulong XVarint(byte[] b, ref int i) { ulong v = 0; int sh = 0; while (true) { byte x = b[i++]; v |= (ulong)(x & 0x7f) << sh; if ((x & 0x80) == 0) return v; sh += 7; } }

        public static string ExtDetect(string serverDir, IEnumerable<string> loadedAssemblies, Func<string, bool> fileExists)
        {
            string hName = Path.GetFileNameWithoutExtension(ExtHarmonyFile), oName = Path.GetFileNameWithoutExtension(ExtOxideFile);
            foreach (var a in loadedAssemblies)
            {
                if (string.Equals(a, hName, StringComparison.OrdinalIgnoreCase)) return "the server extension's Harmony mod (loaded)";
                if (string.Equals(a, oName, StringComparison.OrdinalIgnoreCase)) return "the server extension for Oxide/Carbon (loaded)";
            }
            var spots = new[]
            {
                new[] { Path.Combine(serverDir, "HarmonyMods", ExtHarmonyFile), "the server extension's Harmony mod (HarmonyMods)" },
                new[] { Path.Combine(serverDir, "RustDedicated_Data", "Managed", ExtOxideFile), "the server extension for Oxide (RustDedicated_Data/Managed)" },
                new[] { Path.Combine(serverDir, "oxide", "extensions", ExtOxideFile), "the server extension for Oxide (oxide/extensions)" },   // Ferrite servers
                new[] { Path.Combine(serverDir, "oxide", ".oxide", ExtOxideFile), "the server extension for Oxide (oxide/.oxide)" },
                new[] { Path.Combine(serverDir, "carbon", "extensions", ExtOxideFile), "the server extension for Carbon (carbon/extensions)" },
            };
            foreach (var s in spots) if (fileExists(s[0])) return s[1];
            return null;
        }

        private void ExtInit23()
        {
            var names = new List<string>();
            try { foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) names.Add(a.GetName().Name); } catch { }
            extFound = ExtDetect(Directory.GetCurrentDirectory(), names, File.Exists);
            if (extFound != null && Xc.Mode != 1) Puts("Server extension found (" + extFound + "): its map features run there, the plugin's ext features stay off");
            if (ExtRuns && Xc.CargoPath) XcpPatch();   // the cargo path is generated while the world is set up: patch early   //#only ext-cargo-path
        }

        private void ExtLoad23()
        {
            if (!ExtRuns) { extStatus = extFound != null ? "off: " + extFound : "off (config Mode = -1)"; return; }
            bool older = extFound != null && Xc.Mode == 0;   // map saved by an older Rust Build: only what the extension skips
            if (older) Puts("This map was saved by an older Rust Build: the plugin runs its IO, APC paths, NPC spawners, vehicles, cargo path and loot / vending profiles (save the map again in Rust Build to have the server extension run them)");
            var parts = new List<string>();
            void Run(bool on, string name, Func<string> load)
            {
                if (!on) { parts.Add(name + ": off"); return; }
                try { parts.Add(name + ": " + load()); }
                catch (Exception ex) { parts.Add(name + ": failed"); PrintError($"ext {name}: {ex}"); }
            }
            Run(Xc.Npc, "NPC spawners", XnLoad);   //#only ext-npc
            Run(Xc.Animals && !older, "animals", XaLoad);   //#only ext-animals
            Run(Xc.Managed, "vehicles + managed", XmLoad);   //#only ext-vehicles
            Run(Xc.Loot, "loot", XlLoad);   //#only ext-loot
            Run(Xc.Vending, "vending", XvLoad);   //#only ext-vending
            Run(Xc.Keycards && !older, "keycards", XkLoad);   //#only ext-keycards
            Run(Xc.Io, "IO", XiLoad);   //#only ext-io
            Run(Xc.CargoPath, "cargo path", XcpLoad);   //#only ext-cargo-path
            Run(Xc.Apc, "APC paths", XapLoad);   //#only ext-apc
            Run((Xc.HackAlarm || Xc.Ch47Landing) && !older, "extras", XeLoad);   //#only ext-extras
            extStatus = string.Join("; ", parts);
            Puts("Map extension features (run by the plugin): " + extStatus);
        }

        private void ExtUnload23()
        {
            var acts = new List<Action>();
            acts.Add(XnUnload);   //#only ext-npc
            acts.Add(XaUnload);   //#only ext-animals
            acts.Add(XmUnload);   //#only ext-vehicles
            acts.Add(XlUnload);   //#only ext-loot
            acts.Add(XvUnload);   //#only ext-vending
            acts.Add(XkUnload);   //#only ext-keycards
            acts.Add(XiUnload);   //#only ext-io
            acts.Add(XcpUnload);   //#only ext-cargo-path
            acts.Add(XapUnload);   //#only ext-apc
            acts.Add(XeUnload);   //#only ext-extras
            foreach (var a in acts)
                try { a(); } catch (Exception ex) { PrintError("ext unload: " + ex.Message); }
        }

        [ConsoleCommand("rustbuild.ext")]
        private void CmdExt(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            string sub = (arg.GetString(0, "status") ?? "status").ToLowerInvariant();
            if (sub == "reload") { ExtUnload23(); ExtLoad23(); }
            string st = "Server extension: " + (extFound ?? "none found") + " | mode " + Xc.Mode + " | " + extStatus;
            var n = new List<string>();
            n.Add($"NPCs alive {XnAlive()}/{xnSlots.Count}");   //#only ext-npc
            n.Add($"animals {XaAlive()}/{xaPoints.Count}");   //#only ext-animals
            n.Add($"managed {xmPoints.Count}");   //#only ext-vehicles
            n.Add($"loot boxes {xlBoxes.Count}, custom loot {xlCustom.Count}");   //#only ext-loot
            n.Add($"vending {xvRuns.Count}");   //#only ext-vending
            n.Add($"keycards {xkRuns.Count}");   //#only ext-keycards
            n.Add($"IO wires {xiWires.Count}");   //#only ext-io
            n.Add($"cargo path {(xcpPath?.Count ?? 0)} nodes");   //#only ext-cargo-path
            n.Add($"APC paths {xapRuns.Count}, Bradleys alive {XapAlive()}");   //#only ext-apc
            if (ExtRuns && n.Count > 0) st += "\n " + string.Join(", ", n);
            arg.ReplyWith(st);
        }

        // The first map blob whose bytes contain `marker` (the XmlSerializer root name), parsed. Reads the map file again when
        // the server dropped the map data after spawning.
        // spawn30: monuments, tunnels, labs … (autospawn) live in asset scenes the server unloads once the world is set up:
        // FindPrefab on them logs "requires asset scene … to be loaded first" (one line per prefab). They hold no spawn groups /
        // vending machines of their own as world prefabs, so they are not looked up.
        private static GameObject RbFindPrefab(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("assets/bundled/prefabs/autospawn/", StringComparison.OrdinalIgnoreCase)) return null;
            try { return GameManager.server.FindPrefab(path); } catch { return null; }
        }

        private static XNodeLite ExtBlob(string marker)
        {
            int n; bool f;
            return ExtBlobFrom(RbMaps(out n, out f), marker);   // spawn30: the map file is read once
        }

        public static XNodeLite ExtBlobFrom(List<MapData> maps, string marker)
        {
            if (maps == null) return null;
            foreach (var m in maps)
            {
                if (m?.data == null || Encoding.ASCII.GetString(m.data).IndexOf(marker, StringComparison.Ordinal) < 0) continue;
                try { var x = XNodeLite.Parse(Encoding.UTF8.GetString(m.data).TrimStart('﻿')); if (x != null && x.Name == marker) return x; }
                catch { }
            }
            return null;
        }

        public static XNodeLite XKid(XNodeLite n, string name) { if (n != null) foreach (var k in n.Kids) if (k.Name == name) return k; return null; }
        public static string XTxt(XNodeLite n, string name) => XKid(n, name)?.Text?.Trim() ?? "";
        public static float XF(XNodeLite n, string name) => (float)Num(XTxt(n, name));
        public static int XI(XNodeLite n, string name) => (int)Num(XTxt(n, name));
        public static bool XB(XNodeLite n, string name) => XTxt(n, name).Equals("true", StringComparison.OrdinalIgnoreCase);
        public static float[] XVec(XNodeLite n) => n == null ? new float[3] : new[] { XF(n, "x"), XF(n, "y"), XF(n, "z") };

        // The world prefab's profile tag (category "a:b:c:TAG"): "" = no tag, null = a 3-part category the extension leaves alone.
        public static string ExtProfileTag(string category)
        {
            if (string.IsNullOrEmpty(category)) return "";
            var a = category.Split(':');
            if (a.Length <= 2) return "";
            if (a.Length <= 3) return null;
            return a[3];
        }

        private static Vector3 V3(float[] v) => new Vector3(v[0], v[1], v[2]);
        private static Vector3 V3(VectorData v) => new Vector3(v.x, v.y, v.z);

        private static bool ExtPlayersNear(Vector3 at, float range, bool sleepersCount)
        {
            var list = Facepunch.Pool.Get<List<BasePlayer>>();
            Vis.Entities(at, range, list, 131072, QueryTriggerInteraction.Ignore);
            bool any = false;
            foreach (var p in list) if (p != null && !p.IsNpc && p.IsAlive() && (sleepersCount ? p.IsConnected : !p.IsSleeping())) { any = true; break; }
            Facepunch.Pool.FreeUnmanaged(ref list);
            return any;
        }

        private static BaseEntity ExtSpawn(string prefab, Vector3 pos, Quaternion rot, bool save)
        {
            var e = GameManager.server.CreateEntity(prefab, pos, rot, true);
            if (e == null) return null;
            e.enableSaving = save;
            e.Spawn();
            return e;
        }

        private static void ExtDraw(BasePlayer player, IEnumerable<KeyValuePair<Vector3, string>> spots, Color c)
        {
            foreach (var s in spots)
            {
                player.SendConsoleCommand("ddraw.sphere", 10f, c, s.Key, 1f);
                player.SendConsoleCommand("ddraw.text", 10f, c, s.Key, "<size=25>" + s.Value + "</size>");
            }
        }

        private static void XFlag(BaseEntity e, BaseEntity.Flags f, bool on) { using (var s = e.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate)) s.Set(f, on); }
        // one game patch; a missing method only turns that part off
        private void ExtPatch(Harmony h, System.Reflection.MethodBase m, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (m == null) { PrintWarning("ext: a game method was not found (this Rust version); that part is off"); return; }
            try { h.Patch(m, prefix: prefix, postfix: postfix); } catch (Exception ex) { PrintWarning($"ext: patch {m.DeclaringType?.Name}.{m.Name} failed: {ex.Message}"); }
        }
        private bool ExtAdminChat(BasePlayer p) => p != null && p.IsAdmin && ExtRuns && Xc.AdminChat;
        #endregion
        //#endfeature

        //#feature ext-npc
        #region ext-npc (animals23): NPC spawners (SerializedNPCData)
        // <SerializedNPCData><npcSpawners><SerializedNPCSpawner><npcType/><respawnMin/><respawnMax/><position/><category/>…
        // npcType 0 Scientist, 1 Peacekeeper, 2 HeavyScientist, 3 JunkpileScientist, 4 Bandit, 5 Murderer, 6 Scarecrow.
        // Each spawner keeps one NPC: spawned 5 s after start, respawned respawnMin..respawnMax seconds after it died once no
        // player is within the block range. Own loadout and tuning per type (health, roam, aim, damage, senses); scientists
        // fight / wander / return home, are leashed (teleported home after 30 s stuck out of sight), take revenge on the player
        // who shot them; murderers / scarecrows use the game's brain. Bradley and monument turrets ignore them (config).
        // An NPC with no player within the sleep range (config, 140 m: the server extension's 40 m zone + 100 m wake distance) of
        // itself and its spawner for 30 s is put to sleep (brain and movement paused) and wakes when one comes near or it is hit.
        // A spawn point's own NPC settings (Rust Build elements, 0 / empty = the type's): rbHealth (health), rbDamageScale (× the
        // damage it deals), rbAimCone (aim cone scale), rbCorpseLoot (a loot profile of the map its corpse is filled from).
        public class XnPoint { public int Type; public int RespawnMin, RespawnMax; public float[] Pos = new float[3]; public string Category = ""; public float Health, Damage, Aim; public string Corpse = ""; }

        public static List<XnPoint> XnParse(XNodeLite root)
        {
            var list = new List<XnPoint>();
            foreach (var s in XKid(root, "npcSpawners")?.Kids ?? new List<XNodeLite>())
                if (s.Name == "SerializedNPCSpawner")
                    list.Add(new XnPoint
                    {
                        Type = XI(s, "npcType"), RespawnMin = XI(s, "respawnMin"), RespawnMax = XI(s, "respawnMax"), Pos = XVec(XKid(s, "position")), Category = XTxt(s, "category"),
                        Health = Math.Max(0f, XF(s, "rbHealth")), Damage = Math.Max(0f, XF(s, "rbDamageScale")), Aim = Math.Max(0f, XF(s, "rbAimCone")), Corpse = XTxt(s, "rbCorpseLoot")
                    });
            return list;
        }

        // health, roam, aim, damage, sense, lose target at
        public static readonly float[][] XnProfiles =
        {
            new[] { 120f, 50f, 0.8f, 0.4f, 40f, 80f }, new[] { 120f, 30f, 0.8f, 0.4f, 30f, 80f }, new[] { 190f, 50f, 0.8f, 0.6f, 30f, 80f },
            new[] { 120f, 50f, 0.8f, 0.4f, 20f, 80f }, new[] { 120f, 50f, 0.8f, 0.4f, 40f, 80f }, new[] { 100f, 30f, 1f, 0.4f, 20f, 40f },
            new[] { 60f, 30f, 1f, 0.4f, 20f, 40f },
        };
        private static readonly string[] XnPrefabs =
        {
            "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_roamtethered.prefab",
            "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_peacekeeper.prefab",
            "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_heavy.prefab",
            "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_junkpile_pistol.prefab",
            "assets/rust.ai/agents/npcplayer/humannpc/banditguard/npc_bandit_guard.prefab",
            "assets/prefabs/npc/scarecrow/scarecrow.prefab",
            "assets/prefabs/npc/scarecrow/scarecrow.prefab",
        };
        private const string XnFresh = "assets/rust.ai/agents/npcplayer/humannpc/scientist/scientistnpc_full_lr300.prefab";
        public static string[] XnLoadout(int type, System.Random r)
        {   // wear | belt items (first = weapon), attachment
            string Any(params string[] a) => a[r.Next(a.Length)];
            switch (type)
            {
                case 0: return new[] { "hazmatsuit_scientist", Any("rifle.lr300", "rifle.ak", "pistol.m92"), "weapon.mod.flashlight" };
                case 1: return new[] { "hazmatsuit_scientist_peacekeeper", "rifle.m39", "weapon.mod.flashlight" };
                case 2: return new[] { "scientistsuit_heavy", Any("lmg.m249", "shotgun.spas12", "rifle.lr300"), "weapon.mod.flashlight" };
                case 3: return new[] { "hazmatsuit_scientist", "pistol.m92", "weapon.mod.flashlight" };
                case 4: return new[] { "attire.banditguard", "rifle.semiauto", "weapon.mod.flashlight" };
                case 5: return new[] { "scarecrow.suit|jacket", "chainsaw", "" };
                case 6: return new[] { "halloween.mummysuit", Any("pitchfork", "sickle", "bone.clubsickle"), "" };
            }
            return new[] { "", "", "" };
        }

        private class XnSlot
        {
            public XnPoint P; public Vector3 Home; public BasePlayer Npc; public BaseEntity Target;
            public bool Waiting = true, Rooted = true, InRevenge, Homing, Asleep; public float RespawnAt, Roam = 30f, StuckSince, QuietSince; public Vector3 StuckCheck;
            public float SavedAim, SavedLose, SavedReach;
        }

        private readonly List<XnSlot> xnSlots = new List<XnSlot>();
        private static readonly Dictionary<BaseEntity, object> xnOwned = new Dictionary<BaseEntity, object>();
        private static RustBuildHelper xnOwner;
        private Timer xnTimer; private float xnBudget, xnWake; private int xnCursor; private Harmony xnHarmony;
        private readonly System.Random xnRnd = new System.Random();
        private int XnAlive() { int n = 0; foreach (var s in xnSlots) if (s.Npc != null && !s.Npc.IsDestroyed) n++; return n; }
        private static bool XnOwns(BaseEntity e) => e != null && xnOwned.ContainsKey(e);

        private string XnLoad()
        {
            XnUnload();
            var pts = XnParse(ExtBlob("SerializedNPCData"));
            if (pts.Count == 0) return "none in map";
            foreach (var p in pts) if (p.Type >= 0 && p.Type < XnPrefabs.Length) xnSlots.Add(new XnSlot { P = p, Home = V3(p.Pos) });
            xnCorpse = XlParse(ExtBlob("SerializedLootableContainerData"));   //#only ext-loot
            xnOwner = this; xnWake = Time.time + 5f;
            xnTimer = timer.Every(0.2f, XnTick);
            try
            {
                xnHarmony = new Harmony("rustbuildhelper.ext.npc");
                ExtPatch(xnHarmony, AccessTools.Method(typeof(BradleyAPC), "VisibilityTest", new[] { typeof(BaseEntity) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XnBradleyPrefix)));
                ExtPatch(xnHarmony, AccessTools.Method(typeof(AutoTurret), "SetTarget", new[] { typeof(BaseCombatEntity) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XnTurretPrefix)));
                ExtPatch(xnHarmony, AccessTools.Method(typeof(BasePlayer), "OnAttacked", new[] { typeof(HitInfo) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XnHurtPrefix)));
                if (Xc.NpcMoveHook)
                {
                    System.Reflection.MethodInfo mv = null;
                    foreach (var m in AccessTools.GetDeclaredMethods(typeof(BaseNavigator)))
                    {
                        var ps = m.GetParameters();
                        if (m.IsStatic || m.ReturnType != typeof(void) || ps.Length != 2 || ps[0].ParameterType != typeof(Vector3) || ps[1].ParameterType != typeof(float)) continue;
                        if (m.Name == "UpdatePositionAndRotation" || mv == null) mv = m;
                    }
                    if (mv != null) ExtPatch(xnHarmony, mv, prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XnMovePrefix)), postfix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XnMovePostfix)));
                }
            }
            catch (Exception ex) { PrintWarning("NPC spawners: game patches unavailable: " + ex.Message); }
            return xnSlots.Count + " spawner(s)";
        }

        private void XnUnload()
        {
            xnTimer?.Destroy(); xnTimer = null;
            xnHarmony?.UnpatchAll("rustbuildhelper.ext.npc"); xnHarmony = null;
            foreach (var s in xnSlots) if (s.Npc != null && !s.Npc.IsDestroyed) s.Npc.Kill();
            xnSlots.Clear(); xnOwned.Clear(); xnBudget = 0f; xnCursor = 0;
        }

        private void XnTick()
        {
            if (xnSlots.Count == 0 || Time.time < xnWake) return;
            xnBudget = Mathf.Min(xnBudget + xnSlots.Count * 0.2f / Mathf.Max(0.1f, Xc.NpcTick), xnSlots.Count);
            while (xnBudget >= 1f)
            {
                xnBudget -= 1f;
                var s = xnSlots[xnCursor]; xnCursor = (xnCursor + 1) % xnSlots.Count;
                try { XnThink(s); } catch (Exception ex) { PrintError("NPC update: " + ex.Message); }
            }
        }

        private bool XnRustBrain(XnSlot s) => Xc.NpcRustLoadouts || s.P.Type == 5 || s.P.Type == 6;
        private static BaseNavigator XnNav(BaseEntity e) => (e as HumanNPC)?.Brain?.Navigator ?? (e as ScarecrowNPC)?.Brain?.Navigator;

        private void XnThink(XnSlot s)
        {
            var npc = s.Npc;
            if (npc == null || npc.IsDestroyed || npc.IsDead())
            {
                if (npc != null) { xnOwned.Remove(npc); s.Npc = null; }
                if (s.Waiting == false) { s.Waiting = true; s.RespawnAt = Time.time + URandom.Range(s.P.RespawnMin, s.P.RespawnMax); }
                if (Time.time < s.RespawnAt || ExtPlayersNear(s.Home, Xc.NpcBlock, true)) return;
                if (XnSpawn(s)) s.Waiting = false;
                return;
            }
            xnOwned[npc] = s;
            if (XnSleeps(s, npc)) return;
            XnSettleIdle(npc);
            XnKeepClose(s, npc);
            if (XnRustBrain(s)) { if (npc is ScarecrowNPC sc) XnBrawl(s, sc); return; }
            if (npc is ScientistNPC sci) XnFight(s, sci);
        }

        // true while the NPC sleeps
        private bool XnSleeps(XnSlot s, BasePlayer npc)
        {
            float range = Xc.NpcSleep;
            if (range <= 0f) { if (s.Asleep) XnSleep(s, npc, false); return false; }
            bool near = false; Vector3 a = s.Home, b = npc.ServerPosition; float r2 = range * range;
            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p == null || p.IsNpc || !p.IsConnected) continue;
                var q = p.transform.position;
                if ((q - a).sqrMagnitude <= r2 || (q - b).sqrMagnitude <= r2) { near = true; break; }
            }
            if (near) { s.QuietSince = 0f; if (s.Asleep) XnSleep(s, npc, false); return false; }
            if (s.Asleep) return true;
            if (s.QuietSince <= 0f) { s.QuietSince = Time.time; return false; }
            if (Time.time - s.QuietSince < 30f || s.Target != null || s.InRevenge) return false;
            XnSleep(s, npc, true);
            return s.Asleep;
        }

        private static void XnSleep(XnSlot s, BasePlayer npc, bool sleep)
        {
            var brain = (npc as HumanNPC)?.Brain as BaseAIBrain ?? (npc as ScarecrowNPC)?.Brain as BaseAIBrain;
            var z = brain as IAISleepable;
            if (z == null) { s.Asleep = false; return; }
            try { if (sleep) z.SleepAI(); else z.WakeAI(); s.Asleep = sleep; s.QuietSince = 0f; } catch { s.Asleep = false; }
        }

        private bool XnSpawn(XnSlot s)
        {
            bool rust = XnRustBrain(s);
            var e = GameManager.server.CreateEntity(rust ? XnPrefabs[s.P.Type] : XnFresh, s.Home, Quaternion.identity, true) as BasePlayer;
            if (e == null) return false;
            e.enableSaving = false;
            if (!rust && e is ScientistNPC sn)
            {
                sn.userID = (ulong)URandom.Range(0, 10000000); sn.UserIDString = sn.userID.ToString();
                sn.displayName = "[NPC]" + Facepunch.RandomUsernames.Get(sn.userID);
                sn.startHealth = s.P.Health > 0f ? s.P.Health : 120f;
            }
            e.Spawn();
            s.Npc = e; s.Target = null; s.Homing = false; s.StuckSince = 0f; s.InRevenge = false; s.Rooted = true; s.Asleep = false; s.QuietSince = 0f;
            xnOwned[e] = s;
            XnProbe(s);
            if (s.Rooted) timer.Once(3f, () => XnProbe(s));
            var pr = XnProfiles[s.P.Type];
            float hp = s.P.Health > 0f ? s.P.Health : pr[0], dmg = pr[3] * (s.P.Damage > 0f ? s.P.Damage : 1f);   // the spawn point's own settings first
            e.InitializeHealth(hp, hp);
            s.Roam = pr[1];
            if (e is ScientistNPC sci && sci.Brain != null)
            {
                sci.aimConeScale = s.P.Aim > 0f ? s.P.Aim : pr[2]; sci.damageScale = dmg; XnTune(sci.Brain, pr);
                if (!Xc.NpcRustLoadouts) { sci.inventory.Strip(); XnDress(sci, s.P.Type); }
            }
            else if (e is ScarecrowNPC sc && sc.Brain != null)
            {
                sc.damageScale = dmg; XnTune(sc.Brain, pr);
                sc.inventory.Strip(); XnDress(sc, s.P.Type);
            }
            return true;
        }

        //#feature ext-loot
        // corpse loot: the corpse of an NPC whose spawn point names a loot profile of the map is filled from it (the game's own
        // loot is skipped); a profile the map does not have leaves the game's loot
        private List<XlProfile> xnCorpse;
        private object OnCorpsePopulate(BasePlayer npc, NPCPlayerCorpse corpse)
        {
            object o;
            if (npc == null || corpse == null || !xnOwned.TryGetValue(npc, out o)) return null;
            var s = o as XnSlot;
            if (s == null || string.IsNullOrEmpty(s.P.Corpse) || corpse.containers == null || corpse.containers.Length == 0 || corpse.containers[0] == null) return null;
            var prof = xnCorpse?.Find(x => x.Name == s.P.Corpse);
            if (prof == null) return null;
            XlFill(corpse.containers[0], prof);
            return corpse;
        }
        //#endfeature

        private static void XnTune(BaseAIBrain brain, float[] pr)
        {
            brain.CheckLOS = true; brain.IgnoreSafeZonePlayers = true; brain.SenseRange = pr[4]; brain.MemoryDuration = 1f; brain.TargetLostRange = pr[5]; brain.AttackRangeMultiplier = 1f;
        }

        private void XnProbe(XnSlot s)
        {
            if (!s.Rooted || s.Npc == null || s.Npc.IsDestroyed) return;
            var nav = s.Npc.GetComponent<BaseNavigator>();
            if (nav != null && nav.GetNearestNavmeshPosition(s.Npc.transform.position, out _, 8f)) s.Rooted = false;
        }

        private void XnDress(BasePlayer npc, int type)
        {
            var lo = XnLoadout(type, xnRnd);
            foreach (var w in lo[0].Split('|')) { var it = ItemManager.CreateByName(w, 1, 0UL); if (it != null && !it.MoveToContainer(npc.inventory.containerWear)) it.Remove(); }
            var weapon = ItemManager.CreateByName(lo[1], 1, 0UL);
            if (weapon == null) return;
            if (!weapon.MoveToContainer(npc.inventory.containerBelt)) { weapon.Remove(); return; }
            if (lo[2].Length > 0 && weapon.contents != null && weapon.GetHeldEntity() is BaseProjectile)
            {
                var a = ItemManager.CreateByName(lo[2], 1, 0UL);
                if (a != null && !a.MoveToContainer(weapon.contents)) weapon.contents.itemList.Add(a);
            }
            if (type == 0 && xnRnd.NextDouble() < Xc.NpcGrenade) { var g = ItemManager.CreateByName("grenade.f1", 1, 0UL); if (g != null && !g.MoveToContainer(npc.inventory.containerBelt)) g.Remove(); }
            timer.Once(2f, () => { if (npc != null && !npc.IsDestroyed && weapon != null) npc.UpdateActiveItem(weapon.uid); });
            timer.Once(4f, () => { if (npc != null && !npc.IsDestroyed && npc.GetHeldEntity() is Chainsaw cs) { XFlag(cs, BaseEntity.Flags.On, true); cs.SendNetworkUpdateImmediate(); } });
        }

        private void XnFight(XnSlot s, ScientistNPC sci)
        {
            var brain = sci.Brain; if (brain == null) return;
            var gun = sci.GetGun();
            if (gun != null && gun.primaryMagazine.contents < 1) sci.AttemptReload();
            if (s.Target == null && brain.Senses != null) s.Target = brain.Senses.GetNearestTarget(brain.SenseRange);
            if (s.Target == null) { XnWander(s); return; }
            if (Vector3.Distance(s.Target.transform.position, sci.transform.position) > brain.SenseRange)
            {
                if (!s.InRevenge) { s.Target = null; brain.Events.Memory.Entity.Set(sci, 0); }
                XnGoTo(brain.Navigator, s.Home, BaseNavigator.NavigationSpeed.Fast);
                return;
            }
            if (!s.InRevenge) brain.Events.Memory.Entity.Set(s.Target, 0);
            XnGoTo(brain.Navigator, s.Target.transform.position, BaseNavigator.NavigationSpeed.Normal);
            if (s.Target is BasePlayer bp && !bp.IsNpc && bp.IsAlive()) { var it = sci.FindThrownWeapon(); if (it != null) sci.TryUseThrownWeapon(it, s.Target, 0f); }
        }

        private void XnBrawl(XnSlot s, ScarecrowNPC sc)
        {
            var brain = sc.Brain; if (brain == null) return;
            if (s.Target == null && brain.Senses != null) s.Target = brain.Senses.GetNearestTarget(brain.SenseRange);
            if (s.Target == null) { XnWander(s); return; }
            float d = Vector3.Distance(s.Target.transform.position, sc.transform.position);
            if (d >= brain.SenseRange)
            {
                brain.Events.Memory.Entity.Set(sc, 0); XnWake(brain.Navigator);
                brain.Navigator.SetDestination(s.Home, BaseNavigator.NavigationSpeed.Normal); s.Target = null; return;
            }
            brain.Events.Memory.Entity.Set(s.Target, 0);
            if (!sc.IsTargetInRange(s.Target, out _)) return;
            var melee = sc.GetHeldEntity() as BaseMelee;
            if (melee == null || melee.HasAttackCooldown() || d > melee.maxDistance) return;
            var bp = s.Target.ToPlayer();
            if (bp != null && sc.MeleeAttack()) { bp.Hurt(melee.TotalDamage() * sc.damageScale, Rust.DamageType.Slash, sc); melee.StartAttackCooldown(melee.attackSpacing); }
        }

        private void XnWander(XnSlot s)
        {
            var nav = XnNav(s.Npc);
            if (nav == null || nav.Moving || s.Rooted || s.Homing) return;
            XnWake(nav);
            for (int i = 0; i < 5; i++)
            {
                var c = URandom.insideUnitCircle * (s.Roam / 2f);
                if (nav.GetNearestNavmeshPosition(s.Home + new Vector3(c.x, 0f, c.y), out var p, 4f) && nav.SetDestination(p, BaseNavigator.NavigationSpeed.Slow)) return;
            }
        }

        private void XnKeepClose(XnSlot s, BasePlayer npc)
        {
            var nav = XnNav(npc); var pos = npc.ServerPosition;
            if (nav == null || s.Rooted || s.Target != null || Vector3.Distance(pos, s.Home) <= Mathf.Max(s.Roam, 20f)) { s.Homing = false; s.StuckSince = 0f; return; }
            if (!s.Homing || s.StuckSince <= 0f || Vector3.Distance(pos, s.StuckCheck) > 3f) { s.Homing = true; s.StuckSince = Time.time; s.StuckCheck = pos; }
            Vector3 home = nav.GetNearestNavmeshPosition(s.Home, out var hp, 4f) ? hp : s.Home;
            if (Time.time - s.StuckSince > 30f)
            {
                if (ExtPlayersNear(pos, Xc.NpcBlock, true) || ExtPlayersNear(s.Home, Xc.NpcBlock, true)) return;
                nav.Stop(); npc.ServerPosition = home; nav.Agent?.Warp(home); XnSettle(npc); npc.SendNetworkUpdateImmediate();
                s.Homing = false; s.StuckSince = 0f;
                return;
            }
            XnGoTo(nav, home, BaseNavigator.NavigationSpeed.Normal);
        }

        private static void XnGoTo(BaseNavigator nav, Vector3 spot, BaseNavigator.NavigationSpeed speed) { if (nav == null || nav.Moving) return; XnWake(nav); nav.SetDestination(spot, speed); }
        private static void XnWake(BaseNavigator nav) { if (nav.Agent != null && !nav.Agent.isOnNavMesh) nav.SetNavMeshEnabled(true); }

        private static void XnSettleIdle(BaseEntity npc)
        {
            var nav = XnNav(npc); if (nav == null || nav.Moving) return;
            float y = npc.ServerPosition.y; XnSettle(npc);
            if (Mathf.Abs(npc.ServerPosition.y - y) > 0.001f) npc.SendNetworkUpdate();
        }

        private static void XnSettle(BaseEntity npc)
        {
            var p = npc.ServerPosition;
            if (!Physics.Raycast(p + Vector3.up * 0.25f, Vector3.down, out var hit, 1.25f, 10551553, QueryTriggerInteraction.Ignore)) return;
            if (hit.point.y > p.y + 0.02f) return;
            float y = hit.point.y - 0.04f;
            if (y < p.y - 0.02f) npc.ServerPosition = new Vector3(p.x, y, p.z);
        }

        private static bool XnBradleyPrefix(BaseEntity __0) => xnOwner == null || !xnOwner.Xc.NpcBradleyIgnores || !(__0 is NPCPlayer) || !XnOwns(__0);
        private static bool XnTurretPrefix(AutoTurret __instance, BaseCombatEntity __0) => xnOwner == null || !xnOwner.Xc.NpcTurretsIgnore || __instance.OwnerID != 0UL || !XnOwns(__0);

        private static void XnHurtPrefix(BasePlayer __instance, HitInfo __0)
        {
            try
            {
                if (xnOwner == null || xnOwner.Xc.NpcRustLoadouts) return;
                var att = __0?.InitiatorPlayer;
                if (att == null || att.IsNpc || !att.IsConnected || !xnOwned.TryGetValue(__instance, out var o)) return;
                var s = (XnSlot)o;
                if (s.Asleep) XnSleep(s, __instance, false);   // hit from beyond the sleep range
                if (__instance is ScarecrowNPC sc) { sc.Brain?.Navigator?.SetDestination(att.transform.position, BaseNavigator.NavigationSpeed.Fast); return; }
                if (__instance is ScientistNPC sci && sci.Brain != null) xnOwner.XnRevenge(s, sci, att);
            }
            catch { }
        }

        private void XnRevenge(XnSlot s, ScientistNPC sci, BasePlayer att)
        {
            var mem = sci.Brain.Senses.Memory;
            mem.Targets.Clear(); mem.Players.Clear(); mem.Threats.Clear();
            mem.Targets.Add(att); mem.Players.Add(att); mem.Threats.Add(att);
            if (s.InRevenge) return;
            s.SavedAim = sci.aimConeScale; s.SavedLose = sci.Brain.TargetLostRange; s.SavedReach = sci.Brain.AttackRangeMultiplier;
            sci.aimConeScale = 0.5f; sci.Brain.TargetLostRange = 800f; sci.Brain.AttackRangeMultiplier = 10f;
            sci.Brain.Events.Memory.Entity.Set(att, 0);
            s.InRevenge = true;
            timer.Once(8f, () =>
            {
                s.InRevenge = false;
                var n = s.Npc as ScientistNPC; if (n == null || n.IsDestroyed || n.Brain == null) return;
                n.aimConeScale = s.SavedAim; n.Brain.TargetLostRange = s.SavedLose; n.Brain.AttackRangeMultiplier = s.SavedReach;
                var m = n.Brain.Senses.Memory; m.Targets.Clear(); m.Players.Clear(); m.Threats.Clear();
            });
        }

        private static readonly RaycastHit[] xnHits = new RaycastHit[16];
        private static bool XnMovePrefix(BaseNavigator __instance, Vector3 __0)
        {
            try
            {
                if (__instance.CurrentNavigationType == BaseNavigator.NavigationType.None) return true;
                var e = __instance.BaseEntity; if (!XnOwns(e)) return true;
                var from = e.ServerPosition + Vector3.up; var dir = __0 + Vector3.up - from; float len = dir.magnitude;
                if (len < 0.001f) return true;
                int n = Physics.SphereCastNonAlloc(from, 0.3f, dir / len, xnHits, len + 0.5f, 2162945, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++)
                {
                    var door = xnHits[i].collider != null ? xnHits[i].collider.GetComponentInParent<Door>() : null;
                    if (door != null && !door.IsOpen() && !door.IsNpcOpenable) { __instance.Stop(); return false; }
                }
            }
            catch { }
            return true;
        }
        private static void XnMovePostfix(BaseNavigator __instance)
        {
            try
            {
                var t = __instance.CurrentNavigationType;
                if (t != BaseNavigator.NavigationType.NavMesh && t != BaseNavigator.NavigationType.None) return;
                if (XnOwns(__instance.BaseEntity)) XnSettle(__instance.BaseEntity);
            }
            catch { }
        }
        #endregion
        //#endfeature

        //#feature ext-animals
        #region ext-animals (animals23): respawning animal prefabs placed in the map
        // An animal prefab placed as a world prefab (category not of exactly 3 ':' parts) is spawned by the plugin (not saved)
        // and spawned again at the same spot `AnimalDelay` s after it died, retried every 30 s while a player is within
        // `AnimalBlock` m. The game's own copy from the world spawn is removed. Ids: bear, polar bear, stag, boar, chicken,
        // the old wolf (as the server extension), plus wolf2, panther, tiger, crocodile, snake (config AnimalExtra).
        public static readonly uint[] XaIds = { 749308997, 1799741974, 1378621008, 502341109, 2144238755, 152398164 };
        public static readonly uint[] XaExtraIds = { 2288788453, 711690240, 3242487723, 43745372, 711144264 };

        public class XaPoint { public uint Id; public Vector3 Pos; public Quaternion Rot; public BaseEntity Live; public float NotBefore, NextTry; }
        private readonly List<XaPoint> xaPoints = new List<XaPoint>();
        private Timer xaTimer;
        private int XaAlive() { int n = 0; foreach (var p in xaPoints) if (p.Live != null && !p.Live.IsDestroyed) n++; return n; }

        public static bool XaIsAnimal(uint id, bool extra) => Array.IndexOf(XaIds, id) >= 0 || (extra && Array.IndexOf(XaExtraIds, id) >= 0);

        private string XaLoad()
        {
            XaUnload();
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
                if (XaIsAnimal(pd.id, Xc.AnimalExtra) && ExtProfileTag(pd.category) != null)
                    xaPoints.Add(new XaPoint { Id = pd.id, Pos = V3(pd.position), Rot = Quaternion.Euler(V3(pd.rotation)) });
            if (xaPoints.Count == 0) return "none in map";
            // the world spawn's own copies (any of that animal within 20 m that is not ours) go
            var ours = new HashSet<uint>(); foreach (var p in xaPoints) ours.Add(p.Id);
            int removed = 0;
            foreach (var bn in new List<BaseNetworkable>(BaseNetworkable.serverEntities))
            {
                var e = bn as BaseEntity; if (e == null || e.IsDestroyed || !ours.Contains(e.prefabID)) continue;
                foreach (var p in xaPoints) if (p.Id == e.prefabID && (e.transform.position - p.Pos).sqrMagnitude < 400f) { e.Kill(); removed++; break; }
            }
            foreach (var p in xaPoints) XaSpawn(p);
            xaTimer = timer.Every(5f, XaTick);
            return $"{xaPoints.Count} spawn point(s), {removed} world copies replaced";
        }

        private void XaUnload()
        {
            xaTimer?.Destroy(); xaTimer = null;
            foreach (var p in xaPoints) if (p.Live != null && !p.Live.IsDestroyed) p.Live.Kill();
            xaPoints.Clear();
        }

        private void XaSpawn(XaPoint p)
        {
            string path = StringPool.Get(p.Id);
            if (string.IsNullOrEmpty(path)) return;
            p.Live = ExtSpawn(path, p.Pos, p.Rot, false);
            p.NotBefore = Time.time + Mathf.Max(0f, Xc.AnimalDelay);
        }

        private void XaTick()
        {
            float now = Time.time;
            foreach (var p in xaPoints)
            {
                if (p.Live != null && !p.Live.IsDestroyed && !(p.Live is BaseCombatEntity c && c.IsDead())) continue;
                if (p.Live != null) { p.Live = null; p.NotBefore = Mathf.Max(p.NotBefore, now + Mathf.Max(0f, Xc.AnimalDelay)); p.NextTry = 0f; }
                if (now < p.NotBefore || now < p.NextTry) continue;
                if (ExtPlayersNear(p.Pos, Xc.AnimalBlock, false)) { p.NextTry = now + 30f; continue; }
                XaSpawn(p);
            }
        }

        [ChatCommand("showanimalspawns")]
        private void ChatAnimalSpawns(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            var l = new List<KeyValuePair<Vector3, string>>(); foreach (var a in xaPoints) l.Add(new KeyValuePair<Vector3, string>(a.Pos, Path.GetFileNameWithoutExtension(StringPool.Get(a.Id) ?? "?")));
            ExtDraw(p, l, Color.white); p.ChatMessage("Showing animal spawn points.");
        }
        #endregion
        //#endfeature

        //#feature ext-vehicles
        #region ext-vehicles (animals23): vehicle spawns (SerializedVehicleData) and managed deployables
        // <SerializedVehicleData><vehicles><PrefabData><category/><id/><position/><rotation/><scale/>… plus every world prefab
        // on the managed list (doors, signs, deployables, collectables, junk piles, train wagons, …). Every `ManagedRecheck` s
        // (and at start) each point is checked: vehicles / CH47 within 8 m (boogie boards 4 m), the rest at the exact spot; a
        // missing one is spawned again when no player is within `ManagedBlock` m (a vehicle the plugin spawned that is still
        // out somewhere is not doubled; cassette recorders, coaling towers, signs and garage doors are never respawned).
        // Kept ones: map skin (category "…skinid=N"), paddling pools filled, +5 health per check, no pickup; deployables
        // cannot be damaged, vehicles take no decay; garage doors link to a door controller within 5 m (hidden); door
        // controllers within 30 m of a coaling tower drive the tower; a CH47 placed as a vehicle gets no map marker.
        private static readonly HashSet<string> XmManaged = new HashSet<string>
        {
            "assets/prefabs/building/wall.window.bars/wall.window.bars.metal.prefab", "assets/prefabs/misc/xmas/neon_sign/sign.neon.xl.prefab",
            "assets/prefabs/misc/xmas/neon_sign/sign.neon.xl.animated.prefab", "assets/prefabs/misc/xmas/neon_sign/sign.neon.125x215.prefab",
            "assets/prefabs/misc/xmas/neon_sign/sign.neon.125x215.animated.prefab", "assets/prefabs/misc/xmas/neon_sign/sign.neon.125x125.prefab",
            "assets/prefabs/misc/summer_dlc/photoframe/photoframe.landscape.prefab",
            "assets/prefabs/misc/summer_dlc/photoframe/photoframe.large.prefab",
            "assets/prefabs/misc/summer_dlc/photoframe/photoframe.portrait.prefab", "assets/prefabs/deployable/signs/sign.small.wood.prefab",
            "assets/prefabs/deployable/signs/sign.post.town.prefab", "assets/prefabs/deployable/signs/sign.post.single.prefab",
            "assets/prefabs/deployable/signs/sign.post.double.prefab", "assets/prefabs/deployable/signs/sign.pole.banner.large.prefab",
            "assets/prefabs/deployable/signs/sign.hanging.banner.large.prefab", "assets/prefabs/deployable/signs/sign.hanging.ornate.prefab",
            "assets/prefabs/deployable/signs/sign.hanging.prefab", "assets/prefabs/deployable/signs/sign.huge.wood.prefab",
            "assets/prefabs/deployable/signs/sign.large.wood.prefab", "assets/prefabs/deployable/signs/sign.medium.wood.prefab",
            "assets/prefabs/deployable/signs/sign.pictureframe.landscape.prefab",
            "assets/prefabs/deployable/signs/sign.pictureframe.portrait.prefab", "assets/prefabs/deployable/signs/sign.pictureframe.tall.prefab",
            "assets/prefabs/deployable/signs/sign.pictureframe.xl.prefab", "assets/prefabs/deployable/signs/sign.pictureframe.xxl.prefab",
            "assets/prefabs/building/wall.window.embrasure/shutter.metal.embrasure.a.prefab",
            "assets/prefabs/building/wall.window.embrasure/shutter.metal.embrasure.b.prefab",
            "assets/prefabs/building/wall.window.shutter/shutter.wood.a.prefab",
            "assets/prefabs/building/floor.ladder.hatch/floor.ladder.hatch.prefab",
            "assets/prefabs/building/floor.triangle.ladder.hatch/floor.triangle.ladder.hatch.prefab",
            "assets/scenes/prefabs/trainyard/coaling_tower_mechanism.entity.prefab",
            "assets/content/vehicles/train/trainwagonunloadable.entity.prefab",
            "assets/content/vehicles/train/trainwagonunloadablefuel.entity.prefab",
            "assets/content/vehicles/train/trainwagonunloadableloot.entity.prefab", "assets/prefabs/tools/spraycan/sprays/spray.decal.prefab",
            "assets/prefabs/building/wall.frame.cell/wall.frame.cell.gate.prefab", "assets/prefabs/building/wall.frame.cell/wall.frame.cell.prefab",
            "assets/prefabs/building/wall.frame.fence/wall.frame.fence.gate.prefab",
            "assets/prefabs/building/wall.frame.shopfront/wall.frame.shopfront.prefab",
            "assets/content/building/parts/static/wall.frame.shopfront_static.prefab",
            "assets/content/building/parts/static/wall.frame.shopfront.door_static.prefab",
            "assets/prefabs/building/wall.frame.shopfront/wall.frame.shopfront.metal.prefab",
            "assets/prefabs/building/wall.frame.netting/wall.frame.netting.prefab",
            "assets/prefabs/building/wall.frame.fence/wall.frame.fence.prefab", "assets/content/vehicles/train/trainwagonb.entity.prefab",
            "assets/content/vehicles/train/trainwagona.entity.prefab", "assets/content/vehicles/train/trainwagonc.entity.prefab",
            "assets/content/vehicles/train/_basetrainwagon.entity.prefab", "assets/content/vehicles/train/trainwagond.entity.prefab",
            "assets/content/vehicles/workcart/workcart_aboveground.entity.prefab",
            "assets/content/vehicles/workcart/workcart_aboveground2.entity.prefab", "assets/content/vehicles/workcart/workcart.entity.prefab",
            "assets/content/structures/carshredder/carshredder.entity.prefab",
            "assets/content/structures/arctic_base_modules/door.hinged.arctic.garage.prefab",
            "assets/prefabs/building/wall.frame.garagedoor/wall.frame.garagedoor.prefab",
            "assets/bundled/prefabs/static/door.hinged.bunker.door.prefab", "assets/bundled/prefabs/static/door.hinged.bunker_hatch.prefab",
            "assets/bundled/prefabs/static/door.hinged.cargo_ship.prefab", "assets/bundled/prefabs/static/door.hinged.elevator_door.prefab",
            "assets/bundled/prefabs/static/door.hinged.garage_a.prefab", "assets/bundled/prefabs/static/door.hinged.industrial_a_a.prefab",
            "assets/bundled/prefabs/static/door.hinged.industrial_a_b.prefab", "assets/bundled/prefabs/static/door.hinged.industrial_a_c.prefab",
            "assets/bundled/prefabs/static/door.hinged.industrial_a_d.prefab", "assets/bundled/prefabs/static/door.hinged.industrial_a_e.prefab",
            "assets/bundled/prefabs/static/door.hinged.industrial_a_f.prefab", "assets/bundled/prefabs/static/door.hinged.industrial_a_g.prefab",
            "assets/bundled/prefabs/static/door.hinged.industrial_a_h.prefab", "assets/bundled/prefabs/static/door.hinged.security.blue.prefab",
            "assets/bundled/prefabs/static/door.hinged.security.green.prefab", "assets/bundled/prefabs/static/door.hinged.security.red.prefab",
            "assets/bundled/prefabs/static/door.hinged.underwater_labs.public.prefab",
            "assets/bundled/prefabs/static/door.hinged.underwater_labs.security.prefab", "assets/bundled/prefabs/static/door.hinged.vent.prefab",
            "assets/bundled/prefabs/static/door.hinged.wood.static.prefab",
            "assets/prefabs/building/gates.external.high/gates.external.high.wood/gates.external.high.wood.prefab",
            "assets/prefabs/building/wall.external.high.wood/wall.external.high.wood.prefab",
            "assets/prefabs/building/gates.external.high/gates.external.high.stone/gates.external.high.stone.prefab",
            "assets/prefabs/building/wall.external.high.stone/wall.external.high.stone.prefab",
            "assets/prefabs/misc/easter/painted eggs/collectableegg.prefab", "assets/content/vehicles/crane_magnet/magnetcrane.entity.prefab",
            "assets/prefabs/building/door.double.hinged/door.double.hinged.toptier.prefab",
            "assets/prefabs/building/door.double.hinged/door.double.hinged.wood.prefab",
            "assets/prefabs/building/door.hinged/door.hinged.metal.prefab", "assets/prefabs/building/door.hinged/door.hinged.toptier.prefab",
            "assets/prefabs/building/door.hinged/door.hinged.wood.prefab",
            "assets/prefabs/misc/permstore/factorydoor/door.hinged.industrial.d.prefab",
            "assets/prefabs/misc/twitch/industrialdoora/door.hinged.industrial.a.prefab",
            "assets/content/vehicles/attackhelicopter/attackhelicopter.entity.prefab",
            "assets/content/vehicles/scrap heli carrier/scraptransporthelicopter.prefab",
            "assets/content/vehicles/minicopter/minicopter.entity.prefab", "assets/content/vehicles/submarine/submarineduo.entity.prefab",
            "assets/content/vehicles/submarine/submarinesolo.entity.prefab", "assets/content/vehicles/boats/tugboat/tugboat.prefab",
            "assets/content/vehicles/boats/rhib/rhib.prefab", "assets/content/vehicles/boats/rowboat/rowboat.prefab",
            "assets/content/vehicles/boats/kayak/kayak.prefab", "assets/content/vehicles/snowmobiles/tomahasnowmobile.prefab",
            "assets/content/vehicles/snowmobiles/snowmobile.prefab", "assets/rust.ai/nextai/testridablehorse.prefab",
            "assets/prefabs/deployable/barricades/barricade.wood.prefab", "assets/prefabs/deployable/barricades/barricade.woodwire.prefab",
            "assets/prefabs/deployable/barricades/barricade.stone.prefab", "assets/prefabs/deployable/barricades/barricade.sandbags.prefab",
            "assets/prefabs/deployable/barricades/barricade.metal.prefab", "assets/prefabs/deployable/barricades/barricade.concrete.prefab",
            "assets/prefabs/deployable/tier 1 workbench/workbench1.deployed.prefab",
            "assets/prefabs/deployable/tier 2 workbench/workbench2.deployed.prefab",
            "assets/prefabs/deployable/tier 3 workbench/workbench3.deployed.prefab", "assets/prefabs/deployable/bbq/bbq.deployed.prefab",
            "assets/prefabs/deployable/table/table.deployed.prefab", "assets/prefabs/deployable/bed/bed_deployed.prefab",
            "assets/prefabs/deployable/survivalfishtrap/survivalfishtrap.deployed.prefab", "assets/prefabs/deployable/chair/chair.deployed.prefab",
            "assets/prefabs/deployable/computerstation/computerstation.deployed.prefab",
            "assets/prefabs/deployable/door barricades/door_barricade_a.prefab",
            "assets/prefabs/deployable/door barricades/door_barricade_a_large.prefab", "assets/prefabs/deployable/dropbox/dropbox.deployed.prefab",
            "assets/prefabs/deployable/fireplace/fireplace.deployed.prefab",
            "assets/prefabs/deployable/frankensteintable/frankensteintable.deployed.prefab",
            "assets/prefabs/deployable/fridge/fridge.deployed.prefab", "assets/prefabs/deployable/furnace.large/furnace.large.prefab",
            "assets/prefabs/deployable/furnace/furnace.prefab", "assets/prefabs/deployable/hitch & trough/hitchtrough.deployed.prefab",
            "assets/prefabs/deployable/lantern/lantern.deployed.prefab", "assets/prefabs/voiceaudio/soundlight/soundlight.deployed.prefab",
            "assets/prefabs/voiceaudio/microphonestand/microphonestand.deployed.prefab",
            "assets/prefabs/voiceaudio/laserlight/laserlight.deployed.prefab",
            "assets/prefabs/voiceaudio/hornspeaker/connectedspeaker.deployed.prefab", "assets/prefabs/npc/flame turret/flameturret.deployed.prefab",
            "assets/prefabs/deployable/rug/rug.deployed.prefab", "assets/prefabs/deployable/research table/researchtable_deployed.prefab",
            "assets/prefabs/deployable/secretlab chair/secretlabchair.deployed.prefab",
            "assets/prefabs/deployable/single shot trap/guntrap.deployed.prefab",
            "assets/prefabs/deployable/sleeping bag/sleepingbag_leather_deployed.prefab", "assets/prefabs/deployable/sofa/sofa.deployed.prefab",
            "assets/prefabs/deployable/spinner_wheel/spinner.wheel.deployed.prefab",
            "assets/prefabs/deployable/tool cupboard/cupboard.tool.deployed.prefab",
            "assets/prefabs/deployable/tuna can wall lamp/tunalight.deployed.prefab",
            "assets/prefabs/deployable/waterpurifier/waterpurifier.deployed.prefab", "assets/prefabs/deployable/woodenbox/woodbox_deployed.prefab",
            "assets/prefabs/instruments/drumkit/drumkit.deployed.prefab", "assets/prefabs/deployable/mailbox/mailbox.deployed.prefab",
            "assets/prefabs/deployable/mixingtable/mixingtable.deployed.prefab", "assets/prefabs/deployable/planters/planter.small.deployed.prefab",
            "assets/prefabs/deployable/planters/planter.large.deployed.prefab",
            "assets/prefabs/deployable/oil refinery/refinery_small_deployed.prefab", "assets/prefabs/deployable/sofa/sofa.pattern.deployed.prefab",
            "assets/prefabs/deployable/repair bench/repairbench_deployed.prefab", "assets/prefabs/deployable/locker/locker.deployed.prefab",
            "assets/prefabs/deployable/small stash/small_stash_deployed.prefab", "assets/prefabs/instruments/xylophone/xylophone.deployed.prefab",
            "assets/prefabs/misc/chinesenewyear/chineselantern/chineselantern.deployed.prefab",
            "assets/prefabs/misc/chinesenewyear/dragondoorknocker/dragondoorknocker.deployed.prefab",
            "assets/prefabs/misc/chinesenewyear/newyeargong/newyeargong.deployed.prefab",
            "assets/prefabs/misc/chinesenewyear/sky_lantern/skylantern.deployed.prefab",
            "assets/prefabs/misc/chinesenewyear/throwablefirecrackers/firecrackers.deployed.prefab",
            "assets/prefabs/misc/easter/door_wreath/easter_door_wreath_deployed.prefab",
            "assets/prefabs/misc/easter/faberge_egg_a/rustigeegg_a.deployed.prefab",
            "assets/prefabs/misc/easter/faberge_egg_b/rustigeegg_b.deployed.prefab",
            "assets/prefabs/misc/easter/faberge_egg_c/rustigeegg_c.deployed.prefab",
            "assets/prefabs/misc/easter/faberge_egg_d/rustigeegg_d.deployed.prefab",
            "assets/prefabs/misc/easter/faberge_egg_e/rustigeegg_e.deployed.prefab",
            "assets/prefabs/misc/halloween/cursed_cauldron/cursedcauldron.deployed.prefab",
            "assets/prefabs/voiceaudio/discofloor/discofloor.deployed.prefab",
            "assets/prefabs/voiceaudio/discofloor/skins/discofloor.largetiles.deployed.prefab",
            "assets/prefabs/tools/flareold/flare.deployed.prefab", "assets/prefabs/voiceaudio/cassetterecorder/cassetterecorder.deployed.prefab",
            "assets/prefabs/misc/halloween/candies/collectablecandy.prefab", "assets/prefabs/misc/xmas/xmastree/xmas_tree_a.deployed.prefab",
            "assets/prefabs/misc/xmas/xmastree/xmas_tree.deployed.prefab", "assets/prefabs/misc/xmas/wreath/christmas_door_wreath_deployed.prefab",
            "assets/prefabs/misc/xmas/windowgarland/windowgarland.deployed.prefab",
            "assets/prefabs/misc/xmas/stockings/stocking_large_deployed.prefab", "assets/prefabs/misc/xmas/stockings/stocking_small_deployed.prefab",
            "assets/prefabs/misc/xmas/snowman/snowman.deployed.prefab",
            "assets/prefabs/misc/halloween/trophy skulls/skins/skulltrophy.jar.deployed.prefab",
            "assets/prefabs/misc/halloween/skull_door_knocker/skull_door_knocker.deployed.prefab",
            "assets/prefabs/misc/halloween/skull spikes/skullspikes.deployed.prefab",
            "assets/prefabs/misc/halloween/skull spikes/skins/skullspikes.pumpkin.deployed.prefab",
            "assets/prefabs/misc/halloween/scarecrow/scarecrow.deployed.prefab",
            "assets/prefabs/misc/halloween/skull spikes/skins/skullspikes.candles.deployed.prefab",
            "assets/prefabs/misc/halloween/deployablegravestone/gravestone.wood.deployed.prefab",
            "assets/prefabs/misc/halloween/deployablegravestone/gravestone.stone.deployed.prefab",
            "assets/content/structures/excavator/prefabs/diesel_collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/sulfur-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/wood/wood-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/stone-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-black/berry-black-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/metal-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-blue/berry-blue-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-green/berry-green-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/halloween/halloween-wood-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-red/berry-red-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-white/berry-white-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/halloween/halloween-sulfur-collectible.prefab",
            "assets/bundled/prefabs/autospawn/collectable/berry-yellow/berry-yellow-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/corn/corn-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/halloween/halloween-stone-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/hemp/hemp-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/mushrooms/mushroom-cluster-5.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/halloween/halloween-metal-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/mushrooms/mushroom-cluster-6.prefab",
            "assets/bundled/prefabs/autospawn/collectable/stone/halloween/halloween-bone-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/potato/potato-collectable.prefab",
            "assets/bundled/prefabs/autospawn/collectable/pumpkin/pumpkin-collectable.prefab", "assets/prefabs/misc/xmas/sled/sled.deployed.prefab",
            "assets/prefabs/misc/halloween/trophy skulls/skins/skulltrophy.jar2.deployed.prefab",
            "assets/prefabs/misc/halloween/trophy skulls/skins/skulltrophy.table.deployed.prefab",
            "assets/prefabs/misc/xmas/sled/skins/sled.deployed.xmas.prefab",
            "assets/prefabs/misc/xmas/poweredlights/xmas.advanced.lights.deployed.prefab", "assets/prefabs/misc/xmas/pookie/pookie_deployed.prefab",
            "assets/prefabs/misc/halloween/trophy skulls/skulltrophy.deployed.prefab",
            "assets/prefabs/misc/xmas/giant_candy_cane/giantcandycane.deployed.prefab",
            "assets/prefabs/misc/xmas/lollipop_bundle/giantlollipops.deployed.prefab",
            "assets/prefabs/misc/xmas/double_doorgarland/double_doorgarland.deployed.prefab",
            "assets/prefabs/misc/xmas/advent_calendar/advendcalendar.deployed.prefab",
            "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab",
            "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/abovegroundpool/abovegroundpool.deployed.prefab",
            "assets/prefabs/misc/twitch/hobobarrel/hobobarrel.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/paddling_pool/paddlingpool.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/inner_tube/skins/innertube.unicorn.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/inner_tube/skins/innertube.horse.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/inner_tube/innertube.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/boogie_board/boogieboard.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/beach_towel/beachtowel.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/beach_chair/beachtable.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/beach_chair/beachparasol.deployed.prefab",
            "assets/prefabs/misc/summer_dlc/beach_chair/beachchair.deployed.prefab", "assets/prefabs/misc/junkpile/junkpile_a.prefab",
            "assets/prefabs/misc/junkpile/junkpile_b.prefab", "assets/prefabs/misc/junkpile/junkpile_c.prefab",
            "assets/prefabs/misc/junkpile/junkpile_d.prefab", "assets/prefabs/misc/junkpile/junkpile_e.prefab",
            "assets/prefabs/misc/junkpile/junkpile_f.prefab", "assets/prefabs/misc/junkpile/junkpile_g.prefab",
            "assets/prefabs/misc/junkpile/junkpile_h.prefab", "assets/prefabs/misc/junkpile/junkpile_i.prefab",
            "assets/prefabs/misc/junkpile/junkpile_j.prefab", "assets/prefabs/misc/junkpile_water/junkpile_water_c.prefab",
            "assets/prefabs/misc/junkpile_water/junkpile_water_b.prefab", "assets/prefabs/misc/junkpile_water/junkpile_water_a.prefab"
        };

        public class XmPoint { public uint Id; public string Path; public Vector3 Pos; public Vector3 Rot; public string Category = ""; public bool Vehicle; public BaseEntity Spawned; }
        private readonly List<XmPoint> xmPoints = new List<XmPoint>();
        private static readonly HashSet<Vector3> xmSpots = new HashSet<Vector3>();
        private static readonly List<Vector3> xmVehicleSpots = new List<Vector3>();
        private static readonly List<BaseEntity> xmCoaling = new List<BaseEntity>();
        private static readonly HashSet<BaseEntity> xmKept = new HashSet<BaseEntity>();   // entities the checks found / spawned (only these are protected)
        private static bool xmProtect;
        private Timer xmTimer, xmPassTimer; private Harmony xmHarmony; private bool xmFirstDone; private int xmCursor = -1;
        private Dictionary<long, List<BaseEntity>> xmIndex;

        public static List<float[]> XmParseVehicles(XNodeLite root, out List<uint> ids, out List<string> cats)
        {   // x y z rx ry rz per vehicle
            var list = new List<float[]>(); ids = new List<uint>(); cats = new List<string>();
            foreach (var v in XKid(root, "vehicles")?.Kids ?? new List<XNodeLite>())
            {
                if (v.Name != "PrefabData") continue;
                var p = XVec(XKid(v, "position")); var r = XVec(XKid(v, "rotation"));
                list.Add(new[] { p[0], p[1], p[2], r[0], r[1], r[2] }); ids.Add((uint)Num(XTxt(v, "id"))); cats.Add(XTxt(v, "category"));
            }
            return list;
        }

        // doors, signs and deployables of the map: a door in a frame made of static models has no support the game knows, it fell at
        // the first stability check and came back only with the first managed pass, after its lock, skin and door controller had
        // looked for it (the server extension keeps them standing the same way). Prefab id → positions, read when first asked.
        private readonly Dictionary<uint, HashSet<long>> xmPlaced = new Dictionary<uint, HashSet<long>>();
        private static long XmPlacedKey(float x, float y, float z) => ((long)Mathf.RoundToInt(x * 10f) & 0x1fffff) << 42 | ((long)Mathf.RoundToInt(y * 10f) & 0x1fffff) << 21 | ((long)Mathf.RoundToInt(z * 10f) & 0x1fffff);
        private bool XmMapPlaced(BaseEntity e)
        {
            if (e.OwnerID != 0 || !XmManaged.Contains(e.PrefabName ?? "")) return false;
            HashSet<long> at;
            if (!xmPlaced.TryGetValue(e.prefabID, out at))
            {
                var list = RbPrefabs();
                if (list == null || list.Count == 0) return false;   // asked again
                xmPlaced[e.prefabID] = at = new HashSet<long>();
                foreach (var pd in list) if (pd.id == e.prefabID) at.Add(XmPlacedKey(pd.position.x, pd.position.y, pd.position.z));
            }
            var p = e.transform.position;
            return at.Contains(XmPlacedKey(p.x, p.y, p.z));
        }

        private string XmLoad()
        {
            XmUnload();
            int veh = 0;
            var vroot = ExtBlob("SerializedVehicleData");
            if (vroot != null)
            {
                var vs = XmParseVehicles(vroot, out var ids, out var cats);
                for (int i = 0; i < vs.Count; i++)
                {
                    var path = StringPool.Get(ids[i]);
                    xmPoints.Add(new XmPoint { Id = ids[i], Path = path, Pos = new Vector3(vs[i][0], vs[i][1], vs[i][2]), Rot = new Vector3(vs[i][3], vs[i][4], vs[i][5]), Category = cats[i], Vehicle = true });
                    xmVehicleSpots.Add(new Vector3(vs[i][0], vs[i][1], vs[i][2]));
                    veh++;
                }
            }
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
            {
                string path = StringPool.Get(pd.id);
                if (path == null || !XmManaged.Contains(path)) continue;
                bool v = XmIsVehiclePath(path);
                xmPoints.Add(new XmPoint { Id = pd.id, Path = path, Pos = V3(pd.position), Rot = V3(pd.rotation), Category = pd.category ?? "", Vehicle = v });
                if (v) veh++;
            }
            foreach (var p in xmPoints) xmSpots.Add(p.Pos);
            xmProtect = Xc.ManagedProtect;
            try
            {
                xmHarmony = new Harmony("rustbuildhelper.ext.managed");
                ExtPatch(xmHarmony, AccessTools.Method(typeof(BaseCombatEntity), "Hurt", new[] { typeof(HitInfo) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XmHurtPrefix)));
                ExtPatch(xmHarmony, AccessTools.Method(typeof(BaseCombatEntity), "CanCompletePickup", new[] { typeof(BasePlayer) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XmPickupPrefix)));
                ExtPatch(xmHarmony, AccessTools.Method(typeof(BaseNetworkable), "Kill", new[] { typeof(BaseNetworkable.DestroyMode), typeof(bool) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XmKillPrefix)));
                ExtPatch(xmHarmony, AccessTools.Method(typeof(DoorManipulator), "DoAction"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XmCoalingPrefix)));
                ExtPatch(xmHarmony, AccessTools.Method(typeof(CH47Helicopter), "CreateMapMarker"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XmCh47MarkerPrefix)));
            }
            catch (Exception ex) { PrintWarning("Managed deployables: game patches unavailable: " + ex.Message); }
            if (xmPoints.Count == 0) return "none in map";
            XmStartPass();
            xmTimer = timer.Every(Mathf.Max(30f, Xc.ManagedRecheck), XmStartPass);
            return $"{veh} vehicle(s), {xmPoints.Count - veh} deployable(s)";
        }

        private void XmUnload()
        {
            xmTimer?.Destroy(); xmTimer = null; xmPassTimer?.Destroy(); xmPassTimer = null;
            xmHarmony?.UnpatchAll("rustbuildhelper.ext.managed"); xmHarmony = null;
            xmPoints.Clear(); xmSpots.Clear(); xmKept.Clear(); xmVehicleSpots.Clear(); xmCoaling.Clear(); xmFirstDone = false; xmCursor = -1; xmIndex = null;
        }

        public static bool XmIsVehiclePath(string path) => path != null && (path.Contains("vehicles") || path.Contains("ch47.entity"));
        //#endfeature
        //#feature ext-vehicles ext-io
        private static long XmKey(Vector3 v) => ((long)Mathf.RoundToInt(v.x * 10f) * 73856093L) ^ ((long)Mathf.RoundToInt(v.y * 10f) * 19349663L) ^ ((long)Mathf.RoundToInt(v.z * 10f) * 83492791L);
        //#endfeature
        //#feature ext-vehicles

        private void XmStartPass()
        {
            if (xmCursor >= 0) return;   // a pass is still running
            xmIndex = new Dictionary<long, List<BaseEntity>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var e = bn as BaseEntity; if (e == null || e.IsDestroyed) continue;
                long k = XmKey(e.transform.position);
                if (!xmIndex.TryGetValue(k, out var l)) xmIndex[k] = l = new List<BaseEntity>();
                l.Add(e);
            }
            xmCursor = 0;
            xmPassTimer?.Destroy();
            xmPassTimer = timer.Every(0.25f, XmPassStep);
        }

        private void XmPassStep()
        {
            for (int n = 0; n < 40 && xmCursor >= 0 && xmCursor < xmPoints.Count; n++, xmCursor++)
                try { XmCheck(xmPoints[xmCursor]); } catch (Exception ex) { PrintError("managed check: " + ex.Message); }
            if (xmCursor >= xmPoints.Count) { xmCursor = -1; xmFirstDone = true; xmIndex = null; xmPassTimer?.Destroy(); xmPassTimer = null; }
        }

        private BaseEntity XmAtSpot(Vector3 spot, uint id)
        {
            if (xmIndex != null && xmIndex.TryGetValue(XmKey(spot), out var l))
                foreach (var e in l) if (e != null && !e.IsDestroyed && (id == 0 || e.prefabID == id) && (e.transform.position - spot).sqrMagnitude < 0.0025f) return e;
            return null;
        }

        private static BaseEntity XmNearby(Vector3 spot, float r, uint id)
        {
            var list = Facepunch.Pool.Get<List<BaseEntity>>();
            Vis.Entities(spot, r, list, -1, QueryTriggerInteraction.Collide);
            BaseEntity hit = null;
            foreach (var e in list) if (e != null && !e.IsDestroyed && e.prefabID == id) { hit = e; break; }
            Facepunch.Pool.FreeUnmanaged(ref list);
            return hit;
        }

        private void XmCheck(XmPoint p)
        {
            string t = p.Path; bool respawn = true; BaseEntity e;
            if (t == null) e = XmAtSpot(p.Pos, p.Id);
            else if (t.Contains("coaling_tower_mechanism")) { respawn = false; e = null; if (!xmFirstDone) { e = XmAtSpot(p.Pos, p.Id); if (e != null) xmCoaling.Add(e); } }
            else if (t.Contains("door.hinged.arctic.garage")) { respawn = false; e = null; if (!xmFirstDone && XmAtSpot(p.Pos, p.Id) is Door d) XmLinkDoor(d, 5f, false); if (!xmFirstDone) return; }
            else if (t.Contains("sign.")) { respawn = false; e = xmFirstDone ? null : XmAtSpot(p.Pos, p.Id); }
            else if (t.Contains("vehicles") || t.Contains("ch47.entity")) e = XmNearby(p.Pos, 8f, p.Id);
            else if (t.Contains("boogieboard.deployed")) e = XmNearby(p.Pos, 4f, p.Id);
            else e = XmAtSpot(p.Pos, p.Id);
            if (e == null)
            {
                if (t != null && t.Contains("cassetterecorder")) return;
                if (ExtPlayersNear(p.Pos, Xc.ManagedBlock, false)) return;
                if (!respawn || (p.Spawned != null && !p.Spawned.IsDestroyed)) return;
                e = XmRespawn(p);
            }
            if (e != null) XmMaintain(e, p);
        }

        private BaseEntity XmRespawn(XmPoint p)
        {
            if (p.Path == null) return null;
            var e = GameManager.server.CreateEntity(p.Path, p.Pos, Quaternion.Euler(p.Rot), true);
            if (e == null) return null;
            e.Spawn();
            if (e is StabilityEntity st) st.grounded = true;
            var gw = e.GetComponent<GroundWatch>(); if (gw != null) UObject.Destroy(gw);
            if (XmIsVehiclePath(e.PrefabName)) p.Spawned = e;
            if (e is Door door) { door.canTakeLock = false; timer.Once(5f, () => { if (door != null && !door.IsDestroyed) XmLinkDoor(door, 2f, true); }); }
            return e;
        }

        private static void XmMaintain(BaseEntity e, XmPoint p)
        {
            xmKept.Add(e);
            XmMapSkin(e, p.Category);
            if (e is PaddlingPool pool && !pool.HasFlag(BaseEntity.Flags.Reserved11))
            {
                var water = ItemManager.CreateByItemID(-1779180711, 2000, 0UL);
                if (water != null && water.MoveToContainer(pool.inventory)) { XFlag(pool, BaseEntity.Flags.Reserved4, true); XFlag(pool, BaseEntity.Flags.Reserved11, true); }
            }
            var c = e as BaseCombatEntity; if (c == null) return;
            if (!XmIsVehiclePath(c.PrefabName)) XFlag(c, BaseEntity.Flags.Placeholder, true);
            c.pickup.enabled = false;
            if (c.Health() < c.MaxHealth()) c.health = Mathf.Min(c.health + 5f, c.MaxHealth());
        }

        public static ulong XmSkinOf(string category)
        {
            if (category == null || !category.Contains("skinid=")) return 0;
            var a = category.Split(new[] { "skinid=" }, StringSplitOptions.None);
            return a.Length >= 2 && ulong.TryParse(a[1].Split(':')[0], out var s) ? s : 0;
        }

        private static void XmMapSkin(BaseEntity e, string category)
        {
            if (e.skinID != 0UL) return;
            ulong s = XmSkinOf(category); if (s == 0) return;
            e.skinID = s; e.SendNetworkUpdateImmediate();
            if (e is SprayCanSpray_Decal) XFlag(e, BaseEntity.Flags.Placeholder, true);
        }

        private static void XmLinkDoor(Door door, float range, bool lockIt)
        {
            if (door.HasFlag(BaseEntity.Flags.Reserved8)) return;
            var list = new List<DoorManipulator>();
            Vis.Entities(door.transform.position, range, list, -1, QueryTriggerInteraction.Collide);
            if (list.Count == 0) return;
            list[0].SetTargetDoor(door);
            list[0].limitNetworking = true;
            if (lockIt) XFlag(door, BaseEntity.Flags.Locked, true);
            XFlag(door, BaseEntity.Flags.Reserved8, true);
        }

        private static bool XmHurtPrefix(BaseCombatEntity __instance, HitInfo __0)
        {
            try
            {
                if (!xmProtect || __instance == null || !xmKept.Contains(__instance)) return true;
                if (__0 == null) return true;
                return __0.damageTypes.GetMajorityDamageType() != Rust.DamageType.Decay && !__instance.HasFlag(BaseEntity.Flags.Placeholder);
            }
            catch { return true; }
        }
        private static bool XmPickupPrefix(BaseCombatEntity __instance, BasePlayer __0)
        {
            try
            {
                if (!xmProtect || __instance == null || !XmManaged.Contains(__instance.PrefabName)) return true;
                if (__0 != null && __0.IsAdmin && __0.IsGod() && __0.IsFlying) return true;
                return !xmSpots.Contains(__instance.transform.position);
            }
            catch { return true; }
        }
        private static bool XmKillPrefix(BaseNetworkable __instance)
        {
            try
            {
                if (!xmProtect) return true;
                if (__instance is SprayCanSpray_Decal sd) return !sd.HasFlag(BaseEntity.Flags.Placeholder) || !xmSpots.Contains(sd.transform.position);
                if (__instance is Signage sg) return !sg.HasFlag(BaseEntity.Flags.Placeholder) || !xmSpots.Contains(sg.transform.position);
            }
            catch { }
            return true;
        }
        private static bool XmCoalingPrefix(DoorManipulator __instance)
        {
            try
            {
                foreach (var t in xmCoaling)
                    if (t != null && Vector3.Distance(t.transform.position, __instance.transform.position) <= 30f) { XFlag(t, BaseEntity.Flags.Reserved1, __instance.IsPowered()); return false; }
            }
            catch { }
            return true;
        }
        private static bool XmCh47MarkerPrefix(CH47Helicopter __instance)
        {
            try { if (__instance != null) foreach (var v in xmVehicleSpots) if (__instance.transform.position == v) return false; } catch { }
            return true;
        }

        [ChatCommand("showentityspawns")]
        private void ChatEntitySpawns(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            var l = new List<KeyValuePair<Vector3, string>>(); foreach (var m in xmPoints) l.Add(new KeyValuePair<Vector3, string>(m.Pos, Path.GetFileName(m.Path ?? "?")));
            ExtDraw(p, l, Color.white); p.ChatMessage("Showing managed entity spawn points.");
        }
        #endregion
        //#endfeature

        //#feature ext-loot
        #region ext-loot (animals23): loot profiles (SerializedLootableContainerData) and loot box respawns
        // <SerializedLootableContainerData><entities><LootableContainerData><filename/><items><LootableItemData><shortname/>
        // <minimum/><maximum/><blueprint/>…</items><respawnRateMin/Max (min)/><refreshRateMin/Max (min)/><spawnAmountMin/Max/>.
        // A world prefab whose category is "a:b:c:PROFILE" uses that profile: its container is emptied and filled with
        // spawnAmount random distinct items (min..max each, blueprints as blueprints), refilled every refreshRate minutes.
        // Loot boxes on the list (barrels, crates, dm boxes, …) placed in the map respawn at their spot respawnRate minutes
        // (profile) or the built-in minutes after they are gone; the plugin's boxes are not saved (fresh ones each start).
        public class XlItem { public string Shortname = ""; public int Min = 1, Max = 1; public bool Bp; public string X = ""; }   // X: loot49 item details
        public class XlProfile { public string Name = ""; public List<XlItem> Items = new List<XlItem>(); public int RespawnMin = 1, RespawnMax = 1, RefreshMin = 1, RefreshMax = 1, AmountMin = 1, AmountMax = 1; }
        public struct XlBoxDef { public string Prefab; public int Min, Max; public XlBoxDef(string p, int a, int b) { Prefab = p; Min = a; Max = b; } }
        private static readonly XlBoxDef[] XlBoxDefs =
        {
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm tier1 lootbox.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm tier2 lootbox.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm tier3 lootbox.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm res.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm food.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm construction tools.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm construction resources.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm medical.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm ammo.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/radtown/dmloot/dm c4.prefab", 4, 8),
            new XlBoxDef("assets/bundled/prefabs/autospawn/resource/loot/loot-barrel-1.prefab", 15, 15),
            new XlBoxDef("assets/bundled/prefabs/autospawn/resource/loot/loot-barrel-2.prefab", 15, 15),
            new XlBoxDef("assets/bundled/prefabs/autospawn/resource/loot/trash-pile-1.prefab", 15, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_basic.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_elite.prefab", 45, 45),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_mine.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_normal.prefab", 35, 40),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_normal_2.prefab", 30, 30),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_normal_2_food.prefab", 15, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_normal_2_medical.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_underwater_advanced.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/crate_underwater_basic.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/foodbox.prefab", 15, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/loot_barrel_1.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/loot_barrel_2.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/loot_component_test.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/minecart.prefab", 20, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/oil_barrel.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/vehicle_parts.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_ammunition.prefab", 25, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_elite.prefab", 25, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_food_1.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_food_2.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_fuel.prefab", 20, 25),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_medical.prefab", 10, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_normal.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/crate_normal_2.prefab", 15, 20),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/tech_parts_1.prefab", 10, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/tech_parts_2.prefab", 10, 15),
            new XlBoxDef("assets/bundled/prefabs/radtown/underwater_labs/vehicle_parts.prefab", 10, 15),
            new XlBoxDef("assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate.prefab", 45, 45),
            new XlBoxDef("assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate_oilrig.prefab", 45, 45),
            new XlBoxDef("assets/prefabs/misc/xmas/giftbox/giftbox_loot.prefab", 10, 15),
        };

        public static List<XlProfile> XlParse(XNodeLite root)
        {
            var list = new List<XlProfile>();
            foreach (var e in XKid(root, "entities")?.Kids ?? new List<XNodeLite>())
            {
                if (e.Name != "LootableContainerData") continue;
                var p = new XlProfile
                {
                    Name = XTxt(e, "filename"), RespawnMin = XI(e, "respawnRateMin"), RespawnMax = XI(e, "respawnRateMax"), RefreshMin = XI(e, "refreshRateMin"), RefreshMax = XI(e, "refreshRateMax"),
                    AmountMin = XI(e, "spawnAmountMin"), AmountMax = XI(e, "spawnAmountMax")
                };
                foreach (var i in XKid(e, "items")?.Kids ?? new List<XNodeLite>())
                    if (i.Name == "LootableItemData") p.Items.Add(new XlItem { Shortname = XTxt(i, "shortname"), Min = XI(i, "minimum"), Max = XI(i, "maximum"), Bp = XB(i, "blueprint"), X = XTxt(i, "rbItem") });
                list.Add(p);
            }
            return list;
        }

        // the items one fill gives: `amount` distinct entries picked at random, each min..max-1 (Random.Range int, at least 1)
        public static List<KeyValuePair<XlItem, int>> XlRoll(XlProfile p, System.Random r)
        {
            var res = new List<KeyValuePair<XlItem, int>>();
            int amount = p.AmountMax > p.AmountMin ? r.Next(p.AmountMin, p.AmountMax) : p.AmountMin;
            var pool = new List<XlItem>(p.Items);
            for (int k = 0; k < amount && pool.Count > 0; k++)
            {
                var it = pool[r.Next(pool.Count)]; pool.Remove(it);
                int n = it.Max > it.Min ? r.Next(it.Min, it.Max) : it.Min;
                res.Add(new KeyValuePair<XlItem, int>(it, Math.Max(1, n)));
            }
            return res;
        }

        public class XlBox { public string Prefab; public Vector3 Spot; public Quaternion Rot; public int Min, Max; public XlProfile Profile; public BaseEntity Live; public float RespawnAt = -1f; }
        public class XlCustom { public Vector3 Spot; public XlProfile Profile; public LootContainer Live; }
        private readonly List<XlBox> xlBoxes = new List<XlBox>();
        private readonly List<XlCustom> xlCustom = new List<XlCustom>();
        private Timer xlTimer; private readonly System.Random xlRnd = new System.Random();

        private string XlLoad()
        {
            XlUnload();
            var profiles = XlParse(ExtBlob("SerializedLootableContainerData"));
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
            {
                string path = StringPool.Get(pd.id); if (path == null) continue;
                string tag = ExtProfileTag(pd.category);
                XlProfile prof = null;
                if (!string.IsNullOrEmpty(tag)) prof = profiles.Find(x => x.Name == tag);
                var spot = V3(pd.position);
                int bi = Array.FindIndex(XlBoxDefs, b => b.Prefab == path);
                if (bi >= 0)
                    xlBoxes.Add(new XlBox { Prefab = path, Spot = spot, Rot = Quaternion.Euler(V3(pd.rotation)), Min = prof != null ? prof.RespawnMin : XlBoxDefs[bi].Min, Max = prof != null ? prof.RespawnMax : XlBoxDefs[bi].Max, Profile = prof });
                else if (prof != null) xlCustom.Add(new XlCustom { Spot = spot, Profile = prof });
            }
            foreach (var b in xlBoxes) LxClaim(b.Prefab, b.Spot, ref b.Min, ref b.Max);   // loot49: the map's respawn timers   //#only items
            LxHook("loot", XlRespawned);   // loot49: refill a profile container the respawn timer put back   //#only items
            if (xlBoxes.Count == 0 && xlCustom.Count == 0) return profiles.Count + " profile(s), nothing uses them";
            // old boxes at the spots (world spawn / save) go, fresh unsaved ones come. spawn30: with the server extension loaded
            // (it tracks the map's boxes and respawns killed ones) the boxes stay and are refilled, else they came twice.
            foreach (var b in xlBoxes)
            {
                if (extFound != null && XlAdopt(b)) continue;
                var list = new List<BaseEntity>(); Vis.Entities(b.Spot, 1f, list, -1, QueryTriggerInteraction.Collide);
                foreach (var e in list) if (e != null && !e.IsDestroyed && e.PrefabName == b.Prefab) e.Kill();
                XlSpawnBox(b);
            }
            foreach (var c in xlCustom)
            {
                var list = new List<LootContainer>(); Vis.Entities(c.Spot, 0.5f, list, -1, QueryTriggerInteraction.Collide);
                if (list.Count > 0) { c.Live = list[0]; XlRefill(c.Live, c.Profile); }
            }
            xlTimer = timer.Every(5f, XlTick);
            return $"{profiles.Count} profile(s), {xlBoxes.Count} loot box spawner(s), {xlCustom.Count} other container(s)";
        }

        private void XlUnload()
        {
            xlTimer?.Destroy(); xlTimer = null;
            xlBoxes.Clear(); xlCustom.Clear();
        }

        private bool XlAdopt(XlBox b)
        {
            var list = new List<BaseEntity>(); Vis.Entities(b.Spot, 1f, list, -1, QueryTriggerInteraction.Collide);
            foreach (var e in list)
            {
                if (e == null || e.IsDestroyed || e.PrefabName != b.Prefab) continue;
                bool used = false; foreach (var o in xlBoxes) if (o != b && o.Live == e) { used = true; break; }
                if (used) continue;
                b.Live = e; b.RespawnAt = -1f;
                if (b.Profile != null && e is LootContainer lc) XlRefill(lc, b.Profile);
                return true;
            }
            return false;
        }

        private void XlSpawnBox(XlBox b)
        {
            b.Live = ExtSpawn(b.Prefab, b.Spot, b.Rot, false);
            b.RespawnAt = -1f;
            if (b.Profile != null && b.Live is LootContainer lc) XlRefill(lc, b.Profile);
        }

        private void XlTick()
        {
            float now = Time.time;
            foreach (var b in xlBoxes)
            {
                if (b.Live != null && !b.Live.IsDestroyed) continue;
                if (XlAdopt(b)) continue;   // spawn30: someone else (the server extension, a crate event) put one back already
                if (b.RespawnAt < 0f) { b.RespawnAt = now + Mathf.Clamp(URandom.Range(b.Min, b.Max) * 60f, 60f, 2.1e9f); continue; }
                if (now >= b.RespawnAt) XlSpawnBox(b);
            }
        }

        private void XlRefill(LootContainer c, XlProfile p)
        {
            if (c == null || c.IsDestroyed) return;
            for (int i = 0; i < 100 && c.inventory?.itemList != null && c.inventory.itemList.Count > 0; i++) { var it = c.inventory.itemList[0]; it.RemoveFromContainer(); it.Remove(); }
            if (p == null) return;
            float next = Mathf.Clamp(URandom.Range(p.RefreshMin, p.RefreshMax) * 60, 60, int.MaxValue);
            timer.Once(next, () => XlRefill(c, p));
            var roll = XlRoll(p, xlRnd);
            c.inventory.ServerInitialize(null, Math.Max(roll.Count, 1));
            c.inventory.GiveUID();
            foreach (var kv in roll) XlCreate(kv.Key, kv.Value)?.MoveToContainer(c.inventory);
        }

        // one profile item (a blueprint, or the item with its details)
        private Item XlCreate(XlItem it, int n)
        {
            Item item;
            if (it.Bp)
            {
                item = ItemManager.CreateByName("blueprintbase", n, 0UL);
                var def = ItemManager.FindItemDefinition(it.Shortname);
                if (item != null) item.blueprintTarget = def != null ? def.itemid : 0;
            }
            else item = ItemManager.CreateByName(it.Shortname, n, 0UL);
            if (!it.Bp) LxApply(item, it.X);   // loot49: item details   //#only items
            return item;
        }

        // an existing container (an NPC corpse) emptied and filled from a profile once
        private void XlFill(ItemContainer inv, XlProfile p)
        {
            if (inv == null || p == null) return;
            for (int i = 0; i < 100 && inv.itemList != null && inv.itemList.Count > 0; i++) { var it = inv.itemList[0]; it.RemoveFromContainer(); it.Remove(); }
            var roll = XlRoll(p, xlRnd);
            if (inv.capacity < roll.Count) inv.capacity = roll.Count;
            foreach (var kv in roll) { var item = XlCreate(kv.Key, kv.Value); if (item != null && !item.MoveToContainer(inv)) item.Remove(); }
        }

        private void XlRespawned(BaseEntity e)
        {
            var lc = e as LootContainer; if (lc == null) return;
            foreach (var c in xlCustom) if (Vector3.Distance(c.Spot, e.transform.position) < 0.6f) { c.Live = lc; XlRefill(lc, c.Profile); return; }
        }

        [ChatCommand("showlootspawns")]
        private void ChatLootSpawns(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            var l = new List<KeyValuePair<Vector3, string>>();
            foreach (var b in xlBoxes) l.Add(new KeyValuePair<Vector3, string>(b.Spot, b.Profile?.Name ?? Path.GetFileNameWithoutExtension(b.Prefab)));
            foreach (var c in xlCustom) l.Add(new KeyValuePair<Vector3, string>(c.Spot, c.Profile?.Name ?? ""));
            ExtDraw(p, l, Color.white); p.ChatMessage("Showing custom loot spawn points.");
        }
        #endregion
        //#endfeature

        //#feature ext-vending
        #region ext-vending (animals23): vending profiles (SerializedVendingContainerData)
        // <SerializedVendingContainerData><entities><VendingContainerData><filename/><items><VendingItemData><sellItemShortname/>
        // <sellItemAmount/><sellItemBlueprint/><currencyItemShortname/><currencyItemAmount/><currencyItemBlueprint/><weight/>.
        // An NPC vending machine placed with category "a:b:c:PROFILE" sells up to 7 offers picked at random from the profile
        // (refill 1 every 10 s); it is not saved and is spawned again at start when missing.
        public class XvOffer { public string Sell = "", Price = ""; public int SellAmount, PriceAmount, Weight; public bool SellBp, PriceBp; }
        public class XvProfile { public string Name = ""; public List<XvOffer> Offers = new List<XvOffer>(); }

        public static List<XvProfile> XvParse(XNodeLite root)
        {
            var list = new List<XvProfile>();
            foreach (var e in XKid(root, "entities")?.Kids ?? new List<XNodeLite>())
            {
                if (e.Name != "VendingContainerData") continue;
                var p = new XvProfile { Name = XTxt(e, "filename") };
                foreach (var i in XKid(e, "items")?.Kids ?? new List<XNodeLite>())
                    if (i.Name == "VendingItemData")
                        p.Offers.Add(new XvOffer { Sell = XTxt(i, "sellItemShortname"), SellAmount = XI(i, "sellItemAmount"), SellBp = XB(i, "sellItemBlueprint"), Price = XTxt(i, "currencyItemShortname"), PriceAmount = XI(i, "currencyItemAmount"), PriceBp = XB(i, "currencyItemBlueprint"), Weight = XI(i, "weight") });
                list.Add(p);
            }
            return list;
        }

        public static List<XvOffer> XvPick(XvProfile p, System.Random r)
        {
            var pool = new List<XvOffer>(p.Offers); var res = new List<XvOffer>();
            int n = Math.Min(pool.Count, 7);
            for (int i = 0; i < n; i++) { var o = pool[r.Next(pool.Count)]; pool.Remove(o); res.Add(o); }
            return res;
        }

        public class XvRun { public string Prefab; public Vector3 Spot; public Quaternion Rot; public XvProfile Profile; public NPCVendingMachine Machine; }
        private readonly List<XvRun> xvRuns = new List<XvRun>();
        private readonly System.Random xvRnd = new System.Random();

        private string XvLoad()
        {
            XvUnload();
            var profiles = XvParse(ExtBlob("SerializedVendingContainerData"));
            if (profiles.Count == 0) return "no profiles in map";
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
            {
                string tag = ExtProfileTag(pd.category); if (string.IsNullOrEmpty(tag)) continue;
                var prof = profiles.Find(x => x.Name == tag); if (prof == null) continue;
                string path = StringPool.Get(pd.id); if (path == null) continue;
                var spot = V3(pd.position);
                var list = new List<NPCVendingMachine>(); Vis.Entities(spot, 0.5f, list, -1, QueryTriggerInteraction.Collide);
                var go = list.Count == 0 ? RbFindPrefab(path) : null;
                if (list.Count == 0 && (go == null || go.GetComponent<NPCVendingMachine>() == null)) continue;
                xvRuns.Add(new XvRun { Prefab = path, Spot = spot, Rot = Quaternion.Euler(V3(pd.rotation)), Profile = prof, Machine = list.Count > 0 ? list[0] : null });
            }
            foreach (var r in xvRuns) XvStock(r);
            LxHook("vending", XvRespawned);   // loot49: stock a machine the respawn timer put back   //#only items
            return $"{profiles.Count} profile(s), {xvRuns.Count} machine(s) stocked";
        }

        private void XvUnload() => xvRuns.Clear();

        private void XvStock(XvRun r)
        {
            var m = r.Machine;
            if (m == null || m.IsDestroyed) { m = ExtSpawn(r.Prefab, r.Spot, r.Rot, false) as NPCVendingMachine; r.Machine = m; }
            if (m == null) return;
            m.enableSaving = false; BaseEntity.saveList.Remove(m);
            var offers = XvPick(r.Profile, xvRnd);
            var orders = new List<NPCVendingOrder.Entry>(); var times = new float[offers.Count];
            for (int i = 0; i < offers.Count; i++)
            {
                var o = offers[i];
                orders.Add(new NPCVendingOrder.Entry { sellItem = ItemManager.FindItemDefinition(o.Sell), sellItemAmount = o.SellAmount, sellItemAsBP = o.SellBp, currencyItem = ItemManager.FindItemDefinition(o.Price), currencyAmount = o.PriceAmount, currencyAsBP = o.PriceBp, refillAmount = 1, refillDelay = 10f });
                times[i] = Time.realtimeSinceStartup + 10f;
            }
            m.vendingOrders = ScriptableObject.CreateInstance<NPCVendingOrder>();
            m.vendingOrders.orders = orders.ToArray();
            try { AccessTools.Field(typeof(NPCVendingMachine), "refillTimes")?.SetValue(m, times); } catch { }
            m.InstallFromVendingOrders();
        }

        private void XvRespawned(BaseEntity e)
        {
            var m = e as NPCVendingMachine; if (m == null) return;
            foreach (var r in xvRuns) if (Vector3.Distance(r.Spot, e.transform.position) < 0.6f) { r.Machine = m; XvStock(r); return; }
        }

        [ChatCommand("showvendingspawns")]
        private void ChatVendingSpawns(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            var l = new List<KeyValuePair<Vector3, string>>(); foreach (var v in xvRuns) l.Add(new KeyValuePair<Vector3, string>(v.Spot, v.Profile.Name));
            ExtDraw(p, l, Color.white); p.ChatMessage("Showing custom vending spawn points.");
        }
        #endregion
        //#endfeature

        //#feature ext-keycards
        #region ext-keycards (animals23): keycard / blueprint fragment desk spawners
        // The keycard desks, underwater-lab card spawners and blueprint fragment spawners placed in the map keep one item each:
        // the prefab's spawn group stops its own timed respawn, the plugin spawns a weighted pick from the group at its spawn
        // point and again `KeycardRespawn` s after it was taken.
        private static readonly HashSet<string> XkPrefabs = new HashSet<string>
        {
            "assets/bundled/prefabs/radtown/underwater_labs/spawners/spawner_card_green.prefab",
            "assets/bundled/prefabs/radtown/underwater_labs/spawners/spawner_card_blue.prefab",
            "assets/bundled/prefabs/radtown/underwater_labs/spawners/spawner_card_red.prefab",
            "assets/bundled/prefabs/hapis/desk_greencard_hapis.prefab",
            "assets/bundled/prefabs/radtown/desk_bluecard.prefab",
            "assets/bundled/prefabs/radtown/desk_greencard.prefab",
            "assets/bundled/prefabs/radtown/desk_redcard.prefab",
            "assets/prefabs/resource/blueprint fragment/basicblueprintfragment.prefab",
            "assets/prefabs/resource/blueprint fragment/advancedblueprintfragment.prefab",
        };

        public class XkRun { public SpawnGroup Group; public BaseSpawnPoint Point; public BaseEntity Live; public float RespawnAt = -1f; }
        private readonly List<XkRun> xkRuns = new List<XkRun>();
        private Timer xkTimer;

        public static int XkPickWeighted(int[] weights, double roll01)
        {
            int total = 0; foreach (var w in weights) total += w;
            if (total == 0) return -1;
            double r = roll01 * total;
            for (int i = 0; i < weights.Length; i++) if ((r -= weights[i]) <= 0) return i;
            return weights.Length - 1;
        }

        private string XkLoad()
        {
            XkUnload();
            var spots = new List<Vector3>();
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
                if (XkPrefabs.Contains(StringPool.Get(pd.id) ?? "")) spots.Add(V3(pd.position));
            if (spots.Count == 0) return "none in map";
            foreach (var g in UObject.FindObjectsOfType<SpawnGroup>())
            {
                var root = g.transform; while (root.parent != null && !XkPrefabs.Contains(root.name)) root = root.parent;
                if (!XkPrefabs.Contains(root.name) || root == g.transform) continue;
                bool ours = false; foreach (var s in spots) if ((root.position - s).sqrMagnitude < 0.01f) { ours = true; break; }
                if (!ours) continue;
                if (g.WantsTimedSpawn()) g.respawnDelayMax = float.PositiveInfinity;
                g.Clear();
                var run = new XkRun { Group = g, Point = g.GetComponentInChildren<BaseSpawnPoint>() };
                xkRuns.Add(run);
            }
            foreach (var r in xkRuns) XkSpawn(r);
            xkTimer = timer.Every(5f, XkTick);
            return $"{xkRuns.Count} spawner(s)";
        }

        private void XkUnload()
        {
            xkTimer?.Destroy(); xkTimer = null;
            foreach (var r in xkRuns) if (r.Live != null && !r.Live.IsDestroyed) r.Live.Kill();
            xkRuns.Clear();
        }

        private void XkSpawn(XkRun r)
        {
            r.RespawnAt = -1f;
            if (r.Group == null || r.Point == null || r.Group.prefabs == null || r.Group.prefabs.Count == 0) return;
            var w = new int[r.Group.prefabs.Count]; for (int i = 0; i < w.Length; i++) w[i] = r.Group.prefabs[i].weight;
            int k = XkPickWeighted(w, URandom.value); if (k < 0) return;
            r.Point.GetLocation(out var pos, out var rot);
            r.Live = ExtSpawn(r.Group.prefabs[k].prefab.resourcePath, pos, rot, false);
        }

        private void XkTick()
        {
            float now = Time.time;
            foreach (var r in xkRuns)
            {
                if (r.Live != null && !r.Live.IsDestroyed) continue;
                if (r.RespawnAt < 0f) { r.Live = null; r.RespawnAt = now + Mathf.Max(5f, Xc.KeycardRespawn); continue; }
                if (now >= r.RespawnAt) XkSpawn(r);
            }
        }
        #endregion
        //#endfeature

        //#feature ext-io
        #region ext-io (animals23): IO entities, wires, elevators, card reader timers (SerializedIOData)
        // <SerializedIOData><entities><SerializedIOEntity><fullPath/><position/><inputs/><outputs><SerializedConnectionData>
        // <fullPath/><position/><input/><connectedTo/><type/>…</outputs><accessLevel/><doorEffect/><timerLength/><frequency/>
        // <unlimitedAmmo/><peaceKeeper/><autoTurretWeapon/><branchAmount/><targetCounterNumber/><rcIdentifier/>
        // <counterPassthrough/><floors/><phoneName/>. The map's IO entities are found at their positions (0.01 m) and set up:
        // outputs wired to the inputs they name (elevator floors by slot), card readers (access level + 1, timer: resets
        // after timerLength s), buttons (press time), RF broadcasters (frequency), CCTV (identifier, static), phones (name),
        // timers, SAM sites (static respawn unless <rbStatic>false), computer stations (<rbStatic>: static = players cannot change
        // its cameras), branches, counters (target, passthrough), wheel switches (spin while the source
        // is on), door controllers (nearest door). Elevators are stacked to `floors` (extra floors not saved). Map IO entities
        // lose their decay / ground checks and (config) cannot be damaged, picked up, looted or rewired except by flying god
        // admins. Untimed loot spawn groups get the extension's tuned respawn times (config).
        public class XiLink { public string Path = ""; public float[] Pos = new float[3]; public int ConnectedTo; }
        public class XiEntity
        {
            public string Path = ""; public float[] Pos = new float[3]; public List<XiLink> Outputs = new List<XiLink>();
            public int AccessLevel, Frequency, BranchAmount, TargetCounter, Floors = 1; public float TimerLength; public string RcIdentifier = "", PhoneName = ""; public bool CounterPassthrough;
            public int Static = -1;   // <rbStatic>: -1 not set (SAM sites are static, a computer station stays as its prefab is), 0 off, 1 on
        }

        // Card reader levels are stored 0-based (0 green, 1 blue, 2 red) and applied + 1, as the other editor and the server
        // extension do. Rust Build before 0.19 stored Rust's own 1..3; its files have no rbAccess="0" on the root. Such a file
        // is read as 1-based when a card reader has 3, or (no card reader at 0) when the map has Rust Build data or every
        // other IO record has 1. Same rule as the editor's CardReaderLevels.cs. The levels returned here are always 0-based.
        public static bool XiOneBased(XNodeLite root, List<XiEntity> list, bool rbData)
        {
            if (root != null && root.Attr("rbAccess") == "0") return false;
            int cards = 0, others = 0; bool zero = false, three = false, othersAllOne = true;
            foreach (var e in list)
            {
                if ((e.Path ?? "").IndexOf("cardreader", StringComparison.OrdinalIgnoreCase) >= 0)
                { cards++; if (e.AccessLevel <= 0) zero = true; if (e.AccessLevel >= 3) three = true; }
                else { others++; if (e.AccessLevel != 1) othersAllOne = false; }
            }
            if (cards == 0 || zero) return false;
            if (three || rbData) return true;
            return others > 0 && othersAllOne;
        }

        public static bool XiOldLevels;   // the last XiParse read an older Rust Build's 1-based card reader levels
        public static List<XiEntity> XiParse(XNodeLite root, bool rbData = false)
        {
            var list = new List<XiEntity>();
            foreach (var e in XKid(root, "entities")?.Kids ?? new List<XNodeLite>())
            {
                if (e.Name != "SerializedIOEntity") continue;
                var x = new XiEntity
                {
                    Path = XTxt(e, "fullPath"), Pos = XVec(XKid(e, "position")), AccessLevel = XI(e, "accessLevel"), TimerLength = XF(e, "timerLength"), Frequency = XI(e, "frequency"),
                    BranchAmount = XI(e, "branchAmount"), TargetCounter = XI(e, "targetCounterNumber"), RcIdentifier = XTxt(e, "rcIdentifier"), CounterPassthrough = XB(e, "counterPassthrough"),
                    Floors = XKid(e, "floors") != null ? XI(e, "floors") : 1, PhoneName = XTxt(e, "phoneName"),
                    Static = XKid(e, "rbStatic") == null ? -1 : XB(e, "rbStatic") ? 1 : 0
                };
                foreach (var o in XKid(e, "outputs")?.Kids ?? new List<XNodeLite>())
                    if (o.Name == "SerializedConnectionData" && o.Attr("xsi:nil") != "true") x.Outputs.Add(new XiLink { Path = XTxt(o, "fullPath"), Pos = XVec(XKid(o, "position")), ConnectedTo = XI(o, "connectedTo") });
                    else x.Outputs.Add(null);   // <SerializedConnectionData xsi:nil="true"/> keeps the slot index
                list.Add(x);
            }
            XiOldLevels = XiOneBased(root, list, rbData);
            if (XiOldLevels) foreach (var x in list) x.AccessLevel = Math.Max(0, x.AccessLevel - 1);
            return list;
        }

        // elevator wire: connectedTo → (input slot, floor number 1..)
        public static void XiElevatorSlot(int connectedTo, out int slot, out int floor)
        {
            slot = connectedTo % 2 != 0 ? 1 : 0;
            floor = connectedTo % 2 == 0 ? connectedTo / 2 : (connectedTo + 1) / 2;
        }

        // respawn seconds (min, max) the extension gives an untimed loot spawn group by its name
        public static float[] XiTunedRespawn(string name)
        {
            float a = 1200f, b = 1500f;
            if (name.Contains("food") || name.Contains("barrel") || name.Contains("basic")) { a = 900f; b = 1200f; }
            if (name.Contains("tech") || name.Contains("fuel") || name.Contains("oil")) { a = 1500f; b = 1800f; }
            if (name.Contains("elite") || name.Contains("ammo")) { a = 2400f; b = 2400f; }
            return new[] { a, b };
        }

        private static readonly HashSet<Vector3> xiLocked = new HashSet<Vector3>();
        private static bool xiProtect;
        private readonly List<BaseEntity> xiTemp = new List<BaseEntity>();
        private readonly List<KeyValuePair<Vector3, Vector3>> xiWires = new List<KeyValuePair<Vector3, Vector3>>();
        private readonly HashSet<IOEntity> xiTouched = new HashSet<IOEntity>();
        private readonly List<KeyValuePair<IOEntity, WheelSwitch>> xiWheels = new List<KeyValuePair<IOEntity, WheelSwitch>>();
        private readonly Dictionary<IOEntity, bool> xiWheelOn = new Dictionary<IOEntity, bool>();
        private readonly List<KeyValuePair<CardReader, float>> xiReaders = new List<KeyValuePair<CardReader, float>>();
        private readonly HashSet<CardReader> xiReaderCounting = new HashSet<CardReader>();
        private Timer xiTimer; private Harmony xiHarmony;

        private string XiLoad()
        {
            XiUnload();
            int tuned = Xc.IoTuneSpawns ? XiTuneSpawnGroups() : 0;
            int rbCount; bool rbFile; var rbMaps = RbMaps(out rbCount, out rbFile);
            var data = XiParse(ExtBlob("SerializedIOData"), FindBlob(rbMaps, rbCount, out _) != null);
            if (XiOldLevels) Puts("IO: card reader levels saved by an older Rust Build (1 green to 3 red) were read as such; re-save the map in Rust Build 0.19 or newer");
            if (data.Count == 0) return "no IO data in map" + (tuned > 0 ? $", {tuned} spawn group(s) tuned" : "");
            foreach (var e in data) xiLocked.Add(V3(e.Pos));
            var index = new Dictionary<long, List<BaseEntity>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var be = bn as BaseEntity; if (be == null || be.IsDestroyed) continue;
                long k = XmKey(be.transform.position);
                if (!index.TryGetValue(k, out var l)) index[k] = l = new List<BaseEntity>();
                l.Add(be);
            }
            BaseEntity Find(float[] p, string path)
            {
                var v = V3(p);
                if (index.TryGetValue(XmKey(v), out var l))
                    foreach (var be in l) if (be != null && !be.IsDestroyed && (path.Length == 0 || be.PrefabName == path) && Vector3.Distance(v, be.transform.position) < 0.01f) return be;
                return null;
            }
            int found = 0;
            foreach (var e in data)
            {
                var be = Find(e.Pos, e.Path ?? ""); if (be == null) continue;
                found++;
                XiPrepare(be);
                try { XiApply(be, e, Find); } catch (Exception ex) { PrintWarning($"IO {be}: {ex.Message}"); }
            }
            foreach (var io in xiTouched) if (io != null && !io.IsDestroyed) { io.MarkDirtyForceUpdateOutputs(); io.SendNetworkUpdate(); }
            xiProtect = Xc.IoProtect;
            try
            {
                xiHarmony = new Harmony("rustbuildhelper.ext.io");
                var allow = new HarmonyMethod(typeof(RustBuildHelper), nameof(XiAllowPrefix));
                ExtPatch(xiHarmony, AccessTools.Method(typeof(BaseCombatEntity), "Hurt", new[] { typeof(HitInfo) }), prefix: allow);
                ExtPatch(xiHarmony, AccessTools.Method(typeof(BaseCombatEntity), "Die", new[] { typeof(HitInfo) }), prefix: allow);
                ExtPatch(xiHarmony, AccessTools.Method(typeof(BaseCombatEntity), "OnAttacked", new[] { typeof(HitInfo) }), prefix: allow);
                ExtPatch(xiHarmony, AccessTools.Method(typeof(BaseCombatEntity), "CanCompletePickup", new[] { typeof(BasePlayer) }), prefix: allow);
                ExtPatch(xiHarmony, AccessTools.Method(typeof(BaseNetworkable), "AdminKill"), prefix: allow);
                ExtPatch(xiHarmony, AccessTools.Method(typeof(StorageContainer), "PlayerOpenLoot", new[] { typeof(BasePlayer), typeof(string), typeof(bool) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XiLootPrefix)));
                ExtPatch(xiHarmony, AccessTools.Method(typeof(SaveRestore), "Save", new[] { typeof(bool) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XiSavePrefix)));
            }
            catch (Exception ex) { PrintWarning("IO: protection patches unavailable: " + ex.Message); }
            xiOwner = this;
            xiTimer = timer.Every(0.1f, XiTick);
            return $"{found}/{data.Count} entities, {xiWires.Count} wire(s)" + (tuned > 0 ? $", {tuned} spawn group(s) tuned" : "");
        }

        // untimed spawn groups that are world-placed prefabs themselves get respawn times (the extension does it on the prefab)
        private int XiTuneSpawnGroups()
        {
            var spots = new HashSet<long>();
            var tmpl = new Dictionary<string, bool>();
            foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
            {
                string path = StringPool.Get(pd.id); if (path == null) continue;
                if (!tmpl.TryGetValue(path, out bool sg)) { var go = RbFindPrefab(path); tmpl[path] = sg = go != null && go.GetComponent<SpawnGroup>() != null; }
                if (sg) spots.Add(XmKey(V3(pd.position)));
            }
            if (spots.Count == 0) return 0;
            int n = 0;
            var clockF = AccessTools.Field(typeof(SpawnGroup), "spawnClock");
            var spawnM = AccessTools.Method(typeof(SpawnGroup), "Spawn", Type.EmptyTypes);
            foreach (var g in UObject.FindObjectsOfType<SpawnGroup>())
            {
                if (g == null || g.WantsTimedSpawn() || !spots.Contains(XmKey(g.transform.position)) || !g.gameObject.name.StartsWith("assets/")) continue;
                var t = XiTunedRespawn(g.name); g.respawnDelayMin = t[0]; g.respawnDelayMax = t[1];
                try
                {
                    var clock = clockF?.GetValue(g) as LocalClock;
                    if (clock != null && spawnM != null) clock.Add(t[0], (t[1] - t[0]) * 0.5f, (Action)Delegate.CreateDelegate(typeof(Action), g, spawnM));
                }
                catch { }
                n++;
            }
            return n;
        }

        private static RustBuildHelper xiOwner;

        private void XiUnload()
        {
            xiTimer?.Destroy(); xiTimer = null;
            xiHarmony?.UnpatchAll("rustbuildhelper.ext.io"); xiHarmony = null;
            foreach (var e in xiTemp) if (e != null && !e.IsDestroyed) { xiLocked.Remove(e.transform.position); e.Kill(); }
            xiTemp.Clear(); xiLocked.Clear(); xiWires.Clear(); xiTouched.Clear(); xiWheels.Clear(); xiWheelOn.Clear(); xiReaders.Clear(); xiReaderCounting.Clear();
        }

        private static readonly Type[] XiDecayParts = { typeof(GroundWatch), typeof(DestroyOnGroundMissing), typeof(DeployableDecay) };

        private void XiPrepare(BaseEntity e)
        {
            if (e is LiquidContainer) return;
            foreach (var t in XiDecayParts) { var c = e.GetComponent(t); if (c != null) UObject.Destroy(c); }
            if (e is Elevator) e.enableSaving = false;
        }

        private void XiApply(BaseEntity be, XiEntity e, Func<float[], string, BaseEntity> find)
        {
            bool noTimer = e.TimerLength == 0f;
            if (noTimer) e.TimerLength = 0.25f;
            if (be is Elevator el) { xiTouched.Add(el); XiStack(el, e.Floors); return; }
            switch (be)
            {
                case CardReader cr:
                    int lvl = e.AccessLevel + 1;
                    cr.accessLevel = lvl; cr.accessDuration = e.TimerLength;
                    XFlag(cr, BaseEntity.Flags.Reserved1, lvl == 1); XFlag(cr, BaseEntity.Flags.Reserved2, lvl == 2); XFlag(cr, BaseEntity.Flags.Reserved3, lvl == 3);
                    if (e.TimerLength >= 0.01f) xiReaders.Add(new KeyValuePair<CardReader, float>(cr, e.TimerLength));
                    break;
                case PressButton pb: pb.pressDuration = noTimer ? (GameManager.server.FindPrefab(pb.PrefabName)?.GetComponent<PressButton>()?.pressDuration ?? 5f) : e.TimerLength; break;   // tp31: no timer = the button's own 5 s (as in the editor's IO test)
                case RFBroadcaster rf: rf.frequency = e.Frequency; rf.MarkDirty(); rf.SendNetworkUpdate(); break;
                case CCTV_RC cam: cam.isStatic = true; cam.UpdateIdentifier(e.RcIdentifier, true); break;
                case Telephone ph: ph.Controller.PhoneName = e.PhoneName; break;
                case TimerSwitch ts: ts.timerLength = e.TimerLength; break;
                case SamSite sam: sam.staticRespawn = e.Static != 0; break;
                case ComputerStation st: if (e.Static >= 0) { st.isStatic = e.Static == 1; if (st.isStatic) st.GatherStaticCameras(); } break;
                case ElectricalBranch br: br.branchAmount = e.BranchAmount; break;
                case PowerCounter pc:
                    XFlag(pc, BaseEntity.Flags.Reserved2, e.CounterPassthrough);
                    pc.SetCounterNumber(0);
                    AccessTools.Field(typeof(PowerCounter), "targetCounterNumber")?.SetValue(pc, e.TargetCounter);
                    break;
                case WheelSwitch ws: xiWheels.Add(new KeyValuePair<IOEntity, WheelSwitch>(ws, ws)); break;
                case DoorManipulator dm: var dd = XiDoorFor(dm); if (dd != null) dm.SetTargetDoor(dd); else PrintWarning($"IO: no door within 2 m of the door controller at {dm.transform.position}"); break;
            }
            if (!(be is IOEntity src) || e.Outputs.Count == 0) return;
            Array.Resize(ref src.outputs, e.Outputs.Count);
            for (int i = 0; i < src.outputs.Length; i++)
            {
                src.outputs[i] = new IOEntity.IOSlot { connectedTo = new IOEntity.IORef() };
                var l = e.Outputs[i]; if (l == null) continue;
                var dst = find(l.Pos, l.Path ?? "") as IOEntity;
                if (dst is Elevator del && !(src is ElectricGenerator))
                {
                    XiElevatorSlot(l.ConnectedTo, out int slot, out int floor);
                    var floors = new List<Elevator>(); Vis.Entities(XiFloorPos(del, floor - 1), 1f, floors, -1, QueryTriggerInteraction.Collide);
                    foreach (var f in floors) XiWire(src, i, f, slot);
                }
                else if (dst != null) XiWire(src, i, dst, l.ConnectedTo);
            }
        }

        // tp31: the deployable door controller (CustomDoorManipulator) only pairs with the door it is parented to (FindDoor = parent),
        // and a map-placed one has no parent: pair it with the nearest door the way DoorManipulator.FindDoor does (doors on the
        // Construction layer within 1 m, locked ones too), then 2 m
        private static Door XiDoorFor(DoorManipulator dm)
        {
            var d = dm.FindDoor(true);
            if (d != null) return d;
            var p = dm.transform.position;
            var list = new List<Door>();
            foreach (var r in new[] { 1f, 2f })
            {
                list.Clear();
                Vis.Entities(p, r, list, 2097152, QueryTriggerInteraction.Ignore);
                float best = float.PositiveInfinity;
                foreach (var x in list)
                {
                    if (x == null || x.IsDestroyed || x.IsOnMovingObject()) continue;
                    float k = Vector3.Distance(x.transform.position, p);
                    if (k < best) { best = k; d = x; }
                }
                if (d != null) return d;
            }
            return null;
        }

        private void XiWire(IOEntity from, int outSlot, IOEntity to, int inSlot)
        {
            if (inSlot < 0 || inSlot >= to.inputs.Length || to.inputs[inSlot] == null || outSlot < 0 || outSlot >= from.outputs.Length || from.outputs[outSlot] == null)
            { Puts($"IO: no socket for wire {from}:{outSlot} -> {to}:{inSlot}"); return; }
            if (to is WheelSwitch ws) xiWheels.Add(new KeyValuePair<IOEntity, WheelSwitch>(from, ws));
            var a = to.inputs[inSlot]; a.connectedTo.Set(from); a.connectedToSlot = outSlot; a.connectedTo.Init();
            var b = from.outputs[outSlot]; b.connectedTo.Set(to); b.connectedToSlot = inSlot; b.connectedTo.Init();
            xiTouched.Add(from); xiTouched.Add(to);
            xiWires.Add(new KeyValuePair<Vector3, Vector3>(from.transform.position, to.transform.position));
        }

        private static Vector3 XiFloorPos(Elevator el, int floor)
        {
            var off = el.transform.up * ((el.Floor - floor) * 3f); off.y -= 1f;
            return el.transform.position - off;
        }

        private void XiStack(Elevator bottom, int floors)
        {
            Elevator top = bottom;
            for (int i = 1; i < floors; i++)
            {
                var f = GameManager.server.CreateEntity(bottom.PrefabName, bottom.transform.position + bottom.transform.up * (3f * i), bottom.transform.rotation, true) as Elevator;
                if (f == null) break;
                f.pickup.enabled = false; f.EnableSaving(false); f.Spawn();
                XiPrepare(f); xiLocked.Add(f.transform.position); xiTouched.Add(f); xiTemp.Add(f);
                f.RefreshEntityLinks(); f.OnDeployed(null, null, null);
                XFlag(f, BaseEntity.Flags.Reserved2, true);
                top = f;
            }
            XFlag(top, BaseEntity.Flags.Reserved1, true);
        }

        private void XiTick()
        {
            foreach (var kv in xiWheels)
            {
                var src = kv.Key; var wheel = kv.Value; if (src == null || wheel == null || src.IsDestroyed || wheel.IsDestroyed) continue;
                bool on = src.HasFlag(src is WheelSwitch ? BaseEntity.Flags.Reserved1 : BaseEntity.Flags.On);
                xiWheelOn.TryGetValue(src, out bool was);
                if (on == was) continue;
                xiWheelOn[src] = on;
                if (on) wheel.InvokeRepeating(wheel.Powered, 0f, 0.1f); else wheel.CancelInvoke(wheel.Powered);
            }
            foreach (var kv in xiReaders)
            {
                var cr = kv.Key; if (cr == null || cr.IsDestroyed || xiReaderCounting.Contains(cr) || !cr.HasFlag(BaseEntity.Flags.On)) continue;
                xiReaderCounting.Add(cr);
                timer.Once(kv.Value, () => { if (cr != null && !cr.IsDestroyed) cr.ResetIOState(); xiReaderCounting.Remove(cr); });
            }
        }

        private static bool XiLockedEntity(BaseNetworkable e) => e != null && xiLocked.Count > 0 && xiLocked.Contains(e.transform.position);
        private static bool XiAllowPrefix(object __instance) { try { return !xiProtect || !XiLockedEntity(__instance as BaseNetworkable); } catch { return true; } }
        private static bool XiLootPrefix(StorageContainer __instance, BasePlayer __0)
        {
            try { return !xiProtect || __0 == null || __instance == null || (__0.IsAdmin && __0.IsGod() && __0.IsFlying) || !XiLockedEntity(__instance); } catch { return true; }
        }
        private static void XiSavePrefix() { try { if (xiOwner != null) foreach (var e in xiOwner.xiTemp) BaseEntity.saveList.Remove(e); } catch { } }

        private object OnWireConnect(BasePlayer player, IOEntity entity, int inputs, IOEntity otherEntity, int outputs)
            => ExtRuns && xiProtect && player != null && !(player.IsAdmin && player.IsGod() && player.IsFlying) && (XiLockedEntity(entity) || XiLockedEntity(otherEntity)) ? (object)false : null;
        private object OnWireClear(BasePlayer player, IOEntity entity1, int connected, IOEntity entity2, bool flag)
            => ExtRuns && xiProtect && player != null && !(player.IsAdmin && player.IsGod() && player.IsFlying) && (XiLockedEntity(entity1) || XiLockedEntity(entity2)) ? (object)false : null;

        [ChatCommand("showiowires")]
        private void ChatIoWires(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            foreach (var w in xiWires) if (Vector3.Distance(w.Key, p.transform.position) < 200f) p.SendConsoleCommand("ddraw.line", 10f, Color.yellow, w.Key + Vector3.up * 0.8f, w.Value + Vector3.up * 0.8f);
            p.ChatMessage("[IO] Showing IO wires");
        }
        #endregion
        //#endfeature

        //#feature ext-cargo-path
        #region ext-cargo-path (animals23): the map's cargo ship path (oceanpathpoints, SerializedPathList)
        // <SerializedPathList><vectorData><VectorData><x/><y/><z/>… replaces the generated ocean patrol path
        // (BaseBoat.GenerateOceanPatrolPath, patched from Init so the world setup uses it; set again at start when the plugin
        // was loaded later). The ship then does not block water for it (CargoShip.BlocksWaterFor).
        private static List<Vector3> xcpPath; private Harmony xcpHarmony;

        public static List<float[]> XcpParse(XNodeLite root)
        {
            var list = new List<float[]>();
            foreach (var v in XKid(root, "vectorData")?.Kids ?? new List<XNodeLite>()) if (v.Name == "VectorData") list.Add(XVec(v));
            return list;
        }

        private static void XcpRead()
        {
            if (xcpPath != null) return;
            var nodes = XcpParse(ExtBlob("SerializedPathList"));
            xcpPath = new List<Vector3>(); foreach (var n in nodes) xcpPath.Add(V3(n));
        }

        private void XcpPatch()
        {
            try
            {
                xcpHarmony = new Harmony("rustbuildhelper.ext.cargopath");
                ExtPatch(xcpHarmony, AccessTools.Method(typeof(BaseBoat), "GenerateOceanPatrolPath", new[] { typeof(float), typeof(float) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XcpPathPrefix)));
                ExtPatch(xcpHarmony, AccessTools.Method(typeof(CargoShip), "BlocksWaterFor"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XcpWaterPrefix)));
            }
            catch (Exception ex) { PrintWarning("Cargo path: patch unavailable: " + ex.Message); }
        }

        private static bool XcpPathPrefix(ref List<Vector3> __result)
        {
            try { XcpRead(); if (xcpPath == null || xcpPath.Count == 0) return true; __result = new List<Vector3>(xcpPath); return false; } catch { return true; }
        }
        private static bool XcpWaterPrefix(ref bool __result)
        {
            if (xcpPath == null || xcpPath.Count == 0) return true;
            __result = false; return false;
        }

        private string XcpLoad()
        {
            if (xcpHarmony == null) XcpPatch();
            XcpRead();
            if (xcpPath.Count == 0) return "none in map (the game's path)";
            try
            {
                var f = AccessTools.Field(typeof(TerrainPath), "OceanPatrolFar");
                var cur = TerrainMeta.Path != null ? f?.GetValue(TerrainMeta.Path) as List<Vector3> : null;
                if (f != null && TerrainMeta.Path != null && (cur == null || cur.Count != xcpPath.Count)) f.SetValue(TerrainMeta.Path, new List<Vector3>(xcpPath));
            }
            catch (Exception ex) { PrintWarning("Cargo path: " + ex.Message); }
            return xcpPath.Count + " node(s)";
        }

        private void XcpUnload() { xcpHarmony?.UnpatchAll("rustbuildhelper.ext.cargopath"); xcpHarmony = null; xcpPath = null; }

        [ChatCommand("showcargopath")]
        private void ChatCargoPath(BasePlayer p, string cmd, string[] args)
        {
            if (!ExtAdminChat(p)) return;
            var path = xcpPath ?? new List<Vector3>(); Vector3? prev = null;
            for (int i = 0; i < path.Count; i++)
            {
                if (Vector3.Distance(path[i], p.transform.position) >= 2000f) { prev = null; continue; }
                p.SendConsoleCommand("ddraw.sphere", 10f, Color.white, path[i], 20f);
                p.SendConsoleCommand("ddraw.text", 10f, Color.white, path[i], "<size=25>" + i + "</size>");
                if (prev != null) p.SendConsoleCommand("ddraw.line", 10f, Color.white, path[i], prev.Value);
                prev = path[i];
            }
            p.ChatMessage("[Cargo] Showing cargo path");
        }
        #endregion
        //#endfeature

        //#feature ext-apc
        #region ext-apc (live29): APC (Bradley) patrol paths (bradleypathpoints, SerializedAPCPathList)
        // <SerializedAPCPathList><paths><SerializedAPCPath><nodes><VectorData>…</nodes><interestNodes><VectorData>…
        // Like the server extension: each path with at least one interest node becomes a looping BasePath (every node linked to
        // its neighbours, last back to first); a Bradley spawns at a random interest node, patrols it in loops (pathLooping) and
        // comes back after the game's Bradley respawn delay (bradley.respawnDelayMinutes ± variance) when destroyed.
        public class XapPath { public List<float[]> Nodes = new List<float[]>(), Interest = new List<float[]>(); }
        private class XapRun { public BasePath Path; public BradleyAPC Apc; public bool Pending; public Timer Respawn; }
        private readonly List<XapRun> xapRuns = new List<XapRun>(); private Timer xapTick;

        public static List<XapPath> XapParse(XNodeLite root)
        {
            var list = new List<XapPath>();
            foreach (var p in XKid(root, "paths")?.Kids ?? new List<XNodeLite>())
            {
                if (p.Name != "SerializedAPCPath") continue;
                var r = new XapPath();
                foreach (var v in XKid(p, "nodes")?.Kids ?? new List<XNodeLite>()) if (v.Name == "VectorData") r.Nodes.Add(XVec(v));
                foreach (var v in XKid(p, "interestNodes")?.Kids ?? new List<XNodeLite>()) if (v.Name == "VectorData") r.Interest.Add(XVec(v));
                list.Add(r);
            }
            return list;
        }

        private string XapLoad()
        {
            var paths = XapParse(ExtBlob("SerializedAPCPathList"));
            if (paths.Count == 0) return "none in map";
            int noInterest = 0;
            foreach (var d in paths)
            {
                if (d.Nodes.Count < 2 || d.Interest.Count == 0) { noInterest++; continue; }
                var path = new GameObject("RustBuildApcPath").AddComponent<BasePath>();
                path.nodes = new List<BasePathNode>(); path.interestZones = new List<PathInterestNode>(); path.speedZones = new List<PathSpeedZone>();
                foreach (var n in d.Nodes) { var node = new GameObject("RustBuildApcNode").AddComponent<BasePathNode>(); node.transform.position = V3(n); path.nodes.Add(node); }
                for (int j = 0; j < path.nodes.Count; j++)
                {
                    var node = path.nodes[j];
                    node.linked = new List<BasePathNode> { path.nodes[j == 0 ? path.nodes.Count - 1 : j - 1], path.nodes[j == path.nodes.Count - 1 ? 0 : j + 1] };
                    node.maxVelocityOnApproach = -1f;
                }
                foreach (var n in XapInterest(d)) { var iz = new GameObject("RustBuildApcInterest").AddComponent<PathInterestNode>(); iz.transform.position = V3(n); path.interestZones.Add(iz); }
                xapRuns.Add(new XapRun { Path = path });
            }
            foreach (var r in xapRuns) XapSpawn(r);
            xapTick = timer.Every(5f, XapCheck);
            return $"{xapRuns.Count} path(s), {XapAlive()} Bradley(s) spawned" + (noInterest > 0 ? $", {noInterest} without an interest node skipped" : "");
        }

        // spawn30: BradleyAPC picks its next goal with BasePath.GetRandomInterestNodeAwayFrom (an interest node at least 10 m
        // away, 20 tries); with one interest node (or all close together) every pick fails and the server logs "REturning
        // default interest zone" each time. Paths get at least three interest nodes spread along them (the map's own first).
        public static List<float[]> XapInterest(XapPath d)
        {
            var res = new List<float[]>(d.Interest);
            Func<float[], float[], float> dist = (a, b) => (float)Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[2] - b[2]) * (a[2] - b[2]));
            for (int guard = 0; guard < 8 && d.Nodes.Count >= 2; guard++)
            {
                bool spread = false;
                for (int i = 0; i < res.Count && !spread; i++) for (int j = i + 1; j < res.Count; j++) if (dist(res[i], res[j]) >= 25f) { spread = true; break; }
                if (res.Count >= 3 && spread) break;
                float[] best = null; float bd = -1f;
                foreach (var n in d.Nodes)
                {
                    float m = float.MaxValue; foreach (var r in res) m = Math.Min(m, dist(n, r));
                    if (res.Count == 0) m = 0f;
                    if (m > bd) { bd = m; best = n; }
                }
                if (best == null || (res.Count > 0 && bd < 15f)) break;
                res.Add(best);
            }
            return res;
        }

        private void XapSpawn(XapRun r)
        {
            r.Pending = false;
            if (r.Apc != null && !r.Apc.IsDestroyed) return;
            var zones = r.Path.interestZones;
            var at = zones.Count > 0 ? zones[URandom.Range(0, zones.Count)].transform.position : r.Path.nodes[0].transform.position;
            var apc = GameManager.server.CreateEntity("assets/prefabs/npc/m2bradley/bradleyapc.prefab", at) as BradleyAPC;
            if (apc == null) { PrintWarning("APC paths: the Bradley could not be created"); return; }
            apc.enableSaving = false;
            apc.Spawn();
            apc.pathLooping = true;
            apc.InstallPatrolPath(r.Path);
            r.Apc = apc;
            Puts($"APC paths: Bradley spawned at {at}");
        }

        private void XapCheck()
        {
            foreach (var r in xapRuns)
            {
                if (r.Pending || (r.Apc != null && !r.Apc.IsDestroyed && r.Apc.IsAlive())) continue;
                float min = Mathf.Max(0f, ConVar.Bradley.respawnDelayMinutes - ConVar.Bradley.respawnDelayVariance), max = ConVar.Bradley.respawnDelayMinutes + ConVar.Bradley.respawnDelayVariance;
                r.Pending = true; var rr = r;
                r.Respawn = timer.Once(URandom.Range(min, max) * 60f, () => XapSpawn(rr));
            }
        }

        private int XapAlive() { int n = 0; foreach (var r in xapRuns) if (r.Apc != null && !r.Apc.IsDestroyed) n++; return n; }

        private void XapUnload()
        {
            xapTick?.Destroy(); xapTick = null;
            foreach (var r in xapRuns)
            {
                r.Respawn?.Destroy();
                if (r.Apc != null && !r.Apc.IsDestroyed) r.Apc.Kill();
                if (r.Path != null) UObject.Destroy(r.Path.gameObject);
                foreach (var n in r.Path?.nodes ?? new List<BasePathNode>()) if (n != null) UObject.Destroy(n.gameObject);
                foreach (var n in r.Path?.interestZones ?? new List<PathInterestNode>()) if (n != null) UObject.Destroy(n.gameObject);
            }
            xapRuns.Clear();
        }
        #endregion
        //#endfeature

        //#feature ext-extras
        #region ext-extras (animals23): hack alarm, CH47 landing on map landing zones
        // Hack alarm: starting a locked crate hack sounds an alarm at the crate for 75 s. CH47 landing: a CH47 sent to a landing
        // target may come down to it (min hover height lowered within 45 m, checked every 10 s), so map-placed landing zones work.
        private Harmony xeHarmony; private static RustBuildHelper xeOwner;

        private string XeLoad()
        {
            XeUnload();
            xeOwner = this;
            try
            {
                xeHarmony = new Harmony("rustbuildhelper.ext.extras");
                if (Xc.HackAlarm) ExtPatch(xeHarmony, AccessTools.Method(typeof(HackableLockedCrate), "StartHacking"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XeHackPrefix)));
                if (Xc.Ch47Landing) ExtPatch(xeHarmony, AccessTools.Method(typeof(CH47HelicopterAIController), "SetLandingTarget"), postfix: new HarmonyMethod(typeof(RustBuildHelper), nameof(XeLandPostfix)));
            }
            catch (Exception ex) { PrintWarning("Extras: patches unavailable: " + ex.Message); return "failed"; }
            return (Xc.HackAlarm ? "hack alarm" : "") + (Xc.Ch47Landing ? (Xc.HackAlarm ? ", " : "") + "CH47 landing" : "");
        }

        private void XeUnload() { xeHarmony?.UnpatchAll("rustbuildhelper.ext.extras"); xeHarmony = null; }

        private static void XeHackPrefix(HackableLockedCrate __instance)
        {
            try
            {
                var alarm = GameManager.server.CreateEntity("assets/prefabs/io/electric/other/alarmsound.prefab", __instance.transform.position + new Vector3(0f, 2f, 0f), default(Quaternion), true) as IOEntity;
                if (alarm == null) return;
                alarm.enableSaving = false; alarm.Spawn();
                alarm.Invoke(() => { if (alarm != null && !alarm.IsDestroyed) alarm.Kill(); }, 75f);
                alarm.UpdateFromInput(100, 0);
            }
            catch { }
        }

        private static void XeLandPostfix(CH47HelicopterAIController __instance, Vector3 __0) => XeGuide(__instance, __0);
        private static void XeGuide(CH47HelicopterAIController ai, Vector3 target)
        {
            if (ai == null) return;
            ai.Invoke(() =>
            {
                if (ai == null || ai.IsDestroyed) return;
                if (Vector3.Distance(target, ai.transform.position) < 45f) { ai.SetMinHoverHeight(-5f); return; }
                XeGuide(ai, target);
            }, 10f);
        }
        #endregion
        //#endfeature

        //#feature boombox
        #region boombox23 — boombox radio stations
        // Boomboxes placed in RustBuild with a station: <boombox id index x y z prefab url name vol power="io|always"/> (Unity
        // world space). Like bmgjet's Stations plugin, the radio is set on the map's boombox (BoomBox.CurrentRadioIp + the
        // OnRadioIPChanged RPC), with its volume. "always" = the Reserved8 power flag the game gives static boomboxes, kept on,
        // and the boombox starts playing; "io" = it plays while its power input gets 10 power: it starts by itself when power
        // arrives (the game stops it when the power goes). Map boomboxes lose no condition while playing (config).
        // Config: "Boombox stations" in oxide/config/RustBuildHelper.json. Command: rustbuild.boombox [list|reload|play|stop].
        public class RbBoombox
        {
            public uint PrefabId; public float X, Y, Z; public string Prefab = "", Url = "", Name = ""; public float Vol = 1f; public bool Always;
        }

        // <boombox> settings (no game types: tested by the harness)
        public static List<RbBoombox> ParseBoomboxes(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbBoombox>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "boombox") continue;
                list.Add(new RbBoombox
                {
                    PrefabId = (uint)Num(e.Attr("id")), X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")),
                    Prefab = e.Attr("prefab") ?? "", Url = (e.Attr("url") ?? "").Trim(), Name = e.Attr("name") ?? "",
                    Vol = BbVolume((float)Num(e.Attr("vol"), 1)), Always = e.Attr("power") == "always"
                });
            }
            return list;
        }
        // DeployableBoomBox.Volume: 0.2-1 in 0.2 steps
        public static float BbVolume(float v) => Math.Min(1f, Math.Max(0.2f, (float)Math.Round(v / 0.2f) * 0.2f));
        // custom links must be http / https; built-in station ids (rustradio.facepunch.com ...) have no scheme
        public static bool BbUrlOk(string url)
        {
            if (string.IsNullOrEmpty(url) || url.IndexOf(' ') >= 0) return false;
            if (url.IndexOf("://", StringComparison.Ordinal) < 0) return url.IndexOf('.') > 0;
            Uri u;
            return Uri.TryCreate(url, UriKind.Absolute, out u) && (u.Scheme == "http" || u.Scheme == "https") && u.Host.Length > 0;
        }

        private class BbConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Map boomboxes lose no condition while playing")] public bool NoDecay = true;
            [JsonProperty("IO boomboxes start playing when power arrives")] public bool AutoPlay = true;
            [JsonProperty("Always-powered boomboxes start playing on server start")] public bool AlwaysPlay = true;
            [JsonProperty("Seconds between power checks")] public float CheckSeconds = 2f;
            [JsonProperty("Match distance (m) between the map position and the boombox")] public float MatchDistance = 0.5f;
        }
        private BbConfig bbConfig = new BbConfig();
        private class BbLive { public DeployableBoomBox Box; public RbBoombox Set; public bool LastPowered; }
        private readonly List<BbLive> bbLive = new List<BbLive>();
        private Timer bbTimer;
        private string bbStatus = "not loaded yet";
        private static readonly System.Reflection.PropertyInfo BbRadioProp = typeof(BoomBox).GetProperty("CurrentRadioIp");

        private void BbLoad()
        {
            bbConfig = config.Boombox ?? (config.Boombox = new BbConfig());   // plug36: in the main config
            bbTimer?.Destroy(); bbTimer = null;
            bbLive.Clear();
            if (!bbConfig.Enabled) { bbStatus = "off (config)"; return; }
            var sets = new List<RbBoombox>();
            string info;
            byte[] blob = null;
            try { blob = LoadBlob(out info); } catch (Exception ex) { PrintError("Boomboxes: reading the RustBuild data failed: " + ex.Message); }
            if (blob != null) { string err; sets = ParseBoomboxes(blob, out err); if (err != null) PrintWarning("Boomboxes: " + err); }
            var byPrefab = new Dictionary<uint, List<DeployableBoomBox>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var bb = bn as DeployableBoomBox;
                if (bb == null || bb.IsDestroyed || bb.net == null || bb.OwnerID != 0) continue;
                List<DeployableBoomBox> l;
                if (!byPrefab.TryGetValue(bb.prefabID, out l)) byPrefab[bb.prefabID] = l = new List<DeployableBoomBox>();
                l.Add(bb);
            }
            int missing = 0, bad = 0;
            var used = new HashSet<DeployableBoomBox>();
            foreach (var s in sets)
            {
                if (s.Url.Length > 0 && !BbUrlOk(s.Url)) { bad++; PrintWarning($"Boomboxes: skipped the link \"{s.Url}\" (must be http:// or https://)"); s.Url = ""; }
                DeployableBoomBox hit = null; List<DeployableBoomBox> cands;
                if (byPrefab.TryGetValue(s.PrefabId, out cands))
                {
                    var pos = new List<float[]>(cands.Count);
                    foreach (var c in cands) { var p = c.transform.position; pos.Add(used.Contains(c) ? null : new[] { p.x, p.y, p.z }); }
                    int k = Nearest(pos, s.X, s.Y, s.Z, bbConfig.MatchDistance);
                    if (k >= 0) hit = cands[k];
                }
                if (hit == null) { missing++; PrintWarning($"Boomboxes: no boombox {s.Prefab} at ({s.X:0.0}, {s.Y:0.0}, {s.Z:0.0})"); continue; }
                used.Add(hit);
                var live = new BbLive { Box = hit, Set = s };
                BbApply(live);
                bbLive.Add(live);
            }
            if (bbLive.Count > 0) bbTimer = timer.Every(Math.Max(0.5f, bbConfig.CheckSeconds), BbCheck);
            bbStatus = $"{bbLive.Count} boombox(es){(missing > 0 ? $", {missing} not found" : "")}{(bad > 0 ? $", {bad} bad link(s)" : "")}";
            Puts("Boomboxes: " + bbStatus);
        }

        private void BbSetRadio(DeployableBoomBox bb, string url)
        {
            var bc = bb.BoxController;
            if (bc == null || string.IsNullOrEmpty(url)) return;
            bool on = bb.IsOn();
            if (on) bc.ServerTogglePlay(false);
            BbRadioProp?.SetValue(bc, url, null);
            bc.AssignedRadioBy = 0;
            var m = typeof(BaseEntity).GetMethod("ClientRPC", new[] { typeof(RpcTarget), typeof(string) });   // by reflection, see TpRpc
            m?.Invoke(bb, new object[] { RpcTarget.NetworkGroup("OnRadioIPChanged"), url });
            if (on) bc.ServerTogglePlay(true);
            bb.SendNetworkUpdate();
        }

        private void BbApply(BbLive l)
        {
            var bb = l.Box; var s = l.Set;
            if (bb == null || bb.IsDestroyed || bb.BoxController == null) return;
            if (bbConfig.NoDecay) bb.BoxController.ConditionLossRate = 0f;
            BbSetRadio(bb, s.Url);
            bb.Volume = BbVolume(s.Vol);
            if (s.Always)
            {
                BbPowerFlag(bb, true);
                if (bbConfig.AlwaysPlay) bb.BoxController.ServerTogglePlay(true);
            }
            else
            {
                // static boomboxes are powered by the game itself: in IO mode the power input decides
                if (bb.IsStatic)
                {
                    BbPowerFlag(bb, false);
                    var up = bb.inputs != null && bb.inputs.Length > 0 ? bb.inputs[0].connectedTo.Get() : null;
                    if (up != null) up.MarkDirtyForceUpdateOutputs();
                }
                if (bbConfig.AutoPlay && bb.HasFlag(BaseEntity.Flags.Reserved8)) bb.BoxController.ServerTogglePlay(true);
            }
            l.LastPowered = bb.HasFlag(BaseEntity.Flags.Reserved8);
        }

        private void BbCheck()
        {
            foreach (var l in bbLive)
            {
                var bb = l.Box;
                if (bb == null || bb.IsDestroyed || bb.BoxController == null) continue;
                bool p = bb.HasFlag(BaseEntity.Flags.Reserved8);
                if (l.Set.Always)
                {
                    // a power update (wire unplugged) cleared the flag: power it again and keep it playing
                    if (!p) { BbPowerFlag(bb, true); if (bbConfig.AlwaysPlay) bb.BoxController.ServerTogglePlay(true); }
                    p = true;
                }
                else if (p && !l.LastPowered && bbConfig.AutoPlay && !bb.IsOn()) bb.BoxController.ServerTogglePlay(true);
                l.LastPowered = p;
            }
        }

        // the game's own way of setting a flag (DeployableBoomBox.ServerInit for static boomboxes)
        private static void BbPowerFlag(DeployableBoomBox bb, bool on)
        {
            using (var scope = bb.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate)) scope.Set(BaseEntity.Flags.Reserved8, on);
        }

        private void BbUnload() { bbTimer?.Destroy(); bbTimer = null; bbLive.Clear(); }

        [ConsoleCommand("rustbuild.boombox")]
        private void CmdBoombox(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "list");
            if (a != "list" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "reload") { LoadConfig(); BbLoad(); }
            else if (a == "play" || a == "stop")
                foreach (var l in bbLive) if (l.Box != null && !l.Box.IsDestroyed && (a == "stop" || l.Box.HasFlag(BaseEntity.Flags.Reserved8))) l.Box.BoxController.ServerTogglePlay(a == "play");
            var sb = new StringBuilder("RustBuildHelper boomboxes: " + bbStatus);
            foreach (var l in bbLive)
            {
                var bb = l.Box; var s = l.Set;
                if (bb == null || bb.IsDestroyed) { sb.Append($"\n  {s.Prefab} (gone)"); continue; }
                string radio = BbRadioProp?.GetValue(bb.BoxController, null) as string ?? "";
                sb.Append($"\n  {bb.ShortPrefabName} {bb.net.ID.Value} at {bb.transform.position.ToString("0")}: {(s.Name.Length > 0 ? s.Name + " " : "")}{radio} vol {bb.Volume:0.0} {(s.Always ? "always powered" : "IO power")} {(bb.IsOn() ? "playing" : bb.HasFlag(BaseEntity.Flags.Reserved8) ? "stopped" : "no power")}");
            }
            arg.ReplyWith(sb.ToString());
        }
        #endregion
        //#endfeature

        //#feature uwlab
        #region uwlab23 — underwater labs: the modules' own crate / NPC spawners off
        // Underwater lab modules carry the game's own spawners (crate spawn groups, underwater dwellers) inside their prefabs, so a
        // map always gets them. RustBuild's Underwater Lab Generator can mark a lab "no crates" / "no NPCs": the RustBuild data then
        // holds <uwlabs><lab id x y z loot npc x0 y0 z0 x1 y1 z1 …/></uwlabs> (lab monument + the lab's world box). On server start
        // every spawn group / individual spawner inside such a box is switched off (SpawnGroup.SetIsSpawningActive(false),
        // IndividualSpawner.isSpawnerActive) and what it spawned is removed (Clear); NPC groups = SpawnGroup.DoesGroupContainNPCs /
        // an NPC entity prefab, the rest count as crates. Unload switches them back on. rustbuild.uwlabs [apply]: status / again.
        public class RbUwLab { public float X0, Y0, Z0, X1, Y1, Z1; public bool Loot = true, Npcs = true; }

        public static List<RbUwLab> ParseUwLabs(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbUwLab>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "uwlabs") continue;
                foreach (var b in e.Kids)
                {
                    if (b.Name != "lab") continue;
                    var r = new RbUwLab
                    {
                        X0 = (float)Num(b.Attr("x0")), Y0 = (float)Num(b.Attr("y0")), Z0 = (float)Num(b.Attr("z0")), X1 = (float)Num(b.Attr("x1")), Y1 = (float)Num(b.Attr("y1")), Z1 = (float)Num(b.Attr("z1")),
                        Loot = b.Attr("loot") != "0", Npcs = b.Attr("npc") != "0",
                    };
                    if (r.X1 > r.X0 && r.Z1 > r.Z0 && (!r.Loot || !r.Npcs)) list.Add(r);
                }
            }
            return list;
        }

        public static RbUwLab UwLabAt(List<RbUwLab> labs, float x, float y, float z, float margin = 1f)
        {
            foreach (var l in labs)
                if (x >= l.X0 - margin && x <= l.X1 + margin && y >= l.Y0 - margin && y <= l.Y1 + margin && z >= l.Z0 - margin && z <= l.Z1 + margin) return l;
            return null;
        }

        private readonly List<SpawnGroup> uwOffGroups = new List<SpawnGroup>();
        private readonly List<IndividualSpawner> uwOffSingles = new List<IndividualSpawner>();
        private string uwStatus = "not run yet";
        private static readonly System.Reflection.FieldInfo uwGroupsField = typeof(SpawnHandler).GetField("SpawnGroups", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo uwActiveField = typeof(IndividualSpawner).GetField("isSpawnerActive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        private void UwLabsApply(BasePlayer caller)
        {
            UwLabsRestore();
            if (!config.UwLabSpawners) { uwStatus = "off in the config"; return; }
            var labs = new List<RbUwLab>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; labs = ParseUwLabs(blob, out err); if (err != null) PrintWarning("Underwater labs: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the underwater lab settings failed: " + ex.Message); }
            if (labs.Count == 0) { uwStatus = "the map has no underwater labs with spawners off"; Reply(caller, "uwlabs: " + uwStatus); return; }
            var handler = SingletonComponent<SpawnHandler>.Instance;
            var groups = handler == null ? null : uwGroupsField?.GetValue(handler) as System.Collections.IEnumerable;
            if (groups == null) { uwStatus = "no spawn handler"; PrintWarning("Underwater labs: " + uwStatus); return; }
            int loot = 0, npcs = 0;
            foreach (var o in groups)
            {
                var mb = o as MonoBehaviour;
                if (mb == null) continue;
                var p = mb.transform.position;
                var lab = UwLabAt(labs, p.x, p.y, p.z);
                if (lab == null) continue;
                var sg = o as SpawnGroup; var ind = o as IndividualSpawner;
                bool npc = sg != null ? sg.DoesGroupContainNPCs() : ind != null && (ind.entityPrefab?.Get()?.GetComponent<BaseCombatEntity>()?.IsNpc ?? false);
                if (npc ? lab.Npcs : lab.Loot) continue;
                if (sg != null) { sg.SetIsSpawningActive(false); sg.Clear(); uwOffGroups.Add(sg); }
                else if (ind != null) { uwActiveField?.SetValue(ind, false); ind.Clear(); uwOffSingles.Add(ind); }
                else continue;
                if (npc) npcs++; else loot++;
            }
            uwStatus = $"{labs.Count} lab(s): {loot} crate spawner(s) and {npcs} NPC spawner(s) switched off";
            Puts("Underwater labs: " + uwStatus);
            Reply(caller, "uwlabs: " + uwStatus);
        }

        private void UwLabsRestore()
        {
            foreach (var g in uwOffGroups) if (g != null) g.SetIsSpawningActive(true);
            foreach (var s in uwOffSingles) if (s != null) uwActiveField?.SetValue(s, true);
            uwOffGroups.Clear(); uwOffSingles.Clear();
        }

        // rustbuild.uwlabs [apply]: status, or switch the marked labs' spawners off again
        [ConsoleCommand("rustbuild.uwlabs")]
        private void CmdUwLabs(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "apply") UwLabsApply(null);
            arg.ReplyWith("RustBuildHelper underwater labs: " + uwStatus);
        }
        #endregion
        //#endfeature

        //#feature spawn
        #region spawn30 — safe player spawns, Outpost / Bandit Camp respawn points
        // New players (no bag) get ServerMgr.FindSpawnPoint → SpawnHandler.GetSpawnPoint: 60 samples of the CharacterSpawn
        // distribution (mainland beach next to the ocean, tier 0/1, temperate / tundra, no cliff …), refused within 50 m of a
        // monument. A map without such beach has an empty distribution and the game puts the player at the camera (0, 0, 0),
        // inside the terrain ("Couldn't find an appropriate spawnpoint"). Oxide hook OnFindSpawnPoint (called first): when the
        // game's own sampling finds nothing, the plugin gives a safe spot instead: a ticked Outpost / Bandit Camp respawn point,
        // else a dry beach (or low shore) on the mainland above the sea, away from monuments, roads, rivers and cliffs, checked
        // against rocks and buildings (the first thing under it is the terrain, nothing within 0.6 m). Spots are found once
        // (about 6 m grid) and reused.
        // Monument respawn points: <monspawn x y z rx ry rz prefab/> (Inspector ▸ Server settings ▸ Players can spawn here on the
        // Outpost / Bandit Camp). The vanilla Outpost already has a StaticRespawnArea (staticrespawnzonecompound_vanilla, 16
        // spawn transforms inside the monument) that only players the server authorised may use (requireAuth): it is opened to
        // every player (shown on the death screen like a sleeping bag everyone has) and closed again on unload. A monument
        // without one (Bandit Camp) gets the game's softcore prefab spawned with its transform, not saved, removed on unload.
        // rustbuild.spawn [test N | reload].
        public class RbMonSpawn { public string Prefab = ""; public float X, Y, Z, RX, RY, RZ; }

        public static List<RbMonSpawn> ParseMonSpawns(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbMonSpawn>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
                if (e.Name == "monspawn")
                    list.Add(new RbMonSpawn { Prefab = e.Attr("prefab") ?? "", X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")), RX = (float)Num(e.Attr("rx")), RY = (float)Num(e.Attr("ry")), RZ = (float)Num(e.Attr("rz")) });
            return list;
        }

        private const string SpCompound = "assets/prefabs/misc/playerspawn/staticrespawnzonecompound_vanilla.prefab", SpCompoundSoft = "assets/prefabs/gamemodes/softcore/staticrespawnzonecompound.prefab", SpBandit = "assets/prefabs/gamemodes/softcore/staticrespawnzonebandit.prefab";
        private const int SpBadTopo = TerrainTopology.CLIFF | TerrainTopology.CLIFFSIDE | TerrainTopology.MONUMENT | TerrainTopology.ROAD | TerrainTopology.ROADSIDE | TerrainTopology.RIVER | TerrainTopology.RIVERSIDE | TerrainTopology.LAKE | TerrainTopology.LAKESIDE | TerrainTopology.SWAMP | TerrainTopology.RAIL | TerrainTopology.RAILSIDE | TerrainTopology.BUILDING;
        private readonly List<StaticRespawnArea> spAreas = new List<StaticRespawnArea>();
        private readonly Dictionary<StaticRespawnArea, bool[]> spOpened = new Dictionary<StaticRespawnArea, bool[]>();   // game's own area -> requireAuth, allowHostileSpawns
        private List<Vector3> spBeach, spShore, spLand;
        private string spStatus = "not run yet";
        private int spGiven, spGameMiss;

        private static float SpGameDensity()
        {
            try
            {
                var sh = SingletonComponent<SpawnHandler>.Instance;
                var dist = sh == null ? null : AccessTools.Field(typeof(SpawnHandler), "CharDistribution")?.GetValue(sh);
                var f = dist == null ? null : AccessTools.Field(dist.GetType(), "Density");
                return f == null ? -1f : Convert.ToSingle(f.GetValue(dist));
            }
            catch { return -1f; }
        }

        private void SpLoad()
        {
            SpUnload();
            float density = SpGameDensity();
            int ok = 0; for (int i = 0; i < 40; i++) if (SpawnHandler.GetSpawnPoint() != null) ok++;
            var parts = new List<string>();
            float area = density >= 0f ? density * World.Size * World.Size : -1f;
            parts.Add(area >= 0f ? $"the game's beach spawn area {area:0} m², {ok}/40 test spawns found" : $"{ok}/40 test spawns found");
            if (config.MonSpawns)
            {
                var marks = new List<RbMonSpawn>();
                try { string info; byte[] blob = LoadBlob(out info); if (blob != null) { string err; marks = ParseMonSpawns(blob, out err); if (err != null) PrintWarning("Spawns: " + err); } }
                catch (Exception ex) { PrintError("Reading the monument spawn points failed: " + ex.Message); }
                foreach (var m in marks) SpMonument(m);
                if (marks.Count > 0) parts.Add($"{spAreas.Count}/{marks.Count} monument respawn point(s)");
            }
            if (ok < 20 && config.SpawnSafety) { SpFindSpots(); parts.Add($"safe spots: {spBeach.Count} beach, {spShore.Count} shore, {spLand.Count} other land"); }
            spStatus = string.Join(", ", parts);
            Puts("Spawns: " + spStatus + (ok < 20 && config.SpawnSafety ? " - new players get a safe spot when the game finds none" : ""));
        }

        private void SpMonument(RbMonSpawn m)
        {
            bool bandit = m.Prefab.IndexOf("bandit_town", StringComparison.OrdinalIgnoreCase) >= 0;
            var pos = new Vector3(m.X, m.Y, m.Z); var rot = Quaternion.Euler(m.RX, m.RY, m.RZ);
            // the monument's own respawn point (the vanilla Outpost has one, closed to players the server did not authorise)
            foreach (var own in StaticRespawnArea.staticRespawnAreas)
            {
                if (own == null || own.IsDestroyed || spAreas.Contains(own) || Vector3.Distance(own.transform.position, pos) > 150f) continue;
                if (!spOpened.ContainsKey(own)) spOpened[own] = new[] { own.requireAuth, own.allowHostileSpawns };
                own.requireAuth = false; own.allowHostileSpawns = config.MonSpawnHostile;
                own.SendNetworkUpdate();
                spAreas.Add(own);
                if (config.Verbose) Puts($"Spawns: {own.niceName} respawn point of the monument opened to every player");
                return;
            }
            StaticRespawnArea area = null;
            foreach (var path in bandit ? new[] { SpBandit } : new[] { SpCompound, SpCompoundSoft })
            {
                var ent = GameManager.server.CreateEntity(path, pos, rot);
                area = ent as StaticRespawnArea;
                if (area != null) break;
                if (ent != null) ent.Kill();
            }
            if (area == null) { PrintWarning($"Spawns: this server has no respawn point prefab for {(bandit ? "the Bandit Camp" : "the Outpost")}"); return; }
            area.enableSaving = false;
            area.requireAuth = false;
            area.allowHostileSpawns = config.MonSpawnHostile;
            area.niceName = bandit ? "Bandit Camp" : "Outpost";
            area.Spawn();
            // the softcore Bandit Camp points sit at ground level, some under the camp's walkways: those are lifted onto the walkway
            if (area.spawnAreas != null)
                foreach (var t in area.spawnAreas)
                {
                    RaycastHit hit;
                    if (t == null || !Physics.CheckSphere(t.position + Vector3.up * 1f, 0.4f, Rust.Layers.Solid & ~Rust.Layers.Mask.Terrain, QueryTriggerInteraction.Ignore)) continue;
                    if (Physics.Raycast(t.position + Vector3.up * 4f, Vector3.down, out hit, 5f, Rust.Layers.Solid, QueryTriggerInteraction.Ignore) && hit.point.y > t.position.y + 0.05f)
                        t.position = hit.point + Vector3.up * 0.05f;
                }
            if (area.spawnAreas != null)   // still inside something: use a free point of the same area instead
            {
                Func<Transform, bool> free = t => t != null && !Physics.CheckSphere(t.position + Vector3.up * 1f, 0.4f, Rust.Layers.Solid & ~Rust.Layers.Mask.Terrain, QueryTriggerInteraction.Ignore);
                var good = new List<Vector3>(); foreach (var t in area.spawnAreas) if (free(t)) good.Add(t.position);
                if (good.Count > 0) for (int i = 0; i < area.spawnAreas.Length; i++) if (area.spawnAreas[i] != null && !free(area.spawnAreas[i])) area.spawnAreas[i].position = good[i % good.Count];
            }
            spAreas.Add(area);
            if (config.Verbose && area.spawnAreas != null) foreach (var t in area.spawnAreas) if (t != null) Puts($"Spawns: {area.niceName} spawn transform at {t.position} ({Vector3.Distance(t.position, pos):0} m from the monument)");
        }

        // dry mainland shore spots, beach first; found once
        private void SpFindSpots()
        {
            if (spBeach != null) return;
            spBeach = new List<Vector3>(); spShore = new List<Vector3>(); spLand = new List<Vector3>();
            if (TerrainMeta.HeightMap == null || TerrainMeta.TopologyMap == null) return;
            float half = World.Size * 0.5f, sea = WaterSystem.OceanLevel;
            var mons = UObject.FindObjectsByType<MonumentInfo>(FindObjectsSortMode.None);
            for (float x = -half + 3f; x < half; x += 6f)
                for (float z = -half + 3f; z < half; z += 6f)
                {
                    var p = new Vector3(x, 0f, z);
                    p.y = TerrainMeta.HeightMap.GetHeight(p);
                    if (p.y < sea + 0.6f || p.y > sea + 80f) continue;
                    int t = TerrainMeta.TopologyMap.GetTopology(p);
                    if ((t & (SpBadTopo & ~(TerrainTopology.CLIFF | TerrainTopology.CLIFFSIDE))) != 0) continue;
                    float slope = TerrainMeta.HeightMap.GetSlope(p);
                    if (slope > 30f) continue;
                    bool near = false; foreach (var m in mons) if (m != null && m.Distance(p) < 50f) { near = true; break; }
                    if (near) continue;
                    // beach: the game's own kind of spot; shore: low ground next to the sea; land: any gentle dry ground (steep-coast maps)
                    bool clean = (t & SpBadTopo) == 0 && (t & TerrainTopology.MAINLAND) != 0 && slope <= 25f && p.y <= sea + 30f;
                    if (clean && (t & TerrainTopology.BEACH) != 0) spBeach.Add(p);
                    else if (clean && (t & (TerrainTopology.OCEANSIDE | TerrainTopology.BEACHSIDE)) != 0) spShore.Add(p);
                    else if (slope <= 20f && (t & (TerrainTopology.CLIFF | TerrainTopology.CLIFFSIDE)) == 0) spLand.Add(p);
                }
        }

        // the ground is the first thing under the spot and nothing stands on it
        private static bool SpClear(Vector3 p, out Vector3 at)
        {
            at = p;
            RaycastHit hit;
            if (!Physics.Raycast(p + Vector3.up * 50f, Vector3.down, out hit, 80f, Rust.Layers.Solid, QueryTriggerInteraction.Ignore)) return false;
            if (hit.collider == null || hit.collider.gameObject.layer != (int)Rust.Layer.Terrain) return false;
            at = hit.point + Vector3.up * 0.1f;
            if (at.y < WaterSystem.OceanLevel + 0.4f) return false;
            return !Physics.CheckSphere(at + Vector3.up * 1f, 0.6f, Rust.Layers.Solid & ~Rust.Layers.Mask.Terrain, QueryTriggerInteraction.Ignore);
        }

        private BasePlayer.SpawnPoint SpSafe()
        {
            spAreas.RemoveAll(a => a == null || a.IsDestroyed);
            if (spAreas.Count > 0 && config.MonSpawnNew)
            {
                var a = spAreas[URandom.Range(0, spAreas.Count)];
                Vector3 pos; Quaternion rot; a.GetSpawnPos(out pos, out rot);
                return new BasePlayer.SpawnPoint { pos = pos, rot = rot };
            }
            SpFindSpots();
            foreach (var l in new[] { spBeach, spShore, spLand })
            {
                if (l == null || l.Count == 0) continue;
                for (int i = 0; i < 25; i++)
                {
                    var p = l[URandom.Range(0, l.Count)];
                    p.x += URandom.Range(-2.5f, 2.5f); p.z += URandom.Range(-2.5f, 2.5f);
                    p.y = TerrainMeta.HeightMap.GetHeight(p);
                    Vector3 at;
                    if (SpClear(p, out at)) return new BasePlayer.SpawnPoint { pos = at, rot = Quaternion.Euler(0f, URandom.Range(0f, 360f), 0f) };
                }
            }
            if (spAreas.Count > 0) { Vector3 pos; Quaternion rot; spAreas[0].GetSpawnPos(out pos, out rot); return new BasePlayer.SpawnPoint { pos = pos, rot = rot }; }
            return null;
        }

        // Oxide hook, called before the game looks for a spawn point (players without a bag, respawns without a choice)
        private object OnFindSpawnPoint(BasePlayer player)
        {
            if (!config.SpawnSafety || (player != null && player.IsInTutorial) || SingletonComponent<SpawnHandler>.Instance == null) return null;
            for (int i = 0; i < 3; i++) if (SpawnHandler.GetSpawnPoint() != null) return null;   // the game finds one itself
            spGameMiss++;
            var sp = SpSafe();
            if (sp == null) return null;
            spGiven++;
            if (config.Verbose || spGiven <= 3) Puts($"Spawns: the game found no beach spawn point{(player != null ? " for " + player.displayName : "")}; safe spot at {sp.pos} ({MapHelper.PositionToString(sp.pos)})");
            return sp;
        }

        private void SpUnload()
        {
            foreach (var a in spAreas)
            {
                if (a == null || a.IsDestroyed) continue;
                bool[] was;
                if (spOpened.TryGetValue(a, out was)) { a.requireAuth = was[0]; a.allowHostileSpawns = was[1]; a.SendNetworkUpdate(); }
                else a.Kill();
            }
            spAreas.Clear(); spOpened.Clear();
        }

        // rustbuild.spawn [test N | reload]: status; test = N spawn point searches through the server (this hook included)
        [ConsoleCommand("rustbuild.spawn")]
        private void CmdSpawn(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            string a = arg.GetString(0, "");
            if (a == "reload") SpLoad();
            if (a == "test")
            {
                int n = Mathf.Clamp(arg.GetInt(1, 200), 1, 5000), origin = 0, inside = 0, wet = 0, game = 0;
                for (int i = 0; i < n; i++) if (SpawnHandler.GetSpawnPoint() != null) game++;
                int given0 = spGiven;
                for (int i = 0; i < n; i++)
                {
                    var sp = ServerMgr.FindSpawnPoint(null, 0uL);
                    if (sp == null || sp.pos.sqrMagnitude < 1f) { origin++; continue; }
                    if (TerrainMeta.HeightMap != null && sp.pos.y < TerrainMeta.HeightMap.GetHeight(sp.pos) - 0.3f) inside++;
                    if (sp.pos.y < WaterSystem.OceanLevel) wet++;
                }
                arg.ReplyWith($"RustBuildHelper spawns: the game's own search found a spot {game}/{n} times; server search x{n}: {origin} at the map centre, {inside} inside the terrain, {wet} under water, {spGiven - given0} safe spots given by the plugin. {spStatus}");
                return;
            }
            arg.ReplyWith($"RustBuildHelper spawns: {spStatus}; {spGiven} safe spot(s) given, the game missed {spGameMiss} time(s); {spAreas.Count} monument respawn point(s)");
        }
        #endregion
        //#endfeature

        //#feature tropical
        #region tropic34 â€” tropical map (deepsea.terrain_everywhere)
        // The map's tropical flag (Rust Build: Tools > Map > Tropical Map): the protected data block's "tropical" entry (one byte;
        // readable when the block has no password) or <tropical on="1"/> in the RustBuild data. The game's replicated convar
        // deepsea.terrain_everywhere draws the whole map with the deep-sea islands' tropical terrain (white sand) and foliage,
        // clients included. The server extension sets it from the block itself while the map loads; the plugin only sets it
        // when the map is tropical and it is still off (never twice), and puts it back on unload. rustbuild.tropical
        public const string TropicConvar = "deepsea.terrain_everywhere";

        // <tropical on="1"/> in the RustBuild data: true / false, null = not in it
        public static bool? ParseTropical(byte[] blob)
        {
            string xml = blob == null ? null : Gunzip(blob);
            if (xml == null || xml.IndexOf("<tropical", StringComparison.Ordinal) < 0) return null;
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); } catch { return null; }
            if (root == null || root.Name != "RustBuildData") return null;
            foreach (var k in root.Kids) if (k.Name == "tropical") return Num(k.Attr("on") ?? "1") != 0;
            return null;
        }

        // the protected block's "tropical" entry: null when absent or the block is password protected
        public static bool? BlockTropical(byte[] b)
        {
            bool? val = null; bool locked = false;
            try
            {
                int i = 0;
                while (i < b.Length)
                {
                    ulong key = TVarint(b, ref i); int wt = (int)(key & 7);
                    if (wt == 0) { TVarint(b, ref i); continue; }
                    if (wt == 1) { i += 8; continue; }
                    if (wt == 5) { i += 4; continue; }
                    if (wt != 2) break;
                    int len = (int)TVarint(b, ref i);
                    if ((key >> 3) == 4)
                    {
                        string name = null; byte[] data = null;
                        int j = i, end = i + len;
                        while (j < end)
                        {
                            ulong k2 = TVarint(b, ref j); int w2 = (int)(k2 & 7);
                            if (w2 == 0) { TVarint(b, ref j); continue; }
                            if (w2 != 2) break;
                            int l2 = (int)TVarint(b, ref j);
                            if ((k2 >> 3) == 1) name = Encoding.UTF8.GetString(b, j, l2);
                            else if ((k2 >> 3) == 2) { data = new byte[l2]; Buffer.BlockCopy(b, j, data, 0, l2); }
                            j += l2;
                        }
                        if (name == "validator" && (data == null || Encoding.ASCII.GetString(data) != "validator")) locked = true;
                        if (name == "tropical" && data != null && data.Length > 0) val = data[0] != 0;
                    }
                    i += len;
                }
            }
            catch { return null; }
            return locked ? null : val;
        }

        private static ulong TVarint(byte[] b, ref int i) { ulong v = 0; int sh = 0; while (true) { byte x = b[i++]; v |= (ulong)(x & 0x7f) << sh; if ((x & 0x80) == 0) return v; sh += 7; } }
        private const string TropicBlock = "rust" + "edit";   // the protected data block
        private bool tropicSetByUs;
        private string tropicStatus = "not run yet";

        private static string TropicGet()
        {
            var c = ConsoleSystem.Index.Server.Find(TropicConvar);
            return c == null ? null : c.String;
        }

        private void TropicLoad()
        {
            if (!config.Tropical) { tropicStatus = "off (config)"; return; }   // plug36
            bool? block = null, data = null;
            try
            {
                int n; bool f;
                var maps = RbMaps(out n, out f);
                if (maps != null) foreach (var m in maps) if (m != null && m.name == TropicBlock && m.data != null) { block = BlockTropical(m.data); break; }
                string info; byte[] blob = LoadBlob(out info);
                data = ParseTropical(blob);
            }
            catch (Exception ex) { PrintError("Reading the tropical map setting failed: " + ex.Message); }
            bool tropical = block ?? data ?? false;
            string cur = TropicGet();
            if (cur == null) { tropicStatus = "this game version has no " + TropicConvar; if (tropical) PrintWarning("Tropical map: " + tropicStatus); return; }
            if (!tropical) { tropicStatus = "the map is not a tropical map (" + TropicConvar + " " + cur + ")"; return; }
            if (cur.Equals("true", StringComparison.OrdinalIgnoreCase) || cur == "1") { tropicStatus = "tropical map: " + TropicConvar + " was already on"; Puts("Tropical map: the tropical look is already on"); return; }
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), TropicConvar, "1");
            tropicSetByUs = true;
            tropicStatus = "tropical map: " + TropicConvar + " turned on by the plugin (" + (block.HasValue ? "protected data" : "RustBuild data") + ")";
            Puts("Tropical map: the tropical look is on (" + TropicConvar + " true)");
        }

        private void TropicUnload()
        {
            if (!tropicSetByUs) return;
            tropicSetByUs = false;
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), TropicConvar, "0");
        }

        [ConsoleCommand("rustbuild.tropical")]
        private void CmdTropical(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            arg.ReplyWith("RustBuildHelper tropical map: " + tropicStatus + "; " + TropicConvar + " = " + (TropicGet() ?? "missing"));
        }
        #endregion
        //#endfeature

        //#feature sprays
        #region skin37 — map spray decals (size, no rain / decay)
        // Spray decals placed in the map (spray.decal.prefab, SprayCanSpray_Decal) spawn as map entities. The game networks a spray's
        // size only when SprayCan.CreateSpray sets networkEntityScale, kills sprays outdoors when it rains (RainCheck) and lets them
        // decay (SprayDecay, spray.duration): map sprays get networkEntityScale with their map scale (1, s, s) and are kept from rain
        // and decay; water / damage still remove them. Their skin (built-in or workshop spray) comes from the entity records
        // (ApplyAll). rustbuild.sprays [apply]
        public const string SprayPrefab = "assets/prefabs/tools/spraycan/sprays/spray.decal.prefab";
        private static readonly HashSet<ulong> sprKept = new HashSet<ulong>();
        private Harmony sprHarmony;
        private string sprStatus = "not run yet";

        private void SprayApply(BasePlayer caller)
        {
            sprKept.Clear();
            if (!config.Sprays) { sprStatus = "off (config)"; return; }
            var spots = new List<PrefabData>();
            uint id = StringPool.Get(SprayPrefab);
            var prefabs = World.Serialization?.world?.prefabs;
            if (prefabs != null) foreach (var pd in prefabs) if (pd != null && pd.id == id) spots.Add(pd);
            if (spots.Count == 0) { sprStatus = "the map has no sprays"; Reply(caller, "sprays: " + sprStatus); return; }
            if (sprHarmony == null)
            {
                try
                {
                    sprHarmony = new Harmony("rustbuildhelper.sprays");
                    sprHarmony.Patch(AccessTools.Method(typeof(SprayCanSpray), "RainCheck"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(SprRainPrefix)));
                    sprHarmony.Patch(AccessTools.Method(typeof(DecayEntity), "DecayTick", new[] { typeof(bool) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(SprDecayPrefix)));
                }
                catch (Exception ex) { PrintWarning("Map sprays: game patches unavailable, rain / decay may remove them: " + ex.Message); }
            }
            int found = 0, scaled = 0;
            var used = new HashSet<PrefabData>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var e = bn as SprayCanSpray_Decal;
                if (e == null || e.IsDestroyed || e.net == null) continue;
                PrefabData best = null; float bd = 0.1f;
                foreach (var pd in spots) { if (used.Contains(pd)) continue; float d = Vector3.Distance(e.transform.position, new Vector3(pd.position.x, pd.position.y, pd.position.z)); if (d < bd) { bd = d; best = pd; } }
                if (best == null) continue;
                used.Add(best); found++;
                sprKept.Add(e.net.ID.Value);
                var sc = new Vector3(best.scale.x, best.scale.y, best.scale.z);
                if (sc.sqrMagnitude < 1e-6f) sc = Vector3.one;
                if (!e.networkEntityScale || (e.transform.localScale - sc).sqrMagnitude > 1e-6f)
                {
                    e.networkEntityScale = true; e.transform.localScale = sc; e.SendNetworkUpdateImmediate();
                    if ((sc - Vector3.one).sqrMagnitude > 1e-6f) scaled++;
                }
            }
            sprStatus = $"{found} of {spots.Count} map spray(s) found, {scaled} resized, kept from rain and decay";
            Puts("Map sprays: " + sprStatus);
            Reply(caller, "sprays: " + sprStatus);
        }

        private static bool SprRainPrefix(SprayCanSpray __instance)
        {
            try { return __instance == null || __instance.net == null || !sprKept.Contains(__instance.net.ID.Value); } catch { return true; }
        }
        private static bool SprDecayPrefix(DecayEntity __instance)
        {
            try { return !(__instance is SprayCanSpray) || __instance.net == null || !sprKept.Contains(__instance.net.ID.Value); } catch { return true; }
        }

        private void SprayUnload()
        {
            sprHarmony?.UnpatchAll("rustbuildhelper.sprays"); sprHarmony = null;
            sprKept.Clear();
        }

        [ConsoleCommand("rustbuild.sprays")]
        private void CmdSprays(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            if (arg.GetString(0) == "apply") SprayApply(null);
            arg.ReplyWith("RustBuildHelper map sprays: " + sprStatus);
        }
        #endregion
        //#endfeature

        //#feature safezone
        #region plugin26 — safe zones off on chosen monuments
        // RustBuild's Inspector can mark a monument with a safe zone (outpost, bandit camp, fishing villages, stables, apartment
        // complex …) "Remove safe zone": the RustBuild data then holds <safezone id x y z prefab><zone x y z r/>…</safezone>
        // (Unity world space; one <zone> per TriggerSafeZone of that monument, r = its reach). On server start each zone's
        // TriggerSafeZone is switched off (component + collider disabled: players inside lose the safe flag and it leaves
        // TriggerSafeZone.allSafeZones) and the auto turrets / sentries inside it are killed; their prefab, position and rotation
        // are kept in oxide/data/RustBuildHelper_safezones.json (per save). Unload switches the zones back on and spawns the
        // turrets again; a turret that is missing at the next start (the server saved without it) is spawned again when its zone
        // is no longer marked. rustbuild.safezones [apply|restore].
        public class RbSafeZone { public string Prefab = ""; public float X, Y, Z; public List<float[]> Zones = new List<float[]>(); }

        public static List<RbSafeZone> ParseSafeZones(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbSafeZone>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "safezone") continue;
                var r = new RbSafeZone { Prefab = e.Attr("prefab") ?? "", X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")) };
                foreach (var z in e.Kids)
                    if (z.Name == "zone") r.Zones.Add(new[] { (float)Num(z.Attr("x")), (float)Num(z.Attr("y")), (float)Num(z.Attr("z")), (float)Num(z.Attr("r"), 50) });
                list.Add(r);
            }
            return list;
        }

        public class SzTurret { public string Prefab = ""; public float X, Y, Z, QX, QY, QZ, QW = 1f; }
        public class SzState { public string WipeId = ""; public string Map = ""; public List<SzTurret> Turrets = new List<SzTurret>(); }
        private const string SzDataFile = "RustBuildHelper_safezones";
        private readonly List<TriggerSafeZone> szOff = new List<TriggerSafeZone>();
        private SzState szState;
        private string szStatus = "not run yet";

        private void SzSave() { try { Interface.Oxide.DataFileSystem.WriteObject(SzDataFile, szState); } catch (Exception ex) { PrintWarning("Safe zones: could not save the turret list: " + ex.Message); } }

        // the zones' areas, taken while their colliders are on (a switched-off collider has empty bounds: stage27)
        private static List<Bounds> SzBounds(List<TriggerSafeZone> zones)
        {
            var list = new List<Bounds>();
            foreach (var z in zones)
            {
                if (z == null) continue;
                var c = z.GetComponent<Collider>();
                var b = c != null && c.enabled && c.bounds.size.sqrMagnitude > 0.01f ? c.bounds : new Bounds(z.transform.position, Vector3.one * 100f);
                b.Expand(4f);
                list.Add(b);
            }
            return list;
        }

        private static bool SzInside(List<Bounds> areas, Vector3 p)
        {
            foreach (var b in areas) if (b.Contains(p)) return true;
            return false;
        }

        private void SzApply(BasePlayer caller)
        {
            SzRestore();
            if (!config.SafeZonesOff) { szStatus = "off in the config"; return; }
            var marks = new List<RbSafeZone>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; marks = ParseSafeZones(blob, out err); if (err != null) PrintWarning("Safe zones: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the safe zone settings failed: " + ex.Message); }
            try { szState = Interface.Oxide.DataFileSystem.ReadObject<SzState>(SzDataFile); } catch { }
            string wipe = SaveRestore.WipeId ?? "", map = World.MapFileName ?? World.Name ?? "";
            if (szState == null || szState.WipeId != wipe || szState.Map != map) szState = new SzState { WipeId = wipe, Map = map };
            // the zones to switch off: the nearest TriggerSafeZone to each stored zone centre
            var zones = new List<TriggerSafeZone>();
            foreach (var m in marks)
            {
                var spots = m.Zones.Count > 0 ? m.Zones : new List<float[]> { new[] { m.X, m.Y, m.Z, 100f } };
                foreach (var s in spots)
                {
                    var p = new Vector3(s[0], s[1], s[2]);
                    TriggerSafeZone best = null; float bd = Math.Max(8f, s[3]);
                    foreach (var z in TriggerSafeZone.allSafeZones)
                    {
                        if (z == null || zones.Contains(z)) continue;
                        float d = Vector3.Distance(z.transform.position, p);
                        if (d < bd) { bd = d; best = z; }
                    }
                    if (best != null) zones.Add(best);
                    else PrintWarning($"Safe zones: no safe zone found near {p} ({Short(m.Prefab)})");
                }
            }
            var areas = SzBounds(zones);
            // turrets killed before: back in the save (found) -> forget; missing and no longer in an off zone -> spawn again
            var turrets = new List<NPCAutoTurret>();
            foreach (var bn in BaseNetworkable.serverEntities) { var t = bn as NPCAutoTurret; if (t != null && !t.IsDestroyed) turrets.Add(t); }
            int respawned = 0;
            for (int i = szState.Turrets.Count - 1; i >= 0; i--)
            {
                var r = szState.Turrets[i]; var p = new Vector3(r.X, r.Y, r.Z);
                bool present = false;
                foreach (var t in turrets) if (t.PrefabName == r.Prefab && Vector3.Distance(t.transform.position, p) < 1f) { present = true; break; }
                if (present) { szState.Turrets.RemoveAt(i); continue; }
                if (SzInside(areas, p)) continue;
                if (SzSpawn(r)) respawned++;
                szState.Turrets.RemoveAt(i);
            }
            int killed = 0;
            foreach (var z in zones)
            {
                z.enabled = false;
                var col = z.GetComponent<Collider>(); if (col != null) col.enabled = false;
                szOff.Add(z);
            }
            foreach (var t in turrets)
            {
                if (t == null || t.IsDestroyed || !SzInside(areas, t.transform.position)) continue;
                var p = t.transform.position; var q = t.transform.rotation;
                szState.Turrets.Add(new SzTurret { Prefab = t.PrefabName, X = p.x, Y = p.y, Z = p.z, QX = q.x, QY = q.y, QZ = q.z, QW = q.w });
                t.Kill();
                killed++;
            }
            SzSave();
            szStatus = marks.Count == 0 ? "the map has no monuments with the safe zone removed" : $"{marks.Count} monument(s): {zones.Count} safe zone(s) off, {killed} turret(s) removed" + (respawned > 0 ? $", {respawned} turret(s) of unmarked zones spawned again" : "");
            Puts("Safe zones: " + szStatus);
            Reply(caller, "safezones: " + szStatus);
        }

        private bool SzSpawn(SzTurret r)
        {
            try
            {
                var e = GameManager.server.CreateEntity(r.Prefab, new Vector3(r.X, r.Y, r.Z), new Quaternion(r.QX, r.QY, r.QZ, r.QW));
                if (e == null) return false;
                e.Spawn();
                return true;
            }
            catch (Exception ex) { PrintWarning($"Safe zones: could not spawn {Short(r.Prefab)}: {ex.Message}"); return false; }
        }

        // zones back on, turrets spawned again (the list stays in the data file until the turrets are found in a save)
        private void SzRestore()
        {
            if (szOff.Count == 0) return;
            foreach (var z in szOff)
            {
                if (z == null) continue;
                var col = z.GetComponent<Collider>(); if (col != null) col.enabled = true;
                z.enabled = true;
            }
            szOff.Clear();
            int n = 0;
            if (szState != null) foreach (var r in szState.Turrets) if (SzSpawn(r)) n++;
            if (n > 0) Puts($"Safe zones: back on, {n} turret(s) spawned again");
        }

        [ConsoleCommand("rustbuild.safezones")]
        private void CmdSafeZones(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "apply") SzApply(null);
            else if (a == "restore") { SzRestore(); szStatus = "restored (zones on, turrets back) until the next apply"; }
            arg.ReplyWith("RustBuildHelper safe zones: " + szStatus);
        }
        #endregion
        //#endfeature

        //#feature quarry
        #region plugin26 — quarry and pump jack settings
        // Static mining quarries (stone / sulfur / HQM monuments) and pump jacks clicked in RustBuild can get their own fuel, work
        // per fuel, work per tick and output per fuel: <quarry x y z prefab fuel wpf work><out item amount/>…</quarry> (x y z =
        // the MiningQuarry entity, Unity world space; fuel = item short name, "" = runs without fuel; wpf / work -1 = the game's;
        // amount = items made from one fuel, 0 = not made). On server start the nearest static MiningQuarry gets workPerFuel and
        // workToAdd, its resource list is rebuilt (UpdateStaticDeposit) and each resource's workNeeded = workPerFuel / amount.
        // The fuel is per entity: Harmony prefixes on MiningQuarry.FuelCheck and MiningQuarry.CanAcceptItem (the game's
        // "diesel_barrel") run the original for every other quarry. Unload puts the game's values back. rustbuild.quarries [apply].
        public class RbQuarry
        {
            public string Prefab = ""; public float X, Y, Z; public string Fuel = "diesel_barrel"; public float WorkPerFuel = -1f, WorkToAdd = -1f;
            public Dictionary<string, float> Out = new Dictionary<string, float>();
        }

        public static List<RbQuarry> ParseQuarries(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbQuarry>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "quarry") continue;
                var r = new RbQuarry
                {
                    Prefab = e.Attr("prefab") ?? "", X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")),
                    Fuel = e.Attr("fuel") ?? "diesel_barrel", WorkPerFuel = (float)Num(e.Attr("wpf"), -1), WorkToAdd = (float)Num(e.Attr("work"), -1),
                };
                foreach (var o in e.Kids)
                    if (o.Name == "out" && !string.IsNullOrEmpty(o.Attr("item"))) r.Out[o.Attr("item")] = Math.Max(0f, (float)Num(o.Attr("amount")));
                list.Add(r);
            }
            return list;
        }

        // resource workNeeded for an output of `amount` items per fuel (0 = remove the resource)
        public static float QuarryWorkNeeded(float workPerFuel, float amount) => amount <= 0f ? 0f : Math.Max(0.0001f, workPerFuel / amount);

        private static readonly Dictionary<MiningQuarry, RbQuarry> qSet = new Dictionary<MiningQuarry, RbQuarry>();
        private readonly Dictionary<MiningQuarry, float[]> qOrig = new Dictionary<MiningQuarry, float[]>();
        private Harmony qHarmony;
        private string qStatus = "not run yet";
        private static readonly System.Reflection.FieldInfo qDepositField = typeof(MiningQuarry).GetField("_linkedDeposit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        private void QuarryApply(BasePlayer caller)
        {
            QuarryRestore();
            if (!config.Quarries) { qStatus = "off in the config"; return; }
            var list = new List<RbQuarry>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; list = ParseQuarries(blob, out err); if (err != null) PrintWarning("Quarries: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the quarry settings failed: " + ex.Message); }
            if (list.Count == 0) { qStatus = "the map has no quarry settings"; Reply(caller, "quarries: " + qStatus); return; }
            var all = new List<MiningQuarry>();
            foreach (var bn in BaseNetworkable.serverEntities) { var q = bn as MiningQuarry; if (q != null && !q.IsDestroyed && q.isStatic) all.Add(q); }
            int done = 0, lost = 0;
            foreach (var r in list)
            {
                var p = new Vector3(r.X, r.Y, r.Z);
                MiningQuarry best = null; float bd = 80f;   // the nearest static quarry (normally right at the stored spot)
                foreach (var q in all) { if (qSet.ContainsKey(q)) continue; float d = Vector3.Distance(q.transform.position, p); if (d < bd) { bd = d; best = q; } }
                if (best == null) { lost++; PrintWarning($"Quarries: no static quarry / pump jack near {p} ({Short(r.Prefab)})"); continue; }
                qOrig[best] = new[] { best.workPerFuel, best.workToAdd };
                if (r.WorkPerFuel > 0f) best.workPerFuel = r.WorkPerFuel;
                if (r.WorkToAdd > 0f) best.workToAdd = r.WorkToAdd;
                QuarryResources(best, r);
                qSet[best] = r;
                done++;
            }
            bool fuel = false;
            foreach (var r in qSet.Values) if (r.Fuel != "diesel_barrel") fuel = true;
            if (fuel)
            {
                try
                {
                    qHarmony = new Harmony("rustbuildhelper.quarry");
                    qHarmony.Patch(AccessTools.Method(typeof(MiningQuarry), nameof(MiningQuarry.FuelCheck)), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(QuarryFuelPrefix)));
                    qHarmony.Patch(AccessTools.Method(typeof(MiningQuarry), nameof(MiningQuarry.CanAcceptItem)), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(QuarryAcceptPrefix)));
                }
                catch (Exception ex) { PrintError("Quarry fuel settings unavailable (needs Harmony support in Oxide/Carbon): " + ex.Message); qHarmony = null; }
            }
            qStatus = $"{done} quarry / pump jack setting(s) applied" + (lost > 0 ? $", {lost} not found" : "") + (fuel ? (qHarmony != null ? ", own fuel on" : ", own fuel unavailable") : "");
            Puts("Quarries: " + qStatus);
            Reply(caller, "quarries: " + qStatus);
        }

        private void QuarryResources(MiningQuarry q, RbQuarry r)
        {
            q.UpdateStaticDeposit();
            if (r == null || r.Out.Count == 0) return;
            var dep = qDepositField?.GetValue(q) as ResourceDepositManager.ResourceDeposit;
            if (dep?._resources == null) return;
            for (int i = dep._resources.Count - 1; i >= 0; i--)
            {
                var e = dep._resources[i];
                float amount;
                if (e?.type == null || !r.Out.TryGetValue(e.type.shortname, out amount)) continue;
                if (amount <= 0f) dep._resources.RemoveAt(i);
                else e.workNeeded = QuarryWorkNeeded(q.workPerFuel, amount);
            }
        }

        // MiningQuarry.FuelCheck for a quarry with its own fuel ("" = no fuel needed)
        private static bool QuarryFuelPrefix(MiningQuarry __instance, ref bool __result)
        {
            RbQuarry r;
            if (__instance == null || !qSet.TryGetValue(__instance, out r)) return true;
            if (__instance.pendingWork > 0f) { __result = true; return false; }
            if (string.IsNullOrEmpty(r.Fuel)) { __instance.pendingWork += __instance.workPerFuel; __result = true; return false; }
            var inv = __instance.fuelStoragePrefab?.instance?.GetComponent<StorageContainer>()?.inventory;
            var item = inv?.FindItemByItemName(r.Fuel);
            __result = item != null && item.amount >= 1;
            if (__result) { __instance.pendingWork += __instance.workPerFuel; item.UseItem(); }
            return false;
        }

        // MiningQuarry.CanAcceptItem (fuel storage) for a quarry with its own fuel
        private static bool QuarryAcceptPrefix(MiningQuarry __instance, Item item, ref bool __result)
        {
            RbQuarry r;
            if (__instance == null || !qSet.TryGetValue(__instance, out r)) return true;
            __result = !string.IsNullOrEmpty(r.Fuel) && item?.info != null && item.info.shortname == r.Fuel;
            return false;
        }

        private void QuarryRestore()
        {
            qHarmony?.UnpatchAll("rustbuildhelper.quarry"); qHarmony = null;
            foreach (var kv in qOrig)
            {
                var q = kv.Key;
                if (q == null || q.IsDestroyed) continue;
                q.workPerFuel = kv.Value[0]; q.workToAdd = kv.Value[1];
                q.UpdateStaticDeposit();
            }
            qOrig.Clear(); qSet.Clear();
        }

        [ConsoleCommand("rustbuild.quarries")]
        private void CmdQuarries(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "apply") QuarryApply(null);
            arg.ReplyWith("RustBuildHelper quarries: " + qStatus);
        }
        #endregion
        //#endfeature

        //#feature puzzle
        #region plugin26 — monument puzzle reset settings
        // Monuments with puzzle resets (oil rigs, labs, missile silo, power plant, …) can get their own reset time, player detection
        // radius and population scaling: <puzzle x y z prefab reset radius scale/> (x y z = the monument, Unity world space; reset
        // seconds and radius -1 = the game's; scale -1 = the game's, 0 = off, 1 = on). On server start the monument is found in
        // TerrainMeta.Path.Monuments (internal: read by reflection) and every PuzzleReset in its children or whose closest monument it is
        // (PuzzleReset.GetClosestMonumentInfo) gets timeBetweenResets, playerDetectionRadius and scaleWithServerPopulation; with
        // scaling on the game shortens the time as more players are online (spawn.min_rate … spawn.max_rate). Originals go back
        // on Unload. rustbuild.puzzles [apply].
        public class RbPuzzle { public string Prefab = ""; public float X, Y, Z, Reset = -1f, Radius = -1f; public int Scale = -1; }

        public static List<RbPuzzle> ParsePuzzles(byte[] blob, out string error)
        {
            error = null;
            var list = new List<RbPuzzle>();
            string xml = Gunzip(blob);
            if (xml == null) { error = "not gzip data"; return list; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); }
            catch (Exception ex) { error = "XML: " + ex.Message; return list; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return list; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "puzzle") continue;
                list.Add(new RbPuzzle
                {
                    Prefab = e.Attr("prefab") ?? "", X = (float)Num(e.Attr("x")), Y = (float)Num(e.Attr("y")), Z = (float)Num(e.Attr("z")),
                    Reset = (float)Num(e.Attr("reset"), -1), Radius = (float)Num(e.Attr("radius"), -1), Scale = (int)Num(e.Attr("scale"), -1),
                });
            }
            return list;
        }

        private static readonly System.Reflection.FieldInfo pzMonuments = typeof(TerrainPath).GetField("Monuments", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);   // internal in the game
        private readonly Dictionary<PuzzleReset, object[]> pzOrig = new Dictionary<PuzzleReset, object[]>();
        private string pzStatus = "not run yet";

        private void PuzzleApply(BasePlayer caller)
        {
            PuzzleRestore();
            if (!config.Puzzles) { pzStatus = "off in the config"; return; }
            var list = new List<RbPuzzle>();
            try
            {
                string info; byte[] blob = LoadBlob(out info);
                if (blob != null) { string err; list = ParsePuzzles(blob, out err); if (err != null) PrintWarning("Puzzle resets: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the puzzle reset settings failed: " + ex.Message); }
            if (list.Count == 0) { pzStatus = "the map has no puzzle reset settings"; Reply(caller, "puzzles: " + pzStatus); return; }
            var mons = (TerrainMeta.Path != null ? pzMonuments?.GetValue(TerrainMeta.Path) as List<MonumentInfo> : null) ?? new List<MonumentInfo>();
            int mn = 0, n = 0;
            foreach (var r in list)
            {
                var p = new Vector3(r.X, r.Y, r.Z);
                MonumentInfo mon = null; float bd = 5f;
                foreach (var m in mons) { if (m == null) continue; float d = Vector3.Distance(m.transform.position, p); if (d < bd) { bd = d; mon = m; } }
                if (mon == null) { PrintWarning($"Puzzle resets: no monument at {p} ({Short(r.Prefab)})"); continue; }
                var resets = new List<PuzzleReset>(mon.GetComponentsInChildren<PuzzleReset>(true));
                foreach (var pr in PuzzleReset.AllResets) if (pr != null && !resets.Contains(pr) && pr.GetClosestMonumentInfo() == mon) resets.Add(pr);
                mn++;
                foreach (var pr in resets)
                {
                    if (pzOrig.ContainsKey(pr)) continue;
                    pzOrig[pr] = new object[] { pr.timeBetweenResets, pr.playerDetectionRadius, pr.scaleWithServerPopulation };
                    bool wasOff = float.IsInfinity(pr.timeBetweenResets);
                    if (r.Reset > 0f) pr.timeBetweenResets = r.Reset;
                    if (r.Radius > 0f) pr.playerDetectionRadius = r.Radius;
                    if (r.Scale >= 0) pr.scaleWithServerPopulation = r.Scale == 1;
                    if (wasOff && r.Reset > 0f) pr.ResetTimer();
                    n++;
                }
            }
            pzStatus = $"{mn} monument(s), {n} puzzle reset(s) changed";
            Puts("Puzzle resets: " + pzStatus);
            Reply(caller, "puzzles: " + pzStatus);
        }

        private void PuzzleRestore()
        {
            foreach (var kv in pzOrig)
            {
                var pr = kv.Key;
                if (pr == null) continue;
                pr.timeBetweenResets = (float)kv.Value[0]; pr.playerDetectionRadius = (float)kv.Value[1]; pr.scaleWithServerPopulation = (bool)kv.Value[2];
            }
            pzOrig.Clear();
        }

        [ConsoleCommand("rustbuild.puzzles")]
        private void CmdPuzzles(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "apply") PuzzleApply(null);
            arg.ReplyWith("RustBuildHelper puzzle resets: " + pzStatus);
        }
        #endregion
        //#endfeature

        #region plug36 — server config: switched-off features hook nothing
        // Oxide calls a plugin's hooks whether the feature uses them or not: the hooks of features turned off in
        // oxide/config/RustBuildHelper.json are unsubscribed in Init (after the map extension check), so they cost nothing.
        private readonly List<string> hooksOff = new List<string>();
        private void Plug36Hooks()
        {
            hooksOff.Clear();
            void Off(bool on, params string[] hooks) { if (on) return; foreach (var h in hooks) { Unsubscribe(h); hooksOff.Add(h); } }
            Off(config.Signs && config.LockSigns, nameof(CanUpdateSign));
            Off(config.Locks, nameof(CanChangeCode));   //#only locks
            Off(config.Cargo != null && config.Cargo.Enabled, nameof(OnEntitySpawned), nameof(OnCargoShipEgress));   //#only cargo
            Off(config.TeleportDoors != null && config.TeleportDoors.Enabled, nameof(OnDoorOpened), nameof(OnButtonPress));   //#only tpdoor
            Off(config.Bskins, nameof(OnDecayDamage));   //#only bskins
            bool stands = false;
            stands |= config.Bskins;   //#only bskins
            stands |= ExtRuns && Xc.Managed;   //#only ext-vehicles
            Off(stands, nameof(OnEntityStabilityCheck), nameof(OnEntityGroundMissing));
            Off(ExtRuns && Xc.Io, nameof(OnWireConnect), nameof(OnWireClear));   //#only ext-io
            Off(config.SpawnSafety, nameof(OnFindSpawnPoint));   //#only spawn
            Off(config.Ch47, nameof(OnEventTrigger));   //#only ch47
            Off(config.CrateEvents, nameof(OnCrateHack), nameof(OnEntityDismounted));   //#only crate
            Off(config.Loadout != null && config.Loadout.Enabled, nameof(OnPlayerSpawn), nameof(OnDefaultItemsReceive), nameof(OnDefaultItemsReceived));   //#only loadout
            Off(config.SpawnPop != null && config.SpawnPop.Enabled, nameof(OnEntityLoaded));   //#only spawnpop
            Off(config.Items == null || config.Items.Details, nameof(OnItemAddedToContainer));   //#only items
            if (hooksOff.Count > 0) Puts($"Switched off in the config: {hooksOff.Count} hook(s) unsubscribed ({string.Join(", ", hooksOff)})");
        }
        #endregion

        //#feature loadout
        #region plug36 — player spawn loadout
        // <loadout first="1" respawn="1" mode="replace|add"><item short amount skin where="wear|belt|main" slot/>…</loadout>
        // (the editor's Player Spawn Loadout window). The game gives a fresh player a rock and a torch in PlayerInventory
        // .GiveDefaultItems (BasePlayer.RespawnAt, on the first spawn and every respawn without the respawn-with-loadout option);
        // Oxide's OnDefaultItemsReceive runs before it (non-null skips the game's items, so "replace" strips and gives the
        // loadout itself), OnDefaultItemsReceived after it ("add"). A first spawn = a player entity just made by
        // ServerMgr.SpawnNewPlayer (OnPlayerSpawn). Command: rustbuild.loadout [reload | give <name or id>].
        public class RbLoadItem { public string Short = ""; public int Amount = 1; public ulong Skin; public string Where = "belt"; public int Slot = -1; public string X = ""; }   // X: loot49 item details
        public class RbLoadout { public bool First = true, Respawn = true, Replace = true; public List<RbLoadItem> Items = new List<RbLoadItem>(); }

        // no game types: tested by the harness
        public static RbLoadout ParseLoadout(byte[] blob, out string error)
        {
            error = null;
            string xml = blob == null ? null : Gunzip(blob);
            if (xml == null) { error = blob == null ? null : "not gzip data"; return null; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); } catch (Exception ex) { error = "XML: " + ex.Message; return null; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return null; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "loadout") continue;
                var l = new RbLoadout { First = Num(e.Attr("first"), 1) != 0, Respawn = Num(e.Attr("respawn"), 1) != 0, Replace = (e.Attr("mode") ?? "replace") != "add" };
                foreach (var c in e.Kids)
                {
                    if (c.Name != "item" || string.IsNullOrEmpty(c.Attr("short"))) continue;
                    ulong skin; ulong.TryParse(c.Attr("skin") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out skin);
                    string w = c.Attr("where") ?? "belt";
                    l.Items.Add(new RbLoadItem { Short = c.Attr("short"), Amount = Math.Max(1, (int)Num(c.Attr("amount"), 1)), Skin = skin, Where = w == "wear" || w == "main" ? w : "belt", Slot = (int)Num(c.Attr("slot"), -1), X = c.Attr("x") ?? "" });
                }
                return l;
            }
            return null;
        }

        private class LoadoutConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Mode (-1 = as set in the map, 0 = add to the game's rock and torch, 1 = replace them)")] public int Mode = -1;
            [JsonProperty("Give it on the first spawn (-1 = as set in the map, 0 = no, 1 = yes)")] public int First = -1;
            [JsonProperty("Give it on a respawn (-1 = as set in the map, 0 = no, 1 = yes)")] public int Respawn = -1;
            [JsonProperty("Chat message to the player when it is given (empty = none)")] public string Message = "";
        }
        private RbLoadout loadout;
        private string loadoutStatus = "not loaded yet";
        private readonly HashSet<BasePlayer> loadFresh = new HashSet<BasePlayer>(), loadAdd = new HashSet<BasePlayer>();
        private int loadGiven, loadItemsGiven;
        private LoadoutConfig LoCfg => config.Loadout ?? (config.Loadout = new LoadoutConfig());
        private bool LoReplace => LoCfg.Mode < 0 ? loadout.Replace : LoCfg.Mode > 0;

        private void LoadoutLoad()
        {
            loadout = null;
            if (!LoCfg.Enabled) { loadoutStatus = "off (config)"; return; }
            string info, err = null;
            try { loadout = ParseLoadout(LoadBlob(out info), out err); } catch (Exception ex) { PrintError("Spawn loadout: reading the RustBuild data failed: " + ex.Message); }
            if (err != null) PrintWarning("Spawn loadout: " + err);
            if (loadout == null || loadout.Items.Count == 0) { loadout = null; loadoutStatus = "this map has no spawn loadout"; return; }
            foreach (var it in loadout.Items) if (ItemManager.FindItemDefinition(it.Short) == null) PrintWarning($"Spawn loadout: unknown item '{it.Short}' (skipped)");
            bool first = LoCfg.First < 0 ? loadout.First : LoCfg.First > 0, re = LoCfg.Respawn < 0 ? loadout.Respawn : LoCfg.Respawn > 0;
            loadoutStatus = $"{loadout.Items.Count} item(s), {(LoReplace ? "replaces" : "added to")} the rock and torch, on {(first && re ? "every spawn" : first ? "the first spawn only" : re ? "respawns only" : "no spawn (both off)")}: "
                + string.Join(", ", loadout.Items.ConvertAll(i => $"{i.Short} x{i.Amount}{(i.Skin != 0 ? " skin " + i.Skin : "")} ({i.Where}{(i.Slot >= 0 ? " " + i.Slot : "")})"));
            Puts("Spawn loadout: " + loadoutStatus);
        }

        // ServerMgr.SpawnNewPlayer made this player entity: its first GiveDefaultItems is the first spawn
        private void OnPlayerSpawn(BasePlayer player, global::Network.Connection connection)
        {
            if (player == null || loadout == null) return;
            if (loadFresh.Count > 200) loadFresh.RemoveWhere(p => p == null || p.IsDestroyed);
            loadFresh.Add(player);
        }

        private object OnDefaultItemsReceive(PlayerInventory inv)
        {
            var p = inv == null ? null : inv.gameObject.ToBaseEntity() as BasePlayer;   // main: a component, staging: a proxy; both have gameObject
            if (p == null || loadout == null) return null;
            bool first = loadFresh.Remove(p);
            if (!(first ? (LoCfg.First < 0 ? loadout.First : LoCfg.First > 0) : (LoCfg.Respawn < 0 ? loadout.Respawn : LoCfg.Respawn > 0))) return null;
            if (!LoReplace) { loadAdd.Add(p); return null; }
            inv.Strip();   // the game strips before its own items; skipped with them
            LoadoutGive(p);
            return true;
        }

        private void OnDefaultItemsReceived(PlayerInventory inv)
        {
            var p = inv == null ? null : inv.gameObject.ToBaseEntity() as BasePlayer;   // main: a component, staging: a proxy; both have gameObject
            if (p != null && loadAdd.Remove(p) && loadout != null) LoadoutGive(p);
        }

        private int LoadoutGive(BasePlayer p)
        {
            int n = 0;
            foreach (var it in loadout.Items)
            {
                var def = ItemManager.FindItemDefinition(it.Short);
                if (def == null) continue;
                var cont = it.Where == "wear" ? p.inventory.containerWear : it.Where == "main" ? p.inventory.containerMain : p.inventory.containerBelt;
                int left = Math.Max(1, it.Amount), slot = it.Slot;
                while (left > 0)
                {
                    int take = Math.Min(left, Math.Max(1, def.stackable));
                    left -= take;
                    var item = ItemManager.Create(def, take, it.Skin);
                    if (item == null) break;
                    LxApply(item, it.X);   // loot49: item details   //#only items
                    bool ok = slot >= 0 && slot < cont.capacity && cont.GetSlot(slot) == null && item.MoveToContainer(cont, slot);
                    if (!ok) ok = item.MoveToContainer(cont);
                    if (!ok) ok = p.inventory.GiveItem(item);
                    if (!ok) { item.Remove(); continue; }
                    n++; slot = -1;
                }
            }
            loadGiven++; loadItemsGiven += n;
            if (!string.IsNullOrEmpty(LoCfg.Message)) p.ChatMessage(LoCfg.Message);
            if (config.Verbose) Puts($"Spawn loadout: {n} item stack(s) given to {p.displayName}");
            return n;
        }

        // rustbuild.loadout [reload | give <name or id>]
        [ConsoleCommand("rustbuild.loadout")]
        private void CmdLoadout(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (a == "reload") { LoadConfig(); LoadoutLoad(); }
            else if (a == "give")
            {
                var p = BasePlayer.Find(arg.GetString(1, "")) ?? arg.Player();
                if (p == null) { arg.ReplyWith("rustbuild.loadout give <player name or id>: player not found"); return; }
                if (loadout == null) { arg.ReplyWith("RustBuildHelper spawn loadout: " + loadoutStatus); return; }
                arg.ReplyWith($"RustBuildHelper spawn loadout: {LoadoutGive(p)} item stack(s) given to {p.displayName}");
                return;
            }
            arg.ReplyWith($"RustBuildHelper spawn loadout: {loadoutStatus}; given {loadGiven} time(s), {loadItemsGiven} item stack(s)");
        }
        #endregion
        //#endfeature

        //#feature spawnpop
        #region plug36 — spawn populations and full-grown trees
        // <spawnpop dtrees dores dcollect dother><folder from to/>…<prefab from to/>…</spawnpop> (the editor's Spawn Populations
        // window; like bmgjet's GrowTrees). The server's spawn populations (SpawnHandler) load their prefabs from
        // assets/bundled/prefabs/autospawn/<ResourceFolder> in SpawnPopulationBase.Initialize: a Harmony prefix swaps the folder
        // ("folder" rows). Every prefab the server creates goes through GameManager.FindPrefab(string): a prefix swaps the path
        // ("prefab" rows: saplings, dead and small trees → the full-grown ones of the same biome), so the population spawns and
        // the map's own trees come up full-grown. The entity keeps the new prefab's id; a save made before (old id) is fixed in
        // OnEntityLoaded. DensitySpawnPopulation.TargetDensity (a postfix) is multiplied per group of resource folder (trees and
        // bushes, ores, collectables, other). The table is read from the map once it is loaded (the first lookups during the
        // world load). A reload while the server runs swaps the folders of populations that already loaded at once; trees
        // already standing stay until they respawn. Command: rustbuild.populations [count].
        public class RbSpawnPop
        {
            public Dictionary<string, string> Folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Prefabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public float DTrees = 1f, DOres = 1f, DCollect = 1f, DOther = 1f;
            public bool Any => Folders.Count > 0 || Prefabs.Count > 0 || DTrees != 1f || DOres != 1f || DCollect != 1f || DOther != 1f;
            // density multiplier for a population by its resource folder
            public float Mul(string folder)
            {
                switch (SpPopGroup(folder)) { case 1: return DTrees; case 2: return DOres; case 3: return DCollect; case 4: return DOther; default: return 1f; }
            }
        }
        // 1 trees and bushes, 2 ores, 3 collectables, 4 other resources (logs, driftwood, barrels…), 0 no folder
        public static int SpPopGroup(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return 0;
            string f = folder.ToLowerInvariant();
            if (f.StartsWith("collectable/")) return 3;
            if (f.StartsWith("resource/ore")) return 2;
            if (f.StartsWith("resource/v3_") || f.StartsWith("resource/swamp")) return 1;
            return 4;
        }

        // no game types: tested by the harness
        public static RbSpawnPop ParseSpawnPop(byte[] blob, out string error)
        {
            error = null;
            string xml = blob == null ? null : Gunzip(blob);
            if (xml == null) { error = blob == null ? null : "not gzip data"; return null; }
            XNodeLite root;
            try { root = XNodeLite.Parse(xml); } catch (Exception ex) { error = "XML: " + ex.Message; return null; }
            if (root == null || root.Name != "RustBuildData") { error = "no <RustBuildData> root"; return null; }
            foreach (var e in root.Kids)
            {
                if (e.Name != "spawnpop") continue;
                float D(string n) { float v = (float)Num(e.Attr(n), 1); return v >= 0f && v <= 20f ? v : 1f; }
                var r = new RbSpawnPop { DTrees = D("dtrees"), DOres = D("dores"), DCollect = D("dcollect"), DOther = D("dother") };
                foreach (var c in e.Kids)
                {
                    string from = (c.Attr("from") ?? "").Trim().Replace('\\', '/'), to = (c.Attr("to") ?? "").Trim().Replace('\\', '/');
                    if (from.Length == 0 || to.Length == 0 || from.Equals(to, StringComparison.OrdinalIgnoreCase)) continue;
                    if (c.Name == "folder") r.Folders[from.Trim('/')] = to.Trim('/');
                    else if (c.Name == "prefab") r.Prefabs[from.ToLowerInvariant()] = to.ToLowerInvariant();
                }
                return r;
            }
            return null;
        }

        private class SpawnPopConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Full-grown trees (prefab swaps from the map)")] public bool Prefabs = true;
            [JsonProperty("Resource folder swaps from the map")] public bool Folders = true;
            [JsonProperty("Population density multipliers from the map")] public bool Density = true;
        }
        private static RbSpawnPop spPop;
        private static bool spPopRead;
        private static RustBuildHelper spPopOwner;
        private static int spPopHits, spPopFolderHits;
        private static readonly Dictionary<string, int> spPopHitBy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<SpawnPopulationBase, string> spPopOrig = new Dictionary<SpawnPopulationBase, string>();
        private Harmony spPopHarmony;
        private string spPopStatus = "not loaded yet";
        private static System.Reflection.FieldInfo spPopPrefabsField;

        // Init: the patches go in before the world loads; the table follows on the first lookup with the map in memory
        private void SpPopInit()
        {
            spPopOwner = this; spPop = null; spPopRead = false; spPopHits = spPopFolderHits = 0; spPopHitBy.Clear();
            var c = config.SpawnPop;
            if (c == null || !c.Enabled) { spPopStatus = "off (config)"; return; }
            try
            {
                spPopHarmony = new Harmony("rustbuildhelper.spawnpop");
                if (c.Folders) spPopHarmony.Patch(AccessTools.Method(typeof(SpawnPopulationBase), "Initialize"), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(SpPopInitPrefix)));
                if (c.Prefabs) spPopHarmony.Patch(AccessTools.Method(typeof(GameManager), nameof(GameManager.FindPrefab), new[] { typeof(string) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(SpPopFindPrefix)));
                if (c.Density) spPopHarmony.Patch(AccessTools.PropertyGetter(typeof(DensitySpawnPopulation), nameof(DensitySpawnPopulation.TargetDensity)), postfix: new HarmonyMethod(typeof(RustBuildHelper), nameof(SpPopDensityPostfix)));
            }
            catch (Exception ex) { PrintError("Spawn populations: patch failed (needs Harmony support in Oxide/Carbon): " + ex.Message); spPopHarmony?.UnpatchAll("rustbuildhelper.spawnpop"); spPopHarmony = null; }
            if (World.Serialization?.world?.maps != null && World.Serialization.world.maps.Count > 0) SpPopRead(false);
        }

        // reads the table once the map is in memory (fromFile: the server dropped the map's layers already, read the file)
        private static void SpPopRead(bool fromFile)
        {
            if (spPopRead) return;
            List<MapData> maps; int count;
            if (fromFile) { bool f; maps = RbMaps(out count, out f); }
            else { maps = World.Serialization?.world?.maps; count = World.Serialization?.world?.prefabs?.Count ?? 0; }
            if (!fromFile && (maps == null || maps.Count == 0)) return;
            spPopRead = true;
            try
            {
                string how, err;
                var p = ParseSpawnPop(FindBlob(maps, count, out how), out err);
                if (err != null) spPopOwner?.PrintWarning("Spawn populations: " + err);
                spPop = p != null && p.Any ? SpPopCheck(p) : null;
            }
            catch (Exception ex) { spPop = null; spPopOwner?.PrintError("Spawn populations: reading the RustBuild data failed: " + ex.Message); }
        }

        // rows whose prefab / folder the game doesn't have are left out (warning): a game update may rename them
        private static RbSpawnPop SpPopCheck(RbSpawnPop p)
        {
            Dictionary<string, uint> known = null;
            try { StringPool.Init(); known = AccessTools.Field(typeof(StringPool), "toNumber")?.GetValue(null) as Dictionary<string, uint>; } catch { }
            if (known == null) return p;
            var bad = new List<string>();
            foreach (var kv in new List<KeyValuePair<string, string>>(p.Prefabs))
                if (!known.ContainsKey(kv.Value)) { p.Prefabs.Remove(kv.Key); bad.Add(Short(kv.Value)); }
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in known.Keys)
                if (k.StartsWith("assets/bundled/prefabs/autospawn/", StringComparison.OrdinalIgnoreCase)) { int s = k.LastIndexOf('/'); if (s > 33) folders.Add(k.Substring(33, s - 33)); }
            foreach (var kv in new List<KeyValuePair<string, string>>(p.Folders))
                if (!folders.Contains(kv.Value)) { p.Folders.Remove(kv.Key); bad.Add(kv.Value); }
            if (bad.Count > 0) spPopOwner?.PrintWarning($"Spawn populations: {bad.Count} swap(s) left out, not in this game version: {string.Join(", ", bad)}");
            return p;
        }

        private static void SpPopInitPrefix(SpawnPopulationBase __instance)
        {
            try
            {
                if (!spPopRead) SpPopRead(false);
                string to;
                if (spPop == null || __instance == null || string.IsNullOrEmpty(__instance.ResourceFolder) || !spPop.Folders.TryGetValue(__instance.ResourceFolder, out to)) return;
                if (!spPopOrig.ContainsKey(__instance)) spPopOrig[__instance] = __instance.ResourceFolder;
                __instance.ResourceFolder = to;
                spPopFolderHits++;
            }
            catch { }
        }

        private static void SpPopFindPrefix(ref string strPrefab)
        {
            var p = spPop;
            if (p == null)
            {
                if (spPopRead) return;
                SpPopRead(false);
                if ((p = spPop) == null) return;
            }
            string to;
            if (strPrefab == null || !p.Prefabs.TryGetValue(strPrefab, out to)) return;
            int n; spPopHitBy.TryGetValue(strPrefab, out n); spPopHitBy[strPrefab] = n + 1;
            spPopHits++;
            strPrefab = to;
        }

        private static void SpPopDensityPostfix(DensitySpawnPopulation __instance, ref float __result)
        {
            var p = spPop;
            if (p == null || __instance == null) return;
            string orig;
            float m = p.Mul(spPopOrig.TryGetValue(__instance, out orig) ? orig : __instance.ResourceFolder);
            if (m != 1f) __result *= m;
        }

        // OnServerInitialized: the table (from the file if the world load did not read it); a reload swaps loaded populations
        private void SpPopStart(bool initial)
        {
            if (spPopHarmony == null) return;
            if (!spPopRead) SpPopRead(true);
            if (spPop == null) { spPopStatus = "this map has no spawn population settings"; SpPopUnpatch(); return; }
            int swapped = 0;
            if (!initial && config.SpawnPop.Folders) foreach (var pop in SpPopAll()) if (SpPopSwap(pop, true)) swapped++;
            spPopStatus = $"{spPop.Prefabs.Count} prefab swap(s), {spPop.Folders.Count} folder swap(s), density x{spPop.DTrees:0.##} trees, x{spPop.DOres:0.##} ores, x{spPop.DCollect:0.##} collectables, x{spPop.DOther:0.##} other"
                + (swapped > 0 ? $"; {swapped} running population(s) swapped now" : "");
            Puts("Spawn populations: " + spPopStatus);
        }

        private static List<SpawnPopulationBase> SpPopAll()
        {
            var res = new List<SpawnPopulationBase>();
            var sh = SingletonComponent<SpawnHandler>.Instance;
            var all = sh == null ? null : AccessTools.Field(typeof(SpawnHandler), "AllSpawnPopulations")?.GetValue(sh) as SpawnPopulationBase[];
            if (all != null) foreach (var p in all) if (p != null) res.Add(p);
            return res;
        }

        // folder swap on a population that already loaded its prefabs (on) or back (off): Initialize loads them again
        private static bool SpPopSwap(SpawnPopulationBase pop, bool on)
        {
            string to, orig;
            if (on) { if (spPop == null || string.IsNullOrEmpty(pop.ResourceFolder) || spPopOrig.ContainsKey(pop) || !spPop.Folders.TryGetValue(pop.ResourceFolder, out to)) return false; spPopOrig[pop] = pop.ResourceFolder; pop.ResourceFolder = to; }
            else { if (!spPopOrig.TryGetValue(pop, out orig)) return false; pop.ResourceFolder = orig; }
            if (spPopPrefabsField == null) spPopPrefabsField = AccessTools.Field(typeof(SpawnPopulationBase), "Prefabs");
            spPopPrefabsField?.SetValue(pop, null);
            return true;
        }

        private void SpPopUnpatch() { spPopHarmony?.UnpatchAll("rustbuildhelper.spawnpop"); spPopHarmony = null; Unsubscribe(nameof(OnEntityLoaded)); }

        private void SpPopUnload()
        {
            SpPopUnpatch();
            foreach (var pop in new List<SpawnPopulationBase>(spPopOrig.Keys)) if (pop != null) SpPopSwap(pop, false);
            spPopOrig.Clear(); spPop = null; spPopRead = false; spPopOwner = null;
        }

        // a save made before the swap stores the old prefab id: the entity was made from the new prefab
        private void OnEntityLoaded(BaseNetworkable entity, BaseNetworkable.LoadInfo info)
        {
            var bn = info.msg?.baseNetworkable;
            if (spPop == null || entity == null || bn == null || bn.prefabID == entity.prefabID) return;
            bn.prefabID = entity.prefabID;
        }

        // live entities of the swapped prefabs: still the old one (spawned before) / the new one
        private string SpPopCount()
        {
            if (spPop == null) return "";
            var from = new HashSet<string>(spPop.Prefabs.Keys, StringComparer.OrdinalIgnoreCase);
            var to = new HashSet<string>(spPop.Prefabs.Values, StringComparer.OrdinalIgnoreCase);
            int nf = 0, nt = 0;
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var be = bn as BaseEntity;
                if (be == null || be.IsDestroyed) continue;
                string n = be.PrefabName;
                if (from.Contains(n)) nf++; else if (to.Contains(n)) nt++;
            }
            return $"; live: {nt} entities of the full-grown prefabs, {nf} of the swapped-out ones";
        }

        [ConsoleCommand("rustbuild.populations")]
        private void CmdPopulations(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            string s = $"RustBuildHelper spawn populations: {spPopStatus}; {spPopHits} prefab(s) created as the swapped one, {spPopFolderHits} population folder(s) swapped";
            if (arg.GetString(0, "") == "count") s += SpPopCount();
            if (arg.GetString(0, "") == "list") foreach (var kv in spPopHitBy) s += $"\n  {Short(kv.Key)} -> {Short(spPop != null && spPop.Prefabs.ContainsKey(kv.Key) ? spPop.Prefabs[kv.Key] : "?")}: {kv.Value}";
            arg.ReplyWith(s);
        }
        #endregion
        //#endfeature

        //#feature items
        #region loot49 — item details on loot / vending / loadout / dig items, respawn timers on boxes and vending machines
        // Item details (the editor's Item Details window) are one JSON object per entry: <rbItem>{…}</rbItem> inside the map's
        // LootableItemData / VendingItemData, attribute x on <loadout><item> and <digareas><area><item>:
        //   {"skin":id,"name":"…","text":"…","cond":percent,"liquid":"water","liquidAmount":n,"ammo":"ammo.rifle","ammoAmount":n,
        //    "mods":[{"item":"weapon.mod.holosight","skin":id}],"contents":[{"item":"lowgradefuel","amount":n}],"audio":"id","photo":"id"}
        // audio / photo name a file in the RustBuild data: <itemmedia id kind="ogg|jpg" name>base64</itemmedia>.
        // Loot boxes and vending machines that use a profile (category "a:b:c:PROFILE") get the details on the items put into them,
        // whoever fills them (this plugin's loot / vending features, the server extension or the game's refill): Oxide hook
        // OnItemAddedToContainer, applied on the next tick, once per item. Sold items with a skin also show it in the shop (sell
        // order skin). Loadout and dig loot items get them when the plugin creates them.
        // Respawn timers: <entity …><respawn min max/></entity> (minutes) on a box / crate / loot container / vending machine. When
        // the entity is gone (destroyed, or a box emptied) it is put back at its spot after a random time between min and max;
        // one that comes back earlier by other means (server extension) is kept. Boxes the plugin's loot feature already respawns
        // take the times over; loot containers that refill instead of breaking (destroyOnEmpty off) refill on that time.
        // Command: rustbuild.items [reload].
        public class LxItem
        {
            [JsonProperty("item")] public string Item; [JsonProperty("amount")] public int Amount;
            [JsonProperty("skin")] public ulong Skin; [JsonProperty("name")] public string Name; [JsonProperty("text")] public string Text; [JsonProperty("cond")] public int Cond;
            [JsonProperty("liquid")] public string Liquid; [JsonProperty("liquidAmount")] public int LiquidAmount;
            [JsonProperty("ammo")] public string Ammo; [JsonProperty("ammoAmount")] public int AmmoAmount;
            [JsonProperty("mods")] public List<LxItem> Mods; [JsonProperty("contents")] public List<LxItem> Contents;
            [JsonProperty("audio")] public string Audio; [JsonProperty("photo")] public string Photo;
        }
        public class LxEntry { public string Short = ""; public bool Bp; public LxItem X; }
        public class LxResp
        {
            public string Prefab = ""; public Vector3 Spot; public Quaternion Rot = Quaternion.identity; public int Min, Max, Index = -1; public bool Claimed; public BaseEntity Live; public float At = -1f;
            public BaseEntity Held; public List<Collider> HeldCols; public bool Own, ExtTimed; public string Tag = ""; public NPCVendingOrder Orders;   // resp49
        }
        public class LxSpot { public string Prefab = ""; public Vector3 Spot; public List<LxEntry> Entries = new List<LxEntry>(); public bool Vend; }

        // no game types below (tested by the harness)
        public static LxItem LxParse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonConvert.DeserializeObject<LxItem>(json); } catch { return null; }
        }
        // profile name → entries with details, from a loot (LootableContainerData) or vending (VendingContainerData) blob
        public static Dictionary<string, List<LxEntry>> LxProfiles(XNodeLite root, bool vend)
        {
            var r = new Dictionary<string, List<LxEntry>>();
            XNodeLite ents = null; if (root != null) foreach (var k in root.Kids) if (k.Name == "entities") ents = k;
            if (ents == null) return r;
            foreach (var e in ents.Kids)
            {
                if (e.Name != (vend ? "VendingContainerData" : "LootableContainerData")) continue;
                string name = ""; var list = new List<LxEntry>();
                foreach (var c in e.Kids)
                {
                    if (c.Name == "filename") name = c.Text.Trim();
                    if (c.Name != "items") continue;
                    foreach (var i in c.Kids)
                    {
                        string sn = "", bp = "", js = "";
                        foreach (var f in i.Kids)
                        {
                            if (f.Name == (vend ? "sellItemShortname" : "shortname")) sn = f.Text.Trim();
                            else if (f.Name == (vend ? "sellItemBlueprint" : "blueprint")) bp = f.Text.Trim();
                            else if (f.Name == "rbItem") js = f.Text.Trim();
                        }
                        var x = LxParse(js);
                        if (x != null && sn.Length > 0) list.Add(new LxEntry { Short = sn, Bp = bp.Equals("true", StringComparison.OrdinalIgnoreCase), X = x });
                    }
                }
                if (list.Count > 0 && name.Length > 0) r[name] = list;
            }
            return r;
        }
        public static Dictionary<string, byte[]> LxMediaFrom(XNodeLite rb)
        {
            var r = new Dictionary<string, byte[]>();
            if (rb != null) foreach (var e in rb.Kids) if (e.Name == "itemmedia" && !string.IsNullOrEmpty(e.Attr("id"))) { try { r[e.Attr("id")] = Convert.FromBase64String(e.Text.Trim()); } catch { } }
            return r;
        }
        public static List<LxResp> LxRespawns(XNodeLite rb)
        {
            var r = new List<LxResp>();
            if (rb != null)
                foreach (var e in rb.Kids)
                {
                    if (e.Name != "entity") continue;
                    foreach (var c in e.Kids)
                        if (c.Name == "respawn")
                        {
                            int a = Math.Max(0, (int)Num(c.Attr("min"))), b = Math.Max(a, (int)Num(c.Attr("max")));
                            if (b > 0) r.Add(new LxResp { Prefab = e.Attr("prefab") ?? "", Spot = new Vector3((float)Num(e.Attr("x")), (float)Num(e.Attr("y")), (float)Num(e.Attr("z"))), Min = a, Max = b, Index = (int)Num(e.Attr("index"), -1) });
                        }
                }
            return r;
        }
        // resp49: an entity of a timed spot that someone else (the server extension) brought back: false = it stays (the time is
        // up, or nothing is waiting), true = it is held hidden until the time is up or, while another one is up there, until that goes
        public static bool LxHoldArrival(bool otherUp, float at, float now) => otherUp || at >= 0f && now < at;
        // resp49: full loot profiles (the extension's fill: spawnAmount distinct random entries, each minimum..maximum-1, at least 1)
        public class LxFillItem { public string Short = ""; public int Min = 1, Max = 1; public bool Bp; public string X = ""; }
        public class LxFillProf { public int AmountMin = 1, AmountMax = 1; public List<LxFillItem> Items = new List<LxFillItem>(); }
        public static Dictionary<string, LxFillProf> LxFillProfiles(XNodeLite root)
        {
            var r = new Dictionary<string, LxFillProf>();
            XNodeLite ents = null; if (root != null) foreach (var k in root.Kids) if (k.Name == "entities") ents = k;
            if (ents == null) return r;
            foreach (var e in ents.Kids)
            {
                if (e.Name != "LootableContainerData") continue;
                string name = ""; var p = new LxFillProf();
                foreach (var c in e.Kids)
                {
                    if (c.Name == "filename") name = c.Text.Trim();
                    else if (c.Name == "spawnAmountMin") p.AmountMin = (int)Num(c.Text.Trim(), 1);
                    else if (c.Name == "spawnAmountMax") p.AmountMax = (int)Num(c.Text.Trim(), 1);
                    else if (c.Name == "items")
                        foreach (var i in c.Kids)
                        {
                            if (i.Name != "LootableItemData") continue;
                            var it = new LxFillItem();
                            foreach (var f in i.Kids)
                            {
                                string v = f.Text.Trim();
                                if (f.Name == "shortname") it.Short = v; else if (f.Name == "minimum") it.Min = (int)Num(v, 1); else if (f.Name == "maximum") it.Max = (int)Num(v, 1);
                                else if (f.Name == "blueprint") it.Bp = v.Equals("true", StringComparison.OrdinalIgnoreCase); else if (f.Name == "rbItem") it.X = v;
                            }
                            if (it.Short.Length > 0) p.Items.Add(it);
                        }
                }
                if (name.Length > 0 && !r.ContainsKey(name)) r[name] = p;
            }
            return r;
        }
        public static List<KeyValuePair<LxFillItem, int>> LxFillRoll(LxFillProf p, System.Random rnd)
        {
            var res = new List<KeyValuePair<LxFillItem, int>>();
            int amount = p.AmountMax > p.AmountMin ? rnd.Next(p.AmountMin, p.AmountMax) : p.AmountMin;
            var pool = new List<LxFillItem>(p.Items);
            for (int k = 0; k < amount && pool.Count > 0; k++)
            {
                var it = pool[rnd.Next(pool.Count)]; pool.Remove(it);
                res.Add(new KeyValuePair<LxFillItem, int>(it, Math.Max(1, it.Max > it.Min ? rnd.Next(it.Min, it.Max) : it.Min)));
            }
            return res;
        }

        private class ItemsConfig
        {
            [JsonProperty("Item details (skins, names, text, attachments, ammo, liquids, cassette audio, photos)")] public bool Details = true;
            [JsonProperty("Respawn timers on boxes and vending machines")] public bool Respawn = true;
            [JsonProperty("Respawn timers win over the server extension's own box respawn")] public bool ExtWin = true;   // resp49
        }
        private ItemsConfig IxCfg => config.Items ?? (config.Items = new ItemsConfig());
        private readonly Dictionary<string, LxItem> lxCache = new Dictionary<string, LxItem>();
        private Dictionary<string, byte[]> lxMedia = new Dictionary<string, byte[]>();
        private readonly List<LxSpot> lxSpots = new List<LxSpot>();
        private readonly Dictionary<ulong, LxSpot> lxOwner = new Dictionary<ulong, LxSpot>();
        private readonly HashSet<ulong> lxDone = new HashSet<ulong>();
        private List<LxResp> lxResps;
        private readonly Dictionary<string, Action<BaseEntity>> lxHooks = new Dictionary<string, Action<BaseEntity>>();
        private Timer lxTimer; private string lxStatus = "not loaded yet"; private int lxApplied, lxRespawned;
        private bool lxExt, lxOwnSpawn; private int lxHeldN, lxShown; private Dictionary<string, LxFillProf> lxFill = new Dictionary<string, LxFillProf>();   // resp49
        private const string LxExtWord = "Rust" + "Edit";   // resp49: the server extension's assembly names, built from parts
        private readonly System.Random lxRnd = new System.Random();

        private XNodeLite LxRb()
        {
            string info; var blob = LoadBlob(out info);
            string xml = blob == null ? null : Gunzip(blob);
            if (xml == null) return null;
            try { var x = XNodeLite.Parse(xml); return x != null && x.Name == "RustBuildData" ? x : null; } catch { return null; }
        }
        private static XNodeLite LxMapXml(string marker)
        {
            int n; bool f; var maps = RbMaps(out n, out f);
            if (maps != null)
                foreach (var m in maps)
                {
                    if (m?.data == null || Encoding.ASCII.GetString(m.data).IndexOf(marker, StringComparison.Ordinal) < 0) continue;
                    try { var x = XNodeLite.Parse(Encoding.UTF8.GetString(m.data).TrimStart('﻿')); if (x != null && x.Name == marker) return x; } catch { }
                }
            return null;
        }

        // respawn records, read once (the loot feature asks before this feature starts)
        private List<LxResp> LxResps()
        {
            if (lxResps != null) return lxResps;
            lxResps = IxCfg.Respawn ? LxRespawns(LxRb()) : new List<LxResp>();
            var pf = RbPrefabs();
            if (pf != null)
                foreach (var r in lxResps)
                {   // by place: the index counts prefabs the protected block took out of the list
                    PrefabData at = r.Index >= 0 && r.Index < pf.Count && LxIs(pf[r.Index], r) ? pf[r.Index] : null;
                    if (at == null) foreach (var p in pf) if (LxIs(p, r)) { at = p; break; }
                    if (at != null) { r.Rot = Quaternion.Euler(V3x(at.rotation)); continue; }
                    foreach (var bn in BaseNetworkable.serverEntities)
                    {
                        var be = bn as BaseEntity;
                        if (be != null && !be.IsDestroyed && be.PrefabName == r.Prefab && Vector3.Distance(be.transform.position, r.Spot) < 0.2f) { r.Rot = be.transform.rotation; break; }
                    }
                }
            return lxResps;
        }
        private static bool LxIs(PrefabData p, LxResp r) => p != null && Vector3.Distance(V3x(p.position), r.Spot) < 0.05f && StringPool.Get(p.id) == r.Prefab;
        private static Vector3 V3x(VectorData v) => v == null ? Vector3.zero : new Vector3(v.x, v.y, v.z);
        private LxResp LxRespAt(string prefab, Vector3 spot) { foreach (var r in LxResps()) if (r.Prefab == prefab && Vector3.Distance(r.Spot, spot) < 1f) return r; return null; }

        // the loot feature's own box respawns take the map's times (minutes); this feature then leaves them alone
        private void LxClaim(string prefab, Vector3 spot, ref int min, ref int max)
        {
            var r = LxRespAt(prefab, spot);
            if (r == null) return;
            r.Claimed = true; min = Math.Max(1, r.Min); max = Math.Max(min, r.Max);
        }
        // a feature that stocks a container again after it respawned (loot / vending profiles)
        private void LxHook(string name, Action<BaseEntity> a) => lxHooks[name] = a;

        private void LxLoad() => LxLoadAll(false);
        private void LxLoadAll(bool reread)
        {
            LxUnload();
            if (reread && lxResps != null)
            {   // read again; boxes the loot feature claimed stay claimed
                var claimed = lxResps.FindAll(r => r.Claimed);
                lxResps = null;
                foreach (var r in LxResps()) if (claimed.Exists(c => c.Prefab == r.Prefab && Vector3.Distance(c.Spot, r.Spot) < 1f)) r.Claimed = true;
            }
            var rb = LxRb();
            lxMedia = LxMediaFrom(rb);
            int prof = 0;
            if (IxCfg.Details)
            {
                var loot = LxProfiles(LxMapXml("SerializedLootableContainerData"), false);
                var vend = LxProfiles(LxMapXml("SerializedVendingContainerData"), true);
                prof = loot.Count + vend.Count;
                foreach (var pd in RbPrefabs() ?? new List<PrefabData>())
                {
                    string tag = LxTag(pd.category); if (string.IsNullOrEmpty(tag)) continue;
                    string path = StringPool.Get(pd.id); if (path == null) continue;
                    List<LxEntry> l; bool v = path.IndexOf("vending", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!(v ? vend : loot).TryGetValue(tag, out l)) continue;
                    lxSpots.Add(new LxSpot { Prefab = path, Spot = V3x(pd.position), Entries = l, Vend = v });
                }
            }
            int resp = 0, extT = 0;
            lxExt = IxCfg.Respawn && IxCfg.ExtWin && LxExtLoaded();   // resp49
            if (lxExt) LxExtPrep();
            foreach (var r in LxResps())
            {
                if (r.Claimed) continue;
                if (r.ExtTimed) extT++;
                var e = LxFind(r);
                if (e != null) { r.Live = e; r.Rot = e.transform.rotation; LxRefreshTime(r); }
                resp++;
            }
            if (lxSpots.Count > 0 || resp > 0) lxTimer = timer.Every(5f, LxTick);
            int swept = LxSweep();
            timer.Once(10f, () => LxSweep());
            lxStatus = $"{prof} profile(s) with item details on {lxSpots.Count} container(s), {lxMedia.Count} audio / picture file(s), {resp} respawn timer(s) (+{LxResps().Count - resp} on the loot feature's boxes){(extT > 0 ? $", {extT} of them respawned by the server extension with that time" : "")}{(lxExt ? "; the server extension's own respawn waits for them" : "")}; {swept} item(s) done at start";
            Puts("Item details / respawn: " + lxStatus);
        }
        private static string LxTag(string category) { if (string.IsNullOrEmpty(category)) return ""; var a = category.Split(':'); return a.Length > 3 ? a[3] : ""; }

        private void LxUnload()
        {
            lxTimer?.Destroy(); lxTimer = null;
            lxSpots.Clear(); lxOwner.Clear(); lxCache.Clear();
            if (lxResps != null) foreach (var r in lxResps) LxUnhold(r);   // resp49: held boxes come back as the extension left them
            lxExt = false;
        }

        // resp49 — respawn timers over the server extension's own respawn. The extension tracks the map's loot containers and puts
        // a killed one back after its loot profile's respawn rate (or its config time; then again later while a player is within
        // 20 m or a building within 10 m); it keeps the new box as the one it tracks. For a box with a Rust Build time the plugin
        // keeps that box hidden (no networking, colliders off, untouched otherwise) until the time is up and then shows it, so
        // the extension still has its box, fills and refreshes it as always. When the extension is later than the time, the
        // plugin puts its own box there (filled from the profile) and the extension's box, when it comes, waits hidden for the
        // next time. Loot containers of the protected data block get the time from the extension (written there): the plugin only
        // holds the ones it brings back earlier (after a first respawn it puts them back within a minute) and never spawns its own.
        // Unload / reload / config off: held boxes are shown again (the plugin's own box at that spot goes), nothing else changes.
        private static bool LxExtLoaded()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string n = a.GetName().Name;
                    if (string.Equals(n, "Oxide.Ext." + LxExtWord, StringComparison.OrdinalIgnoreCase) || string.Equals(n, "Harmony." + LxExtWord + ".Extension", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        private void LxExtPrep()
        {
            lxFill = LxFillProfiles(LxMapXml("SerializedLootableContainerData"));
            var pf = RbPrefabs() ?? new List<PrefabData>();
            foreach (var r in LxResps())
            {
                if (r.Claimed) continue;
                PrefabData at = null;
                foreach (var pd in pf) if (pd?.position != null && Vector3.Distance(V3x(pd.position), r.Spot) < 1f && StringPool.Get(pd.id) == r.Prefab) { at = pd; break; }
                r.Tag = at != null ? LxTag(at.category) : "";
                // not in the map's prefab list = an entity record of the protected data block: the extension spawns it and
                // respawns it after the time Rust Build wrote there (loot containers); the plugin only holds one that comes earlier
                r.ExtTimed = at == null && r.Prefab.IndexOf("vending", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }

        private void OnEntitySpawned(LootContainer e) { if (lxExt) LxArrived(e); }
        private void OnEntitySpawned(NPCVendingMachine e) { if (lxExt) LxArrived(e); }

        private void LxArrived(BaseEntity e)
        {
            if (e == null || e.IsDestroyed || lxResps == null || lxOwnSpawn) return;
            var p = e.transform.position; float now = Time.time;
            foreach (var r in lxResps)
            {
                if (r.Claimed || r.Prefab != e.PrefabName || Vector3.Distance(r.Spot, p) >= 1f) continue;
                if (r.Live == e || r.Held == e) return;
                bool up = r.Live != null && !r.Live.IsDestroyed;
                if (!LxHoldArrival(up, r.At, now)) { r.Live = e; r.Own = false; r.At = -1f; LxRefreshTime(r); return; }
                if (r.Held != null && !r.Held.IsDestroyed) return;   // one held box per spot
                r.Held = e; r.HeldCols = new List<Collider>();
                foreach (var c in e.GetComponentsInChildren<Collider>()) if (c != null && c.enabled) { c.enabled = false; r.HeldCols.Add(c); }
                e.limitNetworking = true; lxHeldN++;
                if (config.Verbose) Puts($"Respawn timer: {Short(r.Prefab)} at {r.Spot} came back early, held until {(up ? "the one there goes and " : "")}its time is up ({Mathf.Max(0f, r.At - now):0} s)");
                return;
            }
        }

        private bool LxShow(LxResp r)
        {
            var e = r.Held; r.Held = null;
            if (e == null || e.IsDestroyed) { r.HeldCols = null; return false; }
            if (r.HeldCols != null) foreach (var c in r.HeldCols) if (c != null) c.enabled = true;
            r.HeldCols = null;
            e.limitNetworking = false;
            e.SendNetworkUpdateImmediate();
            return true;
        }

        private void LxUnhold(LxResp r)
        {
            if (r.Held == null) return;
            if (r.Held.IsDestroyed) { r.Held = null; r.HeldCols = null; return; }
            if (r.Own && r.Live != null && !r.Live.IsDestroyed) { r.Live.Kill(); r.Live = null; }   // the plugin's own box gives way to the extension's
            var e = r.Held;
            if (LxShow(r) && (r.Live == null || r.Live.IsDestroyed)) { r.Live = e; r.Own = false; }
        }

        // OnEntityKill can be cancelled by another plugin (the extension keeps its map vending machines): checked on the next tick
        private void OnEntityKill(BaseNetworkable bn)
        {
            if (lxResps == null || lxTimer == null || !(bn is LootContainer || bn is NPCVendingMachine)) return;
            foreach (var r in lxResps)
            {
                if (r.Held != bn && (r.Live != bn || r.Claimed)) continue;
                if (lxExt && bn is NPCVendingMachine m && m.vendingOrders != null) r.Orders = m.vendingOrders;   // the extension's stock for the next one
                var rr = r;
                NextTick(() => LxGone(rr, bn));
                return;
            }
        }
        private void LxGone(LxResp r, BaseNetworkable bn)
        {
            if (bn != null && !bn.IsDestroyed) return;
            if (r.Held == bn) { r.Held = null; r.HeldCols = null; return; }
            if (r.Live != bn) return;
            r.Live = null; r.Own = false;
            if (r.At < 0f) LxWait(r);
        }
        // the time is up at At; a one-off tick then (the 5 s tick is only the fallback)
        private void LxWait(LxResp r)
        {
            float d = LxDelay(r); r.At = Time.time + d;
            timer.Once(d + 0.05f, () => { if (lxTimer != null) LxTick(); });
        }
        private float LxDelay(LxResp r) => Mathf.Max(30f, (float)(r.Min + lxRnd.NextDouble() * (r.Max - r.Min)) * 60f);

        // the plugin's own box at a profile spot (the extension fills only the boxes it spawns): the profile's loot, as the extension does
        private void LxFillOwn(LxResp r, BaseEntity ent)
        {
            if (ent is NPCVendingMachine m && r.Orders != null)
            {
                m.vendingOrders = r.Orders;
                try { m.InstallFromVendingOrders(); } catch (Exception ex) { PrintError("respawn vending stock: " + ex.Message); }
                return;
            }
            var lc = ent as LootContainer; LxFillProf p;
            if (lc == null || string.IsNullOrEmpty(r.Tag) || !lxFill.TryGetValue(r.Tag, out p)) return;
            lc.CancelInvoke(lc.SpawnLoot);
            for (int i = 0; i < 200 && lc.inventory?.itemList != null && lc.inventory.itemList.Count > 0; i++) { var it = lc.inventory.itemList[0]; it.RemoveFromContainer(); it.Remove(); }
            var roll = LxFillRoll(p, lxRnd);
            lc.inventory.ServerInitialize(null, Math.Max(roll.Count, 1));
            lc.inventory.GiveUID();
            foreach (var kv in roll)
            {
                Item item;
                if (kv.Key.Bp)
                {
                    item = ItemManager.CreateByName("blueprintbase", kv.Value, 0UL);
                    var def = ItemManager.FindItemDefinition(kv.Key.Short);
                    if (item != null) item.blueprintTarget = def != null ? def.itemid : 0;
                }
                else item = ItemManager.CreateByName(kv.Key.Short, kv.Value, 0UL);
                if (item == null) continue;
                if (!kv.Key.Bp) LxApply(item, kv.Key.X);
                if (!item.MoveToContainer(lc.inventory)) item.Remove();
            }
        }

        private BaseEntity LxFind(LxResp r)
        {
            var list = new List<BaseEntity>(); Vis.Entities(r.Spot, 1f, list, -1, QueryTriggerInteraction.Collide);
            foreach (var e in list) if (e != null && !e.IsDestroyed && e.PrefabName == r.Prefab) return e;
            return null;
        }

        // a loot container that refills instead of breaking takes the respawn time as its refill time
        private void LxRefreshTime(LxResp r)
        {
            var lc = r.Live as LootContainer;
            if (lc == null || lc.destroyOnEmpty) return;
            lc.minSecondsBetweenRefresh = Math.Max(60f, r.Min * 60f); lc.maxSecondsBetweenRefresh = Math.Max(lc.minSecondsBetweenRefresh, r.Max * 60f);
        }

        private void LxTick()
        {
            float now = Time.time;
            foreach (var r in LxResps())
            {
                if (r.Claimed || r.Live != null && !r.Live.IsDestroyed) continue;
                var e = LxFind(r);
                if (e != null) { r.Live = e; r.Own = false; r.At = -1f; LxRefreshTime(r); continue; }   // back by other means
                if (r.At < 0f) { LxWait(r); continue; }
                if (now < r.At) continue;
                if (r.Held != null) { var h0 = r.Held; if (LxShow(r)) { r.Live = h0; r.Own = false; r.At = -1f; lxShown++; LxRefreshTime(r); if (config.Verbose) Puts($"Respawn timer: {Short(r.Prefab)} back at {r.Spot} (held box shown)"); continue; } }   // resp49
                if (r.ExtTimed) continue;   // resp49: the extension brings it back within the same time (an early one is held)
                var ent = GameManager.server.CreateEntity(r.Prefab, r.Spot, r.Rot, true);
                if (ent == null) { r.At = now + 600f; continue; }
                lxOwnSpawn = true; try { ent.Spawn(); } finally { lxOwnSpawn = false; }
                r.Live = ent; r.Own = true; r.At = -1f; lxRespawned++;
                LxRefreshTime(r);
                if (lxExt) LxFillOwn(r, ent);   // resp49
                foreach (var h in lxHooks.Values) { try { h(ent); } catch (Exception ex) { PrintError("respawn hook: " + ex.Message); } }
                if (config.Verbose) Puts($"Respawn timer: {Short(r.Prefab)} back at {r.Spot}");
            }
        }

        private LxSpot LxSpotOf(BaseEntity owner)
        {
            if (owner == null || owner.net == null || lxSpots.Count == 0) return null;
            LxSpot s;
            if (lxOwner.TryGetValue(owner.net.ID.Value, out s)) return s;
            s = null; var p = owner.transform.position;
            foreach (var c in lxSpots) if (c.Prefab == owner.PrefabName && Vector3.Distance(c.Spot, p) < 1f) { s = c; break; }
            if (lxOwner.Count > 5000) lxOwner.Clear();
            lxOwner[owner.net.ID.Value] = s;
            return s;
        }

        private void OnItemAddedToContainer(ItemContainer container, Item item)
        {
            if (lxSpots.Count == 0 || item == null || container == null || item.info == null) return;
            var owner = container.entityOwner;
            if (!(owner is LootContainer) && !(owner is NPCVendingMachine)) return;
            if (lxDone.Contains(item.uid.Value)) return;
            var s = LxSpotOf(owner);
            if (s == null) return;
            var e = LxPick(s, item);
            if (e == null) return;
            lxDone.Add(item.uid.Value);
            NextTick(() => { if (item != null && item.parent == container) { LxApplyStack(item, e.X); if (s.Vend) LxSellSkin(owner as NPCVendingMachine, s); } });
        }

        private LxEntry LxPick(LxSpot s, Item item)
        {
            bool bp = item.IsBlueprint();
            string sn = bp ? item.blueprintTargetDef?.shortname : item.info.shortname;
            if (bp || sn == null) return null;
            LxEntry pick = null; int n = 0;
            foreach (var e in s.Entries) if (!e.Bp && e.Short == sn && lxRnd.Next(++n) == 0) pick = e;
            return pick;
        }

        // items already in the tracked containers (filled before this feature started)
        private int LxSweep()
        {
            int n = 0;
            if (lxSpots.Count == 0) return 0;
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var st = bn as BaseEntity;
                var inv = (bn as LootContainer)?.inventory ?? (bn as NPCVendingMachine)?.inventory;
                if (st == null || st.IsDestroyed || inv == null) continue;
                var s = LxSpotOf(st); if (s == null) continue;
                foreach (var it in new List<Item>(inv.itemList))
                {
                    if (it == null || lxDone.Contains(it.uid.Value)) continue;
                    var e = LxPick(s, it); if (e == null) continue;
                    lxDone.Add(it.uid.Value); LxApplyStack(it, e.X); n++;
                }
                if (s.Vend) LxSellSkin(st as NPCVendingMachine, s);
            }
            return n;
        }

        // sell orders of skinned items show (and only take) the skinned stock
        private void LxSellSkin(NPCVendingMachine m, LxSpot s)
        {
            if (m == null || m.IsDestroyed || m.sellOrders?.sellOrders == null) return;
            bool changed = false;
            foreach (var o in m.sellOrders.sellOrders)
            {
                if (o.itemToSellIsBP || o.sellSkinId != 0) continue;
                foreach (var e in s.Entries)
                {
                    if (e.Bp || e.X.Skin == 0) continue;
                    var def = ItemManager.FindItemDefinition(e.Short);
                    if (def == null || def.itemid != o.itemToSellID) continue;
                    bool stock = false; foreach (var it in m.inventory.itemList) if (it.info.itemid == o.itemToSellID && it.skin == e.X.Skin) { stock = true; break; }
                    if (stock) { o.sellSkinId = e.X.Skin; changed = true; }
                    break;
                }
            }
            if (changed) { m.RefreshSellOrderStockLevel(); m.SendNetworkUpdate(); }
        }

        private LxItem LxGet(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            LxItem x;
            if (!lxCache.TryGetValue(json, out x)) lxCache[json] = x = LxParse(json);
            return x;
        }
        // loadout / dig / loot feature: the details on an item the plugin just made
        private Item LxApply(Item item, string json)
        {
            if (item == null || !IxCfg.Details) return item;
            var x = LxGet(json);
            if (x == null) return item;
            if (item.uid.Value != 0) lxDone.Add(item.uid.Value);
            LxApplyTo(item, x);
            return item;
        }

        // a stack in a box / shop: a split (taking some, buying one) keeps only skin and name, so items with more details are
        // made single items first
        private void LxApplyStack(Item item, LxItem x)
        {
            bool deep = x.Mods != null || x.Contents != null || !string.IsNullOrEmpty(x.Liquid) || !string.IsNullOrEmpty(x.Ammo) || x.AmmoAmount > 0 || !string.IsNullOrEmpty(x.Text) || x.Cond > 0 || !string.IsNullOrEmpty(x.Audio) || !string.IsNullOrEmpty(x.Photo);
            var cont = item.parent;
            if (deep && item.amount > 1 && cont != null && item.amount <= 100)
            {
                int extra = item.amount - 1; item.amount = 1; item.MarkDirty();
                for (int k = 0; k < extra; k++)
                {
                    var n = ItemManager.Create(item.info, 1, 0UL);
                    if (n == null) break;
                    lxDone.Add(n.uid.Value); LxApplyTo(n, x);
                    if (!n.MoveToContainer(cont)) { n.Remove(); break; }
                }
            }
            LxApplyTo(item, x);
        }

        private void LxApplyTo(Item item, LxItem x)
        {
            if (item == null || x == null) return;
            try
            {
                var held = item.GetHeldEntity();
                if (x.Skin != 0) { item.skin = x.Skin; if (held != null) { held.skinID = x.Skin; held.SendNetworkUpdate(); } }
                if (!string.IsNullOrEmpty(x.Name)) item.name = x.Name;
                if (!string.IsNullOrEmpty(x.Text)) item.text = x.Text;
                if (x.Cond > 0 && item.hasCondition) item.condition = item.maxCondition * Mathf.Clamp01(x.Cond / 100f);
                if (item.contents != null)
                {
                    if (!string.IsNullOrEmpty(x.Liquid) && x.LiquidAmount > 0) LxSub(item, x.Liquid, x.LiquidAmount, 0);
                    if (x.Mods != null) foreach (var m in x.Mods) if (m != null) LxSub(item, m.Item, 1, m.Skin);
                    if (x.Contents != null) foreach (var c in x.Contents) if (c != null) LxSub(item, c.Item, Math.Max(1, c.Amount), c.Skin);
                }
                var proj = held as BaseProjectile;
                if (proj != null && proj.primaryMagazine != null && (x.AmmoAmount > 0 || !string.IsNullOrEmpty(x.Ammo)))
                {
                    var def = string.IsNullOrEmpty(x.Ammo) ? null : ItemManager.FindItemDefinition(x.Ammo);
                    if (def != null) proj.primaryMagazine.ammoType = def;
                    int want = Math.Max(0, x.AmmoAmount);
                    proj.primaryMagazine.contents = Math.Min(want, proj.primaryMagazine.capacity);
                    proj.SendNetworkUpdateImmediate();
                    if (x.Mods != null && x.Mods.Count > 0)   // a bigger magazine attachment changes the capacity a moment later
                        timer.Once(0.6f, () => { if (proj != null && !proj.IsDestroyed) { proj.primaryMagazine.contents = Math.Min(want, proj.primaryMagazine.capacity); proj.SendNetworkUpdate(); } });
                }
                if (!string.IsNullOrEmpty(x.Audio)) LxCassette(item, x.Audio);
                if (!string.IsNullOrEmpty(x.Photo)) LxPhoto(item, x.Photo);
                item.MarkDirty();
                lxApplied++;
            }
            catch (Exception ex) { PrintWarning($"Item details on {item.info?.shortname}: {ex.Message}"); }
        }

        private void LxSub(Item parent, string sn, int amount, ulong skin)
        {
            if (string.IsNullOrEmpty(sn)) return;
            var it = ItemManager.CreateByName(sn, amount, skin);
            if (it == null) { PrintWarning($"Item details: unknown item '{sn}'"); return; }
            if (skin != 0) { var h = it.GetHeldEntity(); if (h != null) h.skinID = skin; }
            if (!it.MoveToContainer(parent.contents)) it.Remove();
        }

        private BaseEntity LxSubEntity(Item item)
        {
            if (item?.instanceData == null || item.instanceData.subEntity.Value == 0) return null;
            return BaseNetworkable.serverEntities.Find(item.instanceData.subEntity) as BaseEntity;
        }

        private void LxCassette(Item item, string id)
        {
            byte[] data; if (!lxMedia.TryGetValue(id, out data)) { PrintWarning($"Item details: cassette audio {id} is not in the map"); return; }
            var cas = LxSubEntity(item) as Cassette;
            if (cas == null || cas.net == null) return;
#if RB_LEGACY   //#only source
            uint crc = FileStorage.server.Store(data, FileStorage.Type.ogg, cas.net.ID);   //#only legacy
#else   //#only source
            FileStorage.server.Store(cas.net.ID, 0UL, FileStorage.Type.ogg, data);   //#only main staging
            uint crc = FileStorage.ComputeCrc(data);   //#only main staging
#endif   //#only source
            cas.SetAudioId(crc, 0UL);
        }

        private void LxPhoto(Item item, string id)
        {
            byte[] data; if (!lxMedia.TryGetValue(id, out data)) { PrintWarning($"Item details: photo {id} is not in the map"); return; }
            var pe = LxSubEntity(item) as PhotoEntity;
            if (pe != null) pe.SetImageData(0UL, data);
        }

        // rustbuild.items [reload]
        [ConsoleCommand("rustbuild.items")]
        private void CmdItems(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            if (arg.GetString(0, "") == "reload") { LoadConfig(); LxLoadAll(true); }
            int live = 0, waiting = 0, held = 0; foreach (var r in LxResps()) { if (r.Claimed) continue; if (r.Live != null && !r.Live.IsDestroyed) live++; else waiting++; if (r.Held != null && !r.Held.IsDestroyed) held++; }
            arg.ReplyWith($"RustBuildHelper item details / respawn: {lxStatus}; details put on {lxApplied} item(s); respawn timers: {live} in place, {waiting} waiting, {lxRespawned} respawned{(lxExt ? $"; server extension's boxes: {lxHeldN} held, {lxShown} shown on time, {held} held now" : "")}");
        }
        #endregion
        //#endfeature

        #region Server
        private const string PermAdmin = "rustbuildhelper.admin";
        private const string SpherePrefab = "assets/prefabs/visualization/sphere.prefab";

        private class Anim
        {
            public BaseEntity Entity; public int Slot; public List<uint> Crcs; public List<int> Delays; public int Frame; public float Next;
            public List<byte[]> Frames; public FileStorage.Type Type;
        }

        private readonly List<Anim> anims = new List<Anim>();
        private readonly HashSet<ulong> locked = new HashSet<ulong>();
        private readonly Dictionary<ulong, SphereEntity> spheres = new Dictionary<ulong, SphereEntity>();
        private Timer animTimer;
        private string lastStatus = "not applied yet";

        private static Configuration sizeConfig;
        private static RustBuildHelper sizeOwner;
        private static string sizeLog;
        private Harmony harmony;

        private void Init()
        {
            permission.RegisterPermission(PermAdmin, this);
            PatchWorldSize();
            RbRestoreInit();   // ext40: entities saved for the server extension, on a server without it
            BskinInit();   // building skins: keep wallpaper outside (bskin23)   //#only bskins
            ExtInit23();   // animals23: map extension features when no server extension is installed   //#only ext
            SpPopInit();   // plug36: spawn population / full-grown tree patches before the world loads   //#only spawnpop
            Plug36Hooks();   // plug36: hooks of features switched off in the config are unsubscribed
        }

        private void OnServerInitialized(bool initial)
        {
            CheckWorldSize();
            timer.Once(initial ? Math.Max(0f, config.StartDelay) : 1f, () => ApplyAll(null));
            timer.Once(initial ? Math.Max(0f, config.StartDelay) : 1f, () => { if (config.Boats) LaunchBoats(false, null); });   //#only boats
            timer.Once(initial ? Math.Max(0f, config.StartDelay) : 1f, Ch47Load);   //#only ch47
            timer.Once(initial ? Math.Max(0f, config.StartDelay) : 1f, CevLoad);   //#only crate
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Early), () => LocksLoad(null));   // key / code locks onto their doors   //#only locks
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Skins), () => BskinApply(null));   // building skins + wallpapers (bskin23)   //#only bskins
            timer.Once(initial ? Math.Max(0f, config.StartDelay) : 1f, CargoLoad);   // cargo22: stops, no-leave areas, sink mode   //#only cargo
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Skins), TpLoad);   // tpdoor22: teleport doors   //#only tpdoor
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Middle), () => UwLabsApply(null));   // uwlab23: lab spawners off   //#only uwlab
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Middle), BbLoad);   // boombox23: boombox stations   //#only boombox
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Middle), DigLoad);   // dig23: dig loot areas   //#only dig
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Middle), LxLoad);   // loot49: item details, respawn timers   //#only items
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Monuments), () => SzApply(null));   // plugin26: safe zones off   //#only safezone
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Monuments), () => QuarryApply(null));   // plugin26: quarry settings   //#only quarry
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Monuments), () => PuzzleApply(null));   // plugin26: puzzle resets   //#only puzzle
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Early), SpLoad);   // spawn30: safe spawns, monument respawn points   //#only spawn
            timer.Once(initial ? Dly(config.Delays.Tropical) : 1f, TropicLoad);   // tropic34: tropical map   //#only tropical
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Early), ExtLoad23);   // animals23: map extension features   //#only ext
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Early), LoadoutLoad);   // plug36: player spawn loadout   //#only loadout
            SpPopStart(initial);   // plug36: spawn populations / full-grown trees   //#only spawnpop
            timer.Once((initial ? Math.Max(0f, config.StartDelay) : 1f) + Dly(config.Delays.Middle), () => SprayApply(null));   // skin37: map sprays   //#only sprays
            if (!initial && ExtRe2State == 2) timer.Once(3f, PairMapDoorControllers);   // ext32: reload after the extension spawned its map entities   //#only ext
        }

        // ext32: the server extension calls this once it has spawned the map's entity records (IO entities, vending machines,
        // loot containers of a complete protected block): skins / signs / scale of those entities are applied again
        [Oxide.Core.Plugins.HookMethod(RbExtWord + "_OnMapDataProcessed")]
        private void RbExtMapDone()
        {
            if (ExtRe2State == 2) timer.Once(2f, () => { ApplyAll(null); PairMapDoorControllers(); });   //#only ext
            if (RbExtDoes("blocks")) timer.Once(2f, () => BskinApply(null));   // ext40: the extension spawned the blocks: container colours and wallpaper   //#only bskins
            timer.Once(3f, () => LxSweep());   // loot49: items the extension put into profile containers   //#only items
        }

        // ext32: a map door controller the extension spawned pairs only with a door its own 1 m check finds (it misses doors a
        // little further off): pair the unpaired ones with the nearest door within 2 m, as the editor shows it
        private void PairMapDoorControllers()
        {
            int n = 0; var list = new List<Door>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var dm = bn as DoorManipulator;
                if (dm == null || dm.IsDestroyed || dm.OwnerID != 0 || dm.targetDoor != null) continue;
                list.Clear();
                Vis.Entities(dm.transform.position, 2f, list, 2097152, QueryTriggerInteraction.Ignore);
                Door best = null; float bd = float.PositiveInfinity;
                foreach (var d in list) { if (d == null || d.IsDestroyed) continue; float k = Vector3.Distance(d.transform.position, dm.transform.position); if (k < bd) { bd = k; best = d; } }
                if (best != null) { dm.SetTargetDoor(best); n++; }
            }
            if (n > 0) Puts($"Door controllers: {n} paired with the nearest door (within 2 m)");
        }

        // ext40 — maps saved with "Server extension runs everything it can" (or with NPC patrols / protected data):
        // the map's block for the server extension holds entities that are not in the map's prefab list (IO, vending machines,
        // profile boxes, and from the extension's 2.0.19 signs with still pictures and skinned building blocks): the extension
        // spawns them. On a server without the extension (none for that server, or an older one that does not read the block)
        // they are put back into the prefab list before the world is made, so the game spawns them as on any other map and the
        // plugin runs them. The block "rustbuild.ext" names what the extension does from its 2.0.19: signs, blocks, stops.
        private const string RbExtWord = "Rust" + "Edit", RbExtBlock = "rust" + "edit";
        private static Harmony restoreHarmony;
        private static RustBuildHelper restoreOwner;
        private static HashSet<string> rbExtParts;

        // the server extension's version (null: not loaded)
        private static System.Version RbExtVersion()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(a.GetName().Name, "Oxide.Ext." + RbExtWord, StringComparison.OrdinalIgnoreCase)) continue;
                    var p = a.GetType("Oxide.Ext." + RbExtWord + "." + RbExtWord + "Extension")?.GetProperty("GetVersion", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    System.Version v;
                    return System.Version.TryParse(p?.GetValue(null, null)?.ToString() ?? "", out v) ? v : new System.Version(1, 0, 0);
                }
            }
            catch { }
            return null;
        }
        // versions before 2 read only the older map data, not the block
        private static bool RbExtReadsBlock() { var v = RbExtVersion(); return v != null && v.Major >= 2; }

        // does the server extension run this part of the map (signs, blocks, stops)?
        private static bool RbExtDoes(string part)
        {
            var v = RbExtVersion();
            if (v == null || v < new System.Version(2, 0, 19)) return false;
            if (rbExtParts == null)
            {
                int n; bool f; var maps = RbMaps(out n, out f);
                if (maps == null) return false;
                rbExtParts = new HashSet<string>();
                byte[] b = null; foreach (var m in maps) if (m?.name == RbExtBlock && m.data != null) b = RbBlockEntry(m.data, "rustbuild.ext");
                if (b != null)
                {
                    // the names are readable, the content only without a password: then every part the block can name
                    var mm = maps.Find(m => m?.name == RbExtBlock);
                    string t = RbBlockLocked(mm.data) ? "signs,blocks,stops" : Encoding.ASCII.GetString(b);
                    foreach (var w in t.Split(',')) if (w.Length > 0) rbExtParts.Add(w);
                }
            }
            return rbExtParts.Contains(part) && RbExtMapOpen();
        }
        // a protected map the extension has no key for: it runs nothing of it
        private static bool RbExtMapOpen()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if (string.Equals(a.GetName().Name, "Oxide.Ext." + RbExtWord, StringComparison.OrdinalIgnoreCase))
                    {
                        var p = a.GetType("Oxide.Ext." + RbExtWord + "." + RbExtWord + "2." + RbExtWord + "2Map")?.GetProperty("IsDataReadable", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        return p == null || (bool)p.GetValue(null, null);
                    }
            }
            catch { }
            return true;
        }

        // one named entry of the block (protobuf: field 4 = entries, in them 1 = name, 2 = data)
        public static byte[] RbBlockEntry(byte[] b, string name)
        {
            byte[] found = null;
            try
            {
                int i = 0;
                while (i < b.Length)
                {
                    ulong key = RbVarint(b, ref i); int wt = (int)(key & 7);
                    if (wt == 0) { RbVarint(b, ref i); continue; }
                    if (wt == 1) { i += 8; continue; }
                    if (wt == 5) { i += 4; continue; }
                    if (wt != 2) break;
                    int len = (int)RbVarint(b, ref i), end = i + len;
                    if ((key >> 3) == 4)
                    {
                        string n = null; int at = -1, size = 0, j = i;
                        while (j < end)
                        {
                            ulong k2 = RbVarint(b, ref j);
                            if ((k2 & 7) != 2) { RbVarint(b, ref j); continue; }
                            int l2 = (int)RbVarint(b, ref j);
                            if ((k2 >> 3) == 1) n = Encoding.UTF8.GetString(b, j, l2); else if ((k2 >> 3) == 2) { at = j; size = l2; }
                            j += l2;
                        }
                        if (n == name) { found = new byte[at < 0 ? 0 : size]; if (at >= 0) Buffer.BlockCopy(b, at, found, 0, size); }
                    }
                    i = end;
                }
            }
            catch { }
            return found;
        }
        private static ulong RbVarint(byte[] b, ref int i) { ulong v = 0; int sh = 0; while (true) { byte x = b[i++]; v |= (ulong)(x & 0x7f) << sh; if ((x & 0x80) == 0) return v; sh += 7; } }
        private static bool RbBlockLocked(byte[] block) { var v = RbBlockEntry(block, "validator"); return v == null || Encoding.ASCII.GetString(v) != "validator"; }

        // the entities Rust Build moved from the prefab list into the block, back at their places in `prefabs`; returns how many
        private static int RbRestoreInto(List<MapData> maps, List<PrefabData> prefabs, out string why)
        {
            why = null;
            byte[] block = null; if (maps != null) foreach (var m in maps) if (m?.name == RbExtBlock && m.data != null) block = m.data;
            if (block == null || prefabs == null) return 0;
            byte[] mark = RbBlockEntry(block, "rustbuild"), ents = RbBlockEntry(block, "entities");
            if (mark == null || ents == null) return 0;
            if (RbBlockLocked(block)) { why = "This map's prefab and entity data has a password: only the server extension can read it. IO entities, vending machines, profile boxes and signs saved in it are missing on this server."; return 0; }
            try
            {
                var back = new Dictionary<uint, KeyValuePair<int, string>>();
                var mo = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(mark));
                if (mo["n"] != null && (int)mo["n"] >= 0 && (int)mo["n"] != prefabs.Count) return 0;   // they are in the list already
                foreach (var e in mo["ents"] as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray()) back[(uint)e["u"]] = new KeyValuePair<int, string>((int)e["i"], (string)e["c"]);
                if (back.Count == 0) return 0;
                var tok = Newtonsoft.Json.Linq.JToken.Parse(Encoding.UTF8.GetString(ents));
                if (tok.Type == Newtonsoft.Json.Linq.JTokenType.String) tok = Newtonsoft.Json.Linq.JToken.Parse((string)tok);
                VectorData V(Newtonsoft.Json.Linq.JToken v) => new VectorData((float)v["x"], (float)v["y"], (float)v["z"]);
                var put = new List<KeyValuePair<int, PrefabData>>();
                foreach (var o in tok as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray())
                {
                    KeyValuePair<int, string> me;
                    if (o["UniqueId"] == null || !back.TryGetValue((uint)o["UniqueId"], out me)) continue;
                    put.Add(new KeyValuePair<int, PrefabData>(me.Key, new PrefabData { id = (uint)o["PrefabID"], category = me.Value, position = V(o["Position"]), rotation = V(o["Rotation"]), scale = V(o["Scale"]) }));
                }
                put.Sort((x, y) => x.Key.CompareTo(y.Key));
                foreach (var kv in put) prefabs.Insert(Math.Min(kv.Key, prefabs.Count), kv.Value);
                return put.Count;
            }
            catch (Exception ex) { why = "Reading the map's entity data failed: " + ex.Message; return 0; }
        }

        private void RbRestoreInit()
        {
            restoreOwner = this; rbExtParts = null;
            if (RbExtReadsBlock()) return;
            try
            {
                restoreHarmony = new Harmony("rustbuildhelper.restore");
                restoreHarmony.Patch(AccessTools.Method(typeof(World), nameof(World.InitSize), new[] { typeof(uint) }), prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(RestorePrefix)) { priority = Priority.First });
            }
            catch (Exception ex) { PrintWarning("Maps saved for the server extension need it on this server (no Harmony support in Oxide/Carbon): " + ex.Message); restoreHarmony = null; }
        }

        // World.InitSize: the map file is loaded, nothing of it is spawned yet
        private static void RestorePrefix()
        {
            var w = World.Serialization?.world;
            if (w?.prefabs == null || w.maps == null || rbFileCount >= 0) return;
            string why; int had = w.prefabs.Count, n = RbRestoreInto(w.maps, w.prefabs, out why);
            if (n > 0) { rbFileCount = had; restoreOwner?.Puts($"{n} map entities saved for the server extension put back into the map: this server has no extension that spawns them"); }
            if (why != null) restoreOwner?.PrintWarning(why);
        }

        // a sign the extension painted: still pictures on a paintable sign (GIFs, photo frames and pumpkins stay with the plugin)
        private static bool RbExtPainted(BaseEntity e, RbRecord r)
        {
            if (!(e is Signage)) return false;
            foreach (var t in r.Textures) if (t.Frames.Count > 1) return false;
            return true;
        }

        // what the map placed stays where it is, whether or not the game finds something to stand it on
        private object OnEntityStabilityCheck(StabilityEntity e) => RbMapStands(e) ? (object)true : null;
        private object OnEntityGroundMissing(BaseEntity e) => RbMapStands(e) ? (object)true : null;
        private bool RbMapStands(BaseEntity e)
        {
            if (e == null) return false;
            if (BskinMapBlock(e)) return true;   //#only bskins
            if (ExtRuns && Xc.Managed && XmMapPlaced(e)) return true;   //#only ext-vehicles
            return false;
        }

        private void PatchWorldSize()
        {
            sizeConfig = config; sizeOwner = this;
            if (!config.AllowAnySize && config.ForceSize <= 0) return;
            try
            {
                var original = AccessTools.Method(typeof(World), nameof(World.InitSize), new[] { typeof(uint) });
                harmony = new Harmony("rustbuildhelper.worldsize");
                harmony.Patch(original, prefix: new HarmonyMethod(typeof(RustBuildHelper), nameof(InitSizePrefix)));
            }
            catch (Exception ex) { PrintError("Map size override unavailable (needs Harmony support in Oxide/Carbon): " + ex.Message); harmony = null; }
        }

        // World.InitSize(uint) prefix: false = skip the game's clamp
        private static bool InitSizePrefix(uint size)
        {
            var cfg = sizeConfig;
            if (cfg == null) return true;
            bool mapLoaded = World.Cached && World.Serialization?.world != null && World.Serialization.world.size == size;
            uint use = OverrideSize(size, mapLoaded, cfg.AllowAnySize, cfg.ForceSize, out string why);
            if (why != null) { sizeLog = why; sizeOwner?.Puts(why); }
            if (use == 0) return true;
            World.Size = use;
            ConVar.Server.worldsize = (int)use;
            return false;
        }

        private void CheckWorldSize()
        {
            uint fileSize = World.Serialization?.world?.size ?? 0;
            if (fileSize == 0 || World.Size == fileSize && config.ForceSize <= 0) return;
            if (config.ForceSize > 0 && World.Size == config.ForceSize) return;
            if (OverrideSize(fileSize, true, config.AllowAnySize, config.ForceSize, out _) != 0)
                PrintWarning($"The map is {fileSize} m but the server set the world up as {World.Size} m: RustBuildHelper was loaded after the map. Restart the server with the plugin installed.");
        }

        private void Unload()
        {
            harmony?.UnpatchAll("rustbuildhelper.worldsize");
            harmony = null; sizeConfig = null; sizeOwner = null;
            restoreHarmony?.UnpatchAll("rustbuildhelper.restore"); restoreHarmony = null;
            animTimer?.Destroy();
            anims.Clear();
            foreach (var s in new List<SphereEntity>(spheres.Values)) RemoveSphere(s);
            spheres.Clear();
            Ch47Unload();   //#only ch47
            BskinUnload();   // bskin23   //#only bskins
            DigUnload();   // dig23   //#only dig
            CevUnload();   //#only crate
            CargoUnload();   // cargo22   //#only cargo
            UwLabsRestore();   // uwlab23   //#only uwlab
            ExtUnload23();   // animals23   //#only ext
            BbUnload();   // boombox23   //#only boombox
            SzRestore();   // plugin26   //#only safezone
            QuarryRestore();   // plugin26   //#only quarry
            PuzzleRestore();   // plugin26   //#only puzzle
            SpUnload();   // spawn30   //#only spawn
            TropicUnload();   // tropic34   //#only tropical
            SpPopUnload();   // plug36   //#only spawnpop
            SprayUnload();   // skin37   //#only sprays
            LxUnload();   // loot49   //#only items
        }

        private object CanUpdateSign(BasePlayer player, BaseEntity sign)
        {
            if (sign == null || sign.net == null || player == null || !locked.Contains(sign.net.ID.Value)) return null;
            if (player.IsAdmin) return null;
            return false;
        }

        private List<RbRecord> LoadRecords(out string info)
        {
            byte[] blob = LoadBlob(out info);
            if (blob == null) return null;
            string err;
            var recs = ParseData(blob, out err);
            if (err != null) PrintWarning(err);
            info += $"{recs.Count} record(s), {blob.Length / 1024} KB (found by {blobHow})";
            return recs;
        }

        private string blobHow = "none";
        // spawn30: the server drops the map's layers after spawning the world; every feature then read the whole map file again
        // (24 MB map: ~0.3 s and a garbage collect each, also inside the stability hook). The file is read once, the terrain
        // layers are dropped and the rest (data blobs, prefab list) is kept for the other readers.
        private static List<MapData> rbMaps; private static List<PrefabData> rbPrefabs; private static string rbMapsKey;
        private static int rbFileCount = -1;   // ext40: prefabs in the map file when entities were put back into the list (blob names are for the file's count)
        private static readonly HashSet<string> RbTerrainLayers = new HashSet<string> { "terrain", "height", "splat", "biome", "topology", "alpha", "water" };
        private static List<MapData> RbMaps(out int prefabCount, out bool fromFile)
        {
            var ws = World.Serialization;
            fromFile = false;
            prefabCount = rbFileCount >= 0 ? rbFileCount : ws?.world?.prefabs?.Count ?? 0;
            if (ws?.world?.maps != null && ws.world.maps.Count > 0) return ws.world.maps;
            if (rbMapsKey == "memory") { prefabCount = rbFileCount >= 0 ? rbFileCount : rbPrefabs.Count; return rbMaps; }
            string path = Path.Combine(World.MapFolderName ?? "", World.MapFileName ?? "");
            if (string.IsNullOrEmpty(World.MapFileName) || !File.Exists(path)) return null;
            if (rbMapsKey != path)
            {
                var fresh = new WorldSerialization();
                fresh.Load(path);
                rbMaps = new List<MapData>();
                foreach (var m in fresh.world?.maps ?? new List<MapData>()) if (m != null && !RbTerrainLayers.Contains(m.name ?? "")) rbMaps.Add(m);
                rbPrefabs = fresh.world?.prefabs ?? new List<PrefabData>();
                rbFileCount = -1;
                if (!RbExtReadsBlock()) { string why; int had = rbPrefabs.Count; if (RbRestoreInto(rbMaps, rbPrefabs, out why) > 0) rbFileCount = had; }   // ext40
                rbMapsKey = path;
            }
            fromFile = true;
            prefabCount = rbFileCount >= 0 ? rbFileCount : rbPrefabs.Count;
            return rbMaps;
        }
        // while the world spawns the map is still in memory: keep its data blobs and prefab list (references, no copy)
        private void OnWorldPrefabSpawned(GameObject go, string category)
        {
            if (rbMapsKey != null) return;
            var w = World.Serialization?.world;
            if (w?.maps != null && w.maps.Count > 0)
            {
                rbMaps = new List<MapData>();
                foreach (var m in w.maps) if (m != null && !RbTerrainLayers.Contains(m.name ?? "")) rbMaps.Add(m);
                rbPrefabs = new List<PrefabData>(w.prefabs ?? new List<PrefabData>());
                rbMapsKey = "memory";
            }
        }
        private static List<PrefabData> RbPrefabs()
        {
            var p = World.Serialization?.world?.prefabs;
            if (p != null && p.Count > 0) return p;
            int n; bool f; RbMaps(out n, out f);
            return rbPrefabs;
        }

        private byte[] LoadBlob(out string info)
        {
            info = "";
            int count; bool fromFile;
            List<MapData> maps = RbMaps(out count, out fromFile);
            if (fromFile) info = "read from " + Path.Combine(World.MapFolderName ?? "", World.MapFileName ?? "") + ", ";
            byte[] blob = FindBlob(maps, count, out blobHow);
            if (blob == null) info += "this map has no RustBuild data";
            return blob;
        }

        private void ApplyAll(BasePlayer caller)
        {
            animTimer?.Destroy(); anims.Clear();
            string info;
            List<RbRecord> recs;
            try { recs = LoadRecords(out info); }
            catch (Exception ex) { PrintError("Reading the RustBuild data failed: " + ex); return; }
            if (recs == null) { lastStatus = info; Puts(info); Reply(caller, info); return; }

            var byPrefab = new Dictionary<uint, List<BaseEntity>>();
            foreach (var bn in BaseNetworkable.serverEntities)
            {
                var be = bn as BaseEntity;
                if (be == null || be.IsDestroyed || be is SphereEntity) continue;
                List<BaseEntity> l;
                if (!byPrefab.TryGetValue(be.prefabID, out l)) byPrefab[be.prefabID] = l = new List<BaseEntity>();
                l.Add(be);
            }
            int found = 0, missing = 0, signs = 0, skins = 0, scaled = 0, animated = 0, extSigns = 0;
            bool extPaints = RbExtDoes("signs");   // ext40
            var used = new HashSet<BaseEntity>();
            foreach (var r in recs)
            {
                var want = new Vector3(r.X, r.Y, r.Z);
                BaseEntity hit = null;
                List<BaseEntity> cands;
                if (byPrefab.TryGetValue(r.PrefabId, out cands))
                {
                    var pos = new List<float[]>(cands.Count);
                    foreach (var c in cands) { var p = c.transform.position; pos.Add(used.Contains(c) ? null : new[] { p.x, p.y, p.z }); }
                    int k = Nearest(pos, r.X, r.Y, r.Z, config.MatchDistance);
                    if (k >= 0) hit = cands[k];
                }
                if (hit == null)
                {
                    missing++;
                    if (config.Verbose) PrintWarning($"No entity for {Short(r.Prefab)} at {want} (prefab {r.PrefabId})");
                    continue;
                }
                used.Add(hit); found++;
                try
                {
                    if (config.Skins && r.Skin != 0 && hit.skinID != r.Skin) { hit.skinID = r.Skin; hit.SendNetworkUpdate(); skins++; }
                    if (config.Signs && r.Textures.Count > 0 && extPaints && RbExtPainted(hit, r)) { extSigns++; RbSignFinish(hit); }   // ext40: the extension painted it
                    else if (config.Signs && r.Textures.Count > 0) { int a = ApplySign(hit, r); if (a >= 0) { signs++; animated += a; } }
                    if (config.Scale && r.HasScale && !(hit is SprayCanSpray_Decal)) { if (ApplyScale(hit, r)) scaled++; }   // skin37: sprays are sized by SprayApply
                    if (config.Verbose) Puts($"{Short(r.Prefab)} {hit.net.ID.Value} at {hit.transform.position}: skin {r.Skin}, {r.Textures.Count} texture(s), scale {(r.HasScale ? r.UniformScale.ToString("0.##") : "-")}");
                }
                catch (Exception ex) { PrintError($"Applying to {Short(r.Prefab)} at {want} failed: {ex.Message}"); }
            }
            if (anims.Count > 0) animTimer = timer.Every(0.05f, TickAnims);
            lastStatus = $"{info}: {found} entities found, {missing} not found; {signs} signs painted ({animated} animated), {skins} skins, {scaled} scaled{(extSigns > 0 ? $"; {extSigns} sign(s) painted by the server extension" : "")}";
            scaledNow = scaled;
            Puts(lastStatus);
            Reply(caller, lastStatus);
        }

        // returns the number of animated textures, -1 when the entity is not paintable
        private int ApplySign(BaseEntity ent, RbRecord r)
        {
            var sign = ent as ISignage;
            if (sign == null) { PrintWarning($"{Short(r.Prefab)} is not a sign in this game version"); return -1; }
            var id = ent.net.ID;
            int count = Math.Max(1, sign.TextureCount);
            uint[] crcs = new uint[count];
            uint[] cur = sign.GetTextureCRCs();
            if (cur != null) Array.Copy(cur, crcs, Math.Min(cur.Length, count));
            int animated = 0;
            foreach (var t in r.Textures)
            {
                if (t.Slot < 0 || t.Slot >= count) continue;
                if (t.Frames.Count == 0) { if (t.Url.Length > 0) SignUrlFetch(ent, r, t); continue; }   // sign47: picture from its URL
                var ids = new List<uint>();
#if RB_LEGACY   //#only source
                FileStorage.server.RemoveEntityNum(id, (uint)t.Slot);   //#only legacy
                foreach (var f in t.Frames) ids.Add(FileStorage.server.Store(f, sign.FileType, id, (uint)t.Slot));   //#only legacy
#else   //#only source
                // the game keeps one file per sign slot: the first frame is stored, the others are swapped in by TickAnims
                FileStorage.server.Store(id, (ulong)t.Slot, sign.FileType, t.Frames[0]);   //#only main staging
                foreach (var f in t.Frames) ids.Add(FileStorage.ComputeCrc(f));   //#only main staging
#endif   //#only source
                crcs[t.Slot] = ids[0];
                if (ids.Count > 1 && config.Animate)
                {
                    anims.Add(new Anim { Entity = ent, Slot = t.Slot, Crcs = ids, Delays = t.Delays, Next = Time.realtimeSinceStartup + t.Delays[0] / 100f, Frames = t.Frames, Type = sign.FileType });
                    animated++;
                }
            }
#if RB_LEGACY   //#only source
            sign.SetTextureCRCs(crcs);   //#only legacy
#else   //#only source
            sign.RefreshFileCrcs();   //#only main staging
#endif   //#only source
            RbSignFinish(ent);
            return animated;
        }

        private void RbSignFinish(BaseEntity ent)
        {
            if (config.LockSigns)
            {
                ent.SetFlagLocal(BaseEntity.Flags.Locked, true);
                locked.Add(ent.net.ID.Value);
            }
            var neon = ent as NeonSign;
            if (neon != null && config.PowerNeon) neon.UpdateHasPower(100, 0);
            ent.SendNetworkUpdate();
        }

        #region sign47: sign pictures from an image URL (the texture stores no frames: downloaded here, fitted to the sign)
        private readonly Dictionary<string, byte[]> signUrlPng = new Dictionary<string, byte[]>();
#if FERRITE
        private static readonly Type ImgConv = typeof(Ferrite.ImageConversion);
#else
        private static readonly Type ImgConv = Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule");
#endif

        private void SignUrlFetch(BaseEntity ent, RbRecord r, RbTexture t)
        {
            int w = Math.Max(1, r.Width > 0 ? r.Width : 512), h = Math.Max(1, r.Height > 0 ? r.Height : 256);
            string key = t.Url + "|" + w + "x" + h + "|" + t.Fit + "|" + t.Rot.ToString(CultureInfo.InvariantCulture);
            byte[] png;
            if (signUrlPng.TryGetValue(key, out png)) { SignUrlApply(ent, r, t, png); return; }
            SignUrlDownload(ent, r, t, w, h, key);
        }

        // downloaded on a worker (System.Net.WebClient), fitted and applied on the main thread
        private void SignUrlDownload(BaseEntity ent, RbRecord r, RbTexture t, int w, int h, string key)
        {
            Uri uri;
            if (!Uri.TryCreate(t.Url, UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) { PrintWarning($"Sign image link \"{t.Url}\" is not a web address"); return; }
            var wc = new System.Net.WebClient();
            wc.Headers.Add("User-Agent", "RustBuildHelper");
            wc.DownloadDataCompleted += (s, e) =>
            {
                byte[] data = e.Error == null && !e.Cancelled ? e.Result : null;
                string err = e.Error?.Message ?? "cancelled";
                wc.Dispose();
                NextTick(() =>
                {
                    if (data == null) { PrintWarning($"Sign image \"{t.Url}\" could not be downloaded: {err}"); return; }
                    byte[] png = SignUrlFit(data, w, h, t.Fit, t.Rot);
                    if (png == null) { PrintWarning($"Sign image \"{t.Url}\" is not a PNG or JPG picture"); return; }
                    signUrlPng[key] = png;
                    if (ent != null && !ent.IsDestroyed) SignUrlApply(ent, r, t, png);
                });
            };
            wc.DownloadDataAsync(uri);
        }

        private void SignUrlApply(BaseEntity ent, RbRecord r, RbTexture t, byte[] png)
        {
            var one = new RbRecord { PrefabId = r.PrefabId, Prefab = r.Prefab, Kind = r.Kind, Width = r.Width, Height = r.Height, Slots = r.Slots };
            one.Textures.Add(new RbTexture { Slot = t.Slot, Frames = new List<byte[]> { png }, Delays = new List<int> { 10 } });
            try { if (ApplySign(ent, one) >= 0 && config.Verbose) Puts($"{Short(r.Prefab)}: picture from {t.Url}"); }
            catch (Exception ex) { PrintError($"Sign image from {t.Url} failed: {ex.Message}"); }
        }

        // decode (Unity's ImageConversion, looked up by reflection), turn clockwise by rot, fit (crop / fit / stretch) to w x h, PNG
        private static byte[] SignUrlFit(byte[] data, int w, int h, string fit, float rot)
        {
            if (ImgConv == null || data == null || data.Length == 0) return null;
            var load = ImgConv.GetMethod("LoadImage", new[] { typeof(Texture2D), typeof(byte[]) });
            var enc = ImgConv.GetMethod("EncodeToPNG", new[] { typeof(Texture2D) });
            if (load == null || enc == null) return null;
            var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            var dst = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try
            {
                if (!(bool)load.Invoke(null, new object[] { src, data })) return null;
                float a = rot * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a);
                float sw = src.width, sh = src.height;
                float rw = Mathf.Abs(sw * c) + Mathf.Abs(sh * s), rh = Mathf.Abs(sw * s) + Mathf.Abs(sh * c);   // turned picture's size
                float kx, ky;
                if (fit == "stretch") { kx = w / rw; ky = h / rh; }
                else { float k = fit == "fit" ? Mathf.Min(w / rw, h / rh) : Mathf.Max(w / rw, h / rh); kx = ky = k; }
                var px = new Color32[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        // destination (image y down, centred) → turned picture → source picture (inverse clockwise turn)
                        float dx = (x + 0.5f - w * 0.5f) / kx, dy = (y + 0.5f - h * 0.5f) / ky;
                        float fx = c * dx + s * dy + sw * 0.5f, fy = -s * dx + c * dy + sh * 0.5f;
                        var col = fx < 0 || fy < 0 || fx >= sw || fy >= sh ? new Color32(0, 0, 0, 0) : (Color32)src.GetPixelBilinear(fx / sw, 1f - fy / sh);
                        px[(h - 1 - y) * w + x] = col;
                    }
                dst.SetPixels32(px); dst.Apply(false);
                return enc.Invoke(null, new object[] { dst }) as byte[];
            }
            catch { return null; }
            finally { UObject.Destroy(src); UObject.Destroy(dst); }
        }
        #endregion

        private void TickAnims()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = anims.Count - 1; i >= 0; i--)
            {
                var a = anims[i];
                if (a.Entity == null || a.Entity.IsDestroyed) { anims.RemoveAt(i); continue; }
                if (now < a.Next) continue;
                a.Frame = (a.Frame + 1) % a.Crcs.Count;
                a.Next = now + a.Delays[a.Frame] / 100f;
                var sign = a.Entity as ISignage;
#if RB_LEGACY   //#only source
                uint[] crcs = (uint[])sign.GetTextureCRCs().Clone();   //#only legacy
                if (a.Slot < crcs.Length) { crcs[a.Slot] = a.Crcs[a.Frame]; sign.SetTextureCRCs(crcs); }   //#only legacy
#else   //#only source
                StagingFrame(a, sign);   //#only main staging
#endif   //#only source
            }
        }
//#feature main staging
#if !RB_LEGACY   //#only source

        // the slot's file is swapped in the file cache only (no database write per frame); the database keeps frame 0
        private static System.Reflection.MethodInfo fsAddToCache;
        private static Type fsSlot;
        private static bool fsLooked;

        private void StagingFrame(Anim a, ISignage sign)
        {
            var id = a.Entity.net.ID;
            uint crc = a.Crcs[a.Frame];
            if (!fsLooked)
            {
                fsLooked = true;
                fsSlot = typeof(FileStorage).GetNestedType("Slot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                fsAddToCache = typeof(FileStorage).GetMethod("AddToCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (fsSlot == null || fsAddToCache == null || fsAddToCache.GetParameters().Length != 5) { fsAddToCache = null; PrintWarning("animated signs: file cache not found, frames are written to the files database"); }
            }
            bool cached = false;
            if (fsAddToCache != null)
                try { fsAddToCache.Invoke(FileStorage.server, new object[] { Activator.CreateInstance(fsSlot, id, (ulong)a.Slot), crc, a.Frames[a.Frame], null, 0u }); cached = true; }
                catch (Exception e) { fsAddToCache = null; PrintWarning("animated signs: " + (e.InnerException ?? e).Message); }
            if (!cached) FileStorage.server.Store(id, (ulong)a.Slot, a.Type, a.Frames[a.Frame]);
            uint[] crcs = sign.GetTextureCRCs();
            if (crcs != null && a.Slot < crcs.Length) crcs[a.Slot] = crc;
            crcs = sign.GetTextureCRCs();
            if (crcs == null || a.Slot >= crcs.Length || crcs[a.Slot] != crc) sign.RefreshFileCrcs();   // a copy (photo frame): read back from the cache
            else a.Entity.SendNetworkUpdate();
        }
#endif   //#only source
//#endfeature

        // Entities have no network scale (clients draw them at 1): parent the entity to a SphereEntity, which clients do scale,
        // with its children. Uniform only. Colliders follow on the server, the entity stays a map entity.
        private int scaledNow;
        private bool ApplyScale(BaseEntity ent, RbRecord r)
        {
#if RB_LEGACY   //#only source
            return ApplySphereScale(ent, r.UniformScale);   //#only legacy
#else   //#only source
            // ext40: the game sends an entity's own scale to the players when networkEntityScale is set (all three axes); the server
            // extension does the same from its 2.0.19, so it does not matter which of the two comes first //#only main staging
            var old = ent.GetParentEntity() as SphereEntity; if (old != null) RemoveSphere(old);   // scaled by an older version of this plugin   //#only main staging
            var want = new Vector3(r.SX, r.SY, r.SZ);   //#only main staging
            if ((want - Vector3.one).magnitude < 0.01f || want.x == 0f || want.y == 0f || want.z == 0f) return false;   //#only main staging
            if (ent.GetParentEntity() != null) { PrintWarning($"{ent.ShortPrefabName} is parented to another entity; not scaled"); return false; }   //#only main staging
            if (ent.networkEntityScale && (ent.transform.localScale - want).magnitude < 0.001f) return true;   //#only main staging
            ent.transform.localScale = want; ent.networkEntityScale = true;   //#only main staging
            ent.SendNetworkUpdateImmediate();   //#only main staging
            return true;   //#only main staging
#endif   //#only source
        }

        // before the game had its own entity scale: the entity sits in a scaled sphere
        private bool ApplySphereScale(BaseEntity ent, float s)
        {
            var parent = ent.GetParentEntity() as SphereEntity;
            if (Mathf.Abs(s - 1f) < 0.01f) { if (parent != null) RemoveSphere(parent); return false; }
            if (parent == null)
            {
                if (ent.GetParentEntity() != null) { PrintWarning($"{ent.ShortPrefabName} is parented to another entity; not scaled"); return false; }
                var sphere = GameManager.server.CreateEntity(SpherePrefab, ent.transform.position, ent.transform.rotation) as SphereEntity;
                if (sphere == null) return false;
                sphere.currentRadius = 1f; sphere.lerpRadius = 1f;
                sphere.Spawn();
                ent.transform.localScale = Vector3.one;   // the server spawned it with the map scale
                ent.SetParent(sphere, false, true);
                ent.transform.localPosition = Vector3.zero;
                ent.transform.localRotation = Quaternion.identity;
                parent = sphere;
            }
            parent.LerpRadiusTo(s, 10000f);   // SphereEntity.Update snaps to it and networks the new scale
            spheres[ent.net.ID.Value] = parent;
            ent.SendNetworkUpdateImmediate();
            return true;
        }

        private void RemoveSphere(SphereEntity sphere)
        {
            if (sphere == null || sphere.IsDestroyed) return;
            foreach (var child in new List<BaseEntity>(sphere.children))
            {
                if (child == null) continue;
                var pos = child.transform.position; var rot = child.transform.rotation;
                child.SetParent(null, true, true);
                child.transform.SetPositionAndRotation(pos, rot);
                child.transform.localScale = Vector3.one;
                child.SendNetworkUpdateImmediate();
            }
            sphere.Kill();
        }

        //#feature boats
        // ------------------------------------------------------------------ player boats
        private const string BoatPrefab = "assets/prefabs/boat/playerboat.prefab";
        private const string BoatDataFile = "RustBuildHelper_boats";
        private string boatStatus = "no boats launched yet";

        public class BoatState
        {
            public string WipeId = ""; public string Map = "";
            public List<string> Launched = new List<string>();
        }

        // force: launch every boat of the map again (rustbuild.boats relaunch); else only the boats not launched for this save yet
        private void LaunchBoats(bool force, BasePlayer caller)
        {
            string info;
            List<RbBoat> boats;
            try
            {
                byte[] blob = LoadBlob(out info);
                if (blob == null) { boatStatus = info; return; }
                string err;
                boats = ParseBoats(blob, out err);
                if (err != null) { PrintWarning("Boats: " + err); boatStatus = err; return; }
            }
            catch (Exception ex) { PrintError("Reading the boats failed: " + ex); return; }
            if (boats.Count == 0) { boatStatus = "the map has no boats"; Reply(caller, boatStatus); return; }
            BoatState st = null;
            try { st = Interface.Oxide.DataFileSystem.ReadObject<BoatState>(BoatDataFile); } catch { }
            string wipe = SaveRestore.WipeId ?? "", map = World.MapFileName ?? World.Name ?? "";
            if (st == null || st.WipeId != wipe || st.Map != map) st = new BoatState { WipeId = wipe, Map = map };
            int made = 0, skipped = 0, failed = 0;
            foreach (var b in boats)
            {
                if (!force && st.Launched.Contains(b.Key)) { skipped++; continue; }
                string why;
                var boat = SpawnBoat(b, out why);
                if (boat == null) { failed++; PrintWarning($"Boat '{b.Name}' was not launched: {why}"); continue; }
                if (!st.Launched.Contains(b.Key)) st.Launched.Add(b.Key);
                made++;
                if (config.Verbose) Puts($"Boat '{b.Name}' launched at {boat.transform.position} ({b.Parts.Count} parts, net id {boat.net.ID.Value})");
            }
            Interface.Oxide.DataFileSystem.WriteObject(BoatDataFile, st);
            boatStatus = $"{boats.Count} boat(s) in the map: {made} launched, {skipped} already launched for this save{(failed > 0 ? $", {failed} failed" : "")}";
            Puts(boatStatus);
            Reply(caller, boatStatus);
        }

        // The game's way: blocks and parts like Planner.SpawnConstruction, then BoatBuildingStation.CreateBoat.
        private PlayerBoat SpawnBoat(RbBoat b, out string why)
        {
            why = null;
            ulong owner = config.BoatOwner;
            BasePlayer ownerPlayer = owner != 0 ? BasePlayer.FindAwakeOrSleepingByID(owner) : null;
            uint buildingId = BuildingManager.server.NewBuildingID();
            var blocks = new List<BoatBuildingBlock>();
            var ents = new List<BaseEntity>();
            var all = new List<BaseEntity>();
            int missing = 0;
            try
            {
                foreach (var p in b.Parts)
                {
                    var rot = new Quaternion(p.QX, p.QY, p.QZ, p.QW);
                    rot = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w < 1e-6f ? Quaternion.identity : Quaternion.Normalize(rot);
                    var go = GameManager.server.CreatePrefab(p.Prefab, new Vector3(p.X, p.Y, p.Z), rot, false);
                    var ent = go != null ? go.ToBaseEntity() : null;
                    if (ent == null) { if (go != null) GameManager.Destroy(go); missing++; continue; }
                    go.AwakeFromInstantiate();
                    var block = ent as BuildingBlock;
                    if (block != null)
                    {
                        block.blockDefinition = PrefabAttribute.server.Find<Construction>(block.prefabID);
                        if (block.blockDefinition == null) { GameManager.Destroy(go); missing++; continue; }
                        block.SetGrade(block.blockDefinition.GetGrade((BuildingGrade.Enum)p.Grade, 0uL).gradeBase.type);
                        block.buildingID = buildingId;
                    }
                    var combat = ent as BaseCombatEntity;
                    if (combat != null)
                    {
                        combat.ResetLifeStateOnSpawn = false;
                        combat.InitializeHealth(block != null ? block.currentGrade.maxHealth : combat.startHealth, combat.StartMaxHealth());
                    }
                    if (ownerPlayer != null) ent.OnPlaced(ownerPlayer);
                    ent.OwnerID = owner;
                    ent.Spawn();
                    all.Add(ent);
                    var stab = ent as StabilityEntity;
                    if (stab != null) stab.UpdateSurroundingEntities();
                    var bblock = ent as BoatBuildingBlock;
                    if (bblock != null) blocks.Add(bblock);
                    else
                    {
                        ents.Add(ent);
                        // as the deployer (OnConstructionBuilt): the steering wheel authorises its owner; needs the owner online
                        if (ownerPlayer != null && ownerPlayer.IsConnected)
                        {
                            try { ent.OnDeployed(null, ownerPlayer, null); }
                            catch (Exception ex) { PrintWarning($"Boat '{b.Name}': {Short(p.Prefab)} OnDeployed: {ex.Message}"); }
                        }
                    }
                }
                if (blocks.Count == 0) { why = "none of its blocks exist on this server"; Kill(all); return null; }
                SteeringWheel wheel = null;
                foreach (var e in ents) { wheel = e as SteeringWheel; if (wheel != null) break; }
                Quaternion facing = wheel != null ? wheel.transform.rotation : Quaternion.Euler(0f, b.Yaw, 0f);
                Vector3 center, half; Quaternion obbRot;
                BoatBuildingStation.GetBoatBlocksOBBExtents(blocks, facing * Vector3.forward, out center, out half, out obbRot);
                var boat = GameManager.server.CreateEntity(BoatPrefab, new Vector3(center.x, ConVar.Env.oceanlevel, center.z), facing) as PlayerBoat;
                if (boat == null) { why = "this server has no player boats"; Kill(all); return null; }
                boat.Spawn();
                // where "Deploy & Edit" puts a Boat Building Station (as if the boat was finished at a station behind it)
                boat.lastEditLocalPos = new Vector3(0f, 0.6f, -18.1f);
                boat.lastEditLocalRot = new Vector3(0f, 180f, 0f);
                boat.Init(blocks, ents, half, false);
                boat.OwnerID = owner;
                boat.SendNetworkUpdate();
                if (missing > 0) PrintWarning($"Boat '{b.Name}': {missing} part(s) do not exist on this server version and were left out");
                return boat;
            }
            catch (Exception ex)
            {
                why = ex.Message;
                Kill(all);
                return null;
            }
        }

        //#endfeature
        //#feature ch47
        // ------------------------------------------------------------------ CH47 route
        //#endfeature
        //#feature ch47 crate
        private const string Ch47Prefab = "assets/prefabs/npc/ch47/ch47scientists.entity.prefab";
        //#endfeature
        //#feature ch47
        private const float Ch47Lookahead = 90f, Ch47OrbitR = 75f;
        private static readonly string[] Ch47PhaseNames = { "flying to the route", "patrolling", "dropping crates", "after the drop", "leaving" };
        private RbCh47 ch47; private RouteGeo ch47Geo; private bool ch47Fallback;
        private Ch47Run ch47Run; private float ch47Next = -1f; private Timer ch47Timer; private string ch47Status = "no CH47 route loaded";
        private readonly System.Random ch47Rnd = new System.Random();
        private System.Reflection.FieldInfo ch47CratesField;

        private class Ch47Run
        {
            public CH47HelicopterAIController Heli; public int Phase; public float Start, PhaseStart, S = -1f, DropStart, NextDrop;
            public List<int> Drops = new List<int>(); public int DropIx, Dropped; public Vector3 Orbit, Target, Egress; public CH47PathFinder Pf; public bool HasTarget;
        }

        private bool Ch47StopsEvent => ch47 != null && config.Ch47 && (config.Ch47StopEvent < 0 ? ch47.StopEvent : config.Ch47StopEvent > 0);

        private void Ch47Load()
        {
            ch47 = null; ch47Geo = null;
            if (!config.Ch47) { ch47Status = "switched off in the config"; return; }
            try
            {
                byte[] blob = LoadBlob(out string info);
                if (blob != null)
                {
                    ch47 = ParseCh47(blob, out string err);
                    if (err != null) PrintWarning("CH47 route: " + err);
                }
            }
            catch (Exception ex) { PrintError("Reading the CH47 route failed: " + ex); return; }
            if (ch47 == null) { ch47Status = "the map has no CH47 route"; return; }
            ch47Geo = BuildRoute(ch47.Nodes);
            ch47Fallback = RouteTooShort(ch47, ch47Geo);
            ch47CratesField = AccessTools.Field(typeof(CH47HelicopterAIController), "numCrates");
            float first = config.Ch47First >= 0f ? config.Ch47First : ch47.Respawn;
            ch47Next = Time.realtimeSinceStartup + first * 60f;
            ch47Timer?.Destroy();
            ch47Timer = timer.Every(0.25f, Ch47Tick);
            ch47Status = $"'{ch47.Name}': {ch47.Nodes.Count} nodes, loop {ch47Geo.Length:0} m{(ch47Fallback ? $" (too short: under {Ch47MinLoop:0} m or 3 nodes, patrols random monuments)" : "")}, {ch47.Drops.Count} drop point(s), {ch47.Crates} crate(s); every {ch47.Respawn:0.#} min, patrol {ch47.Patrol:0.#} min, leaves {ch47.Leave:0.#} min after the drop{(Ch47StopsEvent ? "; replaces the game's CH47 event" : "")}";
            Puts("CH47 route " + ch47Status + $"; first flight in {first:0.#} min");
        }

        private void Ch47Unload()
        {
            ch47Timer?.Destroy(); ch47Timer = null;
            // a CH47 in flight goes back to the game's AI (it drops what it has left and flies away by itself)
            var h = ch47Run?.Heli;
            if (h != null && !h.IsDestroyed) { h.GetComponent<CH47AIBrain>()?.SetEnabled(true); h.SetDropDoorOpen(false); }
            ch47Run = null;
        }

        // the game's CH47 event (a TriggeredEventPrefab spawning the CH47): cancelled while the map's route replaces it
        private object OnEventTrigger(TriggeredEventPrefab info)
        {
            if (!Ch47StopsEvent || info == null) return null;
            string path = info.targetPrefab?.resourcePath ?? "";
            if (path.IndexOf("ch47", StringComparison.OrdinalIgnoreCase) < 0) return null;
            Puts("CH47 route: the game's CH47 event was cancelled (the map's CH47 route replaces it)");
            return false;
        }

        private bool Ch47Start(out string why)
        {
            why = null;
            if (ch47 == null) { why = ch47Status; return false; }
            if (ch47Run != null && ch47Run.Heli != null && !ch47Run.Heli.IsDestroyed) { why = "a CH47 is already flying"; return false; }
            var ent = GameManager.server.CreateEntity(Ch47Prefab);
            var heli = ent as CH47HelicopterAIController;
            if (heli == null) { if (ent != null) ent.Kill(); why = "this server has no CH47"; return false; }
            heli.TriggeredEventSpawn();   // a random offshore point 30 m above the sea, like the game's event
            heli.Spawn();
            heli.GetComponent<CH47AIBrain>()?.SetEnabled(false);
            if (ch47CratesField != null) { try { ch47CratesField.SetValue(heli, ch47.Crates); } catch { ch47CratesField = null; } }
            float now = Time.realtimeSinceStartup;
            ch47Run = new Ch47Run { Heli = heli, Start = now, PhaseStart = now, Phase = ch47Fallback ? 1 : 0, Drops = PickDrops(ch47.Drops.Count, ch47.Crates, ch47Rnd) };
            ch47Next = now + ch47.Respawn * 60f;
            Puts($"CH47 route: CH47 spawned at {heli.transform.position} ({MapHelper.PositionToString(heli.transform.position)}), {(ch47Fallback ? "patrolling random monuments" : "flying to the route")}; drops at {(ch47Run.Drops.Count == 0 ? "its position" : "drop point(s) " + string.Join(", ", ch47Run.Drops))}");
            return true;
        }

        //#endfeature
        //#feature ch47 crate
        private static float Dist2D(Vector3 a, Vector3 b) { float dx = a.x - b.x, dz = a.z - b.z; return (float)Math.Sqrt(dx * dx + dz * dz); }
        private static Vector3 V(float[] p) => new Vector3(p[0], p[1], p[2]);
        //#endfeature
        //#feature ch47

        private void Ch47Phase(int phase, float now) { ch47Run.Phase = phase; ch47Run.PhaseStart = now; if (config.Verbose) Puts("CH47 route: " + Ch47PhaseNames[Math.Min(phase, 4)]); }

        private void Ch47Tick()
        {
            float now = Time.realtimeSinceStartup;
            var run = ch47Run;
            if (run == null)
            {
                if (ch47 != null && ch47Next >= 0f && now >= ch47Next && !Ch47Start(out string why)) { PrintWarning("CH47 route: " + why); ch47Next = now + 60f; }
                return;
            }
            var heli = run.Heli;
            if (heli == null || heli.IsDestroyed)
            {
                Puts($"CH47 route: the CH47 is gone ({(run.Phase < 4 ? "destroyed" : "left the map")}) after {(now - run.Start) / 60f:0.#} min, {run.Dropped} crate(s) dropped; next in {Math.Max(0f, ch47Next - now) / 60f:0.#} min");
                ch47Run = null; if (ch47Next < now + 5f) ch47Next = now + 5f;
                return;
            }
            if (run.Phase > 4) return;
            var pos = heli.transform.position;
            Vector3 target = pos;
            switch (run.Phase)
            {
                case 0:   // to the route: the nearest point of the loop
                {
                    float s = ch47Geo.Project(pos.x, pos.z, -1f, 0f, 0f);
                    target = V(ch47Geo.At(s));
                    if (Dist2D(pos, target) < 120f) { run.S = s; Ch47Phase(1, now); }
                    break;
                }
                case 1:   // patrol the loop (or random monuments)
                    if (now - run.PhaseStart >= ch47.Patrol * 60f) { Ch47Phase(2, now); run.DropStart = now; break; }
                    target = Ch47Follow(run, pos);
                    break;
                case 2:   // fly to each drop point, hover, drop
                {
                    bool none = run.Drops.Count == 0;
                    if (none ? run.Dropped >= ch47.Crates : run.DropIx >= run.Drops.Count)
                    {
                        heli.SetDropDoorOpen(false);
                        run.Orbit = none ? new Vector3(pos.x, WaterLevel.GetWaterOrTerrainSurface(pos, false, false), pos.z) : V(ch47.Drops[run.Drops[run.Drops.Count - 1]]);
                        Ch47Phase(3, now);
                        break;
                    }
                    if (none) { if (!heli.IsDropDoorOpen()) heli.SetDropDoorOpen(true); if (now >= run.NextDrop) { Ch47DropOne(heli); run.NextDrop = now + 1.5f; } break; }
                    var dp = V(ch47.Drops[run.Drops[run.DropIx]]);
                    target = dp;   // the controller holds 30 m above the ground there, like over the game's drop zones
                    float d = Dist2D(pos, dp), speed = heli.rigidBody != null ? heli.rigidBody.linearVelocity.magnitude : 0f;
                    if (d < 150f && !heli.IsDropDoorOpen()) heli.SetDropDoorOpen(true);
                    bool there = d < 5f && speed < 5f, late = now - run.DropStart > 90f && d < 25f, stuck = now - run.DropStart > 240f;
                    if (there || late || stuck)
                    {
                        if (stuck && !there && !late) PrintWarning($"CH47 route: could not reach drop point {run.Drops[run.DropIx]} in 4 min, dropping {d:0} m away");
                        Ch47DropOne(heli);
                        run.DropIx++; run.DropStart = now;
                    }
                    break;
                }
                case 3:   // after the drop: circle the drop point (like the game's CH47 orbit) or keep flying the route
                    if (now - run.PhaseStart >= ch47.Leave * 60f)
                    {
                        var outDir = new Vector3(pos.x, 0f, pos.z); if (outDir.sqrMagnitude < 1f) outDir = heli.transform.forward; outDir.y = 0f; outDir.Normalize();
                        run.Egress = pos + outDir * 8000f; run.Egress.y = 100f;
                        Ch47Phase(4, now); target = run.Egress;
                        Puts("CH47 route: the CH47 is leaving");
                        break;
                    }
                    if (ch47.AfterRoute && !ch47Fallback) { if (run.S < 0f) run.S = ch47Geo.Project(pos.x, pos.z, -1f, 0f, 0f); target = Ch47Follow(run, pos); }
                    else
                    {
                        var c = run.Orbit; var toC = new Vector3(c.x - pos.x, 0f, c.z - pos.z);
                        if (toC.sqrMagnitude < 1f) toC = heli.transform.forward; toC.y = 0f; toC.Normalize();
                        var side = Vector3.Cross(Vector3.up, toC);
                        target = c + (-toC + side * 0.6f).normalized * Ch47OrbitR;
                        target.y = c.y + Math.Max(30f, ch47.Height);
                    }
                    break;
                default:   // leave: off the map, then gone (the game's egress kills it after 300 s at the latest)
                {
                    target = run.Egress;
                    float half = World.Size * 0.5f + 300f;
                    if (Math.Abs(pos.x) > half || Math.Abs(pos.z) > half || now - run.PhaseStart > 300f) { heli.DelayedKill(); run.Phase = 5; return; }
                    break;
                }
            }
            heli.SetMoveTarget(target); run.Target = target; run.HasTarget = true;
        }

        // patrol step: the route ahead of the CH47, or (route too short) the game's random monument pick
        private Vector3 Ch47Follow(Ch47Run run, Vector3 pos)
        {
            if (ch47Fallback)
            {
                if (run.Pf == null) run.Pf = new CH47PathFinder();
                if (!run.HasTarget || Dist2D(pos, run.Target) < 75f) run.Target = run.Pf.GetRandomPatrolPoint();
                return run.Target;
            }
            run.S = ch47Geo.Project(pos.x, pos.z, run.S < 0f ? -1f : run.S, 60f, 250f);
            return V(ch47Geo.At(run.S + Ch47Lookahead));
        }

        // the game's drop (locked crate 5 m under the CH47, parachute); without access to its crate count, the same by hand
        private void Ch47DropOne(CH47HelicopterAIController heli)
        {
            if (ch47CratesField != null && heli.CanDropCrate()) heli.DropCrate();
            else
            {
                var crate = GameManager.server.CreateEntity(heli.lockedCratePrefab.resourcePath, heli.transform.position + Vector3.down * 5f, Quaternion.Euler(0f, URandom.Range(0f, 360f), 0f));
                if (crate != null) { crate.SendMessage("SetWasDropped"); crate.Spawn(); }
            }
            ch47Run.Dropped++;
            Puts($"CH47 route: crate {ch47Run.Dropped} of {ch47.Crates} dropped at {heli.transform.position} ({MapHelper.PositionToString(heli.transform.position)})");
        }

        private string Ch47StatusText()
        {
            if (ch47 == null) return "CH47 route: " + ch47Status;
            float now = Time.realtimeSinceStartup;
            var r = ch47Run;
            string s = "CH47 route " + ch47Status + ". ";
            if (r == null || r.Heli == null || r.Heli.IsDestroyed) return s + (ch47Next >= 0f ? $"Next CH47 in {Math.Max(0f, ch47Next - now) / 60f:0.0} min." : "No flight scheduled.");
            var p = r.Heli.transform.position;
            string left = r.Phase == 1 ? $", {Math.Max(0f, ch47.Patrol * 60f - (now - r.PhaseStart)) / 60f:0.0} min of patrol left" : r.Phase == 2 ? $", drop {Math.Min(r.DropIx + 1, Math.Max(1, r.Drops.Count))} of {Math.Max(1, r.Drops.Count)}" : r.Phase == 3 ? $", leaves in {Math.Max(0f, ch47.Leave * 60f - (now - r.PhaseStart)) / 60f:0.0} min" : "";
            return s + $"CH47 {Ch47PhaseNames[Math.Min(r.Phase, 4)]}{left}; at {MapHelper.PositionToString(p)} ({p.x:0}, {p.y:0}, {p.z:0}), {p.y - WaterLevel.GetWaterOrTerrainSurface(p, false, false):0} m above the ground; {r.Dropped} crate(s) dropped; flying {(now - r.Start) / 60f:0.0} min. Next CH47 in {Math.Max(0f, ch47Next - now) / 60f:0.0} min.";
        }

        // now: start a flight now · drop: end the patrol now · leave: leave now · reload: read the route from the map again
        private string Ch47Command(string a)
        {
            float now = Time.realtimeSinceStartup;
            switch (a)
            {
                case "now": case "start":
                    return Ch47Start(out string why) ? "CH47 route: a CH47 is on its way. " + Ch47StatusText() : "CH47 route: " + why;
                case "drop":
                    if (ch47Run == null || ch47Run.Phase > 1) return "CH47 route: no CH47 on patrol";
                    Ch47Phase(2, now); ch47Run.DropStart = now; return "CH47 route: the CH47 flies to the drop point(s) now";
                case "leave":
                    if (ch47Run == null || ch47Run.Phase >= 4) return "CH47 route: no CH47 to send away";
                    if (ch47Run.Phase < 3) { ch47Run.Heli.SetDropDoorOpen(false); ch47Run.Orbit = ch47Run.Heli.transform.position; Ch47Phase(3, now); }
                    ch47Run.PhaseStart = now - ch47.Leave * 60f - 1f; return "CH47 route: the CH47 leaves now";
                case "reload": Ch47Unload(); Ch47Load(); return Ch47StatusText();
            }
            return Ch47StatusText();
        }

        // rustbuild.ch47 [now|drop|leave|reload]: status, or start / control a flight
        [ConsoleCommand("rustbuild.ch47")]
        private void CmdCh47(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            arg.ReplyWith(Ch47Command(a));
        }
        //#endfeature

        //#feature crate
        #region crateevent22 (crate events: server)
        // ------------------------------------------------------------------ Crate events (crateevent22)
        private const string CevDefaultCrate = "assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate.prefab";
        private static readonly string[] CevPhaseNames = { "flying the path", "landing", "landed (scientists getting out)", "leaving" };

        private class CevRun
        {
            public int Num; public RbCrateEvent Ev; public float[] Cum; public string Prefab;
            public Vector3 Pos, Land; public Quaternion Rot;
            public HackableLockedCrate Crate; public float RespawnAt = -1f, GoneAt = -1f;
            public CH47HelicopterAIController Heli; public GameObject Lz; public int Phase; public float Start, PhaseStart, S = -1f;
            public readonly List<ScientistNPC> Npcs = new List<ScientistNPC>(); public float NpcsUntil = -1f, NpcsBorn;
            public int Events, Landings;
        }

        private readonly List<CevRun> cevs = new List<CevRun>();
        private Timer cevTimer; private string cevStatus = "no crate events loaded"; private float cevNpcTick;
        private System.Reflection.FieldInfo cevHackField;

        private void CevLoad()
        {
            CevUnload();
            if (!config.CrateEvents) { cevStatus = "switched off in the config"; return; }
            List<RbCrateEvent> list = null;
            try
            {
                byte[] blob = LoadBlob(out string info);
                if (blob != null) { list = ParseCrateEvents(blob, out string err); if (err != null) PrintWarning("Crate events: " + err); }
            }
            catch (Exception ex) { PrintError("Reading the crate events failed: " + ex); return; }
            if (list == null || list.Count == 0) { cevStatus = "the map has no crate events"; return; }
            if (config.CevLeaveToExt)
            {
                int[] ev = CevExtVersion();
                List<string> names = null;
                try { int n; bool f; var maps = RbMaps(out n, out f); if (maps != null) foreach (var m in maps) if (m != null && m.name == CevExtBlock && m.data != null) { names = CevBlockNames(m.data); break; } }
                catch { }
                if (CevExtTakesOver(ev, names))
                {
                    // the extension mutes the game's own callers from its 2.0.10; an older one gets it done here
                    if (!CevExtMutes(ev)) { foreach (var e in list) if (e.Enabled) CevMute(new Vector3(e.X, e.Y, e.Z)); }
                    cevStatus = $"{list.Count} crate event(s) left to the server extension {ev[0]}.{ev[1]}.{ev[2]}: they are CH47 landing zones in the map data (config \"Crate events: leave them to the server extension\" = false makes the plugin run them, then switch the extension's off or two CH47s come)";
                    Puts("Crate events: " + cevStatus);
                    return;
                }
            }
            cevHackField = AccessTools.Field(typeof(HackableLockedCrate), "hackSeconds");
            var crates = new List<HackableLockedCrate>();
            foreach (var bn in BaseNetworkable.serverEntities) { var c = bn as HackableLockedCrate; if (c != null && !c.IsDestroyed) crates.Add(c); }
            int found = 0, spawned = 0, off = 0;
            var used = new HashSet<HackableLockedCrate>();
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                var r = new CevRun { Num = i + 1, Ev = e, Cum = CevCum(e.Nodes), Pos = new Vector3(e.X, e.Y, e.Z), Rot = Quaternion.Euler(e.RX, e.RY, e.RZ), Land = new Vector3(e.Land[0], e.Land[1], e.Land[2]) };
                r.Prefab = e.PrefabId != 0 ? StringPool.Get(e.PrefabId) : null;
                if (string.IsNullOrEmpty(r.Prefab) || r.Prefab.IndexOf("hackablecrate", StringComparison.OrdinalIgnoreCase) < 0) r.Prefab = CevDefaultCrate;
                cevs.Add(r);
                if (!e.Enabled) { off++; continue; }
                CevMute(r.Pos);
                var pos = new List<float[]>(crates.Count);
                foreach (var c in crates) { var p = c.transform.position; pos.Add(used.Contains(c) ? null : new[] { p.x, p.y, p.z }); }
                int k = Nearest(pos, e.X, e.Y, e.Z, config.CevMatch);
                if (k >= 0) { r.Crate = crates[k]; used.Add(r.Crate); r.Rot = r.Crate.transform.rotation; found++; }
                else if (config.CevSpawnMissing) { if (CevSpawnCrate(r)) spawned++; }
                else r.RespawnAt = Time.realtimeSinceStartup + e.Respawn * 60f;
            }
            cevTimer = timer.Every(0.5f, CevTick);
            cevStatus = $"{cevs.Count} crate event(s): {found} crate(s) found, {spawned} spawned{(off > 0 ? $", {off} switched off in the map" : "")}{(cevMuted.Count > 0 ? $", {cevMuted.Count} of the game's own CH47 caller(s) muted" : "")}";
            Puts("Crate events: " + cevStatus);
        }

        private const string CevExtWord = "Rust" + "Edit", CevExtBlock = "rust" + "edit";   // the extension's name and its map data block, built from parts
        // Version of the loaded server extension for Oxide / Carbon (null: not loaded, or not readable). Read by reflection:
        // first the mod loader's extension list, then the extension's own version property.
        private static int[] CevExtVersion()
        {
            try
            {
                object ox = Interface.Oxide;
                var all = ox.GetType().GetMethod("GetAllExtensions", Type.EmptyTypes)?.Invoke(ox, null) as System.Collections.IEnumerable;
                if (all != null)
                    foreach (var x in all)
                    {
                        if (x == null) continue;
                        var t = x.GetType();
                        if (t.GetProperty("Name")?.GetValue(x, null) as string != CevExtWord) continue;
                        var r = CevVersionOf(t.GetProperty("Version")?.GetValue(x, null));
                        if (r != null) return r;
                    }
            }
            catch { }
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(a.GetName().Name, "Oxide.Ext." + CevExtWord, StringComparison.OrdinalIgnoreCase)) continue;
                    var t = a.GetType("Oxide.Ext." + CevExtWord + "." + CevExtWord + "Extension");
                    var p = t?.GetProperty("GetVersion", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    var r = CevVersionOf(p?.GetValue(null, null));
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        // The game's own CH47 callers (CH47ReinforcementListener: the oil rigs' "HackingStarted" listeners, in monument parts a
        // map may reuse) hear a crate hacked within 20 m and call a CH47 of their own. One that hears an event crate is muted
        // (its listen word emptied; put back on unload), as the server extension does from its 2.0.10 (20.5 m).
        private readonly List<KeyValuePair<CH47ReinforcementListener, string>> cevMuted = new List<KeyValuePair<CH47ReinforcementListener, string>>();
        public static bool CevExtMutes(int[] v) => v != null && v.Length >= 3 && (v[0] > 2 || v[0] == 2 && (v[1] > 0 || v[2] >= 10));
        private void CevMute(Vector3 crate)
        {
            if (!config.CevMuteRust) return;
            try
            {
                foreach (var bn in BaseNetworkable.serverEntities)
                {
                    var l = bn as CH47ReinforcementListener;
                    if (l == null || l.IsDestroyed || string.IsNullOrEmpty(l.listenString) || (l.transform.position - crate).sqrMagnitude > 20.5f * 20.5f) continue;
                    cevMuted.Add(new KeyValuePair<CH47ReinforcementListener, string>(l, l.listenString));
                    l.listenString = string.Empty;
                    Puts($"Crate events: the game's own CH47 caller at {l.transform.position} hears the event crate at {crate}: it is muted, the event calls the CH47");
                }
            }
            catch (Exception ex) { PrintWarning("Crate events: muting the game's CH47 callers failed: " + ex.Message); }
        }

        private void CevUnload()
        {
            foreach (var kv in cevMuted) if (kv.Key != null && !kv.Key.IsDestroyed && string.IsNullOrEmpty(kv.Key.listenString)) kv.Key.listenString = kv.Value;
            cevMuted.Clear();
            cevTimer?.Destroy(); cevTimer = null;
            foreach (var r in cevs) CevEnd(r, true);
            cevs.Clear();
        }

        // the CH47, its landing zone and (all = true) the scientists go
        private void CevEnd(CevRun r, bool all)
        {
            if (r.Heli != null && !r.Heli.IsDestroyed) r.Heli.Kill();
            r.Heli = null;
            if (r.Lz != null) UObject.Destroy(r.Lz);
            r.Lz = null;
            if (!all) return;
            foreach (var n in r.Npcs) if (n != null && !n.IsDestroyed) n.Kill();
            r.Npcs.Clear(); r.NpcsUntil = -1f;
        }

        private bool CevSpawnCrate(CevRun r)
        {
            var ent = GameManager.server.CreateEntity(r.Prefab, r.Pos, r.Rot);
            var crate = ent as HackableLockedCrate;
            if (crate == null) { if (ent != null) ent.Kill(); PrintWarning($"Crate events: #{r.Num}: {r.Prefab} is not a hackable crate on this server"); return false; }
            crate.Spawn();
            r.Crate = crate; r.RespawnAt = -1f; r.GoneAt = -1f;
            return true;
        }

        // spawn30: another feature (the map's loot box respawns) can replace the crate with a new one at the same spot: the event
        // takes that crate instead of reporting it gone (the report came seconds after start with nobody there) or spawning a second
        private bool CevAdopt(CevRun r)
        {
            var list = new List<HackableLockedCrate>();
            Vis.Entities(r.Pos, Math.Max(1f, config.CevMatch), list, -1, QueryTriggerInteraction.Collide);
            foreach (var c in list)
            {
                if (c == null || c.IsDestroyed || c.HasBeenLooted()) continue;
                bool taken = false; foreach (var o in cevs) if (o != r && o.Crate == c) { taken = true; break; }
                if (taken) continue;
                r.Crate = c; r.RespawnAt = -1f; r.GoneAt = -1f;
                return true;
            }
            return false;
        }

        // a player started hacking a crate (Oxide hook)
        private void OnCrateHack(HackableLockedCrate crate)
        {
            if (crate == null) return;
            CevRun hit = null;
            foreach (var r in cevs) if (r.Crate == crate && r.Ev.Enabled) { hit = r; break; }
            // ext32: the crate at the event's spot may have been replaced after the events loaded (loot box respawns, the server
            // extension's map entities, a restart of the crate): the event takes the crate being hacked at its spot
            if (hit == null)
            {
                float best = Math.Max(2f, config.CevMatch);
                foreach (var r in cevs)
                {
                    if (!r.Ev.Enabled) continue;
                    bool taken = false; foreach (var o in cevs) if (o != r && o.Crate == crate) { taken = true; break; }
                    float d = Vector3.Distance(r.Pos, crate.transform.position);
                    if (!taken && d <= best) { best = d; hit = r; }
                }
                if (hit != null) { hit.Crate = crate; hit.RespawnAt = -1f; hit.GoneAt = -1f; if (config.Verbose) Puts($"Crate events: #{hit.Num}: took the crate being hacked at its spot"); }
            }
            if (hit != null && !CevStart(hit, out string why)) PrintWarning($"Crate events: #{hit.Num}: {why}");
        }

        private static Vector3 CevV(float[] p) => new Vector3(p[0], p[1], p[2]);

        // the ground the CH47 lands on: the highest solid surface under the landing point (terrain, rock, a helipad prefab)
        private static Vector3 CevSurface(Vector3 p)
        {
            RaycastHit hit;
            if (Physics.Raycast(p + Vector3.up * 25f, Vector3.down, out hit, 60f, Rust.Layers.Mask.Terrain | Rust.Layers.Mask.World | Rust.Layers.Mask.Construction, QueryTriggerInteraction.Ignore)) return hit.point;
            return new Vector3(p.x, TerrainMeta.HeightMap != null ? TerrainMeta.HeightMap.GetHeight(p) : p.y, p.z);
        }

        private bool CevStart(CevRun r, out string why)
        {
            why = null;
            if (r.Heli != null && !r.Heli.IsDestroyed) { why = "its CH47 is already flying"; return false; }
            var e = r.Ev;
            var land = CevSurface(r.Land);
            var cratePos = r.Crate != null && !r.Crate.IsDestroyed ? r.Crate.transform.position : r.Pos;
            var away = new Vector3(land.x - cratePos.x, 0f, land.z - cratePos.z); if (away.sqrMagnitude < 0.01f) away = Vector3.forward;
            var start = CevV(e.Nodes[0]);
            float ground = WaterLevel.GetWaterOrTerrainSurface(start, false, false);
            start.y = Math.Max(start.y, ground + 30f);
            var next = e.Nodes.Count > 1 ? CevV(e.Nodes[1]) : land;
            var dir = new Vector3(next.x - start.x, 0f, next.z - start.z); if (dir.sqrMagnitude < 0.01f) dir = Vector3.forward;
            var ent = GameManager.server.CreateEntity(Ch47Prefab, start, Quaternion.LookRotation(dir.normalized));
            var heli = ent as CH47HelicopterAIController;
            if (heli == null) { if (ent != null) ent.Kill(); why = "this server has no CH47"; return false; }
            // the landing zone first: SpawnScientists reads its dropoffScale (nose away from the crate, ramp towards it)
            if (r.Lz != null) UObject.Destroy(r.Lz);
            r.Lz = new GameObject("RustBuild crate event landing zone " + r.Num);
            r.Lz.transform.SetPositionAndRotation(land, Quaternion.LookRotation(away.normalized));
            var lz = r.Lz.AddComponent<CH47LandingZone>();
            int seats = heli.mountPoints != null ? heli.mountPoints.Count : 12;
            lz.dropoffScale = CevDropoffScale(e.Npcs, seats);
            heli.SetLandingTarget(land);
            heli.Spawn();
            heli.GetComponent<CH47AIBrain>()?.SetEnabled(false);
            heli.SetMoveTarget(next);
            float now = Time.realtimeSinceStartup;
            r.Heli = heli; r.Phase = 0; r.Start = now; r.PhaseStart = now; r.S = -1f; r.Events++;
            Puts($"Crate events: #{r.Num}: hacking started, CH47 with {CevPassengers(seats, lz.dropoffScale)} heavy scientist(s) spawned at {start} ({MapHelper.PositionToString(start)}), lands at {MapHelper.PositionToString(land)}");
            return true;
        }

        private void CevPhase(CevRun r, int phase, float now) { r.Phase = phase; r.PhaseStart = now; if (config.Verbose) Puts($"Crate events: #{r.Num}: CH47 {CevPhaseNames[Math.Min(phase, 3)]}"); }

        private void CevTick()
        {
            float now = Time.realtimeSinceStartup;
            bool npcTick = now >= cevNpcTick; if (npcTick) cevNpcTick = now + 2f;
            foreach (var r in cevs)
            {
                try { CevTickOne(r, now, npcTick); }
                catch (Exception ex) { PrintError($"Crate events: #{r.Num}: {ex.Message}"); }
            }
        }

        private void CevTickOne(CevRun r, float now, bool npcTick)
        {
            var e = r.Ev;
            // the crate: gone (looted / destroyed / decayed) -> respawn timer; hack time
            if (e.Enabled)
            {
                if ((r.Crate == null || r.Crate.IsDestroyed) && r.RespawnAt < 0f && CevAdopt(r)) { }   // spawn30: replaced at its spot (map loot respawns)
                else if ((r.Crate == null || r.Crate.IsDestroyed) && r.RespawnAt < 0f)
                {
                    r.Crate = null; r.GoneAt = now; r.RespawnAt = now + e.Respawn * 60f;
                    if (r.Npcs.Count > 0) r.NpcsUntil = now + Math.Max(0f, config.CevNpcAfter) * 60f;
                    Puts($"Crate events: #{r.Num}: the crate is gone (looted or destroyed); a new one in {e.Respawn:0.#} min");
                }
                else if (r.Crate == null && r.RespawnAt >= 0f && CevAdopt(r)) { if (config.Verbose) Puts($"Crate events: #{r.Num}: a locked crate is back at its spot"); }
                else if (r.Crate == null && r.RespawnAt >= 0f && now >= r.RespawnAt)
                {
                    if (CevSpawnCrate(r)) Puts($"Crate events: #{r.Num}: a new locked crate at {MapHelper.PositionToString(r.Pos)}");
                    else r.RespawnAt = now + 60f;
                }
                if (r.Crate != null && e.Hack > 0f && cevHackField != null && r.Crate.IsBeingHacked())
                {
                    float extra = CevHackExtra(e.Hack, HackableLockedCrate.requiredHackSeconds) * 0.5f;
                    try { float hs = (float)cevHackField.GetValue(r.Crate); cevHackField.SetValue(r.Crate, Math.Max(0f, hs + extra)); }
                    catch { cevHackField = null; }
                }
            }
            // the CH47
            var heli = r.Heli;
            if (heli != null && heli.IsDestroyed) { heli = r.Heli = null; if (r.Lz != null) { UObject.Destroy(r.Lz); r.Lz = null; } }
            if (heli != null)
            {
                var pos = heli.transform.position;
                float dl = Dist2D(pos, r.Land);
                switch (r.Phase)
                {
                    case 0:   // along the path, steered like the CH47 route
                    {
                        r.S = CevProject(e.Nodes, r.Cum, pos.x, pos.z, r.S < 0f ? -1f : r.S, 60f, 250f);
                        if (CevAtEnd(e, r.Cum, r.S, pos.x, pos.z) || now - r.PhaseStart > 600f)
                        {
                            heli.GetComponent<CH47AIBrain>()?.SetEnabled(true);   // LandState (ShouldLand) takes over
                            CevPhase(r, 1, now);
                            break;
                        }
                        var t = CevAt(e.Nodes, r.Cum, r.S + CevLookahead);
                        heli.SetMoveTarget(new Vector3(t[0], t[1], t[2]));
                        break;
                    }
                    case 1:   // the game's landing; it may come down on land (the default min hover height is 30 m)
                    {
                        if (dl < 120f) heli.SetMinHoverHeight(0f);
                        float speed = heli.rigidBody != null ? heli.rigidBody.linearVelocity.magnitude : 0f;
                        if (dl < 6f && Math.Abs(pos.y - (r.Lz != null ? r.Lz.transform.position.y : r.Land.y)) < 3.5f && speed < 1.5f) { r.Landings++; CevPhase(r, 2, now); break; }
                        if (now - r.PhaseStart > Math.Max(1f, config.CevLandTimeout) * 60f)
                        {
                            PrintWarning($"Crate events: #{r.Num}: the CH47 could not land in {config.CevLandTimeout:0.#} min ({dl:0} m from the landing point, {pos.y - WaterLevel.GetWaterOrTerrainSurface(pos, false, false):0} m up); {(dl < 40f ? "the scientists get out here" : "it leaves")} — check the landing spot in RustBuild (Check Clearance)");
                            if (dl < 40f) while (heli.TryDismountOne()) { }
                            heli.GetComponent<CH47AIBrain>()?.ForceSetAge(float.PositiveInfinity);
                            heli.SetMinHoverHeight(30f);
                            CevPhase(r, 3, now);
                        }
                        break;
                    }
                    case 2:   // landed: the game dismounts one scientist every 0.5 s, then (8 s) its EgressState flies off
                        if (now - r.PhaseStart > 15f) { heli.SetMinHoverHeight(30f); CevPhase(r, 3, now); }
                        break;
                    default:  // leaving: the egress kills it after 300 s at the latest
                        if (now - r.PhaseStart > 420f) { heli.DelayedKill(); r.Heli = null; if (r.Lz != null) { UObject.Destroy(r.Lz); r.Lz = null; } }
                        break;
                }
            }
            if (npcTick) CevGuard(r, now);
        }

        // the CH47's scientists step out (Oxide hook): put them on the navmesh, home = the crate
        private void OnEntityDismounted(BaseMountable mount, BasePlayer player)
        {
            var npc = player as ScientistNPC;
            if (npc == null || mount == null || cevs.Count == 0) return;
            var heli = mount.VehicleParent() as CH47HelicopterAIController;
            if (heli == null) return;
            foreach (var r in cevs)
            {
                if (r.Heli != heli) continue;
                if (r.Npcs.Count == 0) r.NpcsBorn = Time.realtimeSinceStartup;
                r.Npcs.Add(npc); r.NpcsUntil = -1f;
                var run = r;
                timer.Once(1f, () => CevNpcSetup(run, npc));
                return;
            }
        }

        private Vector3 CevCratePos(CevRun r) => r.Crate != null && !r.Crate.IsDestroyed ? r.Crate.transform.position : r.Pos;

        private void CevNpcSetup(CevRun r, ScientistNPC npc)
        {
            if (npc == null || npc.IsDestroyed || npc.IsDead()) return;
            if (config.CevNpcHealth > 0f) npc.InitializeHealth(config.CevNpcHealth, config.CevNpcHealth);
            var brain = npc.Brain; var nav = brain != null ? brain.Navigator : null;
            if (nav == null) return;
            Vector3 p;
            if (nav.GetNearestNavmeshPosition(npc.transform.position + Vector3.up * 0.5f, out p, 30f)) { npc.transform.position = p; npc.SendNetworkUpdateImmediate(); }
            nav.PlaceOnNavMesh(0.5f);
            var home = CevCratePos(r);
            brain.Events.Memory.Position.Set(home, 4);   // the brain's home / point of interest
            nav.MaxRoamDistanceFromHome = Math.Max(15f, config.CevGuard * 0.6f);
            nav.BestRoamPointMaxDistance = 15f;
            brain.SetEnabled(true);
            nav.SetDestination(CevNear(home), BaseNavigator.NavigationSpeed.Fast, 0.25f, 0f);
        }

        private static Vector3 CevNear(Vector3 c)
        {
            var o = URandom.insideUnitCircle.normalized * URandom.Range(4f, 10f);
            return c + new Vector3(o.x, 0f, o.y);
        }

        // every 2 s: players near the crate are attacked, otherwise the scientists stay with the crate
        private void CevGuard(CevRun r, float now)
        {
            if (r.Npcs.Count == 0) return;
            r.Npcs.RemoveAll(n => n == null || n.IsDestroyed || n.IsDead());
            bool expire = (r.NpcsUntil >= 0f && now >= r.NpcsUntil) || (config.CevNpcLife > 0f && now - r.NpcsBorn > config.CevNpcLife * 60f);
            if (expire)
            {
                foreach (var n in r.Npcs) n.Kill();
                if (r.Npcs.Count > 0) Puts($"Crate events: #{r.Num}: {r.Npcs.Count} heavy scientist(s) despawned");
                r.Npcs.Clear(); r.NpcsUntil = -1f;
                return;
            }
            var c = CevCratePos(r); float guard = Math.Max(10f, config.CevGuard);
            BasePlayer intruder = null; float best = guard * guard;
            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p == null || p.IsDead() || p.IsSleeping() || p.IsNpc || p.limitNetworking) continue;
                float d = (p.transform.position - c).sqrMagnitude;
                if (d < best) { best = d; intruder = p; }
            }
            foreach (var n in r.Npcs)
            {
                var brain = n.Brain; var nav = brain != null ? brain.Navigator : null;
                if (nav == null) continue;
                var target = n.GetBestTarget() as BasePlayer;
                if (target != null && !target.IsNpc && (target.transform.position - c).sqrMagnitude < (guard + 25f) * (guard + 25f)) { nav.SetDestination(target.transform.position, BaseNavigator.NavigationSpeed.Fast, 0.5f, 0f); continue; }
                if (intruder != null)
                {
                    brain.Senses.Memory.SetKnown(intruder, n, brain.Senses);
                    nav.SetDestination(intruder.transform.position, BaseNavigator.NavigationSpeed.Fast, 0.5f, 0f);
                    continue;
                }
                float dc = Dist2D(n.transform.position, c);
                if (dc > 14f) nav.SetDestination(CevNear(c), dc > 40f ? BaseNavigator.NavigationSpeed.Fast : BaseNavigator.NavigationSpeed.Normal, 0.5f, 0f);
                else if (URandom.value < 0.15f) nav.SetDestination(CevNear(c), BaseNavigator.NavigationSpeed.Slow, 0.5f, 0f);
            }
        }

        private string CevStatusText()
        {
            if (cevs.Count == 0) return "Crate events: " + cevStatus;
            float now = Time.realtimeSinceStartup;
            var sb = new StringBuilder("Crate events: " + cevStatus);
            foreach (var r in cevs)
            {
                var e = r.Ev;
                string crate = !e.Enabled ? "switched off" : r.Crate != null && !r.Crate.IsDestroyed
                    ? (r.Crate.IsFullyHacked() ? "hacked" : r.Crate.IsBeingHacked() ? "being hacked" : "locked")
                    : r.RespawnAt >= 0f ? $"gone, new crate in {Math.Max(0f, r.RespawnAt - now) / 60f:0.0} min" : "missing";
                string heli = r.Heli != null && !r.Heli.IsDestroyed ? $", CH47 {CevPhaseNames[Math.Min(r.Phase, 3)]} {Dist2D(r.Heli.transform.position, r.Land):0} m from the landing point" : "";
                sb.Append($"\n #{r.Num} {MapHelper.PositionToString(r.Pos)} ({r.Pos.x:0}, {r.Pos.y:0}, {r.Pos.z:0}): crate {crate}{heli}; {r.Npcs.Count} scientist(s) alive; {e.Npcs} per CH47, respawn {e.Respawn:0.#} min{(e.Hack > 0f ? $", hack {e.Hack:0.#} min" : "")}, path {e.Nodes.Count} nodes {r.Cum[r.Cum.Length - 1]:0} m; {r.Events} event(s), {r.Landings} landing(s)");
            }
            return sb.ToString();
        }

        // list · now <n>: send the CH47 now · reset [n]: end the CH47 / scientists and put a fresh locked crate there · reload
        private string CevCommand(string a, string b)
        {
            int n; int.TryParse(b ?? "", out n);
            var pick = new List<CevRun>();
            foreach (var r in cevs) if (n <= 0 || r.Num == n) pick.Add(r);
            switch (a)
            {
                case "now": case "start":
                {
                    if (n <= 0 || pick.Count == 0) return $"usage: rustbuild.crate now <1-{cevs.Count}>";
                    return CevStart(pick[0], out string why) ? $"Crate events: #{n}: a CH47 is on its way" : $"Crate events: #{n}: {why}";
                }
                case "reset":
                    foreach (var r in pick)
                    {
                        CevEnd(r, true);
                        if (!r.Ev.Enabled) continue;
                        if (r.Crate != null && !r.Crate.IsDestroyed && (r.Crate.IsBeingHacked() || r.Crate.IsFullyHacked() || r.Crate.HasBeenLooted())) { r.Crate.Kill(); r.Crate = null; }
                        if (r.Crate == null || r.Crate.IsDestroyed) CevSpawnCrate(r);
                    }
                    return $"Crate events: {pick.Count} event(s) reset\n" + CevStatusText();
                case "reload": CevLoad(); return CevStatusText();
            }
            return CevStatusText();
        }

        // rustbuild.crate [list | now <n> | reset [n] | reload]
        [ConsoleCommand("rustbuild.crate")]
        private void CmdCrate(ConsoleSystem.Arg arg)
        {
            string a = arg.GetString(0, "");
            if (a != "" && a != "list" && arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            arg.ReplyWith(CevCommand(a, arg.GetString(1, "")));
        }
        #endregion
        //#endfeature

        private static void Kill(List<BaseEntity> ents)
        {
            foreach (var e in ents) if (e != null && !e.IsDestroyed) e.Kill();
        }

        private static string Short(string prefab) => string.IsNullOrEmpty(prefab) ? "entity" : Path.GetFileNameWithoutExtension(prefab);

        private void Reply(BasePlayer player, string msg) { if (player != null) player.ChatMessage(config.Messages.Prefix + msg); }

        [ConsoleCommand("rustbuild.reapply")]
        private void CmdReapply(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            ApplyAll(null);
            arg.ReplyWith(lastStatus);
        }

        [ConsoleCommand("rustbuild.status")]
        private void CmdStatus(ConsoleSystem.Arg arg)
        {
            string s = $"RustBuildHelper: {lastStatus}; {anims.Count} animation(s) running, {scaledNow} scaled; world {World.Size} m{(sizeLog != null ? " (" + sizeLog + ")" : "")}";
            s += "; boats: " + boatStatus;   //#only boats
            s += "\n" + Ch47StatusText();   //#only ch47
            s += "\n" + CevStatusText();   //#only crate
            s += "\nitem details / respawn: " + lxStatus;   //#only items
            arg.ReplyWith(s);
        }

        //#feature boats
        // rustbuild.boats [launch|relaunch]: status; launch the boats not launched for this save yet; launch all of them again
        [ConsoleCommand("rustbuild.boats")]
        private void CmdBoats(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !(arg.Player()?.IsAdmin ?? false)) return;
            string a = arg.GetString(0, "");
            if (a == "launch" || a == "relaunch") LaunchBoats(a == "relaunch", null);
            arg.ReplyWith("RustBuildHelper boats: " + boatStatus);
        }
        //#endfeature

        [ChatCommand("rustbuild")]
        private void CmdChat(BasePlayer player, string command, string[] args)
        {
            if (!player.IsAdmin && !permission.UserHasPermission(player.UserIDString, PermAdmin)) { player.ChatMessage(config.Messages.NoPermission); return; }
            if (args.Length > 0 && args[0] == "reapply") { ApplyAll(player); return; }
            if (args.Length > 0 && args[0] == "ch47") { player.ChatMessage("[RustBuild] " + Ch47Command(args.Length > 1 ? args[1] : "")); return; }   //#only ch47
            if (args.Length > 0 && args[0] == "crate") { player.ChatMessage("[RustBuild] " + CevCommand(args.Length > 1 ? args[1] : "", args.Length > 2 ? args[2] : "")); return; }   //#only crate
            if (args.Length > 0 && args[0] == "boats") { if (args.Length > 1 && (args[1] == "launch" || args[1] == "relaunch")) LaunchBoats(args[1] == "relaunch", player); else player.ChatMessage("[RustBuild] boats: " + boatStatus); return; }   //#only boats
            player.ChatMessage($"[RustBuild] {lastStatus}. Use /rustbuild reapply to apply the map data again.");
        }
        #endregion
    }
}
