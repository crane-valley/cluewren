# Modified by Crane Valley: method, property and class lookups are cached by type, reads being on the harness's tick path; every receiver, object argument and property-path owner passes refused() (docs/adr/0014).
## `rc`: Remote Control compatible calls over Godot's reflection.
##
## objectPath: a node path in the tree (/root/Main/Player; a path relative to /root, e.g. Main/Player, works too), an
## autoload or engine singleton by name (GameState, Input, Engine, Time...), a script class by its class_name or a
## resource by its res:// path (for static functions and resource properties). Values are native (metres,
## {"x","y","z"}): see values.gd.
extends RefCounted

const Values = preload("values.gd")
const Export = preload("export.gd")
const Discovery = preload("discovery.gd")

const FULL_SINGLETONS := ["Input", "InputMap", "Engine", "Time", "Performance", "PhysicsServer2D", "PhysicsServer3D",
	"NavigationServer2D", "NavigationServer3D", "AudioServer", "TranslationServer", "RenderingServer", "Geometry2D",
	"Geometry3D"]
const LISTED_SINGLETONS := {
	"OS": ["get_name", "get_version", "get_locale", "get_locale_language", "is_debug_build", "has_feature",
		"get_processor_count", "get_static_memory_usage", "get_static_memory_peak_usage"],
	"ProjectSettings": ["get_setting", "get_setting_with_override", "has_setting", "get_global_class_list"],
	"DisplayServer": ["get_name", "window_get_size", "window_get_position", "window_get_mode", "window_is_focused",
		"screen_get_size", "screen_get_dpi", "screen_get_scale", "screen_get_refresh_rate", "get_screen_count",
		"mouse_get_position"],
}
const REFUSED_CLASSES := ["FileAccess", "DirAccess", "ConfigFile", "ZIPPacker", "ZIPReader", "PCKPacker", "XMLParser",
	"FileDialog", "CryptoKey", "X509Certificate", "GLTFDocument", "GLTFDocumentExtension", "ResourceFormatLoader",
	"ResourceFormatSaver", "TextServer", "HTTPRequest", "HTTPClient", "StreamPeer", "PacketPeer", "TCPServer",
	"UDPServer", "UDSServer", "DTLSServer", "ENetConnection", "WebRTCPeerConnection", "UPNP", "UPNPDevice",
	"MultiplayerAPI", "MovieWriter", "ResourceImporter", "Expression", "GDExtension", "Thread", "ScriptLanguage",
	"JavaClass", "JavaObject", "JavaScriptObject", "AudioEffectCapture", "AudioEffectRecord", "AudioStreamMicrophone",
	"CameraFeed", "Translation", "VisualShaderNode"]
# A property is refused when its setter is.
const REFUSED_MEMBERS := {
	"Object": ["call", "callv", "call_deferred", "set", "set_deferred", "set_indexed", "get", "get_indexed",
		"set_script"],
	"Node": ["propagate_call", "call_deferred_thread_group", "call_thread_safe", "set_deferred_thread_group",
		"set_thread_safe", "rpc", "rpc_id", "set_scene_file_path"],
	"MultiplayerSpawner": ["add_spawnable_scene", "_set_spawnable_scenes"],
	"Engine": ["get_singleton", "register_singleton", "unregister_singleton", "register_script_language",
		"unregister_script_language"],
	"RenderingServer": ["shader_set_code"],
	"AudioServer": ["get_input_device_list", "set_input_device"],
	"Resource": ["set_path", "take_over_path", "set_path_cache", "_set_path_cache", "set_id_for_path"],
	"SceneTree": ["change_scene_to_file"],
	"PackedScene": ["_set_bundled_scene"],
	"Animation": ["track_set_path", "track_insert_key", "track_set_key_value"],
	"AnimationNodeStateMachineTransition": ["set_advance_expression"],
	"RichTextLabel": ["append_text", "parse_bbcode", "set_text", "set_use_bbcode"],
	"JSON": ["to_native"],
	"Image": ["load", "load_from_file", "save_png", "save_jpg", "save_exr", "save_dds", "save_webp"],
	"CompressedTexture2D": ["load"],
	"CompressedTexture3D": ["load"],
	"CompressedTextureLayered": ["load"],
	"FontFile": ["load_bitmap_font", "load_dynamic_font"],
	"AudioStreamMP3": ["load_from_file"],
	"AudioStreamOggVorbis": ["load_from_file"],
	"AudioStreamWAV": ["load_from_file", "save_to_wav"],
	"VideoStream": ["set_file"],
	"LinkButton": ["set_uri"],
	"Shader": ["set_code"],
	"ShaderInclude": ["set_code"],
	"VisualShader": ["replace_node"],
}
# Properties ClassDB gives no setter for -> [class, the refused member a write of one counts as]. A name ending in "/" is
# the start of one, and an empty name stands for every such property of the class.
const UNLISTED_PROPERTIES := {
	"scenes/": ["MultiplayerSpawner", "_set_spawnable_scenes"],
	"tracks/": ["Animation", "track_set_path"],
	"bbcode_text": ["RichTextLabel", "set_text"],
	"nodes/": ["VisualShader", "set_code"],
	"varyings/": ["VisualShader", "set_code"],
	"": ["InstancePlaceholder", "set"],
}

var host: Node  # the autoload: for the tree
var _own: RegEx  # the addon's folder in a path
var _own_name: String  # that folder's name
var _methods := {}  # script or class name -> {method name: info}
var _properties := {}  # script or class name -> {property name: info}
var _classes := {}  # class_name -> script path
var _singletons := {}  # instance id -> singleton name
var _declared := {}  # script -> {member: true}
var _verdicts := {}  # "class|member|op" -> why, "" when allowed
var _class_verdicts := {}  # class -> why the class is refused whole, "" when it isn't
var _class_properties := {}  # class -> {property name: true}
var _own_sources := {}  # sha256 of each of the addon's scripts, as text and as compiled -> true
var _sources := {}  # script -> whether it is one of the addon's
var _unloaded := ""  # why _object loaded nothing for a value of the request being read, "" when it refused none
var _absent := ""  # a path among the values of the request being read that names nothing, "" when there is none


func _init(owner_node: Node) -> void:
	host = owner_node
	var folder := (get_script() as Script).resource_path.get_base_dir().get_base_dir()
	_own_name = folder.get_file()
	# Each name with the trailing dots and spaces Windows drops and an NTFS stream, the first one after a drive's "C:" too.
	_own = RegEx.create_from_string("(?i)(^|[/:])\\Q%s\\E[. ]*([/:]|$)" %
		"\\E[. ]*(:[^/]*)?/\\Q".join(folder.trim_prefix("res://").split("/")))
	_hash_sources(folder)
	var given := Discovery.in_given_project(folder)
	if given != "":  # (an export's pack can hold the scripts compiled alone, without the text a copy is known by)
		_hash_sources(given)
	_own_sources.erase("")  # (what get_sha256 gives for a file it can't read, and so for any script without one)
	for s in Engine.get_singleton_list():
		var o = Engine.get_singleton(s)
		if o:
			_singletons[o.get_instance_id()] = s


func missing(path: String) -> String:
	return "Object %s does not exist" % path


# --- what rc refuses ---------------------------------------------------------------------------------

func refused(obj: Object, member: String, op: String) -> String:
	if obj == null:
		return ""
	# The autoload holds the link to the brain, and the addon's scripts read the invite and its secret.
	if obj == host:
		return "%s is refused: the Cluewren addon's own node is out of rc's reach" % host.get_path()
	if obj is Script and (addon_file(obj.resource_path) or _addon_script(obj)):
		return OWN % obj.resource_path
	var singleton: String = _singletons.get(obj.get_instance_id(), "")
	if singleton != "" and singleton not in FULL_SINGLETONS:
		if not LISTED_SINGLETONS.has(singleton):
			return "%s is refused: rc reaches the engine singletons %s, and some getters of %s" % [singleton,
				", ".join(FULL_SINGLETONS), ", ".join(LISTED_SINGLETONS.keys())]
		if op == "argument" or (member != "" and member not in LISTED_SINGLETONS[singleton]):
			return "%s.%s is refused: of %s rc reaches %s" % [singleton, member, singleton,
				", ".join(LISTED_SINGLETONS[singleton])]
		return ""
	if obj is Script and member != "" and declares(obj, member, op):
		return ""
	var cls := obj.get_class()
	var whole = _class_verdicts.get(cls)
	if whole == null:
		whole = _decide(cls, "", "argument")
		_class_verdicts[cls] = whole
	# Reading a member is refused only where the whole class is, but for a script's own members and the singletons above.
	if whole != "" or member == "" or ((op == "read" or op == "argument") and not obj is Script):
		return whole
	return refused_in_class(cls, member, op)


# Cached: rc reads are on the harness's tick path.
func refused_in_class(cls: String, member: String, op: String) -> String:
	var key := cls + "|" + member + "|" + op
	var known = _verdicts.get(key)
	if known == null:
		known = _decide(cls, member, op)
		_verdicts[key] = known
	return known


func _decide(cls: String, member: String, op: String) -> String:
	if _editor_class(cls):
		return "%s is refused: the editor's classes are out of rc's reach" % cls
	for c in REFUSED_CLASSES:
		if cls == c or ClassDB.is_parent_class(cls, c):
			return "%s is refused: rc doesn't reach files, the network, threads or code loading (%s)" % [cls, c]
	if member == "" or op == "argument":
		return ""
	if ClassDB.is_parent_class(cls, "Script"):
		return "%s.%s is refused: of a script rc reaches only what it declares" % [cls, member]
	var method := member
	if op == "write":
		if member == "script":
			return "Writing script is refused: rc doesn't change an object's code"
		method = ClassDB.class_get_property_setter(cls, member) if _class_property(cls, member) else ""
		for name: String in UNLISTED_PROPERTIES:
			var named := method == "" if name == "" else member == name or name.ends_with("/") and member.begins_with(name)
			if named and ClassDB.is_parent_class(cls, UNLISTED_PROPERTIES[name][0]):
				method = UNLISTED_PROPERTIES[name][1]
	elif op != "call":
		return ""
	if method == "":
		return ""
	for c in REFUSED_MEMBERS:
		if (cls == c or ClassDB.is_parent_class(cls, c)) and method in REFUSED_MEMBERS[c]:
			return "%s.%s is refused: rc doesn't reach files, URLs, code or calls by name through it" % [cls, member]
	return ""


func _editor_class(cls: String) -> bool:
	var api := ClassDB.class_get_api_type(cls)
	return api == ClassDB.API_EDITOR or api == ClassDB.API_EDITOR_EXTENSION


func _class_property(cls: String, name: String) -> bool:
	if not _class_properties.has(cls):
		var names := {}
		for p in ClassDB.class_get_property_list(cls):
			names[p.name] = true
		_class_properties[cls] = names
	return _class_properties[cls].has(name)


## The engine puts a static function before a method of the same name of its own, but its own property before a variable
## or a constant of that name.
func declares(script: Script, member: String, op: String) -> bool:
	if not _declared.has(script):
		var known := {}
		for p in script.get_script_property_list() + script.get_property_list():
			if p.usage & PROPERTY_USAGE_SCRIPT_VARIABLE:
				known[p.name] = "variable"
		var at := script
		while at:
			for k in at.get_script_constant_map():
				known[k] = "constant"
			at = at.get_base_script()
		for m in script.get_script_method_list():
			known[m.name] = "static function" if m.flags & METHOD_FLAG_STATIC else "function"
		_declared[script] = known
	var kind: String = _declared[script].get(member, "")
	var cls := script.get_class()
	if op == "call":
		return kind == "static function" or kind == "function" and not ClassDB.class_has_method(cls, member)
	return kind != "" and not _class_property(cls, member)


func refused_arguments(json, values) -> String:
	var why := _refused_paths(json, 0)
	return why if why != "" else _refused_values(values, 0)


const TOO_DEEP := "A value nested more than %d deep is refused: rc can't check it" % Values.MAX_DEPTH
const DATA := "%s is refused: nothing under res://.godot/ or res://.cluewren/ is loaded for rc"
const OWN := "%s is refused: the Cluewren addon's own scripts are out of rc's reach"
const OUTSIDE := "%s is refused: rc loads a file of the project by its res:// path as the engine spells it, with no \".\", \"..\" or empty part"
const UNREAD := "%s on %s: %s can't be read as %s: %s"


## Whether a path names a file of the addon: by the folder's names in it, under any root (docs/adr/0023). Not by
## Export.resolved: a project kept under another addons/cluewren would have every file of its own refused.
func addon_file(path: String) -> bool:
	var text := _file(path.strip_edges())
	return text.findn(_own_name) >= 0 and _own.search(text.replace("\\", "/").simplify_path()) != null


# A junction or a copy reaches the addon's scripts under a path of its own: once loaded they are known by what they hold.
func _hash_sources(dir: String) -> void:
	var d := DirAccess.open(dir)
	if d == null:
		return
	for f in d.get_files():
		match f.get_extension():
			"gd":
				_own_sources[FileAccess.get_file_as_string(dir.path_join(f)).sha256_text()] = true
			"gdc":
				_own_sources[FileAccess.get_sha256(dir.path_join(f))] = true
	for sub in d.get_directories():
		_hash_sources(dir.path_join(sub))


## By what the script in memory holds. One loaded compiled keeps no text: it is known by the file it was loaded from.
func _addon_script(script: Script) -> bool:
	if not _sources.has(script):
		var text: String = script.source_code
		_sources[script] = _own_sources.has(text.sha256_text() if text != ""
			else FileAccess.get_sha256(script.resource_path.get_basename() + ".gdc"))
	return _sources[script]


# By the text alone: rc opens nothing a string names to decide about it.
func _refused_text(text: String) -> String:
	if Export.data_path(text):
		return DATA % text
	return OWN % text if addon_file(text) else ""


func _refused_paths(j, depth: int) -> String:
	if depth > Values.MAX_DEPTH:
		return TOO_DEEP
	match typeof(j):
		TYPE_STRING:
			return _refused_text(j)
		TYPE_ARRAY:
			for x in j:
				var why := _refused_paths(x, depth + 1)
				if why != "":
					return why
		TYPE_DICTIONARY:
			for k in j:
				var why := _refused_paths(j[k], depth + 1)
				if why != "":
					return why
	return ""


# After conversion too: a default argument or an inferred value never came through the JSON.
func _refused_values(v, depth: int) -> String:
	if depth > Values.MAX_DEPTH:
		return TOO_DEEP
	match typeof(v):
		TYPE_OBJECT:
			return refused(v, "", "argument") if is_instance_valid(v) else ""
		TYPE_STRING, TYPE_STRING_NAME, TYPE_NODE_PATH:
			return _refused_text(str(v))
		TYPE_ARRAY, TYPE_PACKED_STRING_ARRAY:
			for x in v:
				var t := typeof(x)
				if t == TYPE_BOOL or t == TYPE_INT or t == TYPE_FLOAT:
					continue
				var why := _refused_values(x, depth + 1)
				if why != "":
					return why
		TYPE_DICTIONARY:
			for k in v:
				var why := _refused_values(k, depth + 1)
				if why == "":
					why = _refused_values(v[k], depth + 1)
				if why != "":
					return why
	return ""


# --- targets -------------------------------------------------------------------------------------------

static func _names_file(path: String) -> bool:
	return path.begins_with("res://") or path.begins_with("uid://")


## The file a res:// or uid:// path stands for: a uid:// path as its file's, "" when no file has that id.
static func _file(path: String) -> String:
	if not path.begins_with("uid://"):
		return path
	var id := ResourceUID.text_to_id(path)
	return ResourceUID.get_id_path(id) if ResourceUID.has_id(id) else ""


## Godot keeps a ".." at the start of a res:// path and reads the file it leads to, outside the project: rc loads a
## path only as the engine itself spells a file of the project. After "::" comes the name of a resource built into
## that file, which is no part of the path.
static func _in_project(file: String) -> bool:
	var at := file.find("::")
	if at < 0:
		return Export.plain_res(file)
	var built_in := file.substr(at + 2)
	return Export.plain_res(file.left(at)) and not ("/" in built_in or "\\" in built_in)


## The node a path names, or null. Nothing is loaded for it: a res:// path names no node.
func node(path: String) -> Node:
	var tree := host.get_tree()
	if path == "" or tree == null or _names_file(path) or Engine.has_singleton(path):
		return null
	var found := tree.root.get_node_or_null(NodePath(path))
	if found == null and tree.current_scene and not path.begins_with("/"):
		found = tree.current_scene.get_node_or_null(NodePath(path))
	return found


## The object a path names, or null.
func resolve(path: String) -> Object:
	if path == "" or host.get_tree() == null:
		return null
	if _names_file(path):
		var file := _file(path)
		# (the file, not the uid: verdicts are kept by text, and the file a uid names can change while the game runs)
		if _refused_text(file) == "" and _in_project(file) and Export.in_pack(file) and ResourceLoader.exists(file):
			return load(file)
		return null
	if Engine.has_singleton(path):
		return null if _editor_class(path) else Engine.get_singleton(path)
	var found := node(path)
	if found:
		return found
	return _class_script(path)


func _class_script(name: String) -> Object:
	if _classes.is_empty():
		for c in ProjectSettings.get_global_class_list():
			_classes[str(c.get("class", ""))] = str(c.get("path", ""))
	var script: String = _classes.get(name, "")
	return load(script) if _refused_text(script) == "" and _in_project(script) and Export.in_pack(script) else null


## Why rc loads nothing by a path, "" when it may: one answer for a target and for a path that stands for an object among
## the arguments or as a property's value.
func _refused_file(path: String) -> String:
	var file := _file(path) if _names_file(path) else ""
	var named := _refused_text(path)
	if named == "" and file != "":
		named = _refused_text(file)
	if named != "":
		return named
	return OUTSIDE % path if file != "" and not _in_project(file) else ""


## The object a parameter's or a property value's path names. One rc refuses is kept as a refusal, and a path
## that names nothing as missing: read as null, the call or the write would go ahead without the object and be answered
## as done.
func _object(path: String) -> Object:
	var why := _refused_file(path)
	if why == "":
		var found := resolve(path)
		if found == null and _absent == "":
			_absent = missing(path)
		why = refused(found, "", "argument")
		if why == "":
			return found
	if _unloaded == "":
		_unloaded = why
	return null


func _expected(info: Dictionary, json, current = null) -> Dictionary:
	var type: int = info.get("type", TYPE_NIL)
	var hint: int = info.get("hint", PROPERTY_HINT_NONE)
	var name := str(info.get("class_name", ""))
	var more := {}
	if type == TYPE_INT and typeof(json) == TYPE_STRING and hint != PROPERTY_HINT_ENUM:
		if info.get("usage", 0) & PROPERTY_USAGE_CLASS_IS_ENUM:
			more = _enum(name)
	elif type == TYPE_OBJECT and not ClassDB.class_exists(name):
		more.script = _class_script(name)
	elif hint == PROPERTY_HINT_ARRAY_TYPE:
		more.element = _type_named(info.hint_string)
	if typeof(current) == TYPE_ARRAY and current.is_typed():
		more.element = more.get("element", {}).merged({"type": current.get_typed_builtin(),
			"class_name": current.get_typed_class_name(), "script": current.get_typed_script()}, true)
	return info.merged(more, true)


func _type_named(name: String) -> Dictionary:
	if ClassDB.class_exists(name):
		return {"type": TYPE_OBJECT, "class_name": name}
	for type in range(TYPE_MAX):
		if type_string(type) == name:
			return {"type": type}
	var script = _class_script(name)
	if script is Script:
		return {"type": TYPE_OBJECT, "class_name": script.get_instance_base_type(), "script": script}
	return {"type": TYPE_INT}.merged(_enum(name)) if "." in name else {}


## The engine tells an enum as "Node.ProcessMode", "Enemy.State" (a class_name) or "res://enemy.gd.Phase.State", Phase
## being a class in the script.
func _enum(label: String) -> Dictionary:
	var dot := label.rfind(".")
	if dot < 0:
		return {}
	var owner := label.left(dot)
	var names := {}
	if ClassDB.class_exists(owner):
		for name in ClassDB.class_get_enum_constants(owner, label.substr(dot + 1)):
			names[name] = ClassDB.class_get_integer_constant(owner, name)
	else:
		var file := _names_file(label)
		var end := label.find(".gd.", label.rfind("/")) + 3 if file else label.find(".")
		var at = resolve(label.left(end)) if file else _class_script(label.left(end))
		for part in label.substr(end + 1).split("."):
			if not at is Script or refused(at, "", "argument") != "":
				return {}
			at = at.get_script_constant_map().get(part)
		if typeof(at) == TYPE_DICTIONARY:
			names = at
	if names.is_empty():
		return {}
	var parts := names.keys().map(func(name): return "%s:%d" % [name, names[name]])
	return {"hint": PROPERTY_HINT_ENUM, "hint_string": ",".join(parts)}


func _unusable(json, text: String) -> Array:
	var why := _unloaded if _unloaded != "" else _refused_paths(json, 0)
	return [false, text] if why == "" else [false, why, 403]


static func _given(json, declared: Dictionary) -> String:
	var said := "%s was given" % JSON.stringify(json).left(200)
	var type: Dictionary = declared.get("element", declared)
	if type.get("hint", 0) == PROPERTY_HINT_ENUM:
		said += "; it takes %s" % ", ".join(Values.enum_names(type.hint_string).keys())
	elif Values.typed_dictionary(declared):
		said += "; rc makes no typed dictionary"
	return said


func _target(path: String, op: String) -> Array:
	var unloaded := _refused_file(path)
	if unloaded != "":
		return [null, unloaded, 403]
	if Engine.has_singleton(path) and _editor_class(path):
		return [null, "%s is refused: the editor's classes are out of rc's reach" % path, 403]
	var obj := resolve(path)
	if obj == null:
		return [null, missing(path)]
	var why := refused(obj, "", op)
	return [obj] if why == "" else [null, why, 403]


func handle(verb: String, body) -> Array:
	if typeof(body) != TYPE_DICTIONARY:
		return [false, "rc needs a body"]
	match verb:
		"call":
			return _call(body)
		"property":
			return _property(body)
		"describe":
			return _describe(body)
	return [false, "unknown rc verb %s" % verb]


# --- call -------------------------------------------------------------------------------------------

## What the lists are cached under: instances of one script or class have the same members.
func _type_key(obj: Object):
	var script = obj.get_script()
	return obj if obj is Script else (script if script is Script else obj.get_class())


func method_info(obj: Object, name: String) -> Dictionary:
	var key = _type_key(obj)
	if not _methods.has(key):
		var known := {}
		for m in obj.get_method_list():
			known[m.name] = m
		var script = obj.get_script() if not (obj is Script) else obj
		if script is Script:
			# (a script's own functions come before those of the script it extends)
			var own := {}
			for m in script.get_script_method_list():
				if not own.has(m.name):
					own[m.name] = m
			known.merge(own, true)
		_methods[key] = known
	return _methods[key].get(name, {})


static func _parameter(args: Array, name: String) -> String:
	var found := []
	for a in args:
		if a.name == name:
			return name
		if name.nocasecmp_to(a.name) == 0:
			found.append(a.name)
	return found[0] if found.size() == 1 else ""


func _call(body: Dictionary) -> Array:
	var path := str(body.get("objectPath", ""))
	var target := _target(path, "call")
	if target[0] == null:
		return [false] + target.slice(1)
	var obj: Object = target[0]
	var fname := str(body.get("functionName", ""))
	var why := refused(obj, fname, "call")
	if why != "":
		return [false, why, 403]
	var info := method_info(obj, fname)
	if not obj.has_method(fname) and info.is_empty():
		return [false, "Function: %s does not exist on object: %s" % [fname, path]]
	var params = body.get("parameters", {})
	if params == null:
		params = {}
	if typeof(params) != TYPE_ARRAY and typeof(params) != TYPE_DICTIONARY:
		return [false, "%s on %s: parameters must be a list, or an object by parameter name" % [fname, path]]
	var args: Array = info.get("args", [])
	var defaults: Array = info.get("default_args", [])
	var first_default := args.size() - defaults.size()
	var flags: int = info.get("flags", 0)
	# callv logs an engine error for a call it can't make and answers null, which would read as a call made.
	if obj is Script and not info.is_empty() and not flags & METHOD_FLAG_STATIC:
		return [false, "%s on %s: %s is not static: call it on an instance" % [fname, path, fname]]
	var argv := []
	Values.unread = false
	_unloaded = ""
	_absent = ""
	if typeof(params) == TYPE_ARRAY:
		if not info.is_empty() and params.size() < first_default:
			return [false, "%s on %s: missing parameter %s" % [fname, path, args[params.size()].name]]
		if not info.is_empty() and params.size() > args.size() and not flags & METHOD_FLAG_VARARG:
			return [false, "%s on %s: takes at most %d parameters, %d given" % [fname, path, args.size(), params.size()]]
		for i in params.size():
			var a: Dictionary = args[i] if i < args.size() else {}
			var declared := _expected(a, params[i])
			argv.append(Values.from_json(params[i], a.get("type", TYPE_NIL), null, declared, _object))
			if Values.unread:
				return _unusable(params, UNREAD % [fname, path, "parameter %s" % a.get("name", i), Values.type_label(a),
					_given(params[i], declared)])
		# The defaults callv would fill in, here: what is checked is what is called with.
		for i in range(params.size(), args.size()):
			argv.append(defaults[i - first_default])
	else:
		var given := {}
		var rest := []
		for k in params:
			var name := _parameter(args, k)
			if name == "" or given.has(name) or name != k and params.has(name):
				rest.append(k)
			else:
				given[name] = params[k]
		if not rest.is_empty() and not info.is_empty() and not flags & METHOD_FLAG_VARARG:
			return _unusable(params, "%s on %s: unknown argument(s) %s; it takes %s" % [fname, path, ", ".join(rest),
				", ".join(args.map(func(a): return a.name)) if not args.is_empty() else "none"])
		for i in args.size():
			var a: Dictionary = args[i]
			if given.has(a.name):
				var declared := _expected(a, given[a.name])
				argv.append(Values.from_json(given[a.name], a.get("type", TYPE_NIL), null, declared, _object))
				if Values.unread:
					return _unusable(params, UNREAD % [fname, path, "parameter %s" % a.name, Values.type_label(a),
						_given(given[a.name], declared)])
			elif i >= first_default:
				argv.append(defaults[i - first_default])
			else:
				return [false, "%s on %s: missing parameter %s" % [fname, path, a.name]]
		if flags & METHOD_FLAG_VARARG:
			for k in rest:
				argv.append(Values.infer(params[k]))
				if Values.unread:
					return _unusable(params, UNREAD % [fname, path, "parameter %s" % k, "Variant", _given(params[k], {})])
	for i in mini(args.size(), argv.size()):
		var a: Dictionary = args[i]
		if argv[i] == null and a.type != TYPE_NIL and a.type != TYPE_OBJECT:
			return _unusable(params, "%s on %s: parameter %s must be given: rc can't read its default" % [fname, path, a.name])
		if a.hint == PROPERTY_HINT_ARRAY_TYPE and not argv[i].is_typed():
			argv[i] = Values.typed_array(argv[i], _type_named(a.hint_string))
			if not argv[i].is_typed():
				return _unusable(params, "%s on %s: rc can't make the %s that parameter %s takes" % [fname, path, Values.type_label(a), a.name])
	why = _unloaded if _unloaded != "" else refused_arguments(params, argv)
	if why != "":
		return [false, why, 403]
	if _absent != "":
		return [false, "%s on %s: %s" % [fname, path, _absent]]
	var ret = obj.callv(fname, argv)
	return [true, {"ReturnValue": Values.to_json(ret)}]


# --- property ---------------------------------------------------------------------------------------

func property_info(obj: Object, name: String) -> Dictionary:
	var key = _type_key(obj)
	if not _properties.has(key):
		var known := {}
		for p in obj.get_property_list():
			if not known.has(p.name):
				known[p.name] = p
		_properties[key] = known
	var info: Dictionary = _properties[key].get(name, {})
	if info.is_empty() and name in obj:
		# (a property of this instance alone: _get_property_list can differ between instances)
		for p in obj.get_property_list():
			if p.name == name:
				return p
	return info


func script_constants(obj: Object) -> Dictionary:
	var script = obj if obj is Script else obj.get_script()
	if script is Script:
		return script.get_script_constant_map()
	return {}


func _readable(p: Dictionary) -> bool:
	var usage: int = p.get("usage", 0)
	if usage & (PROPERTY_USAGE_CATEGORY | PROPERTY_USAGE_GROUP | PROPERTY_USAGE_SUBGROUP):
		return false
	return usage & (PROPERTY_USAGE_EDITOR | PROPERTY_USAGE_STORAGE | PROPERTY_USAGE_SCRIPT_VARIABLE) != 0


func _refused_path(obj: Object, name: String, write: bool) -> String:
	name = name.trim_prefix(":").trim_suffix(":")  # (a NodePath drops both: ":script" and "script:" are script)
	if ":" not in name:
		return refused(obj, name, "write" if write else "read")
	var parts := name.split(":")
	var owner = obj
	# get_indexed and set_indexed step through dictionaries and arrays as well as objects: so does this.
	for i in parts.size():
		var last := i == parts.size() - 1
		match typeof(owner):
			TYPE_OBJECT:
				if not is_instance_valid(owner):
					return ""
				var why := refused(owner, parts[i], "write" if write and last else "read")
				if why != "" or last:
					return why
				var next = owner.get(parts[i])
				# (set_indexed writes every part back: a change inside a value is a write of the property that holds it)
				if write and typeof(next) != TYPE_OBJECT:
					why = refused(owner, parts[i], "write")
					if why != "":
						return why
				owner = next
			TYPE_DICTIONARY:
				owner = owner.get(parts[i], owner.get(StringName(parts[i])))
			TYPE_ARRAY:
				var at := int(parts[i]) if parts[i].is_valid_int() else -1
				owner = owner[at] if at >= 0 and at < owner.size() else null
			_:
				return ""
	return ""


func _property(body: Dictionary) -> Array:
	var path := str(body.get("objectPath", ""))
	var target := _target(path, "read")
	if target[0] == null:
		return [false] + target.slice(1)
	var obj: Object = target[0]
	var name := str(body.get("propertyName", ""))
	var new_value = body.get("propertyValue", null)
	var write: bool = typeof(new_value) == TYPE_DICTIONARY or str(body.get("access", "")).begins_with("WRITE")
	if name == "":
		if write:
			return [false, "A write needs propertyName"]
		var all := {}
		for p in obj.get_property_list():
			if _readable(p) and not all.has(p.name) and refused(obj, p.name, "read") == "":
				all[p.name] = Values.prop_to_json(obj.get(p.name), p)
		var consts := script_constants(obj)
		for k in consts:
			if not all.has(k) and refused(obj, k, "read") == "":
				all[k] = Values.to_json(consts[k])
		return [true, all]
	# A plain read of an ordinary object was settled by _target; only scripts, singletons and paths have more to ask.
	var why := ""
	if write or ":" in name or obj is Script or _singletons.has(obj.get_instance_id()):
		why = _refused_path(obj, name, write)
	if why != "":
		return [false, why, 403]
	var base := name.get_slice(":", 0)
	var info := property_info(obj, base)
	var consts := script_constants(obj)
	if info.is_empty() and not (base in obj):
		if consts.has(base) and not write:
			return [true, {name: Values.to_json(consts[base])}]
		return [false, "Property %s does not exist on object %s" % [name, path]]
	if write:
		if typeof(new_value) != TYPE_DICTIONARY:
			return [false, "No value given for %s" % name]
		var value = null
		if new_value.has(name):
			value = new_value[name]
		elif new_value.size() == 1:
			value = new_value.values()[0]
		else:
			return [false, "No value given for %s" % name]
		var current = obj.get_indexed(NodePath(name)) if ":" in name else obj.get(name)
		var type: int = TYPE_NIL if ":" in name else info.get("type", TYPE_NIL)
		Values.unread = false
		_unloaded = ""
		_absent = ""
		var declared := _expected({} if ":" in name else info, value, current)
		var v = Values.from_json(value, type, current, declared, _object)
		if Values.unread:
			return _unusable(value, UNREAD % [name, path, "the value", Values.type_label(info) if type == TYPE_OBJECT
				else type_string(typeof(current) if type == TYPE_NIL else type), _given(value, declared)])
		why = _unloaded if _unloaded != "" else refused_arguments(value, v)
		if why != "":
			return [false, why, 403]
		if _absent != "":
			return [false, _absent]
		if ":" in name:
			obj.set_indexed(NodePath(name), v)
		else:
			obj.set(name, v)
		return [true, {}]
	if ":" in name:
		return [true, {name: Values.to_json(obj.get_indexed(NodePath(name)))}]
	return [true, {name: Values.prop_to_json(obj.get(name), info)}]


# --- describe ---------------------------------------------------------------------------------------

func class_label(obj: Object) -> String:
	var script = obj.get_script()
	if script is Script:
		var g := str(script.get_global_name())
		if g != "":
			return "%s (%s)" % [g, obj.get_class()]
		if script.resource_path != "":
			return "%s (%s)" % [script.resource_path, obj.get_class()]
	return obj.get_class()


func _describe(body: Dictionary) -> Array:
	var path := str(body.get("objectPath", ""))
	var target := _target(path, "read")
	if target[0] == null:
		return [false] + target.slice(1)
	var obj: Object = target[0]
	var props := []
	var seen := {}
	var script = obj if obj is Script else obj.get_script()
	if script is Script:
		for p in script.get_script_property_list():
			if _readable(p) and not seen.has(p.name):
				seen[p.name] = true
				props.append({"Name": p.name, "Description": "script variable", "Type": Values.type_label(p)})
		var consts: Dictionary = script.get_script_constant_map()
		for k in consts:
			if not seen.has(k) and typeof(consts[k]) != TYPE_OBJECT:
				seen[k] = true
				props.append({"Name": k, "Description": "script constant (read only) = %s" % str(consts[k]), "Type": type_string(typeof(consts[k]))})
	for p in obj.get_property_list():
		if _readable(p) and not seen.has(p.name) and refused(obj, p.name, "read") == "":
			seen[p.name] = true
			props.append({"Name": p.name, "Description": "", "Type": Values.type_label(p)})
	var funcs := []
	var fseen := {}
	if script is Script:
		for m in script.get_script_method_list():
			if fseen.has(m.name):
				continue
			fseen[m.name] = true
			funcs.append(_function(m, "script function"))
	for m in obj.get_method_list():
		if fseen.has(m.name) or str(m.name).begins_with("_") or refused(obj, m.name, "call") != "":
			continue
		fseen[m.name] = true
		funcs.append(_function(m, ""))
	var name := ""
	if obj is Node:
		name = str(obj.name)
	elif obj is Resource:
		name = obj.resource_path.get_file() if obj.resource_path != "" else obj.resource_name
	else:
		name = obj.get_class()
	return [true, {"Name": name, "Class": class_label(obj), "Properties": props, "Functions": funcs}]


func _function(m: Dictionary, description: String) -> Dictionary:
	var arguments := []
	for a in m.get("args", []):
		arguments.append({"Name": a.name, "Type": Values.type_label(a)})
	var ret: Dictionary = m.get("return", {})
	var out := {"Name": m.name, "Description": description, "Arguments": arguments}
	if not ret.is_empty() and (ret.get("type", TYPE_NIL) != TYPE_NIL or ret.get("usage", 0) & PROPERTY_USAGE_NIL_IS_VARIANT):
		out["Returns"] = Values.type_label(ret)
	return out
