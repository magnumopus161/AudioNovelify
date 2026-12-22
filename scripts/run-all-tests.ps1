# scripts\run-all-tests.ps1
# Builds the solution, then runs every test project (dotnet test, per-project so one
# failing/broken project does not hide the others), and prints a summary table.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\run-all-tests.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\run-all-tests.ps1 -Configuration Debug -FilterPattern "*Core*"
#
# Notes:
#  - Projects are discovered from tests\*.csproj on disk, so NEW test projects
#    (e.g. sibling-thread E2E projects) are picked up automatically whether or not
#    they have been added to AudioNovelify.sln yet.
#  - A solution-level build is attempted first for cache warming; if it fails
#    (other threads may be mid-edit on other projects) we still try each test
#    project individually, which will build its own dependency graph.

[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$FilterPattern = ''
)

$ErrorActionPreference = 'Continue'

$RepoRoot  = Split-Path -Parent $PSScriptRoot
$Sln       = Join-Path $RepoRoot 'AudioNovelify.sln'
$TestsRoot = Join-Path $RepoRoot 'tests'

if (-not (Test-Path $TestsRoot)) {
    Write-Host "ERROR: $TestsRoot not found." -ForegroundColor Red
    exit 1
}

$Stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

# --- 1. Solution build (best-effort warm-up) ----------------------------------
Write-Host "==> Building solution ($Configuration) [best-effort]..." -ForegroundColor Cyan
$slnBuildArgs = @('build', $Sln, '-c', $Configuration, '--nologo', '-v', 'q')
& dotnet @slnBuildArgs
$slnBuildExit = $LASTEXITCODE
if ($slnBuildExit -ne 0) {
    Write-Host "WARNING: solution build failed (exit $slnBuildExit). Continuing with per-project runs;" -ForegroundColor Yellow
    Write-Host "         individual test projects will still build their own dependency graphs." -ForegroundColor Yellow
}

# --- 2. Discover test projects on disk ----------------------------------------
$TestProjects = Get-ChildItem -Path $TestsRoot -Directory |
    ForEach-Object { Get-ChildItem -Path $_.FullName -Filter '*.csproj' -File } |
    Sort-Object FullName

if (-not $TestProjects) {
    Write-Host "ERROR: no test projects found under $TestsRoot." -ForegroundColor Red
    exit 1
}

Write-Host "==> Found $($TestProjects.Count) test project(s):" -ForegroundColor Cyan
$TestProjects | ForEach-Object { Write-Host "    $($_.FullName)" }

# --- 3. Run each test project --------------------------------------------------
$results = New-Object System.Collections.Generic.List[object]

foreach ($proj in $TestProjects) {
    $name = $proj.BaseName
    Write-Host ""
    Write-Host "==> Testing $name ..." -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()

    $testArgs = @('test', $proj.FullName, '-c', $Configuration, '--nologo', '-v', 'q')
    if ($FilterPattern) { $testArgs += @('--filter', $FilterPattern) }
    & dotnet @testArgs
    $exit = $LASTEXITCODE
    $sw.Stop()

    $status = switch ($exit) {
        0 { 'PASS' }
        default { 'FAIL' }
    }
    $results.Add([pscustomobject]@{
        Project  = $name
        Status   = $status
        ExitCode = $exit
        Seconds  = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    })
}

# --- 4. Summary table ------------------------------------------------------------
$Stopwatch.Stop()
Write-Host ""
Write-Host "================ TEST SUMMARY ================" -ForegroundColor Cyan
$results | Format-Table -AutoSize Project, Status, ExitCode, Seconds | Out-String | Write-Host

$pass = ($results | Where-Object Status -eq 'PASS').Count
$fail = $results.Count - $pass
Write-Host ("Total: {0} projects | PASS: {1} | FAIL: {2} | Elapsed: {3:N1}s" -f $results.Count, $pass, $fail, $Stopwatch.Elapsed.TotalSeconds)

if ($fail -gt 0) {
    Write-Host "FAILED projects:" -ForegroundColor Red
    $results | Where-Object Status -eq 'FAIL' | ForEach-Object { Write-Host "  - $($_.Project)" -ForegroundColor Red }
    exit 1
}
exit 0