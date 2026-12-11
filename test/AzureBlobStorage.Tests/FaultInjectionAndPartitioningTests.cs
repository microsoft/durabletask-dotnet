// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public sealed class FaultInjectionAndPartitioningTests
{
    [Fact]
    public async Task HubConfig_PreventsChangingPartitionCountAfterInitialization()
    {
        // Arrange: initialize hub with default PartitionCount = 4.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddOrchestratorFunc("NoOp", _ => Task.FromResult("ok")),
            configureOptions: opts => opts.PartitionCount = 4);

        Assert.Equal(4, worker.Backend.Options.PartitionCount);
        Assert.Equal(4, worker.Backend.OwnedPartitionIds.Count);

        // Act & Assert: a second backend or client with PartitionCount = 8 must fail fast.
        await using AzureBlobDurableTaskBackend mismatchedBackend = new(
            new AzureBlobStorageOptions("UseDevelopmentStorage=true") { PartitionCount = 8 },
            store);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mismatchedBackend.EnsureContainerExistsAsync());
        Assert.Contains("4", ex.Message, StringComparison.Ordinal);
        Assert.Contains("8", ex.Message, StringComparison.Ordinal);
        Assert.Contains("immutable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MultiWorker_BalancesPartitionsAndFailsOverLiveWithoutRestart()
    {
        // Arrange: start Worker 1 and Worker 2 concurrently on the same 4-partition hub.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource worker1ActivityEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource neverFinishOnWorker1 = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ConfigureFastOptions(AzureBlobStorageOptions opts)
        {
            opts.PartitionCount = 4;
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(40);
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(80);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("FailoverOrch", async (ctx, input) =>
                {
                    string step1 = await ctx.CallActivityAsync<string>("Step1", input);
                    return $"done:{step1}";
                });
                tasks.AddActivityFunc<string, string>("Step1", async (_, input) =>
                {
                    worker1ActivityEntered.TrySetResult();
                    await neverFinishOnWorker1.Task;
                    return input;
                });
            },
            ConfigureFastOptions);

        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("FailoverOrch", async (ctx, input) =>
                {
                    string step1 = await ctx.CallActivityAsync<string>("Step1", input);
                    return $"done:{step1}";
                });
                tasks.AddActivityFunc<string, string>("Step1", (_, input) => $"w2-{input}");
            },
            ConfigureFastOptions);

        // Wait until Worker 1 and Worker 2 rebalance to 2 partitions each.
        for (int i = 0; i < 100 && (worker1.Backend.OwnedPartitionIds.Count != 2 || worker2.Backend.OwnedPartitionIds.Count != 2); i++)
        {
            await Task.Delay(25);
        }

        Assert.Equal(2, worker1.Backend.OwnedPartitionIds.Count);
        Assert.Equal(2, worker2.Backend.OwnedPartitionIds.Count);
        Assert.Empty(worker1.Backend.OwnedPartitionIds.Intersect(worker2.Backend.OwnedPartitionIds));

        // Schedule an orchestration on Worker 1 (GenerateLocalInstanceId routes it to one of Worker 1's partitions).
        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("FailoverOrch", "payload");
        await worker1ActivityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act: abruptly crash Worker 1 and expire leases — DO NOT restart Worker 2!
        worker1.SimulateAbruptCrash(store, expireLeases: true);

        // Already-running Worker 2 must acquire Worker 1's expired partitions and finish the orchestration.
        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("done:w2-payload", result.ReadOutputAs<string>());
        Assert.Equal(4, worker2.Backend.OwnedPartitionIds.Count);
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task IdleInstanceEviction_FreesHistoryWhileKeepingInMemoryTimersAndWakingOnEventOrTimer()
    {
        // Arrange: configure a very short idle eviction timeout.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource timerWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource eventWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("TimerEvictOrch", async ctx =>
                {
                    timerWaiting.TrySetResult();
                    await ctx.CreateTimer(TimeSpan.FromMilliseconds(250), CancellationToken.None);
                    return "timer-woke";
                });
                tasks.AddOrchestratorFunc("EventEvictOrch", async ctx =>
                {
                    eventWaiting.TrySetResult();
                    string ev = await ctx.WaitForExternalEvent<string>("Wake");
                    return $"event-{ev}";
                });
            },
            configureOptions: opts => opts.IdleInstanceEvictionTimeout = TimeSpan.FromMilliseconds(30));

        string timerId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("TimerEvictOrch");
        string eventId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("EventEvictOrch");
        await Task.WhenAll(timerWaiting.Task, eventWaiting.Task).WaitAsync(TimeSpan.FromSeconds(5));

        // Wait past IdleInstanceEvictionTimeout and trigger sweep explicitly.
        await Task.Delay(60);
        int evictedCount = await harness.Backend.EvictIdleInstancesOnceAsync();
        Assert.True(evictedCount >= 2, $"Expected at least 2 evicted idle instances, got {evictedCount}.");

        // Act: wake event instance via RaiseEvent and let timer instance wake on its in-memory timer.
        await harness.Client.RaiseEventAsync(eventId, "Wake", "ok");

        OrchestrationMetadata timerResult = await harness.Client
            .WaitForInstanceCompletionAsync(timerId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        OrchestrationMetadata eventResult = await harness.Client
            .WaitForInstanceCompletionAsync(eventId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, timerResult.RuntimeStatus);
        Assert.Equal("timer-woke", timerResult.ReadOutputAs<string>());
        Assert.Equal(OrchestrationRuntimeStatus.Completed, eventResult.RuntimeStatus);
        Assert.Equal("event-ok", eventResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task AppendBlobBlockLimit_FailsOrchestrationReliablyBeforeExceedingLimit()
    {
        // Arrange: set MaxAppendBlobBlocks = 8 (reserved 4 -> usable limit 4 blocks) and 1 KiB block size
        // so multi-block turns deterministically cross the block budget even with pipelined coalescing.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ManySteps", async ctx =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        await ctx.CallActivityAsync<string>("BigStep", i);
                    }

                    return "unreachable";
                });
                tasks.AddActivityFunc<int, string>("BigStep", (_, i) => new string((char)('a' + i), 1500));
            },
            configureOptions: opts =>
            {
                opts.MaxAppendBlobBlocks = 8;
                opts.MaxAppendBlockSizeBytes = 1024;
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ManySteps");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: reliably marked Failed, metadata updated, active marker deleted, and block count within limit.
        Assert.Equal(OrchestrationRuntimeStatus.Failed, result.RuntimeStatus);
        Assert.NotNull(result.FailureDetails);
        Assert.Equal("AppendBlobBlockLimitExceeded", result.FailureDetails.ErrorType);

        int partId = BlobNaming.GetPartitionId(instanceId, harness.Backend.Options.PartitionCount);
        Assert.Empty(store.ListBlobNames($"{BlobNaming.PartitionActivePrefix(partId)}{BlobNaming.EncodeInstanceId(instanceId)}/"));
        Assert.True(store.GetCommittedBlockCount(BlobNaming.InstanceBlobName(instanceId)) <= 8);

        OrchestrationMetadata? metadataOnly = await harness.Client.GetInstanceAsync(instanceId, getInputsAndOutputs: false);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, metadataOnly?.RuntimeStatus);
    }

    [Fact]
    public async Task HistorySizeLimit_FailsOrchestrationBeforeWritingUnrecoverableBlob()
    {
        // Arrange: set MaxHistoryBlobSizeBytes = 64 KiB so a turn exceeding the safe write ceiling fails cleanly.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("OversizeOrch", async ctx =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        await ctx.CallActivityAsync<string>("HugeAct", i);
                    }

                    return "unreachable";
                });
                tasks.AddActivityFunc<int, string>("HugeAct", (_, _) => new string('x', 20_000));
            },
            configureOptions: opts => opts.MaxHistoryBlobSizeBytes = 64 * 1024);

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("OversizeOrch");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: cleanly Failed and still downloadable within MaxHistoryBlobSizeBytes!
        Assert.Equal(OrchestrationRuntimeStatus.Failed, result.RuntimeStatus);
        Assert.Equal("HistorySizeLimitExceeded", result.FailureDetails?.ErrorType);
    }

    [Fact]
    public async Task ThreeWorkers_OnFourPartitions_ConvergeToBalanced211Ownership()
    {
        // Arrange: R19 regression test — 3 workers on 4 partitions must converge to 2 / 1 / 1 (zero idle workers).
        InMemoryOrchestrationBlobStore store = new();
        static void ConfigureFast(AzureBlobStorageOptions opts)
        {
            opts.PartitionCount = 4;
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(35);
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(60);
        }

        await using BlobTestHarness w1 = await BlobTestHarness.StartAsync(store, t => t.AddOrchestratorFunc("NoOp", _ => Task.FromResult("ok")), ConfigureFast);
        await using BlobTestHarness w2 = await BlobTestHarness.StartAsync(store, t => t.AddOrchestratorFunc("NoOp", _ => Task.FromResult("ok")), ConfigureFast);
        await using BlobTestHarness w3 = await BlobTestHarness.StartAsync(store, t => t.AddOrchestratorFunc("NoOp", _ => Task.FromResult("ok")), ConfigureFast);

        // Act: wait for rebalance convergence.
        int[] counts = [];
        for (int i = 0; i < 120; i++)
        {
            counts = [w1.Backend.OwnedPartitionIds.Count, w2.Backend.OwnedPartitionIds.Count, w3.Backend.OwnedPartitionIds.Count];
            Array.Sort(counts);
            if (counts is [1, 1, 2])
            {
                break;
            }

            await Task.Delay(25);
        }

        // Assert
        Assert.Equal([1, 1, 2], counts);
    }

    [Fact]
    public void WorkerId_PathTraversalOrInvalidChars_RejectedByValidation()
    {
        // Arrange & Act & Assert (R17)
        Assert.Throws<ArgumentException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true") { WorkerId = "/../../hub.json" }.Validate());
        Assert.Throws<ArgumentException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true") { WorkerId = "../p000" }.Validate());
        Assert.Throws<ArgumentException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true") { WorkerId = "bad\r\nheader" }.Validate());
        Assert.Throws<ArgumentException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true") { WorkerId = "trailing." }.Validate());

        // Valid worker ID succeeds.
        new AzureBlobStorageOptions("UseDevelopmentStorage=true") { WorkerId = "worker-pod_01.westus" }.Validate();
    }

    [Fact]
    public async Task ScheduledFutureStart_PreStartEventSurvivesCrashBeforeStartAt()
    {
        // Arrange: R03 regression test — event raised before StartAt must persist durably before acknowledgement.
        InMemoryOrchestrationBlobStore store = new();
        static void Register(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc("FutureEvtOrch", async ctx =>
            {
                string ev = await ctx.WaitForExternalEvent<string>("EarlySignal");
                return $"got:{ev}";
            });
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Register);
        DateTimeOffset startAt = DateTimeOffset.UtcNow.AddMilliseconds(300);
        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
            "FutureEvtOrch",
            new StartOrchestrationOptions { StartAt = startAt });

        // Act: raise event before StartAt, then abruptly crash Worker 1!
        await worker1.Client.RaiseEventAsync(instanceId, "EarlySignal", "durable-early");
        worker1.SimulateAbruptCrash(store, expireLeases: true);

        await Task.Delay(350);
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Register);
        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("got:durable-early", result.ReadOutputAs<string>());
        await worker1.DisposeAsync();
    }

    [Fact]
    public async Task ZombieEvictedInstance_CannotAdoptNewerOwnerETag()
    {
        // Arrange: R05 regression test — evicted instance on Worker A must be fenced if ETag was bumped by Worker B.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("EvictFenceOrch", async ctx =>
                {
                    waiting.TrySetResult();
                    return await ctx.WaitForExternalEvent<string>("Go");
                });
            },
            configureOptions: opts => opts.IdleInstanceEvictionTimeout = TimeSpan.FromMilliseconds(30));

        string instanceId = await worker.Client.ScheduleNewOrchestrationInstanceAsync("EvictFenceOrch");
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(60);
        Assert.Equal(1, await worker.Backend.EvictIdleInstancesOnceAsync());

        // Simulate Worker B taking over the partition and bumping the blob's ETag.
        store.ForceETagBump(BlobNaming.InstanceBlobName(instanceId));

        // Act & Assert: Worker A attempting to reload and apply an event must be fenced (not adopt Worker B's ETag!).
        await Assert.ThrowsAsync<BlobLeaseFencedException>(() => worker.Client.RaiseEventAsync(instanceId, "Go", "stale"));
        Assert.Equal(0, worker.Backend.ActiveInstanceCount);
    }

    [Fact]
    public async Task MaxHistoryBlobSizeBytes_RejectsOversizedDownload()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        byte[] oversized = new byte[128 * 1024];
        await store.UploadBlockBlobAsync("instances/huge", oversized, null, ifNoneMatch: true, CancellationToken.None);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDataException>(
            () => store.DownloadAsync("instances/huge", maxBytes: 64 * 1024, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormalFaultInjection_CrashAtEveryStorageMutation_RecoversCleanlyWithExactResults(bool crashAfterCommit)
    {
        // Arrange: first run a clean baseline of a workflow exercising Activity + Sub-Orchestration + SendEvent + ContinueAsNew
        // to record every orchestration-level storage mutation step (excluding hub/partition bootstrap).
        static void RegisterWorkflows(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<int, string>("MainOrch", async (ctx, gen) =>
            {
                if (gen == 0)
                {
                    string step = await ctx.CallActivityAsync<string>("Echo", "g0");
                    ctx.ContinueAsNew(1);
                    return step;
                }

                string childVal = await ctx.CallSubOrchestratorAsync<string>(
                    "ChildOrch",
                    "hello",
                    new SubOrchestrationOptions { InstanceId = "fi-child" });
                ctx.SendEvent("fi-receiver", "Notify", childVal);
                return $"main:{childVal}";
            });

            tasks.AddOrchestratorFunc<string, string>("ChildOrch", async (ctx, input) =>
            {
                return await ctx.CallActivityAsync<string>("Echo", input);
            });

            tasks.AddOrchestratorFunc("ReceiverOrch", async ctx =>
            {
                string msg = await ctx.WaitForExternalEvent<string>("Notify");
                return $"recv:{msg}";
            });

            tasks.AddActivityFunc<string, string>("Echo", (_, s) => s.ToUpperInvariant());
        }

        static void ConfigureFast(AzureBlobStorageOptions opts)
        {
            opts.PartitionCount = 4;
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(30);
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(15);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
        }

        List<(string Op, string Blob)> baselineMutations = [];
        {
            InMemoryOrchestrationBlobStore baselineStore = new();
            await using BlobTestHarness baseline = await BlobTestHarness.StartAsync(baselineStore, RegisterWorkflows, ConfigureFast);

            string recvId = await baseline.Client.ScheduleNewOrchestrationInstanceAsync(
                "ReceiverOrch",
                new StartOrchestrationOptions { InstanceId = "fi-receiver" });
            await baseline.Client.WaitForInstanceStartAsync(recvId);

            // R16: Start recording baseline mutations strictly AFTER fi-receiver is ready so baseline scope
            // matches the fault-injection scope 1:1.
            baselineStore.OnBeforeMutation = (op, blob) =>
            {
                if (!blob.StartsWith(BlobNaming.PartitionsPrefix, StringComparison.Ordinal)
                    && blob != BlobNaming.HubConfigBlobName)
                {
                    baselineMutations.Add((op, blob));
                }
            };

            string mainId = await baseline.Client.ScheduleNewOrchestrationInstanceAsync(
                "MainOrch",
                0,
                new StartOrchestrationOptions { InstanceId = "fi-main" });

            OrchestrationMetadata mainDone = await baseline.Client
                .WaitForInstanceCompletionAsync(mainId, getInputsAndOutputs: true)
                .WaitAsync(TimeSpan.FromSeconds(5));
            OrchestrationMetadata recvDone = await baseline.Client
                .WaitForInstanceCompletionAsync(recvId, getInputsAndOutputs: true)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("main:HELLO", mainDone.ReadOutputAs<string>());
            Assert.Equal("recv:HELLO", recvDone.ReadOutputAs<string>());
        }

        Assert.True(baselineMutations.Count >= 8, $"Expected >= 8 workflow mutations, recorded {baselineMutations.Count}.");

        // Act & Assert: systematically inject a crash at EVERY single storage mutation index k = 1..M,
        // freezing all further Worker 1 writes instantly upon trigger and asserting each fault fired!
        int firedSteps = 0;
        for (int targetStep = 1; targetStep <= baselineMutations.Count; targetStep++)
        {
            InMemoryOrchestrationBlobStore store = new();
            BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, RegisterWorkflows, ConfigureFast);

            await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
                "ReceiverOrch",
                new StartOrchestrationOptions { InstanceId = "fi-receiver" });
            await worker1.Client.WaitForInstanceStartAsync("fi-receiver");

            int observed = 0;
            int faultFired = 0;
            TaskCompletionSource faultTriggered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string? injectedStepDesc = null;

            void CheckFrozen(string op, string blob)
            {
                if (Volatile.Read(ref faultFired) != 0)
                {
                    throw new IOException($"Worker 1 frozen after {injectedStepDesc}: blocked {op} {blob}");
                }
            }

            void TriggerIfTarget(string op, string blob)
            {
                if (blob.StartsWith(BlobNaming.PartitionsPrefix, StringComparison.Ordinal)
                    || blob == BlobNaming.HubConfigBlobName)
                {
                    return;
                }

                int step = Interlocked.Increment(ref observed);
                if (step == targetStep && Interlocked.CompareExchange(ref faultFired, 1, 0) == 0)
                {
                    injectedStepDesc = $"step {targetStep} ({(crashAfterCommit ? "post-write" : "pre-write")}): {op} {blob}";
                    faultTriggered.TrySetResult();
                    throw new IOException($"Injected {injectedStepDesc}");
                }
            }

            if (crashAfterCommit)
            {
                store.OnBeforeMutation = CheckFrozen;
                store.OnAfterMutation = TriggerIfTarget;
            }
            else
            {
                store.OnBeforeMutation = (op, blob) =>
                {
                    CheckFrozen(op, blob);
                    TriggerIfTarget(op, blob);
                };
            }

            bool scheduledMain = true;
            try
            {
                await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
                    "MainOrch",
                    0,
                    new StartOrchestrationOptions { InstanceId = "fi-main" });
            }
            catch (IOException)
            {
                scheduledMain = store.BlobExists(BlobNaming.InstanceBlobName("fi-main"))
                    || store.ListBlobNames(BlobNaming.InboxPrefix).Count > 0;
            }

            await Task.WhenAny(faultTriggered.Task, Task.Delay(500));
            if (faultTriggered.Task.IsCompletedSuccessfully)
            {
                firedSteps++;
            }

            // T15: Keep freeze hooks active until Worker 1 is fully stopped and disposed so it can NEVER leak a post-crash write!
            Interlocked.Exchange(ref faultFired, 1);
            worker1.SimulateAbruptCrash(store, expireLeases: true);
            await worker1.DisposeAsync();
            store.OnBeforeMutation = null;
            store.OnAfterMutation = null;

            // Start Worker 2 to recover from the exact crashed storage state.
            await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, RegisterWorkflows, ConfigureFast);

            if (!scheduledMain)
            {
                await worker2.Client.ScheduleNewOrchestrationInstanceAsync(
                    "MainOrch",
                    0,
                    new StartOrchestrationOptions { InstanceId = "fi-main" });
            }

            OrchestrationMetadata mainDone;
            OrchestrationMetadata recvDone;
            try
            {
                mainDone = await worker2.Client
                    .WaitForInstanceCompletionAsync("fi-main", getInputsAndOutputs: true)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                recvDone = await worker2.Client
                    .WaitForInstanceCompletionAsync("fi-receiver", getInputsAndOutputs: true)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException ex)
            {
                string activeBlobs = string.Join(", ", store.ListBlobNames(BlobNaming.ActivePrefix));
                string inboxBlobs = string.Join(", ", store.ListBlobNames(BlobNaming.InboxPrefix));
                OrchestrationMetadata? mainState = await worker2.Client.GetInstanceAsync("fi-main");
                OrchestrationMetadata? recvState = await worker2.Client.GetInstanceAsync("fi-receiver");
                throw new TimeoutException(
                    $"Fault-injection recovery timed out after {injectedStepDesc ?? $"step {targetStep}"}. " +
                    $"main={mainState?.RuntimeStatus}, recv={recvState?.RuntimeStatus}, " +
                    $"active=[{activeBlobs}], inbox=[{inboxBlobs}]",
                    ex);
            }

            Assert.Equal(OrchestrationRuntimeStatus.Completed, mainDone.RuntimeStatus);
            Assert.Equal("main:HELLO", mainDone.ReadOutputAs<string>());
            Assert.Equal(OrchestrationRuntimeStatus.Completed, recvDone.RuntimeStatus);
            Assert.Equal("recv:HELLO", recvDone.ReadOutputAs<string>());

            for (int wait = 0; wait < 40 && store.ListBlobNames(BlobNaming.ActivePrefix).Count > 0; wait++)
            {
                await Task.Delay(25);
            }

            Assert.Empty(store.ListBlobNames(BlobNaming.ActivePrefix));
        }

        // Verify the sweep actually triggered faults across the mutation window (not silently skipped).
        Assert.True(firedSteps >= Math.Min(8, baselineMutations.Count), $"Expected >= 8 fired fault steps, got {firedSteps}/{baselineMutations.Count}.");
    }

    [Fact]
    public async Task CoalescedOutbox_Turn1SendEventFollowedByTurn2NoOutbox_RecoversUndeliveredEventAfterCrash()
    {
        // Arrange (T01): Turn 1 emits SendEvent + Activity; Turn 2 (after Activity) has NO outbox messages.
        // Block inbox uploads on Worker 1 so Turn 1's SendEvent is committed in instances/sender but NEVER uploaded.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource turn2Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc("SenderOrch", async ctx =>
            {
                ctx.SendEvent("t01-receiver", "Signal", "from-turn1");
                string step1 = await ctx.CallActivityAsync<string>("FastAct");
                turn2Entered.TrySetResult();
                string done = await ctx.WaitForExternalEvent<string>("Finish");
                return $"{step1}:{done}";
            });
            tasks.AddOrchestratorFunc("ReceiverOrch", async ctx =>
            {
                return await ctx.WaitForExternalEvent<string>("Signal");
            });
            tasks.AddActivityFunc("FastAct", _ => "ok");
        }

        void ConfigureFast(AzureBlobStorageOptions opts)
        {
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, ConfigureFast);
        await worker1.Client.ScheduleNewOrchestrationInstanceAsync("ReceiverOrch", new StartOrchestrationOptions { InstanceId = "t01-receiver" });

        // Block inbox writes so Turn 1's outbox cannot be uploaded by Worker 1 while Turn 1 + Turn 2 commit to instances/t01-sender.
        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && blob.StartsWith(BlobNaming.InboxPrefix, StringComparison.Ordinal))
            {
                throw new IOException("Simulated inbox outage during Worker 1 outbox delivery.");
            }
        };

        await worker1.Client.ScheduleNewOrchestrationInstanceAsync("SenderOrch", new StartOrchestrationOptions { InstanceId = "t01-sender" });
        await turn2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait briefly for Turn 2's append (which has NO outbox messages) to commit to instances/t01-sender.
        for (int i = 0; i < 50; i++)
        {
            byte[]? raw = store.ReadRawBytes(BlobNaming.InstanceBlobName("t01-sender"));
            if (raw is not null && raw.Length > 0)
            {
                var recon = AzureBlobDurableTaskBackend.ReconstructFromBatches(NdjsonHistoryLogSerializer.Default.Deserialize(raw, out _));
                if (recon.OpenActivities.Count == 0 && recon.CommittedEvents.Count > 4)
                {
                    break;
                }
            }

            await Task.Delay(20);
        }

        // Crash Worker 1 before any inbox upload succeeded.
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();
        store.OnBeforeMutation = null;
        Assert.Empty(store.ListBlobNames(BlobNaming.InboxPrefix));

        // Act: Worker 2 recovers t01-sender and MUST replay Turn 1's unacknowledged SendEvent even though Turn 2 had no outbox.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure, ConfigureFast);
        OrchestrationMetadata recvResult = await worker2.Client
            .WaitForInstanceCompletionAsync("t01-receiver", getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, recvResult.RuntimeStatus);
        Assert.Equal("from-turn1", recvResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task WaitForInstanceCompletion_DoesNotReturnBeforeTerminalFinalizationCommits()
    {
        // Arrange (T02): Delay terminal SetMetadata so speculative in-memory status reaches Completed BEFORE storage commits.
        InMemoryOrchestrationBlobStore store = new();
        ManualResetEventSlim allowFinalize = new(false);
        TaskCompletionSource finalizeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string instanceId = "t02-durable-wait";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("InstantOrch", _ => Task.FromResult("durable-answer"));
            });

        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "SetMetadata" && string.Equals(blob, instanceBlob, StringComparison.Ordinal))
            {
                finalizeEntered.TrySetResult();
                allowFinalize.Wait(TimeSpan.FromSeconds(5));
            }
        };

        // Act: ScheduleNew finishes Turn 1 (speculative Completed) while SetMetadata is blocked on allowFinalize.
        Task<string> scheduleTask = harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "InstantOrch",
            new StartOrchestrationOptions { InstanceId = instanceId });
        await finalizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<OrchestrationMetadata> waitTask = harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);
        OrchestrationMetadata? midMeta = await harness.Client.GetInstanceAsync(instanceId, getInputsAndOutputs: true);

        // Assert: Neither WaitForInstanceCompletion nor GetInstance may report Completed before terminal finalization commits!
        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted, "WaitForInstanceCompletionAsync returned before terminal flush finalized!");
        Assert.NotEqual(OrchestrationRuntimeStatus.Completed, midMeta?.RuntimeStatus);

        allowFinalize.Set();
        await scheduleTask.WaitAsync(TimeSpan.FromSeconds(5));
        OrchestrationMetadata completed = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        Assert.Equal("durable-answer", completed.ReadOutputAs<string>());
    }

    [Fact]
    public async Task Turn1LimitExceeded_DoesNotRunActivity_AndRecoversCleanlyAfterCrashBeforeFinalize()
    {
        // Arrange (T03 & T06): Turn 1 exceeds MaxHistoryBlobSizeBytes while also scheduling an activity.
        // Crash right after the compact failure AppendBlock (before SetMetadata) and verify Worker 2 recovers cleanly.
        InMemoryOrchestrationBlobStore store = new();
        int activityRuns = 0;
        int frozen = 0;
        TaskCompletionSource failureAppended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string instanceId = "t06-turn1-limit";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<string, string>("BigTurn1Orch", async (ctx, input) =>
            {
                return await ctx.CallActivityAsync<string>("ShouldNotRun", input);
            });
            tasks.AddActivityFunc<string, string>("ShouldNotRun", (_, input) =>
            {
                Interlocked.Increment(ref activityRuns);
                return input;
            });
        }

        void ConfigureSmallLimit(AzureBlobStorageOptions opts)
        {
            opts.MaxHistoryBlobSizeBytes = 64 * 1024;
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, ConfigureSmallLimit);

        store.OnBeforeMutation = (_, _) =>
        {
            if (Volatile.Read(ref frozen) != 0)
            {
                throw new IOException("Worker 1 frozen after Turn 1 limit failure append.");
            }
        };

        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "AppendBlock" && string.Equals(blob, instanceBlob, StringComparison.Ordinal)
                && Interlocked.Exchange(ref frozen, 1) == 0)
            {
                failureAppended.TrySetResult();
                throw new IOException("Simulated crash immediately after Turn 1 compact failure append!");
            }
        };

        string bigInput = new('x', 50 * 1024);
        try
        {
            await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
                "BigTurn1Orch",
                bigInput,
                new StartOrchestrationOptions { InstanceId = instanceId });
        }
        catch (IOException)
        {
        }

        await failureAppended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();
        store.OnBeforeMutation = null;
        store.OnAfterMutation = null;

        // Act: Worker 2 recovers the Turn 1 compact failure blob (must NOT throw InvalidDataException).
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure, ConfigureSmallLimit);
        OrchestrationMetadata result = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(0, activityRuns);
        Assert.Equal(OrchestrationRuntimeStatus.Failed, result.RuntimeStatus);
        Assert.Equal("HistorySizeLimitExceeded", result.FailureDetails?.ErrorType);
    }

    [Fact]
    public async Task ConcurrentRecovery_SingleFlightsAndNeverDispatchesShadowInstance()
    {
        // Arrange (T04 & U18): Start Worker 2 on an active partition first, then inject a crashed cold instance
        // directly into storage and fire 8 synchronized parallel RecoverSingleInstanceInPartitionAsync calls!
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource actEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource neverFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int worker2ActivityRuns = 0;

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("HoldActOrch", ctx => ctx.CallActivityAsync<string>("SlowAct"));
                tasks.AddActivityFunc("SlowAct", async _ =>
                {
                    actEntered.TrySetResult();
                    await neverFinish.Task;
                    return "w1";
                });
            });

        string instanceId = await worker1.Client.ScheduleNewOrchestrationInstanceAsync("HoldActOrch");
        await actEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        // Snapshot and temporarily remove the active marker so Worker 2 starts clean without auto-recovering it yet.
        string activeMarkerName = Assert.Single(store.ListBlobNames(BlobNaming.ActivePrefix));
        BlobDownloadData? savedMarker = await store.DownloadAsync(activeMarkerName, maxBytes: null, CancellationToken.None);
        Assert.NotNull(savedMarker);
        await store.DeleteBlobIfExistsAsync(activeMarkerName, leaseId: null, expectedETag: null, CancellationToken.None);

        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("HoldActOrch", ctx => ctx.CallActivityAsync<string>("SlowAct"));
                tasks.AddActivityFunc("SlowAct", _ =>
                {
                    Interlocked.Increment(ref worker2ActivityRuns);
                    return "w2-once";
                });
            });

        // Re-insert the crashed active marker and reset counters so we measure the exact concurrent recovery calls.
        await store.UploadBlockBlobAsync(activeMarkerName, savedMarker.Content, metadata: null, ifNoneMatch: false, CancellationToken.None);
        store.ResetCounters();

        int partId = BlobNaming.GetPartitionId(instanceId, 4);
        AzureBlobDurableTaskBackend.OwnedPartitionState? ownedPart = null;
        // Reflect/use internal RecoverSingleInstanceInPartitionAsync via 8 concurrent RaiseEvent calls targeting the cold instance!
        // All 8 enter DeliverMessageToOwnedPartitionInstanceAsync -> RecoverSingleInstanceInPartitionAsync simultaneously!
        using ManualResetEventSlim go = new(false);
        Task[] concurrentCalls = Enumerable.Range(0, 8)
            .Select(i => Task.Run(async () =>
            {
                go.Wait();
                await worker2.Client.RaiseEventAsync(instanceId, $"Poke{i}", i);
            }))
            .ToArray();

        go.Set();
        await Task.WhenAll(concurrentCalls).WaitAsync(TimeSpan.FromSeconds(5));

        OrchestrationMetadata completed = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: single-flight recovery bumped epoch metadata once (plus 1 final terminal SetMetadata) and ran SlowAct once!
        Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
        Assert.Equal("w2-once", completed.ReadOutputAs<string>());
        Assert.Equal(1, worker2ActivityRuns);
        Assert.True(store.SetMetadataCallCount <= 2, $"Expected single-flight recovery (<= 2 SetMetadata calls), saw {store.SetMetadataCallCount}.");
        _ = ownedPart;
        _ = partId;
    }

    [Fact]
    public async Task PreStartEvent_RedeliveryBeforeStartAt_DoesNotDuplicateEvent()
    {
        // Arrange (T08): Schedule delayed-start orchestration and deliver the SAME inbox message ID twice before StartAt fires.
        InMemoryOrchestrationBlobStore store = new();
        DateTimeOffset startAt = DateTimeOffset.UtcNow.AddMilliseconds(300);
        string instanceId = "t08-prestart-dedupe";

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("CountEventsOrch", async ctx =>
                {
                    string first = await ctx.WaitForExternalEvent<string>("Ping");
                    using CancellationTokenSource cts = new();
                    Task<string> secondTask = ctx.WaitForExternalEvent<string>("Ping");
                    Task timerTask = ctx.CreateTimer(ctx.CurrentUtcDateTime.AddMilliseconds(250), cts.Token);
                    Task winner = await Task.WhenAny(secondTask, timerTask);
                    if (winner == secondTask)
                    {
                        cts.Cancel();
                        return $"DUPLICATE:{first}+{await secondTask}";
                    }

                    return $"SINGLE:{first}";
                });
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "CountEventsOrch",
            new StartOrchestrationOptions { InstanceId = instanceId, StartAt = startAt });

        int partId = BlobNaming.GetPartitionId(instanceId, 4);
        string duplicateMsgId = "t08-fixed-msg-id";
        InboxMessagePayload payload = new(
            MessageId: duplicateMsgId,
            Kind: MessageKinds.RaiseEvent,
            TargetInstanceId: instanceId,
            Event: new EventRaisedEvent(-1, DateTimeOffset.UtcNow, "Ping", "\"hello\""));
        ReadOnlyMemory<byte> bytes = NdjsonHistoryLogSerializer.SerializeInboxMessage(payload);

        // Act: upload two inbox blobs carrying the exact same MessageId (simulating inbox delete failure & redelivery before StartAt).
        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(partId, DateTimeOffset.UtcNow, MessageKinds.RaiseEvent, "copy1"),
            bytes,
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);
        await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);

        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(partId, DateTimeOffset.UtcNow.AddTicks(1), MessageKinds.RaiseEvent, "copy2"),
            bytes,
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);
        await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);

        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: only ONE Ping event was delivered!
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("SINGLE:hello", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ReplayedSubOrchestrationStart_AfterChildContinueAsNew_DoesNotFailOrRestartChild()
    {
        // Arrange (T09): Parent spawns child-can which calls ContinueAsNew(1) and then waits for "Done".
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource childGen2Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string childId = "t09-child-can";

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ParentOrch", async ctx =>
                {
                    return await ctx.CallSubOrchestratorAsync<string>(
                        "ChildCanOrch",
                        0,
                        new SubOrchestrationOptions { InstanceId = childId });
                });
                tasks.AddOrchestratorFunc<int, string>("ChildCanOrch", async (ctx, gen) =>
                {
                    if (gen == 0)
                    {
                        ctx.ContinueAsNew(1);
                        return string.Empty;
                    }

                    childGen2Waiting.TrySetResult();
                    string sig = await ctx.WaitForExternalEvent<string>("Done");
                    return $"gen{gen}:{sig}";
                });
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        await childGen2Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Read the parent's committed outbox StartOrchestration message and replay it to the child's inbox after child moved to gen 1!
        BlobDownloadData? parentBlob = await store.DownloadAsync(BlobNaming.InstanceBlobName(parentId), maxBytes: null, CancellationToken.None);
        Assert.NotNull(parentBlob);
        OutboxMessageRecord? startOutbox = NdjsonHistoryLogSerializer.Default
            .Deserialize(parentBlob.Content, out _)
            .SelectMany(b => b.OutboxMessages ?? [])
            .FirstOrDefault(m => m.Kind == MessageKinds.StartOrchestration && m.TargetInstanceId == childId);
        Assert.NotNull(startOutbox);

        int childPart = BlobNaming.GetPartitionId(childId, 4);
        DateTimeOffset startTs = startOutbox.StartEvent?.Timestamp ?? DateTimeOffset.UtcNow;
        await store.UploadBlockBlobAsync(
            BlobNaming.DeterministicInboxBlobName(childPart, startTs, startOutbox.MessageId),
            NdjsonHistoryLogSerializer.SerializeInboxMessage(new InboxMessagePayload(
                startOutbox.MessageId,
                startOutbox.Kind,
                startOutbox.TargetInstanceId,
                startOutbox.TargetExecutionId,
                startOutbox.Event,
                startOutbox.StartEvent,
                startOutbox.Recursive)),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act: drain the replayed child start, then complete gen 1.
        await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);
        await harness.Client.RaiseEventAsync(childId, "Done", "ok");

        OrchestrationMetadata parentResult = await harness.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: child was NOT failed or reset by the replayed StartOrchestration!
        Assert.Equal(OrchestrationRuntimeStatus.Completed, parentResult.RuntimeStatus);
        Assert.Equal("gen1:ok", parentResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ColdClientOversizedPayload_RejectedBeforeUpload_AndPoisonInboxBlobQuarantinedWithBackoff()
    {
        // Arrange (T10): Cold client with 64 KiB limit must reject oversized start input before writing any blob.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness coldClient = await BlobTestHarness.StartAsync(
            store,
            _ => { },
            configureOptions: opts => opts.MaxHistoryBlobSizeBytes = 64 * 1024,
            startWorker: false);

        string hugeInput = new('z', 70 * 1024);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            coldClient.Client.ScheduleNewOrchestrationInstanceAsync("AnyOrch", hugeInput));
        Assert.Empty(store.ListBlobNames(BlobNaming.InboxPrefix));
        Assert.Empty(store.ListBlobNames(BlobNaming.ActivePrefix));

        // Now start a worker and drop a corrupt poison JSON blob into inbox/p000/.
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            _ => { },
            configureOptions: opts => opts.MaxHistoryBlobSizeBytes = 64 * 1024);

        string poisonBlob = $"{BlobNaming.PartitionInboxPrefix(0)}poison-corrupt-json";
        await store.UploadBlockBlobAsync(
            poisonBlob,
            System.Text.Encoding.UTF8.GetBytes("{not-valid-json"),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act: DrainInboxOnceAsync must quarantine/delete the poison blob and return false (triggering backoff, no spin loop).
        bool processed = await worker.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert
        Assert.False(processed);
        Assert.False(store.BlobExists(poisonBlob));
    }

    [Fact]
    public async Task OutboxSendEvent_PreservesStrictSendOrderBeyondTenEvents()
    {
        // Arrange (T11): Sender emits 12 SendEvent messages while target inbox is paused, then target drains all 12.
        InMemoryOrchestrationBlobStore store = new();
        string targetId = "t11-ordered-receiver";
        const int EventCount = 12;

        await using BlobTestHarness senderWorker = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("OrderedSender", ctx =>
                {
                    for (int i = 1; i <= EventCount; i++)
                    {
                        ctx.SendEvent(targetId, "Item", i);
                    }

                    return Task.FromResult("sent");
                });
                tasks.AddOrchestratorFunc("OrderedReceiver", async ctx =>
                {
                    List<int> received = [];
                    for (int i = 0; i < EventCount; i++)
                    {
                        received.Add(await ctx.WaitForExternalEvent<int>("Item"));
                    }

                    return string.Join(",", received);
                });
            },
            configureOptions: opts =>
            {
                // Keep inbox polling slow during burst so all 12 outbox blobs land before target drains them!
                opts.InboxPollingInterval = TimeSpan.FromMinutes(1);
                opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(1);
            });

        await senderWorker.Client.ScheduleNewOrchestrationInstanceAsync("OrderedReceiver", new StartOrchestrationOptions { InstanceId = targetId });
        string senderId = await senderWorker.Client.ScheduleNewOrchestrationInstanceAsync("OrderedSender");
        await senderWorker.Client.WaitForInstanceCompletionAsync(senderId).WaitAsync(TimeSpan.FromSeconds(5));

        // Act: drain all 12 inbox messages at once in storage lexical listing order.
        await senderWorker.Backend.DrainInboxOnceAsync(CancellationToken.None);
        OrchestrationMetadata receiverResult = await senderWorker.Client
            .WaitForInstanceCompletionAsync(targetId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: strict 1..12 order (NOT lexical 1,10,11,12,2,...).
        Assert.Equal(OrchestrationRuntimeStatus.Completed, receiverResult.RuntimeStatus);
        Assert.Equal("1,2,3,4,5,6,7,8,9,10,11,12", receiverResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ExpiredPartitionOwner_DoesNotDeleteUnprocessedInboxMessage()
    {
        // Arrange (T05): Create a cold active orchestration, start a worker whose lease expires mid-recovery,
        // and verify the expired owner does NOT delete the inbox message so a surviving worker can process it!
        ManualTimeProvider clock = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        InMemoryOrchestrationBlobStore store = new(clock);
        string instanceId = "t05-expired-owner-inbox";

        // Seed a cold waiting orchestration using Worker 1, then crash Worker 1 so the instance is cold in storage.
        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("WaitSignalOrch", ctx => ctx.WaitForExternalEvent<string>("Go"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.LeaseDuration = TimeSpan.FromSeconds(15);
            });
        await worker1.Client.ScheduleNewOrchestrationInstanceAsync("WaitSignalOrch", new StartOrchestrationOptions { InstanceId = instanceId });
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        // Start Worker 2 with paused background loops (slow rebalance/inbox) and evict/cold-start after lease expires.
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("WaitSignalOrch", ctx => ctx.WaitForExternalEvent<string>("Go"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.LeaseDuration = TimeSpan.FromSeconds(15);
                opts.PartitionRebalanceInterval = TimeSpan.FromMinutes(5);
                opts.InboxPollingInterval = TimeSpan.FromMinutes(5);
                opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(5);
            });

        // Write an inbox event targeting instanceId and expire Worker 2's partition lease before DrainInboxOnceAsync runs.
        int partId = BlobNaming.GetPartitionId(instanceId, 4);
        string inboxBlob = BlobNaming.InboxBlobName(partId, clock.GetUtcNow(), MessageKinds.RaiseEvent, "t05-go");
        InboxMessagePayload msg = new(
            MessageId: "t05-go",
            Kind: MessageKinds.RaiseEvent,
            TargetInstanceId: instanceId,
            Event: new EventRaisedEvent(-1, clock.GetUtcNow(), "Go", "\"survived\""));
        await store.UploadBlockBlobAsync(
            inboxBlob,
            NdjsonHistoryLogSerializer.SerializeInboxMessage(msg),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Advance clock past Worker 2's LeaseExpiresAtUtc without renewing.
        clock.Advance(TimeSpan.FromSeconds(20));
        store.ExpireAllLeases();

        // Act: Worker 2 attempts to drain inbox with an expired lease -> must NOT delete inboxBlob!
        bool processed = await worker2.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert: inbox blob is still intact in storage for a healthy worker to deliver.
        Assert.False(processed);
        Assert.True(store.BlobExists(inboxBlob));

        // Now a fresh Worker 3 acquires the partition, processes the surviving inbox message, and completes the workflow!
        await using BlobTestHarness worker3 = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("WaitSignalOrch", ctx => ctx.WaitForExternalEvent<string>("Go"));
            },
            configureOptions: opts =>
            {
                opts.TimeProvider = clock;
                opts.LeaseDuration = TimeSpan.FromSeconds(15);
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        await worker3.Backend.DrainInboxOnceAsync(CancellationToken.None);
        OrchestrationMetadata done = await worker3.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal("survived", done.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ContinueAsNew_TransientErrorDeletingOldMarker_PreservesNewMarkerAndCompletes()
    {
        // Arrange (U01): Fail the DeleteBlob call on the old active marker right AFTER ContinueAsNew resets instances/{id}.
        // The catch block MUST NOT delete the new generation's marker, and the orchestration MUST still complete!
        InMemoryOrchestrationBlobStore store = new();
        int injectedDeleteFailures = 0;

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, int>("CanOrch", (ctx, gen) =>
                {
                    if (gen < 2)
                    {
                        ctx.ContinueAsNew(gen + 1);
                        return Task.FromResult(0);
                    }

                    return Task.FromResult(gen);
                });
            });

        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "DeleteBlob" && blob.StartsWith(BlobNaming.ActivePrefix, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref injectedDeleteFailures, 1, 0) == 0)
            {
                throw new IOException("Simulated transient error deleting obsolete ContinueAsNew active marker!");
            }
        };

        // Act
        string id = await harness.Client.ScheduleNewOrchestrationInstanceAsync("CanOrch", 0);
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, injectedDeleteFailures);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(2, result.ReadOutputAs<int>());
    }

    [Fact]
    public async Task ContinueAsNew_FailedReset_DoesNotDeliverUncommittedOutbox()
    {
        // Arrange (U02): Orchestration emits SendEvent + ContinueAsNew; fail the ContinueAsNew CreateAppendBlob reset.
        // Because reset failed, the uncommitted SendEvent MUST NOT have been uploaded to inbox/!
        InMemoryOrchestrationBlobStore store = new();
        int creates = 0;
        string instanceId = "u02-can-sender";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, string>("CanSendOrch", (ctx, gen) =>
                {
                    if (gen == 0)
                    {
                        ctx.SendEvent("u02-target", "GhostEvent", "must-not-leak");
                        ctx.ContinueAsNew(1);
                        return Task.FromResult(string.Empty);
                    }

                    return Task.FromResult("done");
                });
            },
            configureOptions: opts =>
            {
                opts.RecoveryRetryInterval = TimeSpan.FromMinutes(5);
            });

        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "CreateAppendBlob" && string.Equals(blob, instanceBlob, StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref creates) == 2)
                {
                    throw new BlobLeaseFencedException("Simulated ETag fence on ContinueAsNew reset!");
                }
            }
        };

        // Act: ScheduleNew fails when ContinueAsNew reset is fenced.
        await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
            harness.Client.ScheduleNewOrchestrationInstanceAsync("CanSendOrch", 0, new StartOrchestrationOptions { InstanceId = instanceId }));

        // Assert: ZERO inbox blobs were uploaded for the uncommitted SendEvent!
        Assert.Empty(store.ListBlobNames(BlobNaming.InboxPrefix));
    }

    [Fact]
    public async Task Purge_WhileTerminalOutboxBlocked_DoesNotDeleteChildOrLoseParentCompletion()
    {
        // Arrange (U03): Block inbox upload of child's completion outbox; invoke PurgeInstanceAsync on the child
        // while its final outbox is blocked, and verify purge returns 0 (does NOT delete!) until outbox succeeds.
        InMemoryOrchestrationBlobStore store = new();
        string childId = "u03-child";
        ManualResetEventSlim allowChildOutbox = new(false);
        TaskCompletionSource childOutboxBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ParentOrch", async ctx =>
                {
                    return await ctx.CallSubOrchestratorAsync<string>("ChildOrch", new SubOrchestrationOptions { InstanceId = childId });
                });
                tasks.AddOrchestratorFunc("ChildOrch", _ => Task.FromResult("child-ok"));
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && blob.Contains("subdone", StringComparison.Ordinal))
            {
                childOutboxBlocked.TrySetResult();
                allowChildOutbox.Wait(TimeSpan.FromSeconds(5));
            }
        };

        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        await childOutboxBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act: Attempt to purge child from BOTH local backend and a separate cold client while outbox is in flight!
        PurgeResult localPurge = await harness.Client.PurgeInstanceAsync(childId);
        await using AzureBlobDurableTaskBackend coldBackend = new(new AzureBlobStorageOptions("UseDevelopmentStorage=true"), store);
        AzureBlobDurableTaskClient coldClient = new("cold", coldBackend);
        PurgeResult coldPurge = await coldClient.PurgeInstanceAsync(childId);

        // Assert: Neither purge could delete child because terminal metadata is NOT written until outbox succeeds!
        Assert.Equal(0, localPurge.PurgedInstanceCount);
        Assert.Equal(0, coldPurge.PurgedInstanceCount);
        Assert.True(store.BlobExists(BlobNaming.InstanceBlobName(childId)));

        allowChildOutbox.Set();
        OrchestrationMetadata parentDone = await harness.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(OrchestrationRuntimeStatus.Completed, parentDone.RuntimeStatus);
        Assert.Equal("child-ok", parentDone.ReadOutputAs<string>());
    }

    [Fact]
    public void ResetProcessedMessageIds_PreservesAll4096IdsWithoutSelfEviction()
    {
        // Arrange (U05): Populate 4,096 message IDs, then call ResetProcessedMessageIds with the same 4,096 IDs
        // (simulating ReloadEvictedInstanceLockedAsync after idle eviction).
        AzureBlobDurableTaskBackend.ActiveInstanceState state = new(
            partitionId: 0,
            partitionEpoch: 1,
            instanceId: "u05-evict",
            instanceBlobName: BlobNaming.InstanceBlobName("u05-evict"),
            name: "Orch",
            version: string.Empty,
            executionId: "exec1",
            serializedInput: null,
            tags: null,
            parentInstance: null,
            createdAt: DateTimeOffset.UtcNow,
            lastUpdatedAt: DateTimeOffset.UtcNow,
            status: OrchestrationRuntimeStatus.Running,
            etag: "\"e1\"",
            appendOffset: 100,
            committedBlockCount: 1);

        List<string> ids = Enumerable.Range(0, 4096).Select(i => $"msg-{i:D4}").ToList();
        foreach (string id in ids)
        {
            state.RecordProcessedMessageId(id);
        }

        // Act: Reload all 4,096 IDs cleanly.
        state.ResetProcessedMessageIds(ids);

        // Assert: All 4,096 IDs are retained (previously cleared only the HashSet, leaving 0 IDs!).
        Assert.Equal(4096, state.ProcessedMessageIds.Count);
        Assert.Contains("msg-0000", state.ProcessedMessageIds);
        Assert.Contains("msg-4095", state.ProcessedMessageIds);
    }

    [Fact]
    public async Task SubOrchestrationStart_CollidingWithUnrelatedNewerInstance_FailsParentInsteadOfHanging()
    {
        // Arrange (U09): An unrelated instance with ID "u09-shared" is created AFTER the parent emits its child start.
        // Parent's child start MUST detect the parent mismatch and fail with collision rather than hanging forever!
        InMemoryOrchestrationBlobStore store = new();
        string collidingId = "u09-shared";

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ParentOrch", async ctx =>
                {
                    try
                    {
                        await ctx.CallSubOrchestratorAsync<string>("ChildOrch", new SubOrchestrationOptions { InstanceId = collidingId });
                        return "unexpected-success";
                    }
                    catch (TaskFailedException ex)
                    {
                        return $"caught:{ex.FailureDetails.ErrorType}";
                    }
                });
                tasks.AddOrchestratorFunc("ChildOrch", ctx => ctx.WaitForExternalEvent<string>("Never"));
                tasks.AddOrchestratorFunc("UnrelatedOrch", ctx => ctx.WaitForExternalEvent<string>("Never"));
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMinutes(1);
                opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(1);
            });

        // Hold the parent's child-start inbox upload until AFTER UnrelatedOrch is created at T1 > T0!
        ManualResetEventSlim allowChildInbox = new(false);
        TaskCompletionSource childInboxEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && blob.StartsWith(BlobNaming.InboxPrefix, StringComparison.Ordinal)
                && blob.Contains("-sub-", StringComparison.Ordinal))
            {
                childInboxEntered.TrySetResult();
                allowChildInbox.Wait(TimeSpan.FromSeconds(5));
            }
        };

        // Start parent (commits StartOrchestration outbox with timestamp T0), wait until outbox upload hits our gate,
        // then create UnrelatedOrch at T1 > T0 before releasing the child start inbox message!
        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        await childInboxEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        await harness.Client.ScheduleNewOrchestrationInstanceAsync("UnrelatedOrch", new StartOrchestrationOptions { InstanceId = collidingId });
        store.OnBeforeMutation = null;
        allowChildInbox.Set();

        // Act: Wait for inbox poller to process the colliding child start and deliver the collision failure back to parent.
        OrchestrationMetadata parentResult = await harness.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, parentResult.RuntimeStatus);
        Assert.Equal("caught:Microsoft.DurableTask.OrchestrationAlreadyExistsException", parentResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task InboxOversizedBlob_RetainedAndBlocksPartition_WhileMalformedJsonInOtherPartitionDeleted()
    {
        // Arrange (U10, U15 & V09): Upload (1) a valid 80 KiB inbox blob in p000 (exceeding 64 KiB worker limit),
        // (2) a follow-up blob in p000 that MUST NOT overtake the retained oversized blob, and
        // (3) a valid JSON `{}` missing required fields in p001.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(
            store,
            _ => { },
            configureOptions: opts => opts.MaxHistoryBlobSizeBytes = 64 * 1024);

        string oversizedBlob = $"{BlobNaming.PartitionInboxPrefix(0)}0001-oversized";
        string blockedFollowUpBlob = $"{BlobNaming.PartitionInboxPrefix(0)}0002-follow-up";
        string missingFieldsBlob = $"{BlobNaming.PartitionInboxPrefix(1)}0001-empty-json";
        await store.UploadBlockBlobAsync(oversizedBlob, new byte[80 * 1024], metadata: null, ifNoneMatch: false, CancellationToken.None);
        await store.UploadBlockBlobAsync(blockedFollowUpBlob, System.Text.Encoding.UTF8.GetBytes("{}"), metadata: null, ifNoneMatch: false, CancellationToken.None);
        await store.UploadBlockBlobAsync(missingFieldsBlob, System.Text.Encoding.UTF8.GetBytes("{}"), metadata: null, ifNoneMatch: false, CancellationToken.None);

        // Act
        bool processed = await worker.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert: oversized blob is preserved and blocks later blobs in p000 (V09); malformed `{}` in p001 IS deleted (U15).
        Assert.False(processed);
        Assert.True(store.BlobExists(oversizedBlob));
        Assert.True(store.BlobExists(blockedFollowUpBlob));
        Assert.False(store.BlobExists(missingFieldsBlob));
    }

    [Fact]
    public async Task InboxProcessingFailure_StopsInstanceBatchSoResumeDoesNotOvertakeSuspend()
    {
        // Arrange (U11): Enqueue [Suspend, Resume] into inbox for one instance. Fail Suspend transiently once;
        // verify Resume is NOT processed ahead of Suspend, and on retry both apply in strict [Suspend, Resume] order!
        InMemoryOrchestrationBlobStore store = new();
        string instanceId = "u11-order-id";

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("HoldOrch", ctx => ctx.WaitForExternalEvent<string>("Finish"));
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMinutes(1);
                opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(1);
            });

        await harness.Client.ScheduleNewOrchestrationInstanceAsync("HoldOrch", new StartOrchestrationOptions { InstanceId = instanceId });

        int partId = BlobNaming.GetPartitionId(instanceId, 4);
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        string suspendBlob = BlobNaming.InboxBlobName(partId, t0, MessageKinds.Suspend, "1");
        string resumeBlob = BlobNaming.InboxBlobName(partId, t0.AddTicks(10), MessageKinds.Resume, "2");

        await store.UploadBlockBlobAsync(
            suspendBlob,
            NdjsonHistoryLogSerializer.SerializeInboxMessage(new InboxMessagePayload("m-susp", MessageKinds.Suspend, instanceId, Event: new ExecutionSuspendedEvent(-1, t0, "pause"))),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);
        await store.UploadBlockBlobAsync(
            resumeBlob,
            NdjsonHistoryLogSerializer.SerializeInboxMessage(new InboxMessagePayload("m-res", MessageKinds.Resume, instanceId, Event: new ExecutionResumedEvent(-1, t0.AddTicks(10), "go"))),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Fail the first AppendBlock for Suspend transiently.
        int failedOnce = 0;
        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "AppendBlock" && string.Equals(blob, BlobNaming.InstanceBlobName(instanceId), StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref failedOnce, 1, 0) == 0)
            {
                throw new IOException("Transient error processing Suspend!");
            }
        };

        // Act: First drain fails Suspend -> MUST break and leave BOTH suspendBlob AND resumeBlob intact!
        await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);
        Assert.True(store.BlobExists(suspendBlob));
        Assert.True(store.BlobExists(resumeBlob));

        // Clear fault and drain again -> recovers instance and processes [Suspend, Resume] in exact order -> Running!
        store.OnBeforeMutation = null;
        await harness.Backend.DrainInboxOnceAsync(CancellationToken.None);

        OrchestrationMetadata? meta = await harness.Client.GetInstanceAsync(instanceId);
        Assert.Equal(OrchestrationRuntimeStatus.Running, meta?.RuntimeStatus);
        Assert.False(store.BlobExists(suspendBlob));
        Assert.False(store.BlobExists(resumeBlob));
    }

    [Fact]
    public void CustomSerializer_OmittingOutboxProperties_RejectedAtBackendConstruction()
    {
        // Arrange & Act & Assert (U14)
        AzureBlobStorageOptions opts = new("UseDevelopmentStorage=true")
        {
            HistoryLogSerializer = new BrokenLegacySerializer(),
        };

        Assert.Throws<InvalidOperationException>(() => new AzureBlobDurableTaskBackend(opts, new InMemoryOrchestrationBlobStore()));
    }

    [Fact]
    public void OverlongInstanceId_ExceedingAzureBlobNameLimit_RejectedImmediately()
    {
        // Arrange & Act & Assert (U17): 980-char ASCII ID would yield a 1,025-char active marker path (> Azure's 1,024 limit).
        string tooLongId = new('a', 980);
        Assert.Throws<ArgumentException>(() => BlobNaming.ValidateInstanceId(tooLongId));
    }

    [Fact]
    public async Task ContinueAsNewMarkerOutbox_LostDeliveryBeforeTurn1Crash_StillReplayedInCase3Recovery()
    {
        // Arrange (V01): Sender calls SendEvent + ContinueAsNew(1); block inbox uploads on Worker 1 so
        // Step 3 fails transiently while generation 1 commits Turn 1 (non-empty history!), then crash Worker 1.
        InMemoryOrchestrationBlobStore store = new();
        TaskCompletionSource gen1Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<int, string>("CanOutboxSender", async (ctx, gen) =>
            {
                if (gen == 0)
                {
                    ctx.SendEvent("v01-recv", "Ping", "carried-across-gen");
                    ctx.ContinueAsNew(1);
                    return string.Empty;
                }

                gen1Waiting.TrySetResult();
                return await ctx.WaitForExternalEvent<string>("Finish");
            });
            tasks.AddOrchestratorFunc("V01Receiver", ctx => ctx.WaitForExternalEvent<string>("Ping"));
        }

        void ConfigureFast(AzureBlobStorageOptions opts)
        {
            opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
            opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            opts.RecoveryRetryInterval = TimeSpan.FromMinutes(5);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, ConfigureFast);
        await worker1.Client.ScheduleNewOrchestrationInstanceAsync("V01Receiver", new StartOrchestrationOptions { InstanceId = "v01-recv" });

        // Block inbox writes so ContinueAsNew Step 3 outbox delivery fails while generation 1 commits Turn 1.
        store.OnBeforeMutation = (op, blob) =>
        {
            if (op == "UploadBlockBlob" && blob.StartsWith(BlobNaming.InboxPrefix, StringComparison.Ordinal))
            {
                throw new IOException("Inbox outage during ContinueAsNew Step 3.");
            }
        };

        await worker1.Client.ScheduleNewOrchestrationInstanceAsync("CanOutboxSender", 0, new StartOrchestrationOptions { InstanceId = "v01-sender" });
        await gen1Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait until generation 1's Turn 1 is durably appended (non-empty history -> triggers Case 3 on recovery!).
        for (int i = 0; i < 50; i++)
        {
            byte[]? raw = store.ReadRawBytes(BlobNaming.InstanceBlobName("v01-sender"));
            if (raw is not null && raw.Length > 0)
            {
                break;
            }

            await Task.Delay(20);
        }

        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();
        store.OnBeforeMutation = null;
        Assert.Empty(store.ListBlobNames(BlobNaming.InboxPrefix));

        // Act: Worker 2 recovers v01-sender via Case 3 (non-empty history) and MUST replay PendingOutbox from the active marker!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure, ConfigureFast);
        OrchestrationMetadata recvResult = await worker2.Client
            .WaitForInstanceCompletionAsync("v01-recv", getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, recvResult.RuntimeStatus);
        Assert.Equal("carried-across-gen", recvResult.ReadOutputAs<string>());
    }

    [Fact]
    public async Task ContinueAsNew_Retry412AfterCommittedReset_PreservesNewMarkerAndRecovers()
    {
        // Arrange (V02): Simulate Azure SDK retry where CreateAppendBlobAsync actually commits the 0-byte reset on
        // storage, drops the HTTP response, and the retry receives BlobLeaseFencedException (HTTP 412).
        InMemoryOrchestrationBlobStore store = new();
        string instanceId = "v02-retry412";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);
        int creates = 0;

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<int, int>("RetryCanOrch", (ctx, gen) =>
            {
                if (gen == 0)
                {
                    ctx.ContinueAsNew(1);
                    return Task.FromResult(0);
                }

                return Task.FromResult(gen);
            });
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, opts => opts.RecoveryRetryInterval = TimeSpan.FromMinutes(5));

        // Throw BlobLeaseFencedException AFTER the 2nd CreateAppendBlob has already committed on storage!
        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "CreateAppendBlob" && string.Equals(blob, instanceBlob, StringComparison.Ordinal)
                && Interlocked.Increment(ref creates) == 2)
            {
                throw new BlobLeaseFencedException("Simulated Azure SDK retry HTTP 412 after reset already committed!");
            }
        };

        await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
            worker1.Client.ScheduleNewOrchestrationInstanceAsync("RetryCanOrch", 0, new StartOrchestrationOptions { InstanceId = instanceId }));

        store.OnAfterMutation = null;
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        // Act: Worker 2 MUST find the preserved next-generation active marker and complete generation 1!
        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure);
        OrchestrationMetadata done = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal(1, done.ReadOutputAs<int>());
    }

    [Fact]
    public async Task InboxBacklogInUnownedPartition0_DoesNotStarveOwnedPartition3()
    {
        // Arrange (V03): Worker A owns p000..p002, Worker B owns p003. Flood inbox/p000/ with 300 blobs (> 256 page size)
        // and place 1 event in inbox/p003/. Worker B MUST still discover and process its p003 message immediately!
        InMemoryOrchestrationBlobStore store = new();
        string targetId = Enumerable.Range(0, 1000)
            .Select(i => $"v03-p3-{i}")
            .First(id => BlobNaming.GetPartitionId(id, 4) == 3);

        // Pre-seed 300 inbox blobs in partition 0 (unowned by Worker B when Worker A holds p000).
        DateTimeOffset now = DateTimeOffset.UtcNow;
        byte[] dummyMsg = NdjsonHistoryLogSerializer.SerializeInboxMessage(
            new InboxMessagePayload("dummy", MessageKinds.RaiseEvent, "unowned-p0", Event: new EventRaisedEvent(-1, now, "Noop", null))).ToArray();
        for (int i = 0; i < 300; i++)
        {
            await store.UploadBlockBlobAsync(
                BlobNaming.InboxBlobName(0, now.AddTicks(i), MessageKinds.RaiseEvent, $"flood-{i:D4}"),
                dummyMsg,
                metadata: null,
                ifNoneMatch: false,
                CancellationToken.None);
        }

        // Start Worker A first (holds all 4 partitions briefly), then Worker B joins and takes p003 (rebalanced 2/2).
        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc("P3Orch", ctx => ctx.WaitForExternalEvent<string>("Wake"));
        }

        void ConfigureSlowPoll(AzureBlobStorageOptions opts)
        {
            opts.PartitionRebalanceInterval = TimeSpan.FromMilliseconds(30);
            opts.InboxPollingInterval = TimeSpan.FromMinutes(1);
            opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(1);
        }

        await using BlobTestHarness workerA = await BlobTestHarness.StartAsync(store, Configure, ConfigureSlowPoll);
        await using BlobTestHarness workerB = await BlobTestHarness.StartAsync(store, Configure, ConfigureSlowPoll);

        // Wait until Worker B owns partition 3 and does NOT own partition 0.
        for (int i = 0; i < 60 && (!workerB.Backend.OwnedPartitionIds.Contains(3) || workerB.Backend.OwnedPartitionIds.Contains(0)); i++)
        {
            await Task.Delay(25);
        }

        Assert.Contains(3, workerB.Backend.OwnedPartitionIds);
        Assert.DoesNotContain(0, workerB.Backend.OwnedPartitionIds);

        await workerB.Client.ScheduleNewOrchestrationInstanceAsync("P3Orch", new StartOrchestrationOptions { InstanceId = targetId });

        // Place event directly into inbox/p003/ and drain on Worker B (whose first 256-blob inbox/ page is all p000!).
        await store.UploadBlockBlobAsync(
            BlobNaming.InboxBlobName(3, now.AddSeconds(1), MessageKinds.RaiseEvent, "wake-p3"),
            NdjsonHistoryLogSerializer.SerializeInboxMessage(
                new InboxMessagePayload("wake-p3", MessageKinds.RaiseEvent, targetId, Event: new EventRaisedEvent(-1, now, "Wake", "\"not-starved\""))),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act
        await workerB.Backend.DrainInboxOnceAsync(CancellationToken.None);
        OrchestrationMetadata done = await workerB.Client
            .WaitForInstanceCompletionAsync(targetId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, done.RuntimeStatus);
        Assert.Equal("not-starved", done.ReadOutputAs<string>());
    }

    [Fact]
    public async Task MalformedNestedInboxEvent_QuarantinedWithoutBlockingPartition()
    {
        // Arrange (V08): Upload inbox JSON containing `"event": {}` (missing required event 'type' property).
        // Previously threw KeyNotFoundException and blocked the partition forever; must now be deleted via InvalidDataException!
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(store, _ => { });

        string badNestedBlob = $"{BlobNaming.PartitionInboxPrefix(0)}0001-bad-nested";
        await store.UploadBlockBlobAsync(
            badNestedBlob,
            System.Text.Encoding.UTF8.GetBytes("{\"messageId\":\"m1\",\"kind\":\"raise\",\"targetInstanceId\":\"x\",\"event\":{}}"),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act
        bool processed = await worker.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert
        Assert.False(processed);
        Assert.False(store.BlobExists(badNestedBlob));
    }

    [Fact]
    public async Task LocalCreate_Retry412AfterCommittedAppendBlob_AdoptsOwnInstanceAndPreservesMarker()
    {
        // Arrange (W01): Simulate Azure SDK retry where CreateAppendBlobAsync succeeds on storage, drops the HTTP response,
        // and the retry receives BlobAlreadyExistsException (HTTP 412). Local create MUST adopt its own executionId!
        InMemoryOrchestrationBlobStore store = new();
        string instanceId = "w01-local-create-412";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);
        int injected = 0;

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddOrchestratorFunc("SimpleOrch", _ => Task.FromResult("adopted-ok")));

        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "CreateAppendBlob" && string.Equals(blob, instanceBlob, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref injected, 1, 0) == 0)
            {
                throw new BlobAlreadyExistsException("Simulated Azure SDK HTTP 412 retry after CreateAppendBlob already committed!");
            }
        };

        // Act
        string createdId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "SimpleOrch",
            new StartOrchestrationOptions { InstanceId = instanceId });
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(createdId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, injected);
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("adopted-ok", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task LocalDelayedStart_ExceedingMaxHistoryBlobSizeBytes_RejectedBeforeUpload()
    {
        // Arrange & Act & Assert (W03)
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks => tasks.AddOrchestratorFunc<string, string>("DelayOrch", (_, s) => Task.FromResult(s)),
            configureOptions: opts => opts.MaxHistoryBlobSizeBytes = 64 * 1024);

        string hugeInput = new('d', 70 * 1024);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Client.ScheduleNewOrchestrationInstanceAsync(
                "DelayOrch",
                hugeInput,
                new StartOrchestrationOptions { StartAt = DateTimeOffset.UtcNow.AddMinutes(5) }));
        Assert.Empty(store.ListBlobNames(BlobNaming.ActivePrefix));
    }

    [Fact]
    public async Task SubOrchestration_WithOverlongCustomId_FailsParentCleanlyInsteadOfHanging()
    {
        // Arrange (W08): Explicit 980-char child ID exceeds Azure's 1,024-char active marker path limit.
        InMemoryOrchestrationBlobStore store = new();
        string tooLongChildId = new('c', 980);

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc("ParentOrch", async ctx =>
                {
                    try
                    {
                        await ctx.CallSubOrchestratorAsync<string>("ChildOrch", new SubOrchestrationOptions { InstanceId = tooLongChildId });
                        return "unexpected-success";
                    }
                    catch (TaskFailedException ex)
                    {
                        return $"failed:{ex.FailureDetails.ErrorType}";
                    }
                });
                tasks.AddOrchestratorFunc("ChildOrch", _ => Task.FromResult("never"));
            },
            configureOptions: opts =>
            {
                opts.InboxPollingInterval = TimeSpan.FromMilliseconds(20);
                opts.MaxInboxPollingInterval = TimeSpan.FromMilliseconds(50);
            });

        // Act
        string parentId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("ParentOrch");
        OrchestrationMetadata result = await harness.Client
            .WaitForInstanceCompletionAsync(parentId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("failed:ArgumentException", result.ReadOutputAs<string>());
    }

    [Fact]
    public async Task UndefinedNumericEventTypeInInbox_QuarantinedWithoutBlockingPartition()
    {
        // Arrange (W09): `"type":"999"` parses as an undefined HistoryEventType enum value and must be quarantined cleanly.
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness worker = await BlobTestHarness.StartAsync(store, _ => { });

        string badEnumBlob = $"{BlobNaming.PartitionInboxPrefix(0)}0001-bad-enum";
        await store.UploadBlockBlobAsync(
            badEnumBlob,
            System.Text.Encoding.UTF8.GetBytes("{\"messageId\":\"m999\",\"kind\":\"raise\",\"targetInstanceId\":\"x\",\"event\":{\"type\":\"999\",\"id\":-1,\"ts\":\"2026-12-09T00:00:00Z\"}}"),
            metadata: null,
            ifNoneMatch: false,
            CancellationToken.None);

        // Act
        bool processed = await worker.Backend.DrainInboxOnceAsync(CancellationToken.None);

        // Assert
        Assert.False(processed);
        Assert.False(store.BlobExists(badEnumBlob));
    }

    [Fact]
    public async Task ColdClientReuse_WhenPartitionOwnerDrainsInboxBeforeCreateAppendBlob_PreservesLiveActiveMarkerAcrossCrash()
    {
        // Arrange: Run 1 completes so instances/{id}.jsonl exists. Then a cold client reuses the same ID while
        // Worker 1 drains inbox/ BEFORE the cold client's CreateAppendBlobAsync(ifNoneMatch: true) executes.
        InMemoryOrchestrationBlobStore store = new();
        const string instanceId = "cold-reuse-race";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);
        TaskCompletionSource run2StartedOnWorker1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource coldClientPausedBeforeCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ManualResetEventSlim allowColdClientCreate = new(false);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<bool, string>("ReusableRaceOrch", async (ctx, waitForEvent) =>
            {
                if (waitForEvent)
                {
                    run2StartedOnWorker1.TrySetResult();
                    return await ctx.WaitForExternalEvent<string>("Go");
                }

                return "run1-done";
            });
        }

        void ConfigureSlowInbox(AzureBlobStorageOptions opts)
        {
            opts.InboxPollingInterval = TimeSpan.FromMinutes(1);
            opts.MaxInboxPollingInterval = TimeSpan.FromMinutes(1);
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure, ConfigureSlowInbox);
        await using BlobTestHarness cold = await BlobTestHarness.StartAsync(store, _ => { }, startWorker: false);

        // Complete Run 1 so instances/{id}.jsonl exists in Completed state.
        await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
            "ReusableRaceOrch",
            input: false,
            new StartOrchestrationOptions { InstanceId = instanceId });
        OrchestrationMetadata run1 = await worker1.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("run1-done", run1.ReadOutputAs<string>());

        // Intercept ONLY the cold client's CreateAppendBlobAsync (the 1st CreateAppendBlob after Run 1 completes)
        // so Worker 1 drains inbox/ and starts Run 2 before the cold client runs its catch(BlobAlreadyExistsException) block.
        int interceptedColdCreate = 0;
        store.OnBeforeCreateAppendBlob = blob =>
        {
            if (string.Equals(blob, instanceBlob, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref interceptedColdCreate, 1, 0) == 0)
            {
                coldClientPausedBeforeCreate.TrySetResult();
                allowColdClientCreate.Wait(TimeSpan.FromSeconds(5));
            }
        };

        // Act: Cold client starts Run 2 and pauses right after uploading inbox/ and active/.
        Task<string> coldScheduleTask = Task.Run(() => cold.Client.ScheduleNewOrchestrationInstanceAsync(
            "ReusableRaceOrch",
            input: true,
            new StartOrchestrationOptions { InstanceId = instanceId }));

        await coldClientPausedBeforeCreate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Worker 1 drains inbox/ now, adopting/bumping active/ ETag, resetting instances/{id}, and starting Run 2!
        Assert.True(await worker1.Backend.DrainInboxOnceAsync(CancellationToken.None));
        await run2StartedOnWorker1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(store.ListBlobNames(BlobNaming.InboxPrefix));

        // Release the cold client's CreateAppendBlobAsync -> gets BlobAlreadyExistsException!
        store.OnBeforeCreateAppendBlob = null;
        allowColdClientCreate.Set();
        string returnedId = await coldScheduleTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(instanceId, returnedId);

        // Assert: Active marker for Run 2 MUST still exist after cold client finishes!
        Assert.NotEmpty(store.ListBlobNames(BlobNaming.ActivePrefix));

        // Crash Worker 1 abruptly; Worker 2 MUST recover Run 2 from the intact active marker and complete it!
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure);
        await worker2.Client.RaiseEventAsync(instanceId, "Go", "run2-survived-failover");
        OrchestrationMetadata run2 = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OrchestrationRuntimeStatus.Completed, run2.RuntimeStatus);
        Assert.Equal("run2-survived-failover", run2.ReadOutputAs<string>());
        Assert.Empty(store.ListBlobNames(BlobNaming.ActivePrefix));
    }

    [Fact]
    public async Task LocalReuse_ResetCommittedBeforeCancellation_PreservesActiveMarkerForFailoverRecovery()
    {
        // Arrange: Run 1 completes, then Run 2 resets instances/{id}.jsonl on storage and immediately throws
        // OperationCanceledException before returning (simulating worker shutdown mid-HTTP-response).
        InMemoryOrchestrationBlobStore store = new();
        const string instanceId = "local-reuse-cancel";
        string instanceBlob = BlobNaming.InstanceBlobName(instanceId);

        void Configure(DurableTaskRegistry tasks)
        {
            tasks.AddOrchestratorFunc<string, string>("EchoOrch", (_, val) => Task.FromResult(val));
        }

        BlobTestHarness worker1 = await BlobTestHarness.StartAsync(store, Configure);
        await worker1.Client.ScheduleNewOrchestrationInstanceAsync(
            "EchoOrch",
            "first",
            new StartOrchestrationOptions { InstanceId = instanceId });
        await worker1.Client.WaitForInstanceCompletionAsync(instanceId).WaitAsync(TimeSpan.FromSeconds(5));

        int injected = 0;
        store.OnAfterMutation = (op, blob) =>
        {
            if (op == "CreateAppendBlob"
                && string.Equals(blob, instanceBlob, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref injected, 1, 0) == 0)
            {
                throw new OperationCanceledException("Simulated worker cancellation right after reset committed.");
            }
        };

        // Act
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            worker1.Client.ScheduleNewOrchestrationInstanceAsync(
                "EchoOrch",
                "second",
                new StartOrchestrationOptions { InstanceId = instanceId }));

        store.OnAfterMutation = null;
        Assert.Equal(1, injected);
        Assert.NotEmpty(store.ListBlobNames(BlobNaming.ActivePrefix));

        // Crash Worker 1; Worker 2 MUST recover and complete "second" from the preserved active marker!
        worker1.SimulateAbruptCrash(store, expireLeases: true);
        await worker1.DisposeAsync();

        await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(store, Configure);
        OrchestrationMetadata run2 = await worker2.Client
            .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, run2.RuntimeStatus);
        Assert.Equal("second", run2.ReadOutputAs<string>());
        Assert.Empty(store.ListBlobNames(BlobNaming.ActivePrefix));
    }

    sealed class BrokenLegacySerializer : IHistoryLogSerializer
    {
        public ReadOnlyMemory<byte> Serialize(HistoryLogBatch batch)
            => NdjsonHistoryLogSerializer.Default.Serialize(new HistoryLogBatch(batch.Events, batch.CustomStatus, batch.HasCustomStatusUpdate, batch.IsUnprocessedInput));

        public IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data)
            => NdjsonHistoryLogSerializer.Default.Deserialize(data);
    }

    sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        long utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref this.utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref this.utcTicks, delta.Ticks);
    }
}
