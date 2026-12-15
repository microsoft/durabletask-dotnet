// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.Worker;

namespace Microsoft.DurableTask.AzureBlobStorage.StressHarness;

/// <summary>
/// Defines and drives the weighted mix of orchestration scenarios that exercise every major
/// code path in <c>Microsoft.DurableTask.AzureBlobStorage</c>.
/// </summary>
internal sealed class StressWorkloads : IDisposable
{
    const int ReuseSlotCount = 8;
    internal const int EntityAccountCount = 8;
    internal const int EntityHotLogCount = 2;

    readonly StressOptions options;
    readonly WorkerPoolManager pool;
    readonly MetricsCollector metrics;
    readonly SemaphoreSlim[] reuseSlotLocks;
    readonly long[] reuseSlotGenerations;
    readonly long[] expectedHotLogTotals = new long[EntityHotLogCount];

    long iterationCounter;
    long entityCleanCounter;

    public long GetExpectedHotLogTotal(int bucket) => Volatile.Read(ref this.expectedHotLogTotals[bucket]);

    /// <summary>
    /// Initializes a new instance of the <see cref="StressWorkloads"/> class.
    /// </summary>
    public StressWorkloads(
        StressOptions options,
        WorkerPoolManager pool,
        MetricsCollector metrics)
    {
        this.options = options;
        this.pool = pool;
        this.metrics = metrics;
        this.reuseSlotLocks = new SemaphoreSlim[ReuseSlotCount];
        this.reuseSlotGenerations = new long[ReuseSlotCount];

        for (int i = 0; i < ReuseSlotCount; i++)
        {
            this.reuseSlotLocks[i] = new SemaphoreSlim(1, 1);
        }
    }

    /// <summary>
    /// Registers all stress orchestrators and activities on a worker's <see cref="DurableTaskRegistry"/>.
    /// </summary>
    public void RegisterTasks(DurableTaskRegistry tasks)
    {
        // Activities & Entities
        tasks.AddActivityFunc<string, string>("StepActivity", (_, input) => $"[{input}]");
        tasks.AddActivityFunc<int, int>("SquareActivity", (_, n) => n * n);
        tasks.AddEntity<StressAccountEntity>("StressAccount");
        tasks.AddEntity<StressCounterEntity>("StressCounter");
        tasks.AddEntity<StressScheduledEntity>("StressScheduled");
        tasks.AddEntity<StressHotLogEntity>("StressHotLog");
        tasks.AddEntity<StressEphemeralEntity>("StressEphemeral");

        // 1. Sequential chain: exercises Beskar pipelining and turn coalescing.
        tasks.AddOrchestratorFunc<string, string>("SequentialChain", async (ctx, seed) =>
        {
            string current = seed;
            for (int step = 0; step < 4; step++)
            {
                ctx.SetCustomStatus($"step-{step}");
                current = await ctx.CallActivityAsync<string>("StepActivity", $"{current}:{step}");
            }

            return current;
        });

        // 2. Fan-out / fan-in: exercises concurrent activity completions and larger history batches.
        tasks.AddOrchestratorFunc<int, int>("FanOutFanIn", async (ctx, count) =>
        {
            Task<int>[] work = new Task<int>[count];
            for (int i = 1; i <= count; i++)
            {
                work[i - 1] = ctx.CallActivityAsync<int>("SquareActivity", i);
            }

            int[] squared = await Task.WhenAll(work);
            int sum = 0;
            foreach (int value in squared)
            {
                sum += value;
            }

            return sum;
        });

        // 3. Sub-orchestration tree: exercises cross-partition durable outbox and inbox dedupe.
        tasks.AddOrchestratorFunc<int, int>("ChildSubOrchestration", async (ctx, seed) =>
        {
            int a = await ctx.CallActivityAsync<int>("SquareActivity", seed);
            int b = await ctx.CallActivityAsync<int>("SquareActivity", seed + 1);
            return a + b;
        });

        tasks.AddOrchestratorFunc<int, int>("SubOrchestrationTree", async (ctx, seed) =>
        {
            Task<int> child1 = ctx.CallSubOrchestratorAsync<int>("ChildSubOrchestration", seed);
            Task<int> child2 = ctx.CallSubOrchestratorAsync<int>("ChildSubOrchestration", seed + 2);
            int[] results = await Task.WhenAll(child1, child2);
            return results[0] + results[1];
        });

        // 4. Durable timer eviction: sleeps longer than IdleInstanceEvictionTimeout to prove history eviction + reload.
        tasks.AddOrchestratorFunc<TimerEvictionInput, string>("DurableTimerEviction", async (ctx, input) =>
        {
            string before = await ctx.CallActivityAsync<string>("StepActivity", $"pre-{input.Seed}");
            await ctx.CreateTimer(TimeSpan.FromMilliseconds(input.DelayMs), CancellationToken.None);
            string after = await ctx.CallActivityAsync<string>("StepActivity", $"post-{input.Seed}");
            return $"{before}+{after}";
        });

        // 5. External event workflow: exercises hot same-worker and cold inbox event routing.
        tasks.AddOrchestratorFunc<string, string>("ExternalEventWorkflow", async (ctx, token) =>
        {
            string approved = await ctx.WaitForExternalEvent<string>("Approve", TimeSpan.FromMinutes(2));
            return await ctx.CallActivityAsync<string>("StepActivity", $"{token}:{approved}");
        });

        // 6. ContinueAsNew loop: exercises atomic blob reset, active marker swap, and terminal-only expiresat.
        tasks.AddOrchestratorFunc<ContinueAsNewState, string>("ContinueAsNewLoop", async (ctx, state) =>
        {
            string stepResult = await ctx.CallActivityAsync<string>("StepActivity", $"g{state.Generation}");
            string nextTrace = string.IsNullOrEmpty(state.Trace) ? stepResult : $"{state.Trace}>{stepResult}";
            if (state.Generation + 1 < state.TargetGenerations)
            {
                ctx.ContinueAsNew(new ContinueAsNewState(state.Generation + 1, state.TargetGenerations, nextTrace));
                return string.Empty;
            }

            return nextTrace;
        });

        // 7a. Intentional failure: exercises Failed status and FailedTimeToLive per-status override.
        tasks.AddOrchestratorFunc<string, string>("IntentionalFailure", async (ctx, seed) =>
        {
            _ = await ctx.CallActivityAsync<string>("StepActivity", seed);
            throw new InvalidOperationException($"Intentional stress failure ({seed}).");
        });

        // 7b. Terminated workflow: exercises TerminateInstanceAsync and TerminatedTimeToLive.
        tasks.AddOrchestratorFunc<string, string>("TerminatedWorkflow", async (ctx, _) =>
        {
            return await ctx.WaitForExternalEvent<string>("NeverArrives", TimeSpan.FromMinutes(5));
        });

        // 8. Deterministic ID reuse: exercises ETag fencing (HTTP 412) against stale auto-purge items.
        tasks.AddOrchestratorFunc<ReuseInput, string>("ReusableWorkflow", async (ctx, input) =>
        {
            if (input.DelayMs > 0)
            {
                await ctx.CreateTimer(TimeSpan.FromMilliseconds(input.DelayMs), CancellationToken.None);
            }

            return $"reuse:{input.Token}";
        });

        // 9. Multi-entity locked transfer: exercises distributed LockEntitiesAsync, CallEntityAsync,
        //    Append Blob backlog spill under contention, and conservation of total balance across failover.
        tasks.AddOrchestratorFunc<EntityTransferInput, bool>("EntityAccountTransfer", async (ctx, input) =>
        {
            EntityInstanceId src = new("StressAccount", $"acc-{input.FromIndex}");
            EntityInstanceId dst = new("StressAccount", $"acc-{input.ToIndex}");
            await using (await ctx.Entities.LockEntitiesAsync(dst, src))
            {
                await ctx.Entities.CallEntityAsync<int>(src, "Add", -input.Amount);
                await ctx.Entities.CallEntityAsync<int>(dst, "Add", input.Amount);
                return true;
            }
        });

        // 10. Entity signal & call: exercises client SignalEntityAsync, orchestration Signal/Call, and entity state persistence.
        tasks.AddOrchestratorFunc<EntitySignalCallInput, int>("EntityCounterSignalAndCall", async (ctx, input) =>
        {
            EntityInstanceId counterId = new("StressCounter", input.Key);
            await ctx.Entities.SignalEntityAsync(counterId, "Add", 1);
            return await ctx.Entities.CallEntityAsync<int>(counterId, "Add", 2);
        });

        // 11. Entity contention & backlog spill: holds a lock briefly so concurrent non-owner signals spill to backlog/
        //     and drain FIFO after unlock.
        tasks.AddOrchestratorFunc<int, int>("EntityContentionBacklog", async (ctx, bucket) =>
        {
            EntityInstanceId hotId = new("StressHotLog", $"hot-{bucket}");
            await using (await ctx.Entities.LockEntitiesAsync(hotId))
            {
                await ctx.Entities.CallEntityAsync<int>(hotId, "Add", 1);
                await ctx.CreateTimer(TimeSpan.FromMilliseconds(250), CancellationToken.None);
                return await ctx.Entities.CallEntityAsync<int>(hotId, "Add", 1);
            }
        });

        // 12. Entity delete & clean: populates state, deletes state, and exercises CleanEntityStorageAsync under load.
        tasks.AddOrchestratorFunc<string, string>("EntityDeleteAndClean", async (ctx, key) =>
        {
            EntityInstanceId ephId = new("StressEphemeral", key);
            await ctx.Entities.CallEntityAsync(ephId, "Set", $"v-{key}");
            await ctx.Entities.CallEntityAsync(ephId, "Delete");
            return "deleted";
        });
    }

    /// <summary>
    /// Executes one weighted random scenario end-to-end and records latency and pass/fail metrics.
    /// </summary>
    public async Task ExecuteOneScenarioAsync(
        Func<bool> isActivePurgePhase,
        CancellationToken drainCancellationToken)
    {
        long iter = Interlocked.Increment(ref this.iterationCounter);
        int bucket = (int)(iter % 100);

        string scenario = bucket switch
        {
            < 16 => "SequentialChain",
            < 30 => "FanOutFanIn",
            < 40 => "SubOrchestrationTree",
            < 48 => "DurableTimerEviction",
            < 56 => "ExternalEventWorkflow",
            < 64 => "ContinueAsNewLoop",
            < 70 => (iter % 2 == 0) ? "IntentionalFailure" : "TerminatedWorkflow",
            < 76 => "DeterministicIdReuse",
            < 84 => "EntityAccountTransfer",
            < 90 => "EntityCounterSignalAndCall",
            < 94 => "EntityScheduledSignal",
            < 97 => "EntityContentionBacklog",
            _ => "EntityDeleteAndClean",
        };

        this.metrics.RecordStart(scenario);
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(drainCancellationToken);
            timeoutCts.CancelAfter(this.options.OrchestrationTimeout);
            CancellationToken ct = timeoutCts.Token;

            switch (scenario)
            {
                case "SequentialChain":
                    await this.RunSequentialChainAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "FanOutFanIn":
                    await this.RunFanOutFanInAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "SubOrchestrationTree":
                    await this.RunSubOrchestrationTreeAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "DurableTimerEviction":
                    await this.RunDurableTimerEvictionAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "ExternalEventWorkflow":
                    await this.RunExternalEventAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "ContinueAsNewLoop":
                    await this.RunContinueAsNewAsync(ct).ConfigureAwait(false);
                    break;
                case "IntentionalFailure":
                    await this.RunIntentionalFailureAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "TerminatedWorkflow":
                    await this.RunTerminatedWorkflowAsync(ct).ConfigureAwait(false);
                    break;
                case "DeterministicIdReuse":
                    await this.RunDeterministicIdReuseAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "EntityAccountTransfer":
                    await this.RunEntityAccountTransferAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "EntityCounterSignalAndCall":
                    await this.RunEntityCounterSignalAndCallAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "EntityScheduledSignal":
                    await this.RunEntityScheduledSignalAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "EntityContentionBacklog":
                    await this.RunEntityContentionBacklogAsync(iter, ct).ConfigureAwait(false);
                    break;
                case "EntityDeleteAndClean":
                    await this.RunEntityDeleteAndCleanAsync(iter, ct).ConfigureAwait(false);
                    break;
            }

            sw.Stop();
            bool includeInPhaseLatency = scenario is not (
                "DurableTimerEviction"
                or "DeterministicIdReuse"
                or "EntityScheduledSignal"
                or "EntityContentionBacklog");
            this.metrics.RecordSuccess(scenario, sw.Elapsed.TotalMilliseconds, isActivePurgePhase(), includeInPhaseLatency);
        }
        catch (Exception ex)
        {
            sw.Stop();
            this.metrics.RecordFailure(scenario, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        foreach (SemaphoreSlim gate in this.reuseSlotLocks)
        {
            gate.Dispose();
        }
    }

    async Task RunSequentialChainAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string seed = $"s{iter}";
        string id = await this.ScheduleResilientAsync(client, "SequentialChain", seed, options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        string expected = $"[[[[{seed}:0]:1]:2]:3]";
        string? actual = result.ReadOutputAs<string>();
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"SequentialChain '{id}' output mismatch: expected '{expected}', got '{actual}'.");
        }
    }

    async Task RunFanOutFanInAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        int count = 8 + (int)(iter % 5); // 8..12 parallel activities
        string id = await this.ScheduleResilientAsync(client, "FanOutFanIn", count, options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        int expected = count * (count + 1) * ((2 * count) + 1) / 6;
        int actual = result.ReadOutputAs<int>();
        if (expected != actual)
        {
            throw new InvalidOperationException($"FanOutFanIn '{id}' output mismatch: expected {expected}, got {actual}.");
        }
    }

    async Task RunSubOrchestrationTreeAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        int seed = (int)(iter % 50) + 1;
        string id = await this.ScheduleResilientAsync(client, "SubOrchestrationTree", seed, options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        int expected = (seed * seed)
            + ((seed + 1) * (seed + 1))
            + ((seed + 2) * (seed + 2))
            + ((seed + 3) * (seed + 3));
        int actual = result.ReadOutputAs<int>();
        if (expected != actual)
        {
            throw new InvalidOperationException($"SubOrchestrationTree '{id}' output mismatch: expected {expected}, got {actual}.");
        }
    }

    async Task RunDurableTimerEvictionAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string seed = $"t{iter}";
        TimerEvictionInput input = new(seed, (int)this.options.TimerDuration.TotalMilliseconds);
        string id = await this.ScheduleResilientAsync(client, "DurableTimerEviction", input, options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        string expected = $"[pre-{seed}]+[post-{seed}]";
        string? actual = result.ReadOutputAs<string>();
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"DurableTimerEviction '{id}' output mismatch: expected '{expected}', got '{actual}'.");
        }
    }

    async Task RunExternalEventAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient startClient = this.pool.GetNextWorkerClient();
        string token = $"ev{iter}";
        string id = await this.ScheduleResilientAsync(startClient, "ExternalEventWorkflow", token, options: null, ct).ConfigureAwait(false);

        // Half the time use the cold client to exercise inbox routing; half use a worker client.
        bool useColdSender = (iter % 2) == 0;
        DurableTaskClient eventClient = useColdSender ? this.pool.ColdClient : this.pool.GetNextWorkerClient();

        // On every 3rd event iteration, skip WaitForInstanceStartAsync to exercise early-event buffering.
        if (iter % 3 != 0)
        {
            await this.WaitForStartResilientAsync(startClient, id, ct).ConfigureAwait(false);
        }

        string approval = $"ok-{iter}";
        await this.RaiseEventResilientAsync(eventClient, id, "Approve", approval, ct).ConfigureAwait(false);

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(startClient, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);

        string expected = $"[{token}:{approval}]";
        string? actual = result.ReadOutputAs<string>();
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"ExternalEventWorkflow '{id}' output mismatch: expected '{expected}', got '{actual}'.");
        }
    }

    async Task RunContinueAsNewAsync(CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        ContinueAsNewState initial = new(Generation: 0, TargetGenerations: 5, Trace: string.Empty);
        string id = await this.ScheduleResilientAsync(client, "ContinueAsNewLoop", initial, options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        const string Expected = "[g0]>[g1]>[g2]>[g3]>[g4]";
        string? actual = result.ReadOutputAs<string>();
        if (!string.Equals(Expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"ContinueAsNewLoop '{id}' output mismatch: expected '{Expected}', got '{actual}'.");
        }
    }

    async Task RunIntentionalFailureAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string id = await this.ScheduleResilientAsync(client, "IntentionalFailure", $"f{iter}", options: null, ct).ConfigureAwait(false);
        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);

        AssertStatus(result, OrchestrationRuntimeStatus.Failed, id);
        if (this.options.RetainsFailedIndefinitely)
        {
            this.metrics.IncrementExpectedRetainedFailed();
        }
    }

    async Task RunTerminatedWorkflowAsync(CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string id = await this.ScheduleResilientAsync(client, "TerminatedWorkflow", "wait", options: null, ct).ConfigureAwait(false);
        await this.WaitForStartResilientAsync(client, id, ct).ConfigureAwait(false);
        await this.TerminateResilientAsync(client, id, "stress-terminate", ct).ConfigureAwait(false);

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Terminated, id);
        if (this.options.RetainsTerminatedIndefinitely)
        {
            this.metrics.IncrementExpectedRetainedTerminated();
        }
    }

    async Task RunDeterministicIdReuseAsync(long iter, CancellationToken ct)
    {
        int slot = (int)(iter % ReuseSlotCount);
        await this.reuseSlotLocks[slot].WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string instanceId = $"reuse-slot-{slot:D2}";
            long genA = Interlocked.Increment(ref this.reuseSlotGenerations[slot]);
            string tokenA = $"s{slot}-g{genA}";

            // Run A: fast completion enqueued for auto-purge with Run A's ETag.
            DurableTaskClient clientA = this.pool.GetNextWorkerClient();
            await this.ScheduleResilientAsync(
                clientA,
                "ReusableWorkflow",
                new ReuseInput(tokenA, DelayMs: 0),
                new StartOrchestrationOptions { InstanceId = instanceId },
                ct).ConfigureAwait(false);

            await this.WaitForExpectedReuseOutputAsync(clientA, instanceId, $"reuse:{tokenA}", ct).ConfigureAwait(false);

            // Run B: immediately reuse the exact same InstanceId with a timer that overlaps Run A's TTL when TTL is short.
            long genB = Interlocked.Increment(ref this.reuseSlotGenerations[slot]);
            string tokenB = $"s{slot}-g{genB}";
            int overlapDelayMs = (int)(Math.Clamp(this.options.TimeToLive.TotalSeconds + 2.0, 2.0, 25.0) * 1000.0);

            DurableTaskClient clientB = this.pool.GetNextWorkerClient();
            await this.ScheduleResilientAsync(
                clientB,
                "ReusableWorkflow",
                new ReuseInput(tokenB, DelayMs: overlapDelayMs),
                new StartOrchestrationOptions { InstanceId = instanceId },
                ct).ConfigureAwait(false);

            await this.WaitForExpectedReuseOutputAsync(clientB, instanceId, $"reuse:{tokenB}", ct).ConfigureAwait(false);
        }
        finally
        {
            this.reuseSlotLocks[slot].Release();
        }
    }

    async Task WaitForExpectedReuseOutputAsync(
        DurableTaskClient client,
        string instanceId,
        string expectedOutput,
        CancellationToken ct)
    {
        while (true)
        {
            OrchestrationMetadata meta = await this.WaitForCompletionResilientAsync(client, instanceId, ct)
                .ConfigureAwait(false);

            if (meta.RuntimeStatus == OrchestrationRuntimeStatus.Completed
                && string.Equals(meta.ReadOutputAs<string>(), expectedOutput, StringComparison.Ordinal))
            {
                return;
            }

            // Cross-worker inbox scheduling can briefly expose the prior generation's Completed state before reset applies.
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    async Task<string> ScheduleResilientAsync(
        DurableTaskClient primaryClient,
        string orchestratorName,
        object? input,
        StartOrchestrationOptions? options,
        CancellationToken ct)
    {
        try
        {
            return await primaryClient
                .ScheduleNewOrchestrationInstanceAsync(orchestratorName, input, options, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            return await this.pool.ColdClient
                .ScheduleNewOrchestrationInstanceAsync(orchestratorName, input, options, ct)
                .ConfigureAwait(false);
        }
    }

    async Task WaitForStartResilientAsync(DurableTaskClient primaryClient, string instanceId, CancellationToken ct)
    {
        try
        {
            await primaryClient.WaitForInstanceStartAsync(instanceId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            await this.pool.ColdClient.WaitForInstanceStartAsync(instanceId, ct).ConfigureAwait(false);
        }
    }

    async Task RaiseEventResilientAsync(
        DurableTaskClient primaryClient,
        string instanceId,
        string eventName,
        object? payload,
        CancellationToken ct)
    {
        try
        {
            await primaryClient.RaiseEventAsync(instanceId, eventName, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            await this.pool.ColdClient.RaiseEventAsync(instanceId, eventName, payload, ct).ConfigureAwait(false);
        }
    }

    async Task TerminateResilientAsync(
        DurableTaskClient primaryClient,
        string instanceId,
        string output,
        CancellationToken ct)
    {
        try
        {
            await primaryClient.TerminateInstanceAsync(instanceId, output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            await this.pool.ColdClient.TerminateInstanceAsync(instanceId, output, ct).ConfigureAwait(false);
        }
    }

    async Task<OrchestrationMetadata> WaitForCompletionResilientAsync(
        DurableTaskClient primaryClient,
        string instanceId,
        CancellationToken ct)
    {
        try
        {
            return await primaryClient
                .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            return await this.pool.ColdClient
                .WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true, ct)
                .ConfigureAwait(false);
        }
    }

    static bool IsWorkerRestartException(Exception ex, CancellationToken callerToken)
        => !callerToken.IsCancellationRequested
            && (ex is ObjectDisposedException or OperationCanceledException);

    static void AssertStatus(OrchestrationMetadata meta, OrchestrationRuntimeStatus expected, string instanceId)
    {
        if (meta.RuntimeStatus != expected)
        {
            string detail = meta.FailureDetails?.ErrorMessage ?? "<none>";
            throw new InvalidOperationException(
                $"Instance '{instanceId}' ended with status '{meta.RuntimeStatus}' instead of '{expected}' (Error: {detail}).");
        }
    }

    async Task RunEntityAccountTransferAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        int from = (int)(iter % EntityAccountCount);
        int to = (int)((iter + 1 + (iter % 3)) % EntityAccountCount);
        if (from == to)
        {
            to = (from + 1) % EntityAccountCount;
        }

        int amount = 1 + (int)(iter % 10);
        string id = await this.ScheduleResilientAsync(
            client,
            "EntityAccountTransfer",
            new EntityTransferInput(from, to, amount),
            options: null,
            ct).ConfigureAwait(false);

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
    }

    async Task RunEntityCounterSignalAndCallAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string key = $"c-{iter % 16}";
        EntityInstanceId entityId = new("StressCounter", key);

        try
        {
            await client.Entities.SignalEntityAsync(entityId, "Add", 1, cancellation: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            await this.pool.ColdClient.Entities.SignalEntityAsync(entityId, "Add", 1, cancellation: ct).ConfigureAwait(false);
        }

        string id = await this.ScheduleResilientAsync(
            client,
            "EntityCounterSignalAndCall",
            new EntitySignalCallInput(key),
            options: null,
            ct).ConfigureAwait(false);

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
    }

    async Task RunEntityScheduledSignalAsync(long iter, CancellationToken ct)
    {
        EntityInstanceId schedId = new("StressScheduled", $"s-{iter}");
        DateTimeOffset dueAt = DateTimeOffset.UtcNow.AddMilliseconds(1500);
        int expectedValue = (int)(iter % 1000) + 1;

        await this.SignalEntityResilientAsync(
            this.pool.GetNextWorkerClient(),
            schedId,
            "Add",
            expectedValue,
            new SignalEntityOptions { SignalTime = dueAt },
            ct).ConfigureAwait(false);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            EntityMetadata<int>? meta = await this.pool.ColdClient.Entities
                .GetEntityAsync<int>(schedId, includeState: true, ct)
                .ConfigureAwait(false);
            if (meta is { IncludesState: true } && meta.State == expectedValue)
            {
                return;
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    async Task RunEntityContentionBacklogAsync(long iter, CancellationToken ct)
    {
        int bucket = (int)(iter % EntityHotLogCount);
        EntityInstanceId hotId = new("StressHotLog", $"hot-{bucket}");
        DurableTaskClient client = this.pool.GetNextWorkerClient();

        string id = await this.ScheduleResilientAsync(
            client,
            "EntityContentionBacklog",
            bucket,
            options: null,
            ct).ConfigureAwait(false);

        // Send 3 concurrent non-owner signals while the lock holder sleeps 250ms so they spill into backlog/.
        for (int s = 0; s < 3; s++)
        {
            await this.SignalEntityResilientAsync(client, hotId, "Add", 1, options: null, ct).ConfigureAwait(false);
        }

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);
        // 2 owner calls + 3 non-owner signals = +5 total per completed run.
        Interlocked.Add(ref this.expectedHotLogTotals[bucket], 5);
    }

    async Task RunEntityDeleteAndCleanAsync(long iter, CancellationToken ct)
    {
        DurableTaskClient client = this.pool.GetNextWorkerClient();
        string key = $"eph-{iter}";
        string id = await this.ScheduleResilientAsync(
            client,
            "EntityDeleteAndClean",
            key,
            options: null,
            ct).ConfigureAwait(false);

        OrchestrationMetadata result = await this.WaitForCompletionResilientAsync(client, id, ct).ConfigureAwait(false);
        AssertStatus(result, OrchestrationRuntimeStatus.Completed, id);

        EntityInstanceId ephId = new("StressEphemeral", key);
        EntityMetadata? afterDelete = await this.pool.ColdClient.Entities
            .GetEntityAsync(ephId, includeState: false, ct)
            .ConfigureAwait(false);
        if (afterDelete is not null)
        {
            throw new InvalidOperationException($"Deleted entity '{ephId}' was still visible from GetEntityAsync.");
        }

        if (Interlocked.Increment(ref this.entityCleanCounter) % 5 == 0)
        {
            await this.pool.ColdClient.Entities
                .CleanEntityStorageAsync(CleanEntityStorageRequest.Default, continueUntilComplete: true, ct)
                .ConfigureAwait(false);
        }
    }

    async Task SignalEntityResilientAsync(
        DurableTaskClient primaryClient,
        EntityInstanceId entityId,
        string operationName,
        object? input,
        SignalEntityOptions? options,
        CancellationToken ct)
    {
        try
        {
            await primaryClient.Entities.SignalEntityAsync(entityId, operationName, input, options, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWorkerRestartException(ex, ct))
        {
            await this.pool.ColdClient.Entities.SignalEntityAsync(entityId, operationName, input, options, ct).ConfigureAwait(false);
        }
    }

    sealed record TimerEvictionInput(string Seed, int DelayMs);

    sealed record ContinueAsNewState(int Generation, int TargetGenerations, string Trace);

    sealed record ReuseInput(string Token, int DelayMs);

    sealed record EntityTransferInput(int FromIndex, int ToIndex, int Amount);

    sealed record EntitySignalCallInput(string Key);

    sealed class StressAccountEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }

    sealed class StressCounterEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }

    sealed class StressScheduledEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }

    sealed class StressHotLogEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }

    sealed class StressEphemeralEntity : TaskEntity<string>
    {
        protected override string InitializeState(TaskEntityOperation entityOperation) => string.Empty;

        public void Set(string value) => this.State = value;
    }
}
