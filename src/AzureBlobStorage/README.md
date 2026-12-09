# Microsoft.DurableTask.AzureBlobStorage

`Microsoft.DurableTask.AzureBlobStorage` is a native Azure Blob Storage backend for Durable Task v2 (`net10.0`). It has no dependency on `Microsoft.Azure.DurableTask.Core`, `Google.Protobuf`, or gRPC.

## Design goals

This backend targets low-latency API scenarios that need durable execution without distributed fan-out across multiple workers:

- **Blobs only**: Stores all state in one Azure Blob container (no Azure Tables or Azure Queues).
- **Per-instance Append Blobs**: Stores each orchestration log at `instances/{encodedInstanceId}` and resets the blob under the active lease on `ContinueAsNew` to reset the 50,000-block limit.
- **Coalesced turn commits**: Combines initial start + Turn 1 and completion events + next turn decisions into one `AppendBlock` call while keeping strict durability before side effects and at-least-once activity execution.
- **Per-instance lease fencing and crash recovery**: Uses `active/{encodedInstanceId}` markers for O(active) startup recovery and per-instance blob leases with append-position guards for safe rolling restarts.
- **Automatic 4 MiB chunking**: Splits appends larger than 4 MiB across sequential `AppendBlock` calls with safe truncated-tail recovery.
- **Configurable frame codec**: Defaults to UTF-8 NDJSON (`NdjsonHistoryLogSerializer`) and supports custom codecs through `IHistoryLogSerializer`.

## Quick start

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
        tasks.AddOrchestratorFunc<string, string>("HelloOrch", async (ctx, name) =>
        {
            return await ctx.CallActivityAsync<string>("SayHello", name);
        });
        tasks.AddActivityFunc<string, string>("SayHello", (_, name) => $"Hello, {name}!");
    });
```

You can also configure a connection string (including Azurite via `"UseDevelopmentStorage=true"`) with `storage.ConnectionString` or the `UseAzureBlobStorage(...)` extensions on `IDurableTaskWorkerBuilder` and `IDurableTaskClientBuilder`.

## Scope

Supported: orchestrations, activities, timers, external events, sub-orchestrations, retries, `ContinueAsNew`, crash recovery, and management/query APIs (`GetInstanceAsync`, `GetAllInstancesAsync`, `GetOrchestrationHistoryAsync`, `WaitForInstanceStartAsync`, `WaitForInstanceCompletionAsync`, `TerminateInstanceAsync`, `SuspendInstanceAsync`, `ResumeInstanceAsync`, `RestartAsync`, `PurgeInstanceAsync`, `PurgeAllInstancesAsync`).

Out of scope in this initial release: Durable Entities and multi-worker distributed fan-out.
