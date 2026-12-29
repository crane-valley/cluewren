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
$json = & (Join-Path $PSScriptRoot 'read-regression-results.ps1') -Report $Report -ExitCode $ExitCode
if ($json.runId -cne $RunId -or $json.junit -isnot [string] -or $json.junit -cne 'written') {
    throw 'The run ID or JUnit status does not match this job.'
}
if ($ExpectedProject -and ![string]::Equals($json.project, [IO.Path]::TrimEndingDirectorySeparator($ExpectedProject),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Unexpected project in results.json.'
}
if ($json.attempts.Count % $Repeat -ne 0 -or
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
if ($suite.LocalName -cne 'testsuite' -or $suite.NamespaceURI -or $document.ChildNodes.Count -gt 2 -or $suite.GetAttribute('name') -cne 'Cluewren' -or
    $suite.ChildNodes.Count -ne $entries.Count -or $entries.Count -ne $json.attempts.Count + [int]$hasSuiteError -or
    $suite.GetAttribute('tests') -cne [string]$entries.Count) { throw 'JUnit has an unexpected set of tests.' }

$statuses = @{ passed = ''; failed = 'failure'; inconclusive = 'error'; error = 'error'
    cancelled = 'error'; notRun = 'skipped' }
for ($i = 0; $i -lt $entries.Count; $i++) {
    $node = $entries[$i]
    if ($i -lt $json.attempts.Count) {
        $attempt = $json.attempts[$i]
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
    if ($node.GetAttribute('name') -cne $name -or
        $node.NamespaceURI -or $node.GetAttribute('classname') -cne 'Cluewren' -or $node.GetAttribute('time') -notmatch '\A[0-9]+\.[0-9]{6}\z' -or
        $node.ChildNodes.Count -ne [int][bool]$kind -or
        ($kind -and ($node.FirstChild.LocalName -cne $kind -or $node.FirstChild.NamespaceURI -or $node.FirstChild.HasChildNodes -or
            $node.FirstChild.GetAttribute('type') -cne $reason -or $node.FirstChild.GetAttribute('message') -cne $reason))) {
        throw "JUnit disagrees with results.json for $name."
    }
}
foreach ($pair in @(@('failures','failure'), @('errors','error'), @('skipped','skipped'))) {
    if ($suite.GetAttribute($pair[0]) -cne [string]$suite.SelectNodes("testcase/$($pair[1])").Count) {
        throw "Unexpected JUnit count for $($pair[0])."
    }
}
