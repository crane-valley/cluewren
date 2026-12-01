## What an op's code reads each argument as, checked before that code runs. An argument of another kind would stop the
## code on a script error: the request would get no answer, and the error would be reported as a finding of the game's.
## One check for the game, which answers such a request with status 400, and for the editor, which keeps the
## detectors' settings for the play sessions to come.
@tool
extends RefCounted

const NUMBER := "a number"
const FLAG := "true or false"
const LIST := "a list"
const NUMBERS := "a list of numbers"
const VECTOR := "an object of numbers"
const AMOUNT := "a number or an object of numbers"
const KINDS := {
	"pause": {"paused": FLAG},
	"key": {"value": NUMBER, "rate": FLAG, "lease": NUMBER, "seconds": NUMBER},
	"input": {"value": AMOUNT},
	"move": {"direction": VECTOR, "scale": NUMBER, "seconds": NUMBER},
	"watch": {"objects": LIST, "seconds": NUMBER, "drawn": FLAG, "parts": NUMBER, "turned": NUMBER, "moved": NUMBER,
		"resized": NUMBER},
	"view": {"max_distance": NUMBER, "max_count": NUMBER, "sonar_reach": NUMBER, "sonar_turns": NUMBERS},
	"find": {"limit": NUMBER},
	"transforms": {"objects": LIST},
	"timestep": {"fps": NUMBER},
	"detectors": {"enabled": FLAG, "long_fall_seconds": NUMBER, "hitch_seconds": NUMBER, "hud_every": NUMBER,
		"scan_every": NUMBER, "out_of_world_margin": NUMBER},
}


static func _is(kind: String, v) -> bool:
	var t := typeof(v)
	match kind:
		NUMBER:
			return t == TYPE_INT or t == TYPE_FLOAT
		FLAG:
			return t == TYPE_BOOL
		LIST:
			return t == TYPE_ARRAY
		NUMBERS:
			return t == TYPE_ARRAY and v.all(func(x): return _is(NUMBER, x))
		VECTOR:
			return t == TYPE_DICTIONARY and v.values().all(func(x): return _is(NUMBER, x))
		AMOUNT:
			return _is(NUMBER, v) or _is(VECTOR, v)
	return true


## Why an op's arguments can't be read, or "". A null argument is one not given, and is taken out.
static func mistyped(op: String, args: Dictionary) -> String:
	var kinds: Dictionary = KINDS.get(op, {})
	for name in kinds:
		if not args.has(name):
			continue
		if args[name] == null:
			args.erase(name)
		elif not _is(kinds[name], args[name]):
			return "%s: %s must be %s" % [op, name, kinds[name]]
	return ""
