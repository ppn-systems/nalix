# Builds and packs NuGet packages for the solution.
# Usage: pwsh .\scripts\pack.ps1
# Optional: pwsh .\scripts\pack.ps1 -Solution ".\src\Nalix.sln" -Configuration Release -OutDir ".\artifacts\nuget" -Pause

[CmdletBinding()]
param(
    [string]$Solution = (Join-Path $PSScriptRoot "..\src\Nalix.sln"),
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$OutDir = (Join-Path $PSScriptRoot "..\artifacts\nuget"),
    [switch]$Pause
)

$certPath = Join-Path $PSScriptRoot "..\cert\certificate.pfx"
$certPassword = $env:NUGET_CERT_PASSWORD
$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

try 
{
    if (-not (Test-Path -LiteralPath $Solution)) 
    {
        throw "Solution not found: $Solution"
    }

    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

    Write-Host "Packing solution: $Solution"
    Write-Host "Configuration: $Configuration"
    Write-Host "Output: $OutDir"
    Write-Host ""

    dotnet restore $Solution
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }

    # Build first, then pack with --no-build (same as .github/workflows/nuget.yml). Nalix.SDK sets
    # GeneratePackageOnBuild, which makes 'dotnet pack' skip its build and fail with NU5026 on a clean tree.
    # NalixInternalsVisibleTo=false keeps the test/benchmark assembly names out of the packed assemblies.
    dotnet build $Solution --configuration $Configuration --no-restore /p:NalixInternalsVisibleTo=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

    dotnet pack $Solution --configuration $Configuration --no-build --output $OutDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed with exit code $LASTEXITCODE" }

    Write-Host ""
    Write-Host "Done. Packages:"
    Get-ChildItem -LiteralPath $OutDir -Filter *.nupkg -File | ForEach-Object { Write-Host ("- " + $_.FullName) }
    Get-ChildItem -LiteralPath $OutDir -Filter *.snupkg -File -ErrorAction SilentlyContinue | ForEach-Object { Write-Host ("- " + $_.FullName) }
}
finally {
    if ($Pause.IsPresent) {
        Write-Host ""
        Read-Host "Press Enter to exit"
    }
}