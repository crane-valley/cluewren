#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$select = Join-Path $PSScriptRoot 'select-release-notes.ps1'
$version = '1.2.3-rc.1'
$heading = "## [$version] - 2024-02-29"

function Test-Section([string] $Name, [string[]] $Lines, [string] $Expected = '', [string] $ErrorText = '') {
    try {
        $body = & $select -Version $version -Lines $Lines
    } catch {
        if ($ErrorText -and $_.Exception.Message.Contains($ErrorText)) { return }
        throw "Unexpected result for $Name. $_"
    }
    if ($ErrorText) { throw "Accepted $Name" }
    if ($body -cne $Expected) { throw "Wrong notes for $Name" }
}

Test-Section 'next release' @('## [Unreleased]', 'Next', $heading, '', 'Ready', '', '## [1.1.0] - 2023-05-12', 'Old') 'Ready'
Test-Section 'links' @($heading, 'Ready', '', '[1.2.3-rc.1]: https://example.test/') 'Ready'
Test-Section 'tab separator' @($heading, 'Ready', "##`tOther", 'Old') 'Ready'
Test-Section 'end of file' @($heading, '### Fixed', '', '- Done') "### Fixed`n`n- Done"
Test-Section 'example heading' @('````md', $heading, '```', 'Still fenced', '````', $heading, 'Ready') 'Ready'
$example = @('Before', '  ~~~sh', '## Example', '[1.2.3]: text', '  ~~~~', 'After')
Test-Section 'example inside notes' (@($heading) + $example) ($example -join "`n")
Test-Section 'ordinary reference' @($heading, '[guide]: https://example.test/', 'After') "[guide]: https://example.test/`nAfter"
Test-Section 'no adjacent match' @('## [1.2.3-rc.10] - 2024-02-28', 'Wrong') -ErrorText 'has no'
Test-Section 'unclosed example' @($heading, '```', '## [1.1.0] - 2023-05-12', 'Old') -ErrorText 'Unclosed'
Test-Section 'prerelease case' @($heading.Replace('rc', 'RC'), 'Wrong') -ErrorText 'has no'
Test-Section 'duplicate' @($heading, 'First', '## Other', "$heading ", 'Second') -ErrorText 'more than one'
Test-Section 'invalid date' @($heading.Replace('2024', '2025'), 'Wrong') -ErrorText 'Invalid release date'
Test-Section 'undated' @("## [$version]", 'Wrong') -ErrorText 'Expected'
Test-Section 'empty' @($heading, ' ', '## Other') -ErrorText 'empty'
Test-Section 'missing' @() -ErrorText 'has no'

[xml] $props = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$current = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
$output = [IO.Path]::GetTempFileName()
try {
    & (Join-Path $PSScriptRoot 'release-notes.ps1') -Version $current -OutputPath $output
    if ((Get-Item -LiteralPath $output).Length -eq 0) { throw "No notes written for $current" }
} finally {
    Remove-Item -LiteralPath $output -Force
}
Write-Host "Release notes checks passed for $current."
