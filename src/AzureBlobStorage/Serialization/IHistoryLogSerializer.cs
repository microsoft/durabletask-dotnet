// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.AzureBlobStorage.Serialization;

/// <summary>
/// Represents an atomic batch of history events and optional custom status committed to an orchestration's append log.
/// </summary>
/// <param name="Events">The ordered history events in this batch.</param>
/// <param name="CustomStatus">The optional serialized custom status updated during this turn.</param>
/// <param name="HasCustomStatusUpdate">
/// <c>true</c> if <paramref name="CustomStatus"/> represents an explicit update (including clearing custom status to <c>null</c>);
/// <c>false</c> if custom status did not change in this batch.
/// </param>
/// <param name="IsUnprocessedInput">
/// <c>true</c> if this batch stores unprocessed input events appended before an orchestrator turn processed them;
/// <c>false</c> for normal committed orchestrator turn batches.
/// </param>
public sealed record HistoryLogBatch(
    IReadOnlyList<HistoryEvent> Events,
    string? CustomStatus = null,
    bool HasCustomStatusUpdate = false,
    bool IsUnprocessedInput = false)
{
    /// <summary>
    /// Gets optional durable outbox messages committed atomically with this turn.
    /// </summary>
    public IReadOnlyList<OutboxMessageRecord>? OutboxMessages { get; init; }

    /// <summary>
    /// Gets optional inbox/outbox message IDs processed and deduplicated in this turn.
    /// </summary>
    public IReadOnlyList<string>? ProcessedMessageIds { get; init; }

    /// <summary>
    /// Gets optional outbox message IDs whose delivery to target partition inboxes has been durably acknowledged.
    /// </summary>
    public IReadOnlyList<string>? AcknowledgedOutboxMessageIds { get; init; }
}

/// <summary>
/// Represents a durable outbound cross-instance command committed atomically with an orchestration turn
/// and delivered idempotently to the target partition's inbox.
/// </summary>
public sealed record OutboxMessageRecord(
    string MessageId,
    string Kind,
    string TargetInstanceId,
    string? TargetExecutionId = null,
    HistoryEvent? Event = null,
    ExecutionStartedEvent? StartEvent = null,
    bool Recursive = false)
{
    /// <summary>
    /// Gets the optional stable sender identity key for monotonic per-sender deduplication.
    /// </summary>
    public string? SenderKey { get; init; }

    /// <summary>
    /// Gets the optional monotonically increasing per-sender sequence number (greater than 0 when set).
    /// </summary>
    public long SenderSequence { get; init; }

    /// <summary>
    /// Gets the optional entity lock set associated with a lock grant (used to bounce stray grants).
    /// </summary>
    public IReadOnlyList<string>? LockSet { get; init; }

    /// <summary>
    /// Gets the optional deduplication statuses for entity-started orchestrations.
    /// </summary>
    public IReadOnlyList<OrchestrationRuntimeStatus>? DedupeStatuses { get; init; }

    /// <summary>
    /// Gets the optional partition epoch under which this outbox message was committed.
    /// </summary>
    public long SourceEpoch { get; init; }
}

/// <summary>
/// Serializes and deserializes <see cref="HistoryLogBatch"/> frames stored in per-instance Azure Append Blobs.
/// Custom implementations must round-trip <see cref="HistoryLogBatch.Events"/>, <see cref="HistoryLogBatch.CustomStatus"/>,
/// <see cref="HistoryLogBatch.HasCustomStatusUpdate"/>, <see cref="HistoryLogBatch.IsUnprocessedInput"/>,
/// <see cref="HistoryLogBatch.OutboxMessages"/>, <see cref="HistoryLogBatch.ProcessedMessageIds"/>, and
/// <see cref="HistoryLogBatch.AcknowledgedOutboxMessageIds"/>.
/// </summary>
public interface IHistoryLogSerializer
{
    /// <summary>
    /// Gets the optional file extension appended to per-instance history blob names (for example, <c>".jsonl"</c>).
    /// When non-empty, the value must start with <c>'.'</c>, be at most 32 characters long, not end with <c>'.'</c>,
    /// and contain only ASCII letters, digits, <c>'.'</c>, <c>'-'</c>, or <c>'_'</c>. Defaults to an empty string.
    /// </summary>
    string FileExtension => string.Empty;

    /// <summary>
    /// Gets the optional HTTP <c>Content-Type</c> header value written when creating per-instance history blobs
    /// (for example, <c>"application/x-ndjson"</c>). Defaults to <c>null</c>.
    /// </summary>
    string? ContentType => null;

    /// <summary>
    /// Serializes a single <see cref="HistoryLogBatch"/> into frame bytes suitable for appending to an Append Blob.
    /// </summary>
    /// <param name="batch">The batch to serialize.</param>
    /// <returns>The encoded frame bytes.</returns>
    ReadOnlyMemory<byte> Serialize(HistoryLogBatch batch);

    /// <summary>
    /// Deserializes all committed <see cref="HistoryLogBatch"/> frames from the full Append Blob payload.
    /// </summary>
    /// <param name="data">The full Append Blob contents.</param>
    /// <returns>The ordered list of committed batches.</returns>
    IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data);

    /// <summary>
    /// Deserializes all committed <see cref="HistoryLogBatch"/> frames from the full Append Blob payload and reports
    /// whether an uncommitted truncated tail (for example, from a crash mid-way through a multi-chunk append) was detected.
    /// </summary>
    /// <param name="data">The full Append Blob contents.</param>
    /// <param name="hasTruncatedTail">
    /// Set to <c>true</c> if an uncommitted partial frame at the end of <paramref name="data"/> was skipped.
    /// </param>
    /// <returns>The ordered list of committed batches.</returns>
    IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data, out bool hasTruncatedTail)
    {
        hasTruncatedTail = false;
        return this.Deserialize(data);
    }

    /// <summary>
    /// Returns optional recovery marker bytes to append when closing a truncated tail discovered during crash recovery.
    /// Return <see cref="ReadOnlyMemory{T}.Empty"/> if the serializer does not emit recovery markers.
    /// </summary>
    /// <returns>The recovery marker bytes, or empty.</returns>
    ReadOnlyMemory<byte> GetTruncatedTailRecoveryMarker() => ReadOnlyMemory<byte>.Empty;
}
