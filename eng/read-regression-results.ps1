#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Report,
    [Parameter(Mandatory)][int] $ExitCode
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$run = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
if ($run -isnot [Collections.IDictionary] -or $run.schemaVersion -isnot [long] -or $run.schemaVersion -ne 1 -or
    $run.mode -isnot [string] -or $run.mode -cne 'stateless' -or $run.project -isnot [string] -or !$run.project -or
    $run.runId -isnot [string] -or ![guid]::TryParseExact($run.runId, 'D', [ref]([guid]::Empty)) -or
    $run.complete -isnot [bool] -or !$run.complete -or $run.interrupted -isnot [bool] -or
    $run.exitCode -isnot [long] -or $run.exitCode -ne $ExitCode -or $run.suiteErrors -isnot [array] -or
    $run.attempts -isnot [array] -or $run.attempts.Count -notin 1..100) {
    throw 'The CLI and results.json disagree or the run is incomplete.'
}
foreach ($reason in $run.suiteErrors) {
    if ($reason -isnot [string] -or [string]::IsNullOrWhiteSpace($reason)) { throw 'Invalid suite error.' }
}

$counts = @{ passed = 0; failed = 0; inconclusive = 0; cancelled = 0; error = 0; notRun = 0; running = 0 }
$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($attempt in $run.attempts) {
    if ($attempt -isnot [Collections.IDictionary] -or $attempt.status -isnot [string] -or
        $attempt.status -cnotin $counts.Keys -or $attempt.status -ceq 'running' -or
        $attempt.number -isnot [long] -or $attempt.number -notin 1..100 -or
        $attempt.caseId -isnot [string] -or $attempt.caseId -cnotmatch '\A[a-z0-9-]{1,48}\z' -or
        $attempt.reason -isnot [string] -or [string]::IsNullOrWhiteSpace($attempt.reason) -or
        !$names.Add("$($attempt.caseId)#$($attempt.number)")) {
        throw 'Unexpected or unfinished attempt in results.json.'
    }
    $counts[$attempt.status]++
    if ($attempt.status -cnotin 'passed', 'failed') { continue }
    $failed = $attempt.status -ceq 'failed'
    $reason = if ($failed) { 'mismatch' } else { 'satisfied' }
    $items = $attempt.items
    if ($attempt.reason -cne $reason -or $items -isnot [array] -or $items.Count -notin 2..33) {
        throw 'The verdict requires an initial check and an expectation with a matching reason.'
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt $items.Count; $i++) {
        $item = $items[$i]
        $expected = if ($failed -and $i -eq $items.Count - 1) { 'mismatch' } else { 'met' }
        if ($item -isnot [Collections.IDictionary] -or $item.id -isnot [string] -or
            $item.id -cnotmatch '\A[a-z0-9-]{1,48}\z' -or !$seen.Add($item.id) -or
            $item.state -isnot [string] -or $item.state -cne $expected) {
            throw 'The ordered checks do not support the verdict.'
        }
    }
}
if ($run.counts -isnot [Collections.IDictionary] -or $run.counts.Count -ne $counts.Count) {
    throw 'Unexpected set of status counts.'
}
foreach ($status in $counts.Keys) {
    if ($run.counts[$status] -isnot [long] -or $run.counts[$status] -ne $counts[$status]) {
        throw "Unexpected count for $status."
    }
}
$expected = if ($run.suiteErrors.Count -or $counts.error -or
    (!$run.interrupted -and ($counts.cancelled -or $counts.notRun))) { 2 }
    elseif ($run.interrupted) { 130 }
    elseif ($counts.failed) { 1 }
    elseif ($counts.inconclusive) { 3 }
    else { 0 }
if ($expected -ne $ExitCode) { throw 'The reported outcomes do not support the exit code.' }
return $run
