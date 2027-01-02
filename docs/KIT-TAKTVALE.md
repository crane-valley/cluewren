## The engine: Taktvale

A Taktvale game is a Rust program without an editor or a scene tree. It tells the plugin itself, each time somebody
asks, what there is: the texts on the screen, what can be chosen, the controls, the levels, the player and the things
around. What the game does not tell is not there for `game`; the pictures show it all the same. Where the game tells it:
grep the project for `cluewren`.

Objects and paths. A path is the name the game gave a thing (`Enemies/Bat2`), the same as long as the thing exists.
`game.NameOf(path)` is its last part (`Bat2`). `game.Actors("Bat")` takes the class the game gave, exactly as written.
`game.Named("bat")` and `game.AllActors()` list what the game tells of, seen by the player or not.

Reading. `game.Get(path, "health")` and `game.Props(path)` read what the game set on the thing, by exact name, and
`class`, `label`, `at`, `size`, `facing`, `velocity` and `in_sight` (false: the game has it, and the player can't see it
now). `game.Describe(path)` lists the names. `at`, `facing` and `velocity` are the engine's own: metres, x right, y up,
-z forward. `game.ToKit(value)` turns one into the kit's frame; `game.Loc`, `game.Pose` and `game.View` are in it
already. A thing whose velocity the game does not tell has no `velocity`, and `game.Velocity` gives zero for it: compare
two `game.Loc`.

Nothing can be changed from here. `game.Set`, `game.Call`, `Teleport`, `CallAny` and `FightTrial` answer 403. To reach a
moment, start a level that the game offers for it (`game.Restart(map: "...")`), or play there with the keys. A request
that needs a state no level starts in: say so in the report, and name the level that would help.

What the player knows. `game.Get` and paths tell what the game knows, and its author's names say what things are for
(`Key/TowerDoor`). When the request asks whether a player notices or understands something, Jev is that player: give it
only what the screen gives, that is `game.Screen()`, the labels and places of `game.View()`, `game.Ui()` and the keys
the game itself has shown. Keep paths, classes, properties and the code's words out of `Goal`, facts and option
descriptions: put what the code needs under "_"-keys. Ask with a `Choice` whose wrong answers a newcomer could believe,
in an order that gives nothing away, and ask the same where the hint is absent, to see what the hint changed.

The player. `game.Pawn()` is the thing the game calls its player, `game.Pose()` the middle of it, with the camera's place
as `Eye` and the camera's direction as `Yaw` and `Pitch`. `Ground` is null: the plugin doesn't tell.

Input. Keys go by their usual names (`W`, `SpaceBar`, `E`, `LeftMouseButton`, `One`) and reach the game's window as the
keyboard's and the mouse's do, whether or not it has the focus. `(await game.Context())["controls"]` lists what the game
says can be done and with which keys; those names are not actions to press, so press the key. There is no gamepad and no
mouse movement by counts: `game.Mouse`, `game.Turn`, `game.Request("move", ...)` and `Movement(game)` are refused, and the
controllers that turn the view with the mouse (`WalkTo`, `LookAt`, `Track`, `JumpTo`) don't work. Walk by holding the
movement keys and reading `game.Loc`: in a game seen from above, pick the keys by the direction on the screen. Point with
`game.Request("pointer", new { screen_x = x, screen_y = y })`, `new { world = point }` or `new { @object = path }`, then
press a mouse button (KIT-POINTER.md).

A game that advances in turns does nothing until a key is pressed: press, then wait for what the press changes (a turn
counter, the player's place, the texts), not for a time.

What `game.View()` leaves out. It lists the things the game says the player can see (name, path, class, label, center,
size, distance, screen position, speed) inside the picture, and the camera. Nothing is tested for what stands in front
of what, there is no crosshair, no sonar, no `touching` and no openings.

UI. `game.Screen()` keys are the names the game gave its texts. `game.Ui()` lists what can be chosen now. Each is a button
with the place on the screen or the key that chooses it; `game.UiAct` with `click` uses the one or the other. There is
no `set` and no `drag`.

Levels. `game.Restart(map: "...")` takes a name of the game's own list (`levels`), and `game.Restart()` starts the one
the run began in. What a level resets is up to the game. Game time runs on across a restart. While the game is paused it
draws and does not advance.

Saves. A game that asks the plugin for its save folder gets a new, empty one each time it is started for a playtest: it
starts as on a new computer and leaves the user's own saves alone.
