A worker implementation for `Microsoft.DurableTask`. This package provides a gRPC `DurableTaskWorker` implementation for receiving and processing work from a gRPC based task hub.

Commonly used types:
- `GrpcDurableTaskWorker`
- `GrpcDurableTaskWorkerOptions`

Azure Durable Task Scheduler enables `GrpcDurableTaskWorkerOptions.ReconnectOnUnconfirmedAbandonment`. For other gRPC backends it defaults to `false`: enable it only if closing a stream releases its outstanding deliveries for redelivery and the backend rejects completions from a previous delivery.

With recovery enabled, if the worker cannot confirm abandonment, it stops issuing new reads. It lets any pending read finish and waits for all handlers, including one started by that last delivery, before closing the stream. The entire drain is limited to 30 seconds from the first recovery request, even if a read or handler stalls. Repeated recovery attempts use exponential backoff with jitter until a completion or abandonment succeeds; health pings alone do not reset this backoff.

Closing the stream does not cancel handlers. If the drain deadline expires, the replacement stream advertises the configured concurrency limits even while handlers from the old stream finish. For example, with `MaximumConcurrentActivityWorkItems` set to 10, one surviving activity and 10 new activities can run at the same time. A long-running activity may overlap its own redelivery and should be safe to run more than once. The backend decides which deliveries remain outstanding; the worker does not replay work locally because a response was lost.

**Repeated execution without a reconnect:** If the backend consistently rejects a completion (for example, an activity result or entity batch is too large) but accepts abandonment, it can redeliver the same work indefinitely on a healthy stream. The per-RPC retry limit and reconnect backoff do not bound the number of deliveries. Use a stable operation ID, not the delivery token, to deduplicate external side effects. When diagnosing a stuck instance, correlate the completion error and successful abandonment logs for the same activity or entity across fresh tokens. Check the actual rejection before treating `ResourceExhausted` as a size error; for a verified size limit, reduce the inline payload or externalize it. See [#848](https://github.com/microsoft/durabletask-dotnet/issues/848).

On DTS, an abandonment response of `NotFound` alone does not prove the delivery was already released: it can also mean the hub was missing or access was denied. With recovery enabled the worker treats it as unconfirmed. This is separate from DTS rejecting an old completion token after redelivery.

## Worker heartbeats

`UseDurableTaskScheduler` enables worker heartbeats. Plain `UseGrpc` workers keep their existing defaults.
When the opening `GetWorkItems` ping supplies a token and interval, the worker sends `SendWorkerHeartbeat`
on the same client at that interval. It keeps sending while processing work or draining. Later empty pings
leave the token and interval unchanged.

A rejection can mean that a different backend received the heartbeat. If the RPC fails, the outcome is unknown.
The worker logs a warning and keeps sending on schedule in either case. The incoming stream timeout still
applies independently. When the stream ends, the worker cancels any pending heartbeat before reconnecting.

For more information, see https://github.com/microsoft/durabletask-dotnet