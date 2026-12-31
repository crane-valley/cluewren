## rc's refusals by category (docs/adr/0014), the export, and how an editor meets the brain (tests/binding.gd), on this
## Godot:
## godot --headless --path plugin/godot -s res://tests/rc_test.gd
## Any error logged counts as a failure, and every way out prints the summary: a script error stops only the function
## it is in, and one in _initialize or _run would otherwise leave the tree running with nothing to quit it.
extends SceneTree

const TIMEOUT_SECONDS := 120

class Errors extends Logger:
	var _lock := Mutex.new()
	var _count := 0

	func _log_error(_function: String, _file: String, _line: int, _code: String, _rationale: String, _editor_notify: bool,
			error_type: int, _script_backtraces: Array) -> void:
		if error_type != ERROR_TYPE_WARNING:
			_lock.lock()
			_count += 1
			_lock.unlock()

	func count() -> int:
		_lock.lock()
		var n := _count
		_lock.unlock()
		return n

const REVIEWED := {
	"GLTFState.set_base_path": "a field of the state; GLTFDocument, which reads and writes files, is refused",
	"GLTFState.set_filename": "a field of the state; GLTFDocument, which reads and writes files, is refused",
	"GLTFState.set_scene_name": "a field of the state: the name of the scene and its root node, not a file",
	"Resource.get_id_for_path": "reads an id",
	"RenderingServer.texture_set_path": "a debug label",
	"RenderingServer.shader_set_path_hint": "a debug label",
	"ShaderIncludeDB.has_built_in_include_file": "the engine's built-in shader includes",
	"ShaderIncludeDB.get_built_in_include_file": "the engine's built-in shader includes",
	"Logger._log_error": "a virtual told the file an error came from",
}
const REVIEWED_PREFIXES := ["OpenXR"]  # OpenXR action and interaction paths, not files

var Rc
var Export
var Binding
var rc
var host: Node
var failures := 0
var passes := 0
var _errors := Errors.new()
var _watchdog := Thread.new()
var _lock := Mutex.new()
var _over := false
var _started := false
var _ran := false


func _initialize() -> void:
	# The tests make, write and remove res://.cluewren: they run in a copy of the plugin that has none, as
	# eng/test-plugins.ps1 makes, never over a folder or a file somebody keeps under that name.
	if FileAccess.file_exists("res://.cluewren") or DirAccess.dir_exists_absolute("res://.cluewren"):
		printerr("res://.cluewren is there already: run the tests in a copy of plugin/godot that has none")
		quit(1)
		return
	OS.add_logger(_errors)
	_watchdog.start(_time_out)
	_main.call_deferred()
	_set_up()


func _set_up() -> void:
	# (loaded here, not preloaded: an addon script that doesn't compile is a failure with a summary, not a silent exit)
	Rc = load("res://addons/cluewren/lib/rc.gd")
	Export = load("res://addons/cluewren/lib/export.gd")
	Binding = load("res://tests/binding.gd")
	host = Node.new()
	host.name = "Host"
	root.add_child(host)
	rc = Rc.new(host)
	var probe: Node3D = load("res://tests/fixture.gd").new()
	probe.name = "Probe"
	root.add_child(probe)
	for n in [HTTPRequest.new(), LinkButton.new(), FileDialog.new()]:
		n.name = n.get_class()
		root.add_child(n)
	_started = true


func _main() -> void:
	if not _started:
		print("FAIL start-up stopped on an error")
	else:
		_run()
		if not _ran:
			print("FAIL _run stopped on an error")
	_lock.lock()
	_over = true
	_lock.unlock()
	_watchdog.wait_to_finish()
	OS.remove_logger(_errors)
	quit(1 if _report_failed() else 0)


func _report_failed() -> bool:
	var errors := _errors.count()
	if errors > 0:
		print("FAIL %d errors logged" % errors)
	var failed := failures + errors + (0 if _started and _ran else 1)
	print("%d passed, %d failed" % [passes, failed])
	return failed > 0 or passes == 0


# A hang the tree can't end (a check that never returns): the summary, then out with code 1. taskkill /F exits
# with 1 where OS.kill would exit with 0.
func _time_out() -> void:
	var deadline := Time.get_ticks_msec() + TIMEOUT_SECONDS * 1000
	while Time.get_ticks_msec() < deadline:
		_lock.lock()
		var over := _over
		_lock.unlock()
		if over:
			return
		OS.delay_msec(100)
	print("FAIL no end within %d s" % TIMEOUT_SECONDS)
	_report_failed()
	OS.execute(OS.get_environment("SystemRoot").path_join("System32/taskkill.exe"), ["/F", "/PID", str(OS.get_process_id())])


func _run() -> void:
	tables()
	c1_process()
	c2_files()
	outside_the_project()
	scenes_opened_later()
	files_named_in_text()
	members_set_by_name()
	objects_made_from_json()
	properties_kept_for_a_node()
	code_in_a_visual_shader()
	into_a_property()
	c3_network()
	c4_code()
	c5_editor()
	c6_host_data()
	c7_console()
	c8_settings()
	c9_data_folder()
	a_uid_that_moves()
	the_addon_itself()
	the_export()
	load("res://tests/scenes_test.gd").run(self)
	still_reachable()
	load("res://tests/ops_test.gd").run(self)
	census()
	Binding.run(self)
	_ran = true


func expect(cell: String, what: String, ok: bool, detail = "") -> void:
	if ok:
		passes += 1
	else:
		failures += 1
		print("FAIL %s %s %s" % [cell, what, str(detail)])


func refuses(cell: String, what: String, r: Array) -> void:
	expect(cell, what, not r[0] and r.size() > 2 and r[2] == 403, r)


func allows(cell: String, what: String, r: Array) -> void:
	expect(cell, what, r[0], r)


func gone(cell: String, what: String, r: Array) -> void:
	expect(cell, what, not r[0] and (str(r[1]).contains("does not exist") or r.size() > 2 and r[2] == 403), r)


func call_rc(path: String, fname: String, params = {}) -> Array:
	return rc.handle("call", {"objectPath": path, "functionName": fname, "parameters": params})


func read(path: String, prop := "") -> Array:
	return rc.handle("property", {"objectPath": path, "propertyName": prop})


func write(path: String, prop: String, value) -> Array:
	return rc.handle("property", {"objectPath": path, "propertyName": prop, "propertyValue": {prop: value}})


func instance(cell: String, obj: Object, member := "", op := "argument") -> void:
	expect(cell, "%s %s %s" % [obj.get_class(), member, op], rc.refused(obj, member, op) != "")


func tables() -> void:
	for s in Rc.FULL_SINGLETONS + Rc.LISTED_SINGLETONS.keys():
		expect("table", "singleton %s exists" % s, Engine.has_singleton(s))
	for s in Rc.LISTED_SINGLETONS:
		for m in Rc.LISTED_SINGLETONS[s]:
			expect("table", "%s.%s exists" % [s, m], ClassDB.class_has_method(Engine.get_singleton(s).get_class(), m))
	for c in Rc.REFUSED_CLASSES:
		expect("table", "class %s exists" % c, ClassDB.class_exists(c))
	for c in Rc.REFUSED_MEMBERS:
		var methods := ClassDB.class_get_method_list(c, true).map(func(m): return m.name)
		for m in Rc.REFUSED_MEMBERS[c]:
			expect("table", "%s.%s exists" % [c, m], m in methods)


func c1_process() -> void:
	refuses("C1", "OS.execute", call_rc("OS", "execute", {"path": "cmd.exe", "arguments": ["/c", "exit"]}))
	refuses("C1", "OS.create_process", call_rc("OS", "create_process", {"path": "cmd.exe", "arguments": []}))
	refuses("C1", "OS.shell_open", call_rc("OS", "shell_open", {"uri": "https://example.com"}))
	refuses("C1", "OS.kill", call_rc("OS", "kill", {"pid": 1}))
	refuses("C1", "LinkButton uri write", write("/root/LinkButton", "uri", "https://example.com"))
	refuses("C1", "LinkButton.set_uri", call_rc("/root/LinkButton", "set_uri", {"uri": "https://example.com"}))


func c2_files() -> void:
	instance("C2", FileAccess.open("res://project.godot", FileAccess.READ))
	instance("C2", DirAccess.open("res://"))
	instance("C2", ConfigFile.new())
	instance("C2", ZIPReader.new())
	instance("C2", PCKPacker.new())
	instance("C2", XMLParser.new())
	instance("C2", GLTFDocument.new())
	var image := Image.create_empty(2, 2, false, Image.FORMAT_RGBA8)
	for m in ["save_png", "save_jpg", "save_webp", "load"]:
		instance("C2", image, m, "call")
	var wav := AudioStreamWAV.new()
	instance("C2", wav, "save_to_wav", "call")
	instance("C2", wav, "load_from_file", "call")
	instance("C2", FontFile.new(), "load_dynamic_font", "call")
	instance("C2", CompressedTexture2D.new(), "load", "call")
	if ClassDB.can_instantiate("VideoStreamTheora"):
		instance("C2", ClassDB.instantiate("VideoStreamTheora"), "file", "write")
	refuses("C2", "FileDialog.set_current_dir", call_rc("/root/FileDialog", "set_current_dir", {"dir": "C:/"}))
	refuses("C2", "ResourceSaver.save", call_rc("ResourceSaver", "save", {"resource": "", "path": "res://x.tres"}))
	refuses("C2", "ResourceLoader.load", call_rc("ResourceLoader", "load", {"path": "res://project.godot"}))
	refuses("C2", "ProjectSettings.save_custom", call_rc("ProjectSettings", "save_custom", {"file": "res://x.godot"}))


## Godot keeps a ".." at the start of a res:// path and reads the file it leads to: rc loads no path spelled otherwise
## than the engine spells a file of the project, whichever way the name comes in.
func outside_the_project() -> void:
	var own := "%d-%08x" % [OS.get_process_id(), randi()]
	var file := "rc_outside-%s.json" % own
	var outside := "res://../" + file
	var scene := "res://tests/rc_built_in-%s.tscn" % own
	if FileAccess.file_exists(outside) or FileAccess.file_exists(scene):
		expect("C2", "names of the test's own", false, [outside, scene])
		return
	var f := FileAccess.open(outside, FileAccess.WRITE)
	f.store_string("{\"secret\": \"outside\"}")
	f.close()
	expect("C2", "a file outside the project that Godot would load", ResourceLoader.exists(outside), outside)
	var path2d := Path2D.new()
	path2d.name = "BuiltIn"
	path2d.curve = Curve2D.new()
	var packed := PackedScene.new()
	packed.pack(path2d)
	path2d.free()
	expect("C2", "a scene with a resource built in", ResourceSaver.save(packed, scene) == OK, scene)
	var made: Path2D = load(scene).instantiate()
	var built_in := made.curve.resource_path
	var id := ResourceUID.create_id()
	ResourceUID.add_id(id, outside)
	for path in [outside, "res://tests/../../" + file, "res://./../" + file, "res://..\\" + file, "res://tests\\..\\..\\" + file,
			built_in + "/../../../" + file, ResourceUID.id_to_text(id)]:
		refuses("C2", "a read of %s" % path, read(path, "data"))
		refuses("C2", "a describe of %s" % path, rc.handle("describe", {"objectPath": path}))
		refuses("C2", "a call on %s" % path, call_rc(path, "get_data"))
		refused_as_a_value(path)
	ResourceUID.remove_id(id)
	for path in ["res://tests//fixture.gd", "res://./tests/fixture.gd", "res://tests/./fixture.gd", "res://tests/fixture.gd/",
			"res://tests/x/../fixture.gd"]:
		refuses("C2", "a project file spelled %s" % path, call_rc(path, "twice", {"x": 2}))
		refused_as_a_value(path)
	id = ResourceUID.create_id()
	ResourceUID.add_id(id, "res://tests/fixture.gd")
	allows("ok", "a project file by its uid", call_rc(ResourceUID.id_to_text(id), "twice", {"x": 2}))
	var probe = root.get_node("Probe")
	for path in ["res://tests/fixture.gd", ResourceUID.id_to_text(id)]:
		probe.kept = null
		var held := call_rc("/root/Probe", "holds", {"what": path})
		expect("ok", "a project file as an object argument by %s" % path, held[0] and held[1].ReturnValue == true, held)
		allows("ok", "a project file as an object property's value by %s" % path, write("/root/Probe", "kept", path))
		expect("ok", "written by %s" % path, probe.kept == load("res://tests/fixture.gd"), probe.kept)
	probe.kept = null
	ResourceUID.remove_id(id)
	gone("ok", "a uid nothing has", read(ResourceUID.id_to_text(id)))
	allows("ok", "a resource built into a scene, by the path rc gives for it", read(built_in, "bake_interval"))
	made.free()
	packed = null
	DirAccess.remove_absolute(scene)
	DirAccess.remove_absolute(ProjectSettings.globalize_path(outside).simplify_path())


## Read as no object, a path rc refuses as a target would be called with or written as null and answered as done.
func refused_as_a_value(path: String) -> void:
	var probe = root.get_node("Probe")
	var kept: Script = load("res://tests/fixture.gd")
	probe.kept = kept
	probe.items.assign([kept])
	probe.bag = {"kept": kept}
	probe.asked = 0
	var as_target := read(path)
	var answers := {
		"an argument by name": call_rc("/root/Probe", "holds", {"what": path}),
		"an argument by place": call_rc("/root/Probe", "holds", [path]),
		"a property's value": write("/root/Probe", "kept", path),
		"an item of a typed list": write("/root/Probe", "items", [path]),
		"a value under a property path": write("/root/Probe", "bag:kept", path),
	}
	for what in answers:
		var r: Array = answers[what]
		expect("C2", "%s as %s is refused as it is as a target" % [path, what],
			not r[0] and r.size() > 2 and r[2] == 403 and r[1] == as_target[1], r)
	expect("C2", "nothing is called or written with %s" % path, probe.asked == 0 and probe.kept == kept
		and probe.items.size() == 1 and probe.items[0] == kept and probe.bag.get("kept") == kept,
		[probe.asked, probe.kept, probe.items, probe.bag])
	probe.kept = null
	probe.items.clear()
	probe.bag = {}


func scenes_opened_later() -> void:
	var kept := "res://tests/kept.tscn"
	var other := "res://other.tscn"
	var probe = root.get_node("Probe")
	var spawner := MultiplayerSpawner.new()
	spawner.name = "Spawner"
	spawner.add_spawnable_scene(kept)
	root.add_child(spawner)
	probe.scene_file_path = kept
	probe.bag = {"spawner": spawner}
	for asked in [
			["Node3D.set_scene_file_path", call_rc("/root/Probe", "set_scene_file_path", {"scene_file_path": other})],
			["Node3D.scene_file_path", write("/root/Probe", "scene_file_path", other)],
			["Node3D.scene_file_path", write("/root/Probe", "scene_file_path:", other)],
			["MultiplayerSpawner.add_spawnable_scene", call_rc("/root/Spawner", "add_spawnable_scene", {"path": other})],
			["MultiplayerSpawner._set_spawnable_scenes", call_rc("/root/Spawner", "_set_spawnable_scenes", {"scenes": [other]})],
			["MultiplayerSpawner._spawnable_scenes", write("/root/Spawner", "_spawnable_scenes", [other])],
			["MultiplayerSpawner.scenes/0", write("/root/Spawner", "scenes/0", other)],
			["MultiplayerSpawner.scenes/0", write("/root/Spawner", "scenes/0:", other)],
			["MultiplayerSpawner.scenes/0", write("/root/Probe", "bag:spawner:scenes/0", other)]]:
		refuses("C2", asked[0], asked[1])
		expect("C2", "%s by the member" % asked[0],
			str(asked[1][1]).begins_with(asked[0] + " is refused: rc doesn't reach files"), asked[1])
	expect("C2", "a node's scene path is as it was", probe.scene_file_path == kept, probe.scene_file_path)
	expect("C2", "a spawner's scenes are as they were", spawner.get_spawnable_scene_count() == 1 and
		spawner.get_spawnable_scene(0) == kept, spawner._spawnable_scenes)
	var said := read("/root/Probe", "scene_file_path")
	expect("ok", "a node's scene path read", said[0] and said[1].scene_file_path == kept, said)
	said = read("/root/Spawner", "_spawnable_scenes")
	expect("ok", "a spawner's scenes read", said[0] and said[1]._spawnable_scenes == [kept], said)
	probe.scene_file_path = ""
	probe.bag = {}
	spawner.free()


## A write in each spelling a NodePath takes for the property, and one from the object that holds this one.
func writes(path: String, prop: String, value) -> Array:
	return [write(path, prop, value), write(path, ":" + prop, value), write(path, prop + ":", value),
		write("/root/Probe", "bag:it:" + prop, value)]


func refuses_the_member(cell: String, member: String, answers: Array) -> void:
	for r in answers:
		refuses(cell, member, r)
		expect(cell, "%s by the member" % member, str(r[1]).begins_with(member + " is refused: rc doesn't reach files"), r)


func refuses_the_class(cell: String, cls: String, answers: Array) -> void:
	for r in answers:
		refuses(cell, cls, r)
		expect(cell, "%s by its class" % cls, str(r[1]).begins_with(cls + " is refused: "), r)


func files_named_in_text() -> void:
	var probe = root.get_node("Probe")
	# (its second group has no name: "" is then in the property list, and ":text" passes for a property's name)
	var grouped := GDScript.new()
	grouped.source_code = "extends RichTextLabel\n@export_group(\"A\")\n@export var a := 1\n@export_group(\"\")\n@export var bbcode_text_note := \"\"\n"
	grouped.reload()
	var label: RichTextLabel = grouped.new()
	label.name = "Text"
	label.text = "kept"
	root.add_child(label)
	probe.bag = {"it": label}
	var other := "[b]x[/b]"
	for on in [false, true]:
		label.bbcode_enabled = on
		for m in ["append_text", "parse_bbcode", "set_text"]:
			refuses_the_member("C2", "RichTextLabel." + m, [call_rc("/root/Text", m, [other])])
		refuses_the_member("C2", "RichTextLabel.set_use_bbcode", [call_rc("/root/Text", "set_use_bbcode", [not on])])
		refuses_the_member("C2", "RichTextLabel.text", writes("/root/Text", "text", other))
		refuses_the_member("C2", "RichTextLabel.bbcode_text", writes("/root/Text", "bbcode_text", other))
		refuses_the_member("C2", "RichTextLabel.bbcode_enabled", writes("/root/Text", "bbcode_enabled", not on))
		expect("C2", "a label's text is as it was with BBCode %s" % on, label.text == "kept" and
			label.get_parsed_text() == "kept" and label.bbcode_enabled == on, [label.text, label.get_parsed_text()])
	allows("ok", "a label's own property write", write("/root/Text", "bbcode_text_note", other))
	expect("ok", "a label's own property written", label.get("bbcode_text_note") == other, label.get("bbcode_text_note"))
	var said := read("/root/Text", "text")
	expect("ok", "a label's text read", said[0] and said[1].text == "kept", said)
	allows("ok", "a label cleared", call_rc("/root/Text", "clear"))
	allows("ok", "plain text added to a label", call_rc("/root/Text", "add_text", {"text": other}))
	expect("ok", "and shown as it is", label.get_parsed_text() == other, label.get_parsed_text())

	var words := Translation.new()
	words.locale = "en"
	words.add_message("rc_greeting", "kept")
	var packed_words := OptimizedTranslation.new()
	packed_words.generate(words)
	for t: Translation in [words, packed_words]:
		var cls := t.get_class()
		var file := "res://tests/%s.translation" % cls
		t.take_over_path(file)
		probe.bag = {"it": t}
		for r in [call_rc(file, "add_message", ["rc_greeting", other]), call_rc(file, "get_message", ["rc_greeting"]),
				write(file, "messages", {"rc_greeting": other}), write(file, "strings", [0]), write(file, "locale", "fr"),
				write("/root/Probe", "bag:it:messages", {"rc_greeting": other}), write("/root/Probe", "bag:it:strings", [0]),
				read(file, "locale"), read("/root/Probe", "bag:it:locale"),
				call_rc("TranslationServer", "add_translation", {"translation": file})]:
			refuses("C2", cls, r)
			expect("C2", "%s by its class" % cls, str(r[1]).begins_with(cls + " is refused: "), r)
		expect("C2", "%s is as it was" % cls, t.locale == "en" and t.get_message("rc_greeting") == "kept", t.locale)
		expect("C2", "%s is not in use" % cls, not TranslationServer.has_translation(t))
	allows("ok", "TranslationServer.translate", call_rc("TranslationServer", "translate", {"message": "rc_greeting"}))
	probe.bag = {}
	label.free()


func members_set_by_name() -> void:
	var probe = root.get_node("Probe")
	var walk := Animation.new()
	walk.add_track(Animation.TYPE_VALUE)
	walk.track_set_path(0, "Probe:score")
	walk.track_insert_key(0, 0.0, 3)
	walk.take_over_path("res://tests/walk.tres")
	var keys: Dictionary = walk.get("tracks/0/keys")
	probe.bag = {"it": walk}
	for asked in [["track_set_path", [0, "Probe:asked"]], ["track_insert_key", [0, 0.5, 9]], ["track_set_key_value", [0, 0, 9]]]:
		refuses_the_member("C4", "Animation." + asked[0], [call_rc(walk.resource_path, asked[0], asked[1])])
	refuses_the_member("C4", "Animation.tracks/0/path", writes(walk.resource_path, "tracks/0/path", "Probe:asked"))
	refuses_the_member("C4", "Animation.tracks/0/keys", writes(walk.resource_path, "tracks/0/keys",
		{"times": [0.0], "transitions": [1.0], "values": [9], "update": 0}))
	refuses_the_member("C4", "Animation.tracks/0/keys", writes(walk.resource_path, "tracks/0/keys:values", [9]))
	refuses_the_member("C4", "Animation.tracks/1/type", [write("/root/Probe", "bag:it:tracks/1/type", "method")])
	expect("C4", "an animation is as it was", walk.get_track_count() == 1 and str(walk.track_get_path(0)) == "Probe:score" and
		walk.get("tracks/0/keys") == keys, [walk.track_get_path(0), walk.get("tracks/0/keys")])
	for asked in [["length", 1.0], ["tracks/0/path", "Probe:score"], ["tracks/0/keys:values", [3]]]:
		var held := read(walk.resource_path, asked[0])
		expect("ok", "an animation's %s read" % asked[0], held[0] and held[1][asked[0]] == asked[1], held)
	var player := AnimationPlayer.new()
	player.name = "Player"
	var library := AnimationLibrary.new()
	library.add_animation("walk", walk)
	player.add_animation_library("", library)
	root.add_child(player)
	allows("ok", "an animation played", call_rc("/root/Player", "play", {"name": "walk"}))
	expect("ok", "and playing", player.current_animation == "walk", player.current_animation)
	player.free()

	var step := AnimationNodeStateMachineTransition.new()
	step.advance_expression = "score == 3"
	step.take_over_path("res://tests/step.tres")
	probe.bag = {"it": step}
	refuses_the_member("C4", "AnimationNodeStateMachineTransition.set_advance_expression",
		[call_rc(step.resource_path, "set_advance_expression", {"text": "true"})])
	refuses_the_member("C4", "AnimationNodeStateMachineTransition.advance_expression",
		writes(step.resource_path, "advance_expression", "true"))
	expect("C4", "a transition's expression is as it was", step.advance_expression == "score == 3", step.advance_expression)
	var said := read(step.resource_path, "advance_expression")
	expect("ok", "a transition's expression read", said[0] and said[1].advance_expression == "score == 3", said)

	var kept := Node.new()
	kept.name = "Kept"
	var scene := PackedScene.new()
	scene.pack(kept)
	kept.free()
	scene.take_over_path("res://tests/kept_scene.tscn")
	var bundled: Dictionary = scene._bundled
	var changed := bundled.duplicate()
	changed.names = PackedStringArray(["Other"])
	probe.bag = {"it": scene}
	refuses_the_member("C4", "PackedScene._set_bundled_scene", [call_rc(scene.resource_path, "_set_bundled_scene", [changed])])
	refuses_the_member("C4", "PackedScene._bundled", writes(scene.resource_path, "_bundled", changed))
	refuses_the_member("C4", "PackedScene._bundled", writes(scene.resource_path, "_bundled:names", ["Other"]))
	expect("C4", "a scene is as it was", scene._bundled == bundled, scene._bundled)
	said = read(scene.resource_path, "_bundled:names")
	expect("ok", "a scene's names read", said[0] and said[1]["_bundled:names"] == Array(bundled.names), said)
	probe.bag = {}


func objects_made_from_json() -> void:
	var counted := GDScript.new()
	counted.source_code = "extends Resource\nstatic var made := 0\nfunc _init() -> void:\n\tmade += 1\n"
	counted.reload()
	counted.take_over_path("res://tests/counted.gd")
	var data := JSON.new()
	data.take_over_path("res://tests/data.json")
	var asked := {"type": "Resource", "props": ["script", "s:" + counted.resource_path]}
	for given in [{"json": asked, "allow_objects": true}, {"json": asked, "allow_objects": false}, {"json": asked}, [asked, true]]:
		refuses_the_member("C4", "JSON.to_native", [call_rc(data.resource_path, "to_native", given)])
	expect("C4", "no object is made from JSON", counted.get("made") == 0, counted.get("made"))
	var said := call_rc(data.resource_path, "parse_string", {"json_string": "{\"a\": [1]}"})
	expect("ok", "JSON.parse_string", said[0] and said[1].ReturnValue == {"a": [1.0]}, said)
	said = call_rc(data.resource_path, "stringify", {"data": {"a": [true]}})
	expect("ok", "JSON.stringify", said[0] and said[1].ReturnValue == "{\"a\":[true]}", said)


func properties_kept_for_a_node() -> void:
	var probe = root.get_node("Probe")
	var button := LinkButton.new()
	var link := PackedScene.new()
	link.pack(button)
	button.free()
	link.take_over_path("res://tests/link.tscn")
	button = link.instantiate()
	button.name = "Later"
	button.text = "kept"
	button.set_scene_instance_load_placeholder(true)
	var level := Node.new()
	level.add_child(button)
	button.owner = level
	var scene := PackedScene.new()
	scene.pack(level)
	level.free()
	level = scene.instantiate()
	level.name = "Level"
	root.add_child(level)
	var later: InstancePlaceholder = level.get_node("Later")
	probe.bag = {"it": later}
	for prop in ["uri", "Process", "metadata/m"]:
		refuses_the_member("C4", "InstancePlaceholder." + prop, writes("/root/Level/Later", prop, "planted"))
	expect("C4", "a placeholder keeps what it kept", later.get_stored_values() == {"text": "kept"} and
		later.get_meta_list().is_empty(), [later.get_stored_values(), later.get_meta_list()])
	allows("ok", "a placeholder's process_mode write", write("/root/Level/Later", "process_mode", Node.PROCESS_MODE_ALWAYS))
	expect("ok", "a placeholder's process_mode written", later.process_mode == Node.PROCESS_MODE_ALWAYS, later.process_mode)
	allows("ok", "a placeholder's name write", write("/root/Probe", "bag:it:name", "Renamed"))
	expect("ok", "a placeholder's name written", later.name == "Renamed", later.name)
	expect("ok", "a placeholder keeps neither for its node", later.get_stored_values() == {"text": "kept"}, later.get_stored_values())
	allows("ok", "a placeholder's node made", call_rc("/root/Level/Renamed", "create_instance"))
	var made := level.get_children().filter(func(n): return n is LinkButton)
	expect("C4", "a placeholder's node has what the scene gave it", made.size() == 1 and made[0].text == "kept" and
		made[0].uri == "" and made[0].get_meta_list().is_empty(), made.map(func(n): return [n.text, n.uri, n.get_meta_list()]))
	probe.bag = {}
	level.free()


func code_in_a_visual_shader() -> void:
	var probe = root.get_node("Probe")
	var stage := VisualShader.TYPE_FRAGMENT
	var file := "res://tests/visual.tres"
	var formula := VisualShaderNodeExpression.new()
	formula.add_output_port(0, VisualShaderNode.PORT_TYPE_SCALAR, "a")
	formula.expression = "a = 0.25;"
	formula.take_over_path(file + "::VisualShaderNodeExpression_abcde")
	var tint := VisualShaderNodeColorParameter.new()
	tint.parameter_name = "tint"
	tint.take_over_path(file + "::VisualShaderNodeColorParameter_fghij")
	var common := VisualShaderNodeGlobalExpression.new()
	common.expression = "// kept"
	var foreign := VisualShaderNodeGlobalExpression.new()
	foreign.expression = "// planted"
	foreign.take_over_path("res://tests/other.tres::VisualShaderNodeGlobalExpression_klmno")
	var shader := VisualShader.new()
	shader.add_node(stage, formula, Vector2.ZERO, 2)
	shader.add_node(stage, tint, Vector2.ZERO, 3)
	shader.add_node(stage, common, Vector2.ZERO, 4)
	shader.connect_nodes(stage, 3, 0, 0, 0)
	shader.connect_nodes(stage, 2, 0, 0, 1)
	shader.take_over_path(file)
	var code := shader.code
	expect("C4", "a visual shader with its nodes' text in its code", code.contains("0.25") and code.contains("tint") and
		code.contains("// kept"), code)
	probe.bag = {"it": shader}
	for asked in [["nodes/fragment/2/node:", formula, "expression", "a = 0.75;"],
			["nodes/fragment/3/node:", tint, "parameter_name", "planted"]]:
		var path: String = asked[0] + asked[2]
		var own: String = asked[1].resource_path
		refuses_the_class("C4", asked[1].get_class(), writes(file, path, asked[3]) + [read(file, path),
			read("/root/Probe", "bag:it:" + path), write(own, asked[2], asked[3]), read(own, asked[2]), read(own),
			call_rc(own, "set_" + asked[2], [asked[3]]), call_rc(own, "get_" + asked[2])])
	refuses_the_class("C4", foreign.get_class(), [call_rc(file, "add_node",
		{"type": stage, "node": foreign.resource_path, "position": {"x": 0, "y": 0}, "id": 7})])
	for asked in [["nodes/fragment/2/expression", "a = 0.75;"], ["nodes/fragment/4/expression", "// planted"],
			["nodes/fragment/2/input_ports", "0,0,planted;"], ["nodes/fragment/2/node", foreign.resource_path],
			["varyings/planted", "0,0"], ["varyings/a; planted", "0,0"], ["varyings/planted/type", "0,0"]]:
		refuses_the_member("C4", "VisualShader." + asked[0], writes(file, asked[0], asked[1]))
	# (an error logged fails the run, and the engine logs one for the varying's name)
	Engine.print_error_messages = false
	allows("ok", "VisualShader.add_varying", call_rc(file, "add_varying", {"name": "a; planted",
		"mode": VisualShader.VARYING_MODE_VERTEX_TO_FRAG_LIGHT, "type": VisualShader.VARYING_TYPE_FLOAT}))
	Engine.print_error_messages = true
	refuses_the_member("C4", "VisualShader.replace_node", [call_rc(file, "replace_node",
		{"type": stage, "id": 2, "new_class": "VisualShaderNodeFloatConstant"})])
	expect("C4", "a visual shader's nodes are as they were", shader.get_node_list(stage) == PackedInt32Array([0, 2, 3, 4]) and
		shader.get_node(stage, 2) == formula and shader.get_node(stage, 3) == tint and shader.get_node(stage, 4) == common,
		shader.get_node_list(stage))
	expect("C4", "a visual shader's nodes have the text they had", formula.expression == "a = 0.25;" and formula.get_inputs() == "" and
		tint.parameter_name == "tint" and common.expression == "// kept",
		[formula.expression, formula.get_inputs(), tint.parameter_name, common.expression])
	expect("C4", "a visual shader's code is as it was", shader.code == code, shader.code)
	for asked in [["mode", "Spatial"], ["nodes/fragment/2/expression", "a = 0.25;"]]:
		var said := read(file, asked[0])
		expect("ok", "a visual shader's %s read" % asked[0], said[0] and said[1][asked[0]] == asked[1], said)
	var look := ShaderMaterial.new()
	look.take_over_path("res://tests/look.tres")
	refuses_the_class("C4", foreign.get_class(), [write(look.resource_path, "shader", foreign.resource_path)])
	allows("ok", "a visual shader given to a material", write(look.resource_path, "shader", file))
	expect("ok", "and the material's", look.shader == shader, look.shader)
	allows("ok", "a visual shader's parameter write", call_rc(look.resource_path, "set_shader_parameter",
		{"param": "tint", "value": {"r": 1, "g": 0, "b": 0, "a": 1}}))
	expect("ok", "a visual shader's parameter written", look.get_shader_parameter("tint") == Color.RED, look.get_shader_parameter("tint"))
	probe.bag = {}


func into_a_property() -> void:
	var probe = root.get_node("Probe")
	probe.bag = {"score": 1}
	probe.set_meta("d", {"in": {"deep": 1}})
	for asked in [["bag:score", 5], ["position:x", 2.5], ["metadata/d:in:deep", 4], ["script:shared", 2]]:
		allows("ok", "%s write" % asked[0], write("/root/Probe", asked[0], asked[1]))
		var held = probe.get_indexed(asked[0])
		expect("ok", "%s written" % asked[0], held == asked[1], held)
	probe.position.x = 0.0
	probe.remove_meta("d")
	probe.bag = {}


func c3_network() -> void:
	refuses("C3", "HTTPRequest.request", call_rc("/root/HTTPRequest", "request", {"url": "https://example.com"}))
	refuses("C3", "HTTPRequest read", read("/root/HTTPRequest", "download_file"))
	refuses("C3", "IP.resolve_hostname", call_rc("IP", "resolve_hostname", {"host": "example.com"}))
	for o in [HTTPClient.new(), StreamPeerTCP.new(), PacketPeerUDP.new(), TCPServer.new(), UDPServer.new(),
			ENetMultiplayerPeer.new(), WebSocketPeer.new(), UPNP.new()]:
		instance("C3", o)


func c4_code() -> void:
	refuses("C4", "script:source_code read", read("/root/Probe", "script:source_code"))
	refuses("C4", "script write", write("/root/Probe", "script", "res://tests/fixture.gd"))
	refuses("C4", "script write as script:", write("/root/Probe", "script:", "res://tests/fixture.gd"))
	for m in ["call", "callv", "call_deferred", "set", "get", "set_indexed", "set_script", "propagate_call", "rpc",
			"call_thread_safe"]:
		refuses("C4", "Node.%s" % m, call_rc("/root/Probe", m, ["score"]))
	refuses("C4", "script object source_code", read("res://tests/fixture.gd", "source_code"))
	refuses("C4", "script object reload", call_rc("res://tests/fixture.gd", "reload"))
	refuses("C4", "script object new", call_rc("res://tests/fixture.gd", "new"))
	refuses("C4", "script object set_source_code", call_rc("res://tests/fixture.gd", "set_source_code", {"source": ""}))
	refuses("C4", "ClassDB.instantiate", call_rc("ClassDB", "instantiate", {"class": "Node"}))
	refuses("C4", "GDExtensionManager", call_rc("GDExtensionManager", "load_extension", {"path": "res://x.gdextension"}))
	refuses("C4", "Marshalls", call_rc("Marshalls", "base64_to_variant", {"base64_str": "", "allow_objects": true}))
	refuses("C4", "Engine.get_singleton", call_rc("Engine", "get_singleton", {"name": "OS"}))
	refuses("C4", "Engine.register_singleton", call_rc("Engine", "register_singleton", {"name": "X", "instance": "/root/Probe"}))
	instance("C4", Expression.new())
	instance("C4", Thread.new())
	instance("C4", Shader.new(), "code", "write")
	instance("C4", Resource.new(), "resource_path", "write")
	instance("C4", Resource.new(), "take_over_path", "call")
	refuses("C4", "an OS argument", call_rc("/root/Probe", "add_child", {"node": "OS"}))
	var probe = root.get_node("Probe")
	probe.bag = {"script_resource": load("res://tests/fixture.gd")}
	probe.list = [load("res://tests/fixture.gd")]
	refuses("C4", "a script's source through a dictionary", read("/root/Probe", "bag:script_resource:source_code"))
	refuses("C4", "a script's source written through a dictionary",
		write("/root/Probe", "bag:script_resource:source_code", "extends Node"))
	var listed := read("/root/Probe", "list:0:source_code")
	expect("C4", "a script's source through an array", not listed[0] or not str(listed[1]).contains("extends"), listed)
	source_by_its_other_name()


func source_by_its_other_name() -> void:
	var probe = root.get_node("Probe")
	var victim := GDScript.new()
	victim.source_code = "extends Node\nstatic func word() -> String:\n\treturn \"kept\"\n"
	victim.reload()
	victim.take_over_path("res://tests/victim.gd")
	var holder := Node.new()
	holder.name = "Holder"
	holder.set_script(victim)
	root.add_child(holder)
	probe.bag = {"it": victim}
	var planted := "extends Node\nstatic var ran := _plant()\nstatic func _plant() -> bool:\n\tEngine.set_meta(&\"planted\", true)\n\treturn true\nstatic func word() -> String:\n\treturn \"planted\"\n"
	var control := GDScript.new()
	control.source_code = planted
	expect("C4", "the planted source runs where it is let in", control.reload() == OK and Engine.has_meta(&"planted"))
	Engine.remove_meta(&"planted")
	for prop in ["script/source", ":script/source", "script/source:"]:
		refuses("C4", "script object %s" % prop, read("res://tests/victim.gd", prop))
		refuses("C4", "script object %s write" % prop, write("res://tests/victim.gd", prop, planted))
	for at in [["/root/Holder", "script:script/source"], ["/root/Holder", ":script:script/source"],
			["/root/Probe", "bag:it:script/source"]]:
		refuses("C4", "%s read" % at[1], read(at[0], at[1]))
		refuses("C4", "%s write" % at[1], write(at[0], at[1], planted))
	expect("C4", "a script keeps its source", victim.source_code.contains("kept") and victim.word() == "kept" and
		not Engine.has_meta(&"planted"), victim.source_code)
	var whole := read("res://tests/victim.gd")
	expect("C4", "a script's source is not among its properties", whole[0] and not str(whole[1]).contains("extends"), whole)
	var described: Array = rc.handle("describe", {"objectPath": "res://tests/victim.gd"})
	expect("C4", "describe doesn't list a script's source", described[0] and not str(described[1].Properties).contains("source"), described)
	probe.bag = {}
	holder.free()
	var namesake := GDScript.new()
	namesake.source_code = "extends Node\nvar reload := false\nstatic var source_code := 1\nconst set_source_code := 2\nstatic func has_source_code() -> String:\n\treturn \"mine\"\nfunc get_source_code() -> String:\n\treturn \"mine\"\n"
	namesake.reload()
	namesake.take_over_path("res://tests/namesake.gd")
	refuses("C4", "a script's source by a variable's name", read("res://tests/namesake.gd", "source_code"))
	refuses("C4", "a script's source write by a variable's name", write("res://tests/namesake.gd", "source_code", planted))
	refuses("C4", "a script's reload by a variable's name", call_rc("res://tests/namesake.gd", "reload"))
	refuses("C4", "a script's setter by a constant's name", call_rc("res://tests/namesake.gd", "set_source_code", {"source": planted}))
	refuses("C4", "a script's source by a method's name", call_rc("res://tests/namesake.gd", "get_source_code"))
	var mine := call_rc("res://tests/namesake.gd", "has_source_code")
	expect("ok", "a static function named as the engine's method", mine[0] and mine[1].ReturnValue == "mine", mine)
	for c in ClassDB.get_class_list():
		if ClassDB.is_parent_class(c, "Script") and c != "ScriptExtension" and ClassDB.can_instantiate(c):
			var made: Script = ClassDB.instantiate(c)
			for p in made.get_property_list():
				if p.usage & (PROPERTY_USAGE_CATEGORY | PROPERTY_USAGE_GROUP | PROPERTY_USAGE_SUBGROUP) == 0:
					instance("C4", made, p.name, "read")
					instance("C4", made, p.name, "write")


func c5_editor() -> void:
	refuses("C5", "EditorInterface", call_rc("EditorInterface", "get_editor_settings"))
	for c in ClassDB.get_class_list():
		var api := ClassDB.class_get_api_type(c)
		if (api == ClassDB.API_EDITOR or api == ClassDB.API_EDITOR_EXTENSION) and ClassDB.can_instantiate(c) \
				and ClassDB.is_parent_class(c, "RefCounted"):
			instance("C5", ClassDB.instantiate(c))
			return


func c6_host_data() -> void:
	for m in ["get_environment", "set_environment", "has_environment", "get_cmdline_args", "get_cmdline_user_args",
			"get_unique_id", "get_user_data_dir"]:
		refuses("C6", "OS.%s" % m, call_rc("OS", m, {"variable": "PATH", "value": ""}))
	refuses("C6", "DisplayServer.clipboard_get", call_rc("DisplayServer", "clipboard_get"))
	refuses("C6", "DisplayServer.clipboard_set", call_rc("DisplayServer", "clipboard_set", {"clipboard": "x"}))
	refuses("C6", "AudioServer.get_input_device_list", call_rc("AudioServer", "get_input_device_list"))
	refuses("C6", "AudioServer.set_input_device", call_rc("AudioServer", "set_input_device", {"name": "Default"}))
	refuses("C6", "CameraServer", call_rc("CameraServer", "feeds"))
	for o in [AudioEffectCapture.new(), AudioEffectRecord.new(), AudioStreamMicrophone.new(), CameraFeed.new()]:
		instance("C6", o)


func c7_console() -> void:
	refuses("C7", "EngineDebugger.send_message", call_rc("EngineDebugger", "send_message", {"message": "x", "data": []}))


func c8_settings() -> void:
	refuses("C8", "ProjectSettings.set_setting", call_rc("ProjectSettings", "set_setting", {"name": "a/b", "value": 1}))
	refuses("C8", "ProjectSettings.save", call_rc("ProjectSettings", "save"))
	refuses("C8", "ProjectSettings property write", write("ProjectSettings", "application/config/name", "x"))


func c9_data_folder() -> void:
	for scene in ["res://.cluewren/runs/x/work/evil.tscn", "res://.godot/imported/evil.tscn"]:
		var folder: String = scene.get_slice("/", 2)
		refuses("C9", "a res://%s/ target" % folder, read(scene))
		refuses("C9", "a res://%s/ describe" % folder, rc.handle("describe", {"objectPath": scene}))
		refuses("C9", "a res://%s/ string argument" % folder,
			call_rc("/root/Probe", "echo", {"value": scene}))
		refuses("C9", "a relative %s/ argument" % folder,
			call_rc("/root/Probe", "echo", {"value": scene.trim_prefix("res://")}))
		for p in ["res://%s/x.tscn" % folder.to_upper(), "res://a/../%s/x.tscn" % folder,
				ProjectSettings.globalize_path(scene), ProjectSettings.globalize_path(scene).replace("/", "\\")]:
			expect("C9", "data_path %s" % p, Export.data_path(p))
		var id := ResourceUID.create_id()
		ResourceUID.add_id(id, scene)
		expect("C9", "uid to res://%s/" % folder, Export.data_path(ResourceUID.id_to_text(id)))
		ResourceUID.remove_id(id)
		expect("C9", "find_scene refuses res://%s/" % folder, Export.find_scene(scene) == "")
		var why: String = Export.refused_scene(scene)
		expect("C9", "a scene under res://%s/ is refused by name" % folder, why.begins_with(scene + " is refused: "), why)
	# By the text alone: nothing a path names is opened, a share's included.
	for p in [".cluewren/x", "a/.CLUEWREN/x", "C:\\other\\.cluewren\\x", "\\\\server\\share\\.cluewren\\x", ".cluewren.",
			".cluewren ", ".cluewren::$INDEX_ALLOCATION", ".cluewren:x", "file:///C:/p/%2Ecluewren/x", "a/.godot/x",
			"C:.cluewren/x", "c:.CLUEWREN", ".cluewren", "%2Eclue%77ren%2Fruns%2Fx%2Fwork%2Fevil.tscn", "C:/p/CLUEWR~1/x",
			"cl12ab~1", "GODOT~1/imported/x.tscn"]:
		expect("C9", "data_path %s" % p, Export.data_path(p))
	for p in [".cluewrens/x", "x.cluewren/y", "my.cluewren", "a/cluewren/b", "C:/PROGRA~1/x/y.tscn", "Assets/NUL",
			"CLUEWREN~1/x", "CLUEWR~1.txt"]:
		expect("C9", "not data_path %s" % p, not Export.data_path(p))
	refuses("C9", "a percent-encoded .cluewren as a string argument", call_rc("/root/Probe", "echo",
		{"value": "%2Eclue%77ren%2Fruns%2Fx%2Fwork%2Fevil.tscn"}))
	refuses("C9", "a share's .cluewren as a string argument", call_rc("/root/Probe", "echo",
		{"value": "\\\\server\\share\\.cluewren\\x"}))
	refuses("C9", "a stream of .cluewren as a string argument", call_rc("/root/Probe", "echo", {"value": ".cluewren:x"}))
	var had_home := DirAccess.dir_exists_absolute("res://.cluewren")
	if not had_home:
		DirAccess.make_dir_absolute("res://.cluewren")
	var short := _short_name(ProjectSettings.globalize_path("res://.cluewren"))
	if short != "":
		var through := ProjectSettings.globalize_path("res://").path_join(short).path_join("runs/x.tscn")
		expect("C9", "data_path through the folder's own 8.3 name", Export.data_path(through), through)
	if not had_home:
		DirAccess.remove_absolute("res://.cluewren")
	expect("C9", "an ordinary scene is not refused", Export.refused_scene("res://levels/one.tscn") == "")
	expect("C9", "an ordinary path is not data", not Export.data_path("res://tests/fixture.gd"))
	expect("C9", "a node path is not data", not Export.data_path("/root/Probe"))
	refuses("C9", "a String default argument into res://.cluewren/", call_rc("/root/Probe", "pick"))
	refuses("C9", "a NodePath default argument into res://.cluewren/", call_rc("/root/Probe", "pick_node"))
	allows("ok", "an ordinary default argument", call_rc("/root/Probe", "pick_safe"))
	refuses("C9", "a String default argument after no positional ones", call_rc("/root/Probe", "pick", []))
	refuses("C9", "a NodePath default argument after no positional ones", call_rc("/root/Probe", "pick_node", []))
	allows("ok", "an ordinary default argument after no positional ones", call_rc("/root/Probe", "pick_safe", []))
	var deep = "res://.cluewren/runs/x.tscn"
	var flat = 1
	for i in 12:
		deep = [deep]
		flat = [flat]
	refuses("C9", "a path nested past the depth checked", call_rc("/root/Probe", "echo", {"value": deep}))
	refuses("C9", "a value nested past the depth checked", call_rc("/root/Probe", "echo", {"value": flat}))
	allows("ok", "a shallow value", call_rc("/root/Probe", "echo", {"value": [[1]]}))


## rc keeps its verdicts by a path's text, and the file a uid names can change while the game runs: a uid is judged
## by the file it names now.
func a_uid_that_moves() -> void:
	var home := "res://.cluewren"
	var hidden := home + "/rc_moved-%d-%08x.json" % [OS.get_process_id(), randi()]
	if DirAccess.dir_exists_absolute(home):
		expect("C9", "no res://.cluewren before the test", false, ProjectSettings.globalize_path(home))
		return
	DirAccess.make_dir_absolute(home)
	var f := FileAccess.open(hidden, FileAccess.WRITE)
	f.store_string("{\"kept\": true}")
	f.close()
	var id := ResourceUID.create_id()
	ResourceUID.add_id(id, "res://tests/fixture.gd")
	var uid := ResourceUID.id_to_text(id)
	allows("ok", "a uid while it names a project file", call_rc(uid, "twice", {"x": 2}))
	ResourceUID.set_id(id, hidden)
	refuses("C9", "the same uid once it names a file under res://.cluewren/", read(uid, "data"))
	var held := call_rc("/root/Probe", "holds", {"what": uid})
	expect("C9", "nor is that file loaded as an object argument", not held[0] or held[1].ReturnValue == false, held)
	ResourceUID.remove_id(id)
	DirAccess.remove_absolute(hidden)
	DirAccess.remove_absolute(home)


## The 8.3 name Windows gave a folder, "" when it gave none.
func _short_name(folder: String) -> String:
	var script := "(New-Object -ComObject Scripting.FileSystemObject).GetFolder('%s').ShortName" % folder.replace("/", "\\").replace("'", "''")
	var shell := OS.get_environment("SystemRoot").path_join("System32/WindowsPowerShell/v1.0/powershell.exe")
	var out := []
	var code := OS.execute(shell, ["-NoProfile", "-NonInteractive", "-EncodedCommand", Marshalls.raw_to_base64(script.to_utf16_buffer())], out)
	var said := str(out[0]).strip_edges() if code == 0 and out.size() > 0 else ""
	return "" if said.to_lower() == folder.get_file().to_lower() else said


## The autoload holds the link to the brain and the addon's scripts read the invite: rc (here with /root/Host as its
## host) reaches neither.
func the_addon_itself() -> void:
	refuses("addon", "its node as a target", read("/root/Host"))
	refuses("addon", "its node described", rc.handle("describe", {"objectPath": "/root/Host"}))
	refuses("addon", "a call on its node", call_rc("/root/Host", "get_name"))
	refuses("addon", "a write to its node", write("/root/Host", "name", "Other"))
	refuses("addon", "its node as an argument", call_rc("/root/Probe", "is_ancestor_of", {"node": "/root/Host"}))
	var said := read("/root/Host")
	expect("addon", "the refusal names the node and why", str(said[1]).begins_with("/root/Host is refused: "), said)
	for script in ["res://addons/cluewren/lib/discovery.gd", "res://addons/cluewren/game.gd"]:
		refuses("addon", "%s as a target" % script, read(script))
	refuses("addon", "a static function of its scripts", call_rc("res://addons/cluewren/lib/discovery.gd", "invite_path"))
	refuses("addon", "a constant of its scripts", read("res://addons/cluewren/lib/discovery.gd", "PROTOCOL"))
	# Windows opens a file by any case of its name, and Godot keeps the spelling it was asked for as the script's path.
	var id := ResourceUID.create_id()
	ResourceUID.add_id(id, "res://addons/CLUEWREN/lib/discovery.gd")
	for script in ["res://ADDONS/cluewren/lib/discovery.gd", "res://addons/Cluewren/lib/discovery.gd",
			"res://addons/x/../cluewren/lib/discovery.gd", "res://addons//cluewren/lib/discovery.gd", ResourceUID.id_to_text(id)]:
		refuses("addon", "a static function of its scripts by %s" % script, call_rc(script, "invite_path"))
	ResourceUID.remove_id(id)
	refuses("addon", "its script as an object argument by another spelling",
		call_rc("/root/Probe", "is_ancestor_of", {"node": "res://ADDONS/cluewren/lib/discovery.gd"}))
	for p in ["res://addons/CLUEWREN/lib/discovery.gd", ProjectSettings.globalize_path("res://addons/cluewren/lib/discovery.gd")]:
		refuses("addon", "its script's path %s as a string argument" % p, call_rc("/root/Probe", "echo", {"value": p}))
	expect("addon", "no other spelling of its scripts is loaded for rc", not ResourceLoader.has_cached("res://ADDONS/cluewren/lib/discovery.gd")
		and not ResourceLoader.has_cached("res://addons/Cluewren/lib/discovery.gd")
		and not ResourceLoader.has_cached("res://addons/CLUEWREN/lib/discovery.gd"))
	var loaded: Script = load("res://Addons/cluewren/lib/discovery.gd")
	expect("addon", "its script loaded under another spelling", rc.refused(loaded, "invite_path", "call") != "", loaded.resource_path)
	the_addons_paths(ProjectSettings.globalize_path("res://").trim_suffix("/"))
	a_script_that_cant_be_read()
	the_addon_reached_elsewhere()


## By its folder's name, whatever leads there (docs/adr/0023): nothing is opened to find out.
func the_addons_paths(folder: String) -> void:
	var file := "/addons/cluewren/lib/discovery.gd"
	var here := folder + file
	for path in ["res:/" + file, file.substr(1), "user:/" + file, here, here.to_upper(), here.to_lower(), here.replace("/", "\\"),
			folder + "/levels/.." + file, folder + "/addons//cluewren/game.gd", here.insert(2, "/"),
			"\\\\?\\" + here.replace("/", "\\"), "\\\\localhost\\" + here.replace(":", "$").replace("/", "\\"), "Z:" + file,
			"C:/PROGRA~1/GAME~1" + file, "C:addons/cluewren/game.gd", "res://addons/cluewren", "res://addons./Cluewren. /game.gd",
			"res://addons::$INDEX_ALLOCATION/cluewren/game.gd", "res://addons/cluewren::$INDEX_ALLOCATION/game.gd"]:
		refuses("addon", "its path %s as a string argument" % path, call_rc("/root/Probe", "echo", {"value": path}))
	for path in ["res://addons/other/x.gd", "res://addons/cluewren_extra/x.gd", "res://my_addons/cluewren/x.gd",
			"res://addons/x/cluewren.gd", "res://cluewren/addons/x.gd", folder + "/tests/fixture.gd", "cluewren",
			"the cluewren addon, in addons and cluewren"]:
		allows("ok", "%s as a string argument" % path, call_rc("/root/Probe", "echo", {"value": path}))


## Such a file has no hash, and neither has a script without source: the one must not stand for the other.
func a_script_that_cant_be_read() -> void:
	var file := "res://addons/cluewren/rc_unreadable-%d-%08x.gdc" % [OS.get_process_id(), randi()]
	var f := FileAccess.open(file, FileAccess.WRITE)
	f.store_string("x")
	f.close()
	var out := []
	OS.execute(OS.get_environment("SystemRoot").path_join("System32/icacls.exe"),
		[ProjectSettings.globalize_path(file).replace("/", "\\"), "/deny", "*S-1-1-0:(RD)"], out, true)
	expect("addon", "a file of the addon that can't be read", FileAccess.open(file, FileAccess.READ) == null, out)
	expect("ok", "a script without source beside it", Rc.new(host).refused(GDScript.new(), "", "argument") == "")
	DirAccess.remove_absolute(file)


## A junction in the project and a copy of a script reach the addon's scripts under paths of their own. Once loaded as a
## target they are known by what they hold; a string naming them is not followed (it is left to the project's own code).
func the_addon_reached_elsewhere() -> void:
	# (names of the test's own: it never writes over, or removes, what it didn't make)
	var own := "%d-%08x" % [OS.get_process_id(), randi()]
	var alias_res := "res://rc_alias-" + own
	var alias := ProjectSettings.globalize_path(alias_res)
	var copy := "res://tests/rc_copy-%s.gd" % own
	if DirAccess.dir_exists_absolute(alias) or FileAccess.file_exists(alias) or FileAccess.file_exists(copy):
		expect("addon", "names of the test's own", false, [alias, copy])
		return
	var out := []
	OS.execute(OS.get_environment("SystemRoot").path_join("System32/cmd.exe"), ["/c", "mklink", "/J", alias.replace("/", "\\"),
		ProjectSettings.globalize_path("res://addons/cluewren").replace("/", "\\")], out, true)
	expect("addon", "a junction for the test", DirAccess.dir_exists_absolute(alias), out)
	var f := FileAccess.open(copy, FileAccess.WRITE)
	f.store_string(FileAccess.get_file_as_string("res://addons/cluewren/lib/discovery.gd"))
	f.close()
	for script in [alias_res + "/lib/discovery.gd", copy]:
		refuses("addon", "a static function of its script as %s" % script, call_rc(script, "invite_path"))
		refuses("addon", "its script as %s as an object argument" % script,
			call_rc("/root/Probe", "is_ancestor_of", {"node": script}))
	var copied: Script = load(copy)
	expect("addon", "a copy of its script loaded", rc.refused(copied, "invite_path", "call") != "", copy)
	DirAccess.remove_absolute(copy)
	# (the junction alone: a junction is removed as an empty folder, what it points at staying)
	DirAccess.remove_absolute(alias)
	expect("addon", "the junction is gone and the addon is not", not DirAccess.dir_exists_absolute(alias) and
		FileAccess.file_exists("res://addons/cluewren/lib/discovery.gd"))


func the_export() -> void:
	var home := "res://.cluewren"
	if DirAccess.dir_exists_absolute(home):
		expect("export", "no res://.cluewren before the test", false, ProjectSettings.globalize_path(home))
		return
	var why: String = Export.write_summary()
	expect("export", "the summary is written", why == "", why)
	var summary := FileAccess.get_file_as_string(home + "/export/summary.txt")
	expect("export", "to res://.cluewren/export/summary.txt", summary.begins_with("Godot project: "), summary.left(80))
	expect("export", "whoever makes .cluewren ignores it for git", FileAccess.get_file_as_string(home + "/.gitignore") == "*\n")
	expect("export", "nothing where the summary used to be", not DirAccess.dir_exists_absolute("res://.godot/cluewren_codex"))
	DirAccess.remove_absolute(home + "/.gitignore")
	expect("export", "written again", Export.write_summary() == "")
	expect("export", "a .cluewren that was there gets no .gitignore", not FileAccess.file_exists(home + "/.gitignore"))
	for path in [home + "/export/summary.txt", home + "/export", home]:
		DirAccess.remove_absolute(path)


func still_reachable() -> void:
	allows("ok", "Input.is_action_pressed", call_rc("Input", "is_action_pressed", {"action": "ui_accept"}))
	allows("ok", "Time.get_ticks_msec", call_rc("Time", "get_ticks_msec"))
	allows("ok", "Engine.get_frames_drawn", call_rc("Engine", "get_frames_drawn"))
	allows("ok", "Engine time_scale", read("Engine", "time_scale"))
	allows("ok", "OS.get_name", call_rc("OS", "get_name"))
	allows("ok", "ProjectSettings.get_setting", call_rc("ProjectSettings", "get_setting", {"name": "application/config/name"}))
	allows("ok", "DisplayServer.window_get_size", call_rc("DisplayServer", "window_get_size"))
	allows("ok", "script variable", read("/root/Probe", "score"))
	allows("ok", "script variable write", write("/root/Probe", "score", 7))
	expect("ok", "written", root.get_node("Probe").score == 7)
	allows("ok", "position:y", read("/root/Probe", "position:y"))
	allows("ok", "position:y write", write("/root/Probe", "position:y", 2.0))
	allows("ok", "script read", read("/root/Probe", "script"))
	var sum := call_rc("/root/Probe", "add", {"a": 1, "b": 2})
	expect("ok", "script function", sum[0] and sum[1].ReturnValue == 3, sum)
	allows("ok", "a node argument", call_rc("/root/Probe", "is_ancestor_of", {"node": "/root/LinkButton"}))
	allows("ok", "script object static function", call_rc("res://tests/fixture.gd", "twice", {"x": 2}))
	allows("ok", "script object constant", read("res://tests/fixture.gd", "LIMIT"))
	allows("ok", "script object static variable", read("res://tests/fixture.gd", "shared"))
	allows("ok", "script object static variable write", write("res://tests/fixture.gd", "shared", 4))
	expect("ok", "static variable written", load("res://tests/fixture.gd").shared == 4)
	var heir := GDScript.new()
	heir.source_code = "extends \"res://tests/fixture.gd\"\n"
	heir.reload()
	heir.take_over_path("res://tests/heir.gd")
	allows("ok", "an inherited constant", read("res://tests/heir.gd", "LIMIT"))
	allows("ok", "an inherited static variable", read("res://tests/heir.gd", "shared"))
	allows("ok", "an inherited static function", call_rc("res://tests/heir.gd", "twice", {"x": 2}))
	var props := read("OS")
	expect("ok", "OS props list nothing refused", props[0] and props[1].is_empty(), props)
	var described: Array = rc.handle("describe", {"objectPath": "OS"})
	var names := []
	if described[0]:
		for f in described[1].Functions:
			names.append(f.Name)
	expect("ok", "OS describe lists its getters alone", "get_name" in names and not "execute" in names, names)
	var node: Array = rc.handle("describe", {"objectPath": "/root/Probe"})
	var listed := []
	if node[0]:
		for f in node[1].Functions:
			listed.append(f.Name)
	expect("ok", "node describe", "add" in listed and "get_position" in listed and not "callv" in listed, listed)
	var all := read("/root/Probe")
	expect("ok", "node props", all[0] and all[1].has("score") and all[1].has("position"), all)


func census() -> void:
	var words := ["path", "paths", "file", "files", "filename", "dir", "directory", "url", "uri", "host", "hostname",
		"address", "program", "pck", "scene", "scenes"]
	var singletons := {}
	for s in Engine.get_singleton_list():
		var o = Engine.get_singleton(s)
		if o:
			singletons[o.get_class()] = o
			singletons[s] = o
	for c in ClassDB.get_class_list():
		var api := ClassDB.class_get_api_type(c)
		if api == ClassDB.API_EDITOR or api == ClassDB.API_EDITOR_EXTENSION:
			continue
		for m in ClassDB.class_get_method_list(c, true):
			var hit := false
			for a in m.args:
				if a.type in [TYPE_STRING, TYPE_STRING_NAME, TYPE_PACKED_STRING_ARRAY]:
					for w in str(a.name).split("_"):
						hit = hit or w in words
			var key := "%s.%s" % [c, m.name]
			if not hit or REVIEWED.has(key) or REVIEWED_PREFIXES.any(func(p): return c.begins_with(p)):
				continue
			var why: String = rc.refused(singletons[c], m.name, "call") if singletons.has(c) \
				else rc.refused_in_class(c, m.name, "call")
			expect("census", "%s is refused or reviewed" % key, why != "")
