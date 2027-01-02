extends SceneTree

const Export = preload("res://addons/cluewren/lib/export.gd")
const TEXT := "res://tests/cluewren_scene_map.tscn"
const BINARY := "res://tests/cluewren_scene_map_binary.scn"
const SHARED := "res://tests/cluewren_scene_map.scn"


class Files extends RefCounted:
	var scans := 0
	var slow := false
	var busy := false

	func scan_sources() -> void:
		scans += 1
		busy = slow

	func is_scanning() -> bool:
		return busy


class Editor extends "res://addons/cluewren/editor_bridge.gd":
	var files := Files.new()
	var playing := true
	var starts := true
	var stops := 0
	var launched := ""
	var forwarded := ""
	var answer := {}
	var error := ""
	var status := 0

	func _is_playing_scene() -> bool:
		return playing

	func _play(scene: String) -> void:
		launched = scene
		playing = starts

	func _stop() -> void:
		stops += 1
		playing = false

	func _filesystem():
		return files

	func _write_summary() -> void:
		pass

	func _forward(_id, text: String) -> bool:
		forwarded = text
		return true

	func _respond(_id, result) -> void:
		answer = result

	func _respond_error(_id, message: String, code := 400) -> void:
		error = message
		status = code


class Game extends "res://addons/cluewren/game.gd":
	var answer := {}
	var error := ""
	var status := 0

	func _ready() -> void:
		set_process(false)

	func respond(_id, result) -> void:
		answer = result

	func respond_error(_id, message: String, code := 400) -> void:
		error = message
		status = code


var passes := 0
var failures := 0


func _initialize() -> void:
	_run_standalone.call_deferred()


func _run_standalone() -> void:
	run(self)
	print("%d passed, %d failed" % [passes, failures])
	quit(0 if passes > 0 and failures == 0 else 1)


func expect(section: String, label: String, ok: bool) -> void:
	if ok:
		passes += 1
	else:
		failures += 1
		printerr("FAIL %s %s" % [section, label])


static func run(test) -> void:
	for path in [TEXT, BINARY, SHARED]:
		if FileAccess.file_exists(path):
			test.expect("scenes", "fixture path is available: " + path, false)
			return
	var node := Node.new()
	node.name = "SceneMapFixture"
	var packed := PackedScene.new()
	var packed_ok := packed.pack(node) == OK
	node.free()
	var saved := packed_ok
	for path in [TEXT, BINARY, SHARED]:
		saved = ResourceSaver.save(packed, path) == OK and saved
	test.expect("scenes", "text and binary scenes saved", saved)
	if saved:
		var listed := Export.scenes()
		test.expect("scenes", "enumerates both formats", TEXT in listed and BINARY in listed and SHARED in listed)
		test.expect("scenes", "finds a binary basename", Export.find_scene("cluewren_scene_map_binary") == BINARY)
		test.expect("scenes", "finds an explicit binary filename", Export.find_scene("CLUEWREN_SCENE_MAP.SCN") == SHARED)
		test.expect("scenes", "keeps text scene preference for shared basenames", Export.find_scene("cluewren_scene_map") == TEXT)
		test.expect("scenes", "finds a path inside the project", Export.find_scene("tests/cluewren_scene_map.tscn") == TEXT)
		test.expect("scenes", "a path in another case, with spaces around it and no extension",
			Export.find_scene(" Tests\\CLUEWREN_scene_map_binary ") == BINARY)
		test.expect("scenes", "a res:// path in another case", Export.find_scene("res://tests/CLUEWREN_scene_map.SCN") == SHARED)
		test.expect("scenes", "finds no scene where two have the path", Export.find_scene("tests/CLUEWREN_scene_map") == "")
		for outside in ["../tests/cluewren_scene_map.tscn", "tests/../tests/cluewren_scene_map.tscn", "./tests/cluewren_scene_map.tscn",
				"/tests/cluewren_scene_map.tscn", "\\tests\\cluewren_scene_map.tscn", "C:/tests/cluewren_scene_map.tscn"]:
			test.expect("scenes", "%s is no path inside the project" % outside, Export.find_scene(outside) == "")
		var summary := Export.summary_text()
		test.expect("scenes", "outlines only text scenes", TEXT in summary and "SceneMapFixture" in summary
			and BINARY not in summary and SHARED not in summary)
		_editor_start(test)
		_editor_scans(test)
		_editor_plays_changed_files(test)
		_game_start(test)
		_uid_paths(test)
	for path in [TEXT, BINARY, SHARED]:
		if FileAccess.file_exists(path):
			DirAccess.remove_absolute(path)


static func _editor_start(test) -> void:
	var args := {"action": "start", "map": "cluewren_scene_map_binary"}
	var request := JSON.stringify({"type": "request", "id": 1, "op": "session", "args": args})
	var editor := Editor.new()
	editor._on_request(JSON.parse_string(request), request)
	var tick: Callable = editor._pending.pop_back().tick
	test.expect("scenes", "waits for the debugger without relaunching", not tick.call(editor._now())
		and editor.launched == "" and editor.forwarded == "")
	editor._game_ready = true
	test.expect("scenes", "checks the running scene after attachment", tick.call(editor._now())
		and editor.forwarded == request and editor.answer.is_empty())
	editor.forwarded = ""
	editor._session(2, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	test.expect("scenes", "mapless start keeps the running game", tick.call(editor._now())
		and editor.forwarded == "" and editor.answer.get("running", false))
	editor._game_ready = false
	editor.playing = false
	editor._on_request(JSON.parse_string(request), request)
	test.expect("scenes", "launches the requested binary map when stopped", editor.launched == BINARY)
	tick = editor._pending.pop_back().tick
	test.expect("scenes", "names the requested scene when attachment times out", tick.call(editor._now() + editor.SESSION_TIMEOUT + 1.0)
		and editor.status == 500 and BINARY in editor.error)
	test.expect("scenes", "and says that the autoload is missing", "the autoload Cluewren" in editor.error and "is missing" in editor.error)
	ProjectSettings.set_setting("autoload/Cluewren", "*" + editor.AUTOLOAD_PATH)
	tick.call(editor._now() + editor.SESSION_TIMEOUT + 1.0)
	ProjectSettings.set_setting("autoload/Cluewren", null)
	test.expect("scenes", "or, with the autoload there, that the game runs without Cluewren", "runs without Cluewren" in editor.error
		and "Stop it and retry" in editor.error)
	editor.playing = false
	editor.starts = false
	editor._on_request(JSON.parse_string(request), request)
	test.expect("scenes", "a scene that doesn't start is answered at once", editor._pending.is_empty() and editor.status == 500
		and editor.error == "%s didn't start: see the Godot editor's output" % BINARY)
	editor._session(3, {"action": "start"}, "")
	test.expect("scenes", "a project without a main scene says so and names its scenes", editor._pending.is_empty()
		and "no main scene" in editor.error and "level" in editor.error and TEXT in editor.error)
	editor.starts = true
	editor._session(4, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	test.expect("scenes", "a scene that plays is waited for", not tick.call(editor._now()))
	editor.playing = false
	test.expect("scenes", "one that ends before the game answers is answered then", tick.call(editor._now())
		and editor.status == 500 and "ended before the game answered" in editor.error)
	editor.free()


static func _editor_scans(test) -> void:
	var editor := Editor.new()
	editor.playing = false
	editor.files.slow = true
	editor._session(1, {"action": "start"}, "")
	var tick: Callable = editor._pending.pop_back().tick
	test.expect("scan", "a start waits for the editor to take in the files changed on disk", editor.files.scans == 1
		and not tick.call(editor._now()) and not editor.playing)
	editor.files.busy = false
	test.expect("scan", "and plays after one scan", tick.call(editor._now()) and editor.playing and editor.files.scans == 1)
	editor._pending.clear()
	editor.playing = false
	editor._session(2, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	test.expect("scan", "a scan without an end holds it up for a limited time", tick.call(editor._now() + editor.SCAN_SECONDS + 1.0)
		and editor.playing)
	editor._pending.clear()
	editor.files.busy = false
	editor.playing = false
	editor.launched = ""
	editor._started_by_run = false
	editor._session(4, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	editor.playing = true
	editor.files.busy = false
	test.expect("scan", "a game the user starts meanwhile is theirs", tick.call(editor._now()) and editor.launched == ""
		and not editor._started_by_run)
	editor._pending.clear()
	editor._game_ready = true
	editor._session(3, {"action": "restart", "map": "cluewren_scene_map_binary", "fresh": true}, "")
	tick = editor._pending.pop_back().tick
	test.expect("scan", "a fresh restart stops the game and scans too", editor.stops == 1 and editor.files.scans == 4
		and not tick.call(editor._now()) and not editor.playing)
	editor.files.busy = false
	test.expect("scan", "then plays the scene", tick.call(editor._now()) and editor.playing and editor.launched == BINARY)
	tick = editor._pending.pop_back().tick
	test.expect("scan", "and is not answered by the game before", not tick.call(editor._now()) and editor.answer.is_empty())
	editor._game_gen += 1
	test.expect("scan", "but by the new one", tick.call(editor._now()) and editor.answer == {"running": true})
	editor.free()


static func _editor_plays_changed_files(test) -> void:
	var editor := Editor.new()
	editor._game_ready = true
	editor._started_by_run = true
	editor._last_played = TEXT
	editor._played_since_unix = Time.get_unix_time_from_system() + 60.0
	editor._session(1, {"action": "start"}, "")
	var tick: Callable = editor._pending.pop_back().tick
	test.expect("changed", "a game newer than the project's files is kept", tick.call(editor._now()) and editor.stops == 0
		and editor.answer == {"running": true})
	var newest := 0
	for path in Export.changed_since(1.0):
		newest = maxi(newest, FileAccess.get_modified_time(path))
	editor._played_since_unix = newest + 0.2
	editor._started_by_run = false
	editor._session(5, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	test.expect("changed", "a file saved in the second the user started the game is not said to be newer", tick.call(editor._now())
		and editor.answer == {"running": true})
	editor._started_by_run = true
	editor._session(6, {"action": "start"}, "")
	test.expect("changed", "a run's game is started again for it", editor.stops == 1)
	editor._pending.clear()
	editor._game_ready = true
	editor.playing = true
	editor.stops = 0
	editor._started_by_run = true
	editor._played_since_unix = 10.0
	editor._session(2, {"action": "start"}, "")
	test.expect("changed", "one a run started before they changed is started again in its scene", editor.stops == 1
		and editor.launched == TEXT)
	tick = editor._pending.pop_back().tick
	editor._game_gen += 1
	test.expect("changed", "and the answer says so", tick.call(editor._now()) and editor.answer.get("running", false)
		and "started again" in str(editor.answer.get("notes")))
	editor._session(3, {"action": "start", "map": "cluewren_scene_map_binary"}, "")
	tick = editor._pending.pop_back().tick
	editor._game_gen += 1
	tick.call(editor._now())
	var asked = JSON.parse_string(editor.forwarded)
	test.expect("changed", "with a map the new game plays it and is given the note", editor.launched == BINARY
		and typeof(asked) == TYPE_DICTIONARY and asked.args.map == "cluewren_scene_map_binary" and asked.args.notes.size() == 1)
	editor.stops = 0
	editor._started_by_run = false
	editor._session(4, {"action": "start"}, "")
	tick = editor._pending.pop_back().tick
	test.expect("changed", "one the user started is kept, with the reason and what to do", tick.call(editor._now())
		and editor.stops == 0 and "progress" in str(editor.answer.get("notes")) and "fresh = true" in str(editor.answer.get("notes")))
	editor.free()


static func _uid_paths(test) -> void:
	var id := ResourceUID.create_id()
	ResourceUID.add_id(id, TEXT)
	var uid := ResourceUID.id_to_text(id)
	var main = ProjectSettings.get_setting("application/run/main_scene", "")
	ProjectSettings.set_setting("application/run/main_scene", uid)
	ProjectSettings.set_setting("autoload/SceneMapAutoload", "*" + uid)
	var summary := Export.summary_text()
	test.expect("uid", "the summary names the main scene and the autoloads by their files", "Main scene: " + TEXT in summary
		and "/root/SceneMapAutoload = " + TEXT in summary and uid not in summary)
	var game := Game.new()
	test.root.add_child(game)
	test.expect("uid", "so do the levels", game.dispatch(1, "levels", {})[1].open == TEXT)
	game.free()
	ProjectSettings.set_setting("autoload/SceneMapAutoload", null)
	ProjectSettings.set_setting("application/run/main_scene", main)
	ResourceUID.remove_id(id)
	test.expect("uid", "an id no file has stays as it is", Export.res_path(uid) == uid)


static func _game_start(test) -> void:
	var game := Game.new()
	test.root.add_child(game)
	var args := {"action": "start", "map": "cluewren_scene_map_binary"}
	test.expect("scenes", "explicit game start checks the current scene", game.dispatch(1, "session", args) == null)
	var tick: Callable = game._pending.pop_back().tick
	test.expect("scenes", "waits for the first scene", not tick.call(game._now()))
	var scene: Node = load(TEXT).instantiate()
	test.root.add_child(scene)
	test.current_scene = scene
	test.expect("scenes", "running the wrong scene returns actionable conflict", tick.call(game._now())
		and game.status == 409 and TEXT in game.error and BINARY in game.error
		and "retry start_run with level" in game.error and game.answer.is_empty())
	test.current_scene = null
	scene.free()
	scene = load(BINARY).instantiate()
	test.root.add_child(scene)
	test.current_scene = scene
	game.dispatch(2, "session", args)
	tick = game._pending.pop_back().tick
	test.expect("scenes", "running the requested scene succeeds", tick.call(game._now()) and game.answer.get("running", false))
	game.dispatch(3, "session", args.merged({"notes": ["changed"]}))
	tick = game._pending.pop_back().tick
	test.expect("scenes", "and gives back the editor's notes", tick.call(game._now()) and game.answer.get("notes") == ["changed"])
	test.current_scene = null
	scene.free()
	game.free()
