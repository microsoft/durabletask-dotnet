// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Native <see cref="DurableTaskClient"/> backed directly by <see cref="AzureBlobDurableTaskBackend"/>
/// with no gRPC, protobuf, or <c>DurableTask.Core</c> dependency.
/// </summary>
public sealed class AzureBlobDurableTaskClient : DurableTaskClient
{
    readonly AzureBlobDurableTaskBackend backend;
    readonly DurableTaskClientOptions options;
    readonly AzureBlobDurableEntityClient entityClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobDurableTaskClient"/> class.
    /// </summary>
    /// <param name="name">The client name.</param>
    /// <param name="registry">The shared Azure Blob backend registry.</param>
    /// <param name="options">The client options monitor.</param>
    [ActivatorUtilitiesConstructor]
    public AzureBlobDurableTaskClient(
        string name,
        AzureBlobBackendRegistry registry,
        IOptionsMonitor<DurableTaskClientOptions> options)
        : this(
            name,
            (registry ?? throw new ArgumentNullException(nameof(registry))).GetOrCreate(name),
            (options ?? throw new ArgumentNullException(nameof(options))).Get(name))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobDurableTaskClient"/> class.
    /// </summary>
    /// <param name="name">The client name.</param>
    /// <param name="backend">The Azure Blob Durable Task backend.</param>
    /// <param name="options">Optional client options.</param>
    public AzureBlobDurableTaskClient(
        string name,
        AzureBlobDurableTaskBackend backend,
        DurableTaskClientOptions? options = null)
        : base(name)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.options = options ?? new DurableTaskClientOptions();
        this.entityClient = new AzureBlobDurableEntityClient(name, this.backend, this.options.DataConverter);
    }

    /// <inheritdoc/>
    public override DurableEntityClient Entities => this.entityClient;

    /// <inheritdoc/>
    public override ValueTask DisposeAsync() => default;

    /// <inheritdoc/>
    public override Task<string> ScheduleNewOrchestrationInstanceAsync(
        TaskName orchestratorName,
        object? input = null,
        StartOrchestrationOptions? options = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(orchestratorName.Name))
        {
            throw new ArgumentNullException(nameof(orchestratorName));
        }

        string instanceId = options?.InstanceId ?? this.backend.GenerateLocalInstanceId();
        BlobNaming.ValidateInstanceId(instanceId);
        if (EntityInstanceId.IsEntityInstance(instanceId))
        {
            throw new ArgumentException("Instance IDs starting with '@' are reserved for entities.", nameof(options));
        }

        string version = options?.Version is { } v
            ? v.Version
            : this.options.DefaultVersion;

        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses = null;
        if (options?.DedupeStatuses is not null)
        {
            List<OrchestrationRuntimeStatus> parsed = new(options.DedupeStatuses.Count);
            foreach (string statusText in options.DedupeStatuses)
            {
                if (!Enum.TryParse(statusText, ignoreCase: true, out OrchestrationRuntimeStatus status))
                {
                    throw new ArgumentException($"Invalid orchestration runtime status: '{statusText}' for deduplication.");
                }

                parsed.Add(status);
            }

            dedupeStatuses = parsed;
        }

        string? serializedInput = this.options.DataConverter.Serialize(input);
        return this.backend.CreateOrchestrationCoreAsync(
            orchestratorName.Name,
            version,
            instanceId,
            serializedInput,
            options?.Tags,
            options?.StartAt,
            dedupeStatuses,
            parentInstance: null,
            parentTraceContext: null,
            cancellation);
    }

    /// <inheritdoc/>
    public override Task RaiseEventAsync(
        string instanceId,
        string eventName,
        object? eventPayload = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        ArgumentException.ThrowIfNullOrEmpty(eventName);

        string? serializedPayload = this.options.DataConverter.Serialize(eventPayload);
        return this.backend.RaiseEventCoreAsync(instanceId, eventName, serializedPayload, cancellation);
    }

    /// <inheritdoc/>
    public override Task TerminateInstanceAsync(
        string instanceId,
        TerminateInstanceOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));

        string? serializedOutput = this.options.DataConverter.Serialize(options?.Output);
        return this.backend.TerminateInstanceCoreAsync(instanceId, serializedOutput, options?.Recursive ?? false, cancellation);
    }

    /// <inheritdoc/>
    public override Task SuspendInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.SuspendInstanceCoreAsync(instanceId, reason, cancellation);
    }

    /// <inheritdoc/>
    public override Task ResumeInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.ResumeInstanceCoreAsync(instanceId, reason, cancellation);
    }

    /// <inheritdoc/>
    public override Task<OrchestrationMetadata?> GetInstanceAsync(
        string instanceId,
        bool getInputsAndOutputs = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.GetInstanceCoreAsync(instanceId, getInputsAndOutputs, this.options.DataConverter, cancellation);
    }

    /// <inheritdoc/>
    public override AsyncPageable<OrchestrationMetadata> GetAllInstancesAsync(OrchestrationQuery? filter = null)
    {
        int defaultPageSize = filter?.PageSize is > 0 ? filter.PageSize : OrchestrationQuery.DefaultPageSize;
        string? initialToken = filter?.ContinuationToken;

        return Pageable.Create((continuation, pageSizeHint, cancellation) =>
        {
            int pageSize = pageSizeHint is > 0 ? pageSizeHint.Value : defaultPageSize;
            string? effectiveToken = continuation ?? initialToken;
            return this.backend.QueryInstancesPageCoreAsync(
                filter,
                effectiveToken,
                pageSize,
                this.options.DataConverter,
                cancellation);
        });
    }

    /// <inheritdoc/>
    public override Task<OrchestrationMetadata> WaitForInstanceStartAsync(
        string instanceId,
        bool getInputsAndOutputs = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.WaitForInstanceStartCoreAsync(
            instanceId,
            getInputsAndOutputs,
            this.options.DataConverter,
            cancellation);
    }

    /// <inheritdoc/>
    public override Task<OrchestrationMetadata> WaitForInstanceCompletionAsync(
        string instanceId,
        bool getInputsAndOutputs = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.WaitForInstanceCompletionCoreAsync(
            instanceId,
            getInputsAndOutputs,
            this.options.DataConverter,
            cancellation);
    }

    /// <inheritdoc/>
    public override Task<PurgeResult> PurgeInstanceAsync(
        string instanceId,
        PurgeInstanceOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.PurgeInstanceCoreAsync(instanceId, options?.Recursive ?? false, cancellation);
    }

    /// <inheritdoc/>
    public override Task<PurgeResult> PurgeAllInstancesAsync(
        PurgeInstancesFilter filter,
        PurgeInstanceOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return this.backend.PurgeAllInstancesCoreAsync(filter, options?.Recursive ?? false, cancellation);
    }

    /// <inheritdoc/>
    public override Task<string> RestartAsync(
        string instanceId,
        bool restartWithNewInstanceId = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.RestartInstanceCoreAsync(instanceId, restartWithNewInstanceId, cancellation);
    }

    /// <inheritdoc/>
    public override Task<IReadOnlyList<HistoryEvent>> GetOrchestrationHistoryAsync(
        string instanceId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ThrowIfEntityId(instanceId, nameof(instanceId));
        return this.backend.GetHistoryCoreAsync(instanceId, cancellation);
    }

    static void ThrowIfEntityId(string instanceId, string paramName)
    {
        if (EntityInstanceId.IsEntityInstance(instanceId))
        {
            throw new ArgumentException("Instance IDs starting with '@' are reserved for entities.", paramName);
        }
    }
}
