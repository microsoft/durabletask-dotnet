// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Native <see cref="DurableEntityClient"/> backed directly by <see cref="AzureBlobDurableTaskBackend"/>.
/// </summary>
internal sealed class AzureBlobDurableEntityClient : DurableEntityClient
{
    readonly AzureBlobDurableTaskBackend backend;
    readonly DataConverter dataConverter;

    public AzureBlobDurableEntityClient(
        string name,
        AzureBlobDurableTaskBackend backend,
        DataConverter dataConverter)
        : base(name)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.dataConverter = dataConverter ?? throw new ArgumentNullException(nameof(dataConverter));
    }

    /// <inheritdoc/>
    public override Task SignalEntityAsync(
        EntityInstanceId id,
        string operationName,
        object? input = null,
        SignalEntityOptions? options = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(id.Name))
        {
            throw new ArgumentException("Entity instance ID must not be default.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrEmpty(operationName);

        string? serializedInput = this.dataConverter.Serialize(input);
        return this.backend.SignalEntityCoreAsync(
            id,
            operationName,
            serializedInput,
            options?.SignalTime?.ToUniversalTime(),
            cancellation);
    }

    /// <inheritdoc/>
    public override Task<EntityMetadata?> GetEntityAsync(
        EntityInstanceId id,
        bool includeState = true,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(id.Name))
        {
            throw new ArgumentException("Entity instance ID must not be default.", nameof(id));
        }

        return this.backend.GetEntityCoreAsync(id, includeState, this.dataConverter, cancellation);
    }

    /// <inheritdoc/>
    public override async Task<EntityMetadata<T>?> GetEntityAsync<T>(
        EntityInstanceId id,
        bool includeState = true,
        CancellationToken cancellation = default)
    {
        EntityMetadata? raw = await this.GetEntityAsync(id, includeState, cancellation).ConfigureAwait(false);
        return raw is null ? null : ConvertMetadata<T>(raw);
    }

    /// <inheritdoc/>
    public override AsyncPageable<EntityMetadata> GetAllEntitiesAsync(EntityQuery? filter = null)
    {
        int defaultPageSize = filter?.PageSize is > 0 ? filter.PageSize.Value : EntityQuery.DefaultPageSize;
        string? initialToken = filter?.ContinuationToken;

        return Pageable.Create((continuation, pageSizeHint, cancellation) =>
        {
            int pageSize = pageSizeHint is > 0 ? pageSizeHint.Value : defaultPageSize;
            string? effectiveToken = continuation ?? initialToken;
            return this.backend.QueryEntitiesPageCoreAsync(
                filter,
                effectiveToken,
                pageSize,
                this.dataConverter,
                cancellation);
        });
    }

    /// <inheritdoc/>
    public override AsyncPageable<EntityMetadata<T>> GetAllEntitiesAsync<T>(EntityQuery? filter = null)
    {
        int defaultPageSize = filter?.PageSize is > 0 ? filter.PageSize.Value : EntityQuery.DefaultPageSize;
        string? initialToken = filter?.ContinuationToken;

        return Pageable.Create(async (continuation, pageSizeHint, cancellation) =>
        {
            int pageSize = pageSizeHint is > 0 ? pageSizeHint.Value : defaultPageSize;
            string? effectiveToken = continuation ?? initialToken;
            Page<EntityMetadata> rawPage = await this.backend.QueryEntitiesPageCoreAsync(
                filter,
                effectiveToken,
                pageSize,
                this.dataConverter,
                cancellation).ConfigureAwait(false);

            List<EntityMetadata<T>> converted = new(rawPage.Values.Count);
            foreach (EntityMetadata item in rawPage.Values)
            {
                converted.Add(ConvertMetadata<T>(item));
            }

            return new Page<EntityMetadata<T>>(converted, rawPage.ContinuationToken);
        });
    }

    /// <inheritdoc/>
    public override Task<CleanEntityStorageResult> CleanEntityStorageAsync(
        CleanEntityStorageRequest? request = null,
        bool continueUntilComplete = true,
        CancellationToken cancellation = default)
    {
        return this.backend.CleanEntityStorageCoreAsync(
            request ?? CleanEntityStorageRequest.Default,
            continueUntilComplete,
            cancellation);
    }

    static EntityMetadata<T> ConvertMetadata<T>(EntityMetadata raw)
    {
        if (raw.IncludesState)
        {
            T? deserialized = raw.State.ReadAs<T>();
            return new EntityMetadata<T>(raw.Id, deserialized)
            {
                LastModifiedTime = raw.LastModifiedTime,
                BacklogQueueSize = raw.BacklogQueueSize,
                LockedBy = raw.LockedBy,
            };
        }

        return new EntityMetadata<T>(raw.Id)
        {
            LastModifiedTime = raw.LastModifiedTime,
            BacklogQueueSize = raw.BacklogQueueSize,
            LockedBy = raw.LockedBy,
        };
    }
}
