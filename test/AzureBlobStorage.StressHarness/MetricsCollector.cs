// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace Microsoft.DurableTask.AzureBlobStorage.StressHarness;

/// <summary>
/// Records per-scenario completions, quiet vs. active-purge latencies, container blob counts,
/// memory usage samples, and optional CSV telemetry output.
/// </summary>
internal sealed class MetricsCollector : IDisposable
{
    const int MaxStoredSamplesPerPhase = 250_000;
    const int MaxStoredErrors = 50;

    readonly Lock latencyLock = new();
    readonly List<double> quietLatenciesMs = [];
    readonly List<double> activePurgeLatenciesMs = [];
    readonly List<double> intervalLatenciesMs = [];
    readonly List<TelemetrySample> samples = [];
    readonly ConcurrentDictionary<string, ScenarioCounter> scenarioCounters = new(StringComparer.Ordinal);
    readonly ConcurrentQueue<string> errorMessages = new();
    readonly StreamWriter? csvWriter;

    long totalStarted;
    long totalSucceeded;
    long totalFailed;
    long expectedRetainedFailedBlobs;
    long expectedRetainedTerminatedBlobs;
    long workerRestarts;
    long lastReportCompleted;
    DateTimeOffset lastReportUtc;
    long peakInstancesCount;
    double peakManagedHeapMb;
    double peakWorkingSetMb;

    /// <summary>
    /// Initializes a new instance of the <see cref="MetricsCollector"/> class.
    /// </summary>
    public MetricsCollector(string? csvOutputPath)
    {
        this.lastReportUtc = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(csvOutputPath))
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(csvOutputPath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            this.csvWriter = new StreamWriter(csvOutputPath, append: false);
            this.csvWriter.WriteLine(
                "TimestampUtc,ElapsedSec,Phase,CompletedTotal,ErrorsTotal,IntervalOrchPerSec," +
                "IntervalP50Ms,IntervalP95Ms,IntervalP99Ms,InstancesBlobs,ActiveBlobs,InboxBlobs," +
                "ManagedHeapMb,WorkingSetMb,HttpTotal,HttpDeletes,HttpLists,Http412,Http429,Http503,WorkerRestarts");
            this.csvWriter.Flush();
        }
    }

    public long TotalStarted => Volatile.Read(ref this.totalStarted);

    public long TotalSucceeded => Volatile.Read(ref this.totalSucceeded);

    public long TotalFailed => Volatile.Read(ref this.totalFailed);

    public long ExpectedRetainedFailedBlobs => Volatile.Read(ref this.expectedRetainedFailedBlobs);

    public long ExpectedRetainedTerminatedBlobs => Volatile.Read(ref this.expectedRetainedTerminatedBlobs);

    public long WorkerRestarts => Volatile.Read(ref this.workerRestarts);

    public long PeakInstancesCount => Volatile.Read(ref this.peakInstancesCount);

    public double PeakManagedHeapMb => Volatile.Read(ref this.peakManagedHeapMb);

    public double PeakWorkingSetMb => Volatile.Read(ref this.peakWorkingSetMb);

    public void RecordStart(string scenario)
    {
        Interlocked.Increment(ref this.totalStarted);
        this.scenarioCounters.GetOrAdd(scenario, static _ => new ScenarioCounter()).IncrementStarted();
    }

    public void RecordSuccess(string scenario, double latencyMs, bool inActivePurgePhase, bool includeInPhaseLatency)
    {
        Interlocked.Increment(ref this.totalSucceeded);
        this.scenarioCounters.GetOrAdd(scenario, static _ => new ScenarioCounter()).RecordSuccess(latencyMs);

        lock (this.latencyLock)
        {
            if (includeInPhaseLatency)
            {
                this.intervalLatenciesMs.Add(latencyMs);
                List<double> target = inActivePurgePhase ? this.activePurgeLatenciesMs : this.quietLatenciesMs;
                if (target.Count < MaxStoredSamplesPerPhase)
                {
                    target.Add(latencyMs);
                }
            }
        }
    }

    public void RecordFailure(string scenario, string errorDetail)
    {
        Interlocked.Increment(ref this.totalFailed);
        this.scenarioCounters.GetOrAdd(scenario, static _ => new ScenarioCounter()).IncrementFailed();

        if (this.errorMessages.Count < MaxStoredErrors)
        {
            this.errorMessages.Enqueue($"[{DateTimeOffset.UtcNow:HH:mm:ss}] [{scenario}] {errorDetail}");
        }
    }

    public void IncrementExpectedRetainedFailed()
        => Interlocked.Increment(ref this.expectedRetainedFailedBlobs);

    public void IncrementExpectedRetainedTerminated()
        => Interlocked.Increment(ref this.expectedRetainedTerminatedBlobs);

    public void RecordWorkerRestart()
        => Interlocked.Increment(ref this.workerRestarts);

    public TelemetrySample CaptureSnapshot(
        TimeSpan elapsed,
        string phase,
        ContainerCensus census,
        StorageHttpSnapshot http)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        double intervalSeconds = Math.Max(0.001, (now - this.lastReportUtc).TotalSeconds);
        this.lastReportUtc = now;

        long completedNow = this.TotalSucceeded;
        long deltaCompleted = completedNow - Interlocked.Exchange(ref this.lastReportCompleted, completedNow);
        double orchPerSec = deltaCompleted / intervalSeconds;

        double[] intervalBatch;
        lock (this.latencyLock)
        {
            intervalBatch = this.intervalLatenciesMs.ToArray();
            this.intervalLatenciesMs.Clear();
        }

        (double p50, double p95, double p99) = ComputePercentiles(intervalBatch);

        double managedHeapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        double workingSetMb;
        using (Process proc = Process.GetCurrentProcess())
        {
            workingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        }

        UpdateMax(ref this.peakInstancesCount, census.InstancesBlobs);
        UpdateMaxDouble(ref this.peakManagedHeapMb, managedHeapMb);
        UpdateMaxDouble(ref this.peakWorkingSetMb, workingSetMb);

        TelemetrySample sample = new(
            TimestampUtc: now,
            Elapsed: elapsed,
            Phase: phase,
            CompletedTotal: completedNow,
            ErrorsTotal: this.TotalFailed,
            IntervalOrchPerSec: orchPerSec,
            IntervalP50Ms: p50,
            IntervalP95Ms: p95,
            IntervalP99Ms: p99,
            Census: census,
            ManagedHeapMb: managedHeapMb,
            WorkingSetMb: workingSetMb,
            Http: http,
            WorkerRestarts: this.WorkerRestarts);

        lock (this.latencyLock)
        {
            this.samples.Add(sample);
        }

        if (this.csvWriter is not null)
        {
            this.csvWriter.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{sample.TimestampUtc:O},{sample.Elapsed.TotalSeconds:F1},{sample.Phase},{sample.CompletedTotal}," +
                $"{sample.ErrorsTotal},{sample.IntervalOrchPerSec:F2},{sample.IntervalP50Ms:F1},{sample.IntervalP95Ms:F1}," +
                $"{sample.IntervalP99Ms:F1},{sample.Census.InstancesBlobs},{sample.Census.ActiveBlobs},{sample.Census.InboxBlobs}," +
                $"{sample.ManagedHeapMb:F1},{sample.WorkingSetMb:F1},{sample.Http.TotalRequests},{sample.Http.DeleteRequests}," +
                $"{sample.Http.ListRequests},{sample.Http.Http412Count},{sample.Http.Http429Count},{sample.Http.Http503Count}," +
                $"{sample.WorkerRestarts}"));
            this.csvWriter.Flush();
        }

        return sample;
    }

    public LatencySummary GetPhaseLatencySummary(bool activePurgePhase)
    {
        double[] values;
        lock (this.latencyLock)
        {
            values = activePurgePhase ? this.activePurgeLatenciesMs.ToArray() : this.quietLatenciesMs.ToArray();
        }

        (double p50, double p95, double p99) = ComputePercentiles(values);
        return new LatencySummary(values.Length, p50, p95, p99);
    }

    public double? ComputeSteadyStateHeapGrowthMb()
    {
        List<double> steadyHeaps;
        lock (this.latencyLock)
        {
            steadyHeaps = this.samples
                .Where(s => s.Phase.Equals("ActivePurge", StringComparison.Ordinal))
                .Select(s => s.ManagedHeapMb)
                .ToList();
        }

        if (steadyHeaps.Count < 4)
        {
            return null;
        }

        int sliceSize = Math.Max(1, steadyHeaps.Count / 4);
        double earlyAvg = steadyHeaps.Take(sliceSize).Average();
        double lateAvg = steadyHeaps.Skip(steadyHeaps.Count - sliceSize).Average();
        return lateAvg - earlyAvg;
    }

    public IReadOnlyDictionary<string, ScenarioSummary> GetScenarioSummaries()
    {
        Dictionary<string, ScenarioSummary> result = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ScenarioCounter> pair in this.scenarioCounters.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            result[pair.Key] = pair.Value.GetSummary();
        }

        return result;
    }

    public IReadOnlyList<string> GetRecordedErrors() => this.errorMessages.ToArray();

    public void Dispose()
    {
        this.csvWriter?.Dispose();
    }

    static (double P50, double P95, double P99) ComputePercentiles(double[] values)
    {
        if (values.Length == 0)
        {
            return (0, 0, 0);
        }

        Array.Sort(values);
        return (
            Percentile(values, 0.50),
            Percentile(values, 0.95),
            Percentile(values, 0.99));
    }

    static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double index = p * (sorted.Length - 1);
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double fraction = index - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * fraction);
    }

    static void UpdateMax(ref long location, long candidate)
    {
        long current = Volatile.Read(ref location);
        while (candidate > current)
        {
            long prev = Interlocked.CompareExchange(ref location, candidate, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }

    static void UpdateMaxDouble(ref double location, double candidate)
    {
        double current = Volatile.Read(ref location);
        while (candidate > current)
        {
            double prev = Interlocked.CompareExchange(ref location, candidate, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }

    sealed class ScenarioCounter
    {
        long started;
        long succeeded;
        long failed;
        double totalLatencyMs;
        readonly Lock latencyLock = new();

        public void IncrementStarted() => Interlocked.Increment(ref this.started);

        public void IncrementFailed() => Interlocked.Increment(ref this.failed);

        public void RecordSuccess(double latencyMs)
        {
            Interlocked.Increment(ref this.succeeded);
            lock (this.latencyLock)
            {
                this.totalLatencyMs += latencyMs;
            }
        }

        public ScenarioSummary GetSummary()
        {
            long ok = Volatile.Read(ref this.succeeded);
            double sum;
            lock (this.latencyLock)
            {
                sum = this.totalLatencyMs;
            }

            return new ScenarioSummary(
                Started: Volatile.Read(ref this.started),
                Succeeded: ok,
                Failed: Volatile.Read(ref this.failed),
                AverageLatencyMs: ok > 0 ? sum / ok : 0);
        }
    }
}

/// <summary>
/// Container blob counts across all backend prefixes.
/// </summary>
internal readonly record struct ContainerCensus(
    long InstancesBlobs,
    long ActiveBlobs,
    long InboxBlobs,
    long PartitionBlobs);

/// <summary>
/// Latency percentile summary for a test phase.
/// </summary>
internal readonly record struct LatencySummary(int Count, double P50Ms, double P95Ms, double P99Ms);

/// <summary>
/// Per-scenario aggregate execution summary.
/// </summary>
internal readonly record struct ScenarioSummary(long Started, long Succeeded, long Failed, double AverageLatencyMs);

/// <summary>
/// Periodic telemetry snapshot emitted during a stress run.
/// </summary>
internal readonly record struct TelemetrySample(
    DateTimeOffset TimestampUtc,
    TimeSpan Elapsed,
    string Phase,
    long CompletedTotal,
    long ErrorsTotal,
    double IntervalOrchPerSec,
    double IntervalP50Ms,
    double IntervalP95Ms,
    double IntervalP99Ms,
    ContainerCensus Census,
    double ManagedHeapMb,
    double WorkingSetMb,
    StorageHttpSnapshot Http,
    long WorkerRestarts);
