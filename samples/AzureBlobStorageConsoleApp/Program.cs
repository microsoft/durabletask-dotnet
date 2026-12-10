// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// This sample demonstrates how to run the Durable Task .NET v2 SDK in a console application
// with the in-process Azure Blob Storage backend (Microsoft.DurableTask.AzureBlobStorage).
// No gRPC sidecar, Azure Queues, or Azure Tables are required. By default, the sample connects
// to a local Azurite Blob emulator using "UseDevelopmentStorage=true".

using Azure.Identity;
using Microsoft.DurableTask;
using Microsoft.DurableTask.AzureBlobStorage;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// 1. Read optional storage configuration from environment variables.
//    - Set AZURE_STORAGE_ACCOUNT_URI to authenticate with Microsoft Entra ID (recommended for Azure).
//    - Or set AZURE_STORAGE_CONNECTION_STRING to connect with a storage connection string.
//    - When neither variable is set, the sample defaults to local Azurite ("UseDevelopmentStorage=true").
string? accountUri = Environment.GetEnvironmentVariable("AZURE_STORAGE_ACCOUNT_URI");
string? connectionString = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING");
string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONTAINER_NAME") ?? "durabletask";

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

// 2. Register the Azure Blob Storage backend, in-process worker, and client in one call.
//    You can also configure the client and worker separately with
//    AddDurableTaskClient().UseAzureBlobStorage(...) and AddDurableTaskWorker().UseAzureBlobStorage(...).
builder.Services.AddAzureBlobDurableTask(
    storage =>
    {
        if (!string.IsNullOrWhiteSpace(accountUri))
        {
            storage.AccountUri = new Uri(accountUri);
            storage.Credential = new DefaultAzureCredential();
        }
        else
        {
            storage.ConnectionString = string.IsNullOrWhiteSpace(connectionString)
                ? "UseDevelopmentStorage=true"
                : connectionString;
        }

        storage.ContainerName = containerName;
    },
    tasks =>
    {
        // Pattern 1: Sequential function chaining with custom status updates.
        tasks.AddOrchestratorFunc<List<string>>("HelloSequence", async context =>
        {
            List<string> greetings = new List<string>();

            context.SetCustomStatus("Greeting Tokyo");
            greetings.Add(await context.CallActivityAsync<string>("SayHello", "Tokyo"));

            context.SetCustomStatus("Greeting London");
            greetings.Add(await context.CallActivityAsync<string>("SayHello", "London"));

            context.SetCustomStatus("Greeting Seattle");
            greetings.Add(await context.CallActivityAsync<string>("SayHello", "Seattle"));

            context.SetCustomStatus("All cities greeted");
            return greetings;
        });

        tasks.AddActivityFunc<string, string>("SayHello", (context, city) => $"Hello, {city}!");

        // Pattern 2: Parallel fan-out / fan-in across multiple activities.
        tasks.AddOrchestratorFunc<int[], int>("FanOutFanIn", async (context, numbers) =>
        {
            List<Task<int>> activityTasks = new List<Task<int>>(numbers.Length);
            foreach (int number in numbers)
            {
                activityTasks.Add(context.CallActivityAsync<int>("SquareNumber", number));
            }

            int[] squaredNumbers = await Task.WhenAll(activityTasks);
            int total = 0;
            foreach (int squared in squaredNumbers)
            {
                total += squared;
            }

            return total;
        });

        tasks.AddActivityFunc<int, int>("SquareNumber", (context, number) => number * number);

        // Pattern 3: Waiting for an external event with a durable timeout.
        tasks.AddOrchestratorFunc<string, string>("ApprovalWorkflow", async (context, itemName) =>
        {
            context.SetCustomStatus($"Waiting for approval on '{itemName}'");

            try
            {
                ApprovalDecision decision = await context.WaitForExternalEvent<ApprovalDecision>(
                    "Approval",
                    TimeSpan.FromMinutes(1));

                return decision.Approved
                    ? $"Approved '{itemName}' by {decision.Approver}."
                    : $"Rejected '{itemName}' by {decision.Approver}.";
            }
            catch (TaskCanceledException)
            {
                return $"Approval timed out for '{itemName}'.";
            }
        });
    });

// 3. Build and start the host so the in-process worker acquires partition leases.
using IHost host = builder.Build();
await host.StartAsync();

DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();
using CancellationTokenSource timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

Console.WriteLine();
Console.WriteLine("=== Durable Task v2 + Azure Blob Storage Sample ===");
Console.WriteLine($"Blob container: {containerName}");
Console.WriteLine();

// 4. Run Pattern 1: Sequential function chaining.
string helloInstanceId = await client.ScheduleNewOrchestrationInstanceAsync(
    "HelloSequence",
    cancellation: timeoutCts.Token);
Console.WriteLine($"[1/3] Started HelloSequence (InstanceId: {helloInstanceId})");

OrchestrationMetadata helloResult = await client.WaitForInstanceCompletionAsync(
    helloInstanceId,
    getInputsAndOutputs: true,
    timeoutCts.Token);

List<string>? greetings = helloResult.ReadOutputAs<List<string>>();
Console.WriteLine($"      Status:        {helloResult.RuntimeStatus}");
Console.WriteLine($"      CustomStatus:  {helloResult.ReadCustomStatusAs<string>()}");
Console.WriteLine($"      Output:        {string.Join(", ", greetings ?? new List<string>())}");
Console.WriteLine();

// 5. Run Pattern 2: Fan-out / fan-in.
int[] batch = new int[] { 2, 3, 4, 5 };
string fanOutInstanceId = await client.ScheduleNewOrchestrationInstanceAsync(
    "FanOutFanIn",
    batch,
    cancellation: timeoutCts.Token);
Console.WriteLine($"[2/3] Started FanOutFanIn (InstanceId: {fanOutInstanceId})");

OrchestrationMetadata fanOutResult = await client.WaitForInstanceCompletionAsync(
    fanOutInstanceId,
    getInputsAndOutputs: true,
    timeoutCts.Token);

Console.WriteLine($"      Status:        {fanOutResult.RuntimeStatus}");
Console.WriteLine($"      Sum of squares ({string.Join(", ", batch)}): {fanOutResult.ReadOutputAs<int>()}");
Console.WriteLine();

// 6. Run Pattern 3: External event with durable timeout.
string approvalInstanceId = await client.ScheduleNewOrchestrationInstanceAsync(
    "ApprovalWorkflow",
    "Production Deployment #42",
    cancellation: timeoutCts.Token);
Console.WriteLine($"[3/3] Started ApprovalWorkflow (InstanceId: {approvalInstanceId})");

await client.WaitForInstanceStartAsync(approvalInstanceId, timeoutCts.Token);
Console.WriteLine("      Sending 'Approval' external event...");
await client.RaiseEventAsync(
    approvalInstanceId,
    "Approval",
    new ApprovalDecision(Approved: true, Approver: "Alex"),
    timeoutCts.Token);

OrchestrationMetadata approvalResult = await client.WaitForInstanceCompletionAsync(
    approvalInstanceId,
    getInputsAndOutputs: true,
    timeoutCts.Token);

Console.WriteLine($"      Status:        {approvalResult.RuntimeStatus}");
Console.WriteLine($"      Output:        {approvalResult.ReadOutputAs<string>()}");
Console.WriteLine();

Console.WriteLine($"Inspect persisted .jsonl history blobs in container '{containerName}' under 'instances/'.");

// 7. Stop the host cleanly to release partition leases.
await host.StopAsync();

sealed record ApprovalDecision(bool Approved, string Approver);
