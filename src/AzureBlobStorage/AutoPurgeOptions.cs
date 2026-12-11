// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;

namespace Microsoft.DurableTask.AzureBlobStorage;

/// <summary>
/// Configuration options for automatic Time-to-Live (TTL) purging of terminal orchestration instances
/// in the Azure Blob Storage backend.
/// </summary>
public sealed class AutoPurgeOptions
{
    /// <summary>
    /// Gets or sets the default Time-to-Live (TTL) for terminal orchestration instances
    /// (<see cref="OrchestrationRuntimeStatus.Completed"/>, <see cref="OrchestrationRuntimeStatus.Failed"/>,
    /// and <see cref="OrchestrationRuntimeStatus.Terminated"/>), measured from terminal completion time.
    /// Defaults to 7 days. Set to <c>null</c> or <see cref="Timeout.InfiniteTimeSpan"/> to disable auto-purge.
    /// </summary>
    public TimeSpan? TimeToLive { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Gets or sets an optional Time-to-Live (TTL) override for <see cref="OrchestrationRuntimeStatus.Completed"/>
    /// instances. When <c>null</c>, falls back to <see cref="TimeToLive"/>. Set to
    /// <see cref="Timeout.InfiniteTimeSpan"/> to retain completed instances indefinitely even when
    /// <see cref="TimeToLive"/> is configured.
    /// </summary>
    public TimeSpan? CompletedTimeToLive { get; set; }

    /// <summary>
    /// Gets or sets an optional Time-to-Live (TTL) override for <see cref="OrchestrationRuntimeStatus.Failed"/>
    /// instances. When <c>null</c>, falls back to <see cref="TimeToLive"/>. Set to
    /// <see cref="Timeout.InfiniteTimeSpan"/> to retain failed instances indefinitely even when
    /// <see cref="TimeToLive"/> is configured.
    /// </summary>
    public TimeSpan? FailedTimeToLive { get; set; }

    /// <summary>
    /// Gets or sets an optional Time-to-Live (TTL) override for <see cref="OrchestrationRuntimeStatus.Terminated"/>
    /// instances. When <c>null</c>, falls back to <see cref="TimeToLive"/>. Set to
    /// <see cref="Timeout.InfiniteTimeSpan"/> to retain terminated instances indefinitely even when
    /// <see cref="TimeToLive"/> is configured.
    /// </summary>
    public TimeSpan? TerminatedTimeToLive { get; set; }

    /// <summary>
    /// Gets or sets the interval at which the Partition 0 owner runs a background sweep of <c>instances/</c>
    /// to delete expired terminal blobs left behind by crashes, restarts, or in-memory queue overflow.
    /// Defaults to 15 minutes.
    /// </summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Gets or sets the delay after acquiring Partition 0 before starting the first background fallback sweep,
    /// keeping worker startup and failover recovery strictly O(active).
    /// Defaults to 30 seconds.
    /// </summary>
    public TimeSpan InitialSweepDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the maximum number of pending expirations tracked in memory per worker before spilling
    /// additional completions to the Partition 0 fallback sweep.
    /// Defaults to 100,000.
    /// </summary>
    public int MaxInMemoryQueueSize { get; set; } = 100_000;

    /// <summary>
    /// Gets or sets the maximum number of concurrent blob delete requests issued by the auto-purge engine
    /// per worker. Defaults to 16.
    /// </summary>
    public int MaxConcurrentDeletes { get; set; } = 16;

    /// <summary>
    /// Gets a value indicating whether auto-purge is enabled for at least one terminal orchestration status.
    /// </summary>
    internal bool IsEnabled =>
        this.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Completed) is not null
        || this.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Failed) is not null
        || this.GetEffectiveTimeToLive(OrchestrationRuntimeStatus.Terminated) is not null;

    /// <summary>
    /// Resolves the effective TTL for a given orchestration status, or <c>null</c> if that status should not be auto-purged.
    /// </summary>
    internal TimeSpan? GetEffectiveTimeToLive(OrchestrationRuntimeStatus status)
    {
        return status switch
        {
            OrchestrationRuntimeStatus.Completed => ResolveTtl(this.CompletedTimeToLive, this.TimeToLive),
            OrchestrationRuntimeStatus.Failed => ResolveTtl(this.FailedTimeToLive, this.TimeToLive),
            OrchestrationRuntimeStatus.Terminated => ResolveTtl(this.TerminatedTimeToLive, this.TimeToLive),
            _ => null,
        };
    }

    /// <summary>
    /// Validates all auto-purge settings.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when any duration or numeric setting is out of range.</exception>
    internal void Validate()
    {
        ValidateTimeToLive(this.TimeToLive, nameof(this.TimeToLive));
        ValidateTimeToLive(this.CompletedTimeToLive, nameof(this.CompletedTimeToLive));
        ValidateTimeToLive(this.FailedTimeToLive, nameof(this.FailedTimeToLive));
        ValidateTimeToLive(this.TerminatedTimeToLive, nameof(this.TerminatedTimeToLive));

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.SweepInterval, TimeSpan.Zero, nameof(this.SweepInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.InitialSweepDelay, TimeSpan.Zero, nameof(this.InitialSweepDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxInMemoryQueueSize, 1, nameof(this.MaxInMemoryQueueSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(this.MaxConcurrentDeletes, 1, nameof(this.MaxConcurrentDeletes));
    }

    static TimeSpan? ResolveTtl(TimeSpan? statusOverride, TimeSpan? defaultTtl)
    {
        if (statusOverride is { } ov)
        {
            return ov == Timeout.InfiniteTimeSpan ? null : ov;
        }

        if (defaultTtl is { } def)
        {
            return def == Timeout.InfiniteTimeSpan ? null : def;
        }

        return null;
    }

    static void ValidateTimeToLive(TimeSpan? ttl, string paramName)
    {
        if (ttl is { } value && value != Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"{paramName} must be greater than TimeSpan.Zero, null, or Timeout.InfiniteTimeSpan.");
        }
    }
}
