## The engine: Unreal

Objects and paths. Things are actors, named by their object paths: `/Game/Maps/Village.Village:PersistentLevel.BP_Door_C_3`.
A component is `<actor path>.<Component>` (`<actor>.MeshComp`). `game.NameOf(path)` is the last part (`BP_Door_C_3`). The
kit's frame is Unreal's own: X forward, Y right, Z up, centimetres, so `game.ToKit` and `game.ToNative` change nothing.
In the editor the played level's paths have `UEDPIE_0_` before the level's name (`/Game/Maps/UEDPIE_0_Village.Village:...`).
A path without it means the played level too, never the one open in the editor: while no game runs, it answers 409 "No
game is running". An asset also goes by its short path (`/Game/Items/Sword`).

Finding things. `game.Actors("BP_Door")`, `game.Actors("Door")` or `game.Actors("/Game/X/BP_Door.BP_Door_C")`: actors of a
class, subclasses too. A Blueprint goes by its name, a C++ class by its name in the project's modules.
`game.AllActors()`: the level's things. `game.Named("door")`: by object name, in the editor by the Outliner's label too.
`maps.txt` has both, as `Cellar door (BP_Door_C_3)`. Actors of a World Partition cell or a sublevel that is not loaded
are not found: go there first.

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
collection: its `bActorIsBeingDestroyed` says it is gone. A list of more than 4000 elements has the first 4000, then a text
such as "(1 more, 4001 in all)". An enum reads as its name in the code (`ForOneFrame`), one made in the editor as its
display name; both can be written.

The player. `await game.Pawn()` is the possessed pawn and `await game.Controller()` its controller.
`(await game.Pose()).At` is the pawn's location, the eye the camera manager's. `Movement(game)` reads CharacterMovement and
the capsule: `MaxWalkSpeed`, `JumpZVelocity`, `MaxStepHeight`, `AirControl`, the gravity, the half height. A pawn without
them gives nulls. Use `game.Describe` to inspect the pawn.

Input. FKey names (`W`, `SpaceBar`, `E`, `LeftShift`, `Escape`, `One`, `LeftMouseButton`, `MouseX`...) or an Enhanced Input
action path (`game.Press("/Game/Input/IA_Jump.IA_Jump")`, a value optional). `(await game.Context())["controls"]` lists the
actions mapped for the player now, with their keys. Pointing and clicking
is in KIT-POINTER.md: `pointer` puts the mouse there and a key click reaches the game; widgets under it take `game.UiAct`.
`pointer` needs a rendered window. Keys go to the player's controller and not to a focused widget: type into a field and
work a menu with `game.UiAct`. While the game is in the input mode UI Only, keys are refused, with the reason, and
`pointer` moves only the mouse.

Sessions. In the editor the session is Play In Editor. `game.Restart()` starts the run's level over, and
`game.Restart(map: "/Game/Maps/Level")` opens a map. A game that boots into a main menu: set the harness's `StartMap` to
its gameplay level from the briefing, or click through the menu in Setup with `game.Ui()` and `game.UiAct`.

UI. `game.Screen()` keys texts `<UserWidget>.<TextBlock>` (UMG), text fields too, never a password's.
`game.Ui()` lists its buttons, sliders and the like.
A `game.UiAct` drag reaches the UI as a mouse drag from the source's middle to the target's middle does, and the user's
cursor stays where it is: give as `to` the slot to drop on, and its panel takes the drop if the slot doesn't. "can't be
dragged" means a mouse can't drag from there either; an answer that names a widget in front of the source or target
means that widget is what the mouse would reach. A drag is refused, with nothing pressed, while a modal window is open,
a mouse button is held, the game has captured the mouse, or the game runs in exclusive fullscreen: close the
window, free the mouse or play windowed, then drag again. Without rendering (-nullrhi) the drag goes straight to user widgets
instead: it drops only on the target's own user widget (give the panel that implements OnDrop, not a slot inside it),
the source is asked for a drag whatever its press answered, and IsDragDropping is false.
