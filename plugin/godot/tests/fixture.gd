extends Node3D

const LIMIT := 5
enum State {IDLE, CHASE, ATTACK_NOW}

static var shared := 1

var score := 3
var bag := {}
var list := []
var kept: Resource
var items: Array[Resource] = []
var asked := 0
var state: State = State.IDLE
@export var shown: State = State.IDLE
var speed := 1.5
var armed := false
var tint := Color.RED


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


func set_state(to: State) -> int:
	state = to
	return state


func sum_of(numbers: Array[int]) -> int:
	var sum := 0
	for n in numbers:
		sum += n
	return sum


func states_of(all: Array[State]) -> Array:
	return all


func nodes_of(all: Array[Node3D]) -> int:
	return all.size()


func tuned(steps: Array[int] = [1, 2]) -> int:
	return steps.size()


func mapped(by: Dictionary[String, int]) -> int:
	return by.size()
