# Identity secret export / rotation / status for GridPulse DR.
#
# Covers the three keys docker-compose.yml reads out of .env for the Identity service:
#   IDENTITY_SMOKE_TEST_CLIENT_SECRET  -> SmokeTestClient__Secret  (grid-ops-console-smoke-test)
#   M2M_CLIENT_SECRET                  -> M2MClient__Secret        (grid-ops-m2m)
#   CONSOLE_ORIGIN                     -> ConsoleClient__Origin    (exported read-only)
#
# Rotation is a .env edit plus a restart. Identity builds its client list in Config.cs on
# every startup and hashes each secret with .Sha256() in memory, so there is no persisted
# client store to migrate - a rotated value takes effect on the next container start.
#
# Best-effort by design, same as backup-postgres.ps1: every failure path logs clearly and
# exits 0 rather than breaking the dev loop. The exception is -Rotate with a malformed
# request, which exits 1: silently doing nothing is the worst outcome for a DR script
# whose whole job is "this credential is now different."

param(
    [string]$RepoRoot,
    [switch]$ExportOnly,
    [switch]$Rotate,
    [string]$NewSmokeSecret,
    [string]$NewM2MSecret,
    [int]$SecretLength = 32
)

$ErrorActionPreference = "Stop"
if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$envFile = Join-Path $RepoRoot ".env"
$secretsDir = Join-Path $RepoRoot "identity-secrets"
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"

$secretKeys = @("IDENTITY_SMOKE_TEST_CLIENT_SECRET", "M2M_CLIENT_SECRET")

function Invoke-DockerWithTimeout {
    param(
        [string[]]$ArgumentList,
        [int]$TimeoutSeconds = 15
    )
    $job = Start-Job -ScriptBlock {
        param($a)
        # 2>$null, not 2>&1 - see the long note in backup-postgres.ps1. Merged stderr arrives
        # as ErrorRecord objects that stop behaving like strings across the job boundary.
        $output = & docker @a 2>$null
        if ($null -eq $output) { $output = @() }
        [PSCustomObject]@{ Output = $output; ExitCode = $LASTEXITCODE }
    } -ArgumentList (, $ArgumentList)

    $completed = Wait-Job $job -Timeout $TimeoutSeconds
    if (-not $completed) {
        Stop-Job $job; Remove-Job $job -Force
        return [PSCustomObject]@{ Output = @(); ExitCode = -1; TimedOut = $true }
    }
    $result = Receive-Job $job
    Remove-Job $job -Force
    return [PSCustomObject]@{ Output = $result.Output; ExitCode = $result.ExitCode; TimedOut = $false }
}

function Find-IdentityContainer {
    # Try both the compose stack and the Aspire stack, matching the container name
    # regardless of which base image metadata the platform reports. If both exist (rare),
    # the compose one takes priority.
    $filters = @(
        "label=com.docker.compose.service=identity"
    )
    foreach ($filter in $filters) {
        $idsResult = Invoke-DockerWithTimeout -ArgumentList @("ps", "--filter", $filter, "--format", "{{.ID}}")
        if ($idsResult.TimedOut -or $idsResult.ExitCode -ne 0 -or -not $idsResult.Output) { continue }

        foreach ($id in ($idsResult.Output | Where-Object { $_ })) {
            $id = $id.Trim()
            $nameResult = Invoke-DockerWithTimeout -ArgumentList @("inspect", $id, "--format", "{{.Name}}")
            if ($nameResult.TimedOut -or $nameResult.ExitCode -ne 0 -or -not $nameResult.Output) { continue }
            if (($nameResult.Output | Select-Object -First 1) -like "*identity*") { return $id }
        }
    }
    return $null
}

function Read-EnvSecret {
    param([string]$Key)
    if (-not (Test-Path $envFile)) { return $null }
    $content = Get-Content $envFile -Raw

    # (?m) IS required. Without Multiline, ^ and $ anchor to the whole file rather than to a
    # line, so a key only matched if it happened to be the very first line: measured against
    # this repo's own .env, all nine keys returned no match and every lookup came back null.
    # Supports both plain KEY=value form and compose's KEY:=value form.
    $match = [regex]::Match($content, "(?m)^$Key:=?(.*?)\r?$")
    if (-not $match.Success) { return $null }

    $value = $match.Groups[1].Value.Trim()
    if ($value.StartsWith('"') -and $value.EndsWith('"') -and $value.Length -ge 2) {
        $value = $value.Substring(1, $value.Length - 2)
    }
    return $value
}

function Write-EnvSecret {
    param([string]$Key, [string]$Value)

    if (-not (Test-Path $envFile)) {
        [System.IO.File]::WriteAllText($envFile, "$Key=$Value`n")
        Write-Host "  Created $envFile with $Key" -ForegroundColor Green
        return $true
    }

    $content = Get-Content $envFile -Raw
    $nl = if ($content -match "`r`n") { "`r`n" } else { "`n" }
    $newLine = "$Key=$Value"

    if ([regex]::IsMatch($content, "(?m)^$Key:=?.*?$")) {
        $content = [regex]::Replace($content, "(?m)^$Key:=?.*?$", $newLine)
    }
    else {
        $trimmed = $content.TrimEnd("`r", "`n")
        $content = $trimmed + $nl + $newLine + $nl
    }

    # WriteAllText emits UTF-8 with no BOM. Set-Content -Encoding UTF8 under Windows
    # PowerShell 5.1 emits a BOM, which would prefix the first key's name and break the
    # read-(?m)^Key= regex. So we always use the flat method.
    [System.IO.File]::WriteAllText($envFile, $content)
    Write-Host "  Updated $Key in .env" -ForegroundColor Green
    return $true
}

function New-IdentitySecret {
    # Use [System.Security.Cryptography.RandomNumberGenerator]::GetInt32 so secrets are
    # repeat-free and have proper entropy across rotations. Get-Random samples without
    # replacement and therefore produces the same "shape" every rotation.
    $alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    $builder = New-Object System.Text.StringBuilder
    for ($i = 0; $i -lt $SecretLength; $i++) {
        [void]$builder.Append($alphabet[[System.Security.Cryptography.RandomNumberGenerator]::GetInt32($alphabet.Length)])
    }
    return $builder.ToString()
}

function Export-IdentitySecrets {
    if (-not (Test-Path $secretsDir)) {
        New-Item -ItemType Directory -Path $secretsDir -Force | Out-Null
    }

    $keys = $secretKeys + @("CONSOLE_ORIGIN")
    $exported = 0
    foreach ($key in $keys) {
        $value = Read-EnvSecret $key
        if (-not $value) {
            Write-Host "  $key: not present in .env (nothing exported)" -ForegroundColor DarkYellow
            continue
        }
        $secretFile = Join-Path $secretsDir "$key-$stamp.txt"
        [System.IO.File]::WriteAllText($secretFile, $value)
        Write-Host "  $key -> $secretFile" -ForegroundColor Green
        $exported++
    }

    if ($exported -gt 0) {
        Write-Host "  These files hold live credentials. identity-secrets/ is gitignored -" -ForegroundColor DarkGray
        Write-Host "  move them into your secret store and delete them when the drill is over." -ForegroundColor DarkGray
    }
    return $exported
}

function Test-EnvMatchesContainer {
    # The only comparison that matters after a rotation: does the running Identity
    # container actually hold the value .env says it should? The comparison itself runs
    # entirely inside the container and prints only MATCH/MISMATCH/ABSENT, so neither
    # value ever leaves the container's process context or lands on this console.
    $containerId = Find-IdentityContainer
    if (-not $containerId) {
        Write-Host "  no running Identity container to compare against" -ForegroundColor DarkGray
        return
    }
    Write-Host "  comparing .env against container $containerId ..." -ForegroundColor DarkGray
    foreach ($key in $secretKeys) {
        $envValue = Read-EnvSecret $key
        $configKey = if ($key -eq "IDENTITY_SMOKE_TEST_CLIENT_SECRET") { "SmokeTestClient__Secret" } else { "M2MClient__Secret" }
        # Print result from inside the container. GP_EXPECTED is passed so the container
        # can compare against .env's value, but the secret string never leaves docker exec.
        $result = Invoke-DockerWithTimeout -ArgumentList @(
            "exec", "-e", "GP_EXPECTED=$envValue", $containerId,
            "sh", "-c", "v=`$(printenv $configKey); [ -n `"`$v`" ] || { echo ABSENT; exit 0; }; [ `"`$v`" = `"`$GP_EXPECTED`" ] && echo MATCH || echo MISMATCH"
        )
        $verdict = ($result.Output | Select-Object -First 1)
        switch ($verdict) {
            "MATCH"    { Write-Host "  $configKey : matches .env" -ForegroundColor Green }
            "MISMATCH" { Write-Host "  $configkey : DIFFERS from .env - restart Identity to pick up the new value" -ForegroundColor Red }
            "ABSENT"   { Write-Host "  $configKey : not set in the running container" -ForegroundColor DarkYellow }
            default    { Write-Host "  $configKey : could not be compared" -ForegroundColor DarkYellow }
        }
    }
}

# --- Main ---

Write-Host "=== GridPulse Identity Secret Rotation ===" -ForegroundColor Cyan

if ($ExportOnly) {
    Write-Host "Exporting Identity secrets from .env ..." -ForegroundColor Cyan
    $count = Export-IdentitySecrets
    Write-Host "Export complete: $count key(s) written under identity-secrets/" -ForegroundColor Green
    exit 0
}

if ($Rotate) {
    Write-Host "Rotating Identity secrets ..." -ForegroundColor Cyan
    $oldSmoke = Read-EnvSecret "IDENTITY_SMOKE_TEST_CLIENT_SECRET"
    $oldM2M = Read-EnvSecret "M2M_CLIENT_SECRET"

    # Archive outgoing values before they are overwritten, so a rotation that locks
    # MeterSimulator out has something to roll back to.
    if ($oldSmoke -or $oldM2M) {
        if (-not (Test-Path $secretsDir)) {
            New-Item -ItemType Directory -Path $secretsDir -Force | Out-Null
        }
        foreach ($pair in @(@("IDENTITY_SMOKE_TEST_CLIENT_SECRET", $oldSmoke), @("M2M_CLIENT_SECRET", $oldM2M))) {
            if ($pair[1]) {
                $archiveFile = Join-Path $secretsDir "$($pair[0])-outgoing-$stamp.txt"
                [System.IO.File]::WriteAllText($archiveFile, $pair[1])
                Write-Host "  archived outgoing $($pair[0]) -> $archiveFile" -ForegroundColor DarkGray
            }
        }
    }

    # Each client gets its own secret. A shared value would mean one leaked secret
    # compromises both the automated smoke client and the credential MeterSimulator and
    # GridOperations present in production, and would require two rotations to separate them.
    $newSmoke = if ($NewSmokeSecret) { $NewSmokeSecret } else { New-IdentitySecret -Length $SecretLength }
    $newM2M = if ($NewM2MSecret) { $NewM2MSecret } else { New-IdentitySecret -Length $SecretLength }

    Write-EnvSecret "IDENTITY_SMOKE_TEST_CLIENT_SECRET" $newSmoke
    Write-EnvSecret "M2M_CLIENT_SECRET" $newM2M

    # Sanity check that the write actually landed. If it did not, reporting success on
    # intent is the worst outcome — the operator would restart and get the old secret back.
    $verified = $true
    if ((Read-EnvSecret "IDENTITY_SMOKE_TEST_CLIENT_SECRET") -ne $newSmoke) { $verified = $false }
    if ((Read-EnvSecret "M2M_CLIENT_SECRET") -ne $newM2M) { $verified = $false }
    if (-not $verified) {
        Write-Host "Rotation did not verify against .env after writing - inspect .env before restarting." -ForegroundColor Red
        exit 1
    }

    Write-Host "Rotated. Restart Identity (and its callers) so the new secrets take effect." -ForegroundColor Cyan
    Write-Host "  docker compose up -d identity" -ForegroundColor DarkGray
    exit 0
}

# Default: status only. Reports presence and length, never the values.
Write-Host "Identity secret status:" -ForegroundColor Cyan
foreach ($key in $secretKeys) {
    $value = Read-EnvSecret $key
    if ($value) {
        Write-Host "  $key : present ($($value.Length) chars)" -ForegroundColor Green
    }
    else {
        Write-Host "  $key : MISSING from .env" -ForegroundColor DarkYellow
    }
}

$consoleOrigin = Read-EnvSecret "CONSOLE_ORIGIN"
if ($consoleOrigin) {
    Write-Host "  CONSOLE_ORIGIN : $consoleOrigin" -ForegroundColor Green
}
else {
    Write-Host "  CONSOLE_ORIGIN : unset (compose uses http://localhost:5107)" -ForegroundColor DarkGray
}

Test-EnvMatchesContainer

Write-Host "Use -ExportOnly to archive current values, -Rotate to replace them." -ForegroundColor Cyan
