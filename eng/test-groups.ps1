#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory, ParameterSetName = 'Check')] [switch] $Check,
    [Parameter(Mandatory, ParameterSetName = 'Run')] [string] $Part,
    [Parameter(Mandatory, ParameterSetName = 'Run')] [int] $Index,
    [Parameter(Mandatory, ParameterSetName = 'Run')] [int] $Total
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'tests/Cluewren.Tests'
$groups = [ordered]@{
    runtime = @('--category', 'runtime')
    sandbox = @('--category', 'sandbox')
    others = @('--exclude-category', 'runtime', '--exclude-category', 'sandbox')
}

function Get-TestIds([string] $Name, [string[]] $Filters) {
    # The .NET 10 SDK prints text for dotnet test --list-tests json. The test app emits JSON directly.
    $assembly = Join-Path $project 'bin/Release/net10.0/Cluewren.Tests.dll'
    $json = dotnet $assembly --list-tests json @Filters
    if ($LASTEXITCODE -ne 0) { throw "Test discovery failed for $Name (exit $LASTEXITCODE)." }
    $list = ConvertFrom-Json -InputObject ($json -join "`n") -AsHashtable -NoEnumerate
    if ($list.schemaVersion -ne 1 -or $list.tests -isnot [array] -or -not $list.tests.Count) {
        throw "Expected a nonempty test list for $Name."
    }
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($test in $list.tests) {
        if ($test.uid -isnot [string] -or [string]::IsNullOrWhiteSpace($test.uid) -or -not $ids.Add($test.uid)) {
            throw "Missing or duplicate test ID in $Name."
        }
    }
    Write-Host "Discovered $($ids.Count) tests for $Name."
    return ,$ids
}

if ($Check) {
    $remaining = Get-TestIds 'all' @()
    foreach ($name in $groups.Keys) {
        $ids = Get-TestIds $name $groups[$name]
        foreach ($id in $ids) {
            if (-not $remaining.Remove($id)) { throw "Overlapping or unknown test in ${name}: $id" }
        }
    }
    if ($remaining.Count) { throw "Missing $($remaining.Count) tests from CI, including $($remaining | Select-Object -First 1)." }
    return
}

if ($Total -ne $groups.Count -or $Index -lt 0 -or $Index -ge $Total -or $Part -cne @($groups.Keys)[$Index]) {
    throw 'The CI test matrix must list each group once in declaration order.'
}
$filters = $groups[$Part]
$expected = (Get-TestIds $Part $filters).Count
dotnet test --project $project -c Release --no-build @filters --minimum-expected-tests $expected
if ($LASTEXITCODE -ne 0) { throw "Test group $Part failed (exit $LASTEXITCODE)." }
