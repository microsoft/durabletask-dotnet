// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;

namespace StorageBenchmarks;

/// <summary>
/// Tracks HTTP storage requests within a single timed benchmark window using official
/// Azure Storage REST operation names and Standard GPv2 billing categories.
/// </summary>
internal sealed class TrafficWindow
{
    readonly ConcurrentDictionary<(string Service, string OperationName, string BillingCategory, string Method), TrafficCounter> counters = new();

    internal TrafficCounter Get(string service, string operationName, string billingCategory, string method) =>
        this.counters.GetOrAdd((service, operationName, billingCategory, method), static _ => new TrafficCounter());

    internal TrafficSummary Snapshot()
    {
        List<TrafficBucket> buckets = this.counters
            .OrderBy(pair => pair.Key.Service, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.BillingCategory, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.OperationName, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Method, StringComparer.Ordinal)
            .Select(pair => pair.Value.Snapshot(
                pair.Key.Service,
                pair.Key.OperationName,
                pair.Key.BillingCategory,
                pair.Key.Method))
            .ToList();

        long blobWrite = buckets.Where(b => b.BillingCategory == "BlobWrite").Sum(b => b.BillableOperations);
        long blobList = buckets.Where(b => b.BillingCategory == "BlobList").Sum(b => b.BillableOperations);
        long blobRead = buckets.Where(b => b.BillingCategory == "BlobRead").Sum(b => b.BillableOperations);
        long blobOther = buckets.Where(b => b.BillingCategory == "BlobOther").Sum(b => b.BillableOperations);
        long blobFree = buckets.Where(b => b.BillingCategory == "BlobFree").Sum(b => b.BillableOperations);
        long queueOps = buckets.Where(b => b.BillingCategory == "Queue").Sum(b => b.BillableOperations);
        long tableHttpRequests = buckets.Where(b => b.BillingCategory == "Table").Sum(b => b.Attempts);
        long tableBillableOps = buckets.Where(b => b.BillingCategory == "Table").Sum(b => b.BillableOperations);
        long totalAttempts = buckets.Sum(b => b.Attempts);
        long totalBillableOps = buckets.Where(b => b.BillingCategory != "BlobFree").Sum(b => b.BillableOperations);
        long httpErrors = buckets.Sum(b => b.HttpErrorResponses);
        long http404 = buckets.Sum(b => b.Http404Responses);
        long http409 = buckets.Sum(b => b.Http409Responses);
        long http412 = buckets.Sum(b => b.Http412Responses);
        long transportFailures = buckets.Sum(b => b.TransportFailures);
        long reqBytes = buckets.Sum(b => b.RequestBytes);
        long respBytes = buckets.Sum(b => b.ResponseBytes);

        return new TrafficSummary(
            TotalAttempts: totalAttempts,
            TotalBillableOperations: totalBillableOps,
            BlobWriteOperations: blobWrite,
            BlobListOperations: blobList,
            BlobReadOperations: blobRead,
            BlobOtherOperations: blobOther,
            BlobFreeOperations: blobFree,
            QueueOperations: queueOps,
            TableHttpRequests: tableHttpRequests,
            TableBillableOperations: tableBillableOps,
            HttpErrorResponses: httpErrors,
            Http404Responses: http404,
            Http409Responses: http409,
            Http412Responses: http412,
            TransportFailures: transportFailures,
            RequestBytes: reqBytes,
            ResponseBytes: respBytes,
            Buckets: buckets);
    }
}

internal sealed class TrafficCounter
{
    internal long Attempts;
    internal long BillableOperations;
    internal long HttpErrorResponses;
    internal long Http404Responses;
    internal long Http409Responses;
    internal long Http412Responses;
    internal long TransportFailures;
    long requestBytes;
    long responseBytes;

    internal void AddRequestBytes(int count) => Interlocked.Add(ref this.requestBytes, count);

    internal void AddResponseBytes(int count) => Interlocked.Add(ref this.responseBytes, count);

    internal TrafficBucket Snapshot(string service, string operationName, string billingCategory, string method) => new(
        service,
        operationName,
        billingCategory,
        method,
        Interlocked.Read(ref this.Attempts),
        Interlocked.Read(ref this.BillableOperations),
        Interlocked.Read(ref this.HttpErrorResponses),
        Interlocked.Read(ref this.Http404Responses),
        Interlocked.Read(ref this.Http409Responses),
        Interlocked.Read(ref this.Http412Responses),
        Interlocked.Read(ref this.TransportFailures),
        Interlocked.Read(ref this.requestBytes),
        Interlocked.Read(ref this.responseBytes));
}

/// <summary>
/// Shared Azure SDK HTTP pipeline transport that classifies every request by official
/// Azure Storage REST operation name and GPv2 billing category, matching Azure Storage
/// Diagnostic Logs (StorageBlobLogs, StorageQueueLogs, StorageTableLogs).
/// </summary>
internal sealed class CountingTransport : HttpPipelineTransport, IDisposable
{
    readonly HttpClient client;
    readonly HttpClientTransport inner;
    TrafficWindow? activeWindow;

    internal CountingTransport(Uri blobEndpoint, Uri queueEndpoint, Uri tableEndpoint)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = 256,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        this.client = new HttpClient(new CountingHandler(this, blobEndpoint, queueEndpoint, tableEndpoint, handler))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        this.inner = new HttpClientTransport(this.client);
    }

    internal TrafficWindow BeginWindow()
    {
        var next = new TrafficWindow();
        if (Interlocked.CompareExchange(ref this.activeWindow, next, null) is not null)
        {
            throw new InvalidOperationException("Traffic windows cannot overlap.");
        }

        return next;
    }

    internal void EndWindow() => Interlocked.Exchange(ref this.activeWindow, null);

    public override Request CreateRequest() => this.inner.CreateRequest();

    public override void Process(HttpMessage message) => this.inner.Process(message);

    public override ValueTask ProcessAsync(HttpMessage message) => this.inner.ProcessAsync(message);

    public void Dispose() => this.client.Dispose();

    sealed class CountingHandler(
        CountingTransport owner,
        Uri blobEndpoint,
        Uri queueEndpoint,
        Uri tableEndpoint,
        HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TrafficCounter? counter = this.Start(request);
            try
            {
                return Finish(base.Send(request, cancellationToken), counter);
            }
            catch
            {
                if (counter is not null)
                {
                    Interlocked.Increment(ref counter.TransportFailures);
                }

                throw;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            TrafficCounter? counter = this.Start(request);
            try
            {
                return Finish(await base.SendAsync(request, cancellationToken).ConfigureAwait(false), counter);
            }
            catch
            {
                if (counter is not null)
                {
                    Interlocked.Increment(ref counter.TransportFailures);
                }

                throw;
            }
        }

        TrafficCounter? Start(HttpRequestMessage request)
        {
            TrafficWindow? window = Volatile.Read(ref owner.activeWindow);
            if (window is null)
            {
                return null;
            }

            Uri uri = request.RequestUri ?? throw new InvalidOperationException("Storage request has no URI.");
            (string service, string operationName, string billingCategory) = this.Classify(request, uri);
            TrafficCounter counter = window.Get(service, operationName, billingCategory, request.Method.Method);
            Interlocked.Increment(ref counter.Attempts);

            bool isTableBatch = service == "table" && operationName == "EntityGroupTransaction";
            if (!isTableBatch)
            {
                Interlocked.Increment(ref counter.BillableOperations);
            }

            if (request.Content is HttpContent content)
            {
                request.Content = new CountingContent(
                    content,
                    counter.AddRequestBytes,
                    isTableBatch ? subOps => Interlocked.Add(ref counter.BillableOperations, Math.Max(1, subOps)) : null);
            }
            else if (isTableBatch)
            {
                Interlocked.Increment(ref counter.BillableOperations);
            }

            return counter;
        }

        (string Service, string OperationName, string BillingCategory) Classify(HttpRequestMessage request, Uri uri)
        {
            string method = request.Method.Method.ToUpperInvariant();
            string query = uri.Query;
            string path = uri.AbsolutePath;

            if (MatchesEndpoint(uri, queueEndpoint))
            {
                return ("queue", ClassifyQueueOperation(method, path, query), "Queue");
            }

            if (MatchesEndpoint(uri, tableEndpoint))
            {
                return ("table", ClassifyTableOperation(method, path), "Table");
            }

            if (MatchesEndpoint(uri, blobEndpoint))
            {
                (string op, string category) = ClassifyBlobOperation(request, method, query);
                return ("blob", op, category);
            }

            throw new InvalidOperationException($"Storage request targeted unknown endpoint: {uri.GetLeftPart(UriPartial.Authority)}");
        }

        static bool MatchesEndpoint(Uri uri, Uri endpoint) =>
            string.Equals(uri.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase) && uri.Port == endpoint.Port;

        static (string OperationName, string BillingCategory) ClassifyBlobOperation(
            HttpRequestMessage request,
            string method,
            string query)
        {
            bool isContainer = HasQueryParam(query, "restype", "container");
            string? comp = GetQueryParam(query, "comp");

            if (isContainer)
            {
                return (method, comp) switch
                {
                    ("PUT", null) => ("CreateContainer", "BlobList"),
                    ("GET", "list") => ("ListBlobs", "BlobList"),
                    ("PUT", "lease") => (GetContainerLeaseOp(request), "BlobOther"),
                    ("PUT", "metadata") => ("SetContainerMetadata", "BlobOther"),
                    ("GET", "metadata") => ("GetContainerMetadata", "BlobOther"),
                    ("GET", null) or ("HEAD", null) => ("GetContainerProperties", "BlobOther"),
                    ("DELETE", null) => ("DeleteContainer", "BlobFree"),
                    _ => ($"Container_{method}_{comp ?? "default"}", "BlobOther"),
                };
            }

            return (method, comp) switch
            {
                ("PUT", "appendblock") => ("AppendBlock", "BlobWrite"),
                ("PUT", "block") => ("PutBlock", "BlobWrite"),
                ("PUT", "blocklist") => ("PutBlockList", "BlobWrite"),
                ("PUT", "seal") => ("SealBlob", "BlobWrite"),
                ("PUT", null) => ("PutBlob", "BlobWrite"),
                ("PUT", "lease") => (GetBlobLeaseOp(request), "BlobOther"),
                ("PUT", "metadata") => ("SetBlobMetadata", "BlobOther"),
                ("PUT", "properties") => ("SetBlobProperties", "BlobOther"),
                ("PUT", "tags") => ("SetBlobTags", "BlobOther"),
                ("GET", null) => ("GetBlob", "BlobRead"),
                ("HEAD", null) => ("GetBlobProperties", "BlobOther"),
                ("GET", "metadata") => ("GetBlobMetadata", "BlobOther"),
                ("GET", "blocklist") => ("GetBlockList", "BlobOther"),
                ("DELETE", null) => ("DeleteBlob", "BlobFree"),
                _ => ($"Blob_{method}_{comp ?? "default"}", "BlobOther"),
            };
        }

        static string GetBlobLeaseOp(HttpRequestMessage request)
        {
            string? action = GetHeader(request, "x-ms-lease-action");
            return action?.ToLowerInvariant() switch
            {
                "acquire" => "AcquireBlobLease",
                "renew" => "RenewBlobLease",
                "release" => "ReleaseBlobLease",
                "break" => "BreakBlobLease",
                "change" => "ChangeBlobLease",
                _ => "LeaseBlob",
            };
        }

        static string GetContainerLeaseOp(HttpRequestMessage request)
        {
            string? action = GetHeader(request, "x-ms-lease-action");
            return action?.ToLowerInvariant() switch
            {
                "acquire" => "AcquireContainerLease",
                "renew" => "RenewContainerLease",
                "release" => "ReleaseContainerLease",
                "break" => "BreakContainerLease",
                "change" => "ChangeContainerLease",
                _ => "LeaseContainer",
            };
        }

        static string ClassifyQueueOperation(string method, string path, string query)
        {
            if (path.Contains("/messages/", StringComparison.OrdinalIgnoreCase))
            {
                return method switch
                {
                    "DELETE" => "DeleteMessage",
                    "PUT" => "UpdateMessage",
                    _ => $"QueueMessage_{method}",
                };
            }

            if (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            {
                if (method == "POST")
                {
                    return "PutMessage";
                }

                if (method == "GET")
                {
                    return HasQueryParam(query, "peekonly", "true") ? "PeekMessages" : "GetMessages";
                }

                if (method == "DELETE")
                {
                    return "ClearMessages";
                }
            }

            if (HasQueryParam(query, "comp", "metadata"))
            {
                return method == "PUT" ? "SetQueueMetadata" : "GetQueueMetadata";
            }

            return method switch
            {
                "PUT" => "CreateQueue",
                "DELETE" => "DeleteQueue",
                "GET" or "HEAD" => "GetQueueProperties",
                _ => $"Queue_{method}",
            };
        }

        static string ClassifyTableOperation(string method, string path)
        {
            if (path.EndsWith("/$batch", StringComparison.OrdinalIgnoreCase))
            {
                return "EntityGroupTransaction";
            }

            if (path.Contains("/Tables", StringComparison.OrdinalIgnoreCase))
            {
                return method switch
                {
                    "POST" => "CreateTable",
                    "DELETE" => "DeleteTable",
                    "GET" => "QueryTables",
                    _ => $"TableService_{method}",
                };
            }

            return method switch
            {
                "GET" => "QueryEntities",
                "POST" => "InsertEntity",
                "PUT" => "UpdateOrInsertEntity",
                "MERGE" or "PATCH" => "MergeOrInsertEntity",
                "DELETE" => "DeleteEntity",
                _ => $"Table_{method}",
            };
        }

        static string? GetHeader(HttpRequestMessage request, string name)
        {
            if (request.Headers.TryGetValues(name, out IEnumerable<string>? values))
            {
                return values.FirstOrDefault();
            }

            return null;
        }

        static bool HasQueryParam(string query, string key, string expectedValue) =>
            string.Equals(GetQueryParam(query, key), expectedValue, StringComparison.OrdinalIgnoreCase);

        static string? GetQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query))
            {
                return null;
            }

            ReadOnlySpan<char> span = query.AsSpan();
            if (span.Length > 0 && span[0] == '?')
            {
                span = span[1..];
            }

            while (!span.IsEmpty)
            {
                int amp = span.IndexOf('&');
                ReadOnlySpan<char> part = amp < 0 ? span : span[..amp];
                span = amp < 0 ? ReadOnlySpan<char>.Empty : span[(amp + 1)..];

                int eq = part.IndexOf('=');
                if (eq > 0 && part[..eq].Equals(key.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return part[(eq + 1)..].ToString();
                }
            }

            return null;
        }

        static HttpResponseMessage Finish(HttpResponseMessage response, TrafficCounter? counter)
        {
            if (counter is not null)
            {
                int status = (int)response.StatusCode;
                if (status >= 400)
                {
                    Interlocked.Increment(ref counter.HttpErrorResponses);
                    if (status == 404)
                    {
                        Interlocked.Increment(ref counter.Http404Responses);
                    }
                    else if (status == 409)
                    {
                        Interlocked.Increment(ref counter.Http409Responses);
                    }
                    else if (status == 412)
                    {
                        Interlocked.Increment(ref counter.Http412Responses);
                    }
                }

                response.Content = new CountingContent(response.Content, counter.AddResponseBytes, onBatchSubOps: null);
            }

            return response;
        }
    }
}

sealed class CountingContent : HttpContent
{
    static readonly byte[] HttpPartMarker = Encoding.ASCII.GetBytes("Content-Type: application/http");
    readonly HttpContent inner;
    readonly Action<int> onBytes;
    readonly Action<int>? onBatchSubOps;

    internal CountingContent(HttpContent inner, Action<int> onBytes, Action<int>? onBatchSubOps)
    {
        this.inner = inner;
        this.onBytes = onBytes;
        this.onBatchSubOps = onBatchSubOps;
        foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
        {
            this.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        long? known = this.inner.Headers.ContentLength;
        length = known.GetValueOrDefault();
        return known.HasValue;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        this.SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        if (this.onBatchSubOps is not null)
        {
            using var buffer = new MemoryStream();
            await this.inner.CopyToAsync(buffer, context, cancellationToken).ConfigureAwait(false);
            byte[] payload = buffer.ToArray();
            this.onBytes(payload.Length);
            this.onBatchSubOps(CountOccurrences(payload, HttpPartMarker));
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var counting = new CountingStream(stream, this.onBytes, leaveOpen: true);
        await this.inner.CopyToAsync(counting, context, cancellationToken).ConfigureAwait(false);
    }

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (this.onBatchSubOps is not null)
        {
            using var buffer = new MemoryStream();
            this.inner.CopyTo(buffer, context, cancellationToken);
            byte[] payload = buffer.ToArray();
            this.onBytes(payload.Length);
            this.onBatchSubOps(CountOccurrences(payload, HttpPartMarker));
            stream.Write(payload);
            return;
        }

        using var counting = new CountingStream(stream, this.onBytes, leaveOpen: true);
        this.inner.CopyTo(counting, context, cancellationToken);
    }

    protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
        new CountingStream(this.inner.ReadAsStream(cancellationToken), this.onBytes, leaveOpen: false);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        this.CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        new CountingStream(
            await this.inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            this.onBytes,
            leaveOpen: false);

    static int CountOccurrences(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        int count = 0;
        int idx;
        while ((idx = haystack.IndexOf(needle)) >= 0)
        {
            count++;
            haystack = haystack[(idx + needle.Length)..];
        }

        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

sealed class CountingStream(Stream inner, Action<int> onBytes, bool leaveOpen) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            onBytes(read);
        }

        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        int read = inner.Read(buffer);
        if (read > 0)
        {
            onBytes(read);
        }

        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            onBytes(read);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            onBytes(read);
        }

        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        if (count > 0)
        {
            onBytes(count);
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        if (buffer.Length > 0)
        {
            onBytes(buffer.Length);
        }
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        if (count > 0)
        {
            onBytes(count);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (buffer.Length > 0)
        {
            onBytes(buffer.Length);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen)
        {
            await inner.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
