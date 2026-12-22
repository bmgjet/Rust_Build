<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Command line jobs (scripts and bots)](cli.md) · [How-to contents](README.md) · [Troubleshooting](troubleshooting.md) →

# Linux, ARM and Android

The same editor for Linux, ARM64 computers and Android.

- [Linux](#plat-linux)
- [Windows on ARM (64-bit)](#plat-winarm)
- [Linux ARM64](#plat-linuxarm)
- [Android (arm64)](#plat-android)

<a name="plat-linux"></a>

## Linux

One self-contained binary (the .NET runtime is built in).

1. Download <code>RustBuild-linux-x86&#95;64.tar.gz</code> from the <a href="https://github.com/bmgjet/Rust_Build/releases">releases page</a>.
2. <code>tar xzf RustBuild-linux-x86&#95;64.tar.gz &amp;&amp; ./RustBuild.x86&#95;64</code>
3. The Steam (Proton) Rust install is found automatically; otherwise pick the folder with <code>Bundles/</code>.
4. Procedural generation needs <code>libRustNative.so</code> from a Linux Rust dedicated server (SteamCMD app 258550): set that folder in Preferences ▸ Folders, or copy the file next to the binary.

> **Tip:** Uses Vulkan when it can; if it crashes or freezes while starting, the next start switches to OpenGL by itself (or start with <code>--rendering-driver opengl3</code>). Settings go to <code>RustBuildData/</code> next to the binary.

> **Tip:** The window has a dark title bar drawn by Rust Build: drag the empty part of the menu bar to move the window, double-click it to maximize or restore, drag an edge to resize, and use – □ ✕ at the top right. Full screen (Alt+Enter) hides it. To use your desktop's own title bar instead, untick <b>Preferences ▸ Graphics ▸ Dark title bar (Linux)</b>.

> **Note:** The Linux version is experimental.

<a name="plat-winarm"></a>

## Windows on ARM (64-bit)

A native build for Windows laptops and PCs with an ARM processor (Snapdragon X and similar). The normal 64-bit version also runs on them under emulation, but this one is faster.

1. Download <code>RustBuildEditor-1.0.0-beta-winarm64.zip</code> from the <a href="https://github.com/bmgjet/Rust_Build/releases">releases page</a>.
2. Extract it to a folder you can write to and double-click <code>RustBuildEditor.exe</code>, the same as the 64-bit version.
3. Point it at the Rust client folder (the one with <code>Bundles&#92;</code>) on first run.

> **Tip:** Maps generated on a 64-bit Intel/AMD PC open, edit and save normally.

> **Note:** Procedural generation and river shaping use Rust's own terrain generator library, which only exists for 64-bit Intel/AMD. On ARM these tools say so instead of running: generate the map on an Intel/AMD PC (or use the 64-bit version under emulation) and edit it here. This version is experimental.

<a name="plat-linuxarm"></a>

## Linux ARM64

One self-contained binary for 64-bit ARM Linux: Raspberry Pi 5-class boards, ARM laptops and ARM servers or desktops.

1. Download <code>RustBuild-linux-arm64.tar.gz</code> from the <a href="https://github.com/bmgjet/Rust_Build/releases">releases page</a>.
2. <code>tar xzf RustBuild-linux-arm64.tar.gz &amp;&amp; ./RustBuild.arm64</code>
3. Copy your Rust client folder to the machine (Rust itself does not run on ARM) and pick the folder with <code>Bundles/</code> on first run.

> **Tip:** Needs a Vulkan driver (Raspberry Pi 5: the standard Mesa driver); otherwise start with <code>--rendering-driver opengl3</code>.

> **Tip:** Small boards: use the Very Low preset and keep maps at 1000–2000 m; 8 GB of memory is recommended.

> **Note:** Procedural generation and river shaping are not available: Rust's terrain generator library only exists for 64-bit Intel/AMD. Generate maps on a PC and edit them here. This version is experimental.

<a name="plat-android"></a>

## Android (arm64)

An APK for arm64 phones and tablets with a mouse or touch screen.

1. Install <code>RustBuild-arm64.apk</code> (<code>adb install -r</code> or open it on the device).
2. Copy your Rust client folder to the device, e.g. <code>/sdcard/Rust</code> with <code>Bundles</code> inside.
3. Start Rust Build and allow <i>All files access</i>.

> **Note:** Procedural generation is not available on Android (Rust has no Android generator library). The Android version is experimental.

---

← [Command line jobs (scripts and bots)](cli.md) · [How-to contents](README.md) · [Troubleshooting](troubleshooting.md) →
