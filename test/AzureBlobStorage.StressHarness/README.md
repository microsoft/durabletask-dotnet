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

Each concurrent driver loop runs a weighted mix of thirteen scenarios continuously:

| Scenario | Weight | Primary Backend Paths Tested |
| --- | --- | --- |
| `SequentialChain` | 16% | Pipelined checkpointing, turn coalescing, custom status updates, fast-path auto-purge |
| `FanOutFanIn` | 14% | Concurrent activity completions (8–12 activities), single-writer append loop, larger history batches |
| `SubOrchestrationTree` | 10% | Two-level sub-orchestrations, cross-partition durable outbox, `inbox/` delivery, child-to-parent completion dedupe |
| `DurableTimerEviction` | 8% | `IdleInstanceEvictionTimeout` history eviction, in-memory timer retention, `.jsonl` history reload on wake-up |
| `ExternalEventWorkflow` | 8% | Hot same-worker routing vs. cold-client `inbox/` routing, early-event buffering before Turn 1 |
| `ContinueAsNewLoop` | 8% | 5 generations of `ContinueAsNew`, atomic append-blob reset (`If-Match`), active marker swap, `expiresat` stamped only on final terminal run |
| `IntentionalFailure` / `TerminatedWorkflow` | 6% | Per-status TTL overrides (`FailedTimeToLive` and `TerminatedTimeToLive`), `TerminateInstanceAsync` |
| `DeterministicIdReuse` | 6% | Immediate reuse of a completed instance ID while a stale delete is queued in memory, verifying ETag fencing (`If-Match` HTTP `412`) |
| `EntityAccountTransfer` | 8% | Distributed multi-entity locking (`LockEntitiesAsync`), `CallEntityAsync`, local fast-path outbox, and net-zero balance conservation across failover |
| `EntityCounterSignalAndCall` | 6% | Client `SignalEntityAsync`, orchestration entity signal and call, batched inbox drain, and entity snapshot persistence |
| `EntityScheduledSignal` | 4% | Future-scheduled `SignalEntityOptions.SignalTime` via `timers/pNNN/` across worker restarts |
| `EntityContentionBacklog` | 3% | Locked hot entity spilling concurrent non-owner signals into `backlog/pNNN/` Append Blob and draining FIFO after unlock |
| `EntityDeleteAndClean` | 3% | Entity state deletion, `GetEntityAsync == null`, and concurrent `CleanEntityStorageAsync` under load |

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

## Appendix: Baseline Run Results

The table below records baseline runs on the `v2-experimental` branch: full default `backlog` and `endurance` runs (8 orchestration scenarios), plus a 15-minute mixed orchestration + Durable Entities soak (13 scenarios including distributed locking, Append Blob `backlog/` spill, `timers/` scheduled signals, and `CleanEntityStorageAsync`).

- **Environment:** Standard Azure Blob Storage account (Blob Soft Delete disabled), Microsoft Entra ID authentication, Release build on a Windows .NET 10 host.

| Metric | `backlog` (30m load + drain) | `endurance` (1h load + drain) | `entities + orchestrations` (15m load + drain) |
| --- | --- | --- | --- |
| Result | `PASS` | `PASS` | `PASS` |
| Total wall time (drain time) | `47m10s` (`15m37s`) | `1h05m43s` (`5m09s`) | `17m48s` (`2m16s`) |
| Scenarios succeeded / started | `7,166 / 7,166` (`0` errors) | `13,766 / 13,766` (`0` errors) | `3,372 / 3,372` (`0` errors) |
| Worker chaos restarts | `5` | `5` | `4` |
| Peak `instances/` blobs | `4,737` (in-memory cap `250`) | `1,077` (in-memory cap `100,000`) | `606` (in-memory cap `100,000`) |
| Peak managed heap / working set | `59.4 MiB` / `173.8 MiB` | `22.4 MiB` / `129.0 MiB` | `19.8 MiB` / `133.1 MiB` |
| Steady-state managed heap Δ | `+4.8 MiB` | `-0.7 MiB` | `+1.3 MiB` |
| Quiet latency p50 / p95 / p99 (fast scenarios) | `92.1` / `2,662.0` / `3,770.0 ms` (`n = 3,126`) | `97.6` / `3,359.3` / `4,381.4 ms` (`n = 647`) | `291.8` / `3,300.8` / `7,201.5 ms` (`n = 388`) |
| ActivePurge latency p50 / p95 / p99 (fast scenarios) | `91.1` / `2,090.6` / `3,507.6 ms` (`n = 2,897`) | `91.1` / `1,673.6` / `3,500.5 ms` (`n = 10,920`) | `181.7` / `4,572.7` / `9,881.8 ms` (`n = 2,280`) |
| Azure Storage HTTP total / deletes / lists | `193,088` / `27,215` / `10,785` | `356,130` / `53,550` / `18,189` | `120,718` / `16,599` / `10,947` |
| HTTP `412` / `429` / `503` / other `5xx` | `181` / `0` / `0` / `0` | `1,629` / `0` / `0` / `0` | `391` / `0` / `0` / `0` |
| Post-drain blobs (`active/` / `inbox/` / `backlog/` / `timers/` / `instances/`) | `0` / `0` / — / — / `0` | `0` / `0` / — / — / `0` | `0` / `0` / `0` / `0` / `0` |

### Key Observations

- **Foreground latency stability:** Median latency stayed flat during active deletion and Partition 0 sweeps (`92.1 ms` → `91.1 ms` in `backlog`; `97.6 ms` → `91.1 ms` in `endurance`), with zero HTTP `429` or `503` throttling responses.
- **Spillover and crash recovery:** The `backlog` run spilled thousands of completions above the `250`-item in-memory queue cap, and the Partition 0 fallback sweep drained all `4,737` peak `instances/` blobs to `0` after load stopped.
- **Entities and distributed locking under chaos failover:** Across `264` `EntityAccountTransfer`, `198` `EntityCounterSignalAndCall`, `132` `EntityScheduledSignal`, `99` `EntityContentionBacklog`, and `99` `EntityDeleteAndClean` iterations with 4 worker restarts across all 3 workers, net account balances conserved at `0`, hot-entity backlog drain totals matched exact counts, final `CleanEntityStorageAsync` reported `0` orphaned locks, and all `active/`, `inbox/`, `backlog/`, `timers/`, and `instances/` prefixes drained to `0`.
- **Defect caught during initial run:** An initial `endurance` run exposed a race during `DeterministicIdReuse` + worker failover where a non-owning worker could delete the partition owner's live `active/pNNN/<id>/<execId>` marker. After fixing active-marker ETag fencing in `AzureBlobDurableTaskBackend.Management.cs`, all runs completed with zero errors and zero leftover blobs.

