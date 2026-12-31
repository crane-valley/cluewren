#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
[xml] $solution = Get-Content -Raw -LiteralPath (Join-Path $root 'Cluewren.slnx')
$paths = @($solution.SelectNodes('//Project') | ForEach-Object { (Join-Path $root $_.Path).Replace('\', '/') })
$check = Join-Path $PSScriptRoot 'check-packages.ps1'

function dotnet {
    Set-Variable -Scope 1 -Name LASTEXITCODE -Value $exitCode
    $json
}

function Test-Audit([string] $Name, [scriptblock] $Edit, [string] $Expected = '') {
    $exitCode = 0
    $audit = @{
        version = 1
        parameters = '--vulnerable --include-transitive'
        sources = @('https://api.nuget.org/v3/index.json')
        projects = @($paths | ForEach-Object { @{ path = $_ } })
    }
    $json = $null
    . $Edit
    if ($null -eq $json) { $json = ConvertTo-Json $audit -Depth 12 }
    try {
        & $check 6>$null | Out-Null
    } catch {
        if ($Expected -and $_.Exception.Message.Contains($Expected)) { return }
        throw "Unexpected result for $Name. $_"
    }
    if ($Expected) { throw "Accepted $Name" }
}

Test-Audit 'complete' {}
Test-Audit 'reordered' {
    [array]::Reverse($audit.projects)
    $audit.problems = @()
    $audit.projects[0].frameworks = @()
}
Test-Audit 'failed process with clean stdout' { $exitCode = 7 } 'exit code 7'
Test-Audit 'empty output' { $json = '' } 'JSON'
Test-Audit 'partial output' { $json = '{"version":1,' } 'JSON'
Test-Audit 'empty object' { $json = '{}' } 'report'
Test-Audit 'duplicate projects key' {
    $json = (ConvertTo-Json $audit -Depth 12 -Compress).Insert(1, '"projects":[],')
} 'duplicate'
Test-Audit 'wrong version' { $audit.version = 2 } 'report'
Test-Audit 'missing transitive scan' { $audit.parameters = '--vulnerable' } 'report'
Test-Audit 'wrong operation' { $audit.parameters = '--outdated --include-transitive' } 'report'
Test-Audit 'missing sources' { $audit.Remove('sources') } 'source'
Test-Audit 'no audit source' { $audit.sources = @() } 'source'
Test-Audit 'local cache only' { $audit.sources = @('C:/packages') } 'source'
Test-Audit 'incomplete lookup' { $audit.problems = @(@{ level = 'warning'; text = 'partial' }) } 'problem'
Test-Audit 'missing project data' { $audit.Remove('projects') } 'project'
Test-Audit 'no projects' { $audit.projects = @() } 'project'
Test-Audit 'omitted project' { $audit.projects = @($audit.projects | Select-Object -Skip 1) } 'project'
Test-Audit 'duplicate project' { $audit.projects[1].path = $paths[0] } 'project'
Test-Audit 'unknown project' { $audit.projects[0].path = Join-Path $root 'unknown.csproj' } 'project'
Test-Audit 'empty project' { $audit.projects[0] = @{} } 'project'
Test-Audit 'unexpected project framework' { $audit.projects[0].frameworks = @(@{}) } 'Review'
Test-Audit 'invalid frameworks' { $audit.projects[0].frameworks = $null } 'framework'
Test-Audit 'unknown result' { $audit.projects[0].error = 'skipped' } 'project'
foreach ($section in 'topLevelPackages', 'transitivePackages') {
    Test-Audit $section {
        $audit.projects[0].frameworks = @(@{
            framework = 'net10.0'
            $section = @(@{
                id = 'Example.Library'
                resolvedVersion = '1.2.3'
                vulnerabilities = @(@{ severity = 'High'; advisoryurl = 'https://example.invalid/advisory' })
            })
        })
    } 'Example.Library'
}
Write-Host 'Package audit checks passed.'
