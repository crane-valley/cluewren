# 0026 The tests run on NextUnit

Status: accepted
Date: 2027-01-01

## Context

The suite ran on xUnit 2 since the first commit, and no reason was recorded. xUnit 2 can't
skip a test that is already running. Tests that need a symbolic link, an account right or
enough processors therefore rested on a test case, a discoverer and a message bus of our own.
Its collections put every test that needs the machine to itself in one class list.

NextUnit is crane-valley's own framework. It had Assert.Skip already. Three things were
missing for this suite and were added in 4.3.0: a skip decided by a condition before any
setup, a serial key that holds back only the tests that share it, and a run of one class.

## Decision

The test project references NextUnit 4.3.0 and no other test package. global.json selects
Microsoft.Testing.Platform, which NextUnit runs on, for `dotnet test`.

- A test that measures time or processors, or that starts sandboxed children, is
  `[NotInParallel]` and runs alone. One that only shares a process-wide setting names it as a
  key, such as `[NotInParallel("TYPESAFE_BASE_URL")]`.
- What a machine must offer is an attribute derived from `SkipConditionAttribute`, such as
  `[RequiresSymbolicLinks]`. What shows only during a test is an `Assert.Skip` whose reason
  starts with "inconclusive:".
- `Assert.Throws` accepts derived exceptions in NextUnit. Where the exact type is the point,
  the test uses `Assert.ThrowsExactly`.

coverlet.collector is gone too. It is a VSTest collector, and nothing read its output.

## Consequences

`dotnet test` takes the project as an option: `dotnet test --project tests/Cluewren.Tests`.
One class runs with `dotnet run --project tests/Cluewren.Tests -- --test-class SandboxLimitTests`.

NextUnit compares the elements of a sequence with their own equality, so two arrays inside
a sequence are equal only when they are the same array. A test that compares lists of
pictures compares their hex text.

A gap found here is fixed in NextUnit, not worked around in this repository.
