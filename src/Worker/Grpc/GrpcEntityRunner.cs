// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Google.Protobuf;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc;

/// <summary>
/// Helper class for invoking entities directly, without building a worker instance.
/// </summary>
public static class GrpcEntityRunner
{
    /// <summary>
    /// Deserializes entity batch request from <paramref name="encodedEntityRequest"/> and uses it to invoke the
    /// requested operations implemented by <paramref name="implementation"/>.
    /// </summary>
    /// <param name="encodedEntityRequest">
    /// The encoded protobuf payload representing an entity batch request. This is a base64-encoded string.
    /// </param>
    /// <param name="implementation">
    /// An <see cref="ITaskEntity"/> implementation that defines the entity logic.
    /// </param>
    /// <param name="services">
    /// Optional <see cref="IServiceProvider"/> from which injected dependencies can be retrieved.
    /// </param>
    /// <returns>
    /// Returns a serialized result of the entity batch that should be used as the return value of the entity function
    /// trigger.
    /// </returns>
    public static Task<string> LoadAndRunAsync(
        string encodedEntityRequest, ITaskEntity implementation, IServiceProvider? services = null)
    {
        return LoadAndRunAsync(encodedEntityRequest, implementation, extendedSessionsCache: null, services: services);
    }

    /// <summary>
    /// Deserializes entity batch request from <paramref name="encodedEntityRequest"/> and uses it to invoke the
    /// requested operations implemented by <paramref name="implementation"/>.
    /// </summary>
    /// <param name="encodedEntityRequest">
    /// The encoded protobuf payload representing an entity batch request. This is a base64-encoded string.
    /// </param>
    /// <param name="implementation">
    /// An <see cref="ITaskEntity"/> implementation that defines the entity logic.
    /// </param>
    /// <param name="extendedSessionsCache">
    /// The cache of entity states which can be used to retrieve the entity state if this request is from within an extended session.
    /// </param>
    /// <param name="services">
    /// Optional <see cref="IServiceProvider"/> from which injected dependencies can be retrieved.
    /// </param>
    /// <returns>
    /// Returns a serialized result of the entity batch that should be used as the return value of the entity function
    /// trigger.
    /// </returns>
    public static async Task<string> LoadAndRunAsync(
        string encodedEntityRequest, ITaskEntity implementation, ExtendedSessionsCache? extendedSessionsCache, IServiceProvider? services = null)
    {
        Check.NotNullOrEmpty(encodedEntityRequest);
        Check.NotNull(implementation);

        P.EntityBatchRequest request = P.EntityBatchRequest.Parser.Base64Decode<P.EntityBatchRequest>(
            encodedEntityRequest);
        Dictionary<string, object?> properties = request.Properties.ToDictionary(
            pair => pair.Key,
            pair => ProtoUtils.ConvertValueToObject(pair.Value));

        EntityBatchRequest batch = request.ToNativeEntityBatchRequest();

        bool addToExtendedSessions = false;
        bool stateCached = false;
        GrpcInstanceRunnerUtils.ParseRequestPropertiesAndInitializeCache(
            properties,
            extendedSessionsCache,
            out double extendedSessionIdleTimeoutInSeconds,
            out bool isExtendedSession,
            out bool entityStateIncluded,
            out MemoryCache? extendedSessions);

        if (isExtendedSession && extendedSessions is not null)
        {
            addToExtendedSessions = true;

            if (!entityStateIncluded && extendedSessions.TryGetValue(request.InstanceId, out string? entityState))
            {
                batch = batch with { EntityState = entityState };
                stateCached = true;
            }
        }

        if (!stateCached && !entityStateIncluded)
        {
            return Convert.ToBase64String(new P.EntityBatchResult { RequiresState = true }.ToByteArray());
        }

        DurableTaskWorkerOptions? workerOptions = services?.GetService<IOptions<DurableTaskWorkerOptions>>()?.Value
            ?? services?.GetService<DurableTaskWorkerOptions>();
        ILoggerFactory? loggerFactory = services?.GetService<ILoggerFactory>();
        IExceptionPropertiesProvider? exceptionPropertiesProvider = services?.GetService<IExceptionPropertiesProvider>();

        TaskEntityExecutor executor = new(
            workerOptions?.DataConverter,
            loggerFactory,
            exceptionPropertiesProvider);
        EntityBatchResult result = await executor.ExecuteBatchAsync(batch, implementation);

        if (addToExtendedSessions)
        {
            extendedSessions!.Set(
                request.InstanceId,
                result.EntityState,
                new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(extendedSessionIdleTimeoutInSeconds) });
        }
        else
        {
            extendedSessions?.Remove(request.InstanceId);
        }

        P.EntityBatchResult response = result.ToProtobuf();
        byte[] responseBytes = response.ToByteArray();
        return Convert.ToBase64String(responseBytes);
    }
}
