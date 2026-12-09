// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

/// <summary>
/// Test helper that runs <see cref="AzureBlobDurableTaskBackend"/>, <see cref="AzureBlobDurableTaskWorker"/>,
/// and <see cref="AzureBlobDurableTaskClient"/> against a shared <see cref="IOrchestrationBlobStore"/>.
/// </summary>
internal sealed class BlobTestHarness : IAsyncDisposable
{
    readonly ServiceProvider serviceProvider;
    readonly AzureBlobDurableTaskWorker? worker;
    readonly CancellationTokenSource workerStopCts = new();
    Task? workerTask;
    bool stopped;

    BlobTestHarness(
        AzureBlobDurableTaskBackend backend,
        AzureBlobDurableTaskClient client,
        AzureBlobDurableTaskWorker? worker,
        ServiceProvider serviceProvider)
    {
        this.Backend = backend;
        this.Client = client;
        this.worker = worker;
        this.serviceProvider = serviceProvider;
    }

    public AzureBlobDurableTaskBackend Backend { get; }

    public AzureBlobDurableTaskClient Client { get; }

    public static async Task<BlobTestHarness> StartAsync(
        IOrchestrationBlobStore store,
        Action<DurableTaskRegistry> configureTasks,
        Action<AzureBlobStorageOptions>? configureOptions = null,
        Action<DurableTaskWorkerOptions>? configureWorkerOptions = null,
        Action<DurableTaskClientOptions>? configureClientOptions = null,
        bool startWorker = true)
    {
        AzureBlobStorageOptions storageOptions = new("UseDevelopmentStorage=true", "testcontainer")
        {
            WaitPollingInterval = TimeSpan.FromMilliseconds(20),
            RecoveryRetryInterval = TimeSpan.FromMilliseconds(50),
        };
        configureOptions?.Invoke(storageOptions);

        AzureBlobDurableTaskBackend backend = new(storageOptions, store, NullLoggerFactory.Instance);

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddOptions<AzureBlobStorageOptions>();
        services.AddSingleton(sp =>
        {
            AzureBlobBackendRegistry registry = new(
                sp.GetRequiredService<IOptionsMonitor<AzureBlobStorageOptions>>(),
                NullLoggerFactory.Instance);
            registry.RegisterExisting(Options.DefaultName, backend);
            return registry;
        });

        services.AddDurableTaskClient(builder =>
        {
            builder.UseBuildTarget<AzureBlobDurableTaskClient>();
            builder.RegisterDirectly();
            if (configureClientOptions is not null)
            {
                builder.Configure(configureClientOptions);
            }
        });

        if (startWorker)
        {
            services.AddDurableTaskWorker(builder =>
            {
                builder.UseBuildTarget<AzureBlobDurableTaskWorker>();
                builder.AddTasks(configureTasks);
                if (configureWorkerOptions is not null)
                {
                    builder.Configure(configureWorkerOptions);
                }
            });
        }

        ServiceProvider provider = services.BuildServiceProvider();
        AzureBlobDurableTaskClient client = (AzureBlobDurableTaskClient)provider.GetRequiredService<DurableTaskClient>();
        AzureBlobDurableTaskWorker? worker = startWorker
            ? provider.GetServices<IHostedService>().OfType<AzureBlobDurableTaskWorker>().Single()
            : null;

        BlobTestHarness harness = new(backend, client, worker, provider);
        if (worker is not null)
        {
            await harness.StartWorkerAsync();
        }

        return harness;
    }

    async Task StartWorkerAsync()
    {
        if (this.worker is null)
        {
            return;
        }

        await this.worker.StartAsync(this.workerStopCts.Token);
        this.workerTask = this.worker.ExecuteTask;

        using CancellationTokenSource readyTimeout = new(TimeSpan.FromSeconds(10));
        await this.Backend.WaitForWorkerReadyAsync(readyTimeout.Token);
    }

    /// <summary>
    /// Simulates a graceful stop (releases leases cleanly, like a rolling restart shutdown).
    /// </summary>
    public async Task StopGracefullyAsync()
    {
        if (this.stopped)
        {
            return;
        }

        this.stopped = true;
        if (this.worker is not null)
        {
            await this.worker.StopAsync(CancellationToken.None);
        }

        await this.Backend.StopWorkerAsync();
    }

    /// <summary>
    /// Simulates an abrupt process crash WITHOUT releasing leases in storage.
    /// </summary>
    public void SimulateAbruptCrash(InMemoryOrchestrationBlobStore store, bool expireLeases = true)
    {
        this.stopped = true;
        this.workerStopCts.Cancel();
        if (expireLeases)
        {
            store.ExpireAllLeases();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!this.stopped)
        {
            await this.StopGracefullyAsync();
        }

        await this.Backend.DisposeAsync();
        await this.serviceProvider.DisposeAsync();
        this.workerStopCts.Dispose();
    }
}
