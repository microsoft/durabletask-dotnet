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
/// <c>true</c> if this batch stores cold client input events appended before a worker turn processed them;
/// <c>false</c> for normal committed orchestrator turn batches.
/// </param>
public sealed record HistoryLogBatch(
    IReadOnlyList<HistoryEvent> Events,
    string? CustomStatus = null,
    bool HasCustomStatusUpdate = false,
    bool IsUnprocessedInput = false);

/// <summary>
/// Serializes and deserializes <see cref="HistoryLogBatch"/> frames stored in per-instance Azure Append Blobs.
/// </summary>
public interface IHistoryLogSerializer
{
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
