#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Before,
    [Parameter(Mandatory)][string] $After,
    [Parameter(Mandatory)][string] $Case
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-Check([string] $Path, [int] $Code, [string] $Status) {
    $run = & (Join-Path $PSScriptRoot 'read-regression-results.ps1') -Report $Path -ExitCode $Code
    if ($run.interrupted -or $run.suiteErrors.Count) { throw 'Use completed, uninterrupted runs.' }
    foreach ($key in 'cliVersion', 'kitVersion') {
        if ($run[$key] -isnot [string] -or [string]::IsNullOrWhiteSpace($run[$key])) { throw "Missing $key." }
    }
    $ids = $null
    $number = 0
    foreach ($attempt in $run.attempts) {
        $number++
        if ($attempt.caseId -cne $Case -or $attempt.number -ne $number -or $attempt.status -cne $Status) {
            throw "Expected every attempt at $Case to be $Status after meeting all prerequisites."
        }
        $order = $attempt.items.id -join '/'
        if ($null -ne $ids -and $order -cne $ids) { throw 'Item IDs changed within one run.' }
        $ids = $order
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
    foreach ($key in 'suite.json', "$Case/harness.cs.txt", "$Case/lib.cs.txt") {
        if (!$run.inputHashes.Contains($key)) { throw "Missing input hash for $key." }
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
    $broken.kitVersion -cne $fixed.kitVersion -or
    ($broken.attempts[0].items.id -join '/') -cne ($fixed.attempts[0].items.id -join '/')) {
    throw 'Use two distinct runs with the same CLI, Kit and ordered checks.'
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
[pscustomobject]@{
    Case = $Case
    Expectation = $fixed.attempts[0].items[-1].id
    Failed = $broken.attempts.Count
    Passed = $fixed.attempts.Count
    ChangedSources = $changed
}
