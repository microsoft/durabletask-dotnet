// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Base immutable record for all events that make up an orchestration execution history.
/// </summary>
/// <param name="EventId">The sequence ID of the event, or <c>-1</c> if not associated with a scheduled action.</param>
/// <param name="Timestamp">The UTC timestamp at which the event was recorded.</param>
public abstract record HistoryEvent(int EventId, DateTimeOffset Timestamp)
{
    /// <summary>
    /// Gets the event type discriminator.
    /// </summary>
    public abstract HistoryEventType EventType { get; }
}
