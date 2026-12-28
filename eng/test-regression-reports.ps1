#Requires -Version 7.3
[CmdletBinding()]
param([Parameter(Mandatory)][string] $OutputDirectory)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$validate = Join-Path $PSScriptRoot 'assert-regression-reports.ps1'
$compare = Join-Path $PSScriptRoot 'compare-regression-check.ps1'
$before = Join-Path $folder 'before.json'
$after = Join-Path $folder 'after.json'
$xml = Join-Path $folder 'junit.xml'

function New-Report([bool] $Failed) {
    $status = if ($Failed) { 'failed' } else { 'passed' }
    $reason = if ($Failed) { 'mismatch' } else { 'satisfied' }
    $last = if ($Failed) { 'mismatch' } else { 'met' }
    $source = if ($Failed) { '1' * 64 } else { '2' * 64 }
    return @{
        schemaVersion = 1; runId = [guid]::NewGuid().ToString('D'); mode = 'stateless'
        complete = $true; interrupted = $false; exitCode = [int]$Failed; junit = 'written'
        cliVersion = '1'; kitVersion = '1'; project = $folder; suiteErrors = @()
        counts = @{ notRun = 0; running = 0; failed = [int]$Failed; passed = [int](!$Failed)
            inconclusive = 0; cancelled = 0; error = 0 }
        attempts = @(@{ caseId = 'door'; number = 1; status = $status; reason = $reason
            items = @(@{ id = 'locked'; state = 'met' }, @{ id = 'open'; state = $last }) })
        inputHashes = @{ 'suite.json' = 'a' * 64; 'door/harness.cs.txt' = 'b' * 64; 'door/lib.cs.txt' = $null }
        baseline = @{ engineVersion = '6000'; pluginVersion = '1'; hookHash = 'c' * 64; getterHash = 'd' * 64
            sourceHashes = @{ 'Assets/Door.cs' = $source } }
    }
}

function Assert-Rejected([string] $Name, [scriptblock] $Check) {
    try { & $Check | Out-Null }
    catch { return }
    throw "Accepted inconsistent evidence: $Name."
}

$broken = New-Report $true
$fixed = New-Report $false
$body = @"
<testsuite name="Cluewren" tests="1" failures="1" errors="0" skipped="0">
  <testcase name="door#1" classname="Cluewren" time="0.500000">
    <failure type="mismatch" message="mismatch" />
  </testcase>
</testsuite>
"@
[IO.File]::WriteAllText($xml, $body)
$broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
$fixed | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
$check = { & $validate -Report $before -Xml $xml -RunId $broken.runId -ExitCode 1 -ExpectedProject $folder -ExpectedCases door }
$pair = { & $compare -Before $before -After $after -Case door }
& $check
$result = & $pair
if ($result.Expectation -cne 'open' -or ($result.ChangedSources -join ',') -cne 'Assets/Door.cs') {
    throw 'The comparison did not isolate the changed source.'
}

foreach ($edit in @(
    { $copy.counts.running = $false }
    { $copy.attempts[0].reason = @('mismatch') }
    { $copy.attempts[0].number = '1' }
    { $copy.suiteErrors = @('') }
)) {
    $copy = New-Report $true
    $copy.runId = $broken.runId
    & $edit
    $copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
    Assert-Rejected "$edit" $check
}
$broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
foreach ($bad in @(
    $body.Replace('message="mismatch"', 'message="other"')
    $body.Replace('</testsuite>', '<error/></testsuite>')
    $body.Replace('door#1', 'door#2')
)) {
    [IO.File]::WriteAllText($xml, $bad)
    Assert-Rejected 'changed JUnit' $check
}
[IO.File]::WriteAllText($xml, $body)
foreach ($edit in @(
    { $copy.schemaVersion = '1' }
    { $copy.interrupted = 0 }
    { $copy.attempts[0].items[0].id = '' }
    { $copy.attempts[0].number = '1' }
    { $copy.baseline.hookHash = @('c' * 64) }
    { $copy.inputHashes['suite.json'] = '0' * 64 }
)) {
    $copy = New-Report $false
    & $edit
    $copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
    Assert-Rejected "$edit" $pair
}
& $check
$passedXml = Join-Path $folder 'passed.xml'
[IO.File]::WriteAllText($passedXml, @"
<testsuite name="Cluewren" tests="1" failures="0" errors="0" skipped="0">
  <testcase name="door#1" classname="Cluewren" time="0.500000" />
</testsuite>
"@)
$success = { & $validate -Report $after -Xml $passedXml -RunId $fixed.runId -ExitCode 0 -ExpectedProject $folder -ExpectedCases door }
$fixed | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
& $success
foreach ($edit in @(
    { $copy.attempts[0].reason = 'mismatch' }
    { $copy.attempts[0].items[-1].state = 'mismatch' }
    { $copy.attempts[0].items = @() }
    { $copy.counts.error = 1 }
)) {
    $copy = New-Report $false
    $copy.runId = $fixed.runId
    & $edit
    $copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
    Assert-Rejected "$edit" $success
    Assert-Rejected "$edit" $pair
}
ConvertTo-Json -InputObject @($fixed) -Depth 10 | Set-Content -LiteralPath $after
Assert-Rejected 'wrapped JSON' $success
Assert-Rejected 'wrapped JSON' $pair
$copy = New-Report $false
$copy.runId = $broken.runId.ToUpperInvariant()
$copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
Assert-Rejected 'same run' $pair
$fixed | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
& $success
& $pair | Out-Null
Write-Output 'Checked report consistency and before/after comparison.'
