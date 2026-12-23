param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$distDir = Join-Path $root "dist"
$stagingDir = Join-Path $root "obj\installer-staging"
$payloadZip = Join-Path $root "Setup\Installer\payload.zip"

Write-Host "[1/4] Building SnipPin ($Configuration)..." -ForegroundColor Cyan
dotnet build (Join-Path $root "SnipPin.csproj") -c $Configuration -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "SnipPin build failed" }

Write-Host "[2/4] Building Uninstall.exe ($Configuration)..." -ForegroundColor Cyan
$uninstOut = Join-Path $root "obj\uninstaller-out"
if (Test-Path $uninstOut) { Remove-Item $uninstOut -Recurse -Force }
dotnet build (Join-Path $root "Setup\Uninstaller\SnipPin.Uninstaller.csproj") -c $Configuration -o $uninstOut -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "Uninstaller build failed" }

Write-Host "[3/4] Packing payload.zip..." -ForegroundColor Cyan
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

$appOut = Join-Path $root "bin\$Configuration\net10.0-windows"
foreach ($f in @("SnipPin.exe", "SnipPin.dll", "SnipPin.deps.json", "SnipPin.runtimeconfig.json")) {
    Copy-Item (Join-Path $appOut $f) $stagingDir -Force
}
Copy-Item (Join-Path $root "Assets\icon.ico") $stagingDir -Force
Copy-Item (Join-Path $root "README.md") $stagingDir -Force

foreach ($f in @("Uninstall.exe", "Uninstall.dll", "Uninstall.deps.json", "Uninstall.runtimeconfig.json")) {
    Copy-Item (Join-Path $uninstOut $f) $stagingDir -Force
}

if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagingDir, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "[4/4] Building SnipPin-Setup ($Configuration)..." -ForegroundColor Cyan
$setupOut = Join-Path $distDir "SnipPin-Setup"
if (-not (Test-Path $setupOut)) { New-Item -ItemType Directory -Force -Path $setupOut | Out-Null }
dotnet build (Join-Path $root "Setup\Installer\SnipPin.Installer.csproj") -c $Configuration -o $setupOut -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "Installer build failed" }

Write-Host ""
Write-Host "Build complete!" -ForegroundColor Green
Write-Host "  Installer : $(Join-Path $setupOut 'SnipPin-Setup.exe')"
Write-Host "  Uninstaller (bundled inside installer & payload): $(Join-Path $uninstOut 'Uninstall.exe')"
