# Deploy StepFlow Builder as a stand-alone copy at a target location.
# Usage examples:
#   .\deploy.ps1                                  # -> C:\stepflow-builder, Debug+Release, smoke test
#   .\deploy.ps1 -TargetDir D:\sf -Configuration Release -Zip
#   .\deploy.ps1 -TargetDir C:\stepflow-builder -Clean -Zip
#   .\deploy.ps1 -Mode Binary -TargetDir C:\stepflow-app           # published runtimes only
#   .\deploy.ps1 -Mode Binary -SelfContained -Zip                  # target needs no .NET install
# Source mode: full working copy, started with the copied start.ps1 (backend :5001, UI :3001, fake API :5095).
# Binary mode: published executables only - no compile, no Node.js, no git needed at the target;
#              started with the copied start-binary.ps1 (UI + API :5001, fake API :5095).
#
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Where the stand-alone deployment is placed.
    [string]$TargetDir = 'C:\stepflow-builder',

    # Deployment mode:
    #   Source - full working copy at the target; it builds (dotnet + npm) and is started via start.ps1.
    #   Binary - published runtimes only (app\ + fake-api\ + start-binary.ps1); nothing to compile,
    #            no Node.js and no git repo needed at the target.
    [ValidateSet('Source', 'Binary')]
    [string]$Mode = 'Source',

    # Which .NET configurations to build at the target (Source mode only; Binary always publishes Release).
    [ValidateSet('Debug', 'Release', 'Both')]
    [string]$Configuration = 'Both',

    # Binary mode: target the win-x64 platform. Framework-dependent by default (the target
    # needs the .NET 10 runtime); -SelfContained bundles the runtime (~150 MB per app) so it
    # runs on any Windows x64 machine. Pinning the RID also prunes DuckDB's non-Windows
    # native bindings (~280 MB) from the output.
    [switch]$SelfContained,

    # Also produce a ZIP archive of the deployment. Source mode excludes regenerable output
    # (bin/obj/node_modules/dist) so the archive stays small; Binary archives the runtime tree as-is.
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
$configsLine = if ($Mode -eq 'Binary') { 'Release (publish)' } else { $configs -join ', ' }

if ($Mode -eq 'Binary' -and $PSBoundParameters.ContainsKey('Configuration')) {
    Write-Host '  [warn] -Configuration is ignored in Binary mode; the apps are published in Release.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host '  StepFlow Builder - Deployment' -ForegroundColor Cyan
Write-Host ''
Write-Host "  Repository : $repoRoot"
Write-Host "  Target     : $TargetDir"
Write-Host "  Mode       : $Mode"
Write-Host "  Configs    : $configsLine"
if ($Mode -eq 'Binary') { Write-Host "  Runtime    : win-x64, $(if ($SelfContained) { 'self-contained' } else { 'framework-dependent' })" }
Write-Host "  ZIP        : $(if ($Zip) { if ($ZipPath) { $ZipPath } else { '<repo>\deploy\stepflow-builder-<timestamp>.zip' } } else { 'no' })"

# --- Preflight: toolchain ----------------------------------------------------
Write-Section 'Preflight'

$dotnetVersion = (& dotnet --version 2>$null)
if (-not $dotnetVersion) { throw 'dotnet SDK not found on PATH. Install .NET SDK 10.' }
Write-Ok "dotnet SDK $dotnetVersion"
if ($dotnetVersion -notlike '10.*') {
    Write-Host '  [warn] Project targets net10.0; SDK 10.x expected.' -ForegroundColor Yellow
}

# The UI is built on the source machine in both modes (Binary copies dist\ into the app).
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

# --- Clean / create target ----------------------------------------------------

if ($Clean -and (Test-Path $TargetDir)) {
    Write-Host "  -Clean: deleting existing $TargetDir" -ForegroundColor Yellow
    Remove-Item $TargetDir -Recurse -Force
}
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

# --- Mode-specific deployment --------------------------------------------------

if ($Mode -eq 'Source') {

    # -- Ensure the local NuGet feed (demo solution restores from it) ----------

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

    # -- Copy source tree to target ---------------------------------------------

    Write-Section "Copy source -> $TargetDir"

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

    # -- Build at target ----------------------------------------------------------

    Write-Section 'Build (.NET)'

    $appDir = Join-Path $TargetDir 'StepFunctionsApp'
    $targetTests = Join-Path $appDir 'Stepflow-Builder-Tests'
    $targetDemos = Join-Path $TargetDir 'Stepflow-Components-Test\Stepflow-Components-Test.slnx'

    foreach ($cfg in $configs) {
        Write-Host "  Building $cfg ..." -ForegroundColor Yellow
        foreach ($proj in @($appDir, $targetTests, $targetDemos)) {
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

} else {

    # -- Binary mode: publish runtimes; the target compiles nothing --------------

    $appDir  = Join-Path $TargetDir 'app'
    $fakeDir = Join-Path $TargetDir 'fake-api'
    $publishRidArgs = @('-r', 'win-x64', '--self-contained', $(if ($SelfContained) { 'true' } else { 'false' }))

    Write-Section 'Build UI (source machine)'

    $uiSrc = Join-Path $repoRoot 'StepFlow-UI'
    if (-not (Test-Path (Join-Path $uiSrc 'node_modules'))) {
        Write-Host '  Installing frontend dependencies...' -ForegroundColor Yellow
        Push-Location $uiSrc
        & npm install
        $npmExit = $LASTEXITCODE
        Pop-Location
        if ($npmExit -ne 0) { throw 'npm install failed.' }
        Write-Ok 'npm install done'
    }
    Write-Host '  vite build...' -ForegroundColor Yellow
    Push-Location $uiSrc
    & npm run build
    $uiBuildExit = $LASTEXITCODE
    Pop-Location
    if ($uiBuildExit -ne 0) { throw 'npm run build failed.' }
    Write-Ok 'frontend built'

    Write-Section "Publish backend -> $appDir"

    & dotnet publish (Join-Path $repoRoot 'StepFunctionsApp\StepFunctionsApp.csproj') -c Release -o $appDir -v q @publishRidArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish (backend) failed.' }
    Write-Ok 'backend published'

    Write-Section 'Copy UI + runtime state into app'

    # UI build output -> app\dist, served by the backend at /. /MIR so stale assets go away.
    & robocopy (Join-Path $uiSrc 'dist') (Join-Path $appDir 'dist') /MIR /R:1 /W:1 /NFL /NDL /NP /NJH | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'copying UI dist failed.' }

    # Runtime state/config the app reads relative to its working directory.
    # Publish carries appsettings.json + wwwroot automatically; the rest is copied here.
    # /E (not /MIR) for state dirs: deployment-local runtime data is never deleted by a redeploy.
    $stateDirs  = @('workspace-data', 'eav-data', 'forms')
    $stateFiles = @(
        'rules.json', 'eav_registry.json', 'attribute_domains.json',
        'nzd_usd_exchange_rate.json', 'ssh_hosts.example.json'
    )
    foreach ($d in $stateDirs) {
        $src = Join-Path $repoRoot "StepFunctionsApp\$d"
        if (-not (Test-Path $src)) { continue }
        & robocopy $src (Join-Path $appDir $d) /E /R:1 /W:1 /NFL /NDL /NP /NJH | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "copying $d failed." }
    }
    foreach ($f in $stateFiles) {
        $src = Join-Path $repoRoot "StepFunctionsApp\$f"
        if (Test-Path $src) { Copy-Item $src (Join-Path $appDir $f) -Force }
    }
    Write-Ok 'UI + runtime state copied'

    Write-Section "Publish fake API host -> $fakeDir"

    & dotnet publish (Join-Path $repoRoot 'StepFunctionsApp\Stepflow-Builder-Tests\Stepflow-Builder-Tests.csproj') -c Release -o $fakeDir -v q @publishRidArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish (fake API host) failed.' }

    Copy-Item (Join-Path $repoRoot 'start-binary.ps1') (Join-Path $TargetDir 'start-binary.ps1') -Force
    Write-Ok 'fake API host published; start-binary.ps1 copied'
}

# --- Smoke test: the deployed app actually runs --------------------------------

if (-not $SkipSmoke) {
    Write-Section 'Smoke test'

    $stdoutLog = Join-Path $env:TEMP "stepflow-deploy-smoke-$([guid]::NewGuid().ToString('N')).log"
    $stderrLog = "$stdoutLog.err"

    if ($Mode -eq 'Source') {
        $smokeCfg = $configs[0]
        $proc = Start-Process -FilePath 'dotnet' `
            -ArgumentList "bin\$smokeCfg\net10.0\StepFunctionsApp.dll" `
            -WorkingDirectory $appDir `
            -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog
    } else {
        $proc = Start-Process -FilePath (Join-Path $appDir 'StepFunctionsApp.exe') `
            -WorkingDirectory $appDir `
            -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog
    }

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

        # Binary deployments serve the built UI from the backend at /.
        if ($Mode -eq 'Binary') {
            try {
                $uiResp = Invoke-WebRequest -Uri 'http://localhost:5001/' -UseBasicParsing -TimeoutSec 5
                if ($uiResp.StatusCode -ne 200 -or $uiResp.Headers['Content-Type'] -notlike 'text/html*') {
                    throw "unexpected response ($($uiResp.StatusCode), $($uiResp.Headers['Content-Type']))"
                }
                Write-Ok 'backend serves the built UI at / (200, text/html)'
            } catch {
                Write-Fail "UI root check failed: $_"
                throw 'Smoke test failed.'
            }
        }
    } else {
        $tail = if (Test-Path $stdoutLog) { (Get-Content $stdoutLog -Tail 15) -join "`n" } else { '<no log>' }
        $errTail = if (Test-Path $stderrLog) { (Get-Content $stderrLog -Tail 15) -join '' } else { '' }
        Write-Fail 'backend did not become ready.'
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

    # Stage a clean tree, then archive everything via ZipFile (Compress-Archive skips hidden dirs).
    # Source mode excludes regenerable output; Binary archives the runtime tree (minus runtime logs).
    $stage = Join-Path $env:TEMP "stepflow-deploy-zip-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $stageArgs = @($TargetDir, $stage, '/E')
    if ($Mode -eq 'Source') {
        foreach ($d in $excludeDirs) { $stageArgs += "/XD"; $stageArgs += $d }
        $stageArgs += @('/XD', (Join-Path $TargetDir 'deploy'))
    } else {
        $stageArgs += @('/XD', 'logs')
    }
    $stageArgs += @('/R:1', '/W:1', '/NFL', '/NDL', '/NP', '/NJH')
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
if ($Mode -eq 'Source') {
    Write-Host "  Built    : $($configs -join ', ')"
    Write-Host "  Start it : cd $TargetDir ; .\start.ps1"
    Write-Host '             UI      http://localhost:3001'
    Write-Host '             Backend http://localhost:5001'
} else {
    $runtimeNote = if ($SelfContained) { 'self-contained win-x64 - no .NET install needed' } else { 'framework-dependent win-x64 - .NET 10 runtime required' }
    Write-Host "  Mode     : Binary (Release publish; $runtimeNote)"
    Write-Host "  Start it : cd $TargetDir ; .\start-binary.ps1"
    Write-Host '             UI + API http://localhost:5001'
    Write-Host '             Fake API http://localhost:5095'
    Write-Host '             (no compile, no Node.js, no git needed at the target)'
}
if ($Zip) { Write-Host "  ZIP      : $ZipPath" }
Write-Host ''