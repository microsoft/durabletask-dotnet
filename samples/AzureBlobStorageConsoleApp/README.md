# Azure Blob Storage Backend Console Sample

This sample shows how to configure and run the Durable Task .NET v2 SDK in a console application with the in-process `Microsoft.DurableTask.AzureBlobStorage` backend.

The backend runs inside your application process and uses only Azure Blob Storage. You do not need a gRPC sidecar, Azure Queues, or Azure Tables.

## What this sample demonstrates

1. **In-process backend registration**: Uses `AddAzureBlobDurableTask(...)` to register the shared `AzureBlobDurableTaskBackend`, `DurableTaskWorker`, and `DurableTaskClient`.
2. **Function chaining (`HelloSequence`)**: Calls three sequential `SayHello` activities and records custom status updates.
3. **Fan-out / fan-in (`FanOutFanIn`)**: Schedules multiple `SquareNumber` activities in parallel and sums the results with `Task.WhenAll`.
4. **External events with a durable timeout (`ApprovalWorkflow`)**: Waits for an `Approval` external event with a 1-minute durable timer and completes when the client calls `RaiseEventAsync`.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A local **Azurite** emulator (for local development), OR an **Azure Storage** account.

## Run locally with Azurite

By default, this sample connects to a local Azurite Blob emulator (`UseDevelopmentStorage=true`) and creates the `durabletask` blob container automatically.

### 1. Start the Azurite Blob emulator

The `AzureBlobStorage` backend uses only the Blob service on port `10000`. Choose one of the options below to start Azurite.

**Option A: Docker (recommended)**:

```bash
docker run --rm -p 10000:10000 mcr.microsoft.com/azure-storage/azurite azurite-blob --blobHost 0.0.0.0
```

**Option B: Node.js / npm**:

```bash
npx azurite-blob --silent --location ./azurite-data
```

Or install Azurite globally once:

```bash
npm install -g azurite
azurite-blob --silent --location ./azurite-data
```

**Option C: Visual Studio Code extension**:

1. Install the **Azurite** extension (`Azurite.azurite`).
2. Open the Command Palette (`Ctrl+Shift+P` or `Cmd+Shift+P`).
3. Run **Azurite: Start Blob Service**.

### 2. Run the sample

From the repository root, run:

```bash
dotnet run --project samples/AzureBlobStorageConsoleApp/AzureBlobStorageConsoleApp.csproj
```

Or from this sample directory, run:

```bash
dotnet run
```

### Expected output

```text
=== Durable Task v2 + Azure Blob Storage Sample ===
Blob container: durabletask

[1/3] Started HelloSequence (InstanceId: <instance-id>)
      Status:        Completed
      CustomStatus:  All cities greeted
      Output:        Hello, Tokyo!, Hello, London!, Hello, Seattle!

[2/3] Started FanOutFanIn (InstanceId: <instance-id>)
      Status:        Completed
      Sum of squares (2, 3, 4, 5): 54

[3/3] Started ApprovalWorkflow (InstanceId: <instance-id>)
      Status:        Completed
      Output:        Approved 'Production Deployment #42' by Alex.

Inspect persisted .jsonl history blobs in container 'durabletask' under 'instances/'.
```

## Run against Azure Storage

You can connect the sample to an Azure Storage account by setting environment variables.

### Option 1: Microsoft Entra ID (recommended)

1. Assign the **Storage Blob Data Contributor** role to your user or managed identity on the target storage account.
2. Sign in locally with `az login`.
3. Set `AZURE_STORAGE_ACCOUNT_URI` and run the sample:

```powershell
$env:AZURE_STORAGE_ACCOUNT_URI = "https://<account-name>.blob.core.windows.net"
dotnet run --project samples/AzureBlobStorageConsoleApp/AzureBlobStorageConsoleApp.csproj
```

```bash
export AZURE_STORAGE_ACCOUNT_URI="https://<account-name>.blob.core.windows.net"
dotnet run --project samples/AzureBlobStorageConsoleApp/AzureBlobStorageConsoleApp.csproj
```

### Option 2: Storage connection string

```powershell
$env:AZURE_STORAGE_CONNECTION_STRING = "<your-connection-string>"
dotnet run --project samples/AzureBlobStorageConsoleApp/AzureBlobStorageConsoleApp.csproj
```

```bash
export AZURE_STORAGE_CONNECTION_STRING="<your-connection-string>"
dotnet run --project samples/AzureBlobStorageConsoleApp/AzureBlobStorageConsoleApp.csproj
```

## Configuration

| Environment variable | Required | Default | Description |
| --- | --- | --- | --- |
| `AZURE_STORAGE_ACCOUNT_URI` | No | — | Azure Blob Storage account URI (for example, `https://myaccount.blob.core.windows.net`). When set, the sample authenticates with `DefaultAzureCredential`. |
| `AZURE_STORAGE_CONNECTION_STRING` | No | `UseDevelopmentStorage=true` | Azure Storage connection string. Used only when `AZURE_STORAGE_ACCOUNT_URI` is not set. |
| `AZURE_STORAGE_CONTAINER_NAME` | No | `durabletask` | Blob container name used to store orchestration state. |

## Inspect persisted workflow state

You can open your Azurite emulator or Azure Storage account in [Azure Storage Explorer](https://azure.microsoft.com/products/storage/storage-explorer/) and view the `durabletask` container:

- `hub.json`: Task hub metadata (stores the fixed partition count).
- `partitions/p000`–`partitions/p003`: Partition lease blobs used for multi-worker balancing and failover.
- `instances/<instanceId>.jsonl`: Human-readable UTF-8 NDJSON append log (`Content-Type: application/x-ndjson`) for each orchestration instance, with status metadata in blob headers.

## Use the internal NuGet package in your own app

Inside this repository, `AzureBlobStorageConsoleApp.csproj` uses a local `<ProjectReference>`. To test `Microsoft.DurableTask.AzureBlobStorage` in a separate project, install the internal prerelease package from the `azfunc` Azure DevOps Artifacts feed (`durabletask-internal`).

### 1. Install the Azure Artifacts Credential Provider

If Visual Studio is not installed, install the [Azure Artifacts Credential Provider](https://github.com/microsoft/artifacts-credprovider) so `dotnet` can authenticate with Microsoft Entra ID:

```powershell
# Windows (PowerShell)
iex "& { $(irm https://aka.ms/install-artifacts-credprovider.ps1) }"
```

```bash
# macOS / Linux
sh -c "$(curl -fsSL https://aka.ms/install-artifacts-credprovider.sh)"
```

### 2. Add a `nuget.config` file to your project

Create a `nuget.config` file next to your `.csproj` or solution file:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="upstream-public" value="https://pkgs.dev.azure.com/azfunc/public/_packaging/upstream-public/nuget/v3/index.json" />
    <add key="durabletask-internal" value="https://pkgs.dev.azure.com/azfunc/internal/_packaging/durabletask-internal/nuget/v3/index.json" />
  </packageSources>
  <disabledPackageSources>
    <clear />
  </disabledPackageSources>
  <packageSourceMapping>
    <packageSource key="durabletask-internal">
      <package pattern="Microsoft.DurableTask.*" />
    </packageSource>
    <packageSource key="upstream-public">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

### 3. Install the prerelease package

Run `dotnet add package` with `--prerelease` and `--interactive` so the credential provider can sign in with Microsoft Entra ID on the first run:

```bash
dotnet add package Microsoft.DurableTask.AzureBlobStorage --prerelease --interactive
dotnet add package Microsoft.Extensions.Hosting
```

`Microsoft.DurableTask.AzureBlobStorage` includes `Microsoft.DurableTask.Abstractions`, `Microsoft.DurableTask.Client`, `Microsoft.DurableTask.Worker`, `Azure.Identity`, and `Azure.Storage.Blobs` as transitive dependencies.

## Related documentation

- [Azure Blob Storage Backend Guide](../../docs/azure-blob-storage.md)
- [SDK Architecture](../../docs/architecture.md)
- [Performance Benchmarks](../../docs/benchmarks.md)
