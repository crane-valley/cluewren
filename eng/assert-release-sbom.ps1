#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [hashtable] $Sbom,
    [Parameter(Mandatory)] [hashtable] $Manifests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Sbom.bomFormat -isnot [string] -or $Sbom.bomFormat -cne 'CycloneDX' -or
    $Sbom.components -isnot [array] -or $Sbom.dependencies -isnot [array]) {
    throw 'Expected a CycloneDX inventory and dependency graph.'
}
$app = $Sbom.metadata.component
if ($app.type -isnot [string] -or $app.type -cne 'application' -or
    $app.name -cne 'cluewren' -or $app.version -cne $Version) {
    throw "Expected the application cluewren $Version in the SBOM."
}

$components = [hashtable]::new([StringComparer]::Ordinal)
$refs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($item in @($app) + $Sbom.components) {
    $id = "$($item.name)/$($item.version)"
    $ref = $item['bom-ref']
    if ($item.name -isnot [string] -or $item.version -isnot [string] -or
        -not $item.name -or -not $item.version -or $ref -isnot [string] -or
        -not $ref -or -not $refs.Add($ref) -or $components.ContainsKey($id)) {
        throw "Invalid or duplicate SBOM component or reference for $id."
    }
    $components[$id] = $item
}

$edges = [hashtable]::new([StringComparer]::Ordinal)
foreach ($node in $Sbom.dependencies) {
    if ($node.ref -isnot [string] -or -not $refs.Contains($node.ref) -or
        $edges.ContainsKey($node.ref) -or $node.dependsOn -isnot [array]) {
        throw "Unknown or duplicate SBOM dependency entry for $($node.ref)."
    }
    foreach ($next in $node.dependsOn) {
        if ($next -isnot [string] -or -not $refs.Contains($next)) { throw "Unknown SBOM reference $next." }
    }
    $edges[$node.ref] = $node.dependsOn
}
$reachable = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$pending = [Collections.Generic.Stack[string]]::new()
$pending.Push($app['bom-ref'])
while ($pending.Count) {
    $ref = $pending.Pop()
    if ($reachable.Add($ref)) {
        foreach ($next in $edges[$ref]) { $pending.Push($next) }
    }
}

foreach ($name in 'cluewren', 'Cluewren.Child', 'Cluewren.TestChild') {
    if (-not $Manifests.ContainsKey($name)) { throw "Missing $name.deps.json." }
}
foreach ($name in $Manifests.Keys) {
    $manifest = $Manifests[$name]
    $runtime = $manifest.runtimeTarget.name
    if ($runtime -isnot [string] -or $runtime -cnotlike '*/win-x64') {
        throw "Expected a win-x64 target in $name.deps.json."
    }
    $target = $manifest.targets[$runtime]
    if ($target -isnot [hashtable] -or -not $target.ContainsKey("$name/$Version")) {
        throw "Missing runtime target for $name/$Version."
    }
    foreach ($id in $target.Keys) {
        if (-not $manifest.libraries.ContainsKey($id)) { throw "Missing library $id in $name.deps.json." }
    }
    foreach ($id in $manifest.libraries.Keys) {
        if (-not $target.ContainsKey($id)) { throw "Missing target entry for $id in $name.deps.json." }
        $component = $components[$id]
        if (-not $component -or -not $reachable.Contains($component['bom-ref'])) {
            throw "No reachable SBOM component for $id in $name.deps.json."
        }
        $kind = $manifest.libraries[$id].type
        if ($kind -isnot [string]) { throw "Missing library type for $id." }
        if ($kind -ceq 'package') {
            if ($component['purl'] -isnot [string] -or
                $component['purl'] -cne "pkg:nuget/$($component.name)@$($component.version)") {
                throw "Unexpected NuGet package URL for $id."
            }
        } elseif ($kind -cne 'project' -or $component.version -cne $Version) {
            throw "Unexpected runtime library $id in $name.deps.json."
        }
    }
}
Write-Host "Verified the release SBOM against $($Manifests.Count) runtime manifests."
