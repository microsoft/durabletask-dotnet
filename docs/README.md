# Durable Task .NET Documentation

Durable Task .NET lets you write reliable, long-running workflows as ordinary C# `async` code. If your process crashes or restarts, the SDK replays saved history and resumes where the workflow stopped.

![Durable Task .NET v2 Overview](images/sdk-overview.svg)

## Which backend should I choose?

Your orchestration and activity code stays the same across every backend. Choose the backend that fits your deployment:

| Backend | Best for | External dependencies | Multi-worker scale-out |
| --- | --- | --- | --- |
| **[Azure Blob Storage](azure-blob-storage.md)** | Low-latency APIs that need durable execution in the same process | One Azure Blob container (or Azurite) | Yes (fixed partitions, default 4; live failover without restart) |
| **gRPC / Azure Managed (DTS)** | Distributed microservices, Azure Functions, and large fan-out workloads | Durable Task Scheduler or gRPC sidecar | Yes |
| **In-Process Test Host** | Fast automated unit and integration tests | None (in-memory) | No |
| **[Custom Backend](custom-backends.md)** | Applications that want to store workflow state in their own database | Your chosen store | Depends on your implementation |

## Guides

- **[SDK Architecture](architecture.md)** — Core concepts, package structure, deterministic replay, and how v2 supports both remote and in-process backends.
- **[Azure Blob Storage Backend](azure-blob-storage.md)** — How the blobs-only backend achieves low latency, recovers from crashes, and formats data in Azure Storage.
- **[Performance Benchmarks](benchmarks.md)** — Reproducible Docker benchmarks comparing v2 `AzureBlobStorage` against DTFx `AzureStorage` on throughput, latency, CPU, memory, and storage cost.
- **[Custom Backends](custom-backends.md)** — How to plug a custom in-process backend into the SDK.

## Repository links

- [Release Process](../eng/release_process.md) — Versioning and NuGet publishing steps.
- [Changelog](../CHANGELOG.md) — Version history and v2 breaking changes.
