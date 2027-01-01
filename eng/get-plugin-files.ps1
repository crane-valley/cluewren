#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [string[]] $Excluded = @(),
    [switch] $RejectExcluded
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$encoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $listed = (git -C $root ls-files -z --stage --cached --others --exclude-standard -- $Folder) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "Git could not list $Folder (exit code $LASTEXITCODE)" }
} finally {
    [Console]::OutputEncoding = $encoding
}

$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($entry in $listed.Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)) {
    # Git prefixes index entries with mode, object and stage. Untracked paths have no prefix.
    $file = $entry
    if ($entry.Contains("`t")) {
        if ($entry -cnotmatch '^100(?:644|755) [0-9a-f]+ 0\t(.+)$') {
            throw "Unexpected plugin index entry: $entry"
        }
        $file = $Matches[1]
    }
    if (-not $file.StartsWith("$Folder/", [StringComparison]::Ordinal)) {
        throw "Git returned a path outside $Folder - $file"
    }
    $inside = $file.Substring($Folder.Length + 1)
    if ($Excluded.Count -and ($inside.Split('/') | Where-Object { $Excluded -contains $_ })) {
        if ($RejectExcluded) { throw "$file would be packaged: $Folder must hold source only" }
        continue
    }
    if (-not $names.Add($inside)) { throw "Plugin filename collision on Windows: $file" }
    $source = $root
    $parts = $file.Split('/')
    for ($i = 0; $i -lt $parts.Length - 1; $i++) {
        $source = [IO.Path]::Combine($source, $parts[$i])
        if ($directories.Add($source) -and ([IO.File]::GetAttributes($source) -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Linked plugin directory: $source"
        }
    }
    $source = [IO.Path]::Combine($source, $parts[-1])
    if (-not [IO.File]::Exists($source)) {
        throw "$file is missing. Stage intended deletions before testing or packaging."
    }
    if ([IO.File]::GetAttributes($source) -band [IO.FileAttributes]::ReparsePoint) {
        throw "Linked plugin file: $file"
    }
    [pscustomobject] @{ Name = $inside; Source = $source }
}
if ($names.Count -eq 0) { throw "no files under $Folder" }
