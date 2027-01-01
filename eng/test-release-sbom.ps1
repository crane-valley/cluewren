#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$check = Join-Path $PSScriptRoot 'assert-release-sbom.ps1'

function Test-Inventory([string] $Name, [scriptblock] $Edit, [string] $Expected = '') {
    $app = @{ name = 'cluewren'; version = '1.0.0'; type = 'application'; 'bom-ref' = 'app' }
    $library = @{ name = 'Example'; version = '2.0.0'; type = 'library'; 'bom-ref' = 'lib'; purl = 'pkg:nuget/Example@2.0.0' }
    $sbom = @{
        bomFormat = 'CycloneDX'
        metadata = @{ component = $app }
        components = @(
            $library
            @{ name = 'Cluewren.Child'; version = '1.0.0'; type = 'library'; 'bom-ref' = 'child' }
            @{ name = 'Cluewren.TestChild'; version = '1.0.0'; type = 'library'; 'bom-ref' = 'test' }
            @{ name = 'Analyzer'; version = '2.0.0'; type = 'library'; 'bom-ref' = 'build' }
        )
        dependencies = @(
            @{ ref = 'app'; dependsOn = @('test', 'child', 'build') }
            @{ ref = 'test'; dependsOn = @('lib') }
            @{ ref = 'child'; dependsOn = @() }
            @{ ref = 'lib'; dependsOn = @() }
            @{ ref = 'build'; dependsOn = @() }
        )
    }
    $manifests = @{}
    foreach ($nameOfApp in 'cluewren', 'Cluewren.Child', 'Cluewren.TestChild') {
        $id = "$nameOfApp/1.0.0"
        $manifests[$nameOfApp] = @{
            runtimeTarget = @{ name = 'net10.0/win-x64' }
            targets = @{ 'net10.0/win-x64' = @{ $id = @{} } }
            libraries = @{ $id = @{ type = 'project' } }
        }
    }
    $child = $manifests['Cluewren.TestChild']
    $child.libraries['Example/2.0.0'] = @{ type = 'package' }
    $child.targets['net10.0/win-x64']['Example/2.0.0'] = @{}
    . $Edit
    try {
        & $check -Version '1.0.0' -Sbom $sbom -Manifests $manifests 6>$null
    } catch {
        if ($Expected -and $_.Exception.Message.Contains($Expected)) { return }
        throw "Unexpected result for $Name. $_"
    }
    if ($Expected) { throw "Accepted $Name" }
}

Test-Inventory 'child-only package and extra build dependency' {}
Test-Inventory 'reordered records' { [array]::Reverse($sbom.dependencies); [array]::Reverse($sbom.components) }
Test-Inventory 'wrong format' { $sbom.bomFormat = 'other' } 'CycloneDX'
Test-Inventory 'wrong release' { $app.version = '1.0.1' } 'application'
Test-Inventory 'wrong application' { $app.name = 'other' } 'application'
Test-Inventory 'invalid application type' { $app.type = @() } 'application'
Test-Inventory 'missing child manifest' { $manifests.Remove('Cluewren.Child') } 'Cluewren.Child'
Test-Inventory 'wrong platform' {
    $child.runtimeTarget.name = 'net10.0/linux-x64'
    $child.targets['net10.0/linux-x64'] = $child.targets['net10.0/win-x64']
} 'win-x64'
Test-Inventory 'missing runtime target' { $child.targets.Clear() } 'target'
Test-Inventory 'missing library' { $child.libraries.Remove('Example/2.0.0') } 'Example'
Test-Inventory 'missing target entry' { $child.targets['net10.0/win-x64'].Remove('Example/2.0.0') } 'Example'
Test-Inventory 'wrong package version' { $library.version = '2.0.1' } 'Example'
Test-Inventory 'wrong package URL' { $library.purl = 'pkg:nuget/Other@2.0.0' } 'Example'
Test-Inventory 'missing package URL' { $library.Remove('purl') } 'Example'
Test-Inventory 'invalid package URL type' { $library.purl = @() } 'Example'
Test-Inventory 'unclassified runtime entry' { $child.libraries['Example/2.0.0'].type = 'reference' } 'Example'
Test-Inventory 'omitted dependency' {
    $sbom.components = $sbom.components[1..3]
    $sbom.dependencies = $sbom.dependencies[0,1,2,4]
    $sbom.dependencies[1].dependsOn = @()
} 'Example'
Test-Inventory 'duplicate reference' { $library['bom-ref'] = 'app' } 'duplicate'
Test-Inventory 'duplicate identity' {
    $sbom.components += @{ name = 'Example'; version = '2.0.0'; type = 'library'; 'bom-ref' = 'other' }
} 'duplicate'
Test-Inventory 'unknown reference' { $sbom.dependencies[1].dependsOn = @('missing') } 'missing'
Test-Inventory 'disconnected cycle' {
    $sbom.dependencies[0].dependsOn = @('child', 'build')
    $sbom.dependencies[3].dependsOn = @('test')
} 'reachable'
Test-Inventory 'duplicate graph entry' { $sbom.dependencies += $sbom.dependencies[0] } 'duplicate'
Write-Host 'Release inventory checks passed.'
