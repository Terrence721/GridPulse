#!/usr/bin/env pwsh
# Runs GridPulse's Playwright e2e suite (e2e/) against a live stack.
#
# The suite's globalSetup waits for the console dev server but never starts
# the stack itself - booting the full Aspire graph from the test runner OOMs
# a 16 GB host (see e2e/playwright.config.ts). This script closes that gap:
#
#   - If the console is already reachable (a live AppHost session, or
#     E2E_CONSOLE_URL pointing at one) it runs the suite against it and
#     leaves it alone: no start, no cleanup.
#   - Otherwise it builds and starts the AppHost in the background, waits
#     for the console to become healthy, runs the suite, then sweeps the
#     session's processes and containers with scripts\stop-app.ps1 - the
#     same cleanup run-app.ps1 uses. Only in this branch is anything
#     stopped.
#
# Playwright is launched as `node node_modules\@playwright\test\cli.js test
# -c e2e\playwright.config.ts`: the npx bin shim on this machine resolves
# that module to a path one level above node_modules and fails with
# "Cannot find module", so node with the explicit entry point is the
# reliable launcher.

param(
  # How long to wait for the console to come up (start mode only). A cold
  # bring-up of the full Aspire graph (DCP + containers + services + the
  # console's Yarn install) can take several minutes, so the default is 10
  # minutes rather than the 120s the suite's own globalSetup allows.
  [int]$ReadyTimeoutSeconds = 600
)

$ErrorActionPreference = "Stop"
# This script sits in the repo root (unlike scripts/*.ps1, whose $PSScriptRoot
# is one level below it), so the repo root is $PSScriptRoot itself.
$repoRoot = $PSScriptRoot
Set-Location $repoRoot

# The console dev server pins 5107 (strictPort in src/grid-ops-console/vite.config.ts).
# E2E_CONSOLE_URL can point the check at a different host/port; it is the same
# knob the suite's globalSetup reads, so both agree.
if ($env:E2E_CONSOLE_URL) { $consoleUrl = $env:E2E_CONSOLE_URL.TrimEnd('/') }
else { $consoleUrl = "http://localhost:5107" }

function Test-ConsoleUp {
  try {
    $response = Invoke-WebRequest -Uri $consoleUrl -Method Get -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop
    return $response.StatusCode -eq 200
  }
  catch {
    return $false
  }
}

$startedByScript = $false
$appHostProcess = $null

if (Test-ConsoleUp) {
  Write-Host ">>> Console already reachable at $consoleUrl - running the suite against the live session; no start, no cleanup." -ForegroundColor Cyan
}
else {
  Write-Host ">>> Console not reachable at $consoleUrl - starting the GridPulse AppHost..." -ForegroundColor Cyan
  $startedByScript = $true

  Write-Host ">>> Building src/AppHost/GridPulse.AppHost.csproj (Release)..."
  dotnet build src/AppHost/GridPulse.AppHost.csproj -c Release --nologo
  if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

  $logDir = Join-Path $repoRoot "e2e/test-results"
  New-Item -ItemType Directory -Path $logDir -Force | Out-Null
  $appHostLog = Join-Path $logDir "apphost.log"

  $appHostProcess = Start-Process -FilePath "dotnet" `
      -ArgumentList @("run", "--project", "src/AppHost/GridPulse.AppHost.csproj", "-c", "Release", "--no-build", "--no-launch-profile") `
      -WorkingDirectory $repoRoot -PassThru -NoNewWindow `
      -RedirectStandardOutput $appHostLog `
      -RedirectStandardError "$appHostLog.err"

  Write-Host ">>> AppHost started (PID $($appHostProcess.Id)); waiting up to ${ReadyTimeoutSeconds}s for $consoleUrl..."
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  $lastHeartbeat = 0.0
  $consoleUp = $false
  while ($sw.Elapsed.TotalSeconds -lt $ReadyTimeoutSeconds) {
    # A crashed launcher shouldn't burn the whole timeout waiting on a port
    # that will never open.
    if ($appHostProcess.HasExited) { break }
    if (Test-ConsoleUp) { $consoleUp = $true; break }
    # A cold bring-up (containers + Yarn install) can run several minutes;
    # heartbeat so the wait isn't mistaken for a hang.
    if ($sw.Elapsed.TotalSeconds - $lastHeartbeat -ge 30) {
      $lastHeartbeat = $sw.Elapsed.TotalSeconds
      Write-Host ">>> still waiting... $([math]::Floor($sw.Elapsed.TotalSeconds / 60))m done, log: e2e\test-results\apphost.log"
    }
    Start-Sleep -Seconds 2
  }

  if (-not $consoleUp) {
    Write-Warning ">>> Console did not become healthy within ${ReadyTimeoutSeconds}s."
    if (Test-Path $appHostLog) {
      Write-Host ">>> Last AppHost log lines:" -ForegroundColor Yellow
      Get-Content $appHostLog -Tail 30
    }
    # Tear down anything this run started so the failure leaves no orphans.
    try {
      & (Join-Path $repoRoot "scripts/stop-app.ps1")
    }
    catch {
      Write-Warning ">>> cleanup sweep failed: $($_.Exception.Message)"
    }
    exit 1
  }
  Write-Host ">>> Console is up after $([math]::Round($sw.Elapsed.TotalSeconds, 1))s."
}

# --- Run the suite ------------------------------------------------------------
$playwrightCli = Join-Path $repoRoot "node_modules/@playwright/test/cli.js"
$playwrightConfig = Join-Path $repoRoot "e2e/playwright.config.ts"

Write-Host ">>> Running Playwright e2e suite..."
$testExit = 0
try {
  node $playwrightCli test -c $playwrightConfig
  $testExit = $LASTEXITCODE
}
finally {
  # Only sweep in the branch that started the stack: stop the `dotnet run`
  # launcher first (its Aspire teardown takes the graph down with it), then
  # run the safety sweep that catches any orphaned dcp/service/container the
  # force-stop left behind. A session that was already running is never
  # touched.
  if ($startedByScript) {
    Write-Host ">>> Shutting down the AppHost session this script started (PID $($appHostProcess.Id))..."
    Stop-Process -Id $appHostProcess.Id -Force -ErrorAction SilentlyContinue
    try {
      & (Join-Path $repoRoot "scripts/stop-app.ps1")
    }
    catch {
      # A failed sweep must not mask the suite's own exit code - report it and
      # move on so the caller still sees whether the tests passed.
      Write-Warning ">>> post-run cleanup sweep failed: $($_.Exception.Message)"
    }
  }
}

exit $testExit
