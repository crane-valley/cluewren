#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Godot', 'Unity', 'Unreal', 'Taktvale')] [string] $Engine,
    [Parameter(Mandatory)] [AllowEmptyString()] [string] $Report
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$passed = 0
$failed = 0
$skipped = 0
$problems = [Collections.Generic.List[string]]::new()
$ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

function Add-Case($Id) {
    if ($Id -isnot [string] -or [string]::IsNullOrWhiteSpace($Id) -or -not $ids.Add($Id)) {
        throw 'Missing or duplicate test ID.'
    }
}

switch ($Engine) {
    'Godot' {
        $lines = $Report -split '\r?\n'
        # rc_test.gd can still exit 0 when a script error interrupts one check.
        $errors = @($lines -match '^(SCRIPT |USER )?ERROR:')
        if ($errors.Count) { $problems.Add("$($errors.Count) error lines") }
        $summary = @($lines -match '^\d+ passed, \d+ failed$')
        if ($summary.Count -ne 1) { throw "Expected one summary line, found $($summary.Count)." }
        if ($summary[0] -match '^(\d+) passed, (\d+) failed$') {
            $passed = [int] $Matches[1]
            $failed = [int] $Matches[2]
        }
    }
    'Taktvale' {
        $lines = $Report -split '\r?\n'
        $summary = @($lines -match '^test result: ')
        if ($summary.Count -ne 1) { throw "Expected one summary of cargo test, found $($summary.Count)." }
        if ($summary[0] -cnotmatch '^test result: \w+\. (\d+) passed; (\d+) failed; (\d+) ignored;') { throw 'Unknown summary of cargo test.' }
        $passed, $failed, $skipped = [int] $Matches[1], [int] $Matches[2], [int] $Matches[3]
        $played = @($lines -match '^Ended: ')
        if ($played.Count -ne 1) { throw "Expected one played check, found $($played.Count)." }
        if ($played[0] -cnotmatch '^Ended: status (\w+) at .* note="(\d+) passed, (\d+) failed"') { throw 'The played check did not end.' }
        if ($Matches[1] -cne 'done' -or [int] $Matches[2] -eq 0) { $problems.Add("the played check ended as $($Matches[1])") }
        $passed += [int] $Matches[2]
        $failed += [int] $Matches[3]
    }
    'Unity' {
        [xml] $xml = $Report
        $run = $xml.SelectSingleNode('/test-run')
        $inconclusive = 0
        foreach ($case in $run.SelectNodes('.//test-case')) {
            Add-Case $case.GetAttribute('id')
            switch -CaseSensitive ($case.GetAttribute('result')) {
                'Passed' { $passed++ }
                'Skipped' { $skipped++ }
                'Failed' { $failed++ }
                'Inconclusive' { $inconclusive++ }
                default { throw 'Unknown Unity test result.' }
            }
            if ($case.GetAttribute('result') -cin 'Failed', 'Inconclusive') {
                Write-Host "FAIL $($case.GetAttribute('fullname')) ($($case.GetAttribute('result')))"
            }
        }
        $counts = @{ total = $ids.Count; passed = $passed; failed = $failed; skipped = $skipped; inconclusive = $inconclusive }
        foreach ($field in $counts.Keys) {
            if ($run.GetAttribute($field) -cne [string] $counts[$field]) { throw "Unity $field count disagrees with test cases." }
        }
        if ($inconclusive) { $problems.Add("$inconclusive inconclusive tests") }
        if (-not $failed -and -not $inconclusive -and $run.GetAttribute('result') -cnotmatch '^(Passed|Skipped(:Ignored)?)$') {
            $problems.Add('unexpected Unity run result')
        }
    }
    'Unreal' {
        $json = ConvertFrom-Json -InputObject $Report -AsHashtable -NoEnumerate
        if ($json.tests -isnot [array]) { throw 'Expected an Unreal test list.' }
        foreach ($field in 'succeeded', 'succeededWithWarnings', 'failed', 'notRun', 'inProcess') {
            if ($json[$field] -isnot [long] -or $json[$field] -lt 0) { throw "Invalid Unreal $field count." }
        }
        $notRun = 0
        $inProcess = 0
        foreach ($test in $json.tests) {
            if ($test -isnot [Collections.IDictionary] -or $test.state -isnot [string]) {
                throw 'Unknown Unreal test state.'
            }
            Add-Case $test.fullTestPath
            switch -CaseSensitive ($test.state) {
                'Success' { $passed++ }
                'Skipped' { $skipped++ }
                'Fail' { $failed++ }
                'NotRun' { $notRun++ }
                'InProcess' { $inProcess++ }
                default { throw 'Unknown Unreal test state.' }
            }
            if ($test.state -cnotin 'Success', 'Skipped') { Write-Host "FAIL $($test.fullTestPath) ($($test.state))" }
        }
        if ($passed -ne ($json.succeeded + $json.succeededWithWarnings) -or $failed -ne $json.failed -or
            $notRun -ne $json.notRun -or $inProcess -ne $json.inProcess) {
            throw 'Unreal totals disagree with test cases.'
        }
        if ($inProcess) { $problems.Add("$inProcess unfinished tests") }
        $failed += $notRun
    }
}
if ($passed -eq 0 -and $failed -eq 0) { $problems.Add('no completed tests') }
[pscustomobject] @{ Passed = $passed; Failed = $failed; Skipped = $skipped; Problems = $problems.ToArray() }
