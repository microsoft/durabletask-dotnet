// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public class WorkflowAndManagementTests
{
    [Fact]
    public async Task ActivityChaining_CoalescesCommitsToOneAppendPerTurn()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("Chain", async (ctx, input) =>
                {
                    string s1 = await ctx.CallActivityAsync<string>("Step", $"{input}-1");
                    string s2 = await ctx.CallActivityAsync<string>("Step", $"{s1}-2");
                    string s3 = await ctx.CallActivityAsync<string>("Step", $"{s2}-3");
                    return s3;
                });
                tasks.AddActivityFunc<string, string>("Step", (_, input) => input);
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Chain", "start");
        OrchestrationMetadata metadata = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);
        IReadOnlyList<HistoryEvent> history = await harness.Client.GetOrchestrationHistoryAsync(instanceId);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, metadata.RuntimeStatus);
        Assert.Equal("start-1-2-3", metadata.ReadOutputAs<string>());

        // Exactly 4 coalesced AppendBlock calls:
        // 1: Start + TaskScheduled(0)
        // 2: TaskCompleted(0) + TaskScheduled(1)
        // 3: TaskCompleted(1) + TaskScheduled(2)
        // 4: TaskCompleted(2) + ExecutionCompleted
        Assert.Equal(4, store.AppendBlockCallCount);
        Assert.False(store.BlobExists(BlobNaming.ActiveBlobName(instanceId)));
        Assert.Contains(history, e => e is ExecutionStartedEvent s && s.Name == "Chain");
        Assert.Equal(3, history.Count(e => e is TaskScheduledEvent));
        Assert.Equal(3, history.Count(e => e is TaskCompletedEvent));
        Assert.Contains(history, e => e is ExecutionCompletedEvent c && c.OrchestrationStatus == OrchestrationRuntimeStatus.Completed);
    }

    [Fact]
    public async Task FanOutFanIn_WithCustomStatusAndTags_CompletesAccurately()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, int>("FanOut", async (ctx, count) =>
                {
                    ctx.SetCustomStatus("dispatching");
                    Task<int>[] work = Enumerable.Range(1, count)
                        .Select(i => ctx.CallActivityAsync<int>("Square", i))
                        .ToArray();
                    int[] results = await Task.WhenAll(work);
                    ctx.SetCustomStatus("done");
                    return results.Sum();
                });
                tasks.AddActivityFunc<int, int>("Square", (_, n) => n * n);
            });

        // Act
        StartOrchestrationOptions startOpts = new()
        {
            InstanceId = "fanout-1",
            Tags = new Dictionary<string, string> { ["team"] = "durable", ["tier"] = "api" },
        };
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("FanOut", 10, startOpts);
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(385, result.ReadOutputAs<int>());
        Assert.Equal("done", result.ReadCustomStatusAs<string>());
        Assert.Equal("durable", result.Tags["team"]);
        Assert.Equal("api", result.Tags["tier"]);
    }

    [Fact]
    public async Task TimersAndScheduledStart_FireDeterministically()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("TimerOrch", async ctx =>
                {
                    await ctx.CreateTimer(ctx.CurrentUtcDateTime.AddMilliseconds(40), CancellationToken.None);
                    return "timer-fired";
                });
            });

        // Act
        DateTimeOffset scheduledStart = DateTimeOffset.UtcNow.AddMilliseconds(40);
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "TimerOrch",
            new StartOrchestrationOptions { StartAt = scheduledStart });

        OrchestrationMetadata started = await harness.Client.WaitForInstanceStartAsync(instanceId);
        OrchestrationMetadata completed = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.NotEqual(OrchestrationRuntimeStatus.Pending, started.RuntimeStatus);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        Assert.Equal("timer-fired", completed.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ExternalEvents_WaitRaiseAndSendEvent_DeliverReliably()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("Approval", async ctx =>
                {
                    string approval = await ctx.WaitForExternalEvent<string>("Approved");
                    return $"decision:{approval}";
                });
                tasks.AddOrchestratorFunc<string, string>("Notifier", (ctx, targetId) =>
                {
                    ctx.SendEvent(targetId, "Approved", "yes-from-orch");
                    return Task.FromResult("sent");
                });
            });

        // Act
        string targetId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Approval");
        await harness.Client.WaitForInstanceStartAsync(targetId);
        string senderId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Notifier", targetId);

        OrchestrationMetadata senderResult = await harness.Client.WaitForInstanceCompletionAsync(senderId, getInputsAndOutputs: true);
        OrchestrationMetadata targetResult = await harness.Client.WaitForInstanceCompletionAsync(targetId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal("sent", senderResult.ReadOutputAs<string>());
        Assert.Equal("decision:yes-from-orch", targetResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task SubOrchestrations_AndRetries_WorkEndToEnd()
    {
        // Arrange
        int attempts = 0;
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("Parent", async (ctx, input) =>
                {
                    string child = await ctx.CallSubOrchestratorAsync<string>("Child", input);
                    return $"parent({child})";
                });
                tasks.AddOrchestratorFunc<string, string>("Child", async (ctx, input) =>
                {
                    RetryPolicy policy = new(3, TimeSpan.FromMilliseconds(15));
                    return await ctx.CallActivityAsync<string>("Flaky", input, TaskOptions.FromRetryPolicy(policy));
                });
                tasks.AddActivityFunc<string, string>("Flaky", (_, input) =>
                {
                    if (Interlocked.Increment(ref attempts) < 3)
                    {
                        throw new InvalidOperationException("transient error");
                    }

                    return input.ToUpperInvariant();
                });
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Parent", "hello");
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("parent(HELLO)", result.ReadOutputAs<string>());
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task ContinueAsNew_ResetsAppendBlobBlockCountAndCarriesOverEvents()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, int>("Counter", async (ctx, current) =>
                {
                    int next = await ctx.CallActivityAsync<int>("Inc", current);
                    if (next < 4)
                    {
                        ctx.ContinueAsNew(next, preserveUnprocessedEvents: true);
                        return next;
                    }

                    return next;
                });
                tasks.AddActivityFunc<int, int>("Inc", (_, value) => value + 1);
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("Counter", 0);
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);
        IReadOnlyList<HistoryEvent> finalHistory = await harness.Client.GetOrchestrationHistoryAsync(instanceId);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(4, result.ReadOutputAs<int>());

        // The append blob was reset on each ContinueAsNew so the final blob contains ONLY the last generation's 2 blocks:
        // Block 1: Start(3) + TaskScheduled(Inc(3))
        // Block 2: TaskCompleted(4) + ExecutionCompleted(4)
        Assert.Equal(2, store.GetCommittedBlockCount(BlobNaming.InstanceBlobName(instanceId)));
        Assert.Single(finalHistory.OfType<TaskScheduledEvent>());
    }

    [Fact]
    public async Task SuspendResumeTerminateRestartQueryAndPurge_AllWorkAsExpected()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("WaitOrch", async (ctx, input) =>
                {
                    string ev = await ctx.WaitForExternalEvent<string>("Go");
                    return $"{input}:{ev}";
                });
                tasks.AddOrchestratorFunc<string, string>("QuickOrch", (_, input) => Task.FromResult($"quick:{input}"));
            });

        // 1. Suspend / Resume
        string suspendId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "WaitOrch",
            "s",
            new StartOrchestrationOptions { InstanceId = "prefix-suspend-1" });
        await harness.Client.WaitForInstanceStartAsync(suspendId);

        await harness.Client.SuspendInstanceAsync(suspendId, "pause");
        OrchestrationMetadata? suspendedMeta = await harness.Client.GetInstanceAsync(suspendId);
        Assert.Equal(OrchestrationRuntimeStatus.Suspended, suspendedMeta?.RuntimeStatus);

        // Event raised while suspended is buffered until resumed.
        await harness.Client.RaiseEventAsync(suspendId, "Go", "after-resume");
        OrchestrationMetadata? stillSuspended = await harness.Client.GetInstanceAsync(suspendId);
        Assert.Equal(OrchestrationRuntimeStatus.Suspended, stillSuspended?.RuntimeStatus);

        await harness.Client.ResumeInstanceAsync(suspendId, "go");
        OrchestrationMetadata resumedDone = await harness.Client.WaitForInstanceCompletionAsync(suspendId, getInputsAndOutputs: true);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, resumedDone.RuntimeStatus);
        Assert.Equal("s:after-resume", resumedDone.ReadOutputAs<string>());

        // 2. Terminate
        string termId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "WaitOrch",
            "t",
            new StartOrchestrationOptions { InstanceId = "prefix-term-1" });
        await harness.Client.WaitForInstanceStartAsync(termId);
        await harness.Client.TerminateInstanceAsync(termId, new TerminateInstanceOptions { Output = "cancelled-by-user" });
        OrchestrationMetadata termDone = await harness.Client.WaitForInstanceCompletionAsync(termId, getInputsAndOutputs: true);
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, termDone.RuntimeStatus);
        Assert.Equal("cancelled-by-user", termDone.ReadOutputAs<string>());

        // 3. Deduplication
        string quickId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "QuickOrch",
            "v1",
            new StartOrchestrationOptions { InstanceId = "prefix-quick-1" });
        await harness.Client.WaitForInstanceCompletionAsync(quickId);
        await Assert.ThrowsAsync<OrchestrationAlreadyExistsException>(() =>
            harness.Client.ScheduleNewOrchestrationInstanceAsync(
                "QuickOrch",
                "v2",
                new StartOrchestrationOptions
                {
                    InstanceId = quickId,
                    DedupeStatuses = ["Completed"],
                }));

        // 4. Restart with new instance ID and same instance ID
        string restartedNewId = await harness.Client.RestartAsync(quickId, restartWithNewInstanceId: true);
        Assert.NotEqual(quickId, restartedNewId);
        OrchestrationMetadata restartedNewDone = await harness.Client.WaitForInstanceCompletionAsync(restartedNewId, getInputsAndOutputs: true);
        Assert.Equal("quick:v1", restartedNewDone.ReadOutputAs<string>());

        string restartedSameId = await harness.Client.RestartAsync(quickId, restartWithNewInstanceId: false);
        Assert.Equal(quickId, restartedSameId);
        OrchestrationMetadata restartedSameDone = await harness.Client.WaitForInstanceCompletionAsync(restartedSameId, getInputsAndOutputs: true);
        Assert.Equal("quick:v1", restartedSameDone.ReadOutputAs<string>());

        // 5. GetAllInstancesAsync (metadata-only query should perform ZERO blob downloads!)
        store.ResetCounters();
        List<OrchestrationMetadata> queried = [];
        await foreach (OrchestrationMetadata item in harness.Client.GetAllInstancesAsync(
            new OrchestrationQuery(
                Statuses: [OrchestrationRuntimeStatus.Completed],
                InstanceIdPrefix: "prefix-",
                PageSize: 1,
                FetchInputsAndOutputs: false)))
        {
            queried.Add(item);
        }

        Assert.Equal(2, queried.Count);
        Assert.Equal(0, store.DownloadCallCount);

        // 6. Purge single & purge all
        PurgeResult singlePurge = await harness.Client.PurgeInstanceAsync(termId);
        Assert.Equal(1, singlePurge.PurgedInstanceCount);
        Assert.Null(await harness.Client.GetInstanceAsync(termId));

        PurgeResult bulkPurge = await harness.Client.PurgeAllInstancesAsync(
            new PurgeInstancesFilter(Statuses: [OrchestrationRuntimeStatus.Completed]));
        Assert.Equal(3, bulkPurge.PurgedInstanceCount);
    }

    [Fact]
    public async Task RecursiveTerminateAndRecursivePurge_ApplyToSubOrchestrations()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ParentWait", async ctx =>
                {
                    return await ctx.CallSubOrchestratorAsync<string>(
                        "ChildWait",
                        options: new SubOrchestrationOptions { InstanceId = "child-sub-1" });
                });
                tasks.AddOrchestratorFunc("ChildWait", async ctx =>
                {
                    return await ctx.WaitForExternalEvent<string>("Never");
                });
            });

        // Act
        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentWait");
        await harness.Client.WaitForInstanceStartAsync("child-sub-1");

        await harness.Client.TerminateInstanceAsync(parentId, new TerminateInstanceOptions { Recursive = true });
        OrchestrationMetadata parentDone = await harness.Client.WaitForInstanceCompletionAsync(parentId);
        OrchestrationMetadata childDone = await harness.Client.WaitForInstanceCompletionAsync("child-sub-1");

        PurgeResult purge = await harness.Client.PurgeInstanceAsync(parentId, new PurgeInstanceOptions { Recursive = true });

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, parentDone.RuntimeStatus);
        Assert.Equal(OrchestrationRuntimeStatus.Terminated, childDone.RuntimeStatus);
        Assert.Equal(2, purge.PurgedInstanceCount);
        Assert.Null(await harness.Client.GetInstanceAsync(parentId));
        Assert.Null(await harness.Client.GetInstanceAsync("child-sub-1"));
    }
}
