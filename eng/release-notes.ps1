#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$changelog = Join-Path (Split-Path -Parent $PSScriptRoot) 'CHANGELOG.md'
$wanted = "## [$Version] - YYYY-MM-DD"
if (-not (Test-Path -LiteralPath $changelog -PathType Leaf)) {
    throw "CHANGELOG.md is missing: the release notes are its '$wanted' section"
}
$lines = @(Get-Content -LiteralPath $changelog -Encoding utf8)
$body = & (Join-Path $PSScriptRoot 'select-release-notes.ps1') -Version $Version -Lines $lines
[System.IO.File]::WriteAllText($OutputPath, $body + "`n", [System.Text.UTF8Encoding]::new($false))
