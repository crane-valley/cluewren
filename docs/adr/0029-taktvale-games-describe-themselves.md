# 0029 A Taktvale game describes itself to a Rust plugin

Status: accepted
Date: 2027-01-02
Amends: 0009 (a fourth engine)

## Context

0009 planned no engine past Unity, Unreal and Godot. Taktvale (crane-valley/taktvale) is our own Rust engine for
Windows, and games made on it need playtests as well.

Taktvale is a set of crates, not an editor with a scene graph. A game owns its loop, its state and the letters it
draws. No plugin can walk a scene to find what is on the screen, what can be pressed, what exists or which levels there
are: the game has to say it. What a plugin can find without the game is its window, and through the window both the
player's input and the picture.

## Decision

Place and release:
- The plugin is a Rust crate in this repository, plugin/taktvale/cluewren. It is released as
  cluewren-taktvale-<version>.zip with the brain and the other plugins, and a game keeps an unchanged copy of it, as a
  Godot project keeps the addon.
- The crate depends on no Taktvale crate. It takes the window by its handle (raw-window-handle, which Taktvale's window
  implements). Its other dependencies are the windows crate at the version Taktvale pins, and serde_json.

What the game does:
- Once: Cluewren::start with its window, its name and its project folder. It gives nothing unless the program was
  started with --cluewren-connect.
- Each frame: Cluewren::frame with a closure that fills a Scene. The closure runs only when a request needs it. The
  answer says whether the brain holds the game paused (the game then does not advance) and which level it wants started
  over, if any. Without a name in the request that is the level the run began in, as on the other engines.
- A Scene holds texts, buttons, controls, notes for the player's controls, levels, a camera, the player and things. A
  thing has a path, a class, a place, a size, and whatever state the game wants to show.

What the plugin does without the game:
- Input goes in as window messages (WM_KEYDOWN with a scan code, WM_MOUSEMOVE, WM_LBUTTONDOWN), posted to the game's own
  window. The engine reads them as it reads the player's, through the game's own bindings, and the window needs no focus.
  The user's keyboard and pointer are not touched.
- Pictures are taken of the window's client area with PrintWindow and PW_RENDERFULLCONTENT, scaled and encoded by WIC on
  a thread of the plugin's. They hold what the window draws also when another window covers it.
- The connection is a WebSocket of RFC 6455 on the standard library's TCP stream, with BCrypt for the proofs. It goes
  only to this machine, so it needs no TLS, no proxy, no redirect and no logon, and it has none. Any thread can end it
  while others read and write, which WinHTTP's synchronous handles do not allow.

Conventions: Taktvale's world has metres, +Y up and -Z forward, as Godot's, so the Kit maps both alike.

Trust:
- The plugin is in a build only when the game's Cargo feature for it is on. The feature is off by default, so a release
  build has none of it (0022). A build that has it does nothing without --cluewren-connect.
- The protocol's rules hold: the invite is checked as in the other plugins, the address comes only from the invite, both
  sides prove the secret, a refusal is shown in the plugin's own words, and a process started with the flag exits with
  code 1 when it is refused or not welcomed in time.
- rc reads what the game put in its Scene, by exact name in memory. Calls and writes are refused with 403: Rust has no
  reflection, so each would be a door that the game's author makes by hand, and a level says the same in the open.
- A level is one of the game's own list or the request is answered 404. No text from the brain becomes a path, a
  command or the name of a function.
- Input is posted only to a window of this process, which is asked again before each post: a handle can be given to
  another program's window once the game's is gone.
- One invite makes one connection. When it ends, the plugin waits for a new invite.
- The game can ask the plugin for a folder for its saves. Each program started for a playtest gets a new one, so a
  playtest neither reads nor writes the player's own. When that folder cannot be made the program ends, as a game would otherwise fall back on the
  player's.
- What the game has not answered is bounded: 1024 requests, or 32 MiB it has not read, past which the connection ends. What waits for the brain
  is bounded too: pictures are left out while 8 messages or 32 MiB wait, and the connection ends at 64 MiB.

The public proof is plugin/taktvale/first, a game of one triangle on a pinned Taktvale, with plugin/taktvale/check as
its harness: eng/test-plugins.ps1 builds it, plays it without a decision model and counts the checks. CI builds it and
runs the crate's tests, and plays nothing, as its machines have no graphics card for the engine.

## Consequences

- A game describes only what its author writes down. A text left out of the Scene is a text the playtest does not know
  of; pictures show it all the same.
- A Scene can tell more than the screen does. The Kit's guide says how to keep a player who does not know the game from
  being told.
- No export of the project: a Taktvale project is text already.
- No detectors, no move and no movement numbers: the plugin answers 400, and a harness presses the game's keys.
- The plugin does not resume a dropped session. A lost socket ends it, as in Unity outside of a script reload.
- Gamepads are not played: Taktvale reads them from the system, not from the window.

## Alternatives rejected

- The crate in Taktvale, inside taktvale-client. The input could then be typed and a game that uses the client would
  need even less code. But a protocol change would need two repositories released together, the engine would carry a
  product's door, and a game with its own loop would gain nothing.
- A crate here that depends on taktvale-shell to hand out typed events. Cargo takes a crate at two paths for two crates,
  so each game would have to patch the plugin's manifest to its own copy of the engine.
- A separate process that reads the window alone (the screen-and-input mode of 0009). It knows no texts and no state.
- WinHTTP's WebSocket, as in the Unreal plugin (0010), on threads of its own. Its synchronous calls wait without a
  limit, and the handle they wait on must not be closed by another thread. Its asynchronous calls need callbacks that
  outlive the game's objects, for a connection that never leaves the machine.
- A WebSocket crate. It brings its own HTTP, hash and random crates into every game that keeps the copy.
- SendInput: it needs the focus and takes the user's keyboard and mouse away.
- Windows.Graphics.Capture: it draws a border around the window unless the user allows otherwise, and needs Direct3D 11
  beside the game's own device. Reading back the swap chain would put the engine's graphics types into the plugin.
- A macro or derive that describes a game's structs. A playtest would see names and numbers the player never does.
