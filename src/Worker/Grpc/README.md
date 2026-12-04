A worker implementation for `Microsoft.DurableTask`. This package provides a gRPC `DurableTaskWorker` implementation for receiving and processing work from a gRPC based task hub.

Commonly used types:
- `GrpcDurableTaskWorker`
- `GrpcDurableTaskWorkerOptions`

If the worker cannot confirm that a failed delivery was abandoned, it stops starting work on that stream. It reconnects when the other handlers finish or after 30 seconds, whichever comes first. Reconnecting does not cancel those handlers: a long-running activity may overlap a redelivery and should be safe to run more than once. The backend decides which deliveries are still outstanding; the worker does not replay a delivery just because an RPC response was lost.

For more information, see https://github.com/microsoft/durabletask-dotnet