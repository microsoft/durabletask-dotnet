// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Reflection;
using Azure.Storage.Blobs;
using Microsoft.DurableTask;
using Microsoft.DurableTask.AzureBlobStorage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StorageBenchmarks;

internal static class BlobBenchmarkRunner
{
    const int EntityAccountBuckets = 16;
    const int EntitySignalBuckets = 16;

    static long activityCounter;

    internal static async Task<BenchmarkResult> RunAsync(
        BenchmarkOptions options,
        CountingTransport transport,
        CancellationToken cancellationToken)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddAzureBlobDurableTask(
            storage =>
            {
                storage.ConnectionString = options.ConnectionString;
                storage.ContainerName = options.HubName;
                storage.MaxConcurrentOrchestrations = options.MaxConcurrentOrchestrations;
                storage.MaxConcurrentActivities = options.MaxConcurrentActivities;
                storage.MaxConcurrentEntities = options.MaxConcurrentOrchestrations;
                storage.BlobClientOptions = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03)
                {
                    Transport = transport,
                };
                SetInternalFastPathOption(storage, options.EnableLocalFastPathOutbox);
            },
            tasks =>
            {
                tasks.AddOrchestratorFunc<int, string>("HelloCities", async (context, _) =>
                {
                    var results = new string[WorkloadSpec.HelloCities.Length];
                    for (int i = 0; i < WorkloadSpec.HelloCities.Length; i++)
                    {
                        results[i] = await context.CallActivityAsync<string>("SayHello", WorkloadSpec.HelloCities[i]);
                    }

                    return string.Join(", ", results);
                });

                tasks.AddOrchestratorFunc<int, int>("FanOutFanIn", async (context, count) =>
                {
                    var tasksList = new Task<int>[count];
                    for (int i = 0; i < count; i++)
                    {
                        tasksList[i] = context.CallActivityAsync<int>("ComputeItem", i + 1);
                    }

                    int[] values = await Task.WhenAll(tasksList);
                    int sum = 0;
                    for (int i = 0; i < values.Length; i++)
                    {
                        sum += values[i];
                    }

                    return sum;
                });

                tasks.AddOrchestratorFunc<string, int>("EntityCallPair", async (context, entityKey) =>
                {
                    EntityInstanceId id = new("BenchCounter", entityKey);
                    _ = await context.Entities.CallEntityAsync<int>(id, "Add", 1);
                    return await context.Entities.CallEntityAsync<int>(id, "Add", 2);
                });

                tasks.AddOrchestratorFunc<TransferInput, bool>("EntityLockedTransfer", async (context, req) =>
                {
                    EntityInstanceId src = new("BenchAccount", req.FromKey);
                    EntityInstanceId dst = new("BenchAccount", req.ToKey);
                    await using (await context.Entities.LockEntitiesAsync(dst, src))
                    {
                        await context.Entities.CallEntityAsync<int>(src, "Add", -req.Amount);
                        await context.Entities.CallEntityAsync<int>(dst, "Add", req.Amount);
                        return true;
                    }
                });

                tasks.AddActivityFunc<string, string>("SayHello", (_, city) =>
                {
                    Interlocked.Increment(ref activityCounter);
                    return $"Hello {city}!";
                });

                tasks.AddActivityFunc<int, int>("ComputeItem", (_, value) =>
                {
                    Interlocked.Increment(ref activityCounter);
                    return value;
                });

                tasks.AddEntity<BenchCounterEntity>("BenchCounter");
                tasks.AddEntity<BenchAccountEntity>("BenchAccount");
            });

        using IHost host = builder.Build();
        await host.StartAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();

            if (options.WarmupInstances > 0)
            {
                await ExecuteBatchAsync(
                    client,
                    options,
                    options.WarmupInstances,
                    "warmup",
                    cancellationToken).ConfigureAwait(false);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long activitiesBefore = Interlocked.Read(ref activityCounter);
            TrafficWindow trafficWindow = transport.BeginWindow();
            await using var sampler = new ResourceSampler();
            var totalSw = Stopwatch.StartNew();

            BatchOutcome outcome;
            try
            {
                outcome = await ExecuteBatchAsync(
                    client,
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

            string providerLabel = options.EnableLocalFastPathOutbox ? "azure-blob-v2" : "azure-blob-v2-inbox";

            return new BenchmarkResult(
                Provider: providerLabel,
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
                DtfxPartitions: 0,
                DtfxExtendedSessions: true,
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
            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await DeleteContainerAsync(options.ConnectionString, options.HubName).ConfigureAwait(false);
        }
    }

    static void SetInternalFastPathOption(AzureBlobStorageOptions storage, bool enabled)
    {
        PropertyInfo? prop = typeof(AzureBlobStorageOptions).GetProperty(
            "EnableLocalFastPathOutbox",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (prop is null)
        {
            throw new InvalidOperationException("AzureBlobStorageOptions.EnableLocalFastPathOutbox property not found.");
        }

        prop.SetValue(storage, enabled);
    }

    static Task<BatchOutcome> ExecuteBatchAsync(
        DurableTaskClient client,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        return options.Scenario switch
        {
            "entity-signals" => ExecuteEntitySignalsBatchAsync(client, options, count, prefix, cancellationToken),
            "entity-calls" => ExecuteEntityCallsBatchAsync(client, options, count, prefix, cancellationToken),
            "entity-locked-transfers" => ExecuteEntityLockedTransfersBatchAsync(client, options, count, prefix, cancellationToken),
            _ => ExecuteOrchestrationBatchAsync(client, options, count, prefix, cancellationToken),
        };
    }

    static async Task<BatchOutcome> ExecuteEntitySignalsBatchAsync(
        DurableTaskClient client,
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
                EntityInstanceId id = new("BenchCounter", $"{prefix}-sig-{index % EntitySignalBuckets:D2}");
                var sw = Stopwatch.StartNew();
                try
                {
                    await client.Entities.SignalEntityAsync(id, "Add", 1, cancellation: ct).ConfigureAwait(false);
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
                EntityInstanceId id = new("BenchCounter", $"{prefix}-sig-{b:D2}");
                EntityMetadata<int>? meta = await client.Entities
                    .GetEntityAsync<int>(id, includeState: true, cancellationToken)
                    .ConfigureAwait(false);
                int current = meta is { IncludesState: true } ? meta.State : 0;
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

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        int completed = validationFailures == 0 ? count - failed : 0;
        return new BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BatchOutcome> ExecuteEntityCallsBatchAsync(
        DurableTaskClient client,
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
                    await client.ScheduleNewOrchestrationInstanceAsync(
                        "EntityCallPair",
                        entityKey,
                        new StartOrchestrationOptions { InstanceId = instanceId },
                        ct).ConfigureAwait(false);

                    OrchestrationMetadata metadata = await client.WaitForInstanceCompletionAsync(
                        instanceId,
                        getInputsAndOutputs: true,
                        ct).ConfigureAwait(false);

                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    if (metadata.ReadOutputAs<int>() != 3)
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

        return new BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BatchOutcome> ExecuteEntityLockedTransfersBatchAsync(
        DurableTaskClient client,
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
                TransferInput input = new(
                    $"{prefix}-acc-{fromIdx:D2}",
                    $"{prefix}-acc-{toIdx:D2}",
                    1 + (index % 10));

                var sw = Stopwatch.StartNew();
                try
                {
                    await client.ScheduleNewOrchestrationInstanceAsync(
                        "EntityLockedTransfer",
                        input,
                        new StartOrchestrationOptions { InstanceId = instanceId },
                        ct).ConfigureAwait(false);

                    OrchestrationMetadata metadata = await client.WaitForInstanceCompletionAsync(
                        instanceId,
                        getInputsAndOutputs: true,
                        ct).ConfigureAwait(false);

                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    if (!metadata.ReadOutputAs<bool>())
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

        // Wait until all unlock commits finish inside the timed window and verify exact net-zero conservation!
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool anyLocked = false;
            int totalBalance = 0;
            for (int b = 0; b < EntityAccountBuckets; b++)
            {
                EntityInstanceId accId = new("BenchAccount", $"{prefix}-acc-{b:D2}");
                EntityMetadata<int>? meta = await client.Entities
                    .GetEntityAsync<int>(accId, includeState: true, cancellationToken)
                    .ConfigureAwait(false);
                if (meta is not null)
                {
                    if (!string.IsNullOrEmpty(meta.LockedBy))
                    {
                        anyLocked = true;
                        break;
                    }

                    if (meta.IncludesState)
                    {
                        totalBalance += meta.State;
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

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        return new BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task<BatchOutcome> ExecuteOrchestrationBatchAsync(
        DurableTaskClient client,
        BenchmarkOptions options,
        int count,
        string prefix,
        CancellationToken cancellationToken)
    {
        double[] latencies = new double[count];
        int completed = 0;
        int failed = 0;
        int validationFailures = 0;

        string orchestratorName = options.Scenario == "hello-cities" ? "HelloCities" : "FanOutFanIn";
        int input = options.Scenario == "hello-cities" ? 0 : options.FanOutCount;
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
                    await client.ScheduleNewOrchestrationInstanceAsync(
                        orchestratorName,
                        input,
                        new StartOrchestrationOptions { InstanceId = instanceId },
                        ct).ConfigureAwait(false);

                    OrchestrationMetadata metadata = await client.WaitForInstanceCompletionAsync(
                        instanceId,
                        getInputsAndOutputs: true,
                        ct).ConfigureAwait(false);

                    sw.Stop();
                    latencies[index] = sw.Elapsed.TotalMilliseconds;

                    if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Completed)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    bool valid = options.Scenario == "hello-cities"
                        ? string.Equals(metadata.ReadOutputAs<string>(), WorkloadSpec.ExpectedHelloCitiesOutput, StringComparison.Ordinal)
                        : metadata.ReadOutputAs<int>() == expectedSum;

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

        return new BatchOutcome(completed, failed, validationFailures, latencies);
    }

    static async Task DeleteContainerAsync(string connectionString, string containerName)
    {
        try
        {
            var container = new BlobContainerClient(connectionString, containerName);
            await container.DeleteIfExistsAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    internal readonly record struct BatchOutcome(int Completed, int Failed, int ValidationFailures, double[] LatenciesMs);

    sealed record TransferInput(string FromKey, string ToKey, int Amount);

    sealed class BenchCounterEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            Interlocked.Increment(ref activityCounter);
            this.State += delta;
            return this.State;
        }
    }

    sealed class BenchAccountEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            Interlocked.Increment(ref activityCounter);
            this.State += delta;
            return this.State;
        }
    }
}
