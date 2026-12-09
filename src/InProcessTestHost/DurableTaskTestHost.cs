// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.Testing;

/// <summary>
/// In-process test host for testing durable task orchestrations, activities, and entities
/// directly in memory without requiring gRPC or any external backend.
/// </summary>
public sealed class DurableTaskTestHost : IAsyncDisposable
{
    readonly IHost workerHost;

    /// <summary>
    /// Initializes a new instance of the <see cref="DurableTaskTestHost"/> class.
    /// </summary>
    /// <param name="workerHost">The host running the in-memory worker and backend.</param>
    /// <param name="backend">The in-memory backend.</param>
    /// <param name="client">The durable task client.</param>
    public DurableTaskTestHost(IHost workerHost, InMemoryDurableTaskBackend backend, DurableTaskClient client)
    {
        this.workerHost = workerHost;
        this.Backend = backend;
        this.Client = client;
    }

    /// <summary>
    /// Gets the durable task client for scheduling and managing orchestrations and entities.
    /// </summary>
    public DurableTaskClient Client { get; }

    /// <summary>
    /// Gets the underlying in-memory backend instance.
    /// </summary>
    public InMemoryDurableTaskBackend Backend { get; }

    /// <summary>
    /// Gets the service provider from the worker host.
    /// </summary>
    public IServiceProvider Services => this.workerHost.Services;

    /// <summary>
    /// Starts a new in-process test host with the specified tasks.
    /// </summary>
    /// <param name="registry">Action to configure the task registry by adding orchestrators, activities, and entities.</param>
    /// <param name="options">Optional configuration options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A running test host ready to execute durable tasks in memory.</returns>
    public static async Task<DurableTaskTestHost> StartAsync(
        Action<DurableTaskRegistry> registry,
        DurableTaskTestHostOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new DurableTaskTestHostOptions();

        IHost workerHost = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                if (options.LoggerFactory is not null)
                {
                    logging.Services.AddSingleton(options.LoggerFactory);
                }
            })
            .ConfigureServices(services =>
            {
                options.ConfigureServices?.Invoke(services);
                services.AddInMemoryDurableTask(registry, options.ConfigureWorker, options.ConfigureClient);
            })
            .Build();

        await workerHost.StartAsync(cancellationToken).ConfigureAwait(false);

        DurableTaskClient client = workerHost.Services.GetRequiredService<DurableTaskClient>();
        InMemoryDurableTaskBackend backend = workerHost.Services.GetRequiredService<InMemoryDurableTaskBackend>();
        return new DurableTaskTestHost(workerHost, backend, client);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await this.workerHost.StopAsync().ConfigureAwait(false);
        await this.Backend.DisposeAsync().ConfigureAwait(false);
        this.workerHost.Dispose();
    }
}

/// <summary>
/// Configuration options for <see cref="DurableTaskTestHost"/>.
/// </summary>
public class DurableTaskTestHostOptions
{
    /// <summary>
    /// Gets or sets an optional logger factory for capturing logs during tests.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>
    /// Gets or sets an optional callback to configure additional services in the worker host's DI container.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    /// <summary>
    /// Gets or sets an optional callback to configure worker options.
    /// </summary>
    public Action<DurableTaskWorkerOptions>? ConfigureWorker { get; set; }

    /// <summary>
    /// Gets or sets an optional callback to configure client options.
    /// </summary>
    public Action<DurableTaskClientOptions>? ConfigureClient { get; set; }
}
