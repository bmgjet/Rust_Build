extends Node
# BootLogger — earliest possible persistent log marker, runs before the Main scene.
# If the exported exe dies before C# Main._Ready (GPU/driver/shader-cache crash, OOM kill),
# this is the only record. Writes "engine up" to rustbuild.log next to the exe; falls back
# to %TEMP% when the exe folder is read-only (e.g. Program Files). Main.cs reuses LogPath
# so engine output and this marker land in the SAME file.

var LogPath: String = ""

func _init() -> void:
	var exe_dir: String = OS.get_executable_path().get_base_dir()
	var mem: Dictionary = OS.get_memory_info()
	var line := "engine up %s | exe=%s | static_mem=%s | os=%s | engine=%s" % [
		Time.get_datetime_string_from_system(true, true),
		OS.get_executable_path(),
		_mem_h(mem.get("static", 0)),
		OS.get_name(),
		str(Engine.get_version_info().get("string", "?")),
	]
	for base in [exe_dir, OS.get_temp_dir(), OS.get_user_data_dir()]:
		var p: String = base.path_join("rustbuild.log")
		var f := FileAccess.open(p, FileAccess.READ_WRITE)
		if f == null:
			f = FileAccess.open(p, FileAccess.WRITE)
		if f != null:
			f.seek_end()
			f.store_line(line)
			f = null
			LogPath = p
			print("[bootlog] marker -> ", p)
			return
	print("[bootlog] WARNING: no writable log location")

func _notification(what: int) -> void:
	if what == NOTIFICATION_WM_CLOSE_REQUEST and LogPath != "":
		var f := FileAccess.open(LogPath, FileAccess.READ_WRITE)
		if f != null:
			f.seek_end()
			f.store_line("window close requested %s" % Time.get_datetime_string_from_system(true, true))

func _mem_h(b: int) -> String:
	return "%.1f GB" % (float(b) / 1073741824.0)
