#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Report,
    [Parameter(Mandatory)][int] $ExitCode
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-ReportId($Value) {
    return $Value -is [string] -and $Value.Length -le 48 -and $Value -cmatch '\A[a-z0-9]+(-[a-z0-9]+)*\z' -and
        $Value -cnotmatch '\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z'
}

function Test-ErrorCode($Value) {
    return $Value -is [string] -and $Value -cmatch '\A[a-z][a-z0-9]*(_[a-z0-9]+)*\z' -and
        $Value -cnotin 'none', 'satisfied', 'mismatch', 'initial_state', 'blocked', 'unknown', 'scenario_timeout', 'cancelled'
}

function Assert-Checks($Attempt) {
    $items = $Attempt.items
    if ($items -isnot [array] -or $items.Count -notin 2..33) {
        throw 'Each attempt must include the initial check and the expectation.'
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $met = 0
    $end = 'notEvaluated'
    for ($i = 0; $i -lt $items.Count; $i++) {
        $item = $items[$i]
        if ($item -isnot [Collections.IDictionary] -or !(Test-ReportId $item.id) -or !$seen.Add($item.id) -or
            $item.state -isnot [string] -or $item.state -cnotin 'met', 'mismatch', 'unknown', 'notEvaluated' -or
            ($i -gt $met -and $item.state -cne 'notEvaluated')) {
            throw 'Invalid or out-of-order checks.'
        }
        if ($item.state -ceq 'met') { $met++ }
        elseif ($i -eq $met) { $end = $item.state }
    }
    $reason = $Attempt.reason
    $valid = switch -CaseSensitive ($Attempt.status) {
        'passed' { $reason -ceq 'satisfied' -and $met -eq $items.Count }
        'failed' { $reason -ceq 'mismatch' -and $met -eq $items.Count - 1 -and $end -ceq 'mismatch' }
        'inconclusive' {
            switch -CaseSensitive ($reason) {
                'initial_state' { $met -eq 0 -and $end -cin 'unknown', 'mismatch' }
                'blocked' { $met -gt 0 -and $met -lt $items.Count - 1 -and $end -ceq 'mismatch' }
                'unknown' { $met -gt 0 -and $end -ceq 'unknown' }
                'scenario_timeout' { $met -lt $items.Count -and $end -ceq 'notEvaluated' }
                default { $false }
            }
        }
        'cancelled' { $reason -ceq 'cancelled' }
        'notRun' { $met -eq 0 -and $end -ceq 'notEvaluated' -and ($reason -ceq 'cancelled' -or (Test-ErrorCode $reason)) }
        'error' { Test-ErrorCode $reason }
        default { $false }
    }
    if (!$valid) { throw 'The ordered checks and reason do not support the verdict.' }
}

function Assert-UniqueFields([Text.Json.JsonElement] $Element) {
    if ($Element.ValueKind -eq 'Object') {
        $fields = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($property in $Element.EnumerateObject()) {
            if (!$fields.Add($property.Name)) { throw 'Duplicate field.' }
            if ($property.Value.ValueKind -in 'Object', 'Array') { Assert-UniqueFields $property.Value }
        }
    } elseif ($Element.ValueKind -eq 'Array') {
        foreach ($item in $Element.EnumerateArray()) {
            if ($item.ValueKind -in 'Object', 'Array') { Assert-UniqueFields $item }
        }
    }
}

$path = (Resolve-Path -LiteralPath $Report).ProviderPath
try {
    $bytes = [IO.File]::ReadAllBytes($path)
    $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
    $options = [Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 24
    $checksDuplicates = $null -ne $options.PSObject.Properties['AllowDuplicateProperties']
    if ($checksDuplicates) { $options.AllowDuplicateProperties = $false }
    $document = [Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($bytes), $options)
    try { if (!$checksDuplicates) { Assert-UniqueFields $document.RootElement } }
    finally { $document.Dispose() }
    $run = $text | ConvertFrom-Json -AsHashtable -NoEnumerate
} catch { throw 'Expected valid UTF-8 JSON with unique field names in results.json.' }
$runId = [guid]::Empty
if ($run -isnot [Collections.IDictionary] -or $run.schemaVersion -isnot [long] -or $run.schemaVersion -ne 1 -or
    $run.mode -isnot [string] -or $run.mode -cne 'stateless' -or $run.project -isnot [string] -or !$run.project -or
    $run.runId -isnot [string] -or $run.runId.Length -ne 36 -or
    ![guid]::TryParseExact($run.runId, 'D', [ref]$runId) -or $runId -eq [guid]::Empty -or
    $run.complete -isnot [bool] -or !$run.complete -or $run.interrupted -isnot [bool] -or
    $run.exitCode -isnot [long] -or $run.exitCode -ne $ExitCode -or $run.suiteErrors -isnot [array] -or
    $run.attempts -isnot [array] -or $run.attempts.Count -notin 1..100) {
    throw 'The CLI and results.json disagree or the run is incomplete.'
}
if ($null -ne $run['retryFrom']) {
    $sourceId = [guid]::Empty
    if ($run.retryFrom -isnot [string] -or $run.retryFrom.Length -ne 36 -or
        ![guid]::TryParseExact($run.retryFrom, 'D', [ref]$sourceId) -or
        $sourceId -eq [guid]::Empty -or $sourceId -eq $runId) {
        throw 'Invalid retry source in results.json.'
    }
}
foreach ($reason in $run.suiteErrors) {
    if (!(Test-ErrorCode $reason)) { throw 'Invalid suite error.' }
}

$counts = @{ passed = 0; failed = 0; inconclusive = 0; cancelled = 0; error = 0; notRun = 0; running = 0 }
$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$trials = [Collections.Generic.HashSet[guid]]::new([guid[]]@($runId, [guid]::Empty))
$firstVerdicts = [ordered]@{}
$mixed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($attempt in $run.attempts) {
    $trialId = [guid]::Empty
    if ($attempt -isnot [Collections.IDictionary] -or $attempt.status -isnot [string] -or
        $attempt.trialId -isnot [string] -or $attempt.trialId.Length -ne 36 -or
        ![guid]::TryParseExact($attempt.trialId, 'D', [ref]$trialId) -or !$trials.Add($trialId) -or
        $attempt.status -cnotin $counts.Keys -or $attempt.status -ceq 'running' -or
        $attempt.number -isnot [long] -or $attempt.number -notin 1..100 -or
        !(Test-ReportId $attempt.caseId) -or
        $attempt.reason -isnot [string] -or [string]::IsNullOrWhiteSpace($attempt.reason) -or
        !$names.Add("$($attempt.caseId)#$($attempt.number)")) {
        throw 'Unexpected or unfinished attempt in results.json.'
    }
    $counts[$attempt.status]++
    Assert-Checks $attempt
    if ($attempt.status -cin 'passed', 'failed', 'inconclusive') {
        $id = $attempt.caseId
        if (!$firstVerdicts.Contains($id)) { $firstVerdicts[$id] = $attempt.status }
        elseif ($firstVerdicts[$id] -cne $attempt.status) { [void]$mixed.Add($id) }
    }
}
$summary = $run['inconsistentCases']
if ($summary -isnot [array] -or $summary.Count -ne $mixed.Count) {
    throw 'Unexpected number of inconsistent cases in results.json.'
}
$index = 0
foreach ($id in $firstVerdicts.psbase.Keys) {
    if (!$mixed.Contains($id)) { continue }
    if ($summary[$index] -isnot [string] -or !$id.Equals($summary[$index], [StringComparison]::Ordinal)) {
        throw 'The inconsistent cases in results.json do not match the game verdicts.'
    }
    $index++
}
$width = 0
while ($width -lt $run.attempts.Count -and $run.attempts[$width].number -eq 1) { $width++ }
if (!$width -or $run.attempts.Count % $width) {
    throw 'Expected complete passes in results.json.'
}
for ($i = $width; $i -lt $run.attempts.Count; $i++) {
    $attempt = $run.attempts[$i]
    $start = $run.attempts[$i % $width]
    if ($attempt.caseId -cne $start.caseId -or $attempt.number -ne 1 + [Math]::Floor($i / $width) -or
        ($attempt.items.id -join '/') -cne ($start.items.id -join '/')) {
        throw 'Expected the same ordered cases and checks on every pass.'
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
