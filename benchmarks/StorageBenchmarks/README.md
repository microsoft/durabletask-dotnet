# Storage Benchmarks

This project compares `Microsoft.DurableTask.AzureBlobStorage` (v2) against Durable Task Framework (`Microsoft.Azure.DurableTask.AzureStorage` v2.9.1 + `Microsoft.Azure.DurableTask.Core` v3.11.2) on the same workloads and hardware budget.

## What it measures

- **Throughput**: orchestrations per second and activities per second.
- **Latency**: mean, p50, p95, and p99 end-to-end orchestration completion time.
- **CPU**: total process CPU seconds, CPU milliseconds per orchestration, and average CPU cores used.
- **Memory**: average and peak working set (RSS) and peak managed GC heap.
- **Storage traffic and cost**: every HTTP request classified by official Azure Storage REST operation name and Standard GPv2 billing category, including per-entity counting inside Table `$batch` transactions.
- **Correctness**: validates every orchestration output and verifies the exact count of executed activities inside the timed window.

## Scenarios

1. **`hello-cities`**: 5 sequential activities (`Tokyo`, `Seattle`, `London`, `Paris`, `Sydney`), comparable to the Netherite Hello Cities benchmark.
2. **`fan-out`**: `N` concurrent activities (default `10`; supports `10` to `100`) awaited with `Task.WhenAll` and summed.
3. **`entity-signals`** (`blob` / `dtfx`): `N` concurrent client `SignalEntity` calls (default `1,000`) across 16 counter entities, measuring batched drain and entity state commits.
4. **`entity-calls`** (`blob` / `dtfx`): `N` concurrent orchestrations (default `500`), each issuing 2 sequential two-way `CallEntity` operations (`Add(1)`, `Add(2)`).
5. **`entity-locked-transfers`** (`blob` / `dtfx`): `N` concurrent orchestrations (default `250`), each locking 2 of 16 shared account entities in canonical order, executing debit/credit calls, and verifying unlock completion and net-zero balance conservation.

Run the 5-iteration interleaved entity comparison against DTFx `AzureStorage`:

```powershell
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1 `
  -Providers blob,dtfx `
  -Scenarios entity-signals,entity-calls,entity-locked-transfers `
  -Iterations 5 `
  -SkipStorageLogAudit
```

## Prerequisites

- .NET 10 SDK
- Docker Desktop (Linux containers)

## Quick start (local Docker + Azurite)

Run from the repository root:

```powershell
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1
```

By default, the script:

1. Publishes `StorageBenchmarks` in `Release` mode and packages it into a local `mcr.microsoft.com/dotnet/runtime:10.0` container image.
2. Creates an isolated Docker bridge network.
3. For each run, starts three separate `mcr.microsoft.com/azure-storage/azurite:3.35.0` containers (`azurite-blob`, `azurite-queue`, `azurite-table`) so each storage service gets its own Node.js process and CPU core.
4. Runs 5 alternating iterations (`blob`, `dtfx`, `dtfx`, `blob`, ...) in fresh CPU- and memory-capped containers (`--cpus 4 --memory 2g`).
5. Runs a server-side Azurite access log verification pass (`100` instances per provider and scenario) to verify that all server-received requests match the client operation log.
6. Writes the full raw and aggregated report to `benchmarks/StorageBenchmarks/results/results.json`.

## Common options

```powershell
# Quick smoke test (1 iteration, 100 instances)
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1 -Iterations 1 -HelloCitiesInstances 100 -FanOutInstances 100 -WarmupInstances 10

# Wide fan-out scaling test (100 concurrent activities per orchestration)
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1 -Iterations 3 -Scenarios @("fan-out") -FanOutInstances 100 -FanOutCount 100 -WarmupInstances 10

# Skip image rebuild when re-running with different parameters
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1 -SkipBuild -Iterations 5
```

## Running against a real Azure Storage account

Set `BENCHMARK_STORAGE_CONNECTION_STRING` in your environment (avoid passing keys or SAS tokens via `--connection-string` on the command line) and run:

```powershell
$env:BENCHMARK_STORAGE_CONNECTION_STRING = "<your-connection-string>"
dotnet run --project benchmarks\StorageBenchmarks\StorageBenchmarks.csproj -c Release -- `
  --provider blob `
  --scenario hello-cities `
  --instances 100 `
  --warmup 10
```

Every run creates a unique container or task hub name and deletes it on exit.
