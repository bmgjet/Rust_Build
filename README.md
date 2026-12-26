# Rust Build

![Rust Build](splash.png)

A map editor for the game [Rust](https://rust.facepunch.com/), made with Godot 4.8 and C#. It reads the models, textures
and prefabs straight from your own Rust client and opens, edits and saves `.map` files.

**Version 1.0.1.** This is the open-source version. Please report bugs.

- Terrain, textures, biomes and topology painting, heightmap import, procedural generation
- The full prefab library, monuments, custom prefabs, roads, rivers and rails
- Loot, vending, NPC spawners, electricity, and a server plugin that applies them
- Walk around your map in play mode, or edit it with others in co-op
- Works with the Unity client and, as a prototype, the new Ferrite client

**[Download](https://github.com/bmgjet/Rust_Build/releases)** · **[How-to](docs/README.md)** · **[Feature list](docs/features.md)** · **[Change log](CHANGELOG.md)** · [Online custom prefabs](https://bmgjet.com/rustbuild/prefabs.php) · [Discord](https://discord.gg/ucs5r5mGhd)

The how-to is also built into the editor (press Shift+F1).

## Build maps with an AI assistant

![Auckland, built by an AI assistant](help/img/ai_nz_auckland.webp)

This Auckland is part of an 8 km New Zealand that an AI assistant built with Rust Build's commands. [See more of it](docs/ai-assistant.md#ai-example), or take [the whole prompt](docs/ai-guide/new-zealand-prompt.md) and build your own.
[Connect your assistant](docs/ai-assistant.md#ai-enable), then tell it to read the [guide for assistants](docs/ai-guide/README.md).

## Build it

You need a 64-bit Windows 10 or 11 PC, about 8 GB of free disk space and an internet connection the first time.

```bat
git clone https://github.com/bmgjet/Rust_Build.git
cd Rust_Build
build.bat
```

The finished program is `build\windows\RustBuildEditor.exe`. On first start it asks for your Rust client folder.

`build.bat` downloads whatever is missing into `.tools\` inside this folder and checks it. Nothing is installed on your
PC; delete the folder to remove everything. The first build downloads about 2 GB, later builds need no internet.

| Command | Result |
| --- | --- |
| `build.bat` | `build\windows\RustBuildEditor.exe` |
| `build.bat windows-arm64` | `build\windows-arm64\RustBuildEditor.exe` |
| `build.bat linux` | `build\linux\RustBuild.x86_64` |
| `build.bat linux-arm64` | `build\linux-arm64\RustBuild.arm64` |
| `build.bat android` | `build\android\RustBuild-arm64.apk` |
| `build.bat all` | all of the above |
| `build.bat editor` | opens the project in the Godot editor |
| `build.bat setup` | only downloads the build tools |
| `build.bat clean` | deletes build output and caches |

What gets downloaded, and from where:

| Tool | Source | Used for |
| --- | --- | --- |
| Godot 4.8 .NET and export templates | [Godot releases](https://github.com/godotengine/godot-builds/releases/tag/4.8-stable) | every build |
| .NET SDK 10 (skipped if SDK 10 or newer is installed) | [Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0) | every build |
| C# packages | [nuget.org](https://www.nuget.org/) | every build |
| JDK 21 | [Eclipse Temurin](https://adoptium.net/) | Android |
| Android SDK platform and build tools (asks you to accept Google's licence) | [Google](https://developer.android.com/studio) | Android |

To use your own copies, set `GODOT` (path of the Godot 4.8 .NET exe), `JAVA_HOME` or `ANDROID_HOME`.

Linux programs need the executable bit after copying: `chmod +x RustBuild.x86_64`. Android builds are signed with a key
made in `android_key\` on the first build. Keep a backup of it, because updates of an app must use the same key.

### Working on the code

`build.bat editor` opens the project in Godot; press F5 to run it. For C# only, open `RustBuild.sln` in your IDE or run
`dotnet build`.

## Folders

| Folder | Contents |
| --- | --- |
| `scripts` | the editor (mostly `partial class Main`, one file per feature) |
| `scenes`, `shaders`, `autoload` | main scene, shaders, start-up scripts |
| `data` | prefab name and spawn tables |
| `help` | the built-in how-tos: `help.json` and pictures |
| `plugins` | `RustBuildHelper`, the Oxide / Carbon server plugin, and its documentation |
| `libs/BundleIO` | reads Unity asset bundles |
| `libs/FerriteContent` | reads Ferrite content packs |
| `libs/mapio` | the `.map` file format |
| `libs/RustSave` | server `.sav` files |
| `libs/RustWorldGen` | procedural world generation |
| `libs/steamworks` | Steam Workshop upload |
| `tools` | the build scripts |

## Licence and credits

Rust Build is made by [bmgjet](https://github.com/bmgjet). You may use, change and share it in free projects as long as
you credit bmgjet; it may not be used in paid projects. See [LICENSE.md](LICENSE.md).

Third-party software is listed in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt). Rust Build is a fan project and is
not affiliated with or endorsed by Facepunch Studios. Rust is a trademark of Facepunch Studios. No game files are
included: you need your own copy of Rust.
