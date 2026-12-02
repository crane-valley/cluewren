## The engine: Unreal

Objects and paths. Things are actors, named by their object paths: `/Game/Maps/Village.Village:PersistentLevel.BP_Door_C_3`.
A component is `<actor path>.<Component>` (`<actor>.MeshComp`). `game.NameOf(path)` is the last part (`BP_Door_C_3`). The
kit's frame is Unreal's own: X forward, Y right, Z up, centimetres, so `game.ToKit` and `game.ToNative` change nothing.

Finding things. `game.Actors("BP_Door")`, `game.Actors("Door")` or `game.Actors("/Game/X/BP_Door.BP_Door_C")`: actors of a
class, subclasses too. A Blueprint goes by its name, a C++ class by its name in the project's modules.
`game.AllActors()`: the level's things. `game.Named("door")`: by name.

Reading and calling (`game.Get`, `game.Props`, `game.Call`, `game.Ret`, `game.Describe`). They reach the game's objects and
their properties, protected and Blueprint variables included. The editor's own modules and Python, files, processes, the
network, console commands, calls and property writes by name, bound delegates, the project's settings and anything under
`.cluewren` answer 403 "... is refused": read the project with your own tools. Of the engine's own functions `game.Call`
reaches those Blueprints can call, and none that is a console command (CheatManager's cheats among them) or an RPC; the
game's own functions, Blueprint or C++, are all in reach. On the default object (`Default__...`) of a class that keeps
settings in the config files, on the user's settings objects (GameUserSettings) and on what those own (a key profile) only
static functions and getters are called. `game.Describe(path)` lists its class, properties and
Blueprint-callable functions with their arguments. Static library functions go to class default objects, as
`game.Ret("/Script/Engine.Default__GameplayStatics", "GetPlayerCharacter", new { WorldContextObject = await game.World(),
PlayerIndex = 0 })`. A rotation is `{"Pitch","Yaw","Roll"}` in degrees. A destroyed actor can still be read until garbage
collection: its `bActorIsBeingDestroyed` says it is gone.

The player. `await game.Pawn()` is the possessed pawn and `await game.Controller()` its controller.
`(await game.Pose()).At` is the pawn's location, the eye the camera manager's. `Movement(game)` reads CharacterMovement and
the capsule: `MaxWalkSpeed`, `JumpZVelocity`, `MaxStepHeight`, `AirControl`, the gravity, the half height. A pawn without
them gives nulls. Use `game.Describe` to inspect the pawn.

Input. FKey names (`W`, `SpaceBar`, `E`, `LeftShift`, `Escape`, `One`, `LeftMouseButton`, `MouseX`...) or an Enhanced Input
action path (`game.Press("/Game/Input/IA_Jump.IA_Jump")`, a value optional). `(await game.Context())["controls"]` lists the
actions mapped for the player now, with their keys. Pointing and clicking
is in KIT-POINTER.md: `pointer` puts the mouse there and a key click reaches the game; widgets under it take `game.UiAct`.
`pointer` needs a rendered window.

Sessions. In the editor the session is Play In Editor. `game.Restart()` starts the run's level over, and
`game.Restart(map: "/Game/Maps/Level")` opens a map. A game that boots into a main menu: set the harness's `StartMap` to
its gameplay level from the briefing, or click through the menu in Setup with `game.Ui()` and `game.UiAct`.

UI. `game.Screen()` keys texts `<UserWidget>.<TextBlock>` (UMG). `game.Ui()` lists its buttons, sliders and the like.
A `game.UiAct` drag drops only on the target's own user widget, not on the widgets that hold it: give as `to` the
widget that implements OnDrop (the inventory panel, not a slot inside it); the drop is then at that widget's middle.
"didn't take the drop" on a slot whose panel takes the drops is no evidence against the game. The source is asked for a
drag whatever its press answered, and the engine is not told a drag is in progress (IsDragDropping is false, no drag
visual): a widget that checks either can act otherwise than under the mouse.
