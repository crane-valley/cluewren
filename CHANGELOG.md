# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.4.0] - 2027-01-03

Install the command and plugin together. This release uses protocol 2. After upgrading from any 0.3.x release:

- Run `cluewren connect claude` or `cluewren connect codex` again. The skill covers choosing the editor or a built game, passing playtest handles and running several regression cases together.
- If the project has checks for `cluewren test`, set `kitVersion` in `CluewrenTests/suite.json` to `0.4.0`.
- In Unreal, change a harness that compares the value of an enum declared in C++. It reads as its name in the code, as described under Changed.

### Added

- `cluewren mcp` supports the 2026-07-28 stdio protocol alongside clients that use `initialize`. Clients can discover the server, identify a playtest with `run_handle` and wait for or stop a specific call with `call_handle`. Cancelling a call before it returns a handle stops it and lets the next call start. Frame describers still use only `frame_run`.
- `cluewren status` prints a JSON snapshot of the matching editor or built game without connecting to it. Use `--project` and `--host` to check the same selection as `run`. Agents can check with the `host_status` MCP tool using `project` and `host`. A result other than `advertised` says what to do in `next`.
- `cluewren run --host` and the `host` argument of `start_run` choose the open editor or a running built game for a playtest. Without it the project's most recent compatible one is used, as before.
- `cluewren test` accepts `--case` more than once and runs the cases in the order given. The Unity worker takes an array in `-Case`.
- `cluewren test --retry-from <run-id>` selects cases with a failed or inconclusive attempt from a completed run in the same project. Use `--plan` to review the selection without opening Unity. The Unity worker accepts the same run ID with `-RetryFrom`.
- `compare-regression-check.ps1 -WithPassingCases` compares a failing case that ran alongside other cases, which must pass in both reports.
- `cluewren run --connect-timeout-seconds` can limit the wait to find and connect to an editor or built game without shortening play time.
- `cluewren test --plan` prints the selected cases, attempt count, time budget and plan digest as JSON without starting a run. Use `--expect-plan` to check the same inputs and settings at execution. The Unity worker accepts a reviewed digest in `-ExpectPlan`, checks the plan across editor startup and verifies `planSha256` in the local report before publishing JUnit.
- The Windows ZIP includes the matching Unity regression worker and comparison scripts in `worker/`. A prepared game can run on an isolated worker without a Cluewren checkout.
- The output of `probe`, `check_harness` and `run_harness` lists the inputs the game refused, each once with the reason. A misspelled key or an unknown action used to do nothing without a word.
- Keys can be named `Space`, `Ctrl`, `Shift`, `Alt`, `Esc`, `Return`, `LMB`, `RMB`, `MMB` and `0` to `9` on every engine. An input action of the game with such a name comes first.
- `check_harness` lists the options it did not try and why.
- Unreal: the briefing of a run names the assets and levels that are not saved. A run uses them as they are in the editor, and the export shows the saved state. It also names the C++ modules that may be older than their source files, and how to compile them.
- Unity: the briefing of a run names the scenes and assets that are not saved and says which version plays. It also says when the open scene was never saved, as such a level can't start over.

### Changed

- `stop` gives the result up to there itself. Call `wait` after it only if the answer says "still going". A finished result nobody has collected is described as "has ended" instead of "still going".
- The MCP tools read arguments the way agents write them: `"120"` for a number, `"true"` for a flag, one name where a list is expected, choices in any case and with spaces around them. An argument that still can't be read is refused with its name, the value received and the form expected. `start_run` checks its arguments before it looks for a game.
- A level can be named in any case and with spaces around it when only one level matches. Godot also takes a path inside the project without `res://`. When no level matches, the error names the closest ones or lists the project's levels.
- `UiAct` with `set` takes `text` or `value` for a text field, `option`, `text` or `value` for a menu, and `value` for a slider or checkbox, on every engine. Unreal sets checkboxes and menus too.
- `run_harness` says so when an episode gets another length than the `seconds` asked for.
- `frames` gives the nearest frames before and after when none falls between `start` and `end`, and says when it returns fewer than asked for.
- Unreal: an enum declared in C++ reads as its name in the code, such as `ForOneFrame`. It read as its display name, "For One Frame", which changes with the language of the editor. Change a harness that compares such a value. An enum made in the editor still reads as its display name, and both names can be written.

### Performance

- Regression runs reuse the input hashes from the in-memory snapshot when saving progress.

### Fixed

- A frame describer's `frames` call right after one whose answer was too large, or was cut off, is answered. It could say that no run serves frames in this folder.
- `Actors`, `AllActors` and `Named` give every match, and say so when there are more than 20,000. In Godot they stopped after 1,000 objects, in Unity and Unreal after 10,000, without a word, so `Named` could miss an object of a large level.
- The Unity regression worker shows the full message when the CLI refuses the test plan, such as which case is invalid. It showed only the error code.
- `UiAct` with `set` and no value no longer clears a text field or flips a toggle. It is refused with what the control takes.
- An exploration with `minutes` of 0 or less gets the default of 10. It was left with no time for an episode.
- A built Unity game asked to restart in an unknown scene answers at once instead of after 30 seconds.
- `cluewren mcp` finishes pending replies when the client closes its input. If the client stops reading and the replies cannot be sent, the command exits with code 2. An incomplete Unicode escape now gets a parse error and the next request still works.
- `cluewren mcp` replies to malformed requests with a JSON-RPC error. If you supply `arguments`, pass a JSON object. An array or a string can no longer act as an empty `stop` or `wait` call.
- `cluewren connect` rejects unknown, repeated or conflicting options without changing agent settings. Use `-h` or `--help` after `connect`, `connect claude`, `connect codex`, `mcp`, `run` or `test` to read the usage instructions.
- A recording keeps up to 160 MiB of pictures and 72,000 frames, and the frame relay refuses requests over 64 KiB and answers over 8 MiB. A picture that cannot be used no longer replaces the last good one.
- `cluewren run` rejects invalid durations, extra arguments, repeated options and a missing `harness.cs` before looking for a game.
- The Unity regression worker keeps the JUnit report locked from validation through publication. It rejects extra XML fields, mismatched durations and a file that differs from the SHA-256 digest recorded by the CLI.
- `WalkTo` keeps away from deep drops between sonar scans and falls less often at the corners of pits and narrow bridges. It still reaches a goal that is nearer than the drop, such as one on a small platform or by the end of a catwalk.
- An exploration ends when its minutes of play are up. One of 20 minutes or more could be cut off 30 minutes after the run's start, without a warning and without a report. The default limit of a run is now 30 minutes plus an exploration's minutes of play. If you pass `time_limit_minutes`, the agent is told when that limit is near.
- Stopping `check_harness` gives what it found until then. Stopping `run_harness` while the level starts over no longer counts as an episode. Both answered with a stack trace.
- In a probe or a harness, a read given a cancelled token could pass its answer to the next read.
- `report` refuses a `summary` that is not a string. Such a report made every later `start_run` in the project fail.
- A run ends even if its report cannot be saved, and the agent is asked to tell you the outcome. Until now the run stayed open and blocked the next one.
- `cluewren connect claude` recognises its own entry when Cluewren is in a folder with a non-ASCII name, such as a Japanese user name.
- The instructions of a run name the `stop` tool, and say what `move` does on each engine.
- Godot: a text that is no number, enum name, color or flag is refused with the value received and, for an enum, the names it takes. It was written as 0, white or false and answered as done. An enum that a script or an engine class declares can be given by name.
- Godot: a function with a typed array parameter, such as `Array[int]`, can be called. It never ran, and the answer said it had. A value the engine would not take is refused.
- Godot: a function that a script overrides is called with the parameters of the script's own version.
- Godot: a parameter name the function does not have is refused with the names it takes. It was ignored. A name that differs only in case is read.
- Godot: keys and mouse events tell which modifier keys and mouse buttons are held, so Ctrl+S, Shift+click and dragging with the mouse reach games that read them from the event.
- Godot: `UiAct` refuses a click on a control that another one covers and names what covers it. It pressed what was on top and the covered button as well. A row of a scrolled list is scrolled into view first.
- Godot: a play session that cannot start or ends before the game answers is reported at once with the reason. A project without a main scene gets its scenes named and is asked for `level`. It used to take 60 seconds and give no reason.
- Godot: mouse buttons are pressed in the middle of the view when the window is stretched.
- Godot: when an agent is gone for 90 seconds without ending its run, the editor ends the run and the game is no longer filmed.
- Godot: when PowerShell cannot check who owns an invite, the message says so and gives the exit code. It said the invite was not this user's. The invite is still refused.
- Godot: `View` in a 2D game without a current scene says there is none. It gave no answer.
- Godot: a run in a C# project says that exceptions of C# code are not in the game's log and that Godot shows them under Debugger > Errors. It said that no errors were logged.
- Godot: a run started after the project's scripts, scenes or resources had changed starts the game of the run before again. It played the old code. A game you started yourself is kept, and the agent is told what changed.
- Godot: the editor imports the files changed on disk before a run starts the game. A new `class_name` or asset was unknown to the game until the editor had been in front.
- Godot: a game stopped at a script error or a breakpoint goes on when a run begins. Every call waited 30 seconds for it without an answer.
- Godot: the plugin adds its autoload when `project.godot` lists the plugin without it. When a game does not answer, the message names the likely reason and what to do.
- Godot: a game goes on when the agent's session ends, when you press Disconnect or when you turn the plugin off. It stayed paused. A pause the game made itself is left alone.
- Godot: the briefing, the project summary and the levels name the main scene and the autoloads by their `res://` paths instead of `uid://`.
- Godot: the editor no longer stays at 10 frames a second after a run that began while another window was in front.
- Godot: a body in the Floating motion mode is no longer reported as falling, and `on_ground` and `falling` are null for it. In a 2D game, walking down the screen at a steady speed is no long fall either.
- Godot: the velocity of something that is no CharacterBody or RigidBody is null in `transforms` instead of zero. `View` in a 2D game lists bodies drawn by a ColorRect or TextureRect. It names what it leaves out: tiles and custom drawing in 2D, GridMaps in 3D.
- Godot: an answer too large to send, over 7 MiB from the editor and 16 MiB from a built game, is an error that gives the size and says to read a part of it. It was lost, and the call waited 30 seconds.
- Godot: `move` no longer presses an action that needs Ctrl, Shift or Alt as well, and presses the key itself when several actions are bound to it.
- Godot: in a 2D game `game.ToKit`, `game.ToNative` and `Research.Teleport` convert a position with x and y only. They took it for a 3D one, and a teleported player landed elsewhere.
- A fact that can't be written no longer costs an episode its result and the rest of its trace. It is shown as `(unwritable: ...)` with the reason.
- `WalkTo` and `GoAndPress` fail with "below the target" when they stand beneath a goal that is out of reach, after looking round for a way up. They answered "arrived". Pass `climb: false` to `WalkTo` to accept it.
- `Foes` throws when none of the actors has a number in the health property, and names the property. It gave an empty list, as if every enemy were dead.
- `obs.Bool`, `Num`, `Text` and `Get` read the value of a `Read<T>` from `game.Batch`, or throw its error. `Bool` was always true and `Num` always 0.
- `Shoot` no longer answers "target gone" when the camera, the player or the caller's `alive` can't be read. `Shoot` and `Melee` fail with "no such actor" when the target did not exist at the start.
- An episode waits 5 seconds of game time for a missing player to come back before it ends with "the player is gone".
- `KeepAway` stays off deep drops. With no open way it takes the one with the most room, and fails with "no way out" when there is none. It ran over the edge.
- An option stopped by its `MaxSeconds` is judged by its `Effect` and counts as worked or failed. It counted as neither.
- Two plan steps of one name are an error before the episode starts and in `check_harness`. The second one counted as done with the first.
- `cluewren test` says which item, read, scene or input was refused and what was expected. The private `compiler.log` has the message of an error in the harness, not only its type.
- A regression harness can name an action with its map, such as `TestInput.Action("Player/Jump")`.
- In Unity, a run imports the files changed on disk and waits for the scripts to compile before it plays. It could play the old code after an agent had edited a script.
- A Unity project whose scripts don't compile answers a run at once with the first errors. It used to wait 90 seconds and report a timeout.
- When Stop is pressed in Unity during a run, the harness is told that no game is running. Until now its reads and changes went to the scene open in the editor.
- `MouseWheelAxis` is one wheel notch in a Unity game on the Input System. It was 120 notches with the default settings.
- A run goes on after Error Pause or the Pause button has paused the Unity editor. The pause is lifted when Cluewren next resumes the game, and is reported until then.
- In Unity, an input action bound to down or left on a stick pushes the stick that way. It went up or right.
- `Restart` in the Unity editor reopens every scene that was open when play mode started. It reopened only the active one.
- In Unity, a list of more than 1000 entries says how many were left out and how many there are. A multidimensional array keeps its rows.
- In Unity, `UiAct` no longer clicks a uGUI element that another one covers. It is refused with the name of what covers it. A click on a canvas drawn by a camera has the right position.
- `game.Velocity` gives the velocity of a 2D body in Unity, and `move` stops a 2D player at walls.
- In Unity, time spent paused no longer counts as part of a long fall.
- Unity: a run started after scripts, scenes or assets had changed starts the game of the run before again. It played the old version. A game you started yourself is kept, and the agent is told what changed.
- Unity: an input action goes through the control scheme that the game's `PlayerInput` uses, and `move` through its keys or its stick accordingly. An action with a gamepad binding got the gamepad, which made the game switch its scheme or was ignored.
- Unity: `Screen` and `Ui` leave out what is off the screen or cut off by a mask or a scroll view. `UiAct` scrolls a row of a list into view first, and refuses an element that is off the screen. It clicked what a player can't see.
- Unity: the velocity of something the engine doesn't move, such as a platform moved by a script, is null in `transforms` instead of zero. A NavMeshAgent has its own velocity. `on_ground` and `falling` in `View` are null for a player that can't tell.
- Unity: what `game.Set` writes into an asset is put back when play mode ends or scripts reload. It stayed in the project.
- Unity: a dictionary whose keys have no name of their own gives every entry, as a list of `key` and `value`. It gave one.
- Unity: `Screen` and `Ui` give texts without their markup and a sprite in a text by its name, and leave other text in angle brackets as it is. `Ui` no longer gives what a password field holds.
- Unity: errors that the game logs while play mode starts, such as in `Awake`, are in the result of the first episode. They were lost. On every engine, errors logged between `start_run` and the first episode are there too, marked "before the first episode".
- Unity: a level loaded during play that lies deeper than the first one is no longer reported as outside the world.
- Unity: a game goes on when the agent's session ends or when you press Disconnect. It stayed paused.
- Unity: the agent is told that a UI with the Standalone Input Module sees neither the pointer nor the keys, and to use `UiAct` there.
- Unreal: a path with a doubled slash, such as `/Game//Maps/Level`, closed the editor. Repeated slashes now count as one. A call that loads a level instance under a name with a slash in front or a doubled one is refused, as it could close the editor too.
- Unreal: a list or map of more than 4,000 elements gives the first 4,000 and says how many there are. An answer over 16 MiB is an error that says to read a part of it. It used to end the run's connection.
- Unreal: while the game plays in the editor, a path into the level open in the editor means the played level. It used to read and change your level. Something only your level has is not found.
- Unreal: a short asset path, such as `/Game/Items/Sword`, gives the asset or the Blueprint's class. Once the asset was loaded it gave the package instead.
- Unreal: what a harness calls during Play In Editor runs in the played level. Something spawned by such a call could end up in the level open in the editor.
- Unreal: a control that is in a disabled panel, or that the mouse goes through by its own setting or its panel's, is listed as not enabled and `UiAct` refuses it.
- Unreal: `UiAct` on a slider fires its event once instead of twice. A value outside the slider's range is brought into it, and the answer says so.
- Unreal: a run does not start while a Blueprint has compile errors, and the answer names the Blueprints. It used to fail after two minutes without a reason while the editor waited in a window.
- Unreal: `UiAct` with `click` and an option the menu does not have is refused, as with `set`. It answered as if it had worked.
- The answer to `find` says when it left out matches because of its limit, on every engine.
- Errors that the game logs while its level starts over are in the episode's result, marked "while the level started over", on all three engines. They were lost, and the summary could say that no errors were logged. Unreal also reports those logged before the level is there.
- Unreal: while no game runs, a path into the level open in the editor is answered "No game is running". It used to read and change your level.
- Unreal: a run goes on after the Pause button has paused the editor, and `pause` says why when the game still stands.
- Unreal: `Screen` has rich text without its markup and what text fields hold, and `Ui` gives the text of a text field. Password fields stay out of both.
- Unreal: a key is refused, with the reason, while the game gives its input to its UI only. It reached the game behind the menu, as a player's key can't.
- Unreal: the finding about a possible leak counts only actors spawned in play, and only when their number rises most of the time. A level streamed in or one wave of enemies set it off.
- Unreal: `Named` finds an actor by its label in the Outliner too, and `maps.txt` gives the object's name beside a label that differs.
- Unreal: a run answers at once when the editor cancels the play session, and names a changed Blueprint that doesn't compile. It used to wait for the timeout.
- Unreal: a struct that has no fields to show, such as an input action's value, reads as its text instead of as an empty object. The export says how many changed fields of a struct it leaves out.
- Unreal: a true or false value is refused, with the value received, unless it is true/false, yes/no, on/off or 1/0 in any case. Other text, such as "locked", counted as false.
- A file named `appsettings.json` in the folder the agent works in, and environment variables such as `ASPNETCORE_URLS`, no longer reach the connection to the editor. They could keep every run from starting or make Cluewren listen on another address.
- `harness1.cs` and the files after it hold the harness that played. If the agent wrote the next one during the episode, that one was saved instead. An episode also keeps its result when this file or its summary cannot be saved, and the answer says which file is missing. The result used to be lost.
- When the decision service refuses the key (HTTP 401 or 403), the message says so and where the key was read from. `start_run` says it already if the service has answered by then. Quotes around a value in `keys.env` or in the environment variable are taken off.
- A probe, a check or an episode that prints or reports millions of characters is cut in the middle, and the answer says how many were left out. Past 4 MiB the whole answer was lost, with the list of what the probe had changed in the game.
- When the editor and a built game of a project are both open and another agent session plays one of them, a run takes the other. If both are taken, the message names each.
- An episode whose sandbox could not be started is not counted.
- `cluewren connect codex` reads a table name with escaped characters, such as `[projects."C:\\Games\\Sample"]`. It left such a `config.toml` alone and asked you to add Cluewren by hand.
- A kit vector passed to `game.Request`, `game.Call` or `game.Set` reaches the game as `{"X", "Y", "Z"}` with its full numbers. It went out as a rounded array: `move` with a direction stood still and answered as if it had walked, and `pointer` with a point in the world was refused.
- `FightTrial` and `EnemyProfile` say when the player's health could not be read, and take its property's name as `playerHealth`. They said that the player took no damage and that the enemy never attacked. When the name given with `health` is the enemy's alone, the player's health is looked for under the usual names.
- `StrikeAndRetreat` ends with "target down" or "target gone" when the enemy was killed and the game removed it, and with "no such actor" when it was never there. A won fight could end as an error or with "can't close in".
- In Unity, `game.Exists` is false for an object the game has switched off, such as a coin picked up or an enemy put back in a pool. It stayed true, so a goal built on it was never reached and the fight controllers went on against an enemy nobody sees.
- An episode that has reached its goal keeps that result when the game then loads a screen without a player. It could end as "the player is gone".
- A stall report says where the player stood when the observation holds the pose as `game.Batch` gives it.
- `obs.Get` converts a number or a `GameValue` to the type asked for, and throws with the key and both types when it can't. `obs.Get<double>` of a whole number gave 0, as if the player were dead.
- `cluewren test` and `cluewren run` name the option they refuse, and `test` says whether it is unknown, repeated or without its value.
- `start_run` ends with the step that fits when another agent session plays the game, when several projects are open, or when the plugin and the command are of different releases. It said to open the project, which was open already.
- `cluewren run` prints how the game that plays differs from the files on disk, such as assets that are not saved, and says after the episode which errors the game's log leaves out. It said neither, so a result could pass for one of the edited files.
- A `report` sent after the run ended by itself, such as when the game was closed or the time was up, is kept once, with the same checks. It was refused, and the saved report and the briefings of later runs said that there was none.
- `cluewren test` names what is wrong with its input: the property in `suite.json`, the rule that a case breaks or the file that is too large. It gave a position in the file or a list of things to check.
- When the game or the editor crashes during a playtest, the reason says that the connection was lost and that it may have crashed or been closed. It said that the plugin did not come back after reloading.

## [0.3.4] - 2026-12-31

Install the command and plugin together. After upgrading from any 0.3.x release, run `cluewren connect claude` or `cluewren connect codex` again: the skill it writes now covers regression checks. This release uses protocol 2.

### Added

- `cluewren test` runs checked-in regression checks in a dedicated Unity 6 editor on Windows 11 x64.
  Select a case, repeat a group of checks and collect JSON and JUnit results without a decision model.
  The [guide](https://github.com/crane-valley/cluewren/blob/main/docs/REGRESSION.md) includes a two-scene example and a dedicated Windows worker setup.
- The Unity package includes an Editor-only regression profile for typed observations, input and scene checks.
  Use the command and the Unity package of this release together. Normal playtests keep their own connection path.

### Changed

- A playtest ends if the plugin sends invalid JSON or a message larger than 16 MiB.
  When resuming a suspended session, the plugin must report a valid request position.
  See [the protocol](https://github.com/crane-valley/cluewren/blob/main/docs/PROTOCOL.md) for the bounds and conditions for refusing a resume.

### Security

- Godot rc: harness code could replace a script's source and so run any code in the game's process. A GDScript has its source under a second property, `script/source`, which the engine doesn't list with the class, and rc looked only at that list. Writing it reloaded the script, and the reload ran its static initialisers. It worked on a script of the project, and on the script of a node or a dictionary value through a property path, in every release up to 0.3.3. An export with compiled scripts is not affected. Of a script object rc now reaches only what the script declares, whatever the engine calls the rest: its static functions and variables and its constants, inherited ones too. Reading or describing a script no longer gives its source. A misspelt member of a script object is therefore answered as refused, not as missing. As with every rc refusal, this is defense in depth, not a boundary.
- `cluewren connect claude`: when Claude Code's command is an npm shim, a `node` program in the folder that `connect` was run from could start instead of the installed one. The shim now looks for it on `PATH` only.

## [0.3.3] - 2026-12-28

Install the command and plugin together. After upgrading from 0.3.0, 0.3.1 or 0.3.2, run `cluewren connect claude` or `cluewren connect codex` again only if the command's folder moved. This release uses protocol 2.

### Added

- Godot: `--cluewren-project=<folder>` (after `--`, with `--cluewren-connect`) gives an exported game the folder of its project, as `-CluewrenProject` does for a built Unity game. An exported Godot game knows no folder of its own, so it advertised none, no run took it, and it waited for its connect timeout. Without the flag, or with a folder that holds no `project.godot`, it now says so and exits with code 1 at once.

### Security

- Godot rc: a string argument naming one of the addon's own scripts was refused only by the paths that begin with the project's folder as the engine names it. A path that reaches the folder another way (a network share, a junction, a substituted drive, a short name) was passed on to the game's method. The addon's folder is now refused by its name under any root, as `.cluewren` is.
- Godot rc in an exported game: a copy of one of the addon's scripts was not recognised, as an export holds scripts compiled and without source. One in the export is recognised by its compiled file, and one on disk by its source when it is the version in the given project.
- Godot rc in an exported game: Godot looks in the working directory for a `res://` file that the export doesn't hold, so rc could load a resource from there, and a level could be opened from there. Only what the export holds is loaded.
- Godot rc: harness code could give a node's `scene_file_path`, or the scenes of a `MultiplayerSpawner`, a path outside the project. The engine opened that scene later and its script ran: when the node was duplicated, when a restart without a level reopened it as the scene playing (in a game whose first scene has no file), and when a spawner made its node on a client. rc refuses to set either; reading them is still allowed. A restart without a level opens only a scene of the project (in an exported game, of the export) or a plain `user://` path, and is refused otherwise. A `:` at the end of a property's name (as in `script:`), which the engine ignores, also got a write past the refusals made by that name; the check ignores it too now. As with every rc refusal, this is defense in depth, not a boundary.
- Godot rc: harness code could have the engine do later what rc refuses to do itself, in four ways, and rc refuses each now. An `Animation`'s track paths and keys: a value track sets any property by name and a method track calls any method. The `advance_expression` of an `AnimationNodeStateMachineTransition`, which an `AnimationTree` runs as an `Expression`. A `RichTextLabel`'s text and its BBCode switch, as an `[img]` tag loads any path (a resource outside the project ran its script), and `Translation` objects, whose messages such a label shows. `PackedScene` data (`_bundled`), which sets any property by name on the nodes the scene makes next. A write into a dictionary property, such as `_bundled:names`, was also taken for a read of that property, though the engine sets the property again; it counts as a write of it now. So do two more spellings: a `:` before the name (`:text`, `:script`), which got past the refusals on an object with an unnamed property group, and `bbcode_text`, the old name of a `RichTextLabel`'s text. A harness can still read all of these but a `Translation`, play an animation, set a label's plain text with `clear` and `add_text`, and look up a text with `TranslationServer.translate`. This too is defense in depth, not a boundary.
- Godot rc: harness code had three more ways round what rc refuses, and rc refuses each now. `JSON.to_native`, which any `.json` file of the project gives access to: it makes objects, so it loaded a script outside the project, which ran, and made objects of classes rc refuses. The whole method is refused, with `allow_objects` false too. An `InstancePlaceholder`: it keeps every property that its class has no setter for, and sets it by name on the node it makes next, a `LinkButton`'s `uri` for one. A `VisualShader`: the text of its nodes, such as an expression or the name of a parameter, goes into the shader's code, so rc reaches no `VisualShaderNode`, be it as a target, an argument, a value or a step of a property path, and writes none of the shader's own properties under `nodes/`, which set the same text; a name under `varyings/` went into the code unchecked; and `replace_node` makes an object of any class it is given by name. A harness can still read and write JSON with `parse_string` and `stringify`, set a placeholder's own properties such as `process_mode` and have it make its node with `create_instance`, read a visual shader's properties, assign the shader to a material, and set its parameters with `set_shader_parameter`. This too is defense in depth, not a boundary.

### Fixed

- An exported Godot game listed none of its scenes and found none by name (`--cluewren-map`, `restart_level`, `game.Restart`), as an export keeps a converted scene under another file name.
- An exported Godot game could not write `.cluewren/export/summary.txt`, which the brain would have waited 90 s for. It no longer tries, and its `session` answers carry `export_state`, so a run uses the summary the editor wrote, or goes on at once without one.
- `start_run` on a built Unity game whose project has no `.cluewren/export` waited 90 s for one before it answered (102 s and about 116 s in two runs). Only the editor writes the export, so the brain no longer waits when the plugin's hello says it is a game running without the editor, on Unity and on Unreal plugins that send no `export_state`. An export the Unity editor left in the project is used as before. A Godot game run from its project's folder with the connect flag writes its summary itself after the welcome, so it is still waited for.
- Texts that named the editor where the game may be a built one: the opening of a run, the briefing's level section, `start_run`'s answers when nothing connects (which name `-CluewrenConnect` and `CLUEWREN_PLAYTEST` for a Unity build and `--cluewren-connect` and `--cluewren-project` for a Godot export), and the usage text and progress lines of `cluewren run`.

### Documentation

- README.md gives the steps for playing a built Unity or Godot game, and says that `cluewren run` writes no `report.json`.
- docs/PROTOCOL.md documents `-CluewrenProject=<folder>`, which built Unity games have read since 0.2.0: the folder of the game's project, for a build whose project is not where it was at build time. Without it such a game advertises no folder and no run takes it.

### Tested

- A built Unity game against the real `cluewren` command, which 0.2.0 listed as not verified: a 6000.6.12f1 Windows player (Mono, not a Development build, `CLUEWREN_PLAYTEST` defined, started with `-CluewrenConnect`) was played end to end with the released 0.3.2, by `cluewren run` and by an agent through `cluewren mcp` (report.json written, outcome CONFIRMED). The same game built without the define did nothing with the flag: no advert, no connection.
- `start_run` on a minimal player built the same way, with no `.cluewren/export` in its project: 91.8 s with 0.3.2 and 0.9 s with this change. With the project folder moved after the build, no run took the game without `-CluewrenProject`, and one did with it.
- An exported Godot game against the real `cluewren mcp`: a debug export for Windows of a minimal GDScript project, made with Godot 4.7.2 and its official export templates. With the released addon no run took it (`start_run` failed after 60 s). With `--cluewren-project` `start_run` took 4.1 s without a summary in the project and 1.5 s with one, `probe`, `snapshot`, `restart_level` to another scene and back and `check_harness` worked, and an episode was played to its end. Its harness had one option, so the decision model was not asked. A release export did nothing with the flags.
- The Godot addon's test also runs from an exported pack.
- Still not verified: IL2CPP builds of Unity games, exports of Godot C# projects, an exported Godot game played with the decision model, and built Unreal games against the real command.

## [0.3.2] - 2026-12-28

Install the command and plugin together. After upgrading from 0.3.0 or 0.3.1, run `cluewren connect claude` or `cluewren connect codex` again only if the command's folder moved. This release uses protocol 2.

### Security

- Harness code and the game session on Unreal: harness code may ask only for a restart of the session, but it could also stop or start play in the editor (a start refreshes the Blueprint export too) or ask for the status. The brain checked the request's `action` and `map` and passed on every field as sent, and the Unreal plugin reads field names without regard to case, so `{"action": "restart", "Action": "stop"}` was a restart to the brain and a stop to the plugin. The brain took the answer for a restart's as well and marked the episode as begun although the level had not started over. A `Map` got past the brain's check of `map` the same way; the plugin's own check still refused a level under .cluewren. This gave harness code no way to run code outside its sandbox or to reach files. Unity and Godot read field names exactly and were not affected. The brain now writes the arguments itself: `action` as restart, the `map` it checked, and `fresh` when it is true or false. Any other field is dropped without an error.

### Fixed

- Godot harness guide: it said that a restart in the editor starts a new game process. The running game reopens the scene, and autoloads keep their variables; a restart with `fresh` starts a new process.

## [0.3.1] - 2026-12-22

Install the command and plugin together. After upgrading from 0.3.0, run `cluewren connect claude` or `cluewren connect codex` again only if the command's folder moved. This release uses protocol 2.

### Added

- Plain-child sandbox downgrade reporting: when harness code runs in a plain child process under `CLUEWREN_SANDBOX` unset or `auto`, the downgrade note is also written as one line once per run to the server's standard error (`cluewren: <run folder>: <note>`), since an agent may not pass the note in tool results on to the user. report.json records `sandbox` (`"appcontainer"`, `"process"`, or null when no harness code ran) and `sandbox_note` (the note, or null). Defaults are unchanged (`auto`; `CLUEWREN_SANDBOX=required` refuses to run harness code without the container).

### Security

- Unreal remote calls (rc), defense in depth: on UE 5.9 rc refuses the engine's AI tool registry (`ToolsetRegistry`), by its module and by its class name. Its `ExecuteTool` runs any registered tool by name with the editor's rights, the shell, file, Python and console command tools among them; the plugins that register them are enabled by default in 5.9, and the registry's module is a runtime one there (an editor module in 5.8, which rc refused already). `OpenColorIOConfiguration.SetConfigurationFile` is refused as the write to the property it sets is. A function a class inherits, and a property it inherits that is read or written by name, is judged by the class that declares it: a native class of another module does not bring into reach those of a refused or editor module.

## [0.3.0] - 2026-12-14

Install the command and plugin together. Run `cluewren connect claude` or `cluewren connect codex` again to update the frame reader instructions. This release uses protocol 2.

### Added

- The Unreal plugin builds with Unreal Engine 5.9 on Win64. The plugin zip contains source for 5.8 and 5.9.
- The `frames` tool accepts `frame_run` to select the recording when two runs share a folder. Pass the value from the run to the frame reader.

### Security

- Unreal remote calls refuse editor Python tools, the movie render pipeline, Texture Graph, writes to the OpenColorIO configuration file path, and the clipboard functions introduced in UE 5.9.

- Godot invite check: the addon hands the invite's path to its PowerShell owner check as base64 data and writes no part of it into the script. Windows PowerShell 5.1 ends a single-quoted string at U+2018 to U+201B as it does at `'`, and only `'` was escaped: with one of them in `%LOCALAPPDATA%` (a profile folder named with a typographic apostrophe) the script did not parse and every invite was refused as "isn't owned by this user", and what followed that character in the path was read as script. Unity and Unreal check the owner without PowerShell and were not affected.
- Godot remote calls (rc) and files outside the project: Godot keeps a ".." at the start of a `res://` path and reads the file it leads to, so an rc target or object argument such as `res://../../x.json` loaded a JSON, `.tres` or script file outside the project, and its existence could be asked. rc loads a file only by a `res://` path as the engine spells a file of the project (no ".", ".." or empty part, no backslash; "::" only before the name of a resource built into that file), a `uid://` path and a script class name through the same check; any other spelling is answered with status 403 and the same reason whether it names the target, an object argument or the value written to an object property, and nothing is asked about the file, called or written. That holds for another spelling of a file inside the project too, which Godot simplifies and rc loaded before: `res://meshes//a.tres` and `res://./meshes/a.tres` are refused, and `res://meshes/a.tres` is the spelling to send. `transforms` and `watch` resolve nodes only and load nothing. The refusals are defense in depth, not a boundary; a junction or symbolic link inside the project is followed as before, and so is what the project itself remaps a path to (translation remaps, `.remap` files, import metadata).
- Unity rc refusals (defense in depth, as SECURITY.md says of every rc refusal): rc reaches a type only when its assembly was loaded from a file the player for the active build target is built from: the project's player script assemblies, the engine's runtime modules, and precompiled plugins the plugin importer gives that player (define constraints included). Before, any assembly whose name did not start with `Unity`, `System` and a few others counted as the game's code, so a precompiled editor-only DLL was in reach: with `com.unity.collab-proxy` installed, `Codice.Utils.CmdRunner.ExecuteCommand` in its `unityplastic.dll` (a process launch) and its file helpers, and the editor's own tooling DLLs. Test assemblies and assemblies only the editor compiles are refused by the same rule; a player-compatible precompiled `Unity.*` DLL, refused before, is in reach.
- Unity rc refusals: a member with a pointer, `IntPtr` or `UIntPtr` anywhere in its signature is refused, and so are Unity's namespaces named `Unsafe` (`Unity.Collections.LowLevel.Unsafe`, `Unity.Jobs.LowLevel.Unsafe` and the like). `UnsafeUtility.Malloc`, `MemCpy` and `ReleaseGCObject` were callable: memory exhaustion, or a crash of the editor from a null pointer.
- Unreal remote calls (rc), defense in depth ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)): a call is judged by what the function is, not only by a list of names. Of the functions the engine and its plugins declare, rc calls those Blueprints can call, and none that is a console command (an exec function) or an RPC: `PlayerController.ServerExec`, which ran any console command, and `CheatManager.BugIt`, which wrote a screenshot to a path made from its argument, answer 403, as do the engine's cheats (`God`, `Slomo`...) and its client and server RPCs. A function that takes any object and the name of one of its properties is refused whichever library declares it: the array, set and map libraries' `Set...PropertyByName` (which copied a value of another type as the named property's type and could crash the editor), `SetEditorProperty`, `ResetEditorProperty` and `EditTextPropertySourceString` join KismetSystemLibrary's family, as do those that take the name as a string (the Remote Control plugin's `ApplyColorWheelDelta`). On a config class's default object, and on GameUserSettings and EnhancedInputUserSettings objects and the objects they own, only static functions and getters (const or pure) are called, and those objects are not written: `InputSettings.SaveKeyMappings`, `GameUserSettings.ApplySettings` and a key profile's `ResetToDefault` no longer change the user's settings. The game's own functions, in Blueprints, in the project's modules and in plugins in the project's folder, stay in reach as before.

### Fixed

- Unreal 5.9 builds use the engine FX headers without requiring Cascade. Map exports format large-world coordinates as 64-bit integers.
- The Unity test project declares its PlayerSettings serialization version so Unity 6 can load its input configuration.
- Unreal `ui_act` drag in a game that renders: the events went straight to two user widgets, so a panel that takes drops for its slots answered "didn't take the drop" for a drop on a slot, the source was asked for a drag whatever its press answered, the drag operation's Dragged never fired and IsDragDropping was false. Slate now routes the drag as a mouse drag within one frame, without moving the user's cursor: the press, the drag detection, enter, leave and over, the drop offered up the widget path until a widget takes it, and the operation's Dragged, Drop or DragCancelled. A press that starts no drag is let go without a release reaching any widget, so neither a button pressed by it nor one beside it that clicks on release is clicked, and whatever the drag leaves held (capture, a cursor lock, high-precision mode, the pointer's position) is let go. A drag is refused before any press while a modal window is open, a mouse button is held, the mouse is captured, the game is in exclusive fullscreen, or the button under the source's middle clicks on the press. Without rendering (-nullrhi) the events still go straight to the widgets. Covered by a test that plays in a rendered editor (`eng/test-plugins.ps1 -Rendered`).
- Unity `ui_act` drag: the drop target's handler was given no dragged object (`pointerDrag` null) and the source's position, so a typical inventory's `OnDrop` did nothing or threw a NullReferenceException that was reported as the game's error while the drag was answered as done. The drag now sends the input module's events in its order with the dragged object, the target's middle and a hit on the target, the release over the target is not a click, and a source with no drag handler, a target with no drop handler, a target within the drag threshold or a scene without an EventSystem is answered 400 before any press.
- `start_run` failed with "The run didn't start: Access to the path ... is denied" when a folder of the project could not be listed: a Godot project at a drive root, a junction whose target is gone, a folder this user may not list. The search for the request's words in the project is best effort: such a folder is left out and the rest is searched, and a junction or symbolic link inside the project, to a folder or to a file, is not followed. Files that OneDrive or another cloud service keeps in sync are searched like any other, except a file or folder kept only online, which is left out rather than downloaded. When anything was left out, a file kept only online, a file that could not be read or is over 2 MB included, the briefing says "not in the files searched" where it says "not in the project" after a complete search.
- Harness kit, game time going back: Godot starts the game's time over on a scene change and Unreal with each new world, and the runtime's clocks assumed it never went back. After such a change, an option held back after failing at once was not offered again until the new level's time passed the old one, and an option's `MaxSeconds`, the episode's time limit, `StallSeconds` and `StepSeconds` did not fire until then either (only the wall-clock deadline ended the episode); `Wait`, `Melee`, `Shoot` and the research trials lost their timing as well. These now count the game time played, which goes on across the change. The trace still gives the game's own time.
- Harness kit: an exception thrown by the harness's `Facts` ended the run with "The runtime failed", no summary and the option still running. It is reported as an error, and the observation without its "_" keys is used in its place.
- Harness kit: keys held by `Idle` stayed held, renewed every tick, through the option that ran next. They are released before the option's first step.
- Harness kit: a change of the legal options that came while a question to the decision model was in flight was taken as asked about, so a new option was not offered until the running option ended. The change is asked about once the answer is in.
- Harness kit: when the options of the current plan step were all held back after failing at once, the step offered every legal option, so another step's option could start without a decision, and a plan mismatch was reported for a plan that names its options correctly. The step waits for its own options; urgent options are still offered.
- Harness kit: an executor that awaited two controllers at once ended the harness process. The option fails with "two controllers ticked at once: await one, then the other".
- Harness kit: a `Teardown` that waited or pressed keys through `game.Tick()` failed with an OperationCanceledException when an option had run in the episode.
- Harness kit: `Sees` given several actors of the same name asked the game for one thing only, bound its answer to the last of them and never reported the others. Actors are told apart by their paths.
- Harness kit: `Melee` returned success ("target gone") when the player could not be read, as after the player died. It fails with "can't read the player".
- Harness kit: `Call` reported a call the game refused as state written directly, so `CallAny` reported every name it tried. A call is reported once the game ran it, or when it failed in a way that may have run it (an error in the game's function, a lost answer).
- Harness kit: with a camera that does not pitch, the mouse's vertical sensitivity was measured again every half second inside controller steps, which slowed them and flicked the view. An axis that does not turn the view while the other does is measured three times at most and then left unmeasured until `Restart`, a new level that starts the game's time over, or the harness's own `CalibrateLook` call; meanwhile `Turn` and the controllers send it nothing.
- Godot: `key` with mode `release_all` (what `stop` and an abandoned call send) ends a `move` still going; its movement keys were pressed again on the next frame for the rest of the move's seconds.
- Godot: an argument of the wrong kind (an object where a number is read, a number where a list is) is answered with status 400 and the name of the argument, for the game's ops and for rc parameters and property values. It stopped the addon on a script error: the request got no answer and the error was reported as a finding of the game's. Numbers are JSON numbers and flags JSON booleans for the ops (rc still reads a number from text); a null argument counts as not given; a `view` with a negative `max_count` is empty.
- Godot: findings are counted per session of the brain's, and errors logged while no session was on are not reported to the next one. An error an earlier run had reported came back only at its 10th, 100th or 1000th occurrence.
- Godot: `MouseWheelAxis` releases the wheel button it presses; an action bound to the wheel stayed pressed.
- Godot: an infinity in an answer leaves as null, as NaN does and as on Unity and Unreal; it was written as `1e99999`.
- Unity: `key` with mode `release_all`, which is all the brain sends when a harness is stopped, lets go of everything held, also an action held through the `input` op and the keys of a `move` still walking, and ends that `move` (it answers with what it moved). Before, only holds made through the `key` op were let go, so an `input` hold stayed until the editor disconnected and a `move` went on pressing for its remaining seconds.
- Unity: a key name that is a comma list (`W, A`) is answered "Unknown key". It was read as the two values or-ed together, so another key was pressed, and a value no key has could set a bit outside the keyboard state.
- Unity: `pause` with `paused: true` pauses again when the game's own code set the time scale back after an earlier pause, and `paused` in answers and heartbeats follows the time scale. Before, the second pause did nothing and answered `paused: true` while the game ran.
- Unity: the player chosen with `context {player}` is forgotten when a new session begins and when play mode is entered, instead of being used by later runs.
- Unity: findings are counted per session of the brain's. A run that began while play mode went on from the run before got no finding for an error, hitch or object problem that run had already reported, until its 10th, 100th or 1000th occurrence.
- Unity: a built game started with `-CluewrenConnect` keeps running while its window is not in front, as it already did once connected. With Run In Background off in Player Settings, an unfocused game stopped before reading its invite: the run did not start, and the game did not exit with code 1 at the connect timeout.
- Unreal: a name, object path or value text of 1024 characters or more from harness code (an rc function, property or object, a `key`, a class to `find`, a name or path argument) stopped the editor with the engine's "FName's 1023 max length exceeded" check. Such a text is answered as not found or not convertible. A string argument of that length is refused (403) where an engine function makes a name of it: a function that answers with a name or a soft path (`KismetStringLibrary.Conv_StringToName`, `MakeSoftObjectPath`), or a parameter the function names as one (its name has the word Name, Key, Tag, Path, Type, Class or Label). Other long strings, to `PrintString` and to the game's own functions, are passed as before.
- Unreal: a list or an object given to rc for a string, name, text or soft reference (an argument or a property value), or as an element of `objects` to `transforms` or `watch`, is answered with status 400. It was taken as an empty text and the call or write went ahead, and the engine's "Json Value of type 'Object' used as a 'String'" error was reported as a finding of the game's. Null still reads as empty.
- Unreal: `ui_act` with action `set` answers status 400 for a `value` that is not a number or a `text` that is a list or an object, and a slider given no `value` keeps the value it has. The engine's LogJson error for such a value, and before Unreal 5.6 for one not given, was reported as a finding of the game's, and the slider was set to 0.
- Unreal: an rc argument or property value of an interface type is refused, as an object one is, when its path names nothing ("Object <path> does not exist") or an object that does not implement the interface ("<name>: <path> does not implement <interface>"). Both were taken as success, the first with no object at all.
- Unreal: compiling a Blueprint while a run was connected and the game was playing could crash the editor: the property detectors (clamp, over_max) kept pointers to the class's properties, which a compile frees. A class's checks are worked out again when its properties were rebuilt.
- Unreal: `key` with mode release_all, which the brain sends when a call is stopped or its child is gone, let go of the keys of `key` only. It also stops the actions `input` holds (which the engine kept injecting, across a lost brain too), releases the keys held through `legacy:` mappings and ends a `move` under way; a lost connection does the same and also lets go of a quick press (`game.Press`) that is still down.
- Godot rc: a call with fewer positional parameters than the function needs, more than it takes, or a non-static function called on a script (a `res://` script or a class name) was answered as done with a null `ReturnValue`, and the engine's call error became an engine-error finding against the game. Such a call is answered with status 400 ("missing parameter", "takes at most N parameters", "is not static") and nothing is called, as on Unity.
- Godot rc: an object argument or an object property's value whose path names nothing (a node, autoload, class name or `res://` file that isn't there) was passed as null and the call or write went ahead. It is answered with status 400 "Object <path> does not exist", as on Unreal and Unity; an explicit null or "" is still taken as no object, and a value that is not a path (a number, a list) is answered 400 too.
- Godot `view` and `watch`: every mesh a look named was kept alive for the rest of the play session, so a game that rebuilds its meshes (trails, ropes, terrain chunks) grew in memory for as long as it was watched. A mesh the game lets go of is freed.
- Godot `ui_act` drag: the plugin called the source's `_get_drag_data` itself, outside a drag, so a game that sets a drag preview there as the engine's documentation shows logged an engine error (an engine-error finding against the game) and kept the preview node, and the drag's begin and end were never sent. The drag goes through the viewport as the mouse makes one: the engine starts it, drops on the control under the target's middle and tells the source whether the drop was taken, so a slot that gives up its item for the drag and takes it back when the drag fails keeps one copy. A target under another control is answered 400 naming that control; a control that can't start a drag is answered 400 without being pressed, and one whose `_get_drag_data` gives nothing is let go, canceled, off itself, so a button that acts on release doesn't act (one that acts on the press has acted). Every event goes into the game's window, so a drag in a SubViewportContainer (Godot 4.4 and later) or from an embedded Window to the main window is completed as in 0.2.0, instead of a 400 that named a control as covering the target. The control under the source's middle decides, as for the mouse: a child that gives the drag data is dragged, and a source under another control is answered 400 naming it before any press. Selected text in a LineEdit (all of it selected) or a TextEdit (under the middle), and a TabBar that rearranges its tabs, can be dragged. What the plugin can't drag is answered 400 before any press with the reason: a window that doesn't embed subwindows, a UI drawn as a texture (a Window under one included) or in a window of its own, and on Godot before 4.4 any SubViewport. A slot flush with an embedded Window's right edge or corner is dragged (the move past the drag threshold stays inside the window instead of its resize band), and a target the game takes out of the tree while the drag starts is answered 400 with the press let go, not left held. The target's `_can_drop_data` and `_drop_data` are given the system pointer's position, not the target's middle, so a target that places a drop by its position can misplace it; KIT.md says so.
- Unreal `ui_act` and `pointer` on UE 5.3 to 5.7: the click, right-click, double-click and drag events, and the pointer's move, gave the widgets a set of pressed buttons that was freed once the event was made (the engine keeps a pointer to it before 5.8), so a widget that asked which mouse buttons were down read freed memory: a wrong answer, or a crash of the editor. The events' buttons last as long as the game. UE 5.8 keeps its own copy and was not affected.
- Godot `ui_act`: an id from an earlier listing was acted on although its control was no longer on screen. A button hidden since the listing (a pause menu closed by its Resume) was clicked through: the mouse pressed whatever was now at that spot, the hidden button's `pressed` was emitted and the answer was ok; a control taken out of the tree but kept failed with no answer, or with an engine error for a drag. Such an id is answered 400 "no element <id> on screen", as on Unity and Unreal, and a control rebuilt under the same id is the one acted on. A drag whose target the game took out of the tree while the drag started says so, or, when its id now names another control, that the target is no longer the control the drag started toward. A control in a SubViewport whose SubViewportContainer (or anything above it) was hidden after the listing counted as on screen, since the engine stops a control's visibility at a SubViewport: the listing and a later id now ask the same question, and a control in a SubViewport is on screen only while the SubViewportContainer that shows it is.
- Godot `ui` and `ui_act`: a control counted as off screen when any hidden or transparent node was above it, although the engine stops a control's visibility and modulate at a CanvasLayer, a Window or any node that is not a CanvasItem. A button on a CanvasLayer HUD under a hidden or transparent player node, in a Window under a hidden Control, or under a plain Node under a hidden Control was left out of the listing and answered "no element <id> on screen". The listing, a later id and the HUD detector follow the engine's own rule.
- Godot `ui`, `screen` and `ui_act`: a stock dialog's (AcceptDialog, ConfirmationDialog) message and buttons were never listed, so its OK and Cancel were answered "no element <id> on screen": the engine keeps them in internal children, which a script's walk doesn't see. They are listed under the dialog's name, as <Dialog>.OK, <Dialog>.Cancel, an added button by its text and <Dialog>.Text, and can be clicked. A control on a CanvasLayer in a hidden Window, and one in a SubViewport no SubViewportContainer shows (a UI drawn as a texture), counted as on screen; they are not listed.

## [0.2.0] - 2026-11-16

Cluewren 0.2.0 is a protocol 2 redesign with per-editor adverts and invites, a unified `.cluewren` project folder, tightened harness rights, the `stop` tool and call cancellation, cross-process frame access, and updated decision model kit names.

### Security

- Editor rendezvous and refusals ([ADR 0017](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0017-editors-advertise-and-the-brain-invites.md)): Open editors write advert files (`%LOCALAPPDATA%\Cluewren\editors\<pid>.json`) with no secrets. The brain selects an editor matching the run's project by disk identity, binds the run to that folder, and writes a private invite file (`%LOCALAPPDATA%\Cluewren\invites\<editor pid>.json`) readable only by the current user (retrying invite deletion if open, and leaving admin adverts alone). The editor connects out to loopback with a per-run secret handshake; processes with a connect flag prepare themselves before validation (scene, capture, advert) but open no socket or input devices before a verified welcome. A close with status 1008 alone is read as the refusal in all three plugins (unknown codes shown only if matching `[a-z0-9_]{1,32}`). In Godot, invites are told apart by modified time and size without being read; the brain gives a replacing invite a later second. Unity resumes only across its own script reload; any other lost socket ends the session. In all plugins, a new session drops unfinished work and captures in flight.
- Harness rights and evidence ([ADR 0018](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0018-what-harness-code-may-touch.md)): In the AppContainer, the harness child can read its run folder and load what is there, and write only under `.cluewren\runs\<id>\work`. The container is kept once it has worked (cannot fall back to a plain child after a contained child has answered), and `carry.json` left in work is read only after the first answer and ignored if invalid. Which pictures belong to an episode is decided by the brain (from level restart or call start to return; child marks cannot alter the boundary). Decisions count toward the report's gate only when the decision model's answer gives an offered option probability above zero; the gate uses the smaller of the brain's count and the harness's count.
- Op forwarding filter ([ADR 0018](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0018-what-harness-code-may-touch.md)): The brain forwards to the game only allowed operations (rc, find, transforms, pose, movement, view, watch, screen, ui, ui_act, key, input, move, pointer, pause, context, levels, ping, and session with action restart). Recording, capture, detectors, timestep, and session start, stop, and status are the brain's own. Disallowed requests are answered with status 403 ("<op> is refused: harness code may not send it") while the session continues; disallowed messages expecting no reply are dropped.
- Stopping and call cancellation ([ADR 0018](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0018-what-harness-code-may-touch.md), [ADR 0021](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0021-a-second-process-reaches-frames-and-a-call-can-be-stopped.md)): The `stop` tool and client cancellation act on calls that play (`probe`, `check_harness`, `run_harness`). Calls still going that cannot be stopped receive "<tool> is still going and can't be stopped: call wait."; calls already ended receive "<tool> has ended: call wait for its result."; stops arriving during compile or startup answer "Stopped before it began."; cancelling `wait` stops the play it waits for. Stopping does not rest on the child: the brain sets a 15 s limit before asking the child on another thread, then ends the session, releases keys, and pauses the game.
- Remote call folder and addon protection ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md), [ADR 0019](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0019-one-folder-in-the-project.md), [ADR 0023](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0023-the-data-folder-is-refused-by-its-name.md)): Remote calls (rc) and restart levels are refused with status 403 on all engines when a path segment names the data folder (".cluewren", stream notation, or a name shaped like its 8.3 short name, such as CLUEWR~1); every string is checked without pre-filtering, nothing the string names is opened or resolved, and links into the folder from outside are left to the user. Harness-chosen maps must be one of the project's levels (Unreal: an allow-list checked against the project's levels in the asset registry, the engine given the name found there; anything else, such as options like "?listen", is answered 404 without file or network access). Godot also refuses `res://.godot/` and its own addon scripts by path text under every spelling and scripts by source in memory.
- Network and endpoint validation ([ADR 0020](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0020-decisions-behind-names-of-their-own.md)): `TYPESAFE_BASE_URL` must be an https address of a host alone (no user, password, path, query or fragment); the decision client follows no redirects, so the key goes only to the configured address. No plugin's WebSocket client follows an HTTP redirect; Unreal's socket also disables credentials and cookies.
- Systems other than Windows: The Linux bubblewrap sandbox has been removed. On non-Windows systems, harness code runs in a plain child process with a note under `CLUEWREN_SANDBOX=auto` (or unset), and is refused under `CLUEWREN_SANDBOX=required`.

### Changed

- Compatibility and upgrade: Protocol 2 redesign with no backward compatibility with 0.1.x in either direction. The `cluewren` command and engine plugins must be of the same release (0.2.0 with 0.2.0); plugins of a different release are refused.
- Advert and invite rendezvous ([ADR 0017](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0017-editors-advertise-and-the-brain-invites.md)): Replaced `brain.json` with per-editor adverts and per-run invites. Multiple editors can remain open at once, and concurrent runs on different projects can execute simultaneously. An editor already in a run of another agent session is refused with a message that says so. Folders are matched by disk identity (volume serial and file id), allowing junctions, subst drives, and 8.3 aliases to match.
- Unified project folder ([ADR 0019](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0019-one-folder-in-the-project.md)): All three engines use `<project>\.cluewren` containing `memory\`, `runs\`, `export\`, and a `.gitignore` holding `*`. Replaces `UserSettings/Cluewren`, `Library/CluewrenCodex`, `.godot/cluewren`, `.godot/cluewren_codex`, `user://cluewren_codex`, `Saved/Cluewren`, `Saved/CluewrenCodex`, and `Saved/Logs/CluewrenCodexExport.log`.
- Stop tool and call cancellation: Added the `stop` MCP tool: acts on probe, check_harness, and run_harness, releases keys, and pauses the game; wait then gives what the call produced until then. For another call still going, stop answers "<tool> is still going and can't be stopped: call wait."; for one already ended, "<tool> has ended: call wait for its result."; stops arriving during compilation or child startup answer "Stopped before it began." Client call cancellation (notifications/cancelled), including cancelling wait, stops active play the same way ([ADR 0021](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0021-a-second-process-reaches-frames-and-a-call-can-be-stopped.md)).
- Frames from a second process ([ADR 0021](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0021-a-second-process-reaches-frames-and-a-call-can-be-stopped.md)): When an agent's subagent starts its own `cluewren mcp` in the same working folder (as Codex does for the frame describer), its `frames` requests are answered by the process holding the run over a user-only named pipe named after the folder's identity on disk. Frames remain in memory and are never written to disk.
- Decision model configuration ([ADR 0020](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0020-decisions-behind-names-of-their-own.md)): Added `TYPESAFE_MODEL` (default `jev-1.13.0`) and `TYPESAFE_BASE_URL` (default `https://api.typesafe.ai`; must be an https address of a host alone: no user, password, path, query, or fragment), configurable via environment variables or `%LOCALAPPDATA%\Cluewren\keys.env`.
- Harness kit names ([ADR 0020](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0020-decisions-behind-names-of-their-own.md)): Renamed public kit types to `Decision`, `DecisionRequest`, `YesNo`, and `IDecider` (from `JevDecision`, `JevRequest`, and `Noul`). The kit version is recorded in `.cluewren\memory\kit.txt`.
- Engine plugin flags and autoload: Connect command-line flags renamed to `-CluewrenConnect`, `-CluewrenConnectTimeout=<s>`, `-CluewrenMap=<level>` (Unity, Unreal), `-CluewrenEditMode` (Unity), and `--cluewren-connect`, `--cluewren-connect-timeout=<s>`, `--cluewren-map=<level>` (Godot), renamed from `-PlaytestConnect` and `--playtest-connect`. The brain's address never comes from a flag. Godot autoload script renamed from `playtest.gd` to `addons/cluewren/game.gd`.
- Engine builds ([ADR 0022](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0022-a-build-has-the-bridge-only-when-asked.md)): Unity player builds include the plugin runtime only when the project sets the scripting define `CLUEWREN_PLAYTEST`, Development build or not (a Development build without it no longer carries the bridge); Unreal Shipping builds exclude the runtime module, Development and Test builds carry it; Godot exports carry the addon and a release export does nothing with it; a built game with the bridge connects only when started with the connect flag.
- Refusal reporting: Plugins show a fixed text of their own for each refusal code the brain sends before the handshake completes ("Refused: <text>"), so a release mismatch or another project's run reaches the user, instead of one generic text.

### Tested

- Test suites pass: .NET 559, Godot plugin 625, Unity plugin 235, Unreal plugin 10.
- `eng/package.ps1` builds the five release assets for 0.2.0 (the app zip, three plugin zips, the SBOM, plus `SHA256SUMS.txt`).
- Godot 4.7.2 and Unity 6000.6.7f1: runs started from `cluewren run`, from Claude Code and from Codex reached their goals or verdicts; a Claude Code run on a Unity project and a Codex run on a Godot project went at the same time.
- Unreal 5.8.4: the plugin compiled for a Blueprint-only project; `cluewren run` played a minimal harness in play-in-editor; a Claude Code run reached its goal (eliminate two enemies, 147 s) and a Codex run gave its verdict (the player can jump, CONFIRMED, 112 s), both through the server registered by `cluewren connect`.
- With Codex, the frame describer subagent's `frames` call reached the run from its own `cluewren mcp` process (a verify request on Unity reported with pictures described).
- `cluewren connect claude` and `cluewren connect codex` on a real configuration, and `connect codex --approve-tools` followed by `--remove`, which left `config.toml` byte for byte as before.
- Not verified: a built game of any engine started with its connect flag against the real `cluewren` command (Unreal only against a stand-in brain in the plugin's own tests); Unity's dropping of captures across sessions with a game that renders; a Unity dedicated server build (no server module on the test machine) and Build Profile defines.
- Not measured in this release: frame rates (the Performance numbers of 0.1.1 and 0.1.2 were not taken again).

### Known limitations

- Windows 11 x64 only. On other systems there is no container for harness code: with `CLUEWREN_SANDBOX` unset or `auto`, harness code runs in a plain child process with a note that it can read the user's files and reach the network (no CPU or memory limit); with `CLUEWREN_SANDBOX=required` it is refused.
- The Unreal plugin is beta and source-only.
- Invited editors connect by themselves without asking the user.
- At most 8 handshakes are in progress at a time; another user's process on the same machine can hold them for up to 10 s each and delay an editor's connection (it cannot authenticate, learn the run's folder, or make the brain open a file).
- Godot starts `powershell.exe` once per invite file to check ownership.
- Link limits ([ADR 0016](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0016-the-link-bounds-what-a-harness-child-queues.md) bounds what the brain holds for the game per child at 16 MiB waiting plus 32 MiB kept for replay):
  - Messages that expect no reply, queued by a child before its session failed, are still delivered, and replayed on a reconnect, within those limits.
  - A status is lost while the game is 16 MiB behind.
  - The one message being written is buffered outside these counters.
- For `connect claude`, ownership is judged from what `claude mcp get` displays, and that display drops trailing white space. So an entry that runs a file named cluewren or cluewren.exe with arguments that differ from `mcp` only by invisible trailing white-space arguments cannot be told apart from Cluewren's own and is treated as Cluewren's.
- `cluewren connect codex`: the `config.toml` write is not atomic and there is no copy to go back to; on macOS/Linux (unsupported) another program is not kept from writing the file between connect's read and write.
- rc refusals are defense in depth, not a boundary ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- rc refusals add a few microseconds per remote call on Godot ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- If two agent sessions in the same folder each have a run, the second run's frames are reachable only inside its own process.
- Unmeasured as of release ([ADR 0006](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0006-autopilot-is-the-floor.md)): a comparison on an untuned Unity game; decision-model token and subscription usage.
- Issue 27: on Unreal a run started from the brain creates the play-in-editor world twice, 0.6 s apart; not re-checked in 0.2.0.
- On a Unity script reload, responses still queued or held and requests still being worked on (a move, a watch, a capture) are lost; the brain does not send them again and they end by its timeout (30 s by default). Only the waits of a session start, stop or restart are carried across the reload.
- A session is not resumed after a dropped socket: that would need the brain to acknowledge responses, which this protocol does not have.

## [0.1.2] - 2026-11-14

Cluewren 0.1.2 bounds what the brain holds for the game on behalf of a harness child, drops unread game messages past 32, reports file errors in `cluewren run` with exit code 1, measures frame rates through the editor, and checks Unreal Shipping packages.

### Security

- The link to the game is bounded ([ADR 0016](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0016-the-link-bounds-what-a-harness-child-queues.md), closes issue 19): Frames a harness child has the brain send to the game (a post, a request, a status) are taken only while less than 16 MiB waits to be written to the game. A request that is not taken fails at once, a status is dropped, and a post that is not taken ends the child's session (and kills the child, as every other violation does). The brain's own frames (releasing held input, pausing, ending a run) are always sent. The frames kept for replay after a reconnect are at most 1024 frames and 32 MiB. So what the brain holds for the game on behalf of a child is at most 16 MiB waiting plus 32 MiB kept for replay. A reconnect (an editor coming back after a script reload) that needs a request no longer kept is not resumed with a gap any more: the brain ends the connection and the run's link ("the game came back after requests it missed were no longer kept"). The editor sees a normal disconnect.
- Episode mark verification: An episode mark from the child for another episode than the one being played ends the session.
- Unread game messages: Messages from the game that nobody reads (for example a recording a harness starts under `cluewren run`) are kept to the newest 32; older ones are dropped.
- Link repairs: Requests reach the game in the order of their ids; a reconnect interrupted a second time keeps that order and does not send again a request the game says it has; a reply arriving just as its request gave up waiting is released.

### Changed

- Compatibility and upgrade: No protocol change. Brain 0.1.2 works with plugin 0.1.1 and 0.1.2; plugin 0.1.2 differs from 0.1.1 only in its version number. Upgrading the brain alone is enough; upgrading both is fine. Nothing to run again after upgrading from 0.1.1 unless the folder moved (then `connect` as before).

### Fixed

- Issue 23: `cluewren run` reports a file error while compiling or writing the harness (the run folder's bin not writable, the disk full, a file in use) with "The run couldn't use its files: ..." and exit code 1, instead of ending with an unhandled exception.
- On macOS and Linux (unsupported) the brain waits for a killed harness child to exit, as on Windows since 0.1.1. Not run: the build and test machines are Windows.

### Performance

- Unreal packaged Shipping build (Unreal 5.8, BuildCookRun, Win64 Shipping): the package contains none of the plugin's code, binaries or content. What it does contain from the plugin: two small text files inside the .pak (the descriptor `Cluewren.uplugin`, 932 bytes, and `Config/FilterPlugin.ini`, 40 bytes) and the plugin's class names as strings in the cooked script-object table. The executable holds none of the plugin's names.
- Frame rate through the editor (the way a user's playtest runs), same 900-object scene as in 0.1.1, three 22 s repetitions each, machine otherwise idle (total CPU 16-26%):
  - Godot 4.7.2, game started by the editor: the mean frame rate during a run was 6% lower in one set (550 fps without a run, 518 with) and 11% lower in the other (469 without, 418 with); median frame time +0.09 ms and +0.24 ms; the longest frame 14-19 ms against 5-7 ms.
  - Unreal 5.8, play-in-editor: 92 fps without a run, 90 with (2% lower, the same size as the drift between repetitions).
  - Together with 0.1.1's measurements (games started directly: no difference beyond noise on Godot and Unreal; Unity in the editor's play mode 164 against 159 fps).
  - Still not measured: the first seconds after connecting on Unreal while its asset export runs; a harness that records frames continuously.

### Known limitations

- Windows 11 x64 only. Linux and macOS remain untested and unsupported. On Linux, the whole file system is bound read-only so the harness can read every file the user can read, and there is no CPU or memory limit there.
- The Unreal plugin is beta and source-only.
- Project-matching limits:
  - An editor that opened its project through another alias than the agent's folder (a second junction, a subst drive, an 8.3 name) does not match textually; pass `project` with the path the editor shows.
  - An agent started in a folder that holds several game projects matches all of them; the first matching editor is played unless `project` is given.
  - One brain.json per user: a later start_run from another agent session takes the announcement over (as in 0.1.0).
  - At most 8 handshakes are in progress at a time; another user's process on the same machine can hold them for up to 10 s each and delay an editor's connection (it cannot authenticate, learn the run's folder, or make the brain open a file).
- Editors of matching projects still connect by themselves.
- Development and debug builds contain the plugin and activate only with the connect flag.
- Unreal Shipping builds contain none of the plugin's code (checked on a packaged build; the package carries the plugin's descriptor and one small config file).
- Godot starts powershell.exe once per brain.json to check ownership.
- Link limits ([ADR 0016](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0016-the-link-bounds-what-a-harness-child-queues.md) bounds what the brain holds for the game per child at 16 MiB waiting plus 32 MiB kept for replay):
  - Posts a child queued before its session failed are still delivered, and replayed on a reconnect, within those limits.
  - A status is lost while the game is 16 MiB behind.
  - The one message being written is buffered outside these counters.
- For `connect claude`, ownership is judged from what `claude mcp get` displays, and that display drops trailing white space. So an entry that runs a file named cluewren or cluewren.exe with arguments that differ from `mcp` only by invisible trailing white-space arguments cannot be told apart from Cluewren's own and is treated as Cluewren's.
- `cluewren connect codex`: the `config.toml` write is not atomic and there is no copy to go back to; on macOS/Linux (unsupported) another program is not kept from writing the file between connect's read and write.
- Unmeasured as of release ([ADR 0006](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0006-autopilot-is-the-floor.md)): a comparison on an untuned Unity game; decision-model token and subscription usage. Frame rate during a run was measured on each engine (see Performance): on Godot through the editor it was 6-11% lower; Unreal's first seconds after connecting and a harness that records frames continuously are not measured.
- rc refusals add a few microseconds per remote call on Godot ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- rc refusals are defense in depth, not a boundary ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- Issue 27: on Unreal a run started from the brain creates the play-in-editor world twice, 0.6 s apart; play then goes on normally. Not investigated.

## [0.1.1] - 2026-11-14

Cluewren 0.1.1 binds playtest runs to an editor whose project matches the agent's working folder, treats harness child input as untrusted, sets a CPU ceiling on the harness child process, removes automatic tool approval from `cluewren connect`, adds MCP tool annotations, and improves capture and path-planning performance.

### Security

- Project-bound editor connection ([ADR 0015](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0015-a-run-takes-only-its-projects-editor.md)): `start_run` announces the agent's working folder (the folder `cluewren mcp` was started in). An editor connects only if its project is that folder, inside it, or contains it. `start_run` takes an optional `project` (absolute path of the game project) for an exact match; `cluewren run` takes `--project <folder>`. The plugin decides first, from `brain.json` (`folders`, `match`), and does not connect at all for another project (no socket and none of its on-connect effects: Unreal asset export, Godot attach to the running game, Unity virtual input devices), showing in its Cluewren window: `For another project: the run is for "..." (match "..."), this project is "...".` The brain decides with authority: the editor's first message carries its project folder and a MAC over it; the brain checks the message size, then the MAC, then that the path is a rooted local path, and only then touches the file system. An unauthenticated peer gets a fixed text that names no folder. Folders are compared by file identity (volume serial and file id), keeping handles open while it relies on that identity. The verified project is bound to the run: the memory folder is created there; once the game has started, the game's own report of its project must be the same folder; a reconnect must carry the same project and engine. Unity sets up its virtual input devices only after the brain has proved itself; the Godot editor attaches to its running game only while connected.
- Harness child input treated as untrusted: The brain guarantees: a line from the child is at most 4 MiB; a line that is not JSON, a message of the wrong shape, a reply without value or error, each end the session and kill the child (the brain itself keeps running); per child the brain holds at most 512 items or 16 MiB across game requests and Jev requests being served and statuses waiting to be shown, past which the session ends; after a session ends nothing already read is delivered or forwarded and requests being served are cancelled; the child cannot send raw frames to the game (a `send` from the child ends the session). Link-side limits are not guaranteed and are tracked in issue 19.
- CPU ceiling: The harness child's job has a hard ceiling of two logical processors' worth of the whole machine. It is a ceiling, not a reservation: measured about 2.0-2.2 processors' worth alone and about 1.6 while every processor was busy; lower again when the brain itself runs in a CPU-limited job. Not set on machines with two or fewer logical processors. If it cannot be set, `CLUEWREN_SANDBOX=required` fails before any agent code runs; otherwise the run goes on and its notes say so.
- Fallback plain child created inside its job: When the AppContainer cannot be used and `CLUEWREN_SANDBOX` is not `required`, the fallback plain child is now created inside its job object; before, it started and was put in the job a moment later.
- Failed child start: A child start that fails part way releases everything it had acquired (handles, memory).
- Connect registrations and tool approvals: `cluewren connect` registers no automatic approval. `cluewren connect codex --approve-tools` writes `default_tools_approval_mode = "approve"`. An entry is Cluewren's only when it is a stdio server that runs a file named cluewren or cluewren.exe with the single argument mcp (in Codex's config.toml also dotnet with Cluewren.dll and mcp). connect never removes or rewrites anything else, never reads an entry's environment for reuse, and never prints another entry's command, arguments or environment values.
- MCP tool annotations: Tool declarations specify operational characteristics: only `wait` and `frames` are read-only; all others act on the live game or editor or write files (destructive); `start_run`, `probe`, `check_harness`, `run_harness` can reach the TypeSafe API (open world). Each tool has a title. Clients that ask before destructive tools will ask.

### Changed

- Compatibility and upgrade: Brain 0.1.1 needs plugin 0.1.1 in the game project: a 0.1.0 plugin is refused with the text "update the Cluewren plugin in this project". Plugin 0.1.1 still works with a 0.1.0 brain. Upgrade both. After upgrading, run `.\cluewren.exe connect codex` once to remove the automatic approval line written by 0.1.0. For Claude Code after moving or reinstalling the executable, run `.\cluewren.exe connect claude --remove` and then `.\cluewren.exe connect claude`; settings the user added to the old entry (for example `-e CLUEWREN_SANDBOX=required`) are theirs to add again, and an entry with such settings is removed with `claude mcp remove --scope user cluewren`.
- Connect registration: `cluewren connect` writes no automatic approvals. `cluewren connect codex --approve-tools` writes `default_tools_approval_mode = "approve"`. A plain re-run removes the line 0.1.0 wrote and leaves an approval line the user wrote. For Claude Code, registration occurs only when Claude Code has no server named cluewren; an existing entry running this Cluewren is unchanged, any other entry named cluewren is left as it is and connect says what to do by hand, and connect never moves or copies settings of an existing entry. For `connect claude`, ownership is judged from what `claude mcp get` displays, and that display drops trailing white space: an entry that runs a file named cluewren or cluewren.exe with arguments that differ from `mcp` only by invisible trailing white-space arguments cannot be told apart from Cluewren's own and is treated as Cluewren's. For Codex, connect changes only the command and args of a cluewren table that already runs Cluewren, keeping every other line byte for byte; `connect codex --remove`, and an add followed by a remove, leave every byte outside Cluewren's own table as it was (line endings included).
- `cluewren connect codex` now edits `config.toml` in place and no longer writes `config.toml.before-cluewren`: the config can hold keys in MCP env settings, and a new file does not reliably keep the old one's access rules, owner, mode, encryption or links. A backup left by 0.1.0 is not touched.
- Run project parameters: `start_run` takes an optional `project` (absolute path of the game project) for an exact match; `cluewren run` takes `--project <folder>`.
- MCP tool annotations: Tools declare titles, destructive flags, and open-world flags. Clients configured to prompt before destructive tools will prompt.
- Child runtime path: The child program folder is now `%LOCALAPPDATA%\Cluewren-child\v2\<version>`: built aside and renamed into place, held open by the running brain, and other versions under `v2` are removed at start (never one in use; leftovers younger than ten minutes are kept). Folders 0.1.0 created directly under `Cluewren-child` are not touched and stay until the user deletes the `Cluewren-child` folder.
- Child input limits: A line from the child over 4 MiB ends the session. A line from the harness child that is not JSON ends the session and kills the child (the brain itself keeps running).

### Fixed

- A tool call that raced the end of a run could act on the ended run; stopping the server waits (up to 15 s) for the call in flight; a call arriving after the stop gets a tool error.
- A way planned over several ticks is checked against obstacles seen meanwhile.
- Issue 12: The four Unity isolation tests failed in projects whose Active Input Handling is the Input Manager alone (not because of batch mode, as 0.1.0 stated), and are now reported as ignored there with the reason.
- Issue 11 and other tests no longer depend on machine speed (the kit's test fakes run on a virtual clock).
- The Godot editor dock now shows a problem as soon as it changes (it stayed on "Connecting").
- A Godot project at a drive root can connect.
- `connect claude` treated any server named cluewren as Cluewren's and replaced it.
- `connect codex --remove` could delete the last line of an unrelated multi-line string that looked like its marker comment.
- A harness child is gone before its end is reported (the brain waits for the killed child to exit, at most 30 s): before, the child could still hold the compiled harness in the run folder for a moment, so compiling again into the same run folder or deleting it could fail. Seen with `cluewren run`.
- The session's `sandbox.log` is closed as soon as the session ends; before, it could stay open for a moment (measured under load: in about 5% of sessions), so deleting or reopening it right away could fail.
- `cluewren connect` ends with a one-line reason and exit code 3 instead of an exception when it cannot write one of its files.

### Performance

- Unity frame capture: Scaling and flipping moved to the GPU; a 3840x2160 recording frame costs about 6 ms instead of 65 (main thread 6.0 -> 1.0 ms); a 4K still 110 -> 23 ms and 40 MB -> 8 MB of heap. Verified equal to the old pictures (difference at most 1 level) on Direct3D 11, Direct3D 12, Vulkan and OpenGL Core.
- Unity compile time: The IL post-processor passes over assemblies that never use UnityEngine.Input (3.0 s -> 0.5 s over 74 assemblies in the measurement).
- Godot Compatibility renderer: Frames are read back from a GPU copy at the size sent; game thread cost per recorded frame at 3840x2160 about 16 ms -> 1.5 ms. Forward+ and Mobile unchanged (already asynchronous).
- Path planning: A goal that cannot be reached no longer stalls a harness tick (worst step in the bench 462 ms -> under 40 ms); long plans continue over the next ticks; a wide arrival radius no longer enumerates its whole region (562 ms -> 0.2 ms in the measured case); walks are unchanged.
- Unreal asset export: Not changed. The Unreal asset export stays a separate editor process (moving it in-process would load assets on the running editor's game thread during the playtest).
- Frame rate with and without a run: Measured once, on one machine (Core i5-13500, RTX 4070 Ti), in a scene of 900 moving objects with a shadowed light, vsync off, three 22 s repetitions each, while other work was running on the machine, so differences of a few percent cannot be told from noise. The harness observed the pose 15 times a second, took a view every second and held movement keys; it made no decision-model call. Godot 4.7.2 (game started directly, 1280x720, Forward+): mean 307 fps without a run, 313 with. The slowest frames are longer during a run (longest frame 18-25 ms against 6-11 ms; 1% low 128-130 fps against 134-207). Unity 6000.6 (play mode in the editor, 2560x1440, Direct3D 12): mean 164 fps without a run (two repetitions), 159 with (three). Unreal 5.8 (game started with the editor executable, 1280x720): mean 112 fps without a run, 113 with. In all three the mean frame rate with a run is within the spread of the runs without one. Not measured: Godot and Unreal through play-in-editor; the first seconds after connecting on Unreal, when the plugin's asset export runs in a separate process (about 32 s in the trial); a quiet machine; a harness that records frames continuously.

### Known limitations

- Windows 11 x64 only. Linux and macOS remain untested and unsupported. On Linux, the whole file system is bound read-only so the harness can read every file the user can read, and there is no CPU or memory limit there.
- The Unreal plugin is beta and source-only.
- Project-matching limits:
  - An editor that opened its project through another alias than the agent's folder (a second junction, a subst drive, an 8.3 name) does not match textually; pass `project` with the path the editor shows.
  - An agent started in a folder that holds several game projects matches all of them; the first matching editor is played unless `project` is given.
  - One brain.json per user: a later start_run from another agent session takes the announcement over (as in 0.1.0).
  - At most 8 handshakes are in progress at a time; another user's process on the same machine can hold them for up to 10 s each and delay an editor's connection (it cannot authenticate, learn the run's folder, or make the brain open a file).
- Editors of matching projects still connect by themselves.
- Development and debug builds contain the plugin and activate only with the connect flag.
- Unreal Shipping builds contain none of the plugin's code (checked on a build; the plugin's descriptor file may still be packaged).
- Godot starts powershell.exe once per brain.json to check ownership.
- The link-side limits of issue 19: frames the child has the brain forward to the game (`post`) are not counted or limited, and the link keeps them for replay; after a child fails, frames it had already queued are still sent and are replayed on a reconnect; a reconnect that needs frames no longer held is not refused; episode notifications from the child are not checked against the brain's episode.
- For `connect claude`, ownership is judged from what `claude mcp get` displays, and that display drops trailing white space. So an entry that runs a file named cluewren or cluewren.exe with arguments that differ from `mcp` only by invisible trailing white-space arguments cannot be told apart from Cluewren's own and is treated as Cluewren's.
- `cluewren connect codex`: the `config.toml` write is not atomic and there is no copy to go back to; on macOS/Linux (unsupported) another program is not kept from writing the file between connect's read and write.
- Issue 23: `cluewren run` still ends with an unhandled exception on a file error while compiling or writing the harness (disk full, file in use).
- Unmeasured as of release ([ADR 0006](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0006-autopilot-is-the-floor.md)): a comparison on an untuned Unity game; decision-model token and subscription usage. Frame rate was measured once per engine under load (see Performance); an effect below a few percent, play-in-editor on Godot and Unreal, and Unreal's first seconds after connecting are not measured.
- rc refusals add a few microseconds per remote call on Godot ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- rc refusals are defense in depth, not a boundary ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).

## [0.1.0] - 2026-11-11

Cluewren is an MCP server (`cluewren mcp`), a skill and a frame-describer subagent that let your coding agent (Claude Code or Codex) playtest the game open in a Unity, Godot or Unreal editor through engine plugins over a loopback WebSocket. First public release.

### Added

Release assets:
- `cluewren-0.1.0-win-x64.zip`: the application binary (`cluewren.exe` and its runtime files), `LICENSE`, `NOTICE`, and `THIRD-PARTY-NOTICES.txt`.
- `cluewren-unity-0.1.0.zip`: the Unity package (unzips to `com.cranevalley.cluewren/`).
- `cluewren-godot-0.1.0.zip`: the Godot addon (unzips to `addons/cluewren` in the project root).
- `cluewren-unreal-0.1.0.zip`: the Unreal Engine plugin source (unzips to `Cluewren/`; built by the user with their engine, Win64 only).
- `cluewren-0.1.0.cdx.json`: CycloneDX SBOM of the application.
- `SHA256SUMS.txt`: SHA-256 checksums of the other release assets.

Install instructions: https://github.com/crane-valley/cluewren#quick-start

### Requirements

- Windows 11 x64 only (Linux and macOS are not supported).
- ASP.NET Core Runtime 10 (x64), which includes the .NET runtime. The .NET 10 SDK is needed only when building from source.
- Claude Code or Codex CLI.
- A TypeSafe API key for the decision model (TypeSafe's Jev). TypeSafe is a separate service with its own account, pricing and terms; Cluewren grants no rights to it.
- One supported engine: Unity 6000.0 or later, Godot 4 (tested with 4.7.2), or Unreal Engine 5 (tested with 5.8, Win64 only, needs a C++ toolchain to build the plugin, marked beta).
- No administrator rights are needed.

### Security

- Remote call (rc) refusals on every engine: The plugins refuse the same nine categories on Unity, Godot and Unreal as defense in depth. A game's own code stays reachable. Treat harness code as running with the editor's rights. See [ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md) and [SECURITY.md](https://github.com/crane-valley/cluewren/blob/main/SECURITY.md).
- Model-written C# harnesses run in a child process inside a Windows AppContainer with no network access and write access limited to their run folder.
- `CLUEWREN_SANDBOX`: Unset or `auto` runs in the container and falls back to a plain child process with no keys in its environment if the container cannot be created. Setting `CLUEWREN_SANDBOX=required` refuses to run harness code without the container (the tool call fails with the reason).

### Known limitations

- Windows 11 x64 only. Linux bubblewrap and macOS code paths exist in code but are untested and unsupported.
- The Unreal plugin is beta and source-only.
- With two editors open, either may attach to the announced brain, and a second agent session takes over the announcement (see [ADR 0010](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0010-unreal-plugin-owns-its-socket.md) and [ADR 0008](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0008-mcp-process-is-the-brain.md)).
- Unity development builds include the plugin runtime (inactive unless started for a playtest); release builds do not. Unreal Shipping builds never include it. Godot release exports carry the addon files but never activate them.
- Unmeasured as of release ([ADR 0006](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0006-autopilot-is-the-floor.md)): a comparison on an untuned Unity game; decision-model token and subscription usage; frame rate on Godot and Unreal.
- rc refusals add a few microseconds per remote call on Godot ([ADR 0014](https://github.com/crane-valley/cluewren/blob/main/docs/adr/0014-rc-refusals-on-every-engine.md)).
- Four Unity input-isolation tests fail in batch mode on the tested editors; the cause is not yet found.

### Verification

Check the SHA-256 hash against `SHA256SUMS.txt`:
```powershell
(Get-FileHash -Algorithm SHA256 .\cluewren-0.1.0-win-x64.zip).Hash.ToLowerInvariant()
```
Compare the hash with the line for that file in `SHA256SUMS.txt`.

Verify GitHub build provenance attestations:
```bash
gh attestation verify <file> --repo crane-valley/cluewren
```

Review the CycloneDX SBOM: `cluewren-0.1.0.cdx.json`.

[0.4.0]: https://github.com/crane-valley/cluewren/releases/tag/v0.4.0
[0.3.4]: https://github.com/crane-valley/cluewren/releases/tag/v0.3.4
[0.3.3]: https://github.com/crane-valley/cluewren/releases/tag/v0.3.3
[0.3.2]: https://github.com/crane-valley/cluewren/releases/tag/v0.3.2
[0.3.1]: https://github.com/crane-valley/cluewren/releases/tag/v0.3.1
[0.3.0]: https://github.com/crane-valley/cluewren/releases/tag/v0.3.0
[0.2.0]: https://github.com/crane-valley/cluewren/releases/tag/v0.2.0
[0.1.2]: https://github.com/crane-valley/cluewren/releases/tag/v0.1.2
[0.1.1]: https://github.com/crane-valley/cluewren/releases/tag/v0.1.1
[0.1.0]: https://github.com/crane-valley/cluewren/releases/tag/v0.1.0
