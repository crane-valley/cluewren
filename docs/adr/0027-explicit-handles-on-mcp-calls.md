# 0027 Explicit handles on MCP calls

Status: accepted
Date: 2027-01-01
Amends: 0008, 0021

## Context

A client can use the same stdio process for unrelated conversations. In
[MCP 2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning)
each request declares its own version and capabilities. The
[statelessness rules](https://modelcontextprotocol.io/specification/2026-07-28/basic#statelessness)
require an explicit identifier for state that spans calls. One client may start play while another is
still looking up tools.

## Decision

Serve both protocols on stdio. Answer `initialize` with a supported handshake version. On a request
with per-request metadata, check that metadata before running a tool. Use the client name on the
request that started the run for its report. The name is self-reported and grants no access.

- `start_run` returns a fresh `run_handle`. Tools that operate on the run, including `report`, require it.
- An operation still going at the reply deadline returns a fresh `call_handle`, including when
  `start_run` is waiting for the game. Repeat `wait` with that handle. A `stop` for the same handle
  can interrupt a probe, check or episode. The next operation has a different handle.
- Send each handle as a second text item and leave `structuredContent` out. A host may show the
  model only `structuredContent` when a result has it. Claude Code does, and the model then lost
  the instructions beside the handle.
- Cancelling a request whose reply has not delivered a handle abandons its operation. The server
  sends no reply, stops play, closes a run that opens later and accepts the next call. Once a
  `call_handle` has been sent, a cancellation still stops play but the result stays available to `wait`.
- A finished result whose `call_handle` nobody has used for five minutes gives way to the next call.
  The client may have discarded the reply that carried the handle. If the result was a started
  playtest, the server closes it.
- `frames` requires the existing `frame_run`. A frame describer can work in another process under
  the same user, as in ADR 0021. It needs neither of the other handles.

These identifiers select live operations. One exception: the `run_handle` of the last run that
ended without a report, such as when the game was closed, still takes one `report`, even while the
next run goes on. The process still owns one playtest at a time, and a second playtest must wait.
The plugin bridge, the game and the saved report never receive the new handles. Losing the server
process loses its live operations.

## Consequences

An older client can keep its tool arguments and its `initialize` handshake. A request using the
old argument list cannot control a run opened with per-request metadata or collect a pending
result from it. A client can discover the server without an open game or a decision model key.
