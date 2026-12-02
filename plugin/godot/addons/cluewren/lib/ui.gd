# Modified by Crane Valley: the controls with text are tracked through the tree's signals, for the HUD detector, and the
# tree walks reuse one stack.
## The screen's texts (`screen`) and its interactive controls (`ui`, `ui_act`).
##
## Keys and ids are "<Owner>.<Name>": Owner is the root of the scene the control was saved in (its `owner`), else
## the nearest scene instance above it, else "Screen" (controls built in code); repeated keys get "#2", "#3".
## A text or control counts when it is visible in the tree, on the viewport and not fully transparent.
## ui_act acts as the player's mouse does: a click is a mouse press and release pushed into the viewport at the
## control's middle (so an overlay that stops the mouse stops it too); when that doesn't press it (nothing took the
## click), the control's `pressed` signal is emitted instead and the answer says "via": "signal".
extends RefCounted

var host: Node
var _last := {}  # id -> Control, from the latest listing
var _stack: Array[Node] = []
var tracked := {}  # Control -> true: the ones that can hold text


func _init(owner_node: Node) -> void:
	host = owner_node


## Keep `tracked` as the tree changes, so a check several times a second needn't walk the tree.
func track() -> void:
	var tree := host.get_tree()
	tree.node_added.connect(_on_node_added)
	tree.node_removed.connect(_on_node_removed)
	_stack.clear()
	_stack.append(tree.root)
	while _stack.size() > 0:
		var n: Node = _stack.pop_back()
		for i in n.get_child_count():
			_stack.append(n.get_child(i))
		_on_node_added(n)


func _on_node_added(n: Node) -> void:
	if n is Label or n is RichTextLabel or n is Button or n is LineEdit or n is TextEdit:
		tracked[n] = true


func _on_node_removed(n: Node) -> void:
	tracked.erase(n)


func key_of(c: Control) -> String:
	return _owner_name(c) + "." + str(c.name)


## The UI a control belongs to: its nearest CanvasLayer, scene instance root or owner (the root of the scene it was
## saved in), as a player tells "the HUD" from "the menu".
func _owner_name(n: Node) -> String:
	var x := n.get_parent()
	while x and x != host.get_tree().root:
		if x is CanvasLayer or x.scene_file_path != "" or x == n.owner:
			return str(x.name)
		x = x.get_parent()
	return "Screen"


func on_screen(c: Control) -> bool:
	if not c.is_visible_in_tree():
		return false
	var a := 1.0
	var x: Node = c
	while x:
		if x is CanvasItem:
			a *= x.modulate.a
			if x == c:
				a *= x.self_modulate.a
		x = x.get_parent()
	if a <= 0.01:
		return false
	var vp := c.get_viewport()
	var rect := Rect2(c.get_global_transform_with_canvas().origin, c.size * c.get_global_transform_with_canvas().get_scale())
	return vp.get_visible_rect().intersects(rect, true) or c.size == Vector2.ZERO


func _controls() -> Array:
	var out := []
	_stack.clear()
	_stack.append(host.get_tree().root)
	while _stack.size() > 0:
		var n: Node = _stack.pop_back()
		if n == host:
			continue
		if n is CanvasItem and not n.visible:
			continue
		if n is CanvasLayer and not n.visible:
			continue
		for i in range(n.get_child_count() - 1, -1, -1):
			_stack.append(n.get_child(i))
		if n is Control and on_screen(n):
			out.append(n)
	return out


static func text_of(c: Control) -> String:
	if c is Label:
		return c.text
	if c is RichTextLabel:
		return c.get_parsed_text()
	if c is Button:
		return c.text
	if c is LineEdit:
		return c.text if c.text != "" else ""
	if c is TextEdit:
		return c.text
	return ""


func _keyed(nodes: Array) -> Array:
	var counts := {}
	var out := []
	for n in nodes:
		var base := _owner_name(n) + "." + str(n.name)
		counts[base] = counts.get(base, 0) + 1
		var key := base if counts[base] == 1 else "%s#%d" % [base, counts[base]]
		out.append([key, n])
	return out


func screen(args: Dictionary) -> Dictionary:
	var texts := {}
	var with_text := []
	for c in _controls():
		if text_of(c).strip_edges() != "":
			with_text.append(c)
	for kn in _keyed(with_text):
		texts[kn[0]] = text_of(kn[1])
	var out := {"texts": texts}
	if args.get("ui", false):
		out.ui = list()
	return out


static func kind_of(c: Control) -> String:
	if c is OptionButton:
		return "combo"
	if c is CheckBox or c is CheckButton:
		return "checkbox"
	if c is BaseButton:
		return "checkbox" if c.toggle_mode and not (c is MenuButton) else "button"
	if c is Slider or c is SpinBox:
		return "slider"
	if c is LineEdit or c is TextEdit:
		return "text_input"
	return ""


func list() -> Array:
	var interactive := []
	for c in _controls():
		if kind_of(c) != "":
			interactive.append(c)
	_last.clear()
	var out := []
	for kn in _keyed(interactive):
		var c: Control = kn[1]
		var kind := kind_of(c)
		_last[kn[0]] = c
		var label := text_of(c)
		if label == "" and c is BaseButton:
			label = c.tooltip_text
		if label == "":
			for l in c.find_children("*", "Label", true, false):
				label = l.text
				break
		var enabled := true
		if c is BaseButton:
			enabled = not c.disabled
		elif c is LineEdit:
			enabled = c.editable
		elif c is TextEdit:
			enabled = c.editable
		elif c is Range:
			enabled = c.editable if "editable" in c else true
		var center := c.get_global_transform_with_canvas() * (c.size / 2.0)
		var item := {"id": kn[0], "kind": kind, "name": str(c.name), "owner": _owner_name(c), "label": label,
			"enabled": enabled, "path": str(c.get_path()), "class": c.get_class(), "screen": {"x": roundf(center.x), "y": roundf(center.y)}}
		if kind == "checkbox":
			item.checked = c.button_pressed
		if c is OptionButton:
			var options := []
			for i in c.item_count:
				options.append(c.get_item_text(i))
			item.options = options
			item.selected = c.get_item_text(c.selected) if c.selected >= 0 else ""
		if c is Range:
			item.value = c.value
			item.min = c.min_value
			item.max = c.max_value
		if c is LineEdit and c.placeholder_text != "":
			item.placeholder = c.placeholder_text
		out.append(item)
	return out


func _find(id: String) -> Control:
	if id.begins_with("/"):
		var n := host.get_tree().root.get_node_or_null(NodePath(id))
		return n if n is Control else null
	if not _last.has(id) or not is_instance_valid(_last[id]):
		list()
	var c = _last.get(id, null)
	return c if is_instance_valid(c) else null


func _push_mouse(c: Control, button: int, double := false) -> void:
	var vp := c.get_viewport()
	var pos := c.get_global_transform_with_canvas() * (c.size / 2.0)
	_push_motion(vp, pos, pos, 0)
	for pressed in [true, false]:
		_push_button(vp, button, pos, pressed, double and pressed)


func _push_motion(vp: Viewport, from: Vector2, to: Vector2, mask: int) -> void:
	var motion := InputEventMouseMotion.new()
	motion.position = to
	motion.global_position = to
	motion.relative = to - from
	motion.button_mask = mask
	vp.push_input(motion, true)


func _push_button(vp: Viewport, button: int, pos: Vector2, pressed: bool, double := false, canceled := false) -> void:
	var ev := InputEventMouseButton.new()
	ev.button_index = button
	ev.pressed = pressed
	ev.canceled = canceled
	ev.double_click = double
	ev.position = pos
	ev.global_position = pos
	ev.button_mask = (1 << (button - 1)) if pressed else 0
	vp.push_input(ev, true)


const OFF_VIEWPORT := Vector2(-1.0e6, -1.0e6)


## Why ui_act can't drag from or onto a control in this viewport, "" when it can. Every event goes into the game's window,
## as the system's own do, so a control is reached only through what the window passes the mouse on to: an embedded
## Window, or a SubViewport shown by a SubViewportContainer. Godot 4.3 takes the drop target of a drag in a SubViewport
## from the system pointer (4.4 and later from the pointer the window was given).
static func _unreached(vp: Viewport) -> String:
	var root := vp.get_tree().root
	while vp != root:
		if vp is Window:
			if not vp.is_embedded():
				return "it is in a window of its own"
		elif vp is SubViewport:
			if not vp.get_parent() is SubViewportContainer:
				return "it is in a SubViewport no SubViewportContainer shows (drawn as a texture)"
			if Engine.get_version_info().minor < 4:
				return "it is in a SubViewport, whose drops Godot 4.3 takes from the system pointer"
		else:
			return "it is in a viewport the game's window doesn't pass the mouse to"
		vp = vp.get_parent().get_viewport()
	return ""


## A point of a control in the game's window, where the events go.
static func _in_window(c: Control, local: Vector2) -> Vector2:
	var root := c.get_tree().root
	return root.get_screen_transform().affine_inverse() * (c.get_viewport().get_screen_transform()
		* (c.get_global_transform_with_canvas() * local))


## Whether a press at `at` (in the control's own frame) starts a drag: the engine asks the control under the pointer,
## then its parents up to one that stops the mouse. Drag forwarding (set_drag_forwarding) can't be read back, so a
## control that only forwards is not seen.
static func _drags(under: Control, at_global: Vector2) -> bool:
	var x: CanvasItem = under
	while x:
		if x is Control:
			if x.has_method("_get_drag_data") or _native_drag(x, x.get_global_transform_with_canvas().affine_inverse() * at_global):
				return true
			if x.mouse_filter == Control.MOUSE_FILTER_STOP:
				return false
		if x.top_level:
			return false
		x = x.get_parent_item()
	return false


## The engine's own drag sources, which has_method doesn't see: in Godot 4.3 to 4.7 these override get_drag_data with data
## of their own, and start a drag only from a press on what they would drag. A RichTextLabel can't be asked what text is
## under a point, and a LineEdit only whether all of its text is selected; neither is pressed on a guess.
static func _native_drag(x: Control, at: Vector2) -> bool:
	if x is LineEdit:
		return x.drag_and_drop_selection_enabled and x.has_selection() and x.get_selection_from_column() == 0 			and x.get_selection_to_column() == x.text.length()
	if x is TextEdit:
		if not (x.drag_and_drop_selection_enabled and x.has_selection()):
			return false
		var spot: Vector2i = x.get_line_column_at_pos(Vector2i(at), false)
		var from := Vector2i(x.get_selection_from_column(), x.get_selection_from_line())
		var upto := Vector2i(x.get_selection_to_column(), x.get_selection_to_line())
		return spot.x >= 0 and (spot.y > from.y or spot.y == from.y and spot.x >= from.x) 			and (spot.y < upto.y or spot.y == upto.y and spot.x <= upto.x)
	if x is TabBar:
		return x.drag_to_rearrange_enabled and x.get_tab_idx_at_point(at) >= 0
	return false


## A drag as the mouse makes one, every step through the game's window: _get_drag_data runs inside a drag (where
## set_drag_preview is allowed), and the engine finds the target under the pointer, drops on it and tells the source
## whether the drop was taken. What rc doesn't support is answered before any press; what gets in the way after it is
## answered with the press let go and no drag left behind.
func _drag(c: Control, to: Control, id: String, to_id: String) -> Array:
	var root := c.get_tree().root
	# Without embedded subwindows the engine finds the drop target under the system pointer, not the one it is given.
	if not root.gui_embed_subwindows:
		return [false, "%s can't be dragged: drag needs the game's window to embed subwindows (the project setting display/window/subwindows/embed_subwindows)" % id]
	for end in [[c, id], [to, to_id]]:
		var why := _unreached(end[0].get_viewport())
		if why != "":
			return [false, "ui_act can't drag from or onto %s: %s" % [end[1], why]]
	var vp := c.get_viewport()
	var middle := c.size / 2.0
	var at := _in_window(c, middle)
	_push_motion(root, at, at, 0)
	var under := vp.gui_get_hovered_control()
	if under == null:
		return [false, "no control takes the pointer at the middle of %s (off the window, or it ignores the mouse)" % id]
	if under != c and not c.is_ancestor_of(under):
		return [false, "%s is covered by %s at its middle" % [id, str(under.get_path())]]
	if not _drags(under, c.get_global_transform_with_canvas() * middle):
		return [false, "%s can't be dragged" % id]
	var corners := [Vector2.ZERO, Vector2(c.size.x, 0), c.size, Vector2(0, c.size.y)].map(func(p): return _in_window(c, p))
	var right: float = corners.reduce(func(m, p): return maxf(m, p.x), -INF)
	var scale := (_in_window(c, middle + Vector2(1, 0)) - at).length()
	# Past the drag threshold and off the control: a press that starts no drag is not let go on it as a click.
	var threshold := float(ProjectSettings.get_setting("gui/common/drag_threshold", 10))
	var pointer := Vector2(maxf(right + 1.0, at.x + (threshold + 1.0) * maxf(scale, 1.0)), at.y)
	_push_button(root, MOUSE_BUTTON_LEFT, at, true)
	_push_motion(root, at, pointer, MOUSE_BUTTON_MASK_LEFT)
	var why := ""
	var released := false
	if not vp.gui_is_dragging():
		why = "%s can't be dragged" % id
	elif not is_instance_valid(to):
		why = "no element %s on screen to drop on" % to_id
	else:
		var onto := _in_window(to, to.size / 2.0)
		_push_motion(root, pointer, onto, MOUSE_BUTTON_MASK_LEFT)
		pointer = onto
		var over := to.get_viewport().gui_get_hovered_control()
		if over == null:
			why = "no control takes the pointer at the middle of %s (off the window, or it ignores the mouse)" % to_id
		elif over != to and not to.is_ancestor_of(over):
			why = "%s is covered by %s at its middle, where the drop would go" % [to_id, str(over.get_path())]
		else:
			_push_button(root, MOUSE_BUTTON_LEFT, onto, false)
			released = true
			if not vp.gui_is_drag_successful():
				why = "%s didn't take the drop" % to_id
	if vp.gui_is_dragging() and vp.has_method("gui_cancel_drag"):
		# By name, behind has_method: Godot 4.3 has no such method.
		vp.call("gui_cancel_drag")
	if not released:
		if vp.gui_is_dragging():
			# An engine without gui_cancel_drag (4.3): let go off the window, where there is nothing to drop on.
			_push_motion(root, pointer, OFF_VIEWPORT, MOUSE_BUTTON_MASK_LEFT)
			pointer = OFF_VIEWPORT
		# Canceled, and off the control pressed: it isn't taken as a click.
		_push_button(root, MOUSE_BUTTON_LEFT, pointer, false, false, true)
	return [true, {}] if why == "" else [false, why]


func act(args: Dictionary) -> Array:
	var id := str(args.get("id", ""))
	var action := str(args.get("action", "click"))
	var c := _find(id)
	if c == null:
		return [false, "no element %s on screen" % id]
	if c is BaseButton and c.disabled:
		return [false, "%s is disabled" % id]
	match action:
		"click":
			if c is OptionButton:
				var option = args.get("option", null)
				var idx := -1
				if option == null:
					idx = (c.selected + 1) % maxi(c.item_count, 1)
				else:
					for i in c.item_count:
						if c.get_item_text(i) == str(option):
							idx = i
					if idx < 0:
						return [false, "%s has no option %s" % [id, str(option)]]
				c.select(idx)
				c.item_selected.emit(idx)
				return [true, {"via": "select"}]
			if c is BaseButton:
				var state := {"pressed": false, "toggled": false}
				var on_pressed := func(): state.pressed = true
				var on_toggled := func(_on): state.toggled = true
				c.pressed.connect(on_pressed)
				c.toggled.connect(on_toggled)
				_push_mouse(c, MOUSE_BUTTON_LEFT)
				if c.pressed.is_connected(on_pressed):
					c.pressed.disconnect(on_pressed)
				if c.toggled.is_connected(on_toggled):
					c.toggled.disconnect(on_toggled)
				if state.pressed or state.toggled:
					return [true, {"via": "mouse"}]
				if not is_instance_valid(c):
					return [true, {"via": "mouse"}]
				if c.toggle_mode:
					c.button_pressed = not c.button_pressed
				c.pressed.emit()
				return [true, {"via": "signal"}]
			_push_mouse(c, MOUSE_BUTTON_LEFT)
			return [true, {"via": "mouse"}]
		"right_click":
			_push_mouse(c, MOUSE_BUTTON_RIGHT)
			return [true, {"via": "mouse"}]
		"double_click":
			_push_mouse(c, MOUSE_BUTTON_LEFT, true)
			return [true, {"via": "mouse"}]
		"set":
			if c is Range:
				var value = args.get("value", c.value)
				if typeof(value) != TYPE_INT and typeof(value) != TYPE_FLOAT:
					return [false, "%s takes a number" % id]
				c.value = float(value)
				return [true, {}]
			if c is LineEdit:
				var text := str(args.get("text", args.get("value", "")))
				c.text = text
				c.text_changed.emit(text)
				c.text_submitted.emit(text)
				return [true, {}]
			if c is TextEdit:
				c.text = str(args.get("text", args.get("value", "")))
				c.text_changed.emit()
				return [true, {}]
			if c is BaseButton and c.toggle_mode:
				var on = args.get("value", true)
				if typeof(on) != TYPE_BOOL:
					return [false, "%s takes true or false" % id]
				if c.button_pressed != on:
					c.button_pressed = on
				return [true, {}]
			return [false, "%s takes no value" % id]
		"drag":
			var to := _find(str(args.get("to", "")))
			if to == null:
				return [false, "no element %s on screen to drop on" % str(args.get("to", ""))]
			return _drag(c, to, id, str(args.get("to", "")))
	return [false, "unknown action %s" % action]
