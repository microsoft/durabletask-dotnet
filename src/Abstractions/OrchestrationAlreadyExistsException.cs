// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask;

/// <summary>
/// Exception thrown when attempting to create an orchestration instance with an instance ID that already exists
/// and matches the configured deduplication statuses.
/// </summary>
public class OrchestrationAlreadyExistsException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OrchestrationAlreadyExistsException"/> class.
    /// </summary>
    public OrchestrationAlreadyExistsException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OrchestrationAlreadyExistsException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public OrchestrationAlreadyExistsException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OrchestrationAlreadyExistsException"/> class with a specified error message
    /// and inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public OrchestrationAlreadyExistsException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
