#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'Cluewren.slnx'

function Read-Fields([Text.Json.JsonElement] $Value, [string[]] $Names, [string] $Context) {
    if ($Value.ValueKind -ne 'Object') { throw "Invalid $Context object." }
    $fields = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($field in $Value.EnumerateObject()) {
        if ($field.Name -cnotin $Names -or $fields.ContainsKey($field.Name)) {
            throw "Unexpected or duplicate field in $Context."
        }
        $fields.Add($field.Name, $field.Value)
    }
    $fields
}

[xml] $manifest = Get-Content -Raw -LiteralPath $solution
$remaining = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($node in $manifest.SelectNodes('//Project')) {
    if (-not $remaining.Add([IO.Path]::GetFullPath($node.Path, $root))) { throw 'Duplicate solution project.' }
}
$count = $remaining.Count
if (-not $count) { throw 'No projects in solution.' }

$json = dotnet list $solution package --vulnerable --include-transitive --format json --output-version 1 --no-restore
if ($LASTEXITCODE -ne 0) {
    Write-Host ($json -join "`n")
    throw "NuGet audit failed with exit code $LASTEXITCODE."
}
try {
    $document = [Text.Json.JsonDocument]::Parse([string]($json -join "`n"))
} catch {
    throw 'NuGet audit returned invalid JSON.'
}
try {
    $report = Read-Fields $document.RootElement @('version', 'parameters', 'sources', 'projects', 'problems') 'report'
    if (-not $report.ContainsKey('version') -or -not $report.ContainsKey('parameters') -or
        $report.version.ValueKind -ne 'Number' -or $report.version.GetRawText() -cne '1' -or
        $report.parameters.ValueKind -ne 'String' -or $report.parameters.GetString() -cne '--vulnerable --include-transitive') {
        throw 'Expected a version 1 vulnerable package report including transitive packages.'
    }
    if ($report.ContainsKey('problems') -and
        ($report.problems.ValueKind -ne 'Array' -or $report.problems.GetArrayLength() -ne 0)) {
        throw 'NuGet reported problems checking packages. Check the audit sources and run dotnet list package again.'
    }
    if (-not $report.ContainsKey('sources') -or $report.sources.ValueKind -ne 'Array' -or
        'https://api.nuget.org/v3/index.json' -cnotin @($report.sources.EnumerateArray() | ForEach-Object { $_.GetString() })) {
        throw 'Expected nuget.org as an audit source.'
    }
    if (-not $report.ContainsKey('projects') -or $report.projects.ValueKind -ne 'Array') { throw 'Missing project list.' }
    foreach ($item in $report.projects.EnumerateArray()) {
        $project = Read-Fields $item @('path', 'frameworks') 'project'
        if (-not $project.ContainsKey('path') -or $project.path.ValueKind -ne 'String' -or
            -not [IO.Path]::IsPathFullyQualified($project.path.GetString()) -or
            -not $remaining.Remove([IO.Path]::GetFullPath($project.path.GetString()))) {
            throw 'Missing, duplicate or unexpected project in the NuGet report.'
        }
        if ($project.ContainsKey('frameworks')) {
            if ($project.frameworks.ValueKind -ne 'Array') { throw 'Invalid frameworks in the NuGet report.' }
            if ($project.frameworks.GetArrayLength() -gt 0) {
                $details = $project.frameworks.GetRawText() -replace '[\r\n]+', ' '
                throw "Review vulnerable packages in $($project.path.GetString()). $details"
            }
        }
    }
    if ($remaining.Count) { throw "NuGet omitted projects. $($remaining -join ', ')" }
    Write-Host "No known vulnerable packages reported for $count projects, including transitive dependencies."
} finally {
    $document.Dispose()
}
