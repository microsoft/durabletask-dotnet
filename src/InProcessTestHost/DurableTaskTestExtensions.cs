// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.DurableTask.Testing;

/// <summary>
/// Extension methods for registering the native in-memory Durable Task runtime in a DI container
/// without requiring gRPC or any external backend.
/// </summary>
public static class DurableTaskTestExtensions
{
    /// <summary>
    /// Registers an in-memory Durable Task backend, worker, and client directly in <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureTasks">Action to register orchestrators, activities, and entities.</param>
    /// <param name="configureWorker">Optional callback to configure worker options.</param>
    /// <param name="configureClient">Optional callback to configure client options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddInMemoryDurableTask(
        this IServiceCollection services,
        Action<DurableTaskRegistry> configureTasks,
        Action<DurableTaskWorkerOptions>? configureWorker = null,
        Action<DurableTaskClientOptions>? configureClient = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureTasks);

        services.TryAddSingleton<InMemoryDurableTaskBackend>();

        services.AddDurableTaskWorker(builder =>
        {
            builder.UseBuildTarget<InMemoryDurableTaskWorker>();
            builder.AddTasks(configureTasks);
            if (configureWorker is not null)
            {
                builder.Configure(configureWorker);
            }
        });

        services.AddDurableTaskClient(builder =>
        {
            builder.UseBuildTarget<InMemoryDurableTaskClient>();
            builder.RegisterDirectly();
            if (configureClient is not null)
            {
                builder.Configure(configureClient);
            }
        });

        return services;
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskWorkerBuilder"/> to use the in-memory runtime backend.
    /// </summary>
    /// <param name="builder">The worker builder.</param>
    /// <returns>The same builder for call chaining.</returns>
    public static IDurableTaskWorkerBuilder UseInMemoryBackend(this IDurableTaskWorkerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<InMemoryDurableTaskBackend>();
        return builder.UseBuildTarget<InMemoryDurableTaskWorker>();
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskClientBuilder"/> to use the in-memory runtime backend.
    /// </summary>
    /// <param name="builder">The client builder.</param>
    /// <returns>The same builder for call chaining.</returns>
    public static IDurableTaskClientBuilder UseInMemoryBackend(this IDurableTaskClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddSingleton<InMemoryDurableTaskBackend>();
        return builder.UseBuildTarget<InMemoryDurableTaskClient>();
    }

    /// <summary>
    /// Gets the <see cref="InMemoryDurableTaskBackend"/> from the service provider.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <returns>The in-memory backend instance.</returns>
    public static InMemoryDurableTaskBackend GetInMemoryBackend(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<InMemoryDurableTaskBackend>();
    }
}
