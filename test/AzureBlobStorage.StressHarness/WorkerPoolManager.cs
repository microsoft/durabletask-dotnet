// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage.StressHarness;

/// <summary>
/// Manages multiple in-process <see cref="AzureBlobDurableTaskWorker"/> hosts sharing one Azure Blob container,
/// plus a dedicated cold client host and direct container inspection utilities.
/// </summary>
internal sealed class WorkerPoolManager : IAsyncDisposable
{
    readonly StressOptions options;
    readonly StorageMetricsPolicy metricsPolicy;
    readonly Action<DurableTaskRegistry> registerTasks;
    readonly BlobContainerClient inspectionContainer;
    readonly Lock slotsLock = new();
    readonly WorkerSlot?[] workerSlots;

    IHost? coldClientHost;
    DurableTaskClient? coldClient;
    int clientRoundRobin;
    int chaosCursor;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkerPoolManager"/> class.
    /// </summary>
    public WorkerPoolManager(
        StressOptions options,
        StorageMetricsPolicy metricsPolicy,
        Action<DurableTaskRegistry> registerTasks)
    {
        this.options = options;
        this.metricsPolicy = metricsPolicy;
        this.registerTasks = registerTasks;
        this.workerSlots = new WorkerSlot?[options.Workers];
        this.inspectionContainer = CreateInspectionContainerClient(options);
    }

    /// <summary>
    /// Gets the dedicated cold client (no local worker) for testing inbox routing and failover polling.
    /// </summary>
    public DurableTaskClient ColdClient => this.coldClient
        ?? throw new InvalidOperationException("WorkerPoolManager has not been started.");

    /// <summary>
    /// Ensures the target container exists and starts all worker hosts plus the dedicated cold client.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await this.inspectionContainer.CreateIfNotExistsAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // Start dedicated cold client host (no worker registered).
        this.coldClientHost = this.BuildColdClientHost();
        await this.coldClientHost.StartAsync(cancellationToken).ConfigureAwait(false);
        this.coldClient = this.coldClientHost.Services.GetRequiredService<DurableTaskClient>();

        // Start worker 0 first so hub.json initializes cleanly without contention.
        await this.StartWorkerSlotAsync(0, cancellationToken).ConfigureAwait(false);

        if (this.options.Workers > 1)
        {
            Task[] remaining = new Task[this.options.Workers - 1];
            for (int i = 1; i < this.options.Workers; i++)
            {
                int slot = i;
                remaining[i - 1] = this.StartWorkerSlotAsync(slot, cancellationToken);
            }

            await Task.WhenAll(remaining).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns the next available live worker's <see cref="DurableTaskClient"/>, falling back to <see cref="ColdClient"/>
    /// if all workers are temporarily restarting.
    /// </summary>
    public DurableTaskClient GetNextWorkerClient()
    {
        int start = Interlocked.Increment(ref this.clientRoundRobin);
        lock (this.slotsLock)
        {
            for (int offset = 0; offset < this.workerSlots.Length; offset++)
            {
                int idx = Math.Abs((start + offset) % this.workerSlots.Length);
                if (this.workerSlots[idx] is { } slot)
                {
                    return slot.Client;
                }
            }
        }

        return this.ColdClient;
    }

    /// <summary>
    /// Stops one worker host (dropping its in-memory auto-purge queue and triggering partition failover)
    /// and starts a fresh replacement host after a short pause.
    /// </summary>
    public async Task<string> RestartNextWorkerForChaosAsync(CancellationToken cancellationToken)
    {
        int slotIndex = Interlocked.Increment(ref this.chaosCursor) % this.workerSlots.Length;
        WorkerSlot? victim;

        lock (this.slotsLock)
        {
            victim = this.workerSlots[slotIndex];
            this.workerSlots[slotIndex] = null;
        }

        string victimId = victim?.WorkerId ?? $"worker-{slotIndex}";
        if (victim is not null)
        {
            try
            {
                using CancellationTokenSource stopCts = new(TimeSpan.FromSeconds(10));
                await victim.Host.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore stop errors during chaos shutdown.
            }

            victim.Host.Dispose();
        }

        // Wait briefly so surviving workers detect the missing replica and begin partition rebalancing.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

        await this.StartWorkerSlotAsync(slotIndex, cancellationToken).ConfigureAwait(false);
        return victimId;
    }

    /// <summary>
    /// Counts blobs across all backend prefixes using the separate inspection client.
    /// </summary>
    public async Task<ContainerCensus> GetContainerCensusAsync(CancellationToken cancellationToken)
    {
        long instances = 0;
        long active = 0;
        long inbox = 0;
        long partitions = 0;

        await foreach (BlobItem blob in this.inspectionContainer
            .GetBlobsAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false))
        {
            if (blob.Name.StartsWith("instances/", StringComparison.Ordinal))
            {
                instances++;
            }
            else if (blob.Name.StartsWith("active/", StringComparison.Ordinal))
            {
                active++;
            }
            else if (blob.Name.StartsWith("inbox/", StringComparison.Ordinal))
            {
                inbox++;
            }
            else if (blob.Name.StartsWith("partitions/", StringComparison.Ordinal))
            {
                partitions++;
            }
        }

        return new ContainerCensus(instances, active, inbox, partitions);
    }

    /// <summary>
    /// Inspects every remaining blob in <c>active/</c>, <c>inbox/</c>, and <c>instances/</c> with metadata
    /// for post-drain leak verification.
    /// </summary>
    public async Task<DrainInspectionResult> InspectRemainingBlobsAsync(CancellationToken cancellationToken)
    {
        List<string> leftoverActive = [];
        List<string> leftoverInbox = [];
        List<string> leftoverBacklog = [];
        List<string> leftoverTimers = [];
        List<RemainingInstanceBlob> remainingInstances = [];

        await foreach (BlobItem blob in this.inspectionContainer
            .GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, cancellationToken: cancellationToken)
            .ConfigureAwait(false))
        {
            if (blob.Name.StartsWith("active/", StringComparison.Ordinal))
            {
                leftoverActive.Add(blob.Name);
            }
            else if (blob.Name.StartsWith("inbox/", StringComparison.Ordinal))
            {
                leftoverInbox.Add(blob.Name);
            }
            else if (blob.Name.StartsWith("backlog/", StringComparison.Ordinal))
            {
                leftoverBacklog.Add(blob.Name);
            }
            else if (blob.Name.StartsWith("timers/", StringComparison.Ordinal))
            {
                leftoverTimers.Add(blob.Name);
            }
            else if (blob.Name.StartsWith("instances/", StringComparison.Ordinal))
            {
                string status = blob.Metadata.TryGetValue("status", out string? s) ? s : "<unknown>";
                blob.Metadata.TryGetValue("expiresat", out string? expiresAt);
                remainingInstances.Add(new RemainingInstanceBlob(blob.Name, status, expiresAt));
            }
        }

        return new DrainInspectionResult(leftoverActive, leftoverInbox, leftoverBacklog, leftoverTimers, remainingInstances);
    }

    /// <summary>
    /// Deletes the target container when it was auto-generated and <see cref="StressOptions.KeepContainer"/> is false.
    /// </summary>
    public async Task CleanupContainerIfAutoGeneratedAsync()
    {
        if (this.options.ContainerAutoGenerated && !this.options.KeepContainer)
        {
            try
            {
                await this.inspectionContainer.DeleteIfExistsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: failed to delete temporary container '{this.options.ContainerName}': {ex.Message}");
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        List<WorkerSlot> toStop = [];
        lock (this.slotsLock)
        {
            for (int i = 0; i < this.workerSlots.Length; i++)
            {
                if (this.workerSlots[i] is { } slot)
                {
                    toStop.Add(slot);
                    this.workerSlots[i] = null;
                }
            }
        }

        foreach (WorkerSlot slot in toStop)
        {
            try
            {
                using CancellationTokenSource stopCts = new(TimeSpan.FromSeconds(10));
                await slot.Host.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            slot.Host.Dispose();
        }

        if (this.coldClientHost is not null)
        {
            try
            {
                using CancellationTokenSource stopCts = new(TimeSpan.FromSeconds(5));
                await this.coldClientHost.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            this.coldClientHost.Dispose();
            this.coldClientHost = null;
            this.coldClient = null;
        }
    }

    async Task StartWorkerSlotAsync(int slotIndex, CancellationToken cancellationToken)
    {
        string workerId = $"stress-w{slotIndex}-{Guid.NewGuid().ToString("N")[..6]}";
        IHost host = this.BuildWorkerHost(workerId);
        await host.StartAsync(cancellationToken).ConfigureAwait(false);
        DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();

        lock (this.slotsLock)
        {
            this.workerSlots[slotIndex] = new WorkerSlot(workerId, host, client);
        }
    }

    IHost BuildWorkerHost(string workerId)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        this.ConfigureLogging(builder.Logging);

        builder.Services.AddAzureBlobDurableTask(
            storage => this.ConfigureStorageOptions(storage, workerId),
            this.registerTasks);

        return builder.Build();
    }

    IHost BuildColdClientHost()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        this.ConfigureLogging(builder.Logging);

        builder.Services.AddDurableTaskClient(clientBuilder =>
        {
            clientBuilder.UseAzureBlobStorage(storage => this.ConfigureStorageOptions(storage, workerId: "stress-cold-client"));
            clientBuilder.RegisterDirectly();
        });

        return builder.Build();
    }

    void ConfigureStorageOptions(AzureBlobStorageOptions storage, string workerId)
    {
        if (this.options.AccountUri is not null)
        {
            storage.AccountUri = this.options.AccountUri;
            storage.Credential = new DefaultAzureCredential();
        }
        else
        {
            storage.ConnectionString = this.options.ConnectionString;
        }

        storage.ContainerName = this.options.ContainerName;
        storage.PartitionCount = this.options.Partitions;
        storage.WorkerId = workerId;
        storage.IdleInstanceEvictionTimeout = this.options.IdleInstanceEvictionTimeout;
        storage.EntityDedupeRetention = TimeSpan.FromSeconds(15);

        storage.AutoPurge.TimeToLive = this.options.TimeToLive;
        storage.AutoPurge.FailedTimeToLive = this.options.FailedTimeToLive;
        storage.AutoPurge.TerminatedTimeToLive = this.options.TerminatedTimeToLive;
        storage.AutoPurge.SweepInterval = this.options.SweepInterval;
        storage.AutoPurge.InitialSweepDelay = this.options.InitialSweepDelay;
        storage.AutoPurge.MaxInMemoryQueueSize = this.options.MaxInMemoryQueueSize;
        storage.AutoPurge.MaxConcurrentDeletes = this.options.MaxConcurrentDeletes;

        BlobClientOptions blobClientOptions = new(BlobClientOptions.ServiceVersion.V2023_11_03);
        blobClientOptions.AddPolicy(this.metricsPolicy, HttpPipelinePosition.PerRetry);
        storage.BlobClientOptions = blobClientOptions;
    }

    void ConfigureLogging(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.SetMinimumLevel(this.options.Verbose ? LogLevel.Information : LogLevel.Error);
        logging.AddSimpleConsole(console =>
        {
            console.SingleLine = true;
            console.TimestampFormat = "HH:mm:ss ";
        });
    }

    static BlobContainerClient CreateInspectionContainerClient(StressOptions options)
    {
        BlobClientOptions clientOptions = new(BlobClientOptions.ServiceVersion.V2023_11_03);
        if (options.AccountUri is not null)
        {
            BlobServiceClient serviceClient = new(options.AccountUri, new DefaultAzureCredential(), clientOptions);
            return serviceClient.GetBlobContainerClient(options.ContainerName);
        }

        return new BlobContainerClient(options.ConnectionString, options.ContainerName, clientOptions);
    }

    sealed record WorkerSlot(string WorkerId, IHost Host, DurableTaskClient Client);
}

/// <summary>
/// Metadata summary for a blob remaining under <c>instances/</c> after purge drain.
/// </summary>
internal readonly record struct RemainingInstanceBlob(string BlobName, string Status, string? ExpiresAt);

/// <summary>
/// Full inspection result of container prefixes after post-load drain.
/// </summary>
internal sealed record DrainInspectionResult(
    IReadOnlyList<string> ActiveBlobs,
    IReadOnlyList<string> InboxBlobs,
    IReadOnlyList<string> BacklogBlobs,
    IReadOnlyList<string> TimerBlobs,
    IReadOnlyList<RemainingInstanceBlob> InstanceBlobs);
