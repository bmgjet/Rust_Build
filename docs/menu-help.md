<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Tools ▸ Simulations](tools-sim.md) · [How-to contents](README.md) · [Toolbar](toolbar.md) →

# Help

- [About, bug reports and third-party notices](#help-about)
- [How To](#help-howto)
- [Check for Updates](#help-update)
- [Upload Map](#help-upload)
- [Clear All Data and Settings](#help-clear)
- [Console](#help-console)

<a name="help-about"></a>

## About, bug reports and third-party notices

<b>Help</b> ▸ <b>About RustBuild</b>

The version (for example <i>Rust Build 1.0.0-beta</i>), renderer, .NET, the Rust install in use (bundle and prefab counts) and the open map's statistics, the credits, plus where to find the log for a bug report.

1. Open <b>Help ▸ About RustBuild</b>.
2. <b>Report a bug</b> shows the path of <code>rustbuild.log</code>; <b>Open the log folder</b> (or the <b>Open log folder</b> button) opens it. The Discord link below it opens the <a href="https://discord.gg/ucs5r5mGhd">Rust Build Discord</a> in your browser, where bugs are reported. See <a href="getting-started.md#report-bug">Report a bug</a>.
3. The credits end with the line <i>Reference material is also taken from bmgjet's GitHub</i> and a link to it.
4. <b>Third-party notices…</b> lists the licences of the software Rust Build is built with (<b>Copy all</b> copies the text). The same file is in the download zip and <a href="../THIRD_PARTY_NOTICES.txt">on GitHub</a>.

<img src="../help/img/notices.webp" alt="Help ▸ About RustBuild ▸ Third-party notices…">

<sub>Help ▸ About RustBuild ▸ Third-party notices…</sub>

<a name="help-howto"></a>

## How To

<b>Help</b> ▸ <b>How To…</b> &nbsp; <kbd>Shift</kbd>+<kbd>F1</kbd>

Every how-to on the GitHub page, built into the editor: it works with no internet connection, with the same steps, tips, keys and pictures.

1. Open <b>Help ▸ How To…</b> (or press <kbd>Shift</kbd>+<kbd>F1</kbd>). The list on the left has the same groups and topics as the GitHub page.
2. Type in the search box: results appear as you type, ranked by title, menu path, keys and text. Small typos are fine (<i>terain paintr</i> finds the Terrain Painter). <kbd>Enter</kbd> opens the first result, <kbd>↓</kbd> moves into the list.
3. Click a topic to read it. Links between topics work offline; <b>◀</b> / <b>▶</b> go back and forward, <b>⌂</b> shows all topics.
4. <b>Open on the website</b> opens the same topic in your browser (when you are online), for example to watch its animation.

> **Tip:** Most windows have a <b>?</b> in their title bar that opens their own how-to. <kbd>F1</kbd> with the mouse over a window, or over a menu item while a menu is open, does the same; over the 3-D view <kbd>F1</kbd> still opens the Scene Hierarchy.

> **Tip:** Animations show their first picture in the editor, with a link to play them on the website.

<a name="help-update"></a>

## Check for Updates

<b>Help</b> ▸ <b>Check for Updates…</b>

Asks the Rust Build downloads repository on GitHub whether a newer version of Rust Build is out, and shows what's new in it. Nothing is downloaded or installed by itself: you decide when to update.

1. Open <b>Help ▸ Check for Updates…</b>. The window says <i>Checking for updates…</i> for a moment.
2. If you have the latest version it says <b>You're up to date</b>. If the downloads page can't be reached it says <b>Couldn't check</b> with the reason (for example no internet connection); <b>Try again</b> asks once more.
3. If a new version is out, the window shows <b>Your version</b> and <b>Latest version</b>, the release date, the download size and the list of what's new.
4. <b>Download</b> opens the Rust Build downloads page on GitHub in your browser. Extract the new zip over your Rust Build folder (your settings and caches stay) or into a new folder.
5. <b>Skip this version</b> stops the startup check from telling you about this version again (a newer one is still shown). <b>Remind me later</b> just closes the window.

> **Tip:** The check only asks the downloads page on GitHub; nothing about you or your maps is sent.

#### The check on startup

1. A few seconds after Rust Build starts, it checks for a new version in the background, at most once a day. It never slows the editor down or makes you wait.
2. When a new version is out, a notice pops up at the top of the screen together with the update window. When you are up to date, or the downloads page can't be reached, it stays quiet.
3. Switch it off or on with <b>Check for updates on startup</b> in <b>Preferences ▸ General</b> (section <i>Updates</i>); the same section has a <b>Check for updates now…</b> button.

<img src="../help/img/update_window.webp" alt="Help ▸ Check for Updates… when a new version is out">

<sub>Help ▸ Check for Updates… when a new version is out</sub>

<a name="help-upload"></a>

## Upload Map

<b>Help</b> ▸ <b>Upload Map…</b>

Uploads a map to the map hosting Rust servers use for custom maps and gives you its download URL: put it in your server's <code>server.levelurl</code> or send it to a friend. No server or other program is needed, and every URL is remembered so you can find it again later.

1. Open <b>Help ▸ Upload Map…</b>, or click <b>Upload Map…</b> at the bottom of the start screen (no map needs to be open).
2. Choose what to upload: <b>The open map</b> (your unsaved changes are included; the map file on disk is not changed) or <b>A .map file</b> (type the path or click <b>Browse…</b>).
3. Click <b>Upload</b>. The bar shows the progress and you can keep working while it uploads; <b>Cancel</b> stops it. If the connection drops, Rust Build tries again by itself (up to 10 times).
4. When it is done the <b>Download URL</b> appears. Click <b>Copy</b> to put it on the clipboard.
5. Every upload is added to <b>Uploaded maps</b> with its name, date and size, and stays there after a restart.

> **Tip:** Anyone with the URL can download the map. Only the map file is sent, nothing about you or your PC.

> **Tip:** Upload the map again after you change it: the old URL keeps the old version.

> **Tip:** The hosting can remove maps after a while; use <b>Test</b> before you give a URL to someone, or before a server wipe.

#### The list of uploaded maps

1. <b>Copy</b> copies that map's URL.
2. <b>Test</b> downloads the map again to check it is still online and shows <i>online</i>, <i>gone</i> (the hosting no longer has it) or <i>test failed</i> (for example no internet connection). The download is thrown away.
3. <b>Open</b> downloads the map and opens it in the editor. If the open map has changes you may not have saved, Rust Build asks first: <b>Save, then open</b>, <b>Open without saving</b> or <b>Cancel</b>. Downloaded maps are kept in the <code>downloaded&#95;maps</code> folder of your Rust Build data.
4. <b>Forget URL</b> removes one entry; <b>Clear All</b> (it asks first) empties the list. The maps themselves stay online: only the list is cleared.

<img src="../help/img/upload_map.webp" alt="Help ▸ Upload Map… after an upload">

<sub>Help ▸ Upload Map… after an upload</sub>

<a name="help-clear"></a>

## Clear All Data and Settings

<b>Help</b> ▸ <b>Clear All Data and Settings…</b>

Puts Rust Build back to a first start: every setting and every file it keeps for itself (settings, cached game data, shader caches, logs) is deleted and Rust Build starts again. Use it when something looks wrong on one PC only, for example parts of monuments missing that show on another PC.

1. Open <b>Help ▸ Clear All Data and Settings…</b> (or the <b>Clear all data and settings…</b> button at the bottom of <b>Preferences ▸ General</b>).
2. The window lists what is removed and the folders: the <code>RustBuildData</code> folder next to <code>RustBuildEditor.exe</code> and <code>%APPDATA%&#92;Godot&#92;app&#95;userdata&#92;RustBuild</code>.
3. Your presets, custom prefabs and new maps kept in those folders stay, unless you tick <b>Also delete my presets, custom prefabs and new maps kept in these folders</b>.
4. Click <b>Clear and restart</b>. Rust Build closes, the folders are emptied and it starts again with the first-start settings (it may ask for the Rust folder again).

> **Tip:** Map files you saved, and their autosaves, are never touched. Save the open map first: unsaved changes are lost.

> **Tip:** Rust Build also clears its cached game data by itself after an update of Rust Build or of the game.

<a name="help-console"></a>

## Console

<b>Help</b> ▸ <b>Console</b>

Every message the editor showed (the notices at the top of the screen) plus its other output, warnings and errors, in one window you can filter and copy.

1. Open <b>Help ▸ Console</b> (click again to close it).
2. Choose which messages to list: <b>All messages</b>, <b>Notices</b>, <b>Warnings + errors</b> or <b>Errors only</b>.
3. Type in <b>Filter text…</b> to show only lines with those words (several words in any order).
4. <b>Follow</b> keeps the newest message in view; <b>Copy</b> copies the listed lines; <b>Clear</b> empties the list.

> **Tip:** Windows show only a one-line status (for example <i>6 step(s) in 2 s: terrain… (see console)</i>); hover it to read the whole report, click it to open the Console, where the full report is kept. Long explanations in windows are shortened to their first sentence: hover the ⓘ text to read the rest.

> **Tip:** Notices fade after a few seconds (warnings and errors stay a little longer) and never block the editor; the Console keeps the last 5000 lines.

> **Tip:** Each line shows the time and, for notices, warnings and errors, a tag (NOTICE, WARN, ERROR).

<img src="../help/img/console.webp" alt="Help ▸ Console showing the notices">

<sub>Help ▸ Console showing the notices</sub>

<img src="../help/img/notice_stack.webp" alt="Notices at the top of the screen">

<sub>Notices at the top of the screen</sub>

---

← [Tools ▸ Simulations](tools-sim.md) · [How-to contents](README.md) · [Toolbar](toolbar.md) →
