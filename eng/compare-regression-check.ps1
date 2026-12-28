#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Before,
    [Parameter(Mandatory)][string] $After,
    [Parameter(Mandatory)][string] $Case
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-Check([string] $Path, [int] $Code, [string] $Status, [string] $Last) {
    $run = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
    if ($run.schemaVersion -ne 1 -or $run.complete -isnot [bool] -or !$run.complete -or
        $run.exitCode -isnot [long] -or $run.exitCode -ne $Code -or $run.suiteErrors.Count -or
        $run.interrupted -or !$run.attempts.Count -or $run.mode -cne 'stateless') {
        throw "Use a complete run of the selected case with exit code $Code."
    }
    $ids = $null
    $number = 0
    foreach ($attempt in $run.attempts) {
        $number++
        $items = $attempt.items
        if ($attempt.caseId -cne $Case -or $attempt.number -ne $number -or $attempt.status -cne $Status -or
            $items.Count -lt 2 -or $items[-1].state -cne $Last -or
            @($items[0..($items.Count - 2)] | Where-Object state -CNE 'met').Count) {
            throw "Expected every attempt at $Case to be $Status after meeting all prerequisites."
        }
        $order = $items.id -join '/'
        if ($null -ne $ids -and $order -cne $ids) { throw 'Item IDs changed within one run.' }
        $ids = $order
    }
    if ($run.inputHashes -isnot [System.Collections.IDictionary] -or
        $run.baseline.sourceHashes -isnot [System.Collections.IDictionary] -or !$run.baseline.sourceHashes.Count) {
        throw 'Missing input or source hashes.'
    }
    foreach ($entry in $run.baseline.sourceHashes.GetEnumerator()) {
        if ([string]::IsNullOrWhiteSpace($entry.Key) -or $entry.Value -isnot [string] -or
            $entry.Value -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid source hash.' }
    }
    foreach ($key in 'engineVersion', 'pluginVersion') {
        if ($run.baseline[$key] -isnot [string] -or [string]::IsNullOrWhiteSpace($run.baseline[$key])) { throw "Missing $key." }
    }
    foreach ($key in 'hookHash', 'getterHash') {
        if ($run.baseline[$key] -cnotmatch '^[a-f0-9]{64}$') { throw "Missing $key." }
    }
    foreach ($key in 'suite.json', "$Case/harness.cs.txt", "$Case/lib.cs.txt") {
        if (!$run.inputHashes.Contains($key) -or
            ($null -eq $run.inputHashes[$key] -and $key -cne "$Case/lib.cs.txt") -or
            ($null -ne $run.inputHashes[$key] -and $run.inputHashes[$key] -cnotmatch '^[a-f0-9]{64}$')) {
            throw "Missing or invalid input hash for $key."
        }
    }
    return $run
}

$broken = Read-Check $Before 1 'failed' 'mismatch'
$fixed = Read-Check $After 0 'passed' 'met'
if ($broken.runId -ceq $fixed.runId -or $broken.cliVersion -cne $fixed.cliVersion -or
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
