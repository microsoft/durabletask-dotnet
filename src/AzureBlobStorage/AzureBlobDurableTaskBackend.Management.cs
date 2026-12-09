// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    /// <summary>
    /// Creates and starts a new orchestration instance.
    /// When the worker is active in-process and no future <paramref name="scheduledStartTime"/> is specified,
    /// Turn 1 is executed immediately and coalesced with <see cref="ExecutionStartedEvent"/> into a single
    /// <c>AppendBlock</c> commit for minimal latency.
    /// </summary>
    internal async Task<string> CreateOrchestrationCoreAsync(
        string name,
        string? version,
        string instanceId,
        string? serializedInput,
        IReadOnlyDictionary<string, string>? tags,
        DateTimeOffset? scheduledStartTime,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses,
        ParentInstanceInfo? parentInstance,
        TraceContext? parentTraceContext,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset now = this.UtcNow();
        string executionId = Guid.NewGuid().ToString("N");
        string normalizedVersion = version ?? string.Empty;
        string instanceBlobName = BlobNaming.InstanceBlobName(instanceId);
        string activeBlobName = BlobNaming.ActiveBlobName(instanceId);

        Dictionary<string, string> pendingMetadata = BlobNaming.CreateBlobMetadata(
            instanceId,
            name,
            normalizedVersion,
            executionId,
            OrchestrationRuntimeStatus.Pending,
            now,
            now,
            tags);

        string? leasedId = null;
        bool createdFresh = false;

        try
        {
            await this.store.CreateAppendBlobAsync(
                instanceBlobName,
                pendingMetadata,
                leaseId: null,
                ifNoneMatch: true,
                cancellationToken).ConfigureAwait(false);
            createdFresh = true;
        }
        catch (BlobAlreadyExistsException)
        {
            // Instance blob already exists: check deduplication rules and reset under lease if permitted.
            leasedId = await this.ValidateDedupeAndResetExistingAsync(
                instanceId,
                instanceBlobName,
                pendingMetadata,
                dedupeStatuses,
                cancellationToken).ConfigureAwait(false);
        }

        ExecutionStartedEvent startedEvent = new(
            EventId: -1,
            Timestamp: now,
            Name: name,
            Version: normalizedVersion,
            Input: serializedInput,
            OrchestrationInstance: new OrchestrationInstance(instanceId, executionId),
            ParentInstance: parentInstance,
            ScheduledStartTimestamp: scheduledStartTime,
            ParentTraceContext: parentTraceContext,
            Tags: tags);

        ActiveMarkerPayload seedPayload = new(
            ExecutionId: executionId,
            PendingStart: startedEvent,
            CarryoverEvents: null,
            IsContinueAsNewSeed: false);
        ReadOnlyMemory<byte> seedBytes = NdjsonHistoryLogSerializer.SerializeActiveMarker(seedPayload);

        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null)
        {
            // Cold / client-only scheduling: persist active/{id} seed and release any reset lease so a worker picks it up.
            await this.store.UploadBlockBlobAsync(activeBlobName, seedBytes, metadata: null, cancellationToken)
                .ConfigureAwait(false);

            if (leasedId is not null)
            {
                await this.store.ReleaseLeaseAsync(instanceBlobName, leasedId, cancellationToken).ConfigureAwait(false);
            }

            return instanceId;
        }

        // Hot in-process path: write active/{id} crash-recovery seed and acquire lease in parallel.
        Task uploadActiveTask = this.store.UploadBlockBlobAsync(activeBlobName, seedBytes, metadata: null, cancellationToken);
        Task<string?> acquireLeaseTask = leasedId is not null
            ? Task.FromResult<string?>(leasedId)
            : this.store.TryAcquireLeaseAsync(instanceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken);

        await Task.WhenAll(uploadActiveTask, acquireLeaseTask).ConfigureAwait(false);
        string? leaseId = acquireLeaseTask.Result;

        if (leaseId is null)
        {
            // Another process acquired the lease concurrently; active/{id} is written so recovery will handle it.
            this.pendingRecoveryRetries[instanceId] = 0;
            return instanceId;
        }

        ActiveInstanceState state = new(
            instanceId,
            name,
            normalizedVersion,
            executionId,
            serializedInput,
            tags,
            parentInstance,
            createdAt: now,
            lastUpdatedAt: now,
            status: OrchestrationRuntimeStatus.Pending,
            leaseId: leaseId,
            appendOffset: 0);

        // Replace any stale terminal or fenced entry.
        this.activeInstances[instanceId] = state;
        this.StartLeaseRenewal(state);

        if (scheduledStartTime is { } startAt && startAt > now)
        {
            this.ScheduleDelayedStart(state, executionId, startAt, startedEvent, carryoverEvents: null, additionalInputs: null);
            return instanceId;
        }

        // Coalesced Turn 1: execute Turn 1 directly and commit ExecutionStarted + Turn 1 decisions in ONE AppendBlockAsync.
        await state.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (createdFresh || state.AppendOffset == 0)
            {
                List<PendingInboxItem> turn1Items = [new PendingInboxItem(startedEvent)];
                await this.ExecuteAndCommitTurnLockedAsync(state, turn1Items, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            state.TurnGate.Release();
        }

        // If any events arrived during Turn 1 (e.g., fast activity completion), drain them.
        this.TriggerTurnLoop(state);
        return instanceId;
    }

    async Task<string> ValidateDedupeAndResetExistingAsync(
        string instanceId,
        string instanceBlobName,
        Dictionary<string, string> pendingMetadata,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses,
        CancellationToken cancellationToken)
    {
        OrchestrationRuntimeStatus existingStatus;
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? ownedState) && !ownedState.IsFenced)
        {
            existingStatus = ownedState.Status;
        }
        else
        {
            BlobPropertiesData? existingProps = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (existingProps is null)
            {
                // Race: deleted concurrently; create fresh and acquire lease.
                await this.store.CreateAppendBlobAsync(
                    instanceBlobName,
                    pendingMetadata,
                    leaseId: null,
                    ifNoneMatch: false,
                    cancellationToken).ConfigureAwait(false);
                string? newLease = await this.store
                    .TryAcquireLeaseAsync(instanceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
                    .ConfigureAwait(false);
                return newLease ?? throw new OrchestrationAlreadyExistsException(
                    $"An orchestration instance with ID '{instanceId}' is currently leased by another process.");
            }

            existingStatus = BlobNaming.TryReadMetadataSummary(existingProps.Metadata, out InstanceMetadataSummary? summary)
                ? summary.Status
                : OrchestrationRuntimeStatus.Running;
        }

        if (ShouldDedupe(existingStatus, dedupeStatuses))
        {
            throw new OrchestrationAlreadyExistsException(
                $"An orchestration instance with ID '{instanceId}' already exists with status '{existingStatus}'.");
        }

        // Overwriting is permitted: reuse local lease if owned, otherwise acquire lease on the existing blob.
        string? leaseId = null;
        if (this.activeInstances.TryRemove(instanceId, out ActiveInstanceState? previousOwned))
        {
            await previousOwned.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await previousOwned.AwaitPendingMetadataAsync().ConfigureAwait(false);
                leaseId = previousOwned.LeaseId;
                previousOwned.MarkFenced();
                await previousOwned.DisposeSessionAndTimersAsync().ConfigureAwait(false);
            }
            finally
            {
                previousOwned.TurnGate.Release();
            }
        }

        leaseId ??= await this.store
            .TryAcquireLeaseAsync(instanceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
            .ConfigureAwait(false);

        if (leaseId is null)
        {
            throw new OrchestrationAlreadyExistsException(
                $"An orchestration instance with ID '{instanceId}' is currently active and leased by another process.");
        }

        await this.store.CreateAppendBlobAsync(
            instanceBlobName,
            pendingMetadata,
            leaseId,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        return leaseId;
    }

    static bool ShouldDedupe(
        OrchestrationRuntimeStatus existingStatus,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses)
    {
        if (dedupeStatuses is not null)
        {
            return dedupeStatuses.Contains(existingStatus);
        }

        return !IsTerminal(existingStatus);
    }

    internal async Task RaiseEventCoreAsync(
        string instanceId,
        string eventName,
        string? serializedPayload,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        EventRaisedEvent raisedEvent = new(-1, this.UtcNow(), eventName, serializedPayload);

        if (await this.TryEnqueueHotEventAsync(instanceId, raisedEvent, requireMetadataSync: false, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        await this.AppendColdUnprocessedEventAsync(instanceId, raisedEvent, cancellationToken).ConfigureAwait(false);
    }

    internal async Task TerminateInstanceCoreAsync(
        string instanceId,
        string? serializedOutput,
        bool recursive,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyCollection<string>? childrenToTerminate = null;
        if (recursive)
        {
            childrenToTerminate = await this.GetChildInstanceIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        ExecutionTerminatedEvent terminatedEvent = new(-1, this.UtcNow(), serializedOutput, recursive);
        if (!await this.TryEnqueueHotEventAsync(instanceId, terminatedEvent, requireMetadataSync: true, cancellationToken)
            .ConfigureAwait(false))
        {
            await this.AppendColdUnprocessedEventAsync(instanceId, terminatedEvent, cancellationToken)
                .ConfigureAwait(false);
        }

        if (childrenToTerminate is { Count: > 0 })
        {
            foreach (string childId in childrenToTerminate)
            {
                await this.TerminateInstanceCoreAsync(childId, serializedOutput, recursive: true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    internal async Task SuspendInstanceCoreAsync(
        string instanceId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        ExecutionSuspendedEvent suspendedEvent = new(-1, this.UtcNow(), reason);

        if (await this.TryEnqueueHotEventAsync(instanceId, suspendedEvent, requireMetadataSync: true, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        await this.AppendColdUnprocessedEventAsync(instanceId, suspendedEvent, cancellationToken).ConfigureAwait(false);
    }

    internal async Task ResumeInstanceCoreAsync(
        string instanceId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        ExecutionResumedEvent resumedEvent = new(-1, this.UtcNow(), reason);

        if (await this.TryEnqueueHotEventAsync(instanceId, resumedEvent, requireMetadataSync: true, cancellationToken)
            .ConfigureAwait(false))
        {
            return;
        }

        await this.AppendColdUnprocessedEventAsync(instanceId, resumedEvent, cancellationToken).ConfigureAwait(false);
    }

    async Task<bool> TryEnqueueHotEventAsync(
        string instanceId,
        HistoryEvent historyEvent,
        bool requireMetadataSync,
        CancellationToken cancellationToken)
    {
        if (!this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? state))
        {
            return false;
        }

        TaskCompletionSource commitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (state.SyncRoot)
        {
            if (state.IsFenced)
            {
                return false;
            }

            if (IsTerminal(state.Status))
            {
                return true;
            }

            state.Inbox.Enqueue(new PendingInboxItem(historyEvent, commitTcs, requireMetadataSync));
        }

        this.TriggerTurnLoop(state);

        try
        {
            await commitTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (BlobLeaseFencedException)
        {
            return false;
        }
    }

    async Task AppendColdUnprocessedEventAsync(
        string instanceId,
        HistoryEvent historyEvent,
        CancellationToken cancellationToken)
    {
        string instanceBlobName = BlobNaming.InstanceBlobName(instanceId);
        BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
            .ConfigureAwait(false);
        if (props is null)
        {
            return;
        }

        if (BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? summary)
            && IsTerminal(summary.Status))
        {
            return;
        }

        string? leaseId = await this.store
            .TryAcquireLeaseAsync(instanceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
            .ConfigureAwait(false);
        if (leaseId is null)
        {
            return;
        }

        try
        {
            BlobPropertiesData? refreshedProps = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (refreshedProps is null)
            {
                return;
            }

            if (BlobNaming.TryReadMetadataSummary(refreshedProps.Metadata, out InstanceMetadataSummary? refreshedSummary)
                && IsTerminal(refreshedSummary.Status))
            {
                return;
            }

            HistoryLogBatch batch = new([historyEvent], IsUnprocessedInput: true);
            ReadOnlyMemory<byte> bytes = this.serializer.Serialize(batch);
            await this.store.AppendBytesAsync(
                instanceBlobName,
                bytes,
                leaseId,
                refreshedProps.ContentLength,
                this.options.MaxAppendBlockSizeBytes,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await this.store.ReleaseLeaseAsync(instanceBlobName, leaseId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<OrchestrationMetadata?> GetInstanceCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? ownedState) && !ownedState.IsFenced)
        {
            return ownedState.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        string instanceBlobName = BlobNaming.InstanceBlobName(instanceId);

        if (!includeInputsAndOutputs)
        {
            BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (props is null || !BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? summary))
            {
                return null;
            }

            return summary.ToOrchestrationMetadata();
        }

        return await this.ReadFullOrchestrationMetadataFromBlobAsync(
            instanceId,
            instanceBlobName,
            dataConverter,
            cancellationToken).ConfigureAwait(false);
    }

    async Task<OrchestrationMetadata?> ReadFullOrchestrationMetadataFromBlobAsync(
        string instanceId,
        string instanceBlobName,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        BlobDownloadData? download = await this.store.DownloadAsync(instanceBlobName, cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            return null;
        }

        BlobNaming.TryReadMetadataSummary(download.Metadata, out InstanceMetadataSummary? summary);
        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(download.Content, out _);
        ReconstructedLogState state = ReconstructFromBatches(batches);

        ExecutionStartedEvent? started = state.ExecutionStarted;
        if (started is null)
        {
            // Pending instance whose Turn 1 has not committed yet: check active/{id} for serialized input.
            BlobDownloadData? activeBlob = await this.store.DownloadAsync(
                BlobNaming.ActiveBlobName(instanceId),
                cancellationToken).ConfigureAwait(false);
            ActiveMarkerPayload? activePayload = activeBlob is not null
                ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(activeBlob.Content)
                : null;
            started = activePayload?.PendingStart;
        }

        string name = started?.Name ?? summary?.Name ?? string.Empty;
        OrchestrationRuntimeStatus status = state.ExecutionCompleted?.OrchestrationStatus
            ?? (state.IsSuspended ? OrchestrationRuntimeStatus.Suspended : (started is not null && state.CommittedEvents.Count > 0 ? OrchestrationRuntimeStatus.Running : summary?.Status ?? OrchestrationRuntimeStatus.Pending));
        DateTimeOffset createdAt = summary?.CreatedAt ?? started?.Timestamp ?? default;
        DateTimeOffset lastUpdatedAt = state.ExecutionCompleted?.Timestamp
            ?? (state.CommittedEvents.Count > 0 ? state.CommittedEvents[^1].Timestamp : summary?.LastUpdatedAt ?? createdAt);
        IReadOnlyDictionary<string, string> tags = started?.Tags is { Count: > 0 }
            ? started.Tags
            : summary?.Tags ?? new Dictionary<string, string>();

        return new OrchestrationMetadata(name, instanceId)
        {
            RuntimeStatus = status,
            CreatedAt = createdAt,
            LastUpdatedAt = lastUpdatedAt,
            Tags = tags,
            DataConverter = dataConverter,
            SerializedInput = started?.Input,
            SerializedOutput = state.ExecutionCompleted?.Result,
            SerializedCustomStatus = state.CustomStatus,
            FailureDetails = state.ExecutionCompleted?.FailureDetails,
        };
    }

    internal async Task<IReadOnlyList<OrchestrationMetadata>> QueryInstancesCoreAsync(
        OrchestrationQuery? filter,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        bool includeIo = filter?.FetchInputsAndOutputs ?? false;
        HashSet<OrchestrationRuntimeStatus>? statuses = filter?.Statuses is not null
            ? [.. filter.Statuses]
            : null;

        string prefix = !string.IsNullOrEmpty(filter?.InstanceIdPrefix)
            ? BlobNaming.InstancePrefixFilter(filter.InstanceIdPrefix)
            : BlobNaming.InstancesPrefix;

        List<OrchestrationMetadata> results = [];

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(prefix, includeMetadata: true, cancellationToken)
            .ConfigureAwait(false))
        {
            if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary))
            {
                continue;
            }

            // Overlay authoritative live state if this process owns the active lease (for example,
            // while an async Pending -> Running metadata update is still in flight).
            OrchestrationMetadata? liveOverlay = null;
            if (this.activeInstances.TryGetValue(summary.InstanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                liveOverlay = owned.ToOrchestrationMetadata(includeIo, dataConverter);
            }

            string effectiveId = liveOverlay?.InstanceId ?? summary.InstanceId;
            OrchestrationRuntimeStatus effectiveStatus = liveOverlay?.RuntimeStatus ?? summary.Status;
            DateTimeOffset effectiveCreatedAt = liveOverlay?.CreatedAt ?? summary.CreatedAt;

            if (!string.IsNullOrEmpty(filter?.InstanceIdPrefix)
                && !effectiveId.StartsWith(filter.InstanceIdPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (filter?.CreatedFrom is { } from && effectiveCreatedAt < from)
            {
                continue;
            }

            if (filter?.CreatedTo is { } to && effectiveCreatedAt > to)
            {
                continue;
            }

            if (statuses is not null && !statuses.Contains(effectiveStatus))
            {
                continue;
            }

            if (liveOverlay is not null)
            {
                results.Add(liveOverlay);
            }
            else if (!includeIo)
            {
                results.Add(summary.ToOrchestrationMetadata());
            }
            else
            {
                OrchestrationMetadata? full = await this.ReadFullOrchestrationMetadataFromBlobAsync(
                    summary.InstanceId,
                    item.Name,
                    dataConverter,
                    cancellationToken).ConfigureAwait(false);
                if (full is not null)
                {
                    results.Add(full);
                }
            }
        }

        return results;
    }

    internal async Task<IReadOnlyList<HistoryEvent>> GetHistoryCoreAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
        {
            await owned.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!owned.IsFenced)
                {
                    return [.. owned.History];
                }
            }
            finally
            {
                owned.TurnGate.Release();
            }
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        BlobDownloadData? download = await this.store
            .DownloadAsync(BlobNaming.InstanceBlobName(instanceId), cancellationToken)
            .ConfigureAwait(false);

        if (download is null)
        {
            throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
        }

        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(download.Content, out _);
        return ReconstructFromBatches(batches).CommittedEvents;
    }

    internal async Task<OrchestrationMetadata> WaitForInstanceStartCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                if (owned.Status != OrchestrationRuntimeStatus.Pending)
                {
                    return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                }

                try
                {
                    await owned.StartedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!owned.IsFenced)
                    {
                        return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                    }
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Instance was fenced or moved; fall through to storage polling.
                }
            }

            OrchestrationMetadata? metadata = await this.GetInstanceCoreAsync(
                instanceId,
                includeInputsAndOutputs,
                dataConverter,
                cancellationToken).ConfigureAwait(false);

            if (metadata is not null && metadata.RuntimeStatus != OrchestrationRuntimeStatus.Pending)
            {
                return metadata;
            }

            await Task.Delay(this.options.WaitPollingInterval, this.options.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal async Task<OrchestrationMetadata> WaitForInstanceCompletionCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                if (IsTerminal(owned.Status))
                {
                    return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                }

                try
                {
                    await owned.CompletedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (IsTerminal(owned.Status))
                    {
                        return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                    }
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Instance was fenced (for example, rolling restart); fall through to storage polling.
                }
            }

            OrchestrationMetadata? metadata = await this.GetInstanceCoreAsync(
                instanceId,
                includeInputsAndOutputs,
                dataConverter,
                cancellationToken).ConfigureAwait(false);

            if (metadata is not null && metadata.IsCompleted)
            {
                return metadata;
            }

            await Task.Delay(this.options.WaitPollingInterval, this.options.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal async Task<string> RestartInstanceCoreAsync(
        string instanceId,
        bool restartWithNewInstanceId,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        string name;
        string version;
        string? input;
        IReadOnlyDictionary<string, string>? tags;
        OrchestrationRuntimeStatus status;

        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
        {
            name = owned.Name;
            version = owned.Version;
            input = owned.SerializedInput;
            tags = owned.Tags;
            status = owned.Status;
        }
        else
        {
            BlobDownloadData? download = await this.store
                .DownloadAsync(BlobNaming.InstanceBlobName(instanceId), cancellationToken)
                .ConfigureAwait(false);
            if (download is null)
            {
                throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
            }

            BlobNaming.TryReadMetadataSummary(download.Metadata, out InstanceMetadataSummary? summary);
            ReconstructedLogState state = ReconstructFromBatches(this.serializer.Deserialize(download.Content, out _));
            ExecutionStartedEvent? started = state.ExecutionStarted;

            if (started is null)
            {
                BlobDownloadData? activeBlob = await this.store
                    .DownloadAsync(BlobNaming.ActiveBlobName(instanceId), cancellationToken)
                    .ConfigureAwait(false);
                started = activeBlob is not null
                    ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(activeBlob.Content)?.PendingStart
                    : null;
            }

            name = started?.Name ?? summary?.Name ?? string.Empty;
            version = started?.Version ?? summary?.Version ?? string.Empty;
            input = started?.Input;
            tags = started?.Tags ?? summary?.Tags;
            status = state.ExecutionCompleted?.OrchestrationStatus
                ?? summary?.Status
                ?? OrchestrationRuntimeStatus.Running;
        }

        if (!restartWithNewInstanceId && !IsTerminal(status))
        {
            throw new InvalidOperationException($"An orchestration with the instanceId {instanceId} cannot be restarted.");
        }

        string targetId = restartWithNewInstanceId ? Guid.NewGuid().ToString("N") : instanceId;
        return await this.CreateOrchestrationCoreAsync(
            name,
            version,
            targetId,
            input,
            tags,
            scheduledStartTime: null,
            dedupeStatuses: [],
            parentInstance: null,
            parentTraceContext: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<PurgeResult> PurgeInstanceCoreAsync(
        string instanceId,
        bool recursive,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned)
            && !owned.IsFenced
            && !IsTerminal(owned.Status))
        {
            return new PurgeResult(0, isComplete: true);
        }

        string instanceBlobName = BlobNaming.InstanceBlobName(instanceId);
        BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
            .ConfigureAwait(false);
        if (props is null)
        {
            return new PurgeResult(0, isComplete: true);
        }

        if (BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? summary)
            && !IsTerminal(summary.Status))
        {
            return new PurgeResult(0, isComplete: true);
        }

        IReadOnlyCollection<string>? children = null;
        if (recursive)
        {
            children = await this.GetChildInstanceIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        bool deleted;
        try
        {
            deleted = await this.store.DeleteBlobIfExistsAsync(instanceBlobName, leaseId: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BlobLeaseFencedException)
        {
            // Instance is currently leased (non-terminal).
            return new PurgeResult(0, isComplete: true);
        }

        await this.store.DeleteBlobIfExistsAsync(BlobNaming.ActiveBlobName(instanceId), leaseId: null, cancellationToken)
            .ConfigureAwait(false);
        this.activeInstances.TryRemove(instanceId, out _);

        int count = deleted ? 1 : 0;
        if (children is { Count: > 0 })
        {
            foreach (string childId in children)
            {
                PurgeResult childResult = await this.PurgeInstanceCoreAsync(childId, recursive: true, cancellationToken)
                    .ConfigureAwait(false);
                count += childResult.PurgedInstanceCount;
            }
        }

        return new PurgeResult(count, isComplete: true);
    }

    internal async Task<PurgeResult> PurgeAllInstancesCoreAsync(
        PurgeInstancesFilter filter,
        bool recursive,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        HashSet<OrchestrationRuntimeStatus>? statuses = filter.Statuses is not null
            ? [.. filter.Statuses]
            : null;
        List<string> toPurge = [];

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(BlobNaming.InstancesPrefix, includeMetadata: true, cancellationToken)
            .ConfigureAwait(false))
        {
            if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary))
            {
                continue;
            }

            if (!IsTerminal(summary.Status))
            {
                continue;
            }

            if (filter.CreatedFrom is { } from && summary.CreatedAt < from)
            {
                continue;
            }

            if (filter.CreatedTo is { } to && summary.CreatedAt > to)
            {
                continue;
            }

            if (statuses is not null && !statuses.Contains(summary.Status))
            {
                continue;
            }

            toPurge.Add(summary.InstanceId);
        }

        int total = 0;
        foreach (string id in toPurge)
        {
            PurgeResult result = await this.PurgeInstanceCoreAsync(id, recursive, cancellationToken)
                .ConfigureAwait(false);
            total += result.PurgedInstanceCount;
        }

        return new PurgeResult(total, isComplete: true);
    }

    async Task<IReadOnlyCollection<string>> GetChildInstanceIdsAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
        {
            lock (owned.SyncRoot)
            {
                return [.. owned.ChildInstanceIds];
            }
        }

        BlobDownloadData? download = await this.store
            .DownloadAsync(BlobNaming.InstanceBlobName(instanceId), cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            return [];
        }

        ReconstructedLogState reconstructed = ReconstructFromBatches(this.serializer.Deserialize(download.Content, out _));
        return [.. reconstructed.ChildInstanceIds];
    }
}
