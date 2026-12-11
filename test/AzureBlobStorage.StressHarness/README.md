# Azure Blob Storage Stress Harness

`AzureBlobStorage.StressHarness` is a standalone console harness that tests `Microsoft.DurableTask.AzureBlobStorage` under sustained multi-worker load, worker failover restarts, and active Time-to-Live (TTL) auto-purge.

It runs against local Azurite or a real Azure Storage account.

## Objectives

The harness verifies six invariants that short unit tests do not cover:

1. **Bounded memory and flat plateau:** During steady state (after elapsed time exceeds `TimeToLive`), managed heap size, working set, and `instances/` blob counts stay bounded instead of growing without limit.
2. **Zero storage leaks after drain:** After load stops and `max(TTL) + SweepInterval + grace` passes, the harness inspects the container and asserts:
   - `active/` contains `0` blobs.
   - `inbox/` contains `0` blobs.
   - `instances/` contains `0` blobs, except for terminal statuses explicitly configured with `infinite` TTL (where every remaining blob is verified to have the expected status and no `expiresat` metadata).
3. **Zero lost or wrong orchestrations:** Every scheduled orchestration must finish with the exact expected terminal status and output within `--orchestration-timeout`.
4. **Foreground latency protection:** The harness splits latency percentiles (p50, p95, p99) into **Quiet** (before purging starts) and **ActivePurge** (while deletes and Partition 0 sweeps run) so you can verify that auto-purge and HTTP `429`/`503` backoff do not starve foreground traffic.
5. **Failover and crash recovery with auto-purge:** Multiple in-process worker hosts share one container. Periodic chaos restarts stop a worker (dropping its in-memory auto-purge queue and triggering partition rebalance) to prove that surviving workers recover active workflows and that the Partition 0 fallback sweep deletes orphaned expired blobs.
6. **Real Azure Storage behavior:** Short runs validate correctness on Azurite. Long runs against a real Azure Storage account verify real network latency, ETag fencing (HTTP `412`), and storage throttling (HTTP `429`/`503`).

## Workload Scenarios

Each concurrent driver loop runs a weighted mix of eight orchestration scenarios continuously:

| Scenario | Weight | Primary Backend Paths Tested |
| --- | --- | --- |
| `SequentialChain` | 25% | Pipelined checkpointing, turn coalescing, custom status updates, fast-path auto-purge |
| `FanOutFanIn` | 20% | Concurrent activity completions (8–12 activities), single-writer append loop, larger history batches |
| `SubOrchestrationTree` | 15% | Two-level sub-orchestrations, cross-partition durable outbox, `inbox/` delivery, child-to-parent completion dedupe |
| `DurableTimerEviction` | 10% | `IdleInstanceEvictionTimeout` history eviction, in-memory timer retention, `.jsonl` history reload on wake-up |
| `ExternalEventWorkflow` | 10% | Hot same-worker routing vs. cold-client `inbox/` routing, early-event buffering before Turn 1 |
| `ContinueAsNewLoop` | 8% | 5 generations of `ContinueAsNew`, atomic append-blob reset (`If-Match`), active marker swap, `expiresat` stamped only on final terminal run |
| `IntentionalFailure` / `TerminatedWorkflow` | 6% | Per-status TTL overrides (`FailedTimeToLive` and `TerminatedTimeToLive`), `TerminateInstanceAsync` |
| `DeterministicIdReuse` | 6% | Immediate reuse of a completed instance ID while a stale delete is queued in memory, verifying ETag fencing (`If-Match` HTTP `412`) |

## Preset Profiles

Choose a preset with `--profile <name>`. Any individual flag overrides the preset default.

| Profile | Duration | Workers | Partitions | Concurrency | Default TTL | Failed TTL | Sweep Interval | Queue Cap | Chaos Restart | Purpose |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `smoke` (default) | `2m` | `2` | `4` | `8` | `20s` | `infinite` | `15s` | `500` | `40s` | Fast local or CI validation of all 8 scenarios, failover, per-status retention, and zero-blob drain |
| `endurance` | `1h` | `3` | `8` | `16` | `3m` | `6m` | `2m` | `100,000` | `10m` | Long steady-state soak on real Azure Storage for memory leak, latency drift, and orphan detection |
| `backlog` | `30m` | `3` | `8` | `24` | `15m` | `15m` | `1m` | `250` | `5m` | High-backlog purge pressure (`TTL = duration / 2`) with queue spillover into Partition 0 `ListBlobs` sweeps |

## Prerequisites

- .NET 10 SDK
- For local runs: [Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite) running on `127.0.0.1:10000`
- For Azure runs: an Azure Storage account with **Blob Soft Delete disabled** (soft delete retains deleted blobs as billed capacity for the retention window)

## Running the Harness

### 1. Local smoke soak against Azurite

Start Azurite, then run the default `smoke` profile:

```powershell
dotnet run -c Release --project test\AzureBlobStorage.StressHarness
```

Shorten or extend the run with `--duration`:

```powershell
dotnet run -c Release --project test\AzureBlobStorage.StressHarness -- --profile smoke --duration 5m --csv out\stress-smoke.csv
```

### 2. Endurance soak against Azure Storage with Microsoft Entra ID

Assign the **Storage Blob Data Contributor** role to your identity on the target storage account, then run:

```powershell
dotnet run -c Release --project test\AzureBlobStorage.StressHarness -- `
  --profile endurance `
  --account-uri https://<account>.blob.core.windows.net `
  --duration 2h `
  --max-heap-growth-mb 50 `
  --csv out\stress-endurance.csv
```

You can also supply storage settings with environment variables:

- `AZURE_STORAGE_ACCOUNT_URI` (uses `DefaultAzureCredential`)
- `AZURE_STORAGE_CONNECTION_STRING`
- `AZURE_STORAGE_CONTAINER_NAME` (optional; if omitted, the harness creates a temporary `stress-<timestamp>-<id>` container and deletes it after verification unless `--keep-container` is set)

### 3. Purge backlog pressure test (`TTL = duration / 2`)

Use the `backlog` profile or pass `--ttl half` with any duration so the retained instance backlog scales linearly with test duration:

```powershell
dotnet run -c Release --project test\AzureBlobStorage.StressHarness -- `
  --profile backlog `
  --account-uri https://<account>.blob.core.windows.net `
  --duration 40m `
  --ttl half `
  --max-purge-queue 250 `
  --csv out\stress-backlog.csv
```

## CLI Reference

| Flag | Description |
| --- | --- |
| `--profile <smoke\|endurance\|backlog>` | Selects preset defaults (`smoke` by default). |
| `--connection-string <cs>` | Azure Storage connection string. Defaults to `UseDevelopmentStorage=true` if `--account-uri` is not set. |
| `--account-uri <uri>` | Azure Blob Storage account URI authenticated with `DefaultAzureCredential`. |
| `--container <name>` | Container name. Auto-generated and deleted on exit if omitted. |
| `--keep-container` | Retains an auto-generated container after the run ends. |
| `--duration <dur>` | Active load generation duration (`30s`, `5m`, `1h`, or `hh:mm:ss`). |
| `--workers <n>` | Number of concurrent in-process worker hosts sharing the container. |
| `--partitions <n>` | Fixed hub partition count (`1`–`256`). |
| `--concurrency <n>` | Number of concurrent driver loops submitting orchestrations. |
| `--rate-per-sec <n>` | Optional global cap on orchestration starts per second (`0` = unlimited). |
| `--ttl <dur\|half>` | Default terminal TTL. Pass `half` to set `TTL = duration / 2`. |
| `--failed-ttl <dur\|infinite\|default>` | TTL override for `Failed` instances (`infinite` retains them indefinitely). |
| `--terminated-ttl <dur\|infinite\|default>` | TTL override for `Terminated` instances. |
| `--sweep-interval <dur>` | Partition 0 fallback sweep interval. |
| `--initial-sweep-delay <dur>` | Partition 0 post-acquisition sweep delay. |
| `--max-purge-queue <n>` | Per-worker in-memory auto-purge queue limit. Lower this to force Partition 0 spillover. |
| `--max-concurrent-deletes <n>` | Maximum concurrent delete calls per worker. |
| `--idle-eviction <dur>` | `IdleInstanceEvictionTimeout` on each worker. |
| `--timer-duration <dur>` | Durable timer sleep used by `DurableTimerEviction` (set higher than `--idle-eviction`). |
| `--chaos-interval <dur>` | Interval between worker failover restarts (`0` disables chaos). |
| `--report-interval <dur>` | Telemetry console and CSV snapshot interval. |
| `--orchestration-timeout <dur>` | Per-orchestration timeout (default `2m`). |
| `--skip-drain` | Skips post-load purge drain and zero-blob assertions. |
| `--max-heap-growth-mb <n>` | Fails the run if steady-state managed heap grows by more than `n` MiB between the first and last quarter of `ActivePurge`. |
| `--csv <path>` | Writes every periodic telemetry snapshot to a CSV file. |
| `--verbose` | Prints `Information`-level backend logs to the console. |
| `--help` | Prints usage and exits. |

## Interpreting Output and Exit Codes

During the run, the harness prints one telemetry row every `--report-interval`:

- `Phase`: `Quiet` while `elapsed < TimeToLive`; `ActivePurge` after deletions begin.
- `Inst` / `Act` / `Inb`: Live blob counts under `instances/`, `active/`, and `inbox/`.
- `Deletes` / `412` / `429` / `503`: Cumulative Azure Storage HTTP counts observed by the backend (excluding the harness's own inspection listings).

Exit codes:

- `0`: All pass/fail gates succeeded (`RESULT: PASS`).
- `1`: One or more pass/fail gates failed (`RESULT: FAIL`), such as orchestration errors, orphaned blobs after drain, retained-count mismatch, or excess steady-state heap growth.
- `2`: Invalid CLI configuration.
