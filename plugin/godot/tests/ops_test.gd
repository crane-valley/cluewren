## The game's ops as the brain's requests reach them (game.gd): a number that is none, a stop, the wheel, a new session
## and an argument of the wrong kind. Run by rc_test.gd, whose logger counts the errors a check may not log.
extends RefCounted

const Link = preload("res://addons/cluewren/lib/link.gd")


class Game extends "res://addons/cluewren/game.gd":
	var sent := []  # every answer, as the text that leaves for the brain

	func _ready() -> void:
		set_process(false)

	func send_answer(_id, _ok: bool, text: String) -> void:
		sent.append(text)

	func _write_summary() -> void:
		pass


class Editor extends "res://addons/cluewren/editor_bridge.gd":
	var forwarded := []
	var answered := []
	var refused := []

	func _forward(_id, text: String) -> bool:
		if _game_ready:
			forwarded.append(text)
		return _game_ready

	func _respond(_id, result) -> void:
		answered.append(result)

	func _respond_error(_id, _message: String, code := 400) -> void:
		refused.append(code)


static var _next_id := 0


static func run(test) -> void:
	var max_fps := Engine.max_fps
	var scene := Node3D.new()
	scene.name = "OpsScene"
	var body := CharacterBody3D.new()
	body.name = "Player"
	scene.add_child(body)
	var camera := Camera3D.new()
	camera.name = "Camera"
	scene.add_child(camera)
	test.root.add_child(scene)
	test.current_scene = scene
	numbers(test, body)
	stop(test)
	wheel(test)
	sessions(test)
	arguments(test)
	detector_settings(test)
	names_load_nothing(test)
	calls_that_cant_be_made(test)
	drag(test)
	meshes(test)
	test.current_scene = null
	scene.free()
	Engine.max_fps = max_fps


static func _game(test) -> Game:
	var game := Game.new()
	test.root.add_child(game)
	game._begin()
	game.set_process(false)
	game.active = true
	# (the frame that sees the scene lets go of everything: it comes before a check holds anything)
	game._process(0.016)
	return game


## The answers a request got at once, parsed: none when the op answers later, or stopped on an error.
static func _ask(game: Game, op: String, args := {}) -> Array:
	game.sent.clear()
	_next_id += 1
	game._handle_request({"type": "request", "id": _next_id, "op": op, "args": args})
	return _answers(game)


static func _answers(game: Game) -> Array:
	var out := []
	for text in game.sent:
		out.append(JSON.parse_string(text))
	return out


static func _ok(answers: Array) -> bool:
	return answers.size() == 1 and typeof(answers[0]) == TYPE_DICTIONARY and answers[0].get("ok", false)


static func _status(answers: Array) -> int:
	if answers.size() != 1 or typeof(answers[0]) != TYPE_DICTIONARY or answers[0].get("ok", true):
		return 0
	return int(answers[0].get("status", 0))


static func numbers(test, body: CharacterBody3D) -> void:
	var game := _game(test)
	body.velocity = Vector3(NAN, INF, -INF)
	var pose := _ask(game, "pose")
	var text: String = game.sent[0] if game.sent.size() == 1 else ""
	test.expect("numbers", "a pose is answered while the velocity is no number", _ok(pose), text)
	var velocity = pose[0].get("result", {}).get("velocity") if _ok(pose) else null
	test.expect("numbers", "NaN and the infinities leave as null", velocity == {"X": null, "Y": null, "Z": null}, text)
	test.expect("numbers", "no infinity is written as a number past every double", not text.contains("1e99999"), text)
	body.velocity = Vector3.ZERO
	game.sent.clear()
	game.respond(0, {"list": [NAN, [INF], 1.5], "map": {"deep": {"x": -INF, "y": 2}}})
	var nested := _answers(game)
	test.expect("numbers", "inside lists and maps too", _ok(nested)
		and nested[0].result == {"list": [null, [null], 1.5], "map": {"deep": {"x": null, "y": 2.0}}}, game.sent)
	game.free()


static func stop(test) -> void:
	var game := _game(test)
	var forward: String = game._move_actions()[0]
	test.expect("stop", "an action a move walks forward with", forward != "", game._move_actions())
	if forward == "":
		game.free()
		return
	test.expect("stop", "a move answers when it is over", _ask(game, "move", {"direction": {"X": 1.0, "Y": 0.0, "Z": 0.0}, "seconds": 8.0}).is_empty())
	game._process(0.016)
	test.expect("stop", "a move presses its way", Input.is_action_pressed(forward))
	_ask(game, "input", {"action": "ui_accept", "mode": "hold"})
	test.expect("stop", "release_all is answered", _ok(_ask(game, "key", {"mode": "release_all"})))
	test.expect("stop", "release_all lets go of what a move and a held action press",
		not Input.is_action_pressed(forward) and not Input.is_action_pressed("ui_accept"))
	game.sent.clear()
	game._process(0.016)
	test.expect("stop", "the move presses nothing on the frame after", not Input.is_action_pressed(forward))
	var moved := _answers(game)
	test.expect("stop", "and is answered there, not at the end of its seconds", _ok(moved) and moved[0].result.has("moved"), game.sent)
	game._process(0.016)
	test.expect("stop", "nor on the frame after that", not Input.is_action_pressed(forward))
	_ask(game, "move", {"direction": {"X": 1.0, "Y": 0.0, "Z": 0.0}, "seconds": 8.0})
	game._process(0.016)
	game._on_editor_message("release", [])
	game._process(0.016)
	test.expect("stop", "the editor's release ends a move as well", not Input.is_action_pressed(forward))
	game._release_all()
	game.free()


static func wheel(test) -> void:
	var game := _game(test)
	test.expect("wheel", "a turn of the wheel is answered", _ok(_ask(game, "key", {"key": "MouseWheelAxis", "value": 1.0})))
	test.expect("wheel", "and leaves no wheel button down", not Input.is_mouse_button_pressed(MOUSE_BUTTON_WHEEL_UP))
	_ask(game, "key", {"key": "MouseWheelAxis", "value": -1.0, "mode": "hold"})
	game._process(0.016)
	test.expect("wheel", "nor does a held one, frame after frame", not Input.is_mouse_button_pressed(MOUSE_BUTTON_WHEEL_DOWN))
	game._release_all()
	game.free()


static func _log(game: Game, message: String) -> void:
	game.detectors.errors._log_error("f", "res://game.gd", 3, "", message, false, Logger.ERROR_TYPE_ERROR, [])


## What the detectors found on a frame, by summary.
static func _found(game: Game) -> Dictionary:
	var out := {}
	var emit := func(e: Dictionary) -> void:
		if e.kind == "finding":
			out[e.finding.summary] = e.finding.count
	game.detectors.tick(emit, 0.0, 0.016, false)
	return out


static func sessions(test) -> void:
	var game := _game(test)
	game.link = Link.new()
	_log(game, "at the start")
	game._on_welcomed(false)
	_log(game, "boom")
	var first := _found(game)
	test.expect("sessions", "an error is a finding of the session it came in", first.get("Engine error: boom") == 1, first)
	test.expect("sessions", "one from before the first session too: the game was started for it",
		first.get("Engine error: at the start") == 1, first)
	game._on_closed(true)
	_log(game, "while away")
	game._on_welcomed(true)
	test.expect("sessions", "a session that comes back keeps what came meanwhile", _found(game).get("Engine error: while away") == 1)
	game._on_closed(true)
	_log(game, "between")
	game._on_welcomed(false)
	_log(game, "boom")
	var second := _found(game)
	test.expect("sessions", "a new session is told of an error the one before it saw", second.get("Engine error: boom") == 1, second)
	test.expect("sessions", "and not of one that came while no session was on", not second.has("Engine error: between"), second)
	game.link = null
	game.free()


static func arguments(test) -> void:
	var game := _game(test)
	for wrong in [
			["key", {"key": "W", "value": {"X": 1.0}}],
			["key", {"key": "W", "rate": "yes"}],
			["key", {"key": "W", "lease": [1.0]}],
			["key", {"key": "W", "mode": "hold", "seconds": {}}],
			["pause", {"paused": "yes"}],
			["input", {"action": "ui_accept", "value": {"X": {}}}],
			["input", {"action": "ui_accept", "mode": "hold", "value": "hard"}],
			["input", {"action": "ui_accept", "mode": "hold", "value": [0.0, 1.0]}],
			["input", {"action": "ui_accept", "mode": "hold", "value": true}],
			["move", {"direction": "north"}],
			["move", {"direction": {"X": "east"}}],
			["move", {"direction": {"X": 1.0}, "seconds": [1.0]}],
			["move", {"direction": {"X": 1.0}, "scale": {}}],
			["watch", {"objects": 3.0}],
			["watch", {"objects": ["/root/Probe"], "seconds": "1"}],
			["watch", {"objects": ["/root/Probe"], "drawn": "yes"}],
			["watch", {"objects": ["/root/Probe"], "parts": {}}],
			["watch", {"objects": ["/root/Probe"], "moved": []}],
			["view", {"max_distance": "far"}],
			["view", {"max_count": {}}],
			["view", {"sonar": true, "sonar_turns": 5.0}],
			["view", {"sonar": true, "sonar_turns": [0.0, "left"]}],
			["view", {"sonar": true, "sonar_reach": {}}],
			["find", {"limit": {}}],
			["transforms", {"objects": 3.0}],
			["transforms", {"objects": "/root/Probe"}],
			["timestep", {"fixed": true, "fps": {}}],
			["detectors", {"hitch_seconds": "long"}],
			["detectors", {"enabled": "yes"}],
			["rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "add", "parameters": "1, 2"}}],
			["rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "add", "parameters": {"a": {"x": 1.0}, "b": 2.0}}}],
			["rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "add", "parameters": [[1.0], 2.0]}}],
			["rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "score", "propertyValue": {"score": {"x": 1.0}}}}],
			["rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "position", "propertyValue": {"position": "up"}}}],
			["rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "position", "propertyValue": {"position": {"x": [1.0]}}}}],
			["rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "visible", "propertyValue": {"visible": {}}}}]]:
		var errors: int = test._errors.count()
		var said := _ask(game, wrong[0], wrong[1])
		test.expect("arguments", "%s %s is answered with status 400" % [wrong[0], JSON.stringify(wrong[1])], _status(said) == 400, game.sent)
		test.expect("arguments", "%s %s logs no error" % [wrong[0], JSON.stringify(wrong[1])], test._errors.count() == errors)
	var errors: int = test._errors.count()
	var none := _ask(game, "view", {"max_count": -1.0})
	test.expect("arguments", "a view of fewer than no things is an empty one", _ok(none) and none[0].result.visible == []
		and test._errors.count() == errors, game.sent)
	test.expect("arguments", "a null argument is one not given", _ok(_ask(game, "pause", {"paused": null}))
		and _ok(_ask(game, "find", {"limit": null, "name": "Probe"})) and test._errors.count() == errors, game.sent)
	for strength in [0.5, {"X": 0.5}, null]:
		test.expect("arguments", "an action is held with the strength %s" % JSON.stringify(strength),
			_ok(_ask(game, "input", {"action": "ui_accept", "mode": "hold", "value": strength})) and Input.is_action_pressed("ui_accept"), game.sent)
		game._release_all()
	test.expect("arguments", "a right one still passes", _ok(_ask(game, "pause", {"paused": true})) and test.paused)
	test.expect("arguments", "pause off", _ok(_ask(game, "pause", {"paused": false})) and not test.paused)
	var sum := _ask(game, "rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "add", "parameters": {"a": 1.0, "b": "2"}}})
	test.expect("arguments", "rc still reads a number from its text", _ok(sum) and sum[0].result.ReturnValue == 3, game.sent)
	var placed := _ask(game, "rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "position",
		"propertyValue": {"position": [1.0, 2.0, 3.0]}}})
	test.expect("arguments", "and a vector from a list", _ok(placed) and test.root.get_node("Probe").position == Vector3(1, 2, 3), game.sent)
	game._release_all()
	game.free()


## The editor keeps the detectors' settings for the play sessions to come and hands them to each game that attaches:
## what the game would answer 400 for is not kept, and a game applies none of it however it comes.
static func detector_settings(test) -> void:
	var editor := Editor.new()
	for running in [false, true]:
		editor._game_ready = running
		var wrong := {"type": "request", "id": 1, "op": "detectors", "args": {"hitch_seconds": "long"}}
		editor._on_request(wrong, JSON.stringify(wrong))
		test.expect("detectors", "the editor answers a wrong setting with status 400 (a game running: %s)" % running,
			editor.refused == [400] and editor.answered.is_empty() and editor.forwarded.is_empty(), [editor.refused, editor.answered])
		test.expect("detectors", "and keeps none of it (a game running: %s)" % running, editor._detector_config.is_empty(),
			editor._detector_config)
		editor.refused.clear()
		editor.answered.clear()
		editor.forwarded.clear()
	editor._game_ready = false
	var right := {"type": "request", "id": 2, "op": "detectors", "args": {"hitch_seconds": 2.0, "enabled": null}}
	editor._on_request(right, JSON.stringify(right))
	test.expect("detectors", "a right setting is kept, without what was not given", editor.answered == [{}]
		and editor._detector_config == {"hitch_seconds": 2.0}, editor._detector_config)
	editor.free()
	var game := _game(test)
	var errors: int = test._errors.count()
	var before: Dictionary = game.detectors.config.duplicate()
	game.detectors.configure({"hitch_seconds": "long"})
	game.detectors.configure({"enabled": "yes", "hitch_seconds": 0.5})
	test.expect("detectors", "a game applies nothing of a wrong setting", game.detectors.enabled and game.detectors.config == before
		and test._errors.count() == errors, game.detectors.config)
	game.detectors.configure({"hitch_seconds": 0.5})
	test.expect("detectors", "and applies a right one", game.detectors.config.hitch_seconds == 0.5)
	game.free()


## A call callv can't make, or an object a path doesn't name, is answered 400 before anything is called or written:
## callv would log an engine error, a finding against the game, and answer null as if the call were made.
static func calls_that_cant_be_made(test) -> void:
	var game := _game(test)
	var probe = test.root.get_node("Probe")
	var kept: Script = load("res://tests/fixture.gd")
	probe.kept = kept
	probe.asked = 0
	for body in [
			{"objectPath": "/root/Probe", "functionName": "add", "parameters": [1.0]},
			{"objectPath": "/root/Probe", "functionName": "add", "parameters": []},
			{"objectPath": "/root/Probe", "functionName": "add", "parameters": [1.0, 2.0, 3.0]},
			{"objectPath": "res://tests/fixture.gd", "functionName": "add", "parameters": {"a": 1.0, "b": 2.0}},
			{"objectPath": "res://tests/fixture.gd", "functionName": "holds", "parameters": ["/root/Probe"]},
			{"objectPath": "/root/Probe", "functionName": "holds", "parameters": {"what": "/root/Nothing"}},
			{"objectPath": "/root/Probe", "functionName": "holds", "parameters": ["Nothing/There"]},
			{"objectPath": "/root/Probe", "functionName": "holds", "parameters": ["res://tests/nothing.tres"]},
			{"objectPath": "/root/Probe", "functionName": "holds", "parameters": [3.0]}]:
		var errors: int = test._errors.count()
		var said := _ask(game, "rc", {"verb": "call", "body": body})
		test.expect("calls", "%s is answered with status 400 and logs no error" % JSON.stringify(body),
			_status(said) == 400 and test._errors.count() == errors, game.sent)
	for value in ["/root/Nothing", "res://tests/nothing.tres", 3.0]:
		var errors: int = test._errors.count()
		var said := _ask(game, "rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": "kept",
			"propertyValue": {"kept": value}}})
		test.expect("calls", "a write of %s is answered with status 400 and logs no error" % JSON.stringify(value),
			_status(said) == 400 and test._errors.count() == errors, game.sent)
	test.expect("calls", "nothing was called or written", probe.asked == 0 and probe.kept == kept, [probe.asked, probe.kept])
	var held := _ask(game, "rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "holds", "parameters": {"what": null}}})
	test.expect("calls", "an explicit null is still an object argument", _ok(held) and held[0].result.ReturnValue == false, game.sent)
	test.expect("calls", "and an explicit null is still written", _ok(_ask(game, "rc", {"verb": "property", "body": {
		"objectPath": "/root/Probe", "propertyName": "kept", "propertyValue": {"kept": null}}})) and probe.kept == null, game.sent)
	var sum := _ask(game, "rc", {"verb": "call", "body": {"objectPath": "/root/Probe", "functionName": "add", "parameters": [1.0, 2.0]}})
	test.expect("calls", "a call with its parameters still made", _ok(sum) and sum[0].result.ReturnValue == 3, game.sent)
	var twice := _ask(game, "rc", {"verb": "call", "body": {"objectPath": "res://tests/fixture.gd", "functionName": "twice", "parameters": [2.0]}})
	test.expect("calls", "and a static one on the script", _ok(twice) and twice[0].result.ReturnValue == 4, game.sent)
	test.expect("calls", "and one that leaves its defaults", _ok(_ask(game, "rc", {"verb": "call", "body": {
		"objectPath": "/root/Probe", "functionName": "pick_safe", "parameters": []}})), game.sent)
	probe.asked = 0
	game.free()


const DRAGGED := """extends ColorRect
var begun := 0
var ended := 0
var preview: Control
func _get_drag_data(_at):
	preview = Label.new()
	set_drag_preview(preview)
	return "item"
func _notification(what):
	if what == NOTIFICATION_DRAG_BEGIN:
		begun += 1
	elif what == NOTIFICATION_DRAG_END:
		ended += 1
"""
const DROPPED := """extends ColorRect
var dropped := []
func _can_drop_data(_at, data):
	return data == "item"
func _drop_data(_at, data):
	dropped.append(data)
"""


const BESIDE := """extends ColorRect
var dropped := []
var clicked := 0
func _can_drop_data(_at, _data):
	return true
func _drop_data(_at, data):
	dropped.append(data)
func _gui_input(event):
	if event is InputEventMouseButton:
		clicked += 1
"""
const REFUSING := """extends ColorRect
var asked := 0
func _can_drop_data(_at, _data):
	asked += 1
	return false
"""
const WATCHER := """extends Node
var seen := []
func _input(event):
	if event is InputEventMouseButton:
		seen.append("press" if event.pressed else "release")
	elif event is InputEventMouseMotion:
		seen.append("motion")
"""
const ONE_PRESS := ["motion", "press", "motion", "release"]


static func _scripted(source: String) -> GDScript:
	var s := GDScript.new()
	s.source_code = source
	s.reload()
	return s


## A drag made the way the engine's documentation shows, with a preview set in _get_drag_data: the engine allows that
## only while it drags, and logs an error otherwise.
static func drag(test) -> void:
	var game := _game(test)
	var ui := Control.new()
	ui.name = "DragUI"
	ui.size = Vector2(400, 300)
	test.root.add_child(ui)
	var watcher = Node.new()
	watcher.set_script(_scripted(WATCHER))
	test.root.add_child(watcher)
	var from = ColorRect.new()
	from.name = "From"
	from.set_script(_scripted(DRAGGED))
	from.position = Vector2(20, 20)
	from.size = Vector2(20, 20)
	ui.add_child(from)
	# (where the pointer is left past the drag threshold, and where a stray drop or click would land)
	var beside = ColorRect.new()
	beside.name = "Beside"
	beside.set_script(_scripted(BESIDE))
	beside.position = Vector2(40, 10)
	beside.size = Vector2(40, 40)
	ui.add_child(beside)
	var to = ColorRect.new()
	to.name = "To"
	to.set_script(_scripted(DROPPED))
	to.position = Vector2(200, 20)
	to.size = Vector2(40, 40)
	ui.add_child(to)
	var refusing = ColorRect.new()
	refusing.name = "Refusing"
	refusing.set_script(_scripted(REFUSING))
	refusing.position = Vector2(300, 20)
	refusing.size = Vector2(40, 40)
	ui.add_child(refusing)
	var errors: int = test._errors.count()
	var dragged := _ask(game, "ui_act", {"id": "/root/DragUI/From", "action": "drag", "to": "/root/DragUI/To"})
	test.expect("drag", "a drag that sets a preview is answered", _ok(dragged), game.sent)
	test.expect("drag", "and dropped on the target", to.dropped == ["item"], to.dropped)
	test.expect("drag", "and logs no error", test._errors.count() == errors)
	test.expect("drag", "the drag begins and ends once", from.begun == 1 and from.ended == 1, [from.begun, from.ended])
	test.expect("drag", "its preview goes with it", not is_instance_valid(from.preview))
	test.expect("drag", "nothing is left dragging", not test.root.gui_is_dragging())
	test.expect("drag", "the game's _input sees one press and its release", watcher.seen == ONE_PRESS, watcher.seen)
	test.expect("drag", "the release drops nothing again and clicks nothing", beside.dropped.is_empty() and beside.clicked == 0
		and to.dropped == ["item"], [beside.dropped, beside.clicked, to.dropped])
	watcher.seen.clear()
	var refused := _ask(game, "ui_act", {"id": "/root/DragUI/From", "action": "drag", "to": "/root/DragUI/Refusing"})
	test.expect("drag", "a drop the target refuses is answered 400", _status(refused) == 400 and refusing.asked == 1, game.sent)
	test.expect("drag", "and its press is let go once", watcher.seen == ONE_PRESS, watcher.seen)
	test.expect("drag", "and nothing is dropped, clicked or left dragging", beside.dropped.is_empty() and beside.clicked == 0
		and to.dropped == ["item"] and from.ended == 2 and not test.root.gui_is_dragging(), [beside.dropped, beside.clicked, from.ended])
	watcher.seen.clear()
	var nothing := _ask(game, "ui_act", {"id": "/root/DragUI/To", "action": "drag", "to": "/root/DragUI/From"})
	test.expect("drag", "a control that gives nothing to drag is answered 400", _status(nothing) == 400
		and test._errors.count() == errors and not test.root.gui_is_dragging(), game.sent)
	test.expect("drag", "and its press is let go once", watcher.seen == ONE_PRESS, watcher.seen)
	watcher.free()
	ui.free()
	game.free()


## view and watch name the meshes they see: a mesh the game lets go of is freed all the same.
static func meshes(test) -> void:
	var sight = load("res://addons/cluewren/lib/sight.gd").new(test.root, null)
	var shown := MeshInstance3D.new()
	shown.mesh = BoxMesh.new()
	test.root.add_child(shown)
	var look: Dictionary = sight.look_of(shown)
	test.expect("meshes", "a mesh is named", look.get("parts", []) == ["BoxMesh"], look)
	var seen: WeakRef = weakref(shown.mesh)
	shown.mesh = null
	test.expect("meshes", "and freed once the game lets go of it", seen.get_ref() == null)
	for i in 600:
		shown.mesh = BoxMesh.new()
		sight.look_of(shown)
	shown.mesh = null
	test.expect("meshes", "the names of freed meshes don't pile up", sight._mesh_names.size() < 600, sight._mesh_names.size())
	shown.free()


## transforms and watch take nodes: a res:// name among their objects is no reason to load a file.
static func names_load_nothing(test) -> void:
	var game := _game(test)
	var broken := "res://tests/ops_broken-%d-%08x.tres" % [OS.get_process_id(), randi()]
	if FileAccess.file_exists(broken):
		test.expect("names", "a name of the test's own", false, broken)
		game.free()
		return
	var f := FileAccess.open(broken, FileAccess.WRITE)
	f.store_string("no resource\n")
	f.close()
	var errors: int = test._errors.count()
	var placed := _ask(game, "transforms", {"objects": [broken, "/root/Probe"]})
	test.expect("names", "transforms answers for a node and has nothing for a file", _ok(placed)
		and placed[0].result.objects.get(broken, 0) == null and placed[0].result.objects.get("/root/Probe") is Dictionary, game.sent)
	_ask(game, "watch", {"objects": [broken], "seconds": 0.0})
	test.expect("names", "neither transforms nor watch loads the file", test._errors.count() == errors)
	DirAccess.remove_absolute(broken)
	game.free()
