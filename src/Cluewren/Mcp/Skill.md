---
name: cluewren
description: Playtest the game open in the user's Unity, Unreal or Godot editor, or a running game built on Taktvale, with Cluewren (its `cluewren` MCP server) - explore the game for bugs, test it (go over it and report every problem), verify a claim about how it works or looks, or reach a goal in play. Use when the user asks to playtest, test, verify, check or explore their game, or to use Cluewren.
---

# Playtesting with Cluewren

Use the playtest workflow for exploration, checking a claim or reaching a goal. A request to run or author
a checked-in regression case uses the separate workflow at the end of this skill.

## Playtest the game

Cluewren plays the game in the user's editor or a connected build. A fast decision model makes the choices inside a
harness you write for this game and this request. You research the game's code, try things in the live game, write and
revise the harness, and report what play showed. Its tools come from the `cluewren` MCP server.

1. The editor or built game needs the Cluewren plugin. When the user asks for a built game, set `host` to `game` in
   `start_run`. For the editor only, set it to `editor`. Otherwise omit it. To check for a host without starting a run,
   use `host_status` with the same `project` and `host` options. When the project does not match, retry with
   `project` set to the full path of the game's project folder and keep the same host choice. If it still cannot connect,
   tell the user and stop.
2. Call `start_run` with the request in the user's words and its kind. A request is one of four types:
   - an exploration ("Explore the crafting system in Lvl_Main"): `explore`, with `minutes` of play when the user gives
     them;
   - a test ("Go through the currently open level and tell me everything that looks wrong"): `explore` too, as it
     plays as an exploration;
   - a verification ("Verify that the tree shakes when you hit it with an axe"): `verify`;
   - a goal ("Kill the boss while keeping your health above 20% of its maximum value"): `goal`.
   Pass `time_limit_minutes` when the user gives a time limit.
3. Read the INSTRUCTIONS.md it names, all of it. Follow the workflow and the rules for reporting there.
   If `start_run` returns a `run_handle`, pass it to each tool that asks for it. Keep it out of the frame describer's instructions.
4. When a call says "still going", call `wait` until it gives the result. To end an episode or a probe at the user's
   request or when it is stuck, call `stop`: it gives the result up to there. If the ongoing call returned a
   `call_handle`, pass it to both `wait` and `stop`. Each new call gets its own.
5. To look at the game's picture, never call `frames` yourself: hand the frame_run from INSTRUCTIONS.md, the episode, game times and open questions
   (nothing about the request or what you expect) to the `frame-describer` subagent, as INSTRUCTIONS.md says.
6. If start_run asks for the decision model's key, tell the user where it goes. Never ask them to paste a key into this
   conversation.
7. Once `report` says "Reported", the run is over: tell the user its outcome in a few lines.

During a playtest, write only in the run's folder and the game's memory folder, both named by start_run.
Leave the project and game files unchanged. Interact with the game only through the playtest tools.

## Run or author a regression check

Use this workflow only when the user explicitly requests a repeatable regression check. Finish any active
playtest first. A regression check uses the local `cluewren test` command. It needs a trusted, dedicated Unity 6
project on Windows 11 x64 with the regression profile, a matching CLI and a dedicated editor launched with
`-CluewrenConnect -CluewrenRegression`. Never point it at an ordinary playtest editor or a live player profile.

- For a run, list the checked-in cases with `cluewren test --project <absolute-folder> --list`, then run the
  selected cases with one `--case <id>` per distinct ID in the requested order. Inspect the exit code and the
  complete JSON for that invocation. Report the failed expectation, first blocked prerequisite or error.
  A timeout, a missing observation or a broken editor cannot prove a game defect.
- When asked to retry failed or inconclusive cases from a completed run, use `--retry-from <run-id> --plan`
  in that project. Check the selection and use `--retry-from <run-id> --expect-plan <planSha256>` with the same
  settings. Keep both results. A passing retry only covers the selected cases.
- For authoring, work only in the project and files the user authorized. Read the project's regression guide
  and its existing examples. Use the Cluewren repository's `docs/REGRESSION.md` for the format. Translate a
  reproducible observation into one initial condition, ordered prerequisites and a single observable expectation.
  Use normal game inputs and typed reads. Do not copy playtest memory, generated logs or model decisions into a check.
- Prove the case on the broken build before the game fix. Keep the manifest, harness, optional library, profile and
  getters unchanged for the fixed build. Check the item IDs, test input hashes, hook and getter hashes. Verify that
  only the expectation changes from failed to passed, then repeat in a fresh copy. If either build is unavailable
  or the proof is incomplete, label the draft unverified and leave it out of the active manifest.
