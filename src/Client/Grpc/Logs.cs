// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.Client.Grpc
{
    /// <summary>
    /// Log messages.
    /// </summary>
    /// <remarks>
    /// NOTE: Trying to make logs consistent with https://github.com/Azure/durabletask/blob/main/src/DurableTask.Core/Logging/LogEvents.cs.
    /// </remarks>
    static partial class Logs
    {
        [LoggerMessage(EventId = 40, Level = LogLevel.Information, Message = "Scheduling new {name} orchestration with instance ID '{instanceId}' and {sizeInBytes} bytes of input data.")]
#pragma warning disable SYSLIB1015 // Argument is not referenced from the logging message
        public static partial void SchedulingOrchestration(this ILogger logger, string instanceId, string name, int sizeInBytes, DateTimeOffset startTime);
#pragma warning restore SYSLIB1015 // Argument is not referenced from the logging message

        // NOTE: fetchInputsAndOutputs seems like something that could be left out of the text message and just included in the structured logs
        [LoggerMessage(EventId = 42, Level = LogLevel.Information, Message = "Waiting for instance '{instanceId}' to start.")]
#pragma warning disable SYSLIB1015 // Argument is not referenced from the logging message
        public static partial void WaitingForInstanceStart(this ILogger logger, string instanceId, bool fetchInputsAndOutputs);
#pragma warning restore SYSLIB1015 // Argument is not referenced from the logging message

        // NOTE: fetchInputsAndOutputs seems like something that could be left out of the text message and just included in the structured logs
        [LoggerMessage(EventId = 43, Level = LogLevel.Information, Message = "Waiting for instance '{instanceId}' to complete, fail, or terminate.")]
#pragma warning disable SYSLIB1015 // Argument is not referenced from the logging message
        public static partial void WaitingForInstanceCompletion(this ILogger logger, string instanceId, bool fetchInputsAndOutputs);
#pragma warning restore SYSLIB1015 // Argument is not referenced from the logging message

        [LoggerMessage(EventId = 44, Level = LogLevel.Information, Message = "Terminating instance '{instanceId}'.")]
        public static partial void TerminatingInstance(this ILogger logger, string instanceId);

        [LoggerMessage(EventId = 45, Level = LogLevel.Information, Message = "Purging instance metadata '{instanceId}'.")]
        public static partial void PurgingInstanceMetadata(this ILogger logger, string instanceId);

        [LoggerMessage(EventId = 46, Level = LogLevel.Information, Message = "Purging instances with filter: {{ CreatedFrom = {createdFrom}, CreatedTo = {createdTo}, Statuses = {statuses} }}")]
        public static partial void PurgingInstances(this ILogger logger, DateTimeOffset? createdFrom, DateTimeOffset? createdTo, string? statuses);

        /// <summary>
        /// <see cref="PurgingInstances(ILogger, DateTimeOffset?, DateTimeOffset?, string?)" />.
        /// </summary>
        /// <param name="logger">The logger to log to.</param>
        /// <param name="filter">The filter to log.</param>
        public static void PurgingInstances(this ILogger logger, PurgeInstancesFilter filter)
        {
            string? statuses = filter?.Statuses is null ? null : string.Join("|", filter.Statuses);
            PurgingInstances(logger, filter?.CreatedFrom, filter?.CreatedTo, statuses);
        }

        [LoggerMessage(EventId = 80, Level = LogLevel.Warning, Message = "Recreating gRPC channel to backend after {failureCount} consecutive transport failures.")]
        public static partial void RecreatingChannel(this ILogger logger, int failureCount);

        [LoggerMessage(EventId = 81, Level = LogLevel.Information, Message = "gRPC channel to backend has been recreated. New target: {endpoint}.")]
        public static partial void ChannelRecreated(this ILogger logger, string endpoint);

        [LoggerMessage(EventId = 82, Level = LogLevel.Warning, Message = "gRPC channel recreation failed.")]
        public static partial void ChannelRecreateFailed(this ILogger logger, Exception exception);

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
