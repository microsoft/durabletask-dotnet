# SDK Architecture

Durable Task .NET v2 separates **what your workflow does** from **where its state lives**. The core SDK targets .NET 10 (`net10.0`) and has no dependency on `DurableTask.Core`, Protobuf, or gRPC.

![Durable Task .NET v2 Overview](images/sdk-overview.svg)

## Core Concepts

An application uses three building blocks:

- **Orchestrations** coordinate work. You write them as deterministic C# `async` methods that call activities, wait on durable timers, wait for external events, or run sub-orchestrations.
- **Activities** do the real work (HTTP calls, database writes, file I/O). Activities can be non-deterministic and run at least once.
- **Entities** hold small, keyed pieces of state (such as a counter or shopping cart) and process operations one at a time.

A **client** (`DurableTaskClient`) starts, queries, signals, and manages instances. A **worker** (`DurableTaskWorker`) runs your orchestrations, activities, and entities.

## How Deterministic Replay Works

Instead of keeping a thread alive for hours or days, the SDK records every completed step as a **history event** (`HistoryEvent`).

When a new event arrives (for example, an activity finishes or a timer fires), the worker re-runs your orchestrator from the beginning:

1. **Replay past steps**: Already-completed tasks return their recorded results immediately from history without running the activity again.
2. **Verify determinism**: Each scheduled task is matched against history. If the code produces a different task order or name than history recorded, the SDK fails the orchestration with `NonDeterministicOrchestrationException`.
3. **Emit new actions**: When the orchestrator reaches a new `await`, it pauses and returns immutable **actions** (schedule activity, create timer, complete orchestration) for the backend to commit.

```mermaid
sequenceDiagram
    participant Backend
    participant Worker as Worker (Replay Engine)
    participant Code as Your Orchestrator

    Backend->>Worker: Past history + new event
    Worker->>Code: Run from start (past steps return cached results)
    Code-->>Worker: Pause at next await
    Worker-->>Backend: New actions to commit (e.g., schedule activity)
```

> **Tip:** To avoid replaying long histories on every turn, a backend can keep an active orchestrator in memory (an **extended session**) and feed only new events. If the process restarts, full replay produces the exact same state.

Because orchestrators replay, always use `context.CurrentUtcDateTime` for time and `context.NewGuid()` for GUIDs, and keep I/O inside activities. The Roslyn analyzer package (`Microsoft.DurableTask.Analyzers`) checks these rules at build time.

## Package Structure

### Core packages (zero Protobuf, zero gRPC)

- **`Microsoft.DurableTask.Abstractions`** — Base classes for orchestrators, activities, and entities, plus immutable history events (`Microsoft.DurableTask.History`), retry policies, and data converters.
- **`Microsoft.DurableTask.Client`** — The `DurableTaskClient` and `DurableEntityClient` base classes and DI builders.
- **`Microsoft.DurableTask.Worker`** — The native .NET replay engine, activity and entity executors, immutable action records, and worker DI builders.

### Backends and optional packages

- **In-process backends**: `Microsoft.DurableTask.AzureBlobStorage` (blobs-only durable execution) and `Microsoft.DurableTask.InProcessTestHost` (in-memory testing).
- **Remote gRPC backends**: `Microsoft.DurableTask.Grpc`, `Client.Grpc`, `Worker.Grpc`, and the `AzureManaged` packages for Azure Durable Task Scheduler (DTS) and Azure Functions.
- **Optional extensions & tooling**: Source generators (`Generators`), Roslyn analyzers (`Analyzers`), large-payload externalization (`Extensions.AzureBlobPayloads`), history export (`ExportHistory`), and recurring schedules (`ScheduledTasks`).

## In-Process vs. Remote Execution

Both modes run the exact same user code and native executors:

- **In-process mode** runs the client, worker, and backend inside your application process. Calls go straight through memory with no gRPC serialization or sidecar process. This gives the lowest latency for single-app APIs and tests.
- **Remote gRPC mode** connects your client and worker to an external service (such as Durable Task Scheduler) over HTTP/2 Protobuf. The gRPC packages translate between Protobuf wire messages and the SDK's immutable .NET types at the transport edge. This supports multi-worker scale-out and cross-language workflows.

## What Changed in v2

- Removed the `Microsoft.Azure.DurableTask.Core`, `Newtonsoft.Json`, and legacy `Grpc.Core` dependencies.
- Targeted `net10.0` across runtime packages (analyzers and source generators stay on `netstandard2.0`).
- Introduced immutable native history and action records, plus a native .NET replay engine.
- Removed obsolete v1 flags and shims (entities are always enabled, explicit entity events are always used, and `GetInstanceAsync` replaces `GetInstancesAsync`).
