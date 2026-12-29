#Requires -Version 5.1
# One-line remote installer for Antigravity Limit Share (Windows)
# Usage: irm https://raw.githubusercontent.com/hasthurik/limit-share/main/install-remote.ps1 | iex
$ErrorActionPreference = "Stop"

try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

Write-Host ""
Write-Host "==============================================" -ForegroundColor Cyan
Write-Host "  Antigravity Limit Share - 1-Click Installer" -ForegroundColor Cyan
Write-Host "==============================================" -ForegroundColor Cyan
Write-Host ""

$repoZip = "https://github.com/hasthurik/limit-share/archive/refs/heads/main.zip"
$tmpRoot = Join-Path $env:TEMP ("limit-share-install-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$zipPath = Join-Path $tmpRoot "limit-share.zip"

try {
    New-Item -ItemType Directory -Force -Path $tmpRoot | Out-Null
    Write-Host "[1/2] Downloading Limit Share from GitHub..." -ForegroundColor Yellow
    Invoke-WebRequest -Uri $repoZip -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $tmpRoot -Force

    $extracted = Get-ChildItem -Path $tmpRoot -Directory | Select-Object -First 1
    if (-not $extracted) { throw "Archive extraction failed." }

    Write-Host "[2/2] Running installer..." -ForegroundColor Yellow
    $installerPath = Join-Path $extracted.FullName "install.ps1"
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installerPath
    if ($LASTEXITCODE -ne 0) { throw "Installer exited with code $LASTEXITCODE." }
}
finally {
    Remove-Item -Recurse -Force $tmpRoot -ErrorAction SilentlyContinue
}
