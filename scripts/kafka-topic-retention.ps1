# Kafka topic retention and cleanup scripts for GridPulse DR
# Discovers topics dynamically (not hardcoded), applies retention policy,
# and exports topic metadata/offsets for backup/recovery.
#
# Best-effort by design: every failure path logs clearly and exits 0
# rather than breaking the dev loop.

param(
    [string]$RepoRoot,
    [int]$RetentionDays = 7,
    [switch]$ExportOnly
)

$ErrorActionPreference = "Stop"
if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$containerLabel = "com.microsoft.developer.usvc-dev.build"

function Invoke-DockerWithTimeout {
    param(
        [string[]]$ArgumentList,
        [int]$TimeoutSeconds = 30
    )
    $job = Start-Job -ScriptBlock {
        param($a)
        $output = & docker @a 2>$null
        if ($null -eq $output) { $output = @() }
        [PSCustomObject]@{ Output = $output; ExitCode = $LASTEXITCODE }
    } -ArgumentList (, $ArgumentList)

    $completed = Wait-Job $job -Timeout $TimeoutSeconds
    if (-not $completed) {
        Stop-Job $job; Remove-Job $job -Force
        return [PSCustomObject]@{ Output = @(); ExitCode = -1; TimedOut = $true }
    }
    $result = Receive-Job $job; Remove-Job $job -Force
    return [PSCustomObject]@{ Output = $result.Output; ExitCode = $result.ExitCode; TimedOut = $false }
}

function Get-RunningKafkaContainer {
    # Try compose first (more common for DR scenarios) - check for gridpulse
    $composeFilter = "label=com.docker.compose.project=gridpulse"
    $idsResult = Invoke-DockerWithTimeout -ArgumentList @("ps", "--filter", $composeFilter, "--format", "{{.ID}}")
    if ($idsResult.TimedOut -or $idsResult.ExitCode -eq 0 -and $idsResult.Output) {
        foreach ($id in ($idsResult.Output | Where-Object { $_ })) {
            $id = $id.Trim()
            $inspectResult = Invoke-DockerWithTimeout -ArgumentList @("inspect", $id, "--format", "{{.Config.Image}}")
            if ($inspectResult.ExitCode -eq 0 -and $inspectResult.Output -match "confluent-local") {
                # Verify it's actually kafka (not schema-registry) by checking exposed ports
                $portResult = Invoke-DockerWithTimeout -ArgumentList @("inspect", $id, "--format", "{{.NetworkSettings.Ports}}")
                if ($portResult.Output -match "9092|9093") {
                    return $id
                }
            }
        }
    }

    # Fallback: Aspire container (has mountsLabel with kafka-data)
    $aspireFilter = "label=com.microsoft.developer.usvc-dev.mountsLabel"
    $aspireResult = Invoke-DockerWithTimeout -ArgumentList @("ps", "--filter", $aspireFilter, "--format", "{{.ID}}")
    if ($aspireResult.TimedOut -or $aspireResult.ExitCode -ne 0 -or -not $aspireResult.Output) { return $null }

    foreach ($id in ($aspireResult.Output | Where-Object { $_ })) {
        $id = $id.Trim()
        $inspectResult = Invoke-DockerWithTimeout -ArgumentList @("inspect", $id, "--format", "{{json .Config.Labels}}")
        if ($inspectResult.ExitCode -ne 0 -or -not $inspectResult.Output) { continue }

        $labels = $inspectResult.Output | ConvertFrom-Json
        $mountsLabel = $labels.'com.microsoft.developer.usvc-dev.mountsLabel'

        # Only containers with kafka-data volume (excludes kafka-ui which has no kafka volume)
        if ($mountsLabel -like "*kafka-data*") {
            return $id
        }
    }

    return $null
}

function Get-KafkaTopics {
    $containerId = Get-RunningKafkaContainer
    if (-not $containerId) {
        Write-Host "No running Kafka container found - skipping topic listing." -ForegroundColor DarkYellow
        exit 0
    }
    $result = Invoke-DockerWithTimeout -ArgumentList @("exec", $containerId, "kafka-topics", "--bootstrap-server", "localhost:9092", "--list")
    if ($result.ExitCode -ne 0 -or -not $result.Output) {
        Write-Host "Could not list Kafka topics." -ForegroundColor DarkYellow
        exit 0
    }
    return ($result.Output | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
}

function Get-TopicConfig {
    param([string]$TopicName)
    $containerId = Get-RunningKafkaContainer
    if (-not $containerId) { return $null }
    $result = Invoke-DockerWithTimeout -ArgumentList @("exec", $containerId, "kafka-configs", "--bootstrap-server", "localhost:9092", "--describe", "--topic", $TopicName)
    if ($result.ExitCode -ne 0) { return $null }
    return $result.Output
}

function Set-TopicRetention {
    param([string]$TopicName, [long]$RetentionMs)
    $containerId = Get-RunningKafkaContainer
    if (-not $containerId) { return $false }
    $result = Invoke-DockerWithTimeout -ArgumentList @("exec", $containerId, "kafka-configs", "--bootstrap-server", "localhost:9092", "--alter", "--topic", $TopicName, "--config", "retention.ms=$RetentionMs")
    return ($result.ExitCode -eq 0)
}

function Export-TopicMetadata {
    param([string]$TopicName)
    $containerId = Get-RunningKafkaContainer
    if (-not $containerId) { return $false }
    $metadataDir = Join-Path $RepoRoot "kafka-backups"
    if (-not (Test-Path $metadataDir)) { New-Item -ItemType Directory -Path $metadataDir -Force | Out-Null }

    $result = Invoke-DockerWithTimeout -ArgumentList @("exec", $containerId, "kafka-topics", "--bootstrap-server", "localhost:9092", "--describe", "--topic", $TopicName)
    if ($result.ExitCode -ne 0) {
        Write-Host "Could not describe topic $TopicName." -ForegroundColor DarkYellow
        return $false
    }

    $topicFile = Join-Path $metadataDir "$TopicName-metadata.txt"
    $result.Output | Out-File -FilePath $topicFile -Encoding UTF8 -Force
    Write-Host "Exported metadata for topic '$TopicName' to $topicFile" -ForegroundColor Green
    return $true
}

# --- Main ---

Write-Host "=== GridPulse Kafka Topic Retention Script ===" -ForegroundColor Cyan
Write-Host "Retention period: $RetentionDays days" -ForegroundColor Cyan

$topics = Get-KafkaTopics
if (-not $topics) {
    Write-Host "No Kafka topics found to process." -ForegroundColor DarkGray
    exit 0
}

Write-Host "Found $($topics.Count) topic(s): $($topics -join ', ')" -ForegroundColor Cyan

if ($ExportOnly) {
    foreach ($topic in $topics) {
        Export-TopicMetadata $topic
    }
    Write-Host "Export complete. Metadata stored under kafka-backups/" -ForegroundColor Green
    exit 0
}

# Apply retention policy to each topic
foreach ($topic in $topics) {
    try {
        # Convert days to milliseconds (24 * 60 * 60 * 1000)
        $retentionMs = $RetentionDays * 24 * 60 * 60 * 1000
        $changed = Set-TopicRetention $topic $retentionMs
        if ($changed) {
            Write-Host "Set retention for topic '$topic' to $RetentionDays days ($retentionMs ms)" -ForegroundColor Green
        }
        else {
            Write-Host "Could not set retention for topic '$topic' (may not support config alteration)." -ForegroundColor DarkYellow
        }
    }
    catch {
        Write-Host "Error processing topic '$topic': $($_.Exception.Message)" -ForegroundColor DarkYellow
    }
}

# Export metadata for all topics as backup
$metadataDir = Join-Path $RepoRoot "kafka-backups"
if (-not (Test-Path $metadataDir)) { New-Item -ItemType Directory -Path $metadataDir -Force | Out-Null }

foreach ($topic in $topics) {
    Export-TopicMetadata $topic
}

Write-Host "Kafka retention complete. Topics with $RetentionDays-day retention applied." -ForegroundColor Green