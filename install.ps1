#Requires -Version 5.1
$ErrorActionPreference = "Stop"

Write-Host ""
Write-Host "==============================================" -ForegroundColor Cyan
Write-Host "  Antigravity Limit Share - Installer (v2.0)" -ForegroundColor Cyan
Write-Host "==============================================" -ForegroundColor Cyan
Write-Host ""

$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$targetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\limit-share"

$srcFull = [System.IO.Path]::GetFullPath($srcDir).TrimEnd('\')
$tgtFull = [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\')

if ($srcFull -ne $tgtFull) {
    Write-Host "[1/3] Copying Limit Share plugin to $targetDir ..." -ForegroundColor Yellow
    $running = Get-Process -Name "limit-share-server" -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "      Stopping running limit-share-server process before update..." -ForegroundColor DarkYellow
        $running | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 350
    }
    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    foreach ($sub in @("plugin.json", "mcp_config.json", "README.md", "assets", "bin", "src", "ui", "skills")) {
        $from = Join-Path $srcDir $sub
        if (Test-Path $from) {
            Copy-Item -Path $from -Destination $targetDir -Recurse -Force
        }
    }
    Write-Host "      Done!" -ForegroundColor Green
} else {
    Write-Host "[1/3] Plugin is already in $targetDir" -ForegroundColor Green
}

$exePath = Join-Path $targetDir "bin\limit-share-server.exe"
$csPath = Join-Path $targetDir "src\Server.cs"
if (-not (Test-Path $exePath)) {
    Write-Host "[2/3] Compiling native Windows MCP server..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path (Join-Path $targetDir "bin") | Out-Null
    $csc = Get-ChildItem "C:\Windows\Microsoft.NET\Framework64\v4.*\csc.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $csc) { throw "Built-in .NET Framework csc.exe not found." }
    & $csc.FullName /nologo /target:exe /optimize+ /reference:System.Web.Extensions.dll "/out:$exePath" "$csPath"
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed." }
    Write-Host "      Compiled successfully!" -ForegroundColor Green
} else {
    Write-Host "[2/3] Native server binary is ready." -ForegroundColor Green
}

$agyCandidates = @(
    (Join-Path $env:LOCALAPPDATA "agy\bin\agy.exe"),
    (Join-Path $env:USERPROFILE ".local\bin\agy.exe")
)
$agyFound = $null
foreach ($c in $agyCandidates) { if (Test-Path $c) { $agyFound = $c; break } }
if (-not $agyFound) {
    $cmd = Get-Command agy -ErrorAction SilentlyContinue
    if ($cmd) { $agyFound = $cmd.Source }
}

if ($agyFound) {
    Write-Host "[3/3] Official agy CLI found: $agyFound" -ForegroundColor Green
} else {
    Write-Host "[3/3] Installing official Antigravity CLI (agy) for exact Google quotas..." -ForegroundColor Yellow
    try {
        irm https://antigravity.google/cli/install.ps1 | iex
        Write-Host "      agy CLI installed!" -ForegroundColor Green
    } catch {
        Write-Host "      Warning: Could not auto-install agy CLI ($($_.Exception.Message))." -ForegroundColor DarkYellow
        Write-Host "      Limit Share will still work using local transcripts, or install agy later via:" -ForegroundColor DarkYellow
        Write-Host "      irm https://antigravity.google/cli/install.ps1 | iex" -ForegroundColor Gray
    }
}

Write-Host ""
Write-Host "==============================================" -ForegroundColor Green
Write-Host "  Limit Share installed successfully!" -ForegroundColor Green
Write-Host "==============================================" -ForegroundColor Green
Write-Host "Next steps:"
Write-Host "  1. Restart Antigravity App."
Write-Host "  2. Open 'Limit Share' from the left sidebar (or '+' in side pane)."
Write-Host "  3. Optional sync ('Синхронизация' / 'Sync' tab):"
Write-Host "     - Organizer (PC #1): 'Открыть страницу токена GitHub' -> 'Создать семейный Gist'."
Write-Host "     - Other members (PC #2..6): paste the JOIN:... invite code (no GitHub account needed!)."
Write-Host ""
