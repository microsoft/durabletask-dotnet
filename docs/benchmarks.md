# Performance Benchmarks

This page compares the v2 **`Microsoft.DurableTask.AzureBlobStorage`** backend against Durable Task Framework (**DTFx** `Microsoft.Azure.DurableTask.AzureStorage` v2.9.1 + `Microsoft.Azure.DurableTask.Core` v3.11.2).

## Summary

On local Docker benchmarks against Azurite (1,000 instances per run, 5 **interleaved** alternating runs per provider in the same session, zero errors):

- **Hello Cities (5 sequential activities)**: `AzureBlobStorage` is **5.9× faster** (`135.2` vs. `23.1` orch/s), has **5.1× lower p50 latency** and **5.8× lower p99 latency**, uses **5.6× less CPU**, uses **30% less peak memory**, sends **11.5× fewer HTTP requests** (`6.03` vs. `69.06` per orchestration), and costs **slightly less on Standard GPv2 Hot LRS** (`$0.204` vs. `$0.208` per 10,000 orchestrations) because pipelined checkpointing coalesces fast sequential turns into ~2 `AppendBlock` calls.
- **Fan-Out 10× (10 concurrent activities)**: `AzureBlobStorage` is **14.8× faster** (`113.5` vs. `7.7` orch/s), has **16.2× lower p50 latency** and **10.5× lower p99 latency**, uses **7.7× less CPU**, uses **21% less peak memory**, sends **13.6× fewer HTTP requests** (`6.02` vs. `82.19` per orchestration), and is **22% cheaper** on GPv2 transactions (`$0.204` vs. `$0.261` per 10,000 orchestrations).
- **Fan-Out 100× (100 concurrent activities)**: `AzureBlobStorage` (median of 3 runs saved in `results/beskar-fanout-100x/results.json`) stays flat at **6.0 HTTP requests per orchestration** (`133.6` orch/s, `13,355` activities/s, `$0.202` per 10,000 orchestrations).

> **Important scope note:** `AzureBlobStorage` uses fixed partition leases (default `4` partitions, matching DTFx) for multi-worker concurrency and live failover while executing each partition's orchestrations and activities in-process with ETag fencing and Beskar-style pipelined checkpointing. DTFx `AzureStorage` queues every individual activity through Azure Storage Queues so a single orchestration's fan-out activities can spread across multiple worker nodes. Choose `AzureBlobStorage` for low-latency, low-CPU/RAM workflows; choose DTFx or Durable Task Scheduler (DTS) when you need cross-node fan-out of activities within one orchestration.

![Throughput and median latency comparison](images/benchmark-throughput.svg)

![CPU time and peak memory comparison](images/benchmark-resources.svg)

---

## Detailed Results

All numbers below show the **median** across 5 alternating runs (`blob`, `dtfx`, `dtfx`, `blob`, ...) with the **min–max range** in parentheses. Every run validated 100% of orchestration outputs and verified exact activity execution counts and full terminal finalization (`1,000 / 1,000` `SetBlobMetadata` and `DeleteBlob` calls) inside the timed window (`0` failed instances, `0` validation errors).

### Scenario 1: Hello Cities (5 sequential activities)

1,000 orchestration instances per run (5,000 activity executions per run), 64 max in-flight instances, 4 partitions on both backends.

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **135.2** (105.5–138.6) | 23.1 (16.5–24.3) | **5.9× faster** |
| Throughput (activities/s) | **675.7** | 115.5 | **5.9× faster** |
| Latency — Mean | **467 ms** | 2,702 ms | **5.8× lower** |
| Latency — p50 | **463 ms** (443–533) | 2,380 ms (2,225–3,159) | **5.1× lower** |
| Latency — p95 | **631 ms** (563–847) | 3,586 ms (3,332–12,333) | **5.7× lower** |
| Latency — p99 | **885 ms** | 5,129 ms | **5.8× lower** |
| CPU (total / 1,000 orch) | **6.92 s** (6.73–8.49) | 38.72 s (38.53–50.76) | **5.6× less CPU** |
| CPU (ms / orch) | **6.9 ms** | 38.7 ms | **5.6× less CPU** |
| Peak Working Set (RSS) | **120.2 MiB** (116.6–121.7) | 171.6 MiB (170.5–173.0) | **30% less RAM** |
| Peak Managed Heap | **22.6 MiB** | 44.7 MiB | **49% less heap** |
| HTTP requests / orch | **6.03** (6,031 / run) | 69.06 (69,064 / run) | **11.5× fewer calls** |
| Billable storage ops / 1,000 orch | **5,031** | 93,064 | **18.5× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.204** ($0.203–$0.204) | $0.208 ($0.208–$0.210) | **2% cheaper** |
| Est. cost / 1,000,000 orch (GPv2 Hot LRS) | **$20.35** | $20.82 | **2% cheaper** |

### Scenario 2: Fan-Out / Fan-In (10 concurrent activities)

1,000 orchestration instances per run (10,000 activity executions per run), 64 max in-flight instances, 4 partitions on both backends.

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **113.5** (96.6–132.2) | 7.7 (4.8–8.3) | **14.8× faster** |
| Throughput (activities/s) | **1,135.2** | 76.6 | **14.8× faster** |
| Latency — Mean | **556 ms** | 8,230 ms | **14.8× lower** |
| Latency — p50 | **496 ms** (468–599) | 8,021 ms (7,758–9,269) | **16.2× lower** |
| Latency — p95 | **698 ms** (532–935) | 9,929 ms (8,962–37,547) | **14.2× lower** |
| Latency — p99 | **1,036 ms** | 10,902 ms | **10.5× lower** |
| CPU (total / 1,000 orch) | **7.39 s** (6.66–8.59) | 57.20 s (51.13–81.32) | **7.7× less CPU** |
| CPU (ms / orch) | **7.4 ms** | 57.2 ms | **7.7× less CPU** |
| Peak Working Set (RSS) | **132.0 MiB** (127.0–135.1) | 166.2 MiB (165.5–170.8) | **21% less RAM** |
| Peak Managed Heap | **36.3 MiB** | 45.1 MiB | **20% less heap** |
| HTTP requests / orch | **6.02** (6,024 / run) | 82.19 (82,191 / run) | **13.6× fewer calls** |
| Billable storage ops / 1,000 orch | **5,024** | 112,291 | **22.4× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.204** ($0.203–$0.204) | $0.261 ($0.250–$0.269) | **22% cheaper** |
| Est. cost / 1,000,000 orch (GPv2 Hot LRS) | **$20.37** | $26.13 | **22% cheaper** |

### Fan-Out Scaling Check (100 concurrent activities)

To show how `AzureBlobStorage` scales at the top of the 10–100 fan-out range, we measured **100 instances × 100 concurrent activities** (10,000 total activities, 3-run median saved in `benchmarks/StorageBenchmarks/results/beskar-fanout-100x/results.json`):

| Metric | `AzureBlobStorage` (v2) |
| --- | ---: |
| Throughput (orch/s) | **133.6** (130.2–136.0; 13,355 act/s) |
| Latency — p50 | **383 ms** (365–387) |
| CPU (total / 100 orch) | **0.81 s** (8.1 ms/orch) |
| Peak Working Set (RSS) | **104.9 MiB** |
| HTTP requests / orch | **6.0** (602 total) |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.202** |

> `AzureBlobStorage` stays flat at **6.0 HTTP requests per orchestration** (`$0.202 / 10K`) from 10 to 100 concurrent activities because all fan-out completions coalesce into one `AppendBlock`. DTFx 100-way runs are omitted from this table because no raw 100-way DTFx JSON artifact is checked into `results/`; run `-Providers dtfx -Scenarios fan-out -FanOutInstances 100 -FanOutCount 100` to measure DTFx locally.

---

## Storage Operations and Cost Analysis

![Estimated Azure Storage cost scaling](images/benchmark-cost-scaling.svg)

Azure Storage bills each REST operation by its [official transaction category](https://learn.microsoft.com/azure/storage/blobs/map-rest-apis-transaction-categories), not by raw HTTP verb. For example, `SetBlobMetadata` and `LeaseBlob` are billed as **Other** (`$0.004 / 10,000`), not **Write** (`$0.05 / 10,000`), and `DeleteBlob` is **Free**. In Azure Table Storage, each entity operation inside a `$batch` (Entity Group Transaction) counts as one Table transaction.

### Pricing rates used (Standard GPv2 Hot LRS, US regions)

| Storage category | Operations included | Rate per 10,000 ops (USD) |
| --- | --- | ---: |
| **Blob Write** | `PutBlob`, `AppendBlock` | `$0.05000` |
| **Blob List / Create** | `ListBlobs`, `CreateContainer` | `$0.05000` |
| **Blob Read** | `GetBlob` | `$0.00400` |
| **Blob Other** | `AcquireBlobLease`, `ReleaseBlobLease`, `RenewBlobLease`, `SetBlobMetadata`, `GetBlobProperties` | `$0.00400` |
| **Blob Delete** | `DeleteBlob` | `$0.00000` (Free) |
| **Queue** | `PutMessage`, `GetMessages`, `DeleteMessage`, `UpdateMessage` | `$0.00400` |
| **Table** | `InsertEntity`, `MergeOrInsertEntity`, `QueryEntities`, each op in `EntityGroupTransaction` (`$batch`) | `$0.00036` |

> **Client completion-observation note:** This benchmark measures end-to-end client-observed throughput and latency under 64 bounded in-flight slots. `AzureBlobStorage` resolves `WaitForInstanceCompletionAsync` via an in-process completion signal (zero extra storage reads while hot). DTFx `AzureStorage` polls the `Instances` table every `1,000 ms` (`~8,000` `QueryEntities` calls per 1,000 Hello Cities runs). Holding each in-flight slot until the next poll tick adds up to ~500 ms average observation delay and reduces DTFx's measured throughput in addition to latency (while adding under `$0.003` per 10,000 orchestrations in Table cost).

### Exact operation breakdown per 1,000 orchestrations (representative iteration-1 sample)

The benchmark intercepts every Azure SDK request with a shared `HttpPipelineTransport` and verifies total server-received counts against Azurite's server access logs (`azurite-blob`, `azurite-queue`, `azurite-table`). The tables below show the exact operation breakdown from iteration 1 of `beskar-interleaved-1k/results.json`.

#### Hello Cities (1,000 instances × 5 sequential activities)

| Provider | Service | REST Operation | Billing Category | HTTP Requests | Billable Ops |
| --- | --- | --- | --- | ---: | ---: |
| `AzureBlobStorage` | Blob | `PutBlob` (per-execution active marker + append blob) | BlobWrite | 2,000 | 2,000 |
| `AzureBlobStorage` | Blob | `AppendBlock` (pipelined coalesced turns, ~2/orch) | BlobWrite | 1,981 | 1,981 |
| `AzureBlobStorage` | Blob | `SetBlobMetadata` (final Completed status) | BlobOther | 1,000 | 1,000 |
| `AzureBlobStorage` | Blob | `GetBlob` + `GetBlobProperties` (fast-finished cold reads) | BlobRead / Other | 38 | 38 |
| `AzureBlobStorage` | Blob | `RenewBlobLease` + `ListBlobs` (4 partition + 1 worker lease) | BlobOther / List | 12 | 12 |
| `AzureBlobStorage` | Blob | `DeleteBlob` (remove active marker) | BlobFree | 1,000 | 0 |
| **Total (`AzureBlobStorage`)** | | | | **6,031** | **5,031** |
| DTFx `AzureStorage` | Queue | `PutMessage` + `DeleteMessage` + `UpdateMessage` | Queue | 22,070 | 22,070 |
| DTFx `AzureStorage` | Queue | `GetMessages` (control + work-item queues) | Queue | 25,784 | 25,784 |
| DTFx `AzureStorage` | Table | `EntityGroupTransaction` (`$batch` history writes) | Table | 6,000 | 30,000 |
| DTFx `AzureStorage` | Table | `InsertEntity` + `MergeOrInsertEntity` + `Update` | Table | 7,016 | 7,016 |
| DTFx `AzureStorage` | Table | `QueryEntities` (history + status polls) | Table | 7,947 | 7,947 |
| DTFx `AzureStorage` | Blob | `RenewContainerLease` (container lease heartbeat) | BlobOther | 1 | 1 |
| **Total (DTFx)** | | | | **68,818** | **92,818** |

#### Fan-Out 10× (1,000 instances × 10 concurrent activities)

| Provider | Service | REST Operation | Billing Category | HTTP Requests | Billable Ops |
| --- | --- | --- | --- | ---: | ---: |
| `AzureBlobStorage` | Blob | `PutBlob` (per-execution active marker + append blob) | BlobWrite | 2,000 | 2,000 |
| `AzureBlobStorage` | Blob | `AppendBlock` (pipelined coalesced turns, ~2/orch) | BlobWrite | 1,985 | 1,985 |
| `AzureBlobStorage` | Blob | `SetBlobMetadata` (final Completed status) | BlobOther | 1,000 | 1,000 |
| `AzureBlobStorage` | Blob | `GetBlob` + `GetBlobProperties` (fast-finished cold reads) | BlobRead / Other | 30 | 30 |
| `AzureBlobStorage` | Blob | `RenewBlobLease` + `ListBlobs` (4 partition + 1 worker lease) | BlobOther / List | 18 | 18 |
| `AzureBlobStorage` | Blob | `DeleteBlob` (remove active marker) | BlobFree | 1,000 | 0 |
| **Total (`AzureBlobStorage`)** | | | | **6,033** | **5,033** |
| DTFx `AzureStorage` | Queue | `PutMessage` + `DeleteMessage` + `UpdateMessage` | Queue | 42,011 | 42,011 |
| DTFx `AzureStorage` | Queue | `GetMessages` (control + work-item queues) | Queue | 20,279 | 20,279 |
| DTFx `AzureStorage` | Table | `EntityGroupTransaction` (`$batch` history writes) | Table | 4,175 | 34,525 |
| DTFx `AzureStorage` | Table | `InsertEntity` + `MergeOrInsertEntity` + `Update` | Table | 5,255 | 5,255 |
| DTFx `AzureStorage` | Table | `QueryEntities` (history + status polls) | Table | 16,252 | 16,252 |
| DTFx `AzureStorage` | Blob | `RenewContainerLease` (container lease heartbeats) | BlobOther | 8 | 8 |
| **Total (DTFx)** | | | | **87,980** | **118,330** |

### Why cost behaves differently across scenarios

1. **Fast sequential activities (Hello Cities)**: With Beskar-style pipelined checkpointing, Activity 1 starts immediately while Turn 1's `AppendBlock` is in flight, and fast follow-up turns coalesce into one follow-up `AppendBlock`. That drops Hello Cities to **~2 `AppendBlock` calls (`6` HTTP calls total)** and **`$0.204 / 10K`** — slightly cheaper than DTFx (`$0.208 / 10K`). For slow sequential activities (each taking longer than one Blob write RTT), each step flushes separately (up to `6` `AppendBlock` calls, ~`$0.40 / 10K`), while still overlapping checkpoint I/O with activity execution.
2. **Concurrent fan-out**: `AzureBlobStorage` runs all fan-out activities in memory and coalesces their completion events into one `AppendBlock` batch. Total HTTP calls stay flat at **6 per orchestration** (`$0.202–$0.204 / 10K`) whether fan-out is 10 or 100 activities. DTFx dispatches every activity through Azure Storage Queues, so its Queue and Table operations grow linearly with fan-out width.

### Server-side Azurite access log verification

A separate 100-instance pass with Azurite access logging enabled verified that the client transport did not miss any background requests:

| Scenario | Provider | Timed Client HTTP | Azurite Server Total | Setup + Cleanup Delta |
| --- | --- | ---: | ---: | ---: |
| Hello Cities | `AzureBlobStorage` | 610 | 646 (`blob=646`) | +36 (hub/partition init + cleanup) |
| Hello Cities | DTFx `AzureStorage` | 7,841 | 7,962 (`blob=11, queue=5,083, table=2,868`) | +121 (hub init/delete + settle) |
| Fan-Out 10× | `AzureBlobStorage` | 621 | 657 (`blob=657`) | +36 (hub/partition init + cleanup) |
| Fan-Out 10× | DTFx `AzureStorage` | 9,116 | 9,238 (`blob=11, queue=6,554, table=2,673`) | +122 (hub init/delete + settle) |

---

## Test Environment, Tuning, and Limiter

### Hardware and container limits

- **Runtime**: .NET 10 (`mcr.microsoft.com/dotnet/runtime:10.0`), `Release` build, Server GC enabled.
- **Runner container**: Fixed `--cpus 4 --memory 2g` per run, fresh container for every iteration.
- **Storage emulator**: `mcr.microsoft.com/azure-storage/azurite:3.35.0` split into **three separate containers** (`azurite-blob --inMemoryPersistence`, `azurite-queue`, `azurite-table`), each capped at `--cpus 4 --memory 2g`, on an isolated Docker bridge network. Splitting the three services prevents Azurite's single-threaded Node.js event loop from letting Queue polling starve Table Partition Manager heartbeats.
- **Warmup and order**: 50 warmup instances before each timed window; provider order alternates every iteration (`blob/dtfx`, then `dtfx/blob`).

### Fair tuning on both backends

| Setting | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) |
| --- | --- | --- |
| Build configuration | Release (`net10.0`) | Release (`net10.0`) |
| Max concurrent orchestrations | 64 | 64 |
| Max concurrent activities | 128 | 128 |
| Max in-flight client instances | 64 | 64 |
| In-memory history caching | Built-in | `ExtendedSessionsEnabled = true` |
| Partition manager | `PartitionCount = 4` (immutable `hub.json`), ETag + offset fencing | `UseTablePartitionManagement = true` (default), `PartitionCount = 4` |
| Queue / status polling | In-process completion signal | `MaxQueuePollingInterval = 100 ms`, client status poll `1,000 ms` (faster than default `2,000 ms` `WaitForOrchestrationAsync`) |

### What limited throughput?

`docker stats` sampling during active runs showed that **Azurite's single-threaded Node.js event loop** (`105%–143%` CPU inside the storage container) was the primary throughput limiter for both backends, while the 4-core benchmark runner used `0.86–0.93` cores (median) for `AzureBlobStorage` and `0.43–0.91` cores for DTFx.

Because both providers share the same Azurite HTTP ceiling, throughput tracks the storage HTTP request ratio closely (`11.5×` fewer calls on Hello Cities, `13.6×` fewer calls on Fan-Out 10×).

### Local Azurite vs. live Azure Storage caveats

- **Network latency**: Local Docker loopback RTT is sub-millisecond. Real Azure Storage adds ~2–15 ms per HTTP call inside the same Azure region. That higher RTT amplifies the latency advantage of `AzureBlobStorage` because it makes 11×–13× fewer round-trips on the 1,000-instance workloads.
- **Storage server concurrency**: Real Azure Storage distributes Blob, Queue, and Table traffic across many front-end servers instead of one Node.js process, so absolute cloud throughput for both backends will differ from local Azurite.
- **Storage capacity cost**: Transaction cost estimates exclude monthly capacity charges (`~$0.018–$0.021 / GiB-month` for GPv2 Hot LRS), which depend on payload size and retention policy.
- **Live Azure Storage operation-count verification**: An earlier 20-instance verification run (prior to Beskar pipelining) from a local machine against a real Azure Storage account succeeded with zero errors for both providers and confirmed matching per-orchestration traffic (`AzureBlobStorage` strict-checkpoint path: `13.0` HTTP/orch / `$0.416` per 10K on Hello Cities and `10.0` HTTP/orch / `$0.266` per 10K on Fan-Out 10×; DTFx: `62.9` HTTP/orch / `$0.193` per 10K on Hello Cities and `92.5` HTTP/orch / `$0.299` per 10K on Fan-Out 10×). With pipelined checkpointing enabled, fast activities coalesce further to ~`6.0` HTTP/orch. We do not report local-to-Azure throughput or latency as production cloud numbers because WAN round-trip latency distorts compute-to-storage timing; for production cloud throughput benchmarks, run the same container inside Azure in the same region as the storage account.

---

## Reproducing Locally

Prerequisites: .NET 10 SDK and Docker Desktop (Linux containers).

Run the full 5-iteration benchmark suite from the repository root:

```powershell
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1
```

See [benchmarks/StorageBenchmarks/README.md](../benchmarks/StorageBenchmarks/README.md) for all parameters, including quick smoke runs, wide fan-out scaling tests, and running against a real Azure Storage account.
