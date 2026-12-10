// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Client;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public class DurabilityChunkingAndRecoveryTests
{
    [Fact]
    public async Task LargePayload_Exceeding4MiB_AutomaticallyChunksAppendsAndCompletes()
    {
        // Arrange: enforce the real 4 MiB Azure Append Blob per-block limit.
        InMemoryOrchestrationBlobStore store = new(enforcedMaxBlockSizeBytes: AzureBlobStorageOptions.DefaultMaxAppendBlockSizeBytes);
        string largeInput = new('X', (4 * 1024 * 1024) + (512 * 1024)); // 4.5 MiB

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, int>("LargeOrch", async (ctx, input) =>
                {
                    return await ctx.CallActivityAsync<int>("Measure", input);
                });
                tasks.AddActivityFunc<string, int>("Measure", (_, payload) => payload.Length);
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("LargeOrch", largeInput);
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(largeInput.Length, result.ReadOutputAs<int>());

        // Turn 1 payload is ~9 MiB (ExecutionStarted + TaskScheduled each carry the 4.5 MiB string),
        // so even when Turn 1 and Turn 2 coalesce into a single pipelined flush it splits into >= 3 AppendBlock chunks.
        Assert.True(store.AppendBlockCallCount >= 3, $"Expected >= 3 chunked append blocks, observed {store.AppendBlockCallCount}.");
    }

    [Fact]
    public async Task MidChunkCrashRecovery_RecoversTruncatedTailAndCompletesOrchestration()
    {
        // Arrange: use small 1 KiB block limit so a ~3 KiB turn spans multiple chunks,
        // and inject a crash right before chunk 1 of Turn 2.
        InMemoryOrchestrationBlobStore store = new(enforcedMaxBlockSizeBytes: 1024);
        string bigResult = new('Z', 2500);
        int activityRuns = 0;
        int crashInjected = 0;
        TaskCompletionSource crashTriggered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ConfigureTasks(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc("ChunkCrashOrch", async ctx =>
            {
                string val = await ctx.CallActivityAsync<string>("ProduceBig");
                return val.Length;
            });
            tasks.AddActivityFunc("ProduceBig", _ =>
            {
                Interlocked.Increment(ref activityRuns);
                return bigResult;
            });
        }

        // Start Worker 1 and inject crash mid-way through Turn 2's chunked append.
        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            ConfigureTasks,
            configureOptions: opts => opts.MaxAppendBlockSizeBytes = 1024);

        store.OnBeforeAppendChunk = (_, chunkIndex, _, offset) =>
        {
            // Turn 1 writes at offset 0 (small, 1 chunk). Turn 2 starts at offset > 0 and spans >= 3 chunks.
            if (offset > 0 && chunkIndex == 1 && Interlocked.CompareExchange(ref crashInjected, 1, 0) == 0)
            {
                crashTriggered.TrySetResult();
                throw new IOException("Simulated process crash mid-chunked-append!");
            }
        };

        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("ChunkCrashOrch");
        await crashTriggered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Simulate abrupt crash of Worker 1 and remove fault injection for Worker 2.
        store.OnBeforeAppendChunk = null;
        worker1.SimulateAbruptCrash(store, expireLeases: true);

        // Act: start Worker 2 -> recovers truncated tail, appends recovery marker, re-runs activity, completes!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            ConfigureTasks,
            configureOptions: opts => opts.MaxAppendBlockSizeBytes = 1024);

        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(bigResult.Length, result.ReadOutputAs<int>());
        Assert.True(activityRuns >= 2, "Activity should re-execute at-least-once after crash before Turn 2 commit.");
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task LeaseFencing_PreventsSplitBrainWorkerFromCommittingStaleTurns()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource act1Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseAct1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int act2CallsOnWorker2 = 0;

        await using BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("FenceOrch", async ctx =>
                {
                    string a = await ctx.CallActivityAsync<string>("Act1");
                    string b = await ctx.CallActivityAsync<string>("Act2", a);
                    return b;
                });
                tasks.AddActivityFunc("Act1", async _ =>
                {
                    act1Entered.TrySetResult();
                    await releaseAct1.Task;
                    return "from-w1";
                });
                tasks.AddActivityFunc<string, string>("Act2", (_, input) => $"w1:{input}");
            },
            configureOptions: opts =>
            {
                // Keep recovery retry slow so Worker 1 stays evicted while we inspect ActiveInstanceCount.
                opts.RecoveryRetryInterval = TimeSpan.FromMinutes(1);
            });

        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("FenceOrch");
        await act1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Simulate partition takeover epoch bump (split-brain fencing) before Worker 1 finishes Act1.
        string blobName = BlobNaming.InstanceBlobName(instanceId);
        store.ForceETagBump(blobName);
        int blocksBeforeRelease = store.GetCommittedBlockCount(blobName);

        // Let Worker 1 finish Act1 and attempt to commit Turn 2 -> MUST be fenced and MUST NOT commit any block to storage!
        releaseAct1.TrySetResult();

        // Wait until Worker 1 observes the ETag fence and evicts the instance (cannot commit Turn 2).
        for (int i = 0; i < 100 && worker1.Backend.ActiveInstanceCount > 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(0, worker1.Backend.ActiveInstanceCount);
        Assert.Equal(blocksBeforeRelease, store.GetCommittedBlockCount(blobName));

        // Expire leases and start Worker 2 to recover and finish cleanly.
        store.ExpireAllLeases();
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("FenceOrch", async ctx =>
                {
                    string a = await ctx.CallActivityAsync<string>("Act1");
                    string b = await ctx.CallActivityAsync<string>("Act2", a);
                    return b;
                });
                tasks.AddActivityFunc("Act1", _ => "from-w2");
                tasks.AddActivityFunc<string, string>("Act2", (_, input) =>
                {
                    Interlocked.Increment(ref act2CallsOnWorker2);
                    return $"w2:{input}";
                });
            });

        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert: Worker 1 was fenced and could not commit; Worker 2 recovered and committed the authoritative output.
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("w2:from-w2", result.ReadOutputAs<string>());
        Assert.Equal(1, act2CallsOnWorker2);
    }

    [Fact]
    public async Task CrashRecovery_UsesActiveMarkersForOActiveDiscoveryAndReDispatchesInFlightActivities()
    {
        // Arrange: create 20 completed orchestrations first, then crash 1 active orchestration mid-activity.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource stuckEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource neverComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int recoveredRuns = 0;

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("DoneOrch", _ => Task.FromResult("done"));
                tasks.AddOrchestratorFunc("CrashOrch", async ctx =>
                {
                    return await ctx.CallActivityAsync<string>("Work");
                });
                tasks.AddActivityFunc("Work", async _ =>
                {
                    stuckEntered.TrySetResult();
                    await neverComplete.Task;
                    return "never";
                });
            });

        for (int i = 0; i < 20; i++)
        {
            string doneId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("DoneOrch");
            await worker1.Client.WaitForInstanceCompletionAsync(doneId);
        }

        string activeId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("CrashOrch");
        await stuckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Simulate abrupt crash of Worker 1.
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        store.ResetCounters();

        // Act: start Worker 2 -> must list ONLY active/ (1 instance) and NOT download the 20 completed blobs!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("DoneOrch", _ => Task.FromResult("done"));
                tasks.AddOrchestratorFunc("CrashOrch", async ctx =>
                {
                    return await ctx.CallActivityAsync<string>("Work");
                });
                tasks.AddActivityFunc("Work", _ =>
                {
                    Interlocked.Increment(ref recoveredRuns);
                    return "recovered-ok";
                });
            });

        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(activeId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("recovered-ok", result.ReadOutputAs<string>());
        Assert.Equal(1, recoveredRuns);

        // Startup recovery downloaded only hub.json + the 1 active instance + its 1 active marker (3 downloads total),
        // completely skipping the 20 completed instances!
        Assert.Equal(3, store.DownloadCallCount);
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task RollingRestart_SecondWorkerAcquiresLeaseAfterFirstWorkerStopsGracefully()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource worker1Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void RegisterOrch(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc("RollingOrch", async ctx =>
            {
                worker1Waiting.TrySetResult();
                string ev = await ctx.WaitForExternalEvent<string>("Finish");
                return $"finished:{ev}";
            });
        }

        void ConfigureFastRebalance(AzureBlobStorageOptions opts)
        {
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(50);
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(100);
        }

        await using BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, RegisterOrch, ConfigureFastRebalance);
        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("RollingOrch");
        await worker1Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Start Worker 2 while Worker 1 STILL holds the partition lease (rolling restart overlap!).
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, RegisterOrch, ConfigureFastRebalance);

        // Gracefully stop Worker 1 (releases partition leases immediately).
        await worker1.StopGracefullyAsync();

        // Wait for Worker 2's partition rebalance loop to pick up the partition and recover the instance.
        for (int i = 0; i < 100 && worker2.Backend.ActiveInstanceCount == 0; i++)
        {
            await Task.Delay(25);
        }

        Assert.Equal(1, worker2.Backend.ActiveInstanceCount);

        // Raise event on Worker 2 and verify completion!
        await worker2.Client.RaiseEventAsync(instanceId, "Finish", "on-w2");
        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("finished:on-w2", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ColdClientScheduleAndRaiseEvent_BeforeWorkerStarts_ExecutesWhenWorkerStarts()
    {
        // Arrange: start a client-only harness (no worker attached).
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness coldClient = await BlobTestHarness.StartAsync(
            store,
            _ => { },
            startWorker: false);

        string instanceId = await coldClient.Client.ScheduleNewOrchestrationInstanceAsync("ColdOrch", "init");
        OrchestrationMetadata? pendingMeta = await coldClient.Client.GetInstanceAsync(instanceId, getInputsAndOutputs: true);
        Assert.Equal(OrchestrationRuntimeStatus.Pending, pendingMeta?.RuntimeStatus);
        Assert.Equal("init", pendingMeta?.ReadInputAs<string>());

        await coldClient.Client.RaiseEventAsync(instanceId, "Signal", "cold-event");

        // Act: now start a worker -> recovers Pending seed + cold unprocessed event!
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("ColdOrch", async (ctx, input) =>
                {
                    string sig = await ctx.WaitForExternalEvent<string>("Signal");
                    return $"{input}+{sig}";
                });
            });

        OrchestrationMetadata completed = await coldClient.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        Assert.Equal("init+cold-event", completed.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ContinueAsNewCrash_BetweenBlobResetAndNewTurn1_RecoversNextGenerationCleanly()
    {
        // Arrange: crash right after ContinueAsNew resets the append blob to 0 bytes, before the new Turn 1 appends.
        InMemoryOrchestrationBlobStore store = new();
        int createCalls = 0;
        int crashInjected = 0;
        TaskCompletionSource crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ConfigureTasks(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<int, int>("CanCrash", async (ctx, n) =>
            {
                int next = await ctx.CallActivityAsync<int>("Inc", n);
                if (next < 2)
                {
                    ctx.ContinueAsNew(next);
                    return next;
                }

                return next;
            });
            tasks.AddActivityFunc<int, int>("Inc", (_, v) => v + 1);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, ConfigureTasks);

        store.OnBeforeCreateAppendBlob = _ => Interlocked.Increment(ref createCalls);
        store.OnBeforeAppendChunk = (_, _, _, offset) =>
        {
            // Second CreateAppendBlob is the ContinueAsNew reset; crash on its first append at offset 0.
            if (Volatile.Read(ref createCalls) >= 2 && offset == 0 && Interlocked.CompareExchange(ref crashInjected, 1, 0) == 0)
            {
                crashed.TrySetResult();
                throw new IOException("Simulated crash right after ContinueAsNew append-blob reset!");
            }
        };

        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("CanCrash", 0);
        await crashed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        store.OnBeforeCreateAppendBlob = null;
        store.OnBeforeAppendChunk = null;
        worker1.SimulateAbruptCrash(store, expireLeases: true);

        // Act: Worker 2 starts and recovers from active/{id}'s ContinueAsNew seed on the 0-byte append blob.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, ConfigureTasks);
        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(2, result.ReadOutputAs<int>());
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task CrashAfterChildTerminalAppend_RecoversAndDeliversSubOrchestrationCompletionToParent()
    {
        // Arrange: create a parent + child and crash Worker 1 IMMEDIATELY AFTER the child's terminal AppendBytesAsync
        // commits ExecutionCompletedEvent — BEFORE SetMetadata(Completed), active marker deletion, or parent outbox delivery!
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource childTerminalAppended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string childBlobName = BlobNaming.InstanceBlobName("child-recover-1");
        int frozen = 0;

        void ConfigureWorker(DurableTaskRegistry tasks, string childResult)
        {
            tasks.AddOrchestratorFunc("ParentOrch", async ctx =>
            {
                string val = await ctx.CallSubOrchestratorAsync<string>(
                    "ChildOrch",
                    options: new SubOrchestrationOptions { InstanceId = "child-recover-1" });
                return $"parent:{val}";
            });
            tasks.AddOrchestratorFunc("ChildOrch", async ctx =>
            {
                return await ctx.CallActivityAsync<string>("ChildAct");
            });
            tasks.AddActivityFunc("ChildAct", _ => childResult);
        }

        void ConfigureFast(AzureBlobStorageOptions opts)
        {
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks => ConfigureWorker(tasks, "child-done-on-w1"),
            ConfigureFast);

        store.OnBeforeMutation = (_, _) =>
        {
            if (Volatile.Read(ref frozen) != 0)
            {
                throw new IOException("Worker 1 frozen after child terminal append.");
            }
        };

        store.OnAfterMutation = (op, blobName) =>
        {
            if (op == "AppendBlock" && string.Equals(blobName, childBlobName, StringComparison.Ordinal))
            {
                BlobDownloadData? snap = store.DownloadAsync(childBlobName, maxBytes: null, CancellationToken.None).GetAwaiter().GetResult();
                if (snap is not null)
                {
                    var reconstructed = AzureBlobDurableTaskBackend.ReconstructFromBatches(
                        NdjsonHistoryLogSerializer.Default.Deserialize(snap.Content, out _));
                    if (reconstructed.ExecutionCompleted is not null && Interlocked.Exchange(ref frozen, 1) == 0)
                    {
                        childTerminalAppended.TrySetResult();
                        throw new IOException("Simulated crash immediately after child terminal AppendBytes!");
                    }
                }
            }
        };

        string parentId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        await childTerminalAppended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Keep Worker 1 frozen during abrupt crash so it cannot update metadata, delete active markers, or deliver outbox.
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();
        store.OnBeforeMutation = null;
        store.OnAfterMutation = null;

        // Child's active marker must still exist because Worker 1 crashed before finalization.
        Assert.Contains(store.ListBlobNames(BlobNaming.ActivePrefix), name => name.Contains("child-recover-1", StringComparison.Ordinal));

        // Act: Worker 2 recovers the already-terminal child blob, finalizes it, and delivers Worker 1's committed result to parent.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks => ConfigureWorker(tasks, "child-done-on-w2"),
            ConfigureFast);

        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: receiving "child-done-on-w1" proves Worker 2 finalized the child's committed terminal append without re-running ChildAct!
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("parent:child-done-on-w1", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ContinueAsNew_WithSingleConcurrencySlot_DoesNotDeadlock()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, int>("LoopOrch", (ctx, count) =>
                {
                    if (count < 5)
                    {
                        ctx.ContinueAsNew(count + 1);
                        return Task.FromResult(count);
                    }

                    return Task.FromResult(count);
                });
            },
            configureOptions: opts => opts.MaxConcurrentOrchestrations = 1);

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("LoopOrch", 0);
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(5, result.ReadOutputAs<int>());
    }

    [Fact]
    public async Task StaleContinueAsNewSeed_DoesNotEraseNewerCommittedHistory()
    {
        // Arrange: start an orchestration that waits for an external event so it has committed history without ContinueAsNew.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource waitingForEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ConfigureTasks(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<string, string>("WaitOrch", async (ctx, input) =>
            {
                waitingForEvent.TrySetResult();
                string ev = await ctx.WaitForExternalEvent<string>("Go");
                return $"{input}:{ev}";
            });
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, ConfigureTasks);
        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("WaitOrch", "original");
        await waitingForEvent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker1.SimulateAbruptCrash(store, expireLeases: true);

        // Inject a stale uncommitted next-generation marker into active/pNNN/{id}/stale-gen-2 as if an old worker
        // crashed before resetting instances/{id}.
        ActiveMarkerPayload staleSeed = new(
            ExecutionId: "stale-gen-2",
            PendingStart: new ExecutionStartedEvent(
                -1,
                DateTimeOffset.UtcNow,
                "WaitOrch",
                string.Empty,
                "\"stale-wiped\"",
                new OrchestrationInstance(instanceId, "stale-gen-2")));
        int partId = BlobNaming.GetPartitionId(instanceId, 4);
        await store.UploadBlockBlobAsync(
            BlobNaming.ActiveBlobName(partId, instanceId, "stale-gen-2"),
            NdjsonHistoryLogSerializer.SerializeActiveMarker(staleSeed),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act: Worker 2 recovers and receives the external event.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, ConfigureTasks);
        await worker2.Client.RaiseEventAsync(instanceId, "Go", "ok");
        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: original committed history was preserved instead of wiped by the stale seed.
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("original:ok", result.ReadOutputAs<string>());
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task ColdControlOperation_OnRunningInstance_DeliversDurablyViaPartitionInbox()
    {
        // Arrange: Worker 1 owns an active instance; a separate cold client-only backend terminates it via inbox.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("HoldOrch", async ctx =>
                {
                    started.TrySetResult();
                    return await ctx.WaitForExternalEvent<string>("Done");
                });
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        string instanceId = await worker.Client.ScheduleNewOrchestrationInstanceAsync("HoldOrch");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using AzureBlobDurableTaskBackend coldBackend = new(
            new AzureBlobStorageOptions("UseDevelopmentStorage=true"),
            store);
        AzureBlobDurableTaskClient coldClient = new("cold", coldBackend);

        // Act: cold client writes terminate to partition inbox; live worker drains and terminates the instance.
        await coldClient.TerminateInstanceAsync(instanceId, "kill-from-cold");
        OrchestrationMetadata result = await coldClient
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, result.RuntimeStatus);
        Assert.Equal("kill-from-cold", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task SubOrchestration_WithCollidingActiveInstanceId_DoesNotHijackRunningInstance()
    {
        // Arrange: start an active victim orchestration, then a parent that tries to create a sub-orchestration with victim's ID.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource victimRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("VictimOrch", async ctx =>
                {
                    victimRunning.TrySetResult();
                    return await ctx.WaitForExternalEvent<string>("Release");
                });
                tasks.AddOrchestratorFunc<string, string>("ParentOrch", async (ctx, targetId) =>
                {
                    try
                    {
                        await ctx.CallSubOrchestratorAsync<string>(
                            "VictimOrch",
                            options: new SubOrchestrationOptions { InstanceId = targetId });
                        return "unexpected-success";
                    }
                    catch (TaskFailedException)
                    {
                        return "conflict-rejected";
                    }
                });
            });

        string victimId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "VictimOrch",
            new StartOrchestrationOptions { InstanceId = "victim-1" });
        await victimRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch", victimId);
        OrchestrationMetadata parentResult = await harness.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Client.RaiseEventAsync(victimId, "Release", "intact");
        OrchestrationMetadata victimResult = await harness.Client
            .WaitForInstanceCompletionAsync(victimId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal("conflict-rejected", parentResult.ReadOutputAs<string>());
        Assert.Equal(OrchestrationRuntimeStatus.Completed, victimResult.RuntimeStatus);
        Assert.Equal("intact", victimResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ScheduledFutureStart_TerminatedBeforeStartAt_CompletesCleanly()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddOrchestratorFunc("FutureOrch", _ => Task.FromResult("ran")));

        DateTimeOffset futureStart = DateTimeOffset.UtcNow.AddHours(1);
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "FutureOrch",
            new StartOrchestrationOptions { StartAt = futureStart });

        // Act: terminate before StartAt fires.
        await harness.Client.TerminateInstanceAsync(instanceId, "cancelled-early");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, result.RuntimeStatus);
    }
}
