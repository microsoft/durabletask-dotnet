# Performance Benchmarks

This page compares the v2 **`Microsoft.DurableTask.AzureBlobStorage`** backend against Durable Task Framework (**DTFx** `Microsoft.Azure.DurableTask.AzureStorage` v2.9.1 + `Microsoft.Azure.DurableTask.Core` v3.11.2).

## Orchestration Benchmarks

On local Docker benchmarks against Azurite (1,000 instances per run, 5 **interleaved** alternating runs per provider in the same session, zero errors):

- **Hello Cities (5 sequential activities)**: `AzureBlobStorage` is **5.8× faster** (`139.9` vs. `24.1` orch/s), has **5.0× lower p50 latency** and **5.2× lower p99 latency**, uses **5.8× less CPU**, uses **28% less peak memory**, sends **11.4× fewer HTTP requests** (`6.04` vs. `68.93` per orchestration), and costs **slightly less on Standard GPv2 Hot LRS** (`$0.205` vs. `$0.208` per 10,000 orchestrations) because pipelined checkpointing coalesces fast sequential turns into ~2 `AppendBlock` calls.
- **Fan-Out 10× (10 concurrent activities)**: `AzureBlobStorage` is **15.3× faster** (`139.3` vs. `9.1` orch/s), has **16.3× lower p50 latency** and **10.9× lower p99 latency**, uses **7.1× less CPU**, uses **24% less peak memory**, sends **12.6× fewer HTTP requests** (`6.04` vs. `75.97` per orchestration), and is **17% cheaper** on GPv2 transactions (`$0.205` vs. `$0.246` per 10,000 orchestrations).
- **Fan-Out 100× (100 concurrent activities)**: `AzureBlobStorage` (median of 3 interleaved runs, 100 instances × 100 activities) stays flat at **6.1 HTTP requests per orchestration** (`131.9` vs. `0.08` orch/s, `13,189` vs. `7.9` activities/s, **152× less CPU**, **73% less RAM**, **265× fewer HTTP calls**, and **17.2× cheaper** on GPv2 transactions: **`$0.210`** vs. **`$3.607`** per 10,000 orchestrations).

> For Durable Entities and distributed entity locking results, see [Durable Entities and Locking Benchmarks](#durable-entities-and-locking-benchmarks) below.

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
| Throughput (orch/s) | **139.9** (138.2–141.3) | 24.1 (23.7–25.1) | **5.8× faster** |
| Throughput (activities/s) | **699.6** | 120.6 | **5.8× faster** |
| Latency — Mean | **451 ms** | 2,530 ms | **5.6× lower** |
| Latency — p50 | **442 ms** (441–451) | 2,212 ms (2,199–2,231) | **5.0× lower** |
| Latency — p95 | **502 ms** (480–543) | 3,309 ms (3,292–3,359) | **6.6× lower** |
| Latency — p99 | **822 ms** | 4,274 ms | **5.2× lower** |
| CPU (total / 1,000 orch) | **6.60 s** (6.49–6.67) | 38.29 s (37.08–38.86) | **5.8× less CPU** |
| CPU (ms / orch) | **6.6 ms** | 38.3 ms | **5.8× less CPU** |
| Peak Working Set (RSS) | **122.7 MiB** (121.5–123.2) | 169.9 MiB (168.9–170.5) | **28% less RAM** |
| Peak Managed Heap | **25.5 MiB** | 43.4 MiB | **41% less heap** |
| HTTP requests / orch | **6.04** (6,036 / run) | 68.93 (68,930 / run) | **11.4× fewer calls** |
| Billable storage ops / 1,000 orch | **5,036** | 92,930 | **18.5× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.205** ($0.204–$0.205) | $0.208 ($0.208–$0.209) | **1% cheaper** |
| Est. cost / 1,000,000 orch (GPv2 Hot LRS) | **$20.48** | $20.79 | **1% cheaper** |

### Scenario 2: Fan-Out / Fan-In (10 concurrent activities)

1,000 orchestration instances per run (10,000 activity executions per run), 64 max in-flight instances, 4 partitions on both backends.

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **139.3** (134.2–143.0) | 9.1 (8.3–10.0) | **15.3× faster** |
| Throughput (activities/s) | **1,392.6** | 91.0 | **15.3× faster** |
| Latency — Mean | **454 ms** | 6,918 ms | **15.2× lower** |
| Latency — p50 | **441 ms** (437–462) | 7,192 ms (6,544–7,836) | **16.3× lower** |
| Latency — p95 | **532 ms** (498–540) | 8,722 ms (7,898–9,055) | **16.4× lower** |
| Latency — p99 | **841 ms** | 9,155 ms | **10.9× lower** |
| CPU (total / 1,000 orch) | **6.38 s** (6.15–6.69) | 45.58 s (41.63–53.27) | **7.1× less CPU** |
| CPU (ms / orch) | **6.4 ms** | 45.6 ms | **7.1× less CPU** |
| Peak Working Set (RSS) | **126.8 MiB** (124.5–137.9) | 167.1 MiB (165.5–169.3) | **24% less RAM** |
| Peak Managed Heap | **31.1 MiB** | 45.5 MiB | **32% less heap** |
| HTTP requests / orch | **6.04** (6,035 / run) | 75.97 (75,971 / run) | **12.6× fewer calls** |
| Billable storage ops / 1,000 orch | **5,035** | 104,387 | **20.7× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.205** ($0.204–$0.205) | $0.246 ($0.236–$0.252) | **17% cheaper** |
| Est. cost / 1,000,000 orch (GPv2 Hot LRS) | **$20.50** | $24.59 | **17% cheaper** |

### Scenario 3: Fan-Out Scaling Check (100 concurrent activities)

100 orchestration instances per run (10,000 concurrent activity executions per run), 3 interleaved alternating runs (`blob`, `dtfx`, `dtfx`, `blob`, ...), 64 max in-flight instances, 4 partitions on both backends (`0` failed instances, `0` validation errors).

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **131.9** (122.6–132.7) | 0.08 (0.08–0.09) | **>1,600× faster** |
| Throughput (activities/s) | **13,189.0** (12,261–13,270) | 7.9 (7.7–9.4) | **>1,600× faster** |
| Elapsed time (100 orch) | **0.76 s** | 1,260.6 s (~21 min) | **>1,600× faster** |
| Latency — p50 | **225 ms** (219–226) | 738,792 ms (621,892–755,457) | **>3,200× lower** |
| Latency — p95 | **739 ms** (729–791) | 1,071,389 ms (872,168–1,095,374) | **>1,400× lower** |
| CPU (total / 100 orch) | **0.73 s** (0.72–0.77) | 111.02 s (93.49–116.90) | **152× less CPU** |
| CPU (ms / orch) | **7.3 ms** | 1,110.2 ms | **152× less CPU** |
| Peak Working Set (RSS) | **95.3 MiB** (94.5–96.0) | 351.1 MiB (344.3–378.8) | **73% less RAM** |
| Peak Managed Heap | **14.8 MiB** | 207.9 MiB | **93% less heap** |
| HTTP requests / orch | **6.11** (611 / run) | 1,619.65 (161,965 / run) | **265× fewer calls** |
| Billable storage ops / 100 orch | **511** | 196,871 | **385× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | **$0.210** ($0.209–$0.210) | $3.607 ($3.426–$3.686) | **17.2× cheaper (-94%)** |
| Est. cost / 1,000,000 orch (GPv2 Hot LRS) | **$20.95** | $360.74 | **17.2× cheaper (-94%)** |

> `AzureBlobStorage` stays flat at **~6.1 HTTP requests per orchestration** (`$0.210 / 10K`) from 10 to 100 concurrent activities because all 100 fan-out completions coalesce into ~2 `AppendBlock` calls. DTFx dispatches all 10,000 activities individually through Azure Storage Queues (`20,100` `PutMessage`, `20,100` `DeleteMessage`, `36,119` `GetMessages`, plus `6,897` `$batch` Table writes and `55,161` `QueryEntities` calls), saturating `azurite-queue` at 100% CPU for ~21 minutes. Even excluding client status polling (`~$0.20 / 10K`), DTFx's queue traffic alone exceeds `$3.00 / 10K` at 100-way fan-out.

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
| `AzureBlobStorage` | Blob | `AppendBlock` (pipelined coalesced turns, ~2/orch) | BlobWrite | 1,990 | 1,990 |
| `AzureBlobStorage` | Blob | `SetBlobMetadata` (final Completed status) | BlobOther | 1,000 | 1,000 |
| `AzureBlobStorage` | Blob | `GetBlob` + `GetBlobProperties` (fast-finished cold reads) | BlobRead / Other | 20 | 20 |
| `AzureBlobStorage` | Blob | `RenewBlobLease` + `ListBlobs` (4 partition + 1 worker lease) | BlobOther / List | 26 | 26 |
| `AzureBlobStorage` | Blob | `DeleteBlob` (remove active marker) | BlobFree | 1,000 | 0 |
| **Total (`AzureBlobStorage`)** | | | | **6,036** | **5,036** |
| DTFx `AzureStorage` | Queue | `PutMessage` + `DeleteMessage` + `UpdateMessage` | Queue | 22,050 | 22,050 |
| DTFx `AzureStorage` | Queue | `GetMessages` (control + work-item queues) | Queue | 25,931 | 25,931 |
| DTFx `AzureStorage` | Table | `EntityGroupTransaction` (`$batch` history writes) | Table | 6,000 | 30,000 |
| DTFx `AzureStorage` | Table | `InsertEntity` + `MergeOrInsertEntity` + `Update` | Table | 7,016 | 7,016 |
| DTFx `AzureStorage` | Table | `QueryEntities` (history + status polls) | Table | 7,985 | 7,985 |
| DTFx `AzureStorage` | Blob | `RenewContainerLease` (container lease heartbeat) | BlobOther | 1 | 1 |
| **Total (DTFx)** | | | | **68,983** | **92,983** |

#### Fan-Out 10× (1,000 instances × 10 concurrent activities)

| Provider | Service | REST Operation | Billing Category | HTTP Requests | Billable Ops |
| --- | --- | --- | --- | ---: | ---: |
| `AzureBlobStorage` | Blob | `PutBlob` (per-execution active marker + append blob) | BlobWrite | 2,000 | 2,000 |
| `AzureBlobStorage` | Blob | `AppendBlock` (pipelined coalesced turns, ~2/orch) | BlobWrite | 1,982 | 1,982 |
| `AzureBlobStorage` | Blob | `SetBlobMetadata` (final Completed status) | BlobOther | 1,000 | 1,000 |
| `AzureBlobStorage` | Blob | `GetBlob` + `GetBlobProperties` (fast-finished cold reads) | BlobRead / Other | 36 | 36 |
| `AzureBlobStorage` | Blob | `RenewBlobLease` + `ListBlobs` (4 partition + 1 worker lease) | BlobOther / List | 27 | 27 |
| `AzureBlobStorage` | Blob | `DeleteBlob` (remove active marker) | BlobFree | 1,000 | 0 |
| **Total (`AzureBlobStorage`)** | | | | **6,045** | **5,045** |
| DTFx `AzureStorage` | Queue | `PutMessage` + `DeleteMessage` + `UpdateMessage` | Queue | 42,003 | 42,003 |
| DTFx `AzureStorage` | Queue | `GetMessages` (control + work-item queues) | Queue | 15,782 | 15,782 |
| DTFx `AzureStorage` | Table | `EntityGroupTransaction` (`$batch` history writes) | Table | 3,596 | 32,788 |
| DTFx `AzureStorage` | Table | `InsertEntity` + `MergeOrInsertEntity` + `Update` | Table | 4,640 | 4,640 |
| DTFx `AzureStorage` | Table | `QueryEntities` (history + status polls) | Table | 10,770 | 10,770 |
| DTFx `AzureStorage` | Blob | `RenewContainerLease` (container lease heartbeats) | BlobOther | 4 | 4 |
| **Total (DTFx)** | | | | **76,795** | **105,987** |

### Why cost behaves differently across scenarios

1. **Fast sequential activities (Hello Cities)**: With Beskar-style pipelined checkpointing, Activity 1 starts immediately while Turn 1's `AppendBlock` is in flight, and fast follow-up turns coalesce into one follow-up `AppendBlock`. That drops Hello Cities to **~2 `AppendBlock` calls (`6` HTTP calls total)** and **`$0.205 / 10K`** — slightly cheaper than DTFx (`$0.208 / 10K`). For slow sequential activities (each taking longer than one Blob write RTT), each step flushes separately (up to `6` `AppendBlock` calls, ~`$0.40 / 10K`), while still overlapping checkpoint I/O with activity execution.
2. **Concurrent fan-out**: `AzureBlobStorage` runs all fan-out activities in memory and coalesces their completion events into one `AppendBlock` batch. Total HTTP calls stay flat at **6 per orchestration** (`$0.205 / 10K`) whether fan-out is 10 or 100 activities. DTFx dispatches every activity through Azure Storage Queues, so its Queue and Table operations grow linearly with fan-out width.

### Server-side Azurite access log verification

A separate 100-instance pass with Azurite access logging enabled verified that the client transport did not miss any background requests:

| Scenario | Provider | Timed Client HTTP | Azurite Server Total | Setup + Cleanup Delta |
| --- | --- | ---: | ---: | ---: |
| Hello Cities | `AzureBlobStorage` | 623 | 661 (`blob=661`) | +38 (hub/partition init + cleanup) |
| Hello Cities | DTFx `AzureStorage` | 6,687 | 6,809 (`blob=11, queue=4,622, table=2,176`) | +122 (hub init/delete + settle) |
| Fan-Out 10× | `AzureBlobStorage` | 628 | 666 (`blob=666`) | +38 (hub/partition init + cleanup) |
| Fan-Out 10× | DTFx `AzureStorage` | 9,010 | 9,132 (`blob=11, queue=6,385, table=2,736`) | +122 (hub init/delete + settle) |

---

## Durable Entities and Locking Benchmarks

Durable Entities have different persistence semantics from standard orchestrations: every cross-entity call and distributed lock hop must commit durably to each entity's state store rather than coalescing inside a single orchestration log. The results below compare `AzureBlobStorage` (v2) against DTFx `AzureStorage` (v2.9.1 with `UseSeparateQueueForEntityWorkItems = true` and extended-session caching) across **5 interleaved runs** per scenario (`0` failed instances, `0` validation errors).

### Summary

- **Entity Signals (1,000 client signals → 16 entities)**: `AzureBlobStorage` has **3.7× lower enqueue p50 latency** (`71` vs. `259` ms), uses **1.7× less CPU**, **16% less RAM**, and **2.1× fewer HTTP calls** (`3.30` vs. `6.98` per signal), at comparable drain throughput (`218.7` vs. `243.2` signals/s); DTFx costs less per 10,000 signals (`$0.022` vs. `$0.061`).
- **Entity Calls (2 sequential two-way calls per orchestration)**: `AzureBlobStorage` is **2.7× faster** (`50.0` vs. `18.8` orch/s), has **3.6× lower p50 latency** (`901` vs. `3,214` ms), uses **1.9× less CPU**, **19% less RAM**, and **2.7× fewer HTTP calls** (`13.0` vs. `34.9` per orchestration), while DTFx has lower GPv2 transaction cost (`$0.069` vs. `$0.459` per 10,000).
- **Entity Locked Transfers (2-entity critical section + 2 calls)**: `AzureBlobStorage` is **1.5× faster** (`29.7` vs. `20.4` orch/s), has **2.1× lower p50 latency** (`987` vs. `2,048` ms), uses **2.2× less CPU**, **30% less RAM**, and **2.7× fewer HTTP calls** (`27.8` vs. `74.3` per orchestration), while DTFx has lower GPv2 transaction cost (`$0.208` vs. `$0.923` per 10,000).

![Durable Entities throughput and median latency comparison](images/benchmark-entities-throughput.svg)

![Durable Entities CPU time and estimated storage cost comparison](images/benchmark-entities-cost.svg)

### Entity Signals (1,000 client signals → 16 entities)

1,000 client `SignalEntity` calls distributed across 16 counter entities (`64` max in-flight, `4` partitions).

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (signals/s) | 218.7 (198.7–236.1) | **243.2** (213.3–249.2) | 10% lower (overlapping ranges) |
| Enqueue Latency — p50 | **71 ms** (60–76) | 259 ms (252–286) | **3.7× lower** |
| Enqueue Latency — p95 | **107 ms** (88–118) | 306 ms (300–459) | **2.9× lower** |
| CPU (total / 1,000 signals) | **3.40 s** (3.26–3.71) | 5.65 s (5.38–6.09) | **1.7× less CPU** |
| CPU (ms / signal) | **3.4 ms** | 5.7 ms | **1.7× less CPU** |
| Peak Working Set (RSS) | **118.8 MiB** (116.2–124.2) | 140.8 MiB (140.5–141.7) | **16% less RAM** |
| HTTP requests / signal | **3.30** (3,297 / run) | 6.98 (6,980 / run) | **2.1× fewer calls** |
| Billable storage ops / 1,000 signals | **2,298** | 9,980 | **4.3× fewer ops** |
| Est. cost / 10,000 signals (GPv2 Hot LRS) | $0.061 ($0.060–$0.062) | **$0.022** ($0.022–$0.022) | 2.8× higher (Blob vs. Queue/Table rates) |

### Entity Calls (2 sequential two-way calls per orchestration)

500 orchestration instances per run (1,000 two-way entity operations per run), 64 max in-flight, 4 partitions.

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **50.0** (47.9–55.8) | 18.8 (16.5–22.5) | **2.7× faster** |
| Latency — Mean | **1,233 ms** | 3,306 ms | **2.7× lower** |
| Latency — p50 | **901 ms** (875–1,059) | 3,214 ms (2,689–4,018) | **3.6× lower** |
| Latency — p95 | **4,330 ms** (2,341–4,589) | 5,371 ms (5,084–5,507) | **19% lower** |
| CPU (total / 500 orch) | **7.62 s** (6.74–8.36) | 14.38 s (13.56–15.01) | **1.9× less CPU** |
| CPU (ms / orch) | **15.2 ms** | 28.8 ms | **1.9× less CPU** |
| Peak Working Set (RSS) | **133.7 MiB** (133.0–148.3) | 165.6 MiB (161.2–167.0) | **19% less RAM** |
| HTTP requests / orch | **13.00** (6,502 / run) | 34.94 (17,471 / run) | **2.7× fewer calls** |
| Billable storage ops / 500 orch | **5,533** | 26,471 | **4.8× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | $0.459 ($0.456–$0.466) | **$0.069** ($0.066–$0.078) | 6.7× higher (Blob vs. Queue/Table rates) |

### Entity Locked Transfers (2-entity critical section + 2 calls)

250 orchestration instances per run (500 locked debit/credit operations across 16 shared account entities), 64 max in-flight, 4 partitions. Every run verified unlock completion and exact net-zero balance conservation inside the timed window.

| Metric | `AzureBlobStorage` (v2) | DTFx `AzureStorage` (v2.9.1) | Difference |
| --- | ---: | ---: | --- |
| Throughput (orch/s) | **29.7** (27.7–31.8) | 20.4 (18.9–21.7) | **1.5× faster** |
| Latency — Mean | **1,911 ms** | 2,604 ms | **27% lower** |
| Latency — p50 | **987 ms** (980–1,213) | 2,048 ms (1,308–2,091) | **2.1× lower** |
| Latency — p95 | **6,395 ms** (5,913–6,738) | 7,165 ms (7,044–8,099) | **11% lower** |
| CPU (total / 250 orch) | **6.80 s** (6.38–7.57) | 14.76 s (13.76–15.81) | **2.2× less CPU** |
| CPU (ms / orch) | **27.2 ms** | 59.0 ms | **2.2× less CPU** |
| Peak Working Set (RSS) | **111.9 MiB** (110.6–118.0) | 160.8 MiB (156.8–164.7) | **30% less RAM** |
| HTTP requests / orch | **27.78** (6,946 / run) | 74.27 (18,567 / run) | **2.7× fewer calls** |
| Billable storage ops / 250 orch | **5,740** | 27,469 | **4.8× fewer ops** |
| Est. cost / 10,000 orch (GPv2 Hot LRS) | $0.923 ($0.918–$0.931) | **$0.208** ($0.205–$0.210) | 4.4× higher (Blob vs. Queue/Table rates) |

### Entity Cost Trade-Off

`AzureBlobStorage` cuts total HTTP calls by **2.1×–2.7×**, CPU by **1.7×–2.2×**, RAM by **16%–30%**, and median latency by **2.1×–3.7×** on entity workloads. However, Azure Blob Write and List transactions cost `$0.05 / 10,000` (12.5× higher than Azure Queue `$0.004 / 10,000` and 139× higher than Azure Table `$0.00036 / 10,000`), so DTFx has **2.8×–6.7× lower GPv2 transaction cost** on entity-heavy workloads. Choose `AzureBlobStorage` when low latency, lower worker CPU/RAM, and single-resource simplicity matter most; choose DTFx or Durable Task Scheduler (DTS) when minimizing raw GPv2 transaction spend on high-volume entity locking is the top priority.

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

Run the full 5-iteration orchestration benchmark suite from the repository root:

```powershell
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1
```

Run the 5-iteration interleaved Durable Entities and Locking comparison (`AzureBlobStorage` vs. DTFx `AzureStorage`):

```powershell
.\benchmarks\StorageBenchmarks\run-benchmarks.ps1 `
  -Providers blob,dtfx `
  -Scenarios entity-signals,entity-calls,entity-locked-transfers `
  -Iterations 5 `
  -SkipStorageLogAudit
```

See [benchmarks/StorageBenchmarks/README.md](../benchmarks/StorageBenchmarks/README.md) for all parameters, including quick smoke runs, wide fan-out scaling tests, and running against a real Azure Storage account.
