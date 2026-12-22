// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Grpc.Core.Interceptors;
using Microsoft.DurableTask.Worker.Grpc.Internal;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc;

/// <summary>
/// The gRPC worker options.
/// </summary>
public sealed class GrpcDurableTaskWorkerOptions : DurableTaskWorkerOptions
{
    /// <summary>
    /// The former minimum response chunk size, in bytes.
    /// </summary>
    [Obsolete("Automatic response chunking is no longer supported.")]
    public const int MinCompleteOrchestrationWorkItemChunkSizeInBytes = 1 * 1024 * 1024; // 1 MB

    /// <summary>
    /// The former maximum response chunk size, in bytes.
    /// </summary>
    [Obsolete("Automatic response chunking is no longer supported.")]
    public const int MaxCompleteOrchestrationWorkItemChunkSizeInBytes = 4_089_446; // 3.9 MB

    int completeOrchestrationWorkItemChunkSizeInBytes = 4_089_446;

    /// <summary>
    /// Gets or sets the address of the gRPC endpoint to connect to. Default is localhost:4001.
    /// </summary>
    public string? Address { get; set; }

    /// <summary>
    /// Gets or sets the gRPC channel to use. Will supersede <see cref="CallInvoker" /> when provided.
    /// </summary>
    public GrpcChannel? Channel { get; set; }

    /// <summary>
    /// Gets or sets the gRPC call invoker to use. Will supersede <see cref="Address" /> when provided.
    /// </summary>
    public CallInvoker? CallInvoker { get; set; }

    /// <summary>
    /// Gets or sets whether to reconnect the work-item stream when abandonment cannot be confirmed.
    /// Enable only for backends that release outstanding deliveries when the stream closes and
    /// reject stale completions. Defaults to false; Azure Durable Task Scheduler enables it.
    /// </summary>
    public bool ReconnectOnUnconfirmedAbandonment { get; set; }

    /// <summary>
    /// Gets the gRPC interceptors applied to every <see cref="CallInvoker"/> the worker builds from its
    /// configured transport, including invokers rebuilt after the underlying channel is recreated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the supported way to attach cross-cutting gRPC behavior — authentication headers, tracing,
    /// logging, payload externalization — to the Durable Task gRPC worker. Prefer it over supplying a
    /// pre-built, already-intercepted <see cref="CallInvoker"/> in place of <see cref="Channel"/>: an
    /// externally-supplied invoker opts the worker out of gRPC channel recreation, so a wedged connection
    /// can never be replaced.
    /// </para>
    /// <para>
    /// Interceptors run in list order — the first interceptor added is the outermost, so it observes each
    /// outgoing call first and each response last. Registration is purely additive: while this collection
    /// is empty, the worker uses exactly the invoker its configured transport produces.
    /// </para>
    /// <para>
    /// This collection is captured when the worker is constructed, so it must be populated while options are
    /// being configured (for example from <c>Configure</c> or <c>PostConfigure</c>). Mutating it afterwards
    /// has no effect on a worker that has already been built, including across channel recreation.
    /// </para>
    /// </remarks>
    public IList<Interceptor> Interceptors { get; } = new List<Interceptor>();

    /// <summary>
    /// Gets the collection of capabilities enabled on this worker.
    /// Capabilities are announced to the backend on connection.
    /// </summary>
    public HashSet<P.WorkerCapability> Capabilities { get; } = new() { P.WorkerCapability.HistoryStreaming };

    /// <summary>
    /// Gets or sets the former response chunk size. The default is 3.9 MB.
    /// </summary>
    /// <remarks>
    /// This value is retained for compatibility and has no effect.
    /// Orchestration responses are sent as a single message.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the value is less than 1 MB or greater than 3.9 MB.
    /// </exception>
    [Obsolete("Automatic response chunking is no longer supported. This setting has no effect.")]
    public int CompleteOrchestrationWorkItemChunkSizeInBytes
    {
        get
        {
            return this.completeOrchestrationWorkItemChunkSizeInBytes;
        }
        set
        {
            if (value < MinCompleteOrchestrationWorkItemChunkSizeInBytes ||
                value > MaxCompleteOrchestrationWorkItemChunkSizeInBytes)
            {
                string message = $"{nameof(CompleteOrchestrationWorkItemChunkSizeInBytes)} must be between " +
                    $"{MinCompleteOrchestrationWorkItemChunkSizeInBytes} bytes (1 MB) and " +
                    $"{MaxCompleteOrchestrationWorkItemChunkSizeInBytes} bytes (3.9 MB), inclusive.";
                throw new ArgumentOutOfRangeException(
                    nameof(this.CompleteOrchestrationWorkItemChunkSizeInBytes),
                    value,
                    message);
            }

            this.completeOrchestrationWorkItemChunkSizeInBytes = value;
        }
    }

    /// <summary>
    /// Gets the internal protocol options. These are used to control backend-dependent features.
    /// </summary>
    internal InternalOptions Internal { get; } = new();

    /// <summary>
    /// Internal options are not exposed directly, but configurable via <see cref="Internal.InternalOptionsExtensions"/>.
    /// </summary>
    internal class InternalOptions
    {
        /// <summary>
        /// Gets infrastructure orchestration names exempt from customer worker version checks.
        /// </summary>
        public HashSet<string> VersioningExemptOrchestrations { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets infrastructure activity names exempt from customer worker version checks.
        /// </summary>
        public HashSet<string> VersioningExemptActivities { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets or sets a value indicating whether entity-related events appearing in orchestration histories should be
        /// automatically converted back and forth between the old DT Core representation (JSON-encoded external events)
        /// and the new protobuf representation (explicit history events), which is used by the DTS scheduler backend.
        /// </summary>
        public bool ConvertOrchestrationEntityEvents { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether to automatically add entity
        /// unlock events into the history when an orchestration terminates while holding an entity lock.
        /// </summary>
        public bool InsertEntityUnlocksOnCompletion { get; set; }

        /// <summary>
        /// Gets or sets optional payload preparation that runs before final worker entity cleanup.
        /// Permanent payload failures can turn a pending response into a terminal completion.
        /// </summary>
        public Func<P.OrchestratorResponse, CancellationToken, Task>? PrepareOrchestratorResponseAsync { get; set; }

        /// <summary>
        /// Gets or sets the maximum amount of time to wait for the Hello handshake with the backend before
        /// treating the connect attempt as failed and retrying. A non-positive value disables the deadline.
        /// Defaults to 30 seconds. The absolute deadline is clamped to UTC <see cref="DateTime.MaxValue"/>
        /// if the interval would exceed it. This guards against half-open HTTP/2 connections that can
        /// otherwise cause reconnect to hang indefinitely; it does not apply to the work-item stream.
        /// </summary>
        public TimeSpan HelloDeadline { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Gets or sets the maximum amount of time the worker will wait between messages on an established
        /// work-item stream before treating the channel as silently disconnected and forcing a reconnect.
        /// The backend sends periodic health-ping work items expressly to keep this window alive when no
        /// real work is flowing, so this value should be larger than the server's ping cadence to avoid
        /// false positives. Defaults to 120 seconds. A non-positive value disables silent-disconnect detection.
        /// </summary>
        public TimeSpan SilentDisconnectTimeout { get; set; } = TimeSpan.FromSeconds(120);

        /// <summary>
        /// Gets or sets the number of consecutive connect failures (connection-setup timeouts, Unavailable
        /// responses, or silent stream disconnects) after which the underlying gRPC channel will be recreated
        /// to clear stale DNS, sub-channel state, or routing-affinity bindings. Setting to 0 or a negative value
        /// disables channel recreation. Defaults to 5.
        /// </summary>
        public int ChannelRecreateFailureThreshold { get; set; } = 5;

        /// <summary>
        /// Gets or sets the base delay used when computing reconnect backoff with full jitter:
        /// the actual delay is uniformly random in [0, min(cap, base * 2^attempt)]. Defaults to 1 second.
        /// </summary>
        public TimeSpan ReconnectBackoffBase { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Gets or sets the maximum delay used when computing reconnect backoff with full jitter.
        /// Defaults to 30 seconds.
        /// </summary>
        public TimeSpan ReconnectBackoffCap { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Gets or sets the maximum number of attempts the worker will make when retrying a transient
        /// gRPC call (such as completing or abandoning a work item). Once this many attempts have failed,
        /// the most recent exception is rethrown. Defaults to 10.
        /// </summary>
        public int TransientRetryMaxAttempts { get; set; } = 10;

        /// <summary>
        /// Gets or sets the initial delay used when computing exponential backoff between retries of a
        /// transient gRPC call. The delay doubles after each failed attempt, and the exponential component
        /// is capped at <see cref="TransientRetryBackoffCap"/> before jitter is applied. In the default
        /// biased-jitter mode, the final delay may therefore slightly exceed
        /// <see cref="TransientRetryBackoffCap"/>. Defaults to 200 ms.
        /// </summary>
        public TimeSpan TransientRetryBackoffBase { get; set; } = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// Gets or sets the cap applied to the exponential backoff component between retries of a transient
        /// gRPC call before jitter is applied. In the default biased-jitter mode, the final computed delay
        /// may be slightly greater than this value. Defaults to 15 seconds.
        /// </summary>
        public TimeSpan TransientRetryBackoffCap { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Gets or sets an optional callback invoked when the worker requests a fresh gRPC channel after
        /// repeated connect failures. The callback receives the previously-used channel and should return
        /// its replacement. Implementations are responsible for publishing the replacement channel and
        /// deferring disposal of the old channel so in-flight RPCs already using it are not interrupted.
        /// </summary>
        public Func<GrpcChannel, CancellationToken, Task<GrpcChannel>>? ChannelRecreator { get; set; }

        /// <summary>
        /// Gets or sets a callback that is invoked when activity work items are received or finished.
        /// </summary>
        public Action<ActivityNotificationPhase>? NotifyActivity { get; set; }

        /// <summary>
        /// Gets or sets a callback invoked with the worker's current effective <see cref="CallInvoker"/> - the
        /// one produced after <see cref="Interceptors"/> have been applied. It is invoked once when the worker
        /// starts and again after every successful channel recreate, so a component that shares the worker's
        /// transport can follow it instead of capturing an invoker that later points at a disposed channel.
        /// Implementations must not throw and must not block.
        /// </summary>
        public Action<CallInvoker>? CallInvokerPublisher { get; set; }
    }
}
