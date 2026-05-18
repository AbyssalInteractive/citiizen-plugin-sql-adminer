# Local packaging script: builds in Release and produces the zip the Citiizen
# launcher consumes. Prints the SHA-256 to update the central manifest with.
#
# Usage: pwsh ./scripts/package.ps1 [-Version 1.0.0]
param(
    [string]$Version = $(if ($env:VERSION) { $env:VERSION } else { "0.0.0-local" })
)

$ErrorActionPreference = "Stop"
$root  = Resolve-Path (Join-Path $PSScriptRoot "..")
$proj  = Join-Path $root "sqlAdminer/sqlAdminer.csproj"
$build = Join-Path $root "sqlAdminer/bin/Release/net8.0"
$out   = Join-Path $root "release"

Write-Host "→ dotnet restore"
dotnet restore $proj

Write-Host "→ dotnet build -c Release"
dotnet build $proj -c Release --no-restore

if (-not (Test-Path $build)) { throw "Build output not found at $build" }
New-Item -ItemType Directory -Force -Path $out | Out-Null

$zip = Join-Path $out "sql-adminer-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }

Write-Host "→ packing $zip"
Compress-Archive -Path (Join-Path $build "*.dll"),(Join-Path $build "*.pdb"),(Join-Path $build "*.deps.json") -DestinationPath $zip -Force

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
Write-Host ""
Write-Host "Done." -ForegroundColor Green
Write-Host "  zip    : $zip"
Write-Host "  size   : $((Get-Item $zip).Length) bytes"
Write-Host "  sha256 : $hash"
