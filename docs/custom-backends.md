# Building Custom Backends

Durable Task .NET v2 lets you plug in your own in-process storage backend (such as SQLite, PostgreSQL, or Redis) without taking any dependency on gRPC or Protobuf.

```mermaid
flowchart LR
    App["Your App<br/>(Client + Worker)"] --> Backend["Your Backend<br/>(Store + Leases)"]
    Backend --> Engine["Native SDK Executors<br/>(Replay + Activities + Entities)"]
```

## What You Need

Reference only the three core v2 packages:

- `Microsoft.DurableTask.Abstractions`
- `Microsoft.DurableTask.Client`
- `Microsoft.DurableTask.Worker`

## Four Responsibilities of a Custom Backend

1. **Client (`DurableTaskClient`)** — Subclass `DurableTaskClient` to start instances, query status and history, raise external events, suspend/resume, terminate, restart, and purge.
2. **Worker (`DurableTaskWorker`)** — Subclass `DurableTaskWorker` (`BackgroundService`) to start background processing, recover unfinished instances, and shut down cleanly.
3. **State and durability** — Persist committed `HistoryEvent` records, guard concurrent updates (for example, with locks, leases, or optimistic concurrency), and commit each turn's actions **before** dispatching activities or timers.
4. **Execution** — Run user code using the built-in native executors in `Microsoft.DurableTask.Worker.Execution`:
   - Use **`DurableTaskExecutor`** for simple stateless per-turn replay.
   - Or keep a **`TaskOrchestrationExecutor`** in memory per active instance and call `ExecuteNewEvents` for lower latency.

## Wiring with Dependency Injection

Register your client and worker using the standard builder hooks:

```csharp
services.AddDurableTaskClient(builder =>
{
    builder.UseBuildTarget<MyCustomClient>();
    builder.RegisterDirectly();
});

services.AddDurableTaskWorker(builder =>
{
    builder.UseBuildTarget<MyCustomWorker>();
    builder.AddTasks(tasks => { /* register orchestrators and activities */ });
});
```

## Reference Implementations

Look at the two native in-process backends in this repository for working examples:

- **`src/InProcessTestHost`** — Minimal in-memory backend using `DurableTaskExecutor` (stateless replay). Good starting point for understanding the contract.
- **`src/AzureBlobStorage`** — Production-oriented blobs-only backend using extended sessions, coalesced commits, blob leases, and startup crash recovery.
