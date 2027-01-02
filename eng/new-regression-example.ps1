#Requires -Version 7.3
# Keep the script non-advanced so pwsh -File honors exit from finally on Ctrl+C.
param(
    [string] $Project,
    [string] $Unity = $env:CLUEWREN_UNITY,
    [string] $Plugin = (Join-Path $PSScriptRoot '../plugin/unity/com.cranevalley.cluewren'),
    [switch] $WithBug
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$interrupted = $true
$session = $null
try {
    if ($args.Count -or [string]::IsNullOrWhiteSpace($Project)) {
        throw 'Specify -Project and check the script arguments.'
    }
    if (!$IsWindows -or [Environment]::OSVersion.Version.Build -lt 22000 -or
        [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
        throw 'Use a dedicated Windows 11 x64 runner.'
    }
    if ([string]::IsNullOrWhiteSpace($Unity)) { throw 'Specify -Unity or set CLUEWREN_UNITY.' }
    if (Test-Path -LiteralPath $Unity -PathType Container) { $Unity = Join-Path $Unity 'Editor/Unity.exe' }
    $editor = (Resolve-Path -LiteralPath $Unity).Path
    if ((Get-Item -LiteralPath $editor).VersionInfo.FileMajorPart -ne 6000) { throw 'Use a supported Unity 6 editor.' }
    $pluginRoot = (Resolve-Path -LiteralPath $Plugin).Path
    if (!(Test-Path -LiteralPath (Join-Path $pluginRoot 'package.json') -PathType Leaf)) {
        throw 'Supply the extracted com.cranevalley.cluewren package folder.'
    }
    $Project = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Project)
    if (Test-Path -LiteralPath $Project) {
        throw "$Project exists. Choose a new project folder, or delete this one if an earlier preparation failed (see create-example.log in it)."
    }
    & (Join-Path $PSScriptRoot 'assert-regression-path.ps1') $Project ('.cluewren\runs\' + 'x' * 36 + '\' + 'x' * 32 + '.tmp')
    $source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../examples/UnityRegression')).Path
    $parent = Split-Path -Parent $Project
    if (!(Test-Path -LiteralPath $parent -PathType Container)) { throw 'Create a local parent folder first.' }
    if ($Project.StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a project folder outside the example.'
    }
    [void](New-Item -ItemType Directory -Path $Project)
    foreach ($part in 'Assets', '.gitattributes') {
        Copy-Item -LiteralPath (Join-Path $source $part) -Destination (Join-Path $Project $part) -Recurse
    }
    if ($WithBug) {
        $rules = Join-Path $Project 'Assets/GameRules.cs'
        $body = [IO.File]::ReadAllText($rules)
        if (!$body.Contains('const bool ExitBug = false;')) { throw 'The sample does not have the expected rule.' }
        [IO.File]::WriteAllText($rules, $body.Replace('const bool ExitBug = false;', 'const bool ExitBug = true;'))
    }
    & (Join-Path $PSScriptRoot 'new-unity-test-project.ps1') -Editor $editor -Project $Project -Plugin $pluginRoot -Regression
    $log = Join-Path $Project 'create-example.log'
    $info = [Diagnostics.ProcessStartInfo]::new($editor)
    $info.WorkingDirectory = $Project
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($argument in '-batchmode', '-nographics', '-projectPath', $Project,
        '-executeMethod', 'DoorExample.Editor.CreateExample.Scenes', '-quit', '-logFile', $log) {
        $info.ArgumentList.Add($argument)
    }
    $session = [Diagnostics.Process]::new()
    $session.StartInfo = $info
    try {
        if (!$session.Start()) { throw 'Cannot start the example editor.' }
    }
    catch {
        $session.Dispose()
        $session = $null
        throw
    }
    $limit = [Environment]::TickCount64 + 900000
    while (!$session.WaitForExit(250)) {
        if ([Environment]::TickCount64 -ge $limit) { throw "The example import timed out. See $log." }
    }
    if ($session.ExitCode -ne 0) { throw "Unity could not prepare the example. See $log." }
    foreach ($asset in 'Chest.unity', 'Other.unity', 'ChestTuning.asset') {
        if (!(Test-Path -LiteralPath (Join-Path $Project "Assets/$asset") -PathType Leaf)) {
            throw "Missing $asset. See $log."
        }
    }
    # An interrupted import must not leave a runnable suite in an incomplete project.
    Copy-Item -LiteralPath (Join-Path $source 'CluewrenTests') -Destination (Join-Path $Project 'CluewrenTests') -Recurse
    $interrupted = $false
}
catch {
    $interrupted = $false
    throw
}
finally {
    try {
        if ($null -ne $session -and $null -ne $session.Id -and !$session.HasExited) {
            $session.Kill($true)
            if (!$session.WaitForExit(10000)) { throw 'Cannot confirm example editor shutdown.' }
        }
    }
    finally {
        if ($null -ne $session) { $session.Dispose() }
        if ($interrupted) { exit 2 }
    }
}
Write-Output "Prepared $Project"
