// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.Testing;

/// <summary>
/// Direct in-process <see cref="DurableTaskClient"/> backed by <see cref="InMemoryDurableTaskBackend"/>
/// with no gRPC or protobuf layer.
/// </summary>
public sealed class InMemoryDurableTaskClient : DurableTaskClient
{
    readonly InMemoryDurableTaskBackend backend;
    readonly DurableTaskClientOptions options;
    readonly InMemoryDurableEntityClient entityClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryDurableTaskClient"/> class.
    /// </summary>
    /// <param name="name">The client name.</param>
    /// <param name="backend">The in-memory backend.</param>
    /// <param name="options">The client options monitor.</param>
    [ActivatorUtilitiesConstructor]
    public InMemoryDurableTaskClient(
        string name,
        InMemoryDurableTaskBackend backend,
        IOptionsMonitor<DurableTaskClientOptions> options)
        : this(name, backend, options.Get(name))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryDurableTaskClient"/> class.
    /// </summary>
    /// <param name="name">The client name.</param>
    /// <param name="backend">The in-memory backend.</param>
    /// <param name="options">The client options.</param>
    public InMemoryDurableTaskClient(
        string name,
        InMemoryDurableTaskBackend backend,
        DurableTaskClientOptions? options = null)
        : base(name)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.options = options ?? new DurableTaskClientOptions();
        this.entityClient = new InMemoryDurableEntityClient(name, backend, this.options.DataConverter);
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

        string instanceId = options?.InstanceId ?? Guid.NewGuid().ToString("N");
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
        string createdId = this.backend.CreateOrchestration(
            orchestratorName.Name,
            version,
            instanceId,
            serializedInput,
            options?.Tags,
            options?.StartAt,
            dedupeStatuses);

        return Task.FromResult(createdId);
    }

    /// <inheritdoc/>
    public override Task RaiseEventAsync(
        string instanceId,
        string eventName,
        object? eventPayload = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(eventName);

        string? serializedPayload = this.options.DataConverter.Serialize(eventPayload);
        this.backend.RaiseEvent(instanceId, eventName, serializedPayload);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task TerminateInstanceAsync(
        string instanceId,
        TerminateInstanceOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        string? serializedOutput = this.options.DataConverter.Serialize(options?.Output);
        this.backend.TerminateInstance(instanceId, serializedOutput, options?.Recursive ?? false);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task SuspendInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        this.backend.SuspendInstance(instanceId, reason);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task ResumeInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        this.backend.ResumeInstance(instanceId, reason);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override Task<OrchestrationMetadata?> GetInstanceAsync(
        string instanceId,
        bool getInputsAndOutputs = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return Task.FromResult(this.backend.GetInstance(instanceId, getInputsAndOutputs, this.options.DataConverter));
    }

    /// <inheritdoc/>
    public override AsyncPageable<OrchestrationMetadata> GetAllInstancesAsync(OrchestrationQuery? filter = null)
    {
        IReadOnlyList<OrchestrationMetadata> items = this.backend.QueryInstances(filter, this.options.DataConverter);
        return Pageable.Create((_, _, _) => Task.FromResult(new Page<OrchestrationMetadata>(items)));
    }

    /// <inheritdoc/>
    public override Task<OrchestrationMetadata> WaitForInstanceStartAsync(
        string instanceId,
        bool getInputsAndOutputs = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return this.backend.WaitForInstanceStartAsync(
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
        return this.backend.WaitForInstanceCompletionAsync(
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
        return Task.FromResult(this.backend.PurgeInstance(instanceId, options?.Recursive ?? false));
    }

    /// <inheritdoc/>
    public override Task<PurgeResult> PurgeAllInstancesAsync(
        PurgeInstancesFilter filter,
        PurgeInstanceOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Task.FromResult(this.backend.PurgeAllInstances(filter, options?.Recursive ?? false));
    }

    /// <inheritdoc/>
    public override Task<string> RestartAsync(
        string instanceId,
        bool restartWithNewInstanceId = false,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return Task.FromResult(this.backend.RestartInstance(instanceId, restartWithNewInstanceId));
    }

    /// <inheritdoc/>
    public override Task<IReadOnlyList<HistoryEvent>> GetOrchestrationHistoryAsync(
        string instanceId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return Task.FromResult(this.backend.GetHistory(instanceId));
    }

    sealed class InMemoryDurableEntityClient : DurableEntityClient
    {
        readonly InMemoryDurableTaskBackend backend;
        readonly DataConverter dataConverter;

        public InMemoryDurableEntityClient(string name, InMemoryDurableTaskBackend backend, DataConverter dataConverter)
            : base(name)
        {
            this.backend = backend;
            this.dataConverter = dataConverter;
        }

        public override Task SignalEntityAsync(
            EntityInstanceId id,
            string operationName,
            object? input = null,
            SignalEntityOptions? options = null,
            CancellationToken cancellation = default)
        {
            string? serializedInput = this.dataConverter.Serialize(input);
            this.backend.SignalEntity(id, operationName, serializedInput, options?.SignalTime);
            return Task.CompletedTask;
        }

        public override Task<EntityMetadata?> GetEntityAsync(
            EntityInstanceId id,
            bool includeState = false,
            CancellationToken cancellation = default)
        {
            return Task.FromResult(this.backend.GetEntity(id, includeState, this.dataConverter));
        }

        public override Task<EntityMetadata<TState>?> GetEntityAsync<TState>(
            EntityInstanceId id,
            bool includeState = false,
            CancellationToken cancellation = default)
        {
            EntityMetadata? metadata = this.backend.GetEntity(id, includeState, this.dataConverter);
            return Task.FromResult(metadata is null ? null : ToTyped<TState>(metadata, includeState));
        }

        public override AsyncPageable<EntityMetadata> GetAllEntitiesAsync(EntityQuery? filter = null)
        {
            IReadOnlyList<EntityMetadata> items = this.backend.QueryEntities(filter, this.dataConverter);
            return Pageable.Create((_, _, _) => Task.FromResult(new Page<EntityMetadata>(items)));
        }

        public override AsyncPageable<EntityMetadata<TState>> GetAllEntitiesAsync<TState>(EntityQuery? filter = null)
        {
            bool includeState = filter?.IncludeState ?? true;
            IReadOnlyList<EntityMetadata<TState>> items = this.backend.QueryEntities(filter, this.dataConverter)
                .Select(m => ToTyped<TState>(m, includeState))
                .ToList();
            return Pageable.Create((_, _, _) => Task.FromResult(new Page<EntityMetadata<TState>>(items)));
        }

        public override Task<CleanEntityStorageResult> CleanEntityStorageAsync(
            CleanEntityStorageRequest? request = null,
            bool continueUntilComplete = true,
            CancellationToken cancellation = default)
        {
            return Task.FromResult(this.backend.CleanEntityStorage(request ?? CleanEntityStorageRequest.Default));
        }

        static EntityMetadata<TState> ToTyped<TState>(EntityMetadata metadata, bool includeState)
        {
            if (includeState && metadata.IncludesState)
            {
                return new EntityMetadata<TState>(metadata.Id, metadata.State.ReadAs<TState>())
                {
                    LastModifiedTime = metadata.LastModifiedTime,
                    BacklogQueueSize = metadata.BacklogQueueSize,
                    LockedBy = metadata.LockedBy,
                };
            }

            return new EntityMetadata<TState>(metadata.Id)
            {
                LastModifiedTime = metadata.LastModifiedTime,
                BacklogQueueSize = metadata.BacklogQueueSize,
                LockedBy = metadata.LockedBy,
            };
        }
    }
}
