extends Node3D

const LIMIT := 5

static var shared := 1

var score := 3
var bag := {}
var list := []
var kept: Resource
var items: Array[Resource] = []
var asked := 0


func add(a: int, b: int) -> int:
	return a + b


static func twice(x: int) -> int:
	return x * 2


func pick(path := "res://.cluewren/runs/x/work/evil.tscn") -> String:
	return path


func pick_node(path := NodePath("res://.cluewren/runs/x/work/evil")) -> NodePath:
	return path


func pick_safe(path := "res://tests/fixture.gd") -> String:
	return path


func echo(value) -> Variant:
	return value


func holds(what: Object) -> bool:
	asked += 1
	return what != null
