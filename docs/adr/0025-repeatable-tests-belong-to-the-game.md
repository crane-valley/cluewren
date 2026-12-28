# 0025 Repeatable tests belong to the game

Status: proposed
Date: 2026-12-28
Amends: 0019

## Context

An exploratory run can finish without observing the preconditions for a particular bug.
Its exit code tells the caller whether Cluewren played. A build gate needs a separate
answer that survives a fresh clone, a different user and an empty memory folder.

## Decision

Keep the suite and its text inputs under CluewrenTests at the game root. Keep generated
data in .cluewren/runs. An aggregate and each attempt have separate sibling directories.
The parent reads a single bounded snapshot of every declared input. It checks an exact
Kit version and never searches personal memory. A test uses a fresh contained child,
one scene and a deterministic policy. Its operations never go through a decision service.

The child describes the reads and ordered checks. The parent matches them with the
manifest and the selected scene, owns the game connection and enforces the order.
The game adapter checks each resolved target before applying the command and correlates
the eventual answer with that command. Games without that check may expose a read-only
scene with no registered interactions. Such scenes accept no input at all.

The initial sample is taken with progression held. Each later check needs a fresh
sample after the release, the previous accepted check and the last completed input.
An operation can outlive its button press. While waiting for its outcome only sampling
is allowed. A game that needs another input to finish must expose the earlier command's
outcome separately from the subsequent state check. Holds are limited to 30 seconds.
The parent allows the requested hold plus five seconds for completion, bounded by the
observation deadline.

A compile or description error is a typed preparation failure. It permits another
attempt only after a clean child exit and revalidation. A broken protocol stops the
suite. A mismatch of the final expectation is a failure only after all prerequisites
have been observed. A missing prerequisite or an observation timeout is inconclusive.
The first terminal observation is retained even during cancellation. A failed teardown,
recovery, lease release or report write takes precedence over any earlier verdict.

## Consequences

The game supplies a stateless profile, a progress gate, typed getters and command
correlation for interactive tests. A reviewed project is required. Isolation of the
harness does not sandbox the game. The normal playtest command and MCP retain their
existing completion rules. No regression connection is advertised by normal editors
or players. A separate opt-in preview can acquire that capability one engine at a time.
