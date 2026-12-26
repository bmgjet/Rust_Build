using Godot;
using AssetStudio;
using System.Linq;
using RustBuild.Core;
using RustBuild.MapIO;
using System.Xml.Linq;
using ASM = AssetStudio.Mesh;
using ASM2D = AssetStudio.Texture2D;
using ASMTEX = AssetStudio.Texture;
using ASMMat = AssetStudio.Material;
using Node = Godot.Node;
using Vector3 = Godot.Vector3;
using Vector2 = Godot.Vector2;
using Color = Godot.Color;
using Mesh = Godot.Mesh;
using GAABB = Godot.Aabb; // Godot's type is `Aabb`; AssetStudio.AABB (m_Center/m_Extent) is also in scope via `using AssetStudio;`
using GTransform = Godot.Transform3D; // `Transform` alone binds to AssetStudio.Transform (Unity component)

namespace RustBuild;

public partial class Main : Node3D
{
    // Client root resolution for standalone builds: user://rustbuild_client.cfg overrides, else the dev default.
    // A folder counts as a Rust install when it has Bundles\ (Unity) or data\content\ (Ferrite, the new engine);
    // if neither is found, _Ready shows a folder picker before booting. ClientLayout.cs: layout detection.
    // Workspace folder: the checkout root when run from the Godot editor (two levels above the project folder),
    // otherwise the folder of the exported executable. Dev data (string pool, presets, groups…) lives there.
    // stringpool.txt is regenerated from the client bundles (GameManifest pooled strings) whenever the bundle files
    // change; a signature of every bundle file (name, size, timestamp) is stored next to it. Dev builds write it to
    // the project's data/ folder (packed into the exe by the build scripts), exported builds to the user data folder.
    static string GeneratedPoolPath => OS.HasFeature("editor") ? ProjectSettings.GlobalizePath("res://data/stringpool.txt") : System.IO.Path.Combine(UserDataDir, "stringpool.txt");

    string BundleSignature()
    {
        string dir = ClientLayout.ContentDir(ClientRoot);   // Bundles\ (Unity) or data\content\ (Ferrite)
        if (!Directory.Exists(dir)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            sb.Append(System.IO.Path.GetRelativePath(dir, f)).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
        }
        return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    StringPool LoadOrGenerateStringPool()
    {
        string path = GeneratedPoolPath, sigPath = path + ".sig", sig = "";
        try { sig = BundleSignature(); } catch (Exception ex) { GD.Print($"[pool] bundle signature failed: {ex.Message}"); }
        try
        {
            if (sig != "" && File.Exists(path) && File.Exists(sigPath) && File.ReadAllText(sigPath).Trim() == sig && File.Exists(path + ".guids"))
            {
                var cached = new StringPool(path);
                bundles.GuidToPath = LoadGuidMap(path + ".guids");
                if (cached.Count > 0) { GD.Print($"[pool] client unchanged — using {path} ({cached.Count} strings, {bundles.GuidToPath.Count} guids)"); return cached; }
            }
        }
        catch (Exception ex) { GD.Print($"[pool] cached pool unreadable: {ex.Message}"); }
        StringPool built = null;
        try { built = bundles.BuildStringPoolFromManifest(); }
        catch (Exception ex) { GD.Print($"[pool] GameManifest scan failed: {ex.Message}"); }
        if (built != null && built.Count > 0 && sig != "")
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                built.Save(path);
                if (bundles.GuidToPath != null) File.WriteAllLines(path + ".guids", bundles.GuidToPath.Select(kv => kv.Key + " " + kv.Value));
                File.WriteAllText(sigPath, sig);
                GD.Print($"[pool] client files changed — regenerated {path} ({built.Count} strings)");
            }
            catch (Exception ex) { GD.Print($"[pool] could not write {path}: {ex.Message}"); }
        }
        return built;
    }

    static Dictionary<string, string> LoadGuidMap(string file)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(file))
        {
            int sp = line.IndexOf(' ');
            if (sp > 0) d[line[..sp]] = line[(sp + 1)..];
        }
        return d;
    }

    // asset path of a GameObjectRef / ResourceRef field ({guid: …}) read from a MonoBehaviour, or null
    string RefPath(object field)
    {
        if (field is not System.Collections.IDictionary d || d["guid"] is not string g || g.Length == 0) return null;
        return bundles.GuidToPath != null && bundles.GuidToPath.TryGetValue(g, out var p) ? p : null;
    }

    // Folder of the running executable (exported build) — user files and logs live next to the exe.
    static string ExeDir => PlatformExeDir();
    const float CamPitchMax = 1.5704f;   // 89.98°: looking straight down/up is really vertical (1.5 rad = 85.9° drifted forward while moving)

    // Data files packed into the exe (res://data/…) are extracted to the user data folder on first use.
    static string EmbeddedFile(string name)
    {
        string res = "res://data/" + name;
        if (!Godot.FileAccess.FileExists(res)) return null;
        try
        {
            var bytes = Godot.FileAccess.GetFileAsBytes(res);
            string dir = System.IO.Path.Combine(UserDataDir, "embedded");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, name);
            if (!System.IO.File.Exists(path) || new System.IO.FileInfo(path).Length != bytes.Length) System.IO.File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (System.Exception e) { GD.Print($"[data] could not extract {name}: {e.Message}"); return null; }
    }

    static string _workspace;
    static string WorkspaceDir => _workspace ??= OS.HasFeature("editor")
        ? (System.Environment.GetEnvironmentVariable("RUSTBUILD_WORKSPACE") is string ws && ws != "" ? ws : UserDataDir)   // editor runs: user:// (or the env override), never outside the project
        : ExeDir;
    static string WP(string rel) => System.IO.Path.Combine(WorkspaceDir, rel);

    static readonly string DefaultClientRoot = System.Environment.GetEnvironmentVariable("RUSTBUILD_CLIENT_DIR") ?? "";   // optional override: Rust client folder (with Bundles\ or data\content\)
    static string ClientCfgPath => UserFile("rustbuild_client.cfg");
    string ClientRoot = DefaultClientRoot;
    string MapFile = ""; // set when a map is opened/created from the start screen or File menu
    uint _mapVersion;   // .map serialization version (9/10) captured at load, shown in the Map Statistics panel
    static string StringPoolFile => WP("stringpool.txt"); // dev fallback; runtime prefers GameManifest from Bundles
    const int MaxInstances = 1000000;   // was 20000: edited maps run past 38k prefabs (ThemePark lost 18k cliffs/cubes/rides)

    readonly BundleIndex bundles = new();
    StringPool pool = new(); // built from GameManifest.pooledStrings in bundles (fallback: stringpool.txt)
    // Deprecated-prefab-id → current-id substitution.
    // Applied to every loaded map's prefabs so OLD maps referencing renamed/deprecated prefabs still resolve.
    static string IdRemapFile => WP("idremap.txt"); // dev path; also shipped next to exe / client root / user://
    readonly Dictionary<uint, uint> _idRemap = new();
    readonly Dictionary<(SerializedFile, long), ArrayMesh> meshCache = new();
    readonly Dictionary<(SerializedFile, long), StandardMaterial3D> matCache = new();
    readonly Dictionary<(SerializedFile, long), Godot.Texture2D> godotTexCache = new();
    readonly Dictionary<(SerializedFile, long), int> texColorSpace = new(); // Unity m_ColorSpace: 1 = sRGB
    StandardMaterial3D debugMat;
    Node3D world;
    int placed, missing, skippedMountain;
    // terrain sampler (decimated height grid) for terrain-aware camera placement
    float[] _terrH; int _terrSamples; float _terrScale, _terrHalf;

    // terrain sculpt: full-res height is the source of truth; decimated grid + chunk meshes rebuild from it
    short[] _heightRaw; int _heightRes, _heightSize;
    byte[] _splat; int _splatRes, _splatSize;   // 8 planar byte layers (Dirt,Snow,Sand,Rock,Grass,Forest,Stones,Gravel), res=2048
    const int MaxH = 1000; const float YOff = -500f; const int Step = 4; const int Chunk = 256;
    Node3D _terrainRoot; MeshInstance3D[,] _chunks; int _chunksX; StandardMaterial3D _terrainMat;
    // Real terrain textures: 8 albedo layers decoded from client bundles, baked into one world-space albedo texture.
    byte[][] _layerAlbedo; int[] _layerAlbedoSize;   // decoded RGBA8 per splat layer (index = splat layer 0..7)
    byte[] _albedoBake; int _bakeRes; ImageTexture _albedoTex; bool _realTerrainTex;
    byte[][] _layerNormal; int[] _layerNormalSize;   // decoded RGBA8 tangent-space normal per splat layer
    byte[] _normalBake; ImageTexture _normalTex; bool _realTerrainNrm;
    // Terrain LAYER DEBUG VIEW: false-color overlays of splat/biome/alpha/topology swapped into the
    // terrain albedo. The real material state is cached on first enable and restored on Off.
    bool _layerViewOn; int _layerViewMode;
    Godot.Texture2D _lvAlbedo, _lvNormal, _lvRough, _lvAO;
    bool _lvForceSrgb, _lvNormalEnabled, _lvVertexColor;
    BaseMaterial3D.TransparencyEnum _lvTransparency; float _lvAlphaScissor;
    byte[][] _layerMask; int[] _layerMaskSize;   // decoded RGBA8 metal/hm/ao/gloss mask per splat layer
    byte[] _maskBake; ImageTexture _maskTex; bool _realTerrainMask;
    static readonly string[] LayerTexNames = { "soil_bc", "snow_bc", "sand_bc", "rock_bc", "grass_bc", "forest_bc", "stones_bc", "gravel_bc" };
    static readonly string[] LayerNrmNames = { "soil_nrm", "snow_nrm", "sand_nrm", "rock_nrm", "grass_nrm", "forest_nrm", "stones_nrm", "gravel_nrm" };
    static readonly string[] LayerMaskNames = { "soil_metal_hm_ao_gloss", "snow_metal_hm_ao_gloss", "sand_metal_hm_ao_gloss", "rock_metal_hm_ao_gloss", "grass_metal_hm_ao_gloss", "forest_metal_hm_ao_gloss", "stones_metal_hm_ao_gloss", "gravel_metal_hm_ao_gloss" };
    static readonly float[] LayerTiling = { 4.5f, 6f, 4.5f, 10f, 4f, 3.5f, 10f, 5f }; // RustMapper TerrainConfig.asset SplatTiling (Dirt,Snow,Sand,Rock,Grass,Forest,Stones,Gravel)
    // TerrainConfig per-layer distance UV mix: (UVMixMult, UVMixStart m, UVMixDist m), same layer order.
    static readonly float[][] LayerUvMix = { new[]{ .33f, 5f, 100f }, new[]{ .05f, 15f, 50f }, new[]{ .1f, 5f, 50f }, new[]{ .125f, 10f, 50f }, new[]{ .1f, 10f, 150f }, new[]{ .2f, 5f, 150f }, new[]{ .75f, 5f, 200f }, new[]{ .25f, 5f, 75f } };
    // RustMapper-style per-splat-layer palette (R,G,B in 0..1). The terrain HUE comes from here; the
    // decoded game albedo only modulates BRIGHTNESS so surface detail survives. Rust's own grass/forest
    // albedos are desaturated brown (green comes from a runtime biome tint we don't reproduce), so
    // painting straight from them reads brown — this palette restores grass=green / snow=white like RustMapper.
    // Order matches LayerTexNames: soil, snow, sand, rock, grass, forest, stones, gravel.
    static readonly float[][] LayerPalette =
    {
        new[]{ 0.40f, 0.31f, 0.22f }, // soil / dirt — brown
        new[]{ 0.93f, 0.95f, 0.97f }, // snow — white
        new[]{ 0.78f, 0.71f, 0.50f }, // sand — tan
        new[]{ 0.44f, 0.45f, 0.46f }, // rock — gray
        new[]{ 0.27f, 0.44f, 0.17f }, // grass — green
        new[]{ 0.15f, 0.27f, 0.12f }, // forest — dark green
        new[]{ 0.47f, 0.48f, 0.49f }, // stones — gray
        new[]{ 0.52f, 0.50f, 0.43f }, // gravel — gray-tan
    };
    public bool UseSplatPalette = false;  // true = legacy flat-palette look; default now (texture × biome tint)
    public bool UseSplatShader = true;    // GPU compositing: per-pixel splat×layer×biome-tint shader (no bake). false / pref graphics/splatShader=false = baked-texture fallback.
    public float PaletteDetail = 0.95f;   // how strongly the texture luminance modulates the palette (0=flat palette)
    // RustMapper TerrainConfig.asset per-layer, per-biome multiplicative tints (sRGB, near-white).
    // terrain shader: albedo = Σ w_i · tex_i · Σ_b biomeW[b]·Splat_i_{Biome}Color (linear space).
    // Rows: soil, snow, sand, rock, grass, forest, stones, gravel. Cols: Arid, Temperate, Tundra, Arctic, Jungle.
    static readonly float[][][] BiomeTint =
    {
        new[]{ new[]{ .80f,.778f,.719f }, new[]{ .70f,.685f,.660f }, new[]{ .773f,.740f,.740f }, new[]{ .704f,.739f,.745f }, new[]{ .70f,.685f,.660f } }, // soil
        new[]{ new[]{ .874f,.904f,.930f }, new[]{ .874f,.904f,.930f }, new[]{ .874f,.904f,.930f }, new[]{ .874f,.904f,.930f }, new[]{ .874f,.904f,.930f } }, // snow (all biomes equal)
        new[]{ new[]{ .710f,.654f,.575f }, new[]{ .659f,.648f,.606f }, new[]{ .50f,.490f,.451f }, new[]{ .531f,.577f,.589f }, new[]{ .659f,.648f,.606f } }, // sand
        new[]{ new[]{ .85f,.757f,.615f }, new[]{ .651f,.614f,.566f }, new[]{ .65f,.605f,.522f }, new[]{ .637f,.662f,.670f }, new[]{ .651f,.614f,.566f } }, // rock
        new[]{ new[]{ .74f,.728f,.585f }, new[]{ .478f,.580f,.376f }, new[]{ .62f,.578f,.372f }, new[]{ .759f,.805f,.843f }, new[]{ .478f,.580f,.376f } }, // grass
        new[]{ new[]{ .80f,.727f,.580f }, new[]{ .680f,.680f,.545f }, new[]{ .60f,.523f,.360f }, new[]{ .851f,.847f,.785f }, new[]{ .60f,.489f,.390f } }, // forest (jungle tint differs)
        new[]{ new[]{ .851f,.733f,.580f }, new[]{ .720f,.683f,.605f }, new[]{ .70f,.649f,.562f }, new[]{ .558f,.584f,.600f }, new[]{ .720f,.683f,.605f } }, // stones
        new[]{ new[]{ .85f,.742f,.638f }, new[]{ .640f,.619f,.594f }, new[]{ .60f,.575f,.539f }, new[]{ .65f,.65f,.65f }, new[]{ .640f,.619f,.594f } }, // gravel
    };

    bool _sculptMode; float _sculptRadius = 60f, _sculptStrength = 30f; bool _sculptDown; bool _sculpting;
    int _sculptOp;              // 0 Raise/Lower, 1 Flatten, 2 Smooth, 3 Sharpen, 4 Terrace, 5 Erode
    float _terraceStep = 2f;    // Terrace op: vertical step size in metres
    float _erodeThresh = 3f;    // Erode op: slope (metres across the kernel) above which steep ground is pulled toward its local average
    // Marquee (rectangle) selection: Alt+LMB-drag on empty/select mode draws a screen-space box;
    // on release every live prefab whose projected screen position falls inside is added to the
    // multi-select set (Ctrl held = additive). Marquee selection is the standard
    // way to grab a GROUP of prefabs at once (then move/copy/delete/replace them together).
    bool _marquee; Vector2 _marqueeA, _marqueeB; Polygon2D _marqueeRect; Line2D _marqueeLine;
    bool _autoAdjustPrefab = false; // sculpting also shifts prefabs under the brush by the local height delta (opt-in: never re-height prefabs implicitly)
    bool _socketSnap = true;        // placing a prefab with a male socket near a matching female socket snaps it (Rust building construction)
    // Placement snap controls: 0 = free.
    float _rotSnapDeg = 0f;         // snap placement yaw to multiples of this (degrees)
    float _gridSnapM = 0f;          // snap placement origin X/Z to multiples of this (metres)
    bool _alignNormal = false;      // orient placed prefab's up-axis to the terrain normal at the hit point
    float _flattenTarget; bool _strokeStart;
    Vector2 _smudgeDelta; Vector2 _lastSculptHit;   // Smudge op: per-frame brush drag delta (world x,z)
    // Clone Stamp op (10): Alt+LMB sets _cloneSource (world x,z); on stroke start the offset
    // (source − stroke-start point) is locked, then each painted texel copies height from texel+offset.
    Vector2 _cloneSource; bool _cloneSourceSet; Vector2 _cloneOffset;
    // Bridge tool (op11): two clicks lay a flat bridge deck at the linear-interpolated endpoint heights,
    // feathered perpendicular to the A→B segment.
    Vector2 _bridgeA, _bridgeB; float _bridgeAh, _bridgeBh; bool _bridgeASet, _bridgeDown;
    float _bridgeWidth = 16f, _bridgeFeather = 6f;
    // Hydraulic erosion op (12): drop-based "hydraulic erosion in your pocket" sim run over the brush
    // footprint each stroke step.
    int _erodeDropsPerCall = 6, _erodeSeedCounter = 1;
    // RidgeErode op (13): asymmetric unsharp — deepen valleys more than raise peaks → sharpens ridges with
    // net material removal.
    float _ridgeGain = 1.5f;
    // TerraceErosion op (14): quantize to _terraceStep levels with beveled risers (terrace erosion
    // "featureSize/bevelAmountInterior" shader parity, CPU port).
    float _terraceBevel = 0.5f;
    // MeshStamp op (15): stamp a procedural landform height profile (mesh stamp — its
    // Hills/Islands/Lakes/Mesas/Mountains/Plains/Rivers/Rocks/Valleys/Waterfalls/Custom enum + Additive/
    // Subtractive modes; the PNG "1024_1" stamp library is replaced by procedural profiles). CPU port.
    int _stampShape = 0; bool _stampSubtract = false; float _stampHeight = 40f;
    static readonly string[] StampShapeNames = { "Hill", "Mountain", "Mesa", "Island", "Lake", "Valley", "Crater" };
    bool _paintMode; int _paintLayer = 4; float _paintRadius = 40f, _paintOpacity = 0.5f; bool _painting;
    // brush cursor: a flat ring laid on the terrain showing the sculpt/paint footprint; follows the mouse in brush modes
    MeshInstance3D _brushCursor; StandardMaterial3D _brushMat;
    // paint layer type
    int _paintLayerType; // 0=Splat 1=Biome 2=Alpha 3=Topology
    // Replace-layer paint: within the brush, move the SOURCE layer's weight into the
    // TARGET (_paintLayer) instead of adding target weight from scratch. Weight-preserving (sum unchanged). Splat+Biome only.
    bool _paintReplace; int _replaceSource;
    MapData _biomeMap, _alphaMap, _topoMap; int _biomeRes, _alphaRes, _topoRes; int[] _topo;
    int _biomeChannels = 5; // auto-detected: older/foreign maps may lack the Jungle layer (4 channels)
    Dictionary<int, int> _topoTouched; // topo texel idx -> original int32 (current stroke)
    int _paintTouchedType;             // which array _paintTouched currently refers to (0 splat 1 biome 2 alpha 3 topo 4 custom-topo)
    // ---- Custom topology layers ----
    // User-defined topology bitmask layers stored as "custom_topology_<name>" int32[res*res] blobs +
    // a "topology_layer_lookup" protobuf (name + 31 per-bit layer names). Grids held row-reversed in
    // memory (runtime orientation, like _topo); SaveTo reverses each back to Unity orientation.
    sealed class CustomTopoLayer { public string name; public string[] layers; public int[] grid; public int res;
        public CustomTopoLayer Clone() => new() { name = name, layers = (string[])layers?.Clone(), grid = (int[])grid?.Clone(), res = res }; }
    readonly List<CustomTopoLayer> _customTopo = new();
    int _activeCustomTopo = -1;   // index into _customTopo for paint/view (-1 = none)
    int _customTopoBit;           // which bit (0..30) the brush sets/clears
    bool _customTopoDirty;        // set on create/delete/paint → SaveTo re-emits the blobs
    Dictionary<int, int> _customTopoTouched;   // idx -> original grid value (current stroke)
    static string[] DefaultTopoLayerNames() { var a = new string[31]; for (int i = 0; i < 31; i++) a[i] = $"Unused{i}"; return a; }

    // Brush shapes — procedural equivalents sampled in rotated stamp space.
    int _brushShape; float _brushRotation;   // shape index into BrushShapeNames; rotation degrees (Y-axis)
    List<Button> _brushBtns;                 // brush-type thumbnail grid buttons
    static readonly string[] BrushShapeNames = { "Circle", "Circle Soft", "Circle Hard", "Spike", "Gaussian", "Square", "Square Hard", "Diamond", "Flat", "Ring", "Star", "Star 4", "Blob", "Noise", "Noise Fine", "Scatter" };

    // paths (roads/rivers/powerlines/rail/ocean) rendered as terrain-hugging ribbons
    Node3D _pathsRoot; bool _pathsVisible = true; int _pathCount; int _blobPathCount;
    // textured roads: real Rust road material (hapis_road_asphalt) + arc-length UVs on "Road" ribbons
    StandardMaterial3D _roadMat; bool _roadMatTried;
    Vector2 _roadUvScale = new(1f, 1f); Vector2 _roadUvOffset;
    const float RoadTileLen = 18f;   // Rust road_9x18 segment length -> v wraps every 18 m
    // path node editing: select a ribbon, drag its control nodes, save back to PathData.nodes
    sealed class PathViz { public RustBuild.MapIO.PathData Data; public MeshInstance3D Mesh; public int Index; public GAABB Bounds; public int BlobKind; public int ApcIndex; public XElement InterestNodesRaw; } // BlobKind: 0 normal, 1 oceanpathpoints, 2 bradleypathpoints
    // ocean/APC blob-path editing state (identifiers known via BlobCrypto → safe to rewrite)
    PathViz _oceanViz; MapData _oceanMapData; bool _oceanDirty;
    readonly List<PathViz> _apcVizes = new(); MapData _apcMapData; bool _apcDirty;
    readonly List<PathViz> _pathVizes = new();
    MultiMeshInstance3D _handleMM;
    readonly List<Vector3> _nodeWorld = new();   // world pos of each node of _selPath (parallel to Data.nodes)
    float _handleSize = 4f, _handlePick = 4f;
    PathViz _selPath; int _selNode = -1;
    bool _nodeDragging; float _nodeDragY;
    RustBuild.MapIO.VectorData _nodeBefore;       // snapshot of the node being dragged (for undo)
    // road/river segment PREVIEW along a selected path (real road meshes; roads are
    // runtime-generated from PathData in Rust, so this is a non-saved preview that reuses PlacePrefab)
    Node3D _roadPreviewRoot; GameObject _roadGo; string _roadPath; bool _roadPreviewOn;
    GameObject _roadBendGo; string _roadBendPath;   // road_bend_15x15 corner variant
    GameObject _roadJunctionGo; string _roadJunctionPath; // road_junction_15x15 cross variant
    GameObject _roadEndGo; string _roadEndPath;     // road_9x15_end endpoint cap
    const float JunctionNearDist = 7f;              // other-path proximity for a junction (m)
    const float JunctionMinSpacing = 20f;           // min distance between junction stamps (m)
    const float RoadSegLen = 18f;                 // road_18x15 segment length (m)
    const float BendSegLen = 15f;                 // road_bend_15x15 footprint (m)
    const float BendCornerAngle = 0.35f;          // turn angle (rad ~20°) marking a corner vertex
    const float BendMinSpacing = 25f;             // min distance between bend stamps (m)
    float RoadYawFix = 0f;                        // mesh-forward-axis correction (deg), tuned from preview
    float _pathFlattenStrength = 0.9f;            // how strongly FlattenAlongPath levels the road bed (0..1)
    // create-new-path: draw a brand-new path by clicking terrain; Enter finishes, Esc cancels
    bool _newPathMode;
    List<RustBuild.MapIO.VectorData> _draftNodes;  // Unity-space nodes being drawn
    MeshInstance3D _draftMesh;                    // live preview ribbon
    string _newPathType = "Road";                 // path type name (Road/River/Rail/Powerline)
    static readonly string[] NewPathTypes = { "Road", "River", "Rail", "Powerline", "Ocean", "APC", "Trail", "CH47", "NPC" };
    int _newPathTypeIx;

    // fly camera + HUD
    Camera3D _cam;
    Label _hud;
    bool _hudHidden, _minimapHidden;   // Tools ▸ Show Info Text / Show Mini Map (saved in prefs)
    Label _coordLabel;   // top-center cursor world-position readout "N (x, y, z)"
    bool _captured;
    float _yaw, _pitch;
    float _moveSpeed = 60f; // m/s
    // General preferences (fields: cameraSpeed, cameraSpeedFast, fovSlider,
    // viewSlider, compassToggle, autosaveToggle + autosaveInterval + autosaveMaximum).
    float _camFastMult = 5f;
    float _fov = 60f, _viewDistance = 60000f;
    float _uiScale = 1f; // UI scale → Window.content_scale_factor
    bool _compassOn = true;
    bool _autosaveOn;
    float _autosaveMinutes = 5f;
    int _autosaveMax = 10;
    double _autosaveTimer;
    Label _compass;
    Button _fsBtn; // HUD fullscreen toggle (⛶), top-right next to compass
    CanvasLayer _menuLayer;
    PanelContainer _prefsPanel;
    TabContainer _prefsTabs;   // General / Graphics tabs inside _prefsPanel
    PanelContainer _keysPanel;   // Help > Controls: scrollable key-bindings reference 
    PanelContainer _aboutPanel;  // Help > About: app/engine/client/map runtime info 

    // graphics preferences
    int _gfxMsaa;                 // 0=off 1=2x 2=4x 3=8x  → Window.Msaa3D
    bool _gfxShadows = true;      // DirectionalLight3D.ShadowEnabled
    bool _gfxGlow;                // Environment.GlowEnabled (bloom)
    bool _gfxSsao;                // Environment.SsaoEnabled (ambient occlusion)
    bool _gfxSsil;                // Environment.SsilEnabled (screen-space GI)
    float _gfxBright = 1f;        // Environment.AdjustmentBrightness
    float _gfxContrast = 1f;      // Environment.AdjustmentContrast
    float _gfxSat = 1f;           // Environment.AdjustmentSaturation
    int _gfxFpsLimit;             // Engine.MaxFps (0 = unlimited)
    int _terrainBakeRes = 4096;   // terrain splat bake texture resolution (512/1024/2048/4096); higher = sharper, slower bake
    // Recent Files: most-recent-first list of loaded .map paths, persisted in prefs.
    readonly List<string> _recentMaps = new();
    const int MaxRecent = 8;
    PopupMenu _recentMenu;

    // time / weather
    DirectionalLight3D _sun;
    Godot.Environment _env;
    ShaderMaterial _skyMat;
    float _timeOfDay = 13f;   // hours 0..24
    int _weather;             // weather presets: 0 Clear,1 Overcast,2 Storm,3 Dust,4 Fog,5 Rain
    static readonly string[] WeatherNames = { "Clear", "Overcast", "Storm", "Dust", "Fog", "Rain" };
    // per-weather: fog density, ambient mult, sun energy mult  (index = _weather)
    static readonly float[] WeatherFog = { 0.00002f, 0.0004f, 0.0009f, 0.0012f, 0.003f, 0.0007f };
    static readonly float[] WeatherAmbient = { 1f, 0.85f, 0.6f, 0.8f, 0.85f, 0.75f };
    static readonly float[] WeatherSunMult = { 1f, 0.8f, 0.55f, 0.85f, 0.8f, 0.7f };
    bool _progressTime;       // TOD_Time.ProgressTime equivalent (panel toggle / Enter)
    int _calDay = 1, _calMonth = 1, _calYear = 2026; // TOD_Sky.Cycle — cosmetic in this sky model

    // selection / editing
    sealed class Inst { public string NetId; public Node3D Node; public uint Id; public int MapIndex; public bool Deleted; public bool IsNew; public string NewPath; public PrefabData Orig; public bool Modified; public int GroupId; }   // GroupId: session-only grouping tag (0=ungrouped); NOT serialized to .map
    readonly List<Inst> instances = new();
    readonly HashSet<int> deletedMapIndices = new();
    readonly List<string> _newPlacements = new();
    readonly Dictionary<string, uint> pathToId = new();
    WorldData _world;
    int _loadedPrefabCount; // prefabs.Count at load time = the count entity-blob names were encrypted with
    // Vending entity-blob editor (read-modify-write of the "vendingdata" XML blob — the first entity editor).
    MapData _vendingMapData;              // reference into _world.maps for the vendingdata blob
    List<VendContainer> _vending;         // parsed containers (null = no vendingdata blob on this map)
    bool _vendingDirty;                   // set when edited → SaveMap rewrites the blob payload
    PanelContainer _vendingPanel;
    Label _vendingLabel;
    // ---- Loot entity-blob editor ("lootcontainerdata" XML blob; preset table, no world position) ----
    MapData _lootMapData;
    List<LootContainer> _loot;
    bool _lootDirty;
    PanelContainer _lootPanel;
    Label _lootLabel;
    // Per-field entity editing UI.
    OptionButton _vendEditC, _vendEditI, _vendEditF;
    LineEdit _vendEditVal;
    LineEdit _vendNewName;
    OptionButton _lootEditC, _lootEditI, _lootEditF;
    LineEdit _lootEditVal;
    LineEdit _lootNewName;
    OptionButton _npcEditI, _npcEditF; LineEdit _npcEditVal;
    OptionButton _vehEditI, _vehEditF; LineEdit _vehEditVal;
    OptionButton _ioEditI, _ioEditF; LineEdit _ioEditVal;
    // NPC entity-blob editor (read-modify-CREATE of the "npcspawnpoints" XML blob — identifier recovered
    // from the map; NZNaval has none so this CREATES the blob on first placement).
    MapData _npcMapData;                    // reference into _world.maps for the npcspawnpoints blob (null = none yet)
    readonly List<NpcSpawner> _npc = new(); // live spawner list
    bool _npcDirty;                         // set when edited → SaveMap writes/creates the blob payload
    bool _npcMode;                          // LMB places an NPC spawner at the terrain hit
    int _npcType;                           // current NPC type index (0..6)
    int _npcRespawnMin = 1200, _npcRespawnMax = 1800;
    Node3D _npcMarkerRoot;                  // visual markers for placed spawners (child of world → freed on reload)
    PanelContainer _npcPanel;
    Label _npcLabel;
    static readonly string[] NpcTypeNames = { "Scientist", "Peacekeeper", "HeavyScientist", "JunkpileScientist", "Bandit", "Murderer", "Scarecrow" };
    // Vehicle entity-blob editor (vehiclespawnpoints, blob code 6). A vehicle = positioned PrefabData (id=stringpool hash of the vehicle prefab path, category, position, rotation=euler, scale).
    MapData _vehicleMapData;                    // reference into _world.maps for the vehiclespawnpoints blob (null = none yet)
    readonly List<VehicleSpawn> _vehicle = new();
    bool _vehicleDirty;
    bool _vehicleMode;                          // LMB places a vehicle at the terrain hit
    int _vehicleType;                           // index into VehicleTypeNames/Ids/Paths
    Node3D _vehicleMarkerRoot;
    PanelContainer _vehiclePanel;
    Label _vehicleLabel;
    static readonly string[] VehicleTypeNames = { "MiniCopter", "Snowmobile", "Rowboat", "Workcart", "AttackHeli", "Submarine", "Sedan" };
    static readonly uint[] VehicleTypeIds = { 2278499844u, 4272265309u, 1283317166u, 2059952138u, 3052610534u, 3623991100u, 1655878423u };
    static readonly string[] VehicleTypePaths = {
        "assets/content/vehicles/minicopter/minicopter.entity.prefab",
        "assets/content/vehicles/snowmobiles/snowmobile.prefab",
        "assets/content/vehicles/boats/rowboat/rowboat.prefab",
        "assets/content/vehicles/trains/workcart/workcart.entity.prefab",
        "assets/content/vehicles/attackhelicopter/attackhelicopter.entity.prefab",
        "assets/content/vehicles/submarine/submarinesolo.entity.prefab",
        "assets/content/vehicles/sedan_a/sedan.entity.prefab",
    };
    // IO entity-blob editor (ioentitydata, blob code 2). An IO entity = a placed electrical/prefab path (fullPath = the prefab asset path == gameObject.name) at a world position, with input/output connections to other IO entities (identified by their fullPath+position). Schema = XmlSerializer of ProtoBuf.SerializedIOData { List<SerializedIOEntity> entities }; SerializedIOEntity { string fullPath; VectorData position; SerializedConnectionData[] inputs; SerializedConnectionData[] outputs; int accessLevel; int doorEffect; float timerLength; int frequency; bool unlimitedAmmo; bool peaceKeeper; string autoTurretWeapon; int branchAmount; int targetCounterNumber; string rcIdentifier; bool counterPassthrough; int floors; string phoneName }; SerializedConnectionData { string fullPath; VectorData position; bool input; int connectedTo; int type }.
    MapData _ioMapData;                         // reference into _world.maps for the ioentitydata blob (null = none yet)
    readonly List<IOEntityRec> _io = new();
    bool _ioDirty;
    bool _ioMode;                               // LMB places an IO entity on empty terrain; LMB on an entity starts/finishes a wire
    int _ioType;                                // index into IoTypeNames/Paths
    int _wireSource = -1;                       // index into _io of the pending wire source (-1 = none)
    Node3D _ioMarkerRoot;
    Node3D _ioLineRoot;
    readonly List<MeshInstance3D> _ioMarkers = new();
    PanelContainer _ioPanel;
    Label _ioLabel;
    static readonly string[] IoTypeNames = { "TimerSwitch", "PressButton", "SimpleSwitch", "AndSwitch", "OrSwitch", "XorSwitch", "Splitter", "Fusebox", "CardReader", "DoorManipulator",
        "Generator (static)", "SimpleLight", "SirenLight", "RFBroadcaster (static)", "SmallBattery", "Branch", "Blocker", "Combiner", "Counter", "RFReceiver", "DoorController", "Button",
        "Industrial Conveyor", "Storage Adaptor", "Industrial Splitter", "Industrial Combiner", "Industrial Crafter" };
    static readonly string[] IoTypePaths = {
        "assets/prefabs/io/electric/switches/timerswitch.prefab",
        "assets/prefabs/io/electric/switches/pressbutton/pressbutton.prefab",
        "assets/prefabs/io/electric/switches/simpleswitch/simpleswitch.prefab",
        "assets/prefabs/io/electric/switches/andswitch.prefab",
        "assets/prefabs/io/electric/switches/orswitch.prefab",
        "assets/prefabs/io/electric/switches/xorswitch.prefab",
        "assets/prefabs/io/electric/switches/splitter.prefab",
        "assets/prefabs/io/electric/switches/fusebox/fusebox.prefab",
        "assets/prefabs/io/electric/switches/cardreader.prefab",
        "assets/prefabs/io/electric/switches/doormanipulator.prefab",
        "assets/prefabs/io/electric/generators/generator.static.prefab",
        "assets/prefabs/io/electric/lights/simplelight.prefab",
        "assets/prefabs/io/electric/lights/sirenlightorange.prefab",
        "assets/prefabs/io/electric/other/rfbroadcaster.static.prefab",
        "assets/prefabs/deployable/playerioents/batteries/smallrechargablebattery.deployed.prefab",
        "assets/prefabs/deployable/playerioents/gates/branch/electrical.branch.deployed.prefab",
        "assets/prefabs/deployable/playerioents/gates/blocker/electrical.blocker.deployed.prefab",
        "assets/prefabs/deployable/playerioents/gates/combiner/electrical.combiner.deployed.prefab",
        "assets/prefabs/deployable/playerioents/counter/counter.prefab",
        "assets/prefabs/deployable/playerioents/gates/rfreceiver/rfreceiver.prefab",
        "assets/prefabs/deployable/playerioents/doormanipulators/doorcontroller.deployed.prefab",
        "assets/prefabs/deployable/playerioents/button/button.prefab",
        "assets/prefabs/deployable/playerioents/industrialconveyor/industrialconveyor.deployed.prefab",
        "assets/prefabs/deployable/playerioents/industrialadaptors/storageadaptor.deployed.prefab",
        "assets/prefabs/deployable/playerioents/industrialsplitter/industrialsplitter.deployed.prefab",
        "assets/prefabs/deployable/playerioents/industrialcombiner/industrialcombiner.deployed.prefab",
        "assets/prefabs/deployable/playerioents/industrialcrafter/industrialcrafter.deployed.prefab",
    };
    sealed class IOConn { public string fullPath; public float x, y, z; public bool input; public int connectedTo; public int type; public IOConn Clone() => (IOConn)MemberwiseClone(); }
    // One SerializedIOEntity. inputs/outputs are indexed by slot (null = unconnected)/Rust read them.
    sealed class IOEntityRec
    {
        public string fullPath; public float ux, uy, uz; public List<IOConn> inputs = new(); public List<IOConn> outputs = new();
        public string rcIdentifier = "";   // CCTV_RC remote-control name
        public int accessLevel, doorEffect = -1, frequency, branchAmount, targetCounterNumber, floors = 1;   // accessLevel: 0 green, 1 blue, 2 red (CardReaderLevels.cs)
        public float timerLength;
        public bool unlimitedAmmo, peaceKeeper, counterPassthrough;
        public string autoTurretWeapon = "", phoneName = "";
        // settings only the server extension's own data format holds (written to the old IO data as <rb…> elements other readers skip):
        // a button's power-out time (s) and amount (0 = the game's), a computer station's camera ids ("id1,id2")
        public float pressPowerTime; public int pressPowerAmount; public string bookmarks = "";
        // the extension's 2.0.10: "static" of a SAM site (always powered, endless ammo, repairs itself) or a computer station (players
        // cannot change its cameras): -1 = not set (a SAM site in the IO data is static, a station stays as its prefab is), 0 off, 1 on;
        // the door a door controller record of another editor named ("path|x|y|z" in Unity space; named again on save while it is near)
        public int isStatic = -1; public string door = "";
        public Inst Inst;                 // placed prefab this record belongs to (not serialized; null = orphan)
        public IOEntityRec Clone()
        {
            var c = (IOEntityRec)MemberwiseClone();
            c.inputs = inputs.Select(i => i?.Clone()).ToList();
            c.outputs = outputs.Select(o => o?.Clone()).ToList();
            return c;
        }
    }
    Inst _selected;
    readonly List<Inst> _selection = new();   // active selection set; always contains _selected when non-empty
    int _groupCounter;                          // monotonic group-id allocator (Ctrl+G); session-only, not saved
    readonly System.Random _selRng = new System.Random(20250);   // deterministic jitter for Randomize Selection
    MeshInstance3D _selBox;
    StandardMaterial3D _selMat;
    bool _dragging;
    float _dragPlaneY;
    Vector3 _dragOffset;
    readonly Dictionary<Inst, GTransform> _dragBefore = new();   // before-transforms of the whole selection at drag start
    float _nudgeStep = 1f;
    PanelContainer _insp;
    Label _inspLabel;
    string _inspComponents = "";   // component breakdown of the selected prefab (computed once per selection)
    // numeric transform editing: type exact X/Y/Z + yaw, Apply moves the selection
    LineEdit _inspX, _inspY, _inspZ, _inspRotX, _inspRotY, _inspRotZ, _inspScaleX, _inspScaleY, _inspScaleZ;
    Inst _inspPopulatedFor;        // selection the fields were last populated for (avoid clobbering live typing)

    // socket visualization (toggle `A`): markers for the selected building prefab's sockets
    bool _socketsVisible;
    Inst _socketedInst;
    readonly List<MeshInstance3D> _socketMarkers = new();
    StandardMaterial3D _sockMaleMat, _sockFemaleMat;

    // View toggles:
    // Unity layer 21 (bit 0x200000) = "Volumes" in the bundles' TagManager (editor-only
    // sets `Mesh.layer = 21` on collider placeholder meshes; client content never uses 21 — client layer 21 = "Bush").
    // So Show Volumes = collider placeholder overlay, generated here.
    bool _volumesVisible = false;                        // default OFF
    readonly List<Node3D> _volumeNodes = new();          // instance-tree nodes whose source GameObject is on layer 21
    readonly Dictionary<int, int> _layerHist = new();    // m_Layer -> node count seen while building instances (diagnostic)
    bool _selOutlines = true;                            // View>ShowSelectionOutlines
    bool _ioConnectionsVisible = true;                   // View>ShowIOConnections
    bool _ioSelectedOnly = false;                        // View>Show Selected IO Connections (only the IO panel's selected entity's wires)
    int _ioDrawnLines = 0;                               // last line count drawn by RebuildIOLines (debug)
    PanelContainer _twPanel; HSlider _twSlider; Label _twTimeLabel; OptionButton _twWeather; // View>Time/Weather panel
    // Kind: 0 box, 1 sphere, 2 capsule, 3 mesh. Center is Godot-local to Host.
    sealed class VolSpec { public Node3D Host; public Vector3 Center; public Vector3 Size; public Mesh Mesh; public int Kind; public float Radius, Height; public int Dir = 1; public bool Trigger, Enabled = true; public int Layer; public PPtr<ASM> ColMesh; public VolSpec Clone() => (VolSpec)MemberwiseClone(); }
    readonly List<VolSpec> _volSpecs = new();            // collider specs collected during Recurse (cheap; nodes built on first show)
    bool _volBuilt;
    StandardMaterial3D _volMat;
    const int MaxVolSpecs = 250000;

    // undo / redo (command stack; sculpt/paint use per-stroke dirty-region snapshots)
    interface IUndoable { void DoUndo(); void DoRedo(); string Label { get; } }
    // Generic entity-list undo: deep-copied before/after snapshots of a list + refresh callback.
    sealed class EntityOp<T> : IUndoable
    {
        readonly string _label; readonly List<T> _list; readonly List<T> _before; readonly List<T> _after; readonly Action _refresh;
        public EntityOp(string label, List<T> list, List<T> before, List<T> after, Action refresh)
        { _label = label; _list = list; _before = before; _after = after; _refresh = refresh; }
        // re-clone on apply: otherwise the snapshot objects become live and later edits mutate this op's stored state
        static readonly System.Reflection.MethodInfo CloneM = typeof(T).GetMethod("Clone", System.Type.EmptyTypes);
        void Apply(List<T> s) { _list.Clear(); foreach (var x in s) _list.Add(CloneM != null && x != null ? (T)CloneM.Invoke(x, null) : x); _refresh(); }
        public void DoUndo() => Apply(_before);
        public void DoRedo() => Apply(_after);
        public string Label => _label;
    }
    readonly List<IUndoable> _undoStack = new();
    int _undoTop; // applied ops = [0,_undoTop); redoable = [_undoTop,Count)
    Dictionary<int, short> _sculptTouched; // full-res height idx -> original short (current stroke)
    Dictionary<int, byte> _paintTouched;   // absolute splat idx (j*plane+base) -> original byte (current stroke)
    GTransform _dragStartXform;             // node transform captured at drag start

    // prefab browser + placement
    CanvasLayer _uiLayer;
    // Floating panel roots returned by MakeFloating (the panel itself, title-bar-wrapped).
    Control _vendingWin, _lootWin, _npcWin, _vehicleWin, _ioWin, _visWin, _customTopoWin,
            _selToolsWin, _dupWin, _bulkWin, _groupWin, _undoWin, _resizeWin, _prefsWin,
            _keysWin, _aboutWin, _noiseWin, _regionWin, _pathWin;
    PanelContainer _browser;
    // loading screen (first open + large-map loads)
    CanvasLayer _loadLayer; ProgressBar _loadBar; Label _loadLabel; Label _loadSub;
    // Top quick toolbar
    HBoxContainer _toolbar; Button _tbSockets, _tbPaths, _tbPrefabs, _tbPainter, _tbTerrain, _tbBrush;
    // Orientation gizmo: clickable X/Y/Z view snaps.
    Control _gizmo; const float GizmoSize = 92f;
    Tree _tree;
    LineEdit _search;
    List<string> _recentPrefabs = new();
    Label _status;
    // Prefab preview pane: SubViewport renders the selected prefab.
    SubViewport _previewVp;
    Node3D _previewRoot;
    Camera3D _previewCam;
    TextureRect _previewRect;
    string _previewPath;
    // Minimap (navigation aid for the up-to-16km map): hypsometric terrain overview (heightmap → colored
    // Image → TextureRect, bottom-right) + a camera marker (Polygon2D arrow) that tracks position/heading;
    // click the minimap to jump the fly camera there. Rebuilt whenever terrain is (re)built.
    PanelContainer _minimapPanel; TextureRect _minimapRect; Polygon2D _minimapMarker; ImageTexture _minimapTex;
    Image _minimapImg;   // retained so sculpt/paint commits can repaint just the touched region without a full rebuild
    const int MinimapSize = 256;
    // Scene Hierarchy panel: searchable list of placed instances; click → select + focus.
    PanelContainer _hier;
    ItemList _hierList;
    LineEdit _hierSearch;
    Label _hierCount;
    readonly List<string> _hierFiltered = new();   // grouped-by-type: one prefab path per visible row
    // ENTITIES overview — unified spatial-entity finder (npc / vehicle / io). Other editors list these in their
    // entity tool panels; the port had per-category editors but no single place to FIND a scattered entity.
    // Selecting a row focuses the camera on it and opens that category's per-field editor.
    PanelContainer _entitiesPanel;
    ItemList _entitiesList;
    LineEdit _entitiesSearch;
    OptionButton _entitiesCat;
    Label _entitiesCount;
    readonly List<(int cat, int ix)> _entitiesFiltered = new();
    static readonly string[] EntityCatNames = { "All", "NPC", "Vehicle", "IO" };
    int _entitiesCatIx;
    // Merge Map panel: source map + centers + size + 8 faithful toggles.
    PanelContainer _mergePanel;
    PanelContainer _newMapPanel; OptionButton _nmSize; HSlider _nmHeight; Label _nmHeightLabel;
    // Procedural noise terrain generator: 7 named fBm layers (Octaves/Frequency/Amplitude/Offset)
    // + seed + border falloff, composed on CPU (Godot FastNoiseLite) into _heightRaw. A GPU compute shader could drive this
    // with per-layer octaves/frequency/amplitude/offset.
    PanelContainer _noisePanel; LineEdit _noiseSeed;
    PanelContainer _regionPanel; LineEdit _regionRadius; Label _regionStatus;   // region→brush capture
    PanelContainer _pathPanel; OptionButton _pathTypeOpt; Label _pathStatus;    // PATH TOOLS panel
    // Place-along-path options (stamp the armed prefab at intervals along the selected path's polyline).
    SpinBox _pathPlaceSpacing, _pathPlaceOffset, _pathPlaceScaleMin, _pathPlaceScaleMax, _pathPlaceJitter; CheckButton _pathPlaceFace;
    readonly string[] NoiseLayerNames = { "Shape", "Base", "Lakes", "Dunes", "Plains", "Hills", "Mountains" };
    readonly int[] NoiseOct =   { 4, 6, 3, 4, 5, 5, 6 };
    readonly float[] NoiseFreq = { 0.0008f, 0.003f, 0.0015f, 0.006f, 0.004f, 0.005f, 0.007f };
    readonly float[] NoiseAmp =  { 1.0f, 0.5f, 0.3f, 0.15f, 0.2f, 0.35f, 0.6f };
    readonly float[] NoiseOff =  { 0f, 100f, 200f, 300f, 400f, 500f, 600f };
    readonly LineEdit[] _noiseOct = new LineEdit[7];
    readonly LineEdit[] _noiseFreq = new LineEdit[7];
    readonly LineEdit[] _noiseAmp = new LineEdit[7];
    readonly LineEdit[] _noiseOff = new LineEdit[7];
    // Procedural-terrain presets: named param sets + save/load to JSON.
    static string NoisePresetDir0 => WP("noise_presets");
    static string NoisePresetDir => OS.HasFeature("editor")
        ? NoisePresetDir0
        : System.IO.Path.Combine(ExeDir, "noise_presets");
    readonly (string name, int[] oct, float[] freq, float[] amp, float[] off)[] NoisePresets = {
        ("Default",   new[]{4,6,3,4,5,5,6}, new[]{0.0008f,0.003f,0.0015f,0.006f,0.004f,0.005f,0.007f}, new[]{1.0f,0.5f,0.3f,0.15f,0.2f,0.35f,0.6f}, new[]{0f,100f,200f,300f,400f,500f,600f}),
        ("Archipelago",new[]{5,6,4,3,4,4,5}, new[]{0.0012f,0.004f,0.002f,0.008f,0.005f,0.006f,0.009f}, new[]{1.2f,0.4f,0.5f,0.1f,0.15f,0.2f,0.4f}, new[]{0f,100f,200f,300f,400f,500f,600f}),
        ("Mountains", new[]{4,5,2,4,5,6,7}, new[]{0.0006f,0.002f,0.001f,0.005f,0.004f,0.006f,0.008f}, new[]{1.0f,0.4f,0.1f,0.1f,0.2f,0.6f,1.1f}, new[]{0f,100f,200f,300f,400f,500f,600f}),
        ("Plains",    new[]{3,5,2,3,4,4,4}, new[]{0.001f,0.003f,0.0015f,0.007f,0.005f,0.006f,0.008f}, new[]{0.8f,0.3f,0.1f,0.08f,0.15f,0.1f,0.15f}, new[]{0f,100f,200f,300f,400f,500f,600f}),
    };
    // Resize Map panel
    PanelContainer _resizePanel; LineEdit _rsSize, _rsSmooth; OptionButton _rsMode, _rsHRes, _rsARes; CheckButton _rsBilinear;
    string _mergeSource;
    Label _mergeSrcLabel;
    LineEdit _mgSrcX, _mgSrcZ, _mgDstX, _mgDstZ, _mgSizeX, _mgSizeZ;
    CheckButton _mgH, _mgS, _mgB, _mgT, _mgA, _mgP, _mgPa, _mgBL;
    MenuBar _menuBar;
    bool _prefabsVisible = true;
    MeshInstance3D _waterNode;          // ocean (locked y=0)
    MeshInstance3D _inlandWaterNode;    // rivers / lakes / swamps (follow terrain height)
    int _oceanTexels, _inlandTexels;    // last BuildWaterMesh counts (for cull before/after checks)
    // Topology bits (Rust.World TerrainTopology.Enum): Ocean=128 Oceanside=256
    // Offshore=262144 → ocean mask; River=16384 Lake=65536 Swamp=8192 → inland mask.
    const int OceanMask = 128 | 256 | 262144;
    const int InlandMask = 16384 | 65536 | 8192;
    public bool FlattenLakes = true;   // level each connected LAKE body to its mean height (flat pool) vs terrain-following
    // DebugLakeFlatten instrumentation: when _waterSpreadDbg is set, BuildWaterMesh measures the inland-water
    // surface Y-spread over LAKE vs RIVER texels into these fields (no mesh readback needed).
    bool _waterSpreadDbg; double _dbgLakeSpread, _dbgRiverSpread; int _dbgLakeN, _dbgRiverN;
    // Water-culling volumes: water_culling_volume / water_trigger / terrain_trigger prefabs
    // are unit-cube trigger volumes (WaterCullingVolume.cs: Bounds(zero,one) transformed by the instance's
    // localToWorldMatrix). Rust's water shader discards fragments inside them (_Water_CullingVolumeArray);
    // here we drop water quads whose surface point falls inside any such OBB. Stored in Unity space.
    readonly List<WaterCullVol> _waterCullVolumes = new();
    struct WaterCullVol { public Vector3 c; public Basis r; public Vector3 h; public Vector3 umin, umax; }
    Vector3 _cullUnionMin, _cullUnionMax;   // Unity-space union AABB of all cull volumes (broad-phase reject)
    static bool IsWaterCullVolume(string p) => p != null && p.Contains("volumes_and_triggers") &&
        (p.Contains("water_culling_volume") || p.Contains("water_trigger") || p.Contains("terrain_trigger"));
    OptionButton _layerOpt;
    OptionButton _replaceOpt;   // replace-mode source layer picker
    readonly HashSet<string> _mapPaths = new();
    List<string> _allPaths = new();
    string _placePath;
    GameObject _placeGo;
    float _placeYawOffset;   // R / Shift+R while an armed prefab follows the cursor
    // Placement ghost: a translucent preview of the armed prefab that follows the cursor (terrain-snapped,
    // yaw = current view yaw + _placeYawOffset) so the user sees footprint/orientation before clicking. Rebuilt on BeginPlace.
    Node3D _ghostNode; StandardMaterial3D _ghostMat;

    // Copy/paste clipboard: the copied prefab's path + resolved GameObject + yaw + scale, so
    // Ctrl+V can stamp independent copies anywhere (paste-at-cursor), not just beside the source.
    string _clipPath;
    GameObject _clipGo;
    float _clipYaw;
    Vector3 _clipScale = Vector3.One;
    // Multi-selection group clipboard (copies a whole selection and pastes the group with
    // relative offsets preserved). Offsets are relative to the group centroid, in world axes.
    class ClipMember { public string Path; public GameObject Go; public Vector3 Offset; public float Yaw; public Vector3 Scale; public Basis Basis; }
    readonly List<ClipMember> _clipGroup = new();

    // Prefab scatter brush : stamps N copies of the browser-armed prefab
    // (_placeGo/_placePath) in a uniform disc of radius _scatterRadius, random yaw + random scale in [min,max],
    // each terrain-snapped. One batched ScatterOp per stamp = one undo. Mirrors PrefabBrushItemData (min/maxScale, randomRotation).
    bool _scatterMode;
    float _scatterRadius = 30f;
    int _scatterCount = 20;
    float _scatterMinScale = 0.8f, _scatterMaxScale = 1.2f;
    bool _scatterRandYaw = true;
    readonly System.Random _rng = new(12345);

    // Prefab Brush: a LIST of brush items,
    // each = a prefab path + random scale range [MinScale,MaxScale] + per-axis random-rotation flags (RotX/Y/Z),
    // stamped CONTINUOUSLY along a drag path at _brushSpacing intervals (vs Scatter's one-burst-per-click single
    // prefab). One batched ScatterOp per stroke = one undo. PrefabBrushItemData{prefabName,min/maxScale,randomRotationX/Y/Z}.
    class BrushItem { public string Path; public float MinScale = 1f, MaxScale = 1f; public bool RotX, RotY, RotZ; public float Weight = 1f, YawMin, YawMax = 360f, Tilt = 10f, OffsetY, Spacing; public bool Align, Enabled = true; }   // PrefabBrush.cs
    readonly List<BrushItem> _brushItems = new();
    bool _brushMode;
    float _brushSpacing = 4f;
    Vector2 _brushLast; bool _brushHasLast; bool _brushing;
    readonly List<Inst> _brushStroke = new();
    readonly System.Random _brushRng = new(90210);
    PanelContainer _brushPanel; Label _brushCountLabel;
    int _brushEditIx = -1; bool _brushLoading;

    // Duplicate remover: deletes prefabs that exactly overlap
    // another (same full path + position + rotation + scale), keeping the first. Exact comparison uses
    // Mathf.Approximately (~1e-6 ≈ exact); we quantize the global transform to 3 decimals.
    PanelContainer _dupPanel; Label _dupLabel;

    // Procedural region fill : grid of _fillSpacing over a two-click
    // rectangle; each cell kept only if terrain height in [_fillMinH,_fillMaxH] and slope <= _fillMaxSlope and it
    // survives dithering (random skip prob _fillDither); random yaw + scale. Produces normal PrefabData (compatible).
    bool _fillMode; bool _fillPending; Vector3 _fillA;
    // Wire / stretch tool: two terrain clicks place wire_prefab stretched to span them.
    bool _wireMode; Vector3 _wireA; bool _wireASet; GameObject _wireGo; string _wirePath; MeshInstance3D _wireMarker;
    // Text generator: type a string → a row of military-tunnel signage glyph prefabs.
    PanelContainer _textPanel; LineEdit _textInput;
    // Map Statistics panel: read-only overview of the loaded map (terrain/prefabs/paths/entities/water/undo).
    PanelContainer _statsPanel; RichTextLabel _statsLabel;
    // Go-To-Coordinate dialog: fly the camera to a Unity-space (X,Z) point at terrain height.
    PanelContainer _gotoPanel; SpinBox _gotoX, _gotoZ;
    // Auto-Texture Terrain: paint splat layers from height + slope.
    PanelContainer _autotexPanel; SpinBox _atSnowLine, _atSnowRamp, _atRadius, _atSmoothRadius, _atSmoothIter; CheckButton _atOnlyEmpty;
    // Auto-texture BRUSH: paint the height/slope model under the cursor like a terrain brush (one undoable stroke).
    bool _autoTexMode; bool _autoTexPainting; Dictionary<int, byte> _autoTexTouched; Dictionary<int, byte> _autoTexOld;
    // Bulk transform panel: apply a numeric Δposition / Δyaw / scale factor to the whole selection.
    PanelContainer _bulkPanel; LineEdit _bulkDX, _bulkDY, _bulkDZ, _bulkYaw, _bulkScale;
    PanelContainer _groupPanel; LineEdit _groupName;
    // Replace-prefabs panel: replace selected / all-of-type with the armed prefab + optional offsets.
    PanelContainer _replacePanel; Label _replaceTargetLabel; CheckButton _replaceAllChk;
    LineEdit _repPos, _repRot, _repScl;
    // Selection tools panel: pattern select / invert / all / none (composes with the bulk tools).
    PanelContainer _selToolsPanel; LineEdit _selPattern; Label _selCountLabel;
    SpinBox _selNearX, _selNearZ, _selNearR, _selSnowLine, _selSlopeDeg; OptionButton _selTerrainMode;
    SpinBox _alignScale, _alignGrid;
    float _fillSpacing = 15f; float _fillDither = 0.35f;
    float _fillMinH = 1f, _fillMaxH = 200f, _fillMaxSlope = 40f;
    int _fillMaxCount = 3000;
    // Noise decor fill (PlaceDecorWhiteNoise/PlaceDecorValueNoise port): random scatter, count = density * area(m²) * 1e-6;
    // ValueNoise accepts if (offset + fBm(seedX+x, seedZ+z)) * gate² >= rand; WhiteNoise accepts if gate² >= rand (gate=height/slope pass).
    int _fillAlgo;   // 0=Uniform(grid+dither) 1=WhiteNoise 2=ValueNoise
    float _fillDensity = 500f;   // objects per million m² (Rust ObjectDensity)
    int _fillOctaves = 2; float _fillFreq = 0.5f, _fillAmp = 1f, _fillOffset = 0f;
    static readonly string[] FillAlgoNames = { "Uniform", "WhiteNoise", "ValueNoise" };

    // custom prefab library: save selection -> .prefab brush file (PrefabSerialization:
    // uint version + lz4net-framed protobuf, member 3 = List<PrefabData> relative to group origin) -> place group
    List<PrefabData> _customGroup; string _customGroupFile; bool _customMode;
    PrefabBrushFile _customBrushFile;   // full loaded brush (terrain fields; _customGroup aliases .prefabs)
    FileDialog _loadPrefabDlg;
    // Custom prefab .prefab brush files: dev path in the editor, "customprefabs" next to the exe when exported.
    static string CustomPrefabDir => OS.HasFeature("editor")
        ? WP("customprefabs")
        : System.IO.Path.Combine(ExeDir, "customprefabs");


    float SampleTerrain(float x, float z)
    {
        if (_terrH == null) return 0f;
        // the ground as the game has it; _terrH (the drawn mesh) holds only every 4th height, up to 1.5 m off on slopes
        if (_heightRaw != null && _heightRes >= 2 && _heightRaw.Length == _heightRes * _heightRes) return HeightBilinear(x, z);
        int gj = (int)((x + _terrHalf) / _terrScale + 0.5f);
        int gi = (int)((z + _terrHalf) / _terrScale + 0.5f);
        if (gi < 0) gi = 0; if (gi >= _terrSamples) gi = _terrSamples - 1;
        if (gj < 0) gj = 0; if (gj >= _terrSamples) gj = _terrSamples - 1;
        return _terrH[gi * _terrSamples + gj];
    }

    // --- Terrain row-axis orientation (round 82 N-S flip fix) -------------------------------------
    // Rust stores terrain blobs (height/splat/biome/alpha/topology) with ROW 0 = +Z. In our Godot
    // convention north = -Z and every sampler/mesh treats row 0 as Godot Z = -half, so a freshly
    // loaded blob is N-S mirrored relative to the monuments (which sit at Godot Z = +unityZ). The
    // DebugOrientation probe confirmed this (mirrored sampling matched monument Y 1788 vs 1212).
    // Fix: reverse the row order of every terrain blob at .map LOAD so the data lines up with the
    // monuments; SaveTo reverses back on write so the on-disk format stays Rust-correct. Only the
    // .map load path reverses — new maps / WC import / heightmap-PNG import already produce the
    // internal orientation (row 0 = Godot Z = -half) and are self-consistent with the mesh.
    static void ReverseRowsInPlace<T>(T[] a, int res, int planes)
    {
        if (a == null || res < 2) return;
        int plane = res * res;
        for (int p = 0; p < planes; p++)
        {
            int off = p * plane;
            for (int r = 0; r < res / 2; r++)
            {
                int r2 = res - 1 - r;
                for (int c = 0; c < res; c++)
                {
                    int i = off + r * res + c, j = off + r2 * res + c;
                    (a[i], a[j]) = (a[j], a[i]);
                }
            }
        }
    }
    static T[] ReversedRows<T>(T[] src, int res, int planes)
    {
        if (src == null) return null;
        var a = (T[])src.Clone();
        ReverseRowsInPlace(a, res, planes);
        return a;
    }
    // topology blob is a single plane of int32 (4-byte) cells stored as byte[]; ReverseRowsInPlace<byte>
    // would swap individual BYTES and corrupt each int, so reverse whole 4-byte cells instead.
    static void ReverseRowsInPlace4(byte[] a, int res)
    {
        if (a == null || res < 2) return;
        for (int r = 0; r < res / 2; r++)
        {
            int r2 = res - 1 - r;
            for (int c = 0; c < res; c++)
            {
                int i = (r * res + c) * 4, j = (r2 * res + c) * 4;
                for (int b = 0; b < 4; b++) (a[i + b], a[j + b]) = (a[j + b], a[i + b]);
            }
        }
    }
    static byte[] ReversedRows4(byte[] src, int res)
    {
        if (src == null) return null;
        var a = (byte[])src.Clone();
        ReverseRowsInPlace4(a, res);
        return a;
    }
    // Generalised byte[] row-reverse with a cell size (1=byte layers splat/biome/alpha, 2=int16 height,
    // 4=int32 topology) and a plane count. Used by the .redata data-IO path to convert between our runtime
    // (row-reversed) frame and Unity-orientation .redata files (raw terrain
    // array = the .map blob orientation). Row-reverse is its own inverse, so the same call converts both ways.
    static void ReverseRowsCellsInPlace(byte[] a, int res, int planes, int cell)
    {
        if (a == null || res < 2) return;
        int plane = res * res * cell;
        for (int p = 0; p < planes; p++)
        {
            int off = p * plane;
            for (int r = 0; r < res / 2; r++)
            {
                int r2 = res - 1 - r;
                for (int c = 0; c < res; c++)
                {
                    int i = off + (r * res + c) * cell, j = off + (r2 * res + c) * cell;
                    for (int b = 0; b < cell; b++) (a[i + b], a[j + b]) = (a[j + b], a[i + b]);
                }
            }
        }
    }
    // negate-Z frame: terrain blobs are COLUMN-reversed at load (col 0 <-> res-1) and back at save.
    // (In the negate-X frame the fix was row-reverse; switching the world conversion to negate-Z is a
    //  180° Y-rotation = reverse rows AND cols, so net vs the raw blob it is column-reverse only.)
    static void ReverseColsInPlace<T>(T[] a, int res, int planes)
    {
        if (a == null || res < 2) return;
        int plane = res * res;
        for (int p = 0; p < planes; p++)
        {
            int off = p * plane;
            for (int r = 0; r < res; r++)
            {
                int ro = off + r * res;
                for (int c = 0; c < res / 2; c++)
                {
                    int c2 = res - 1 - c;
                    int i = ro + c, j = ro + c2;
                    (a[i], a[j]) = (a[j], a[i]);
                }
            }
        }
    }
    static T[] ReversedCols<T>(T[] src, int res, int planes)
    {
        if (src == null) return null;
        var a = (T[])src.Clone();
        ReverseColsInPlace(a, res, planes);
        return a;
    }

    public override void _Ready()
    {
        if (GpuProbeQuit()) return;   // GpuChoice.cs: the hidden copy that lists the graphics cards
        if (CliStart()) return;   // CommandLine.cs: command-line job mode (--job / --schema / --help …)
        if (ReshadeGuard()) return;   // ReshadeGuard.cs: restart without the ReShade Vulkan layer
        PlatformInit();
        FdHook();   // FileDialogMemory.cs: every file dialog remembers its settings
        ApplyUiTheme();   // UiThemeAndWindows.cs: visible unticked check boxes
        // Exported exe has no console; capture any crash to a file next to the binary so a
        // remote machine can send it back for diagnosis.
        try
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                WriteCrashLog("UnhandledException", e.ExceptionObject as Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            { try { if (LogFilePath != null) File.AppendAllText(LogFilePath, $"[{System.DateTime.Now:yyyy-MM-dd HH:mm:ss}] process exit (clean)\n"); } catch { } };
        }
        catch { }
        // Mirror all engine output to a rolling log so a failure on a machine without a console
        // is still visible. Prefer the path BootLogger already opened (exe dir, falling back to
        // %TEMP% when the exe dir is read-only, e.g. Program Files).
        try
        {
            string log = null;
            try { log = GetNodeOrNull("/root/BootLogger")?.Get("LogPath").AsString(); } catch { }
            if (string.IsNullOrEmpty(log))
                log = System.IO.Path.Combine(ExeDir, "rustbuild.log");
            OS.AddLogger(new FileLogger(log));
            LogFilePath = log;
            var (avail, total) = Win32Native.PhysicalMemory();
            GD.Print($"[log] === RustBuild start {System.DateTime.Now:yyyy-MM-dd HH:mm:ss} | base='{AppContext.BaseDirectory}' | log='{log}' | RAM avail={avail / 1073741824.0:F1}GB/{total / 1073741824.0:F1}GB ===");
        }
        catch { }
        // GodotSharp's _Ready is void; run the async boot fire-and-forget. GodotSharp installs a
        // SynchronizationContext that posts continuations back to the main thread, so all awaits
        // below (loading-screen pumps, terrain gen) still execute on the game thread.
        // Set the OS window icon explicitly (title bar + taskbar). config/icon only covers the
        // editor; exported builds need this or they show the default Godot icon.
        // IMPORTANT: DisplayServer.SetIcon takes ONE Image and derives all sizes from it — a
        // 48px source yields blurry 16/32 title-bar/taskbar icons. Downscale the 256px master
        // to 128px (still crisp when scaled down to 16) and hand that single image over.
        try
        {
            var win = GetWindow();
            if (win != null) win.Title = AppTitle;   // UiThemeAndWindows.cs: "Rust Build 0.1"
            var icon = GD.Load<Godot.Texture2D>("res://favicon_src.png")?.GetImage();
            if (icon != null)
            {
                if (icon.GetWidth() > 128 || icon.GetHeight() > 128)
                    icon.Resize(128, 128, Image.Interpolation.Lanczos);
                DisplayServer.SetIcon(icon);
            }
        }
        catch { }
        // Dark title bar + native fullscreen button (Windows). DWMWA_CAPTION_COLOR=35 accepts a
        // COLORREF 0x00BBGGRR; DWMWA_BUTTON_COLOR=34 tints the min/max/close glyphs.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                IntPtr hwnd = (IntPtr)DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, GetWindow().GetWindowId());   // was the window ID: never applied
                int caption = (0x21 << 16) | (0x1F << 8) | 0x1D; // #1D1F21 — editor dark grey
                int text = (0xD8 << 16) | (0xD8 << 8) | 0xD8;    // light title text
                Win32Native.DwmSetWindowCaptionColors(hwnd, caption, text);
            }
            catch (Exception ex) { GD.Print($"[win] dark title bar not applied: {ex.Message}"); }
        }
        else DarkTitleBar(GetWindow());   // TitleBarDark.cs: Linux / X11 dark title bar hints
        if (DrvGuardBoot()) return;   // DriverGuard.cs: rendering driver fallback after a crash
        CrashMarkBoot();   // CrashDetection.cs: marker of this run; the last run's crash asks for another graphics engine
        if (GpuBootRelaunch()) return;   // GpuChoice.cs: the graphics card chosen in Preferences (restart with --gpu-index)
        _ = TexCheckBootAsync();   // TexCheck.cs: do plain textures reach the graphics card undamaged with this rendering driver?
        _ = ReadyAsync();
    }

    // Boot failure dialog: the exported exe has no console, so a fatal boot exception would close
    // the window with no visible reason. Show an AcceptDialog (with the error text) instead.
    void ShowBootError(string where, string detail)
    {
        if (Cli.Active) { _cliBootError = $"{where} {detail}"; return; }   // CommandLine.cs: no dialog in command-line mode
        try
        {
            var dlg = new AcceptDialog
            {
                Title = "RustBuild failed to start",
                DialogText = $"{where}\n\n{detail}\n\nDetails were written to rustbuild.log / rustbuild_crash.log next to the exe.",
                OkButtonText = "Quit",
            };
            dlg.Confirmed += () => GetTree().Quit();
            dlg.VisibilityChanged += () => { if (!dlg.Visible) GetTree().Quit(); };
            AddChild(dlg);
            dlg.PopupCentered();
        }
        catch { GetTree().Quit(); }
    }

    // Windows DWM interop for the dark title bar (DWMWA_CAPTION_COLOR / DWMWA_TEXT_COLOR).
    // DwmSetWindowAttribute takes a pointer to the attribute VALUE (not a handle), so the
    // COLORREFs are pinned as int fields and passed by address.
    static string LogFilePath; // set in _Ready once the FileLogger path is chosen
    static class Win32Native
    {
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_CAPTION_COLOR = 35;
        const int DWMWA_TEXT_COLOR = 36;

        public static void DwmSetWindowCaptionColors(IntPtr hwnd, int caption, int text)
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
        }

        // GlobalMemoryStatusEx — used to log physical RAM at boot. On small machines the map
        // load can be OOM-killed by Windows with no dialog; the boot log then shows where.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MEMORYSTATUSEX { public int dwLength; public uint dwMemoryLoad; public ulong ullTotalPhys; public ulong ullAvailPhys; public ulong ullTotalPageFile; public ulong ullAvailPageFile; public ulong ullTotalVirtual; public ulong ullAvailVirtual; public ulong ullAvailExtendedVirtual; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public static (ulong avail, ulong total) PhysicalMemory()
        {
            try
            {
                var m = new MEMORYSTATUSEX { dwLength = System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref m)) return (m.ullAvailPhys, m.ullTotalPhys);
            }
            catch { }
            return PlatformMemory();
        }

        // Free physical RAM and what Windows can still commit (RAM + page file − everything committed, video memory of an
        // integrated GPU included). When the commit room is gone every program's allocations fail and the PC locks up:
        // LowMemGuard.cs stops a map load / demo before that. Other systems: free RAM only (commit = no limit known).
        public static (ulong avail, ulong commitFree) MemoryRoom()
        {
            try
            {
                var m = new MEMORYSTATUSEX { dwLength = System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref m)) return (m.ullAvailPhys, m.ullAvailPageFile);
            }
            catch { }
            var p = PlatformMemory();
            return (p.total == 0 ? ulong.MaxValue : p.avail, ulong.MaxValue);
        }
    }

    // Writes GD.Print/GD.PrintErr output to a file next to the exe (in addition to the console).
    // Godot 4.7 C# Logger virtuals (reflected from GodotSharp 4.7.2):
    //   _LogMessage(string message, bool error) / _LogError(function,file,line,code,rationale,editorNotify,errorType,backtraces)
    sealed partial class FileLogger : Godot.Logger
    {
        private readonly System.IO.StreamWriter _w;
        public FileLogger(string path)
        {
            try { _w = new System.IO.StreamWriter(path, true) { AutoFlush = true }; } catch { }
        }
        public override void _LogMessage(string message, bool error)
        {
            try { _w?.WriteLine((error ? "[err] " : "") + message); } catch { }
            base._LogMessage(message, error);
        }
        public override void _LogError(string function, string file, int line, string code, string rationale, bool editorNotify, int errorType, Godot.Collections.Array<Godot.ScriptBacktrace> scriptBacktraces)
        {
            if (VramLogError(code, rationale, file)) return;   // Vram.cs: out-of-video-memory error floods are counted, not written
            try { _w?.WriteLine($"[err] {code} @ {file}:{line} — {rationale}"); } catch { }
            base._LogError(function, file, line, code, rationale, editorNotify, errorType, scriptBacktraces);
        }
    }

    async Task ReadyAsync()
    {
        try
        {
            await ReadyInner();
        }
        catch (System.Exception ex)
        {
            WriteCrashLog("_Ready", ex);
            GD.PrintErr("[boot] FATAL: " + ex);
            ShowBootError("RustBuild failed during startup.", ex.ToString());
        }
    }

    // Last-resort guard: an uncaught exception in any fire-and-forget task (_ = Foo(); elsewhere)
    // would otherwise be swallowed silently — log it and surface it in a dialog.
    void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        GD.PrintErr("[boot] unobserved task exception: " + e.Exception);
        e.SetObserved();
        CallDeferred(nameof(ShowTaskError), "RustBuild hit an unhandled error.",   // CoopJoinMemory.cs: after the start a message only (it used to quit)
            (e.Exception?.GetBaseException()?.ToString() ?? e.Exception?.ToString() ?? "unknown"));
    }

    static void WriteCrashLog(string where, System.Exception ex)
    {
        try
        {
            string line = $"[{System.DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}: {ex}\n\n";
            File.AppendAllText(System.IO.Path.Combine(ExeDir, "rustbuild_crash.log"), line);
            File.AppendAllText(System.IO.Path.Combine(UserDataDir, "rustbuild_crash.log"), line);
        }
        catch { }
    }

    async Task ReadyInner()
    {
        ConsoleInit();   // Console.cs: log capture + notices
        debugMat = new StandardMaterial3D { AlbedoColor = new Color(0.85f, 0.85f, 0.82f) };
        world = new Node3D { Name = "World" };
        AddChild(world);
        LoadPrefs();
        ApplyPrefs(); // UI scale applies immediately (camera not yet created — null-guarded inside)
        // Show the loading overlay BEFORE anything that can take a long time or throw, so a
        // failure is visible (with its error text) instead of the window just closing.
        EnsureLoadingOverlay();
        ShowLoading("Starting…");
        PerfBootPrefetch();   // PerfLoad.cs: bundle scan + GameObject index on a worker while the splash plays
        if (!Cli.Active) await PlayStartSplash();   // animated splash continuing the boot splash (SplashScreen.cs)
        if (!ResolveClientRoot(out string reason))
        {
            if (Cli.Active) { _cliBootError = $"Rust client folder not found ({reason}); pass --client <folder>"; return; }   // CommandLine.cs
            GD.Print($"[boot] client folder not usable ({reason}) — opening folder picker");
            StartClientPicker();
            return;
        }
        try
        {
            await Boot();
            if (!Cli.Active) McpAutoStart();   // Mcp.cs: AI assistant connection (when enabled in Preferences)
            if (!Cli.Active) RcAutoStart();   // RemoteControl.cs: Remote Control web server (when enabled in Preferences)
        }
        catch (System.Exception ex)
        {
            WriteCrashLog("Boot", ex);
            GD.PrintErr("[boot] FATAL: " + ex);
            ShowBootError("RustBuild failed while loading assets.", ex.ToString());
        }
    }

    bool ResolveClientRoot(out string reason)
    {
        if (CliClientOverride != null) { ClientRoot = CliClientOverride; reason = ""; return true; }   // CommandLine.cs: --client
        // exe dropped into a Rust client folder (next to Bundles\ or data\content\): use that install, no folder prompt
        if (OS.HasFeature("template") && ClientLayout.IsClientRoot(ExeDir) && !ClientPicked()) { ClientRoot = ExeDir; reason = ""; GD.Print($"[client] using the Rust install the exe sits in: {ExeDir}"); return true; }
        try
        {
            var cf = new ConfigFile();
            if (cf.Load(ClientCfgPath) == Error.Ok && cf.HasSectionKey("client", "path"))
            {
                var p = cf.GetValue("client", "path").AsString();
                if (!string.IsNullOrWhiteSpace(p)) ClientRoot = p;
            }
        }
        catch { /* first run: no cfg */ }
        if (ClientLayout.IsClientRoot(ClientRoot)) { reason = ""; return true; }
        if (DefaultClientRoot != "" && ClientLayout.IsClientRoot(DefaultClientRoot)) { ClientRoot = DefaultClientRoot; reason = ""; return true; }
        if (PlatformClientRoot() is string pcr) { ClientRoot = pcr; reason = ""; return true; }
        reason = $"{ClientLayout.MissingHint} under '{ClientRoot}'";
        return false;
    }

    // picked: chosen with Set Client Folder (ClientSwitch.cs), so it also wins over the install the exe sits in.
    bool SaveClientRoot(bool picked = false)
    {
        try
        {
            var cf = new ConfigFile();
            cf.Load(ClientCfgPath); // merge with existing sections if present
            cf.SetValue("client", "path", ClientRoot);
            if (picked) cf.SetValue("client", "picked", true);
            return cf.Save(ClientCfgPath) == Error.Ok;
        }
        catch (Exception ex) { GD.Print($"[boot] could not save client cfg: {ex.Message}"); return false; }
    }

    static bool ClientPicked()
    {
        var cf = new ConfigFile();
        return cf.Load(ClientCfgPath) == Error.Ok && cf.GetValue("client", "picked", false).AsBool() && ClientLayout.IsClientRoot(cf.GetValue("client", "path", "").AsString());
    }

    FileDialog _clientDlg;
    void StartClientPicker()
    {
        _clientDlg = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir,
            Title = "Select the Rust client folder (the one containing Bundles\\ or data\\content\\)",
            OkButtonText = "Use this folder",
        };
        _clientDlg.DirSelected += OnClientFolderChosen;
        _clientDlg.FileSelected += OnClientFolderChosen;
        AddChild(_clientDlg);
        _clientDlg.PopupCenteredRatio(0.7f);
    }

    void OnClientFolderChosen(string folder)
    {
        if (!ClientLayout.IsClientRoot(folder))
        {
            GD.Print($"[boot] '{folder}' contains no Bundles\\ or data\\content\\ — choose again");
            _clientDlg.PopupCenteredRatio(0.7f);
            return;
        }
        ClientRoot = folder;
        SaveClientRoot();
        GD.Print($"[boot] client folder = {folder} (saved to {ClientCfgPath})");
        _ = Boot();
    }

    async Task Boot()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ferrite = ClientLayout.IsFerrite(ClientRoot);   // ClientLayout.cs: Rust switched from Unity to the Ferrite engine
        string bootText = ferrite ? "Loading Ferrite content packs…" : "Loading Unity asset bundles…";
        ShowLoading(bootText);
        ClientBadgeRefresh();   // ClientBadge.cs: which client it reads from, as a logo
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] loading bundles from {ClientLayout.ContentDir(ClientRoot)} ...");
        await Pump(0.05f, bootText);
        if (ferrite)
        {
            // A Ferrite install keeps its content in data\content\*.fpack (the new engine's packs), not Bundles\*.bundle.
            // FerriteAssets.cs reads the packs (libs/FerriteContent) and converts cooked prefabs to Godot nodes.
            await PerfBootBundlesAsync();   // PerfLoad.cs: consume the (proto-only) prefetch started under the splash
            if (!FerriteReady && !FerriteOpenStore())   // (normally opened by the prefetch)
                GD.PrintErr($"[boot] Ferrite client detected ({ClientLayout.ContentDir(ClientRoot)}) but its content packs could not be read");
        }
        else if (!await PerfBootBundlesAsync()) try   // PerfLoad.cs: started under the splash
        {
            bundles.LoadBundleDirectory(ClientLayout.ContentDir(ClientRoot));
        }
        catch (System.Exception ex)
        {
            // A corrupt/unreadable bundle must not kill the editor — boot with whatever loaded.
            GD.PrintErr($"[boot] bundle scan failed: {ex}");
        }
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] bundles: files={bundles.FileCount} containerAssets={bundles.AssetCount} RAM avail={Win32Native.PhysicalMemory().avail / 1073741824.0:F1}GB");
        await Pump(0.16f, "Indexing game objects…");
        if (!_bootPrefetched) bundles.BuildGameObjectNameIndex();
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] GO name index built");

        // String pool: the game's own id<->path table from the bundles (current with client updates);
        // ferrite clients: the same table from the packs' StringPool (same id space as the Unity pool);
        // fallback to a stringpool.txt file (next to exe / client root / dev path / user://).
        await Pump(0.26f, "Loading string pool…");
        if (ferrite && FerriteReady) pool = FerriteLoadPool();
        if (pool == null || pool.Count == 0) pool = LoadOrGenerateStringPool();
        if (pool == null || pool.Count == 0)
        {
            string[] cands =
            {
                EmbeddedFile("stringpool.txt"),
                System.IO.Path.Combine(ExeDir, "stringpool.txt"),
                System.IO.Path.Combine(ClientRoot, "stringpool.txt"),
                StringPoolFile,
                UserDataDir + "/stringpool.txt",
            };
            pool = null;
            foreach (var c in cands)
                if (c != null && File.Exists(c)) { try { pool = new StringPool(c); GD.Print($"[pool] file fallback: {c}"); break; } catch { } }
            pool ??= new StringPool();
        }
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] string pool: {pool.Count} strings{(ferrite && FerriteReady ? " (ferrite)" : "")}");
        if (ferrite && FerriteReady)
        {
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_FERRITE_SMOKE") is string smoke && smoke.Trim() != "")
                FerriteSmokeTest(smoke);   // FerriteAssets.cs: dev-only end-to-end prefab build check
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_OPEN_MAP") is string openMap && openMap.Trim() != "" && File.Exists(openMap.Trim()))
                FerriteOpenMapSmoke(openMap.Trim());   // dev-only: load a .map through the normal build path
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_GRID_SMOKE") is string gridSmoke && gridSmoke.Trim() != "")
                FerriteGridSmoke(gridSmoke);   // FerriteAssets.cs: dev-only — run the prefab test grid synchronously
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_BLOCK_SMOKE") is string blockSmoke && blockSmoke.Trim() != "")
                FerriteBlockSmoke(blockSmoke);   // FerriteAssets.cs: dev-only — block grade/skin parity check
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_FX_SMOKE") is string fxSmoke && fxSmoke.Trim() != "")
                FerriteFxSmoke(fxSmoke);   // FerriteFx.cs: dev-only — sound/biome-visuals/play-tag hook check
            if (System.Environment.GetEnvironmentVariable("RUSTBUILD_WG_SMOKE") == "1")
                FerriteWgSmoke();   // FerritePrefabSource.cs: dev-only — ferrite IPrefabSource check
        }
        InitServerData();   // spawner table from the server files (cached; rebuilt in the background when they change)

        // Load the deprecated-id → current-id substitution table.
        foreach (var c in new[] {
            EmbeddedFile("idremap.txt"),
            System.IO.Path.Combine(ExeDir, "idremap.txt"),
            System.IO.Path.Combine(ClientRoot, "idremap.txt"),
            IdRemapFile,
            UserDataDir + "/idremap.txt" })
        {
            if (c == null || !File.Exists(c)) continue;
            try
            {
                foreach (var line in File.ReadAllLines(c))
                {
                    var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && uint.TryParse(parts[0], out var oldId) && uint.TryParse(parts[1], out var newId))
                        _idRemap[oldId] = newId;
                }
                GD.Print($"[idremap] loaded {_idRemap.Count} substitutions from {c}");
                break;
            }
            catch (Exception ex) { GD.Print($"[idremap] load failed {c}: {ex.Message}"); }
        }

        UpdatePrefabIdHistory();   // record every prefab id seen; queue a notice for removed / re-pathed ids (CompareBundles.cs)

        // Never auto-open a map at startup (a corrupt last map must not be able to break boot). Build a small
        // blank placeholder world for the editor to sit on and let the start screen choose New / Open.
        MapFile = "";
        await Pump(0.34f, "Preparing editor…");
        await BuildWorldAsync(MakeEmptyWorld(2048, 20f), true, 0.36f, 0.92f);

        await Pump(0.94f, "Building interface…");
        SetupCameraLight();
        BuildBrowser();
        BuildToolbar();
        BuildGizmo();
        BuildMenuBar();
        BuildToolPanel();
        BuildInspector();
        BuildHierarchy();
        BuildVendingPanel();
        BuildLootPanel();
        BuildNpcPanel();
        BuildVehiclePanel();
        BuildIOPanel();
        BuildMergePanel();
        BuildResizePanel();
        BuildDataIoPanel();
        BuildPreferencesPanel();
        BuildKeysPanel();
        UiStartAndCameraInit();   // UiStartAndCamera.cs: inspector title/category, Nearby button, FPS label, Space/Ctrl camera
        CameraInputInit();   // CameraInput.cs / FindMenu.cs / LibraryView.cs: Find button, top bar auto-hide, library View as
        SockInit();   // PrefabSockets*.cs: socket file + socket nodes / joining
        if (!Cli.Active) RestoreOpenWindows();   // re-apply the window layout saved on last exit
        if (!Cli.Active) await GfxTuneBoot();   // GfxTune.cs: first start: detect the hardware, test scene, pick settings one step below
        await Pump(1f, "Ready");
        HideLoading();
        if (!Cli.Active) { ShowStartMenu(); UpdateCheckBoot(); }   // UpdateCheck.cs: background update check (once a day, Preferences ▸ General)
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] ready");
        PerfBootDone();   // PerfLoad.cs
        if (!Cli.Active) TexCheckReopen();   // TexCheck.cs: the map that was open when the rendering driver was switched
    }

    // ---- Loading screen ----------------------------------------------------------------
    void EnsureLoadingOverlay()
    {
        if (_loadLayer != null) return;
        _loadLayer = new CanvasLayer { Name = "Loading", Layer = 10 };
        AddChild(_loadLayer);
        var bg = new ColorRect { Color = new Color(0.05f, 0.06f, 0.08f, 1f) };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _loadLayer.AddChild(bg);
        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _loadLayer.AddChild(center);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(800, 0) };
        center.AddChild(panel);
        var vb = new VBoxContainer { CustomMinimumSize = new Vector2(760, 0) };
        vb.AddThemeConstantOverride("separation", 12);
        panel.AddChild(vb);
        var title = new Label { Text = "RustBuild" };
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.AddThemeFontSizeOverride("font_size", 24);
        vb.AddChild(title);
        _loadLabel = new Label { Text = "Loading…" };
        _loadLabel.HorizontalAlignment = HorizontalAlignment.Center; _loadLabel.ClipText = true; _loadLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _loadLabel.AddThemeFontSizeOverride("font_size", 14);
        vb.AddChild(_loadLabel);
        _loadBar = new ProgressBar { MinValue = 0, MaxValue = 100, Value = 0, ShowPercentage = false, CustomMinimumSize = new Vector2(760, 26) };
        vb.AddChild(_loadBar);
        _loadSub = new Label { Text = "" };
        _loadSub.HorizontalAlignment = HorizontalAlignment.Center;
        _loadSub.AutowrapMode = TextServer.AutowrapMode.Off; _loadSub.ClipText = true; _loadSub.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;   // one line: never jumps to two
        _loadSub.CustomMinimumSize = new Vector2(760, 0);
        _loadSub.Modulate = new Color(1, 1, 1, 0.55f);
        vb.AddChild(_loadSub);
        LoadingBackdrop(bg, center, title);   // LoadingArt.cs: splash art stays up behind the progress bar
        _loadLayer.Visible = false;
    }
    void ShowLoading(string t, string sub = null)
    {
        EnsureLoadingOverlay();
        _loadBar.Value = 0; _loadLabel.Text = t; _loadSub.Text = sub ?? "";
        _loadLayer.Visible = true;
    }
    void SetLoading(float frac, string t, string sub = null)
    {
        LoadForward(frac, t, sub);   // LoadAsync.cs: progress window while the map is already visible
        if (_loadLayer == null || !_loadLayer.Visible) return;
        if (frac >= 0f) _loadBar.Value = Mathf.Clamp(frac, 0f, 1f) * 100f;   // < 0: text only (prefab preparation)
        if (t != null) _loadLabel.Text = t;
        if (sub != null) _loadSub.Text = sub;
    }
    void HideLoading() { if (_loadLayer != null) _loadLayer.Visible = false; }

    // ---- Start screen ------------------------------------------------------------------
    // Shown at every launch (no map is auto-opened) and whenever a map fails to open.
    // New Map / Open Map / Recent maps; the editor underneath stays inert while it is up.
    CanvasLayer _startLayer; Label _startError; VBoxContainer _startRecent; Button _startBack;
    OptionButton _startSize; SpinBox _startHeight;
    bool StartMenuVisible => _startLayer != null && _startLayer.Visible;

    void EnsureStartMenu()
    {
        if (_startLayer != null) return;
        _startLayer = new CanvasLayer { Name = "StartScreen", Layer = 9, Visible = false };
        AddChild(_startLayer);
        var bg = new ColorRect { Color = new Color(0.07f, 0.08f, 0.10f, 1f), MouseFilter = Control.MouseFilterEnum.Stop };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _startLayer.AddChild(bg);
        if (StartScreenBuild()) return;   // StartScreen.cs: tile start screen (big buttons, keyboard, narrow layout)
        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _startLayer.AddChild(center);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(560, 0) };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.12f, 0.135f, 0.165f),
            BorderColor = new Color(0.3f, 0.36f, 0.45f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 24, ContentMarginRight = 24, ContentMarginTop = 20, ContentMarginBottom = 20,
        });
        center.AddChild(panel);
        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 12);
        panel.AddChild(vb);

        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", 14);
        try
        {
            var icon = GD.Load<Godot.Texture2D>("res://favicon_src.png");
            if (icon != null)
                head.AddChild(new TextureRect { Texture = icon, CustomMinimumSize = new Vector2(56, 56), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
        }
        catch { }
        var titles = new VBoxContainer();
        var title = new Label { Text = AppTitle };
        title.AddThemeFontSizeOverride("font_size", 28);
        titles.AddChild(title);
        var sub = new Label { Text = "Rust map editor", Modulate = new Color(1, 1, 1, 0.6f) };
        titles.AddChild(sub);
        head.AddChild(titles);
        vb.AddChild(head);

        _startError = new Label { Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(510, 0) };
        _startError.AddThemeColorOverride("font_color", new Color(1f, 0.45f, 0.4f));
        vb.AddChild(_startError);

        vb.AddChild(new HSeparator());
        vb.AddChild(SectionLabel("Create a new map"));
        var newRow = new HBoxContainer();
        newRow.AddThemeConstantOverride("separation", 8);
        newRow.AddChild(new Label { Text = "Size" });
        newRow.AddChild(MakeMapSizePicker(4096, out _startSizeGet, 120f));
        newRow.AddChild(new Label { Text = "Base height (m)" });
        _startHeight = new SpinBox { MinValue = -60, MaxValue = 300, Value = 20, Step = 1 };
        newRow.AddChild(_startHeight);
        var spacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        newRow.AddChild(spacer);
        var create = new Button { Text = "Create", CustomMinimumSize = new Vector2(110, 0) };
        create.Pressed += () => AskUnsaved("New map", () => MapRebuildUi("Creating new map…", () => NewMap(_startSizeGet(), (float)_startHeight.Value)));   // SelectionPerf.cs: overlay painted first
        newRow.AddChild(create);
        vb.AddChild(newRow);
        var procgen = new Button { Text = "New Procedural Map…", TooltipText = "Make a whole new map with Rust's own generator (size, seed and every setting)", CustomMinimumSize = new Vector2(0, 30) };
        procgen.Pressed += () => { HideStartMenu(); ShowGenPanel(); };
        vb.AddChild(procgen);

        vb.AddChild(new HSeparator());
        vb.AddChild(SectionLabel("Open an existing map"));
        var open = new Button { Text = "Open Map…", CustomMinimumSize = new Vector2(0, 34) };
        open.Pressed += OpenLoadDialog;
        vb.AddChild(open);
        vb.AddChild(SectionLabel("Recent maps"));
        _startRecent = new VBoxContainer();
        _startRecent.AddThemeConstantOverride("separation", 2);
        vb.AddChild(_startRecent);

        // Multiplayer entry point: join a running co-op session straight from
        // the start screen — the host's map replaces the blank one, so no local map is needed.
        vb.AddChild(new HSeparator());
        vb.AddChild(SectionLabel("Multiplayer"));
        var coopJoin = new Button { Text = "Connect to Co-op…", CustomMinimumSize = new Vector2(0, 34) };
        coopJoin.Pressed += () =>
        {
            HideStartMenu();
            ShowCoopPanel(1);
            // Set the flag only AFTER the panel is up: BuildCoopPanel ends with a
            // Visible=false pass, which would otherwise trip the return-to-start hook at once.
            _coopFromStart = true;
        };
        vb.AddChild(coopJoin);
        vb.AddChild(RelayStartButton());   // RelayUi.cs: Relay Server (admin)

        vb.AddChild(new HSeparator());
        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 8);
        var client = new Button { Text = "Set Client Folder…", CustomMinimumSize = new Vector2(StartFootW, 0) };
        client.Pressed += OpenSetClientDialog;
        foot.AddChild(client);
        StartSettingsButton(foot);   // FastQuit.cs: Settings… (Preferences above the start screen)
        foot.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _startBack = new Button { Text = "Back to Map", CustomMinimumSize = new Vector2(120, 0) };
        _startBack.Pressed += HideStartMenu;
        foot.AddChild(_startBack);
        var quit = new Button { Text = "Quit", CustomMinimumSize = new Vector2(90, 0) };
        quit.Pressed += () => AskThenQuit("start screen");   // FastQuit.cs
        foot.AddChild(quit);
        vb.AddChild(foot);
    }

    static Label SectionLabel(string t)
    {
        var l = new Label { Text = t };
        l.AddThemeColorOverride("font_color", new Color(0.7f, 0.82f, 1f));
        return l;
    }

    void RebuildStartRecent()
    {
        if (_startRecent == null) return;
        foreach (var c in _startRecent.GetChildren()) c.QueueFree();
        int shown = 0;
        foreach (var p in _recentMaps)
        {
            if (!File.Exists(p)) continue;
            string path = p;
            var b = new Button
            {
                Text = System.IO.Path.GetFileNameWithoutExtension(path),
                TooltipText = path,
                Flat = true,
                Alignment = HorizontalAlignment.Left,
                ClipText = true,
                CustomMinimumSize = new Vector2(510, 0),
            };
            b.Pressed += () => StartRecentClick(b, path);   // first click selects, second opens (UiStartAndCamera.cs)
            _startRecent.AddChild(b);
            if (++shown >= 8) break;
        }
        if (shown == 0)
            _startRecent.AddChild(new Label { Text = "(none yet)", Modulate = new Color(1, 1, 1, 0.45f) });
    }

    void ShowStartMenu(string error = null)
    {
        EnsureStartMenu();
        _startError.Text = error ?? "";
        _startError.Visible = !string.IsNullOrEmpty(error);
        RebuildStartRecent();
        _startBack.Visible = !string.IsNullOrEmpty(MapFile);
        _captured = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        _startLayer.Visible = true;
    }

    void HideStartMenu() { if (_startLayer != null) _startLayer.Visible = false; }
    // Update the bar and yield one frame so it actually repaints (the heavy stages run on the main thread).
    async Task Pump(float frac, string t, string sub = null)
    {
        SetLoading(frac, t, sub);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        LoadCheckCancel();   // MapLoadingView.cs: Cancel during a map load
    }

    // Wrap a docked PanelContainer as a free-floating panel: a title bar (drag handle +
    // close button) is inserted ABOVE the panel's existing content, inside the panel
    // itself — so every existing `_xxxPanel.Visible` toggle keeps working unchanged and
    // the panel stays a child of the UI CanvasLayer (renders over the 3D viewport).
    // Drag the title bar to move; pressing it raises the panel above its siblings.
    // Returns the panel root (same object — set .Visible on it).
    Control MakeFloating(PanelContainer panel, string title, int w, int h)
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        // Lift the panel's current content into a VBox under a new title bar.
        var kids = new List<Node>(panel.GetChildCount());
        foreach (var c in panel.GetChildren()) kids.Add(c);
        var vbox = new VBoxContainer { Name = "FloatRoot" };
        vbox.AddThemeConstantOverride("separation", 2);
        var bar = new PanelContainer { Name = "TitleBar" };
        var barSb = new StyleBoxFlat
        {
            BgColor = new Color(0.125f, 0.14f, 0.17f),
            BorderWidthBottom = 1,
            BorderColor = new Color(0.26f, 0.3f, 0.37f),
            ContentMarginLeft = 12, ContentMarginRight = 6, ContentMarginTop = 4, ContentMarginBottom = 4,
            CornerRadiusTopLeft = 9, CornerRadiusTopRight = 9, AntiAliasing = true,
        };
        bar.AddThemeStyleboxOverride("panel", barSb);
        // title | window's own controls (TitleExtras) | the window buttons ? – ✕ always together at the right (TitleButtons)
        var hb = new HBoxContainer();
        hb.AddThemeConstantOverride("separation", 8);
        var lbl = new Label { Text = title, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center };
        lbl.AddThemeFontSizeOverride("font_size", 13);
        lbl.AddThemeColorOverride("font_color", new Color(0.86f, 0.9f, 0.96f));
        var extras = new HBoxContainer { Name = "TitleExtras" };
        extras.AddThemeConstantOverride("separation", 4);
        var btns = new HBoxContainer { Name = "TitleButtons" };
        btns.AddThemeConstantOverride("separation", 2);
        btns.ChildEnteredTree += n => { if (n is Button wb) TitleButtonStyle(wb); };   // ? and – join later (HowTo.cs, WindowRollup.cs)
        var close = new Button { Text = "✕", Flat = true, TooltipText = "Close" };
        close.Pressed += () => panel.Visible = false;
        btns.AddChild(close);
        hb.AddChild(lbl); hb.AddChild(extras); hb.AddChild(btns);
        bar.AddChild(hb);
        vbox.AddChild(bar);
        // Padding so controls are not flush against the panel edges.
        var pad = new MarginContainer { Name = "Pad" };
        // Must claim the leftover vertical space in FloatRoot's VBox; without ExpandFill the
        // pad collapses to content-minimum height and Tree/ItemList inside shrink to one row.
        pad.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        pad.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        pad.AddThemeConstantOverride("margin_left", 8);
        pad.AddThemeConstantOverride("margin_right", 8);
        pad.AddThemeConstantOverride("margin_top", 4);
        pad.AddThemeConstantOverride("margin_bottom", 8);
        foreach (var c in kids) if (c is Control cc) cc.Reparent(pad);
        vbox.AddChild(pad);
        panel.AddChild(vbox);
        // Drag-to-move + raise-on-press. The bar captures the mouse from press to
        // release, so motion keeps arriving even when the cursor leaves the bar.
        bool dragging = false; Vector2 dragOff = default;
        bar.MouseFilter = Control.MouseFilterEnum.Stop;
        bar.GuiInput += (InputEvent ev) =>
        {
            if (FloatBarInput(panel, bar, ev)) return;   // TornWindows.cs: drag out of the editor = own OS window
            // Use the event's own position (local → global via the bar's transform) rather
            // than Viewport.GetMousePosition(), which only tracks the physical OS cursor and
            // stays stale for synthetic/parse_input_event motion.
            if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
            {
                if (dragging && !mb.Pressed) OnFloatDragEnd(panel);
                dragging = mb.Pressed;
                dragOff = panel.Position - bar.GetGlobalTransform() * mb.Position;
                panel.MoveToFront();
            }
            else if (ev is InputEventMouseMotion mm && dragging)
                panel.Position = bar.GetGlobalTransform() * mm.Position + dragOff;
        };
        if (panel.GetParent() == null) _uiLayer.AddChild(panel);
        panel.CustomMinimumSize = new Vector2(Mathf.Max(w, panel.CustomMinimumSize.X), panel.CustomMinimumSize.Y);
        // Several builders call MakeFloating BEFORE adding their content, so late AddChild
        // calls land as direct PanelContainer children. PanelContainer lays every direct child
        // over the full rect, which paints that content on top of the title bar and swallows
        // the ✕ / drag input. Route any
        // such late child into the pad. Connected last so the initial vbox wiring above never
        // trips it; deferred so the reparent happens outside the tree-change signal.
        panel.ChildEnteredTree += (Node n) =>
        {
            if (n is Control late && late != vbox && late.GetParent() == panel)
                late.CallDeferred(Node.MethodName.Reparent, pad);
        };
        OnFloatingMade(panel, close);
        Callable.From(() => CompactWindowsTidyWindow(panel, title)).CallDeferred();   // CompactWindows.cs: one-line status, help as tooltips
        return panel;
    }

    // Load a .map and build terrain + paths + prefab instances into the current `world` node.
    // Does NOT touch camera/lights/UI (those persist across a reload).
    void LoadAndBuildMap(string path) => LoadAndBuildMapAsync(path, false).GetAwaiter().GetResult();

    async Task<bool> LoadAndBuildMapAsync(string path, bool pump)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        WorldData w; uint ver; long ts;
        try
        {
            if (pump) await Pump(0.33f, "Reading map file…", System.IO.Path.GetFileName(path));
            w = LoadMapFileChecked(path, out ver, out ts);   // MapPassword.cs (world read by the password gate)
        }
        catch (System.OperationCanceledException) when (LoadCancelArmed) { throw; }   // MapLoadingView.cs: Cancel, not a bad file
        catch (System.Exception ex)
        {
            GD.PrintErr($"[map] FAILED to load '{path}': {ex.Message}");
            WriteCrashLog("LoadAndBuildMap", ex);
            return false;
        }
        if (w == null || w.maps == null || w.maps.Count == 0)
        {
            GD.PrintErr($"[map] '{path}' parsed but has no terrain data");
            return false;
        }
        w.prefabs ??= new List<PrefabData>();
        w.paths ??= new List<PathData>();
        _mapVersion = ver;
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] map v{ver}: {w.prefabs.Count} prefabs");
        await BuildWorldAsync(w, pump, 0.36f, 0.92f);
        return true;
    }

    // Substitute deprecated prefab ids with their current ids so
    // OLD maps that reference renamed/deprecated prefabs still resolve to a model. Faithful to the game,
    // which mutates prefab.id on load; a current map (NZNaval) has 0 deprecated ids so nothing changes.
    void ApplyIdRemap(WorldData w)
    {
        if (_idRemap.Count == 0 || w?.prefabs == null) return;
        int n = 0;
        foreach (var p in w.prefabs)
            if (p != null && _idRemap.TryGetValue(p.id, out var nid)) { p.id = nid; n++; }
        if (n > 0) GD.Print($"[idremap] substituted {n} deprecated prefab id(s)");
    }


    void LoadAndBuildWorld(WorldData w) => BuildWorldAsync(w, false, 0.36f, 0.92f).GetAwaiter().GetResult();

    async Task BuildWorldAsync(WorldData w, bool pump, float f0, float f1)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _world = w;
        _loadedPrefabCount = w.prefabs.Count; // entity-blob names were encrypted with this count
        MapPasswordOnBuild(w);   // MapPassword.cs
        RestorePathAnchors(w);   // PathSave.cs
        ApplyIdRemap(w);

        if (pump) await Pump(f0, "Building terrain…");
        BuildTerrain(w);
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] terrain built");
        BuildMinimap();

        RenderPaths(w);
        RenderBlobPaths(w);
        LoadVendingData(w);
        LoadLootData(w);
        LoadNpcData(w);
        LoadVehicleData(w);
        LoadIOData(w);
        if (pump && !FerriteReady) LoadGoSoft();   // LoadAsync.cs: from here the camera flies over the map while prefabs stream in (ferrite builds synchronously)

        if (FerriteReady) { VramLoadBegin(); FerriteResetTimers(); await FerriteWarmAsync(w, pump, f0, f1); }   // FerriteAssets.cs: warm blobs/walks/meshes/materials on worker threads
        else await PerfWarmAsync(w, pump, f0, f1);   // LoadWarm.cs: parse + decode on worker threads (Unity bundles only)
        int total = w.prefabs.Count;
        int mapIndex = 0, pk = 0;
        foreach (var p in w.prefabs)
        {
            int thisIndex = mapIndex++;
            if (IsBlockGenerated(p)) continue;   // generated skin/conditional copies of building blocks: the block draws them
            if (placed >= MaxInstances) break;
            string path2 = pool.TryGet(p.id);
            if (path2 == null) { missing++; NoteMissing("id:" + p.id); continue; }
            if (path2.Contains("autospawn/mountain")) { skippedMountain++; continue; }
            Node3D node;
            if (FerriteReady)
            {
                // FerriteAssets.cs: the same BuildInstance chokepoint as the Unity path (it builds the cooked graph
                // for a ferrite path), so tree/bush models (visual proxies), block skins, cable fixes and template
                // copies of repeated prefabs apply on map load too
                _swResolve.Start();
                var fgo = FerriteSentinelGo(path2);
                _swResolve.Stop();
                if (fgo == null) { missing++; NoteMissing(path2); continue; }
                long ft0 = System.Environment.TickCount64;
                _swBuild.Start();
                node = BuildInstance(fgo, p, path2);
                _swBuild.Stop();
                _fMsTotal += System.Environment.TickCount64 - ft0;
            }
            else
            {
                _swResolve.Start();
                var go = bundles.ResolveGameObject(path2);
                _swResolve.Stop();
                if (go == null) { missing++; NoteMissing(path2); continue; }
                if (_mapBuilding) await LoadPrepAsync(go);   // LoadAsync.cs: meshes / materials of a new prefab uploaded over frames
                _swBuild.Start();
                node = _mapBuilding ? await LoadBuildAsync(go, p, path2) : BuildInstance(go, p, path2);   // LoadAsync.cs: big prefabs built on a worker
                _swBuild.Stop();
            }
            if (node == null) { missing++; NoteMissing("nobuild:" + path2); continue; }
            if (CountMeshes(node) == 0) { AddPrefabGizmo(node, path2); _gizmoCount++; }
            _swAdd.Start();
            world.AddChild(node);
            _swAdd.Stop();
            instances.Add(new Inst { Node = node, Id = p.id, MapIndex = thisIndex, Orig = p });
            _mapPaths.Add(path2);
            pathToId[path2] = p.id;
            placed++;
            if (pump && LoadSliceDue(++pk))   // LoadAsync.cs: yield by time
            {
                SetLoading(Mathf.Lerp(f0, f1, 0.15f + 0.85f * pk / (float)total), "Placing prefabs…", $"{pk}/{total}   ({placed} placed)");
                if (FerriteReady) DrainFerriteTexDecodes(6);   // FerriteAssets.cs: pop decoded textures in while placing
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }
        LoadBuildingBlocks(w);   // buildingblocks blob → block instances with their grade
        CmLoadFromWorld(w);   // CustomModels.cs: imported 3D models placed on the map
        if (FerriteReady) { FerritePrintTimers(""); FerriteReleaseBlobs(); }   // FerriteAssets.cs: decode timers; drop the pinned prefab blobs
        GD.Print($"[prof] resolve={_swResolve.ElapsedMilliseconds} build={_swBuild.ElapsedMilliseconds} (mesh={_swMesh.ElapsedMilliseconds} mat={_swMat.ElapsedMilliseconds} [tex={_swTex.ElapsedMilliseconds} nrm={_swNrm.ElapsedMilliseconds} n={godotTexCache.Count}/{normalTexCache.Count}] col={_swCol.ElapsedMilliseconds}) addChild={_swAdd.ElapsedMilliseconds} ms");
        GD.Print($"[t={sw.ElapsedMilliseconds}ms] placed={placed} (gizmos={_gizmoCount}) missing={missing} skippedMountain={skippedMountain} uniqueMeshes={meshCache.Count} biomeVisuals={_biomeVisHits}");
        if (pump) await Pump(f1, "Building water & volumes…");
        RebuildWaterCullVolumes();
        BuildWaterMesh();   // re-cut water now that cull volumes are known (terrain build ran before prefabs)
        if (pump) await Pump(f1, "Linking IO…");
        LinkIO(); RebuildIOVisuals(); RefreshIOPanel();   // IO records attach to their placed prefabs
        LoadMapExt(w);   // MapExt.cs: RustBuild data blob (sign images, skins, entity scale)
        ExtensionDataRecoverAfterExt();   // ExtensionDataRecover.cs: pictures of recovered signs, notice
        if (pump) await Pump(f1, "Draw distances & occlusion…");
        GfxAfterMapBuilt();   // GraphicsSettings.cs: vegetation density / draw distance
    }

    // Prefabs with no renderable mesh (spawners, markers, trigger volumes, modding helpers) used to be dropped
    // on load — invisible and uneditable. They now get a gizmo so they can be seen, picked, moved and deleted:
    // trigger volumes a translucent unit cube, everything else a small
    // magenta diamond with a name label.
    static readonly Color GizmoColor = new Color(0.95f, 0.3f, 0.85f);
    StandardMaterial3D _gizmoMat;
    Mesh _gizmoMesh;
    // View ▸ Labels on Prefabs Without Models: the magenta name tags on logic-only prefabs (spawners, sounds, triggers).
    bool _gizmoLabels = true;
    void SetGizmoLabels(bool on)
    {
        _gizmoLabels = on;
        foreach (var ins in instances)
            if (ins.Node != null && GodotObject.IsInstanceValid(ins.Node))
            {
                if (ins.Node.GetNodeOrNull<Label3D>("GizmoLabel") is Label3D l) l.Visible = on;
            }
        SavePrefs();
    }

    // PlacePrefab for tools that add prefabs to the map: one with nothing to draw (trigger volumes, sounds, spawners) gets its marker,
    // as when it is placed by hand, instead of being left out.
    Node3D PlacePrefabShown(GameObject go, string path, Vector3 pos, float yawDeg)
    {
        var node = PlacePrefab(go, path, pos, yawDeg);
        if (node != null && CountMeshes(node) == 0) AddPrefabGizmo(node, path);
        return node;
    }

    void AddPrefabGizmo(Node3D root, string path)
    {
        if (AddRadiationSphereGizmo(root, path)) return;
        if (IsTriggerVolume(path))
        {
            var vol = new MeshInstance3D { Name = "VolumeGizmo", Mesh = new BoxMesh { Size = Vector3.One }, MaterialOverride = VolGizmoMat(), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Visible = _volumesVisible };
            _volumeNodes.Add(vol);   // shown with View > Volumes
            root.AddChild(vol);
            return;
        }
        if (AddNeutralMarker(root, path)) { FxHandleAdd(root, path); return; }   // MissingPrefabFallbacks.cs: nothing to draw -> small grey marker; FxHandles.cs: grab handle
        _gizmoMat ??= new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, AlbedoColor = GizmoColor, Transparency = BaseMaterial3D.TransparencyEnum.Alpha };
        _gizmoMesh ??= new SphereMesh { Radius = 0.35f, Height = 0.7f, RadialSegments = 4, Rings = 2 };
        var mi = new MeshInstance3D { Name = "Gizmo", Mesh = _gizmoMesh, MaterialOverride = _gizmoMat, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off, Position = new Vector3(0, 0.5f, 0) };
        root.AddChild(mi);
        var lbl = new Label3D
        {
            Name = "GizmoLabel",
            Text = System.IO.Path.GetFileNameWithoutExtension(path),
            FontSize = 32, PixelSize = 0.01f, OutlineSize = 8,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            Modulate = GizmoColor,
            Position = new Vector3(0, 1.2f, 0),
            VisibilityRangeEnd = 120f,
            Visible = _gizmoLabels,
        };
        root.AddChild(lbl);
        FxHandleAdd(root, path);   // FxHandles.cs
    }

    // Tear down the current map (prefabs/terrain/paths + per-map state) and load another .map,
    // reusing the loaded bundles, caches, camera, lights and UI.
    void ReloadMap(string path)
    {
        GD.Print($"[reload] {path}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TeardownMap();
        world = new Node3D { Name = "World" };
        AddChild(world);
        LoadAndBuildMap(path);
        MapFile = path;
        FrameCameraOnMap();
        RefreshHierarchy(_hierSearch?.Text);
        RecordRecent(path);
        GD.Print($"[reload] done placed={placed} missing={missing} paths={_pathVizes.Count} undo=0 ({sw.ElapsedMilliseconds}ms)");
        FerriteTexFinishLoad();   // FerriteAssets.cs: decoded textures in before the map is handed over
        TexCheckAfterLoad();   // TexCheck.cs: the terrain's textures as the graphics card holds them against what was uploaded
    }

    // Async reload that shows the loading screen + progress bar (File > Load / recent / reload / start screen).
    // A map that fails to read or build never leaves the editor half-loaded: the world is reset to a blank
    // placeholder and the start screen comes back with the error.
    async Task ReloadMapAsync(string path)
    {
        if (LoadMissingFile(path)) return;   // LoadMem.cs: nothing torn down for a file that is gone
        if (!await MapPasswordGateAsync(path)) return;   // MapPassword.cs: protected maps ask for the password before anything is torn down
        // one load at a time: two at once (a tool or a script opens a map while another still loads) corrupt the shared caches
        while (_reloadRunning) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        _reloadRunning = true;
        try { await ReloadMapCoreAsync(path); } finally { _reloadRunning = false; }
    }
    bool _reloadRunning;

    async Task ReloadMapCoreAsync(string path)
    {
        GD.Print($"[reload] {path}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        HideStartMenu();
        ShowLoading("Loading map…", System.IO.Path.GetFileName(path));
        if (!await LoadBeforeTeardownAsync(path)) return;   // MapLoadingView.cs: map picture, Cancel, copy of an edited map; false = cancelled, nothing changed
        await TeardownMapAsync();   // LoadAsync.cs: old world freed over several frames
        world = new Node3D { Name = "World" };
        AddChild(world);
        string err = null;
        LowMemLoadBegin();   // LowMemGuard.cs
        LoadSoftBegin(path);
        try
        {
            if (!await LoadAndBuildMapAsync(path, true)) err = "The file could not be read as a Rust map (it may be corrupt or from an unsupported version).";
        }
        catch (System.OperationCanceledException) when (LoadCancelArmed) { err = LoadCancelledErr; }   // MapLoadingView.cs: Cancel / Esc
        catch (System.Exception ex)
        {
            WriteCrashLog("ReloadMapAsync", ex);
            GD.PrintErr($"[reload] FAILED building '{path}': {ex}");
            err = ex.Message;
        }
        LoadSoftEnd();
        if (err == LoadCancelledErr) { await LoadRestoreAsync(); LowMemLoadCancelled(); return; }   // MapLoadingView.cs: back to the previous map / start screen; LowMemGuard.cs: why, when the guard stopped it
        if (err != null)
        {
            await ResetToBlankWorldAsync();
            LoadSessDone();   // MapLoadingView.cs
            HideLoading();
            CoopMapLoadFailed(path, err);   // CoopJoinMemory.cs: a co-op map that cannot be opened ends the join with a message
            ShowStartMenu($"Could not open {System.IO.Path.GetFileName(path)}:\n{err}");
            return;
        }
        MapFile = path;
        LoadFrameCameraEnd();
        RefreshHierarchy(_hierSearch?.Text);
        RecordRecent(path);
        LoadSessDone();   // MapLoadingView.cs
        HideLoading();
        GD.Print($"[reload] done placed={placed} missing={missing} paths={_pathVizes.Count} undo=0 ({sw.ElapsedMilliseconds}ms)");
        FerriteTexFinishLoad();   // FerriteAssets.cs: decoded textures in before the map is handed over
        TexCheckAfterLoad();   // TexCheck.cs: the terrain's textures as the graphics card holds them against what was uploaded
        CoopOnMapLoaded(path);
        CheckMapPrefabIds();   // warn about prefab ids the current game no longer has (CompareBundles.cs)
        GroupCustomPrefabsOnLoad();   // custom prefab members -> breakable groups (PrefabBreakExtras.cs)
        MovedOriginsOnLoad();   // MovedOrigins.cs: offer to fix monuments saved before Rust moved their origin
    }

    // Tear down whatever is loaded and build a small flat placeholder world (sits behind the start screen).
    async Task ResetToBlankWorldAsync()
    {
        try { TeardownMap(); } catch (System.Exception ex) { GD.PrintErr($"[reset] teardown: {ex.Message}"); }
        world = new Node3D { Name = "World" };
        AddChild(world);
        await BuildWorldAsync(MakeEmptyWorld(2048, 20f), false, 0.36f, 0.92f);
        MapFile = "";
    }
    // Reload from an in-memory WorldData (e.g. World Creator import) instead of a .map on disk.
    void ReloadFromWorld(WorldData w, string mapFilePath)
    {
        GD.Print($"[import] world -> {mapFilePath}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TeardownMap();
        world = new Node3D { Name = "World" };
        AddChild(world);
        LoadAndBuildWorld(w);
        MapFile = mapFilePath;
        LoadMapDiffers();   // MapLoadingView.cs: not on disk as it is now
        FrameCameraOnMap();
        RefreshHierarchy(_hierSearch?.Text);
        HideLoading();
        GD.Print($"[import] done placed={placed} paths={_pathVizes.Count} undo=0 ({sw.ElapsedMilliseconds}ms)");
        CoopOnWorldRebuilt(mapFilePath);   // co-op: share / upload the rebuilt map (CoopSync.cs)
    }

    void TeardownMap()
    {
        if (_playMode) ExitPlayMode();   // loading a map while playing: leave play mode first
        DeselectPath();
        Select(null);
        _selected = null;
        ClearGhost();
        SavCloseForTeardown();   // SaveEdit.cs: the open server save belongs to this map (unsaved edits → recovery copy)
        TeardownDetach();   // LoadAsync.cs: TeardownMapAsync frees the old world in slices instead
        // world holds terrain/paths/handles + all prefab instances; free it synchronously (whole subtree).
        if (world != null)
        {
            RemoveChild(world);
            world.Free();
            world = null;
        }
        _handleMM = null; _terrainRoot = null; _pathsRoot = null; _chunks = null;
        _roadPreviewRoot = null; _roadPreviewOn = false; // freed with world; just drop the refs
        _vendingMapData = null; _vending = null; _vendingDirty = false; // re-parsed by LoadAndBuildMap→LoadVendingData
        _lootMapData = null; _loot = null; _lootDirty = false; // re-parsed by LoadAndBuildMap→LoadLootData
        _npcMapData = null; _npc.Clear(); _npcDirty = false; _npcMode = false; _npcMarkerRoot = null; // markers freed with world
        _vehicleMapData = null; _vehicle.Clear(); _vehicleDirty = false; _vehicleMode = false; _vehicleMarkerRoot = null; // markers freed with world
        _ioMapData = null; _io.Clear(); _ioDirty = false; _ioMode = false; _wireSource = -1; _ioMarkerRoot = null; _ioLineRoot = null; _ioHandleRoot = null; _ioMarkers.Clear(); _ioMarkerRec.Clear(); _wireSlot = -1; IOEditReset(); // markers/lines freed with world
        _oceanViz = null; _oceanMapData = null; _oceanDirty = false; _apcVizes.Clear(); _apcMapData = null; _apcDirty = false; // blob-path vizes freed with world
        _volumeNodes.Clear(); _layerHist.Clear(); _volumesVisible = false; _volSpecs.Clear(); _volBuilt = false; PlayTagsClear(); FxMapReset(); // volume tracking rebuilt per map
        _customGroup = null; _customGroupFile = null; _customMode = false; // custom prefab library state is per-session, not per-map
        CinemaMapReset();   // Cinema.cs: camera paths belong to the map (re-read from its RustBuild data blob)
        BoatMapReset();   // BoatPlanner.cs: boats belong to the map
        Ch47MapReset();   // Ch47Route.cs: CH47 route settings belong to the map
        CevMapReset();   // CrateEvent.cs: crate events belong to the map
        NpMapReset();   // NpcPatrols.cs: NPC patrols belong to the map
        TpDoorMapReset();   // TeleportDoors.cs: teleport door links belong to the map
        BoomboxMapReset();   // BoomboxStations.cs: boombox stations belong to the map
        MonumentServerSettingsMapReset();   // MonumentServerSettings.cs: monument server settings belong to the map
        DigMapReset();   // DigLoot.cs: dig loot areas belong to the map
        AzMapReset();   // AiZones.cs: AI zones belong to the map
        LoMapReset(); SpMapReset();   // SpawnLoadout.cs / SpawnPopulations.cs: spawn loadout + populations belong to the map
        DemoMapReset();   // DemoPlayer.cs: a demo plays over one map
        _layerAlbedo = null; _albedoBake = null; _albedoTex = null; _realTerrainTex = false; _bakeRes = 0;
        _terrainSplatMat = null; _splatTex0 = null; _splatTex1 = null; _biomeTex = null; _alphaTex = null;
        _layerNormal = null; _normalBake = null; _normalTex = null; _realTerrainNrm = false;
        _layerMask = null; _maskBake = null; _maskTex = null; _realTerrainMask = false;
        _biomeMap = _alphaMap = _topoMap = null; _topo = null; _topoTouched = null; _paintTouchedType = 0; _paintLayerType = 0; // re-derived by BuildTerrain
        _selPath = null; _selNode = -1;
        instances.Clear(); _pathVizes.Clear(); _nodeWorld.Clear();
        deletedMapIndices.Clear(); _newPlacements.Clear(); _mapPaths.Clear(); pathToId.Clear();
        _undoStack.Clear(); _undoTop = 0; UnsavedMapReset();   // UnsavedChanges.cs
        _bpBlocksStamp = -1; _bpGridStamp = -1;   // their (count, undo depth) stamp can repeat on the next map and hand back this map's freed blocks
        MarkersReset();   // Markers.cs: prefab names and markers belong to one map
        placed = missing = skippedMountain = 0; _missingPaths.Clear(); _gizmoCount = 0;
        SpClearAll();   // ServerSpawns.cs: view layer is per map
        PurgeMapAssetCaches();   // MemDiag.cs: free the previous map's meshes/materials/textures
        PathsMapReset();   // PathMapReset.cs: zip lines, path-editor caches
        PerfMapReset();   // perf2: pick caches, sliced work
    }

}
