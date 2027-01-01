#Requires -Version 7.3
[CmdletBinding()]
param(
    [string] $Godot = $env:CLUEWREN_GODOT,
    [string] $Unity = $env:CLUEWREN_UNITY,
    [string] $Unreal = $env:CLUEWREN_UNREAL,
    [ValidateSet('Godot', 'Unity', 'Unreal')] [string[]] $Engine = @('Godot', 'Unity', 'Unreal'),
    [string] $WorkDirectory = (Join-Path $env:TEMP 'cluewren-plugin-tests'),
    [ValidateRange(1, 1440)] [int] $TimeoutMinutes = 60,
    [switch] $AllowSkip,
    # Unreal only: its tests that need a game Slate paints (Cluewren.Rendered), in an editor that renders, instead of the
    # others under -nullrhi. Its windows open on this desktop.
    [switch] $Rendered,
    # Godot and Unity: the game in a window that renders, Godot without --headless and the Unity editor without
    # -batchmode, so its Game view is drawn. Their windows open on this desktop.
    [switch] $Windowed
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$utf8 = [System.Text.UTF8Encoding]::new($false)

function Copy-Source([string] $folder, [string] $destination, [string[]] $skip = @()) {
    $files = & (Join-Path $PSScriptRoot 'get-plugin-files.ps1') -Folder $folder -Excluded $skip
    foreach ($file in $files) {
        $to = Join-Path $destination $file.Name
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $to) | Out-Null
        Copy-Item -LiteralPath $file.Source -Destination $to
    }
}

function Write-Text([string] $path, [string] $text) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [System.IO.File]::WriteAllText($path, $text, $utf8)
}

function Invoke-Tool([string] $file, [string] $arguments, [switch] $Quiet, [string] $In = '') {
    $info = [System.Diagnostics.ProcessStartInfo]::new($file, $arguments)
    $info.WorkingDirectory = $In
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $Quiet.IsPresent
    $info.RedirectStandardError = $Quiet.IsPresent
    $process = [System.Diagnostics.Process]::Start($info)
    try {
        if ($Quiet) {
            # Read and dropped: a redirected pipe nobody reads stops the tool once it fills.
            $process.BeginOutputReadLine()
            $process.BeginErrorReadLine()
        }
        if (-not $process.WaitForExit([timespan]::FromMinutes($TimeoutMinutes))) {
            $process.Kill($true)
            throw "$(Split-Path -Leaf $file) was still running after $TimeoutMinutes minutes and was stopped"
        }
        $process.ExitCode
    }
    finally {
        $process.Dispose()
    }
}

function New-Result([int] $passed, [int] $failed, [string[]] $problems, [string[]] $files) {
    [pscustomobject] @{
        Status   = if ($problems.Count -eq 0 -and $failed -eq 0 -and $passed -gt 0) { 'PASSED' } else { 'FAILED' }
        Passed   = $passed
        Failed   = $failed
        Problems = @($problems)
        Files    = @($files)
    }
}

function Invoke-GodotTest([string] $test, [string] $game, [string] $log, [string] $options = '') {
    $display = if ($Windowed) { '' } else { '--headless ' }
    $code = Invoke-Tool $Godot "$display$game --log-file `"$log`" -s res://tests/$test$options" -In (Split-Path -Parent $log)
    $lines = if (Test-Path -LiteralPath $log -PathType Leaf) { @(Get-Content -LiteralPath $log) } else { @() }
    $problems = [System.Collections.Generic.List[string]]::new()
    if ($code -ne 0) {
        $problems.Add("${test}: exit code $code")
    }
    # A script error stops only the check it is in, and rc_test.gd still exits 0, so it must be counted here.
    $errors = @($lines | Where-Object { $_ -match '^(SCRIPT |USER )?ERROR:' })
    if ($errors.Count -gt 0) {
        $problems.Add("${test}: $($errors.Count) error lines")
    }
    $summary = @($lines | Where-Object { $_ -match '^\d+ passed, \d+ failed$' })
    $passed = 0
    $failed = 0
    if ($summary.Count -eq 1 -and $summary[0] -match '^(\d+) passed, (\d+) failed$') {
        $passed = [int] $Matches[1]
        $failed = [int] $Matches[2]
    }
    else {
        $problems.Add("${test}: $($summary.Count) summary lines, not 1")
    }
    New-Result $passed $failed $problems @($log)
}

function Test-Godot([string] $folder) {
    if (-not (Test-Path -LiteralPath $Godot -PathType Leaf)) {
        throw "no Godot executable at $Godot"
    }
    # A copy, so nothing a run writes lands in plugin/godot, which package.ps1 ships.
    $project = Join-Path $folder 'project'
    Copy-Source 'plugin/godot' $project
    $played = Invoke-GodotTest 'rc_test.gd' "--path `"$project`"" (Join-Path $folder 'godot.log')

    # The same project as an exported game: its pack alone, which needs no export templates.
    Write-Text (Join-Path $project 'levels/exported_level.tscn') "[gd_scene format=3 uid=`"uid://b3l1l1ljt1efo`"]`n`n[node name=`"Level`" type=`"Node`"]`n"
    Write-Text (Join-Path $project 'levels/exported_picture.svg') '<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"/>'
    Write-Text (Join-Path $project 'levels/exported_data.json') '{"from": "the pack"}'
    Copy-Item -LiteralPath (Join-Path $project 'addons/cluewren/lib/discovery.gd') -Destination (Join-Path $project 'tests/exported_copy.gd')
    Write-Text (Join-Path $project 'export_presets.cfg') @'
[preset.0]
name="Windows Desktop"
platform="Windows Desktop"
runnable=true
export_filter="all_resources"
include_filter="project.godot"
exclude_filter=""
script_export_mode=2
[preset.0.options]
binary_format/architecture="x86_64"
binary_format/embed_pck=false
'@
    $pack = Join-Path $folder 'exported.pck'
    $packLog = Join-Path $folder 'export.log'
    $code = Invoke-Tool $Godot "--headless --path `"$project`" --log-file `"$packLog`" --export-pack `"Windows Desktop`" `"$pack`"" -Quiet
    $exported = if ($code -eq 0 -and (Test-Path -LiteralPath $pack -PathType Leaf)) {
        Invoke-GodotTest 'exported_test.gd' "--main-pack `"$pack`"" (Join-Path $folder 'exported.log') (
            " -- --cluewren-connect `"--cluewren-project=$project`"")
    }
    else {
        New-Result 0 0 @("the export failed with exit code $code") @()
    }
    New-Result ($played.Passed + $exported.Passed) ($played.Failed + $exported.Failed) `
        @($played.Problems + $exported.Problems) @($played.Files + $packLog + $exported.Files)
}

function Test-Unity([string] $folder) {
    $editor = if (Test-Path -LiteralPath $Unity -PathType Container) { Join-Path $Unity 'Editor/Unity.exe' } else { $Unity }
    if (-not (Test-Path -LiteralPath $editor -PathType Leaf)) {
        throw "no Unity editor at $Unity"
    }
    $project = Join-Path $folder 'project'
    $settings = Join-Path $project 'ProjectSettings/ProjectSettings.asset'
    $plugin = Join-Path $project 'LocalPackages/com.cranevalley.cluewren'
    Copy-Source 'plugin/unity/com.cranevalley.cluewren' $plugin
    & (Join-Path $PSScriptRoot 'new-unity-test-project.ps1') -Editor $editor -Project $project -Plugin $plugin
    $results = Join-Path $folder 'results.xml'
    $log = Join-Path $folder 'editor.log'
    $batch = if ($Windowed) { '' } else { '-batchmode ' }
    $code = Invoke-Tool $editor ("$batch-projectPath `"$project`" -runTests -testPlatform EditMode " +
        "-assemblyNames Cluewren.Tests -testResults `"$results`" -logFile `"$log`"")
    $problems = [System.Collections.Generic.List[string]]::new()
    if ($code -ne 0) {
        $problems.Add("exit code $code")
    }
    if (-not (Select-String -LiteralPath $settings -Pattern '^\s*activeInputHandler: 2\s*$' -Quiet)) {
        $problems.Add("$settings no longer has activeInputHandler: 2")
    }
    $passed = 0
    $failed = 0
    if (Test-Path -LiteralPath $results -PathType Leaf) {
        [xml] $xml = Get-Content -LiteralPath $results -Raw
        $run = $xml.SelectSingleNode('/test-run')
        $passed = [int] $run.GetAttribute('passed')
        $failed = [int] $run.GetAttribute('failed')
        foreach ($case in $xml.SelectNodes('//test-case[@result="Failed"]')) {
            Write-Host "FAIL $($case.GetAttribute('fullname'))"
        }
    }
    else {
        $problems.Add('no results file')
    }
    New-Result $passed $failed $problems @($results, $log)
}

function Test-Unreal([string] $folder) {
    $build = Join-Path $Unreal 'Engine/Build/BatchFiles/Build.bat'
    $editor = Join-Path $Unreal 'Engine/Binaries/Win64/UnrealEditor-Cmd.exe'
    foreach ($file in $build, $editor) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
            throw "no ${file}: give the engine's root folder, the one that holds Engine"
        }
    }
    $project = Join-Path $folder 'project'
    Copy-Source 'plugin/unreal/Cluewren' (Join-Path $project 'Plugins/Cluewren') @('Binaries', 'Intermediate')
    $uproject = Join-Path $project 'CluewrenTests.uproject'
    Write-Text $uproject (@{
            FileVersion       = 3
            EngineAssociation = ''
            Modules           = @(@{ Name = 'CluewrenTests'; Type = 'Runtime'; LoadingPhase = 'Default' })
            # OpenColorIO: Cluewren.Rc.Refusals asks about its file setter, and before 5.9 no default plugin brings it in.
            Plugins           = @(@{ Name = 'Cluewren'; Enabled = $true }, @{ Name = 'OpenColorIO'; Enabled = $true })
        } | ConvertTo-Json -Depth 4)
    Write-Text (Join-Path $project 'Source/CluewrenTestsEditor.Target.cs') @'
using UnrealBuildTool;

public class CluewrenTestsEditorTarget : TargetRules
{
	public CluewrenTestsEditorTarget(TargetInfo Target) : base(Target)
	{
		Type = TargetType.Editor;
		DefaultBuildSettings = BuildSettingsVersion.Latest;
		IncludeOrderVersion = EngineIncludeOrderVersion.Latest;
		ExtraModuleNames.Add("CluewrenTests");
	}
}
'@
    Write-Text (Join-Path $project 'Source/CluewrenTests/CluewrenTests.Build.cs') @'
using UnrealBuildTool;

public class CluewrenTests : ModuleRules
{
	public CluewrenTests(ReadOnlyTargetRules Target) : base(Target)
	{
		PublicDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "InputCore", "Slate", "SlateCore", "UMG" });
	}
}
'@
    Write-Text (Join-Path $project 'Source/CluewrenTests/CluewrenTests.cpp') @'
#include "Modules/ModuleManager.h"

IMPLEMENT_PRIMARY_GAME_MODULE(FDefaultGameModuleImpl, CluewrenTests, "CluewrenTests");
'@
    # Only there: Cluewren.Rc.Refusals counts on a project without functions of its own.
    if ($Rendered) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root 'eng/unreal') -File) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $project 'Source/CluewrenTests')
        }
    }
    $buildLog = Join-Path $folder 'build.log'
    $code = Invoke-Tool $build "CluewrenTestsEditor Win64 Development -Project=`"$uproject`" -WaitMutex -Log=`"$buildLog`""
    if ($code -ne 0) {
        $problems = @("the build failed with exit code $code")
        if ((Test-Path -LiteralPath $buildLog -PathType Leaf) -and
            (Select-String -LiteralPath $buildLog -Pattern 'longer than 260 characters' -SimpleMatch -Quiet)) {
            $problems += "its paths are too long: give a shorter -WorkDirectory than $WorkDirectory"
        }
        return New-Result 0 0 $problems @($buildLog)
    }
    $report = Join-Path $folder 'report'
    $log = Join-Path $folder 'editor.log'
    # Unreal's -Key="value" form, which is why Invoke-Tool takes the command line as one string.
    $tests, $rhi = if ($Rendered) { 'Cluewren.Rendered', '' } else { 'Cluewren', ' -nullrhi' }
    $code = Invoke-Tool $editor ("`"$uproject`" -ExecCmds=`"Automation RunTests $tests;Quit`" " +
        "-TestExit=`"Automation Test Queue Empty`" -ReportExportPath=`"$report`" -abslog=`"$log`" " +
        "-unattended$rhi -nosplash -nosound -nop4") -Quiet
    $problems = [System.Collections.Generic.List[string]]::new()
    if ($code -ne 0) {
        $problems.Add("exit code $code")
    }
    $passed = 0
    $failed = 0
    $index = Join-Path $report 'index.json'
    if (Test-Path -LiteralPath $index -PathType Leaf) {
        $json = Get-Content -LiteralPath $index -Raw | ConvertFrom-Json
        $passed = $json.succeeded + $json.succeededWithWarnings
        $failed = $json.failed + $json.notRun
        foreach ($test in @($json.tests | Where-Object { $_.state -ne 'Success' })) {
            Write-Host "FAIL $($test.fullTestPath) ($($test.state))"
        }
    }
    else {
        $problems.Add('no report')
    }
    New-Result $passed $failed $problems @($index, $log, $buildLog)
}

function Remove-PassedProject {
    param([string] $project)
    for ($delay = 100; ; $delay *= 2) {
        try {
            Remove-Item -LiteralPath $project -Recurse -Force
            return
        }
        catch {
            # Unity's asset workers can still hold their logs open after the editor exits.
            if ($IsWindows -and $_.Exception -is [IO.IOException] -and
                ($_.Exception.HResult -band 0xffff) -eq 32 -and $delay -le 1600) {
                Start-Sleep -Milliseconds $delay
                continue
            }
            Write-Warning "could not remove ${project}: $($_.Exception.Message)"
            return
        }
    }
}

$work = [System.IO.Path]::GetFullPath($WorkDirectory)
if (($work + '\').StartsWith($root.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "$work is inside the repository: give a -WorkDirectory outside $root"
}
$run = Join-Path $work (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
New-Item -ItemType Directory -Path $run | Out-Null

$paths = @{ Godot = $Godot; Unity = $Unity; Unreal = $Unreal }
$tests = @{ Godot = ${function:Test-Godot}; Unity = ${function:Test-Unity}; Unreal = ${function:Test-Unreal} }
$hints = @{ Godot = '-Godot or CLUEWREN_GODOT'; Unity = '-Unity or CLUEWREN_UNITY'; Unreal = '-Unreal or CLUEWREN_UNREAL' }
$lines = foreach ($name in 'Godot', 'Unity', 'Unreal') {
    if ($Engine -notcontains $name) {
        continue
    }
    if ([string]::IsNullOrWhiteSpace($paths[$name])) {
        [pscustomobject] @{ Status = 'SKIPPED'; Line = "${name}: SKIPPED, no path given ($($hints[$name]))" }
        continue
    }
    $folder = Join-Path $run $name.ToLowerInvariant()
    New-Item -ItemType Directory -Path $folder | Out-Null
    Write-Host "${name}: running in $folder"
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $result = & $tests[$name] $folder
    }
    catch {
        $result = New-Result 0 0 @($_.Exception.Message) @()
    }
    $took = $clock.Elapsed.ToString('hh\:mm\:ss')
    # An Unreal project weighs gigabytes once built; one that failed is kept to look into.
    $project = Join-Path $folder 'project'
    if ($result.Status -eq 'PASSED' -and (Test-Path -LiteralPath $project)) {
        Remove-PassedProject $project
    }
    $files = @($result.Files | Where-Object { Test-Path -LiteralPath $_ })
    $line = "${name}: $($result.Status), $($result.Passed) passed, $($result.Failed) failed, in $took"
    if ($result.Problems.Count -gt 0) {
        $line += "; $($result.Problems -join '; ')"
    }
    $line += "; files: $(if ($files.Count -gt 0) { $files -join ', ' } else { $folder })"
    [pscustomobject] @{ Status = $result.Status; Line = $line }
}

Write-Host ''
foreach ($line in $lines) {
    Write-Host $line.Line
}
$failed = @($lines | Where-Object { $_.Status -eq 'FAILED' }).Count
$skipped = @($lines | Where-Object { $_.Status -eq 'SKIPPED' }).Count
if ($failed -gt 0 -or ($skipped -gt 0 -and -not $AllowSkip)) {
    Write-Host "$failed failed, $skipped skipped$(if ($skipped -gt 0 -and -not $AllowSkip) { ' (pass -AllowSkip to accept skips)' })"
    exit 1
}
