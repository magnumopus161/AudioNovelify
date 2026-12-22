# scripts\start-sidecar.ps1
# Starts the AudioNovelify sidecar engine (engine\router.py) on 127.0.0.1:4200,
# health-checks /health, then keeps the serving window open (press Ctrl+C to stop).
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\start-sidecar.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\start-sidecar.ps1 -HealthCheckOnly   # CI-style: check then kill
#
# Notes:
#  - Checks python + fastapi/uvicorn/edge-tts; installs missing packages with
#    `pip install --user` and reports what it did.
#  - The router serves the C# Gateway contract: GET /health, POST /tts/speak,
#    POST /tts/voice-design, GET /tts/voices, /lora/*. Default TTS backend is
#    'edge' (env AN_NOVELIFY_TTS_BACKEND). Never falls back to a sine wave:
#    if the backend cannot synthesize it returns 503 with an install_hint.

[CmdletBinding()]
param(
    [int]$Port = 4200,
    [switch]$HealthCheckOnly
)

$ErrorActionPreference = 'Stop'

$RepoRoot   = Split-Path -Parent $PSScriptRoot
$EngineDir  = Join-Path $RepoRoot 'engine'
$RouterPy   = Join-Path $EngineDir 'router.py'
$HealthUrl  = "http://127.0.0.1:$Port/health"

if (-not (Test-Path $RouterPy)) {
    Write-Host "ERROR: $RouterPy not found." -ForegroundColor Red
    exit 1
}

# --- 1. Python ---------------------------------------------------------------
Write-Host "==> Checking Python..." -ForegroundColor Cyan
$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) {
    Write-Host "ERROR: python not found on PATH. Install Python 3.10+ from https://www.python.org/downloads/ (check 'Add to PATH')." -ForegroundColor Red
    exit 1
}
$pyVersion = (& python --version 2>&1) | Out-String
Write-Host "    $($pyVersion.Trim())"

# --- 2. Required packages ------------------------------------------------------
$Required = @('fastapi', 'uvicorn', 'edge_tts')
$Missing  = @()

Write-Host "==> Checking required packages..." -ForegroundColor Cyan
# One interpreter start for all three checks: some machines emit noisy pip
# warnings (~ invalid distribution) that make repeated python launches crawl.
$probe = @"
import importlib.util as u, json
print(json.dumps({p: bool(u.find_spec(p)) for p in ['$($Required -join "', '")']}))
"@
$probeOut = (& python -c $probe 2>$null | Out-String)
$state = $null
try { $state = ($probeOut | ConvertFrom-Json) } catch { $state = $null }
if ($null -eq $state) {
    Write-Host "ERROR: could not probe python packages. Output: $probeOut" -ForegroundColor Red
    exit 1
}
foreach ($pkg in $Required) {
    if ($state.$pkg) {
        Write-Host "    [ok] $pkg" -ForegroundColor Green
    } else {
        Write-Host "    [missing] $pkg" -ForegroundColor Yellow
        $Missing += $pkg
    }
}

if ($Missing.Count -gt 0) {
    Write-Host "==> Installing missing packages with pip install --user : $($Missing -join ', ')" -ForegroundColor Cyan
    & python -m pip install --user @Missing
    if ($LASTEXITCODE -ne 0) {
        Write-Host "ERROR: pip install failed (exit $LASTEXITCODE)." -ForegroundColor Red
        exit 1
    }
    # Re-verify with one more probe
    $probeOut = (& python -c $probe 2>$null | Out-String)
    $state = $null
    try { $state = ($probeOut | ConvertFrom-Json) } catch { $state = $null }
    foreach ($pkg in $Missing) {
        if (-not $state.$pkg) {
            Write-Host "ERROR: $pkg still not importable after install." -ForegroundColor Red
            exit 1
        }
        Write-Host "    [installed] $pkg" -ForegroundColor Green
    }
} else {
    Write-Host "    All required packages already installed; nothing to do."
}

# --- 3. Port conflict check -----------------------------------------------------
$listener = $null
try {
    $busy = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
    if ($busy) {
        Write-Host "WARNING: port $Port is already in use (PID $($busy.OwningProcess -join ', '))." -ForegroundColor Yellow
        Write-Host "         The app's SidecarUrl may already point at a running engine - reusing it for health check." -ForegroundColor Yellow
    }
} catch {
    # Get-NetTCPConnection unavailable on some SKUs; proceed anyway.
}

# --- 4. Start the engine ---------------------------------------------------------
Write-Host "==> Starting engine\router.py on 127.0.0.1:$Port ..." -ForegroundColor Cyan

if ($HealthCheckOnly) {
    # Headless mode: hidden process, health-check, kill, exit. Good for CI.
    $proc = Start-Process -FilePath 'python' -ArgumentList @($RouterPy) `
        -WorkingDirectory $EngineDir -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $env:TEMP 'audionovelify-sidecar-out.log') `
        -RedirectStandardError  (Join-Path $env:TEMP 'audionovelify-sidecar-err.log')
    # This machine is slow to import fastapi/uvicorn the first time (cold
    # ~50s under load), so give startup up to ~90s before failing.
    $healthy = $false
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 800
        try {
            $resp = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 3
            $healthy = $true
            Write-Host "    /health -> $($resp | ConvertTo-Json -Compress)" -ForegroundColor Green
            break
        } catch { Start-Sleep -Milliseconds 400 }
    }
    try { if (-not $proc.HasExited) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null } } catch {}
    if ($healthy) { Write-Host "==> Health check PASSED (process killed as requested)." -ForegroundColor Green; exit 0 }
    else { Write-Host "ERROR: /health never responded on $HealthUrl." -ForegroundColor Red; exit 1 }
}

# Interactive: run uvicorn through python in the foreground so Ctrl+C stops it cleanly.
Write-Host "    Engine window is attached below. Press Ctrl+C to stop." -ForegroundColor Yellow
Write-Host ""
$env:PYTHONUNBUFFERED = '1'
& python $RouterPy
$exit = $LASTEXITCODE
Write-Host ""
Write-Host "==> Sidecar exited (code $exit)."
exit $exit