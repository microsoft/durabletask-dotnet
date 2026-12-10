// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Native in-process <see cref="DurableTaskWorker"/> backed directly by <see cref="AzureBlobDurableTaskBackend"/>
/// with no gRPC, protobuf, or <c>DurableTask.Core</c> dependency.
/// </summary>
public sealed class AzureBlobDurableTaskWorker : DurableTaskWorker
{
    readonly AzureBlobDurableTaskBackend backend;
    readonly DurableTaskWorkerOptions workerOptions;
    readonly IServiceProvider services;
    readonly ILoggerFactory loggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobDurableTaskWorker"/> class.
    /// </summary>
    /// <param name="name">The worker name.</param>
    /// <param name="factory">The task factory containing registered orchestrators and activities.</param>
    /// <param name="registry">The shared Azure Blob backend registry.</param>
    /// <param name="options">The worker options monitor.</param>
    /// <param name="services">The application service provider.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    [ActivatorUtilitiesConstructor]
    public AzureBlobDurableTaskWorker(
        string name,
        IDurableTaskFactory factory,
        AzureBlobBackendRegistry registry,
        IOptionsMonitor<DurableTaskWorkerOptions> options,
        IServiceProvider services,
        ILoggerFactory loggerFactory,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
        : this(
            name,
            factory,
            (registry ?? throw new ArgumentNullException(nameof(registry))).GetOrCreate(name),
            (options ?? throw new ArgumentNullException(nameof(options))).Get(name),
            services,
            loggerFactory,
            exceptionPropertiesProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobDurableTaskWorker"/> class.
    /// </summary>
    /// <param name="name">The worker name.</param>
    /// <param name="factory">The task factory containing registered orchestrators and activities.</param>
    /// <param name="backend">The Azure Blob Durable Task backend.</param>
    /// <param name="workerOptions">The worker options.</param>
    /// <param name="services">The application service provider.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public AzureBlobDurableTaskWorker(
        string name,
        IDurableTaskFactory factory,
        AzureBlobDurableTaskBackend backend,
        DurableTaskWorkerOptions workerOptions,
        IServiceProvider services,
        ILoggerFactory loggerFactory,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
        : base(name, factory)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.workerOptions = workerOptions ?? throw new ArgumentNullException(nameof(workerOptions));
        this.services = services ?? throw new ArgumentNullException(nameof(services));
        this.loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        this.ExceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        await this.backend.WaitForWorkerReadyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await this.backend.StartWorkerAsync(
            this.Factory,
            this.services,
            this.workerOptions,
            this.loggerFactory,
            this.ExceptionPropertiesProvider,
            stoppingToken).ConfigureAwait(false);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal worker shutdown.
        }
        finally
        {
            await this.backend.StopWorkerAsync().ConfigureAwait(false);
        }
    }
}
