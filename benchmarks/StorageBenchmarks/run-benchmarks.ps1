<#
.SYNOPSIS
    Runs reproducible local Docker benchmarks comparing Microsoft.DurableTask.AzureBlobStorage (v2)
    against DTFx (Microsoft.Azure.DurableTask.AzureStorage) on Azurite.

.DESCRIPTION
    Starts an isolated Docker bridge network and a fixed-resource Azurite container, builds the
    Release benchmark container image, and executes alternating trials (blob, dtfx, ...) in fresh
    CPU- and memory-capped containers. Also runs a server-side Azurite access log audit pass to
    verify storage operation counts and Azure Storage GPv2 transaction cost estimates.
#>
[CmdletBinding()]
param(
    [int]$Iterations = 5,
    [int]$HelloCitiesInstances = 1000,
    [int]$FanOutInstances = 1000,
    [int]$EntitySignalsInstances = 1000,
    [int]$EntityCallsInstances = 500,
    [int]$EntityLockedTransfersInstances = 250,
    [int]$FanOutCount = 10,
    [int]$WarmupInstances = 50,
    [int]$MaxInFlight = 64,
    [int]$MaxConcurrentOrchestrations = 64,
    [int]$MaxConcurrentActivities = 128,
    [int]$DtfxPartitions = 4,
    [bool]$DtfxExtendedSessions = $true,
    [int]$DtfxMaxQueuePollingMs = 100,
    [int]$DtfxStatusPollMs = 1000,
    [int]$RunnerCpus = 4,
    [string]$RunnerMemory = "2g",
    [int]$AzuriteCpus = 4,
    [string]$AzuriteMemory = "2g",
    [string]$AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.35.0",
    [string[]]$Scenarios = @("hello-cities", "fan-out"),
    [string[]]$Providers = @("blob", "dtfx"),
    [string]$OutputDir = "",
    [switch]$SkipBuild,
    [switch]$SkipStorageLogAudit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = (Resolve-Path (Join-Path $scriptDir "..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $scriptDir "results"
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$imageTag = "durabletask-storage-benchmarks:local"
$runStamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss")
$networkName = "dt-bench-net-$runStamp"
$azuritePrefix = "dt-bench-az-$runStamp"

# Standard Azurite well-known emulator key pointing at three dedicated service containers
# (azurite-blob, azurite-queue, azurite-table) so each service gets its own Node.js event loop and CPU core.
$azuriteAccountKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw=="

function Get-AzuriteConnectionString {
    param([string]$Prefix)
    return "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=$azuriteAccountKey;BlobEndpoint=http://${Prefix}-blob:10000/devstoreaccount1;QueueEndpoint=http://${Prefix}-queue:10001/devstoreaccount1;TableEndpoint=http://${Prefix}-table:10002/devstoreaccount1;"
}

function Invoke-Docker {
    param([string[]]$DockerArgs)
    $output = & docker @DockerArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "docker $($DockerArgs -join ' ') failed (exit $LASTEXITCODE):`n$($output -join "`n")"
    }
    return $output
}

function Start-AzuriteServices {
    param([string]$Prefix, [bool]$Silent)

    $services = @(
        @{ Name = "$Prefix-blob";  Bin = "azurite-blob";  HostFlag = "--blobHost";  Extra = @("--inMemoryPersistence") },
        @{ Name = "$Prefix-queue"; Bin = "azurite-queue"; HostFlag = "--queueHost"; Extra = @() },
        @{ Name = "$Prefix-table"; Bin = "azurite-table"; HostFlag = "--tableHost"; Extra = @() }
    )

    foreach ($svc in $services) {
        $cmdArgs = @(
            "run", "-d", "--rm",
            "--name", $svc.Name,
            "--network", $networkName,
            "--cpus", "$AzuriteCpus",
            "--memory", $AzuriteMemory,
            $AzuriteImage,
            $svc.Bin,
            $svc.HostFlag, "0.0.0.0",
            "--skipApiVersionCheck",
            "--disableTelemetry"
        ) + $svc.Extra
        if ($Silent) {
            $cmdArgs += "--silent"
        }

        Invoke-Docker -DockerArgs $cmdArgs | Out-Null
    }

    # Wait until all three service containers are running and listening.
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        $allUp = $true
        foreach ($svc in $services) {
            $running = & docker inspect -f "{{.State.Running}}" $svc.Name 2>$null
            if ($running -ne "true") { $allUp = $false; break }
        }
        if ($allUp) {
            Start-Sleep -Milliseconds 600
            return
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Azurite service containers for '$Prefix' did not start."
}

function Stop-AzuriteServices {
    param([string]$Prefix)
    if ([string]::IsNullOrWhiteSpace($Prefix)) { return }
    foreach ($suffix in @("blob", "queue", "table")) {
        & docker rm -f "$Prefix-$suffix" 2>$null | Out-Null
    }
}

function Get-Median {
    param([double[]]$Values)
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return 0.0 }
    $mid = [int][Math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2 -eq 1) {
        return [double]$sorted[$mid]
    }
    return ([double]$sorted[$mid - 1] + [double]$sorted[$mid]) / 2.0
}

function Get-Stats {
    param([double[]]$Values)
    $sorted = @($Values | Sort-Object)
    return [ordered]@{
        median = [Math]::Round((Get-Median -Values $sorted), 3)
        min    = [Math]::Round([double]$sorted[0], 3)
        max    = [Math]::Round([double]$sorted[$sorted.Count - 1], 3)
    }
}

function Count-AzuriteServiceLog {
    param([string[]]$Lines)
    $count = 0
    $regex = [regex]'^\S+\s+-\s+-\s+\[[^\]]+\]\s+"[A-Z]+\s+\S+\s+HTTP/[^"]+"\s+\d{3}'
    foreach ($line in $Lines) {
        if ($regex.IsMatch($line)) { $count++ }
    }
    return $count
}

function Invoke-BenchmarkContainer {
    param(
        [string]$Provider,
        [string]$Scenario,
        [int]$Instances,
        [int]$Warmup,
        [string]$HubName,
        [string]$TargetConnectionString
    )

    $containerName = "dt-bench-run-$Provider-$Scenario-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    $prevConnEnv = $env:BENCHMARK_STORAGE_CONNECTION_STRING
    $env:BENCHMARK_STORAGE_CONNECTION_STRING = $TargetConnectionString
    $dockerArgs = @(
        "run", "--rm",
        "--name", $containerName,
        "--network", $networkName,
        "--cpus", "$RunnerCpus",
        "--memory", $RunnerMemory,
        "-e", "BENCHMARK_STORAGE_CONNECTION_STRING",
        $imageTag,
        "--provider", $Provider,
        "--scenario", $Scenario,
        "--hub", $HubName,
        "--instances", "$Instances",
        "--warmup", "$Warmup",
        "--fanout", "$FanOutCount",
        "--in-flight", "$MaxInFlight",
        "--max-orchestrations", "$MaxConcurrentOrchestrations",
        "--max-activities", "$MaxConcurrentActivities",
        "--dtfx-partitions", "$DtfxPartitions",
        "--dtfx-extended-sessions", "$DtfxExtendedSessions",
        "--dtfx-max-poll-ms", "$DtfxMaxQueuePollingMs",
        "--dtfx-status-poll-ms", "$DtfxStatusPollMs"
    )

    try {
        $stdout = & docker @dockerArgs
        $exitCode = $LASTEXITCODE
    }
    finally {
        $env:BENCHMARK_STORAGE_CONNECTION_STRING = $prevConnEnv
    }
    if ($exitCode -ne 0) {
        throw "Benchmark container failed (provider=$Provider, scenario=$Scenario, exit=$exitCode):`n$($stdout -join "`n")"
    }

    $jsonText = ($stdout -join "`n").Trim()
    return ($jsonText | ConvertFrom-Json)
}

try {
    if (-not $SkipBuild) {
        $publishDir = Join-Path $scriptDir "publish"
        if (Test-Path $publishDir) {
            Remove-Item -Path $publishDir -Recurse -Force
        }

        Write-Host "Publishing StorageBenchmarks (Release)..." -ForegroundColor Cyan
        & dotnet publish (Join-Path $scriptDir "StorageBenchmarks.csproj") -c Release -o $publishDir --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }

        Write-Host "Building Docker runtime image '$imageTag'..." -ForegroundColor Cyan
        & docker build --load -f (Join-Path $scriptDir "Dockerfile") -t $imageTag $scriptDir
        if ($LASTEXITCODE -ne 0) {
            throw "Docker image build failed with exit code $LASTEXITCODE."
        }
    }

    Write-Host "Creating isolated Docker network '$networkName'..." -ForegroundColor Cyan
    Invoke-Docker -DockerArgs @("network", "create", $networkName) | Out-Null

    $allRuns = [System.Collections.Generic.List[object]]::new()
    $logAudits = [System.Collections.Generic.List[object]]::new()

    foreach ($scenario in $Scenarios) {
        $instances = switch ($scenario) {
            "hello-cities"            { $HelloCitiesInstances }
            "fan-out"                 { $FanOutInstances }
            "entity-signals"          { $EntitySignalsInstances }
            "entity-calls"            { $EntityCallsInstances }
            "entity-locked-transfers" { $EntityLockedTransfersInstances }
            default                   { $FanOutInstances }
        }
        Write-Host ""
        Write-Host "=== Scenario: $scenario (instances=$instances, fanOut=$FanOutCount, iterations=$Iterations) ===" -ForegroundColor Yellow

        for ($iter = 1; $iter -le $Iterations; $iter++) {
            # Alternate provider order every iteration to eliminate drift bias.
            $order = if ($Providers.Count -gt 1 -and $iter % 2 -eq 0) {
                $rev = [string[]]$Providers.Clone()
                [Array]::Reverse($rev)
                $rev
            } else {
                $Providers
            }

            foreach ($provider in $order) {
                $hub = "b$($iter)$($provider.Substring(0,1))$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
                Write-Host ("  [iter {0}/{1}] provider={2,-4} starting fresh Azurite..." -f $iter, $Iterations, $provider) -NoNewline

                # Fresh 3-container Azurite cluster per run ensures clean state and dedicated CPU cores per service.
                $connectionString = Get-AzuriteConnectionString -Prefix $azuritePrefix
                Start-AzuriteServices -Prefix $azuritePrefix -Silent $true
                try {
                    $result = Invoke-BenchmarkContainer `
                        -Provider $provider `
                        -Scenario $scenario `
                        -Instances $instances `
                        -Warmup $WarmupInstances `
                        -HubName $hub `
                        -TargetConnectionString $connectionString

                    $result | Add-Member -NotePropertyName "iteration" -NotePropertyValue $iter
                    $allRuns.Add($result)

                    Write-Host (" {0,7:N1} orch/s | p50 {1,6:N1}ms | p95 {2,6:N1}ms | CPU {3,5:N2}s | PeakRSS {4,5:N1}MiB | HTTP {5,6:N0} | Cost/10k `${6:N4}" -f `
                        $result.orchestrationsPerSecond,
                        $result.latency.p50Ms,
                        $result.latency.p95Ms,
                        $result.resources.cpuSeconds,
                        $result.resources.peakWorkingSetMiB,
                        $result.traffic.totalAttempts,
                        $result.estimatedCost.usdPer10KOrchestrations)
                }
                finally {
                    Stop-AzuriteServices -Prefix $azuritePrefix
                }
            }
        }

        if (-not $SkipStorageLogAudit) {
            Write-Host "  Running server-side Azurite access log verification pass (100 instances, 0 warmup)..." -ForegroundColor Cyan
            foreach ($provider in $Providers) {
                $auditPrefix = "dt-audit-$runStamp-$provider"
                $auditConn = Get-AzuriteConnectionString -Prefix $auditPrefix
                $hub = "audit$($provider.Substring(0,1))$([Guid]::NewGuid().ToString('N').Substring(0, 6))"

                Start-AzuriteServices -Prefix $auditPrefix -Silent $false
                try {
                    $auditResult = Invoke-BenchmarkContainer `
                        -Provider $provider `
                        -Scenario $scenario `
                        -Instances 100 `
                        -Warmup 0 `
                        -HubName $hub `
                        -TargetConnectionString $auditConn

                    $blobLogs = & docker logs "$auditPrefix-blob" 2>&1
                    $queueLogs = & docker logs "$auditPrefix-queue" 2>&1
                    $tableLogs = & docker logs "$auditPrefix-table" 2>&1

                    $blobCount = Count-AzuriteServiceLog -Lines $blobLogs
                    $queueCount = Count-AzuriteServiceLog -Lines $queueLogs
                    $tableCount = Count-AzuriteServiceLog -Lines $tableLogs
                    $totalCount = $blobCount + $queueCount + $tableCount

                    $logFile = Join-Path $OutputDir "azurite-access-$scenario-$provider.log"
                    @("=== BLOB ($blobCount) ===") + $blobLogs + @("=== QUEUE ($queueCount) ===") + $queueLogs + @("=== TABLE ($tableCount) ===") + $tableLogs |
                        Out-File -FilePath $logFile -Encoding utf8

                    $logAudits.Add([ordered]@{
                        scenario                   = $scenario
                        provider                   = $auditResult.provider
                        instances                  = 100
                        clientTimedHttpAttempts    = $auditResult.traffic.totalAttempts
                        clientTimedBillableOps     = $auditResult.traffic.totalBillableOperations
                        azuriteTotalLoggedRequests = $totalCount
                        azuriteServiceBreakdown    = [ordered]@{
                            blob  = $blobCount
                            queue = $queueCount
                            table = $tableCount
                        }
                        # Azurite logs include container/table/queue setup + teardown calls outside the timed window.
                        overheadOutsideTimedWindow = $totalCount - $auditResult.traffic.totalAttempts
                        clientOperationBuckets     = $auditResult.traffic.buckets
                        estimatedCostPer10KUsd     = $auditResult.estimatedCost.usdPer10KOrchestrations
                        logFile                    = (Split-Path -Leaf $logFile)
                    })

                    Write-Host ("    audit {0,-18}: timed HTTP={1,6:N0} | billable ops={2,6:N0} | Azurite server total={3,6:N0} (blob={4}, queue={5}, table={6}; setup+cleanup delta={7})" -f `
                        $auditResult.provider,
                        $auditResult.traffic.totalAttempts,
                        $auditResult.traffic.totalBillableOperations,
                        $totalCount,
                        $blobCount,
                        $queueCount,
                        $tableCount,
                        ($totalCount - $auditResult.traffic.totalAttempts))
                }
                finally {
                    Stop-AzuriteServices -Prefix $auditPrefix
                }
            }
        }
    }

    # Build summary aggregates (median + min/max range) per scenario and provider.
    $summary = [System.Collections.Generic.List[object]]::new()
    foreach ($scenario in $Scenarios) {
        foreach ($providerName in @("azure-blob-v2", "azure-blob-v2-inbox", "dtfx-azurestorage")) {
            $runs = @($allRuns | Where-Object { $_.scenario -eq $scenario -and $_.provider -eq $providerName })
            if ($runs.Count -eq 0) { continue }

            $summary.Add([ordered]@{
                scenario                     = $scenario
                provider                     = $providerName
                iterations                   = $runs.Count
                instancesPerRun              = $runs[0].instances
                activitiesPerInstance        = $runs[0].expectedActivitiesPerInstance
                totalFailedInstances         = ($runs | Measure-Object -Property failedInstances -Sum).Sum
                totalValidationFailures      = ($runs | Measure-Object -Property validationFailures -Sum).Sum
                orchestrationsPerSecond      = Get-Stats -Values @($runs | ForEach-Object { [double]$_.orchestrationsPerSecond })
                activitiesPerSecond          = Get-Stats -Values @($runs | ForEach-Object { [double]$_.activitiesPerSecond })
                elapsedSeconds               = Get-Stats -Values @($runs | ForEach-Object { [double]$_.elapsedSeconds })
                latencyMeanMs                = Get-Stats -Values @($runs | ForEach-Object { [double]$_.latency.meanMs })
                latencyP50Ms                 = Get-Stats -Values @($runs | ForEach-Object { [double]$_.latency.p50Ms })
                latencyP95Ms                 = Get-Stats -Values @($runs | ForEach-Object { [double]$_.latency.p95Ms })
                latencyP99Ms                 = Get-Stats -Values @($runs | ForEach-Object { [double]$_.latency.p99Ms })
                cpuSeconds                   = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.cpuSeconds })
                cpuMsPerOrchestration        = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.cpuMsPerOrchestration })
                avgCpuCoresUsed              = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.avgCpuCoresUsed })
                avgWorkingSetMiB             = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.avgWorkingSetMiB })
                peakWorkingSetMiB            = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.peakWorkingSetMiB })
                peakManagedHeapMiB           = Get-Stats -Values @($runs | ForEach-Object { [double]$_.resources.peakManagedHeapMiB })
                httpRequestsPerOrchestration = Get-Stats -Values @($runs | ForEach-Object { [double]$_.httpRequestsPerOrchestration })
                totalHttpAttempts            = Get-Stats -Values @($runs | ForEach-Object { [double]$_.traffic.totalAttempts })
                totalBillableOperations      = Get-Stats -Values @($runs | ForEach-Object { [double]$_.traffic.totalBillableOperations })
                costUsdPer10KOrchestrations  = Get-Stats -Values @($runs | ForEach-Object { [double]$_.estimatedCost.usdPer10KOrchestrations })
                costUsdPer1MOrchestrations   = Get-Stats -Values @($runs | ForEach-Object { [double]$_.estimatedCost.usdPer1MOrchestrations })
                sampleOperationBreakdown     = $runs[0].traffic.buckets
            })
        }
    }

    $report = [ordered]@{
        generatedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
        environment    = [ordered]@{
            azuriteImage              = $AzuriteImage
            runnerCpus                = $RunnerCpus
            runnerMemory              = $RunnerMemory
            azuriteCpus               = $AzuriteCpus
            azuriteMemory             = $AzuriteMemory
            iterations                = $Iterations
            helloCitiesInstances      = $HelloCitiesInstances
            fanOutInstances           = $FanOutInstances
            fanOutCount               = $FanOutCount
            warmupInstances           = $WarmupInstances
            maxInFlight               = $MaxInFlight
            maxConcurrentOrchestrations = $MaxConcurrentOrchestrations
            maxConcurrentActivities   = $MaxConcurrentActivities
            dtfxPartitions            = $DtfxPartitions
            dtfxExtendedSessions      = $DtfxExtendedSessions
            dtfxMaxQueuePollingMs     = $DtfxMaxQueuePollingMs
            dtfxStatusPollMs          = $DtfxStatusPollMs
        }
        summary        = $summary
        storageLogAudits = $logAudits
        runs           = $allRuns
    }

    $resultsFile = Join-Path $OutputDir "results.json"
    $report | ConvertTo-Json -Depth 10 | Out-File -FilePath $resultsFile -Encoding utf8

    Write-Host ""
    Write-Host "Saved full benchmark report to: $resultsFile" -ForegroundColor Green
}
finally {
    Stop-AzuriteServices -Prefix $azuritePrefix
    & docker network rm $networkName 2>$null | Out-Null
}
