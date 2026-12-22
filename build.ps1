# Builds the MCP server and an add-in for every installed Navisworks Manage 2024-2026 into .\dist
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$bundle = Join-Path $dist 'NavisworksMcp.bundle'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

dotnet publish (Join-Path $root 'src\NavisworksMcp.Server') -c Release -o (Join-Path $dist 'server') --nologo -v q
if ($LASTEXITCODE) { throw 'The server did not build.' }

$built = @()
foreach ($year in 2024, 2025, 2026) {
    if (-not (Test-Path "$env:ProgramFiles\Autodesk\Navisworks Manage $year\Autodesk.Navisworks.Clash.dll")) {
        Write-Host "Navisworks Manage $year is not installed; skipped."
        continue
    }
    dotnet build (Join-Path $root 'src\NavisworksMcp.AddIn') -c Release "-p:NavisworksVersion=$year" --nologo -v q
    if ($LASTEXITCODE) { throw "The add-in for $year did not build." }
    $target = Join-Path $bundle "Contents\$year"
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item (Join-Path $root "src\NavisworksMcp.AddIn\bin\Release\$year\NavisworksMcp.AddIn.dll") $target
    $built += $year
}
if (-not $built) { throw 'No supported Navisworks Manage installation was found, so no add-in was built.' }

# List only the releases that were built.
[xml]$package = Get-Content (Join-Path $root 'deploy\PackageContents.xml')
foreach ($c in @($package.ApplicationPackage.Components)) {
    if ($built -notcontains [int]$c.Description) { [void]$package.ApplicationPackage.RemoveChild($c) }
}
$package.Save((Join-Path $bundle 'PackageContents.xml'))
Write-Host "Built the server and the add-in for: $($built -join ', '). Output: $dist"
