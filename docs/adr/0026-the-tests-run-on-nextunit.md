# 0026 The tests run on NextUnit

Status: accepted
Date: 2027-01-01

## Context

The suite ran on xUnit 2 since the first commit, and no reason was recorded. xUnit 2 can't
skip a test that is already running. Tests that need a symbolic link, an account right or
enough processors therefore rested on a test case, a discoverer and a message bus of our own.

NextUnit is crane-valley's own framework and can skip a running test. This suite also needed
a skip decided by a condition before any setup, a serial key that holds back only the tests
that share it, a run of one class and more of xUnit's assertions. NextUnit 4.3.0 added them.

## Decision

The test project references NextUnit 4.3.0 and no other test package. global.json selects
Microsoft.Testing.Platform, which NextUnit runs on, for `dotnet test`.

- A test that measures time or processors, or that starts sandboxed children, is
  `[NotInParallel]` and runs alone. Tests of one class run side by side, which xUnit did not
  do. Those that share a process-wide setting name it as a key, such as
  `[NotInParallel("TYPESAFE_BASE_URL")]`.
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
