// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using DurableTask.AzureStorage;
using DurableTask.Core;
using DurableTask.Core.Entities;
using DurableTask.Core.Entities.OperationFormat;

namespace StorageBenchmarks;

internal static class DtfxBenchmarkRunner
{
    const int EntityAccountBuckets = 16;
    const int EntitySignalBuckets = 16;

    static long activityCounter;

    internal static async Task<BenchmarkResult> RunAsync(
        BenchmarkOptions options,
        CountingTransport transport,
        CancellationToken cancellationToken)
    {
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Error);
            builder.AddConsole(c => c.LogToStandardErrorThreshold = LogLevel.Trace);
        });

        var storage = new StorageAccountClientProvider(
            StorageServiceClientProvider.ForBlob(options.ConnectionString, new BlobClientOptions { Transport = transport }),
            StorageServiceClientProvider.ForQueue(options.ConnectionString, new QueueClientOptions { Transport = transport }),
            StorageServiceClientProvider.ForTable(options.ConnectionString, new TableClientOptions { Transport = transport }));

        var settings = new AzureStorageOrchestrationServiceSettings
        {
            StorageAccountClientProvider = storage,
            LoggerFactory = loggerFactory,
            TaskHubName = options.HubName,
            WorkerId = $"bench-{Guid.NewGuid():N}",
            PartitionCount = options.DtfxPartitions,
            MaxConcurrentTaskOrchestrationWorkItems = options.MaxConcurrentOrchestrations,
            MaxConcurrentTaskActivityWorkItems = options.MaxConcurrentActivities,
            MaxConcurrentTaskEntityWorkItems = options.MaxConcurrentOrchestrations,
            UseSeparateQueueForEntityWorkItems = true,
            ExtendedSessionsEnabled = options.DtfxExtendedSessions,
            MaxQueuePollingInterval = TimeSpan.FromMilliseconds(options.DtfxMaxQueuePollingMs),
            ControlQueueBatchSize = 32,
            ControlQueueBufferThreshold = 64,
            UseAppLease = true,
            UseTablePartitionManagement = true,
        };

        var service = new AzureStorageOrchestrationService(settings);
        await service.CreateIfNotExistsAsync().ConfigureAwait(false);

        var worker = new TaskHubWorker(service)
            .AddTaskOrchestrations(
                typeof(HelloCitiesOrchestration),
                typeof(FanOutFanInOrchestration),
                typeof(EntityCallPairOrchestration),
                typeof(EntityLockedTransferOrchestration))
            .AddTaskActivities(
                typeof(SayHelloActivity),
                typeof(ComputeItemActivity));

        var entityStateCache = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        worker.AddEntityDispatcherMiddleware((dispatchContext, _) =>
        {
            EntityBatchRequest batchRequest = dispatchContext.GetProperty<EntityBatchRequest>()
                ?? throw new InvalidOperationException("Missing EntityBatchRequest on dispatch context.");
            dispatchContext.SetProperty(ExecuteIntCounterEntityBatch(batchRequest, entityStateCache));
            return Task.CompletedTask;
        });

        await worker.StartAsync().ConfigureAwait(false);

        try
        {
            var client = new TaskHubClient(service);
            EntityBackendQueries entityQueries = ((IEntityOrchestrationService)service).EntityBackendQueries
                ?? throw new InvalidOperationException("DTFx EntityBackendQueries is unavailable.");

            if (options.WarmupInstances > 0)
            {
                await ExecuteBatchAsync(
                    client,
                    service,
                    entityQueries,
                    options,
                    options.WarmupInstances,
                    "warmup",
                    cancellationToken).ConfigureAwait(false);
            }

            // Allow DTFx background partition tasks to settle after warmup before measuring.
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long activitiesBefore = Interlocked.Read(ref activityCounter);
            TrafficWindow trafficWindow = transport.BeginWindow();
            await using var sampler = new ResourceSampler();
            var totalSw = Stopwatch.StartNew();

            BlobBenchmarkRunner.BatchOutcome outcome;
            try
            {
                outcome = await ExecuteBatchAsync(
                    client,
                    service,
                    entityQueries,
                    options,
                    options.Instances,
                    "run",
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                totalSw.Stop();
                transport.EndWindow();
            }

            double elapsedSeconds = totalSw.Elapsed.TotalSeconds;
            long actualActivities = Interlocked.Read(ref activityCounter) - activitiesBefore;
            ResourceSummary resources = await sampler.StopAsync(elapsedSeconds, outcome.Completed).ConfigureAwait(false);
            TrafficSummary traffic = trafficWindow.Snapshot();
            CostEstimate cost = AzureStoragePricing.Estimate(traffic, outcome.Completed);

            int activitiesPerInstance = options.Scenario switch
            {
                "hello-cities" => WorkloadSpec.HelloCities.Length,
                "fan-out" => options.FanOutCount,
                "entity-signals" => 1,
                "entity-calls" => 2,
                "entity-locked-transfers" => 2,
                _ => 1,
            };

            return new BenchmarkResult(
                Provider: "dtfx-azurestorage",
                Scenario: options.Scenario,
                HubName: options.HubName,
                Instances: options.Instances,
                CompletedInstances: outcome.Completed,
                FailedInstances: outcome.Failed,
                ValidationFailures: outcome.ValidationFailures,
                ExpectedActivitiesPerInstance: activitiesPerInstance,
                ExpectedTotalActivities: (long)options.Instances * activitiesPerInstance,
                ActualTotalActivities: actualActivities,
                MaxInFlight: options.MaxInFlight,
                MaxConcurrentOrchestrations: options.MaxConcurrentOrchestrations,
                MaxConcurrentActivities: options.MaxConcurrentActivities,
                DtfxPartitions: options.DtfxPartitions,
                DtfxExtendedSessions: options.DtfxExtendedSessions,
                ElapsedSeconds: Math.Round(elapsedSeconds, 4),
                OrchestrationsPerSecond: Math.Round(outcome.Completed / elapsedSeconds, 2),
                ActivitiesPerSecond: Math.Round(actualActivities / elapsedSeconds, 2),
                HttpRequestsPerOrchestration: outcome.Completed > 0
                    ? Math.Round((double)traffic.TotalAttempts / outcome.Completed, 2)
                    : 0,
                Latency: LatencyCalculator.Compute(outcome.LatenciesMs),
                Resources: resources,
                Traffic: traffic,
                EstimatedCost: cost,
                ProcessorCount: Environment.ProcessorCount,
                DotNetVersion: Environment.Version.ToString(),
                CompletedAtUtc: DateTimeOffset.UtcNow);
        }
        finally
        {
            try
            {
                await worker.StopAsync(isForced: false).ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                await service.DeleteAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    static Task<BlobBenchmarkRunner.BatchOutcome> ExecuteBatchAsync(
        TaskHubClient client,
        IOrchestrationServiceClient serviceClient,
        EntityBackendQueries entityQueries,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        return options.Scenario switch
        {
            "entity-signals" => ExecuteEntitySignalsBatchAsync(serviceClient, entityQueries, options, count, prefix, cancellationToken),
            "entity-calls" => ExecuteEntityCallsBatchAsync(client, options, count, prefix, cancellationToken),
            "entity-locked-transfers" => ExecuteEntityLockedTransfersBatchAsync(client, entityQueries, options, count, prefix, cancellationToken),
            _ => ExecuteOrchestrationBatchAsync(client, options, count, prefix, cancellationToken),
        };
    }

    static async Task<BlobBenchmarkRunner.BatchOutcome> ExecuteEntitySignalsBatchAsync(
        IOrchestrationServiceClient serviceClient,
        EntityBackendQueries entityQueries,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        double[] latencies = new double[count];
        int[] expectedPerBucket = new int[EntitySignalBuckets];
        int failed = 0;

        for (int i = 0; i < count; i++)
        {
            expectedPerBucket[i % EntitySignalBuckets]++;
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaxInFlight,
                CancellationToken = cancellationToken,
            },
            async (index, ct) =>
            {
                EntityId id = new("benchcounter", $"{prefix}-sig-{index % EntitySignalBuckets:D2}");
                var sw = Stopwatch.StartNew();
                try
                {
                    EntityMessageEvent msg = ClientEntityHelpers.EmitOperationSignal(
                        new OrchestrationInstance { InstanceId = id.ToString() },
                        Guid.NewGuid(),
                        "Add",
                        "1",
                        scheduledTimeUtc: null);
                    await serviceClient.SendTaskOrchestrationMessageAsync(msg.AsTaskMessage()).ConfigureAwait(false);
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;
                }
                catch
                {
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);

        int validationFailures = 0;
        int bucketsUsed = Math.Min(count, EntitySignalBuckets);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool allDone = true;
            for (int b = 0; b < bucketsUsed; b++)
            {
                EntityId id = new("benchcounter", $"{prefix}-sig-{b:D2}");
                EntityBackendQueries.EntityMetadata? meta = await entityQueries
                    .GetEntityAsync(id, includeState: true, includeStateless: false, cancellationToken)
                    .ConfigureAwait(false);
                int current = meta?.SerializedState is { Length: > 0 } raw
                    ? JsonSerializer.Deserialize<int>(raw)
                    : 0;
                if (current > expectedPerBucket[b])
                {
                    validationFailures++;
                }
                else if (current < expectedPerBucket[b])
                {
                    allDone = false;
                }
            }

            if (allDone || validationFailures > 0)
            {
                break;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        int completed = validationFailures == 0 ? count - failed : 0;
        return new BlobBenchmarkRunner.BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BlobBenchmarkRunner.BatchOutcome> ExecuteEntityCallsBatchAsync(
        TaskHubClient client,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        double[] latencies = new double[count];
        int completed = 0;
        int failed = 0;
        int validationFailures = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaxInFlight,
                CancellationToken = cancellationToken,
            },
            async (index, ct) =>
            {
                string instanceId = $"{prefix}-ecall-{index:D6}";
                string entityKey = $"{prefix}-call-{index:D6}";
                var sw = Stopwatch.StartNew();
                try
                {
                    OrchestrationInstance instance = await client.CreateOrchestrationInstanceAsync(
                        typeof(EntityCallPairOrchestration),
                        instanceId,
                        entityKey).ConfigureAwait(false);

                    OrchestrationState state = await WaitForCompletionAsync(
                        client,
                        instance,
                        options.DtfxStatusPollMs,
                        ct).ConfigureAwait(false);
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (state.OrchestrationStatus != OrchestrationStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    if (JsonSerializer.Deserialize<int>(state.Output) != 3)
                    {
                        Interlocked.Increment(ref validationFailures);
                        return;
                    }

                    Interlocked.Increment(ref completed);
                }
                catch
                {
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);

        return new BlobBenchmarkRunner.BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BlobBenchmarkRunner.BatchOutcome> ExecuteEntityLockedTransfersBatchAsync(
        TaskHubClient client,
        EntityBackendQueries entityQueries,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        double[] latencies = new double[count];
        int completed = 0;
        int failed = 0;
        int validationFailures = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaxInFlight,
                CancellationToken = cancellationToken,
            },
            async (index, ct) =>
            {
                int fromIdx = index % EntityAccountBuckets;
                int toIdx = (index + 1 + (index % 3)) % EntityAccountBuckets;
                if (fromIdx == toIdx)
                {
                    toIdx = (fromIdx + 1) % EntityAccountBuckets;
                }

                string instanceId = $"{prefix}-xfer-{index:D6}";
                DtfxTransferInput input = new(
                    $"{prefix}-acc-{fromIdx:D2}",
                    $"{prefix}-acc-{toIdx:D2}",
                    1 + (index % 10));

                var sw = Stopwatch.StartNew();
                try
                {
                    OrchestrationInstance instance = await client.CreateOrchestrationInstanceAsync(
                        typeof(EntityLockedTransferOrchestration),
                        instanceId,
                        input).ConfigureAwait(false);

                    OrchestrationState state = await WaitForCompletionAsync(
                        client,
                        instance,
                        options.DtfxStatusPollMs,
                        ct).ConfigureAwait(false);
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (state.OrchestrationStatus != OrchestrationStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    if (!JsonSerializer.Deserialize<bool>(state.Output))
                    {
                        Interlocked.Increment(ref validationFailures);
                        return;
                    }

                    Interlocked.Increment(ref completed);
                }
                catch
                {
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool anyLocked = false;
            int totalBalance = 0;
            for (int b = 0; b < EntityAccountBuckets; b++)
            {
                EntityId accId = new("benchaccount", $"{prefix}-acc-{b:D2}");
                EntityBackendQueries.EntityMetadata? meta = await entityQueries
                    .GetEntityAsync(accId, includeState: true, includeStateless: true, cancellationToken)
                    .ConfigureAwait(false);
                if (meta is not null)
                {
                    if (!string.IsNullOrEmpty(meta.Value.LockedBy))
                    {
                        anyLocked = true;
                        break;
                    }

                    if (meta.Value.SerializedState is { Length: > 0 } raw)
                    {
                        totalBalance += JsonSerializer.Deserialize<int>(raw);
                    }
                }
            }

            if (!anyLocked)
            {
                if (totalBalance != 0)
                {
                    validationFailures++;
                }

                break;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        return new BlobBenchmarkRunner.BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BlobBenchmarkRunner.BatchOutcome> ExecuteOrchestrationBatchAsync(
        TaskHubClient client,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        double[] latencies = new double[count];
        int completed = 0;
        int failed = 0;
        int validationFailures = 0;

        Type orchestrationType = options.Scenario == "hello-cities"
            ? typeof(HelloCitiesOrchestration)
            : typeof(FanOutFanInOrchestration);
        object input = options.Scenario == "hello-cities" ? 0 : options.FanOutCount;
        int expectedSum = WorkloadSpec.ExpectedFanOutSum(options.FanOutCount);

        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = options.MaxInFlight,
                CancellationToken = cancellationToken,
            },
            async (index, ct) =>
            {
                string instanceId = $"{prefix}-{index:D6}";
                var sw = Stopwatch.StartNew();
                try
                {
                    OrchestrationInstance instance = await client.CreateOrchestrationInstanceAsync(
                        orchestrationType,
                        instanceId,
                        input).ConfigureAwait(false);

                    OrchestrationState state = await WaitForCompletionAsync(
                        client,
                        instance,
                        options.DtfxStatusPollMs,
                        ct).ConfigureAwait(false);
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (state.OrchestrationStatus != OrchestrationStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    bool valid = options.Scenario == "hello-cities"
                        ? string.Equals(
                            JsonSerializer.Deserialize<string>(state.Output),
                            WorkloadSpec.ExpectedHelloCitiesOutput,
                            StringComparison.Ordinal)
                        : JsonSerializer.Deserialize<int>(state.Output) == expectedSum;

                    if (!valid)
                    {
                        Interlocked.Increment(ref validationFailures);
                        return;
                    }

                    Interlocked.Increment(ref completed);
                }
                catch
                {
                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);

        return new BlobBenchmarkRunner.BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<OrchestrationState> WaitForCompletionAsync(
        TaskHubClient client,
        OrchestrationInstance instance,
        int pollIntervalMs,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OrchestrationState? state = await client.GetOrchestrationStateAsync(instance).ConfigureAwait(false);
            if (state is not null
                && state.OrchestrationStatus != OrchestrationStatus.Running
                && state.OrchestrationStatus != OrchestrationStatus.Pending
                && state.OrchestrationStatus != OrchestrationStatus.ContinuedAsNew
                && state.OrchestrationStatus != OrchestrationStatus.Suspended)
            {
                return state;
            }

            await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
        }
    }

    sealed class HelloCitiesOrchestration : TaskOrchestration<string, int>
    {
        public override async Task<string> RunTask(OrchestrationContext context, int input)
        {
            var results = new string[WorkloadSpec.HelloCities.Length];
            for (int i = 0; i < WorkloadSpec.HelloCities.Length; i++)
            {
                results[i] = await context.ScheduleTask<string>(typeof(SayHelloActivity), WorkloadSpec.HelloCities[i]);
            }

            return string.Join(", ", results);
        }
    }

    sealed class FanOutFanInOrchestration : TaskOrchestration<int, int>
    {
        public override async Task<int> RunTask(OrchestrationContext context, int count)
        {
            var tasks = new Task<int>[count];
            for (int i = 0; i < count; i++)
            {
                tasks[i] = context.ScheduleTask<int>(typeof(ComputeItemActivity), i + 1);
            }

            int[] values = await Task.WhenAll(tasks);
            int sum = 0;
            for (int i = 0; i < values.Length; i++)
            {
                sum += values[i];
            }

            return sum;
        }
    }

    sealed class SayHelloActivity : TaskActivity<string, string>
    {
        protected override string Execute(TaskContext context, string city)
        {
            Interlocked.Increment(ref activityCounter);
            return $"Hello {city}!";
        }
    }

    sealed class ComputeItemActivity : TaskActivity<int, int>
    {
        protected override int Execute(TaskContext context, int value)
        {
            Interlocked.Increment(ref activityCounter);
            return value;
        }
    }

    sealed record DtfxTransferInput(string FromKey, string ToKey, int Amount);

    static Guid DeterministicGuid(string instanceId, int sequence)
        => new(MD5.HashData(Encoding.UTF8.GetBytes($"{instanceId}:{sequence}")));

    abstract class EntityCallingOrchestrationBase<TResult, TInput> : TaskOrchestration<TResult, TInput>
    {
        readonly Dictionary<string, TaskCompletionSource<string>> pending = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> buffered = new(StringComparer.OrdinalIgnoreCase);
        int guidSeq;

        public override void RaiseEvent(OrchestrationContext context, string name, string input)
        {
            if (this.pending.Remove(name, out TaskCompletionSource<string>? tcs))
            {
                tcs.TrySetResult(input);
            }
            else
            {
                this.buffered[name] = input;
            }
        }

        protected Guid NextGuid(OrchestrationContext context)
            => DeterministicGuid(context.OrchestrationInstance.InstanceId, ++this.guidSeq);

        protected Task<string> WaitForResponseAsync(string eventName)
        {
            if (this.buffered.Remove(eventName, out string? existing))
            {
                return Task.FromResult(existing);
            }

            TaskCompletionSource<string> tcs = new();
            this.pending[eventName] = tcs;
            return tcs.Task;
        }

        protected async Task<int> CallIntEntityAsync(
            OrchestrationContext context,
            OrchestrationEntityContext entityCtx,
            EntityId target,
            string operationName,
            int delta)
        {
            Guid reqId = this.NextGuid(context);
            string targetId = target.ToString();
            if (!entityCtx.ValidateOperationTransition(targetId, oneWay: false, out string? error))
            {
                throw new InvalidOperationException(error);
            }

            EntityMessageEvent msg = entityCtx.EmitRequestMessage(
                new OrchestrationInstance { InstanceId = targetId },
                operationName,
                oneWay: false,
                reqId,
                scheduledTimeUtc: null,
                input: delta.ToString(System.Globalization.CultureInfo.InvariantCulture));
            context.SendEvent(msg.TargetInstance, msg.EventName, msg.AsRawInput());

            string rawReply = await this.WaitForResponseAsync(reqId.ToString());
            OperationResult result = entityCtx.DeserializeEntityResponseEvent(rawReply);
            entityCtx.RecoverLockAfterCall(targetId);

            if (result.IsError)
            {
                throw new InvalidOperationException(result.ErrorMessage ?? "Entity operation failed.");
            }

            return string.IsNullOrEmpty(result.Result) ? 0 : JsonSerializer.Deserialize<int>(result.Result);
        }
    }

    sealed class EntityCallPairOrchestration : EntityCallingOrchestrationBase<int, string>
    {
        public override async Task<int> RunTask(OrchestrationContext context, string entityKey)
        {
            var entityCtx = new OrchestrationEntityContext(
                context.OrchestrationInstance.InstanceId,
                context.OrchestrationInstance.ExecutionId,
                context);
            EntityId id = new("benchcounter", entityKey);
            _ = await this.CallIntEntityAsync(context, entityCtx, id, "Add", 1);
            return await this.CallIntEntityAsync(context, entityCtx, id, "Add", 2);
        }
    }

    sealed class EntityLockedTransferOrchestration : EntityCallingOrchestrationBase<bool, DtfxTransferInput>
    {
        public override async Task<bool> RunTask(OrchestrationContext context, DtfxTransferInput req)
        {
            var entityCtx = new OrchestrationEntityContext(
                context.OrchestrationInstance.InstanceId,
                context.OrchestrationInstance.ExecutionId,
                context);
            EntityId src = new("benchaccount", req.FromKey);
            EntityId dst = new("benchaccount", req.ToKey);
            EntityId[] sorted = src.CompareTo(dst) <= 0 ? [src, dst] : [dst, src];

            Guid csId = this.NextGuid(context);
            if (!entityCtx.ValidateAcquireTransition(out string? err))
            {
                throw new InvalidOperationException(err);
            }

            EntityMessageEvent acquireMsg = entityCtx.EmitAcquireMessage(csId, sorted);
            context.SendEvent(acquireMsg.TargetInstance, acquireMsg.EventName, acquireMsg.AsRawInput());

            string rawGrant = await this.WaitForResponseAsync(csId.ToString());
            entityCtx.CompleteAcquire(entityCtx.DeserializeEntityResponseEvent(rawGrant), csId);

            try
            {
                _ = await this.CallIntEntityAsync(context, entityCtx, src, "Add", -req.Amount);
                _ = await this.CallIntEntityAsync(context, entityCtx, dst, "Add", req.Amount);
                return true;
            }
            finally
            {
                foreach (EntityMessageEvent unlockMsg in entityCtx.EmitLockReleaseMessages())
                {
                    context.SendEvent(unlockMsg.TargetInstance, unlockMsg.EventName, unlockMsg.AsRawInput());
                }
            }
        }
    }

    static EntityBatchResult ExecuteIntCounterEntityBatch(
        EntityBatchRequest operations,
        System.Collections.Concurrent.ConcurrentDictionary<string, int> extendedSessionCache)
    {
        int state;
        if (!string.IsNullOrEmpty(operations.EntityState))
        {
            state = JsonSerializer.Deserialize<int>(operations.EntityState);
        }
        else if (!string.IsNullOrEmpty(operations.InstanceId)
            && extendedSessionCache.TryGetValue(operations.InstanceId, out int cached))
        {
            state = cached;
        }
        else
        {
            state = 0;
        }

        List<OperationRequest> ops = operations.Operations ?? [];
        List<OperationResult> results = new(ops.Count);
        foreach (OperationRequest op in ops)
        {
            Interlocked.Increment(ref activityCounter);
            if (string.Equals(op.Operation, "Add", StringComparison.OrdinalIgnoreCase))
            {
                int delta = string.IsNullOrEmpty(op.Input) ? 0 : JsonSerializer.Deserialize<int>(op.Input);
                state += delta;
            }

            results.Add(new OperationResult
            {
                Result = state.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }

        if (!string.IsNullOrEmpty(operations.InstanceId))
        {
            extendedSessionCache[operations.InstanceId] = state;
        }

        return new EntityBatchResult
        {
            EntityState = state.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Results = results,
            Actions = [],
        };
    }
}
