// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Configuration options for the native Azure Blob Storage Durable Task backend.
/// </summary>
public sealed class AzureBlobStorageOptions
{
    /// <summary>
    /// The maximum single-block append size enforced by Azure Append Blobs (4 MiB).
    /// </summary>
    public const int DefaultMaxAppendBlockSizeBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageOptions"/> class.
    /// </summary>
    public AzureBlobStorageOptions()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageOptions"/> class using a connection string.
    /// </summary>
    /// <param name="connectionString">The Azure Storage connection string.</param>
    /// <param name="containerName">Optional blob container name. Defaults to <c>"durabletask"</c>.</param>
    public AzureBlobStorageOptions(string connectionString, string? containerName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.ConnectionString = connectionString;
        if (!string.IsNullOrWhiteSpace(containerName))
        {
            this.ContainerName = containerName;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureBlobStorageOptions"/> class using a storage account URI
    /// and a <see cref="TokenCredential"/>.
    /// </summary>
    /// <param name="accountUri">The Azure Blob Storage account URI (for example, <c>https://myaccount.blob.core.windows.net</c>).</param>
    /// <param name="credential">The token credential used to authenticate with Azure Blob Storage.</param>
    /// <param name="containerName">Optional blob container name. Defaults to <c>"durabletask"</c>.</param>
    public AzureBlobStorageOptions(Uri accountUri, TokenCredential credential, string? containerName = null)
    {
        ArgumentNullException.ThrowIfNull(accountUri);
        ArgumentNullException.ThrowIfNull(credential);
        this.AccountUri = accountUri;
        this.Credential = credential;
        if (!string.IsNullOrWhiteSpace(containerName))
        {
            this.ContainerName = containerName;
        }
    }

    /// <summary>
    /// Gets or sets the Azure Storage connection string.
    /// Set either <see cref="ConnectionString"/> or <see cref="AccountUri"/> (with optional <see cref="Credential"/>).
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Gets or sets the Azure Blob Storage account URI (for example, <c>https://myaccount.blob.core.windows.net</c>).
    /// When set without an explicit <see cref="Credential"/>, <see cref="DefaultAzureCredential"/> is used.
    /// </summary>
    public Uri? AccountUri { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="TokenCredential"/> used with <see cref="AccountUri"/>.
    /// </summary>
    public TokenCredential? Credential { get; set; }

    /// <summary>
    /// Gets or sets the Azure Blob container name that stores orchestration state.
    /// Defaults to <c>"durabletask"</c>.
    /// </summary>
    public string ContainerName { get; set; } = "durabletask";

    /// <summary>
    /// Gets or sets the number of fixed partitions for this task hub.
    /// Defaults to <c>4</c>. Once the task hub is initialized in storage (<c>hub.json</c>),
    /// this value is immutable and cannot be changed.
    /// </summary>
    public int PartitionCount { get; set; } = 4;

    /// <summary>
    /// Gets or sets an optional stable identifier for this worker process.
    /// Defaults to a unique GUID per backend instance.
    /// </summary>
    public string? WorkerId { get; set; }

    /// <summary>
    /// Gets or sets the partition blob lease duration. Must be a whole number of seconds between 15 and 60.
    /// Defaults to 15 seconds.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets or sets the interval at which workers check for unowned, expired, or unbalanced partition leases.
    /// Defaults to 5 seconds.
    /// </summary>
    public TimeSpan PartitionRebalanceInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the base polling interval used to drain partition inbox messages when work is active.
    /// Defaults to 50 milliseconds.
    /// </summary>
    public TimeSpan InboxPollingInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Gets or sets the maximum polling interval used when backing off on an empty inbox.
    /// Defaults to 5 seconds.
    /// </summary>
    public TimeSpan MaxInboxPollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets how long an idle waiting orchestration's history stays cached in memory before being
    /// evicted (timers remain tracked in memory and history is reloaded from Blob Storage when woken).
    /// Defaults to 30 seconds.
    /// </summary>
    public TimeSpan IdleInstanceEvictionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the maximum number of bytes written in a single <c>AppendBlock</c> call.
    /// Payloads larger than this value are automatically chunked across multiple append calls.
    /// Defaults to 4 MiB (4,194,304 bytes).
    /// </summary>
    public int MaxAppendBlockSizeBytes { get; set; } = DefaultMaxAppendBlockSizeBytes;

    /// <summary>
    /// Gets or sets the maximum allowed history blob size in bytes when downloading an orchestration log into memory.
    /// Defaults to 64 MiB.
    /// </summary>
    public long MaxHistoryBlobSizeBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the Azure Append Blob block limit (50,000 in Azure Storage; configurable internally for tests).
    /// </summary>
    internal int MaxAppendBlobBlocks { get; set; } = 50_000;

    /// <summary>
    /// Gets or sets the maximum number of orchestrations executed concurrently on this worker.
    /// Defaults to 64.
    /// </summary>
    public int MaxConcurrentOrchestrations { get; set; } = 64;

    /// <summary>
    /// Gets or sets the maximum number of activities executed concurrently on this worker.
    /// Defaults to 128.
    /// </summary>
    public int MaxConcurrentActivities { get; set; } = 128;

    /// <summary>
    /// Gets or sets the maximum number of durable entities executed concurrently on this worker.
    /// Defaults to 64.
    /// </summary>
    public int MaxConcurrentEntities { get; set; } = 64;

    /// <summary>
    /// Gets or sets the maximum number of concurrent outbox message deliveries across all orchestrations and entities on this worker.
    /// Defaults to 64.
    /// </summary>
    public int MaxConcurrentOutboxDeliveries { get; set; } = 64;

    /// <summary>
    /// Gets or sets the maximum allowed size in bytes for a single durable entity state blob.
    /// Defaults to 16 MiB.
    /// </summary>
    public long MaxEntityBlobSizeBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the maximum allowed backlog size in bytes for a locked or slow durable entity before incoming two-way calls fail with backpressure.
    /// Defaults to 64 MiB.
    /// </summary>
    public long MaxEntityBacklogBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>
    /// Gets or sets the maximum number of entities that a single orchestration critical section can lock simultaneously.
    /// Defaults to 64.
    /// </summary>
    public int MaxLockSetSize { get; set; } = 64;

    /// <summary>
    /// Gets or sets how long client deduplication records and empty entity blobs are retained before cleanup can remove them.
    /// Defaults to 15 minutes.
    /// </summary>
    public TimeSpan EntityDedupeRetention { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Gets or sets whether outbox messages targeting partitions owned by the same worker use the local fast path when safe.
    /// Defaults to <c>true</c>.
    /// </summary>
    internal bool EnableLocalFastPathOutbox { get; set; } = true;

    /// <summary>
    /// Gets or sets the polling interval used when waiting for cold instances that are not owned in memory
    /// by this backend instance (for example, from a separate client process or during rolling restart recovery).
    /// Defaults to 100 milliseconds.
    /// </summary>
    public TimeSpan WaitPollingInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets or sets the retry interval for acquiring leases on active instances owned by another process during
    /// rolling restart recovery. Defaults to 1 second.
    /// </summary>
    public TimeSpan RecoveryRetryInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the serializer used to encode and decode history log batches in Azure Append Blobs.
    /// Defaults to <see cref="NdjsonHistoryLogSerializer.Default"/> (UTF-8 NDJSON).
    /// </summary>
    public IHistoryLogSerializer? HistoryLogSerializer { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="TimeProvider"/> used for timestamps, timers, and delays.
    /// Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets optional <see cref="BlobClientOptions"/> applied when creating the Azure Blob client.
    /// </summary>
    public BlobClientOptions? BlobClientOptions { get; set; }

    /// <summary>
    /// Gets the automatic Time-to-Live (TTL) purge configuration for terminal orchestration instances.
    /// Auto-purge is enabled by default with a 7-day TTL (<see cref="AutoPurgeOptions.TimeToLive"/>).
    /// </summary>
    public AutoPurgeOptions AutoPurge { get; } = new();

    /// <summary>
    /// Gets the effective <see cref="IHistoryLogSerializer"/>.
    /// </summary>
    internal IHistoryLogSerializer EffectiveSerializer => this.HistoryLogSerializer ?? NdjsonHistoryLogSerializer.Default;

    /// <summary>
    /// Gets the effective <see cref="TokenCredential"/> when using <see cref="AccountUri"/>.
    /// </summary>
    internal TokenCredential EffectiveCredential => this.Credential ?? new DefaultAzureCredential();

    /// <summary>
    /// Validates the configured options.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when required storage authentication settings are missing or ambiguous.</exception>
    /// <exception cref="ArgumentException">Thrown when <see cref="ContainerName"/> is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when numeric or duration settings are out of range.</exception>
    public void Validate()
    {
        bool hasConnectionString = !string.IsNullOrWhiteSpace(this.ConnectionString);
        bool hasAccountUri = this.AccountUri is not null;

        if (!hasConnectionString && !hasAccountUri)
        {
            throw new InvalidOperationException(
                $"Configure either {nameof(this.ConnectionString)} or {nameof(this.AccountUri)} on {nameof(AzureBlobStorageOptions)}.");
        }

        if (hasConnectionString && hasAccountUri)
        {
            throw new InvalidOperationException(
                $"Specify either {nameof(this.ConnectionString)} or {nameof(this.AccountUri)} on {nameof(AzureBlobStorageOptions)}, not both.");
        }

        if (string.IsNullOrWhiteSpace(this.ContainerName)
            || this.ContainerName.Length is < 3 or > 63
            || this.ContainerName[0] == '-'
            || this.ContainerName[^1] == '-'
            || this.ContainerName.Contains("--", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "ContainerName must be 3 to 63 lowercase letters, digits, or single hyphens.",
                nameof(this.ContainerName));
        }

        foreach (char c in this.ContainerName)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                throw new ArgumentException(
                    "ContainerName must contain only lowercase letters, digits, or hyphens.",
                    nameof(this.ContainerName));
            }
        }

        if (this.PartitionCount is < 1 or > 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.PartitionCount),
                "PartitionCount must be between 1 and 256.");
        }

        if (this.WorkerId is not null)
        {
            if (string.IsNullOrWhiteSpace(this.WorkerId)
                || this.WorkerId.Length > 128
                || this.WorkerId.Contains("..", StringComparison.Ordinal)
                || this.WorkerId[0] == '.'
                || this.WorkerId[^1] == '.')
            {
                throw new ArgumentException(
                    "WorkerId must be 1 to 128 ASCII letters, digits, '.', '_', or '-', without leading/trailing '.' or '..'.",
                    nameof(this.WorkerId));
            }

            foreach (char c in this.WorkerId)
            {
                if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-'))
                {
                    throw new ArgumentException(
                        "WorkerId must contain only ASCII letters, digits, '.', '_', or '-'.",
                        nameof(this.WorkerId));
                }
            }
        }

        if (this.LeaseDuration.TotalSeconds is < 15 or > 60
            || this.LeaseDuration.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.LeaseDuration),
                "LeaseDuration must be a whole number of seconds between 15 and 60.");
        }

        if (this.MaxAppendBlockSizeBytes is < 1024 or > DefaultMaxAppendBlockSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.MaxAppendBlockSizeBytes),
                $"MaxAppendBlockSizeBytes must be between 1024 and {DefaultMaxAppendBlockSizeBytes} bytes.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxHistoryBlobSizeBytes, 64 * 1024L, nameof(this.MaxHistoryBlobSizeBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxAppendBlobBlocks, 6, nameof(this.MaxAppendBlobBlocks));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.PartitionRebalanceInterval, TimeSpan.Zero, nameof(this.PartitionRebalanceInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.InboxPollingInterval, TimeSpan.Zero, nameof(this.InboxPollingInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxInboxPollingInterval, this.InboxPollingInterval, nameof(this.MaxInboxPollingInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.IdleInstanceEvictionTimeout, TimeSpan.Zero, nameof(this.IdleInstanceEvictionTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxConcurrentOrchestrations, 1, nameof(this.MaxConcurrentOrchestrations));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxConcurrentActivities, 1, nameof(this.MaxConcurrentActivities));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxConcurrentEntities, 1, nameof(this.MaxConcurrentEntities));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxConcurrentOutboxDeliveries, 1, nameof(this.MaxConcurrentOutboxDeliveries));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxEntityBlobSizeBytes, 64 * 1024L, nameof(this.MaxEntityBlobSizeBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxEntityBacklogBytes, 64 * 1024L, nameof(this.MaxEntityBacklogBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxLockSetSize, 1, nameof(this.MaxLockSetSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.EntityDedupeRetention, TimeSpan.Zero, nameof(this.EntityDedupeRetention));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.WaitPollingInterval, TimeSpan.Zero, nameof(this.WaitPollingInterval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.RecoveryRetryInterval, TimeSpan.Zero, nameof(this.RecoveryRetryInterval));
        ArgumentNullException.ThrowIfNull(this.TimeProvider, nameof(this.TimeProvider));
        this.AutoPurge.Validate();
    }
}
