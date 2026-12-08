A worker implementation for `Microsoft.DurableTask`. This package provides a gRPC `DurableTaskWorker` implementation for receiving and processing work from a gRPC based task hub.

Commonly used types:
- `GrpcDurableTaskWorker`
- `GrpcDurableTaskWorkerOptions`

Azure Durable Task Scheduler enables `GrpcDurableTaskWorkerOptions.ReconnectOnUnconfirmedAbandonment`. For other gRPC backends it defaults to `false`: enable it only if closing a stream releases its outstanding deliveries for redelivery and the backend rejects completions from a previous delivery.

With recovery enabled, if the worker cannot confirm abandonment, it stops issuing new reads. It lets any pending read finish and waits for all handlers, including one started by that last delivery, before closing the stream. The entire drain is limited to 30 seconds from the first recovery request, even if a read or handler stalls. Repeated recovery attempts use exponential backoff with jitter until a completion or abandonment succeeds; health pings alone do not reset this backoff.

Closing the stream does not cancel handlers. If the drain deadline expires, the replacement stream advertises the configured concurrency limits even while handlers from the old stream finish. For example, with `MaximumConcurrentActivityWorkItems` set to 10, one surviving activity and 10 new activities can run at the same time. A long-running activity may overlap its own redelivery and should be safe to run more than once. The backend decides which deliveries remain outstanding; the worker does not replay work locally because a response was lost.

For more information, see https://github.com/microsoft/durabletask-dotnet