# Stops the preconic-ai service started by start.ps1.
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$pidFile = Join-Path $root ".run\ai-service.pid"

if (-not (Test-Path $pidFile)) {
    Write-Host "No PID file at $pidFile -- is it running? (check with: netstat -ano | findstr :8000)"
    exit 0
}

$procId = Get-Content $pidFile
$proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
if ($proc) {
    Stop-Process -Id $procId -Force
    Write-Host "Stopped PID $procId"
} else {
    Write-Host "PID $procId not running (stale PID file)"
}
Remove-Item $pidFile -ErrorAction SilentlyContinue
