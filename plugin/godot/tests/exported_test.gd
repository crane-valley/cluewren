## An exported game a run can take: its project's folder, its scenes, its summary and rc's guard of the addon. Run by
## eng/test-plugins.ps1 from a pack of this project, in the folder that holds the project:
## godot --headless --main-pack exported.pck -s res://tests/exported_test.gd -- --cluewren-connect --cluewren-project=<project>
extends "res://tests/rc_test.gd"

const Discovery = preload("res://addons/cluewren/lib/discovery.gd")
const Game = preload("res://addons/cluewren/game.gd")
const LEVEL := "res://levels/exported_level.tscn"
const LEVEL_UID := "uid://b3l1l1ljt1efo"
const COPY := "res://tests/exported_copy.gd"  # one of the addon's scripts, in the pack under a path of its own
const SCRIPT := "/addons/cluewren/lib/discovery.gd"


class Misled extends "res://addons/cluewren/game.gd":
	var folder := ""
	var why := ""

	func _parse_command_line() -> void:
		super()
		cli_project = folder

	func _exit_failed(text: String) -> void:
		why = text


## A game the editor attaches to: it has no flags, so it is given no project folder.
class Attached extends "res://addons/cluewren/game.gd":
	func _parse_command_line() -> void:
		pass


var project := ""


func _set_up() -> void:
	Export = load("res://addons/cluewren/lib/export.gd")
	Binding = load("res://tests/binding.gd")
	var probe: Node3D = load("res://tests/fixture.gd").new()
	probe.name = "Probe"
	root.add_child(probe)
	_started = true


func _run() -> void:
	for argument in OS.get_cmdline_user_args():
		if argument.begins_with("--cluewren-project="):
			project = argument.trim_prefix("--cluewren-project=").replace("\\", "/")
	expect("exported", "res:// is no folder", ProjectSettings.globalize_path("res://") == "", ProjectSettings.globalize_path("res://"))
	expect("exported", "the project's folder is given", FileAccess.file_exists(project + "/project.godot"), project)
	if failures == 0:
		Binding.apart(self, _checks)
	_ran = true


func _checks() -> void:
	no_project()
	var game := Game.new()
	root.add_child(game)
	host = game
	rc = game.rc
	the_given_project(game)
	the_scenes(game)
	the_pack_alone(game)
	the_summary(game)
	the_addon_itself()
	game.free()
	expect("exported", "the advert is removed when the game ends", not FileAccess.file_exists(Discovery.advert_path()))
	attached_by_the_editor()


func _put(path: String, text: String) -> void:
	DirAccess.make_dir_recursive_absolute(path.get_base_dir())
	var f := FileAccess.open(path, FileAccess.WRITE)
	f.store_string(text)
	f.close()


func no_project() -> void:
	for folder in ["", project + "/none", project.get_base_dir(), project + "/levels", "res://"]:
		var game := Misled.new()
		game.folder = folder
		root.add_child(game)
		var text := "--cluewren-project names no folder with a project.godot" if folder != "" else "start it with --cluewren-project"
		expect("exported", "\"%s\" is refused as the project's folder" % folder, game.why.contains(text), game.why)
		expect("exported", "nothing is begun for \"%s\"" % folder, game.rc == null and game.link == null)
		expect("exported", "no advert for \"%s\"" % folder, not FileAccess.file_exists(Discovery.advert_path()))
		game.free()


func the_given_project(game: Game) -> void:
	var advert = Binding._read(Discovery.advert_path())
	expect("exported", "the advert names the given folder", typeof(advert) == TYPE_DICTIONARY and
		advert.get("project_dir") == project and advert.get("host") == "game", advert)
	var context := game.context()
	expect("exported", "context names the given folder", context.project_dir == project and context.host == "game", context)
	var kept: String = "user://" + Binding._own_name("project")
	_put(kept + "/project.godot", "")
	var refused := Discovery.give_project(kept)
	expect("exported", "a folder under user:// is given as the real one", refused == "" and
		Discovery.project_dir() == ProjectSettings.globalize_path(kept), [refused, Discovery.project_dir()])
	Binding._remove(kept)
	for folder in [project + "/", project.replace("/", "\\"), project.get_file(), project + "/levels/.."]:
		var why := Discovery.give_project(folder)
		expect("exported", "%s is the same folder" % folder, why == "" and Discovery.project_dir() == project,
			[why, Discovery.project_dir()])


func the_scenes(game: Game) -> void:
	var levels: Array = game.dispatch(1, "levels", {})[1].levels
	expect("exported", "a scene is listed by its .tscn path", levels == [LEVEL], levels)
	expect("exported", "a scene is found by its name", Export.find_scene("exported_level") == LEVEL, Export.find_scene("exported_level"))


## Godot takes a res:// file the pack doesn't hold from the working directory: for rc and a map there is no such file.
func the_pack_alone(game: Game) -> void:
	var here := project.get_base_dir()
	if DirAccess.dir_exists_absolute(here + "/levels") or DirAccess.dir_exists_absolute(here + "/loose"):
		expect("exported", "a working directory without files of these names", false, here)
		return
	var data := "res://levels/exported_data.json"
	for path in [LEVEL, LEVEL_UID, "res://levels/exported_picture.svg", "res://tests/fixture.gd", data]:
		allows("ok", "%s of the pack" % path, rc.handle("describe", {"objectPath": path}))
	for map in [LEVEL, LEVEL_UID]:
		expect("ok", "%s of the pack as a map" % map, Export.find_scene(map) == LEVEL, Export.find_scene(map))
	var scene := "res://levels/loose.tscn"
	_put(here + "/loose/data.json", "{\"from\": \"the working directory\"}")
	_put(here + "/levels/loose.tscn", "[gd_scene format=3]\n\n[node name=\"Loose\" type=\"Node\"]\n")
	_put(here + "/levels/loose.gd", "extends RefCounted\n")
	_put(here + "/levels/exported_data.json.remap", "[remap]\n\npath=\"res://loose/data.json\"\n")
	expect("exported", "Godot finds files of the working directory", ResourceLoader.exists("res://loose/data.json") and
		ResourceLoader.exists(scene) and ResourceLoader.exists("res://levels/loose.gd"))
	var id := ResourceUID.create_id()
	ResourceUID.add_id(id, scene)
	rc._classes = {"Loose": "res://levels/loose.gd"}
	for path in ["res://loose/data.json", scene, ResourceUID.id_to_text(id), "Loose", data]:
		var r := read(path)
		expect("exported", "%s of the working directory is missing for rc" % path, not r[0] and r[1] == rc.missing(path), r)
	for map in [scene, ResourceUID.id_to_text(id), "loose"]:
		var r = game.dispatch(1, "session", {"action": "restart", "map": map})
		expect("exported", "%s of the working directory is no scene" % map, r is Array and not r[0] and r[2] == 404, r)
	var playing := Node.new()
	playing.scene_file_path = scene
	root.add_child(playing)
	current_scene = playing
	var again = game.dispatch(1, "session", {"action": "restart"})
	expect("exported", "nor for a restart without a map", again is Array and not again[0] and again[2] == 404 and
		current_scene == playing, again)
	current_scene = null
	playing.free()
	rc._classes.clear()
	ResourceUID.remove_id(id)
	Binding._remove(here + "/levels")
	Binding._remove(here + "/loose")


func the_summary(game: Game) -> void:
	var home := project + "/.cluewren"
	var summary := home + "/export/summary.txt"
	if DirAccess.dir_exists_absolute(home):
		expect("exported", "no .cluewren in the project before the test", false, home)
		return
	var status: Dictionary = game.dispatch(1, "session", {"action": "status"})[1]
	expect("exported", "a project without a summary", status == {"running": false, "export_state": "unavailable"}, status)
	game.link.session = "s1"
	game._on_welcomed(false)
	expect("exported", "a welcome writes no summary", game._summary_task < 0 and not DirAccess.dir_exists_absolute(home))
	_put(summary, "the editor's")
	game._on_welcomed(true)
	expect("exported", "a welcome leaves the editor's summary", game._summary_task < 0 and
		FileAccess.get_file_as_string(summary) == "the editor's")
	status = game.dispatch(1, "session", {"action": "status"})[1]
	expect("exported", "a project with a summary", status == {"running": false, "export_state": "ready"}, status)
	var level: Node = load(LEVEL).instantiate()
	root.add_child(level)
	current_scene = level
	game.dispatch(2, "session", {"action": "start", "map": "exported_level"})
	var answered: bool = game._pending.pop_back().tick.call(game._now())
	var held: PackedStringArray = game.link._held
	expect("exported", "a start in the scene that is playing says so too", answered and held.size() == 1 and
		JSON.parse_string(held[0]).get("result") == {"running": true, "export_state": "ready"}, held)
	current_scene = null
	level.free()
	for path in [summary, summary.get_base_dir(), home]:
		DirAccess.remove_absolute(path)


func the_addon_itself() -> void:
	for path in ["res:/" + SCRIPT, "res:/" + SCRIPT + "c", "res:/" + SCRIPT + ".remap", COPY]:
		refuses("addon", "%s as a target" % path, call_rc(path, "invite_path"))
	expect("addon", "the pack holds its scripts compiled alone", load("res:/" + SCRIPT).source_code == "")
	the_addons_paths(project)
	var copy: String = project + "/%s.gd" % Binding._own_name("rc_copy")
	DirAccess.copy_absolute(project + SCRIPT, copy)
	expect("addon", "a copy of its script loaded from the disk", rc.refused(load(copy), "invite_path", "call") != "", copy)
	DirAccess.remove_absolute(copy)
	allows("ok", "a game's script as a target", call_rc("res://tests/fixture.gd", "twice", {"x": 2}))
	var ordinary: Script = load(project + "/tests/fixture.gd")
	expect("ok", "a game's script loaded from the disk", rc.refused(ordinary, "twice", "call") == "")


## The working directory is no project of the game's, whatever lies in it.
func attached_by_the_editor() -> void:
	Discovery._given_project = ""
	var here := project.get_base_dir()
	if DirAccess.dir_exists_absolute(here + "/.cluewren") or DirAccess.dir_exists_absolute(here + "/addons"):
		expect("exported", "a working directory without a project's folders", false, here)
		return
	_put(here + "/.cluewren/export/summary.txt", "another project's")
	_put(here + "/addons/cluewren/plugin.cfg", "[plugin]\nversion=\"another\"\n")
	_put(here + "/addons/cluewren/lib/script.gd", FileAccess.get_file_as_string(project + "/tests/fixture.gd"))
	var game := Attached.new()
	root.add_child(game)
	game._begin()
	host = game
	rc = game.rc
	var status: Dictionary = game.dispatch(1, "session", {"action": "status"})[1]
	expect("exported", "its summary is not this game's", status == {"running": false, "export_state": "unavailable"}, status)
	expect("exported", "its addon's version is not this game's", Discovery.plugin_version() != "another")
	expect("ok", "its addon's scripts are not this game's", rc.refused(load(project + "/tests/fixture.gd"), "twice", "call") == "")
	the_addons_paths(project)
	game.free()
	Binding._remove(here + "/.cluewren")
	Binding._remove(here + "/addons")
