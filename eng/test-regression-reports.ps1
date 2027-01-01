#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [ValidateNotNullOrEmpty()][string] $InstallDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$worker = $PSScriptRoot
function Test-InstalledWorker([string] $directory, [string] $worker) {
    $files = 'assert-regression-path.ps1', 'assert-regression-reports.ps1', 'compare-regression-check.ps1',
        'read-regression-results.ps1', 'test-regression.ps1'
    $actual = @(Get-ChildItem -LiteralPath $worker -Force -Name)
    if (Compare-Object $files $actual -CaseSensitive) { throw 'Unexpected worker files in the Windows ZIP.' }
    foreach ($file in $files) {
        $installed = Get-FileHash -LiteralPath (Join-Path $worker $file)
        $source = Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $file)
        if ($installed.Hash -cne $source.Hash) { throw "The packaged worker differs at $file." }
    }
    $cli = Join-Path $directory 'cluewren.exe'
    $sample = Join-Path (Split-Path -Parent $PSScriptRoot) 'examples/UnityRegression'
    $json = & $cli test --project $sample --case chest-exit --repeat 2 --plan
    if ($LASTEXITCODE -ne 0) { throw 'The packaged CLI could not plan the sample.' }
    $plan = ($json -join "`n") | ConvertFrom-Json -AsHashtable -NoEnumerate
    if ($plan -isnot [Collections.IDictionary] -or $plan.schemaVersion -isnot [long] -or $plan.schemaVersion -ne 1 -or
        $plan.caseIds -isnot [array] -or $plan.caseIds.Count -ne 1 -or $plan.caseIds[0] -isnot [string] -or
        $plan.caseIds[0] -cne 'chest-exit' -or $plan.repeat -isnot [long] -or $plan.repeat -ne 2 -or
        $plan.attemptCount -isnot [long] -or $plan.attemptCount -ne 2 -or
        $plan.suiteTimeoutSeconds -isnot [long] -or $plan.suiteTimeoutSeconds -lt 600 -or
        $plan.planSha256 -isnot [string] -or $plan.planSha256 -cnotmatch '\A[a-f0-9]{64}\z') {
        throw 'Unexpected plan from the packaged CLI.'
    }
    $json = & $cli test --project $sample --case local-copy --case chest-exit --repeat 2 --plan
    if ($LASTEXITCODE -ne 0) { throw 'The packaged CLI rejected multiple cases.' }
    $ordered = ($json -join "`n") | ConvertFrom-Json -AsHashtable -NoEnumerate
    if ($ordered.caseIds.Count -ne 2 -or $ordered.caseIds[0] -cne 'local-copy' -or
        $ordered.caseIds[1] -cne 'chest-exit' -or $ordered.attemptCount -ne 4 -or
        $ordered.suiteTimeoutSeconds -ne 1840 -or $ordered.planSha256 -ceq $plan.planSha256) {
        throw 'The packaged CLI changed the selection, order or time budget.'
    }
    $PSNativeCommandUseErrorActionPreference = $false
    $unused = Join-Path $folder 'unused'
    $message = pwsh -NoProfile -File (Join-Path $worker 'test-regression.ps1') -Cli $cli -Project $sample `
        -Results $unused -Repeat 0 -Unity (Join-Path $folder 'missing.exe') 2>&1
    if ($LASTEXITCODE -ne 2 -or ($message -join "`n") -cnotmatch 'Specify -Repeat from 1 to 100\.' -or
        (Test-Path -LiteralPath $unused)) { throw 'The packaged worker failed the argument check.' }
    $message = pwsh -NoProfile -File (Join-Path $worker 'test-regression.ps1') -Cli $cli -Project $sample `
        -Results $unused -ExpectPlan ('A' * 64) -Unity (Join-Path $folder 'missing.exe') 2>&1
    if ($LASTEXITCODE -ne 2 -or ($message -join "`n") -cnotmatch 'Specify -ExpectPlan' -or
        (Test-Path -LiteralPath $unused)) { throw 'The packaged worker accepted an invalid plan digest.' }
    foreach ($source in 'bad-id', [guid]::Empty.ToString('D')) {
        $message = pwsh -NoProfile -File (Join-Path $worker 'test-regression.ps1') -Cli $cli -Project $sample `
            -Results $unused -RetryFrom $source -Unity (Join-Path $folder 'missing.exe') 2>&1
        if ($LASTEXITCODE -ne 2 -or ($message -join "`n") -cnotmatch 'Specify -RetryFrom' -or
            (Test-Path -LiteralPath $unused)) { throw 'The packaged worker failed the retry run ID check.' }
    }
    $message = pwsh -NoProfile -File (Join-Path $worker 'test-regression.ps1') -Cli $cli -Project $sample `
        -Results $unused -RetryFrom ([guid]::NewGuid().ToString('D')) -Case chest-exit -Unity (Join-Path $folder 'missing.exe') 2>&1
    if ($LASTEXITCODE -ne 2 -or ($message -join "`n") -cnotmatch 'Specify -RetryFrom' -or
        (Test-Path -LiteralPath $unused)) { throw 'The packaged worker failed to reject conflicting selections.' }
}
if ($PSBoundParameters.ContainsKey('InstallDirectory')) {
    $install = (Resolve-Path -LiteralPath $InstallDirectory).Path
    $worker = Join-Path $install 'worker'
    Push-Location -LiteralPath $folder
    try { Test-InstalledWorker $install $worker }
    finally { Pop-Location }
}
$validate = Join-Path $worker 'assert-regression-reports.ps1'
$compare = Join-Path $worker 'compare-regression-check.ps1'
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
        cliVersion = '1'; kitVersion = '1'; project = $folder; suiteErrors = @(); inconsistentCases = @()
        counts = @{ notRun = 0; running = 0; failed = [int]$Failed; passed = [int](!$Failed)
            inconclusive = 0; cancelled = 0; error = 0 }
        attempts = @(@{ trialId = [guid]::NewGuid().ToString('D')
            caseId = 'door'; number = 1; status = $status; reason = $reason; seconds = 0.5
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

function New-GroupReport([bool] $Failed) {
    $run = New-Report $Failed
    $run.inputHashes['map/harness.cs.txt'] = 'e' * 64
    $run.inputHashes['map/lib.cs.txt'] = $null
    $run.attempts = @(foreach ($pass in 1, 2) {
        $other = (New-Report $false).attempts[0]
        $other.caseId = 'map'
        $other.number = $pass
        $other.items[-1].id = 'loaded'
        $other
        $door = (New-Report $Failed).attempts[0]
        $door.number = $pass
        $door
    })
    $run.counts.failed = 2 * [int]$Failed
    $run.counts.passed = 4 - $run.counts.failed
    return $run
}

function Test-RepeatEvidence {
    $run = New-GroupReport $false
    $entries = foreach ($row in $run.attempts) {
        '<testcase name="' + $row.caseId + '#' + $row.number + '" classname="Cluewren" time="0.500000" />'
    }
    $body = '<testsuite name="Cluewren" tests="4" failures="0" errors="0" skipped="0">' +
        ($entries -join '') + '</testsuite>'
    [IO.File]::WriteAllText($xml, $body)
    $run.junitSha256 = (Get-FileHash -LiteralPath $xml).Hash.ToLowerInvariant()
    $job = @{ Report = $after; Xml = $xml; RunId = $run.runId; ExitCode = 0 }
    $check = { & $validate @job -ExpectedCases map,door -Repeat 2 }
    $json = $run | ConvertTo-Json -Depth 10 -Compress
    [IO.File]::WriteAllText($after, $json)
    & $check
    & $validate @job -Repeat 2
    Assert-Rejected 'wrong number of passes without a case filter' { & $validate @job -Repeat 4 }
    $read = { & (Join-Path $worker 'read-regression-results.ps1') -Report $after -ExitCode 0 }
    & $read | Out-Null
    foreach ($edit in @(
        { $copy.attempts = $copy.attempts[0,1,3,2] }
        { $copy.attempts = $copy.attempts[0,1,2]; $copy.counts.passed-- }
        { $copy.attempts[2].number = 3 }
        { $copy.attempts[0].number = 3 }
        { $copy.inconsistentCases = @('door') }
        { $copy.inconsistentCases = $null }
        { $copy.Remove('inconsistentCases') }
        { $copy.runId = [guid]::Empty.ToString() }
    )) {
        $copy = $json | ConvertFrom-Json -AsHashtable
        & $edit
        $copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        Assert-Rejected "$edit" $read
    }
    foreach ($edit in @(
        { $trial.items[1].id = 'other' }
        { $trial.items = $trial.items[1,0] }
        { $trial.items += @{ id = 'extra'; state = 'met' } }
        { $trial.trialId = $copy.attempts[0].trialId.ToUpperInvariant() }
        { $trial.trialId = $run.runId }
        { $trial.trialId = [guid]::Empty.ToString() }
        { $trial.trialId = 'not-a-guid' }
        { $trial.Remove('trialId') }
    )) {
        $copy = $json | ConvertFrom-Json -AsHashtable
        $trial = $copy.attempts[3]
        & $edit
        $copy | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        Assert-Rejected "$edit" $check
    }
    foreach ($changed in @(
        $json.Replace('"attempts":[', '"attempts":[],"attempts":[')
        $json.Replace('"passed":4', '"passed":3,"passed":4')
        $json.Replace('"status":"passed"', '"status":"failed","status":"passed"')
        $json.Replace('"state":"met"', '"state":"mismatch","st\u0061te":"met"')
    )) {
        if ($changed -ceq $json) { throw 'Expected a duplicate field in the fixture.' }
        [IO.File]::WriteAllText($after, $changed)
        Assert-Rejected 'duplicate field' $check
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($json.Insert(1, '"extra":"?",'))
    $bytes[[array]::IndexOf($bytes, [byte][char]'?')] = 0xff
    [IO.File]::WriteAllBytes($after, $bytes)
    Assert-Rejected 'invalid UTF-8' $check
}

function Test-GroupComparison {
    $single = New-Report $true
    $second = (New-Report $true).attempts[0]
    $second.number = 2
    $single.attempts += $second
    $single.counts.failed++
    $single | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
    New-Report $false | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
    $result = & $pair
    if ($result.Failed -ne 2 -or $result.Passed -ne 1) { throw 'Single-case repeat counts changed.' }

    $mixed = { & $compare -Before $before -After $after -Case door -WithPassingCases }
    $left = New-GroupReport $true
    $right = New-GroupReport $false
    $left | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
    $right | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
    Assert-Rejected 'other cases without opt-in' $pair
    $result = & $mixed
    if ($result.Expectation -cne 'open' -or $result.Failed -ne 2 -or $result.Passed -ne 2 -or
        ($result.ChangedSources -join ',') -cne 'Assets/Door.cs') {
        throw 'Expected only the selected case in the comparison.'
    }
    Assert-Rejected 'missing target' { & $compare -Before $before -After $after -Case absent -WithPassingCases }
    foreach ($edit in @(
        { $right.attempts = $right.attempts[1, 0, 3, 2] }
        { $right.attempts = $right.attempts[1, 3]; $right.counts.passed = 2 }
        { $right.attempts = $right.attempts[0, 1]; $right.counts.passed = 2 }
        { $right.attempts = $right.attempts[0, 1, 2]; $right.counts.passed = 3 }
        { $right.attempts[2].number = 3 }
        { $right.attempts[2].items[-1].id = 'other' }
        { $right.attempts[0].items[-1].id = 'other'; $right.attempts[2].items[-1].id = 'other' }
        { $left.inputHashes.Remove('map/lib.cs.txt'); $right.inputHashes.Remove('map/lib.cs.txt') }
        { $left.attempts = $left.attempts[0, 1, 3, 2]; $right.attempts = $right.attempts[0, 1, 3, 2] }
        {
            $left.attempts[0].status = 'inconclusive'
            $left.attempts[0].reason = 'unknown'
            $left.attempts[0].items[-1].state = 'unknown'
            $left.counts.passed--
            $left.counts.inconclusive++
        }
        {
            $left.attempts[0] = (New-Report $true).attempts[0]
            $left.attempts[0].caseId = 'map'
            $left.attempts[0].items[-1].id = 'loaded'
            $left.counts.failed++
            $left.counts.passed--
        }
        {
            $left.attempts[1] = (New-Report $false).attempts[0]
            $left.counts.failed--
            $left.counts.passed++
        }
    )) {
        $left = New-GroupReport $true
        $right = New-GroupReport $false
        & $edit
        $left | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
        $right | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        Assert-Rejected "$edit" $mixed
    }
}

function Test-MixedVerdicts {
    $run = New-GroupReport $true
    $run.attempts[2].status = 'inconclusive'
    $run.attempts[2].reason = 'unknown'
    $run.attempts[2].items[-1].state = 'unknown'
    $run.counts.inconclusive++
    $run.attempts[1].status = 'passed'
    $run.attempts[1].reason = 'satisfied'
    $run.attempts[1].items[-1].state = 'met'
    $run.counts.failed--
    $run.inconsistentCases = @('map', 'door')
    $read = {
        $run | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        & (Join-Path $worker 'read-regression-results.ps1') -Report $after -ExitCode $run.exitCode
    }
    & $read | Out-Null
    foreach ($wrong in @(@('door'), @('door', 'map'), @('map', 'map'), @('map', 1), 'map/door')) {
        $run.inconsistentCases = $wrong
        Assert-Rejected 'incorrect mixed verdicts' $read
    }
    $run.attempts[0].status = 'error'
    $run.attempts[0].reason = 'cleanup_error'
    $run.counts.passed--
    $run.counts.error++
    $run.exitCode = 2
    $run.inconsistentCases = @('door')
    & $read | Out-Null
    $run.inconsistentCases = @('map', 'door')
    Assert-Rejected 'counted an execution error as a game verdict' $read

    $last = (New-GroupReport $false).attempts[0,1]
    foreach ($attempt in $last) { $attempt.number = 3 }
    $run.attempts += $last
    $run.counts.passed += 2
    $run.inconsistentCases = @('door', 'map')
    & $read | Out-Null
    $run.inconsistentCases = @('map', 'door')
    Assert-Rejected 'used attempt order instead of first game verdict' $read
}

function Test-OtherVerdicts {
    $partial = New-Report $false
    $partial.exitCode = 130
    $partial.interrupted = $true
    $partial.counts.cancelled = 1
    $partial.counts.notRun = 1
    $partial.attempts += @(
        @{ trialId = [guid]::NewGuid().ToString('D')
            caseId = 'door'; number = 2; status = 'cancelled'; reason = 'cancelled'; seconds = 0.5
            items = @(@{ id = 'locked'; state = 'met' }, @{ id = 'open'; state = 'notEvaluated' }) }
        @{ trialId = [guid]::NewGuid().ToString('D')
            caseId = 'door'; number = 3; status = 'notRun'; reason = 'cancelled'; seconds = $null
            items = @(@{ id = 'locked'; state = 'notEvaluated' }, @{ id = 'open'; state = 'notEvaluated' }) }
    )
    $summary = '<testcase name="__suite__" classname="Cluewren" time="0.000000"><error type="cancelled" message="cancelled"/></testcase>'
    $body = @"
<testsuite name="Cluewren" tests="4" failures="0" errors="2" skipped="1">
  <testcase name="door#1" classname="Cluewren" time="0.500000"/>
  <testcase name="door#2" classname="Cluewren" time="0.500000"><error type="cancelled" message="cancelled"/></testcase>
  <testcase name="door#3" classname="Cluewren" time="0.000000"><skipped type="cancelled" message="cancelled"/></testcase>
  $summary
</testsuite>
"@
    $check = {
        $partial | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        [IO.File]::WriteAllText($xml, $body)
        & $validate -Report $after -Xml $xml -RunId $partial.runId -ExitCode $partial.exitCode -ExpectedCases door -Repeat 3
    }
    & $check
    $original = $body
    foreach ($entry in 'door#3', '__suite__') {
        $name = 'name="' + $entry + '" classname="Cluewren" time="'
        $body = $original.Replace($name + '0.000000"', $name + '1.000000"')
        Assert-Rejected "nonzero time for $entry" $check
    }
    $body = $original
    $body = $body.Replace($summary, '').Replace('tests="4"', 'tests="3"').Replace('errors="2"', 'errors="1"')
    Assert-Rejected 'missing interruption summary' $check
    $partial.interrupted = $false
    $partial.exitCode = 0
    Assert-Rejected 'silent partial success' $check
    $partial.interrupted = $true
    $partial.exitCode = 2
    $partial.suiteErrors = @('cleanup_error')
    $body = $original.Replace($summary, $summary.Replace('cancelled', 'cleanup_error'))
    & $check
    $partial.attempts[2].items[0].state = 'met'
    Assert-Rejected 'evaluated unstarted attempt' $check
    $partial.attempts[2].items[0].state = 'notEvaluated'
    $partial.suiteErrors = @('bad reason')
    $body = $body.Replace('cleanup_error', 'bad reason')
    Assert-Rejected 'invalid suite reason' $check

    $run = New-Report $false
    $run.counts.passed = 0
    $trial = $run.attempts[0]
    $check = {
        $run | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $after
        [IO.File]::WriteAllText($xml, @"
<testsuite name="Cluewren" tests="1" failures="0" errors="1" skipped="0">
  <testcase name="door#1" classname="Cluewren" time="0.500000"><error type="$($trial.reason)" message="$($trial.reason)"/></testcase>
</testsuite>
"@)
        & $validate -Report $after -Xml $xml -RunId $run.runId -ExitCode $run.exitCode -ExpectedCases door
    }
    $run.counts.inconclusive = 1
    $run.exitCode = 3
    $trial.status = 'inconclusive'
    $trial.reason = 'unknown'
    $trial.items[-1].state = 'unknown'
    & $check
    $trial.items[-1].state = 'met'
    Assert-Rejected 'unknown with every item met' $check
    $trial.reason = 'satisfied'
    Assert-Rejected 'inconclusive success' $check
    $run.counts.inconclusive = 0
    $run.counts.error = 1
    $run.exitCode = 2
    $trial.status = 'error'
    $trial.reason = 'cleanup_error'
    & $check
    $trial.reason = 'mismatch'
    Assert-Rejected 'error classified as a failed expectation' $check
    $trial.reason = 'child_exit'
    $trial.items[0].id = 'com1'
    Assert-Rejected 'reserved item ID' $check
    $trial.items[0].id = 'locked'
    $trial.items = @()
    Assert-Rejected 'empty items' $check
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
$sourceRun = [guid]::NewGuid()
$checkSource = { & $validate -Report $before -Xml $xml -RunId $broken.runId -ExitCode 1 -ExpectedRetryFrom $sourceRun }
$standalone = { & $validate -Report $before -Xml $xml -RunId $broken.runId -ExitCode 1 -ExpectedRetryFrom $null }
& $standalone
Assert-Rejected 'missing retry source' $checkSource
$retry = $broken.Clone()
$retry.retryFrom = $sourceRun.ToString('D')
$retry | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
& $checkSource
& $check
Assert-Rejected 'unexpected retry source' $standalone
$retry.retryFrom = [guid]::NewGuid().ToString('D')
$retry | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
Assert-Rejected 'wrong retry source' $checkSource
$retry.retryFrom = $null
$retry | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
& $standalone
Assert-Rejected 'null retry source' $checkSource
foreach ($bad in @($broken.runId, [guid]::Empty.ToString('D'), 'wrong', (, $sourceRun.ToString('D')))) {
    $retry.retryFrom = $bad
    $retry | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
    Assert-Rejected 'invalid retry source' $check
}
$broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
$plan = 'e' * 64
$checkPlan = { & $validate -Report $before -Xml $xml -RunId $broken.runId -ExitCode 1 -ExpectedPlan $plan }
Assert-Rejected 'missing plan digest' $checkPlan
$pinned = $broken.Clone()
$pinned.planSha256 = $plan
$pinned | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
& $checkPlan
foreach ($bad in @(('f' * 64), ('E' * 64), $null, (, $plan), ($plan + [char]0))) {
    $pinned.planSha256 = $bad
    $pinned | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
    Assert-Rejected 'unexpected plan digest' $checkPlan
}
$broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
$result = & $pair
if ($result.Expectation -cne 'open' -or ($result.ChangedSources -join ',') -cne 'Assets/Door.cs') {
    throw 'The comparison did not isolate the changed source.'
}

foreach ($edit in @(
    { $copy.counts.running = $false }
    { $copy.attempts[0].items[0].id = 'no--gap' }
    { $copy.attempts[0].reason = @('mismatch') }
    { $copy.attempts[0].number = '1' }
    { $copy.attempts[0].seconds = '0.5' }
    { $copy.attempts[0].seconds = $null }
    { $copy.attempts[0].seconds = -1 }
    { $copy.junitSha256 = $null }
    { $copy.junitSha256 = @('0' * 64) }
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
    $body.Replace('0.500000', '0.510000')
    $body.Replace('<testsuite ', '<testsuite hostname="private" ')
    $body.Replace('<testcase ', '<testcase file="private" ')
    $body.Replace('<failure ', '<failure detail="private" ')
    "<!-- private -->$body"
    "<?private data?>$body"
    "$body<!-- private -->"
    $body.Replace('Cluewren', "Cluew`u{200B}ren")
    $body.Replace('<testcase ', '<testcase xmlns:local="urn:private" ')
    $body.Replace('<testcase ', '<testcase attributes="private" ')
    $body.Replace('<failure ', '<failure attributes="a" Attributes="b" ')
    $body.Replace('<testcase ', '<testcase attributes="a" Attributes="b" ATTRIBUTES="c" ')
    $body.Replace('<testsuite ', '<testsuite attributes="a" Attributes="b" ATTRIBUTES="c" AttriButes="d" AtTributes="e" ')
    $body.Replace('</testcase>', '<ChildNodes>extra</ChildNodes></testcase>')
    ($body + (' ' * 131072))
)) {
    [IO.File]::WriteAllText($xml, $bad)
    Assert-Rejected 'changed JUnit' $check
}
[IO.File]::WriteAllText($xml, $body)
$snapshot = [IO.File]::ReadAllBytes($xml)
& (Join-Path $worker 'assert-regression-path.ps1') $folder 'junit.xml'
$linked = Join-Path $folder 'linked.xml'
[IO.File]::WriteAllBytes($linked, $snapshot)
New-Item -ItemType HardLink -Path (Join-Path $folder 'alias.xml') -Target $linked | Out-Null
Assert-Rejected 'a hard-linked report' { [CluewrenJobFiles]::OpenReport($linked).Dispose() }
$locked = [CluewrenJobFiles]::OpenReport($xml)
$checkLocked = { & $validate -Report $before -LockedXml $locked -RunId $broken.runId -ExitCode 1 }
try { Assert-Rejected 'publication without a digest' $checkLocked }
finally { $locked.Dispose() }
$broken.junitSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($snapshot)).ToLowerInvariant()
$broken | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $before
& $check
[IO.File]::WriteAllText($xml, $body + "`n")
Assert-Rejected 'different XML bytes with the same outcomes' $check
[IO.File]::WriteAllBytes($xml, $snapshot)
$acl = (Get-Acl -LiteralPath $xml).Sddl
$published = Join-Path $folder 'published.xml'
$reader = [IO.File]::Open($xml, 'Open', 'Read', 'Read,Delete')
try { $locked = [CluewrenJobFiles]::OpenReport($xml) }
finally { $reader.Dispose() }
try {
    & $checkLocked
    Assert-Rejected 'write during publication' { [IO.File]::WriteAllText($xml, '<private/>') }
    Assert-Rejected 'move during publication' { [IO.File]::Move($xml, $published) }
    Assert-Rejected 'overwriting an existing report' { [CluewrenJobFiles]::PublishReport($locked, $before) }
    $other = (New-Item -ItemType Directory -Path (Join-Path $folder 'other')).FullName
    Assert-Rejected 'changing the output folder' { [CluewrenJobFiles]::PublishReport($locked, (Join-Path $other 'junit.xml')) }
    if (![IO.File]::Exists($xml) -or [IO.File]::ReadAllText($before) -notmatch 'junitSha256') {
        throw 'A failed publication must leave both files in place.'
    }
    [CluewrenJobFiles]::PublishReport($locked, $published)
}
finally { $locked.Dispose() }
if ([IO.File]::Exists($xml) -or (Get-Acl -LiteralPath $published).Sddl -cne $acl -or
    ![Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($published), $snapshot)) {
    throw 'Publication must preserve the verified bytes and access rules.'
}
[IO.File]::WriteAllBytes($xml, $snapshot)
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
Test-RepeatEvidence
Test-MixedVerdicts
Test-OtherVerdicts
Test-GroupComparison
Write-Output 'Checked report consistency and before/after comparison.'
