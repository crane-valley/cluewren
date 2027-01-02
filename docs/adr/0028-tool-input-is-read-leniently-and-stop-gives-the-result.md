# 0028 Tool input is read leniently, and stop gives the result

Status: accepted
Date: 2027-01-02
Amends: 0021

## Context

The callers of the tools are language models. They write `"120"` for 120, one string where a list is expected, `Esc` for
Escape and a level's name in another case. Each of these cost a turn or did harm unseen: a refusal that did not say what
was received, a run started with a default in place of the value given, a key press the game refused and nobody was told
of, a text field cleared because the text came as `value`.

Under ADR 0021 `stop` only asked for the stop, and the result took a second call, `wait`. A result that was ready but
not collected was called "still going", which told the agent to wait for something that had ended.

## Decision

- Arguments are converted once, before the tool is dispatched and the same for both protocols: numbers and flags from
  text, a list from one string or from a list written as text, choices in any case, spaces trimmed (`code` is left as it
  is). What can't be read is refused with the argument's name, the value received and the form expected. null counts as
  not given, except for `host`, where it may stand for a choice that was lost, and for `host_status`. An unknown
  argument is refused only where the protocol's schema is enforced (2026-07-28 and `host_status`), as before.
- A value outside a limit is brought inside it, and the result says so.
- Names are forgiving only where one thing can be meant. A level matches in another case when it is the only one; two
  matches are refused. Another name for a key is tried last, after the engine's names and the game's input actions.
- The plugin's error for a message the brain does not wait for (a key, an input action) is kept and given once per name
  with the output of the probe, check or episode. Answers arrive in the order of the requests, so they are in before the
  answer to the pause that ends each of these.
- `stop` waits for the stopped call to end and gives its result, in place of ADR 0021's "call wait for its result". The
  result is delivered once: the call that was stopped, or a `wait` for it, answers that `stop` gives it. If the call
  outlasts the time a reply may take, `stop` answers "still going" and the result is left to `wait`.
- A call that has ended without its result being collected is described as ended, in the answer that refuses the next call
  too. "<tool> is still going and can't be stopped: call wait." stays for a call that doesn't play.

## Consequences

- An agent that calls `wait` after `stop` out of habit is told that there is no such call, and already has the result.
- `start_run` refuses a malformed argument without looking for a game, so the mistake costs no connection.
- The three plugins and the brain each hold their part (keys and elements in the plugins, arguments in the brain). An
  older plugin still works, without the other key names and the added kinds of control.

## Alternatives rejected

- Refusing strictly with better messages: the meaning of `"120"` is not in doubt, and every refusal costs the run's time.
- Guessing the closest level or key and going on: a run in the wrong level is worse than a refusal that names the right
  one.
- Waiting for each input's answer: it would add a round trip to every key press of a reflex loop.
