// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace StorageBenchmarks;

internal static class Program
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> Main(string[] args)
    {
        BenchmarkOptions options = ParseArgs(args);

        (Uri blobEndpoint, Uri queueEndpoint, Uri tableEndpoint) = ParseEndpoints(options.ConnectionString);
        using var transport = new CountingTransport(blobEndpoint, queueEndpoint, tableEndpoint);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        BenchmarkResult result = options.Provider switch
        {
            "blob" or "azure-blob-v2" or "blob-inbox" or "azure-blob-v2-inbox" => await BlobBenchmarkRunner.RunAsync(options, transport, cts.Token).ConfigureAwait(false),
            "dtfx" or "dtfx-azurestorage" => await DtfxBenchmarkRunner.RunAsync(options, transport, cts.Token).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown provider '{options.Provider}'. Use 'blob', 'blob-inbox', or 'dtfx'."),
        };

        string json = JsonSerializer.Serialize(result, JsonOptions);
        if (!string.IsNullOrWhiteSpace(options.OutputJsonPath))
        {
            string? dir = Path.GetDirectoryName(options.OutputJsonPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(options.OutputJsonPath, json).ConfigureAwait(false);
        }

        Console.WriteLine(json);

        if (result.FailedInstances > 0
            || result.ValidationFailures > 0
            || result.CompletedInstances != result.Instances
            || result.ActualTotalActivities != result.ExpectedTotalActivities)
        {
            Console.Error.WriteLine(
                $"VALIDATION FAILED: completed={result.CompletedInstances}/{result.Instances}, " +
                $"failed={result.FailedInstances}, validationFailures={result.ValidationFailures}, " +
                $"activities={result.ActualTotalActivities}/{result.ExpectedTotalActivities}");
            return 2;
        }

        return 0;
    }

    static BenchmarkOptions ParseArgs(string[] args)
    {
        string provider = "blob";
        string scenario = "hello-cities";
        string connectionString = Environment.GetEnvironmentVariable("BENCHMARK_STORAGE_CONNECTION_STRING")
            ?? "UseDevelopmentStorage=true";
        string hubName = $"bench{Guid.NewGuid():N}"[..20];
        int instances = 1000;
        int warmup = 50;
        int fanOut = 10;
        int maxInFlight = 64;
        int maxOrchestrations = 64;
        int maxActivities = 128;
        int dtfxPartitions = 4;
        bool dtfxExtendedSessions = true;
        int dtfxMaxQueuePollingMs = 100;
        int dtfxStatusPollMs = 500;
        string? outputJson = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string Next() => i + 1 < args.Length
                ? args[++i]
                : throw new ArgumentException($"Missing value for {arg}");

            switch (arg)
            {
                case "--provider":
                    provider = Next().ToLowerInvariant();
                    break;
                case "--scenario":
                    scenario = Next().ToLowerInvariant();
                    break;
                case "--connection-string":
                    connectionString = Next();
                    break;
                case "--hub":
                    hubName = Next().ToLowerInvariant();
                    break;
                case "--instances":
                    instances = int.Parse(Next());
                    break;
                case "--warmup":
                    warmup = int.Parse(Next());
                    break;
                case "--fanout":
                    fanOut = int.Parse(Next());
                    break;
                case "--in-flight":
                    maxInFlight = int.Parse(Next());
                    break;
                case "--max-orchestrations":
                    maxOrchestrations = int.Parse(Next());
                    break;
                case "--max-activities":
                    maxActivities = int.Parse(Next());
                    break;
                case "--dtfx-partitions":
                    dtfxPartitions = int.Parse(Next());
                    break;
                case "--dtfx-extended-sessions":
                    dtfxExtendedSessions = bool.Parse(Next());
                    break;
                case "--dtfx-max-poll-ms":
                    dtfxMaxQueuePollingMs = int.Parse(Next());
                    break;
                case "--dtfx-status-poll-ms":
                    dtfxStatusPollMs = int.Parse(Next());
                    break;
                case "--output-json":
                    outputJson = Next();
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        if (scenario is not ("hello-cities" or "fan-out" or "entity-signals" or "entity-calls" or "entity-locked-transfers"))
        {
            throw new ArgumentException(
                $"Unknown scenario '{scenario}'. Use 'hello-cities', 'fan-out', 'entity-signals', 'entity-calls', or 'entity-locked-transfers'.");
        }

        bool enableLocalFastPath = provider is not ("blob-inbox" or "azure-blob-v2-inbox");

        return new BenchmarkOptions(
            provider,
            scenario,
            connectionString,
            hubName,
            instances,
            warmup,
            fanOut,
            maxInFlight,
            maxOrchestrations,
            maxActivities,
            dtfxPartitions,
            dtfxExtendedSessions,
            dtfxMaxQueuePollingMs,
            dtfxStatusPollMs,
            outputJson,
            enableLocalFastPath);
    }

    static (Uri Blob, Uri Queue, Uri Table) ParseEndpoints(string connectionString)
    {
        if (connectionString.Contains("UseDevelopmentStorage=true", StringComparison.OrdinalIgnoreCase))
        {
            return (
                new Uri("http://127.0.0.1:10000/devstoreaccount1/"),
                new Uri("http://127.0.0.1:10001/devstoreaccount1/"),
                new Uri("http://127.0.0.1:10002/devstoreaccount1/"));
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = part.IndexOf('=');
            if (idx > 0)
            {
                map[part[..idx].Trim()] = part[(idx + 1)..].Trim();
            }
        }

        Uri blob = map.TryGetValue("BlobEndpoint", out string? b)
            ? EnsureTrailingSlash(b)
            : new Uri($"https://{map["AccountName"]}.blob.core.windows.net/");
        Uri queue = map.TryGetValue("QueueEndpoint", out string? q)
            ? EnsureTrailingSlash(q)
            : new Uri($"https://{map["AccountName"]}.queue.core.windows.net/");
        Uri table = map.TryGetValue("TableEndpoint", out string? t)
            ? EnsureTrailingSlash(t)
            : new Uri($"https://{map["AccountName"]}.table.core.windows.net/");

        return (blob, queue, table);
    }

    static Uri EnsureTrailingSlash(string value) =>
        new(value.EndsWith('/') ? value : value + "/");
}
