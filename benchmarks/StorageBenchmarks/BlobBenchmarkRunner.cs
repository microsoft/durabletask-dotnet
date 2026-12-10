// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using Azure.Storage.Blobs;
using Microsoft.DurableTask;
using Microsoft.DurableTask.AzureBlobStorage;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StorageBenchmarks;

internal static class BlobBenchmarkRunner
{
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
                storage.BlobClientOptions = new BlobClientOptions
                {
                    Transport = transport,
                };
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

            int activitiesPerInstance = options.Scenario == "hello-cities"
                ? WorkloadSpec.HelloCities.Length
                : options.FanOutCount;

            return new BenchmarkResult(
                Provider: "azure-blob-v2",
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

    static async Task<BatchOutcome> ExecuteBatchAsync(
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
}
