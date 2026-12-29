#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Editor,
    [Parameter(Mandatory)][string] $Project,
    [Parameter(Mandatory)][string] $Plugin,
    [switch] $Regression
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Write-UnityTestFile([string] $path, [string] $text) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false))
}

$Editor = (Resolve-Path -LiteralPath $Editor).Path
$Plugin = (Resolve-Path -LiteralPath $Plugin).Path
$Project = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Project)
$version, $revision = (Get-Item -LiteralPath $Editor).VersionInfo.ProductVersion.Split('_', 2)
if (!$version -or !$revision) { throw 'Cannot determine the Unity version and revision.' }

foreach ($part in 'ProjectSettings', 'Packages', 'Library') {
    if (Test-Path -LiteralPath (Join-Path $Project $part)) { throw 'Use a fresh Unity project folder.' }
}
$builtIn = Join-Path (Split-Path -Parent $editor) 'Data/Resources/PackageManager/BuiltInPackages'
# Unity 6.7 ships Input System with the editor. Older editors fetch it from the registry.
$inputManifest = Join-Path $builtIn 'com.unity.inputsystem/package.json'
$inputVersion = if (Test-Path -LiteralPath $inputManifest -PathType Leaf) {
    (Get-Content -LiteralPath $inputManifest -Raw | ConvertFrom-Json).version
} else { '1.20.1' }
$dependencies = [ordered] @{
    'com.cranevalley.cluewren' = 'file:' + $Plugin.Replace('\', '/')
    'com.unity.inputsystem'    = $inputVersion
}
# Resolve versions from the selected editor's built-in packages.
foreach ($name in 'com.unity.test-framework', 'com.unity.ugui') {
    $dependencies[$name] = (Get-Content -LiteralPath (Join-Path $builtIn "$name/package.json") -Raw | ConvertFrom-Json).version
}
foreach ($module in 'ai', 'animation', 'assetbundle', 'audio', 'director', 'imageconversion', 'imgui', 'jsonserialize',
    'particlesystem', 'physics', 'physics2d', 'screencapture', 'terrain', 'tilemap', 'ui', 'uielements', 'unitywebrequest',
    'unitywebrequestassetbundle', 'unitywebrequestaudio', 'unitywebrequesttexture', 'unitywebrequestwww', 'video') {
    $dependencies["com.unity.modules.$module"] = '1.0.0'
}
New-Item -ItemType Directory -Force -Path (Join-Path $project 'Assets') | Out-Null
# Without it, Unity takes the project for a new one and adds its default packages to the manifest.
Write-UnityTestFile (Join-Path $project 'ProjectSettings/ProjectVersion.txt') (
    "m_EditorVersion: $version`nm_EditorVersionWithRevision: $version ($revision)`n")
# A new project has the Input Manager alone, which leaves ENABLE_INPUT_SYSTEM undefined and the package's Input
# System code compiled out; 2 is both. Unity fills in the rest of the file on the first open.
$settings = Join-Path $project 'ProjectSettings/ProjectSettings.asset'
Write-UnityTestFile $settings "%YAML 1.1`n%TAG !u! tag:unity3d.com,2011:`n--- !u!129 &1`nPlayerSettings:`n  serializedVersion: 27`n  activeInputHandler: 2`n"
if ($Regression) {
    $name = 'CluewrenFixture' + [guid]::NewGuid().ToString('N')
    [IO.File]::AppendAllText($settings, "  companyName: CluewrenTests`n  productName: $name`n  runInBackground: 1`n")
}
$manifest = [ordered] @{ dependencies = $dependencies; testables = @('com.cranevalley.cluewren') }
Write-UnityTestFile (Join-Path $project 'Packages/manifest.json') ($manifest | ConvertTo-Json -Depth 4)
