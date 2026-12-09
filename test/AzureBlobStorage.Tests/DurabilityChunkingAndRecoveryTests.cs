// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Storage;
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
        // so it must have been split into >= 3 AppendBlock chunks plus Turn 2's 1 block (>= 4 total).
        Assert.True(store.AppendBlockCallCount >= 4, $"Expected >= 4 chunked append blocks, observed {store.AppendBlockCallCount}.");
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
    public async Task LeaseFencing_PreventsSplitBrainWorkerFromCommittingOrDispatchingSideEffects()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource act1Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseAct1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int act2CallsOnWorker1 = 0;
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
                tasks.AddActivityFunc<string, string>("Act2", (_, input) =>
                {
                    Interlocked.Increment(ref act2CallsOnWorker1);
                    return $"w1:{input}";
                });
            });

        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("FenceOrch");
        await act1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Steal the lease (simulating Worker 1 GC pause / split-brain) before Worker 1 finishes Act1.
        string blobName = BlobNaming.InstanceBlobName(instanceId);
        store.ForceLeaseTakeover(blobName, "stolen-lease-id", TimeSpan.FromSeconds(30));

        // Let Worker 1 finish Act1 and attempt to commit Turn 2 -> MUST be fenced and MUST NOT run Act2!
        releaseAct1.TrySetResult();

        // Wait until Worker 1 observes the lease fence and evicts the instance.
        for (int i = 0; i < 100 && worker1.Backend.ActiveInstanceCount > 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(0, worker1.Backend.ActiveInstanceCount);
        Assert.Equal(0, act2CallsOnWorker1);

        // Expire the synthetic stolen lease and start Worker 2 to recover and finish cleanly.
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

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("w2:from-w2", result.ReadOutputAs<string>());
        Assert.Equal(0, act2CallsOnWorker1);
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

        // Startup recovery downloaded only the 1 active instance + its 1 active marker (2 downloads total),
        // completely skipping the 20 completed instances!
        Assert.Equal(2, store.DownloadCallCount);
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

        await using BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, RegisterOrch);
        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("RollingOrch");
        await worker1Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Start Worker 2 while Worker 1 STILL holds the lease (rolling restart overlap!).
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, RegisterOrch);
        Assert.Equal(0, worker2.Backend.ActiveInstanceCount);

        // Gracefully stop Worker 1 (releases leases immediately).
        await worker1.StopGracefullyAsync();

        // Wait for Worker 2's retry loop to pick up the instance lease.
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
        // Arrange: create a parent + child where the child commits ExecutionCompletedEvent,
        // and simulate a crash before the child notifies the parent or deletes active/{childId}.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource childStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource childContinue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ConfigureTasks(DurableTaskRegistry tasks)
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
            tasks.AddActivityFunc("ChildAct", async _ =>
            {
                childStarted.TrySetResult();
                await childContinue.Task;
                return "child-done";
            });
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, ConfigureTasks);
        string parentId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Crash Worker 1 while child activity is still in flight; then Worker 2 recovers both parent and child.
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        childContinue.TrySetResult();

        // Act
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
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
                tasks.AddActivityFunc("ChildAct", _ => "child-done-on-w2");
            });

        OrchestrationMetadata result = await worker2.Client.WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("parent:child-done-on-w2", result.ReadOutputAs<string>());
        await worker1.DisposeAsync();
    }
}
