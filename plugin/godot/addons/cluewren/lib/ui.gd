# Modified by Crane Valley: the controls with text are tracked through the tree's signals, for the HUD detector, and the
# tree walks reuse one stack.
## The screen's texts (`screen`) and its interactive controls (`ui`, `ui_act`).
##
## Keys and ids are "<Owner>.<Name>": Owner is the root of the scene the control was saved in (its `owner`), else
## the nearest scene instance above it, else "Screen" (controls built in code); repeated keys get "#2", "#3".
## A text or control counts when it is visible in the tree, on the viewport and not fully transparent.
## ui_act acts as the player's mouse does: a click is a mouse press and release pushed into the viewport at the
## control's middle, once it is scrolled to and nothing covers it there; when that doesn't press it (nothing took the
## click), the control's `pressed` signal is emitted instead and the answer says "via": "signal".
extends RefCounted

const Keys = preload("keys.gd")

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
		_stack.append_array(_children(n))
		_on_node_added(n)


## The children a player's screen shows of a node. A script sees no internal children, and a stock dialog (AcceptDialog,
## ConfirmationDialog) keeps its text and buttons in them; other controls keep only their own chrome there (scroll bars,
## a SpinBox's field, a TabContainer's tab bar), which stays out of the listing.
static func _children(n: Node) -> Array[Node]:
	return n.get_children(n is AcceptDialog)


func _on_node_added(n: Node) -> void:
	if n is Label or n is RichTextLabel or n is Button or n is LineEdit or n is TextEdit:
		tracked[n] = true


func _on_node_removed(n: Node) -> void:
	tracked.erase(n)


func key_of(c: Control) -> String:
	return _owner_name(c) + "." + _name_of(c)


## A control's name in its id. The engine names a dialog's own parts "@Button@123" and the like, which change from run to
## run: they are named OK, Cancel, Text, or by their text.
static func _name_of(n: Node) -> String:
	var name := str(n.name)
	if not name.begins_with("@"):
		return name
	var d := n.get_parent()
	while d and not d is AcceptDialog:
		d = d.get_parent()
	if d == null:
		return name
	if n == d.get_ok_button():
		return "OK"
	if d is ConfirmationDialog and n == d.get_cancel_button():
		return "Cancel"
	if n == d.get_label():
		return "Text"
	return n.text if n is Button and n.text != "" else name


## The UI a control belongs to: its nearest CanvasLayer, scene instance root or owner (the root of the scene it was
## saved in), as a player tells "the HUD" from "the menu".
func _owner_name(n: Node) -> String:
	var x := n.get_parent()
	while x and x != host.get_tree().root:
		# (a dialog's own parts have no owner: they belong to the dialog)
		if x is CanvasLayer or x.scene_file_path != "" or x == n.owner or (x is AcceptDialog and n.owner == null):
			return str(x.name)
		x = x.get_parent()
	return "Screen"


## Whether ui_act counts a control as on screen, for the listing, for an id used later and for the HUD detector alike:
## drawn as the engine draws it, not fully transparent, and on its viewport.
func on_screen(c: Control) -> bool:
	if not _drawn(c) or _alpha(c) <= 0.01:
		return false
	var vp := c.get_viewport()
	var rect := Rect2(c.get_global_transform_with_canvas().origin, c.size * c.get_global_transform_with_canvas().get_scale())
	return vp.get_visible_rect().intersects(rect, true) or c.size == Vector2.ZERO


## The engine's own visibility (CanvasItem in 4.3 and 4.7): it follows CanvasItem parents and stops at a CanvasLayer
## (that layer's own visible), at a Window (its own) and at any other node. It also stops at a SubViewport, whose controls
## a player sees only through the SubViewportContainer that shows it, so that container is asked as well.
static func _drawn(c: CanvasItem) -> bool:
	if not c.is_visible_in_tree():
		return false
	var vp := c.get_viewport()
	# A hidden Window draws nothing, though a CanvasLayer in it reports its controls visible.
	if vp is Window:
		return vp.visible
	# A SubViewport no container shows is drawn as a texture, where the screen's pointer doesn't reach it.
	return vp is SubViewport and vp.get_parent() is SubViewportContainer and _drawn(vp.get_parent())


## Modulate along the chain the engine draws a CanvasItem in: its CanvasItem parents, up to a top_level item, a
## CanvasLayer or any other node, and through the SubViewportContainer that shows a SubViewport.
static func _alpha(c: CanvasItem) -> float:
	var a := c.self_modulate.a
	var x: CanvasItem = c
	while true:
		a *= x.modulate.a
		if x.top_level or not x.get_parent() is CanvasItem:
			break
		x = x.get_parent()
	var vp := c.get_viewport()
	if vp is SubViewport and vp.get_parent() is SubViewportContainer:
		a *= _alpha(vp.get_parent())
	return a


func _shown(c) -> bool:
	return is_instance_valid(c) and c is Control and c.is_inside_tree() and not host.is_ancestor_of(c) and on_screen(c)


## On screen, or in a list on screen that scrolls to it.
func _reachable(c) -> bool:
	if _shown(c):
		return true
	if not (is_instance_valid(c) and c is Control and c.is_inside_tree() and not host.is_ancestor_of(c) and _drawn(c) and _alpha(c) > 0.01):
		return false
	var box: Node = c.get_parent()
	while box is Control and not box is ScrollContainer:
		box = box.get_parent()
	return box is ScrollContainer and _reachable(box)


func _controls() -> Array:
	var out := []
	_stack.clear()
	_stack.append(host.get_tree().root)
	while _stack.size() > 0:
		var n: Node = _stack.pop_back()
		if n == host:
			continue
		var children := _children(n)
		children.reverse()
		_stack.append_array(children)
		if n is Control and _shown(n):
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
		var base := _owner_name(n) + "." + _name_of(n)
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
		var item := {"id": kn[0], "kind": kind, "name": _name_of(c), "owner": _owner_name(c), "label": label,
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


## The control an id names on screen now, or in a list that scrolls to it. The latest listing's control is taken only while
## it is still in the tree and there; else the screen is listed again, so a control hidden or taken out since then is not acted on in its place
## and one rebuilt under the same id is found.
func _find(id: String) -> Control:
	if id.begins_with("/"):
		var n := host.get_tree().root.get_node_or_null(NodePath(id))
		return n if _reachable(n) else null
	if not _reachable(_last.get(id)):
		list()
	var c = _last.get(id)
	return c if _reachable(c) else null


func _push_mouse(c: Control, button: int, double := false) -> void:
	var vp := c.get_viewport()
	var pos := c.get_global_transform_with_canvas() * (c.size / 2.0)
	_push_motion(vp, pos, pos, Input.get_mouse_button_mask())
	for pressed in [true, false]:
		_push_button(vp, button, pos, pressed, double and pressed)


func _push_motion(vp: Viewport, from: Vector2, to: Vector2, mask: int) -> void:
	var motion := InputEventMouseMotion.new()
	motion.position = to
	motion.global_position = to
	motion.relative = to - from
	motion.button_mask = mask
	Keys.set_modifiers(motion)
	vp.push_input(motion, true)


func _push_button(vp: Viewport, button: int, pos: Vector2, pressed: bool, double := false, canceled := false) -> void:
	var ev := InputEventMouseButton.new()
	ev.button_index = button
	ev.pressed = pressed
	ev.canceled = canceled
	ev.double_click = double
	ev.position = pos
	ev.global_position = pos
	var held: int = Input.get_mouse_button_mask()
	var bit: int = 1 << (button - 1)
	ev.button_mask = held | bit if pressed else held & ~bit
	Keys.set_modifiers(ev)
	vp.push_input(ev, true)


const OFF_VIEWPORT := Vector2(-1.0e6, -1.0e6)


## From Godot 4.4 the engine takes the drop target of a drag in a SubViewport from the pointer the window is given (and
## has gui_cancel_drag); before, from the system pointer.
static func _since_4_4() -> bool:
	var v := Engine.get_version_info()
	return v.major > 4 or (v.major == 4 and v.minor >= 4)


## Why ui_act can't drag from or onto a control in this viewport, "" when it can. Every event goes into the game's window,
## as the system's own do, so a control is reached only through what the window passes the mouse on to: an embedded
## Window (fed by the nearest viewport above it that embeds subwindows, not by its node parent's), or a SubViewport
## shown by a SubViewportContainer.
static func _unreached(vp: Viewport, root: Window) -> String:
	while vp != root:
		if vp is Window:
			if not vp.is_embedded():
				return "it is in a window of its own"
			var embedder := _embedder(vp)
			# The engine tells a drag's begin and end to nothing under a SubViewport no container shows.
			var n := vp.get_parent()
			while n != embedder:
				if n is SubViewport and not n.get_parent() is SubViewportContainer:
					return "it is in a Window under a SubViewport drawn as a texture, which the engine doesn't tell of a drag's end"
				n = n.get_parent()
			vp = embedder
			continue
		if not vp is SubViewport:
			return "it is in a viewport the game's window doesn't pass the mouse to"
		if not vp.get_parent() is SubViewportContainer:
			return "it is in a SubViewport no SubViewportContainer shows (drawn as a texture)"
		if not _since_4_4():
			return "it is in a SubViewport, whose drops Godot before 4.4 takes from the system pointer"
		vp = vp.get_parent().get_viewport()
	return ""


## The viewport an embedded Window is drawn in: Window.get_embedder isn't exposed to scripts.
static func _embedder(w: Window) -> Viewport:
	var vp := w.get_parent().get_viewport()
	while not vp.gui_embed_subwindows and vp.get_parent() != null:
		vp = vp.get_parent().get_viewport()
	return vp


## A point of a viewport, in the game's window, where the events go.
static func _in_window(root: Window, vp: Viewport, at: Vector2) -> Vector2:
	return root.get_screen_transform().affine_inverse() * (vp.get_screen_transform() * at)


## Whether a press at `at_global` (in the viewport's frame) starts a drag: the engine asks the control under the pointer,
## then its parents up to one that stops the mouse. Drag forwarding (set_drag_forwarding) can't be read back, so a
## control that only forwards is not seen.
static func _drags(under: Control, at_global: Vector2) -> bool:
	var x: CanvasItem = under
	while x:
		if x is Control:
			var local: Vector2 = x.get_global_transform_with_canvas().affine_inverse() * at_global
			if x.has_method("_get_drag_data") or _native_drag(x, local):
				return true
			if x.mouse_filter == Control.MOUSE_FILTER_STOP:
				return false
		if x.top_level:
			return false
		x = x.get_parent_item()
	return false


## The engine's own drag sources, which has_method doesn't see: in Godot 4.3 to 4.7 these override get_drag_data with data
## of their own, and start a drag only from a press on what they would drag. A RichTextLabel can't be asked what text is
## under a point, and a LineEdit only whether all of its text is selected; neither is pressed on a guess. A secret
## LineEdit drags nothing in 4.7.
static func _native_drag(x: Control, at: Vector2) -> bool:
	if x is LineEdit:
		if not (x.drag_and_drop_selection_enabled and not x.secret and x.has_selection()):
			return false
		return x.get_selection_from_column() == 0 and x.get_selection_to_column() == x.text.length()
	if x is TextEdit:
		if not (x.drag_and_drop_selection_enabled and x.has_selection()):
			return false
		var spot: Vector2i = x.get_line_column_at_pos(Vector2i(at), false)
		var from := Vector2i(x.get_selection_from_column(), x.get_selection_from_line())
		var upto := Vector2i(x.get_selection_to_column(), x.get_selection_to_line())
		var after_from: bool = spot.y > from.y or (spot.y == from.y and spot.x >= from.x)
		var before_upto: bool = spot.y < upto.y or (spot.y == upto.y and spot.x <= upto.x)
		return spot.x >= 0 and after_from and before_upto
	if x is TabBar:
		return x.drag_to_rearrange_enabled and x.get_tab_idx_at_point(at) >= 0
	return false


## Where the move that starts the drag goes, in the source's viewport: past that viewport's drag threshold, inside its
## rect and the game's window (a point outside an embedded Window, in its resize band, is kept by the window and starts
## nothing), and off the source when there is room, so a press that starts no drag isn't let go on it. null when there
## is no such point.
static func _past_threshold(root: Window, vp: Viewport, c: Control, at: Vector2):
	var threshold = vp.get("gui_drag_threshold")
	var reach := (float(threshold) if threshold != null else 10.0) + 1.0
	var box := c.get_global_transform_with_canvas() * Rect2(Vector2.ZERO, c.size)
	var inside := vp.get_visible_rect().grow(-1.0)
	var window := root.get_visible_rect().grow(-1.0)
	var off := [Vector2(maxf(reach, box.end.x - at.x + 1.0), 0), Vector2(-maxf(reach, at.x - box.position.x + 1.0), 0),
		Vector2(0, maxf(reach, box.end.y - at.y + 1.0)), Vector2(0, -maxf(reach, at.y - box.position.y + 1.0))]
	var on := [Vector2(reach, 0), Vector2(-reach, 0), Vector2(0, reach), Vector2(0, -reach)]
	for step in off + on:
		var p: Vector2 = at + step
		if inside.has_point(p) and window.has_point(_in_window(root, vp, p)):
			return p
	return null


## What takes the pointer at a control's middle when no control of its own viewport does.
static func _nothing_there(root: Window, id: String) -> String:
	var over := root.gui_get_hovered_control()
	if over != null and not over is SubViewportContainer:
		return "%s is covered by %s at its middle" % [id, str(over.get_path())]
	return "no control takes the pointer at the middle of %s (another window or viewport takes it, it is off the window, or it ignores the mouse)" % id


## The answer for a target the game took out of the tree while the drag started.
func _target_gone(to_id: String) -> String:
	if _find(to_id) != null:
		return "%s is no longer the control the drag started toward: the game took that one out of the tree; list the screen again" % to_id
	return "%s left the tree during the drag" % to_id


## A drag as the mouse makes one, every step through the game's window: _get_drag_data runs inside a drag (where
## set_drag_preview is allowed), and the engine finds the target under the pointer, drops on it and tells the source
## whether the drop was taken. What ui_act doesn't support is answered before any press; what gets in the way after it
## is answered with the press let go and no drag left behind.
func _drag(c: Control, to: Control, id: String, to_id: String) -> Array:
	var root := c.get_tree().root
	# Without embedded subwindows the engine finds the drop target under the system pointer, not the one it is given.
	if not root.gui_embed_subwindows:
		return [false, "%s can't be dragged: drag needs the game's window to embed subwindows (the project setting display/window/subwindows/embed_subwindows)" % id]
	for end in [[c, id], [to, to_id]]:
		var unreached := _unreached(end[0].get_viewport(), root)
		if unreached != "":
			return [false, "ui_act can't drag from or onto %s: %s" % [end[1], unreached]]
	var vp := c.get_viewport()
	var at := c.get_global_transform_with_canvas() * (c.size / 2.0)
	var start := _in_window(root, vp, at)
	_push_motion(root, start, start, 0)
	if not (is_instance_valid(c) and c.is_inside_tree()):
		return [false, "%s left the tree when the pointer came over it" % id]
	var under := vp.gui_get_hovered_control()
	if under == null:
		return [false, _nothing_there(root, id)]
	if under != c and not c.is_ancestor_of(under):
		return [false, "%s is covered by %s at its middle" % [id, str(under.get_path())]]
	if not _drags(under, at):
		return [false, "%s can't be dragged" % id]
	var step = _past_threshold(root, vp, c, at)
	if step == null:
		return [false, "%s can't be dragged: its window or viewport has no room to move past the drag threshold" % id]
	var pointer := _in_window(root, vp, step)
	_push_button(root, MOUSE_BUTTON_LEFT, start, true)
	_push_motion(root, start, pointer, MOUSE_BUTTON_MASK_LEFT)
	var why := ""
	var released := false
	if not vp.gui_is_dragging():
		why = "%s can't be dragged" % id
	elif not (is_instance_valid(to) and to.is_inside_tree()):
		why = _target_gone(to_id)
	else:
		var to_vp := to.get_viewport()
		var onto := _in_window(root, to_vp, to.get_global_transform_with_canvas() * (to.size / 2.0))
		_push_motion(root, pointer, onto, MOUSE_BUTTON_MASK_LEFT)
		pointer = onto
		if not (is_instance_valid(to) and to.is_inside_tree()):
			why = _target_gone(to_id)
		else:
			var over := to_vp.gui_get_hovered_control()
			if over == null:
				why = _nothing_there(root, to_id) + ", where the drop would go"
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
		# Canceled, and off the control pressed when there was room: it isn't taken as a click.
		_push_button(root, MOUSE_BUTTON_LEFT, pointer, false, false, true)
	return [true, {}] if why == "" else [false, why]


func _reach(c: Control, id: String) -> String:
	var root := c.get_tree().root
	var vp := c.get_viewport()
	var box := c.get_parent()
	while box != null and box != vp:
		if box is ScrollContainer:
			box.ensure_control_visible(c)
			# The engine moves what is scrolled at the end of the frame, after the click.
			box.notification(Container.NOTIFICATION_SORT_CHILDREN)
		box = box.get_parent()
	if not _shown(c):
		return "%s is off the screen, and its list doesn't scroll to it" % id
	var at := c.get_global_transform_with_canvas() * (c.size / 2.0)
	var passed_on := _unreached(vp, root) == ""
	var pointer := _in_window(root, vp, at) if passed_on else at
	_push_motion(root if passed_on else vp, pointer, pointer, Input.get_mouse_button_mask())
	if not (is_instance_valid(c) and c.is_inside_tree()):
		return "%s left the tree when the pointer came over it" % id
	var over: Node = null
	if _takes(vp.gui_get_hovered_control(), at, c):
		over = vp.gui_get_hovered_control()
	elif passed_on and _takes(root.gui_get_hovered_control(), pointer, c):
		over = root.gui_get_hovered_control()
	elif passed_on:
		var windows := root.get_embedded_subwindows()
		windows.reverse()
		for w in windows:
			if w.is_ancestor_of(c):
				break
			if Rect2i(w.position, w.size).has_point(Vector2i(pointer)) and not w.mouse_passthrough:
				over = w
				break
	return "" if over == null else "%s is covered by %s at its middle" % [id, str(over.get_path())]


## The engine goes on giving a control an earlier move left as the hovered one: it counts only where the mouse is now.
static func _takes(over: Control, at: Vector2, c: Control) -> bool:
	if over == null or over == c or over.is_ancestor_of(c) or c.is_ancestor_of(over) and not (c is BaseButton and _stops(over, c)):
		return false
	return Rect2(Vector2.ZERO, over.size).has_point(over.get_global_transform_with_canvas().affine_inverse() * at)


static func _stops(child: Control, button: Control) -> bool:
	var at: Node = child
	while at != button:
		if at is Control and at.mouse_filter == Control.MOUSE_FILTER_STOP:
			return true
		at = at.get_parent()
	return false


func act(args: Dictionary) -> Array:
	var id := str(args.get("id", ""))
	var action := str(args.get("action", "click"))
	var c := _find(id)
	if c == null:
		return [false, "no element %s on screen" % id]
	if c is BaseButton and c.disabled:
		return [false, "%s is disabled" % id]
	if action in ["click", "right_click", "double_click"]:
		var why := _reach(c, id)
		if why != "":
			return [false, why]
	match action:
		"click":
			if c is OptionButton:
				if args.get("option") != null:
					return _choose(c, id, str(args.option))
				return _select(c, (c.selected + 1) % maxi(c.item_count, 1))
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
				var value := str(args.get("value"))
				if not value.is_valid_float():
					return [false, "%s takes value, a number" % id]
				c.value = value.to_float()
				return [true, {}]
			if c is LineEdit or c is TextEdit:
				var text = _given(args, ["text", "value"])
				if text == null:
					return [false, "%s takes text or value" % id]
				c.text = text
				if c is LineEdit:
					c.text_changed.emit(text)
					c.text_submitted.emit(text)
				else:
					c.text_changed.emit()
				return [true, {}]
			if c is OptionButton:
				var option = _given(args, ["option", "text", "value"])
				if option == null:
					return [false, "%s takes option, text or value" % id]
				return _choose(c, id, option)
			if c is BaseButton and c.toggle_mode:
				var given := str(_given(args, ["value"])).to_lower()
				if not given in ["true", "false", "1", "0"]:
					return [false, "%s takes value, true or false" % id]
				var on := given in ["true", "1"]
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


func _choose(c: OptionButton, id: String, option: String) -> Array:
	for i in range(c.item_count - 1, -1, -1):
		if c.get_item_text(i) == option:
			return _select(c, i)
	return [false, "%s has no option %s" % [id, option]]


func _select(c: OptionButton, index: int) -> Array:
	c.select(index)
	c.item_selected.emit(index)
	return [true, {"via": "select"}]


# JSON's reader gives 5 as 5.0, and a field is to get "5".
static func _given(args: Dictionary, names: Array):
	for name in names:
		var value = args.get(name)
		if value != null:
			return str(int(value)) if typeof(value) == TYPE_FLOAT and value == floorf(value) and absf(value) < 1e15 else str(value)
	return null
