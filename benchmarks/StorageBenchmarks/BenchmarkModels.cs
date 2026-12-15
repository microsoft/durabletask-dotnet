// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;

namespace StorageBenchmarks;

internal sealed record BenchmarkOptions(
    string Provider,
    string Scenario,
    string ConnectionString,
    string HubName,
    int Instances,
    int WarmupInstances,
    int FanOutCount,
    int MaxInFlight,
    int MaxConcurrentOrchestrations,
    int MaxConcurrentActivities,
    int DtfxPartitions,
    bool DtfxExtendedSessions,
    int DtfxMaxQueuePollingMs,
    int DtfxStatusPollMs,
    string? OutputJsonPath,
    bool EnableLocalFastPathOutbox = true);

internal sealed record TrafficBucket(
    string Service,
    string OperationName,
    string BillingCategory,
    string Method,
    long Attempts,
    long BillableOperations,
    long HttpErrorResponses,
    long Http404Responses,
    long Http409Responses,
    long Http412Responses,
    long TransportFailures,
    long RequestBytes,
    long ResponseBytes);

internal sealed record TrafficSummary(
    long TotalAttempts,
    long TotalBillableOperations,
    long BlobWriteOperations,
    long BlobListOperations,
    long BlobReadOperations,
    long BlobOtherOperations,
    long BlobFreeOperations,
    long QueueOperations,
    long TableHttpRequests,
    long TableBillableOperations,
    long HttpErrorResponses,
    long Http404Responses,
    long Http409Responses,
    long Http412Responses,
    long TransportFailures,
    long RequestBytes,
    long ResponseBytes,
    IReadOnlyList<TrafficBucket> Buckets);

internal sealed record CostEstimate(
    string PricingModel,
    double TotalUsd,
    double UsdPer10KOrchestrations,
    double UsdPer1MOrchestrations,
    double BlobWriteUsd,
    double BlobListUsd,
    double BlobReadUsd,
    double BlobOtherUsd,
    double QueueUsd,
    double TableUsd);

internal sealed record ResourceSummary(
    double CpuSeconds,
    double CpuMsPerOrchestration,
    double AvgCpuCoresUsed,
    double AvgWorkingSetMiB,
    double PeakWorkingSetMiB,
    double AvgManagedHeapMiB,
    double PeakManagedHeapMiB,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int SampleCount);

internal sealed record LatencySummary(
    double MeanMs,
    double MinMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs);

internal sealed record BenchmarkResult(
    string Provider,
    string Scenario,
    string HubName,
    int Instances,
    int CompletedInstances,
    int FailedInstances,
    int ValidationFailures,
    int ExpectedActivitiesPerInstance,
    long ExpectedTotalActivities,
    long ActualTotalActivities,
    int MaxInFlight,
    int MaxConcurrentOrchestrations,
    int MaxConcurrentActivities,
    int DtfxPartitions,
    bool DtfxExtendedSessions,
    double ElapsedSeconds,
    double OrchestrationsPerSecond,
    double ActivitiesPerSecond,
    double HttpRequestsPerOrchestration,
    LatencySummary Latency,
    ResourceSummary Resources,
    TrafficSummary Traffic,
    CostEstimate EstimatedCost,
    int ProcessorCount,
    string DotNetVersion,
    DateTimeOffset CompletedAtUtc);

/// <summary>
/// Azure Storage Standard GPv2 Hot LRS (West US 2 / East US) reference transaction prices
/// mapped to the official Microsoft Learn REST-operation billing categories.
/// </summary>
internal static class AzureStoragePricing
{
    // Published Azure Storage GPv2 Hot LRS transaction prices per 10,000 operations (USD).
    // Source: https://learn.microsoft.com/azure/storage/blobs/map-rest-apis-transaction-categories
    internal const double BlobWritePer10K = 0.05;
    internal const double BlobListPer10K = 0.05;
    internal const double BlobReadPer10K = 0.004;
    internal const double BlobOtherPer10K = 0.004;
    internal const double BlobDeletePer10K = 0.0;
    internal const double QueuePer10K = 0.004;
    internal const double TablePer10K = 0.00036;

    internal static CostEstimate Estimate(TrafficSummary traffic, int completedInstances)
    {
        double blobWriteUsd = traffic.BlobWriteOperations * BlobWritePer10K / 10_000.0;
        double blobListUsd = traffic.BlobListOperations * BlobListPer10K / 10_000.0;
        double blobReadUsd = traffic.BlobReadOperations * BlobReadPer10K / 10_000.0;
        double blobOtherUsd = traffic.BlobOtherOperations * BlobOtherPer10K / 10_000.0;
        double queueUsd = traffic.QueueOperations * QueuePer10K / 10_000.0;
        double tableUsd = traffic.TableBillableOperations * TablePer10K / 10_000.0;
        double totalUsd = blobWriteUsd + blobListUsd + blobReadUsd + blobOtherUsd + queueUsd + tableUsd;

        double scale10K = completedInstances > 0 ? 10_000.0 / completedInstances : 0;
        double scale1M = completedInstances > 0 ? 1_000_000.0 / completedInstances : 0;

        return new CostEstimate(
            PricingModel: "Azure Storage GPv2 Hot LRS (US) operation map: Blob Write/List $0.05/10k, Blob Read/Other (Lease, SetMetadata, GetProperties) $0.004/10k, Blob Delete $0, Queue $0.004/10k, Table $0.00036/10k (per entity op in $batch)",
            TotalUsd: Math.Round(totalUsd, 6),
            UsdPer10KOrchestrations: Math.Round(totalUsd * scale10K, 4),
            UsdPer1MOrchestrations: Math.Round(totalUsd * scale1M, 2),
            BlobWriteUsd: Math.Round(blobWriteUsd, 6),
            BlobListUsd: Math.Round(blobListUsd, 6),
            BlobReadUsd: Math.Round(blobReadUsd, 6),
            BlobOtherUsd: Math.Round(blobOtherUsd, 6),
            QueueUsd: Math.Round(queueUsd, 6),
            TableUsd: Math.Round(tableUsd, 6));
    }
}

/// <summary>
/// Samples process CPU time, working set (RSS), and managed GC heap while a benchmark runs.
/// </summary>
internal sealed class ResourceSampler : IAsyncDisposable
{
    readonly Process process = Process.GetCurrentProcess();
    readonly CancellationTokenSource cts = new();
    readonly Task samplingTask;
    readonly TimeSpan startCpu;
    readonly int startGen0;
    readonly int startGen1;
    readonly int startGen2;
    readonly object gate = new();

    double sumWorkingSetMiB;
    double peakWorkingSetMiB;
    double sumManagedHeapMiB;
    double peakManagedHeapMiB;
    int samples;

    internal ResourceSampler()
    {
        this.process.Refresh();
        this.startCpu = this.process.TotalProcessorTime;
        this.startGen0 = GC.CollectionCount(0);
        this.startGen1 = GC.CollectionCount(1);
        this.startGen2 = GC.CollectionCount(2);
        this.CaptureSample();
        this.samplingTask = Task.Run(() => this.SampleLoopAsync(this.cts.Token));
    }

    async Task SampleLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                this.CaptureSample();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    void CaptureSample()
    {
        this.process.Refresh();
        double wsMiB = this.process.WorkingSet64 / (1024.0 * 1024.0);
        double heapMiB = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

        lock (this.gate)
        {
            this.sumWorkingSetMiB += wsMiB;
            if (wsMiB > this.peakWorkingSetMiB)
            {
                this.peakWorkingSetMiB = wsMiB;
            }

            this.sumManagedHeapMiB += heapMiB;
            if (heapMiB > this.peakManagedHeapMiB)
            {
                this.peakManagedHeapMiB = heapMiB;
            }

            this.samples++;
        }
    }

    internal async Task<ResourceSummary> StopAsync(double elapsedSeconds, int completedInstances)
    {
        this.CaptureSample();
        await this.cts.CancelAsync().ConfigureAwait(false);
        await this.samplingTask.ConfigureAwait(false);

        this.process.Refresh();
        double cpuSeconds = Math.Max(0, (this.process.TotalProcessorTime - this.startCpu).TotalSeconds);
        double cpuMsPerOrch = completedInstances > 0 ? (cpuSeconds * 1000.0) / completedInstances : 0;
        double avgCores = elapsedSeconds > 0 ? cpuSeconds / elapsedSeconds : 0;

        lock (this.gate)
        {
            int count = Math.Max(1, this.samples);
            return new ResourceSummary(
                CpuSeconds: Math.Round(cpuSeconds, 3),
                CpuMsPerOrchestration: Math.Round(cpuMsPerOrch, 3),
                AvgCpuCoresUsed: Math.Round(avgCores, 3),
                AvgWorkingSetMiB: Math.Round(this.sumWorkingSetMiB / count, 2),
                PeakWorkingSetMiB: Math.Round(this.peakWorkingSetMiB, 2),
                AvgManagedHeapMiB: Math.Round(this.sumManagedHeapMiB / count, 2),
                PeakManagedHeapMiB: Math.Round(this.peakManagedHeapMiB, 2),
                Gen0Collections: GC.CollectionCount(0) - this.startGen0,
                Gen1Collections: GC.CollectionCount(1) - this.startGen1,
                Gen2Collections: GC.CollectionCount(2) - this.startGen2,
                SampleCount: this.samples);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!this.cts.IsCancellationRequested)
        {
            await this.cts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await this.samplingTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        this.cts.Dispose();
        this.process.Dispose();
    }
}

internal static class LatencyCalculator
{
    internal static LatencySummary Compute(double[] latenciesMs)
    {
        if (latenciesMs.Length == 0)
        {
            return new LatencySummary(0, 0, 0, 0, 0, 0);
        }

        double[] sorted = (double[])latenciesMs.Clone();
        Array.Sort(sorted);

        return new LatencySummary(
            MeanMs: Math.Round(sorted.Average(), 2),
            MinMs: Math.Round(sorted[0], 2),
            P50Ms: Math.Round(Percentile(sorted, 0.50), 2),
            P95Ms: Math.Round(Percentile(sorted, 0.95), 2),
            P99Ms: Math.Round(Percentile(sorted, 0.99), 2),
            MaxMs: Math.Round(sorted[^1], 2));
    }

    static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double index = (sorted.Length - 1) * p;
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double fraction = index - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }
}

internal static class WorkloadSpec
{
    internal static readonly string[] HelloCities = ["Tokyo", "Seattle", "London", "Paris", "Sydney"];

    internal static readonly string ExpectedHelloCitiesOutput =
        "Hello Tokyo!, Hello Seattle!, Hello London!, Hello Paris!, Hello Sydney!";

    internal static int ExpectedFanOutSum(int fanOutCount) => fanOutCount * (fanOutCount + 1) / 2;
}
