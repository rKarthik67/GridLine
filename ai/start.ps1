# Starts the preconic-ai FastAPI service for local (non-Docker) dev.
# Run from anywhere: powershell -File ai\start.ps1
# Logs go to ai\.run\ai-service.{out,err}.log; the process is detached so it keeps
# running after this script/terminal exits. Stop it with: ai\stop.ps1

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$venvPython = Join-Path $root ".venv\Scripts\python.exe"
$runDir = Join-Path $root ".run"
$pidFile = Join-Path $runDir "ai-service.pid"

if (-not (Test-Path $venvPython)) {
    Write-Error "No venv at $venvPython -- create one first:`n  cd ai`n  python -m venv .venv`n  .venv\Scripts\pip install -r requirements.txt"
    exit 1
}
if (-not (Test-Path (Join-Path $root ".env"))) {
    Write-Error "No ai\.env found. Copy ai\.env.example to ai\.env and fill in DATABASE_URL / AI_SHARED_SECRET / LLM_PROVIDER creds first."
    exit 1
}

New-Item -ItemType Directory -Force -Path $runDir | Out-Null

if (Test-Path $pidFile) {
    $existing = Get-Content $pidFile -ErrorAction SilentlyContinue
    if ($existing -and (Get-Process -Id $existing -ErrorAction SilentlyContinue)) {
        Write-Host "Already running (PID $existing). Nothing to do -- use stop.ps1 first to restart."
        exit 0
    }
}

$p = Start-Process -FilePath $venvPython `
    -ArgumentList "-m", "uvicorn", "app.main:app", "--host", "127.0.0.1", "--port", "8000" `
    -WorkingDirectory $root `
    -RedirectStandardOutput (Join-Path $runDir "ai-service.out.log") `
    -RedirectStandardError (Join-Path $runDir "ai-service.err.log") `
    -WindowStyle Hidden -PassThru

$p.Id | Out-File -FilePath $pidFile -Encoding ascii
Write-Host "Started preconic-ai (PID $($p.Id)) on http://127.0.0.1:8000 -- logs in $runDir"
Write-Host "First start downloads the embedding model (BAAI/bge-base-en-v1.5), can take a minute."
Write-Host "Check readiness with: curl http://127.0.0.1:8000/health"
