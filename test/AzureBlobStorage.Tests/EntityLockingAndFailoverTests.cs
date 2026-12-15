// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public class EntityLockingAndFailoverTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockEntitiesAsync_ConcurrentTransfersAcrossUnsortedPairs_ConservesBalanceWithoutDeadlock(bool enableLocalFastPath)
    {
        // Arrange: 20 concurrent bidirectional transfers across 4 accounts (unsorted pairs -> global sort prevents deadlock).
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AccountEntity>("Account");
                tasks.AddOrchestratorFunc<TransferRequest, bool>("Transfer", async (ctx, req) =>
                {
                    EntityInstanceId from = new("Account", req.From);
                    EntityInstanceId to = new("Account", req.To);
                    // Deliberately pass unsorted order (to, from) to verify canonical sorting.
                    await using (await ctx.Entities.LockEntitiesAsync(to, from))
                    {
                        int balance = await ctx.Entities.CallEntityAsync<int>(from, "Get");
                        if (balance < req.Amount)
                        {
                            return false;
                        }

                        await ctx.Entities.CallEntityAsync<int>(from, "Add", -req.Amount);
                        await ctx.Entities.CallEntityAsync<int>(to, "Add", req.Amount);
                        return true;
                    }
                });
            },
            configureOptions: opts =>
            {
                opts.EnableLocalFastPathOutbox = enableLocalFastPath;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        string[] keys = ["a", "b", "c", "d"];
        foreach (string k in keys)
        {
            await harness.Client.Entities.SignalEntityAsync(new EntityInstanceId("Account", k), "Add", 1000);
        }

        await WaitUntilAsync(async () =>
        {
            foreach (string k in keys)
            {
                EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
                if (m is not { IncludesState: true, State: 1000 })
                {
                    return false;
                }
            }

            return true;
        });

        // Act
        List<Task<OrchestrationMetadata>> runs = [];
        for (int i = 0; i < 20; i++)
        {
            string from = keys[i % keys.Length];
            string to = keys[(i + 1 + (i % 2)) % keys.Length];
            if (from == to)
            {
                to = keys[(i + 1) % keys.Length];
            }

            string id = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
                "Transfer",
                new TransferRequest(from, to, 10 + (i % 5)));
            runs.Add(harness.Client.WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true));
        }

        OrchestrationMetadata[] completed = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(15));

        // Assert: All transfers succeeded, all locks released, and total balance conserved at 4,000!
        Assert.All(completed, m => Assert.Equal(OrchestrationRuntimeStatus.Completed, m.RuntimeStatus));
        await WaitUntilAsync(async () =>
        {
            foreach (string k in keys)
            {
                EntityMetadata? m = await harness.Client.Entities.GetEntityAsync(new EntityInstanceId("Account", k), includeState: false);
                if (m?.LockedBy is not null)
                {
                    return false;
                }
            }

            return true;
        });

        int totalBalance = 0;
        foreach (string k in keys)
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
            Assert.NotNull(m);
            Assert.Null(m!.LockedBy);
            totalBalance += m.State;
        }

        Assert.Equal(4000, totalBalance);
    }

    [Fact]
    public async Task LockedEntity_SpillsNonOwnerSignalsToAppendBlobBacklog_AndDrainsFifoOnUnlock()
    {
        // Arrange: Orchestration holds lock on LogEntity while waiting on external event "release".
        // External signals sent while locked must spill to backlog/ (NOT execute early!), while owner call bypasses backlog!
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId logId = new("Log", "seq-1");

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AppendLogEntity>("Log");
                tasks.AddOrchestratorFunc("LockHolder", async ctx =>
                {
                    await using (await ctx.Entities.LockEntitiesAsync(logId))
                    {
                        await ctx.Entities.CallEntityAsync(logId, "Append", "owner-1");
                        await ctx.WaitForExternalEvent<string>("release");
                        await ctx.Entities.CallEntityAsync(logId, "Append", "owner-2");
                    }

                    return "done";
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        // Act
        string holderId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("LockHolder");
        await WaitUntilAsync(async () =>
        {
            EntityMetadata<List<string>>? m = await harness.Client.Entities.GetEntityAsync<List<string>>(logId);
            return m is { LockedBy: not null, IncludesState: true } && m.State.Contains("owner-1");
        });

        // Send 5 non-owner signals while entity is locked.
        for (int i = 1; i <= 5; i++)
        {
            await harness.Client.Entities.SignalEntityAsync(logId, "Append", $"ext-{i}");
        }

        // Wait for non-owner signals to spill to backlog/ (inbox becomes empty, entity state still only has "owner-1").
        await WaitUntilAsync(() => Task.FromResult(
            store.ListBlobNames(BlobNaming.EntityBacklogPrefix).Count == 1
            && store.ListBlobNames(BlobNaming.InboxPrefix).Count == 0));

        EntityMetadata<List<string>>? midState = await harness.Client.Entities.GetEntityAsync<List<string>>(logId);
        Assert.NotNull(midState);
        Assert.Equal(["owner-1"], midState!.State);
        Assert.Equal(holderId, midState.LockedBy);

        // Release lock -> owner-2 runs inside critical section, then ext-1..ext-5 drain strictly FIFO!
        await harness.Client.RaiseEventAsync(holderId, "release", "go");
        await harness.Client.WaitForInstanceCompletionAsync(holderId).WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<List<string>>? m = await harness.Client.Entities.GetEntityAsync<List<string>>(logId);
            return m is { LockedBy: null, IncludesState: true } && m.State.Count == 7;
        });

        // Assert
        EntityMetadata<List<string>>? finalState = await harness.Client.Entities.GetEntityAsync<List<string>>(logId);
        Assert.NotNull(finalState);
        Assert.Equal(["owner-1", "owner-2", "ext-1", "ext-2", "ext-3", "ext-4", "ext-5"], finalState!.State);
        Assert.Null(finalState.LockedBy);
        Assert.Empty(store.ListBlobNames(BlobNaming.EntityBacklogPrefix));
    }

    [Fact]
    public async Task LockedEntity_BacklogExceedingMaxEntityBacklogBytes_FailsCallsWithBackpressureAndRetainsSignals()
    {
        // Arrange: Tiny 64 KiB backlog limit; fill backlog with large signals while locked, then issue a two-way CallEntity.
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId id = new("Log", "bp-1");

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AppendLogEntity>("Log");
                tasks.AddOrchestratorFunc("Holder", async ctx =>
                {
                    await using (await ctx.Entities.LockEntitiesAsync(id))
                    {
                        await ctx.Entities.CallEntityAsync(id, "Append", "locked");
                        await ctx.WaitForExternalEvent<string>("unlock");
                    }

                    return "unlocked";
                });
                tasks.AddOrchestratorFunc("BlockedCaller", async ctx =>
                {
                    try
                    {
                        await ctx.Entities.CallEntityAsync(id, "Append", new string('c', 10 * 1024));
                        return "succeeded";
                    }
                    catch (EntityOperationFailedException ex)
                    {
                        return ex.FailureDetails.ErrorType;
                    }
                });
            },
            configureOptions: opts =>
            {
                opts.MaxEntityBacklogBytes = 64 * 1024;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        // Act
        string holderId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Holder");
        await WaitUntilAsync(async () =>
        {
            EntityMetadata? m = await harness.Client.Entities.GetEntityAsync(id, includeState: false);
            return m?.LockedBy == holderId;
        });

        // Push 4 x 20 KiB signals (~80 KiB > 64 KiB limit) into backlog.
        for (int i = 0; i < 4; i++)
        {
            await harness.Client.Entities.SignalEntityAsync(id, "Append", new string((char)('a' + i), 20 * 1024));
        }

        await WaitUntilAsync(() => Task.FromResult(
            store.ListBlobNames(BlobNaming.EntityBacklogPrefix).Count == 1
            && store.ListBlobNames(BlobNaming.InboxPrefix).Count == 0));

        // Now send a two-way call from another orchestration -> must fail fast with EntityBacklogLimitExceeded!
        string callerId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("BlockedCaller");
        OrchestrationMetadata callerDone = await harness.Client
            .WaitForInstanceCompletionAsync(callerId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Release lock -> all 4 accepted signals must still drain without being dropped!
        await harness.Client.RaiseEventAsync(holderId, "unlock", "now");
        await harness.Client.WaitForInstanceCompletionAsync(holderId).WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<List<string>>? m = await harness.Client.Entities.GetEntityAsync<List<string>>(id);
            return m is { LockedBy: null, IncludesState: true } && m.State.Count == 5;
        });

        // Assert
        Assert.Equal("EntityBacklogLimitExceeded", callerDone.ReadOutputAs<string>());
    }

    [Fact]
    public async Task OrchestrationTerminatedWhileHoldingLock_ReleasesEntityLocks()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId a = new("Account", "term-a");
        EntityInstanceId b = new("Account", "term-b");

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AccountEntity>("Account");
                tasks.AddOrchestratorFunc("HoldAndWait", async ctx =>
                {
                    await using (await ctx.Entities.LockEntitiesAsync(a, b))
                    {
                        await ctx.Entities.CallEntityAsync<int>(a, "Add", 1);
                        await ctx.WaitForExternalEvent<string>("never");
                    }

                    return "done";
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("HoldAndWait");
        await WaitUntilAsync(async () =>
        {
            EntityMetadata? ma = await harness.Client.Entities.GetEntityAsync(a, includeState: false);
            EntityMetadata? mb = await harness.Client.Entities.GetEntityAsync(b, includeState: false);
            return ma?.LockedBy == orchId && mb?.LockedBy == orchId;
        });

        await harness.Client.TerminateInstanceAsync(orchId, new TerminateInstanceOptions { Output = "abort" });
        OrchestrationMetadata terminated = await harness.Client
            .WaitForInstanceCompletionAsync(orchId)
            .WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata? ma = await harness.Client.Entities.GetEntityAsync(a, includeState: false);
            EntityMetadata? mb = await harness.Client.Entities.GetEntityAsync(b, includeState: false);
            return ma?.LockedBy is null && mb?.LockedBy is null;
        });

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, terminated.RuntimeStatus);
    }

    [Fact]
    public async Task OrchestrationLimitExceededWhileHoldingLock_ReleasesCommittedLocksViaLedger()
    {
        // Arrange (H4): Hold lock on entity A, then exceed MaxHistoryBlobSizeBytes -> backend committed lock ledger MUST unlock A!
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId a = new("Account", "limit-a");

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AccountEntity>("Account");
                tasks.AddActivityFunc<string, string>("BigAct", (_, s) => s);
                tasks.AddOrchestratorFunc("LockThenOverflow", async ctx =>
                {
                    await using (await ctx.Entities.LockEntitiesAsync(a))
                    {
                        await ctx.Entities.CallEntityAsync<int>(a, "Add", 1);
                        // Exceed 64 KiB history blob limit inside critical section.
                        await ctx.CallActivityAsync<string>("BigAct", new string('x', 50 * 1024));
                    }

                    return "never";
                });
            },
            configureOptions: opts =>
            {
                opts.MaxHistoryBlobSizeBytes = 64 * 1024;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("LockThenOverflow");
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata? ma = await harness.Client.Entities.GetEntityAsync(a, includeState: false);
            return ma is not null && ma.LockedBy is null;
        });

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Failed, done.RuntimeStatus);
        Assert.Equal("HistorySizeLimitExceeded", done.FailureDetails?.ErrorType);
        EntityMetadata<int>? finalA = await harness.Client.Entities.GetEntityAsync<int>(a);
        Assert.NotNull(finalA);
        Assert.Equal(1, finalA!.State);
        Assert.Null(finalA.LockedBy);
    }

    [Fact]
    public async Task SilentRetry412And409_CommitIdReconciliation_SucceedsWithoutDuplicateExecution()
    {
        // Arrange (H2): Inject synthetic BlobAlreadyExistsException after first entity create PUT commits,
        // and BlobLeaseFencedException after second entity update PUT commits.
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId id = new("Account", "retry-412");
        string entityBlob = BlobNaming.EntityBlobName(id);
        int putCount = 0;

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AccountEntity>("Account");
                tasks.AddOrchestratorFunc("TwoCalls", async ctx =>
                {
                    int first = await ctx.Entities.CallEntityAsync<int>(id, "Add", 10);
                    int second = await ctx.Entities.CallEntityAsync<int>(id, "Add", 20);
                    return first + second;
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && string.Equals(blob, entityBlob, StringComparison.Ordinal))
            {
                int n = Interlocked.Increment(ref putCount);
                if (n == 1)
                {
                    throw new BlobAlreadyExistsException("Simulated SDK retry 409 after committed create!");
                }

                if (n == 2)
                {
                    throw new BlobLeaseFencedException("Simulated SDK retry 412 after committed update!");
                }
            }
        };

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("TwoCalls");
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: Exact state = 30 (no duplicate add!), first=10, second=30 -> 40.
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal(40, done.ReadOutputAs<int>());
        EntityMetadata<int>? finalMeta = await harness.Client.Entities.GetEntityAsync<int>(id);
        Assert.Equal(30, finalMeta!.State);
    }

    [Fact]
    public async Task PerSenderSequenceDedupe_RedeliveryAfterManyInterveningMessages_NeverExecutesTwice()
    {
        // Arrange (R1 / C1): Deliver seq=1 from sender "orch:o1:e1", then 50 signals from other senders,
        // then replay seq=1 from "orch:o1:e1" -> watermark MUST suppress duplicate execution!
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId id = new("Account", "wm-1");
        int partId = BlobNaming.GetPartitionId(id.ToString(), 4);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddEntity<AccountEntity>("Account"),
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        InboxMessagePayload original = new(
            MessageId: "e1-0000000001-sig",
            Kind: MessageKinds.EntitySignal,
            TargetInstanceId: id.ToString(),
            Event: new EntityOperationSignaledEvent(-1, t0, "req-1", "Add", Input: "100", TargetInstanceId: id.ToString()),
            SenderKey: "orch:o1:e1",
            SenderSequence: 1);

        // Act: upload original message.
        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(partId, t0, MessageKinds.EntitySignal, "orig-1"),
            NdjsonHistoryLogSerializer.SerializeInboxMessage(original),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(id);
            return m is { IncludesState: true, State: 100 };
        });

        // Send 50 intervening signals from clients.
        for (int i = 0; i < 50; i++)
        {
            await harness.Client.Entities.SignalEntityAsync(id, "Add", 1);
        }

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(id);
            return m is { IncludesState: true, State: 150 };
        });

        // Replay the exact same (SenderKey, SenderSequence=1) with a brand-new inbox blob name & MessageId!
        InboxMessagePayload replay = original with { MessageId = "replay-different-msg-id" };
        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(partId, DateTimeOffset.UtcNow, MessageKinds.EntitySignal, "replay-1"),
            NdjsonHistoryLogSerializer.SerializeInboxMessage(replay),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        await WaitUntilAsync(() => Task.FromResult(store.ListBlobNames(BlobNaming.InboxPrefix).Count == 0));

        // Assert: Balance is still 150 (NOT 250)!
        EntityMetadata<int>? finalMeta = await harness.Client.Entities.GetEntityAsync<int>(id);
        Assert.Equal(150, finalMeta!.State);
    }

    [Fact]
    public async Task RedeliveredEntityStartOrchestration_DoesNotResetCompletedOrchestration()
    {
        // Arrange (R2 / C2): Entity starts an orchestration, orchestration completes, then entity's outbox is replayed.
        InMemoryOrchestrationBlobStore store = new();
        int orchRuns = 0;

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<StarterEntity>("Starter");
                tasks.AddOrchestratorFunc("OnceOnlyOrch", _ =>
                {
                    Interlocked.Increment(ref orchRuns);
                    return Task.FromResult("completed-once");
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        EntityInstanceId starterId = new("Starter", "s1");

        // Act
        await harness.Client.Entities.SignalEntityAsync(starterId, "Start", "once-orch-1");
        OrchestrationMetadata firstDone = await harness.Client
            .WaitForInstanceCompletionAsync("once-orch-1", getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed-once", firstDone.ReadOutputAs<string>());
        Assert.Equal(1, Volatile.Read(ref orchRuns));

        // Simulate re-delivery of the entity's StartOrchestration outbox message with AllOrchestrationStatuses dedupe.
        int targetPart = BlobNaming.GetPartitionId("once-orch-1", 4);
        InboxMessagePayload replayStart = new(
            MessageId: "replay-entity-start",
            Kind: MessageKinds.StartOrchestration,
            TargetInstanceId: "once-orch-1",
            StartEvent: new ExecutionStartedEvent(
                -1,
                DateTimeOffset.UtcNow,
                "OnceOnlyOrch",
                string.Empty,
                null,
                new OrchestrationInstance("once-orch-1", Guid.NewGuid().ToString("N"))),
            DedupeStatuses:
            [
                OrchestrationRuntimeStatus.Pending,
                OrchestrationRuntimeStatus.Running,
                OrchestrationRuntimeStatus.Completed,
                OrchestrationRuntimeStatus.Failed,
                OrchestrationRuntimeStatus.Terminated,
                OrchestrationRuntimeStatus.Suspended,
            ]);

        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(targetPart, DateTimeOffset.UtcNow, MessageKinds.StartOrchestration, "replay"),
            NdjsonHistoryLogSerializer.SerializeInboxMessage(replayStart),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        await WaitUntilAsync(() => Task.FromResult(store.ListBlobNames(BlobNaming.InboxPrefix).Count == 0));

        // Assert: Completed orchestration was NOT reset or re-executed!
        Assert.Equal(1, Volatile.Read(ref orchRuns));
    }

    [Fact]
    public async Task CrashAfterEntityPutBeforeOutboxDelivery_Worker2RecoversAndAdoptsMarker()
    {
        // Arrange (H3a/b/c): Crash Worker 1 immediately after entity PUT commits (with undelivered call response
        // in outbox + active/ marker in place). Worker 2 acquires partitions, adopts marker (bumping ETag), and delivers reply!
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId id = new("Account", "crash-outbox");
        string entityBlob = BlobNaming.EntityBlobName(id);
        int frozen = 0;
        TaskCompletionSource entityCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddEntity<AccountEntity>("Account");
            tasks.AddOrchestratorFunc("CallAndReturn", async ctx =>
                await ctx.Entities.CallEntityAsync<int>(id, "Add", 42));
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            Configure,
            configureOptions: opts =>
            {
                opts.EnableLocalFastPathOutbox = false;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        store.OnBeforeMutation = (_, _) =>
        {
            if (Volatile.Read(ref frozen) != 0)
            {
                throw new IOException("Worker 1 crashed right after entity PUT!");
            }
        };

        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && string.Equals(blob, entityBlob, StringComparison.Ordinal)
                && Interlocked.Exchange(ref frozen, 1) == 0)
            {
                entityCommitted.TrySetResult();
            }
        };

        string orchId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("CallAndReturn");
        await entityCommitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Capture old active marker ETag to prove Worker 2 bumps it on adoption!
        int entityPart = BlobNaming.GetPartitionId(id.ToString(), 4);
        string activeMarkerBlob = BlobNaming.EntityActiveBlobName(entityPart, id);
        BlobPropertiesData? oldMarkerProps = await store.GetPropertiesAsync(activeMarkerBlob, CancellationToken.None);
        Assert.NotNull(oldMarkerProps);

        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();
        store.OnBeforeMutation = null;
        store.OnAfterMutation = null;

        // Act: Worker 2 recovers both the entity outbox and the waiting orchestration!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            Configure,
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(42, result.ReadOutputAs<int>());
        // Zombie Worker 1 trying to delete oldMarkerProps.ETag would now either find 404 or get 412.
        Assert.False(store.BlobExists(activeMarkerBlob));
    }

    [Fact]
    public async Task CleanEntityStorageAsync_ReleasesOrphanedLocksRespectsSuspendedAndRetentionHorizon()
    {
        // Arrange (R6 / H7):
        // 1) Entity "orphan" locked by a missing/purged orchestration -> MUST be released.
        // 2) Entity "suspended" locked by a Suspended orchestration -> MUST stay locked!
        // 3) Entity "empty" deleted state -> NOT deleted before retention horizon, deleted AFTER retention horizon!
        ManualTimeProvider fakeTime = new(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero));
        InMemoryOrchestrationBlobStore store = new(fakeTime);
        EntityInstanceId orphanId = new("Account", "orphan");
        EntityInstanceId suspendedId = new("Account", "suspended");
        EntityInstanceId emptyId = new("Account", "empty");

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<AccountEntity>("Account");
                tasks.AddOrchestratorFunc("HoldForever", async ctx =>
                {
                    await using (await ctx.Entities.LockEntitiesAsync(suspendedId))
                    {
                        await ctx.Entities.CallEntityAsync<int>(suspendedId, "Add", 5);
                        await ctx.WaitForExternalEvent<string>("go");
                    }

                    return "done";
                });
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = fakeTime;
                opts.IdleInstanceEvictionTimeout = TimeSpan.FromSeconds(30);
                opts.EntityDedupeRetention = TimeSpan.FromMinutes(5);
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        // Create suspended orchestration holding lock on suspendedId.
        string suspOrchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("HoldForever");
        await WaitUntilAsync(async () =>
        {
            EntityMetadata? m = await harness.Client.Entities.GetEntityAsync(suspendedId, includeState: false);
            return m?.LockedBy == suspOrchId;
        });
        await harness.Client.SuspendInstanceAsync(suspOrchId, "maintenance");
        await WaitUntilAsync(async () =>
            (await harness.Client.GetInstanceAsync(suspOrchId))?.RuntimeStatus == OrchestrationRuntimeStatus.Suspended);

        // Inject an entity blob with an orphaned lock (owner orchestration does not exist).
        EntitySnapshotPayload orphanSnap = new(
            SchemaVersion: 1,
            EntityId: orphanId.ToString(),
            State: "10",
            LastModifiedUtc: fakeTime.GetUtcNow(),
            CommitId: "c1",
            Lock: new EntityLockState("cs-dead", "missing-orch", "exec-dead"),
            OutboxSequence: 0,
            LastOutboxTimestampUtc: default,
            HasBacklog: false,
            BacklogSegment: 0,
            BacklogConsumedOffset: 0,
            BacklogCount: 0,
            Outbox: [],
            SenderWatermarks: new Dictionary<string, SenderWatermark>(),
            ClientProcessedMsgIds: new Dictionary<string, DateTimeOffset>(),
            UnlockTombstones: new Dictionary<string, DateTimeOffset>());
        await store.UploadBlockBlobAsync(
            BlobNaming.EntityBlobName(orphanId),
            EntityBlobSerializer.SerializeSnapshot(orphanSnap),
            BlobNaming.CreateEntityBlobMetadata(
                hasState: true,
                lastModifiedUtc: fakeTime.GetUtcNow(),
                backlogCount: 0,
                cleanable: false,
                epoch: 1,
                commitId: "c1",
                lockedByInstanceId: "missing-orch",
                lockOwnerExecutionId: "exec-dead",
                lockCriticalSectionId: "cs-dead"),
            ifNoneMatch: false,
            CancellationToken.None);

        // Inject an empty cleanable entity modified "now".
        EntitySnapshotPayload emptySnap = orphanSnap with
        {
            EntityId = emptyId.ToString(),
            State = null,
            Lock = null,
        };
        await store.UploadBlockBlobAsync(
            BlobNaming.EntityBlobName(emptyId),
            EntityBlobSerializer.SerializeSnapshot(emptySnap),
            BlobNaming.CreateEntityBlobMetadata(
                hasState: false,
                lastModifiedUtc: fakeTime.GetUtcNow(),
                backlogCount: 0,
                cleanable: true,
                epoch: 1,
                commitId: "c2"),
            ifNoneMatch: false,
            CancellationToken.None);

        // Act 1: Clean immediately -> orphan lock released, suspended lock KEPT, empty entity RETAINED (within 5m retention).
        CleanEntityStorageResult clean1 = await harness.Client.Entities.CleanEntityStorageAsync();

        await WaitUntilAsync(async () =>
            (await harness.Client.Entities.GetEntityAsync(orphanId, includeState: false))?.LockedBy is null);

        Assert.Equal(1, clean1.OrphanedLocksReleased);
        Assert.Equal(0, clean1.EmptyEntitiesRemoved);
        Assert.Equal(suspOrchId, (await harness.Client.Entities.GetEntityAsync(suspendedId, includeState: false))?.LockedBy);
        Assert.True(store.BlobExists(BlobNaming.EntityBlobName(emptyId)));

        // Act 2: Advance past 5-minute retention horizon -> empty entity is now removed!
        fakeTime.Advance(TimeSpan.FromMinutes(6));
        CleanEntityStorageResult clean2 = await harness.Client.Entities.CleanEntityStorageAsync();

        Assert.Equal(0, clean2.OrphanedLocksReleased);
        Assert.Equal(1, clean2.EmptyEntitiesRemoved);
        Assert.False(store.BlobExists(BlobNaming.EntityBlobName(emptyId)));
    }

    [Fact]
    public async Task MultiWorkerFailover_CrashMidCriticalSection_SurvivingWorkerRecoversAndConservesBalances()
    {
        // Arrange: Two workers sharing one storage account with 4 partitions; run concurrent transfers,
        // abruptly crash Worker 1 mid-run, and verify Worker 2 takes over all partitions and finishes cleanly!
        InMemoryOrchestrationBlobStore store = new();

        static void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddEntity<AccountEntity>("Account");
            tasks.AddOrchestratorFunc<TransferRequest, bool>("SlowTransfer", async (ctx, req) =>
            {
                EntityInstanceId from = new("Account", req.From);
                EntityInstanceId to = new("Account", req.To);
                await using (await ctx.Entities.LockEntitiesAsync(from, to))
                {
                    await ctx.Entities.CallEntityAsync<int>(from, "Add", -req.Amount);
                    await ctx.CallActivityAsync<string>("Pause", "ok");
                    await ctx.Entities.CallEntityAsync<int>(to, "Add", req.Amount);
                    return true;
                }
            });
            tasks.AddActivityFunc<string, string>("Pause", async (_, s) =>
            {
                await Task.Delay(30);
                return s;
            });
        }

        static void ConfigureOpts(AzureBlobStorageOptions opts, string workerId)
        {
            opts.WorkerId = workerId;
            opts.PartitionCount = 4;
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(100);
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(100);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, o => ConfigureOpts(o, "w1"));
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure, o => ConfigureOpts(o, "w2"));

        string[] keys = ["acc-0", "acc-1", "acc-2", "acc-3"];
        foreach (string k in keys)
        {
            await worker2.Client.Entities.SignalEntityAsync(new EntityInstanceId("Account", k), "Add", 500);
        }

        await WaitUntilAsync(async () =>
        {
            foreach (string k in keys)
            {
                EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
                if (m is not { IncludesState: true, State: 500 })
                {
                    return false;
                }
            }

            return true;
        });

        // Act: Start 8 transfers, then abruptly crash Worker 1 mid-flight!
        List<string> ids = [];
        for (int i = 0; i < 8; i++)
        {
            string id = await worker2.Client.ScheduleNewOrchestrationInstanceAsync(
                "SlowTransfer",
                new TransferRequest(keys[i % 4], keys[(i + 1) % 4], 25));
            ids.Add(id);
        }

        await Task.Delay(50);
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        // Worker 2 must acquire Worker 1's partitions and complete all 8 transfers cleanly!
        OrchestrationMetadata[] completed = await Task.WhenAll(
            ids.Select(id => worker2.Client.WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true)))
            .WaitAsync(TimeSpan.FromSeconds(15));

        // Assert
        Assert.All(completed, m => Assert.Equal(OrchestrationRuntimeStatus.Completed, m.RuntimeStatus));
        await WaitUntilAsync(async () =>
        {
            foreach (string k in keys)
            {
                EntityMetadata? m = await worker2.Client.Entities.GetEntityAsync(new EntityInstanceId("Account", k), includeState: false);
                if (m?.LockedBy is not null)
                {
                    return false;
                }
            }

            return true;
        });

        int total = 0;
        foreach (string k in keys)
        {
            EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
            Assert.NotNull(m);
            Assert.Null(m!.LockedBy);
            total += m.State;
        }

        Assert.Equal(2000, total);
    }

    static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan? timeout = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(8));
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(20).ConfigureAwait(false);
        }

        Assert.Fail("Condition was not satisfied before timeout.");
    }

    sealed record TransferRequest(string From, string To, int Amount);

    sealed class AccountEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }

        public int Get() => this.State;
    }

    sealed class AppendLogEntity : TaskEntity<List<string>>
    {
        public void Append(string entry)
        {
            this.State ??= [];
            this.State.Add(entry);
        }
    }

    sealed class StarterEntity : TaskEntity<int>
    {
        public void Start(string orchestrationId)
        {
            this.State++;
            this.Context.ScheduleNewOrchestration(
                "OnceOnlyOrch",
                options: new StartOrchestrationOptions { InstanceId = orchestrationId });
        }
    }

    sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        long utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref this.utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref this.utcTicks, delta.Ticks);
    }
}
