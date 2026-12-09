# Start the StepFlow Builder binary deployment.
# No compilation, no Node.js, no git needed - runs the published executables directly.
# Usage: .\start-binary.ps1   (from the deployment root)
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$root    = $PSScriptRoot
$appDir  = Join-Path $root 'app'
$fakeDir = Join-Path $root 'fake-api'
$appExe  = Join-Path $appDir 'StepFunctionsApp.exe'
$fakeExe = Join-Path $fakeDir 'Stepflow-Builder-Tests.exe'

if (-not (Test-Path $appExe)) {
    throw "app\StepFunctionsApp.exe not found - this does not look like a binary deployment root."
}
$hasFakeApi = Test-Path $fakeExe

# Stop anything still listening on the deployment ports from a previous run.
foreach ($port in 5001, 5101, 5095) {
    Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty OwningProcess -Unique |
        ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
}
Start-Sleep -Seconds 1

Write-Host ''
Write-Host ' StepFlow Builder (binary)' -ForegroundColor Cyan
Write-Host ''

$procs = @(Start-Process -FilePath $appExe -WorkingDirectory $appDir -PassThru)
Write-Host ' Backend + UI window started' -ForegroundColor Green

if ($hasFakeApi) {
    $procs += Start-Process -FilePath $fakeExe -WorkingDirectory $fakeDir -PassThru
    Write-Host ' Fake API host window started' -ForegroundColor Green
} else {
    Write-Host ' [warn] fake-api\Stepflow-Builder-Tests.exe not found - starting backend only' -ForegroundColor Yellow
}

Write-Host ''
Write-Host ' UI + API : http://localhost:5001'
Write-Host ' MCP      : http://localhost:5001/mcp'
if ($hasFakeApi) { Write-Host ' Fake API : http://localhost:5095' }
Write-Host ''
Write-Host ' Each process runs in its own window. Ctrl+C here stops everything;'
Write-Host ' closing an individual window stops just that process.'
Write-Host ''

try {
    Wait-Process -Id $procs.Id -ErrorAction SilentlyContinue
} finally {
    foreach ($p in $procs) {
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
}