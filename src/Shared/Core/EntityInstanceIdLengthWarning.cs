// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask;

/// <summary>
/// Warns when an entity instance ID exceeds the maximum length supported by some backends.
/// </summary>
static class EntityInstanceIdLengthWarning
{
    /// <summary>
    /// The maximum entity instance ID length supported by all backends.
    /// </summary>
    public const int MaxLength = 100;

    static readonly string TooLongMessage =
        $"Entity instance ID '{{EntityInstanceId}}' is {{Length}} characters long, which exceeds the maximum supported length of "
        + $"{MaxLength} characters. Some backends (for example, the Durable Task Scheduler) truncate instance IDs to "
        + $"{MaxLength} characters, so entity IDs that share the same first {MaxLength} characters may collide.";

    static readonly Action<ILogger, string, int, Exception?> LogTooLong = LoggerMessage.Define<string, int>(
        LogLevel.Warning, new EventId(90, "EntityInstanceIdTooLong"), TooLongMessage);

    /// <summary>
    /// Logs a warning if <paramref name="instanceId"/> exceeds <see cref="MaxLength"/> characters.
    /// </summary>
    /// <param name="logger">The logger to write the warning to.</param>
    /// <param name="instanceId">The entity instance ID, in its string form.</param>
    public static void WarnIfEntityInstanceIdTooLong(this ILogger logger, string instanceId)
    {
        if (instanceId.Length > MaxLength)
        {
            LogTooLong(logger, instanceId, instanceId.Length, null);
        }
    }
}
