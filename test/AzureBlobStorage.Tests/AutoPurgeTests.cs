// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public sealed class AutoPurgeTests
{
    [Fact]
    public void AutoPurgeOptions_Validation_RejectsInvalidValuesAndResolvesPerStatusOverrides()
    {
        // Arrange & Act & Assert: Default options enable auto-purge with a 7-day TTL.
        AzureBlobStorageOptions defaults = new("UseDevelopmentStorage=true");
        defaults.Validate();
        Assert.True(defaults.AutoPurge.IsEnabled);
        Assert.Equal(TimeSpan.FromDays(7), defaults.AutoPurge.TimeToLive);
        Assert.Equal(TimeSpan.FromDays(7), defaults.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Completed));
        Assert.Equal(TimeSpan.FromDays(7), defaults.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Failed));
        Assert.Equal(TimeSpan.FromDays(7), defaults.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Terminated));
        Assert.Null(defaults.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Running));

        // Arrange & Act & Assert: Setting TimeToLive to null or Timeout.InfiniteTimeSpan disables auto-purge.
        foreach (TimeSpan? disabledTtl in new TimeSpan?[] { null, Timeout.InfiniteTimeSpan })
        {
            AzureBlobStorageOptions disabled = new("UseDevelopmentStorage=true");
            disabled.AutoPurge.TimeToLive = disabledTtl;
            disabled.Validate();
            Assert.False(disabled.AutoPurge.IsEnabled);
            Assert.Null(disabled.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Completed));
            Assert.Null(disabled.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Failed));
            Assert.Null(disabled.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Terminated));
        }

        // Arrange & Act & Assert: TimeSpan.Zero and negative TTLs are rejected.
        foreach (Action<AutoPurgeOptions> mutate in new Action<AutoPurgeOptions>[]
        {
            p => p.TimeToLive = TimeSpan.Zero,
            p => p.TimeToLive = TimeSpan.FromSeconds(-1),
            p => p.CompletedTimeToLive = TimeSpan.Zero,
            p => p.FailedTimeToLive = TimeSpan.FromMilliseconds(-5),
            p => p.TerminatedTimeToLive = TimeSpan.Zero,
            p => p.SweepInterval = TimeSpan.Zero,
            p => p.InitialSweepDelay = TimeSpan.FromSeconds(-1),
            p => p.MaxInMemoryQueueSize = 0,
            p => p.MaxConcurrentDeletes = 0,
        })
        {
            AzureBlobStorageOptions invalid = new("UseDevelopmentStorage=true");
            mutate(invalid.AutoPurge);
            Assert.Throws<ArgumentOutOfRangeException>(() => invalid.Validate());
        }

        // Arrange & Act: Per-status overrides take precedence, and Timeout.InfiniteTimeSpan disables a single status.
        AzureBlobStorageOptions configured = new("UseDevelopmentStorage=true");
        configured.AutoPurge.TimeToLive = TimeSpan.FromMinutes(5);
        configured.AutoPurge.FailedTimeToLive = TimeSpan.FromHours(24);
        configured.AutoPurge.TerminatedTimeToLive = Timeout.InfiniteTimeSpan;
        configured.AutoPurge.InitialSweepDelay = TimeSpan.Zero;
        configured.Validate();

        // Assert
        Assert.True(configured.AutoPurge.IsEnabled);
        Assert.Equal(TimeSpan.FromMinutes(5), configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Completed));
        Assert.Equal(TimeSpan.FromHours(24), configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Failed));
        Assert.Null(configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Terminated));
        Assert.Null(configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Running));
        Assert.Null(configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Pending));
        Assert.Null(configured.AutoPurge.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Suspended));
    }

    [Fact]
    public async Task AutoPurge_FastPath_StampsExpiresAtAndDeletesExpiredBlobWithoutScanning()
    {
        // Arrange: Long InitialSweepDelay ensures only the in-memory fast path can delete the blob.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ShortOrch", _ => Task.FromResult("done"));
                tasks.AddOrchestratorFunc("WaitingOrch", async ctx => await ctx.WaitForExternalEvent<string>("Go"));
            },
            configureOptions: opts =>
            {
                opts.AutoPurge.CompletedTimeToLive = TimeSpan.FromMilliseconds(200);
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
                opts.AutoPurge.SweepInterval = TimeSpan.FromHours(1);
            });

        // Act
        string waitingId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("WaitingOrch");
        await harness.Client.WaitForInstanceStartAsync(waitingId).WaitAsync(TimeSpan.FromSeconds(5));

        string completedId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ShortOrch");
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(completedId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        string completedBlob = BlobNaming.InstanceBlobName(completedId);
        BlobPropertiesData? propsAfterComplete = await store.GetPropertiesAsync(completedBlob, CancellationToken.None);

        // Wait for the in-memory fast path to physically delete the expired blob.
        await WaitUntilAsync(() => !store.BlobExists(completedBlob), TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal("done", done.ReadOutputAs<string>());
        Assert.NotNull(propsAfterComplete);
        Assert.True(propsAfterComplete!.Metadata.ContainsKey("expiresat"));
        Assert.False(store.BlobExists(completedBlob));
        Assert.Equal(0, harness.Backend.AutoPurgeSweepCount);

        // Active waiting orchestration must never be purged and must not have expiresat.
        string waitingBlob = BlobNaming.InstanceBlobName(waitingId);
        BlobPropertiesData? waitingProps = await store.GetPropertiesAsync(waitingBlob, CancellationToken.None);
        Assert.NotNull(waitingProps);
        Assert.False(waitingProps!.Metadata.ContainsKey("expiresat"));
    }

    [Fact]
    public async Task AutoPurge_PerStatusOverrides_PurgesCompletedAndTerminatedWhileRetainingFailed()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("OkOrch", _ => Task.FromResult("ok"));
                tasks.AddOrchestratorFunc("FailOrch", _ => Task.FromException<string>(new InvalidOperationException("boom")));
                tasks.AddOrchestratorFunc("WaitOrch", async ctx => await ctx.WaitForExternalEvent<string>("Never"));
            },
            configureOptions: opts =>
            {
                opts.AutoPurge.TimeToLive = TimeSpan.FromMilliseconds(150);
                opts.AutoPurge.FailedTimeToLive = Timeout.InfiniteTimeSpan;
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
            });

        // Act
        string okId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("OkOrch");
        string failId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("FailOrch");
        string termId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("WaitOrch");

        await harness.Client.WaitForInstanceCompletionAsync(okId).WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Client.WaitForInstanceCompletionAsync(failId).WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Client.WaitForInstanceStartAsync(termId).WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Client.TerminateInstanceAsync(termId, "stop");
        await harness.Client.WaitForInstanceCompletionAsync(termId).WaitAsync(TimeSpan.FromSeconds(5));

        string okBlob = BlobNaming.InstanceBlobName(okId);
        string failBlob = BlobNaming.InstanceBlobName(failId);
        string termBlob = BlobNaming.InstanceBlobName(termId);

        await WaitUntilAsync(() => !store.BlobExists(okBlob) && !store.BlobExists(termBlob), TimeSpan.FromSeconds(5));

        // Assert: Completed and Terminated are purged; Failed has no expiresat and stays intact.
        Assert.False(store.BlobExists(okBlob));
        Assert.False(store.BlobExists(termBlob));
        Assert.True(store.BlobExists(failBlob));

        BlobPropertiesData? failProps = await store.GetPropertiesAsync(failBlob, CancellationToken.None);
        Assert.NotNull(failProps);
        Assert.False(failProps!.Metadata.ContainsKey("expiresat"));

        OrchestrationMetadata? failedMeta = await harness.Client.GetInstanceAsync(failId, getInputsAndOutputs: true);
        Assert.NotNull(failedMeta);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, failedMeta!.RuntimeStatus);
    }

    [Fact]
    public async Task AutoPurge_LogicalExpiration_HidesExpiredBlobBeforePhysicalDeletionAcrossAllApis()
    {
        // Arrange: Use a manual clock with 60s lease and 30s TTL so advancing 31s expires the blob logically
        // without expiring the partition lease or letting the real-time background purge timer fire.
        ManualTimeProvider clock = new(new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero));
        InMemoryOrchestrationBlobStore store = new(clock);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ApiOrch", _ => Task.FromResult("v1"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.LeaseDuration = TimeSpan.FromSeconds(60);
                opts.AutoPurge.TimeToLive = TimeSpan.FromSeconds(30);
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
                opts.AutoPurge.SweepInterval = TimeSpan.FromHours(1);
            });

        // Cold client with AutoPurge disabled still respects stamped expiresat metadata.
        AzureBlobStorageOptions coldOptions = new("UseDevelopmentStorage=true", "testcontainer")
        {
            TimeProvider = clock,
        };
        coldOptions.AutoPurge.TimeToLive = null;
        await using AzureBlobDurableTaskBackend coldBackend = new(coldOptions, store);
        AzureBlobDurableTaskClient coldClient = new("cold", coldBackend);

        string id = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "ApiOrch",
            new StartOrchestrationOptions { InstanceId = "op-logical-1" });
        OrchestrationMetadata done = await harness.Client
            .WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);

        // Before TTL elapses, both worker client and cold client see the completed instance.
        clock.Advance(TimeSpan.FromSeconds(25));
        Assert.NotNull(await harness.Client.GetInstanceAsync(id, getInputsAndOutputs: false));
        Assert.NotNull(await coldClient.GetInstanceAsync(id, getInputsAndOutputs: true));

        // Act: Advance clock past TTL while physical blob still exists in storage.
        clock.Advance(TimeSpan.FromSeconds(6));
        string blobName = BlobNaming.InstanceBlobName(id);
        Assert.True(store.BlobExists(blobName));

        // Assert: All read, query, history, and restart APIs hide the logically expired blob.
        Assert.Null(await harness.Client.GetInstanceAsync(id, getInputsAndOutputs: false));
        Assert.Null(await harness.Client.GetInstanceAsync(id, getInputsAndOutputs: true));
        Assert.Null(await coldClient.GetInstanceAsync(id, getInputsAndOutputs: false));
        Assert.Null(await coldClient.GetInstanceAsync(id, getInputsAndOutputs: true));

        List<OrchestrationMetadata> listed = [];
        await foreach (OrchestrationMetadata item in harness.Client.GetAllInstancesAsync())
        {
            listed.Add(item);
        }

        Assert.DoesNotContain(listed, item => item.InstanceId == id);
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.GetOrchestrationHistoryAsync(id));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.RestartAsync(id));

        // Deduplication against Completed treats the logically expired instance as non-existent and overwrites it.
        string recreatedId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "ApiOrch",
            new StartOrchestrationOptions
            {
                InstanceId = id,
                DedupeStatuses = ["Completed"],
            });
        Assert.Equal(id, recreatedId);
        OrchestrationMetadata recreated = await harness.Client
            .WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, recreated.RuntimeStatus);
        Assert.NotNull(await harness.Client.GetInstanceAsync(id, getInputsAndOutputs: false));
    }

    [Fact]
    public async Task AutoPurge_InstanceIdReuse_ETagFencingProtectsRecreatedExecution()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<bool, string>("ReusableOrch", async (ctx, shouldWait) =>
                {
                    if (shouldWait)
                    {
                        return await ctx.WaitForExternalEvent<string>("Finish");
                    }

                    return "first-run";
                });
            },
            configureOptions: opts =>
            {
                opts.AutoPurge.CompletedTimeToLive = TimeSpan.FromMilliseconds(200);
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
            });

        // Act: Complete run 1 (enqueued for purge at +200ms), then immediately recreate the same ID as a running workflow.
        const string instanceId = "reuse-etag-guard";
        await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "ReusableOrch",
            input: false,
            new StartOrchestrationOptions { InstanceId = instanceId });
        OrchestrationMetadata run1 = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("first-run", run1.ReadOutputAs<string>());

        await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "ReusableOrch",
            input: true,
            new StartOrchestrationOptions { InstanceId = instanceId });
        await harness.Client.WaitForInstanceStartAsync(instanceId).WaitAsync(TimeSpan.FromSeconds(5));

        // Wait until the stale purge entry for run 1 has drained from the in-memory queue.
        await WaitUntilAsync(() => harness.Backend.PendingAutoPurgeCount == 0, TimeSpan.FromSeconds(5));

        // Assert: Run 2 was NOT deleted because its ETag changed on recreation; it finishes normally.
        string blobName = BlobNaming.InstanceBlobName(instanceId);
        Assert.True(store.BlobExists(blobName));

        await harness.Client.RaiseEventAsync(instanceId, "Finish", "second-run");
        OrchestrationMetadata run2 = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("second-run", run2.ReadOutputAs<string>());
    }

    [Fact]
    public async Task AutoPurge_Partition0FallbackSweep_DeletesOrphanedBlobsAfterWorkerCrashAndQueueOverflow()
    {
        // Arrange: Worker 1 uses MaxInMemoryQueueSize = 1 and crashes before deleting any expired blobs.
        ManualTimeProvider clock = new(new DateTimeOffset(2026, 12, 10, 19, 0, 0, TimeSpan.Zero));
        InMemoryOrchestrationBlobStore store = new(clock);

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("FastOrch", _ => Task.FromResult("ok"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.AutoPurge.TimeToLive = TimeSpan.FromMinutes(5);
                opts.AutoPurge.MaxInMemoryQueueSize = 1;
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
            });

        List<string> ids = [];
        for (int i = 0; i < 4; i++)
        {
            string id = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("FastOrch");
            await worker1.Client.WaitForInstanceCompletionAsync(id).WaitAsync(TimeSpan.FromSeconds(5));
            ids.Add(id);
        }

        // Verify queue cap was enforced (at most 1 in memory; 3 spilled).
        Assert.True(worker1.Backend.PendingAutoPurgeCount <= 1);

        // Simulate abrupt crash of Worker 1 (in-memory queue is lost) and advance clock past TTL.
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        clock.Advance(TimeSpan.FromMinutes(6));

        // Also seed a non-expired completed blob (expires in +10m) to verify the sweep leaves it untouched.
        string unexpiredBlob = BlobNaming.InstanceBlobName("still-fresh");
        await store.CreateAppendBlobAsync(
            unexpiredBlob,
            BlobNaming.CreateBlobMetadata(
                "still-fresh",
                "FastOrch",
                string.Empty,
                "exec-fresh",
                OrchestrationRuntimeStatus.Completed,
                clock.GetUtcNow(),
                clock.GetUtcNow(),
                tags: null,
                epoch: 1,
                expiresAt: clock.GetUtcNow().AddMinutes(10)),
            expectedETag: null,
            ifNoneMatch: true,
            CancellationToken.None);

        // Act: Start Worker 2; it acquires Partition 0 and runs the background fallback sweep.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("FastOrch", _ => Task.FromResult("ok"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.AutoPurge.TimeToLive = TimeSpan.FromMinutes(5);
                opts.AutoPurge.InitialSweepDelay = TimeSpan.Zero;
                opts.AutoPurge.SweepInterval = TimeSpan.FromMinutes(15);
            });

        await WaitUntilAsync(() => worker2.Backend.AutoPurgeSweepCount >= 1, TimeSpan.FromSeconds(5));

        // Assert: All 4 orphaned expired blobs were purged; the unexpired blob remains.
        foreach (string id in ids)
        {
            Assert.False(store.BlobExists(BlobNaming.InstanceBlobName(id)));
        }

        Assert.True(store.BlobExists(unexpiredBlob));
    }

    [Fact]
    public async Task AutoPurge_ThrottlingBackoff_ReEnqueuesAndDeletesAfterThrottleClears()
    {
        // Arrange: Throw BlobThrottledException once on DeleteBlob for the instance blob, then allow deletion.
        InMemoryOrchestrationBlobStore store = new();
        int deleteAttempts = 0;
        int throttledAttempts = 0;

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ThrottleOrch", _ => Task.FromResult("ok"));
            },
            configureOptions: opts =>
            {
                opts.AutoPurge.TimeToLive = TimeSpan.FromMilliseconds(100);
                opts.AutoPurge.InitialSweepDelay = TimeSpan.FromHours(1);
            });

        string id = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ThrottleOrch");
        await harness.Client.WaitForInstanceCompletionAsync(id).WaitAsync(TimeSpan.FromSeconds(5));
        string instanceBlob = BlobNaming.InstanceBlobName(id);

        store.OnBeforeMutation = (op, blobName) =>
        {
            if (op == "DeleteBlob"
                && string.Equals(blobName, instanceBlob, StringComparison.Ordinal)
                && Interlocked.Increment(ref deleteAttempts) == 1)
            {
                Interlocked.Increment(ref throttledAttempts);
                throw new BlobThrottledException("Simulated HTTP 429 throttle.");
            }
        };

        // Act: Wait past the 1s initial throttle backoff for the retry to delete the blob.
        await WaitUntilAsync(() => !store.BlobExists(instanceBlob), TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, Volatile.Read(ref throttledAttempts));
        Assert.Equal(2, Volatile.Read(ref deleteAttempts));
        Assert.False(store.BlobExists(instanceBlob));
    }

    static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(predicate(), $"Condition was not met within {timeout}.");
    }

    sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        long utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref this.utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref this.utcTicks, delta.Ticks);
    }
}
