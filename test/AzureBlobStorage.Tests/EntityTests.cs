// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public class EntityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignalAndCallEntity_PersistsStateAndReturnsOutput(bool enableLocalFastPath)
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddOrchestratorFunc("CounterFlow", async ctx =>
                {
                    EntityInstanceId id = new("Counter", "item-1");
                    await ctx.Entities.SignalEntityAsync(id, "Add", 5);
                    int afterCall = await ctx.Entities.CallEntityAsync<int>(id, "Add", 7);
                    return afterCall;
                });
            },
            configureOptions: opts =>
            {
                opts.EnableLocalFastPathOutbox = enableLocalFastPath;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        EntityInstanceId entityId = new("Counter", "item-1");

        // Act
        await harness.Client.Entities.SignalEntityAsync(entityId, "Add", 3);
        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(entityId);
            return m is { IncludesState: true, State: 3 };
        });

        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("CounterFlow");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        EntityMetadata<int>? finalMeta = await harness.Client.Entities.GetEntityAsync<int>(entityId, includeState: true);
        EntityMetadata? headerOnly = await harness.Client.Entities.GetEntityAsync(entityId, includeState: false);
        IReadOnlyList<HistoryEvent> history = await harness.Client.GetOrchestrationHistoryAsync(orchId);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(15, result.ReadOutputAs<int>());
        Assert.NotNull(finalMeta);
        Assert.Equal(15, finalMeta!.State);
        Assert.Null(finalMeta.LockedBy);
        Assert.NotNull(headerOnly);
        Assert.False(headerOnly!.IncludesState);
        Assert.Contains(history, e => e is EntityOperationSignaledEvent);
        Assert.Contains(history, e => e is EntityOperationCalledEvent);
        Assert.Contains(history, e => e is EntityOperationCompletedEvent);
    }

    [Fact]
    public async Task EntityOperationException_RollsBackStateAndReturnsEntityOperationFailedException()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddOrchestratorFunc("FailCallOrch", async ctx =>
                {
                    EntityInstanceId id = new("Counter", "rb-1");
                    await ctx.Entities.CallEntityAsync<int>(id, "Add", 10);
                    string caught = "none";
                    try
                    {
                        await ctx.Entities.CallEntityAsync<int>(id, "FailAfterMutate", 99);
                    }
                    catch (EntityOperationFailedException ex)
                    {
                        caught = ex.FailureDetails.ErrorMessage;
                    }

                    int remaining = await ctx.Entities.CallEntityAsync<int>(id, "Get");
                    return $"{caught}|{remaining}";
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("FailCallOrch");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        string output = result.ReadOutputAs<string>()!;
        Assert.Contains("boom-rollback", output);
        Assert.EndsWith("|10", output);
    }

    [Fact]
    public async Task EntityDeleteState_ReturnsNullFromGetEntityAndHidesFromDefaultQuery()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddOrchestratorFunc("DeleteOrch", async ctx =>
                {
                    EntityInstanceId id = new("Counter", "del-1");
                    await ctx.Entities.CallEntityAsync<int>(id, "Add", 42);
                    await ctx.Entities.CallEntityAsync(id, "Delete");
                    return "deleted";
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        EntityInstanceId entityId = new("Counter", "del-1");

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("DeleteOrch");
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(orchId)
            .WaitAsync(TimeSpan.FromSeconds(5));

        EntityMetadata? meta = await harness.Client.Entities.GetEntityAsync(entityId, includeState: true);
        List<EntityMetadata> defaultQuery = await CollectAsync(harness.Client.Entities.GetAllEntitiesAsync());
        List<EntityMetadata> transientQuery = await CollectAsync(
            harness.Client.Entities.GetAllEntitiesAsync(new EntityQuery { IncludeTransient = true, IncludeState = false }));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Null(meta);
        Assert.Empty(defaultQuery);
        Assert.Single(transientQuery);
        Assert.Equal(entityId, transientQuery[0].Id);
    }

    [Fact]
    public async Task EntityToEntitySignal_And_EntityStartsOrchestration()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddEntity<RelayEntity>("Relay");
                tasks.AddOrchestratorFunc<string, string>("TriggeredOrch", (_, input) => Task.FromResult($"started:{input}"));
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        EntityInstanceId relayId = new("Relay", "r1");
        EntityInstanceId counterId = new("Counter", "target-1");

        // Act
        await harness.Client.Entities.SignalEntityAsync(
            relayId,
            "ForwardAndStart",
            new RelayPayload(counterId.ToString(), 25, "orch-from-entity", "hello"));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? c = await harness.Client.Entities.GetEntityAsync<int>(counterId);
            return c is { IncludesState: true, State: 25 };
        });

        OrchestrationMetadata started = await harness.Client
            .WaitForInstanceCompletionAsync("orch-from-entity", getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, started.RuntimeStatus);
        Assert.Equal("started:hello", started.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ScheduledSignal_WrittenToTimersPrefixAndFiresAtDueTime_WithFakeTimeProvider()
    {
        // Arrange
        ManualTimeProvider fakeTime = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        InMemoryOrchestrationBlobStore store = new(fakeTime);
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddOrchestratorFunc("ScheduleFromOrch", async ctx =>
                {
                    EntityInstanceId id = new("Counter", "sched-1");
                    await ctx.Entities.SignalEntityAsync(
                        id,
                        "Add",
                        10,
                        new SignalEntityOptions { SignalTime = ctx.CurrentUtcDateTime.AddHours(2) });
                    return "scheduled";
                });
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = fakeTime;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        EntityInstanceId id = new("Counter", "sched-1");
        DateTimeOffset clientDue = fakeTime.GetUtcNow().AddHours(1);

        // Act: schedule one signal from client (1h) and one from orchestration (2h).
        await harness.Client.Entities.SignalEntityAsync(id, "Add", 5, new SignalEntityOptions { SignalTime = clientDue });
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ScheduleFromOrch");
        await harness.Client.WaitForInstanceCompletionAsync(orchId).WaitAsync(TimeSpan.FromSeconds(5));

        // Neither signal should have fired yet; both live in timers/ with 0 entity blobs written!
        await harness.Backend.DrainDueEntityTimersOnceAsync(CancellationToken.None);
        Assert.Null(await harness.Client.Entities.GetEntityAsync(id));
        Assert.Equal(2, store.ListBlobNames(BlobNaming.EntityTimersPrefix).Count);

        // Advance 1 hour -> re-acquire partition leases (which expired during the 1h jump), then fire client signal.
        fakeTime.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1)));
        await harness.Backend.RebalancePartitionsOnceAsync(CancellationToken.None);
        await harness.Backend.DrainDueEntityTimersOnceAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? after1 = await harness.Client.Entities.GetEntityAsync<int>(id);
            return after1 is { IncludesState: true, State: 5 };
        });

        // Advance another hour -> re-acquire leases, then orchestration scheduled signal fires.
        fakeTime.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1)));
        await harness.Backend.RebalancePartitionsOnceAsync(CancellationToken.None);
        await harness.Backend.DrainDueEntityTimersOnceAsync(CancellationToken.None);
        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? after2 = await harness.Client.Entities.GetEntityAsync<int>(id);
            return after2 is { IncludesState: true, State: 15 };
        });
        Assert.Empty(store.ListBlobNames(BlobNaming.EntityTimersPrefix));
    }

    [Fact]
    public async Task GetAllEntitiesAsync_FiltersByPrefixIncludeStateAndSpecialKeys()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddEntity<CounterEntity>("Counter"),
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        EntityInstanceId[] ids =
        [
            new("Counter", ""),
            new("Counter", "user.a."),
            new("Counter", "user.a.b"),
            new("Counter", "user@domain/x"),
            new("Counter", "other-key"),
        ];

        // Act
        for (int i = 0; i < ids.Length; i++)
        {
            await harness.Client.Entities.SignalEntityAsync(ids[i], "Add", i + 1);
        }

        await WaitUntilAsync(async () =>
            (await CollectAsync(harness.Client.Entities.GetAllEntitiesAsync())).Count == ids.Length);

        store.ResetCounters();
        List<EntityMetadata> dotPrefix = await CollectAsync(
            harness.Client.Entities.GetAllEntitiesAsync(new EntityQuery
            {
                InstanceIdStartsWith = "Counter@user.a.",
                IncludeState = false,
            }));

        // Assert: includeState:false did 0 blob body downloads and matched BOTH "user.a." and "user.a.b"!
        Assert.Equal(0, store.DownloadCallCount);
        Assert.Equal(2, dotPrefix.Count);
        Assert.Contains(dotPrefix, m => m.Id == new EntityInstanceId("Counter", "user.a."));
        Assert.Contains(dotPrefix, m => m.Id == new EntityInstanceId("Counter", "user.a.b"));

        List<EntityMetadata<int>> allTyped = await CollectAsync(
            harness.Client.Entities.GetAllEntitiesAsync<int>(new EntityQuery
            {
                InstanceIdStartsWith = "counter@",
                IncludeState = true,
                PageSize = 2,
            }));

        Assert.Equal(ids.Length, allTyped.Count);
        Assert.Contains(allTyped, m => m.Id == new EntityInstanceId("Counter", "") && m.State == 1);
        Assert.Contains(allTyped, m => m.Id == new EntityInstanceId("Counter", "user@domain/x") && m.State == 4);
    }

    [Fact]
    public async Task ClientOrchestrationApis_RejectAtPrefixedEntityIds()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(store, _ => { });
        const string entityIdStr = "@counter@a";

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.GetInstanceAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.RaiseEventAsync(entityIdStr, "ev"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.TerminateInstanceAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.SuspendInstanceAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.ResumeInstanceAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.PurgeInstanceAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.RestartAsync(entityIdStr));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.GetOrchestrationHistoryAsync(entityIdStr));
    }

    [Fact]
    public async Task EntityStateExceedingMaxEntityBlobSizeBytes_FailsCallAndPreservesPreviousState()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<BlobTextEntity>("Text");
                tasks.AddOrchestratorFunc("GrowTextOrch", async ctx =>
                {
                    EntityInstanceId id = new("Text", "k1");
                    await ctx.Entities.CallEntityAsync(id, "Set", "small-ok");
                    string err = "none";
                    try
                    {
                        await ctx.Entities.CallEntityAsync(id, "Set", new string('z', 40 * 1024));
                    }
                    catch (EntityOperationFailedException ex)
                    {
                        err = ex.FailureDetails.ErrorType;
                    }

                    string after = await ctx.Entities.CallEntityAsync<string>(id, "Get");
                    return $"{err}:{after}";
                });
            },
            configureOptions: opts =>
            {
                opts.MaxEntityBlobSizeBytes = 64 * 1024;
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            });

        // Act
        string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("GrowTextOrch");
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal("EntityStateTooLarge:small-ok", done.ReadOutputAs<string>());
    }

    [Fact]
    public async Task BatchedInboxDrain_CoalescesMultipleSignalsIntoSingleEntityPut()
    {
        // Arrange (H1): Upload 20 signals directly into inbox/ before worker starts, then verify all 20 coalesce!
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId id = new("Counter", "batch-1");
        string entityBlob = BlobNaming.EntityBlobName(id);
        int partId = BlobNaming.GetPartitionId(id.ToString(), 4);

        for (int i = 0; i < 20; i++)
        {
            DateTimeOffset ts = DateTimeOffset.UtcNow.AddTicks(i);
            InboxMessagePayload msg = new(
                MessageId: $"batch-sig-{i:D4}",
                Kind: MessageKinds.EntitySignal,
                TargetInstanceId: id.ToString(),
                Event: new EntityOperationSignaledEvent(-1, ts, $"r-{i}", "Add", Input: "1", TargetInstanceId: id.ToString()));
            await store.UploadBlockBlobAsync(
                BlobNaming.InboxBlobName(partId, ts, MessageKinds.EntitySignal, $"r-{i:D4}"),
                NdjsonHistoryLogSerializer.SerializeInboxMessage(msg),
                metadata: null,
                ifNoneMatch: false,
                CancellationToken.None);
        }

        int entityPutCount = 0;
        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && string.Equals(blob, entityBlob, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref entityPutCount);
            }
        };

        // Act
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddEntity<CounterEntity>("Counter"),
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(id);
            return m is { IncludesState: true, State: 20 };
        });

        // Assert: All 20 signals committed in a single entity PUT (far fewer than 20)!
        Assert.Equal(1, Volatile.Read(ref entityPutCount));
    }

    [Fact]
    public async Task SlowEntityOperation_DoesNotStallUnrelatedEntityInbox()
    {
        // Arrange (H1): One entity blocks inside an async operation while a second entity receives signals.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource slowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddEntity<CounterEntity>("Counter");
                tasks.AddEntity("Slow", _ => new SlowEntity(slowStarted, releaseSlow));
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        EntityInstanceId slowId = new("Slow", "s1");
        EntityInstanceId fastId = new("Counter", "fast-1");

        // Act
        await harness.Client.Entities.SignalEntityAsync(slowId, "Hold");
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Client.Entities.SignalEntityAsync(fastId, "Add", 99);
        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await harness.Client.Entities.GetEntityAsync<int>(fastId);
            return m is { IncludesState: true, State: 99 };
        });

        // Assert: Fast entity completed while Slow entity was still blocked!
        Assert.False(releaseSlow.Task.IsCompleted);
        releaseSlow.TrySetResult();
    }

    [Fact]
    public async Task UnknownInboxMessageKind_RetainedWithoutDeletingDuringRollingUpgrade()
    {
        // Arrange (R7): A valid future inbox message kind with no malformed nested event must be retained, not deleted.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(store, _ => { });

        string futureBlob = $"{BlobNaming.PartitionInboxPrefix(0)}0001-future-kind";
        await store.UploadBlockBlobAsync(
            futureBlob,
            Encoding.UTF8.GetBytes("{\"messageId\":\"m-future\",\"kind\":\"future-v3-command\",\"targetInstanceId\":\"x\"}"),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act
        bool processed = await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert
        Assert.False(processed);
        Assert.True(store.BlobExists(futureBlob));
    }

    [Fact]
    public async Task UnregisteredEntityType_FailsCallAndParksSignalInBacklogForRollingDeploy()
    {
        // Arrange (Opus #9): Worker 1 does not register "Counter"; signal is parked in backlog, call fails cleanly.
        InMemoryOrchestrationBlobStore store = new();
        EntityInstanceId counterId = new("Counter", "rolling-1");

        await using (BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("CallMissing", async ctx =>
                {
                    try
                    {
                        await ctx.Entities.CallEntityAsync<int>(counterId, "Get");
                        return "unexpected";
                    }
                    catch (EntityOperationFailedException ex)
                    {
                        return ex.FailureDetails.ErrorType;
                    }
                });
            },
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15)))
        {
            await worker1.Client.Entities.SignalEntityAsync(counterId, "Add", 77);
            await WaitUntilAsync(() => Task.FromResult(store.ListBlobNames(BlobNaming.EntityBacklogPrefix).Count > 0));

            string orchId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("CallMissing");
            OrchestrationMetadata done = await worker1.Client
                .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("EntityTaskNotFound", done.ReadOutputAs<string>());
            await worker1.StopGracefullyAsync();
        }

        // Act: Worker 2 starts with "Counter" registered and recovers the parked signal!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddEntity<CounterEntity>("Counter"),
            configureOptions: opts => opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15));

        await WaitUntilAsync(async () =>
        {
            EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(counterId);
            return m is { IncludesState: true, State: 77 };
        });

        // Assert
        EntityMetadata<int>? recovered = await worker2.Client.Entities.GetEntityAsync<int>(counterId);
        Assert.NotNull(recovered);
        Assert.Equal(77, recovered!.State);
    }

    [Fact]
    public async Task ScheduledSignalPoller_UsesSingleWorkerLevelListBlobsRegardlessOfPartitionCount()
    {
        // Arrange: 16 partitions owned by one worker -> idle DrainDueEntityTimersOnceAsync must issue
        // exactly 1 ListBlobs("timers/") call, NOT 16 per-partition calls!
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddEntity<CounterEntity>("Counter"),
            configureOptions: opts =>
            {
                opts.PartitionCount = 16;
                opts.PartitionRebalanceInterval = TimeSpan.FromMinutes(10);
                opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(10);
            });

        // Wait briefly for initial startup polls to settle, then reset counters.
        await Task.Delay(50);
        store.ResetCounters();

        // Act
        (bool firedAny, TimeSpan? nextDue) = await harness.Backend.DrainDueEntityTimersOnceAsync(CancellationToken.None);

        // Assert
        Assert.False(firedAny);
        Assert.Null(nextDue);
        Assert.Equal(1, store.ListBlobsCallCount);
    }

    [Fact]
    public async Task SameWorkerLocalFastPath_ReducesInboxBlobWritesComparedToInboxOnly()
    {
        // Arrange
        static async Task<int> RunAndCountInboxUploadsAsync(bool enableFastPath)
        {
            InMemoryOrchestrationBlobStore store = new();
            int inboxUploads = 0;
            store.OnAfterMutation = (op, blob) =>
            {
                if (op == "UploadBlockBlob" && blob.StartsWith(BlobNaming.InboxPrefix, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref inboxUploads);
                }
            };

            await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
                store,
                tasks =>
                {
                    tasks.AddEntity<CounterEntity>("Counter");
                    tasks.AddOrchestratorFunc("LockedTransfer", async ctx =>
                    {
                        EntityInstanceId a = new("Counter", "a");
                        EntityInstanceId b = new("Counter", "b");
                        await using (await ctx.Entities.LockEntitiesAsync(a, b))
                        {
                            int x = await ctx.Entities.CallEntityAsync<int>(a, "Add", 5);
                            int y = await ctx.Entities.CallEntityAsync<int>(b, "Add", x);
                            return y;
                        }
                    });
                },
                configureOptions: opts =>
                {
                    opts.EnableLocalFastPathOutbox = enableFastPath;
                    opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
                });

            string orchId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("LockedTransfer");
            OrchestrationMetadata res = await harness.Client
                .WaitForInstanceCompletionAsync(orchId, getInputsAndOutputs: true)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(5, res.ReadOutputAs<int>());
            return Volatile.Read(ref inboxUploads);
        }

        // Act
        int inboxOnlyUploads = await RunAndCountInboxUploadsAsync(enableFastPath: false);
        int fastPathUploads = await RunAndCountInboxUploadsAsync(enableFastPath: true);

        // Assert: Fast path eliminates most/all intermediate inbox hops (terminal unlock still uses safe inbox path).
        Assert.True(
            fastPathUploads < inboxOnlyUploads,
            $"Expected fast path ({fastPathUploads}) to perform fewer inbox uploads than inbox-only ({inboxOnlyUploads}).");
    }

    static async Task<List<T>> CollectAsync<T>(AsyncPageable<T> pageable) where T : notnull
    {
        List<T> items = [];
        await foreach (T item in pageable)
        {
            items.Add(item);
        }

        return items;
    }

    static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan? timeout = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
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

    sealed class CounterEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }

        public int Get() => this.State;

        public int FailAfterMutate(int delta)
        {
            this.State += delta;
            throw new InvalidOperationException("boom-rollback");
        }
    }

    sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        long utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref this.utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref this.utcTicks, delta.Ticks);
    }

    sealed class BlobTextEntity : TaskEntity<string>
    {
        protected override string InitializeState(TaskEntityOperation entityOperation) => string.Empty;

        public void Set(string value) => this.State = value;

        public string Get() => this.State ?? string.Empty;
    }

    sealed record RelayPayload(string TargetEntityId, int Delta, string OrchestrationId, string OrchestrationInput);

    sealed class RelayEntity : TaskEntity<int>
    {
        public void ForwardAndStart(RelayPayload payload)
        {
            this.State++;
            this.Context.SignalEntity(EntityInstanceId.FromString(payload.TargetEntityId), "Add", payload.Delta);
            this.Context.ScheduleNewOrchestration(
                "TriggeredOrch",
                payload.OrchestrationInput,
                new StartOrchestrationOptions { InstanceId = payload.OrchestrationId });
        }
    }

    sealed class SlowEntity(TaskCompletionSource started, TaskCompletionSource release) : ITaskEntity
    {
        public async ValueTask<object?> RunAsync(TaskEntityOperation operation)
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            operation.State.SetState("done");
            return null;
        }
    }
}
