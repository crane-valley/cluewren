#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Report,
    [Parameter(Mandatory, ParameterSetName='Path')][string] $Xml,
    [Parameter(Mandatory, ParameterSetName='Locked')][IO.FileStream] $LockedXml,
    [Parameter(Mandatory)][string] $RunId,
    [Parameter(Mandatory)][int] $ExitCode,
    [ValidateNotNullOrEmpty()][string] $ExpectedProject,
    [string[]] $ExpectedCases,
    [ValidateRange(1, 100)][int] $Repeat = 1,
    [string] $ExpectedPlan,
    [Nullable[guid]] $ExpectedRetryFrom
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$json = & (Join-Path $PSScriptRoot 'read-regression-results.ps1') -Report $Report -ExitCode $ExitCode
if ($json.runId -cne $RunId -or $json.junit -isnot [string] -or $json.junit -cne 'written') {
    throw 'The run ID or JUnit status does not match this job.'
}
if ($PSBoundParameters.ContainsKey('ExpectedPlan') -and
    ($ExpectedPlan -cnotmatch '\A[0-9a-f]{64}\z' -or $json['planSha256'] -isnot [string] -or
        ![string]::Equals($json.planSha256, $ExpectedPlan, [StringComparison]::Ordinal))) {
    throw 'The test plan in results.json does not match this job.'
}
if ($PSBoundParameters.ContainsKey('ExpectedRetryFrom') -and $ExpectedRetryFrom -ne $json['retryFrom']) {
    throw 'The retry source in results.json does not match this job.'
}
if ($ExpectedProject -and ![string]::Equals($json.project, [IO.Path]::TrimEndingDirectorySeparator($ExpectedProject),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Unexpected project in results.json.'
}
if ($json.attempts[-1].number -ne $Repeat -or
    ($PSBoundParameters.ContainsKey('ExpectedCases') -and
        (!$ExpectedCases.Count -or $json.attempts.Count -ne $Repeat * $ExpectedCases.Count))) {
    throw 'Unexpected attempt count in results.json.'
}

if ($LockedXml -and !$json.Contains('junitSha256')) {
    throw 'Missing JUnit digest. Use the script from the same revision as the CLI.'
}
$file = $LockedXml ?? [IO.File]::OpenRead((Resolve-Path -LiteralPath $Xml).Path)
try {
    if ($file.Length -gt 128KB) { throw 'JUnit exceeds the size limit for 100 attempts.' }
    $file.Position = 0
    $bytes = [byte[]]::new($file.Length)
    $file.ReadExactly($bytes, 0, $bytes.Length)
}
finally { if (!$LockedXml) { $file.Dispose() } }
if ($json.Contains('junitSha256')) {
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    if ($json.junitSha256 -isnot [string] -or !$digest.Equals($json.junitSha256, [StringComparison]::Ordinal)) {
        throw 'JUnit does not match the file recorded by the CLI.'
    }
}

$settings = [Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$settings.CloseInput = $true
$document = [Xml.XmlDocument]::new()
$document.XmlResolver = $null
$reader = [Xml.XmlReader]::Create([IO.MemoryStream]::new($bytes, $false), $settings)
try { $document.Load($reader) }
finally { $reader.Dispose() }
$suite = $document.get_DocumentElement()
$entries = @($suite.SelectNodes('testcase'))
$hasSuiteError = $json.suiteErrors.Count -gt 0 -or $json.interrupted -or
    $json.counts.notRun -eq $json.attempts.Count
if ($document.get_ChildNodes().Count -ne (1 + [int]($document.get_FirstChild() -is [Xml.XmlDeclaration])) -or
    !$suite.get_LocalName().Equals('testsuite') -or $suite.get_NamespaceURI() -or $suite.get_Attributes().Count -ne 5 -or
    !$suite.GetAttribute('name').Equals('Cluewren') -or
    $suite.get_ChildNodes().Count -ne $entries.Count -or $entries.Count -ne $json.attempts.Count + [int]$hasSuiteError -or
    !$suite.GetAttribute('tests').Equals([string]$entries.Count)) { throw 'JUnit has an unexpected set of tests.' }

$statuses = @{ passed = ''; failed = 'failure'; inconclusive = 'error'; error = 'error'
    cancelled = 'error'; notRun = 'skipped' }
for ($i = 0; $i -lt $entries.Count; $i++) {
    $node = $entries[$i]
    if ($i -lt $json.attempts.Count) {
        $attempt = $json.attempts[$i]
        if ($ExpectedCases -and $i -lt $ExpectedCases.Count -and $attempt.caseId -cne $ExpectedCases[$i]) {
            throw 'Results do not match the selected cases and repeat order.'
        }
        $name = "$($attempt.caseId)#$($attempt.number)"
        $kind = $statuses[$attempt.status]
        $reason = $attempt.reason
        $seconds = $attempt.seconds
        if ($attempt.status -ceq 'notRun') {
            if ($null -ne $seconds) { throw 'An unstarted attempt has a duration.' }
            $seconds = 0
        }
        elseif (($seconds -isnot [double] -and $seconds -isnot [long]) -or
            ![double]::IsFinite($seconds) -or [double]::IsNegative($seconds)) { throw 'Invalid attempt duration.' }
    }
    else {
        $name = '__suite__'
        $kind = 'error'
        $seconds = 0
        $reason = if ($json.suiteErrors.Count) { $json.suiteErrors[0] }
            elseif ($json.interrupted) { 'cancelled' } else { 'invalid_result' }
    }
    $time = ([double]$seconds).ToString('0.000000', [Globalization.CultureInfo]::InvariantCulture)
    $outcome = $node.get_FirstChild()
    if ($node.get_Attributes().Count -ne 3 -or !$node.GetAttribute('name').Equals($name) -or
        $node.get_NamespaceURI() -or !$node.GetAttribute('classname').Equals('Cluewren') -or !$node.GetAttribute('time').Equals($time) -or
        $node.get_ChildNodes().Count -ne [int][bool]$kind -or
        ($kind -and ($outcome -isnot [Xml.XmlElement] -or $outcome.get_Attributes().Count -ne 2 -or
            !$outcome.get_LocalName().Equals($kind) -or $outcome.get_NamespaceURI() -or $outcome.get_HasChildNodes() -or
            !$outcome.GetAttribute('type').Equals($reason) -or !$outcome.GetAttribute('message').Equals($reason)))) {
        throw "JUnit disagrees with results.json for $name."
    }
}
foreach ($pair in @(@('failures','failure'), @('errors','error'), @('skipped','skipped'))) {
    if (!$suite.GetAttribute($pair[0]).Equals([string]$suite.SelectNodes("testcase/$($pair[1])").Count)) {
        throw "Unexpected JUnit count for $($pair[0])."
    }
}
