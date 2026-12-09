// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Azure.Core;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Manages named <see cref="AzureBlobDurableTaskBackend"/> instances so that a client and worker configured with
/// the same builder name share a single in-process backend coordinator for minimal latency.
/// </summary>
public sealed class AzureBlobBackendRegistry : IAsyncDisposable
{
    readonly ConcurrentDictionary<string, AzureBlobDurableTaskBackend> backends = new(StringComparer.Ordinal);
    readonly IOptionsMonitor<AzureBlobStorageOptions> optionsMonitor;
    readonly ILoggerFactory loggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobBackendRegistry"/> class.
    /// </summary>
    /// <param name="optionsMonitor">The Azure Blob Storage options monitor.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public AzureBlobBackendRegistry(
        IOptionsMonitor<AzureBlobStorageOptions> optionsMonitor,
        ILoggerFactory loggerFactory)
    {
        this.optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        this.loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    }

    internal void RegisterExisting(string name, AzureBlobDurableTaskBackend backend)
    {
        this.backends[name ?? Options.DefaultName] = backend;
    }

    /// <summary>
    /// Gets or creates the shared <see cref="AzureBlobDurableTaskBackend"/> for the specified builder name.
    /// </summary>
    /// <param name="name">The builder name (or <see cref="Options.DefaultName"/>).</param>
    /// <returns>The shared backend instance.</returns>
    public AzureBlobDurableTaskBackend GetOrCreate(string name)
    {
        string key = name ?? Options.DefaultName;
        return this.backends.GetOrAdd(key, k =>
        {
            AzureBlobStorageOptions opts = this.optionsMonitor.Get(k);
            return new AzureBlobDurableTaskBackend(opts, this.loggerFactory);
        });
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (KeyValuePair<string, AzureBlobDurableTaskBackend> pair in this.backends.ToArray())
        {
            if (this.backends.TryRemove(pair.Key, out AzureBlobDurableTaskBackend? backend))
            {
                await backend.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Extension methods for registering the native Azure Blob Storage Durable Task backend with dependency injection.
/// </summary>
public static class AzureBlobDurableTaskExtensions
{
    /// <summary>
    /// Registers a native Azure Blob Storage Durable Task backend, worker, and client in <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureStorage">Callback to configure <see cref="AzureBlobStorageOptions"/>.</param>
    /// <param name="configureTasks">Callback to register orchestrators and activities.</param>
    /// <param name="configureWorker">Optional callback to configure <see cref="DurableTaskWorkerOptions"/>.</param>
    /// <param name="configureClient">Optional callback to configure <see cref="DurableTaskClientOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddAzureBlobDurableTask(
        this IServiceCollection services,
        Action<AzureBlobStorageOptions> configureStorage,
        Action<DurableTaskRegistry> configureTasks,
        Action<DurableTaskWorkerOptions>? configureWorker = null,
        Action<DurableTaskClientOptions>? configureClient = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureStorage);
        ArgumentNullException.ThrowIfNull(configureTasks);

        services.TryAddSingleton<AzureBlobBackendRegistry>();
        services.Configure(Options.DefaultName, configureStorage);

        services.AddDurableTaskWorker(builder =>
        {
            builder.UseBuildTarget<AzureBlobDurableTaskWorker>();
            builder.AddTasks(configureTasks);
            if (configureWorker is not null)
            {
                builder.Configure(configureWorker);
            }
        });

        services.AddDurableTaskClient(builder =>
        {
            builder.UseBuildTarget<AzureBlobDurableTaskClient>();
            builder.RegisterDirectly();
            if (configureClient is not null)
            {
                builder.Configure(configureClient);
            }
        });

        return services;
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskWorkerBuilder"/> to use the native Azure Blob Storage backend
    /// with a connection string.
    /// </summary>
    /// <param name="builder">The worker builder.</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <param name="containerName">Optional blob container name.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskWorkerBuilder UseAzureBlobStorage(
        this IDurableTaskWorkerBuilder builder,
        string connectionString,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return builder.UseAzureBlobStorage(options =>
        {
            options.ConnectionString = connectionString;
            if (!string.IsNullOrWhiteSpace(containerName))
            {
                options.ContainerName = containerName;
            }
        });
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskWorkerBuilder"/> to use the native Azure Blob Storage backend
    /// with an account URI and <see cref="TokenCredential"/>.
    /// </summary>
    /// <param name="builder">The worker builder.</param>
    /// <param name="accountUri">The Azure Blob Storage account URI.</param>
    /// <param name="credential">The token credential.</param>
    /// <param name="containerName">Optional blob container name.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskWorkerBuilder UseAzureBlobStorage(
        this IDurableTaskWorkerBuilder builder,
        Uri accountUri,
        TokenCredential credential,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(accountUri);
        ArgumentNullException.ThrowIfNull(credential);

        return builder.UseAzureBlobStorage(options =>
        {
            options.AccountUri = accountUri;
            options.Credential = credential;
            if (!string.IsNullOrWhiteSpace(containerName))
            {
                options.ContainerName = containerName;
            }
        });
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskWorkerBuilder"/> to use the native Azure Blob Storage backend.
    /// </summary>
    /// <param name="builder">The worker builder.</param>
    /// <param name="configure">Callback to configure <see cref="AzureBlobStorageOptions"/>.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskWorkerBuilder UseAzureBlobStorage(
        this IDurableTaskWorkerBuilder builder,
        Action<AzureBlobStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.TryAddSingleton<AzureBlobBackendRegistry>();
        builder.Services.Configure(builder.Name, configure);
        return builder.UseBuildTarget<AzureBlobDurableTaskWorker>();
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskClientBuilder"/> to use the native Azure Blob Storage backend
    /// with a connection string.
    /// </summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <param name="containerName">Optional blob container name.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskClientBuilder UseAzureBlobStorage(
        this IDurableTaskClientBuilder builder,
        string connectionString,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return builder.UseAzureBlobStorage(options =>
        {
            options.ConnectionString = connectionString;
            if (!string.IsNullOrWhiteSpace(containerName))
            {
                options.ContainerName = containerName;
            }
        });
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskClientBuilder"/> to use the native Azure Blob Storage backend
    /// with an account URI and <see cref="TokenCredential"/>.
    /// </summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="accountUri">The Azure Blob Storage account URI.</param>
    /// <param name="credential">The token credential.</param>
    /// <param name="containerName">Optional blob container name.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskClientBuilder UseAzureBlobStorage(
        this IDurableTaskClientBuilder builder,
        Uri accountUri,
        TokenCredential credential,
        string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(accountUri);
        ArgumentNullException.ThrowIfNull(credential);

        return builder.UseAzureBlobStorage(options =>
        {
            options.AccountUri = accountUri;
            options.Credential = credential;
            if (!string.IsNullOrWhiteSpace(containerName))
            {
                options.ContainerName = containerName;
            }
        });
    }

    /// <summary>
    /// Configures a <see cref="IDurableTaskClientBuilder"/> to use the native Azure Blob Storage backend.
    /// </summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="configure">Callback to configure <see cref="AzureBlobStorageOptions"/>.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IDurableTaskClientBuilder UseAzureBlobStorage(
        this IDurableTaskClientBuilder builder,
        Action<AzureBlobStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.TryAddSingleton<AzureBlobBackendRegistry>();
        builder.Services.Configure(builder.Name, configure);
        return builder.UseBuildTarget<AzureBlobDurableTaskClient>();
    }
}
