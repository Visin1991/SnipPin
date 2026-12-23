param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$distDir = Join-Path $root "dist"
$stagingDir = Join-Path $root "obj\installer-staging"
$payloadZip = Join-Path $root "Setup\Installer\payload.zip"

$appOut = Join-Path $root "obj\app-publish"
$uninstOut = Join-Path $root "obj\uninstaller-publish"
$setupOut = $distDir

Write-Host "[1/4] Publishing single-file SnipPin.exe ($Configuration / $Runtime)..." -ForegroundColor Cyan
if (Test-Path $appOut) { Remove-Item $appOut -Recurse -Force }
dotnet publish (Join-Path $root "SnipPin.csproj") -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:DebugType=none -o $appOut -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "SnipPin publish failed" }

Write-Host "[2/4] Publishing single-file Uninstall.exe ($Configuration / $Runtime)..." -ForegroundColor Cyan
if (Test-Path $uninstOut) { Remove-Item $uninstOut -Recurse -Force }
dotnet publish (Join-Path $root "Setup\Uninstaller\SnipPin.Uninstaller.csproj") -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:DebugType=none -o $uninstOut -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "Uninstaller publish failed" }

Write-Host "[3/4] Packing payload.zip..." -ForegroundColor Cyan
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

Copy-Item (Join-Path $appOut "SnipPin.exe") $stagingDir -Force
Copy-Item (Join-Path $uninstOut "Uninstall.exe") $stagingDir -Force
Copy-Item (Join-Path $root "Assets\icon.ico") $stagingDir -Force
Copy-Item (Join-Path $root "README.md") $stagingDir -Force

if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagingDir, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "[4/4] Publishing single-file SnipPin-Setup.exe ($Configuration / $Runtime)..." -ForegroundColor Cyan
if (-not (Test-Path $setupOut)) { New-Item -ItemType Directory -Force -Path $setupOut | Out-Null }
dotnet publish (Join-Path $root "Setup\Installer\SnipPin.Installer.csproj") -c $Configuration -r $Runtime --no-self-contained -p:PublishSingleFile=true -p:DebugType=none -o $setupOut -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "Installer publish failed" }

Write-Host ""
Write-Host "Build complete!" -ForegroundColor Green
Write-Host "  Installer : $(Join-Path $setupOut 'SnipPin-Setup.exe')"
Write-Host "  App       : $(Join-Path $appOut 'SnipPin.exe')"
Write-Host "  Uninstaller (bundled in payload): $(Join-Path $uninstOut 'Uninstall.exe')"
