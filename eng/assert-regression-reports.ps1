#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Report,
    [Parameter(Mandatory)][string] $Xml,
    [Parameter(Mandatory)][string] $RunId,
    [Parameter(Mandatory)][int] $ExitCode,
    [ValidateNotNullOrEmpty()][string] $ExpectedProject,
    [string[]] $ExpectedCases,
    [ValidateRange(1, 100)][int] $Repeat = 1
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (![guid]::TryParseExact($RunId, 'D', [ref]([guid]::Empty))) { throw 'Invalid run ID.' }
$json = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json -AsHashtable
if ($json.schemaVersion -isnot [long] -or $json.schemaVersion -ne 1 -or $json.mode -isnot [string] -or $json.mode -cne 'stateless' -or
    $json.project -isnot [string] -or !$json.project -or $json.complete -isnot [bool] -or !$json.complete -or
    $json.runId -isnot [string] -or $json.runId -cne $RunId -or $json.exitCode -isnot [long] -or $json.exitCode -ne $ExitCode -or
    $json.junit -isnot [string] -or $json.junit -cne 'written' -or $json.attempts -isnot [array] -or !$json.attempts.Count -or
    $json.interrupted -isnot [bool] -or $json.suiteErrors -isnot [array]) {
    throw 'The CLI and results.json disagree or the run is incomplete.'
}

foreach ($reason in $json.suiteErrors) {
    if ($reason -isnot [string] -or [string]::IsNullOrWhiteSpace($reason)) {
        throw 'Invalid suite error in results.json.'
    }
}
if ($ExpectedProject -and ![string]::Equals($json.project, [IO.Path]::TrimEndingDirectorySeparator($ExpectedProject),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Unexpected project in results.json.'
}
if ($json.attempts.Count -gt 100 -or $json.attempts.Count % $Repeat -ne 0 -or
    ($PSBoundParameters.ContainsKey('ExpectedCases') -and
        (!$ExpectedCases.Count -or $json.attempts.Count -ne $Repeat * $ExpectedCases.Count))) {
    throw 'Unexpected attempt count in results.json.'
}

$settings = [Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$document = [Xml.XmlDocument]::new()
$document.XmlResolver = $null
$reader = [Xml.XmlReader]::Create((Resolve-Path -LiteralPath $Xml).Path, $settings)
try { $document.Load($reader) }
finally { $reader.Dispose() }
$suite = $document.DocumentElement
$entries = @($suite.SelectNodes('testcase'))
$hasSuiteError = $json.suiteErrors.Count -gt 0 -or $json.interrupted -or
    $json.counts.notRun -eq $json.attempts.Count
if ($suite.LocalName -cne 'testsuite' -or $suite.GetAttribute('name') -cne 'Cluewren' -or
    $suite.ChildNodes.Count -ne $entries.Count -or $entries.Count -ne $json.attempts.Count + [int]$hasSuiteError -or
    $suite.GetAttribute('tests') -cne [string]$entries.Count) { throw 'JUnit has an unexpected set of tests.' }

$statuses = @{ passed = ''; failed = 'failure'; inconclusive = 'error'; error = 'error'
    cancelled = 'error'; notRun = 'skipped' }
$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
for ($i = 0; $i -lt $entries.Count; $i++) {
    $node = $entries[$i]
    if ($i -lt $json.attempts.Count) {
        $attempt = $json.attempts[$i]
        if ($attempt.status -isnot [string] -or $attempt.status -cnotin $statuses.Keys -or
            $attempt.reason -isnot [string] -or [string]::IsNullOrWhiteSpace($attempt.reason) -or
            $attempt.number -isnot [long] -or $attempt.number -lt 1 -or $attempt.caseId -isnot [string] -or !$attempt.caseId) {
            throw 'Unexpected attempt in results.json.'
        }
        if ($ExpectedCases -and ($attempt.caseId -cne $ExpectedCases[$i % $ExpectedCases.Count] -or
            $attempt.number -ne 1 + [Math]::Floor($i / $ExpectedCases.Count))) {
            throw 'Results do not match the selected cases and repeat order.'
        }
        $name = "$($attempt.caseId)#$($attempt.number)"
        $kind = $statuses[$attempt.status]
        $reason = $attempt.reason
    }
    else {
        $name = '__suite__'
        $kind = 'error'
        $reason = if ($json.suiteErrors.Count) { $json.suiteErrors[0] }
            elseif ($json.interrupted) { 'cancelled' } else { 'invalid_result' }
    }
    if (!$names.Add($name) -or $node.GetAttribute('name') -cne $name -or
        $node.GetAttribute('classname') -cne 'Cluewren' -or $node.GetAttribute('time') -notmatch '^[0-9]+\.[0-9]{6}$' -or
        $node.ChildNodes.Count -ne [int][bool]$kind -or
        ($kind -and ($node.FirstChild.LocalName -cne $kind -or $node.FirstChild.GetAttribute('type') -cne $reason -or
            $node.FirstChild.GetAttribute('message') -cne $reason))) {
        throw "JUnit disagrees with results.json for $name."
    }
}
if ($json.counts.Count -ne $statuses.Count + 1 -or $json.counts.running -isnot [long] -or $json.counts.running -ne 0) {
    throw 'Unexpected or unfinished status counts.'
}
foreach ($status in $statuses.Keys) {
    if ($json.counts[$status] -isnot [long] -or $json.counts[$status] -ne @($json.attempts | Where-Object status -CEQ $status).Count) {
        throw "Unexpected count for $status."
    }
}
foreach ($pair in @(@('failures','failure'), @('errors','error'), @('skipped','skipped'))) {
    if ($suite.GetAttribute($pair[0]) -cne [string]$suite.SelectNodes("testcase/$($pair[1])").Count) {
        throw "Unexpected JUnit count for $($pair[0])."
    }
}
$expected = if ($json.suiteErrors.Count -or $json.counts.error -or
    (!$json.interrupted -and ($json.counts.cancelled -or $json.counts.notRun))) { 2 }
    elseif ($json.interrupted) { 130 }
    elseif ($json.counts.failed) { 1 }
    elseif ($json.counts.inconclusive) { 3 }
    else { 0 }
if ($expected -ne $ExitCode) { throw 'The reported outcomes do not support the exit code.' }
