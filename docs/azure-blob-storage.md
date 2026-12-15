# Azure Blob Storage Backend

`Microsoft.DurableTask.AzureBlobStorage` is a lightweight, blobs-only backend for Durable Task .NET v2. It runs inside your application process and stores all workflow state in a single Azure Blob container.

![Azure Blob Storage Backend Layout](images/blob-storage-layout.svg)

## Why a blobs-only backend?

Traditional Azure Storage backends use both Azure Queues and Azure Tables. A short three-activity workflow can require more than a dozen queue and table calls, plus queue polling delays.

This backend is designed for **API scenarios** where you want durable execution with minimal latency and simple infrastructure:

- **One Azure resource**: Uses only Azure Blobs (no Azure Tables, no Azure Queues, no Event Hubs, no gRPC sidecar). Works identically with Azure Storage and Azurite.
- **Pipelined checkpointing**: Executes activities and timers immediately in memory while flushing turns asynchronously via a single-writer per-instance background loop. Fast sequential turns coalesce automatically into fewer `AppendBlock` calls, while client acknowledgements and cross-instance outbox messages still wait for durability.
- **Instant in-process notifications**: Waiting for a workflow to complete resolves directly in memory when the instance runs on the local worker.
- **Multi-worker concurrency and live failover**: Workers dynamically balance a fixed set of partitions (default: `4`, immutable after hub creation). If one worker crashes, surviving workers acquire its expired partition leases and resume in-progress workflows without restarting.
- **Low idle overhead**: Idle waiting orchestrations evict their history from memory while keeping lightweight timers in memory and renewing only the `P` partition leases.

**Current scope**: Supports orchestrations, activities, timers, external events, sub-orchestrations, retries, `ContinueAsNew`, Durable Entities and distributed entity locking (critical sections), management/query APIs, multi-worker partition balancing, durable outbox delivery, and live crash recovery.

## Getting Started

Register the backend with Microsoft Entra ID (recommended) or a connection string (including Azurite):

```csharp
using Azure.Identity;
using Microsoft.DurableTask.AzureBlobStorage;

builder.Services.AddAzureBlobDurableTask(
    storage =>
    {
        storage.AccountUri = new Uri("https://myaccount.blob.core.windows.net");
        storage.Credential = new DefaultAzureCredential();
        storage.ContainerName = "durabletask";
    },
    tasks =>
    {
        tasks.AddOrchestratorFunc<string, string>("Hello", async (ctx, name) =>
            await ctx.CallActivityAsync<string>("Greet", name));
        tasks.AddActivityFunc<string, string>("Greet", (_, name) => $"Hello, {name}!");
    });
```

For local development with Azurite, set `storage.ConnectionString = "UseDevelopmentStorage=true"` instead of `AccountUri`.

For a complete runnable example with Azurite setup instructions, see [samples/AzureBlobStorageConsoleApp](../samples/AzureBlobStorageConsoleApp/README.md).

## How Storage Is Organized

Everything lives in one blob container (default: `durabletask`) under these paths:

- **`hub.json` (Block Blob)** — Immutable hub configuration created once on startup. Stores `partitionCount` (default `4`) and prevents workers or clients from connecting with a different partition count later.
- **`partitions/p<NNN>` and `partitions/w-<workerId>` (Block Blobs)** — `p<NNN>` (`p000`–`p003` by default) is one lease blob per partition. Each active worker also holds a renewed lease on a worker presence blob (`w-<workerId>`). Workers list `partitions/` in one call to count leased `w-*` blobs, calculate fair-share partition ownership, and delete expired `w-*` markers left by crashed workers.
- **`instances/<id>.jsonl` (Append Blob)** — The durable event log for one orchestration (using the `.jsonl` extension and `application/x-ndjson` `Content-Type` from the default NDJSON serializer; custom `IHistoryLogSerializer` implementations can override `FileExtension` and `ContentType`). Each committed turn appends one line fenced by `If-Match: <ETag>` and `If-Append-Position-Equal`. HTTP metadata headers (`status`, `name`, `epoch`, `createdat`, `lastupdatedat`, `tags`) serve status checks and queries without downloading the log.
- **`entities/@<name>@<key>.json` (Block Blob)** — Current state, lock metadata, per-sender deduplication watermarks, backlog cursor, and undelivered outbox for one durable entity. Updated atomically in one `If-Match`-fenced `PUT` with summary metadata headers (`hasstate`, `lockedby`, `lastmodified`, `backlog`, `cleanable`, `epoch`, `commitid`).
- **`backlog/p<NNN>/@<name>@<key>/s<NNNNNN>.jsonl` (Append Blob)** — Per-entity overflow backlog created only when a locked or busy entity receives blocked non-owner messages. Spills an entire inbox poll in one `AppendBlock` call and drains in FIFO order on unlock via range reads.
- **`timers/p<NNN>/<dueTicks>-<msgId>` (Block Blob)** — Future-scheduled entity signals (`SignalEntityOptions.SignalTime`). Senders write scheduled signals here without touching the target entity blob or pinning an `active/` marker.
- **`active/p<NNN>/<id>` (Block Blob)** — A partitioned marker that exists while an orchestration is pending, running, or suspended, or while an entity has undelivered outbox messages or an unlocked non-empty backlog.
- **`inbox/p<NNN>/<msgId>` (Block Blob)** — A durable inbox for cross-worker client commands, cold client starts, and idempotent cross-instance outbox deliveries. Hot same-worker outbox calls use a local fast path when no local inbox uploads are pending for the target partition.

> Instance IDs containing special characters (such as `/`, spaces, non-BMP Unicode, or a trailing `.`) are safely UTF-8 percent-encoded in blob names.

## How a Workflow Runs

When a client schedules an auto-ID orchestration, the backend generates an ID that hashes to one of the local worker's owned partitions. Execution uses **pipelined checkpointing** (similar to DTS's Beskar engine): activities and timers start immediately in memory while at most one ETag-fenced `AppendBlock` flushes in the background. Fast sequential turns coalesce into a single append, while client acknowledgements (`ScheduleNew`, `RaiseEvent`, `WaitForInstanceCompletion`) and outbound outbox messages always wait for durability:

```mermaid
sequenceDiagram
    participant App as Your App (Client + Worker)
    participant Blob as Azure Blob Storage

    App->>Blob: Write active/p001/order-1/<execId> + create instances/order-1.jsonl (Running)
    Note over App: Run Turn 1 + start Activity 1 immediately
    App->>Blob: Append Turn 1 (If-Match ETag) [runs in parallel with Activity 1]
    Note over App: Fast follow-up turns run in memory & coalesce
    App->>Blob: Append coalesced Turns 2..N (If-Match ETag)
    App->>Blob: Update final metadata (Completed) + delete active/p001/order-1/<execId>
```

External client responses on an owned partition (`ScheduleNew`, `RaiseEvent`, `Terminate`, `Suspend`, `Resume`, `WaitForInstanceCompletion`) and outbound cross-instance messages (`SendEvent`, `CreateSubOrchestration`, child completions) are released **only after** their `AppendBlock` succeeds. Cold-client and cross-worker calls return after durably uploading their command blob to `inbox/p<NNN>/`. If the process crashes mid-flight, surviving workers recover from the last durable append and replay any unfinished activities (at-least-once).

## Reliability and Limits

### Partition leases and ETag fencing

Only the worker that owns partition `p` writes to instances hashed to `p`. Every append checks both `If-Match: <ETag>` and `If-Append-Position-Equal`, and every metadata update and reset checks `If-Match: <ETag>`. When a partition moves to another worker, recovery bumps each active instance's ETag with the new partition epoch. Any delayed write from a paused old worker fails immediately with HTTP 412.

### Multi-worker live failover and durable outbox

Workers maintain `P` partition leases (`LeaseDuration`, default 15 seconds), hold a renewed worker presence lease on `partitions/w-<workerId>`, and check `partitions/` on `PartitionRebalanceInterval` (default 5 seconds):

1. **Fair-share rebalancing**: Each rebalance pass lists `partitions/` once, counts leased `w-*` presence blobs to determine the active worker count, acquires unowned or expired partitions up to fair share, releases excess partitions when new workers join, and deletes expired `w-*` blobs from crashed workers.
2. **Live failover**: If one worker crashes, surviving workers detect the expired partition leases, acquire them, list only `active/p<NNN>/`, and resume every in-progress workflow with no restart.
3. **Cross-worker and cold client commands**: Commands targeting another worker's partition write a message to `inbox/p<NNN>/`. Each worker performs one worker-level `ListBlobs("inbox/")` check with exponential backoff (`50 ms` to `5 s`) when idle.
4. **Durable outbox**: Outbound external events, terminations, sub-orchestration starts, and child-to-parent completions commit atomically inside the source turn's `HistoryLogBatch` and deliver idempotently to `inbox/p<target>/` with receiver-side deduplication.

### Idle instance eviction and in-memory timers

When an active orchestration has no in-flight activities and stays idle past `IdleInstanceEvictionTimeout` (default 30 seconds), the worker evicts its history and extended session from memory while keeping lightweight timers in memory. History reloads from `instances/<id>.jsonl` automatically when a timer fires or an event arrives.

### Eternal orchestrations (`ContinueAsNew`) and the 50,000-block limit

Azure Append Blobs allow at most 50,000 committed blocks per blob:

- **`ContinueAsNew`**: Delivers pending outbox messages, writes the next generation's active marker (`active/p<NNN>/<id>/<nextExecId>`), atomically resets `instances/<id>.jsonl` to 0 bytes / 0 blocks under `If-Match: <ETag>`, and deletes the old generation's marker. No extra append to the old blob is required, so `ContinueAsNew` never hits the 50,000-block limit while resetting.
- **Automatic fail-safe**: If an orchestration without `ContinueAsNew` approaches 50,000 blocks (reserved 4-block safety margin), the backend aborts the turn and durably marks the orchestration `Failed` with `AppendBlobBlockLimitExceeded` so it never hits an unrecoverable storage error.

### Payloads larger than 4 MiB

Azure Append Blobs cap a single append at 4 MiB. Larger turns are split automatically into sequential 4 MiB chunks. If a process crashes between chunks, recovery detects the incomplete line, appends a recovery marker (`{"aborted":true}`), and skips both lines on subsequent reads.

### Durable Entities and Locking

Durable Entities share the same partition leases (`partitions/pNNN`), inbox poller (`inbox/pNNN/`), and active recovery scan (`active/pNNN/`) as orchestrations:

- **Transactional single-PUT commits**: Each entity stores its state, lock metadata, per-sender sequence watermarks, backlog cursor, and undelivered outbox in `entities/@<name>@<key>.json`. Eligible operations execute sequentially in one batch via `TaskEntityExecutor` and commit in one `If-Match`-fenced Block Blob `PUT` with a `commitid` header for safe retry reconciliation.
- **Distributed locking (critical sections)**: `LockEntitiesAsync` acquires locks hop-by-hop in canonical sorted `(Name, Key)` order to prevent deadlocks. A backend-owned committed lock ledger releases all held locks on every terminal exit, termination, nondeterminism, history-limit failure, or reset.
- **Append Blob backlog and control lane**: While an entity is locked, blocked non-owner messages spill in one `AppendBlock` call to `backlog/p<NNN>/@<name>@<key>/s<NNNNNN>.jsonl` so they do not rewrite the entity blob or stall `inbox/p<NNN>/`. Unlock and lock-owner calls bypass the backlog on a reserved control lane. When a backlog exceeds `MaxEntityBacklogBytes`, incoming two-way calls fail with `EntityBacklogLimitExceeded` while accepted signals are retained.
- **Scheduled signals**: Signals with a future `SignalTime` write directly to `timers/p<NNN>/<dueTicks>-<msgId>` and fire when due without loading or rewriting the entity blob early.
- **Storage cleanup**: `client.Entities.CleanEntityStorageAsync` releases orphaned locks (checking both terminal status and superseded execution IDs while keeping `Suspended` owners locked) and removes empty cleanable entities after `max(EntityDedupeRetention, 2 * IdleInstanceEvictionTimeout)`.

### Automatic Data Purge (TTL)

Auto-purge is enabled by default with a **7-day** TTL (`AutoPurge.TimeToLive = TimeSpan.FromDays(7)`) so terminal orchestration blobs do not accumulate without bound. To change the TTL, set per-status overrides, or disable auto-purge (`TimeToLive = null` or `Timeout.InfiniteTimeSpan`), configure `AutoPurge` on `AzureBlobStorageOptions`:

```csharp
builder.Services.AddAzureBlobDurableTask(
    storage =>
    {
        storage.AccountUri = new Uri("https://myaccount.blob.core.windows.net");
        storage.ContainerName = "durabletask";

        // Default TTL for all terminal statuses (Completed, Failed, Terminated).
        storage.AutoPurge.TimeToLive = TimeSpan.FromMinutes(5);

        // Optional per-status overrides: keep failed workflows longer for diagnostics,
        // or set Timeout.InfiniteTimeSpan to retain a status indefinitely.
        storage.AutoPurge.FailedTimeToLive = TimeSpan.FromHours(24);
        storage.AutoPurge.TerminatedTimeToLive = Timeout.InfiniteTimeSpan;
    },
    tasks => { /* ... */ });
```

How auto-purge operates:

- **Stamped `expiresat` metadata**: When an orchestration reaches a terminal status (`Completed`, `Failed`, or `Terminated`), the worker stamps `x-ms-meta-expiresat` in the existing final `SetMetadata` call (**0 extra HTTP calls**). Active, pending, and suspended orchestrations never receive an expiration stamp and are never purged.
- **Logical expiration on reads**: Once `UtcNow >= expiresat`, `GetInstanceAsync`, `GetAllInstancesAsync`, `GetOrchestrationHistoryAsync`, `RestartAsync`, and deduplication checks treat the instance as purged immediately — even before background deletion completes.
- **Fast-path in-memory deletion**: Each worker enqueues its completed instances into a bounded in-memory min-heap (`MaxInMemoryQueueSize`, default `100,000`) and deletes expired blobs using `If-Match: <ETag>` with bounded concurrency (`MaxConcurrentDeletes`, default `16`). If a caller recreates the same instance ID before TTL expires, the ETag changes, Azure returns HTTP 412, and the stale delete is skipped safely.
- **Delayed Partition 0 fallback sweep**: To recover expirations lost across crashes, restarts, or queue overflow, only the worker that owns `partitions/p000` runs a background `ListBlobs("instances/")` sweep after `InitialSweepDelay` (default `30s`) and then every `SweepInterval` (default `15m`). Partition recovery stays strictly $O(\text{active})$ with 0 ms added startup latency.
- **Foreground priority**: If Azure Storage returns HTTP `429` or `503` during purging, the purge loops yield with exponential backoff (`1s` to `30s`) so live API traffic keeps priority.

> **Recommendation on Blob Soft Delete**: `Delete Blob` requests are free in Azure Blob Storage billing, but if **Blob Soft Delete** is enabled on the storage account (often 7 days by default), deleted blobs continue to accrue soft-deleted storage capacity charges until the retention period ends. Disable Blob Soft Delete (or use a dedicated storage account with soft delete off) for high-churn ephemeral orchestration workloads.

> **Minimum TTL**: Finite TTL values must be greater than `TimeSpan.Zero`. Use at least 1–5 minutes in multi-replica deployments so remote `WaitForInstanceCompletionAsync` pollers, partition failovers, and client retries can read the terminal result before expiration.

## What the Blob Data Looks Like

By default, the append log uses human-readable **UTF-8 NDJSON** (one JSON object per line), so you can inspect any workflow directly in Azure Storage Explorer. You can plug in a different codec (such as compressed binary frames) via `AzureBlobStorageOptions.HistoryLogSerializer`.

### 1. Blob metadata headers (`instances/order-42.jsonl`)

```http
x-ms-meta-instanceid: order-42
x-ms-meta-name: OrderWorkflow
x-ms-meta-version: v1
x-ms-meta-executionid: 7a3f9c2e8b1d4a6f9e0c1b2a3d4e5f60
x-ms-meta-status: Completed
x-ms-meta-createdat: 2026-12-09T14:30:00.1234567Z
x-ms-meta-lastupdatedat: 2026-12-09T14:30:01.3420000Z
x-ms-meta-expiresat: 2026-12-09T14:35:01.3420000Z
x-ms-meta-tags: eyJlbnYiOiJwcm9kIiwidGVhbSI6ImNoZWNrb3V0In0=
```

*(Base64 `tags` decodes to `{"env":"prod","team":"checkout"}`.)*

### 2. Append Blob body (`instances/order-42.jsonl`)

In storage, each batch is a single compact JSON line separated by `\n`. The two turns below are formatted across multiple lines for readability:

**Line 1 — Start + Turn 1 (schedules `ChargeCard` and sets custom status):**

```json
{
  "events": [
    { "type": "OrchestratorStarted", "id": -1, "ts": "2026-12-09T14:30:00.1200000Z" },
    {
      "type": "ExecutionStarted",
      "id": -1,
      "ts": "2026-12-09T14:30:00.1000000Z",
      "name": "OrderWorkflow",
      "version": "v1",
      "input": "{\"orderId\":42,\"amount\":49.95}",
      "instance": { "instanceId": "order-42", "executionId": "7a3f9c2e8b1d4a6f9e0c1b2a3d4e5f60" },
      "tags": { "env": "prod", "team": "checkout" }
    },
    {
      "type": "TaskScheduled",
      "id": 0,
      "ts": "2026-12-09T14:30:00.1350000Z",
      "name": "ChargeCard",
      "version": "v1",
      "input": "{\"orderId\":42,\"amount\":49.95}"
    },
    { "type": "OrchestratorCompleted", "id": -1, "ts": "2026-12-09T14:30:00.1350000Z" }
  ],
  "hasCustomStatus": true,
  "customStatus": "\"Charging card\""
}
```

**Line 2 — Activity completion + Turn 2 (completes orchestration):**

```json
{
  "events": [
    { "type": "OrchestratorStarted", "id": -1, "ts": "2026-12-09T14:30:01.3400000Z" },
    { "type": "TaskCompleted", "id": -1, "ts": "2026-12-09T14:30:01.3380000Z", "taskId": 0, "result": "\"receipt-99\"" },
    { "type": "ExecutionCompleted", "id": -1, "ts": "2026-12-09T14:30:01.3420000Z", "status": "Completed", "result": "{\"receipt\":\"receipt-99\"}" },
    { "type": "OrchestratorCompleted", "id": -1, "ts": "2026-12-09T14:30:01.3420000Z" }
  ],
  "hasCustomStatus": true,
  "customStatus": "\"Paid\""
}
```

If an activity fails, the batch includes a `TaskFailed` event with a `failure` object (`errorType`, `errorMessage`, `stackTrace`, optional `properties`, and optional `inner`). When a separate client process sends an external event or termination signal while another worker owns the partition, it writes a message to `inbox/p<NNN>/`. Events arriving before a delayed `StartAt` time are persisted durably in `instances/<id>.jsonl` with `"unprocessed": true` so they survive crashes before Turn 1 executes.

### 3. Active marker blob (`active/p001/order-42/<executionId>`)

Written before Turn 1 (or before a `ContinueAsNew` reset, with optional `"carryover"` events, `"recentMsgIds"`, and `"pendingOutbox"`) and deleted on completion or generation replacement:

```json
{
  "executionId": "7a3f9c2e8b1d4a6f9e0c1b2a3d4e5f60",
  "pendingStart": {
    "type": "ExecutionStarted",
    "id": -1,
    "ts": "2026-12-09T14:30:00.1000000Z",
    "name": "OrderWorkflow",
    "version": "v1",
    "input": "{\"orderId\":42,\"amount\":49.95}",
    "instance": { "instanceId": "order-42", "executionId": "7a3f9c2e8b1d4a6f9e0c1b2a3d4e5f60" }
  }
}
```

### 4. Truncated multi-chunk recovery

If a >4 MiB append is interrupted mid-write, recovery appends `{"aborted":true}` on the next line and skips both lines when reading:

```text
{"events":[{"type":"OrchestratorStarted",...,"result":"\"partial-payload-cut-off
{"aborted":true}
{"events":[{"type":"OrchestratorStarted",...,"result":"\"complete-reexecuted-payload\""}]}
```

## Key Configuration Options

| Option | Default | Description |
| --- | --- | --- |
| `AccountUri` / `Credential` | — | Storage account URI with `TokenCredential` (defaults to `DefaultAzureCredential`). |
| `ConnectionString` | — | Storage connection string (for Azurite or key-based auth). Set this or `AccountUri`, not both. |
| `ContainerName` | `"durabletask"` | Blob container name. |
| `PartitionCount` | `4` | Fixed partition count (1–256). Persisted in `hub.json` and immutable after hub creation. |
| `LeaseDuration` | `15s` | Partition lease duration (15–60 seconds). Shorter leases speed up hard-crash failover. |
| `PartitionRebalanceInterval` | `5s` | How often workers check `partitions/` for rebalancing and failover. |
| `InboxPollingInterval` / `MaxInboxPollingInterval` | `50ms` / `5s` | Adaptive worker-level inbox polling interval for cross-worker and cold-client messages. |
| `IdleInstanceEvictionTimeout` | `30s` | How long idle orchestration history stays in memory before eviction (timers stay in memory). |
| `MaxAppendBlockSizeBytes` | `4 MiB` | Chunk threshold for automatic multi-block appends. |
| `MaxHistoryBlobSizeBytes` | `64 MiB` | Maximum allowed history blob download size. |
| `MaxConcurrentOrchestrations` / `MaxConcurrentActivities` | `64` / `128` | Per-worker concurrency limits for orchestrations and activities. |
| `MaxConcurrentEntities` / `MaxConcurrentOutboxDeliveries` | `64` / `64` | Per-worker concurrency limits for entity batch execution and parallel outbox delivery. |
| `MaxEntityBlobSizeBytes` / `MaxEntityBacklogBytes` | `16 MiB` / `64 MiB` | Entity snapshot size cap and locked/slow entity backlog backpressure ceiling. |
| `MaxLockSetSize` | `64` | Maximum number of entities locked in a single critical section. |
| `EntityDedupeRetention` | `15m` | Minimum retention window for client deduplication records and empty entity cleanup. |
| `HistoryLogSerializer` | NDJSON | Optional custom `IHistoryLogSerializer` implementation. |
| `AutoPurge.TimeToLive` | `7d` | Default TTL after terminal completion. Set to `null` or `Timeout.InfiniteTimeSpan` to disable. Also supports `CompletedTimeToLive`, `FailedTimeToLive`, and `TerminatedTimeToLive` overrides. |
| `AutoPurge.SweepInterval` / `InitialSweepDelay` | `15m` / `30s` | Partition-0 background fallback sweep interval and post-acquisition delay. |
| `AutoPurge.MaxInMemoryQueueSize` / `MaxConcurrentDeletes` | `100,000` / `16` | In-memory expiry queue cap and parallel delete concurrency limit per worker. |

## Performance

See [Performance Benchmarks](benchmarks.md) for throughput, latency, CPU, memory, and estimated Azure Storage cost comparisons against DTFx `AzureStorage`.

## Appendix: Auto-Purge Design Decisions

This appendix summarizes the key trade-offs that shaped the automatic data purge design.

1. **Why an in-SDK auto-purge engine instead of native Azure Blob Storage TTL?**
   - **Blob Lifecycle Management** supports deleting append blobs, but only at whole-day granularity (`daysAfterModificationGreaterThan`) on a ~24-hour cycle. It cannot enforce minute-level TTLs for short-lived API workflows, cannot distinguish active long-running workflows from terminal ones without extra Blob Index Tags, and does not run in Azurite.
   - **`Set Blob Expiry` (`?comp=expiry`)** supports minute/millisecond expiration, but Azure restricts it to accounts with Hierarchical Namespace (HNS) enabled (Azure Data Lake Storage Gen2). Standard flat-namespace Blob Storage accounts and Azurite do not support it.
   - Users can still add a whole-day Blob Lifecycle Management rule as an optional production backstop when all replicas are offline for days.

2. **Why Hybrid (in-memory min-heap + Partition 0 fallback sweep) instead of a durable `purge/` prefix?**
   - A per-instance durable purge marker (`purge/pNNN/<expireTicks>-<id>`) adds one `PutBlob` write and one `DeleteBlob` per orchestration (259M+ extra write transactions/month at 100 workflows/sec).
   - The hybrid design adds **0 extra writes** and **0 list calls** on the hot path, scales delete throughput horizontally across all replicas (`Delete Blob` is free and ~5× lighter in RPS than creating and running an orchestration), and recovers crash/restart orphans through a low-frequency Partition 0 sweep that reuses the existing `partitions/p000` lease for single-leader election.

3. **Why keep `instances/<id>.jsonl` flat instead of partitioned (`instances/pNNN/<id>.jsonl`)?**
   - Control-plane workloads typically use random GUID instance IDs (already evenly spread across Azure Storage key ranges) and stay well below millions of retained blobs.
   - A flat `instances/` layout lets operators open `instances/<id>.jsonl` directly in Azure Storage Explorer without computing a partition hash, preserves single-prefix `InstanceIdPrefix` queries, and keeps historical instance blobs decoupled from `PartitionCount` to simplify future partition-count resharding.

4. **Why Cosmos DB-inspired logical expiration, stamped `expiresat`, and delayed background GC?**
   - **No startup impact**: `RecoverPartitionAsync` remains strictly $O(\text{active})$. The Partition 0 sweep waits `InitialSweepDelay` in the background and backs off on HTTP `429`/`503` so foreground API traffic always keeps priority.
   - **Instant logical expiration**: Hiding terminal blobs once `UtcNow >= expiresat` delivers exact TTL semantics on reads, queries, and deduplication even while background deletion catches up.
   - **Stamped `expiresat` metadata**: Writing `x-ms-meta-expiresat` during the existing final `SetMetadata` call adds zero extra storage calls, exposes expiration times directly in Storage Explorer, keeps cold clients consistent with workers, and prepares the storage schema for future per-orchestration TTL overrides.

5. **Why disallow `TimeSpan.Zero`?**
   - In multi-replica deployments, `WaitForInstanceCompletionAsync` does not always resolve from local worker memory (for example, explicit caller-supplied instance IDs hashed to another replica, partition failovers, replica counts above `PartitionCount`, or fast completions finishing before the waiter attaches). Deleting immediately on completion would cause remote pollers to observe `null` and wait until timeout. Requiring a strictly positive TTL avoids this race.
