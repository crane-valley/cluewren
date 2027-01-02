#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$read = Join-Path $PSScriptRoot 'read-plugin-report.ps1'

function Test-Report([string] $Engine, [string] $Text, [int] $Passed = 0, [int] $Failed = 0, [int] $Skipped = 0,
    [string] $Problem = '', [string] $ErrorText = '') {
    try {
        $result = & $read -Engine $Engine -Report $Text 6>$null
    } catch {
        if ($ErrorText -and $_.Exception.Message.Contains($ErrorText)) { return }
        throw "Unexpected error for $Engine. $_"
    }
    if ($ErrorText) { throw "Accepted $Engine report despite $ErrorText." }
    if ($result.Passed -ne $Passed -or $result.Failed -ne $Failed -or $result.Skipped -ne $Skipped -or
        ($result.Problems -join ', ') -cne $Problem) {
        throw "Unexpected $Engine counts or diagnostics: $($result | ConvertTo-Json -Compress)"
    }
}

Test-Report Godot '1444 passed, 0 failed' 1444
Test-Report Godot '0 passed, 0 failed' -Problem 'no completed tests'
Test-Report Godot '12 passed, 2 failed' 12 2
Test-Report Godot '' -ErrorText 'one summary'
Test-Report Godot "SCRIPT ERROR: stopped`r`n1 passed, 0 failed" 1 -Problem '1 error lines'
Test-Report Godot "1 passed, 0 failed`r`n2 passed, 0 failed" -ErrorText 'one summary'

$cargo = 'test result: ok. 34 passed; 0 failed; 1 ignored; 0 measured; 0 filtered out'
$played = 'Ended: status done at t=4.2s  status=done note="17 passed, 0 failed" evidence={}'
Test-Report Taktvale "$cargo`r`n$played" 51 0 1
Test-Report Taktvale "$cargo`n$($played.Replace('done', 'failed').Replace('17 passed, 0', '16 passed, 1'))" 50 1 1 `
    -Problem 'the played check ended as failed'
Test-Report Taktvale $cargo -ErrorText 'one played check'
Test-Report Taktvale "$cargo`n$($played -replace ' note=.*')" -ErrorText 'did not end'
Test-Report Taktvale $played -ErrorText 'one summary'

$unity = '<test-run result="Skipped:Ignored" total="2" passed="1" failed="0" skipped="1" inconclusive="0">' +
    '<test-suite><test-case id="1" fullname="A" result="Passed"/><test-case id="2" fullname="B" result="Skipped"/></test-suite></test-run>'
Test-Report Unity $unity 1 0 1
Test-Report Unity ($unity.Replace('total="2"', 'total="3"')) -ErrorText 'disagrees'
Test-Report Unity ($unity.Replace('id="2"', 'id="1"')) -ErrorText 'duplicate'
Test-Report Unity ($unity.Replace('Passed', 'Failed')) -ErrorText 'disagrees'
Test-Report Unity ($unity.Replace('Passed', 'Unknown')) -ErrorText 'Unknown'
Test-Report Unity ($unity.Replace('Skipped:Ignored', 'Failed')) 1 0 1 -Problem 'unexpected Unity run result'
Test-Report Unity ($unity.Replace('skipped="1"', 'skipped="0"').Replace('inconclusive="0"', 'inconclusive="1"').
    Replace('result="Skipped"', 'result="Inconclusive"')) 1 -Problem '1 inconclusive tests'

$unreal = '{"succeeded":0,"succeededWithWarnings":1,"failed":0,"notRun":0,"inProcess":0,"tests":[' +
    '{"fullTestPath":"A","state":"Success"},{"fullTestPath":"B","state":"Skipped"}]}'
Test-Report Unreal $unreal 1 0 1
Test-Report Unreal ($unreal.Replace('"B"', '"A"')) -ErrorText 'duplicate'
Test-Report Unreal ($unreal.Replace('"failed":0', '"failed":-1')) -ErrorText 'Invalid'
Test-Report Unreal ($unreal.Replace('Success', 'Fail')) -ErrorText 'disagree'
Test-Report Unreal ($unreal.Replace('"succeeded":0', '"succeeded":1')) -ErrorText 'disagree'
Test-Report Unreal ($unreal.Replace('Skipped', 'Other')) -ErrorText 'Unknown'
Test-Report Unreal ($unreal.Replace('"Skipped"', '[]')) -ErrorText 'Unknown'
Test-Report Unreal ($unreal.Replace('"Skipped"', '["Skipped"]')) -ErrorText 'Unknown'
Test-Report Unreal ($unreal.Replace('Skipped', 'InProcess').Replace('"inProcess":0', '"inProcess":1')) 1 -Problem '1 unfinished tests'
Test-Report Unreal ($unreal.Replace('Skipped', 'NotRun').Replace('"notRun":0', '"notRun":1')) 1 1
Test-Report Unreal ($unreal.Replace('Skipped', 'Fail').Replace('"failed":0', '"failed":1')) 1 1

Write-Host 'Plugin report checks passed.'
