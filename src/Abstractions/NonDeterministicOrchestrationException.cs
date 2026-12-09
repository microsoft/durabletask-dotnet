// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask;

/// <summary>
/// Exception thrown when an orchestration replay detects a non-deterministic deviation from its recorded history.
/// </summary>
public class NonDeterministicOrchestrationException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NonDeterministicOrchestrationException"/> class.
    /// </summary>
    /// <param name="eventId">The history event ID where the non-deterministic mismatch was detected.</param>
    /// <param name="message">The error message describing the mismatch.</param>
    public NonDeterministicOrchestrationException(int eventId, string message)
        : base($"Non-Deterministic workflow detected: {message}")
    {
        this.EventId = eventId;
    }

    /// <summary>
    /// Gets the history event ID where the non-deterministic mismatch was detected.
    /// </summary>
    public int EventId { get; }
}
