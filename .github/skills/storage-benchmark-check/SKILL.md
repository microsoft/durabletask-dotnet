---
name: storage-benchmark-check
description: Use whenever making potentially performance-impacting changes to src/AzureBlobStorage/, src/Worker/, src/Client/, or src/Abstractions/ (pipelining, checkpointing, serialization, locking, partitioning, inbox/outbox polling, memory bounds, or Azure Blob calls). Guides running the local Docker benchmark suite and comparing medians, ranges, HTTP call counts, and cost against the saved baseline.
---

# Storage Benchmark Regression Check

## When to Use

Invoke this skill whenever you change code that can affect throughput, latency, CPU usage, memory usage, or Azure Storage request count in:

- `src/AzureBlobStorage/` (execution loop, flush loop, partitioning, inbox/outbox, recovery, serialization, storage transport)
- `src/Worker/` or `src/Client/` (orchestration/activity execution, task scheduling, completion waiting)
- `src/Abstractions/` (history event types, `DataConverter`, or replay hot paths)

Do not skip this check for durability or concurrency fixes on hot paths — verify the tradeoff with real benchmark numbers.

## Step 1 — Run the Docker Benchmark Suite

From the repository root (requires .NET 10 SDK and Docker Desktop Linux containers):

```powershell
$outDir = Join-Path $env:TEMP "durabletask-bench-check"
if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
& benchmarks\StorageBenchmarks\run-benchmarks.ps1 `
    -Providers blob `
    -Iterations 5 `
    -SkipStorageLogAudit `
    -OutputDir $outDir
```

When comparing against DTFx or refreshing published documentation, run both providers interleaved (5 iterations):

```powershell
& benchmarks\StorageBenchmarks\run-benchmarks.ps1 `
    -Providers blob,dtfx `
    -Iterations 5 `
    -OutputDir benchmarks\StorageBenchmarks\results\beskar-interleaved-1k
```

## Step 2 — Compare Against Baseline

Compare the new `results.json` against `benchmarks/StorageBenchmarks/results/beskar-interleaved-1k/results.json` across both `hello-cities` and `fan-out` (1,000 instances each). **Always compare BOTH top-level summary metrics AND every per-operation REST bucket (`sampleOperationBreakdown`)**, because small background-polling regressions (such as extra `ListBlobs` or `GetBlobProperties` calls) can hide inside rounded `httpRequestsPerOrchestration` totals on 1,000-instance runs while becoming expensive $O(P)$ overhead at high partition counts:

```powershell
$base = Get-Content benchmarks\StorageBenchmarks\results\beskar-interleaved-1k\results.json -Raw | ConvertFrom-Json
$curr = Get-Content "$env:TEMP\durabletask-bench-check\results.json" -Raw | ConvertFrom-Json

foreach ($sc in @("hello-cities", "fan-out")) {
    $b = $base.summary | Where-Object { $_.scenario -eq $sc -and $_.provider -eq "azure-blob-v2" }
    $c = $curr.summary | Where-Object { $_.scenario -eq $sc -and $_.provider -eq "azure-blob-v2" }
    if (-not $b -or -not $c) { throw "Missing summary entry for scenario '$sc' / provider 'azure-blob-v2'." }
    Write-Host "=== $sc (azure-blob-v2) ==="
    Write-Host ("  Throughput: {0:F1} -> {1:F1} orch/s | p50: {2:F1} -> {3:F1}ms | p95: {4:F1} -> {5:F1}ms | CPU: {6:F2} -> {7:F2}s | RSS: {8:F1} -> {9:F1}MiB | HTTP/orch: {10:F2} -> {11:F2} | Cost/10k: `${12:F3} -> `${13:F3} | fails: {14}/{15}" -f `
        $b.orchestrationsPerSecond.median, $c.orchestrationsPerSecond.median,
        $b.latencyP50Ms.median, $c.latencyP50Ms.median,
        $b.latencyP95Ms.median, $c.latencyP95Ms.median,
        $b.cpuSeconds.median, $c.cpuSeconds.median,
        $b.peakWorkingSetMiB.median, $c.peakWorkingSetMiB.median,
        $b.httpRequestsPerOrchestration.median, $c.httpRequestsPerOrchestration.median,
        $b.costUsdPer10KOrchestrations.median, $c.costUsdPer10KOrchestrations.median,
        $c.totalFailedInstances, $c.totalValidationFailures)

    $allOps = @($b.sampleOperationBreakdown.operationName) + @($c.sampleOperationBreakdown.operationName) | Sort-Object -Unique
    foreach ($op in $allOps) {
        $bo = ($b.sampleOperationBreakdown | Where-Object { $_.operationName -eq $op } | Measure-Object -Property attempts -Sum).Sum
        $co = ($c.sampleOperationBreakdown | Where-Object { $_.operationName -eq $op } | Measure-Object -Property attempts -Sum).Sum
        $delta = $co - $bo
        $flag = if ($delta -gt 0) { " (+$delta)" } elseif ($delta -lt 0) { " ($delta)" } else { "" }
        Write-Host ("    {0,-22} {1,6} -> {2,6}{3}" -f $op, $bo, $co, $flag)
    }
}
```

Verify every item:

- **Errors**: `totalFailedInstances == 0` and `totalValidationFailures == 0`
- **Throughput (`orchestrationsPerSecond`)**: median and min–max range
- **Latency (`latencyP50Ms`, `latencyP95Ms`, `latencyP99Ms`)**: median and range
- **Resources (`cpuSeconds`, `peakWorkingSetMiB`)**: median and range
- **Storage traffic (`httpRequestsPerOrchestration`, `costUsdPer10KOrchestrations`, and `sampleOperationBreakdown`)**: verify hot-path HTTP calls stay near `6.0 / orch`, every completed orchestration finishes finalization (`SetBlobMetadata` = 1,000 per 1,000 completions), and **no individual REST verb** (especially `ListBlobs`, `PutBlob`, `AppendBlock`, or `GetBlob`) regressed unexpectedly.

## Step 3 — Act on Regressions

- If **any** REST operation bucket increases (even if `httpRequestsPerOrchestration` only moves by `+0.01`), explain why or fix the extra call before committing.
- Never trust a silent or empty comparison script output — assert that both baseline and current summary objects were found (`if (-not $b -or -not $c) { throw ... }`).
- If throughput drops or p95/CPU/RAM increases beyond run-to-run variation, identify the limiter and reconsider or optimize the change before committing.
- Clean up temporary `$env:TEMP\durabletask-bench-check` files after reporting results.
- If you refresh `benchmarks/StorageBenchmarks/results/`, update `docs/benchmarks.md` and `docs/images/benchmark-*.svg` so every published number matches the saved JSON.
