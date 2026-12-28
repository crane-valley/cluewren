# 0024 An exported Godot game is told its project

Status: accepted
Date: 2026-12-28
Amends: 0022, 0023

## Context

The brain matches a game to a run by the folder of its project. A built Unity game holds the folder it was built from.
An exported Godot game holds none: res:// is its pack, and ProjectSettings.globalize_path("res://") is empty. It
advertised an empty folder, so no run took it.

An export differs from a project folder in more ways the addon relied on: a converted scene is listed as <name>.remap,
res://.cluewren can't be written, scripts are compiled (.gdc) and keep no source in memory, and Godot looks in the
working directory for a res:// file the pack doesn't hold.

## Decision

- --cluewren-project=<folder> (after "--", read only with --cluewren-connect) names the project's folder. An exported
  game started with the connect flag exits with code 1 when the flag is missing or its folder holds no project.godot.
  A game run from its project's folder knows it and ignores the flag.
- An exported game writes no summary. Its session answers say with export_state whether the project holds the one the
  editor wrote.
- rc refuses the addon's own scripts by the name of their folder under any root, as ADR 0023 refuses the data folder,
  in an export and in a project folder alike. No root is compared.
- rc knows a script loaded without source by the hash of its compiled file, and in an export hashes the sources of the
  addon in the given project's folder too, so that a copy loaded from the disk is recognised.
- In an export rc and the scene lookup load only files the pack lists. One that lies in the working directory alone is
  answered as missing.

## Consequences

- The flag is the user's word for which project the game is of, as -CluewrenProject is on Unity. The brain still admits
  only a game that proves its invite's secret.
- A copy of the addon's scripts from another version than the given project's is not recognised by its source.
- A path outside the project that holds an addons/cluewren folder is refused too.

## Alternatives rejected

- Writing the project's folder into the export, as the Unity build does: it needs an export plugin, puts a local path
  into every export the user gives away, and is wrong once the project moves.
- Letting an exported game write the summary: it has no scenes as text, and would replace the editor's.
- Comparing addon paths with the given project folder: a share, a junction or a short name leads there by another path.
