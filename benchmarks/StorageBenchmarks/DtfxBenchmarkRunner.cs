// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using DurableTask.AzureStorage;
using DurableTask.Core;

namespace StorageBenchmarks;

internal static class DtfxBenchmarkRunner
{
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
                typeof(FanOutFanInOrchestration))
            .AddTaskActivities(
                typeof(SayHelloActivity),
                typeof(ComputeItemActivity));

        await worker.StartAsync().ConfigureAwait(false);

        try
        {
            var client = new TaskHubClient(service);

            if (options.WarmupInstances > 0)
            {
                await ExecuteBatchAsync(
                    client,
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

            int activitiesPerInstance = options.Scenario == "hello-cities"
                ? WorkloadSpec.HelloCities.Length
                : options.FanOutCount;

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

    static async Task<BlobBenchmarkRunner.BatchOutcome> ExecuteBatchAsync(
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
}
