#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [AllowEmptyCollection()] [AllowEmptyString()] [string[]] $Lines
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$wanted = "## [$Version] - YYYY-MM-DD"
$prefix = '^ {0,3}##[ \t]+\[' + [regex]::Escape($Version) + '\]'
$heading = $prefix + '[ \t]+-[ \t]+([0-9]{4}-[0-9]{2}-[0-9]{2})[ \t]*$'
$start = -1
$end = $Lines.Count
$closingFence = $null
for ($i = 0; $i -lt $Lines.Count; $i++) {
    $line = $Lines[$i]
    if ($closingFence) {
        if ($line -cmatch $closingFence) { $closingFence = $null }
        continue
    }
    if ($line -cmatch '^ {0,3}(`{3,}(?=[^`]*$)|~{3,})') {
        $fence = $Matches[1]
        $closingFence = '^ {0,3}' + $fence[0] + '{' + $fence.Length + ',}[ \t]*$'
        continue
    }

    # A release ends at the next heading or the version links at the foot of the changelog.
    if ($start -ge 0 -and $end -eq $Lines.Count -and
        ($line -cmatch '^ {0,3}#{1,2}(?:[ \t]|$)' -or
            $line -cmatch '^ {0,3}\[(?:Unreleased|[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?)\]:[ \t]')) {
        $end = $i
    }
    if ($line -cnotmatch $prefix) { continue }
    if ($start -ge 0) { throw "CHANGELOG.md has more than one heading for [$Version]" }
    if ($line -cnotmatch $heading) { throw "Expected '$wanted' in CHANGELOG.md" }
    $date = [datetime]::MinValue
    if (-not [datetime]::TryParseExact($Matches[1], 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref] $date)) {
        throw "Invalid release date in CHANGELOG.md: $line"
    }
    $start = $i
}
if ($start -lt 0) { throw "CHANGELOG.md has no '$wanted' heading for this release" }
if ($closingFence -and $end -eq $Lines.Count) { throw "Unclosed code fence in CHANGELOG.md for [$Version]" }
$body = (@($Lines | Select-Object -Skip ($start + 1) -First ($end - $start - 1)) -join "`n").Trim()
if ($body.Length -eq 0) { throw "CHANGELOG.md's '## [$Version]' section is empty" }
$body
