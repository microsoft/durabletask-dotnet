// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.Client.OrchestrationServiceClientShim
{
    /// <summary>
    /// Log messages.
    /// </summary>
    static partial class Logs
    {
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
    }
}
