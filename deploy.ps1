# Deploy StepFlow Builder as a stand-alone copy at a target location.
# Usage examples:
#   .\deploy.ps1                                  # -> C:\stepflow-builder, Debug+Release, smoke test
#   .\deploy.ps1 -TargetDir D:\sf -Configuration Release -Zip
#   .\deploy.ps1 -TargetDir C:\stepflow-builder -Clean -Zip
# The deployment is started with the copied start.ps1 (backend :5001, UI :3001, fake API host :5095).
#
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Where the stand-alone deployment is placed (full working copy, started via its start.ps1).
    [string]$TargetDir = 'C:\stepflow-builder',

    # Which .NET configurations to build at the target.
    [ValidateSet('Debug', 'Release', 'Both')]
    [string]$Configuration = 'Both',

    # Also produce a ZIP archive of the deployment (source tree, regenerable output excluded,
    # so it stays small; start.ps1 rebuilds/installs on the target machine).
    [switch]$Zip,

    # Explicit ZIP path. Default: <repo>\deploy\stepflow-builder-<timestamp>.zip
    [string]$ZipPath,

    # Skip the post-deploy backend smoke test (ports 5001/5101 must be free for the smoke test).
    [switch]$SkipSmoke,

    # Delete the target directory before copying (destructive).
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot

function Write-Section([string]$Text) {
    Write-Host ''
    Write-Host "  $Text" -ForegroundColor Cyan
}
function Write-Ok([string]$Text)    { Write-Host "  [ok] $Text" -ForegroundColor Green }
function Write-Fail([string]$Text)  { Write-Host "  [FAIL] $Text" -ForegroundColor Red }

# --- Resolve target ----------------------------------------------------------

$TargetDir = [System.IO.Path]::GetFullPath($TargetDir)
$repoTrimmed = $repoRoot.TrimEnd('\')
if ($TargetDir.TrimEnd('\') -eq $repoTrimmed -or $TargetDir.TrimEnd('\').StartsWith($repoTrimmed + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "TargetDir must be outside the repository tree ($repoRoot); a target inside it gets copied into itself."
}

$configs = if ($Configuration -eq 'Both') { @('Debug', 'Release') } else { @($Configuration) }

Write-Host ''
Write-Host '  StepFlow Builder - Deployment' -ForegroundColor Cyan
Write-Host ''
Write-Host "  Repository : $repoRoot"
Write-Host "  Target     : $TargetDir"
Write-Host "  Configs    : $($configs -join ', ')"
Write-Host "  ZIP        : $(if ($Zip) { if ($ZipPath) { $ZipPath } else { '<repo>\deploy\stepflow-builder-<timestamp>.zip' } } else { 'no' })"

# --- Preflight: toolchain ----------------------------------------------------

Write-Section 'Preflight'

$dotnetVersion = (& dotnet --version 2>$null)
if (-not $dotnetVersion) { throw 'dotnet SDK not found on PATH. Install .NET SDK 10.' }
Write-Ok "dotnet SDK $dotnetVersion"
if ($dotnetVersion -notlike '10.*') {
    Write-Host '  [warn] Project targets net10.0; SDK 10.x expected.' -ForegroundColor Yellow
}

$nodeVersion = (& node --version 2>$null)
if (-not $nodeVersion) { throw 'node not found on PATH. Install Node.js 20+ (frontend build/dev needs it).' }
$npmVersion = (& npm --version 2>$null)
Write-Ok "node $nodeVersion / npm $npmVersion"

# Smoke test binds the backend ports; fail early instead of mid-deploy.
if (-not $SkipSmoke) {
    $busy = Get-NetTCPConnection -LocalPort 5001, 5101 -State Listen -ErrorAction SilentlyContinue
    if ($busy) {
        throw 'Ports 5001/5101 are already in use (StepFlow instance running?). Stop it or pass -SkipSmoke.'
    }
}

# --- Ensure the local NuGet feed (demo solution restores from it) ------------

Write-Section 'Local NuGet feed (nupkgs)'

$feedDir = Join-Path $repoRoot 'nupkgs'
$libProjects = @(
    'StepFlow.Asl', 'StepFlow.DataExchange', 'StepFlow.DynamicApi.Core',
    'StepFlow.Eav', 'StepFlow.Forms', 'StepFlow.Metadata', 'StepFlow.Transform'
)
$missing = @()
foreach ($lib in $libProjects) {
    if (-not (Test-Path (Join-Path $feedDir "$lib.1.0.0.nupkg"))) { $missing += $lib }
}
if ($missing.Count -eq 0) {
    Write-Ok 'all 7 StepFlow packages present'
} else {
    Write-Host "  Packing missing packages: $($missing -join ', ')" -ForegroundColor Yellow
    foreach ($lib in $missing) {
        & dotnet pack (Join-Path $repoRoot "$lib\$lib.csproj") -o $feedDir -v q
        if ($LASTEXITCODE -ne 0) { throw "dotnet pack $lib failed." }
    }
    Write-Ok 'packed'
}

# --- Copy source tree to target ----------------------------------------------

Write-Section "Copy source -> $TargetDir"

if ($Clean -and (Test-Path $TargetDir)) {
    Write-Host "  -Clean: deleting existing $TargetDir" -ForegroundColor Yellow
    Remove-Item $TargetDir -Recurse -Force
}
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

# Regenerable / bulky output is excluded; start.ps1 reinstalls and rebuilds.
# The ZIP output dir is excluded by FULL PATH only: same-named source dirs
# (StepFunctionsApp\deploy, DynamicApiHost\deploy, docker-example\deploy) must copy.
$excludeDirs = @('bin', 'obj', 'node_modules', 'dist', '.vs', 'TestResults', 'test-results', 'logs')
$roboArgs = @($repoRoot, $TargetDir, '/E')
foreach ($d in $excludeDirs) { $roboArgs += "/XD"; $roboArgs += $d }
$roboArgs += @('/XD', (Join-Path $repoRoot 'deploy'), '/R:1', '/W:1', '/NFL', '/NDL', '/NP', '/NJH')
& robocopy @roboArgs
$roboExit = $LASTEXITCODE
if ($roboExit -ge 8) { throw "robocopy failed with exit code $roboExit." }
Write-Ok "copied (robocopy exit $roboExit)"

# --- Build at target ----------------------------------------------------------

Write-Section 'Build (.NET)'

$targetApp = Join-Path $TargetDir 'StepFunctionsApp'
$targetTests = Join-Path $targetApp 'Stepflow-Builder-Tests'
$targetDemos = Join-Path $TargetDir 'Stepflow-Components-Test\Stepflow-Components-Test.slnx'

foreach ($cfg in $configs) {
    Write-Host "  Building $cfg ..." -ForegroundColor Yellow
    foreach ($proj in @($targetApp, $targetTests, $targetDemos)) {
        & dotnet build $proj -c $cfg -v q
        if ($LASTEXITCODE -ne 0) { throw "dotnet build $proj ($cfg) failed." }
    }
    Write-Ok "$($cfg): StepFunctionsApp + Stepflow-Builder-Tests + demos"
}

Write-Section 'Build (frontend)'

$uiDir = Join-Path $TargetDir 'StepFlow-UI'
if (-not (Test-Path (Join-Path $uiDir 'node_modules'))) {
    Write-Host '  Installing frontend dependencies...' -ForegroundColor Yellow
    Push-Location $uiDir
    & npm install
    $npmExit = $LASTEXITCODE
    Pop-Location
    if ($npmExit -ne 0) { throw 'npm install failed.' }
    Write-Ok 'npm install done'
}
Write-Host '  vite build...' -ForegroundColor Yellow
Push-Location $uiDir
& npm run build
$buildExit = $LASTEXITCODE
Pop-Location
if ($buildExit -ne 0) { throw 'npm run build failed.' }
Write-Ok 'frontend built'

# --- Smoke test: backend actually runs from the deployment -------------------

if (-not $SkipSmoke) {
    Write-Section 'Smoke test'

    $smokeCfg = $configs[0]
    $appDll = Join-Path $targetApp "bin\$smokeCfg\net10.0\StepFunctionsApp.dll"
    $stdoutLog = Join-Path $env:TEMP "stepflow-deploy-smoke-$([guid]::NewGuid().ToString('N')).log"
    $stderrLog = "$stdoutLog.err"

    $proc = Start-Process -FilePath 'dotnet' `
        -ArgumentList "bin\$smokeCfg\net10.0\StepFunctionsApp.dll" `
        -WorkingDirectory $targetApp `
        -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog

    $ready = $false
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) { break }
        try {
            $resp = Invoke-WebRequest -Uri 'http://localhost:5001/api/flows' -UseBasicParsing -TimeoutSec 3
            if ($resp.StatusCode -eq 200) { $ready = $true; break }
        } catch { Start-Sleep -Milliseconds 500 }
    }

    if ($ready) {
        Write-Ok "backend answered GET /api/flows (200) from $TargetDir"
    } else {
        $tail = if (Test-Path $stdoutLog) { (Get-Content $stdoutLog -Tail 15) -join "`n" } else { '<no log>' }
        $errTail = if (Test-Path $stderrLog) { (Get-Content $stderrLog -Tail 15) -join "`n" } else { '' }
        Write-Fail "backend did not become ready."
        Write-Host $tail
        Write-Host $errTail
        throw 'Smoke test failed.'
    }

    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    Remove-Item $stdoutLog, $stderrLog -Force -ErrorAction SilentlyContinue
}

# --- Optional ZIP -------------------------------------------------------------

if ($Zip) {
    Write-Section 'ZIP archive'

    if (-not $ZipPath) {
        $deployOut = Join-Path $repoRoot 'deploy'
        New-Item -ItemType Directory -Path $deployOut -Force | Out-Null
        $ZipPath = Join-Path $deployOut "stepflow-builder-$(Get-Date -Format 'yyyyMMdd-HHmmss').zip"
    }
    $zipDir = Split-Path $ZipPath -Parent
    if ($zipDir -and -not (Test-Path $zipDir)) { New-Item -ItemType Directory -Path $zipDir -Force | Out-Null }

    # Stage a clean tree (no bin/obj/node_modules/dist), then archive everything
    # including hidden items (.git) via ZipFile (Compress-Archive skips hidden dirs).
    $stage = Join-Path $env:TEMP "stepflow-deploy-zip-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $stageArgs = @($TargetDir, $stage, '/E')
    foreach ($d in $excludeDirs) { $stageArgs += "/XD"; $stageArgs += $d }
    $stageArgs += @('/XD', (Join-Path $TargetDir 'deploy'), '/R:1', '/W:1', '/NFL', '/NDL', '/NP', '/NJH')
    & robocopy @stageArgs | Out-Null
    $stageExit = $LASTEXITCODE
    if ($stageExit -ge 8) { throw "staging robocopy failed with exit code $stageExit." }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $ZipPath)
    Remove-Item $stage -Recurse -Force

    $zipSize = [math]::Round((Get-Item $ZipPath).Length / 1MB, 1)
    Write-Ok "$ZipPath ($zipSize MB)"
}

# --- Summary -------------------------------------------------------------------

Write-Section 'Deployment complete'

Write-Host "  Location : $TargetDir"
Write-Host "  Built    : $($configs -join ', ')"
Write-Host "  Start it : cd $TargetDir ; .\start.ps1"
Write-Host '             UI      http://localhost:3001'
Write-Host '             Backend http://localhost:5001'
if ($Zip) { Write-Host "  ZIP      : $ZipPath" }
Write-Host ''
