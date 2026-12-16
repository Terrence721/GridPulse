# DR export verification for GridPulse.
#
# Validates the directories the DR export scripts produce:
#   kafka-backups/<topic>-metadata.txt   (from kafka-topic-retention.ps1)
#   identity-secrets/<KEY>-<stamp>.txt   (from identity-key-rotation.ps1)
#
# Identity secret files are inspected by name and byte length only - their contents are
# live credentials and are NEVER printed. Best-effort by design, matching the DR scripts:
# with -RequireExports the job fails when expected files are missing; without it, a missing
# export (no live stack / no .env) is reported as a note, not an error.

param(
    [string]$RepoRoot,
    [switch]$RequireExports
)

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$envFile   = Join-Path $RepoRoot ".env"
$kafkaDir  = Join-Path $RepoRoot "kafka-backups"
$secretDir = Join-Path $RepoRoot "identity-secrets"

$problems = 0
$warnings = 0

function Test-FileNotEmpty {
    param([string]$Path)
    $info = Get-Item $Path
    return ($info.Length -gt 0)
}

# --- Kafka topic metadata ---
Write-Host "=== GridPulse DR Verify: Kafka topic metadata ===" -ForegroundColor Cyan
if (-not (Test-Path $kafkaDir)) {
    if ($RequireExports) {
        Write-Warning "  kafka-backups/ not found - no Kafka topic metadata was exported."
        $problems++
    }
    else {
        Write-Host "  kafka-backups/ not found (expected when no live Kafka container is present)" -ForegroundColor DarkYellow
    }
}
else {
    $files = @(Get-ChildItem -Path $kafkaDir -Filter '*-metadata.txt' -File)
    if ($files.Count -eq 0) {
        if ($RequireExports) {
            Write-Warning "  kafka-backups/ exists but has no *-metadata.txt files."
            $problems++
        }
        else {
            Write-Host "  kafka-backups/ has no *-metadata.txt files." -ForegroundColor DarkYellow
        }
    }
    else {
        foreach ($f in $files) {
            if (-not (Test-FileNotEmpty $f.FullName)) {
                Write-Warning "  $($f.Name): empty file"
                $problems++
                continue
            }
            # Read the content only to check the shape; it is topic metadata, not a secret.
            $content = Get-Content $f.FullName -Raw
            if ($content -match '(?i)Topic:|Partitions:|PartitionCount') {
                Write-Host "  $($f.Name): OK ($($f.Length) bytes, topic metadata)" -ForegroundColor Green
            }
            else {
                Write-Host "  $($f.Name): present but not recognizably Kafka topic metadata ($($f.Length) bytes)" -ForegroundColor DarkYellow
                $warnings++
            }
        }
    }
}

# --- Identity secrets ---
Write-Host "=== GridPulse DR Verify: Identity secrets ===" -ForegroundColor Cyan
if (-not (Test-Path $secretDir)) {
    if ($RequireExports) {
        Write-Warning "  identity-secrets/ not found - no Identity secrets were exported."
        $problems++
    }
    else {
        $why = if (Test-Path $envFile) { "no secret keys found in .env" } else { "no .env present" }
        Write-Host "  identity-secrets/ not found (expected: $why)" -ForegroundColor DarkYellow
    }
}
else {
    $files = @(Get-ChildItem -Path $secretDir -Filter '*.txt' -File)
    if ($files.Count -eq 0) {
        if ($RequireExports) {
            Write-Warning "  identity-secrets/ exists but has no .txt files."
            $problems++
        }
        else {
            Write-Host "  identity-secrets/ has no .txt files." -ForegroundColor DarkYellow
        }
    }
    else {
        foreach ($f in $files) {
            if (-not (Test-FileNotEmpty $f.FullName)) {
                Write-Warning "  $($f.Name): empty file"
                $problems++
            }
            else {
                # Report name + byte length only. The contents are live credentials and must
                # never appear in CI logs or a summary.
                Write-Host "  $($f.Name): OK ($($f.Length) bytes; contents not printed)" -ForegroundColor Green
            }
        }
    }
}

# --- Summary ---
Write-Host "=== DR Verify Summary ===" -ForegroundColor Cyan
if ($problems -gt 0) {
    Write-Host "  $problems problem(s) found." -ForegroundColor Red
    if ($RequireExports) {
        exit 1
    }
    Write-Host "  Best-effort mode: reporting but not failing the caller." -ForegroundColor DarkYellow
    exit 0
}

Write-Host "  All checks passed." -ForegroundColor Green
if ($warnings -gt 0) {
    Write-Host "  $warnings warning(s)." -ForegroundColor DarkYellow
}
exit 0
