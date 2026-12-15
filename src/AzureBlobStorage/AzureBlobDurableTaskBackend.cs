// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Native, Core-free, gRPC-free Azure Blob Storage backend for Durable Task.
/// Stores each orchestration instance in a single per-instance Azure Append Blob (<c>instances/{id}.jsonl</c> by default)
/// with lightweight <c>active/pNNN/{id}/{executionId}</c> marker blobs for O(active) crash recovery, partition lease fencing,
/// and coalesced turn commits for minimal latency.
/// </summary>
public sealed partial class AzureBlobDurableTaskBackend : IAsyncDisposable
{
    readonly AzureBlobStorageOptions options;
    readonly IOrchestrationBlobStore store;
    readonly IHistoryLogSerializer serializer;
    readonly string instanceBlobExtension;
    readonly string? instanceBlobContentType;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly string workerId;
    readonly SemaphoreSlim orchestrationConcurrency;
    readonly SemaphoreSlim activityConcurrency;
    readonly SemaphoreSlim entityConcurrency;
    readonly SemaphoreSlim outboxDeliveryConcurrency;
    readonly ConcurrentDictionary<string, ActiveInstanceState> activeInstances = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<EntityInstanceId, ActiveEntityState> activeEntities = new();
    readonly ConcurrentDictionary<string, RecoveryRetryEntry> pendingRecoveryRetries = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<EntityInstanceId, RecoveryRetryEntry> pendingEntityRecoveryRetries = new();
    readonly ConcurrentDictionary<string, Task<bool>> inFlightRecoveries = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<EntityInstanceId, Task<bool>> inFlightEntityRecoveries = new();
    readonly ConcurrentDictionary<string, byte> instancesWithPendingOutboxRetry = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<EntityInstanceId, byte> entitiesWithPendingOutboxRetry = new();
    readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> localUploadedInboxBlobsByTarget = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> localUploadedInboxBlobTargets = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> inFlightInboxBlobs = new(StringComparer.Ordinal);
    readonly CancellationTokenSource disposeCts = new();
    readonly Lock containerInitLock = new();

    Task? containerInitTask;
    WorkerRuntimeContext? workerContext;
    CancellationTokenSource? workerCts;
    Task? recoveryRetryLoopTask;
    Task? entityTimerPollLoopTask;
    TaskCompletionSource workerReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int customSerializerEntityValidated;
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
        this.instanceBlobExtension = BlobNaming.ValidateFileExtension(this.serializer.FileExtension);
        this.instanceBlobContentType = BlobNaming.ValidateContentType(this.serializer.ContentType);
        if (this.serializer is not NdjsonHistoryLogSerializer)
        {
            ValidateCustomSerializerContract(this.serializer);
        }

        this.loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        this.logger = this.loggerFactory.CreateLogger<AzureBlobDurableTaskBackend>();
        this.workerId = !string.IsNullOrWhiteSpace(options.WorkerId)
            ? options.WorkerId
            : Guid.NewGuid().ToString("N");
        this.orchestrationConcurrency = new SemaphoreSlim(options.MaxConcurrentOrchestrations, options.MaxConcurrentOrchestrations);
        this.activityConcurrency = new SemaphoreSlim(options.MaxConcurrentActivities, options.MaxConcurrentActivities);
        this.entityConcurrency = new SemaphoreSlim(options.MaxConcurrentEntities, options.MaxConcurrentEntities);
        this.outboxDeliveryConcurrency = new SemaphoreSlim(options.MaxConcurrentOutboxDeliveries, options.MaxConcurrentOutboxDeliveries);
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
    /// Gets the count of currently cached active entities in memory.
    /// </summary>
    internal int ActiveEntityCount => this.activeEntities.Count;

    string GetInstanceBlobName(string instanceId)
        => BlobNaming.InstanceBlobName(instanceId, this.instanceBlobExtension);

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
                this.containerInitTask = this.InitializeHubStorageAsync(CancellationToken.None);
            }

            initTask = this.containerInitTask;
        }

        return initTask.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Attaches the in-process worker execution runtime, acquires available partition leases, runs startup
    /// crash recovery over owned partitions, and starts background rebalance, inbox, idle-eviction, and recovery loops.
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

        try
        {
            await this.EnsureContainerExistsAsync(linkedCts.Token).ConfigureAwait(false);
            await this.StartWorkerPresenceAsync(linkedCts.Token).ConfigureAwait(false);
            await this.RebalancePartitionsOnceAsync(linkedCts.Token).ConfigureAwait(false);

            this.partitionRebalanceLoopTask = Task.Run(() => this.RunPartitionRebalanceLoopAsync(linkedCts.Token), CancellationToken.None);
            this.inboxPollLoopTask = Task.Run(() => this.RunInboxPollLoopAsync(linkedCts.Token), CancellationToken.None);
            this.entityTimerPollLoopTask = Task.Run(() => this.RunEntityTimerPollLoopAsync(linkedCts.Token), CancellationToken.None);
            this.idleEvictionLoopTask = Task.Run(() => this.RunIdleEvictionLoopAsync(linkedCts.Token), CancellationToken.None);
            this.recoveryRetryLoopTask = Task.Run(() => this.RunRecoveryRetryLoopAsync(linkedCts.Token), CancellationToken.None);
            if (this.options.AutoPurge.IsEnabled)
            {
                this.autoPurgeQueueLoopTask = Task.Run(() => this.RunAutoPurgeQueueLoopAsync(linkedCts.Token), CancellationToken.None);
                this.autoPurgeSweepLoopTask = Task.Run(() => this.RunAutoPurgeSweepLoopAsync(linkedCts.Token), CancellationToken.None);
            }

            this.workerReadyTcs.TrySetResult();
        }
        catch (Exception ex)
        {
            this.workerReadyTcs.TrySetException(ex);
            throw;
        }
    }

    internal Task WaitForWorkerReadyAsync(CancellationToken cancellationToken = default)
        => this.workerReadyTcs.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Gracefully stops the worker runtime, waits briefly for in-flight commits, and releases all owned partition
    /// leases so another worker can take over immediately.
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

        Task?[] bgTasks =
        [
            Interlocked.Exchange(ref this.partitionRebalanceLoopTask, null),
            Interlocked.Exchange(ref this.inboxPollLoopTask, null),
            Interlocked.Exchange(ref this.entityTimerPollLoopTask, null),
            Interlocked.Exchange(ref this.idleEvictionLoopTask, null),
            Interlocked.Exchange(ref this.recoveryRetryLoopTask, null),
            Interlocked.Exchange(ref this.autoPurgeQueueLoopTask, null),
            Interlocked.Exchange(ref this.autoPurgeSweepLoopTask, null),
        ];

        foreach (Task? bgTask in bgTasks)
        {
            if (bgTask is not null)
            {
                try
                {
                    await bgTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        this.ClearAutoPurgeQueue();
        await this.ReleaseAllOwnedPartitionsAsync(releaseLeasesInStorage: true).ConfigureAwait(false);
        await this.StopWorkerPresenceAsync().ConfigureAwait(false);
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
        this.entityConcurrency.Dispose();
        this.outboxDeliveryConcurrency.Dispose();
        this.inboxWakeSignal.Dispose();
        this.entityTimerWakeSignal.Dispose();
        this.purgeQueueWakeSignal.Dispose();
        this.purgeSweepWakeSignal.Dispose();
        this.disposeCts.Dispose();
    }

    async Task FenceInstanceAsync(ActiveInstanceState state)
    {
        state.MarkFenced();
        this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(state.InstanceId, state));
        await state.DisposeSessionAndTimersAsync().ConfigureAwait(false);
    }

    async Task FenceAndScheduleRecoveryAsync(ActiveInstanceState state)
    {
        await this.FenceInstanceAsync(state).ConfigureAwait(false);
        this.ScheduleRecoveryRetry(state.InstanceId, isErrorFailure: true);
    }

    void ScheduleRecoveryRetry(string instanceId, bool isErrorFailure)
    {
        DateTimeOffset now = this.UtcNow();
        this.pendingRecoveryRetries.AddOrUpdate(
            instanceId,
            _ => isErrorFailure
                ? new RecoveryRetryEntry(1, now + this.options.RecoveryRetryInterval)
                : new RecoveryRetryEntry(0, now + this.options.RecoveryRetryInterval),
            (_, existing) =>
            {
                if (!isErrorFailure)
                {
                    return new RecoveryRetryEntry(0, now + this.options.RecoveryRetryInterval);
                }

                int nextFailures = existing.ConsecutiveErrors + 1;
                double multiplier = Math.Pow(2, Math.Min(nextFailures - 1, 5));
                TimeSpan delay = TimeSpan.FromTicks((long)(this.options.RecoveryRetryInterval.Ticks * multiplier));
                return new RecoveryRetryEntry(nextFailures, now + delay);
            });
    }

    internal sealed record RecoveryRetryEntry(int ConsecutiveErrors, DateTimeOffset NextAttemptAt);

    static void ValidateCustomSerializerContract(IHistoryLogSerializer customSerializer)
    {
        // U14 & V10: Verify custom IHistoryLogSerializer implementations round-trip ALL required durability properties
        // (OutboxMessages, ProcessedMessageIds, AcknowledgedOutboxMessageIds, CustomStatus set/clear, IsUnprocessedInput)
        // AND safely detect/resynchronize truncated multi-chunk tails.
        DateTimeOffset probeTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        HistoryLogBatch probe1 = new(
            [new OrchestratorStartedEvent(-1, probeTime), new OrchestratorCompletedEvent(-1, probeTime)],
            CustomStatus: "\"working\"",
            HasCustomStatusUpdate: true,
            IsUnprocessedInput: false)
        {
            OutboxMessages =
            [
                new OutboxMessageRecord(
                    "probe-outbox-1",
                    MessageKinds.RaiseEvent,
                    "probe-target",
                    TargetExecutionId: "exec-t",
                    Event: new EventRaisedEvent(-1, probeTime, "Probe", "\"ok\"")),
            ],
            ProcessedMessageIds = ["probe-in-1"],
            AcknowledgedOutboxMessageIds = ["probe-ack-1"],
        };
        HistoryLogBatch probe2 = new(
            [new EventRaisedEvent(-1, probeTime, "PreStart", "\"p\"")],
            CustomStatus: null,
            HasCustomStatusUpdate: true,
            IsUnprocessedInput: true);

        ReadOnlyMemory<byte> encoded1 = customSerializer.Serialize(probe1);
        ReadOnlyMemory<byte> encoded2 = customSerializer.Serialize(probe2);
        byte[] combined = new byte[encoded1.Length + encoded2.Length];
        encoded1.Span.CopyTo(combined);
        encoded2.Span.CopyTo(combined.AsSpan(encoded1.Length));

        IReadOnlyList<HistoryLogBatch> decoded = customSerializer.Deserialize(combined, out bool cleanTruncated);
        if (cleanTruncated
            || decoded.Count != 2
            || decoded[0].Events.Count != 2
            || decoded[0].Events[0] is not OrchestratorStartedEvent
            || decoded[0].Events[1] is not OrchestratorCompletedEvent
            || decoded[1].Events.Count != 1
            || decoded[1].Events[0] is not EventRaisedEvent { Name: "PreStart" }
            || !decoded[0].HasCustomStatusUpdate
            || !string.Equals(decoded[0].CustomStatus, "\"working\"", StringComparison.Ordinal)
            || decoded[0].IsUnprocessedInput
            || decoded[0].OutboxMessages is not { Count: 1 }
            || !string.Equals(decoded[0].OutboxMessages![0].MessageId, "probe-outbox-1", StringComparison.Ordinal)
            || !string.Equals(decoded[0].OutboxMessages![0].TargetInstanceId, "probe-target", StringComparison.Ordinal)
            || decoded[0].OutboxMessages![0].Event is not EventRaisedEvent
            || decoded[0].ProcessedMessageIds is not { Count: 1 }
            || !string.Equals(decoded[0].ProcessedMessageIds![0], "probe-in-1", StringComparison.Ordinal)
            || decoded[0].AcknowledgedOutboxMessageIds is not { Count: 1 }
            || !string.Equals(decoded[0].AcknowledgedOutboxMessageIds![0], "probe-ack-1", StringComparison.Ordinal)
            || !decoded[1].HasCustomStatusUpdate
            || decoded[1].CustomStatus is not null
            || !decoded[1].IsUnprocessedInput)
        {
            throw new InvalidOperationException(
                $"Custom IHistoryLogSerializer '{customSerializer.GetType().FullName}' does not round-trip required " +
                "HistoryLogBatch durability properties (Events, CustomStatus, HasCustomStatusUpdate, IsUnprocessedInput, " +
                "OutboxMessages, ProcessedMessageIds, and AcknowledgedOutboxMessageIds).");
        }

        // Verify truncated-tail detection + recovery marker resynchronization at BOTH midpoint AND 1-byte-short frame end (V10 & W10).
        if (encoded2.Length > 1)
        {
            int[] cutOffsets = encoded2.Length > 2
                ? [Math.Max(1, encoded2.Length / 2), encoded2.Length - 1]
                : [1];

            foreach (int cutOffset in cutOffsets)
            {
                ReadOnlyMemory<byte> truncated = combined.AsMemory(0, encoded1.Length + cutOffset);
                IReadOnlyList<HistoryLogBatch> partialDecoded = customSerializer.Deserialize(truncated, out bool hasTruncatedTail);
                if (!hasTruncatedTail || partialDecoded.Count != 1)
                {
                    throw new InvalidOperationException(
                        $"Custom IHistoryLogSerializer '{customSerializer.GetType().FullName}' must report hasTruncatedTail=true " +
                        "when a frame is truncated mid-write so crash recovery can heal partial multi-chunk appends safely.");
                }

                ReadOnlyMemory<byte> marker = customSerializer.GetTruncatedTailRecoveryMarker();
                byte[] healed = new byte[truncated.Length + marker.Length + encoded2.Length];
                truncated.Span.CopyTo(healed);
                marker.Span.CopyTo(healed.AsSpan(truncated.Length));
                encoded2.Span.CopyTo(healed.AsSpan(truncated.Length + marker.Length));

                IReadOnlyList<HistoryLogBatch> healedDecoded = customSerializer.Deserialize(healed, out bool healedTruncated);
                if (healedTruncated || healedDecoded.Count != 2)
                {
                    throw new InvalidOperationException(
                        $"Custom IHistoryLogSerializer '{customSerializer.GetType().FullName}' failed to resynchronize after " +
                        "appending GetTruncatedTailRecoveryMarker() following a truncated multi-chunk tail.");
                }
            }
        }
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
        bool RequireMetadataSync = false,
        string? MessageId = null);

    internal sealed record PendingFlushRecord(
        HistoryLogBatch Batch,
        ReadOnlyMemory<byte> SerializedBytes,
        int EstimatedBlocks,
        List<TaskCompletionSource> Waiters,
        List<OutboxMessageRecord> OutboxMessages,
        OrchestrationRuntimeStatus StatusAfterTurn,
        bool RequireMetadataSync,
        bool IsTerminal,
        DateTimeOffset CommitTime,
        string? SerializedOutput = null,
        TaskFailureDetails? FailureDetails = null,
        string? SerializedCustomStatus = null,
        bool HasCustomStatusUpdate = false);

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
        const int MaxRecentProcessedMessageIds = 4096;

        readonly List<ITimer> scheduledTimers = [];
        readonly Queue<string> processedMessageIdOrder = new();
        ExtendedSessionHolder? extendedSession;
        TaskCompletionSource flushProgressTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int inFlightActivities;
        int flushInFlight;
        int fenced;
        int terminalFinalized;

        public ActiveInstanceState(
            int partitionId,
            long partitionEpoch,
            string instanceId,
            string instanceBlobName,
            string name,
            string version,
            string executionId,
            string? serializedInput,
            IReadOnlyDictionary<string, string>? tags,
            ParentInstanceInfo? parentInstance,
            DateTimeOffset createdAt,
            DateTimeOffset lastUpdatedAt,
            OrchestrationRuntimeStatus status,
            string etag,
            long appendOffset,
            int committedBlockCount,
            string? activeBlobETag = null,
            OrchestrationRuntimeStatus? initialCommittedStatus = null)
        {
            this.PartitionId = partitionId;
            this.PartitionEpoch = partitionEpoch;
            this.InstanceId = instanceId;
            this.InstanceBlobName = instanceBlobName;
            this.ActiveBlobName = BlobNaming.ActiveBlobName(partitionId, instanceId, executionId);
            this.ActiveBlobETag = activeBlobETag;
            this.Name = name;
            this.Version = version;
            this.ExecutionId = executionId;
            this.SerializedInput = serializedInput;
            this.Tags = tags ?? ImmutableDictionary<string, string>.Empty;
            this.ParentInstance = parentInstance;
            this.CreatedAt = createdAt;
            this.LastUpdatedAt = lastUpdatedAt;
            this.CommittedLastUpdatedAt = lastUpdatedAt;
            this.Status = status;
            this.CommittedStatus = initialCommittedStatus ?? status;
            this.ETag = etag;
            this.AppendOffset = appendOffset;
            this.CommittedBlockCount = committedBlockCount;

            if (this.CommittedStatus != OrchestrationRuntimeStatus.Pending)
            {
                this.StartedTcs.TrySetResult();
            }

            if (IsTerminal(this.CommittedStatus))
            {
                this.CompletedTcs.TrySetResult();
            }
        }

        public object SyncRoot { get; } = new();

        public SemaphoreSlim TurnGate { get; } = new(1, 1);

        public SemaphoreSlim FlushGate { get; } = new(1, 1);

        public int PartitionId { get; }

        public long PartitionEpoch { get; set; }

        public string InstanceId { get; }

        public string InstanceBlobName { get; }

        public string ActiveBlobName { get; set; }

        public string? ActiveBlobETag { get; set; }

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

        public DateTimeOffset CommittedLastUpdatedAt { get; set; }

        public OrchestrationRuntimeStatus Status { get; set; }

        public OrchestrationRuntimeStatus CommittedStatus { get; set; }

        public string? CommittedOutput { get; set; }

        public string? CommittedCustomStatus { get; set; }

        public TaskFailureDetails? CommittedFailureDetails { get; set; }

        public string ETag { get; set; }

        public long AppendOffset { get; set; }

        public int CommittedBlockCount { get; set; }

        public long PendingEstimatedBytes { get; set; }

        public int PendingEstimatedBlocks { get; set; }

        public bool IsEvicted { get; set; }

        public int InFlightActivities => Volatile.Read(ref this.inFlightActivities);

        public void IncrementInFlightActivities() => Interlocked.Increment(ref this.inFlightActivities);

        public void DecrementInFlightActivities() => Interlocked.Decrement(ref this.inFlightActivities);

        public bool IsFlushInFlight
        {
            get => Volatile.Read(ref this.flushInFlight) != 0;
            set => Volatile.Write(ref this.flushInFlight, value ? 1 : 0);
        }

        public bool IsTerminalFinalized => Volatile.Read(ref this.terminalFinalized) != 0;

        public void MarkTerminalFinalized() => Volatile.Write(ref this.terminalFinalized, 1);

        public List<HistoryEvent> History { get; } = [];

        public HashSet<string> ChildInstanceIds { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ProcessedMessageIds { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, TaskCompletionSource> InFlightMessageWaiters { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string>? CarriedProcessedMessageIds { get; set; }

        public long NextOutboxSequence { get; set; } = 1;

        public DateTimeOffset LastOutboxTimestampUtc { get; set; }

        public DateTimeOffset? OutboxAckPendingSinceUtc { get; set; }

        public DateTimeOffset AllocateMonotonicOutboxTimestamp(DateTimeOffset now)
        {
            DateTimeOffset next = now > this.LastOutboxTimestampUtc
                ? now
                : this.LastOutboxTimestampUtc.AddTicks(1);
            this.LastOutboxTimestampUtc = next;
            return next;
        }

        public Queue<PendingInboxItem> Inbox { get; } = new();

        public Queue<PendingFlushRecord> PendingFlushes { get; } = new();

        public ConcurrentDictionary<string, OutboxMessageRecord> UndeliveredOutbox { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<string> PendingOutboxAcks { get; } = new();

        public int CommittedHistoryCount { get; set; }

        public bool IsFlushLoopScheduled { get; set; }

        public bool IsOutboxLoopScheduled { get; set; }

        public bool IsAwaitingScheduledStart { get; set; }

        public ExecutionStartedEvent? PendingScheduledStart { get; set; }

        public List<PendingInboxItem> PreStartBuffer { get; } = [];

        public ExtendedSessionHolder? ExtendedSession
        {
            get => Volatile.Read(ref this.extendedSession);
            set => Volatile.Write(ref this.extendedSession, value);
        }

        public bool IsTurnLoopScheduled { get; set; }

        public TaskCompletionSource StartedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CompletedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsFenced => Volatile.Read(ref this.fenced) != 0;

        public Task? PendingMetadataTask { get; set; }

        public Task GetFlushProgressTaskLocked() => this.flushProgressTcs.Task;

        public void SignalFlushProgress()
        {
            TaskCompletionSource previous;
            lock (this.SyncRoot)
            {
                previous = this.flushProgressTcs;
                this.flushProgressTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            previous.TrySetResult();
        }

        public List<string>? DrainPendingOutboxAcks()
        {
            if (this.PendingOutboxAcks.IsEmpty)
            {
                return null;
            }

            List<string> acks = [];
            while (this.PendingOutboxAcks.TryDequeue(out string? id))
            {
                acks.Add(id);
            }

            return acks.Count > 0 ? acks : null;
        }

        public bool HasUnflushedWork
        {
            get
            {
                if (this.IsFlushInFlight || !this.UndeliveredOutbox.IsEmpty)
                {
                    return true;
                }

                lock (this.SyncRoot)
                {
                    return this.PendingFlushes.Count > 0;
                }
            }
        }

        public void ResetProcessedMessageIds(IEnumerable<string> messageIds)
        {
            // U05: Clear BOTH the hash set and FIFO eviction queue together so reloading never desyncs or evicts reloaded IDs.
            this.ProcessedMessageIds.Clear();
            this.processedMessageIdOrder.Clear();
            foreach (string id in messageIds)
            {
                this.RecordProcessedMessageId(id);
            }
        }

        public void RecordProcessedMessageId(string messageId)
        {
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }

            if (this.ProcessedMessageIds.Add(messageId))
            {
                this.processedMessageIdOrder.Enqueue(messageId);
                while (this.processedMessageIdOrder.Count > MaxRecentProcessedMessageIds)
                {
                    string oldest = this.processedMessageIdOrder.Dequeue();
                    this.ProcessedMessageIds.Remove(oldest);
                }
            }
        }

        public List<string> SnapshotRecentProcessedMessageIds() => [.. this.processedMessageIdOrder];

        public void MarkFenced()
        {
            if (Interlocked.Exchange(ref this.fenced, 1) == 0)
            {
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

                    while (this.PendingFlushes.Count > 0)
                    {
                        PendingFlushRecord flush = this.PendingFlushes.Dequeue();
                        waiters.AddRange(flush.Waiters);
                    }

                    this.PendingEstimatedBytes = 0;
                    this.PendingEstimatedBlocks = 0;

                    foreach (PendingInboxItem item in this.PreStartBuffer)
                    {
                        if (item.CommitTcs is not null)
                        {
                            waiters.Add(item.CommitTcs);
                        }
                    }

                    foreach (TaskCompletionSource inFlight in this.InFlightMessageWaiters.Values)
                    {
                        waiters.Add(inFlight);
                    }

                    this.InFlightMessageWaiters.Clear();
                    this.PreStartBuffer.Clear();
                    this.IsAwaitingScheduledStart = false;
                    this.PendingScheduledStart = null;
                }

                BlobLeaseFencedException fencedEx = new($"Instance '{this.InstanceId}' was fenced.");
                foreach (TaskCompletionSource waiter in waiters)
                {
                    waiter.TrySetException(fencedEx);
                }

                this.SignalFlushProgress();

                // Release any local completion waiters so they can fall back to polling storage.
                this.StartedTcs.TrySetCanceled();
                this.CompletedTcs.TrySetCanceled();
            }
        }

        public async Task EvictHistoryAndSessionAsync()
        {
            await this.AwaitPendingMetadataAsync().ConfigureAwait(false);
            await this.DisposeExtendedSessionAsync().ConfigureAwait(false);
            this.History.Clear();
            this.History.TrimExcess();
            this.IsEvicted = true;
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
            ExtendedSessionHolder? session = Interlocked.Exchange(ref this.extendedSession, null);
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeSessionAndTimersAsync()
        {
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
                this.CommittedStatus,
                this.CreatedAt,
                this.CommittedLastUpdatedAt,
                this.Tags,
                this.PartitionEpoch);
        }

        public OrchestrationMetadata ToOrchestrationMetadata(bool includeInputsAndOutputs, DataConverter dataConverter)
        {
            return new OrchestrationMetadata(this.Name, this.InstanceId)
            {
                RuntimeStatus = this.CommittedStatus,
                CreatedAt = this.CreatedAt,
                LastUpdatedAt = this.CommittedLastUpdatedAt,
                Tags = this.Tags,
                DataConverter = includeInputsAndOutputs ? dataConverter : null,
                SerializedInput = includeInputsAndOutputs ? this.SerializedInput : null,
                SerializedOutput = includeInputsAndOutputs ? this.CommittedOutput : null,
                SerializedCustomStatus = includeInputsAndOutputs ? this.CommittedCustomStatus : null,
                FailureDetails = includeInputsAndOutputs ? this.CommittedFailureDetails : null,
            };
        }
    }
}
