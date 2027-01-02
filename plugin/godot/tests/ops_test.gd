## The game's ops as the brain's requests reach them (game.gd): a number that is none, a stop, the wheel, a new session
## and an argument of the wrong kind. Run by rc_test.gd, whose logger counts the errors a check may not log.
extends RefCounted

const Keys = preload("res://addons/cluewren/lib/keys.gd")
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
	falls(test, body)
	unknown_velocity(test, scene)
	found(test, scene)
	pauses(test)
	editor_sleep(test)
	big_answer(test)
	stop(test)
	wheel(test)
	key_names(test)
	sessions(test)
	arguments(test)
	detector_settings(test)
	names_load_nothing(test)
	calls_that_cant_be_made(test)
	values_as_text(test)
	enums_by_name(test)
	typed_arrays(test)
	argument_names(test)
	modifiers_and_buttons(test)
	stretched_window(test)
	movement_keys(test)
	drag(test)
	set_values(test)
	covered_clicks(test)
	stale_elements(test)
	hidden_hosts(test)
	visibility_chain(test)
	dialogs(test)
	meshes(test)
	test.current_scene = null
	scene.free()
	view_without_a_scene(test)
	panels_in_view(test)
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


static func _error(answers: Array) -> String:
	return str(answers[0].get("error", "")) if _status(answers) != 0 else ""


static func _call(game: Game, function: String, parameters, path := "/root/Probe") -> Array:
	return _ask(game, "rc", {"verb": "call", "body": {"objectPath": path, "functionName": function, "parameters": parameters}})


static func _write(game: Game, property: String, value) -> Array:
	return _ask(game, "rc", {"verb": "property", "body": {"objectPath": "/root/Probe", "propertyName": property,
		"propertyValue": {property: value}}})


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


static func _fell(game: Game, body: Node, speeds: Array) -> bool:
	var fell := [false]
	var emit := func(e: Dictionary) -> void:
		if e.kind == "finding" and e.finding.detector == "long_fall":
			fell[0] = true
	game.detectors.begin_session(false)
	for speed in speeds:
		if body is CharacterBody3D:
			body.velocity = Vector3(0, -speed, 0)
		else:
			body.velocity = Vector2(0, speed)
		game.detectors.tick(emit, 0.0, 3.0, false)
	return fell[0]


static func falls(test, body: CharacterBody3D) -> void:
	var game := _game(test)
	_fell(game, body, [0.0])
	test.expect("falls", "a fall at its terminal speed is a finding", _fell(game, body, [0.2, 50.0, 50.0, 50.0]))
	test.expect("falls", "so is one first seen at that speed", _fell(game, body, [50.0, 50.0, 50.0, 50.0]))
	var grounded = _ask(game, "pose")[0].result.get("on_ground", "missing")
	test.expect("falls", "a body in the air is not on the ground", typeof(grounded) == TYPE_BOOL and not grounded, grounded)
	body.motion_mode = CharacterBody3D.MOTION_MODE_FLOATING
	test.expect("falls", "a body without gravity never falls", not _fell(game, body, [0.2, 50.0, 50.0, 50.0]))
	test.expect("falls", "a pose doesn't know whether it is on the ground", _ask(game, "pose")[0].result.get("on_ground", "missing") == null,
		game.sent)
	var felt: Dictionary = _ask(game, "view")[0].result.body
	test.expect("falls", "nor does a view", felt.get("on_ground", "missing") == null and felt.get("falling", "missing") == null, felt)
	body.motion_mode = CharacterBody3D.MOTION_MODE_GROUNDED
	body.velocity = Vector3.ZERO
	game.free()


static func unknown_velocity(test, scene: Node) -> void:
	var game := _game(test)
	var bullet := Area3D.new()
	bullet.name = "Bullet"
	scene.add_child(bullet)
	var paths := [str(bullet.get_path()), str(scene.get_node("Player").get_path())]
	var told: Dictionary = _ask(game, "transforms", {"objects": paths})[0].result.objects
	test.expect("velocity", "one the engine doesn't know is null, not zero", told[paths[0]].get("velocity", "missing") == null, told)
	test.expect("velocity", "a body's is told", typeof(told[paths[1]].velocity) == TYPE_DICTIONARY, told)
	bullet.free()
	game.free()


static func found(test, scene: Node) -> void:
	var game := _game(test)
	for i in 2:
		var coin := Node3D.new()
		coin.name = "Coin%d" % i
		scene.add_child(coin)
	var one: Dictionary = _ask(game, "find", {"name": "coin", "limit": 1})[0].result
	test.expect("find", "an answer cut at the limit says so", one.objects.size() == 1 and one.get("truncated") == true, one)
	var all: Dictionary = _ask(game, "find", {"name": "coin", "limit": 2})[0].result
	test.expect("find", "a whole one does not", all.objects.size() == 2 and not all.has("truncated"), all)
	for path in all.objects:
		test.root.get_node(NodePath(path)).free()
	game.free()


static func pauses(test) -> void:
	var game := _game(test)
	_ask(game, "pause", {"paused": true})
	game._on_editor_message("detach", [])
	test.expect("pause", "a game the brain paused goes on when the brain is gone", not test.paused)
	game.link = Link.new()
	_ask(game, "pause", {"paused": true})
	game._on_closed(true)
	test.expect("pause", "a built game too", not test.paused)
	game.link = null
	test.paused = true
	_ask(game, "pause", {"paused": true})
	game._on_editor_message("detach", [])
	test.expect("pause", "a pause the game made itself stays", test.paused)
	test.paused = false
	game.free()


static func editor_sleep(test) -> void:
	var before := OS.low_processor_usage_mode_sleep_usec
	var editor := Editor.new()
	OS.low_processor_usage_mode_sleep_usec = 100000
	editor._set_busy(true)
	OS.low_processor_usage_mode_sleep_usec = 6900
	editor._process(0.0)
	test.expect("sleep", "the editor stays awake during a run", OS.low_processor_usage_mode_sleep_usec == editor.BUSY_SLEEP_USEC)
	editor._set_busy(false)
	test.expect("sleep", "and gets back what it set last, not what it had at the start", OS.low_processor_usage_mode_sleep_usec == 6900,
		OS.low_processor_usage_mode_sleep_usec)
	OS.low_processor_usage_mode_sleep_usec = before
	editor.free()


static func big_answer(test) -> void:
	var game := _game(test)
	var big := "x".repeat(8 << 20)
	game.sent.clear()
	game.relay = true
	game.respond(1, big)
	var said := _answers(game)
	test.expect("big", "an answer too large for the editor's connection is a 413 that says what to do", _status(said) == 413
		and "8.1 MiB" in _error(said) and "read a part of it" in _error(said), _error(said))
	game.sent.clear()
	game.relay = false
	game.respond(2, big)
	test.expect("big", "a built game sends it", game.sent.size() == 1 and game.sent[0].length() > big.length())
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


static func key_names(test) -> void:
	for pair in [["LMB", "LeftMouseButton"], ["Esc", "Escape"], ["spacebar", "SpaceBar"], [" W ", "W"]]:
		var known := Keys.spec(pair[1])
		test.expect("keys", "'%s' is %s" % pair, not known.is_empty() and Keys.spec(pair[0]) == known, Keys.spec(pair[0]))
	InputMap.add_action("Esc")
	test.expect("keys", "an action of the game keeps its name", Keys.spec("Esc") == {"kind": "action", "action": "Esc"})
	InputMap.erase_action("Esc")
	test.expect("keys", "an unknown name stays unknown", Keys.spec("Jmp").is_empty())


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


static func values_as_text(test) -> void:
	var game := _game(test)
	var probe = test.root.get_node("Probe")
	var errors: int = test._errors.count()
	for row in [["score", "fast", "int"], ["speed", "1.5 m", "float"], ["armed", "maybe", "bool"], ["tint", "reddish", "Color"],
			["state", "PATROL", "Idle, Chase, Attack Now"], ["shown", "PATROL", "Idle, Chase, Attack Now"],
			["process_mode", "SOMETIMES", "Disabled"]]:
		var before = probe.get(row[0])
		var said := _write(game, row[0], row[1])
		test.expect("text", "%s refuses \"%s\", naming it and what it takes" % [row[0], row[1]], _status(said) == 400
			and _error(said).contains(row[1]) and _error(said).contains(row[2]), game.sent)
		test.expect("text", "and %s keeps its value" % row[0], probe.get(row[0]) == before, probe.get(row[0]))
	for row in [["score", " 7 ", 7], ["speed", " 2.5 ", 2.5], ["armed", "Yes", true], ["armed", "off", false],
			["tint", " #00ff00 ", Color(0, 1, 0)], ["tint", "blue", Color.BLUE], ["state", "CHASE", 1], ["state", "attack now", 2],
			["state", " 1 ", 1], ["shown", "ATTACK_NOW", 2]]:
		var said := _write(game, row[0], row[1])
		test.expect("text", "%s takes \"%s\"" % [row[0], row[1]], _ok(said) and probe.get(row[0]) == row[2],
			[game.sent, probe.get(row[0])])
	test.expect("text", "with no error logged", test._errors.count() == errors)
	probe.score = 3
	game.free()


static func enums_by_name(test) -> void:
	var game := _game(test)
	var probe = test.root.get_node("Probe")
	var errors: int = test._errors.count()
	probe.state = 0
	var said := _call(game, "set_state", {"to": "PATROL"})
	test.expect("enums", "a parameter refuses a name its enum hasn't and tells those it has", _status(said) == 400
		and _error(said).contains("PATROL") and _error(said).contains("IDLE, CHASE, ATTACK_NOW") and probe.state == 0, game.sent)
	said = _call(game, "set_state", {"to": "ATTACK_NOW"})
	test.expect("enums", "and takes one it has", _ok(said) and probe.state == 2, game.sent)
	said = _call(game, "set_process_mode", ["PROCESS_MODE_ALWAYS"])
	test.expect("enums", "so does a parameter of the engine's", _ok(said) and probe.process_mode == Node.PROCESS_MODE_ALWAYS, game.sent)
	probe.process_mode = Node.PROCESS_MODE_INHERIT
	game.rc._classes = {"EnumFixture": "res://tests/fixture.gd", "EnumData": "res://.cluewren/runs/x/work/evil.gd"}
	test.expect("enums", "one of a class_name is known", game.rc._enum("EnumFixture.State").get("hint_string") == "IDLE:0,CHASE:1,ATTACK_NOW:2",
		game.rc._enum("EnumFixture.State"))
	for label in ["EnumData.State", "res://.cluewren/runs/x/work/evil.gd.State", "res://tests/../.cluewren/evil.gd.State",
			"res://addons/cluewren/lib/rc.gd.REFUSED_MEMBERS"]:
		test.expect("enums", "%s is not looked up" % label, game.rc._enum(label).is_empty(), game.rc._enum(label))
	test.expect("enums", "with no error logged", test._errors.count() == errors)
	game.free()


static func typed_arrays(test) -> void:
	var game := _game(test)
	var plain := Node.new()
	plain.name = "TypedPlain"
	test.root.add_child(plain)
	var errors: int = test._errors.count()
	for row in [["sum_of", [[1.0, "2", 3.0]], 6.0], ["sum_of", {"numbers": []}, 0.0], ["states_of", [["CHASE", 2.0]], [1.0, 2.0]],
			["nodes_of", [["/root/Probe"]], 1.0], ["nodes_of", {"all": []}, 0.0]]:
		var said := _call(game, row[0], row[1])
		test.expect("typed", "%s runs with %s" % [row[0], JSON.stringify(row[1])], _ok(said)
			and said[0].result.ReturnValue == row[2], game.sent)
	for row in [["sum_of", [["many"]], "Array[int]"], ["states_of", [["PATROL"]], "IDLE, CHASE, ATTACK_NOW"],
			["nodes_of", [["/root/TypedPlain"]], "Array[Node3D]"], ["nodes_of", [[3.0]], "Array[Node3D]"],
			["mapped", [{"a": 1.0}], "typed dictionary"]]:
		var said := _call(game, row[0], row[1])
		test.expect("typed", "%s is refused with %s" % [row[0], JSON.stringify(row[1])], _status(said) == 400
			and _error(said).contains(row[2]), game.sent)
	var said := _call(game, "tuned", {})
	test.expect("typed", "a typed default runs, or is refused and not answered as done", _status(said) == 400
		or _ok(said) and said[0].result.ReturnValue == 2, game.sent)
	said = _write(game, "items", ["/root/TypedPlain"])
	test.expect("typed", "a list of resources takes no node", _status(said) == 400
		and test.root.get_node("Probe").items.is_empty(), game.sent)
	test.expect("typed", "with no error logged", test._errors.count() == errors)
	plain.free()
	game.free()


const DERIVED := """extends "res://tests/fixture.gd"
func add(a: int, b: int, c := 0) -> int:
	return a + b + c
"""


static func argument_names(test) -> void:
	var game := _game(test)
	var derived := Node3D.new()
	derived.name = "Derived"
	derived.set_script(_scripted(DERIVED))
	test.root.add_child(derived)
	for parameters in [{"a": 1.0, "b": 2.0, "c": 4.0}, [1.0, 2.0, 4.0]]:
		var said := _call(game, "add", parameters, "/root/Derived")
		test.expect("names", "a function takes the parameters its own script gives it: %s" % JSON.stringify(parameters),
			_ok(said) and said[0].result.ReturnValue == 7, game.sent)
	derived.free()
	for parameters in [{"a": 1.0, "b": 2.0, "bb": 4.0}, {"a": 1.0, "b": 2.0, "A": 4.0}]:
		var said := _call(game, "add", parameters)
		test.expect("names", "%s is refused with the name it has too many and those it takes" % JSON.stringify(parameters),
			_status(said) == 400 and _error(said).contains("unknown argument(s) %s; it takes a, b" % parameters.keys()[2]), game.sent)
	var said := _call(game, "get_name", {"of": "x"})
	test.expect("names", "a function without parameters says so", _status(said) == 400
		and _error(said).contains("unknown argument(s) of; it takes none"), game.sent)
	said = _call(game, "add", {"A": 1.0, "b": 2.0})
	test.expect("names", "a name in another case is read", _ok(said) and said[0].result.ReturnValue == 3, game.sent)
	said = _call(game, "add", {"a": 1.0, "b": 2.0, "file": "res://.godot/x.tres"})
	test.expect("names", "a path rc refuses is refused as that, whatever its name", _status(said) == 403, game.sent)
	game.free()


class Heard extends Node:
	var seen := []

	func _input(event: InputEvent) -> void:
		seen.append(event)

	func last() -> Dictionary:
		var event = seen.back()
		if not event is InputEventWithModifiers:
			return {}
		return {"shift": event.shift_pressed, "ctrl": event.ctrl_pressed,
			"unicode": event.unicode if event is InputEventKey else 0,
			"buttons": int(event.button_mask) if event is InputEventMouse else 0}


static func modifiers_and_buttons(test) -> void:
	var game := _game(test)
	var heard := Heard.new()
	test.root.add_child(heard)
	var left := MOUSE_BUTTON_MASK_LEFT
	var right := MOUSE_BUTTON_MASK_RIGHT
	for row in [["LeftShift", "hold", {"shift": false, "ctrl": false, "unicode": 0, "buttons": 0}],
			["W", "hold", {"shift": true, "ctrl": false, "unicode": "W".unicode_at(0), "buttons": 0}],
			["LeftMouseButton", "hold", {"shift": true, "ctrl": false, "unicode": 0, "buttons": left}],
			["MouseX", "press", {"shift": true, "ctrl": false, "unicode": 0, "buttons": left}],
			["RightMouseButton", "hold", {"shift": true, "ctrl": false, "unicode": 0, "buttons": left | right}],
			["RightMouseButton", "release", {"shift": true, "ctrl": false, "unicode": 0, "buttons": left}],
			["LeftShift", "release", {"shift": false, "ctrl": false, "unicode": 0, "buttons": 0}],
			["MouseX", "press", {"shift": false, "ctrl": false, "unicode": 0, "buttons": left}]]:
		_ask(game, "key", {"key": row[0], "mode": row[1]})
		test.expect("held", "%s %s tells what is held with it" % [row[0], row[1]], heard.last() == row[2], heard.last())
	game._release_all()
	heard.free()
	game.free()


static func stretched_window(test) -> void:
	var game := _game(test)
	var window: Window = test.root
	var before := [window.size, window.content_scale_size, window.content_scale_mode]
	window.size = Vector2i(800, 600)
	window.content_scale_size = Vector2i(400, 300)
	window.content_scale_mode = Window.CONTENT_SCALE_MODE_CANVAS_ITEMS
	var heard := Heard.new()
	window.add_child(heard)
	_ask(game, "key", {"key": "LeftMouseButton", "mode": "hold"})
	var at: Vector2 = heard.seen.back().position if not heard.seen.is_empty() else Vector2.INF
	test.expect("stretched", "a mouse button goes down in the middle of a stretched view", at.is_equal_approx(Vector2(200, 150)),
		[at, window.get_visible_rect()])
	game._release_all()
	heard.free()
	window.content_scale_mode = before[2]
	window.content_scale_size = before[1]
	window.size = before[0]
	game.free()


static func movement_keys(test) -> void:
	var game := _game(test)
	var bound := [["test_quick_save", KEY_S, true], ["test_back", KEY_S, false], ["test_climb", KEY_W, false],
		["test_forward", KEY_W, false]]
	for row in bound:
		var event := InputEventKey.new()
		event.keycode = row[1]
		event.ctrl_pressed = row[2]
		InputMap.add_action(row[0])
		InputMap.action_add_event(row[0], event)
	var actions := game._move_actions()
	test.expect("move", "an action that needs Ctrl is none of the key's", actions[1] == "test_back", actions)
	_ask(game, "move", {"direction": {"X": 1.0, "Y": 0.0, "Z": 0.0}, "seconds": 8.0})
	game._process(0.016)
	test.expect("move", "a key with two actions is pressed itself, for both", Input.is_key_pressed(KEY_W)
		and Input.is_action_pressed("test_climb") and Input.is_action_pressed("test_forward"), actions)
	game._release_all()
	game._process(0.016)
	test.expect("move", "and let go", not Input.is_key_pressed(KEY_W) and not Input.is_action_pressed("test_forward"))
	for row in bound:
		InputMap.erase_action(row[0])
	game.free()


static func view_without_a_scene(test) -> void:
	var player := CharacterBody2D.new()
	player.name = "Player2D"
	player.add_child(Camera2D.new())
	test.root.add_child(player)
	var game := _game(test)
	var errors: int = test._errors.count()
	var said := _ask(game, "view")
	test.expect("view", "a 2D game without a current scene is answered", _status(said) == 400
		and _error(said).contains("No scene") and test._errors.count() == errors, game.sent)
	game.free()
	player.free()


static func panels_in_view(test) -> void:
	var scene := Node2D.new()
	scene.name = "PanelScene"
	scene.add_child(Camera2D.new())
	for name in ["Player", "Enemy"]:
		var body := CharacterBody2D.new()
		body.name = name
		for i in 2:
			body.add_child(_panel())
		scene.add_child(body)
	scene.add_child(_panel())
	test.root.add_child(scene)
	test.current_scene = scene
	var game := _game(test)
	var seen: Dictionary = _ask(game, "view")[0].result
	test.expect("view", "a body drawn by panels is listed once, and a panel without a body isn't",
		seen.visible.map(func(thing): return thing.name) == ["Enemy"], seen.visible)
	var player: Node = scene.get_node("Player")
	_fell(game, player, [0.0])
	test.expect("falls", "a steady walk down the screen of a 2D game is none", not _fell(game, player, [5.0, 5.0, 5.0, 5.0]))
	test.expect("falls", "a fall in a 2D game is one", _fell(game, player, [0.2, 50.0, 50.0, 50.0]))
	test.expect("view", "what a 2D view doesn't list is named", "tiles" in seen.omitted and "custom_drawing" in seen.omitted, seen.omitted)
	game.free()
	test.current_scene = null
	scene.free()


static func _panel() -> ColorRect:
	var panel := ColorRect.new()
	panel.size = Vector2(20, 20)
	return panel


# A slot as inventories make one: it gives up its item when a drag takes it, and gets it back when the drag fails.
const SLOT := """extends ColorRect
var item = "potion"
var lent = null
var begun := 0
var ends := []
var preview: Control
func _get_drag_data(_at):
	if item == null:
		return null
	preview = Label.new()
	set_drag_preview(preview)
	lent = item
	item = null
	return lent
func _notification(what):
	if what == NOTIFICATION_DRAG_BEGIN:
		begun += 1
	elif what == NOTIFICATION_DRAG_END and lent != null:
		ends.append(is_drag_successful())
		if not is_drag_successful():
			item = lent
		lent = null
"""
const TARGET := """extends ColorRect
var accept := true
var dropped := []
func _can_drop_data(_at, data):
	return accept and data == "potion"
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
const BUTTON := """extends Button
var presses := 0
func _pressed():
	presses += 1
"""
const EMPTY_BUTTON := """extends Button
var presses := 0
func _pressed():
	presses += 1
func _get_drag_data(_at):
	return null
"""
const TEXT_TARGET := """extends ColorRect
var dropped := []
func _can_drop_data(_at, data):
	return data is String
func _drop_data(_at, data):
	dropped.append(data)
"""
const WATCHER := """extends Node
var seen := []
func _input(event):
	if event is InputEventMouseButton:
		seen.append("press" if event.pressed else "release")
	elif event is InputEventMouseMotion:
		seen.append("motion")
"""
const DROPPED_THERE := ["motion", "press", "motion", "motion", "release"]
# (Godot 4.3 has no gui_cancel_drag: a drag the plugin ends is let go off the window, one move later)
const CANCELED_THERE_4_3 := ["motion", "press", "motion", "motion", "motion", "release"]


## The version cut the plugin makes (ui.gd): from Godot 4.4 the engine drops in a SubViewport where the pointer it is given
## is, and can cancel a drag.
static func _since_4_4() -> bool:
	return load("res://addons/cluewren/lib/ui.gd")._since_4_4()


static func _scripted(source: String) -> GDScript:
	var s := GDScript.new()
	s.source_code = source
	s.reload()
	return s


static func _control(parent: Node, kind: Control, name: String, source: String, at: Vector2, size: Vector2):
	kind.name = name
	kind.set_script(_scripted(source))
	kind.position = at
	kind.size = size
	parent.add_child(kind)
	return kind


## A drag as the mouse makes one: the engine drops on the target and tells the source whether the drop was taken, and
## a control that can't start a drag is not pressed for one.
static func drag(test) -> void:
	var game := _game(test)
	# (a window's size: the headless one is 64 px square, and the engine finds no control under a pointer outside it)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var ui := Control.new()
	ui.name = "DragUI"
	ui.size = Vector2(800, 600)
	test.root.add_child(ui)
	var watcher = Node.new()
	watcher.set_script(_scripted(WATCHER))
	test.root.add_child(watcher)
	var slot = _control(ui, ColorRect.new(), "Slot", SLOT, Vector2(20, 20), Vector2(20, 20))
	var beside = _control(ui, ColorRect.new(), "Beside", BESIDE, Vector2(40, 10), Vector2(40, 40))
	var to = _control(ui, ColorRect.new(), "To", TARGET, Vector2(200, 20), Vector2(40, 40))
	var covered = _control(ui, ColorRect.new(), "Covered", TARGET, Vector2(300, 20), Vector2(40, 40))
	var cover = _control(ui, ColorRect.new(), "Cover", BESIDE, Vector2(290, 10), Vector2(60, 60))
	var button = _control(ui, Button.new(), "Buy", BUTTON, Vector2(20, 200), Vector2(80, 30))
	var empty = _control(ui, Button.new(), "Empty", EMPTY_BUTTON, Vector2(20, 300), Vector2(80, 30))
	var errors: int = test._errors.count()
	var dragged := _ask(game, "ui_act", {"id": "/root/DragUI/Slot", "action": "drag", "to": "/root/DragUI/To"})
	test.expect("drag", "a drag that sets a preview is answered", _ok(dragged), game.sent)
	test.expect("drag", "the engine drops on the target once", to.dropped == ["potion"], to.dropped)
	test.expect("drag", "and tells the source the drop was taken", slot.ends == [true], slot.ends)
	test.expect("drag", "so the item moved and was not copied", slot.item == null, slot.item)
	test.expect("drag", "the drag begins once and its preview goes", slot.begun == 1 and not is_instance_valid(slot.preview))
	test.expect("drag", "the game's _input sees the press, the moves and the release", watcher.seen == DROPPED_THERE, watcher.seen)
	test.expect("drag", "nothing else is dropped on or clicked", beside.dropped.is_empty() and beside.clicked == 0, beside.dropped)
	test.expect("drag", "nothing is left dragging", not test.root.gui_is_dragging())
	slot.item = "potion"
	to.accept = false
	watcher.seen.clear()
	var refused := _ask(game, "ui_act", {"id": "/root/DragUI/Slot", "action": "drag", "to": "/root/DragUI/To"})
	test.expect("drag", "a drop the target refuses is answered 400", _status(refused) == 400, game.sent)
	test.expect("drag", "and the source is told so, and keeps its item", slot.ends == [true, false] and slot.item == "potion"
		and to.dropped == ["potion"], [slot.ends, slot.item, to.dropped])
	test.expect("drag", "with the press let go once", watcher.seen == DROPPED_THERE and not test.root.gui_is_dragging(), watcher.seen)
	watcher.seen.clear()
	var hidden := _ask(game, "ui_act", {"id": "/root/DragUI/Slot", "action": "drag", "to": "/root/DragUI/Covered"})
	test.expect("drag", "a target under another control is answered 400 with what covers it", _status(hidden) == 400
		and str(hidden[0].get("error", "")).contains("/root/DragUI/Cover"), game.sent)
	test.expect("drag", "and nothing is dropped, the item stays and the press is let go", covered.dropped.is_empty()
		and cover.dropped.is_empty() and slot.ends == [true, false, false] and slot.item == "potion"
		and watcher.seen == (DROPPED_THERE if _since_4_4() else CANCELED_THERE_4_3) and not test.root.gui_is_dragging(),
		[slot.ends, watcher.seen])
	watcher.seen.clear()
	var plain := _ask(game, "ui_act", {"id": "/root/DragUI/Buy", "action": "drag", "to": "/root/DragUI/To"})
	test.expect("drag", "a button with nothing to drag is answered 400 before any press", _status(plain) == 400
		and watcher.seen == ["motion"] and button.presses == 0, [watcher.seen, button.presses])
	watcher.seen.clear()
	var none := _ask(game, "ui_act", {"id": "/root/DragUI/Empty", "action": "drag", "to": "/root/DragUI/To"})
	test.expect("drag", "a button whose _get_drag_data gives nothing is answered 400", _status(none) == 400, game.sent)
	test.expect("drag", "and isn't pressed by the attempt, which is let go once", empty.presses == 0
		and watcher.seen == ["motion", "press", "motion", "release"] and not test.root.gui_is_dragging(), [empty.presses, watcher.seen])
	native_drags(test, game, ui, watcher)
	viewport_drags(test, game, ui, watcher)
	watcher.seen.clear()
	to.accept = true
	slot.item = "potion"
	test.root.gui_embed_subwindows = false
	var unembedded := _ask(game, "ui_act", {"id": "/root/DragUI/Slot", "action": "drag", "to": "/root/DragUI/To"})
	test.root.gui_embed_subwindows = true
	test.expect("drag", "a window that doesn't embed its subwindows is answered 400 saying so", _status(unembedded) == 400
		and str(unembedded[0].get("error", "")).contains("embed"), game.sent)
	test.expect("drag", "and gets no input, drops nothing and leaves no drag", watcher.seen.is_empty()
		and to.dropped == ["potion"] and beside.dropped.is_empty() and slot.ends == [true, false, false]
		and slot.item == "potion" and not test.root.gui_is_dragging(), [watcher.seen, to.dropped, slot.ends])
	test.expect("drag", "the drags log no error", test._errors.count() == errors)
	watcher.free()
	ui.free()
	test.root.size = window_size
	game.free()


## The engine's own drag sources: a LineEdit drags its selected text, and one with nothing selected is not pressed.
static func native_drags(test, game: Game, ui: Control, watcher) -> void:
	var edit := LineEdit.new()
	edit.name = "Edit"
	edit.position = Vector2(20, 400)
	edit.size = Vector2(160, 30)
	edit.text = "a potion for the road"
	ui.add_child(edit)
	var plain := LineEdit.new()
	plain.name = "Plain"
	plain.position = Vector2(220, 400)
	plain.size = Vector2(160, 30)
	plain.text = "nothing selected here"
	ui.add_child(plain)
	var text_target = _control(ui, ColorRect.new(), "TextTarget", TEXT_TARGET, Vector2(420, 400), Vector2(60, 30))
	var part := LineEdit.new()
	part.name = "Part"
	part.position = Vector2(220, 440)
	part.size = Vector2(160, 30)
	part.text = "a potion for the road"
	ui.add_child(part)
	part.select(0, 3)
	watcher.seen.clear()
	var partly := _ask(game, "ui_act", {"id": "/root/DragUI/Part", "action": "drag", "to": "/root/DragUI/TextTarget"})
	test.expect("drag", "a LineEdit whose selection may not be under its middle is answered 400 before any press",
		_status(partly) == 400 and watcher.seen == ["motion"] and not part.has_focus() and part.get_selected_text() == "a p"
		and text_target.dropped.is_empty(), [game.sent, watcher.seen, part.get_selected_text()])
	edit.select_all()
	watcher.seen.clear()
	var dragged := _ask(game, "ui_act", {"id": "/root/DragUI/Edit", "action": "drag", "to": "/root/DragUI/TextTarget"})
	test.expect("drag", "a LineEdit's selected text is dragged", _ok(dragged) and text_target.dropped == ["a potion for the road"],
		[game.sent, text_target.dropped])
	test.expect("drag", "with one press let go", watcher.seen == DROPPED_THERE and not test.root.gui_is_dragging(), watcher.seen)
	watcher.seen.clear()
	plain.caret_column = 3
	var nothing := _ask(game, "ui_act", {"id": "/root/DragUI/Plain", "action": "drag", "to": "/root/DragUI/TextTarget"})
	test.expect("drag", "a LineEdit with nothing selected is answered 400", _status(nothing) == 400, game.sent)
	test.expect("drag", "and isn't pressed: no press, no focus taken, its caret where it was", watcher.seen == ["motion"]
		and not plain.has_focus() and plain.caret_column == 3 and text_target.dropped.size() == 1,
		[watcher.seen, plain.has_focus(), plain.caret_column])


## A drag reaches what the game's window passes the mouse on to: a SubViewport shown by a SubViewportContainer and an
## embedded Window, the source and the target in different ones too. What it can't reach, and a source another control
## covers, is answered before any press.
static func viewport_drags(test, game: Game, ui: Control, watcher) -> void:
	var box := SubViewportContainer.new()
	box.name = "Box"
	box.stretch = true
	box.position = Vector2(500, 20)
	box.size = Vector2(280, 120)
	ui.add_child(box)
	var sub := SubViewport.new()
	sub.name = "Sub"
	box.add_child(sub)
	var inner_slot = _control(sub, ColorRect.new(), "Slot", SLOT, Vector2(10, 10), Vector2(40, 40))
	var inner_to = _control(sub, ColorRect.new(), "To", TARGET, Vector2(180, 10), Vector2(40, 40))
	var win := Window.new()
	win.name = "Bag"
	win.position = Vector2i(500, 200)
	win.size = Vector2i(200, 100)
	test.root.add_child(win)
	var bag_slot = _control(win, ColorRect.new(), "Slot", SLOT, Vector2(10, 10), Vector2(40, 40))
	var hud_to = _control(ui, ColorRect.new(), "HudTo", TARGET, Vector2(500, 450), Vector2(40, 40))
	var icon_slot = _control(ui, ColorRect.new(), "IconSlot", BESIDE, Vector2(20, 500), Vector2(40, 40))
	var icon = _control(icon_slot, ColorRect.new(), "Icon", SLOT, Vector2.ZERO, Vector2(40, 40))
	var covered_slot = _control(ui, ColorRect.new(), "UnderPopup", SLOT, Vector2(120, 500), Vector2(40, 40))
	var popup = _control(ui, Button.new(), "Popup", BUTTON, Vector2(100, 480), Vector2(100, 80))
	var texture := SubViewport.new()
	texture.name = "Texture"
	ui.add_child(texture)
	var drawn_slot = _control(texture, ColorRect.new(), "Slot", SLOT, Vector2(10, 10), Vector2(40, 40))
	var errors: int = test._errors.count()
	for drag in [["/root/DragUI/Box/Sub/Slot", "/root/DragUI/Box/Sub/To", inner_slot, inner_to, "in a SubViewportContainer"],
			["/root/Bag/Slot", "/root/DragUI/HudTo", bag_slot, hud_to, "from an embedded Window to the main window"],
			["/root/DragUI/IconSlot", "/root/DragUI/HudTo", icon, hud_to, "from a control whose child gives the data"]]:
		watcher.seen.clear()
		var said := _ask(game, "ui_act", {"id": drag[0], "action": "drag", "to": drag[1]})
		if drag[2] == inner_slot and not _since_4_4():
			test.expect("drag", "on Godot 4.3 a drag in a SubViewport is answered 400 saying so, with no input", _status(said) == 400
				and str(said[0].get("error", "")).contains("SubViewport") and watcher.seen.is_empty() and inner_slot.ends.is_empty(),
				[game.sent, watcher.seen])
			continue
		test.expect("drag", "a drag %s is dropped on its target" % drag[4], _ok(said) and drag[3].dropped.size() > 0
			and drag[3].dropped.back() == "potion" and drag[2].ends == [true] and drag[2].item == null
			and not test.root.gui_is_dragging(), [game.sent, drag[3].dropped, drag[2].ends])
		drag[3].dropped.clear()
	watcher.seen.clear()
	var hidden := _ask(game, "ui_act", {"id": "/root/DragUI/UnderPopup", "action": "drag", "to": "/root/DragUI/HudTo"})
	test.expect("drag", "a source under another control is answered 400 naming it, before any press", _status(hidden) == 400
		and str(hidden[0].get("error", "")).contains("/root/DragUI/Popup") and watcher.seen == ["motion"]
		and popup.presses == 0 and covered_slot.ends.is_empty(), [game.sent, watcher.seen, popup.presses])
	watcher.seen.clear()
	var drawn := _ask(game, "ui_act", {"id": "/root/DragUI/Texture/Slot", "action": "drag", "to": "/root/DragUI/HudTo"})
	test.expect("drag", "a source in a SubViewport no container shows is not on screen: 400, with no input", _status(drawn) == 400
		and str(drawn[0].get("error", "")).contains("no element") and watcher.seen.is_empty() and drawn_slot.ends.is_empty(),
		[game.sent, watcher.seen])
	test.expect("drag", "and these log no error", test._errors.count() == errors)
	edge_drags(test, game, ui, watcher, hud_to)
	win.free()


const REMOVER := """extends ColorRect
var victim: Node
var replacement: Node
var ends := []
func _get_drag_data(_at):
	if victim != null and victim.is_inside_tree():
		var parent := victim.get_parent()
		parent.remove_child(victim)
		if replacement != null:
			parent.add_child(replacement)
	set_drag_preview(Label.new())
	return "potion"
func _notification(what):
	if what == NOTIFICATION_DRAG_END:
		ends.append(is_drag_successful())
"""


## Edges of what a drag reaches: slots flush with an embedded Window's right edge and corner (beyond them is the window's
## resize band, which keeps the pointer), a Window whose node parent is a SubViewport drawn as a texture (the game's
## window embeds it), a target the game takes out of the tree while the drag starts, and a secret LineEdit.
static func edge_drags(test, game: Game, ui: Control, watcher, hud_to) -> void:
	var bag := Window.new()
	bag.name = "Edge"
	bag.position = Vector2i(250, 120)
	bag.size = Vector2i(200, 100)
	test.root.add_child(bag)
	var right = _control(bag, ColorRect.new(), "Right", SLOT, Vector2(160, 10), Vector2(40, 40))
	var corner = _control(bag, ColorRect.new(), "Corner", SLOT, Vector2(160, 60), Vector2(40, 40))
	var texture := ui.get_node("Texture")
	var held := Window.new()
	held.name = "Held"
	held.position = Vector2i(560, 300)
	held.size = Vector2i(150, 60)
	texture.add_child(held)
	var held_slot = _control(held, ColorRect.new(), "Slot", SLOT, Vector2(10, 10), Vector2(40, 40))
	var pocket := Window.new()
	pocket.name = "Pocket"
	pocket.position = Vector2i(250, 260)
	pocket.size = Vector2i(150, 60)
	ui.get_node("Box/Sub").add_child(pocket)
	var pocket_slot = _control(pocket, ColorRect.new(), "Slot", SLOT, Vector2(10, 10), Vector2(40, 40))
	var errors: int = test._errors.count()
	for drag in [["/root/Edge/Right", right, "a slot flush with an embedded Window's right edge"],
			["/root/Edge/Corner", corner, "a slot in an embedded Window's bottom-right corner"],
			["/root/DragUI/Box/Sub/Pocket/Slot", pocket_slot, "a slot in a Window whose node parent is a SubViewport (embedded in the game's window)"]]:
		var said := _ask(game, "ui_act", {"id": drag[0], "action": "drag", "to": "/root/DragUI/HudTo"})
		test.expect("drag", "%s is dragged" % drag[2], _ok(said) and drag[1].ends == [true] and hud_to.dropped.back() == "potion"
			and not test.root.gui_is_dragging(), [game.sent, drag[1].ends])
	watcher.seen.clear()
	var untold := _ask(game, "ui_act", {"id": "/root/DragUI/Texture/Held/Slot", "action": "drag", "to": "/root/DragUI/HudTo"})
	test.expect("drag", "a slot in a Window under a SubViewport drawn as a texture is answered 400 saying so, with no input",
		_status(untold) == 400 and str(untold[0].get("error", "")).contains("texture") and watcher.seen.is_empty()
		and held_slot.ends.is_empty(), [game.sent, watcher.seen])
	var victim = _control(ui, ColorRect.new(), "Victim", TARGET, Vector2(620, 520), Vector2(40, 40))
	var remover = _control(ui, ColorRect.new(), "Remover", REMOVER, Vector2(700, 520), Vector2(40, 40))
	remover.victim = victim
	watcher.seen.clear()
	var gone := _ask(game, "ui_act", {"id": "/root/DragUI/Remover", "action": "drag", "to": "/root/DragUI/Victim"})
	test.expect("drag", "a target the game takes out of the tree while the drag starts is answered 400",
		_status(gone) == 400 and str(gone[0].get("error", "")).contains("left the tree during the drag"), game.sent)
	test.expect("drag", "with no engine error, the press let go and no drag left", test._errors.count() == errors
		and watcher.seen.back() == "release" and not test.root.gui_is_dragging() and remover.ends == [false]
		and victim.dropped.is_empty(), [watcher.seen, remover.ends])
	ui.add_child(victim)
	var replacement = ColorRect.new()
	replacement.set_script(_scripted(TARGET))
	replacement.name = "Victim"
	replacement.position = Vector2(620, 520)
	replacement.size = Vector2(40, 40)
	remover.replacement = replacement
	var changed := _ask(game, "ui_act", {"id": "/root/DragUI/Remover", "action": "drag", "to": "/root/DragUI/Victim"})
	test.expect("drag", "a target the game rebuilt under the same id while the drag started is answered 400 saying the target is no longer that control",
		_status(changed) == 400 and str(changed[0].get("error", "")).contains("no longer the control the drag started toward")
		and not test.root.gui_is_dragging() and test._errors.count() == errors, game.sent)
	victim.free()
	replacement.free()
	var secret := LineEdit.new()
	secret.name = "Secret"
	secret.secret = true
	secret.position = Vector2(620, 460)
	secret.size = Vector2(160, 30)
	secret.text = "hunter2"
	ui.add_child(secret)
	secret.select_all()
	watcher.seen.clear()
	var hidden_text := _ask(game, "ui_act", {"id": "/root/DragUI/Secret", "action": "drag", "to": "/root/DragUI/HudTo"})
	test.expect("drag", "a secret LineEdit is answered 400 before any press", _status(hidden_text) == 400
		and watcher.seen == ["motion"] and secret.has_selection() and not secret.has_focus(), [game.sent, watcher.seen])
	test.expect("drag", "and these edges log no error", test._errors.count() == errors)
	bag.free()
	held.free()
	pocket.free()


const DRAG_BUTTON := """extends Button
func _get_drag_data(_at):
	return "potion"
"""


static func _layer(test, name: String, layer: int) -> CanvasLayer:
	var l := CanvasLayer.new()
	l.name = name
	l.layer = layer
	test.root.add_child(l)
	return l


static func set_values(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var layer := _layer(test, "SetUI", 1)
	var edit := LineEdit.new()
	edit.name = "Edit"
	var pick := OptionButton.new()
	pick.name = "Pick"
	pick.add_item("Low")
	pick.add_item("High")
	var check := CheckBox.new()
	check.name = "Check"
	var volume := HSlider.new()
	volume.name = "Volume"
	var top := 20.0
	for control in [edit, pick, check, volume]:
		control.position = Vector2(20, top)
		control.size = Vector2(200, 40)
		layer.add_child(control)
		top += 60.0
	for given in [{"text": "Ann"}, {"value": "Ann"}]:
		edit.text = ""
		test.expect("set", "a field takes %s" % str(given), _ok(_set_value(game, "Edit", given)) and edit.text == "Ann", game.sent)
	_set_value(game, "Edit", {"value": 5.0})
	test.expect("set", "a whole number is typed without a fraction", edit.text == "5", edit.text)
	for given in [{"option": "High"}, {"text": "High"}, {"value": "High"}]:
		pick.select(0)
		test.expect("set", "a menu takes %s" % str(given), _ok(_set_value(game, "Pick", given)) and pick.selected == 1, game.sent)
	test.expect("set", "a toggle takes a value", _ok(_set_value(game, "Check", {"value": true})) and check.button_pressed, game.sent)
	check.button_pressed = false
	pick.select(0)
	volume.value = 30.0
	for name in ["Edit", "Pick", "Check", "Volume"]:
		var said := _set_value(game, name, {})
		test.expect("set", "%s without a value is refused with what it takes" % name, _status(said) == 400
			and str(said[0].get("error", "")).contains("takes"), game.sent)
	test.expect("set", "and is left as it was", edit.text == "5" and pick.selected == 0 and not check.button_pressed
		and volume.value == 30.0, [edit.text, pick.selected, check.button_pressed, volume.value])
	layer.free()
	test.root.size = window_size
	game.free()


static func _set_value(game: Game, name: String, given: Dictionary) -> Array:
	var args := {"id": "SetUI." + name, "action": "set"}
	args.merge(given)
	return _ask(game, "ui_act", args)


static func covered_clicks(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var ui := Control.new()
	ui.name = "CoverUI"
	ui.size = Vector2(800, 600)
	test.root.add_child(ui)
	var under = _control(ui, Button.new(), "Under", BUTTON, Vector2(20, 20), Vector2(80, 30))
	var cover = _control(ui, Button.new(), "Cover", BUTTON, Vector2(10, 10), Vector2(120, 60))
	var emitted := [0]
	under.pressed.connect(func(): emitted[0] += 1)
	var errors: int = test._errors.count()
	for action in ["click", "right_click", "double_click"]:
		var said := _ask(game, "ui_act", {"id": "/root/CoverUI/Under", "action": action})
		test.expect("covered", "a %s on a covered button is answered 400 with what covers it" % action, _status(said) == 400
			and _error(said).contains("/root/CoverUI/Cover"), game.sent)
	test.expect("covered", "and neither button is pressed or signalled", under.presses == 0 and emitted[0] == 0
		and cover.presses == 0, [under.presses, emitted[0], cover.presses])
	cover.visible = false
	test.expect("covered", "the button is clicked once nothing covers it", _ok(_ask(game, "ui_act", {"id": "/root/CoverUI/Under",
		"action": "click"})) and under.presses == 1, game.sent)
	var face := Panel.new()
	face.name = "Face"
	face.size = under.size
	under.add_child(face)
	var faced := _ask(game, "ui_act", {"id": "/root/CoverUI/Under", "action": "click"})
	test.expect("covered", "a button whose own child stops the mouse is answered 400 with the child", _status(faced) == 400
		and _error(faced).contains("/root/CoverUI/Under/Face") and under.presses == 1, game.sent)
	face.mouse_filter = Control.MOUSE_FILTER_PASS
	test.expect("covered", "one whose child passes it on is clicked", _ok(_ask(game, "ui_act", {"id": "/root/CoverUI/Under",
		"action": "click"})) and under.presses == 2, game.sent)
	_ask(game, "key", {"key": "RightMouseButton", "mode": "hold"})
	var heard := Heard.new()
	test.root.add_child(heard)
	_ask(game, "ui_act", {"id": "/root/CoverUI/Under", "action": "click"})
	var masks := heard.seen.map(func(event): return int(event.button_mask))
	test.expect("covered", "a click tells of the button held with it", masks.has(MOUSE_BUTTON_MASK_LEFT | MOUSE_BUTTON_MASK_RIGHT)
		and masks.all(func(mask): return mask & MOUSE_BUTTON_MASK_RIGHT != 0), masks)
	heard.free()
	game._release_all()
	var bag := Window.new()
	bag.name = "CoverBag"
	bag.position = Vector2i(300, 300)
	bag.size = Vector2i(200, 100)
	test.root.add_child(bag)
	var behind = _control(ui, Button.new(), "Behind", BUTTON, Vector2(350, 330), Vector2(80, 30))
	var hidden := _ask(game, "ui_act", {"id": "/root/CoverUI/Behind", "action": "click"})
	test.expect("covered", "a button behind an embedded Window is answered 400 with the Window", _status(hidden) == 400
		and _error(hidden).contains("/root/CoverBag") and behind.presses == 0, game.sent)
	bag.free()
	var list := ScrollContainer.new()
	list.name = "List"
	list.position = Vector2(20, 100)
	list.size = Vector2(140, 100)
	ui.add_child(list)
	var rows := Control.new()
	rows.name = "Rows"
	rows.custom_minimum_size = Vector2(100, 1000)
	list.add_child(rows)
	var row = _control(rows, Button.new(), "Row", BUTTON, Vector2(0, 300), Vector2(80, 30))
	var below = _control(ui, Button.new(), "Below", BUTTON, Vector2(20, 390), Vector2(120, 50))
	list.get_minimum_size()
	list.notification(Container.NOTIFICATION_SORT_CHILDREN)
	test.expect("covered", "a row starts out of its list, at another button's place",
		below.get_global_rect().encloses(row.get_global_rect()), row.get_global_rect())
	var scrolled := _ask(game, "ui_act", {"id": "/root/CoverUI/List/Rows/Row", "action": "click"})
	test.expect("covered", "the row is scrolled to and clicked with the mouse", _ok(scrolled)
		and scrolled[0].result.via == "mouse" and row.presses == 1 and list.get_global_rect().encloses(row.get_global_rect()),
		[game.sent, row.get_global_rect()])
	test.expect("covered", "and the button at its first place is not", below.presses == 0, below.presses)
	var far = _control(rows, Button.new(), "Far", BUTTON, Vector2(0, 900), Vector2(80, 30))
	test.expect("covered", "a row past the window's edge is none of the listed", not _ask(game, "ui", {})[0].result.elements.any(
		func(e): return e.path.ends_with("/Far")) and far.get_global_rect().position.y > test.root.size.y, far.get_global_rect())
	test.expect("covered", "its path names it: it is scrolled to and clicked too", _ok(_ask(game, "ui_act", {"id": "/root/CoverUI/List/Rows/Far",
		"action": "click"})) and far.presses == 1, [game.sent, far.get_global_rect()])
	var lost = _control(rows, Button.new(), "Lost", BUTTON, Vector2(0, -300), Vector2(80, 30))
	var unseen := _ask(game, "ui_act", {"id": "/root/CoverUI/List/Rows/Lost", "action": "click"})
	test.expect("covered", "one the list can't scroll to is answered 400", _status(unseen) == 400 and _error(unseen).contains("off the screen")
		and lost.presses == 0, [game.sent, lost.get_global_rect()])
	test.expect("covered", "with no error logged", test._errors.count() == errors)
	ui.free()
	test.root.size = window_size
	game.free()


## An id from a listing names what is on screen when it is used, as for Unity and Unreal: a control hidden, taken out of
## the tree or rebuilt since the listing is not acted on in its place.
static func stale_elements(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var world := _layer(test, "World", 1)
	var under = _control(world, Button.new(), "Under", BUTTON, Vector2(100, 100), Vector2(120, 40))
	var pause := _layer(test, "Pause", 2)
	var resume = _control(pause, Button.new(), "Resume", BUTTON, Vector2(100, 40), Vector2(120, 40))
	var quit = _control(pause, Button.new(), "Quit", BUTTON, Vector2(100, 100), Vector2(120, 40))
	var emitted := [0]
	quit.pressed.connect(func(): emitted[0] += 1)
	var menu := _layer(test, "Menu", 3)
	var kept = _control(menu, Button.new(), "Kept", BUTTON, Vector2(400, 40), Vector2(120, 40))
	var bag = _control(menu, Button.new(), "Bag", DRAG_BUTTON, Vector2(400, 100), Vector2(120, 40))
	var old_buy = _control(menu, Button.new(), "Buy", BUTTON, Vector2(400, 160), Vector2(120, 40))
	var drop = _control(test.root, ColorRect.new(), "StaleDrop", TARGET, Vector2(600, 300), Vector2(40, 40))
	var errors: int = test._errors.count()
	test.expect("stale", "the listing names the menu", _ok(_ask(game, "ui", {})) and game.ui._last.has("Pause.Quit")
		and game.ui._last.has("Menu.Bag"), game.ui._last.keys())
	test.expect("stale", "a listed button is clicked", _ok(_ask(game, "ui_act", {"id": "Pause.Resume", "action": "click"}))
		and resume.presses == 1, game.sent)
	pause.visible = false
	var hidden := _ask(game, "ui_act", {"id": "Pause.Quit", "action": "click"})
	test.expect("stale", "a button hidden since the listing is answered 400, not on screen", _status(hidden) == 400
		and str(hidden[0].get("error", "")).contains("no element Pause.Quit on screen"), game.sent)
	test.expect("stale", "and nothing is pressed or signalled in its place", quit.presses == 0 and emitted[0] == 0
		and under.presses == 0, [quit.presses, emitted[0], under.presses])
	menu.remove_child(kept)
	var out := _ask(game, "ui_act", {"id": "Menu.Kept", "action": "click"})
	test.expect("stale", "a button taken out of the tree but kept is answered 400", _status(out) == 400
		and kept.presses == 0, game.sent)
	menu.remove_child(bag)
	var dragged := _ask(game, "ui_act", {"id": "Menu.Bag", "action": "drag", "to": "/root/StaleDrop"})
	test.expect("stale", "and so is a drag from one", _status(dragged) == 400 and drop.dropped.is_empty()
		and not test.root.gui_is_dragging(), game.sent)
	menu.remove_child(old_buy)
	var new_buy = _control(menu, Button.new(), "Buy", BUTTON, Vector2(400, 160), Vector2(120, 40))
	var bought := _ask(game, "ui_act", {"id": "Menu.Buy", "action": "click"})
	test.expect("stale", "a button rebuilt under the same id is the one clicked", _ok(bought) and new_buy.presses == 1
		and old_buy.presses == 0, [game.sent, new_buy.presses, old_buy.presses])
	test.expect("stale", "with no error logged", test._errors.count() == errors)
	for n in [kept, bag, old_buy]:
		n.free()
	for n in [world, pause, menu, drop]:
		n.free()
	test.root.size = window_size
	game.free()


## A control in a SubViewport reports itself visible whatever shows the SubViewport (the engine stops a CanvasItem's
## visibility at a viewport): one whose container was hidden after the listing is no longer on screen.
static func hidden_hosts(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var box := SubViewportContainer.new()
	box.name = "ShopBox"
	box.stretch = true
	box.position = Vector2(20, 20)
	box.size = Vector2(300, 100)
	test.root.add_child(box)
	var sub := SubViewport.new()
	box.add_child(sub)
	var ok = _control(sub, Button.new(), "ShopOk", BUTTON, Vector2(10, 10), Vector2(80, 30))
	var emitted := [0]
	ok.pressed.connect(func(): emitted[0] += 1)
	var volume := HSlider.new()
	volume.name = "ShopVolume"
	volume.position = Vector2(120, 10)
	volume.size = Vector2(120, 20)
	sub.add_child(volume)
	var errors: int = test._errors.count()
	test.expect("hidden", "the listing names the controls in the SubViewport", _ok(_ask(game, "ui", {}))
		and game.ui._last.has("Screen.ShopOk") and game.ui._last.has("Screen.ShopVolume"), game.ui._last.keys())
	box.visible = false
	test.expect("hidden", "a hidden container's controls are not listed", _ok(_ask(game, "ui", {}))
		and not game.ui._last.has("Screen.ShopOk"), game.ui._last.keys())
	box.visible = true
	_ask(game, "ui", {})
	box.visible = false
	for act in [{"id": "Screen.ShopOk", "action": "click"}, {"id": "Screen.ShopOk", "action": "double_click"},
			{"id": "Screen.ShopVolume", "action": "set", "value": 50.0}]:
		var said := _ask(game, "ui_act", act)
		test.expect("hidden", "%s on a control whose container was hidden is answered 400, not on screen" % act.action,
			_status(said) == 400 and str(said[0].get("error", "")).contains("no element %s on screen" % act.id), game.sent)
	test.expect("hidden", "and nothing is pressed, signalled or set", ok.presses == 0 and emitted[0] == 0
		and volume.value == 0.0, [ok.presses, emitted[0], volume.value])
	test.expect("hidden", "with no error logged", test._errors.count() == errors)
	box.free()
	test.root.size = window_size
	game.free()


## On screen as the engine draws it: a CanvasItem's visibility and modulate follow its CanvasItem parents only, and stop
## at a CanvasLayer (its own visible), a Window (its own) and any other node. A hidden or transparent node beyond that
## stop doesn't hide what a player sees.
static func visibility_chain(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var player := Node2D.new()
	player.name = "ChainPlayer"
	player.visible = false
	test.root.add_child(player)
	var hud := CanvasLayer.new()
	hud.name = "ChainHud"
	player.add_child(hud)
	var on_hud = _control(hud, Button.new(), "OnHud", BUTTON, Vector2(20, 20), Vector2(100, 30))
	var ghost := Node2D.new()
	ghost.name = "ChainGhost"
	ghost.modulate.a = 0.0
	test.root.add_child(ghost)
	var ghost_hud := CanvasLayer.new()
	ghost_hud.name = "ChainGhostHud"
	ghost.add_child(ghost_hud)
	var on_ghost_hud = _control(ghost_hud, Button.new(), "OnGhostHud", BUTTON, Vector2(140, 20), Vector2(100, 30))
	var closed := Control.new()
	closed.name = "ChainClosed"
	closed.visible = false
	test.root.add_child(closed)
	var dialog := Window.new()
	dialog.name = "ChainDialog"
	dialog.position = Vector2i(300, 200)
	dialog.size = Vector2i(200, 100)
	closed.add_child(dialog)
	var in_dialog = _control(dialog, Button.new(), "InDialog", BUTTON, Vector2(10, 10), Vector2(100, 30))
	var plain := Node.new()
	plain.name = "ChainPlain"
	closed.add_child(plain)
	var under_plain = _control(plain, Button.new(), "UnderPlain", BUTTON, Vector2(260, 20), Vector2(100, 30))
	var shut := CanvasLayer.new()
	shut.name = "ChainShut"
	shut.visible = false
	test.root.add_child(shut)
	var on_shut = _control(shut, Button.new(), "OnShut", BUTTON, Vector2(20, 100), Vector2(100, 30))
	var gone := Window.new()
	gone.name = "ChainGone"
	gone.visible = false
	gone.position = Vector2i(560, 200)
	gone.size = Vector2i(200, 100)
	test.root.add_child(gone)
	var in_gone = _control(gone, Button.new(), "InGone", BUTTON, Vector2(10, 10), Vector2(100, 30))
	var errors: int = test._errors.count()
	_ask(game, "ui", {})
	var listed: Dictionary = game.ui._last
	for seen in [[on_hud, "on a CanvasLayer under a hidden Node2D"], [on_ghost_hud, "on a CanvasLayer under a Node2D of alpha 0"],
			[in_dialog, "in a Window under a hidden Control"], [under_plain, "under a plain Node under a hidden Control"]]:
		var id := ""
		for k in listed:
			if listed[k] == seen[0]:
				id = k
		test.expect("chain", "a button %s is listed" % seen[1], id != "", listed.keys())
		if id != "":
			var clicks := [0]
			seen[0].pressed.connect(func(): clicks[0] += 1)
			var said := _ask(game, "ui_act", {"id": id, "action": "click"})
			test.expect("chain", "and clicked (%s)" % seen[1], _ok(said) and clicks[0] == 1, [game.sent, clicks[0]])
	for hidden in [[on_shut, "on a hidden CanvasLayer"], [in_gone, "in a hidden Window"]]:
		test.expect("chain", "a button %s is not listed" % hidden[1], not listed.values().has(hidden[0]), listed.keys())
	test.expect("chain", "with no error logged", test._errors.count() == errors)
	for n in [player, ghost, closed, shut, gone]:
		n.free()
	test.root.size = window_size
	game.free()


## A stock dialog keeps its text and buttons in internal children, which a script's walk doesn't see: they are listed
## under the dialog's name. A layer in a hidden Window and a SubViewport drawn as a texture are not on screen.
static func dialogs(test) -> void:
	var game := _game(test)
	var window_size: Vector2i = test.root.size
	test.root.size = Vector2i(800, 600)
	var quit := ConfirmationDialog.new()
	quit.name = "Quit"
	quit.dialog_text = "Quit to menu?"
	quit.add_button("Later", true, "later")
	quit.exclusive = false
	test.root.add_child(quit)
	var heard := {"confirmed": 0, "canceled": 0}
	quit.confirmed.connect(func(): heard.confirmed += 1)
	quit.canceled.connect(func(): heard.canceled += 1)
	var own := AcceptDialog.new()
	own.name = "AddonDialog"
	own.dialog_text = "the addon's own"
	own.exclusive = false
	game.add_child(own)
	own.popup_centered()
	var shut := Window.new()
	shut.name = "ShutWindow"
	shut.visible = false
	test.root.add_child(shut)
	var shut_layer := CanvasLayer.new()
	shut.add_child(shut_layer)
	var in_shut = _control(shut_layer, Button.new(), "InShutLayer", BUTTON, Vector2(10, 10), Vector2(100, 30))
	var texture := SubViewport.new()
	texture.name = "DrawnUi"
	test.root.add_child(texture)
	var drawn = _control(texture, Button.new(), "OnTexture", BUTTON, Vector2(10, 10), Vector2(100, 30))
	var errors: int = test._errors.count()
	quit.popup_centered()
	_ask(game, "ui", {})
	var listed: Dictionary = game.ui._last
	test.expect("dialogs", "a ConfirmationDialog's OK, Cancel and added buttons are listed under its name",
		listed.has("Quit.OK") and listed.has("Quit.Cancel") and listed.has("Quit.Later"), listed.keys())
	var texts := _ask(game, "screen", {})
	test.expect("dialogs", "and its text is on the screen", _ok(texts) and texts[0].result.texts.get("Quit.Text") == "Quit to menu?",
		game.sent)
	test.expect("dialogs", "nothing of the addon's own UI is listed", not listed.keys().any(func(k): return k.begins_with("AddonDialog"))
		and not texts[0].result.texts.values().has("the addon's own"), listed.keys())
	test.expect("dialogs", "a layer in a hidden Window is not listed", not listed.values().has(in_shut), listed.keys())
	test.expect("dialogs", "nor a SubViewport drawn as a texture", not listed.values().has(drawn), listed.keys())
	listed["Quit.OK"].get_parent().notification(Container.NOTIFICATION_SORT_CHILDREN)
	test.expect("dialogs", "OK is clicked and the dialog confirms", _ok(_ask(game, "ui_act", {"id": "Quit.OK", "action": "click"}))
		and heard.confirmed == 1 and heard.canceled == 0, [game.sent, heard])
	quit.popup_centered()
	test.expect("dialogs", "Cancel is clicked and the dialog cancels", _ok(_ask(game, "ui_act", {"id": "Quit.Cancel", "action": "click"}))
		and heard.confirmed == 1 and heard.canceled == 1, [game.sent, heard])
	test.expect("dialogs", "with no error logged", test._errors.count() == errors)
	quit.hide()
	own.hide()
	for n in [quit, own, shut, texture]:
		n.free()
	test.root.size = window_size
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
