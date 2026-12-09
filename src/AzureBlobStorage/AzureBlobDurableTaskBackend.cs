// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Native, Core-free, gRPC-free Azure Blob Storage backend for Durable Task.
/// Stores each orchestration instance in a single per-instance Azure Append Blob (<c>instances/{id}</c>)
/// with lightweight <c>active/{id}</c> marker blobs for O(active) crash recovery, per-instance lease fencing,
/// and coalesced turn commits for minimal latency.
/// </summary>
public sealed partial class AzureBlobDurableTaskBackend : IAsyncDisposable
{
    readonly AzureBlobStorageOptions options;
    readonly IOrchestrationBlobStore store;
    readonly IHistoryLogSerializer serializer;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly SemaphoreSlim orchestrationConcurrency;
    readonly SemaphoreSlim activityConcurrency;
    readonly ConcurrentDictionary<string, ActiveInstanceState> activeInstances = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> pendingRecoveryRetries = new(StringComparer.Ordinal);
    readonly CancellationTokenSource disposeCts = new();
    readonly object containerInitLock = new();

    Task? containerInitTask;
    WorkerRuntimeContext? workerContext;
    CancellationTokenSource? workerCts;
    Task? recoveryRetryLoopTask;
    TaskCompletionSource workerReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobDurableTaskBackend"/> class.
    /// </summary>
    /// <param name="options">The Azure Blob Storage backend options.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public AzureBlobDurableTaskBackend(
        AzureBlobStorageOptions options,
        ILoggerFactory? loggerFactory = null)
        : this(
            options ?? throw new ArgumentNullException(nameof(options)),
            new AzureOrchestrationBlobStore(options),
            loggerFactory)
    {
    }

    internal AzureBlobDurableTaskBackend(
        AzureBlobStorageOptions options,
        IOrchestrationBlobStore store,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        this.options = options;
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.serializer = options.EffectiveSerializer;
        this.loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        this.logger = this.loggerFactory.CreateLogger<AzureBlobDurableTaskBackend>();
        this.orchestrationConcurrency = new SemaphoreSlim(options.MaxConcurrentOrchestrations, options.MaxConcurrentOrchestrations);
        this.activityConcurrency = new SemaphoreSlim(options.MaxConcurrentActivities, options.MaxConcurrentActivities);
    }

    /// <summary>
    /// Gets the configured <see cref="AzureBlobStorageOptions"/>.
    /// </summary>
    public AzureBlobStorageOptions Options => this.options;

    /// <summary>
    /// Gets the underlying blob store (internal for diagnostics and testing).
    /// </summary>
    internal IOrchestrationBlobStore Store => this.store;

    /// <summary>
    /// Gets the count of currently owned active instances in memory.
    /// </summary>
    internal int ActiveInstanceCount => this.activeInstances.Count;

    /// <summary>
    /// Ensures the backing Azure Blob container exists.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that completes when the container is verified to exist.</returns>
    public Task EnsureContainerExistsAsync(CancellationToken cancellationToken = default)
    {
        Task? initTask = Volatile.Read(ref this.containerInitTask);
        if (initTask is not null && initTask.IsCompletedSuccessfully)
        {
            return Task.CompletedTask;
        }

        lock (this.containerInitLock)
        {
            if (this.containerInitTask is null || this.containerInitTask.IsFaulted || this.containerInitTask.IsCanceled)
            {
                this.containerInitTask = this.store.EnsureContainerExistsAsync(CancellationToken.None);
            }

            initTask = this.containerInitTask;
        }

        return initTask.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Attaches the in-process worker execution runtime, runs startup crash recovery over <c>active/</c> markers,
    /// and starts the background rolling-restart recovery retry loop.
    /// </summary>
    internal async Task StartWorkerAsync(
        IDurableTaskFactory factory,
        IServiceProvider services,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory? workerLoggerFactory,
        IExceptionPropertiesProvider? exceptionPropertiesProvider,
        CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(workerOptions);

        ILoggerFactory effectiveLoggerFactory = workerLoggerFactory ?? this.loggerFactory;
        WorkerRuntimeContext runtime = new(
            factory,
            services,
            workerOptions,
            effectiveLoggerFactory,
            exceptionPropertiesProvider);

        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            this.disposeCts.Token,
            stoppingToken);

        this.workerCts = linkedCts;
        Volatile.Write(ref this.workerContext, runtime);

        await this.EnsureContainerExistsAsync(linkedCts.Token).ConfigureAwait(false);
        await this.RecoverActiveInstancesAsync(linkedCts.Token).ConfigureAwait(false);

        this.recoveryRetryLoopTask = Task.Run(() => this.RunRecoveryRetryLoopAsync(linkedCts.Token), CancellationToken.None);
        this.workerReadyTcs.TrySetResult();
    }

    internal Task WaitForWorkerReadyAsync(CancellationToken cancellationToken = default)
        => this.workerReadyTcs.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Gracefully stops the worker runtime, waits briefly for in-flight commits, and releases all active leases
    /// so a rolling-restart successor can acquire them immediately.
    /// </summary>
    internal async Task StopWorkerAsync()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref this.workerCts, null);
        Volatile.Write(ref this.workerContext, null);

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Task? retryLoop = Interlocked.Exchange(ref this.recoveryRetryLoopTask, null);
        if (retryLoop is not null)
        {
            try
            {
                await retryLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await this.ReleaseAllOwnedInstancesAsync().ConfigureAwait(false);
        cts?.Dispose();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await this.disposeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        await this.StopWorkerAsync().ConfigureAwait(false);
        this.orchestrationConcurrency.Dispose();
        this.activityConcurrency.Dispose();
        this.disposeCts.Dispose();
    }

    async Task ReleaseAllOwnedInstancesAsync()
    {
        List<Task> releaseTasks = [];
        foreach (KeyValuePair<string, ActiveInstanceState> pair in this.activeInstances.ToArray())
        {
            if (this.activeInstances.TryRemove(pair.Key, out ActiveInstanceState? state))
            {
                releaseTasks.Add(this.ReleaseOwnedInstanceAsync(state));
            }
        }

        if (releaseTasks.Count > 0)
        {
            await Task.WhenAll(releaseTasks).ConfigureAwait(false);
        }
    }

    async Task ReleaseOwnedInstanceAsync(ActiveInstanceState state)
    {
        bool gateAcquired = false;
        try
        {
            gateAcquired = await state.TurnGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await state.AwaitPendingMetadataAsync().ConfigureAwait(false);
            string? leaseId = state.LeaseId;
            state.MarkFenced();

            if (!string.IsNullOrEmpty(leaseId))
            {
                using CancellationTokenSource releaseTimeout = new(TimeSpan.FromSeconds(5));
                await this.store.ReleaseLeaseAsync(state.InstanceBlobName, leaseId, releaseTimeout.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Error releasing lease for instance '{InstanceId}' during shutdown.", state.InstanceId);
        }
        finally
        {
            await state.DisposeSessionAndTimersAsync().ConfigureAwait(false);
            if (gateAcquired)
            {
                try
                {
                    state.TurnGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    void StartLeaseRenewal(ActiveInstanceState state)
    {
        TimeSpan renewalInterval = TimeSpan.FromTicks(this.options.LeaseDuration.Ticks / 3);
        if (renewalInterval < TimeSpan.FromSeconds(1))
        {
            renewalInterval = TimeSpan.FromSeconds(1);
        }

        state.StartLeaseRenewal(this.options.TimeProvider, renewalInterval, () => this.RenewLeaseOnceAsync(state));
    }

    async Task RenewLeaseOnceAsync(ActiveInstanceState state)
    {
        string? leaseId = state.LeaseId;
        if (state.IsFenced || string.IsNullOrEmpty(leaseId))
        {
            return;
        }

        try
        {
            CancellationToken token = this.workerCts?.Token ?? this.disposeCts.Token;
            bool renewed = await this.store.RenewLeaseAsync(state.InstanceBlobName, leaseId, token)
                .ConfigureAwait(false);
            if (!renewed)
            {
                this.logger.LogWarning(
                    "Lost lease '{LeaseId}' for orchestration instance '{InstanceId}'. Fencing local instance.",
                    leaseId,
                    state.InstanceId);
                await this.FenceInstanceAsync(state).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Worker is stopping.
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(
                ex,
                "Transient error renewing lease for orchestration instance '{InstanceId}'.",
                state.InstanceId);
        }
    }

    async Task FenceInstanceAsync(ActiveInstanceState state)
    {
        state.MarkFenced();
        this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(state.InstanceId, state));
        await state.DisposeSessionAndTimersAsync().ConfigureAwait(false);
    }

    static bool IsTerminal(OrchestrationRuntimeStatus status)
        => status is OrchestrationRuntimeStatus.Completed
            or OrchestrationRuntimeStatus.Failed
            or OrchestrationRuntimeStatus.Terminated;

    DateTimeOffset UtcNow() => this.options.TimeProvider.GetUtcNow();

    internal sealed class WorkerRuntimeContext(
        IDurableTaskFactory factory,
        IServiceProvider services,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory loggerFactory,
        IExceptionPropertiesProvider? exceptionPropertiesProvider)
    {
        public IDurableTaskFactory Factory { get; } = factory;

        public IServiceProvider Services { get; } = services;

        public DurableTaskWorkerOptions WorkerOptions { get; } = workerOptions;

        public ILoggerFactory LoggerFactory { get; } = loggerFactory;

        public IExceptionPropertiesProvider? ExceptionPropertiesProvider { get; } = exceptionPropertiesProvider;
    }

    internal sealed record PendingInboxItem(
        HistoryEvent Event,
        TaskCompletionSource? CommitTcs = null,
        bool RequireMetadataSync = false);

    internal sealed class ExtendedSessionHolder : IAsyncDisposable
    {
        readonly AsyncServiceScope scope;

        public ExtendedSessionHolder(AsyncServiceScope scope, TaskOrchestrationExecutor executor)
        {
            this.scope = scope;
            this.Executor = executor;
        }

        public TaskOrchestrationExecutor Executor { get; }

        public ValueTask DisposeAsync() => this.scope.DisposeAsync();
    }

    internal sealed class ActiveInstanceState
    {
        readonly List<ITimer> scheduledTimers = [];
        ITimer? leaseRenewalTimer;
        int renewingLease;
        int fenced;

        public ActiveInstanceState(
            string instanceId,
            string name,
            string version,
            string executionId,
            string? serializedInput,
            IReadOnlyDictionary<string, string>? tags,
            ParentInstanceInfo? parentInstance,
            DateTimeOffset createdAt,
            DateTimeOffset lastUpdatedAt,
            OrchestrationRuntimeStatus status,
            string leaseId,
            long appendOffset)
        {
            this.InstanceId = instanceId;
            this.InstanceBlobName = BlobNaming.InstanceBlobName(instanceId);
            this.ActiveBlobName = BlobNaming.ActiveBlobName(instanceId);
            this.Name = name;
            this.Version = version;
            this.ExecutionId = executionId;
            this.SerializedInput = serializedInput;
            this.Tags = tags ?? ImmutableDictionary<string, string>.Empty;
            this.ParentInstance = parentInstance;
            this.CreatedAt = createdAt;
            this.LastUpdatedAt = lastUpdatedAt;
            this.Status = status;
            this.LeaseId = leaseId;
            this.AppendOffset = appendOffset;

            if (status != OrchestrationRuntimeStatus.Pending)
            {
                this.StartedTcs.TrySetResult();
            }

            if (IsTerminal(status))
            {
                this.CompletedTcs.TrySetResult();
            }
        }

        public object SyncRoot { get; } = new();

        public SemaphoreSlim TurnGate { get; } = new(1, 1);

        public string InstanceId { get; }

        public string InstanceBlobName { get; }

        public string ActiveBlobName { get; }

        public string Name { get; set; }

        public string Version { get; set; }

        public string ExecutionId { get; set; }

        public string? SerializedInput { get; set; }

        public string? SerializedOutput { get; set; }

        public string? SerializedCustomStatus { get; set; }

        public TaskFailureDetails? FailureDetails { get; set; }

        public IReadOnlyDictionary<string, string> Tags { get; set; }

        public ParentInstanceInfo? ParentInstance { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset LastUpdatedAt { get; set; }

        public OrchestrationRuntimeStatus Status { get; set; }

        public string? LeaseId { get; set; }

        public long AppendOffset { get; set; }

        public List<HistoryEvent> History { get; } = [];

        public HashSet<string> ChildInstanceIds { get; } = new(StringComparer.Ordinal);

        public Queue<PendingInboxItem> Inbox { get; } = new();

        public ExtendedSessionHolder? ExtendedSession { get; set; }

        public bool IsTurnLoopScheduled { get; set; }

        public TaskCompletionSource StartedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CompletedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsFenced => Volatile.Read(ref this.fenced) != 0;

        public Task? PendingMetadataTask { get; set; }

        public void MarkFenced()
        {
            if (Interlocked.Exchange(ref this.fenced, 1) == 0)
            {
                this.LeaseId = null;
                List<TaskCompletionSource> waiters = [];
                lock (this.SyncRoot)
                {
                    while (this.Inbox.Count > 0)
                    {
                        PendingInboxItem item = this.Inbox.Dequeue();
                        if (item.CommitTcs is not null)
                        {
                            waiters.Add(item.CommitTcs);
                        }
                    }
                }

                BlobLeaseFencedException fencedEx = new($"Instance '{this.InstanceId}' lost its storage lease.");
                foreach (TaskCompletionSource waiter in waiters)
                {
                    waiter.TrySetException(fencedEx);
                }

                // Release any local completion waiters so they can fall back to polling storage.
                this.StartedTcs.TrySetCanceled();
                this.CompletedTcs.TrySetCanceled();
            }
        }

        public void StartLeaseRenewal(TimeProvider timeProvider, TimeSpan interval, Func<Task> renewAsync)
        {
            lock (this.SyncRoot)
            {
                this.leaseRenewalTimer?.Dispose();
                if (this.IsFenced)
                {
                    return;
                }

                this.leaseRenewalTimer = timeProvider.CreateTimer(
                    static stateObj =>
                    {
                        (ActiveInstanceState inst, Func<Task> renew) = ((ActiveInstanceState, Func<Task>))stateObj!;
                        if (inst.IsFenced || Interlocked.Exchange(ref inst.renewingLease, 1) != 0)
                        {
                            return;
                        }

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await renew().ConfigureAwait(false);
                            }
                            finally
                            {
                                Volatile.Write(ref inst.renewingLease, 0);
                            }
                        });
                    },
                    (this, renewAsync),
                    interval,
                    interval);
            }
        }

        public void TrackTimer(ITimer timer)
        {
            lock (this.SyncRoot)
            {
                if (this.IsFenced)
                {
                    timer.Dispose();
                    return;
                }

                this.scheduledTimers.Add(timer);
            }
        }

        public void UntrackAndDisposeTimer(ITimer timer)
        {
            lock (this.SyncRoot)
            {
                this.scheduledTimers.Remove(timer);
            }

            timer.Dispose();
        }

        public void CancelScheduledTimers()
        {
            List<ITimer> toDispose;
            lock (this.SyncRoot)
            {
                toDispose = [.. this.scheduledTimers];
                this.scheduledTimers.Clear();
            }

            foreach (ITimer timer in toDispose)
            {
                timer.Dispose();
            }
        }

        public async ValueTask DisposeExtendedSessionAsync()
        {
            ExtendedSessionHolder? session = this.ExtendedSession;
            this.ExtendedSession = null;
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeSessionAndTimersAsync()
        {
            ITimer? renewal;
            lock (this.SyncRoot)
            {
                renewal = this.leaseRenewalTimer;
                this.leaseRenewalTimer = null;
            }

            renewal?.Dispose();
            this.CancelScheduledTimers();
            await this.DisposeExtendedSessionAsync().ConfigureAwait(false);
        }

        public async Task AwaitPendingMetadataAsync()
        {
            Task? pending = this.PendingMetadataTask;
            if (pending is not null)
            {
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        public Dictionary<string, string> BuildBlobMetadata()
        {
            return BlobNaming.CreateBlobMetadata(
                this.InstanceId,
                this.Name,
                this.Version,
                this.ExecutionId,
                this.Status,
                this.CreatedAt,
                this.LastUpdatedAt,
                this.Tags);
        }

        public OrchestrationMetadata ToOrchestrationMetadata(bool includeInputsAndOutputs, DataConverter dataConverter)
        {
            return new OrchestrationMetadata(this.Name, this.InstanceId)
            {
                RuntimeStatus = this.Status,
                CreatedAt = this.CreatedAt,
                LastUpdatedAt = this.LastUpdatedAt,
                Tags = this.Tags,
                DataConverter = includeInputsAndOutputs ? dataConverter : null,
                SerializedInput = includeInputsAndOutputs ? this.SerializedInput : null,
                SerializedOutput = includeInputsAndOutputs ? this.SerializedOutput : null,
                SerializedCustomStatus = includeInputsAndOutputs ? this.SerializedCustomStatus : null,
                FailureDetails = includeInputsAndOutputs ? this.FailureDetails : null,
            };
        }
    }
}
