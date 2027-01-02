# Cluewren

Cluewren plays the game open in your Unity, Godot or Unreal editor, or a running game built on Taktvale, for your coding agent (Claude Code or Codex). Ask your agent to explore the game for bugs, test it and report every problem found, verify a claim about how it works or looks, or reach a goal in play.

## How it works

Cluewren itself never starts or drives a language model and holds no language model key. It is an MCP server named `cluewren`, a skill, and a frame-describer subagent. Your coding agent bills whatever you logged in with (subscription or API key).

Your agent researches the game's code, tries things in the live game, and writes a C# harness for this game and request. A fast decision model (TypeSafe's Jev) makes the choices in play inside that harness. The agent looks at frames through a frame-describer subagent that sees the frames but not the claim, then reports what play showed, with evidence.

The plugin connects out to the Cluewren process (the brain) on the same machine over a loopback WebSocket (127.0.0.1) with a per-run secret handshake, after the brain invites it.

## Requirements

- Windows 11 x64 only (Linux and macOS are not supported)
- .NET Runtime 10 and ASP.NET Core Runtime 10 (x64), two installers. The .NET 10 SDK has both and is needed only to build from source
- Claude Code or Codex CLI for agent-led playtests
- For model-driven play, a TypeSafe API key for the decision model (TypeSafe's Jev). TypeSafe is a separate service with its own account, pricing and terms; Cluewren grants no rights to it
- One supported game engine:
  - Unity 6000.0 or later
  - Godot 4.6 or later (tested with 4.7.2)
  - Unreal Engine 5.8 and 5.9 (Win64 only, needs a C++ toolchain to build the plugin, plugin marked beta)
  - [Taktvale](https://github.com/crane-valley/taktvale) (preview, needs the Rust toolchain; the 0.3.4 download does not include it, so [build from source](#build-from-source))
- No administrator rights are needed

The [Unity regression preview](docs/REGRESSION.md#try-the-chest-and-exit) runs checked-in tests locally without a coding agent or decision service. Use the command and the Unity package of the same release. The guide's example runs from a checkout of this repository.

## Quick start

1. Download `cluewren-0.3.4-win-x64.zip` and `SHA256SUMS.txt` from the [release page](https://github.com/crane-valley/cluewren/releases/tag/v0.3.4) and check the zip against `SHA256SUMS.txt`:
   ```powershell
   (Get-FileHash -Algorithm SHA256 .\cluewren-0.3.4-win-x64.zip).Hash.ToLowerInvariant()
   ```
   Compare the hash with the line for that file in `SHA256SUMS.txt`. You can also verify the GitHub build provenance attestation:
   ```bash
   gh attestation verify cluewren-0.3.4-win-x64.zip --repo crane-valley/cluewren
   ```

2. Unzip it to a folder that will stay put.

3. In that folder, run `.\cluewren.exe connect claude` or `.\cluewren.exe connect codex`:
   - `connect claude` registers the MCP server with `claude mcp add --scope user` (every project) only when Claude Code has no server named cluewren, and writes `~/.claude/skills/cluewren/SKILL.md` and `~/.claude/agents/frame-describer.md`. Any other entry named cluewren is left as it is, and connect says what to do by hand.
   - `connect codex` adds a `[mcp_servers."cluewren"]` table to `~/.codex/config.toml` (editing the file in place and writing no backup) and writes `~/.agents/skills/cluewren/SKILL.md` and `~/.codex/agents/frame_describer.toml`. On an existing cluewren table running Cluewren, it changes only the command and args, keeping every other line byte for byte. A cluewren table that runs something else, an HTTP server, or a config.toml connect cannot read exactly is left unchanged, and connect prints the lines to set by hand. `connect codex --remove`, and an add followed by a remove, leave every byte outside Cluewren's own table as it was (line endings included).
   `connect` registers no automatic approval. It records the absolute path of the binary. After moving the folder or installing a new version, run `connect` again. For Codex, a run without `--approve-tools` removes the approval line connect wrote, so pass `--approve-tools` again to keep it. Use `--remove` with either command to take them out.

4. Install the engine plugin into your project (see [Engine plugins](#engine-plugins)).

5. Put your TypeSafe API key in place. Set the `TYPESAFE_API_KEY` environment variable, or add a line to `%LOCALAPPDATA%\Cluewren\keys.env`:
   ```text
   TYPESAFE_API_KEY=your-key-here
   ```
   The skill tells the agent never to ask you to paste a key into the conversation.

6. Open the game's project in its editor, start a new agent session in the game's folder (or pass `project` to `start_run`), and ask, for example:
   ```text
   Use Cluewren to verify that the door opens with the red key.
   ```

### Play a built game

A run can play a built Unity or Godot game in place of the editor. This is tested with Unity builds that use the Mono scripting backend and with debug exports of a GDScript project from Godot 4.7.2. Unity IL2CPP builds, exports of Godot C# projects and built Unreal games are untested.

1. Build the game for Windows with the plugin installed in its project.
   - Unity: first add `CLUEWREN_PLAYTEST` to Scripting Define Symbols in Project Settings > Player. It does not have to be a Development build. A build without the define contains none of the plugin's runtime, and the flags below do nothing in it. The build holds the project's local folder path, so remove the define before you build a game you give to others.
   - Godot: export the project with Export With Debug on. In a release export the flags below do nothing.
2. Close the project's editor or [select the built game](#choose-the-editor-or-a-built-game) for the run.
3. Start the game with the connect flag.

   Unity:
   ```powershell
   .\MyGame.exe -CluewrenConnect -CluewrenConnectTimeout=0
   ```
   - `-CluewrenConnect` lets a run take the game. Without it the game never connects.
   - `-CluewrenConnectTimeout=<seconds>` is how long the game waits for a run before it exits (default 120; 0 waits without limit).
   - `-CluewrenMap=<scene>` starts the game in that scene of the build (a name, path or build index) instead of the first one. A restart reopens the scene the game was started in.
   - `-CluewrenProject=<folder>` is the full path of the game's project folder. Pass it when the project is not where it was when the game was built (the build was made on another machine, or the project was moved).

   Godot, with the flags after `--`:
   ```powershell
   .\MyGame.exe -- --cluewren-connect --cluewren-project="D:\Games\My Game" --cluewren-connect-timeout=600
   ```
   - `--cluewren-connect` lets a run take the game. Without it the game never connects.
   - `--cluewren-project=<folder>` is the full path of the folder that holds the game's `project.godot`. An exported game does not know it: without this flag it exits with code 1.
   - `--cluewren-connect-timeout=<seconds>` is how long the game waits for a run before it exits (default 120).
   - `--cluewren-map=<scene>` starts the game in that scene (its file name or `res://` path) instead of the main one. A restart reopens the scene the game was started in.
4. Ask your agent as in step 6 above, in the project's folder, or use `cluewren run` (see [Commands](#commands)).

The project folder has to be on the same machine: the agent reads the game's code there, and the run keeps its files in the project's `.cluewren` folder. A built game does not write the project as text (`.cluewren\export`); the run uses what the editor last wrote there, if anything.

### Play a Taktvale game

A Taktvale game has no editor, so a run always plays the game's own program. The plugin is a Rust crate that the game includes under a Cargo feature of its own. The game tells the plugin what is on the screen and where things are; the plugin takes the pictures and presses the keys.

1. Copy the folder `plugin/taktvale/cluewren` of this repository into the game's package and name it in `Cargo.toml` as an optional dependency:
   ```toml
   [features]
   playtest = ["dep:cluewren"]

   [dependencies]
   cluewren = { path = "cluewren", optional = true }
   ```
   Leave `playtest` out of `default`. A build without it contains none of the plugin.
2. Start the connection once, when the window is open:
   ```rust
   #[cfg(feature = "playtest")]
   let mut playtest = cluewren::Cluewren::start(
       &window,
       cluewren::Config { name: "My Game", project: env!("CARGO_MANIFEST_DIR") },
   );
   ```
3. Call it in each frame. Tell it what the player sees, hold the game still while it says `paused`, and start the level it names in `restart`:
   ```rust
   #[cfg(feature = "playtest")]
   if let Some(playtest) = &mut playtest {
       let wanted = playtest.frame(|scene| {
           scene.levels(["Harbour", "Garden"]);
           scene.level(game.level());
           scene.text("Hint", game.hint());
           scene.player("Hero", "Hero").at(game.hero()).size([0.6, 1.8, 0.6]);
           for bat in game.bats() {
               scene.thing(format!("Bat{}", bat.id), "Bat").at(bat.place).label("a bat").set("health", bat.health);
           }
       });
       if let Some(level) = wanted.restart {
           game.start(&level);
       }
       paused = wanted.paused;
   }
   ```
   Places are in metres with y up. What you `label` is what a player would call the thing. What you `set` can be read by the harness, and a playtest about what a player understands leaves it out.
4. Save to `cluewren::saves()` where it returns a folder. Each start for a playtest gets an empty folder of its own, and the player's saves stay as they are.
5. Build and start the game:
   ```powershell
   cargo build --release --features playtest
   .\target\release\my-game.exe --cluewren-connect --cluewren-connect-timeout=600
   ```
   - `--cluewren-connect` lets a run take the game. Without it the game never connects.
   - `--cluewren-connect-timeout=<seconds>` is how long the game waits for a run before it exits, from 1 to 86400 (default 120).
   - `--cluewren-level=<level>` starts the game in that level.
   - `--cluewren-project=<folder>` is the full path of the game's project folder. Pass it when the project is not where it was when the game was built.
6. Ask your agent as in step 6 of the quick start, in the game's folder, or use `cluewren run` (see [Commands](#commands)).

`plugin/taktvale/first` is a small complete game with the plugin. Gamepads are not played, and a harness cannot set values or call functions in the game: to let a playtest begin at a certain moment, offer a level for it.

### Build from source

```bash
git clone https://github.com/crane-valley/cluewren.git
cd cluewren
dotnet build -c Release
```
This requires the .NET 10 SDK. The binary is `src/Cluewren/bin/Release/net10.0/cluewren.exe`. Run `src/Cluewren/bin/Release/net10.0/cluewren.exe connect claude` (or `connect codex`).

## Commands

This section describes the source in this revision of the repository. If you use the 0.3.4 download, see [the 0.3.4 commands](https://github.com/crane-valley/cluewren/blob/v0.3.4/README.md#commands).

- `cluewren connect claude|codex [--remove]`: set up your agent (`--remove` takes it out)
- `cluewren connect codex --approve-tools`: set up Codex and write `default_tools_approval_mode = "approve"` so Codex calls Cluewren's tools without asking
- `cluewren mcp`: the MCP server your agent starts
- [`cluewren status`](#check-for-a-host) checks once for the editor or game a run would choose.
- `cluewren run <run folder> [seconds] [--project <folder>] [--host editor|game] [--connect-timeout-seconds <n>]` plays `<run folder>/harness.cs` once without an agent. It prints the result and leaves traces in `<run folder>/work`. Only an agent's run writes `report.json`.
- [`cluewren test`](docs/REGRESSION.md) (preview) lists, selects or repeats saved checks in a dedicated Unity 6 editor and returns a build result.
- `cluewren --version`: this build's version
- `cluewren --help`: the usage text

### Choose the editor or a built game

If you have both open for the same project, Cluewren takes the one that announced itself last, or the other one if that is in a run of another agent session. To play only the built game, ask your agent to set `host` to `game` in `start_run`, or pass `--host game` to `cluewren run`. Use `editor` for the editor. Cluewren waits for the kind you select and never falls back to the other one.

If more than one project matches, select the project too. Set `project` in `start_run` or pass `--project` with the full path to its folder.

### Check for a host

Run `cluewren status` from your project folder. You can use the same `--project` and `--host` options as `run`.

```powershell
.\cluewren.exe status --project "D:\Games\My Game" --host game
```

Your agent can call `host_status` with the same `project` and `host` arguments as `start_run`. It needs no run handle or decision model key. If the MCP server has a playtest in progress or a call waiting for its result, it replies with `busy`.

Both checks read local announcements at most once. They do not start a run, reserve the game or test the connection. The result is one JSON object without paths or process IDs. For example, a running Godot build can give `{"status":"advertised","engine":"godot","host":"game"}`. An unrecognized engine or host is `unknown`. Each status except `advertised` comes with a `next` field that says what to do.

| Exit | Status | What to do |
| --- | --- | --- |
| 0 | `advertised` | Start the playtest. The selection can change between commands. |
| 1 | `missing` | Check the project and host options. Open the editor with the plugin enabled or start the build with its connect flag. |
| 1 | `ambiguous` | Use `--project` to select one project. |
| 1 | `incompatible` | Install the plugin and command from the same release. |
| 1 | `busy` | Wait for the other session to finish. |
| 2 | No JSON | Check the error message and `cluewren status --help`. |

### Play a harness once

Put `harness.cs` in the run folder first. The following command allows 15 seconds to find the built game and connect, then plays for up to 45 seconds.

```powershell
cluewren run .\checks\lobby 45 --project D:\Games\Sample --host game --connect-timeout-seconds 15
```

By default the command waits until a game connects or you press Ctrl+C. For a timeout, give a whole number of seconds from 1 to 4,294,967. Play time defaults to 30 seconds. Cluewren adjusts positive play times below 5 seconds to 5 and times above 360 to 360.

Invalid arguments or a missing `harness.cs` return exit code 2 before the command looks for a game. A connection timeout returns 1. Pressing Ctrl+C to cancel returns 130.

## Environment variables

- `TYPESAFE_API_KEY`: the decision model key; otherwise `keys.env` is read.
- `TYPESAFE_MODEL`: the decision model id (default `jev-1.13.0`); otherwise `keys.env` is read.
- `TYPESAFE_BASE_URL`: the address of the decision API (default `https://api.typesafe.ai`); otherwise `keys.env` is read. Must be an https address of a host alone (no user, password, path, query or fragment).
- `CLUEWREN_SANDBOX`: unset or `auto`: run harness code in the container, with a plain-child fallback and a note; `required`: refuse to run harness code without the container; any other value stops `cluewren mcp` and `cluewren run` at start.
- `CLAUDE_CONFIG_DIR` and `CODEX_HOME`: where `connect` writes instead of `~/.claude` and `~/.codex`.

## Engine plugins

Use the `cluewren` command and engine plugin from the same release (0.3.4 with 0.3.4). Before inviting an editor, the command checks whether the advertised protocol range includes its protocol; it checks the protocol again in the connection handshake. A different release is not necessarily refused solely because its version differs. A 0.1.x plugin writes no advert, so the 0.3.4 cluewren command does not see that editor at all: `start_run` (and `cluewren run`) say "No editor with the Cluewren plugin is open", or, when other editors are open, "No open editor has that project. Open: ...". Right after an upgrade, that means the project still has the 0.1.x plugin, so install the 0.3.4 plugin there. A 0.3.4 plugin is never invited by a 0.1.x cluewren command and does not connect.

- Unity 6000.0+: `cluewren-unity-0.3.4.zip` (package `com.cranevalley.cluewren` 0.3.4); source `plugin/unity/com.cranevalley.cluewren` - [install](https://docs.cluewren.dev/engines/unity/)
- Godot 4.6 or later (tested with 4.7.2): `cluewren-godot-0.3.4.zip` (unzips to `addons/cluewren` in the project root); source `plugin/godot/addons/cluewren` - [install](https://docs.cluewren.dev/engines/godot/)
- Unreal Engine (Win64 only, beta): 5.8 and 5.9, `cluewren-unreal-0.3.4.zip` (source, requires a C++ toolchain) - [install](https://docs.cluewren.dev/engines/unreal/)
- Taktvale (preview): source `plugin/taktvale/cluewren`, with the command built from the same checkout - [install](#play-a-taktvale-game)

## Privacy

What leaves the machine:
- Decision requests go to TypeSafe's API (https://api.typesafe.ai, or the address set in `TYPESAFE_BASE_URL`) with your TypeSafe key. They carry text about the game state: the goal, the situation, the options and recent actions. No pictures. While a run is active, and only then, the client also sends a keep-warm request about every 15 seconds when idle.
- Your coding agent talks to its own provider as it always does: it reads the game's code with its own tools, and frames reach its model through the frame-describer when it checks how something looks.

Nothing else leaves the machine. There is no upload, telemetry, accounts, sign-in or billing in Cluewren.

What stays local:
- Cluewren keeps the most recent pictures of the game in memory, up to 160 MiB of JPEG data or 72,000 pictures, whichever comes first. It never writes them to disk. Traces, reports and run memory stay on disk in the project's `.cluewren` folder.
- API keys are never sent to the plugin, logs or run records.

## Security

For the threat model, verification steps and hardening guidance, see [SECURITY.md](SECURITY.md), whose [design records section](SECURITY.md#design-records) lists the design records.

An editor connects only after the brain invites it. The brain invites an open editor whose project is the agent's working folder, inside it, or contains it (or the exact `project` given).

`cluewren test` requires Windows 11 x64 and an AppContainer, regardless of `CLUEWREN_SANDBOX`. The editor runs the project's trusted game code and its registered input and observation hooks with your account's permissions. Use a disposable project on a dedicated account. See [Regression test isolation](SECURITY.md#regression-test-isolation).

### Isolation for `run` and MCP

The compiled C# harness runs in a child process inside a Windows AppContainer with no network access, read access to its run folder, and write access only to the run's work folder (`.cluewren\runs\<id>\work`), held by a Job Object with a CPU ceiling of two logical processors' worth of the whole machine (a ceiling, not a reservation). It reaches the game and the decision model only through the cluewren process over stdio.

Input from the harness child is treated as untrusted: a line over 4 MiB, a line that is not JSON, a message of the wrong shape, a reply without value or error, or a `send` from the child ends the session and kills the child (the brain itself keeps running); per child the brain holds at most 512 items or 16 MiB across game requests and Jev requests being served and statuses waiting to be shown, past which the session ends. What the brain holds for the game on behalf of a child is bounded: 16 MiB waiting plus 32 MiB kept for replay; see SECURITY.md.

If the container cannot be created, the default (`auto`) runs harness code in a plain child process created directly inside its job object with no keys in its environment, and says so in the run's tool results, in one line on the server's standard error (`cluewren: <run folder>: <note>`) and in `sandbox_note` in the run folder's report.json, whose `sandbox` field is `"appcontainer"`, `"process"`, or null when no harness code ran. That child can read the user's files and reach the network. Setting `CLUEWREN_SANDBOX=required` makes the container mandatory and refuses to run harness code without it.

Cluewren supports only Windows 11 x64. On other systems without a container, `run` and MCP use a plain child process when `CLUEWREN_SANDBOX` is unset or `auto`. This process can read your files and reach the network without CPU or memory limits. Set `CLUEWREN_SANDBOX=required` to refuse this fallback.

Through the engine plugin's remote calls (rc), harness code acts inside the editor with the editor's rights. The container does not limit that. The Unity, Godot and Unreal plugins refuse nine categories of remote calls as defense in depth, not as a boundary. The Taktvale plugin only reads what the game told it and refuses every call and write. Game code remains reachable and may do anything. Treat harness code as running with the editor's rights.

## Files and uninstall

Files written outside the game project:
- `%LOCALAPPDATA%\Cluewren\`: `keys.env` if created (plain text, protected by the folder's access list giving the current user only); `editors\` (adverts, present while an editor with the plugin, or a game started with its connect flag, is open); `invites\` (present while a run is active).
- `%LOCALAPPDATA%\Cluewren-child\v2\<version>\`: a copy of the child runtime per version.
- Regression tests keep separate editor adverts and invitations under `%LOCALAPPDATA%\Cluewren\regression-v1\` and the test compiler and child runtime under `%LOCALAPPDATA%\Cluewren-child\tests-v1\`.
- `%TEMP%\cluewren-saves-<id>\`: what a Taktvale game saved in a playtest, one folder for each start of the game.
- The files `connect` writes (see Quick start step 3).

Files written in the game project:
- `<project>\.cluewren`: `memory\` (notes.md, lib.cs, kit.txt), `runs\` (one folder per run), `export\` (the project as text, written by the plugin for the agent), and `.gitignore` holding `*` so nothing in it is committed unless edited.

To uninstall, run `cluewren connect claude --remove` or `cluewren connect codex --remove`. In each Godot project, turn Cluewren off in Project > Project Settings > Plugins before deleting the `addons/cluewren` folder. Then delete the folders listed above, the engine plugin from each project, and the binary folder. `--remove` does not delete `keys.env`, the `Cluewren-child` folder, or project data; connect writes no backup of config.toml.

## Upgrade

From 0.3.0, 0.3.1, 0.3.2 or 0.3.3, close the editor and any Claude Code or Codex sessions running Cluewren. Replace the command and the engine plugin together, then run `cluewren connect claude` or `cluewren connect codex` again to update the agent's Cluewren skill.

From 0.2.0, close the editor and any Claude Code or Codex sessions running Cluewren. Replace the command and the engine plugin together, then run `cluewren connect claude` or `cluewren connect codex` again to update the frame-describer subagent's instructions.

To upgrade from 0.1.x:

1. 0.3.4 is not compatible with 0.1.x in either direction: install the 0.3.4 command (`cluewren-0.3.4-win-x64.zip`, replace the binary folder's contents or unzip to a new folder) and the 0.3.4 plugin in each project together. Close every Claude Code and Codex session before replacing the binary folder's contents, because Windows cannot replace `cluewren.exe` while a session runs it.

2. Run `connect` again (`.\cluewren.exe connect claude` or `.\cluewren.exe connect codex`):
   - For Codex, a re-run without `--approve-tools` removes the approval line connect wrote, including the one 0.1.0 wrote:
     ```powershell
     .\cluewren.exe connect codex
     ```
     To keep automatic approval, pass `--approve-tools` instead:
     ```powershell
     .\cluewren.exe connect codex --approve-tools
     ```
   - For Claude Code after moving or reinstalling the executable:
     (a) Remove the current registration:
     ```powershell
     .\cluewren.exe connect claude --remove
     ```
     (b) If the old entry had settings you added (for example `-e CLUEWREN_SANDBOX=required`), `--remove` leaves it, so remove it with:
     ```powershell
     claude mcp remove --scope user cluewren
     ```
     (c) Register the new executable:
     ```powershell
     .\cluewren.exe connect claude
     ```
     (d) Add your own settings again.

3. In each Godot project, replace the whole `addons/cluewren` folder, then in Project > Project Settings > Plugins turn Cluewren off and on again, so that the autoload Cluewren is `res://addons/cluewren/game.gd` (it can be checked under the Globals > Autoload tab).

4. Harness code uses the kit names Decision, DecisionRequest, YesNo and IDecider (see [docs/KIT.md](docs/KIT.md)). 0.3.4 does not read or move what 0.1.x kept in the project: to keep the agent's notes.md and lib.cs, copy them from the old run-memory folder into `.cluewren\memory` by hand, and change the old kit names in lib.cs: JevDecision becomes Decision, JevRequest becomes DecisionRequest, and Noul becomes YesNo (YesNo is a yes/no question type; IDecider keeps its name).

5. What older versions left behind that the user may delete: `%LOCALAPPDATA%\Cluewren\brain.json`; in the project the folders `UserSettings/Cluewren` and `Library/CluewrenCodex` (Unity), `.godot/cluewren` and `.godot/cluewren_codex` (Godot; also `user://cluewren_codex`), `Saved/Cluewren`, `Saved/CluewrenCodex` and `Saved/Logs/CluewrenCodexExport.log` (Unreal); a `config.toml.before-cluewren` left by 0.1.0; folders 0.1.0 created directly under `%LOCALAPPDATA%\Cluewren-child` (outside `v2`).

## Status

Version 0.3.4, Windows 11 x64 only. Linux and macOS are not supported. The Unreal plugin is marked beta. See [Platform support and known limitations](https://docs.cluewren.dev/reference/platform-support/#known-limitations) and [SECURITY.md's residual risks](SECURITY.md#residual-risks) for known limitations.

## Support

File issues at https://github.com/crane-valley/cluewren/issues. Cluewren is maintained by Crane Valley with no service level agreement. For security vulnerabilities, report them privately as described in [SECURITY.md](SECURITY.md).

## License and attribution

Licensed under Apache-2.0; see [LICENSE](LICENSE).

Cluewren contains material derived from Aura Autopilot (https://github.com/ramenvr/autopilot, commit 48966d1), licensed under Apache-2.0; see [NOTICE](NOTICE). The ports were rewritten in C# and leave out Autopilot's upload, sign-in and billing code.

The Windows release includes third-party components under the MIT License; see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Unity, Unreal Engine, Godot, Claude Code, Codex, TypeSafe and Jev are trademarks of their respective owners. Cluewren is not affiliated with or endorsed by them or by the Aura Autopilot authors.

## Documentation

- [Documentation](https://docs.cluewren.dev)
- [Japanese documentation](https://docs.cluewren.dev/ja/)
- [Landing page](https://cluewren.dev)
