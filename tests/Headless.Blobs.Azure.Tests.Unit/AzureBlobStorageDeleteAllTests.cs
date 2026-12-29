// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Xml.Linq;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Headless.Blobs;
using Headless.Blobs.Azure;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AzureBlobStorageDeleteAllTests : TestBase
{
    private static AzureBlobStorage _CreateStorage(
        Func<Request, string, Response> respond,
        ILogger<AzureBlobStorage> logger,
        int maxRetries = 0
    )
    {
        var transport = new StubTransport(respond);
        var options = new BlobClientOptions
        {
            Transport = transport,
            Retry =
            {
                MaxRetries = maxRetries,
                Delay = TimeSpan.Zero,
                MaxDelay = TimeSpan.Zero,
            },
        };
        var client = new BlobServiceClient(new Uri("https://account.blob.core.windows.net"), options);

        return new AzureBlobStorage(
            client,
            new MimeTypeProvider(),
            TimeProvider.System,
            new OptionsWrapper<AzureStorageOptions>(new AzureStorageOptions()),
            new AzureBlobNamingNormalizer(),
            logger
        );
    }

    private static Response _ListResponse(string[] names, string? nextMarker = null)
    {
        var blobs = new XElement(
            "Blobs",
            names.Select(static name => new XElement("Blob", new XElement("Name", name)))
        );
        var doc = new XDocument(
            new XElement(
                "EnumerationResults",
                new XAttribute("ContainerName", "https://account.blob.core.windows.net/mycontainer"),
                blobs,
                new XElement("NextMarker", nextMarker ?? string.Empty)
            )
        );

        return new StubResponse(200, "OK", doc.ToString(SaveOptions.DisableFormatting), "application/xml");
    }

    private static Response _BatchResponse(params (int Status, string Reason)[] subResponses)
    {
        const string boundary = "batchresponse_0001";
        var sb = new StringBuilder();

        for (var i = 0; i < subResponses.Length; i++)
        {
            var (status, reason) = subResponses[i];
            sb.Append("--").Append(boundary).Append("\r\n");
            sb.Append("Content-Type: application/http\r\n");
            sb.Append("Content-ID: ").Append(i.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("\r\n");
            sb.Append("HTTP/1.1 ")
                .Append(status.ToString(CultureInfo.InvariantCulture))
                .Append(' ')
                .Append(reason)
                .Append("\r\n");
            sb.Append("x-ms-request-id: req-").Append(i.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("Content-Length: 0\r\n");
            sb.Append("\r\n");
            sb.Append("\r\n");
        }

        sb.Append("--").Append(boundary).Append("--\r\n");

        return new StubResponse(202, "Accepted", sb.ToString(), $"multipart/mixed; boundary={boundary}");
    }

    [Fact]
    public async Task delete_all_continues_across_pages_and_logs_real_deleted_count_on_partial_failure()
    {
        var batchCalls = 0;
        List<string> batchBodies = [];
        var logger = new RecordingLogger<AzureBlobStorage>();

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == RequestMethod.Get)
                {
                    return request.Uri.Query.Contains("marker=page-2", StringComparison.Ordinal)
                        ? _ListResponse(["b.txt", "c.txt"])
                        : _ListResponse(["a.txt", "leased.txt"], nextMarker: "page-2");
                }

                if (
                    request.Method == RequestMethod.Post
                    && request.Uri.Query.Contains("comp=batch", StringComparison.Ordinal)
                )
                {
                    batchCalls++;
                    batchBodies.Add(body);

                    return batchCalls switch
                    {
                        1 => _BatchResponse((202, "Accepted"), (412, "LeaseIdMissing")),
                        2 => _BatchResponse((202, "Accepted"), (202, "Accepted")),
                        _ => throw new InvalidOperationException("Too many batch calls."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}");
            },
            logger
        );

        var act = () => sut.DeleteAllAsync(new BlobQuery("mycontainer", pageSize: 2), AbortToken).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion
            .Which.InnerExceptions.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<RequestFailedException>()
            .Which.Status.Should()
            .Be(412);
        batchCalls.Should().Be(2);
        batchBodies[1].Should().Contain("b.txt").And.Contain("c.txt");
        logger.PartialFailureDeletedCounts.Should().Equal(3);
    }

    [Fact]
    public async Task delete_all_continues_across_pages_when_a_batch_submit_throws_request_failed_exception()
    {
        var batchCalls = 0;
        List<string> batchBodies = [];
        var logger = new RecordingLogger<AzureBlobStorage>();

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == RequestMethod.Get)
                {
                    return request.Uri.Query.Contains("marker=page-2", StringComparison.Ordinal)
                        ? _ListResponse(["c.txt", "d.txt"])
                        : _ListResponse(["a.txt", "b.txt"], nextMarker: "page-2");
                }

                if (
                    request.Method == RequestMethod.Post
                    && request.Uri.Query.Contains("comp=batch", StringComparison.Ordinal)
                )
                {
                    batchCalls++;
                    batchBodies.Add(body);

                    return batchCalls switch
                    {
                        1 => new StubResponse(
                            500,
                            "Internal Server Error",
                            "<Error><Code>InternalError</Code></Error>",
                            "application/xml"
                        ),
                        2 => _BatchResponse((202, "Accepted"), (202, "Accepted")),
                        _ => throw new InvalidOperationException("Too many batch calls."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}");
            },
            logger
        );

        var act = () => sut.DeleteAllAsync(new BlobQuery("mycontainer", pageSize: 2), AbortToken).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion
            .Which.InnerExceptions.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<RequestFailedException>()
            .Which.Status.Should()
            .Be(500);
        batchCalls.Should().Be(2);
        batchBodies[1].Should().Contain("c.txt").And.Contain("d.txt");
        logger.PartialFailureDeletedCounts.Should().Equal(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task bulk_delete_records_transport_and_retry_failures_per_chunk_and_continues_remaining_chunks(
        int maxRetries
    )
    {
        var chunk1Attempts = 0;
        var chunk2Attempts = 0;
        var logger = new RecordingLogger<AzureBlobStorage>();

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (
                    request.Method == RequestMethod.Post
                    && request.Uri.Query.Contains("comp=batch", StringComparison.Ordinal)
                )
                {
                    if (body.Contains("item-000.txt", StringComparison.Ordinal))
                    {
                        chunk1Attempts++;

                        throw maxRetries > 0
                            ? new IOException("transient connection reset")
                            : new HttpRequestException("transient connection reset");
                    }

                    chunk2Attempts++;

                    return _BatchResponse((202, "Accepted"));
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}");
            },
            logger,
            maxRetries
        );

        var paths = Enumerable.Range(0, 257).Select(static i => $"item-{i:D3}.txt").ToArray();

        var results = await sut.BulkDeleteAsync("mycontainer", paths, AbortToken);

        results.Should().HaveCount(257);
        results
            .Take(256)
            .Should()
            .AllSatisfy(r =>
            {
                r.IsFailed.Should().BeTrue();
                r.Exception.Should()
                    .BeOfType(maxRetries > 0 ? typeof(AggregateException) : typeof(HttpRequestException));
            });
        results[256].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        chunk1Attempts.Should().Be(maxRetries + 1);
        chunk2Attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task bulk_delete_records_backend_timeout_cancellation_per_chunk_and_propagates_caller_cancellation(
        bool useDefaultToken
    )
    {
        var batchCalls = 0;
        var logger = new RecordingLogger<AzureBlobStorage>();

        await using var sut = _CreateStorage(
            (request, _) =>
            {
                if (
                    request.Method == RequestMethod.Post
                    && request.Uri.Query.Contains("comp=batch", StringComparison.Ordinal)
                )
                {
                    batchCalls++;

                    if (batchCalls == 1)
                    {
                        throw new TaskCanceledException("network timeout");
                    }

                    return _BatchResponse((202, "Accepted"));
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}");
            },
            logger
        );

        var paths = Enumerable.Range(0, 257).Select(static i => $"item-{i:D3}.txt").ToArray();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        var results = await sut.BulkDeleteAsync("mycontainer", paths, token);

        results.Should().HaveCount(257);
        results.Take(256).Should().AllSatisfy(r => r.Exception.Should().BeOfType<TaskCanceledException>());
        results[256].Outcome.Should().Be(BlobBulkOutcome.Succeeded);

        using var cts = new CancellationTokenSource();
        await using var cancelledSut = _CreateStorage(
            (_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
            logger
        );

        var act = () => cancelledSut.BulkDeleteAsync("mycontainer", ["a.txt"], cts.Token).AsTask();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task delete_all_continues_across_pages_when_a_batch_submit_throws_transport_or_timeout_exception(
        bool throwTimeout,
        bool useDefaultToken
    )
    {
        var batchCalls = 0;
        List<string> batchBodies = [];
        var logger = new RecordingLogger<AzureBlobStorage>();

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == RequestMethod.Get)
                {
                    return request.Uri.Query.Contains("marker=page-2", StringComparison.Ordinal)
                        ? _ListResponse(["c.txt", "d.txt"])
                        : _ListResponse(["a.txt", "b.txt"], nextMarker: "page-2");
                }

                if (
                    request.Method == RequestMethod.Post
                    && request.Uri.Query.Contains("comp=batch", StringComparison.Ordinal)
                )
                {
                    batchCalls++;
                    batchBodies.Add(body);

                    if (batchCalls == 1)
                    {
                        throw throwTimeout
                            ? new TaskCanceledException("network timeout")
                            : new HttpRequestException("connection reset");
                    }

                    return _BatchResponse((202, "Accepted"), (202, "Accepted"));
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}");
            },
            logger
        );

        var token = useDefaultToken ? CancellationToken.None : AbortToken;
        var act = () => sut.DeleteAllAsync(new BlobQuery("mycontainer", pageSize: 2), token).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion
            .Which.InnerExceptions.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType(throwTimeout ? typeof(TaskCanceledException) : typeof(HttpRequestException));
        batchCalls.Should().Be(2);
        batchBodies[1].Should().Contain("c.txt").And.Contain("d.txt");
        logger.PartialFailureDeletedCounts.Should().Equal(2);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<int> PartialFailureDeletedCounts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (
                !string.Equals(eventId.Name, "DeleteAllPartialFailure", StringComparison.Ordinal)
                || state is not IEnumerable<KeyValuePair<string, object?>> values
            )
            {
                return;
            }

            foreach (var (key, value) in values)
            {
                if (string.Equals(key, "DeletedCount", StringComparison.Ordinal) && value is int count)
                {
                    PartialFailureDeletedCounts.Add(count);
                }
            }
        }
    }

    private sealed class StubTransport(Func<Request, string, Response> respond) : HttpPipelineTransport
    {
        public override Request CreateRequest() => new StubRequest();

        public override void Process(HttpMessage message)
        {
            var body = _ReadBody(message.Request);
            message.Response = respond(message.Request, body);
        }

        public override ValueTask ProcessAsync(HttpMessage message)
        {
            Process(message);

            return ValueTask.CompletedTask;
        }

        private static string _ReadBody(Request request)
        {
            if (request.Content is null)
            {
                return string.Empty;
            }

            using var stream = new MemoryStream();
            request.Content.WriteTo(stream, CancellationToken.None);

            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }

    private sealed class StubRequest : Request
    {
        private readonly Dictionary<string, List<string>> _headers = [with(StringComparer.OrdinalIgnoreCase)];

        public override string ClientRequestId { get; set; } = "stub-req";

        public override void Dispose() => Content?.Dispose();

        protected override void AddHeader(string name, string value)
        {
            if (!_headers.TryGetValue(name, out var values))
            {
                values = [];
                _headers[name] = values;
            }

            values.Add(value);
        }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            if (_headers.TryGetValue(name, out var values) && values.Count > 0)
            {
                value = string.Join(',', values);

                return true;
            }

            value = null;

            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            if (_headers.TryGetValue(name, out var list))
            {
                values = list;

                return true;
            }

            values = null;

            return false;
        }

        protected override bool ContainsHeader(string name) => _headers.ContainsKey(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders()
        {
            foreach (var (name, values) in _headers)
            {
                foreach (var value in values)
                {
                    yield return new HttpHeader(name, value);
                }
            }
        }

        protected override bool RemoveHeader(string name) => _headers.Remove(name);
    }

    private sealed class StubResponse : Response
    {
        private readonly Dictionary<string, string> _headers = [with(StringComparer.OrdinalIgnoreCase)];

        public StubResponse(int status, string reasonPhrase, string body, string contentType)
        {
            Status = status;
            ReasonPhrase = reasonPhrase;
            ContentStream = new MemoryStream(Encoding.UTF8.GetBytes(body));
            _headers["Content-Type"] = contentType;
        }

        public override int Status { get; }

        public override string ReasonPhrase { get; }

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = "stub-resp";

        public override void Dispose() { }

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) =>
            _headers.TryGetValue(name, out value);

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            if (_headers.TryGetValue(name, out var value))
            {
                values = [value];

                return true;
            }

            values = null;

            return false;
        }

        protected override bool ContainsHeader(string name) => _headers.ContainsKey(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
            _headers.Select(static kvp => new HttpHeader(kvp.Key, kvp.Value));
    }
}
