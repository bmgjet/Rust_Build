# Rust Build imported 3D models: map data format (version 1)

Rust Build can import 3D models (glTF / GLB, FBX, OBJ + MTL, STL, PLY, and through Blender .blend, Collada, USD, Alembic,
X3D, 3DS…) and place them on a Rust map like prefabs. A Rust server cannot spawn them, so they are **not** in the map's
prefab list. They are stored in one extra **map data entry**, so that another program (your own game, a viewer, a tool)
can rebuild the same scene from any `.map` file.

**The original OBJ is not in the map.** On import every model, OBJ included, is converted to one self-contained GLB
(glTF 2.0 binary) with its geometry, materials and textures. A program that reads the map only needs a glTF loader; it
never parses OBJ or MTL and does not need the original files.

The map stays a normal Rust map: the Rust server and client ignore data entries they do not know, and other map editors
keep them when they save. A map with no imported models has no such entry.

---

## 1. Where the data is

A Rust `.map` file holds a `WorldData` message (protobuf) with a list of `MapData { string name; bytes data; }` entries
(the terrain layers `height`, `splat`, `biome`, `alpha`, `topology`, `water`, plus data from map editors).

Rust Build's models are the entry named exactly:

```
rustbuild.models
```

The name is plain text (not encrypted like some other map editors' entries), so you find it by name.

### Reading a .map file

| Offset | Size | Content |
|---|---|---|
| 0 | 4 | `uint32` version, little-endian: **10** (or 9 in older maps) |
| 4 | 8 | `int64` save time in Unix milliseconds, only when the version is 10 |
| 12 (or 4) | rest | LZ4 stream (lz4net framing) of the protobuf `WorldData` |

**lz4net framing:** chunks repeat until the end of the file. Each chunk is:
`varint flags`, `varint uncompressedSize`, and, only if `flags & 1`, `varint compressedSize`, then the payload.
With `flags & 1` the payload is a raw LZ4 *block* that decodes to `uncompressedSize` bytes; without it the payload is
`uncompressedSize` raw bytes. (Bit 2 means high compression and decodes the same.) Any LZ4 block decoder works,
for example `K4os.Compression.LZ4` in .NET or `lz4.block.decompress` in Python.

**protobuf `WorldData`:**

```
message WorldData   { uint32 size = 1; repeated MapData maps = 2; repeated PrefabData prefabs = 3; repeated PathData paths = 4; }
message MapData     { string name = 1; bytes data = 2; }
message PrefabData  { string category = 1; uint32 id = 2; VectorData position = 3; VectorData rotation = 4; VectorData scale = 5; }
message VectorData  { float x = 1; float y = 2; float z = 3; }
```

You only need field 2 (`maps`): walk the top-level fields and, for each field 2 (length-delimited), read its `name`
(field 1) and `data` (field 2). `RustBuildModels.cs` next to this file does exactly that with no protobuf library.

---

## 2. The `rustbuild.models` entry

`data` is a **ZIP archive** (Deflate, smallest size), so any ZIP library opens it. You can also save the bytes as a
`.zip` file and look inside.

```
manifest.json          what the models are and where they are placed
models/<id>.glb        one model per file, glTF 2.0 binary (meshes, materials and textures in one file)
```

Only models that are placed on the map are stored, each once, however many times it is placed.

A second entry, `rustbuild.models.unreadable`, can appear next to it: when Rust Build opens a map whose models entry it
cannot read in full, it saves those original bytes back under this name so nothing is lost. It has the same layout;
readers can ignore it.

### manifest.json

```json
{
  "format": "rustbuild-models",
  "version": 1,
  "generator": "Rust Build 0.15",
  "space": "…human readable note about the coordinate spaces…",
  "models": [
    {
      "id": "41039cde4026",
      "name": "crate",
      "file": "models/41039cde4026.glb",
      "source": "crate.obj",
      "boundsMin": [-1, 0, -1],
      "boundsMax": [1, 2, 1],
      "triangles": 12,
      "textures": 1,
      "bytes": 5386
    }
  ],
  "instances": [
    {
      "model": "41039cde4026",
      "position": [1520.5, 31.2, -804.75],
      "rotation": [0, 30, 0],
      "rotationQuaternion": [0, 0.258819, 0, 0.965926],
      "scale": [1, 1, 1]
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `format`, `version` | always `"rustbuild-models"`, `1`. A newer version only adds fields. |
| `models[].id` | the model's id (12 hex characters, from a hash of its GLB). Instances refer to it. |
| `models[].name` | the name shown in Rust Build (the imported file's name). |
| `models[].file` | the GLB's path inside the ZIP. |
| `models[].source` | the file it was imported from (information only). |
| `models[].boundsMin/Max` | the model's bounding box in its own glTF space, metres. |
| `models[].triangles`, `textures`, `bytes` | information only. |
| `instances[].model` | which model. |
| `instances[].position` | world position, **Rust / Unity space**, metres: exactly like a prefab's position in the map. |
| `instances[].rotation` | Unity Euler angles in degrees (applied Z, then X, then Y, Unity's order): exactly like a prefab's rotation. |
| `instances[].rotationQuaternion` | the same rotation as a Unity quaternion `[x, y, z, w]` (use either). |
| `instances[].scale` | scale per axis (can be negative for a mirrored copy). |

---

## 3. Coordinate spaces (important)

* **Instances** are in Rust's (Unity's) world space: metres, **Y up, left-handed**; the map's centre is (0, 0, 0) and the
  map spans `-size/2 … +size/2` on X and Z (`WorldData.size`). This is the same space as every prefab in the map.
* **Models** (the GLBs) are glTF 2.0: metres, **Y up, right-handed**. A point `(x, y, z)` of the model in glTF is the
  point `(x, y, -z)` of the model in Unity's local space. Rust Build already applied the import options (scale, up axis,
  pivot): with the default pivot the model's origin is the bottom centre of its bounding box, so it stands on the ground.

### Unity

The two common glTF importers for Unity (**glTFast**, **UnityGLTF**) convert glTF to Unity by negating **X**, not Z.
That is the model turned 180° round Y compared with Rust Build. So:

```csharp
var root = new GameObject(model.name);
root.transform.SetPositionAndRotation(position, rotationQuaternion);   // from the instance, as they are
root.transform.localScale = scale;
var body = new GameObject("model");                                    // the GLB goes under this child
body.transform.SetParent(root.transform, false);
body.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);          // glTFast / UnityGLTF: X-negated import
// load models/<id>.glb under 'body' with your glTF importer
```

If your own importer converts glTF by negating **Z** instead, leave the child rotation out.

### Godot, three.js, Blender, Unreal (right-handed or glTF-native loaders)

Convert the instance from Unity space by flipping Z, then load the GLB unchanged under that node:

```
position_godot   = (px, py, -pz)
quaternion_godot = (-qx, -qy, qz, qw)        // from rotationQuaternion [qx, qy, qz, qw]
scale            = (sx, sy, sz)
```

This is exactly how Rust Build itself shows them. (three.js: the same numbers. Blender: glTF's Y up becomes Blender's
Z up through its glTF importer, so put the GLB under an empty with the converted transform rotated +90° round X, or
apply the map transform after import. Unreal: import the GLB with the glTF importer and convert the transform the same
way Unreal converts glTF nodes.)

---

## 4. Loading steps (any language)

1. Read the `.map` file: version, optional timestamp, LZ4 stream → protobuf bytes.
2. Find the `MapData` entry named `rustbuild.models`. None: the map has no imported models.
3. Open its `data` as a ZIP. Read `manifest.json`; check `format == "rustbuild-models"`.
4. For each model, load `models/<id>.glb` with any glTF 2.0 loader (cache it; instances share it).
5. For each instance, create the model at its transform (section 3).

Textures inside the GLBs are PNG by default. If the map's author chose WebP when importing, the GLB uses the
`EXT_texture_webp` extension (supported by Godot, three.js, Babylon.js, Blender); JPEG is plain glTF.

## 5. What is inside a GLB

Every GLB is ordinary glTF 2.0, so use a normal glTF loader and honour node transforms. These details help when you plan for it.

**Most models** (all OBJ, STL and PLY, and most glTF and FBX) have `asset.generator` = `Rust Build fast writer`:

* Scale, up axis and pivot are baked into the vertices. Nodes carry no transform.
* One primitive per material. A mesh holds at most 200 primitives; more materials go in further meshes and nodes.
* Each attribute has its own buffer view (not interleaved): `POSITION` and `NORMAL` always, `TEXCOORD_0` when there are UVs,
  `TANGENT` only for materials with a normal map, `COLOR_0` (float VEC4) when the file has vertex colours.
* Indices are `uint16` up to 65,535 vertices in a primitive and `uint32` above that.
* There are no skins, animations or morph targets.
* `extras.rustBuildVertexColors = true` on a material means its vertex colours are its colour.

**The rest** are skinned models and models made of millions of triangles of repeated parts. They come from the engine's
glTF exporter and can have a node hierarchy and skins.

How an OBJ's material turns into glTF:

| OBJ / MTL | glTF |
|---|---|
| `Kd` | `baseColorFactor` (converted to linear) |
| `d`, `Tr` below 1 | alpha in `baseColorFactor`, `alphaMode` BLEND |
| `Ns` | `roughnessFactor` = 1 - sqrt(Ns / 1000), kept between 0.05 and 1 |
| `Ke` | `emissiveFactor` |
| `map_Kd` | `baseColorTexture`; alpha in the picture sets `alphaMode` MASK or BLEND |
| `map_d` | merged into the alpha of the base colour picture, `alphaMode` MASK |
| `map_Bump`, `bump`, `norm`, `map_Kn` | `normalTexture` |
| `map_Ke` | `emissiveTexture` |
| metallic | always 0 for OBJ |
| no MTL, or the material is not defined in it | plain white, roughness 1 |
| no `vn` | smooth normals are generated |
| no `vt`, but the material has a texture | UVs are projected along each vertex's main axis, one repeat per metre |

### Models can be very large

A GLB can be anything up to 2 GB. A real example:

| `arctic_research_base_a.obj` | |
|---|---|
| Source file | 588 MB, no `.mtl` with it, so every material is plain white |
| Geometry | 3,322,216 vertices, 5,326,637 triangles, 199 primitives |
| GLB | 159 MB |
| Inside the map's ZIP | 56 MB |

So a loader should: load GLBs off the main thread, cache them by `id` (it is a hash of the GLB, the same model always
has the same id), and support 32-bit indices (in Unity `IndexFormat.UInt32`; glTFast does this itself).

The entry is a plain ZIP: method 8 (Deflate), sizes in the local headers, no data descriptors and no ZIP64.

## 6. Size

The entry is a Deflate ZIP of GLBs whose textures are already compressed (PNG / WebP / JPEG, capped to the import's
*Max texture size*, 2048 px by default), and the whole map file is LZ4-compressed again by the game's format. Every
model is stored once however often it is placed. Keep models light (a few thousand triangles, 1024–2048 px textures):
players download the whole map file from the server, imported models included.

## 7. Reference code

`RustBuildModels.cs` (next to this file) reads a `.map` file and returns the models (GLB bytes) and instances, with
no dependency except an LZ4 block decoder (`K4os.Compression.LZ4` NuGet package). It also has a Unity placement helper.
