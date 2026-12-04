A worker implementation for `Microsoft.DurableTask`. This package provides a gRPC `DurableTaskWorker` implementation for receiving and processing work from a gRPC based task hub.

Commonly used types:
- `GrpcDurableTaskWorker`
- `GrpcDurableTaskWorkerOptions`

Azure Durable Task Scheduler enables `GrpcDurableTaskWorkerOptions.ReconnectOnUnconfirmedAbandonment`. For other gRPC backends it defaults to `false`: enable it only if closing a stream releases its outstanding deliveries for redelivery and the backend rejects completions from a previous delivery.

With recovery enabled, if the worker cannot confirm abandonment, it stops issuing reads but still processes a delivery returned by a read already in flight. It closes the stream when the handlers finish or after 30 seconds, whichever comes first. Repeated recovery attempts use exponential backoff with jitter until a completion or abandonment succeeds; health pings alone do not reset this backoff.

Closing the stream does not cancel handlers. A long-running activity may overlap its redelivery and should be safe to run more than once. The backend decides which deliveries remain outstanding; the worker does not replay work locally because a response was lost.

For more information, see https://github.com/microsoft/durabletask-dotnet