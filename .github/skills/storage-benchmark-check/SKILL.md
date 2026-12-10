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

Compare the new `results.json` against `benchmarks/StorageBenchmarks/results/beskar-interleaved-1k/results.json` across both `hello-cities` and `fan-out` (1,000 instances each):

- **Errors**: `totalFailedInstances == 0` and `totalValidationFailures == 0`
- **Throughput (`orchestrationsPerSecond`)**: median and min–max range
- **Latency (`latencyP50Ms`, `latencyP95Ms`, `latencyP99Ms`)**: median and range
- **Resources (`cpuTotalSeconds`, `peakWorkingSetMiB`)**: median and range
- **Storage traffic (`httpRequestsPerOrchestration`, `estimatedUsdPer10KOrchestrations`)**: verify hot-path HTTP calls stay near `6.0 / orch` and every completed orchestration finishes finalization (`SetBlobMetadata` = 1,000 per 1,000 completions)

## Step 3 — Act on Regressions

- If HTTP requests per orchestration increase, inspect `operationBreakdown` in `results.json` to find the extra REST call.
- If throughput drops or p95/CPU/RAM increases beyond run-to-run variation, identify the limiter and reconsider or optimize the change before committing.
- Clean up temporary `$env:TEMP\durabletask-bench-check` files after reporting results.
- If you refresh `benchmarks/StorageBenchmarks/results/`, update `docs/benchmarks.md` and `docs/images/benchmark-*.svg` so every published number matches the saved JSON.
