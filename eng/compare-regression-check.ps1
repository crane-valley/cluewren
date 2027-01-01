#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Before,
    [Parameter(Mandatory)][string] $After,
    [Parameter(Mandatory)][string] $Case,
    [switch] $WithPassingCases
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-Check([string] $Path, [int] $Code, [string] $Status) {
    $run = & (Join-Path $PSScriptRoot 'read-regression-results.ps1') -Report $Path -ExitCode $Code
    if ($run.interrupted -or $run.suiteErrors.Count) { throw 'Use completed, uninterrupted runs.' }
    foreach ($key in 'cliVersion', 'kitVersion') {
        if ($run[$key] -isnot [string] -or [string]::IsNullOrWhiteSpace($run[$key])) { throw "Missing $key." }
    }
    $first = @($run.attempts | Where-Object number -eq 1)
    if (!$first.Count -or !($first | Where-Object { $_.caseId.Equals($Case) }) -or $run.attempts.Count % $first.Count) {
        throw "Expected complete passes that include $Case."
    }
    if (!$WithPassingCases -and $first.Count -ne 1) {
        throw "Run just $Case or pass -WithPassingCases to check the other cases too."
    }
    for ($i = 0; $i -lt $run.attempts.Count; $i++) {
        $attempt = $run.attempts[$i]
        $start = $first[$i % $first.Count]
        if ($attempt.caseId -cne $start.caseId -or $attempt.number -ne 1 + [Math]::Floor($i / $first.Count) -or
            ($attempt.items.id -join '/') -cne ($start.items.id -join '/')) {
            throw 'Expected the same ordered cases and checks on every pass.'
        }
        $expected = if ($attempt.caseId -ceq $Case) { $Status } else { 'passed' }
        if ($attempt.status -cne $expected) {
            throw "Expected every attempt at $($attempt.caseId) to be $expected after meeting all prerequisites."
        }
    }
    if ($run.inputHashes -isnot [System.Collections.IDictionary] -or
        $run.baseline.sourceHashes -isnot [System.Collections.IDictionary] -or !$run.baseline.sourceHashes.Count) {
        throw 'Missing input or source hashes.'
    }
    foreach ($entry in $run.baseline.sourceHashes.GetEnumerator()) {
        if ([string]::IsNullOrWhiteSpace($entry.Key) -or $entry.Value -isnot [string] -or
            $entry.Value -cnotmatch '\A[a-f0-9]{64}\z') { throw 'Invalid source hash.' }
    }
    foreach ($key in 'engineVersion', 'pluginVersion') {
        if ($run.baseline[$key] -isnot [string] -or [string]::IsNullOrWhiteSpace($run.baseline[$key])) { throw "Missing $key." }
    }
    foreach ($key in 'hookHash', 'getterHash') {
        if ($run.baseline[$key] -isnot [string] -or $run.baseline[$key] -cnotmatch '\A[a-f0-9]{64}\z') { throw "Missing $key." }
    }
    if (!$run.inputHashes.Contains('suite.json')) { throw 'Missing input hash for suite.json.' }
    foreach ($id in $first.caseId) {
        foreach ($key in "$id/harness.cs.txt", "$id/lib.cs.txt") {
            if (!$run.inputHashes.Contains($key)) { throw "Missing input hash for $key." }
        }
    }
    foreach ($entry in $run.inputHashes.GetEnumerator()) {
        if ($null -eq $entry.Value -and $entry.Key.EndsWith('/lib.cs.txt', [StringComparison]::Ordinal)) { continue }
        if ($entry.Value -isnot [string] -or $entry.Value -cnotmatch '\A[a-f0-9]{64}\z') {
            throw "Invalid input hash for $($entry.Key)."
        }
    }
    return $run
}

$broken = Read-Check $Before 1 'failed'
$fixed = Read-Check $After 0 'passed'
if ([guid]$broken.runId -eq [guid]$fixed.runId -or $broken.cliVersion -cne $fixed.cliVersion -or
    $broken.kitVersion -cne $fixed.kitVersion) {
    throw 'Use two distinct runs with the same CLI and Kit.'
}
if ($WithPassingCases -and $broken.attempts.Count -ne $fixed.attempts.Count) {
    throw 'Use the same number of attempts in both runs.'
}
$leftCases = @($broken.attempts | Where-Object number -eq 1)
$rightCases = @($fixed.attempts | Where-Object number -eq 1)
if (($leftCases.caseId -join '/') -cne ($rightCases.caseId -join '/')) {
    throw 'Use the same cases in the same order.'
}
for ($i = 0; $i -lt $leftCases.Count; $i++) {
    if (($leftCases[$i].items.id -join '/') -cne ($rightCases[$i].items.id -join '/')) {
        throw "Ordered checks changed for $($leftCases[$i].caseId)."
    }
}
foreach ($key in 'engineVersion', 'pluginVersion', 'hookHash', 'getterHash') {
    if ($broken.baseline[$key] -cne $fixed.baseline[$key]) { throw "The runs differ in $key." }
}
foreach ($key in (@($broken.inputHashes.Keys) + @($fixed.inputHashes.Keys) | Sort-Object -Unique -CaseSensitive)) {
    if (!$broken.inputHashes.Contains($key) -or !$fixed.inputHashes.Contains($key) -or
        $broken.inputHashes[$key] -cne $fixed.inputHashes[$key]) { throw "Test input changed at $key." }
}
$left = $broken.baseline.sourceHashes
$right = $fixed.baseline.sourceHashes
$changed = @(@($left.Keys) + @($right.Keys) | Sort-Object -Unique -CaseSensitive | Where-Object { $left[$_] -cne $right[$_] })
$failures = @($broken.attempts | Where-Object caseId -CEQ $Case)
$passes = @($fixed.attempts | Where-Object caseId -CEQ $Case)
[pscustomobject]@{
    Case = $Case
    Expectation = $passes[0].items[-1].id
    Failed = $failures.Count
    Passed = $passes.Count
    ChangedSources = $changed
}
