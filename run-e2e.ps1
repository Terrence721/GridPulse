#!/usr/bin/env pwsh
# GridPulse E2E test runner
# 1. Starts console dev server (dotnet run --project src/AppHost) in background
# 2. Waits for it to be healthy at http://localhost:5107 (up to 120s)
# 3. Runs npx playwright test
# 4. Kills the dev server when done

Write-Host ">>> Starting console dev server (background)..."

# Start dotnet run in background from the GridPulse root, capture the process
$dotnet = Start-Process -FilePath "dotnet" -ArgumentList "run --project src\AppHost -c Release --no-build" -WorkingDirectory "C:\Users\Terre\source\repos\GridPulse" -PassThru -NoNewWindow

# We need the process ID to kill it later
$dotnetId = $dotnet.Id
Write-Host ">>> Console dev server PID: $dotnetId"

Write-Host ">>> Waiting for console at http://localhost:5107..."

$maxWaitSeconds = 120
$started = $false
$sw = [System.Diagnostics.Stopwatch]::StartNew()

while ($sw.Elapsed.TotalSeconds -lt $maxWaitSeconds) {
    try {
        $response = Invoke-RestMethod -Uri "http://localhost:5107/" -Method Get -TimeoutSec 5 -ErrorAction Stop
        $started = $true
        Write-Host ">>> Console is up (responded 200) after $($sw.Elapsed.TotalSeconds)s"
        break
    } catch {
        # Console not ready yet - continue waiting
    }
    Start-Sleep -Seconds 2
}

if (-not $started) {
    Write-Error ">>> Console did not become healthy within ${maxWaitSeconds}s"
    # Try to kill the dotnet process we started
    & Stop-Process -Id $dotnetId -ErrorAction SilentlyContinue
    exit 1
}

# Run playwright tests
Write-Host ">>> Running Playwright tests..."
$testResult = & npx playwright test

# Kill the dev server when tests are done
Write-Host ">>> shutting down console dev server (PID $dotnetId)..."
& Stop-Process -Id $dotnetId -ErrorAction SilentlyContinue

# Exit with test result code
exit $testResult