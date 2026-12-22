# scripts\build-release.ps1
# Publishes AudioNovelify.Uno (net10.0-desktop, win-x64) to publish\AudioNovelify\,
# smoke-tests the apphost (start, 8s, Responding check, kill), then zips the output.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -SelfContained
#
# Notes:
#  - The project has a single TargetFramework (net10.0-desktop); -r win-x64 is honored
#    by the RID graph (see bin\...\runtimes\win-x64). If the framework-dependent publish
#    with -r fails, we retry without -r and note it.
#  - Known issue from BUILD.txt: direct .exe apphosts hit 0xC0000142 in non-interactive
#    tool shells; launching via `dotnet <app>.dll` is the reliable path. The smoke test
#    tries the .exe first and falls back to the dotnet host, reporting which one worked.

[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SelfContained,
    [string]$Runtime = 'win-x64',
    [string]$OutputName = 'AudioNovelify'
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Project  = Join-Path $RepoRoot 'src\AudioNovelify.Uno\AudioNovelify.Uno.csproj'
$OutDir   = Join-Path $RepoRoot "publish\$OutputName"

function Invoke-Publish {
    param([string[]]$ExtraArgs, [string]$Label)
    Write-Host "==> Publish ($Label): dotnet publish $Project $($ExtraArgs -join ' ')" -ForegroundColor Cyan
    $publishArgs = @(
        'publish', $Project,
        '-c', $Configuration,
        '-f', 'net10.0-desktop',
        '-o', $OutDir,
        '--nologo'
    ) + $ExtraArgs
    & dotnet @publishArgs
    $code = $LASTEXITCODE
    Write-Host "    publish exit code: $code"
    return $code
}

# --- 1. Publish ------------------------------------------------------------
# Try 1: framework-dependent with RID (small, what the brief asks for first).
$exit = Invoke-Publish -ExtraArgs @('-r', $Runtime, '--self-contained', 'false') -Label 'framework-dependent, -r win-x64'
if ($exit -ne 0) {
    Write-Host "==> Framework-dependent RID publish failed. Retrying without -r..." -ForegroundColor Yellow
    $exit = Invoke-Publish -ExtraArgs @() -Label 'framework-dependent, no RID'
    $Runtime = ''
}
if ($SelfContained -and $exit -eq 0) {
    Write-Host "==> Self-contained requested; publishing again with --self-contained true..." -ForegroundColor Yellow
    $scArgs = @('--self-contained', 'true')
    if ($Runtime) { $scArgs += @('-r', $Runtime) }
    $exit = Invoke-Publish -ExtraArgs $scArgs -Label 'self-contained'
}
if ($exit -ne 0) {
    Write-Host "ERROR: publish failed (exit $exit). See output above." -ForegroundColor Red
    exit 1
}

# --- 2. Locate the apphost / app dll ----------------------------------------
$Exe = Join-Path $OutDir "$OutputName.exe"
$Dll = Join-Path $OutDir "$OutputName.dll"
if (-not (Test-Path $Exe) -and -not (Test-Path $Dll)) {
    Write-Host "ERROR: neither $Exe nor $Dll exists after publish." -ForegroundColor Red
    exit 1
}
Write-Host "==> Published to $OutDir" -ForegroundColor Green

# --- 3. Smoke test: start, wait 8s, check Responding, kill -------------------
function Test-AppLaunch {
    param([scriptblock]$Starter, [string]$Label)
    Write-Host "==> Smoke test ($Label)" -ForegroundColor Cyan
    $proc = & $Starter
    if (-not $proc) {
        Write-Host "    $Label : failed to start process." -ForegroundColor Yellow
        return $false
    }
    try { $proc.WaitForExit(8000) | Out-Null } catch {}
    $alive = $null
    try { $alive = -not $proc.HasExited } catch { $alive = $false }
    $responding = 'n/a'
    if ($alive) {
        try {
            $proc.Refresh()
            $responding = $proc.Responding
        } catch { $responding = 'unknown' }
    }
    Write-Host "    $Label : Alive=$alive Responding=$responding" -ForegroundColor $(if ($alive) {'Green'} else {'Yellow'})
    try { if (-not $proc.HasExited) { $proc.Kill() ; $proc.WaitForExit(5000) | Out-Null } } catch {}
    return $alive
}

$smokeOk = $false
if (Test-Path $Exe) {
    $smokeOk = Test-AppLaunch -Label 'apphost .exe' -Starter {
        Start-Process -FilePath $Exe -PassThru -WorkingDirectory $OutDir
    }
    if (-not $smokeOk) {
        Write-Host "    .exe smoke failed (known 0xC0000142 issue in non-interactive shells?). Falling back to dotnet host." -ForegroundColor Yellow
    }
}
if (-not $smokeOk -and (Test-Path $Dll)) {
    $smokeOk = Test-AppLaunch -Label 'dotnet <app>.dll' -Starter {
        Start-Process -FilePath 'dotnet' -ArgumentList @($Dll) -PassThru -WorkingDirectory $OutDir -WindowStyle Hidden
    }
}
if (-not $smokeOk) {
    Write-Host "WARNING: smoke test did not confirm a live process. The zip is still produced, but treat the build as UNVERIFIED." -ForegroundColor Red
}

# --- 4. Zip ------------------------------------------------------------------
# Note: publish may still be settling (file locks); retry the archive once.
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$ZipPath = Join-Path $RepoRoot "publish\$OutputName-$stamp.zip"
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Write-Host "==> Zipping $OutDir -> $ZipPath" -ForegroundColor Cyan
for ($attempt = 1; $attempt -le 2; $attempt++) {
    try {
        Compress-Archive -Path (Join-Path $OutDir '*') -DestinationPath $ZipPath -CompressionLevel Optimal -ErrorAction Stop
        break
    } catch {
        Write-Host "    zip attempt $attempt failed: $($_.Exception.Message); retrying in 5s..." -ForegroundColor Yellow
        Start-Sleep -Seconds 5
    }
}
if (-not (Test-Path $ZipPath)) {
    Write-Host "ERROR: zip could not be created after retries." -ForegroundColor Red
    exit 1
}
$zipSize = [math]::Round((Get-Item $ZipPath).Length / 1MB, 1)
Write-Host "==> Done. Zip: $ZipPath ($zipSize MB). Smoke verified: $smokeOk" -ForegroundColor Green
exit 0