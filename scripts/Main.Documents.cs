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

public partial class Main
{
    // ---- Save (.map write) ---------------------------------------------------------------
    // Rebuild WorldData.prefabs from live scene state: unmodified map prefabs are copied verbatim
    // (byte-identical to input); moved/rotated ones are recomputed from the node's world transform
    // (Godot->Unity: pos (x,y,-z), rotation via GodotQuatToUnityEuler, scale as-is); deleted are
    // dropped; new placements are appended with id from pathToId. Terrain blobs + paths preserved.
    void SaveMap()
    {
        if (_coopClient) { CoopStatus("Only the host saves the shared map. Use File > Save As to keep your own copy."); ShowCoopPanel(2); return; }
        if (string.IsNullOrEmpty(MapFile) || IsScenePath(MapFile)) { OpenSaveAsDialog(); return; }   // SceneImport.cs: never written back
        SlowOp("Saving map", () => { if (SaveTo(MapFile.Replace(".map", "_edited.map"))) { UnsavedSaved(); SpawnBeachesAfterSave(); } }, System.IO.Path.GetFileName(MapFile));   // SlowOps.cs; SpawnBeaches.cs: spawn area check
    }

    // Full save pipeline to an explicit path (manual save + autosave share it). Returns true on success.
    bool SaveTo(string outPath)
    {
        if (_world == null) { GD.Print("[save] no world loaded"); return false; }
        // If an entity blob was edited, rewrite its payload now (before blob-name re-encryption reads it).
        // If its list became empty, drop the blob entirely.
        if (_vendingDirty && _vendingMapData != null)
        {
            if (_vending.Count > 0) WriteVendingBlob();
            else { _world.maps.Remove(_vendingMapData); _vendingMapData = null; }
        }
        if (_npcDirty && _npcMapData != null)
        {
            if (_npc.Count > 0) _npcMapData.data = BuildNpcXml();
            else { _world.maps.Remove(_npcMapData); _npcMapData = null; }
        }
        if (_lootDirty && _lootMapData != null)
        {
            if (_loot.Count > 0) _lootMapData.data = BuildLootXml();
            else { _world.maps.Remove(_lootMapData); _lootMapData = null; }
        }
        if (_vehicleDirty && _vehicleMapData != null)
        {
            if (_vehicle.Count > 0) _vehicleMapData.data = BuildVehicleXml();
            else { _world.maps.Remove(_vehicleMapData); _vehicleMapData = null; }
        }
        SyncIOPositions();                                   // IO records follow moved prefabs
        if (_io.Any(r => !RecLive(r))) _ioDirty = true;      // records of deleted prefabs are dropped on write
        if (_ioDirty && _ioMapData != null)
        {
            if (_io.Count > 0) _ioMapData.data = BuildIOXml();
            else { _world.maps.Remove(_ioMapData); _ioMapData = null; }
        }
        // ocean/APC blob-path write-back (node edits mark dirty; deletion of the last path removes the blob)
        if (_oceanDirty && _oceanMapData != null)
        {
            if (_oceanViz != null) _oceanMapData.data = BuildOceanXml();
            else { _world.maps.Remove(_oceanMapData); _oceanMapData = null; }
        }
        if (_apcDirty && _apcMapData != null)
        {
            if (_apcVizes.Count > 0) _apcMapData.data = BuildApcXml();
            else { _world.maps.Remove(_apcMapData); _apcMapData = null; }
        }
        var newPrefabs = new List<PrefabData>(); _saveBlocks.Clear();
        int kept = 0, moved = 0, added = 0, dropped = 0, preserved = 0;
        var placedOrig = new HashSet<int>(); // original prefab indices represented by a live instance
        foreach (var ins in instances)
        {
            if (ins.Deleted) { dropped++; continue; }
            if (ins.MapIndex >= 0) placedOrig.Add(ins.MapIndex);
            if (BoatSkipSave(ins)) continue;   // BoatPlanner.cs: player boat parts are saved in the RustBuild data blob
            if (CmSkipSave(ins)) continue;   // CustomModels.cs: imported 3D models go in the rustbuild.models data entry
            if (SaveBlockInst(ins, newPrefabs)) continue;   // building blocks → buildingblocks blob (+ generated skin entries)
            if (!ins.Modified && ins.Orig != null) { newPrefabs.Add(ins.Orig); kept++; continue; }
            var node = ins.Node;
            var gt = node.GlobalTransform;
            var gp = gt.Origin;
            UnityRotScale(gt.Basis, out var e, out var gs);   // CustomPrefabCopies.cs: mirrored prefabs keep a negative scale
            uint id = ins.MapIndex >= 0 ? _world.prefabs[ins.MapIndex].id
                                        : (pathToId.TryGetValue(ins.NewPath, out var pid) ? pid
                                           : (pool.TryGetId(ins.NewPath) ?? 0u));
            string cat = ins.MapIndex >= 0 ? _world.prefabs[ins.MapIndex].category : ins.Orig?.category;   // new placements keep a category they carry (monument_marker name)
            if (string.IsNullOrEmpty(cat)) cat = "Decor";
            newPrefabs.Add(new PrefabData
            {
                category = cat,
                id = id,
                position = new VectorData(gp.X, gp.Y, -gp.Z),
                rotation = new VectorData(e.X, e.Y, e.Z),
                scale = new VectorData(gs.X, gs.Y, gs.Z),
            });
            if (ins.IsNew) added++; else moved++;
        }
        // Preserve original prefabs that were never placed as instances (e.g. unresolvable autospawn
        // mountains) so they survive the save verbatim — unless the user deleted them.
        for (int i = 0; i < _world.prefabs.Count; i++)
        {
            if (deletedMapIndices.Contains(i) || placedOrig.Contains(i) || IsBlockGenerated(_world.prefabs[i])) continue;   // old block copies are regenerated
            newPrefabs.Add(_world.prefabs[i]); preserved++;
        }
        // write edited height back to the "height" + "terrain" blobs (same array in the Rust save flow),
        // and edited splat back to the "splat" blob.
        var maps = _world.maps;
        byte[] hbytes = null;
        if (_heightRaw != null)
        {
            // internal orientation (row 0 = Godot Z=-half) → Rust blob orientation (row 0 = +Z): reverse back.
            var hrev = ReversedRows(_heightRaw, _heightRes, 1);
            hbytes = new byte[hrev.Length * 2];
            System.Buffer.BlockCopy(hrev, 0, hbytes, 0, hbytes.Length);
        }
        byte[] splatOut = _splat != null ? ReversedRows(_splat, _splatRes, 8) : null;
        // biome/alpha/topology are held row-reversed in memory (runtime orientation, matching _topo/_heightRaw);
        // reverse each back to Unity orientation for the blob. Non-destructive (clones), so the editor keeps its
        // runtime arrays. topology uses the 4-byte-cell variant so each int32 bitmask stays intact.
        byte[] biomeOut = _biomeMap?.data != null && _biomeRes >= 2 ? ReversedRows(_biomeMap.data, _biomeRes, _biomeChannels) : null;
        byte[] alphaOut = _alphaMap?.data != null && _alphaRes >= 2 ? ReversedRows(_alphaMap.data, _alphaRes, 1) : null;
        byte[] topoOut = _topoMap?.data != null && _topoRes >= 2 ? ReversedRows4(_topoMap.data, _topoRes) : null;
        if (hbytes != null || splatOut != null || biomeOut != null || alphaOut != null || topoOut != null)
        {
            var newMaps = new List<MapData>();
            foreach (var m in maps)
            {
                if (hbytes != null && (m.name == "height" || m.name == "terrain"))
                    newMaps.Add(new MapData { name = m.name, data = hbytes });
                else if (splatOut != null && m.name == "splat")
                    newMaps.Add(new MapData { name = m.name, data = splatOut });
                else if (biomeOut != null && m.name == "biome")
                    newMaps.Add(new MapData { name = m.name, data = biomeOut });
                else if (alphaOut != null && m.name == "alpha")
                    newMaps.Add(new MapData { name = m.name, data = alphaOut });
                else if (topoOut != null && m.name == "topology")
                    newMaps.Add(new MapData { name = m.name, data = topoOut });
                else
                    newMaps.Add(m);
            }
            maps = newMaps;
        }
        // Entity-blob names encode the prefab count (AES key = PBKDF2(prefabs.Count)). Re-encrypt them
        // from the load-time count to the new count so the game finds them on reload.
        CargoAdvSaveMarkers(newPrefabs);   // CargoAdvanced.cs: stop markers (cargomarker prefabs) for other server extensions
        int finalCount = newPrefabs.Count;
        int renamed = 0;
        if (finalCount != _loadedPrefabCount)
        {
            var renamedMaps = new List<MapData>();
            foreach (var m in maps)
            {
                string id = RustBuild.MapIO.BlobCrypto.DecryptName(m.name, _loadedPrefabCount);
                if (id == null) { renamedMaps.Add(m); continue; }
                renamedMaps.Add(new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName(id, finalCount), data = m.data });
                renamed++;
            }
            maps = renamedMaps;
        }
        // NEW npcspawnpoints blob: name encodes the FINAL prefab count, so it can only be created now.
        if (_npcDirty && _npcMapData == null && _npc.Count > 0)
        {
            maps = new List<MapData>(maps);
            var nm = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("npcspawnpoints", finalCount), data = BuildNpcXml() };
            maps.Add(nm); _npcMapData = nm;
            GD.Print($"[npc] created new npcspawnpoints blob ({_npc.Count} spawner(s))");
        }
        // NEW lootcontainerdata blob: name encodes the FINAL prefab count, so it can only be created now.
        if (_lootDirty && _lootMapData == null && _loot != null && _loot.Count > 0)
        {
            maps = new List<MapData>(maps);
            var lm = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("lootcontainerdata", finalCount), data = BuildLootXml() };
            maps.Add(lm); _lootMapData = lm;
            GD.Print($"[loot] created new lootcontainerdata blob ({_loot.Count} preset(s))");
        }
        // NEW vendingdata blob (vending profiles created in the Vending Profile Manager on a map without one).
        if (_vendingDirty && _vendingMapData == null && _vending != null && _vending.Count > 0)
        {
            maps = new List<MapData>(maps);
            var vdm = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("vendingdata", finalCount), data = BuildVendingXml() };
            maps.Add(vdm); _vendingMapData = vdm;
            GD.Print($"[vending] created new vendingdata blob ({_vending.Count} profile(s))");
        }
        // NEW vehiclespawnpoints blob: name encodes the FINAL prefab count, so it can only be created now.
        if (_vehicleDirty && _vehicleMapData == null && _vehicle.Count > 0)
        {
            maps = new List<MapData>(maps);
            var vm = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("vehiclespawnpoints", finalCount), data = BuildVehicleXml() };
            maps.Add(vm); _vehicleMapData = vm;
            GD.Print($"[vehicle] created new vehiclespawnpoints blob ({_vehicle.Count} vehicle(s))");
        }
        // NEW ioentitydata blob: name encodes the FINAL prefab count, so it can only be created now.
        if (_ioDirty && _ioMapData == null && _io.Count > 0)
        {
            maps = new List<MapData>(maps);
            var im = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("ioentitydata", finalCount), data = BuildIOXml() };
            maps.Add(im); _ioMapData = im;
            GD.Print($"[io] created new ioentitydata blob ({_io.Count} entity(ies), {_io.Sum(e => e.outputs.Count)} wire(s))");
        }
        // NEW oceanpathpoints / bradleypathpoints blobs (created via new-path mode with type Ocean/APC).
        if (_oceanDirty && _oceanMapData == null && _oceanViz != null)
        {
            maps = new List<MapData>(maps);
            var om = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("oceanpathpoints", finalCount), data = BuildOceanXml() };
            maps.Add(om); _oceanMapData = om;
            GD.Print($"[newpath] created new oceanpathpoints blob ({_oceanViz.Data.nodes.Length} nodes)");
        }
        if (_apcDirty && _apcMapData == null && _apcVizes.Count > 0)
        {
            maps = new List<MapData>(maps);
            var am = new MapData { name = RustBuild.MapIO.BlobCrypto.EncryptName("bradleypathpoints", finalCount), data = BuildApcXml() };
            maps.Add(am); _apcMapData = am;
            GD.Print($"[newpath] created new bradleypathpoints blob ({_apcVizes.Count} path(s))");
        }
        // Make the in-memory world match the saved file: created blobs must land in the canonical
        // _world.maps (else a later save silently drops them), and the rename loop replaced blob
        // MapData objects — re-resolve every entity reference against the final list (names now
        // keyed to finalCount, so the next save's rename decrypts correctly).
        // Custom topology layers: when edited, strip any stale custom blobs and re-emit from the model
        // (Unity orientation). When untouched, the original blobs are preserved verbatim by the loops above.
        if (_customTopoDirty) { maps = RebuildCustomTopoBlobs(maps); GD.Print($"[custop] re-emitted {_customTopo.Count} custom topology layer(s) on save"); }
        maps = WriteMapExtraBlobs(maps, finalCount, newPrefabs);   // MapDataCustomMonuments.cs: map password, custom monuments
        maps = CmWriteBlob(maps);   // CustomModels.cs: imported 3D models and their placements (compressed)
        maps = PdWriteBlob(maps, newPrefabs);   // ProtectedData.cs: protected prefab / entity data (re-protected with its password)
        maps = WriteMapExtBlob(maps, finalCount, newPrefabs);   // MapExt.cs: RustBuild data blob
        maps = WriteBlocksBlob(maps, finalCount);   // plain-named, so unaffected by the count re-encryption above
        maps = WritePathAnchorBlob(maps, finalCount, out var savePaths);   // PathSave.cs: standard node fill + anchorpaths blob
        _world.maps = maps;
        _loadedPrefabCount = finalCount;
        System.Func<string, MapData> findBlob = id =>
        {
            foreach (var m in maps) if (m.data != null && RustBuild.MapIO.BlobCrypto.DecryptName(m.name, finalCount) == id) return m;
            return null;
        };
        _vendingMapData = findBlob("vendingdata");
        _npcMapData = findBlob("npcspawnpoints");
        _lootMapData = findBlob("lootcontainerdata");
        _vehicleMapData = findBlob("vehiclespawnpoints");
        _ioMapData = findBlob("ioentitydata");
        _oceanMapData = findBlob("oceanpathpoints");
        _apcMapData = findBlob("bradleypathpoints");
        _oceanDirty = false; _apcDirty = false; // saved — clear blob-path edit flags
        var outWorld = new WorldData { size = _world.size, maps = maps, prefabs = ExtensionDataFilePrefabs(newPrefabs), paths = savePaths };   // ExtensionData.cs: entity records leave the prefab list
        try
        {
            WorldFile.Save(outPath, outWorld);
            MapDataSaved(outWorld, outPath);   // MapDataWin.cs: the Map Data window shows the saved data
            PwRemSaved(outPath, WorldPassword(outWorld));   // MapPasswordRemember.cs: a remembered map stays remembered
            GD.Print($"[save] wrote {outPath} prefabs={newPrefabs.Count} kept={kept} moved={moved} added={added} dropped={dropped} preserved={preserved} blobsRenamed={renamed}");
            // CCTV ids sidecar — faithful to IOEntity.WriteCCTVIDToFile(filePath + "_cctv_ids.txt"):
            // one rcIdentifier per line, written ONLY when at least one exists.
            var cctvIds = _io.Where(e => !string.IsNullOrEmpty(e.rcIdentifier)).Select(e => e.rcIdentifier).ToList();
            if (cctvIds.Count > 0)
            {
                var cctvPath = outPath + "_cctv_ids.txt";
                System.IO.File.WriteAllLines(cctvPath, cctvIds);
                GD.Print($"[cctv] wrote {cctvIds.Count} id(s) -> {cctvPath}");
            }
            return true;
        }
        catch (System.Exception ex)
        {
            GD.Print($"[save] FAILED: {ex.Message}");
            return false;
        }
    }

    // ---- Preferences (General tab port) ----
    // Autosave: periodic SaveTo() to <mapBase>_autosave_<yyyyMMdd_HHmmss>.map next to the loaded map,
    // pruning to the newest _autosaveMax files (timestamped names sort chronologically).
    void AutoSaveNow()
    {
        if (_world == null || string.IsNullOrEmpty(MapFile)) { GD.Print("[autosave] skipped (no map)"); return; }
        string dir = System.IO.Path.GetDirectoryName(MapFile);
        string baseName = System.IO.Path.GetFileNameWithoutExtension(MapFile).Replace("_edited", "");
        string path = System.IO.Path.Combine(dir, $"{baseName}_autosave_{System.DateTime.Now:yyyyMMdd_HHmmss}.map");
        SaveTo(path);
        try
        {
            var files = System.IO.Directory.GetFiles(dir, baseName + "_autosave_*.map");
            System.Array.Sort(files);
            int remove = files.Length - _autosaveMax;
            for (int i = 0; i < remove; i++) { try { System.IO.File.Delete(files[i]); } catch { } }
            GD.Print($"[autosave] {System.IO.Path.GetFileName(path)} total={files.Length} pruned={System.Math.Max(0, remove)} max={_autosaveMax}");
        }
        catch (System.Exception ex) { GD.Print($"[autosave] prune failed: {ex.Message}"); }
    }

    void ApplyPrefs()
    {
        if (_cam != null) { _cam.Fov = _fov; _cam.Far = _viewDistance; }
        if (_compass != null) _compass.Visible = _compassOn;
        var w = GetWindow();
        if (w != null) UiFitApply();   // UiFitScreen.cs: UI scale × fit to the screen's DPI
    }

    void UpdateCompass()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        if (_compass != null && _compass.Visible)
        {
            // _yaw convention: atan2(-fwd.X, -fwd.Z); north = -Z = 0°, east (+X) = 90° → heading = -yaw.
            float heading = -Mathf.RadToDeg(_yaw) % 360f;
            if (heading < 0) heading += 360f;
            heading = Mathf.Round(heading) % 360f + 0f;   // no "-0" or "360"
            string[] card = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            var p = _cam != null ? _cam.GlobalPosition : Vector3.Zero;
            _compass.Text = _topBarBg != null   // TopBar.cs: two lines in a fixed-width pill
                ? $"{card[(int)(heading / 45f + 0.5f) % 8]}  {heading:F0}°\n({Mathf.Round(p.X) + 0f:F0}, {Mathf.Round(p.Y) + 0f:F0}, {Mathf.Round(-p.Z) + 0f:F0})"
                : $"{card[(int)(heading / 45f + 0.5f) % 8]}  {heading:F0}°   ({Mathf.Round(p.X) + 0f:F0}, {Mathf.Round(p.Y) + 0f:F0}, {Mathf.Round(-p.Z) + 0f:F0})";
            // Right-aligned inside the full-width top menu bar; re-positioned each frame
            // because the window can be resized/maximized and the text width changes.
            if (_topBarBg != null) return;   // TopBar.cs places the compass and the fullscreen button
            _compass.Position = new Vector2(vs.X - TitleBarReserve - _compass.GetCombinedMinimumSize().X - 14, TopBarY(_compass));   // TopBar.cs: centred in the bar; fixed width (combined), so it never moves
            if (_fsBtn != null) _fsBtn.Position = new Vector2(_compass.Position.X - _fsBtn.GetCombinedMinimumSize().X - 8, TopBarY(_fsBtn));
        }
        else if (_fsBtn != null && _topBarBg == null) _fsBtn.Position = new Vector2(vs.X - TitleBarReserve - _fsBtn.GetCombinedMinimumSize().X - 8, TopBarY(_fsBtn));
    }

    void ToggleFullscreen()
    {
        var win = GetWindow();
        if (win == null) return;
        ToggleFullscreenMode();   // WindowMode.cs: back to windowed or borderless windowed
    }

    static string PrefsPath => UserFile("rustbuild_prefs.cfg");
    string _savedOpenWindows;   // "windows/open" from prefs; null = first run (keep default layout)
    // One-time migration from the legacy cfg names (kept so existing installs keep their settings).
    static void MigrateUserFile(string oldName, string newName)
    {
        try
        {
            string o = System.IO.Path.Combine(UserDataDir, oldName);
            string n = System.IO.Path.Combine(UserDataDir, newName);
            if (!File.Exists(n) && File.Exists(o)) File.Copy(o, n);
        }
        catch { }
    }
    void LoadPrefs()
    {
        var cf = new ConfigFile();
        if (cf.Load(PrefsPath) != Error.Ok) return;
        _moveSpeed = (float)(double)cf.GetValue("general", "camSpeed", (double)_moveSpeed);
        _camFastMult = (float)(double)cf.GetValue("general", "camSpeedFast", (double)_camFastMult);
        _fov = (float)(double)cf.GetValue("general", "fov", (double)_fov);
        _viewDistance = (float)(double)cf.GetValue("general", "viewDistance", (double)_viewDistance);
        _uiScale = (float)(double)cf.GetValue("general", "uiScale", (double)_uiScale);
        UiFitLoadPrefs(cf);   // UiFitScreen.cs
        _compassOn = (bool)cf.GetValue("general", "compass", _compassOn);
        _autosaveOn = (bool)cf.GetValue("general", "autosave", _autosaveOn);
        _autosaveMinutes = (float)(double)cf.GetValue("general", "autosaveInterval", (double)_autosaveMinutes);
        _autosaveMax = (int)(long)cf.GetValue("general", "autosaveMax", (long)_autosaveMax);
        _hudHidden = (bool)cf.GetValue("general", "hideInfoText", false);
        _minimapHidden = (bool)cf.GetValue("general", "hideMinimap", false);
        _serverRoot = (string)cf.GetValue("server", "root", "");
        _gizmoLabels = (bool)cf.GetValue("view", "gizmoLabels", true);
        _gfxMsaa = (int)(long)cf.GetValue("graphics", "msaa", (long)_gfxMsaa);
        _gfxShadows = (bool)cf.GetValue("graphics", "shadows", _gfxShadows);
        _gfxGlow = (bool)cf.GetValue("graphics", "glow", _gfxGlow);
        _gfxSsao = (bool)cf.GetValue("graphics", "ssao", _gfxSsao);
        _gfxSsil = (bool)cf.GetValue("graphics", "ssil", _gfxSsil);
        _gfxBright = (float)(double)cf.GetValue("graphics", "bright", (double)_gfxBright);
        _gfxContrast = (float)(double)cf.GetValue("graphics", "contrast", (double)_gfxContrast);
        _gfxSat = (float)(double)cf.GetValue("graphics", "sat", (double)_gfxSat);
        _gfxFpsLimit = (int)(long)cf.GetValue("graphics", "fpsLimit", (long)_gfxFpsLimit);
        BgSaverLoad(cf);   // BackgroundSaver.cs
        _terrainBakeRes = (int)(long)cf.GetValue("graphics", "terrainBakeRes", (long)_terrainBakeRes);
        UseSplatShader = (bool)cf.GetValue("graphics", "splatShader", UseSplatShader);
        _recentMaps.Clear();
        string recentRaw = (string)cf.GetValue("recent", "maps", "");
        if (!string.IsNullOrEmpty(recentRaw))
            foreach (var line in recentRaw.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 0 && !IsCoopTempMap(t) && !_recentMaps.Contains(t)) _recentMaps.Add(t);
                if (_recentMaps.Count >= MaxRecent) break;
            }
        // Window layout memory: null = never saved (first run → keep default layout);
        // "" = user had every registered window closed; else comma-separated open keys.
        _savedOpenWindows = cf.HasSection("windows") && cf.HasSectionKey("windows", "open")
            ? (string)cf.GetValue("windows", "open") : null;
        LoadPrefsSelTools2(cf);
        LoadPrefsPrefabTerrain(cf);
        LoadPrefsEnvFx(cf);
        LoadPrefsGfx(cf);
        LoadPrefsSettings(cf);
        RebuildRecentMenu();
        GD.Print($"[prefs] loaded speed={_moveSpeed:F0} fast=×{_camFastMult:F0} fov={_fov:F0} view={_viewDistance:F0} compass={_compassOn} autosave={_autosaveOn}/{_autosaveMinutes}m/max{_autosaveMax} gfx(msaa={_gfxMsaa} sh={_gfxShadows} glow={_gfxGlow} ao={_gfxSsao} ssil={_gfxSsil} fps={_gfxFpsLimit})");
        ApplyGraphics();
    }

    void SavePrefs()
    {
        if (Cli.Active) return;   // CommandLine.cs: command-line jobs never change the preferences
        var cf = new ConfigFile();
        cf.SetValue("general", "camSpeed", (double)_moveSpeed);
        cf.SetValue("general", "camSpeedFast", (double)_camFastMult);
        cf.SetValue("general", "fov", (double)_fov);
        cf.SetValue("general", "viewDistance", (double)_viewDistance);
        cf.SetValue("general", "uiScale", (double)_uiScale);
        UiFitSavePrefs(cf);   // UiFitScreen.cs
        cf.SetValue("general", "compass", _compassOn);
        cf.SetValue("general", "autosave", _autosaveOn);
        cf.SetValue("general", "autosaveInterval", (double)_autosaveMinutes);
        cf.SetValue("general", "autosaveMax", (long)_autosaveMax);
        cf.SetValue("general", "hideInfoText", _hudHidden);
        cf.SetValue("general", "hideMinimap", _minimapHidden);
        cf.SetValue("server", "root", _serverRoot ?? "");
        cf.SetValue("view", "gizmoLabels", _gizmoLabels);
        cf.SetValue("graphics", "msaa", (long)_gfxMsaa);
        cf.SetValue("graphics", "shadows", _gfxShadows);
        cf.SetValue("graphics", "glow", _gfxGlow);
        cf.SetValue("graphics", "ssao", _gfxSsao);
        cf.SetValue("graphics", "ssil", _gfxSsil);
        cf.SetValue("graphics", "bright", (double)_gfxBright);
        cf.SetValue("graphics", "contrast", (double)_gfxContrast);
        cf.SetValue("graphics", "sat", (double)_gfxSat);
        cf.SetValue("graphics", "fpsLimit", (long)_gfxFpsLimit);
        BgSaverSave(cf);
        cf.SetValue("graphics", "terrainBakeRes", (long)_terrainBakeRes);
        cf.SetValue("graphics", "splatShader", UseSplatShader);
        cf.SetValue("recent", "maps", string.Join("\n", _recentMaps));
        cf.SetValue("windows", "open", OpenWindowKeys());   // window layout memory
        SavePrefsSelTools2(cf);
        SavePrefsPrefabTerrain(cf);
        SavePrefsEnvFx(cf);
        SavePrefsGfx(cf);
        SavePrefsSettings(cf);
        SavePrefsUiPolish(cf);
        cf.Save(PrefsPath);
    }

    // Persist the window layout when the user closes the editor window (SavePrefs is otherwise
    // only called from settings changes; without this, closing the window loses the layout).
    // NB: Godot 4.7 renamed the script override to capital-N _Notification(int); the WM constants
    // live as plain int consts on Godot.Node (there is no Notification enum in 4.7 bindings).
    public override void _Notification(int what)
    {
        if (what == Node.NotificationWMCloseRequest) AskThenQuit("window close");   // UnsavedChanges.cs → FastQuit.cs: ends the process before the tree teardown
        else if (what == Node.NotificationWMAbout)
            SavePrefs();
    }

    // ---- window layout memory ----
    // Registry of every user-toggleable window: stable key + live visibility probe + open/close.
    // Keys are stored comma-separated in prefs ("windows/open"); RestoreOpenWindows() replays the
    // saved set at boot (opening what was open AND closing what was closed, e.g. Hierarchy).
    List<(string key, Func<bool> isOpen, Action open, Action close)> WindowRegistry() => new()
    {
        ("browser",     () => _browser?.Visible == true,         () => { if (_browser != null) _browser.Visible = true; },        () => { if (_browser != null) _browser.Visible = false; }),
        ("hierarchy",   () => _hier?.Visible == true,            () => { if (_hier != null) { _hier.Visible = true; RefreshHierarchy(_hierSearch?.Text); } }, () => { if (_hier != null) _hier.Visible = false; }),
        ("inspector",   () => _insp?.Visible == true,            () => { if (_insp != null) _insp.Visible = true; },              () => { if (_insp != null) _insp.Visible = false; }),
        ("tools",       () => _toolPanel?.Visible == true,       () => { if (_toolPanel != null) _toolPanel.Visible = true; },    () => { if (_toolPanel != null) _toolPanel.Visible = false; }),
        ("vending",     () => _vendingPanel?.Visible == true,    () => { if (_vendingPanel != null) { _vendingPanel.Visible = true; RefreshVendingPanel(); } }, () => { if (_vendingPanel != null) _vendingPanel.Visible = false; }),
        ("loot",        () => _lootPanel?.Visible == true,       () => { if (_lootPanel != null) { _lootPanel.Visible = true; RefreshLootPanel(); } }, () => { if (_lootPanel != null) _lootPanel.Visible = false; }),
        ("npc",         () => _npcPanel?.Visible == true,        () => { if (_npcPanel != null) { _npcPanel.Visible = true; RefreshNpcPanel(); } }, () => { if (_npcPanel != null) _npcPanel.Visible = false; }),
        ("vehicle",     () => _vehiclePanel?.Visible == true,    () => { if (_vehiclePanel != null) { _vehiclePanel.Visible = true; RefreshVehiclePanel(); } }, () => { if (_vehiclePanel != null) _vehiclePanel.Visible = false; }),
        ("io",          () => _ioPanel?.Visible == true,         () => { if (_ioPanel != null) _ioPanel.Visible = true; },        () => { if (_ioPanel != null) _ioPanel.Visible = false; }),
        ("coop",        () => _coopPanel?.Visible == true,       () => ShowCoopPanel(2),                                          () => { if (_coopPanel != null) _coopPanel.Visible = false; }),
        ("entities",    () => _entitiesPanel?.Visible == true,   () => { if (_entitiesPanel?.Visible != true) ToggleEntitiesPanel(); },   () => { if (_entitiesPanel != null) _entitiesPanel.Visible = false; }),
        ("merge",       () => _mergePanel?.Visible == true,      () => { if (_mergePanel != null) _mergePanel.Visible = true; },  () => { if (_mergePanel != null) _mergePanel.Visible = false; }),
        ("dataio",      () => _dataIoPanel?.Visible == true,     () => { if (_dataIoPanel != null) _dataIoPanel.Visible = true; },() => { if (_dataIoPanel != null) _dataIoPanel.Visible = false; }),
        ("resize",      () => _resizePanel?.Visible == true,     () => { if (_resizePanel != null) { SyncResizeDefaults(); _resizePanel.Visible = true; } }, () => { if (_resizePanel != null) _resizePanel.Visible = false; }),
        ("crop",        () => _mapCropWin?.Visible == true,      () => OpenMapCropWindow(), () => { if (_mapCropWin != null) _mapCropWin.Visible = false; }),
        ("prefs",       () => _prefsPanel?.Visible == true,      () => { if (_prefsPanel != null) _prefsPanel.Visible = true; },  () => { if (_prefsPanel != null) _prefsPanel.Visible = false; }),
        ("noise",       () => _noisePanel?.Visible == true,      () => { if (_noisePanel?.Visible != true) ToggleNoisePanel(); }, () => { if (_noisePanel != null) _noisePanel.Visible = false; }),
        ("region",      () => _customPrefabCreateCcPanel?.Visible == true,       () => { if (_customPrefabCreateCcPanel?.Visible != true) ToggleCustomCreate(); },() => { if (_customPrefabCreateCcPanel != null) _customPrefabCreateCcPanel.Visible = false; }),
        ("path",        () => _pathPanel?.Visible == true,       () => { if (_pathPanel?.Visible != true) TogglePathPanel(); },   () => { if (_pathPanel != null) _pathPanel.Visible = false; }),
        ("brush",       () => _brushPanel?.Visible == true,      () => { if (!_brushMode) ToggleBrushMode(); },                   () => { if (_brushMode) ToggleBrushMode(); }),
        ("tunnels",     () => _tunPanel?.Visible == true,        () => { if (!_tunnelMode) ToggleTunnelMode(); },                 () => { if (_tunnelMode) ToggleTunnelMode(); }),
        ("autotex",     () => _autotexPanel?.Visible == true,    () => { if (_autotexPanel == null) BuildAutoTexPanel(); if (_autotexPanel != null) _autotexPanel.Visible = true; }, () => { if (_autotexPanel != null) _autotexPanel.Visible = false; }),
        ("text",        () => _textPanel?.Visible == true,       () => { if (_textPanel?.Visible != true) ToggleTextPanel(); },   () => { if (_textPanel != null) _textPanel.Visible = false; }),
        ("replace",     () => _replacePanel?.Visible == true,    () => { if (_replacePanel?.Visible != true) ToggleReplacePanel(); },() => { if (_replacePanel != null) _replacePanel.Visible = false; }),
        ("stats",       () => _statsPanel?.Visible == true,      () => { if (_statsPanel?.Visible != true) ToggleStatsPanel(); }, () => { if (_statsPanel != null) _statsPanel.Visible = false; }),
        ("goto",        () => _gotoPanel?.Visible == true,       () => { if (_gotoPanel?.Visible != true) ToggleGoToPanel(); },   () => { if (_gotoPanel != null) _gotoPanel.Visible = false; }),
        ("timeweather", () => _twPanel?.Visible == true,         () => { if (_twPanel?.Visible != true) ToggleTimeWeatherPanel(); },() => { if (_twPanel != null) _twPanel.Visible = false; }),
        ("visfilter",   () => _visPanel?.Visible == true,        () => { if (_visPanel?.Visible != true) ToggleVisFilterPanel(); },() => { if (_visPanel != null) _visPanel.Visible = false; }),
        ("topology",    () => _customTopoPanel?.Visible == true, () => { if (_customTopoPanel?.Visible != true) ToggleCustomTopoPanel(); },() => { if (_customTopoPanel != null) _customTopoPanel.Visible = false; }),
        ("seltools",    () => _selToolsPanel?.Visible == true,   () => { if (_selToolsPanel?.Visible != true) ToggleSelToolsPanel(); },() => { if (_selToolsPanel != null) _selToolsPanel.Visible = false; }),
        ("undo",        () => _undoPanel?.Visible == true,       () => { if (_undoPanel?.Visible != true) ToggleUndoHistoryPanel(); },() => { if (_undoPanel != null) _undoPanel.Visible = false; }),
        ("dup",         () => _dupPanel?.Visible == true,        () => { if (_dupPanel?.Visible != true) ToggleDupPanel(); },     () => { if (_dupPanel != null) _dupPanel.Visible = false; }),
        ("bulk",        () => _bulkPanel?.Visible == true,       () => { if (_bulkPanel?.Visible != true) ToggleBulkPanel(); },   () => { if (_bulkPanel != null) _bulkPanel.Visible = false; }),
        ("group",       () => _groupPanel?.Visible == true,      () => { if (_groupPanel?.Visible != true) ToggleGroupPanel(); }, () => { if (_groupPanel != null) _groupPanel.Visible = false; }),
        ("keys",        () => _keysPanel?.Visible == true,       () => { if (_keysPanel == null) BuildKeysPanel(); _keysPanel.Visible = true; }, () => { if (_keysPanel != null) _keysPanel.Visible = false; }),
        ("about",       () => _aboutPanel?.Visible == true,      () => { if (_aboutPanel == null) BuildAboutPanel(); _aboutPanel.Visible = true; },  () => { if (_aboutPanel != null) _aboutPanel.Visible = false; }),
    };

    string OpenWindowKeys()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var w in WindowRegistry())
        {
            try { if (w.isOpen()) { if (sb.Length > 0) sb.Append(','); sb.Append(w.key); } }
            catch { }
        }
        return sb.ToString();
    }

    // Replays the saved window set. Called at the end of _Ready (all boot panels exist).
    // _savedOpenWindows == null → first run (or prefs written before this feature): keep defaults.
    void RestoreOpenWindows()
    {
        if (_savedOpenWindows == null) { GD.Print("[winlayout] no saved layout — defaults"); return; }
        var want = new HashSet<string>();
        foreach (var k in _savedOpenWindows.Split(',')) { var t = k.Trim(); if (t.Length > 0) want.Add(t); }
        foreach (var w in WindowRegistry())
        {
            try
            {
                bool on = w.isOpen();
                if (want.Contains(w.key) && !on) w.open();
                else if (!want.Contains(w.key) && on) w.close();
            }
            catch (System.Exception ex) { GD.Print($"[winlayout] '{w.key}' restore failed: {ex.Message}"); }
        }
        GD.Print($"[winlayout] restored [{_savedOpenWindows}]");
    }

    void BuildPreferencesPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _compass = new Label { Name = "Compass", Position = new Vector2(vs.X - 350, 6), Text = "N  0°" };
        _compass.AddThemeFontSizeOverride("font_size", 16);
        (_menuLayer != null ? (CanvasLayer)_menuLayer : _uiLayer).AddChild(_compass);
        _compass.Visible = _compassOn;
        // Fullscreen toggle — the OS title bar cannot host custom buttons, so it sits in the HUD
        // top-right just left of the compass (Alt+Enter also toggles, Windows convention).
        _fsBtn = new Button { Name = "FsBtn", Text = "⛶", Flat = true, TooltipText = "Toggle fullscreen (Alt+Enter)", Position = new Vector2(vs.X - 390, 5) };
        _fsBtn.AddThemeFontSizeOverride("font_size", 15);
        _fsBtn.Pressed += ToggleFullscreen;
        (_menuLayer != null ? (CanvasLayer)_menuLayer : _uiLayer).AddChild(_fsBtn);

        _prefsPanel = new PanelContainer { Name = "PrefsPanel", Position = new Vector2(560, 64), Visible = false };
        // One Preferences window with categorised tabs (Settings.cs); the graphics settings are its Graphics tab.
        var tabs = new TabContainer();
        _prefsTabs = tabs;
        _prefsPanel.AddChild(tabs);
        BuildSettingsTabs(tabs);
        _prefsWin = MakeFloating(_prefsPanel, "Preferences", SettingsPageW + 200, 0);
    }

    // Applies the graphics prefs to the live renderer. Safe to call before _env/_sun exist (during
    // LoadPrefs) — those branches are skipped and re-applied once SetupCameraLight builds them.
    void ApplyGraphics()
    {
        DdsCpuDecode = _gfx.CpuTextures;   // GpuChoice.cs: decode block-compressed textures on the CPU
        PlaceTplClear();   // PlaceTpl.cs: templates were built with the old settings
        var w = GetWindow();
        if (w != null) w.Msaa3D = (Viewport.Msaa)System.Math.Clamp(_gfxMsaa, 0, 3);
        if (_sun != null) _sun.ShadowEnabled = _gfxShadows;
        if (_env != null)
        {
            _env.GlowEnabled = _gfxGlow;
            _env.SsaoEnabled = _gfxSsao;
            _env.SsaoIntensity = 1.0f;
            _env.SsaoRadius = 6.0f;
            _env.SsilEnabled = _gfxSsil;
            _env.AdjustmentEnabled = _gfxBright != 1f || _gfxContrast != 1f || _gfxSat != 1f;
            _env.AdjustmentBrightness = _gfxBright;
            _env.AdjustmentContrast = _gfxContrast;
            _env.AdjustmentSaturation = _gfxSat;
        }
        Engine.MaxFps = _gfxFpsLimit;
        ApplyGraphics2();   // GraphicsSettings.cs
    }


    // Help > Controls: scrollable key-bindings reference. The
    // shortcuts were previously only crammed into 3 HUD lines + a stdout print; this makes them discoverable.
    void BuildKeysPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        float h = Mathf.Round(vs.Y * 0.72f);   // non-modal windows stay under 85 % of the screen (WindowCaps.cs)
        _keysPanel = new PanelContainer { Name = "KeysPanel", Visible = false, Position = new Vector2(vs.X * 0.5f - 290, 60), CustomMinimumSize = new Vector2(580, h) };
        _keysWin = MakeFloating(_keysPanel, "Controls", 580, 640);
        var rt = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            SelectionEnabled = true,
            CustomMinimumSize = new Vector2(580, h),
        };
        rt.AddThemeFontSizeOverride("normal_font_size", 14);
        _keysPanel.AddChild(KeysPanelBody(rt));   // TopNavigation.cs: + Keybindings button
        rt.Text = KeysHelpText2();   // Keybinds.cs
    }

    // Harness entry point (eval-callable): open/close the key-bindings panel + report state.
    public void DebugKeys()
    {
        if (_keysPanel == null) BuildKeysPanel();
        _keysPanel.Visible = !_keysPanel.Visible;
        if (_keysPanel.Visible) KBChanged();   // Keybinds.cs: text follows the bindings
        GD.Print($"[keys] panel visible={_keysPanel.Visible}");
    }

    // Help > About: app / engine / client / current-map runtime info. No network fetch: shows a
    // markdown docs manifest from github — not meaningful for this port, so instead we show
    // the live environment the editor is running against (Godot + .NET + OS + client bundle stats + map state),
    // which is far more useful for diagnosing a map-editing session.
    void BuildAboutPanel()
    {
        if (_uiLayer == null) { _uiLayer = new CanvasLayer { Name = "UI", Layer = 3 }; AddChild(_uiLayer); }
        var vs = GetViewport().GetVisibleRect().Size;
        _aboutPanel = new PanelContainer { Name = "AboutPanel", Visible = false, Position = new Vector2(vs.X * 0.5f - 320, vs.Y * 0.5f - 260), CustomMinimumSize = new Vector2(640, 520) };
        _aboutWin = MakeFloating(_aboutPanel, "About RustBuild", 640, 560);
        var rt = new RichTextLabel
        {
            Name = "AboutRt",   // named: MakeFloating reparents it into Pad, so lookups use FindChild
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            SelectionEnabled = true,
            CustomMinimumSize = new Vector2(640, 520),
        };
        rt.AddThemeFontSizeOverride("normal_font_size", 14);
        rt.MetaClicked += AboutMetaClicked;   // UiThemeAndWindows.cs
        AboutAddButtons(rt);   // Notices.cs: adds the text + Third-party notices / Open log folder
        rt.Text = AboutText();
    }

    string AboutText()
    {
        var sb = new System.Text.StringBuilder();
        void H(string s) => sb.Append($"\n[b][color=#8fd1ff]{s}[/color][/b]\n");
        void K(string key, string val) => sb.Append($"  [color=#ffd479]{key,-16}[/color]{val}\n");
        sb.Append("[b][font_size=22]Rust Build[/font_size]  [color=#999999]" + (ShotNoVersion ? "" : "v" + AppVersion) + EditionShown + "[/color]\n" + (EditionNote == "" ? "" : "[color=#b9c7d6]" + EditionNote + "[/color]\n"));
        sb.Append("[color=#b9c7d6]Rust map editor for Godot 4 (C#), built purely from the Rust client: its asset bundles, prefabs, shaders data and map format.[/color]\n");
        sb.Append("[color=#999999]Loads Rust AssetBundles directly (BundleIO) + reads/writes .map (LZ4-framed protobuf).[/color]\n");
        AboutBugReport(sb);   // UiThemeAndWindows.cs

        H("Engine / Runtime");
        string gv = "unknown";
        try
        {
            var vi = Engine.GetVersionInfo();
            if (vi.TryGetValue("string", out var vsn)) gv = vsn.AsString();
            if (vi.TryGetValue("build_type", out var bt)) { var s = bt.AsString(); if (!string.IsNullOrEmpty(s)) gv += $" ({s})"; }
        }
        catch (System.Exception e) { gv = "unknown: " + e.Message; }
        K("Godot", gv);
        K("Renderer", $"{RenderingServer.GetCurrentRenderingDriverName()} · {RenderingServer.GetCurrentRenderingMethod()}");
        string fw;
        try { fw = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription; } catch { fw = System.Environment.Version.ToString(); }
        K(".NET", fw);
        K("OS", $"{OS.GetName()} {OS.GetVersion()} ({OS.GetVersionAlias()})");
        K("Display", $"{GetWindow().Size.X}x{GetWindow().Size.Y}");

        H("Client (Rust install)");
        K("Root", ClientRoot);
        K("Layout", ClientLayout.Describe(ClientRoot));   // ClientLayout.cs: Unity Bundles\ or Ferrite data\content\
        if (FerriteReady) K("Ferrite bridge", FerriteInfo);   // FerriteAssets.cs: packs / assets / prefabs / pool
        K("Bundles", $"{bundles.FileCount} SerializedFiles · {bundles.AssetCount:N0} indexed assets");
        K("String pool", $"{pool.Count:N0} id↔path entries");

        H("Current Map");
        if (_world == null || string.IsNullOrEmpty(MapFile)) { sb.Append("  [color=#999999](no map loaded)[/color]\n"); }
        else
        {
            K("File", System.IO.Path.GetFileName(MapFile));
            K("World size", $"{_heightSize} m · height res {_heightRes} · splat res {_splatRes}");
            K("Prefabs", $"{_world.prefabs.Count:N0} in file · {instances.Count:N0} live · {deletedMapIndices.Count} deleted · {_newPlacements.Count} new");
            K("Paths", $"{_world.paths.Count:N0}");
            K("Meshes", $"{meshCache.Count} unique built");
            K("Entities", $"npc {_npc.Count} · veh {_vehicle.Count} · io {_io.Count} · loot {_loot?.Count ?? 0} · vend {_vending?.Count ?? 0}");
        }

        H("About");
        sb.Append("  [color=#b9c7d6]RustBuild — a standalone Rust map editor built on Godot.\n");
        sb.Append("  Reads Rust game data directly from the installed client (Unity Bundles\\ or Ferrite data\\content\\).\n");
        sb.Append("  Rust/AssetBundles © Facepunch Studios.[/color]\n");
        AboutCredits(sb);   // FastQuit.cs: bmgjet GitHub reference credit
        return sb.ToString();
    }

    void ToggleAbout()
    {
        if (_aboutPanel == null) BuildAboutPanel();
        else { var rt = _aboutPanel.FindChild("AboutRt", true, false) as RichTextLabel; if (rt != null) rt.Text = AboutText(); }  // refresh live stats
        _aboutPanel.Visible = !_aboutPanel.Visible;
        GD.Print($"[about] panel visible={_aboutPanel.Visible}");
    }




    FileDialog _loadDlg;
    void OpenLoadDialog()
    {
        if (_loadDlg == null)
        {
            _loadDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Load Rust Map (.map)",
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenFile,
                Filters = new[] { "*.map ; Rust Map" },
            };
            _loadDlg.FileSelected += OnLoadFileSelected;
            AddChild(_loadDlg);
        }
        _loadDlg.PopupCenteredRatio(0.7f);
    }
    void OnLoadFileSelected(string f)
    {
        if (string.IsNullOrEmpty(f) || !f.EndsWith(".map", System.StringComparison.OrdinalIgnoreCase) && !IsScenePath(f))   // SceneImport.cs
        { GD.Print($"[load] ignored non-.map selection: {f}"); return; }
        AskUnsaved("Open another map", () => _ = ReloadMapAsync(f));   // UnsavedChanges.cs
    }

    void OpenLoadPrefabDialog()
    {
        if (_loadPrefabDlg == null)
        {
            _loadPrefabDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Load Custom Prefab (.prefab)",
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenFile,
                Filters = new[] { "*.prefab ; Custom Prefab" },
            };
            _loadPrefabDlg.FileSelected += OnLoadPrefabSelected;
            AddChild(_loadPrefabDlg);
        }
        _loadPrefabDlg.PopupCenteredRatio(0.7f);
    }
    FileDialog _wcDlg;
    void OpenWcDialog()
    {
        if (_wcDlg == null)
        {
            _wcDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Import World Creator (map.xml)",
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenFile,
                Filters = new[] { "*.xml ; World Creator XML" },
            };
            _wcDlg.FileSelected += (f) => { if (!string.IsNullOrEmpty(f)) AskUnsaved("Import a World Creator map", () => MapRebuildUi("Importing World Creator map…", () => ImportWorldCreator(f))); };   // SelectionPerf.cs
            AddChild(_wcDlg);
        }
        _wcDlg.PopupCenteredRatio(0.7f);
    }
    void OnLoadPrefabSelected(string f)
    {
        if (string.IsNullOrEmpty(f) || !f.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase))
        { GD.Print($"[custom] ignored non-.prefab selection: {f}"); return; }
        f = ImportCustomFile(f);   // copied into the custom prefabs folder with its sidecar textures
        if (LoadCustomGroup(f)) { _customMode = true; GD.Print("[custom] armed: LMB places group, Insert off, Esc cancels"); }
    }

    // ---- World Creator import -----------------------------------------------------------
    // Faithful a directory with map.xml
    // (<Surface Width Height MinHeight MaxHeight>) + heightmap.raw (u16 or u8, row-major) +
    // optional splatmap_00.tga / splatmap_01.tga (uncompressed 24/32bpp).
    // height01 = Lerp(minH, maxH, raw/max) / 1000  →  int16 blob = height01 * 32766.
    // splat: layer0..3 = R,G,B,A of map0; layer4..7 = R,G,B,A of map1; column flip on read
    // (tgaIdx = row*W + (W-col-1)); stored as 8 planar byte layers.
    void ImportWorldCreator(string xmlPath)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(xmlPath);
            var xml = System.Xml.Linq.XDocument.Load(xmlPath);
            var surf = System.Linq.Enumerable.FirstOrDefault(xml.Descendants("Surface"));
            if (surf == null) { GD.Print("[wc] no <Surface> element in XML"); ShowNotice("Import World Creator map", "This file has no <Surface> element: it is not a World Creator map.xml."); return; }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            int size = (int)float.Parse((string)surf.Attribute("Width"), ci);
            float hs = float.Parse((string)surf.Attribute("Height"), ci);
            float minF = float.Parse((string)surf.Attribute("MinHeight"), ci);
            float maxF = float.Parse((string)surf.Attribute("MaxHeight"), ci);
            int minH = (int)System.Math.Round(hs * minF);
            int maxH = (int)System.Math.Round(minH + hs * (maxF - minF));
            int worldSize = System.Math.Clamp(size, 1000, 6000); // importer: Mathf.Clamp(size,1000,6000)

            var rawPath = System.IO.Path.Combine(dir, "heightmap.raw");
            if (!System.IO.File.Exists(rawPath)) { GD.Print("[wc] missing heightmap.raw"); ShowNotice("Import World Creator map", "heightmap.raw was not found next to the XML file."); return; }
            var raw = System.IO.File.ReadAllBytes(rawPath);
            int hres = (int)System.Math.Round(System.Math.Sqrt(raw.Length / 2.0));
            bool bit16 = hres * hres * 2 == raw.Length;
            if (!bit16)
            {
                hres = (int)System.Math.Round(System.Math.Sqrt(raw.Length));
                if (hres * hres != raw.Length) { GD.Print($"[wc] heightmap.raw size {raw.Length} is not a square u8/u16 grid"); ShowNotice("Import World Creator map", "heightmap.raw is not a square 8-bit or 16-bit height map."); return; }
            }
            var height = new short[hres * hres];
            for (int i = 0; i < hres; i++)
                for (int j = 0; j < hres; j++)
                {
                    double norm;
                    if (bit16) { int o = (i * hres + j) * 2; norm = (raw[o] | (raw[o + 1] << 8)) / 65535.0; }
                    else norm = raw[i * hres + j] / 255.0;
                    float h01 = (float)(minH + (maxH - minH) * norm) / 1000f;
                    height[i * hres + j] = (short)System.Math.Round(System.Math.Clamp(h01, 0f, 1f) * 32766.0);
                }
            var hbytes = new byte[hres * hres * 2];
            System.Buffer.BlockCopy(height, 0, hbytes, 0, hbytes.Length);

            byte[] splat = null; int sr = 0;
            var t0 = System.IO.Path.Combine(dir, "splatmap_00.tga");
            var t1 = System.IO.Path.Combine(dir, "splatmap_01.tga");
            if (System.IO.File.Exists(t0) && System.IO.File.Exists(t1))
            {
                var p0 = ReadTgaRgba(t0, out int w0, out int hh0);
                var p1 = ReadTgaRgba(t1, out int w1, out int hh1);
                if (p0 != null && p1 != null && w0 == hh0 && w1 == hh1 && w0 == w1)
                {
                    sr = w0;
                    int plane = sr * sr;
                    splat = new byte[8 * plane];
                    for (int z = 0; z < sr; z++)
                        for (int c = 0; c < sr; c++)
                        {
                            int tgaIdx = z * sr + (sr - c - 1); // column flip
                            int o = z * sr + c;
                            splat[0 * plane + o] = p0[tgaIdx * 4 + 2]; // R
                            splat[1 * plane + o] = p0[tgaIdx * 4 + 1]; // G
                            splat[2 * plane + o] = p0[tgaIdx * 4 + 0]; // B
                            splat[3 * plane + o] = p0[tgaIdx * 4 + 3]; // A
                            splat[4 * plane + o] = p1[tgaIdx * 4 + 2];
                            splat[5 * plane + o] = p1[tgaIdx * 4 + 1];
                            splat[6 * plane + o] = p1[tgaIdx * 4 + 0];
                            splat[7 * plane + o] = p1[tgaIdx * 4 + 3];
                        }
                }
                else GD.Print("[wc] splatmaps unreadable/mismatched — importing without splat");
            }

            var maps = new List<MapData>
            {
                new MapData { name = "height", data = hbytes },
                new MapData { name = "terrain", data = hbytes }, // Rust save writes the same array twice
                new MapData { name = "water", data = new byte[hres * hres * 2] },
            };
            if (splat == null) { sr = System.Math.Max(512, hres - 1); splat = new byte[8 * sr * sr]; System.Array.Fill(splat, (byte)255, 4 * sr * sr, sr * sr); }   // no splatmaps: Grass, as on a new map
            var biome = new byte[5 * sr * sr]; System.Array.Fill(biome, (byte)255, sr * sr, sr * sr);   // Temperate
            // Ocean / Offshore where the terrain is under the sea, else there is no water at all
            var topo = new int[sr * sr];
            for (int z = 0; z < sr; z++)
                for (int c = 0; c < sr; c++)
                {
                    float y = height[(int)((z + 0.5f) / sr * (hres - 1) + 0.5f) * hres + (int)((c + 0.5f) / sr * (hres - 1) + 0.5f)] / 32766f * MaxH + YOff;
                    if (y < 0f) topo[z * sr + c] = y < -30f ? 1 << 7 | 1 << 18 : 1 << 7;
                }
            var tbytes = new byte[4 * sr * sr]; System.Buffer.BlockCopy(topo, 0, tbytes, 0, tbytes.Length);
            maps.Add(new MapData { name = "splat", data = splat });
            maps.Add(new MapData { name = "alpha", data = FilledBytes(sr * sr, 255) });
            maps.Add(new MapData { name = "biome", data = biome });
            maps.Add(new MapData { name = "topology", data = tbytes });
            var w = new WorldData
            {
                size = (uint)worldSize,
                maps = maps,
                prefabs = new List<PrefabData>(),
                paths = new List<PathData>(),
            };
            GD.Print($"[wc] import '{System.IO.Path.GetFileName(xmlPath)}' xmlSize={size} worldSize={worldSize} minH={minH} maxH={maxH} height={hres}x{hres} {(bit16 ? "u16" : "u8")} splatRes={sr}");
            ReloadFromWorld(w, System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(xmlPath) + ".map"));
        }
        catch (System.Exception e) { GD.Print($"[wc] import failed: {e.Message}"); ShowNotice("Import World Creator map", "The import failed:\n" + e.Message); }
    }

    // Uncompressed TGA reader : header at 12 (w,h int16; bpp byte), pixels BGRA/BGR.
    byte[] ReadTgaRgba(string path, out int width, out int height)
    {
        width = height = 0;
        var b = System.IO.File.ReadAllBytes(path);
        if (b.Length < 18) return null;
        width = b[12] | (b[13] << 8);
        height = b[14] | (b[15] << 8);
        int bpp = b[16];
        if (bpp != 32 && bpp != 24) return null;
        int n = width * height;
        var rgba = new byte[n * 4];
        int pos = 18, step = bpp / 8;
        for (int i = 0; i < n && pos + step <= b.Length; i++)
        {
            rgba[i * 4 + 0] = b[pos + 0];
            rgba[i * 4 + 1] = b[pos + 1];
            rgba[i * 4 + 2] = b[pos + 2];
            rgba[i * 4 + 3] = bpp == 32 ? b[pos + 3] : (byte)255;
            pos += step;
        }
        return rgba;
    }

    // Synthesizes a deterministic World Creator export and imports it (harness-verifiable).
    void DebugWorldCreator()
    {
        try
        {
            var dir = System.IO.Path.Combine(UserDataDir, "wcexport");
            System.IO.Directory.CreateDirectory(dir);
            int hres = 65, sres = 64;
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "map.xml"),
                "<WorldCreator><Surface Width=\"4096\" Height=\"1000\" MinHeight=\"0.4\" MaxHeight=\"0.6\" /></WorldCreator>");
            var raw = new byte[hres * hres * 2];
            for (int i = 0; i < hres; i++)
                for (int j = 0; j < hres; j++)
                {
                    ushort u = (ushort)(i * 1000 + j * 10); // (0,0)=0, (64,64)=64640
                    raw[(i * hres + j) * 2] = (byte)(u & 0xFF);
                    raw[(i * hres + j) * 2 + 1] = (byte)(u >> 8);
                }
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "heightmap.raw"), raw);
            var t0 = new byte[18 + sres * sres * 4];
            t0[12] = (byte)(sres & 0xFF); t0[13] = (byte)(sres >> 8);
            t0[14] = (byte)(sres & 0xFF); t0[15] = (byte)(sres >> 8);
            t0[16] = 32; t0[17] = 0x28;
            for (int r = 0; r < sres; r++)
                for (int c = 0; c < sres; c++)
                {
                    int p = 18 + (r * sres + c) * 4;
                    t0[p + 0] = 0;                    // B
                    t0[p + 1] = (byte)(c < 32 ? 255 : 0); // G → layer1 Snow where col<32
                    t0[p + 2] = (byte)(r < 32 ? 255 : 0); // R → layer0 Dirt where row<32
                    t0[p + 3] = 0;
                }
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "splatmap_00.tga"), t0);
            var t1 = new byte[18 + sres * sres * 4];
            t1[12] = (byte)(sres & 0xFF); t1[13] = (byte)(sres >> 8);
            t1[14] = (byte)(sres & 0xFF); t1[15] = (byte)(sres >> 8);
            t1[16] = 32; t1[17] = 0x28;
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "splatmap_01.tga"), t1);

            ImportWorldCreator(System.IO.Path.Combine(dir, "map.xml"));

            // numeric checks against hand-computed expectations
            int exp00 = (int)System.Math.Round(System.Math.Clamp(400f / 1000f, 0f, 1f) * 32766.0);           // raw 0 → h01 0.4 → 13106
            int expLast = (int)System.Math.Round(System.Math.Clamp((400f + 200f * (64640 / 65535.0)) / 1000f, 0f, 1f) * 32766.0); // 19570
            int got00 = _heightRaw != null ? _heightRaw[0] : -1;
            int gotLast = _heightRaw != null ? _heightRaw[_heightRaw.Length - 1] : -1;
            int plane = _splatRes * _splatRes;
            int l0z0 = _splat != null ? _splat[0 * plane + 0] : -1;          // row 0 <32 → 255
            int l0z63 = _splat != null ? _splat[0 * plane + 63 * _splatRes] : -1; // row 63 → 0
            int l1c40 = _splat != null ? _splat[1 * plane + 40] : -1;        // col 40 → tgaCol 23 <32 → 255
            int l1c10 = _splat != null ? _splat[1 * plane + 10] : -1;        // col 10 → tgaCol 53 → 0
            GD.Print($"[wc] CHECK height[0]={got00} (exp {exp00}) height[last]={gotLast} (exp {expLast}) splatRes={_splatRes} l0(z0)={l0z0} (exp 255) l0(z63)={l0z63} (exp 0) l1(c40)={l1c40} (exp 255) l1(c10)={l1c10} (exp 0)");
        }
        catch (System.Exception e) { GD.Print($"[wc] debug failed: {e.Message}"); }
    }

    // ---- Create New Map ----
    // Faithful semantics: empty world of chosen size (no prefabs/paths), height filled with base-height,
    // default terrain layers (Grass splat / Temperate biome), opaque alpha, zero topology/water. 
    // New map builds an empty WorldData from mapSizeInput + base-height slider then StartLoad.
    // Alpha map 255 = terrain visible (0 carves a hole); new/blank maps must be fully opaque.
    static byte[] FilledBytes(int n, byte v) { var a = new byte[n]; System.Array.Fill(a, v); return a; }

    // Empty Rust world (flat baseY, Grass splat, Temperate biome) — used by New Map and by boot with no map found.
    WorldData MakeEmptyWorld(int size, float baseY)
    {
        int hres = size >= 8192 ? 4097 : 2049;   // Rust convention ~2 m/sample (NZNaval 8192 -> 4097)
        int sr = 2048;                            // splat/biome/alpha/topo res (NZNaval convention)
        if (_emptyHres > 0) { hres = _emptyHres; sr = _emptySr > 0 ? _emptySr : hres - 1; }   // CustomPrefabEditor.cs: the custom prefab's own texel size
        short sv = (short)System.Math.Round(System.Math.Clamp((baseY - YOff) / MaxH, 0f, 1f) * 32766.0);
        var hshort = new short[hres * hres];
        for (int i = 0; i < hshort.Length; i++) hshort[i] = sv;
        var hbytes = new byte[hshort.Length * 2];
        System.Buffer.BlockCopy(hshort, 0, hbytes, 0, hbytes.Length);
        var splat = new byte[8 * sr * sr];
        int plane = sr * sr;
        for (int i = 0; i < plane; i++) splat[4 * plane + i] = 255;   // Grass (layer 4) everywhere
        var biome = new byte[5 * sr * sr];
        for (int i = 0; i < plane; i++) biome[1 * plane + i] = 255;   // Temperate (layer 1) everywhere
        var maps = new List<MapData>
        {
            new MapData { name = "height", data = hbytes },
            new MapData { name = "terrain", data = hbytes }, // Rust save writes the same array twice
            new MapData { name = "water", data = new byte[hres * hres * 2] },
            new MapData { name = "splat", data = splat },
            new MapData { name = "alpha", data = FilledBytes(sr * sr, 255) },
            new MapData { name = "biome", data = biome },
            new MapData { name = "topology", data = new byte[4 * sr * sr] },
        };
        return new WorldData { size = (uint)size, maps = maps, prefabs = new List<PrefabData>(), paths = new List<PathData>() };
    }

    void NewMap(int size, float baseY)
    {
        var w = MakeEmptyWorld(size, baseY);
        var dir = System.IO.Path.Combine(UserDataDir, "newmaps");
        System.IO.Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, $"new_{size}_{System.DateTime.Now:yyyyMMdd_HHmmss}.map");
        GD.Print($"[newmap] size={size} baseY={baseY} path={path}");
        HideStartMenu();
        if (_newMapPanel != null) _newMapPanel.Visible = false;
        ShowLoading("Creating new map…");
        ReloadFromWorld(w, path);
        _unsavedKept = true;   // UnsavedChanges.cs: a blank map without edits is nothing to save
        HideLoading();
    }



    // ---- procedural noise terrain generator ----
    // 7 noise layers
    // (Shape/Base/Lakes/Dunes/Plains/Hills/Mountains), each exposing Octaves/Frequency/Amplitude/Offset, plus a seed and a
    // border falloff. This is a faithful CPU equivalent using Godot's FastNoiseLite (Perlin fBm): the same per-layer control
    // surface, composed additively into the heightmap. Frequencies are cycles-per-metre (0.0008 ≈ 1250 m continent swell).
    void ReadNoiseParams(int i, out int oct, out float freq, out float amp, out float off)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        oct = int.TryParse(_noiseOct[i].Text, out var o) ? o : NoiseOct[i];
        freq = float.TryParse(_noiseFreq[i].Text, System.Globalization.NumberStyles.Float, ci, out var f) ? f : NoiseFreq[i];
        amp = float.TryParse(_noiseAmp[i].Text, System.Globalization.NumberStyles.Float, ci, out var a) ? a : NoiseAmp[i];
        off = float.TryParse(_noiseOff[i].Text, System.Globalization.NumberStyles.Float, ci, out var p) ? p : NoiseOff[i];
    }

    void GenerateNoiseTerrain(uint seed)
    {
        if (_heightRaw == null) { GD.Print("[noise] no heightmap loaded"); return; }
        int res = _heightRes, size = _heightSize;
        float half = size * 0.5f, borderFalloff = 400f;
        int genRes = System.Math.Min(res, 1024);          // compute at <=1024² then bilinear-upsample (heightmap is smooth)
        float step = size / (genRes - 1);
        var acc = new float[genRes * genRes];
        var noises = new FastNoiseLite[7];
        for (int L = 0; L < 7; L++)
        {
            ReadNoiseParams(L, out int oct, out float freq, out float amp, out float off);
            if (amp <= 0f) { noises[L] = null; continue; }
            var fn = new FastNoiseLite { NoiseType = FastNoiseLite.NoiseTypeEnum.Perlin, FractalType = FastNoiseLite.FractalTypeEnum.Fbm };
            fn.FractalOctaves = System.Math.Clamp(oct, 1, 16);
            fn.Frequency = System.Math.Max(1e-6f, freq);
            fn.Seed = (int)(seed + (uint)(L * 1013));
            noises[L] = fn;
        }
        float min = float.MaxValue, max = float.MinValue;
        for (int gj = 0; gj < genRes; gj++)
        {
            float wz = -half + gj * step;
            for (int gi = 0; gi < genRes; gi++)
            {
            float wx = -half + gi * step;
                float sum = 0f;
                for (int L = 0; L < 7; L++)
                {
                    if (noises[L] == null) continue;
                    ReadNoiseParams(L, out _, out _, out float amp, out float off);
                    sum += amp * noises[L].GetNoise2D(wx + off, wz - off);
                }
                // border falloff: push the outer borderFalloff-metre ring toward 0 (ocean rim), smoothstep
                float edge = System.Math.Min(System.Math.Min(wx + half, half - wx), System.Math.Min(wz + half, half - wz));
                if (edge < borderFalloff) { float t = System.Math.Clamp(edge / borderFalloff, 0f, 1f); sum *= t * t * (3f - 2f * t); }
                acc[gj * genRes + gi] = sum;
                if (sum < min) min = sum; if (sum > max) max = sum;
            }
        }
        float range = max - min; if (range < 1e-6f) range = 1f;
        var olds = (short[])_heightRaw.Clone();
        for (int j = 0; j < res; j++)
        {
            float gy = (float)j * (genRes - 1) / (res - 1);
            int y0 = (int)gy, y1 = System.Math.Min(y0 + 1, genRes - 1); float ty = gy - y0;
            for (int i = 0; i < res; i++)
            {
                float gx = (float)i * (genRes - 1) / (res - 1);
                int x0 = (int)gx, x1 = System.Math.Min(x0 + 1, genRes - 1); float tx = gx - x0;
                float a = acc[y0 * genRes + x0], b = acc[y0 * genRes + x1], c = acc[y1 * genRes + x0], d = acc[y1 * genRes + x1];
                float u = (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
                u = (u - min) / range;
                _heightRaw[j * res + i] = (short)System.Math.Round(System.Math.Clamp(u, 0f, 1f) * 32766.0);
            }
        }
        RecomputeDecimated();
        RebuildHeightRegion(0, _chunksX - 1, 0, _chunksX - 1);
        BuildMinimap();
        Push(new HeightmapOp(this, olds, (short[])_heightRaw.Clone()));
        GD.Print($"[noise] generated seed={seed} res={res} genRes={genRes} raw[{min:F2}..{max:F2}] undo={_undoTop}/{_undoStack.Count}");
    }

    void RandomizeNoise()
    {
        var rng = new System.Random(unchecked((int)System.DateTime.Now.Ticks));
        for (int i = 0; i < 7; i++)
        {
            _noiseOct[i].Text = rng.Next(2, 9).ToString();
            _noiseFreq[i].Text = (NoiseFreq[i] * (float)(rng.NextDouble() * 3.0 + 0.3)).ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture);
            _noiseAmp[i].Text = (NoiseAmp[i] * (float)(rng.NextDouble() * 1.6 + 0.2)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            // offset kept (designer-controlled domain shift) Randomize which preserves Offset
        }
        GD.Print("[noise] randomized layer params");
    }

    // ---- Procedural-terrain presets: apply built-in named sets + save/load user sets to JSON ----
    void ApplyNoiseArrays(int[] oct, float[] freq, float[] amp, float[] off)
    {
        for (int i = 0; i < 7; i++)
        {
            _noiseOct[i].Text = oct[i].ToString();
            _noiseFreq[i].Text = freq[i].ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture);
            _noiseAmp[i].Text = amp[i].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            _noiseOff[i].Text = off[i].ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    void ApplyNoisePreset(int ix)
    {
        if (_noisePanel == null) BuildNoisePanel();
        if (ix < 0 || ix >= NoisePresets.Length) return;
        var p = NoisePresets[ix];
        ApplyNoiseArrays(p.oct, p.freq, p.amp, p.off);
        GD.Print($"[noise] preset applied: {p.name}");
    }

    void SaveNoisePreset(string name)
    {
        if (_noisePanel == null) BuildNoisePanel();
        name = SanitizeName(string.IsNullOrWhiteSpace(name) ? "preset" : name.Trim());
        try
        {
            System.IO.Directory.CreateDirectory(NoisePresetDir);
            var d = new Godot.Collections.Dictionary
            {
                ["name"] = name,
                ["oct"] = ArrToGodotArray(_noiseOct.Select(e => (float)ParseIntSafe(e.Text, NoiseOct[0])).ToArray()),
                ["freq"] = ArrToGodotArray(_noiseFreq.Select(e => ParseFloatSafe(e.Text, 0f)).ToArray()),
                ["amp"] = ArrToGodotArray(_noiseAmp.Select(e => ParseFloatSafe(e.Text, 0f)).ToArray()),
                ["off"] = ArrToGodotArray(_noiseOff.Select(e => ParseFloatSafe(e.Text, 0f)).ToArray()),
            };
            string json = Json.Stringify(new Godot.Collections.Dictionary { ["preset"] = d }, "\t");
            string path = System.IO.Path.Combine(NoisePresetDir, name + ".json");
            System.IO.File.WriteAllText(path, json);
            GD.Print($"[noise] preset saved: {path}");
        }
        catch (System.Exception ex) { GD.Print($"[noise] preset save failed: {ex.Message}"); }
    }

    bool LoadNoisePreset(string name)
    {
        if (_noisePanel == null) BuildNoisePanel();
        name = SanitizeName((name ?? "").Trim());
        string path = System.IO.Path.Combine(NoisePresetDir, name + ".json");
        if (!System.IO.File.Exists(path)) { GD.Print($"[noise] preset not found: {path}"); return false; }
        try
        {
            Variant val = Json.ParseString(System.IO.File.ReadAllText(path));
            Godot.Collections.Dictionary root;
            try { root = val.AsGodotDictionary(); } catch { root = null; }
            if (root == null || !root.TryGetValue("preset", out Variant pv)) { GD.Print("[noise] preset file malformed"); return false; }
            var d = pv.AsGodotDictionary();
            ApplyNoiseArrays(GodotArrayToInt(d["oct"]), GodotArrayToFloat(d["freq"]), GodotArrayToFloat(d["amp"]), GodotArrayToFloat(d["off"]));
            GD.Print($"[noise] preset loaded: {name}");
            return true;
        }
        catch (System.Exception ex) { GD.Print($"[noise] preset load failed: {ex.Message}"); return false; }
    }

    static Godot.Collections.Array ArrToGodotArray(float[] a) { var g = new Godot.Collections.Array(); foreach (var v in a) g.Add(v); return g; }
    static int[] GodotArrayToInt(Variant v) { var a = v.AsGodotArray(); var r = new int[a.Count]; for (int i = 0; i < a.Count; i++) r[i] = (int)a[i].AsDouble(); return r; }
    static float[] GodotArrayToFloat(Variant v) { var a = v.AsGodotArray(); var r = new float[a.Count]; for (int i = 0; i < a.Count; i++) r[i] = (float)a[i].AsDouble(); return r; }
    static int ParseIntSafe(string s, int dflt) => int.TryParse(s, out var v) ? v : dflt;
    static float ParseFloatSafe(string s, float dflt) => float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : dflt;


    public void ToggleNoisePanel()
    {
        if (_noisePanel == null) BuildNoisePanel();
        _noisePanel.Visible = !_noisePanel.Visible;
        GD.Print($"[noise] panel {_noisePanel.Visible}");
    }

    void BuildNoisePanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _noisePanel = new PanelContainer { Name = "NoisePanel", Position = new Vector2(600, 64), Size = new Vector2(470, System.Math.Min(vs.Y - 120, 640)), Visible = false };
        _noiseWin = MakeFloating(_noisePanel, "Procedural Terrain (noise)", 470, 680);
        var outer = new VBoxContainer();
        _noisePanel.AddChild(outer);
        outer.AddChild(new Label { Text = "PROCEDURAL TERRAIN (noise)" });
        var seedRow = new HBoxContainer();
        seedRow.AddChild(new Label { Text = "Seed" });
        _noiseSeed = new LineEdit { Text = "69", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        seedRow.AddChild(_noiseSeed);
        var rnd = new Button { Text = "Randomize" }; rnd.Pressed += RandomizeNoise; seedRow.AddChild(rnd);
        var gen = new Button { Text = "Generate" }; gen.Pressed += () => { uint s = uint.TryParse(_noiseSeed.Text, out var v) ? v : 69u; GenerateNoiseTerrain(s); }; seedRow.AddChild(gen);
        outer.AddChild(seedRow);
        var presetRow = new HBoxContainer();
        presetRow.AddChild(new Label { Text = "Preset" });
        var presetOpt = new OptionButton();
        foreach (var p in NoisePresets) presetOpt.AddItem(p.name);
        presetOpt.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        presetRow.AddChild(presetOpt);
        var applyP = new Button { Text = "Apply" }; applyP.Pressed += () => ApplyNoisePreset(presetOpt.Selected); presetRow.AddChild(applyP);
        outer.AddChild(presetRow);
        var presetRow2 = new HBoxContainer();
        var presetName = new LineEdit { PlaceholderText = "preset name", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        presetRow2.AddChild(presetName);
        var saveP = new Button { Text = "Save" }; saveP.Pressed += () => SaveNoisePreset(presetName.Text); presetRow2.AddChild(saveP);
        var loadP = new Button { Text = "Load" }; loadP.Pressed += () => LoadNoisePreset(presetName.Text); presetRow2.AddChild(loadP);
        outer.AddChild(presetRow2);
        var hdr = new HBoxContainer();
        hdr.AddChild(new Label { Text = "Layer", CustomMinimumSize = new Vector2(84, 0) });
        foreach (var c in new[] { "Oct", "Freq", "Amp", "Off" }) hdr.AddChild(new Label { Text = c, CustomMinimumSize = new Vector2(84, 0) });
        outer.AddChild(hdr);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        outer.AddChild(scroll);
        var list = new VBoxContainer();
        scroll.AddChild(list);
        for (int i = 0; i < 7; i++)
        {
            var row = new HBoxContainer();
            row.AddChild(new Label { Text = NoiseLayerNames[i], CustomMinimumSize = new Vector2(84, 0) });
            _noiseOct[i] = new LineEdit { Text = NoiseOct[i].ToString(), CustomMinimumSize = new Vector2(84, 0) };
            _noiseFreq[i] = new LineEdit { Text = NoiseFreq[i].ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture), CustomMinimumSize = new Vector2(84, 0) };
            _noiseAmp[i] = new LineEdit { Text = NoiseAmp[i].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), CustomMinimumSize = new Vector2(84, 0) };
            _noiseOff[i] = new LineEdit { Text = NoiseOff[i].ToString("0", System.Globalization.CultureInfo.InvariantCulture), CustomMinimumSize = new Vector2(84, 0) };
            row.AddChild(_noiseOct[i]); row.AddChild(_noiseFreq[i]); row.AddChild(_noiseAmp[i]); row.AddChild(_noiseOff[i]);
            list.AddChild(row);
        }
    }


    // ---- capture a WORLD REGION (circle) of placed prefabs into a reusable brush ----
    // A selection circle (center + radius + fade) captures
    // terrain layers + roads + prefabs within it. This port captures the PREFABS within the circle (the
    // terrain-layer capture is the GPU-shader half, deferred). Reuses the custom .prefab brush format.
    string CaptureRegionBrush(float cx, float cz, float radius)
    {
        if (_heightRaw == null) { GD.Print("[region] no terrain loaded"); return null; }
        float groundY = SampleTerrain(cx, cz);
        var origin = new Vector3(cx, groundY, -cz);   // Unity-space circle center = brush origin
        var file = new PrefabBrushFile();
        float r2 = radius * radius;
        foreach (var ins in instances)
        {
            if (ins.Deleted || ins.Node == null || !GodotObject.IsInstanceValid(ins.Node)) continue;
            var gp = ins.Node.GlobalPosition;
            float dx = gp.X - cx, dz = gp.Z - cz;
            if (dx * dx + dz * dz > r2) continue;
            uint id;
            if (ins.MapIndex >= 0) id = _world.prefabs[ins.MapIndex].id;
            else if (!pathToId.TryGetValue(ins.NewPath, out id)) id = pool.TryGetId(ins.NewPath) ?? 0u;
            if (id == 0u) continue;
            var xf = ins.Node.GlobalTransform;
            var p = new Vector3(xf.Origin.X, xf.Origin.Y, -xf.Origin.Z) - origin;
            UnityRotScale(xf.Basis, out var e, out var s);
            file.prefabs.Add(new PrefabData
            {
                category = ins.Orig?.category ?? "Decor", id = id,
                position = new VectorData(p.X, p.Y, p.Z),
                rotation = new VectorData(e.X, e.Y, e.Z),
                scale = new VectorData(s.X, s.Y, s.Z),
            });
        }
        CaptureBrushTerrain(file, cx, cz, radius);
        if (file.prefabs.Count == 0 && !file.HasTerrain) { GD.Print($"[region] nothing within {radius:F0}m of ({cx:F0},{cz:F0})"); return null; }
        string path = System.IO.Path.Combine(CustomPrefabDir, $"region_{System.DateTime.Now:yyyyMMdd_HHmmss}.prefab");
        PrefabFile.Save(path, file);
        string extra = "";
        if (file.HasBiome) extra += $" biome{file.terrBiomeChannels}";
        if (file.HasAlpha) extra += " alpha";
        if (file.HasTopo) extra += " topo";
        GD.Print($"[region] captured {file.prefabs.Count} prefab(s){(file.HasTerrain ? $" + terrain {file.terrSide}² ({file.terrMeters:F0}m{extra})" : "")} within {radius:F0}m of ({cx:F0},{cz:F0}) -> {System.IO.Path.GetFileName(path)}");
        return path;
    }

    // Capture the terrain (height + splat) inside the circle into the brush as a square grid at
    // full-res height spacing (splat sampled nearest). Returns true if a grid was written.
    bool CaptureBrushTerrain(PrefabBrushFile file, float cx, float cz, float radius)
    {
        if (_heightRaw == null || _heightRes < 2) return false;
        int res = _heightRes;
        float mpsH = _heightSize / (float)(res - 1), half = _heightSize * 0.5f;
        int R = (int)System.Math.Ceiling(radius / mpsH);
        if (R < 1) R = 1;
        int side = 2 * R + 1;
        var h = new byte[side * side * 2];
        bool haveSplat = _splat != null && _splatRes >= 2;
        int sr = _splatRes, plane = sr * sr;
        float mpsS = haveSplat ? _splatSize / (float)sr : 0f, halfS = _splatSize * 0.5f;
        var sp = haveSplat ? new byte[side * side * 8] : null;
        // Extra layers captured on the SAME grid (nearest source texel per cell).
        bool haveBiome = _biomeMap?.data != null && _biomeRes >= 2;
        int br = _biomeRes, bplane = br * br, bch = _biomeChannels;
        float mpsB = haveBiome ? _heightSize / (float)br : 0f;
        var bm = haveBiome ? new byte[side * side * bch] : null;
        bool haveAlpha = _alphaMap?.data != null && _alphaRes >= 2;
        int ar = _alphaRes; float mpsA = haveAlpha ? _heightSize / (float)ar : 0f;
        var al = haveAlpha ? new byte[side * side] : null;
        bool haveTopo = _topo != null && _topoRes >= 2;
        int tr = _topoRes; float mpsT = haveTopo ? _heightSize / (float)tr : 0f;
        var tp = haveTopo ? new byte[side * side * 4] : null;
        for (int gi = 0; gi < side; gi++)
        {
            float wz = cz + (gi - R) * mpsH;
            int ci = (int)System.Math.Round((wz + half) / mpsH);
            for (int gj = 0; gj < side; gj++)
            {
                float wx = cx + (gj - R) * mpsH;
                int cj = (int)System.Math.Round((wx + half) / mpsH);
                short hv = (ci < 0 || ci >= res || cj < 0 || cj >= res) ? (short)0 : _heightRaw[ci * res + cj];
                int ho = (gi * side + gj) * 2;
                h[ho] = (byte)(hv & 0xff); h[ho + 1] = (byte)((hv >> 8) & 0xff);
                int cell = gi * side + gj;
                if (haveSplat)
                {
                    int cc = (int)System.Math.Round((wx + halfS) / mpsS), cr = (int)System.Math.Round((wz + halfS) / mpsS);
                    int b = (cr < 0 || cr >= sr || cc < 0 || cc >= sr) ? -1 : cr * sr + cc;
                    int so = cell * 8;
                    for (int j = 0; j < 8; j++) sp[so + j] = b < 0 ? (byte)0 : _splat[j * plane + b];
                }
                if (haveBiome)
                {
                    int bc = (int)System.Math.Round((wx + half) / mpsB), brr = (int)System.Math.Round((wz + half) / mpsB);
                    int b = (brr < 0 || brr >= br || bc < 0 || bc >= br) ? -1 : brr * br + bc;
                    int bo = cell * bch;
                    for (int j = 0; j < bch; j++) bm[bo + j] = b < 0 ? (byte)0 : _biomeMap.data[j * bplane + b];
                }
                if (haveAlpha)
                {
                    int ac = (int)System.Math.Round((wx + half) / mpsA), arr = (int)System.Math.Round((wz + half) / mpsA);
                    al[cell] = (arr < 0 || arr >= ar || ac < 0 || ac >= ar) ? (byte)0 : _alphaMap.data[arr * ar + ac];
                }
                if (haveTopo)
                {
                    int tc = (int)System.Math.Round((wx + half) / mpsT), trr = (int)System.Math.Round((wz + half) / mpsT);
                    int v = (trr < 0 || trr >= tr || tc < 0 || tc >= tr) ? 0 : _topo[trr * tr + tc];
                    int to = cell * 4;
                    tp[to] = (byte)(v & 0xff); tp[to + 1] = (byte)((v >> 8) & 0xff);
                    tp[to + 2] = (byte)((v >> 16) & 0xff); tp[to + 3] = (byte)((v >> 24) & 0xff);
                }
            }
        }
        file.terrSide = side;
        file.terrMeters = (side - 1) * mpsH;
        file.terrHeight = h;
        file.terrSplat = sp ?? System.Array.Empty<byte>();
        file.terrBiomeChannels = haveBiome ? bch : 0;
        file.terrBiome = bm ?? System.Array.Empty<byte>();
        file.terrAlpha = al ?? System.Array.Empty<byte>();
        file.terrTopo = tp ?? System.Array.Empty<byte>();
        return true;
    }

    void CaptureRegionAtScreen(Vector2 mouse)
    {
        if (_cam == null) return;
        var o = _cam.ProjectRayOrigin(mouse); var d = _cam.ProjectRayNormal(mouse);
        if (!RayTerrain(o, d, out var hit)) { GD.Print("[region] no terrain under cursor"); return; }
        float r = float.TryParse(_regionRadius?.Text, out var v) ? v : 100f;
        string path = CaptureRegionBrush(hit.X, hit.Z, r);
        if (path != null && LoadCustomGroup(path))
        {
            _customMode = true;
            if (_regionStatus != null) _regionStatus.Text = $"captured {_customGroup.Count} prefabs — LMB places group, Esc off";
            GD.Print("[region] armed: LMB places captured group, Esc/Insert off");
        }
    }

    public void ToggleRegionPanel()
    {
        if (_regionPanel == null) BuildRegionPanel();
        _regionPanel.Visible = !_regionPanel.Visible;
        GD.Print($"[region] panel {_regionPanel.Visible}");
    }

    void BuildRegionPanel()
    {
        var vs = GetViewport().GetVisibleRect().Size;
        _regionPanel = new PanelContainer { Name = "RegionPanel", Position = new Vector2(600, 64), Size = new Vector2(360, 150), Visible = false };
        _regionWin = MakeFloating(_regionPanel, "Capture Region", 360, 190);
        var box = new VBoxContainer();
        _regionPanel.AddChild(box);
        box.AddChild(new Label { Text = "CAPTURE REGION → PREFAB BRUSH" });
        box.AddChild(new Label { Text = "Click a point on the map; every placed prefab AND the terrain (height, texture, biome, alpha, topology) within the radius is saved as a reusable group you can stamp elsewhere." });
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = "Radius (m)" });
        _regionRadius = new LineEdit { Text = "100", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddChild(_regionRadius);
        var cap = new Button { Text = "Pick point on map" }; cap.Pressed += () => ToggleRegionPick(cap); row.AddChild(cap);   // CaptureRegionAndDrop.cs: next click in the view
        box.AddChild(row);
        _regionStatus = new Label { Text = "", Modulate = new Color(0.6f, 1f, 0.7f) };
        box.AddChild(_regionStatus);
    }


    // Read topology bitmask / alpha byte at a world XZ (for the region-clone debug probe).
    int TopoAtWorld(float wx, float wz)
    {
        if (_topo == null || _topoRes < 2) return -1;
        float mps = _heightSize / (float)_topoRes, h = _heightSize * 0.5f;
        int c = System.Math.Clamp((int)System.Math.Round((wx + h) / mps), 0, _topoRes - 1);
        int r = System.Math.Clamp((int)System.Math.Round((wz + h) / mps), 0, _topoRes - 1);
        return _topo[r * _topoRes + c];
    }
    int AlphaAtWorld(float wx, float wz)
    {
        if (_alphaMap?.data == null || _alphaRes < 2) return -1;
        float mps = _heightSize / (float)_alphaRes, h = _heightSize * 0.5f;
        int c = System.Math.Clamp((int)System.Math.Round((wx + h) / mps), 0, _alphaRes - 1);
        int r = System.Math.Clamp((int)System.Math.Round((wz + h) / mps), 0, _alphaRes - 1);
        return _alphaMap.data[r * _alphaRes + c];
    }

    // ---- PATH TOOLS panel ----------------------------------------
    public void TogglePathPanel()
    {
        if (_pathPanel == null) BuildPathPanel();
        _pathPanel.Visible = !_pathPanel.Visible;
        if (_pathPanel.Visible) UpdatePathStatus();
        GD.Print($"[pathtools] panel {_pathPanel.Visible}");
    }

    void BuildPathPanel() => BuildPathPanel2();   // PathToolsWindow.cs: compact tabbed Path Tools window

    void SetPathType(int i)
    {
        _newPathTypeIx = System.Math.Clamp(i, 0, NewPathTypes.Length - 1);
        _newPathType = NewPathTypes[_newPathTypeIx];
        if (_pathTypeOpt != null && _pathTypeOpt.Selected != _newPathTypeIx) _pathTypeOpt.Selected = _newPathTypeIx;
        UpdatePathStatus();
        GD.Print($"[pathtools] type={_newPathType}");
    }

    void UpdatePathStatus()
    {
        if (_pathStatus == null) return;
        if (_newPathMode) { _pathStatus.Text = $"creating '{_newPathType}' path — click to add nodes, Enter finish, Esc cancel"; _pathStatus.Modulate = new Color(0.6f, 1f, 0.7f); return; }
        if (_selPath != null) { _pathStatus.Text = $"selected '{_selPath.Data.name}'  nodes={_selPath.Data.nodes.Length}  width={_selPath.Data.width:0.#}"; _pathStatus.Modulate = new Color(0.6f, 1f, 0.7f); }
        else { _pathStatus.Text = "no path selected"; _pathStatus.Modulate = new Color(0.8f, 0.8f, 0.8f); }
    }

    // Delete the currently-selected path (normal or ocean/APC blob path) with undo support.
    void DeleteSelectedPath()
    {
        if (_selPath == null) { GD.Print("[pathdel] no path selected"); return; }
        var pv = _selPath;
        int kind = pv.BlobKind;
        int idx = kind == 0 ? _world.paths.IndexOf(pv.Data) : -1;
        DeselectPath();
        _pathVizes.Remove(pv);
        if (kind == 1) { _oceanViz = null; _oceanDirty = true; }
        else if (kind == 2) { _apcVizes.Remove(pv); _apcDirty = true; }
        else _world.paths.Remove(pv.Data);
        if (pv.Mesh.IsInsideTree()) pv.Mesh.GetParent()?.RemoveChild(pv.Mesh);
        Push(new DeletePathOp(this, pv, kind, idx));
        UpdatePathStatus();
        GD.Print($"[pathdel] deleted '{pv.Data.name}' kind={kind} pathsNow={_world.paths.Count} undo={_undoTop}/{_undoStack.Count}");
    }

    // Stamp the armed prefab at fixed intervals along the selected path's polyline (Unity-space nodes →
    // Godot negate-Z), terrain-snapped, optional perpendicular offset, random scale + yaw jitter, and
    // optional facing along the path. One undoable ScatterOp. Returns count placed.
    public int PlaceAlongPath()
    {
        if (_selPath == null) { GD.Print("[pathplace] no path selected (click a road ribbon or press J)"); return 0; }
        var nodes = _selPath.Data?.nodes;
        if (nodes == null || nodes.Length < 2) { GD.Print("[pathplace] selected path has <2 nodes"); return 0; }
        if (_placeGo == null) { GD.Print("[pathplace] no prefab armed (arm via prefab browser)"); return 0; }
        float spacing = _pathPlaceSpacing != null ? (float)_pathPlaceSpacing.Value : 8f;
        float offset = _pathPlaceOffset != null ? (float)_pathPlaceOffset.Value : 0f;
        float sMin = _pathPlaceScaleMin != null ? (float)_pathPlaceScaleMin.Value : 1f;
        float sMax = _pathPlaceScaleMax != null ? (float)_pathPlaceScaleMax.Value : 1f;
        float jitter = _pathPlaceJitter != null ? (float)_pathPlaceJitter.Value : 0f;
        bool face = _pathPlaceFace != null && _pathPlaceFace.ButtonPressed;
        if (spacing < 0.1f) spacing = 0.1f;
        int n = nodes.Length;
        float[] cum = new float[n];
        for (int i = 1; i < n; i++) { float dx = nodes[i].x - nodes[i - 1].x, dz = nodes[i].z - nodes[i - 1].z; cum[i] = cum[i - 1] + (float)System.Math.Sqrt(dx * dx + dz * dz); }
        float total = cum[n - 1];
        if (total < 0.01f) { GD.Print("[pathplace] path too short"); return 0; }
        var placed = new List<Inst>();
        int seg = 0;
        for (float d = 0f; d <= total + 1e-3f; d += spacing)
        {
            while (seg < n - 2 && cum[seg + 1] < d) seg++;
            float segLen = cum[seg + 1] - cum[seg];
            float t = segLen > 1e-4f ? (d - cum[seg]) / segLen : 0f;
            float ux = Mathf.Lerp(nodes[seg].x, nodes[seg + 1].x, t);
            float uz = Mathf.Lerp(nodes[seg].z, nodes[seg + 1].z, t);
            float dx = nodes[seg + 1].x - nodes[seg].x, dz = nodes[seg + 1].z - nodes[seg].z;
            float dl = (float)System.Math.Sqrt(dx * dx + dz * dz); if (dl > 1e-4f) { dx /= dl; dz /= dl; }
            ux += -dz * offset; uz += dx * offset;   // perpendicular offset (Unity space)
            float gx = ux, gz = -uz;                 // Unity → Godot (negate-Z)
            float gy = SampleTerrain(gx, gz);
            float yaw = 0f;
            if (face) yaw = Mathf.RadToDeg(Mathf.Atan2(dx, -dz));
            if (jitter > 0f) yaw += (float)(_rng.NextDouble() * 2 - 1) * jitter;
            var node = PlacePrefab(_placeGo, _placePath, new Vector3(gx, gy, gz), yaw);
            if (node == null || CountMeshes(node) == 0) { node?.QueueFree(); continue; }
            float s = Mathf.Lerp(sMin, sMax, (float)_rng.NextDouble());
            node.Scale = new Vector3(s, s, s);
            world.AddChild(node);
            var ins = new Inst { Node = node, Id = 0, MapIndex = -1, IsNew = true, NewPath = _placePath, Modified = true };
            instances.Add(ins); _newPlacements.Add(_placePath);
            placed.Add(ins);
        }
        if (placed.Count > 0) Push(new ScatterOp(this, placed, world));
        GD.Print($"[pathplace] '{_selPath.Data.name}' len={total:F0}m spacing={spacing} offset={offset} placed={placed.Count} (undo K)");
        return placed.Count;
    }



    void ToggleNewMapPanel()
    {
        if (_newMapPanel == null) BuildNewMapPanel();
        _newMapPanel.Visible = !_newMapPanel.Visible;
        GD.Print($"[newmap] panel {_newMapPanel.Visible}");
    }

    void BuildNewMapPanel()
    {
        _newMapPanel = new PanelContainer { Name = "NewMapPanel", Position = new Vector2(560, 64), Size = new Vector2(280, 230), Visible = false };
        _uiLayer.AddChild(_newMapPanel);
        var box = new VBoxContainer();
        _newMapPanel.AddChild(box);
        box.AddChild(new Label { Text = "CREATE NEW MAP" });
        box.AddChild(new Label { Text = "Map size" });
        box.AddChild(MakeMapSizePicker(4096, out _nmSizeGet));
        box.AddChild(new Label { Text = "Base height (m)" });
        _nmHeight = new HSlider { MinValue = -60, MaxValue = 300, Value = 20, CustomMinimumSize = new Vector2(0, 20) };
        _nmHeightLabel = new Label { Text = "20 m" };
        _nmHeight.ValueChanged += (double v) => _nmHeightLabel.Text = $"{v:F0} m";
        box.AddChild(_nmHeight);
        box.AddChild(_nmHeightLabel);
        var btn = new Button { Text = "Create" };
        btn.Pressed += () => AskUnsaved("New map", () => MapRebuildUi("Creating new map…", () => NewMap(_nmSizeGet(), (float)_nmHeight.Value)));   // SelectionPerf.cs
        box.AddChild(btn);
    }

    void OnMenuFile(long id)
    {
        if (id == 41) { ToggleRenderMapPanel(); return; }
        if (id == 20) ShowGenPanel();
        else if (id == 22) ShowProcManager();
        else if (id == 21) OpenServerFolderDialog();
        else if (id == 2) SaveMap();
        else if (id == 8) OpenSaveAsDialog();
        else if (id == 3) AskThenQuit("menu");   // UnsavedChanges.cs
        else if (id == 1) OpenLoadDialog();
        else if (id == 4) OpenLoadPrefabDialog();
        else if (id == 5) OpenWcDialog();
        else if (id == 6) ToggleNewMapPanel();
        else if (id == 7) OpenSetClientDialog();
        else if (id == 9) OpenExportHeightmapDialog();
        else if (id == 10) OpenImportHeightmapDialog();
        else if (id == 11) ReloadCurrentMap();
        else if (id == 13) VerifyMap();
        else if (id == 14) MapRebuildUi("Rotating map…", () => RotateMap(true));   // SelectionPerf.cs
        else if (id == 15) MapRebuildUi("Rotating map…", () => RotateMap(false));
        else if (id == 16) SlowOp("Exporting terrain layers", ExportTerrainLayersPng);   // SlowOps.cs
        else if (id == 17) SlowOp("Importing terrain layers", ImportTerrainLayersPng);
        else if (id == 18) ShowStartMenu();
        else if (id == 19) OpenExportMapImageDialog();
    }

    // Reload the currently-open map from disk, discarding unsaved edits.
    void ReloadCurrentMap()
    {
        if (string.IsNullOrEmpty(MapFile) || !System.IO.File.Exists(MapFile)) { GD.Print("[reload] no current map file on disk"); return; }
        AskUnsaved("Reload the map", () => _ = ReloadMapAsync(MapFile));   // UnsavedChanges.cs
    }

    // Rotate the whole map 90° CW/CCW about
    // the world origin. Faithful scope = terrain blobs (height/splat/biome/alpha/topology) + prefab
    // transforms + path nodes. Entity blobs (npc/loot/vend/io) and ocean/apc blob-paths are NOT rotated
    //. Non-undoable (like Reload).
    // Implementation: bake all live edits to a temp .map (SaveTo), reload as a fresh Unity WorldData,
    // rotate it in Unity space, then ReloadFromWorld — reuses the verified negate-Z load pipeline so the
    // 3D view, minimap, sculpt and save all stay consistent with no separate rotation math.
    void RotateMap(bool cw)
    {
        if (_world == null) { GD.Print("[rotate] no map loaded"); return; }
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rustbuild_rotate_tmp.map");
        if (!SaveTo(tmp)) { GD.Print("[rotate] save-to-temp failed, aborting"); return; }
        ShowLoading("Rotating map…");
        WorldData w;
        try { w = WorldFile.Load(tmp, out _, out _); }
        catch (System.Exception e) { GD.Print($"[rotate] load-to-temp failed: {e.Message}"); HideLoading(); return; }
        RotateWorldData(w, cw);
        ReloadFromWorld(w, MapFile);
        try { System.IO.File.Delete(tmp); } catch { }
        HideLoading();
        GD.Print($"[rotate] map rotated {(cw ? "CW" : "CCW")} 90° (blobs+prefabs+paths; entities/blob-paths unchanged)");
    }

    // Rotate a Unity-space WorldData 90°. CW = Unity RotateAround(+90° about Y): position (x,z)->(z,-x),
    // grid dst[r][c]=src[c][res-1-r] . CCW = -90°: (x,z)->(-z,x), dst[r][c]=src[res-1-c][r].
    static void RotateWorldData(WorldData w, bool cw)
    {
        if (w.maps != null)
            foreach (var m in w.maps)
            {
                if (m?.data == null) continue;
                switch (m.name)
                {
                    case "height": m.data = RotateBlob(m.data, GridRes(m.data.Length, 2), 2, cw); break;
                    case "splat": m.data = RotatePlanes(m.data, GridRes(m.data.Length, 8), 8, cw); break;
                    case "biome":
                    {
                        int br = GridRes(m.data.Length, 5);
                        int ch = (br > 0 && br * br * 5 == m.data.Length) ? 5 : 4;
                        m.data = RotatePlanes(m.data, GridRes(m.data.Length, ch), ch, cw);
                        break;
                    }
                    case "alpha": m.data = RotateBlob(m.data, (int)System.Math.Round(System.Math.Sqrt(m.data.Length)), 1, cw); break;
                    case "topology": m.data = RotateBlob(m.data, GridRes(m.data.Length, 4), 4, cw); break;
                }
            }
        if (w.prefabs != null)
            foreach (var p in w.prefabs)
            {
                if (p == null) continue;
                if (p.position != null)
                {
                    var o = p.position;
                    p.position = cw ? new RustBuild.MapIO.VectorData(o.z, o.y, -o.x)
                                    : new RustBuild.MapIO.VectorData(-o.z, o.y, o.x);
                }
                if (p.rotation != null)
                {
                    // Unity RotateAround composes a world-Y rotation; under the negate-Z mirror that is a
                    // Godot ∓90° about Y applied to the converted orientation (consistent with position).
                    var qg = UnityEulerToGodot(p.rotation.x, p.rotation.y, p.rotation.z);
                    var rw = new Godot.Quaternion(new Basis(Vector3.Up, cw ? -Mathf.Pi * 0.5f : Mathf.Pi * 0.5f));
                    var e = GodotQuatToUnityEuler(rw * qg);
                    p.rotation = new RustBuild.MapIO.VectorData(e.X, e.Y, e.Z);
                }
            }
        if (w.paths != null)
            foreach (var pd in w.paths)
            {
                if (pd?.nodes == null) continue;
                foreach (var n in pd.nodes)
                {
                    if (n == null) continue;
                    float ox = n.x, oz = n.z;
                    if (cw) { n.x = oz; n.z = -ox; } else { n.x = -oz; n.z = ox; }
                }
            }
    }

    static int GridRes(int byteLen, int cell) => cell <= 0 ? 0 : (int)System.Math.Round(System.Math.Sqrt(byteLen / (double)cell));

    // Single-plane cell-wise grid rotation (height int16, topology int32, alpha byte). dst[r][c]=src[sr][sc].
    static byte[] RotateBlob(byte[] src, int res, int cell, bool cw)
    {
        if (res <= 0 || cell <= 0 || res * res * cell != src.Length) return src;
        var dst = new byte[src.Length];
        for (int r = 0; r < res; r++)
            for (int c = 0; c < res; c++)
            {
                int sr = cw ? c : res - 1 - c;
                int sc = cw ? res - 1 - r : r;
                int si = (sr * res + sc) * cell, di = (r * res + c) * cell;
                for (int b = 0; b < cell; b++) dst[di + b] = src[si + b];
            }
        return dst;
    }

    // Multi-planar byte layers (splat 8, biome 4/5): each plane rotated independently with the same transform.
    static byte[] RotatePlanes(byte[] src, int res, int planes, bool cw)
    {
        if (res <= 0 || planes <= 0 || res * res * planes != src.Length) return src;
        var dst = new byte[src.Length];
        int plane = res * res;
        for (int p = 0; p < planes; p++)
            for (int r = 0; r < res; r++)
                for (int c = 0; c < res; c++)
                {
                    int sr = cw ? c : res - 1 - c;
                    int sc = cw ? res - 1 - r : r;
                    dst[p * plane + r * res + c] = src[p * plane + sr * res + sc];
                }
        return dst;
    }


    static int HeightBlobLen(WorldData w)
    {
        if (w?.maps == null) return -1;
        foreach (var m in w.maps) if (m?.name == "height" && m.data != null) return m.data.Length;
        return -1;
    }



    // Recent Files: record a loaded map path (most-recent-first, dedup, cap), persist, refresh submenu.
    void RecordRecent(string path)
    {
        if (string.IsNullOrEmpty(path) || IsScenePath(path)) return;   // SceneImport.cs
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return; }
        if (IsCoopTempMap(full)) return;   // co-op session downloads are temporary copies of the host's map
        _recentMaps.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        _recentMaps.Insert(0, full);
        while (_recentMaps.Count > MaxRecent) _recentMaps.RemoveAt(_recentMaps.Count - 1);
        SavePrefs();
        RebuildRecentMenu();
    }

    void RebuildRecentMenu()
    {
        if (_recentMenu == null) return;
        _recentMenu.Clear();
        if (_recentMaps.Count == 0)
        {
            _recentMenu.AddItem("(empty)", 0);
            _recentMenu.SetItemDisabled(0, true);
            return;
        }
        for (int i = 0; i < _recentMaps.Count; i++)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(_recentMaps[i]);
            _recentMenu.AddItem($"{i + 1}.  {name}", i);
            _recentMenu.SetItemTooltip(i, _recentMaps[i]);
        }
    }

    void OnMenuRecent(long id)
    {
        int i = (int)id;
        if (i < 0 || i >= _recentMaps.Count) return;
        string p = _recentMaps[i];
        if (!System.IO.File.Exists(p)) { GD.Print($"[recent] missing, dropping: {p}"); _recentMaps.RemoveAt(i); SavePrefs(); RebuildRecentMenu(); return; }
        if (string.Equals(p, MapFile, StringComparison.OrdinalIgnoreCase)) return;
        AskUnsaved("Open another map", () => _ = ReloadMapAsync(p));   // UnsavedChanges.cs
    }

    FileDialog _hmExportDlg, _hmImportDlg;
    void OpenExportHeightmapDialog()
    {
        if (_hmExportDlg == null)
        {
            _hmExportDlg = new FileDialog
            {
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.SaveFile,
                Title = "Export Heightmap (16-bit PNG)",
                OkButtonText = "Export",
            };
            _hmExportDlg.AddFilter("*.png", "PNG heightmap");
            _hmExportDlg.FileSelected += f =>
            {
                if (!f.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase)) f += ".png";
                _hmExportDlg.Hide();
                SlowOp("Exporting heightmap", () => ExportHeightmapPng(f), System.IO.Path.GetFileName(f));   // SlowOps.cs
            };
            AddChild(_hmExportDlg);
        }
        string baseName = string.IsNullOrEmpty(MapFile) ? "heightmap" : System.IO.Path.GetFileNameWithoutExtension(MapFile);
        _hmExportDlg.CurrentFile = baseName + "_height.png";
        _hmExportDlg.PopupCenteredRatio(0.7f);
    }

    void OpenImportHeightmapDialog()
    {
        if (_hmImportDlg == null)
        {
            _hmImportDlg = new FileDialog
            {
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenFile,
                Title = "Import Heightmap (PNG / JPG)",
                OkButtonText = "Import",
            };
            _hmImportDlg.AddFilter("*.png, *.jpg, *.jpeg", "PNG / JPG heightmap");
            _hmImportDlg.AddFilter(StartHeightMapHmFilter);   // StartHeightMap.cs: RAW / R16, TIFF, terrain data too
            _hmImportDlg.FileSelected += f => { _hmImportDlg.Hide(); OpenHeightmapImportWindow(f); };   // settings + live preview (HeightmapImport.cs)
            AddChild(_hmImportDlg);
        }
        _hmImportDlg.PopupCenteredRatio(0.7f);
    }

    FileDialog _setClientDlg;
    void OpenSetClientDialog()
    {
        if (_setClientDlg == null)
        {
            _setClientDlg = new FileDialog
            {
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.OpenDir,
                Title = "Select the Rust client folder (the one containing Bundles\\ or data\\content\\)",
                OkButtonText = "Use this folder",
            };
            _setClientDlg.DirSelected += f =>
            {
                if (!ClientLayout.IsClientRoot(f))
                {
                    GD.Print($"[client] '{f}' contains no Bundles\\ or data\\content\\ — choose again");
                    _setClientDlg.PopupCenteredRatio(0.7f);
                    return;
                }
                ClientSwitchTo(f);   // ClientSwitch.cs: reloads the editor with the new folder and opens the map again
            };
            _setClientDlg.FileSelected += f => _setClientDlg.Hide();
            AddChild(_setClientDlg);
        }
        if (System.IO.Directory.Exists(ClientRoot)) _setClientDlg.CurrentDir = ClientRoot;
        _setClientDlg.PopupCenteredRatio(0.7f);
    }

    // ---- Save Map As... (explicit output path; makes the saved file the current document) ----
    FileDialog _saveAsDlg;
    void OpenSaveAsDialog()
    {
        if (_world == null) { GD.Print("[saveas] no world loaded"); return; }
        if (_saveAsDlg == null)
        {
            _saveAsDlg = new FileDialog
            {
                ModeOverridesTitle = false, Title = "Save Rust Map As (.map)",
                Access = FileDialog.AccessEnum.Filesystem,
                FileMode = FileDialog.FileModeEnum.SaveFile,
                Filters = new[] { "*.map ; Rust Map" },
                OkButtonText = "Save",
            };
            _saveAsDlg.FileSelected += OnSaveAsSelected;
            AddChild(_saveAsDlg);
        }
        // Prefill with the current map's folder + a sensible default name.
        try
        {
            if (!string.IsNullOrEmpty(MapFile))
            {
                string dir = System.IO.Path.GetDirectoryName(MapFile);
                if (Directory.Exists(dir)) _saveAsDlg.CurrentDir = dir;
                string bn = System.IO.Path.GetFileNameWithoutExtension(MapFile).Replace("_edited", "");
                _saveAsDlg.CurrentFile = bn + ".map";
            }
        }
        catch { }
        _unsavedAfterSaveAs = null;   // UnsavedChanges.cs: sets it again when the question opened this
        _saveAsDlg.PopupCenteredRatio(0.7f);
    }

    // Public so it can be driven headlessly (eval) for verification; the FileDialog callback uses it too.
    public void OnSaveAsSelected(string f)
    {
        if (string.IsNullOrWhiteSpace(f)) { GD.Print("[saveas] empty path — ignored"); return; }
        if (!f.EndsWith(".map", System.StringComparison.OrdinalIgnoreCase)) f += ".map";
        try
        {
            string dir = System.IO.Path.GetDirectoryName(f);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }
        catch (System.Exception ex) { GD.Print($"[saveas] cannot prepare directory: {ex.Message}"); return; }
        SlowOp("Saving map", () => { if (SaveTo(f))   // SlowOps.cs
        {
            MapFile = f;   // the saved file becomes the current document (autosave/F5 follow it)
            GD.Print($"[saveas] now editing {MapFile}");
            UnsavedSaved();   // UnsavedChanges.cs
            if (_unsavedAfterSaveAs != null) { var go = _unsavedAfterSaveAs; _unsavedAfterSaveAs = null; Callable.From(go).CallDeferred(); return; }
            SpawnBeachesAfterSave();   // SpawnBeaches.cs: spawn area check
        } }, System.IO.Path.GetFileName(f));
    }

    void OnMenuEdit(long id)
    {
        if (OnMenuEditSelTools2(id)) return;
        if (id == 1) UserUndo();
        else if (id == 2) UserRedo();
        else if (id == 3) SelectAllOfType();
        else if (id == 4) CopySelected();
        else if (id == 5) CutSelected();
        else if (id == 6) BigOp("Pasting prefabs", _clipGroup.Count, () => PasteClipboard());   // SelectionPerf.cs / SlowOps.cs
        else if (id == 7) BigOp("Duplicating prefabs", ActiveSelection().Count, DuplicateSelected);   // SelectionPerf.cs
        else if (id == 8) DeleteSelected();
        else if (id == 9) ClearSelection();
        else if (id == 10) GroupSelection();
        else if (id == 11) UngroupSelection();
        else if (id == 12) DropSelectionToGround();
        else if (id == 13) RandomizeSelection();
        else if (id == 14) ToggleSelToolsPanel();
        else if (id == 15) InvertSelection();
        else if (id == 16) SelectAllInstances();
        else if (id == 17) AlignSelectionToSurface();
        else if (id == 18) SnapSelectionToGrid();
        else if (id == 19) ToggleUndoHistoryPanel();
    }

    void OnMenuView(long id)
    {
        if (id == 1) { _prefabsVisible = !_prefabsVisible; foreach (var ins in instances) if (ins.Node != null) ins.Node.Visible = _prefabsVisible && !_hiddenByFilter.Contains(ins); }
        else if (id == 2) { _pathsVisible = !_pathsVisible; if (_pathsRoot != null) _pathsRoot.Visible = _pathsVisible; }
        else if (id == 3) { if (_waterNode != null) SetWaterShown(!_waterNode.Visible); }   // WindowNames.cs: every water surface
        else if (id == 4) { if (_hier != null) { _hier.Visible = !_hier.Visible; if (_hier.Visible) RefreshHierarchy(_hierSearch?.Text); } }
        else if (id == 5) ToggleVolumes(!_volumesVisible);
        else if (id == 6) { _selOutlines = !_selOutlines; if (!_selOutlines) _selBox.Visible = false; else if (_selected != null) SetPrimaryBox(_selected); GD.Print($"[view] selection outlines={_selOutlines}"); }
        else if (id == 7) ToggleIOConnections(!_ioConnectionsVisible);
        else if (id == 10) { _ioSelectedOnly = !_ioSelectedOnly; RebuildIOLines(); GD.Print($"[view] ioSelectedOnly={_ioSelectedOnly}"); }
        else if (id == 8) ToggleTimeWeatherPanel();
        else if (id == 11) CycleLayerView();
        else if (id == 12) ToggleVisFilterPanel();
        else if (id == 13) ToggleFlashlight();
        else if (id == 14) SetGrid(!_gridOn);
        else if (id == 15) SetZiplines(!_zipOn);
        else if (id == 16) SetHudHidden(!_hudHidden);
        else if (id == 17) SetMinimapHidden(!_minimapHidden);
        else if (id == 18) SetGizmoLabels(!_gizmoLabels);
    }

    void ToggleIOConnections(bool v)
    {
        _ioConnectionsVisible = v;
        if (_ioLineRoot != null) _ioLineRoot.Visible = v;
        GD.Print($"[view] ioConnections={v}");
    }


}
