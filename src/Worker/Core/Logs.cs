// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask
{
    /// <summary>
    /// Log messages.
    /// </summary>
    static partial class Logs
    {
        [LoggerMessage(EventId = 15, Level = LogLevel.Error, Message = "Unhandled exception in entity operation {entityInstanceId}/{operationName}.")]
        public static partial void OperationError(this ILogger logger, Exception ex, EntityInstanceId entityInstanceId, string operationName);

        [LoggerMessage(EventId = 55, Level = LogLevel.Information, Message = "{instanceId}: Evaluating custom retry handler for failed '{name}' task. Attempt = {attempt}.")]
        public static partial void RetryingTask(this ILogger logger, string instanceId, string name, int attempt);

        [LoggerMessage(EventId = 600, Level = LogLevel.Information, Message = "'{Name}' orchestration with ID '{InstanceId}' started.")]
        public static partial void OrchestrationStarted(this ILogger logger, string instanceId, string name);

        [LoggerMessage(EventId = 601, Level = LogLevel.Information, Message = "'{Name}' orchestration with ID '{InstanceId}' completed.")]
        public static partial void OrchestrationCompleted(this ILogger logger, string instanceId, string name);

        [LoggerMessage(EventId = 602, Level = LogLevel.Information, Message = "'{Name}' orchestration with ID '{InstanceId}' failed.")]
        public static partial void OrchestrationFailed(this ILogger logger, Exception ex, string instanceId, string name);

        [LoggerMessage(EventId = 603, Level = LogLevel.Information, Message = "'{Name}' activity of orchestration ID '{InstanceId}' started.")]
        public static partial void ActivityStarted(this ILogger logger, string instanceId, string name);

        [LoggerMessage(EventId = 604, Level = LogLevel.Information, Message = "'{Name}' activity of orchestration ID '{InstanceId}' completed.")]
        public static partial void ActivityCompleted(this ILogger logger, string instanceId, string name);

        [LoggerMessage(EventId = 605, Level = LogLevel.Information, Message = "'{Name}' activity of orchestration ID '{InstanceId}' failed.")]
        public static partial void ActivityFailed(this ILogger logger, Exception ex, string instanceId, string name);

        [LoggerMessage(EventId = 90, Level = LogLevel.Warning, Message = "{instanceId}: Entity instance ID length {length} exceeds 100 characters and may be truncated by some backends.")]
        static partial void EntityInstanceIdTooLong(this ILogger logger, string instanceId, int length);

        /// <summary>
        /// Logs a warning if <paramref name="instanceId"/> is longer than 100 characters. Some backends, such as the
        /// Durable Task Scheduler, truncate instance IDs to 100 characters, so entity IDs that share the same first
        /// 100 characters may collide.
        /// </summary>
        /// <param name="logger">The logger to log to.</param>
        /// <param name="instanceId">The entity instance ID, in its string form.</param>
        public static void WarnIfEntityInstanceIdTooLong(this ILogger logger, string instanceId)
        {
            if (instanceId.Length > 100)
            {
                logger.EntityInstanceIdTooLong(instanceId, instanceId.Length);
            }
        }

        /// <summary>
        /// Creates a logger named "Microsoft.DurableTask.Worker" with an optional subcategory.
        /// </summary>
        /// <param name="loggerFactory">The logger factory to use to create the logger.</param>
        /// <param name="subcategory">The subcategory of the logger. For example, "Activities" or "Orchestrations".
        /// </param>
        /// <returns>The generated <see cref="ILogger"/>.</returns>
        internal static ILogger CreateWorkerLogger(ILoggerFactory loggerFactory, string? subcategory = null)
        {
            string categoryName = "Microsoft.DurableTask.Worker";
            if (!string.IsNullOrEmpty(subcategory))
            {
                categoryName += "." + subcategory;
            }

            return loggerFactory.CreateLogger(categoryName);
        }
    }
}
