#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$check = Join-Path $PSScriptRoot 'get-plugin-files.ps1'
$folder = 'plugin/godot'
$project = "$folder/project.godot"
$test = "$folder/tests/rc_test.gd"
$tracked = "100644 $('a' * 40) 0`t"

function git {
    Set-Variable -Scope 1 -Name LASTEXITCODE -Value $exitCode
    $records -join [char] 0
}

function Test-Listing([string] $Name, [string[]] $Records, [string] $Expected, [int] $ExitCode = 0,
    [string[]] $Excluded = @(), [switch] $RejectExcluded) {
    try {
        $items = @(& $check -Folder $folder -Excluded $Excluded -RejectExcluded:$RejectExcluded)
    } catch {
        if ($Expected.StartsWith('!') -and $_.Exception.Message.Contains($Expected.Substring(1))) { return }
        throw "Unexpected result for $Name. $_"
    }
    if ($Expected.StartsWith('!')) { throw "Accepted $Name" }
    if (($items.Name -join ',') -cne $Expected) { throw "Wrong paths for $Name" }
    foreach ($item in $items) {
        $path = Join-Path (Split-Path -Parent $PSScriptRoot) $folder $item.Name
        if ($item.Source -cne $path) { throw "Wrong source for $Name" }
    }
}

Test-Listing 'local and tracked files' @($project, "$tracked$test") 'project.godot,tests/rc_test.gd'
Test-Listing 'no files' @() '!no files'
Test-Listing 'failed enumeration' @($project) '!exit code 7' -ExitCode 7
Test-Listing 'wrong root' @("plugin/godot2/project.godot") '!outside'
Test-Listing 'missing file' @($project, "${tracked}$folder/absent.gd") '!absent.gd'
Test-Listing 'case collision' @("$tracked$project", "$folder/PROJECT.godot") '!collision'
Test-Listing 'duplicate' @($project, $project) '!collision'
Test-Listing 'directory' @($project, "$folder/tests") '!tests'
Test-Listing 'unmerged index' @($project, "100644 $('a' * 40) 2`t$test") '!index entry'
Test-Listing 'link in index' @($project, "120000 $('a' * 40) 0`t$test") '!index entry'
Test-Listing 'skip build output for tests' @($project, $test) 'project.godot' -Excluded 'tests'
Test-Listing 'no source after exclusion' @($test) '!no files' -Excluded 'tests'
Test-Listing 'reject build output for release' @($project, $test) '!would be packaged' -Excluded 'tests' -RejectExcluded

Write-Host 'Plugin source checks passed.'
